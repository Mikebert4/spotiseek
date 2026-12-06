[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ExecutablePath,
    [Parameter(Mandatory)][string]$WorkerRuntime,
    [switch]$CrashRecovery,
    [switch]$LongBatch,
    [switch]$NativeMatchDecisions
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

if ($CrashRecovery -and ($NativeMatchDecisions -or $LongBatch)) {
    throw '-CrashRecovery runs a separate fixture.'
}

function Wait-FixtureCondition {
    param([scriptblock]$Check, [string]$Failure, [int]$Seconds = 20)
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($Seconds)
    do {
        if (& $Check) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw $Failure
}

function Start-FixtureWindow {
    param([string]$State)
    $arguments = @('--smoke-test-supervised-worker', ('"--fixture-worker={0}"' -f $runtime), ('"--data-directory={0}"' -f $State))
    if ($LongBatch) { $arguments += '--fixture-long-batch' }
    if (-not $NativeMatchDecisions) { $arguments += '--legacy-match-decisions' }
    Start-Process -FilePath $exe -ArgumentList $arguments -WorkingDirectory (Split-Path -Parent $exe) -PassThru
}

function Wait-LongBatchComplete {
    Wait-FixtureCondition {
        $app.Refresh()
        if ($app.HasExited) { throw 'The window exited during the synthetic long batch.' }
        if ($app.MainWindowHandle -eq [IntPtr]::Zero) { return $false }
        $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
        $statusId = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'PlaylistLoadStatus')
        $status = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $statusId)
        return $null -ne $status -and $status.Current.Name -eq 'Batch completed: 256 of 256 songs processed.'
    } 'The native window did not report completion of the 256-track fixture.' -Seconds 60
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
    if ($NativeMatchDecisions -and -not $LongBatch) {
        Wait-FixtureCondition {
            $app.Refresh()
            if ($app.HasExited) { throw 'The native decision window exited during the batch.' }
            if ($app.MainWindowHandle -eq [IntPtr]::Zero) { return $false }
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $text = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
            foreach ($element in $text) {
                if ($element.Current.Name -like '*Waiting for Soulseek to reconnect safely*') { return $true }
            }
            return $false
        } 'The native window did not display its queued match decision.'
        $completedSong = @(Get-ChildItem -LiteralPath $data -Recurse -File -Filter 'LUC* - Superstar.mp3')
        if ($completedSong.Count -ne 1) { throw 'The C# match decision did not result in exactly one completed track.' }
        $keptHash = (Get-FileHash -LiteralPath $completedSong[0].FullName).Hash
        if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(15000) -or -not $worker.WaitForExit(3000)) {
            throw 'Red X failed to close the native decision pump and worker.'
        }
        if ((Get-Content -LiteralPath (Join-Path $data 'fixture-shutdown.txt')) -ne 'cancelled') {
            throw 'Red X did not cancel the waiting native match decision.'
        }
        if ((Get-FileHash -LiteralPath $completedSong[0].FullName).Hash -ne $keptHash -or
            @(Get-ChildItem -LiteralPath $data -Recurse -Force -File -Filter '*.partial').Count -ne 0 -or
            (Select-String -LiteralPath (Join-Path $data 'queries.jsonl') -SimpleMatch 'Queued fixture Cancel me' -Quiet)) {
            throw 'Closing changed a completed file or started work for the cancelled track.'
        }
        Write-Output 'PASS: WinUI drove the C# match decision and peer retry, then red X stopped a queued decision and preserved the completed file.'
        return
    }
    if ($LongBatch) {
        Wait-LongBatchComplete
        $songs = @(Get-ChildItem -LiteralPath $data -Recurse -File -Filter '*.mp3')
        if ($songs.Count -ne 256) { throw "Expected 256 completed fixture songs, found $($songs.Count)." }
        if (@(Get-ChildItem -LiteralPath $data -Recurse -Force -File -Filter '*.partial').Count -ne 0) {
            throw 'The completed batch left partial files behind.'
        }
        if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(15000) -or -not $worker.WaitForExit(3000)) {
            throw 'The completed batch window did not close its worker.'
        }
        if ($NativeMatchDecisions) {
            $queryLog = Join-Path $data 'queries.jsonl'
            $transferLog = Join-Path $data 'transfers.jsonl'
            $queries = @(Get-Content -LiteralPath $queryLog)
            $transfers = @(Get-Content -LiteralPath $transferLog)
            if ($queries.Count -ne 256 -or $transfers.Count -ne 256) {
                throw "Expected one exact query and transfer per track, found $($queries.Count) queries and $($transfers.Count) transfers."
            }
            $counts = @(Get-Content -LiteralPath (Join-Path $data 'transfer-concurrency.jsonl') | ForEach-Object { [int]$_ })
            $peak = ($counts | Measure-Object -Maximum).Maximum
            $decisionPeak = [int](Get-Content -LiteralPath (Join-Path $data 'decision-peak.txt'))
            if ($decisionPeak -ne 20 -or $counts.Count -ne 512 -or $counts[-1] -ne 0 -or $peak -lt 12 -or $peak -gt 20) {
                throw "The fixture did not exercise sustained concurrency within 20 slots. Peaks were $decisionPeak decisions and $peak transfers."
            }
            $history = Get-Content -LiteralPath (Join-Path $data 'download-history.json') -Raw | ConvertFrom-Json
            $songFolder = Join-Path $data 'Fixture playlist [fixture]'
            if ($history.version -ne 1 -or @($history.tracks.PSObject.Properties).Count -ne 256) {
                throw 'The batch did not record all tracks in the existing history format.'
            }
            for ($i = 1; $i -le 256; $i++) {
                $expectedName = "Fixture $i - Song.mp3"
                $filename = Join-Path $songFolder $expectedName
                $content = [IO.File]::ReadAllBytes($filename)
                $entries = @($history.tracks."spotify:track:fixture$i|.mp3")
                if ($content.Length -ne 48 -or @($content | Where-Object { $_ -ne ($i % 256) }).Count -or
                    $entries.Count -ne 1 -or $entries[0].path -ne $filename -or
                    $entries[0].source.file -ne "Library\$expectedName") {
                    throw "The exact match and persisted file disagreed for fixture track $i."
                }
            }
            $queryHash = (Get-FileHash -LiteralPath $queryLog).Hash
            $transferHash = (Get-FileHash -LiteralPath $transferLog).Hash
            $fileTimes = @{}
            foreach ($song in $songs) { $fileTimes[$song.FullName] = $song.LastWriteTimeUtc }
            $initialWorker = $worker.Id
            $app.Dispose()
            $worker.Dispose()
            $worker = $null
            $app = Start-FixtureWindow $data
            Wait-FixtureCondition {
                $fixturePid = Get-Content -LiteralPath $pidPath
                $fixturePid -match '^[1-9][0-9]*$' -and [int]$fixturePid -ne $initialWorker
            } 'The second synthetic run could not start a fresh worker.'
            $worker = Get-Process -Id ([int](Get-Content -LiteralPath $pidPath))
            Wait-LongBatchComplete
            if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(15000) -or -not $worker.WaitForExit(3000)) {
                throw 'The second batch window did not close its worker.'
            }
            if ((Get-FileHash -LiteralPath $queryLog).Hash -ne $queryHash -or
                (Get-FileHash -LiteralPath $transferLog).Hash -ne $transferHash) {
                throw 'A second run searched for or transferred an existing song.'
            }
            $reusedSongs = @(Get-ChildItem -LiteralPath $data -Recurse -File -Filter '*.mp3')
            if ($reusedSongs.Count -ne 256 -or @($reusedSongs | Where-Object { $_.LastWriteTimeUtc -ne $fileTimes[$_.FullName] }).Count) {
                throw 'The second batch changed one or more completed files.'
            }
            Write-Output "PASS: 256 C# decisions completed with up to $peak simultaneous transfers. The restarted batch reused all files without a query or transfer."
            return
        }
        Write-Output 'PASS: a 256-song batch completed through the native window; every output was present and closing stopped the worker.'
        return
    }
    Wait-FixtureCondition {
        @(Get-ChildItem -LiteralPath $data -Recurse -File -Filter 'Complete - Song.mp3').Count -eq 1 -and
        @(Get-ChildItem -LiteralPath $data -Recurse -Force -File -Filter '*.partial').Count -eq 1
    } 'The synthetic batch did not complete the first track and start the second.'
    $completed = @(Get-ChildItem -LiteralPath $data -Recurse -File -Filter 'Complete - Song.mp3')
    if ($completed.Count -ne 1) { throw 'The first synthetic song did not complete.' }
    $keptHash = (Get-FileHash -LiteralPath $completed[0].FullName).Hash

    if ($CrashRecovery) {
        $firstWorkerId = $worker.Id
        $abandoned = @(Get-ChildItem -LiteralPath $data -Recurse -Force -File -Filter '*.partial')[0]
        $app.Kill()
        if (-not $app.WaitForExit(5000) -or -not $worker.WaitForExit(5000)) {
            throw 'The abrupt app exit left its worker running.'
        }
        $app.Dispose()
        $app = $null
        $worker.Dispose()
        $worker = $null

        $app = Start-FixtureWindow (Join-Path $data '.')
        Wait-FixtureCondition {
            $fixturePid = Get-Content -LiteralPath $pidPath
            $fixturePid -match '^[1-9][0-9]*$' -and [int]$fixturePid -ne $firstWorkerId
        } 'Restart could not acquire the data folder after an abrupt exit.'
        $worker = Get-Process -Id ([int](Get-Content -LiteralPath $pidPath))
        Wait-FixtureCondition {
            @(Get-ChildItem -LiteralPath $data -Recurse -Force -File -Filter '*.partial' |
                Where-Object { $_.FullName -ne $abandoned.FullName }).Count -eq 1
        } 'The restarted worker did not begin a new transfer.'
        $app.Refresh()
        if (-not $app.CloseMainWindow() -or -not $app.WaitForExit(15000) -or -not $worker.WaitForExit(3000)) {
            throw 'The restarted window did not close its worker.'
        }
        if ((Get-Content -LiteralPath (Join-Path $data 'fixture-shutdown.txt')) -ne 'cancelled') {
            throw 'The restarted worker did not complete graceful cancellation.'
        }
        if ((Get-FileHash -LiteralPath $completed[0].FullName).Hash -ne $keptHash) {
            throw 'Crash recovery changed the completed fixture file.'
        }
        $remaining = @(Get-ChildItem -LiteralPath $data -Recurse -Force -File -Filter '*.partial')
        if ($remaining.Count -ne 0) {
            throw 'A registered partial remained after restart and normal close.'
        }
        Write-Output 'PASS: abrupt exit killed the worker, restart reused the same state folder and cleaned the registered partial, and the complete song was preserved.'
        return
    }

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
