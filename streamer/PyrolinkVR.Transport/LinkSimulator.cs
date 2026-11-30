namespace PyrolinkVR.Transport;

/// <summary>
/// A deterministic model of a lossy datagram link, for repeatable tests.
///
/// <para>
/// Repeatability is the whole point of a loopback + link simulator harness:
/// a test that passes or fails depending on the machine's load tells you nothing.
/// This simulator is seeded and pure, so a given seed produces byte-identical
/// delivery, loss and reorder decisions on every machine and every run.
/// </para>
///
/// <para>
/// It models the four behaviours that actually break a datagram protocol and that
/// unit tests written against an in-order in-memory queue never exercise:
/// <b>loss</b> (a datagram vanishes), <b>duplication</b> (UDP can duplicate),
/// <b>reordering</b> (datagrams arrive out of order — the case the replay window
/// exists for), and <b>burst loss</b> (a contiguous run of datagrams vanishes,
/// which is how Wi-Fi actually loses packets and which single-loss XOR parity
/// cannot repair).
/// </para>
///
/// <para>
/// Deliberately not modelled: variable latency, congestion, and queueing. Those are
/// the ABR controller's inputs and are exercised through timing, not through this
/// simulator — mixing them in would make the loss tests non-deterministic.
/// </para>
/// </summary>
public sealed class LinkSimulator
{
    private readonly XorShift _random;

    /// <summary>Probability in [0,1] that any one datagram is lost.</summary>
    public double LossProbability { get; init; }

    /// <summary>Probability in [0,1] that a delivered datagram is duplicated.</summary>
    public double DuplicateProbability { get; init; }

    /// <summary>
    /// Maximum reorder distance in datagrams. 0 delivers strictly in order. A
    /// datagram is displaced forward by a random amount in [0, this], which is
    /// enough to exercise the replay window without simulating continuous jitter.
    /// </summary>
    public int MaxReorder { get; init; }

    /// <summary>
    /// Average length of a loss burst, in datagrams. 0 disables burst loss and
    /// loss becomes independent per datagram. Values above 0 model the correlated
    /// loss of a real radio link.
    /// </summary>
    public double BurstLength { get; init; }

    /// <summary>Seed for the deterministic PRNG.</summary>
    public int Seed { get; init; }

    public LinkSimulator()
    {
        Seed = 1;
        _random = new XorShift(Seed);
    }

    private LinkSimulator(int seed)
    {
        Seed = seed;
        _random = new XorShift(seed);
    }

    /// <summary>Creates a simulator with an explicit seed, for a fresh test case.</summary>
    public static LinkSimulator WithSeed(int seed, double loss = 0, int maxReorder = 0, double burst = 0, double duplicate = 0)
        => new(seed)
        {
            LossProbability = loss,
            MaxReorder = maxReorder,
            BurstLength = burst,
            DuplicateProbability = duplicate,
        };

    /// <summary>
    /// Transmits a batch of datagrams through the modelled link. Returns the
    /// surviving datagrams in delivery order, with duplicates inserted next to
    /// their original so a duplicate is delivered back-to-back — the hardest
    /// ordering for a replay window to reject correctly.
    /// </summary>
    /// <remarks>
    /// The simulator holds no state between calls, so calling it twice with the
    /// same input produces the same output only if you also reuse the same
    /// instance: the PRNG advances. That is intentional — a test that loops over
    /// many frames should see independent loss draws.
    /// </remarks>
    public IReadOnlyList<T> Transmit<T>(IReadOnlyList<T> datagrams)
    {
        if (datagrams.Count == 0) return Array.Empty<T>();

        var deliveries = new List<(T Item, long Delivery)>(datagrams.Count);
        var inBurst = 0;

        for (var i = 0; i < datagrams.Count; i++)
        {
            var lost = inBurst > 0 ? true : ShouldLose();

            if (lost && BurstLength > 0)
            {
                if (inBurst == 0) inBurst = SampleBurstLength();
                inBurst--;
            }
            else if (!lost)
            {
                inBurst = 0;
            }

            if (lost) continue;

            var delivery = i + (MaxReorder > 0 ? _random.Next(MaxReorder + 1) : 0);
            deliveries.Add((datagrams[i], delivery));

            if (DuplicateProbability > 0 && _random.NextDouble() < DuplicateProbability)
            {
                deliveries.Add((datagrams[i], delivery));
            }
        }

        // Stable sort by delivery position: a datagram and its duplicate keep
        // their relative order, so the duplicate is genuinely a replay of the
        // first copy rather than a second distinct datagram.
        return deliveries
            .OrderBy(d => d.Delivery)
            .Select(d => d.Item)
            .ToArray();
    }

    /// <summary>
    /// Single Bloom-free loss decision. With burst loss enabled, this is only
    /// consulted when no burst is in progress.
    /// </summary>
    private bool ShouldLose()
    {
        if (LossProbability <= 0) return false;
        return _random.NextDouble() < LossProbability;
    }

    /// <summary>
    /// Burst lengths are geometric with mean <see cref="BurstLength"/>: a run of
    /// losses is self-limiting, so a pathological draw cannot swallow a whole
    /// frame. Clamped to a sane maximum for the same reason.
    /// </summary>
    private int SampleBurstLength()
    {
        if (BurstLength <= 0) return 0;

        var mean = Math.Max(1e-9, BurstLength);
        var u = Math.Max(1e-9, _random.NextDouble());
        var length = (int)Math.Ceiling(-mean * Math.Log(u));
        return Math.Clamp(length, 1, 64);
    }

    /// <summary>
    /// A small, fast, deterministic PRNG. Not cryptographic and not intended to
    /// be: the only requirement is that the same seed replays identically across
    /// runtimes and platforms, which rules out anything the BCL might reimplement.
    /// </summary>
    private sealed class XorShift
    {
        private uint _x;
        private uint _y;
        private uint _z;
        private uint _w;

        public XorShift(int seed)
        {
            // Spread the seed so nearby seeds do not produce correlated streams.
            var s = (uint)seed * 2654435761u;
            _x = s | 1u;
            _y = s ^ 0x9E3779B9u;
            _z = s + 0x85EBCA6Bu;
            _w = s ^ 0xC2B2AE35u;
        }

        public uint Next()
        {
            var t = _x ^ (_x << 11);
            _x = _y;
            _y = _z;
            _z = _w;
            _w = _w ^ (_w >> 19) ^ t ^ (t >> 8);
            return _w;
        }

        /// <summary>Uniform in [0, maxExclusive).</summary>
        public int Next(int maxExclusive)
        {
            if (maxExclusive <= 1) return 0;
            return (int)(Next() % (uint)maxExclusive);
        }

        /// <summary>Uniform in [0, 1).</summary>
        public double NextDouble() => (Next() >> 8) / 16777216.0;
    }
}