# Builds the vendored codec (pyrowave) into codec\build\ with the MSVC toolchain.
#
# Produces codec\build\stage\pyrowave\out-ninja\libpyrowave-shared-0.dll, which is
# the C ABI the streamer's P/Invoke layer loads (see codec\interface-contract.md).
#
# Two constraints make this script longer than it looks like it should be:
#
#  1. Visual Studio 2026's bundled CMake has no VS18 generator (it stops at
#     "Visual Studio 17 2022"), so the build tree is Ninja, not a .sln.
#  2. Granite's submodules are not in the source tarball, and `git clone` fails
#     from this network (port 443), so they are fetched as codeload tarballs at
#     the pinned SHAs below.
#
# Granite is fetched at build time rather than vendored.
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot          # scripts\ -> repo root
$build = Join-Path $repo 'codec\build'
$stage = Join-Path $build 'stage\pyrowave'
$out = Join-Path $stage 'out-ninja'

# Pinned commits for Granite and its two build-time submodules.
$GraniteCommit = '1b2d1801d2910fb09ebcded2f0bb3a3a781103b5'
$Submodules = @(
    @{ Path = 'third_party/volk';                 Repo = 'zeux/volk';                Sha = '47cddf7ed97b94118a08aacb548a411188e016cc' },
    @{ Path = 'third_party/khronos/vulkan-headers'; Repo = 'KhronosGroup/Vulkan-Headers'; Sha = '6802bb4733b63ed5efd3adb308a6c885ef180ea1' }
)

function Get-Tarball {
    param([string]$Repo, [string]$Sha, [string]$Dest)
    $tmp = Join-Path $env:TEMP "pyrolinkvr-fetch-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null
    $tgz = Join-Path $tmp 'src.tgz'
    try {
        Invoke-WebRequest "https://codeload.github.com/$Repo/tar.gz/$Sha" -OutFile $tgz -TimeoutSec 300
        tar -xzf $tgz -C $tmp
        if ($LASTEXITCODE -ne 0) { throw "tar failed extracting $Repo@$Sha" }
        $src = Get-ChildItem $tmp -Directory | Select-Object -First 1
        New-Item -ItemType Directory -Force -Path $Dest | Out-Null
        Copy-Item (Join-Path $src.FullName '*') $Dest -Recurse -Force
    } finally {
        Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Find-VisualStudio {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not (Test-Path $vswhere)) { throw 'vswhere.exe not found; is Visual Studio installed?' }
    $p = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $p) { throw 'No Visual Studio installation with C++ tools found.' }
    return $p
}

$vsPath = Find-VisualStudio
$vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
if (-not (Test-Path $vcvars)) { throw "vcvars64.bat not found at $vcvars" }

# Prefer VS's bundled CMake/Ninja: the standalone CMake on PATH may be older and,
# more importantly, the bundled pair is the one known to work here.
$cmakeRoot = Join-Path $vsPath 'Common7\IDE\CommonExtensions\Microsoft\CMake'
$cmake = Join-Path $cmakeRoot 'CMake\bin\cmake.exe'
$ninja = Join-Path $cmakeRoot 'Ninja\ninja.exe'
if (-not (Test-Path $cmake)) { $cmake = (Get-Command cmake -ErrorAction SilentlyContinue).Source }
if (-not (Test-Path $ninja)) { $ninja = (Get-Command ninja -ErrorAction SilentlyContinue).Source }
if (-not $cmake) { throw 'cmake not found (neither VS-bundled nor on PATH)' }
if (-not $ninja) { throw 'ninja not found (neither VS-bundled nor on PATH)' }

# 1. Granite, at the pin.
$granite = Join-Path $build 'Granite'
if (-not (Test-Path (Join-Path $granite 'CMakeLists.txt'))) {
    Write-Host "Fetching Granite @ $GraniteCommit"
    Get-Tarball -Repo 'Themaister/Granite' -Sha $GraniteCommit -Dest $granite
}

# 2. Granite's submodules. Only these two are required: pyrowave configures Granite
#    with GRANITE_PLATFORM=null and the renderer off, so the other 18 never build.
foreach ($sm in $Submodules) {
    $dest = Join-Path $granite ($sm.Path -replace '/', '\')
    if (Test-Path (Join-Path $dest 'CMakeLists.txt')) { continue }
    Write-Host "Fetching $($sm.Path) @ $($sm.Sha.Substring(0,8))"
    Get-Tarball -Repo $sm.Repo -Sha $sm.Sha -Dest $dest
}

# Apply optional Granite YCoCg scaler matrix patch idempotently.
$granitePatch = Join-Path $repo 'codec\granite-ycocg.patch'
$scalerHdr = Join-Path $granite 'video\scaler.hpp'
if ((Test-Path $granitePatch) -and (Test-Path $scalerHdr) -and -not (Select-String -Path $scalerHdr -SimpleMatch 'set_ycocg' -Quiet)) {
    Write-Host "Applying Granite patch granite-ycocg.patch"
    & git -C $granite init -q
    & git -C $granite apply --unsafe-paths --whitespace=nowarn $granitePatch
    if ($LASTEXITCODE -ne 0) { throw "Failed to apply $granitePatch to $granite" }
}

# 3. Staged build tree: the vendored source is read-only, so build from a copy with
#    Granite placed where CMakeLists.txt expects it (a Git submodule junction
#    directory). Refreshing the copy keeps vendor/ authoritative.
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Copy-Item (Join-Path $repo 'codec\vendor\*') $stage -Recurse -Force
# The tarball's top-level metadata is not part of the vendor copy.
foreach ($f in @('VENDORED.md')) {
    $p = Join-Path $stage $f
    if (Test-Path $p) { Remove-Item $p -Force }
}
cmd /c mklink /J "$stage\Granite" "$granite" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Failed to link Granite into $stage" }

$patchDir = Join-Path $repo 'codec\patches'
if (Test-Path $patchDir) {
    & git -C $stage init -q
    # The patches are LF, but vendor/ is checked out CRLF on a Windows host (core.autocrlf).
    # git apply matches context bytes, so a CRLF copy rejects every hunk. Normalise the
    # staged text files instead of relying on the host's git config, which a fresh
    # `git init` leaves unset. Text is detected by content (no NUL byte) rather than by
    # extension, so shaders and any future file type are covered while assets/ binaries
    # are left byte-exact.
    Get-ChildItem $stage -Recurse -File | ForEach-Object {
        $bytes = [System.IO.File]::ReadAllBytes($_.FullName)
        if ([Array]::IndexOf($bytes, [byte]0) -ge 0) { return }
        $text = [System.Text.Encoding]::UTF8.GetString($bytes)
        if ($text.Contains("`r`n")) {
            [System.IO.File]::WriteAllText($_.FullName, ($text -replace "`r`n", "`n"),
                (New-Object System.Text.UTF8Encoding $false))
        }
    }
    $seriesFile = Join-Path $patchDir 'series'
    if (-not (Test-Path $seriesFile)) {
        throw "Codec patch series manifest not found: $seriesFile"
    }
    $patchEntries = Get-Content $seriesFile |
        ForEach-Object { $_.Trim() } |
        Where-Object { $_ -and -not $_.StartsWith('#') }
    foreach ($rel in $patchEntries) {
        $patchPath = Join-Path $patchDir ($rel -replace '/', '\')
        if (-not (Test-Path $patchPath)) {
            throw "Patch listed in series not found: $rel ($patchPath)"
        }
        Write-Host "Applying patch $rel"
        & git -C $stage apply --unsafe-paths --whitespace=nowarn $patchPath
        if ($LASTEXITCODE -ne 0) { throw "Failed to apply patch $rel" }
    }
}

$overlayDir = Join-Path $repo 'codec\overlay'
if (Test-Path $overlayDir) {
    Write-Host "Applying codec overlay $overlayDir"
    Copy-Item -Path (Join-Path $overlayDir '*') -Destination $stage -Recurse -Force
}

# 4. Configure + build. vcvars and cmake must share one cmd.exe process, otherwise
#    cl.exe is not on PATH and CMake reports the compilers as NOTFOUND.
$cmd = "call `"$vcvars`" >nul && cd /d `"$stage`" && " +
       "`"$cmake`" -S . -B `"$out`" -G Ninja --no-warn-unused-cli -DCMAKE_BUILD_TYPE=Release -DCMAKE_POLICY_VERSION_MINIMUM=3.10 -DCMAKE_MAKE_PROGRAM=`"$ninja`" && " +
       "`"$cmake`" --build `"$out`" --config Release --target pyrowave-shared"
& $env:ComSpec /c $cmd
if ($LASTEXITCODE -ne 0) { throw "Codec build failed with exit code $LASTEXITCODE" }

$dll = Get-ChildItem $out -Recurse -Filter 'libpyrowave-shared-*.dll' | Select-Object -First 1
if (-not $dll) { throw "Build reported success but no libpyrowave-shared DLL was produced in $out" }
Write-Host "Built $($dll.FullName) ($('{0:N0}' -f $dll.Length) bytes)"