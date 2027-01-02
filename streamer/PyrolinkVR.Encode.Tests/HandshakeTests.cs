using System.Net;
using System.Net.Sockets;
using PyrolinkVR.Encode;
using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.BringUp.Tests;

/// <summary>
/// Pins the handshake between the streamer and the viewer, over real UDP sockets.
/// </summary>
/// <remarks>
/// <para>
/// This is the exchange that lets the two tools run as separate processes with no
/// hand-copied keys, and it had three bugs that each presented as something else:
/// </para>
/// <list type="bullet">
/// <item>The reply advertised a 0x0 canvas, because the host was created before capture was
/// probed. The viewer then built a zero-sized decoder and reported a streamer problem.</item>
/// <item>The client discarded the announced size, because a parse call kept its old
/// signature. Same symptom, different cause.</item>
/// <item>The host generated a fresh keypair when replying instead of using the one it would
/// derive with, so the two ends never agreed and every datagram failed authentication.</item>
/// </list>
/// <para>
/// All three are invisible without a test that actually completes a handshake and then
/// proves the derived keys interoperate, which is what this does.
/// </para>
/// </remarks>
public class HandshakeTests
{
    private readonly ITestOutputHelper _output;

    public HandshakeTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Handshake_round_trips_the_public_key_and_canvas()
    {
        var publicKey = SessionCrypto.GenerateKeyPair().PublicKey;
        var datagram = new byte[BringUpHandshake.Size];
        BringUpHandshake.Write(datagram, BringUpHandshake.RoleHostReply, publicKey, 2292, 960);

        Assert.True(BringUpHandshake.TryRead(datagram, out var role, out var parsed, out var width, out var height, out var layout));
        Assert.Equal(BringUpHandshake.RoleHostReply, role);
        Assert.Equal(publicKey, parsed);
        Assert.Equal(2292, width);
        Assert.Equal(960, height);
        // Default is mono: a desktop mirror must not be presented as stereo.
        Assert.Equal(BringUpHandshake.LayoutMono, layout);
    }

    [Fact]
    public void Handshake_carries_the_stereo_layout()
    {
        var publicKey = SessionCrypto.GenerateKeyPair().PublicKey;
        var datagram = new byte[BringUpHandshake.Size];
        BringUpHandshake.Write(datagram, BringUpHandshake.RoleHostReply, publicKey, 3840, 1920,
            BringUpHandshake.LayoutSideBySide);

        Assert.True(BringUpHandshake.TryRead(datagram, out _, out _, out var width, out var height, out var layout));
        Assert.Equal(3840, width);
        Assert.Equal(1920, height);
        Assert.Equal(BringUpHandshake.LayoutSideBySide, layout);
    }

    /// <summary>
    /// The layout must survive a real UDP exchange, not just a buffer round-trip: it is what
    /// tells the headset to split the canvas, and losing it silently shows a flat image.
    /// </summary>
    [Fact]
    public async Task Stereo_layout_survives_a_real_udp_handshake()
    {
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

        using var host = BringUpHandshakeHost.Create(IPAddress.Loopback, port,
            canvasWidth: 3840, canvasHeight: 1920, layout: BringUpHandshake.LayoutSideBySide);
        var hostTask = Task.Run(() => host.WaitForClient(10_000));

        using var viewer = BringUpHandshakeClient.Create();
        viewer.Connect(new IPEndPoint(IPAddress.Loopback, port), 10_000);
        _ = await hostTask;

        Assert.Equal(3840, viewer.CanvasWidth);
        Assert.Equal(1920, viewer.CanvasHeight);
        Assert.Equal(BringUpHandshake.LayoutSideBySide, viewer.Layout);
    }

    [Fact]
    public void Handshake_refuses_an_unknown_layout()
    {
        var publicKey = SessionCrypto.GenerateKeyPair().PublicKey;
        var datagram = new byte[BringUpHandshake.Size];
        BringUpHandshake.Write(datagram, BringUpHandshake.RoleHostReply, publicKey, 3840, 1920);
        // Neither mono nor side-by-side: guessing either way renders something wrong, so the
        // session must be refused rather than silently mis-presented.
        datagram[^1] = 9;
        Assert.False(BringUpHandshake.TryRead(datagram, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void Malformed_handshakes_are_rejected_not_thrown()
    {
        // This parses attacker-controlled input on an open UDP port.
        Assert.False(BringUpHandshake.TryRead([], out _, out _, out _, out _, out _));
        Assert.False(BringUpHandshake.TryRead(new byte[BringUpHandshake.Size - 1], out _, out _, out _, out _, out _));

        var wrongMagic = new byte[BringUpHandshake.Size];
        wrongMagic[0] = 0x00;
        Assert.False(BringUpHandshake.TryRead(wrongMagic, out _, out _, out _, out _, out _));

        var wrongVersion = new byte[BringUpHandshake.Size];
        wrongVersion[0] = BringUpHandshake.Magic;
        wrongVersion[1] = 99;
        Assert.False(BringUpHandshake.TryRead(wrongVersion, out _, out _, out _, out _, out _));

        var badRole = new byte[BringUpHandshake.Size];
        badRole[0] = BringUpHandshake.Magic;
        badRole[1] = BringUpHandshake.Version;
        badRole[2] = 7;
        Assert.False(BringUpHandshake.TryRead(badRole, out _, out _, out _, out _, out _));
    }

    [Fact]
    public async Task Handshake_over_udp_yields_working_session_keys_and_the_canvas()
    {
        // A free port, so a busy default or a parallel test cannot collide.
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

        using var host = BringUpHandshakeHost.Create(IPAddress.Loopback, port, canvasWidth: 1280, canvasHeight: 720);
        var hostTask = Task.Run(() => host.WaitForClient(10_000));

        using var viewer = BringUpHandshakeClient.Create();
        var hostPublicKey = viewer.Connect(new IPEndPoint(IPAddress.Loopback, port), 10_000);
        var (hostSees, clientPublicKey) = await hostTask;

        _output.WriteLine($"viewer local port {viewer.Port}, host saw {hostSees}");
        _output.WriteLine($"canvas announced {viewer.CanvasWidth}x{viewer.CanvasHeight}");

        // The announcement the viewer sizes its decoder from.
        Assert.Equal(1280, viewer.CanvasWidth);
        Assert.Equal(720, viewer.CanvasHeight);

        // Both sides must end up with the same keys, including the host's OWN keypair --
        // the bug was the host deriving with a pair it never advertised.
        Assert.Equal(SessionCrypto.KeySize, viewer.OwnKeys.PublicKey.Length);
        Assert.Equal(clientPublicKey, viewer.OwnKeys.PublicKey);

        using var hostKeys = SessionCrypto.DeriveKeys(
            host.OwnKeys.PrivateKey, clientPublicKey, host.OwnKeys.PublicKey, 1, SessionRole.Streamer);
        using var clientKeys = SessionCrypto.DeriveKeys(
            viewer.OwnKeys.PrivateKey, hostPublicKey, viewer.OwnKeys.PublicKey, 1, SessionRole.Client);

        Assert.Equal(hostKeys.SendKey, clientKeys.RecvKey);

        // And a datagram sealed by the host must open on the viewer.
        using var sender = new SecureSession(hostKeys, 1);
        using var receiver = new SecureSession(clientKeys, 1);

        var payload = "frame"u8.ToArray();
        var ciphertext = new byte[payload.Length + SessionCrypto.TagSize];
        var header = new DatagramHeader
        {
            Version = SessionCrypto.ProtocolVersion,
            Channel = PyrolinkVR.Protocol.Channel.Video,
            SessionId = 1,
            FragmentCount = 1,
        };
        sender.Protect(ref header, payload, ciphertext);

        var opened = new byte[payload.Length];
        Assert.True(receiver.TryOpen(header, ciphertext, opened, out _),
            "the viewer could not open the host's datagram; the handshake did not agree on keys");
        Assert.Equal(payload, opened);
    }

    [Fact]
    public void Host_times_out_when_no_viewer_connects()
    {
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

        using var host = BringUpHandshakeHost.Create(IPAddress.Loopback, port);
        var started = Environment.TickCount64;
        Assert.Throws<TimeoutException>(() => host.WaitForClient(300));
        Assert.True(Environment.TickCount64 - started >= 200, "the host returned before its timeout elapsed");
    }

    [Fact]
    public async Task Host_can_poll_second_client_hello_and_rotate_tracking_codec_without_recreating_host()
    {
        using var host = BringUpHandshakeHost.Create(IPAddress.Loopback, 0, 2880, 1440,
            BringUpHandshake.LayoutFoveated, 35, 35, 100, 100, true);
        Assert.False(host.TryPollClientHello(out _, out _, out _, out _));

        using var firstViewer = BringUpHandshakeClient.Create();
        var hostTask = Task.Run(() => host.WaitForClient(10_000));
        var firstHostPub = firstViewer.Connect(new IPEndPoint(IPAddress.Loopback, host.Port), 10_000);
        var (firstEndPoint, firstClientPub) = await hostTask;

        using var firstHostKeys = SessionCrypto.DeriveKeys(
            host.OwnKeys.PrivateKey, firstClientPub, host.OwnKeys.PublicKey, 1, SessionRole.Streamer);
        using var firstSession = new SecureSession(firstHostKeys, 1);
        var tracking = new TrackingReceiver(new DatagramCodec(firstSession));

        // Second client (or restarted headset process) reconnects to the still-open handshake host.
        using var secondViewer = BringUpHandshakeClient.Create();
        var secondTask = Task.Run(() => secondViewer.Connect(new IPEndPoint(IPAddress.Loopback, host.Port), 10_000));
        var deadline = Environment.TickCount64 + 5_000;
        IPEndPoint? resumedEp = null;
        byte[]? resumedKey = null;
        while (Environment.TickCount64 < deadline)
        {
            if (host.TryPollClientHello(out var ep, out var key, out _, out _))
            {
                resumedEp = ep;
                resumedKey = key;
                host.SendHostReply(ep, 2880, 1440, BringUpHandshake.LayoutFoveated, 35, 35, 100, 100, true);
                break;
            }
            Thread.Sleep(5);
        }

        Assert.NotNull(resumedEp);
        Assert.NotNull(resumedKey);
        Assert.NotEqual(firstClientPub, resumedKey);
        Assert.NotEqual(firstEndPoint, resumedEp);
        var secondHostPub = await secondTask;
        Assert.Equal(firstHostPub, secondHostPub);

        using var secondHostKeys = SessionCrypto.DeriveKeys(
            host.OwnKeys.PrivateKey, resumedKey!, host.OwnKeys.PublicKey, 1, SessionRole.Streamer);
        using var secondClientKeys = SessionCrypto.DeriveKeys(
            secondViewer.OwnKeys.PrivateKey, secondHostPub, secondViewer.OwnKeys.PublicKey, 1, SessionRole.Client);
        using var secondHostSession = new SecureSession(secondHostKeys, 1);
        tracking.ResetCodec(new DatagramCodec(secondHostSession));

        var sender = new SecureSession(secondClientKeys, 1);
        var codec = new DatagramCodec(sender);
        var pkt = new byte[codec.FragmentedSize(12)];
        var fb = new byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fb.AsSpan(0, 4), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fb.AsSpan(4, 4), 2);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(fb.AsSpan(8, 4), 25.5f);
        var pktLen = codec.SingleFragmented(fb, PyrolinkVR.Protocol.Channel.Feedback, 0, pkt);
        tracking.Receive(pkt.AsSpan(0, pktLen), 1000);
        sender.Dispose();
        Assert.True(tracking.TryTakeFeedback(out var sup, out var gap, out var rtt));
        Assert.Equal(1u, sup);
        Assert.Equal(2u, gap);
        Assert.Equal(25.5f, rtt, 2);
    }

    [Fact]
    public void Host_ignores_a_retransmitted_hello_from_the_client_it_already_accepted()
    {
        using var host = BringUpHandshakeHost.Create(IPAddress.Loopback, 0, 2880, 1440,
            BringUpHandshake.LayoutFoveated, 35, 35, 100, 100, true);
        using var viewer = BringUpHandshakeClient.Create();
        var hostEp = new IPEndPoint(IPAddress.Loopback, host.Port);

        // Send one hello by hand so the same datagram can be replayed verbatim, which is what
        // the viewer's 500 ms retransmit looks like when the host thread is delayed.
        var own = SessionCrypto.GenerateKeyPair();
        var hello = new byte[BringUpHandshake.Size];
        BringUpHandshake.Write(hello, BringUpHandshake.RoleClientHello, own.PublicKey);
        viewer.Socket.Send(hello, hello.Length, hostEp);

        var deadline = Environment.TickCount64 + 5_000;
        var acceptedFirst = false;
        while (Environment.TickCount64 < deadline)
        {
            if (host.TryPollClientHello(out _, out _, out _, out _))
            {
                acceptedFirst = true;
                break;
            }
            Thread.Sleep(5);
        }
        Assert.True(acceptedFirst, "the host never accepted the first hello");

        // Replay the identical hello: same endpoint, same key, well inside the dedup window.
        viewer.Socket.Send(hello, hello.Length, hostEp);
        var replayDeadline = Environment.TickCount64 + 1_000;
        var acceptedReplay = false;
        while (Environment.TickCount64 < replayDeadline)
        {
            if (host.TryPollClientHello(out _, out _, out _, out _))
            {
                acceptedReplay = true;
                break;
            }
            Thread.Sleep(5);
        }

        Assert.False(acceptedReplay, "a retransmitted hello was reported as a new client");
    }

    [Fact]
    public async Task Client_hello_with_canting_optics_round_trips_over_udp_and_detects_cache_changes()
    {
        // Play For Dream MR uses +-4 deg canting (~cos 2 deg, sin 2 deg in yaw); Quest 3 is 0 deg.
        float sin2 = MathF.Sin(2f * MathF.PI / 180f);
        float cos2 = MathF.Cos(2f * MathF.PI / 180f);
        var pfdOptics = new ClientOpticsHint(
            [-1.12f, 0.90f, 1.00f, -1.00f],
            [-0.90f, 1.12f, 1.00f, -1.00f],
            [cos2, 0f, sin2, 0f],
            [cos2, 0f, -sin2, 0f],
            0.0645f,
            90f);
        var questOptics = new ClientOpticsHint(
            [-0.95f, 0.80f, 0.96f, -0.96f],
            [-0.80f, 0.95f, 0.96f, -0.96f],
            [1f, 0f, 0f, 0f],
            [1f, 0f, 0f, 0f],
            0.0630f,
            90f);

        var pub = SessionCrypto.GenerateKeyPair().PublicKey;
        var packet = new byte[BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize];
        BringUpHandshake.WriteClientHelloWithOptics(packet, pub, 90, 3552, pfdOptics);

        Assert.True(BringUpHandshake.TryRead(packet, out var role, out var parsedKey, out var hz, out var h, out _,
            out _, out _, out _, out _, out _, out var parsedOptics));
        Assert.Equal(BringUpHandshake.RoleClientHello, role);
        Assert.Equal(pub, parsedKey);
        Assert.Equal(90, hz);
        Assert.Equal(3552, h);
        Assert.NotNull(parsedOptics);
        Assert.Equal(0.0645f, parsedOptics!.Value.IpdMeters, 4);
        Assert.Equal(pfdOptics.RelRotLeft[2], parsedOptics.Value.RelRotLeft[2], 4);

        // Corrupting the OPT1 magic must fail parsing rather than silently dropping optics.
        var badMagic = (byte[])packet.Clone();
        badMagic[BringUpHandshake.Size] ^= 0xFF;
        Assert.False(BringUpHandshake.TryRead(badMagic, out _, out _, out _, out _, out _));

        // Verify UDP WaitForClientHelloWithOptics + OpticsCacheSync cold write -> noop -> headset switch.
        using var host = BringUpHandshakeHost.Create(IPAddress.Loopback, 0);
        using var udpClient = new UdpClient(0);
        var hostTask = Task.Run(() => host.WaitForClientHelloWithOptics(5_000));
        udpClient.Send(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, host.Port));
        var (_, _, reqHz, reqHeight, receivedOptics) = await hostTask;
        Assert.Equal(90, reqHz);
        Assert.Equal(3552, reqHeight);
        Assert.NotNull(receivedOptics);

        var tempDir = Path.Combine(Path.GetTempPath(), "PyrolinkVR_OpticsTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var firstSync = OpticsCacheSync.SyncFiles(tempDir, receivedOptics, reqHeight, reqHz);
            Assert.True(firstSync.AnyChanged);
            Assert.True(firstSync.OpticsWritten);
            Assert.True(firstSync.RequestWritten);

            // Second launch with the same headset optics and request must be a no-op (no SteamVR restart).
            var secondSync = OpticsCacheSync.SyncFiles(tempDir, receivedOptics, reqHeight, reqHz);
            Assert.False(secondSync.AnyChanged);

            // Switching to Quest 3 (0 deg canting, narrower FoV, 2688 height) must trigger rewrite.
            var switchSync = OpticsCacheSync.SyncFiles(tempDir, questOptics, 2688, 90);
            Assert.True(switchSync.AnyChanged);
            Assert.True(switchSync.OpticsWritten);
            Assert.True(switchSync.RequestWritten);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Client_hello_with_device_profile_round_trips_and_syncs_cache()
    {
        var opt = new ClientOpticsHint(
            [-0.95f, 0.80f, 0.96f, -0.96f],
            [-0.80f, 0.95f, 0.96f, -0.96f],
            [1f, 0f, 0f, 0f],
            [1f, 0f, 0f, 0f],
            0.063f,
            90f);
        var questDev = new ClientDeviceHint(
            ControllerFamily.Quest3,
            false,
            "Meta",
            "Quest 3",
            "eureka",
            "Oculus",
            "/interaction_profiles/oculus/touch_controller");
        var pfdDev = new ClientDeviceHint(
            ControllerFamily.PlayForDreamMR,
            false,
            "Play For Dream",
            "PFDM MR",
            "pfdm",
            "YVR",
            "/interaction_profiles/yvr/touch_controller");

        var pub = SessionCrypto.GenerateKeyPair().PublicKey;
        var packet = new byte[BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize + BringUpHandshake.ClientDeviceExtraSize];
        BringUpHandshake.WriteClientHelloWithOpticsAndDevice(packet, pub, 90, 2688, opt, questDev);

        Assert.True(BringUpHandshake.TryRead(packet, out _, out _, out _, out _, out _,
            out _, out _, out _, out _, out _, out var parsedOpt, out var parsedDev));
        Assert.NotNull(parsedOpt);
        Assert.NotNull(parsedDev);
        Assert.Equal(ControllerFamily.Quest3, parsedDev!.Value.Family);
        Assert.Equal("Meta", parsedDev.Value.Manufacturer);
        Assert.Equal("Quest 3", parsedDev.Value.Model);
        Assert.Equal("eureka", parsedDev.Value.Device);
        Assert.Equal("/interaction_profiles/oculus/touch_controller", parsedDev.Value.InteractionProfile);

        var tempDir = Path.Combine(Path.GetTempPath(), "PyrolinkVR_DevTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var s1 = OpticsCacheSync.SyncFiles(tempDir, parsedOpt, 2688, 90, parsedDev);
            Assert.True(s1.AnyChanged);
            Assert.True(s1.DeviceWritten);
            var s2 = OpticsCacheSync.SyncFiles(tempDir, parsedOpt, 2688, 90, parsedDev);
            Assert.False(s2.AnyChanged);
            var s3 = OpticsCacheSync.SyncFiles(tempDir, parsedOpt, 2688, 90, pfdDev);
            Assert.True(s3.AnyChanged);
            Assert.True(s3.DeviceWritten);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HostSessionService_auto_broadcast_standby_waits_and_stops_cleanly()
    {
        var waitEntered = new ManualResetEventSlim(false);
        using var service = new HostSessionService();
        service.StatusChanged += st =>
        {
            if (st.State == HostSessionState.WaitingForHeadset)
                waitEntered.Set();
        };

        var cfg = new HostSessionConfig(
            StreamerOptions.Default with { Source = FrameSource.Vr },
            IPAddress.Loopback,
            HandshakePort: 0,
            AutoApprovePairing: true,
            WaitIndefinitely: true,
            Continuous: true);

        Assert.True(service.Start(cfg));
        Assert.True(waitEntered.Wait(3000), "HostSessionService did not enter WaitingForHeadset standby");
        Assert.True(service.IsRunning);

        service.Stop();
        Assert.False(service.IsRunning);
        Assert.Equal(HostSessionState.Stopped, service.CurrentStatus.State);
    }

    [Fact]
    public void TryRead_accepts_zero_padded_1472_and_1436_ClientHello_MTU_probes_and_rejects_garbage()
    {
        var own = SessionCrypto.GenerateKeyPair();
        var optics = new ClientOpticsHint(
            [-0.824f, 0.824f, 0.785f, -0.785f],
            [-0.824f, 0.824f, 0.785f, -0.785f],
            [0.9994f, 0f, 0.0349f, 0f],
            [0.9994f, 0f, -0.0349f, 0f],
            0.0626f,
            80f);
        var dev = new ClientDeviceHint(
            ControllerFamily.PlayForDreamMR, false, "Play For Dream", "PFDM MR", "pfdm", "YVR", "/interaction_profiles/oculus/touch_controller");

        var raw = new byte[BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize + BringUpHandshake.ClientDeviceExtraSize];
        BringUpHandshake.WriteClientHelloWithOpticsAndDevice(raw, own.PublicKey, 80, 3414, optics, dev);

        foreach (var probeSize in new[] { BringUpHandshake.FullMtuProbeUdpPayloadSize, BringUpHandshake.MinMaxPayloadProbeUdpSize })
        {
            var padded = new byte[probeSize];
            raw.CopyTo(padded, 0);
            Assert.True(BringUpHandshake.TryRead(
                padded, out var role, out var key, out _, out _, out _,
                out _, out _, out _, out _, out _, out var parsedOpt, out var parsedDev));
            Assert.Equal(BringUpHandshake.RoleClientHello, role);
            Assert.Equal(own.PublicKey, key);
            Assert.NotNull(parsedOpt);
            Assert.NotNull(parsedDev);
            Assert.Equal(ControllerFamily.PlayForDreamMR, parsedDev!.Value.Family);
        }

        // Non-zero trailing garbage in a padded probe must be rejected.
        var bad = new byte[BringUpHandshake.FullMtuProbeUdpPayloadSize];
        raw.CopyTo(bad, 0);
        bad[^1] = 0xFF;
        Assert.False(BringUpHandshake.TryRead(
            bad, out _, out _, out _, out _, out _,
            out _, out _, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void Skip_frame_capability_bit_and_foveated_skip_header_round_trip()
    {
        var own = SessionCrypto.GenerateKeyPair();
        var optics = new ClientOpticsHint(
            [-0.824f, 0.824f, 0.785f, -0.785f],
            [-0.824f, 0.824f, 0.785f, -0.785f],
            [0.9994f, 0f, 0.0349f, 0f],
            [0.9994f, 0f, -0.0349f, 0f],
            0.0626f,
            80f);
        var dev = new ClientDeviceHint(
            ControllerFamily.PlayForDreamMR, false, "Play For Dream", "PFDM MR", "pfdm", "YVR", "/interaction_profiles/oculus/touch_controller");
        var raw = new byte[BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize + BringUpHandshake.ClientDeviceExtraSize];
        BringUpHandshake.WriteClientHelloWithOpticsAndDevice(raw, own.PublicKey, 80, 3414, optics, dev);

        // Legacy client (DEV1 +6 == 0) -> SupportsSkipFrames is false.
        Assert.True(BringUpHandshake.TryRead(
            raw, out _, out _, out _, out _, out _,
            out _, out _, out _, out _, out _, out _, out var legacyDev));
        Assert.False(legacyDev!.Value.SupportsSkipFrames);

        // S1-capable client sets DEV1 +6 bit 0 -> SupportsSkipFrames is true, SupportsYCoCg is still false.
        raw[BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize + 6] = BringUpHandshake.ClientCapSkipFrames;
        Assert.True(BringUpHandshake.TryRead(
            raw, out _, out _, out _, out _, out _,
            out _, out _, out _, out _, out _, out _, out var capDev));
        Assert.True(capDev!.Value.SupportsSkipFrames);
        Assert.False(capDev!.Value.SupportsYCoCg);

        // YCoCg-capable client sets DEV1 +6 bit 2 -> SupportsYCoCg is true.
        raw[BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize + 6] =
            (byte)(BringUpHandshake.ClientCapSkipFrames | BringUpHandshake.ClientCapYCoCg);
        Assert.True(BringUpHandshake.TryRead(
            raw, out _, out _, out _, out _, out _,
            out _, out _, out _, out _, out _, out _, out var ycocgDev));
        Assert.True(ycocgDev!.Value.SupportsSkipFrames);
        Assert.True(ycocgDev!.Value.SupportsYCoCg);

        // Host reply extraFlags bit 7 (HostFlagYCoCg) toggles cleanly for backwards compatibility.
        var hostReplyOff = new byte[BringUpHandshake.Size + BringUpHandshake.FoveatedStreamingExtraSize];
        BringUpHandshake.Write(hostReplyOff, BringUpHandshake.RoleHostReply, own.PublicKey,
            3840, 2160, BringUpHandshake.LayoutFoveated, ycocg: false);
        Assert.Equal(0, hostReplyOff[BringUpHandshake.Size + 4] & BringUpHandshake.HostFlagYCoCg);

        var hostReplyOn = new byte[BringUpHandshake.Size + BringUpHandshake.FoveatedStreamingExtraSize];
        BringUpHandshake.Write(hostReplyOn, BringUpHandshake.RoleHostReply, own.PublicKey,
            3840, 2160, BringUpHandshake.LayoutFoveated, ycocg: true);
        Assert.Equal(BringUpHandshake.HostFlagYCoCg, hostReplyOn[BringUpHandshake.Size + 4] & BringUpHandshake.HostFlagYCoCg);
        Assert.Equal(0, hostReplyOn[BringUpHandshake.Size + 4] & BringUpHandshake.HostFlagLogQuantCompact1);

        // LogQuant + Compact1 (DEV1 +6 bit 5) and Wired Ethernet (DEV1 +6 bit 6) capabilities round-trip cleanly.
        raw[BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize + 6] =
            (byte)(BringUpHandshake.ClientCapSkipFrames | BringUpHandshake.ClientCapYCoCg | BringUpHandshake.ClientCapLogQuantCompact1);
        Assert.True(BringUpHandshake.TryRead(
            raw, out _, out _, out _, out _, out _,
            out _, out _, out _, out _, out _, out _, out var v2Dev));
        Assert.True(v2Dev!.Value.SupportsLogQuantCompact1);
        Assert.False(v2Dev!.Value.SupportsWiredEthernet);

        raw[BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize + 6] =
            (byte)(BringUpHandshake.ClientCapSkipFrames | BringUpHandshake.ClientCapYCoCg | BringUpHandshake.ClientCapHeaderYCoCg | BringUpHandshake.ClientCapLogQuantCompact1 | BringUpHandshake.ClientCapWiredEthernet);
        Assert.True(BringUpHandshake.TryRead(
            raw, out _, out _, out _, out _, out _,
            out _, out _, out _, out _, out _, out _, out var ethDev));
        Assert.True(ethDev!.Value.SupportsWiredEthernet);
        Assert.True(ethDev!.Value.SupportsHeaderYCoCg);
        Assert.False(ethDev!.Value.SupportsHybridHevc);

        // Hybrid HEVC capability bit (DEV1 +6 bit 7 = 0x80) round-trips cleanly for Steam Frame & Android.
        raw[BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize + 6] =
            (byte)(BringUpHandshake.ClientCapSkipFrames | BringUpHandshake.ClientCapHybridHevc);
        Assert.True(BringUpHandshake.TryRead(
            raw, out _, out _, out _, out _, out _,
            out _, out _, out _, out _, out _, out _, out var hybDev));
        Assert.True(hybDev!.Value.SupportsHybridHevc);
        Assert.False(hybDev!.Value.SupportsWiredEthernet);
        Assert.False(hybDev!.Value.SupportsHybridFocusYCoCg);

        // Hybrid Focus YCoCg-R (DEV1 +7 bit 0 = 0x01) & Hybrid Skip-Frames (bit 1 = 0x02) round-trip cleanly.
        raw[BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize + 7] =
            BringUpHandshake.ClientCap2HybridFocusYCoCg;
        Assert.True(BringUpHandshake.TryRead(
            raw, out _, out _, out _, out _, out _,
            out _, out _, out _, out _, out _, out _, out var hybYcDev));
        Assert.True(hybYcDev!.Value.SupportsHybridFocusYCoCg);
        Assert.False(hybYcDev!.Value.SupportsHybridSkipFrames);

        raw[BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize + 7] =
            (byte)(BringUpHandshake.ClientCap2HybridFocusYCoCg | BringUpHandshake.ClientCap2HybridSkipFrames);
        Assert.True(BringUpHandshake.TryRead(
            raw, out _, out _, out _, out _, out _,
            out _, out _, out _, out _, out _, out _, out var hybSkipDev));
        Assert.True(hybSkipDev!.Value.SupportsHybridFocusYCoCg);
        Assert.True(hybSkipDev!.Value.SupportsHybridSkipFrames);
        var hostReplyV2 = new byte[BringUpHandshake.Size + BringUpHandshake.FoveatedStreamingExtraSize];
        BringUpHandshake.Write(hostReplyV2, BringUpHandshake.RoleHostReply, own.PublicKey,
            3840, 2160, BringUpHandshake.LayoutFoveated, ycocg: true, logQuantCompact1: true);
        Assert.Equal(BringUpHandshake.HostFlagLogQuantCompact1, hostReplyV2[BringUpHandshake.Size + 4] & BringUpHandshake.HostFlagLogQuantCompact1);

        // Foveated header bit 14 (skip) and bit 15 (chroma444) round-trip cleanly alongside 14-bit heights.
        Span<byte> hdr = stackalloc byte[FoveatedGeometry.FoveatedViewHeaderSize];
        FoveatedGeometry.WriteFoveatedHeader(hdr, 120, 240, 1030, 1024, 1030, 1024, chroma444: true, skip: true);
        var rawH = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(10, 2));
        var decodedH = FoveatedGeometry.DecodeCodedHeight(rawH, out var c444, out var skip);
        Assert.Equal((ushort)1024, decodedH);
        Assert.True(c444);
        Assert.True(skip);

        FoveatedGeometry.WriteFoveatedHeader(hdr, 0, 0, 1546, 1536, 1546, 1536, chroma444: false, skip: true);
        rawH = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(10, 2));
        decodedH = FoveatedGeometry.DecodeCodedHeight(rawH, out c444, out skip);
        Assert.Equal((ushort)1536, decodedH);
        Assert.False(c444);
        Assert.True(skip);
        var rawWLegacy = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(8, 2));
        Assert.Equal((ushort)1546, FoveatedGeometry.DecodeCodedWidth(rawWLegacy, out var hasColorLegacy, out var ycocgLegacy));
        Assert.False(hasColorLegacy);
        Assert.False(ycocgLegacy);

        FoveatedGeometry.WriteFoveatedHeader(hdr, 0, 0, 1718, 1320, 1718, 1320, ycocg: true);
        var rawWYCoCg = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(8, 2));
        Assert.Equal((ushort)1718, FoveatedGeometry.DecodeCodedWidth(rawWYCoCg, out var hasColorOn, out var ycocgOn));
        Assert.True(hasColorOn);
        Assert.True(ycocgOn);

        FoveatedGeometry.WriteFoveatedHeader(hdr, 0, 0, 1718, 1320, 1718, 1320, ycocg: false);
        var rawWBt709 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(8, 2));
        Assert.Equal((ushort)1718, FoveatedGeometry.DecodeCodedWidth(rawWBt709, out var hasColorOff, out var ycocgOff));
        Assert.True(hasColorOff);
        Assert.False(ycocgOff);
    }

    [Fact]
    public void TryRead_Idn1Trailer_VerifiesAndRejectsTamperedSignature()
    {
        var sk = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(sk);
        var pk = new byte[32];
        Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.GeneratePublicKey(sk, 0, pk, 0);

        var ephKey = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(ephKey);
        var hello = new byte[BringUpHandshake.Size + BringUpHandshake.Idn1TrailerSize];
        BringUpHandshake.Write(hello, BringUpHandshake.RoleClientHello, ephKey, 90, 1920);

        var domain = "pyrolinkvr-idn1-v1"u8;
        var msg = new byte[domain.Length + 32];
        domain.CopyTo(msg);
        ephKey.CopyTo(msg.AsSpan(domain.Length));
        var sig = new byte[64];
        Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.Sign(sk, 0, msg, 0, msg.Length, sig, 0);

        var trailer = hello.AsSpan(BringUpHandshake.Size);
        "IDN1"u8.CopyTo(trailer);
        pk.CopyTo(trailer.Slice(4, 32));
        sig.CopyTo(trailer.Slice(36, 64));

        Assert.True(BringUpHandshake.TryRead(hello, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out var identity));
        Assert.NotNull(identity);
        Assert.Equal(PyrolinkVR.Transport.PairingStore.ComputeDeviceId(pk), identity.Value.DeviceIdBase64);

        // Tamper signature -> must reject entire ClientHello
        hello[^1] ^= 0xFF;
        Assert.False(BringUpHandshake.TryRead(hello, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void PairingStore_ApproveWithPublicKey_MatchesFixedTimeEquals()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pyrolink-pair-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var path = Path.Combine(tempDir, "approved_devices.json");
            var pk = new byte[32];
            System.Security.Cryptography.RandomNumberGenerator.Fill(pk);
            var deviceId = PyrolinkVR.Transport.PairingStore.ComputeDeviceId(pk);

            var store = new PyrolinkVR.Transport.PairingStore(path);
            store.Approve(deviceId, "Quest 3", pk);

            var reloaded = new PyrolinkVR.Transport.PairingStore(path);
            Assert.True(reloaded.TryGetApprovedPublicKey(deviceId, out var pinned));
            Assert.True(System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(pk, pinned));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SanitizeRefreshRateHz_ClampsBogus24HzToRequestedOrDefault()
    {
        Assert.Equal(120f, BringUpHandshake.SanitizeRefreshRateHz(24f, 120));
        Assert.Equal(72f, BringUpHandshake.SanitizeRefreshRateHz(24f, 0));
        Assert.Equal(72f, BringUpHandshake.SanitizeRefreshRateHz(0f, 0));
        Assert.Equal(72f, BringUpHandshake.SanitizeRefreshRateHz(float.NaN, 0));
        Assert.Equal(90f, BringUpHandshake.SanitizeRefreshRateHz(90f, 120));
        Assert.Equal(144f, BringUpHandshake.SanitizeRefreshRateHz(144f, 90));
        Assert.Equal(180f, BringUpHandshake.SanitizeRefreshRateHz(180f, 0));
        Assert.Equal(200f, BringUpHandshake.SanitizeRefreshRateHz(200f, 0));
        Assert.Equal(207f, BringUpHandshake.SanitizeRefreshRateHz(207f, 0));
        Assert.Equal(240f, BringUpHandshake.SanitizeRefreshRateHz(240f, 0));
        Assert.Equal(207f, BringUpHandshake.SanitizeRefreshRateHz(0f, 207));
        Assert.Equal(72f, BringUpHandshake.SanitizeRefreshRateHz(300f, 0));
    }

    [Fact]
    public void HostReply_Ver1Trailer_RoundTripsAndStaysBackwardsCompatible()
    {
        var streamerVer = BringUpHandshake.GetStreamerVersionString();
        Assert.False(string.IsNullOrWhiteSpace(streamerVer));

        var pub = new byte[SessionCrypto.KeySize];
        pub[0] = 0x42;
        var baseLen = BringUpHandshake.Size + BringUpHandshake.FoveatedStreamingExtraSize;
        var buf = new byte[baseLen + 5 + 32];
        BringUpHandshake.Write(buf.AsSpan(0, baseLen), BringUpHandshake.RoleHostReply, pub,
            2880, 1440, BringUpHandshake.LayoutFoveated, 35, 35, 30, 100, chroma444: true);
        var verBytes = BringUpHandshake.WriteHostVersionTrailer(buf.AsSpan(baseLen), "0.107");
        Assert.Equal(10, verBytes);

        var full = buf.AsSpan(0, baseLen + verBytes);
        Assert.True(BringUpHandshake.TryRead(full, out var role, out _, out var w, out var h, out var layout,
            out var fx, out var fy, out var pp, out var fm, out var c444));
        Assert.Equal(BringUpHandshake.RoleHostReply, role);
        Assert.Equal(2880, w);
        Assert.Equal(1440, h);
        Assert.Equal(BringUpHandshake.LayoutFoveated, layout);
        Assert.Equal(35, fx);
        Assert.Equal(35, fy);
        Assert.Equal(30, pp);
        Assert.Equal(100, fm);
        Assert.True(c444);
        Assert.Equal("0.107", BringUpHandshake.TryReadHostVersionTrailer(full));

        // Legacy reply without VER1 trailer returns null version and still parses cleanly.
        Assert.Null(BringUpHandshake.TryReadHostVersionTrailer(buf.AsSpan(0, baseLen)));
    }

    [Fact]
    public void HostSessionService_LocalAddresses_IncludesLoopbackAndUniqueIpv4Only()
    {
        var addresses = HostSessionService.LocalAddresses();
        Assert.NotEmpty(addresses);
        Assert.Equal(IPAddress.Loopback, addresses[0]);
        Assert.All(addresses, a => Assert.Equal(AddressFamily.InterNetwork, a.AddressFamily));
        Assert.Equal(addresses.Count, addresses.Distinct().Count());
    }

    [Fact]
    public void HostStatusFile_FormatsValidJsonAndWritesAtomically()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pyrolinkvr-host-status-" + Guid.NewGuid().ToString("N"));
        var statusPath = Path.Combine(tempDir, HostStatusFile.FileName);
        try
        {
            var waiting = new HostStatusFileSnapshot(
                HostSessionState.WaitingForHeadset,
                FirstFrameSent: false,
                HeadsetModel: null,
                ClientEndPoint: null,
                Transport: string.Empty,
                Fps: 0.0,
                BitrateMbps: 0.0,
                FramesSent: 0,
                Summary: "Waiting for headset",
                ProcessId: 4242,
                UpdatedMs: 1767297000000L);

            Assert.True(HostStatusFile.TryWriteAtomic(statusPath, waiting));
            Assert.True(File.Exists(statusPath));
            Assert.False(File.Exists(statusPath + ".tmp"));

            using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statusPath)))
            {
                var root = doc.RootElement;
                Assert.Equal(1, root.GetProperty("schema").GetInt32());
                Assert.Equal("host", root.GetProperty("role").GetString());
                Assert.Equal(4242, root.GetProperty("pid").GetInt32());
                Assert.Equal("waiting_for_headset", root.GetProperty("state").GetString());
                Assert.False(root.GetProperty("first_frame_sent").GetBoolean());
            }

            var pairing = waiting with { State = HostSessionState.AwaitingPairing, Summary = "Awaiting pairing approval" };
            Assert.True(HostStatusFile.TryWriteAtomic(statusPath, pairing));
            using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statusPath)))
            {
                Assert.Equal("awaiting_pairing", doc.RootElement.GetProperty("state").GetString());
            }

            var streaming = waiting with
            {
                State = HostSessionState.Streaming,
                FirstFrameSent = true,
                HeadsetModel = "Play For Dream PFDM MR",
                ClientEndPoint = "192.168.1.50:40221",
                Transport = HostStatusFile.ResolveTransport(isUsbTransport: false, isEthernetTransport: false, hasClient: true),
                Fps = 80.04,
                BitrateMbps = 398.76,
                FramesSent = 120,
                Summary = "Streaming",
                UpdatedMs = 1767297002000L,
            };
            Assert.True(HostStatusFile.TryWriteAtomic(statusPath, streaming));
            Assert.False(File.Exists(statusPath + ".tmp"));

            using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statusPath)))
            {
                var root = doc.RootElement;
                Assert.Equal("streaming", root.GetProperty("state").GetString());
                Assert.True(root.GetProperty("first_frame_sent").GetBoolean());
                Assert.Equal("wifi", root.GetProperty("transport").GetString());
                Assert.Equal(120, root.GetProperty("frames_sent").GetInt64());
                Assert.Equal(398.8, root.GetProperty("bitrate_mbps").GetDouble());
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FlatBuffers_Settings_StreamerVersion_RoundTripsAndIsOptional()
    {
        var fb = new Google.FlatBuffers.FlatBufferBuilder(128);
        var verOff = fb.CreateString("0.106");
        PyrolinkVR.Protocol.Settings.StartSettings(fb);
        PyrolinkVR.Protocol.Settings.AddCanvasW(fb, 2048);
        PyrolinkVR.Protocol.Settings.AddCanvasH(fb, 2048);
        PyrolinkVR.Protocol.Settings.AddStreamerVersion(fb, verOff);
        var off = PyrolinkVR.Protocol.Settings.EndSettings(fb);
        fb.Finish(off.Value);

        var parsed = PyrolinkVR.Protocol.Settings.GetRootAsSettings(fb.DataBuffer);
        Assert.Equal(2048, parsed.CanvasW);
        Assert.Equal("0.106", parsed.StreamerVersion);

        // Missing streamer_version (older streamer) resolves cleanly to null.
        var fbLegacy = new Google.FlatBuffers.FlatBufferBuilder(64);
        PyrolinkVR.Protocol.Settings.StartSettings(fbLegacy);
        PyrolinkVR.Protocol.Settings.AddCanvasW(fbLegacy, 1920);
        var offLegacy = PyrolinkVR.Protocol.Settings.EndSettings(fbLegacy);
        fbLegacy.Finish(offLegacy.Value);
        var parsedLegacy = PyrolinkVR.Protocol.Settings.GetRootAsSettings(fbLegacy.DataBuffer);
        Assert.Equal(1920, parsedLegacy.CanvasW);
        Assert.Null(parsedLegacy.StreamerVersion);
    }

    [Fact]
    public void SteamFrame_HybridCodec_FallsBackToPyroWave_WhenPcGpuUnsupported()
    {
        var (codec, msg) = HostSessionService.ResolveEffectiveClientCodec(
            PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave,
            isSteamFrameClient: true,
            clientSupportsHybridHevc: true,
            isSupportedOnThisMachine: _ => false);

        Assert.Equal(PyrolinkVR.Video.VideoCodecId.PyroWave, codec);
        Assert.Contains("not supported on this GPU", msg);
    }

    [Fact]
    public void SteamFrame_HybridCodec_StaysHybrid_WhenBothClientAndPcGpuSupportIt()
    {
        var (codec, msg) = HostSessionService.ResolveEffectiveClientCodec(
            PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave,
            isSteamFrameClient: true,
            clientSupportsHybridHevc: true,
            isSupportedOnThisMachine: _ => true);

        Assert.Equal(PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave, codec);
        Assert.Contains("V4L2 DMA-BUF Hybrid HEVC", msg);
    }

    [Fact]
    public void SteamFrame_SingleStreamHevc_FallsBackToPyroWave()
    {
        var (codec, msg) = HostSessionService.ResolveEffectiveClientCodec(
            PyrolinkVR.Video.VideoCodecId.Hevc,
            isSteamFrameClient: true,
            clientSupportsHybridHevc: true,
            isSupportedOnThisMachine: _ => true);

        Assert.Equal(PyrolinkVR.Video.VideoCodecId.PyroWave, codec);
        Assert.Contains("requires Hybrid or PyroWave", msg);
    }

    [Theory]
    [InlineData(200f, 200, 200f)]
    [InlineData(240f, 240, 240f)]
    public void RefreshRate_200And240Hz_ArePreservedWithoutClamping(float opticsHz, int reqHz, float expectedHz)
    {
        Assert.Equal(expectedHz, BringUpHandshake.SanitizeRefreshRateHz(opticsHz, reqHz));
        var (maxPx, maxW, maxH) = FoveatedGeometry.ComputeHybridPeriphCeiling(ControllerFamily.SteamFrame, reqHz);
        Assert.True(maxPx > 0 && maxW > 0 && maxH > 0);
    }
}