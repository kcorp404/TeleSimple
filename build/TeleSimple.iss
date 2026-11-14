; TeleSimple — per-user installer (no administrator rights needed).
; Built by build/publish.ps1:  ISCC /DPublishDir=... /DOutputDir=... TeleSimple.iss

#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\dist"
#endif
#define AppVersion "0.9.0-beta.1"

[Setup]
AppId={{6E3C1F0A-5B7D-4C1E-9A44-2E7A5D3B9C11}
AppName=TeleSimple
AppVersion={#AppVersion}
AppVerName=TeleSimple {#AppVersion}
AppPublisher=TeleSimple (unofficial Telegram client)
AppComments=Unofficial Telegram client for Windows built on TDLib. Not affiliated with Telegram.
DefaultDirName={localappdata}\Programs\TeleSimple
DefaultGroupName=TeleSimple
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=TeleSimple-{#AppVersion}-win-x64-setup
SetupIconFile=..\src\TeleSimple.App\Assets\TeleSimple.ico
UninstallDisplayIcon={app}\TeleSimple.exe
UninstallDisplayName=TeleSimple
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
LicenseFile=..\LICENSE-NOTICE.txt

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked
Name: "autostart"; Description: "Start TeleSimple when I sign in to Windows"; GroupDescription: "Startup:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\TeleSimple"; Filename: "{app}\TeleSimple.exe"; AppUserModelID: "TeleSimple.Desktop"; Comment: "Unofficial Telegram client"
Name: "{userdesktop}\TeleSimple"; Filename: "{app}\TeleSimple.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TeleSimple"; ValueData: """{app}\TeleSimple.exe"" --autostart"; Tasks: autostart; Flags: uninsdeletevalue
; Remove the startup entry on uninstall even if it was enabled later from Settings.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "TeleSimple"; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\TeleSimple.exe"; Description: "Launch TeleSimple"; Flags: nowait postinstall skipifsilent

[Code]
var
  RemoveUserData: Boolean;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  RemoveUserData := MsgBox('Also delete your TeleSimple data on this PC?' + #13#10 + #13#10 +
    'This signs you out on this PC and removes cached messages and media, settings and logs from ' +
    ExpandConstant('{localappdata}\TeleSimple') + '.' + #13#10 +
    'Your Telegram account and cloud chats are not affected.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and RemoveUserData then
    DelTree(ExpandConstant('{localappdata}\TeleSimple'), True, True, True);
end;
