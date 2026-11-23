#ifndef AppVersion
  #define AppVersion "0.3.0-preview.11"
#endif
#ifndef NumericVersion
  #define NumericVersion "0.3.0.11"
#endif
#ifndef PayloadDir
  #define PayloadDir "..\artifacts\release\Windows"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\release"
#endif

[Setup]
AppId={{6D4F2E91-9A3B-4C72-B815-7E4C1A9D3F20}
AppName=BackThread
AppVersion={#AppVersion}
AppVerName=BackThread {#AppVersion}
AppPublisher=trungduc22
AppPublisherURL=https://github.com/trungduc22/BackThread
AppSupportURL=https://github.com/trungduc22/BackThread/issues
AppUpdatesURL=https://github.com/trungduc22/BackThread/releases
LicenseFile=..\LICENSE
DefaultDirName={localappdata}\Programs\BackThread
DefaultGroupName=BackThread
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
AllowNoIcons=yes
CloseApplications=yes
RestartApplications=no
OutputDir={#OutputDir}
OutputBaseFilename=BackThread-Setup-x64
SetupIconFile=..\src\Windows\Daemon\Assets\backthread.ico
UninstallDisplayIcon={app}\BackThread.App.exe,0
UninstallDisplayName=BackThread
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion={#NumericVersion}
VersionInfoTextVersion={#AppVersion}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Clean obsolete binaries and stale symbols from prior installs inside {app} only.
; Never touches %LOCALAPPDATA%\BackThread user data (devices, history, audio, deck, SSH credentials).
Type: files; Name: "{app}\BackThread.Tray.*"
Type: files; Name: "{app}\BackThread.Simulator.*"
Type: files; Name: "{app}\BackThread.DeviceTests.*"
Type: files; Name: "{app}\*.pdb"

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Excludes: "session.key,local.json,*.dpapi,*.secret,*.log"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\BackThread"; Filename: "{app}\BackThread.Daemon.exe"; Parameters: "--open-dashboard"; WorkingDir: "{app}"; IconFilename: "{app}\BackThread.App.exe"; Comment: "BackThread — iPhone Desk Companion & WASAPI Audio Bridge"
Name: "{autodesktop}\BackThread"; Filename: "{app}\BackThread.Daemon.exe"; Parameters: "--open-dashboard"; WorkingDir: "{app}"; IconFilename: "{app}\BackThread.App.exe"; Tasks: desktopicon; Comment: "BackThread — iPhone Desk Companion & WASAPI Audio Bridge"

[Run]
Filename: "{app}\BackThread.Daemon.exe"; Parameters: "--open-dashboard"; Description: "{cm:LaunchProgram,BackThread}"; Flags: nowait postinstall skipifsilent

[Code]
procedure StopRunningBackThreadProcesses();
var
  ResultCode: Integer;
begin
  Exec('taskkill.exe', '/F /T /IM BackThread.App.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/F /T /IM BackThread.Daemon.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/F /T /IM BackThread.Tray.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningBackThreadProcesses();
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    StopRunningBackThreadProcesses();
end;
