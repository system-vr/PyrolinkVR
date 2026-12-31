using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public sealed class LinuxPlatformTests
{
    [Theory]
    [InlineData("docker0", true)]
    [InlineData("veth8a91b2", true)]
    [InlineData("br-1234abcd", true)]
    [InlineData("virbr0", true)]
    [InlineData("cni0", true)]
    [InlineData("eth0", false)]
    [InlineData("wlan0", false)]
    [InlineData("enp4s0", false)]
    public void DiscoverySocket_filters_virtual_bridge_interfaces_only(string name, bool expectedVirtual)
    {
        Assert.Equal(expectedVirtual, DiscoverySocket.IsVirtualInterfaceName(name));
    }

    [Theory]
    [InlineData(1920, 1080, 7680, 1920u * 1080u * 4u, true)]
    [InlineData(1920, 1080, 8192, 1079u * 8192u + 7680u, true)]
    [InlineData(1920, 1080, 7680, 1920u * 1080u * 4u - 1u, false)]
    [InlineData(1920, 1080, 4096, 1920u * 1080u * 4u, false)]
    [InlineData(1, 1080, 4, 4320u, false)]
    [InlineData(640, 480, 2560, 0u, false)]
    public void PortalScreenCapture_HasValidFrameBounds_rejects_truncated_buffers(
        int width, int height, int stride, uint chunkSize, bool expectedValid)
    {
        Assert.Equal(expectedValid, PortalScreenCapture.HasValidFrameBounds(width, height, stride, chunkSize));
    }

    [Fact]
    public void InstallSettings_LinuxConfig_round_trips_mode_preserving_other_keys()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pvr-cfg-{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "install.json");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, """{"InstallDir": "/opt/pyrolinkvr", "Version": "0.88"}""");

            Assert.Null(InstallSettings.WriteLinuxConfig("window", path));
            Assert.Equal("window", InstallSettings.ReadJsonProperty(path, "Mode"));
            Assert.Equal("/opt/pyrolinkvr", InstallSettings.ReadJsonProperty(path, "InstallDir"));

            Assert.Null(InstallSettings.WriteLinuxConfig("tray", path));
            Assert.Equal("tray", InstallSettings.ReadJsonProperty(path, "Mode"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LinuxCaptureBackends_report_a_reason_instead_of_throwing_when_unavailable()
    {
        var x11 = X11ScreenCapture.TryCreate(out var x11Reason);
        if (x11 is not null)
        {
            using (x11)
            {
                Assert.True(x11.Width >= 2);
                Assert.True(x11.Height >= 2);
                Assert.Equal(0, x11.Width & 1);
                Assert.Equal(0, x11.Height & 1);
            }
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(x11Reason));
        }

        var portal = PortalScreenCapture.TryCreate(out var portalReason, timeoutMs: 500);
        if (portal is not null)
        {
            using (portal)
            {
                Assert.True(portal.Width >= 2);
                Assert.True(portal.Height >= 2);
            }
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(portalReason));
        }
    }

    [Fact]
    public void Wayland_session_never_falls_back_to_X11_when_portal_fails()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var origWayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        var origDbus = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        try
        {
            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", "wayland-test-0");
            Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", null);
            var selection = ScreenCaptureFactory.CreateDesktop();
            using (selection.Capture)
            {
                Assert.IsNotType<X11ScreenCapture>(selection.Capture);
                Assert.IsType<TestPatternCapture>(selection.Capture);
                Assert.Contains("Wayland desktop capture unavailable", selection.Note);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", origWayland);
            Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", origDbus);
        }
    }

    [Fact]
    public void PortalScreenCapture_captures_live_pipewire_stream_when_enabled()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("PYROLINKVR_TEST_PORTAL_E2E") != "1")
            return;

        using var capture = PortalScreenCapture.TryCreate(out var reason, timeoutMs: 10000);
        Assert.True(capture is not null, $"PortalScreenCapture.TryCreate failed: {reason}");
        Assert.Equal(640, capture!.Width);
        Assert.Equal(480, capture.Height);

        CapturedFrame? frame = null;
        for (var attempt = 0; attempt < 20 && frame is null; attempt++)
            frame = capture.TryCapture(200);

        Assert.NotNull(frame);
        using (frame!)
        {
            Assert.NotNull(frame.Codec);
            Assert.True(frame.Codec!.Length >= 640 * 480 * 4);
            var mid = ((480 / 2) * 640 + (640 / 2)) * 4;
            Assert.Equal(33, frame.Codec[mid + 0]);
            Assert.Equal(144, frame.Codec[mid + 1]);
            Assert.Equal(222, frame.Codec[mid + 2]);
        }
    }

    [Fact]
    public void VrFrameCapture_reads_live_linux_driver_channel_when_enabled()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("PYROLINKVR_TEST_DRIVER_E2E") != "1")
            return;

        using var vr = VrFrameCapture.TryOpen(out var reason);
        Assert.True(vr is not null, $"VrFrameCapture.TryOpen failed: {reason}");
        Assert.True(vr!.Width >= 640);
        Assert.True(vr.Height >= 480);

        Assert.True(vr.TryEnableLinuxZeroCopy(true), "TryEnableLinuxZeroCopy(true) should connect over SCM_RIGHTS socket");

        CapturedFrame? frame = null;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var next = vr.TryCapture(100);
            if (next is not null)
            {
                if (vr.LastIsZeroCopy)
                {
                    frame = next;
                    break;
                }
                next.Dispose();
            }
        }
        Assert.NotNull(frame);
        using (frame!)
        {
            Assert.True(vr.LastIsZeroCopy, "Expected zero-copy Linux FD frame from driver");
            Assert.True(frame.ExternalFd is { Fd: >= 0 }, "Expected valid zero-copy external FD");
        }
    }
}
