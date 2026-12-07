using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpotifySeek.Native.Core;

public sealed record SpotifyWorkerTrackSearchStatus(string Stage, int QueryIndex, int QueryCount, SpotifySeekSearchQueueInfo? Wait);
public sealed record SpotifyWorkerTrackTransferStatus(long ReceivedBytes, double? ExpectedBytes, bool Extended, bool Finishing);
public sealed record SpotifyWorkerTrackStatus(string Id, string State, int? Percent, string Message,
    string? ReviewId = null, string? FileRevision = null, string? Uri = null,
    SpotifyWorkerTrackSearchStatus? Search = null, SpotifyWorkerTrackTransferStatus? Transfer = null);
public sealed record SpotifyWorkerPreview(IReadOnlyList<SpotifyWorkerTrackStatus> Rows, string Directory,
    long? SettingsRevision = null, long? SkipRevision = null);
public sealed record SpotifyWorkerSettings(string ParentFolder, int ParallelDownloads, long Revision = 0);
public sealed record SpotifyWorkerSkipSnapshot(long Revision, IReadOnlyList<SpotifyWorkerSkippedTrack> Tracks);
public sealed class SpotifyWorkerSkippedTrack(string uri, string artist, string title, string? skippedAt)
{
    public string Uri { get; set; } = uri;
    public string Artist { get; set; } = artist;
    public string Title { get; set; } = title;
    public string? SkippedAt { get; set; } = skippedAt;
}
public sealed record SpotifyWorkerReviewCandidate(string Id, string ReviewId, string File, double? Duration, int? Score, string Reason);
public sealed class SpotifyWorkerMatchReview(
    string id,
    string uri,
    string artist,
    string title,
    string playlistId,
    string playlistName,
    string preference,
    string directory,
    string createdAt,
    IReadOnlyList<SpotifyWorkerReviewCandidate> candidates)
{
    public string Id { get; set; } = id;
    public string Uri { get; set; } = uri;
    public string Artist { get; set; } = artist;
    public string Title { get; set; } = title;
    public string PlaylistId { get; set; } = playlistId;
    public string PlaylistName { get; set; } = playlistName;
    public string Preference { get; set; } = preference;
    public string Directory { get; set; } = directory;
    public string CreatedAt { get; set; } = createdAt;
    public IReadOnlyList<SpotifyWorkerReviewCandidate> Candidates { get; set; } = candidates;
    public string TrackLabel => Artist + " — " + Title;
    public string CandidateSummary => Candidates.Count == 0
        ? "No saved suggestions are available."
        : string.Join(Environment.NewLine, Candidates.Select(candidate =>
            (candidate.Score is int score ? score + "% · " : string.Empty) + candidate.File +
            (string.IsNullOrWhiteSpace(candidate.Reason) ? string.Empty : " · " + candidate.Reason)));
}
public sealed class SpotifyWorkerActivity(long id, string timestamp, string level, string message, string? jobId)
{
    public long Id { get; } = id;
    public string Timestamp { get; } = timestamp;
    public string Level { get; } = level;
    public string Message { get; } = message;
    public string? JobId { get; } = jobId;
    public string Header => Timestamp + " · " + Level;
}

public sealed record SpotifyWorkerUploads(int ActiveConnections, int AllowedConnections, int SharedFolders, bool Supported);

public sealed record SpotifyWorkerOverview(
    IReadOnlyList<SpotifyWorkerJobSnapshot> Jobs,
    IReadOnlyList<SpotifyWorkerMatchReview> Reviews,
    IReadOnlyList<SpotifyWorkerActivity> Activity,
    string StartedAt = "",
    string? ActivityGeneration = null,
    SpotifySeekSearchBrokerStatus? Search = null,
    SpotifyWorkerUploads? Uploads = null,
    bool SearchStatusUnavailable = false);

/// <summary>Keeps delayed skip responses from replacing a newer confirmed view.</summary>
public sealed class SpotifySkippedSongsSnapshotGate
{
    public SpotifyWorkerSkipSnapshot Current { get; private set; } = new(0, []);
    private bool _hasSnapshot;

    public bool TryApply(SpotifyWorkerSkipSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_hasSnapshot && snapshot.Revision < Current.Revision) return false;
        Current = snapshot;
        _hasSnapshot = true;
        return true;
    }
}
public sealed record SpotifyWorkerJobSnapshot(
    string Id,
    string PlaylistId,
    string PlaylistName,
    string State,
    int Total,
    int Processed,
    IReadOnlyList<SpotifyWorkerTrackStatus> Tracks, string? Directory = null);

/// <summary>Calls the worker over the transport supplied by the native application.</summary>
public sealed class SpotifyWorkerApiClient(HttpClient httpClient) : ISpotifyDownloadClient
{
    public static readonly Uri WorkerRoot = new("http://127.0.0.1:8888/");
    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<SpotifyWorkerPreview> PreviewAsync(
        SpotifyPlaylist playlist,
        IReadOnlyList<SpotifyPlaylistTrack> tracks,
        string fileTypePreference,
        string existingAction = "copy",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(playlist);
        ArgumentNullException.ThrowIfNull(tracks);
        ValidateAudioFormat(fileTypePreference);
        if (existingAction is not ("copy" or "skip" or "download"))
            throw new ArgumentException("Choose a valid action for files already known to SpotifySeek.", nameof(existingAction));

        var payload = new
        {
            tracks = tracks.Select(ToWorkerTrack),
            playlistId = SpotifyNativeDownloadPaths.PlaylistId(playlist),
            playlistName = playlist.Name,
            fileTypePreference,
            existingAction
        };
        using var response = await _httpClient.PostAsJsonAsync(new Uri(WorkerRoot, "playlist/preview"), payload, JsonOptions, cancellationToken).ConfigureAwait(false);
        using var json = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        var rows = root.GetProperty("rows").EnumerateArray().Select(ReadTrackStatus).ToArray();
        var directory = root.TryGetProperty("directory", out var directoryNode) ? directoryNode.GetString() ?? string.Empty : string.Empty;
        return new(rows, directory);
    }

    public async Task<SpotifyWorkerSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(new Uri(WorkerRoot, "settings"), cancellationToken).ConfigureAwait(false);
        using var json = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        return new(ReadString(root, "parentFolder"), ReadInt(root, "parallelDownloads"), ReadLong(root, "revision"));
    }

    public Task<SpotifyWorkerSettings> UpdateSettingsAsync(SpotifyWorkerSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.ParentFolder);
        return UpdateSettingsAsync(settings.ParentFolder, settings.ParallelDownloads, cancellationToken);
    }

    public async Task<SpotifyWorkerSettings> UpdateSettingsAsync(string? parentFolder = null, int? parallelDownloads = null,
        CancellationToken cancellationToken = default)
    {
        if (parentFolder is not null && (string.IsNullOrWhiteSpace(parentFolder) || !Path.IsPathFullyQualified(parentFolder)))
            throw new ArgumentException("Choose a download folder using its full path.", nameof(parentFolder));
        if (parallelDownloads is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(parallelDownloads));
        using var response = await _httpClient.PutAsJsonAsync(new Uri(WorkerRoot, "settings"),
            new { parentFolder, parallelDownloads }, JsonOptions, cancellationToken).ConfigureAwait(false);
        using var json = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        return new(ReadString(root, "parentFolder"), ReadInt(root, "parallelDownloads"), ReadLong(root, "revision"));
    }

    public async Task<SpotifyWorkerSkipSnapshot> GetSkippedSongsAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(new Uri(WorkerRoot, "skips"), cancellationToken).ConfigureAwait(false);
        using var json = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("tracks", out var tracks) || tracks.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The download worker returned a skipped-song list in an invalid format.");
        return ReadSkipSnapshot(json.RootElement, tracks);
    }

    public async Task<SpotifyWorkerSkipSnapshot> SetSkippedAsync(SpotifyPlaylistTrack track, bool skipped, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        using var response = await _httpClient.PutAsJsonAsync(new Uri(WorkerRoot, "skips"), new
        {
            uri = track.Uri,
            artist = track.Artist,
            title = track.Title,
            skipped
        }, JsonOptions, cancellationToken).ConfigureAwait(false);
        using var json = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("tracks", out var tracks) || tracks.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The download worker did not return the updated skipped-song list.");
        return ReadSkipSnapshot(json.RootElement, tracks);
    }

    public async Task<SpotifyWorkerJobSnapshot> StartDownloadAsync(
        SpotifyPlaylist playlist,
        IReadOnlyList<SpotifyPlaylistTrack> tracks,
        string fileTypePreference,
        int parallelDownloads,
        string existingAction = "copy",
        CancellationToken cancellationToken = default, long? previewSettingsRevision = null)
    {
        ArgumentNullException.ThrowIfNull(playlist);
        ArgumentNullException.ThrowIfNull(tracks);
        ValidateAudioFormat(fileTypePreference);
        if (parallelDownloads is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(parallelDownloads));
        if (existingAction is not ("copy" or "skip" or "download"))
            throw new ArgumentException("Choose a valid action for files already known to SpotifySeek.", nameof(existingAction));

        var payload = new
        {
            tracks = tracks.Select(ToWorkerTrack),
            playlistId = SpotifyNativeDownloadPaths.PlaylistId(playlist),
            playlistName = playlist.Name,
            fileTypePreference,
            parallelDownloads,
            existingAction
        };
        using var response = await _httpClient.PostAsJsonAsync(new Uri(WorkerRoot, "download"), payload, JsonOptions, cancellationToken).ConfigureAwait(false);
        using var json = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("job", out var job))
            throw new InvalidDataException("The download worker accepted the request without returning a job.");
        return ReadJob(job);
    }

    public async Task<SpotifyWorkerJobSnapshot?> GetJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        using var json = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The download worker returned status without a job list.");
        foreach (var job in jobs.EnumerateArray())
        {
            if (ReadString(job, "id") == jobId) return ReadJob(job);
        }
        return null;
    }

    public async Task<SpotifyWorkerOverview> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        using var json = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        var jobs = root.TryGetProperty("jobs", out var jobsNode) && jobsNode.ValueKind == JsonValueKind.Array
            ? jobsNode.EnumerateArray().Select(ReadJob).ToArray()
            : [];
        var reviews = root.TryGetProperty("matchReviews", out var reviewNodes) && reviewNodes.ValueKind == JsonValueKind.Array
            ? reviewNodes.EnumerateArray().Select(ReadReview).ToArray()
            : [];
        var activity = root.TryGetProperty("logs", out var logNodes) && logNodes.ValueKind == JsonValueKind.Array
            ? logNodes.EnumerateArray().Select(ReadActivity).ToArray()
            : [];
        var uploads = ReadUploads(root);
        return new(jobs, reviews, activity, ReadString(root, "startedAt"), Uploads: uploads);
    }

    private static SpotifyWorkerUploads? ReadUploads(JsonElement root)
    {
        if (!root.TryGetProperty("uploads", out var uploads) || uploads.ValueKind != JsonValueKind.Object ||
            !TryCount("activeConnections", out var active) || !TryCount("allowedConnections", out var allowed) ||
            !TryCount("sharedFolders", out var folders) || !uploads.TryGetProperty("supported", out var supported) ||
            supported.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        return new(active, allowed, folders, supported.GetBoolean());

        bool TryCount(string name, out int count)
        {
            count = 0;
            return uploads.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out count) && count >= 0;
        }
    }

    private async Task<JsonDocument> ReadStatusAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await _httpClient.GetAsync(new Uri(WorkerRoot, "status"), timeout.Token).ConfigureAwait(false);
        return await ReadResponseAsync(response, timeout.Token).ConfigureAwait(false);
    }

    public async Task<SpotifyWorkerJobSnapshot> ApproveReviewAsync(string reviewId, string candidateId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewId);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateId);
        using var response = await _httpClient.PostAsJsonAsync(new Uri(WorkerRoot,
            "matches/" + Uri.EscapeDataString(reviewId) + "/approve"), new { candidateId }, JsonOptions, cancellationToken).ConfigureAwait(false);
        using var json = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("job", out var job))
            throw new InvalidDataException("The worker accepted the match without returning its download job.");
        return ReadJob(job);
    }

    public async Task<SpotifyWorkerJobSnapshot> RejectReviewAsync(string reviewId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewId);
        using var response = await _httpClient.PostAsJsonAsync(new Uri(WorkerRoot,
            "matches/" + Uri.EscapeDataString(reviewId) + "/reject"), new { }, JsonOptions, cancellationToken).ConfigureAwait(false);
        using var json = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("job", out var job))
            throw new InvalidDataException("The worker accepted the re-search without returning its download job.");
        return ReadJob(job);
    }

    public async Task<SpotifyWorkerJobSnapshot> FlagWrongVersionAsync(
        SpotifyPlaylistTrack track,
        SpotifyPlaylist playlist,
        string fileTypePreference,
        string expectedFileRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(playlist);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedFileRevision);
        ValidateAudioFormat(fileTypePreference);
        using var response = await _httpClient.PostAsJsonAsync(new Uri(WorkerRoot, "tracks/wrong-version"), new
        {
            track = ToWorkerTrack(track),
            playlistId = SpotifyNativeDownloadPaths.PlaylistId(playlist),
            playlistName = playlist.Name,
            fileTypePreference,
            expectedFileRevision
        }, JsonOptions, cancellationToken).ConfigureAwait(false);
        using var json = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("job", out var job))
            throw new InvalidDataException("The worker accepted the wrong-version report without returning its retry job.");
        return ReadJob(job);
    }

    public async Task CancelAsync(string jobId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        using var response = await _httpClient.PostAsync(new Uri(WorkerRoot, "jobs/" + Uri.EscapeDataString(jobId) + "/cancel"), null, cancellationToken).ConfigureAwait(false);
        using var _ = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private static object ToWorkerTrack(SpotifyPlaylistTrack track) => new
    {
        uri = track.Uri,
        artist = track.Artist,
        title = track.Title,
        album = track.Album,
        durationMs = track.DurationMs,
        artists = track.Artists
    };

    private static void ValidateAudioFormat(string format)
    {
        if (format is not (".mp3" or ".flac" or ".m4a" or ".aiff"))
            throw new ArgumentException("Choose MP3, FLAC, M4A or AIFF.", nameof(format));
    }

    private static async Task<JsonDocument> ReadResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            string detail = "The local download worker returned HTTP " + (int)response.StatusCode + ".";
            try
            {
                using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (body.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                    detail = error.GetString() ?? detail;
            }
            catch (JsonException) { }
            throw new HttpRequestException(detail, null, response.StatusCode);
        }
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static SpotifyWorkerJobSnapshot ReadJob(JsonElement job)
    {
        var tracks = job.TryGetProperty("tracks", out var trackNodes) && trackNodes.ValueKind == JsonValueKind.Array
            ? trackNodes.EnumerateArray().Select(ReadTrackStatus).ToArray()
            : [];
        return new(
            ReadString(job, "id"),
            ReadString(job, "playlistId"),
            ReadString(job, "playlistName"),
            ReadString(job, "state"),
            ReadInt(job, "total"),
            ReadInt(job, "processed"),
            tracks, ReadString(job, "directory"));
    }

    private static SpotifyWorkerSkipSnapshot ReadSkipSnapshot(JsonElement root, JsonElement tracks) => new(
        ReadLong(root, "revision"),
        tracks.EnumerateArray().Select(item => new SpotifyWorkerSkippedTrack(
            ReadString(item, "uri"), ReadString(item, "artist"), ReadString(item, "title"), ReadString(item, "skippedAt"))).ToArray());

    private static SpotifyWorkerTrackStatus ReadTrackStatus(JsonElement row) => new(
        ReadString(row, "id"),
        ReadString(row, "state"),
        row.TryGetProperty("percent", out var percent) && percent.ValueKind == JsonValueKind.Number && percent.TryGetInt32(out var value) ? value : null,
        ReadString(row, "message"),
        ReadString(row, "reviewId"),
        ReadString(row, "fileRevision"),
        ReadString(row, "uri"));

    private static SpotifyWorkerMatchReview ReadReview(JsonElement review)
    {
        var id = ReadString(review, "id");
        var candidates = review.TryGetProperty("candidates", out var candidateNodes) && candidateNodes.ValueKind == JsonValueKind.Array
            ? candidateNodes.EnumerateArray().Select(candidate => new SpotifyWorkerReviewCandidate(
                ReadString(candidate, "id"), id, ReadString(candidate, "file"), ReadDouble(candidate, "duration"),
                ReadIntNullable(candidate, "score"), ReadString(candidate, "reason"))).ToArray()
            : [];
        return new(id, ReadString(review, "uri"), ReadString(review, "artist"), ReadString(review, "title"),
            ReadString(review, "playlistId"), ReadString(review, "playlistName"), ReadString(review, "preference"),
            ReadString(review, "directory"), ReadString(review, "createdAt"), candidates);
    }

    private static SpotifyWorkerActivity ReadActivity(JsonElement log) => new(
        ReadLong(log, "id"), ReadString(log, "timestamp"), ReadString(log, "level"), ReadString(log, "message"),
        ReadString(log, "jobId"));

    private static string ReadString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static int ReadInt(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed) ? parsed : 0;

    private static long ReadLong(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsed) ? parsed : 0;

    private static int? ReadIntNullable(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed) ? parsed : null;

    private static double? ReadDouble(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var parsed) ? parsed : null;
}
