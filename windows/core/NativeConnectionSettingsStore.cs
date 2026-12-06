namespace SpotifySeek.Native.Core;

public sealed class NativeConnectionSettings
{
    public NativeConnectionSettings(string spotifyClientId, string soulseekUser, string soulseekPassword)
    {
        SpotifyClientId = ReadRequired(spotifyClientId?.Trim(), "Enter a Spotify Client ID.");
        SoulseekUser = ReadRequired(soulseekUser?.Trim(), "Enter a Soulseek username.");
        SoulseekPassword = ReadRequired(soulseekPassword, "Enter a Soulseek password.");
    }

    public string SpotifyClientId { get; }
    public string SoulseekUser { get; }
    public string SoulseekPassword { get; }

    public IReadOnlyDictionary<string, string> GetWorkerCredentials() => new Dictionary<string, string>
    {
        ["SLSK_USER"] = SoulseekUser,
        ["SLSK_PW"] = SoulseekPassword
    };

    private static string ReadRequired(string? value, string message)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || value.Any(char.IsControl))
            throw new ArgumentException(message);
        return value;
    }
}

/// <summary>Reads native settings first, with a read-only fallback for existing installations.</summary>
public sealed class NativeConnectionSettingsStore(SpotifySeekDataPaths paths, ICredentialReader legacyReader)
{
    private const int CurrentVersion = 1;
    private readonly WindowsProtectedJsonFile _file = new(paths.NativeConnectionSettings, "SpotifySeek native connection settings v1");

    public async Task<NativeConnectionSettings?> LoadAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _file.LoadAsync<StoredSettings>(cancellationToken).ConfigureAwait(false);
        if (stored is not null)
        {
            if (stored.Version != CurrentVersion) throw new InvalidDataException("The saved connection settings version is unsupported.");
            return new(stored.SpotifyClientId, stored.SoulseekUser, stored.SoulseekPassword);
        }

        try { _ = File.GetAttributes(paths.EncryptedCredentials); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var legacy = await legacyReader.ReadAsync(paths.EncryptedCredentials, cancellationToken).ConfigureAwait(false);
        return new(legacy["SPOTIFY_CLIENT_ID"], legacy["SLSK_USER"], legacy["SLSK_PW"]);
    }

    public Task SaveAsync(NativeConnectionSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return _file.SaveAsync(new StoredSettings(CurrentVersion, settings.SpotifyClientId, settings.SoulseekUser,
            settings.SoulseekPassword), cancellationToken);
    }

    private sealed record StoredSettings(int Version, string SpotifyClientId, string SoulseekUser, string SoulseekPassword);
}
