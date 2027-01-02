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

[InstallDelete]
; Clear any stale bundled headset APKs from earlier releases so USB sideloading never
; falls back to an outdated APK after an in-app or manual streamer upgrade.
Type: files; Name: "{app}\client\pyrolinkvr-*.apk"

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; IconFilename: "{app}\{#AppExe}"; Parameters: "{code:GetModeArgument}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\{#AppExe}"; Parameters: "--enable-update-notifications"; Description: "Enable weekly release update notifications"; Flags: runhidden waituntilterminated postinstall skipifsilent
Filename: "{app}\{#AppExe}"; Parameters: "{code:GetModeArgument}"; Description: "Start {#AppName}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#AppExe}"; Parameters: "{code:GetModeArgument}"; Flags: nowait postinstall; Check: ShouldRelaunchAfterSilentUpdate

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

type
  TWinMsg = record
    hwnd: HWND;
    message: UINT;
    wParam: LongInt;
    lParam: LongInt;
    time: DWORD;
    ptX: LongInt;
    ptY: LongInt;
  end;

function PeekMessage(var lpMsg: TWinMsg; hWnd: HWND; wMsgFilterMin, wMsgFilterMax, wRemoveMsg: UINT): BOOL;
  external 'PeekMessageW@user32.dll stdcall';
function TranslateMessage(const lpMsg: TWinMsg): BOOL;
  external 'TranslateMessage@user32.dll stdcall';
function DispatchMessage(const lpMsg: TWinMsg): LongInt;
  external 'DispatchMessageW@user32.dll stdcall';

var
  ModePage: TInputOptionWizardPage;
  HeadsetPage: TWizardPage;
  HeadsetIntroLabel: TNewStaticText;
  HeadsetDivider: TBevel;
  HeadsetStatusTitle: TNewStaticText;
  HeadsetStatusDetail: TNewStaticText;
  HeadsetProgressBar: TNewProgressBar;
  HeadsetInstallButton: TNewButton;
  HeadsetRefreshButton: TNewButton;
  HeadsetProbedOnce: Boolean;
  HeadsetBusy: Boolean;

{ ---------------------------------------------------------------------------------------
  Native USB Headset page helpers
  --------------------------------------------------------------------------------------- }

procedure PumpMessages;
var
  Msg: TWinMsg;
begin
  while PeekMessage(Msg, 0, 0, 0, 1) do
  begin
    TranslateMessage(Msg);
    DispatchMessage(Msg);
  end;
end;

procedure ApplyHeadsetUiState(const State: String; Percent: Integer; const Headline, Detail: String);
begin
  HeadsetStatusTitle.Caption := Headline;
  HeadsetStatusDetail.Caption := Detail;

  if State = 'WORKING' then
  begin
    HeadsetProgressBar.Visible := True;
    if Percent < 0 then
      HeadsetProgressBar.Style := npbstMarquee
    else
    begin
      HeadsetProgressBar.Style := npbstNormal;
      HeadsetProgressBar.Position := Percent;
    end;
  end
  else if (State = 'DONE_OK') or (State = 'UP_TO_DATE') then
  begin
    HeadsetProgressBar.Style := npbstNormal;
    HeadsetProgressBar.Position := 100;
    HeadsetProgressBar.Visible := (State = 'DONE_OK');
  end
  else
  begin
    HeadsetProgressBar.Style := npbstNormal;
    HeadsetProgressBar.Position := 0;
    HeadsetProgressBar.Visible := False;
  end;

  if State = 'READY_UPDATE' then
  begin
    HeadsetInstallButton.Caption := 'Update Headset';
    HeadsetInstallButton.Enabled := True;
  end
  else if State = 'READY_INSTALL' then
  begin
    HeadsetInstallButton.Caption := 'Install on Headset';
    HeadsetInstallButton.Enabled := True;
  end
  else if (State = 'UP_TO_DATE') or (State = 'DONE_OK') then
  begin
    HeadsetInstallButton.Caption := 'Reinstall on Headset';
    HeadsetInstallButton.Enabled := True;
  end
  else if State = 'UNAUTHORIZED' then
  begin
    HeadsetInstallButton.Caption := 'Wait && Install';
    HeadsetInstallButton.Enabled := True;
  end
  else if State = 'DONE_ERR' then
  begin
    HeadsetInstallButton.Caption := 'Retry Install';
    HeadsetInstallButton.Enabled := True;
  end
  else
  begin
    HeadsetInstallButton.Caption := 'Install on Headset';
    HeadsetInstallButton.Enabled := False;
  end;

  WizardForm.Update;
end;

procedure RunHeadsetWorker(const CommandFlag: String; TimeoutMs: Integer);
var
  StatusFile: String;
  ExePath: String;
  Params: String;
  ResultCode: Integer;
  ElapsedMs: Integer;
  Lines: TArrayOfString;
  State: String;
  Percent: Integer;
  Headline: String;
  Detail: String;
  FinalState: String;
  FinalPercent: Integer;
  FinalHeadline: String;
  FinalDetail: String;
  SawStatusFile: Boolean;
  Finished: Boolean;
begin
  if HeadsetBusy then
    Exit;

  HeadsetBusy := True;
  WizardForm.NextButton.Enabled := False;
  WizardForm.BackButton.Enabled := False;
  WizardForm.CancelButton.Enabled := False;
  HeadsetInstallButton.Enabled := False;
  HeadsetRefreshButton.Enabled := False;

  FinalState := 'DONE_ERR';
  FinalPercent := 0;
  FinalHeadline := 'USB operation did not complete';
  FinalDetail := 'Click Check USB Again to retry, or click Next to continue.';

  try
    StatusFile := ExpandConstant('{tmp}\pyrolinkvr-usb-status.txt');
    DeleteFile(StatusFile);
    ExePath := ExpandConstant('{app}\{#AppExe}');
    Params := CommandFlag + ' --version "{#AppVersion}" --status-file "' + StatusFile + '"';

    if CommandFlag = '--usb-install' then
      ApplyHeadsetUiState('WORKING', 5, 'Preparing Android USB headset install...', 'Starting headless USB helper...')
    else
      ApplyHeadsetUiState('WORKING', -1, 'Checking for Android USB headsets...', 'Scanning connected USB devices via ADB.');

    if not Exec(ExePath, Params, '', SW_HIDE, ewNoWait, ResultCode) then
    begin
      FinalHeadline := 'Could not start {#AppName} USB helper';
      FinalDetail := 'You can install the headset app later from {#AppName} -> Advanced.';
      Exit;
    end;

    ElapsedMs := 0;
    SawStatusFile := False;
    Finished := False;

    while (ElapsedMs < TimeoutMs) and (not Finished) do
    begin
      Sleep(100);
      ElapsedMs := ElapsedMs + 100;
      PumpMessages;

      if FileExists(StatusFile) and LoadStringsFromFile(StatusFile, Lines) then
      begin
        SawStatusFile := True;
        if GetArrayLength(Lines) >= 4 then
        begin
          State := Trim(Lines[0]);
          Percent := StrToIntDef(Trim(Lines[1]), 0);
          Headline := Trim(Lines[2]);
          Detail := Trim(Lines[3]);
          if State = 'WORKING' then
          begin
            ApplyHeadsetUiState(State, Percent, Headline, Detail);
          end
          else
          begin
            FinalState := State;
            FinalPercent := Percent;
            FinalHeadline := Headline;
            FinalDetail := Detail;
            Finished := True;
          end;
        end;
      end
      else if (not SawStatusFile) and (ElapsedMs >= 10000) then
      begin
        FinalHeadline := 'USB helper did not respond';
        FinalDetail := 'Click Check USB Again to retry, or click Next to install later from {#AppName}.';
        Finished := True;
      end;
    end;

    if not Finished then
    begin
      FinalHeadline := 'USB operation timed out';
      FinalDetail := 'Make sure your headset is awake and USB debugging is allowed, then retry.';
    end;

    DeleteFile(StatusFile);
  finally
    HeadsetBusy := False;
    ApplyHeadsetUiState(FinalState, FinalPercent, FinalHeadline, FinalDetail);
    HeadsetRefreshButton.Enabled := True;
    WizardForm.NextButton.Enabled := True;
    WizardForm.CancelButton.Enabled := True;
  end;
end;

procedure OnHeadsetInstallClick(Sender: TObject);
begin
  RunHeadsetWorker('--usb-install', 240000);
end;

procedure OnHeadsetRefreshClick(Sender: TObject);
begin
  RunHeadsetWorker('--usb-probe', 25000);
end;

{ ---------------------------------------------------------------------------------------
  Mode selection
  --------------------------------------------------------------------------------------- }

procedure InitializeWizard;
var
  SavedMode: String;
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
  { Preserve the user's existing startup mode across upgrades (especially /SILENT self-updates). }
  if RegQueryStringValue(HKCU, ModeKey, ModeValue, SavedMode) and
     (CompareText(Trim(SavedMode), 'window') = 0) then
    ModePage.Values[1] := True
  else
    ModePage.Values[0] := True;

  WizardForm.TasksList.Offset := ScaleX(4);
  WizardForm.RunList.Offset := ScaleX(4);

  HeadsetPage := CreateCustomPage(wpInstalling,
    'Android Headset App (Optional)',
    'Android VR headsets only -- skip this step for Linux / SteamOS headsets.');

  HeadsetIntroLabel := TNewStaticText.Create(HeadsetPage);
  HeadsetIntroLabel.Parent := HeadsetPage.Surface;
  HeadsetIntroLabel.Left := 0;
  HeadsetIntroLabel.Top := 0;
  HeadsetIntroLabel.Width := HeadsetPage.SurfaceWidth;
  HeadsetIntroLabel.Height := ScaleY(54);
  HeadsetIntroLabel.AutoSize := False;
  HeadsetIntroLabel.WordWrap := True;
  HeadsetIntroLabel.Caption :=
    'Android headsets only: connect with a USB cable (Developer Mode enabled) to install or update ' +
    'the APK here. Using a Linux / SteamOS headset (such as Steam Frame)? Click Next to skip and ' +
    'use the Steam Frame .zip instead.';

  HeadsetDivider := TBevel.Create(HeadsetPage);
  HeadsetDivider.Parent := HeadsetPage.Surface;
  HeadsetDivider.Left := 0;
  HeadsetDivider.Top := ScaleY(60);
  HeadsetDivider.Width := HeadsetPage.SurfaceWidth;
  HeadsetDivider.Height := ScaleY(2);
  HeadsetDivider.Shape := bsTopLine;

  HeadsetStatusTitle := TNewStaticText.Create(HeadsetPage);
  HeadsetStatusTitle.Parent := HeadsetPage.Surface;
  HeadsetStatusTitle.Left := 0;
  HeadsetStatusTitle.Top := ScaleY(72);
  HeadsetStatusTitle.Width := HeadsetPage.SurfaceWidth;
  HeadsetStatusTitle.Height := ScaleY(22);
  HeadsetStatusTitle.AutoSize := False;
  HeadsetStatusTitle.WordWrap := True;
  HeadsetStatusTitle.Font.Style := [fsBold];
  HeadsetStatusTitle.Caption := 'Checking for Android USB headsets...';

  HeadsetStatusDetail := TNewStaticText.Create(HeadsetPage);
  HeadsetStatusDetail.Parent := HeadsetPage.Surface;
  HeadsetStatusDetail.Left := 0;
  HeadsetStatusDetail.Top := ScaleY(96);
  HeadsetStatusDetail.Width := HeadsetPage.SurfaceWidth;
  HeadsetStatusDetail.Height := ScaleY(46);
  HeadsetStatusDetail.AutoSize := False;
  HeadsetStatusDetail.WordWrap := True;
  HeadsetStatusDetail.Caption := '';

  HeadsetProgressBar := TNewProgressBar.Create(HeadsetPage);
  HeadsetProgressBar.Parent := HeadsetPage.Surface;
  HeadsetProgressBar.Left := 0;
  HeadsetProgressBar.Top := ScaleY(146);
  HeadsetProgressBar.Width := HeadsetPage.SurfaceWidth;
  HeadsetProgressBar.Height := ScaleY(20);
  HeadsetProgressBar.Min := 0;
  HeadsetProgressBar.Max := 100;
  HeadsetProgressBar.Position := 0;
  HeadsetProgressBar.Visible := False;

  HeadsetInstallButton := TNewButton.Create(HeadsetPage);
  HeadsetInstallButton.Parent := HeadsetPage.Surface;
  HeadsetInstallButton.Left := 0;
  HeadsetInstallButton.Top := ScaleY(178);
  HeadsetInstallButton.Width := ScaleX(150);
  HeadsetInstallButton.Height := ScaleY(26);
  HeadsetInstallButton.Caption := 'Install on Headset';
  HeadsetInstallButton.Enabled := False;
  HeadsetInstallButton.OnClick := @OnHeadsetInstallClick;

  HeadsetRefreshButton := TNewButton.Create(HeadsetPage);
  HeadsetRefreshButton.Parent := HeadsetPage.Surface;
  HeadsetRefreshButton.Left := ScaleX(160);
  HeadsetRefreshButton.Top := ScaleY(178);
  HeadsetRefreshButton.Width := ScaleX(125);
  HeadsetRefreshButton.Height := ScaleY(26);
  HeadsetRefreshButton.Caption := 'Check USB Again';
  HeadsetRefreshButton.Enabled := True;
  HeadsetRefreshButton.OnClick := @OnHeadsetRefreshClick;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if (HeadsetPage <> nil) and (PageID = HeadsetPage.ID) then
    Result := WizardSilent or (not FileExists(ExpandConstant('{app}\{#AppExe}')));
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  if HeadsetBusy then
  begin
    Cancel := False;
    Confirm := False;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Delta: Integer;
begin
  if (HeadsetPage <> nil) and (CurPageID = HeadsetPage.ID) then
  begin
    WizardForm.BackButton.Enabled := False;
    if not HeadsetProbedOnce then
    begin
      HeadsetProbedOnce := True;
      RunHeadsetWorker('--usb-probe', 25000);
    end;
  end
  else if CurPageID = wpFinished then
  begin
    { Prevent left-edge checkbox clipping on WizardStyle=modern / high-DPI displays:
      Inno shifts RunList slightly left of FinishedLabel with Offset=0 by default. }
    WizardForm.RunList.Offset := ScaleX(4);
    if WizardForm.RunList.Left < WizardForm.FinishedLabel.Left then
    begin
      Delta := WizardForm.FinishedLabel.Left - WizardForm.RunList.Left;
      WizardForm.RunList.Left := WizardForm.FinishedLabel.Left;
      if WizardForm.RunList.Width > Delta then
        WizardForm.RunList.Width := WizardForm.RunList.Width - Delta;
    end;
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  I: Integer;
  ResultCode: Integer;
begin
  Result := True;
  { If the user explicitly unticked update notifications on the Finish page, persist
    CheckForUpdates=false before Start PyrolinkVR runs (never touched in silent mode). }
  if (CurPageID = wpFinished) and (not WizardSilent) then
  begin
    for I := 0 to WizardForm.RunList.Items.Count - 1 do
    begin
      if Pos('update notifications', Lowercase(WizardForm.RunList.ItemCaption[I])) > 0 then
      begin
        if not WizardForm.RunList.Checked[I] then
          Exec(ExpandConstant('{app}\{#AppExe}'), '--disable-update-notifications', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
        Break;
      end;
    end;
  end;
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
function ShouldRelaunchAfterSilentUpdate: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:RELAUNCH|0}') = '1');
end;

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

  { Check whether an adb.exe process from THIS install directory is actually running.
    Calling `adb kill-server` unconditionally stops port 5037 even when owned by an
    external Android SDK / companion tool's adb.exe, breaking other tools. }
  SafePath := AdbPath;
  StringChangeEx(SafePath, '''', '''''', True);
  PsCmd := '-NoProfile -ExecutionPolicy Bypass -Command "' +
    '$p = ''' + SafePath + '''; ' +
    '$m = Get-Process adb -ErrorAction SilentlyContinue | ' +
    'Where-Object { $_.Path -and [string]::Equals($_.Path, $p, [System.StringComparison]::OrdinalIgnoreCase) }; ' +
    'if ($m) { exit 0 } else { exit 1 }"';
  if (not Exec('powershell.exe', PsCmd, '', SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
    Exit;

  { Graceful shutdown of the bundled adb daemon first. }
  Exec(AdbPath, 'kill-server', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(300);

  { Force-stop only any remaining adb.exe process launched from this install directory
    (leaves any separate Android SDK / developer adb.exe untouched). }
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
  if WizardSilent or (not WizardIsTaskSelected('firewall')) then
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
  ExistingAutostart: String;
begin
  if CurStep = ssPostInstall then
  begin
    WriteInstallSettings;

    if WizardSilent then
    begin
      { Preserve the user's live Run-key preference (which may have been toggled from the tray
        menu after the initial install) instead of reverting to the saved task checkbox. }
      if RegQueryStringValue(HKCU, RunKey, RunValue, ExistingAutostart) and
         (Trim(ExistingAutostart) <> '') then
        WriteAutostartEntry;
    end
    else if WizardIsTaskSelected('autostart') then
      WriteAutostartEntry
    else
      RemoveAutostartEntry;

    if not ConfigureFirewall then
    begin
      if not WizardSilent then
      begin
        Message := 'Adding Windows Firewall rules was declined or failed.' + #13#10 + #13#10 +
                   'Windows will prompt you on first launch instead.';
        MsgBox(Message, mbInformation, MB_OK);
      end;
    end;

    if not RegisterDriver then
    begin
      if not WizardSilent then
      begin
        Message := 'The SteamVR driver could not be registered. SteamVR may not be ' +
                   'installed, or it may be running.' + #13#10 + #13#10 +
                   'PyrolinkVR is installed. To finish the SteamVR driver setup, close ' +
                   'SteamVR and run:' + #13#10 + #13#10 +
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
