namespace SpotifySeek.Native.Core;

public sealed record SpotifyTrackSearchError(string Code, string Message);

public sealed record SpotifyTrackSearchContext(
    IReadOnlyList<SoulseekTrackSource>? Results = null,
    IReadOnlyList<SoulseekTrackSource>? ReviewResults = null,
    IReadOnlySet<string>? ExcludedPeers = null,
    IReadOnlySet<string>? BusySourceKeys = null,
    SpotifyTrackSearchError? LastError = null,
    IReadOnlySet<string>? BusyTransferKeys = null);

public sealed record SpotifyTrackSearchRequest(
    SpotifyTrackMetadata Track,
    string PreferredFormat,
    TrackMatchFeedback? Feedback = null,
    SpotifyTrackSearchContext? Context = null,
    bool ForceFresh = false,
    SoulseekTrackSource? ApprovedSource = null,
    TimeSpan? MaximumSearchDuration = null,
    bool RequireApprovedSource = false);

public sealed record SpotifyTrackSearchProgress(
    string State,
    string QueryKind,
    string Query,
    int QueryIndex,
    int QueryCount,
    bool Queued,
    SpotifySeekSearchQueueInfo? Queue,
    TimeSpan SearchTime,
    TimeSpan QueueTime,
    IReadOnlyList<SpotifyTrackSearchQueryDetail> Details);

public sealed record SpotifyTrackSearchQueryDetail(
    string Kind,
    string Query,
    int SourceCount,
    TimeSpan SearchTime,
    TimeSpan QueueTime,
    TimeSpan ElapsedTime,
    bool CacheHit,
    string? ErrorCode = null);

public sealed record SpotifyTrackSearchOutcome(
    SoulseekTrackSource? SelectedSource,
    TrackMatchScore? Match,
    IReadOnlyList<TrackMatchScore> Candidates,
    bool ReviewOnly,
    string? FailureCode,
    string? FailureMessage,
    IReadOnlyList<SoulseekTrackSource> Results,
    IReadOnlyList<SoulseekTrackSource> ReviewResults,
    IReadOnlyList<SpotifyTrackSearchQueryDetail> Details,
    TimeSpan SearchTime,
    TimeSpan QueueTime)
{
    public bool Selected => SelectedSource is not null;
    public string? SelectedQuery { get; init; }
}

public sealed record SpotifyTrackSearchCoordinatorOptions
{
    public int MaximumResults { get; init; } = 5_000;
    public TimeSpan MaximumSearchTime { get; init; } = TimeSpan.FromSeconds(28);
    public TimeSpan MaximumQueueTime { get; init; } = TimeSpan.FromSeconds(90);
    public bool PacedQueueWaitIsUnbounded { get; init; } = true;
}

/// <summary>
/// Runs SpotifySeek's ordered query plan through the broker and applies native
/// match, retention, confidence and review decisions. It owns no network client.
/// </summary>
public sealed class SpotifyTrackSearchCoordinator
{
    private static readonly TimeSpan MaximumSupportedDuration = TimeSpan.FromDays(1);
    private readonly ISpotifySeekQueryBroker broker;
    private readonly SpotifyTrackSearchCoordinatorOptions options;
    private readonly TimeProvider timeProvider;

    public SpotifyTrackSearchCoordinator(
        ISpotifySeekQueryBroker broker,
        SpotifyTrackSearchCoordinatorOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        this.broker = broker ?? throw new ArgumentNullException(nameof(broker));
        this.options = options ?? new SpotifyTrackSearchCoordinatorOptions();
        this.timeProvider = timeProvider ?? TimeProvider.System;
        ValidateOptions(this.options);
    }

    public async Task<SpotifyTrackSearchOutcome> SearchAsync(
        SpotifyTrackSearchRequest request,
        Action<SpotifyTrackSearchProgress>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Track);
        if (string.IsNullOrWhiteSpace(request.Track.Artist) || string.IsNullOrWhiteSpace(request.Track.Title))
            throw new ArgumentException("Track artist and title are required.", nameof(request));
        if (cancellationToken.IsCancellationRequested)
            throw Cancelled();

        var context = request.Context ?? new SpotifyTrackSearchContext();
        var collected = IndexSources(context.Results ?? []);
        var reviewCollected = IndexSources(context.ReviewResults ?? []);
        if (request.ForceFresh)
            collected.Clear();

        var searchTime = TimeSpan.Zero;
        var queueTime = TimeSpan.Zero;
        var details = new List<SpotifyTrackSearchQueryDetail>();
        var plans = SpotifyTrackQueryPlanner.Build(request.Track);
        var overallLimit = request.MaximumSearchDuration ?? options.MaximumSearchTime;
        if (overallLimit <= TimeSpan.Zero || overallLimit > MaximumSupportedDuration)
            throw new ArgumentOutOfRangeException(nameof(request), "The per-track search allowance must be positive and no longer than one day.");

        var startedAt = timeProvider.GetTimestamp();
        var queryStartedAt = startedAt;
        var unpacedWallAllowance = options.PacedQueueWaitIsUnbounded
            ? (TimeSpan?)null
            : options.MaximumSearchTime + options.MaximumQueueTime;
        var wallAllowance = request.MaximumSearchDuration ?? unpacedWallAllowance;

        bool IsUnavailable(SoulseekTrackSource source)
        {
            if (context.ExcludedPeers?.Any(peer => string.Equals(peer.Trim(), source.User?.Trim(), StringComparison.OrdinalIgnoreCase)) == true)
                return true;
            if (context.BusySourceKeys?.Any(key => string.Equals(key,
                    SpotifyTrackMatcher.SourceKey(source), StringComparison.OrdinalIgnoreCase)) == true)
                return true;
            return context.BusyTransferKeys?.Contains(source.User + "_" + source.File) == true;
        }

        IReadOnlyList<TrackMatchScore> Ranked() => SpotifyTrackMatcher.RankCandidates(
            collected.Values, request.Track, request.PreferredFormat, request.Feedback, IsUnavailable);

        IReadOnlyList<TrackMatchScore> ReviewRanked() => SpotifyTrackMatcher.RankReviewCandidates(
            collected.Values.Concat(reviewCollected.Values), request.Track, request.PreferredFormat,
            request.Feedback, IsUnavailable);

        TrackMatchScore? Choose()
        {
            var automaticWithSlots = Ranked().Where(item => item.Source.SlotsAvailable);
            var approved = request.ApprovedSource is null
                ? null
                : ReviewRanked().FirstOrDefault(item => item.Source.SlotsAvailable && item.Score >= 60
                    && (request.RequireApprovedSource
                        ? SpotifyTrackMatcher.SameSourceVersion(item.Source, request.ApprovedSource)
                        : SpotifyTrackMatcher.SourceKey(item.Source) == SpotifyTrackMatcher.SourceKey(request.ApprovedSource)));
            return request.RequireApprovedSource ? approved : approved ?? automaticWithSlots.FirstOrDefault(item => item.AutoDownloadEligible);
        }

        SpotifyTrackSearchOutcome Selected(TrackMatchScore score, string? query = null)
        {
            return new SpotifyTrackSearchOutcome(score.Source, score, [], false, null, null,
                collected.Values.ToArray(), reviewCollected.Values.ToArray(), details.ToArray(), searchTime, queueTime)
            {
                SelectedQuery = query,
            };
        }

        void Report(string kind, string query, int index, bool queued, SpotifySeekSearchQueueInfo? queueInfo = null)
        {
            try
            {
                var currentQueue = queued && queueInfo is not null
                    ? timeProvider.GetElapsedTime(queryStartedAt, timeProvider.GetTimestamp())
                    : TimeSpan.Zero;
                onProgress?.Invoke(new SpotifyTrackSearchProgress(queued ? "queued" : "searching", kind, query, index + 1, plans.Count,
                    queued, queueInfo, searchTime, queueTime + currentQueue, details.ToArray()));
            }
            catch { }
        }

        var initial = Choose();
        if (initial is not null)
            return Selected(initial);

        var failures = 0;
        var completedPlans = 0;
        for (var index = 0; index < plans.Count; index++)
        {
            if (cancellationToken.IsCancellationRequested)
                throw Cancelled();
            var plan = plans[index];
            var queryLeft = options.MaximumSearchTime - searchTime;
            var queueLeft = options.PacedQueueWaitIsUnbounded
                ? (TimeSpan?)null
                : options.MaximumQueueTime - queueTime;
            var elapsedWall = timeProvider.GetElapsedTime(startedAt, timeProvider.GetTimestamp());
            var wallLeft = wallAllowance is { } maximumWall ? maximumWall - elapsedWall : (TimeSpan?)null;
            var remaining = Min(Sum(queryLeft, queueLeft), wallLeft);
            if (queryLeft <= TimeSpan.Zero || queueLeft is { } remainingQueue && remainingQueue <= TimeSpan.Zero
                || remaining is { } remainingTime && remainingTime <= TimeSpan.Zero)
                break;

            var transportTimeout = Min(TimeSpan.FromMilliseconds(plan.TimeoutMilliseconds), queryLeft, remaining)
                ?? TimeSpan.FromMilliseconds(plan.TimeoutMilliseconds);
            if (transportTimeout <= TimeSpan.Zero)
                break;

            queryStartedAt = timeProvider.GetTimestamp();
            long transportStartedAt = long.MinValue;
            Report(plan.Kind, plan.Query, index, queued: false);
            var fresh = request.ForceFresh || index == 0
                && (context.LastError is not null || request.ApprovedSource is not null
                    || request.Feedback?.Rejected?.Count > 0);

            try
            {
                using var deadlineCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var queueTimeout = Min(queueLeft, wallLeft);
                var waitTask = broker.SearchAsync(new SpotifySeekSearchRequest(
                    plan.Query,
                    transportTimeout,
                    Fresh: fresh,
                    QueueTimeout: queueTimeout,
                    OnQueued: info => Report(plan.Kind, plan.Query, index, queued: true, info),
                    OnStarted: () =>
                    {
                        Interlocked.Exchange(ref transportStartedAt, timeProvider.GetTimestamp());
                        Report(plan.Kind, plan.Query, index, queued: false);
                    }), deadlineCancellation.Token);

                SpotifySeekSearchResponse response;
                if (remaining is { } finiteWait)
                {
                    using var deadline = new CancellationTokenSource();
                    var timeoutTask = Task.Delay(finiteWait, timeProvider, deadline.Token);
                    var winner = await Task.WhenAny(waitTask, timeoutTask).ConfigureAwait(false);
                    if (winner != waitTask)
                    {
                        deadlineCancellation.Cancel();
                        throw new SpotifySeekSearchException("SEARCH_TIMEOUT", "The per-track search allowance ended while waiting for this query.");
                    }
                    deadline.Cancel();
                    response = await waitTask.ConfigureAwait(false);
                }
                else
                    response = await waitTask.ConfigureAwait(false);

                searchTime += response.SearchTime;
                queueTime += response.QueuedTime;
                completedPlans++;
                var merged = new Dictionary<string, SoulseekTrackSource>(collected, StringComparer.Ordinal);
                foreach (var source in response.Sources)
                {
                    var key = SpotifyTrackMatcher.SourceKey(source);
                    merged[key] = source;
                    reviewCollected[key] = source;
                }

                var retained = SpotifyTrackMatcher.RankCandidates(merged.Values, request.Track,
                        request.PreferredFormat, request.Feedback)
                    .OrderByDescending(item => item.Source.SlotsAvailable)
                    .ThenByDescending(item => item.Score)
                    .Take(options.MaximumResults)
                    .ToArray();
                collected.Clear();
                foreach (var item in retained)
                    collected[SpotifyTrackMatcher.SourceKey(item.Source)] = item.Source;

                var retainedReviews = SpotifyTrackMatcher.RankReviewCandidates(
                        collected.Values.Concat(reviewCollected.Values), request.Track, request.PreferredFormat,
                        request.Feedback, IsUnavailable)
                    .Take(options.MaximumResults)
                    .Select(item => item.Source)
                    .ToArray();
                reviewCollected.Clear();
                foreach (var source in retainedReviews)
                    reviewCollected[SpotifyTrackMatcher.SourceKey(source)] = source;

                details.Add(new SpotifyTrackSearchQueryDetail(plan.Kind, plan.Query, response.Sources.Count,
                    response.SearchTime, response.QueuedTime,
                    timeProvider.GetElapsedTime(queryStartedAt, timeProvider.GetTimestamp()), response.CacheHit));
                Report(plan.Kind, plan.Query, index, queued: false);
                var best = Choose();
                if (best is not null)
                    return Selected(best, plan.Query);
            }
            catch (Exception exception)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw Cancelled();
                failures++;
                completedPlans++;
                var endedAt = timeProvider.GetTimestamp();
                var startedAtForTransport = Interlocked.Read(ref transportStartedAt);
                var elapsed = timeProvider.GetElapsedTime(queryStartedAt, endedAt);
                var failedQueueTime = elapsed;
                var failedSearchTime = TimeSpan.Zero;
                if (startedAtForTransport == long.MinValue)
                    queueTime += failedQueueTime;
                else
                {
                    failedQueueTime = timeProvider.GetElapsedTime(queryStartedAt, startedAtForTransport);
                    failedSearchTime = timeProvider.GetElapsedTime(startedAtForTransport, endedAt);
                    queueTime += failedQueueTime;
                    searchTime += failedSearchTime;
                }
                var code = exception is SpotifySeekSearchException searchException ? searchException.Code : "SEARCH_ERROR";
                details.Add(new SpotifyTrackSearchQueryDetail(plan.Kind, plan.Query, 0, failedSearchTime, failedQueueTime,
                    elapsed, false, code));
                if (SpotifySeekSearchException.IsTerminalCode(code))
                    return Failed(code, exception.Message, [], false);
            }
        }

        if (request.RequireApprovedSource)
            return Failed("APPROVED_SOURCE_UNAVAILABLE", "The approved source is unavailable. The review is still open.", [], false);

        var shortlist = Ranked();
        var candidates = shortlist.Where(item => item.Source.SlotsAvailable).Take(3).ToArray();
        if (candidates.Length > 0)
            return Failed("MATCH_REVIEW", "Potential matches need confirmation.", candidates, false);
        if (shortlist.Count > 0)
            return Failed("PEERS_BUSY", "Matching versions were found, but their peers currently have no free download slots.", shortlist.Take(3).ToArray(), false);

        var reviewCandidates = ReviewRanked().Take(3).ToArray();
        if (reviewCandidates.Length > 0)
            return Failed("MATCH_REVIEW", "Potential matches need confirmation.", reviewCandidates, true);
        if (completedPlans < plans.Count || failures > 0)
            return Failed("SEARCH_INCOMPLETE", "The search could not complete all fallback queries within its waiting and response limits.", [], false);
        return context.LastError is not null
            ? Failed("NO_ALTERNATIVE_PEER", $"No different suitable peer is available. Last error: {context.LastError.Message}", [], false)
            : Failed("NOT_FOUND", "No sufficiently confident match was found after checking the query plan.", [], false);

        SpotifyTrackSearchOutcome Failed(string code, string message, IReadOnlyList<TrackMatchScore> candidates, bool reviewOnly) =>
            new(null, null, candidates, reviewOnly, code, message, collected.Values.ToArray(),
                reviewCollected.Values.ToArray(), details.ToArray(), searchTime, queueTime);
    }

    private static TimeSpan? Min(params TimeSpan?[] values)
    {
        var finite = values.Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        return finite.Length == 0 ? null : finite.Min();
    }

    private static TimeSpan? Sum(TimeSpan? left, TimeSpan? right) =>
        left is null || right is null ? null : left.Value + right.Value;

    private static SpotifySeekSearchException Cancelled() => new("CANCELLED", "The search was cancelled.");

    private static Dictionary<string, SoulseekTrackSource> IndexSources(IEnumerable<SoulseekTrackSource> sources)
    {
        var indexed = new Dictionary<string, SoulseekTrackSource>(StringComparer.Ordinal);
        foreach (var source in sources)
            indexed[SpotifyTrackMatcher.SourceKey(source)] = source;
        return indexed;
    }

    private static void ValidateOptions(SpotifyTrackSearchCoordinatorOptions value)
    {
        if (value.MaximumResults <= 0 || value.MaximumSearchTime <= TimeSpan.Zero
            || value.MaximumQueueTime < TimeSpan.Zero || value.MaximumSearchTime > MaximumSupportedDuration
            || value.MaximumQueueTime > MaximumSupportedDuration
            || value.MaximumSearchTime + value.MaximumQueueTime > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(value), "Search result and time limits must be positive and no longer than one day.");
    }
}
