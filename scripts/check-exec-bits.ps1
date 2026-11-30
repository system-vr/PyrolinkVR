<#
.SYNOPSIS
Reports tracked shell scripts that are missing their executable bit.

.DESCRIPTION
A `.sh` file created on Windows is committed as mode 100644 unless Git is told
otherwise, because `core.fileMode` is false there and NTFS has no executable bit
for Git to read. Plain `git add .` therefore cannot record 100755 on Windows.

The workflows do not depend on the bit: every shell script is invoked as
`bash <script>`, which works at any mode. This script is a local convenience for
contributors who want to run the scripts directly (`./scripts/build-codec.sh`)
on Linux or macOS, where the bit does matter.

It is advisory by default and exits 0, so it is safe to run anywhere.

.PARAMETER Fix
Apply the repair (`git update-index --chmod=+x`) to each offending file.

.PARAMETER Strict
Exit 1 when any script is missing the bit. Use this when you intend to run the
scripts directly rather than through `bash`.
#>
[CmdletBinding()]
param(
    [switch]$Fix,
    [switch]$Strict
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    $listing = git ls-files -s '*.sh'
    if ($LASTEXITCODE -ne 0) {
        Write-Host 'error: git ls-files failed; cannot inspect exec bits.' -ForegroundColor Red
        exit 1
    }

    $offenders = @()
    foreach ($line in $listing) {
        # "<mode> <sha> <stage>`t<path>"
        $parts = $line -split "`t", 2
        if ($parts.Count -ne 2) { continue }
        $mode = ($parts[0] -split '\s+')[0]
        if ($mode -ne '100755') { $offenders += $parts[1] }
    }

    if ($offenders.Count -eq 0) {
        Write-Host 'All tracked shell scripts are executable.'
        exit 0
    }

    if ($Fix) {
        git update-index --chmod=+x -- @offenders
        if ($LASTEXITCODE -ne 0) {
            Write-Host 'error: git update-index --chmod=+x failed.' -ForegroundColor Red
            exit 1
        }
        Write-Host "Marked $($offenders.Count) shell script(s) executable in the index."
        Write-Host 'Commit the mode change to record it.'
        exit 0
    }

    Write-Host "$($offenders.Count) shell script(s) are not executable:" -ForegroundColor Yellow
    foreach ($f in $offenders) { Write-Host "  $f" }
    Write-Host ''
    Write-Host 'This does not affect CI, which runs every script as `bash <script>`.'
    Write-Host 'It only matters if you run them directly on Linux or macOS.'
    Write-Host 'Repair with:'
    Write-Host '  ./scripts/check-exec-bits.ps1 -Fix'

    if ($Strict) { exit 1 }
    exit 0
}
finally {
    Pop-Location
}
