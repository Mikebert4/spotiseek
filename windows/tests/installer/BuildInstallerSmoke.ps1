[CmdletBinding(DefaultParameterSetName = 'Normal')]
param(
    [Parameter(ParameterSetName = 'Normal')][switch]$WithNodeRuntime,
    [Parameter(ParameterSetName = 'Normal')][switch]$Upgrade,
    [Parameter(Mandatory, ParameterSetName = 'Reject')][ValidateSet('DotNet', 'WindowsApp', 'VCRedist', 'Node')][string]$RejectPrerequisite
)

$ErrorActionPreference = 'Stop'
$windowsRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$toolsRoot = Join-Path $windowsRoot 'tools'
$compiler = Join-Path $toolsRoot 'InnoSetup7\ISCC.exe'
$installerScript = Join-Path $windowsRoot 'installer\SpotifySeek.iss'
$publishDirectory = Join-Path $windowsRoot 'native\bin\Release\net11.0-windows10.0.26100.0\win-x64\publish'
$outputDirectory = Join-Path $windowsRoot 'artifacts\installer'

foreach ($path in @($compiler, $installerScript, (Join-Path $publishDirectory 'SpotifySeek.Native.pri'))) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Required smoke-installer input is missing: $path. Run windows\build-installer.ps1 first." }
}

$prerequisiteOptions = @{ ToolDirectory = $toolsRoot }
if ($RejectPrerequisite) { $prerequisiteOptions.RejectPrerequisite = $RejectPrerequisite }
$prerequisiteArgs = & (Join-Path $windowsRoot 'installer\Get-InstallerPrerequisiteArguments.ps1') @prerequisiteOptions
$compilerArgs = @($installerScript, '/DInstallerSmokeTest') + $prerequisiteArgs
if ($WithNodeRuntime) { $compilerArgs += '/DInstallerSmokeWithNode' }
if ($Upgrade) { $compilerArgs += '/DInstallerSmokeUpgrade' }
if ($RejectPrerequisite) { $compilerArgs += "/DInstallerSmokeBadRuntime=$RejectPrerequisite" }
& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) { throw "Smoke installer compilation failed with exit code $LASTEXITCODE." }

$outputName = if ($RejectPrerequisite) { "SpotifySeek-Installer-Reject-$RejectPrerequisite-x64.exe" }
elseif ($Upgrade) { 'SpotifySeek-Installer-Smoke-Upgrade-x64.exe' }
else { 'SpotifySeek-Installer-Smoke-x64.exe' }
$smokeInstaller = Join-Path $outputDirectory $outputName
if (-not (Test-Path -LiteralPath $smokeInstaller -PathType Leaf)) { throw 'The smoke installer was not produced.' }
[pscustomobject]@{ Path = $smokeInstaller; Bytes = (Get-Item -LiteralPath $smokeInstaller).Length; ProductName = 'SpotifySeek Installer Smoke' }
