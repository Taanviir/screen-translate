; Built by installer/build.sh, which passes Version, Source and Output.
[Setup]
AppId={{6E1B7C5E-3C0B-4C1D-9A57-2F6A5B1D8E40}
AppName=Screen Translate
AppVersion={#Version}
AppPublisher=Taanviir
AppPublisherURL=https://github.com/Taanviir/screen-translate
DefaultDirName={localappdata}\Programs\ScreenTranslate
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
SetupIconFile={#Source}\..\app.ico
UninstallDisplayIcon={app}\ScreenTranslate.exe
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
CloseApplications=no
OutputDir={#Output}
OutputBaseFilename=ScreenTranslate-{#Version}-setup

[Tasks]
Name: startup; Description: "Start with Windows"; Flags: unchecked
Name: desktop; Description: "Add a desktop shortcut"; Flags: unchecked

[InstallDelete]
Type: files; Name: "{app}\*.lib"

[Files]
Source: "{#Source}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{autoprograms}\Screen Translate"; Filename: "{app}\ScreenTranslate.exe"
Name: "{autodesktop}\Screen Translate"; Filename: "{app}\ScreenTranslate.exe"; Tasks: desktop

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "ScreenTranslate"; ValueData: """{app}\ScreenTranslate.exe"" --background"; Tasks: startup
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "ScreenTranslate"; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\ScreenTranslate.exe"; Description: "Open Screen Translate"; Flags: nowait postinstall skipifsilent

[Code]
{ The app lives in the tray, so there is no window for Setup to ask to close. }
procedure CloseApp;
var
  Code: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/f /im ScreenTranslate.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  if Code = 0 then Sleep(1000);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  CloseApp;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Data: String;
begin
  if Step = usUninstall then CloseApp;
  Data := ExpandConstant('{localappdata}\ScreenTranslate');
  if (Step = usPostUninstall) and DirExists(Data) then
    if SuppressibleMsgBox('Also delete the downloaded models and your settings? They take up about 1.5 GB.', mbConfirmation, MB_YESNO, IDNO) = IDYES then
      DelTree(Data, True, True, True);
end;
