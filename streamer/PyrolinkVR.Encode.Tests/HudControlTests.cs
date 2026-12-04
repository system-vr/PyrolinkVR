using PyrolinkVR.Encode;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public sealed class HudControlTests
{
    [Fact]
    public void NextHudCommandSeq_wrapsSkippingZero()
    {
        Assert.Equal(1, StreamerScheduling.NextHudCommandSeq(0));
        Assert.Equal(2, StreamerScheduling.NextHudCommandSeq(1));
        Assert.Equal(1, StreamerScheduling.NextHudCommandSeq(255));
    }

    [Fact]
    public void EncodeHudControlPayload_writesHeaderStateAndSeq()
    {
        Span<byte> buf = stackalloc byte[6];
        StreamerScheduling.EncodeHudControlPayload(enabled: true, seq: 7, buf);
        Assert.Equal((byte)'H', buf[0]);
        Assert.Equal((byte)'U', buf[1]);
        Assert.Equal((byte)'D', buf[2]);
        Assert.Equal((byte)'O', buf[3]);
        Assert.Equal(1, buf[4]);
        Assert.Equal(7, buf[5]);

        StreamerScheduling.EncodeHudControlPayload(enabled: false, seq: 8, buf);
        Assert.Equal(0, buf[4]);
        Assert.Equal(8, buf[5]);
    }

    [Fact]
    public void EncodeLogLevelControlPayload_writesHeaderLevelAndSeq()
    {
        Span<byte> buf = stackalloc byte[6];
        StreamerScheduling.EncodeLogLevelControlPayload(StreamerLogLevel.Debug, seq: 5, buf);
        Assert.Equal((byte)'L', buf[0]);
        Assert.Equal((byte)'O', buf[1]);
        Assert.Equal((byte)'G', buf[2]);
        Assert.Equal((byte)'L', buf[3]);
        Assert.Equal(1, buf[4]);
        Assert.Equal(5, buf[5]);

        StreamerScheduling.EncodeLogLevelControlPayload(StreamerLogLevel.Info, seq: 6, buf);
        Assert.Equal(0, buf[4]);
        Assert.Equal(6, buf[5]);
    }

    [Fact]
    public void EncodeLogRequestPayload_writesTagSeqAndMaxKb()
    {
        Span<byte> buf = stackalloc byte[StreamerScheduling.LogRequestSize];
        StreamerScheduling.EncodeLogRequestPayload(requestSeq: 42, maxKb: 512, buf);

        Assert.Equal((byte)'L', buf[0]);
        Assert.Equal((byte)'O', buf[1]);
        Assert.Equal((byte)'G', buf[2]);
        Assert.Equal((byte)'R', buf[3]);
        Assert.Equal(42, buf[4]);
        Assert.Equal(0, buf[5]);
        Assert.Equal(512, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf[6..]));
    }

    [Fact]
    public void EncodeLogChunkHeader_writesTagSeqAndShape()
    {
        Span<byte> buf = stackalloc byte[StreamerScheduling.LogChunkHeaderSize];
        StreamerScheduling.EncodeLogChunkHeader(requestSeq: 3, chunkIndex: 7, chunkCount: 9, totalBytes: 12345, buf);

        Assert.Equal((byte)'C', buf[0]);
        Assert.Equal((byte)'L', buf[1]);
        Assert.Equal((byte)'O', buf[2]);
        Assert.Equal((byte)'G', buf[3]);
        Assert.Equal(3, buf[4]);
        Assert.Equal(0, buf[5]);
        Assert.Equal(7, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf[6..]));
        Assert.Equal(9, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf[8..]));
        Assert.Equal(12345u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf[10..]));
    }

    [Fact]
    public void EncodeLogAckPayload_writesTagSeqAttemptAndNextExpected()
    {
        Span<byte> buf = stackalloc byte[StreamerScheduling.LogAckSize];
        StreamerScheduling.EncodeLogAckPayload(requestSeq: 12, nextExpected: 4, attempt: 2, buf);

        Assert.Equal((byte)'C', buf[0]);
        Assert.Equal((byte)'L', buf[1]);
        Assert.Equal((byte)'A', buf[2]);
        Assert.Equal((byte)'K', buf[3]);
        Assert.Equal(12, buf[4]);
        Assert.Equal(2, buf[5]);
        Assert.Equal(4, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf[6..]));
    }

    [Fact]
    public void TryParseLogChunk_roundTripsAHeader()
    {
        var payload = new byte[StreamerScheduling.LogChunkHeaderSize + 5];
        StreamerScheduling.EncodeLogChunkHeader(requestSeq: 21, chunkIndex: 1, chunkCount: 3, totalBytes: 2405, payload);
        "hello"u8.CopyTo(payload.AsSpan(StreamerScheduling.LogChunkHeaderSize));

        Assert.True(StreamerScheduling.TryParseLogChunk(payload, out var chunk));
        Assert.Equal(21, chunk.RequestSeq);
        Assert.Equal(1, chunk.ChunkIndex);
        Assert.Equal(3, chunk.ChunkCount);
        Assert.Equal(2405u, chunk.TotalBytes);
        Assert.Equal(StreamerScheduling.LogChunkHeaderSize, chunk.DataOffset);
        Assert.Equal(5, chunk.DataLength);
    }

    [Theory]
    [InlineData(0)]   // shorter than the header
    [InlineData(13)]  // one byte short of the header
    public void TryParseLogChunk_rejectsShortPayloads(int length)
    {
        Assert.False(StreamerScheduling.TryParseLogChunk(new byte[length], out _));
    }

    [Fact]
    public void TryParseLogChunk_rejectsAWrongTag()
    {
        var payload = new byte[StreamerScheduling.LogChunkHeaderSize];
        StreamerScheduling.EncodeLogChunkHeader(1, 0, 1, 0, payload);
        payload[0] = (byte)'X';
        Assert.False(StreamerScheduling.TryParseLogChunk(payload, out _));
    }

    [Fact]
    public void TryParseLogChunk_rejectsAZeroChunkCount()
    {
        var payload = new byte[StreamerScheduling.LogChunkHeaderSize];
        StreamerScheduling.EncodeLogChunkHeader(1, 0, 0, 0, payload);
        Assert.False(StreamerScheduling.TryParseLogChunk(payload, out _));
    }

    [Fact]
    public void TryParseLogChunk_rejectsAnIndexPastTheEnd()
    {
        var payload = new byte[StreamerScheduling.LogChunkHeaderSize];
        StreamerScheduling.EncodeLogChunkHeader(1, chunkIndex: 3, chunkCount: 3, totalBytes: 0, payload);
        Assert.False(StreamerScheduling.TryParseLogChunk(payload, out _));
    }

    [Fact]
    public void TryParseLogChunk_rejectsAnOversizedChunk()
    {
        var payload = new byte[StreamerScheduling.LogChunkHeaderSize + StreamerScheduling.MaxLogChunkBytes + 1];
        StreamerScheduling.EncodeLogChunkHeader(1, 0, 1, 0, payload);
        Assert.False(StreamerScheduling.TryParseLogChunk(payload, out _));
    }

    // The client builds these payloads by hand in client_engine.cpp, so the exact bytes are
    // pinned here. A field-order or endianness slip on either side would otherwise only show
    // up as a garbled bundle on a real headset.
    [Fact]
    public void LogControlPayloads_matchThePinnedWireBytes()
    {
        var request = new byte[StreamerScheduling.LogRequestSize];
        StreamerScheduling.EncodeLogRequestPayload(requestSeq: 0x2A, maxKb: 512, request);
        Assert.Equal("4c4f47522a000002", Convert.ToHexString(request).ToLowerInvariant());

        var chunk = new byte[StreamerScheduling.LogChunkHeaderSize];
        StreamerScheduling.EncodeLogChunkHeader(
            requestSeq: 0x2A, chunkIndex: 3, chunkCount: 9, totalBytes: 0x0000ABCD, chunk);
        Assert.Equal("434c4f472a0003000900cdab0000", Convert.ToHexString(chunk).ToLowerInvariant());

        var ack = new byte[StreamerScheduling.LogAckSize];
        StreamerScheduling.EncodeLogAckPayload(requestSeq: 0x2A, nextExpected: 4, attempt: 2, ack);
        Assert.Equal("434c414b2a020400", Convert.ToHexString(ack).ToLowerInvariant());
    }
}
