# Builds the PyrolinkVR client APK without Gradle.
#
#   scripts\build-client.ps1
#
# Produces client-android\build\pyrolinkvr-client.apk, signed with the shared debug key,
# ready to sideload. The native engine (transport + codec decode + OpenXR present) is
# compiled with the NDK; the Kotlin shell with Android Studio's bundled kotlinc.
#
# Prerequisites:
#   - scripts\build-codec-android.ps1 has run (codec\build\android-arm64\libpyrowave-shared-0.so)
#   - client-android\third_party\sodium-arm64\lib\libsodium.a (build-sodium-direct.sh)
#   - client-android\third_party\openxr\lib\arm64-v8a\libopenxr_loader.so
#     IMPORTANT: this must be the YVR-specific loader (from the YVR OpenXR mobile SDK,
#     developer.yvrdream.com), NOT the generic Khronos loader. The PFD MR runtime is only
#     discoverable through the YVR loader; the generic one fails xrCreateInstance with
#     XR_ERROR_INITIALIZATION_FAILED. Same SONAME, drop-in replacement.

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$sdk = $env:ANDROID_HOME
if (-not $sdk -or -not (Test-Path $sdk)) { $sdk = Join-Path $env:LOCALAPPDATA 'Android\Sdk' }
if (-not (Test-Path $sdk)) { throw "Android SDK not found at '$sdk'" }

$buildToolsDir = Get-ChildItem (Join-Path $sdk 'build-tools') -Directory |
    Sort-Object {
        $base = ($_.Name -split '-', 2)[0]
        $isPre = if ($_.Name -match '-') { 0 } else { 1 }
        [version]$base, $isPre, $_.Name
    } | Select-Object -Last 1
if (-not $buildToolsDir) { throw "no Android build-tools installed under '$sdk\build-tools'" }
$buildTools = $buildToolsDir.FullName
$platformJar = Get-ChildItem (Join-Path $sdk 'platforms') -Filter 'android.jar' -Recurse |
    Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
if (-not $platformJar) { throw 'no android.jar platform installed' }

$ndk = Get-ChildItem (Join-Path $sdk 'ndk') -Directory |
    Sort-Object { [version]($_.Name -replace '[^0-9.]', '') } | Select-Object -Last 1
$clang = Join-Path $ndk.FullName 'toolchains\llvm\prebuilt\windows-x86_64\bin\clang++.exe'
$strip = Join-Path $ndk.FullName 'toolchains\llvm\prebuilt\windows-x86_64\bin\llvm-strip.exe'
$glslc = Join-Path $ndk.FullName 'shader-tools\windows-x86_64\glslc.exe'
if (-not (Test-Path $glslc)) { throw "glslc not found at $glslc" }

$java = 'C:\Program Files\Android\Android Studio\jbr'
if (-not (Test-Path (Join-Path $java 'bin\java.exe'))) { throw 'Android Studio JBR not found' }
$env:JAVA_HOME = $java
$kotlincLib = 'C:\Program Files\Android\Android Studio\plugins\Kotlin\kotlinc\lib'
$kotlinCompiler = Join-Path $kotlincLib 'kotlin-compiler.jar'
$kotlinStdlib = Join-Path $kotlincLib 'kotlin-stdlib.jar'
if (-not (Test-Path $kotlinCompiler)) { throw "kotlinc not found at $kotlinCompiler" }

$client = Join-Path $repo 'client-android'
$native = Join-Path $client 'native'
$codecSo = Join-Path $repo 'codec\build\android-arm64\libpyrowave-shared-0.so'
$sodiumLib = Join-Path $client 'third_party\sodium-arm64\lib\libsodium.a'
$sodiumInc = Join-Path $client 'third_party\sodium-arm64\include'
$xrInc = Join-Path $client 'third_party\openxr\include'
$xrLoader = Join-Path $client 'third_party\openxr\lib\arm64-v8a\libopenxr_loader.so'
foreach ($p in @($codecSo, $sodiumLib, $xrLoader)) {
    if (-not (Test-Path $p)) { throw "missing prerequisite: $p" }
}

$work = Join-Path $client 'build'
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $work | Out-Null
$staging = Join-Path $work 'staging'
New-Item -ItemType Directory -Force -Path "$staging\lib\arm64-v8a" | Out-Null
$obj = Join-Path $work 'obj'
New-Item -ItemType Directory -Force -Path $obj | Out-Null

$includes = @(
    "-I$native",
    "-I$native\transport",
    "-I$native\audio",
    "-I$native\openxr",
    "-I$native\tracking",
    "-I$native\speedtest",
    "-I$native\hud",
    "-I$native\lobby",
    "-I$native\net",
    "-I$($repo)\protocol\cpp\conformance\generated",
    "-I$($repo)\protocol\cpp\thirdparty\flatbuffers\include",
    "-I$($repo)\codec\build\stage-android\pyrowave",
    # pyrowave.h declares VkQueueGlobalPriority, which the NDK's bundled Vulkan headers
    # predate. Point at the same Khronos headers the codec compiles against so the two
    # sides cannot skew on types, struct layouts, or extension defines.
    "-I$($repo)\codec\build\Granite\third_party\khronos\vulkan-headers\include",
    "-I$($repo)\streamer\vrbridge",
    "-I$sodiumInc",
    "-I$sodiumInc\sodium",
    "-I$xrInc"
)
$defines = @('-DXR_USE_GRAPHICS_API_VULKAN', '-DXR_USE_PLATFORM_ANDROID', '-DVK_USE_PLATFORM_ANDROID_KHR')
$aaptVerArgs = @()
$versionFile = Join-Path $repo 'VERSION'
if (Test-Path $versionFile) {
    $appVersion = (Get-Content $versionFile -Raw).Trim()
    $defines += "-DPYROLINKVR_VERSION=\`"$appVersion\`""
    if ($appVersion -match '^(\d+)\.(\d+)$') {
        $verMajor = [int]$Matches[1]
        $verMinor = [int]$Matches[2]
        $verCode = $verMajor * 1000 + $verMinor
        $defines += "-DPYROLINKVR_VER_MAJOR=$verMajor"
        $defines += "-DPYROLINKVR_VER_MINOR=$verMinor"
        $aaptVerArgs = @('--version-name', $appVersion, '--version-code', "$verCode")
    }
}
$cflags = @('--target=aarch64-linux-android29', '-fPIC', '-O3', '-std=c++17', '-fvisibility=hidden', '-Wno-deprecated-declarations')

Write-Host "== 1/8 compile shaders to SPIR-V"
# The shaders are embedded as byte arrays (shaders\spv_data.inc) so there is no asset to
# load at runtime and no way for the built APK to carry a stale shader. Always regenerated.
$shaderSrc = Join-Path $native 'shaders'
foreach ($shader in @(@('quad.vert', 'vertex', 'kQuadVertSpv'), @('yuv2rgb.frag', 'fragment', 'kYuv2RgbFragSpv'), @('hud.vert', 'vertex', 'kHudVertSpv'), @('hud.frag', 'fragment', 'kHudFragSpv'), @('vortex.vert', 'vertex', 'kVortexVertSpv'), @('vortex.frag', 'fragment', 'kVortexFragSpv'), @('vortex_copy.vert', 'vertex', 'kVortexCopyVertSpv'), @('vortex_copy.frag', 'fragment', 'kVortexCopyFragSpv'), @('lobby_quad.vert', 'vertex', 'kLobbyQuadVertSpv'), @('lobby_quad.frag', 'fragment', 'kLobbyQuadFragSpv'), @('optical_flow.comp', 'compute', 'kOpticalFlowCompSpv'), @('ahb_to_yuv.comp', 'compute', 'kAhbToYuvCompSpv'), @('ahb_direct.frag', 'fragment', 'kAhbDirectFragSpv'))) {
    & $glslc -O "-fshader-stage=$($shader[1])" (Join-Path $shaderSrc $shader[0]) `
        -o (Join-Path $shaderSrc ($shader[0] + '.spv'))
    if ($LASTEXITCODE -ne 0) { throw "glslc failed: $($shader[0])" }
}
$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('// Generated from shaders\*.vert, *.frag by glslc. Do not edit.')
[void]$sb.AppendLine('// Regenerated by scripts\build-client.ps1, which invokes glslc from the NDK.')
[void]$sb.AppendLine('#pragma once')
[void]$sb.AppendLine('#include <cstdint>')
[void]$sb.AppendLine('#include <cstddef>')
foreach ($shader in @(@('quad.vert', 'kQuadVertSpv'), @('yuv2rgb.frag', 'kYuv2RgbFragSpv'), @('hud.vert', 'kHudVertSpv'), @('hud.frag', 'kHudFragSpv'), @('vortex.vert', 'kVortexVertSpv'), @('vortex.frag', 'kVortexFragSpv'), @('vortex_copy.vert', 'kVortexCopyVertSpv'), @('vortex_copy.frag', 'kVortexCopyFragSpv'), @('lobby_quad.vert', 'kLobbyQuadVertSpv'), @('lobby_quad.frag', 'kLobbyQuadFragSpv'), @('optical_flow.comp', 'kOpticalFlowCompSpv'), @('ahb_to_yuv.comp', 'kAhbToYuvCompSpv'), @('ahb_direct.frag', 'kAhbDirectFragSpv'))) {
    $bytes = [IO.File]::ReadAllBytes((Join-Path $shaderSrc ($shader[0] + '.spv')))
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine("const uint32_t $($shader[1])[] = {")
    $line = '    '
    for ($i = 0; $i -lt $bytes.Length; $i += 4) {
        $line += ('0x{0:x8}, ' -f [BitConverter]::ToUInt32($bytes, $i))
        if ((($i / 4) % 6) -eq 5) { [void]$sb.AppendLine($line.TrimEnd()); $line = '    ' }
    }
    if ($line.Trim().Length -gt 0) { [void]$sb.AppendLine($line.TrimEnd()) }
    [void]$sb.AppendLine('};')
    [void]$sb.AppendLine("const size_t $($shader[1])Size = sizeof($($shader[1]));")
}
[IO.File]::WriteAllText((Join-Path $shaderSrc 'spv_data.inc'), $sb.ToString(),
    (New-Object System.Text.UTF8Encoding($false)))
Write-Host "   shaders embedded"

Write-Host "== 2/8 compile native engine (arm64)"
$sources = @(
    (Join-Path $native 'log.cpp'),
    (Join-Path $native 'transport\transport.cpp'),
    (Join-Path $native 'audio\audio_player.cpp'),
    (Join-Path $native 'audio\vortex_audio.cpp'),
    (Join-Path $native 'audio\audio_capturer.cpp'),
    (Join-Path $native 'tracking\tracking_uplink.cpp'),
    (Join-Path $native 'openxr\device_traits.cpp'),
    (Join-Path $native 'openxr\xr_input.cpp'),
    (Join-Path $native 'openxr\xr_trackers.cpp'),
    (Join-Path $native 'openxr\xr_session.cpp'),
    (Join-Path $native 'presenter.cpp'),
    (Join-Path $native 'vortex_renderer.cpp'),
    (Join-Path $native 'speedtest\speed_test_worker.cpp'),
    (Join-Path $native 'hud\hud_controller.cpp'),
    (Join-Path $native 'lobby\lobby_presenter.cpp'),
    (Join-Path $native 'net\feedback_sender.cpp'),
    (Join-Path $native 'net\log_uploader.cpp'),
    (Join-Path $native 'decode\decode_worker.cpp'),
    (Join-Path $native 'decode\pyrowave_video_decoder.cpp'),
    (Join-Path $native 'decode\mediacodec_video_decoder.cpp'),
    (Join-Path $native 'decode\hybrid_video_decoder.cpp'),
    (Join-Path $native 'client_engine.cpp'),
    (Join-Path $native 'jni\client_jni.cpp')
)
$objects = @()
foreach ($src in $sources) {
    $name = [IO.Path]::GetFileNameWithoutExtension($src)
    $o = Join-Path $obj "$name.o"
    & $clang @cflags @defines @includes -c $src -o $o
    if ($LASTEXITCODE -ne 0) { throw "compile failed: $src" }
    $objects += $o
}
Write-Host "   compiled $($objects.Count) native sources"

Write-Host "== 3/8 link libpyrolinkvr-client.so"
$clientSo = Join-Path $staging 'lib\arm64-v8a\libpyrolinkvr-client.so'
& $clang --target=aarch64-linux-android29 -shared -static-libstdc++ `
    '-Wl,-z,max-page-size=16384' '-Wl,--no-undefined' `
    @objects $codecSo $sodiumLib $xrLoader `
    -o $clientSo -llog -landroid -lvulkan -laaudio -ljnigraphics -lmediandk
if ($LASTEXITCODE -ne 0) { throw "link failed" }
& $strip --strip-unneeded $clientSo
Copy-Item $codecSo (Join-Path $staging 'lib\arm64-v8a\libpyrowave-shared-0.so')
Copy-Item $xrLoader (Join-Path $staging 'lib\arm64-v8a\libopenxr_loader.so')
Write-Host "   client + codec + openxr loader staged"

Write-Host "== 4/8 aapt2 compile + link"
New-Item -ItemType Directory -Force -Path (Join-Path $work 'res-flat') | Out-Null
& (Join-Path $buildTools 'aapt2.exe') compile --dir (Join-Path $client 'app\res') -o (Join-Path $work 'res-flat')
if ($LASTEXITCODE -ne 0) { throw 'aapt2 compile failed' }
& (Join-Path $buildTools 'aapt2.exe') link `
    -o (Join-Path $work 'base.apk') `
    -I $platformJar `
    --manifest (Join-Path $client 'app\AndroidManifest.xml') `
    @aaptVerArgs `
    --java (Join-Path $work 'gen') `
    --auto-add-overlay `
    (Get-ChildItem (Join-Path $work 'res-flat') | ForEach-Object { $_.FullName })
if ($LASTEXITCODE -ne 0) { throw 'aapt2 link failed' }

Write-Host "== 5/8 kotlinc"
$classes = Join-Path $work 'classes'
New-Item -ItemType Directory -Force -Path $classes | Out-Null
# kotlinc compiles Kotlin; R.java is Java, so compile it with javac first into classes.
$srcDir = Join-Path $client 'app\src\com\pyrolinkvr\client'
$kotlinSources = @(Get-ChildItem $srcDir -Filter '*.kt' | ForEach-Object { $_.FullName })
$javac = Join-Path $java 'bin\javac.exe'
& $javac --release 17 -encoding UTF-8 -classpath $platformJar -d $classes `
    (Join-Path $work 'gen\com\pyrolinkvr\client\R.java')
if ($LASTEXITCODE -ne 0) { throw 'javac R.java failed' }
& (Join-Path $java 'bin\java.exe') -cp $kotlinCompiler org.jetbrains.kotlin.cli.jvm.K2JVMCompiler `
    -cp "$platformJar;$classes;$kotlinStdlib" -d $classes -jvm-target 17 -no-stdlib `
    @kotlinSources
if ($LASTEXITCODE -ne 0) { throw 'kotlinc failed' }
Write-Host "   kotlin compiled"

Write-Host "== 6/8 d8 (classes + kotlin stdlib)"
New-Item -ItemType Directory -Force -Path (Join-Path $work 'dex') | Out-Null
$d8Inputs = (Get-ChildItem $classes -Recurse -Filter '*.class' | ForEach-Object { $_.FullName })
& (Join-Path $buildTools 'd8.bat') --release --lib $platformJar --min-api 29 `
    --output (Join-Path $work 'dex') @d8Inputs $kotlinStdlib
if ($LASTEXITCODE -ne 0) { throw 'd8 failed' }
Move-Item (Join-Path $work 'dex\classes.dex') (Join-Path $staging 'classes.dex') -Force

# Licence files travel inside the APK so a sideloaded build is self-documenting.
$assets = Join-Path $staging 'assets'
New-Item -ItemType Directory -Force -Path $assets | Out-Null
foreach ($doc in @('LICENSE', 'THIRD-PARTY-NOTICES.md')) {
    Copy-Item (Join-Path $repo $doc) (Join-Path $assets $doc) -Force
}

Write-Host "== 7/8 zip + align"
$apkPath = Join-Path $work 'unsigned.apk'
Copy-Item (Join-Path $work 'base.apk') $apkPath -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::Open($apkPath, 'Update')
try {
    $files = @('classes.dex', 'assets/LICENSE', 'assets/THIRD-PARTY-NOTICES.md') + (Get-ChildItem "$staging\lib" -Recurse -File | ForEach-Object { $_.FullName.Substring($staging.Length + 1) -replace '\\', '/' })
    foreach ($file in $files) {
        $entry = $archive.CreateEntry($file, 'Optimal')
        $stream = $entry.Open()
        $bytes = [IO.File]::ReadAllBytes((Join-Path $staging ($file -replace '/', '\')))
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Dispose()
        Write-Host "   + $file ($('{0:N0}' -f $bytes.Length) B)"
    }
} finally { $archive.Dispose() }
& (Join-Path $buildTools 'zipalign.exe') -f -p 4 (Join-Path $work 'unsigned.apk') (Join-Path $work 'aligned.apk')
if ($LASTEXITCODE -ne 0) { throw 'zipalign failed' }

Write-Host "== 8/8 sign"
$keystore = Join-Path $repo 'codec\android-probe\debug.keystore'
if (-not (Test-Path $keystore)) { throw "debug keystore missing: $keystore (run build-apk.ps1 once)" }
$apk = Join-Path $work 'pyrolinkvr-client.apk'
& (Join-Path $buildTools 'apksigner.bat') sign --min-sdk-version 21 `
    --v1-signing-enabled true --v2-signing-enabled true --v3-signing-enabled true `
    --ks $keystore --ks-pass pass:pyrolinkvr --key-pass pass:pyrolinkvr `
    --out $apk (Join-Path $work 'aligned.apk')
if ($LASTEXITCODE -ne 0) { throw 'apksigner failed' }
& (Join-Path $buildTools 'apksigner.bat') verify $apk
if ($LASTEXITCODE -ne 0) { throw 'signature verification failed' }

$final = Get-Item $apk
$distDir = Join-Path $repo 'dist'
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
$distName = if ($appVersion) { "pyrolinkvr-$appVersion-android.apk" } else { 'pyrolinkvr-client.apk' }
$distApk = Join-Path $distDir $distName
Copy-Item $apk $distApk -Force
Write-Host ("`nAPK ready: {0} ({1:N1} MB)" -f $final.FullName, ($final.Length / 1MB))
Write-Host ("Release APK ready: {0} ({1:N1} MB)" -f $distApk, ($final.Length / 1MB))