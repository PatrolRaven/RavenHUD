#ifndef MyAppVersion
  #define MyAppVersion "1.2.0"
#endif

[Setup]
AppId={{A3F5B97C-4D28-4F81-9E12-7D8B6241F5C0}
AppName=RavenHUD
AppVersion={#MyAppVersion}
AppVerName=RavenHUD {#MyAppVersion}
AppPublisher=PatrolRaven
AppPublisherURL=https://github.com/PatrolRaven/RavenHUD
AppSupportURL=https://github.com/PatrolRaven/RavenHUD/releases
AppUpdatesURL=https://github.com/PatrolRaven/RavenHUD/releases
DefaultDirName={autopf}\RavenHUD
DefaultGroupName=RavenHUD
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=RavenHUD-Setup-{#MyAppVersion}
SetupIconFile=..\assets\ravenhud.ico
UninstallDisplayIcon={app}\RavenHud.exe
UninstallDisplayName=RavenHUD
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
LicenseFile=..\LICENSE

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\dist\RavenHUD-win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\RavenHUD"; Filename: "{app}\RavenHud.exe"; WorkingDir: "{app}"; IconFilename: "{app}\RavenHud.exe"
Name: "{autodesktop}\RavenHUD"; Filename: "{app}\RavenHud.exe"; WorkingDir: "{app}"; IconFilename: "{app}\RavenHud.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\RavenHud.exe"; Description: "{cm:LaunchProgram,RavenHUD}"; Flags: nowait postinstall skipifsilent
