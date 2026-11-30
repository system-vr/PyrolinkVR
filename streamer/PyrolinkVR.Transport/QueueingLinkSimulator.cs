namespace PyrolinkVR.Transport;

/// <summary>
/// A deterministic model of the bottleneck queue that produces the ABR's
/// delay signal, for repeatable tests.
///
/// <para>
/// <see cref="LinkSimulator"/> deliberately excludes latency ("variable latency,
/// congestion, and queueing ... are the ABR controller's inputs and are exercised
/// through timing, not through this simulator"), and non-deterministic timing tests
/// measure the host scheduler rather than the protocol. This model supplies the missing
/// half: it turns the sent byte rate into a queue depth, and the queue depth into the
/// one-way queueing delay the controller consumes.
/// </para>
///
/// <para>
/// The model is a single FIFO bottleneck with a fixed service rate, stepped
/// analytically per interval rather than per datagram. That is deliberate — at
/// 100k+ datagrams/s a per-datagram simulation would cost more than the product
/// code — and it is sufficient because ABR needs the queue's <em>trend</em> over
/// hundreds of milliseconds, not per-datagram arrival times.
/// </para>
///
/// <para>
/// Queue depth is measured in milliseconds of service, not bytes: a ms-denominated
/// queue lets the delay be read directly, and makes the model independent of the
/// datagram size.
/// </para>
/// </summary>
public sealed class QueueingLinkSimulator
{
    private double _queueMs;

    /// <summary>Service rate of the bottleneck, in bits per second. The link
    /// saturates at exactly this rate.</summary>
    public required double CapacityBps { get; init; }

    /// <summary>
    /// Path latency floor in ms: everything that is not queueing. The controller
    /// must be given <see cref="QueueingDelayMs"/>, never the raw delay, because
    /// this constant would swamp the trend.
    /// </summary>
    public double BaseDelayMs { get; init; } = 5.0;

    /// <summary>
    /// Kernel/radio buffer depth in ms. A queue longer than this spills: the
    /// excess is lost, which is how a real bottleneck behaves and why sustained
    /// loss and high delay appear together. Default 200 ms.
    /// </summary>
    public double BufferMs { get; init; } = 200.0;

    /// <summary>Current queue depth in ms of service.</summary>
    public double QueueMs => _queueMs;

    /// <summary>Total loss over this link's life, in [0,1].</summary>
    public double LossFraction => _sentBytes == 0 ? 0 : (double)_lostBytes / _sentBytes;

    private long _sentBytes;
    private long _lostBytes;

    /// <summary>
    /// Pushes one interval of traffic. Returns the measurement a real streamer
    /// would compute from timestamps and sequence numbers.
    /// </summary>
    /// <param name="intervalSeconds">Interval length, e.g. 0.1 for the 10 Hz cadence.</param>
    /// <param name="sentBytes">Bytes offered to the link during the interval
    /// (wire bytes, including headers, FEC and side channels).</param>
    public LinkSample Step(double intervalSeconds, long sentBytes)
    {
        if (intervalSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(intervalSeconds));

        _sentBytes += sentBytes;

        // Offered load in ms of service over this interval, vs the interval length.
        var offeredMs = sentBytes * 8000.0 / CapacityBps;
        var intervalMs = intervalSeconds * 1000.0;

        // A single FIFO with constant service: the backlog grows by whatever the
        // interval offered beyond what the link could serve.
        var backlog = Math.Max(0.0, _queueMs + offeredMs - intervalMs);

        // Anything beyond the buffer is dropped, not queued.
        double lostMs = 0;
        if (backlog > BufferMs)
        {
            lostMs = backlog - BufferMs;
            backlog = BufferMs;
        }

        _queueMs = backlog;

        // Loss is the fraction of this interval's bytes that did not make it. The
        // conversion ignored the head-of-line ordering deliberately: at this
        // timescale only the total matters to ABR.
        double lossPercent = 0;
        if (offeredMs > 0 && lostMs > 0)
        {
            lossPercent = Math.Min(100.0, lostMs / offeredMs * 100.0);
            _lostBytes += (long)(sentBytes * (lossPercent / 100.0));
        }

        return new LinkSample(
            QueueingDelayMs: _queueMs,
            OneWayDelayMs: BaseDelayMs + _queueMs,
            LossPercent: lossPercent);
    }

    /// <summary>Total delay a receiver would measure, including the floor.</summary>
    public double OneWayDelayMs => BaseDelayMs + _queueMs;

    /// <summary>Drains the queue without offering new traffic — a stalled
    /// encoder, the recovery path after a cut.</summary>
    public LinkSample Idle(double intervalSeconds)
    {
        if (intervalSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(intervalSeconds));
        var intervalMs = intervalSeconds * 1000.0;
        _queueMs = Math.Max(0.0, _queueMs - intervalMs);
        return new LinkSample(_queueMs, BaseDelayMs + _queueMs, 0);
    }
}

/// <summary>One interval of link measurement — the ABR's input.</summary>
/// <param name="QueueingDelayMs">
/// Queue depth in ms of service. This is the signal the controller acts on.
/// </param>
/// <param name="OneWayDelayMs">
/// Total one-way delay, floor included. For telemetry/dashboard display; not for the
/// control law.
/// </param>
/// <param name="LossPercent">Bytes lost during the interval, 0..100.</param>
public readonly record struct LinkSample(
    double QueueingDelayMs,
    double OneWayDelayMs,
    double LossPercent);