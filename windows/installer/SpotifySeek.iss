#if defined(InstallerSmokeUpgrade) && (!defined(InstallerSmokeTest) || defined(InstallerSmokeBadRuntime))
  #error An upgrade fixture must use the isolated installer identity and valid downloads.
#endif
#ifdef InstallerSmokeUpgrade
  #define AppVersion "0.1.1"
#else
  #define AppVersion "0.1.0"
#endif
#define AppPublisher "Mikebert4"
#define AppExeName "SpotifySeek.Native.exe"

#if defined(InstallerSmokeBadRuntime) && !defined(InstallerSmokeTest)
  #error A rejection fixture must use the isolated installer identity.
#endif
#if !defined(VCRedistUrl) || !defined(WindowsAppRuntimeUrl) || !defined(DotNetDesktopRuntimeUrl) || !defined(VCRedistSHA256) || !defined(WindowsAppRuntimeSHA256) || !defined(DotNetDesktopRuntimeSHA256)
  #error Run windows\build-installer.ps1 to verify the runtime URLs and hashes before compiling Setup.
#endif

#ifdef InstallerSmokeTest
  #define AppName "SpotifySeek Installer Smoke"
  #define AppIdLine "AppId={{CC02D26A-D7F4-4C3A-8A1D-56B902CFD562}"
  #ifdef InstallerSmokeBadRuntime
    #define OutputBaseName "SpotifySeek-Installer-Reject-" + InstallerSmokeBadRuntime + "-x64"
  #elif defined(InstallerSmokeUpgrade)
    #define OutputBaseName "SpotifySeek-Installer-Smoke-Upgrade-x64"
  #else
    #define OutputBaseName "SpotifySeek-Installer-Smoke-x64"
  #endif
#else
  #define AppName "SpotifySeek"
  #define AppIdLine "AppId={{B0715431-0954-492A-9F8D-1A5347BFA93B}"
  #define OutputBaseName "SpotifySeek-Setup-x64"
#endif

#ifndef VCRedistMajor
  #define VCRedistMajor 14
#endif
#ifndef VCRedistMinor
  #define VCRedistMinor 52
#endif
#ifndef VCRedistBuild
  #define VCRedistBuild 37029
#endif
#ifndef VCRedistRevision
  #define VCRedistRevision 0
#endif
#ifndef DotNetDesktopRuntimeVersion
  #define DotNetDesktopRuntimeVersion "11.0.0"
#endif
#ifndef NodeRuntimeVersion
  #define NodeRuntimeVersion "24.23.0"
#endif
#ifndef NodeRuntimeSHA256
  #define NodeRuntimeSHA256 "7f8cb5585b380e593928948c25f94dedea987f5f5a8d51fbbf3b2a1511cc8772"
#endif

[Setup]
{#AppIdLine}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=https://github.com/Mikebert4/spotiseek
#ifdef InstallerSmokeTest
DefaultDirName={localappdata}\Programs\SpotifySeekInstallerSmoke
#else
DefaultDirName={localappdata}\Programs\SpotifySeek
#endif
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
SetupArchitecture=x64
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExeName}
SetupIconFile=..\native\Assets\AppIcon.ico
OutputDir=..\artifacts\installer
OutputBaseFilename={#OutputBaseName}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription=SpotifySeek native Windows application
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppVersion}
VersionInfoVersion={#AppVersion}.0
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
Uninstallable=yes
RestartIfNeededByRun=no
CloseApplications=no
ArchiveExtraction=full

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "..\native\bin\Release\net11.0-windows10.0.26100.0\win-x64\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[UninstallDelete]
Type: filesandordirs; Name: "{app}\runtime\node"

[Code]
const
  MoveFileReplaceExisting = 1;
  MoveFileWriteThrough = 8;

var
  PrerequisiteDownloadPage: TDownloadWizardPage;
  NodeExtractDirectory: String;
  InstallNodeRuntime: Boolean;

function ReplaceInstalledFile(Source, Destination: String; Flags: DWORD): BOOL;
  external 'MoveFileExW@kernel32.dll stdcall setuponly';

procedure InitializeWizard;
begin
  PrerequisiteDownloadPage := CreateDownloadPage('Downloading required components', 'SpotifySeek is downloading required runtimes from their publishers.', nil);
  PrerequisiteDownloadPage.ShowBaseNameInsteadOfUrl := True;
end;

#ifdef InstallerSmokeTest
function SmokeNeedsRuntime(Name: String): Boolean;
begin
#ifdef InstallerSmokeBadRuntime
  Result := Name = '{#InstallerSmokeBadRuntime}';
#else
  Result := False;
#endif
end;
#endif

function NeedsNodeRuntime: Boolean;
#if !defined(InstallerSmokeTest) || defined(InstallerSmokeWithNode)
var
  InstalledVersion: AnsiString;
#endif
begin
#if defined(InstallerSmokeTest) && !defined(InstallerSmokeWithNode)
  Result := SmokeNeedsRuntime('Node');
#else
  Result := True;
  if FileExists(ExpandConstant('{app}\runtime\node\node.exe')) and
      LoadStringFromFile(ExpandConstant('{app}\runtime\node\node-version.ready'), InstalledVersion) then
    Result := InstalledVersion <> '{#NodeRuntimeVersion}';
#endif
end;

function NeedsDotNetDesktopRuntime: Boolean;
#ifndef InstallerSmokeTest
var
  FindRec: TFindRec;
#endif
begin
#ifdef InstallerSmokeTest
  Result := SmokeNeedsRuntime('DotNet');
#else
  Result := not FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\11.*'), FindRec);
  if not Result then
    FindClose(FindRec);
#endif
end;

function NeedsWindowsAppRuntime: Boolean;
#ifndef InstallerSmokeTest
var
  PackageKeys: TArrayOfString;
  Index: Integer;
#endif
begin
#ifdef InstallerSmokeTest
  Result := SmokeNeedsRuntime('WindowsApp');
#else
  Result := True;
  if RegGetSubkeyNames(HKCU, 'Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages', PackageKeys) then
  begin
    for Index := 0 to GetArrayLength(PackageKeys) - 1 do
      if Pos('Microsoft.WindowsAppRuntime.2_2.7.0.0_x64_', PackageKeys[Index]) = 1 then
      begin
        Result := False;
        Exit;
      end;
  end;
#endif
end;

function NeedsVCRedist: Boolean;
#ifndef InstallerSmokeTest
var
  Installed, Major, Minor, Build, Revision: Cardinal;
#endif
begin
#ifdef InstallerSmokeTest
  Result := SmokeNeedsRuntime('VCRedist');
#else
  Result := True;
  if RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Installed', Installed) and
     (Installed = 1) and
     RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Major', Major) and
     RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Minor', Minor) and
     RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Bld', Build) then
  begin
    Revision := 0;
    RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Rbld', Revision);
    Result := (Major < {#VCRedistMajor}) or
      ((Major = {#VCRedistMajor}) and (Minor < {#VCRedistMinor})) or
      ((Major = {#VCRedistMajor}) and (Minor = {#VCRedistMinor}) and (Build < {#VCRedistBuild})) or
      ((Major = {#VCRedistMajor}) and (Minor = {#VCRedistMinor}) and (Build = {#VCRedistBuild}) and (Revision < {#VCRedistRevision}));
  end;
#endif
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  DotNetInstaller, WindowsAppRuntimeInstaller, VCRedistInstaller, NodeArchive, NodeEntryPoint: String;
  InstallDotNet, InstallWindowsAppRuntime, InstallVCRedist: Boolean;
begin
  Result := '';
  InstallDotNet := NeedsDotNetDesktopRuntime;
  InstallWindowsAppRuntime := NeedsWindowsAppRuntime;
  InstallVCRedist := NeedsVCRedist;
  InstallNodeRuntime := NeedsNodeRuntime;
  Log(Format('SpotifySeek prerequisite plan: DotNet=%d WindowsApp=%d VCRedist=%d Node=%d', [Ord(InstallDotNet), Ord(InstallWindowsAppRuntime), Ord(InstallVCRedist), Ord(InstallNodeRuntime)]));

  if InstallDotNet or InstallWindowsAppRuntime or InstallVCRedist or InstallNodeRuntime then
  begin
    PrerequisiteDownloadPage.Clear;
    if InstallDotNet then
      PrerequisiteDownloadPage.Add(
        '{#DotNetDesktopRuntimeUrl}',
        'windowsdesktop-runtime-{#DotNetDesktopRuntimeVersion}-win-x64.exe', '{#DotNetDesktopRuntimeSHA256}');
    if InstallWindowsAppRuntime then
      PrerequisiteDownloadPage.Add(
        '{#WindowsAppRuntimeUrl}',
        'WindowsAppRuntimeInstall-x64.exe', '{#WindowsAppRuntimeSHA256}');
    if InstallVCRedist then
      PrerequisiteDownloadPage.Add(
        '{#VCRedistUrl}',
        'vc_redist.x64.exe', '{#VCRedistSHA256}');
    if InstallNodeRuntime then
      PrerequisiteDownloadPage.Add(
        'https://nodejs.org/download/release/v{#NodeRuntimeVersion}/node-v{#NodeRuntimeVersion}-win-x64.zip',
        'node-v{#NodeRuntimeVersion}-win-x64.zip', '{#NodeRuntimeSHA256}');

    PrerequisiteDownloadPage.Show;
    try
      PrerequisiteDownloadPage.Download;
    except
      Log('Runtime download or verification failed: ' + GetExceptionMessage);
      Result := 'SpotifySeek could not download or verify a required runtime. Try Setup again or use the latest SpotifySeek installer.';
      Exit;
    finally
      PrerequisiteDownloadPage.Hide;
    end;
  end;

#ifdef InstallerSmokeBadRuntime
  Result := 'The checksum rejection fixture unexpectedly accepted a runtime.';
  Exit;
#endif

  if InstallNodeRuntime then
  begin
    NodeArchive := ExpandConstant('{tmp}\node-v{#NodeRuntimeVersion}-win-x64.zip');
    NodeExtractDirectory := ExpandConstant('{tmp}\SpotifySeek-NodeRuntime');
    if not ForceDirectories(NodeExtractDirectory) then
    begin
      Result := 'SpotifySeek could not prepare temporary storage for the private Node runtime.';
      Exit;
    end;
    try
      ExtractArchive(NodeArchive, NodeExtractDirectory, '', True, nil);
    except
      Result := 'SpotifySeek could not extract the verified Node.js runtime archive.';
      Exit;
    end;
    NodeEntryPoint := NodeExtractDirectory + '\node-v{#NodeRuntimeVersion}-win-x64\node.exe';
    if not FileExists(NodeEntryPoint) then
    begin
      Result := 'The verified Node.js archive did not contain its expected Windows x64 executable.';
      Exit;
    end;
  end;

  DotNetInstaller := ExpandConstant('{tmp}\windowsdesktop-runtime-{#DotNetDesktopRuntimeVersion}-win-x64.exe');
  WindowsAppRuntimeInstaller := ExpandConstant('{tmp}\WindowsAppRuntimeInstall-x64.exe');
  VCRedistInstaller := ExpandConstant('{tmp}\vc_redist.x64.exe');

  if InstallDotNet then
  begin
    if not ShellExec('runas', DotNetInstaller, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      if ResultCode = 1223 then
        Result := 'SpotifySeek needs permission to install the .NET Desktop Runtime. Allow the Windows permission prompt and try again.'
      else
        Result := Format('SpotifySeek could not start the .NET Desktop Runtime installer (error %d).', [ResultCode]);
      Exit;
    end;
    Log(Format('SpotifySeek prerequisite installer exit: DotNet=%d', [ResultCode]));
    if (ResultCode <> 0) and (ResultCode <> 1638) and (ResultCode <> 3010) then
    begin
      Result := Format('.NET Desktop Runtime setup failed with exit code %d.', [ResultCode]);
      Exit;
    end;
    if ResultCode = 3010 then NeedsRestart := True;
  end;

  if InstallWindowsAppRuntime then
  begin
    if not Exec(WindowsAppRuntimeInstaller, '--quiet', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      Result := 'SpotifySeek could not start the Windows App Runtime installer.';
      Exit;
    end;
    Log(Format('SpotifySeek prerequisite installer exit: WindowsApp=%d', [ResultCode]));
    if (ResultCode <> 0) and (ResultCode <> 3010) then
    begin
      Result := Format('Windows App Runtime setup failed with exit code %d.', [ResultCode]);
      Exit;
    end;
    if ResultCode = 3010 then NeedsRestart := True;
  end;

  if InstallVCRedist then
  begin
    if not ShellExec('runas', VCRedistInstaller, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      if ResultCode = 1223 then
        Result := 'SpotifySeek needs permission to install the shared Microsoft Visual C++ Runtime. Allow the Windows permission prompt and try again.'
      else
        Result := Format('SpotifySeek could not start the Microsoft Visual C++ Runtime installer (error %d).', [ResultCode]);
      Exit;
    end;
    Log(Format('SpotifySeek prerequisite installer exit: VCRedist=%d', [ResultCode]));
    if (ResultCode <> 0) and (ResultCode <> 1638) and (ResultCode <> 3010) then
    begin
      Result := Format('The Microsoft Visual C++ Runtime installer failed with exit code %d.', [ResultCode]);
      Exit;
    end;
    if ResultCode = 3010 then
      NeedsRestart := True;
  end;

end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  NodeEntryPoint, NodeDirectory, NodeExecutable, NodeMarker, StagedNode, StagedMarker: String;
begin
  if (CurStep <> ssPostInstall) or not InstallNodeRuntime then
    Exit;

  NodeEntryPoint := NodeExtractDirectory + '\node-v{#NodeRuntimeVersion}-win-x64\node.exe';
  NodeDirectory := ExpandConstant('{app}\runtime\node');
  NodeExecutable := NodeDirectory + '\node.exe';
  NodeMarker := NodeDirectory + '\node-version.ready';
  StagedNode := NodeDirectory + '\node.exe.incoming';
  StagedMarker := NodeDirectory + '\node-version.incoming';
  if not ForceDirectories(NodeDirectory) or not CopyFile(NodeEntryPoint, StagedNode, False) then
    RaiseException('SpotifySeek could not install its private Node.js runtime.');
  if not SaveStringToFile(StagedMarker, '{#NodeRuntimeVersion}', False) then
    RaiseException('SpotifySeek could not stage its private Node.js runtime version.');
  if not ReplaceInstalledFile(StagedNode, NodeExecutable, MoveFileReplaceExisting or MoveFileWriteThrough) then
    RaiseException('SpotifySeek could not replace its private Node.js runtime. Close SpotifySeek before retrying setup.');
  if not ReplaceInstalledFile(StagedMarker, NodeMarker, MoveFileReplaceExisting or MoveFileWriteThrough) then
    RaiseException('SpotifySeek could not record its installed Node.js runtime version.');
end;
