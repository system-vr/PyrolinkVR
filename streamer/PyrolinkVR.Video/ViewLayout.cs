namespace PyrolinkVR.Video;

/// <summary>
/// A view's sampling rectangle in normalised tangent space. Coordinates run from
/// -1 (left/bottom edge) to +1 (right/top edge); the canvas spans that whole
/// range. This is deliberately tangent space rather than degrees, because tangent
/// space is what is linear in pixel count.
/// </summary>
public readonly record struct ViewRect(double Left, double Bottom, double Right, double Top)
{
    public double Width => Right - Left;
    public double Height => Top - Bottom;
    public double CenterX => (Left + Right) * 0.5;
    public double CenterY => (Bottom + Top) * 0.5;

    /// <summary>Full field of view: the peripheral view's rectangle.</summary>
    public static ViewRect FullFov => new(-1, -1, 1, 1);

    /// <summary>
    /// Builds a focus rectangle centred on (<paramref name="centerX"/>,
    /// <paramref name="centerY"/>) with the given per-axis half-extents, clamped so
    /// it never leaves the canvas.
    ///
    /// <para>
    /// Clamping matters more than it looks. A gaze-centred rectangle near the edge
    /// of the field would otherwise sample outside the canvas; clamping pulls it
    /// back inside, which means the focus region <i>shifts relative to the gaze</i>
    /// rather than shrinking. That is the correct behaviour: the gaze is near the
    /// edge precisely when the user is looking at something at the edge, and a
    /// rectangle that slides inward still covers it, whereas one that shrank would
    /// not.
    /// </para>
    /// </summary>
    public static ViewRect ForFocus(double centerX, double centerY, ViewSplitSettings settings)
        {
            var s = settings.Clamped();
            var halfX = s.FocusSectionX;
            var halfY = s.FocusSectionY;

            // A section of the full 2-unit tangent range is 2*section wide, so the
            // half-extent is `section` in normalised units.
            var (left, right) = Place(centerX, halfX);
            var (bottom, top) = Place(centerY, halfY);

            return new ViewRect(left, bottom, right, top);
        }

        /// <summary>
        /// Places a window of half-extent <paramref name="half"/> on one axis, sliding
        /// it inside [-1, 1] rather than shrinking it.
        /// </summary>
        private static (double Lo, double Hi) Place(double center, double half)
        {
            // Clamp the centre first so the window is always fully representable.
            var clampedCenter = Math.Clamp(center, -1.0 + half, 1.0 - half);
            return (clampedCenter - half, clampedCenter + half);
        }
}

/// <summary>
/// The sampling rectangles for all four views of a frame, in per-eye tangent
/// space. Produced once per frame from the (predicted, damped) gaze and the
/// session's split settings.
/// </summary>
public readonly record struct ViewLayout(ViewRect FocusLeft, ViewRect FocusRight, ViewRect Peripheral)
{
    /// <summary>
    /// Builds a layout. <paramref name="gazeX"/>/<paramref name="gazeY"/> are the
    /// predicted gaze direction projected into normalised tangent space, per eye.
    ///
    /// <para>
    /// Passing <c>null</c> for the gaze yields the fixed (centred) layout:
    /// whenever gaze is unusable or stale, the focus view stays centred rather
    /// than collapsing the session to single-view encoding.
    /// </para>
    /// </summary>
    public static ViewLayout Create(
        double? gazeXLeft,
        double? gazeYLeft,
        double? gazeXRight,
        double? gazeYRight,
        ViewSplitSettings settings)
    {
        var s = settings.Clamped();

        var focusLeft = ViewRect.ForFocus(gazeXLeft ?? 0.0, gazeYLeft ?? 0.0, s);
        var focusRight = ViewRect.ForFocus(gazeXRight ?? 0.0, gazeYRight ?? 0.0, s);

        return new ViewLayout(focusLeft, focusRight, ViewRect.FullFov);
    }

    /// <summary>Fixed (centred) layout: no gaze, or gaze unusable.</summary>
    public static ViewLayout Fixed(ViewSplitSettings settings) => Create(null, null, null, null, settings);

    public ViewRect For(ViewId view) => view switch
    {
        ViewId.FocusLeft => FocusLeft,
        ViewId.FocusRight => FocusRight,
        ViewId.PeripheralLeft or ViewId.PeripheralRight => Peripheral,
        _ => throw new ArgumentOutOfRangeException(nameof(view)),
    };
}