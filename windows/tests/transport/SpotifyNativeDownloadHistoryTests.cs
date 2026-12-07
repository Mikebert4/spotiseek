using System.Diagnostics;
using System.Text.Json.Nodes;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SpotifyNativeDownloadHistoryTests
{
    private const string Uri = "spotify:track:fixture";
    private const string Format = ".mp3";
    private static readonly SpotifyTrackMetadata Track = new("LUCØ", "Superstar", 210_000);
    private static readonly SpotifyTrackSearchRequest Request = new(Track, Format);
    private static readonly SoulseekTrackSource Peer = new("fixture-peer", @"Music\LUCØ - Superstar.mp3", 8, 210,
        true, 10, "320", Format);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task NodeAndNativeShareExactFileStampsAndKeepTheVersionOneMetadata()
    {
        if (!TestContext.Properties.TryGetValue("WorkerRuntime", out var path) || path is not string runtime)
        {
            Assert.Inconclusive("Set --test-parameter WorkerRuntime to run the Node history round trip.");
            return;
        }
        using var fixture = new Fixture();
        var source = fixture.WriteSource();
        File.SetLastWriteTimeUtc(source, new DateTime(2026, 10, 10, 11, 0, 0, DateTimeKind.Utc).AddTicks(2_579_123));
        await RunNodeAsync(runtime, fixture, """
            const [runtime, history, source] = process.argv.slice(1);
            const path = require('node:path');
            const fs = require('node:fs');
            const { DownloadHistory } = require(path.join(runtime, 'download-history.js'));
            new DownloadHistory(history).record('spotify:track:fixture', '.mp3', source, {
              fixtureTag: 'kept', source: {user: 'fixture-peer', file: 'fixture.mp3', size: 8, duration: 210}
            });
            const document = JSON.parse(fs.readFileSync(history, 'utf8'));
            document.extra = { source: 'synthetic' };
            fs.writeFileSync(history, JSON.stringify(document));
            """, source);

        string copied;
        using (var native = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            var result = await native.ReuseAsync(fixture.In(fixture.Second), Request, fixture.Deadline);
            Assert.IsNotNull(result);
            Assert.AreEqual(SpotifyDownloadFileStatus.Copied, result.Status);
            copied = result.Path;
            Assert.AreEqual(Path.GetFileName(source), Path.GetFileName(copied));
            CollectionAssert.AreEqual(await File.ReadAllBytesAsync(source), await File.ReadAllBytesAsync(copied));
        }

        await RunNodeAsync(runtime, fixture, """
            const [runtime, history, copy] = process.argv.slice(1);
            const assert = require('node:assert/strict');
            const path = require('node:path');
            const { DownloadHistory } = require(path.join(runtime, 'download-history.js'));
            const state = new DownloadHistory(history);
            assert.equal(state.data.extra.source, 'synthetic');
            const records = state.data.tracks['spotify:track:fixture|.mp3'];
            assert.equal(records.length, 2);
            assert.equal(records[0].fixtureTag, 'kept');
            assert.equal(records[1].source.duration, 210);
            assert.ok(records.every(record => state.valid(record)));
            assert.equal(state.find('spotify:track:fixture', '.mp3', path.dirname(copy)).path, copy);
            """, copied);
    }

    [TestMethod]
    [DataRow("skip")]
    [DataRow("download")]
    [DataRow("copy")]
    public async Task CrossPlaylistPolicyUsesOnlyKnownValidFiles(string action)
    {
        using var fixture = new Fixture();
        var source = fixture.WriteSource();
        using var native = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        Assert.IsNull(await native.ReuseAsync(fixture.In(fixture.Second, action), Request, fixture.Deadline));
        await native.RecordCompletedAsync(Uri, Format, source, Peer, null);

        var result = await native.ReuseAsync(fixture.In(fixture.Second, action), Request, fixture.Deadline);

        SpotifyDownloadFileStatus? expected = action switch
        {
            "copy" => SpotifyDownloadFileStatus.Copied,
            "skip" => SpotifyDownloadFileStatus.ExistsElsewhere,
            _ => null
        };
        Assert.AreEqual(expected, result?.Status);
        if (expected == SpotifyDownloadFileStatus.Copied)
        {
            Assert.AreEqual(Path.Combine(fixture.Second, Path.GetFileName(source)), result?.Path);
            CollectionAssert.AreEqual(await File.ReadAllBytesAsync(source), await File.ReadAllBytesAsync(result!.Path));
            CollectionAssert.AreEqual(new[] { result.Path }, Directory.GetFiles(fixture.Second));
        }
        else Assert.IsEmpty(Directory.GetFiles(fixture.Second));
    }

    [TestMethod]
    [DataRow("mtime")]
    [DataRow("size")]
    [DataRow("missing")]
    public async Task HistoryDoesNotReuseAMissingOrChangedSourceAcrossFolders(string change)
    {
        using var fixture = new Fixture();
        var source = fixture.WriteSource();
        using var native = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await native.RecordCompletedAsync(Uri, Format, source, Peer, null);
        if (change == "mtime") File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddSeconds(2));
        if (change == "size") File.WriteAllBytes(source, [1]);
        if (change == "missing") File.Delete(source);

        Assert.IsNull(await native.ReuseAsync(fixture.In(fixture.Second), Request, fixture.Deadline));
        Assert.IsEmpty(Directory.GetFiles(fixture.Second));
    }

    [TestMethod]
    public async Task AChangedSameFolderFileStillCountsAsExistingAndKeepsItsName()
    {
        using var fixture = new Fixture();
        var source = fixture.WriteSource();
        using var native = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await native.RecordCompletedAsync(Uri, Format, source, Peer, null);
        var changed = new byte[] { 42 };
        await File.WriteAllBytesAsync(source, changed);

        var result = await native.ReuseAsync(fixture.In(fixture.First, "download"), Request, fixture.Deadline);

        Assert.AreEqual(SpotifyDownloadFileStatus.Exists, result?.Status);
        Assert.AreEqual(source, result?.Path);
        CollectionAssert.AreEqual(changed, await File.ReadAllBytesAsync(source));
        var updated = Read(fixture.Paths.DownloadHistory)["tracks"]![$"{Uri}|{Format}"]![0]!;
        Assert.IsNull(updated["source"], "A changed local file must not inherit an old peer identity.");
    }

    [TestMethod]
    [DataRow("record")]
    [DataRow("feedback")]
    public async Task RejectedSourceIsNeverCopiedAndIsFlaggedInItsCurrentFolder(string kind)
    {
        using var fixture = new Fixture();
        var source = fixture.WriteSource();
        using (var native = SpotifyNativeDownloadHistory.Open(fixture.Paths))
            await native.RecordCompletedAsync(Uri, Format, source, Peer, null);
        var request = Request;
        if (kind == "record")
        {
            var document = Read(fixture.Paths.DownloadHistory);
            document["tracks"]![$"{Uri}|{Format}"]![0]!["rejected"] = true;
            File.WriteAllText(fixture.Paths.DownloadHistory, document.ToJsonString());
        }
        else
            request = Request with { Feedback = new TrackMatchFeedback(Rejected: [
                new TrackMatchFeedbackEntry(Signature: SpotifyTrackMatcher.Signature(Peer))
            ]) };
        using var reopened = SpotifyNativeDownloadHistory.Open(fixture.Paths);

        Assert.IsNull(await reopened.ReuseAsync(fixture.In(fixture.Second), request, fixture.Deadline));
        await Assert.ThrowsExactlyAsync<SpotifyRejectedDownloadException>(() =>
            reopened.ReuseAsync(fixture.In(fixture.First), request, fixture.Deadline));
        Assert.IsEmpty(Directory.GetFiles(fixture.Second));
        CollectionAssert.AreEqual(Fixture.Payload, await File.ReadAllBytesAsync(source));
    }

    [TestMethod]
    public async Task FailedAtomicHistorySaveKeepsDiskAndInMemoryRecordsUnchanged()
    {
        using var fixture = new Fixture();
        using var native = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var source = fixture.WriteSource();
        await native.RecordCompletedAsync(Uri, Format, source, Peer, null);
        var saved = await File.ReadAllBytesAsync(fixture.Paths.DownloadHistory);
        const string otherTrack = "spotify:track:uncommitted";
        using (File.Open(fixture.Paths.DownloadHistory, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await Assert.ThrowsAsync<Exception>(() => native.RecordCompletedAsync(otherTrack, Format, source, Peer, null));
            Assert.IsTrue(failure is IOException or UnauthorizedAccessException);
        }

        CollectionAssert.AreEqual(saved, await File.ReadAllBytesAsync(fixture.Paths.DownloadHistory));
        Assert.IsNull(await native.ReuseAsync(new(otherTrack, fixture.Second), Request, fixture.Deadline));
        Assert.IsEmpty(Directory.GetFiles(fixture.Paths.Root, "*.tmp"));
    }

    [TestMethod]
    public void OpeningRequiresTheWorkerLeaseAndRejectsCorruptHistoryWithoutReplacingIt()
    {
        using var fixture = new Fixture();
        using (fixture.Paths.AcquireWorkerLease())
            Assert.ThrowsExactly<IOException>(() => SpotifyNativeDownloadHistory.Open(fixture.Paths));
        var corrupt = new byte[] { 123, 42, 125 };
        File.WriteAllBytes(fixture.Paths.DownloadHistory, corrupt);

        Assert.ThrowsExactly<InvalidDataException>(() => SpotifyNativeDownloadHistory.Open(fixture.Paths));
        CollectionAssert.AreEqual(corrupt, File.ReadAllBytes(fixture.Paths.DownloadHistory));
        using var released = fixture.Paths.AcquireWorkerLease();
    }

    [TestMethod]
    public async Task HistoryCanTakeTheExistingWindowLeaseWithoutOpeningASecondWriter()
    {
        using var fixture = new Fixture();
        FileStream? windowLease = fixture.Paths.AcquireWorkerLease();
        try
        {
            using (var native = SpotifyNativeDownloadHistory.TakeWindowLease(fixture.Paths, ref windowLease))
            {
                Assert.IsNull(windowLease);
                Assert.ThrowsExactly<IOException>(() => fixture.Paths.AcquireWorkerLease());
                await native.RecordCompletedAsync(Uri, Format, fixture.WriteSource(), Peer, null);
            }
            using var reacquired = fixture.Paths.AcquireWorkerLease();
        }
        finally { windowLease?.Dispose(); }
    }

    [TestMethod]
    public async Task ConcurrentLibraryJobsUseOneTransferAndRestartCanReuseTheSavedResult()
    {
        using var fixture = new Fixture();
        var attempts = 0;
        var broker = new ScriptedBroker();
        using (var native = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker),
                async (_, destination, budget, report, token, partials, commit, hashes) =>
                {
                    Interlocked.Increment(ref attempts);
                    using var body = new MemoryStream(Fixture.Payload);
                    return await SoulseekFileReceiver.ReceiveAsync(body, body.Length, destination, budget, report, token, partials, commit, hashes);
                }, history: native);
            var search = Request with { Context = new SpotifyTrackSearchContext(Results: [Peer]) };
            var result = await batch.RunAsync([
                new(search, Identity: fixture.In(fixture.First)), new(search, Identity: fixture.In(fixture.Second))
            ], 2, cancellationToken: fixture.Deadline);

            CollectionAssert.AreEquivalent(new SpotifyDownloadFileStatus?[]
                { SpotifyDownloadFileStatus.Downloaded, SpotifyDownloadFileStatus.Copied },
                result.Select(item => item.Receipt).ToArray());
            Assert.AreEqual(1, attempts);
            Assert.AreEqual(0, broker.CallCount);
            foreach (var item in result)
            {
                Assert.IsNotNull(item.Path);
                CollectionAssert.AreEqual(Fixture.Payload, await File.ReadAllBytesAsync(item.Path));
            }
        }
        using var reopened = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var reused = await reopened.ReuseAsync(fixture.In(fixture.First, "download"), Request, fixture.Deadline);
        Assert.AreEqual(SpotifyDownloadFileStatus.Exists, reused?.Status);
    }

    [TestMethod]
    public async Task ACompletedFileWithAnUncommittedHistoryEntryIsRecognisedOnTheNextRun()
    {
        using var fixture = new Fixture();
        using var native = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await native.RecordCompletedAsync("spotify:track:other", Format, fixture.WriteSource(), null, null);
        var attempts = 0;
        var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(new ScriptedBroker()),
            async (_, destination, budget, report, token, partials, commit, hashes) =>
            {
                Interlocked.Increment(ref attempts);
                using var body = new MemoryStream(Fixture.Payload);
                return await SoulseekFileReceiver.ReceiveAsync(body, body.Length, destination, budget, report, token, partials, commit, hashes);
            }, history: native);
        var item = new SpotifyNativeDownloadItem(Request with { Context = new SpotifyTrackSearchContext(Results: [Peer]) },
            Identity: fixture.In(fixture.Second));
        using (File.Open(fixture.Paths.DownloadHistory, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var completed = (await batch.RunAsync([item], 1, cancellationToken: fixture.Deadline))[0];
            Assert.AreEqual(SpotifyDownloadFileStatus.Downloaded, completed.Receipt);
            Assert.AreEqual("HISTORY_ERROR", completed.Error?.Code);
            Assert.IsNotNull(completed.Path);
            CollectionAssert.AreEqual(Fixture.Payload, await File.ReadAllBytesAsync(completed.Path));
        }

        var recovered = (await batch.RunAsync([item], 1, cancellationToken: fixture.Deadline))[0];
        Assert.AreEqual(SpotifyDownloadFileStatus.Exists, recovered.Receipt);
        Assert.IsNull(recovered.Error);
        Assert.AreEqual(1, attempts);
        Assert.IsNotNull(Read(fixture.Paths.DownloadHistory)["tracks"]![$"{Uri}|{Format}"]);
    }

    private static JsonNode Read(string path) => JsonNode.Parse(File.ReadAllText(path))!;

    private static async Task RunNodeAsync(string runtime, Fixture fixture, string script, string path)
    {
        var start = new ProcessStartInfo("node.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(runtime);
        start.ArgumentList.Add(fixture.Paths.DownloadHistory);
        start.ArgumentList.Add(path);
        start.Environment["SPOTIFYSEEK_DATA_ROOT"] = fixture.Paths.Root;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the Node history fixture.");
        using var output = process.StandardOutput;
        using var error = process.StandardError;
        var outputText = output.ReadToEndAsync();
        var errorText = error.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(fixture.Deadline);
            Assert.AreEqual(0, process.ExitCode, (await errorText) + (await outputText));
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("spotifyseek-history-fixture-").FullName;
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(10));
        public static byte[] Payload { get; } = [2, 3, 5, 7, 11, 13, 17, 19];
        public SpotifySeekDataPaths Paths { get; }
        public string First { get; }
        public string Second { get; }
        public CancellationToken Deadline => _deadline.Token;

        public Fixture()
        {
            Paths = SpotifySeekDataPaths.FromArguments(_root);
            Directory.CreateDirectory(Paths.Root);
            First = Directory.CreateDirectory(Path.Combine(_root, "First")).FullName;
            Second = Directory.CreateDirectory(Path.Combine(_root, "Second")).FullName;
        }

        public string WriteSource()
        {
            var path = Path.Combine(First, "Original LUCØ recording.mp3");
            File.WriteAllBytes(path, Payload);
            return path;
        }

        public SpotifyNativeDownloadIdentity In(string directory, string action = "copy") => new(Uri, directory, action);

        public void Dispose()
        {
            _deadline.Cancel();
            _deadline.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
