using System.Collections.Concurrent;
using System.Net.Sockets;

namespace SpotifySeek.Native.Core;

internal sealed record SpotifyNativeDownloadItem(
    SpotifyTrackSearchRequest Search, Func<SoulseekTrackSource, string>? ResolveDestination = null,
    SpotifyNativeDownloadIdentity? Identity = null, SpotifyPlaylist? Playlist = null, SpotifyNativeReviewDecision? Review = null,
    string? ExpectedFileRevision = null);

internal sealed record SpotifyNativeDownloadResult(
    SpotifyDownloadFileStatus? Receipt, int Attempts, SpotifyTrackSearchOutcome? Search, SpotifyTrackSearchError? Error,
    string? Path = null, string? ReviewId = null, string? FileRevision = null, string? ArchivedPath = null);

internal sealed record SpotifyNativeDownloadProgress(
    int Attempt, SpotifyTrackSearchProgress? Search, SoulseekTransferStatus? Transfer, double? ExpectedBytes = null, bool Skipping = false,
    string? RetryCode = null);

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
    Action<long> progress, CancellationToken cancellationToken, SpotifyPartialFileJournal? partials, Action<Action>? commit,
    IReadOnlyList<string>? rejectedHashes);

internal sealed class SpotifyNativeDownloadBatch(
    SpotifyTrackSearchCoordinator search, SoulseekDownloadAttempt download,
    SoulseekTransferTiming? timing = null, TimeProvider? timeProvider = null, SpotifyNativeDownloadHistory? history = null)
{
    public SpotifyNativeDownloadHistory History => history
        ?? throw new InvalidOperationException("Download library commands require an owned history store.");

    private const int MaximumAttempts = 4;
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _reservedSources = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<SpotifyNativeDownloadResult>> RunAsync(
        IReadOnlyList<SpotifyNativeDownloadItem> items, int parallelism,
        Action<int, SpotifyNativeDownloadProgress>? onProgress = null, CancellationToken cancellationToken = default,
        Action<int, SpotifyNativeDownloadResult>? onResult = null, Action? onFinishing = null)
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
                if (!finishing) return;
            }

            try { onFinishing?.Invoke(); }
            catch (Exception) { } // Display observers do not own the attempt.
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

    private async Task<SpotifyNativeDownloadResult> RunWithHistoryAsync(
        SpotifyNativeDownloadItem item, SoulseekTransferBudget budget, Action<SpotifyNativeDownloadProgress> report,
        CancellationToken cancellationToken)
    {
        if (item.Identity is not { } identity)
            return await RunItemAsync(item, budget, report, cancellationToken).ConfigureAwait(false);

        var store = History;
        SpotifyNativeSkippedSongs.ActiveSong? activity;
        try { activity = store.SkippedSongs.TryAdmit(identity.Uri, cancellationToken, item.ExpectedFileRevision is not null); }
        catch (SpotifyWrongVersionException error)
        {
            return new(null, 0, null, new(error.Code, error.Message));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(null, 0, null, new("SKIP_LIST_ERROR", "Could not read the saved skip choices."));
        }
        if (activity is null) return Skipped();

        await using (activity.ConfigureAwait(false))
        using (activity.Token.Register(() =>
        {
            if (activity.SkipRequested) report(new(0, null, null, Skipping: true));
        }))
        {
            try
            {
                return await store.WithTrackAsync(identity.Uri, item.Search.PreferredFormat,
                    () => RunLibraryItemAsync(store, item, identity, budget, report, activity.Token, activity.Commit),
                    activity.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (activity.SkipRequested && !cancellationToken.IsCancellationRequested)
            {
                return Skipped();
            }
        }

        static SpotifyNativeDownloadResult Skipped() => new(SpotifyDownloadFileStatus.Skipped, 0, null, null);
    }

    private async Task<SpotifyNativeDownloadResult> RunLibraryItemAsync(SpotifyNativeDownloadHistory historyStore,
        SpotifyNativeDownloadItem item, SpotifyNativeDownloadIdentity identity, SoulseekTransferBudget budget,
        Action<SpotifyNativeDownloadProgress> report, CancellationToken cancellationToken, Action<Action> commit)
    {
        string? archivedPath = null;
        if (item.ExpectedFileRevision is { } expected)
        {
            try
            {
                archivedPath = await historyStore.ArchiveWrongVersionAsync(identity, item.Search, expected, cancellationToken, commit)
                    .ConfigureAwait(false);
            }
            catch (SpotifyWrongVersionException error) { return Failed(error.Code, error.Message); }
            catch (Exception error) when (IsReviewFailure(error))
            {
                return Failed("ARCHIVE_ERROR", "Could not archive the original song. Its file has been kept in place.");
            }
        }

        SpotifyNativeMatchReviews? reviews = null;
        SoulseekTrackSource? approved = null;
        try
        {
            if (item.Playlist is not null) reviews = historyStore.MatchReviews;
            if (item.Review is { } decision)
            {
                var pending = reviews?.Read(decision.ReviewId);
                if (pending is null) return Failed("REVIEW_HANDLED", "This review has already been handled.");
                if (decision.CandidateId is { } id)
                {
                    approved = pending.Candidates.FirstOrDefault(candidate => candidate.Id == id)?.Source.ToSearchSource();
                    if (approved is null) return Failed("REVIEW_HANDLED", "This suggestion is no longer available.");
                }
                else if (!await reviews!.RejectAsync(decision.ReviewId, cancellationToken, commit).ConfigureAwait(false))
                    return Failed("REVIEW_HANDLED", "This review has already been handled.");
            }
            if (reviews is not null)
                item = item with { Search = item.Search with
                {
                    Feedback = reviews.ReadFeedback(identity.Uri),
                    ApprovedSource = approved,
                    RequireApprovedSource = approved is not null
                } };
        }
        catch (Exception error) when (IsReviewFailure(error)) { return ReviewFailure(); }

        var request = item.Search;
        SpotifyNativeDownloadResult completed;
        try
        {
            var reused = await historyStore.ReuseAsync(identity, request, cancellationToken, commit).ConfigureAwait(false);
            if (reused is not null) completed = new(reused.Status, 0, null, null, reused.Path,
                FileRevision: reused.FileRevision, ArchivedPath: archivedPath);
            else
            {
                var pending = item.Review is null && archivedPath is null ? reviews?.Find(identity, request.PreferredFormat) : null;
                completed = pending is null
                    ? await RunItemAsync(item, budget, report, cancellationToken, commit).ConfigureAwait(false)
                    : Failed("MATCH_REVIEW", "A possible match needs checking.") with { ReviewId = pending.Id };
                completed = completed with { ArchivedPath = archivedPath };
                if (completed.Path is { } destination && completed.Receipt is { } status)
                {
                    var match = status == SpotifyDownloadFileStatus.Downloaded ? completed.Search : null;
                    try
                    {
                        var revision = await historyStore.RecordCompletedAsync(identity.Uri, request.PreferredFormat, destination,
                            match?.SelectedSource, match?.Match, status == SpotifyDownloadFileStatus.Exists ? request : null)
                            .ConfigureAwait(false);
                        completed = completed with { FileRevision = revision };
                    }
                    catch (Exception error) when (error is not SpotifyRejectedDownloadException && (error is IOException or UnauthorizedAccessException))
                    {
                        return completed with { Error = new("HISTORY_ERROR", error.Message) };
                    }
                }
            }
        }
        catch (SpotifyRejectedDownloadException error) { return Failed("WRONG_VERSION_PRESENT", error.Message); }
        catch (InvalidDataException) { return ReviewFailure(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Failed("FILE_ERROR", error.Message); }

        if (reviews is null) return completed;
        try
        {
            if (completed.Error?.Code == "MATCH_REVIEW" && completed.Search is { Candidates.Count: > 0 } result)
            {
                var id = await reviews.SaveReviewAsync(identity, request, item.Playlist!, result.Candidates, cancellationToken, commit)
                    .ConfigureAwait(false);
                return completed with { ReviewId = id };
            }
            if (approved is not null && completed.Receipt is not null)
            {
                var selected = completed.Receipt == SpotifyDownloadFileStatus.Downloaded ? completed.Search?.SelectedSource : null;
                if (selected is null && completed.Path is { } recordedPath)
                    selected = await historyStore.ReadRecordedSourceAsync(identity.Uri, request.PreferredFormat, recordedPath)
                        .ConfigureAwait(false);
                var endorsed = selected is not null && SpotifyTrackMatcher.SameSourceVersion(selected, approved) ? selected : null;
                try
                {
                    await reviews.CompleteApprovalAsync(item.Review!.ReviewId, endorsed, cancellationToken, commit)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The file has already completed. The review can be resolved later from its history.
                }
            }
            return completed;
        }
        catch (Exception error) when (IsReviewFailure(error))
        {
            return completed with { Error = ReviewFailure().Error };
        }

        SpotifyNativeDownloadResult Failed(string code, string message) => new(null, 0, null, new(code, message), ArchivedPath: archivedPath);
        SpotifyNativeDownloadResult ReviewFailure() => Failed("REVIEW_ERROR", "Could not read or save the match review.");
        static bool IsReviewFailure(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException;
    }

    private async Task<SpotifyNativeDownloadResult> RunItemAsync(
        SpotifyNativeDownloadItem item, SoulseekTransferBudget budget,
        Action<SpotifyNativeDownloadProgress> report, CancellationToken cancellationToken, Action<Action>? commit = null)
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
                        item.Identity is null ? null : history?.Partials, commit, original.Feedback?.Hashes);
                }, cancellationToken).ConfigureAwait(false);
                return new(receipt, attempts, found, null, destination);

                void ReportTransfer() => report(new(attempts, null, budget.Status, source.Size));
            }
            catch (Exception error) when (attemptStarted && PeerFailure(error) is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var failure = PeerFailure(error)!;
                if (original.RequireApprovedSource || attempts >= MaximumAttempts || string.IsNullOrWhiteSpace(source.User))
                    return Failed(failure);
                excluded.Add(source.User.Trim());
                context = context with { LastError = failure };
                report(new(attempts, null, null, RetryCode: failure.Code));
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
