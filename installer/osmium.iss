; Osmium installer (Inno Setup 6.4+). Built by CI:
;   ISCC /DAppVersion=1.2.3 /DNumericVersion=1.2.3.0 /DArch=x64 /DRequiredInnoVersion=6.7.1 installer\osmium.iss
; Expects the program folder build\publish.ps1 writes at ..\artifacts\publish\win-<Arch>: the tray process and the
; window (native code), the command-line tool (self-contained) and their notices.

#ifndef AppVersion
  #define AppVersion "0.0.0-dev"
#endif
#ifndef NumericVersion
  #define NumericVersion "0.0.0.0"
#endif
#ifndef Arch
  #define Arch "x64"
#endif
; Release builds pass /DRequiredInnoVersion=x.y.z: any other compiler stops here, naming its own version.
#ifdef RequiredInnoVersion
  #if DecodeVer(Ver) != RequiredInnoVersion
    #expr Error("This installer is built with Inno Setup " + RequiredInnoVersion + ", not " + DecodeVer(Ver) + ".")
  #endif
#endif
; The tray executable: setup starts it, stops it, registers Explorer verbs with it and opens firewall rules for it.
; This is its only mention in the script.
#define AppExe "Osmium.App.exe"
; The window process, started by the tray only. Setup never starts it; the checks that close Osmium look for it too,
; since a window can outlive a tray that crashed (the tray's --quit ends it then).
#define WindowExe "Osmium.Window.exe"
#define CliExe "osmium.exe"
#define SourceDir "..\artifacts\publish\win-" + Arch
; Where Windows lists this installation (AppId below, with "_is1"): the same key under HKLM for all users, HKCU per user.
#define UninstallKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\{4D1B6E1C-7A0F-4E7B-9C1E-2B6F0A9E5D31}_is1"

[Setup]
; Never change AppId: it is how upgrades find the previous installation.
AppId={{4D1B6E1C-7A0F-4E7B-9C1E-2B6F0A9E5D31}
AppName=Osmium
AppVersion={#AppVersion}
AppVerName=Osmium {#AppVersion}
AppPublisher=Osmium contributors
AppComments=Maximum-ratio file compressor
VersionInfoVersion={#NumericVersion}
DefaultDirName={autopf}\Osmium
DefaultGroupName=Osmium
DisableProgramGroupPage=yes
; Per-user by default (no admin prompt); the user may choose an all-users install.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog commandline
#if Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
MinVersion=10.0.17763
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
LZMAUseSeparateProcess=yes
OutputDir=..\artifacts\installer
OutputBaseFilename=Osmium-{#AppVersion}-win-{#Arch}-setup
SetupIconFile=..\assets\osmium.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName=Osmium
; The program folder's copy of the license: build\publish.ps1 gives it the UTF-8 byte order mark without which setup
; would read the text as ANSI.
LicenseFile={#SourceDir}\LICENSE.txt
ChangesAssociations=yes
ChangesEnvironment=yes
CloseApplications=force
RestartApplications=no
SetupMutex=OsmiumSetup,Global\OsmiumSetup
#ifdef SignToolName
SignTool={#SignToolName}
SignedUninstaller=yes
#endif

[Messages]
LicenseLabel3=Please read the following License Agreement. It covers Osmium itself; the third-party components that ship with it keep their own licenses, which THIRD-PARTY-NOTICES.txt in the installation folder lists in full. You must accept the terms of this agreement before continuing with the installation.

[Tasks]
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: startup; Description: "Start Osmium in the notification area when I sign in"; GroupDescription: "Integration:"
Name: contextmenu; Description: "Add Osmium to the Explorer menu of files, folders and archives"; GroupDescription: "Integration:"
Name: assoc; Description: "Open .osa archives with Osmium"; GroupDescription: "Integration:"
Name: sendto; Description: "Add Osmium to the ""Send to"" menu"; GroupDescription: "Integration:"; Flags: unchecked; Check: not IsAdminInstallMode
Name: addtopath; Description: "Add the 'osmium' command-line tool to PATH"; GroupDescription: "Command line:"; Flags: unchecked
Name: firewall; Description: "Allow other PCs on private networks to use this PC as a cluster worker (firewall rules for Osmium and the 'osmium' command)"; GroupDescription: "Cluster:"; Flags: unchecked; Check: IsAdminInstallMode

[InstallDelete]
; Files Osmium 0.1.1 and the earlier Windows Forms builds shipped and this version does not: the app's own assemblies,
; their debug symbols and the Windows Desktop runtime with its translations. Setup never removes files it does not
; install, so an upgrade deletes them here, after Osmium was closed (PrepareToInstall) and before the new files are
; copied. Each entry applies only when the folder holds such a build (HadWindowsFormsBuild): a fresh install, also into
; a folder other programs use, deletes nothing. No file this version ships is named (build\publish.ps1 checks the
; folder against this list).
Type: files; Name: "{app}\Accessibility.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\Microsoft.VisualBasic.Forms.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\Microsoft.Win32.Registry.AccessControl.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\Microsoft.Win32.SystemEvents.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\Osmium.App.deps.json"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\Osmium.App.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\Osmium.App.runtimeconfig.json"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.CodeDom.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Configuration.ConfigurationManager.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Design.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Diagnostics.EventLog.Messages.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Diagnostics.EventLog.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Diagnostics.PerformanceCounter.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.DirectoryServices.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Drawing.Common.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Drawing.Design.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Formats.Nrbf.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.IO.Packaging.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Private.Windows.Core.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Private.Windows.GdiPlus.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Resources.Extensions.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Security.Cryptography.Pkcs.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Security.Cryptography.ProtectedData.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Security.Cryptography.Xml.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Security.Permissions.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Windows.Extensions.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Windows.Forms.Design.Editors.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Windows.Forms.Design.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Windows.Forms.Primitives.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\System.Windows.Forms.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\Osmium.App.pdb"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\Osmium.Core.pdb"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\Osmium.Desktop.pdb"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\osmium.pdb"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\cs\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\cs\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\cs"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\de\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\de\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\de"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\es\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\es\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\es"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\fr\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\fr\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\fr"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\it\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\it\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\it"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\ja\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\ja\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\ja"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\ko\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\ko\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\ko"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\pl\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\pl\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\pl"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\pt-BR\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\pt-BR\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\pt-BR"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\ru\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\ru\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\ru"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\tr\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\tr\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\tr"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\zh-Hans\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\zh-Hans\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\zh-Hans"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\zh-Hant\System.Windows.Forms*.resources.dll"; Check: HadWindowsFormsBuild
Type: files; Name: "{app}\zh-Hant\Microsoft.VisualBasic.Forms.resources.dll"; Check: HadWindowsFormsBuild
Type: dirifempty; Name: "{app}\zh-Hant"; Check: HadWindowsFormsBuild

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\assets\archive.ico"; DestDir: "{app}\icons"; Flags: ignoreversion
Source: "..\assets\osmium.ico"; DestDir: "{app}\icons"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion isreadme
Source: "close-running.ps1"; Flags: dontcopy
Source: "files-in-use.ps1"; Flags: dontcopy
; The uninstaller holds no packed files: an all-users install keeps its own copies, in a folder only administrators change.
Source: "close-running.ps1"; DestDir: "{app}"; Flags: ignoreversion; Check: IsAdminInstallMode
Source: "files-in-use.ps1"; DestDir: "{app}"; Flags: ignoreversion; Check: IsAdminInstallMode

[Icons]
Name: "{autoprograms}\Osmium"; Filename: "{app}\{#AppExe}"; AppUserModelID: "Osmium.Desktop"; Comment: "Maximum-ratio file compressor"
Name: "{autodesktop}\Osmium"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon
Name: "{usersendto}\Osmium (compress)"; Filename: "{app}\{#AppExe}"; Parameters: "--shell sendto"; Tasks: sendto
Name: "{usersendto}\Osmium (ZIP)"; Filename: "{app}\{#AppExe}"; Parameters: "--shell zip"; Tasks: sendto

[Run]
; As the user who started setup, and not at all when that user is elevated (setup started from an elevated prompt):
; an elevated tray could not take Explorer's drag and drop, and every job would run elevated.
Filename: "{app}\{#AppExe}"; Parameters: "--tray"; Description: "Start Osmium"; Flags: postinstall nowait skipifsilent runasoriginaluser; Check: not OriginalUserIsElevated

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Osmium cluster worker"""; Flags: runhidden waituntilterminated; RunOnceId: "OsmiumFirewall"; Check: IsAdminInstallMode
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Osmium cluster discovery"""; Flags: runhidden waituntilterminated; RunOnceId: "OsmiumFirewallDiscovery"; Check: IsAdminInstallMode

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  RunValue = 'Osmium';
  RuleWorker = 'Osmium cluster worker';
  RuleDiscovery = 'Osmium cluster discovery';

var
  ElevationKnown, ElevatedOriginalUser: Boolean;
  WindowsFormsBuildKnown, WindowsFormsBuild: Boolean;
  { The users whose Osmium an all-users upgrade closed (CloseRunningCopies), comma separated. }
  Closed: String;

{ Whether the installation folder holds an earlier Osmium build that runs on .NET (0.1.1 and the other Windows Forms
  builds): its tray's executable, assembly and runtime settings side by side. Only then does [InstallDelete] remove
  anything. A fallback build of this version counts too: of the listed files it holds only its tray's three, which a
  native build does not use and a fallback build copies again. Decided once, before the first entry deletes
  Osmium.App.dll, and kept for the entries after it. }
function HadWindowsFormsBuild(): Boolean;
var
  Dir: String;
begin
  if not WindowsFormsBuildKnown then
  begin
    Dir := AddBackslash(ExpandConstant('{app}'));
    WindowsFormsBuild := FileExists(Dir + '{#AppExe}') and FileExists(Dir + 'Osmium.App.dll') and
      FileExists(Dir + 'Osmium.App.runtimeconfig.json');
    WindowsFormsBuildKnown := True;
    if WindowsFormsBuild then
      Log('The folder holds an earlier Osmium build that runs on .NET: its leftovers are removed.')
    else
      Log('The folder holds no earlier Osmium build that runs on .NET: nothing is removed before the copy.');
  end;
  Result := WindowsFormsBuild;
end;

function Scope(Param: String): String;
begin
  if IsAdminInstallMode then Result := 'machine' else Result := 'user';
end;

{ The Explorer features registered in Scope. Start with Windows is never one of them for all users: Windows' Run value
  is written per user (StartupForOriginalUser), never under HKLM. }
function Features(): String;
begin
  Result := '';
  if WizardIsTaskSelected('contextmenu') then Result := Result + 'contextmenu,';
  if WizardIsTaskSelected('assoc') then Result := Result + 'assoc,';
  if WizardIsTaskSelected('startup') and not IsAdminInstallMode then Result := Result + 'startup,';
end;

{ Whether User Account Control is off: then every program the user starts runs elevated, Explorer included. }
function UacIsOff(): Boolean;
var
  Lua: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System', 'EnableLUA', Lua) and (Lua = 0);
end;

{ Whether the groups of the user who started setup include one of Sids (integrity levels, given as findstr's /c:
  options). True as well when the answer cannot be had. }
function OriginalUserHasGroup(Sids: String): Boolean;
var
  Code: Integer;
begin
  Result := not (ExecAsOriginalUser(ExpandConstant('{cmd}'),
    '/d /s /c ""' + ExpandConstant('{sys}\whoami.exe') + '" /groups | "' + ExpandConstant('{sys}\findstr.exe') + '" ' + Sids + '"',
    '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 1));
end;

{ Whether the user who started setup runs elevated above their own desktop, so that "as the original user" would still
  be elevated: setup was started from an elevated prompt (High integrity, S-1-16-12288), or by SYSTEM (S-1-16-16384).
  With User Account Control off only SYSTEM counts, since Explorer runs elevated too. Asked once; when the answer
  cannot be had, the user counts as elevated. }
function OriginalUserIsElevated(): Boolean;
begin
  if not IsAdmin then
  begin
    Result := False;
    Exit;
  end;
  if not ElevationKnown then
  begin
    if UacIsOff() then
      ElevatedOriginalUser := OriginalUserHasGroup('/c:S-1-16-16384')
    else
      ElevatedOriginalUser := OriginalUserHasGroup('/c:S-1-16-12288 /c:S-1-16-16384');
    ElevationKnown := True;
  end;
  Result := ElevatedOriginalUser;
end;

{ Whether setup may start the installed program at all. Setup never starts a file from a folder its user can change
  while elevated: an all-users install lies under Program Files (InstallFolderProblem), where only administrators
  write; a per-user install is started only as a user who is not elevated. }
function MayRunInstalledProgram(): Boolean;
begin
  Result := IsAdminInstallMode or not OriginalUserIsElevated();
end;

{ Runs the installed program as the user who started setup (not elevated, unless that user is). }
function RunInstalledAsUser(Params: String; var Code: Integer): Boolean;
begin
  Result := MayRunInstalledProgram() and
    ExecAsOriginalUser(ExpandConstant('{app}\{#AppExe}'), Params, '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

{ Runs the installed program with setup's rights: the registration of an all-users install writes HKLM. }
function RunInstalled(Params: String; var Code: Integer): Boolean;
begin
  Result := MayRunInstalledProgram() and
    Exec(ExpandConstant('{app}\{#AppExe}'), Params, '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

{ Asks a running Osmium to exit gracefully (it cancels nothing silently: jobs are stopped cleanly), as the user who
  runs it. When setup may not run the installed program, Windows' Restart Manager closes it instead
  (CloseApplications). }
procedure StopRunning();
var
  Code, I: Integer;
begin
  if not CheckForMutexes('Osmium.App.Running') or not FileExists(ExpandConstant('{app}\{#AppExe}')) then Exit;
  if not RunInstalledAsUser('--quit', Code) then Exit;
  for I := 1 to 30 do
  begin
    if not CheckForMutexes('Osmium.App.Running') then Break;
    Sleep(500);
  end;
end;

{ Whether Dir lies inside Root (and is not Root itself). Both are made whole first, so "..\" cannot leave Root. }
function IsInside(Dir, Root: String): Boolean;
var
  D, R: String;
begin
  D := Uppercase(AddBackslash(ExpandFileName(Dir)));
  R := Uppercase(AddBackslash(ExpandFileName(Root)));
  Result := (Length(D) > Length(R)) and (Pos(R, D) = 1);
end;

{ An all-users install goes under Program Files. A folder elsewhere (C:\Osmium, D:\Apps) inherits its parent's rights,
  which usually let every user change files there; the elevated setup and uninstaller, every user's Explorer verbs
  and the sign-in start would then run files any user can replace. Setup refuses such a folder instead of rewriting its
  rights. }
function InstallFolderProblem(Dir: String): String;
begin
  Result := '';
  if IsAdminInstallMode and not IsInside(Dir, ExpandConstant('{commonpf64}')) and not IsInside(Dir, ExpandConstant('{commonpf32}')) then
    Result := 'An installation for all users goes in a folder inside ' + ExpandConstant('{commonpf64}') +
      ', where only administrators can change files. Choose a folder there, or install for your account only. If an earlier Osmium for all users is installed elsewhere, uninstall it first.';
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Problem: String;
begin
  Result := True;
  if CurPageID = wpSelectDir then
  begin
    Problem := InstallFolderProblem(WizardDirValue);
    if Problem <> '' then
    begin
      SuppressibleMsgBox(Problem, mbError, MB_OK, IDOK);
      Result := False;
    end;
  end;
end;

{ Whether the user who started setup has a per-user installation (its uninstall entry under their HKCU). }
function OriginalUserHasPerUserCopy(): Boolean;
var
  Code: Integer;
begin
  if not IsAdmin then
    Result := RegKeyExists(HKCU, '{#UninstallKey}')
  else
    Result := ExecAsOriginalUser(ExpandConstant('{sys}\reg.exe'), 'query "HKCU\{#UninstallKey}" /v UninstallString', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

{ An all-users install replaces an installation for the original user only (0.1.1 installed per user by default):
  otherwise both copies would stay, and the per-user one's HKCU keys would hide the new one's. Its uninstaller lies in
  a folder that user can change, so it runs as that user, never elevated. If it cannot run or does not remove the
  installation, setup stops before changing anything. }
function RemovePerUserCopy(): String;
var
  Uninstaller: String;
  Code: Integer;
begin
  Result := '';
  if not IsAdminInstallMode or not OriginalUserHasPerUserCopy() then Exit;
  if OriginalUserIsElevated() or not RegQueryStringValue(HKCU, '{#UninstallKey}', 'UninstallString', Uninstaller) then
  begin
    Result := 'Osmium is also installed for your account only. Uninstall that copy first (Settings, Apps), then run this setup again.';
    Exit;
  end;
  Log('Removing the installation for this account only: ' + Uninstaller);
  if not ExecAsOriginalUser(RemoveQuotes(Uninstaller), '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, Code)
    or OriginalUserHasPerUserCopy() then
    Result := 'The copy of Osmium installed for your account only could not be uninstalled, so setup stopped without changing anything. ' +
      'Uninstall it (Settings, Apps), then run this setup again.';
end;

{ Runs one of the scripts in ScriptDir on the installation folder and logs what it says; true when it exits with 0.
  Problems collects the lines that name what is in use or what failed. }
function RunCheck(ScriptDir, ScriptName, Params: String; var Problems: String): Boolean;
var
  Output: TExecOutput;
  Code, I: Integer;
  Line: String;
begin
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ScriptDir + '\' + ScriptName + '" -Folder "' +
    ExpandConstant('{app}') + '" ' + Params, '', SW_HIDE, ewWaitUntilTerminated, Code, Output) then
    Code := -1;
  for I := 0 to GetArrayLength(Output.StdOut) - 1 do
  begin
    Line := Output.StdOut[I];
    Log(ScriptName + ': ' + Line);
    if Pos('closed: ', Line) = 1 then
    begin
      if Closed <> '' then Closed := Closed + ', ';
      Closed := Closed + Copy(Line, 9, Length(Line) - 8);
    end
    else if (Pos('in use: ', Line) = 1) or (Pos('running: ', Line) = 1) or (Pos('used by: ', Line) = 1) or
      (Pos('not asked: ', Line) = 1) or (Pos('failed: ', Line) = 1) then
      Problems := Problems + #13#10 + Line;
  end;
  for I := 0 to GetArrayLength(Output.StdErr) - 1 do
    Log(ScriptName + ' (error): ' + Output.StdErr[I]);
  Log(ScriptName + ': exit code ' + IntToStr(Code));
  Result := Code = 0;
  if (Code <> 0) and (Code <> 1) and (Problems = '') then
    Problems := #13#10 + ScriptName + ' could not run (exit code ' + IntToStr(Code) + ').';
end;

{ The folder may change only when both checks find nothing: close-running.ps1 closes each user's Osmium and opens every
  file without sharing, then files-in-use.ps1 asks Windows' Restart Manager, independently, whether any process in any
  session uses a file there. Skip names files directly in the folder that both leave out. Returns why not, or ''. }
function CloseRunning(ScriptDir, Skip: String): String;
var
  Problems: String;
begin
  Result := '';
  Problems := '';
  if RunCheck(ScriptDir, 'close-running.ps1', '-Tray "{#AppExe}" -Window "{#WindowExe}" -Skip "' + Skip + '"', Problems) and
     RunCheck(ScriptDir, 'files-in-use.ps1', '-Skip "' + Skip + '"', Problems) then
    Exit;
  Result := 'Osmium is in use and could not be closed, or setup could not check, so nothing was changed. Close Osmium ' +
    'and every program using its files for all signed-in users, then try again.' + Problems;
end;

{ An all-users install may be in use in any user's session. Setup run as SYSTEM (a managed deployment) cannot close it
  with Restart Manager, which does not close programs in another session, and a file still in use part way through the
  copy would leave two versions in the folder. So before any file is touched, CloseRunning closes each user's Osmium
  and checks twice that nothing holds a file there any more. If something does, or a check cannot run, setup stops here
  with nothing changed: exit code 7, and the log names what is in use. }
function CloseRunningCopies(): String;
begin
  Result := '';
  if not DirExists(ExpandConstant('{app}')) then Exit;
  ExtractTemporaryFile('close-running.ps1');
  ExtractTemporaryFile('files-in-use.ps1');
  Result := CloseRunning(ExpandConstant('{tmp}'), '');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := InstallFolderProblem(ExpandConstant('{app}'));
  if Result = '' then Result := RemovePerUserCopy();
  if Result = '' then if IsAdminInstallMode then Result := CloseRunningCopies() else StopRunning();
end;

{ The uninstaller cannot run a program as the original user. It runs the installed program only from an all-users
  install, whose folder standard users cannot change, or when it is not elevated above the user's desktop. }
function UninstallMayRunInstalledProgram(): Boolean;
begin
  Result := IsAdminInstallMode or not IsAdmin or UacIsOff();
end;

{ An all-users uninstall closes Osmium the way an all-users upgrade does (CloseRunningCopies), with the copy of the script
  the install keeps, and removes nothing while a file is still in use: it stops with exit code 1 and a log line naming
  what is in use. The uninstaller's own files and the script are left out of the check: the uninstaller's first phase
  runs from the folder until it is done. An install from before the script was kept closes Osmium as before. }
function InitializeUninstall(): Boolean;
var
  Code, I: Integer;
  Problem: String;
begin
  Result := True;
  if IsAdminInstallMode and FileExists(ExpandConstant('{app}\close-running.ps1')) and
     FileExists(ExpandConstant('{app}\files-in-use.ps1')) then
  begin
    Problem := CloseRunning(ExpandConstant('{app}'), 'unins*,close-running.ps1,files-in-use.ps1');
    if Problem <> '' then
    begin
      Log('Uninstall stopped: ' + Problem);
      SuppressibleMsgBox(Problem, mbError, MB_OK, IDOK);
      Result := False;
    end
    else if Closed <> '' then
      Log('Osmium was closed for ' + Closed + ' to uninstall it.');
    Exit;
  end;
  if UninstallMayRunInstalledProgram() and CheckForMutexes('Osmium.App.Running') and FileExists(ExpandConstant('{app}\{#AppExe}')) then
  begin
    Exec(ExpandConstant('{app}\{#AppExe}'), '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
    for I := 1 to 30 do
    begin
      if not CheckForMutexes('Osmium.App.Running') then Break;
      Sleep(500);
    end;
  end;
  Result := True;
end;

function EnvKey(): String;
begin
  if IsAdminInstallMode then
    Result := 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment'
  else
    Result := 'Environment';
end;

{ Adds Dir to PATH. A PATH that exists but cannot be read as text is left as it is. }
procedure AddToPath(Dir: String);
var
  CurPath: String;
begin
  if not RegQueryStringValue(HKA, EnvKey(), 'Path', CurPath) then
  begin
    if RegValueExists(HKA, EnvKey(), 'Path') then
    begin
      Log('PATH exists but could not be read; it is left unchanged.');
      Exit;
    end;
    CurPath := '';
  end;
  if Pos(';' + Uppercase(Dir) + ';', ';' + Uppercase(CurPath) + ';') > 0 then Exit;
  if (CurPath <> '') and (Copy(CurPath, Length(CurPath), 1) <> ';') then CurPath := CurPath + ';';
  RegWriteExpandStringValue(HKA, EnvKey(), 'Path', CurPath + Dir);
end;

procedure RemoveFromPath(Dir: String);
var
  CurPath: String;
  P: Integer;
begin
  if not RegQueryStringValue(HKA, EnvKey(), 'Path', CurPath) then Exit;
  CurPath := ';' + CurPath + ';';
  P := Pos(';' + Uppercase(Dir) + ';', Uppercase(CurPath));
  if P = 0 then Exit;
  Delete(CurPath, P, Length(Dir) + 1);
  CurPath := Copy(CurPath, 2, Length(CurPath) - 2);
  RegWriteExpandStringValue(HKA, EnvKey(), 'Path', CurPath);
end;

{ netsh's exit code, or -1 when it could not be started. }
function Netsh(Params: String): Integer;
var
  Code: Integer;
begin
  if Exec(ExpandConstant('{sys}\netsh.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then Result := Code else Result := -1;
end;

{ Removes every rule of that name; true when none is left (netsh's delete fails when there was none). }
function DeleteRule(Name: String): Boolean;
begin
  Netsh('advfirewall firewall delete rule name="' + Name + '"');
  Result := Netsh('advfirewall firewall show rule name="' + Name + '"') <> 0;
end;

function AddRule(Name, Protocol, Port, ExePath: String): Boolean;
begin
  Result := Netsh('advfirewall firewall add rule name="' + Name + '" dir=in action=allow protocol=' + Protocol +
    ' localport=' + Port + ' profile=private program="' + ExePath + '"') = 0;
end;

{ Workers listen on TCP 46510 and answer LAN discovery on UDP 46511, in the tray (Lend this PC) or in 'osmium worker'.
  Every all-users install removes the rules first, so an upgrade with the task turned off leaves no port open and one
  with it on adds no duplicates; then they are added for both programs only when the task is selected. }
procedure UpdateFirewall();
var
  Removed, Added: Boolean;
begin
  Removed := DeleteRule(RuleWorker);
  Removed := DeleteRule(RuleDiscovery) and Removed;
  if not Removed then
    SuppressibleMsgBox('The firewall rules "' + RuleWorker + '" and "' + RuleDiscovery + '" of an earlier installation could not be removed. ' +
      'Remove them in Windows Defender Firewall (Advanced settings, Inbound Rules).', mbError, MB_OK, IDOK);
  if not WizardIsTaskSelected('firewall') then Exit;
  Added := AddRule(RuleWorker, 'TCP', '46510', ExpandConstant('{app}\{#AppExe}'));
  Added := AddRule(RuleDiscovery, 'UDP', '46511', ExpandConstant('{app}\{#AppExe}')) and Added;
  Added := AddRule(RuleWorker, 'TCP', '46510', ExpandConstant('{app}\{#CliExe}')) and Added;
  Added := AddRule(RuleDiscovery, 'UDP', '46511', ExpandConstant('{app}\{#CliExe}')) and Added;
  if not Added then
    SuppressibleMsgBox('The firewall rules for cluster workers could not be added. To lend this PC to a cluster, allow TCP port 46510 and UDP port 46511 ' +
      'on private networks for ' + ExpandConstant('{app}\{#AppExe}') + ' and ' + ExpandConstant('{app}\{#CliExe}') + ' in Windows Defender Firewall.', mbError, MB_OK, IDOK);
end;

{ Removes the all-users Run value an earlier version wrote, if it starts Osmium. }
procedure RemoveMachineStartup();
var
  Value: String;
begin
  if RegQueryStringValue(HKLM, RunKey, RunValue, Value) and (Pos(Uppercase('\{#AppExe}"'), Uppercase(Value)) > 0) then
    RegDeleteValue(HKLM, RunKey, RunValue);
end;

{ The sign-in start of an all-users install belongs to the user who installs it: their own Run value, written by the
  program as that user, or removed when the task is off. Other users turn it on in Settings. }
procedure StartupForOriginalUser();
var
  Code: Integer;
begin
  if WizardIsTaskSelected('startup') then
  begin
    if not RunInstalledAsUser('--register --scope user --features startup', Code) or (Code <> 0) then
      SuppressibleMsgBox('Osmium could not be set to start when you sign in. You can turn it on later in Settings.', mbError, MB_OK, IDOK);
  end
  else
    ExecAsOriginalUser(ExpandConstant('{sys}\reg.exe'), 'delete "HKCU\' + RunKey + '" /v ' + RunValue + ' /f', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
  F: String;
begin
  if CurStep = ssPostInstall then
  begin
    { Clean previous registrations first so unticked tasks are really removed on upgrade. }
    RunInstalled('--unregister --scope ' + Scope(''), Code);
    F := Features();
    if F <> '' then
      if not RunInstalled('--register --scope ' + Scope('') + ' --features ' + F, Code) or (Code <> 0) then
        SuppressibleMsgBox('Explorer integration could not be registered. You can repair it later in Settings.', mbError, MB_OK, IDOK);
    { A task turned off on an upgrade removes what it added before. }
    if WizardIsTaskSelected('addtopath') then AddToPath(ExpandConstant('{app}')) else RemoveFromPath(ExpandConstant('{app}'));
    if IsAdminInstallMode then
    begin
      { Setup cannot start a program in another user's session; the tray it closed starts again at that sign-in. }
      if Closed <> '' then
        Log('Osmium was closed for ' + Closed + ' for this update; it starts again when they next sign in, if Start with Windows is on.');
      RemoveMachineStartup();
      StartupForOriginalUser();
      UpdateFirewall();
    end;
  end;
end;

{ An all-users install wrote the installing user's Run value (StartupForOriginalUser), and other users may have turned
  theirs on in Settings. The uninstaller cannot run a program as the original user, so it removes these values itself:
  in every user profile Windows has loaded, which includes the user who runs the uninstall, the value that starts this
  installation's tray goes. A value that starts another copy stays. A profile that is not loaded keeps its value, and
  Windows skips it at that user's sign-in because the file is gone. }
procedure RemoveUsersStartup();
var
  Users: TArrayOfString;
  I: Integer;
  Key, Value, Ours: String;
begin
  Ours := Uppercase('"' + ExpandConstant('{app}\{#AppExe}') + '"');
  if not RegGetSubkeyNames(HKU, '', Users) then Exit;
  for I := 0 to GetArrayLength(Users) - 1 do
  begin
    Key := Users[I] + '\' + RunKey;
    if RegQueryStringValue(HKU, Key, RunValue, Value) and (Pos(Ours, Uppercase(Trim(Value))) = 1) then
      RegDeleteValue(HKU, Key, RunValue);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
begin
  if (CurUninstallStep = usUninstall) and IsAdminInstallMode then RemoveUsersStartup();
  if (CurUninstallStep = usUninstall) and UninstallMayRunInstalledProgram() and FileExists(ExpandConstant('{app}\{#AppExe}')) then
    Exec(ExpandConstant('{app}\{#AppExe}'), '--unregister --scope ' + Scope(''), '', SW_HIDE, ewWaitUntilTerminated, Code);
  if CurUninstallStep = usPostUninstall then
  begin
    { Fallback in case --unregister could not run. }
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\Osmium.Archive');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\*\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\Directory\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\Directory\Background\shell\Osmium');
    { Only Osmium's own value: other programs may list themselves for .osa too. }
    RegDeleteValue(HKA, 'Software\Classes\.osa\OpenWithProgids', 'Osmium.Archive');
    { Every extension any version registered a menu for (kept equal to the app's list by a test). }
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.osa\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.zip\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.7z\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.tar\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.gz\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.tgz\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.tbz\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.tbz2\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.bz2\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.xz\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.txz\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.zst\shell\Osmium');
    RegDeleteKeyIncludingSubkeys(HKA, 'Software\Classes\SystemFileAssociations\.tzst\shell\Osmium');
    RegDeleteValue(HKA, RunKey, RunValue);
    RemoveFromPath(ExpandConstant('{app}'));
    if (not UninstallSilent) and (MsgBox('Also remove Osmium settings, rules, job history, logs and any kept copies of files you changed after opening them from an archive?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES) then
    begin
      DelTree(ExpandConstant('{userappdata}\Osmium'), True, True, True);
      DelTree(ExpandConstant('{localappdata}\Osmium'), True, True, True);
    end;
  end;
end;
