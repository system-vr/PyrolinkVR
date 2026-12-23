using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Codec.Tests;

/// <summary>
/// Verifies the GPU-resident encode path against the CPU path on the same pixels.
/// </summary>
/// <remarks>
/// <para>
/// These tests exist because the GPU path is the production path and it is the one
/// place where a binding mistake can silently produce a plausible-looking bitstream
/// from the wrong memory. The CPU path is the reference: it is the path that has been
/// round-tripping real images since the binding was written, and upstream's own tests
/// cover it.
/// </para>
/// <para>
/// The comparison is on <em>decoded pixels</em>, never on bitstream bytes. Two encodes
/// of identical input differ byte-for-byte because the codec stamps a per-encoder
/// sequence counter into the stream — a fact that cost a debugging cycle already and
/// is pinned by <see cref="Sequential_encodes_of_identical_pixels_differ_in_bytes"/>.
/// </para>
/// </remarks>
[Collection(BenchmarkCollection.Name)]
public class GpuEncodeTests
{
    private readonly ITestOutputHelper _output;

    public GpuEncodeTests(ITestOutputHelper output) => _output = output;

    private const int Width = 256;
    private const int Height = 128;

    private static byte[] BuildLuma()
    {
        var luma = new byte[Width * Height];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                luma[y * Width + x] = Mirror(3 * x + 5 * y);
        return luma;
    }

    private static byte[] BuildInterleavedCbCr()
    {
        var cbcr = new byte[Width * Height / 2];
        for (var y = 0; y < Height / 2; y++)
            for (var x = 0; x < Width / 2; x++)
            {
                cbcr[(y * Width / 2 + x) * 2] = Mirror(7 * x + y * 3);
                cbcr[(y * Width / 2 + x) * 2 + 1] = Mirror(y * 5 + x * 7);
            }
        return cbcr;
    }

    private static byte Mirror(int v)
    {
        v &= 511;
        if (v > 255)
            v = 511 - v;
        return (byte)v;
    }

    private CodecDevice? CreateGpuDeviceOrLog()
    {
        if (!NativeCodecAvailability.IsAvailable)
        {
            _output.WriteLine($"SKIP: {NativeCodecAvailability.SkipMessage}");
            return null;
        }

        try
        {
            return CodecDevice.CreateForGpuEncoding();
        }
        catch (PyrowaveException ex) when (NativeCodecAvailability.IsHostDeviceFailure(ex.Result))
        {
            // Same host-side failures the availability probe tolerates: no ICD, another process
            // holding the GPU, a driver reset, or a transient out-of-memory while a parallel test
            // host is mid-frame. None of them are reproducible in isolation, and a real codec
            // regression shows up as a wrong result from an operation on a created device.
            _output.WriteLine($"SKIP: no usable GPU-capable Vulkan device ({ex.Message})");
            return null;
        }
    }

    [Fact]
    public void Gpu_device_reports_gpu_encoding_support()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        Assert.True(device.SupportsGpuEncoding);

        // A CPU-only device must refuse to be used as a GPU one rather than silently
                // pretending. GpuCanvas.Upload is the public entry that would fail, and it must
                // fail with a clear message, not an access violation on a null context.
                using var cpuDevice = TryCreateCpuDevice();
                if (cpuDevice is null) return;
                Assert.False(cpuDevice.SupportsGpuEncoding);
                var exception = Assert.Throws<InvalidOperationException>(() =>
                {
                    using var canvas = GpuCanvas.Upload(cpuDevice, Width, Height, BuildLuma(), BuildInterleavedCbCr());
                });
                _output.WriteLine($"CPU device refused GPU upload with: {exception.Message}");
                Assert.Contains("CreateForGpuEncoding", exception.Message);
    }

    private static CodecDevice? TryCreateCpuDevice()
    {
        try
        {
            return CodecDevice.CreateDefault();
        }
        catch (PyrowaveException)
        {
            return null;
        }
    }

    [Fact]
        public void Host_visible_staging_memory_round_trips_bytes()
        {
            // The narrowest possible check: map, write, read. No command buffer, no image.
            // If this fails the Vulkan binding itself is wrong; if it passes, an upload
            // failure is about synchronisation of GPU commands rather than the mapping.
            try
            {
                if (NativeCodecAvailability.NoGpu(_output)) return;
                var gpuDevice = CodecDevice.CreateForGpuEncoding();
                try
                {
                    var payload = BuildLuma();
                    gpuDevice.Gpu.VerifyHostMappingRoundTrip(payload);
                    gpuDevice.Gpu.VerifyHostMappingRoundTrip(BuildInterleavedCbCr());
                    _output.WriteLine("host mapping round-tripped 32 KB and 16 KB payloads exactly");
                }
                finally
                {
                    gpuDevice.Dispose();
                }
            }
            catch (PyrowaveException ex) when (ex.Result == PyrowaveResult.ErrorNoVulkan)
            {
                _output.WriteLine($"SKIP: no GPU-capable Vulkan device ({ex.Message})");
            }
        }

        [Fact]
        public void Uploaded_planes_contain_the_bytes_they_were_given()
        {
            // Separates the two halves of the GPU path. If this fails, the encode was never
            // going to be right: the image holds zeros or the transition is wrong. If it
            // passes, the upload is fine and the fault is in the encode call's descriptors.
            using var device = CreateGpuDeviceOrLog();
            if (device is null) return;

            var luma = BuildLuma();
            var chroma = BuildInterleavedCbCr();

            using var canvas = GpuCanvas.Upload(device, Width, Height, luma, chroma);

            var lumaBack = canvas.LumaPlane.ReadBack();
            Assert.NotNull(canvas.ChromaPlane);
            var chromaBack = canvas.ChromaPlane.ReadBack();

            _output.WriteLine($"luma readback: {lumaBack.Length} bytes, first 8 = {string.Join(", ", lumaBack.Take(8))}");
            _output.WriteLine($"chroma readback: {chromaBack.Length} bytes, first 8 = {string.Join(", ", chromaBack.Take(8))}");

            Assert.Equal(luma.Length, lumaBack.Length);
            Assert.Equal(chroma.Length, chromaBack.Length);
            Assert.Equal(luma, lumaBack);
            Assert.Equal(chroma, chromaBack);
        }

        [Fact]
        public void Rgb_canvas_crop_encodes_the_requested_rectangle()
        {
            // Verify the GPU-resident invariant: a view can be coded as a sub-rectangle of ONE
            // rectangle of ONE resident RGB surface, with the codec doing crop and colour
            // conversion together. Verification is by construction - build an RGB surface
            // whose four quadrants are four different flat colours, then encode one quadrant
            // and check the decoded luma sits near that colour's luma and near nothing else.
            //
            // A wrong offset, a wrong stride or a swapped channel all fail this, and they
            // fail differently, which is why the quadrants are distinguishable rather than
            // four copies of one picture.
            using var device = CreateGpuDeviceOrLog();
            if (device is null) return;

            const int CanvasWidth = 128;
            const int CanvasHeight = 128;
            const int View = 64;
            const int Cap = 60_000;

            // BT.709 luma weights, in 8-bit terms.
            static byte LumaOf(byte r, byte g, byte b) => (byte)Math.Clamp(0.2126 * r + 0.7152 * g + 0.0722 * b, 0, 255);

            (byte R, byte G, byte B)[] quadrants =
            {
                (235, 40, 40),    // top-left: strongly red
                (40, 235, 40),    // top-right: strongly green
                (40, 40, 235),    // bottom-left: strongly blue
                (230, 230, 230),  // bottom-right: near-white
            };
            var expectedLuma = quadrants.Select(q => (double)LumaOf(q.R, q.G, q.B)).ToArray();

            // BGRA, because that is what a captured DXGI surface holds.
            var bgra = new byte[CanvasWidth * CanvasHeight * 4];
            for (var y = 0; y < CanvasHeight; y++)
                for (var x = 0; x < CanvasWidth; x++)
                {
                    var quadrant = (y < CanvasHeight / 2 ? 0 : 2) + (x < CanvasWidth / 2 ? 0 : 1);
                    var colour = quadrants[quadrant];
                    var i = (y * CanvasWidth + x) * 4;
                    bgra[i] = colour.B;
                    bgra[i + 1] = colour.G;
                    bgra[i + 2] = colour.R;
                    bgra[i + 3] = 255;
                }

            using var canvas = GpuCanvas.UploadRgb(device, CanvasWidth, CanvasHeight, bgra, bgra: true);
            using var encoder = CodecEncoder.Create(device, View, View);

            (int X, int Y)[] origins = { (0, 0), (64, 0), (0, 64), (64, 64) };

            for (var q = 0; q < origins.Length; q++)
            {
                var (x, y) = origins[q];
                var frame = encoder.EncodeGpuView(canvas, x, y, Cap, 1400);
                Assert.NotEmpty(frame.Bytes);

                using var decoder = CodecDecoder.Create(device, View, View);
                PushAll(decoder, frame);
                Assert.True(decoder.IsFrameReady(), $"quadrant {q} did not decode");

                var outLuma = new byte[View * View];
                var outCb = new byte[View * View / 4];
                var outCr = new byte[View * View / 4];
                decoder.Decode(outLuma, outCb, outCr);

                var mean = outLuma.Average(b => (double)b);
                _output.WriteLine($"quadrant {q} at ({x},{y}): decoded mean luma {mean:F1}, expected {expectedLuma[q]:F1}");

                // Generous: this is a flat colour through a lossy transform with a cap, not a
                // precision measurement. What matters is that it matches the RIGHT quadrant.
                Assert.True(Math.Abs(mean - expectedLuma[q]) < 24,
                    $"quadrant {q} decoded mean {mean:F1} but its colour has luma {expectedLuma[q]:F1}");

                var nearest = Enumerable.Range(0, expectedLuma.Length)
                    .OrderBy(i => Math.Abs(expectedLuma[i] - mean)).First();
                Assert.True(nearest == q,
                    $"quadrant {q} decoded closest to quadrant {nearest}'s luma - the crop offset is wrong");
            }
        }

        [Fact]
        public void Rgb_canvas_rejects_a_view_outside_its_bounds()
        {
            using var device = CreateGpuDeviceOrLog();
            if (device is null) return;

            var bgra = new byte[128 * 128 * 4];
            using var canvas = GpuCanvas.UploadRgb(device, 128, 128, bgra);
            using var encoder = CodecEncoder.Create(device, 64, 64);

            Assert.Throws<ArgumentOutOfRangeException>(() => encoder.EncodeGpuView(canvas, 96, 0, 10_000, 1400));
            Assert.Throws<ArgumentException>(() => encoder.EncodeGpuView(canvas, 3, 0, 10_000, 1400));
        }

        [Fact]
        public void Nv12_canvas_and_rgb_canvas_refuse_each_others_encode_paths()
        {
            // Mixing the two would sample an image with the wrong aspect and silently code
            // nonsense, so each path checks the canvas shape rather than trusting the caller.
            using var device = CreateGpuDeviceOrLog();
            if (device is null) return;

            using var nv12 = GpuCanvas.Upload(device, Width, Height, BuildLuma(), BuildInterleavedCbCr());
            using var encoder = CodecEncoder.Create(device, Width, Height);
            Assert.Throws<ArgumentException>(() => encoder.EncodeGpuView(nv12, 0, 0, 10_000, 1400));

            var bgra = new byte[Width * Height * 4];
            using var rgb = GpuCanvas.UploadRgb(device, Width, Height, bgra);
            Assert.Throws<ArgumentException>(() => encoder.EncodeGpu(rgb, maximumBitstreamBytes: 10_000, packetBoundary: 1400));
        }

        [Fact]
        public void Gpu_encode_round_trips_and_matches_the_cpu_path()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        var luma = BuildLuma();
        var chroma = BuildInterleavedCbCr();
        const int cap = 100_000;

        byte[] cpuLuma;
        using (var encoder = CodecEncoder.Create(device, Width, Height))
        using (var decoder = CodecDecoder.Create(device, Width, Height))
        {
            var frame = encoder.Encode(luma, chroma, maximumBitstreamBytes: cap, packetBoundary: 1400);
            Assert.NotEmpty(frame.Bytes);
            PushAll(decoder, frame);
            Assert.True(decoder.IsFrameReady());
            (cpuLuma, _, _) = Decode(decoder);
        }

        byte[] gpuLuma;
        using (var canvas = GpuCanvas.Upload(device, Width, Height, luma, chroma))
        using (var encoder = CodecEncoder.Create(device, Width, Height))
        using (var decoder = CodecDecoder.Create(device, Width, Height))
        {
            var frame = encoder.EncodeGpu(canvas, maximumBitstreamBytes: cap, packetBoundary: 1400);
            Assert.NotEmpty(frame.Bytes);
            Assert.Equal(frame.Bytes.Length, frame.Packets.Sum(p => p.Size));
            PushAll(decoder, frame);
            Assert.True(decoder.IsFrameReady(), "the GPU-encoded frame should decode complete");
            (gpuLuma, _, _) = Decode(decoder);
        }

        // Both paths are lossy in the same way, so agreement should be tight. Compare
                // each against the original as well: that distinguishes "one path is broken"
                // from "the two paths disagree", which a difference-only test cannot.
                var cpuError = MeanAbsError(luma, cpuLuma);
                var gpuError = MeanAbsError(luma, gpuLuma);
                _output.WriteLine($"against original luma: CPU mean |Δ| {cpuError:F2}, GPU mean |Δ| {gpuError:F2}");

                var meanDifference = MeanAbsError(cpuLuma, gpuLuma);
                var maxDifference = MaxAbsDifference(cpuLuma, gpuLuma);
                _output.WriteLine($"CPU vs GPU decoded luma: mean |Δ| {meanDifference:F2}, max {maxDifference}");

                Assert.True(cpuError < 8.0, $"the CPU reference path did not produce a recognisable image (mean |Δ| {cpuError:F2})");
                Assert.True(gpuError < 8.0, $"the GPU path did not produce a recognisable image (mean |Δ| {gpuError:F2})");
                Assert.True(meanDifference < 4.0, $"GPU and CPU decodes diverged: mean |Δ| {meanDifference:F2}");
                Assert.True(maxDifference < 48, $"GPU and CPU decodes diverged at a pixel: max |Δ| {maxDifference}");

                // And the GPU output must still be a real image, not a flat fill.
                Assert.True(gpuLuma.Distinct().Count() > 8, "GPU-decoded luma should have real variation");
            }

            private static double MeanAbsError(byte[] expected, byte[] actual)
            {
                var total = 0.0;
                for (var i = 0; i < Math.Min(expected.Length, actual.Length); i++)
                    total += Math.Abs(expected[i] - actual[i]);
                return total / Math.Min(expected.Length, actual.Length);
            }

            private static int MaxAbsDifference(byte[] left, byte[] right)
            {
                var maximum = 0;
                for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
                {
                    var difference = Math.Abs(left[i] - right[i]);
                    if (difference > maximum) maximum = difference;
                }
                return maximum;
            }

    [Fact]
    public void Repeated_gpu_encodes_of_one_canvas_are_stable()
    {
        // The canvas is uploaded once and reused, which is the whole point of the path.
        // If the layout transition or the plane views were wrong, the second encode would
        // read something the first one left behind.
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        var luma = BuildLuma();
        var chroma = BuildInterleavedCbCr();

        using var canvas = GpuCanvas.Upload(device, Width, Height, luma, chroma);
        using var encoder = CodecEncoder.Create(device, Width, Height);

        byte[] first;
        using (var decoder = CodecDecoder.Create(device, Width, Height))
        {
            var frame = encoder.EncodeGpu(canvas, maximumBitstreamBytes: 100_000, packetBoundary: 1400);
            PushAll(decoder, frame);
            Assert.True(decoder.IsFrameReady());
            (first, _, _) = Decode(decoder);
        }

        for (var i = 0; i < 3; i++)
        {
            using var decoder = CodecDecoder.Create(device, Width, Height);
            var frame = encoder.EncodeGpu(canvas, maximumBitstreamBytes: 100_000, packetBoundary: 1400);
            PushAll(decoder, frame);
            Assert.True(decoder.IsFrameReady(), $"encode {i + 2} of the same canvas did not decode");
            var (again, _, _) = Decode(decoder);

            var differing = 0;
            for (var p = 0; p < first.Length; p++)
                if (first[p] != again[p]) differing++;

            _output.WriteLine($"encode {i + 2}: {differing} of {first.Length} luma pixels differ from encode 1");
            Assert.True(differing == 0, $"re-encoding the same canvas changed {differing} pixels");
        }
    }

    [Fact]
    public void Gpu_encode_respects_the_bitstream_cap()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        using var canvas = GpuCanvas.Upload(device, Width, Height, BuildLuma(), BuildInterleavedCbCr());
        using var encoder = CodecEncoder.Create(device, Width, Height);

        const int cap = 16 * 1024;
        var frame = encoder.EncodeGpu(canvas, maximumBitstreamBytes: cap, packetBoundary: 1400);

        Assert.True(frame.TotalBytes <= cap, $"encoded {frame.TotalBytes} bytes, cap was {cap}");
        Assert.All(frame.Packets, p => Assert.True(p.Size <= 1400));
    }

    [Fact]
    public void Gpu_encode_rejects_a_canvas_of_the_wrong_extent()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        using var canvas = GpuCanvas.Upload(device, Width, Height, BuildLuma(), BuildInterleavedCbCr());
        using var encoder = CodecEncoder.Create(device, Width, Height / 2);

        // Encoding a canvas at a mismatched extent would read past the image, so this is
        // an argument check rather than a native error to interpret.
        Assert.Throws<ArgumentException>(() => encoder.EncodeGpu(canvas, maximumBitstreamBytes: 100_000, packetBoundary: 1400));
    }

    [Fact]
    public void Canvas_upload_rejects_short_planes()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        var shortLuma = new byte[Width * Height - 1];
        Assert.Throws<ArgumentException>(() =>
        {
            using var canvas = GpuCanvas.Upload(device, Width, Height, shortLuma, BuildInterleavedCbCr());
        });

        Assert.Throws<ArgumentException>(() =>
        {
            using var canvas = GpuCanvas.Upload(device, Width, Height, BuildLuma(), new byte[4]);
        });
    }

    [Fact]
    public void Sequential_encodes_of_identical_pixels_differ_in_bytes()
    {
        // Pins the reason every other assertion here compares decoded pixels. The codec
        // stamps a sequence counter, so a byte comparison would fail spuriously and a
        // "fix" for it would be wrong.
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        using var canvas = GpuCanvas.Upload(device, Width, Height, BuildLuma(), BuildInterleavedCbCr());
        using var encoder = CodecEncoder.Create(device, Width, Height);

        var first = encoder.EncodeGpu(canvas, maximumBitstreamBytes: 100_000, packetBoundary: 1400);
        var second = encoder.EncodeGpu(canvas, maximumBitstreamBytes: 100_000, packetBoundary: 1400);

        _output.WriteLine($"two encodes of identical pixels: {first.TotalBytes} and {second.TotalBytes} bytes, " +
                          $"identical={first.Bytes.SequenceEqual(second.Bytes)}");
        Assert.False(first.Bytes.SequenceEqual(second.Bytes),
            "if this ever passes, compare bytes instead of pixels in the tests above");
    }

    [Fact]
    public void Rgb_canvas_refreshed_in_place_encodes_the_new_pixels()
    {
        // The streaming path's claim: one resident surface can be refreshed every frame and
        // each refresh is what the encoder actually reads. A stale image, a missed layout
        // transition or a staging buffer that was never re-copied all fail this, and they
        // fail as "the second encode still shows the first colour" rather than as an error.
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        const int Size = 128;
        const int Cap = 60_000;

        static byte LumaOf(byte r, byte g, byte b) => (byte)Math.Clamp(0.2126 * r + 0.7152 * g + 0.0722 * b, 0, 255);

        // BGRA, as a captured DXGI surface holds it. Red then green then blue: three widely
        // separated luma values, so a stale frame cannot pass by being close enough.
        (byte R, byte G, byte B)[] colours = { (235, 40, 40), (40, 235, 40), (40, 40, 235) };

        var bgra = new byte[Size * Size * 4];
        static void Fill(byte[] target, (byte R, byte G, byte B) c)
        {
            for (var i = 0; i < target.Length; i += 4)
            {
                target[i] = c.B;
                target[i + 1] = c.G;
                target[i + 2] = c.R;
                target[i + 3] = 255;
            }
        }

        Fill(bgra, colours[0]);
        using var canvas = GpuCanvas.UploadRgb(device, Size, Size, bgra, bgra: true);
        using var encoder = CodecEncoder.Create(device, Size, Size);

        for (var round = 0; round < colours.Length; round++)
        {
            if (round > 0)
            {
                Fill(bgra, colours[round]);
                canvas.UpdateRgb(bgra, bgra: true);
            }

            var frame = encoder.EncodeGpuView(canvas, 0, 0, Cap, 1400);
            Assert.NotEmpty(frame.Bytes);

            using var decoder = CodecDecoder.Create(device, Size, Size);
            PushAll(decoder, frame);
            Assert.True(decoder.IsFrameReady(), $"round {round} did not decode");

            var outLuma = new byte[Size * Size];
            var outCb = new byte[Size * Size / 4];
            var outCr = new byte[Size * Size / 4];
            decoder.Decode(outLuma, outCb, outCr);

            var mean = outLuma.Average(b => (double)b);
            var expected = (double)LumaOf(colours[round].R, colours[round].G, colours[round].B);
            _output.WriteLine($"round {round}: decoded mean luma {mean:F1}, expected {expected:F1}");

            Assert.True(Math.Abs(mean - expected) < 24,
                $"round {round} decoded mean {mean:F1} but the surface holds luma {expected:F1} — " +
                "the in-place refresh did not reach the encoder");

            // And it must be closer to this round's colour than to any other, which is what
            // catches a refresh that landed one frame late.
            var nearest = Enumerable.Range(0, colours.Length)
                .OrderBy(i => Math.Abs(LumaOf(colours[i].R, colours[i].G, colours[i].B) - mean))
                .First();
            Assert.True(nearest == round,
                $"round {round} decoded closest to round {nearest}'s colour — the refresh is stale");
        }
    }

    [Fact]
    public void Native_bgra_surface_encodes_with_the_channels_in_the_right_order()
    {
        // The claim: a captured BGRA surface can be uploaded in its own channel order, so the
        // upload needs no per-pixel CPU swap. If the codec sampled it as RGBA the red and
        // blue channels would trade places, and because BT.709 weights them very differently
        // (0.2126 vs 0.0722) the decoded luma moves far enough to fail this.
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        const int Size = 128;
        const int Cap = 60_000;

        static double LumaOf(byte r, byte g, byte b) => 0.2126 * r + 0.7152 * g + 0.0722 * b;

        // Strongly red, then strongly blue: swapped channels give ~45 vs ~80, a 35-level
        // difference, well outside the tolerance below.
        (byte R, byte G, byte B)[] colours = { (235, 40, 40), (40, 40, 235) };

        var bgra = new byte[Size * Size * 4];
        void Fill((byte R, byte G, byte B) c)
        {
            for (var i = 0; i < bgra.Length; i += 4)
            {
                bgra[i] = c.B;
                bgra[i + 1] = c.G;
                bgra[i + 2] = c.R;
                bgra[i + 3] = 255;
            }
        }

        Fill(colours[0]);
        using var canvas = GpuCanvas.UploadBgra(device, Size, Size, bgra);
        using var encoder = CodecEncoder.Create(device, Size, Size);

        for (var round = 0; round < colours.Length; round++)
        {
            if (round > 0)
            {
                Fill(colours[round]);
                // Already in the image's own order, so this is a straight copy.
                canvas.UpdateRgb(bgra, bgra: false);
            }

            var frame = encoder.EncodeGpuView(canvas, 0, 0, Cap, 1400);
            Assert.NotEmpty(frame.Bytes);

            using var decoder = CodecDecoder.Create(device, Size, Size);
            PushAll(decoder, frame);
            Assert.True(decoder.IsFrameReady(), $"round {round} did not decode");

            var outLuma = new byte[Size * Size];
            var outCb = new byte[Size * Size / 4];
            var outCr = new byte[Size * Size / 4];
            decoder.Decode(outLuma, outCb, outCr);

            var mean = outLuma.Average(b => (double)b);
            var expected = LumaOf(colours[round].R, colours[round].G, colours[round].B);
            _output.WriteLine($"native BGRA round {round}: decoded mean luma {mean:F1}, expected {expected:F1}");

            Assert.True(Math.Abs(mean - expected) < 20,
                $"round {round} decoded mean {mean:F1} but the surface holds luma {expected:F1} — " +
                "the BGRA channel order was not honoured");
        }
    }

    [Fact]
    public void Rgb_canvas_refresh_rejects_a_short_surface_and_nv12_canvases()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        var bgra = new byte[64 * 64 * 4];
        using var rgb = GpuCanvas.UploadRgb(device, 64, 64, bgra);
        Assert.Throws<ArgumentException>(() => rgb.UpdateRgb(bgra.AsSpan(0, bgra.Length - 4)));

        // An NV12 canvas has no RGB surface to refresh; it must say so rather than write
        // four-byte texels into a one-byte luma plane.
        using var nv12 = GpuCanvas.Upload(device, Width, Height, BuildLuma(), BuildInterleavedCbCr());
        Assert.Throws<InvalidOperationException>(() => nv12.UpdateRgb(bgra));
    }

    [Fact]
    public void Foveated_streaming_wavelet_profile_no_grey_bars()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        const int CanvasW = 11064;
        const int CanvasH = 5120;
        const int W = 2488;
        const int H = 2304;
        var bgra = new byte[CanvasW * CanvasH * 4];
        (byte R, byte G, byte B)[] bandColors =
        [
            (220, 40, 40),
            (40, 200, 50),
            (50, 70, 220),
            (220, 190, 40),
            (180, 50, 210)
        ];
        for (int y = 0; y < CanvasH; y++)
        {
            int relY = Math.Clamp(y - 1408, 0, H - 1);
            var col = bandColors[Math.Min(relY / 512, bandColors.Length - 1)];
            for (int x = 0; x < CanvasW; x++)
            {
                int i = y * CanvasW + x;
                int hf = ((x * 73 ^ y * 151) & 31) - 16;
                bgra[i * 4 + 0] = (byte)Math.Clamp(col.B + hf, 0, 255);  // B
                bgra[i * 4 + 1] = (byte)Math.Clamp(col.G + hf, 0, 255);  // G
                bgra[i * 4 + 2] = (byte)Math.Clamp(col.R + hf, 0, 255);  // R
                bgra[i * 4 + 3] = 255;
            }
        }

        using var canvas = GpuCanvas.UploadRgb(device, CanvasW, CanvasH, bgra, bgra: true);
        using var encoder = CodecEncoder.Create(device, W, H, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        var frame = encoder.EncodeGpuView(canvas, 1522, 1408, 350_000, 1300, W, H);
        _output.WriteLine($"Encoded {W}x{H} from {CanvasW}x{CanvasH}: {frame.TotalBytes} bytes in {frame.Packets.Length} packets");

        using var decoder = CodecDecoder.Create(device, W, H, PyrowaveChromaSubsampling.Chroma420, fragmentPath: false, PyrowaveWavelet.Cdf53);
        decoder.SetWaveletProfile(1);
        PushAll(decoder, frame);
        Assert.True(decoder.IsFrameReady());

        var outY = new byte[W * H];
        var outCb = new byte[W * H / 4];
        var outCr = new byte[W * H / 4];
        decoder.Decode(outY, outCb, outCr);

        for (int bandY = 0; bandY < H; bandY += 32)
        {
            var col = bandColors[Math.Min(bandY / 512, bandColors.Length - 1)];
            double expectedY = 0.2126 * col.R + 0.7152 * col.G + 0.0722 * col.B;
            double sum = 0;
            for (int y = bandY; y < Math.Min(H, bandY + 32); y++)
                for (int x = 0; x < W; x++)
                    sum += outY[y * W + x];
            double mean = sum / (W * Math.Min(32, H - bandY));
            if (Math.Abs(mean - expectedY) > 15.0)
                _output.WriteLine($"Band y={bandY}..{bandY+31}: mean Y = {mean:F1} (expected ~{expectedY:F1})");
            Assert.True(Math.Abs(mean - expectedY) <= 15.0, $"Grey bar detected at y={bandY}: mean Y={mean:F1}, expected ~{expectedY:F1}");
        }
    }

    [Fact]
    public void EncodeGpuViewInto_decodes_cleanly_at_destination_offset()
    {
        if (NativeCodecAvailability.NoGpu(_output)) return;
        using var device = CodecDevice.CreateForGpuEncoding();
        if (!device.SupportsGpuEncoding) return;

        const int w = 256, h = 256, cap = 64_000, headerBytes = 8;
        var bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i + 0] = 90;
            bgra[i + 1] = 150;
            bgra[i + 2] = 200;
            bgra[i + 3] = 255;
        }
        using var canvas = GpuCanvas.UploadBgra(device, w, h, bgra);
        using var encoder = CodecEncoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        using var decoder = CodecDecoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, fragmentPath: false, PyrowaveWavelet.Cdf53);
        decoder.SetWaveletProfile(1);

        var buffer = new byte[headerBytes + cap];
        int written = encoder.EncodeGpuViewInto(canvas, 0, 0, cap, 1368, buffer, headerBytes);
        Assert.InRange(written, 16, cap);

        decoder.PushPacket(buffer.AsSpan(headerBytes, written));
        Assert.True(decoder.IsFrameReady());
        var outY = new byte[w * h];
        decoder.Decode(outY, new byte[w * h / 4], new byte[w * h / 4]);
        double expectedY = 0.2126 * 200 + 0.7152 * 150 + 0.0722 * 90;
        double meanY = outY.Average(b => (double)b);
        Assert.InRange(meanY, expectedY - 4.0, expectedY + 4.0);
    }

    [Fact]
    public void Encoder_warmup_and_ring_pipeline_round_trip_cleanly()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        const int w = 256, h = 256;
        const int cap = 32768;
        var bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i + 0] = 80;
            bgra[i + 1] = 160;
            bgra[i + 2] = 210;
            bgra[i + 3] = 255;
        }
        using var canvas = GpuCanvas.UploadBgra(device, w, h, bgra);
        using var encoder = CodecEncoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        encoder.Warmup();

        // Submit two frames in flight into the 3-deep encode ring before packetizing in FIFO order.
        var dst0 = new byte[cap];
        var dst1 = new byte[cap];
        encoder.StartEncodeGpuView(canvas, 0, 0, cap, w, h);
        encoder.StartEncodeGpuView(canvas, 0, 0, cap, w, h);
        int len0 = encoder.FinishPacketizeInto(cap, 1368, dst0, 0);
        int len1 = encoder.FinishPacketizeInto(cap, 1368, dst1, 0);
        Assert.InRange(len0, 16, cap);
        Assert.InRange(len1, 16, cap);

        using var decoder = CodecDecoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, fragmentPath: false, PyrowaveWavelet.Cdf53);
        decoder.SetWaveletProfile(3);
        foreach (var (buf, len) in new[] { (dst0, len0), (dst1, len1) })
        {
            decoder.PushPacket(buf.AsSpan(0, len));
            Assert.True(decoder.IsFrameReady());
            var outY = new byte[w * h];
            decoder.Decode(outY, new byte[w * h / 4], new byte[w * h / 4]);
            double expectedY = 0.2126 * 210 + 0.7152 * 160 + 0.0722 * 80;
            Assert.InRange(outY.Average(b => (double)b), expectedY - 4.0, expectedY + 4.0);
        }
    }

    [Fact]
    public void Batched_gpu_encode_views_decode_cleanly_to_expected_pixels()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        const int w = 256, h = 256;
        const int cap = 32768;
        var bgra = new byte[(w * 2) * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w * 2; x++)
            {
                int idx = (y * w * 2 + x) * 4;
                bool right = x >= w;
                bgra[idx + 0] = right ? (byte)200 : (byte)60;
                bgra[idx + 1] = right ? (byte)90 : (byte)190;
                bgra[idx + 2] = right ? (byte)40 : (byte)220;
                bgra[idx + 3] = 255;
            }
        }
        using var canvas = GpuCanvas.UploadBgra(device, w * 2, h, bgra);
        using var encL = CodecEncoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        using var encR = CodecEncoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);

        Span<CodecEncoder.GpuViewBatchItem> batch =
        [
            new(encL, 0, 0, cap, w, h),
            new(encR, w, 0, cap, w, h),
        ];
        CodecEncoder.StartEncodeGpuViewBatch(canvas, batch);

        var dstL = new byte[cap];
        var dstR = new byte[cap];
        int lenL = encL.FinishPacketizeInto(cap, 1368, dstL, 0);
        int lenR = encR.FinishPacketizeInto(cap, 1368, dstR, 0);
        Assert.InRange(lenL, 16, cap);
        Assert.InRange(lenR, 16, cap);

        using var decoder = CodecDecoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, fragmentPath: false, PyrowaveWavelet.Cdf53);
        decoder.SetWaveletProfile(3);

        var outY = new byte[w * h];
        var outCb = new byte[w * h / 4];
        var outCr = new byte[w * h / 4];

        decoder.PushPacket(dstL.AsSpan(0, lenL));
        Assert.True(decoder.IsFrameReady());
        decoder.Decode(outY, outCb, outCr);
        double expectedYL = 0.2126 * 220 + 0.7152 * 190 + 0.0722 * 60;
        Assert.InRange(outY.Average(b => (double)b), expectedYL - 4.0, expectedYL + 4.0);

        using var decoderR = CodecDecoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, fragmentPath: false, PyrowaveWavelet.Cdf53);
        decoderR.SetWaveletProfile(3);
        decoderR.PushPacket(dstR.AsSpan(0, lenR));
        Assert.True(decoderR.IsFrameReady());
        decoderR.Decode(outY, outCb, outCr);
        double expectedYR = 0.2126 * 40 + 0.7152 * 90 + 0.0722 * 200;
        Assert.InRange(outY.Average(b => (double)b), expectedYR - 4.0, expectedYR + 4.0);
    }

    [Fact]
    public void EfficiencyTuning_reduces_bytes_while_preserving_visual_quality()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        const int w = 512, h = 512;
        const int cap = 200_000;
        var bgra = new byte[w * h * 4];
        // Smooth scene + subtle +/-1 LSB dither/TAA noise across the frame (realistic simple/medium VR scene).
        uint rng = 0x12345678u;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                rng = rng * 1664525u + 1013904223u;
                int dither = (int)((rng >> 24) % 3u) - 1;
                int baseVal = Math.Clamp(60 + (x * 120) / w + (y * 40) / h + dither, 0, 255);
                int idx = (y * w + x) * 4;
                bgra[idx + 0] = (byte)baseVal;
                bgra[idx + 1] = (byte)Math.Clamp(baseVal + 10, 0, 255);
                bgra[idx + 2] = (byte)Math.Clamp(baseVal - 8, 0, 255);
                bgra[idx + 3] = 255;
            }
        }
        using var canvas = GpuCanvas.UploadBgra(device, w, h, bgra);

        using var baseEnc = CodecEncoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        baseEnc.SetPeripheralDonutRoi(0.32f, 0.32f, 0.68f, 0.68f);
        var baseFrame = baseEnc.EncodeGpuView(canvas, 0, 0, cap, 1368, w, h);

        using var tunedEnc = CodecEncoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        tunedEnc.SetPeripheralDonutRoi(0.32f, 0.32f, 0.68f, 0.68f, coreWeight: 0.04f, borderWeight: 1.00f, outerWeight: 0.16f, outerSpan: 0.22f);
        tunedEnc.SetEfficiencyTuning(minRdoBucket: 40, level0HfDeadzone: 0.28f, periphHfOuterScale: 0.45f, periphChromaOuterScale: 0.50f);
        var tunedFrame = tunedEnc.EncodeGpuView(canvas, 0, 0, cap, 1368, w, h);

        Assert.True(tunedFrame.TotalBytes < baseFrame.TotalBytes,
            $"Expected efficiency tuning to reduce bytes on smooth/dithered scene (base={baseFrame.TotalBytes}, tuned={tunedFrame.TotalBytes})");

        using var decoder = CodecDecoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, fragmentPath: false, PyrowaveWavelet.Cdf53);
        decoder.SetWaveletProfile(3);
        PushAll(decoder, tunedFrame);
        Assert.True(decoder.IsFrameReady());
        var outY = new byte[w * h];
        decoder.Decode(outY, new byte[w * h / 4], new byte[w * h / 4]);

        double mse = 0.0;
        for (int i = 0; i < w * h; i++)
        {
            double refY = 0.2126 * bgra[i * 4 + 2] + 0.7152 * bgra[i * 4 + 1] + 0.0722 * bgra[i * 4 + 0];
            double diff = outY[i] - refY;
            mse += diff * diff;
        }
        double psnr = 10.0 * Math.Log10((255.0 * 255.0) / Math.Max(1e-6, mse / (w * h)));
        Assert.True(psnr >= 35.0, $"Expected PSNR >= 35 dB, got {psnr:F2} dB (base={baseFrame.TotalBytes} B -> tuned={tunedFrame.TotalBytes} B)");
    }

    [Fact]
    public async System.Threading.Tasks.Task Batch_encode_parallel_prepared_packetize_matches_sequential()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        const int w = 256, h = 256, cap = 80_000, boundary = 1368;
        var bgra = new byte[w * 2 * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w * 2; x++)
            {
                int i = (y * w * 2 + x) * 4;
                bgra[i] = (byte)((x * 3 + y) & 0xFF);
                bgra[i + 1] = (byte)((x + y * 5) & 0xFF);
                bgra[i + 2] = (byte)((x * 7 ^ y * 3) & 0xFF);
                bgra[i + 3] = 255;
            }

        using var canvas = GpuCanvas.UploadBgra(device, w * 2, h, bgra);
        using var encL = CodecEncoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        using var encR = CodecEncoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);

        var seqL = new byte[cap];
        var seqR = new byte[cap];
        var batch = new CodecEncoder.GpuViewBatchItem[]
        {
            new(encL, 0, 0, cap, w, h),
            new(encR, w, 0, cap, w, h),
        };
        CodecEncoder.StartEncodeGpuViewBatch(canvas, batch);
        var seqLenL = encL.FinishPacketizeInto(cap, boundary, seqL, 0);
        var seqLenR = encR.FinishPacketizeInto(cap, boundary, seqR, 0);
        Assert.True(seqLenL > 0 && seqLenR > 0);

        // Decode sequential reference frames to compare decoded pixels (packet headers contain
        // a per-frame sequence counter so raw bytes differ across frames while pixels match).
        byte[] DecodeBytes(byte[] data, int len)
        {
            using var dec = CodecDecoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, fragmentPath: false, PyrowaveWavelet.Cdf53);
            dec.SetWaveletProfile(3);
            dec.PushPacket(data.AsSpan(0, len));
            Assert.True(dec.IsFrameReady());
            var yOut = new byte[w * h];
            dec.Decode(yOut, new byte[w * h / 4], new byte[w * h / 4]);
            return yOut;
        }

        var refYL = DecodeBytes(seqL, seqLenL);
        var refYR = DecodeBytes(seqR, seqLenR);

        var parL = new byte[cap];
        var parR = new byte[cap];
        for (int iter = 0; iter < 12; iter++)
        {
            CodecEncoder.StartEncodeGpuViewBatch(canvas, batch);
            var nL = encL.WaitAndPreparePacketize(boundary);
            var nR = encR.WaitAndPreparePacketize(boundary);
            int lenL = 0, lenR = 0;
            var taskR = System.Threading.Tasks.Task.Run(() => lenR = encR.PacketizePreparedInto(nR, cap, boundary, parR, 0));
            lenL = encL.PacketizePreparedInto(nL, cap, boundary, parL, 0);
            await taskR;

            Assert.Equal(seqLenL, lenL);
            Assert.Equal(seqLenR, lenR);
            if (iter == 0 || iter == 11)
            {
                Assert.True(refYL.AsSpan().SequenceEqual(DecodeBytes(parL, lenL)), $"Left decoded pixels mismatch on iter {iter}");
                Assert.True(refYR.AsSpan().SequenceEqual(DecodeBytes(parR, lenR)), $"Right decoded pixels mismatch on iter {iter}");
            }
        }
    }

    [Fact]
    public void PacketizePreparedInto_WithoutPrepare_ThrowsInvalidOperationException()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        using var encoder = CodecEncoder.Create(device, 64, 64);
        var dst = new byte[16_384];
        Assert.Throws<InvalidOperationException>(() =>
            encoder.PacketizePreparedInto(numPackets: 4, maximumBitstreamBytes: 16_384, packetBoundary: 1400, destination: dst, destinationOffset: 0));
    }

    [Fact]
    public void GpuCanvas_DisposeAfterDevice_DoesNotCrash()
    {
        var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        var pixels = new byte[64 * 64 * 4];
        var canvas = GpuCanvas.UploadRgb(device, 64, 64, pixels, bgra: true);
        // Trigger lazy persistent staging buffer creation so _mapped is non-null.
        canvas.UpdateRgb(pixels, bgra: true);

        // Dispose device FIRST, then canvas — must not crash in vkUnmapMemory.
        device.Dispose();
        canvas.Dispose();
    }

    [Fact]
    public void GpuCanvas_ViewAfterDispose_ThrowsObjectDisposedException()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        using var encoder = CodecEncoder.Create(device, 64, 64);
        var pixels = new byte[64 * 64 * 4];
        var canvas = GpuCanvas.UploadRgb(device, 64, 64, pixels, bgra: true);
        canvas.Dispose();

        Assert.Throws<ObjectDisposedException>(() =>
            encoder.EncodeGpuView(canvas, 0, 0, maximumBitstreamBytes: 16_384, packetBoundary: 1400));
    }

    [Fact]
    public void LogQuantCompact1_PerInstanceSetter_RoundTripsCleanlyAndAccountsZeroErrors()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        var luma = BuildLuma();
        var cbcr = BuildInterleavedCbCr();

        using var encV1 = CodecEncoder.Create(device, Width, Height, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        using var decV1 = CodecDecoder.Create(device, Width, Height, PyrowaveChromaSubsampling.Chroma420, wavelet: PyrowaveWavelet.Cdf53);
        decV1.SetWaveletProfile(1);
        encV1.SetLogQuantCompact1(false);
        decV1.SetLogQuantCompact1(false);
        var frameV1 = encV1.Encode(luma, cbcr, maximumBitstreamBytes: 12_000, packetBoundary: 1400);
        PushAll(decV1, frameV1);
        Assert.True(decV1.IsFrameReady());
        var (decLumaV1, _, _) = Decode(decV1);

        using var encoder = CodecEncoder.Create(device, Width, Height, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        using var decoder = CodecDecoder.Create(device, Width, Height, PyrowaveChromaSubsampling.Chroma420, wavelet: PyrowaveWavelet.Cdf53);
        decoder.SetWaveletProfile(1);
        encoder.SetLogQuantCompact1(true);
        decoder.SetLogQuantCompact1(true);
        var frame = encoder.Encode(luma, cbcr, maximumBitstreamBytes: 12_000, packetBoundary: 1400);
        PushAll(decoder, frame);
        Assert.True(decoder.IsFrameReady());
        var (decLuma, _, _) = Decode(decoder);

        double mse = 0.0;
        for (var i = 0; i < luma.Length; i++)
        {
            var d = luma[i] - decLuma[i];
            mse += d * d;
        }
        var psnr = mse <= 1e-9 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / (mse / luma.Length));
        Assert.True(psnr > 38.0, $"Expected LogQuant + Compact1 GPU round-trip PSNR > 38 dB, got {psnr:F2} dB");
        Assert.True(MeanAbsError(decLuma, decLumaV1) < 2.0, "LogQuant + Compact1 decoded pixels diverged from v1");
        var account = new BitstreamAccount();
        account.Add(frame.Bytes, logQuantCompact1: true);
        Assert.Equal(0, account.ParseErrors);
        Assert.True(account.LogQuantCompact1Blocks > 0);
        Assert.True(account.Compact1Blocks + account.RawMultiBlocks > 0);
        Assert.Equal(0, account.E2MultiBlocks);
        Assert.True(BitstreamAccount.TryEstimateStreamLumaHfPsnrDb(frame.Bytes, out var estPsnr, out _, logQuantCompact1: true));
        Assert.InRange(estPsnr, 20.0, 99.0);

        // Also verify a tighter VR-density budget (~0.75 bpp) exercises Compact1 blocks cleanly.
        var frameTight = encoder.Encode(luma, cbcr, maximumBitstreamBytes: 3_200, packetBoundary: 1400);
        PushAll(decoder, frameTight);
        Assert.True(decoder.IsFrameReady());
        var (decTight, _, _) = Decode(decoder);
        Assert.True(MeanAbsError(luma, decTight) < 10.0);
        var acctTight = new BitstreamAccount();
        acctTight.Add(frameTight.Bytes, logQuantCompact1: true);
        Assert.Equal(0, acctTight.ParseErrors);
        Assert.True(acctTight.Compact1Blocks > 0, "Expected Compact1 blocks at realistic VR bitrate");

        // Also verify band-packed wavelet_dequant_packed_v2 (profile mode 3) matches unpacked decode.
        using var decPacked = CodecDecoder.Create(device, Width, Height, PyrowaveChromaSubsampling.Chroma420, wavelet: PyrowaveWavelet.Cdf53);
        decPacked.SetWaveletProfile(3);
        decPacked.SetLogQuantCompact1(true);
        PushAll(decPacked, frame);
        Assert.True(decPacked.IsFrameReady());
        var (decPackedLuma, _, _) = Decode(decPacked);
        Assert.True(MeanAbsError(decLuma, decPackedLuma) < 1.5, "Band-packed LogQuant + Compact1 diverged from unpacked decode");

        _output.WriteLine($"Fast 128-way LogQuant + Compact1 GPU round-trip: high={frame.Bytes.Length} B (v1={frameV1.Bytes.Length} B, PSNR={psnr:F2} dB), tight={frameTight.Bytes.Length} B (compact1={acctTight.Compact1Blocks}, raw={acctTight.RawMultiBlocks})");
    }

    [Fact]
    public void LogQuantCompact1_PeripheralDonutAndMixedHeaderAlignments_RoundTripCleanly()
    {
        using var device = CreateGpuDeviceOrLog();
        if (device is null) return;

        var luma = BuildLuma();
        var cbcr = BuildInterleavedCbCr();

        using var enc = CodecEncoder.Create(device, Width, Height, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        using var dec = CodecDecoder.Create(device, Width, Height, PyrowaveChromaSubsampling.Chroma420, wavelet: PyrowaveWavelet.Cdf53);
        dec.SetWaveletProfile(3);
        enc.SetLogQuantCompact1(true);
        dec.SetLogQuantCompact1(true);
        enc.SetPeripheralDonutRoi(0.35f, 0.35f, 0.65f, 0.65f, coreWeight: 0.25f, borderWeight: 1.0f, outerWeight: 0.65f, outerSpan: 0.15f);
        enc.SetEfficiencyTuning(minRdoBucket: 28, level0HfDeadzone: 0.28f, periphHfOuterScale: 0.75f, periphChromaOuterScale: 0.45f);
        dec.SetOpaqueCoreUv(0.40f, 0.40f, 0.60f, 0.60f);

        // Encode two consecutive frames to exercise CR active mask + mixed Compact1/Multi header alignments + HAM iDWT early-out.
        for (var f = 0; f < 2; f++)
        {
            var frame = enc.Encode(luma, cbcr, maximumBitstreamBytes: 6_400, packetBoundary: 1400);
            PushAll(dec, frame);
            Assert.True(dec.IsFrameReady());
            var (decLuma, _, _) = Decode(dec);
            var acct = new BitstreamAccount();
            acct.Add(frame.Bytes, logQuantCompact1: true);
            Assert.Equal(0, acct.ParseErrors);
            Assert.True(acct.Compact1Blocks > 0 && acct.RawMultiBlocks > 0,
                $"Expected mixed Compact1 ({acct.Compact1Blocks}) + Multi ({acct.RawMultiBlocks}) blocks");

            // Verify visible peripheral ring (outside opaque core and inside HAM aperture r < 0.85) decoded cleanly.
            double ringAbsErr = 0.0;
            int ringCount = 0;
            for (var y = 0; y < Height; y++)
            {
                double ny = (y + 0.5) / Height * 2.0 - 1.0;
                for (var x = 0; x < Width; x++)
                {
                    double nx = (x + 0.5) / Width * 2.0 - 1.0;
                    double r = Math.Sqrt(nx * nx + ny * ny);
                    if (r >= 0.45 && r <= 0.85)
                    {
                        ringAbsErr += Math.Abs(luma[y * Width + x] - decLuma[y * Width + x]);
                        ringCount++;
                    }
                }
            }
            var ringMae = ringAbsErr / Math.Max(1, ringCount);
            Assert.True(ringMae < 8.0, $"Frame {f}: peripheral ring MAE too high ({ringMae:F2})");
        }
    }
    private static void PushAll(CodecDecoder decoder, EncodedFrame frame)
    {
        foreach (var packet in frame.Packets)
            decoder.PushPacket(frame.Bytes.AsSpan(packet.Offset, packet.Size));
    }

    private (byte[] Luma, byte[] Cb, byte[] Cr) Decode(CodecDecoder decoder)
    {
        var outLuma = new byte[Width * Height];
        var outCb = new byte[Width * Height / 4];
        var outCr = new byte[Width * Height / 4];
        decoder.Decode(outLuma, outCb, outCr);
        return (outLuma, outCb, outCr);
    }
}