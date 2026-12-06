namespace SpotifySeek.Native.Core;

/// <summary>Maps worker rows to a selected playlist without leaking same-URI rows from another playlist.</summary>
public static class SpotifyWorkerPlaylistSnapshotMapper
{
    public static IReadOnlyDictionary<string, SpotifyWorkerTrackStatus> Map(
        IEnumerable<SpotifyWorkerJobSnapshot> jobs,
        string? selectedPlaylistId,
        IEnumerable<string> selectedTrackUris)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(selectedTrackUris);
        if (string.IsNullOrWhiteSpace(selectedPlaylistId)) return new Dictionary<string, SpotifyWorkerTrackStatus>(StringComparer.Ordinal);

        var selectedUris = selectedTrackUris.ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, SpotifyWorkerTrackStatus>(StringComparer.Ordinal);
        foreach (var job in jobs.Reverse())
        {
            if (!string.Equals(job.PlaylistId, selectedPlaylistId, StringComparison.Ordinal)) continue;
            foreach (var row in job.Tracks)
                if (!string.IsNullOrWhiteSpace(row.Uri) && selectedUris.Contains(row.Uri))
                    result[row.Uri] = row;
        }
        return result;
    }
}
