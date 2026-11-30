using System.Net;
using System.Security.Cryptography;
using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;
using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class DiscoveryMessageTests
{
    private static readonly byte[] DeviceId = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] PublicKey = Enumerable.Range(0, 32).Select(i => (byte)(200 - i)).ToArray();

    [Theory]
    [InlineData(DiscoveryMessageType.Probe, false)]
    [InlineData(DiscoveryMessageType.Announce, true)]
    [InlineData(DiscoveryMessageType.PairRequest, true)]
    [InlineData(DiscoveryMessageType.PairAccepted, true)]
    [InlineData(DiscoveryMessageType.PairDeclined, true)]
    [InlineData(DiscoveryMessageType.WelcomeBack, true)]
    public void Round_trip_preserves_every_field(DiscoveryMessageType type, bool carriesKey)
    {
        Assert.Equal(carriesKey, DiscoveryMessage.CarriesPublicKey(type));

        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            buffer, type, protocolVersion: 7, DeviceId, "Living Room PC", PublicKey);

        int expected = DiscoveryMessage.HeaderSize + DiscoveryMessage.DeviceIdSize + "Living Room PC".Length
            + (carriesKey ? DiscoveryMessage.PublicKeySize : 0);
        Assert.Equal(expected, length);

        var parsed = DiscoveryMessage.TryParse(buffer.AsSpan(0, length));
        Assert.NotNull(parsed);
        Assert.Equal(type, parsed!.Type);
        Assert.Equal(7, parsed.ProtocolVersion);
        Assert.Equal("Living Room PC", parsed.Name);
        Assert.Equal(DeviceId, parsed.DeviceId);
        if (carriesKey)
        {
            Assert.Equal(PublicKey, parsed.PublicKey);
        }
        else
        {
            Assert.Null(parsed.PublicKey);
        }
    }

    [Fact]
    public void Max_size_covers_header_device_id_name_and_key()
    {
        Assert.Equal(5 + 32 + 64 + 32, DiscoveryMessage.MaxSize);
    }

    [Fact]
    public void Probe_min_size_excludes_the_key()
    {
        Assert.Equal(DiscoveryMessage.HeaderSize + DiscoveryMessage.DeviceIdSize,
            DiscoveryMessage.MinSize(DiscoveryMessageType.Probe));
        Assert.Equal(DiscoveryMessage.HeaderSize + DiscoveryMessage.DeviceIdSize + DiscoveryMessage.PublicKeySize,
            DiscoveryMessage.MinSize(DiscoveryMessageType.Announce));
    }

    [Fact]
    public void Empty_name_is_legal()
    {
        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(buffer, DiscoveryMessageType.Probe, 1, DeviceId, "");
        var parsed = DiscoveryMessage.TryParse(buffer.AsSpan(0, length));
        Assert.NotNull(parsed);
        Assert.Equal("", parsed!.Name);
    }

    [Fact]
    public void Multibyte_name_round_trips()
    {
        var buffer = new byte[DiscoveryMessage.MaxSize];
        const string name = "Réalité 🎧 PC";
        int length = DiscoveryMessage.Write(buffer, DiscoveryMessageType.Probe, 1, DeviceId, name);
        var parsed = DiscoveryMessage.TryParse(buffer.AsSpan(0, length));
        Assert.NotNull(parsed);
        Assert.Equal(name, parsed!.Name);
    }

    [Fact]
    public void Name_at_the_byte_limit_is_accepted_and_one_over_is_rejected()
    {
        var buffer = new byte[DiscoveryMessage.MaxSize];
        Assert.True(DiscoveryMessage.Write(
            buffer, DiscoveryMessageType.Probe, 1, DeviceId, new string('a', 64)) > 0);

        Assert.Throws<ArgumentException>(() =>
        {
            var small = new byte[DiscoveryMessage.MaxSize];
            DiscoveryMessage.Write(small, DiscoveryMessageType.Probe, 1, DeviceId, new string('a', 65));
        });
    }

    [Fact]
    public void Key_bearing_type_without_a_key_is_rejected_at_write()
    {
        Assert.Throws<ArgumentException>(() =>
        {
            var buffer = new byte[DiscoveryMessage.MaxSize];
            DiscoveryMessage.Write(buffer, DiscoveryMessageType.Announce, 1, DeviceId, "PC");
        });
    }

    [Fact]
    public void Wrong_magic_is_rejected()
    {
        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(buffer, DiscoveryMessageType.Probe, 1, DeviceId, "PC");
        buffer[0] = 0xA7; // the session datagram's magic, not discovery's
        Assert.Null(DiscoveryMessage.TryParse(buffer.AsSpan(0, length)));
    }

    [Fact]
    public void Wrong_version_is_rejected()
    {
        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(buffer, DiscoveryMessageType.Probe, 1, DeviceId, "PC");
        buffer[1] = DiscoveryMessage.Version + 1;
        Assert.Null(DiscoveryMessage.TryParse(buffer.AsSpan(0, length)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(255)]
    public void Unknown_type_is_rejected(byte type)
    {
        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(buffer, DiscoveryMessageType.Probe, 1, DeviceId, "PC");
        buffer[2] = type;
        Assert.Null(DiscoveryMessage.TryParse(buffer.AsSpan(0, length)));
    }

    [Fact]
    public void Truncated_datagram_is_rejected()
    {
        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(buffer, DiscoveryMessageType.PairRequest, 1, DeviceId, "PC", PublicKey);

        // Everything from "no header" up to "one byte short".
        for (int cut = 0; cut < length; cut++)
        {
            Assert.Null(DiscoveryMessage.TryParse(buffer.AsSpan(0, cut)));
        }
        Assert.NotNull(DiscoveryMessage.TryParse(buffer.AsSpan(0, length)));
    }

    [Fact]
    public void Trailing_junk_is_rejected()
    {
        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(buffer, DiscoveryMessageType.Probe, 1, DeviceId, "PC");
        buffer[length] = 0xFF;
        Assert.Null(DiscoveryMessage.TryParse(buffer.AsSpan(0, length + 1)));
    }

    [Fact]
    public void Name_length_beyond_the_datagram_is_rejected()
    {
        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(buffer, DiscoveryMessageType.Probe, 1, DeviceId, "PC");
        buffer[4] = (byte)(length - DiscoveryMessage.HeaderSize - DiscoveryMessage.DeviceIdSize + 1);
        Assert.Null(DiscoveryMessage.TryParse(buffer.AsSpan(0, length)));
    }

    [Fact]
    public void Wrong_device_id_length_is_rejected_at_write()
    {
        Assert.Throws<ArgumentException>(() =>
        {
            var buffer = new byte[DiscoveryMessage.MaxSize];
            DiscoveryMessage.Write(buffer, DiscoveryMessageType.Probe, 1, new byte[31], "PC");
        });
    }

    [Fact]
    public void Invalid_utf8_in_the_name_is_replaced_not_fatal()
    {
        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(buffer, DiscoveryMessageType.Probe, 1, DeviceId, "PC");

        // Overwrite the name with a lone continuation byte: invalid UTF-8.
        int nameOffset = DiscoveryMessage.HeaderSize + DiscoveryMessage.DeviceIdSize;
        length = nameOffset + 1;
        buffer[4] = 1;
        buffer[nameOffset] = 0x80;

        var parsed = DiscoveryMessage.TryParse(buffer.AsSpan(0, length));
        Assert.NotNull(parsed);
        Assert.Equal("\uFFFD", parsed!.Name);
    }
}

public class DiscoveryListenerTests
{
    private const int SendLimit = 8;

    private static (DiscoveryHarness Harness, DiscoveryListener Listener) NewScenario(
        Func<string, bool>? approve = null,
        Func<DateTime>? clock = null)
    {
        var harness = new DiscoveryHarness();
        var listener = DiscoveryTestData.NewListener(harness, approve, clock);
        return (harness, listener);
    }

    /// <summary>Encodes a discovery datagram and places it in the given endpoint's
        /// inbox as if it arrived from <paramref name="from"/>.</summary>
    private static void Inject(
        InMemoryEndpoint endpoint,
        DiscoveryPayloadLike message,
        IPEndPoint from)
    {
        var buffer = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            buffer,
            message.Type,
            DiscoveryMessage.Version,
            message.DeviceId,
            message.Name,
            message.PublicKey ?? Array.Empty<byte>());
            endpoint.ReceiveRaw(buffer.AsSpan(0, length).ToArray(), from);
    }

    [Fact]
    public void Probe_is_answered_with_a_unicast_announce_to_the_prober()
    {
        var (harness, listener) = NewScenario();
        var client = new InMemoryEndpoint(new IPEndPoint(IPAddress.Parse("192.168.1.20"), 50001));

        var (_, clientPublicKey, clientId) = DiscoveryTestData.NewIdentity();
        Inject(harness.Streamer, new(clientId, clientPublicKey, "Headset", DiscoveryMessageType.Probe), client.Address);

        listener.Poll();

        Assert.Single(harness.Streamer.Sent);
        var announce = harness.Streamer.Sent[0];
        Assert.Equal(client.Address, announce.To);
        Assert.NotEqual(IPAddress.Broadcast, announce.To.Address);

        var parsed = DiscoveryMessage.TryParse(announce.Payload);
        Assert.NotNull(parsed);
        Assert.Equal(DiscoveryMessageType.Announce, parsed!.Type);
        Assert.Equal("Test PC", parsed.Name);
        Assert.NotNull(parsed.PublicKey);
    }

    [Fact]
    public void Announce_advertises_the_streamers_own_identity()
    {
        var harness = new DiscoveryHarness();
        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        var listener = new DiscoveryListener(
            deviceId, publicKey, "PC", DiscoveryMessage.Version,
            harness.Streamer.Receive, harness.Streamer.Send, _ => false);

        var (_, clientPublicKey, clientId) = DiscoveryTestData.NewIdentity();
        Inject(harness.Streamer, new(clientId, clientPublicKey, "HMD", DiscoveryMessageType.Probe), harness.Client.Address);
        listener.Poll();

        var parsed = DiscoveryMessage.TryParse(harness.Streamer.Sent[0].Payload)!;
        Assert.Equal(deviceId, parsed.DeviceId);
        Assert.Equal(publicKey, parsed.PublicKey);
        Assert.Equal(SHA256.HashData(parsed.PublicKey!), parsed.DeviceId);
    }

    [Fact]
    public void Unknown_device_requesting_a_pair_raises_the_event_and_sends_nothing()
    {
        var (harness, listener) = NewScenario();
        DiscoveryPayload? raised = null;
        listener.PairRequested += p => raised = p;

        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        Inject(harness.Streamer, new(deviceId, publicKey, "Headset", DiscoveryMessageType.PairRequest), harness.Client.Address);

        listener.Poll();

        Assert.NotNull(raised);
        Assert.Equal(deviceId, raised!.DeviceId);
        Assert.Equal("Headset", raised.Name);
        Assert.Empty(harness.Streamer.Sent); // silence while the user decides
    }

    [Fact]
    public void Approve_sends_pair_accepted_to_the_requesting_endpoint()
    {
        var (harness, listener) = NewScenario();
        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        Inject(harness.Streamer, new(deviceId, publicKey, "Headset", DiscoveryMessageType.PairRequest), harness.Client.Address);
        listener.Poll();

        Assert.True(listener.Approve(deviceId));

        Assert.Single(harness.Streamer.Sent);
        var reply = DiscoveryMessage.TryParse(harness.Streamer.Sent[0].Payload)!;
        Assert.Equal(DiscoveryMessageType.PairAccepted, reply.Type);
        Assert.Equal(harness.Client.Address, harness.Streamer.Sent[0].To);
    }

    [Fact]
    public void Decline_sends_pair_declined()
    {
        var (harness, listener) = NewScenario();
        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        Inject(harness.Streamer, new(deviceId, publicKey, "Headset", DiscoveryMessageType.PairRequest), harness.Client.Address);
        listener.Poll();

        Assert.True(listener.Decline(deviceId));
        Assert.Equal(DiscoveryMessageType.PairDeclined,
            DiscoveryMessage.TryParse(harness.Streamer.Sent[0].Payload)!.Type);
    }

    [Fact]
    public void Approving_a_device_that_never_asked_does_nothing()
    {
        var (harness, listener) = NewScenario();
        var (_, _, deviceId) = DiscoveryTestData.NewIdentity();

        Assert.False(listener.Approve(deviceId));
        Assert.Empty(harness.Streamer.Sent);
    }

    [Fact]
    public void Spoofed_request_whose_id_does_not_match_its_key_is_dropped()
    {
        var (harness, listener) = NewScenario();
        DiscoveryPayload? raised = null;
        listener.PairRequested += p => raised = p;

        // A real key, but an id that is not its hash: the attacker asserts someone
        // else's identity while holding a different key.
        var (_, publicKey, _) = DiscoveryTestData.NewIdentity();
        Inject(harness.Streamer,
            new(new byte[32], publicKey, "Impostor", DiscoveryMessageType.PairRequest),
            harness.Client.Address);

        Assert.Null(listener.Poll());
        Assert.Null(raised);
        Assert.Empty(harness.Streamer.Sent);
    }

    [Fact]
    public void Pre_approved_device_gets_welcome_back_without_a_dialog()
    {
        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        bool dialogRaised = false;
        var harness = new DiscoveryHarness();
                var (_, streamerPublic, streamerId) = DiscoveryTestData.NewIdentity();
                var listener = new DiscoveryListener(
                    streamerId,
                    streamerPublic,
                    "PC",
            DiscoveryMessage.Version,
            harness.Streamer.Receive,
            harness.Streamer.Send,
            _ => true);
        listener.PairRequested += _ => dialogRaised = true;

        Inject(harness.Streamer, new(deviceId, publicKey, "Headset", DiscoveryMessageType.PairRequest), harness.Client.Address);
        listener.Poll();

        Assert.False(dialogRaised);
        Assert.Single(harness.Streamer.Sent);
        Assert.Equal(DiscoveryMessageType.WelcomeBack,
            DiscoveryMessage.TryParse(harness.Streamer.Sent[0].Payload)!.Type);
    }

    [Fact]
    public void Repeated_request_raises_the_dialog_only_once()
    {
        var (harness, listener) = NewScenario();
        int raised = 0;
        listener.PairRequested += _ => raised++;

        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        var request = new DiscoveryPayloadLike(deviceId, publicKey, "Headset", DiscoveryMessageType.PairRequest);
        Inject(harness.Streamer, request, harness.Client.Address);
        Inject(harness.Streamer, request, harness.Client.Address);
        Inject(harness.Streamer, request, harness.Client.Address);

        harness.Streamer.DeliverTo(listener);

        Assert.Equal(1, raised);
    }

    [Fact]
    public void Expired_request_is_forgotten_without_a_reply()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var (harness, listener) = NewScenario(clock: () => now);

        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        Inject(harness.Streamer, new(deviceId, publicKey, "Headset", DiscoveryMessageType.PairRequest), harness.Client.Address);
        listener.Poll();
        Assert.True(listener.TryGetPending(deviceId, out _, out _));

        now += DiscoveryListener.PairRequestTimeout + TimeSpan.FromSeconds(1);
        listener.ExpirePending();

        Assert.False(listener.TryGetPending(deviceId, out _, out _));
        Assert.False(listener.Approve(deviceId));
        Assert.Empty(harness.Streamer.Sent);
    }

    [Fact]
    public void Request_within_the_timeout_stays_actionable()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var (harness, listener) = NewScenario(clock: () => now);

        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        Inject(harness.Streamer, new(deviceId, publicKey, "Headset", DiscoveryMessageType.PairRequest), harness.Client.Address);
        listener.Poll();

        now += DiscoveryListener.PairRequestTimeout - TimeSpan.FromSeconds(1);
        listener.ExpirePending();

        Assert.True(listener.Approve(deviceId));
    }

    [Fact]
    public void Foreign_and_malformed_datagrams_are_ignored()
    {
        var (harness, listener) = NewScenario();

        harness.Client.Send(new byte[] { 1, 2, 3 }, harness.Streamer.Address);

        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        var announce = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            announce, DiscoveryMessageType.Announce, DiscoveryMessage.Version, deviceId, "PC", publicKey);
        harness.Client.Send(announce.AsSpan(0, length), harness.Streamer.Address);

        harness.Streamer.DeliverTo(listener);

        Assert.Empty(harness.Streamer.Sent);
        Assert.False(listener.TryGetPending(deviceId, out _, out _));
    }

    [Fact]
    public void Constructor_rejects_an_id_that_is_not_the_keys_hash()
    {
        var (_, publicKey, _) = DiscoveryTestData.NewIdentity();
        var harness = new DiscoveryHarness();

        Assert.Throws<ArgumentException>(() => new DiscoveryListener(
            new byte[32], publicKey, "PC", 1,
            harness.Streamer.Receive, harness.Streamer.Send, _ => false));
    }

    private sealed record DiscoveryPayloadLike(
        byte[] DeviceId, byte[] PublicKey, string Name, DiscoveryMessageType Type);
}

public class DiscoveryClientTests
{
    [Fact]
    public void Constructor_rejects_a_mismatched_device_id()
    {
        var harness = new DiscoveryHarness();
        var (_, publicKey, _) = DiscoveryTestData.NewIdentity();

        Assert.Throws<ArgumentException>(() => new DiscoveryClient(
            new byte[32], publicKey, "Headset", 1,
            harness.Client.Receive, harness.Client.Send));
    }

    [Fact]
    public void Probe_is_broadcast_and_carries_no_key()
    {
        var harness = new DiscoveryHarness();
        var client = DiscoveryTestData.NewClient(harness);
        var broadcast = new IPEndPoint(IPAddress.Parse("192.168.1.255"), DiscoveryMessage.DefaultPort);

        client.SendProbe(broadcast);

        Assert.Single(harness.Client.Sent);
        var sent = harness.Client.Sent[0];
        Assert.Equal(broadcast, sent.To);

        var parsed = DiscoveryMessage.TryParse(sent.Payload)!;
        Assert.Equal(DiscoveryMessageType.Probe, parsed.Type);
        Assert.Null(parsed.PublicKey);
    }

    [Fact]
    public void Should_probe_is_rate_limited()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var harness = new DiscoveryHarness();
        var client = DiscoveryTestData.NewClient(harness, () => now);

        Assert.True(client.ShouldProbe());
        client.SendProbe(new IPEndPoint(IPAddress.Parse("192.168.1.255"), 1));
        Assert.False(client.ShouldProbe());

        now += DiscoveryClient.ProbeInterval;
        Assert.True(client.ShouldProbe());
    }

    [Fact]
    public void Announce_records_the_streamer_and_its_endpoint()
    {
        var harness = new DiscoveryHarness();
        var client = DiscoveryTestData.NewClient(harness);

        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        var announce = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            announce, DiscoveryMessageType.Announce, DiscoveryMessage.Version, deviceId, "PC", publicKey);
        harness.Streamer.Send(announce.AsSpan(0, length), harness.Client.Address);

        client.Poll();

        Assert.Single(client.Streamers);
        var key = Convert.ToBase64String(deviceId);
        Assert.Equal("PC", client.Streamers[key].Name);
        Assert.Equal(harness.Streamer.Address, client.GetEndpoint(deviceId));
    }

    [Fact]
    public void Request_pairing_targets_the_recorded_streamer_endpoint()
    {
        var harness = new DiscoveryHarness();
        var client = DiscoveryTestData.NewClient(harness);
        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();

        var announce = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            announce, DiscoveryMessageType.Announce, DiscoveryMessage.Version, deviceId, "PC", publicKey);
        harness.Streamer.Send(announce.AsSpan(0, length), harness.Client.Address);
        client.Poll();

        harness.Client.Sent.Clear();
        client.RequestPairing(client.Streamers[Convert.ToBase64String(deviceId)]);

        Assert.Single(harness.Client.Sent);
        Assert.Equal(harness.Streamer.Address, harness.Client.Sent[0].To);
        var parsed = DiscoveryMessage.TryParse(harness.Client.Sent[0].Payload)!;
        Assert.Equal(DiscoveryMessageType.PairRequest, parsed.Type);
        Assert.NotNull(parsed.PublicKey);
    }

    [Fact]
    public void Request_pairing_for_an_unseen_streamer_throws()
    {
        var harness = new DiscoveryHarness();
        var client = DiscoveryTestData.NewClient(harness);
        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();

        Assert.Throws<InvalidOperationException>(() =>
            client.RequestPairing(new DiscoveryPayload(
                DiscoveryMessageType.Announce, 1, deviceId, "PC", publicKey)));
    }

    [Fact]
    public void Pair_accepted_marks_the_streamer_approved()
    {
        var harness = new DiscoveryHarness();
        var client = DiscoveryTestData.NewClient(harness);
        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();

        DiscoveryPayload? decided = null;
        client.PairingDecided += p => decided = p;

        var accepted = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            accepted, DiscoveryMessageType.PairAccepted, DiscoveryMessage.Version, deviceId, "PC", publicKey);
        harness.Streamer.Send(accepted.AsSpan(0, length), harness.Client.Address);

        client.Poll();

        Assert.Single(client.Approved);
        Assert.Equal(DiscoveryMessageType.PairAccepted, decided!.Type);
    }

    [Fact]
    public void Welcome_back_marks_the_streamer_approved_without_any_pairing_dialog()
    {
        var harness = new DiscoveryHarness();
        var client = DiscoveryTestData.NewClient(harness);
        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();

        var welcome = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            welcome, DiscoveryMessageType.WelcomeBack, DiscoveryMessage.Version, deviceId, "PC", publicKey);
        harness.Streamer.Send(welcome.AsSpan(0, length), harness.Client.Address);

        client.Poll();

        Assert.Single(client.Approved);
        Assert.NotNull(client.Approved[Convert.ToBase64String(deviceId)].PublicKey);
    }

    [Fact]
    public void Declined_is_surfaced_but_not_approved()
    {
        var harness = new DiscoveryHarness();
        var client = DiscoveryTestData.NewClient(harness);
        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();

        DiscoveryPayload? decided = null;
        client.PairingDecided += p => decided = p;

        var declined = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            declined, DiscoveryMessageType.PairDeclined, DiscoveryMessage.Version, deviceId, "PC", publicKey);
        harness.Streamer.Send(declined.AsSpan(0, length), harness.Client.Address);

        client.Poll();

        Assert.Empty(client.Approved);
        Assert.Equal(DiscoveryMessageType.PairDeclined, decided!.Type);
    }

    [Fact]
    public void Decision_with_a_spoofed_identity_is_dropped()
    {
        var harness = new DiscoveryHarness();
        var client = DiscoveryTestData.NewClient(harness);
        var (_, publicKey, _) = DiscoveryTestData.NewIdentity();

        var spoof = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            spoof, DiscoveryMessageType.PairAccepted, DiscoveryMessage.Version, new byte[32], "PC", publicKey);
        harness.Streamer.Send(spoof.AsSpan(0, length), harness.Client.Address);

        Assert.Null(client.Poll());
        Assert.Empty(client.Approved);
    }

    [Fact]
    public void Prune_forgets_streamers_older_than_the_given_age()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var harness = new DiscoveryHarness();
        var client = DiscoveryTestData.NewClient(harness, () => now);

        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        var announce = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            announce, DiscoveryMessageType.Announce, DiscoveryMessage.Version, deviceId, "PC", publicKey);
        harness.Streamer.Send(announce.AsSpan(0, length), harness.Client.Address);
        client.Poll();
        Assert.Single(client.Streamers);

        client.Prune(TimeSpan.FromSeconds(5));
        Assert.Single(client.Streamers); // still fresh

        now += TimeSpan.FromSeconds(6);
        client.Prune(TimeSpan.FromSeconds(5));

        Assert.Empty(client.Streamers);
        Assert.Null(client.GetEndpoint(deviceId));
    }

    [Fact]
    public void Foreign_message_types_are_ignored_on_the_client()
    {
        var harness = new DiscoveryHarness();
        var client = DiscoveryTestData.NewClient(harness);

        var (_, publicKey, deviceId) = DiscoveryTestData.NewIdentity();
        var probe = new byte[DiscoveryMessage.MaxSize];
        int length = DiscoveryMessage.Write(
            probe, DiscoveryMessageType.Probe, DiscoveryMessage.Version, deviceId, "PC");
        harness.Streamer.Send(probe.AsSpan(0, length), harness.Client.Address);

        var request = new byte[DiscoveryMessage.MaxSize];
        length = DiscoveryMessage.Write(
            request, DiscoveryMessageType.PairRequest, DiscoveryMessage.Version, deviceId, "PC", publicKey);
        harness.Streamer.Send(request.AsSpan(0, length), harness.Client.Address);

        harness.Client.DeliverTo(client);

        Assert.Empty(client.Streamers);
        Assert.Empty(client.Approved);
    }
}

/// <summary>
/// The full discovery and pairing flow over the real state machines and wire encoding:
/// broadcast → announce → pair request → PC approval → approved, and then the
/// session keys the two sides derive agree for fast reconnect without re-pairing.
/// </summary>
public class DiscoveryFlowTests
{
    [Fact]
    public void Full_pairing_flow_ends_with_an_approved_device_and_shared_session_keys()
    {
        var harness = new DiscoveryHarness();
        var (clientPrivate, clientPublic, clientId) = DiscoveryTestData.NewIdentity();
        var (streamerPrivate, streamerPublic, streamerId) = DiscoveryTestData.NewIdentity();

        var client = new DiscoveryClient(
            clientId, clientPublic, "Quest 3", DiscoveryMessage.Version,
            harness.Client.Receive, harness.Client.Send);

        DiscoveryPayload? requested = null;
        var listener = new DiscoveryListener(
            streamerId, streamerPublic, "Gaming PC", DiscoveryMessage.Version,
            harness.Streamer.Receive, harness.Streamer.Send, _ => false);
        listener.PairRequested += p => requested = p;

        // 1. Headset broadcasts a probe; PC answers with a unicast announce.
        client.SendProbe(new IPEndPoint(IPAddress.Parse("192.168.1.255"), DiscoveryMessage.DefaultPort));
        harness.Pump(listener, client);
        Assert.Single(client.Streamers);

        // 2. Headset asks the streamer to pair.
        var streamer = client.Streamers[Convert.ToBase64String(streamerId)];
        client.RequestPairing(streamer);
        harness.Pump(listener, client);
        Assert.NotNull(requested);
        Assert.Equal(clientId, requested!.DeviceId);

        // 3. The user approves on the PC.
        Assert.True(listener.Approve(clientId));
        harness.Pump(listener, client);
        Assert.Single(client.Approved);

        // 4. Both sides derive the same session keys from the keys discovery carried.
        const uint sessionId = 0x1234_5678;
        using var streamerKeys = SessionCrypto.DeriveKeys(
            streamerPrivate, requested.PublicKey!, streamerPublic, sessionId, SessionRole.Streamer);
        using var clientKeys = SessionCrypto.DeriveKeys(
            clientPrivate, streamer.PublicKey!, clientPublic, sessionId, SessionRole.Client);

        Assert.Equal(streamerKeys.SendKey, clientKeys.RecvKey);
                Assert.Equal(streamerKeys.RecvKey, clientKeys.SendKey);

        // And a datagram encrypted by one side authenticates at the other.
        using var streamerSession = new SecureSession(streamerKeys, sessionId);
        using var clientSession = new SecureSession(clientKeys, sessionId);
        var plaintext = "tracking pose"u8.ToArray();
                var header = new DatagramHeader
                {
                    Version = SessionCrypto.ProtocolVersion,
                    Channel = Channel.Tracking,
                    Flags = DatagramFlags.None,
                    SessionId = sessionId,
                    FrameIndex = 0,
                    FragmentIndex = 0,
                    FragmentCount = 1,
                    ViewIndex = 0,
                };
                var sealedPayload = new byte[plaintext.Length + SessionCrypto.TagSize];
                streamerSession.Protect(ref header, plaintext, sealedPayload);

                var opened = new byte[plaintext.Length];
                bool ok = clientSession.TryOpen(header, sealedPayload, opened, out int openedLength);
                Assert.True(ok);
                Assert.Equal(plaintext.Length, openedLength);
                Assert.Equal(plaintext, opened);
            }

    [Fact]
    public void A_previously_approved_device_reconnects_with_no_re_pairing_dialog()
    {
        var harness = new DiscoveryHarness();
        var (_, clientPublic, clientId) = DiscoveryTestData.NewIdentity();

        var client = new DiscoveryClient(
            clientId, clientPublic, "Quest 3", DiscoveryMessage.Version,
            harness.Client.Receive, harness.Client.Send);

        int dialogs = 0;
                var (_, streamerPublic, streamerId) = DiscoveryTestData.NewIdentity();
                var listener = new DiscoveryListener(
                    streamerId,
                    streamerPublic,
                    "Gaming PC",
            DiscoveryMessage.Version,
            harness.Streamer.Receive,
            harness.Streamer.Send,
            _ => true); // the device is already approved
        listener.PairRequested += _ => dialogs++;

        // After a Wi-Fi roam the headset re-probes and re-requests on its own.
        client.SendProbe(new IPEndPoint(IPAddress.Parse("192.168.1.255"), DiscoveryMessage.DefaultPort));
        harness.Pump(listener, client);
        client.RequestPairing(client.Streamers[Convert.ToBase64String(listener.DeviceId)]);
        harness.Pump(listener, client);

        Assert.Equal(0, dialogs);
        Assert.Single(client.Approved);
        Assert.Equal(DiscoveryMessageType.WelcomeBack, client.Approved[Convert.ToBase64String(listener.DeviceId)].Type);
    }
}