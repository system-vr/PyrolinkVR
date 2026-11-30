using System.Net;
using System.Security.Cryptography;

namespace PyrolinkVR.Transport;

/// <summary>The headset side of LAN discovery: broadcasts Probes, collects Announces,
/// and tracks which streamers have approved this device. Pure transport logic over
/// injected delegates — socket wiring lives in the platform layer.</summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="DiscoveryMessageType.Announce"/> → streamer recorded in
/// <see cref="Streamers"/> along with the endpoint it announced from.</item>
/// <item><see cref="DiscoveryMessageType.PairAccepted"/> → this device is approved;
/// recorded in <see cref="Approved"/> for session establishment.</item>
/// <item><see cref="DiscoveryMessageType.WelcomeBack"/> → a previously approved
/// streamer re-invites without any re-pairing dialog; handled exactly like
/// an accept.</item>
/// <item><see cref="DiscoveryMessageType.PairDeclined"/> → surfaced through
/// <see cref="PairingDecided"/>; no state is retained.</item>
/// <item>Probe/PairRequest arriving at a client are streamer sends echoed back and
/// are dropped as foreign traffic.</item>
/// </list>
/// Announce and decision messages all carry the streamer's public key, so the
/// session handshake can start from either — the endpoint is the only thing the
/// wire message does not carry, and it is taken from the datagram source address.
/// </remarks>
public sealed class DiscoveryClient : IDisposable
{
    /// <summary>Interval between broadcast Probes while searching.</summary>
    public static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(1);

    private readonly ReceiveDatagram _receive;
    private readonly SendDatagram _send;
    private readonly Func<DateTime> _utcNow;
    private readonly byte[] _deviceId;
    private readonly byte[] _publicKey;
    private readonly byte _protocolVersion;
    private readonly string _name;
    private DateTime _lastProbe = DateTime.MinValue;

    // Origin endpoints and freshness, tracked alongside the payloads because a
    // DiscoveryPayload carries neither an address nor a timestamp.
    private readonly Dictionary<string, IPEndPoint> _endpoints = new();
    private readonly Dictionary<string, DateTime> _lastSeen = new();

    /// <summary>Streamers heard from, keyed by Base64 device id.</summary>
    public Dictionary<string, DiscoveryPayload> Streamers { get; } = new();

    /// <summary>Streamers that have approved this device, keyed by Base64 device id.</summary>
    public Dictionary<string, DiscoveryPayload> Approved { get; } = new();

    /// <summary>Raised on every pairing decision (accepted, declined, welcome back).</summary>
    public event Action<DiscoveryPayload>? PairingDecided;

    public DiscoveryClient(
        byte[] deviceId,
        byte[] publicKey,
        string name,
        byte protocolVersion,
        ReceiveDatagram receive,
        SendDatagram send,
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
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Polls the socket once: receive, parse, record. Returns the message
    /// handled, or null for a quiet poll, malformed datagram, or foreign traffic.</summary>
    public DiscoveryPayload? Poll()
    {
        if (!_receive(out var sender, out var datagram)) return null;
        if (sender is null) return null; // cannot pair with an unknown origin

        var message = DiscoveryMessage.TryParse(datagram.Span);
        if (message is null) return null;

        var key = Convert.ToBase64String(message.DeviceId);
        switch (message.Type)
        {
            case DiscoveryMessageType.Announce:
                Streamers[key] = message;
                Record(key, sender);
                return message;

            case DiscoveryMessageType.PairAccepted:
            case DiscoveryMessageType.WelcomeBack:
                if (!IdentityMatches(message)) return null;
                Approved[key] = message;
                Record(key, sender);
                PairingDecided?.Invoke(message);
                return message;

            case DiscoveryMessageType.PairDeclined:
                if (!IdentityMatches(message)) return null;
                Record(key, sender);
                PairingDecided?.Invoke(message);
                return message;

            default:
                return null; // Probe/PairRequest are streamer sends; foreign traffic
        }
    }

    /// <summary>True when a new Probe is due, per <see cref="ProbeInterval"/>.</summary>
    public bool ShouldProbe() => _utcNow() - _lastProbe >= ProbeInterval;

    /// <summary>Broadcasts a Probe. <paramref name="broadcast"/> is the subnet
    /// broadcast address of the Wi-Fi interface, chosen by the platform layer.</summary>
    public void SendProbe(IPEndPoint broadcast)
    {
        _lastProbe = _utcNow();
        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
                    buffer, DiscoveryMessageType.Probe, _protocolVersion, _deviceId, _name);
        _send(buffer.AsSpan(0, length), broadcast);
    }

    /// <summary>Asks a streamer to pair, unicast to the endpoint its last
    /// datagram came from. The streamer must have announced first.</summary>
    public void RequestPairing(DiscoveryPayload streamer)
    {
        var key = Convert.ToBase64String(streamer.DeviceId);
        if (!_endpoints.TryGetValue(key, out var to))
        {
            throw new InvalidOperationException("streamer not seen; poll it before pairing");
        }

        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            buffer, DiscoveryMessageType.PairRequest, _protocolVersion, _deviceId, _name, _publicKey);
        _send(buffer.AsSpan(0, length), to);
    }

    /// <summary>The endpoint a streamer last sent from — the destination for
    /// opening the session socket.</summary>
    public IPEndPoint? GetEndpoint(byte[] deviceId) =>
        _endpoints.TryGetValue(Convert.ToBase64String(deviceId), out var endpoint) ? endpoint : null;

    /// <summary>Forgets streamers last heard from more than <paramref name="age"/>
    /// ago, including their approvals (an approval is re-established by the
    /// streamer's next WelcomeBack).</summary>
    public void Prune(TimeSpan age)
    {
        var now = _utcNow();
        List<string>? expired = null;
        foreach (var (key, seen) in _lastSeen)
        {
            if (now - seen > age) (expired ??= []).Add(key);
        }
        if (expired is null) return;

        foreach (var key in expired)
        {
            _lastSeen.Remove(key);
            _endpoints.Remove(key);
            Streamers.Remove(key);
            Approved.Remove(key);
        }
    }

    public void Dispose()
    {
        Streamers.Clear();
        Approved.Clear();
        _endpoints.Clear();
        _lastSeen.Clear();
    }

    private void Record(string key, IPEndPoint sender)
    {
        _endpoints[key] = sender;
        _lastSeen[key] = _utcNow();
    }

    private static bool IdentityMatches(DiscoveryPayload message) =>
        message.PublicKey is not null &&
        SHA256.HashData(message.PublicKey).AsSpan().SequenceEqual(message.DeviceId);
}