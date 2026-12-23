namespace PyrolinkVR.Platform;

/// <summary>One controller's state as written to the driver.</summary>
/// <remarks>
/// Top-level rather than nested inside <see cref="VrPosePublisher"/> so the encode pipeline can
/// name it on a platform where the publisher itself does not exist.
/// </remarks>
public readonly record struct VrControllerRecord(
    ulong PoseId, bool Active, uint Buttons,
    float GripPosX, float GripPosY, float GripPosZ,
    float GripRotX, float GripRotY, float GripRotZ, float GripRotW,
    float AimPosX, float AimPosY, float AimPosZ,
    float AimRotX, float AimRotY, float AimRotZ, float AimRotW,
    float LinX, float LinY, float LinZ,
    float AngX, float AngY, float AngZ,
    float Trigger, float Grip, float StickX, float StickY);

/// <summary>
/// The tracking uplink to the SteamVR driver: head pose, controllers, and haptics.
/// </summary>
/// <remarks>
/// <para>
/// Exists so the encode pipeline can hold a publisher without naming a Windows-only type. The
/// concrete <see cref="VrPosePublisher"/> is a named shared-memory channel, which has no
/// non-Windows equivalent, so on Linux the field is simply null and every call site already
/// treats "no publisher" as "not in VR mode".
/// </para>
/// <para>
/// Every member is a no-op-safe write: a pose is worthless once a newer one exists, so a
/// dropped write is never an error.
/// </para>
/// </remarks>
public interface IVrPosePublisher : IDisposable
{
    /// <summary>True once the driver has created the channel and a write can land.</summary>
    bool IsConnected { get; }

    /// <summary>Poses written since construction.</summary>
    long Published { get; }

    /// <summary>Poses dropped because the driver was not running.</summary>
    long Dropped { get; }

    /// <summary>
    /// Writes one pose. Returns false when the driver is not running; the caller need not
    /// react, because the next sample supersedes this one.
    /// </summary>
    bool Publish(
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
        bool debugLog = false);

    /// <summary>
    /// Writes one controller record. <paramref name="right"/> selects the slot; the two are
    /// fixed so the driver can read either hand without parsing a count.
    /// </summary>
    bool PublishController(bool right, in VrControllerRecord c);

    /// <summary>
    /// Reads a haptic pulse the driver queued for <paramref name="hand"/>, if it is newer than
    /// <paramref name="lastSeq"/>.
    /// </summary>
    bool TryPollHapticPulse(int hand, ref uint lastSeq, out float durationSec, out float frequencyHz, out float amplitude);

    /// <summary>
    /// Stages headset and controller battery levels to be written atomically inside the next
    /// <see cref="Publish"/> seqlock section (pose channel v8+).
    /// </summary>
    void SetBattery(in VrBatterySnapshot battery) { }

    /// <summary>
    /// Stages controller haptics strength percent (0..200, 100 = default) for external
    /// Lighthouse controllers, written atomically inside the next <see cref="Publish"/>
    /// seqlock section (pose channel v8+).
    /// </summary>
    void SetHapticsStrength(int strengthPercent) { }
}

/// <summary>
/// Headset and controller battery snapshot (0..100, or 255 = unknown).
/// </summary>
public readonly record struct VrBatterySnapshot(
    byte HeadsetPercent,
    bool HeadsetCharging,
    byte LeftPercent = 255,
    bool LeftCharging = false,
    byte RightPercent = 255,
    bool RightCharging = false);

/// <summary>
/// The face/eye uplink to the PC OpenXR API layer and third-party consumers.
/// </summary>
/// <remarks>
/// Same reason as <see cref="IVrPosePublisher"/>: the channel is a Windows named mapping, so the
/// pipeline holds this interface and gets null elsewhere.
/// </remarks>
public interface IVrFaceEyePublisher : IDisposable
{
    /// <summary>Packets published since construction.</summary>
    long Published { get; }

    /// <summary>Publishes a complete 360-byte face/eye wire packet.</summary>
    void PublishRawWirePacket(ReadOnlySpan<byte> wirePacket360);

    /// <summary>
    /// Publishes combined eye gaze only, for headsets without face or social-eye extensions.
    /// </summary>
    void PublishGazeOnly(ulong poseId, float qx, float qy, float qz, float qw);
}

/// <summary>
/// Publishes headset 26-joint hand &amp; finger tracking packets (<c>'PLHT'</c>) to
/// <c>Local\PyrolinkVR.HandTracking</c> for the PC OpenXR layer and SteamVR driver.
/// </summary>
public interface IVrHandTrackingPublisher : IDisposable
{
    /// <summary>Packets published since construction.</summary>
    long Published { get; }

    /// <summary>Updates the host-requested hand tracking mode (0=Off, 1=ControllerFingers, 2=HandsAndControllers).</summary>
    void SetMode(byte mode);

    /// <summary>Publishes a complete <c>'PLHT'</c> wire packet.</summary>
    void PublishPacket(ReadOnlySpan<byte> plhtPacket);

    /// <summary>Updates the SteamVR void hand color preset.</summary>
    void SetVoidHandColor(VoidHandColor color) { }
}

/// <summary>
/// Creates the tracking publishers, or null where the platform has no driver to publish to.
/// </summary>
/// <remarks>
/// A factory rather than a direct <c>new</c> so the encode pipeline never has to name a
/// Windows-only type just to decide whether to construct one.
/// </remarks>
public static class VrPublisherFactory
{
    /// <summary>Creates the pose publisher, or null when the platform has no SteamVR driver.</summary>
    public static IVrPosePublisher? CreatePose() =>
        (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) ? new VrPosePublisher() : null;

    /// <summary>Creates the face/eye publisher, or null when the platform has no OpenXR layer.</summary>
    public static IVrFaceEyePublisher? CreateFaceEye() =>
        (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) ? new VrFaceEyePublisher() : null;

    /// <summary>Creates the hand-tracking publisher, or null when the platform has no VR bridge.</summary>
    public static IVrHandTrackingPublisher? CreateHandTracking() =>
        (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) ? new VrHandTrackingPublisher() : null;
}
