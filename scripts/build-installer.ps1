# Builds the PyrolinkVR installer end to end.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-installer.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-installer.ps1 -SkipPayload
#
# Output: dist\PyrolinkVR-<version>-setup.exe
#
# Two steps, because they fail for different reasons and the second is cheap to re-run:
# build-installer-payload.ps1 stages and verifies the files, then ISCC compresses them.
param(
    [switch]$SkipPayload,
    [string]$Mode = 'tray',
    [string]$Channel = 'test',
    [switch]$SkipAdb,
    [switch]$RequireAdb,
    # Extra NuGet sources for the self-contained restore; see build-installer-payload.ps1.
    [string[]]$RestoreSource = @()
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$version = (Get-Content (Join-Path $repo 'VERSION') -Raw).Trim()

function Step([string]$text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Fail([string]$text) { throw $text }

# Inno Setup installs per-user by default, so it is not under Program Files. Check the
# per-user location first: that is where winget and the normal installer both put it.
function Find-Iscc {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c)) { return $c }
    }
    return $null
}

if (-not $SkipPayload) {
    Step "staging the payload for $version"
    $payloadArgs = @{
        Mode    = $Mode
        Channel = $Channel
    }
    if ($SkipAdb) { $payloadArgs.SkipAdb = $true }
    if ($RequireAdb) { $payloadArgs.RequireAdb = $true }
    if ($RestoreSource.Count -gt 0) { $payloadArgs.RestoreSource = $RestoreSource }
    & (Join-Path $PSScriptRoot 'build-installer-payload.ps1') @payloadArgs
    if ($LASTEXITCODE -ne 0) { Fail 'build-installer-payload.ps1 failed' }
} else {
    Write-Host 'skipping the payload (-SkipPayload)' -ForegroundColor Yellow
}

function New-WizardImages {
    param([string]$RepoRoot, [string]$OutDir)
    $logoPath = Join-Path $RepoRoot 'logo\pyrolinkvr_logo_512.png'
    if (-not (Test-Path $logoPath)) { return }
    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

    Add-Type -AssemblyName System.Drawing
    $logo = [System.Drawing.Image]::FromFile($logoPath)
    try {
        # 328x628 (2x Inno 164x314) dark-slate welcome/finish side banner.
        $banner = [System.Drawing.Bitmap]::new(328, 628, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
        try {
            $g = [System.Drawing.Graphics]::FromImage($banner)
            try {
                $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
                $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::ClearTypeGridFit

                $bgRect = [System.Drawing.Rectangle]::new(0, 0, 328, 628)
                $bgBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
                    $bgRect,
                    [System.Drawing.Color]::FromArgb(28, 33, 40),
                    [System.Drawing.Color]::FromArgb(17, 20, 24),
                    [System.Drawing.Drawing2D.LinearGradientMode]::Vertical)
                try { $g.FillRectangle($bgBrush, $bgRect) } finally { $bgBrush.Dispose() }

                $g.DrawImage($logo, [System.Drawing.Rectangle]::new(54, 150, 220, 220))

                $sf = [System.Drawing.StringFormat]::new()
                $sf.Alignment = [System.Drawing.StringAlignment]::Center
                $titleFont = [System.Drawing.Font]::new('Segoe UI', 21, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Point)
                $subFont = [System.Drawing.Font]::new('Segoe UI', 10.5, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Point)
                $titleBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(242, 246, 250))
                $subBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(148, 163, 184))
                try {
                    $g.DrawString('PyrolinkVR', $titleFont, $titleBrush, [System.Drawing.RectangleF]::new(16, 392, 296, 44), $sf)
                    $g.DrawString('Wireless PCVR Streamer', $subFont, $subBrush, [System.Drawing.RectangleF]::new(16, 438, 296, 28), $sf)
                } finally {
                    $sf.Dispose(); $titleFont.Dispose(); $subFont.Dispose(); $titleBrush.Dispose(); $subBrush.Dispose()
                }
            } finally { $g.Dispose() }
            $banner.Save((Join-Path $OutDir 'wizard-banner.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp)
        } finally { $banner.Dispose() }

        # 110x116 (2x Inno 55x58) top-right header mark on white.
        $small = [System.Drawing.Bitmap]::new(110, 116, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
        try {
            $g = [System.Drawing.Graphics]::FromImage($small)
            try {
                $g.Clear([System.Drawing.Color]::White)
                $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
                $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $g.DrawImage($logo, [System.Drawing.Rectangle]::new(7, 10, 96, 96))
            } finally { $g.Dispose() }
            $small.Save((Join-Path $OutDir 'wizard-small.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp)
        } finally { $small.Dispose() }
    } finally { $logo.Dispose() }
}

Step 'compiling the installer'
New-WizardImages -RepoRoot $repo -OutDir (Join-Path $repo 'dist\installer-assets')
$iscc = Find-Iscc
if (-not $iscc) {
    Fail @'
ISCC.exe not found. Install Inno Setup 6:
  winget install --id JRSoftware.InnoSetup
'@
}
Write-Host "  $iscc"

$iss = Join-Path $repo 'installer\PyrolinkVR.iss'
& $iscc "/DAppVersion=$version" $iss
if ($LASTEXITCODE -ne 0) { Fail "ISCC failed with exit code $LASTEXITCODE" }

$setup = Join-Path $repo "dist\PyrolinkVR-$version-setup.exe"
if (-not (Test-Path $setup)) { Fail "ISCC reported success but $setup is missing" }

$sizeMb = (Get-Item $setup).Length / 1MB
Write-Host ''
Write-Host ("Installer ready: {0}" -f $setup) -ForegroundColor Green
Write-Host ("  {0:N1} MB" -f $sizeMb)
