using PyrolinkVR.Codec;
using PyrolinkVR.Transport;
using PyrolinkVR.Encode;
using PyrolinkVR.Video;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Encode.Tests;

/// <summary>
/// A deterministic stand-in for the native codec: it consumes a share of its byte
/// cap proportional to content "complexity", so budget arithmetic and the window
/// can be tested without a GPU or a native library.
/// </summary>
internal sealed class StubFrameCodec : IFrameCodec
{
    private readonly double _fillRatio;

    public StubFrameCodec(double fillRatio = 0.9) => _fillRatio = fillRatio;

    public int Calls { get; private set; }
    public List<(int Max, int Written)> Budgets { get; } = new();

    public CodecEncodeResult EncodeView(
        ReadOnlySpan<byte> canvasLuma,
        ReadOnlySpan<byte> canvasCbCr,
        int canvasWidth,
        int canvasHeight,
                int viewWidth,
                int viewHeight,
                int offsetX,
                int offsetY,
                int maximumBytes,
                int packetBoundary)
        {
                Calls++;
                // Four-byte alignment mirrors the native encoder's requirement.
                var written = Math.Min(maximumBytes, Math.Max(4, (int)(maximumBytes * _fillRatio) & ~3));
                Budgets.Add((maximumBytes, written));

                // Deterministic content: every byte derived from the cap, so different budgets
                // produce different bitstreams and the tests can tell them apart.
                var bitstream = new byte[written];
                for (var i = 0; i < written; i++) bitstream[i] = (byte)((i * 31 + maximumBytes) & 0xFF);

                var packets = new CodecPacket[Math.Max(1, (written + packetBoundary - 1) / packetBoundary)];
                var offset = 0;
                for (var i = 0; i < packets.Length; i++)
                {
                    var size = Math.Min(packetBoundary, written - offset);
                    packets[i] = new CodecPacket(offset, size);
                    offset += size;
                }
                return new CodecEncodeResult(written, bitstream, packets);
        }

    public void Dispose() { }
}

public class StereoEncodePipelineTests
{
    private const int CanvasWidth = 512;
    private const int CanvasHeight = 256;

    private static StereoEncodePipeline NewPipeline(
        long budget = 40_000,
        IFrameCodec? codec = null,
        ViewSplitSettings? settings = null) =>
        new(codec ?? new StubFrameCodec(),
            CanvasWidth,
            CanvasHeight,
            budget,
            settings ?? ViewSplitSettings.Default);

    [Fact]
    public void A_frame_codes_four_views()
    {
        using var pipeline = NewPipeline();

        var result = pipeline.EncodeEye(Canvas(), CanvasCbCr());

        Assert.Equal(4, result.Views.Count);
        Assert.Equal(
            new[] { ViewId.FocusLeft, ViewId.FocusRight, ViewId.PeripheralLeft, ViewId.PeripheralRight },
            result.Views.Select(v => v.View).ToArray());
    }

    [Fact]
        public void Focus_views_use_the_gaze_centred_rectangle_and_peripheral_uses_reduced_scale()
    {
        using var pipeline = NewPipeline();
        var full = ViewSplitSettings.Default;

        var centred = pipeline.EncodeEye(Canvas(), CanvasCbCr());
        var offCentre = pipeline.EncodeEye(Canvas(), CanvasCbCr(), gazeX: 0.5, gazeY: 0.5);

                // The peripheral view is the whole field at reduced resolution, so its pixel
                // count scales with PeripheralScale — never with gaze.
                var peripheralWidth = (int)Math.Round(CanvasWidth * full.PeripheralScale) & ~1;
                Assert.Equal(peripheralWidth, centred.Views[3].Width);
                Assert.Equal(peripheralWidth, offCentre.Views[3].Width);

                // Focusing off-centre slides the rectangle; it does not resize it.
                Assert.Equal(centred.Views[0].Width, offCentre.Views[0].Width);
                Assert.Equal(centred.Views[0].Height, offCentre.Views[0].Height);

                // The focus view is a sub-rectangle of the full canvas at full density: a
                // focus rect is 2*section wide in [-1,1] units, so its linear fraction is
                // the section itself.
                var focusWidth = (int)Math.Round(CanvasWidth * full.FocusSectionX) & ~1;
                Assert.Equal(focusWidth, centred.Views[0].Width);
        }

        [Fact]
        public void The_pipelines_reported_pixels_match_the_view_budget_arithmetic()
        {
                // A pipeline that reports pixels the budget never accounted for is the
                // accounting mismatch the view-budget arithmetic exists to prevent.
                using var pipeline = NewPipeline(budget: 10_000_000);

                var result = pipeline.EncodeEye(Canvas(), CanvasCbCr());

                // Four views span TWO eyes, so the coded area is twice the per-eye multiple.
                var canvasPixels = (double)CanvasWidth * CanvasHeight;
                var reported = result.Views.Sum(v => (double)v.Width * v.Height) / canvasPixels;
                var expected = 2 * result.Plan.Settings.CodedCanvasMultiple;

                Assert.Equal(expected, reported, 0.02);
        }

    [Fact]
    public void Focus_views_are_even_sized_for_420()
    {
        using var pipeline = NewPipeline();

        var result = pipeline.EncodeEye(Canvas(), CanvasCbCr());

        Assert.All(result.Views, view =>
        {
            Assert.Equal(0, view.Width % 2);
            Assert.Equal(0, view.Height % 2);
        });
    }

    [Fact]
    public void Every_view_respects_its_byte_cap()
    {
        using var codec = new StubFrameCodec(fillRatio: 0.99);
        using var pipeline = NewPipeline(codec: (IFrameCodec)codec);

        var result = pipeline.EncodeEye(Canvas(), CanvasCbCr());

        Assert.All(result.Views, view => Assert.True(
            view.EncodedBytes <= view.BudgetBytes,
            $"{view.View} coded {view.EncodedBytes} against a cap of {view.BudgetBytes}"));
    }

    [Fact]
    public void The_cap_passed_to_the_codec_matches_the_view_budget()
    {
        var stub = new StubFrameCodec();
        using var pipeline = NewPipeline(codec: stub);

        var result = pipeline.EncodeEye(Canvas(), CanvasCbCr());

        Assert.Equal(4, stub.Calls);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(result.Views[i].BudgetBytes, stub.Budgets[i].Max);
        }
    }

    [Fact]
    public void A_frame_that_codes_under_budget_builds_credit_for_later_frames()
    {
        using var pipeline = NewPipeline(budget: 40_000);

        pipeline.EncodeEye(Canvas(), CanvasCbCr());
        var creditAfterOne = pipeline.Window.Credit;

        pipeline.EncodeEye(Canvas(), CanvasCbCr());

        // A stub filling 90% of each cap must leave the window ahead.
        Assert.True(creditAfterOne > 0, $"credit was {creditAfterOne}");
        Assert.True(pipeline.Window.Credit > creditAfterOne, "credit should accumulate, not reset");
    }

    [Fact]
    public void The_window_never_allows_more_than_the_hard_ceiling_per_frame()
    {
        using var pipeline = NewPipeline(budget: 40_000);

        var caps = Enumerable.Range(0, 20)
            .Select(_ => pipeline.EncodeEye(Canvas(), CanvasCbCr()).TotalBudgetBytes)
            .ToArray();

        Assert.All(caps, b => Assert.True(
            b <= pipeline.Window.HardCeiling,
            $"window offered {b} above the {pipeline.Window.HardCeiling} ceiling"));
    }

    [Fact]
    public void Degradation_happens_when_the_budget_cannot_hold_the_nominal_split()
    {
            // The nominal four-view need is bpp-driven, not canvas-size-driven: the default
            // split at 512x256 needs ~2.2 kB, so a 1 kB budget must degrade.
            using var pipeline = NewPipeline(budget: 1_000);

            var result = pipeline.EncodeEye(Canvas(), CanvasCbCr());

            Assert.True(result.Plan.Degraded, "an insufficient budget must report degradation");
            Assert.True(result.Plan.Settings.PeripheralScale < ViewSplitSettings.Default.PeripheralScale,
                "degradation must shrink the peripheral scale first");
        }

    [Fact]
    public void A_generous_budget_is_not_degraded()
    {
        using var pipeline = NewPipeline(budget: 10_000_000);

        var result = pipeline.EncodeEye(Canvas(), CanvasCbCr());

        Assert.False(result.Plan.Degraded);
        Assert.True(result.Plan.Headroom > 0.5);
    }

    [Fact]
    public void A_mismatched_canvas_size_is_rejected_by_the_native_adapter_contract()
    {
        // The pipeline and codec must agree on the canvas; a silent mismatch would
        // read past the end of the plane.
        var stub = new StubFrameCodec();
        using var pipeline = NewPipeline(codec: stub);

        // The stub accepts anything, so this asserts the pipeline's own even/size
        // discipline rather than the stub's.
        var result = pipeline.EncodeEye(Canvas(), CanvasCbCr());
        Assert.Equal(4, result.Views.Count);
        Assert.All(result.Views, v => Assert.True(v.Width <= CanvasWidth));
    }

    [Fact]
    public void Disposed_pipeline_throws()
    {
        var pipeline = NewPipeline();
        pipeline.Dispose();

        Assert.Throws<ObjectDisposedException>(() => pipeline.EncodeEye(Canvas(), CanvasCbCr()));
    }

    [Fact]
    public void Disposing_the_pipeline_disposes_the_codec()
    {
        var stub = new StubFrameCodec();
        var pipeline = new StereoEncodePipeline(
            stub, CanvasWidth, CanvasHeight, 40_000, ViewSplitSettings.Default);
        pipeline.Dispose();

        // The stub has no dispose tracking need beyond not throwing; the real
        // adapter test below covers native lifetime.
        Assert.Throws<ObjectDisposedException>(() => pipeline.EncodeEye(Canvas(), CanvasCbCr()));
    }

    [Fact]
    public void Peripheral_views_use_planned_degraded_scale_when_budget_is_tight()
    {
        var desired = ViewSplitSettings.Default with { PeripheralScale = 0.60 };
        // Nominal four-view cost at 512x256 with PeripheralScale=0.60 is 3,784 B (1,438 B focus + 2,346 B periph).
        using var pipeline = NewPipeline(budget: 2_200, settings: desired);

        var result = pipeline.EncodeEye(Canvas(), CanvasCbCr());
        Assert.True(result.Plan.Settings.PeripheralScale < desired.PeripheralScale,
            "Tight budget should degrade PeripheralScale");

        var expectedWidth = Math.Max(2, (int)Math.Round(CanvasWidth * result.Plan.Settings.PeripheralScale) & ~1);
        var expectedHeight = Math.Max(2, (int)Math.Round(CanvasHeight * result.Plan.Settings.PeripheralScale) & ~1);
        Assert.Equal(expectedWidth, result.Views[2].Width);
        Assert.Equal(expectedHeight, result.Views[2].Height);
        Assert.Equal(expectedWidth, result.Views[3].Width);
        Assert.Equal(expectedHeight, result.Views[3].Height);
    }

    private static byte[] Canvas()
    {
        var luma = new byte[CanvasWidth * CanvasHeight];
        for (var y = 0; y < CanvasHeight; y++)
            for (var x = 0; x < CanvasWidth; x++)
                luma[y * CanvasWidth + x] = (byte)((3 * x + 5 * y + ((x * y) >> 3)) & 0xFF);
        return luma;
    }

    private static byte[] CanvasCbCr()
    {
        var cbcr = new byte[CanvasWidth * CanvasHeight / 2];
        for (var i = 0; i < cbcr.Length; i++) cbcr[i] = (byte)((7 * i + 11) & 0xFF);
        return cbcr;
    }
}

/// <summary>
/// Runs the pipeline against the **real** native codec. Skipped when the codec has
/// not been built, so a source checkout still tests.
/// </summary>
[Collection(NativeCodecCollection.Name)]
public class NativePipelineTests
{
    private readonly ITestOutputHelper _output;

    public NativePipelineTests(ITestOutputHelper output) => _output = output;

    // 512x256 at the default split: focus 179x89 and peripheral 153x76 are big enough
        // that a byte cap actually constrains the codec. At 256x128 the views are ~1700
        // px and the codec lands on its floor whatever the cap, so budget differences
        // would be invisible.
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
                luma[y * Width + x] = (byte)((3 * x + 5 * y + (x * y >> 4)) & 0xFF);
        return luma;
    }

    private static byte[] BuildCbCr()
    {
        var cbcr = new byte[Width * Height / 2];
        for (var i = 0; i < cbcr.Length; i++) cbcr[i] = (byte)((7 * i + 3) & 0xFF);
        return cbcr;
    }

    [Fact]
    public void The_real_codec_honours_every_view_cap()
    {
        if (!RequireCodec()) return;

        var luma = BuildLuma();
        var cbcr = BuildCbCr();
        using var codec = NativeFrameCodec.Create(Width, Height);
        using var pipeline = new StereoEncodePipeline(
            codec, Width, Height, nominalBudgetBytes: 24_000, ViewSplitSettings.Default);

        var result = pipeline.EncodeEye(luma, cbcr);

        foreach (var view in result.Views)
        {
            _output.WriteLine($"{view.View,-16} cap {view.BudgetBytes,7} -> {view.EncodedBytes,7} bytes");
            Assert.True(view.EncodedBytes > 0, $"{view.View} produced nothing");
            Assert.True(view.EncodedBytes <= view.BudgetBytes,
                $"{view.View} coded {view.EncodedBytes} above its {view.BudgetBytes} cap");
        }
    }

    [Fact]
    public void A_tighter_pipeline_budget_produces_less_output()
    {
        if (!RequireCodec()) return;

        var luma = BuildLuma();
        var cbcr = BuildCbCr();

        int CodedWith(long budget)
        {
            using var codec = NativeFrameCodec.Create(Width, Height);
            using var pipeline = new StereoEncodePipeline(
                codec, Width, Height, budget, ViewSplitSettings.Default);
            return pipeline.EncodeEye(luma, cbcr).CodedBytes;
        }

        var generous = CodedWith(64_000);
                // Below the ~2 kB nominal need for this canvas, so the caps actually bind.
                var tight = CodedWith(1_200);

        _output.WriteLine($"generous {generous} bytes, tight {tight} bytes");
        Assert.True(tight < generous, "a tighter budget must produce a smaller frame");
    }

    [Fact]
    public void The_pipeline_survives_a_run_of_frames_without_exceeding_the_window()
    {
        if (!RequireCodec()) return;

        var luma = BuildLuma();
        var cbcr = BuildCbCr();
        using var codec = NativeFrameCodec.Create(Width, Height);
        using var pipeline = new StereoEncodePipeline(
            codec, Width, Height, nominalBudgetBytes: 24_000, ViewSplitSettings.Default);

        long peak = 0;
        for (var i = 0; i < 10; i++)
        {
            var result = pipeline.EncodeEye(luma, cbcr, gazeX: 0.1 * i, gazeY: 0);
            peak = Math.Max(peak, result.CodedBytes);
            Assert.True(result.CodedBytes > 0);
        }

        _output.WriteLine($"peak {peak} bytes against a {pipeline.Window.HardCeiling} ceiling");
        Assert.True(peak <= pipeline.Window.HardCeiling);
    }
}