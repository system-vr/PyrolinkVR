<#
.SYNOPSIS
    Runs the local Windows CI gate mirroring .github/workflows/ci.yml.

.DESCRIPTION
    Executes the repository integrity checks, host C++ native tests,
    conformance harness build, and the full .NET solution test suite in Debug
    mode (matching GitHub Actions). Designed to be fast (~15-30 s) so it can
    be run manually before pushing.

.PARAMETER RebuildCodec
    Force rebuilding the native Pyrowave codec DLL (scripts/build-codec.ps1).
    By default, skips if libpyrowave-shared-0.dll is already present.

.PARAMETER RebuildConformance
    Force rebuilding the C++ conformance harness (scripts/build-conformance.ps1).

.PARAMETER IncludeAndroid
    Also run scripts/build-client.ps1 to verify the Android APK compiles & signs.

.PARAMETER Configuration
    .NET build/test configuration. Defaults to Debug (matches ci.yml).

.EXAMPLE
    .\scripts\ci-local.ps1
    .\scripts\ci-local.ps1 -IncludeAndroid
    .\scripts\ci-local.ps1 -RebuildCodec -RebuildConformance
#>
[CmdletBinding()]
param(
    [switch]$RebuildCodec,
    [switch]$RebuildConformance,
    [switch]$IncludeAndroid,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

$swTotal = [System.Diagnostics.Stopwatch]::StartNew()
$stepNum = 0
$totalSteps = 7 + $(if ($IncludeAndroid) { 1 } else { 0 })

function Invoke-Step {
    param(
        [string]$Title,
        [scriptblock]$Action
    )
    $script:stepNum++
    Write-Host "`n== [$($script:stepNum)/$totalSteps] $Title" -ForegroundColor Cyan
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & $Action
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {
        throw "Step '$Title' failed with exit code $LASTEXITCODE"
    }
    $sw.Stop()
    Write-Host ("   OK ({0:F1}s)" -f $sw.Elapsed.TotalSeconds) -ForegroundColor Green
}

try {
    Invoke-Step "Check internal doc links" {
        & "$PSScriptRoot\check-doc-links.ps1"
    }

    Invoke-Step "Check vendored codec integrity" {
        & "$PSScriptRoot\check-vendor-integrity.ps1"
    }

    Invoke-Step "Check workflow CLI flags" {
        & "$PSScriptRoot\check-workflow-cli-flags.ps1"
    }

    Invoke-Step "Verify VERSION matches AndroidManifest.xml" {
        $ver = (Get-Content "$repoRoot\VERSION" -Raw).Trim()
        $manifest = Get-Content "$repoRoot\client-android\app\AndroidManifest.xml" -Raw
        if ($manifest -notmatch "android:versionName=`"$([regex]::Escape($ver))`"") {
            throw "VERSION ($ver) does not match android:versionName in client-android/app/AndroidManifest.xml"
        }
        Write-Host "   VERSION = $ver (matches AndroidManifest.xml)"
    }

    Invoke-Step "Build & run host C++ native tests" {
        & "$PSScriptRoot\run-native-tests.ps1"
    }

    Invoke-Step "Ensure C++ conformance harness & native codec" {
        $conformanceExe = Join-Path $repoRoot "protocol\cpp\conformance\out\conformance.exe"
        $conformanceInputs = @(
            (Join-Path $repoRoot "protocol\cpp\conformance\conformance_main.cpp"),
            (Join-Path $repoRoot "protocol\cpp\conformance\generated\pyrolinkvr_generated.h"),
            (Join-Path $repoRoot "client-android\native\tracking\tracking_uplink.cpp"),
            (Join-Path $repoRoot "client-android\native\tracking\tracking_uplink.h"),
            (Join-Path $repoRoot "streamer\vrbridge\hand_tracking_channel.h")
        )
        $conformanceStale = -not (Test-Path $conformanceExe)
        if (-not $conformanceStale) {
            $exeTime = (Get-Item $conformanceExe).LastWriteTimeUtc
            $newestInput = (
                $conformanceInputs |
                Where-Object { Test-Path $_ } |
                ForEach-Object { (Get-Item $_).LastWriteTimeUtc } |
                Measure-Object -Maximum
            ).Maximum
            if ($newestInput -gt $exeTime) {
                $conformanceStale = $true
            }
        }
        if ($RebuildConformance -or $conformanceStale) {
            & "$PSScriptRoot\build-conformance.ps1"
        } else {
            Write-Host "   conformance.exe is up to date (use -RebuildConformance to force)"
        }

        $codecDll = Join-Path $repoRoot "codec\build\stage\pyrowave\out-ninja\libpyrowave-shared-0.dll"
        if ($RebuildCodec -or -not (Test-Path $codecDll)) {
            & "$PSScriptRoot\build-codec.ps1"
        } else {
            Write-Host "   libpyrowave-shared-0.dll already built (use -RebuildCodec to force)"
        }
    }

    Invoke-Step "Run all .NET tests ($Configuration, PyrolinkVR.sln)" {
        dotnet test "$repoRoot\PyrolinkVR.sln" -c $Configuration --nologo
    }

    if ($IncludeAndroid) {
        Invoke-Step "Build & sign Android APK" {
            & "$PSScriptRoot\build-client.ps1"
        }
    }

    $swTotal.Stop()
    Write-Host ("`nALL LOCAL CI CHECKS PASSED in {0:F1}s" -f $swTotal.Elapsed.TotalSeconds) -ForegroundColor Green
}
finally {
    Pop-Location
}
