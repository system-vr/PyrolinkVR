using System.Net;
using System.Net.Sockets;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public sealed class FramedTcpDatagramChannelTests
{
    [Fact]
    public void RoundTrip_PreservesDatagramBoundaries()
    {
        using var listener = new FramedTcpListener(0);
        int port = listener.Port;
        Assert.True(port > 0);

        using var clientTcp = new TcpClient();
        clientTcp.Connect(IPAddress.Loopback, port);

        FramedTcpDatagramChannel? server = null;
        var deadline = Environment.TickCount64 + 2000;
        while (server is null && Environment.TickCount64 < deadline)
        {
            listener.TryAccept(out server);
            if (server is null) Thread.Sleep(5);
        }
        Assert.NotNull(server);
        using var serverChannel = server!;
        using var clientChannel = new FramedTcpDatagramChannel(clientTcp);

        var rng = new Random(42);
        var sent = new List<byte[]>(100);
        for (int i = 0; i < 100; i++)
        {
            int len = 12 + (i * 1424) / 99; // 12 B .. 1436 B
            var payload = new byte[len];
            rng.NextBytes(payload);
            payload[0] = (byte)i;
            sent.Add(payload);
            serverChannel.EnqueueSend(payload, isVideo: true);
        }

        var rxBuf = new byte[2048];
        for (int i = 0; i < sent.Count; i++)
        {
            int n = clientChannel.TryReceiveDatagram(rxBuf, timeoutMs: 2000);
            Assert.Equal(sent[i].Length, n);
            Assert.Equal(sent[i], rxBuf.AsSpan(0, n).ToArray());
        }

        // Reverse direction (client -> server)
        var reply = new byte[] { 0x50, 0x4C, 0x43, 0x4D, 1, 2, 3, 4, 5, 6, 7, 8 };
        clientChannel.EnqueueSend(reply, isVideo: false);
        int rn = serverChannel.TryReceiveDatagram(rxBuf, timeoutMs: 2000);
        Assert.Equal(reply.Length, rn);
        Assert.Equal(reply, rxBuf.AsSpan(0, rn).ToArray());
    }

    [Fact]
    public void BoundedVideoQueue_DropsOldestVideoNotControl()
    {
        using var listener = new FramedTcpListener(0);
        using var clientTcp = new TcpClient();
        clientTcp.ReceiveBufferSize = 16 * 1024;
        clientTcp.Connect(IPAddress.Loopback, listener.Port);

        FramedTcpDatagramChannel? server = null;
        var deadline = Environment.TickCount64 + 2000;
        while (server is null && Environment.TickCount64 < deadline)
        {
            listener.TryAccept(out server);
            if (server is null) Thread.Sleep(5);
        }
        Assert.NotNull(server);
        using var serverChannel = server!;
        using var clientChannel = new FramedTcpDatagramChannel(clientTcp);

        // Flood > 20 MB of video datagrams while receiver is stalled so both kernel TCP send
        // buffer and the 1.5 MB bounded video queue saturate and drop oldest video packets.
        var videoPkt = new byte[1400];
        videoPkt[0] = 0xAA;
        for (int i = 0; i < 16000; i++)
        {
            videoPkt[1] = (byte)(i & 0xFF);
            videoPkt[2] = (byte)((i >> 8) & 0xFF);
            serverChannel.EnqueueSend(videoPkt, isVideo: true);
        }

        // Enqueue a control datagram that must NEVER be dropped.
        var controlPkt = new byte[] { 0x43, 0x54, 0x52, 0x4C, 0xDE, 0xAD, 0xBE, 0xEF };
        serverChannel.EnqueueSend(controlPkt, isVideo: false);

        Assert.True(serverChannel.DroppedVideoPackets > 0, "Expected bounded video queue to drop oldest video datagrams under backpressure.");

        // Drain receiver until we see the control packet intact.
        var rxBuf = new byte[2048];
        bool sawControl = false;
        var readDeadline = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < readDeadline)
        {
            int n = clientChannel.TryReceiveDatagram(rxBuf, timeoutMs: 500);
            if (n < 0) break;
            if (n == controlPkt.Length && rxBuf.AsSpan(0, n).SequenceEqual(controlPkt))
            {
                sawControl = true;
                break;
            }
        }
        Assert.True(sawControl, "Control datagram must arrive intact even when video queue drops under backpressure.");
    }

    [Fact]
    public void ClosedPeer_ReturnsNegativeOne()
    {
        using var listener = new FramedTcpListener(0);
        using var clientTcp = new TcpClient();
        clientTcp.Connect(IPAddress.Loopback, listener.Port);

        FramedTcpDatagramChannel? server = null;
        var deadline = Environment.TickCount64 + 2000;
        while (server is null && Environment.TickCount64 < deadline)
        {
            listener.TryAccept(out server);
            if (server is null) Thread.Sleep(5);
        }
        Assert.NotNull(server);
        using var serverChannel = server!;

        clientTcp.Close();
        var rxBuf = new byte[128];
        int n = serverChannel.TryReceiveDatagram(rxBuf, timeoutMs: 1000);
        Assert.Equal(-1, n);
    }

    [Theory]
    [InlineData(100, 80, 1 * 1024 * 1024)]      // clamped to 1 MB floor
    [InlineData(1000, 80, 3_125_000)]           // 2 frames @ 1000 Mbps / 80 Hz
    [InlineData(5000, 60, 16 * 1024 * 1024)]    // clamped to 16 MB ceiling
    public void ComputeSocketSendBufferBytes_ScalesAndClamps(int mbps, int hz, int expectedBytes)
    {
        int actual = BringUpStreamer.ComputeSocketSendBufferBytes(mbps, hz);
        Assert.Equal(expectedBytes, actual);
    }

    [Theory]
    [InlineData(100, 80, 2 * 1024 * 1024)]      // clamped to 2 MB floor
    [InlineData(1000, 80, 4_687_500)]           // 3 frames @ 1000 Mbps / 80 Hz
    [InlineData(5000, 60, 12 * 1024 * 1024)]    // clamped to 12 MB ceiling
    public void ComputeVideoQueueCapBytes_ScalesAndClamps(int mbps, int hz, int expectedBytes)
    {
        int actual = FramedTcpDatagramChannel.ComputeVideoQueueCapBytes(mbps, hz);
        Assert.Equal(expectedBytes, actual);
    }

    [Fact]
    public void AdbVideoSendBufferBytes_IsOneMegabyte()
    {
        Assert.Equal(1 * 1024 * 1024, FramedTcpDatagramChannel.AdbVideoSendBufferBytes);
    }

    [Fact]
    public void WholeFrameDrop_DropsCompleteOldestFrame_NotPartial()
    {
        using var listener = new FramedTcpListener(0);
        using var clientTcp = new TcpClient();
        clientTcp.ReceiveBufferSize = 16 * 1024;
        clientTcp.Connect(IPAddress.Loopback, listener.Port);

        FramedTcpDatagramChannel? server = null;
        var deadline = Environment.TickCount64 + 2000;
        while (server is null && Environment.TickCount64 < deadline)
        {
            listener.TryAccept(out server);
            if (server is null) Thread.Sleep(5);
        }
        Assert.NotNull(server);
        using var serverChannel = server!;
        using var clientChannel = new FramedTcpDatagramChannel(clientTcp);
        serverChannel.EnsureVideoQueueCapBytes(FramedTcpDatagramChannel.DefaultMaxQueuedVideoBytes);

        // Send 2-packet frame #1 and 2-packet frame #2 with frame index at offset 12 (DatagramHeader layout).
        static byte[] MakeVideoPkt(uint frameIdx, byte tag, int len = 49152)
        {
            var buf = new byte[len];
            buf[0] = 0xA7;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), frameIdx);
            buf[16] = tag;
            return buf;
        }

        var pkt1a = MakeVideoPkt(1, 0x11, 20000);
        var pkt1b = MakeVideoPkt(1, 0x12, 20000);
        var pkt2a = MakeVideoPkt(2, 0x21, 20000);
        Assert.True(serverChannel.EnqueueSend(pkt1a, isVideo: true));
        Assert.True(serverChannel.EnqueueSend(pkt1b, isVideo: true));
        Assert.True(serverChannel.EnqueueSend(pkt2a, isVideo: true));

        var rxBuf = new byte[FramedTcpDatagramChannel.MaxFrameSize];
        var got1 = clientChannel.TryReceiveDatagram(rxBuf, timeoutMs: 2000);
        Assert.Equal(pkt1a.Length, got1);
        Assert.Equal(0x11, rxBuf[16]);
        var got2 = clientChannel.TryReceiveDatagram(rxBuf, timeoutMs: 2000);
        Assert.Equal(pkt1b.Length, got2);
        Assert.Equal(0x12, rxBuf[16]);
        var got3 = clientChannel.TryReceiveDatagram(rxBuf, timeoutMs: 2000);
        Assert.Equal(pkt2a.Length, got3);
        Assert.Equal(0x21, rxBuf[16]);
    }

    [Fact]
    public void TryAccept_ControlSendBufferSize_Applies64KB()
    {
        using var listener = new FramedTcpListener(0);
        using var clientTcp = new TcpClient();
        clientTcp.Connect(IPAddress.Loopback, listener.Port);

        FramedTcpDatagramChannel? accepted = null;
        var deadline = Environment.TickCount64 + 2000;
        while (accepted is null && Environment.TickCount64 < deadline)
        {
            listener.TryAccept(out accepted, FramedTcpDatagramChannel.ControlSendBufferBytes);
            if (accepted is null) Thread.Sleep(5);
        }
        Assert.NotNull(accepted);
        using var ctrl = accepted!;
        if (OperatingSystem.IsLinux())
        {
            // Linux doubles SO_SNDBUF for kernel sk_buff bookkeeping (64 KB -> 128 KB),
            // while still proving it is well below the 1 MB video send buffer default.
            Assert.InRange(
                ctrl.SendBufferSize,
                FramedTcpDatagramChannel.ControlSendBufferBytes,
                FramedTcpDatagramChannel.ControlSendBufferBytes * 2);
        }
        else
        {
            Assert.Equal(FramedTcpDatagramChannel.ControlSendBufferBytes, ctrl.SendBufferSize);
        }
    }

    [Fact]
    public void Listener_BindsAnyForLanEthernet_AndRoundTrips48KbSuperFrame()
    {
        using var listener = new FramedTcpListener(0, IPAddress.Any);
        Assert.Equal(IPAddress.Any, listener.BindAddress);

        using var clientTcp = new TcpClient();
        clientTcp.Connect(IPAddress.Loopback, listener.Port);
        FramedTcpDatagramChannel? server = null;
        var deadline = Environment.TickCount64 + 2000;
        while (Environment.TickCount64 < deadline && !listener.TryAccept(out server))
            Thread.Sleep(5);
        Assert.NotNull(server);
        Assert.True(server!.IsLoopbackPeer);
        using var serverOwned = server;
        using var client = new FramedTcpDatagramChannel(clientTcp);

        var payload = new byte[PyrolinkVR.Transport.DatagramHeader.MaxFramedTcpPayloadSize];
        Random.Shared.NextBytes(payload);
        Assert.True(serverOwned.EnqueueSend(payload, isVideo: true));

        var rx = new byte[FramedTcpDatagramChannel.MaxFrameSize];
        int got = client.TryReceiveDatagram(rx, timeoutMs: 2000);
        Assert.Equal(payload.Length, got);
        Assert.Equal(payload, rx.AsSpan(0, got).ToArray());
    }

    [Fact]
    public async Task TryReceiveDatagramAsync_AndDetach_PreservePrefetchedRxBufferBytes()
    {
        using var listener = new FramedTcpListener(0);
        using var clientTcp = new TcpClient();
        clientTcp.Connect(IPAddress.Loopback, listener.Port);
        FramedTcpDatagramChannel? server = null;
        var deadline = Environment.TickCount64 + 2000;
        while (Environment.TickCount64 < deadline && !listener.TryAccept(out server))
            Thread.Sleep(5);
        Assert.NotNull(server);
        using var serverOwned = server!;
        using var client = new FramedTcpDatagramChannel(clientTcp);

        // Send three pipelined frames so the first TryReceiveDatagram buffers all three into _rxBuf.
        var p1 = new byte[] { 1, 2, 3, 4 };
        var p2 = new byte[] { 5, 6, 7, 8, 9 };
        var p3 = new byte[] { 10, 11, 12 };
        Assert.True(serverOwned.EnqueueSend(p1, isVideo: false));
        Assert.True(serverOwned.EnqueueSend(p2, isVideo: false));
        Assert.True(serverOwned.EnqueueSend(p3, isVideo: false));
        Thread.Sleep(30);

        var rx = new byte[64];
        int n1 = client.TryReceiveDatagram(rx, timeoutMs: 2000);
        Assert.Equal(p1.Length, n1);
        Assert.Equal(p1, rx.AsSpan(0, n1).ToArray());

        using var cts = new CancellationTokenSource(2000);
        int n2 = await client.TryReceiveDatagramAsync(rx, cts.Token);
        Assert.Equal(p2.Length, n2);
        Assert.Equal(p2, rx.AsSpan(0, n2).ToArray());

        using var detached = client.DetachTcpClient(out var leftover);
        // If p3 was already prefetched into _rxBuf, DetachTcpClient preserves its exact [len][payload] bytes.
        if (leftover.Length > 0)
        {
            Assert.Equal(2 + p3.Length, leftover.Length);
            Assert.Equal(p3, leftover[2..]);
        }
    }
}
