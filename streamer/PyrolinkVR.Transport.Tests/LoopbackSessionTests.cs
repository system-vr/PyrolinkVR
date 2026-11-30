using PyrolinkVR.Protocol;
using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class LinkSimulatorTests
{
    private static List<int> Sequence(int count) => [.. Enumerable.Range(0, count)];

    [Fact]
    public void CleanLink_deliversEverythingInOrder()
    {
        var link = LinkSimulator.WithSeed(7);
        var delivered = link.Transmit(Sequence(1000));

        Assert.Equal(1000, delivered.Count);
        Assert.Equal(Sequence(1000), delivered);
    }

    [Fact]
    public void SameSeed_replaysIdentically()
    {
        // Repeatability is the entire reason this simulator exists. A test that
        // varies run to run is worse than no test.
        static List<int> Run(int seed)
            => [.. LinkSimulator.WithSeed(seed, loss: 0.2, maxReorder: 8, burst: 3).Transmit(Sequence(500))];

        var first = Run(12345);
        var second = Run(12345);
        Assert.Equal(first, second);
    }

    [Fact]
    public void DifferentSeeds_diverge()
    {
        var a = LinkSimulator.WithSeed(1, loss: 0.3).Transmit(Sequence(400));
        var b = LinkSimulator.WithSeed(2, loss: 0.3).Transmit(Sequence(400));
        Assert.NotEqual(a, b);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.1)]
    [InlineData(0.3)]
    public void Loss_isWithinStatisticalBounds(double probability)
    {
        const int count = 20_000;
        var delivered = LinkSimulator.WithSeed(99, loss: probability).Transmit(Sequence(count));

        var observed = 1.0 - (double)delivered.Count / count;
                // Binomial standard error at n=20000 is at most 0.0036 (at p=0.5); allow a
                // generous 5 sigma so the test is not flaky on a bad seed, but still tight
                // enough to catch a probability that is wired to the wrong thing.
                var standardError = Math.Sqrt(Math.Max(probability * (1 - probability), 1e-9) / count);
                var tolerance = Math.Max(0.005, 5 * standardError);
                Assert.InRange(observed, Math.Max(0, probability - tolerance), Math.Min(1, probability + tolerance));
    }

    [Fact]
    public void BurstLoss_producesContiguousRuns()
    {
        // The point of burst loss is correlated failure: a run of consecutive
        // datagrams vanishes, which single-loss XOR parity cannot repair.
        const int count = 5000;
        var delivered = LinkSimulator.WithSeed(42, loss: 0.05, burst: 6).Transmit(Sequence(count));

        var received = delivered.ToHashSet();
        var longestRun = 0;
        var current = 0;
        for (var i = 0; i < count; i++)
        {
            if (received.Contains(i))
            {
                current = 0;
            }
            else
            {
                current++;
                longestRun = Math.Max(longestRun, current);
            }
        }

        Assert.True(longestRun > 1, $"burst loss produced no contiguous run (longest {longestRun})");
    }

    [Fact]
    public void Reorder_producesOutOfOrderDelivery()
    {
        var delivered = LinkSimulator.WithSeed(5, maxReorder: 12).Transmit(Sequence(300));

        var reordered = 0;
        for (var i = 1; i < delivered.Count; i++)
        {
            if (delivered[i] < delivered[i - 1]) reordered++;
        }

        Assert.True(reordered > 0, "maxReorder produced no reordering");
    }

    [Fact]
    public void Duplicates_areInsertedAdjacentToOriginal()
    {
        var delivered = LinkSimulator.WithSeed(11, duplicate: 0.5).Transmit(Sequence(400));

        Assert.True(delivered.Count > 400, "duplicate probability produced no duplicates");

        // A duplicate delivered back-to-back is the hardest ordering for the
        // replay window, and it is what a real duplicated UDP datagram looks like.
        var adjacent = 0;
        for (var i = 1; i < delivered.Count; i++)
        {
            if (delivered[i] == delivered[i - 1]) adjacent++;
        }
        Assert.True(adjacent > 0, "no duplicate was delivered adjacent to its original");
    }

    [Fact]
    public void EmptyInput_returnsEmpty()
    {
        Assert.Empty(LinkSimulator.WithSeed(1).Transmit(Array.Empty<int>()));
    }
}

public class LoopbackSessionTests
{
    private const uint SessionId = 0xABCD1234;

    private static byte[] Pattern(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++) data[i] = (byte)((i * 37) ^ (i >> 3));
        return data;
    }

    [Fact]
    public void CleanLoopback_roundTripsAView()
    {
        using var session = LoopbackSession.Create(SessionId);
        var view = Pattern(120_000);

        var received = session.SendAndReceiveView(view, Channel.Video, frameIndex: 77, viewIndex: 2);

        Assert.NotNull(received);
        Assert.Equal(view, received.Value.Data);
        Assert.Equal(2, (int)received.Value.ViewIndex);
        Assert.Equal(77u, received.Value.FrameIndex);
        Assert.Equal(86, received.Value.Wire.Datagrams); // ceil(120000/1400)
        Assert.Equal(86, received.Value.Wire.Delivered);
    }

    [Fact]
    public void CleanLoopback_wireBytesExceedPayloadOnlyByHeaders()
    {
        using var session = LoopbackSession.Create(SessionId);
        var view = Pattern(1400 * 10);

        var result = session.SendView(view, Channel.Video, 1, 0);

        // 10 full datagrams: each is 20 header + 1400 payload + 16 tag.
        Assert.Equal(10, result.Datagrams);
        Assert.Equal(10 * 1436, result.WireBytes);
        Assert.Equal(10, result.Delivered);
    }

    [Fact]
    public void LossyLoopback_reportsOnlySurvivorsAndDoesNotThrow()
    {
        // The harness's job is to make loss testable without a network. Losing
        // fragments must be survivable at the transport layer: the caller sees a
        // count, not an exception.
        using var session = LoopbackSession.Create(
            SessionId,
            LinkSimulator.WithSeed(1234, loss: 0.10));

        var view = Pattern(1400 * 50);
        var result = session.SendView(view, Channel.Video, 1, 0);

        Assert.Equal(50, result.Datagrams);
        Assert.InRange(result.Delivered, 1, 49);
    }

    [Fact]
    public void ReorderingLoopback_stillDeliversEveryFragment()
    {
        // Reorder must never be mistaken for loss: with no loss at all, every
        // fragment arrives even when they arrive out of order.
        using var session = LoopbackSession.Create(
            SessionId,
            LinkSimulator.WithSeed(77, maxReorder: 16));

        var view = Pattern(1400 * 20);
        var assembler = new MultiViewFrameAssembler(3, session.PayloadSize);
        var received = session.SendAndReceiveView(view, Channel.Video, 3, 0, assembler);

        // maxReorder can delay a fragment past its successor but not lose it, so
        // the frame must reassemble exactly.
        Assert.NotNull(received);
        Assert.Equal(view, received.Value.Data);
    }

    [Fact]
    public void DuplicatingLoopback_rejectsReplaysButDeliversFrame()
    {
        using var session = LoopbackSession.Create(
            SessionId,
            LinkSimulator.WithSeed(3, duplicate: 0.5));

        var view = Pattern(1400 * 12);
        var received = session.SendAndReceiveView(view, Channel.Video, 9, 1);

        Assert.NotNull(received);
        Assert.Equal(view, received.Value.Data);
        // Duplicates were offered but rejected as replays; delivery count is
        // the number accepted, so it equals the fragment count, not the double.
        Assert.Equal(12, received.Value.Wire.Delivered);
    }

    [Fact]
    public void ControlMessages_roundTripWithoutFragmentation()
    {
        using var session = LoopbackSession.Create(SessionId);

        var result = session.SendMessage("input snapshot"u8, Channel.Control, frameIndex: 5);

        Assert.Equal(1, result.Datagrams);
        Assert.Equal(1, result.Delivered);
        // Length-exact: 20 header + 14 payload + 16 tag.
        Assert.Equal(50, result.WireBytes);
    }

    [Fact]
    public void FourViewsPerFrame_allReassembleIndependently()
    {
        // Foveated streaming codes four views per frame; verify end to end.
        using var session = LoopbackSession.Create(SessionId);
        var assembler = new MultiViewFrameAssembler(4, session.PayloadSize);
        var views = new[] { Pattern(70_000), Pattern(56_000), Pattern(9_000), Pattern(9_000) };

        for (var i = 0; i < 4; i++)
        {
            var received = session.SendAndReceiveView(views[i], Channel.Video, 4, (byte)i, assembler);
            Assert.NotNull(received);
            Assert.Equal(views[i], received.Value.Data);
        }

        Assert.True(assembler.AllSeenViewsComplete);
    }

    [Fact]
    public void Dispose_isIdempotentAndStopsSending()
    {
        var session = LoopbackSession.Create(SessionId);
        session.Dispose();
        session.Dispose();
        Assert.Throws<ObjectDisposedException>(() => session.SendView(Pattern(10), Channel.Video, 0, 0));
    }
}