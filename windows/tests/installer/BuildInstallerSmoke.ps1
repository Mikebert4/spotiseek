[CmdletBinding()]
param([switch]$WithNodeRuntime)

$ErrorActionPreference = 'Stop'
$windowsRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$toolsRoot = Join-Path $windowsRoot 'tools'
$compiler = Join-Path $toolsRoot 'InnoSetup7\ISCC.exe'
$vcRedist = Join-Path $toolsRoot 'vc_redist.x64.exe'
$windowsAppRuntime = Join-Path $toolsRoot 'WindowsAppRuntimeInstall-x64.exe'
$dotNetDesktopVersion = '11.0.0'
$dotNetDesktopRuntime = Join-Path $toolsRoot "windowsdesktop-runtime-$dotNetDesktopVersion-win-x64.exe"
$installerScript = Join-Path $windowsRoot 'installer\SpotifySeek.iss'
$publishDirectory = Join-Path $windowsRoot 'native\bin\Release\net11.0-windows10.0.26100.0\win-x64\publish'
$outputDirectory = Join-Path $windowsRoot 'artifacts\installer'

foreach ($path in @($compiler, $vcRedist, $windowsAppRuntime, $dotNetDesktopRuntime, $installerScript, (Join-Path $publishDirectory 'SpotifySeek.Native.pri'))) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Required smoke-installer input is missing: $path. Run windows\build-installer.ps1 first." }
}

$vcVersion = [Version](Get-Item -LiteralPath $vcRedist).VersionInfo.FileVersion
$compilerArgs = @(
    $installerScript,
    '/DInstallerSmokeTest',
    "/DVCRedistMajor=$($vcVersion.Major)",
    "/DVCRedistMinor=$($vcVersion.Minor)",
    "/DVCRedistBuild=$($vcVersion.Build)",
    "/DVCRedistRevision=$($vcVersion.Revision)",
    "/DVCRedistSHA256=$((Get-FileHash -LiteralPath $vcRedist -Algorithm SHA256).Hash)",
    "/DWindowsAppRuntimeSHA256=$((Get-FileHash -LiteralPath $windowsAppRuntime -Algorithm SHA256).Hash)",
    "/DDotNetDesktopRuntimeVersion=$dotNetDesktopVersion",
    "/DDotNetDesktopRuntimeSHA256=$((Get-FileHash -LiteralPath $dotNetDesktopRuntime -Algorithm SHA256).Hash)"
)
if ($WithNodeRuntime) { $compilerArgs += '/DInstallerSmokeWithNode' }
& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) { throw "Smoke installer compilation failed with exit code $LASTEXITCODE." }

$smokeInstaller = Join-Path $outputDirectory 'SpotifySeek-Installer-Smoke-x64.exe'
if (-not (Test-Path -LiteralPath $smokeInstaller -PathType Leaf)) { throw 'The smoke installer was not produced.' }
[pscustomobject]@{ Path = $smokeInstaller; Bytes = (Get-Item -LiteralPath $smokeInstaller).Length; ProductName = 'SpotifySeek Installer Smoke' }
