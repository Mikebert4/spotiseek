[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SoulfindExecutable,
    [Parameter(Mandatory)][string]$TestsExecutable
)

$ErrorActionPreference = 'Stop'
$serverExe = (Resolve-Path -LiteralPath $SoulfindExecutable).Path
$testsExe = (Resolve-Path -LiteralPath $TestsExecutable).Path
$version = & $serverExe --version
if ($LASTEXITCODE -ne 0 -or $version -notmatch '^Soulfind \S+-spotifyseek-loopback \(compiled with ') {
    throw 'Use the loopback-only Soulfind build described in NATIVE-MIGRATION.md.'
}

$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
$root = Join-Path $temp ('SpotifySeek-soulfind-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$server = $null
$exitCode = 1
try {
    $address = '127.0.0.2'
    $reserve = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Parse($address), 0)
    $reserve.Start()
    $port = $reserve.LocalEndpoint.Port
    $reserve.Stop()

    $launch = @{
        FilePath = $serverExe
        ArgumentList = @('--database', 'fixture.db', '--port', "$port")
        WorkingDirectory = $root
        WindowStyle = 'Hidden'
        PassThru = $true
        RedirectStandardOutput = Join-Path $root 'server-out.txt'
        RedirectStandardError = Join-Path $root 'server-error.txt'
    }
    $server = Start-Process @launch
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(10)
    do {
        if ($server.HasExited) { throw "The test server exited with code $($server.ExitCode)." }
        $bound = Get-NetTCPConnection -OwningProcess $server.Id -LocalPort $port -State Listen -ErrorAction SilentlyContinue
        if ($bound) { break }
        Start-Sleep -Milliseconds 150
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    if (-not $bound) { throw 'The test server did not bind the selected port.' }
    if ($bound.LocalAddress -ne $address -or @($bound).Count -ne 1) {
        throw 'The test server did not bind only to its expected loopback address.'
    }

    & $testsExe --filter 'FullyQualifiedName~DownloadsThroughAnIndependentSoulfindServer' --test-parameter "SoulfindPort=$port"
    $exitCode = $LASTEXITCODE
}
finally {
    if ($null -ne $server) {
        if (-not $server.HasExited) {
            $server.Kill()
            if (-not $server.WaitForExit(5000)) { throw 'The test server did not exit.' }
        }
        $server.Dispose()
    }
    if ($exitCode -ne 0) {
        foreach ($name in 'server-out.txt', 'server-error.txt') {
            $log = Join-Path $root $name
            if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 20 | Write-Host }
        }
    }
    $resolvedRoot = [IO.Path]::GetFullPath($root)
    if ($resolvedRoot.StartsWith($temp + 'SpotifySeek-soulfind-', [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolvedRoot -Recurse -Force
    }
}
exit $exitCode
