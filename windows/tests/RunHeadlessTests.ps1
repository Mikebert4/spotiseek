[CmdletBinding()]
param(
    [string]$ResultsDirectory = (Join-Path ([IO.Path]::GetTempPath()) ('SpotifySeek-tests-' + [Guid]::NewGuid().ToString('N')))
)

$ErrorActionPreference = 'Stop'
$windowsRoot = Split-Path -Parent $PSScriptRoot
$workerRuntime = Join-Path $windowsRoot 'worker/runtime'
$results = [IO.Path]::GetFullPath($ResultsDirectory)
if (Test-Path -LiteralPath $results) {
    throw 'Use a new directory for test results.'
}
New-Item -ItemType Directory -Path $results | Out-Null

Push-Location -LiteralPath $windowsRoot
try {
    & npm.cmd --prefix $workerRuntime ci --omit=dev --ignore-scripts --no-audit --no-fund
    if ($LASTEXITCODE -ne 0) { throw "Worker dependency restore failed with exit code $LASTEXITCODE." }

    & dotnet build ./SpotifySeek.Native.sln --configuration Debug -p:Platform=x64 --disable-build-servers
    if ($LASTEXITCODE -ne 0) { throw "Native x64 build failed with exit code $LASTEXITCODE." }

    $tests = Join-Path $PSScriptRoot 'bin/x64/Debug/net11.0/SpotifySeek.Native.Tests.exe'
    & $tests --test-parameter "WorkerRuntime=$workerRuntime" --results-directory $results --report-trx --report-trx-filename native.trx --coverage --coverage-output native.cobertura.xml --coverage-output-format cobertura
    if ($LASTEXITCODE -ne 0) { throw "Native tests failed with exit code $LASTEXITCODE." }

    [xml]$run = Get-Content -LiteralPath (Join-Path $results 'native.trx') -Raw
    $counters = $run.TestRun.ResultSummary.Counters
    $total = [int]$counters.total
    if ($total -eq 0 -or [int]$counters.passed -ne $total) {
        throw "Expected every native test to pass. Passed $($counters.passed) of $total."
    }

    [xml]$coverage = Get-Content -LiteralPath (Join-Path $results 'native.cobertura.xml') -Raw
    $core = $coverage.coverage.packages.package | Where-Object { $_.name -eq 'SpotifySeek.Native.Core' }
    if (-not $core -or [double]::Parse($core.'line-rate', [Globalization.CultureInfo]::InvariantCulture) -le 0) {
        throw 'The coverage report has no measurements for SpotifySeek.Native.Core.'
    }
    $lines = [double]::Parse($core.'line-rate', [Globalization.CultureInfo]::InvariantCulture).ToString('P2', [Globalization.CultureInfo]::InvariantCulture)
    $branches = [double]::Parse($core.'branch-rate', [Globalization.CultureInfo]::InvariantCulture).ToString('P2', [Globalization.CultureInfo]::InvariantCulture)
    Write-Output "Native core coverage: $lines of lines, $branches of branches."

    & npm.cmd --prefix $workerRuntime run test:coverage
    if ($LASTEXITCODE -ne 0) { throw "Worker tests failed with exit code $LASTEXITCODE." }

    & (Join-Path $PSScriptRoot 'installer/InstallerContract.ps1')
    if ($env:GITHUB_STEP_SUMMARY) {
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value @(
            '### Native Windows x64'
            "- $total native tests passed, including the .NET-to-Node pipe fixtures."
            "- Native core coverage: $lines of lines, $branches of branches."
            '- The isolated worker suite and installer contract checks passed.'
        )
    }
    Write-Output "Native test reports: $results"
}
finally {
    Pop-Location
}
