using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;
using Xunit;

namespace PyrolinkVR.Transport.Tests;

/// <summary>
/// End-to-end reliability over the real loopback: real crypto, real framing, a
/// lossy/reordering/duplicating link, and the channel semantics on top.
///
/// <para>
/// The tests drive the windows the way the real endpoints will. The sender enqueues
/// a message, places the ordinal in <c>DatagramHeader.FrameIndex</c>, and protects
/// under a fresh AEAD sequence each attempt (GCM forbids re-encrypting under a
/// repeated nonce, so a retransmit is a new encryption of the same ordinal). The
/// receiver dedups by ordinal and releases in order, and acks its cumulative
/// <see cref="ReliableReceiveWindow.Expected"/> on every received message — acking
/// only the just-delivered ordinal would starve held-then-released messages and
/// retransmit them forever.
/// </para>
/// </summary>
public class ChannelEndToEndTests
{
    private static byte[] Payload(uint ordinal, int length)
    {
        var payload = new byte[length];
        for (var i = 0; i < length; i++)
        {
            payload[i] = (byte)((ordinal * 31 + i * 7) & 0xFF);
        }
        return payload;
    }

    /// <summary>
    /// One pump round: transmit every due message, feed survivors to the receive
    /// window, ack cumulatively. Returns what the receiver delivered, in order.
    /// </summary>
    private static List<byte[]> Pump(
        LoopbackSession session,
        ReliableSendWindow send,
        ReliableReceiveWindow recv,
        long now,
        long rttTicks)
    {
        var delivered = new List<byte[]>();

        foreach (var (ordinal, payload) in send.GetTransmits(now, rttTicks))
        {
            var received = session.SendAndReceiveMessage(payload, Channel.Control, ordinal);
            if (received is null) continue; // lost; retransmitted after one RTT

            if (recv.TryAccept(ordinal, received, out var deliverable) && deliverable is not null)
            {
                delivered.Add(deliverable);
            }
            while (recv.TryReleaseNext(out _, out var held))
            {
                delivered.Add(held);
            }
            // Cumulative ack on every received message, duplicate or not.
            send.OnCumulativeAck(recv.Expected);
        }

        return delivered;
    }

    private static List<byte[]> RunControlToCompletion(
            LoopbackSession session,
            ReliableSendWindow send,
            ReliableReceiveWindow recv,
            int maxIterations)
    {
        var delivered = new List<byte[]>();
        long now = 0;

        for (var iteration = 0; iteration < maxIterations && send.PendingCount > 0; iteration++)
        {
            delivered.AddRange(Pump(session, send, recv, now, rttTicks: 1));
            now++;
        }

        Assert.True(send.PendingCount == 0,
            $"Control window did not drain in {maxIterations} iterations " +
            $"({send.PendingCount} messages still unacked, {delivered.Count} delivered)");
        return delivered;
    }

    [Fact]
    public void Control_deliversExactlyOnceInOrder_overLossyReorderingDuplicatingLink()
    {
        using var session = LoopbackSession.Create(
            sessionId: 7,
            LinkSimulator.WithSeed(42, loss: 0.10, maxReorder: 4, duplicate: 0.05));

        var messages = new List<byte[]>();
        for (uint i = 0; i < 40; i++)
        {
            messages.Add(Payload(i, 1 + (int)(i % 200)));
        }

        var send = new ReliableSendWindow();
        var recv = new ReliableReceiveWindow();
        foreach (var message in messages)
        {
            send.Enqueue(message);
        }

        var delivered = RunControlToCompletion(session, send, recv, maxIterations: 500);

        // Exactly once, in order, byte-identical.
        Assert.Equal(messages.Count, delivered.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            Assert.True(messages[i].AsSpan().SequenceEqual(delivered[i]),
                $"Delivery {i} differs from the sent message");
        }
    }

    [Fact]
    public void Control_recoversFromBurstLoss()
    {
        using var session = LoopbackSession.Create(
            sessionId: 9,
            // Burst loss: contiguous runs vanish, the way Wi-Fi actually drops.
            LinkSimulator.WithSeed(1234, loss: 0.05, burst: 8));

        var messages = new List<byte[]>();
        for (uint i = 0; i < 30; i++)
        {
            messages.Add(Payload(i, 64));
        }

        var send = new ReliableSendWindow();
        var recv = new ReliableReceiveWindow();
        foreach (var message in messages)
        {
            send.Enqueue(message);
        }

        var delivered = RunControlToCompletion(session, send, recv, maxIterations: 500);

        Assert.Equal(messages.Count, delivered.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            Assert.True(messages[i].AsSpan().SequenceEqual(delivered[i]));
        }
    }

    [Fact]
    public void Control_deadPeerStallsWindow_thenRecoversOnAck()
    {
        using var session = LoopbackSession.Create(
            sessionId: 11,
            LinkSimulator.WithSeed(1, loss: 1.0)); // blackhole: nothing is ever acked

        var send = new ReliableSendWindow(maxPending: 4);
        for (var i = 0; i < 4; i++) send.Enqueue(Payload((uint)i, 16));

        var recv = new ReliableReceiveWindow();
        Pump(session, send, recv, now: 0, rttTicks: 1);

        // The peer has stopped acking: the window is full and refuses new work.
        Assert.True(send.IsStalled);
        Assert.Throws<InvalidOperationException>(() => send.Enqueue([99]));

        // Peer comes back: the ack drains the window and progress resumes.
        send.OnCumulativeAck(4);
        Assert.False(send.IsStalled);
        Assert.Equal(4u, send.Enqueue(Payload(4, 16)));
    }

    [Fact]
    public void Control_nackIdentifiesTheMissingOrdinal()
    {
        using var session = LoopbackSession.Create(sessionId: 13); // clean link

        var send = new ReliableSendWindow();
        var recv = new ReliableReceiveWindow();
        var payloads = new byte[10][];
        for (uint i = 0; i < 10; i++) payloads[i] = Payload(i, 32);

        // Deliver everything except ordinal 4 (simulating its loss), out of order
        // where the window must hold.
        foreach (var i in new uint[] { 0, 1, 2, 3, 5, 6, 7, 8, 9 })
        {
            var received = session.SendAndReceiveMessage(payloads[i], Channel.Control, i);
            Assert.NotNull(received);
            recv.TryAccept(i, received, out _);
        }

        // The NACK body names exactly the gap.
        Assert.Equal(new uint[] { 4 }, recv.Missing(highestKnown: 10));

        // When the missing ordinal arrives, everything held releases in order.
        var received4 = session.SendAndReceiveMessage(payloads[4], Channel.Control, 4);
        Assert.NotNull(received4);
        Assert.True(recv.TryAccept(4, received4, out var deliverable));
        Assert.True(payloads[4].AsSpan().SequenceEqual(deliverable));

        var released = new List<uint>();
        while (recv.TryReleaseNext(out var ordinal, out _))
        {
            released.Add(ordinal);
        }
        Assert.Equal(new uint[] { 5, 6, 7, 8, 9 }, released);
    }

    [Fact]
    public void Tracking_consumerStaysCurrent_overReorderAndDuplication()
    {
        using var session = LoopbackSession.Create(
            sessionId: 15,
            // No loss (the newest frame must always arrive eventually), but heavy
            // reorder and duplication: the mailbox must never regress.
            LinkSimulator.WithSeed(77, maxReorder: 6, duplicate: 0.30));

        var mailbox = new LatestWinsMailbox();
        uint lastTaken = 0;
        var taken = new List<uint>();

        for (uint ordinal = 0; ordinal < 60; ordinal++)
        {
            var payload = Payload(ordinal, 48);
            var received = session.SendAndReceiveMessage(payload, Channel.Tracking, ordinal);
            if (received is null) continue;

            mailbox.Publish(ordinal, received);
            if (mailbox.TryTakeLatest(out var latest, out var latestOrdinal))
            {
                // Latest-wins: what the consumer holds never goes backwards.
                Assert.True(latestOrdinal >= lastTaken,
                    $"Consumer regressed from {lastTaken} to {latestOrdinal}");
                Assert.True(Payload(latestOrdinal, 48).AsSpan().SequenceEqual(latest),
                    "Mailbox payload does not match its ordinal");
                lastTaken = latestOrdinal;
                taken.Add(latestOrdinal);
            }
        }

        // Every ordinal arrived (loss-free link), so the final state is frame 59.
        Assert.Equal(59u, lastTaken);
        Assert.Equal(59u, taken[^1]);
    }

    [Fact]
    public void Tracking_finalStateIsTheNewestDeliveredFrame_underBurstLoss()
    {
        using var session = LoopbackSession.Create(
            sessionId: 17,
            LinkSimulator.WithSeed(2024, loss: 0.15, burst: 4));

        var mailbox = new LatestWinsMailbox();
        uint? highestDelivered = null;
        byte[]? highestPayload = null;

        // The consumer does not drain between frames: it is busy rendering, and
        // only takes the mailbox once at the end.
        for (uint ordinal = 0; ordinal < 50; ordinal++)
        {
            var payload = Payload(ordinal, 96);
            var received = session.SendAndReceiveMessage(payload, Channel.Tracking, ordinal);
            if (received is null) continue;

            mailbox.Publish(ordinal, received);
            if (highestDelivered is null || ordinal > highestDelivered)
            {
                highestDelivered = ordinal;
                highestPayload = received;
            }
        }

        Assert.NotNull(highestDelivered);
        Assert.True(mailbox.TryTakeLatest(out var final, out var finalOrdinal));
        Assert.Equal(highestDelivered.Value, finalOrdinal);
        Assert.True(highestPayload!.AsSpan().SequenceEqual(final),
            "Final mailbox payload is not the newest delivered frame");
    }
}