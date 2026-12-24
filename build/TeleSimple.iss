; TeleSimple — per-user installer (no administrator rights needed).
; Built by build/publish.ps1:  ISCC /DPublishDir=... /DOutputDir=... TeleSimple.iss

#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\dist"
#endif
#define AppVersion "0.9.0-beta.12"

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
const
  EmojiFontUrl = 'https://github.com/samuelngs/apple-emoji-ttf/releases/download/macos-26-20260722-484daf4e/AppleColorEmoji-Windows.ttf';
  EmojiFontSha256 = '18e48f1785564fbf511241e0963b265057bfe742036d8543406c6ce07e48ec0b';
  EmojiFontName = 'AppleColorEmoji-Windows.ttf';

var
  RemoveUserData: Boolean;
  EmojiDownloadPage: TDownloadWizardPage;
  EmojiFontDownloaded: Boolean;

procedure InitializeWizard;
begin
  CreateOutputMsgMemoPage(wpSelectTasks,
    'Apple Color Emoji',
    'Setup downloads this font every time it runs (about 256 MB).',
    'Please read this notice, then click Next to continue.',
    'TeleSimple displays emoji using Apple Color Emoji, downloaded from the third-party project samuelngs/apple-emoji-ttf on GitHub:' + #13#10 + #13#10 +
    EmojiFontUrl + #13#10 + #13#10 +
    'Apple Color Emoji and its artwork are copyright Apple Inc. TeleSimple is not affiliated with, endorsed by or licensed by Apple, ' +
    'and the font is not included in this installer. Apple''s license terms may restrict its use on non-Apple devices. ' +
    'By continuing, you choose to download and use it at your own risk and responsibility.' + #13#10 + #13#10 +
    'The font is stored only in TeleSimple''s data folder and is not installed in Windows. ' +
    'If the download fails, TeleSimple uses the Windows emoji font and tries again when it starts.');
  EmojiDownloadPage := CreateDownloadPage('Downloading Apple Color Emoji', 'Getting the emoji font for TeleSimple (about 256 MB).', nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID <> wpReady then Exit;
  EmojiDownloadPage.Clear;
  EmojiDownloadPage.Add(EmojiFontUrl, EmojiFontName, EmojiFontSha256);
  EmojiDownloadPage.Show;
  try
    try
      EmojiDownloadPage.Download;
      EmojiFontDownloaded := True;
    except
      Log('Emoji font download failed: ' + GetExceptionMessage);
      if not EmojiDownloadPage.AbortedByUser then
        SuppressibleMsgBox('The Apple emoji font could not be downloaded. TeleSimple will install anyway and try again when it starts.',
          mbInformation, MB_OK, IDOK);
    end;
  finally
    EmojiDownloadPage.Hide;
  end;
end;

{ Runs after the app is closed, so the old font isn't in use. }
procedure InstallEmojiFont;
var
  Dir, Source, Target, Incoming: String;
begin
  Dir := ExpandConstant('{localappdata}\TeleSimple\fonts');
  Source := ExpandConstant('{tmp}\' + EmojiFontName);
  Target := Dir + '\' + EmojiFontName;
  Incoming := Target + '.new';
  if not ForceDirectories(Dir) then begin
    Log('Could not create ' + Dir);
    Exit;
  end;
  DeleteFile(Incoming);
  if not RenameFile(Source, Incoming) then
    if not FileCopy(Source, Incoming, False) then begin
      Log('Could not store the emoji font');
      Exit;
    end;
  if FileExists(Target) and not DeleteFile(Target) then begin
    Log('The existing emoji font is in use; keeping it');
    DeleteFile(Incoming);
    Exit;
  end;
  if not RenameFile(Incoming, Target) then Log('Could not move the emoji font into place');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and EmojiFontDownloaded then InstallEmojiFont;
end;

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
