[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SetupPath,
    [string]$ProductName = 'SpotifySeek Installer Smoke',
    [switch]$ExpectPrivateNode,
    [switch]$TestInstalledFirstRun,
    [switch]$CleanMachine,
    [switch]$TestElevationDenial,
    [string]$UpgradeSetupPath,
    [string]$RejectedSetupPath
)

$ErrorActionPreference = 'Stop'
if ($TestElevationDenial -and -not $CleanMachine) { throw 'Elevation denial must be tested on a clean machine.' }
if ($CleanMachine) {
    if ($UpgradeSetupPath -or $RejectedSetupPath -or $TestInstalledFirstRun -or $PSBoundParameters.ContainsKey('ProductName')) {
        throw 'Clean-machine verification runs one unmodified production installer and its reinstall.'
    }
    $ProductName = 'SpotifySeek'
    $ExpectPrivateNode = $true
}
if ($TestInstalledFirstRun -and (-not $ExpectPrivateNode -or -not $UpgradeSetupPath)) {
    throw 'Installed first-run smoke requires private Node and a separate upgrade installer.'
}
$setup = (Resolve-Path -LiteralPath $SetupPath).Path
$rejectedSetup = if ($RejectedSetupPath) { (Resolve-Path -LiteralPath $RejectedSetupPath).Path }
$upgradeSetup = if ($UpgradeSetupPath) { (Resolve-Path -LiteralPath $UpgradeSetupPath).Path } else { $setup }
$installerIdentity = if ($CleanMachine) { 'SpotifySeek' } else { 'SpotifySeek Installer Smoke' }
foreach ($candidate in @($setup, $rejectedSetup, $upgradeSetup)) {
    if ($candidate -and ([string](Get-Item -LiteralPath $candidate).VersionInfo.ProductName).TrimEnd() -ne $installerIdentity) {
        throw "Expected an installer with the '$installerIdentity' identity."
    }
}
$version = [version](Get-Item -LiteralPath $setup).VersionInfo.ProductVersion.Trim()
$upgradeVersion = [version](Get-Item -LiteralPath $upgradeSetup).VersionInfo.ProductVersion.Trim()
if ($UpgradeSetupPath -and $upgradeVersion -le $version) {
    throw 'The upgrade installer must have a higher version than the initial installer.'
}
$windowsRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$artifactRoot = [IO.Path]::GetFullPath((Join-Path $windowsRoot 'artifacts\installer-smoke'))
$uninstallRoot = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
$startMenuRoot = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$startMenuLink = Join-Path (Join-Path $startMenuRoot $ProductName) ($ProductName + '.lnk')
$desktopLink = Join-Path ([Environment]::GetFolderPath('Desktop')) ($ProductName + '.lnk')
$runId = [Guid]::NewGuid().ToString('N')
$runRoot = Join-Path $artifactRoot $runId
$installDirectory = Join-Path $runRoot 'install'
$localFixtureDirectory = Join-Path $env:LOCALAPPDATA ('SpotifySeekInstallerSmoke\' + $runId)
$musicFixtureDirectory = Join-Path $runRoot 'music\Fixture Playlist'
$installAttempted = $false
$uninstallSucceeded = $false
$dataFixturePath = Join-Path $localFixtureDirectory 'synthetic-history.json'
$connectionFixturePath = Join-Path $localFixtureDirectory 'native-connection.dat'
$downloadSettingsPath = Join-Path $localFixtureDirectory 'download-settings.json'
$installedExe = Join-Path $installDirectory 'SpotifySeek.Native.exe'
$musicFixturePath = Join-Path $musicFixtureDirectory 'synthetic-track.mp3'

function Get-SpotifySeekEntries {
    if (-not (Test-Path -LiteralPath $uninstallRoot)) { return @() }
    $entries = foreach ($key in Get-ChildItem -LiteralPath $uninstallRoot -ErrorAction SilentlyContinue) {
        $properties = Get-ItemProperty -LiteralPath $key.PSPath -ErrorAction SilentlyContinue
        if ($properties.DisplayName -eq $ProductName) {
            [pscustomobject]@{ KeyPath = $key.PSPath; Properties = $properties }
        }
    }
    return @($entries)
}

function Assert-InSmokeRoot {
    param([Parameter(Mandatory)][string]$Path)
    $fullPath = [IO.Path]::GetFullPath($Path)
    $rootPath = [IO.Path]::GetFullPath($artifactRoot).TrimEnd('\') + '\'
    if (-not $fullPath.StartsWith($rootPath, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove a path outside the installer smoke folder: $fullPath"
    }
    return $fullPath
}

function Get-SharedRuntimeInventory {
    $dotnet = Join-Path $env:ProgramW6432 'dotnet\shared\Microsoft.WindowsDesktop.App'
    $desktop = @(Get-ChildItem -LiteralPath $dotnet -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^11\.\d+\.\d+$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'PresentationFramework.dll')) } |
        Sort-Object { [version]$_.Name } -Descending)[0]
    $windowsApp = @(Get-AppxPackage -Name 'Microsoft.WindowsAppRuntime.2' |
        Where-Object { $_.Architecture -eq 'X64' -and [version]$_.Version -ge [version]'2.7.0.0' } |
        Sort-Object { [version]$_.Version } -Descending)[0]
    $vc = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64' -ErrorAction SilentlyContinue
    $vcVersion = if ($vc.Installed -eq 1) { [version]::new($vc.Major, $vc.Minor, $vc.Bld, $vc.Rbld) }
    return [pscustomobject]@{
        DotNet = $desktop.Name
        WindowsApp = $windowsApp.Version
        VCRedist = $vcVersion
    }
}

function Assert-PrerequisitePlan {
    param([string]$LogName, [string]$Expected)
    $log = Get-Content -LiteralPath (Join-Path $runRoot $LogName) -Raw
    if ($log -notmatch ('(?m)SpotifySeek prerequisite plan: ' + [regex]::Escape($Expected) + '\s*$')) {
        throw "Incorrect prerequisite detection. See $LogName."
    }
    return $log
}

function Invoke-Setup {
    param([string[]]$AdditionalArguments, [string]$LogName, [string]$Installer = $setup, [int]$ExpectedExitCode = 0)
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', ('/DIR="{0}"' -f $installDirectory),
        ('/LOG="{0}"' -f (Join-Path $runRoot $LogName))) + $AdditionalArguments
    if ($CleanMachine) { $arguments += '/RESTARTEXITCODE=3010' }
    $process = Start-Process -FilePath $Installer -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
    if ($CleanMachine -and $process.ExitCode -eq 3010) { throw "The guest needs a restart to finish prerequisite installation. See $LogName." }
    if ($process.ExitCode -ne $ExpectedExitCode) { throw "SpotifySeek setup returned exit code $($process.ExitCode), expected $ExpectedExitCode. See $LogName." }
}

function Test-RuntimeRejected {
    param([string]$LogName)
    Invoke-Setup -Installer $rejectedSetup -LogName $LogName -ExpectedExitCode 7 -AdditionalArguments @('/TASKS=desktopicon')
    $log = Get-Content -LiteralPath (Join-Path $runRoot $LogName) -Raw
    if ($log -notmatch '(?im)^.*Runtime download or verification failed: .*\b(hash of the file is incorrect|hash mismatch|hash does not match)\b') {
        throw "Setup did not report a checksum rejection. See $LogName."
    }
}

function Get-InstalledFingerprint {
    $files = @(Get-ChildItem -LiteralPath $installDirectory -Recurse -File | Select-Object -ExpandProperty FullName)
    $files += $startMenuLink, $desktopLink, $dataFixturePath, $musicFixturePath
    if ($TestInstalledFirstRun) { $files += $connectionFixturePath, $downloadSettingsPath }
    foreach ($file in ($files | Sort-Object)) {
        '{0} {1} {2}' -f (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash,
            (Get-Item -LiteralPath $file).LastWriteTimeUtc.Ticks, $file
    }
    Get-SpotifySeekEntries | ForEach-Object {
        $_.Properties | Select-Object DisplayName, DisplayVersion, DisplayIcon, InstallLocation, UninstallString |
            ConvertTo-Json -Compress
    }
}

function Invoke-InstalledFirstRun {
    param([switch]$VerifySavedSettings)
    $workerPath = Assert-InSmokeRoot (Join-Path $installDirectory 'worker/runtime/soulseek-worker.js')
    $publishedWorker = Join-Path $windowsRoot 'native/bin/Release/net11.0-windows10.0.26100.0/win-x64/publish/worker/runtime/soulseek-worker.js'
    $fixture = Join-Path $windowsRoot 'worker/runtime/test/fixtures/installed-offline-worker.cjs'
    if ((Get-FileHash -LiteralPath $workerPath).Hash -ne (Get-FileHash -LiteralPath $publishedWorker).Hash) {
        throw 'The installed Soulseek worker does not match the published file.'
    }
    $original = [IO.File]::ReadAllBytes($workerPath)
    $timestamp = (Get-Item -LiteralPath $workerPath).LastWriteTimeUtc
    try {
        Copy-Item -LiteralPath $fixture -Destination $workerPath -Force
        & (Join-Path $PSScriptRoot '../ui/NativeConnectionSetupSmoke.ps1') -ExecutablePath $installedExe `
            -InstalledDataDirectory $localFixtureDirectory -VerifySavedSettings:$VerifySavedSettings
    }
    finally {
        [IO.File]::WriteAllBytes($workerPath, $original)
        [IO.File]::SetLastWriteTimeUtc($workerPath, $timestamp)
    }
}

function Invoke-Uninstall {
    $uninstaller = Join-Path $installDirectory 'unins000.exe'
    if (-not (Test-Path -LiteralPath $uninstaller)) { return $false }
    $process = Start-Process -FilePath $uninstaller -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -WindowStyle Hidden -Wait -PassThru
    return ($process.ExitCode -eq 0)
}

$priorEntries = @(Get-SpotifySeekEntries)
if ($priorEntries.Count -gt 0) { throw "A '$ProductName' Add/Remove Programs entry already exists. The smoke test will not modify an existing installation." }
if (Test-Path -LiteralPath $startMenuLink) { throw "A '$ProductName' Start Menu shortcut already exists. The smoke test will not replace it." }
if (Test-Path -LiteralPath $desktopLink) { throw "A '$ProductName' desktop shortcut already exists. The smoke test will not replace it." }
if (Test-Path -LiteralPath $runRoot) { throw 'The generated smoke-test directory already exists; refusing to reuse it.' }
if (-not (Test-Path -LiteralPath $setup -PathType Leaf)) { throw 'The SpotifySeek installer executable does not exist.' }

if ($CleanMachine) {
    if (-not [Environment]::Is64BitProcess) { throw 'Run clean-machine verification in x64 PowerShell.' }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Start the clean-machine verification from a standard, non-elevated desktop session.'
        }
    }
    finally { $identity.Dispose() }
    if ((Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'SpotifySeek')) -or
        (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'Programs\SpotifySeek'))) {
        throw 'Use a disposable Windows account with no existing SpotifySeek data or installation.'
    }
    $inventory = Get-SharedRuntimeInventory
    if ($inventory.DotNet -or $inventory.WindowsApp -or $inventory.VCRedist -ge [version]'14.52.37029.0') {
        throw 'The test requires a fresh Windows image without suitable shared runtimes.'
    }
    Write-Output ('BEFORE {0}' -f ($inventory | ConvertTo-Json -Compress))
}

try {
    New-Item -ItemType Directory -Path $runRoot -Force | Out-Null
    New-Item -ItemType Directory -Path $localFixtureDirectory -Force | Out-Null
    New-Item -ItemType Directory -Path $musicFixtureDirectory -Force | Out-Null
    [IO.File]::WriteAllText($dataFixturePath, '{"version":1,"fixture":"preserve-on-uninstall"}', [Text.Encoding]::UTF8)
    [IO.File]::WriteAllBytes($musicFixturePath, [byte[]](0, 1, 2, 3, 254, 255))
    $dataFixtureHash = (Get-FileHash -LiteralPath $dataFixturePath -Algorithm SHA256).Hash
    $musicFixtureHash = (Get-FileHash -LiteralPath $musicFixturePath -Algorithm SHA256).Hash

    $installAttempted = $true
    if ($rejectedSetup) {
        Test-RuntimeRejected -LogName 'fresh-checksum-rejection.log'
        if ((Test-Path -LiteralPath $installDirectory) -or (Test-Path -LiteralPath $startMenuLink) -or
            (Test-Path -LiteralPath $desktopLink) -or @(Get-SpotifySeekEntries).Count -ne 0) {
            throw 'Setup changed the app folder or registration after rejecting the fresh download.'
        }
    }
    if ($TestElevationDenial) {
        Write-Output 'Deny the first Microsoft permission prompt in the disposable guest.'
        Invoke-Setup -AdditionalArguments @() -LogName 'prerequisite-elevation-denied.log' -ExpectedExitCode 7
        $deniedLog = Assert-PrerequisitePlan -LogName 'prerequisite-elevation-denied.log' -Expected 'DotNet=1 WindowsApp=1 VCRedist=1 Node=1'
        if ($deniedLog -notmatch 'needs permission to install the \.NET Desktop Runtime' -or
            (Test-Path -LiteralPath $installDirectory) -or @(Get-SpotifySeekEntries).Count -ne 0 -or
            (Test-Path -LiteralPath $startMenuLink) -or (Test-Path -LiteralPath $desktopLink)) {
            throw 'Cancelling elevation failed to leave the app uninstalled.'
        }
        Write-Output 'PASS: denying prerequisite elevation left no app files, entry or shortcuts.'
    }
    Invoke-Setup -AdditionalArguments @() -LogName 'install-default-tasks.log'
    if ($CleanMachine) {
        $installLog = Assert-PrerequisitePlan -LogName 'install-default-tasks.log' -Expected 'DotNet=1 WindowsApp=1 VCRedist=1 Node=1'
        foreach ($runtime in 'DotNet', 'WindowsApp', 'VCRedist') {
            if ($installLog -notmatch ("(?m)SpotifySeek prerequisite installer exit: $runtime=0\s*$")) {
                throw "The expected successful installer exit for $runtime was absent."
            }
        }
        $inventory = Get-SharedRuntimeInventory
        if (-not $inventory.DotNet -or -not $inventory.WindowsApp -or $inventory.VCRedist -lt [version]'14.52.37029.0') {
            throw 'Setup exited before all shared runtimes were available to the installing user.'
        }
        Write-Output ('AFTER {0}' -f ($inventory | ConvertTo-Json -Compress))
        & (Join-Path $PSScriptRoot '..\ui\NativeShellSmoke.ps1') -ExecutablePath $installedExe -StartupTimeoutSeconds 120
        if ($LASTEXITCODE -ne 0) { throw 'The production WinUI application did not start and exit on the clean guest.' }
    }
    if (-not (Test-Path -LiteralPath $installedExe)) { throw 'The app executable was not installed.' }
    if (-not (Test-Path -LiteralPath $startMenuLink)) { throw 'The Start Menu shortcut was not installed.' }
    if (Test-Path -LiteralPath $desktopLink) { throw 'The optional desktop shortcut was created even though its task was unchecked.' }
    $entries = @(Get-SpotifySeekEntries)
    if ($entries.Count -ne 1) { throw "Expected one Add/Remove Programs entry; found $($entries.Count)." }
    if ([version]$entries[0].Properties.DisplayVersion -ne $version) {
        throw 'The Add/Remove Programs entry did not register the initial installer version.'
    }
    $registeredInstallDirectory = [IO.Path]::GetFullPath([string]$entries[0].Properties.InstallLocation).TrimEnd('\')
    $expectedInstallDirectory = [IO.Path]::GetFullPath($installDirectory).TrimEnd('\')
    if (-not $registeredInstallDirectory.Equals($expectedInstallDirectory, [StringComparison]::OrdinalIgnoreCase)) {
        throw "The uninstall registry entry points at an unexpected install directory: '$registeredInstallDirectory'."
    }
    if ($entries[0].Properties.UninstallString -notmatch [Regex]::Escape((Join-Path $installDirectory 'unins000.exe'))) { throw 'The Add/Remove Programs command does not point at the installed uninstaller.' }
    if ($ExpectPrivateNode) {
        $node = Join-Path $installDirectory 'runtime\node\node.exe'
        $readyMarker = Join-Path $installDirectory 'runtime\node\node-version.ready'
        if (-not (Test-Path -LiteralPath $node -PathType Leaf) -or -not (Test-Path -LiteralPath $readyMarker -PathType Leaf)) {
            throw 'The first install did not install the private Node runtime and its version marker.'
        }
        $runtime = & $node -p 'process.version + " " + process.arch'
        if ($LASTEXITCODE -ne 0 -or $runtime -ne 'v24.23.0 x64') { throw "Unexpected installed Node runtime: $runtime" }
        [IO.File]::SetLastWriteTimeUtc($node, [DateTime]::UtcNow.AddDays(-5))
        $nodeWriteTime = (Get-Item -LiteralPath $node).LastWriteTimeUtc
    }

    if ($TestInstalledFirstRun) {
        Set-Content -LiteralPath (Join-Path $localFixtureDirectory 'fixture-data.txt') -Value 'installed synthetic only'
        Invoke-InstalledFirstRun
        $initialSettings = Get-Content -LiteralPath $downloadSettingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $initialFolder = [IO.File]::ReadAllText((Join-Path $localFixtureDirectory 'fixture-default-folder.txt'))
        if ([string]::IsNullOrEmpty($initialFolder)) {
            if ([Environment]::GetFolderPath([Environment+SpecialFolder]::MyMusic, [Environment+SpecialFolderOption]::DoNotVerify)) {
                throw 'The installed app did not pass the resolved Music folder to the worker.'
            }
            $initialFolder = Join-Path $localFixtureDirectory 'Music'
        }
        if ($initialSettings.parentFolder -ne $initialFolder) {
            throw 'The installed app did not persist the default Music folder.'
        }
        Write-Output 'PASS: an empty data folder picked and persisted the Windows Music default.'

        $settings = @{ version = 1; parentFolder = (Split-Path -Parent $musicFixtureDirectory); parallelDownloads = 7 }
        [IO.File]::WriteAllText($downloadSettingsPath, ($settings | ConvertTo-Json -Compress))
        $downloadSettingsHash = (Get-FileHash -LiteralPath $downloadSettingsPath).Hash
        $connectionHash = (Get-FileHash -LiteralPath $connectionFixturePath).Hash
    }

    [IO.File]::SetLastWriteTimeUtc($installedExe, [DateTime]::UtcNow.AddDays(-4))
    $previousAppWriteTime = (Get-Item -LiteralPath $installedExe).LastWriteTimeUtc
    Invoke-Setup -Installer $upgradeSetup -AdditionalArguments @('/TASKS=desktopicon') -LogName 'upgrade-with-desktop-shortcut.log'
    if ($CleanMachine) {
        $null = Assert-PrerequisitePlan -LogName 'upgrade-with-desktop-shortcut.log' -Expected 'DotNet=0 WindowsApp=0 VCRedist=0 Node=0'
        Write-Output 'PASS: production setup reused all installed prerequisites.'
    }
    if ($UpgradeSetupPath -and (Get-Item -LiteralPath $installedExe).LastWriteTimeUtc -eq $previousAppWriteTime) {
        throw 'The higher-version installer did not replace the application executable.'
    }
    if ($TestInstalledFirstRun) {
        if ((Get-FileHash -LiteralPath $connectionFixturePath).Hash -ne $connectionHash -or
            (Get-FileHash -LiteralPath $downloadSettingsPath).Hash -ne $downloadSettingsHash) {
            throw 'Upgrading changed the saved connection or download settings.'
        }
        Invoke-InstalledFirstRun -VerifySavedSettings
    }
    if (-not (Test-Path -LiteralPath $desktopLink)) { throw 'The optional desktop shortcut task did not create the desktop icon.' }
    $entries = @(Get-SpotifySeekEntries)
    if ($entries.Count -ne 1) { throw "An in-place upgrade created duplicate Add/Remove Programs entries ($($entries.Count))." }
    if ([version]$entries[0].Properties.DisplayVersion -ne $upgradeVersion) {
        throw 'The Add/Remove Programs entry did not register the expected installer version.'
    }
    if ($ExpectPrivateNode -and (Get-Item -LiteralPath $node).LastWriteTimeUtc -ne $nodeWriteTime) {
        throw 'The in-place upgrade did not reuse the installed Node runtime.'
    }
    if ($rejectedSetup) {
        [IO.File]::SetLastWriteTimeUtc($installedExe, [DateTime]::UtcNow.AddDays(-10))
        $before = @(Get-InstalledFingerprint)
        Test-RuntimeRejected -LogName 'upgrade-checksum-rejection.log'
        if (Compare-Object $before @(Get-InstalledFingerprint) -CaseSensitive) {
            throw 'The rejected upgrade changed an installed file, a shortcut, the uninstall entry, or a user fixture.'
        }
        if ($ExpectPrivateNode) {
            $runtime = & $node -p 'process.version + " " + process.arch'
            if ($LASTEXITCODE -ne 0 -or $runtime -ne 'v24.23.0 x64') { throw 'The prior private runtime failed after the rejected upgrade.' }
        }
        & (Join-Path $PSScriptRoot '..\ui\NativeShellSmoke.ps1') -ExecutablePath $installedExe
        Write-Output 'PASS: a checksum mismatch stopped a fresh install and preserved the prior upgrade files, shortcuts, registration and user fixtures.'
    }
    if ($ExpectPrivateNode) {
        [IO.File]::WriteAllText($readyMarker, '24.0.0')
        Invoke-Setup -Installer $upgradeSetup -AdditionalArguments @('/TASKS=desktopicon') -LogName 'upgrade-refresh-private-node.log'
        if ((Get-Content -LiteralPath $readyMarker -Raw) -ne '24.23.0' -or
            (Get-Item -LiteralPath $node).LastWriteTimeUtc -eq $nodeWriteTime) {
            throw 'Setup did not replace the installed executable and refresh the older runtime marker.'
        }
        $runtime = & $node -p 'process.version + " " + process.arch'
        if ($LASTEXITCODE -ne 0 -or $runtime -ne 'v24.23.0 x64') { throw "Unexpected replacement Node runtime: $runtime" }
    }

    if (-not (Invoke-Uninstall)) { throw 'The SpotifySeek uninstaller failed.' }
    $uninstallSucceeded = $true
    if (Test-Path -LiteralPath (Join-Path $installDirectory 'SpotifySeek.Native.exe')) { throw 'The app executable remains after uninstall.' }
    if ($ExpectPrivateNode -and (Test-Path -LiteralPath $node)) { throw 'The private Node runtime remains after uninstall.' }
    if (Test-Path -LiteralPath $startMenuLink) { throw 'The Start Menu shortcut remains after uninstall.' }
    if (Test-Path -LiteralPath $desktopLink) { throw 'The desktop shortcut remains after uninstall.' }
    if (@(Get-SpotifySeekEntries).Count -ne 0) { throw 'The Add/Remove Programs entry remains after uninstall.' }
    if ((Get-FileHash -LiteralPath $dataFixturePath -Algorithm SHA256).Hash -ne $dataFixtureHash) { throw 'The synthetic persistent-state fixture changed during install or uninstall.' }
    if ((Get-FileHash -LiteralPath $musicFixturePath -Algorithm SHA256).Hash -ne $musicFixtureHash) { throw 'The synthetic music fixture changed during install or uninstall.' }

    if ($TestInstalledFirstRun) {
        if ((Get-FileHash -LiteralPath $connectionFixturePath).Hash -ne $connectionHash -or
            (Get-FileHash -LiteralPath $downloadSettingsPath).Hash -ne $downloadSettingsHash) {
            throw 'Uninstall changed the saved connection or download settings.'
        }
        Write-Output 'PASS: upgrade and uninstall preserved the encrypted connection settings and saved download options byte for byte.'
    }

    $upgradeResult = if ($UpgradeSetupPath) { "upgrade from $version to $upgradeVersion" } else { 'in-place reinstall' }
    Write-Output "PASS: per-user install, Start Menu, optional desktop shortcut, $upgradeResult, Add/Remove Programs cleanup and preserved state/music fixtures."
    if ($ExpectPrivateNode) { Write-Output 'PASS: setup downloaded the pinned x64 Node runtime, reused a current runtime, replaced one marked older, and removed it on uninstall.' }
}
finally {
    if ($installAttempted -and -not $uninstallSucceeded) {
        if (Invoke-Uninstall) {
            $uninstallSucceeded = $true
        }
        else {
            Write-Warning "The smoke-test installation could not be automatically removed. Its test-only folder remains at $installDirectory."
        }
    }
    if ($uninstallSucceeded) {
        $safeRunRoot = Assert-InSmokeRoot -Path $runRoot
        if (Test-Path -LiteralPath $safeRunRoot) { Remove-Item -LiteralPath $safeRunRoot -Recurse -Force }
    }
    if (Test-Path -LiteralPath $localFixtureDirectory) {
        $expectedParent = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'SpotifySeekInstallerSmoke')).TrimEnd('\') + '\'
        $actualFixture = [IO.Path]::GetFullPath($localFixtureDirectory)
        if (-not $actualFixture.StartsWith($expectedParent, [StringComparison]::OrdinalIgnoreCase)) { throw 'Refusing to remove a preservation fixture outside its test-only folder.' }
        Remove-Item -LiteralPath $actualFixture -Recurse -Force
    }
}
