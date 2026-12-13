#define MyAppName "Phone Link"
#define MyAppVersion "0.1.0"
#define MyAppPublisher "Phone Link contributors"

[Setup]
AppId={{B97C9F13-72E2-4F91-9E31-ACD891B11F42}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\Phone Link
DefaultGroupName=Phone Link
OutputDir=..\installer-output
OutputBaseFilename=PhoneLink-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64
PrivilegesRequired=admin
UninstallDisplayIcon={app}\PhoneLink.exe

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Phone Link"; Filename: "{app}\PhoneLink.exe"
Name: "{autodesktop}\Phone Link"; Filename: "{app}\PhoneLink.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительные задачи:"

[Run]
Filename: "{app}\PhoneLink.exe"; Description: "Запустить Phone Link"; Flags: nowait postinstall skipifsilent
