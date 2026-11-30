# Builds protocol\cpp\conformance\conformance.exe with the MSVC toolchain.
# Requires Visual Studio with C++ tools (cl.exe) on the machine.
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot   # scripts\ -> repo root
$conf = Join-Path $repo 'protocol\cpp\conformance'
$gen  = Join-Path $conf 'generated'
$inc  = Join-Path $repo 'protocol\cpp\thirdparty\flatbuffers\include'
# The harness compiles the headset client's real uplink encoder, so the C# receiver is
# tested against the code that runs on the device rather than a copy of it.
$clientNative = Join-Path $repo 'client-android\native'
$uplinkSrc = Join-Path $clientNative 'tracking\tracking_uplink.cpp'

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { Write-Error 'vswhere.exe not found; is Visual Studio installed?' }
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) { Write-Error 'No Visual Studio installation with C++ tools found.' }

$vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
if (-not (Test-Path $vcvars)) { Write-Error "vcvars64.bat not found at $vcvars" }

$outDir = Join-Path $conf 'out'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

# vcvars + cl must share one cmd.exe process so the environment sticks.
# /Fo keeps .obj intermediates out of the caller's working directory.
$cmd = "call `"$vcvars`" >nul && cd /d `"$conf`" && cl /nologo /EHsc /W4 /D_CRT_SECURE_NO_WARNINGS /O2 /I `"$inc`" /I `"$gen`" /I `"$clientNative`" /I `"$clientNative\transport`" /I `"$repo\streamer\vrbridge`" /Fo`"$outDir\\`" /Fe`"$outDir\conformance.exe`" `"$conf\conformance_main.cpp`" `"$uplinkSrc`""
& $env:ComSpec /c $cmd
if ($LASTEXITCODE -ne 0) { Write-Error "cl.exe failed with exit code $LASTEXITCODE" }
Write-Host "Built $outDir\conformance.exe"