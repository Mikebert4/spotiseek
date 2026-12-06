namespace SpotifySeek.Native.Core;

public sealed record SpotifyNativeBatchSnapshot(string Id, int Next, int Total, int Active, int Maximum);

public sealed record SpotifyNativeBatchPlan(string Id, int From, int Count, int Limit);

/// <summary>Chooses the next contiguous window of songs for one pass of a batch.</summary>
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
}
