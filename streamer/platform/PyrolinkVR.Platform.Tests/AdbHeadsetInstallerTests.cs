using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public sealed class AdbHeadsetInstallerTests
{
    [Fact]
    public void ParseAdbDevicesLongOutput_HandlesReadyUnauthorizedAndOfflineHeadsets()
    {
        const string stdout = """
            List of devices attached
            2G0YC1ZG890123         device usb:1-4 product:eureka model:Quest_3 device:eureka transport_id:2
            PFDMR000998877         unauthorized usb:1-6 transport_id:3
            OLDDEV001              offline transport_id:4
            """;

        var devices = AdbHeadsetInstaller.ParseAdbDevicesLongOutput(stdout);
        Assert.Equal(3, devices.Count);

        Assert.Equal("2G0YC1ZG890123", devices[0].Serial);
        Assert.Equal("Quest_3", devices[0].Model);
        Assert.Equal("Quest 3", devices[0].DisplayName);
        Assert.Equal(UsbDeviceAuthState.Ready, devices[0].AuthState);

        Assert.Equal("PFDMR000998877", devices[1].Serial);
        Assert.Equal(UsbDeviceAuthState.Unauthorized, devices[1].AuthState);

        Assert.Equal("OLDDEV001", devices[2].Serial);
        Assert.Equal(UsbDeviceAuthState.Offline, devices[2].AuthState);
    }

    [Fact]
    public void ParseDumpsysPackageVersion_ExtractsVersionNameAndCode()
    {
        const string installedOut = """
            Packages:
              Package [com.pyrolinkvr.client] (a1b2c3):
                versionCode=121 minSdk=29 targetSdk=32
                versionName=0.121
            """;

        var (installed, name, code) = AdbHeadsetInstaller.ParseDumpsysPackageVersion(installedOut);
        Assert.True(installed);
        Assert.Equal("0.121", name);
        Assert.Equal(121, code);

        var missing = AdbHeadsetInstaller.ParseDumpsysPackageVersion("Unable to find package: com.pyrolinkvr.client");
        Assert.False(missing.Installed);
        Assert.Null(missing.VersionName);
        Assert.Equal(0, missing.VersionCode);
    }

    [Fact]
    public void NeedsInstallOrUpdate_ComparesInstalledVersionAgainstHostVersion()
    {
        var target = new Version(0, 121, 0, 0);

        var missing = new UsbHeadsetDevice("S1", "Quest_3", UsbDeviceAuthState.Ready, false, null, 0);
        Assert.True(AdbHeadsetInstaller.NeedsInstallOrUpdate(missing, target));

        var older = new UsbHeadsetDevice("S1", "Quest_3", UsbDeviceAuthState.Ready, true, "0.120", 120);
        Assert.True(AdbHeadsetInstaller.NeedsInstallOrUpdate(older, target));

        var current = new UsbHeadsetDevice("S1", "Quest_3", UsbDeviceAuthState.Ready, true, "0.121", 121);
        Assert.False(AdbHeadsetInstaller.NeedsInstallOrUpdate(current, target));

        var unauth = new UsbHeadsetDevice("S1", "Quest_3", UsbDeviceAuthState.Unauthorized, false, null, 0);
        Assert.False(AdbHeadsetInstaller.NeedsInstallOrUpdate(unauth, target));

        var steamFrame = new UsbHeadsetDevice("SF1", "Steam_Frame", UsbDeviceAuthState.Ready, false, null, 0, UsbDevicePlatform.SteamFrameLinux);
        Assert.False(AdbHeadsetInstaller.NeedsInstallOrUpdate(steamFrame, target));

        var linuxDev = new UsbHeadsetDevice("LNX1", "Linux_Box", UsbDeviceAuthState.Ready, false, null, 0, UsbDevicePlatform.NonAndroidLinux);
        Assert.False(AdbHeadsetInstaller.NeedsInstallOrUpdate(linuxDev, target));
    }

    [Fact]
    public void ClassifyDevicePlatform_DistinguishesAndroidSteamFrameAndLinux()
    {
        const string androidProbe = "32\n---PYROLINK-OS---\n";
        Assert.Equal(UsbDevicePlatform.Android, AdbHeadsetInstaller.ClassifyDevicePlatform(androidProbe, "Quest_3"));

        const string steamFrameProbe = "\n---PYROLINK-OS---\nNAME=\"SteamOS\"\nID=steamos\nVARIANT_ID=frame\n";
        Assert.Equal(UsbDevicePlatform.SteamFrameLinux, AdbHeadsetInstaller.ClassifyDevicePlatform(steamFrameProbe, "Steam_Frame"));

        const string genericLinuxProbe = "\n---PYROLINK-OS---\nNAME=\"Ubuntu\"\nID=ubuntu\n";
        Assert.Equal(UsbDevicePlatform.NonAndroidLinux, AdbHeadsetInstaller.ClassifyDevicePlatform(genericLinuxProbe, "DevBoard"));

        Assert.Equal(UsbDevicePlatform.Unknown, AdbHeadsetInstaller.ClassifyDevicePlatform(string.Empty, null));
    }

    [Fact]
    public void TryFindLocalApk_PrefersExactVersionMatchInBundledOrUpdatesDirectory()
    {
        var temp = Path.Combine(Path.GetTempPath(), "PyrolinkVR_ApkFind_" + Guid.NewGuid().ToString("N"));
        var baseDir = Path.Combine(temp, "app");
        var clientDir = Path.Combine(baseDir, "client");
        var updatesDir = Path.Combine(temp, "updates");
        Directory.CreateDirectory(clientDir);
        Directory.CreateDirectory(updatesDir);

        try
        {
            var oldApk = Path.Combine(clientDir, "pyrolinkvr-0.120-android.apk");
            var exactApk = Path.Combine(updatesDir, "pyrolinkvr-0.121-android.apk");
            File.WriteAllBytes(oldApk, [1, 2, 3]);
            File.WriteAllBytes(exactApk, [4, 5, 6]);

            var found = AdbHeadsetInstaller.TryFindLocalApk(baseDir, updatesDir, preferredVersion: "0.121");
            Assert.Equal(exactApk, found);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void TryFindLocalApk_RejectsStaleOlderOrUnversionedApk_WhenPreferredVersionIsSpecified()
    {
        var temp = Path.Combine(Path.GetTempPath(), "PyrolinkVR_ApkStale_" + Guid.NewGuid().ToString("N"));
        var baseDir = Path.Combine(temp, "app");
        var clientDir = Path.Combine(baseDir, "client");
        var updatesDir = Path.Combine(temp, "updates");
        Directory.CreateDirectory(clientDir);
        Directory.CreateDirectory(updatesDir);

        try
        {
            var staleBundled = Path.Combine(clientDir, "pyrolinkvr-0.121-android.apk");
            var unversionedBundled = Path.Combine(clientDir, "pyrolinkvr-client.apk");
            File.WriteAllBytes(staleBundled, [1, 2, 3]);
            File.WriteAllBytes(unversionedBundled, [4, 5, 6]);

            // Must return null for 0.122 so caller downloads the verified 0.122 APK from GitHub.
            Assert.Null(AdbHeadsetInstaller.TryFindLocalApk(baseDir, updatesDir, preferredVersion: "0.122"));

            // Without a preferredVersion constraint, dev fallback still finds the local APK.
            Assert.NotNull(AdbHeadsetInstaller.TryFindLocalApk(baseDir, updatesDir, preferredVersion: null));

            // A newer versioned APK (>= preferredVersion) is accepted.
            var newerBundled = Path.Combine(clientDir, "pyrolinkvr-0.123-android.apk");
            File.WriteAllBytes(newerBundled, [7, 8, 9]);
            Assert.Equal(newerBundled, AdbHeadsetInstaller.TryFindLocalApk(baseDir, updatesDir, preferredVersion: "0.122"));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
