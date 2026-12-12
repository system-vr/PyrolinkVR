# Stages Android platform-tools (adb) into a streamer payload's tools/ directory
# so Direct USB (adb reverse + framed TCP) works out of the box without requiring
# users to install the Android SDK or edit PATH.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\stage-adb.ps1 `
#       -DestinationToolsDir dist\installer-payload\tools [-RequireAdb]
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$DestinationToolsDir,

    [string]$CacheDir = (Join-Path $PSScriptRoot '..\.cache\platform-tools-win'),

    [switch]$RequireAdb
)

$ErrorActionPreference = 'Stop'

$requiredFiles = @(
    'adb.exe',
    'AdbWinApi.dll',
    'AdbWinUsbApi.dll',
    'NOTICE.txt'
)

function Test-AllPresent([string]$Dir) {
    if (-not $Dir -or -not (Test-Path $Dir)) { return $false }
    foreach ($f in $requiredFiles) {
        if (-not (Test-Path (Join-Path $Dir $f))) { return $false }
    }
    return $true
}

# 1. Reuse cached download, local Android SDK, or PATH-installed platform-tools before downloading.
$sourceDir = $null
$cachedPt = Join-Path $CacheDir 'platform-tools'
$sdkPt = if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'Android\Sdk\platform-tools' } else { $null }
$pathAdbDir = $null
$adbCmd = Get-Command adb.exe -ErrorAction SilentlyContinue
if ($adbCmd -and $adbCmd.Source) {
    $pathAdbDir = Split-Path -Parent $adbCmd.Source
}

if (Test-AllPresent $cachedPt) {
    $sourceDir = $cachedPt
} elseif (Test-AllPresent $sdkPt) {
    $sourceDir = $sdkPt
} elseif (Test-AllPresent $pathAdbDir) {
    $sourceDir = $pathAdbDir
} else {
    $url = 'https://dl.google.com/android/repository/platform-tools-latest-windows.zip'
    New-Item -ItemType Directory -Force -Path $CacheDir | Out-Null
    $zipPath = Join-Path $CacheDir 'platform-tools-latest-windows.zip'
    try {
        Write-Host '  downloading Android platform-tools (Windows) for Direct USB...'
        Invoke-WebRequest -Uri $url -OutFile $zipPath -UseBasicParsing
        Expand-Archive -Path $zipPath -DestinationPath $CacheDir -Force
        Remove-Item -Force $zipPath -ErrorAction SilentlyContinue
        if (Test-AllPresent $cachedPt) {
            $sourceDir = $cachedPt
        }
    } catch {
        Remove-Item -Force $zipPath -ErrorAction SilentlyContinue
        if ($RequireAdb) {
            throw "Failed to download Android platform-tools from ${url}: $_"
        }
        Write-Warning "Could not download Android platform-tools (Direct USB will rely on system adb): $_"
        return
    }
}

if (-not $sourceDir) {
    if ($RequireAdb) { throw 'Android platform-tools files missing after extraction.' }
    Write-Warning 'Android platform-tools not found; skipping tools/ staging.'
    return
}

New-Item -ItemType Directory -Force -Path $DestinationToolsDir | Out-Null
foreach ($f in $requiredFiles) {
    Copy-Item -Path (Join-Path $sourceDir $f) -Destination (Join-Path $DestinationToolsDir $f) -Force
}

$stagedAdb = Join-Path $DestinationToolsDir 'adb.exe'
$verOut = & $stagedAdb version 2>&1
if ($LASTEXITCODE -ne 0) {
    throw "Staged adb.exe failed version check (exit $LASTEXITCODE): $verOut"
}
$firstLine = ($verOut | Select-Object -First 1)
Write-Host "  tools\adb.exe + DLLs + NOTICE.txt ($firstLine, from $sourceDir)"
