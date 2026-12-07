using System.Collections.Concurrent;
using System.Net.Sockets;

namespace SpotifySeek.Native.Core;

internal sealed record SpotifyNativeDownloadItem(
    SpotifyTrackSearchRequest Search, Func<SoulseekTrackSource, string>? ResolveDestination = null,
    SpotifyNativeDownloadIdentity? Identity = null);

internal sealed record SpotifyNativeDownloadResult(
    SpotifyDownloadFileStatus? Receipt, int Attempts, SpotifyTrackSearchOutcome? Search, SpotifyTrackSearchError? Error,
    string? Path = null);

internal sealed record SpotifyNativeDownloadProgress(
    int Attempt, SpotifyTrackSearchProgress? Search, SoulseekTransferStatus? Transfer, double? ExpectedBytes = null);

internal enum SoulseekPeerFailure
{
    Error,
    Unavailable,
    RejectedContent
}

internal sealed class SoulseekPeerTransferException(SoulseekPeerFailure reason, string message) : IOException(message)
{
    public SoulseekPeerFailure Reason { get; } = reason;
}

// The batch owns the attempt deadline. The transport records received bytes on the active budget
// and returns only after it has released the attempt's sockets and any owned partial.
internal delegate Task<SpotifyDownloadFileStatus> SoulseekDownloadAttempt(
    SoulseekTrackSource source, string destination, SoulseekTransferBudget budget,
    Action<long> progress, CancellationToken cancellationToken, SpotifyPartialFileJournal? partials);

internal sealed class SpotifyNativeDownloadBatch(
    SpotifyTrackSearchCoordinator search, SoulseekDownloadAttempt download,
    SoulseekTransferTiming? timing = null, TimeProvider? timeProvider = null, SpotifyNativeDownloadHistory? history = null)
{
    private const int MaximumAttempts = 4;
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _reservedSources = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<SpotifyNativeDownloadResult>> RunAsync(
        IReadOnlyList<SpotifyNativeDownloadItem> items, int parallelism,
        Action<int, SpotifyNativeDownloadProgress>? onProgress = null, CancellationToken cancellationToken = default,
        Action<int, SpotifyNativeDownloadResult>? onResult = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);
        cancellationToken.ThrowIfCancellationRequested();
        if (items.Count == 0) return [];

        var results = new SpotifyNativeDownloadResult[items.Count];
        var gate = new object();
        var active = new Dictionary<int, SoulseekTransferBudget>();
        var admitted = 0;
        var finishing = false;

        void CheckTail()
        {
            lock (gate)
            {
                if (finishing || cancellationToken.IsCancellationRequested || admitted != items.Count || active.Count == 0)
                    return;
                if (active.Values.Any(budget => budget.Status is not { Extended: true, Timeout: null })) return;
                foreach (var budget in active.Values) finishing |= budget.GrantFinalGrace();
            }
        }

        using var stopTail = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watch = WatchTailAsync(CheckTail, stopTail.Token);
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, items.Count), new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = cancellationToken,
                TaskScheduler = TaskScheduler.Default
            }, async (index, token) =>
            {
                var budget = new SoulseekTransferBudget(timing, timeProvider);
                lock (gate)
                {
                    admitted++;
                    active.Add(index, budget);
                }
                try
                {
                    var result = await RunWithHistoryAsync(items[index], budget, Report, token).ConfigureAwait(false);
                    results[index] = result;
                    try { onResult?.Invoke(index, result); }
                    catch (Exception) { } // Display observers do not own the result.
                }
                finally
                {
                    lock (gate) active.Remove(index);
                    CheckTail();
                }

                void Report(SpotifyNativeDownloadProgress progress)
                {
                    CheckTail();
                    try { onProgress?.Invoke(index, progress); }
                    catch (Exception) { } // Display observers do not own the attempt.
                }
            }).ConfigureAwait(false);
            return results;
        }
        finally
        {
            stopTail.Cancel();
            await watch.ConfigureAwait(false);
        }
    }

    private Task<SpotifyNativeDownloadResult> RunWithHistoryAsync(
        SpotifyNativeDownloadItem item, SoulseekTransferBudget budget, Action<SpotifyNativeDownloadProgress> report,
        CancellationToken cancellationToken)
    {
        if (item.Identity is not { } identity) return RunItemAsync(item, budget, report, cancellationToken);
        var store = history ?? throw new InvalidOperationException("A library download requires an owned history store.");
        var preference = item.Search.PreferredFormat;
        return store.WithTrackAsync(identity.Uri, preference, async () =>
        {
            SpotifyDownloadReuseResult? reused;
            try { reused = await store.ReuseAsync(identity, item.Search, cancellationToken).ConfigureAwait(false); }
            catch (SpotifyRejectedDownloadException error)
            {
                return new SpotifyNativeDownloadResult(null, 0, null, new("WRONG_VERSION_PRESENT", error.Message));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new SpotifyNativeDownloadResult(null, 0, null, new("FILE_ERROR", error.Message));
            }
            if (reused is not null) return new(reused.Status, 0, null, null, reused.Path);

            var completed = await RunItemAsync(item, budget, report, cancellationToken).ConfigureAwait(false);
            if (completed.Path is not { } destination || completed.Receipt is not { } status) return completed;
            try
            {
                var match = status == SpotifyDownloadFileStatus.Downloaded ? completed.Search : null;
                await store.RecordCompletedAsync(identity.Uri, preference, destination, match?.SelectedSource,
                    match?.Match, status == SpotifyDownloadFileStatus.Exists ? item.Search : null).ConfigureAwait(false);
                return completed;
            }
            catch (SpotifyRejectedDownloadException error)
            {
                return completed with { Receipt = null, Error = new("WRONG_VERSION_PRESENT", error.Message) };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return completed with { Error = new("HISTORY_ERROR", error.Message) };
            }
        }, cancellationToken);
    }

    private async Task<SpotifyNativeDownloadResult> RunItemAsync(
        SpotifyNativeDownloadItem item, SoulseekTransferBudget budget,
        Action<SpotifyNativeDownloadProgress> report, CancellationToken cancellationToken)
    {
        var original = item.Search;
        var context = original.Context ?? new SpotifyTrackSearchContext();
        var excluded = new HashSet<string>(context.ExcludedPeers ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var competingSources = new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);
        var attempts = 0;
        var fresh = original.ForceFresh;
        SpotifyTrackSearchOutcome? found = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = budget.Status;
            if (status.Timeout is { } stopped)
                return Failed(TimeoutFailure(new SoulseekTransferTimeoutException(stopped)));

            foreach (var released in competingSources.Where(pair => pair.Value.IsCompleted).Select(pair => pair.Key).ToArray())
                competingSources.Remove(released);
            var busyDuringSelection = new HashSet<string>(competingSources.Keys, StringComparer.OrdinalIgnoreCase);
            if (context.BusySourceKeys is { } knownBusy) busyDuringSelection.UnionWith(knownBusy);
            var limit = status.Finishing && (original.MaximumSearchDuration is null || status.Remaining < original.MaximumSearchDuration)
                ? status.Remaining : original.MaximumSearchDuration;
            try
            {
                found = await search.SearchAsync(original with
                {
                    Context = context with { ExcludedPeers = excluded, BusySourceKeys = busyDuringSelection },
                    ForceFresh = fresh,
                    MaximumSearchDuration = limit
                }, update => report(new(attempts + 1, update, null)), cancellationToken).ConfigureAwait(false);
            }
            catch (SpotifySeekSearchException) when (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.Status.Timeout is { } afterSearch)
                return Failed(TimeoutFailure(new SoulseekTransferTimeoutException(afterSearch)));
            context = context with { Results = found.Results, ReviewResults = found.ReviewResults };
            fresh = false;
            if (found.SelectedSource is not { } source)
            {
                if (competingSources.Count == 0)
                    return Failed(new(found.FailureCode ?? "NOT_FOUND", found.FailureMessage ?? "No suitable peer was found."));
                var released = Task.WhenAny(competingSources.Values);
                var waiting = budget.Status;
                try
                {
                    if (waiting.Finishing)
                        await released.WaitAsync(waiting.Remaining, timeProvider ?? TimeProvider.System, cancellationToken).ConfigureAwait(false);
                    else
                        await released.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return Failed(TimeoutFailure(new SoulseekTransferTimeoutException(SoulseekTransferTimeout.FinalWindow)));
                }
                continue;
            }

            var key = SpotifyTrackMatcher.SourceKey(source);
            var lease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = _reservedSources.GetOrAdd(key, lease);
            if (!ReferenceEquals(holder, lease))
            {
                competingSources[key] = holder.Task;
                continue;
            }

            var attemptStarted = false;
            try
            {
                var destination = item.Identity is { } identity
                    ? Path.Combine(identity.Directory, SpotifyNativeDownloadHistory.SongFileName(
                        original.Track, source.FileType ?? Path.GetExtension(source.File) ?? original.PreferredFormat))
                    : (item.ResolveDestination ?? throw new InvalidOperationException("No download destination is configured."))(source);
                if (SpotifySongFilePublisher.ExistingDestination(destination))
                    return new(SpotifyDownloadFileStatus.Exists, attempts, found, null, destination);
                attempts++;
                attemptStarted = true;
                var receipt = await budget.RunAttemptAsync(token =>
                {
                    ReportTransfer();
                    return download(source, destination, budget, _ => ReportTransfer(), token,
                        item.Identity is null ? null : history?.Partials);
                }, cancellationToken).ConfigureAwait(false);
                return new(receipt, attempts, found, null, destination);

                void ReportTransfer() => report(new(attempts, null, budget.Status, source.Size));
            }
            catch (Exception error) when (attemptStarted && PeerFailure(error) is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var failure = PeerFailure(error)!;
                if (attempts >= MaximumAttempts || string.IsNullOrWhiteSpace(source.User))
                    return Failed(failure);
                excluded.Add(source.User.Trim());
                context = context with { LastError = failure };
                fresh = failure.Code == "PEER_UNAVAILABLE";
                competingSources.Clear();
            }
            catch (SoulseekTransferTimeoutException error)
            {
                return Failed(TimeoutFailure(error));
            }
            catch (SpotifySeekSearchException error)
            {
                return Failed(new(error.Code, error.Message));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Failed(new("FILE_ERROR", error.Message));
            }
            finally
            {
                _reservedSources.TryRemove(key, out _);
                lease.TrySetResult();
            }
        }

        SpotifyNativeDownloadResult Failed(SpotifyTrackSearchError error) => new(null, attempts, found, error);
    }

    private static SpotifyTrackSearchError? PeerFailure(Exception error) => error switch
    {
        SoulseekPeerTransferException { Reason: SoulseekPeerFailure.Unavailable } => new("PEER_UNAVAILABLE", error.Message),
        SoulseekPeerTransferException { Reason: SoulseekPeerFailure.RejectedContent } => new("REJECTED_CONTENT", error.Message),
        SoulseekPeerTransferException or SocketException or EndOfStreamException or InvalidDataException or
            IOException { InnerException: SocketException } => new("PEER_ERROR", error.Message),
        SoulseekTransferTimeoutException { Reason: SoulseekTransferTimeout.NoProgress or SoulseekTransferTimeout.Stalled } timeout
            => TimeoutFailure(timeout),
        _ => null
    };

    private static SpotifyTrackSearchError TimeoutFailure(SoulseekTransferTimeoutException error) =>
        new(error.Reason switch
        {
            SoulseekTransferTimeout.NoProgress => "NO_PROGRESS",
            SoulseekTransferTimeout.Stalled => "STALLED",
            SoulseekTransferTimeout.MaximumDuration => "MAX_DURATION",
            _ => "FINAL_WINDOW"
        }, error.Message);

    private static async Task WatchTailAsync(Action check, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false)) check();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }
}
