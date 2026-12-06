using System.Net;
using System.Net.Http.Headers;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace SpotifySeek.Native.Core;

public sealed record SpotifyPlaylist(string Id, string Name, string OwnerId, bool IsCollaborative, int? ItemCount, bool IsLikedSongs = false);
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
public sealed class SpotifyWebApiClient(HttpClient? httpClient = null, TimeProvider? timeProvider = null)
{
    public const string LikedSongsId = "__spotifyseek_liked_songs__";
    private const string ApiRoot = "https://api.spotify.com/v1/";
    private const int PageSize = 50;
    private const int MaximumOffset = 100_000;
    private readonly HttpClient _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _rateLimitGate = new();
    private DateTimeOffset _retryAt;
    private bool _retryIsQuota;

    public Task<IReadOnlyList<SpotifyPlaylist>> GetCurrentUserPlaylistsAsync(string accessToken, CancellationToken cancellationToken = default) =>
        ReadPagesAsync("me/playlists", accessToken, ReadPlaylist, cancellationToken);

    private static SpotifyPlaylist? ReadPlaylist(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = ReadString(item, "id");
        var name = ReadString(item, "name");
        if (id.Length == 0 || name.Length == 0) return null;
        var owner = item.TryGetProperty("owner", out var ownerNode) ? ReadString(ownerNode, "id") : string.Empty;
        var itemCount = item.TryGetProperty("items", out var current) ? ReadCount(current, "total") : null;
        if (itemCount is null && item.TryGetProperty("tracks", out var previous))
            itemCount = ReadCount(previous, "total");
        var collaborative = item.TryGetProperty("collaborative", out var collaboration) && collaboration.ValueKind == JsonValueKind.True;
        return new(id, name, owner, collaborative, itemCount);
    }

    public Task<IReadOnlyList<SpotifyPlaylistTrack>> GetPlaylistItemsAsync(string accessToken, string playlistId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playlistId);
        if (playlistId.Length > 256 || playlistId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("The Spotify playlist ID is invalid.", nameof(playlistId));
        return ReadPagesAsync("playlists/" + playlistId + "/items", accessToken, entry => ReadTrackEntry(entry, "item"), cancellationToken);
    }

    public Task<IReadOnlyList<SpotifyPlaylistTrack>> GetSavedTracksAsync(string accessToken, CancellationToken cancellationToken = default) =>
        ReadPagesAsync("me/tracks", accessToken, entry => ReadTrackEntry(entry, "track"), cancellationToken);

    private async Task<IReadOnlyList<T>> ReadPagesAsync<T>(string collection, string accessToken,
        Func<JsonElement, T?> readItem, CancellationToken cancellationToken) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        var collectionUri = new Uri(new Uri(ApiRoot), collection);
        var result = new List<T>();
        int? offset = 0;
        while (offset is { } currentOffset)
        {
            var pageUri = new UriBuilder(collectionUri) { Query = $"limit={PageSize}&offset={currentOffset}" }.Uri;
            using var json = await GetJsonAsync(pageUri, accessToken, cancellationToken).ConfigureAwait(false);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Spotify returned a page without an items list.");
            var total = ReadCount(root, "total") ?? throw new InvalidDataException("Spotify returned an invalid item count.");
            foreach (var entry in items.EnumerateArray())
                if (readItem(entry) is { } mapped) result.Add(mapped);
            offset = NextOffset(root, collectionUri, currentOffset, items.GetArrayLength(), total);
        }
        return result;
    }

    private static int? NextOffset(JsonElement page, Uri collection, int offset, int received, int total)
    {
        int next;
        if (page.TryGetProperty("next", out var link))
        {
            if (link.ValueKind == JsonValueKind.Null) return null;
            if (link.ValueKind != JsonValueKind.String || !Uri.TryCreate(link.GetString(), UriKind.Absolute, out var uri)
                || uri.Scheme != collection.Scheme || uri.Authority != collection.Authority || uri.AbsolutePath != collection.AbsolutePath
                || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
                || !int.TryParse(System.Web.HttpUtility.ParseQueryString(uri.Query)["offset"], out next))
                throw new InvalidDataException("Spotify returned an invalid next-page link.");
        }
        else
        {
            // Some older Spotify responses omit the next link.
            next = offset + received;
            if (next >= total) return null;
        }
        return next > offset && next <= MaximumOffset ? next
            : throw new InvalidDataException("Spotify returned a next page outside the supported range.");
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

    private static SpotifyPlaylistTrack? ReadTrackEntry(JsonElement entry, string field)
    {
        if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty(field, out var track) || track.ValueKind != JsonValueKind.Object
            || ReadString(track, "type") != "track") return null;
        var uri = ReadString(track, "uri");
        var title = ReadString(track, "name");
        if (!uri.StartsWith("spotify:track:", StringComparison.Ordinal) || uri.Length <= "spotify:track:".Length || title.Length == 0) return null;
        var artists = track.TryGetProperty("artists", out var artistNodes) && artistNodes.ValueKind == JsonValueKind.Array
            ? artistNodes.EnumerateArray().Select(artist => ReadString(artist, "name")).Where(name => name.Length > 0).ToArray()
            : [];
        if (artists.Length == 0) return null;
        var album = track.TryGetProperty("album", out var albumNode) ? ReadString(albumNode, "name") : string.Empty;
        var duration = track.TryGetProperty("duration_ms", out var durationNode) &&
            durationNode.ValueKind == JsonValueKind.Number && durationNode.TryGetInt32(out var value) && value > 0 ? value : 0;
        return new(uri, string.Join(", ", artists), title, album, duration) { Artists = artists };
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, string accessToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_rateLimitGate)
        {
            if (_retryAt > _time.GetUtcNow()) throw RateLimitError(_retryAt, _retryIsQuota);
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAt = response.Headers.RetryAfter?.Date ?? (_time.GetUtcNow() + response.Headers.RetryAfter?.Delta);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var quotaExceeded = IsQuotaExceeded(body);
            if (retryAt is { } until)
            {
                lock (_rateLimitGate)
                {
                    if (until > _retryAt) (_retryAt, _retryIsQuota) = (until, quotaExceeded);
                }
            }
            throw RateLimitError(retryAt, quotaExceeded);
        }
        if (!response.IsSuccessStatusCode)
            throw new SpotifyApiException("Spotify API returned HTTP " + (int)response.StatusCode + ".", response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private SpotifyApiException RateLimitError(DateTimeOffset? retryAt, bool quotaExceeded)
    {
        var reason = quotaExceeded ? "The Spotify developer app's request quota is exhausted." : "Spotify is limiting requests.";
        var remaining = retryAt - _time.GetUtcNow();
        if (remaining is not { } delay || delay <= TimeSpan.Zero)
            return new($"{reason} Try again later.", HttpStatusCode.TooManyRequests);
        var seconds = Math.Ceiling(delay.TotalSeconds);
        var unit = seconds == 1 ? "second" : "seconds";
        return new($"{reason} Try again in {seconds:0} {unit}.", HttpStatusCode.TooManyRequests);
    }

    private static bool IsQuotaExceeded(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error)
                && ReadString(error, "reason") == "QUOTA_EXCEEDED";
        }
        catch (JsonException) { return false; }
    }

    private static string ReadString(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int? ReadCount(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0
            ? count
            : null;
}
