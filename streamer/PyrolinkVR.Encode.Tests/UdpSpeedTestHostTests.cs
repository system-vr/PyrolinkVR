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
        lock (logs) Assert.Contains(logs, l => l.Contains("pairing required", StringComparison.OrdinalIgnoreCase));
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

    [Fact]
    public async Task UnauthorizedPeer_ReceivesSpdePairingRequired()
    {
        using var speedTestHost = new UdpSpeedTestHost(isAuthorizedPeer: _ => false);
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var clientEp = (IPEndPoint)client.Client.LocalEndPoint!;

        var startPkt = new byte[UdpSpeedTestHost.StartPacketSize];
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(0, 4), UdpSpeedTestHost.StartMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(4, 4), 0xCAFEBABEu);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(8, 2), 1200);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(10, 2), 100);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(12, 2), 1024);

        Assert.True(speedTestHost.TryHandlePacket(startPkt, clientEp));

        Assert.True(client.Client.Poll(1_000_000, SelectMode.SelectRead), "Expected SPDE error reply");
        var reply = await client.ReceiveAsync();
        Assert.Equal(5, reply.Buffer.Length);
        Assert.Equal("SPDE"u8.ToArray(), reply.Buffer[..4]);
        Assert.Equal(UdpSpeedTestHost.ReasonPairingRequired, reply.Buffer[4]);
    }

    [Fact]
    public async Task DuplicateNonceRetry_WhileActive_DoesNotSendSpdeError()
    {
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var clientEp = (IPEndPoint)client.Client.LocalEndPoint!;

        // Enable non-zero cooldown so a bug in retry ordering would immediately trigger ReasonCooldown.
        using var host = new UdpSpeedTestHost(
            isAuthorizedPeer: _ => true,
            perIpCooldown: TimeSpan.FromSeconds(5));

        const uint nonce = 0x12345678u;
        var spd1 = new byte[UdpSpeedTestHost.StartPacketSize];
        BinaryPrimitives.WriteUInt32LittleEndian(spd1.AsSpan(0, 4), UdpSpeedTestHost.StartMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(spd1.AsSpan(4, 4), nonce);
        BinaryPrimitives.WriteUInt16LittleEndian(spd1.AsSpan(8, 2), 1000);
        BinaryPrimitives.WriteUInt16LittleEndian(spd1.AsSpan(10, 2), 50);
        BinaryPrimitives.WriteUInt16LittleEndian(spd1.AsSpan(12, 2), 1024);

        // 1. Start the speed test.
        Assert.True(host.TryHandlePacket(spd1, clientEp));

        // 2. Immediately resend SPD1 with the exact same nonce (simulating the 280 ms client retry).
        Assert.True(host.TryHandlePacket(spd1, clientEp));

        // 3. Drain packets briefly and verify we receive SPD2 data and ZERO SPDE error replies.
        int spd2Count = 0;
        long startDeadline = Environment.TickCount64 + 3000;
        long drainDeadline = startDeadline;
        while (Environment.TickCount64 < drainDeadline)
        {
            int remainMs = (int)Math.Clamp(drainDeadline - Environment.TickCount64, 1, 100);
            using var rxCts = new CancellationTokenSource(remainMs);
            UdpReceiveResult result;
            try
            {
                result = await client.ReceiveAsync(rxCts.Token);
            }
            catch (OperationCanceledException)
            {
                continue;
            }

            var buf = result.Buffer;
            if (buf.Length == 5 &&
                buf[0] == (byte)'S' && buf[1] == (byte)'P' &&
                buf[2] == (byte)'D' && buf[3] == (byte)'E')
            {
                Assert.Fail($"Unexpected SPDE error reply (reason={buf[4]}) on duplicate-nonce retry.");
            }
            if (buf.Length >= 4 &&
                buf[0] == (byte)'S' && buf[1] == (byte)'P' &&
                buf[2] == (byte)'D' && buf[3] == (byte)'2')
            {
                if (spd2Count == 0)
                {
                    drainDeadline = Math.Min(startDeadline, Environment.TickCount64 + 200);
                }
                spd2Count++;
            }
        }

        Assert.True(spd2Count > 0, "Expected SPD2 flood packets after duplicate-nonce retry.");
        host.StopActive(nonce);
    }

    [Fact]
    public void StartPacketAfterDispose_DoesNotThrowOrReplyBusy()
    {
        var host = new UdpSpeedTestHost(isAuthorizedPeer: _ => true, perIpCooldown: TimeSpan.Zero);
        host.Dispose();

        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var clientEp = (IPEndPoint)client.Client.LocalEndPoint!;
        var spd1 = BuildSpd1Request(0xABCD1234u, 1000, 50);

        Assert.True(host.TryHandlePacket(spd1, clientEp));
        Assert.True(host.TryHandlePacket(BuildSpd1Request(0xABCD1235u, 1000, 50), clientEp));
        // Neither disposed request should wedge _activeTests into emitting ReasonBusy.
        Assert.False(client.Client.Poll(100_000, SelectMode.SelectRead));
    }

    [Fact]
    public void PrivateLanHelper_MatchesRfc1918AndLinkLocalOnly()
    {
        Assert.True(BringUpHandshakeHost.IsPrivateOrLinkLocalLan(IPAddress.Parse("192.168.7.169")));
        Assert.True(BringUpHandshakeHost.IsPrivateOrLinkLocalLan(IPAddress.Parse("10.0.0.5")));
        Assert.True(BringUpHandshakeHost.IsPrivateOrLinkLocalLan(IPAddress.Parse("172.16.1.2")));
        Assert.True(BringUpHandshakeHost.IsPrivateOrLinkLocalLan(IPAddress.Parse("169.254.10.20")));
        Assert.True(BringUpHandshakeHost.IsPrivateOrLinkLocalLan(IPAddress.Loopback));
        Assert.False(BringUpHandshakeHost.IsPrivateOrLinkLocalLan(IPAddress.Parse("8.8.8.8")));
        Assert.False(BringUpHandshakeHost.IsPrivateOrLinkLocalLan(IPAddress.Parse("172.32.0.1")));
    }

    [Fact]
    public async Task TcpSpeedTest_FloodsFramedSpd2PacketsAndClosesCleanly()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var host = new UdpSpeedTestHost(isAuthorizedPeer: _ => true, perIpCooldown: TimeSpan.Zero);

        using var client = new TcpClient();
        Task<TcpClient> acceptTask = listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, port);
        TcpClient serverClient = await acceptTask;

        const uint nonce = 0xAABBCCDDu;
        byte[] spd1 = BuildSpd1Request(nonce, durationMs: 500, maxMbps: 100, payloadBytes: 1024);
        Task hostTask = host.HandleTcpSpeedTestAsync(serverClient, spd1, CancellationToken.None);

        await using NetworkStream stream = client.GetStream();
        byte[] lenBuf = new byte[2];
        byte[] payloadBuf = new byte[2048];
        int spd2Count = 0;
        bool sawEnd = false;
        uint? prevSeq = null;

        while (true)
        {
            int read = await ReadExactOrEofAsync(stream, lenBuf);
            if (read == 0) break;
            Assert.Equal(2, read);
            ushort len = BinaryPrimitives.ReadUInt16LittleEndian(lenBuf);
            Assert.InRange(len, UdpSpeedTestHost.DataHeaderSize, payloadBuf.Length);
            Assert.Equal(len, await ReadExactOrEofAsync(stream, payloadBuf.AsMemory(0, len)));

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(payloadBuf.AsSpan(0, 4));
            uint pktNonce = BinaryPrimitives.ReadUInt32LittleEndian(payloadBuf.AsSpan(4, 4));
            Assert.Equal(nonce, pktNonce);

            if (magic == UdpSpeedTestHost.DataMagic)
            {
                Assert.Equal(1024, len);
                uint seq = BinaryPrimitives.ReadUInt32LittleEndian(payloadBuf.AsSpan(8, 4));
                uint offeredX10 = BinaryPrimitives.ReadUInt32LittleEndian(payloadBuf.AsSpan(12, 4));
                if (prevSeq.HasValue) Assert.True(seq > prevSeq.Value);
                Assert.True(offeredX10 > 0);
                prevSeq = seq;
                spd2Count++;
            }
            else if (magic == UdpSpeedTestHost.EndMagic)
            {
                Assert.Equal(UdpSpeedTestHost.DataHeaderSize, len);
                sawEnd = true;
            }
        }

        await hostTask;
        Assert.True(spd2Count > 10, $"Expected > 10 framed SPD2 packets, got {spd2Count}.");
        Assert.True(sawEnd, "Expected framed SPDE completion marker before TCP EOF.");
    }

    [Fact]
    public async Task BringUpHandshakeHost_DispatchesTcpSpeedTestWithoutBlockingStandby()
    {
        // Pick a random port where both UDP and TCP bind cleanly outside Windows/WSL/Hyper-V
        // 100-port excluded ranges (sequential TcpListener(0) probes can all land in one UDP-excluded block).
        BringUpHandshakeHost? host = null;
        for (int attempt = 0; attempt < 64 && host is null; attempt++)
        {
            int candidate = Random.Shared.Next(20_000, 60_000);
            try
            {
                using (var udpProbe = new UdpClient(new IPEndPoint(IPAddress.Loopback, candidate)))
                using (var tcpProbe = new TcpListener(IPAddress.Loopback, candidate))
                {
                    tcpProbe.Start();
                }

                host = BringUpHandshakeHost.Create(IPAddress.Loopback, port: candidate);
            }
            catch (SocketException)
            {
                // Port was in use or in a Windows TCP/UDP excluded range; retry with another random port.
            }
        }
        Assert.NotNull(host);
        using var activeHost = host!;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, activeHost.Port);
        await using NetworkStream stream = client.GetStream();

        const uint nonce = 0x55AA1234u;
        byte[] spd1 = BuildSpd1Request(nonce, durationMs: 500, maxMbps: 100, payloadBytes: 1024);
        byte[] framedReq = new byte[2 + spd1.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(framedReq.AsSpan(0, 2), (ushort)spd1.Length);
        spd1.CopyTo(framedReq, 2);
        await stream.WriteAsync(framedReq);
        await stream.FlushAsync();

        // Pump standby handshake polling; SPD1 must be consumed by the TCP speed test host
        // and TryPollClientHello must never treat it as a VR client hello.
        var pumpTask = Task.Run(() =>
        {
            var end = Environment.TickCount64 + 1500;
            while (Environment.TickCount64 < end)
            {
                Assert.False(activeHost.TryPollClientHello(out _, out _, out _, out _, out _, out _));
                Thread.Sleep(5);
            }
        });

        byte[] lenBuf = new byte[2];
        byte[] payloadBuf = new byte[2048];
        int spd2Count = 0;
        bool sawEnd = false;
        while (true)
        {
            int read = await ReadExactOrEofAsync(stream, lenBuf);
            if (read == 0) break;
            Assert.Equal(2, read);
            ushort len = BinaryPrimitives.ReadUInt16LittleEndian(lenBuf);
            Assert.Equal(len, await ReadExactOrEofAsync(stream, payloadBuf.AsMemory(0, len)));
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(payloadBuf.AsSpan(0, 4));
            if (magic == UdpSpeedTestHost.DataMagic) spd2Count++;
            else if (magic == UdpSpeedTestHost.EndMagic) sawEnd = true;
        }

        await pumpTask;
        Assert.True(spd2Count > 10, $"Expected > 10 framed SPD2 packets, got {spd2Count}.");
        Assert.True(sawEnd, "Expected framed SPDE completion marker.");
    }

    private static byte[] BuildSpd1Request(uint nonce, ushort durationMs, ushort maxMbps, ushort payloadBytes = 1400)
    {
        var pkt = new byte[UdpSpeedTestHost.StartPacketSize];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), UdpSpeedTestHost.StartMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(4, 4), nonce);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(8, 2), durationMs);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(10, 2), maxMbps);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(12, 2), payloadBytes);
        return pkt;
    }

    private static async Task<int> ReadExactOrEofAsync(NetworkStream stream, Memory<byte> dst)
    {
        int offset = 0;
        while (offset < dst.Length)
        {
            int n = await stream.ReadAsync(dst[offset..]);
            if (n == 0) return offset;
            offset += n;
        }
        return offset;
    }
}
