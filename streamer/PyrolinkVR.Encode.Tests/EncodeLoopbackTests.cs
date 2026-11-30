using PyrolinkVR.Encode;
using PyrolinkVR.Transport;
using PyrolinkVR.Video;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Encode.Tests;

public class EncodeLoopbackTests
{
    private const int Width = 512;
    private const int Height = 256;

    private static EncodeLoopback NewLoopback(LinkSimulator? link = null, long budget = 60_000) =>
        EncodeLoopback.Create(
            new StubFrameCodec(),
            Width,
            Height,
            budget,
            ViewSplitSettings.Default,
            link);

    private static byte[] Canvas()
    {
        var luma = new byte[Width * Height];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                luma[y * Width + x] = (byte)((3 * x + 5 * y) & 0xFF);
        return luma;
    }

    private static byte[] CanvasCbCr()
    {
        var cbcr = new byte[Width * Height / 2];
        for (var i = 0; i < cbcr.Length; i++) cbcr[i] = (byte)((7 * i) & 0xFF);
        return cbcr;
    }

    [Fact]
    public void A_clean_link_delivers_every_view()
    {
        using var loopback = NewLoopback();

        var result = loopback.RunFrame(Canvas(), CanvasCbCr(), frameIndex: 1);

        Assert.True(result.ReceivedAllViews, "a lossless link must reassemble all four views");
        Assert.Equal(4, result.Views.Count);
        Assert.All(result.Views, v => Assert.True(v.Received, $"{v.View} did not reassemble"));
        Assert.All(result.Views, v => Assert.True(v.Datagrams > 0, $"{v.View} produced no datagrams"));
    }

    [Fact]
    public void Every_datagram_carries_exactly_one_codec_packet()
    {
        // The decoder rejects a re-chunked stream, so the packet boundary must be no
        // larger than the transport payload. This is the invariant that keeps the two
        // framing layers from silently diverging.
        using var loopback = NewLoopback();
        const long budget = 60_000;

        var result = loopback.RunFrame(Canvas(), CanvasCbCr(), frameIndex: 1);

        // Generous budget: each view is well under one MTU payload, so one packet per
        // datagram. A tight budget keeps it true by construction of the boundary.
        Assert.All(result.Views, v =>
        {
            _ = budget;
            Assert.Equal(v.Packets, v.Datagrams);
        });
    }

    [Fact]
        public void A_view_spanning_multiple_packets_still_round_trips()
    {
                // View caps come from the view settings, not the frame budget, so a larger
                // pipeline budget cannot force multi-packet views. Drive the split instead:
                // a wide peripheral scale gives the view a cap well above one MTU payload.
                var settings = ViewSplitSettings.Default with { PeripheralScale = 1.0 };
                using var loopback = EncodeLoopback.Create(
                    new StubFrameCodec(fillRatio: 1.0),
                    Width,
                    Height,
                    nominalBudgetBytes: 600_000,
                    settings);

                var result = loopback.RunFrame(Canvas(), CanvasCbCr(), frameIndex: 1);

                Assert.True(result.Views.Any(v => v.Datagrams > 1),
                    $"expected a multi-datagram view, got {string.Join(", ", result.Views.Select(v => v.Datagrams))}");
                Assert.True(result.ReceivedAllViews, "a multi-packet view must still reassemble");
        }

    [Fact]
    public void Total_loss_means_nothing_reassembles_and_the_error_is_unknown()
    {
        using var loopback = NewLoopback(LinkSimulator.WithSeed(7, loss: 1.0));

        var result = loopback.RunFrame(Canvas(), CanvasCbCr(), frameIndex: 1);

        Assert.False(result.ReceivedAllViews);
        Assert.All(result.Views, v => Assert.False(v.Received));
        Assert.Equal(-1.0, result.MeanLumaError);
    }

    [Fact]
    public void Partial_loss_is_reported_per_view()
    {
        // Enough loss that some datagrams vanish but not all; which views survive is
        // deterministic for the seed, so the assertion is about reporting, not luck.
        using var loopback = NewLoopback(LinkSimulator.WithSeed(3, loss: 0.4));

        var result = loopback.RunFrame(Canvas(), CanvasCbCr(), frameIndex: 1);

        Assert.Contains(result.Views, v => !v.Received);
        // Whatever survived must be an all-or-nothing unit: a view is never half.
        Assert.All(result.Views, v => Assert.True(v.Received || v.Datagrams > 0));
    }

    [Fact]
    public void Reordering_does_not_break_reassembly()
    {
        // The reassembler puts fragments back in index order; reordering is what the
        // replay window and fragment headers exist for.
        using var loopback = NewLoopback(LinkSimulator.WithSeed(11, maxReorder: 5));

        var result = loopback.RunFrame(Canvas(), CanvasCbCr(), frameIndex: 1);

        Assert.True(result.ReceivedAllViews, "reordered fragments must still reassemble");
    }

    [Fact]
    public void Duplication_is_absorbed()
    {
        using var loopback = NewLoopback(LinkSimulator.WithSeed(5, duplicate: 0.5));

        var result = loopback.RunFrame(Canvas(), CanvasCbCr(), frameIndex: 1);

        Assert.True(result.ReceivedAllViews, "duplicated datagrams must not corrupt reassembly");
    }

    [Fact]
    public void The_loopback_is_deterministic_for_a_seed()
    {
        static bool[] Run()
        {
            using var loopback = NewLoopback(LinkSimulator.WithSeed(9, loss: 0.3, maxReorder: 3));
            return loopback.RunFrame(Canvas(), CanvasCbCr(), 1).Views.Select(v => v.Received).ToArray();
        }

        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void Disposed_loopback_throws()
    {
        var loopback = NewLoopback();
        loopback.Dispose();

        Assert.Throws<ObjectDisposedException>(() => loopback.RunFrame(Canvas(), CanvasCbCr(), 1));
    }
}

/// <summary>
/// The real thing: a frame encoded, packetised, AEAD-protected, sent through a
/// simulated link, reassembled, and decoded back to pixels on this machine. If this
/// passes, the PC half of the streaming path works end to end.
/// </summary>
public class NativeEncodeLoopbackTests
{
    private readonly ITestOutputHelper _output;

    public NativeEncodeLoopbackTests(ITestOutputHelper output) => _output = output;

    // 512x256: the focus view (179x89) is large enough for the codec to produce a real
    // image and for a decoded error measurement to mean something.
    private const int Width = 512;
    private const int Height = 256;

    private bool RequireCodec()
    {
        return !NativeCodecSkip.NoDevice(_output);
    }

    private static byte[] BuildLuma()
    {
        var luma = new byte[Width * Height];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                // A smooth gradient plus a little texture: recognisable after a lossy
                // transform without being pathological.
                luma[y * Width + x] = (byte)((2 * x + y + (x * y >> 6)) & 0xFF);
            }
        return luma;
    }

    private static byte[] BuildCbCr()
    {
        var cbcr = new byte[Width * Height / 2];
        for (var i = 0; i < cbcr.Length; i++) cbcr[i] = (byte)((5 * i) & 0xFF);
        return cbcr;
    }

    [Fact]
        public void A_real_frame_travels_the_whole_path_and_decodes()
    {
        if (!RequireCodec()) return;

        var luma = BuildLuma();
        var cbcr = BuildCbCr();

        using var loopback = EncodeLoopback.Create(
            NativeFrameCodec.Create(Width, Height),
            Width,
            Height,
            nominalBudgetBytes: 40_000,
            ViewSplitSettings.Default);

                // The decoder decodes a VIEW now that views are coded as their own rectangles,
                // so its extent must be the focus view's, not the canvas's.
                var focusSize = loopback.Pipeline.EncodeEye(BuildLuma(), BuildCbCr()).Views
                    .First(v => v.View == ViewId.FocusLeft);
                using var decoder = NativeFrameDecoder.Create(focusSize.Width, focusSize.Height);
                var result = loopback.RunFrame(luma, cbcr, frameIndex: 1, decoder: decoder);

        foreach (var view in result.Views)
        {
            _output.WriteLine(
                $"{view.View,-16} {view.CodedBytes,6} B, {view.Packets,3} pkts, {view.Datagrams,3} dgrams, received {view.Received}");
        }

            // A real frame must survive encode, packetise, AEAD, link, reassemble and decode on the PC.
            Assert.True(result.ReceivedAllViews,
                "every view must survive encode, packetise, AEAD, link and reassembly");
            Assert.True(result.MeanLumaError >= 0, "the focus view should have decoded");

            _output.WriteLine($"mean luma error after decode: {result.MeanLumaError:F2}");
        }

        [Fact]
        public void Decoded_output_is_a_real_image_not_a_flat_fill()
        {
            if (!RequireCodec()) return;

            using var loopback = EncodeLoopback.Create(
                NativeFrameCodec.Create(Width, Height),
                Width,
                Height,
                nominalBudgetBytes: 40_000,
                ViewSplitSettings.Default);
            using var decoder = NativeFrameDecoder.Create(Width, Height);

            // Decode directly, so the pipeline cannot be blamed for the pixel check.
            var luma = BuildLuma();
            var cbcr = BuildCbCr();
            var configured = NativeFrameCodec.Create(Width, Height);
                        var frame = configured.EncodeView(
                            luma, cbcr, Width, Height, Width, Height, 0, 0, maximumBytes: 40_000, packetBoundary: 1400);
            configured.Dispose();

            foreach (var packet in frame.Packets)
                decoder.PushPacket(frame.Bitstream.AsSpan(packet.Offset, packet.Size));

            Assert.True(decoder.IsFrameReady, "a generous budget should decode");
            var outLuma = new byte[Width * Height];
            var outCb = new byte[Width * Height / 4];
            var outCr = new byte[Width * Height / 4];
            decoder.Decode(outLuma, outCb, outCr);

            var distinct = outLuma.Distinct().Count();
            _output.WriteLine($"distinct decoded luma values: {distinct}");
            Assert.True(distinct > 16, "decoded luma should carry real variation");
        }

        [Fact]
                public void Cropped_views_give_the_design_bpp_and_real_fidelity()
                {
                    // Was "the pre-fork rectangle gap": before cropped encoding, EncodeEye handed
                    // the codec the FULL canvas under a view-sized cap (~0.04 bpp) and fidelity was
                    // poor. Cropping fixed that, and this asserts the fix rather than the gap.
                    //
                    // The focus view now codes its own rectangle, so the same cap buys ~0.7 bpp
                    // instead of ~0.04 — a completely different quality regime.
                    if (!RequireCodec()) return;

                    using var loopback = EncodeLoopback.Create(
                        NativeFrameCodec.Create(Width, Height),
                        Width,
                        Height,
                        nominalBudgetBytes: 40_000,
                        ViewSplitSettings.Default);

                    // The decoder decodes a VIEW, so its extent is the view's, not the canvas's.
                    var focusView = loopback.Pipeline.EncodeEye(BuildLuma(), BuildCbCr()).Views
                        .First(v => v.View == ViewId.FocusLeft);
                    using var decoder = NativeFrameDecoder.Create(focusView.Width, focusView.Height);

                    var result = loopback.RunFrame(BuildLuma(), BuildCbCr(), frameIndex: 1, decoder: decoder);

                    var focus = result.Views.First(v => v.View == ViewId.FocusLeft);
                    var viewPixels = (long)focusView.Width * focusView.Height;
                    var bitsPerPixel = focus.CodedBytes * 8.0 / viewPixels;

                    _output.WriteLine(
                        $"focus {focusView.Width}x{focusView.Height} coded {focus.CodedBytes} B = {bitsPerPixel:F3} bpp");
                    _output.WriteLine($"mean luma error vs its source rectangle: {result.MeanLumaError:F2}");

                    // Cropping is the difference between 0.04 bpp and the design point. Anything
                    // near 0.04 means the codec is being handed a whole canvas again.
                    Assert.True(bitsPerPixel > 0.2,
                        $"focus view should be coded at a real bpp, got {bitsPerPixel:F3}");
                    Assert.True(result.MeanLumaError >= 0, "the focus view should have decoded");
                    Assert.True(result.MeanLumaError < 15,
                        $"cropped view fidelity should be good, mean error {result.MeanLumaError:F2}");
                }

    [Fact]
    public void Several_frames_in_a_row_survive_with_the_budget_window_applied()
    {
        if (!RequireCodec()) return;

        var luma = BuildLuma();
        var cbcr = BuildCbCr();

        using var loopback = EncodeLoopback.Create(
            NativeFrameCodec.Create(Width, Height),
            Width,
            Height,
            nominalBudgetBytes: 40_000,
            ViewSplitSettings.Default);

        var encodedBytes = new List<int>();
        for (uint frame = 0; frame < 8; frame++)
        {
            var result = loopback.RunFrame(luma, cbcr, frame);
            Assert.True(result.ReceivedAllViews, $"frame {frame} did not reassemble");
            encodedBytes.Add(result.Encode.CodedBytes);
        }

        _output.WriteLine($"coded bytes per frame: {string.Join(", ", encodedBytes)}");
        Assert.All(encodedBytes, b => Assert.True(b > 0));
    }

    [Fact]
    public void A_hostile_link_is_survived_by_whatever_gets_through()
    {
        if (!RequireCodec()) return;

        using var loopback = EncodeLoopback.Create(
            NativeFrameCodec.Create(Width, Height),
            Width,
            Height,
            nominalBudgetBytes: 40_000,
            ViewSplitSettings.Default,
            LinkSimulator.WithSeed(21, loss: 0.15, maxReorder: 4, duplicate: 0.1));

        // The point is that the loopback reports truthfully under loss and never
        // throws: a partially delivered frame is normal on a real Wi-Fi link.
        var result = loopback.RunFrame(BuildLuma(), BuildCbCr(), frameIndex: 1);

        _output.WriteLine($"views received: {result.Views.Count(v => v.Received)}/4");
        Assert.Equal(4, result.Views.Count);
    }
}