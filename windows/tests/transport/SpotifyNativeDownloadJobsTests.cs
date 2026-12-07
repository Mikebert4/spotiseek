using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SpotifyNativeDownloadJobsTests
{
    private static readonly SpotifyPlaylist Playlist = new("fixture-playlist", "Fixture playlist", "owner", false, null);

    [TestMethod]
    public async Task MonitorShowsFinishedRowsWhileTransferRunsAndCancellationWaitsForCleanup()
    {
        using var files = new JobFiles();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var writing = Signal();
        var cleaning = Signal();
        var allowCleanup = Signal();
        var uncertain = new SoulseekTrackSource("review-peer", "Massive Attack - Teardr.mp3", 8, SlotsAvailable: true);
        var batch = CreateBatch(async (source, path, budget, progress, token, _, _, _) =>
            await SpotifySongFilePublisher.PublishAsync(path, async (stream, stop) =>
            {
                if (source.User == "held")
                {
                    await stream.WriteAsync(new byte[] { 1, 2, 3, 4 }, stop);
                    budget.RecordProgress(4);
                    progress(4);
                    writing.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, stop); }
                    finally
                    {
                        cleaning.TrySetResult();
                        await allowCleanup.Task.WaitAsync(deadline.Token);
                    }
                }
                else await stream.WriteAsync(new byte[] { 3, 1, 4, 1, 5, 9, 2, 6 }, stop);
            }, token));
        await using var host = new SpotifyNativeDownloadJobs(batch);
        var job = host.Start(Playlist,
        [
            files.Track("First", "quick"),
            files.Track("Teardrop", null, uncertain),
            files.Track("Third", "held"),
            files.Track("Fourth", "queued")
        ], 1);
        var monitor = new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(5));
        var finished = monitor.WaitForCompletionAsync(job, (id, _) => Task.FromResult(host.Read(id)),
            cancellationToken: deadline.Token);

        try
        {
            await writing.Task.WaitAsync(deadline.Token);
            var live = host.Read(job.Id)!;
            Assert.AreEqual("running", live.State);
            Assert.AreEqual(2, live.Processed);
            CollectionAssert.AreEqual(new[] { "0", "1", "2", "3" }, live.Tracks.Select(row => row.Id).ToArray());
            CollectionAssert.AreEqual(new[] { "complete", "needs_review", "downloading", "queued" },
                live.Tracks.Select(row => row.State).ToArray());
            Assert.AreEqual("spotify:track:Third", live.Tracks[2].Uri);
            Assert.AreEqual(100, live.Tracks[0].Percent);
            Assert.AreEqual(50, live.Tracks[2].Percent);
            Assert.IsTrue(job.Tracks.All(row => row.State == "queued"), "Initial snapshot must be detached from mutable rows.");
            CollectionAssert.AreEqual(new byte[] { 3, 1, 4, 1, 5, 9, 2, 6 }, File.ReadAllBytes(files.PathFor("First")));

            Assert.IsFalse(host.Cancel("unknown"));
            Assert.IsNull(host.Read("unknown"));
            Assert.IsTrue(host.Cancel(job.Id));
            Assert.IsTrue(host.Cancel(job.Id));
            await cleaning.Task.WaitAsync(deadline.Token);
            Assert.AreEqual("cancelling", host.Read(job.Id)?.State);
            Assert.ThrowsExactly<InvalidOperationException>(() => host.Start(Playlist, [], 1));
            Assert.AreEqual(2, Directory.GetFiles(files.Root).Length, "Finished file and owned partial are both present before cleanup.");

            var shutdown = host.DisposeAsync().AsTask();
            Assert.IsFalse(shutdown.IsCompleted);
            Assert.IsFalse(finished.IsCompleted);
            Assert.ThrowsExactly<ObjectDisposedException>(() => host.Start(Playlist, [], 1));
            allowCleanup.TrySetResult();
            await shutdown.WaitAsync(deadline.Token);
            var final = await finished.WaitAsync(deadline.Token);
            Assert.AreEqual("cancelled", final.State);
            Assert.AreEqual(2, final.Processed);
            CollectionAssert.AreEqual(new[] { "complete", "needs_review", "cancelled", "cancelled" },
                final.Tracks.Select(row => row.State).ToArray());
            CollectionAssert.AreEqual(new[] { files.PathFor("First") }, Directory.GetFiles(files.Root));
            Assert.IsFalse(host.Cancel(job.Id));
        }
        finally { allowCleanup.TrySetResult(); }
    }

    [TestMethod]
    public async Task FullByteCountStaysBelowOneHundredUntilTheFileIsPublished()
    {
        using var files = new JobFiles();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = Signal();
        var publish = Signal();
        var batch = CreateBatch((_, path, budget, progress, token, _, _, _) =>
            SpotifySongFilePublisher.PublishAsync(path, async (stream, stop) =>
            {
                await stream.WriteAsync(new byte[8], stop);
                budget.RecordProgress(8);
                progress(8);
                received.TrySetResult();
                await publish.Task.WaitAsync(stop);
            }, token));
        await using var host = new SpotifyNativeDownloadJobs(batch);
        var job = host.Start(Playlist, [files.Track("First", "fixture-peer"), files.Track("Missing", null)], 1);
        try
        {
            await received.Task.WaitAsync(deadline.Token);
            Assert.AreEqual(99, host.Read(job.Id)?.Tracks[0].Percent);
            Assert.IsFalse(File.Exists(files.PathFor("First")));
            publish.TrySetResult();
            var final = await new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(5)).WaitForCompletionAsync(job,
                (id, _) => Task.FromResult(host.Read(id)), cancellationToken: deadline.Token);
            Assert.AreEqual("completed", final.State);
            Assert.AreEqual(2, final.Processed);
            Assert.AreEqual("complete", final.Tracks[0].State);
            Assert.AreEqual(100, final.Tracks[0].Percent);
            Assert.AreEqual("not_found", final.Tracks[1].State);
            Assert.AreEqual(8L, new FileInfo(files.PathFor("First")).Length);
        }
        finally { publish.TrySetResult(); }
    }

    [TestMethod]
    public async Task ShutdownCancelsAllActiveJobsAndHistoryTrimmingKeepsThemPollable()

    {
        using var files = new JobFiles();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var bothStarted = Signal();
        var entered = 0;
        var exited = 0;
        var batch = CreateBatch(async (_, _, _, _, token, _, _, _) =>
        {
            if (Interlocked.Increment(ref entered) == 2) bothStarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { Interlocked.Increment(ref exited); }
            return SpotifyDownloadFileStatus.Downloaded;
        });
        var clock = new ManualTransferClock();
        await using var host = new SpotifyNativeDownloadJobs(batch, clock);
        var first = host.Start(Playlist, [files.Track("First", "peer-one")], 1);
        var second = host.Start(Playlist with { Id = "another" }, [files.Track("Second", "peer-two")], 1);
        await bothStarted.Task.WaitAsync(deadline.Token);

        var expired = host.Start(Playlist with { Id = "empty" }, [], 1);
        for (var i = 0; i < 20; i++) host.Start(Playlist with { Id = "empty" }, [], 1);
        Assert.IsNotNull(host.Read(expired.Id));
        clock.Advance(60_000);
        Assert.IsNull(host.Read(expired.Id));
        Assert.AreEqual(22, host.ReadRecent().Count);
        Assert.AreEqual("running", host.Read(first.Id)?.State);
        Assert.AreEqual("running", host.Read(second.Id)?.State);
        await host.DisposeAsync().AsTask().WaitAsync(deadline.Token);

        Assert.AreEqual(2, exited);
        Assert.AreEqual(20, host.ReadRecent().Count);
        Assert.AreEqual("cancelled", host.Read(first.Id)?.State);
        Assert.AreEqual("cancelled", host.Read(second.Id)?.State);
    }

    [TestMethod]
    public async Task LaterCompletionsCannotEvictAResultBeforeItsFinalPollWindowEnds()
    {
        using var files = new JobFiles();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new ManualTransferClock();
        var batch = CreateBatch((_, _, _, _, _, _, _, _) => throw new InvalidOperationException("No transfer expected."));
        await using var host = new SpotifyNativeDownloadJobs(batch, clock);
        var first = host.Start(Playlist, [files.Track("Missing", null)], 1);
        while (host.Read(first.Id)?.State == "running") await Task.Delay(5, deadline.Token);
        for (var i = 0; i < 20; i++) host.Start(Playlist with { Id = "empty" }, [], 1);
        clock.Advance(59_999);

        var outcome = await new SpotifyWorkerJobMonitor(TimeSpan.Zero).WaitForCompletionAsync(first,
            (id, _) => Task.FromResult(host.Read(id)), cancellationToken: deadline.Token);
        Assert.AreEqual("completed", outcome.State);
        Assert.AreEqual("not_found", outcome.Tracks.Single().State);

        clock.Advance(1);
        Assert.IsNull(host.Read(first.Id));
        Assert.AreEqual(20, host.ReadRecent().Count);
    }

    [TestMethod]
    public async Task UnexpectedBatchFailureDoesNotLeaveTheMonitorPollingOrExposeRawException()
    {
        using var files = new JobFiles();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var batch = CreateBatch((_, _, _, _, _, _, _, _) => throw new InvalidOperationException("private diagnostic detail"));
        await using var host = new SpotifyNativeDownloadJobs(batch);
        var job = host.Start(Playlist, [files.Track("Fixture", "fixture-peer")], 1);

        var final = await new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(5)).WaitForCompletionAsync(job,
            (id, _) => Task.FromResult(host.Read(id)), cancellationToken: deadline.Token);

        Assert.AreEqual("failed", final.State);
        Assert.AreEqual(0, final.Processed);
        Assert.AreEqual("failed", final.Tracks[0].State);
        Assert.AreEqual("The batch stopped before this song could be processed.", final.Tracks[0].Message);
    }

    [TestMethod]
    public async Task RetryAndCancellationAreRecordedOnceWithoutRawPeerErrorsOrSecrets()
    {
        using var files = new JobFiles();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var waiting = Signal();
        var activity = new SpotifyNativeActivity(TimeProvider.System, ["fixture-password"]);
        var batch = CreateBatch(async (source, _, _, _, token, _, _, _) =>
        {
            if (source.User == "first")
                throw new EndOfStreamException("raw peer details bearer fixture-exception-secret");
            waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("The second source should have been cancelled.");
        });
        await using var jobs = new SpotifyNativeDownloadJobs(batch, activity: activity);
        var track = files.Track("fixture-password song", "first");
        var request = track.Item.Search;
        var source = request.Context!.Results!.Single();
        track = track with
        {
            Item = track.Item with { Search = request with { Context = new(Results: [source, source with { User = "second" }]) } }
        };
        var job = jobs.Start(Playlist with { Name = "Playlist fixture-password" }, [track], 1);
        await waiting.Task.WaitAsync(deadline.Token);
        Assert.IsTrue(jobs.Cancel(job.Id));
        Assert.IsTrue(jobs.Cancel(job.Id));
        var final = await new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(5))
            .WaitForCompletionAsync(job, (id, _) => Task.FromResult(jobs.Read(id)), cancellationToken: deadline.Token);

        Assert.AreEqual("cancelled", final.State);
        var messages = activity.Read().Select(item => item.Message).ToArray();
        Assert.HasCount(4, messages);
        Assert.IsTrue(messages.Any(message => message.Contains("retry 1/3", StringComparison.Ordinal)));
        Assert.IsTrue(messages.Any(message => message.Contains("cancellation requested", StringComparison.Ordinal)));
        Assert.IsTrue(messages.Any(message => message.Contains("batch cancelled after 0 of 1", StringComparison.Ordinal)));
        Assert.IsTrue(messages.All(message => !message.Contains("fixture-password", StringComparison.Ordinal) &&
            !message.Contains("fixture-exception-secret", StringComparison.Ordinal)));
        Assert.IsTrue(activity.Read().All(item => item.JobId == job.Id));
        CollectionAssert.AreEqual(messages, activity.Read().Select(item => item.Message).ToArray());
    }

    private static SpotifyNativeDownloadBatch CreateBatch(SoulseekDownloadAttempt download) =>
        new(new SpotifyTrackSearchCoordinator(new ScriptedBroker()), download);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class JobFiles : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("spotifyseek-test-jobs-").FullName;
        public string PathFor(string title) => Path.Combine(Root, title + ".mp3");

        public SpotifyNativeJobTrack Track(string title, string? peer, SoulseekTrackSource? candidate = null)
        {
            var source = candidate ?? (peer is null ? null :
                new SoulseekTrackSource(peer, $"Music\\Massive Attack - {title}.mp3", 8, 330, true, 100, "320", ".mp3"));
            var search = new SpotifyTrackSearchRequest(new("Massive Attack", title, 330_000, "Mezzanine"), ".mp3",
                Context: new(Results: source is not null && candidate is null ? [source] : [], ReviewResults: candidate is null ? [] : [candidate]));
            return new("spotify:track:" + title, new(search, _ => PathFor(title)));
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
