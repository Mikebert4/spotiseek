[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$installerScript = Join-Path $PSScriptRoot '..\..\installer\SpotifySeek.iss'
$buildScript = Join-Path $PSScriptRoot '..\..\build-installer.ps1'
$projectFile = Join-Path $PSScriptRoot '..\..\native\SpotifySeek.Native.csproj'
$source = Get-Content -LiteralPath $installerScript -Raw
$build = Get-Content -LiteralPath $buildScript -Raw
$project = Get-Content -LiteralPath $projectFile -Raw
$smokeBuild = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'BuildInstallerSmoke.ps1') -Raw
$prerequisites = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\..\installer\Get-InstallerPrerequisiteArguments.ps1') -Raw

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
Assert-Contains $source '(?im)^#define AppExeName "SpotifySeek\.Native\.exe"\s*$' 'installer shortcuts target the native app'
Assert-Contains $source '(?im)^Name: "\{group\}\\\{#AppName\}"; Filename: "\{app\}\\\{#AppExeName\}"' 'Start Menu opens the native executable'
Assert-Contains $source '(?im)^Name: "\{autodesktop\}\\\{#AppName\}"; Filename: "\{app\}\\\{#AppExeName\}"' 'desktop shortcut opens the native executable'
Assert-Contains $source '(?im)^Name: "\{autodesktop\}\\\{#AppName\}".*Tasks: desktopicon' 'desktop shortcut is optional'
Assert-Contains $source '(?im)^Name: "desktopicon";.*Flags: unchecked\s*$' 'desktop shortcut defaults to off'
Assert-Contains $source '(?im)^UninstallDisplayName=\{#AppName\}\s*$' 'Add/Remove Programs entry has the expected name'
Assert-Contains $source '(?im)^UninstallDisplayIcon=\{app\}\\\{#AppExeName\}\s*$' 'uninstall entry uses the app icon'
Assert-Contains $source '(?im)^Source: "\.\.\\native\\bin\\Release\\net11\.0-windows10\.0\.26100\.0\\win-x64\\publish\\\*"; DestDir: "\{app\}"' 'installer includes the x64 publish output'
Assert-Contains $source '(?im)^function PrepareToInstall\(' 'runtime prerequisites are installed before app files'
Assert-Contains $source '(?im)^function NeedsVCRedist:' 'VC++ runtime version is checked before install'
Assert-Contains $source "(?im)^    if not ShellExec\('runas', VCRedistInstaller" 'missing shared VC++ runtime requests UAC elevation'
Assert-Contains $source "(?is)'Rbld'.*VCRedistRevision" 'VC++ runtime revision is compared to avoid downgrades'
Assert-Contains $source "(?im)^    if not ShellExec\('runas', DotNetInstaller" 'missing .NET Desktop Runtime requests UAC elevation'
Assert-Contains $source 'DownloadTemporaryFile|PrerequisiteDownloadPage\.Download' 'setup downloads missing runtime packages from their vendors'
Assert-Contains $source 'SHA256' 'downloaded runtime packages have pinned SHA-256 checks'
Assert-Contains $source 'NodeRuntimeVersion "24\.23\.0"' 'private Node runtime version is pinned'
Assert-Contains $source 'NodeRuntimeSHA256 "7f8cb5585b380e593928948c25f94dedea987f5f5a8d51fbbf3b2a1511cc8772"' 'private Node archive uses the published x64 SHA-256'
Assert-Contains $source 'node-v\{#NodeRuntimeVersion\}-win-x64\.zip' 'private Node x64 archive is downloaded during setup'
Assert-Contains $source 'ExtractArchive\(NodeArchive, NodeExtractDirectory' 'private Node archive is extracted outside the installer payload'
Assert-Contains $source "InstalledVersion <> '\{#NodeRuntimeVersion\}'" 'private Node version marker avoids repeat downloads on upgrades'
Assert-Contains $source 'ReplaceInstalledFile\(StagedNode, NodeExecutable, MoveFileReplaceExisting' 'a verified staged runtime can replace an older private runtime'
Assert-Contains $source '(?im)^Type: filesandordirs; Name: "\{app\}\\runtime\\node"' 'uninstall removes only the app-private Node runtime'
Assert-Contains $source 'NeedsWindowsAppRuntime' 'Windows App Runtime installation is skipped when the matching package is registered'
Assert-Contains $build 'Get-InstallerPrerequisiteArguments\.ps1' 'production setup takes the download URLs and hashes from the shared builder'
Assert-Contains $smokeBuild 'Get-InstallerPrerequisiteArguments\.ps1' 'the isolated setup uses the production prerequisite builder'
Assert-Contains $prerequisites 'Get-AuthenticodeSignature' 'build verifies the publisher signatures of shared runtime packages'
Assert-Contains $prerequisites 'Get-FileHash.*SHA256' 'build hashes the verified prerequisite packages'
Assert-Contains $prerequisites 'vs/18/release/\$vcVersion/VC_redist\.x64\.exe' 'the Visual C++ source is version-specific'
Assert-Contains $source "(?s)'\{#VCRedistUrl\}',\s*'vc_redist\.x64\.exe', '\{#VCRedistSHA256\}'" 'Setup verifies the Visual C++ package from the exact build URL'
Assert-Contains $source "(?s)'\{#WindowsAppRuntimeUrl\}',\s*'WindowsAppRuntimeInstall-x64\.exe', '\{#WindowsAppRuntimeSHA256\}'" 'Setup verifies the Windows App Runtime from the exact build URL'
Assert-Contains $source "(?s)'\{#DotNetDesktopRuntimeUrl\}',\s*'windowsdesktop-runtime-\{#DotNetDesktopRuntimeVersion\}-win-x64\.exe', '\{#DotNetDesktopRuntimeSHA256\}'" 'Setup verifies the .NET Desktop Runtime from the exact build URL'
Assert-Contains $build "'--self-contained', 'false'" 'published app uses the system .NET Desktop Runtime'
Assert-Contains $build 'SpotifySeek\.Native\.pri' 'build fails if the app PRI resource is omitted from publish output'
Assert-Contains $project 'Microsoft\.WindowsAppSDK\.WinUI' 'the app references the WinUI component directly'
Assert-Contains $project 'Microsoft\.WindowsAppSDK\.Runtime' 'the app references the shared Windows App SDK runtime'
Assert-Contains $source '(?m)^VersionInfoProductName=\{#AppName\}\s*$' 'the smoke installer has distinct file metadata to guard test launches'
if ($source -match '(?im)^Source: "\.\.\\tools\\') {
    throw 'Installer contract failed: runtime installers must be downloaded at setup, not embedded in the installer.'
}
Assert-Contains $project 'PublishUnpackagedProjectPri' 'unpackaged publish copies the app PRI resource beside the executable'

if ($source -match '(?im)^\s*\[UninstallRun\]') {
    throw 'Installer contract failed: uninstall must not run custom cleanup commands.'
}
if ($source -match '(?im)^Type: filesandordirs; Name: "(?!\{app\}\\runtime\\node")') {
    throw 'Installer contract failed: uninstall may delete only the app-private Node runtime.'
}
Write-Output 'PASS: uninstall removes only the app-private Node runtime; user data and music remain outside the app install directory.'
