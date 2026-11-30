using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class MultiViewFrameAssemblerTests
{
    // Wire view indices. The transport layer treats these as opaque bytes; the
    // mapping to focus/peripheral lives in PyrolinkVR.Video, which the transport
    // deliberately does not depend on.
    private const byte PeripheralLeft = 0;
    private const byte PeripheralRight = 1;
    private const byte FocusLeft = 2;
    private const byte FocusRight = 3;

    private static byte[] Payload(int seed, int length = 16)
    {
        var b = new byte[length];
        for (var i = 0; i < length; i++) b[i] = (byte)(seed + i);
        return b;
    }

    [Fact]
    public void FourViews_ReassembleIndependently()
    {
        var a = new MultiViewFrameAssembler(frameIndex: 1, maxFragmentSize: 16);

        // Peripheral views have 2 fragments, focus views have 3 â€” different shapes.
        for (ushort i = 0; i < 2; i++)
        {
            a.Add(PeripheralLeft, 2, i, Payload(i));
            a.Add(PeripheralRight, 2, i, Payload(i + 10));
        }
        for (ushort i = 0; i < 3; i++)
        {
            a.Add(FocusLeft, 3, i, Payload(i + 20));
            a.Add(FocusRight, 3, i, Payload(i + 30));
        }

        Assert.True(a.AllSeenViewsComplete);
                Assert.True(a.AnyViewComplete);
                Assert.Empty(a.IncompleteViews());
                Assert.Equal(3, a.View(FocusLeft)!.FragmentCount);
                Assert.Equal(2, a.View(PeripheralLeft)!.FragmentCount);
    }

    [Fact]
    public void ViewsAreCreatedLazily_SoA_TwoViewFrameCostsTwo()
    {
        var a = new MultiViewFrameAssembler(frameIndex: 2, maxFragmentSize: 16);
        a.Add(FocusLeft, 1, 0, Payload(0));

        Assert.NotNull(a.View(FocusLeft));
        Assert.Null(a.View(FocusRight));
        Assert.Null(a.View(PeripheralLeft));
    }

    [Fact]
    public void IncompleteView_DoesNotBlockACompleteOne()
    {
        // This is the property decode-while-streaming depends on: the focus view
        // must not wait for a peripheral view that is still arriving.
        var a = new MultiViewFrameAssembler(frameIndex: 3, maxFragmentSize: 16);
        a.Add(FocusLeft, 2, 0, Payload(0));
        a.Add(FocusLeft, 2, 1, Payload(1));   // focus complete
        a.Add(PeripheralLeft, 4, 0, Payload(2)); // peripheral incomplete

        Assert.True(a.View(FocusLeft)!.IsComplete);
        Assert.False(a.View(PeripheralLeft)!.IsComplete);
        Assert.True(a.AnyViewComplete);
        Assert.False(a.AllSeenViewsComplete);
        Assert.Equal(new[] { (int)PeripheralLeft }, a.IncompleteViews().ToArray());
    }

    [Fact]
    public void IncompleteViews_ExcludesViewsThatNeverArrived()
    {
        // A view that never arrived is a connection problem, not a loss problem;
        // lumping them together would make the repair logic send pointless parity.
        var a = new MultiViewFrameAssembler(frameIndex: 4, maxFragmentSize: 16);
        a.Add(FocusLeft, 2, 0, Payload(0));

        Assert.Equal(new[] { (int)FocusLeft }, a.IncompleteViews().ToArray());
    }

    [Fact]
    public void ConflictingFragmentCount_IsRejected()
    {
        // Sender and receiver disagreeing about a view's shape must drop rather than
        // guess: a wrong reassembly decodes to garbage.
        var a = new MultiViewFrameAssembler(frameIndex: 5, maxFragmentSize: 16);
        Assert.True(a.Add(FocusLeft, 3, 0, Payload(0)));
        Assert.False(a.Add(FocusLeft, 4, 1, Payload(1)));
        Assert.Equal(1, a.View(FocusLeft)!.ReceivedCount);
    }

    [Fact]
    public void OutOfRangeViewIndex_IsRejected()
    {
        var a = new MultiViewFrameAssembler(frameIndex: 6, maxFragmentSize: 16, viewCount: 4);
        Assert.False(a.Add(4, 1, 0, Payload(0)));
        Assert.False(a.Add(255, 1, 0, Payload(0)));
    }

    [Fact]
    public void ZeroFragmentCount_IsRejected()
    {
        var a = new MultiViewFrameAssembler(frameIndex: 7, maxFragmentSize: 16);
        Assert.False(a.Add(0, 0, 0, Payload(0)));
    }

    [Fact]
    public void FragmentIndexBeyondCount_IsRejected()
    {
        var a = new MultiViewFrameAssembler(frameIndex: 8, maxFragmentSize: 16);
        Assert.False(a.Add(0, 2, 2, Payload(0)));
        Assert.False(a.Add(0, 2, 99, Payload(0)));
    }

    [Fact]
    public void TotalAndPerViewBytes_AreTracked()
    {
        var a = new MultiViewFrameAssembler(frameIndex: 9, maxFragmentSize: 32);
        a.Add(FocusLeft, 2, 0, Payload(0, 20));
        a.Add(PeripheralLeft, 2, 0, Payload(0, 10));

        Assert.Equal(20, a.BytesReceived(FocusLeft));
        Assert.Equal(10, a.BytesReceived(PeripheralLeft));
        Assert.Equal(0, a.BytesReceived(FocusRight));
        Assert.Equal(30, a.TotalBytesReceived);
    }

    [Fact]
    public void FreshAssembler_ReportsNothingComplete()
    {
        var a = new MultiViewFrameAssembler(frameIndex: 10, maxFragmentSize: 16);
        Assert.False(a.AnyViewComplete);
        Assert.False(a.AllSeenViewsComplete);
        Assert.Empty(a.IncompleteViews());
        Assert.Equal(0, a.TotalBytesReceived);
    }

    [Fact]
    public void DuplicateFragments_AreIgnored()
    {
        var a = new MultiViewFrameAssembler(frameIndex: 11, maxFragmentSize: 16);
        Assert.True(a.Add(FocusRight, 2, 0, Payload(0)));
        Assert.False(a.Add(FocusRight, 2, 0, Payload(0)));
        Assert.Equal(1, a.View(FocusRight)!.ReceivedCount);
    }

    [Fact]
    public void ViewAccessor_HandlesOutOfRange()
    {
        var a = new MultiViewFrameAssembler(frameIndex: 12, maxFragmentSize: 16);
        Assert.Null(a.View(-1));
        Assert.Null(a.View(4));
    }
}