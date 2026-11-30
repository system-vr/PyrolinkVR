using System.Net;
using System.Net.Sockets;
using PyrolinkVR.Platform;
using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public class BatchDatagramSocketTests
{
    private static IPEndPoint Loopback(int port = 0) => new(IPAddress.Loopback, port);

    private static BatchDatagramSocket NewSocket() => new(Loopback());

    [Fact]
    public void Constants_match_wire_discipline()
    {
        // Derived, not hard-coded: the datagram budget is the sum of the three wire constants,
        // so a change to any of them must move this value rather than silently drift.
        Assert.Equal(
            DatagramHeader.Size + DatagramHeader.MaxPayloadSize + SessionCrypto.TagSize,
            BatchDatagramSocket.MaxDatagramSize);

        // Pin the MTU discipline explicitly: header + payload + tag must fit one unfragmented
        // 1500 B Ethernet frame (1500 - 20 IPv4 - 8 UDP = 1472 B of UDP payload).
        Assert.Equal(1500 - 28, BatchDatagramSocket.MaxDatagramSize);

        Assert.Equal(64, BatchDatagramSocket.MaxBatchSize);
        Assert.Equal(4 * 1024 * 1024, BatchDatagramSocket.DefaultReceiveBufferBytes);
    }

    [Fact]
    public void Bind_reports_local_endpoint()
    {
        using var s = NewSocket();
        Assert.Equal(AddressFamily.InterNetwork, s.LocalEndPoint.AddressFamily);
        Assert.True(s.LocalEndPoint.Port > 0);
    }

    [Fact]
    public void Send_and_receive_single_datagram()
    {
        using var receiver = NewSocket();
        using var sender = NewSocket();

        var payload = new byte[64];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)i;

        Assert.True(sender.Send(payload, receiver.LocalEndPoint));

        var received = new byte[64];
        int length = PollReceive(receiver, received, out var from);
        Assert.Equal(64, length);
        Assert.NotNull(from);
        Assert.Equal(sender.LocalEndPoint.Port, from!.Port);
        Assert.Equal(payload, received);
    }

    [Fact]
    public void Send_batch_of_datagrams_arrive_individually()
    {
        using var receiver = NewSocket();
        using var sender = NewSocket();

        // Four distinct datagrams, not one concatenated blob.
        var batch = new ReadOnlyMemory<byte>[4];
        for (int i = 0; i < batch.Length; i++)
        {
            var d = new byte[32];
            d[0] = (byte)i;
            batch[i] = d;
        }

        Assert.Equal(4, sender.SendBatch(batch, batch.Length, receiver.LocalEndPoint));

        for (int i = 0; i < 4; i++)
        {
            var received = new byte[32];
            int length = PollReceive(receiver, received, out _);
            Assert.Equal(32, length);
            Assert.Equal((byte)i, received[0]);
        }
    }

    [Theory]
    [InlineData(1400)] // safe payload: 1436-byte datagram
    [InlineData(1436)] // tuned max payload: 1472-byte wire datagram, exactly one 1500 B MTU
    public void Boundary_payloads_pass_through(int payloadSize)
    {
        using var receiver = NewSocket();
        using var sender = NewSocket();

        var payload = new byte[payloadSize];
        Assert.True(sender.Send(payload, receiver.LocalEndPoint));

        var received = new byte[payloadSize];
        int length = PollReceive(receiver, received, out _);
        Assert.Equal(payloadSize, length);
        Assert.Equal(0, sender.SendDrops);
    }

    [Fact]
    public void Oversized_send_fails_locally_and_counts_a_drop()
    {
        using var receiver = NewSocket();
        using var sender = NewSocket();

        var oversized = new byte[BatchDatagramSocket.MaxDatagramSize + 1];
        Assert.False(sender.Send(oversized, receiver.LocalEndPoint));
        Assert.Equal(1, sender.SendDrops);
    }

    [Fact]
        public void Receive_on_quiet_socket_returns_empty()
    {
        using var s = NewSocket();
            var datagram = s.Receive(out var sender);
            Assert.True(datagram.IsEmpty);
            Assert.Null(sender);
            Assert.Equal(0, s.ReceiveDrops);
        }

    [Fact]
        public void SendDrops_counts_each_failed_send()
        {
            using var receiver = NewSocket();
            using var sender = NewSocket();

            var oversized = new byte[BatchDatagramSocket.MaxDatagramSize + 1];
            for (int i = 0; i < 5; i++)
            {
                sender.Send(oversized, receiver.LocalEndPoint);
            }
            Assert.Equal(5, sender.SendDrops);
        }

        [Fact]
        public void SendBatch_truncates_count_to_array_length()
        {
            using var receiver = NewSocket();
            using var sender = NewSocket();

            var batch = new ReadOnlyMemory<byte>[2];
            batch[0] = new byte[16];
            batch[1] = new byte[16];

            // count larger than array must not throw or read past the end
            Assert.Equal(2, sender.SendBatch(batch, 10, receiver.LocalEndPoint));
        }

        [Fact]
        public void Dispose_is_idempotent_and_send_after_dispose_throws()
        {
            var s = NewSocket();
            s.Dispose();
            s.Dispose(); // must not throw
            Assert.Throws<ObjectDisposedException>(() => s.Send(new byte[10], Loopback()));
        }

        [Fact]
        public void Codec_fragments_travel_over_real_sockets_and_reassemble()
        {
            using var receiver = NewSocket();
            using var sender = NewSocket();

            // A real handshaked codec pair, exactly as LoopbackSession.Create builds
            // one: X25519 → HKDF → AES-GCM, per-direction keys.
            uint sessionId = 42;
            var senderPrivate = System.Security.Cryptography.RandomNumberGenerator.GetBytes(SessionCrypto.KeySize);
            var receiverPrivate = System.Security.Cryptography.RandomNumberGenerator.GetBytes(SessionCrypto.KeySize);
            var senderPublic = SessionCrypto.GenerateKeyPair(senderPrivate);
            var receiverPublic = SessionCrypto.GenerateKeyPair(receiverPrivate);
            using var sendSession = new SecureSession(
                SessionCrypto.DeriveKeys(senderPrivate, receiverPublic, senderPublic, sessionId, SessionRole.Streamer),
                sessionId);
            using var recvSession = new SecureSession(
                SessionCrypto.DeriveKeys(receiverPrivate, senderPublic, receiverPublic, sessionId, SessionRole.Client),
                sessionId);
            var sendCodec = new DatagramCodec(sendSession);
            var recvCodec = new DatagramCodec(recvSession);

            var view = new byte[3000]; // 3 fragments at 1400-byte payload
            for (int i = 0; i < view.Length; i++) view[i] = (byte)(i * 7);

            var buffer = new byte[sendCodec.FragmentedSize(view.Length)];
            int fragmentCount = sendCodec.Fragments(view, Channel.Video, frameIndex: 7, viewIndex: 1, buffer);

            // Send every fragment as an individual datagram over the real socket.
            var batch = new ReadOnlyMemory<byte>[BatchDatagramSocket.MaxBatchSize];
            int n = 0;
            foreach (var fragment in sendCodec.Split(buffer, view.Length))
            {
                batch[n++] = fragment;
            }
            Assert.Equal(fragmentCount, n);
            Assert.True(n <= BatchDatagramSocket.MaxBatchSize, "test view must fit in one batch");
            Assert.Equal(n, sender.SendBatch(batch, n, receiver.LocalEndPoint));

            // Drain the socket and reassemble: each received datagram decodes to a
            // fragment of the original view.
            var reassembled = new byte[view.Length];
            int highestEnd = 0, decoded = 0;
            var payloadBuffer = new byte[recvCodec.PayloadSize];
            while (decoded < n)
            {
                var datagram = PollReceiveSpan(receiver, out _);
                if (datagram.IsEmpty) break;

                Assert.True(recvCodec.TryDecode(datagram, payloadBuffer, out var header, out var payloadLength));
                Assert.Equal(Channel.Video, header.Channel);
                Assert.Equal((uint)7, header.FrameIndex);
                Assert.Equal((byte)1, header.ViewIndex);

                int offset = header.FragmentIndex * recvCodec.PayloadSize;
                payloadBuffer.AsSpan(0, payloadLength).CopyTo(reassembled.AsSpan(offset));
                highestEnd = Math.Max(highestEnd, offset + payloadLength);
                decoded++;
            }

            Assert.Equal(view.Length, highestEnd);
            Assert.Equal(n, decoded);
            Assert.Equal(view, reassembled);
        }

        /// <summary>PollReceive variant returning the raw datagram span.</summary>
        private static ReadOnlySpan<byte> PollReceiveSpan(BatchDatagramSocket socket, out IPEndPoint? sender)
        {
            for (int attempt = 0; attempt < 100; attempt++)
            {
                var datagram = socket.Receive(out sender);
                if (!datagram.IsEmpty)
                {
                    return datagram;
                }
            }
            sender = null;
            return default;
        }

        /// <summary>Receive with retries into a caller buffer: localhost delivery is
        /// immediate but the poll timeout is 1 ms, so give the kernel a few chances.
        /// Returns the datagram length, or 0 after 100 quiet polls.</summary>
        private static int PollReceive(BatchDatagramSocket socket, byte[] buffer, out IPEndPoint? sender)
        {
            for (int attempt = 0; attempt < 100; attempt++)
            {
                var datagram = socket.Receive(out sender);
                if (!datagram.IsEmpty)
                {
                    datagram.CopyTo(buffer);
                    return datagram.Length;
                }
            }
            sender = null;
            return 0;
        }
    }