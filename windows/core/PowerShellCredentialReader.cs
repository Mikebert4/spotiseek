using System.Diagnostics;
using System.Text.Json;

namespace SpotifySeek.Native.Core;

public interface ICredentialReader
{
    Task<IReadOnlyDictionary<string, string>> ReadAsync(string settingsPath, CancellationToken cancellationToken = default);
}

/// <summary>Reads the legacy Windows PowerShell DPAPI-encrypted settings file without logging its contents.</summary>
public sealed class PowerShellCredentialReader : ICredentialReader
{
    public static readonly string[] RequiredNames =
        ["SPOTIFY_CLIENT_ID", "SPOTIFY_CLIENT_SECRET", "SLSK_USER", "SLSK_PW"];

    private const string ReadScript = @"
$ErrorActionPreference = 'Stop'
try {
  Import-Module Microsoft.PowerShell.Security -ErrorAction Stop
  $stored = Import-Clixml -LiteralPath $env:SPOTIFYSEEK_CREDENTIAL_FILE
  $values = [ordered]@{}
  foreach ($name in @('SPOTIFY_CLIENT_ID','SPOTIFY_CLIENT_SECRET','SLSK_USER','SLSK_PW')) {
    if ($stored[$name] -isnot [Security.SecureString]) { throw 'Missing encrypted setting.' }
    $values[$name] = ([PSCredential]::new('SpotifySeek', $stored[$name])).GetNetworkCredential().Password
  }
  [Console]::Out.Write(($values | ConvertTo-Json -Compress))
  exit 0
} catch {
  [Console]::Error.Write('Saved SpotifySeek credentials could not be decrypted.')
  exit 1
}";

    public async Task<IReadOnlyDictionary<string, string>> ReadAsync(string settingsPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(settingsPath) || !Path.IsPathFullyQualified(settingsPath))
            throw new ArgumentException("The encrypted settings path must be absolute.", nameof(settingsPath));
        var fullPath = Path.GetFullPath(settingsPath);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("SpotifySeek's encrypted settings file was not found.", fullPath);

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var powershell = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell)) throw new PlatformNotSupportedException("Windows PowerShell is required to read SpotifySeek's existing encrypted settings.");

        var start = new ProcessStartInfo
        {
            FileName = powershell,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA", "APPDATA", "PATH" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) start.Environment[name] = value;
        }
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", ReadScript })
            start.ArgumentList.Add(argument);
        start.Environment["SPOTIFYSEEK_CREDENTIAL_FILE"] = fullPath;
        start.Environment["PSModulePath"] = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "Modules");

        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException("Windows PowerShell did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }

        var json = await output.ConfigureAwait(false);
        _ = await error.ConfigureAwait(false); // Never expose PowerShell's error text; it may contain user data.
        if (process.ExitCode != 0) throw new InvalidOperationException("SpotifySeek could not decrypt its saved settings. Run the one-time setup again.");

        try
        {
            using var document = JsonDocument.Parse(json);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in RequiredNames)
            {
                if (!document.RootElement.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
                    throw new JsonException();
                var value = element.GetString();
                if (string.IsNullOrWhiteSpace(value)) throw new JsonException();
                result.Add(name, value);
            }
            return result;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("SpotifySeek could not read its saved settings. Run the one-time setup again.");
        }
    }
}
