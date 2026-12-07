namespace SpotifySeek.Native.Core;

internal sealed class SpotifyNativeDownloadClient(SpotifyNativeEngine engine) : ISpotifyDownloadClient
{
    private SpotifyNativeDownloadJobs Jobs => engine.Jobs;

    public Task<SpotifyWorkerPreview> PreviewAsync(SpotifyPlaylist playlist, IReadOnlyList<SpotifyPlaylistTrack> tracks,
        string fileTypePreference, string existingAction = "copy", CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var plan = Jobs.Prepare(playlist, tracks, new(fileTypePreference, existingAction));
        return Jobs.PreviewAsync(plan, cancellationToken);
    }

    public Task<SpotifyWorkerSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Jobs.ReadSettings());
    }

    public Task<SpotifyWorkerSettings> UpdateSettingsAsync(string? parentFolder = null, int? parallelDownloads = null,
        CancellationToken cancellationToken = default) => Jobs.UpdateSettingsAsync(parentFolder, parallelDownloads, cancellationToken);

    public Task<SpotifyWorkerSkipSnapshot> GetSkippedSongsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Jobs.ReadSkippedSongs());
    }

    public Task<SpotifyWorkerSkipSnapshot> SetSkippedAsync(SpotifyPlaylistTrack track, bool skipped,
        CancellationToken cancellationToken = default) => Jobs.SetSkippedAsync(track, skipped, cancellationToken);

    public Task<SpotifyWorkerJobSnapshot> StartDownloadAsync(SpotifyPlaylist playlist, IReadOnlyList<SpotifyPlaylistTrack> tracks,
        string fileTypePreference, int parallelDownloads, string existingAction = "copy",
        CancellationToken cancellationToken = default, long? previewSettingsRevision = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var plan = Jobs.Prepare(playlist, tracks, new(fileTypePreference, existingAction));
        if (previewSettingsRevision != plan.Settings.Revision || parallelDownloads != plan.Settings.ParallelDownloads)
            throw new InvalidOperationException("The download settings changed. Refresh this playlist before starting.");
        return Task.FromResult(Jobs.Start(plan));
    }

    public Task<SpotifyWorkerJobSnapshot?> GetJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Jobs.Read(jobId));
    }

    public Task<SpotifyWorkerOverview> GetOverviewAsync(CancellationToken cancellationToken = default) =>
        engine.GetOverviewAsync(cancellationToken);

    public Task<SpotifyWorkerJobSnapshot> ApproveReviewAsync(string reviewId, string candidateId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Jobs.ApproveReview(reviewId, candidateId));
    }

    public Task<SpotifyWorkerJobSnapshot> RejectReviewAsync(string reviewId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Jobs.RejectReview(reviewId));
    }

    public Task<SpotifyWorkerJobSnapshot> FlagWrongVersionAsync(SpotifyPlaylistTrack track, SpotifyPlaylist playlist,
        string fileTypePreference, string expectedFileRevision, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Jobs.FlagWrongVersion(Jobs.Prepare(playlist, [track], new(fileTypePreference)),
            track.Uri, expectedFileRevision));
    }

    public Task CancelAsync(string jobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Jobs.Cancel(jobId) && Jobs.Read(jobId) is null)
            throw new InvalidOperationException("This batch is no longer available.");
        return Task.CompletedTask;
    }
}
