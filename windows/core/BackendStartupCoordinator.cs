namespace SpotifySeek.Native.Core;

/// <summary>Connects the legacy encrypted settings and Node backend launch contract to the process supervisor.</summary>
public sealed class BackendStartupCoordinator(
    WorkerSupervisor supervisor,
    ICredentialReader credentialReader,
    Func<string, string?>? environmentReader = null)
{
    private static readonly string[] HostEnvironmentNames =
        ["SystemRoot", "WINDIR", "TEMP", "TMP", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA", "APPDATA", "PATH", "HOME"];

    private readonly Func<string, string?> _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;

    public async Task StartAsync(string nodeExecutable, string serverDirectory, string encryptedSettingsPath,
        SpotifyWorkerPipeSession pipeSession, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentialReader);
        var credentials = await credentialReader.ReadAsync(encryptedSettingsPath, cancellationToken).ConfigureAwait(false);
        var dataDirectory = Path.GetDirectoryName(Path.GetFullPath(encryptedSettingsPath))!;
        await StartWithCredentialsAsync(nodeExecutable, serverDirectory, credentials, pipeSession, dataDirectory, cancellationToken).ConfigureAwait(false);
    }

    public async Task StartWithCredentialsAsync(
        string nodeExecutable,
        string serverDirectory,
        IReadOnlyDictionary<string, string> credentials,
        SpotifyWorkerPipeSession pipeSession,
        string dataDirectory,
        CancellationToken cancellationToken = default,
        bool nativeSearchDecisions = false,
        string? defaultDownloadFolder = null)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(credentials);
        // An unexpected exit leaves the dead process owned until it is explicitly
        // disposed. Clear that ownership before a user-triggered retry.
        if (supervisor.State == WorkerState.Exited)
            await supervisor.StopAsync(cancellationToken).ConfigureAwait(false);

        var hostEnvironment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in HostEnvironmentNames)
        {
            var value = _environmentReader(name);
            if (!string.IsNullOrWhiteSpace(value)) hostEnvironment[name] = value;
        }

        var nullableCredentials = credentials.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.OrdinalIgnoreCase);
        var spec = NodeBackendLaunchSpecFactory.Create(nodeExecutable, serverDirectory, nullableCredentials,
            hostEnvironment, pipeSession, dataDirectory, nativeSearchDecisions, defaultDownloadFolder);
        await supervisor.StartAsync(spec, cancellationToken).ConfigureAwait(false);
    }
}
