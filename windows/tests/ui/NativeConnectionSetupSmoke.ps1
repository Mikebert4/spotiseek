[CmdletBinding(DefaultParameterSetName = 'Debug')]
param(
    [Parameter(Mandatory)][string]$ExecutablePath,
    [Parameter(Mandatory, ParameterSetName = 'Debug')][string]$WorkerRuntime,
    [Parameter(Mandatory, ParameterSetName = 'Prompt')][switch]$PromptOnly,
    [Parameter(Mandatory, ParameterSetName = 'Installed')][string]$InstalledDataDirectory,
    [Parameter(ParameterSetName = 'Installed')][switch]$VerifySavedSettings
)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $ExecutablePath).Path
$installed = $PSCmdlet.ParameterSetName -eq 'Installed'
if ($WorkerRuntime) { $runtime = (Resolve-Path -LiteralPath $WorkerRuntime).Path }
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
$root = if ($installed) {
    (Resolve-Path -LiteralPath $InstalledDataDirectory).Path
} else {
    [IO.Path]::GetFullPath((Join-Path $temp ('spotifyseek-setup-smoke-' + [Guid]::NewGuid().ToString('N'))))
}
if ($installed) {
    $installRoot = Split-Path -Parent $exe
    $installedNode = Join-Path $installRoot 'runtime/node/node.exe'
    $offlineWorker = Join-Path $PSScriptRoot '../../worker/runtime/test/fixtures/installed-offline-worker.cjs'
    $installedWorker = Join-Path $installRoot 'worker/runtime/soulseek-worker.js'
    if ((Get-Content -LiteralPath (Join-Path $root 'fixture-data.txt') -Raw).Trim() -ne 'installed synthetic only' -or
        -not (Test-Path -LiteralPath $installedNode -PathType Leaf) -or
        (Get-FileHash -LiteralPath $offlineWorker).Hash -ne (Get-FileHash -LiteralPath $installedWorker).Hash -or
        (Test-Path -LiteralPath (Join-Path $root 'spotify-token.dat')) -or
        (Test-Path -LiteralPath (Join-Path $root 'settings.xml'))) {
        throw 'Installed first-run smoke requires isolated synthetic data and the offline worker fixture.'
    }
}
$settings = Join-Path $root 'native-connection.dat'
$pidPath = Join-Path $root 'fixture-worker.pid'
$settingsSeenByWorker = Join-Path $root 'fixture-worker-settings.txt'
$shutdown = Join-Path $root 'fixture-shutdown.txt'
$app = $null
$worker = $null

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms

function Wait-Condition {
    param([scriptblock]$Check, [string]$Failure)
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(15)
    do {
        $result = & $Check
        if ($result) { return $result }
        Start-Sleep -Milliseconds 100
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw $Failure
}

function Start-SetupWindow {
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = Split-Path -Parent $exe
    $start.Arguments = '"--data-directory={0}"' -f $root
    if ($WorkerRuntime) { $start.Arguments += ' --smoke-test-connection-setup "--fixture-worker={0}"' -f $runtime }
    $start.EnvironmentVariables['USERPROFILE'] = $root
    $start.EnvironmentVariables['HOME'] = $root
    if ($installed) {
        foreach ($name in 'APPDATA', 'LOCALAPPDATA', 'TEMP', 'TMP') {
            $start.EnvironmentVariables[$name] = $root
        }
    }
    [Diagnostics.Process]::Start($start)
}

function Find-Element {
    param([string]$Id, [string]$Name)
    $app.Refresh()
    if ($app.HasExited) { throw 'The first-run window exited early.' }
    if ($app.MainWindowHandle -eq [IntPtr]::Zero) { return }
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    $property = [System.Windows.Automation.AutomationElement]::AutomationIdProperty
    if ($Id) { $value = $Id } else {
        $property = [System.Windows.Automation.AutomationElement]::NameProperty
        $value = $Name
    }
    $condition = [System.Windows.Automation.PropertyCondition]::new($property, $value)
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Wait-Element {
    param([string]$Id, [string]$Name)
    Wait-Condition {
        $element = Find-Element -Id $Id -Name $Name
        if ($element -and -not $element.Current.IsOffscreen) { return $element }
    } "The first-run control '$Id$Name' did not appear."
}

function Invoke-Button {
    param([string]$Id, [string]$Name)
    $button = Wait-Element -Id $Id -Name $Name
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Set-Field {
    param([string]$Id, [string]$Text)
    $field = Wait-Element -Id $Id
    $field.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Text)
}

function Wait-Status {
    param([string]$Id, [string]$Name)
    Wait-Condition {
        $element = Find-Element -Id $Id
        $element -and $element.Current.Name -eq $Name
    } "The first-run window did not report '$Name'." | Out-Null
}

function Get-ReadyWorker {
    param([string]$ExpectedAccount)
    Wait-Status 'WorkerStateStatus' 'Download engine: ready'
    Wait-Condition { Test-Path -LiteralPath $pidPath -PathType Leaf } 'The smoke worker did not write its process ID.' | Out-Null
    if (-not (Test-Path -LiteralPath $settings) -or (Get-Content -LiteralPath $settingsSeenByWorker) -ne $ExpectedAccount) {
        throw 'The worker did not use the saved synthetic credentials.'
    }
    $process = Get-Process -Id ([int](Get-Content -LiteralPath $pidPath))
    $null = $process.Handle
    if ($installed) {
        $child = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId = $($process.Id)"
        if ($child.ParentProcessId -ne $app.Id -or
            -not [string]::Equals($process.MainModule.FileName, $installedNode, [StringComparison]::OrdinalIgnoreCase)) {
            $process.Dispose()
            throw 'The installed app did not launch its own Node runtime.'
        }
        if (Get-NetTCPConnection -OwningProcess $process.Id -ErrorAction SilentlyContinue) {
            $process.Dispose()
            throw 'The offline installed worker opened a TCP connection.'
        }
        $savedDownloadSettings = Get-Content -LiteralPath (Join-Path $root 'download-settings.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        Wait-Status 'DownloadParentFolder' $savedDownloadSettings.parentFolder
    }
    return $process
}

function Stop-SetupWindow {
    if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(15000) -or -not $worker.WaitForExit(3000)) {
        throw 'Closing the native window did not stop the synthetic worker.'
    }
    if ($installed) {
        if ($worker.ExitCode -ne 0 -or $app.ExitCode -ne 0) { throw 'The installed app or private Node worker exited unsuccessfully.' }
    } elseif ((Get-Content -LiteralPath $shutdown) -ne 'no job') {
        throw 'Expected clean shutdown of the idle synthetic worker.'
    }
}

try {
    if (-not $installed) {
        New-Item -ItemType Directory -Path $root | Out-Null
        Set-Content -LiteralPath (Join-Path $root 'fixture-data.txt') -Value 'synthetic only'
    }
    $app = Start-SetupWindow
    if ($VerifySavedSettings) {
        $worker = Get-ReadyWorker 'updated'
        Stop-SetupWindow
        Remove-Item -LiteralPath $pidPath
        'PASS: upgraded app loaded the saved settings, launched its private Node and closed cleanly.'
        return
    }
    Wait-Status 'WorkerStateStatus' 'Download engine: needs setup'
    Invoke-Button -Id 'ConnectionSettingsButton'
    Invoke-Button -Name 'Save and start'
    Wait-Status 'ConnectionSettingsValidation' 'Enter a Spotify Client ID.'
    Invoke-Button -Name 'Cancel'
    Wait-Condition { -not (Find-Element -Id 'ConnectionSpotifyClientId') } 'Cancel did not close first-run setup.' | Out-Null
    if ((Test-Path -LiteralPath $settings) -or (Test-Path -LiteralPath $pidPath)) {
        throw 'Cancelling setup saved settings or started the worker.'
    }

    if ($PromptOnly) {
        if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(15000)) { throw 'The first-run window did not exit.' }
        'PASS: published app shows first-run setup, validates empty input, and closes after Cancel.'
        return
    }

    Invoke-Button -Id 'ConnectionSettingsButton'
    Set-Field 'ConnectionSpotifyClientId' 'fixture-spotify-client'
    Set-Field 'ConnectionSoulseekUser' 'fixture-user'
    $password = Wait-Element -Id 'ConnectionSoulseekPassword'
    if (-not $password.Current.IsPassword) { throw 'Soulseek password is exposed as an ordinary field.' }
    $pattern = $null
    if ($password.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) {
        $pattern.SetValue('fixture-password')
    } else {
        $password.SetFocus()
        Wait-Condition { $password.Current.HasKeyboardFocus } 'The masked password field could not receive input.' | Out-Null
        [System.Windows.Forms.SendKeys]::SendWait('fixture-password')
    }
    Invoke-Button -Name 'Save and start'
    $worker = Get-ReadyWorker 'original'

    Invoke-Button -Id 'ConnectionSettingsButton'
    Set-Field 'ConnectionSoulseekUser' 'fixture-updated'
    Invoke-Button -Name 'Save for next launch'
    Wait-Condition {
        $message = Find-Element -Id 'ConnectionSettingsStatus'
        $message -and $message.Current.Name.StartsWith('Connection settings saved.')
    } 'The window did not acknowledge the saved change.' | Out-Null
    $worker.Refresh()
    if ($worker.HasExited -or [int](Get-Content -LiteralPath $pidPath) -ne $worker.Id -or
        (Get-Content -LiteralPath $settingsSeenByWorker) -ne 'original') {
        throw 'Editing credentials restarted the live worker.'
    }
    Stop-SetupWindow
    Remove-Item -LiteralPath $pidPath
    if (-not $installed) { Remove-Item -LiteralPath $shutdown }
    $worker.Dispose()
    $worker = $null
    $app.Dispose()
    $app = $null

    $app = Start-SetupWindow
    $worker = Get-ReadyWorker 'updated'
    Stop-SetupWindow
    Remove-Item -LiteralPath $pidPath
    if ($installed) {
        'PASS: installed first-run setup and restart used the private Node runtime and preserved encrypted settings.'
        return
    }
    $app.Dispose()
    $app = $null
    Set-Content -LiteralPath $settings -Value 'synthetic corrupt data'
    $before = (Get-FileHash -LiteralPath $settings).Hash
    $app = Start-SetupWindow
    Wait-Status 'WorkerStateStatus' 'Download engine: needs setup'
    Invoke-Button -Id 'ConnectionSettingsButton'
    $null = Wait-Element -Id 'ConnectionSpotifyClientId'
    if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(15000)) {
        throw 'Closing the window while the recovery dialog was open did not exit.'
    }
    if ((Get-FileHash -LiteralPath $settings).Hash -ne $before -or (Test-Path -LiteralPath $pidPath)) {
        throw 'Reading a corrupt settings file changed it or started a worker.'
    }
    'PASS: native setup, cancellation, masked password, worker startup, deferred edits, corrupt-settings recovery and red-X shutdown.'
}
finally {
    if ($app) {
        if (-not $app.HasExited) {
            $null = $app.CloseMainWindow()
            if (-not $app.WaitForExit(8000)) { $app.Kill(); $app.WaitForExit() }
        }
        $app.Dispose()
    }
    if ($worker) { $worker.Dispose() }
    if (-not $installed -and $root.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path -Leaf $root).StartsWith('spotifyseek-setup-smoke-') -and (Test-Path -LiteralPath $root)) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
