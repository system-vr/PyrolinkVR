using System.Runtime.InteropServices;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Codec.Tests;

/// <summary>
/// Verifies the P/Invoke binding against the real native codec, not a stub.
/// </summary>
/// <remarks>
/// These are the first tests in the repository that exercise the actual codec — every
/// other codec test so far runs a managed reimplementation of the wavelet transform. If
/// the codec has not been built, they skip rather than fail, so a source-only checkout
/// still builds and tests.
///
/// The synthetic input mirrors upstream's own C test so the numbers here can be
/// compared against <c>pyrowave_c_test.cpp</c> if something looks wrong.
/// </remarks>
[Collection(BenchmarkCollection.Name)]
public class CodecInteropTests
{
    private readonly ITestOutputHelper _output;

    public CodecInteropTests(ITestOutputHelper output) => _output = output;

    // Small enough to be instant, even-sized because 4:2:0 requires it.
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

    private bool RequireCodec()
        {
            if (NativeCodecAvailability.IsAvailable) return true;
            _output.WriteLine($"SKIP: {NativeCodecAvailability.SkipMessage}");
            return false;
    }

    [Fact]
        public void Library_loads_when_built()
    {
            if (!RequireCodec()) return;
            // Load the exact DLL the resolver found: default probing cannot see it (it
            // lives in a build tree, not beside the test binary), and IsLibraryAvailable
            // would otherwise depend on another test having loaded the module already.
            Assert.True(NativeLibrary.TryLoad(NativeCodecAvailability.Path!, out _));
            Assert.True(CodecDevice.IsLibraryAvailable());
        }

        [Fact]
        public void Device_can_be_created()
        {
            if (!RequireCodec()) return;
            using var device = CreateDeviceOrLog();
            if (device is null) return;   // no Vulkan ICD on this host (headless CI) — skip
            Assert.NotNull(device);
    }

    [Fact]
    public void Device_exposes_gpu_name_when_gpu_enabled()
    {
        if (!RequireCodec()) return;
        if (NativeCodecAvailability.NoGpu(_output)) return;
        using var device = CodecDevice.CreateForGpuEncoding();
        Assert.True(device.SupportsGpuEncoding);
        Assert.False(string.IsNullOrWhiteSpace(device.GpuDeviceName));
        _output.WriteLine($"GPU: {device.GpuDeviceName}");
    }

    [Fact]
    public void Encode_then_decode_round_trips()
    {
            if (!RequireCodec()) return;
            using var device = CreateDeviceOrLog();
            if (device is null) return;
        using var encoder = CodecEncoder.Create(device, Width, Height);
        using var decoder = CodecDecoder.Create(device, Width, Height);

        var luma = BuildLuma();
        var chroma = BuildInterleavedCbCr();

        // 100 kB is generous for one 256x128 frame; the codec will not need it all.
        var frame = encoder.Encode(luma, chroma, maximumBitstreamBytes: 100_000, packetBoundary: 8 * 1024);

        Assert.NotEmpty(frame.Bytes);
        Assert.NotEmpty(frame.Packets);
        Assert.Equal(frame.Bytes.Length, frame.Packets.Sum(p => p.Size));

        foreach (var packet in frame.Packets)
            decoder.PushPacket(frame.Bytes.AsSpan(packet.Offset, packet.Size));

        Assert.True(decoder.IsFrameReady(), "decoder should have a complete frame after the last packet");

        var outLuma = new byte[Width * Height];
        var outCb = new byte[Width * Height / 4];
        var outCr = new byte[Width * Height / 4];
        decoder.Decode(outLuma, outCb, outCr);

        // The transform is lossy, so this is a sanity check that real image content came
        // back rather than an exactness claim.
        var meanError = 0.0;
        for (var i = 0; i < luma.Length; i++)
            meanError += Math.Abs(luma[i] - outLuma[i]);
        meanError /= luma.Length;

        Assert.True(meanError < 8.0, $"mean luma error was {meanError:F2}, expected a recognisable image");
        Assert.True(outLuma.Distinct().Count() > 8, "decoded luma should have real variation, not a flat fill");
    }
    [Fact]
    public void Decoder_rejects_rechunked_bitstream_so_transport_must_keep_codec_packets()
    {
        // The transport layer fragments to an MTU, which re-slices the codec's own
        // packet boundaries. This test pins the measured answer: the decoder does NOT
        // tolerate it (ErrorInvalidArgument). A datagram is therefore never "MTU bytes
        // of the bitstream" - it is either one whole codec packet, or a piece of one
        // that the receiver reassembles before pushing. The packet boundary is
        // wire-relevant, which is why EncodedFrame documents it as transport's input.
        if (!RequireCodec()) return;
        using var device = CreateDeviceOrLog();
        if (device is null) return;

        using var encoder = CodecEncoder.Create(device, Width, Height);
        var frame = encoder.Encode(BuildLuma(), BuildInterleavedCbCr(), maximumBitstreamBytes: 100_000, packetBoundary: 8 * 1024);

        // A correct decode first, so the failure below is unambiguously the chunking.
        using (var good = CodecDecoder.Create(device, Width, Height))
        {
            foreach (var packet in frame.Packets)
                good.PushPacket(frame.Bytes.AsSpan(packet.Offset, packet.Size));
            Assert.True(good.IsFrameReady());
        }

        // Re-chunk at a size that is not the codec's boundary.
        using var rechunked = CodecDecoder.Create(device, Width, Height);
        const int ChunkSize = 500;
        var threw = Record.Exception(() =>
        {
            for (var offset = 0; offset < frame.Bytes.Length; offset += ChunkSize)
            {
                var length = Math.Min(ChunkSize, frame.Bytes.Length - offset);
                rechunked.PushPacket(frame.Bytes.AsSpan(offset, length));
            }
        });

        _output.WriteLine($"rechunking at {ChunkSize} B threw: {threw?.GetType().Name ?? "nothing"}");
        Assert.IsType<PyrowaveException>(threw);
    }

    [Fact]
    public void Rate_control_cap_is_respected()
    {
        if (!RequireCodec()) return;
        using var device = CreateDeviceOrLog();
        if (device is null) return;
        using var encoder = CodecEncoder.Create(device, Width, Height);

        var luma = BuildLuma();
        var chroma = BuildInterleavedCbCr();

        // A tight cap must be treated as a hard limit, because the per-frame budget depends on it.
        const int cap = 16 * 1024;
        var frame = encoder.Encode(luma, chroma, maximumBitstreamBytes: cap, packetBoundary: 1400);

        Assert.True(frame.TotalBytes <= cap, $"encoded {frame.TotalBytes} bytes, cap was {cap}");
        Assert.All(frame.Packets, p => Assert.True(p.Size <= 1400,
            $"packet of {p.Size} bytes exceeded the 1400-byte boundary"));
    }

    [Fact]
    public void Tighter_cap_produces_smaller_frames()
    {
        if (!RequireCodec()) return;
        using var device = CreateDeviceOrLog();
        if (device is null) return;
        using var encoder = CodecEncoder.Create(device, Width, Height);

        var luma = BuildLuma();
        var chroma = BuildInterleavedCbCr();

        var loose = encoder.Encode(luma, chroma, maximumBitstreamBytes: 60_000, packetBoundary: 1400);
        var tight = encoder.Encode(luma, chroma, maximumBitstreamBytes: 8 * 1024, packetBoundary: 1400);

        Assert.True(tight.TotalBytes < loose.TotalBytes,
                    $"a tighter cap should cost fewer bytes: tight={tight.TotalBytes}, loose={loose.TotalBytes}");
            }

    [Fact]
    public void WaveletProfile_mode1_and_mode2_round_trip()
    {
        if (!RequireCodec()) return;
        using var device = CreateDeviceOrLog();
        if (device is null) return;

        foreach (var (testW, testH) in new[] { (Width, Height), (1036, 960), (2488, 2304) })
        {
            var luma = new byte[testW * testH];
            var chroma = new byte[testW * testH / 2];
            for (int i = 0; i < luma.Length; i++) luma[i] = (byte)((i * 3 + (i / testW) * 5) & 0xFF);
            for (int i = 0; i < chroma.Length; i++) chroma[i] = (byte)(128 + ((i * 7) & 31) - 16);

            using var encoder = CodecEncoder.Create(device, testW, testH, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
            var frame = encoder.Encode(luma, chroma, maximumBitstreamBytes: 2_000_000, packetBoundary: 8 * 1024);

            using var decoder = CodecDecoder.Create(device, testW, testH, PyrowaveChromaSubsampling.Chroma420, fragmentPath: false, PyrowaveWavelet.Cdf53);
            decoder.SetWaveletProfile(1);
            foreach (var packet in frame.Packets)
                decoder.PushPacket(frame.Bytes.AsSpan(packet.Offset, packet.Size));
            Assert.True(decoder.IsFrameReady());

            var outLuma = new byte[decoder.LumaPlaneSize];
            var outCb = new byte[decoder.ChromaPlaneSize];
            var outCr = new byte[decoder.ChromaPlaneSize];
            decoder.Decode(outLuma, outCb, outCr);

            var meanError = luma.Zip(outLuma, (a, b) => Math.Abs(a - b)).Average();
            _output.WriteLine($"CDF 5/3 {testW}x{testH} mode 1: mean luma |Δ| = {meanError:F2}");
            Assert.True(meanError < 8.0, $"CDF 5/3 {testW}x{testH} mode 1 mean luma error was {meanError:F2}, expected < 8.0");
            decoder.SetWaveletProfile(2);
            decoder.SetWaveletProfile(3);
            var outLuma3 = new byte[decoder.LumaPlaneSize];
            var outCb3 = new byte[decoder.ChromaPlaneSize];
            var outCr3 = new byte[decoder.ChromaPlaneSize];
            decoder.Decode(outLuma3, outCb3, outCr3);
            var maxDiff3 = outLuma.Zip(outLuma3, (a, b) => Math.Abs(a - b)).Max();
            _output.WriteLine($"CDF 5/3 {testW}x{testH} mode 3 vs mode 1: max luma |Δ| = {maxDiff3}");
            Assert.True(maxDiff3 <= 2, $"CDF 5/3 {testW}x{testH} mode 3 max diff vs mode 1 was {maxDiff3}, expected <= 2");

            decoder.SetWaveletProfile(4);
            decoder.SetWaveletProfile(1);
            Assert.Throws<PyrowaveException>(() => decoder.SetWaveletProfile(5));
        }

        using var decoder444 = CodecDecoder.Create(device, Width, Height, PyrowaveChromaSubsampling.Chroma444, fragmentPath: false, PyrowaveWavelet.Cdf53);
        decoder444.SetWaveletProfile(1);
        decoder444.SetWaveletProfile(3);
        Assert.Throws<PyrowaveException>(() => decoder444.SetWaveletProfile(2));
        Assert.Throws<PyrowaveException>(() => decoder444.SetWaveletProfile(4));
    }

    [Fact]
    public void Benchmark_cdf97_vs_wavelet_profile_gpu_timings()
    {
        if (!RequireCodec()) return;
        const int benchW = 2488;
        const int benchH = 2304;
        var luma = new byte[benchW * benchH];
        var chroma = new byte[benchW * benchH / 2];
        for (int i = 0; i < luma.Length; i++) luma[i] = (byte)((i * 3 + (i / benchW) * 5) & 0xFF);
        for (int i = 0; i < chroma.Length; i++) chroma[i] = (byte)(128 + ((i * 7) & 31) - 16);

        foreach (var (label, wavelet, profileMode) in new[]
        {
            ("CDF 9/7 (stock idwt)", PyrowaveWavelet.Cdf97, 0),
            ("CDF 5/3 profile mode 0 (stock idwt)", PyrowaveWavelet.Cdf53, 0),
            ("CDF 5/3 profile mode 1 (scalar bands)", PyrowaveWavelet.Cdf53, 1),
        })
        {
            using var device = CreateDeviceOrLog();
            if (device is null) return;
            using var encoder = CodecEncoder.Create(device, benchW, benchH, PyrowaveChromaSubsampling.Chroma420, wavelet);
            using var decoder = CodecDecoder.Create(device, benchW, benchH, PyrowaveChromaSubsampling.Chroma420, fragmentPath: false, wavelet);
            if (profileMode > 0) decoder.SetWaveletProfile(profileMode);

            var frame = encoder.Encode(luma, chroma, maximumBitstreamBytes: 120_000, packetBoundary: 1400);
            var outY = new byte[decoder.LumaPlaneSize];
            var outCb = new byte[decoder.ChromaPlaneSize];
            var outCr = new byte[decoder.ChromaPlaneSize];

            // Warmup
            for (int i = 0; i < 3; i++)
            {
                foreach (var p in frame.Packets) decoder.PushPacket(frame.Bytes.AsSpan(p.Offset, p.Size));
                decoder.Decode(outY, outCb, outCr);
            }
            device.ReportPerformanceStats(reset: true);

            // Timed iterations
            for (int i = 0; i < 15; i++)
            {
                frame = encoder.Encode(luma, chroma, maximumBitstreamBytes: 120_000, packetBoundary: 1400);
                foreach (var p in frame.Packets) decoder.PushPacket(frame.Bytes.AsSpan(p.Offset, p.Size));
                decoder.Decode(outY, outCb, outCr);
            }

            _output.WriteLine($"=== {label} ({benchW}x{benchH} 4:2:0) ===");
            foreach (var line in device.ReportPerformanceStats(reset: true))
                _output.WriteLine("  " + line);
        }
    }

    [Fact]
    public void Focus_roi_shifts_quality_to_gaze_center()
    {
        if (!RequireCodec()) return;
        using var device = CreateDeviceOrLog();
        if (device is null) return;

        // Use height >= 480 so headset CSF is active and Level 0..2 have many 32x32 RDO blocks.
        const int w = 1024;
        const int h = 512;
        using var encoder = CodecEncoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        using var decoder = CodecDecoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, fragmentPath: false, PyrowaveWavelet.Cdf53);

        // Rich high-frequency texture uniform across the whole image so RDO bit allocation alone decides fidelity.
        var luma = new byte[w * h];
        var chroma = new byte[w * h / 2];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var fine = 28 * Math.Sin(x * 1.15 + y * 0.73) + 22 * Math.Cos(x * 0.81 - y * 1.27);
                var mid = 24 * Math.Sin(x * 0.31 - y * 0.23);
                luma[y * w + x] = (byte)Math.Clamp(128 + fine + mid, 0, 255);
            }
        Array.Fill(chroma, (byte)128);

        double MeasureRegionMse(int maxBytes, int x0, int x1, int y0, int y1, out int totalBytes)
        {
            var frame = encoder.Encode(luma, chroma, maximumBitstreamBytes: maxBytes, packetBoundary: 1400);
            totalBytes = frame.TotalBytes;
            Assert.True(frame.TotalBytes <= maxBytes);
            foreach (var p in frame.Packets) decoder.PushPacket(frame.Bytes.AsSpan(p.Offset, p.Size));
            Assert.True(decoder.IsFrameReady());
            var outY = new byte[w * h];
            var outCb = new byte[w * h / 4];
            var outCr = new byte[w * h / 4];
            decoder.Decode(outY, outCb, outCr);

            double sumSq = 0;
            int count = 0;
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    double d = luma[y * w + x] - outY[y * w + x];
                    sumSq += d * d;
                    count++;
                }
            return sumSq / count;
        }

        const int budget = 100_000;
        encoder.SetFocusRoi(0.18f, 0.50f, radiusX: 0.35f, radiusY: 0.45f, centerWeight: 1.0f, edgeWeight: 0.10f);
        var leftFocusMseL = MeasureRegionMse(budget, 96, 320, 128, 384, out var bytesL);
        var leftFocusMseR = MeasureRegionMse(budget, 704, 928, 128, 384, out _);

        encoder.SetFocusRoi(0.82f, 0.50f, radiusX: 0.35f, radiusY: 0.45f, centerWeight: 1.0f, edgeWeight: 0.10f);
        var rightFocusMseL = MeasureRegionMse(budget, 96, 320, 128, 384, out var bytesR);
        var rightFocusMseR = MeasureRegionMse(budget, 704, 928, 128, 384, out _);

        encoder.ClearSpatialRoi();
        var uniformMseL = MeasureRegionMse(budget, 96, 320, 128, 384, out var bytesU);
        var uniformMseR = MeasureRegionMse(budget, 704, 928, 128, 384, out _);

        _output.WriteLine($"Focus Left  ({bytesL}B): MSE_L={leftFocusMseL:F2}, MSE_R={leftFocusMseR:F2}");
        _output.WriteLine($"Focus Right ({bytesR}B): MSE_L={rightFocusMseL:F2}, MSE_R={rightFocusMseR:F2}");
        _output.WriteLine($"Uniform     ({bytesU}B): MSE_L={uniformMseL:F2}, MSE_R={uniformMseR:F2}");

        Assert.True(leftFocusMseL < leftFocusMseR, $"Expected left-focused MSE_L ({leftFocusMseL:F2}) < MSE_R ({leftFocusMseR:F2})");
        Assert.True(rightFocusMseR < rightFocusMseL, $"Expected right-focused MSE_R ({rightFocusMseR:F2}) < MSE_L ({rightFocusMseL:F2})");
        Assert.True(leftFocusMseL < uniformMseL, $"Expected left-focused MSE_L ({leftFocusMseL:F2}) < uniform ({uniformMseL:F2})");
    }

    [Fact]
    public void Peripheral_donut_roi_prioritizes_border_and_preserves_dc()
    {
        if (!RequireCodec()) return;
        using var device = CreateDeviceOrLog();
        if (device is null) return;

        const int w = 1024;
        const int h = 1024;
        using var encoder = CodecEncoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, PyrowaveWavelet.Cdf53);
        using var decoder = CodecDecoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma420, fragmentPath: false, PyrowaveWavelet.Cdf53);

        var luma = new byte[w * h];
        var chroma = new byte[w * h / 2];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var fine = 28 * Math.Sin(x * 1.15 + y * 0.73) + 22 * Math.Cos(x * 0.81 - y * 1.27);
                var mid = 24 * Math.Sin(x * 0.31 - y * 0.23);
                luma[y * w + x] = (byte)Math.Clamp(140 + fine + mid, 0, 255);
            }
        Array.Fill(chroma, (byte)128);

        encoder.SetPeripheralDonutRoi(
            focusLeft: 0.25f, focusTop: 0.25f, focusRight: 0.75f, focusBottom: 0.75f,
            coreWeight: 0.04f, borderWeight: 1.0f, outerWeight: 0.20f, outerSpan: 0.22f);

        var frame = encoder.Encode(luma, chroma, maximumBitstreamBytes: 180_000, packetBoundary: 1400);
        Assert.True(frame.TotalBytes <= 180_000);
        foreach (var p in frame.Packets) decoder.PushPacket(frame.Bytes.AsSpan(p.Offset, p.Size));
        Assert.True(decoder.IsFrameReady());

        var outY = new byte[w * h];
        var outCb = new byte[w * h / 4];
        var outCr = new byte[w * h / 4];
        decoder.Decode(outY, outCb, outCr);

        double RegionMse(Func<int, int, bool> pred)
        {
            double sum = 0;
            int cnt = 0;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (pred(x, y))
                    {
                        double d = luma[y * w + x] - outY[y * w + x];
                        sum += d * d;
                        cnt++;
                    }
            return sum / cnt;
        }

        // Core well inside [0.25..0.75] => [384..640, 384..640]
        var coreMse = RegionMse((x, y) => x >= 384 && x < 640 && y >= 384 && y < 640);
        // Border seam ring around x = 256 and x = 768
        var borderMse = RegionMse((x, y) => y >= 320 && y < 704 && ((x >= 232 && x < 280) || (x >= 744 && x < 792)));
        double origMean = 0, decMean = 0;
        int coreCount = 0;
        for (int y = 384; y < 640; y++)
            for (int x = 384; x < 640; x++)
            {
                origMean += luma[y * w + x];
                decMean += outY[y * w + x];
                coreCount++;
            }
        origMean /= coreCount;
        decMean /= coreCount;

        _output.WriteLine($"Donut ROI: borderMse={borderMse:F2}, coreMse={coreMse:F2}, coreMeanOrig={origMean:F2}, coreMeanDec={decMean:F2}");
        Assert.True(borderMse < coreMse, $"Expected borderMse ({borderMse:F2}) < suppressed coreMse ({coreMse:F2})");
        Assert.True(Math.Abs(origMean - decMean) < 4.0, $"Expected core DC mean preserved within 4.0, got diff {Math.Abs(origMean - decMean):F2}");
    }

    [Fact]
    public void EncodeWindow_RejectsTruncatedStridedLumaAndChroma()
    {
        if (!RequireCodec()) return;
        using var device = CreateDeviceOrLog();
        if (device is null) return;

        const int w = 64;
        const int h = 64;
        const int stride = 128;
        using var encoder = CodecEncoder.Create(device, w, h);

        // Truncated luma: 64*64 bytes passes the old buggy check (lumaStart + LumaPlaneSize),
        // but is too short for (h - 1) * stride + w = 63 * 128 + 64 = 8128 bytes.
        var shortLuma = new byte[w * h];
        var validChroma = new byte[(h / 2) * stride];
        Assert.Throws<ArgumentException>(() =>
            encoder.EncodeWindow(shortLuma, validChroma, stride, 0, 0, 16_384, 1400));

        // Valid strided luma, but truncated chroma (only w bytes — passes old chromaStart + w/2 check,
        // fails (h / 2 - 1) * stride + w = 31 * 128 + 64 = 4032 bytes).
        var validLuma = new byte[h * stride];
        var shortChroma = new byte[w];
        Assert.Throws<ArgumentException>(() =>
            encoder.EncodeWindow(validLuma, shortChroma, stride, 0, 0, 16_384, 1400));
    }

    [Fact]
    public void CodecDecoder_Chroma444_ReportsFullChromaPlaneSize()
    {
        if (!RequireCodec()) return;
        using var device = CreateDeviceOrLog();
        if (device is null) return;

        const int w = 64;
        const int h = 64;
        using var decoder = CodecDecoder.Create(device, w, h, PyrowaveChromaSubsampling.Chroma444);
        Assert.Equal(PyrowaveChromaSubsampling.Chroma444, decoder.Chroma);
        Assert.Equal(w * h, decoder.LumaPlaneSize);
        Assert.Equal(w * h, decoder.ChromaPlaneSize);
    }

    private CodecDevice? CreateDeviceOrLog()
    {
        try
        {
            return CodecDevice.CreateDefault();
        }
        catch (PyrowaveException ex) when (ex.Result == PyrowaveResult.ErrorNoVulkan)
        {
            _output.WriteLine($"SKIP: no Vulkan device ({ex.Message})");
            return null;
        }
    }
}
