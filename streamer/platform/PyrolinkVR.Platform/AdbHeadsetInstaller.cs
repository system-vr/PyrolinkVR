using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PyrolinkVR.Platform;

public enum UsbDeviceAuthState
{
    Unknown = 0,
    Ready = 1,
    Unauthorized = 2,
    Offline = 3,
}

public enum UsbDevicePlatform
{
    Unknown = 0,
    Android = 1,
    SteamFrameLinux = 2,
    NonAndroidLinux = 3,
}

public sealed record UsbHeadsetDevice(
    string Serial,
    string Model,
    UsbDeviceAuthState AuthState,
    bool IsClientInstalled,
    string? InstalledVersionName,
    int InstalledVersionCode,
    UsbDevicePlatform Platform = UsbDevicePlatform.Android)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Model) ? Serial : Model.Replace('_', ' ');
    public bool IsAndroid => Platform == UsbDevicePlatform.Android;
    public bool IsSteamFrameLinux => Platform == UsbDevicePlatform.SteamFrameLinux;
}

public sealed record ApkInstallResult(
    bool Success,
    string Message,
    bool Launched = false);

/// <summary>
/// Discovers USB-connected Android VR headsets via ADB, inspects the installed PyrolinkVR
/// client package version, and sideloads/launches the matching APK.
/// </summary>
public static partial class AdbHeadsetInstaller
{
    public const string ClientPackageName = "com.pyrolinkvr.client";
    public const string ClientMainActivity = "com.pyrolinkvr.client/.VrActivity";
    private const string PlatformProbeMarker = "---PYROLINK-OS---";
    private const string PlatformProbeCommand = "getprop ro.build.version.sdk 2>/dev/null; echo ---PYROLINK-OS---; cat /etc/os-release 2>/dev/null";

    [GeneratedRegex(@"versionCode=(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionCodeRegex();

    [GeneratedRegex(@"versionName=([^\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionNameRegex();

    [GeneratedRegex(@"^pyrolinkvr-v?(\d+\.\d+(?:\.\d+)*)-android\.apk$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ApkFilenameVersionRegex();

    public static bool IsAdbAvailable => AdbReverseManager.FindAdbPath() is not null;

    /// <summary>
    /// Parses the output of <c>adb devices -l</c> into raw USB headset entries (before package inspection).
    /// </summary>
    public static IReadOnlyList<UsbHeadsetDevice> ParseAdbDevicesLongOutput(string? stdout)
    {
        var devices = new List<UsbHeadsetDevice>();
        if (string.IsNullOrWhiteSpace(stdout))
            return devices;

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 ||
                line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith('*'))
            {
                continue;
            }

            var parts = line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;

            var serial = parts[0];
            if (!AdbReverseManager.IsUsbTransportSerial(serial))
                continue;
            var state = parts[1].ToLowerInvariant() switch
            {
                "device" => UsbDeviceAuthState.Ready,
                "unauthorized" => UsbDeviceAuthState.Unauthorized,
                "offline" => UsbDeviceAuthState.Offline,
                _ => UsbDeviceAuthState.Unknown,
            };

            string model = string.Empty;
            for (var i = 2; i < parts.Length; i++)
            {
                if (parts[i].StartsWith("model:", StringComparison.OrdinalIgnoreCase))
                {
                    model = parts[i]["model:".Length..];
                    break;
                }
            }

            devices.Add(new UsbHeadsetDevice(serial, model, state, false, null, 0));
        }
        return devices;
    }

    /// <summary>
    /// Parses <c>adb shell dumpsys package com.pyrolinkvr.client</c> to determine whether the
    /// client app is installed and which version it reports.
    /// </summary>
    public static (bool Installed, string? VersionName, int VersionCode) ParseDumpsysPackageVersion(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return (false, null, 0);

        if (stdout.Contains("Unable to find package", StringComparison.OrdinalIgnoreCase))
            return (false, null, 0);

        var codeMatch = VersionCodeRegex().Match(stdout);
        var nameMatch = VersionNameRegex().Match(stdout);
        if (!codeMatch.Success && !nameMatch.Success)
            return (false, null, 0);

        int code = codeMatch.Success && int.TryParse(codeMatch.Groups[1].Value, out var parsedCode)
            ? parsedCode
            : 0;
        string? name = nameMatch.Success ? nameMatch.Groups[1].Value.Trim() : null;
        return (true, name, code);
    }

    /// <summary>
    /// Classifies an ADB-connected device as Android, Steam Frame (SteamOS Linux), or generic
    /// non-Android Linux from the combined output of <c>getprop ro.build.version.sdk</c> and
    /// <c>/etc/os-release</c>.
    /// </summary>
    public static UsbDevicePlatform ClassifyDevicePlatform(string? probeOutput, string? modelHint = null)
    {
        if (string.IsNullOrWhiteSpace(probeOutput))
            return UsbDevicePlatform.Unknown;

        var markerIdx = probeOutput.IndexOf(PlatformProbeMarker, StringComparison.Ordinal);
        var sdkPart = markerIdx >= 0 ? probeOutput[..markerIdx] : probeOutput;
        var osPart = markerIdx >= 0 ? probeOutput[(markerIdx + PlatformProbeMarker.Length)..] : string.Empty;

        foreach (var rawLine in sdkPart.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (int.TryParse(trimmed, out var sdkInt) && sdkInt >= 1)
                return UsbDevicePlatform.Android;
        }

        if (osPart.Contains("steamos", StringComparison.OrdinalIgnoreCase) ||
            osPart.Contains("steam frame", StringComparison.OrdinalIgnoreCase) ||
            osPart.Contains("valve", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(modelHint) &&
             (modelHint.Contains("steam", StringComparison.OrdinalIgnoreCase) ||
              modelHint.Contains("frame", StringComparison.OrdinalIgnoreCase) ||
              modelHint.Contains("deckard", StringComparison.OrdinalIgnoreCase))))
        {
            return UsbDevicePlatform.SteamFrameLinux;
        }

        if (osPart.Contains("ID=", StringComparison.OrdinalIgnoreCase) ||
            osPart.Contains("PRETTY_NAME=", StringComparison.OrdinalIgnoreCase))
        {
            return UsbDevicePlatform.NonAndroidLinux;
        }

        return UsbDevicePlatform.Unknown;
    }

    /// <summary>
    /// Returns true when the headset client is missing or older than <paramref name="targetVersion"/>.
    /// Always returns false for non-Android devices (such as Steam Frame native SteamOS Linux).
    /// </summary>
    public static bool NeedsInstallOrUpdate(UsbHeadsetDevice device, Version targetVersion)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(targetVersion);
        if (device.AuthState != UsbDeviceAuthState.Ready || !device.IsAndroid)
            return false;
        if (!device.IsClientInstalled)
            return true;

        var normTarget = new Version(
            Math.Max(0, targetVersion.Major),
            Math.Max(0, targetVersion.Minor),
            Math.Max(0, targetVersion.Build),
            Math.Max(0, targetVersion.Revision));

        if (!string.IsNullOrWhiteSpace(device.InstalledVersionName))
        {
            var trimmed = device.InstalledVersionName.Trim().TrimStart('v', 'V');
            var dashIdx = trimmed.IndexOfAny(['-', '+']);
            if (dashIdx > 0) trimmed = trimmed[..dashIdx];
            if (Version.TryParse(trimmed, out var installedVer))
            {
                var normInstalled = new Version(
                    Math.Max(0, installedVer.Major),
                    Math.Max(0, installedVer.Minor),
                    Math.Max(0, installedVer.Build),
                    Math.Max(0, installedVer.Revision));
                return normInstalled < normTarget;
            }
        }

        int expectedCode = targetVersion.Major * 1000 + Math.Max(0, targetVersion.Minor);
        return expectedCode > 0 && device.InstalledVersionCode > 0 && device.InstalledVersionCode < expectedCode;
    }

    private static Version NormalizeVersion(Version v) => new(
        Math.Max(0, v.Major),
        Math.Max(0, v.Minor),
        Math.Max(0, v.Build),
        Math.Max(0, v.Revision));

    /// <summary>
    /// Extracts the normalized version from a versioned release APK filename
    /// (e.g. <c>pyrolinkvr-0.122-android.apk</c>).
    /// </summary>
    public static bool TryParseApkFilenameVersion(string? fileNameOrPath, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
            return false;
        var fileName = Path.GetFileName(fileNameOrPath.Trim());
        var m = ApkFilenameVersionRegex().Match(fileName);
        if (!m.Success || !Version.TryParse(m.Groups[1].Value, out var parsed))
            return false;
        version = NormalizeVersion(parsed);
        return true;
    }

    /// <summary>
    /// Searches standard local staging and cache locations for a ready-to-sideload client APK,
    /// preferring an exact match for <paramref name="preferredVersion"/> (e.g. <c>0.122</c>).
    /// When <paramref name="preferredVersion"/> is specified, older versioned APKs and unversioned
    /// fallback APKs are rejected so upgrades always download the matching release APK.
    /// </summary>
    public static string? TryFindLocalApk(
        string? appBaseDirectory = null,
        string? updatesDirectory = null,
        string? preferredVersion = null)
    {
        var baseDir = appBaseDirectory ?? AppContext.BaseDirectory;
        var updatesDir = updatesDirectory ?? AppPaths.UpdatesDirectory;
        var cleanVer = preferredVersion?.Trim().TrimStart('v', 'V');
        Version? minPreferredVer = null;
        if (!string.IsNullOrEmpty(cleanVer))
        {
            var verCore = cleanVer;
            var dashIdx = verCore.IndexOfAny(['-', '+']);
            if (dashIdx > 0) verCore = verCore[..dashIdx];
            if (Version.TryParse(verCore, out var parsedPref))
                minPreferredVer = NormalizeVersion(parsedPref);
        }

        var searchDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(baseDir))
            searchDirs.Add(Path.Combine(baseDir, "client"));
        if (!string.IsNullOrWhiteSpace(updatesDir))
            searchDirs.Add(updatesDir);

        // Developer checkout fallback: walk up looking for dist/ or client-android/build/.
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            var dir = new DirectoryInfo(baseDir);
            for (var depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
            {
                var distDir = Path.Combine(dir.FullName, "dist");
                if (Directory.Exists(distDir))
                    searchDirs.Add(distDir);
                var buildDir = Path.Combine(dir.FullName, "client-android", "build");
                if (Directory.Exists(buildDir))
                    searchDirs.Add(buildDir);
                if (File.Exists(Path.Combine(dir.FullName, "PyrolinkVR.sln")))
                    break;
            }
        }

        // First pass: exact version match (pyrolinkvr-<version>-android.apk).
        if (!string.IsNullOrEmpty(cleanVer))
        {
            var exactName = $"pyrolinkvr-{cleanVer}-android.apk";
            foreach (var dir in searchDirs)
            {
                if (!Directory.Exists(dir)) continue;
                var exactPath = Path.Combine(dir, exactName);
                if (File.Exists(exactPath) && new FileInfo(exactPath).Length > 0)
                    return exactPath;
            }
        }

        // Second pass:
        // - When preferredVersion is set, only accept versioned APKs >= preferredVersion (never stale
        //   older APKs left behind in {app}\client\ or dist\, and never unversioned pyrolinkvr-client.apk).
        // - When preferredVersion is unset, accept the newest versioned or dev APK.
        foreach (var dir in searchDirs)
        {
            if (!Directory.Exists(dir)) continue;
            if (string.Equals(dir, updatesDir, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(cleanVer))
                continue;

            try
            {
                if (minPreferredVer is not null)
                {
                    var versionedMatch = Directory.EnumerateFiles(dir, "pyrolinkvr*-android.apk")
                        .Select(p => (Info: new FileInfo(p), HasVer: TryParseApkFilenameVersion(p, out var v), Ver: v))
                        .Where(x => x.Info.Length > 0 && x.HasVer && x.Ver >= minPreferredVer)
                        .OrderByDescending(x => x.Ver)
                        .ThenByDescending(x => x.Info.LastWriteTimeUtc)
                        .FirstOrDefault();
                    if (versionedMatch.Info is not null)
                        return versionedMatch.Info.FullName;
                }
                else if (string.IsNullOrEmpty(cleanVer))
                {
                    var match = Directory.EnumerateFiles(dir, "pyrolinkvr*-android.apk")
                        .Concat(Directory.EnumerateFiles(dir, "pyrolinkvr-client.apk"))
                        .Select(p => new FileInfo(p))
                        .Where(fi => fi.Length > 0)
                        .OrderByDescending(fi => fi.LastWriteTimeUtc)
                        .FirstOrDefault();
                    if (match is not null)
                        return match.FullName;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    /// <summary>
    /// Lists USB-attached Android devices and inspects installed PyrolinkVR client versions.
    /// </summary>
    public static async Task<IReadOnlyList<UsbHeadsetDevice>> ListDevicesAsync(CancellationToken ct = default)
    {
        var adbPath = AdbReverseManager.FindAdbPath();
        if (adbPath is null)
            return [];

        var (ok, stdout, _) = await RunAdbAsync(adbPath, "devices -l", timeoutMs: 8000, ct).ConfigureAwait(false);
        if (!ok)
            return [];

        var rawDevices = ParseAdbDevicesLongOutput(stdout);
        var result = new List<UsbHeadsetDevice>(rawDevices.Count);
        foreach (var dev in rawDevices)
        {
            if (dev.AuthState != UsbDeviceAuthState.Ready)
            {
                result.Add(dev);
                continue;
            }

            var detectedPlatform = await ProbeDevicePlatformAsync(adbPath, dev.Serial, dev.Model, ct).ConfigureAwait(false);
            if (detectedPlatform is UsbDevicePlatform.SteamFrameLinux or UsbDevicePlatform.NonAndroidLinux)
            {
                result.Add(dev with
                {
                    Platform = detectedPlatform,
                    IsClientInstalled = false,
                    InstalledVersionName = null,
                    InstalledVersionCode = 0,
                });
                continue;
            }

            var (dumpOk, dumpOut, _) = await RunAdbAsync(
                adbPath,
                $"-s {dev.Serial} shell dumpsys package {ClientPackageName}",
                timeoutMs: 8000,
                ct).ConfigureAwait(false);

            var finalPlatform = detectedPlatform == UsbDevicePlatform.Unknown ? UsbDevicePlatform.Android : detectedPlatform;
            if (dumpOk)
            {
                var (installed, verName, verCode) = ParseDumpsysPackageVersion(dumpOut);
                result.Add(dev with
                {
                    Platform = finalPlatform,
                    IsClientInstalled = installed,
                    InstalledVersionName = verName,
                    InstalledVersionCode = verCode,
                });
            }
            else
            {
                result.Add(dev with { Platform = finalPlatform });
            }
        }
        return result;
    }

    /// <summary>
    /// Extracts the most informative error line from <c>adb install</c> output, skipping
    /// benign preamble lines such as <c>Performing Streamed Install</c>.
    /// </summary>
    public static string ExtractAdbInstallErrorLine(string? stdout, string? stderr)
    {
        var candidates = new List<string>();
        void AddLines(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.Equals("Performing Streamed Install", StringComparison.OrdinalIgnoreCase) ||
                    line.Equals("Performing Push Install", StringComparison.OrdinalIgnoreCase) ||
                    line.Equals("Success", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                candidates.Add(line);
            }
        }

        // Inspect stderr first because modern adb writes "Performing Streamed Install" to stdout
        // and the real "adb: failed to install ...: Failure [INSTALL_FAILED_...]" line to stderr.
        AddLines(stderr);
        AddLines(stdout);

        foreach (var line in candidates)
        {
            if (line.Contains("Failure [", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("INSTALL_FAILED_", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("INSTALL_PARSE_FAILED_", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("adb: failed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("error:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Exception", StringComparison.OrdinalIgnoreCase))
            {
                return line;
            }
        }

        return candidates.Count > 0 ? candidates[0] : "adb install failed";
    }

    /// <summary>
    /// Evaluates whether <c>adb shell am start</c> genuinely launched the activity.
    /// Android's <c>am start</c> often exits with code 0 even when printing <c>Error:</c>.
    /// </summary>
    public static bool IsActivityLaunchSuccessful(bool processOk, string? stdout, string? stderr)
    {
        if (!processOk)
            return false;

        var combined = (stdout + "\n" + stderr).Trim();
        if (combined.Contains("Error:", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Error type", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("SecurityException", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Permission Denial", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Exception", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool IsPermanentInstallFailure(string combined)
    {
        return combined.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("INSTALL_FAILED_INSUFFICIENT_STORAGE", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("INSTALL_FAILED_OLDER_SDK", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("INSTALL_FAILED_NEWER_SDK", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("INSTALL_FAILED_NO_MATCHING_ABIS", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("INSTALL_FAILED_INVALID_APK", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("INSTALL_PARSE_FAILED_", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("INSTALL_FAILED_USER_RESTRICTED", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Sideloads <paramref name="apkPath"/> onto the specified USB headset and optionally launches
    /// <see cref="ClientMainActivity"/> immediately afterward.
    /// </summary>
    public static async Task<ApkInstallResult> InstallApkAsync(
        string serial,
        string apkPath,
        bool launchAfterInstall = false,
        Action<string>? log = null,
        bool allowDowngrade = false,
        CancellationToken ct = default)
    {
        var adbPath = AdbReverseManager.FindAdbPath();
        if (adbPath is null)
            return new ApkInstallResult(false, "ADB tool not found (expected tools/adb.exe).");

        return await InstallApkWithRunnerAsync(
            adbPath,
            serial,
            apkPath,
            launchAfterInstall,
            log,
            allowDowngrade,
            RunAdbAsync,
            preInstallSettleMs: 500,
            retrySettleMs: 1000,
            postInstallSettleMs: 400,
            ct).ConfigureAwait(false);
    }

    internal static async Task<ApkInstallResult> InstallApkWithRunnerAsync(
        string adbPath,
        string serial,
        string apkPath,
        bool launchAfterInstall,
        Action<string>? log,
        bool allowDowngrade,
        Func<string, string, int, CancellationToken, Task<(bool Ok, string Stdout, string Stderr)>> runAdbAsync,
        int preInstallSettleMs = 0,
        int retrySettleMs = 0,
        int postInstallSettleMs = 0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return new ApkInstallResult(false, "No USB headset serial specified.");
        if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath))
            return new ApkInstallResult(false, "APK file was not found on disk.");
        if (string.IsNullOrWhiteSpace(adbPath))
            return new ApkInstallResult(false, "ADB tool not found (expected tools/adb.exe).");

        var platform = await ProbeDevicePlatformAsync(adbPath, serial, modelHint: null, runAdbAsync, ct).ConfigureAwait(false);
        if (platform == UsbDevicePlatform.SteamFrameLinux)
        {
            const string frameMsg = "Steam Frame runs native SteamOS Linux and uses pyrolinkvr-<version>-steamframe-arm64.zip instead of the Android APK. Extract the Steam Frame zip on the headset and run install-steamframe.sh.";
            log?.Invoke($"  usb         refused Android APK install on Steam Frame ({serial})");
            return new ApkInstallResult(false, frameMsg);
        }
        if (platform == UsbDevicePlatform.NonAndroidLinux)
        {
            const string linuxMsg = "Connected USB device is running Linux rather than Android and cannot install an Android APK.";
            log?.Invoke($"  usb         refused Android APK install on non-Android Linux ADB device ({serial})");
            return new ApkInstallResult(false, linuxMsg);
        }

        // Force-stop any running headset client before sideloading so OpenXR, Vulkan,
        // MediaCodec, and native .so handles are released cleanly before PackageManager swaps the APK.
        log?.Invoke($"  usb         stopping {ClientPackageName} on device {serial} before install...");
        await runAdbAsync(
            adbPath,
            $"-s {serial} shell am force-stop {ClientPackageName}",
            5000,
            ct).ConfigureAwait(false);
        if (preInstallSettleMs > 0)
            await Task.Delay(preInstallSettleMs, ct).ConfigureAwait(false);

        log?.Invoke($"  usb         installing {Path.GetFileName(apkPath)} to device {serial}...");
        var installArgs = allowDowngrade
            ? $"-s {serial} install -r -d \"{apkPath}\""
            : $"-s {serial} install -r \"{apkPath}\"";
        var (ok, stdout, stderr) = await runAdbAsync(
            adbPath,
            installArgs,
            60_000,
            ct).ConfigureAwait(false);

        var combined = (stdout + "\n" + stderr).Trim();
        if (allowDowngrade && (!ok || !combined.Contains("Success", StringComparison.OrdinalIgnoreCase)))
        {
            // Retry without -d only if the device rejects the -d flag itself.
            if (combined.Contains("Unknown option", StringComparison.OrdinalIgnoreCase))
            {
                installArgs = $"-s {serial} install -r \"{apkPath}\"";
                var retry = await runAdbAsync(
                    adbPath,
                    installArgs,
                    60_000,
                    ct).ConfigureAwait(false);
                ok = retry.Ok;
                stdout = retry.Stdout;
                stderr = retry.Stderr;
                combined = (stdout + "\n" + stderr).Trim();
            }
        }

        if ((!ok || !combined.Contains("Success", StringComparison.OrdinalIgnoreCase)) &&
            !IsPermanentInstallFailure(combined))
        {
            // Transient install failure (e.g. OpenXR/PackageManager still tearing down a
            // previously open VR session): force-stop again, pause briefly, and retry once.
            log?.Invoke($"  usb         retrying {Path.GetFileName(apkPath)} install on {serial} after transient failure: {ExtractAdbInstallErrorLine(stdout, stderr)}");
            await runAdbAsync(
                adbPath,
                $"-s {serial} shell am force-stop {ClientPackageName}",
                5000,
                ct).ConfigureAwait(false);
            if (retrySettleMs > 0)
                await Task.Delay(retrySettleMs, ct).ConfigureAwait(false);
            var retry = await runAdbAsync(
                adbPath,
                installArgs,
                60_000,
                ct).ConfigureAwait(false);
            ok = retry.Ok;
            stdout = retry.Stdout;
            stderr = retry.Stderr;
            combined = (stdout + "\n" + stderr).Trim();
        }

        if (!ok || !combined.Contains("Success", StringComparison.OrdinalIgnoreCase))
        {
            if (combined.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase))
            {
                const string sigMsg = "Signature mismatch with an older headset build. Uninstall PyrolinkVR on the headset once, then click Install again.";
                log?.Invoke($"  usb         install failed: {sigMsg}");
                return new ApkInstallResult(false, sigMsg);
            }
            if (combined.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.OrdinalIgnoreCase))
            {
                var downMsg = $"{Path.GetFileName(apkPath)} is older than the PyrolinkVR version already installed on the headset (INSTALL_FAILED_VERSION_DOWNGRADE).";
                log?.Invoke($"  usb         install failed: {downMsg}");
                return new ApkInstallResult(false, downMsg);
            }

            var detail = ExtractAdbInstallErrorLine(stdout, stderr);
            log?.Invoke($"  usb         install failed on {serial}: {detail}");
            return new ApkInstallResult(false, detail);
        }

        bool launched = false;
        if (launchAfterInstall)
        {
            if (postInstallSettleMs > 0)
                await Task.Delay(postInstallSettleMs, ct).ConfigureAwait(false);
            var launch = await runAdbAsync(
                adbPath,
                $"-s {serial} shell am start -S -n {ClientMainActivity}",
                8000,
                ct).ConfigureAwait(false);
            launched = IsActivityLaunchSuccessful(launch.Ok, launch.Stdout, launch.Stderr);
            if (!launched)
            {
                var launchDetail = ExtractAdbInstallErrorLine(launch.Stdout, launch.Stderr);
                log?.Invoke($"  usb         WARN: installed APK on {serial}, but auto-launch did not succeed: {launchDetail}");
            }
        }

        var doneMsg = launched
            ? "Installed and launched PyrolinkVR on headset."
            : (launchAfterInstall
                ? "Installed PyrolinkVR on headset. Open PyrolinkVR from your headset library if it did not launch automatically."
                : "Installed PyrolinkVR on headset.");
        log?.Invoke($"  usb         {doneMsg} ({serial})");
        return new ApkInstallResult(true, doneMsg, launched);
    }

    private static Task<UsbDevicePlatform> ProbeDevicePlatformAsync(
        string adbPath,
        string serial,
        string? modelHint,
        CancellationToken ct) =>
        ProbeDevicePlatformAsync(adbPath, serial, modelHint, RunAdbAsync, ct);

    private static async Task<UsbDevicePlatform> ProbeDevicePlatformAsync(
        string adbPath,
        string serial,
        string? modelHint,
        Func<string, string, int, CancellationToken, Task<(bool Ok, string Stdout, string Stderr)>> runAdbAsync,
        CancellationToken ct)
    {
        var (ok, stdout, _) = await runAdbAsync(
            adbPath,
            $"-s {serial} shell \"{PlatformProbeCommand}\"",
            2500,
            ct).ConfigureAwait(false);
        if (!ok && string.IsNullOrWhiteSpace(stdout))
            return UsbDevicePlatform.Unknown;
        return ClassifyDevicePlatform(stdout, modelHint);
    }

    private static void TryKillProcess(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static async Task<(bool Ok, string Stdout, string Stderr)> RunAdbAsync(
        string adbPath,
        string arguments,
        int timeoutMs,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        Process? proc = null;
        try
        {
            proc = new Process
            {
                StartInfo = new ProcessStartInfo(adbPath, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            };
            if (!proc.Start())
                return (false, string.Empty, "Failed to launch adb.");
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (proc.ExitCode == 0, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(proc);
            return (false, string.Empty, ct.IsCancellationRequested ? "ADB command cancelled." : "ADB command timed out.");
        }
        catch (Exception ex)
        {
            TryKillProcess(proc);
            return (false, string.Empty, ex.Message);
        }
        finally
        {
            proc?.Dispose();
        }
    }
}
