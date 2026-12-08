# Builds the PyrolinkVR SteamVR dashboard overlay bridge (pyrolinkvr_overlay.dll) with MSVC.
$ErrorActionPreference = 'Stop'

$repo = (Resolve-Path "$PSScriptRoot\..").Path
$overlay = Join-Path $repo 'overlay'
$inc = Join-Path $overlay 'thirdparty\openvr'
$outDir = Join-Path $overlay 'build\win64'
$objDir = Join-Path $outDir 'obj'

if (-not (Test-Path (Join-Path $inc 'openvr.h'))) {
    throw "openvr.h not found at $inc"
}

New-Item -ItemType Directory -Force -Path $objDir | Out-Null

$vcvars = @(
    'C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat',
    'C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat',
    'C:\Program Files\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat',
    'C:\Program Files\Microsoft Visual Studio\2022\Enterprise\VC\Auxiliary\Build\vcvars64.bat'
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $vcvars) {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($vsPath) {
            $cand = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
            if (Test-Path $cand) { $vcvars = $cand }
        }
    }
}
if (-not $vcvars) { throw 'vcvars64.bat not found' }

$src = Join-Path $overlay 'pyrolinkvr_overlay.cpp'
$dll = Join-Path $outDir 'pyrolinkvr_overlay.dll'

$cmd = "`"$vcvars`" && cl /nologo /O2 /MD /EHsc /std:c++17 /LD /I`"$inc`" /Fo`"$objDir\\`" /Fe`"$dll`" `"$src`" /link d3d11.lib"
cmd /c $cmd
if ($LASTEXITCODE -ne 0) { throw "pyrolinkvr_overlay build failed ($LASTEXITCODE)" }

Write-Host "Built $dll" -ForegroundColor Green
