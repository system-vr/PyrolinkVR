using System.Runtime.Versioning;

namespace PyrolinkVR.Platform;

/// <summary>
/// Chooses the audio backends for the current platform.
/// </summary>
/// <remarks>
/// <para>
/// Every method returns null with a reason rather than throwing, because audio is optional:
/// a session with no audio is still a working session, and the caller's job is to print the
/// reason and carry on. That contract is what lets the Linux build compile the pipeline
/// without a single <c>OperatingSystem.IsWindows()</c> check in the encode loop.
/// </para>
/// <para>
/// The Windows backend is WASAPI loopback, which taps the render endpoint without a virtual
/// cable. The Linux backend is PipeWire, which has the same property through its monitor
/// sources.
/// </para>
/// </remarks>
public static class AudioBackendFactory
{
    /// <summary>
    /// Starts capturing desktop playback.
    /// </summary>
    /// <param name="onChunk">Receives each PCM16 chunk, header included.</param>
    /// <param name="reason">Why capture is unavailable, when it is.</param>
    /// <param name="deviceId">A backend-specific device identifier, or null for the default.</param>
    public static IAudioCapture? TryStartCapture(
        Action<ReadOnlySpan<byte>> onChunk,
        out string? reason,
        string? deviceId = null,
        AudioOutputMode mode = AudioOutputMode.HeadsetAndPc)
    {
        ArgumentNullException.ThrowIfNull(onChunk);

        if (mode == AudioOutputMode.PcOnly)
        {
            reason = "audio output mode is PC Only";
            return null;
        }

        if (OperatingSystem.IsWindows())
            return WasapiLoopbackCapture.TryStart(
                onChunk, out reason, deviceId,
                useProcessLoopback: mode == AudioOutputMode.HeadsetOnly);

        if (OperatingSystem.IsLinux())
        {
            if (mode == AudioOutputMode.HeadsetOnly)
                Console.WriteLine("  audio       Headset Only sink mute is not yet supported on Linux; streaming to headset + PC");
            return PipeWireAudioCapture.TryStart(onChunk, out reason, deviceId);
        }

        reason = $"desktop audio capture is not implemented on {PlatformName()}";
        return null;
    }

    /// <summary>
    /// Starts playing the headset microphone into a local output device.
    /// </summary>
    /// <param name="deviceId">A backend-specific device identifier, or null for the default.</param>
    /// <param name="reason">Why playback is unavailable, when it is.</param>
    public static IAudioRenderer? TryStartRenderer(out string? reason, string? deviceId = null)
    {
        if (OperatingSystem.IsWindows())
            return WasapiAudioRenderer.TryStart(deviceId, out reason);

        if (OperatingSystem.IsLinux())
            return PipeWireAudioRenderer.TryStart(out reason, deviceId);

        reason = $"microphone playback is not implemented on {PlatformName()}";
        return null;
    }

    /// <summary>
    /// Lists the selectable output devices, for the CLI's device picker.
    /// </summary>
    /// <remarks>
    /// Returns an empty list rather than null so a caller can print "no devices" without a
    /// null check, and so the Windows and Linux paths have the same shape.
    /// </remarks>
    public static IReadOnlyList<AudioEndpointInfo> ListOutputDevices()
    {
        if (OperatingSystem.IsWindows())
            return WasapiAudioDevices.EnumerateRenderEndpoints();

        if (OperatingSystem.IsLinux())
            return PipeWireAudioDevices.ListSinks();

        return [];
    }

    private static string PlatformName() =>
        OperatingSystem.IsMacOS() ? "macOS" : "this platform";
}
