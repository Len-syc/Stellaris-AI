#define MyAppName "Stellaris AI Bridge"
#define MyAppVersion "0.4.0"
#define MyAppPublisher "Stellaris AI Bridge"
#define MyAppExeName "StellarisAIBridge.exe"
#define SourceDir "..\artifacts\release-staging"
#define OutputDir "..\artifacts\releases\v0.4.0"
#define WikiSourceDir "..\artifacts\release-staging\Wiki"
#define WikiDestDir "D:\Stellari\Wiki"

[Setup]
AppId={{AFB6C4F6-F0FB-41D9-AAE0-2D9E3D5B8170}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=Stellaris-AI-Bridge-Setup-v{#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupLogging=yes

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加快捷方式："; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "Wiki\*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#WikiSourceDir}\*"; DestDir: "{#WikiDestDir}"; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent
