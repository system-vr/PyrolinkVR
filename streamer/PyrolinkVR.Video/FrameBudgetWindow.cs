namespace PyrolinkVR.Video;

/// <summary>
/// The sliding-window frame budget from streamer/rate-control.md section 4.
///
/// <para>
/// A strict per-frame ceiling causes visible quality pumping: an expensive frame gets
/// crushed, the next cheap one does not, and quality oscillates at the beat
/// frequency between content changes. This enforces the budget over a window with
/// a hard per-frame ceiling instead, so one expensive frame costs a gradual
/// adjustment rather than a cliff.
/// </para>
///
/// <para>
/// Borrowing is bounded in both directions: a frame may exceed the nominal budget
/// only up to the hard ceiling, and debt is repaid at a bounded rate. Both
/// bounds exist so a single pathological frame cannot compound into a sustained
/// overshoot.
/// </para>
/// </summary>
public sealed class FrameBudgetWindow
{
    private readonly long[] _history;
    private readonly long _nominalBudget;
    private int _nextSlot;
    private int _samples;
    private long _rollingTotal;

    /// <summary>Never exceed this multiple of the nominal budget in one frame.</summary>
    public const double HardCeilingFactor = 1.15;

    /// <summary>Maximum fraction of the debt repayable per frame.</summary>
    public const double MaxRepaymentFraction = 0.10;

    public FrameBudgetWindow(long nominalBudgetBytes, int windowFrames = 15)
    {
        if (nominalBudgetBytes <= 0) throw new ArgumentOutOfRangeException(nameof(nominalBudgetBytes));
        if (windowFrames < 2) throw new ArgumentOutOfRangeException(nameof(windowFrames), "A window needs at least 2 frames");

        _nominalBudget = nominalBudgetBytes;
        _history = new long[windowFrames];
    }

    /// <summary>The average budget per frame the window must respect.</summary>
    public long NominalBudget => _nominalBudget;

    /// <summary>The absolute per-frame ceiling, above which a frame is not allowed.</summary>
    public long HardCeiling => (long)(_nominalBudget * HardCeilingFactor);

    /// <summary>Bytes the window is currently under (positive) or over (negative) budget.</summary>
    public long Credit
    {
        get
        {
            var accounted = _samples < _history.Length ? _samples : _history.Length;
            // Credit against the frames actually seen, so the first few frames of a
            // session are not treated as being in debt just because the window is
            // not full yet.
            return _nominalBudget * accounted - _rollingTotal;
        }
    }

    /// <summary>
    /// The budget this frame may use: nominal plus available credit, clamped to the
    /// hard ceiling. Never returns less than a floor, because a frame still has to
    /// produce something.
    /// </summary>
    public long BudgetForNextFrame()
    {
        var withCredit = _nominalBudget + Credit;
        // Debt repayment is rate-limited, so a frame following an overshoot is not
        // asked to make up the whole deficit at once.
        var debtFloor = _nominalBudget - (long)(_nominalBudget * MaxRepaymentFraction);
        var target = Math.Max(withCredit, debtFloor);

        return Math.Clamp(target, MinimumBudget, HardCeiling);
    }

    /// <summary>Smallest budget the window will ever hand out.</summary>
    public long MinimumBudget => _nominalBudget / 2;

    /// <summary>Records what a frame actually used. Call once per frame, after encoding.</summary>
    public void Record(long actualBytes)
    {
        if (actualBytes < 0) throw new ArgumentOutOfRangeException(nameof(actualBytes));

        if (_samples >= _history.Length)
        {
            _rollingTotal -= _history[_nextSlot];
        }

        _history[_nextSlot] = actualBytes;
        _rollingTotal += actualBytes;
        _nextSlot = (_nextSlot + 1) % _history.Length;
        if (_samples < _history.Length) _samples++;
    }

    /// <summary>True if the window average is within the nominal budget.</summary>
    public bool IsWithinBudget
    {
        get
        {
            var accounted = _samples < _history.Length ? _samples : _history.Length;
            return accounted == 0 || _rollingTotal <= _nominalBudget * accounted;
        }
    }

    /// <summary>Drops history; used on a settings change so the old allocation's debt does not carry over.</summary>
    public void Reset()
    {
        Array.Clear(_history);
        _rollingTotal = 0;
        _samples = 0;
        _nextSlot = 0;
    }
}