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

[Files]
; Self-contained: nothing else to install first. WebView2, which shows the mail, comes with Windows 10 and 11.
Source: "..\publish\stage\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Offered in Windows' Default apps for mailto: links (the user picks it there; nothing is taken over).
Root: HKCU; Subkey: "Software\Classes\MailLabs.mailto"; ValueType: string; ValueName: ""; ValueData: "Mail Labs mailto link"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\MailLabs.mailto"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\MailLabs.mailto\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#AppExe},0"
Root: HKCU; Subkey: "Software\Classes\MailLabs.mailto\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""
Root: HKCU; Subkey: "Software\Clients\Mail\Mail Labs"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Clients\Mail\Mail Labs\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "{#AppName}"
Root: HKCU; Subkey: "Software\Clients\Mail\Mail Labs\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "Mail, contacts and calendar"
Root: HKCU; Subkey: "Software\Clients\Mail\Mail Labs\Capabilities\URLAssociations"; ValueType: string; ValueName: "mailto"; ValueData: "MailLabs.mailto"
Root: HKCU; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "{#AppName}"; ValueData: "Software\Clients\Mail\Mail Labs\Capabilities"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
; An update started from inside the app is silent: start the new version again.
Filename: "{app}\{#AppExe}"; Flags: nowait; Check: WizardSilent

[Code]
{ The running app (often only in the notification area) holds its files open: stop it before replacing them. }
procedure StopApp();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(800);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopApp();
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  StopApp();
  Result := True;
end;
