namespace PyrolinkVR.Video;

/// <summary>
/// The four coded views in a frame: focus and peripheral, left and right eye.
/// The index ordering is fixed by the wire format (the datagram header's
/// <c>viewIndex</c>) so both ends agree without negotiation.
/// </summary>
public enum ViewId : byte
{
    PeripheralLeft = 0,
    PeripheralRight = 1,
    FocusLeft = 2,
    FocusRight = 3,
}

/// <summary>
/// The multi-resolution view split: two resolutions per eye, composited on the
/// headset instead of per-pixel foveated encoding.
///
/// <para>
/// The geometry is tangent-space based, which is why the arithmetic is simple and
/// exact rather than an approximation:
/// </para>
/// <list type="bullet">
/// <item>The <b>focus view</b> is a rectangle covering <c>Max(0.1,1)</c> of each
/// FOV tangent axis, sampled at full canvas density. It therefore costs
/// <c>SectionX * SectionY</c> of the canvas pixels.</item>
/// <item>The <b>peripheral view</b> spans the whole FOV at <c>Scale</c> linear
/// scale, so it costs <c>Scale^2</c> of the canvas pixels — independent of the
/// focus section, because it always covers the full field.</item>
/// </list>
/// <para>
/// Because tangent space is linear, a section fraction is also a density
/// fraction: a section of 0.35 covering 35% of the axis in 35% of the pixels
/// means 1/0.35 = 2.86x higher density in that region.
/// </para>
/// <para>
/// <b>Relationship to Quad-Views-Foveated.</b> These knobs are this project's own;
/// nothing here reads a QVF profile. The correspondence is:
/// </para>
/// <list type="table">
/// <listheader><term>This type</term><description>QVF equivalent</description></listheader>
/// <item><term><see cref="FocusSectionX"/></term><description><c>horizontal_fixed_section</c> — the focus region's fraction of the FOV tangent axis</description></item>
/// <item><term><see cref="FocusSectionY"/></term><description><c>vertical_fixed_section</c></description></item>
/// <item><term><see cref="PeripheralScale"/></term><description><c>peripheral_multiplier</c> — linear scale of the full-FOV view</description></item>
/// <item><term>(none)</term><description><c>focus_multiplier</c> — QVF expresses focus density relative to a dynamic baseline; we code each view at a fixed bpp against the canvas resolution, so there is no separate multiplier</description></item>
/// </list>
/// <para>
/// <b>A view's byte cap sets its quality, not its cost.</b> Measured: encode time
/// for a 968x1792 view is 5.48–5.80 ms p50 across caps from 20 kB to 400 kB. The
/// cap controls the bitstream (and therefore the wire rate); the pixel count
/// controls the time. Lowering quality cannot make a frame fit.
/// </para>
/// </summary>
public readonly record struct ViewSplitSettings
{
    /// <summary>Tangent-space section of the focus view along the horizontal axis. Clamped to [MinSection, MaxSection].</summary>
    public double FocusSectionX { get; init; }

    /// <summary>Tangent-space section of the focus view along the vertical axis.</summary>
    public double FocusSectionY { get; init; }

    /// <summary>Linear scale of the peripheral view relative to the canvas.</summary>
    public double PeripheralScale { get; init; }

    /// <summary>Linear resolution multiplier for the focus view relative to the canvas (default 1.0).</summary>
    public double FocusMultiplier { get; init; }

    public const double MinSection = 0.10;
    public const double MaxSection = 0.90;
    public const double MinPeripheralScale = 0.10;
    public const double MaxPeripheralScale = 1.00;
    public const double MinFocusMultiplier = 0.25;
    public const double MaxFocusMultiplier = 2.00;

    /// <summary>
    /// Default operating point: 0.35 x 0.35 focus at 1.0x density, peripheral at
    /// 0.30 linear. Models at 409 Mbps wire / 3.6 ms decode (~82.8% pixel reduction) at the
    /// 5530x5120 canvas.
    /// </summary>
    public static ViewSplitSettings Default => new()
    {
        FocusSectionX = 0.35,
        FocusSectionY = 0.35,
        PeripheralScale = 0.30,
        FocusMultiplier = 1.00,
    };

    public double EffectiveFocusMultiplier =>
        FocusMultiplier <= 0.0 ? 1.00 : Math.Clamp(FocusMultiplier, MinFocusMultiplier, MaxFocusMultiplier);

    public ViewSplitSettings Clamped() => this with
    {
        FocusSectionX = Math.Clamp(FocusSectionX, MinSection, MaxSection),
        FocusSectionY = Math.Clamp(FocusSectionY, MinSection, MaxSection),
        PeripheralScale = Math.Clamp(PeripheralScale, MinPeripheralScale, MaxPeripheralScale),
        FocusMultiplier = EffectiveFocusMultiplier,
    };

    /// <summary>
    /// Fraction of one canvas's pixels the focus view covers. Both views are
    /// per-eye, so this is a per-eye fraction and the stereo frame is 2x it.
    /// </summary>
    public double FocusCanvasFraction => FocusSectionX * FocusSectionY * EffectiveFocusMultiplier * EffectiveFocusMultiplier;

    /// <summary>Fraction of one canvas's pixels the peripheral view covers.</summary>
    public double PeripheralCanvasFraction => PeripheralScale * PeripheralScale;

    /// <summary>
    /// Total coded pixels as a multiple of one full canvas. This is the number
    /// that drives both bitrate and decode cost.
    /// </summary>
    public double CodedCanvasMultiple => FocusCanvasFraction + PeripheralCanvasFraction;

    /// <summary>
    /// Linear density of the focus view relative to the canvas: 1/sectionX in the
    /// horizontal axis. A value of 2.86 means the focus region is sampled at
    /// 2.86x the canvas density at that axis.
    /// </summary>
    public double FocusDensityX => 1.0 / FocusSectionX;

    /// <summary>Linear density of the focus view along the vertical axis.</summary>
    public double FocusDensityY => 1.0 / FocusSectionY;
}