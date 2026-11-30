using System.Net;
using System.Security.Cryptography;
using System.Net.Sockets;
using PyrolinkVR.Platform;
using PyrolinkVR.Transport;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public class DiscoverySocketTests
{
    private static IPEndPoint Any() => new(IPAddress.Loopback, 0);

    private static (byte[] PublicKey, byte[] DeviceId) NewIdentity()
    {
        var privateKey = RandomNumberGenerator.GetBytes(SessionCrypto.KeySize);
        var publicKey = SessionCrypto.GenerateKeyPair(privateKey);
        return (publicKey, SHA256.HashData(publicKey));
    }

    [Fact]
    public void Bind_reports_the_local_endpoint()
    {
        using var socket = new DiscoverySocket(Any());
        Assert.Equal(AddressFamily.InterNetwork, socket.LocalEndPoint.AddressFamily);
        Assert.True(socket.LocalEndPoint.Port > 0);
    }

    [Fact]
    public void Receive_is_a_quiet_poll_when_nothing_arrived()
    {
        using var socket = new DiscoverySocket(Any());
        Assert.False(socket.Receive(out var sender, out var datagram));
        Assert.Null(sender);
        Assert.True(datagram.IsEmpty);
    }

    [Fact]
    public void Datagrams_travel_between_two_discovery_sockets()
    {
        using var streamer = new DiscoverySocket(Any());
        using var client = new DiscoverySocket(Any());

        var (publicKey, deviceId) = NewIdentity();
        var probe = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            probe, DiscoveryMessageType.Probe, DiscoveryMessage.Version, deviceId, "Headset", publicKey);

        client.Send(probe.AsSpan(0, length), streamer.LocalEndPoint);

        Assert.True(PollReceive(streamer, out var sender, out var received));
        Assert.NotNull(sender);
        Assert.Equal(client.LocalEndPoint.Port, sender!.Port);

        var parsed = DiscoveryMessage.TryParse(received.Span);
        Assert.NotNull(parsed);
        Assert.Equal(DiscoveryMessageType.Probe, parsed!.Type);
        Assert.Equal("Headset", parsed.Name);
    }

    [Fact]
    public void Reply_goes_back_to_the_sender_address()
    {
        using var streamer = new DiscoverySocket(Any());
        using var client = new DiscoverySocket(Any());

        var (publicKey, deviceId) = NewIdentity();
        var announce = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            announce, DiscoveryMessageType.Announce, DiscoveryMessage.Version, deviceId, "PC", publicKey);

        streamer.Send(announce.AsSpan(0, length), client.LocalEndPoint);

        Assert.True(PollReceive(client, out var sender, out var received));
        Assert.Equal(streamer.LocalEndPoint.Port, sender!.Port);
        Assert.Equal(DiscoveryMessageType.Announce, DiscoveryMessage.TryParse(received.Span)!.Type);
    }

    [Fact]
    public void Real_listener_and_client_pair_over_loopback_sockets()
    {
        using var streamerSocket = new DiscoverySocket(Any());
        using var clientSocket = new DiscoverySocket(Any());

        var (streamerPublic, streamerId) = NewIdentity();
                var (_, clientPublic, clientId) = NewClientIdentity();

                using var listener = new DiscoveryListener(
            streamerId, streamerPublic, "Gaming PC", DiscoveryMessage.Version,
            streamerSocket.Receive, streamerSocket.Send, _ => false);

        DiscoveryPayload? requested = null;
        listener.PairRequested += p => requested = p;

        using var client = new DiscoveryClient(
            clientId, clientPublic, "Quest 3", DiscoveryMessage.Version,
            clientSocket.Receive, clientSocket.Send);

        // A probe is just a datagram to the streamer's port; on loopback the
        // directed-broadcast path is unavailable and the protocol does not need it.
        client.SendProbe(streamerSocket.LocalEndPoint);
        Pump(listener, client);
        Assert.Single(client.Streamers);

        var streamer = client.Streamers[Convert.ToBase64String(streamerId)];
        Assert.Equal("Gaming PC", streamer.Name);
        Assert.Equal(streamerPublic, streamer.PublicKey);

        client.RequestPairing(streamer);
        Pump(listener, client);
        Assert.NotNull(requested);
        Assert.Equal(clientId, requested!.DeviceId);

        Assert.True(listener.Approve(clientId));
        Pump(listener, client);
        Assert.Single(client.Approved);

        // Discovery carried every input the handshake needs — the
        // approved payload still holds the streamer's X25519 key, and the client
        // knows the streamer's endpoint, so no further discovery round trip is
        // required to reconnect. Key agreement itself is covered by the transport
        // flow test.
                var approved = client.Approved[Convert.ToBase64String(streamerId)];
                Assert.Equal(streamerPublic, approved.PublicKey);
                Assert.Equal(SHA256.HashData(approved.PublicKey!), approved.DeviceId);
                Assert.NotNull(client.GetEndpoint(streamerId));
            }

    [Theory]
    [InlineData("192.168.1.20", "255.255.255.0", "192.168.1.255")]
    [InlineData("10.0.0.5", "255.0.0.0", "10.255.255.255")]
    [InlineData("172.16.4.9", "255.255.252.0", "172.16.7.255")]
    [InlineData("192.168.50.4", "255.255.255.248", "192.168.50.7")]
    public void Subnet_broadcast_sets_every_host_bit(string address, string mask, string expected)
    {
        var broadcast = DiscoverySocket.SubnetBroadcast(IPAddress.Parse(address), IPAddress.Parse(mask));
        Assert.Equal(IPAddress.Parse(expected), broadcast);
    }

    [Theory]
    [InlineData("192.168.1.20", "255.255.255.255")] // /32 has no host part
    [InlineData("192.168.1.20", "0.0.0.0")]          // no mask information
    public void Masks_without_host_bits_have_no_broadcast(string address, string mask)
    {
        Assert.Null(DiscoverySocket.SubnetBroadcast(IPAddress.Parse(address), IPAddress.Parse(mask)));
    }

    /// <summary>Broadcast addresses for unit tests: the case where a host address is
        /// already its own subnet's broadcast must not be mistaken for a unicast address.</summary>
        [Theory]
        [InlineData("192.168.50.7", "255.255.255.248")]
        public void Host_on_the_broadcast_address_still_resolves(string address, string mask)
        {
            var broadcast = DiscoverySocket.SubnetBroadcast(IPAddress.Parse(address), IPAddress.Parse(mask));
            Assert.Equal(IPAddress.Parse(address), broadcast);
        }

        [Fact]
        public void Null_mask_and_ipv6_are_rejected()
    {
        Assert.Null(DiscoverySocket.SubnetBroadcast(IPAddress.Parse("192.168.1.2"), null));
        Assert.Null(DiscoverySocket.SubnetBroadcast(
            IPAddress.Parse("fe80::1"), IPAddress.Parse("255.255.255.0")));
    }

    [Fact]
    public void Broadcast_endpoints_are_directed_broadcasts_on_the_discovery_port()
    {
        var endpoints = DiscoverySocket.GetBroadcastEndpoints();

        // A machine may have no usable IPv4 interface; every endpoint returned
        // must still be a directed broadcast, never a unicast host or loopback.
        foreach (var endpoint in endpoints)
        {
            Assert.Equal(DiscoveryMessage.DefaultPort, endpoint.Port);
            Assert.NotEqual(IPAddress.Broadcast, endpoint.Address);
            Assert.False(IPAddress.IsLoopback(endpoint.Address));
            Assert.Equal(AddressFamily.InterNetwork, endpoint.Address.AddressFamily);
        }
    }

    [Fact]
    public void Sends_after_dispose_throw()
    {
        var socket = new DiscoverySocket(Any());
        socket.Dispose();

        Assert.Throws<ObjectDisposedException>(() =>
            socket.Send(new byte[8], new IPEndPoint(IPAddress.Loopback, 9)));
        Assert.Throws<ObjectDisposedException>(() => socket.Receive(out _, out _));
    }

    [Fact]
    public void Dispose_is_idempotent()
    {
        var socket = new DiscoverySocket(Any());
        socket.Dispose();
        socket.Dispose();
    }

    private static (byte[] PrivateKey, byte[] PublicKey, byte[] DeviceId) NewClientIdentity()
    {
        var privateKey = RandomNumberGenerator.GetBytes(SessionCrypto.KeySize);
        var publicKey = SessionCrypto.GenerateKeyPair(privateKey);
        return (privateKey, publicKey, SHA256.HashData(publicKey));
    }

    private static bool PollReceive(
        DiscoverySocket socket, out IPEndPoint? sender, out ReadOnlyMemory<byte> datagram)
    {
        for (int attempt = 0; attempt < 300; attempt++)
        {
            if (socket.Receive(out sender, out datagram)) return true;
            Thread.Sleep(1);
        }
        sender = null;
        datagram = default;
        return false;
    }

    /// <summary>Alternates polls of both state machines until neither has mail.</summary>
    private static void Pump(DiscoveryListener listener, DiscoveryClient client)
    {
        for (int round = 0; round < 200; round++)
        {
            bool any = false;
            bool moved = true;
            while (moved)
            {
                moved = PollOnce(listener) | PollOnce(client);
                any |= moved;
            }
            if (!any) return;
        }
    }

    private static bool PollOnce(DiscoveryListener listener) => listener.Poll() is not null;

    private static bool PollOnce(DiscoveryClient client) => client.Poll() is not null;
}