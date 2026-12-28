; Inno Setup script for Mail Labs. Build it through build-release.ps1, which publishes the app first and passes the version in.

#define AppName "Mail Labs"
#define AppExe "MailLabs.exe"
#define AppPublisher "Protagonist Labs"

#ifndef AppVersion
  #define AppVersion "0.9.0"
#endif

[Setup]
; Never change AppId: it is what ties an update to the installation it replaces.
AppId={{9AFE8BC5-12DF-4746-9E2A-7D1A41DC1CE1}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=https://github.com/limburatorul/mail-labs
VersionInfoVersion={#AppVersion}
; For this Windows user, in %LocalAppData%\Programs: no UAC prompt, so the app can update itself silently.
PrivilegesRequired=lowest
DefaultDirName={autopf}\ProtagonistLabs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=force
RestartApplications=no
OutputDir=..\publish
OutputBaseFilename=MailLabs-v{#AppVersion}-setup
SetupIconFile=..\assets\maillabs.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; the build passes the "certum" sign tool when the certificate is there; Inno signs the installer and the uninstaller
#ifdef Signed
SignTool=certum
SignedUninstaller=yes
#endif
; The "path" task changes this user's PATH: Windows is told when Setup or the uninstaller ends, so new consoles see it.
ChangesEnvironment=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "it"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "pl"; MessagesFile: "compiler:Languages\Polish.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"
; Inno Setup ships no Chinese: on a Chinese Windows Setup is in English.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
; mail-labs.exe, the command line for a console, is installed either way; this only makes it found by its short name.
Name: "path"; Description: "{cm:AddToPath}"; Flags: unchecked

[CustomMessages]
en.AddToPath=Add mail-labs to PATH (for scripts)
de.AddToPath=mail-labs zu PATH hinzufügen (für Skripte)
es.AddToPath=Añadir mail-labs a PATH (para scripts)
fr.AddToPath=Ajouter mail-labs à PATH (pour les scripts)
it.AddToPath=Aggiungi mail-labs a PATH (per gli script)
ja.AddToPath=mail-labs を PATH に追加する (スクリプト用)
pl.AddToPath=Dodaj mail-labs do zmiennej PATH (dla skryptów)
ru.AddToPath=Добавить mail-labs в PATH (для скриптов)
tr.AddToPath=mail-labs'i PATH'e ekle (betikler için)

[Files]
; Self-contained: nothing else to install first. WebView2, which shows the mail, comes with Windows 10 and 11.
Source: "..\publish\stage\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; what a silent install starts when the app sat in the notification area: explorer.exe passes no arguments, a shortcut does
Name: "{app}\{#AppName} tray"; Filename: "{app}\{#AppExe}"; Parameters: "--tray"
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Offered in Windows' Default apps for mailto: links (the user picks it there; nothing is taken over).
Root: HKCU; Subkey: "Software\Classes\MailLabs.mailto"; ValueType: string; ValueName: ""; ValueData: "Mail Labs mailto link"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\MailLabs.mailto"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\MailLabs.mailto\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#AppExe},0"
Root: HKCU; Subkey: "Software\Classes\MailLabs.mailto\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""
; And for webcal: links (calendar subscriptions), the same way.
Root: HKCU; Subkey: "Software\Classes\MailLabs.webcal"; ValueType: string; ValueName: ""; ValueData: "Mail Labs calendar subscription"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\MailLabs.webcal"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\MailLabs.webcal\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#AppExe},0"
Root: HKCU; Subkey: "Software\Classes\MailLabs.webcal\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""
Root: HKCU; Subkey: "Software\Clients\Mail\Mail Labs"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Clients\Mail\Mail Labs\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "{#AppName}"
Root: HKCU; Subkey: "Software\Clients\Mail\Mail Labs\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "Mail, contacts and calendar"
Root: HKCU; Subkey: "Software\Clients\Mail\Mail Labs\Capabilities\URLAssociations"; ValueType: string; ValueName: "mailto"; ValueData: "MailLabs.mailto"
Root: HKCU; Subkey: "Software\Clients\Mail\Mail Labs\Capabilities\URLAssociations"; ValueType: string; ValueName: "webcal"; ValueData: "MailLabs.webcal"
Root: HKCU; Subkey: "Software\Clients\Mail\Mail Labs\Capabilities\URLAssociations"; ValueType: string; ValueName: "webcals"; ValueData: "MailLabs.webcal"
Root: HKCU; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "{#AppName}"; ValueData: "Software\Clients\Mail\Mail Labs\Capabilities"; Flags: uninsdeletevalue

[Run]
; Through explorer.exe, so that the app starts as the signed-in user even when Setup runs elevated, as Launchpad runs it.
Filename: "{win}\explorer.exe"; Parameters: """{app}\{#AppExe}"""; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent runasoriginaluser
; An update started from inside the app is silent: start the new version again.
Filename: "{win}\explorer.exe"; Parameters: """{app}\{#AppExe}"""; Flags: nowait runasoriginaluser; Check: ComesBackOpen
Filename: "{win}\explorer.exe"; Parameters: """{app}\{#AppName} tray.lnk"""; Flags: nowait runasoriginaluser; Check: ComesBackInTray

[Code]
{ How the app was before Setup closed it, so that a silent install (the app's own update, or Launchpad's) leaves it the same
  way: a window comes back as a window, an app that sat in the notification area goes back there, a closed one stays closed. }
function FindWindowExW(Parent, After: HWND; ClassName, Title: Cardinal): HWND; external 'FindWindowExW@user32.dll stdcall';
function IsWindowVisible(Wnd: HWND): BOOL; external 'IsWindowVisible@user32.dll stdcall';
function GetWindowTextLengthW(Wnd: HWND): Integer; external 'GetWindowTextLengthW@user32.dll stdcall';
function GetWindowLongW(Wnd: HWND; Index: Integer): Longint; external 'GetWindowLongW@user32.dll stdcall';
function GetWindowThreadProcessId(Wnd: HWND; var ProcessId: Cardinal): Cardinal; external 'GetWindowThreadProcessId@user32.dll stdcall';
function OpenProcess(Access: Cardinal; Inherit: BOOL; ProcessId: Cardinal): THandle; external 'OpenProcess@kernel32.dll stdcall';
function QueryFullProcessImageNameW(Process: THandle; Flags: Cardinal; Name: String; var Size: Cardinal): BOOL; external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL; external 'CloseHandle@kernel32.dll stdcall';

var
  WasRunning, WasOpen: Boolean;

procedure NoteWindows(Exe: String);
var
  Wnd: HWND;
  ProcessId, Size: Cardinal;
  Process: THandle;
  Name: String;
begin
  Wnd := FindWindowExW(0, 0, 0, 0);
  while Wnd <> 0 do
  begin
    ProcessId := 0;
    GetWindowThreadProcessId(Wnd, ProcessId);
    Process := OpenProcess($1000, False, ProcessId);  { PROCESS_QUERY_LIMITED_INFORMATION }
    if Process <> 0 then
    begin
      Size := 1024;
      Name := StringOfChar(' ', Size);
      if QueryFullProcessImageNameW(Process, 0, Name, Size) then if CompareText(ExtractFileName(Copy(Name, 1, Size)), Exe) = 0 then
      begin
        WasRunning := True;
        { on the screen or minimized, with a title, and not a tool window (a flyout, a tooltip, a desktop widget) }
        if IsWindowVisible(Wnd) then if (GetWindowTextLengthW(Wnd) > 0) and ((GetWindowLongW(Wnd, -20) and $80) = 0) then WasOpen := True;
      end;
      CloseHandle(Process);
    end;
    Wnd := FindWindowExW(0, Wnd, 0, 0);
  end;
end;

function ComesBackOpen(): Boolean;
begin
  Result := WizardSilent and WasOpen;
end;

function ComesBackInTray(): Boolean;
begin
  Result := WizardSilent and WasRunning and not WasOpen;
end;

var
  Stopped, Installed: Boolean;   { the app was stopped for a silent update; the new files are in }

{ The running app (often only in the notification area) holds its files open: stop it before replacing them. }
procedure StopApp();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe} /IM mail-labs.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(800);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  NoteWindows('{#AppExe}');
  { a command (--do, a script's) is MailLabs.exe too: without the app's mutex (Automation.MutexName) it was not running }
  if not CheckForMutexes('Global\MailLabs.Single-' + GetUserNameString) then
  begin
    WasRunning := False;
    WasOpen := False;
  end;
  StopApp();
  Stopped := WizardSilent;
  Result := '';
end;

{ A silent Setup (the app's own update) that ends without installing, a file it could not replace say, has still stopped
  the app: start the copy that is there again, and it offers the update as before. }
procedure DeinitializeSetup();
var
  Again: String;
  ResultCode: Integer;
begin
  if Stopped and WasRunning and not Installed and FileExists(ExpandConstant('{app}\{#AppExe}')) then
  begin
    Again := ExpandConstant('{app}\{#AppName} tray.lnk');
    if WasOpen or not FileExists(Again) then Again := ExpandConstant('{app}\{#AppExe}');
    ExecAsOriginalUser(ExpandConstant('{win}\explorer.exe'), '"' + Again + '"', '', SW_SHOWNORMAL, ewNoWait, ResultCode);
  end;
end;

function InitializeUninstall(): Boolean;
begin
  StopApp();
  Result := True;
end;

{ "Add mail-labs to PATH": the app's folder in this user's own PATH (HKCU\Environment), never the machine's.
  Put there once however often Setup runs (every update runs it again), taken out by the uninstaller. The value is
  written only when it has to change, keeps its type, and is left alone when it can't be read as text. }
procedure UserPath(Add: Boolean);
var
  Dir, Old, Rest, Item, Kept: String;
  P: Integer;
  Found: Boolean;
begin
  Dir := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  Old := '';
  if not RegQueryStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', Old) then
  begin
    if RegValueExists(HKEY_CURRENT_USER, 'Environment', 'Path') then Exit;
    Old := '';
  end;
  Rest := Old;
  Kept := '';
  Found := False;
  while Rest <> '' do
  begin
    P := Pos(';', Rest);
    if P = 0 then P := Length(Rest) + 1;
    Item := Copy(Rest, 1, P - 1);
    Rest := Copy(Rest, P + 1, MaxInt);
    if CompareText(RemoveBackslashUnlessRoot(Trim(Item)), Dir) = 0 then
      Found := True
    else if Trim(Item) <> '' then
    begin
      if Kept <> '' then Kept := Kept + ';';
      Kept := Kept + Item;
    end;
  end;
  if Add = Found then Exit;
  if Add then
  begin
    if Kept <> '' then Kept := Kept + ';';
    Kept := Kept + Dir;
  end;
  if Kept = '' then
    RegDeleteValue(HKEY_CURRENT_USER, 'Environment', 'Path')
  else if Old = '' then
    RegWriteExpandStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', Kept)
  else
    RegWriteStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', Kept);   { stays REG_EXPAND_SZ when it was }
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then Installed := True;
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('path') then UserPath(True);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then UserPath(False);
end;
