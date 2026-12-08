# Runs the exact GitHub Actions SteamRT4 ARM64 Steam Frame build + ldd smoke test locally via Docker.
# Keeps Linux build artifacts in isolated ext4 Docker volumes so Windows codec\build\ is never touched.
param(
    [switch]$SkipCodec,
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot\..").Path
$repoUnix = $repo -replace '\\', '/'
$image = 'registry.gitlab.steamos.cloud/steamrt/steamrt4/sdk/arm64:4.0.20260805.254769'

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    throw 'Docker CLI not found in PATH. Install/start Docker Desktop first.'
}

if ($Clean) {
    Write-Host '== Removing cached Steam Frame Docker volumes ==' -ForegroundColor Yellow
    docker volume rm -f pyrolinkvr-frame-codec-cache pyrolinkvr-frame-build-cache | Out-Null
}

New-Item -ItemType Directory -Force -Path (Join-Path $repo 'build') | Out-Null

$skipVal = if ($SkipCodec) { '1' } else { '0' }
Write-Host "== Building Steam Frame ARM64 client in $image (SKIP_CODEC=$skipVal) ==" -ForegroundColor Cyan

& docker run --rm --platform linux/arm64 `
    -e "SKIP_CODEC=$skipVal" `
    -v "${repoUnix}:/work" `
    -v "pyrolinkvr-frame-codec-cache:/work/codec/build" `
    -v "pyrolinkvr-frame-build-cache:/work/build/steamframe-arm64" `
    -w /work `
    $image `
    bash -lc 'bash scripts/build-client-frame.sh'

if ($LASTEXITCODE -ne 0) {
    throw "Steam Frame local Docker build failed with exit code $LASTEXITCODE"
}

$zipPath = Join-Path $repo 'build\pyrolinkvr-steamframe-arm64.zip'
if (-not (Test-Path $zipPath)) {
    throw "Expected Steam Frame bundle not found at $zipPath"
}

Write-Host "== Done: $zipPath ==" -ForegroundColor Green
