using System.Collections.Concurrent;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifySeekSearchBrokerTests
{
    [TestMethod]
    public async Task IdenticalCallsShareWorkAndFreshOnlyBypassesCompletedCache()
    {
        var source = new SoulseekTrackSource("peer", "song.flac", 100);
        var client = new FakeClient();
        await using var broker = CreateBroker(client);

        var first = broker.SearchAsync(new SpotifySeekSearchRequest("Artist Song", TimeSpan.FromSeconds(1)));
        var second = broker.SearchAsync(new SpotifySeekSearchRequest("ARTIST SONG", TimeSpan.FromSeconds(1)));
        await client.WaitForCallCountAsync(1);
        Assert.AreEqual(1, client.CallCount);

        client.CompleteCall(0, [source]);
        var responses = await Task.WhenAll(first, second);
        Assert.AreSame(responses[0].Sources, responses[1].Sources);
        Assert.IsFalse(responses[0].CacheHit);

        var cached = await broker.SearchAsync(new SpotifySeekSearchRequest("artist song", TimeSpan.FromSeconds(1)));
        Assert.IsTrue(cached.CacheHit);
        Assert.AreEqual(1, client.CallCount);

        var fresh = broker.SearchAsync(new SpotifySeekSearchRequest("Artist Song", TimeSpan.FromSeconds(1), Fresh: true));
        await client.WaitForCallCountAsync(2);
        client.CompleteCall(1, [source]);
        Assert.IsFalse((await fresh).CacheHit);
        Assert.AreEqual(2, client.CallCount);
    }

    [TestMethod]
    public async Task QueueDoesNotConsumeConcurrencyAndPacerSeparatesActualStarts()
    {
        var client = new FakeClient();
        await using var broker = CreateBroker(client, intervalMilliseconds: 35, concurrency: 2);

        var first = broker.SearchAsync(new SpotifySeekSearchRequest("one", TimeSpan.FromSeconds(2)));
        var second = broker.SearchAsync(new SpotifySeekSearchRequest("two", TimeSpan.FromSeconds(2)));
        await client.WaitForCallCountAsync(2);
        Assert.AreEqual(2, client.MaximumConcurrent);
        Assert.IsTrue(client.StartTimes[1] - client.StartTimes[0] >= TimeSpan.FromMilliseconds(25),
            "The configured pacer interval should separate transport starts.");
        Assert.AreEqual(2, broker.GetStatus().Active);
        Assert.AreEqual(0, broker.GetStatus().Queued);

        client.CompleteCall(0, []);
        client.CompleteCall(1, []);
        await Task.WhenAll(first, second);
    }

    [TestMethod]
    public async Task LastCancelledQueuedWaiterRemovesTheNetworkRequest()
    {
        var client = new FakeClient(immediate: true);
        await using var broker = CreateBroker(client);
        broker.SetConnected(false);
        using var cancellation = new CancellationTokenSource();
        var cancelled = broker.SearchAsync(new SpotifySeekSearchRequest("never send", TimeSpan.FromSeconds(1)), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () => await cancelled);
        Assert.AreEqual(0, broker.GetStatus().Queued);

        broker.SetConnected(true);
        var next = await broker.SearchAsync(new SpotifySeekSearchRequest("never send", TimeSpan.FromSeconds(1)));
        Assert.AreEqual(0, next.Sources.Count);
        Assert.AreEqual(1, client.CallCount);
    }

    [TestMethod]
    public async Task CancellationBeforeQueuedCallbackReturnsCannotDispatchRequest()
    {
        var client = new FakeClient(immediate: true);
        await using var broker = CreateBroker(client);
        broker.SetConnected(false);
        using var cancellation = new CancellationTokenSource();
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        var waiting = Task.Run(async () => await broker.SearchAsync(
            new SpotifySeekSearchRequest("cancel during admission", TimeSpan.FromSeconds(1), OnQueued: _ =>
            {
                callbackEntered.Set();
                releaseCallback.Wait(TimeSpan.FromSeconds(2));
            }), cancellation.Token));

        Assert.IsTrue(callbackEntered.Wait(TimeSpan.FromSeconds(1)), "The queued callback should hold admission open.");
        cancellation.Cancel();
        broker.SetConnected(true);
        await Task.Delay(25);
        Assert.AreEqual(0, client.CallCount, "A cancelled waiter must be pruned before the scheduler starts it.");
        releaseCallback.Set();
        var failure = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () => await waiting);
        Assert.AreEqual("CANCELLED", failure.Code);
    }

    [TestMethod]
    public async Task CancellingOneDeduplicatedWaiterLeavesTheOtherAttached()
    {
        var client = new FakeClient();
        await using var broker = CreateBroker(client);
        using var cancellation = new CancellationTokenSource();

        var first = broker.SearchAsync(new SpotifySeekSearchRequest("shared", TimeSpan.FromSeconds(1)), cancellation.Token);
        var second = broker.SearchAsync(new SpotifySeekSearchRequest("shared", TimeSpan.FromSeconds(1)));
        await client.WaitForCallCountAsync(1);
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () => await first);
        client.CompleteCall(0, []);
        Assert.AreEqual(0, (await second).Sources.Count);
        Assert.AreEqual(1, client.CallCount);
    }

    [TestMethod]
    public async Task JoiningStartedQueryReportsStartedOnceAndItsElapsedSearchTime()
    {
        var client = new FakeClient();
        await using var broker = CreateBroker(client);
        var first = broker.SearchAsync(new SpotifySeekSearchRequest("already running", TimeSpan.FromSeconds(1)));
        await client.WaitForCallCountAsync(1);
        await Task.Delay(25);

        var startedCallbacks = 0;
        var queuedCallbacks = 0;
        var second = broker.SearchAsync(new SpotifySeekSearchRequest("already running", TimeSpan.FromSeconds(1),
            OnStarted: () => Interlocked.Increment(ref startedCallbacks),
            OnQueued: _ => Interlocked.Increment(ref queuedCallbacks)));
        await Task.Delay(25);
        client.CompleteCall(0, []);
        var results = await Task.WhenAll(first, second);

        Assert.AreEqual(1, startedCallbacks);
        Assert.AreEqual(0, queuedCallbacks);
        Assert.AreEqual(TimeSpan.Zero, results[1].QueuedTime);
        Assert.IsTrue(results[1].SearchTime >= TimeSpan.FromMilliseconds(15));
    }

    [TestMethod]
    public async Task QueueTimeoutAppliesOnlyUntilTransportStarts()
    {
        var client = new FakeClient();
        await using var broker = CreateBroker(client, intervalMilliseconds: 80);

        var first = broker.SearchAsync(new SpotifySeekSearchRequest("first", TimeSpan.FromSeconds(2)));
        await client.WaitForCallCountAsync(1);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = broker.SearchAsync(new SpotifySeekSearchRequest("second", TimeSpan.FromMilliseconds(500),
            QueueTimeout: TimeSpan.FromMilliseconds(100), OnStarted: () => secondStarted.TrySetResult()));
        client.CompleteCall(0, []);
        await first;
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        client.CompleteCall(1, []);
        Assert.AreEqual(0, (await second).Sources.Count);
        Assert.AreEqual(2, client.CallCount);
    }

    [TestMethod]
    public async Task ExpiredQueueWaiterCannotStartWhenConnectionReturns()
    {
        var client = new FakeClient(immediate: true);
        await using var broker = CreateBroker(client);
        broker.SetConnected(false);
        var waiting = broker.SearchAsync(new SpotifySeekSearchRequest("expired", TimeSpan.FromSeconds(1),
            QueueTimeout: TimeSpan.FromMilliseconds(25)));
        var failure = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () =>
            await waiting.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.AreEqual("SEARCH_QUEUE_TIMEOUT", failure.Code);

        broker.SetConnected(true);
        await Task.Delay(25);
        Assert.AreEqual(0, client.CallCount, "An expired waiter must not be dispatched after reconnect.");
    }

    [TestMethod]
    public async Task ActiveWatchdogFreesSlotAndIgnoresLateResponse()
    {
        var client = new FakeClient();
        await using var broker = CreateBroker(client, concurrency: 1);

        var slow = broker.SearchAsync(new SpotifySeekSearchRequest("slow", TimeSpan.FromMilliseconds(35)));
        await client.WaitForCallCountAsync(1);
        var next = broker.SearchAsync(new SpotifySeekSearchRequest("next", TimeSpan.FromSeconds(1)));
        var timeout = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () => await slow);
        Assert.AreEqual("SEARCH_TIMEOUT", timeout.Code);
        await client.WaitForCallCountAsync(2);

        client.CompleteCall(0, [new SoulseekTrackSource("late", "late.flac", 1)]);
        client.CompleteCall(1, []);
        Assert.AreEqual(0, (await next).Sources.Count);
        Assert.AreEqual(1, client.MaximumConcurrent, "Timed out transport must be cancelled before its slot is reused.");
        Assert.AreEqual(0, broker.GetStatus().Active);
        Assert.AreEqual(1, broker.GetStatus().CompletedQueries);
    }

    [TestMethod]
    public async Task TimedOutSlotStaysOccupiedUntilTransportCleanupFinishes()
    {
        using var cancelEntered = new ManualResetEventSlim();
        using var releaseCleanup = new ManualResetEventSlim();
        var client = new FakeClient(cancelGate: releaseCleanup, cancelEntered: cancelEntered);
        await using var broker = CreateBroker(client, intervalMilliseconds: 1, concurrency: 2);

        var slow = broker.SearchAsync(new SpotifySeekSearchRequest("slow cleanup", TimeSpan.FromMilliseconds(45)));
        var healthy = broker.SearchAsync(new SpotifySeekSearchRequest("healthy slot", TimeSpan.FromSeconds(2)));
        await client.WaitForCallCountAsync(2);
        var queued = broker.SearchAsync(new SpotifySeekSearchRequest("queued slot", TimeSpan.FromSeconds(2)));
        Assert.IsTrue(cancelEntered.Wait(TimeSpan.FromSeconds(1)), "Watchdog should cancel the first transport operation.");
        Assert.AreEqual(2, broker.GetStatus().Active);
        Assert.AreEqual(2, client.CallCount, "A timed-out transport must retain its slot until cleanup completes.");

        client.CompleteCall(1, []);
        await healthy;
        await client.WaitForCallCountAsync(3);
        Assert.AreEqual(2, broker.GetStatus().Active,
            "The second slot should remain available while the first transport cleans up.");

        releaseCleanup.Set();
        var timeout = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () => await slow);
        Assert.AreEqual("SEARCH_TIMEOUT", timeout.Code);
        client.CompleteCall(2, []);
        await queued;
        Assert.AreEqual(0, broker.GetStatus().Active);
    }

    [TestMethod]
    public async Task RequestAndOptionDurationsAreBoundedBeforeScheduling()
    {
        var client = new FakeClient(immediate: true);
        await using var broker = CreateBroker(client);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => broker.SearchAsync(
            new SpotifySeekSearchRequest("too long", TimeSpan.FromDays(1).Add(TimeSpan.FromMilliseconds(1)))));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => broker.SearchAsync(
            new SpotifySeekSearchRequest("queue too long", TimeSpan.FromSeconds(1), QueueTimeout: TimeSpan.FromDays(2))));

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new SpotifySeekSearchBroker(
            new FakeClient(immediate: true), new SpotifySeekSearchPacer(intervalMilliseconds: 1),
            new SpotifySeekSearchBrokerOptions { ResponseGrace = TimeSpan.FromDays(2) }));
    }

    [TestMethod]
    public async Task DisconnectPausesQueuedWorkAndReconnectResumesIt()
    {
        var client = new FakeClient(immediate: true);
        await using var broker = CreateBroker(client);
        broker.SetConnected(false);
        SpotifySeekSearchWaitReason? reason = null;
        var waiting = broker.SearchAsync(new SpotifySeekSearchRequest("reconnect", TimeSpan.FromSeconds(1),
            OnQueued: info => reason = info.Reason));
        await Task.Delay(30);
        Assert.AreEqual(0, client.CallCount);
        Assert.AreEqual(SpotifySeekSearchWaitReason.Connection, reason);

        broker.SetConnected(true);
        await waiting.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.AreEqual(1, client.CallCount);
    }

    [TestMethod]
    public async Task DisconnectedQueueUpdatesUseConfiguredIntervalInsteadOfBusyPolling()
    {
        var client = new FakeClient(immediate: true);
        var broker = new SpotifySeekSearchBroker(client, new SpotifySeekSearchPacer(intervalMilliseconds: 1),
            new SpotifySeekSearchBrokerOptions { QueueUpdateInterval = TimeSpan.FromMilliseconds(100) });
        broker.SetConnected(false);
        using var cancellation = new CancellationTokenSource();
        var updates = 0;
        var waiting = broker.SearchAsync(new SpotifySeekSearchRequest("offline", TimeSpan.FromSeconds(1),
            OnQueued: _ => Interlocked.Increment(ref updates)), cancellation.Token);
        await Task.Delay(80);
        Assert.IsTrue(Volatile.Read(ref updates) <= 4,
            $"Queue status updated {updates} times in 80 ms despite a 100 ms update interval.");

        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () => await waiting);
        await broker.DisposeAsync();
    }

    [TestMethod]
    public async Task PolicyPersistenceFailureStopsNewSearchesBeforeTransport()
    {
        using var fixture = new BrokerFixture();
        var blockedParent = Path.Combine(fixture.DirectoryPath, "file-is-not-a-folder");
        File.WriteAllText(blockedParent, "fixture");
        using var pacer = new SpotifySeekSearchPacer(Path.Combine(blockedParent, "policy.json"),
            intervalMilliseconds: 1, unixMillisecondsNow: () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var client = new FakeClient(immediate: true);
        await using var broker = new SpotifySeekSearchBroker(client, pacer,
            new SpotifySeekSearchBrokerOptions { QueueUpdateInterval = TimeSpan.FromMilliseconds(10) });

        var failure = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () =>
            await broker.SearchAsync(new SpotifySeekSearchRequest("must not send", TimeSpan.FromSeconds(1)))
                .WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.AreEqual("SEARCH_POLICY_ERROR", failure.Code);
        Assert.IsTrue(broker.GetStatus().PolicyFaulted);
        Assert.AreEqual(0, client.CallCount);
    }

    [TestMethod]
    public async Task DisposeRejectsWaitersAndDisposesOwnedClientOnlyOnce()
    {
        var client = new FakeClient();
        var pacer = new SpotifySeekSearchPacer(intervalMilliseconds: 1);
        var broker = new SpotifySeekSearchBroker(client, pacer,
            new SpotifySeekSearchBrokerOptions { Concurrency = 1, ResponseGrace = TimeSpan.FromMilliseconds(10) });
        var active = broker.SearchAsync(new SpotifySeekSearchRequest("active close", TimeSpan.FromSeconds(2)));
        await client.WaitForCallCountAsync(1);
        var waiting = broker.SearchAsync(new SpotifySeekSearchRequest("queued close", TimeSpan.FromSeconds(2)));
        await broker.DisposeAsync();
        await broker.DisposeAsync();

        var activeFailure = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () => await active);
        Assert.AreEqual("CANCELLED", activeFailure.Code);
        var failure = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () => await waiting);
        Assert.AreEqual("CANCELLED", failure.Code);
        Assert.AreEqual(1, client.DisposeCount);
        Assert.AreEqual(0, client.ActiveNow, "Client disposal must quiesce active transport calls before returning.");
        Assert.ThrowsExactly<ObjectDisposedException>(() => pacer.Snapshot());
        Assert.ThrowsExactly<ObjectDisposedException>(() => broker.GetStatus());
    }

    [TestMethod]
    public async Task DisposeStillJoinsOperationsAndClosesPolicyWhenClientReportsFailure()
    {
        var client = new FakeClient(failDispose: true);
        var pacer = new SpotifySeekSearchPacer(intervalMilliseconds: 1);
        var broker = new SpotifySeekSearchBroker(client, pacer,
            new SpotifySeekSearchBrokerOptions { Concurrency = 1 });
        var active = broker.SearchAsync(new SpotifySeekSearchRequest("shutdown failure", TimeSpan.FromSeconds(2)));
        await client.WaitForCallCountAsync(1);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await broker.DisposeAsync());
        await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () => await active);
        Assert.AreEqual(0, client.ActiveNow, "Active work must be joined even if client shutdown reports an error.");
        Assert.AreEqual(1, client.DisposeCount);
        Assert.ThrowsExactly<ObjectDisposedException>(() => pacer.Snapshot());
        Assert.ThrowsExactly<ObjectDisposedException>(() => broker.GetStatus());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await broker.DisposeAsync());
        Assert.AreEqual(1, client.DisposeCount, "Repeated disposal must share the original result.");
    }

    [TestMethod]
    public async Task TerminalSessionInvalidatesTheCacheAndRejectsALateSuccessfulResult()
    {
        var client = new FakeClient();
        await using var broker = CreateBroker(client);
        var connectionEnds = 0;
        broker.ConnectionEnded += _ => connectionEnds++;
        var cacheRequest = new SpotifySeekSearchRequest("cache before restriction", TimeSpan.FromSeconds(2));
        var cached = broker.SearchAsync(cacheRequest);
        await client.WaitForCallCountAsync(1);
        client.CompleteCall(0, [new("fixture", "Cached.mp3", 100)]);
        Assert.HasCount(1, (await cached).Sources);
        Assert.IsTrue((await broker.SearchAsync(cacheRequest)).CacheHit);

        var active = broker.SearchAsync(new SpotifySeekSearchRequest("late active hit", TimeSpan.FromSeconds(2)));
        await client.WaitForCallCountAsync(2);
        client.CloseForTest(new SpotifySeekSearchException("SEARCH_RESTRICTED", "Fixture restriction.", retryAtUnixMilliseconds: 42));
        client.CompleteCall(1, [new("fixture", "Late.mp3", 100)]);

        var failure = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(() => active);
        Assert.AreEqual("SEARCH_RESTRICTED", failure.Code);
        Assert.AreEqual(42L, failure.RetryAtUnixMilliseconds);
        Assert.AreEqual(1, connectionEnds);
        Assert.ThrowsExactly<SpotifySeekSearchException>(() => broker.SearchAsync(cacheRequest));
        Assert.AreEqual(0, broker.GetStatus().CachedQueries);
        Assert.IsFalse(broker.GetStatus().Connected);
    }

    private static SpotifySeekSearchBroker CreateBroker(
        FakeClient client,
        long intervalMilliseconds = 1,
        int concurrency = 6) => new(client,
        new SpotifySeekSearchPacer(intervalMilliseconds: intervalMilliseconds),
        new SpotifySeekSearchBrokerOptions
        {
            Concurrency = concurrency,
            QueueUpdateInterval = TimeSpan.FromMilliseconds(10),
            ResponseGrace = TimeSpan.FromMilliseconds(10),
        });

    private sealed class FakeClient(bool immediate = false, bool failDispose = false,
        ManualResetEventSlim? cancelGate = null, ManualResetEventSlim? cancelEntered = null)
        : ISoulseekSearchClient, ISoulseekSearchSessionStatus
    {
        private readonly ConcurrentQueue<FakeRequest> calls = new();
        private readonly ConcurrentQueue<(string Query, DateTimeOffset StartedAt)> starts = new();
        private int active;
        private int maxActive;
        private int disposeCount;

        public int CallCount => calls.Count;
        public int MaximumConcurrent => maxActive;
        public int ActiveNow => Volatile.Read(ref active);
        public int DisposeCount => disposeCount;
        public DateTimeOffset[] StartTimes => starts.Select(x => x.StartedAt).ToArray();
        public SpotifySeekSearchException? TerminalFailure { get; private set; }
        public event Action<SpotifySeekSearchException>? SessionClosed;

        public void CloseForTest(SpotifySeekSearchException failure)
        {
            TerminalFailure = failure;
            SessionClosed?.Invoke(failure);
        }

        public Task<IReadOnlyList<SoulseekTrackSource>> SearchAsync(string query, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var nowActive = Interlocked.Increment(ref active);
            UpdateMaximum(ref maxActive, nowActive);
            starts.Enqueue((query, DateTimeOffset.UtcNow));
            var completion = new TaskCompletionSource<IReadOnlyList<SoulseekTrackSource>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var counted = 1;
            void MarkFinished()
            {
                if (Interlocked.Exchange(ref counted, 0) == 1)
                    Interlocked.Decrement(ref active);
            }
            var request = new FakeRequest(completion, MarkFinished);
            calls.Enqueue(request);
            var registration = cancellationToken.Register(() =>
            {
                cancelEntered?.Set();
                if (cancelGate is not null)
                    cancelGate.Wait(TimeSpan.FromSeconds(2));
                request.Cancel();
            });
            if (immediate)
                request.Complete([]);
            _ = completion.Task.ContinueWith(_ => registration.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return completion.Task;
        }

        public async Task WaitForCallCountAsync(int expected)
        {
            var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
            while (CallCount < expected && DateTimeOffset.UtcNow < until)
                await Task.Delay(5);
            Assert.IsTrue(CallCount >= expected, $"Expected {expected} calls, observed {CallCount}.");
        }

        public void CompleteCall(int index, IReadOnlyList<SoulseekTrackSource> results)
        {
            calls.ToArray()[index].Complete(results);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref disposeCount);
            foreach (var call in calls)
                call.Cancel();
            if (failDispose)
                throw new InvalidOperationException("Synthetic client shutdown failure.");
            return ValueTask.CompletedTask;
        }

        private sealed class FakeRequest(TaskCompletionSource<IReadOnlyList<SoulseekTrackSource>> completion, Action finish)
        {
            public void Complete(IReadOnlyList<SoulseekTrackSource> sources)
            {
                if (completion.TrySetResult(sources))
                    finish();
            }

            public void Cancel()
            {
                if (completion.TrySetCanceled())
                    finish();
            }
        }

        private static void UpdateMaximum(ref int target, int candidate)
        {
            int observed;
            while (candidate > (observed = Volatile.Read(ref target))
                && Interlocked.CompareExchange(ref target, candidate, observed) != observed) { }
        }
    }

    private sealed class BrokerFixture : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), $"SpotifySeekBrokerTests-{Guid.NewGuid():N}");
        public BrokerFixture() => Directory.CreateDirectory(DirectoryPath);
        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }
}

