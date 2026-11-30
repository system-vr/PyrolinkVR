using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class FrameReassemblerTests
{
    private static byte[] Payload(int index, int length = 32)
    {
        var b = new byte[length];
        for (var i = 0; i < length; i++) b[i] = (byte)(index + i);
        return b;
    }

    [Fact]
    public void CompleteFrame_IsDetectedAndCopied()
    {
        var r = new FrameReassembler(frameIndex: 7, fragmentCount: 4, maxFragmentSize: 32);
        for (ushort i = 0; i < 4; i++) Assert.True(r.Add(i, Payload(i)));

        Assert.True(r.IsComplete);
        Assert.Equal(4, r.ReceivedCount);
        Assert.Equal(128, r.ReceivedBytes);
        Assert.Equal(4, r.Frontier);

        var dest = new byte[128];
        Assert.True(r.TryCopyTo(dest));
        for (var f = 0; f < 4; f++)
        {
            for (var b = 0; b < 32; b++) Assert.Equal((byte)(f + b), dest[f * 32 + b]);
        }
    }

    [Fact]
    public void Frontier_StopsAtFirstGap()
    {
        var r = new FrameReassembler(frameIndex: 1, fragmentCount: 6, maxFragmentSize: 16);
        r.Add(0, Payload(0, 16));
        r.Add(1, Payload(1, 16));
        // Gap at 2.
        r.Add(3, Payload(3, 16));
        r.Add(4, Payload(4, 16));

        Assert.Equal(2, r.Frontier);
        Assert.False(r.IsComplete);

        // Filling the gap advances the frontier past everything contiguous.
        r.Add(2, Payload(2, 16));
        Assert.Equal(5, r.Frontier); // 5 is still missing
        r.Add(5, Payload(5, 16));
        Assert.Equal(6, r.Frontier);
        Assert.True(r.IsComplete);
    }

    [Fact]
    public void Frontier_IsUsefulEvenWithoutTheShortFragment()
    {
        // The last fragment is short in real frames; the frontier must still
        // advance to cover it once present.
        var r = new FrameReassembler(frameIndex: 2, fragmentCount: 3, maxFragmentSize: 1400);
        r.Add(0, Payload(0, 1400));
        r.Add(1, Payload(1, 1400));
        r.Add(2, Payload(2, 37));
        Assert.Equal(3, r.Frontier);
        Assert.Equal(1400 + 1400 + 37, r.ReceivedBytes);
    }

    [Fact]
    public void DuplicateFragment_IsIgnored()
    {
        var r = new FrameReassembler(frameIndex: 3, fragmentCount: 2, maxFragmentSize: 16);
        Assert.True(r.Add(0, Payload(0, 16)));
        Assert.False(r.Add(0, Payload(99, 16))); // duplicate, different payload
        Assert.Equal(1, r.ReceivedCount);
        Assert.Equal(16, r.ReceivedBytes);
    }

    [Fact]
    public void OutOfRangeIndex_IsRejected()
    {
        var r = new FrameReassembler(frameIndex: 4, fragmentCount: 2, maxFragmentSize: 16);
        Assert.False(r.Add(2, Payload(2, 16)));
        Assert.False(r.Add(ushort.MaxValue, Payload(0, 16)));
        Assert.Equal(0, r.ReceivedCount);
    }

    [Fact]
    public void OversizedFragment_IsRejected()
    {
        var r = new FrameReassembler(frameIndex: 5, fragmentCount: 2, maxFragmentSize: 16);
        Assert.False(r.Add(0, new byte[17]));
        Assert.Equal(0, r.ReceivedCount);
    }

    [Fact]
    public void TryCopyTo_RefusesIncompleteFrame()
    {
        var r = new FrameReassembler(frameIndex: 6, fragmentCount: 3, maxFragmentSize: 16);
        r.Add(0, Payload(0, 16));
        r.Add(2, Payload(2, 16));

        var dest = new byte[48];
        Assert.False(r.TryCopyTo(dest));
    }

    [Fact]
    public void TryCopyTo_RefusesTooSmallDestination()
    {
        var r = new FrameReassembler(frameIndex: 8, fragmentCount: 2, maxFragmentSize: 16);
        r.Add(0, Payload(0, 16));
        r.Add(1, Payload(1, 16));

        Assert.False(r.TryCopyTo(new byte[31]));
        Assert.True(r.TryCopyTo(new byte[32]));
    }

    [Fact]
        public void Missing_ReportsIndicesInOrder()
        {
            var r = new FrameReassembler(frameIndex: 9, fragmentCount: 5, maxFragmentSize: 8);
            r.Add(0, Payload(0, 8));
            r.Add(2, Payload(2, 8));
            r.Add(4, Payload(4, 8));

            Assert.Equal(new[] { 1, 3 }, r.Missing());
        }

    [Fact]
    public void Missing_IsEmptyWhenComplete()
    {
        var r = new FrameReassembler(frameIndex: 11, fragmentCount: 2, maxFragmentSize: 8);
        r.Add(0, Payload(0, 8));
        r.Add(1, Payload(1, 8));
        Assert.Empty(r.Missing());
    }

    [Fact]
    public void GetFragment_ReturnsStoredPayloadOnly()
    {
        var r = new FrameReassembler(frameIndex: 12, fragmentCount: 2, maxFragmentSize: 8);
        Assert.Null(r.GetFragment(0));
        r.Add(0, Payload(7, 8));
        var got = r.GetFragment(0);
        Assert.NotNull(got);
        Assert.Equal(Payload(7, 8), got!.Value.ToArray());
        Assert.Null(r.GetFragment(1));
        Assert.Null(r.GetFragment(2)); // out of range
    }

    [Fact]
    public void RealisticFrame_2976Fragments()
    {
        // The 3 Gbps stretch profile: 2976 fragments per frame.
        const int count = 2976;
        var r = new FrameReassembler(frameIndex: 100, fragmentCount: count, maxFragmentSize: 1400);

        // Deliver in reverse to force the worst case for frontier tracking.
        for (var i = count - 1; i >= 0; i--) Assert.True(r.Add((ushort)i, Payload(i, i == count - 1 ? 700 : 1400)));

        Assert.True(r.IsComplete);
        Assert.Equal(count, r.Frontier);
        Assert.Empty(r.Missing());
    }
}