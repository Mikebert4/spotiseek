namespace SpotifySeek.Native.Core;

public enum SpotifySeekSearchWaitReason
{
    Pacing,
    Concurrency,
    Connection,
    Restriction,
}

public sealed record SpotifySeekSearchQueueInfo(
    SpotifySeekSearchWaitReason Reason,
    int Position,
    long EstimatedStartAtUnixMilliseconds);

public sealed record SpotifySeekSearchRequest(
    string Query,
    TimeSpan Timeout,
    bool Fresh = false,
    TimeSpan? QueueTimeout = null,
    Action<SpotifySeekSearchQueueInfo>? OnQueued = null,
    Action? OnStarted = null);

public sealed record SpotifySeekSearchResponse(
    IReadOnlyList<SoulseekTrackSource> Sources,
    TimeSpan QueuedTime,
    TimeSpan SearchTime,
    bool CacheHit);

public interface ISpotifySeekQueryBroker
{
    Task<SpotifySeekSearchResponse> SearchAsync(SpotifySeekSearchRequest request, CancellationToken cancellationToken = default);
}

public sealed record SpotifySeekSearchBrokerStatus(
    int Active,
    int Queued,
    int CachedQueries,
    int CachedResults,
    long CompletedQueries,
    int Concurrency,
    bool Connected,
    bool PolicyFaulted,
    SpotifySeekSearchPolicySnapshot Policy,
    string? ConnectionFailureCode = null,
    long? ConnectionRetryAt = null);

public sealed class SpotifySeekSearchException(
    string code, string message, Exception? inner = null, long? retryAtUnixMilliseconds = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
    public long? RetryAtUnixMilliseconds { get; } = retryAtUnixMilliseconds;

    internal static bool IsTerminalCode(string? code) => code is "SEARCH_RESTRICTED" or "SEARCH_POLICY_UNAVAILABLE"
        or "SEARCH_POLICY_ERROR" or "SEARCH_PAUSED" or "BACKEND_DISCONNECTED" or "RELOGGED";
}

/// <summary>
/// Search transport owned by a broker. Implementations must honour the supplied
/// cancellation token and timeout, removing transport listeners when the request
/// completes, times out or is cancelled.
/// </summary>
public interface ISoulseekSearchClient : IAsyncDisposable
{
    Task<IReadOnlyList<SoulseekTrackSource>> SearchAsync(string query, TimeSpan timeout, CancellationToken cancellationToken);
}

internal interface ISoulseekSearchSessionStatus
{
    SpotifySeekSearchException? TerminalFailure { get; }
    SpotifySeekSearchException? PublishedFailure => TerminalFailure;
    event Action<SpotifySeekSearchException>? SessionClosed;
}

public sealed record SpotifySeekSearchBrokerOptions
{
    public int Concurrency { get; init; } = 6;
    public int MaximumResultsPerQuery { get; init; } = 5_000;
    public int MaximumCachedQueries { get; init; } = 40;
    public int MaximumCachedResults { get; init; } = 20_000;
    public TimeSpan ResponseGrace { get; init; } = TimeSpan.FromMilliseconds(1_500);
    public TimeSpan PositiveCacheLifetime { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan EmptyCacheLifetime { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan QueueUpdateInterval { get; init; } = TimeSpan.FromMilliseconds(1_000);
}

/// <summary>
/// Owns the in-process Soulseek search queue, shared query cache and in-flight
/// deduplication. One pump reserves a persisted pacer slot immediately before a
/// live request starts; queued work never occupies an active-search slot. It owns
/// and disposes the supplied search client and pacer.
/// </summary>
public sealed class SpotifySeekSearchBroker : ISpotifySeekQueryBroker, IAsyncDisposable
{
    private static readonly TimeSpan MaximumSupportedDuration = TimeSpan.FromDays(1);
    private readonly object gate = new();
    private readonly ISoulseekSearchClient client;
    private readonly SpotifySeekSearchPacer pacer;
    private readonly SpotifySeekSearchBrokerOptions options;
    private readonly TimeProvider timeProvider;
    private readonly SemaphoreSlim pumpSignal = new(0, 1);
    private readonly CancellationTokenSource stopping = new();
    private readonly LinkedList<QueryEntry> queue = new();
    private readonly Dictionary<string, QueryEntry> inFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> cache = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> cacheOrder = new();
    private readonly Task pumpTask;
    private TaskCompletionSource? disposeCompletion;
    private CancellationTokenSource? scheduledWake;
    private int active;
    private int cachedResultCount;
    private long completedQueries;
    private bool connected = true;
    private bool disposed;
    private Exception? policyFault;
    private SpotifySeekSearchException? sessionFailure;

    public SpotifySeekSearchBroker(
        ISoulseekSearchClient client,
        SpotifySeekSearchPacer pacer,
        SpotifySeekSearchBrokerOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.pacer = pacer ?? throw new ArgumentNullException(nameof(pacer));
        this.options = options ?? new SpotifySeekSearchBrokerOptions();
        this.timeProvider = timeProvider ?? TimeProvider.System;
        ValidateOptions(this.options);
        pumpTask = PumpAsync();
        if (client is ISoulseekSearchSessionStatus status)
        {
            status.SessionClosed += OnSessionClosed;
            if (status.PublishedFailure is { } failure) OnSessionClosed(failure);
        }
    }

    public event Action<Exception>? PolicyFaulted;
    internal event Action<SpotifySeekSearchException>? ConnectionEnded;

    internal SpotifySeekSearchException? ConnectionFailure
    {
        get { lock (gate) return sessionFailure; }
    }

    internal bool HasPolicyFault
    {
        get { lock (gate) return policyFault is not null; }
    }

    public Task<SpotifySeekSearchResponse> SearchAsync(
        SpotifySeekSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Query))
            throw new ArgumentException("A search query is required.", nameof(request));
        if (request.Timeout <= TimeSpan.Zero || request.Timeout > MaximumSupportedDuration)
            throw new ArgumentOutOfRangeException(nameof(request), "Search timeout must be positive and no longer than one day.");
        if (request.QueueTimeout is { } queueTimeout
            && (queueTimeout < TimeSpan.Zero || queueTimeout > MaximumSupportedDuration))
            throw new ArgumentOutOfRangeException(nameof(request), "Queue timeout must be between zero and one day.");
        if (cancellationToken.IsCancellationRequested)
            throw Cancelled();
        if (client is ISoulseekSearchSessionStatus { TerminalFailure: { } terminal })
            throw terminal;

        var key = request.Query.ToLowerInvariant();
        var joinedAt = timeProvider.GetTimestamp();
        QueryEntry? entry = null;
        Waiter? waiter = null;
        SpotifySeekSearchResponse? cachedResponse = null;

        lock (gate)
        {
            ThrowIfDisposedLocked();
            if (sessionFailure is not null) throw sessionFailure;
            if (policyFault is not null) throw PolicyFailure(policyFault);
            if (!request.Fresh && TryGetCachedLocked(key, out var sources))
                cachedResponse = new SpotifySeekSearchResponse(sources, TimeSpan.Zero, TimeSpan.Zero, CacheHit: true);
            else if (inFlight.TryGetValue(key, out entry))
            {
                waiter = new Waiter(joinedAt, request.QueueTimeout, cancellationToken, request.OnQueued, request.OnStarted);
                entry.Waiters.Add(waiter);
                if (entry.Started)
                {
                    waiter.Started = true;
                    waiter.StartSignal.TrySetResult(true);
                }
            }
            else
            {
                entry = new QueryEntry(key, request.Query, request.Timeout);
                entry.QueueNode = queue.AddLast(entry);
                inFlight.Add(key, entry);
                waiter = new Waiter(joinedAt, request.QueueTimeout, cancellationToken, request.OnQueued, request.OnStarted);
                entry.Waiters.Add(waiter);
                if (entry.Started)
                {
                    waiter.Started = true;
                    waiter.StartSignal.TrySetResult(true);
                }
            }
        }

        if (cachedResponse is not null)
            return Task.FromResult(cachedResponse);

        var selectedEntry = entry!;
        var selectedWaiter = waiter!;
        NotifyInitialWaiter(selectedEntry, selectedWaiter);
        SignalPump();
        return AwaitWaiterAsync(selectedEntry, selectedWaiter, request.QueueTimeout, cancellationToken);
    }

    public void SetConnected(bool value)
    {
        lock (gate)
        {
            ThrowIfDisposedLocked();
            connected = value && sessionFailure is null;
        }
        SignalPump();
    }

    /// <summary>Wake the scheduler after an externally handled cooldown or policy change.</summary>
    public void NotifyPolicyChanged() => SignalPump();

    private void OnSessionClosed(SpotifySeekSearchException failure)
    {
        QueryEntry[] entries;
        bool policyUnavailable;
        lock (gate)
        {
            if (disposed || sessionFailure is not null) return;
            sessionFailure = failure;
            connected = false;
            cache.Clear();
            cacheOrder.Clear();
            cachedResultCount = 0;
            policyUnavailable = failure.Code == "SEARCH_POLICY_UNAVAILABLE" && policyFault is null;
            if (policyUnavailable) policyFault = failure;
            entries = queue.ToArray();
        }
        foreach (var entry in entries) CompleteEntry(entry, null, failure);
        try { ConnectionEnded?.Invoke(failure); } catch { }
        if (policyUnavailable)
            try { PolicyFaulted?.Invoke(failure); } catch { }
        SignalPump();
    }

    /// <summary>
    /// Permanently closes this broker to new searches after a persisted restriction
    /// could not be saved. The UI can surface the returned policy fault.
    /// </summary>
    public void ReportPolicyFault(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        QueryEntry[] queued;
        lock (gate)
        {
            if (disposed || policyFault is not null)
                return;
            policyFault = exception;
            queued = queue.ToArray();
        }

        var failure = PolicyFailure(exception);
        foreach (var entry in queued)
            CompleteEntry(entry, null, failure);
        try { PolicyFaulted?.Invoke(exception); } catch { }
        SignalPump();
    }

    public SpotifySeekSearchBrokerStatus GetStatus()
    {
        int activeCount;
        int queuedCount;
        int queryCount;
        int resultCount;
        long completed;
        bool isConnected;
        bool hasFault;
        SpotifySeekSearchException? ended;
        lock (gate)
        {
            ThrowIfDisposedLocked();
            activeCount = active;
            queuedCount = queue.Count;
            queryCount = cache.Count;
            resultCount = cachedResultCount;
            completed = completedQueries;
            isConnected = connected;
            hasFault = policyFault is not null;
            ended = sessionFailure;
        }

        SpotifySeekSearchPolicySnapshot policy;
        try { policy = pacer.Snapshot(); }
        catch (ObjectDisposedException) when (IsDisposed()) { throw new ObjectDisposedException(nameof(SpotifySeekSearchBroker)); }
        return new SpotifySeekSearchBrokerStatus(activeCount, queuedCount, queryCount, resultCount,
            completed, options.Concurrency, isConnected, hasFault, policy, ended?.Code, ended?.RetryAtUnixMilliseconds);
    }

    /// <summary>Reads status away from the UI thread because policy refresh may wait on local disk or a named mutex.</summary>
    public Task<SpotifySeekSearchBrokerStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.Run(GetStatus, cancellationToken);

    public ValueTask DisposeAsync()
    {
        QueryEntry[] entries;
        TaskCompletionSource completion;
        lock (gate)
        {
            if (disposeCompletion is not null)
                return new ValueTask(disposeCompletion.Task);

            disposed = true;
            entries = inFlight.Values.ToArray();
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            disposeCompletion = completion;
        }

        CancelSafely(stopping);
        if (client is ISoulseekSearchSessionStatus status) status.SessionClosed -= OnSessionClosed;
        try { scheduledWake?.Cancel(); } catch { }
        _ = DisposeCoreAsync(entries, completion);
        return new ValueTask(completion.Task);
    }

    private async Task DisposeCoreAsync(QueryEntry[] entries, TaskCompletionSource completion)
    {
        var failure = Cancelled("The search broker is closing.");
        Exception? disposeFailure = null;
        var executions = entries.Where(entry => entry.Started)
            .Select(entry => entry.ExecutionCompletion.Task).ToArray();
        try
        {
            foreach (var entry in entries)
                CompleteEntry(entry, null, failure);

            SignalPump();
            // The broker owns this client. Closing it is the cancellation boundary for
            // active Soulseek searches and should happen before joining the scheduler,
            // which may be waiting briefly on the shared policy mutex.
            try { await client.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { disposeFailure = exception; }

            try { await pumpTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception exception) { disposeFailure ??= exception; }

            try { await Task.WhenAll(executions).ConfigureAwait(false); }
            catch (Exception exception) { disposeFailure ??= exception; }
        }
        catch (Exception exception)
        {
            disposeFailure = exception;
        }
        finally
        {
            try { pacer.Dispose(); }
            catch (Exception exception) { disposeFailure ??= exception; }
            try { stopping.Dispose(); }
            catch (Exception exception) { disposeFailure ??= exception; }
            try { pumpSignal.Dispose(); }
            catch (Exception exception) { disposeFailure ??= exception; }
        }

        if (disposeFailure is null)
            completion.TrySetResult();
        else
            completion.TrySetException(disposeFailure);
    }

    private async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                await pumpSignal.WaitAsync(stopping.Token).ConfigureAwait(false);
                while (await TryStartNextAsync().ConfigureAwait(false)) { }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    private async Task<bool> TryStartNextAsync()
    {
        QueryEntry? candidate;
        lock (gate)
        {
            if (disposed || policyFault is not null || !connected || active >= options.Concurrency || queue.First is null)
            {
                candidate = null;
            }
            else
            {
                candidate = queue.First.Value;
                ExpireQueuedWaitersLocked(candidate);
                if (candidate.Waiters.Count == 0)
                {
                    RemoveQueuedLocked(candidate);
                    RemoveInFlightLocked(candidate);
                    candidate = null;
                }
            }
        }

        if (candidate is null)
        {
            if (HasQueuedWork())
                NotifyQueuedWaitersAndSchedule();
            return false;
        }

        try
        {
            if (pacer.WaitMilliseconds > 0 || !pacer.TryReserve())
            {
                NotifyQueuedWaitersAndSchedule();
                return false;
            }
        }
        catch (Exception exception)
        {
            ReportPolicyFault(exception);
            return false;
        }

        Waiter[] waiters;
        lock (gate)
        {
            // Cancellation, connection close or disposal may have removed this
            // queued request while the policy file was being reserved.
            ExpireQueuedWaitersLocked(candidate);
            if (disposed || policyFault is not null || !connected || candidate.QueueNode is null || candidate.Waiters.Count == 0)
                return true;

            RemoveQueuedLocked(candidate);
            candidate.Started = true;
            candidate.StartedAt = timeProvider.GetTimestamp();
            active++;
            waiters = candidate.Waiters.ToArray();
            foreach (var waiter in waiters)
            {
                waiter.Started = true;
                waiter.StartNotified = true;
                waiter.StartSignal.TrySetResult(true);
            }
        }

        foreach (var waiter in waiters)
            InvokeStarted(waiter.OnStarted);
        _ = ExecuteEntryAsync(candidate);
        return true;
    }

    private async Task ExecuteEntryAsync(QueryEntry entry)
    {
        try
        {
            using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            Task<IReadOnlyList<SoulseekTrackSource>> operation;
            try
            {
                operation = client.SearchAsync(entry.Query, entry.Timeout, operationCancellation.Token)
                    ?? throw new InvalidOperationException("The search client returned no operation.");
            }
            catch (Exception exception)
            {
                CompleteEntry(entry, null, stopping.IsCancellationRequested
                    ? Cancelled("The search broker is closing.")
                    : exception);
                return;
            }

            var watchdog = Task.Delay(entry.Timeout + options.ResponseGrace, timeProvider, stopping.Token);
            var completed = await Task.WhenAny(operation, watchdog).ConfigureAwait(false);
            if (completed == watchdog)
            {
                CancelSafely(operationCancellation);
                try { await operation.ConfigureAwait(false); }
                catch { }

                if (stopping.IsCancellationRequested)
                    CompleteEntry(entry, null, Cancelled("The search broker is closing."));
                else
                    CompleteEntry(entry, null, new SpotifySeekSearchException("SEARCH_TIMEOUT", "Search source did not respond."));
                return;
            }

            try
            {
                var sources = await operation.ConfigureAwait(false) ?? Array.Empty<SoulseekTrackSource>();
                CompleteEntry(entry, sources, null);
            }
            catch (Exception exception)
            {
                CompleteEntry(entry, null, stopping.IsCancellationRequested
                    ? Cancelled("The search broker is closing.")
                    : exception);
            }
        }
        catch (Exception exception)
        {
            CompleteEntry(entry, null, stopping.IsCancellationRequested
                ? Cancelled("The search broker is closing.")
                : exception);
        }
        finally
        {
            entry.ExecutionCompletion.TrySetResult();
        }
    }

    private async Task<SpotifySeekSearchResponse> AwaitWaiterAsync(
        QueryEntry entry,
        Waiter waiter,
        TimeSpan? queueTimeout,
        CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(() =>
            ReleaseWaiter(entry, waiter, Cancelled(), queuedOnly: false));
        try
        {
            if (queueTimeout is { } timeout)
            {
                using var deadlineCancellation = new CancellationTokenSource();
                var deadline = Task.Delay(timeout, timeProvider, deadlineCancellation.Token);
                var started = await Task.WhenAny(waiter.StartSignal.Task, deadline).ConfigureAwait(false);
                if (started == deadline)
                {
                    await deadline.ConfigureAwait(false);
                    ReleaseWaiter(entry, waiter,
                        new SpotifySeekSearchException("SEARCH_QUEUE_TIMEOUT", "Waiting for a search slot reached its limit."),
                        queuedOnly: true);
                }
                else
                    deadlineCancellation.Cancel();
            }

            return await waiter.Completion.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ReleaseWaiter(entry, waiter, Cancelled(), queuedOnly: false);
            throw Cancelled();
        }
    }

    private void ReleaseWaiter(QueryEntry entry, Waiter waiter, Exception failure, bool queuedOnly)
    {
        bool released = false;
        lock (gate)
        {
            if (waiter.Completed || (queuedOnly && waiter.Started))
                return;

            waiter.Completed = true;
            entry.Waiters.Remove(waiter);
            waiter.StartSignal.TrySetResult(false);
            waiter.Completion.TrySetException(failure);
            released = true;

            if (!entry.Started && entry.Waiters.Count == 0)
            {
                RemoveQueuedLocked(entry);
                RemoveInFlightLocked(entry);
                entry.Completed = true;
            }
        }

        if (released)
            SignalPump();
    }

    private void ExpireQueuedWaitersLocked(QueryEntry entry)
    {
        var now = timeProvider.GetTimestamp();
        foreach (var waiter in entry.Waiters.ToArray())
        {
            if (waiter.Started || waiter.Completed)
                continue;

            Exception? failure = null;
            if (waiter.CancellationToken.IsCancellationRequested)
                failure = Cancelled();
            else if (waiter.QueueTimeout is { } timeout && timeProvider.GetElapsedTime(waiter.JoinedAt, now) >= timeout)
                failure = new SpotifySeekSearchException("SEARCH_QUEUE_TIMEOUT", "Waiting for a search slot reached its limit.");
            if (failure is null)
                continue;

            waiter.Completed = true;
            entry.Waiters.Remove(waiter);
            waiter.StartSignal.TrySetResult(false);
            waiter.Completion.TrySetException(failure);
        }
    }

    private void CompleteEntry(QueryEntry entry, IReadOnlyList<SoulseekTrackSource>? sources, Exception? failure)
    {
        Waiter[] waiters;
        IReadOnlyList<SoulseekTrackSource>? safeSources = null;
        long completedAt;
        if (failure is null)
        {
            try
            {
                safeSources = Array.AsReadOnly((sources ?? Array.Empty<SoulseekTrackSource>())
                    .Take(options.MaximumResultsPerQuery).ToArray());
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }

        lock (gate)
        {
            if (entry.Completed)
                return;

            failure = sessionFailure ?? failure;
            completedAt = timeProvider.GetTimestamp();
            entry.Completed = true;
            if (entry.Started)
                active--;
            RemoveQueuedLocked(entry);
            RemoveInFlightLocked(entry);
            waiters = entry.Waiters.ToArray();
            entry.Waiters.Clear();

            if (failure is null)
            {
                completedQueries++;
                AddCacheLocked(entry.Key, safeSources!);
            }
        }

        foreach (var waiter in waiters)
        {
            lock (gate)
            {
                if (waiter.Completed)
                    continue;
                waiter.Completed = true;
            }

            waiter.StartSignal.TrySetResult(waiter.Started);
            if (failure is not null)
                waiter.Completion.TrySetException(failure);
            else
            {
                var startedAt = waiter.JoinedAt > entry.StartedAt ? waiter.JoinedAt : entry.StartedAt;
                var queued = waiter.Started && waiter.JoinedAt < entry.StartedAt
                    ? timeProvider.GetElapsedTime(waiter.JoinedAt, entry.StartedAt)
                    : TimeSpan.Zero;
                var searched = waiter.Started ? timeProvider.GetElapsedTime(startedAt, completedAt) : TimeSpan.Zero;
                waiter.Completion.TrySetResult(new SpotifySeekSearchResponse(safeSources!, queued, searched, CacheHit: false));
            }
        }

        SignalPump();
    }

    private void AddCacheLocked(string key, IReadOnlyList<SoulseekTrackSource> sources)
    {
        if (options.MaximumCachedQueries == 0 || options.MaximumCachedResults == 0)
            return;

        RemoveCacheLocked(key);
        var lifetime = sources.Count == 0 ? options.EmptyCacheLifetime : options.PositiveCacheLifetime;
        if (lifetime <= TimeSpan.Zero)
            return;

        var entry = new CacheEntry(key, sources, timeProvider.GetUtcNow() + lifetime);
        var node = cacheOrder.AddLast(entry);
        cache.Add(key, node);
        cachedResultCount += sources.Count;
        while (cache.Count > options.MaximumCachedQueries || cachedResultCount > options.MaximumCachedResults)
            RemoveCacheLocked(cacheOrder.First!.Value.Key);
    }

    private bool TryGetCachedLocked(string key, out IReadOnlyList<SoulseekTrackSource> sources)
    {
        if (cache.TryGetValue(key, out var node))
        {
            if (node.Value.ExpiresAt > timeProvider.GetUtcNow())
            {
                sources = node.Value.Sources;
                return true;
            }
            RemoveCacheLocked(key);
        }

        sources = Array.Empty<SoulseekTrackSource>();
        return false;
    }

    private void RemoveCacheLocked(string key)
    {
        if (!cache.Remove(key, out var node))
            return;
        cachedResultCount -= node.Value.Sources.Count;
        cacheOrder.Remove(node);
    }

    private void NotifyInitialWaiter(QueryEntry entry, Waiter waiter)
    {
        Action? startedCallback = null;
        SpotifySeekSearchPolicySnapshot? policy = null;
        try
        {
            lock (gate)
            {
                if (waiter.Completed)
                    return;
                if (waiter.Started)
                {
                    waiter.StartNotified = true;
                    startedCallback = waiter.OnStarted;
                }
            }
        }
        catch { }

        if (startedCallback is null && !waiter.Started)
        {
            try { policy = pacer.Snapshot(); }
            catch (Exception exception) { ReportPolicyFault(exception); }
        }

        SpotifySeekSearchQueueInfo? info = null;
        if (startedCallback is null && policy is not null)
        {
            lock (gate)
            {
                if (!waiter.Completed)
                {
                    if (waiter.Started)
                    {
                        if (!waiter.StartNotified)
                        {
                            waiter.StartNotified = true;
                            startedCallback = waiter.OnStarted;
                        }
                    }
                    else if (entry.QueueNode is not null)
                    {
                        var position = 0;
                        for (var node = queue.First; node is not null; node = node.Next)
                        {
                            position++;
                            if (ReferenceEquals(node.Value, entry))
                                break;
                        }
                        info = new SpotifySeekSearchQueueInfo(GetWaitReasonLocked(policy), position,
                            EstimatedStartAt(policy, position));
                    }
                }
            }
        }

        if (startedCallback is not null)
            InvokeStarted(startedCallback);
        else
            InvokeQueued(waiter.OnQueued, info);
    }

    private void NotifyQueuedWaitersAndSchedule()
    {
        SpotifySeekSearchPolicySnapshot policy;
        try { policy = pacer.Snapshot(); }
        catch (Exception exception) { ReportPolicyFault(exception); return; }

        List<(Action<SpotifySeekSearchQueueInfo> Callback, SpotifySeekSearchQueueInfo Info)> notifications = [];
        lock (gate)
        {
            if (disposed || policyFault is not null || queue.Count == 0)
                return;
            var reason = GetWaitReasonLocked(policy);
            var position = 0;
            foreach (var entry in queue)
            {
                position++;
                var info = new SpotifySeekSearchQueueInfo(reason, position, EstimatedStartAt(policy, position));
                foreach (var waiter in entry.Waiters)
                    if (!waiter.Started && !waiter.Completed && waiter.OnQueued is { } callback)
                        notifications.Add((callback, info));
            }
        }

        foreach (var (callback, info) in notifications)
            InvokeQueued(callback, info);

        try
        {
            var wait = pacer.WaitMilliseconds;
            var delay = wait > 0
                ? Math.Min(wait, options.QueueUpdateInterval.TotalMilliseconds)
                : options.QueueUpdateInterval.TotalMilliseconds;
            ScheduleWake(TimeSpan.FromMilliseconds(Math.Max(1, delay)));
        }
        catch (Exception exception)
        {
            ReportPolicyFault(exception);
        }
    }

    private SpotifySeekSearchWaitReason GetWaitReasonLocked(SpotifySeekSearchPolicySnapshot policy) =>
        !connected ? SpotifySeekSearchWaitReason.Connection
        : policy.PausedUntil is not null ? SpotifySeekSearchWaitReason.Restriction
        : active >= options.Concurrency ? SpotifySeekSearchWaitReason.Concurrency
        : SpotifySeekSearchWaitReason.Pacing;

    private long EstimatedStartAt(SpotifySeekSearchPolicySnapshot policy, int position)
    {
        var start = policy.NextStartAt;
        var nowMilliseconds = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        start = Math.Max(start, nowMilliseconds);
        var offset = (double)Math.Max(0, position - 1) * pacer.IntervalMilliseconds;
        return (long)Math.Min(start + offset, 9_007_199_254_740_991d);
    }

    private bool HasQueuedWork()
    {
        lock (gate)
            return !disposed && policyFault is null && queue.Count > 0;
    }

    private void ScheduleWake(TimeSpan delay)
    {
        CancellationTokenSource wake;
        lock (gate)
        {
            if (disposed || scheduledWake is not null)
                return;
            wake = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            scheduledWake = wake;
        }
        _ = WakeAfterAsync(delay, wake);
    }

    private async Task WakeAfterAsync(TimeSpan delay, CancellationTokenSource wake)
    {
        var token = wake.Token;
        try { await Task.Delay(delay, timeProvider, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally
        {
            lock (gate)
                if (ReferenceEquals(scheduledWake, wake))
                    scheduledWake = null;
            wake.Dispose();
        }
        if (!token.IsCancellationRequested)
            SignalPump();
    }

    private void SignalPump()
    {
        if (disposed)
            return;
        try { pumpSignal.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private void RemoveQueuedLocked(QueryEntry entry)
    {
        if (entry.QueueNode is null)
            return;
        queue.Remove(entry.QueueNode);
        entry.QueueNode = null;
    }

    private void RemoveInFlightLocked(QueryEntry entry)
    {
        if (inFlight.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
            inFlight.Remove(entry.Key);
    }

    private void ThrowIfDisposedLocked() => ObjectDisposedException.ThrowIf(disposed, this);

    private bool IsDisposed()
    {
        lock (gate)
            return disposed;
    }

    private static SpotifySeekSearchException PolicyFailure(Exception exception) =>
        new("SEARCH_POLICY_ERROR", "The shared search policy could not be saved or read. No new Soulseek search was sent.", exception);

    private static SpotifySeekSearchException Cancelled(string message = "The search was cancelled.") =>
        new("CANCELLED", message);

    private static void CancelSafely(CancellationTokenSource source)
    {
        try { source.Cancel(); } catch { }
    }

    private static void InvokeQueued(Action<SpotifySeekSearchQueueInfo>? callback, SpotifySeekSearchQueueInfo? info)
    {
        if (callback is null || info is null)
            return;
        try { callback(info); } catch { }
    }

    private static void InvokeStarted(Action? callback)
    {
        if (callback is null)
            return;
        try { callback(); } catch { }
    }

    private static void ValidateOptions(SpotifySeekSearchBrokerOptions value)
    {
        if (value.Concurrency <= 0 || value.MaximumResultsPerQuery < 0 || value.MaximumCachedQueries < 0
            || value.MaximumCachedResults < 0 || value.ResponseGrace < TimeSpan.Zero
            || value.PositiveCacheLifetime < TimeSpan.Zero || value.EmptyCacheLifetime < TimeSpan.Zero
            || value.QueueUpdateInterval <= TimeSpan.Zero
            || value.ResponseGrace > MaximumSupportedDuration
            || value.PositiveCacheLifetime > MaximumSupportedDuration
            || value.EmptyCacheLifetime > MaximumSupportedDuration
            || value.QueueUpdateInterval > MaximumSupportedDuration)
            throw new ArgumentOutOfRangeException(nameof(value), "Search broker limits must be non-negative, no longer than one day, and queue updates must be positive.");
    }

    private sealed class QueryEntry(string key, string query, TimeSpan timeout)
    {
        public string Key { get; } = key;
        public string Query { get; } = query;
        public TimeSpan Timeout { get; } = timeout;
        public List<Waiter> Waiters { get; } = [];
        public TaskCompletionSource ExecutionCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<QueryEntry>? QueueNode { get; set; }
        public bool Started { get; set; }
        public bool Completed { get; set; }
        public long StartedAt { get; set; }
    }

    private sealed class Waiter(long joinedAt, TimeSpan? queueTimeout, CancellationToken cancellationToken,
        Action<SpotifySeekSearchQueueInfo>? onQueued, Action? onStarted)
    {
        public long JoinedAt { get; } = joinedAt;
        public TimeSpan? QueueTimeout { get; } = queueTimeout;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public Action<SpotifySeekSearchQueueInfo>? OnQueued { get; } = onQueued;
        public Action? OnStarted { get; } = onStarted;
        public TaskCompletionSource<bool> StartSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<SpotifySeekSearchResponse> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Started { get; set; }
        public bool StartNotified { get; set; }
        public bool Completed { get; set; }
    }

    private sealed record CacheEntry(string Key, IReadOnlyList<SoulseekTrackSource> Sources, DateTimeOffset ExpiresAt);
}

