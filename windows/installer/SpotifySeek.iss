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

[Setup]
{#AppIdLine}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=https://github.com/Mikebert4/spotiseek
DefaultDirName={localappdata}\Programs\SpotifySeek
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

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "..\native\bin\Release\net11.0-windows10.0.26100.0\win-x64\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\tools\WindowsAppRuntimeInstall-x64.exe"; Flags: dontcopy
Source: "..\tools\vc_redist.x64.exe"; Flags: dontcopy

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Code]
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
begin
  Result := '';

  if NeedsVCRedist then
  begin
    ExtractTemporaryFile('vc_redist.x64.exe');
    if not ShellExec('runas', ExpandConstant('{tmp}\vc_redist.x64.exe'), '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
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

  ExtractTemporaryFile('WindowsAppRuntimeInstall-x64.exe');
  if not Exec(ExpandConstant('{tmp}\WindowsAppRuntimeInstall-x64.exe'), '--quiet', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Result := 'SpotifySeek could not start the Microsoft Windows App Runtime installer.';
    Exit;
  end;
  if (ResultCode <> 0) and (ResultCode <> 3010) then
  begin
    Result := Format('The Microsoft Windows App Runtime installer failed with exit code %d.', [ResultCode]);
    Exit;
  end;
  if ResultCode = 3010 then
    NeedsRestart := True;
end;
