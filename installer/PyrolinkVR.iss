; PyrolinkVR installer.
;
;   ISCC.exe /DAppVersion=<version> installer\PyrolinkVR.iss
;
; Compiles dist\installer-payload (produced by scripts\build-installer-payload.ps1) into a
; single setup executable that installs the streamer and the SteamVR driver together.
;
; Design notes:
;
;  * Per-user install into %LocalAppData%\Programs\PyrolinkVR. No elevation, so the
;    installer can register the driver and the OpenXR layer in HKCU, which is where both
;    actually belong. A per-machine install would need admin purely to write the same
;    per-user keys.
;  * The streamer is self-contained, so there is no .NET prerequisite to check.
;  * The mode chosen here is written to HKCU\Software\PyrolinkVR\Mode and read back by
;    InstallSettings at startup. That is what makes the choice stick across upgrades and
;    across launches from the Start menu, the autostart entry, and the tray menu.
;  * Driver registration is delegated to the shipped install-driver.ps1 rather than
;    reimplemented here: that script already knows how to find vrpathreg through
;    openvrpaths.vrpath and how to prune stale OpenXR layer entries.

#define AppName        "PyrolinkVR"
#define AppPublisher   "PyrolinkVR"
#define AppExe         "PyrolinkVR.exe"
#define AppId          "{{9C1F5E2A-7B4D-4A3E-9F6C-2D8B1A5E4C73}"
#define PayloadDir     "..\dist\installer-payload"

#ifndef AppVersion
  #define AppVersion "0.0"
#endif

; Inno wants a numeric quad for the file version resource; VERSION is "major.minor".
#define AppVersionQuad AppVersion + ".0.0"

; The payload is staged by a script, so a missing folder means the build was skipped rather
; than that the installer is broken. Say so instead of emitting a wall of "file not found".
#if !FileExists(SourcePath + "\" + PayloadDir + "\" + AppExe)
  #error The installer payload is missing. Run scripts\build-installer-payload.ps1 first.
#endif

[Setup]
AppId={#AppId}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersionQuad}
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Per-user: no admin, and HKCU is the right hive for the driver and OpenXR registrations.
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=PyrolinkVR-{#AppVersion}-setup
#if FileExists(SourcePath + "\..\logo\pyrolinkvr_logo.ico")
SetupIconFile=..\logo\pyrolinkvr_logo.ico
#endif
#if FileExists(SourcePath + "\..\dist\installer-assets\wizard-banner.bmp")
WizardImageFile=..\dist\installer-assets\wizard-banner.bmp
#endif
#if FileExists(SourcePath + "\..\dist\installer-assets\wizard-small.bmp")
WizardSmallImageFile=..\dist\installer-assets\wizard-small.bmp
#endif
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupLogging=yes
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
; The running streamer is stopped by PrepareToInstall, which knows how to ask it politely.
; Inno's own close-applications logic only sees windows, and tray mode has none.
CloseApplications=no
RestartApplications=no
MinVersion=10.0.17763

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "autostart"; Description: "Start {#AppName} when I sign in"; GroupDescription: "Startup:"
Name: "firewall"; Description: "Add Windows Firewall inbound rules (UDP + Ethernet TCP; prompts for administrator)"; GroupDescription: "Network:"; Flags: unchecked

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; IconFilename: "{app}\{#AppExe}"; Parameters: "{code:GetModeArgument}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\{#AppExe}"; Parameters: "{code:GetModeArgument}"; Description: "Start {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Unregister the driver before the files it points at are deleted. runhidden because the
; script prints a report that is meaningless in an uninstall progress bar.
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\vrdriver\pyrolinkvr\uninstall-driver.ps1"" -DriverDir ""{app}\vrdriver\pyrolinkvr"""; Flags: runhidden waituntilterminated; RunOnceId: "UnregisterDriver"

[Code]
const
  ModeKey         = 'Software\PyrolinkVR';
  ModeValue       = 'Mode';
  InstallDirValue = 'InstallDir';
  VersionValue    = 'Version';
  RunKey          = 'Software\Microsoft\Windows\CurrentVersion\Run';
  RunValue        = 'PyrolinkVR';

var
  ModePage: TInputOptionWizardPage;
  DriverPage: TInputOptionWizardPage;

{ ---------------------------------------------------------------------------------------
  Mode selection
  --------------------------------------------------------------------------------------- }

procedure InitializeWizard;
begin
  ModePage := CreateInputOptionPage(wpSelectTasks,
    'Startup mode',
    'How should PyrolinkVR run?',
    'PyrolinkVR has to be running to accept a connection from the headset. Choose how it ' +
    'should behave on this PC. You can change this later from the tray menu.',
    True, False);
  ModePage.CheckListBox.Offset := ScaleX(4);
  ModePage.Add('Run in the system tray (recommended)');
  ModePage.Add('Run as a normal window');
  ModePage.Values[0] := True;

  DriverPage := CreateInputOptionPage(ModePage.ID,
    'SteamVR driver',
    'Install the SteamVR driver?',
    'The driver makes SteamVR see a PyrolinkVR headset. It is registered for the current ' +
    'user only and is removed when PyrolinkVR is uninstalled.',
    True, False);
  DriverPage.CheckListBox.Offset := ScaleX(4);
  DriverPage.Add('Install the SteamVR driver');
  DriverPage.Add('Skip it (desktop streaming only)');
  DriverPage.Values[0] := True;

  WizardForm.TasksList.Offset := ScaleX(4);
end;

function SelectedMode: String;
begin
  if ModePage.Values[1] then
    Result := 'window'
  else
    Result := 'tray';
end;

{ The command-line argument that reproduces the chosen mode. Kept in step with
  InstallSettings.ModeArgumentFor in PyrolinkVR.Platform. }
function GetModeArgument(Param: String): String;
begin
  if SelectedMode = 'window' then
    Result := '--window'
  else
    Result := '--tray';
end;

{ ---------------------------------------------------------------------------------------
  Registry
  --------------------------------------------------------------------------------------- }

procedure WriteInstallSettings;
begin
  RegWriteStringValue(HKCU, ModeKey, ModeValue, SelectedMode);
  RegWriteStringValue(HKCU, ModeKey, InstallDirValue, ExpandConstant('{app}'));
  RegWriteStringValue(HKCU, ModeKey, VersionValue, '{#AppVersion}');
end;

procedure WriteAutostartEntry;
var
  Command: String;
begin
  Command := '"' + ExpandConstant('{app}\{#AppExe}') + '" ' + GetModeArgument('');
  RegWriteStringValue(HKCU, RunKey, RunValue, Command);
end;

procedure RemoveAutostartEntry;
begin
  RegDeleteValue(HKCU, RunKey, RunValue);
end;

{ ---------------------------------------------------------------------------------------
  Running instance
  --------------------------------------------------------------------------------------- }

{ True when a PyrolinkVR streamer is running. Checked by image name rather than by window
  title because the tray and service modes have no window at all.

  tasklist exits 0 whether or not it matched, so its exit code says nothing; the output has
  to be inspected. Exec cannot capture output, so it is redirected to a temp file. }
function PyrolinkVRIsRunning: Boolean;
var
  ResultCode: Integer;
  TempFile: String;
  Output: AnsiString;
begin
  Result := False;
  TempFile := ExpandConstant('{tmp}\pyrolinkvr-tasklist.txt');
  DeleteFile(TempFile);

  if not Exec(ExpandConstant('{cmd}'),
              '/C tasklist /FI "IMAGENAME eq {#AppExe}" /NH > "' + TempFile + '"',
              '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Exit;

  if not FileExists(TempFile) then
    Exit;

  if LoadStringFromFile(TempFile, Output) then
    Result := Pos(Lowercase('{#AppExe}'), Lowercase(String(Output))) > 0;

  DeleteFile(TempFile);
end;

{ Asks the running streamer to quit, then waits for it to exit. Returns False if it is
  still running afterwards. }
function StopRunningStreamer: Boolean;
var
  ResultCode: Integer;
  Waited: Integer;
begin
  Result := True;
  if not PyrolinkVRIsRunning then
    Exit;

  { Graceful first. A tray app has no window, so taskkill without /F has nothing to close and
    the process survives; --quit signals the named event the app listens on, which tears the
    session down properly instead of cutting off a connected headset.

    ewNoWait, not ewWaitUntilTerminated: an older build that predates --quit ignores the
    argument, hits its single-instance guard, and shows a modal dialog that never closes on
    its own. Waiting for that child would hang the installer forever in silent mode. The
    polling loop below is what actually waits. }
  Exec(ExpandConstant('{app}\{#AppExe}'), '--quit', '', SW_HIDE, ewNoWait, ResultCode);

  Waited := 0;
  while (Waited < 10000) and PyrolinkVRIsRunning do
  begin
    Sleep(250);
    Waited := Waited + 250;
  end;

  if PyrolinkVRIsRunning then
  begin
    { Last resort: the running build may predate --quit, or be wedged. }
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '',
         SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(500);
    Result := not PyrolinkVRIsRunning;
  end;
end;

{ Stops the bundled adb.exe background daemon if present under the install tools directory
  so Inno Setup can overwrite or delete adb.exe, AdbWinApi.dll, and AdbWinUsbApi.dll during
  upgrades and uninstalls without hitting DeleteFile error 5 (Access is denied). }
procedure StopBundledAdb;
var
  AdbPath: String;
  SafePath: String;
  ResultCode: Integer;
  PsCmd: String;
begin
  AdbPath := ExpandConstant('{app}\tools\adb.exe');
  if not FileExists(AdbPath) then
    Exit;

  { Graceful shutdown of the adb daemon first. }
  Exec(AdbPath, 'kill-server', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(300);

  { Force-stop only any remaining adb.exe process launched from this install directory
    (leaves any separate Android SDK / developer adb.exe untouched). }
  SafePath := AdbPath;
  StringChangeEx(SafePath, '''', '''''', True);
  PsCmd := '-NoProfile -ExecutionPolicy Bypass -Command "' +
    '$p = ''' + SafePath + '''; ' +
    'Get-Process adb -ErrorAction SilentlyContinue | ' +
    'Where-Object { $_.Path -and [string]::Equals($_.Path, $p, [System.StringComparison]::OrdinalIgnoreCase) } | ' +
    'Stop-Process -Force -ErrorAction SilentlyContinue"';
  Exec('powershell.exe', PsCmd, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(250);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not StopRunningStreamer then
  begin
    Result := 'PyrolinkVR is still running and could not be closed. Quit it from the tray ' +
              'and run this installer again.';
    Exit;
  end;
  StopBundledAdb;
end;

{ ---------------------------------------------------------------------------------------
  Driver registration
  --------------------------------------------------------------------------------------- }

function RegisterDriver: Boolean;
var
  ResultCode: Integer;
  Script: String;
  DriverDir: String;
begin
  DriverDir := ExpandConstant('{app}\vrdriver\pyrolinkvr');
  Script := DriverDir + '\install-driver.ps1';
  Result := Exec('powershell.exe',
    '-NoProfile -ExecutionPolicy Bypass -File "' + Script + '" -DriverDir "' + DriverDir + '"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

function ConfigureFirewall: Boolean;
var
  Cmd: String;
  ResultCode: Integer;
begin
  Result := True;
  if not WizardIsTaskSelected('firewall') then
    Exit;

  Cmd := '-NoProfile -ExecutionPolicy Bypass -Command "' +
    'netsh advfirewall firewall delete rule name=''PyrolinkVR Discovery (UDP 40210)'' | Out-Null; ' +
    'netsh advfirewall firewall add rule name=''PyrolinkVR Discovery (UDP 40210)'' dir=in action=allow protocol=UDP localport=40210 profile=private | Out-Null; ' +
    'if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }; ' +
    'netsh advfirewall firewall delete rule name=''PyrolinkVR Stream (UDP 40220-40260)'' | Out-Null; ' +
    'netsh advfirewall firewall add rule name=''PyrolinkVR Stream (UDP 40220-40260)'' dir=in action=allow protocol=UDP localport=40220-40260 profile=private | Out-Null; ' +
    'if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }; ' +
    'netsh advfirewall firewall delete rule name=''PyrolinkVR Wired Stream (TCP 40221-40222)'' | Out-Null; ' +
    'netsh advfirewall firewall add rule name=''PyrolinkVR Wired Stream (TCP 40221-40222)'' dir=in action=allow protocol=TCP localport=40221-40222 profile=private | Out-Null; ' +
    'exit $LASTEXITCODE"';

  Result := ShellExec('runas', 'powershell.exe', Cmd, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Message: String;
begin
  if CurStep = ssPostInstall then
  begin
    WriteInstallSettings;

    if WizardIsTaskSelected('autostart') then
      WriteAutostartEntry
    else
      RemoveAutostartEntry;

    if not ConfigureFirewall then
    begin
      Message := 'Adding Windows Firewall rules was declined or failed.' + #13#10 + #13#10 +
                 'Windows will prompt you on first launch instead.';
      MsgBox(Message, mbInformation, MB_OK);
    end;

    if DriverPage.Values[0] then
    begin
      if not RegisterDriver then
      begin
        Message := 'The SteamVR driver could not be registered. SteamVR may not be ' +
                   'installed, or it may be running.' + #13#10 + #13#10 +
                   'PyrolinkVR is installed and desktop streaming still works. To finish ' +
                   'the driver setup, close SteamVR and run:' + #13#10 + #13#10 +
                   ExpandConstant('{app}') + '\vrdriver\pyrolinkvr\install-driver.ps1';
        MsgBox(Message, mbInformation, MB_OK);
      end;
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  InstalledDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopRunningStreamer;
    StopBundledAdb;
    RemoveAutostartEntry;
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    { Only remove the settings key if it still points at this install: a second copy
      installed elsewhere must keep its own mode. }
    if RegQueryStringValue(HKCU, ModeKey, InstallDirValue, InstalledDir) then
      if CompareText(InstalledDir, ExpandConstant('{app}')) = 0 then
        RegDeleteKeyIncludingSubkeys(HKCU, ModeKey);
  end;
end;
