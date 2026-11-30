using System.Collections.Generic;
using PyrolinkVR.Codec;
using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

[Collection(NativeCodecCollection.Name)]
public sealed class LinuxZeroCopyE2ETests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _o;

    public LinuxZeroCopyE2ETests(Xunit.Abstractions.ITestOutputHelper o) => _o = o;

    [Fact]
    public void Driver_opaque_fd_targets_import_into_vulkan_and_preserve_pixels_when_enabled()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("PYROLINKVR_TEST_DRIVER_E2E") != "1")
            return;

        using var vr = VrFrameCapture.TryOpen(out var reason);
        Assert.True(vr is not null, $"VrFrameCapture.TryOpen failed: {reason}");
        Assert.True(vr!.TryEnableLinuxZeroCopy(true), "TryEnableLinuxZeroCopy(true) should connect over SCM_RIGHTS");

        if (NativeCodecSkip.NoGpu(_o)) return;

        using var device = CodecDevice.CreateForGpuEncoding();
        Assert.True(device.SupportsGpuEncoding, "CodecDevice.CreateForGpuEncoding must expose Vulkan GpuContext");

        using var semFence = vr.LinuxSemaphoreFd >= 0
            ? device.TryImportOpaqueFdSemaphore(vr.LinuxSemaphoreFd)
            : null;
        if (vr.LinuxSemaphoreFd >= 0)
            Assert.NotNull(semFence);

        var slotCanvases = new GpuCanvas?[3];
        var seenSlots = new HashSet<int>();
        byte[]? lastReadback = null;
        var w = 0;
        var h = 0;

        try
        {
            for (var attempt = 0; attempt < 120 && (seenSlots.Count < 3 || attempt < 12); attempt++)
            {
                using var frame = vr.TryCapture(100);
                if (frame is null || !vr.LastIsZeroCopy || frame.ExternalFd is not { Fd: >= 0 } extFd)
                    continue;

                var slot = vr.LastZeroCopySlot;
                Assert.InRange(slot, 0, slotCanvases.Length - 1);
                w = frame.Width;
                h = frame.Height;

                if (slotCanvases[slot] is null)
                {
                    slotCanvases[slot] = GpuCanvas.ImportLinuxFdTexture(
                        device,
                        frame.Width,
                        frame.Height,
                        extFd.Fd,
                        extFd.IsDmaBuf,
                        extFd.DrmModifier,
                        extFd.Offset,
                        extFd.RowPitch,
                        extFd.IsRgbOrder,
                        extFd.SourceIsSrgb,
                        acquireFence: semFence,
                        acquireFenceValue: vr.LastFenceValue);
                }

                seenSlots.Add(slot);
                lastReadback = slotCanvases[slot]!.LumaPlane.ReadBack();

                if (seenSlots.Count >= 3 && attempt >= 6)
                {
                    // Also exercise scaled GPU encode when hardware subgroup features are present;
                    // software Vulkan implementations (e.g. llvmpipe) may return ErrorGeneric here.
                    try
                    {
                        using var enc = CodecEncoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
                        var encoded = enc.EncodeGpuView(
                            slotCanvases[slot]!,
                            0, 0, 128_000, 1368,
                            sourceWidth: w, sourceHeight: h,
                            acquireFence: semFence,
                            acquireFenceValue: vr.LastFenceValue);
                        Assert.True(encoded.TotalBytes > 0);
                    }
                    catch (PyrowaveException ex) when (ex.Result == PyrowaveResult.ErrorGeneric)
                    {
                        // Acceptable only when the Vulkan ICD lacks required hardware subgroup features.
                    }
                    break;
                }
            }

            Assert.True(seenSlots.Count >= 2, $"Expected multiple swapchain slots imported, saw {seenSlots.Count}");
            Assert.NotNull(lastReadback);

            // Driver harness clears left eye red (0.8, 0.1, 0.05) and right eye blue (0.05, 0.2, 0.85) in BGRA.
            var midY = h / 2;
            var leftIdx = (midY * w + w / 4) * 4;
            var rightIdx = (midY * w + (w * 3) / 4) * 4;
            Assert.True(lastReadback![leftIdx + 2] >= 180 && lastReadback[leftIdx + 0] <= 40,
                $"Left eye BGRA mismatch after OPAQUE_FD import: ({lastReadback[leftIdx]}, {lastReadback[leftIdx + 1]}, {lastReadback[leftIdx + 2]}, {lastReadback[leftIdx + 3]})");
            Assert.True(lastReadback[rightIdx + 0] >= 180 && lastReadback[rightIdx + 2] <= 40,
                $"Right eye BGRA mismatch after OPAQUE_FD import: ({lastReadback[rightIdx]}, {lastReadback[rightIdx + 1]}, {lastReadback[rightIdx + 2]}, {lastReadback[rightIdx + 3]})");
        }
        finally
        {
            foreach (var c in slotCanvases)
                c?.Dispose();
        }
    }
}
