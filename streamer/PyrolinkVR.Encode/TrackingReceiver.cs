using Google.FlatBuffers;
using PyrolinkVR.Platform;
using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;

namespace PyrolinkVR.Encode;

public enum TrackingReceiveResult
{
    Rejected = 0,
    Tracking = 1,
    Audio = 2,
    Ping = 3,
    Control = 4,
    Feedback = 5,
    ControlApplied = 6,
}

/// <summary>
/// Receives the headset's tracking uplink and keeps the latest sample per source.
/// </summary>
/// <remarks>
/// <para>
/// This is what turns the stream from a wireless monitor into VR: the PC cannot render the
/// correct view without knowing where the head is, and SteamVR cannot extrapolate to the
/// photon time without the velocities that come with it.
/// </para>
/// <para>
/// Latest-wins by design. A pose is worthless once a newer one exists, so nothing is queued
/// or retransmitted, and a datagram that fails authentication is dropped silently per §6.3.
/// The replay window lives in <see cref="SecureSession"/>, so a replayed pose cannot be
/// applied twice.
/// </para>
/// <para>
/// Not thread-safe on its own: the caller pumps it from one loop and reads
/// <see cref="LatestHead"/> from another under <see cref="SyncRoot"/>.
/// </para>
/// </remarks>
public sealed class TrackingReceiver
{
    /// <summary>One decoded tracking sample, in the headset's reference space.</summary>
    /// <param name="Source">Which device this describes.</param>
    /// <param name="Position">Metres.</param>
    /// <param name="Orientation">Unit quaternion (x, y, z, w).</param>
    /// <param name="LinearVelocity">m/s; zero when the runtime did not report it.</param>
    /// <param name="AngularVelocity">rad/s; zero when the runtime did not report it.</param>
    /// <param name="FovLeft">Tangent-space angle, negative (OpenXR convention).</param>
    /// <param name="FovRight">Tangent-space angle, positive.</param>
    /// <param name="FovUp">Tangent-space angle, positive.</param>
    /// <param name="FovDown">Tangent-space angle, negative.</param>
    /// <param name="DeviceTimeUs">Headset clock, microseconds.</param>
    /// <param name="PoseId">Monotonic per-source id; the PC stamps rendered frames with it.</param>
    /// <param name="PcRecvTimeUs">PC clock on arrival, for delay modelling.</param>
        /// <param name="EyeLeftPos">Left eye's offset from the head origin, metres.</param>
        /// <param name="EyeRightPos">Right eye's offset from the head origin, metres.</param>
        /// <param name="EyesValid">Whether the headset positioned both eyes.</param>
    public readonly record struct Sample(
        TrackingSource Source,
        float PositionX, float PositionY, float PositionZ,
        float OrientationX, float OrientationY, float OrientationZ, float OrientationW,
        float LinearVelocityX, float LinearVelocityY, float LinearVelocityZ,
        float AngularVelocityX, float AngularVelocityY, float AngularVelocityZ,
        float FovLeft, float FovRight, float FovUp, float FovDown,
        long DeviceTimeUs,
        ulong PoseId,
        long PcRecvTimeUs,
        bool IsAim = false,
            float Fov2Left = 0f, float Fov2Right = 0f, float Fov2Up = 0f, float Fov2Down = 0f,
            float EyeLeftX = 0f, float EyeLeftY = 0f, float EyeLeftZ = 0f,
            float EyeRightX = 0f, float EyeRightY = 0f, float EyeRightZ = 0f,
            bool EyesValid = false,
            float EyeLeftRotX = 0f, float EyeLeftRotY = 0f, float EyeLeftRotZ = 0f, float EyeLeftRotW = 1f,
            float EyeRightRotX = 0f, float EyeRightRotY = 0f, float EyeRightRotZ = 0f, float EyeRightRotW = 1f,
        float RefreshHz = 0f);

    private DatagramCodec _wire;
    private readonly byte[] _payload = new byte[DatagramHeader.MaxPayloadSize];
    private readonly Sample?[] _latest = new Sample?[4];
    private readonly (ulong PoseId, long PcRecvTimeUs)[] _headRecvRing = new (ulong, long)[512];
    private readonly List<Sample> _parsedSamples = new(8);
    private readonly List<Controller> _parsedControllers = new(4);
    private readonly HashSet<TrackingSource> _parsedSeen = new();
    private readonly (int Length, byte[] Buffer)[] _poseScratchCache = new (int, byte[])[4];
    private int _poseScratchCursor;
    private readonly byte[][] _faceEyeRawBuffers =
    [
        new byte[360],
        new byte[360],
        new byte[360],
        new byte[360],
    ];
    private int _faceEyeWriteSlot;
    private ClientDeviceHint? _latestDeviceProfile;
    private VrBatterySnapshot? _latestBatteryStatus;
    private ulong _batteryStatusSeq;
    private long _received;
    private long _rejected;
    private long _stale;

    /// <summary>Guards <see cref="LatestHead"/> and the counters across threads.</summary>
    public object SyncRoot { get; } = new();

    /// <summary>
    /// Raised when the client requests an immediate IDR keyframe (for inter-frame codecs
    /// H.264 / HEVC / AV1 after packet loss or live codec switch).
    /// </summary>
    public event Action<uint>? KeyframeRequested;

    public TrackingReceiver(DatagramCodec wire)
    {
        _wire = wire ?? throw new ArgumentNullException(nameof(wire));
    }

    /// <summary>Swaps the wire codec and resets cached poses/feedback for a resumed client session.</summary>
    public void ResetCodec(DatagramCodec wire)
    {
        ArgumentNullException.ThrowIfNull(wire);
        lock (SyncRoot)
        {
            _wire = wire;
            Array.Clear(_latest);
            Array.Clear(_headRecvRing);
            _aim.AsSpan().Clear();
            Array.Clear(_controllers);
            _latestFaceEye = null;
            _latestDeviceProfile = null;
            _latestBatteryStatus = null;
            _batteryStatusSeq = 0;
            _hasFeedback = false;
            _fbSuperseded = 0;
            _fbGap = 0;
            _fbFecRepaired = 0;
            _fbMaxBurstLoss = 0;
            _fbClientRepeats = 0;
            _fbRxSpanMax = 0f;
            _fbPktGapMax = 0f;
            _fbRttSum = 0;
            _fbRttCount = 0;
            _fbPhaseErrSum = 0;
            _fbPhaseErrCount = 0;
        }
    }

    /// <summary>Tracking datagrams accepted.</summary>
    public long Received { get { lock (SyncRoot) return _received; } }

    /// <summary>Datagrams dropped: malformed, unauthenticated, replayed or unparseable.</summary>
    public long Rejected { get { lock (SyncRoot) return _rejected; } }

    /// <summary>Samples discarded because a newer one for that source had already arrived.</summary>
    public long Stale { get { lock (SyncRoot) return _stale; } }

    /// <summary>The newest head sample, or null before the first one arrives.</summary>
    public Sample? LatestHead
    {
        get { lock (SyncRoot) return _latest[(int)TrackingSource.Head]; }
    }

    /// <summary>Looks up when a specific head pose arrived on the PC, if still in the history ring.</summary>
    public bool TryGetHeadRecvTimeUs(ulong poseId, out long pcRecvTimeUs)
    {
        if (poseId == 0)
        {
            pcRecvTimeUs = 0;
            return false;
        }
        lock (SyncRoot)
        {
            ref readonly var entry = ref _headRecvRing[poseId & 511];
            if (entry.PoseId == poseId && entry.PcRecvTimeUs > 0)
            {
                pcRecvTimeUs = entry.PcRecvTimeUs;
                return true;
            }
        }
        pcRecvTimeUs = 0;
        return false;
    }

    /// <summary>Latest headset device &amp; controller profile sent over the control channel.</summary>
    public ClientDeviceHint? LatestDeviceProfile
    {
        get { lock (SyncRoot) return _latestDeviceProfile; }
    }

    /// <summary>Latest headset &amp; controller battery snapshot sent over the control channel.</summary>
    public VrBatterySnapshot? LatestBatteryStatus
    {
        get { lock (SyncRoot) return _latestBatteryStatus; }
    }

    /// <summary>Monotonic count of received <c>BatteryStatus</c> control messages (includes heartbeats).</summary>
    public ulong BatteryStatusSequence
    {
        get { lock (SyncRoot) return _batteryStatusSeq; }
    }

    /// <summary>The newest sample for <paramref name="source"/>, or null.</summary>
    public Sample? Latest(TrackingSource source)
    {
        var index = (int)source;
        if ((uint)index >= (uint)_latest.Length) return null;
        lock (SyncRoot) return _latest[index];
    }

    /// <summary>One controller's non-pose input, paired with the pose of the same source.</summary>
    /// <param name="Source">LeftController or RightController.</param>
    /// <param name="Buttons">ControllerButton bitmask.</param>
    /// <param name="Trigger">0..1.</param>
    /// <param name="Grip">0..1 squeeze.</param>
    /// <param name="ThumbstickX">-1..1.</param>
    /// <param name="ThumbstickY">-1..1.</param>
    /// <param name="Active">False when the runtime did not report this hand.</param>
    /// <param name="PoseId">The pose id this state belongs to.</param>
    public readonly record struct Controller(
        TrackingSource Source,
        uint Buttons,
        float Trigger,
        float Grip,
        float ThumbstickX,
        float ThumbstickY,
        bool Active,
        ulong PoseId);

    private readonly Controller?[] _controllers = new Controller?[4];

    /// <summary>The newest controller state for a hand, or null.</summary>
    public Controller? LatestController(TrackingSource source)
    {
        var index = (int)source;
        if ((uint)index >= (uint)_controllers.Length) return null;
        lock (SyncRoot) return _controllers[index];
    }

    public readonly record struct FaceEyeState(
        ulong PoseId,
        ushort Flags,
        float GazeX, float GazeY, float GazeZ, float GazeW,
        float LeftEyeX, float LeftEyeY, float LeftEyeZ, float LeftEyeW,
        float RightEyeX, float RightEyeY, float RightEyeZ, float RightEyeW,
        float LeftOpen, float RightOpen, float LeftBlink, float RightBlink,
        byte[] RawWirePacket360,
        long PcRecvTimeUs = 0)
    {
        public bool HasGaze => (Flags & 1) != 0;
        public bool HasSocialEyes => (Flags & 2) != 0;
        public bool HasFace => (Flags & 4) != 0;
        public bool HasOpenness => (Flags & 8) != 0;
    }

    private FaceEyeState? _latestFaceEye;
    public FaceEyeState? LatestFaceEye { get { lock (SyncRoot) return _latestFaceEye; } }

    public bool Receive(ReadOnlySpan<byte> datagram, long pcRecvTimeUs)
        => Receive(datagram, pcRecvTimeUs, onPing: null, onAudio: null, onClientLog: null);

    private Action<ReadOnlySpan<byte>>? _handTrackingHandler;

    /// <summary>Registers a zero-allocation handler for incoming 1,176-byte <c>'PLHT'</c> packets.</summary>
    public void SetHandTrackingHandler(Action<ReadOnlySpan<byte>>? handler) =>
        Volatile.Write(ref _handTrackingHandler, handler);

    /// <summary>
    /// Authenticates and applies one received datagram. Non-tracking channels and anything
    /// that fails authentication are ignored; this never throws on network input.
    /// </summary>
    /// <returns>True when a tracking sample was applied.</returns>
    public bool Receive(
        ReadOnlySpan<byte> datagram,
        long pcRecvTimeUs,
        Action<ReadOnlySpan<byte>>? onPing,
        Action<ReadOnlySpan<byte>>? onAudio = null,
        Action<ReadOnlySpan<byte>>? onClientLog = null)
        => ReceiveClassified(
            datagram,
            pcRecvTimeUs,
            onPing,
            onAudio is null ? null : (_, payload) => onAudio(payload),
            onClientLog) is TrackingReceiveResult.Tracking or TrackingReceiveResult.ControlApplied;

    /// <summary>
    /// Authenticates and classifies one received datagram, passing the audio chunk sequence
    /// (<c>header.FrameIndex</c>) to <paramref name="onAudio"/> and returning a non-rejected
    /// classification for valid Audio/Ping/Control packets so callers do not miscount them
    /// as rejected tracking datagrams.
    /// </summary>
    public event Action<bool, byte>? HudStateReported;

    /// <summary>Raised when the headset sends a clean <c>BYE</c> control packet on disconnect.</summary>
    public event Action? ClientByeReceived;

    public static bool TryParseByePacket(ReadOnlySpan<byte> payload) =>
        payload.Length >= 3 &&
        payload[0] == (byte)'B' &&
        payload[1] == (byte)'Y' &&
        payload[2] == (byte)'E';

    public static bool TryParseHudStatePacket(ReadOnlySpan<byte> payload, out bool enabled, out byte seq)
    {
        enabled = false;
        seq = 0;
        if (payload.Length != 6 ||
            payload[0] != (byte)'H' ||
            payload[1] != (byte)'U' ||
            payload[2] != (byte)'D' ||
            payload[3] != (byte)'S')
        {
            return false;
        }
        enabled = payload[4] != 0;
        seq = payload[5];
        return true;
    }

    public TrackingReceiveResult ReceiveClassified(
        ReadOnlySpan<byte> datagram,
        long pcRecvTimeUs,
        Action<ReadOnlySpan<byte>>? onPing = null,
        Action<uint, ReadOnlySpan<byte>>? onAudio = null,
        Action<ReadOnlySpan<byte>>? onClientLog = null)
    {
        if (!_wire.TryDecode(datagram, _payload, out var header, out var payloadLength))
        {
            return TrackingReceiveResult.Rejected;
        }

        if (header.Channel == Channel.Ping)
        {
            onPing?.Invoke(_payload.AsSpan(0, payloadLength));
            return TrackingReceiveResult.Ping;
        }

        if (header.Channel == Channel.Audio)
        {
            onAudio?.Invoke(header.FrameIndex, _payload.AsSpan(0, payloadLength));
            return TrackingReceiveResult.Audio;
        }

        if (header.Channel == Channel.Control)
        {
            // The client's log arrives as a numbered chunk sequence. It is checked before
            // the FlatBuffer branch because the tag is cheaper to test and the two can
            // never be confused.
            if (payloadLength >= 4 &&
                _payload[0] == (byte)'C' && _payload[1] == (byte)'L' &&
                _payload[2] == (byte)'O' && _payload[3] == (byte)'G')
            {
                onClientLog?.Invoke(_payload.AsSpan(0, payloadLength));
                return TrackingReceiveResult.Control;
            }

            if (payloadLength >= 8 &&
                _payload[0] == (byte)'K' && _payload[1] == (byte)'E' &&
                _payload[2] == (byte)'Y' && _payload[3] == (byte)'R')
            {
                var reqFrame = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_payload.AsSpan(4, 4));
                KeyframeRequested?.Invoke(reqFrame);
                return TrackingReceiveResult.Control;
            }

            if (TryParseByePacket(_payload.AsSpan(0, payloadLength)))
            {
                ClientByeReceived?.Invoke();
                return TrackingReceiveResult.Control;
            }

            if (TryParseHudStatePacket(_payload.AsSpan(0, payloadLength), out bool hudEnabled, out byte hudSeq))
            {
                HudStateReported?.Invoke(hudEnabled, hudSeq);
                return TrackingReceiveResult.Control;
            }

            if (payloadLength > 4 &&
                _payload[0] == (byte)'P' && _payload[1] == (byte)'L' &&
                _payload[2] == (byte)'C' && _payload[3] == (byte)'M')
            {
                try
                {
                    var bb = new ByteBuffer(_payload, 4);
                    var msg = ControlMessage.GetRootAsControlMessage(bb);
                    if (msg.PayloadType == ControlPayload.DeviceProfile)
                    {
                        var dp = msg.PayloadAsDeviceProfile();
                        var dev = new ClientDeviceHint(
                            dp.Family,
                            dp.PreferStageSpace,
                            dp.Manufacturer ?? string.Empty,
                            dp.Model ?? string.Empty,
                            dp.Device ?? string.Empty,
                            dp.RuntimeName ?? string.Empty,
                            dp.InteractionProfile ?? string.Empty);
                        lock (SyncRoot) _latestDeviceProfile = dev;
                        return TrackingReceiveResult.ControlApplied;
                    }
                    if (msg.PayloadType == ControlPayload.BatteryStatus)
                    {
                        var bs = msg.PayloadAsBatteryStatus();
                        var snap = new VrBatterySnapshot(
                            bs.HeadsetPercent,
                            bs.HeadsetCharging,
                            bs.LeftPercent,
                            bs.LeftCharging,
                            bs.RightPercent,
                            bs.RightCharging);
                        lock (SyncRoot)
                        {
                            _latestBatteryStatus = snap;
                            _batteryStatusSeq++;
                        }
                        return TrackingReceiveResult.ControlApplied;
                    }
                }
                catch
                {
                    lock (SyncRoot) _rejected++;
                }
            }
            return TrackingReceiveResult.Control;
        }

        if (header.Channel == Channel.Feedback)
        {
            if (payloadLength >= 12)
            {
                var sup = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_payload.AsSpan(0, 4));
                var gap = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_payload.AsSpan(4, 4));
                var rtt = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(_payload.AsSpan(8, 4));
                var hasPhase = payloadLength >= 16;
                var phaseErr = hasPhase
                    ? System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(_payload.AsSpan(12, 4))
                    : 0f;
                var fecRepaired = payloadLength >= 20
                    ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_payload.AsSpan(16, 4))
                    : 0u;
                var maxBurstLoss = payloadLength >= 22
                    ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(_payload.AsSpan(20, 2))
                    : (ushort)0;
                var clientRepeats = payloadLength >= 24
                    ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(_payload.AsSpan(22, 2))
                    : (ushort)0;
                var rxSpanMs = payloadLength >= 28
                    ? System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(_payload.AsSpan(24, 4))
                    : 0f;
                var pktGapMaxMs = payloadLength >= 32
                    ? System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(_payload.AsSpan(28, 4))
                    : 0f;
                var decodeRepeats = payloadLength >= 34
                    ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(_payload.AsSpan(32, 2))
                    : (ushort)0;
                var gpuDecodeMs = payloadLength >= 38
                    ? System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(_payload.AsSpan(34, 4))
                    : 0f;
                var pingMinRttMs = payloadLength >= 42
                    ? System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(_payload.AsSpan(38, 4))
                    : 0f;
                var gpuDrawMs = payloadLength >= 46
                    ? System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(_payload.AsSpan(42, 4))
                    : 0f;
                var waitPeriodRatio = payloadLength >= 50
                    ? System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(_payload.AsSpan(46, 4))
                    : 1.0f;
                lock (SyncRoot)
                {
                    _fbSuperseded += sup;
                    _fbGap += gap;
                    _fbFecRepaired += fecRepaired;
                    if (maxBurstLoss > _fbMaxBurstLoss)
                        _fbMaxBurstLoss = maxBurstLoss;
                    _fbClientRepeats += clientRepeats;
                    _fbDecodeRepeats += decodeRepeats;
                    if (float.IsFinite(gpuDecodeMs) && gpuDecodeMs > 0f && gpuDecodeMs < 100f && gpuDecodeMs > _fbGpuDecodeMs)
                        _fbGpuDecodeMs = gpuDecodeMs;
                    if (float.IsFinite(gpuDrawMs) && gpuDrawMs > 0f && gpuDrawMs < 100f && gpuDrawMs > _fbGpuDrawMs)
                        _fbGpuDrawMs = gpuDrawMs;
                    if (float.IsFinite(waitPeriodRatio) && waitPeriodRatio >= 0.5f && waitPeriodRatio <= 3.0f && waitPeriodRatio > _fbWaitPeriodRatio)
                        _fbWaitPeriodRatio = waitPeriodRatio;
                    if (float.IsFinite(pingMinRttMs) && pingMinRttMs > 0f && pingMinRttMs < 200f)
                        _fbPingMinRttMs = pingMinRttMs;
                    if (float.IsFinite(rxSpanMs) && rxSpanMs >= 0f && rxSpanMs > _fbRxSpanMax)
                        _fbRxSpanMax = rxSpanMs;
                    if (float.IsFinite(pktGapMaxMs) && pktGapMaxMs >= 0f && pktGapMaxMs > _fbPktGapMax)
                        _fbPktGapMax = pktGapMaxMs;
                    if (rtt > 0f && !float.IsNaN(rtt) && !float.IsInfinity(rtt))
                    {
                        _fbRttSum += rtt;
                        _fbRttCount++;
                    }
                    if (hasPhase && float.IsFinite(phaseErr) && MathF.Abs(phaseErr) < 100f)
                    {
                        _fbPhaseErrSum += phaseErr;
                        _fbPhaseErrCount++;
                    }
                    _hasFeedback = true;
                }
            }
            return TrackingReceiveResult.Feedback;
        }
        if (header.Channel != Channel.Tracking) return TrackingReceiveResult.Rejected;

        // Coalesced PoseFrame + 360-byte PLFE bundle ('PLTK') halving uplink Wi-Fi TXOPs.
        ReadOnlySpan<byte> posePayload;
        if (payloadLength >= 6 + 360 &&
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_payload.AsSpan(0, 4)) == 0x4B544C50u)
        {
            var poseLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(_payload.AsSpan(4, 2));
            if (poseLen == 0 || 6 + poseLen + 360 > payloadLength)
            {
                lock (SyncRoot) _rejected++;
                return TrackingReceiveResult.Rejected;
            }
            TryApplyFaceEye(_payload.AsSpan(6 + poseLen, 360), pcRecvTimeUs, countReceived: false);
            posePayload = _payload.AsSpan(6, poseLen);
        }
        else if (payloadLength >= 360 &&
                 System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_payload.AsSpan(0, 4)) == 0x45464C50u)
        {
            // Standalone 360-byte Face & Eye packet ('PLFE') from legacy/fallback clients.
            return TryApplyFaceEye(_payload.AsSpan(0, 360), pcRecvTimeUs, countReceived: true)
                ? TrackingReceiveResult.Tracking
                : TrackingReceiveResult.Rejected;
        }
        else if (payloadLength >= VrHandTrackingPublisher.LegacyWireSize &&
                 System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_payload.AsSpan(0, 4)) == 0x54484C50u)
        {
            // Standalone Hand & Finger tracking packet ('PLHT', 1,224 B with aimPose or 1,176 B legacy).
            var handler = Volatile.Read(ref _handTrackingHandler);
            var len = payloadLength >= VrHandTrackingPublisher.WireSize
                ? VrHandTrackingPublisher.WireSize
                : VrHandTrackingPublisher.LegacyWireSize;
            handler?.Invoke(_payload.AsSpan(0, len));
            lock (SyncRoot) _received++;
            return TrackingReceiveResult.Tracking;
        }
        else
        {
            if (payloadLength <= 0)
            {
                lock (SyncRoot) _rejected++;
                return TrackingReceiveResult.Rejected;
            }
            posePayload = _payload.AsSpan(0, payloadLength);
        }

        var scratch = AcquirePoseScratch(posePayload.Length);
        if (!TryParseCore(posePayload, pcRecvTimeUs, _parsedSamples, _parsedControllers, _parsedSeen, scratch))
        {
            lock (SyncRoot) _rejected++;
            return TrackingReceiveResult.Rejected;
        }

        var applied = false;
        lock (SyncRoot)
        {
            foreach (var sample in _parsedSamples)
            {
                var index = (int)sample.Source;
                if ((uint)index >= (uint)_latest.Length) continue;

                // Latest-wins on the pose id, not arrival order: UDP can reorder, and
                // applying an older pose would move the rendered view backwards.
                // A controller sends grip AND aim under one source; the grip is first, so
                // equal ids must be accepted for the aim rather than discarded as stale.
                var current = _latest[index];
                if (current.HasValue && sample.PoseId < current.Value.PoseId)
                {
                    _stale++;
                    continue;
                }
                if (sample.IsAim)
                {
                    _aim[index] = sample;
                }
                else
                {
                    _latest[index] = sample;
                    if (sample.Source == TrackingSource.Head && sample.PoseId != 0 && sample.PcRecvTimeUs > 0)
                    {
                        _headRecvRing[sample.PoseId & 511] = (sample.PoseId, sample.PcRecvTimeUs);
                    }
                }
                applied = true;
            }

            foreach (var controller in _parsedControllers)
            {
                var index = (int)controller.Source;
                if ((uint)index >= (uint)_controllers.Length) continue;
                var current = _controllers[index];
                if (current.HasValue && controller.PoseId < current.Value.PoseId) continue;
                _controllers[index] = controller;
                applied = true;
            }

            if (applied) _received++; else _rejected++;
        }
        return applied ? TrackingReceiveResult.Tracking : TrackingReceiveResult.Rejected;
    }

    private bool TryApplyFaceEye(ReadOnlySpan<byte> p, long pcRecvTimeUs, bool countReceived)
    {
        if (p.Length < 360 ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(0, 4)) != 0x45464C50u)
            return false;
        var ver = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(4, 2));
        if (ver != 1) return false;
        var flags = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(6, 2));
        var poseId = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(8, 8));
        static float F(ReadOnlySpan<byte> s, int off) =>
            System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(s.Slice(off, 4));
        lock (SyncRoot)
        {
            var rawCopy = _faceEyeRawBuffers[_faceEyeWriteSlot];
            _faceEyeWriteSlot = (_faceEyeWriteSlot + 1) % _faceEyeRawBuffers.Length;
            p.Slice(0, 360).CopyTo(rawCopy);
            var fe = new FaceEyeState(
                poseId, flags,
                F(p, 16), F(p, 20), F(p, 24), F(p, 28),
                F(p, 32), F(p, 36), F(p, 40), F(p, 44),
                F(p, 48), F(p, 52), F(p, 56), F(p, 60),
                F(p, 64), F(p, 68), F(p, 72), F(p, 76),
                rawCopy,
                pcRecvTimeUs);
            if (!_latestFaceEye.HasValue || poseId >= _latestFaceEye.Value.PoseId)
                _latestFaceEye = fe;
            if (countReceived) _received++;
        }
        return true;
    }

    private byte[] AcquirePoseScratch(int length)
    {
        for (var i = 0; i < _poseScratchCache.Length; i++)
        {
            if (_poseScratchCache[i].Buffer is { } cached && _poseScratchCache[i].Length == length)
                return cached;
        }
        var buf = new byte[length];
        _poseScratchCache[_poseScratchCursor] = (length, buf);
        _poseScratchCursor = (_poseScratchCursor + 1) % _poseScratchCache.Length;
        return buf;
    }

    private readonly Sample?[] _aim = new Sample?[4];
    private bool _hasFeedback;
    private uint _fbSuperseded;
    private uint _fbGap;
    private uint _fbFecRepaired;
    private ushort _fbMaxBurstLoss;
    private uint _fbClientRepeats;
    private uint _fbDecodeRepeats;
    private float _fbGpuDecodeMs;
    private float _fbGpuDrawMs;
    private float _fbWaitPeriodRatio;
    private float _fbPingMinRttMs;
    private float _fbRxSpanMax;
    private float _fbPktGapMax;
    private double _fbRttSum;
    private int _fbRttCount;
    private double _fbPhaseErrSum;
    private int _fbPhaseErrCount;

    public bool TryTakeFeedback(out uint supersededDelta, out uint gapDelta, out float rttMs)
        => TryTakeFeedback(out supersededDelta, out gapDelta, out rttMs, out _, out _, out _, out _, out _, out _);

    public bool TryTakeFeedback(out uint supersededDelta, out uint gapDelta, out float rttMs, out float phaseErrMs)
        => TryTakeFeedback(out supersededDelta, out gapDelta, out rttMs, out phaseErrMs, out _, out _, out _, out _, out _);

    public bool TryTakeFeedback(out uint supersededDelta, out uint gapDelta, out float rttMs, out float phaseErrMs, out uint fecRepairedDelta)
        => TryTakeFeedback(out supersededDelta, out gapDelta, out rttMs, out phaseErrMs, out fecRepairedDelta, out _, out _, out _, out _);

    public bool TryTakeFeedback(out uint supersededDelta, out uint gapDelta, out float rttMs, out float phaseErrMs, out uint fecRepairedDelta, out ushort maxBurstLoss)
        => TryTakeFeedback(out supersededDelta, out gapDelta, out rttMs, out phaseErrMs, out fecRepairedDelta, out maxBurstLoss, out _, out _, out _);

    public bool TryTakeFeedback(
        out uint supersededDelta,
        out uint gapDelta,
        out float rttMs,
        out float phaseErrMs,
        out uint fecRepairedDelta,
        out ushort maxBurstLoss,
        out uint clientRepeatsDelta,
        out float rxSpanMaxMs,
        out float pktGapMaxMs)
        => TryTakeFeedback(out supersededDelta, out gapDelta, out rttMs, out phaseErrMs, out fecRepairedDelta,
            out maxBurstLoss, out clientRepeatsDelta, out rxSpanMaxMs, out pktGapMaxMs, out _, out _, out _);

    public bool TryTakeFeedback(
        out uint supersededDelta,
        out uint gapDelta,
        out float rttMs,
        out float phaseErrMs,
        out uint fecRepairedDelta,
        out ushort maxBurstLoss,
        out uint clientRepeatsDelta,
        out float rxSpanMaxMs,
        out float pktGapMaxMs,
        out uint decodeRepeatsDelta,
        out float gpuDecodeMs,
        out float pingMinRttMs)
        => TryTakeFeedback(out supersededDelta, out gapDelta, out rttMs, out phaseErrMs, out fecRepairedDelta,
            out maxBurstLoss, out clientRepeatsDelta, out rxSpanMaxMs, out pktGapMaxMs,
            out decodeRepeatsDelta, out gpuDecodeMs, out pingMinRttMs, out _, out _);

    public bool TryTakeFeedback(
        out uint supersededDelta,
        out uint gapDelta,
        out float rttMs,
        out float phaseErrMs,
        out uint fecRepairedDelta,
        out ushort maxBurstLoss,
        out uint clientRepeatsDelta,
        out float rxSpanMaxMs,
        out float pktGapMaxMs,
        out uint decodeRepeatsDelta,
        out float gpuDecodeMs,
        out float pingMinRttMs,
        out float gpuDrawMs,
        out float waitPeriodRatio)
    {
        lock (SyncRoot)
        {
            if (!_hasFeedback)
            {
                supersededDelta = 0;
                gapDelta = 0;
                rttMs = 0f;
                phaseErrMs = 0f;
                fecRepairedDelta = 0;
                maxBurstLoss = 0;
                clientRepeatsDelta = 0;
                rxSpanMaxMs = 0f;
                pktGapMaxMs = 0f;
                decodeRepeatsDelta = 0;
                gpuDecodeMs = 0f;
                pingMinRttMs = 0f;
                gpuDrawMs = 0f;
                waitPeriodRatio = 1.0f;
                return false;
            }
            supersededDelta = _fbSuperseded;
            gapDelta = _fbGap;
            fecRepairedDelta = _fbFecRepaired;
            maxBurstLoss = _fbMaxBurstLoss;
            clientRepeatsDelta = _fbClientRepeats;
            decodeRepeatsDelta = _fbDecodeRepeats;
            gpuDecodeMs = _fbGpuDecodeMs;
            gpuDrawMs = _fbGpuDrawMs;
            waitPeriodRatio = _fbWaitPeriodRatio > 0f ? _fbWaitPeriodRatio : 1.0f;
            pingMinRttMs = _fbPingMinRttMs;
            rxSpanMaxMs = _fbRxSpanMax;
            pktGapMaxMs = _fbPktGapMax;
            rttMs = _fbRttCount > 0 ? (float)(_fbRttSum / _fbRttCount) : 0f;
            phaseErrMs = _fbPhaseErrCount > 0 ? (float)(_fbPhaseErrSum / _fbPhaseErrCount) : 0f;
            _fbSuperseded = 0;
            _fbGap = 0;
            _fbFecRepaired = 0;
            _fbMaxBurstLoss = 0;
            _fbClientRepeats = 0;
            _fbDecodeRepeats = 0;
            _fbGpuDecodeMs = 0f;
            _fbGpuDrawMs = 0f;
            _fbWaitPeriodRatio = 0f;
            _fbPingMinRttMs = 0f;
            _fbRxSpanMax = 0f;
            _fbPktGapMax = 0f;
            _fbRttSum = 0.0;
            _fbRttCount = 0;
            _fbPhaseErrSum = 0.0;
            _fbPhaseErrCount = 0;
            _hasFeedback = false;
            return true;
        }
    }

    /// <summary>The newest aim pose for a hand (the pointing ray), or null.</summary>
    public Sample? LatestAim(TrackingSource source)
    {
        var index = (int)source;
        if ((uint)index >= (uint)_aim.Length) return null;
        lock (SyncRoot) return _aim[index];
    }

    /// <summary>
    /// Parses a PoseFrame payload. Exposed for tests: the client's encoder must produce
    /// exactly what this accepts, so the pairing is verified rather than assumed.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> payload, long pcRecvTimeUs, out List<Sample> samples)
        => TryParse(payload, pcRecvTimeUs, out samples, out _);

    /// <summary>
    /// Parses a PoseFrame including controller state. The controller records inherit the
    /// frame's pose id so buttons and poses are applied as one instant.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> payload, long pcRecvTimeUs,
        out List<Sample> samples, out List<Controller> controllers)
    {
        samples = new List<Sample>();
        controllers = new List<Controller>();
        if (payload.IsEmpty) return false;
        return TryParseCore(payload, pcRecvTimeUs, samples, controllers, new HashSet<TrackingSource>(), payload.ToArray());
    }

    private static bool TryParseCore(
        ReadOnlySpan<byte> payload,
        long pcRecvTimeUs,
        List<Sample> samples,
        List<Controller> controllers,
        HashSet<TrackingSource> seen,
        byte[] exactSizedBuffer)
    {
        samples.Clear();
        controllers.Clear();
        seen.Clear();
        if (payload.IsEmpty) return false;

        ulong lastPoseId = 0;
        try
        {
            payload.CopyTo(exactSizedBuffer);
            var buffer = new ByteBuffer(exactSizedBuffer);
            var frame = PoseFrame.GetRootAsPoseFrame(buffer);
            var poses = frame.PosesLength;
            for (var i = 0; i < poses; i++)
            {
                var pose = frame.Poses(i);
                if (pose is null) continue;

                var pos = pose.Value.Pos;
                var rot = pose.Value.Rot;
                // A pose without position or orientation cannot place a view; the schema
                // allows them to be absent, so this is a real case, not defensive padding.
                if (pos is null || rot is null) continue;

                var lin = pose.Value.LinearVelocity;
                var ang = pose.Value.AngularVelocity;
                                var eyeLeft = pose.Value.EyeLeftPos;
                                var eyeRight = pose.Value.EyeRightPos;
                                var eyeLeftRot = pose.Value.EyeLeftRot;
                                var eyeRightRot = pose.Value.EyeRightRot;
                // The client sends grip then aim for each hand under the same source. The
                // second record for a source in one frame is the aim; ordering is part of
                // the wire contract, pinned by the cross-language test.
                var isAim = pose.Value.Source != TrackingSource.Head && seen.Contains(pose.Value.Source);
                seen.Add(pose.Value.Source);
                lastPoseId = pose.Value.PoseId;
                samples.Add(new Sample(
                    pose.Value.Source,
                    pos.Value.X, pos.Value.Y, pos.Value.Z,
                    rot.Value.X, rot.Value.Y, rot.Value.Z, rot.Value.W,
                    lin?.X ?? 0f, lin?.Y ?? 0f, lin?.Z ?? 0f,
                    ang?.X ?? 0f, ang?.Y ?? 0f, ang?.Z ?? 0f,
                    pose.Value.FovLeft, pose.Value.FovRight, pose.Value.FovUp, pose.Value.FovDown,
                    pose.Value.DeviceTimeUs,
                    pose.Value.PoseId,
                    pcRecvTimeUs,
                    isAim,
                                        pose.Value.Fov2Left, pose.Value.Fov2Right, pose.Value.Fov2Up, pose.Value.Fov2Down,
                                        eyeLeft?.X ?? 0f, eyeLeft?.Y ?? 0f, eyeLeft?.Z ?? 0f,
                                        eyeRight?.X ?? 0f, eyeRight?.Y ?? 0f, eyeRight?.Z ?? 0f,
                                        pose.Value.EyesValid,
                                        eyeLeftRot?.X ?? 0f, eyeLeftRot?.Y ?? 0f, eyeLeftRot?.Z ?? 0f, eyeLeftRot?.W ?? 1f,
                                        eyeRightRot?.X ?? 0f, eyeRightRot?.Y ?? 0f, eyeRightRot?.Z ?? 0f, eyeRightRot?.W ?? 1f,
                    pose.Value.RefreshHz));
            }

            for (var i = 0; i < frame.ControllersLength; i++)
            {
                var c = frame.Controllers(i);
                if (c is null) continue;
                // The controller's pose id comes from the frame it belongs to, so buttons
                // and poses are applied as one instant rather than a frame apart.
                controllers.Add(new Controller(c.Value.Source, c.Value.Buttons, c.Value.Trigger,
                    c.Value.Grip, c.Value.ThumbstickX, c.Value.ThumbstickY, c.Value.Active,
                    lastPoseId));
            }
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            // FlatBuffers throws on a truncated or hostile buffer. Network input must never
            // take the streamer down.
            samples.Clear();
            controllers.Clear();
            return false;
        }

        return samples.Count > 0;
    }
}