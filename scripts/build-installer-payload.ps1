# Stages the installer payload: a self-contained streamer plus the SteamVR driver.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-installer-payload.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-installer-payload.ps1 -SkipPublish
#
# Output: dist\installer-payload\  (what the .iss script compiles into the installer)
#
# Why a separate staging step rather than letting Inno Setup compile straight from bin\:
#
#  1. The streamer is published self-contained, so the target machine needs no .NET
#     runtime. That is a publish, not a build, and it has to happen before the installer
#     is compiled.
#  2. The native codec is NOT part of any .NET build output. PyrolinkVR.Codec loads it by
#     path at runtime, so no project reference copies it and a publish silently omits it.
#     It is copied explicitly below.
#  3. The payload is what bundle-manifest.json describes, so the manifest and the files it
#     describes are produced by the same script and cannot disagree.
param(
    [string]$OutDir = 'dist',
    [switch]$SkipPublish,
    [string]$Mode = 'tray',
    [string]$Channel = 'test',
    [switch]$SkipAdb,
    [switch]$RequireAdb,
    # Extra NuGet sources for the self-contained restore. Needed on machines where dotnet's
    # HTTP stack cannot reach nuget.org: download the runtime packs as .nupkg files into a
    # folder and pass it here.
    [string[]]$RestoreSource = @()
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$payload = Join-Path $repo "$OutDir\installer-payload"

function Step([string]$text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Fail([string]$text) { throw $text }

# A running streamer holds its own image open, so the publish would fail with a sharing
# violation that reads like a build error. Refuse early with something actionable.
$running = Get-Process pyrolinkvr-stream, PyrolinkVR -ErrorAction SilentlyContinue
if ($running) {
    Fail ("PyrolinkVR is running (PID {0}). Quit it from the tray first: its files are locked." -f `
        (($running | ForEach-Object { $_.Id }) -join ', '))
}

$version = (Get-Content (Join-Path $repo 'VERSION') -Raw).Trim()
Step "staging payload for PyrolinkVR $version"

if (Test-Path $payload) { Remove-Item $payload -Recurse -Force }
New-Item -ItemType Directory -Force -Path $payload | Out-Null

# ---------------------------------------------------------------------------------------
Step 'publishing the streamer (self-contained, win-x64)'
# ---------------------------------------------------------------------------------------
# Self-contained because the installer must not depend on the user having a matching .NET
# runtime, and because a framework-dependent install breaks silently after a runtime
# servicing update removes the version it was built against.
if (-not $SkipPublish) {
    $gui = Join-Path $repo 'streamer\PyrolinkVR.Streamer.Gui\PyrolinkVR.Streamer.Gui.csproj'
    $publishArgs = @($gui, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-o', $payload)
    if ($RestoreSource.Count -gt 0) {
        # Restore separately so the extra sources apply: `dotnet publish` has no --source.
        # A generated NuGet.config is used rather than repeated --source arguments because
        # Windows PowerShell 5.1 does not quote native arguments, so a source path containing
        # a space (e.g. "C:\Program Files\dotnet\library-packs") is split and rejected.
        $configPath = Join-Path $payload 'nuget.restore.config'
        $entries = ($RestoreSource | ForEach-Object {
            '    <add key="{0}" value="{1}" />' -f ($_ -replace '[&<>"]', ''), $_
        }) -join "`r`n"
        $config = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
$entries
  </packageSources>
</configuration>
"@
        Set-Content -Path $configPath -Value $config -Encoding UTF8
        & dotnet restore $gui -r win-x64 --configfile $configPath
        if ($LASTEXITCODE -ne 0) { Fail "dotnet restore failed with exit code $LASTEXITCODE" }
        Remove-Item $configPath -Force
        $publishArgs += '--no-restore'
    }
    & dotnet publish @publishArgs
    if ($LASTEXITCODE -ne 0) { Fail "dotnet publish failed with exit code $LASTEXITCODE" }
} else {
    Write-Host '  skipped (-SkipPublish)'
}

# ---------------------------------------------------------------------------------------
Step 'copying the native codec'
# ---------------------------------------------------------------------------------------
# Not part of the publish output: see the header. The name is the Windows soname the
# managed loader asks for (CodecDevice.DllName).
$codecDll = Join-Path $repo 'codec\build\stage\pyrowave\out-ninja\libpyrowave-shared-0.dll'
if (-not (Test-Path $codecDll)) {
    Fail "missing native codec: $codecDll`n       Build it first: scripts\build-codec.ps1"
}
Copy-Item $codecDll $payload -Force
Write-Host ("  libpyrowave-shared-0.dll ({0:N0} bytes)" -f (Get-Item $codecDll).Length)

# Hardware codec DLL (D3D11 + Media Foundation H.264 / HEVC / AV1 encoder).
$hwCodecDll = Join-Path $repo 'codec\build-pc\bin\pyrolinkvr_hwcodec.dll'
if (-not (Test-Path $hwCodecDll)) {
    & (Join-Path $PSScriptRoot 'build-hwcodec.ps1')
    if ($LASTEXITCODE -ne 0) { Fail 'build-hwcodec.ps1 failed' }
}
if (Test-Path $hwCodecDll) {
    Copy-Item $hwCodecDll $payload -Force
    Write-Host ("  pyrolinkvr_hwcodec.dll ({0:N0} bytes)" -f (Get-Item $hwCodecDll).Length)
}

# ---------------------------------------------------------------------------------------
Step 'staging the licence files'
# ---------------------------------------------------------------------------------------
# Shipped in the installer root, the portable zips, and every Linux artifact built from
# this payload, so the binaries always travel with their licence obligations.
foreach ($doc in @('LICENSE', 'THIRD-PARTY-NOTICES.md')) {
    $src = Join-Path $repo $doc
    if (-not (Test-Path $src)) { Fail "missing licence file: $src" }
    Copy-Item $src $payload -Force
}
Write-Host '  LICENSE, THIRD-PARTY-NOTICES.md'

# ---------------------------------------------------------------------------------------
Step 'staging the SteamVR driver'
# ---------------------------------------------------------------------------------------
# Only the files SteamVR loads. The .exp and .lib beside them are import-library side
# products of the link and are dead weight in an installer.
$driverFrom = Join-Path $repo 'streamer\vrbridge\pkg\pyrolinkvr'
$driverTo = Join-Path $payload 'vrdriver\pyrolinkvr'
New-Item -ItemType Directory -Force -Path (Join-Path $driverTo 'bin\win64') | Out-Null

$driverFiles = @(
    @{ From = 'driver.vrdrivermanifest';        To = 'driver.vrdrivermanifest' },
    @{ From = 'bin\win64\driver_pyrolinkvr.dll'; To = 'bin\win64\driver_pyrolinkvr.dll' },
    @{ From = 'bin\win64\pyrolinkvr.cfg';        To = 'bin\win64\pyrolinkvr.cfg' },
    @{ From = 'bin\win64\pyrolinkvr_openxr_layer.dll';  To = 'bin\win64\pyrolinkvr_openxr_layer.dll' },
    @{ From = 'bin\win64\pyrolinkvr_openxr_layer.json'; To = 'bin\win64\pyrolinkvr_openxr_layer.json' }
)
foreach ($f in $driverFiles) {
    $src = Join-Path $driverFrom $f.From
    if (-not (Test-Path $src)) { Fail "missing driver file: $src`n       Build the driver first." }
    Copy-Item $src (Join-Path $driverTo $f.To) -Force
}
$handModelsFrom = Join-Path $driverFrom 'resources\rendermodels'
if (Test-Path $handModelsFrom) {
    $handModelsTo = Join-Path $driverTo 'resources\rendermodels'
    New-Item -ItemType Directory -Force -Path $handModelsTo | Out-Null
    Copy-Item (Join-Path $handModelsFrom '*') $handModelsTo -Recurse -Force
}
Write-Host '  vrdriver\pyrolinkvr (driver + OpenXR layer)'

# The registration scripts ship with the payload so the installer can call the same tested
# logic instead of reimplementing vrpathreg discovery and OpenXR layer registration in
# Pascal Script. install-driver.ps1 takes -DriverDir for exactly this.
foreach ($script in @('install-driver.ps1', 'uninstall-driver.ps1')) {
    $src = Join-Path $PSScriptRoot $script
    if (-not (Test-Path $src)) { Fail "missing driver script: $src" }
    Copy-Item $src (Join-Path $driverTo $script) -Force
}
Write-Host '  vrdriver\pyrolinkvr (install-driver.ps1, uninstall-driver.ps1)'

# ---------------------------------------------------------------------------------------
Step 'staging SteamVR dashboard overlay bridge'
# ---------------------------------------------------------------------------------------
$overlayDll = Join-Path $repo 'overlay\build\win64\pyrolinkvr_overlay.dll'
if (-not (Test-Path $overlayDll)) {
    & (Join-Path $PSScriptRoot 'build-overlay.ps1')
    if ($LASTEXITCODE -ne 0) { Fail 'build-overlay.ps1 failed' }
}
if (Test-Path $overlayDll) {
    Copy-Item $overlayDll (Join-Path $payload 'pyrolinkvr_overlay.dll') -Force
    Write-Host '  pyrolinkvr_overlay.dll'
}

# ---------------------------------------------------------------------------------------
Step 'staging bundled Android platform-tools (adb) for Direct USB'
# ---------------------------------------------------------------------------------------
$toolsDir = Join-Path $payload 'tools'
New-Item -ItemType Directory -Force -Path $toolsDir | Out-Null
if (-not $SkipAdb) {
    $stageAdbScript = Join-Path $PSScriptRoot 'stage-adb.ps1'
    & $stageAdbScript -DestinationToolsDir $toolsDir -RequireAdb:$RequireAdb
    if ($LASTEXITCODE -ne 0) { Fail 'stage-adb.ps1 failed' }
} else {
    Write-Host '  skipped (-SkipAdb)'
}
$headsetApkScript = Join-Path $PSScriptRoot 'install-headset-apk.ps1'
if (Test-Path $headsetApkScript) {
    Copy-Item $headsetApkScript (Join-Path $toolsDir 'install-headset-apk.ps1') -Force
    Write-Host '  tools\install-headset-apk.ps1'
}
# Optional local APK bundling: when a matching Android APK is already built locally,
# stage it into client\ so USB sideloading works offline with zero extra download.
$localApkCandidates = @(
    (Join-Path $repo "dist\pyrolinkvr-$version-android.apk"),
    (Join-Path $repo 'client-android\build\pyrolinkvr-client.apk')
)
foreach ($apkCand in $localApkCandidates) {
    if (Test-Path $apkCand) {
        $clientOut = Join-Path $payload 'client'
        New-Item -ItemType Directory -Force -Path $clientOut | Out-Null
        $targetName = "pyrolinkvr-$version-android.apk"
        Copy-Item $apkCand (Join-Path $clientOut $targetName) -Force
        Write-Host ("  client\{0} ({1:N0} bytes)" -f $targetName, (Get-Item $apkCand).Length)
        break
    }
}

# ---------------------------------------------------------------------------------------
Step 'writing bundle-manifest.json'
# ---------------------------------------------------------------------------------------
$manifest = Join-Path $payload 'bundle-manifest.json'
& (Join-Path $PSScriptRoot 'write-bundle-manifest.ps1') `
    -PayloadDir $payload -OutFile $manifest -Mode $Mode -Channel $Channel
if ($LASTEXITCODE -ne 0) { Fail 'write-bundle-manifest.ps1 failed' }

# ---------------------------------------------------------------------------------------
Step 'verifying the payload'
# ---------------------------------------------------------------------------------------
# A zero-length file in a payload is always a bug (a failed copy, a truncated download) and
# it is invisible until the app dies on first launch.
$empty = Get-ChildItem $payload -Recurse -File | Where-Object { $_.Length -eq 0 }
if ($empty) {
    Fail ("zero-length files in the payload:`n  " + (($empty | ForEach-Object { $_.FullName }) -join "`n  "))
}

$files = Get-ChildItem $payload -Recurse -File
$sizeMb = ($files | Measure-Object Length -Sum).Sum / 1MB
Write-Host ''
Write-Host ("Payload ready: {0}" -f $payload) -ForegroundColor Green
Write-Host ("  {0} files, {1:N1} MB" -f $files.Count, $sizeMb)
Write-Host ''
Write-Host 'Next: compile the installer'
Write-Host '  ISCC.exe /DAppVersion=<version> installer\PyrolinkVR.iss'
