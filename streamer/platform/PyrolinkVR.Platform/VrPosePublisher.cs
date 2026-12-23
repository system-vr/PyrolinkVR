using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;

namespace PyrolinkVR.Platform;

/// <summary>
/// Publishes the headset's newest pose to the PyrolinkVR SteamVR driver.
/// </summary>
/// <remarks>
/// <para>
/// This completes the tracking loop: the headset sends its pose over UDP, the streamer
/// authenticates it, and this hands it to the driver, which feeds SteamVR. SteamVR then
/// renders the game's eyes for that pose and extrapolates to the photon time using the
/// velocities. Without this the driver would report a static head and the world would not
/// move with the user.
/// </para>
/// <para>
/// Same seqlock discipline as the frame channel, in the opposite direction: odd while
/// writing, even when stable. A cross-process mutex would let a crashed or suspended
/// compositor block the streamer.
/// </para>
/// <para>
/// The driver creates the mapping. Until it does, writes are dropped rather than queued —
/// a pose is worthless once a newer one exists, and SteamVR not running is a normal state.
/// </para>
/// </remarks>
public sealed class VrPosePublisher : IVrPosePublisher
{
    private const uint Magic = 0x50564C50;  // 'PLVP'
    private const uint Version = 8;
    private const uint MinVersion = 7;
    private const int HeadSize = 128;
    private const int ControllerSize = 128;
        // Version 4 appends an eye record after the controllers, so no existing offset moved.
        private const int EyeRecordOffset = HeadSize + 2 * ControllerSize;
        private const int HapticRecordOffset = EyeRecordOffset + 64;
        private const int HapticSlotSize = 16;
        private const int StatusRecordOffset = HapticRecordOffset + 2 * HapticSlotSize;
        private const int StatusRecordSize = 32;
        private const int V7ChannelSize = StatusRecordOffset;
        private const int ChannelSize = StatusRecordOffset + StatusRecordSize;

        // Status record offsets (version 8); must match pose_channel.h.
        private const int StatusFlags = 0;
        private const int StatusHmdPct = 4;
        private const int StatusLeftPct = 5;
        private const int StatusRightPct = 6;
        private const int StatusHapticsPct = 7;
        private const int StatusBatteryId = 8;
        private const uint StatusFlagHmdValid = 1u << 0;
        private const uint StatusFlagHmdCharging = 1u << 1;
        private const uint StatusFlagLeftValid = 1u << 2;
        private const uint StatusFlagLeftCharging = 1u << 3;
        private const uint StatusFlagRightValid = 1u << 4;
        private const uint StatusFlagRightCharging = 1u << 5;
        private const uint StatusFlagHapticsValid = 1u << 6;

        // Eye record offsets; must match pose_channel.h.
        private const int EyeFlags = 0;
        private const int EyeLeftPos = 4;
        private const int EyeRightPos = 16;
        private const int EyeLeftRot = 28;
        private const int EyeRightRot = 44;
        private const int EyeRefreshHz = 60;
        private const uint EyeValid = 1u << 0;
    public const string ChannelName = @"Local\PyrolinkVR.Pose";
    private const string ReadyEventName = @"Local\PyrolinkVR.PoseReady";

    // Controller record offsets; must match pose_channel.h.
    private const int CtrlId = 0;
    private const int CtrlFlags = 8;
    private const int CtrlButtons = 12;
    private const int CtrlGripPos = 16;
    private const int CtrlGripRot = 28;
    private const int CtrlAimPos = 44;
    private const int CtrlAimRot = 56;
    private const int CtrlLinear = 72;
    private const int CtrlAngular = 84;
    private const int CtrlTrigger = 96;
    private const int CtrlGrip = 100;
    private const int CtrlStickX = 104;
    private const int CtrlStickY = 108;
    private const uint CtrlActive = 1u << 0;
    private const uint CtrlAimValid = 1u << 1;

    // Field offsets; must match streamer/vrbridge/pose_channel.h.
    private const int OffsetId = 8;
    private const int OffsetDeviceTimeUs = 16;
    private const int OffsetPosition = 24;
    private const int OffsetOrientation = 36;
    private const int OffsetFlags = 52;
    private const int OffsetSequence = 56;
    private const int OffsetLinearVelocity = 64;
    private const int OffsetAngularVelocity = 76;
    private const int OffsetFov = 88;
    private const int OffsetFov2 = 104;
    private const int OffsetPhaseErrMs = 120;
    private const int OffsetPhaseSeq = 124;

    private const uint FlagFovValid = 1u << 0;
    private const uint FlagVelocityValid = 1u << 1;
    public const uint PoseFlagDisconnected = 1u << 3;
    private const uint FlagDebugLog = 1u << 2;

    private MemoryMappedFile? _mapping;
    private MemoryMappedViewAccessor? _view;
    private VrSharedMemory.VrWakeSignal? _readyEvent;
    private ulong _sequence;
    private bool _disposed;
    private bool _warned;
    private readonly byte[] _headPreBuf = new byte[48];
    private readonly byte[] _headPostBuf = new byte[64];
    private readonly byte[] _eyeBuf = new byte[64];
    private readonly byte[] _ctrlBuf = new byte[112];
    private readonly byte[] _statusBuf = new byte[StatusRecordSize];
    private readonly object _batteryLock = new();
    private VrBatterySnapshot _stagedBattery = new(255, false, 255, false, 255, false);
    private ulong _stagedBatteryId;
    private ulong _writtenBatteryId;
    private byte _stagedHapticsPct = 100;
    private bool _hasStagedHaptics;
    private ulong _stagedHapticsSeq;
    private ulong _writtenHapticsSeq;
    private bool _supportsStatusRecord;

    /// <summary>Stages headset and controller battery levels for the next seqlock write.</summary>
    public void SetBattery(in VrBatterySnapshot battery)
    {
        lock (_batteryLock)
        {
            _stagedBattery = battery;
            _stagedBatteryId++;
        }
    }

    /// <summary>Stages controller haptics strength percent (0..200) for the next seqlock write.</summary>
    public void SetHapticsStrength(int strengthPercent)
    {
        var clamped = (byte)Math.Clamp(strengthPercent, 0, 200);
        lock (_batteryLock)
        {
            if (_hasStagedHaptics && _stagedHapticsPct == clamped)
                return;
            _stagedHapticsPct = clamped;
            _hasStagedHaptics = true;
            _stagedHapticsSeq++;
        }
    }

    /// <summary>Poses handed to the driver.</summary>
    public long Published { get; private set; }

    /// <summary>Poses dropped because the driver's slot was not available.</summary>
    public long Dropped { get; private set; }

    /// <summary>True once the driver's slot has been opened.</summary>
    public bool IsConnected => _view is not null;

    /// <summary>Polls one controller haptic slot written by the SteamVR driver.</summary>
    public bool TryPollHapticPulse(int hand, ref uint lastSeq, out float durationSec, out float frequencyHz, out float amplitude)
    {
        durationSec = 0f;
        frequencyHz = 0f;
        amplitude = 0f;
        if (_disposed || (hand != 0 && hand != 1)) return false;
        if (_view is null && !TryAttach()) return false;
        var v = _view!;
        int baseOff = HapticRecordOffset + hand * HapticSlotSize;
        uint seq = v.ReadUInt32(baseOff);
        if (seq == 0 || seq == lastSeq) return false;
        durationSec = v.ReadSingle(baseOff + 4);
        frequencyHz = v.ReadSingle(baseOff + 8);
        amplitude = v.ReadSingle(baseOff + 12);
        Thread.MemoryBarrier();
        uint seqAfter = v.ReadUInt32(baseOff);
        if (seqAfter != seq) return false;
        lastSeq = seq;
        return amplitude > 0f && durationSec > 0f;
    }

    /// <summary>
    /// Writes one pose. Returns false when the driver is not running; the caller need not
    /// react, because the next sample supersedes this one.
    /// </summary>
    public bool Publish(
        ulong poseId, long deviceTimeUs,
        float posX, float posY, float posZ,
        float rotX, float rotY, float rotZ, float rotW,
        float linX, float linY, float linZ,
        float angX, float angY, float angZ,
        float fovLeft, float fovRight, float fovUp, float fovDown,
        bool velocityValid, bool fovValid,
                float fov2Left = 0f, float fov2Right = 0f, float fov2Up = 0f, float fov2Down = 0f,
                float eyeLeftX = 0f, float eyeLeftY = 0f, float eyeLeftZ = 0f,
                float eyeRightX = 0f, float eyeRightY = 0f, float eyeRightZ = 0f,
                bool eyesValid = false,
                float eyeLeftRotX = 0f, float eyeLeftRotY = 0f, float eyeLeftRotZ = 0f, float eyeLeftRotW = 1f,
                float eyeRightRotX = 0f, float eyeRightRotY = 0f, float eyeRightRotZ = 0f, float eyeRightRotW = 1f,
        float refreshHz = 0f,
        float phaseErrMs = 0f,
        uint phaseSeq = 0,
        bool debugLog = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_view is null && !TryAttach())
        {
            Dropped++;
            return false;
        }

        var view = _view!;
        var flags = 0u;
        if (velocityValid) flags |= FlagVelocityValid;
        if (fovValid) flags |= FlagFovValid;
        if (debugLog) flags |= FlagDebugLog;

        var pre = _headPreBuf.AsSpan();
        BinaryPrimitives.WriteUInt64LittleEndian(pre.Slice(OffsetId - 8, 8), poseId);
        BinaryPrimitives.WriteInt64LittleEndian(pre.Slice(OffsetDeviceTimeUs - 8, 8), deviceTimeUs);
        BinaryPrimitives.WriteSingleLittleEndian(pre.Slice(OffsetPosition - 8, 4), posX);
        BinaryPrimitives.WriteSingleLittleEndian(pre.Slice(OffsetPosition + 4 - 8, 4), posY);
        BinaryPrimitives.WriteSingleLittleEndian(pre.Slice(OffsetPosition + 8 - 8, 4), posZ);
        BinaryPrimitives.WriteSingleLittleEndian(pre.Slice(OffsetOrientation - 8, 4), rotX);
        BinaryPrimitives.WriteSingleLittleEndian(pre.Slice(OffsetOrientation + 4 - 8, 4), rotY);
        BinaryPrimitives.WriteSingleLittleEndian(pre.Slice(OffsetOrientation + 8 - 8, 4), rotZ);
        BinaryPrimitives.WriteSingleLittleEndian(pre.Slice(OffsetOrientation + 12 - 8, 4), rotW);
        BinaryPrimitives.WriteUInt32LittleEndian(pre.Slice(OffsetFlags - 8, 4), flags);

        var post = _headPostBuf.AsSpan();
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetLinearVelocity - 64, 4), linX);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetLinearVelocity + 4 - 64, 4), linY);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetLinearVelocity + 8 - 64, 4), linZ);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetAngularVelocity - 64, 4), angX);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetAngularVelocity + 4 - 64, 4), angY);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetAngularVelocity + 8 - 64, 4), angZ);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetFov - 64, 4), fovLeft);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetFov + 4 - 64, 4), fovRight);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetFov + 8 - 64, 4), fovUp);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetFov + 12 - 64, 4), fovDown);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetFov2 - 64, 4), fov2Left);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetFov2 + 4 - 64, 4), fov2Right);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetFov2 + 8 - 64, 4), fov2Up);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetFov2 + 12 - 64, 4), fov2Down);
        BinaryPrimitives.WriteSingleLittleEndian(post.Slice(OffsetPhaseErrMs - 64, 4), phaseErrMs);
        BinaryPrimitives.WriteUInt32LittleEndian(post.Slice(OffsetPhaseSeq - 64, 4), phaseSeq);

        var eye = _eyeBuf.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(eye.Slice(EyeFlags, 4), eyesValid ? EyeValid : 0u);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeLeftPos, 4), eyeLeftX);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeLeftPos + 4, 4), eyeLeftY);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeLeftPos + 8, 4), eyeLeftZ);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeRightPos, 4), eyeRightX);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeRightPos + 4, 4), eyeRightY);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeRightPos + 8, 4), eyeRightZ);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeLeftRot, 4), eyeLeftRotX);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeLeftRot + 4, 4), eyeLeftRotY);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeLeftRot + 8, 4), eyeLeftRotZ);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeLeftRot + 12, 4), eyeLeftRotW);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeRightRot, 4), eyeRightRotX);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeRightRot + 4, 4), eyeRightRotY);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeRightRot + 8, 4), eyeRightRotZ);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeRightRot + 12, 4), eyeRightRotW);
        BinaryPrimitives.WriteSingleLittleEndian(eye.Slice(EyeRefreshHz, 4), refreshHz);

        bool writeStatus = false;
        if (_supportsStatusRecord)
        {
            VrBatterySnapshot bat;
            ulong batId;
            byte hapticsPct;
            bool hasHaptics;
            ulong hapticsSeq;
            lock (_batteryLock)
            {
                bat = _stagedBattery;
                batId = _stagedBatteryId;
                hapticsPct = _stagedHapticsPct;
                hasHaptics = _hasStagedHaptics;
                hapticsSeq = _stagedHapticsSeq;
            }
            if (batId != _writtenBatteryId || hapticsSeq != _writtenHapticsSeq)
            {
                var sbuf = _statusBuf.AsSpan();
                sbuf.Clear();
                uint sflags = 0;
                if (bat.HeadsetPercent <= 100) sflags |= StatusFlagHmdValid;
                if (bat.HeadsetCharging) sflags |= StatusFlagHmdCharging;
                if (bat.LeftPercent <= 100) sflags |= StatusFlagLeftValid;
                if (bat.LeftCharging) sflags |= StatusFlagLeftCharging;
                if (bat.RightPercent <= 100) sflags |= StatusFlagRightValid;
                if (bat.RightCharging) sflags |= StatusFlagRightCharging;
                if (hasHaptics) sflags |= StatusFlagHapticsValid;
                BinaryPrimitives.WriteUInt32LittleEndian(sbuf.Slice(StatusFlags, 4), sflags);
                sbuf[StatusHmdPct] = bat.HeadsetPercent;
                sbuf[StatusLeftPct] = bat.LeftPercent;
                sbuf[StatusRightPct] = bat.RightPercent;
                sbuf[StatusHapticsPct] = hapticsPct;
                BinaryPrimitives.WriteUInt64LittleEndian(sbuf.Slice(StatusBatteryId, 8), batId);
                _writtenBatteryId = batId;
                _writtenHapticsSeq = hapticsSeq;
                writeStatus = true;
            }
        }

        // Odd before touching fields, even after. The driver retries a torn read.
        view.Write(OffsetSequence, _sequence + 1);
        Interlocked.MemoryBarrier();
        view.WriteArray(OffsetId, _headPreBuf, 0, _headPreBuf.Length);
        view.WriteArray(OffsetLinearVelocity, _headPostBuf, 0, _headPostBuf.Length);
        view.WriteArray(EyeRecordOffset, _eyeBuf, 0, _eyeBuf.Length);
        if (writeStatus)
            view.WriteArray(StatusRecordOffset, _statusBuf, 0, _statusBuf.Length);

        Interlocked.MemoryBarrier();
        _sequence += 2;
        view.Write(OffsetSequence, _sequence);
        try { _readyEvent?.Set(); } catch (ObjectDisposedException) { }
        Published++;
        return true;
    }

    /// <summary>One controller's state as written to the driver.</summary>
    public readonly record struct ControllerRecord(
        ulong PoseId, bool Active, uint Buttons,
        float GripPosX, float GripPosY, float GripPosZ,
        float GripRotX, float GripRotY, float GripRotZ, float GripRotW,
        float AimPosX, float AimPosY, float AimPosZ,
        float AimRotX, float AimRotY, float AimRotZ, float AimRotW,
        float LinX, float LinY, float LinZ,
        float AngX, float AngY, float AngZ,
        float Trigger, float Grip, float StickX, float StickY);

    bool IVrPosePublisher.PublishController(bool right, in VrControllerRecord c) =>
        PublishController(right, new ControllerRecord(
            c.PoseId, c.Active, c.Buttons,
            c.GripPosX, c.GripPosY, c.GripPosZ,
            c.GripRotX, c.GripRotY, c.GripRotZ, c.GripRotW,
            c.AimPosX, c.AimPosY, c.AimPosZ,
            c.AimRotX, c.AimRotY, c.AimRotZ, c.AimRotW,
            c.LinX, c.LinY, c.LinZ,
            c.AngX, c.AngY, c.AngZ,
            c.Trigger, c.Grip, c.StickX, c.StickY));

    /// <summary>
    /// Writes one controller record. <paramref name="right"/> selects the slot; the two are
    /// fixed so the driver can read either hand without parsing a count.
    /// </summary>
    /// <remarks>
    /// Written under the same seqlock as the head: the driver must never see a half-updated
    /// controller any more than a half-updated head pose.
    /// </remarks>
    public bool PublishController(bool right, in ControllerRecord c)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_view is null && !TryAttach()) return false;

        var view = _view!;
        var basis = HeadSize + (right ? ControllerSize : 0);

        var buf = _ctrlBuf.AsSpan();
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(CtrlId, 8), c.PoseId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(CtrlFlags, 4), c.Active ? (CtrlActive | CtrlAimValid) : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(CtrlButtons, 4), c.Buttons);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlGripPos, 4), c.GripPosX);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlGripPos + 4, 4), c.GripPosY);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlGripPos + 8, 4), c.GripPosZ);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlGripRot, 4), c.GripRotX);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlGripRot + 4, 4), c.GripRotY);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlGripRot + 8, 4), c.GripRotZ);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlGripRot + 12, 4), c.GripRotW);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlAimPos, 4), c.AimPosX);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlAimPos + 4, 4), c.AimPosY);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlAimPos + 8, 4), c.AimPosZ);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlAimRot, 4), c.AimRotX);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlAimRot + 4, 4), c.AimRotY);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlAimRot + 8, 4), c.AimRotZ);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlAimRot + 12, 4), c.AimRotW);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlLinear, 4), c.LinX);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlLinear + 4, 4), c.LinY);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlLinear + 8, 4), c.LinZ);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlAngular, 4), c.AngX);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlAngular + 4, 4), c.AngY);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlAngular + 8, 4), c.AngZ);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlTrigger, 4), c.Trigger);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlGrip, 4), c.Grip);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlStickX, 4), c.StickX);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(CtrlStickY, 4), c.StickY);

        view.Write(OffsetSequence, _sequence + 1);
        view.WriteArray(basis, _ctrlBuf, 0, _ctrlBuf.Length);
        _sequence += 2;
        view.Write(OffsetSequence, _sequence);
        return true;
    }

    /// <summary>
    /// Attaches to the driver's slot. The driver owns its creation: creating it here would
    /// let a streamer running without SteamVR publish into a slot nobody reads, and would
    /// hide the "driver not installed" state.
    /// </summary>
    private bool TryAttach()
    {
        bool supportsStatus = true;
        if (!VrSharedMemory.TryOpenExisting(ChannelName, ChannelSize, writable: true,
                out var mapping, out var view, out _) || mapping is null || view is null)
        {
            // Fall back to v7 size so an older SteamVR driver still receives poses cleanly.
            supportsStatus = false;
            if (!VrSharedMemory.TryOpenExisting(ChannelName, V7ChannelSize, writable: true,
                    out mapping, out view, out _) || mapping is null || view is null)
            {
                return false;
            }
        }

        var magic = view.ReadUInt32(0);
        var mappedVersion = view.ReadUInt32(4);
        if (magic != Magic || mappedVersion < MinVersion)
        {
            view.Dispose();
            mapping.Dispose();
            if (!_warned)
            {
                _warned = true;
                Console.Error.WriteLine($"  pose channel exists but its header is wrong (v{mappedVersion}); not publishing poses");
            }
            return false;
        }

        _supportsStatusRecord = supportsStatus && mappedVersion >= Version;
        if (!_supportsStatusRecord && !_warned)
        {
            _warned = true;
            Console.WriteLine($"  pose        connected to SteamVR driver v{mappedVersion} (battery status requires v{Version})");
        }
        _mapping = mapping;
        _view = view;
        _readyEvent = VrSharedMemory.VrWakeSignal.TryOpen(ReadyEventName);
        // Continue from whatever the driver last saw rather than restarting at 0, which
        // would look like a stale sequence to a reader that kept its old value.
        _sequence = view.ReadUInt64(OffsetSequence) & ~1UL;
        _writtenBatteryId = 0;
        Console.WriteLine("  pose        publishing to the SteamVR driver");
        return true;
    }

    /// <summary>
    /// Writes a final seqlock frame with PoseFlagDisconnected and inactive controllers,
    /// then signals PoseReady so the SteamVR driver immediately marks devices disconnected.
    /// </summary>
    public void PublishDisconnected()
    {
        if (_disposed || _view is null) return;
        _sequence += 1;
        _view.Write(OffsetSequence, _sequence);
        Thread.MemoryBarrier();
        _view.Write(OffsetFlags, PoseFlagDisconnected);
        _view.Write(HeadSize + CtrlFlags, 0u);
        _view.Write(HeadSize + ControllerSize + CtrlFlags, 0u);
        Thread.MemoryBarrier();
        _sequence += 1;
        _view.Write(OffsetSequence, _sequence);
        _readyEvent?.Set();
    }

    public void Dispose()
    {
        if (_disposed) return;
        PublishDisconnected();
        _disposed = true;
        _readyEvent?.Dispose();
        _readyEvent = null;
        _view?.Dispose();
        _view = null;
        _mapping?.Dispose();
        _mapping = null;
    }
}