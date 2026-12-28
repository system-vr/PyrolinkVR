namespace PyrolinkVR.Platform;

/// <summary>
/// What the encode pipeline needs to know about a VR frame beyond its pixels.
/// </summary>
/// <remarks>
/// <para>
/// The pipeline used to reach into <see cref="VrFrameCapture"/> with <c>is</c> patterns for each
/// of these, which meant every one of them was a Windows-only member access in shared code. They
/// are grouped here because they are all read at the same point in the frame loop and all answer
/// the same question: what did the driver tell us about the frame we just took?
/// </para>
/// <para>
/// A desktop capture has no driver, so it reports <see cref="IsVr"/> false and the pipeline skips
/// the whole block. That is the same behaviour as before, expressed without naming the type.
/// </para>
/// </remarks>
public interface IVrFrameTelemetry
{
    /// <summary>True when frames come from the SteamVR driver rather than the desktop.</summary>
    bool IsVr { get; }

    /// <summary>The head pose the newest frame was rendered for, or 0 when unknown.</summary>
    ulong LastPoseId { get; }

    /// <summary>When SteamVR submitted the eyes for the last frame, on the PC's steady clock (µs).</summary>
    ulong LastSubmitTimeUs { get; }

    /// <summary>When the driver finished publishing the last frame, same clock (µs).</summary>
    ulong LastRenderTimeUs { get; }

    /// <summary>True when the driver reported actual SteamVR game/compositor GPU render timing.</summary>
    bool LastHasGameGpuMs { get; }

    /// <summary>SteamVR-reported GPU render duration (ms) for the last frame.</summary>
    double LastGameGpuMs { get; }

    /// <summary>True when the driver published a zero-copy D3D11 shared texture slot.</summary>
    bool LastIsZeroCopy { get; }

    /// <summary>Which zero-copy target slot holds the last frame when <see cref="LastIsZeroCopy"/> is true.</summary>
    int LastZeroCopySlot { get; }

    /// <summary>Shared D3D11 fence value to wait on before encoding the zero-copy slot, or 0.</summary>
    ulong LastFenceValue { get; }

    /// <summary>True when the driver verified this frame is a deterministic single-layer compositor re-publish of the previous eye textures, bounds, and pose.</summary>
    bool LastIsDuplicate => false;

    /// <summary>True when SteamVR reported clean full-rate presents (no reprojection/mispresents/drops).</summary>
    bool LastIsFullRatePresents => false;

    /// <summary>Active Layer-0 game eye width submitted to the driver (0 = unknown / compositor-only).</summary>
    int LastActiveGameEyeWidth => 0;

    /// <summary>Active Layer-0 game eye height submitted to the driver (0 = unknown / compositor-only).</summary>
    int LastActiveGameEyeHeight => 0;

    /// <summary>
    /// 8-byte Win32 DXGI AdapterLuid of the GPU owning the driver's zero-copy D3D11 textures,
    /// or null when unknown / non-Windows.
    /// </summary>
    byte[]? AdapterLuid => null;

    /// <summary>
    /// Shared Linux OPAQUE_FD timeline semaphore descriptor for GPU-to-GPU VR sync, or -1 when unavailable.
    /// </summary>
    int LinuxSemaphoreFd => -1;

    /// <summary>
    /// On Linux, negotiates zero-copy OPAQUE_FD target handoff with the SteamVR driver when GPU encoding is enabled.
    /// </summary>
    bool TryEnableLinuxZeroCopy(bool enabled) => false;

    /// <summary>Frames the driver published that this capture never read.</summary>
    long SkippedFrames { get; }
}

/// <summary>
/// The zero-copy handoff names, or empty where the platform has no shared D3D11 textures.
/// </summary>
/// <remarks>
/// Separate from <see cref="IVrFrameTelemetry"/> because these are constants the pipeline needs
/// before it has a capture at all, and because a Linux build must be able to ask for them without
/// touching a Windows-only type.
/// </remarks>
public static class VrZeroCopy
{
    /// <summary>Named fence the driver signals after writing a zero-copy slot.</summary>
    public const string FenceHandleName = @"Local\PyrolinkVR.Fence";

    /// <summary>Named shared textures, one per zero-copy slot.</summary>
    public static readonly string[] TargetHandleNames =
    [
        @"Local\PyrolinkVR.Target0",
        @"Local\PyrolinkVR.Target1",
        @"Local\PyrolinkVR.Target2",
    ];
}
