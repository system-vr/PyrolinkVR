# Cross-builds the vendored codec for Android arm64, for the on-device decode probe.
#
# The codec's CMakeLists already handles Android (GRANITE_PLATFORM "headless"), so this is
# the Windows build script with a different toolchain, PYROWAVE_DEVEL=OFF (no sandbox
# tools), and PYROWAVE_UTILS=OFF (no evaluator). What it produces is the same C ABI the
# streamer binds on Windows: libpyrowave-shared-0.so.
#
# It stages from codec\build\stage-android\pyrowave — deliberately NOT the Windows
# staging tree (codec\build\stage\pyrowave), which holds out-ninja\libpyrowave-shared-0.dll
# that the C# CodecDevice resolves at runtime. Only codec\build\Granite (the fetched
# upstream source) is shared with the Windows build.
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$build = Join-Path $repo 'codec\build'
$stage = Join-Path $build 'stage-android\pyrowave'
$out = Join-Path $build 'android-arm64'
$granite = Join-Path $build 'Granite'

$GraniteCommit = '1b2d1801d2910fb09ebcded2f0bb3a3a781103b5'
$Submodules = @(
    @{ Path = 'third_party/volk';                   Repo = 'zeux/volk';                  Sha = '47cddf7ed97b94118a08aacb548a411188e016cc' },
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

# --- toolchain ------------------------------------------------------------------------

$ndkRoot = $env:ANDROID_NDK_HOME
if (-not $ndkRoot) {
    $sdk = @(
        (Join-Path $env:LOCALAPPDATA 'Android\Sdk'),
        $env:ANDROID_HOME,
        $env:ANDROID_SDK_ROOT
    ) | Where-Object { $_ -and (Test-Path (Join-Path $_ 'ndk')) } | Select-Object -First 1
    if (-not $sdk) { throw 'Android SDK not found. Set ANDROID_NDK_HOME to the NDK directory.' }
    # Newest installed NDK.
    $ndkRoot = Get-ChildItem (Join-Path $sdk 'ndk') -Directory |
        Sort-Object { [version]($_.Name -replace '[^0-9.]', '') } | Select-Object -Last 1 -ExpandProperty FullName
}
if (-not $ndkRoot -or -not (Test-Path $ndkRoot)) { throw "NDK not found (tried '$ndkRoot')" }
Write-Host "NDK: $ndkRoot"

$toolchain = Join-Path $ndkRoot 'build\cmake\android.toolchain.cmake'
if (-not (Test-Path $toolchain)) { throw "NDK toolchain file missing: $toolchain" }

$vsPath = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" `
    -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
$cmakeRoot = Join-Path $vsPath 'Common7\IDE\CommonExtensions\Microsoft\CMake'
$cmake = Join-Path $cmakeRoot 'CMake\bin\cmake.exe'
$ninja = Join-Path $cmakeRoot 'Ninja\ninja.exe'
if (-not (Test-Path $cmake)) { $cmake = (Get-Command cmake -ErrorAction SilentlyContinue).Source }
if (-not (Test-Path $ninja)) { $ninja = (Get-Command ninja -ErrorAction SilentlyContinue).Source }
if (-not $cmake) { throw 'cmake not found' }
if (-not $ninja) { throw 'ninja not found' }

# --- sources ---------------------------------------------------------------------------

# Granite must be present before staging links it in. Reuse whatever codec\build-codec.ps1
# already fetched, and fetch it here if it is missing.
if (-not (Test-Path (Join-Path $granite 'CMakeLists.txt'))) {
    Write-Host "Fetching Granite @ $GraniteCommit"
    Get-Tarball -Repo 'Themaister/Granite' -Sha $GraniteCommit -Dest $granite
}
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

# Stage a fresh copy so the Android build cannot pick up MSVC artefacts from the Windows
# build tree, and so vendor\ stays authoritative. This is a separate staging tree from
# the Windows build's; re-running this script must never touch codec\build\stage.
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Copy-Item (Join-Path $repo 'codec\vendor\*') $stage -Recurse -Force
$vendored = Join-Path $stage 'VENDORED.md'
if (Test-Path $vendored) { Remove-Item $vendored -Force }
cmd /c mklink /J "$stage\Granite" "$granite" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Failed to link Granite into $stage" }

$patchDir = Join-Path $repo 'codec\patches'
if (Test-Path $patchDir) {
    & git -C $stage init -q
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

# --- configure + build ----------------------------------------------------------------

Write-Host "Configuring for android-arm64 (API 29)..."
& $cmake -S $stage -B $out -G Ninja --no-warn-unused-cli `
    "-DCMAKE_TOOLCHAIN_FILE=$toolchain" `
    "-DANDROID_ABI=arm64-v8a" `
    "-DANDROID_PLATFORM=android-29" `
    "-DCMAKE_BUILD_TYPE=Release" `
    "-DCMAKE_POLICY_VERSION_MINIMUM=3.10" `
    "-DCMAKE_MAKE_PROGRAM=$ninja" `
    "-DPYROWAVE_DEVEL=OFF" `
    "-DPYROWAVE_UTILS=OFF"
if ($LASTEXITCODE -ne 0) { throw "CMake configure failed with exit code $LASTEXITCODE" }

Write-Host "Building pyrowave-shared..."
& $cmake --build $out --config Release --target pyrowave-shared
if ($LASTEXITCODE -ne 0) { throw "Codec build failed with exit code $LASTEXITCODE" }

$so = Join-Path $out 'libpyrowave-shared-0.so'
if (-not (Test-Path $so)) {
    # Check by name rather than globbing: a glob would happily match a differently-named
    # artifact and hide a patch that failed to apply.
    throw "Build reported success but $so is missing (codec/patches/build/linux-soname.patch may not have applied)"
}
Write-Host "Built $so ($('{0:N0}' -f (Get-Item $so).Length) bytes)"

# Emit the arch so the packaging step can refuse to ship the wrong ABI.
& (Join-Path $ndkRoot 'toolchains\llvm\prebuilt\windows-x86_64\bin\llvm-readelf.exe') -h $so |
    Select-String 'Machine|Class' | ForEach-Object { Write-Host $_.Line.Trim() }