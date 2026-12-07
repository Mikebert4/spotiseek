namespace SpotifySeek.Native.Core;

// Commands shared by WinUI's supervised-worker and in-process backends.
internal interface ISpotifyDownloadClient
{
    Task<SpotifyWorkerPreview> PreviewAsync(SpotifyPlaylist playlist, IReadOnlyList<SpotifyPlaylistTrack> tracks,
        string fileTypePreference, string existingAction = "copy", CancellationToken cancellationToken = default);
    Task<SpotifyWorkerSettings> GetSettingsAsync(CancellationToken cancellationToken = default);
    Task<SpotifyWorkerSettings> UpdateSettingsAsync(string? parentFolder = null, int? parallelDownloads = null,
        CancellationToken cancellationToken = default);
    Task<SpotifyWorkerSkipSnapshot> GetSkippedSongsAsync(CancellationToken cancellationToken = default);
    Task<SpotifyWorkerSkipSnapshot> SetSkippedAsync(SpotifyPlaylistTrack track, bool skipped, CancellationToken cancellationToken = default);
    Task<SpotifyWorkerJobSnapshot> StartDownloadAsync(SpotifyPlaylist playlist, IReadOnlyList<SpotifyPlaylistTrack> tracks,
        string fileTypePreference, int parallelDownloads, string existingAction = "copy",
        CancellationToken cancellationToken = default, long? previewSettingsRevision = null);
    Task<SpotifyWorkerJobSnapshot?> GetJobAsync(string jobId, CancellationToken cancellationToken = default);
    Task<SpotifyWorkerOverview> GetOverviewAsync(CancellationToken cancellationToken = default);
    Task<SpotifyWorkerJobSnapshot> ApproveReviewAsync(string reviewId, string candidateId, CancellationToken cancellationToken = default);
    Task<SpotifyWorkerJobSnapshot> RejectReviewAsync(string reviewId, CancellationToken cancellationToken = default);
    Task<SpotifyWorkerJobSnapshot> FlagWrongVersionAsync(SpotifyPlaylistTrack track, SpotifyPlaylist playlist,
        string fileTypePreference, string expectedFileRevision, CancellationToken cancellationToken = default);
    Task CancelAsync(string jobId, CancellationToken cancellationToken = default);
}
