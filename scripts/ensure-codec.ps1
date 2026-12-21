# Ensures the native PyroWave codec (PC DLL or Android arm64 .so) is built and up to date.
#
# Computes a SHA-256 fingerprint across all codec build inputs (codec\vendor, codec\patches,
# codec\overlay, codec\granite-ycocg.patch, and the target build script) and compares it
# against a stamp under codec\build\. Rebuilds automatically whenever the artifact is missing,
# any patch/shader/source/series entry changed (including reverts or deletions), or -Force is set.
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('pc', 'android')]
    [string]$Target,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = Split-Path -Parent $PSScriptRoot
$buildDir = Join-Path $repo 'codec\build'

if ($Target -eq 'pc') {
    $label = 'PC codec'
    $artifact = Join-Path $repo 'codec\build\stage\pyrowave\out-ninja\libpyrowave-shared-0.dll'
    $stampPath = Join-Path $buildDir '.pc-codec.sha256'
    $buildScript = Join-Path $repo 'scripts\build-codec.ps1'
} else {
    $label = 'Android codec'
    $artifact = Join-Path $repo 'codec\build\android-arm64\libpyrowave-shared-0.so'
    $stampPath = Join-Path $buildDir '.android-codec.sha256'
    $buildScript = Join-Path $repo 'scripts\build-codec-android.ps1'
}

function Get-CodecInputState {
    param([string]$RepoRoot, [string]$ScriptPath)

    $files = New-Object System.Collections.Generic.List[System.IO.FileInfo]

    foreach ($dirRel in @('codec\vendor', 'codec\patches', 'codec\overlay')) {
        $dirPath = Join-Path $RepoRoot $dirRel
        if (Test-Path $dirPath) {
            foreach ($f in @(Get-ChildItem -Path $dirPath -Recurse -File)) {
                if ($dirRel -eq 'codec\vendor' -and $f.Name -eq 'VENDORED.md') { continue }
                $files.Add($f)
            }
        }
    }

    foreach ($singlePath in @((Join-Path $RepoRoot 'codec\granite-ycocg.patch'), $ScriptPath)) {
        if (Test-Path $singlePath) {
            $files.Add((Get-Item $singlePath))
        }
    }

    $rootPrefix = $RepoRoot.TrimEnd('\', '/') + '\'
    $sorted = @($files | Sort-Object { $_.FullName.ToLowerInvariant() })

    $sha = [System.Security.Cryptography.SHA256]::Create()
    $maxWriteUtc = [DateTime]::MinValue
    $buf = New-Object byte[] 65536
    try {
        foreach ($f in $sorted) {
            if ($f.LastWriteTimeUtc -gt $maxWriteUtc) {
                $maxWriteUtc = $f.LastWriteTimeUtc
            }
            $rel = $f.FullName
            if ($rel.StartsWith($rootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                $rel = $rel.Substring($rootPrefix.Length)
            }
            $header = [System.Text.Encoding]::UTF8.GetBytes(($rel -replace '\\', '/').ToLowerInvariant() + "`0" + $f.Length + "`0")
            [void]$sha.TransformBlock($header, 0, $header.Length, $null, 0)

            $fs = [System.IO.File]::OpenRead($f.FullName)
            try {
                while (($read = $fs.Read($buf, 0, $buf.Length)) -gt 0) {
                    [void]$sha.TransformBlock($buf, 0, $read, $null, 0)
                }
            } finally {
                $fs.Dispose()
            }
        }
        [void]$sha.TransformFinalBlock([byte[]]@(), 0, 0)
        $hashHex = ([BitConverter]::ToString($sha.Hash) -replace '-', '').ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }

    return [PSCustomObject]@{
        Hash        = $hashHex
        FileCount   = $sorted.Count
        MaxWriteUtc = $maxWriteUtc
    }
}

$state = Get-CodecInputState -RepoRoot $repo -ScriptPath $buildScript
$shortHash = $state.Hash.Substring(0, 12)

$needsBuild = $false
$reason = ''

if ($Force) {
    $needsBuild = $true
    $reason = 'forced rebuild'
} elseif (-not (Test-Path $artifact)) {
    $needsBuild = $true
    $reason = 'output binary missing'
} else {
    $artInfo = Get-Item $artifact
    $savedHash = ''
    $stampInfo = $null
    if (Test-Path $stampPath) {
        $stampInfo = Get-Item $stampPath
        $savedHash = (Get-Content -Path $stampPath -Raw).Trim().ToLowerInvariant()
    }

    if ($savedHash -eq $state.Hash) {
        $needsBuild = $false
    } elseif ($artInfo.LastWriteTimeUtc -gt $state.MaxWriteUtc -and
              ($null -eq $stampInfo -or $artInfo.LastWriteTimeUtc -gt $stampInfo.LastWriteTimeUtc)) {
        # Artifact was already rebuilt manually after the latest codec input change; record fingerprint.
        New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
        Set-Content -Path $stampPath -Value $state.Hash -Encoding ASCII -NoNewline
        Write-Host "$label already newer than all $($state.FileCount) codec inputs (sha256 $shortHash); recorded stamp and skipping."
        exit 0
    } else {
        $needsBuild = $true
        $reason = if ([string]::IsNullOrEmpty($savedHash)) {
            'codec inputs newer than existing binary'
        } else {
            'codec sources, patches, or overlay changed'
        }
    }
}

if (-not $needsBuild) {
    Write-Host "$label up to date (sha256 $shortHash, $($state.FileCount) inputs); skipping."
    exit 0
}

Write-Host "$label stale ($reason); building via $(Split-Path -Leaf $buildScript)..."
& $buildScript
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}
if (-not (Test-Path $artifact)) {
    throw "$label build completed but output is still missing: $artifact"
}

New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
Set-Content -Path $stampPath -Value $state.Hash -Encoding ASCII -NoNewline
Write-Host "$label fingerprint updated (sha256 $shortHash)."
