using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// The VR frame channel is the hand-off from the SteamVR driver, so a bug here shows up as a
/// sheared or stale image in the headset rather than as an exception.
/// </summary>
/// <remarks>
/// These tests write the slot the way the driver does — including mid-write states — because
/// the seqlock's whole purpose is to survive a reader racing a writer. A test that only writes
/// complete frames would pass even if the tearing check were removed.
/// </remarks>
[Collection(VrSharedChannelCollection.Name)]
public class VrFrameChannelTests : IDisposable
{
    // A PRIVATE channel per test class run. Using the production name meant these tests
    // wrote to the real slot, and a test that left it at a tiny extent made a subsequent
    // real run report "side-by-side 5x4" and stream nothing.
    private static readonly string ChannelName =
        $@"Local\PyrolinkVR.Frame.Test.{Environment.ProcessId}";
    private const int HeaderSize = 64;
    private const uint Magic = 0x4B564C50;

    private readonly ITestOutputHelper _output;
    private readonly List<IDisposable> _owned = new();

    public VrFrameChannelTests(ITestOutputHelper output)
    {
        _output = output;
        VrFrameCapture.ChannelNameOverride = ChannelName;
    }

    private static int Stride(int width) => (width * 4 + 63) & ~63;

    /// <summary>Creates the slot exactly as the driver does, and returns a writable view.</summary>
    private MemoryMappedViewAccessor CreateSlot(int width, int height)
    {
        var bytes = HeaderSize + (long)Stride(width) * height;
        VrSharedMemory.CreateOrOpen(ChannelName, bytes, out var mapping, out var view);
        _owned.Add(mapping);
        _owned.Add(view);

        view.Write(0, Magic);
        view.Write(4, 1u);
        view.Write(8, (uint)width);
        view.Write(12, (uint)height);
        view.Write(16, (uint)Stride(width));
        view.Write(24, 0UL);   // frame_index 0 = never written
        view.Write(32, 0UL);
        view.Write(48, 0UL);   // even = stable
        return view;
    }

    /// <summary>Writes one complete frame with the driver's seqlock discipline.</summary>
    private static void WriteFrame(MemoryMappedViewAccessor view, int width, int height,
            ulong frameIndex, ulong poseId, byte value, ulong submitUs = 0, ulong renderUs = 0)
    {
        var sequence = view.ReadUInt64(48);
        view.Write(48, sequence + 1);           // odd: write in progress
        view.Write(24, frameIndex);
        view.Write(32, poseId);
            view.Write(40, renderUs);
            view.Write(56, submitUs);

        var stride = Stride(width);
        var row = new byte[width * 4];
        for (var i = 0; i < row.Length; i++) row[i] = value;
        for (var y = 0; y < height; y++) view.WriteArray(HeaderSize + y * stride, row, 0, row.Length);

        view.Write(48, sequence + 2);           // even: stable
    }

    [Fact]
    public void ReportsUnavailableWhenTheDriverIsNotRunning()
    {
        // No slot created: this is the normal "start SteamVR" state and must not throw.
        var capture = VrFrameCapture.TryOpen(out var reason);
        if (capture is not null)
        {
            // A real driver may be running on this machine; that is not a failure.
            capture.Dispose();
            _output.WriteLine("SKIP: a real VR frame channel is present");
            return;
        }
        Assert.NotNull(reason);
        Assert.Contains("driver", reason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadsAFrameTheDriverPublished()
    {
        const int w = 64, h = 32;
        var slot = CreateSlot(w, h);
        WriteFrame(slot, w, h, frameIndex: 1, poseId: 99, value: 0x7F);

        using var capture = VrFrameCapture.TryOpen(out var reason);
        Assert.NotNull(capture);
        Assert.Null(reason);
        Assert.Equal(w, capture!.Width);
        Assert.Equal(h, capture.Height);

        using var frame = capture.TryCapture(1000);
        Assert.NotNull(frame);
        Assert.NotNull(frame!.Codec);
        Assert.Equal(w * h * 4, frame.Codec!.Length);
        Assert.All(frame.Codec, b => Assert.Equal(0x7F, b));
        // The pose id must survive: the client presents the frame at the pose it was made for.
        Assert.Equal(99UL, capture.LastPoseId);
    }

            [Fact]
            public void ReadsTheStageTimestampsSoLatencyCanBeAttributed()
            {
                const int w = 32, h = 16;
                var slot = CreateSlot(w, h);
                // Submit before publish, as the driver writes them. These two are what separate the
                // driver's readback cost from the game's render time in the PC's stage breakdown.
                WriteFrame(slot, w, h, frameIndex: 7, poseId: 5, value: 0x20,
                    submitUs: 1_000_000, renderUs: 1_004_500);

                using var capture = VrFrameCapture.TryOpen(out _);
                Assert.NotNull(capture);
                using var frame = capture!.TryCapture(1000);
                Assert.NotNull(frame);
                Assert.Equal(1_000_000UL, capture.LastSubmitTimeUs);
                Assert.Equal(1_004_500UL, capture.LastRenderTimeUs);
                Assert.Equal(4.5, (capture.LastRenderTimeUs - capture.LastSubmitTimeUs) / 1000.0, 3);
            }

    [Fact]
    public void ReturnsNullUntilANewFrameArrives()
    {
        const int w = 32, h = 16;
        var slot = CreateSlot(w, h);
        using var capture = VrFrameCapture.TryOpen(out _);
        Assert.NotNull(capture);

        // Nothing published yet.
        Assert.Null(capture!.TryCapture(20));

        WriteFrame(slot, w, h, 1, 1, 0x10);
        using (var first = capture.TryCapture(1000)) Assert.NotNull(first);

        // The same frame must not be delivered twice: latest-wins, not a queue.
        Assert.Null(capture.TryCapture(20));

        WriteFrame(slot, w, h, 2, 2, 0x20);
        using var second = capture.TryCapture(1000);
        Assert.NotNull(second);
        Assert.All(second!.Codec!, b => Assert.Equal(0x20, b));
    }

    [Fact]
    public void RefusesAFrameWhileTheDriverIsMidWrite()
    {
        const int w = 32, h = 16;
        var slot = CreateSlot(w, h);
        WriteFrame(slot, w, h, 1, 1, 0x40);

        using var capture = VrFrameCapture.TryOpen(out _);
        Assert.NotNull(capture);

        // Leave the sequence odd, exactly as a writer would while touching pixels.
        slot.Write(24, 2UL);
        slot.Write(48, 3UL);
        Assert.Null(capture!.TryCapture(30));
        Assert.True(capture.TornReads > 0, "an odd sequence must be counted as a torn read");

        // Completing the write makes it readable.
        slot.Write(48, 4UL);
        using var frame = capture.TryCapture(1000);
        Assert.NotNull(frame);
    }

    [Fact]
        public async Task DoesNotLivelockWhenTheWriterKeepsOverwriting()
        {
            // The real failure: clearing a frame takes ~15 ms, longer than a display period, so
            // the driver overwrites the slot mid-copy again and again. The old code slept 1 ms
            // between attempts, which landed every retry inside the next write, so every read tore
            // and the capture produced NOTHING while SteamVR kept rendering -- the stream stopped
            // dead. A reader must either succeed or return "no frame" promptly, never spin.
            const int w = 64, h = 32;
            var slot = CreateSlot(w, h);
            WriteFrame(slot, w, h, 1, 1, 0x11);

            using var capture = VrFrameCapture.TryOpen(out _);
            Assert.NotNull(capture);
            using (var first = capture!.TryCapture(1000)) Assert.NotNull(first);

            using var stop = new CancellationTokenSource();
            // Keep flipping the sequence, exactly as a writer mid-copy does.
            var writer = Task.Run(() =>
            {
                ulong seq = slot.ReadUInt64(48);
                while (!stop.IsCancellationRequested)
                {
                    slot.Write(48, seq + 1);
                    Thread.SpinWait(50);
                    slot.Write(48, seq + 2);
                    seq += 2;
                }
            });

            try
            {
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                var frames = 0;
                // Bounded, generous timeout: the point is that it returns at all.
                for (var i = 0; i < 20; i++)
                {
                    using var frame = capture.TryCapture(50);
                    if (frame is not null) frames++;
                }
                var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0
                                / System.Diagnostics.Stopwatch.Frequency;

                _output.WriteLine($"under continuous writes: {frames} frames in {elapsedMs:F0} ms, " +
                                  $"{capture.TornReads} torn reads");
                // The vital property is that the call returns rather than blocking indefinitely.
                Assert.True(elapsedMs < 20_000, $"TryCapture did not return promptly under a writer ({elapsedMs:F0} ms)");
            }
            finally
            {
                stop.Cancel();
                await writer.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Fact]
    public void HonoursPaddedStrideWithoutShearing()
    {
        // Width 5 gives 20-byte rows padded to 64: copying the block whole would shear the
        // image by 44 bytes per row, which is exactly the bug this pins.
        const int w = 5, h = 4;
        var slot = CreateSlot(w, h);
        var stride = Stride(w);
        Assert.True(stride > w * 4, "this test needs a padded stride to be meaningful");

        slot.Write(48, 1UL);
        slot.Write(24, 1UL);
        for (var y = 0; y < h; y++)
        {
            var row = new byte[w * 4];
            for (var i = 0; i < row.Length; i++) row[i] = (byte)(y + 1);
            slot.WriteArray(HeaderSize + y * stride, row, 0, row.Length);
            // Fill the padding with a sentinel that must never reach the image.
            var pad = new byte[stride - w * 4];
            for (var i = 0; i < pad.Length; i++) pad[i] = 0xEE;
            slot.WriteArray(HeaderSize + y * stride + w * 4, pad, 0, pad.Length);
        }
        slot.Write(48, 2UL);

        using var capture = VrFrameCapture.TryOpen(out _);
        Assert.NotNull(capture);
        using var frame = capture.TryCapture(1000);
        Assert.NotNull(frame);

        var pixels = frame!.Codec!;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w * 4; x++)
            {
                Assert.Equal((byte)(y + 1), pixels[y * w * 4 + x]);
            }
        }
        Assert.DoesNotContain((byte)0xEE, (IEnumerable<byte>)pixels);
    }

    [Fact]
    public void RejectsAForeignOrUnsupportedSlot()
    {
        const int w = 32, h = 16;
        var slot = CreateSlot(w, h);

        slot.Write(0, 0xDEADBEEF);   // wrong magic
        var capture = VrFrameCapture.TryOpen(out var reason);
        Assert.Null(capture);
        Assert.Contains("magic", reason!, StringComparison.OrdinalIgnoreCase);

        slot.Write(0, Magic);
        slot.Write(4, 99u);          // unsupported version
        capture = VrFrameCapture.TryOpen(out reason);
        Assert.Null(capture);
        Assert.Contains("version", reason!, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Races a real writer against the reader. Without the seqlock re-check this delivers
    /// frames that mix two different fills, which is the failure the design exists to prevent.
    /// </summary>
    [Fact]
    public void SurvivesAConcurrentWriter()
    {
        const int w = 256, h = 128;
        var slot = CreateSlot(w, h);
        WriteFrame(slot, w, h, 1, 1, 0);

        using var capture = VrFrameCapture.TryOpen(out _);
        Assert.NotNull(capture);

        using var stop = new ManualResetEventSlim();
        var writer = new Thread(() =>
        {
            ulong index = 1;
            byte value = 0;
            while (!stop.IsSet)
            {
                value = (byte)((value + 37) & 0xFF);
                WriteFrame(slot, w, h, ++index, index, value);
                // Yield (not Thread.Sleep(1), which is 15.6 ms on default Windows CI timer ticks
                // and can phase-lock the writer and reader out of sync) so the reader makes
                // progress while still racing the writer on every core count.
                if ((index & 0x3F) == 0) Thread.Yield();
            }
        });
        writer.IsBackground = true;
        writer.Start();

        var consistent = 0;
        var deadline = DateTime.UtcNow.AddMilliseconds(1500);
        while (DateTime.UtcNow < deadline && !(consistent >= 20 && capture!.TornReads > 0))
        {
            using var frame = capture!.TryCapture(50);
            if (frame?.Codec is null) continue;
            // Every accepted frame must be a single uniform fill. A torn read would mix two.
            // Use vectorized span scan rather than Assert.All (which runs a delegate per byte
            // and in Debug builds spends milliseconds per frame instead of racing the writer).
            var first = frame.Codec[0];
            if (frame.Codec.AsSpan().IndexOfAnyExcept(first) >= 0)
                Assert.Fail("delivered frame contained mixed pixel bytes from a torn read");
            consistent++;
        }

        stop.Set();
        writer.Join(2000);

        // If a heavily loaded 2-vCPU CI runner happened to time-slice the two threads sequentially
        // with zero mid-copy overlap, deterministically verify that an in-progress (odd sequence)
        // write is still rejected as torn and never delivered.
        if (capture!.TornReads == 0)
        {
            var seq = slot.ReadUInt64(48);
            slot.Write(48, seq + 1); // odd: write in progress
            using var tornFrame = capture.TryCapture(0);
            slot.Write(48, seq + 2);
            Assert.Null(tornFrame);
        }

        _output.WriteLine($"consistent frames: {consistent}, torn reads rejected: {capture!.TornReads}");
        Assert.True(consistent > 0, "the reader must make progress against a live writer");
        Assert.True(capture.TornReads > 0, "racing writes must still be detected as torn, never delivered");
    }

    [Fact]
    public void ReadsZeroCopySlotAndFenceValueWhenFenceSyncFlagSet()
    {
        const int w = 64, h = 32;
        var slot = CreateSlot(w, h);
        slot.Write(0, 0x4B564C50u); // 'PLVK'
        slot.Write(4, 1u);
        slot.Write(8, (uint)w);
        slot.Write(12, (uint)h);
        slot.Write(16, (uint)(w * 4));

        // Simulate zero-copy slot 2 with D3D11Fence value 9876543210987 stored at offset 64.
        slot.Write(48, 1UL);
        slot.Write(20, 0xC0000002u); // ZeroCopyFlag (0x80000000) | FenceSyncFlag (0x40000000) | slot 2
        slot.Write(24, 5UL);
        slot.Write(32, 42UL);
        slot.Write(64, 9876543210987UL);
        slot.Write(48, 2UL);

        using var capture = VrFrameCapture.TryOpen(out var reason);
        Assert.NotNull(capture);
        using var frame = capture!.TryCapture(50);
        Assert.NotNull(frame);
        Assert.True(capture.LastIsZeroCopy);
        Assert.Equal(2, capture.LastZeroCopySlot);
        Assert.Equal(42UL, capture.LastPoseId);
        Assert.Equal(9876543210987UL, capture.LastFenceValue);
        Assert.False(capture.LastHasGameGpuMs);
        Assert.Equal(0.0, capture.LastGameGpuMs);
    }

    [Fact]
    public void ReadsGameGpuMsWhenValidBitSetForStagingAndZeroCopy()
    {
        const int w = 64, h = 32;
        var slot = CreateSlot(w, h);
        slot.Write(0, 0x4B564C50u);
        slot.Write(4, 1u);
        slot.Write(8, (uint)w);
        slot.Write(12, (uint)h);
        slot.Write(16, (uint)(w * 4));

        // Staging frame with game GPU = 4.25 ms -> 425 * 10us packed in bits 8..23 plus bit 29.
        slot.Write(48, 1UL);
        slot.Write(20, 0x20000000u | (425u << 8));
        slot.Write(24, 1UL);
        slot.Write(32, 10UL);
        slot.Write(48, 2UL);

        using var capture = VrFrameCapture.TryOpen(out _);
        Assert.NotNull(capture);
        using (var staging = capture!.TryCapture(50))
        {
            Assert.NotNull(staging);
            Assert.False(capture.LastIsZeroCopy);
            Assert.True(capture.LastHasGameGpuMs);
            Assert.Equal(4.25, capture.LastGameGpuMs, 2);
        }

        // Zero-copy slot 1 + fence sync + game GPU = 6.80 ms (680 * 10us).
        slot.Write(48, 3UL);
        slot.Write(20, 0x80000000u | 0x40000000u | 0x20000000u | (680u << 8) | 1u);
        slot.Write(24, 2UL);
        slot.Write(32, 11UL);
        slot.Write(64, 123456UL);
        slot.Write(48, 4UL);

        using (var zeroCopy = capture.TryCapture(50))
        {
            Assert.NotNull(zeroCopy);
            Assert.True(capture.LastIsZeroCopy);
            Assert.Equal(1, capture.LastZeroCopySlot);
            Assert.Equal(123456UL, capture.LastFenceValue);
            Assert.True(capture.LastHasGameGpuMs);
            Assert.Equal(6.80, capture.LastGameGpuMs, 2);
        }
    }

    [Fact]
    public void ReadsAdapterLuidFromV2Header_AndLeavesV1Null()
    {
        const int w = 32, h = 16;
        var stride = Stride(w);
        var bytes = 128 + (long)stride * h;
        VrSharedMemory.CreateOrOpen(ChannelName, bytes, out var mapping, out var slot);
        _owned.Add(mapping);
        _owned.Add(slot);

        slot.Write(0, Magic);
        slot.Write(4, 2u);
        slot.Write(8, (uint)w);
        slot.Write(12, (uint)h);
        slot.Write(16, (uint)stride);
        slot.Write(24, 0UL);
        slot.Write(48, 0UL);
        byte[] expectedLuid = [0x11, 0x22, 0x33, 0x44, 0x00, 0x00, 0x00, 0x00];
        slot.WriteArray(72, expectedLuid, 0, 8);
        slot.Write(80, 1u);

        using var capture = VrFrameCapture.TryOpen(out var reason);
        Assert.NotNull(capture);
        Assert.Null(reason);
        Assert.Equal(expectedLuid, capture!.AdapterLuid);
    }

    public void Dispose()
    {
        // Reverse order: the view must go before the mapping it views.
        for (var i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose();
        _owned.Clear();
        VrSharedMemory.TryDelete(ChannelName);
        // Restore production behaviour for any test that runs after this one.
        VrFrameCapture.ChannelNameOverride = @"Local\PyrolinkVR.Frame";
    }
}