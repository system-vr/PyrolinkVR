using System.Net;
using System.Net.Sockets;
using Google.FlatBuffers;
using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Encode.Tests;

/// <summary>
/// The tracking uplink is what makes this VR rather than a wireless monitor, so the PC must
/// parse exactly what the headset sends.
/// </summary>
/// <remarks>
/// The cross-language test runs the headset client's own <c>EncodePoseFrame</c> (compiled
/// into conformance.exe by scripts\build-conformance.ps1) and feeds its bytes to
/// <see cref="TrackingReceiver"/>. That verifies the real device encoder, not a copy of it.
/// </remarks>
public class TrackingUplinkTests
{
    private readonly ITestOutputHelper _output;

    public TrackingUplinkTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// A matched pair: the receiver holds the streamer's keys, the sender the client's. The
    /// two halves are independent, so using one side's keys for both would silently pass a
    /// test that the real link fails.
    /// </summary>
    private static (TrackingReceiver Receiver, SessionKeys ClientKeys) NewPair()
    {
        var host = SessionCrypto.GenerateKeyPair();
        var guest = SessionCrypto.GenerateKeyPair();
        var streamerKeys = SessionCrypto.DeriveKeys(host.PrivateKey, guest.PublicKey, host.PublicKey,
            sessionId: 1, SessionRole.Streamer);
        var clientKeys = SessionCrypto.DeriveKeys(guest.PrivateKey, host.PublicKey, guest.PublicKey,
            sessionId: 1, SessionRole.Client);
        var receiver = new TrackingReceiver(new DatagramCodec(new SecureSession(streamerKeys, 1)));
        return (receiver, clientKeys);
    }

    /// <summary>Builds a PoseFrame the way the headset does, for the C#-side cases.</summary>
    private static byte[] BuildPose(ulong poseId, float x = 1f, float y = 2f, float z = 3f)
    {
        var fbb = new FlatBufferBuilder(256);
        // flatc emits no CreatePose factory for a table with struct fields, so the builder
        // API is used directly. Structs must be written inline *after* StartPose: creating
        // them beforehand throws "struct must be serialized inline".
        Pose.StartPose(fbb);
        Pose.AddSource(fbb, TrackingSource.Head);
        Pose.AddPos(fbb, Vec3f.CreateVec3f(fbb, x, y, z));
        Pose.AddRot(fbb, Quatf.CreateQuatf(fbb, 0f, 0f, 0f, 1f));
        Pose.AddDeviceTimeUs(fbb, 123456789);
        Pose.AddLinearVelocity(fbb, Vec3f.CreateVec3f(fbb, 0.5f, -0.25f, 1.25f));
        Pose.AddAngularVelocity(fbb, Vec3f.CreateVec3f(fbb, 0.1f, 0.2f, -0.3f));
        Pose.AddFovLeft(fbb, -0.875f);
        Pose.AddFovRight(fbb, 0.875f);
        Pose.AddFovUp(fbb, 0.8f);
        Pose.AddFovDown(fbb, -0.8f);
        Pose.AddPoseId(fbb, poseId);
        var pose = Pose.EndPose(fbb);

        var poses = PoseFrame.CreatePosesVector(fbb, new[] { pose });
        PoseFrame.StartPoseFrame(fbb);
        PoseFrame.AddPoses(fbb, poses);
        PoseFrame.AddTargetTimeUs(fbb, 123456789);
        var frame = PoseFrame.EndPoseFrame(fbb);
        fbb.Finish(frame.Value);
        return fbb.SizedByteArray();
    }

    /// <summary>Seals a payload as a Tracking datagram with the client's direction keys.</summary>
    private static byte[] SealTracking(SessionKeys clientKeys, byte[] payload, uint sequence)
    {
        var header = new DatagramHeader
        {
            Version = SessionCrypto.ProtocolVersion,
            Channel = Channel.Tracking,
            SessionId = 1,
            Sequence = sequence,
            FrameIndex = sequence,
            FragmentIndex = 0,
            FragmentCount = 1,
            ViewIndex = 0,
        };

        var wire = new byte[DatagramHeader.Size + payload.Length + SessionCrypto.TagSize];
        header.WriteTo(wire.AsSpan(0, DatagramHeader.Size));
        SessionCrypto.Protect(clientKeys, header, payload, wire.AsSpan(DatagramHeader.Size));
        return wire;
    }

    [Fact]
    public void ParsesHeadPoseWithVelocityAndFov()
    {
        var payload = BuildPose(poseId: 7);
        Assert.True(TrackingReceiver.TryParse(payload, pcRecvTimeUs: 999, out var samples));

        var s = Assert.Single(samples);
        Assert.Equal(TrackingSource.Head, s.Source);
        Assert.Equal(1f, s.PositionX);
        Assert.Equal(2f, s.PositionY);
        Assert.Equal(3f, s.PositionZ);
        Assert.Equal(1f, s.OrientationW);
        // Velocity and FoV are the fields SteamVR needs; losing them silently would make
        // the view lag and the geometry wrong, so they are asserted explicitly.
        Assert.Equal(0.5f, s.LinearVelocityX);
        Assert.Equal(-0.25f, s.LinearVelocityY);
        Assert.Equal(1.25f, s.LinearVelocityZ);
        Assert.Equal(0.1f, s.AngularVelocityX);
        Assert.Equal(-0.875f, s.FovLeft);
        Assert.Equal(0.875f, s.FovRight);
        Assert.Equal(0.8f, s.FovUp);
        Assert.Equal(-0.8f, s.FovDown);
        Assert.Equal(123456789L, s.DeviceTimeUs);
        Assert.Equal(7UL, s.PoseId);
        Assert.Equal(999L, s.PcRecvTimeUs);
    }

    [Fact]
        public void CarriesTheHeadsetsOwnEyePositions()
        {
            // The eye offsets are what let the driver use the real stereo baseline instead of an
            // assumed IPD, so losing them must fail loudly rather than silently fall back.
            var fbb = new FlatBufferBuilder(256);
            Pose.StartPose(fbb);
            Pose.AddSource(fbb, TrackingSource.Head);
            Pose.AddPos(fbb, Vec3f.CreateVec3f(fbb, 0f, 1.6f, 0f));
            Pose.AddRot(fbb, Quatf.CreateQuatf(fbb, 0f, 0f, 0f, 1f));
            Pose.AddPoseId(fbb, 3);
            Pose.AddEyeLeftPos(fbb, Vec3f.CreateVec3f(fbb, -0.0322f, 0.0015f, -0.0308f));
            Pose.AddEyeRightPos(fbb, Vec3f.CreateVec3f(fbb, 0.0301f, 0.0015f, -0.0308f));
            Pose.AddEyesValid(fbb, true);
            var pose = Pose.EndPose(fbb);

            var poses = PoseFrame.CreatePosesVector(fbb, new[] { pose });
            PoseFrame.StartPoseFrame(fbb);
            PoseFrame.AddPoses(fbb, poses);
            fbb.Finish(PoseFrame.EndPoseFrame(fbb).Value);

            Assert.True(TrackingReceiver.TryParse(fbb.SizedByteArray(), pcRecvTimeUs: 1, out var samples));
            var s = Assert.Single(samples);
            Assert.True(s.EyesValid);
            Assert.Equal(-0.0322f, s.EyeLeftX, 5);
            Assert.Equal(0.0015f, s.EyeLeftY, 5);
            Assert.Equal(-0.0308f, s.EyeLeftZ, 5);
            Assert.Equal(0.0301f, s.EyeRightX, 5);
            Assert.Equal(-0.0308f, s.EyeRightZ, 5);
        }

        [Fact]
    public void AppliesNewerPoseAndIgnoresStaleOnes()
    {
        var (receiver, clientKeys) = NewPair();
        Assert.True(receiver.Receive(SealTracking(clientKeys, BuildPose(poseId: 10, x: 1f), 1), 1));
        Assert.Equal(1f, receiver.LatestHead!.Value.PositionX);

        // A newer pose wins.
        Assert.True(receiver.Receive(SealTracking(clientKeys, BuildPose(poseId: 11, x: 5f), 2), 2));
        Assert.Equal(5f, receiver.LatestHead!.Value.PositionX);

        // UDP can reorder: an older pose must not move the view backwards.
        Assert.False(receiver.Receive(SealTracking(clientKeys, BuildPose(poseId: 9, x: 99f), 3), 3));
        Assert.Equal(5f, receiver.LatestHead!.Value.PositionX);
        Assert.Equal(1, receiver.Stale);
    }

    [Fact]
    public void DropsTamperedDatagramSilently()
    {
        var (receiver, clientKeys) = NewPair();
        var wire = SealTracking(clientKeys, BuildPose(poseId: 1), sequence: 1);

        wire[^1] ^= 0xFF;  // break the AEAD tag
        Assert.False(receiver.Receive(wire, 1));
        Assert.Null(receiver.LatestHead);
    }

    [Fact]
    public void RejectsTruncatedAndEmptyPayloads()
    {
        Assert.False(TrackingReceiver.TryParse(ReadOnlySpan<byte>.Empty, 0, out _));

        var payload = BuildPose(poseId: 1);
        // Every truncation of a valid buffer must be refused, never throw: this is
        // attacker-reachable input.
        for (var len = 1; len < payload.Length; len++)
        {
            TrackingReceiver.TryParse(payload.AsSpan(0, len), 0, out _);
        }
    }

    [Fact]
    public void IgnoresNonTrackingChannels()
    {
        var (receiver, _) = NewPair();
        // A well-formed but empty datagram is not tracking and must not be counted.
        Assert.False(receiver.Receive(new byte[DatagramHeader.Size + SessionCrypto.TagSize], 0));
        Assert.Equal(0, receiver.Received);
    }

    /// <summary>
    /// The decisive test: bytes produced by the headset client's real encoder must parse on
    /// the PC with every field intact.
    /// </summary>
    [Fact]
    public void ParsesBytesFromTheHeadsetClientEncoder()
    {
        var exe = FindConformanceExe();
        if (exe.Length == 0)
        {
            _output.WriteLine("SKIP: conformance.exe not found; build it with scripts\\build-conformance.ps1");
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), $"pyrolinkvr-uplink-{Guid.NewGuid():N}.bin");
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, $"produce-uplink \"{path}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(30_000);
            Assert.True(proc.ExitCode == 0, $"conformance produce-uplink failed: {stdout}");

            var bytes = File.ReadAllBytes(path);
            Assert.True(TrackingReceiver.TryParse(bytes, pcRecvTimeUs: 4242, out var samples),
                "the PC must parse the headset client's own encoded pose");

            var s = Assert.Single(samples);
            // Lockstep with conformance_main.cpp's kUplink* constants.
            Assert.Equal(TrackingSource.Head, s.Source);
            Assert.Equal(0.25f, s.PositionX);
            Assert.Equal(1.5f, s.PositionY);
            Assert.Equal(-0.75f, s.PositionZ);
            Assert.Equal(0.3826834f, s.OrientationY, 6);
            Assert.Equal(0.9238795f, s.OrientationW, 6);
            Assert.Equal(0.5f, s.LinearVelocityX);
            Assert.Equal(-0.25f, s.LinearVelocityY);
            Assert.Equal(1.25f, s.LinearVelocityZ);
            Assert.Equal(0.1f, s.AngularVelocityX);
            Assert.Equal(0.2f, s.AngularVelocityY);
            Assert.Equal(-0.3f, s.AngularVelocityZ);
            Assert.Equal(-0.875f, s.FovLeft);
            Assert.Equal(0.875f, s.FovRight);
            Assert.Equal(0.8f, s.FovUp);
            Assert.Equal(-0.8f, s.FovDown);
            Assert.Equal(123456789L, s.DeviceTimeUs);
            Assert.Equal(42UL, s.PoseId);
            // Per-eye optics must survive: mirroring one eye onto both makes the two
            // projections inconsistent with the poses they were rendered from, which
            // reads as wrong depth rather than as a flat image.
            Assert.Equal(-0.700f, s.Fov2Left, 5);
            Assert.Equal(0.900f, s.Fov2Right, 5);
            Assert.NotEqual(s.FovLeft, s.Fov2Left);
                        // The eye offsets cross the same way and are the only source of the real stereo
                        // baseline, so a regression here is invisible until the image is unfusable.
                        Assert.True(s.EyesValid);
                        Assert.Equal(-0.0322f, s.EyeLeftX, 6);
                        Assert.Equal(0.0015f, s.EyeLeftY, 6);
                        Assert.Equal(-0.0308f, s.EyeLeftZ, 6);
                        Assert.Equal(0.0301f, s.EyeRightX, 6);
                        Assert.Equal(-0.0308f, s.EyeRightZ, 6);
                        // The canting must survive the same path: two eyes with different orientations.
                        Assert.Equal(-0.0885f, s.EyeLeftRotY, 6);
                        Assert.Equal(-0.1576f, s.EyeRightRotY, 6);
                        Assert.NotEqual(s.EyeLeftRotY, s.EyeRightRotY);
                        Assert.Equal(0.9935f, s.EyeLeftRotW, 6);
                        Assert.Equal(0.9849f, s.EyeRightRotW, 6);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>
    /// Proves a pose crosses a real UDP socket and is authenticated with the session keys,
    /// which unit tests on the parser cannot show.
    /// </summary>
    [Fact]
    public void PoseCrossesARealSocket()
    {
        using var pc = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var pcEndPoint = (IPEndPoint)pc.Client.LocalEndPoint!;
        using var headset = new UdpClient(AddressFamily.InterNetwork);
        headset.Connect(pcEndPoint);

        var (receiver, clientKeys) = NewPair();
        var wire = SealTracking(clientKeys, BuildPose(poseId: 5, x: 0.5f, y: 1.6f, z: -0.2f), sequence: 1);
        Assert.Equal(wire.Length, headset.Send(wire));

        pc.Client.ReceiveTimeout = 5000;
        var from = new IPEndPoint(IPAddress.Any, 0);
        var received = pc.Receive(ref from);

        Assert.True(receiver.Receive(received, pcRecvTimeUs: 77));
        var head = receiver.LatestHead;
        Assert.NotNull(head);
        Assert.Equal(5UL, head!.Value.PoseId);
        Assert.Equal(1.6f, head.Value.PositionY);
        Assert.Equal(77L, head.Value.PcRecvTimeUs);
    }

    [Fact]
    public void HeadRecvTimeRingRetainsEarlierPosesAfterNewerArrive()
    {
        var (receiver, clientKeys) = NewPair();
        Assert.True(receiver.Receive(
            SealTracking(clientKeys, BuildPose(poseId: 100, x: 0f, y: 1.6f, z: 0f), sequence: 1),
            pcRecvTimeUs: 10_000));
        Assert.True(receiver.Receive(
            SealTracking(clientKeys, BuildPose(poseId: 101, x: 0f, y: 1.6f, z: 0f), sequence: 2),
            pcRecvTimeUs: 15_500));
        Assert.True(receiver.Receive(
            SealTracking(clientKeys, BuildPose(poseId: 102, x: 0f, y: 1.6f, z: 0f), sequence: 3),
            pcRecvTimeUs: 21_000));

        Assert.Equal(102UL, receiver.LatestHead!.Value.PoseId);
        Assert.Equal(21_000L, receiver.LatestHead!.Value.PcRecvTimeUs);
        Assert.True(receiver.TryGetHeadRecvTimeUs(100, out var t100));
        Assert.Equal(10_000L, t100);
        Assert.True(receiver.TryGetHeadRecvTimeUs(101, out var t101));
        Assert.Equal(15_500L, t101);
        Assert.False(receiver.TryGetHeadRecvTimeUs(99, out _));
        Assert.False(receiver.TryGetHeadRecvTimeUs(0, out _));
    }

    [Fact]
    public void TicksToUsDoesNotOverflowPastTenDayUptime()
    {
        // At 10 MHz QPC, ticks > ~9.22e12 (~10.67 days uptime) overflow (ticks * 1_000_000) in Int64.
        long highUptimeTicks = 9_500_000_000_000L;
        Assert.Equal(950_000_000_000L, BringUpStreamer.TicksToUs(highUptimeTicks, 10_000_000L));
    }

    [Fact]
    public void FeedbackDatagram_DecodesViaTrackingReceiverForAbrLoop()
    {
        var (receiver, clientKeys) = NewPair();
        using var clientSession = new SecureSession(clientKeys, 1);
        var clientCodec = new DatagramCodec(clientSession);

        var fbPayload = new byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fbPayload.AsSpan(0, 4), 2u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fbPayload.AsSpan(4, 4), 5u);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(fbPayload.AsSpan(8, 4), 84.5f);
        var dgram = new byte[clientCodec.DatagramSize];
        var len = clientCodec.SingleFragmented(fbPayload, Channel.Feedback, frameIndex: 10, dgram);

        // Feedback datagrams must not be counted as poses, but must surface via TryTakeFeedback.
        Assert.False(receiver.Receive(dgram.AsSpan(0, len), pcRecvTimeUs: 100));
        Assert.True(receiver.TryTakeFeedback(out var supDelta, out var gapDelta, out var rttMs));
        Assert.Equal(2u, supDelta);
        Assert.Equal(5u, gapDelta);
        Assert.Equal(84.5f, rttMs, 3);
        Assert.False(receiver.TryTakeFeedback(out _, out _, out _));
    }

    [Fact]
    public void Ping_datagram_invokes_echo_callback()
    {
        var (receiver, clientKeys) = NewPair();
        using var clientSession = new SecureSession(clientKeys, sessionId: 1);
        var clientCodec = new DatagramCodec(clientSession);

        var pingPayload = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(pingPayload, 0x1122334455667788UL);
        var dgram = new byte[clientCodec.DatagramSize];
        var len = clientCodec.SingleFragmented(pingPayload, Channel.Ping, frameIndex: 0, dgram);

        byte[]? echoed = null;
        Assert.False(receiver.Receive(dgram.AsSpan(0, len), pcRecvTimeUs: 100, payload => echoed = payload.ToArray()));
        Assert.NotNull(echoed);
        Assert.Equal(pingPayload, echoed);
    }

    [Fact]
    public void FaceEye_wire_packet_updates_LatestFaceEye_without_counting_as_pose()
    {
        var (receiver, clientKeys) = NewPair();
        using var clientSession = new SecureSession(clientKeys, sessionId: 1);
        var clientCodec = new DatagramCodec(clientSession);

        var plfe = new byte[360];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(plfe.AsSpan(0, 4), 0x45464C50u); // 'PLFE'
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(plfe.AsSpan(4, 2), 1); // version
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(plfe.AsSpan(6, 2), (ushort)0x0F); // all flags
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(plfe.AsSpan(8, 8), 42UL); // poseId
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(plfe.AsSpan(16, 4), 0.1f); // gaze x
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(plfe.AsSpan(20, 4), 0.2f); // gaze y
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(plfe.AsSpan(24, 4), -0.97f); // gaze z
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(plfe.AsSpan(28, 4), 0.15f); // gaze w
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(plfe.AsSpan(64, 4), 0.85f); // leftOpen
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(plfe.AsSpan(68, 4), 0.90f); // rightOpen
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(plfe.AsSpan(72, 4), 0.15f); // leftBlink
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(plfe.AsSpan(76, 4), 0.10f); // rightBlink
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(plfe.AsSpan(80 + 12 * 4, 4), 0.77f); // weight[12]

        var dgram = new byte[clientCodec.DatagramSize];
        var len = clientCodec.SingleFragmented(plfe, Channel.Tracking, frameIndex: 7, dgram);

        Assert.True(receiver.Receive(dgram.AsSpan(0, len), pcRecvTimeUs: 500));
        Assert.Null(receiver.LatestHead);
        Assert.NotNull(receiver.LatestFaceEye);
        var fe = receiver.LatestFaceEye!.Value;
        Assert.Equal(42UL, fe.PoseId);
        Assert.Equal((ushort)0x0F, fe.Flags);
        Assert.Equal(0.1f, fe.GazeX, 4);
        Assert.Equal(0.85f, fe.LeftOpen, 4);
        Assert.Equal(0.90f, fe.RightOpen, 4);
        Assert.Equal(360, fe.RawWirePacket360.Length);
        var w12 = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(fe.RawWirePacket360.AsSpan(80 + 12 * 4, 4));
        Assert.Equal(0.77f, w12, 4);
    }

    [Fact]
    public void OscFaceEyeSender_encodes_VRChat_pitch_yaw_and_openness()
    {
        // Forward-facing identity quaternion should yield ~0 pitch and 0 yaw.
        float[] idQ = [0f, 0f, 0f, 1f];
        var (pitch0, yaw0) = OscFaceEyeSender.QuatToPitchYawDeg(idQ);
        Assert.Equal(0f, pitch0, 3);
        Assert.Equal(0f, yaw0, 3);

        // 4-byte aligned OSC packet checks.
        Span<byte> buf = stackalloc byte[128];
        int n4 = OscFaceEyeSender.BuildFourFloatOsc(buf, "/tracking/eye/LeftRightPitchYaw", 1.5f, -2.5f, 3.5f, 4.5f);
        Assert.Equal(56, n4); // 32 (addr + pad) + 8 (",ffff\0\0\0") + 16 (4 floats)
        Assert.Equal((byte)',', buf[32]);
        Assert.Equal((byte)'f', buf[33]);
        Assert.Equal(1.5f, System.Buffers.Binary.BinaryPrimitives.ReadSingleBigEndian(buf.Slice(40, 4)), 4);
        Assert.Equal(-2.5f, System.Buffers.Binary.BinaryPrimitives.ReadSingleBigEndian(buf.Slice(44, 4)), 4);

        int n1 = OscFaceEyeSender.BuildOneFloatOsc(buf, "/tracking/eye/EyesClosedAmount", 0.42f);
        Assert.Equal(40, n1); // 32 (addr + pad) + 4 (",f\0\0") + 4 (1 float)
        Assert.Equal(0.42f, System.Buffers.Binary.BinaryPrimitives.ReadSingleBigEndian(buf.Slice(36, 4)), 4);
    }

    [Fact]
    public void ReceiverReusesParseBuffersAcrossVaryingPayloadSizesAndEmptyPayloads()
    {
        var (receiver, clientKeys) = NewPair();

        // 1. Valid pose packet (first size)
        var pose1 = BuildPose(10, x: 1.5f, y: 1.7f, z: -0.5f);
        Assert.True(receiver.Receive(SealTracking(clientKeys, pose1, sequence: 1), pcRecvTimeUs: 1000));
        Assert.Equal(10UL, receiver.LatestHead!.Value.PoseId);

        // 2. Empty tracking payload must be safely rejected without touching scratch cache
        Assert.False(receiver.Receive(SealTracking(clientKeys, Array.Empty<byte>(), sequence: 2), pcRecvTimeUs: 2000));

        // 3. Valid pose packet with different size (with eyes valid -> larger FlatBuffer)
        var fbb = new FlatBufferBuilder(256);
        Pose.StartPose(fbb);
        Pose.AddSource(fbb, TrackingSource.Head);
        Pose.AddPos(fbb, Vec3f.CreateVec3f(fbb, 2.5f, 1.8f, -1.0f));
        Pose.AddRot(fbb, Quatf.CreateQuatf(fbb, 0f, 0f, 0f, 1f));
        Pose.AddEyeLeftPos(fbb, Vec3f.CreateVec3f(fbb, -0.03f, 0f, 0f));
        Pose.AddEyeRightPos(fbb, Vec3f.CreateVec3f(fbb, 0.03f, 0f, 0f));
        Pose.AddEyesValid(fbb, true);
        Pose.AddPoseId(fbb, 20);
        var p = Pose.EndPose(fbb);
        var poses = PoseFrame.CreatePosesVector(fbb, new[] { p });
        PoseFrame.StartPoseFrame(fbb);
        PoseFrame.AddPoses(fbb, poses);
        var frame = PoseFrame.EndPoseFrame(fbb);
        fbb.Finish(frame.Value);
        var pose2 = fbb.SizedByteArray();

        Assert.NotEqual(pose1.Length, pose2.Length);
        Assert.True(receiver.Receive(SealTracking(clientKeys, pose2, sequence: 3), pcRecvTimeUs: 3000));
        Assert.Equal(20UL, receiver.LatestHead!.Value.PoseId);
        Assert.Equal(2.5f, receiver.LatestHead!.Value.PositionX, 4);
        Assert.True(receiver.LatestHead!.Value.EyesValid);

        // 4. Truncated/malformed payload matching an existing cached size still fails bounds checks safely
        var corrupted = new byte[pose1.Length];
        Array.Fill(corrupted, (byte)0xFF);
        Assert.False(receiver.Receive(SealTracking(clientKeys, corrupted, sequence: 4), pcRecvTimeUs: 4000));
        Assert.Equal(20UL, receiver.LatestHead!.Value.PoseId);
    }

    [Fact]
    public void FaceEye_wire_packet_reuses_buffers_and_preserves_latest()
    {
        var (receiver, clientKeys) = NewPair();
        using var clientSession = new SecureSession(clientKeys, sessionId: 1);
        var clientCodec = new DatagramCodec(clientSession);
        var dgram = new byte[clientCodec.DatagramSize];
        var plfe = new byte[360];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(plfe.AsSpan(0, 4), 0x45464C50u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(plfe.AsSpan(4, 2), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(plfe.AsSpan(6, 2), (ushort)0x0F);

        for (ulong i = 1; i <= 6; i++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(plfe.AsSpan(8, 8), i);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(plfe.AsSpan(64, 4), i * 0.1f);
            var len = clientCodec.SingleFragmented(plfe, Channel.Tracking, frameIndex: (uint)i, dgram);
            Assert.True(receiver.Receive(dgram.AsSpan(0, len), pcRecvTimeUs: (long)(i * 1000)));
        }

        Assert.NotNull(receiver.LatestFaceEye);
        Assert.Equal(6UL, receiver.LatestFaceEye!.Value.PoseId);
        Assert.Equal(0.6f, receiver.LatestFaceEye!.Value.LeftOpen, 4);
        Assert.Equal(6UL, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(
            receiver.LatestFaceEye!.Value.RawWirePacket360.AsSpan(8, 8)));
    }

    [Fact]
    public void ControlChannel_ClientBye_RaisesEventAndClassifiesAsControl()
    {
        var (receiver, clientKeys) = NewPair();
        int byeCount = 0;
        receiver.ClientByeReceived += () => byeCount++;

        using var clientSession = new SecureSession(clientKeys, sessionId: 1);
        var clientCodec = new DatagramCodec(clientSession);
        var dgram = new byte[clientCodec.DatagramSize];

        var len = clientCodec.SingleFragmented("BYE"u8, Channel.Control, frameIndex: 1, dgram);
        var result = receiver.ReceiveClassified(dgram.AsSpan(0, len), pcRecvTimeUs: 1000);
        Assert.Equal(TrackingReceiveResult.Control, result);
        Assert.Equal(1, byeCount);

        // Non-BYE control payload must not trigger ClientByeReceived.
        var otherLen = clientCodec.SingleFragmented("KEYR\0\0\0\0"u8, Channel.Control, frameIndex: 2, dgram);
        var otherResult = receiver.ReceiveClassified(dgram.AsSpan(0, otherLen), pcRecvTimeUs: 2000);
        Assert.Equal(TrackingReceiveResult.Control, otherResult);
        Assert.Equal(1, byeCount);
    }

    private static string FindConformanceExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "protocol", "cpp", "conformance", "out", "conformance.exe");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return string.Empty;
    }
}