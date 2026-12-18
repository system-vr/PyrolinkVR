using System.Buffers.Binary;
using PyrolinkVR.Protocol;

namespace PyrolinkVR.Transport;

/// <summary>
/// The fixed 20-byte datagram header.
///
/// This is deliberately not FlatBuffers: at 107k-268k datagrams per second a
/// verifier pass per datagram is unaffordable, so the format is a fixed layout
/// read with two 4-byte loads for the fields needed to reject a datagram early.
///
/// Layout (little-endian, no padding):
///   0  u8   magic          0xA7
///   1  u8   version
///   2  u8   channel
///   3  u8   flags
///   4  u32  session_id
///   8  u32  sequence      per-channel, monotonic
///  12  u32  frame_index
///  16  u16  fragment_index
///  18  u16  fragment_count
///
/// <para>
/// <b>view_index is packed into the top bits of fragment_count.</b> The adopted
/// bandwidth architecture codes four views per frame (focus/peripheral x
/// left/right), so the receiver must be able to tell views apart. The frame
/// table's worst case is 2976 fragments at the 3 Gbps stretch profile, which
/// needs 12 bits, leaving 4 bits of the 16 for the view index (0-15). That keeps
/// the header at 20 bytes rather than growing it to 22 and re-basing every
/// offset. If a future profile needs more than 4095 fragments per view, this
/// packing must move to its own byte.
/// </para>
/// </summary>
public readonly struct DatagramHeader : IEquatable<DatagramHeader>
{
    public const byte Magic = 0xA7;
    public const int Size = 20;

    /// <summary>
    /// Payload size that keeps the datagram inside a 1500 B MTU:
    /// 1400 + 20 (protocol) + 28 (IPv4 + UDP) = 1448 B.
    /// </summary>
    public const int SafePayloadSize = 1400;

    /// <summary>
    /// Tuned maximum payload. 1436 gives 1436 + 20 (protocol) + 16 (GCM tag) + 28 (IPv4 + UDP) = 1500 B,
    /// fitting exactly inside a standard 1500 B MTU with no room for tunnel or VPN overhead.
    /// </summary>
    public const int MaxPayloadSize = 1436;

    /// <summary>
    /// Maximum video fragment payload when XOR FEC parity packets (which prepend a 2-byte XOR length
    /// header) may be emitted: 1434 + 2 (FEC prefix) + 20 (header) + 16 (GCM tag) + 28 (IPv4+UDP) = 1500 B.
    /// </summary>
    public const int MaxFecPayloadSize = MaxPayloadSize - 2;

    /// <summary>
    /// Maximum video fragment payload for Direct USB TCP 48 KB super-frames (never used over Wi-Fi UDP).
    /// </summary>
    public const int MaxFramedTcpPayloadSize = 49152;

    public byte Version { get; init; }
    public Channel Channel { get; init; }
    public DatagramFlags Flags { get; init; }
    public uint SessionId { get; init; }

    /// <summary>Per-channel monotonic sequence number.</summary>
    public uint Sequence { get; init; }

    public uint FrameIndex { get; init; }
    public ushort FragmentIndex { get; init; }

        /// <summary>
        /// Total fragments in this frame. Only the low 12 bits are used; the top 4
        /// bits of the on-wire u16 carry <see cref="ViewIndex"/>.
        /// </summary>
        public ushort FragmentCount { get; init; }

        /// <summary>
        /// Which view of the frame this fragment belongs to (0-15). Multi-view video
        /// codes four views per frame; single-view profiles always use 0.
        /// </summary>
        public byte ViewIndex { get; init; }

        /// <summary>Maximum fragments addressable in one view given the packed layout.</summary>
        public const ushort MaxFragmentsPerView = 0x0FFF;

        /// <summary>Maximum view index addressable in the packed layout.</summary>
        public const byte MaxViewIndex = 0x0F;

        public bool IsFragment => (Flags & DatagramFlags.Fragment) != 0;
        public bool IsParity => (Flags & DatagramFlags.Parity) != 0;
        public bool IsLastFragment => (Flags & DatagramFlags.Fragment) != 0
                                      && FragmentIndex == FragmentCount - 1;

        public void WriteTo(Span<byte> destination)
        {
            if (destination.Length < Size)
            {
                throw new ArgumentException($"Need at least {Size} bytes, got {destination.Length}", nameof(destination));
            }
            if (FragmentCount > MaxFragmentsPerView)
            {
                throw new ArgumentOutOfRangeException(nameof(FragmentCount), $"At most {MaxFragmentsPerView} fragments fit in the packed layout");
            }
            if (ViewIndex > MaxViewIndex)
            {
                throw new ArgumentOutOfRangeException(nameof(ViewIndex), $"At most {MaxViewIndex} views fit in the packed layout");
            }

            destination[0] = Magic;
            destination[1] = Version;
            destination[2] = (byte)Channel;
            destination[3] = (byte)Flags;
            BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], SessionId);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], Sequence);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], FrameIndex);
            BinaryPrimitives.WriteUInt16LittleEndian(destination[16..], FragmentIndex);
            // Low 12 bits: fragment count. Top 4 bits: view index.
            BinaryPrimitives.WriteUInt16LittleEndian(destination[18..], (ushort)(FragmentCount | (ViewIndex << 12)));
        }

        /// <summary>
        /// Parses a header without allocating. Returns false for anything that must
        /// be dropped silently: wrong magic, short buffer, unknown version, or
        /// reserved flag bits set. A rejected datagram must never provoke a reply.
        /// </summary>
        public static bool TryRead(ReadOnlySpan<byte> source, byte expectedVersion, out DatagramHeader header)
        {
            header = default;
            if (source.Length < Size) return false;
            if (source[0] != Magic) return false;
            if (source[1] != expectedVersion) return false;

            var flags = (DatagramFlags)source[3];
            if ((flags & DatagramFlags.ReservedMask) != 0) return false;

            var packed = BinaryPrimitives.ReadUInt16LittleEndian(source[18..]);

            header = new DatagramHeader
            {
                Version = source[1],
                Channel = (Channel)source[2],
                Flags = flags,
                SessionId = BinaryPrimitives.ReadUInt32LittleEndian(source[4..]),
                Sequence = BinaryPrimitives.ReadUInt32LittleEndian(source[8..]),
                FrameIndex = BinaryPrimitives.ReadUInt32LittleEndian(source[12..]),
                FragmentIndex = BinaryPrimitives.ReadUInt16LittleEndian(source[16..]),
                FragmentCount = (ushort)(packed & MaxFragmentsPerView),
                ViewIndex = (byte)(packed >> 12),
            };

            // A fragment out of range is a corrupt or malicious datagram.
            if (header.IsFragment && (header.FragmentCount == 0 || header.FragmentIndex >= header.FragmentCount))
            {
                header = default;
                return false;
            }

            return true;
        }

        public bool Equals(DatagramHeader other)
            => Version == other.Version
               && Channel == other.Channel
               && Flags == other.Flags
               && SessionId == other.SessionId
               && Sequence == other.Sequence
               && FrameIndex == other.FrameIndex
               && FragmentIndex == other.FragmentIndex
               && FragmentCount == other.FragmentCount
               && ViewIndex == other.ViewIndex;

        public override bool Equals(object? obj) => obj is DatagramHeader other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(
                HashCode.Combine(Version, (byte)Channel, (byte)Flags, SessionId),
                HashCode.Combine(Sequence, FrameIndex, FragmentIndex, FragmentCount, ViewIndex));

        public override string ToString()
            => $"v{Version} ch={Channel} flags={Flags} sess={SessionId} seq={Sequence} "
               + $"frame={FrameIndex} view={ViewIndex} frag={FragmentIndex}/{FragmentCount}";
}

[Flags]
public enum DatagramFlags : byte
{
    None = 0,

    /// <summary>This datagram is one fragment of a multi-fragment frame.</summary>
    Fragment = 1 << 0,

    /// <summary>fragment_index == fragment_count - 1.</summary>
    LastFragment = 1 << 1,

    /// <summary>XOR parity datagram, not video data.</summary>
    Parity = 1 << 2,

    /// <summary>Sent under a new AEAD key epoch.</summary>
    KeyEpoch = 1 << 3,

    /// <summary>Compact 5-fragment XOR FEC group size (burst-loss hardening).</summary>
    FecBurst = 1 << 4,

    /// <summary>Must be zero on the wire.</summary>
    ReservedMask = 0b1110_0000,
}