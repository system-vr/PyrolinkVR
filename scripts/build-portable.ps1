# Builds the portable (no-install) Windows x64 zip archive:
#   dist\PyrolinkVR-<version>-win-x64-portable.zip
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-portable.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-portable.ps1 -SkipPayload
param(
    [switch]$SkipPayload,
    [switch]$SkipAdb,
    [switch]$RequireAdb,
    [string[]]$RestoreSource = @()
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$version = (Get-Content (Join-Path $repo 'VERSION') -Raw).Trim()

if (-not $SkipPayload) {
    $payloadArgs = @{ Mode = 'window'; Channel = 'portable' }
    if ($SkipAdb) { $payloadArgs.SkipAdb = $true }
    if ($RequireAdb) { $payloadArgs.RequireAdb = $true }
    if ($RestoreSource.Count -gt 0) { $payloadArgs.RestoreSource = $RestoreSource }
    & (Join-Path $PSScriptRoot 'build-installer-payload.ps1') @payloadArgs
    if ($LASTEXITCODE -ne 0) { throw 'build-installer-payload.ps1 failed' }
}

$payload = Join-Path $repo 'dist\installer-payload'
if (-not (Test-Path (Join-Path $payload 'PyrolinkVR.exe'))) {
    throw "missing staged payload at $payload; run without -SkipPayload"
}

$stageRoot = Join-Path $repo 'dist\portable-stage'
$folderName = "PyrolinkVR-$version-win-x64"
$stageDir = Join-Path $stageRoot $folderName
$outZip = Join-Path $repo "dist\$folderName-portable.zip"

if (Test-Path $stageRoot) { Remove-Item $stageRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
Copy-Item (Join-Path $payload '*') $stageDir -Recurse -Force

@"
PyrolinkVR $version Portable (Windows x64)
=========================================

Desktop streaming (no installation or SteamVR required):
  Run PyrolinkVR.exe

Headset client:
  Install pyrolinkvr-client.apk onto your standalone headset and tap Connect.

SteamVR VR mode (optional):
  1. Close SteamVR.
  2. Run:
       powershell -NoProfile -ExecutionPolicy Bypass -File vrdriver\pyrolinkvr\install-driver.ps1
  3. Launch SteamVR, toggle VR Mode in PyrolinkVR, and connect.
  To unregister later:
       powershell -NoProfile -ExecutionPolicy Bypass -File vrdriver\pyrolinkvr\uninstall-driver.ps1
"@ | Set-Content -Path (Join-Path $stageDir 'README-portable.txt') -Encoding UTF8

if (Test-Path $outZip) { Remove-Item $outZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stageDir,
    $outZip,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $true)

Remove-Item $stageRoot -Recurse -Force

$sizeMb = (Get-Item $outZip).Length / 1MB
Write-Host ("Portable zip ready: {0} ({1:N1} MB)" -f $outZip, $sizeMb) -ForegroundColor Green
