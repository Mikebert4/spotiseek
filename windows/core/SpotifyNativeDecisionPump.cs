using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SpotifySeek.Native.Core;

/// <summary>Owns batch admission and per-transfer match decisions for one supervised worker pipe session.</summary>
public sealed class SpotifyNativeDecisionPump(HttpClient client, TimeSpan? pollInterval = null)
{
    private readonly TimeSpan _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(300);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Ready => _ready.Task;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var active = new Dictionary<string, DecisionWork>(StringComparer.Ordinal);
        var retired = new List<DecisionWork>();
        var prior = new ConcurrentDictionary<long, SpotifyTrackSearchContext>();
        SpotifyNativeBatchPlan[] batchPlans = [];
        SpotifyNativeRetryPlan[] retryPlans = [];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var progress = active.Values.Select(item => new { item.Id, Progress = item.Progress })
                        .Where(item => item.Progress is not null).ToArray();
                    var inbox = await PollAsync(progress, batchPlans, retryPlans, cancellationToken).ConfigureAwait(false);
                    batchPlans = inbox.Batches.Select(batch => SpotifyNativeBatchPlanner.Plan(batch, inbox.QueuedSearches))
                        .OfType<SpotifyNativeBatchPlan>().ToArray();
                    retryPlans = inbox.RetryPages.Select(SpotifyNativeBatchPlanner.PlanRetries).ToArray();
                    _ready.TrySetResult();
                    var pending = inbox.Requests.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                    foreach (var item in active.Values.Where(item => !pending.Contains(item.Id)).ToArray())
                    {
                        active.Remove(item.Id);
                        item.Cancel();
                        retired.Add(item);
                    }
                    foreach (var item in retired.Where(item => item.Task.IsCompleted).ToArray())
                    {
                        await item.Task.ConfigureAwait(false);
                        item.Dispose();
                        retired.Remove(item);
                    }
                    var transfers = inbox.Transfers.ToHashSet();
                    foreach (var key in prior.Keys)
                        if (!transfers.Contains(key)) prior.TryRemove(key, out _);

                    foreach (var request in inbox.Requests)
                    {
                        if (!active.ContainsKey(request.Id))
                        {
                            var work = new DecisionWork(request.Id, cancellationToken);
                            active.Add(request.Id, work);
                            work.Task = DecideAsync(request, work, prior);
                        }
                    }

                    foreach (var work in active.Values)
                    {
                        if (!work.Task.IsCompleted || work.Published) continue;
                        var result = await work.Task.ConfigureAwait(false);
                        if (result is null) continue;
                        await PublishAsync(work.Id, result, cancellationToken).ConfigureAwait(false);
                        work.Published = true;
                    }
                }
                catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    // Keep outstanding decisions tied to their IDs during a transient pipe error.
                    // The next successful poll identifies requests cancelled or invalidated in Node.
                }
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            _ready.TrySetCanceled(cancellationToken);
            var remaining = active.Values.Concat(retired).ToArray();
            foreach (var work in remaining) work.Cancel();
            await Task.WhenAll(remaining.Select(work => work.Task)).ConfigureAwait(false);
            foreach (var work in remaining) work.Dispose();
        }
    }

    private async Task<DecisionAnswer?> DecideAsync(
        DecisionRequest request, DecisionWork work, ConcurrentDictionary<long, SpotifyTrackSearchContext> previous)
    {
        try
        {
            previous.TryGetValue(request.TransferId, out var saved);
            var context = (saved ?? new()) with
            {
                ExcludedPeers = request.ExcludedPeers?.ToHashSet(StringComparer.OrdinalIgnoreCase),
                BusyTransferKeys = request.BusySources?.ToHashSet(StringComparer.OrdinalIgnoreCase),
                LastError = request.LastError
            };
            var coordinator = new SpotifyTrackSearchCoordinator(new SpotifyWorkerQueryBroker(client, decisionId: request.Id));
            var outcome = await coordinator.SearchAsync(
                new(request.Track, request.Preference, request.Feedback, context, request.ForceFresh, request.ApprovedSource,
                    request.MaximumSearchMs is > 0 and <= 86_400_000 ? TimeSpan.FromMilliseconds(request.MaximumSearchMs.Value) : null),
                progress => work.Progress = DecisionProgress.From(progress), work.Token).ConfigureAwait(false);
            work.Token.ThrowIfCancellationRequested();
            previous[request.TransferId] = new(outcome.Results, outcome.ReviewResults);
            if (outcome.Selected && outcome.Match is { } match)
                return new("selected", Match: new(match.Source, match.Score, match.Reason, outcome.SelectedQuery));
            if (outcome.FailureCode == "MATCH_REVIEW")
                return new("review", Candidates: outcome.Candidates.Select(item => new DecisionCandidate(item.Source, item.Score, item.Reason)).ToArray());
            // The worker wire predates native-session terminal codes.
            var failureCode = SpotifySeekSearchException.IsTerminalCode(outcome.FailureCode)
                ? "SEARCH_FAILED" : outcome.FailureCode ?? "SEARCH_FAILED";
            return new("failed", Code: failureCode, Message: outcome.FailureMessage);
        }
        catch (Exception) when (work.Token.IsCancellationRequested) { return null; }
        catch (Exception)
        {
            return new("failed", Code: "SEARCH_FAILED", Message: "The native search could not evaluate this track.");
        }
    }

    private async Task<DecisionInbox> PollAsync(object progress, SpotifyNativeBatchPlan[] batchPlans,
        SpotifyNativeRetryPlan[] retryPlans, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var reply = await client.PostAsJsonAsync(
            new Uri(SpotifyWorkerApiClient.WorkerRoot, "native-decisions/poll"), new { progress, batchPlans, retryPlans },
            timeout.Token).ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();
        var result = await reply.Content.ReadFromJsonAsync<DecisionInbox>(cancellationToken: timeout.Token).ConfigureAwait(false);
        if (result?.Requests is null || result.Transfers is null || result.Batches is null || result.RetryPages is null || result.QueuedSearches < 0
            || result.Requests.Length > 20 || result.Transfers.Length > 20 || result.Batches.Length > 20 || result.RetryPages.Length > 20
            || result.Requests.Any(item => item is null || !Guid.TryParseExact(item.Id, "N", out _))
            || result.Batches.Any(item => item is null || !Guid.TryParseExact(item.Id, "N", out _)
                || item.Maximum is < 1 or > 20 || item.Active < 0 || item.Active > item.Maximum
                || item.Next < item.Active || item.Total < item.Next)
            || result.RetryPages.Any(page => page is null || !Guid.TryParseExact(page.Id, "N", out _)
                || page.From < 0 || page.Failures is not { Length: > 0 and <= 256 }
                || page.Failures.Any(failure => failure is null || failure.Index < 0 || failure.Code is not { Length: > 0 and <= 128 })))
            throw new JsonException("The worker returned an invalid decision inbox.");
        return result;
    }

    private async Task PublishAsync(string id, DecisionAnswer answer, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var reply = await client.PutAsJsonAsync(new Uri(SpotifyWorkerApiClient.WorkerRoot, "native-decisions/" + id),
            answer, timeout.Token).ConfigureAwait(false);
        if (reply.StatusCode != HttpStatusCode.NotFound) reply.EnsureSuccessStatusCode();
    }

    private sealed class DecisionWork(string id, CancellationToken lifetime) : IDisposable
    {
        private readonly CancellationTokenSource _token = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public string Id { get; } = id;
        public CancellationToken Token => _token.Token;
        public volatile DecisionProgress? Progress;
        public Task<DecisionAnswer?> Task { get; set; } = System.Threading.Tasks.Task.FromResult<DecisionAnswer?>(null);
        public bool Published { get; set; }
        public void Cancel() => _token.Cancel();
        public void Dispose() => _token.Dispose();
    }

    private sealed record DecisionInbox(long[] Transfers, DecisionRequest[] Requests, SpotifyNativeBatchSnapshot[] Batches,
        SpotifyNativeRetryPage[] RetryPages, int QueuedSearches);
    private sealed record DecisionRequest(
        string Id, long TransferId, SpotifyTrackMetadata Track, string Preference, TrackMatchFeedback? Feedback,
        string[]? ExcludedPeers, string[]? BusySources, SpotifyTrackSearchError? LastError, bool ForceFresh,
        SoulseekTrackSource? ApprovedSource, double? MaximumSearchMs);
    private sealed record DecisionCandidate(SoulseekTrackSource Source, int Score, string Reason, string? Query = null);
    private sealed record DecisionAnswer(string Kind, DecisionCandidate? Match = null, DecisionCandidate[]? Candidates = null,
        string? Code = null, string? Message = null);

    private sealed record DecisionProgress(string State, string Message, string SearchQuery, string SearchStage,
        bool SearchQueued, string? SearchWaitReason, long? SearchWaitUntil, int? SearchQueuePosition,
        double SearchQueryMs, double SearchQueuedMs, DecisionQueryDetail[] SearchDetails)
    {
        public static DecisionProgress From(SpotifyTrackSearchProgress progress) => new(
            "searching", (progress.Queued ? progress.Queue?.Reason is SpotifySeekSearchWaitReason.Restriction or SpotifySeekSearchWaitReason.Connection
                ? "Waiting for Soulseek to reconnect safely. " : "Waiting for the shared search allowance. " : "") +
                $"{progress.QueryKind} · search {progress.QueryIndex}/{progress.QueryCount}",
            progress.Query, progress.QueryKind, progress.Queued,
            progress.Queue?.Reason switch
            {
                SpotifySeekSearchWaitReason.Concurrency => "slot",
                { } reason => reason.ToString().ToLowerInvariant(),
                _ => null
            },
            progress.Queue?.EstimatedStartAtUnixMilliseconds, progress.Queue?.Position,
            progress.SearchTime.TotalMilliseconds, progress.QueueTime.TotalMilliseconds,
            progress.Details.TakeLast(20).Select(detail => new DecisionQueryDetail(detail.Kind, detail.Query, detail.SourceCount,
                detail.SearchTime.TotalMilliseconds, detail.QueueTime.TotalMilliseconds, detail.CacheHit, detail.ErrorCode)).ToArray());
    }

    private sealed record DecisionQueryDetail(string Stage, string Query, int Sources,
        double QueryMs, double QueuedMs, bool CacheHit, string? Error);
}
