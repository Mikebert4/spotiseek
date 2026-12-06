using System.Net;
using System.Net.Http.Headers;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace SpotifySeek.Native.Core;

public sealed record SpotifyPlaylist(string Id, string Name, string OwnerId, bool IsCollaborative, int ItemCount, bool IsLikedSongs = false);
public sealed class SpotifyPlaylistTrack(string uri, string artist, string title, string album, int durationMs) : INotifyPropertyChanged
{
    private string _status = "Ready";
    private int? _percent;
    private string _message = string.Empty;
    private bool _isSkipped;
    private string? _fileRevision;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Uri { get; set; } = uri;
    public string Artist { get; set; } = artist;
    public string Title { get; set; } = title;
    public string Album { get; set; } = album;
    public int DurationMs { get; set; } = durationMs;
    public string[] Artists { get; set; } = artist.Split(", ", StringSplitOptions.RemoveEmptyEntries);
    public string Status { get => _status; set { if (_status != value) { _status = value; OnPropertyChanged(); } } }
    public int? Percent { get => _percent; set { if (_percent != value) { _percent = value; OnPropertyChanged(); } } }
    public string Message { get => _message; set { if (_message != value) { _message = value; OnPropertyChanged(); } } }
    public string? FileRevision
    {
        get => _fileRevision;
        set
        {
            if (_fileRevision == value) return;
            _fileRevision = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasFileRevision));
        }
    }
    public bool HasFileRevision => !string.IsNullOrWhiteSpace(FileRevision);
    public bool IsSkipped
    {
        get => _isSkipped;
        set
        {
            if (_isSkipped == value) return;
            _isSkipped = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SkipButtonText));
        }
    }
    public string SkipButtonText => IsSkipped ? "Unskip" : "Skip";
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new(propertyName));
}

public sealed class SpotifyApiException(string message, HttpStatusCode statusCode) : HttpRequestException(message, null, statusCode);

/// <summary>Reads current-user playlist metadata and items using Spotify's current /items API.</summary>
public sealed class SpotifyWebApiClient(HttpClient? httpClient = null)
{
    public const string LikedSongsId = "__spotifyseek_liked_songs__";
    private const string ApiRoot = "https://api.spotify.com/v1/";
    private const int PageSize = 50;
    private const int MaximumOffset = 100_000;
    private readonly HttpClient _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

    public async Task<IReadOnlyList<SpotifyPlaylist>> GetCurrentUserPlaylistsAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        var result = new List<SpotifyPlaylist>();
        var offset = 0;
        var total = int.MaxValue;
        while (offset < total)
        {
            using var json = await GetJsonAsync("me/playlists?limit=" + PageSize + "&offset=" + offset, accessToken, cancellationToken).ConfigureAwait(false);
            var root = json.RootElement;
            total = ReadNonNegativeInt(root, "total");
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Spotify returned a playlist page without an items list.");
            var pageCount = items.GetArrayLength();
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = ReadString(item, "id");
                var name = ReadString(item, "name");
                var owner = item.TryGetProperty("owner", out var ownerNode) ? ReadString(ownerNode, "id") : string.Empty;
                if (id.Length == 0 || name.Length == 0 || owner.Length == 0) continue;
                var itemCount = item.TryGetProperty("items", out var newItems)
                    ? ReadNonNegativeInt(newItems, "total")
                    : item.TryGetProperty("tracks", out var oldItems) ? ReadNonNegativeInt(oldItems, "total") : 0;
                var collaborative = item.TryGetProperty("collaborative", out var collaboration) && collaboration.ValueKind == JsonValueKind.True;
                result.Add(new(id, name, owner, collaborative, itemCount));
            }
            if (pageCount == 0 || offset >= MaximumOffset)
                break;
            offset += pageCount;
        }
        return result;
    }

    public async Task<IReadOnlyList<SpotifyPlaylistTrack>> GetPlaylistItemsAsync(string accessToken, string playlistId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(playlistId);
        if (playlistId.Length > 256 || playlistId.Contains('/') || playlistId.Contains('?') || playlistId.Contains('#'))
            throw new ArgumentException("The Spotify playlist ID is invalid.", nameof(playlistId));

        var result = new List<SpotifyPlaylistTrack>();
        var offset = 0;
        var total = int.MaxValue;
        var encodedId = Uri.EscapeDataString(playlistId);
        while (offset < total)
        {
            using var json = await GetJsonAsync("playlists/" + encodedId + "/items?limit=" + PageSize + "&offset=" + offset, accessToken, cancellationToken).ConfigureAwait(false);
            var root = json.RootElement;
            total = ReadNonNegativeInt(root, "total");
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Spotify returned a playlist page without an items list.");
            var pageCount = items.GetArrayLength();
            foreach (var entry in items.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("item", out var track) &&
                    track.ValueKind == JsonValueKind.Object && TryReadTrack(track, out var mapped))
                    result.Add(mapped);
            }
            if (pageCount == 0 || offset >= MaximumOffset)
                break;
            offset += pageCount;
        }
        return result;
    }

    public async Task<IReadOnlyList<SpotifyPlaylistTrack>> GetSavedTracksAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        var result = new List<SpotifyPlaylistTrack>();
        var offset = 0;
        var total = int.MaxValue;
        while (offset < total)
        {
            using var json = await GetJsonAsync("me/tracks?limit=" + PageSize + "&offset=" + offset, accessToken, cancellationToken).ConfigureAwait(false);
            var root = json.RootElement;
            total = ReadNonNegativeInt(root, "total");
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Spotify returned a saved-tracks page without an items list.");
            var pageCount = items.GetArrayLength();
            foreach (var entry in items.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("track", out var track) || track.ValueKind != JsonValueKind.Object)
                    continue;
                if (!TryReadTrack(track, out var mapped)) continue;
                result.Add(mapped);
            }
            if (pageCount == 0 || offset >= MaximumOffset)
                break;
            offset += pageCount;
        }
        return result;
    }

    public Task<IReadOnlyList<SpotifyPlaylistTrack>> GetTracksForSelectionAsync(
        string accessToken,
        SpotifyPlaylist selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return selection.IsLikedSongs
            ? GetSavedTracksAsync(accessToken, cancellationToken)
            : GetPlaylistItemsAsync(accessToken, selection.Id, cancellationToken);
    }

    private static bool TryReadTrack(JsonElement track, out SpotifyPlaylistTrack mapped)
    {
        mapped = null!;
        if (!string.Equals(ReadString(track, "type"), "track", StringComparison.Ordinal)) return false;
        var uri = ReadString(track, "uri");
        var title = ReadString(track, "name");
        if (uri.Length == 0 || title.Length == 0) return false;
        var artists = track.TryGetProperty("artists", out var artistNodes) && artistNodes.ValueKind == JsonValueKind.Array
            ? artistNodes.EnumerateArray().Select(artist => ReadString(artist, "name")).Where(name => name.Length > 0).ToArray()
            : [];
        if (artists.Length == 0) return false;
        var album = track.TryGetProperty("album", out var albumNode) ? ReadString(albumNode, "name") : string.Empty;
        var duration = track.TryGetProperty("duration_ms", out var durationNode) &&
            durationNode.ValueKind == JsonValueKind.Number && durationNode.TryGetInt32(out var value) && value > 0 ? value : 0;
        mapped = new(uri, string.Join(", ", artists), title, album, duration);
        mapped.Artists = artists;
        return true;
    }

    private async Task<JsonDocument> GetJsonAsync(string relativePath, string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(ApiRoot), relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new SpotifyApiException("Spotify API returned HTTP " + (int)response.StatusCode + ".", response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string ReadString(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int ReadNonNegativeInt(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0
            ? count
            : throw new InvalidDataException("Spotify returned an invalid playlist item count.");
}
