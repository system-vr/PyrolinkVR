# Builds the GPU-resident encode bench (codec/gpu-encode-bench).
#
# WHY: the C# bench only reaches pyrowave_encoder_encode_cpu_synchronous, which stages
# every plane across PCIe per frame. That measures upload, not encode. This harness
# keeps its images device-resident and times only the GPU encode (see
# codec/interface-contract.md).
#
# It lives outside codec/vendor because that tree is read-only and integrity-checked
# (codec/vendor-manifest.txt). It links the already-built pyrowave-shared DLL and
# resolves Vulkan at runtime, so no Vulkan SDK is required.
#
# WARNING: run it on the machine whose performance you care about. An iGPU result is a
# lower bound; a discrete GPU will be substantially faster.
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$src = Join-Path $repo 'codec\gpu-encode-bench\gpu_encode_bench.cpp'
$out = Join-Path $repo 'codec\gpu-encode-bench\build'
$stage = Join-Path $repo 'codec\build\stage\pyrowave'
$dllDir = Join-Path $stage 'out-ninja'
$vulkanInclude = Join-Path $stage 'Granite\third_party\khronos\vulkan-headers\include'

if (-not (Test-Path $src)) { throw "Source not found: $src" }
if (-not (Test-Path (Join-Path $dllDir 'pyrowave-shared.lib'))) {
    throw "Codec not built. Run scripts\build-codec.ps1 first (needs pyrowave-shared.lib in $dllDir)."
}
if (-not (Test-Path $vulkanInclude)) {
    throw "Vulkan headers not found at $vulkanInclude. Run scripts\build-codec.ps1 first."
}

New-Item -ItemType Directory -Force -Path $out | Out-Null

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw 'vswhere.exe not found; a Visual Studio install is required.' }
$vsPath = & $vswhere -latest -products * -property installationPath
$vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
if (-not (Test-Path $vcvars)) { throw "vcvars64.bat not found under $vsPath" }

# vcvars and cl must share one cmd.exe process, or cl is not on PATH.
$cmd = "call `"$vcvars`" >nul && cd /d `"$repo`" && " +
       "cl /nologo /std:c++20 /O2 /EHsc /I`"$stage`" /I`"$vulkanInclude`" " +
       "`"$src`" /Fe:`"$out\gpu-encode-bench.exe`" " +
       "/link /LIBPATH:`"$dllDir`" pyrowave-shared.lib"
& $env:ComSpec /c $cmd
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }

Copy-Item (Join-Path $dllDir 'libpyrowave-shared-0.dll') $out -Force
Write-Host "Built $out\gpu-encode-bench.exe"
Write-Host "Run it on the target machine, e.g.:"
Write-Host "  .\codec\gpu-encode-bench\build\gpu-encode-bench.exe --width 3840 --height 2160"