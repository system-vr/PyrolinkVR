# Unregisters the PyrolinkVR SteamVR driver and OpenXR layer.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File uninstall-driver.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File uninstall-driver.ps1 -DriverDir "C:\path\to\pyrolinkvr"
#
# A thin wrapper over install-driver.ps1 -Remove so the installer has one obvious thing to
# call on uninstall, and so the unregistration logic lives in exactly one place.
#
# Unlike install, this never fails because SteamVR is missing: by the time a user uninstalls
# PyrolinkVR they may well have removed SteamVR first, and the OpenXR layer entry still has
# to be pruned or it is left pointing at a deleted file.
param(
    [string]$DriverDir
)

$ErrorActionPreference = 'Stop'

$install = Join-Path $PSScriptRoot 'install-driver.ps1'
if (-not (Test-Path $install)) {
    Write-Host "ERROR: install-driver.ps1 not found beside this script ($PSScriptRoot)." -ForegroundColor Red
    exit 1
}

$invokeArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $install, '-Remove')
if ($DriverDir) { $invokeArgs += @('-DriverDir', $DriverDir) }

& powershell.exe @invokeArgs
exit $LASTEXITCODE
