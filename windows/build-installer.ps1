[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$repoRoot = Split-Path -Parent $PSScriptRoot
$toolDirectory = Join-Path $PSScriptRoot 'tools'
$innoDirectory = Join-Path $toolDirectory 'InnoSetup7'
$compiler = Join-Path $innoDirectory 'ISCC.exe'
$setupPath = Join-Path $toolDirectory 'innosetup-7.1.1-x64.exe'

New-Item -ItemType Directory -Path $toolDirectory -Force | Out-Null

function Get-SignedTool {
    param(
        [Parameter(Mandatory)][string]$Uri,
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$PublisherPattern
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        Invoke-WebRequest -Uri $Uri -OutFile $Path
    }

    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch $PublisherPattern) {
        throw "The downloaded build tool failed its publisher signature check: $([IO.Path]::GetFileName($Path))"
    }
    return Get-Item -LiteralPath $Path
}

if (-not (Test-Path -LiteralPath $compiler)) {
    $setup = Get-SignedTool -Uri 'https://github.com/jrsoftware/issrc/releases/download/is-7_1_1/innosetup-7.1.1-x64.exe' -Path $setupPath -PublisherPattern 'Pyrsys B\.V\.'
    $installArgs = @(
        '/PORTABLE=1', '/CURRENTUSER', '/VERYSILENT', '/NORESTART', '/SP-',
        ('/DIR=' + $innoDirectory),
        ('/LOG=' + (Join-Path $toolDirectory 'innosetup-portable-install.log'))
    )
    $install = Start-Process -FilePath $setup.FullName -ArgumentList $installArgs -Wait -PassThru
    if ($install.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $compiler)) {
        throw "Portable Inno Setup installation failed (exit code $($install.ExitCode))."
    }
}
$compilerSignature = Get-AuthenticodeSignature -LiteralPath $compiler
if ($compilerSignature.Status -ne 'Valid' -or $compilerSignature.SignerCertificate.Subject -notmatch 'Pyrsys B\.V\.') {
    throw 'The Inno Setup compiler failed its publisher signature check.'
}

$prerequisiteArgs = & (Join-Path $PSScriptRoot 'installer\Get-InstallerPrerequisiteArguments.ps1') -ToolDirectory $toolDirectory -Download

$project = Join-Path $PSScriptRoot 'native\SpotifySeek.Native.csproj'
$publishDirectory = Join-Path $PSScriptRoot 'native\bin\Release\net11.0-windows10.0.26100.0\win-x64\publish'
$contractTest = Join-Path $PSScriptRoot 'tests\installer\InstallerContract.ps1'
& $contractTest
$publishArgs = @(
    'publish', $project,
    '--configuration', 'Release',
    '--framework', 'net11.0-windows10.0.26100.0',
    '--runtime', 'win-x64',
    '--self-contained', 'false',
    '--output', $publishDirectory,
    '-p:Platform=x64',
    '-p:WindowsPackageType=None',
    '-p:WindowsAppSDKSelfContained=false',
    '-p:PublishReadyToRun=true'
)
Push-Location $repoRoot
try {
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }
    if (-not (Test-Path -LiteralPath (Join-Path $publishDirectory 'SpotifySeek.Native.pri'))) {
        throw 'The unpackaged WinUI publish output is missing SpotifySeek.Native.pri.'
    }
    if (Test-Path -LiteralPath (Join-Path $publishDirectory 'worker\runtime\test')) {
        throw 'The packaged worker runtime unexpectedly contains the development test suite.'
    }
    foreach ($legacyEntry in @('client', 'server', 'SpotifySeek.exe', 'SpotifySeek.ps1', 'worker\runtime\public')) {
        if (Test-Path -LiteralPath (Join-Path $publishDirectory $legacyEntry)) {
            throw "The native publish directory contains a legacy entry: $legacyEntry"
        }
    }

    $script = Join-Path $PSScriptRoot 'installer\SpotifySeek.iss'
    $outputDirectory = Join-Path $PSScriptRoot 'artifacts\installer'
    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
    $compilerArgs = @($script) + $prerequisiteArgs
    & $compiler @compilerArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup compilation failed with exit code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
}

$installer = Join-Path $outputDirectory 'SpotifySeek-Setup-x64.exe'
if (-not (Test-Path -LiteralPath $installer)) {
    throw 'The installer compiler exited successfully but did not produce the expected x64 setup executable.'
}

[pscustomobject]@{
    Installer = $installer
    InstallerBytes = (Get-Item -LiteralPath $installer).Length
    Compiler = $compiler
}
