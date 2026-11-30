using PyrolinkVR.Transport;
using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class ReliableSendWindowTests
{
    [Fact]
    public void Enqueue_assignsAscendingOrdinals()
    {
        var window = new ReliableSendWindow();
        Assert.Equal(0u, window.Enqueue([1]));
        Assert.Equal(1u, window.Enqueue([2]));
        Assert.Equal(2u, window.Enqueue([3]));
    }

    [Fact]
    public void GetTransmits_sendsNeverSent_first()
    {
        var window = new ReliableSendWindow();
        window.Enqueue([1]);
        window.Enqueue([2]);

        var transmits = window.GetTransmits(nowTick: 100, rttTicks: 10);

        Assert.Equal(2, transmits.Count);
        Assert.Equal(0u, transmits[0].Ordinal);
        Assert.Equal(1u, transmits[1].Ordinal);
    }

    [Fact]
    public void GetTransmits_waitsOneRtt_beforeRetransmit()
    {
        var window = new ReliableSendWindow();
        window.Enqueue([1]);

        Assert.Single(window.GetTransmits(100, rttTicks: 10));
        // Within one RTT of the send: nothing to do.
        Assert.Empty(window.GetTransmits(105, rttTicks: 10));
        // Past one RTT: retransmit.
        var retransmit = window.GetTransmits(111, rttTicks: 10);
        Assert.Single(retransmit);
        Assert.Equal(0u, retransmit[0].Ordinal);
    }

    [Fact]
    public void GetTransmits_eachMessageOncePerCall()
    {
        var window = new ReliableSendWindow();
        window.Enqueue([1]);

            // Sent at tick 100; nothing due again within one RTT.
            Assert.Single(window.GetTransmits(100, rttTicks: 10));
            Assert.Empty(window.GetTransmits(100, rttTicks: 10));
            // Past the RTT it becomes due again.
            Assert.Single(window.GetTransmits(111, rttTicks: 10));
        }

    [Fact]
    public void OnCumulativeAck_dropsAckedMessages()
    {
        var window = new ReliableSendWindow();
        for (var i = 0; i < 5; i++) window.Enqueue([(byte)i]);

        window.OnCumulativeAck(3);

        Assert.Equal(2, window.PendingCount);
        Assert.False(window.IsPending(0));
        Assert.False(window.IsPending(2));
        Assert.True(window.IsPending(3));
        Assert.True(window.IsPending(4));
    }

    [Fact]
    public void OnCumulativeAck_isIdempotent()
    {
        var window = new ReliableSendWindow();
        for (var i = 0; i < 3; i++) window.Enqueue([(byte)i]);

        // Ack 2 releases ordinals 0 and 1; ordinal 2 is still pending.
        window.OnCumulativeAck(2);
                Assert.Equal(1, window.PendingCount);
                // Re-acking the same ordinal changes nothing.
                window.OnCumulativeAck(2);
                Assert.Equal(1, window.PendingCount);
            }

    [Fact]
    public void Window_throwsWhenStalled()
    {
        var window = new ReliableSendWindow(maxPending: 4);
        for (var i = 0; i < 4; i++) window.Enqueue([(byte)i]);

        Assert.True(window.IsStalled);
        Assert.Throws<InvalidOperationException>(() => window.Enqueue([99]));
    }

    [Fact]
    public void Window_recoversAfterAck()
    {
        var window = new ReliableSendWindow(maxPending: 2);
        window.Enqueue([1]);
        window.Enqueue([2]);
        Assert.True(window.IsStalled);

        window.OnCumulativeAck(1);
        Assert.False(window.IsStalled);
        Assert.Equal(2u, window.Enqueue([3]));
    }

    [Fact]
    public void Constructor_rejectsNonPositive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReliableSendWindow(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReliableSendWindow(-1));
    }
}

public class ReliableReceiveWindowTests
{
    [Fact]
    public void TryAccept_deliversInOrder()
    {
        var window = new ReliableReceiveWindow();

        Assert.True(window.TryAccept(0, [1], out var p0));
        Assert.Equal([1], p0);
        Assert.True(window.TryAccept(1, [2], out var p1));
        Assert.Equal([2], p1);
        Assert.Equal(2u, window.Expected);
    }

    [Fact]
    public void TryAccept_discardsDuplicatesBelowExpected()
    {
        var window = new ReliableReceiveWindow();
        Assert.True(window.TryAccept(0, [1], out _));

        Assert.False(window.TryAccept(0, [1], out var dup));
        Assert.Empty(dup);
    }

    [Fact]
    public void TryAccept_discardsDuplicatesAlreadyHeld()
    {
        var window = new ReliableReceiveWindow();

        // 1 arrives before 0: held.
        Assert.False(window.TryAccept(1, [2], out _));
        // Same ordinal again: duplicate, discarded.
        Assert.False(window.TryAccept(1, [2], out _));
        Assert.Equal(1, window.HeldCount);
    }

    [Fact]
    public void TryAccept_holdsFuture_thenReleases()
    {
        var window = new ReliableReceiveWindow();

        Assert.False(window.TryAccept(2, [3], out _));
        Assert.False(window.TryAccept(1, [2], out _));
                Assert.Equal(2, window.HeldCount);

        Assert.True(window.TryAccept(0, [1], out var p0));
        Assert.Equal([1], p0);

        // Drain the held messages in order.
        Assert.True(window.TryReleaseNext(out var o1, out var p1));
        Assert.Equal(1u, o1);
        Assert.Equal([2], p1);
        Assert.True(window.TryReleaseNext(out var o2, out var p2));
        Assert.Equal(2u, o2);
        Assert.Equal([3], p2);
        Assert.False(window.TryReleaseNext(out _, out _));
    }

    [Fact]
    public void Missing_reportsGaps()
    {
        var window = new ReliableReceiveWindow();
        Assert.True(window.TryAccept(0, [1], out _));
                // 3 arrives with a gap (1, 2 missing): held, not delivered.
                Assert.False(window.TryAccept(3, [4], out _));

        var missing = window.Missing(highestKnown: 4);
        Assert.Equal([1u, 2u], missing);
    }

    [Fact]
    public void Missing_emptyWhenContiguous()
    {
        var window = new ReliableReceiveWindow();
        for (uint i = 0; i < 4; i++) window.TryAccept(i, [(byte)i], out _);

        Assert.Empty(window.Missing(highestKnown: 4));
    }

    [Fact]
    public void FullBuffer_skipsOldestGap_insteadOfDeadlock()
    {
        var window = new ReliableReceiveWindow(maxHeld: 3);

        // Ordinal 0 is lost. 1..4 arrive: 1,2,3 fill the buffer; 4 forces a skip
                // of the oldest held (1), so expected jumps to 2.
                for (uint i = 1; i <= 4; i++) window.TryAccept(i, [(byte)i], out _);

                Assert.Equal(2u, window.Expected);

        // 1 is below expected: a duplicate now, not deliverable.
        Assert.False(window.TryAccept(1, [1], out _));

        // 2 and 3 release in order.
        Assert.True(window.TryReleaseNext(out var o, out _));
        Assert.Equal(2u, o);
        Assert.True(window.TryReleaseNext(out o, out _));
        Assert.Equal(3u, o);
        Assert.True(window.TryReleaseNext(out o, out _));
        Assert.Equal(4u, o);
    }

    [Fact]
    public void Constructor_rejectsNonPositive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReliableReceiveWindow(0));
    }
}

public class LatestWinsMailboxTests
{
    [Fact]
    public void Publish_storesLatest()
    {
        var mailbox = new LatestWinsMailbox();

        Assert.Equal(0, mailbox.Publish(10, [1]));
        Assert.True(mailbox.TryTakeLatest(out var payload, out var ordinal));
        Assert.Equal(10u, ordinal);
        Assert.Equal([1], payload);
        Assert.False(mailbox.TryTakeLatest(out _, out _));
    }

    [Fact]
    public void Publish_supersedesOlder()
    {
        var mailbox = new LatestWinsMailbox();
        mailbox.Publish(10, [1]);

        Assert.Equal(1, mailbox.Publish(11, [2]));
        Assert.True(mailbox.TryTakeLatest(out var payload, out _));
        Assert.Equal([2], payload);
    }

    [Fact]
    public void Publish_discardsStaleFromReorder()
    {
        var mailbox = new LatestWinsMailbox();
        mailbox.Publish(11, [2]);

        // 10 arrives after 11 — reordered link. Discarded, no backlog signal.
        Assert.Equal(0, mailbox.Publish(10, [1]));
        Assert.True(mailbox.TryTakeLatest(out var payload, out var ordinal));
        Assert.Equal(11u, ordinal);
        Assert.Equal([2], payload);
    }

    [Fact]
    public void Publish_staleDuplicateCountsNothing()
    {
        var mailbox = new LatestWinsMailbox();
        mailbox.Publish(5, [1]);

        Assert.Equal(0, mailbox.Publish(5, [1]));
    }

    [Fact]
    public void PublishedCount_tracksAllAccepted()
    {
        var mailbox = new LatestWinsMailbox();
        mailbox.Publish(1, [1]);
        mailbox.Publish(2, [2]);
        mailbox.Publish(1, [1]); // stale

        Assert.Equal(2, mailbox.PublishedCount);
    }

    [Fact]
    public void TryTakeLatest_emptiesMailbox()
    {
        var mailbox = new LatestWinsMailbox();
        mailbox.Publish(1, [1]);

        Assert.True(mailbox.TryTakeLatest(out _, out _));
        Assert.False(mailbox.TryTakeLatest(out _, out _));
        Assert.Equal(0u, mailbox.LatestOrdinal);
    }
}