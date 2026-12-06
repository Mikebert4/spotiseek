namespace SpotifySeek.Native.Core;

public sealed record SpotifyNativeBatchSnapshot(string Id, int Next, int Total, int Active, int Maximum);

public sealed record SpotifyNativeBatchPlan(string Id, int From, int Count, int Limit);

public sealed record SpotifyNativeRetryFailure(int Index, string Code);

public sealed record SpotifyNativeRetryPage(string Id, int From, SpotifyNativeRetryFailure[] Failures);

public sealed record SpotifyNativeRetryPlan(string Id, int From, int[] Indices);

/// <summary>Chooses admission windows and the failures that qualify for one further pass.</summary>
public static class SpotifyNativeBatchPlanner
{
    public static SpotifyNativeBatchPlan? Plan(SpotifyNativeBatchSnapshot batch, int queuedSearches)
    {
        var limit = queuedSearches switch
        {
            >= 12 => Math.Min(batch.Maximum, 8),
            >= 6 => Math.Min(batch.Maximum, 10),
            _ => batch.Maximum
        };
        var count = Math.Min(batch.Total - batch.Next, limit - batch.Active);
        return count > 0 ? new(batch.Id, batch.Next, count, limit) : null;
    }

    public static SpotifyNativeRetryPlan PlanRetries(SpotifyNativeRetryPage page) => new(page.Id, page.From,
        page.Failures.Where(failure => failure.Code is
            "PEERS_BUSY" or "PEER_UNAVAILABLE" or "NO_ALTERNATIVE_PEER" or "PEER_ERROR" or "NO_PROGRESS" or "STALLED" or
            "REQUEST_TIMEOUT" or "MAX_DURATION" or "FINAL_WINDOW" or "SEARCH_INCOMPLETE" or "SEARCH_QUEUE_TIMEOUT")
            .Select(failure => failure.Index).ToArray());
}
