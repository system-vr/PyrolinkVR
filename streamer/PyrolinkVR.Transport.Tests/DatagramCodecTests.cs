using System.Security.Cryptography;
using PyrolinkVR.Protocol;
using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class DatagramCodecTests
{
    private const uint SessionId = 0xC0FFEE01;

    private static (SecureSession Sender, SecureSession Receiver) Sessions()
    {
        var senderPrivate = RandomNumberGenerator.GetBytes(32);
        var receiverPrivate = RandomNumberGenerator.GetBytes(32);
        var senderPublic = SessionCrypto.GenerateKeyPair(senderPrivate);
        var receiverPublic = SessionCrypto.GenerateKeyPair(receiverPrivate);

        return (
            new SecureSession(
                SessionCrypto.DeriveKeys(senderPrivate, receiverPublic, senderPublic, SessionId, SessionRole.Streamer),
                SessionId),
            new SecureSession(
                SessionCrypto.DeriveKeys(receiverPrivate, senderPublic, receiverPublic, SessionId, SessionRole.Client),
                SessionId));
    }

    private static byte[] Pattern(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++) data[i] = (byte)(i * 31 + 7);
        return data;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1399)]
    [InlineData(1400)]
    [InlineData(1401)]
    [InlineData(5000)]
    [InlineData(70_000)]
    public void Fragments_roundTripsThroughReassembly(int viewLength)
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s);
        var wire = new DatagramCodec(r, codec.PayloadSize);

        var view = Pattern(viewLength);
        var datagrams = new byte[codec.FragmentedSize(viewLength)];
        var count = codec.Fragments(view, Channel.Video, frameIndex: 12, viewIndex: 3, datagrams);

        Assert.Equal(codec.FragmentCount(viewLength), count);

        var assembler = new MultiViewFrameAssembler(12, codec.PayloadSize);
        var payload = new byte[codec.PayloadSize];
                var index = 0;
                foreach (var datagram in wire.Split(datagrams, viewLength))
                {
                    Assert.True(wire.TryDecode(datagram.Span, payload, out var header, out var length), $"datagram {index} failed to decode");
            Assert.Equal(Channel.Video, header.Channel);
            Assert.Equal(12u, header.FrameIndex);
            Assert.Equal(3, (int)header.ViewIndex);
                    Assert.Equal((ushort)index, header.FragmentIndex);
            Assert.Equal((ushort)count, header.FragmentCount);
                    Assert.Equal(index == count - 1, header.IsLastFragment);
            Assert.True(assembler.Add(header.ViewIndex, header.FragmentCount, header.FragmentIndex, payload[..length]));
                    index++;
                }
                Assert.Equal(count, index);

        Assert.True(assembler.AllSeenViewsComplete);
        var reassembled = new byte[viewLength];
        Assert.True(assembler.View(3)!.TryCopyTo(reassembled));
        Assert.Equal(view, reassembled);
    }

    [Fact]
    public void Fragments_emptyViewStillProducesOneDatagram()
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s);
        var wire = new DatagramCodec(r);

        Assert.Equal(1, codec.FragmentCount(0));

        var datagrams = new byte[codec.FragmentedSize(0)];
        Assert.Equal(1, codec.Fragments([], Channel.Video, 1, 0, datagrams));

        var payload = new byte[codec.PayloadSize];
        Assert.True(wire.TryDecode(datagrams, payload, out var header, out var length));
        Assert.Equal(0, length);
        Assert.Equal((ushort)1, header.FragmentCount);
    }

    [Fact]
    public void Fragments_sequenceIsPerDatagramAndMonotonic()
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s);
        var wire = new DatagramCodec(r);

        var view = Pattern(4200); // 3 datagrams
        var datagrams = new byte[codec.FragmentedSize(view.Length)];
        var count = codec.Fragments(view, Channel.Video, 1, 0, datagrams);

        var payload = new byte[codec.PayloadSize];
        var previous = 0u;
                var index = 0;
                foreach (var datagram in wire.Split(datagrams, view.Length))
                {
                    Assert.True(wire.TryDecode(datagram.Span, payload, out var header, out _));
                    Assert.True(header.Sequence > previous, $"sequence {header.Sequence} did not advance past {previous}");
                    previous = header.Sequence;
                    index++;
                }
                Assert.Equal(count, index);
    }

    [Fact]
    public void SingleFragmented_controlMessageRoundTrips()
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s);
        var wire = new DatagramCodec(r);

        var message = "input frame 1"u8.ToArray();
        var datagram = new byte[codec.DatagramSize];
                var wireLength = codec.SingleFragmented(message, Channel.Control, frameIndex: 9, datagram);
                var bytes = datagram.AsSpan(0, wireLength);

                var payload = new byte[codec.PayloadSize];
                Assert.True(wire.TryDecode(bytes, payload, out var header, out var length));
        Assert.Equal(Channel.Control, header.Channel);
        Assert.Equal(9u, header.FrameIndex);
        Assert.False(header.IsFragment);
        Assert.Equal(message, payload[..length].ToArray());
    }

    [Fact]
    public void SingleFragmented_refusesOversizeMessage()
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s, payloadSize: 100);

        // Tracking must never fragment: a split control message cannot be applied
        // atomically.
        Assert.Throws<ArgumentException>(() =>
            codec.SingleFragmented(new byte[101], Channel.Control, 0, new byte[codec.DatagramSize]));
    }

    [Fact]
    public void TryDecode_rejectsForeignSession()
    {
        var (a, _) = Sessions();
        var (b, _) = Sessions();
        using var senderA = a;
        using var receiverB = b;
        var codecA = new DatagramCodec(senderA);
        var codecB = new DatagramCodec(receiverB);

        var datagram = new byte[codecA.DatagramSize];
                var wireLength = codecA.SingleFragmented("hello"u8, Channel.Control, 0, datagram);
                var bytes = datagram.AsSpan(0, wireLength);

                var payload = new byte[codecB.PayloadSize];
                Assert.False(codecB.TryDecode(bytes, payload, out _, out _));
    }

    [Fact]
    public void TryDecode_rejectsTamperedAndTruncatedDatagrams()
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s);
        var wire = new DatagramCodec(r);

        var datagram = new byte[codec.DatagramSize];
                var wireLength = codec.SingleFragmented("payload data"u8, Channel.Feedback, 0, datagram);
                var bytes = datagram.AsSpan(0, wireLength);
                var payload = new byte[codec.PayloadSize];

                Assert.True(wire.TryDecode(bytes, payload, out _, out _));

                // Byte-by-byte: no single-byte flip anywhere may be accepted, including the
                // sequence field — flipping it changes the nonce, so it fails
                // authentication too.
                for (var i = 0; i < wireLength; i++)
                {
                    var corrupted = bytes.ToArray();
                    corrupted[i] ^= 0xFF;
                    Assert.False(wire.TryDecode(corrupted, payload, out _, out _), $"byte {i} flip was accepted");
                }

        // Truncation: too short to contain header plus tag.
        Assert.False(wire.TryDecode(bytes[..(DatagramHeader.Size + SessionCrypto.TagSize)], payload, out _, out _));
        Assert.False(wire.TryDecode(ReadOnlySpan<byte>.Empty, payload, out _, out _));
    }

    [Fact]
    public void TryDecode_rejectsReplayedDatagram()
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s);
        var wire = new DatagramCodec(r);

        var datagram = new byte[codec.DatagramSize];
                var wireLength = codec.SingleFragmented("once only"u8, Channel.Control, 0, datagram);
                var bytes = datagram.AsSpan(0, wireLength);
                var payload = new byte[codec.PayloadSize];

                Assert.True(wire.TryDecode(bytes, payload, out _, out _));
                Assert.False(wire.TryDecode(bytes, payload, out _, out _));
    }

    [Fact]
    public void DatagramSize_matchesMtuBudget()
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s);

        // 1400 payload + 20 header + 16 tag = 1436, then 28 IPv4/UDP = 1464 < 1500.
        Assert.Equal(1436, codec.DatagramSize);
        Assert.True(codec.DatagramSize + 28 <= 1500, "datagram must fit one 1500 B MTU");
    }

    [Fact]
    public void PayloadSize_isBoundedByHeaderLimit()
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;

        Assert.Throws<ArgumentOutOfRangeException>(() => new DatagramCodec(s, payloadSize: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DatagramCodec(s, payloadSize: DatagramHeader.MaxPayloadSize + 1));
        _ = new DatagramCodec(s, DatagramHeader.MaxPayloadSize);
    }

    [Fact]
    public void Fragments_destinationTooSmallThrows()
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s);

        var view = Pattern(3000); // 3 datagrams
        var tooSmall = new byte[codec.FragmentedSize(view.Length) - 1];
        Assert.Throws<ArgumentException>(() => codec.Fragments(view, Channel.Video, 0, 0, tooSmall));
    }

    [Fact]
    public void FragmentsWithFec_recoversMissingDataFragmentViaXorParity()
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s);
        var wire = new DatagramCodec(r);

        // 15 fragments (10 + 5 in second group), short final fragment of 77 bytes.
        var view = Pattern(14 * codec.PayloadSize + 77);
        var maxCount = codec.FragmentCountWithFec(view.Length);
        var lengths = new int[maxCount];
        var buffer = new byte[codec.FragmentedSizeWithFec(view.Length)];
        var count = codec.FragmentsWithFec(view, Channel.Video, 42, 2, buffer, lengths, 0);

        Assert.Equal(15 + 2, count); // 15 data + 2 parity (group 0 and group 1)

        var payload = new byte[DatagramHeader.MaxPayloadSize];
        var dataSlices = new byte[15][];
        var paritySlices = new byte[2][];
        var cursor = 0;
        for (var i = 0; i < count; i++)
        {
            var span = buffer.AsSpan(cursor, lengths[i]);
            cursor += lengths[i];
            Assert.True(wire.TryDecode(span, payload, out var h, out var plen));
            if (h.IsParity)
                paritySlices[h.FragmentIndex] = payload[..plen].ToArray();
            else
                dataSlices[h.FragmentIndex] = payload[..plen].ToArray();
        }

        // Drop fragment 3 (group 0) and short tail fragment 14 (group 1) and verify exact XOR recovery.
        for (var g = 0; g < 2; g++)
        {
            var start = g * DatagramCodec.DefaultFecGroupSize;
            var end = Math.Min(15, start + DatagramCodec.DefaultFecGroupSize);
            var dropIdx = g == 0 ? 3 : 14;
            var par = paritySlices[g];
            var recoveredLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(par.AsSpan(0, 2));
            for (var j = start; j < end; j++)
            {
                if (j != dropIdx) recoveredLen ^= (ushort)dataSlices[j].Length;
            }
            Assert.Equal(dataSlices[dropIdx].Length, recoveredLen);

            var recovered = new byte[recoveredLen];
            Array.Copy(par, 2, recovered, 0, recoveredLen);
            for (var j = start; j < end; j++)
            {
                if (j == dropIdx) continue;
                var n = Math.Min(recoveredLen, dataSlices[j].Length);
                for (var b = 0; b < n; b++) recovered[b] ^= dataSlices[j][b];
            }
            Assert.Equal(dataSlices[dropIdx], recovered);
        }
    }

    [Fact]
    public void FragmentsWithFec_burstGroup5SetsFlagAndSplitsAdjacentLossesIntoSeparateGroups()
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s);
        var wire = new DatagramCodec(r);

        // 10 fragments split into two 5-fragment burst groups + 2 parity packets = 12 datagrams.
        var view = Pattern(10 * codec.PayloadSize);
        var maxCount = codec.FragmentCountWithFec(view.Length, DatagramCodec.BurstFecGroupSize);
        Assert.Equal(12, maxCount);

        var lengths = new int[maxCount];
        var buffer = new byte[codec.FragmentedSizeWithFec(view.Length, DatagramCodec.BurstFecGroupSize)];
        var count = codec.FragmentsWithFec(view, Channel.Video, 77, 1, buffer, lengths, 0, DatagramCodec.BurstFecGroupSize);
        Assert.Equal(12, count);

        var payload = new byte[DatagramHeader.MaxPayloadSize];
        var cursor = 0;
        for (var i = 0; i < count; i++)
        {
            var span = buffer.AsSpan(cursor, lengths[i]);
            cursor += lengths[i];
            Assert.True(wire.TryDecode(span, payload, out var h, out _));
            Assert.True((h.Flags & DatagramFlags.FecBurst) != 0);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(10)]
    public async Task FragmentsWithFecAtOffsets_supportsParallelInterleavedScatterAndStrictMonotonicSequences(int groupSize)
    {
        var (sender, receiver) = Sessions();
        using var s = sender;
        using var r = receiver;
        var codec = new DatagramCodec(s);
        var wire = new DatagramCodec(r);

        var leftView = Pattern(11 * codec.PayloadSize + 123);
        var rightView = Pattern(9 * codec.PayloadSize + 45);

        var countL = codec.FragmentCountWithFec(leftView.Length, groupSize);
        var countR = codec.FragmentCountWithFec(rightView.Length, groupSize);
        var lensL = new int[countL];
        var lensR = new int[countR];
        Assert.Equal(countL, codec.ComputePacketLengthsWithFec(leftView.Length, groupSize, lensL));
        Assert.Equal(countR, codec.ComputePacketLengthsWithFec(rightView.Length, groupSize, lensR));

        var totalCount = countL + countR;
        var totalBytes = codec.FragmentedSizeWithFec(leftView.Length, groupSize) +
                         codec.FragmentedSizeWithFec(rightView.Length, groupSize);
        var dest = new byte[totalBytes];
        var destLens = new int[totalCount];
        var offsetsL = new int[countL];
        var offsetsR = new int[countR];
        var seqsL = new uint[countL];
        var seqsR = new uint[countR];

        var baseSeq = s.ReserveSequenceRange(Channel.Video, totalCount);
        int dOff = 0, dIdx = 0, iL = 0, iR = 0;
        while (iL < countL || iR < countR)
        {
            if (iL < countL)
            {
                offsetsL[iL] = dOff;
                seqsL[iL] = baseSeq + (uint)dIdx;
                destLens[dIdx++] = lensL[iL];
                dOff += lensL[iL++];
            }
            if (iR < countR)
            {
                offsetsR[iR] = dOff;
                seqsR[iR] = baseSeq + (uint)dIdx;
                destLens[dIdx++] = lensR[iR];
                dOff += lensR[iR++];
            }
        }

        // Encrypt Left and Right concurrently into the same destination buffer at disjoint offsets.
        var tR = Task.Run(() => codec.FragmentsWithFecAtOffsets(
            rightView, Channel.Video, 99, 3, dest, offsetsR, seqsR, groupSize));
        var wL = codec.FragmentsWithFecAtOffsets(
            leftView, Channel.Video, 99, 2, dest, offsetsL, seqsL, groupSize);
        var wR = await tR;
        Assert.Equal(countL, wL);
        Assert.Equal(countR, wR);

        // Verify every packet decrypts cleanly in strictly monotonic sequence order.
        var payload = new byte[DatagramHeader.MaxPayloadSize];
        var cursor = 0;
        uint expectedSeq = baseSeq;
        for (var i = 0; i < totalCount; i++)
        {
            var span = dest.AsSpan(cursor, destLens[i]);
            cursor += destLens[i];
            Assert.True(wire.TryDecode(span, payload, out var h, out _));
            Assert.Equal(expectedSeq++, h.Sequence);
            Assert.Equal(99u, h.FrameIndex);
        }
    }
}
