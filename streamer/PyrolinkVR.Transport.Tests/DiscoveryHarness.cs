using System.Net;
using System.Security.Cryptography;
using PyrolinkVR.Transport;

namespace PyrolinkVR.Transport.Tests;

/// <summary>
/// An in-memory datagram link between two endpoints. Sending appends to the peer's
/// inbox, so the discovery state machines run against the real wire encoding with
/// no sockets, no threads and no timing.
/// </summary>
public sealed class DiscoveryHarness
{
    public InMemoryEndpoint Streamer { get; }
    public InMemoryEndpoint Client { get; }

    public DiscoveryHarness()
    {
        Streamer = new InMemoryEndpoint(new IPEndPoint(IPAddress.Parse("192.168.1.10"), 50000));
        Client = new InMemoryEndpoint(new IPEndPoint(IPAddress.Parse("192.168.1.20"), 50001));
        Streamer.Peer = Client;
        Client.Peer = Streamer;
    }

    /// <summary>
    /// Feeds every queued datagram to the matching state machine, round-robin,
    /// until both queues are empty. Reply loops therefore settle without any
    /// artificial round cap: each side only sends in response to an input.
    /// </summary>
    public void Pump(DiscoveryListener listener, DiscoveryClient client)
    {
        for (int guard = 0; guard < 64; guard++)
        {
            bool moved = Streamer.DeliverTo(listener);
            moved |= Client.DeliverTo(client);
            if (!moved) return;
        }
        throw new InvalidOperationException("discovery did not quiesce; a reply loop is ringing");
    }
}

/// <summary>One end of the in-memory link: an address, an inbox and a send log.</summary>
public sealed class InMemoryEndpoint
{
    private readonly Queue<Datagram> _inbox = new();

    public InMemoryEndpoint(IPEndPoint address) => Address = address;

    public IPEndPoint Address { get; }
    public InMemoryEndpoint? Peer { get; set; }

    /// <summary>Everything this endpoint has sent, for wire assertions.</summary>
    public List<Datagram> Sent { get; } = new();

    /// <summary>Receive delegate for the state machine under test.</summary>
    public bool Receive(out IPEndPoint? sender, out ReadOnlyMemory<byte> datagram)
    {
        if (_inbox.Count == 0)
        {
            sender = null;
            datagram = default;
            return false;
        }
        var d = _inbox.Dequeue();
        sender = d.From;
        datagram = d.Payload;
        return true;
    }

    /// <summary>Send delegate for the state machine under test.</summary>
    public void Send(ReadOnlySpan<byte> datagram, IPEndPoint to)
    {
        var payload = datagram.ToArray();
        Sent.Add(new Datagram(Address, to, payload));
        Peer?._inbox.Enqueue(new Datagram(Address, to, payload));
    }

    /// <summary>Places a datagram into this endpoint's inbox as if it arrived from
        /// <paramref name="from"/>, without logging it in <see cref="Sent"/>.</summary>
        public void ReceiveRaw(byte[] payload, IPEndPoint from) =>
            _inbox.Enqueue(new Datagram(from, Address, payload));

        /// <summary>Polls the listener once per queued datagram. Returns true if it
        /// consumed anything.</summary>
        public bool DeliverTo(DiscoveryListener listener)
    {
        bool any = false;
        while (_inbox.Count > 0)
        {
            listener.Poll();
            any = true;
        }
        return any;
    }

    /// <summary>Polls the client once per queued datagram.</summary>
    public bool DeliverTo(DiscoveryClient client)
    {
        bool any = false;
        while (_inbox.Count > 0)
        {
            client.Poll();
            any = true;
        }
        return any;
    }

    public sealed record Datagram(IPEndPoint From, IPEndPoint To, byte[] Payload);
}

/// <summary>A matched (private key, public key, device id) triple: the device id is
/// SHA-256 of the public key, exactly as the protocol requires.</summary>
public static class DiscoveryTestData
{
    public static (byte[] PrivateKey, byte[] PublicKey, byte[] DeviceId) NewIdentity()
    {
        var privateKey = RandomNumberGenerator.GetBytes(SessionCrypto.KeySize);
        var publicKey = SessionCrypto.GenerateKeyPair(privateKey);
        var deviceId = SHA256.HashData(publicKey);
        return (privateKey, publicKey, deviceId);
    }

    public static DiscoveryListener NewListener(
        DiscoveryHarness harness,
        Func<string, bool>? approve = null,
        Func<DateTime>? clock = null)
    {
        var (_, publicKey, deviceId) = NewIdentity();
        return new DiscoveryListener(
            deviceId,
            publicKey,
            "Test PC",
            DiscoveryMessage.Version,
            harness.Streamer.Receive,
            harness.Streamer.Send,
            approve ?? (_ => false),
            clock);
    }

    public static DiscoveryClient NewClient(DiscoveryHarness harness, Func<DateTime>? clock = null)
    {
        var (_, publicKey, deviceId) = NewIdentity();
        return new DiscoveryClient(
            deviceId,
            publicKey,
            "Test Headset",
            DiscoveryMessage.Version,
            harness.Client.Receive,
            harness.Client.Send,
            clock);
    }
}