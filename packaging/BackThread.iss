#ifndef AppVersion
  #define AppVersion "0.2.0-beta.2"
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
UninstallDisplayIcon={app}\Assets\backthread.ico
UninstallDisplayName=BackThread
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion=0.2.0.2
VersionInfoTextVersion={#AppVersion}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Excludes: "session.key,local.json,*.dpapi,*.secret,*.log"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\BackThread"; Filename: "{app}\BackThread.Daemon.exe"; Parameters: "--open-dashboard"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\backthread.ico"; Comment: "BackThread — iPhone Desk Companion & WASAPI Audio Bridge"
Name: "{autodesktop}\BackThread"; Filename: "{app}\BackThread.Daemon.exe"; Parameters: "--open-dashboard"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\backthread.ico"; Tasks: desktopicon; Comment: "BackThread — iPhone Desk Companion & WASAPI Audio Bridge"

[Run]
Filename: "{app}\BackThread.Daemon.exe"; Parameters: "--open-dashboard"; Description: "{cm:LaunchProgram,BackThread}"; Flags: nowait postinstall skipifsilent
