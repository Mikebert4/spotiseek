#define AppVersion "0.1.0"
#define AppPublisher "Mikebert4"
#define AppExeName "SpotifySeek.Native.exe"

#ifdef InstallerSmokeTest
  #define AppName "SpotifySeek Installer Smoke"
  #define AppIdLine "AppId={{CC02D26A-D7F4-4C3A-8A1D-56B902CFD562}"
  #define OutputBaseName "SpotifySeek-Installer-Smoke-x64"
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
#ifndef VCRedistSHA256
  #define VCRedistSHA256 "0000000000000000000000000000000000000000000000000000000000000000"
#endif
#ifndef WindowsAppRuntimeSHA256
  #define WindowsAppRuntimeSHA256 "0000000000000000000000000000000000000000000000000000000000000000"
#endif
#ifndef DotNetDesktopRuntimeVersion
  #define DotNetDesktopRuntimeVersion "11.0.0"
#endif
#ifndef DotNetDesktopRuntimeSHA256
  #define DotNetDesktopRuntimeSHA256 "0000000000000000000000000000000000000000000000000000000000000000"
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
VersionInfoProductName=SpotifySeek
VersionInfoProductVersion={#AppVersion}
VersionInfoVersion=0.1.0.0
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

function NeedsNodeRuntime: Boolean;
var
  InstalledVersion: AnsiString;
begin
#if defined(InstallerSmokeTest) && !defined(InstallerSmokeWithNode)
  Result := False;
#else
  Result := True;
  if FileExists(ExpandConstant('{app}\runtime\node\node.exe')) and
      LoadStringFromFile(ExpandConstant('{app}\runtime\node\node-version.ready'), InstalledVersion) then
    Result := InstalledVersion <> '{#NodeRuntimeVersion}';
#endif
end;

function NeedsDotNetDesktopRuntime: Boolean;
var
  FindRec: TFindRec;
begin
  Result := not FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\11.*'), FindRec);
  if not Result then
    FindClose(FindRec);
end;

function NeedsWindowsAppRuntime: Boolean;
var
  PackageKeys: TArrayOfString;
  Index: Integer;
begin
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
end;

function NeedsVCRedist: Boolean;
var
  Installed, Major, Minor, Build, Revision: Cardinal;
begin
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
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  DotNetInstaller, WindowsAppRuntimeInstaller, VCRedistInstaller, NodeArchive, NodeEntryPoint: String;
begin
  Result := '';
  InstallNodeRuntime := NeedsNodeRuntime;

  if NeedsDotNetDesktopRuntime or NeedsWindowsAppRuntime or NeedsVCRedist or InstallNodeRuntime then
  begin
    PrerequisiteDownloadPage.Clear;
    if NeedsDotNetDesktopRuntime then
      PrerequisiteDownloadPage.Add(
        'https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/{#DotNetDesktopRuntimeVersion}/windowsdesktop-runtime-{#DotNetDesktopRuntimeVersion}-win-x64.exe',
        'windowsdesktop-runtime-{#DotNetDesktopRuntimeVersion}-win-x64.exe', '{#DotNetDesktopRuntimeSHA256}');
    if NeedsWindowsAppRuntime then
      PrerequisiteDownloadPage.Add(
        'https://aka.ms/windowsappsdk/2.7/2.7.0/windowsappruntimeinstall-x64.exe',
        'WindowsAppRuntimeInstall-x64.exe', '{#WindowsAppRuntimeSHA256}');
    if NeedsVCRedist then
      PrerequisiteDownloadPage.Add(
        'https://aka.ms/vs/17/release/vc_redist.x64.exe',
        'vc_redist.x64.exe', '{#VCRedistSHA256}');
    if InstallNodeRuntime then
      PrerequisiteDownloadPage.Add(
        'https://nodejs.org/download/release/v{#NodeRuntimeVersion}/node-v{#NodeRuntimeVersion}-win-x64.zip',
        'node-v{#NodeRuntimeVersion}-win-x64.zip', '{#NodeRuntimeSHA256}');

    PrerequisiteDownloadPage.Show;
    try
      PrerequisiteDownloadPage.Download;
    except
      Result := 'SpotifySeek could not download a required runtime. Check your internet connection and try setup again.';
      Exit;
    finally
      PrerequisiteDownloadPage.Hide;
    end;
  end;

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

  if NeedsDotNetDesktopRuntime then
  begin
    if not ShellExec('runas', DotNetInstaller, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      if ResultCode = 1223 then
        Result := 'SpotifySeek needs permission to install the .NET Desktop Runtime. Allow the Windows permission prompt and try again.'
      else
        Result := Format('SpotifySeek could not start the .NET Desktop Runtime installer (error %d).', [ResultCode]);
      Exit;
    end;
    if (ResultCode <> 0) and (ResultCode <> 1638) and (ResultCode <> 3010) then
    begin
      Result := Format('.NET Desktop Runtime setup failed with exit code %d.', [ResultCode]);
      Exit;
    end;
    if ResultCode = 3010 then NeedsRestart := True;
  end;

  if NeedsWindowsAppRuntime then
  begin
    if not Exec(WindowsAppRuntimeInstaller, '--quiet', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      Result := 'SpotifySeek could not start the Windows App Runtime installer.';
      Exit;
    end;
    if (ResultCode <> 0) and (ResultCode <> 3010) then
    begin
      Result := Format('Windows App Runtime setup failed with exit code %d.', [ResultCode]);
      Exit;
    end;
    if ResultCode = 3010 then NeedsRestart := True;
  end;

  if NeedsVCRedist then
  begin
    if not ShellExec('runas', VCRedistInstaller, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      if ResultCode = 1223 then
        Result := 'SpotifySeek needs permission to install the shared Microsoft Visual C++ Runtime. Allow the Windows permission prompt and try again.'
      else
        Result := Format('SpotifySeek could not start the Microsoft Visual C++ Runtime installer (error %d).', [ResultCode]);
      Exit;
    end;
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
