using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public sealed class UdpSpeedTestHostTests
{
    [Fact]
    public void BuildTiers_ClampsToMaxMbpsAndPreservesAscendingOrder()
    {
        var full = UdpSpeedTestHost.BuildTiers(2000);
        Assert.Equal([150, 300, 500, 750, 1000, 1350, 1700, 2000], full);

        var capped = UdpSpeedTestHost.BuildTiers(600);
        Assert.Equal([150, 300, 500, 600], capped);

        var low = UdpSpeedTestHost.BuildTiers(80);
        Assert.Equal([40, 80], low);
    }

    [Fact]
    public async Task TryPollClientHello_HandlesSpeedTestFloodAndCancellationOverLoopback()
    {
        using var host = BringUpHandshakeHost.Create(IPAddress.Loopback, port: 0);
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var hostEndpoint = new IPEndPoint(IPAddress.Loopback, host.Port);

        var logs = new List<string>();
        host.SetSpeedTestLogger(msg => { lock (logs) logs.Add(msg); });

        uint nonce = 0x1234ABCDu;
        var startPkt = new byte[UdpSpeedTestHost.StartPacketSize];
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(0, 4), UdpSpeedTestHost.StartMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(4, 4), nonce);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(8, 2), 1200);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(10, 2), 100);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(12, 2), 1024);

        client.Send(startPkt, startPkt.Length, hostEndpoint);
        PumpUntilSpeedTestStarts(host, logs);

        int dataPackets = 0;
        bool sawEnd = false;
        uint? prevSeq = null;
        // The flood is 1200 ms of paced sends; the extra headroom absorbs thread-pool starvation
        // delaying the flood task on a saturated CI runner.
        var deadline = Environment.TickCount64 + 8000;
        while (Environment.TickCount64 < deadline && !sawEnd)
        {
            if (!client.Client.Poll(50_000, SelectMode.SelectRead)) continue;
            var result = await client.ReceiveAsync();
            var buf = result.Buffer;
            if (buf.Length < 16) continue;

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buf);
            uint pktNonce = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4));
            if (pktNonce != nonce) continue;

            if (magic == UdpSpeedTestHost.DataMagic)
            {
                Assert.Equal(1024, buf.Length);
                uint seq = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4));
                if (prevSeq.HasValue) Assert.True(seq > prevSeq.Value);
                prevSeq = seq;
                dataPackets++;
            }
            else if (magic == UdpSpeedTestHost.EndMagic)
            {
                sawEnd = true;
            }
        }

        Assert.True(dataPackets > 50, $"Expected > 50 speed-test packets, got {dataPackets}");
        Assert.True(sawEnd, "Expected SPDE completion marker");

        // Now verify SPD0 cancels an in-progress flood quickly (using a fresh host to avoid the 5s per-IP cooldown).
        using var host2 = BringUpHandshakeHost.Create(IPAddress.Loopback, port: 0);
        var hostEndpoint2 = new IPEndPoint(IPAddress.Loopback, host2.Port);
        var logs2 = new List<string>();
        host2.SetSpeedTestLogger(msg => { lock (logs2) logs2.Add(msg); });
        uint nonce2 = 0xCAFEBABEu;
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(4, 4), nonce2);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(8, 2), 5000);
        client.Send(startPkt, startPkt.Length, hostEndpoint2);
        PumpUntilSpeedTestStarts(host2, logs2);

        await Task.Delay(120);
        var stopPkt = new byte[UdpSpeedTestHost.StopPacketSize];
        BinaryPrimitives.WriteUInt32LittleEndian(stopPkt.AsSpan(0, 4), UdpSpeedTestHost.StopMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(stopPkt.AsSpan(4, 4), nonce2);
        client.Send(stopPkt, stopPkt.Length, hostEndpoint2);
        Assert.False(host2.TryPollClientHello(out _, out _, out _, out _, out _, out _));

        lock (logs)
        {
            Assert.Contains(logs, l => l.Contains("speed-test", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void TryHandlePacket_UnauthenticatedPeer_DropsSilently()
    {
        using var host = new UdpSpeedTestHost(isAuthorizedPeer: _ => false);
        var logs = new List<string>();
        host.SetLogger(msg => { lock (logs) logs.Add(msg); });

        var startPkt = new byte[UdpSpeedTestHost.StartPacketSize];
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(0, 4), UdpSpeedTestHost.StartMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(4, 4), 0x11223344u);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(8, 2), 1000);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(10, 2), 500);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(12, 2), 1024);

        bool handled = host.TryHandlePacket(startPkt, new IPEndPoint(IPAddress.Parse("192.168.1.99"), 12345));
        Assert.True(handled);
        lock (logs) Assert.Empty(logs);
    }

    [Fact]
    public void TryHandlePacket_AuthenticatedPeer_RespectsCooldown()
    {
        using var host = new UdpSpeedTestHost(isAuthorizedPeer: ip => ip.Equals(IPAddress.Loopback));
        var logs = new List<string>();
        host.SetLogger(msg => { lock (logs) logs.Add(msg); });

        var startPkt = new byte[UdpSpeedTestHost.StartPacketSize];
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(0, 4), UdpSpeedTestHost.StartMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(4, 4), 0x11223344u);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(8, 2), 1000);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(10, 2), 100);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(12, 2), 1024);

        var ep = new IPEndPoint(IPAddress.Loopback, 12345);
        Assert.True(host.TryHandlePacket(startPkt, ep));
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(4, 4), 0x55667788u);
        Assert.True(host.TryHandlePacket(startPkt, ep));

        lock (logs)
        {
            Assert.Single(logs, l => l.Contains("starting stepped UDP download flood", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void TryHandlePacket_UnauthorizedStopPacket_DoesNotCancelActiveTest()
    {
        using var host = new UdpSpeedTestHost(isAuthorizedPeer: ip => ip.Equals(IPAddress.Loopback));
        var logs = new List<string>();
        host.SetLogger(msg => { lock (logs) logs.Add(msg); });

        var startPkt = new byte[UdpSpeedTestHost.StartPacketSize];
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(0, 4), UdpSpeedTestHost.StartMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(4, 4), 0x11223344u);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(8, 2), 1000);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(10, 2), 500);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(12, 2), 1024);

        Assert.True(host.TryHandlePacket(startPkt, new IPEndPoint(IPAddress.Loopback, 12345)));

        var stopPkt = new byte[UdpSpeedTestHost.StopPacketSize];
        BinaryPrimitives.WriteUInt32LittleEndian(stopPkt.AsSpan(0, 4), UdpSpeedTestHost.StopMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(stopPkt.AsSpan(4, 4), 0x11223344u);

        Assert.True(host.TryHandlePacket(stopPkt, new IPEndPoint(IPAddress.Parse("192.168.1.99"), 12345)));

        lock (logs)
        {
            Assert.DoesNotContain(logs, l => l.Contains("stopped by client", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// Pumps the handshake socket until the speed-test host has consumed the SPD1 datagram.
    /// <para>
    /// <c>TryPollClientHello</c> starts with a zero-timeout <c>Poll</c>, so a single call can
    /// return <c>false</c> simply because the datagram has not traversed loopback yet. The SPD1
    /// would then sit unread forever, the flood would never start, and the receive loop would
    /// time out with zero packets. Retrying until the host logs the flood start removes that race.
    /// </para>
    /// </summary>
    private static void PumpUntilSpeedTestStarts(BringUpHandshakeHost host, List<string> logs)
    {
        const string StartMarker = "starting stepped UDP download flood";

        int baseline;
        lock (logs) baseline = logs.Count(l => l.Contains(StartMarker, StringComparison.Ordinal));

        var deadline = Environment.TickCount64 + 2000;
        while (Environment.TickCount64 < deadline)
        {
            // Standby poll consumes SPD1 without misclassifying it as a ClientHello.
            Assert.False(host.TryPollClientHello(out _, out _, out _, out _, out _, out _));

            lock (logs)
            {
                if (logs.Count(l => l.Contains(StartMarker, StringComparison.Ordinal)) > baseline) return;
            }

            Thread.Sleep(20);
        }

        Assert.Fail("Speed-test host never consumed the SPD1 start packet.");
    }
}
