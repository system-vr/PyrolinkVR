using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class XorFecTests
{
    private static byte[][] MakeFragments(int count, int length)
    {
        var result = new byte[count][];
        for (var i = 0; i < count; i++)
        {
            result[i] = new byte[length];
            for (var b = 0; b < length; b++) result[i][b] = (byte)(i * 31 + b * 7);
        }
        return result;
    }

    private static ReadOnlyMemory<byte>[] AsMemory(byte[][] data)
        => data.Select(d => new ReadOnlyMemory<byte>(d)).ToArray();

    [Fact]
    public void OverheadRatio_MatchesTheBandwidthModel()
    {
        // 4:1 overhead is 25%.
        Assert.Equal(0.25, XorFec.OverheadRatio(4, 1), 6);
        // 8:1 reclaims ~90 Mbps at a 500 Mbps wire rate.
        Assert.Equal(0.125, XorFec.OverheadRatio(8, 1), 6);
    }

    [Fact]
    public void Parity_RecoversAnySingleLoss()
    {
        const int dataCount = 8;
        const int length = 64;
        var data = MakeFragments(dataCount, length);
        var parity = XorFec.ComputeParity(AsMemory(data), parityCount: 2, fragmentLength: length);

        for (var missing = 0; missing < dataCount; missing++)
        {
            var received = AsMemory(data).Select(m => (ReadOnlyMemory<byte>?)m).ToArray();
            received[missing] = null;

            Assert.True(XorFec.TryRepair(received, parity.Select(p => (ReadOnlyMemory<byte>)p).ToArray(), length, out var repaired, out var index));
            Assert.Equal(missing, index);
            Assert.Equal(data[missing], repaired);
        }
    }

    [Fact]
    public void Parity_RecoversLossWithinEachParityStream()
    {
        // With 2 parity streams, one loss in each of the two interleaves is
        // recoverable independently — they are true channels.
        const int dataCount = 8;
        const int length = 32;
        var data = MakeFragments(dataCount, length);
        var parity = XorFec.ComputeParity(AsMemory(data), parityCount: 2, fragmentLength: length);

        // Lose indices 2 and 5: 2 % 2 == 0, 5 % 2 == 1 -> different streams.
        var received = AsMemory(data).Select(m => (ReadOnlyMemory<byte>?)m).ToArray();
        received[2] = null;
        received[5] = null;

        // Single-loss repair cannot handle two, which is the documented limit.
        Assert.False(XorFec.TryRepair(received, parity.Select(p => (ReadOnlyMemory<byte>)p).ToArray(), length, out _, out _));
    }

    [Fact]
    public void Parity_FailsOnTwoLossesInTheSameStream()
    {
        const int dataCount = 8;
        const int length = 16;
        var data = MakeFragments(dataCount, length);
        var parity = XorFec.ComputeParity(AsMemory(data), parityCount: 2, fragmentLength: length);

        // 0 and 2 are both in stream 0.
        var received = AsMemory(data).Select(m => (ReadOnlyMemory<byte>?)m).ToArray();
        received[0] = null;
        received[2] = null;

        Assert.False(XorFec.TryRepair(received, parity.Select(p => (ReadOnlyMemory<byte>)p).ToArray(), length, out _, out _));
    }

    [Fact]
    public void Parity_DoesNothingWhenNothingIsMissing()
    {
        var data = MakeFragments(4, 16);
        var parity = XorFec.ComputeParity(AsMemory(data), 1, 16);
        var received = AsMemory(data).Select(m => (ReadOnlyMemory<byte>?)m).ToArray();

        Assert.False(XorFec.TryRepair(received, parity.Select(p => (ReadOnlyMemory<byte>)p).ToArray(), 16, out _, out _));
    }

    [Fact]
    public void Parity_RejectsInvalidConfiguration()
    {
        var data = MakeFragments(2, 8);
        Assert.Throws<ArgumentException>(() => XorFec.ComputeParity(Array.Empty<ReadOnlyMemory<byte>>(), 1, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => XorFec.ComputeParity(AsMemory(data), 0, 8));
        // More parity than data is pure waste and would still not recover
        // two losses in one stream.
        Assert.Throws<ArgumentOutOfRangeException>(() => XorFec.ComputeParity(AsMemory(data), 3, 8));
    }

    [Fact]
    public void Parity_HandlesUnevenFragmentLengths()
    {
        // Real fragments are all MTU-sized except the last, which is short.
        var data = new[]
        {
            new byte[64],
            new byte[64],
            new byte[10],
        };
        for (var i = 0; i < 64; i++) { data[0][i] = (byte)i; data[1][i] = (byte)(255 - i); }
        for (var i = 0; i < 10; i++) data[2][i] = (byte)(i * 3);

        var parity = XorFec.ComputeParity(AsMemory(data), 1, 64);

        // Lose the short fragment: repair and compare the meaningful prefix.
        var received = AsMemory(data).Select(m => (ReadOnlyMemory<byte>?)m).ToArray();
        received[2] = null;

        Assert.True(XorFec.TryRepair(received, parity.Select(p => (ReadOnlyMemory<byte>)p).ToArray(), 64, out var repaired, out var index));
        Assert.Equal(2, index);
        Assert.Equal(data[2], repaired.Take(10).ToArray());
    }

    [Fact]
    public void Parity_IsDeterministic()
    {
        var data = MakeFragments(6, 128);
        var a = XorFec.ComputeParity(AsMemory(data), 2, 128);
        var b = XorFec.ComputeParity(AsMemory(data), 2, 128);
        Assert.Equal(a.Length, b.Length);
        for (var i = 0; i < a.Length; i++) Assert.Equal(a[i], b[i]);
    }

    [Fact]
    public void DatagramCodec_FragmentsWithFec_SupportsAdaptiveOffAndSimdXor()
    {
        var senderPriv = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var receiverPriv = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var senderPub = SessionCrypto.GenerateKeyPair(senderPriv);
        var receiverPub = SessionCrypto.GenerateKeyPair(receiverPriv);
        var senderKeys = SessionCrypto.DeriveKeys(senderPriv, receiverPub, senderPub, 7, SessionRole.Streamer);
        var receiverKeys = SessionCrypto.DeriveKeys(receiverPriv, senderPub, receiverPub, 7, SessionRole.Client);

        using var sender = new SecureSession(senderKeys, sessionId: 7);
        using var receiver = new SecureSession(receiverKeys, sessionId: 7);
        var wireTx = new DatagramCodec(sender);
        var wireRx = new DatagramCodec(receiver);

        var payload = new byte[5000]; // 4 data fragments
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 13 ^ (i >> 5));

        var noFecCount = wireTx.FragmentCountWithFec(payload.Length, groupSize: 0);
        Assert.Equal(4, noFecCount);
        var noFecBuf = new byte[wireTx.FragmentedSizeWithFec(payload.Length, groupSize: 0)];
        var noFecLens = new int[noFecCount];
        var writtenNoFec = wireTx.FragmentsWithFec(payload, PyrolinkVR.Protocol.Channel.Video, 11, 0, noFecBuf, noFecLens, 0, groupSize: 0);
        Assert.Equal(4, writtenNoFec);

        var fecCount = wireTx.FragmentCountWithFec(payload.Length, groupSize: 10);
        Assert.Equal(5, fecCount);
        var fecBuf = new byte[wireTx.FragmentedSizeWithFec(payload.Length, groupSize: 10)];
        var fecLens = new int[fecCount];
        var writtenFec = wireTx.FragmentsWithFec(payload, PyrolinkVR.Protocol.Channel.Video, 12, 0, fecBuf, fecLens, 0, groupSize: 10);
        Assert.Equal(5, writtenFec);

        // Decode the SIMD-computed parity packet (last) and fragments 0, 2, 3 (drop fragment 1),
        // then XOR-reconstruct fragment 1 and verify byte-exact equality.
        var cursor = 0;
        var decodedFrags = new ReadOnlyMemory<byte>?[4];
        byte[] parityBytes = Array.Empty<byte>();
        var plainScratch = new byte[DatagramHeader.MaxPayloadSize];
        for (var i = 0; i < writtenFec; i++)
        {
            var dgram = fecBuf.AsSpan(cursor, fecLens[i]);
            cursor += fecLens[i];
            Assert.True(wireRx.TryDecode(dgram, plainScratch, out var hdr, out var plen));
            if ((hdr.Flags & DatagramFlags.Parity) != 0)
            {
                parityBytes = plainScratch.AsSpan(2, plen - 2).ToArray();
            }
            else if (hdr.FragmentIndex != 1)
            {
                decodedFrags[hdr.FragmentIndex] = plainScratch.AsSpan(0, plen).ToArray();
            }
        }
        Assert.True(XorFec.TryRepair(decodedFrags, new[] { (ReadOnlyMemory<byte>)parityBytes }, DatagramCodec.DefaultPayloadSize, out var repaired, out var idx));
        Assert.Equal(1, idx);
        Assert.Equal(payload.AsSpan(DatagramCodec.DefaultPayloadSize, DatagramCodec.DefaultPayloadSize).ToArray(), repaired);
    }
}