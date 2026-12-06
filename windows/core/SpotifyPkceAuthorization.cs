using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SpotifySeek.Native.Core;

public sealed record SpotifyPkceRequest(Uri AuthorizationUri, Uri RedirectUri, string State, string CodeVerifier)
{
    public override string ToString() => nameof(SpotifyPkceRequest) + " { AuthorizationHost = " + AuthorizationUri.Host +
        ", RedirectUri = " + RedirectUri + ", State = [redacted], CodeVerifier = [redacted] }";

    public static SpotifyPkceRequest Create(string clientId, Uri redirectUri, IEnumerable<string> scopes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(redirectUri);
        ArgumentNullException.ThrowIfNull(scopes);
        if (!redirectUri.IsAbsoluteUri || redirectUri.Scheme != Uri.UriSchemeHttp || !redirectUri.IsLoopback ||
            !string.IsNullOrEmpty(redirectUri.UserInfo) || !string.IsNullOrEmpty(redirectUri.Fragment))
            throw new ArgumentException("Spotify desktop sign-in requires an HTTP loopback redirect URI.", nameof(redirectUri));

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var query = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["scope"] = string.Join(' ', scopes.Where(scope => !string.IsNullOrWhiteSpace(scope)).Distinct(StringComparer.Ordinal)),
            ["state"] = state,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = challenge,
        };
        var queryString = string.Join("&", query.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        return new(new Uri("https://accounts.spotify.com/authorize?" + queryString), redirectUri, state, verifier);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed record SpotifyOAuthToken(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt, string TokenType, string Scope)
{
    public override string ToString() => nameof(SpotifyOAuthToken) +
        " { AccessToken = [redacted], RefreshToken = [redacted], ExpiresAt = " + ExpiresAt +
        ", TokenType = " + TokenType + ", Scope = " + Scope + " }";
}

/// <summary>Performs Spotify's public-client PKCE token exchange. The confidential client secret is never sent.</summary>
public sealed class SpotifyPkceTokenClient(HttpClient? httpClient = null)
{
    private readonly HttpClient _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

    public Task<SpotifyOAuthToken> ExchangeCodeAsync(SpotifyPkceRequest request, string authorizationCode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationCode);
        return RequestTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = GetClientId(request.AuthorizationUri),
            ["grant_type"] = "authorization_code",
            ["code"] = authorizationCode,
            ["redirect_uri"] = request.RedirectUri.AbsoluteUri,
            ["code_verifier"] = request.CodeVerifier,
        }, cancellationToken);
    }

    public Task<SpotifyOAuthToken> RefreshAsync(string clientId, string refreshToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);
        return RequestTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        }, cancellationToken);
    }

    private async Task<SpotifyOAuthToken> RequestTokenAsync(Dictionary<string, string> fields, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(fields);
        using var response = await _httpClient.PostAsync("https://accounts.spotify.com/api/token", content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Spotify sign-in failed with HTTP " + (int)response.StatusCode + ".", null, response.StatusCode);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        var accessToken = RequiredString(root, "access_token");
        var tokenType = RequiredString(root, "token_type");
        if (!string.Equals(tokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Spotify returned an unsupported token type.");
        var expiresIn = root.TryGetProperty("expires_in", out var expiry) && expiry.TryGetInt32(out var seconds) && seconds > 0
            ? seconds
            : throw new InvalidDataException("Spotify returned an invalid token lifetime.");
        var refreshToken = root.TryGetProperty("refresh_token", out var refresh) && refresh.ValueKind == JsonValueKind.String
            ? refresh.GetString()
            : null;
        var scope = root.TryGetProperty("scope", out var scopeElement) && scopeElement.ValueKind == JsonValueKind.String
            ? scopeElement.GetString() ?? string.Empty
            : string.Empty;
        return new(accessToken, refreshToken, DateTimeOffset.UtcNow.AddSeconds(expiresIn), tokenType, scope);
    }

    private static string GetClientId(Uri authorizationUri)
    {
        var query = authorizationUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Split('=', 2)).FirstOrDefault(parts => Uri.UnescapeDataString(parts[0]) == "client_id");
        if (query is null || query.Length != 2 || string.IsNullOrWhiteSpace(Uri.UnescapeDataString(query[1])))
            throw new ArgumentException("The Spotify authorization request has no client ID.", nameof(authorizationUri));
        return Uri.UnescapeDataString(query[1]);
    }

    private static string RequiredString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new InvalidDataException("Spotify's token response is missing " + name + ".");
}

/// <summary>Listens only on IPv4 loopback for one Spotify OAuth redirect, validating state before returning its code.</summary>
public sealed class SpotifyLoopbackCallbackListener : IDisposable
{
    private readonly TcpListener _listener;
    private bool _disposed;

    private SpotifyLoopbackCallbackListener()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        RedirectUri = new Uri("http://127.0.0.1:" + port + "/");
    }

    public Uri RedirectUri { get; }

    public static SpotifyLoopbackCallbackListener Start() => new();

    public async Task<string> WaitForCodeAsync(string expectedState, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedState);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                await using var stream = client.GetStream();
                (string Method, string Target, string Query) request;
                try { request = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false); }
                catch (InvalidDataException)
                {
                    await RespondAsync(stream, 400, "Spotify sign-in callback was invalid.").ConfigureAwait(false);
                    continue;
                }
                if (request.Method != "GET" || request.Target != RedirectUri.AbsolutePath)
                {
                    await RespondAsync(stream, 400, "Spotify sign-in callback was invalid.").ConfigureAwait(false);
                    continue;
                }
                var query = ParseQuery(request.Query);
                if (!query.TryGetValue("state", out var states) || states.Count != 1 || !FixedTimeEquals(expectedState, states[0]))
                {
                    await RespondAsync(stream, 400, "Sign-in could not be verified. Return to SpotifySeek and try again.").ConfigureAwait(false);
                    continue;
                }
                if (query.TryGetValue("error", out var errors) && errors.Count > 0 && !string.IsNullOrWhiteSpace(errors[0]))
                {
                    await RespondAsync(stream, 200, "Spotify sign-in was cancelled. You can return to SpotifySeek.").ConfigureAwait(false);
                    throw new OperationCanceledException("Spotify sign-in was cancelled.");
                }
                if (!query.TryGetValue("code", out var codes) || codes.Count != 1 || string.IsNullOrWhiteSpace(codes[0]) || codes[0].Length > 4096)
                {
                    await RespondAsync(stream, 400, "Spotify did not return a valid authorisation code. Return to SpotifySeek and try again.").ConfigureAwait(false);
                    continue;
                }
                await RespondAsync(stream, 200, "Spotify sign-in is complete. You can return to SpotifySeek.").ConfigureAwait(false);
                return codes[0];
            }
            catch (SocketException) when (_disposed) { throw new OperationCanceledException("Spotify sign-in was cancelled."); }
        }
        throw new InvalidDataException("Spotify sent too many invalid local sign-in callbacks.");
    }

    private static async Task<(string Method, string Target, string Query)> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        const int maximumHeaderBytes = 16 * 1024;
        var buffer = new byte[2048];
        using var request = new MemoryStream();
        while (request.Length < maximumHeaderBytes)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            request.Write(buffer, 0, read);
            var bytes = request.GetBuffer();
            var length = (int)request.Length;
            for (var i = 3; i < length; i++)
            {
                if (bytes[i - 3] == 13 && bytes[i - 2] == 10 && bytes[i - 1] == 13 && bytes[i] == 10)
                {
                    var firstLine = Encoding.ASCII.GetString(bytes, 0, i - 3).Split("\r\n", StringSplitOptions.None)[0];
                    var parts = firstLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
                        throw new InvalidDataException("Spotify returned an invalid sign-in request.");
                    var question = parts[1].IndexOf('?');
                    return (parts[0], question < 0 ? parts[1] : parts[1][..question], question < 0 ? string.Empty : parts[1][(question + 1)..]);
                }
            }
        }
        throw new InvalidDataException("Spotify's sign-in request exceeded the safe header size.");
    }

    private static Dictionary<string, List<string>> ParseQuery(string query)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0].Replace('+', ' '));
            var value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : string.Empty;
            if (!result.TryGetValue(key, out var values)) result[key] = values = [];
            values.Add(value);
        }
        return result;
    }

    private static bool FixedTimeEquals(string expected, string actual)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static async Task RespondAsync(NetworkStream stream, int status, string message)
    {
        var html = "<!doctype html><html><meta charset=\"utf-8\"><title>SpotifySeek</title><body><h1>" + WebUtility.HtmlEncode(message) + "</h1></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);
        var reason = status == 200 ? "OK" : "Bad Request";
        var header = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " +
            bytes.Length + "\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header).ConfigureAwait(false);
        await stream.WriteAsync(bytes).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _listener.Stop();
    }
}
