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

    /// <summary>
    /// Searches standard local staging and cache locations for a ready-to-sideload client APK,
    /// preferring an exact match for <paramref name="preferredVersion"/> (e.g. <c>0.121</c>).
    /// </summary>
    public static string? TryFindLocalApk(
        string? appBaseDirectory = null,
        string? updatesDirectory = null,
        string? preferredVersion = null)
    {
        var baseDir = appBaseDirectory ?? AppContext.BaseDirectory;
        var updatesDir = updatesDirectory ?? AppPaths.UpdatesDirectory;
        var cleanVer = preferredVersion?.Trim().TrimStart('v', 'V');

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

        // Second pass: newest versioned or dev APK in bundled client/ or dev build directories.
        foreach (var dir in searchDirs)
        {
            if (!Directory.Exists(dir)) continue;
            // Skip updates cache on fallback so we don't accidentally sideload a stale cached APK
            // when a newer version is expected.
            if (string.Equals(dir, updatesDir, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(cleanVer))
                continue;

            try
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
                timeoutMs: 3000,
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
    /// Sideloads <paramref name="apkPath"/> onto the specified USB headset and optionally launches
    /// <see cref="ClientMainActivity"/> immediately afterward.
    /// </summary>
    public static async Task<ApkInstallResult> InstallApkAsync(
        string serial,
        string apkPath,
        bool launchAfterInstall = true,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return new ApkInstallResult(false, "No USB headset serial specified.");
        if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath))
            return new ApkInstallResult(false, "APK file was not found on disk.");

        var adbPath = AdbReverseManager.FindAdbPath();
        if (adbPath is null)
            return new ApkInstallResult(false, "ADB tool not found (expected tools/adb.exe).");

        var platform = await ProbeDevicePlatformAsync(adbPath, serial, modelHint: null, ct).ConfigureAwait(false);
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

        log?.Invoke($"  usb         installing {Path.GetFileName(apkPath)} to device {serial}...");
        var (ok, stdout, stderr) = await RunAdbAsync(
            adbPath,
            $"-s {serial} install -r -d \"{apkPath}\"",
            timeoutMs: 60_000,
            ct).ConfigureAwait(false);

        var combined = (stdout + "\n" + stderr).Trim();
        if (!ok || !combined.Contains("Success", StringComparison.OrdinalIgnoreCase))
        {
            // Retry without -d in case a device rejects the downgrade flag on a fresh install.
            if (combined.Contains("Unknown option", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.OrdinalIgnoreCase) == false)
            {
                var retry = await RunAdbAsync(
                    adbPath,
                    $"-s {serial} install -r \"{apkPath}\"",
                    timeoutMs: 60_000,
                    ct).ConfigureAwait(false);
                ok = retry.Ok;
                combined = (retry.Stdout + "\n" + retry.Stderr).Trim();
            }
        }

        if (!ok || !combined.Contains("Success", StringComparison.OrdinalIgnoreCase))
        {
            if (combined.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase))
            {
                const string sigMsg = "Signature mismatch with an older headset build. Uninstall PyrolinkVR on the headset once, then click Install again.";
                log?.Invoke($"  usb         install failed: {sigMsg}");
                return new ApkInstallResult(false, sigMsg);
            }

            var detail = string.IsNullOrWhiteSpace(combined) ? "adb install failed" : combined.Split('\n')[0].Trim();
            log?.Invoke($"  usb         install failed on {serial}: {detail}");
            return new ApkInstallResult(false, detail);
        }

        bool launched = false;
        if (launchAfterInstall)
        {
            var launch = await RunAdbAsync(
                adbPath,
                $"-s {serial} shell am start -n {ClientMainActivity}",
                timeoutMs: 5000,
                ct).ConfigureAwait(false);
            launched = launch.Ok;
        }

        var doneMsg = launched
            ? "Installed and launched PyrolinkVR on headset."
            : "Installed PyrolinkVR on headset.";
        log?.Invoke($"  usb         {doneMsg} ({serial})");
        return new ApkInstallResult(true, doneMsg, launched);
    }

    private static async Task<UsbDevicePlatform> ProbeDevicePlatformAsync(
        string adbPath,
        string serial,
        string? modelHint,
        CancellationToken ct)
    {
        var (ok, stdout, _) = await RunAdbAsync(
            adbPath,
            $"-s {serial} shell \"{PlatformProbeCommand}\"",
            timeoutMs: 2500,
            ct).ConfigureAwait(false);
        if (!ok && string.IsNullOrWhiteSpace(stdout))
            return UsbDevicePlatform.Unknown;
        return ClassifyDevicePlatform(stdout, modelHint);
    }

    private static async Task<(bool Ok, string Stdout, string Stderr)> RunAdbAsync(
        string adbPath,
        string arguments,
        int timeoutMs,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            using var proc = new Process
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
            return (false, string.Empty, "ADB command timed out.");
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }
    }
}
