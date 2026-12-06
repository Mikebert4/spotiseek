namespace SpotifySeek.Native.Core;

/// <summary>Stores OAuth tokens encrypted for the current Windows user.</summary>
public sealed class SpotifyOAuthTokenStore(string filename)
{
    private const int CurrentSchemaVersion = 1;
    private readonly WindowsProtectedJsonFile _file = new(filename, "SpotifySeek native OAuth token cache v1");

    public async Task<SpotifyOAuthToken?> LoadAsync(CancellationToken cancellationToken = default, string? clientId = null)
    {
        var saved = await _file.LoadAsync<StoredToken>(cancellationToken).ConfigureAwait(false);
        if (saved is null) return null;
        if (saved.SchemaVersion != CurrentSchemaVersion || string.IsNullOrWhiteSpace(saved.AccessToken) ||
            !string.Equals(saved.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Spotify's saved sign-in is invalid. Connect to Spotify again.");
        if (clientId is not null && !string.Equals(clientId, saved.ClientId, StringComparison.Ordinal))
            return null;
        return new(saved.AccessToken, saved.RefreshToken, saved.ExpiresAt, saved.TokenType, saved.Scope ?? string.Empty);
    }

    public Task SaveAsync(SpotifyOAuthToken token, CancellationToken cancellationToken = default, string? clientId = null)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (string.IsNullOrWhiteSpace(token.AccessToken) || !string.Equals(token.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A valid Spotify bearer token is required.", nameof(token));

        return _file.SaveAsync(new StoredToken(CurrentSchemaVersion, token.AccessToken, token.RefreshToken,
            token.ExpiresAt, token.TokenType, token.Scope, clientId), cancellationToken);
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _file.Delete();
        return Task.CompletedTask;
    }

    private sealed record StoredToken(int SchemaVersion, string AccessToken, string? RefreshToken,
        DateTimeOffset ExpiresAt, string TokenType, string? Scope, string? ClientId);
}
