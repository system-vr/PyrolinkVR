# Runs the PC performance & image-quality benchmark suite plus unit tests, and
# optionally runs on-device decode/grey-bar probes if an Android headset is connected via ADB.
param(
    [switch]$SkipAndroid,
    [switch]$FullTests
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

Write-Host "=== 1. PC Codec Performance & Quality Benchmarks ==="
dotnet test "$repo\codec\PyrolinkVR.Codec.Tests" --no-restore --disable-build-servers -m:1 --filter "Category=Benchmark" --logger "console;verbosity=detailed"
if ($LASTEXITCODE -ne 0) { throw "Codec benchmarks failed" }

if ($FullTests) {
    Write-Host "`n=== 2. Full .NET Test Suites ==="
    foreach ($proj in @(
        "$repo\codec\PyrolinkVR.Codec.Tests",
        "$repo\streamer\PyrolinkVR.Encode.Tests",
        "$repo\streamer\PyrolinkVR.Video.Tests",
        "$repo\streamer\PyrolinkVR.Transport.Tests"
    )) {
        dotnet test $proj --no-restore --disable-build-servers -m:1
        if ($LASTEXITCODE -ne 0) { throw "Tests failed in $proj" }
    }
}

if (-not $SkipAndroid) {
    $adb = Get-Command adb -ErrorAction SilentlyContinue
    if ($adb) {
        $devLine = (& adb devices) | Where-Object { $_ -match '\tdevice$' } | Select-Object -First 1
        if ($devLine) {
            Write-Host "`n=== 3. Android Headset Probe ($($devLine.Split("`t")[0])) ==="
            $apk = "$repo\codec\build\android-probe\pyrolinkvr-probe.apk"
            if (Test-Path $apk) { & adb install -r $apk | Out-Null }

            foreach ($run in @(
                @{ Label = 'Band Wavelet profile mode 1 @ 2488x2304 (FP16)'; Marker = 'ADB BAND PROBE DONE'; Extras = @('--ei','band_mode','11','--ei','band_w','2488','--ei','band_h','2304','--ei','band_mbps','600') },
                @{ Label = 'Band Wavelet profile mode 2 @ 2488x2304 (dual RG8 FP16)'; Marker = 'ADB BAND PROBE DONE'; Extras = @('--ei','band_mode','12','--ei','band_w','2488','--ei','band_h','2304','--ei','band_mbps','600') },
                @{ Label = 'Foveated Streaming 4-stream decode (1728x1600+1036x960 @ 750 Mbps FP16)'; Marker = 'ADB QUAD DONE'; Extras = @('--ei','decode_quad','1','--ei','decode_frames','60','--ei','decode_mbps','750','--ei','borrowed','2','--ei','focus_w','1728','--ei','focus_h','1600','--ei','prec','0') },
                @{ Label = 'Decode Wavelet profile mode 1 @ 2488x2304 (63 Mbps)'; Marker = 'ADB DECODE DONE'; Extras = @('--ei','decode_w','2488','--ei','decode_h','2304','--ei','decode_frames','100','--ei','decode_mbps','63','--ei','decode_mode','1') }
            )) {
                & adb shell am force-stop com.pyrolinkvr.probe
                & adb shell "rm -f /sdcard/Android/data/com.pyrolinkvr.probe/files/probe.log"
                & adb @(@('shell','am','start','-n','com.pyrolinkvr.probe/.ProbeActivity') + $run.Extras) | Out-Null
                $deadline = (Get-Date).AddSeconds(45)
                $log = ""
                while ((Get-Date) -lt $deadline) {
                    Start-Sleep -Milliseconds 500
                    $log = & adb shell "cat /sdcard/Android/data/com.pyrolinkvr.probe/files/probe.log 2>/dev/null"
                    if ($log -match [regex]::Escape($run.Marker)) { break }
                }
                Write-Host "-- $($run.Label) --"
                $log -split "`n" | Where-Object { $_ -match 'BAND PROBE|quad |view |codec perf|decode p50|at 90 Hz|VERDICT|RESULT|FAILED' } |
                    Select-Object -Unique | ForEach-Object { Write-Host "  $_" }
            }
            & adb shell am force-stop com.pyrolinkvr.probe
        } else {
            Write-Host "`n(No ADB headset attached; skipping Android probe.)"
        }
    }
}
