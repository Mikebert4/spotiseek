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

    public async Task StartAsync(string nodeExecutable, string serverDirectory, string encryptedSettingsPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(credentialReader);
        var credentials = await credentialReader.ReadAsync(encryptedSettingsPath, cancellationToken).ConfigureAwait(false);
        var hostEnvironment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in HostEnvironmentNames)
        {
            var value = _environmentReader(name);
            if (!string.IsNullOrWhiteSpace(value)) hostEnvironment[name] = value;
        }

        var nullableCredentials = credentials.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.OrdinalIgnoreCase);
        var spec = NodeBackendLaunchSpecFactory.Create(nodeExecutable, serverDirectory, nullableCredentials, hostEnvironment);
        await supervisor.StartAsync(spec, cancellationToken).ConfigureAwait(false);
    }
}
