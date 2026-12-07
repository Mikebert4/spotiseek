using System.Collections.Concurrent;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SpotifyNativeDownloadBatchTests
{
    private static readonly SpotifyTrackMetadata Track = new("Massive Attack", "Teardrop", 330_000, "Mezzanine");

    [TestMethod]
    public async Task RetriesAreCappedAtFourDistinctPeersAndRetainTheSharedBudget()
    {
        using var fixture = new BatchFixture();
        var clock = new ManualTransferClock();
        var peers = new List<string?>();
        var activeTimes = new List<TimeSpan>();
        var broker = new ScriptedBroker();
        var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker),
            (source, _, budget, _, _, _, _, _) =>
            {
                peers.Add(source.User);
                activeTimes.Add(budget.Status.ActiveTime);
                clock.Advance(10_000);
                throw new EndOfStreamException("Fixture peer disconnected.");
            }, timeProvider: clock);
        var item = fixture.Item(Track, [
            Source(Track, "first", 1000),
            Source(Track, " FIRST ", 900, "Alternate"),
            Source(Track, "second", 800),
            Source(Track, "third", 700),
            Source(Track, "fourth", 600),
            Source(Track, "fifth", 500)
        ]);

        var result = (await batch.RunAsync([item], 1, cancellationToken: fixture.Deadline))[0];

        CollectionAssert.AreEqual(new[] { "first", "second", "third", "fourth" }, peers);
        CollectionAssert.AreEqual(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(30) }, activeTimes);
        Assert.AreEqual(4, result.Attempts);
        Assert.AreEqual("PEER_ERROR", result.Error?.Code);
        Assert.AreEqual(0, broker.CallCount);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
    }

    [TestMethod]
    public async Task LocalFileFailureDoesNotRetryWithAnotherPeer()
    {
        using var fixture = new BatchFixture();
        var peers = new List<string?>();
        var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(new ScriptedBroker()),
            (source, _, _, _, _, _, _, _) =>
            {
                peers.Add(source.User);
                throw new IOException("Fixture disk failure.");
            });
        var item = fixture.Item(Track, [Source(Track, "first", 42), Source(Track, "second")]);

        var result = (await batch.RunAsync([item], 1, cancellationToken: fixture.Deadline))[0];

        CollectionAssert.AreEqual(new[] { "first" }, peers);
        Assert.AreEqual("FILE_ERROR", result.Error?.Code);
        Assert.AreEqual(1, result.Attempts);
    }

    [TestMethod]
    public async Task ConcurrentSelectionsCannotUseTheSamePeerFileReservation()
    {
        using var fixture = new BatchFixture();
        var bothStarted = NewSignal();
        var peers = new ConcurrentQueue<string?>();
        var started = 0;
        var broker = new ScriptedBroker();
        var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker),
            async (source, _, _, _, token, _, _, _) =>
            {
                peers.Enqueue(source.User);
                if (Interlocked.Increment(ref started) == 2) bothStarted.TrySetResult();
                await bothStarted.Task.WaitAsync(token);
                return SpotifyDownloadFileStatus.Downloaded;
            });
        var primary = Source(Track, "primary", 42);
        var backup = Source(Track, "backup");
        var first = fixture.Item(Track, [primary, backup]);
        var second = fixture.Item(Track, [primary with
        {
            User = "PRIMARY",
            File = primary.File?.ToUpperInvariant()
        }, backup]) with { ResolveDestination = _ => Path.Combine(fixture.Root, "Second.mp3") };

        var results = await batch.RunAsync([first, second], 2, cancellationToken: fixture.Deadline);

        CollectionAssert.AreEquivalent(new[] { "primary", "backup" },
            peers.Select(peer => peer?.ToLowerInvariant()).ToArray());
        Assert.IsTrue(results.All(result => result.Attempts == 1 && result.Receipt == SpotifyDownloadFileStatus.Downloaded));
        Assert.AreEqual(0, broker.CallCount, "The second job should choose an available cached candidate.");
    }

    [TestMethod]
    public async Task AContendedOnlySourceBecomesEligibleWhenItsFirstOwnerReleasesIt()
    {
        using var fixture = new BatchFixture();
        var firstStarted = NewSignal();
        var firstCanFinish = NewSignal();
        var fallbackStarted = NewSignal();
        var fallbackCanFinish = NewSignal();
        var peer = Source(Track, "fixture-peer");
        var broker = new ScriptedBroker(async (_, token) =>
        {
            fallbackStarted.TrySetResult();
            await fallbackCanFinish.Task.WaitAsync(token);
            return new([], TimeSpan.Zero, TimeSpan.Zero, false);
        });
        var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker),
            async (_, destination, _, _, token, _, _, _) =>
            {
                if (Path.GetFileName(destination) == "Teardrop.mp3")
                {
                    firstStarted.TrySetResult();
                    await firstCanFinish.Task.WaitAsync(token);
                }
                return SpotifyDownloadFileStatus.Downloaded;
            });
        var first = fixture.Item(Track, [peer]);
        var firstRun = batch.RunAsync([first], 1, cancellationToken: fixture.Deadline);
        try
        {
            await firstStarted.Task.WaitAsync(fixture.Deadline);
            var second = first with { ResolveDestination = _ => Path.Combine(fixture.Root, "Second.mp3") };
            var secondRun = batch.RunAsync([second], 1, cancellationToken: fixture.Deadline);
            await fallbackStarted.Task.WaitAsync(fixture.Deadline);
            firstCanFinish.SetResult();
            Assert.AreEqual(SpotifyDownloadFileStatus.Downloaded, (await firstRun)[0].Receipt);
            fallbackCanFinish.SetResult();

            var secondResult = (await secondRun)[0];
            Assert.AreEqual(SpotifyDownloadFileStatus.Downloaded, secondResult.Receipt);
            Assert.AreEqual(1, secondResult.Attempts);
            Assert.AreEqual(peer, secondResult.Search?.SelectedSource);
        }
        finally
        {
            firstCanFinish.TrySetResult();
            fallbackCanFinish.TrySetResult();
        }
    }

    [TestMethod]
    public async Task WorkerSlotsKeepMovingAndGrantGraceOnlyWhenTheRemainingTransfersAreExtended()
    {
        using var fixture = new BatchFixture();
        var clock = new ManualTransferClock();
        var slow = new TaskCompletionSource<SoulseekTransferBudget>(TaskCreationOptions.RunContinuationsAsynchronously);
        var quick = new TaskCompletionSource<SoulseekTransferBudget>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource<SoulseekTransferBudget>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = NewSignal();
        var releaseQuick = NewSignal();
        var releaseQueued = NewSignal();
        var finishing = NewSignal();
        var finishingEvents = 0;
        var timing = new SoulseekTransferTiming(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(30));
        var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(new ScriptedBroker()),
            async (source, _, budget, report, token, _, _, _) =>
            {
                var (started, release) = source.User switch
                {
                    "slow" => (slow, releaseSlow),
                    "quick" => (quick, releaseQuick),
                    _ => (queued, releaseQueued)
                };
                budget.RecordProgress(1);
                report(1);
                started.SetResult(budget);
                await release.Task.WaitAsync(token);
                return SpotifyDownloadFileStatus.Downloaded;
            }, timing, clock);
        var quickTrack = Track with { Title = "Angel" };
        var queuedTrack = Track with { Title = "Inertia Creeps" };
        var run = batch.RunAsync([
            fixture.Item(Track, [Source(Track, "slow")]),
            fixture.Item(quickTrack, [Source(quickTrack, "quick")]),
            fixture.Item(queuedTrack, [Source(queuedTrack, "queued")])
        ], 2, cancellationToken: fixture.Deadline, onFinishing: () =>
        {
            Interlocked.Increment(ref finishingEvents);
            finishing.TrySetResult();
        });
        var slowBudget = await slow.Task.WaitAsync(fixture.Deadline);
        await quick.Task.WaitAsync(fixture.Deadline);
        clock.Advance(5_000);
        Assert.IsTrue(slowBudget.Status.Extended);
        Assert.IsFalse(slowBudget.Status.Finishing);
        Assert.IsFalse(queued.Task.IsCompleted);

        releaseQuick.SetResult();
        var queuedBudget = await queued.Task.WaitAsync(fixture.Deadline);
        Assert.IsFalse(queuedBudget.Status.Extended);
        Assert.IsFalse(slowBudget.Status.Finishing);
        Assert.IsFalse(finishing.Task.IsCompleted);
        releaseQueued.SetResult();
        await finishing.Task.WaitAsync(fixture.Deadline);
        Assert.IsTrue(slowBudget.Status.Finishing);
        Assert.IsFalse(run.IsCompleted);

        releaseSlow.SetResult();
        var result = await run;
        Assert.HasCount(3, result);
        Assert.AreEqual(1, finishingEvents);
        Assert.IsTrue(result.All(item => item.Receipt == SpotifyDownloadFileStatus.Downloaded));
    }

    [TestMethod]
    public async Task RetrySearchReturningAfterTheAbsoluteGraceDeadlineCannotStartAnotherPeer()
    {
        using var fixture = new BatchFixture();
        var clock = new ManualTransferClock();
        var query = new TaskCompletionSource<SpotifySeekSearchRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<SpotifySeekSearchResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var broker = new ScriptedBroker((request, token) =>
        {
            query.TrySetResult(request);
            return answer.Task.WaitAsync(token);
        });
        var peers = new List<string?>();
        var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker, timeProvider: clock),
            (source, _, budget, report, _, _, _, _) =>
            {
                peers.Add(source.User);
                clock.Advance(80_000);
                budget.RecordProgress(4);
                clock.Advance(10_000);
                report(4);
                Assert.IsTrue(budget.Status.Finishing);
                throw new EndOfStreamException("Fixture disconnect at the tail.");
            }, timeProvider: clock);

        var run = batch.RunAsync([fixture.Item(Track, [Source(Track, "first")])], 1, cancellationToken: fixture.Deadline);
        var retryQuery = await query.Task.WaitAsync(fixture.Deadline);
        Assert.AreEqual(TimeSpan.FromSeconds(30), retryQuery.QueueTimeout);
        clock.Advance(30_000);
        answer.SetResult(new([Source(Track, "late")], TimeSpan.Zero, TimeSpan.Zero, false));
        var result = (await run)[0];

        Assert.AreEqual("FINAL_WINDOW", result.Error?.Code);
        Assert.AreEqual(1, result.Attempts);
        CollectionAssert.AreEqual(new[] { "first" }, peers);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
    }

    [TestMethod]
    public async Task CancellingAQueuedRetryCancelsItsSearchAndDoesNotOpenAnotherAttempt()
    {
        using var fixture = new BatchFixture();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(fixture.Deadline);
        var searching = NewSignal();
        var cancelled = NewSignal();
        var broker = new ScriptedBroker(async (_, token) =>
        {
            searching.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { cancelled.TrySetResult(); }
            return new([], TimeSpan.Zero, TimeSpan.Zero, false);
        });
        var peers = new ConcurrentQueue<string?>();
        var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker),
            (source, _, _, _, _, _, _, _) =>
            {
                peers.Enqueue(source.User);
                throw new SoulseekPeerTransferException(SoulseekPeerFailure.Unavailable, "Fixture peer went offline.");
            });
        var run = batch.RunAsync([fixture.Item(Track, [Source(Track, "first")])], 1, cancellationToken: stop.Token);
        await searching.Task.WaitAsync(fixture.Deadline);
        stop.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => run);
        await cancelled.Task.WaitAsync(fixture.Deadline);
        CollectionAssert.AreEqual(new[] { "first" }, peers.ToArray());
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static SoulseekTrackSource Source(SpotifyTrackMetadata track, string peer, double speed = 10, string folder = "Music")
        => new(peer, $@"{folder}\{track.Artist} - {track.Title}.mp3", 8, track.DurationMilliseconds / 1_000d,
            true, speed, "320", ".mp3");

    private sealed class BatchFixture : IDisposable
    {
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(8));
        public string Root { get; } = Directory.CreateTempSubdirectory("spotifyseek-native-batch-").FullName;
        public CancellationToken Deadline => _deadline.Token;

        public SpotifyNativeDownloadItem Item(SpotifyTrackMetadata track, IReadOnlyList<SoulseekTrackSource> sources) =>
            new(new SpotifyTrackSearchRequest(track, ".mp3", Context: new SpotifyTrackSearchContext(Results: sources)),
                _ => Path.Combine(Root, track.Title + ".mp3"));

        public void Dispose()
        {
            _deadline.Cancel();
            _deadline.Dispose();
            foreach (var file in Directory.GetFiles(Root)) File.Delete(file);
            Directory.Delete(Root);
        }
    }
}

internal sealed class ScriptedBroker(
    Func<SpotifySeekSearchRequest, CancellationToken, Task<SpotifySeekSearchResponse>>? query = null) : ISpotifySeekQueryBroker
{
    private int _callCount;
    public int CallCount => Volatile.Read(ref _callCount);

    public Task<SpotifySeekSearchResponse> SearchAsync(SpotifySeekSearchRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _callCount);
        return query?.Invoke(request, cancellationToken) ??
            Task.FromResult(new SpotifySeekSearchResponse([], TimeSpan.Zero, TimeSpan.Zero, false));
    }
}
