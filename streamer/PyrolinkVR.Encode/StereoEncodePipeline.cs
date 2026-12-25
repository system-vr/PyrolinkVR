using PyrolinkVR.Codec;
using PyrolinkVR.Transport;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode;

/// <summary>How a single frame's coding work was shared.</summary>
/// <param name="TotalBudgetBytes">The per-frame budget the window allowed.</param>
/// <param name="Plan">The view allocation that fits it.</param>
/// <param name="Views">Per-view encode results, in send order.</param>
public readonly record struct FrameEncodeResult(
    long TotalBudgetBytes,
    ViewBudget.BudgetPlan Plan,
    IReadOnlyList<ViewEncode> Views)
{
    /// <summary>Bytes actually coded across all four views.</summary>
    public int CodedBytes
    {
        get
        {
            var total = 0;
            foreach (var view in Views) total += view.EncodedBytes;
            return total;
        }
    }
}

/// <summary>One coded view: its rectangle, cost, and the bitstream itself.</summary>
/// <param name="View">Which of the four views this is.</param>
/// <param name="BudgetBytes">The byte cap this view was held to.</param>
/// <param name="EncodedBytes">What it actually cost (never above the cap).</param>
/// <param name="Width">View width in pixels.</param>
/// <param name="Height">View height in pixels.</param>
/// <param name="Bitstream">The coded bytes exactly as the codec emitted them.</param>
/// <param name="Packets">
/// The codec's own packet boundaries within <paramref name="Bitstream"/>. These are
/// wire-relevant: the decoder rejects a re-chunked stream, so packetisation must
/// preserve them.
/// </param>
public readonly record struct ViewEncode(
    ViewId View,
    long BudgetBytes,
    int EncodedBytes,
    int Width,
    int Height,
    byte[] Bitstream,
    CodecPacket[] Packets,
    int OffsetX = 0,
    int OffsetY = 0);

/// <summary>
/// PC-side foveated streaming encode pipeline: per-frame budget window → view allocation →
/// one codec call per view. Exercises the multi-view encode path independent of
/// capture and GPU transport.
/// </summary>
/// <remarks>
/// <para>
/// Four encodes per frame, not one: foveated streaming codes focus and peripheral
/// regions independently, so each view gets its own share of the budget. The codec
/// is given a hard byte cap and reports the cost rather than targeting a quality metric.
/// </para>
/// <para>
/// The budget comes from <see cref="FrameBudgetWindow"/>, not straight from the
/// target rate, so per-frame variance is absorbed by credit rather than by the
/// quality ladder (streamer/rate-control.md §4).
/// </para>
/// </remarks>
public sealed class StereoEncodePipeline : IDisposable
{
    private readonly IFrameCodec _codec;
    private readonly FrameBudgetWindow _window;
    private readonly ViewSplitSettings _settings;
    private readonly long _canvasPxPerEye;
    private readonly int _canvasWidth;
    private readonly int _canvasHeight;
    private readonly int _packetBoundary;
    private bool _disposed;

    /// <param name="codec">The codec to code views with; injected so tests can use
    /// the real native one or a deterministic stub.</param>
    /// <param name="canvasWidth">Full per-eye canvas width (e.g. 2765).</param>
    /// <param name="canvasHeight">Full per-eye canvas height (e.g. 2560).</param>
    /// <param name="nominalBudgetBytes">Per-frame payload budget from the ABR loop.</param>
    /// <param name="settings">The view split the profile asks for.</param>
    /// <param name="packetBoundary">Packet size the codec should cut at
    /// (see <see cref="DatagramHeader.SafePayloadSize"/>).</param>
    /// <param name="windowFrames">Window length for the budget.</param>
    public StereoEncodePipeline(
        IFrameCodec codec,
        int canvasWidth,
        int canvasHeight,
        long nominalBudgetBytes,
        ViewSplitSettings settings,
        int packetBoundary = DatagramHeader.SafePayloadSize,
        int windowFrames = 15)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentOutOfRangeException.ThrowIfLessThan(canvasWidth, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(canvasHeight, 2);

        _codec = codec;
        _canvasWidth = canvasWidth;
        _canvasHeight = canvasHeight;
        _canvasPxPerEye = (long)canvasWidth * canvasHeight;
        _settings = settings.Clamped();
        _window = new FrameBudgetWindow(nominalBudgetBytes, windowFrames);
        _packetBoundary = packetBoundary;
    }

    public FrameBudgetWindow Window => _window;
    public ViewSplitSettings Settings => _settings;
    public int CanvasWidth => _canvasWidth;
    public int CanvasHeight => _canvasHeight;

    /// <summary>
    /// Encodes one frame's four views from a single eye's canvas. The focus views
    /// use the gaze-centred rectangle, the peripheral views the full field.
    /// </summary>
    /// <param name="canvasLuma">Full luma plane, canvasWidth * canvasHeight bytes.
    /// The focus rect is not extracted here: see the note on
    /// <see cref="IFrameCodec.EncodeCanvas"/>.</param>
    /// <param name="canvasCbCr">Full interleaved CbCr plane.</param>
    /// <param name="gazeX">Focus centre X in [-1, 1]; 0 is centre.</param>
    /// <param name="gazeY">Focus centre Y in [-1, 1].</param>
    public FrameEncodeResult EncodeEye(
        ReadOnlySpan<byte> canvasLuma,
        ReadOnlySpan<byte> canvasCbCr,
        double gazeX = 0,
        double gazeY = 0)
    {
        ThrowIfDisposed();

        var budget = _window.BudgetForNextFrame();
        var plan = ViewBudget.Plan(budget, _canvasPxPerEye, _settings);
        var focus = ViewRect.ForFocus(gazeX, gazeY, plan.Settings);

        var focusCap = ViewBudget.NominalBytesFor(ViewId.FocusLeft, _canvasPxPerEye, plan.Settings);
        var peripheralCap = ViewBudget.NominalBytesFor(ViewId.PeripheralLeft, _canvasPxPerEye, plan.Settings);

        // Focus first: it is what the user is looking at, so it must be the view
        // whose budget is honoured when the frame does not fit.
        var views = new[]
        {
            EncodeView(ViewId.FocusLeft, focus, plan.Settings, focusCap, canvasLuma, canvasCbCr),
            EncodeView(ViewId.FocusRight, focus, plan.Settings, focusCap, canvasLuma, canvasCbCr),
            EncodeView(ViewId.PeripheralLeft, ViewRect.FullFov, plan.Settings, peripheralCap, canvasLuma, canvasCbCr),
            EncodeView(ViewId.PeripheralRight, ViewRect.FullFov, plan.Settings, peripheralCap, canvasLuma, canvasCbCr),
        };

        var total = 0;
        foreach (var view in views) total += view.EncodedBytes;
        _window.Record(total);

        return new FrameEncodeResult(budget, plan, views);
    }

    private ViewEncode EncodeView(
        ViewId view,
        ViewRect rect,
        ViewSplitSettings settings,
        long cap,
        ReadOnlySpan<byte> canvasLuma,
        ReadOnlySpan<byte> canvasCbCr)
    {
        var (width, height) = PixelSize(view, rect, settings);
            var (offsetX, offsetY) = PixelOffset(view, rect, width, height);

            // The cap handed to the codec must be the cap reported back: a hidden floor
            // here would let a reported budget be quietly exceeded.
            // The native encoder requires a positive, 4-byte-aligned maximum, so this is
            // the only adjustment, and it is reported rather than absorbed.
            var encodeCap = Math.Max(4, (int)(cap & ~3));
            var encoded = _codec.EncodeView(
                canvasLuma, canvasCbCr,
                _canvasWidth, _canvasHeight,
                width, height, offsetX, offsetY,
                encodeCap, _packetBoundary);
            return new ViewEncode(
                view, encodeCap, encoded.EncodedBytes, width, height, encoded.Bitstream, encoded.Packets,
                offsetX, offsetY);
        }

        /// <summary>Where the view's rectangle starts in canvas pixels, both axes even for
        /// 4:2:0.</summary>
        private (int X, int Y) PixelOffset(ViewId view, ViewRect rect, int viewWidth, int viewHeight)
        {
            // The peripheral view covers the whole field at reduced resolution, so it has no
            // origin to honour and starts at 0.
            if (view is not (ViewId.FocusLeft or ViewId.FocusRight))
            {
                return (0, 0);
            }

            // rect spans [-1, 1] over the canvas, so map each edge to pixels directly.
            var x = (int)Math.Round((rect.Left + 1) / 2 * _canvasWidth);
            var y = (int)Math.Round((rect.Bottom + 1) / 2 * _canvasHeight);

            // Keep the whole window inside the canvas: rounding can push the last even pixel
            // past the edge.
            x = Math.Clamp(x, 0, Math.Max(0, _canvasWidth - viewWidth));
            y = Math.Clamp(y, 0, Math.Max(0, _canvasHeight - viewHeight));
            return (x & ~1, y & ~1);
        }

    private (int Width, int Height) PixelSize(ViewId view, ViewRect rect, ViewSplitSettings settings)
    {
            // Linear fraction of the full canvas per axis. These are deliberately in
            // different units:
            //   rect coordinates span [-1, 1], i.e. 2 units across the canvas, so a
            //     focus rect's linear fraction is Width / 2.
            //   PeripheralScale is already a linear fraction of the canvas.
            // Mixing the two spaces is how a pipeline ends up reporting pixels the
            // budget arithmetic (ViewSplitSettings.CodedCanvasMultiple) never saw.
            var (linearX, linearY) = view switch
            {
                ViewId.FocusLeft or ViewId.FocusRight => (rect.Width / 2.0, rect.Height / 2.0),
                _ => (settings.PeripheralScale, settings.PeripheralScale),
            };

            var width = (int)Math.Round(_canvasWidth * linearX);
            var height = (int)Math.Round(_canvasHeight * linearY);
            // Even dimensions: 4:2:0 requires it.
            return (Math.Max(2, width & ~1), Math.Max(2, height & ~1));
        }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _codec.Dispose();
    }
}

/// <summary>
/// The codec surface the pipeline needs, as an interface so pipeline logic can be
/// exercised with a deterministic stub or swapped between CPU staging and GPU zero-copy.
/// </summary>
/// <remarks>
/// <see cref="EncodeView"/> takes a rectangle of the canvas to code, not the whole
/// canvas: that is what makes each view's bpp meaningful, and it is supported by the
/// pinned codec through explicit row strides (verified pixel-identical to coding a
/// copied crop, see <c>CodecEncoder.EncodeWindow</c>). A codec implementation that
/// cannot crop may code the canvas under the view's cap, which is the pre-fork
/// behaviour this interface replaced.
/// </remarks>
public interface IFrameCodec : IDisposable
{
    /// <summary>Encodes one rectangular view of the canvas under a hard byte cap.</summary>
    /// <param name="canvasLuma">The whole per-eye luma plane.</param>
    /// <param name="canvasCbCr">The whole per-eye interleaved CbCr plane.</param>
    /// <param name="canvasWidth">Canvas width, i.e. the source row stride.</param>
    /// <param name="canvasHeight">Canvas height.</param>
    /// <param name="viewWidth">Width of the rectangle to code (even).</param>
    /// <param name="viewHeight">Height of the rectangle to code (even).</param>
    /// <param name="offsetX">Rectangle origin within the canvas (even).</param>
    /// <param name="offsetY">Rectangle origin within the canvas (even).</param>
    /// <param name="maximumBytes">Hard cap for this view.</param>
    /// <param name="packetBoundary">Packet size; no larger than the transport payload.</param>
    CodecEncodeResult EncodeView(
        ReadOnlySpan<byte> canvasLuma,
        ReadOnlySpan<byte> canvasCbCr,
        int canvasWidth,
        int canvasHeight,
        int viewWidth,
        int viewHeight,
        int offsetX,
        int offsetY,
        int maximumBytes,
        int packetBoundary);
}

/// <summary>Outcome of one codec call.</summary>
/// <param name="EncodedBytes">Actual bitstream size, never above the cap.</param>
/// <param name="Bitstream">The coded bytes, trimmed to their real length.</param>
/// <param name="Packets">The codec's packet boundaries within the bitstream.</param>
public readonly record struct CodecEncodeResult(int EncodedBytes, byte[] Bitstream, CodecPacket[] Packets);