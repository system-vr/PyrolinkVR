using System.Buffers.Binary;

namespace PyrolinkVR.Transport;

/// <summary>Wire message type of a discovery datagram.</summary>
public enum DiscoveryMessageType : byte
{
    /// <summary>Headset → LAN: "streamers, announce yourselves".</summary>
    Probe = 1,

    /// <summary>Streamer → headset: announcement, unicast to the prober.</summary>
    Announce = 2,

    /// <summary>Headset → streamer: request to pair (first connection).</summary>
    PairRequest = 3,

    /// <summary>Streamer → headset: pairing accepted; the device is remembered.</summary>
    PairAccepted = 4,

    /// <summary>Streamer → headset: pairing declined on the PC.</summary>
    PairDeclined = 5,

    /// <summary>Streamer → headset: a previously approved device may open a session.</summary>
    WelcomeBack = 6,
}

/// <summary>
/// The LAN discovery / pairing wire message: a fixed-layout binary
/// datagram, never FlatBuffers and never a DNS/multicast lookup.
///
/// <para>
/// Layout (little-endian):
/// </para>
/// <list type="table">
/// <item><term>0</term><description>magic u8 — <see cref="DiscoveryMessage.Magic"/>, distinct from the session datagram's 0xA7</description></item>
/// <item><term>1</term><description>version u8 — drop on mismatch</description></item>
/// <item><term>2</term><description>type u8 — <see cref="DiscoveryMessageType"/></description></item>
/// <item><term>3</term><description>protocol version u8 — the session protocol the sender speaks</description></item>
/// <item><term>4</term><description>name length u8 — bytes of UTF-8 device name that follow the fixed part</description></item>
/// <item><term>5..37</term><description>device id — 32 bytes, SHA-256 of the X25519 public key (the pairing identity)</description></item>
/// <item><term>next</term><description>UTF-8 device name (name-length bytes)</description></item>
/// <item><term>next</term><description>X25519 public key — 32 bytes, present when the message starts a session (PairRequest, WelcomeBack)</description></item>
/// </list>
///
/// <para>
/// Security posture: every field is unauthenticated at this layer — discovery runs
/// <em>before</em> any key exchange exists. The message is an offer to handshake,
/// not a claim of trust; trust is established by the X25519 session handshake plus
/// the pairing decision on the PC. A forged Probe can at worst elicit a small unicast
/// reply (no amplification: replies go only to the datagram's source address, never broadcast).
/// </para>
/// </summary>
public static class DiscoveryMessage
{
    public const byte Magic = 0xA6;
    public const byte Version = 1;

    /// <summary>UDP port the streamer listens on for discovery. Fixed so a headset
    /// never needs a lookup service; probes are broadcast to the subnet
    /// broadcast address on this port.</summary>
    public const int DefaultPort = 40210;

    /// <summary>Fixed part before the device id.</summary>
    public const int HeaderSize = 5;

    /// <summary>Device id: SHA-256 of the X25519 public key, the stable pairing identity.</summary>
    public const int DeviceIdSize = 32;

    public const int NameMaxLength = 64;
    public const int PublicKeySize = SessionCrypto.KeySize;

    /// <summary>Largest possible message: header + device id + max name + public key.</summary>
    public const int MaxSize = HeaderSize + DeviceIdSize + NameMaxLength + PublicKeySize;

    /// <summary>Writes a message. Returns the encoded length.</summary>
    public static int Write(
        Span<byte> destination,
        DiscoveryMessageType type,
        byte protocolVersion,
        ReadOnlySpan<byte> deviceId,
        ReadOnlySpan<char> name,
        ReadOnlySpan<byte> publicKey = default)
    {
        if (destination.Length < MinSize(type)) throw new ArgumentException("destination too small", nameof(destination));
        if (deviceId.Length != DeviceIdSize) throw new ArgumentException("device id must be 32 bytes", nameof(deviceId));

        int nameBytes = System.Text.Encoding.UTF8.GetByteCount(name);
        if (nameBytes > NameMaxLength) throw new ArgumentException("device name too long", nameof(name));
        bool carriesKey = CarriesPublicKey(type);
        if (carriesKey && publicKey.Length != PublicKeySize)
        {
            throw new ArgumentException($"{type} must carry the X25519 public key", nameof(publicKey));
        }

        destination[0] = Magic;
        destination[1] = Version;
        destination[2] = (byte)type;
        destination[3] = protocolVersion;
        destination[4] = (byte)nameBytes;

        deviceId.CopyTo(destination[HeaderSize..]);
        int offset = HeaderSize + DeviceIdSize;

        System.Text.Encoding.UTF8.GetBytes(name, destination[offset..]);
        offset += nameBytes;

        if (carriesKey)
        {
            publicKey.CopyTo(destination[offset..]);
            offset += PublicKeySize;
        }
        return offset;
    }

    /// <summary>Parses a datagram. Returns null for anything foreign — wrong magic,
    /// wrong version, truncated, unknown type, a key-bearing type without a key,
    /// or trailing junk. Invalid UTF-8 in the name is replaced rather than fatal:
    /// a malformed name must not reject an otherwise valid datagram.</summary>
    public static DiscoveryPayload? TryParse(ReadOnlySpan<byte> source)
    {
        if (source.Length < HeaderSize + DeviceIdSize) return null;
        if (source[0] != Magic || source[1] != Version) return null;

        byte rawType = source[2];
        if (rawType is < 1 or > (byte)DiscoveryMessageType.WelcomeBack) return null;
        var type = (DiscoveryMessageType)rawType;

        int nameBytes = source[4];
        int offset = HeaderSize + DeviceIdSize;
        if (source.Length < offset + nameBytes) return null;

        string name = System.Text.Encoding.UTF8.GetString(source.Slice(offset, nameBytes));
        offset += nameBytes;

        bool carriesKey = CarriesPublicKey(type);
        byte[]? publicKey = null;
        if (carriesKey)
        {
            if (source.Length < offset + PublicKeySize) return null;
            publicKey = source.Slice(offset, PublicKeySize).ToArray();
            offset += PublicKeySize;
        }
        if (source.Length != offset) return null; // trailing junk is not ours

        return new DiscoveryPayload(
            type,
            source[3],
            source.Slice(HeaderSize, DeviceIdSize).ToArray(),
            name,
            publicKey);
    }

    /// <summary>Minimum wire size for a message of this type (before the name).</summary>
        public static int MinSize(DiscoveryMessageType type)
    {
            int size = HeaderSize + DeviceIdSize;
            if (CarriesPublicKey(type)) size += PublicKeySize;
        return size;
    }

    /// <summary>Every message except a Probe carries the sender's X25519 public
    /// key: a Probe is addressed to the whole subnet and nobody can handshake with
    /// every answerer, while every other message names exactly one peer and is the
    /// start of that peer's session handshake.</summary>
    public static bool CarriesPublicKey(DiscoveryMessageType type) =>
        type != DiscoveryMessageType.Probe;
}

/// <summary>A parsed discovery datagram. <see cref="PublicKey"/> is null only for
/// a Probe, which carries no key.</summary>
/// <param name="Type">Message type.</param>
/// <param name="ProtocolVersion">Session protocol the sender speaks.</param>
/// <param name="DeviceId">SHA-256 of the sender's X25519 public key.</param>
/// <param name="Name">UTF-8 device name, may be empty.</param>
/// <param name="PublicKey">X25519 public key, absent only on a Probe.</param>
public sealed record DiscoveryPayload(
    DiscoveryMessageType Type,
    byte ProtocolVersion,
    byte[] DeviceId,
    string Name,
    byte[]? PublicKey);
