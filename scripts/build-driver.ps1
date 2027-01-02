# Builds the PyrolinkVR SteamVR driver (driver_pyrolinkvr.dll) with the MSVC toolchain.
#
# The driver is native C++ because SteamVR only loads native drivers. It composites both eyes
# side-by-side and publishes them through the shared-memory frame channel; the C# streamer
# does the encode and transport. See streamer/vrbridge/README.md.
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$bridge = Join-Path $repo 'streamer\vrbridge'
$openvr = Join-Path $bridge 'thirdparty\openvr'

if (-not (Test-Path (Join-Path $openvr 'openvr_driver.h'))) {
    throw "openvr_driver.h not found at $openvr"
}

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw 'vswhere.exe not found; is Visual Studio installed?' }
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) { throw 'No Visual Studio installation with C++ tools found.' }

$vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
if (-not (Test-Path $vcvars)) { throw "vcvars64.bat not found at $vcvars" }

$pkg = Join-Path $bridge 'pkg\pyrolinkvr\bin\win64'
$obj = Join-Path $bridge 'build'
New-Item -ItemType Directory -Force -Path $pkg | Out-Null
New-Item -ItemType Directory -Force -Path $obj | Out-Null

# vcvars + cl must share one cmd.exe process so the environment sticks.
# /MD matches the CRT SteamVR's own modules use; a static CRT here would give the DLL its own
# heap and allocator state, which is a known source of cross-module crashes.
$src = Join-Path $bridge 'driver_pyrolinkvr.cpp'
$dmSrc = Join-Path $bridge 'direct_mode.cpp'
$lfoSrc = Join-Path $bridge 'lighthouse_finger_overlay.cpp'
$dll = Join-Path $pkg 'driver_pyrolinkvr.dll'
$cmd = "call `"$vcvars`" >nul && cd /d `"$bridge`" && cl /nologo /std:c++17 /O2 /EHsc /W3 /MD /LD /D_CRT_SECURE_NO_WARNINGS " +
       "/I`"$openvr`" /I`"$bridge`" /Fo`"$obj\\`" /Fe`"$dll`" `"$src`" `"$dmSrc`" `"$lfoSrc`" " +
       "/link d3d11.lib dxgi.lib d3dcompiler.lib user32.lib"
& $env:ComSpec /c $cmd
if ($LASTEXITCODE -ne 0) { throw "cl.exe failed with exit code $LASTEXITCODE" }

# The manifest is what makes SteamVR treat this as a runtime driver rather than a device
# plugin: alwaysActivate loads it without a matching USB device present.
$manifest = Join-Path $bridge 'pkg\pyrolinkvr\driver.vrdrivermanifest'
if (-not (Test-Path $manifest)) { throw "manifest missing: $manifest" }

# Config beside the DLL. The template is tracked in the repo (bin\ is gitignored) and is
# the source of truth: it is refreshed on every build so a new knob actually reaches the
# bundle. Copying only when absent left a stale file behind that still advertised removed
# keys, so a build appeared to ship a setting the driver had never heard of.
$cfg = Join-Path $pkg 'pyrolinkvr.cfg'
$template = Join-Path $bridge 'pyrolinkvr.cfg'
if (Test-Path $template) {
    Copy-Item $template $cfg -Force
} elseif (-not (Test-Path $cfg)) {
    @(
        'width=3840',
        'height=1920',
        'fps=90',
        'ipd=0.063',
        'fov_tan=1.0',
        'render_scale=1.0',
        'publish_scale=0.5'
    ) | Set-Content -Path $cfg -Encoding ASCII
}

# Build the OpenXR implicit API layer (PC eye & face tracking passthrough for OpenXR apps and VRCFaceTracking).
$openxrInc = Join-Path $repo 'client-android\third_party\openxr\include'
$layerSrc = Join-Path $bridge 'pyrolinkvr_openxr_layer.cpp'
$layerDef = Join-Path $bridge 'pyrolinkvr_openxr_layer.def'
$layerDll = Join-Path $pkg 'pyrolinkvr_openxr_layer.dll'
$layerCmd = "call `"$vcvars`" >nul && cd /d `"$bridge`" && cl /nologo /std:c++17 /O2 /EHsc /W3 /MD /LD /D_CRT_SECURE_NO_WARNINGS " +
            "/I`"$openxrInc`" /I`"$bridge`" /Fo`"$obj\\`" /Fe`"$layerDll`" `"$layerSrc`" " +
            "/link /DEF:`"$layerDef`" kernel32.lib"
& $env:ComSpec /c $layerCmd
if ($LASTEXITCODE -ne 0) { throw "cl.exe (openxr layer) failed with exit code $LASTEXITCODE" }
Copy-Item (Join-Path $bridge 'pyrolinkvr_openxr_layer.json') (Join-Path $pkg 'pyrolinkvr_openxr_layer.json') -Force

Write-Host "Built $dll"
Write-Host ("  size: {0:N0} bytes" -f (Get-Item $dll).Length)
Write-Host "Built $layerDll"
Write-Host ("  size: {0:N0} bytes" -f (Get-Item $layerDll).Length)
Write-Host ''
Write-Host 'Register with SteamVR (SteamVR must be closed):'
Write-Host "  scripts\install-driver.ps1"