[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ExecutablePath,
    [Parameter(Mandatory)][string]$WorkerRuntime
)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $ExecutablePath).Path
$runtime = (Resolve-Path -LiteralPath $WorkerRuntime).Path
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
$root = [IO.Path]::GetFullPath((Join-Path $temp ('spotifyseek-worker-smoke-' + [Guid]::NewGuid().ToString('N'))))
$data = Join-Path $root 'state'
$app = $null
$secondApp = $null
$worker = $null

function Wait-FixtureCondition {
    param([scriptblock]$Check, [string]$Failure)
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(20)
    do {
        if (& $Check) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw $Failure
}

function Start-FixtureWindow {
    param([string]$State)
    $arguments = @('--smoke-test-supervised-worker', ('"--fixture-worker={0}"' -f $runtime), ('"--data-directory={0}"' -f $State))
    Start-Process -FilePath $exe -ArgumentList $arguments -WorkingDirectory (Split-Path -Parent $exe) -PassThru
}

try {
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    New-Item -ItemType Directory -Path $data | Out-Null
    Set-Content -LiteralPath (Join-Path $data 'fixture-data.txt') -Value 'synthetic only'
    $app = Start-FixtureWindow $data
    $pidPath = Join-Path $data 'fixture-worker.pid'
    Wait-FixtureCondition { Test-Path -LiteralPath $pidPath } 'The native window did not launch the synthetic worker.'
    $worker = Get-Process -Id ([int](Get-Content -LiteralPath $pidPath))
    Wait-FixtureCondition {
        @(Get-ChildItem -LiteralPath $data -Recurse -File -Filter 'Complete - Song.mp3').Count -eq 1 -and
        @(Get-ChildItem -LiteralPath $data -Recurse -Force -File -Filter '*.partial').Count -eq 1
    } 'The synthetic batch did not complete the first track and start the second.'
    $completed = @(Get-ChildItem -LiteralPath $data -Recurse -File -Filter 'Complete - Song.mp3')
    if ($completed.Count -ne 1) { throw 'The first synthetic song did not complete.' }
    $keptHash = (Get-FileHash -LiteralPath $completed[0].FullName).Hash

    $secondApp = Start-FixtureWindow (Join-Path $data '.')
    Wait-FixtureCondition {
        $secondApp.Refresh()
        if ($secondApp.HasExited) { throw 'The second window exited before showing the data-folder conflict.' }
        if ($secondApp.MainWindowHandle -eq [IntPtr]::Zero) { return $false }
        $window = [System.Windows.Automation.AutomationElement]::FromHandle($secondApp.MainWindowHandle)
        $text = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($element in $text) {
            if ($element.Current.Name -like '*Another SpotifySeek window is using this data folder*') { return $true }
        }
        return $false
    } 'A second window using the same folder was not rejected.'
    if ([int](Get-Content -LiteralPath $pidPath) -ne $worker.Id) { throw 'The second window launched another worker.' }
    if (-not $secondApp.CloseMainWindow() -or -not $secondApp.WaitForExit(10000)) { throw 'The second window did not close.' }

    $app.Refresh()
    if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(15000)) { throw 'The main window did not close.' }
    if (-not $worker.WaitForExit(3000)) { throw 'The supervised Node process survived window close.' }
    if ((Get-Content -LiteralPath (Join-Path $data 'fixture-shutdown.txt')) -ne 'cancelled') {
        throw 'The worker did not complete graceful cancellation.'
    }
    if (@(Get-ChildItem -LiteralPath $data -Recurse -Force -File -Filter '*.partial').Count -ne 0) { throw 'A partial transfer remained.' }
    if ((Get-FileHash -LiteralPath $completed[0].FullName).Hash -ne $keptHash) { throw 'The completed fixture file changed.' }
    $lease = [IO.File]::Open((Join-Path $data 'native-worker.lock'), 'Open', 'ReadWrite', 'None')
    $lease.Dispose()
    Write-Output 'PASS: one native owner, synthetic batch cancellation on window close, worker exit, partial cleanup and completed file preserved.'
}
finally {
    foreach ($fixtureProcess in @($secondApp, $app, $worker)) {
        if ($null -ne $fixtureProcess) {
            $fixtureProcess.Refresh()
            if (-not $fixtureProcess.HasExited) {
                $fixtureProcess.Kill()
                [void]$fixtureProcess.WaitForExit(5000)
            }
            $fixtureProcess.Dispose()
        }
    }
    if ($root.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($root).StartsWith('spotifyseek-worker-smoke-') -and
        (Test-Path -LiteralPath $root)) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
