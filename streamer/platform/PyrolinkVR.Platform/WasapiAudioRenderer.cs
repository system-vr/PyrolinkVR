using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>
/// Renders incoming headset microphone PCM16 packets onto a selected Windows WASAPI render endpoint
/// (for example a virtual microphone loopback device such as Steam Streaming Microphone or VB-Audio Cable).
/// </summary>
public sealed unsafe class WasapiAudioRenderer : IAudioRenderer
{
    public const int SampleRate = AudioFormat.SampleRate;
    public const ushort Channels = AudioFormat.RenderChannels;
    public const ushort BitsPerSample = AudioFormat.BitsPerSample;
    public const ushort BlockAlign = AudioFormat.RenderBlockAlign;

    private const uint CLSCTX_ALL = 0x17;
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    private const long WasapiBufferHns = 1_000_000; // 100 ms shared-mode buffer

    private readonly string? _deviceId;
    private readonly MicJitterBuffer _jitter = new();
    private readonly Thread _thread;
    private volatile bool _stop;
    private bool _disposed;

    private WasapiAudioRenderer(string? deviceId)
    {
        _deviceId = deviceId;
        _thread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "PyrolinkVR.WasapiMicRenderer",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    public static WasapiAudioRenderer? TryStart(string? deviceId, out string? reason)    {
        reason = null;
        if (!OperatingSystem.IsWindows())
        {
            reason = "WASAPI audio render requires Windows";
            return null;
        }
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            reason = "no target microphone endpoint selected";
            return null;
        }

        var initHr = CoInitializeEx(nint.Zero, 0);
        var didInit = initHr >= 0;
        if (initHr != 0 && initHr != 1 && initHr != RPC_E_CHANGED_MODE)
        {
            reason = $"CoInitializeEx failed (0x{initHr:X8})";
            return null;
        }
        try
        {
            var probe = OpenRenderObjects(_deviceIdNullSafe(deviceId), out reason, out _);
            if (probe.RenderClient == nint.Zero)
                return null;
            ReleaseCom(probe.RenderClient);
            ReleaseCom(probe.AudioClient);
            ReleaseCom(probe.Device);
            ReleaseCom(probe.Enumerator);
            return new WasapiAudioRenderer(deviceId);
        }
        finally
        {
            if (didInit) CoUninitialize();
        }
    }

    private static string? _deviceIdNullSafe(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>Enqueues one Channel::Audio packet ([sampleRate u32, channels u16, flags u16, pcm16...]).</summary>
    public void PushPacket(ReadOnlySpan<byte> audioPacket)
    {
        if (_disposed) return;
        _jitter.PushPacket(audioPacket);
    }

    public void PushPacket(uint sequence, ReadOnlySpan<byte> audioPacket)
    {
        if (_disposed) return;
        _jitter.PushPacket(sequence, audioPacket);
    }

    public void SetGainDb(float gainDb) => _jitter.SetGainDb(gainDb);

    public void Reset() => _jitter.Reset();

    public MicAudioStats GetStats() => _jitter.GetStats();

    private void RenderLoop()
    {
        var initHr = CoInitializeEx(nint.Zero, 0);
        var didInit = initHr >= 0;
        using var mmcss = MmcssScope.Enter("Pro Audio");
        var processed = new short[MicJitterBuffer.ChunkFrames];
        try
        {
            while (!_stop)
            {
                var obj = OpenRenderObjects(_deviceId, out _, out var bufferFrames);
                if (obj.RenderClient == nint.Zero)
                {
                    Thread.Sleep(250);
                    continue;
                }

                try
                {
                    if (StartClient(obj.AudioClient) < 0)
                    {
                        Thread.Sleep(250);
                        continue;
                    }

                    while (!_stop)
                    {
                        if (GetCurrentPadding(obj.AudioClient, out var padding) < 0) break;
                        var avail = bufferFrames > padding ? bufferFrames - padding : 0u;
                        if (avail < MicJitterBuffer.ChunkFrames)
                        {
                            // Never dequeue or drop packets when WASAPI is full; wait 1 ms for room.
                            Thread.Sleep(1);
                            continue;
                        }

                        bool isBufferLow = padding < MicJitterBuffer.ChunkFrames;
                        if (!_jitter.TryDequeuePlayChunk(isBufferLow, out var chunk, out _) || chunk is null || chunk.Length == 0)
                        {
                            Thread.Sleep(1);
                            continue;
                        }

                        uint frames = (uint)chunk.Length;
                        if (frames > avail)
                        {
                            frames = avail;
                        }
                        if (frames == 0) continue;

                        if (processed.Length < frames)
                            processed = new short[frames];

                        _jitter.ApplyGainAndSoftLimit(chunk.AsSpan(0, (int)frames), processed.AsSpan(0, (int)frames));

                        var hrGet = GetBuffer(obj.RenderClient, frames, out var pDst);
                        if (hrGet == AUDCLNT_E_DEVICE_INVALIDATED) break;
                        if (hrGet < 0 || pDst == nint.Zero) break;

                        try
                        {
                            int byteCount = (int)frames * BlockAlign;
                            fixed (short* pSrc = processed)
                                Buffer.MemoryCopy(pSrc, (void*)pDst, avail * BlockAlign, byteCount);
                        }
                        finally
                        {
                            _ = ReleaseBuffer(obj.RenderClient, frames, 0);
                        }
                    }

                    _ = StopClient(obj.AudioClient);
                }
                finally
                {
                    ReleaseCom(obj.RenderClient);
                    ReleaseCom(obj.AudioClient);
                    ReleaseCom(obj.Device);
                    ReleaseCom(obj.Enumerator);
                }
            }
        }
        finally
        {
            if (didInit) CoUninitialize();
        }
    }

    private readonly record struct ComObjects(nint Enumerator, nint Device, nint AudioClient, nint RenderClient);

    private static ComObjects OpenRenderObjects(string? deviceId, out string? reason, out uint bufferFrames)
    {
        reason = null;
        bufferFrames = 0;
        var clsidEnum = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        var iidEnum = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
        var iidAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        var iidRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

        if (CoCreateInstance(in clsidEnum, nint.Zero, CLSCTX_ALL, in iidEnum, out var enumerator) < 0 || enumerator == nint.Zero)
        {
            reason = "MMDeviceEnumerator unavailable";
            return default;
        }

        nint device = nint.Zero, audioClient = nint.Zero, renderClient = nint.Zero;
        try
        {
            device = WasapiAudioDevices.OpenRenderDeviceExact(enumerator, deviceId);
            if (device == nint.Zero)
            {
                reason = $"Target virtual mic endpoint not found ({deviceId})";
                ReleaseCom(enumerator);
                return default;
            }

            if (ActivateDevice(device, in iidAudioClient, CLSCTX_ALL, nint.Zero, out audioClient) < 0 || audioClient == nint.Zero)
            {
                reason = "IAudioClient activation failed";
                ReleaseCom(device);
                ReleaseCom(enumerator);
                return default;
            }

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = BitsPerSample,
                nBlockAlign = BlockAlign,
                nAvgBytesPerSec = SampleRate * BlockAlign,
                cbSize = 0,
            };
            const uint streamFlags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            var hrInit = InitializeAudioClient(audioClient, AUDCLNT_SHAREMODE_SHARED, streamFlags, WasapiBufferHns, 0, &fmt, nint.Zero);
            if (hrInit < 0)
            {
                reason = $"IAudioClient::Initialize(render) failed (0x{hrInit:X8})";
                ReleaseCom(audioClient);
                ReleaseCom(device);
                ReleaseCom(enumerator);
                return default;
            }

            _ = GetBufferSize(audioClient, out bufferFrames);
            if (GetService(audioClient, in iidRenderClient, out renderClient) < 0 || renderClient == nint.Zero)
            {
                reason = "IAudioRenderClient unavailable";
                ReleaseCom(audioClient);
                ReleaseCom(device);
                ReleaseCom(enumerator);
                return default;
            }

            return new ComObjects(enumerator, device, audioClient, renderClient);
        }
        catch
        {
            ReleaseCom(renderClient);
            ReleaseCom(audioClient);
            ReleaseCom(device);
            ReleaseCom(enumerator);
            throw;
        }
    }

    private static int ActivateDevice(nint device, in Guid iid, uint clsCtx, nint activationParams, out nint iface)
    {
        fixed (Guid* pIid = &iid)
        {
            var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, out nint, int>)(*(nint**)device)[3];
            return fn(device, pIid, clsCtx, activationParams, out iface);
        }
    }

    private static int InitializeAudioClient(nint client, int shareMode, uint flags, long bufferDuration, long periodicity, WAVEFORMATEX* fmt, nint sessionGuid)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int, uint, long, long, WAVEFORMATEX*, nint, int>)(*(nint**)client)[3];
        return fn(client, shareMode, flags, bufferDuration, periodicity, fmt, sessionGuid);
    }

    private static int GetBufferSize(nint client, out uint numBufferFrames)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, out uint, int>)(*(nint**)client)[4];
        return fn(client, out numBufferFrames);
    }

    private static int GetCurrentPadding(nint client, out uint numPaddingFrames)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, out uint, int>)(*(nint**)client)[6];
        return fn(client, out numPaddingFrames);
    }

    private static int StartClient(nint client)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)client)[10];
        return fn(client);
    }

    private static int StopClient(nint client)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)client)[11];
        return fn(client);
    }

    private static int GetService(nint client, in Guid riid, out nint ppv)
    {
        fixed (Guid* pIid = &riid)
        {
            var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, out nint, int>)(*(nint**)client)[14];
            return fn(client, pIid, out ppv);
        }
    }

    private static int GetBuffer(nint renderClient, uint numFramesRequested, out nint ppData)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)(*(nint**)renderClient)[3];
        return fn(renderClient, numFramesRequested, out ppData);
    }

    private static int ReleaseBuffer(nint renderClient, uint numFramesWritten, uint dwFlags)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, uint, int>)(*(nint**)renderClient)[4];
        return fn(renderClient, numFramesWritten, dwFlags);
    }

    private static void ReleaseCom(nint comPtr)
    {
        if (comPtr == nint.Zero) return;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)comPtr)[2];
        fn(comPtr);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    /// <summary>
    /// Names the endpoint being rendered to, for the session status line.
    /// </summary>
    public string Description => _deviceId is null
        ? "WASAPI render (default playback device)"
        : $"WASAPI render ({_deviceId})";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop = true;
        _thread.Join(1000);
    }
}
