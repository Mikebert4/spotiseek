using System.IO.Pipes;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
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
        start.Environment["USERPROFILE"] = root.FullName;
        start.Environment["HOME"] = root.FullName;
        session.ConfigureChild(start.Environment, new List<string>());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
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

                await CheckNativeAdmissionAsync(api, client, root.FullName, deadline.Token);
                await CheckNativeTransferDecisionsAsync(api, client, root.FullName, queryBroker, deadline.Token);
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
            var temp = Path.GetFullPath(Path.GetTempPath());
            var testPath = Path.GetFullPath(root.FullName);
            if (string.Equals(Path.GetDirectoryName(testPath), Path.TrimEndingDirectorySeparator(temp), StringComparison.OrdinalIgnoreCase)
                && root.Name.StartsWith("spotifyseek-pipe-fixture-", StringComparison.Ordinal))
                root.Delete(recursive: true);
        }
    }

    private static async Task CheckNativeAdmissionAsync(SpotifyWorkerApiClient api, HttpClient client, string root, CancellationToken token)
    {
        async Task<JsonElement> Poll(params SpotifyNativeBatchPlan[] plans) => (await PollDecisionsAsync(client, token, plans)).GetProperty("batches");

        Assert.AreEqual(0, (await Poll()).GetArrayLength());
        var playlist = new SpotifyPlaylist("admission-fixture", "Admission fixture", "", false, 3);
        var directory = Path.Combine(root, "Admission fixture [admission-fixture]");
        Directory.CreateDirectory(directory);
        var tracks = Enumerable.Range(1, 3).Select(index => new SpotifyPlaylistTrack(
            "spotify:track:admission" + index, "Fixture", "Admission " + index, "", 180_000)).ToArray();
        foreach (var track in tracks)
            File.WriteAllText(Path.Combine(directory, $"Fixture - {track.Title}.mp3"), "synthetic preserved bytes");
        var batch = await api.StartDownloadAsync(playlist, tracks, ".mp3", 1, cancellationToken: token);
        var snapshot = (await Poll())[0];
        var pass = snapshot.GetProperty("id").GetString()!;
        Assert.AreEqual(0, snapshot.GetProperty("next").GetInt32());
        Assert.AreEqual(0, (await api.GetJobAsync(batch.Id, token))?.Processed);

        var grant = new SpotifyNativeBatchPlan(pass, 0, 1, 1);
        var tooLarge = grant with { Count = 2, Limit = 2 };
        Assert.AreEqual(0, (await Poll(tooLarge))[0].GetProperty("next").GetInt32(), "The hard track limit applies to the native driver.");
        Assert.AreEqual(1, (await Poll(grant))[0].GetProperty("next").GetInt32());
        Assert.AreEqual(1, (await Poll(grant))[0].GetProperty("next").GetInt32(), "A replay cannot admit the next song.");

        var monitor = new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(80));
        var expired = await monitor.WaitForCompletionAsync(batch, api.GetJobAsync, cancellationToken: token);
        Assert.AreEqual("cancelled", expired.State);
        Assert.AreEqual(1, expired.Processed);
        Assert.AreEqual("exists", expired.Tracks[0].State);
        Assert.IsTrue(expired.Tracks.Skip(1).All(track => track.State == "cancelled"));
        Assert.AreEqual(0, (await Poll(grant with { From = 1 })).GetArrayLength());
        Assert.AreEqual("synthetic preserved bytes", File.ReadAllText(Path.Combine(directory, "Fixture - Admission 1.mp3")));

        // Complete out of order so only C#'s choice, in playlist order, can become a retry pass.
        var retries = await api.StartDownloadAsync(playlist with { Id = "retry-fixture" }, tracks, ".mp3", 3,
            existingAction: "download", cancellationToken: token);
        var firstPass = (await Poll())[0].GetProperty("id").GetString()!;
        await Poll(new SpotifyNativeBatchPlan(firstPass, 0, 3, 3));
        var requests = await WaitForNativeRequestsAsync(client, 3, token);
        string Title(JsonElement request) => request.GetProperty("track").GetProperty("title").GetString()!;
        await FailNativeDecisionAsync(client, requests.Single(request => Title(request) == tracks[2].Title), "PEERS_BUSY", token);
        await FailNativeDecisionAsync(client, requests.Single(request => Title(request) == tracks[1].Title), "NOT_FOUND", token);
        await FailNativeDecisionAsync(client, requests.Single(request => Title(request) == tracks[0].Title), "PEERS_BUSY", token);
        var page = await WaitForRetryPageAsync(client, token);
        var plan = SpotifyNativeBatchPlanner.PlanRetries(page);
        CollectionAssert.AreEqual(new[] { 0, 2 }, plan.Indices);
        Assert.AreEqual(1, (await PollDecisionsWithRetriesAsync(client, token, [plan with { Indices = [20] }]))
            .GetProperty("retryPages").GetArrayLength(), "A claim cannot introduce a row from outside the frozen page.");
        await api.SetSkippedAsync(tracks[2], true, token);
        await PollDecisionsWithRetriesAsync(client, token, [plan]);
        await PollDecisionsWithRetriesAsync(client, token, [plan]);

        JsonElement retry;
        while (true)
        {
            var passes = await Poll(new SpotifyNativeBatchPlan(firstPass, 0, 1, 2));
            if (passes.GetArrayLength() == 1 && passes[0].GetProperty("id").GetString() != firstPass)
            {
                retry = passes[0];
                break;
            }
            await Task.Delay(20, token);
        }
        Assert.AreEqual(1, retry.GetProperty("total").GetInt32());
        Assert.AreEqual(0, retry.GetProperty("next").GetInt32(), "A grant for the initial pass cannot admit a retry.");
        await Poll(new SpotifyNativeBatchPlan(retry.GetProperty("id").GetString()!, 0, 1, 2));
        var retained = (await WaitForNativeRequestsAsync(client, 1, token)).Single();
        Assert.AreEqual(tracks[0].Title, Title(retained));
        await FailNativeDecisionAsync(client, retained, "PEERS_BUSY", token);
        Assert.AreEqual("completed", (await monitor.WaitForCompletionAsync(retries, api.GetJobAsync, cancellationToken: token)).State);
        Assert.AreEqual(0, (await PollDecisionsAsync(client, token)).GetProperty("retryPages").GetArrayLength(),
            "A retryable failure on the second pass cannot create a third pass.");

        var cancel = await api.StartDownloadAsync(playlist with { Id = "cancel-retry-fixture" }, tracks[..1], ".mp3", 1,
            existingAction: "download", cancellationToken: token);
        var cancelPass = (await Poll())[0].GetProperty("id").GetString()!;
        await Poll(new SpotifyNativeBatchPlan(cancelPass, 0, 1, 1));
        await FailNativeDecisionAsync(client, (await WaitForNativeRequestsAsync(client, 1, token)).Single(), "PEERS_BUSY", token);
        page = await WaitForRetryPageAsync(client, token);
        await api.CancelAsync(cancel.Id, token);
        var cancelled = await monitor.WaitForCompletionAsync(cancel, api.GetJobAsync, cancellationToken: token);
        Assert.AreEqual("cancelled", cancelled.State);
        var afterCancel = await PollDecisionsWithRetriesAsync(client, token, [SpotifyNativeBatchPlanner.PlanRetries(page)]);
        Assert.AreEqual(0, afterCancel.GetProperty("retryPages").GetArrayLength());
        Assert.AreEqual(0, afterCancel.GetProperty("batches").GetArrayLength());
        Assert.AreEqual(0, afterCancel.GetProperty("requests").GetArrayLength());
    }

    private static Task<JsonElement> PollDecisionsAsync(HttpClient client, CancellationToken token, params SpotifyNativeBatchPlan[] plans) =>
        PollDecisionsWithRetriesAsync(client, token, [], plans);

    private static async Task<SpotifyNativeRetryPage> WaitForRetryPageAsync(HttpClient client, CancellationToken token)
    {
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(5))
        {
            var inbox = await PollDecisionsAsync(client, token);
            var pages = inbox.GetProperty("retryPages");
            if (pages.GetArrayLength() == 1)
            {
                Assert.AreEqual(0, inbox.GetProperty("batches").GetArrayLength(), "A retry pass requires a native selection.");
                return pages[0].Deserialize<SpotifyNativeRetryPage>(JsonSerializerOptions.Web)!;
            }
            await Task.Delay(20, token);
        }
        throw new TimeoutException("The worker did not offer the completed failures for native retry planning.");
    }

    private static async Task<JsonElement> PollDecisionsWithRetriesAsync(HttpClient client, CancellationToken token,
        SpotifyNativeRetryPlan[] retryPlans, params SpotifyNativeBatchPlan[] plans)
    {
        using var reply = await client.PostAsJsonAsync(new Uri(SpotifyWorkerApiClient.WorkerRoot, "native-decisions/poll"),
            new { progress = Array.Empty<object>(), batchPlans = plans, retryPlans }, token);
        reply.EnsureSuccessStatusCode();
        return await reply.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
    }

    private static async Task<JsonElement[]> WaitForNativeRequestsAsync(HttpClient client, int count, CancellationToken token)
    {
        var waiting = Stopwatch.StartNew();
        var observed = 0;
        while (waiting.Elapsed < TimeSpan.FromSeconds(5))
        {
            var requests = (await PollDecisionsAsync(client, token)).GetProperty("requests");
            observed = requests.GetArrayLength();
            if (observed == count) return requests.EnumerateArray().ToArray();
            await Task.Delay(20, token);
        }
        throw new TimeoutException($"Expected {count} match decisions after granting admission. The last poll reported {observed}.");
    }

    private static async Task FailNativeDecisionAsync(HttpClient client, JsonElement request, string code, CancellationToken token)
    {
        var id = request.GetProperty("id").GetString();
        using var reply = await client.PutAsJsonAsync(new Uri(SpotifyWorkerApiClient.WorkerRoot, $"native-decisions/{id}"),
            new { kind = "failed", code, message = "Synthetic decision" }, token);
        Assert.AreEqual(HttpStatusCode.NoContent, reply.StatusCode);
    }

    private static async Task CheckNativeTransferDecisionsAsync(
        SpotifyWorkerApiClient api, HttpClient client, string root, SpotifyWorkerQueryBroker queryBroker, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var resumedLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pump = new SpotifyNativeDecisionPump(client, TimeSpan.FromMilliseconds(35));
        var pumpTask = pump.RunAsync(lifetime.Token);
        try
        {
            await pump.Ready.WaitAsync(token);
            var playlist = new SpotifyPlaylist("native-fixture", "Native decisions", "", false, 2);
            var tracks = new[]
            {
                new SpotifyPlaylistTrack("spotify:track:fixture-transfer", "LUCØ", "Superstar", "", 210_000),
                new SpotifyPlaylistTrack("spotify:track:fixture-review", "Massive Attack", "Teardrop", "Mezzanine", 330_000)
            };
            var batch = await api.StartDownloadAsync(playlist, tracks, ".mp3", 2, cancellationToken: token);
            var monitor = new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(30));
            var complete = await monitor.WaitForCompletionAsync(batch, api.GetJobAsync, cancellationToken: token);
            Assert.AreEqual("completed", complete.State);
            Assert.AreEqual("complete", complete.Tracks[0].State);
            Assert.AreEqual("needs_review", complete.Tracks[1].State);
            var outputFolder = Path.Combine(root, "Native decisions [native-fixture]");
            var completedFile = Path.Combine(outputFolder, "LUCØ - Superstar.mp3");
            CollectionAssert.AreEqual(Enumerable.Repeat((byte)37, 48).ToArray(), File.ReadAllBytes(completedFile));
            Assert.IsFalse(File.Exists(Path.Combine(outputFolder, "Massive Attack - Teardrop.mp3")));

            var transfers = Path.Combine(root, "transfers.jsonl");
            var attempts = File.ReadAllLines(transfers);
            Assert.AreEqual(2, attempts.Length, "The retry must exclude the failed peer, not choose it again.");
            using (var failed = JsonDocument.Parse(attempts[0]))
                Assert.AreEqual("unavailable fixture peer", failed.RootElement.GetProperty("user").GetString());
            using (var successful = JsonDocument.Parse(attempts[1]))
            {
                Assert.AreEqual("fixture peer", successful.RootElement.GetProperty("user").GetString());
                Assert.AreEqual(@"Library\LUCO - Superstar.mp3", successful.RootElement.GetProperty("file").GetString());
            }
            var overview = await api.GetOverviewAsync(token);
            var review = overview.Reviews.Single();
            Assert.AreEqual(86, review.Candidates.Single().Score);
            using (var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "track-matches.json"))))
            {
                Assert.AreEqual(1, saved.RootElement.GetProperty("version").GetInt32());
                Assert.AreEqual(review.Id, saved.RootElement.GetProperty("reviews")[0].GetProperty("id").GetString());
            }

            lifetime.Cancel();
            await pumpTask;
            var interrupted = await api.ApproveReviewAsync(review.Id, review.Candidates.Single().Id, token);
            Assert.AreEqual(review.Id, (await api.GetOverviewAsync(token)).Reviews.Single().Id);
            await api.CancelAsync(interrupted.Id, token);
            Assert.AreEqual("cancelled", (await monitor.WaitForCompletionAsync(interrupted, api.GetJobAsync, cancellationToken: token)).State);
            Assert.AreEqual(review.Id, (await api.GetOverviewAsync(token)).Reviews.Single().Id,
                "Cancellation before native admission must preserve the pending review.");

            var missing = await api.ApproveReviewAsync(review.Id, review.Candidates.Single().Id, token);
            var approvalPass = (await PollDecisionsAsync(client, token)).GetProperty("batches")[0].GetProperty("id").GetString()!;
            await PollDecisionsAsync(client, token, new SpotifyNativeBatchPlan(approvalPass, 0, 1, 1));
            var missingRequest = (await WaitForNativeRequestsAsync(client, 1, token)).Single();
            Assert.AreEqual("Massive Attack - Teardropx.mp3",
                missingRequest.GetProperty("approvedSource").GetProperty("file").GetString());
            await FailNativeDecisionAsync(client, missingRequest, "NOT_FOUND", token);
            var noRetry = SpotifyNativeBatchPlanner.PlanRetries(await WaitForRetryPageAsync(client, token));
            Assert.AreEqual(0, noRetry.Indices.Length);
            await PollDecisionsWithRetriesAsync(client, token, [noRetry]);
            var missingResult = await monitor.WaitForCompletionAsync(missing, api.GetJobAsync, cancellationToken: token);
            Assert.AreEqual("completed", missingResult.State);
            Assert.AreEqual("not_found", missingResult.Tracks.Single().State);
            Assert.IsFalse(File.Exists(Path.Combine(outputFolder, "Massive Attack - Teardrop.mp3")));
            var stillPending = (await api.GetOverviewAsync(token)).Reviews.Single();
            Assert.AreEqual(review.Id, stillPending.Id, "An unavailable approved source must leave the review available.");
            Assert.AreEqual(review.Candidates.Single().Id, stillPending.Candidates.Single().Id);

            pump = new SpotifyNativeDecisionPump(client, TimeSpan.FromMilliseconds(35));
            pumpTask = pump.RunAsync(resumedLifetime.Token);
            await pump.Ready.WaitAsync(token);

            var approved = await api.ApproveReviewAsync(review.Id, review.Candidates.Single().Id, token);
            var afterApproval = await monitor.WaitForCompletionAsync(approved, api.GetJobAsync, cancellationToken: token);
            Assert.AreEqual("complete", afterApproval.Tracks.Single().State);
            CollectionAssert.AreEqual(Enumerable.Repeat((byte)37, 48).ToArray(),
                File.ReadAllBytes(Path.Combine(outputFolder, "Massive Attack - Teardrop.mp3")));
            using (var approvedTransfer = JsonDocument.Parse(File.ReadLines(transfers).Last()))
            {
                Assert.AreEqual("fixture peer", approvedTransfer.RootElement.GetProperty("user").GetString());
                Assert.AreEqual("Massive Attack - Teardropx.mp3", approvedTransfer.RootElement.GetProperty("file").GetString());
            }
            Assert.AreEqual(0, (await api.GetOverviewAsync(token)).Reviews.Count);

            var recover = await api.StartDownloadAsync(playlist,
                [new("spotify:track:fixture-recovery", "Fixture retry", "Recovered song", "", 180_000)],
                ".mp3", 1, cancellationToken: token);
            var recovered = await monitor.WaitForCompletionAsync(recover, api.GetJobAsync, cancellationToken: token);
            Assert.AreEqual("complete", recovered.Tracks.Single().State, "The running C# pump must plan the retry for SEARCH_INCOMPLETE.");
            CollectionAssert.AreEqual(Enumerable.Repeat((byte)37, 48).ToArray(),
                File.ReadAllBytes(Path.Combine(outputFolder, "Fixture retry - Recovered song.mp3")));

            var pagedTracks = Enumerable.Range(1, 258).Select(index => new SpotifyPlaylistTrack(
                "spotify:track:fixture-page" + index, "Fixture paged", "Page " + index, "", 180_000)).ToArray();
            var paged = await api.StartDownloadAsync(playlist with { Id = "pages" }, pagedTracks, ".mp3", 20, cancellationToken: token);
            var pagedResult = await monitor.WaitForCompletionAsync(paged, api.GetJobAsync, cancellationToken: token);
            Assert.AreEqual("completed", pagedResult.State);
            Assert.IsTrue(pagedResult.Tracks.All(track => track.State == "not_found"),
                "All eligible first-pass interruptions must receive the terminal second-pass result.");
            Assert.IsTrue(File.Exists(Path.Combine(root, "retry-page-reply-dropped.txt")),
                "The fixture must drop the response after accepting the first full retry page.");
            var playlistOrder = pagedTracks.Select(track => track.Title).ToArray();
            CollectionAssert.AreEqual(playlistOrder.Concat(playlistOrder).ToArray(),
                File.ReadLines(Path.Combine(root, "retry-page-attempts.jsonl")).Select(line => JsonSerializer.Deserialize<string>(line)).ToArray());

            var resume = Path.Combine(root, "resume-queries");
            File.Delete(resume);
            await queryBroker.SearchAsync(new("fixture restrict", TimeSpan.FromSeconds(1), Fresh: true), token);
            var held = await api.StartDownloadAsync(playlist,
                [new("spotify:track:fixture-held", "Queued fixture", "Cancel me", "", 120_000)],
                ".mp3", 1, cancellationToken: token);
            while (true)
            {
                var current = await api.GetJobAsync(held.Id, token);
                if (current?.Tracks[0].Message.Contains("Waiting for Soulseek to reconnect safely", StringComparison.Ordinal) == true) break;
                await Task.Delay(30, token);
            }
            await api.CancelAsync(held.Id, token);
            var cancelled = await monitor.WaitForCompletionAsync(held, api.GetJobAsync, cancellationToken: token);
            Assert.AreEqual("cancelled", cancelled.State);
            File.WriteAllText(resume, "");
            await queryBroker.SearchAsync(new("fixture after cancellation", TimeSpan.FromSeconds(1)), token);
            Assert.IsFalse(File.ReadLines(Path.Combine(root, "queries.jsonl")).Any(line => line.Contains("Queued fixture Cancel me")));
            Assert.AreEqual(4, File.ReadAllLines(transfers).Length, "A cancelled decision must never reach the transfer method.");
            Assert.AreEqual(0, Directory.EnumerateFiles(outputFolder, "*.partial").Count());

            var reconnect = await api.StartDownloadAsync(playlist,
                [new("spotify:track:fixture-reconnect", "Fixture reconnect", "Survival test", "", 120_000)],
                ".mp3", 1, cancellationToken: token);
            while (true)
            {
                var current = await api.GetJobAsync(reconnect.Id, token);
                if (current?.Tracks[0].Message.Contains("Waiting for Soulseek to reconnect safely", StringComparison.Ordinal) == true) break;
                if (current?.State == "completed") Assert.Fail("The parent download watchdog interrupted its reconnect wait.");
                await Task.Delay(30, token);
            }
            // The fixture's active-search watchdog is 2.5 seconds, shorter than this connection wait.
            await Task.Delay(2700, token);
            Assert.AreEqual("searching", (await api.GetJobAsync(reconnect.Id, token))?.Tracks[0].State);
            await api.CancelAsync(reconnect.Id, token);
            Assert.AreEqual("cancelled", (await monitor.WaitForCompletionAsync(reconnect, api.GetJobAsync, cancellationToken: token)).State);
            Assert.AreEqual(4, File.ReadAllLines(transfers).Length);
        }
        finally
        {
            lifetime.Cancel();
            resumedLifetime.Cancel();
            await pumpTask;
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
