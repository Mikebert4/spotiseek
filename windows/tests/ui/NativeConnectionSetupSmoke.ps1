[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ExecutablePath,
    [string]$WorkerRuntime,
    [switch]$PromptOnly
)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $ExecutablePath).Path
if (-not $PromptOnly) {
    if (-not $WorkerRuntime) { throw 'Full first-run smoke requires a synthetic worker runtime.' }
    $runtime = (Resolve-Path -LiteralPath $WorkerRuntime).Path
}
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
$root = [IO.Path]::GetFullPath((Join-Path $temp ('spotifyseek-setup-smoke-' + [Guid]::NewGuid().ToString('N'))))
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
    $arguments = @(('"--data-directory={0}"' -f $root))
    if (-not $PromptOnly) { $arguments += @('--smoke-test-connection-setup', ('"--fixture-worker={0}"' -f $runtime)) }
    Start-Process -FilePath $exe -ArgumentList $arguments -WorkingDirectory (Split-Path -Parent $exe) -PassThru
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

function Stop-SetupWindow {
    if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(15000) -or -not $worker.WaitForExit(3000)) {
        throw 'Closing the native window did not stop the synthetic worker.'
    }
    if ((Get-Content -LiteralPath $shutdown) -ne 'no job') { throw 'Expected clean shutdown of the idle synthetic worker.' }
}

try {
    New-Item -ItemType Directory -Path $root | Out-Null
    Set-Content -LiteralPath (Join-Path $root 'fixture-data.txt') -Value 'synthetic only'
    $app = Start-SetupWindow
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
    Wait-Status 'WorkerStateStatus' 'Download engine: ready'
    if (-not (Test-Path -LiteralPath $settings) -or (Get-Content -LiteralPath $settingsSeenByWorker) -ne 'original') {
        throw 'First-run startup did not use the saved fixture credentials.'
    }
    $worker = Get-Process -Id ([int](Get-Content -LiteralPath $pidPath))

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
    Remove-Item -LiteralPath $pidPath, $shutdown
    $worker.Dispose()
    $worker = $null
    $app.Dispose()
    $app = $null

    $app = Start-SetupWindow
    Wait-Status 'WorkerStateStatus' 'Download engine: ready'
    $worker = Get-Process -Id ([int](Get-Content -LiteralPath $pidPath))
    if ((Get-Content -LiteralPath $settingsSeenByWorker) -ne 'updated') {
        throw 'The next launch did not use the updated username and saved password.'
    }
    Stop-SetupWindow
    Remove-Item -LiteralPath $pidPath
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
    if ($root.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path -Leaf $root).StartsWith('spotifyseek-setup-smoke-') -and (Test-Path -LiteralPath $root)) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
