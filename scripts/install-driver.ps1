# Registers the PyrolinkVR SteamVR driver from this test bundle.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File install-driver.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File install-driver.ps1 -Remove
#   powershell -NoProfile -ExecutionPolicy Bypass -File install-driver.ps1 -DriverDir "C:\path\to\pyrolinkvr"
#
# CLOSE STEAMVR FIRST. vrpathreg edits the driver list that vrserver reads at startup; a
# running server keeps its own copy, so registering while it runs appears to succeed and
# then has no effect.
param(
    [switch]$Remove,
    # Where the driver package lives. The installer passes its own copy so this script does
    # not have to guess; without it the two locations below are tried.
    [string]$DriverDir
)

$ErrorActionPreference = 'Stop'

# Works from three places: an explicit -DriverDir, beside the driver in an unzipped test
# bundle, or in the repo's scripts\ folder where the driver lives under streamer\vrbridge\pkg.
$driver = $DriverDir
if (-not $driver) {
    $driver = Join-Path $PSScriptRoot 'pyrolinkvr'
    if (-not (Test-Path $driver)) {
        $repoDriver = Join-Path (Split-Path -Parent $PSScriptRoot) 'streamer\vrbridge\pkg\pyrolinkvr'
        if (Test-Path $repoDriver) { $driver = $repoDriver }
    }
}

if (-not $Remove -and -not (Test-Path (Join-Path $driver 'driver.vrdrivermanifest'))) {
    Write-Host "ERROR: no driver.vrdrivermanifest in '$driver'." -ForegroundColor Red
    Write-Host 'Pass -DriverDir with the folder that contains the driver package.'
    exit 1
}

# Find the SteamVR runtime from OpenVR's own registration file rather than guessing a path:
# Steam can be installed on any drive, and the folder can exist as an un-downloaded stub.
$runtimeRoots = @()
$vrpathFile = Join-Path $env:LOCALAPPDATA 'openvr\openvrpaths.vrpath'
if (Test-Path $vrpathFile) {
    try {
        $paths = Get-Content $vrpathFile -Raw | ConvertFrom-Json
        if ($paths.runtime) { $runtimeRoots += $paths.runtime }
    } catch {
        Write-Host "NOTE: could not read $vrpathFile; falling back to default locations." -ForegroundColor Yellow
    }
}
$runtimeRoots += "${env:ProgramFiles(x86)}\Steam\steamapps\common\SteamVR"
$runtimeRoots += "$env:ProgramFiles\Steam\steamapps\common\SteamVR"

$vrpathreg = $null
foreach ($root in ($runtimeRoots | Select-Object -Unique)) {
    foreach ($arch in @('win64','win32')) {
        $candidate = Join-Path $root "bin\$arch\vrpathreg.exe"
        if (Test-Path $candidate) { $vrpathreg = $candidate; break }
    }
    if ($vrpathreg) { break }
}

if (-not $vrpathreg) {
    if ($Remove) {
        # SteamVR may have been uninstalled first. The driver list went with it, so there is
        # nothing to unregister there -- but the OpenXR layer lives in HKCU and would be left
        # behind pointing at a deleted file, so fall through and prune it.
        Write-Host 'NOTE: vrpathreg.exe not found; SteamVR appears to be gone already.' -ForegroundColor Yellow
        Write-Host '      Skipping driver unregistration and cleaning up the OpenXR layer only.'
    } else {
        Write-Host 'ERROR: vrpathreg.exe not found -- SteamVR does not appear to be installed.' -ForegroundColor Red
        Write-Host ''
        Write-Host 'A SteamVR folder can exist as a placeholder before the tool is downloaded.'
        Write-Host 'Check that vrserver.exe exists in the runtime folder; if it does not, install'
        Write-Host 'SteamVR from Steam (Library > Tools > SteamVR) and run it once.'
        Write-Host ''
        Write-Host 'Searched:'
        foreach ($root in ($runtimeRoots | Select-Object -Unique)) {
            $exists = Test-Path $root
            $server = Test-Path (Join-Path $root 'bin\win64\vrserver.exe')
            Write-Host ("  {0}  (folder: {1}, vrserver: {2})" -f $root, $exists, $server)
        }
        Write-Host ''
        Write-Host 'You can still test the DESKTOP mode without SteamVR:'
        Write-Host '  ..\streamer\pyrolinkvr-stream.exe --host'
        exit 1
    }
}

$running = Get-Process -Name 'vrserver','vrcompositor' -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "WARNING: SteamVR is running ($($running.Name -join ', '))." -ForegroundColor Yellow
    Write-Host '         Close it and re-run, or the registration will not take effect.' -ForegroundColor Yellow
    Write-Host ''
}

$oxrImplicitKey = 'HKCU:\Software\Khronos\OpenXR\1\ApiLayers\Implicit'

if ($Remove) {
    if ($vrpathreg) {
        & $vrpathreg removedriver "$driver"
        & $vrpathreg show
    }
    if (Test-Path $oxrImplicitKey) {
        $props = (Get-Item $oxrImplicitKey).Property
        foreach ($p in $props) {
            if ($p -like '*\pyrolinkvr_openxr_layer.json' -or $p -eq 'pyrolinkvr_openxr_layer.json') {
                Remove-ItemProperty -Path $oxrImplicitKey -Name $p -ErrorAction SilentlyContinue
            }
        }
    }
    Write-Host 'PyrolinkVR driver and OpenXR face/eye layer unregistered.' -ForegroundColor Green
    exit 0
}

$dll = Join-Path $driver 'bin\win64\driver_pyrolinkvr.dll'
if (-not (Test-Path $dll)) {
    Write-Host "ERROR: driver DLL missing: $dll" -ForegroundColor Red
    exit 1
}

& $vrpathreg adddriver "$driver"
& $vrpathreg show

$layerJson = Join-Path $driver 'bin\win64\pyrolinkvr_openxr_layer.json'
if (Test-Path $layerJson) {
    if (-not (Test-Path $oxrImplicitKey)) {
        New-Item -Path $oxrImplicitKey -Force | Out-Null
    }
    # Remove stale entries from other workspace/bundle paths before registering the current one.
    foreach ($p in (Get-Item $oxrImplicitKey).Property) {
        if ($p -like '*\pyrolinkvr_openxr_layer.json' -and $p -ne $layerJson) {
            Remove-ItemProperty -Path $oxrImplicitKey -Name $p -ErrorAction SilentlyContinue
        }
    }
    New-ItemProperty -Path $oxrImplicitKey -Name $layerJson -PropertyType DWord -Value 0 -Force | Out-Null
    Write-Host "Registered OpenXR implicit face/eye tracking layer: $layerJson" -ForegroundColor Green
}
Write-Host ''
Write-Host 'PyrolinkVR driver registered.' -ForegroundColor Green
Write-Host ''
Write-Host 'Next:'
Write-Host '  1. Start SteamVR. It should report a headset ("PyrolinkVR HMD").'
Write-Host '  2. Run:  ..\streamer\pyrolinkvr-stream.exe --host --vr'
Write-Host '  3. On the headset, open PyrolinkVR and tap Connect.'
Write-Host ''
Write-Host 'To undo:  install-driver.ps1 -Remove'