using System.Diagnostics;
using System.Globalization;
using System.Text;
using PyrolinkVR.Codec;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Codec.Tests;

/// <summary>
/// Automated performance and image-quality benchmark suite for wavelet modes and
/// zero-allocation foveated streaming encoding on PC Vulkan GPUs.
/// </summary>
/// <remarks>
/// These run in their own collection with parallelization disabled. They are the only
/// tests in the suite that hold a GPU device for seconds at a time, and letting them
/// share a test host with the unit tests means device creation competes with other
/// collections' GPU work — which is how a benchmark fails for a reason that has nothing
/// to do with the codec. Serializing them costs a few seconds and removes that class.
/// </remarks>
[Collection(BenchmarkCollection.Name)]
public sealed class BenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public BenchmarkTests(ITestOutputHelper output) => _output = output;

    private sealed record BenchmarkMode(string Name, PyrowaveWavelet Wavelet, bool FragmentPath, int WaveletProfileMode);

    private static readonly BenchmarkMode[] WaveletModes =
    [
        new("CDF97-frag",  PyrowaveWavelet.Cdf97, FragmentPath: true,  WaveletProfileMode: 0),
        new("CDF53-profile-m0", PyrowaveWavelet.Cdf53, FragmentPath: false, WaveletProfileMode: 0),
        new("CDF53-profile-m1", PyrowaveWavelet.Cdf53, FragmentPath: false, WaveletProfileMode: 1),
    ];

    [Fact]
    [Trait("Category", "Benchmark")]
    public void WaveletComparison_SpeedAndQuality()
    {
        if (!NativeCodecAvailability.IsAvailable)
        {
            _output.WriteLine($"SKIPPED: {NativeCodecAvailability.SkipMessage}");
            return;
        }

        if (NativeCodecAvailability.NoGpu(_output)) return;
        using var device = CodecDevice.CreateForGpuEncoding();
        Assert.True(device.SupportsGpuEncoding, "GPU encoding device required for benchmark.");

        var cases = new (string Label, int Width, int Height, int Mbps)[]
        {
            ("Periph 1036x960  @ 30 Mbps", 1036, 960, 30),
            ("Focus  2130x2304 @ 90 Mbps", 2130, 2304, 90),
            ("Focus  2488x2304 @ 63 Mbps", 2488, 2304, 63),
            ("Focus  2488x2304 @150 Mbps", 2488, 2304, 150),
        };

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("| Case | Mode | Enc ms (p50) | Dec ms (p50) | Total ms | Size KB | PSNR Y dB | PSNR Cb dB | PSNR Cr dB | Band Max dY |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|");

        const int warmup = 4;
        const int iterations = 15;
        const int packetBoundary = 1368;

        foreach (var (label, width, height, mbps) in cases)
        {
            var (yRef, cbRef, crRef, cbcrInterleaved, bandTargets) = BuildVrPatternNv12(width, height);
            using var canvas = GpuCanvas.Upload(device, width, height, yRef, cbcrInterleaved);

            var budgetBytes = (int)((long)mbps * 1_000_000 / 8 / 90);
            var decY = new byte[width * height];
            var decCb = new byte[(width / 2) * (height / 2)];
            var decCr = new byte[(width / 2) * (height / 2)];

            foreach (var mode in WaveletModes)
            {
                using var encoder = CodecEncoder.Create(device, width, height, PyrowaveChromaSubsampling.Chroma420, mode.Wavelet);
                using var decoder = CodecDecoder.Create(device, width, height, PyrowaveChromaSubsampling.Chroma420, mode.FragmentPath, mode.Wavelet);
                if (mode.WaveletProfileMode > 0)
                    decoder.SetWaveletProfile(mode.WaveletProfileMode);

                var encTimes = new double[iterations];
                var decTimes = new double[iterations];
                var lastSize = 0;

                for (var i = 0; i < warmup + iterations; i++)
                {
                    var t0 = Stopwatch.GetTimestamp();
                    var encoded = encoder.EncodeGpu(canvas, budgetBytes, packetBoundary);
                    var encMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

                    var t1 = Stopwatch.GetTimestamp();
                    foreach (var pkt in encoded.Packets)
                        decoder.PushPacket(encoded.Bytes.AsSpan(pkt.Offset, pkt.Size));
                    Assert.True(decoder.IsFrameReady(allowPartialFrame: false), $"{mode.Name} decoder not ready at {width}x{height}");
                    decoder.Decode(decY, decCb, decCr);
                    var decMs = (Stopwatch.GetTimestamp() - t1) * 1000.0 / Stopwatch.Frequency;

                    if (i >= warmup)
                    {
                        encTimes[i - warmup] = encMs;
                        decTimes[i - warmup] = decMs;
                        lastSize = encoded.TotalBytes;
                    }
                }

                var psnrY = ComputePsnr(yRef, decY);
                var psnrCb = ComputePsnr(cbRef, decCb);
                var psnrCr = ComputePsnr(crRef, decCr);
                var maxBandDelta = Max512BandMeanDelta(decY, width, height, bandTargets);

                Array.Sort(encTimes);
                Array.Sort(decTimes);
                var encP50 = encTimes[iterations / 2];
                var decP50 = decTimes[iterations / 2];

                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2:F3} | {3:F3} | {4:F3} | {5:F1} | {6:F2} | {7:F2} | {8:F2} | {9:F1} |",
                    label, mode.Name, encP50, decP50, encP50 + decP50, lastSize / 1024.0, psnrY, psnrCb, psnrCr, maxBandDelta));

                // Quality & regression guardrails: catch dropped LL bands or severe distortion.
                // The table is written before rethrowing so a failure reports the numbers that
                // tripped it; without this the only output is the assert message, which says
                // what failed but not what the rest of the run looked like.
                try
                {
                    Assert.True(psnrY >= 30.0, $"{mode.Name} @ {label}: PSNR Y too low ({psnrY:F2} dB)");
                    Assert.True(maxBandDelta <= 6.0, $"{mode.Name} @ {label}: 512-row band delta too large ({maxBandDelta:F2}, grey-bar regression?)");
                }
                catch (Xunit.Sdk.XunitException)
                {
                    _output.WriteLine(sb.ToString());
                    throw;
                }
            }
        }

        _output.WriteLine(sb.ToString());
    }

    [Fact]
    [Trait("Category", "Benchmark")]
    public void FoveatedStreamingZeroAllocEncode_ThroughputBenchmark()
    {
        if (!NativeCodecAvailability.IsAvailable)
        {
            _output.WriteLine($"SKIPPED: {NativeCodecAvailability.SkipMessage}");
            return;
        }

        if (NativeCodecAvailability.NoGpu(_output)) return;
        using var device = CodecDevice.CreateForGpuEncoding();
        Assert.True(device.SupportsGpuEncoding, "GPU encoding device required for benchmark.");

        const int eyeW = 5532;
        const int eyeH = 5120;
        const int canvasW = eyeW * 2;
        const int canvasH = eyeH;
        const int periphW = 1036;
        const int periphH = 960;
        const int focusW = 2488;
        const int focusH = 2304;
        const int periphCap = 45_000;
        const int focusCap = 140_000;
        const int packetBoundary = 1368;

        var bgra = new byte[canvasW * canvasH * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            var x = (i / 4) % canvasW;
            var y = (i / 4) / canvasW;
            bgra[i + 0] = (byte)((x * 3 + y) & 0xFF);
            bgra[i + 1] = (byte)((y * 5 + (x >> 2)) & 0xFF);
            bgra[i + 2] = (byte)(((x ^ y) * 7) & 0xFF);
            bgra[i + 3] = 255;
        }

        using var gpuCanvas = GpuCanvas.UploadBgra(device, canvasW, canvasH, bgra);

        foreach (var wavelet in new[] { PyrowaveWavelet.Cdf97, PyrowaveWavelet.Cdf53 })
        {
            using var p0 = CodecEncoder.Create(device, periphW, periphH, PyrowaveChromaSubsampling.Chroma420, wavelet);
            using var p1 = CodecEncoder.Create(device, periphW, periphH, PyrowaveChromaSubsampling.Chroma420, wavelet);
            using var f0 = CodecEncoder.Create(device, focusW, focusH, PyrowaveChromaSubsampling.Chroma420, wavelet);
            using var f1 = CodecEncoder.Create(device, focusW, focusH, PyrowaveChromaSubsampling.Chroma420, wavelet);

            var bufs = new[]
            {
                new byte[8 + periphCap],
                new byte[8 + periphCap],
                new byte[8 + focusCap],
                new byte[8 + focusCap],
            };

            const int offX = (eyeW - focusW) / 2 & ~1;
            const int offY = (eyeH - focusH) / 2 & ~1;
            const int warmup = 3;
            const int frames = 10;

            var legacyTimes = new double[frames];
            long legacyAllocBytes = 0;
            for (var i = 0; i < warmup + frames; i++)
            {
                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var t0 = Stopwatch.GetTimestamp();
                var e0 = p0.EncodeGpuView(gpuCanvas, 0, 0, periphCap, packetBoundary, sourceWidth: eyeW, sourceHeight: eyeH);
                var e1 = p1.EncodeGpuView(gpuCanvas, eyeW, 0, periphCap, packetBoundary, sourceWidth: eyeW, sourceHeight: eyeH);
                var e2 = f0.EncodeGpuView(gpuCanvas, offX, offY, focusCap, packetBoundary, sourceWidth: focusW, sourceHeight: focusH);
                var e3 = f1.EncodeGpuView(gpuCanvas, eyeW + offX, offY, focusCap, packetBoundary, sourceWidth: focusW, sourceHeight: focusH);
                var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                _ = e0.TotalBytes + e1.TotalBytes + e2.TotalBytes + e3.TotalBytes;
                if (i >= warmup)
                {
                    legacyTimes[i - warmup] = ms;
                    legacyAllocBytes += allocDelta;
                }
            }

            var zeroAllocTimes = new double[frames];
            long zeroAllocBytes = 0;
            for (var i = 0; i < warmup + frames; i++)
            {
                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var t0 = Stopwatch.GetTimestamp();
                var b0 = p0.EncodeGpuViewInto(gpuCanvas, 0, 0, periphCap, packetBoundary, bufs[0], 8, sourceWidth: eyeW, sourceHeight: eyeH);
                var b1 = p1.EncodeGpuViewInto(gpuCanvas, eyeW, 0, periphCap, packetBoundary, bufs[1], 8, sourceWidth: eyeW, sourceHeight: eyeH);
                var b2 = f0.EncodeGpuViewInto(gpuCanvas, offX, offY, focusCap, packetBoundary, bufs[2], 8, sourceWidth: focusW, sourceHeight: focusH);
                var b3 = f1.EncodeGpuViewInto(gpuCanvas, eyeW + offX, offY, focusCap, packetBoundary, bufs[3], 8, sourceWidth: focusW, sourceHeight: focusH);
                var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                Assert.True(b0 > 0 && b1 > 0 && b2 > 0 && b3 > 0);
                if (i >= warmup)
                {
                    zeroAllocTimes[i - warmup] = ms;
                    zeroAllocBytes += allocDelta;
                }
            }

            Array.Sort(legacyTimes);
            Array.Sort(zeroAllocTimes);
            _output.WriteLine(
                $"FoveatedStreaming {wavelet} (canvas {canvasW}x{canvasH}): " +
                $"legacy p50={legacyTimes[frames / 2]:F3}ms alloc={legacyAllocBytes / (double)frames / 1024.0:F1}KB/frame | " +
                $"zero-alloc p50={zeroAllocTimes[frames / 2]:F3}ms alloc={zeroAllocBytes / (double)frames:F0}B/frame");

            Assert.Equal(0, zeroAllocBytes);
        }
    }

    private static (byte[] Y, byte[] Cb, byte[] Cr, byte[] InterleavedCbCr, int[] BandTargets) BuildVrPatternNv12(int width, int height)
    {
        var y = new byte[width * height];
        var cw = width / 2;
        var ch = height / 2;
        var cb = new byte[cw * ch];
        var cr = new byte[cw * ch];
        var interleaved = new byte[cw * ch * 2];

        var bands = Math.Min(16, height / 512 + 1);
        var bandTargets = new int[bands];
        var bandSums = new long[bands];
        var bandCounts = new long[bands];
        for (var b = 0; b < bands; b++)
            bandTargets[b] = 36 + (bands > 1 ? b * 176 / (bands - 1) : 0);

        for (var py = 0; py < height; py++)
        {
            var band = Math.Min(py / 512, bands - 1);
            var baseY = bandTargets[band];
            var rowOff = py * width;
            for (var px = 0; px < width; px++)
            {
                // Textured detail (grid + smooth wave + micro-contrast) centered around each 512-row band target.
                var ripple = ((px % 32 == 0 || py % 32 == 0) ? 14 : 0) - 7 + ((px + py) & 7) - 3;
                var val = (byte)Math.Clamp(baseY + ripple, 0, 255);
                y[rowOff + px] = val;
                bandSums[band] += val;
                bandCounts[band]++;
            }
        }
        for (var b = 0; b < bands; b++)
            bandTargets[b] = (int)Math.Round((double)bandSums[b] / Math.Max(1, bandCounts[b]));

        for (var cy = 0; cy < ch; cy++)
        {
            for (var cx = 0; cx < cw; cx++)
            {
                var idx = cy * cw + cx;
                var u = (byte)Math.Clamp(128 + ((cx * 9 + cy * 3) % 61) - 30, 16, 240);
                var v = (byte)Math.Clamp(128 + ((cx * 5 - cy * 7 + 300) % 61) - 30, 16, 240);
                cb[idx] = u;
                cr[idx] = v;
                interleaved[idx * 2] = u;
                interleaved[idx * 2 + 1] = v;
            }
        }

        return (y, cb, cr, interleaved, bandTargets);
    }

    private static double ComputePsnr(byte[] expected, byte[] actual)
    {
        double sse = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            var d = expected[i] - actual[i];
            sse += d * d;
        }
        var mse = sse / expected.Length;
        return mse <= 1e-9 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
    }

    private static double Max512BandMeanDelta(byte[] yPlane, int width, int height, int[] targets)
    {
        double maxDelta = 0;
        for (var b = 0; b < targets.Length; b++)
        {
            var y0 = b * 512;
            var y1 = Math.Min(height, y0 + 512);
            if (y0 >= height) break;
            long sum = 0;
            long count = 0;
            for (var py = y0; py < y1; py += 2)
            {
                var rowOff = py * width;
                for (var px = 0; px < width; px += 4)
                {
                    sum += yPlane[rowOff + px];
                    count++;
                }
            }
            var mean = (double)sum / Math.Max(1, count);
            var delta = Math.Abs(mean - targets[b]);
            if (delta > maxDelta) maxDelta = delta;
        }
        return maxDelta;
    }

    [Fact]
    [Trait("Category", "Benchmark")]
    public void FoveatedStreamingBatchedEncode_ThroughputBenchmark()
    {
        if (NativeCodecAvailability.NoGpu(_output)) return;
        using var device = CodecDevice.CreateForGpuEncoding();
        Assert.True(device.SupportsGpuEncoding, "GPU encoding device required for benchmark.");

        const int eyeW = 5532;
        const int eyeH = 5120;
        const int canvasW = eyeW * 2;
        const int canvasH = eyeH;
        const int periphW = 1036;
        const int periphH = 960;
        const int focusW = 2488;
        const int focusH = 2304;
        const int periphCap = 45_000;
        const int focusCap = 140_000;
        const int packetBoundary = 1368;

        var bgra = new byte[canvasW * canvasH * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            var x = (i / 4) % canvasW;
            var y = (i / 4) / canvasW;
            bgra[i + 0] = (byte)((x * 3 + y) & 0xFF);
            bgra[i + 1] = (byte)((y * 5 + (x >> 2)) & 0xFF);
            bgra[i + 2] = (byte)(((x ^ y) * 7) & 0xFF);
            bgra[i + 3] = 255;
        }

        using var gpuCanvas = GpuCanvas.UploadBgra(device, canvasW, canvasH, bgra);
        const int offX = (eyeW - focusW) / 2 & ~1;
        const int offY = (eyeH - focusH) / 2 & ~1;
        const int warmup = 4;
        const int frames = 16;

        foreach (var wavelet in new[] { PyrowaveWavelet.Cdf53, PyrowaveWavelet.Cdf97 })
        {
            using var p0 = CodecEncoder.Create(device, periphW, periphH, PyrowaveChromaSubsampling.Chroma420, wavelet);
            using var p1 = CodecEncoder.Create(device, periphW, periphH, PyrowaveChromaSubsampling.Chroma420, wavelet);
            using var f0 = CodecEncoder.Create(device, focusW, focusH, PyrowaveChromaSubsampling.Chroma420, wavelet);
            using var f1 = CodecEncoder.Create(device, focusW, focusH, PyrowaveChromaSubsampling.Chroma420, wavelet);

            var bufs = new[]
            {
                new byte[8 + periphCap],
                new byte[8 + periphCap],
                new byte[8 + focusCap],
                new byte[8 + focusCap],
            };
            var focusItems = new CodecEncoder.GpuViewBatchItem[]
            {
                new(f0, offX, offY, focusCap, focusW, focusH),
                new(f1, eyeW + offX, offY, focusCap, focusW, focusH),
            };
            var periphItems = new CodecEncoder.GpuViewBatchItem[]
            {
                new(p0, 0, 0, periphCap, eyeW, eyeH),
                new(p1, eyeW, 0, periphCap, eyeW, eyeH),
            };

            var seqTimes = new double[frames];
            for (var i = 0; i < warmup + frames; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                f0.StartEncodeGpuView(gpuCanvas, offX, offY, focusCap, focusW, focusH);
                f1.StartEncodeGpuView(gpuCanvas, eyeW + offX, offY, focusCap, focusW, focusH);
                p0.StartEncodeGpuView(gpuCanvas, 0, 0, periphCap, eyeW, eyeH);
                p1.StartEncodeGpuView(gpuCanvas, eyeW, 0, periphCap, eyeW, eyeH);
                var b2 = f0.FinishPacketizeInto(focusCap, packetBoundary, bufs[2], 8);
                var b3 = f1.FinishPacketizeInto(focusCap, packetBoundary, bufs[3], 8);
                var b0 = p0.FinishPacketizeInto(periphCap, packetBoundary, bufs[0], 8);
                var b1 = p1.FinishPacketizeInto(periphCap, packetBoundary, bufs[1], 8);
                var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                Assert.True(b0 > 0 && b1 > 0 && b2 > 0 && b3 > 0);
                if (i >= warmup) seqTimes[i - warmup] = ms;
            }

            var batchTimes = new double[frames];
            long batchAllocBytes = 0;
            for (var i = 0; i < warmup + frames; i++)
            {
                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var t0 = Stopwatch.GetTimestamp();
                CodecEncoder.StartEncodeGpuViewBatch(gpuCanvas, focusItems);
                CodecEncoder.StartEncodeGpuViewBatch(gpuCanvas, periphItems);
                var b2 = f0.FinishPacketizeInto(focusCap, packetBoundary, bufs[2], 8);
                var b3 = f1.FinishPacketizeInto(focusCap, packetBoundary, bufs[3], 8);
                var b0 = p0.FinishPacketizeInto(periphCap, packetBoundary, bufs[0], 8);
                var b1 = p1.FinishPacketizeInto(periphCap, packetBoundary, bufs[1], 8);
                var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                Assert.True(b0 > 0 && b1 > 0 && b2 > 0 && b3 > 0);
                if (i >= warmup)
                {
                    batchTimes[i - warmup] = ms;
                    batchAllocBytes += allocDelta;
                }
            }

            Array.Sort(seqTimes);
            Array.Sort(batchTimes);
            _output.WriteLine(
                $"FoveatedStreamingBatch {wavelet} (canvas {canvasW}x{canvasH}): " +
                $"4-submit p50={seqTimes[frames / 2]:F3}ms | 2-batch p50={batchTimes[frames / 2]:F3}ms | alloc={batchAllocBytes / (double)frames:F0}B/frame");
            Assert.Equal(0, batchAllocBytes);
        }
    }
}
