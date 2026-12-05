using System.Diagnostics;
using PyrolinkVR.Codec;
using PyrolinkVR.Codec.Bench;

// Benchmarks the real native codec at target VR panel canvases.
// Measures PC-side encode/decode cost per frame.
//
// Exit codes: 0 = measured, 1 = runtime failure, 2 = codec not built, 3 = no Vulkan.

const int DefaultFrames = 60;
const int DefaultWarmup = 5;
const int DefaultMbps = 500;      // Nominal Wi-Fi wire-rate target
const int DefaultPacketBytes = 1400;
const int FrameRate = 90;         // both headsets' panel rate

if (args.Contains("--list"))
{
    Console.WriteLine("Known canvases:");
    foreach (var c in BenchCanvas.All)
        Console.WriteLine($"  {c.Name,-22} {c.Width}x{c.Height}  {c.Note}");
    return 0;
}

int width = 0, height = 0;
string canvasName = "(custom)";
string canvasNote = "";
string? canvasArg = null;
int frames = DefaultFrames, warmup = DefaultWarmup, mbps = DefaultMbps, packetBytes = DefaultPacketBytes;
var gpuPath = true;
var noise = false;
var accountBitstream = false;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--bitstream":
            accountBitstream = true;
            break;
        case "--canvas" when i + 1 < args.Length:
            canvasArg = args[++i];
            break;
        case "--frames" when i + 1 < args.Length:
            frames = int.Parse(args[++i]);
            break;
        case "--warmup" when i + 1 < args.Length:
            warmup = int.Parse(args[++i]);
            break;
        case "--cap-mbps" when i + 1 < args.Length:
            mbps = int.Parse(args[++i]);
            break;
        case "--packet" when i + 1 < args.Length:
            packetBytes = int.Parse(args[++i]);
            break;
        case "--noise":
            noise = true;
            break;
        case "--cpu-path":
            gpuPath = false;
            break;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[i]} (try --list)");
            return 1;
    }
}

if (canvasArg is not null)
{
    var known = BenchCanvas.All.FirstOrDefault(c => c.Name == canvasArg);
    if (known.Name is not null)
    {
        width = known.Width;
        height = known.Height;
        canvasName = known.Name;
        canvasNote = known.Note;
    }
    else if (!TryParseSize(canvasArg, out width, out height))
    {
        Console.Error.WriteLine($"--canvas must be a known name (see --list) or WxH, got: {canvasArg}");
        return 1;
    }
}

if (!NativeCodecLocator.IsAvailable)
{
    Console.Error.WriteLine("Native codec not built. Run scripts\\build-codec.ps1 first.");
    return 2;
}

Console.WriteLine("PyrolinkVR codec bench");
Console.WriteLine($"  codec: {NativeCodecLocator.Path}");

CodecDevice device;
try
{
    // GPU-resident by default: the CPU path measures PCIe staging, not the encoder.
    // --cpu-path keeps the staging path measurement available for comparison.
    device = gpuPath ? CodecDevice.CreateForGpuEncoding() : CodecDevice.CreateDefault();
}
catch (PyrowaveException ex) when (ex.Result == PyrowaveResult.ErrorNoVulkan)
{
    Console.Error.WriteLine($"No usable Vulkan device: {ex.Message}");
    return 3;
}
using (device)
{
    // PFD MR's per-eye canvas is odd in width; 4:2:0 needs even, so pad by one column
    // and say so. The padded pixel is never part of the reported bpp arithmetic.
    var encodeW = width + (width & 1);
    if (encodeW != width)
        canvasNote += " Width padded to even for 4:2:0.";

    Console.WriteLine($"  canvas: {canvasName} {width}x{height}  {canvasNote}".TrimEnd());
    Console.Write(SyntheticFrame.Describe(encodeW, height, noise));

    var frameBudgetBytes = (long)mbps * 1_000_000 / 8 / FrameRate;
    Console.WriteLine($"  rate control: {mbps} Mbps cap -> {frameBudgetBytes:N0} bytes/frame at {FrameRate} Hz; packet boundary {packetBytes} B");
    Console.WriteLine($"  warmup {warmup} frames, measured {frames} frames");
    Console.WriteLine("  note: PC-side Vulkan device numbers only — headset-SoC decode requires a device run.");
    Console.WriteLine();

    var (luma, cbcr) = SyntheticFrame.BuildNv12(encodeW, height, noise);
    var outLuma = new byte[encodeW * height];
    var outCb = new byte[encodeW * height / 4];
    var outCr = new byte[encodeW * height / 4];

    using var encoder = CodecEncoder.Create(device, encodeW, height);
    using var decoder = CodecDecoder.Create(device, encodeW, height);

        // Upload once, encode many: the difference between measuring the encoder and
        // measuring PCIe. GpuCanvas.Upload is timed separately and reported as setup cost.
        GpuCanvas? canvas = null;
        if (gpuPath)
        {
            if (!device.SupportsGpuEncoding)
            {
                Console.Error.WriteLine("Device has no GPU support; use --cpu-path.");
                return 3;
            }
            var uploadStart = Stopwatch.GetTimestamp();
            canvas = GpuCanvas.Upload(device, encodeW, height, luma, cbcr);
            var uploadMs = (Stopwatch.GetTimestamp() - uploadStart) * 1000.0 / Stopwatch.Frequency;
            Console.WriteLine($"  GPU-resident: planes uploaded once in {uploadMs:F2} ms; per-frame cost excludes it");
        }
        else
        {
            Console.WriteLine("  CPU path: every frame allocates and uploads its planes (measures PCIe, not encode)");
        }
        using var canvasLifetime = canvas;

            // Report both numbers: the product call returns a packetised frame (that is what a
            // caller wants), while codec/gpu-encode-bench packetises once outside its timing.
            // At 4K the difference is several ms because packetisation allocates a cap-sized
            // buffer (~694 kB at 500 Mbps) every frame, so a single figure is ambiguous.
        
    var encodeTimes = new double[frames];
            var pushTimes = new double[frames];
            var decodeTimes = new double[frames];
            var roundTripTimes = new double[frames];
            var encodedSizes = new long[frames];
            var packetCounts = new int[frames];
            var account = accountBitstream ? new BitstreamAccount() : null;
            long freq = Stopwatch.Frequency;

            for (var n = -warmup; n < frames; n++)
            {
                var t0 = Stopwatch.GetTimestamp();
                            var frame = canvas is not null
                                ? encoder.EncodeGpu(canvas, (int)Math.Min(frameBudgetBytes, int.MaxValue), packetBytes)
                                : encoder.Encode(luma, cbcr, (int)Math.Min(frameBudgetBytes, int.MaxValue), packetBytes);
                            var t1 = Stopwatch.GetTimestamp();

                foreach (var packet in frame.Packets)
                    decoder.PushPacket(frame.Bytes.AsSpan(packet.Offset, packet.Size));
                var t2 = Stopwatch.GetTimestamp();

            if (!decoder.IsFrameReady())
                throw new InvalidOperationException("decoder not ready after all packets were pushed");
            decoder.Decode(outLuma, outCb, outCr);
            var t3 = Stopwatch.GetTimestamp();

            if (n >= 0)
            {
                encodeTimes[n] = (t1 - t0) * 1000.0 / freq;
                pushTimes[n] = (t2 - t1) * 1000.0 / freq;
                decodeTimes[n] = (t3 - t2) * 1000.0 / freq;
                roundTripTimes[n] = (t3 - t0) * 1000.0 / freq;
                encodedSizes[n] = frame.TotalBytes;
                packetCounts[n] = frame.Packets.Length;
                account?.Add(frame.Bytes.AsSpan(0, checked((int)frame.TotalBytes)));
            }
        }

        Console.WriteLine($"  {"",12}  {"p50",8}  {"p95",8}  {"p99",8}  {"max",8}   (ms/frame)");
        PrintRow("encode", encodeTimes);
        PrintRow("push", pushTimes);
        PrintRow("decode", decodeTimes);
        PrintRow("roundtrip", roundTripTimes);

    var meanSize = encodedSizes.Average();
    var meanPackets = packetCounts.Average();
    var bpp = meanSize * 8 / (double)((long)width * height);
    Console.WriteLine();
    Console.WriteLine($"  encoded: mean {meanSize:N0} B ({bpp:F2} bpp of {width * height / 1e6:F1} Mpx), {meanPackets:F0} packets/frame, cap {frameBudgetBytes:N0} B");
    Console.WriteLine($"  throughput at p50: encode {1000 / Percentile(encodeTimes, 50):F1} fps, decode {1000 / Percentile(decodeTimes, 50):F1} fps (budget at {FrameRate} Hz: {1000.0 / FrameRate:F2} ms/frame)");
        if (account is not null)
        {
            Console.WriteLine();
            Console.WriteLine("  E0 bitstream accounting (read-only; the synthetic frame is not game content,");
            Console.WriteLine("  so use the streamer's 'debug codec:' log lines for real-content numbers):");
            Console.WriteLine("  " + account.FormatReport($"{canvasName} @ {mbps} Mbps"));
        }
        if (canvas is not null)
            Console.WriteLine("  note: the encode row includes packetisation, which codec/gpu-encode-bench times separately; " +
                              "it allocates a cap-sized buffer and fills it each frame, so this row runs above the harness's pure-encode figure.");
        return 0;
    }

    static bool TryParseSize(string text, out int width, out int height)
{
    width = height = 0;
    var parts = text.Split('x');
    if (parts.Length != 2 || !int.TryParse(parts[0], out width) || !int.TryParse(parts[1], out height))
        return false;
    return width >= 2 && height >= 2;
}

static void PrintRow(string label, double[] times)
{
    Console.WriteLine($"  {label,12}  {Percentile(times, 50),8:F2}  {Percentile(times, 95),8:F2}  {Percentile(times, 99),8:F2}  {times.Max(),8:F2}");
}

static double Percentile(double[] sortedSource, double p)
{
    var sorted = (double[])sortedSource.Clone();
    Array.Sort(sorted);
    var idx = (int)Math.Ceiling(p / 100.0 * sorted.Length) - 1;
    return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
}