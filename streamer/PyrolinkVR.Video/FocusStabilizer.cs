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
    private bool _hasLiveGazeState;
    private double _gazeLostSec;
    private bool _lastFrameSnapped;
    private bool _isHoldingBlink;
    private bool _hasPrevRaw;
    private double _prevRawLX;
    private double _prevRawLY;
    private double _prevRawRX;
    private double _prevRawRY;
    private double _prevRawSpeed;
    private double _lastLeadNdc;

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

    /// <summary>Whether the last adaptive update snapped immediately for a saccade.</summary>
    public bool LastFrameSnapped => _lastFrameSnapped;

    /// <summary>Whether the stabilizer is currently holding the last gaze across a brief blink.</summary>
    public bool IsHoldingBlink => _isHoldingBlink;

    /// <summary>Magnitude of bounded saccade lead (in NDC) applied on the last adaptive update.</summary>
    public double LastLeadNdc => _lastLeadNdc;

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
        _hasLiveGazeState = false;
        _gazeLostSec = 0;
        _lastFrameSnapped = false;
        _isHoldingBlink = false;
        _hasPrevRaw = false;
        _prevRawLX = 0;
        _prevRawLY = 0;
        _prevRawRX = 0;
        _prevRawRY = 0;
        _prevRawSpeed = 0;
        _lastLeadNdc = 0;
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

    /// <summary>
    /// Low-latency eye-tracking layout update combining:
    /// 1) a fixation deadband to prevent crop-edge shimmer from micro-tremor,
    /// 2) One-Euro velocity-adaptive smoothing for smooth pursuit,
    /// 3) immediate snap (zero lag) on fast saccades (exploiting saccadic suppression), and
    /// 4) brief hold-last-gaze across blinks so blinking does not snap to center and back.
    /// </summary>
    public ViewLayout UpdateLayoutAdaptive(
        bool hasLiveGaze,
        double? gazeXLeft,
        double? gazeYLeft,
        double? gazeXRight,
        double? gazeYRight,
        double staticCenterXLeft,
        double staticCenterYLeft,
        double staticCenterXRight,
        double staticCenterYRight,
        ViewSplitSettings requested,
        double dtSec,
        double blinkHoldSec = 0.22,
        double deadbandNdc = 0.025,
        double saccadeJumpNdc = 0.08,
        double saccadeSpeedNdcPerSec = 2.8,
        double saccadeLeadSec = 0.014,
        double maxLeadNdc = 0.12,
        double tileSafeFraction = 0.35)
    {
        var want = requested.Clamped();
        var dt = Math.Clamp(dtSec, 0.002, 0.100);
        _lastFrameSnapped = false;
        _isHoldingBlink = false;
        _lastLeadNdc = 0;

        // Section hysteresis is always applied consistently.
        if (!_hasState)
        {
            _sectionX = want.FocusSectionX;
            _sectionY = want.FocusSectionY;
        }
        else
        {
            if (Math.Abs(want.FocusSectionX - _sectionX) > _sectionHysteresis)
                _sectionX = want.FocusSectionX;
            if (Math.Abs(want.FocusSectionY - _sectionY) > _sectionHysteresis)
                _sectionY = want.FocusSectionY;
        }
        var sectionSettings = want with { FocusSectionX = _sectionX, FocusSectionY = _sectionY };

        bool validLive = hasLiveGaze &&
                         gazeXLeft.HasValue && gazeYLeft.HasValue &&
                         gazeXRight.HasValue && gazeYRight.HasValue;

        if (!validLive)
        {
            _hasPrevRaw = false;
            _prevRawSpeed = 0;
            if (_hasLiveGazeState && _hasState && _hasRightState)
            {
                _gazeLostSec += dt;
                if (_gazeLostSec <= blinkHoldSec)
                {
                    // Blink or brief dropout: keep the focus tile locked where the user was looking.
                    _isHoldingBlink = true;
                    return ViewLayout.Create(_centerX, _centerY, _centerXRight, _centerYRight, sectionSettings);
                }
                // Prolonged loss: smoothly return toward the optical static center instead of hard-jumping.
                _hasLiveGazeState = false;
            }

            if (!_hasState || !_hasRightState)
            {
                _hasState = true;
                _hasRightState = true;
                _centerX = staticCenterXLeft;
                _centerY = staticCenterYLeft;
                _centerXRight = staticCenterXRight;
                _centerYRight = staticCenterYRight;
            }
            else
            {
                _centerX += (staticCenterXLeft - _centerX) * _positionSmoothing;
                _centerY += (staticCenterYLeft - _centerY) * _positionSmoothing;
                _centerXRight += (staticCenterXRight - _centerXRight) * _positionSmoothing;
                _centerYRight += (staticCenterYRight - _centerYRight) * _positionSmoothing;
            }
            return ViewLayout.Create(_centerX, _centerY, _centerXRight, _centerYRight, sectionSettings);
        }

        _gazeLostSec = 0;
        var reqLX = gazeXLeft!.Value;
        var reqLY = gazeYLeft!.Value;
        var reqRX = gazeXRight!.Value;
        var reqRY = gazeYRight!.Value;

        // Compute raw eye velocity from the un-predicted previous gaze sample so lead never
        // feeds back into velocity estimation.
        double rawVxL = 0, rawVyL = 0, rawVxR = 0, rawVyR = 0, rawSpeed = 0;
        if (_hasPrevRaw)
        {
            rawVxL = (reqLX - _prevRawLX) / dt;
            rawVyL = (reqLY - _prevRawLY) / dt;
            rawVxR = (reqRX - _prevRawRX) / dt;
            rawVyR = (reqRY - _prevRawRY) / dt;
            rawSpeed = Math.Max(
                Math.Sqrt(rawVxL * rawVxL + rawVyL * rawVyL),
                Math.Sqrt(rawVxR * rawVxR + rawVyR * rawVyR));
        }
        bool inSaccadeFlight = _hasPrevRaw &&
                               saccadeLeadSec > 0 &&
                               rawSpeed >= saccadeSpeedNdcPerSec &&
                               rawSpeed >= _prevRawSpeed * 0.65;
        _prevRawLX = reqLX;
        _prevRawLY = reqLY;
        _prevRawRX = reqRX;
        _prevRawRY = reqRY;
        _prevRawSpeed = rawSpeed;
        _hasPrevRaw = true;

        if (!_hasState || !_hasRightState)
        {
            _hasState = true;
            _hasRightState = true;
            _hasLiveGazeState = true;
            _centerX = reqLX;
            _centerY = reqLY;
            _centerXRight = reqRX;
            _centerYRight = reqRY;
            return ViewLayout.Create(_centerX, _centerY, _centerXRight, _centerYRight, sectionSettings);
        }

        _hasLiveGazeState = true;

        // Apply bounded saccade lead only during active saccade flight (never on deceleration
        // or fixation), and cap lead to <= 35% of the tile width (and <= maxLeadNdc) so even if
        // the eye stops dead on the very next millisecond, the landing point stays inside the
        // sharp focus tile with zero overshoot blur.
        var targetLX = reqLX;
        var targetLY = reqLY;
        var targetRX = reqRX;
        var targetRY = reqRY;
        if (inSaccadeFlight)
        {
            var tileSafeCap = Math.Min(maxLeadNdc, tileSafeFraction * Math.Min(_sectionX, _sectionY));
            if (tileSafeCap > 0)
            {
                static (double Lx, double Ly, double Mag) ClampLead(double vx, double vy, double leadSec, double cap)
                {
                    var lx = vx * leadSec;
                    var ly = vy * leadSec;
                    var mag = Math.Sqrt(lx * lx + ly * ly);
                    if (mag > cap && mag > 1e-9)
                    {
                        var s = cap / mag;
                        lx *= s;
                        ly *= s;
                        mag = cap;
                    }
                    return (lx, ly, mag);
                }
                var (leadLX, leadLY, magL) = ClampLead(rawVxL, rawVyL, saccadeLeadSec, tileSafeCap);
                var (leadRX, leadRY, magR) = ClampLead(rawVxR, rawVyR, saccadeLeadSec, tileSafeCap);
                targetLX = Math.Clamp(reqLX + leadLX, -1.0, 1.0);
                targetLY = Math.Clamp(reqLY + leadLY, -1.0, 1.0);
                targetRX = Math.Clamp(reqRX + leadRX, -1.0, 1.0);
                targetRY = Math.Clamp(reqRY + leadRY, -1.0, 1.0);
                _lastLeadNdc = Math.Max(magL, magR);
            }
        }

        var dxL = targetLX - _centerX;
        var dyL = targetLY - _centerY;
        var distL = Math.Sqrt(dxL * dxL + dyL * dyL);

        var dxR = targetRX - _centerXRight;
        var dyR = targetRY - _centerYRight;
        var distR = Math.Sqrt(dxR * dxR + dyR * dyR);

        var maxDist = Math.Max(distL, distR);
        var speed = maxDist / dt;

        if (!inSaccadeFlight && maxDist <= deadbandNdc)
        {
            // Inside fixation deadband: hold position steady to avoid crop-edge shimmer.
            return ViewLayout.Create(_centerX, _centerY, _centerXRight, _centerYRight, sectionSettings);
        }

        double alpha;
        if (inSaccadeFlight || maxDist >= saccadeJumpNdc || speed >= saccadeSpeedNdcPerSec)
        {
            // Saccade: snap immediately so the sharp tile is waiting when the eye lands.
            alpha = 1.0;
            _lastFrameSnapped = true;
        }
        else
        {
            // One-Euro adaptive low-pass filter for smooth pursuit.
            const double minCutoffHz = 4.0;
            const double beta = 6.0;
            var cutoffHz = minCutoffHz + beta * speed;
            var tau = 1.0 / (2.0 * Math.PI * cutoffHz);
            alpha = Math.Clamp(1.0 / (1.0 + tau / dt), 0.15, 0.95);
        }

        _centerX += dxL * alpha;
        _centerY += dyL * alpha;
        _centerXRight += dxR * alpha;
        _centerYRight += dyR * alpha;

        return ViewLayout.Create(_centerX, _centerY, _centerXRight, _centerYRight, sectionSettings);
    }
}