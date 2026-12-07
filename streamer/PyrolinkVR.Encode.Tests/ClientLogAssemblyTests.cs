using System.Text;
using PyrolinkVR.Encode;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public sealed class ClientLogAssemblyTests
{
    private const int ChunkBytes = StreamerScheduling.MaxLogChunkBytes;

    /// <summary>Builds the payload the client would send for one chunk of <paramref name="text"/>.</summary>
    private static byte[] ChunkPayload(string text, byte requestSeq, ushort index, ushort count)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var offset = index * ChunkBytes;
        var length = Math.Min(ChunkBytes, bytes.Length - offset);
        var payload = new byte[StreamerScheduling.LogChunkHeaderSize + length];
        StreamerScheduling.EncodeLogChunkHeader(requestSeq, index, count, (uint)bytes.Length, payload);
        bytes.AsSpan(offset, length).CopyTo(payload.AsSpan(StreamerScheduling.LogChunkHeaderSize));
        return payload;
    }

    private static ushort CountFor(string text) =>
        (ushort)((Encoding.UTF8.GetByteCount(text) + ChunkBytes - 1) / ChunkBytes);

    private static bool Feed(ClientLogAssembly assembly, byte[] payload)
    {
        Assert.True(StreamerScheduling.TryParseLogChunk(payload, out var chunk));
        return assembly.Accept(chunk, payload);
    }

    [Fact]
    public void SingleChunkRoundTrips()
    {
        var assembly = new ClientLogAssembly();
        assembly.Begin(1);

        Assert.True(Feed(assembly, ChunkPayload("hello\n", 1, 0, 1)));
        Assert.True(assembly.IsComplete);
        Assert.Equal("hello\n", assembly.TryTakeText());
    }

    [Fact]
    public void MultiChunkReassemblesInIndexOrder()
    {
        var text = new string('a', ChunkBytes) + new string('b', ChunkBytes) + "tail";
        var count = CountFor(text);
        Assert.Equal(3, count);

        var assembly = new ClientLogAssembly();
        assembly.Begin(9);

        // Deliberately out of order: the assembly is keyed by index, not arrival.
        Assert.True(Feed(assembly, ChunkPayload(text, 9, 2, count)));
        Assert.True(Feed(assembly, ChunkPayload(text, 9, 0, count)));
        Assert.False(assembly.IsComplete);
        Assert.True(Feed(assembly, ChunkPayload(text, 9, 1, count)));

        Assert.True(assembly.IsComplete);
        Assert.Equal(text, assembly.TryTakeText());
    }

    [Fact]
    public void DuplicateChunkIsRejectedButHarmless()
    {
        var text = new string('x', ChunkBytes) + "end";
        var count = CountFor(text);

        var assembly = new ClientLogAssembly();
        assembly.Begin(3);

        Assert.True(Feed(assembly, ChunkPayload(text, 3, 0, count)));
        Assert.False(Feed(assembly, ChunkPayload(text, 3, 0, count)));
        Assert.Equal(1, assembly.ReceivedCount);

        Assert.True(Feed(assembly, ChunkPayload(text, 3, 1, count)));
        Assert.Equal(text, assembly.TryTakeText());
    }

    [Fact]
    public void DiscardsChunksFromAnEarlierRequest()
    {
        var text = new string('y', ChunkBytes) + "end";
        var count = CountFor(text);

        var assembly = new ClientLogAssembly();
        assembly.Begin(4);
        Assert.True(Feed(assembly, ChunkPayload(text, 4, 0, count)));

        // A snapshot request was still in flight when the session ended and a final request
        // went out. The late chunk must not be spliced into the new transfer.
        assembly.Begin(5);
        Assert.False(Feed(assembly, ChunkPayload(text, 4, 1, count)));
        Assert.Equal(0, assembly.ReceivedCount);

        Assert.True(Feed(assembly, ChunkPayload(text, 5, 0, count)));
        Assert.True(Feed(assembly, ChunkPayload(text, 5, 1, count)));
        Assert.Equal(text, assembly.TryTakeText());
    }

    [Fact]
    public void ChunkCountChangeMidTransferFailsTheRequest()
    {
        var text = new string('z', ChunkBytes) + "end";
        var count = CountFor(text);

        var assembly = new ClientLogAssembly();
        assembly.Begin(6);
        Assert.True(Feed(assembly, ChunkPayload(text, 6, 0, count)));

        // The client restarted the request without telling us; the whole transfer is suspect.
        Assert.False(Feed(assembly, ChunkPayload(text, 6, 1, (ushort)(count + 1))));
        Assert.NotNull(assembly.Failure);
        Assert.Null(assembly.TryTakeText());
    }

    [Fact]
    public void NextMissingReportsTheLowestGap()
    {
        var text = new string('q', ChunkBytes) + new string('r', ChunkBytes) + "end";
        var count = CountFor(text);
        Assert.Equal(3, count);

        var assembly = new ClientLogAssembly();
        assembly.Begin(7);
        Assert.Null(assembly.NextMissing());

        Assert.True(Feed(assembly, ChunkPayload(text, 7, 0, count)));
        Assert.Equal((ushort)1, assembly.NextMissing());

        Assert.True(Feed(assembly, ChunkPayload(text, 7, 2, count)));
        Assert.Equal((ushort)1, assembly.NextMissing());

        Assert.True(Feed(assembly, ChunkPayload(text, 7, 1, count)));
        Assert.Null(assembly.NextMissing());
    }

    [Fact]
    public void TryTakeTextConsumesTheBuffer()
    {
        var assembly = new ClientLogAssembly();
        assembly.Begin(8);
        Assert.True(Feed(assembly, ChunkPayload("once\n", 8, 0, 1)));

        Assert.Equal("once\n", assembly.TryTakeText());
        // A second call must not hand the same text to a new bundle.
        Assert.Null(assembly.TryTakeText());
    }

    [Fact]
    public void TryTakeTextCapsFromTheEndOnALineBoundary()
    {
        var text = "first line\nsecond line\nthird line\n";
        var assembly = new ClientLogAssembly();
        assembly.Begin(10);
        Assert.True(Feed(assembly, ChunkPayload(text, 10, 0, 1)));

        var capped = assembly.TryTakeText(maxBytes: 24);
        Assert.NotNull(capped);
        Assert.True(Encoding.UTF8.GetByteCount(capped) <= 24);
        Assert.EndsWith("\n", capped);
        Assert.Contains("line", capped);
        // The cap keeps the tail, which is the part that explains a failure.
        Assert.DoesNotContain("first", capped);
    }

    [Fact]
    public void ResetForgetsAnIncompleteTransfer()
    {
        var text = new string('m', ChunkBytes) + "end";
        var count = CountFor(text);

        var assembly = new ClientLogAssembly();
        assembly.Begin(11);
        Assert.True(Feed(assembly, ChunkPayload(text, 11, 0, count)));
        assembly.Reset();

        Assert.Equal(0, assembly.ReceivedCount);
        Assert.False(assembly.IsComplete);
        Assert.Null(assembly.TryTakeText());
    }

    [Fact]
    public void AcceptBeforeBeginIsIgnored()
    {
        var assembly = new ClientLogAssembly();
        Assert.False(Feed(assembly, ChunkPayload("orphan\n", 1, 0, 1)));
        Assert.Equal(0, assembly.ReceivedCount);
    }

    [Fact]
    public void RejectsTransferExceedingMaxChunksPerUpload()
    {
        var assembly = new ClientLogAssembly();
        assembly.Begin(1);
        const ushort tooManyChunks = 2048 + 1;
        var payload = new byte[StreamerScheduling.LogChunkHeaderSize + 1];
        StreamerScheduling.EncodeLogChunkHeader(1, 0, tooManyChunks, 1, payload);

        Assert.False(Feed(assembly, payload));
        Assert.Equal(0, assembly.ReceivedCount);
    }

    [Fact]
    public void RejectsTransferExceedingMaxTotalBytesPerUpload()
    {
        var assembly = new ClientLogAssembly();
        assembly.Begin(1);
        const uint tooManyBytes = 4u * 1024u * 1024u + 1u;
        var payload = new byte[StreamerScheduling.LogChunkHeaderSize + 1];
        StreamerScheduling.EncodeLogChunkHeader(1, 0, 1, tooManyBytes, payload);

        Assert.False(Feed(assembly, payload));
        Assert.Equal(0, assembly.ReceivedCount);
    }

    [Fact]
    public void RejectsTransferWhereTotalBytesExceedsChunkCountTimesMaxChunkSize()
    {
        var assembly = new ClientLogAssembly();
        assembly.Begin(1);
        var impossibleTotalBytes = (uint)(ChunkBytes + 1);
        var payload = new byte[StreamerScheduling.LogChunkHeaderSize + 1];
        StreamerScheduling.EncodeLogChunkHeader(1, 0, 1, impossibleTotalBytes, payload);

        Assert.False(Feed(assembly, payload));
        Assert.Equal(0, assembly.ReceivedCount);
    }
}
