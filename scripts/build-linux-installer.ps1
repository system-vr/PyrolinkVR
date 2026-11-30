# Builds dist\pyrolinkvr-<version>-linux-x64.run using Docker (ubuntu:24.04 + dotnet 10 SDK).
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-linux-installer.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-linux-installer.ps1 -SkipCodec
param(
    [switch]$SkipCodec
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$version = (Get-Content (Join-Path $repo 'VERSION') -Raw).Trim()

$codecFlag = if ($SkipCodec) { '--skip-codec' } else { '' }
$script = @'
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq curl ca-certificates tar git cmake ninja-build g++ libx11-dev libxext-dev libpipewire-0.3-dev > /dev/null
git config --global --add safe.directory /src
cd /src
bash scripts/build-linux-installer.sh __CODEC_FLAG__
'@ -replace '__CODEC_FLAG__', $codecFlag
$b64 = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes(($script -replace "`r`n", "`n")))

Write-Host "== building PyrolinkVR $version rootless Linux installer in Docker" -ForegroundColor Cyan
& docker run --rm --entrypoint /bin/bash -v "${repo}:/src" mcr.microsoft.com/dotnet/sdk:10.0 -lc "echo '$b64' | base64 -d | bash"
if ($LASTEXITCODE -ne 0) { throw "Docker Linux installer build failed ($LASTEXITCODE)" }

$runFile = Join-Path $repo "dist\pyrolinkvr-${version}-linux-x64.run"
if (-not (Test-Path $runFile)) { throw "Expected installer not found: $runFile" }
$sizeMb = (Get-Item $runFile).Length / 1MB
Write-Host ("Installer ready: {0} ({1:N1} MB)" -f $runFile, $sizeMb) -ForegroundColor Green
