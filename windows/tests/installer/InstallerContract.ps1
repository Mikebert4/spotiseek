[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$installerScript = Join-Path $PSScriptRoot '..\..\installer\SpotifySeek.iss'
$buildScript = Join-Path $PSScriptRoot '..\..\build-installer.ps1'
$projectFile = Join-Path $PSScriptRoot '..\..\native\SpotifySeek.Native.csproj'
$source = Get-Content -LiteralPath $installerScript -Raw
$build = Get-Content -LiteralPath $buildScript -Raw
$project = Get-Content -LiteralPath $projectFile -Raw

function Assert-Contains {
    param([string]$Text, [string]$Pattern, [string]$Description)
    if ($Text -notmatch $Pattern) { throw "Installer contract failed: $Description" }
    Write-Output "PASS: $Description"
}

Assert-Contains $source '(?im)^  #define AppIdLine "AppId=\{\{B0715431-0954-492A-9F8D-1A5347BFA93B\}"' 'stable SpotifySeek installer identity'
Assert-Contains $source '(?im)^SetupArchitecture=x64\s*$' 'x64 setup binary'
Assert-Contains $source '(?im)^ArchitecturesAllowed=x64os\s*$' 'x64-only installation'
Assert-Contains $source '(?im)^PrivilegesRequired=lowest\s*$' 'per-user installation without mandatory elevation'
Assert-Contains $source '(?im)^DefaultDirName=\{localappdata\}\\Programs\\SpotifySeek\s*$' 'application files stay outside user data and music folders'
Assert-Contains $source '(?im)^Name: "\{group\}\\\{#AppName\}"' 'Start Menu shortcut is installed'
Assert-Contains $source '(?im)^Name: "\{autodesktop\}\\\{#AppName\}".*Tasks: desktopicon' 'desktop shortcut is optional'
Assert-Contains $source '(?im)^Name: "desktopicon";.*Flags: unchecked\s*$' 'desktop shortcut defaults to off'
Assert-Contains $source '(?im)^UninstallDisplayName=\{#AppName\}\s*$' 'Add/Remove Programs entry has the expected name'
Assert-Contains $source '(?im)^UninstallDisplayIcon=\{app\}\\\{#AppExeName\}\s*$' 'uninstall entry uses the app icon'
Assert-Contains $source '(?im)^Source: "\.\.\\native\\bin\\Release\\net11\.0-windows10\.0\.26100\.0\\win-x64\\publish\\\*"; DestDir: "\{app\}"' 'installer includes the x64 publish output'
Assert-Contains $source '(?im)^function PrepareToInstall\(' 'runtime prerequisites are installed before app files'
Assert-Contains $source '(?im)^function NeedsVCRedist:' 'VC++ runtime version is checked before install'
Assert-Contains $source "(?im)^    if not ShellExec\('runas'.*vc_redist\.x64\.exe" 'missing shared VC++ runtime requests UAC elevation'
Assert-Contains $source "(?is)'Rbld'.*VCRedistRevision" 'VC++ runtime revision is compared to avoid downgrades'
Assert-Contains $build 'WindowsAppRuntimeInstall-x64\.exe' 'build supplies the Windows App Runtime'
Assert-Contains $build 'vc_redist\.x64\.exe' 'build supplies the x64 Visual C++ runtime'
Assert-Contains $build 'SpotifySeek\.Native\.pri' 'build fails if the app PRI resource is omitted from publish output'
Assert-Contains $project 'PublishUnpackagedProjectPri' 'unpackaged publish copies the app PRI resource beside the executable'

if ($source -match '(?im)^\s*\[(UninstallDelete|UninstallRun)\]') {
    throw 'Installer contract failed: uninstall must not run cleanup commands or delete user data.'
}
Write-Output 'PASS: uninstall has no custom delete or run actions; data and music remain outside the app install directory.'
