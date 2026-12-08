# Helper to open, verify, or export codec/patches/ as a temporary git commit stack.
# Usage:
#   ./scripts/codec-patches.ps1 -Verify     # Verify series completeness + clean apply
#   ./scripts/codec-patches.ps1 -Open       # Stage codec/vendor + series as git commits in build/codec-patch-work
#   ./scripts/codec-patches.ps1 -Export     # Export commits from build/codec-patch-work back to codec/patches/
param(
    [switch]$Verify,
    [switch]$Open,
    [switch]$Export
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot\..").Path
$vendorDir = Join-Path $repo 'codec\vendor'
$patchDir = Join-Path $repo 'codec\patches'
$overlayDir = Join-Path $repo 'codec\overlay'
$seriesFile = Join-Path $patchDir 'series'
$workDir = Join-Path $repo 'build\codec-patch-work'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Normalize-StageLf([string]$dir) {
    Get-ChildItem $dir -Recurse -File | Where-Object { $_.FullName -notmatch '\\\.git\\' } | ForEach-Object {
        $bytes = [System.IO.File]::ReadAllBytes($_.FullName)
        if ([Array]::IndexOf($bytes, [byte]0) -ge 0) { return }
        $text = [System.Text.Encoding]::UTF8.GetString($bytes)
        if ($text.Contains("`r`n")) {
            [System.IO.File]::WriteAllText($_.FullName, ($text -replace "`r`n", "`n"), $utf8NoBom)
        }
    }
}

if (-not (Test-Path $seriesFile)) {
    throw "Codec patch series manifest not found: $seriesFile"
}

$seriesEntries = @(Get-Content $seriesFile |
    ForEach-Object { $_.Trim() } |
    Where-Object { $_ -and -not $_.StartsWith('#') })

if ($Verify) {
    # 1. Check every active .patch file on disk (outside disabled/) is listed in series
    $onDisk = @(Get-ChildItem -Path $patchDir -Recurse -Filter '*.patch' |
        ForEach-Object { $_.FullName.Substring($patchDir.Length + 1).Replace('\', '/') } |
        Where-Object { -not $_.StartsWith('disabled/') } |
        Sort-Object)

    $missingFromSeries = @($onDisk | Where-Object { $seriesEntries -notcontains $_ })
    if ($missingFromSeries.Count -gt 0) {
        throw "Unlisted patch files found outside disabled/: $($missingFromSeries -join ', ')"
    }

    # 2. Verify overlay exists
    $slangmosh = Join-Path $overlayDir 'shaders\slangmosh.hpp'
    if (-not (Test-Path $slangmosh)) {
        throw "Missing compiled SPIR-V overlay: $slangmosh"
    }

    # 3. Test clean apply on a fresh temp copy of codec/vendor
    $tmp = Join-Path $env:TEMP "pyrolinkvr-patch-verify-$([guid]::NewGuid().ToString('N'))"
    try {
        Copy-Item -Recurse $vendorDir $tmp
        Normalize-StageLf $tmp
        & git -C $tmp init -q
        foreach ($rel in $seriesEntries) {
            $p = Join-Path $patchDir ($rel -replace '/', '\')
            if (-not (Test-Path $p)) { throw "Series entry missing on disk: $rel" }
            & git -C $tmp apply --check --whitespace=nowarn $p
            if ($LASTEXITCODE -ne 0) { throw "Patch failed --check: $rel" }
            & git -C $tmp apply --whitespace=nowarn $p
            if ($LASTEXITCODE -ne 0) { throw "Patch failed to apply: $rel" }
        }
        Write-Host "PASS: All $($seriesEntries.Count) series patches verified cleanly." -ForegroundColor Green
    }
    finally {
        Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
    }
    return
}

if ($Open) {
    Remove-Item -Recurse -Force $workDir -ErrorAction SilentlyContinue
    Copy-Item -Recurse $vendorDir $workDir
    Normalize-StageLf $workDir
    Push-Location $workDir
    try {
        git init -q
        git config core.autocrlf false
        git add -A
        git commit -q -m "VENDOR_BASE"
        foreach ($rel in $seriesEntries) {
            git apply --whitespace=nowarn (Join-Path $patchDir ($rel -replace '/', '\'))
            if ($LASTEXITCODE -ne 0) { throw "Failed to apply $rel" }
            git add -A
            git commit -q -m $rel
        }
        Write-Host "Opened patch stack in $workDir ($($seriesEntries.Count) commits)." -ForegroundColor Cyan
        Write-Host "Edit/rebase commits there, then run ./scripts/codec-patches.ps1 -Export" -ForegroundColor Cyan
    }
    finally {
        Pop-Location
    }
    return
}

if ($Export) {
    if (-not (Test-Path (Join-Path $workDir '.git'))) {
        throw "No open patch workspace at $workDir. Run -Open first."
    }
    Push-Location $workDir
    try {
        $commits = @(git rev-list --reverse HEAD)
        # Skip commits[0] (VENDOR_BASE)
        for ($i = 1; $i -lt $commits.Count; $i++) {
            $parent = $commits[$i - 1]
            $sha = $commits[$i]
            $rel = (git log -1 --format=%s $sha).Trim()
            $outPath = Join-Path $patchDir ($rel -replace '/', '\')
            New-Item -ItemType Directory -Force -Path (Split-Path $outPath -Parent) | Out-Null
            $diff = git diff --binary $parent $sha -- . ':!shaders/slangmosh.hpp'
            [System.IO.File]::WriteAllText($outPath, (($diff -join "`n") + "`n"), $utf8NoBom)
            Write-Host "Exported: $rel"
        }
    }
    finally {
        Pop-Location
    }
    Write-Host "Export complete. Run ./scripts/codec-patches.ps1 -Verify to confirm." -ForegroundColor Green
    return
}

Write-Host "Specify -Verify, -Open, or -Export." -ForegroundColor Yellow
