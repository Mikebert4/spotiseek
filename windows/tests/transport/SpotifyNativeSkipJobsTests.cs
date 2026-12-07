using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SpotifyNativeSkipJobsTests
{
    private const string Uri = "spotify:track:skip-fixture";
    private static readonly SpotifyPlaylist Playlist = new("p1", "Playlist 1", "fixture", false, null);
    private static readonly SpotifyPlaylist OtherPlaylist = Playlist with { Id = "p2", Name = "Playlist 2" };
    private static readonly SpotifyPlaylistTrack Track = new(Uri, "Fixture Artist", "Song", "Fixture Album", 200_000);
    private static readonly byte[] Payload = [1, 2, 3, 4, 5, 6, 7, 8];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task SkipDrainsBothMatchingTransfersAndQueuedRowsWhileAnUnrelatedSongCompletes()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var started = Signal();
        var cleaning = Signal();
        var release = Signal();
        var opened = new ConcurrentQueue<string?>();
        var heldCount = 0;
        var cleanupCount = 0;
        await using var jobs = Host(history, (source, path, budget, progress, token, journal, commit, hashes) =>
            SpotifySongFilePublisher.PublishAsync(path, async (stream, stop) =>
            {
                opened.Enqueue(source.User);
                if (source.User != "unrelated-peer")
                {
                    await stream.WriteAsync(Payload.AsMemory(0, 4), stop);
                    budget.RecordProgress(4);
                    progress(4);
                    if (Interlocked.Increment(ref heldCount) == 2) started.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, stop); }
                    finally
                    {
                        if (Interlocked.Increment(ref cleanupCount) == 2) cleaning.TrySetResult();
                        await release.Task.WaitAsync(fixture.Deadline);
                    }
                }
                else await stream.WriteAsync(Payload, stop);
            }, token, journal: journal, commit: commit, rejectedHashes: hashes));
        var first = jobs.Start(Playlist, [fixture.Song(), fixture.Song(), fixture.Song("Unrelated", "spotify:track:unrelated")], 1);
        var second = jobs.Start(OtherPlaylist, [fixture.Song(format: ".flac", folder: fixture.Second)], 1);
        try
        {
            await started.Task.WaitAsync(fixture.Deadline);
            var skip = jobs.SetSkippedAsync(Track, true, fixture.Deadline);
            await cleaning.Task.WaitAsync(fixture.Deadline);
            Assert.IsFalse(skip.IsCompleted);
            Assert.AreEqual("skipping", (await fixture.UntilAsync(() => jobs.Read(first.Id)!, row =>
                row.Tracks[0].State == "skipping")).Tracks[0].State);
            Assert.AreEqual(Uri, jobs.ReadSkippedSongs().Tracks.Single().Uri);
            Assert.AreEqual(1, Directory.GetFiles(fixture.First).Length);
            Assert.AreEqual(1, Directory.GetFiles(fixture.Second).Length);
            release.TrySetResult();
            var saved = await skip.WaitAsync(fixture.Deadline);
            var result = await fixture.FinishAsync(jobs, first);
            var other = await fixture.FinishAsync(jobs, second);
            CollectionAssert.AreEqual(new[] { "skipped", "skipped", "complete" }, result.Tracks.Select(row => row.State).ToArray());
            Assert.AreEqual(3, result.Processed);
            Assert.AreEqual("skipped", other.Tracks.Single().State);
            Assert.AreEqual(3, opened.Count);
            CollectionAssert.AreEquivalent(new[] { "peer-mp3", "peer-flac", "unrelated-peer" }, opened.ToArray());
            Assert.IsEmpty(Directory.GetFiles(fixture.Second));
            CollectionAssert.AreEqual(new[] { Path.Combine(fixture.First, "Fixture Artist - Unrelated.mp3") },
                Directory.GetFiles(fixture.First));
            var durable = JsonNode.Parse(await File.ReadAllTextAsync(fixture.Paths.SkippedSongs, fixture.Deadline))!;
            Assert.AreEqual(saved.Revision, durable["revision"]!.GetValue<long>());
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task UnskipDuringCleanupAppliesToFutureAdmissionWithoutRevivingStoppedWork()
    {
        using var fixture = new Fixture();
        var started = Signal();
        var stopping = Signal();
        var release = Signal();
        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            await using var jobs = Host(history, async (_, _, _, _, token, _, _, _) =>
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally
                {
                    stopping.TrySetResult();
                    await release.Task.WaitAsync(fixture.Deadline);
                }
                throw new InvalidOperationException("Cancelled fixture should not have finished normally.");
            });
            var job = jobs.Start(Playlist, [fixture.Song()], 1);
            try
            {
                await started.Task.WaitAsync(fixture.Deadline);
                var pendingSkip = jobs.SetSkippedAsync(Track, true, fixture.Deadline);
                await stopping.Task.WaitAsync(fixture.Deadline);
                var unskipped = await jobs.SetSkippedAsync(Track, false, fixture.Deadline);
                Assert.IsFalse(pendingSkip.IsCompleted);
                Assert.IsEmpty(unskipped.Tracks);
                release.TrySetResult();
                var stale = await pendingSkip.WaitAsync(fixture.Deadline);
                var gate = new SpotifySkippedSongsSnapshotGate();
                Assert.IsTrue(gate.TryApply(unskipped));
                Assert.IsFalse(gate.TryApply(stale));
                Assert.AreEqual("skipped", (await fixture.FinishAsync(jobs, job)).Tracks.Single().State);
            }
            finally { release.TrySetResult(); }
        }

        using var reopened = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await using var restarted = Host(reopened, Publish);
        Assert.IsEmpty(restarted.ReadSkippedSongs().Tracks);
        var rerun = await fixture.FinishAsync(restarted, restarted.Start(Playlist, [fixture.Song()], 1));
        Assert.AreEqual("complete", rerun.Tracks.Single().State);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ACompletedRenameWinsOnlyIfItPrecedesTheSavedSkip(bool alreadyPublished)
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var atBoundary = Signal();
        var release = Signal();
        await using var jobs = Host(history, async (_, path, _, _, token, journal, commit, hashes) =>
        {
            var receipt = await SpotifySongFilePublisher.PublishAsync(path,
                (stream, stop) => stream.WriteAsync(Payload, stop).AsTask(), token,
                beforeCommit: alreadyPublished ? null : () =>
                {
                    atBoundary.TrySetResult();
                    release.Task.WaitAsync(fixture.Deadline).GetAwaiter().GetResult();
                }, journal: journal, commit: commit, rejectedHashes: hashes);
            if (alreadyPublished)
            {
                atBoundary.TrySetResult();
                await release.Task.WaitAsync(fixture.Deadline);
            }
            return receipt;
        });
        var job = jobs.Start(Playlist, [fixture.Song()], 1);
        try
        {
            await atBoundary.Task.WaitAsync(fixture.Deadline);
            Assert.AreEqual(alreadyPublished, File.Exists(fixture.SongPath));
            var saved = jobs.SetSkippedAsync(Track, true, fixture.Deadline);
            await fixture.UntilAsync(jobs.ReadSkippedSongs, value => value.Tracks.Count == 1);
            Assert.IsFalse(saved.IsCompleted);
            release.TrySetResult();
            await saved.WaitAsync(fixture.Deadline);
            var result = await fixture.FinishAsync(jobs, job);
            Assert.AreEqual(alreadyPublished ? "complete" : "skipped", result.Tracks.Single().State);
            Assert.AreEqual(alreadyPublished, File.Exists(fixture.SongPath));
            Assert.AreEqual(alreadyPublished, File.Exists(fixture.Paths.DownloadHistory));
            Assert.AreEqual(alreadyPublished ? 1 : 0, Directory.GetFiles(fixture.First).Length);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task SaveFailureLeavesTheActiveSongRunningAndPreservesTheOldSkipState()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var started = Signal();
        var release = Signal();
        var cancelled = Signal();
        await using var jobs = Host(history, async (source, path, budget, progress, token, journal, commit, hashes) =>
        {
            using var observer = token.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return await Publish(source, path, budget, progress, token, journal, commit, hashes);
        });
        var existing = await jobs.SetSkippedAsync(new("spotify:track:old", "Fixture Artist", "Old", "", 0), true,
            fixture.Deadline);
        using var fileLock = File.Open(fixture.Paths.SkippedSongs, FileMode.Open, FileAccess.Read, FileShare.Read);
        var job = jobs.Start(Playlist, [fixture.Song()], 1);
        try
        {
            await started.Task.WaitAsync(fixture.Deadline);
            await Assert.ThrowsAsync<IOException>(() => jobs.SetSkippedAsync(Track, true, fixture.Deadline));
            Assert.IsFalse(cancelled.Task.IsCompleted);
            Assert.AreEqual(existing.Revision, jobs.ReadSkippedSongs().Revision);
            Assert.AreEqual("spotify:track:old", jobs.ReadSkippedSongs().Tracks.Single().Uri);
            Assert.IsEmpty(Directory.GetFiles(fixture.Paths.Root, "*.tmp"));
            release.TrySetResult();
            Assert.AreEqual("complete", (await fixture.FinishAsync(jobs, job)).Tracks.Single().State);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task SkippingAReviewBlocksBothActionsAndLeavesTheSuggestionsAndFeedbackIntact()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var reviewItem = fixture.Song(uncertain: true);
        var source = reviewItem.Item.Search.Context!.Results!.Single();
        var broker = new ScriptedBroker((_, _) => Task.FromResult(new SpotifySeekSearchResponse([source],
            TimeSpan.Zero, TimeSpan.Zero, false)));
        await using var jobs = Host(history, Publish, broker);
        var first = await fixture.FinishAsync(jobs, jobs.Start(Playlist, [reviewItem], 1));
        Assert.AreEqual("needs_review", first.Tracks.Single().State);
        var pending = jobs.ReadReviews().Single();

        await jobs.SetSkippedAsync(Track, true, fixture.Deadline);
        Assert.ThrowsExactly<InvalidOperationException>(() => jobs.ApproveReview(pending.Id, pending.Candidates.Single().Id));
        Assert.ThrowsExactly<InvalidOperationException>(() => jobs.RejectReview(pending.Id));
        var repeat = await fixture.FinishAsync(jobs, jobs.Start(OtherPlaylist, [reviewItem], 1));
        Assert.AreEqual("skipped", repeat.Tracks.Single().State);
        Assert.AreEqual(pending.Id, jobs.ReadReviews().Single().Id);
        Assert.IsEmpty(history.MatchReviews.ReadFeedback(Uri).Rejected!);
        Assert.IsFalse(File.Exists(fixture.SongPath));
        await jobs.SetSkippedAsync(Track, false, fixture.Deadline);
        var approved = await fixture.FinishAsync(jobs, jobs.ApproveReview(pending.Id, pending.Candidates.Single().Id));
        Assert.AreEqual("complete", approved.Tracks.Single().State);
    }

    [TestMethod]
    public async Task SkippingAnActiveReviewSearchRetainsTheReviewAndDiscardsItsLateResult()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var item = fixture.Song(uncertain: true);
        var source = item.Item.Search.Context!.Results!.Single();
        var started = Signal();
        var stopped = Signal();
        var release = Signal();
        var broker = new ScriptedBroker(async (request, token) =>
        {
            if (request.Fresh)
            {
                using var notify = token.Register(() => stopped.TrySetResult());
                started.TrySetResult();
                await release.Task.WaitAsync(fixture.Deadline);
            }
            return new([source], TimeSpan.Zero, TimeSpan.Zero, false);
        });
        var calls = 0;
        await using var jobs = Host(history, (peer, path, budget, progress, token, journal, commit, hashes) =>
        {
            Interlocked.Increment(ref calls);
            return Publish(peer, path, budget, progress, token, journal, commit, hashes);
        }, broker);
        await fixture.FinishAsync(jobs, jobs.Start(Playlist, [item], 1));
        var review = jobs.ReadReviews().Single();
        var approval = jobs.ApproveReview(review.Id, review.Candidates.Single().Id);
        try
        {
            await started.Task.WaitAsync(fixture.Deadline);
            var skip = jobs.SetSkippedAsync(Track, true, fixture.Deadline);
            await stopped.Task.WaitAsync(fixture.Deadline);
            Assert.IsFalse(skip.IsCompleted);
            release.TrySetResult();
            await skip.WaitAsync(fixture.Deadline);
            Assert.AreEqual("skipped", (await fixture.FinishAsync(jobs, approval)).Tracks.Single().State);
            Assert.AreEqual(review.Id, jobs.ReadReviews().Single().Id);
            Assert.IsEmpty(history.MatchReviews.ReadFeedback(Uri).Accepted!);
            Assert.AreEqual(0, calls);
            Assert.IsFalse(File.Exists(fixture.SongPath));
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task SkipAfterApprovedPublicationKeepsTheFileAndDefersReviewFinalisation()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var item = fixture.Song(uncertain: true);
        var source = item.Item.Search.Context!.Results!.Single();
        var broker = new ScriptedBroker((_, _) => Task.FromResult(new SpotifySeekSearchResponse([source],
            TimeSpan.Zero, TimeSpan.Zero, false)));
        var published = Signal();
        var release = Signal();
        var transfers = 0;
        await using var jobs = Host(history, async (peer, path, budget, progress, token, journal, commit, hashes) =>
        {
            Interlocked.Increment(ref transfers);
            var receipt = await Publish(peer, path, budget, progress, token, journal, commit, hashes);
            published.TrySetResult();
            await release.Task.WaitAsync(fixture.Deadline);
            return receipt;
        }, broker);
        await fixture.FinishAsync(jobs, jobs.Start(Playlist, [item], 1));
        var review = jobs.ReadReviews().Single();
        var approval = jobs.ApproveReview(review.Id, review.Candidates.Single().Id);
        try
        {
            await published.Task.WaitAsync(fixture.Deadline);
            Assert.IsTrue(File.Exists(fixture.SongPath));
            var skip = jobs.SetSkippedAsync(Track, true, fixture.Deadline);
            await fixture.UntilAsync(jobs.ReadSkippedSongs, state => state.Tracks.Count == 1);
            release.TrySetResult();
            await skip.WaitAsync(fixture.Deadline);

            Assert.AreEqual("complete", (await fixture.FinishAsync(jobs, approval)).Tracks.Single().State);
            Assert.AreEqual(review.Id, jobs.ReadReviews().Single().Id);
            Assert.IsEmpty(history.MatchReviews.ReadFeedback(Uri).Accepted!);
            CollectionAssert.AreEqual(Payload, await File.ReadAllBytesAsync(fixture.SongPath, fixture.Deadline));

            await jobs.SetSkippedAsync(Track, false, fixture.Deadline);
            var recovered = await fixture.FinishAsync(jobs, jobs.ApproveReview(review.Id, review.Candidates.Single().Id));
            Assert.AreEqual("exists", recovered.Tracks.Single().State);
            Assert.AreEqual(1, transfers);
            Assert.IsEmpty(jobs.ReadReviews());
            Assert.AreEqual(SpotifyTrackMatcher.SourceKey(source), history.MatchReviews.ReadFeedback(Uri).Accepted!.Single().Key);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task ClosingWaitsForACommittedSkipAndLetsNoNewMutationStart()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var started = Signal();
        var cleaning = Signal();
        var release = Signal();
        await using var jobs = Host(history, async (_, _, _, _, token, _, _, _) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally
            {
                cleaning.TrySetResult();
                await release.Task.WaitAsync(fixture.Deadline);
            }
            throw new InvalidOperationException("Cancelled fixture should not have finished normally.");
        });
        var job = jobs.Start(Playlist, [fixture.Song()], 1);
        try
        {
            await started.Task.WaitAsync(fixture.Deadline);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(fixture.Deadline);
            var saved = jobs.SetSkippedAsync(Track, true, caller.Token);
            await cleaning.Task.WaitAsync(fixture.Deadline);
            caller.Cancel();
            var closing = jobs.DisposeAsync().AsTask();
            Assert.IsFalse(closing.IsCompleted);
            Assert.IsFalse(saved.IsCompleted);
            Assert.ThrowsExactly<ObjectDisposedException>(() => jobs.SetSkippedAsync(Track, false, fixture.Deadline));
            release.TrySetResult();
            await closing.WaitAsync(fixture.Deadline);
            Assert.AreEqual(Uri, (await saved.WaitAsync(fixture.Deadline)).Tracks.Single().Uri);
            Assert.AreEqual("cancelled", jobs.Read(job.Id)?.State);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task ACorruptSkipFilePreventsTransfersAndIsPreserved()
    {
        using var fixture = new Fixture();
        const string corrupt = """{"version":1,"revision":7,"tracks":[null]}""";
        await File.WriteAllTextAsync(fixture.Paths.SkippedSongs, corrupt, fixture.Deadline);
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var calls = 0;
        await using var jobs = Host(history, (_, _, _, _, _, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("No transfer expected.");
        });
        var job = await fixture.FinishAsync(jobs, jobs.Start(Playlist, [fixture.Song()], 1));
        Assert.AreEqual("failed", job.Tracks.Single().State);
        Assert.AreEqual("Could not read the saved skip choices.", job.Tracks.Single().Message);
        Assert.AreEqual(0, calls);
        Assert.AreEqual(corrupt, await File.ReadAllTextAsync(fixture.Paths.SkippedSongs, fixture.Deadline));
    }

    [TestMethod]
    public async Task NativeAndNodeShareSkipChoicesAndRevisionsAcrossRestart()
    {
        if (!TestContext.Properties.TryGetValue("WorkerRuntime", out var path) || path is not string runtime)
        {
            Assert.Inconclusive("Set --test-parameter WorkerRuntime to run the Node skip-state round trip.");
            return;
        }
        using var fixture = new Fixture();
        await RunNodeAsync(runtime, fixture, """
            const path = require('node:path');
            const [runtime, filename] = process.argv.slice(1);
            const { SkippedSongs } = require(path.join(runtime, 'skipped-songs.js'));
            const skips = new SkippedSongs(filename);
            skips.set({uri: 'spotify:track:skip-fixture', artist: 'Fixture Artist', title: 'Song', skipped: true});
            """);
        long revision;
        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            await using var jobs = Host(history, Publish);
            var original = jobs.ReadSkippedSongs();
            Assert.AreEqual(Uri, original.Tracks.Single().Uri);
            original.Tracks.Single().Title = "Caller change";
            Assert.AreEqual("Song", jobs.ReadSkippedSongs().Tracks.Single().Title);
            Assert.AreEqual(original.Revision, (await jobs.SetSkippedAsync(Track, true, fixture.Deadline)).Revision);
            var skipped = await fixture.FinishAsync(jobs, jobs.Start(OtherPlaylist, [fixture.Song()], 1));
            Assert.AreEqual("skipped", skipped.Tracks.Single().State);
            Assert.IsFalse(File.Exists(fixture.SongPath));
            var next = await jobs.SetSkippedAsync(Track, false, fixture.Deadline);
            Assert.IsTrue(next.Revision > original.Revision);
            var another = new SpotifyPlaylistTrack("spotify:track:other-fixture", "Fixture Artist", "Another", "", 200_000);
            revision = (await jobs.SetSkippedAsync(another, true, fixture.Deadline)).Revision;
            Assert.IsTrue(revision > next.Revision);
        }

        await RunNodeAsync(runtime, fixture, """
            const path = require('node:path');
            const assert = require('node:assert/strict');
            const [runtime, filename, revision] = process.argv.slice(1);
            const { SkippedSongs } = require(path.join(runtime, 'skipped-songs.js'));
            const skips = new SkippedSongs(filename);
            assert.equal(skips.snapshot().revision, Number(revision));
            assert.equal(skips.has('spotify:track:skip-fixture'), false);
            assert.equal(skips.has('spotify:track:other-fixture'), true);
            assert.equal(skips.snapshot().tracks[0].title, 'Another');
            """, revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static SpotifyNativeDownloadJobs Host(SpotifyNativeDownloadHistory history, SoulseekDownloadAttempt download,
        ScriptedBroker? broker = null) => new(new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker ?? new()),
            download, history: history));

    private static Task<SpotifyDownloadFileStatus> Publish(SoulseekTrackSource source, string path,
        SoulseekTransferBudget budget, Action<long> progress, CancellationToken token, SpotifyPartialFileJournal? journal,
        Action<Action>? commit, IReadOnlyList<string>? hashes) => SpotifySongFilePublisher.PublishAsync(path,
            (stream, stop) => stream.WriteAsync(Payload, stop).AsTask(), token, journal: journal, commit: commit, rejectedHashes: hashes);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task RunNodeAsync(string runtime, Fixture fixture, string script, params string[] arguments)
    {
        var start = new ProcessStartInfo("node.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-e", script, runtime, fixture.Paths.SkippedSongs }.Concat(arguments))
            start.ArgumentList.Add(argument);
        start.Environment["SPOTIFYSEEK_DATA_ROOT"] = fixture.Paths.Root;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the Node skip fixture.");
        var error = process.StandardError.ReadToEndAsync(fixture.Deadline);
        try
        {
            await process.WaitForExitAsync(fixture.Deadline);
            Assert.AreEqual(0, process.ExitCode, await error);
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("spotifyseek-skip-fixture-").FullName;
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(15));
        public SpotifySeekDataPaths Paths { get; }
        public string First { get; }
        public string Second { get; }
        public string SongPath => Path.Combine(First, "Fixture Artist - Song.mp3");
        public CancellationToken Deadline => _deadline.Token;

        public Fixture()
        {
            Paths = SpotifySeekDataPaths.FromArguments(_root);
            Directory.CreateDirectory(Paths.Root);
            First = Directory.CreateDirectory(Path.Combine(_root, "First")).FullName;
            Second = Directory.CreateDirectory(Path.Combine(_root, "Second")).FullName;
        }

        public SpotifyNativeJobTrack Song(string title = "Song", string uri = Uri, string format = ".mp3",
            string? folder = null, bool uncertain = false)
        {
            var source = new SoulseekTrackSource(title == "Unrelated" ? "unrelated-peer" : "peer-" + format[1..],
                $@"Music\Fixture Artist - {title}{format}", 8, uncertain ? 192 : 200, true, 10, "320", format);
            var request = new SpotifyTrackSearchRequest(new("Fixture Artist", title, 200_000), format, Context: new(Results: [source]));
            return new(uri, new(request, Identity: new SpotifyNativeDownloadIdentity(uri, folder ?? First)));
        }

        public Task<SpotifyWorkerJobSnapshot> FinishAsync(SpotifyNativeDownloadJobs jobs, SpotifyWorkerJobSnapshot job) =>
            new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(5)).WaitForCompletionAsync(job,
                (id, _) => Task.FromResult(jobs.Read(id)), cancellationToken: Deadline);

        public async Task<T> UntilAsync<T>(Func<T> read, Func<T, bool> ready)
        {
            while (true)
            {
                var value = read();
                if (ready(value)) return value;
                await Task.Delay(5, Deadline);
            }
        }

        public void Dispose()
        {
            _deadline.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
