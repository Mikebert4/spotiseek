[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$ExecutablePath,
    [ValidateRange(1, 120)]
    [int]$StartupTimeoutSeconds = 30,
    [ValidateRange(1, 60)]
    [int]$ShutdownTimeoutSeconds = 10,
    [switch]$Reviews,
    [switch]$Playlists,
    [switch]$SpotifySignIn,
    [switch]$InProcess
)

$ErrorActionPreference = 'Stop'
if (@($Reviews, $Playlists, $SpotifySignIn, $InProcess | Where-Object { $_ }).Count -gt 1) { throw 'Choose one specialised UI fixture per run.' }
$resolvedExecutable = (Resolve-Path -LiteralPath $ExecutablePath).Path
$process = $null
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('SpotifySeek-native-smoke-' + [Guid]::NewGuid().ToString('N'))
$testData = Join-Path $testRoot 'data'
$engineFixture = $null
$fixtureOutput = Join-Path $testRoot 'engine-fixture-out.txt'
$fixtureError = Join-Path $testRoot 'engine-fixture-error.txt'
New-Item -ItemType Directory -Path $testData -Force | Out-Null

function Wait-SmokeElement {
    param([string]$Name, [string]$AutomationId, [string]$NamePrefix, [string]$NameContaining, [switch]$Gone)
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($(if ($InProcess) { 20 } else { 8 }))
    do {
        if ($NamePrefix -or $NameContaining) {
            $elements = $window.FindAll(
                [System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.Condition]::TrueCondition)
            foreach ($element in $elements) {
                if (($NamePrefix -and $element.Current.Name.StartsWith($NamePrefix)) -or
                    ($NameContaining -and $element.Current.Name.Contains($NameContaining))) { return $element }
            }
        } else {
            $property = if ($AutomationId) {
                [System.Windows.Automation.AutomationElement]::AutomationIdProperty
            } else {
                [System.Windows.Automation.AutomationElement]::NameProperty
            }
            $value = if ($AutomationId) { $AutomationId } else { $Name }
            $condition = [System.Windows.Automation.PropertyCondition]::new($property, $value)
            $element = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
            if ($Gone -and $null -eq $element) { return }
            if (-not $Gone -and $null -ne $element) { return $element }
        }
        Start-Sleep -Milliseconds 100
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    if ($Reviews -or $Playlists -or $SpotifySignIn -or $InProcess) {
        $visibleNames = foreach ($element in $window.FindAll(
            [System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition)) {
            if ($element.Current.Name) { $element.Current.Name }
        }
        Write-Host ($visibleNames -join ' | ')
    }
    throw "Could not find the control '$Name$AutomationId$NamePrefix$NameContaining'."
}

function Invoke-SmokeButton {
    param([System.Windows.Automation.AutomationElement]$Element)
    $Element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Open-PlaylistPicker {
    $picker = Wait-SmokeElement -AutomationId 'PlaylistPicker'
    if (-not $picker.Current.IsEnabled) { throw 'The playlist picker is disabled.' }
    $expand = $picker.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($expand.Current.ExpandCollapseState -ne [System.Windows.Automation.ExpandCollapseState]::Expanded) { $expand.Expand() }
    return $expand
}

function Select-FixturePlaylist {
    param([string]$Name)
    $expand = Open-PlaylistPicker
    $item = Wait-SmokeElement -NameContaining $Name
    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    if ($expand.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Expanded) { $expand.Collapse() }
}

function Start-SmokeApp {
    param([string]$Data, [string[]]$AdditionalArguments = @())
    $arguments = @($mode, ('"--data-directory={0}"' -f $Data)) + $AdditionalArguments
    Start-Process -FilePath $resolvedExecutable -ArgumentList $arguments -WorkingDirectory (Split-Path -Parent $resolvedExecutable) -PassThru
}

function Wait-SmokeWindow {
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($StartupTimeoutSeconds)
    do {
        $process.Refresh()
        if ($process.HasExited) {
            throw "SpotifySeek exited during startup with code $($process.ExitCode)."
        }
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) { break }
        Start-Sleep -Milliseconds 200
    } while ([DateTimeOffset]::UtcNow -lt $deadline)

    if ($process.MainWindowHandle -eq [IntPtr]::Zero) {
        throw "SpotifySeek did not create a visible window within $StartupTimeoutSeconds seconds."
    }
    if ($process.MainWindowTitle -ne 'SpotifySeek') {
        throw "Unexpected window title '$($process.MainWindowTitle)'."
    }
    return [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
}

function Close-SmokeApp {
    if (-not $process.CloseMainWindow()) {
        throw 'Windows did not accept a close request for the native app window.'
    }
    if (-not $process.WaitForExit($ShutdownTimeoutSeconds * 1000)) {
        throw "SpotifySeek did not exit within $ShutdownTimeoutSeconds seconds after its window was closed."
    }
}

function Start-EngineFixture {
    $fixtureExe = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\bin\x64\Debug\net11.0\SpotifySeek.Native.Tests.exe')).Path
    Set-Content -LiteralPath (Join-Path $testData 'native-engine-fixture.txt') -Value 'synthetic only'
    $script:engineFixture = Start-Process -FilePath $fixtureExe -WindowStyle Hidden -PassThru -ArgumentList @(
        '--filter', 'FullyQualifiedName~DriveWinUiNativeEngineFixture', '--test-parameter', ('"WinUiEngineFixtureRoot={0}"' -f $testRoot)
    ) -RedirectStandardOutput $fixtureOutput -RedirectStandardError $fixtureError
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($StartupTimeoutSeconds)
    $portPath = Join-Path $testRoot 'engine-port.txt'
    do {
        if (Test-Path -LiteralPath $portPath) { return [int](Get-Content -LiteralPath $portPath) }
        if ($engineFixture.HasExited) { throw 'The scripted Soulseek server exited before publishing its port.' }
        Start-Sleep -Milliseconds 100
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw 'The scripted Soulseek server did not publish its port.'
}

function Get-SongRow {
    param([string]$Title)
    $titleElement = Wait-SmokeElement -Name $Title
    $rowCondition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::ListItem)
    $walker = [System.Windows.Automation.TreeWalker]::new($rowCondition)
    $row = $walker.Normalize($titleElement)
    if ($null -eq $row) { throw "Could not identify the row for '$Title'." }
    return $row
}

function Get-SongButton {
    param([string]$Title, [string]$Button)
    $nameCondition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, $Button)
    $control = (Get-SongRow $Title).FindFirst([System.Windows.Automation.TreeScope]::Descendants, $nameCondition)
    if ($null -eq $control) { throw "The row for '$Title' does not have a '$Button' control." }
    return $control
}

try {
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes

    $mode = if ($Reviews) { '--smoke-test-reviews' }
    elseif ($Playlists) { '--smoke-test-playlists' }
    elseif ($SpotifySignIn) { '--smoke-test-spotify-sign-in' }
    elseif ($InProcess) { '--smoke-test-in-process' }
    else { '--smoke-test-no-backend' }
    if ($Playlists -or $SpotifySignIn) {
        Set-Content -LiteralPath (Join-Path $testData 'spotify-approval-fixture.txt') -Value 'synthetic only'
    }
    $arguments = if ($InProcess) { @("--fixture-soulseek-port=$(Start-EngineFixture)") } else { @() }
    $process = Start-SmokeApp -Data $testData -AdditionalArguments $arguments
    $window = Wait-SmokeWindow
    $expectedStatus = if ($InProcess) { 'Download engine: native ready' } else { 'Download engine: smoke-test-only' }
    $null = Wait-SmokeElement -Name $expectedStatus
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty,
        'WorkerStateStatus')
    $status = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if ($null -eq $status) {
        throw 'The native shell ready status is missing from the UI Automation tree.'
    }
    if ($status.Current.Name -ne $expectedStatus) {
        throw "Unexpected download engine status '$($status.Current.Name)'."
    }

    foreach ($automationId in @('ChooseDownloadFolder', 'ParallelDownloadsPicker', 'FileTypePicker', 'ExistingActionPicker')) {
        $controlCondition = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty,
            $automationId)
        $control = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $controlCondition)
        if ($null -eq $control) {
            throw "The native settings control '$automationId' is missing from the UI Automation tree."
        }
        if (-not $InProcess -and $control.Current.IsEnabled) {
            throw "The no-backend smoke mode unexpectedly left '$automationId' enabled."
        }
    }

    if (-not $InProcess) {
        foreach ($automationId in @('NeedsCheckingHeader', 'NeedsCheckingList', 'ActivityList')) {
            $controlCondition = [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::AutomationIdProperty,
                $automationId)
            $control = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $controlCondition)
            if ($null -eq $control) {
                throw "The native review/activity control '$automationId' is missing from the UI Automation tree."
            }
        }
    }

    if ($InProcess) {
        Invoke-SmokeButton (Wait-SmokeElement -AutomationId 'ConnectSpotifyButton')
        $null = Wait-SmokeElement -Name 'Spotify connected. 3 playlists loaded.'
        Select-FixturePlaylist 'Liked Songs'
        $null = Wait-SmokeElement -Name 'Start download'
        Invoke-SmokeButton (Get-SongButton -Title 'Held fixture song' -Button 'Skip')
        $null = Wait-SmokeElement -Name 'Skipped songs (1)'
        $null = Wait-SmokeElement -Name "2 tracks checked against SpotifySeek's local history."
        Invoke-SmokeButton (Wait-SmokeElement -Name 'Start download')
        $null = Wait-SmokeElement -Name 'Batch completed: 2 of 2 songs processed.'

        $music = Join-Path $testData 'synthetic-music\Spotify Liked'
        $completed = Join-Path $music 'Fixture Artist - Ready fixture song.mp3'
        $held = Join-Path $music 'Fixture Artist - Held fixture song.mp3'
        if (([IO.File]::ReadAllBytes($completed) -join ',') -ne '3,4,8,9,15,16,23,42' -or
            (Test-Path -LiteralPath $held)) { throw 'The first batch did not download exactly the unskipped fixture file.' }

        Invoke-SmokeButton (Get-SongButton -Title 'Held fixture song' -Button 'Unskip')
        $null = Wait-SmokeElement -Name 'Skipped songs (1)' -Gone
        Invoke-SmokeButton (Wait-SmokeElement -Name 'Start download')
        $null = Wait-SmokeElement -Name 'Cancel download'
        $progressCondition = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::ProgressBar)
        $progress = (Get-SongRow 'Held fixture song').FindFirst(
            [System.Windows.Automation.TreeScope]::Descendants, $progressCondition)
        $range = $progress.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(20)
        do {
            $percent = $range.Current.Value
            if ($percent -eq 37) { break }
            if ($engineFixture.HasExited -or $process.HasExited) { throw 'A fixture process exited during transfer.' }
            Start-Sleep -Milliseconds 100
        } while ([DateTimeOffset]::UtcNow -lt $deadline)
        $partials = @(Get-ChildItem -LiteralPath $music -Force -File -Filter '*.partial')
        if ($percent -ne 37 -or $partials.Count -ne 1) { throw "The held row reported $percent percent and had $($partials.Count) partial files." }
        if (Get-CimInstance Win32_Process -Filter "ParentProcessId = $($process.Id) AND Name = 'node.exe'") {
            throw 'The in-process download unexpectedly launched Node.'
        }
        Close-SmokeApp
        if (-not $engineFixture.WaitForExit(5000) -or $engineFixture.ExitCode -ne 0) {
            throw 'The scripted server did not observe the app closing its transfer and session.'
        }
        if (Test-Path -LiteralPath $held) { throw 'Shutdown published an incomplete file.' }
        if (@(Get-ChildItem -LiteralPath $music -Force -File -Filter '*.partial').Count) { throw 'Shutdown left a partial file.' }
        if (([IO.File]::ReadAllBytes($completed) -join ',') -ne '3,4,8,9,15,16,23,42') { throw 'Shutdown changed the completed file.' }
        $lease = [IO.File]::Open((Join-Path $testData 'native-worker.lock'), 'Open', 'ReadWrite', 'None')
        $lease.Dispose()
        Write-Output 'PASS: WinUI loaded Liked Songs, skipped and restored a track, downloaded through the in-process engine, and closed a live transfer and its data lease without Node.'
        exit 0
    }

    if ($Reviews) {
        $null = Wait-SmokeElement -Name 'Needs checking (3)'
        Invoke-SmokeButton (Wait-SmokeElement -Name 'Review match')
        Invoke-SmokeButton (Wait-SmokeElement -Name 'Later')
        Wait-SmokeElement -Name 'Later' -Gone
        # Let the WinUI close animation finish before invoking the underlying button.
        Start-Sleep -Milliseconds 500
        $null = Wait-SmokeElement -Name 'Needs checking (3)'

        Invoke-SmokeButton (Wait-SmokeElement -Name 'Review match')
        Invoke-SmokeButton (Wait-SmokeElement -Name 'Download selected version')
        $null = Wait-SmokeElement -Name 'Needs checking (2)'
        $uploads = Wait-SmokeElement -AutomationId 'UploadStatusText'
        if ($uploads.Current.Name -notmatch '0 active.*0 allowed') { throw 'The upload status did not reflect the engine snapshot.' }
        $null = Wait-SmokeElement -Name 'Fixture action: approve approve'

        Invoke-SmokeButton (Wait-SmokeElement -Name 'Review match')
        Invoke-SmokeButton (Wait-SmokeElement -NamePrefix 'None look right')
        $null = Wait-SmokeElement -Name 'Needs checking (1)'
        $null = Wait-SmokeElement -Name 'Fixture action: reject reject'

        Invoke-SmokeButton (Wait-SmokeElement -Name 'Review match')
        $null = Wait-SmokeElement -Name 'Later'
    }

    if ($Playlists) {
        $null = Wait-SmokeElement -Name 'Spotify connected. 3 playlists loaded.'
        $expand = Open-PlaylistPicker
        $empty = Wait-SmokeElement -NamePrefix 'Empty playlist'
        $restricted = Wait-SmokeElement -NameContaining 'Metadata only'
        if ($empty.Current.Name -notlike '*0 items' -or $restricted.Current.Name -notlike '*items unavailable') {
            throw 'The picker did not distinguish an empty playlist from missing item metadata.'
        }
        $expand.Collapse()

        Select-FixturePlaylist 'Metadata only'
        $null = Wait-SmokeElement -NamePrefix 'Spotify does not allow this account to load'
        Invoke-SmokeButton (Wait-SmokeElement -AutomationId 'ConnectSpotifyButton')
        $null = Wait-SmokeElement -NamePrefix "The Spotify developer app's request quota is exhausted"

        Select-FixturePlaylist 'Available playlist'
        $null = Wait-SmokeElement -NamePrefix 'Spotify is limiting requests.'
        Invoke-SmokeButton (Wait-SmokeElement -Name 'Retry playlist')
        $null = Wait-SmokeElement -Name 'Available fixture song'

        Select-FixturePlaylist 'Liked Songs'
        $null = Wait-SmokeElement -NamePrefix 'Spotify did not grant access to Liked Songs.'
        $connect = Wait-SmokeElement -Name 'Reconnect to Spotify'
        Invoke-SmokeButton $connect
        $null = Wait-SmokeElement -Name 'Spotify connected. 3 playlists loaded.'
        Select-FixturePlaylist 'Liked Songs'
        $null = Wait-SmokeElement -Name 'Newly available liked song'
    }

    if ($SpotifySignIn) {
        $tokenPath = Join-Path $testData 'spotify-token.dat'
        $null = Wait-SmokeElement -NamePrefix 'Connect to load your latest playlists.'
        Invoke-SmokeButton (Wait-SmokeElement -AutomationId 'ConnectSpotifyButton')
        $null = Wait-SmokeElement -Name 'Spotify sign-in timed out or was cancelled. Try connecting again.'
        if (Test-Path -LiteralPath $tokenPath) { throw 'Denied Spotify approval saved a token.' }

        Invoke-SmokeButton (Wait-SmokeElement -AutomationId 'ConnectSpotifyButton')
        $null = Wait-SmokeElement -Name 'Spotify connected. 3 playlists loaded.'
        Select-FixturePlaylist 'Liked Songs'
        $null = Wait-SmokeElement -Name 'Newly available liked song'

        $tokenBytes = [IO.File]::ReadAllBytes($tokenPath)
        $tokenText = [Text.Encoding]::UTF8.GetString($tokenBytes)
        if ($tokenText.Contains('fixture-new-token') -or $tokenText.Contains('fixture-refresh-token')) {
            throw 'Spotify approval was saved in plaintext.'
        }
        $tokenHash = (Get-FileHash -LiteralPath $tokenPath).Hash
        Close-SmokeApp
        $process.Dispose()
        $process = $null

        $process = Start-SmokeApp -Data $testData
        $window = Wait-SmokeWindow
        $null = Wait-SmokeElement -NamePrefix 'Your Spotify sign-in is saved securely.'
        Invoke-SmokeButton (Wait-SmokeElement -Name 'Refresh playlists')
        $null = Wait-SmokeElement -Name 'Spotify connected. 3 playlists loaded.'
        if ((Get-FileHash -LiteralPath $tokenPath).Hash -ne $tokenHash) {
            throw 'Loading playlists with the saved sign-in unexpectedly changed the token file.'
        }
        Close-SmokeApp
        $process.Dispose()
        $process = $null

        $pendingData = Join-Path $testRoot 'pending'
        New-Item -ItemType Directory -Path $pendingData | Out-Null
        Set-Content -LiteralPath (Join-Path $pendingData 'spotify-approval-fixture.txt') -Value 'synthetic only'
        $process = Start-SmokeApp -Data $pendingData -AdditionalArguments '--fixture-spotify-wait-for-approval'
        $window = Wait-SmokeWindow
        $null = Wait-SmokeElement -NamePrefix 'Connect to load your latest playlists.'
        Invoke-SmokeButton (Wait-SmokeElement -AutomationId 'ConnectSpotifyButton')
        $null = Wait-SmokeElement -NamePrefix 'Waiting for Spotify approval'
        $approvalStarted = Join-Path $pendingData 'fixture-approval-started.txt'
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(5)
        while (-not (Test-Path -LiteralPath $approvalStarted) -and [DateTimeOffset]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 100
        }
        if (-not (Test-Path -LiteralPath $approvalStarted)) {
            throw 'The Spotify approval did not reach the simulated browser.'
        }
        Close-SmokeApp
        if (Test-Path -LiteralPath (Join-Path $pendingData 'spotify-token.dat')) {
            throw 'Closing with a pending Spotify approval saved a token.'
        }
        $process.Dispose()
        $process = $null

        $unmarkedData = Join-Path $testRoot 'unmarked'
        New-Item -ItemType Directory -Path $unmarkedData | Out-Null
        $process = Start-SmokeApp -Data $unmarkedData
        $window = Wait-SmokeWindow
        $null = Wait-SmokeElement -Name 'Spotify smoke tests require an explicitly marked temporary data directory.'
        Close-SmokeApp
        if (Get-ChildItem -LiteralPath $unmarkedData -Force) {
            throw 'The Spotify smoke fixture wrote to an unmarked data directory.'
        }
    } else {
        Close-SmokeApp
    }

    if ($Reviews) {
        Write-Output 'PASS: native Later, approve and reject actions, activity updates, and window-close exit with a review dialog open.'
    } elseif ($Playlists) {
        Write-Output 'PASS: playlist labels, denied selection, quota-safe refresh, retry of the same playlist, and renewed Liked Songs approval through PKCE.'
    } elseif ($SpotifySignIn) {
        Write-Output 'PASS: denied sign-in, PKCE retry and library load, saved approval after restart, and red-X cancellation during approval.'
    } else {
        Write-Output 'PASS: native window, accessible status, settings, review/activity controls and window-close exit without loading credentials or starting the backend.'
    }
    exit 0
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    if ($InProcess) {
        foreach ($log in @($fixtureOutput, $fixtureError)) {
            if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 30 | Write-Host }
        }
    }
    exit 1
}
finally {
    if ($null -ne $process) {
        $process.Refresh()
        if (-not $process.HasExited) {
            $process.Kill()
            [void]$process.WaitForExit(5000)
        }
        $process.Dispose()
    }
    if ($null -ne $engineFixture) {
        if (-not $engineFixture.HasExited) {
            $engineFixture.Kill()
            [void]$engineFixture.WaitForExit(5000)
        }
        $engineFixture.Dispose()
    }
    $tempRootFull = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $testRootFull = [IO.Path]::GetFullPath($testRoot)
    if ($testRootFull.StartsWith($tempRootFull, [StringComparison]::OrdinalIgnoreCase) -and $testRootFull.StartsWith([IO.Path]::GetTempPath(), [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $testRootFull -Recurse -Force -ErrorAction SilentlyContinue
    }
}
