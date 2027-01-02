# Builds the on-device probe APK without Gradle.
#
#   scripts\build-apk.ps1
#
# Produces codec\build\android-probe\pyrolinkvr-probe.apk, signed with a locally
# generated debug key, ready for adb install or manual sideload on the headset.
#
# Pipeline: NDK clang++ compiles the JNI probe against the cross-built codec,
# aapt2 packages manifest + resources (+ R.java for javac), d8 dexes the Java,
# the .so/.dex are zipped into the APK, zipalign pages it, apksigner signs it.
#
# Prerequisites: scripts\build-codec-android.ps1 must have run (the arm64 codec
# is linked, not rebuilt, here). Java comes from Android Studio's JBR.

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
if (-not (Test-Path $clang)) { throw "NDK clang++ missing: $clang" }

$java = 'C:\Program Files\Android\Android Studio\jbr'
if (-not (Test-Path (Join-Path $java 'bin\java.exe'))) {
    $java = (Get-Command java -ErrorAction SilentlyContinue).Source | Split-Path -Parent | Split-Path -Parent
}
if (-not (Test-Path (Join-Path $java 'bin\java.exe'))) { throw 'java.exe not found (Android Studio JBR or PATH)' }
$env:JAVA_HOME = $java

$probe = Join-Path $repo 'codec\android-probe'
$codecSo = Join-Path $repo 'codec\build\android-arm64\libpyrowave-shared-0.so'
if (-not (Test-Path $codecSo)) { throw "codec not cross-built yet - run scripts\build-codec-android.ps1 ($codecSo missing)" }

$work = Join-Path $repo 'codec\build\android-probe'
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $work | Out-Null
$staging = Join-Path $work 'staging'
# Android only extracts native libs from lib/<abi>/ entries in the APK. "libs/" is not
# recognised: the installer silently skips it and System.loadLibrary fails with
# "library not found". This was the probe's original startup crash.
New-Item -ItemType Directory -Force -Path "$staging\lib\arm64-v8a" | Out-Null

Write-Host "== 1/6 compile JNI probe (arm64)"
# Include the PATCHED header, not codec\vendor. The CDF 5/3 wavelet API
# (PyrowaveWavelet, pyrowave_decoder_set_wavelet_profile) is added by codec\patches, so the
# vendored header is missing it and the probe would not match the library it links.
# The patched tree is the same one build-codec-android compiles the .so from.
$patchedInclude = Join-Path $repo 'codec\build\stage-android\pyrowave'
if (-not (Test-Path (Join-Path $patchedInclude 'pyrowave.h'))) {
    $patchedInclude = Join-Path $repo 'codec\build\stage\pyrowave'
}
if (-not (Test-Path (Join-Path $patchedInclude 'pyrowave.h'))) {
    $patchedInclude = Join-Path $repo 'codec\vendor'
}
& $clang --target=aarch64-linux-android29 -fPIC -O2 -std=c++17 -fvisibility=hidden `
    -I $patchedInclude `
    -c (Join-Path $probe 'jni\probe.cpp') `
    -o (Join-Path $work 'probe.o')
if ($LASTEXITCODE -ne 0) { throw "probe.cpp compile failed with exit code $LASTEXITCODE" }

# -static-libstdc++ keeps the C++ runtime inside the probe .so: shipping it
# dynamically would add a libc++_shared.so DT_NEEDED entry the APK does not
# bundle, and System.loadLibrary would throw UnsatisfiedLinkError on start.
# -lvulkan is required because the probe calls vk* entry points directly; without
# it dlopen fails with "cannot locate symbol vkGetPhysicalDeviceProperties".
& $clang --target=aarch64-linux-android29 (Join-Path $work 'probe.o') $codecSo `
    -shared -static-libstdc++ -o (Join-Path $staging 'lib\arm64-v8a\libpyrolinkvr-probe.so') `
    -llog -landroid -lvulkan
if ($LASTEXITCODE -ne 0) { throw "probe.cpp link failed with exit code $LASTEXITCODE" }
& $strip --strip-unneeded (Join-Path $staging 'lib\arm64-v8a\libpyrolinkvr-probe.so')
Copy-Item $codecSo (Join-Path $staging 'lib\arm64-v8a\libpyrowave-shared-0.so')
Write-Host "   probe + codec .so staged"

Write-Host "== 2/6 aapt2 compile + link"
New-Item -ItemType Directory -Force -Path (Join-Path $work 'res-flat') | Out-Null
& (Join-Path $buildTools 'aapt2.exe') compile `
    --dir (Join-Path $probe 'app\res') `
    -o (Join-Path $work 'res-flat')
if ($LASTEXITCODE -ne 0) { throw "aapt2 compile failed" }

& (Join-Path $buildTools 'aapt2.exe') link `
    -o (Join-Path $work 'base.apk') `
    -I $platformJar `
    --manifest (Join-Path $probe 'app\AndroidManifest.xml') `
    --java (Join-Path $work 'gen') `
    --auto-add-overlay `
    (Get-ChildItem (Join-Path $work 'res-flat') | ForEach-Object { $_.FullName })
if ($LASTEXITCODE -ne 0) { throw "aapt2 link failed" }
Write-Host "   resources + manifest linked, R.java generated"

Write-Host "== 3/6 javac"
New-Item -ItemType Directory -Force -Path (Join-Path $work 'classes') | Out-Null
$javac = Join-Path $java 'bin\javac.exe'
& $javac --release 17 -encoding UTF-8 `
    -classpath $platformJar `
    -d (Join-Path $work 'classes') `
    (Join-Path $work 'gen\com\pyrolinkvr\probe\R.java') `
    (Get-ChildItem (Join-Path $probe 'app\src') -Recurse -Filter '*.java' | ForEach-Object { $_.FullName })
if ($LASTEXITCODE -ne 0) { throw "javac failed" }

Write-Host "== 4/6 d8"
& (Join-Path $buildTools 'd8.bat') `
    --release `
    --lib $platformJar `
    --min-api 29 `
    --output (Join-Path $work 'classes') `
    (Get-ChildItem (Join-Path $work 'classes') -Recurse -Filter '*.class' | ForEach-Object { $_.FullName })
if ($LASTEXITCODE -ne 0) { throw "d8 failed" }
Move-Item (Join-Path $work 'classes\classes.dex') (Join-Path $staging 'classes.dex') -Force
Write-Host "   dexed"

Write-Host "== 5/6 zip + align"
# Merge the staged dex and libs into the aapt2-produced base.apk rather than rezipping
# everything: base.apk already carries AndroidManifest.xml and resources.arsc in the
# exact layout aapt2 produced (resources.arsc must stay uncompressed), and apksigner
# refuses an APK without the manifest.
$apkPath = Join-Path $work 'unsigned.apk'
Copy-Item (Join-Path $work 'base.apk') $apkPath -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::Open($apkPath, 'Update')
try {
    foreach ($file in @('classes.dex') + (Get-ChildItem "$staging\lib" -Recurse -File | ForEach-Object { $_.FullName.Substring($staging.Length + 1) -replace '\\', '/' })) {
        $entry = $archive.CreateEntry($file, 'Optimal')
        $stream = $entry.Open()
        $bytes = [IO.File]::ReadAllBytes((Join-Path $staging ($file -replace '/', '\')))
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Dispose()
        Write-Host "   + $file ($('{0:N0}' -f $bytes.Length) B)"
    }
} finally { $archive.Dispose() }

& (Join-Path $buildTools 'zipalign.exe') -f -p 4 (Join-Path $work 'unsigned.apk') (Join-Path $work 'aligned.apk')
if ($LASTEXITCODE -ne 0) { throw "zipalign failed" }

Write-Host "== 6/6 sign"
# The keystore lives in the source tree, NOT in $work: $work is wiped at every build, and
# a regenerated key would change the APK signature, so a sideload over the previously
# installed app would fail silently and the old build would keep launching. Committing it
# also keeps the signature stable on any machine that rebuilds.
$keystore = Join-Path $probe 'debug.keystore'
if (-not (Test-Path $keystore)) {
    Write-Host '   generating debug keystore'
    & (Join-Path $java 'bin\keytool.exe') -genkeypair -v `
        -keystore $keystore -alias pyrolinkvr-debug `
        -keyalg RSA -keysize 2048 -validity 10000 `
        -storepass pyrolinkvr -keypass pyrolinkvr `
        -dname 'CN=PyrolinkVR Debug, O=PyrolinkVR, C=SE' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "keytool failed" }
}

$apk = Join-Path $repo 'codec\build\android-probe\pyrolinkvr-probe.apk'
& (Join-Path $buildTools 'apksigner.bat') sign `
    --min-sdk-version 21 `
    --v1-signing-enabled true --v2-signing-enabled true --v3-signing-enabled true `
    --ks $keystore --ks-pass pass:pyrolinkvr `
    --key-pass pass:pyrolinkvr --out $apk `
    (Join-Path $work 'aligned.apk')
if ($LASTEXITCODE -ne 0) { throw "apksigner failed" }

& (Join-Path $buildTools 'apksigner.bat') verify $apk
if ($LASTEXITCODE -ne 0) { throw "signature verification failed" }

$final = Get-Item $apk
Write-Host ("`nAPK ready: {0} ({1:N1} MB)" -f $final.FullName, ($final.Length / 1MB))
