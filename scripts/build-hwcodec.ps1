# Builds the PyrolinkVR Windows Hardware Video Encoder DLL (pyrolinkvr_hwcodec.dll)
# using D3D11 HLSL YUV/P010 conversion + Direct NVENC / Direct AMD AMF / Hardware MFTs
# for ultra-low-latency H.264, HEVC, and AV1 encoding.
param(
    [switch]$FetchAmf
)
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$srcDir = Join-Path $repo 'codec\hwcodec'
$outDir = Join-Path $repo 'codec\build-pc\bin'
$objDir = Join-Path $srcDir 'build'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
New-Item -ItemType Directory -Force -Path $objDir | Out-Null

$amfStageDir = Join-Path $repo 'codec\build\AMF'
if ($FetchAmf -and -not (Test-Path (Join-Path $amfStageDir 'amf\public\include\core\Factory.h'))) {
    Write-Host 'Fetching MIT-licensed AMD AMF SDK headers (tag v1.4.35)...'
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $amfStageDir) | Out-Null
    git clone --depth 1 --branch v1.4.35 https://github.com/GPUOpen-LibrariesAndSDKs/AMF.git $amfStageDir
    if ($LASTEXITCODE -ne 0) { throw "Failed to clone AMD AMF SDK (exit code $LASTEXITCODE)" }
}

$amfInclude = $null
$amfCandidates = @()
if ($env:AMF_SDK_DIR) {
    $amfCandidates += @(
        $env:AMF_SDK_DIR,
        (Join-Path $env:AMF_SDK_DIR 'amf\public\include'),
        (Join-Path $env:AMF_SDK_DIR 'include')
    )
}
$amfCandidates += @(
    (Join-Path $srcDir 'third_party\amf\amf\public\include'),
    (Join-Path $srcDir 'third_party\amf\include'),
    (Join-Path $amfStageDir 'amf\public\include')
)
foreach ($cand in $amfCandidates) {
    if ($cand -and (Test-Path (Join-Path $cand 'core\Factory.h'))) {
        $amfInclude = (Resolve-Path $cand).Path
        break
    }
}

$amfFlags = ''
if ($amfInclude) {
    $amfFlags = "/I`"$amfInclude`" /DPYROLINKVR_HAVE_AMF_SDK=1 "
    Write-Host "Direct AMD AMF SDK enabled: $amfInclude"
} else {
    Write-Host 'AMD AMF SDK headers not found (Radeon will use HW MFT fallback; run with -FetchAmf to enable Direct AMF)'
}

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw 'vswhere.exe not found; is Visual Studio installed?' }
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) { throw 'No Visual Studio installation with C++ tools found.' }
$vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
if (-not (Test-Path $vcvars)) { throw "vcvars64.bat not found at $vcvars" }

$src = Join-Path $srcDir 'pyrolinkvr_hwcodec.cpp'
$dll = Join-Path $outDir 'pyrolinkvr_hwcodec.dll'
$cmd = "call `"$vcvars`" >nul && cd /d `"$srcDir`" && cl /nologo /std:c++17 /O2 /EHsc /W3 /MD /LD " +
       "/I`"$srcDir`" $amfFlags/Fo`"$objDir\\`" /Fe`"$dll`" `"$src`" " +
       "/link d3d11.lib d3dcompiler.lib dxgi.lib mfplat.lib mfuuid.lib strmiids.lib ole32.lib oleaut32.lib"
& $env:ComSpec /c $cmd
if ($LASTEXITCODE -ne 0) { throw "cl.exe failed with exit code $LASTEXITCODE" }

$sz = (Get-Item $dll).Length
Write-Host "Built $dll ($([math]::Round($sz / 1KB, 1)) KB)"
