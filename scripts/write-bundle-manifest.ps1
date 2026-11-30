# Writes bundle-manifest.json describing exactly what an installer payload contains.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\write-bundle-manifest.ps1 `
#       -PayloadDir dist\installer-payload -OutFile dist\installer-payload\bundle-manifest.json
#
# The installer and the app both read this file. The installer uses it to decide what to
# register; the app uses it to report what it is running as. Keeping it generated rather
# than hand-written means the two cannot drift: a payload that gains a file gains a
# manifest entry in the same step.
#
# It is deliberately a flat, boring JSON document. Inno Setup has to parse it with
# Pascal Script, which has no JSON parser, so the shape is one object per line with a
# fixed key order and no nesting beyond a single array of objects.
param(
    [Parameter(Mandatory = $true)][string]$PayloadDir,
    [Parameter(Mandatory = $true)][string]$OutFile,
    [string]$Mode = 'tray',
    [string]$Channel = 'test'
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $PayloadDir)) { throw "payload directory not found: $PayloadDir" }

$repo = Split-Path -Parent $PSScriptRoot
$versionFile = Join-Path $repo 'VERSION'
if (-not (Test-Path $versionFile)) { throw "VERSION not found at $versionFile" }
$version = (Get-Content $versionFile -Raw).Trim()

if ($Mode -notin @('tray', 'window')) {
    throw "mode must be tray or window (got '$Mode')"
}

# The files the app cannot start without. A payload missing one of these is a broken
# build, and it is much cheaper to fail here than to have the installer succeed and the
# app die on first launch with a missing-DLL dialog.
$required = @(
    'PyrolinkVR.exe',
    'PyrolinkVR.dll',
    'PyrolinkVR.Encode.dll',
    'PyrolinkVR.Platform.dll',
    'PyrolinkVR.Codec.dll',
    'PyrolinkVR.Transport.dll',
    'PyrolinkVR.Video.dll',
    'PyrolinkVR.Protocol.dll',
    'headset-profiles.default.json',
    'libpyrowave-shared-0.dll'
)

$missing = @()
foreach ($name in $required) {
    $path = Join-Path $PayloadDir $name
    if (-not (Test-Path $path)) { $missing += $name }
}
if ($missing.Count -gt 0) {
    throw "payload is missing required files: $($missing -join ', ')"
}

# The driver is optional: a desktop-only install has no SteamVR to register with, and the
# installer offers to skip it. Its presence is recorded so the installer knows whether to
# offer registration at all.
$driverDir = Join-Path $PayloadDir 'vrdriver\pyrolinkvr'
$hasDriver = (Test-Path (Join-Path $driverDir 'driver.vrdrivermanifest')) -and
             (Test-Path (Join-Path $driverDir 'bin\win64\driver_pyrolinkvr.dll'))

$files = Get-ChildItem $PayloadDir -Recurse -File |
    Where-Object { $_.Name -ne (Split-Path -Leaf $OutFile) } |
    Sort-Object FullName |
    ForEach-Object {
        [pscustomobject]@{
            path = $_.FullName.Substring($PayloadDir.Length).TrimStart('\', '/') -replace '\\', '/'
            size = $_.Length
        }
    }

$totalBytes = ($files | Measure-Object -Property size -Sum).Sum
if (-not $totalBytes) { $totalBytes = 0 }

$manifest = [ordered]@{
    schemaVersion = 1
    product       = 'PyrolinkVR'
    version       = $version
    channel       = $Channel
    mode          = $Mode
    builtAt       = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    hasDriver     = $hasDriver
    fileCount     = $files.Count
    totalBytes    = $totalBytes
    files         = $files
}

$json = $manifest | ConvertTo-Json -Depth 4
$dir = Split-Path -Parent $OutFile
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
# UTF-8 without a BOM: the app reads this with System.Text.Json, and a BOM in the middle
# of a JSON document is a parse error rather than a whitespace character.
[System.IO.File]::WriteAllText($OutFile, $json, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "Wrote $OutFile"
Write-Host ("  {0} {1}, mode {2}, {3} files, {4:N1} MB, driver: {5}" -f `
    'PyrolinkVR', $version, $Mode, $files.Count, ($totalBytes / 1MB), $hasDriver)
