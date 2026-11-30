namespace PyrolinkVR.Transport;

/// <summary>
/// Sender half of the reliable-ordered control channel.
///
/// <para>
/// Control messages must be delivered exactly once, in order. UDP gives neither
/// guarantee, and the AEAD layer must not provide dedup: a GCM nonce may never
/// repeat, so a retransmission is necessarily a <i>new</i> encryption under a new
/// per-channel sequence. Deduplication therefore has to happen above the crypto,
/// by message ordinal.
/// </para>
///
/// <para>
/// The wire convention this class assumes: on the control channel,
/// <c>DatagramHeader.FrameIndex</c> carries the message ordinal, and the payload
/// is the message body. A retransmit re-protects the same ordinal and body under a
/// fresh sequence — which the receiver's replay window accepts (new sequence) and
/// the reliability layer then dedups (old ordinal).
/// </para>
///
/// <para>
/// Loss recovery is NACK-driven: the receiver reports missing ordinals, and the
/// sender retransmits anything unacked after one RTT has elapsed since its last
/// transmission. This is the right shape for a LAN: an RTT is a millisecond or two,
/// so waiting for it costs far less than the bookkeeping of per-packet timers, and
/// there is no congestion window to grow back.
/// </para>
/// </summary>
public sealed class ReliableSendWindow
{
    private sealed class Pending
    {
        public required uint Ordinal;
        public required byte[] Payload;
        public long LastSentTick;
        public int SendCount;
    }

    private readonly List<Pending> _pending = [];
    private readonly int _maxPending;
    private uint _nextOrdinal;

    /// <param name="maxPending">
    /// Bound on unacked messages. Control traffic is small (input snapshots, state
    /// changes, feedback aggregation), so a modest bound is a dead-peer detector:
    /// if the peer has stopped acking this many messages, the session is dead and
    /// the caller should tear it down rather than buffer forever.
    /// </param>
    public ReliableSendWindow(int maxPending = 1024)
    {
        if (maxPending < 1) throw new ArgumentOutOfRangeException(nameof(maxPending));
        _maxPending = maxPending;
    }

    /// <summary>Messages sent and not yet acked.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>True when the window is full: the peer has stopped acking.</summary>
    public bool IsStalled => _pending.Count >= _maxPending;

    /// <summary>
    /// Assigns the next ordinal to a message. Returns it for the caller to place
    /// in <c>DatagramHeader.FrameIndex</c> before protecting the datagram. Throws
    /// when stalled: a control channel that cannot make progress must fail loudly,
    /// not silently drop state changes.
    /// </summary>
    public uint Enqueue(ReadOnlySpan<byte> payload)
    {
        if (IsStalled)
        {
            throw new InvalidOperationException(
                $"Control window is full ({_maxPending} unacked); the peer has stopped acking");
        }

        var ordinal = _nextOrdinal++;
        _pending.Add(new Pending
        {
            Ordinal = ordinal,
            Payload = payload.ToArray(),
            LastSentTick = 0,
            SendCount = 0,
        });
        return ordinal;
    }

    /// <summary>
    /// Messages needing transmission at <paramref name="nowTick"/>: anything never
    /// sent, plus anything whose last send is older than one RTT. Each pending
    /// message is returned at most once per call, so the caller does not spam.
    /// </summary>
    public IReadOnlyList<(uint Ordinal, byte[] Payload)> GetTransmits(long nowTick, long rttTicks)
    {
        List<(uint, byte[])>? batch = null;
        foreach (var p in _pending)
        {
            if (p.SendCount > 0 && p.LastSentTick + rttTicks > nowTick) continue;
            p.LastSentTick = nowTick;
            p.SendCount++;
            (batch ??= []).Add((p.Ordinal, p.Payload));
        }
        return batch ?? (IReadOnlyList<(uint, byte[])>)Array.Empty<(uint, byte[])>();
    }

    /// <summary>
    /// Applies a cumulative ack: everything below <paramref name="ordinal"/> has
    /// been received in order by the peer and can be dropped.
    /// </summary>
    public int OnCumulativeAck(uint ordinal)
    {
        var removed = _pending.RemoveAll(p => p.Ordinal < ordinal);
        return removed;
    }

    /// <summary>True if the ordinal is still awaiting an ack.</summary>
    public bool IsPending(uint ordinal) => _pending.Any(p => p.Ordinal == ordinal);
}

/// <summary>
/// Receiver half of the reliable-ordered control channel: dedups by ordinal,
/// holds out-of-order messages, and releases them in strict order.
///
/// <para>
/// The buffer is bounded because a missing ordinal that never arrives must not
/// grow it forever; when the buffer fills, the oldest held message is dropped and
/// the expected ordinal jumps past it, which delivers a gap rather than deadlock.
/// Control messages are small, so a gap is preferable to an unbounded buffer — the
/// session-level state machines re-sync from the next message.
/// </para>
/// </summary>
public sealed class ReliableReceiveWindow
{
    private readonly SortedDictionary<uint, byte[]> _held = [];
    private readonly int _maxHeld;
    private uint _expected;

    public ReliableReceiveWindow(int maxHeld = 256)
    {
        if (maxHeld < 1) throw new ArgumentOutOfRangeException(nameof(maxHeld));
        _maxHeld = maxHeld;
    }

    /// <summary>Next ordinal that will be released.</summary>
    public uint Expected => _expected;

    /// <summary>Messages held awaiting their predecessors.</summary>
    public int HeldCount => _held.Count;

    /// <summary>
    /// Offers a received message. Returns true when it should be delivered now
    /// (it is the expected ordinal); the payload is then in
    /// <paramref name="payload"/>. Returns false for duplicates and future
    /// ordinals (buffered or dropped).
    /// </summary>
    public bool TryAccept(uint ordinal, ReadOnlySpan<byte> payload, out byte[] payloadOut)
    {
        payloadOut = [];

        // Duplicate: already delivered (below expected) or already held. The
        // caller retransmits under a fresh AEAD sequence, so the crypto layer
        // accepts it and this layer is the dedup point.
        if (ordinal < _expected) return false;
        if (_held.ContainsKey(ordinal)) return false;

        if (ordinal == _expected)
        {
            payloadOut = payload.ToArray();
            _expected++;
            return true;
        }

        // Future ordinal: hold it, unless the buffer is full. A full buffer means a
                // gap that never closed; drop the oldest held message and jump the
                // expected ordinal past it, delivering a gap rather than deadlock. The
                // session-level state machines re-sync from the next message.
                if (_held.Count >= _maxHeld)
                {
                    var oldest = _held.Keys.First();
                    _held.Remove(oldest);
                    _expected = oldest + 1;
                }

                _held[ordinal] = payload.ToArray();
                return false;
    }

    /// <summary>
    /// After a delivery, releases any held messages that are now in order. Call
    /// repeatedly until it returns false to drain everything releasable.
    /// </summary>
    public bool TryReleaseNext(out uint ordinal, out byte[] payload)
    {
        ordinal = 0;
        payload = [];
        if (!_held.TryGetValue(_expected, out var held)) return false;

        _held.Remove(_expected);
        payload = held;
        ordinal = _expected;
        _expected++;
        return true;
    }

    /// <summary>
    /// Ordinals the peer should retransmit, ascending. Empty when everything up
    /// to the highest received is present. This is the NACK body.
    /// </summary>
    public IReadOnlyList<uint> Missing(uint highestKnown)
    {
        List<uint>? missing = null;
        for (var o = _expected; o < highestKnown; o++)
        {
            if (!_held.ContainsKey(o)) (missing ??= []).Add(o);
        }
        return missing ?? (IReadOnlyList<uint>)Array.Empty<uint>();
    }
}

/// <summary>
/// Latest-wins mailbox for the tracking channel: only the most recent
/// pose frame matters, so older undelivered messages are superseded, never
/// queued. Publishing a newer frame makes older ones garbage.
///
/// <para>
/// Ordinals still matter — they let the consumer detect that it is falling behind
/// (headroom metric for the ABR loop) and let stale duplicates from a reordered
/// link be discarded. Delivery is not guaranteed and retransmission is never
/// requested: a late pose is worthless, so the protocol does not pay for it.
/// </para>
/// </summary>
public sealed class LatestWinsMailbox
{
    private byte[]? _latest;
    private uint _latestOrdinal;
    private long _published;

    /// <summary>
    /// Stores a pose frame, discarding anything older. Returns the number of
    /// older messages this publish superseded before delivery — the caller's
    /// behind-ness signal for the ABR loop.
    /// </summary>
    public int Publish(uint ordinal, ReadOnlySpan<byte> payload)
    {
        var superseded = 0;
                if (_latest is not null && ordinal <= _latestOrdinal)
        {
                    // Stale or duplicate (reordered/duplicated link): discard, count
                    // nothing — this is not backlog, just link jitter.
            return 0;
        }
        if (_latest is not null) superseded = 1;

        _latest = payload.ToArray();
        _latestOrdinal = ordinal;
        _published++;
        return superseded;
    }

    /// <summary>Takes the newest message, if any, and empties the mailbox.</summary>
    public bool TryTakeLatest(out byte[] payload, out uint ordinal)
    {
        if (_latest is null)
        {
            payload = [];
            ordinal = 0;
            return false;
        }

        payload = _latest;
        ordinal = _latestOrdinal;
        _latest = null;
        return true;
    }

    /// <summary>How many messages have been published (monotonic).</summary>
    public long PublishedCount => _published;

    /// <summary>Ordinal of the stored message; 0 when empty.</summary>
    public uint LatestOrdinal => _latest is null ? 0 : _latestOrdinal;
}