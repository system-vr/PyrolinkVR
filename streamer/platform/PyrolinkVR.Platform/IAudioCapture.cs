namespace PyrolinkVR.Platform;

public enum AudioOutputMode
{
    HeadsetAndPc = 0, // Default: mirror audio to both headset and PC speakers
    HeadsetOnly = 1,  // Stream to headset, mute PC speakers while streaming
    PcOnly = 2,       // Do not stream audio to headset; PC speakers only (mic stays independent)
}

public static class AudioOutputModeCodec
{
    public static string ToToken(AudioOutputMode mode) => mode switch
    {
        AudioOutputMode.HeadsetOnly => "headset",
        AudioOutputMode.PcOnly => "pc",
        _ => "both",
    };

    public static AudioOutputMode Parse(string? token) => token?.Trim().ToLowerInvariant() switch
    {
        "headset" or "headset_only" or "headsetonly" => AudioOutputMode.HeadsetOnly,
        "pc" or "pc_only" or "pconly" or "none" or "disabled" => AudioOutputMode.PcOnly,
        _ => AudioOutputMode.HeadsetAndPc,
    };
}

/// <summary>
/// The wire format every audio backend produces and consumes.
/// </summary>
/// <remarks>
/// Fixed rather than negotiated: the headset client decodes one format, and a backend that
/// cannot produce it resamples internally. Keeping the constants here means the WASAPI and
/// PipeWire paths cannot drift apart, and the packet header writer has one definition to
/// agree with.
/// </remarks>
public static class AudioFormat
{
    /// <summary>Sample rate of the stream, in Hz.</summary>
    public const int SampleRate = 48000;

    /// <summary>Channels in a captured (desktop playback) chunk.</summary>
    public const int CaptureChannels = 2;

    /// <summary>Channels in a rendered (headset microphone) chunk.</summary>
    public const int RenderChannels = 1;

    /// <summary>Bits per sample. Signed little-endian throughout.</summary>
    public const int BitsPerSample = 16;

    /// <summary>Bytes in one captured frame: both channels.</summary>
    public const int CaptureBlockAlign = CaptureChannels * (BitsPerSample / 8);

    /// <summary>Bytes in one rendered frame: the single microphone channel.</summary>
    public const int RenderBlockAlign = RenderChannels * (BitsPerSample / 8);

    /// <summary>
    /// Bytes of header in front of the PCM payload of a captured chunk.
    /// </summary>
    /// <remarks>
    /// The header carries the sample rate, channel count and flags so the client can
    /// reject a stream it cannot decode instead of playing noise.
    /// </remarks>
    public const int HeaderSize = 8;

    /// <summary>
    /// Writes the chunk header into <paramref name="destination"/> and returns its length.
    /// </summary>
    /// <remarks>
    /// Shared by every capture backend so the bytes on the wire are identical regardless of
    /// which OS produced them. Returns 0 when the destination is too small, which lets a
    /// caller treat a short buffer as "drop this chunk" rather than throwing on the audio
    /// thread.
    /// </remarks>
    public static int WriteHeader(
        Span<byte> destination,
        int sampleRate = SampleRate,
        ushort channels = CaptureChannels,
        ushort flags = 0)
    {
        if (destination.Length < HeaderSize) return 0;

        // Little-endian by construction rather than by BitConverter, so the wire format does
        // not depend on the host's endianness.
        destination[0] = (byte)(sampleRate & 0xFF);
        destination[1] = (byte)((sampleRate >> 8) & 0xFF);
        destination[2] = (byte)((sampleRate >> 16) & 0xFF);
        destination[3] = (byte)((sampleRate >> 24) & 0xFF);
        destination[4] = (byte)(channels & 0xFF);
        destination[5] = (byte)((channels >> 8) & 0xFF);
        destination[6] = (byte)(flags & 0xFF);
        destination[7] = (byte)((flags >> 8) & 0xFF);
        return HeaderSize;
    }
}

/// <summary>
/// Captures what the desktop is playing, as PCM16 chunks in <see cref="AudioFormat"/>.
/// </summary>
/// <remarks>
/// <para>
/// The callback fires on a backend-owned thread, so an implementation must not assume it can
/// touch UI state or the encode loop's fields without synchronisation. The span is only valid
/// for the duration of the call: a consumer that needs to keep the bytes must copy them.
/// </para>
/// <para>
/// This exists so <c>BringUpStreamer</c> can hold a capture without naming a Windows-only
/// type. Before it, the field was <c>WasapiLoopbackCapture?</c> and the Linux build could not
/// compile the pipeline at all.
/// </para>
/// </remarks>
public interface IAudioCapture : IDisposable
{
    /// <summary>A short description of the active source, for the status line.</summary>
    string Description { get; }
}

/// <summary>
/// Plays PCM16 chunks from the headset into a local output device.
/// </summary>
/// <remarks>
/// The mirror image of <see cref="IAudioCapture"/>: the headset's microphone arrives as
/// packets and has to reach whatever the user selected as a recording target. Push is
/// non-blocking and drops on overflow, because a stalled microphone must never stall video.
/// </remarks>
public interface IAudioRenderer : IDisposable
{
    /// <summary>A short description of the active target, for the status line.</summary>
    string Description { get; }

    /// <summary>
    /// Queues one packet. Silently drops it when the backend's buffer is full.
    /// </summary>
    void PushPacket(ReadOnlySpan<byte> audioPacket);

    /// <summary>
    /// Queues one sequence-numbered audio packet for jitter buffering, deduplication, and PLC.
    /// </summary>
    void PushPacket(uint sequence, ReadOnlySpan<byte> audioPacket) => PushPacket(audioPacket);

    /// <summary>Sets linear microphone gain in decibels (-12 dB to +24 dB).</summary>
    void SetGainDb(float gainDb) { }

    /// <summary>Clears buffered jitter state and resyncs sequence tracking (e.g. on headset reconnect).</summary>
    void Reset() { }

    /// <summary>Returns live microphone uplink statistics and smoothed peak level.</summary>
    MicAudioStats GetStats() => new(0, 0, 0, 0, -96.0f);
}
