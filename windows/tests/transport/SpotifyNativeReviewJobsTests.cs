using System.Collections.Concurrent;
using System.Diagnostics;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SpotifyNativeReviewJobsTests
{
    private const string Uri = "spotify:track:fixture-review";
    private static readonly SpotifyTrackMetadata Track = new("Fixture Artist", "Song", 200_000, "Fixture Album");
    private static readonly SpotifyPlaylist Playlist = new("fixture-playlist", "Fixture playlist", "owner", false, 2);
    private static readonly SoulseekTrackSource Uncertain = new("review-peer", @"Music\Fixture Artist - Song.mp3",
        8, 192, true, 10, "320", ".mp3");
    private static readonly SoulseekTrackSource Better = new("other-peer", Uncertain.File, 8, 200, true, 10, "320", ".mp3");

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task AReviewAppearsDuringTheBatchAndTheSavedCandidateCanBeApprovedAfterRestart()
    {
        using var fixture = new Fixture();
        var held = Signal();
        SpotifyWorkerMatchReview saved;
        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            var broker = Broker(request => request.Query.Contains("Holding", StringComparison.OrdinalIgnoreCase)
                ? [Better with { File = @"Music\Fixture Artist - Holding.mp3" }] : [Uncertain]);
            await using var jobs = Host(history, broker, async (_, _, _, _, token, _, _, _) =>
            {
                held.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("Fixture transfer should be cancelled.");
            });
            var running = jobs.Start(Playlist, [fixture.Song(), fixture.Song("Holding", "spotify:track:holding")], 1);
            await held.Task.WaitAsync(fixture.Deadline);
            saved = jobs.ReadReviews().Single();
            var live = jobs.Read(running.Id)!;
            Assert.AreEqual("running", live.State);
            Assert.AreEqual(1, live.Processed);
            Assert.AreEqual("needs_review", live.Tracks[0].State);
            Assert.AreEqual(saved.Id, live.Tracks[0].ReviewId);
            Assert.IsTrue(saved.Candidates.Single().Score is >= 75 and < 90);
            Assert.IsFalse(File.Exists(fixture.SongPath));
            jobs.Cancel(running.Id);
            Assert.AreEqual("cancelled", (await fixture.WaitAsync(jobs, running)).State);
        }

        using var reopened = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var restartedBroker = Broker(_ => [Uncertain, Better]);
        var downloads = new ConcurrentQueue<string?>();
        await using var restarted = Host(reopened, restartedBroker, RecordDownload(downloads));
        var restored = restarted.ReadReviews().Single();
        Assert.AreEqual(saved.Id, restored.Id);
        Assert.AreEqual(saved.Candidates.Single().Id, restored.Candidates.Single().Id);
        var repeated = await fixture.WaitAsync(restarted, restarted.Start(Playlist, [fixture.Song()], 1));
        Assert.AreEqual(restored.Id, repeated.Tracks.Single().ReviewId);
        Assert.AreEqual(0, restartedBroker.CallCount, "An existing review should be reused before another search.");
        Assert.ThrowsExactly<ArgumentException>(() => restarted.ApproveReview(saved.Id, "unknown-candidate"));
        Assert.IsEmpty(downloads);
        var selected = await fixture.WaitAsync(restarted, restarted.ApproveReview(saved.Id, restored.Candidates.Single().Id));

        Assert.AreEqual("complete", selected.Tracks.Single().State);
        CollectionAssert.AreEqual(new[] { Uncertain.User }, downloads.ToArray());
        Assert.IsEmpty(restarted.ReadReviews());
        var learned = reopened.MatchReviews.ReadFeedback(Uri);
        Assert.AreEqual(SpotifyTrackMatcher.SourceKey(Uncertain), learned.Accepted?.Single().Key);
        Assert.IsTrue(File.Exists(fixture.SongPath));
        Assert.ThrowsExactly<InvalidOperationException>(() => restarted.RejectReview(saved.Id));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnUnavailableOrChangedApprovedFileCannotBeReplacedByAHighConfidenceAlternative(bool changed)
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var downloads = new ConcurrentQueue<string?>();
        var responses = new[] { Uncertain };
        await using var jobs = Host(history, Broker(_ => responses), RecordDownload(downloads));
        var first = await fixture.WaitAsync(jobs, jobs.Start(Playlist, [fixture.Song()], 1));
        var review = jobs.ReadReviews().Single();
        Assert.AreEqual(review.Id, first.Tracks.Single().ReviewId);
        responses = changed ? [Better, Uncertain with { Size = 16 }] : [Better];
        var approval = await fixture.WaitAsync(jobs, jobs.ApproveReview(review.Id, review.Candidates.Single().Id));

        Assert.AreEqual("failed", approval.Tracks.Single().State);
        StringAssert.Contains(approval.Tracks.Single().Message, "approved source is unavailable");
        Assert.AreEqual(review.Id, jobs.ReadReviews().Single().Id);
        Assert.IsEmpty(downloads);
        Assert.IsEmpty(history.MatchReviews.ReadFeedback(Uri).Accepted!);
        Assert.IsFalse(File.Exists(fixture.SongPath));
    }

    [TestMethod]
    public async Task ConcurrentReviewActionsConflictAndClosingACancelledApprovalLeavesTheReviewActionable()
    {
        using var fixture = new Fixture();
        var searching = Signal();
        SpotifyWorkerMatchReview review;
        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            var broker = new ScriptedBroker(async (request, token) =>
            {
                if (!request.Fresh) return Result([Uncertain]);
                searching.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("Fixture search should be cancelled.");
            });
            await using var jobs = Host(history, broker, RecordDownload(new()));
            await fixture.WaitAsync(jobs, jobs.Start(Playlist, [fixture.Song()], 1));
            review = jobs.ReadReviews().Single();
            var approval = jobs.ApproveReview(review.Id, review.Candidates.Single().Id);
            await searching.Task.WaitAsync(fixture.Deadline);

            Assert.ThrowsExactly<InvalidOperationException>(() => jobs.RejectReview(review.Id));
            Assert.ThrowsExactly<InvalidOperationException>(() => jobs.ApproveReview(review.Id, review.Candidates.Single().Id));
            Assert.IsEmpty(history.MatchReviews.ReadFeedback(Uri).Accepted!);
            Assert.IsEmpty(history.MatchReviews.ReadFeedback(Uri).Rejected!);
            await jobs.DisposeAsync().AsTask().WaitAsync(fixture.Deadline);
            Assert.AreEqual("cancelled", jobs.Read(approval.Id)?.State);
            Assert.IsFalse(File.Exists(fixture.SongPath));
        }

        using var reopened = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await using var restarted = Host(reopened, Broker(_ => [Uncertain]), RecordDownload(new()));
        Assert.AreEqual(review.Id, restarted.ReadReviews().Single().Id);
        var resumed = await fixture.WaitAsync(restarted, restarted.ApproveReview(review.Id, review.Candidates.Single().Id));
        Assert.AreEqual("complete", resumed.Tracks.Single().State);
    }

    [TestMethod]
    public async Task ARejectionRemainsLearnedIfTheFreshFollowupIsCancelled()
    {
        using var fixture = new Fixture();
        var searching = Signal();
        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            var broker = new ScriptedBroker(async (request, token) =>
            {
                if (!request.Fresh) return Result([Uncertain]);
                searching.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("Fixture search should be cancelled.");
            });
            await using var jobs = Host(history, broker, RecordDownload(new()));
            await fixture.WaitAsync(jobs, jobs.Start(Playlist, [fixture.Song()], 1));
            var review = jobs.ReadReviews().Single();
            var rejection = jobs.RejectReview(review.Id);
            await searching.Task.WaitAsync(fixture.Deadline);
            Assert.IsEmpty(jobs.ReadReviews());
            Assert.AreEqual(SpotifyTrackMatcher.Signature(Uncertain), history.MatchReviews.ReadFeedback(Uri).Rejected?.Single().Signature);
            jobs.Cancel(rejection.Id);
            Assert.AreEqual("cancelled", (await fixture.WaitAsync(jobs, rejection)).State);
        }

        using var reopened = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var downloads = new ConcurrentQueue<string?>();
        await using var restarted = Host(reopened, Broker(_ => [Uncertain, Better]), RecordDownload(downloads));
        var final = await fixture.WaitAsync(restarted, restarted.Start(Playlist, [fixture.Song()], 1));
        Assert.AreEqual("complete", final.Tracks.Single().State);
        Assert.IsEmpty(restarted.ReadReviews());
        CollectionAssert.AreEqual(new[] { Better.User }, downloads.ToArray());
    }

    [TestMethod]
    public async Task AFailedReviewWriteChangesNeitherPendingReviewsNorFeedback()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var downloads = new ConcurrentQueue<string?>();
        var broker = Broker(_ => [Uncertain]);
        await using var jobs = Host(history, broker, RecordDownload(downloads));
        await fixture.WaitAsync(jobs, jobs.Start(Playlist, [fixture.Song()], 1));
        var review = jobs.ReadReviews().Single();
        var calls = broker.CallCount;
        var original = await File.ReadAllBytesAsync(fixture.Paths.TrackMatches, fixture.Deadline);
        using (File.Open(fixture.Paths.TrackMatches, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var rejection = await fixture.WaitAsync(jobs, jobs.RejectReview(review.Id));
            Assert.AreEqual("failed", rejection.Tracks.Single().State);
            Assert.AreEqual("Could not read or save the match review.", rejection.Tracks.Single().Message);
        }

        Assert.AreEqual(review.Id, jobs.ReadReviews().Single().Id);
        Assert.IsEmpty(history.MatchReviews.ReadFeedback(Uri).Rejected!);
        Assert.AreEqual(calls, broker.CallCount, "Rejection must be durable before starting a search.");
        Assert.IsEmpty(downloads);
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(fixture.Paths.TrackMatches, fixture.Deadline));
        Assert.IsEmpty(Directory.GetFiles(fixture.Paths.Root, "*.tmp"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ApprovalRecoveryUsesTheRecordedSourceOnlyIfTheCompletedFileStillMatches(bool replaced)
    {
        using var fixture = new Fixture();
        var downloads = new ConcurrentQueue<string?>();
        SpotifyWorkerMatchReview review;
        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            await using var jobs = Host(history, Broker(_ => [Uncertain]), RecordDownload(downloads));
            await fixture.WaitAsync(jobs, jobs.Start(Playlist, [fixture.Song()], 1));
            review = jobs.ReadReviews().Single();
            using (File.Open(fixture.Paths.TrackMatches, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var approval = await fixture.WaitAsync(jobs, jobs.ApproveReview(review.Id, review.Candidates.Single().Id));
                Assert.AreEqual("complete", approval.Tracks.Single().State);
                Assert.AreEqual("Could not read or save the match review.", approval.Tracks.Single().Message);
            }
            Assert.AreEqual(review.Id, jobs.ReadReviews().Single().Id);
            Assert.IsEmpty(history.MatchReviews.ReadFeedback(Uri).Accepted!);
            Assert.IsTrue(File.Exists(fixture.SongPath));
        }
        if (replaced) await File.WriteAllBytesAsync(fixture.SongPath, new byte[] { 9, 9, 9 }, fixture.Deadline);

        using var reopened = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var broker = Broker(_ => [Better]);
        await using var restarted = Host(reopened, broker, RecordDownload(downloads));
        var recovered = await fixture.WaitAsync(restarted, restarted.ApproveReview(review.Id, review.Candidates.Single().Id));

        Assert.AreEqual("exists", recovered.Tracks.Single().State);
        Assert.AreEqual(0, broker.CallCount);
        CollectionAssert.AreEqual(new[] { Uncertain.User }, downloads.ToArray());
        Assert.IsEmpty(restarted.ReadReviews());
        var learned = reopened.MatchReviews.ReadFeedback(Uri).Accepted!;
        if (replaced)
        {
            Assert.IsEmpty(learned);
            CollectionAssert.AreEqual(new byte[] { 9, 9, 9 }, await File.ReadAllBytesAsync(fixture.SongPath, fixture.Deadline));
        }
        else Assert.AreEqual(SpotifyTrackMatcher.SourceKey(Uncertain), learned.Single().Key);
    }

    [TestMethod]
    public async Task MalformedFeedbackStopsTheTrackAndPreservesTheOriginalFile()
    {
        using var fixture = new Fixture();
        var malformed = """{"version":1,"tracks":{"spotify:track:fixture-review":{"rejected":[null]}},"reviews":[]}""";
        await File.WriteAllTextAsync(fixture.Paths.TrackMatches, malformed, fixture.Deadline);
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var broker = Broker(_ => [Better]);
        await using var jobs = Host(history, broker, RecordDownload(new()));

        var result = await fixture.WaitAsync(jobs, jobs.Start(Playlist, [fixture.Song()], 1));

        Assert.AreEqual("failed", result.Tracks.Single().State);
        Assert.AreEqual("Could not read or save the match review.", result.Tracks.Single().Message);
        Assert.AreEqual(0, broker.CallCount);
        Assert.IsFalse(File.Exists(fixture.SongPath));
        Assert.AreEqual(malformed, await File.ReadAllTextAsync(fixture.Paths.TrackMatches, fixture.Deadline));
    }

    [TestMethod]
    public async Task NodeAndNativeShareTheVersionOneReviewAndFeedbackFormat()
    {
        if (!TestContext.Properties.TryGetValue("WorkerRuntime", out var path) || path is not string runtime)
        {
            Assert.Inconclusive("Set --test-parameter WorkerRuntime to run the Node review round trip.");
            return;
        }
        using var fixture = new Fixture();
        await RunNodeAsync(runtime, fixture, """
            const [runtime, matches, directory] = process.argv.slice(1);
            const path = require('node:path');
            const { MatchMemory } = require(path.join(runtime, 'match-memory.js'));
            const memory = new MatchMemory(matches);
            const uri = 'spotify:track:fixture-review';
            const source = { user: 'review-peer', file: 'Music\\Fixture Artist - Song.mp3', size: 8,
              duration: 192, slots: true, speed: 10, bitrate: 320, fileType: '.mp3' };
            memory.addReview({ track: { uri, artist: 'Fixture Artist', title: 'Song', durationMs: 200000,
              displayTitle: 'Display Song', album: 'Fixture Album' }, playlistId: 'fixture-playlist',
              playlistName: 'Fixture playlist', preference: '.mp3', directory },
              [{ source, score: 89, reason: 'Fixture approval', query: 'Fixture Artist Song' }]);
            memory.data.extra = { fixture: true };
            memory.data.tracks[uri] = { accepted: [], rejected: [], hashes: ['old-hash'], extension: 42 };
            memory.save();
            """);

        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            var responses = new[] { Uncertain, Better };
            await using var jobs = Host(history, Broker(_ => responses), RecordDownload(new()));
            var existing = jobs.ReadReviews().Single();
            Assert.AreEqual("Display Song", existing.Title);
            Assert.AreEqual("320", history.MatchReviews.Read(existing.Id)!.Candidates.Single().Source.ToSearchSource().Bitrate);
            var approved = await fixture.WaitAsync(jobs, jobs.ApproveReview(existing.Id, existing.Candidates.Single().Id));
            Assert.AreEqual("complete", approved.Tracks.Single().State);
            var another = Uncertain with { User = "next-peer", File = @"Music\Fixture Artist - Another.mp3" };
            responses = [another];
            var pending = await fixture.WaitAsync(jobs,
                jobs.Start(Playlist, [fixture.Song("Another", "spotify:track:another")], 1));
            Assert.AreEqual("needs_review", pending.Tracks.Single().State);
        }

        await RunNodeAsync(runtime, fixture, """
            const [runtime, matches] = process.argv.slice(1);
            const assert = require('node:assert/strict');
            const path = require('node:path');
            const { MatchMemory } = require(path.join(runtime, 'match-memory.js'));
            const { sourceKey, signature } = require(path.join(runtime, 'track-match.js'));
            const memory = new MatchMemory(matches);
            const feedback = memory.feedback('spotify:track:fixture-review');
            const expected = { user: 'review-peer', file: 'Music\\Fixture Artist - Song.mp3', size: 8, duration: 192 };
            assert.equal(feedback.accepted[0].key, sourceKey(expected));
            assert.equal(feedback.accepted[0].signature, signature(expected));
            assert.deepEqual(feedback.hashes, ['old-hash']);
            assert.equal(feedback.extension, 42);
            assert.equal(memory.data.extra.fixture, true);
            assert.equal(memory.reviews().length, 1);
            assert.equal(memory.reviews()[0].uri, 'spotify:track:another');
            assert.equal(memory.reviews()[0].candidates[0].duration, 192);
            assert.equal(memory.data.reviews[0].candidates[0].source.slots, true);
            """);
    }

    private static SpotifyNativeDownloadJobs Host(SpotifyNativeDownloadHistory history, ScriptedBroker broker,
        SoulseekDownloadAttempt download) => new(new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker),
        download, history: history));

    private static ScriptedBroker Broker(Func<SpotifySeekSearchRequest, IReadOnlyList<SoulseekTrackSource>> sources) =>
        new((request, _) => Task.FromResult(Result(sources(request))));

    private static SpotifySeekSearchResponse Result(IReadOnlyList<SoulseekTrackSource> sources) =>
        new(sources, TimeSpan.Zero, TimeSpan.Zero, false);

    private static SoulseekDownloadAttempt RecordDownload(ConcurrentQueue<string?> downloads) => (source, path, _, _, token, partials, commit, hashes) =>
    {
        downloads.Enqueue(source.User);
        return SpotifySongFilePublisher.PublishAsync(path, (stream, stop) =>
            stream.WriteAsync(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, stop).AsTask(), token, journal: partials, commit: commit, rejectedHashes: hashes);
    };

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task RunNodeAsync(string runtime, Fixture fixture, string script)
    {
        var start = new ProcessStartInfo("node.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-e", script, runtime, fixture.Paths.TrackMatches, fixture.Music })
            start.ArgumentList.Add(argument);
        start.Environment["SPOTIFYSEEK_DATA_ROOT"] = fixture.Paths.Root;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the Node review fixture.");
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
        private readonly string _root = Directory.CreateTempSubdirectory("spotifyseek-review-fixture-").FullName;
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(15));
        public SpotifySeekDataPaths Paths { get; }
        public string Music { get; }
        public string SongPath => Path.Combine(Music, "Fixture Artist - Song.mp3");
        public CancellationToken Deadline => _deadline.Token;

        public Fixture()
        {
            Paths = SpotifySeekDataPaths.FromArguments(_root);
            Directory.CreateDirectory(Paths.Root);
            Music = Directory.CreateDirectory(Path.Combine(_root, "Playlist")).FullName;
        }

        public SpotifyNativeJobTrack Song(string title = "Song", string uri = Uri) =>
            new(uri, new(new SpotifyTrackSearchRequest(Track with { Title = title }, ".mp3"),
                Identity: new SpotifyNativeDownloadIdentity(uri, Music)));

        public Task<SpotifyWorkerJobSnapshot> WaitAsync(SpotifyNativeDownloadJobs jobs, SpotifyWorkerJobSnapshot job) =>
            new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(5)).WaitForCompletionAsync(job,
                (id, _) => Task.FromResult(jobs.Read(id)), cancellationToken: Deadline);

        public void Dispose()
        {
            _deadline.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
