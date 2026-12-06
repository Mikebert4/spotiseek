param(
    [Parameter(Mandatory)][string]$ChildPidPath,
    [Parameter(Mandatory)][string]$ReadyPath,
    [switch]$IgnoreStop,
    [switch]$EmitMany
)

$ErrorActionPreference = 'Stop'
if ($EmitMany) {
    for ($index = 0; $index -lt 2000; $index++) {
        [Console]::Out.WriteLine("stdout-$index")
        [Console]::Error.WriteLine("stderr-$index")
    }
}
$child = Start-Process -FilePath $env:ComSpec `
    -ArgumentList @('/d', '/c', 'ping -n 60 127.0.0.1 > nul') `
    -WindowStyle Hidden -PassThru
[IO.File]::WriteAllText($ChildPidPath, [string]$child.Id)
[IO.File]::WriteAllText($ReadyPath, 'ready')
[Console]::Out.WriteLine('fixture worker ready')

$command = [Console]::In.ReadLine()
if ($command -eq 'shutdown') {
    [Console]::Out.WriteLine('fixture worker stopped gracefully')
    if ($IgnoreStop) { Start-Sleep -Seconds 60 }
    exit 0
}

exit 2
