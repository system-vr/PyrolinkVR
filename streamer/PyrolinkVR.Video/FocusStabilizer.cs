namespace PyrolinkVR.Video;

/// <summary>
/// Damps focus-rectangle movement so the high-density region glides rather than
/// jitters.
///
/// <para>
/// Two distinct behaviours, and they solve different problems:
/// </para>
/// <list type="number">
/// <item><b>Hysteresis on size.</b> The focus section only changes when the
/// requested change exceeds a dead band. Without this, a gaze point hovering near
/// a section boundary makes the rectangle tick in and out at frame rate — visible
/// as a pulsing sharp region.</item>
/// <item><b>Smoothing on position.</b> The centre lerps toward the request instead
/// of snapping. Without this, saccades move the rectangle abruptly, and the edge
/// of the high-density area is a more objectionable artefact than a blurred
/// periphery.</item>
/// </list>
///
/// <para>
/// This is deliberately separate from gaze <i>prediction</i>. Prediction
/// leads the eye; this lags the prediction slightly to remove jitter. The two pull
/// in opposite directions, and keeping them in one place would make neither
/// tunable.
/// </para>
/// </summary>
public sealed class FocusStabilizer
{
    private readonly double _positionSmoothing;
    private readonly double _sectionHysteresis;

    private bool _hasState;
    private double _centerX;
    private double _centerY;
    private bool _hasRightState;
    private double _centerXRight;
    private double _centerYRight;
    private double _sectionX;
    private double _sectionY;

    public FocusStabilizer(double positionSmoothing = 0.35, double sectionHysteresis = 0.04)
    {
        if (positionSmoothing <= 0 || positionSmoothing > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(positionSmoothing), "Must be in (0, 1]");
        }
        if (sectionHysteresis < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sectionHysteresis), "Must be >= 0");
        }

        _positionSmoothing = positionSmoothing;
        _sectionHysteresis = sectionHysteresis;
    }

    /// <summary>Whether any state has been accumulated yet.</summary>
    public bool HasState => _hasState;

    /// <summary>The damped centre currently in effect, in normalised tangent space.</summary>
    public double CenterX => _centerX;
    public double CenterY => _centerY;

    /// <summary>The damped section currently in effect.</summary>
    public double SectionX => _sectionX;
    public double SectionY => _sectionY;

    /// <summary>Drops accumulated state; the next update adopts its input directly.</summary>
    public void Reset()
    {
        _hasState = false;
        _centerX = 0;
        _centerY = 0;
        _hasRightState = false;
        _centerXRight = 0;
        _centerYRight = 0;
        _sectionX = 0;
        _sectionY = 0;
    }

    /// <summary>
    /// Feeds a requested gaze centre and section, returning the damped values to
    /// use for this frame.
    /// </summary>
    public ViewSplitSettings Update(double requestedCenterX, double requestedCenterY, ViewSplitSettings requested)
    {
        var want = requested.Clamped();

        if (!_hasState)
        {
            // First frame adopts the request: starting from zero would make the
            // focus region sweep in from the centre, which reads as a glitch at
            // session start.
            _hasState = true;
            _centerX = requestedCenterX;
            _centerY = requestedCenterY;
            _sectionX = want.FocusSectionX;
            _sectionY = want.FocusSectionY;
            return want;
        }

        _centerX += (requestedCenterX - _centerX) * _positionSmoothing;
        _centerY += (requestedCenterY - _centerY) * _positionSmoothing;

        // Sections only move when the request is outside the dead band, then jump
        // straight to it. Interpolating sizes would make the region grow and
        // shrink continuously, causing visible quality pumping; a step at a dead
        // band boundary is invisible, whereas continuous shimmer is not.
        if (Math.Abs(want.FocusSectionX - _sectionX) > _sectionHysteresis)
        {
            _sectionX = want.FocusSectionX;
        }
        if (Math.Abs(want.FocusSectionY - _sectionY) > _sectionHysteresis)
        {
            _sectionY = want.FocusSectionY;
        }

        return want with { FocusSectionX = _sectionX, FocusSectionY = _sectionY };
    }

    /// <summary>
    /// Builds the current frame's layout using the damped values. This is the entry
    /// point the encoder calls: it takes the raw gaze and returns a stable layout.
    /// </summary>
    public ViewLayout UpdateLayout(
        double? gazeXLeft,
        double? gazeYLeft,
        double? gazeXRight,
        double? gazeYRight,
        ViewSplitSettings requested)
    {
        // A null gaze means "unusable": fall back to centred but keep the damped
        // section, so the transition into fixed mode does not also resize the
        // region (two visible changes at once is worse than one).
        if (gazeXLeft is null || gazeYLeft is null || gazeXRight is null || gazeYRight is null)
        {
            var fixedSettings = Update(0, 0, requested);
            _hasRightState = false;
            _centerXRight = 0;
            _centerYRight = 0;
            return ViewLayout.Fixed(fixedSettings);
        }

        var left = Update(gazeXLeft.Value, gazeYLeft.Value, requested);
        if (!_hasRightState)
        {
            _hasRightState = true;
            _centerXRight = gazeXRight.Value;
            _centerYRight = gazeYRight.Value;
        }
        else
        {
            _centerXRight += (gazeXRight.Value - _centerXRight) * _positionSmoothing;
            _centerYRight += (gazeYRight.Value - _centerYRight) * _positionSmoothing;
        }

        return ViewLayout.Create(_centerX, _centerY, _centerXRight, _centerYRight, left);
    }
}