using System.Diagnostics;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class PowerShellCredentialReaderTests
{
    [TestMethod]
    public async Task ReadsAllFourValuesFromSyntheticDpapiEncryptedSettings()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("PowerShell CLIXML encryption requires Windows DPAPI.");
        var root = Path.Combine(Path.GetTempPath(), $"SpotifySeek-credentials-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var settings = Path.Combine(root, "settings.xml");
        var powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        const string saveScript = @"
$ErrorActionPreference='Stop'
Import-Module Microsoft.PowerShell.Security -ErrorAction Stop
$values = @{}
$values['SPOTIFY_CLIENT_ID'] = ConvertTo-SecureString 'dummy-client-id' -AsPlainText -Force
$values['SPOTIFY_CLIENT_SECRET'] = ConvertTo-SecureString 'dummy-client-secret' -AsPlainText -Force
$values['SLSK_USER'] = ConvertTo-SecureString 'dummy-user' -AsPlainText -Force
$values['SLSK_PW'] = ConvertTo-SecureString 'dummy-password' -AsPlainText -Force
$values | Export-Clixml -LiteralPath $env:SPOTIFYSEEK_CREDENTIAL_FILE
";
        try
        {
            var save = new ProcessStartInfo { FileName = powerShell, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", saveScript }) save.ArgumentList.Add(arg);
            save.Environment["SPOTIFYSEEK_CREDENTIAL_FILE"] = settings;
            save.Environment["PSModulePath"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "Modules");
            using (var process = Process.Start(save)!)
            {
                var error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.AreEqual(0, process.ExitCode, "Synthetic encrypted fixture creation failed: " + error);
            }

            var result = await new PowerShellCredentialReader().ReadAsync(settings);
            Assert.AreEqual(4, result.Count);
            Assert.AreEqual("dummy-client-id", result["SPOTIFY_CLIENT_ID"]);
            Assert.AreEqual("dummy-client-secret", result["SPOTIFY_CLIENT_SECRET"]);
            Assert.AreEqual("dummy-user", result["SLSK_USER"]);
            Assert.AreEqual("dummy-password", result["SLSK_PW"]);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task MissingSettingsFailsWithoutReturningFileContents()
    {
        var path = Path.Combine(Path.GetTempPath(), $"missing-settings-{Guid.NewGuid():N}.xml");
        var error = await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => new PowerShellCredentialReader().ReadAsync(path));
        Assert.IsTrue(error.Message.Contains("encrypted settings", StringComparison.OrdinalIgnoreCase));
    }
}
