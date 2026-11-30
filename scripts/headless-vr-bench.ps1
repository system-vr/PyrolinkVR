# Runs the FULL SteamVR -> driver -> streamer -> viewer pipeline with no headset attached.
#
# WHY: every previous performance fix needed a manual device test to evaluate, so a round
# took a day and several rounds were spent chasing metrics that turned out to be wrong.
# SteamVR ships a "null" driver that simulates an HMD, which makes the whole PC side
# measurable here: the driver publishes real frames and the PC viewer stands in for the
# headset. Only the headset's own decode/present still needs the device.
#
# WHAT IT MEASURES: the streamer's per-stage line (game/driver/wait/cap/conv/enc/send).
# "driver" + "wait" is the GPU->CPU readback of the SteamVR target; "conv" is the CPU->GPU
# upload. Those three are pure pixel shuffling and are what a GPU-resident path removes.
#
# USAGE
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\headless-vr-bench.ps1
#   ... -Seconds 30 -Canvas 6216x2880
#
# Restores steamvr.vrsettings and stops SteamVR afterwards. Close SteamVR before running:
# a running vrserver keeps its own copy of the settings and ignores the null driver.
param(
    [int]$Seconds = 20,
    [string]$Bundle = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist\test-bundle'),
    [switch]$KeepSettings
)

$ErrorActionPreference = 'Stop'

$settings = 'C:\Program Files (x86)\Steam\config\steamvr.vrsettings'
$vrstartup = 'C:\Program Files (x86)\Steam\steamapps\common\SteamVR\bin\win64\vrstartup.exe'
$streamer = Join-Path $Bundle 'pc\streamer\pyrolinkvr-stream.exe'
$viewer = Join-Path $Bundle 'pc\viewer\pyrolinkvr-viewer.exe'

foreach ($p in @($settings, $vrstartup, $streamer, $viewer)) {
    if (-not (Test-Path $p)) { throw "Not found: $p" }
}

$running = Get-Process | Where-Object { $_.ProcessName -match '^(vrserver|vrcompositor)$' }
if ($running) {
    throw "SteamVR is running. Close it first (a live vrserver ignores the null driver)."
}

$backup = Get-Content $settings -Raw
$serverLog = 'C:\Program Files (x86)\Steam\logs\vrserver.txt'
$streamOut = Join-Path $env:TEMP 'pyrolinkvr-headless-stream.txt'
$viewOut = Join-Path $env:TEMP 'pyrolinkvr-headless-viewer.txt'
$streamProc = $null
$viewProc = $null

try {
    # The null HMD's render size drives the driver's canvas, so it sets what is measured.
    $json = $backup | ConvertFrom-Json
    $null_cfg = [pscustomobject]@{
        enable                  = $true
        loadPriority            = -999
        serialNumber            = 'Null Serial Number'
        modelNumber             = 'Null Model Number'
        windowX                 = 0
        windowY                 = 0
        windowWidth             = 2160
        windowHeight            = 1200
        renderWidth             = 1512
        renderHeight            = 1680
        secondsFromVsyncToPhotons = 0.01111111
        displayFrequency        = 80.0
    }
    if ($json.PSObject.Properties.Name -contains 'driver_null') {
        $json.driver_null = $null_cfg
    } else {
        $json | Add-Member -NotePropertyName driver_null -NotePropertyValue $null_cfg
    }
    $json | ConvertTo-Json -Depth 12 | Set-Content $settings -Encoding UTF8
    Write-Host 'null HMD enabled'

    Start-Process $vrstartup -ArgumentList '-novrmonitor'
    # vrserver needs time to load drivers and create the swap texture sets; publishing
    # starts only once the compositor has handed the driver its first eye textures.
    $deadline = (Get-Date).AddSeconds(60)
    $ready = $false
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 3
        if (Test-Path $serverLog) {
            $tail = Get-Content $serverLog -Tail 40 -ErrorAction SilentlyContinue
            if ($tail -match 'pyrolinkvr:.*published frame') { $ready = $true; break }
        }
    }
    if (-not $ready) { throw 'driver did not publish within 60 s; is it registered? (install-driver.ps1)' }
    Write-Host 'driver publishing; starting streamer + viewer'

    # Both ends are started detached and bounded, so a wait for a peer can never hang the
    # harness. The viewer is the client stand-in; without it the streamer only idles.
    $streamProc = Start-Process $streamer -ArgumentList '--host', '--vr', '--seconds', $Seconds `
        -WorkingDirectory (Split-Path $streamer) -RedirectStandardOutput $streamOut `
        -RedirectStandardError "$streamOut.err" -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 3
    $viewProc = Start-Process $viewer -ArgumentList '--host', '127.0.0.1', '--port', '40221' `
        -WorkingDirectory (Split-Path $viewer) -RedirectStandardOutput $viewOut `
        -RedirectStandardError "$viewOut.err" -PassThru -WindowStyle Hidden

    $streamProc.WaitForExit(($Seconds + 40) * 1000) | Out-Null

    Write-Host ''
    Write-Host '=== PC stage breakdown (last 6 windows) ==='
    if (Test-Path $streamOut) {
        Get-Content $streamOut | Where-Object { $_ -match 'game .*driver .*wait' } |
            Select-Object -Last 6 | ForEach-Object { $_.Trim() }
        Write-Host ''
        Get-Content $streamOut | Where-Object { $_ -match 'fps .*Mbps mean' } |
            Select-Object -Last 3 | ForEach-Object { $_.Trim() }
    } else {
        Write-Host 'no streamer output captured'
    }
}
finally {
    foreach ($p in @($viewProc, $streamProc)) {
        if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
    # The viewer has no --seconds bound and keeps retrying after the streamer exits, so it
    # outlives the harness unless it is stopped by name as well as by handle.
    Get-Process | Where-Object { $_.ProcessName -eq 'pyrolinkvr-viewer' } |
        ForEach-Object { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue }
    Get-Process | Where-Object { $_.ProcessName -match '^(vrserver|vrcompositor|vrmonitor)$' } |
        ForEach-Object { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue }
    if (-not $KeepSettings) {
        Set-Content $settings -Value $backup -Encoding UTF8 -NoNewline
        Write-Host ''
        Write-Host 'steamvr.vrsettings restored; SteamVR stopped.'
    }
}