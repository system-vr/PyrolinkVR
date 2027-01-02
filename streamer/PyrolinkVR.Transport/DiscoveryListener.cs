using System.Net;
using System.Security.Cryptography;

namespace PyrolinkVR.Transport;

/// <summary>Socket I/O for discovery: receive one datagram (false = quiet poll)
/// and send one to a unicast destination. Custom delegates because
/// <see cref="ReadOnlySpan{T}"/> cannot be a generic type argument.</summary>
public delegate bool ReceiveDatagram(out IPEndPoint? sender, out ReadOnlyMemory<byte> datagram);
public delegate void SendDatagram(ReadOnlySpan<byte> datagram, IPEndPoint to);

/// <summary>The streamer side of LAN discovery: answers Probes
/// with unicast Announces and drives the pairing state machine. Pure transport
/// logic over injected delegates — no socket code, so tests run on in-memory
/// queues and the socket wiring lives in the platform layer.</summary>
/// <remarks>
/// Wire behaviour per <see cref="DiscoveryMessageType"/>:
/// <list type="bullet">
/// <item><see cref="DiscoveryMessageType.Probe"/> → unicast
/// <see cref="DiscoveryMessageType.Announce"/> back to the datagram's source
/// address, never to the broadcast address (amplification protection).</item>
/// <item><see cref="DiscoveryMessageType.PairRequest"/> → the deviceId↔key binding
/// is checked first (a request whose <c>SHA-256(publicKey) != deviceId</c> is
/// malformed and dropped). If the device is already approved by the injected
/// policy: unicast <see cref="DiscoveryMessageType.WelcomeBack"/> (reconnect with
/// no re-pairing dialog). Otherwise the request is parked and
/// <see cref="PairRequested"/> is raised; the user decides via
/// <see cref="Approve"/>/<see cref="Decline"/>, or the request expires after
/// <see cref="PairRequestTimeout"/> with no reply sent.</item>
/// <item>Announce/PairAccepted/PairDeclined/WelcomeBack arriving at a streamer are
/// its own message types echoed back, i.e. foreign traffic, and are dropped.</item>
/// </list>
/// </remarks>
public sealed class DiscoveryListener : IDisposable
{
    /// <summary>How long a pair request stays actionable before it expires
    /// silently (no decline is sent for an expired request).</summary>
    public static readonly TimeSpan PairRequestTimeout = TimeSpan.FromSeconds(30);

    private readonly ReceiveDatagram _receive;
    private readonly SendDatagram _send;
    private readonly Func<string, bool> _approve;
    private readonly Func<DateTime> _utcNow;
    private readonly byte[] _deviceId;
    private readonly byte[] _publicKey;
    private readonly byte _protocolVersion;
    private readonly string _name;

    // Pending pair requests, keyed by Base64 device id.
    private readonly Dictionary<string, (IPEndPoint Sender, DateTime Seen)> _pending = new();
    private readonly byte[] _buffer = new byte[DiscoveryMessage.MaxSize];

    /// <summary>Raised when a new device asks to pair. The UI decides via
    /// <see cref="Approve"/>/<see cref="Decline"/>, or lets the request expire.</summary>
    public event Action<DiscoveryPayload>? PairRequested;

        /// <summary>This streamer's pairing identity (SHA-256 of its X25519 public key).</summary>
        public byte[] DeviceId => (byte[])_deviceId.Clone();

        /// <summary>This streamer's X25519 public key, carried on every non-Probe message.</summary>
        public byte[] PublicKey => (byte[])_publicKey.Clone();

    public DiscoveryListener(
        byte[] deviceId,
        byte[] publicKey,
        string name,
        byte protocolVersion,
        ReceiveDatagram receive,
        SendDatagram send,
        Func<string, bool> approve,
        Func<DateTime>? utcNow = null)
    {
        if (deviceId.Length != DiscoveryMessage.DeviceIdSize)
        {
            throw new ArgumentException("device id must be 32 bytes", nameof(deviceId));
        }
        if (publicKey.Length != DiscoveryMessage.PublicKeySize)
        {
            throw new ArgumentException("public key must be 32 bytes", nameof(publicKey));
        }
        if (!SHA256.HashData(publicKey).AsSpan().SequenceEqual(deviceId))
        {
            throw new ArgumentException("device id must be SHA-256 of the public key", nameof(deviceId));
        }
        _deviceId = (byte[])deviceId.Clone();
        _publicKey = (byte[])publicKey.Clone();
        _name = name;
        _protocolVersion = protocolVersion;
        _receive = receive;
        _send = send;
        _approve = approve;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Polls the discovery socket once: receive, parse, act. Returns the
    /// message handled, or null for a quiet poll, malformed datagram, or foreign
    /// traffic. Never throws for malformed input.</summary>
    public DiscoveryPayload? Poll()
    {
        if (!_receive(out var sender, out var datagram)) return null;
        if (sender is null) return null; // no origin address means nothing to answer

        var message = DiscoveryMessage.TryParse(datagram.Span);
        if (message is null) return null;

        return message.Type switch
        {
            DiscoveryMessageType.Probe => HandleProbe(message, sender),
            DiscoveryMessageType.PairRequest => HandlePairRequest(message, sender),
            _ => null, // our own message types arriving back are foreign traffic
        };
    }

    /// <summary>Approves a pending pair request: the headset is told and may
    /// open a session. Persisting the approval is the caller's job.</summary>
    public bool Approve(byte[] deviceId) => Answer(deviceId, DiscoveryMessageType.PairAccepted);

    /// <summary>Declines a pending pair request.</summary>
    public bool Decline(byte[] deviceId) => Answer(deviceId, DiscoveryMessageType.PairDeclined);

    private bool Answer(byte[] deviceId, DiscoveryMessageType verdict)
    {
        if (!_pending.Remove(Convert.ToBase64String(deviceId), out var pending)) return false;

        int length = DiscoveryMessage.Write(
            _buffer, verdict, _protocolVersion, _deviceId, _name, _publicKey);
        _send(_buffer.AsSpan(0, length), pending.Sender);
        return true;
    }

    private DiscoveryPayload HandleProbe(DiscoveryPayload probe, IPEndPoint sender)
    {
        int length = DiscoveryMessage.Write(
            _buffer, DiscoveryMessageType.Announce, _protocolVersion, _deviceId, _name, _publicKey);
        _send(_buffer.AsSpan(0, length), sender);
        return probe;
    }

    private DiscoveryPayload? HandlePairRequest(DiscoveryPayload request, IPEndPoint sender)
    {
        // The device id is the pairing identity; a request whose id does
        // not match SHA-256 of the carried key is malformed and dropped.
        if (!IdentityMatches(request)) return null;

        if (_approve(Convert.ToBase64String(request.DeviceId)))
        {
            // Pre-approved device: skip the dialog, invite a session.
            int length = DiscoveryMessage.Write(
                _buffer, DiscoveryMessageType.WelcomeBack, _protocolVersion, _deviceId, _name, _publicKey);
            _send(_buffer.AsSpan(0, length), sender);
            return request;
        }

        var key = Convert.ToBase64String(request.DeviceId);
        if (_pending.ContainsKey(key))
        {
            // A repeated request is a retry, not a second dialog; refresh both the
            // sender endpoint (in case the headset rebound its UDP port or interface)
            // and the expiry so approval reaches the active socket.
            _pending[key] = (sender, _utcNow());
        }
        else
        {
            _pending[key] = (sender, _utcNow());
            PairRequested?.Invoke(request);
        }
        return request;
    }

    /// <summary>Drops pair requests older than <see cref="PairRequestTimeout"/>.
    /// Call from the poll loop; expiry is silence — no decline is sent.</summary>
    public void ExpirePending()
    {
        List<string>? expired = null;
        var now = _utcNow();
        foreach (var (key, (_, seen)) in _pending)
        {
            if (now - seen > PairRequestTimeout) (expired ??= []).Add(key);
        }
        if (expired is null) return;

        foreach (var key in expired) _pending.Remove(key);
    }

    /// <summary>Number of currently pending (unanswered, unexpired) pair requests.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>Exposes a pending request's endpoint and age for the pairing UI.</summary>
    public bool TryGetPending(byte[] deviceId, out IPEndPoint? sender, out DateTime seen)
    {
        if (_pending.TryGetValue(Convert.ToBase64String(deviceId), out var pending))
        {
            sender = pending.Sender;
            seen = pending.Seen;
            return true;
        }
        sender = null;
        seen = default;
        return false;
    }

    public void Dispose() => _pending.Clear();

    private static bool IdentityMatches(DiscoveryPayload message) =>
        message.PublicKey is not null &&
        SHA256.HashData(message.PublicKey).AsSpan().SequenceEqual(message.DeviceId);
}