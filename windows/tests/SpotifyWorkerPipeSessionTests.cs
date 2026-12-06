using System.IO.Pipes;
using System.Diagnostics;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyWorkerPipeSessionTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeClientConnectsToTheNodeWorkerAndObservesItsShutdown(bool nativeQueries)
    {
        if (!TestContext.Properties.TryGetValue("WorkerRuntime", out var path) || path is not string runtime)
        {
            Assert.Inconclusive("Set --test-parameter WorkerRuntime=<absolute worker/runtime path> to run this Node integration.");
            return;
        }
        var entryPoint = Path.Combine(runtime, "test", "fixtures", "private-pipe-worker.cjs");
        Assert.IsTrue(Path.IsPathFullyQualified(runtime) && File.Exists(entryPoint), "The Node fixture must exist inside the selected checkout.");
        var root = Directory.CreateTempSubdirectory("spotifyseek-pipe-fixture-");
        var session = new SpotifyWorkerPipeSession();
        var start = new ProcessStartInfo("node.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = runtime
        };
        start.ArgumentList.Add(entryPoint);
        if (nativeQueries) start.ArgumentList.Add("--native-queries");
        foreach (var name in new[] { "SPOTIFY_CLIENT_ID", "SPOTIFY_CLIENT_SECRET", "SLSK_USER", "SLSK_PW", "NODE_OPTIONS" })
            start.Environment.Remove(name);
        start.Environment["SPOTIFYSEEK_DATA_ROOT"] = root.FullName;
        session.ConfigureChild(start.Environment, new List<string>());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = session.CreateClient();
        Assert.AreEqual(Timeout.InfiniteTimeSpan, client.Timeout, "Long file mutations use caller cancellation instead of an HTTP timeout.");
        using var readiness = new HttpWorkerReadinessProbe(client);
        using var child = new Process { StartInfo = start };
        var childStarted = false;
        try
        {
            childStarted = child.Start();
            Assert.IsTrue(childStarted);
            var output = child.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = child.StandardError.ReadToEndAsync(deadline.Token);
            var statusUri = new Uri(SpotifyWorkerApiClient.WorkerRoot, "status");
            while (!child.HasExited && !await readiness.IsReadyAsync(statusUri, deadline.Token))
                await Task.Delay(50, deadline.Token);
            if (child.HasExited) Assert.Fail("The synthetic worker exited during startup: " + await error);

            var api = new SpotifyWorkerApiClient(client);
            using (var invalidJson = new StringContent("{", Encoding.UTF8, "application/json"))
            using (var response = await client.PutAsync(new Uri(SpotifyWorkerApiClient.WorkerRoot, "settings"), invalidJson, deadline.Token))
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri(SpotifyWorkerApiClient.WorkerRoot, "settings")))
            {
                request.Headers.Add(SpotifyWorkerPipeSession.KeyHeader, "invalid");
                using var response = await client.SendAsync(request, deadline.Token);
                Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
            }
            var settings = await api.GetSettingsAsync(deadline.Token);
            Assert.AreEqual(root.FullName, settings.ParentFolder);
            Assert.AreEqual(7, settings.ParallelDownloads);
            var saved = await api.SetSkippedAsync(new SpotifyPlaylistTrack("spotify:track:fixture", "Fixture", "Track", "", 180000),
                true, deadline.Token);
            Assert.AreEqual("spotify:track:fixture", saved.Tracks.Single().Uri);
            Assert.IsTrue(File.Exists(Path.Combine(root.FullName, SpotifySeekDataPaths.SkippedSongsName)));
            Assert.IsTrue(File.Exists(Path.Combine(root.FullName, SpotifySeekDataPaths.DownloadSettingsName)));

            if (nativeQueries)
            {
                using var noLegacyDownload = await client.PostAsync(new Uri(SpotifyWorkerApiClient.WorkerRoot, "download"), null, deadline.Token);
                Assert.AreEqual(HttpStatusCode.Conflict, noLegacyDownload.StatusCode);

                var queryBroker = new SpotifyWorkerQueryBroker(client, TimeSpan.FromMilliseconds(15));
                var coordinator = new SpotifyTrackSearchCoordinator(queryBroker);
                var alias = await coordinator.SearchAsync(
                    new(new("LUCØ", "Superstar", 210_000), ".mp3"), cancellationToken: deadline.Token);
                Assert.IsTrue(alias.Selected);
                Assert.AreEqual("luco superstar", alias.SelectedQuery);
                var match = alias.Match ?? throw new InvalidDataException("Expected an automatic match.");
                Assert.IsTrue(match.AutoDownloadEligible);
                Assert.AreEqual("320", match.Source.Bitrate);
                Assert.AreEqual(210, match.Source.DurationSeconds);
                Assert.IsTrue(match.Source.SlotsAvailable);
                var queryLog = Path.Combine(root.FullName, "queries.jsonl");
                CollectionAssert.AreEqual(new[] { "LUCØ Superstar", "luco superstar" },
                    File.ReadAllLines(queryLog).Select(line => JsonSerializer.Deserialize<string>(line)).ToArray());

                var review = await coordinator.SearchAsync(
                    new(new("Massive Attack", "Teardrop", 330_000, "Mezzanine"), ".mp3"), cancellationToken: deadline.Token);
                Assert.IsFalse(review.Selected);
                Assert.AreEqual("MATCH_REVIEW", review.FailureCode);
                Assert.AreEqual(86, review.Candidates.Single().Score);
                Assert.IsFalse(root.EnumerateDirectories().Any(), "A query must not create a download folder.");

                await queryBroker.SearchAsync(new("fixture restrict", TimeSpan.FromSeconds(1)), deadline.Token);
                using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
                {
                    var queued = new SpotifySeekSearchRequest("fixture must never send", TimeSpan.FromSeconds(1),
                        OnQueued: status =>
                        {
                            if (status.Reason == SpotifySeekSearchWaitReason.Restriction) cancel.Cancel();
                        });
                    await Assert.ThrowsAsync<OperationCanceledException>(() => queryBroker.SearchAsync(queued, cancel.Token));
                    Assert.IsFalse(deadline.IsCancellationRequested, "The synthetic restriction should be observable before the test deadline.");
                }

                var firstQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var secondQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var duplicate = new SpotifySeekSearchRequest("fixture shared query", TimeSpan.FromSeconds(1), Fresh: true,
                    OnQueued: _ => firstQueued.TrySetResult());
                var first = queryBroker.SearchAsync(duplicate, deadline.Token);
                var second = queryBroker.SearchAsync(duplicate with { OnQueued = _ => secondQueued.TrySetResult() }, deadline.Token);
                await Task.WhenAll(firstQueued.Task, secondQueued.Task).WaitAsync(deadline.Token);
                File.WriteAllText(Path.Combine(root.FullName, "resume-queries"), "");
                var shared = await Task.WhenAll(first, second);
                Assert.IsTrue(shared.All(response => !response.CacheHit && response.QueuedTime > TimeSpan.Zero));
                var cached = await queryBroker.SearchAsync(duplicate with { Fresh = false }, deadline.Token);
                Assert.IsTrue(cached.CacheHit);
                Assert.AreEqual(TimeSpan.Zero, cached.SearchTime);
                var sent = File.ReadAllLines(queryLog).Select(line => JsonSerializer.Deserialize<string>(line)).ToArray();
                Assert.AreEqual(1, sent.Count(query => query == duplicate.Query));
                Assert.IsFalse(sent.Contains("fixture must never send"));
            }
            else
            {
                var queryBroker = new SpotifyWorkerQueryBroker(client);
                var rejected = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(() =>
                    queryBroker.SearchAsync(new("synthetic", TimeSpan.FromSeconds(1)), deadline.Token));
                Assert.AreEqual("SEARCH_FAILED", rejected.Code);
            }

            await child.StandardInput.WriteLineAsync("shutdown");
            await child.StandardInput.FlushAsync(deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            Assert.AreEqual(0, child.ExitCode, await error);
            Assert.IsFalse(await readiness.IsReadyAsync(statusUri, deadline.Token));
            await output;
        }
        finally
        {
            if (childStarted && !child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
            foreach (var file in root.EnumerateFiles()) file.Delete();
            root.Delete();
        }
    }

    [TestMethod]
    public void EachAppSessionHasDifferentCredentialsAndMarksTheKeySensitive()
    {
        var first = new SpotifyWorkerPipeSession();
        var second = new SpotifyWorkerPipeSession();
        var childEnvironment = new Dictionary<string, string?>();
        var sensitive = new List<string>();
        first.ConfigureChild(childEnvironment, sensitive);

        Assert.AreNotEqual(first.Name, second.Name);
        Assert.AreEqual(first.Name, childEnvironment[SpotifyWorkerPipeSession.NameVariable]);
        var firstKey = childEnvironment[SpotifyWorkerPipeSession.KeyVariable]!;
        Assert.AreEqual(32, Convert.FromHexString(firstKey).Length);
        CollectionAssert.Contains(sensitive, firstKey);
        second.ConfigureChild(childEnvironment, sensitive);
        Assert.AreNotEqual(firstKey, childEnvironment[SpotifyWorkerPipeSession.KeyVariable]);
    }

    [TestMethod]
    public async Task ApiAndReadinessUseThePipeAndSendTheChildsKey()
    {
        var session = new SpotifyWorkerPipeSession();
        var childEnvironment = new Dictionary<string, string?>();
        session.ConfigureChild(childEnvironment, new List<string>());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var client = session.CreateClient();

        var probe = new HttpWorkerReadinessProbe(client);
        var ready = probe.IsReadyAsync(new(SpotifyWorkerApiClient.WorkerRoot, "status"), deadline.Token);
        using var childPipe = await ConnectAsChildAsync(session, deadline.Token);
        AssertLogonOnlyAcl(childPipe);
        using var reader = new StreamReader(childPipe, Encoding.ASCII, leaveOpen: true);
        var headers = await ReadHeadersAsync(reader, deadline.Token);
        Assert.AreEqual("GET /status HTTP/1.1", headers[0]);
        Assert.AreEqual(childEnvironment[SpotifyWorkerPipeSession.KeyVariable],
            headers.Single(header => header.StartsWith(SpotifyWorkerPipeSession.KeyHeader + ":", StringComparison.OrdinalIgnoreCase))
                .Split(':', 2)[1].Trim());
        await ReplyAsync(childPipe, "{}", deadline.Token);
        Assert.IsTrue(await ready);

        var settings = new SpotifyWorkerApiClient(client).GetSettingsAsync(deadline.Token);
        headers = await ReadHeadersAsync(reader, deadline.Token);
        Assert.AreEqual("GET /settings HTTP/1.1", headers[0]);
        await ReplyAsync(childPipe, "{\"parallelDownloads\":7}", deadline.Token);
        Assert.AreEqual(7, (await settings).ParallelDownloads);
    }

    [TestMethod]
    public async Task CancellingAnInFlightRequestClosesThePipe()
    {
        var session = new SpotifyWorkerPipeSession();
        using var client = session.CreateClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var cancelRequest = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var request = client.GetAsync(new Uri(SpotifyWorkerApiClient.WorkerRoot, "status"), cancelRequest.Token);
        using var childPipe = await ConnectAsChildAsync(session, deadline.Token);
        using var reader = new StreamReader(childPipe, Encoding.ASCII, leaveOpen: true);
        var headers = await ReadHeadersAsync(reader, deadline.Token);
        Assert.AreEqual("GET /status HTTP/1.1", headers[0]);

        cancelRequest.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await request);
        Assert.IsNull(await reader.ReadLineAsync(deadline.Token));
    }

    [TestMethod]
    public async Task PipeClientRejectsUnrelatedDestinations()
    {
        using var client = new SpotifyWorkerPipeSession().CreateClient();
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.GetAsync("http://127.0.0.1:9999/status"));
    }

    [TestMethod]
    public async Task UnrecognisedChildProofCannotReceiveAnApiRequest()
    {
        var session = new SpotifyWorkerPipeSession();
        using var client = session.CreateClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var request = client.GetAsync(new Uri(SpotifyWorkerApiClient.WorkerRoot, "status"), deadline.Token);
        using var child = await ConnectAsChildAsync(session, deadline.Token, new string('0', 64));
        using var reader = new StreamReader(child, Encoding.ASCII, leaveOpen: true);
        Assert.IsNull(await reader.ReadLineAsync(deadline.Token));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await request);
    }

    [TestMethod]
    public async Task AFullPoolQueuesRequestsUntilAWorkerConnectionIsFree()
    {
        var session = new SpotifyWorkerPipeSession();
        using var client = session.CreateClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var uri = new Uri(SpotifyWorkerApiClient.WorkerRoot, "status");
        var running = Enumerable.Range(0, 4).Select(_ => client.GetAsync(uri, deadline.Token)).ToArray();
        var pipes = new List<NamedPipeClientStream>();
        var readers = new List<StreamReader>();
        try
        {
            for (var index = 0; index < running.Length; index++)
            {
                var pipe = await ConnectAsChildAsync(session, deadline.Token);
                pipes.Add(pipe);
                var reader = new StreamReader(pipe, Encoding.ASCII, leaveOpen: true);
                readers.Add(reader);
                Assert.AreEqual("GET /status HTTP/1.1", (await ReadHeadersAsync(reader, deadline.Token))[0]);
            }

            var queued = client.GetAsync(uri, deadline.Token);
            using var extraConnection = new NamedPipeClientStream(".", session.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await Assert.ThrowsAsync<TimeoutException>(() => extraConnection.ConnectAsync(100, deadline.Token));
            Assert.IsFalse(queued.IsCompleted);

            await ReplyAsync(pipes[0], "{}", deadline.Token);
            Assert.AreEqual("GET /status HTTP/1.1", (await ReadHeadersAsync(readers[0], deadline.Token))[0]);
            await ReplyAsync(pipes[0], "{}", deadline.Token);
            for (var index = 1; index < pipes.Count; index++) await ReplyAsync(pipes[index], "{}", deadline.Token);
            foreach (var request in running.Append(queued))
            {
                using var response = await request;
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }
        }
        finally
        {
            foreach (var reader in readers) reader.Dispose();
            foreach (var pipe in pipes) await pipe.DisposeAsync();
        }
    }

    private static async Task<NamedPipeClientStream> ConnectAsChildAsync(
        SpotifyWorkerPipeSession session, CancellationToken cancellationToken, string? proof = null)
    {
        var environment = new Dictionary<string, string?>();
        session.ConfigureChild(environment, new List<string>());
        var pipe = new NamedPipeClientStream(".", session.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(cancellationToken);
            await pipe.WriteAsync(Encoding.ASCII.GetBytes((proof ?? environment[SpotifyWorkerPipeSession.KeyVariable]) + "\n"), cancellationToken);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }

    private static void AssertLogonOnlyAcl(PipeStream pipe)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The pipe security test requires Windows.");
        var rules = pipe.GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        Assert.AreEqual(1, rules.Count);
        var grant = rules[0] as PipeAccessRule ?? throw new InvalidDataException("Expected a Windows pipe access rule.");
        Assert.AreEqual(AccessControlType.Allow, grant.AccessControlType);
        Assert.StartsWith("S-1-5-5-", grant.IdentityReference.Value);
    }

    private static async Task<List<string>> ReadHeadersAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var headers = new List<string>();
        while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } line) headers.Add(line);
        return headers;
    }

    private static async Task ReplyAsync(Stream stream, string body, CancellationToken cancellationToken)
    {
        var payload = Encoding.ASCII.GetBytes(body);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nContent-Type: application/json\r\n\r\n");
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
    }
}
