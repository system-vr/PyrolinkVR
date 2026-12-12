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
}
