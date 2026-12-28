using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PyrolinkVR.Codec;
using PyrolinkVR.Encode;
using PyrolinkVR.Platform;
using PyrolinkVR.Transport;

// PyrolinkVR bring-up streamer.
//
//   pyrolinkvr-stream                 loopback self-test: both ends in one process
//   pyrolinkvr-stream --host          serve a viewer (pyrolinkvr-viewer) over the LAN
//   pyrolinkvr-stream --host --vr     serve stereo frames from the SteamVR driver (real VR)
//   pyrolinkvr-stream --list          describe what this machine supports
//
// Options: --seconds N (self-test duration), --bind <ip>, --port <n>, --fps N, --mbps N.
//
// Exit codes: 0 ok, 1 runtime failure, 2 native codec missing, 3 another streamer is running.

const int DefaultSeconds = 5;

// Mirror everything to %LOCALAPPDATA%\PyrolinkVR\logs\streamer.log. The per-stage timing
// line below is the only thing that attributes a slow frame to the game, the driver's
// readback, the pacing or the encoder, and it used to vanish with the console window.
using var consoleLog = ConsoleLog.Start();

if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("pyrolinkvr-stream [--host] [--vr] [--list] [--seconds N] [--bind <ip>] [--port <n>]");
    Console.WriteLine("  (no arguments)   loopback self-test, both ends in one process");
    Console.WriteLine("  --host           serve a viewer; run pyrolinkvr-viewer to connect");
    Console.WriteLine("  --vr             take stereo frames from the SteamVR driver instead of the desktop");
    Console.WriteLine("                   (requires the driver installed and SteamVR running)");
    Console.WriteLine("  --list           show codec, Vulkan and capture status");
    Console.WriteLine($"  --port           handshake port for --host (default {BringUpHandshake.DefaultPort})");    Console.WriteLine("  --fps N          frame rate to aim for");
    Console.WriteLine("  --mbps N         target wire rate");
    Console.WriteLine("  --peripheral-multiplier F   peripheral linear scale (0.10-1.00, default 0.30)");
    Console.WriteLine("  --focus-multiplier F        focus linear resolution multiplier (0.25-2.00, default 1.00)");
    Console.WriteLine("  --horizontal-focus-section F horizontal focus fraction (0.10-0.90, default 0.35)");
    Console.WriteLine("  --vertical-focus-section F   vertical focus fraction (0.10-0.90, default 0.35)");
    Console.WriteLine("  --focus F                   set both horizontal and vertical focus sections");
    Console.WriteLine("  --single-view    disable foveated streaming in VR mode (fall back to side-by-side)");
    return 0;
}

if (args.Contains("--list"))
{
    Console.WriteLine("PyrolinkVR bring-up streamer");
    Console.WriteLine($"  native codec:    {(CodecDevice.IsLibraryAvailable() ? "found" : "MISSING - see README.txt in your distribution, or scripts\\build-codec.ps1 in a source checkout")}");
    Console.WriteLine($"  library path:    {CodecDevice.ResolvedLibraryPath ?? "(none)"}");
    try
    {
        using var device = CodecDevice.CreateForGpuEncoding();
        Console.WriteLine($"  Vulkan:          available; GPU encoding {(device.SupportsGpuEncoding ? "supported" : "NOT supported")}");
    }
    catch (PyrowaveException ex)
    {
        Console.WriteLine($"  Vulkan:          unavailable ({ex.Result}): {ex.Message}");
    }

    var selection = ScreenCaptureFactory.CreateDesktop();
    using (selection.Capture)
    {
        Console.WriteLine(selection.Note is null
            ? $"  screen capture:  {selection.Width}x{selection.Height} via {selection.Capture.GetType().Name}"
            : $"  screen capture:  {selection.Width}x{selection.Height} ({selection.Note})");
    }
    return 0;
}

if (!CodecDevice.TryUseBuildTreeOutput())
{
    Console.Error.WriteLine(CodecDevice.MissingLibraryMessage);
    return 2;
}

var hostMode = args.Contains("--host");
var seconds = DefaultSeconds;
var bindAddress = IPAddress.Any;
var port = BringUpHandshake.DefaultPort;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--seconds" when i + 1 < args.Length:
            seconds = int.Parse(args[++i]);
            break;
        case "--port" when i + 1 < args.Length:
            port = int.Parse(args[++i]);
            break;
        case "--bind" when i + 1 < args.Length:
            if (!IPAddress.TryParse(args[++i], out var parsed))
            {
                Console.Error.WriteLine("--bind expects an IP address");
                return 1;
            }
            bindAddress = parsed;
            break;
    }
}

var options = StreamerOptions.Default;
var fps = options.FramesPerSecond;
var mbps = options.BitrateMbps;
var logLevel = options.LogLevel;
var viewSplit = PyrolinkVR.Video.ViewSplitSettings.Default;
static double ParseFraction(string s)
{
    var v = double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
    return v > 1.0 ? v / 100.0 : v;
}
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--fps" when i + 1 < args.Length:
            fps = int.Parse(args[++i]);
            break;
        case "--mbps" when i + 1 < args.Length:
            mbps = int.Parse(args[++i]);
            break;
        case "--focus" when i + 1 < args.Length:
            var f = ParseFraction(args[++i]);
            viewSplit = viewSplit with { FocusSectionX = f, FocusSectionY = f };
            break;
        case "--focus-x" or "--horizontal-focus-section" or "--horizontal_focus_section" when i + 1 < args.Length:
            viewSplit = viewSplit with { FocusSectionX = ParseFraction(args[++i]) };
            break;
        case "--focus-y" or "--vertical-focus-section" or "--vertical_focus_section" when i + 1 < args.Length:
            viewSplit = viewSplit with { FocusSectionY = ParseFraction(args[++i]) };
            break;
        case "--periph" or "--peripheral-multiplier" or "--peripheral_multiplier" when i + 1 < args.Length:
            viewSplit = viewSplit with { PeripheralScale = ParseFraction(args[++i]) };
            break;
        case "--focus-multiplier" or "--focus_multiplier" when i + 1 < args.Length:
            viewSplit = viewSplit with { FocusMultiplier = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture) };
            break;
        case "--log-level" when i + 1 < args.Length:
            logLevel = args[++i].Equals("debug", StringComparison.OrdinalIgnoreCase)
                ? StreamerLogLevel.Debug
                : StreamerLogLevel.Info;
            break;
    }
}
viewSplit = viewSplit.Clamped();
// Frame rate and bitrate are settable so the capture/quality trade can be made without a
// rebuild. The GPU path costs ~20 ms per frame at 3440x1440; the CPU fallback costs ~300 ms,
// where 60 Hz cannot be met and the shortfall appears as a low headset frame rate, not an error.
//
// --vr takes stereo frames from the SteamVR driver instead of mirroring the desktop. It is
// explicit because it is a different product: without it the stream is a wireless monitor.
var source = args.Contains("--vr") ? FrameSource.Vr : FrameSource.Desktop;
// On the VR path nothing here guesses the frame rate. The headset reports its real refresh
// rate with every pose (predictedDisplayPeriod), and the streamer adopts it as soon as the
// first pose arrives. This used to be a hardcoded 90, which was wrong for a headset set to
// 80 Hz and, because the coded-size budget derives from this number, inflated the budget and
// shrank the picture. Zero here means "use the headset's value".
if (source == FrameSource.Vr && !args.Contains("--fps")) fps = 0;
// Anything that divides by the frame rate needs a value that is never zero. The streamer
// adopts the headset's real rate once a pose arrives; this is only the pre-first-pose
// fallback, so the loop can run before the client says anything.
const int RateUnknownFallback = 90;
var rateHz = fps > 0 ? fps : RateUnknownFallback;
// Same reasoning for the wire rate. The 100 Mbps desktop default is 0.047 bpp at the VR
// canvas, which is far below the 0.25 bpp floor the codec documents as unsupported, so the
// picture is starved rather than merely low-bitrate. The Play For Dream MR recommended
// Wi-Fi 7 profile targets ~1500 Mbps; that is the VR default unless --mbps is given.
if (source == FrameSource.Vr && !args.Contains("--mbps")) mbps = 1500;
var foveatedStreaming = source == FrameSource.Vr && !args.Contains("--single-view");
var chroma444 = args.Contains("--444") && !args.Contains("--420") && !args.Contains("--no-444");
var enableAudio = hostMode && !args.Contains("--no-audio");
var codecArgIdx = Array.IndexOf(args, "--codec");
var videoCodec = PyrolinkVR.Video.VideoCodecCatalog.ParseOrDefault(
    codecArgIdx >= 0 && codecArgIdx + 1 < args.Length ? args[codecArgIdx + 1] : null);
options = options with { FramesPerSecond = fps, BitrateMbps = mbps, Source = source, FoveatedStreaming = foveatedStreaming, ViewSplit = viewSplit, Chroma444 = chroma444, EnableAudio = enableAudio, LogLevel = logLevel, VideoCodec = videoCodec };

return hostMode
    ? RunHostWithService(options, bindAddress, port, args)
    : RunLoopback(options, seconds, rateHz);

// ---------------------------------------------------------------------------------

static int RunHostWithService(StreamerOptions options, IPAddress bindAddress, int port, string[] args)
{
    // The tray app is the normal way to run the streamer, and it holds the discovery and
    // handshake ports for as long as it is resident. Without this check the second process
    // would bind discovery anyway (it sets ReuseAddress) and then fail on the handshake
    // socket with "Only one usage of each socket address", which says nothing about the
    // tray icon the user forgot was there.
    using var guard = SingleInstanceGuard.Acquire();
    if (!guard.IsAcquired)
    {
        Console.Error.WriteLine($"error: {SingleInstanceGuard.DescribeOwner(guard)}.");
        Console.Error.WriteLine("       The streamer is already accepting headset connections.");
        Console.Error.WriteLine("       Quit it from the notification-area icon, or run --list to inspect this machine.");
        return 3;
    }

    using var service = new HostSessionService();
    service.SetLogLevel(options.LogLevel);
    service.SetVideoCodec(options.VideoCodec);
    using var cts = new CancellationTokenSource();
    service.LogMessage += Console.WriteLine;
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    if (Console.IsInputRedirected)
    {
        var controlThread = new Thread(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested && Console.ReadLine() is { } cmdLine)
                {
                    if (cmdLine.Trim().Equals("stop", StringComparison.OrdinalIgnoreCase))
                    {
                        cts.Cancel();
                        break;
                    }
                    service.ApplyLiveCommand(cmdLine, out _);
                }
            }
            catch { }
        })
        {
            IsBackground = true,
            Name = "PyrolinkVR.LiveControl",
        };
        controlThread.Start();
    }

    var allowInsecureAutoApprove = args.Contains("--allow-insecure-auto-approve", StringComparer.OrdinalIgnoreCase);
    if (allowInsecureAutoApprove)
    {
        Console.Error.WriteLine("[SECURITY WARNING] --allow-insecure-auto-approve is enabled. Any LAN device can pair and connect.");
    }

    return service.RunBlocking(
        new HostSessionConfig(options, bindAddress, port, AutoApprovePairing: allowInsecureAutoApprove),
        cts.Token);
}

static int RunLoopback(StreamerOptions options, int seconds, int rateHz)
{
    // A fixed session id and an in-process key exchange: the subject here is the wire format
    // and the codec, not the handshake. Host mode uses the real over-the-network exchange.
    var clientKeys = SessionCrypto.GenerateKeyPair();
    var hostKeys = SessionCrypto.GenerateKeyPair();

    Console.WriteLine("PyrolinkVR bring-up loopback");
    Console.WriteLine("  session     x25519 exchanged in-process");

    int clientPort;
    using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        clientPort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

    using var streamer = BringUpStreamer.Create(
        options, new IPEndPoint(IPAddress.Loopback, clientPort), clientKeys.PublicKey,
        hostKeys.PrivateKey, hostKeys.PublicKey, out var note);
    // The decoder is sized to the CODED stream. With a downscale that is smaller than the
    // captured canvas, and a decoder built at the capture size rejects the bitstream.
    using var client = BringUpClient.Create(
        clientPort, clientKeys.PrivateKey, clientKeys.PublicKey, hostKeys.PublicKey,
        streamer.CodedWidth, streamer.CodedHeight);

    if (note is not null) Console.WriteLine($"  note        {note}");
    Console.WriteLine($"  canvas      {streamer.CanvasWidth}x{streamer.CanvasHeight} @ {rateHz} Hz, {options.BitrateMbps} Mbps");
    if (streamer.CodedWidth != streamer.CanvasWidth || streamer.CodedHeight != streamer.CanvasHeight)
        Console.WriteLine($"  coded       {streamer.CodedWidth}x{streamer.CodedHeight} (GPU downscale)");
    Console.WriteLine($"  receiving   127.0.0.1:{clientPort}");
    Console.WriteLine();

    var deadline = Stopwatch.GetTimestamp() + seconds * (long)Stopwatch.Frequency;
    long frames = 0, datagrams = 0, rejected = 0, decoded = 0, wireBytes = 0, encodedBytes = 0;
    double captureMs = 0, blitMs = 0, getDIBitsMs = 0, convertMs = 0, encodeMs = 0, decodeMs = 0;
    byte[]? lastLuma = null;
    var frameInterval = TimeSpan.FromSeconds(1.0 / rateHz);
    using var fineTimer = FramePacer.RequestFineTimer();

    while (Stopwatch.GetTimestamp() < deadline)
    {
        var started = Stopwatch.GetTimestamp();

        var stats = streamer.SendOneFrame();
        if (stats is not null)
        {
            frames++;
            datagrams += stats.Value.Datagrams;
            wireBytes += stats.Value.WireBytes;
            encodedBytes += stats.Value.EncodedBytes;
            captureMs += stats.Value.CaptureMs;
            blitMs += stats.Value.BlitMs;
            getDIBitsMs += stats.Value.GetDIBitsMs;
            convertMs += stats.Value.ConvertMs;
            encodeMs += stats.Value.EncodeMs;
        }

        // Short drain budget so the loop keeps its cadence; the two ends are deliberately
        // not synchronised.
        var received = client.Pump(20);
        rejected += received.Rejected;
        if (received.DecodedFrame)
        {
            decoded++;
            decodeMs += received.DecodeMs;
            lastLuma = received.PreviewLuma;
        }

        // Same pacer as the host loop: a tick-rounded sleep here inflated the self-test's
        // reported pipeline cost, making the machine look slower than it is.
        FramePacer.WaitUntil(FramePacer.Deadline(started, frameInterval.TotalMilliseconds));
    }

    Console.WriteLine($"  frames sent      {frames}");
    Console.WriteLine($"  frames decoded   {decoded}");
    Console.WriteLine($"  datagrams        {datagrams} ({rejected} rejected)");
    if (frames > 0)
    {
        Console.WriteLine($"  wire             {wireBytes / 1024.0 / seconds:F0} KiB/s; {encodedBytes / frames / 1024.0:F1} KiB coded per frame");
        Console.WriteLine($"  capture          {captureMs / frames:F2} ms/frame  (blit {blitMs / frames:F2}, GetDIBits {getDIBitsMs / frames:F2})");
        Console.WriteLine(streamer.UsesGpuEncode
            ? $"  upload           {convertMs / frames:F2} ms/frame (BGRA surface → GPU; codec converts)"
            : $"  convert          {convertMs / frames:F2} ms/frame (CPU BGRA→NV12)");
        Console.WriteLine($"  encode           {encodeMs / frames:F2} ms/frame (includes packetisation)");
    }
    if (decoded > 0)
        Console.WriteLine($"  decode           {decodeMs / decoded:F2} ms/frame (PC decode, not the headset)");

    if (lastLuma is not null)
    {
        var mean = lastLuma.Average(b => (double)b);
        Console.WriteLine($"  decoded image    mean luma {mean:F1}, {lastLuma.Distinct().Count()} distinct levels");
    }

    var budget = 1000.0 / rateHz;
    var perFrame = (captureMs + convertMs + encodeMs) / Math.Max(1, frames);
    Console.WriteLine();
    Console.WriteLine($"  frame budget     {budget:F2} ms; pipeline used {perFrame:F2} ms ({(perFrame / budget) * 100:F0}%)");

    if (decoded == 0)
    {
        Console.WriteLine("RESULT: FAIL - no frame decoded. See the notes above.");
        return 1;
    }

    Console.WriteLine("RESULT: PASS - a frame was captured, encoded, sent over UDP, and decoded.");
    return 0;
}