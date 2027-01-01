#define MyAppName "Stellaris AI Bridge"
#define MyAppVersion "0.4.0"
#define MyAppPublisher "Stellaris AI Bridge"
#define MyAppExeName "StellarisAIBridge.exe"
#define SourceDir "..\artifacts\release-staging"
#define OutputDir "..\artifacts\releases\v0.4.0"
#define WikiSourceDir "..\artifacts\release-staging\Wiki"
#define LegacyWikiDir "D:\Stellari\Wiki"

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
Source: "{#WikiSourceDir}\*"; DestDir: "{code:GetWikiDirectory}"; Flags: recursesubdirs createallsubdirs onlyifdoesntexist uninsneveruninstall; Check: ShouldSeedWiki

[Registry]
; Retained across uninstall/reinstall, just like the Wiki data itself.
Root: HKCU; Subkey: "Software\StellarisAIBridge"; ValueType: string; ValueName: "WikiRoot"; ValueData: "{code:GetWikiDirectory}"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
var
  WikiPage: TInputDirWizardPage;
  SeedWiki: Boolean;
  SeedDecisionReady: Boolean;

procedure InitializeWizard;
var
  DefaultRoot, PreviousRoot: String;
begin
  DefaultRoot := '{#LegacyWikiDir}';
  if RegQueryStringValue(HKCU, 'Software\StellarisAIBridge', 'WikiRoot', PreviousRoot) then
  begin
    if Trim(PreviousRoot) <> '' then
      DefaultRoot := PreviousRoot;
  end
  else if not DirExists(AddBackslash(ExtractFileDrive(DefaultRoot))) then
    DefaultRoot := ExpandConstant('{localappdata}\StellarisAIBridge\Wiki');

  WikiPage := CreateInputDirPage(wpSelectDir, '选择 Wiki 数据目录',
    '本地 Wiki / Knowledge 数据位置',
    '已有非空目录将原样保留；只在不存在或空目录时安装随附数据。更改目录不会迁移原有数据。',
    False, '');
  WikiPage.Add('');
  { A silent install can explicitly select a directory without editing appsettings. }
  WikiPage.Values[0] := ExpandConstant('{param:WIKIDIR|}');
  if Trim(WikiPage.Values[0]) = '' then WikiPage.Values[0] := DefaultRoot;
end;

function GetWikiDirectory(Param: String): String;
begin
  Result := RemoveBackslashUnlessRoot(ExpandFileName(Trim(WikiPage.Values[0])));
end;

function CanSeedDirectory(const DirectoryName: String): Boolean;
var
  Entry: TFindRec;
begin
  Result := False;
  if FileExists(DirectoryName) then Exit;
  if not DirExists(DirectoryName) then
  begin
    Result := True;
    Exit;
  end;
  { If enumeration fails, fail closed: don't touch the existing directory. }
  if not FindFirst(AddBackslash(DirectoryName) + '*', Entry) then Exit;
  try
    repeat
      if (Entry.Name <> '.') and (Entry.Name <> '..') then Exit;
    until not FindNext(Entry);
    Result := True;
  finally
    FindClose(Entry);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  RawDirectory, WikiDirectory, AppDirectory: String;
begin
  Result := '';
  SeedWiki := False;
  SeedDecisionReady := False;
  RawDirectory := Trim(WikiPage.Values[0]);
  { Restrict the installer to an absolute drive path; never infer a relative destination. }
  if Length(RawDirectory) < 4 then
  begin
    Result := 'Wiki 目录必须是非根目录的绝对磁盘路径。';
    Exit;
  end;
  if (RawDirectory[2] <> ':') or (RawDirectory[3] <> '\') then
  begin
    Result := 'Wiki 目录必须是非根目录的绝对磁盘路径。';
    Exit;
  end;
  WikiDirectory := GetWikiDirectory('');
  AppDirectory := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  if (Length(WikiDirectory) < 4) or FileExists(WikiDirectory) or
     (Pos(Lowercase(AddBackslash(WikiDirectory)), Lowercase(AddBackslash(AppDirectory))) = 1) or
     (Pos(Lowercase(AddBackslash(AppDirectory)), Lowercase(AddBackslash(WikiDirectory))) = 1) then
  begin
    Result := 'Wiki 目录无效，或与应用安装目录重叠。请选择独立目录。';
    Exit;
  end;
  { Decide once before any extraction: do not mix a new bundle with existing sources/indexes. }
  SeedWiki := CanSeedDirectory(WikiDirectory);
  SeedDecisionReady := True;
  if not SeedWiki then Log('Preserving existing Wiki directory: ' + WikiDirectory);
end;

function ShouldSeedWiki: Boolean;
begin
  { Before PrepareToInstall, checks may be used for disk-space estimation.
    At extraction use the single decision made before any file was installed. }
  if SeedDecisionReady then Result := SeedWiki
  else Result := True;
end;
