namespace SpotifySeek.Native.Core;

/// <summary>Creates a least-privilege launch contract for the existing Node backend.</summary>
public static class NodeBackendLaunchSpecFactory
{
    private static readonly string[] CredentialNames =
    ["SLSK_USER", "SLSK_PW"];

    private static readonly string[] HostEnvironmentNames =
    ["SystemRoot", "WINDIR", "TEMP", "TMP", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA", "APPDATA", "PATH", "HOME"];

    public static WorkerProcessSpec Create(
        string nodeExecutable,
        string serverDirectory,
        IReadOnlyDictionary<string, string?> credentials,
        IReadOnlyDictionary<string, string?> hostEnvironment,
        SpotifyWorkerPipeSession pipeSession,
        string dataDirectory,
        bool nativeSearchDecisions = false,
        string? defaultDownloadFolder = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(hostEnvironment);
        ArgumentNullException.ThrowIfNull(pipeSession);
        if (string.IsNullOrWhiteSpace(nodeExecutable) || !Path.IsPathFullyQualified(nodeExecutable))
            throw new ArgumentException("Node must be specified using its full executable path.", nameof(nodeExecutable));
        if (string.IsNullOrWhiteSpace(serverDirectory) || !Path.IsPathFullyQualified(serverDirectory))
            throw new ArgumentException("The backend directory must be an absolute path.", nameof(serverDirectory));
        if (string.IsNullOrWhiteSpace(dataDirectory) || !Path.IsPathFullyQualified(dataDirectory))
            throw new ArgumentException("The worker data directory must be an absolute path.", nameof(dataDirectory));

        var root = Path.GetFullPath(serverDirectory);
        if (!File.Exists(Path.Combine(root, "index.js")))
            throw new FileNotFoundException("The SpotifySeek backend entry point was not found.", Path.Combine(root, "index.js"));

        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in HostEnvironmentNames)
            if (hostEnvironment.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)) environment[name] = value;

        var secretValues = new List<string>(CredentialNames.Length);
        foreach (var name in CredentialNames)
        {
            if (!credentials.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"The saved SpotifySeek setting '{name}' is missing.", nameof(credentials));
            environment[name] = value;
            secretValues.Add(value);
        }
        environment["SPOTIFYSEEK_SUPERVISED"] = "1";
        environment["SPOTIFYSEEK_DATA_ROOT"] = Path.GetFullPath(dataDirectory);
        if (nativeSearchDecisions) environment["SPOTIFYSEEK_SEARCH_DECISIONS"] = "native";
        if (defaultDownloadFolder is not null)
        {
            if (!Path.IsPathFullyQualified(defaultDownloadFolder))
                throw new ArgumentException("The default download folder must be an absolute path.", nameof(defaultDownloadFolder));
            environment["SPOTIFYSEEK_DEFAULT_DOWNLOAD_FOLDER"] = Path.GetFullPath(defaultDownloadFolder);
        }
        pipeSession.ConfigureChild(environment, secretValues);

        return new WorkerProcessSpec
        {
            Executable = Path.GetFullPath(nodeExecutable),
            WorkingDirectory = root,
            Arguments = ["index.js"],
            ReadinessUri = new Uri(SpotifyWorkerApiClient.WorkerRoot, "status"),
            Environment = environment,
            SensitiveValues = secretValues.Distinct(StringComparer.Ordinal).ToArray(),
            InheritEnvironment = false,
        };
    }
}
