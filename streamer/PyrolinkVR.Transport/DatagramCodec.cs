using System.Buffers.Binary;
using System.Numerics;
using PyrolinkVR.Protocol;

namespace PyrolinkVR.Transport;

/// <summary>
/// The wire codec: turns a coded view into encrypted datagrams, and turns
/// received bytes back into authenticated headers and payloads.
///
/// <para>
/// This is the layer between the encoder and the socket. It owns the three
/// things that must be identical on both ends and are easy to get subtly wrong:
/// the fragment geometry (fragment_count / view_index packing), the payload size
/// that keeps a datagram inside one MTU, and the placement of the 20-byte header
/// relative to the AEAD's ciphertext.
/// </para>
///
/// <para>
/// <b>Wire layout.</b> The header is sent <i>in the clear</i> and authenticated as
/// associated data. That is deliberate: the receiver must read <c>magic</c>,
/// <c>version</c>, <c>channel</c> and <c>session_id</c> to decide whether to
/// bother authenticating at all (datagram-header.md §6.3 requires a foreign or
/// malformed datagram be dropped silently, without paying for a decrypt). The
/// encrypt-then-authenticate-the-header construction gives that for free: an
/// attacker can flip header bits, but every flip except <c>sequence</c> breaks the
/// tag, so reading before authenticating is safe.
/// </para>
///
/// <para>
/// <b>Why sequence is the one mutable header field.</b> It travels in the clear and
/// is authenticated, so it cannot be changed in flight — but it is the AEAD nonce
/// counter, and the sender stamps it at protection time. The fragmenter therefore
/// builds headers with a placeholder sequence and lets
/// <see cref="SecureSession.Protect"/> fill it in.
/// </para>
/// </summary>
public sealed class DatagramCodec
{
    /// <summary>
    /// Largest payload per datagram. 1400 keeps 1400 + 20 header + 28 IPv4/UDP =
    /// 1448 B, inside a 1500 B MTU with margin for a tunnel (below the 1436 B maximum).
    /// </summary>
    public const int DefaultPayloadSize = DatagramHeader.SafePayloadSize;

    private readonly SecureSession _session;
    private readonly int _payloadSize;

    public DatagramCodec(SecureSession session, int payloadSize = DefaultPayloadSize, bool allowLargeFramedPayload = false)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        int maxAllowed = allowLargeFramedPayload ? DatagramHeader.MaxFramedTcpPayloadSize : DatagramHeader.MaxPayloadSize;
        if (payloadSize <= 0 || payloadSize > maxAllowed)
        {
            throw new ArgumentOutOfRangeException(
                nameof(payloadSize), $"Payload must be 1..{maxAllowed} bytes");
        }
        _payloadSize = payloadSize;
    }

    public int PayloadSize => _payloadSize;

    /// <summary>Full datagram size for a full payload: header plus ciphertext plus tag.</summary>
    public int DatagramSize => DatagramHeader.Size + _payloadSize + SessionCrypto.TagSize;

    /// <summary>
    /// Fragments one coded view's bytes into datagrams and protects each.
    ///
    /// <para>
    /// <paramref name="destination"/> receives the complete wire datagrams,
        /// back-to-back, in fragment order. Datagram lengths vary: every fragment but
        /// the last carries a full <see cref="PayloadSize"/> payload, the last carries
        /// the remainder. A UDP datagram knows its own length, so padding the tail
        /// would only waste bandwidth — MTU is a ceiling, not a target. Size the buffer
        /// with <see cref="FragmentedSize"/> and split it with
        /// <see cref="FragmentLength"/>.
        /// </para>
        /// </summary>
        /// <param name="viewBytes">The coded view, already the exact codec output.</param>
        /// <param name="channel">Wire channel; Video for coded views.</param>
        /// <param name="frameIndex">Frame ordinal, for stripe-aware reassembly.</param>
        /// <param name="viewIndex">0-15, focus/peripheral × eye per the view layout.</param>
        /// <returns>Number of datagrams written.</returns>
        public int Fragments(
            ReadOnlySpan<byte> viewBytes,
            Channel channel,
            uint frameIndex,
            byte viewIndex,
            Span<byte> destination)
        {
            var count = FragmentCount(viewBytes.Length);
            var required = FragmentedSize(viewBytes.Length);
            if (destination.Length < required)
            {
                throw new ArgumentException(
                    $"Need {required} bytes for {count} datagrams, got {destination.Length}", nameof(destination));
            }

            var lastFragment = count - 1;
            var cursor = 0;
            for (var i = 0; i < count; i++)
            {
                var offset = i * _payloadSize;
                var length = FragmentLength(viewBytes.Length, i);
                var payload = viewBytes.Slice(offset, length);
                var datagramLength = DatagramHeader.Size + length + SessionCrypto.TagSize;
                var slot = destination.Slice(cursor, datagramLength);
                cursor += datagramLength;

                var header = new DatagramHeader
                {
                    Version = SessionCrypto.ProtocolVersion,
                    Channel = channel,
                    Flags = DatagramFlags.Fragment | (i == lastFragment ? DatagramFlags.LastFragment : DatagramFlags.None),
                    SessionId = _session.SessionId,
                    Sequence = 0, // stamped by Protect; see the type remarks
                    FrameIndex = frameIndex,
                    FragmentIndex = (ushort)i,
                    FragmentCount = (ushort)count,
                    ViewIndex = viewIndex,
                };

                _session.Protect(ref header, payload, slot[DatagramHeader.Size..(DatagramHeader.Size + length + SessionCrypto.TagSize)]);
                header.WriteTo(slot);
            }

            return count;
        }

    /// <summary>
    /// Protects one whole message that fits in a single datagram — the tracking,
        /// control, feedback, audio and ping path. Returns the wire length actually
        /// written (header plus message plus tag; the datagram is not padded to the
        /// MTU), or throws if the message does not fit. Those paths must never
        /// fragment: a control message split across datagrams cannot be applied
        /// atomically.
        /// </summary>
        public int SingleFragmented(
            ReadOnlySpan<byte> message,
            Channel channel,
            uint frameIndex,
            Span<byte> destination)
        {
            if (message.Length > _payloadSize)
            {
                throw new ArgumentException(
                    $"{channel} message of {message.Length} B exceeds the {_payloadSize} B single-datagram limit",
                    nameof(message));
            }
            var wireLength = DatagramHeader.Size + message.Length + SessionCrypto.TagSize;
            if (destination.Length < wireLength)
            {
                throw new ArgumentException($"Need {wireLength} bytes, got {destination.Length}", nameof(destination));
            }

            var header = new DatagramHeader
            {
                Version = SessionCrypto.ProtocolVersion,
                Channel = channel,
                // No Fragment flag and fragmentCount 1: the receiver skips reassembly
                // entirely for these, per datagram-header.md §3.
                Flags = DatagramFlags.None,
                SessionId = _session.SessionId,
                FrameIndex = frameIndex,
                FragmentIndex = 0,
                FragmentCount = 1,
            };

            var slot = destination[..wireLength];
            _session.Protect(ref header, message, slot[DatagramHeader.Size..(DatagramHeader.Size + message.Length + SessionCrypto.TagSize)]);
            header.WriteTo(slot);
            return wireLength;
        }

    /// <summary>
    /// Parses and authenticates one received datagram.
    ///
    /// <para>
    /// Returns false for everything §6.3 says to drop silently: short or malformed
    /// header, wrong version, foreign session, bad tag, replay. It never throws on
    /// attacker-controlled input, and it never replies — the caller's contract is
    /// that a false return means "discard, say nothing".
    /// </para>
    /// </summary>
    /// <param name="datagram">One complete wire datagram.</param>
    /// <param name="payload">Buffer for the decrypted payload.</param>
    public bool TryDecode(
        ReadOnlySpan<byte> datagram,
        Span<byte> payload,
        out DatagramHeader header,
        out int payloadLength)
    {
        payloadLength = 0;
        header = default;

        // header || ciphertext || tag. An empty payload is legal (an empty value in a
        // control message, or a zero-length view), so the bound is >= not >.
        if (datagram.Length < DatagramHeader.Size + SessionCrypto.TagSize) return false;
        if (!DatagramHeader.TryRead(datagram[..DatagramHeader.Size], SessionCrypto.ProtocolVersion, out var parsed))
        {
            return false;
        }
        // Cheap rejects before paying for the AEAD: these four fields are in the
        // clear precisely so this check costs two loads, not a decrypt.
        if (parsed.SessionId != _session.SessionId) return false;

        if (!_session.TryOpen(parsed, datagram[DatagramHeader.Size..], payload, out payloadLength))
        {
            return false;
        }

        header = parsed;
        return true;
    }

    /// <summary>
    /// Datagrams needed for a view, given the payload size. Zero-length input
    /// still needs one datagram so the receiver learns the view exists.
    /// </summary>
    public int FragmentCount(int viewLength)
    {
        if (viewLength < 0) throw new ArgumentOutOfRangeException(nameof(viewLength));
        return Math.Max(1, (viewLength + _payloadSize - 1) / _payloadSize);
    }

    public const int DefaultFecGroupSize = 10;
    public const int BurstFecGroupSize = 5;

    public int FragmentCountWithFec(int viewLength, int groupSize = DefaultFecGroupSize)
    {
        var dataCount = FragmentCount(viewLength);
        if (dataCount < 2 || groupSize < 2) return dataCount;
        return dataCount + (dataCount + groupSize - 1) / groupSize;
    }

    public int FragmentedSizeWithFec(int viewLength, int groupSize = DefaultFecGroupSize)
    {
        var dataCount = FragmentCount(viewLength);
        var dataSize = FragmentedSize(viewLength);
        if (dataCount < 2 || groupSize < 2) return dataSize;
        var parityCount = (dataCount + groupSize - 1) / groupSize;
        return dataSize + parityCount * (DatagramHeader.Size + 2 + _payloadSize + SessionCrypto.TagSize);
    }

    public int FragmentsWithFec(
        ReadOnlySpan<byte> viewBytes,
        Channel channel,
        uint frameIndex,
        byte viewIndex,
        Span<byte> destination,
        int[] packetLengths,
        int packetLengthOffset,
        int groupSize = DefaultFecGroupSize)
    {
        var dataCount = FragmentCount(viewBytes.Length);
        if (dataCount < 2 || groupSize < 2)
        {
            var n = Fragments(viewBytes, channel, frameIndex, viewIndex, destination);
            for (var i = 0; i < n; i++)
                packetLengths[packetLengthOffset + i] = DatagramLength(viewBytes.Length, i);
            return n;
        }

        var lastFragment = dataCount - 1;
        var burstFlag = groupSize <= BurstFecGroupSize ? DatagramFlags.FecBurst : DatagramFlags.None;
        var cursor = 0;
        var written = 0;
        Span<byte> parityPlain = stackalloc byte[2 + _payloadSize];

        for (var groupStart = 0; groupStart < dataCount; groupStart += groupSize)
        {
            var groupIndex = groupStart / groupSize;
            var groupEnd = Math.Min(dataCount, groupStart + groupSize);
            ushort xorLen = 0;
            var maxFragLen = 0;
            parityPlain[..(2 + _payloadSize)].Clear();

            for (var i = groupStart; i < groupEnd; i++)
            {
                var offset = i * _payloadSize;
                var length = FragmentLength(viewBytes.Length, i);
                var payload = viewBytes.Slice(offset, length);
                var datagramLength = DatagramHeader.Size + length + SessionCrypto.TagSize;
                var slot = destination.Slice(cursor, datagramLength);
                cursor += datagramLength;

                var header = new DatagramHeader
                {
                    Version = SessionCrypto.ProtocolVersion,
                    Channel = channel,
                    Flags = DatagramFlags.Fragment | burstFlag | (i == lastFragment ? DatagramFlags.LastFragment : DatagramFlags.None),
                    SessionId = _session.SessionId,
                    Sequence = 0,
                    FrameIndex = frameIndex,
                    FragmentIndex = (ushort)i,
                    FragmentCount = (ushort)dataCount,
                    ViewIndex = viewIndex,
                };
                _session.Protect(ref header, payload, slot[DatagramHeader.Size..(DatagramHeader.Size + length + SessionCrypto.TagSize)]);
                header.WriteTo(slot);
                packetLengths[packetLengthOffset + written++] = datagramLength;

                xorLen ^= (ushort)length;
                if (length > maxFragLen) maxFragLen = length;
                XorInto(parityPlain[2..], payload);
            }

            BinaryPrimitives.WriteUInt16LittleEndian(parityPlain[..2], xorLen);
            var parityPayloadLen = 2 + maxFragLen;
            var parityDatagramLen = DatagramHeader.Size + parityPayloadLen + SessionCrypto.TagSize;
            var paritySlot = destination.Slice(cursor, parityDatagramLen);
            cursor += parityDatagramLen;

            var pHeader = new DatagramHeader
            {
                Version = SessionCrypto.ProtocolVersion,
                Channel = channel,
                Flags = DatagramFlags.Fragment | DatagramFlags.Parity | burstFlag,
                SessionId = _session.SessionId,
                Sequence = 0,
                FrameIndex = frameIndex,
                FragmentIndex = (ushort)groupIndex,
                FragmentCount = (ushort)dataCount,
                ViewIndex = viewIndex,
            };
            _session.Protect(ref pHeader, parityPlain[..parityPayloadLen],
                paritySlot[DatagramHeader.Size..(DatagramHeader.Size + parityPayloadLen + SessionCrypto.TagSize)]);
            pHeader.WriteTo(paritySlot);
            packetLengths[packetLengthOffset + written++] = parityDatagramLen;
        }

        return written;
    }

    /// <summary>
    /// Deterministically computes the exact wire length of every datagram that
    /// <see cref="FragmentsWithFec"/> or <see cref="FragmentsWithFecAtOffsets"/> will emit
    /// for a view of <paramref name="viewLength"/> bytes.
    /// </summary>
    public int ComputePacketLengthsWithFec(int viewLength, int groupSize, Span<int> outLengths)
    {
        var dataCount = FragmentCount(viewLength);
        if (dataCount < 2 || groupSize < 2)
        {
            for (var i = 0; i < dataCount; i++)
                outLengths[i] = DatagramLength(viewLength, i);
            return dataCount;
        }

        var written = 0;
        for (var groupStart = 0; groupStart < dataCount; groupStart += groupSize)
        {
            var groupEnd = Math.Min(dataCount, groupStart + groupSize);
            var maxFragLen = 0;
            for (var i = groupStart; i < groupEnd; i++)
            {
                var len = FragmentLength(viewLength, i);
                if (len > maxFragLen) maxFragLen = len;
                outLengths[written++] = DatagramHeader.Size + len + SessionCrypto.TagSize;
            }
            outLengths[written++] = DatagramHeader.Size + 2 + maxFragLen + SessionCrypto.TagSize;
        }
        return written;
    }

    /// <summary>
    /// Fragments, computes SIMD XOR-FEC parity, and AES-256-GCM encrypts a coded view directly
    /// into caller-supplied disjoint byte offsets inside <paramref name="destination"/> using
    /// pre-reserved sequence numbers. Safe to invoke concurrently for Left and Right views on
    /// separate worker threads with zero intermediate copy and zero lock contention.
    /// </summary>
    public int FragmentsWithFecAtOffsets(
        ReadOnlySpan<byte> viewBytes,
        Channel channel,
        uint frameIndex,
        byte viewIndex,
        Span<byte> destination,
        ReadOnlySpan<int> packetOffsets,
        ReadOnlySpan<uint> sequences,
        int groupSize = DefaultFecGroupSize,
        SecureSession.SendEpochHandle epochHandle = default)
    {
        var dataCount = FragmentCount(viewBytes.Length);
        var lastFragment = dataCount - 1;
        if (dataCount < 2 || groupSize < 2)
        {
            for (var i = 0; i < dataCount; i++)
            {
                var offset = i * _payloadSize;
                var length = FragmentLength(viewBytes.Length, i);
                var payload = viewBytes.Slice(offset, length);
                var datagramLength = DatagramHeader.Size + length + SessionCrypto.TagSize;
                var slot = destination.Slice(packetOffsets[i], datagramLength);

                var header = new DatagramHeader
                {
                    Version = SessionCrypto.ProtocolVersion,
                    Channel = channel,
                    Flags = DatagramFlags.Fragment | (i == lastFragment ? DatagramFlags.LastFragment : DatagramFlags.None),
                    SessionId = _session.SessionId,
                    Sequence = 0,
                    FrameIndex = frameIndex,
                    FragmentIndex = (ushort)i,
                    FragmentCount = (ushort)dataCount,
                    ViewIndex = viewIndex,
                };
                _session.ProtectWithSequence(ref header, sequences[i], payload, slot[DatagramHeader.Size..], epochHandle);
                header.WriteTo(slot);
            }
            return dataCount;
        }

        var burstFlag = groupSize <= BurstFecGroupSize ? DatagramFlags.FecBurst : DatagramFlags.None;
        var written = 0;
        Span<byte> parityPlain = stackalloc byte[2 + _payloadSize];

        for (var groupStart = 0; groupStart < dataCount; groupStart += groupSize)
        {
            var groupIndex = groupStart / groupSize;
            var groupEnd = Math.Min(dataCount, groupStart + groupSize);
            ushort xorLen = 0;
            var maxFragLen = 0;
            parityPlain[..(2 + _payloadSize)].Clear();

            for (var i = groupStart; i < groupEnd; i++)
            {
                var offset = i * _payloadSize;
                var length = FragmentLength(viewBytes.Length, i);
                var payload = viewBytes.Slice(offset, length);
                var datagramLength = DatagramHeader.Size + length + SessionCrypto.TagSize;
                var slot = destination.Slice(packetOffsets[written], datagramLength);

                var header = new DatagramHeader
                {
                    Version = SessionCrypto.ProtocolVersion,
                    Channel = channel,
                    Flags = DatagramFlags.Fragment | burstFlag | (i == lastFragment ? DatagramFlags.LastFragment : DatagramFlags.None),
                    SessionId = _session.SessionId,
                    Sequence = 0,
                    FrameIndex = frameIndex,
                    FragmentIndex = (ushort)i,
                    FragmentCount = (ushort)dataCount,
                    ViewIndex = viewIndex,
                };
                _session.ProtectWithSequence(ref header, sequences[written], payload, slot[DatagramHeader.Size..], epochHandle);
                header.WriteTo(slot);
                written++;

                xorLen ^= (ushort)length;
                if (length > maxFragLen) maxFragLen = length;
                XorInto(parityPlain[2..], payload);
            }

            BinaryPrimitives.WriteUInt16LittleEndian(parityPlain[..2], xorLen);
            var parityPayloadLen = 2 + maxFragLen;
            var parityDatagramLen = DatagramHeader.Size + parityPayloadLen + SessionCrypto.TagSize;
            var paritySlot = destination.Slice(packetOffsets[written], parityDatagramLen);

            var pHeader = new DatagramHeader
            {
                Version = SessionCrypto.ProtocolVersion,
                Channel = channel,
                Flags = DatagramFlags.Fragment | DatagramFlags.Parity | burstFlag,
                SessionId = _session.SessionId,
                Sequence = 0,
                FrameIndex = frameIndex,
                FragmentIndex = (ushort)groupIndex,
                FragmentCount = (ushort)dataCount,
                ViewIndex = viewIndex,
            };
            _session.ProtectWithSequence(ref pHeader, sequences[written], parityPlain[..parityPayloadLen],
                paritySlot[DatagramHeader.Size..], epochHandle);
            pHeader.WriteTo(paritySlot);
            written++;
        }

        return written;
    }

    private static void XorInto(Span<byte> dst, ReadOnlySpan<byte> src)
    {
        var i = 0;
        var vecSize = Vector<byte>.Count;
        while (i + vecSize <= src.Length)
        {
            var va = new Vector<byte>(dst.Slice(i, vecSize));
            var vb = new Vector<byte>(src.Slice(i, vecSize));
            (va ^ vb).CopyTo(dst.Slice(i, vecSize));
            i += vecSize;
        }
        while (i < src.Length)
        {
            dst[i] ^= src[i];
            i++;
        }
    }

        /// <summary>
        /// Payload bytes carried by fragment <paramref name="fragmentIndex"/>. Every
        /// fragment is full except the last, which carries the remainder (0 for an
        /// empty view).
        /// </summary>
        public int FragmentLength(int viewLength, int fragmentIndex)
        {
            var count = FragmentCount(viewLength);
            if ((uint)fragmentIndex >= (uint)count)
            {
                throw new ArgumentOutOfRangeException(nameof(fragmentIndex));
            }
            return fragmentIndex == count - 1
                ? viewLength - (count - 1) * _payloadSize
                : _payloadSize;
        }

        /// <summary>Wire length of fragment <paramref name="fragmentIndex"/>: header plus payload plus tag.</summary>
        public int DatagramLength(int viewLength, int fragmentIndex)
            => DatagramHeader.Size + FragmentLength(viewLength, fragmentIndex) + SessionCrypto.TagSize;

        /// <summary>
        /// Total bytes needed for a view's complete wire output. Because the last
        /// fragment is short, this is strictly less than <c>count * DatagramSize</c>
        /// whenever the view length is not a multiple of the payload size.
        /// </summary>
        public int FragmentedSize(int viewLength)
        {
            var count = FragmentCount(viewLength);
            return viewLength + count * (DatagramHeader.Size + SessionCrypto.TagSize);
        }

        /// <summary>
        /// Walks a fragmented buffer, yielding each datagram's slice. Pairs with
        /// <see cref="Fragments"/>: the caller writes the buffer to one UDP send (or
        /// gathers it), and this is how a test or a loopback harness splits it again.
        /// </summary>
        public IEnumerable<ReadOnlyMemory<byte>> Split(byte[] buffer, int viewLength)
        {
            var count = FragmentCount(viewLength);
            var cursor = 0;
            for (var i = 0; i < count; i++)
            {
                var length = DatagramLength(viewLength, i);
                yield return new ReadOnlyMemory<byte>(buffer, cursor, length);
                cursor += length;
            }
        }
}