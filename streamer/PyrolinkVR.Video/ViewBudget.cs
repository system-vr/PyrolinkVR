namespace PyrolinkVR.Video;

/// <summary>
/// Splits a per-frame byte budget across the four coded views.
///
/// <para>
/// The split is not equal, and the reason is the whole point of the architecture:
/// every view is coded at a bpp, not at an equal share of the bytes. The focus
/// views get the reference bpp (0.45) because that is where acuity matters; the
/// peripheral views get the codec's quality floor (0.25) because resolution, not
/// bitrate, has already been spent down there. Bytes therefore follow pixels
/// multiplied by their bpp, and the "split" is really a check that the total fits.
/// </para>
///
/// <para>
/// When it does not fit, the ladder degrades the <b>peripheral scale</b> before it
/// touches the focus bpp. That ordering is deliberate: reducing peripheral
/// resolution is invisible in the focus region, whereas reducing focus bpp is
/// immediately visible. See streamer/rate-control.md §4.
/// </para>
/// </summary>
public static class ViewBudget
{
    /// <summary>The focus view is coded at the codec's reference operating point.</summary>
    public const double FocusBpp = 0.45;

    /// <summary>The peripheral view is coded at the codec's measured quality floor.</summary>
    public const double PeripheralBpp = 0.25;

    /// <summary>
        /// Measured rANS gain: −20.5% bytes at equal quality. Applied here because the
        /// budget the encoder is held to is the entropy-coded output size, not the
        /// pre-entropy coefficient volume.
        /// </summary>
        public const double EntropyFactor = 1 - 0.205;

        /// <summary>
        /// Bytes a single view needs at its nominal bpp, <b>after entropy coding</b>.
        /// </summary>
        /// <param name="view">Which view.</param>
        /// <param name="canvasPxPerEye">Canvas pixels for one eye.</param>
        /// <param name="settings">The split settings; only the axis relevant to the view is used.</param>
        public static long NominalBytesFor(ViewId view, long canvasPxPerEye, ViewSplitSettings settings)
        {
            var s = settings.Clamped();
            var fraction = view switch
            {
                ViewId.FocusLeft or ViewId.FocusRight => s.FocusCanvasFraction,
                ViewId.PeripheralLeft or ViewId.PeripheralRight => s.PeripheralCanvasFraction,
                _ => throw new ArgumentOutOfRangeException(nameof(view)),
            };

            var bpp = IsFocus(view) ? FocusBpp : PeripheralBpp;
            var pixels = canvasPxPerEye * fraction;
            return (long)Math.Ceiling(pixels * bpp / 8.0 * EntropyFactor);
        }

    /// <summary>
    /// Total bytes all four views need at their nominal bpp. Compare against the
    /// per-frame budget to decide whether the settings fit.
    /// </summary>
    public static long NominalTotalBytes(long canvasPxPerEye, ViewSplitSettings settings, int viewsPerEye = 2)
        => viewsPerEye * (
            NominalBytesFor(ViewId.FocusLeft, canvasPxPerEye, settings)
            + NominalBytesFor(ViewId.PeripheralLeft, canvasPxPerEye, settings));

    public static bool IsFocus(ViewId view) => view is ViewId.FocusLeft or ViewId.FocusRight;

    /// <summary>
    /// Allocates the budget across the four views, degrading the peripheral scale
    /// first if it does not fit.
    ///
        /// <param name="budgetBytes">Bytes available for this frame, from
        /// <see cref="FrameBudgetWindow.BudgetForNextFrame"/> so per-frame variance is
        /// absorbed by the window rather than by the ladder.</param>
        /// <param name="canvasPxPerEye">Canvas pixels for one eye.</param>
        /// <param name="desired">The allocation the profile asks for.</param>
        /// <returns>
        /// The settings that fit, plus headroom expressed as a fraction of the budget
        /// (0.18 means 18% spare).
        /// </returns>
        /// </summary>
        public static BudgetPlan Plan(long budgetBytes, long canvasPxPerEye, ViewSplitSettings desired)
    {
        if (budgetBytes <= 0) throw new ArgumentOutOfRangeException(nameof(budgetBytes));
        if (canvasPxPerEye <= 0) throw new ArgumentOutOfRangeException(nameof(canvasPxPerEye));

        var settings = desired.Clamped();
        var nominal = NominalTotalBytes(canvasPxPerEye, settings);

        if (nominal <= budgetBytes)
        {
            return new BudgetPlan(settings, nominal, 1.0 - (double)nominal / budgetBytes, Degraded: false);
        }

        // Does not fit: shrink the peripheral scale. Bytes scale with scale^2, so
        // the required scale is sqrt(remaining / peripheral share).
        var focusBytes = 2 * NominalBytesFor(ViewId.FocusLeft, canvasPxPerEye, settings);
        var peripheralBytes = nominal - focusBytes;

        if (focusBytes >= budgetBytes)
        {
            // Even with no peripheral view at all the focus views do not fit. That
            // is a settings or budget problem, not something scaling can fix:
            // report it with the peripheral collapsed to the minimum so the caller
            // can see how far off it is.
            var minimal = settings with { PeripheralScale = ViewSplitSettings.MinPeripheralScale };
            var minimalTotal = NominalTotalBytes(canvasPxPerEye, minimal);
            return new BudgetPlan(minimal, minimalTotal, 1.0 - (double)minimalTotal / budgetBytes, Degraded: true);
        }

        var allowedPeripheral = budgetBytes - focusBytes;
        var scaleFactor = Math.Sqrt(allowedPeripheral / (double)peripheralBytes);
        var newScale = Math.Clamp(
            settings.PeripheralScale * scaleFactor,
            ViewSplitSettings.MinPeripheralScale,
            1.0);

        var adjusted = settings with { PeripheralScale = newScale };
        var adjustedTotal = NominalTotalBytes(canvasPxPerEye, adjusted);

                // Per-view byte counts are rounded up, so the analytic solution can land a
                // few bytes over. Walk the scale down until it actually fits: a budget the
                // encoder is told it can exceed is worse than a slightly smaller peripheral
                // view, because the overflow shows up as late frames, not as an error.
                while (adjustedTotal > budgetBytes && adjusted.PeripheralScale > ViewSplitSettings.MinPeripheralScale)
                {
                    var over = (double)adjustedTotal / budgetBytes;
                    var nextScale = Math.Max(
                        ViewSplitSettings.MinPeripheralScale,
                        adjusted.PeripheralScale * (1.0 - Math.Clamp(over - 1.0, 0.001, 0.05)));

                    if (Math.Abs(nextScale - adjusted.PeripheralScale) < 1e-9) break;

                    adjusted = adjusted with { PeripheralScale = nextScale };
                    adjustedTotal = NominalTotalBytes(canvasPxPerEye, adjusted);
                }

                return new BudgetPlan(adjusted, adjustedTotal, 1.0 - (double)adjustedTotal / budgetBytes, Degraded: true);
    }

    /// <summary>
    /// The plan that fits, or the closest achievable one, with the headroom that
    /// resulted.
    /// </summary>
    public readonly record struct BudgetPlan(
        ViewSplitSettings Settings,
        long TotalBytes,
        double Headroom,
        bool Degraded);
}