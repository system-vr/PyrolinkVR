using System.Text;
using PyrolinkVR.Platform;

namespace PyrolinkVR.Encode;

public sealed record UsbWizardStatus(
    string State,
    int Percent,
    string Headline,
    string Detail);

/// <summary>
/// Headless USB headset probe and APK installation workflow invoked by the Windows installer's
/// native wizard page (<c>PyrolinkVR.exe --usb-probe</c> / <c>--usb-install</c>).
/// Communicates progress atomically via a 4-line ASCII status file so Inno Setup can drive
/// its native progress bar and labels with zero console windows.
/// </summary>
public static class UsbHeadsetCliRunner
{
    public const string StateWorking = "WORKING";
    public const string StateReadyInstall = "READY_INSTALL";
    public const string StateReadyUpdate = "READY_UPDATE";
    public const string StateUpToDate = "UP_TO_DATE";
    public const string StateUnauthorized = "UNAUTHORIZED";
    public const string StateSteamFrame = "STEAM_FRAME";
    public const string StateNoDevice = "NO_DEVICE";
    public const string StateNoAdb = "NO_ADB";
    public const string StateDoneOk = "DONE_OK";
    public const string StateDoneErr = "DONE_ERR";

    /// <summary>
    /// Formats a 4-line plain-ASCII status payload consumed by Inno Setup's <c>LoadStringsFromFile</c>.
    /// </summary>
    public static string FormatStatusFile(UsbWizardStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var state = SanitizeSingleLine(status.State);
        var pct = Math.Clamp(status.Percent, -1, 100);
        var headline = SanitizeSingleLine(status.Headline);
        var detail = SanitizeSingleLine(status.Detail);
        return $"{state}\n{pct}\n{headline}\n{detail}\n";
    }

    public static void WriteStatusFile(string? statusFilePath, UsbWizardStatus status)
    {
        if (string.IsNullOrWhiteSpace(statusFilePath))
            return;

        var content = FormatStatusFile(status);
        var dir = Path.GetDirectoryName(statusFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        const int maxAttempts = 40;
        var tmpPath = statusFilePath + ".tmp";
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                File.WriteAllText(tmpPath, content, Encoding.ASCII);
                File.Move(tmpPath, statusFilePath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < maxAttempts - 1)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException) when (attempt < maxAttempts - 1)
            {
                Thread.Sleep(50);
            }
        }
    }

    public static async Task<UsbWizardStatus> RunProbeAsync(
        Version targetVersion,
        string? statusFilePath = null,
        Func<bool>? isAdbAvailable = null,
        Func<CancellationToken, Task<IReadOnlyList<UsbHeadsetDevice>>>? listDevicesAsync = null,
        CancellationToken ct = default)
    {
        var normTarget = ReleaseUpdateChecker.NormalizeVersion(targetVersion ?? new Version(0, 0, 0, 0));
        var verStr = $"{normTarget.Major}.{normTarget.Minor}";

        void Report(UsbWizardStatus s) => WriteStatusFile(statusFilePath, s);

        Report(new UsbWizardStatus(
            StateWorking,
            -1,
            "Checking for Android USB headsets...",
            "Scanning connected USB devices via ADB."));

        try
        {
            if (!(isAdbAvailable ?? (() => AdbHeadsetInstaller.IsAdbAvailable))())
            {
                var noAdb = new UsbWizardStatus(
                    StateNoAdb,
                    0,
                    "ADB tool not found",
                    "Reinstall PyrolinkVR or install Android platform-tools to sideload over USB.");
                Report(noAdb);
                return noAdb;
            }

            var devices = await (listDevicesAsync ?? AdbHeadsetInstaller.ListDevicesAsync)(ct).ConfigureAwait(false);
            var ready = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Ready && d.IsAndroid);
            if (ready is not null)
            {
                bool needsAction = AdbHeadsetInstaller.NeedsInstallOrUpdate(ready, normTarget);
                UsbWizardStatus status;
                if (!ready.IsClientInstalled)
                {
                    status = new UsbWizardStatus(
                        StateReadyInstall,
                        0,
                        $"{ready.DisplayName} connected via USB",
                        $"PyrolinkVR is not installed on this headset yet. Click Install on Headset to install v{verStr}.");
                }
                else if (needsAction)
                {
                    status = new UsbWizardStatus(
                        StateReadyUpdate,
                        0,
                        $"{ready.DisplayName} connected (v{ready.InstalledVersionName ?? "?"} -> v{verStr})",
                        $"An updated headset app is ready. Click Update Headset to install v{verStr} over USB.");
                }
                else
                {
                    status = new UsbWizardStatus(
                        StateUpToDate,
                        100,
                        $"{ready.DisplayName} connected -- headset app v{ready.InstalledVersionName ?? verStr} is up to date",
                        "Your headset already has the matching PyrolinkVR app. Click Next to continue, or Reinstall if needed.");
                }

                Report(status);
                return status;
            }

            var steamFrame = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Ready && d.IsSteamFrameLinux);
            if (steamFrame is not null)
            {
                var frameStatus = new UsbWizardStatus(
                    StateSteamFrame,
                    0,
                    $"{steamFrame.DisplayName} detected (Steam Frame / SteamOS)",
                    $"Steam Frame uses pyrolinkvr-{verStr}-steamframe-arm64.zip instead of the Android APK. Extract it on the headset and run install-steamframe.sh, then click Next.");
                Report(frameStatus);
                return frameStatus;
            }

            var linuxDev = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Ready && d.Platform == UsbDevicePlatform.NonAndroidLinux);
            if (linuxDev is not null)
            {
                var linuxStatus = new UsbWizardStatus(
                    StateNoDevice,
                    0,
                    $"{linuxDev.DisplayName} is not an Android headset",
                    "Connect an Android VR headset for APK install, or click Next to skip.");
                Report(linuxStatus);
                return linuxStatus;
            }

            var unauth = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Unauthorized);
            if (unauth is not null)
            {
                var unauthStatus = new UsbWizardStatus(
                    StateUnauthorized,
                    0,
                    $"{unauth.DisplayName} detected -- USB debugging approval needed",
                    "Put on your headset, click 'Always allow from this computer', then click Check USB Again or Install.");
                Report(unauthStatus);
                return unauthStatus;
            }

            var noneStatus = new UsbWizardStatus(
                StateNoDevice,
                0,
                "No Android USB headset detected",
                "Android headsets only: connect with Developer Mode enabled and click Check USB Again. Linux / SteamOS headsets: click Next to skip.");
            Report(noneStatus);
            return noneStatus;
        }
        catch (Exception ex)
        {
            var err = new UsbWizardStatus(StateDoneErr, 0, "USB check failed", ex.Message);
            Report(err);
            return err;
        }
    }

    public static async Task<UsbWizardStatus> RunInstallAsync(
        Version targetVersion,
        string? statusFilePath = null,
        Func<bool>? isAdbAvailable = null,
        Func<CancellationToken, Task<IReadOnlyList<UsbHeadsetDevice>>>? listDevicesAsync = null,
        Func<string?, string?>? findLocalApk = null,
        Func<string, Version, CancellationToken, Task<ReleaseCheckResult>>? fetchReleaseByTagAsync = null,
        Func<Version, CancellationToken, Task<ReleaseCheckResult>>? checkLatestReleaseAsync = null,
        Func<string, string, string?, string, IProgress<double>?, CancellationToken, Task<string>>? downloadAssetAsync = null,
        Func<string, string, bool, CancellationToken, Task<ApkInstallResult>>? installApkAsync = null,
        int unauthorizedWaitAttempts = 15,
        int unauthorizedPollDelayMs = 2000,
        bool? verifyInstalledVersion = null,
        int verifyAttempts = 3,
        int verifyPollDelayMs = 1000,
        CancellationToken ct = default)
    {
        var normTarget = ReleaseUpdateChecker.NormalizeVersion(targetVersion ?? new Version(0, 0, 0, 0));
        var verStr = $"{normTarget.Major}.{normTarget.Minor}";

        void Report(UsbWizardStatus s) => WriteStatusFile(statusFilePath, s);

        Report(new UsbWizardStatus(
            StateWorking,
            5,
            "Preparing USB headset install...",
            "Checking connected USB devices."));

        try
        {
            if (!(isAdbAvailable ?? (() => AdbHeadsetInstaller.IsAdbAvailable))())
            {
                var noAdb = new UsbWizardStatus(
                    StateDoneErr,
                    0,
                    "ADB tool not found",
                    "Reinstall PyrolinkVR or install Android platform-tools.");
                Report(noAdb);
                return noAdb;
            }

            var listFn = listDevicesAsync ?? AdbHeadsetInstaller.ListDevicesAsync;
            var devices = await listFn(ct).ConfigureAwait(false);
            var ready = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Ready && d.IsAndroid);
            var unauth = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Unauthorized);

            if (ready is null && unauth is not null)
            {
                for (var attempt = 0; attempt < unauthorizedWaitAttempts && ready is null; attempt++)
                {
                    Report(new UsbWizardStatus(
                        StateWorking,
                        -1,
                        "Waiting for USB debugging approval...",
                        "Put on your headset and click 'Always allow from this computer'."));
                    await Task.Delay(unauthorizedPollDelayMs, ct).ConfigureAwait(false);
                    devices = await listFn(ct).ConfigureAwait(false);
                    ready = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Ready && d.IsAndroid);
                }
            }

            if (ready is null)
            {
                var steamFrame = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Ready && d.IsSteamFrameLinux);
                if (steamFrame is not null)
                {
                    var frameErr = new UsbWizardStatus(
                        StateDoneErr,
                        0,
                        $"{steamFrame.DisplayName} runs SteamOS Linux (not Android)",
                        $"Use pyrolinkvr-{verStr}-steamframe-arm64.zip on the headset and run install-steamframe.sh instead of installing the Android APK.");
                    Report(frameErr);
                    return frameErr;
                }

                var missing = new UsbWizardStatus(
                    StateDoneErr,
                    0,
                    "No authorized Android USB headset found",
                    "Android headsets only (not Linux / SteamOS). Connect an Android VR headset with Developer Mode enabled, allow USB debugging, and try again.");
                Report(missing);
                return missing;
            }

            var apkPath = (findLocalApk ?? (v => AdbHeadsetInstaller.TryFindLocalApk(preferredVersion: v)))(verStr);
            if (string.IsNullOrWhiteSpace(apkPath))
            {
                Report(new UsbWizardStatus(
                    StateWorking,
                    12,
                    $"Locating verified v{verStr} headset APK...",
                    $"Querying GitHub Releases for pyrolinkvr-{verStr}-android.apk."));

                var tagFn = fetchReleaseByTagAsync ?? ((tag, ver, token) =>
                    ReleaseUpdateChecker.FetchReleaseByTagAsync(tag, ver, handler: null, ct: token));
                var latestFn = checkLatestReleaseAsync ?? ((ver, token) =>
                    ReleaseUpdateChecker.CheckLatestAsync(ver, etag: null, handler: null, ct: token));

                var tagResult = await tagFn($"v{verStr}", normTarget, ct).ConfigureAwait(false);
                var release = tagResult.Latest;
                string? olderLatestTag = null;
                if (release is not { HasVerifiedAndroidApk: true })
                {
                    var latestRes = await latestFn(normTarget, ct).ConfigureAwait(false);
                    var latest = latestRes.Latest;
                    if (latest is { HasVerifiedAndroidApk: true })
                    {
                        if (ReleaseUpdateChecker.NormalizeVersion(latest.ParsedVersion) >= normTarget)
                            release = latest;
                        else
                            olderLatestTag = latest.TagName;
                    }
                }

                if (release is not { HasVerifiedAndroidApk: true })
                {
                    var detail = olderLatestTag is not null
                        ? $"No verified v{verStr} headset APK is published on GitHub Releases yet (latest published is {olderLatestTag}). You can install it later from PyrolinkVR."
                        : $"No local or GitHub Release APK was found for v{verStr}. You can install it later from PyrolinkVR.";
                    var noApk = new UsbWizardStatus(
                        StateDoneErr,
                        0,
                        "Headset APK not found",
                        detail);
                    Report(noApk);
                    return noApk;
                }

                var destApk = Path.Combine(AppPaths.UpdatesDirectory, release.AndroidApkName!);
                var downloadFn = downloadAssetAsync ?? ((url, name, sums, dest, prog, token) =>
                    ReleaseAssetDownloader.DownloadAndVerifyAssetAsync(url, name, sums, dest, prog, handler: null, ct: token));

                var progress = new Progress<double>(pct =>
                {
                    var dlPct = (int)Math.Round(Math.Clamp(pct, 0.0, 1.0) * 100.0);
                    var barPct = 15 + (int)Math.Round(Math.Clamp(pct, 0.0, 1.0) * 65.0);
                    Report(new UsbWizardStatus(
                        StateWorking,
                        barPct,
                        dlPct >= 99
                            ? $"Verifying SHA-256 for {release.AndroidApkName}..."
                            : $"Downloading {release.AndroidApkName} ({dlPct}%)...",
                        "Verifying official GitHub Release checksum before installing."));
                });

                apkPath = await downloadFn(
                    release.AndroidApkUrl!,
                    release.AndroidApkName!,
                    release.ChecksumsUrl!,
                    destApk,
                    progress,
                    ct).ConfigureAwait(false);
            }

            Report(new UsbWizardStatus(
                StateWorking,
                85,
                $"Installing onto {ready.DisplayName}...",
                $"Sideloading {Path.GetFileName(apkPath)} over USB. Keep the cable connected."));

            bool needsUpgrade = AdbHeadsetInstaller.NeedsInstallOrUpdate(ready, normTarget);
            var installFn = installApkAsync ?? ((serial, path, launch, token) =>
                AdbHeadsetInstaller.InstallApkAsync(
                    serial, path, launchAfterInstall: launch, log: null, allowDowngrade: !needsUpgrade, ct: token));

            var result = await installFn(ready.Serial, apkPath, false, ct).ConfigureAwait(false);
            if (result.Success)
            {
                bool shouldVerify = verifyInstalledVersion ?? (installApkAsync is null);
                if (shouldVerify)
                {
                    int maxVerify = Math.Max(1, verifyAttempts);
                    UsbHeadsetDevice? refreshed = null;
                    bool verified = false;
                    for (var attempt = 0; attempt < maxVerify; attempt++)
                    {
                        var refreshedList = await listFn(ct).ConfigureAwait(false);
                        refreshed = refreshedList.FirstOrDefault(d => string.Equals(d.Serial, ready.Serial, StringComparison.Ordinal));
                        if (refreshed is { AuthState: UsbDeviceAuthState.Ready, IsAndroid: true } &&
                            !AdbHeadsetInstaller.NeedsInstallOrUpdate(refreshed, normTarget))
                        {
                            verified = true;
                            break;
                        }
                        if (attempt + 1 < maxVerify && verifyPollDelayMs > 0)
                            await Task.Delay(verifyPollDelayMs, ct).ConfigureAwait(false);
                    }

                    if (!verified)
                    {
                        if (refreshed is { AuthState: UsbDeviceAuthState.Ready, IsAndroid: true })
                        {
                            var reportedVer = refreshed.IsClientInstalled
                                ? $"v{refreshed.InstalledVersionName ?? "?"}"
                                : "not installed";
                            var mismatch = new UsbWizardStatus(
                                StateDoneErr,
                                0,
                                $"Headset version did not update on {ready.DisplayName}",
                                $"Installed {Path.GetFileName(apkPath)}, but headset still reports {reportedVer} instead of v{verStr}. Close PyrolinkVR on the headset and retry.");
                            Report(mismatch);
                            return mismatch;
                        }

                        var unverifiable = new UsbWizardStatus(
                            StateDoneErr,
                            0,
                            $"Could not verify install on {ready.DisplayName}",
                            $"USB connection blipped after installing {Path.GetFileName(apkPath)}. Close PyrolinkVR on the headset, keep the cable connected, and click Check USB Again or Retry Install.");
                        Report(unverifiable);
                        return unverifiable;
                    }
                }

                var done = new UsbWizardStatus(
                    StateDoneOk,
                    100,
                    $"Installed on {ready.DisplayName}!",
                    $"{result.Message} Click Next to finish setup.");
                Report(done);
                return done;
            }

            var failed = new UsbWizardStatus(
                StateDoneErr,
                0,
                $"Could not install on {ready.DisplayName}",
                result.Message);
            Report(failed);
            return failed;
        }
        catch (Exception ex)
        {
            var err = new UsbWizardStatus(
                StateDoneErr,
                0,
                "Headset install failed",
                ex.Message);
            Report(err);
            return err;
        }
    }

    private static string SanitizeSingleLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch is '\r' or '\n')
            {
                sb.Append(' ');
            }
            else if (ch >= 32 && ch <= 126)
            {
                sb.Append(ch);
            }
            else if (ch == '\u2014' || ch == '\u2013')
            {
                sb.Append("--");
            }
            else if (ch == '\u2192')
            {
                sb.Append("->");
            }
            else
            {
                sb.Append(' ');
            }
        }
        return sb.ToString().Trim();
    }
}
