# Builds and runs the host C++ unit test suite (device_traits, vr_math, vr_config, transport).
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw 'vswhere.exe not found' }
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) { throw 'No Visual Studio installation with C++ tools found.' }
$vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'

$testDir = Join-Path $repo 'tests\native'
$outDir = Join-Path $testDir 'out'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$bridge = Join-Path $repo 'streamer\vrbridge'
$openvr = Join-Path $bridge 'thirdparty\openvr'
$openxr = Join-Path $repo 'client-android\native\openxr'
$net = Join-Path $repo 'client-android\native\net'
$transport = Join-Path $repo 'client-android\native\transport'
$sodiumStub = Join-Path $testDir 'sodium_stub'
$androidStub = Join-Path $testDir 'android_stub'
$nativeDir = Join-Path $repo 'client-android\native'
$linuxDir = Join-Path $repo 'client-linux'

$exe = Join-Path $outDir 'native_tests.exe'
$cmd = "call `"$vcvars`" >nul && cd /d `"$testDir`" && cl /nologo /std:c++17 /EHsc /W3 /O2 /D_CRT_SECURE_NO_WARNINGS " +
       "/I`"$bridge`" /I`"$openvr`" /I`"$openxr`" /I`"$net`" /I`"$transport`" /I`"$sodiumStub`" /I`"$androidStub`" /I`"$nativeDir`" /I`"$linuxDir`" " +
       "/Fo`"$outDir\\`" /Fe`"$exe`" " +
       "`"$testDir\native_tests.cpp`" `"$openxr\device_traits.cpp`" `"$transport\transport.cpp`" " +
       "`"$nativeDir\log.cpp`" `"$linuxDir\linux_settings.cpp`" `"$bridge\lighthouse_finger_overlay.cpp`""
& $env:ComSpec /c $cmd
if ($LASTEXITCODE -ne 0) { throw "cl.exe (native_tests) failed with exit code $LASTEXITCODE" }

& $exe
if ($LASTEXITCODE -ne 0) { throw "native_tests.exe failed with exit code $LASTEXITCODE" }
