# Fails if the vendored codec has been edited in place.
#
# The vendored copy is read-only input at a pinned commit. Changes belong in
# codec/patches/ so that "what is vendored" and "what we changed" stay separable.
# Editing a file in codec/vendor silently destroys the pin's meaning: you can no
# longer tell whether a behavioural difference comes from upstream or from us.
#
# The check compares the current tree against a recorded manifest of the content as
# it was vendored. Regenerating the manifest is a deliberate act that accompanies a
# re-pin, not something to do when the check fails.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$vendor = Join-Path $repo 'codec\vendor'
$manifest = Join-Path $repo 'codec\vendor-manifest.txt'

if (-not (Test-Path $vendor)) {
    Write-Error "Vendored codec not found at $vendor"
}

# The manifest is the authoritative record of the pinned content.
$expected = @{}
foreach ($line in Get-Content $manifest) {
    if ($line -match '^([0-9a-f]{64})  (.+)$') {
        $expected[$Matches[2]] = $Matches[1]
    }
}

if ($expected.Count -eq 0) {
    Write-Error "Manifest at $manifest is empty or malformed"
}

$actual = @{}
Push-Location $vendor
try {
    # Vendor paths that .gitattributes marks "-text" are stored byte-for-byte, so they are
    # hashed raw. Everything else is stored LF-normalised, so CR is stripped before hashing.
    # Without this, a Windows worktree with core.autocrlf=true hashes CRLF bytes and every
    # text file reports as MODIFIED on a checkout that is actually pristine.
    $binary = @{}
    Push-Location $repo
    try {
        foreach ($line in (git ls-files --eol codec/vendor)) {
            if ($line -match 'attr/-text\s+(codec/vendor/.+)$') {
                $binary[$Matches[1].Substring('codec/vendor/'.Length)] = $true
            }
        }
    }
    finally { Pop-Location }

    # Without git there is no attribute information, so fall back to the two paths
    # .gitattributes marks -text. Guessing wrong here would report a false MODIFIED.
    if ($binary.Count -eq 0) {
        $binary['assets/fossilize/db.foz'] = $true
        $binary['assets/shader_cache.json'] = $true
        $binary['metal/pyrowave.xcodeproj/project.pbxproj'] = $true
    }

    Get-ChildItem -Recurse -File | ForEach-Object {
        $rel = $_.FullName.Substring($vendor.Length + 1).Replace('\', '/')
        # VENDORED.md is ours, not upstream's.
        if ($rel -eq 'VENDORED.md') { return }
        $bytes = [System.IO.File]::ReadAllBytes($_.FullName)
        if (-not $binary[$rel]) {
            $out = New-Object System.Collections.Generic.List[byte] ($bytes.Length)
            for ($i = 0; $i -lt $bytes.Length; $i++) {
                if ($bytes[$i] -eq 13 -and ($i + 1) -lt $bytes.Length -and $bytes[$i + 1] -eq 10) { continue }
                $out.Add($bytes[$i])
            }
            $bytes = $out.ToArray()
        }
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try {
            $actual[$rel] = ([System.BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant()
        }
        finally { $sha.Dispose() }
    }
}
finally {
    Pop-Location
}

$problems = @()

foreach ($path in $expected.Keys) {
    if (-not $actual.ContainsKey($path)) {
        $problems += "MISSING: $path"
    }
    elseif ($actual[$path] -ne $expected[$path]) {
        $problems += "MODIFIED: $path"
    }
}

foreach ($path in $actual.Keys) {
    if (-not $expected.ContainsKey($path)) {
        $problems += "ADDED: $path"
    }
}

if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Host $_ }
    Write-Error @"
$($problems.Count) problem(s) in the vendored codec.

codec/vendor is read-only at the pinned commit. If a change is intended, put it in
codec/patches/ as a diff instead. If this is a deliberate re-pin, regenerate the
manifest as part of the same commit and say so in the message.
"@
}

Write-Host "Vendored codec matches the manifest ($($expected.Count) files)."

$patchHelper = Join-Path $PSScriptRoot 'codec-patches.ps1'
if (Test-Path $patchHelper) {
    & $patchHelper -Verify
    if ($LASTEXITCODE -ne 0) {
        throw "Codec patch series verification failed."
    }
}