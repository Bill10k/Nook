; Nook installer. Built by packaging\package.ps1.
#ifndef Version
  #define Version "0.2.0"
#endif
#ifndef NumericVersion
  #define NumericVersion Version
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\Nook-win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts"
#endif

[Setup]
; Never change AppId: it is how upgrades and Installed Apps find the existing installation.
AppId={{6C1E9B4A-3D52-4F7E-9A18-2B7D5E0C4F91}
AppName=Nook
AppVersion={#Version}
AppVerName=Nook {#Version}
AppPublisher=Nook
VersionInfoVersion={#NumericVersion}
DefaultDirName={autopf}\Nook
DisableProgramGroupPage=yes
; Per-user by default; the first dialog offers "install for all users" (Program Files).
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=Nook-Setup-{#Version}
SetupIconFile=..\assets\icon\nook.ico
UninstallDisplayIcon={app}\Nook.exe
UninstallDisplayName=Nook
LicenseFile=..\LICENSE
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Nook"; Filename: "{app}\Nook.exe"
Name: "{autodesktop}\Nook"; Filename: "{app}\Nook.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Nook.exe"; Description: "{cm:LaunchProgram,Nook}"; Flags: nowait postinstall skipifsilent

[Code]
const
  EVENT_MODIFY_STATE = $0002;

function OpenEvent(Access: LongWord; Inherit: LongBool; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Handle: THandle): LongBool;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): LongBool;
  external 'CloseHandle@kernel32.dll stdcall';

// Asks a running Nook to exit, which restores its shelved windows, and waits until it is gone.
// The names match SingleInstance.cs.
function StopNook: Boolean;
var
  Event: THandle;
  Waited: Integer;
begin
  if CheckForMutexes('Nook.SingleInstance') then
  begin
    Event := OpenEvent(EVENT_MODIFY_STATE, False, 'Nook.Exit');
    if Event <> 0 then
    begin
      SetEvent(Event);
      CloseHandle(Event);
    end;
    Waited := 0;
    while CheckForMutexes('Nook.SingleInstance') and (Waited < 200) do
    begin
      Sleep(100);
      Waited := Waited + 1;
    end;
  end;
  Result := not CheckForMutexes('Nook.SingleInstance');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not StopNook then
    Result := 'Nook is still running. Choose Exit Nook from its tray icon, then run Setup again.';
end;

function InitializeUninstall: Boolean;
begin
  Result := StopNook;
  if not Result then
    SuppressibleMsgBox('Nook is still running. Choose Exit Nook from its tray icon, then uninstall again.',
      mbError, MB_OK, IDOK);
end;

function FileMentionsNook(const Path: String): Boolean;
var
  Content: AnsiString;
begin
  Result := LoadStringFromFile(Path, Content) and (Pos('liveshelf-', String(Content)) > 0);
end;

// Claude Code and Codex hooks run the helpers from the data folder, so those stay while a hook refers to them.
procedure RemoveUserData;
var
  Data, Profile: String;
  Found: TFindRec;
begin
  Data := ExpandConstant('{localappdata}\LiveShelf');
  Profile := GetEnv('USERPROFILE');
  if not (FileMentionsNook(Profile + '\.claude\settings.json') or
          FileMentionsNook(Profile + '\.codex\hooks.json') or
          FileMentionsNook(Profile + '\.codex\config.toml')) then
  begin
    DelTree(Data, True, True, True);
    exit;
  end;

  if FindFirst(Data + '\*', Found) then
  try
    repeat
      if (Found.Name <> '.') and (Found.Name <> '..') and (Pos('liveshelf-', Lowercase(Found.Name)) <> 1) then
      begin
        if Found.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0 then
          DelTree(Data + '\' + Found.Name, True, True, True)
        else
          DeleteFile(Data + '\' + Found.Name);
      end;
    until not FindNext(Found);
  finally
    FindClose(Found);
  end;
end;

// Removes "Start with Windows" only when it points at this installation (a portable copy keeps its own).
// Upgrades never touch it.
procedure RemoveStartupEntry;
var
  Command: String;
begin
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Nook', Command) and
     (CompareText(Command, '"' + ExpandConstant('{app}\Nook.exe') + '"') = 0) then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Nook');
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run', 'Nook');
  end;
end;

// Settings and logs are kept unless the user says otherwise (or passes /REMOVEDATA).
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Remove: Boolean;
  I: Integer;
begin
  if CurUninstallStep = usUninstall then
    RemoveStartupEntry;
  if CurUninstallStep <> usPostUninstall then
    exit;

  Remove := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/REMOVEDATA') = 0 then
      Remove := True;

  if not Remove and not UninstallSilent and DirExists(ExpandConstant('{localappdata}\LiveShelf')) then
    Remove := MsgBox('Also delete your Nook settings and logs?' + #13#10 + #13#10 +
      'Choose No to keep them for a later install or a portable copy.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;

  if Remove then
    RemoveUserData;
end;
