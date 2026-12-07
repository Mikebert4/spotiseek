namespace SpotifySeek.Native.Core;

/// <summary>
/// Resolves the existing SpotifySeek data directory and file names. The default stays
/// compatible with the Node application; an explicit directory keeps a portable build possible.
/// </summary>
public sealed class SpotifySeekDataPaths
{
    public const string DirectoryName = "SpotifySeek";
    public const string DownloadHistoryName = "download-history.json";
    public const string DownloadSettingsName = "download-settings.json";
    public const string SkippedSongsName = "skipped-songs.json";
    public const string TrackMatchesName = "track-matches.json";
    public const string SearchPolicyName = "search-policy.json";
    public const string EncryptedCredentialsName = "settings.xml";
    public const string NativeConnectionSettingsName = "native-connection.dat";
    public const string SpotifyTokenName = "spotify-token.dat";
    public const string NativePreferencesName = "native-preferences.json";

    private SpotifySeekDataPaths(string root) => Root = root;

    public string Root { get; }
    public string DownloadHistory => Path.Combine(Root, DownloadHistoryName);
    public string DownloadSettings => Path.Combine(Root, DownloadSettingsName);
    public string SkippedSongs => Path.Combine(Root, SkippedSongsName);
    public string TrackMatches => Path.Combine(Root, TrackMatchesName);
    public string SearchPolicy => Path.Combine(Root, SearchPolicyName);
    public string EncryptedCredentials => Path.Combine(Root, EncryptedCredentialsName);
    public string NativeConnectionSettings => Path.Combine(Root, NativeConnectionSettingsName);
    public string SpotifyToken => Path.Combine(Root, SpotifyTokenName);
    public string NativePreferences => Path.Combine(Root, NativePreferencesName);
    internal string WorkerLeasePath => Path.Combine(Root, "native-worker.lock");

    /// <summary>Lets only one native window own the mutable worker state in this directory.</summary>
    public FileStream AcquireWorkerLease()
    {
        Directory.CreateDirectory(Root);
        try
        {
            return new FileStream(WorkerLeasePath, FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) == 32)
        {
            throw new IOException("Another SpotifySeek window is using this data folder. Close it before trying again.", exception);
        }
    }

    public static SpotifySeekDataPaths FromArguments(string localAppData, IReadOnlyList<string>? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathFullyQualified(localAppData))
        {
            throw new ArgumentException("Local AppData must be an absolute path.", nameof(localAppData));
        }

        var overridePath = ReadDataDirectoryOverride(arguments ?? []);
        var root = overridePath ?? Path.Combine(localAppData, DirectoryName);
        if (!Path.IsPathFullyQualified(root))
        {
            throw new ArgumentException("The data directory must be an absolute path.", nameof(arguments));
        }

        return new SpotifySeekDataPaths(Path.GetFullPath(root));
    }

    private static string? ReadDataDirectoryOverride(IReadOnlyList<string> arguments)
    {
        string? value = null;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument.StartsWith("--data-directory=", StringComparison.OrdinalIgnoreCase))
            {
                if (value is not null)
                {
                    throw new ArgumentException("Specify the data directory only once.", nameof(arguments));
                }

                value = argument["--data-directory=".Length..];
            }
            else if (string.Equals(argument, "--data-directory", StringComparison.OrdinalIgnoreCase))
            {
                if (value is not null || index + 1 >= arguments.Count || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    throw new ArgumentException("The --data-directory option requires one absolute path.", nameof(arguments));
                }

                value = arguments[++index];
            }
        }

        if (value is not null && string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("The data directory cannot be empty.", nameof(arguments));
        }

        return value;
    }
}
