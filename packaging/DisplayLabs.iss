; Inno Setup script for Display Labs, modelled on Event Labs'. Build it through build-release.ps1, which publishes
; the app first and passes the version in.
;
; Up to 1.0.1 Display Labs installed Spanwyse.exe beside it for wallpapers; since 1.1.0 they are part of
; DisplayLabs.exe, and an update removes the old Spanwyse.exe and its shortcut.

#define AppName "Display Labs"
#define AppExe "DisplayLabs.exe"
#define AppPublisher "Protagonist Labs"
#define RunKey "Software\Microsoft\Windows\CurrentVersion\Run"

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
; Never change AppId: it is what ties an update to the installation it replaces.
AppId={{914D696E-F745-463C-BBEF-9C0E0BFEAEEB}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersion}
; Per machine, in the studio's common folder: installing and every update ask for UAC.
PrivilegesRequired=admin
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
; "Start with Windows" is the signed-in user's Run key, the same one the app's own checkbox writes.
UsedUserAreasWarning=no
OutputDir=..\publish
OutputBaseFilename=DisplayLabs-v{#AppVersion}-setup
SetupIconFile=..\assets\displaylabs.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; the build passes the "certum" sign tool when the certificate is there; Inno signs the installer and the uninstaller
#ifdef Signed
SignTool=certum
SignedUninstaller=yes
#endif

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "it"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "pl"; MessagesFile: "compiler:Languages\Polish.isl"
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"
; Inno Setup ships no Chinese: on a Chinese Windows Setup is in English.

[CustomMessages]
; The app itself is in English for now, so its one Setup line is too.
StartWithWindows=Start Display Labs with Windows (it has to be running when a game changes the resolution)

[Tasks]
Name: "startup"; Description: "{cm:StartWithWindows}"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; self-contained: nothing else to install first
Source: "..\publish\stage\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "README.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[InstallDelete]
Type: files; Name: "{app}\Spanwyse.exe"
Type: files; Name: "{group}\Spanwyse.lnk"

[Registry]
Root: HKCU; Subkey: "{#RunKey}"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExe}"" --tray"; Tasks: startup

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent runasoriginaluser
; An update from inside the app is silent: start the new version again, as the user and not elevated (through
; explorer.exe, because runasoriginaluser alone only works when Setup asked for UAC itself).
Filename: "{win}\explorer.exe"; Parameters: """{app}\{#AppExe}"""; Flags: nowait runasoriginaluser; Check: WizardSilent

[Code]
{ Files a running program holds open cannot be replaced: stop them first (they may be in the tray; Spanwyse.exe from 1.0.x too). }
procedure StopApps();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM Spanwyse.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1000);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopApps();
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  StopApps();
  Result := True;
end;

{ Updating from 1.0.x: Spanwyse.exe is gone, so if it started with Windows from here, Display Labs (which now runs the
  wallpapers) starts instead. }
procedure CurStepChanged(CurStep: TSetupStep);
var
  Line: String;
begin
  if CurStep <> ssPostInstall then Exit;
  if RegQueryStringValue(HKCU, '{#RunKey}', 'Spanwyse', Line) and (Pos(Lowercase(ExpandConstant('{app}')), Lowercase(Line)) > 0) then
  begin
    RegDeleteValue(HKCU, '{#RunKey}', 'Spanwyse');
    RegWriteStringValue(HKCU, '{#RunKey}', '{#AppName}', '"' + ExpandConstant('{app}\{#AppExe}') + '" --tray');
  end;
end;

{ "Start with Windows" switched on from inside either program would point at deleted files. Spanwyse's entry is
  removed only when it is this copy's: a Spanwyse installed on its own elsewhere keeps starting. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Line: String;
begin
  if CurUninstallStep <> usPostUninstall then Exit;
  RegDeleteValue(HKCU, '{#RunKey}', '{#AppName}');
  if RegQueryStringValue(HKCU, '{#RunKey}', 'Spanwyse', Line) and (Pos(Lowercase(ExpandConstant('{app}')), Lowercase(Line)) > 0) then
    RegDeleteValue(HKCU, '{#RunKey}', 'Spanwyse');
end;

{ A silent Setup (the app's own update) that ends without installing, a file it could not replace say, has already closed
  the app: start the copy that is there again, and it offers the update as before. }
var
  UpdateBegun, UpdateIsIn: Boolean;

<event('InitializeWizard')>
procedure NoteBegun();
begin
  UpdateBegun := WizardSilent;
end;

<event('CurStepChanged')>
procedure NoteInstalled(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then UpdateIsIn := True;
end;

<event('DeinitializeSetup')>
procedure StartAgain();
var
  ResultCode: Integer;
begin
  if UpdateBegun and not UpdateIsIn and FileExists(ExpandConstant('{app}\{#AppExe}')) then
  begin
    ExecAsOriginalUser(ExpandConstant('{win}\explorer.exe'), '"' + ExpandConstant('{app}\{#AppExe}') + '"', '', SW_SHOWNORMAL, ewNoWait, ResultCode);
  end;
end;
