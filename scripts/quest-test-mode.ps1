# Puts a Quest headset into a state where a VR session can be tested without wearing it.
#
# WHY THIS EXISTS
#   Horizon OS parks any OpenXR session at XR_SESSION_STATE_IDLE while the headset is not being
#   worn, and the shell's Home activity keeps the display. The visible symptom is a client that
#   connects, streams, and then reports "session state -> 1" forever with no frames presented --
#   which looks exactly like a client fault and is not one. Three separate rounds were spent
#   chasing that.
#
#   `dumpsys vrpowermanager` shows it plainly:
#       State: STANDBY            <- or HEADSET_UNMOUNTED
#       Virtual proximity state: DISABLED
#   When it is healthy it reads:
#       State: HEADSET_MOUNTED
#       Virtual proximity state: CLOSE
#
# WHAT IT DOES
#   1. Broadcasts com.oculus.vrpowermanager.prox_close, which the scriptable-testing docs
#      document as "simulate putting on the headset". It needs NO account PIN and survives an
#      app force-stop, so it is the reliable primitive. It is what keeps the headset awake.
#   2. Prints the state it achieved so a failure is visible immediately rather than three
#      steps later as an unexplained idle session.
#
# WHAT IT CANNOT DO
#   It cannot let an `adb`-initiated *cold start* through. That is a separate thing from waking
#   the headset and this script does not touch it.
#
#   Keeping the headset awake is not the same as letting a launch through: prox_close can
#   report HEADSET_MOUNTED and the launch is still blocked by
#   vrshell/.systemdialog.launchcheck.LaunchCheckControllerRequiredDialogActivity.
#
#   `disable_dialogs` (the documented switch for this) needs the PIN of the signed-in Store
#   account, and PIN verification is an online call to graph.oculus.com. On a headset that
#   cannot reach the internet, SET_PROPERTY fails with "PIN verification failed ... Unable to
#   resolve host". GET_PROPERTY still works, so the current flags can be read even when they
#   cannot be changed:
#       adb shell content call --uri content://com.oculus.rc --method GET_PROPERTY
#
#   Everything else that sounds like it should help has been tried and does not. The one thing
#   that does work is not needing a launch: once the app is running, `am start` arrives as
#   onNewIntent on the singleTask activity and is not gated at all. So launch once by hand from
#   inside the headset, then relaunch over adb as often as you like, including with the
#   auto-connect extra:
#       adb shell am start -n com.pyrolinkvr.client/.VrActivity --ez auto_connect true
#
# USAGE
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\quest-test-mode.ps1
#   ... -Adb C:\tools\platform-tools\adb.exe -Undeck   (restore sensor behaviour when finished)
#
#   -Adb defaults to `adb` on PATH; pass an explicit path only if it is not on PATH.

param(
    [string]$Adb = 'adb',
    # Tells the headset to stop faking "donned" and return to the real sensor.
    [switch]$Undeck
)

$ErrorActionPreference = 'Stop'
if ($Adb -eq 'adb') {
    $cmd = Get-Command adb -ErrorAction SilentlyContinue
    if (-not $cmd) { throw 'adb not found on PATH; install Android platform-tools or pass -Adb <path>' }
    $Adb = $cmd.Source
}
elseif (-not (Test-Path $Adb)) { throw "adb not found: $Adb" }

function Get-VrPowerState {
    $dump = & $Adb shell dumpsys vrpowermanager 2>$null
    $state = ($dump | Select-String '^\s*State:' | Select-Object -First 1).Line
    $prox = ($dump | Select-String 'Virtual proximity state:' | Select-Object -First 1).Line
    [pscustomobject]@{ State = ($state -replace '.*State:\s*', '').Trim()
                       Proximity = ($prox -replace '.*:\s*', '').Trim() }
}

$devices = & $Adb devices 2>$null | Select-Object -Skip 1 | Where-Object { $_ -match '\sdevice$' }
if (-not $devices) { throw 'no adb device connected' }

if ($Undeck) {
    # The matching broadcast for "taken off"; the sensor takes over again.
    & $Adb shell 'am broadcast -a com.oculus.vrpowermanager.prox_open' | Out-Null
    $after = Get-VrPowerState
    Write-Host "proximity restored: State=$($after.State) Virtual proximity=$($after.Proximity)"
    return
}

Write-Host 'before:'
$before = Get-VrPowerState
Write-Host "  State=$($before.State)  Virtual proximity=$($before.Proximity)"

# Documented in Meta's scriptable-testing guide as "simulate putting on the headset".
& $Adb shell 'am broadcast -a com.oculus.vrpowermanager.prox_close' | Out-Null
Start-Sleep -Milliseconds 800

$after = Get-VrPowerState
Write-Host 'after:'
Write-Host "  State=$($after.State)  Virtual proximity=$($after.Proximity)"

if ($after.State -ne 'HEADSET_MOUNTED') {
    throw "the headset is not mounted (State=$($after.State)); a VR session will sit at IDLE. " +
          'Forcing dialogs off needs a PIN and internet, which this headset may not have.'
}

Write-Host ''
Write-Host 'Ready. A VR session can now present without being worn.'
Write-Host ''
Write-Host 'NOTE ON THE LAUNCH CHECK (measured on a Quest 3, Horizon OS, Nov 2026)'
Write-Host '  The dialog reads "Switch to Controllers", its body is "After you pick up your'
Write-Host '  controllers, please return to the center of your play area and select Continue."'
Write-Host '  and its Continue button is DISABLED until controllers are physically detected.'
Write-Host '  So it is not really an app launch check: it is the "welcome back" prompt that'
Write-Host '  prox_close itself triggers by pretending the headset was just picked up. It'
Write-Host '  carries com.oculus.vrshell:id/primary_button (Continue, enabled=false) and'
Write-Host '  .../secondary_button (Cancel).'
Write-Host '    adb shell uiautomator dump /sdcard/d.xml && adb shell cat /sdcard/d.xml   # inspect'
Write-Host '    adb shell input keyevent KEYCODE_BACK                                      # dismiss'
Write-Host '  BACK does dismiss it, but it re-arms on the next launch, so the practical flow is:'
Write-Host '  dismiss, then launch immediately.'
Write-Host ''
Write-Host '  SECURE SETTING (works without a PIN, but the shell re-reads it only at startup):'
Write-Host '    adb shell settings put secure skip_launch_check_requires_controllers_enabled 1'
Write-Host '    adb shell am force-stop com.oculus.vrshell     # required for it to take effect'
Write-Host ''
Write-Host '  Launch VrActivity DIRECTLY, not ClientActivity. VrActivity takes no extras and'
Write-Host '  reads the host from SharedPreferences, and the shell performs the display takeover'
Write-Host '  only for a launch that targets the VR-categorised activity:'
Write-Host '    adb shell am start -n com.pyrolinkvr.client/.VrActivity'