using System.Globalization;

namespace SpotifySeek.Native.Core;

internal sealed record SpotifyNativePlaylistPlan(SpotifyPlaylist Playlist, string Directory, SpotifyWorkerSettings Settings,
    IReadOnlyList<SpotifyNativeJobTrack> Tracks);

internal sealed partial class SpotifyNativeDownloadJobs
{
    private SpotifyNativeDownloadSettings Settings => settings
        ?? throw new InvalidOperationException("The native download library has not loaded its settings.");

    public static async Task<SpotifyNativeDownloadJobs> OpenLibraryAsync(SpotifyNativeDownloadBatch batch,
        string windowsMusicFolder, string legacyMusicFolder, CancellationToken cancellationToken = default)
    {
        var loaded = await batch.History.OpenSettingsAsync(windowsMusicFolder, legacyMusicFolder, cancellationToken)
            .ConfigureAwait(false);
        return new(batch, settings: loaded);
    }

    public SpotifyWorkerSettings ReadSettings() => Settings.Read();

    public Task<SpotifyWorkerSettings> UpdateSettingsAsync(string? parentFolder = null, int? parallelDownloads = null,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            var store = Settings;
            return TrackOperation(store.UpdateAsync(parentFolder, parallelDownloads, cancellationToken));
        }
    }

    public SpotifyNativePlaylistPlan Prepare(SpotifyPlaylist playlist, IReadOnlyList<SpotifyPlaylistTrack> tracks,
        SpotifyNativePreferences preferences)
    {
        SpotifyNativePreferencesStore.Validate(preferences);
        var current = Settings.Read();
        var directory = SpotifyNativeDownloadPaths.PlaylistDirectory(current.ParentFolder, playlist);
        var plannedTracks = tracks.Select(track =>
        {
            if (string.IsNullOrWhiteSpace(track.Uri) || string.IsNullOrWhiteSpace(track.Artist) ||
                string.IsNullOrWhiteSpace(track.Title))
                throw new ArgumentException("Every song needs its Spotify reference, artist and title.", nameof(tracks));
            var metadata = new SpotifyTrackMetadata(track.Artist, track.Title, track.DurationMs, track.Album,
                track.Artists.ToArray());
            return new SpotifyNativeJobTrack(track.Uri, new(new(metadata, preferences.FileTypePreference),
                Identity: new(track.Uri, directory, preferences.ExistingAction)));
        }).ToArray();
        return new(playlist with { Id = SpotifyNativeDownloadPaths.PlaylistId(playlist) }, directory, current,
            Array.AsReadOnly(plannedTracks));
    }

    public SpotifyWorkerJobSnapshot Start(SpotifyNativePlaylistPlan plan) =>
        Start(plan.Playlist, plan.Tracks, plan.Settings.ParallelDownloads, plan.Directory);

    public SpotifyWorkerJobSnapshot FlagWrongVersion(SpotifyNativePlaylistPlan plan, string uri, string expectedFileRevision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedFileRevision);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            var song = plan.Tracks.FirstOrDefault(track => track.Uri == uri)
                ?? throw new ArgumentException("Choose a song from the current playlist.", nameof(uri));
            if (batch.History.SkippedSongs.Contains(uri))
                throw new InvalidOperationException("Unskip this song before trying another version.");
            var correction = song with
            {
                Item = song.Item with
                {
                    Identity = song.Item.Identity! with { ExistingAction = "download" },
                    Search = song.Item.Search with { ForceFresh = true },
                    ExpectedFileRevision = expectedFileRevision
                }
            };
            return StartLocked(plan.Playlist, [correction], 1, directory: plan.Directory);
        }
    }

    public Task<SpotifyWorkerPreview> PreviewAsync(SpotifyNativePlaylistPlan plan, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            return TrackOperation(PreviewOnWorkerAsync(plan, cancellationToken));
        }
    }

    private async Task<SpotifyWorkerPreview> PreviewOnWorkerAsync(SpotifyNativePlaylistPlan plan, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _previewStop.Token);
        return await Task.Run(() => InspectPlaylistAsync(plan, stop.Token), stop.Token).ConfigureAwait(false);
    }

    private async Task<SpotifyWorkerPreview> InspectPlaylistAsync(SpotifyNativePlaylistPlan plan, CancellationToken cancellationToken)
    {
        var history = batch.History;
        var skipSnapshot = history.SkippedSongs.Read();
        var skipped = skipSnapshot.Tracks.Select(track => track.Uri).ToHashSet(StringComparer.Ordinal);
        var reviews = history.MatchReviews.ReadSnapshots()
            .Where(review => string.Equals(review.Directory, plan.Directory, StringComparison.OrdinalIgnoreCase))
            .ToLookup(review => review.Uri, StringComparer.Ordinal);
        var rows = new SpotifyWorkerTrackStatus[plan.Tracks.Count];
        for (var index = 0; index < rows.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var planned = plan.Tracks[index];
            var row = new SpotifyWorkerTrackStatus(index.ToString(CultureInfo.InvariantCulture), "ready", null,
                string.Empty, Uri: planned.Uri);
            var identity = planned.Item.Identity!;
            var request = planned.Item.Search;
            if (skipped.Contains(planned.Uri))
            {
                rows[index] = row with { State = "skipped", Message = "Saved choice: this song will be skipped." };
                continue;
            }
            var known = await history.InspectAsync(identity, request with
            {
                Feedback = history.MatchReviews.ReadFeedback(planned.Uri)
            }, cancellationToken).ConfigureAwait(false);
            rows[index] = known switch
            {
                { Rejected: true } => row with { State = "wrong_version", FileRevision = known.Revision,
                    Message = "Previously marked as the wrong version. Preserve it and try another source." },
                { InDestination: true } => row with { State = "exists", Percent = 100, FileRevision = known.Revision,
                    Message = "Already in this playlist's folder." },
                not null => row with
                {
                    State = identity.ExistingAction switch
                    {
                        "skip" => "will_skip_local",
                        "copy" => "local_available",
                        _ => "ready"
                    },
                    Message = "Known local file: " + Path.GetFileName(known.Path)
                },
                _ when reviews[planned.Uri].FirstOrDefault(review => review.Preference == request.PreferredFormat) is { } pending
                    => row with { State = "needs_review", ReviewId = pending.Id, Message = "A possible match is waiting for your review." },
                _ => row
            };
        }
        return new SpotifyWorkerPreview(rows, plan.Directory, plan.Settings.Revision, skipSnapshot.Revision);
    }
}
