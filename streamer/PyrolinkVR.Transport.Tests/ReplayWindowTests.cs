using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class ReplayWindowTests
{
    [Fact]
    public void AcceptsInOrderSequence()
    {
        var window = new ReplayWindow();
        for (uint i = 0; i < 100; i++) Assert.True(window.TryAccept(i));
        Assert.Equal(99u, window.Highest);
        Assert.Equal(100, window.Accepted);
        Assert.Equal(0, window.Rejected);
    }

    [Fact]
    public void RejectsExactDuplicates()
    {
        var window = new ReplayWindow();
        Assert.True(window.TryAccept(10));
        Assert.False(window.TryAccept(10));
        Assert.Equal(1, window.Rejected);
    }

    [Fact]
    public void AcceptsReorderedWithinWindow()
    {
        var window = new ReplayWindow();
        Assert.True(window.TryAccept(5));
        // 3 and 4 arrive late, after 5. Both are fresh.
        Assert.True(window.TryAccept(3));
        Assert.True(window.TryAccept(4));
        // But not twice.
        Assert.False(window.TryAccept(3));
    }

    [Fact]
    public void RejectsBehindTheWindow()
    {
        var window = new ReplayWindow(sizeBits: 64);
        Assert.True(window.TryAccept(0));
        Assert.True(window.TryAccept(1000)); // jumps far ahead, clears the window
            // 999 is only 1 behind 1000, so it is inside a 64-bit window and fresh.
            Assert.True(window.TryAccept(999));
            // 937 is 63 behind and still inside; 936 is 64 behind and out.
            Assert.True(window.TryAccept(937));
            Assert.False(window.TryAccept(936));
        }

    [Fact]
    public void HandlesSequenceWraparound()
    {
        var window = new ReplayWindow();
            var last = uint.MaxValue;

            Assert.True(window.TryAccept(last - 1));   // 4294967294
            Assert.Equal(last - 1, window.Highest);

            Assert.True(window.TryAccept(last));       // 4294967295
            Assert.Equal(last, window.Highest);

            Assert.True(window.TryAccept(0));          // wraps
            Assert.Equal(0u, window.Highest);

            Assert.True(window.TryAccept(1));
            Assert.Equal(1u, window.Highest);

            // Pre-wrap sequences just behind 1 are still in the window and are
            // recognised as duplicates.
            Assert.False(window.TryAccept(last));
            Assert.False(window.TryAccept(0));

            // A fresh pre-wrap value that was never accepted is still accepted.
            Assert.True(window.TryAccept(last - 100));
        }

    [Fact]
    public void LargeJumpClearsWindow()
    {
        var window = new ReplayWindow(sizeBits: 128);
        for (uint i = 0; i < 10; i++) Assert.True(window.TryAccept(i));
        Assert.True(window.TryAccept(10_000));
        // Everything before the jump is now out of the window.
        Assert.False(window.TryAccept(9));
        Assert.False(window.TryAccept(0));
    }

    [Fact]
    public void WindowMustBeMultipleOf64()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReplayWindow(100));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReplayWindow(0));
        _ = new ReplayWindow(64);
        _ = new ReplayWindow(4096);
    }

    [Fact]
    public void DefaultWindow_Covers268kDatagramsPerSecondForLongEnough()
    {
        // At 267,857 datagrams/s, 4096 bits of window is ~15 ms of traffic.
        var windowBytes = ReplayWindow.DefaultSizeBits / 8;
        Assert.Equal(512, windowBytes);
        var msCovered = ReplayWindow.DefaultSizeBits / 267_857.0 * 1000;
        Assert.True(msCovered > 10, $"window covers only {msCovered:F1} ms of traffic");
    }

    [Fact]
    public void BitmapDoesNotCorruptUnderHeavyReordering()
    {
        // Off-by-one errors in the bitmap shift are easy to miss; verify a
        // reordered burst is accepted exactly once each.
        var window = new ReplayWindow(sizeBits: 256);
        var order = new uint[] { 100, 98, 99, 95, 97, 96, 101, 90, 89, 94, 93, 92, 91 };
        foreach (var s in order) Assert.True(window.TryAccept(s), $"sequence {s} should be accepted");
        foreach (var s in order) Assert.False(window.TryAccept(s), $"sequence {s} should be rejected on replay");
        Assert.Equal(order.Length, window.Accepted);
        Assert.Equal(order.Length, window.Rejected);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(127)]
        public void ShiftAtVariousDistances_PreservesAcceptedBitsOnly(int advance)
    {
            // Property under test: after advancing by `advance`, a sequence that was
            // (a) accepted originally and (b) still inside the window must be seen as
            // a duplicate; a sequence that was NOT accepted and is still inside the
            // window must be accepted as fresh.
            //
            // Sequences pushed out of the window are indistinguishable from
            // duplicates (both are rejected), so they are excluded from the check —
            // that is by design, not an oversight.
            const int size = 256;
            var window = new ReplayWindow(sizeBits: size);

            // Fill every even sequence, leaving the odds unseen.
            var highest = (uint)(size - 1);
            for (uint i = 0; i <= highest; i += 2) Assert.True(window.TryAccept(i));

            var newHighest = highest + (uint)advance;
            Assert.True(window.TryAccept(newHighest));

            for (var d = 0; d < size; d++)
            {
                var seq = (uint)(highest - (uint)d);
                var offsetNow = d + advance;
                if (offsetNow >= size) continue;      // out of window: indistinguishable
                if (seq == newHighest) continue;      // that is the new highest itself

                var wasAccepted = seq % 2 == 0;
                var acceptedNow = window.TryAccept(seq);

                if (wasAccepted)
                {
                    Assert.False(acceptedNow, $"seq {seq} was already accepted and is still in-window; it must be a duplicate");
                }
                else
                {
                    Assert.True(acceptedNow, $"seq {seq} was never seen and is still in-window; it must be accepted");
                }
            }
        }
}