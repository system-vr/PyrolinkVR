namespace PyrolinkVR.Transport;

/// <summary>
/// The slow rate-control loop (streamer/rate-control.md §1): converts link measurements
/// into a target bitrate. It never produces a per-frame number and never reads
/// the encoder's output — that separation keeps ABR from causing visible quality pumping.
///
/// <para>
/// The control law is delay-based rather than loss-based, because the
/// measurements established that this link saturates in queueing delay long
/// before it starts dropping datagrams. Loss-based control reacts after the
/// damage is visible; a delay trend is the earlier signal.
/// </para>
///
/// <para>
/// Asymmetric on purpose: cuts are immediate (multiplicative), increases are
/// gated and additive. Cutting late costs a visible stutter; increasing early
/// costs a little bandwidth. That asymmetry is the difference between a control
/// loop a user notices and one they do not.
/// </para>
/// </summary>
public sealed class RateController
{
    /// <summary>Queueing delay above which the link is considered congested.</summary>
    public double DelayThresholdMs { get; init; } = 20.0;

    /// <summary>Multiplicative decrease applied when congested. 0.85 = a 15% cut.</summary>
    public double DecreaseFactor { get; init; } = 0.85;

    /// <summary>Bytes-per-second increase per successful interval. ~2 Mbps per 100 ms.</summary>
    public double AdditiveIncreaseBps { get; init; } = 250_000;

    /// <summary>Intervals of clean measurement required before increasing.</summary>
    public int IncreaseHoldIntervals { get; init; } = 3;

    /// <summary>Absolute ceiling from the device profile or live user setting.</summary>
    public required double MaxBps { get; set; }

    /// <summary>Updates the ceiling in real time and applies it immediately.</summary>
    public void SetCeilingBps(double maxBps)
    {
        MaxBps = Math.Max(MinBps, maxBps);
        CurrentBps = MaxBps;
        _cleanIntervals = 0;
        _learnedCeilingBps = 0;
        _soakCleanIntervals = 0;
        LastUpdateDecreased = false;
    }

    /// <summary>Clears learned congestion-knee history (e.g. when re-targeting a new client).</summary>
    public void ResetLearnedCeiling()
    {
        _cleanIntervals = 0;
        _learnedCeilingBps = 0;
        _soakCleanIntervals = 0;
        LastUpdateDecreased = false;
    }

    /// <summary>Absolute floor; below this the session is unusable and should say so.</summary>
    public double MinBps { get; init; } = 8_000_000; // 8 Mbps

    /// <summary>Starting rate, from the profile's recommended bitrate.</summary>
    public required double CurrentBps { get; set; }

    /// <summary>Dynamic soft congestion knee learned from recent cuts (0 when probing unconstrained).</summary>
    public double LearnedCeilingBps => _learnedCeilingBps;

    private int _cleanIntervals;
    private double _learnedCeilingBps;
    private int _soakCleanIntervals;

    /// <summary>True while the controller is holding off an increase.</summary>
    public bool InHold => _cleanIntervals < IncreaseHoldIntervals;

    /// <summary>True if the last update reduced the rate.</summary>
    public bool LastUpdateDecreased { get; private set; }

    /// <summary>True if the rate has hit the floor; the session cannot adapt further.</summary>
    public bool AtFloor => CurrentBps <= MinBps;

    /// <summary>
    /// Feeds one measurement interval (the ~10 Hz LinkStats cadence).
    /// </summary>
    /// <param name="queueingDelayMs">
    /// One-way queueing delay in ms. This is the difference between measured
    /// one-way delay and the path's minimum, not the raw RTT — raw RTT on a
    /// Wi-Fi link includes a large constant that would mask the trend.
    /// </param>
    /// <param name="lossPercent">Datagram loss over the interval, 0..100.</param>
    /// <param name="throughputSaturated">
    /// True when a congestion signal reflects genuine throughput saturation (packet loss or sustained
    /// high airtime occupancy) and should update the learned ceiling; false for isolated zero-loss RF
    /// retry spikes that need an immediate queue-drain cut without ratcheting the ceiling down.
    /// </param>
    /// <param name="headroomRatio">
    /// Normalized [0, 1] observed link headroom on clean intervals (from spare airtime and low queue
    /// delay). Higher headroom relaxes the learned ceiling faster; tight links soak conservatively.
    /// </param>
    /// <returns>The new target rate in bits per second.</returns>
    public double Update(
        double queueingDelayMs,
        double lossPercent,
        bool throughputSaturated = true,
        double headroomRatio = 0.0)
    {
        LastUpdateDecreased = false;

        // Sustained loss means the queue overflowed: the current rate is already
        // too high, whatever the delay says.
        var congested = queueingDelayMs > DelayThresholdMs || lossPercent > 1.0;

        if (congested)
        {
            var preCutBps = CurrentBps;
            // Multiplicative decrease, scaled by whichever signal is worse: queueing delay
            // or packet loss. Using max(delaySeverity, lossSeverity) ensures loss-only
            // congestion with low measured delay still applies a meaningful cut.
            var delaySeverity = DelayThresholdMs > 0.0
                ? Math.Clamp(queueingDelayMs / (DelayThresholdMs * 4.0), 0.0, 1.0)
                : 0.0;
            var lossSeverity = lossPercent > 1.0
                ? Math.Clamp(lossPercent / 10.0, 0.25, 1.0)
                : 0.0;
            var severity = Math.Max(delaySeverity, lossSeverity);
            var factor = 1.0 - (1.0 - DecreaseFactor) * severity;
            CurrentBps = Math.Max(MinBps, preCutBps * factor);
            if (throughputSaturated || lossPercent > 1.0)
            {
                var minRecoveryRoom = Math.Min(MaxBps, CurrentBps + AdditiveIncreaseBps);
                var sampleKnee = Math.Clamp(Math.Max(minRecoveryRoom, preCutBps * 0.94), MinBps, MaxBps);
                _learnedCeilingBps = _learnedCeilingBps <= 0.0
                    ? sampleKnee
                    : Math.Min(_learnedCeilingBps, _learnedCeilingBps * 0.5 + sampleKnee * 0.5);
            }
            _cleanIntervals = 0;
            _soakCleanIntervals = 0;
            LastUpdateDecreased = true;
            return CurrentBps;
        }

        // Clean interval: count toward an increase.
        if (_cleanIntervals < IncreaseHoldIntervals)
        {
            _cleanIntervals++;
            return CurrentBps;
        }

        _soakCleanIntervals++;

        // Additive increase with learned congestion-knee damping: recover briskly far below
        // the knee, taper smoothly as rate approaches the knee, and lift the knee upward
        // dynamically faster when measured airtime and queue headroom confirm spare capacity.
        if (_learnedCeilingBps > 0.0)
        {
            var clampedHeadroom = Math.Clamp(headroomRatio, 0.0, 1.0);
            var soakIntervalsBeforeProbe = (int)Math.Round(120.0 - 85.0 * clampedHeadroom);
            var probeMultiplier = 0.40 + 1.60 * clampedHeadroom;
            if (_soakCleanIntervals >= soakIntervalsBeforeProbe)
            {
                _learnedCeilingBps = Math.Min(MaxBps, _learnedCeilingBps + AdditiveIncreaseBps * probeMultiplier);
                _soakCleanIntervals = Math.Max(0, soakIntervalsBeforeProbe - 10);
            }

            if (CurrentBps >= _learnedCeilingBps)
            {
                return CurrentBps;
            }

            var kneeWarn = _learnedCeilingBps * 0.85;
            var stepBps = AdditiveIncreaseBps;
            if (CurrentBps > kneeWarn)
            {
                var span = Math.Max(1.0, _learnedCeilingBps - kneeWarn);
                var proximity = Math.Clamp((CurrentBps - kneeWarn) / span, 0.0, 1.0);
                stepBps *= 1.0 - (0.82 - 0.35 * clampedHeadroom) * proximity;
            }
            CurrentBps = Math.Min(MaxBps, Math.Min(_learnedCeilingBps, CurrentBps + stepBps));
            return CurrentBps;
        }

        CurrentBps = Math.Min(MaxBps, CurrentBps + AdditiveIncreaseBps);
        return CurrentBps;
    }

    /// <summary>
    /// Per-frame payload budget derived from the current target — the handoff to
    /// the frame loop. Uses the wire-rate composition from rate-control.md §2,
    /// so the encoder is budgeting what the link can actually carry.
    /// </summary>
    /// <param name="refreshHz">Display refresh rate.</param>
    /// <param name="fecRatio">FEC parity ratio, e.g. 0.25 for 4:1.</param>
    /// <param name="headerBytes">IP/UDP plus protocol header bytes per datagram.</param>
    /// <param name="payloadBytesPerFragment">Datagram payload size.</param>
    /// <param name="sideChannelBps">Rate reserved for tracking, audio, feedback, ping.</param>
    public int FrameBudgetBytes(
        int refreshHz,
        double fecRatio,
        int headerBytes,
        int payloadBytesPerFragment,
        double sideChannelBps)
    {
        if (refreshHz <= 0) throw new ArgumentOutOfRangeException(nameof(refreshHz));
        if (payloadBytesPerFragment <= 0) throw new ArgumentOutOfRangeException(nameof(payloadBytesPerFragment));

        var usable = Math.Max(0, CurrentBps - sideChannelBps);
        var headerFactor = 1.0 + (double)headerBytes / payloadBytesPerFragment;
        var payloadBps = usable / ((1 + fecRatio) * headerFactor);
        return (int)(payloadBps / refreshHz / 8);
    }
}