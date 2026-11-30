namespace PyrolinkVR.Transport;

/// <summary>Fixed terms of the wire-rate composition (rate-control.md §2).</summary>
public sealed class AbrConfig
{
    public int RefreshHz { get; init; } = 90;
    public double FecRatio { get; init; } = 0.25;                  // 4 data + 1 parity
    public int HeaderBytes { get; init; } = 64;                    // 28 IP+UDP + 20 protocol + 16 GCM tag
    public int PayloadBytesPerFragment { get; init; } = DatagramHeader.SafePayloadSize;
    public double SideChannelBps { get; init; } = 2_500_000;       // tracking + audio + feedback + ping
    public double IntervalSeconds { get; init; } = 0.1;            // the 10 Hz LinkStats cadence
}

/// <summary>One ABR step: what the link reported and what the encoder is handed.</summary>
/// <param name="TargetBps">New wire-rate target.</param>
/// <param name="BudgetBytes">Per-frame payload budget derived from it.</param>
/// <param name="Sample">The measurement that produced the decision.</param>
/// <param name="Decreased">True if this step cut the rate.</param>
public readonly record struct AbrDecision(
    double TargetBps,
    int BudgetBytes,
    LinkSample Sample,
    bool Decreased);

/// <summary>
/// Closed-loop ABR controller harness: closes the loop between <see cref="RateController"/>
/// and a simulated link, and hands the encoder a per-frame budget. Models queueing delay
/// (cutting on delay/loss, raising on headroom) for repeatable loopback tests.
/// </summary>
/// <remarks>
/// <para>
/// The loop is genuinely closed: the controller's current target <em>is</em> the
/// offered wire rate, so next interval's queue depends on this interval's decision.
/// Open-loop tests (feeding hand-written delay numbers) cannot catch a controller
/// that oscillates, because they never let the controller's own output come back
/// through the bottleneck. That feedback is the property worth testing.
/// </para>
/// <para>
/// Time is simulated, not measured: the step interval is a parameter. Two runs with
/// the same parameters produce identical decisions on any machine, which is what
/// makes a controller regression a test failure rather than a flake.
/// </para>
/// </remarks>
public sealed class AbrLoop
{
    private readonly RateController _controller;
    private readonly QueueingLinkSimulator _link;
    private readonly AbrConfig _config;

    public AbrLoop(RateController controller, QueueingLinkSimulator link, AbrConfig config)
    {
        _controller = controller;
        _link = link;
        _config = config;
    }

    /// <summary>Creates the standard streamer scenario: a controller starting at
    /// <paramref name="startBps"/> against a link of <paramref name="capacityBps"/>.</summary>
    public static AbrLoop Create(double capacityBps, double startBps, double maxBps, AbrConfig? config = null)
        => new(
            new RateController { MaxBps = maxBps, CurrentBps = startBps },
            new QueueingLinkSimulator { CapacityBps = capacityBps },
            config ?? new AbrConfig());

    public RateController Controller => _controller;
    public QueueingLinkSimulator Link => _link;
    public AbrConfig Config => _config;

    /// <summary>
    /// Runs one interval: offer the current target to the link, measure, update.
    /// </summary>
    public AbrDecision Step()
    {
        // Offered wire bytes for this interval at the current target. This is the
        // whole loop: the decision becomes the next load.
        var sentBytes = (long)(_controller.CurrentBps * _config.IntervalSeconds / 8.0);
        var sample = _link.Step(_config.IntervalSeconds, sentBytes);

        var before = _controller.CurrentBps;
        var target = _controller.Update(sample.QueueingDelayMs, sample.LossPercent);
        var budget = _controller.FrameBudgetBytes(
            _config.RefreshHz,
            _config.FecRatio,
            _config.HeaderBytes,
            _config.PayloadBytesPerFragment,
            _config.SideChannelBps);

        return new AbrDecision(target, budget, sample, target < before);
    }

    /// <summary>Runs a stalled interval: no traffic offered, queue drains.</summary>
    public AbrDecision StepIdle()
    {
        var sample = _link.Idle(_config.IntervalSeconds);
        var before = _controller.CurrentBps;
        var target = _controller.Update(sample.QueueingDelayMs, sample.LossPercent);
        var budget = _controller.FrameBudgetBytes(
            _config.RefreshHz,
            _config.FecRatio,
            _config.HeaderBytes,
            _config.PayloadBytesPerFragment,
            _config.SideChannelBps);
        return new AbrDecision(target, budget, sample, target < before);
    }

    /// <summary>Runs whole seconds of simulated time, returning every decision.
    /// Used by tests and by the dashboard's dry-run view.</summary>
    public IReadOnlyList<AbrDecision> Run(double seconds)
    {
        var steps = (int)Math.Round(seconds / _config.IntervalSeconds);
        var decisions = new List<AbrDecision>(steps);
        for (var i = 0; i < steps; i++) decisions.Add(Step());
        return decisions;
    }
}