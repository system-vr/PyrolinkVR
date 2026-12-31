using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// The platform-neutral seams that let the encode pipeline be compiled for Linux.
/// </summary>
/// <remarks>
/// These assert the contract the pipeline relies on, not the Windows implementation: the point
/// of each seam is that a non-Windows build gets a null or a default rather than a
/// <see cref="PlatformNotSupportedException"/> at the first frame.
/// </remarks>
public class PlatformSeamTests
{
    [Fact]
    public void TestPattern_reports_no_blit_or_readback_cost()
    {
        using var capture = new TestPatternCapture(64, 32);
        IScreenCapture seam = capture;

        // The defaults on IScreenCapture are what a backend with no copy stage inherits. If they
        // ever became abstract, every backend would have to invent a number for a stage it does
        // not have, and the stage log would show a fake cost.
        Assert.Equal(0, seam.BlitMs);
        Assert.Equal(0, seam.ReadbackMs);
    }

    [Fact]
    public void Desktop_selection_is_never_null_and_always_even_sized()
    {
        var selection = ScreenCaptureFactory.CreateDesktop();
        using var capture = selection.Capture;

        Assert.NotNull(capture);
        Assert.True(selection.Width > 0);
        Assert.True(selection.Height > 0);
        Assert.Equal(0, selection.Width & 1);
        Assert.Equal(0, selection.Height & 1);
    }

    [Fact]
    public void TryCreateVr_reports_a_reason_instead_of_throwing_when_unavailable()
    {
        // On Windows this returns null only when SteamVR is not publishing, which is the normal
        // state on a build machine; on Linux it is always null. Either way the contract is the
        // same: a reason, never an exception, because "start SteamVR" is not an error.
        var vr = ScreenCaptureFactory.TryCreateVr(out var reason);

        if (vr is null)
        {
            Assert.False(string.IsNullOrWhiteSpace(reason));
        }
        else
        {
            using (vr)
            {
                Assert.True(vr.Width > 0);
                Assert.True(vr.Height > 0);
            }
        }
    }

    [Fact]
    public void Zero_copy_names_are_available_without_touching_a_windows_only_type()
    {
        // The pipeline reads these before it has a capture, so they cannot live on
        // VrFrameCapture: naming that type is what CA1416 flags in shared code.
        Assert.Equal(@"Local\PyrolinkVR.Fence", VrZeroCopy.FenceHandleName);
        Assert.Equal(3, VrZeroCopy.TargetHandleNames.Length);
        Assert.All(VrZeroCopy.TargetHandleNames, n => Assert.StartsWith(@"Local\PyrolinkVR.Target", n));
    }

    [Fact]
    public void VrFrameCapture_agrees_with_the_shared_zero_copy_names()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Two copies of the same kernel object names would be a silent mismatch: the driver
        // would publish to one and the streamer would import the other.
        Assert.Equal(VrZeroCopy.FenceHandleName, VrFrameCapture.FenceHandleName);
        Assert.Equal(VrZeroCopy.TargetHandleNames, VrFrameCapture.TargetHandleNames);
    }

    [Fact]
    public void Publisher_factory_returns_instances_on_windows_and_linux()
    {
        var pose = VrPublisherFactory.CreatePose();
        var faceEye = VrPublisherFactory.CreateFaceEye();
        try
        {
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                Assert.NotNull(pose);
                Assert.NotNull(faceEye);
            }
            else
            {
                Assert.Null(pose);
                Assert.Null(faceEye);
            }
        }
        finally
        {
            pose?.Dispose();
            faceEye?.Dispose();
            VrSharedMemory.TryDelete(VrPosePublisher.ChannelName);
            VrSharedMemory.TryDelete(VrFaceEyePublisher.ChannelName);
        }
    }

    [Fact]
    public void FaceEye_publisher_writes_readable_seqlocked_packet()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return;

        try
        {
            using var pub = VrPublisherFactory.CreateFaceEye();
            Assert.NotNull(pub);
            pub!.PublishGazeOnly(42UL, 0f, 0.1f, 0f, 0.995f);
            Assert.Equal(1, pub.Published);

            Assert.True(VrSharedMemory.TryOpenExisting(
                VrFaceEyePublisher.ChannelName,
                VrFaceEyePublisher.ShmSize,
                writable: false,
                out var mapping,
                out var view,
                out _));
            using (mapping)
            using (view)
            {
                var seq = view!.ReadUInt64(0);
                Assert.True(seq > 0 && (seq & 1UL) == 0);
                Assert.Equal(VrFaceEyePublisher.Magic, view.ReadUInt32(16));
                Assert.Equal(VrFaceEyePublisher.Version, view.ReadUInt16(20));
                Assert.Equal(42UL, view.ReadUInt64(24));
            }
        }
        finally
        {
            VrSharedMemory.TryDelete(VrFaceEyePublisher.ChannelName);
        }
    }

    [Fact]
    public void VrSharedMemory_TryOpenExisting_rejects_zero_byte_and_undersized_linux_shm()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var channel = $"Local\\PyrolinkVR.Undersized.{Guid.NewGuid():N}";
        var shmPath = VrSharedMemory.LinuxShmPath(channel);
        try
        {
            // 0-byte file (creator raced between open and ftruncate).
            File.WriteAllBytes(shmPath, []);
            Assert.False(VrSharedMemory.TryOpenExisting(channel, 64, writable: false, out var m0, out var v0, out _));
            Assert.Null(m0);
            Assert.Null(v0);

            // Undersized file: must fail cleanly without expanding the file when opened writable.
            File.WriteAllBytes(shmPath, new byte[32]);
            Assert.False(VrSharedMemory.TryOpenExisting(channel, 64, writable: true, out var m1, out var v1, out _));
            Assert.Null(m1);
            Assert.Null(v1);
            Assert.Equal(32L, new FileInfo(shmPath).Length);
        }
        finally
        {
            VrSharedMemory.TryDelete(channel);
        }
    }
}
