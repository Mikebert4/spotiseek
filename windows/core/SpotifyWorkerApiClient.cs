using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpotifySeek.Native.Core;

public sealed record SpotifyWorkerTrackStatus(string Id, string State, int? Percent, string Message);
public sealed record SpotifyWorkerPreview(IReadOnlyList<SpotifyWorkerTrackStatus> Rows, string Directory);
public sealed record SpotifyWorkerSettings(string ParentFolder, int ParallelDownloads);
public sealed record SpotifyWorkerJobSnapshot(
    string Id,
    string PlaylistId,
    string PlaylistName,
    string State,
    int Total,
    int Processed,
    IReadOnlyList<SpotifyWorkerTrackStatus> Tracks);

/// <summary>Calls the loopback Node worker that is supervised by the native application.</summary>
public sealed class SpotifyWorkerApiClient(HttpClient? httpClient = null)
{
    public static readonly Uri WorkerRoot = new("http://127.0.0.1:8888/");
    private readonly HttpClient _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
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
            playlistId = playlist.IsLikedSongs ? "__liked_songs__" : playlist.Id,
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
        return new(ReadString(root, "parentFolder"), ReadInt(root, "parallelDownloads"));
    }

    public async Task<SpotifyWorkerJobSnapshot> StartDownloadAsync(
        SpotifyPlaylist playlist,
        IReadOnlyList<SpotifyPlaylistTrack> tracks,
        string fileTypePreference,
        int parallelDownloads,
        string existingAction = "copy",
        CancellationToken cancellationToken = default)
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
            playlistId = playlist.IsLikedSongs ? "__liked_songs__" : playlist.Id,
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
        using var response = await _httpClient.GetAsync(new Uri(WorkerRoot, "status"), cancellationToken).ConfigureAwait(false);
        using var json = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The download worker returned status without a job list.");
        foreach (var job in jobs.EnumerateArray())
        {
            if (ReadString(job, "id") == jobId) return ReadJob(job);
        }
        return null;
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
            tracks);
    }

    private static SpotifyWorkerTrackStatus ReadTrackStatus(JsonElement row) => new(
        ReadString(row, "id"),
        ReadString(row, "state"),
        row.TryGetProperty("percent", out var percent) && percent.ValueKind == JsonValueKind.Number && percent.TryGetInt32(out var value) ? value : null,
        ReadString(row, "message"));

    private static string ReadString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static int ReadInt(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed) ? parsed : 0;
}
