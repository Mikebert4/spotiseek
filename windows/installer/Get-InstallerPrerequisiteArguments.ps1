[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ToolDirectory,
    [switch]$Download,
    [ValidateSet('DotNet', 'WindowsApp', 'VCRedist', 'Node')][string]$RejectPrerequisite
)

$ErrorActionPreference = 'Stop'
$vcVersion = '14.52.37029'
$dotNetVersion = '11.0.0'
$packages = @(
    @{ Name = 'VCRedist'; Url = "https://aka.ms/vs/18/release/$vcVersion/VC_redist.x64.exe"; File = "vc_redist.$vcVersion.x64.exe" },
    @{ Name = 'WindowsApp'; Url = 'https://aka.ms/windowsappsdk/2.7/2.7.0/windowsappruntimeinstall-x64.exe'; File = 'WindowsAppRuntimeInstall-x64.exe' },
    @{ Name = 'DotNet'; Url = "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/$dotNetVersion/windowsdesktop-runtime-$dotNetVersion-win-x64.exe"; File = "windowsdesktop-runtime-$dotNetVersion-win-x64.exe" }
)
$arguments = [System.Collections.Generic.List[string]]::new()
foreach ($package in $packages) {
    $location = Join-Path $ToolDirectory $package.File
    if (-not (Test-Path -LiteralPath $location -PathType Leaf)) {
        if (-not $Download) { throw "Missing verified installer input $($package.File). Run windows\build-installer.ps1 first." }
        Invoke-WebRequest -Uri $package.Url -OutFile $location
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $location
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '\bMicrosoft Corporation\b') {
        throw "Runtime installer publisher verification failed for $($package.File)."
    }
    $version = [Version](Get-Item -LiteralPath $location).VersionInfo.FileVersion
    $digest = if ($RejectPrerequisite -eq $package.Name) { '0' * 64 } else { (Get-FileHash -LiteralPath $location -Algorithm SHA256).Hash }
    switch ($package.Name) {
        'VCRedist' {
            if ($version -ne [Version]"$vcVersion.0") { throw "Expected VC++ $vcVersion.0, found $version." }
            $arguments.AddRange([string[]]@("/DVCRedistUrl=$($package.Url)", "/DVCRedistSHA256=$digest",
                "/DVCRedistMajor=$($version.Major)", "/DVCRedistMinor=$($version.Minor)",
                "/DVCRedistBuild=$($version.Build)", "/DVCRedistRevision=$($version.Revision)"))
        }
        'WindowsApp' {
            if ($version.Major -ne 2 -or $version.Minor -ne 7) { throw "Expected Windows App Runtime 2.7.x, found $version." }
            $arguments.AddRange([string[]]@("/DWindowsAppRuntimeUrl=$($package.Url)", "/DWindowsAppRuntimeSHA256=$digest"))
        }
        'DotNet' {
            if ($version.ToString(3) -ne $dotNetVersion) { throw "Expected .NET Desktop Runtime $dotNetVersion, found $version." }
            $arguments.AddRange([string[]]@("/DDotNetDesktopRuntimeUrl=$($package.Url)", "/DDotNetDesktopRuntimeVersion=$dotNetVersion",
                "/DDotNetDesktopRuntimeSHA256=$digest"))
        }
    }
}
if ($RejectPrerequisite -eq 'Node') { $arguments.Add('/DNodeRuntimeSHA256=' + ('0' * 64)) }
$arguments.ToArray()
