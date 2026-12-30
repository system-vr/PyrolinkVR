using PyrolinkVR.Encode;
using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.BringUp.Tests;

public sealed class UsbHeadsetCliRunnerTests
{
    [Fact]
    public async Task RunProbeAsync_ReportsReadyUpdateAndWritesFourLineAsciiStatusFile()
    {
        var temp = Path.Combine(Path.GetTempPath(), "PyrolinkVR_UsbCli_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var statusPath = Path.Combine(temp, "probe.txt");

        try
        {
            var dev = new UsbHeadsetDevice("S1", "Quest_3", UsbDeviceAuthState.Ready, true, "0.120", 120);
            var status = await UsbHeadsetCliRunner.RunProbeAsync(
                new Version(0, 121),
                statusFilePath: statusPath,
                isAdbAvailable: () => true,
                listDevicesAsync: _ => Task.FromResult<IReadOnlyList<UsbHeadsetDevice>>([dev]));

            Assert.Equal(UsbHeadsetCliRunner.StateReadyUpdate, status.State);
            Assert.True(File.Exists(statusPath));

            var lines = await File.ReadAllLinesAsync(statusPath);
            Assert.Equal(4, lines.Length);
            Assert.Equal(UsbHeadsetCliRunner.StateReadyUpdate, lines[0]);
            Assert.Equal("0", lines[1]);
            Assert.Contains("Quest 3", lines[2]);
            Assert.Contains("0.120 -> v0.121", lines[2]);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task RunProbeAsync_ReportsUnauthorizedAndNoDeviceStates()
    {
        var unauth = new UsbHeadsetDevice("S2", "PFD_MR", UsbDeviceAuthState.Unauthorized, false, null, 0);
        var s1 = await UsbHeadsetCliRunner.RunProbeAsync(
            new Version(0, 121),
            isAdbAvailable: () => true,
            listDevicesAsync: _ => Task.FromResult<IReadOnlyList<UsbHeadsetDevice>>([unauth]));
        Assert.Equal(UsbHeadsetCliRunner.StateUnauthorized, s1.State);

        var s2 = await UsbHeadsetCliRunner.RunProbeAsync(
            new Version(0, 121),
            isAdbAvailable: () => true,
            listDevicesAsync: _ => Task.FromResult<IReadOnlyList<UsbHeadsetDevice>>([]));
        Assert.Equal(UsbHeadsetCliRunner.StateNoDevice, s2.State);
    }

    [Fact]
    public async Task RunInstallAsync_UsesLocalApkAndWritesDoneOk()
    {
        var temp = Path.Combine(Path.GetTempPath(), "PyrolinkVR_UsbInstall_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var statusPath = Path.Combine(temp, "install.txt");
        var fakeApk = Path.Combine(temp, "pyrolinkvr-0.121-android.apk");
        await File.WriteAllBytesAsync(fakeApk, [1, 2, 3, 4]);

        try
        {
            var dev = new UsbHeadsetDevice("SER123", "Quest_3", UsbDeviceAuthState.Ready, false, null, 0);
            string? installedSerial = null;
            string? installedPath = null;
            bool? launchRequested = null;

            var res = await UsbHeadsetCliRunner.RunInstallAsync(
                new Version(0, 121),
                statusFilePath: statusPath,
                isAdbAvailable: () => true,
                listDevicesAsync: _ => Task.FromResult<IReadOnlyList<UsbHeadsetDevice>>([dev]),
                findLocalApk: _ => fakeApk,
                installApkAsync: (serial, path, launch, _) =>
                {
                    installedSerial = serial;
                    installedPath = path;
                    launchRequested = launch;
                    return Task.FromResult(new ApkInstallResult(true, "Installed PyrolinkVR on headset.", false));
                });

            Assert.Equal(UsbHeadsetCliRunner.StateDoneOk, res.State);
            Assert.Equal(100, res.Percent);
            Assert.Equal("SER123", installedSerial);
            Assert.Equal(fakeApk, installedPath);
            Assert.False(launchRequested);

            var lines = await File.ReadAllLinesAsync(statusPath);
            Assert.Equal(4, lines.Length);
            Assert.Equal(UsbHeadsetCliRunner.StateDoneOk, lines[0]);
            Assert.Equal("100", lines[1]);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task RunInstallAsync_WaitsForUnauthorizedHeadsetToApprove()
    {
        int calls = 0;
        var unauth = new UsbHeadsetDevice("SER999", "Quest_3", UsbDeviceAuthState.Unauthorized, false, null, 0);
        var ready = new UsbHeadsetDevice("SER999", "Quest_3", UsbDeviceAuthState.Ready, false, null, 0);

        var res = await UsbHeadsetCliRunner.RunInstallAsync(
            new Version(0, 121),
            isAdbAvailable: () => true,
            listDevicesAsync: _ =>
            {
                calls++;
                return Task.FromResult<IReadOnlyList<UsbHeadsetDevice>>([calls >= 2 ? ready : unauth]);
            },
            findLocalApk: _ => "fake.apk",
            installApkAsync: (_, _, _, _) => Task.FromResult(new ApkInstallResult(true, "Installed.", true)),
            unauthorizedWaitAttempts: 3,
            unauthorizedPollDelayMs: 1);

        Assert.Equal(UsbHeadsetCliRunner.StateDoneOk, res.State);
        Assert.True(calls >= 2);
    }

    [Fact]
    public async Task RunProbeAndInstall_GuardSteamFrameLinuxDevicesFromAndroidApk()
    {
        var frame = new UsbHeadsetDevice("SF01", "Steam_Frame", UsbDeviceAuthState.Ready, false, null, 0, UsbDevicePlatform.SteamFrameLinux);

        var probe = await UsbHeadsetCliRunner.RunProbeAsync(
            new Version(0, 121),
            isAdbAvailable: () => true,
            listDevicesAsync: _ => Task.FromResult<IReadOnlyList<UsbHeadsetDevice>>([frame]));
        Assert.Equal(UsbHeadsetCliRunner.StateSteamFrame, probe.State);
        Assert.Contains("steamframe-arm64.zip", probe.Detail);
        Assert.Contains("install-steamframe.sh", probe.Detail);

        bool installCalled = false;
        var install = await UsbHeadsetCliRunner.RunInstallAsync(
            new Version(0, 121),
            isAdbAvailable: () => true,
            listDevicesAsync: _ => Task.FromResult<IReadOnlyList<UsbHeadsetDevice>>([frame]),
            findLocalApk: _ => "fake.apk",
            installApkAsync: (_, _, _, _) =>
            {
                installCalled = true;
                return Task.FromResult(new ApkInstallResult(true, "should not run", true));
            });
        Assert.False(installCalled);
        Assert.Equal(UsbHeadsetCliRunner.StateDoneErr, install.State);
        Assert.Contains("steamframe-arm64.zip", install.Detail);
    }

    [Fact]
    public async Task RunInstallAsync_RejectsOlderLatestFallbackRelease_WhenTargetTagMissing()
    {
        var dev = new UsbHeadsetDevice("SER122", "Quest_3", UsbDeviceAuthState.Ready, true, "0.121", 121);
        var olderLatest = new ReleaseInfo(
            TagName: "v0.121",
            ParsedVersion: new Version(0, 121, 0, 0),
            ReleaseUrl: "https://github.com/system-vr/PyrolinkVR/releases/tag/v0.121",
            AndroidApkUrl: "https://github.com/system-vr/PyrolinkVR/releases/download/v0.121/pyrolinkvr-0.121-android.apk",
            AndroidApkName: "pyrolinkvr-0.121-android.apk",
            ChecksumsUrl: "https://github.com/system-vr/PyrolinkVR/releases/download/v0.121/SHA256SUMS.txt");

        bool downloadCalled = false;
        var res = await UsbHeadsetCliRunner.RunInstallAsync(
            new Version(0, 122),
            isAdbAvailable: () => true,
            listDevicesAsync: _ => Task.FromResult<IReadOnlyList<UsbHeadsetDevice>>([dev]),
            findLocalApk: _ => null,
            fetchReleaseByTagAsync: (_, _, _) => Task.FromResult(new ReleaseCheckResult(ReleaseCheckStatus.Failed, null, null, "HTTP 404")),
            checkLatestReleaseAsync: (_, _) => Task.FromResult(new ReleaseCheckResult(ReleaseCheckStatus.UpToDate, olderLatest, null)),
            downloadAssetAsync: (_, _, _, _, _, _) =>
            {
                downloadCalled = true;
                return Task.FromResult("should-not-download.apk");
            });

        Assert.False(downloadCalled);
        Assert.Equal(UsbHeadsetCliRunner.StateDoneErr, res.State);
        Assert.Contains("v0.121", res.Detail);
    }

    [Fact]
    public async Task RunInstallAsync_ReportsErrorWhenPostInstallVerificationShowsVersionDidNotUpdate()
    {
        var staleDev = new UsbHeadsetDevice("SER122", "PFD_MR", UsbDeviceAuthState.Ready, true, "0.121", 121);

        var res = await UsbHeadsetCliRunner.RunInstallAsync(
            new Version(0, 122),
            isAdbAvailable: () => true,
            listDevicesAsync: _ => Task.FromResult<IReadOnlyList<UsbHeadsetDevice>>([staleDev]),
            findLocalApk: _ => "pyrolinkvr-0.122-android.apk",
            installApkAsync: (_, _, _, _) => Task.FromResult(new ApkInstallResult(true, "Installed.", true)),
            verifyInstalledVersion: true,
            verifyAttempts: 2,
            verifyPollDelayMs: 1);

        Assert.Equal(UsbHeadsetCliRunner.StateDoneErr, res.State);
        Assert.Contains("0.121", res.Detail);
        Assert.Contains("v0.122", res.Detail);
    }

    [Fact]
    public async Task RunInstallAsync_RetriesPostInstallVerificationAfterTransientOfflineBlip()
    {
        int listCalls = 0;
        var before = new UsbHeadsetDevice("SER124", "PFD_MR", UsbDeviceAuthState.Ready, true, "0.123", 123);
        var offline = new UsbHeadsetDevice("SER124", "PFD_MR", UsbDeviceAuthState.Offline, false, null, 0);
        var updated = new UsbHeadsetDevice("SER124", "PFD_MR", UsbDeviceAuthState.Ready, true, "0.124", 124);

        var res = await UsbHeadsetCliRunner.RunInstallAsync(
            new Version(0, 124),
            isAdbAvailable: () => true,
            listDevicesAsync: _ =>
            {
                listCalls++;
                return Task.FromResult<IReadOnlyList<UsbHeadsetDevice>>(listCalls switch
                {
                    1 => [before],
                    2 => [offline],
                    _ => [updated],
                });
            },
            findLocalApk: _ => "pyrolinkvr-0.124-android.apk",
            installApkAsync: (_, _, _, _) => Task.FromResult(new ApkInstallResult(true, "Installed and launched.", true)),
            verifyInstalledVersion: true,
            verifyAttempts: 3,
            verifyPollDelayMs: 1);

        Assert.Equal(UsbHeadsetCliRunner.StateDoneOk, res.State);
        Assert.Equal(3, listCalls);
    }

    [Fact]
    public async Task RunInstallAsync_ReportsErrorWhenHeadsetStaysOfflineDuringPostInstallVerification()
    {
        int listCalls = 0;
        var before = new UsbHeadsetDevice("SER124", "PFD_MR", UsbDeviceAuthState.Ready, true, "0.123", 123);

        var res = await UsbHeadsetCliRunner.RunInstallAsync(
            new Version(0, 124),
            isAdbAvailable: () => true,
            listDevicesAsync: _ =>
            {
                listCalls++;
                return Task.FromResult<IReadOnlyList<UsbHeadsetDevice>>(listCalls == 1 ? [before] : []);
            },
            findLocalApk: _ => "pyrolinkvr-0.124-android.apk",
            installApkAsync: (_, _, _, _) => Task.FromResult(new ApkInstallResult(true, "Installed.", false)),
            verifyInstalledVersion: true,
            verifyAttempts: 2,
            verifyPollDelayMs: 1);

        Assert.Equal(UsbHeadsetCliRunner.StateDoneErr, res.State);
        Assert.Contains("Could not verify", res.Headline);
        Assert.Equal(3, listCalls);
    }
}
