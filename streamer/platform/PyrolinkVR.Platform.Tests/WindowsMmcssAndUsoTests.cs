using System.Net;
using System.Net.Sockets;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public class WindowsMmcssAndUsoTests
{
    [Fact]
    public void MmcssScope_EnterAndDispose_IsSafeAndIdempotent()
    {
        var scope = MmcssScope.Enter("Pro Audio");
        if (OperatingSystem.IsWindows())
        {
            Assert.True(scope.IsActive);
        }
        else
        {
            Assert.False(scope.IsActive);
        }

        scope.Dispose();
        Assert.False(scope.IsActive);
        // Second dispose must be a safe no-op.
        scope.Dispose();
        Assert.False(scope.IsActive);
    }

    [Fact]
    public void FindUsoRunLength_GroupsEqualContiguousPacketsAndOptionalShorterTail()
    {
        // 3 equal packets of 1200 B + 1 shorter tail of 400 B + 1 packet of 1200 B
        var lengths = new[] { 1200, 1200, 1200, 400, 1200 };
        var offsets = new[] { 0, 1200, 2400, 3600, 4000 };

        // First run includes the 3 equal packets plus the single shorter tail (4 total).
        Assert.Equal(4, BatchDatagramSocket.FindUsoRunLength(offsets, lengths, 0, lengths.Length));
        // Starting at index 4 leaves 1 packet.
        Assert.Equal(1, BatchDatagramSocket.FindUsoRunLength(offsets, lengths, 4, 1));
    }

    [Fact]
    public void FindUsoRunLength_StopsOnNonContiguousOrLargerPacketOrByteCap()
    {
        // Gap between packet 1 and 2
        var lengths = new[] { 1000, 1000, 1000 };
        var offsets = new[] { 0, 1000, 2048 };
        Assert.Equal(2, BatchDatagramSocket.FindUsoRunLength(offsets, lengths, 0, 3));

        // Larger packet cannot follow a smaller segment size
        var growLengths = new[] { 800, 1200 };
        var growOffsets = new[] { 0, 800 };
        Assert.Equal(1, BatchDatagramSocket.FindUsoRunLength(growOffsets, growLengths, 0, 2));

        // Byte cap respected
        var capLengths = new[] { 1000, 1000, 1000, 1000 };
        var capOffsets = new[] { 0, 1000, 2000, 3000 };
        Assert.Equal(2, BatchDatagramSocket.FindUsoRunLength(capOffsets, capLengths, 0, 4, maxRunBytes: 2500));

        // Default USO cap stays at 8 contiguous 1434 B packets (~11.5 KB) to avoid AP queue bursts.
        var wideLengths = new int[20];
        var wideOffsets = new int[20];
        for (var k = 0; k < 20; k++) { wideLengths[k] = 1434; wideOffsets[k] = k * 1434; }
        Assert.Equal(8, BatchDatagramSocket.FindUsoRunLength(wideOffsets, wideLengths, 0, 20));
    }

    [Fact]
    public void SendConnectedBatch_DeliversExactDatagramBoundariesOverLoopback()
    {
        using var rx = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        rx.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        rx.ReceiveTimeout = 2000;
        var rxEndPoint = (IPEndPoint)rx.LocalEndPoint!;

        using var tx = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        tx.Connect(rxEndPoint);

        // 4 equal-length datagrams (1200 B) + 1 shorter tail (350 B) packed contiguously.
        var lengths = new[] { 1200, 1200, 1200, 1200, 350 };
        var offsets = new int[lengths.Length];
        var total = 0;
        for (var i = 0; i < lengths.Length; i++)
        {
            offsets[i] = total;
            total += lengths[i];
        }

        var buffer = new byte[total];
        for (var i = 0; i < lengths.Length; i++)
        {
            buffer.AsSpan(offsets[i], lengths[i]).Fill((byte)(0x40 + i));
        }

        var sent = BatchDatagramSocket.SendConnectedBatch(tx, buffer, offsets, lengths, 0, lengths.Length);
        Assert.Equal(lengths.Length, sent);

        var recvBuf = new byte[2048];
        for (var i = 0; i < lengths.Length; i++)
        {
            var n = rx.Receive(recvBuf);
            Assert.Equal(lengths[i], n);
            Assert.Equal((byte)(0x40 + i), recvBuf[0]);
            Assert.Equal((byte)(0x40 + i), recvBuf[n - 1]);
        }
    }
}
