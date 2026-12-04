using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>
/// Captures Windows system playback audio via WASAPI loopback (48 kHz, 2-channel, 16-bit PCM)
/// for low-latency streaming to the headset over UDP Channel.Audio.
/// </summary>
public sealed unsafe class WasapiLoopbackCapture : IAudioCapture
{
    public const int SampleRate = AudioFormat.SampleRate;
    public const int Channels = AudioFormat.CaptureChannels;
    public const int BitsPerSample = AudioFormat.BitsPerSample;
    public const int BlockAlign = AudioFormat.CaptureBlockAlign; // 4 bytes/frame
    public const int HeaderSize = AudioFormat.HeaderSize;

    private const uint CLSCTX_ALL = 23;
    private const int eRender = 0;
    private const int eConsole = 0;
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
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

    public delegate void AudioChunkHandler(ReadOnlySpan<byte> audioPacket);

    private readonly Action<ReadOnlySpan<byte>> _onChunk;
    private readonly string? _deviceId;
    private readonly Thread _thread;
    private volatile bool _stop;
    private bool _disposed;

    private WasapiLoopbackCapture(Action<ReadOnlySpan<byte>> onChunk, string? deviceId)
    {
        _onChunk = onChunk;
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
        _thread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = "PyrolinkVR.WasapiAudio",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    /// <summary>
    /// Starts WASAPI loopback capture on <paramref name="deviceId"/> (or the default render endpoint if null/empty).
    /// </summary>
    public static WasapiLoopbackCapture? TryStart(Action<ReadOnlySpan<byte>> onChunk, out string? reason, string? deviceId = null)
    {
        ArgumentNullException.ThrowIfNull(onChunk);
        if (!OperatingSystem.IsWindows())
        {
            reason = "WASAPI loopback capture requires Windows";
            return null;
        }

        // Probe device availability up front so callers know immediately whether audio will stream.
        var initHr = CoInitializeEx(nint.Zero, 0 /* COINIT_MULTITHREADED */);
        var didInit = initHr >= 0;
        if (initHr != 0 && initHr != 1 && initHr != RPC_E_CHANGED_MODE)
        {
            reason = $"CoInitializeEx failed (0x{initHr:X8})";
            return null;
        }

        try
        {
            var probe = OpenCaptureObjects(deviceId, out reason);
            if (probe.Client == nint.Zero)
                return null;
            ReleaseCom(probe.CaptureClient);
            ReleaseCom(probe.AudioClient);
            ReleaseCom(probe.Device);
            ReleaseCom(probe.Enumerator);
            return new WasapiLoopbackCapture(onChunk, deviceId);
        }
        finally
        {
            if (didInit) CoUninitialize();
        }
    }

    /// <summary>
    /// Formats one PCM16 chunk with the 8-byte wire header ([sampleRate u32, channels u16, flags u16]).
    /// </summary>
    public static int WritePacketHeader(Span<byte> destination, int sampleRate = SampleRate, ushort channels = Channels, ushort flags = 0)
    {
        if (destination.Length < HeaderSize)
            throw new ArgumentException("Buffer smaller than 8-byte audio packet header", nameof(destination));
        return AudioFormat.WriteHeader(destination, sampleRate, channels, flags);
    }

    private void CaptureLoop()
    {
        using var _mmcss = MmcssScope.Enter("Pro Audio");
        var initHr = CoInitializeEx(nint.Zero, 0);
        var didInit = initHr >= 0;

        // 240 stereo frames = 5 ms @ 48 kHz = 960 PCM bytes + 8 B header = 968 B (< MTU).
        const int ChunkFrames = 240;
        const int ChunkPcmBytes = ChunkFrames * BlockAlign;
        var chunkBuf = new byte[HeaderSize + ChunkPcmBytes];
        WritePacketHeader(chunkBuf);
        var accum = new byte[ChunkPcmBytes];
        var accumLen = 0;
        var silentRuns = 0;

        try
        {
            while (!_stop)
            {
                var objects = OpenCaptureObjects(_deviceId, out _);
                if (objects.Client == nint.Zero)
                {
                    Thread.Sleep(250);
                    continue;
                }

                try
                {
                    var startHr = StartClient(objects.AudioClient);
                    if (startHr < 0)
                    {
                        Thread.Sleep(250);
                        continue;
                    }

                    while (!_stop)
                    {
                        var hrNext = GetNextPacketSize(objects.CaptureClient, out var nextFrames);
                        if (hrNext == AUDCLNT_E_DEVICE_INVALIDATED) break;
                        if (hrNext < 0) break;

                        if (nextFrames == 0)
                        {
                            Thread.Sleep(2);
                            continue;
                        }

                        var hrGet = GetBuffer(objects.CaptureClient, out var pData, out var framesRead, out var flags);
                        if (hrGet == AUDCLNT_E_DEVICE_INVALIDATED) break;
                        if (hrGet < 0) break;

                        try
                        {
                            if (framesRead > 0)
                            {
                                var srcBytes = (int)framesRead * BlockAlign;
                                var isSilent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || pData == nint.Zero;
                                if (isSilent)
                                {
                                    // Avoid flooding Wi-Fi when desktop is silent after ~50ms tail.
                                    if (silentRuns < 10)
                                    {
                                        silentRuns++;
                                        EmitZeroFrames(ref accumLen, accum, chunkBuf, srcBytes);
                                    }
                                    else
                                    {
                                        accumLen = 0;
                                    }
                                }
                                else
                                {
                                    var span = new ReadOnlySpan<byte>((void*)pData, srcBytes);
                                    if (IsAllZeroPcm(span))
                                    {
                                        if (silentRuns < 10)
                                        {
                                            silentRuns++;
                                            EmitPcmSpan(span, ref accumLen, accum, chunkBuf);
                                        }
                                        else
                                        {
                                            accumLen = 0;
                                        }
                                    }
                                    else
                                    {
                                        silentRuns = 0;
                                        EmitPcmSpan(span, ref accumLen, accum, chunkBuf);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            ReleaseBuffer(objects.CaptureClient, framesRead);
                        }
                    }

                    StopClient(objects.AudioClient);
                }
                finally
                {
                    ReleaseCom(objects.CaptureClient);
                    ReleaseCom(objects.AudioClient);
                    ReleaseCom(objects.Device);
                    ReleaseCom(objects.Enumerator);
                }
            }
        }
        finally
        {
            if (didInit) CoUninitialize();
        }
    }

    private void EmitZeroFrames(ref int accumLen, byte[] accum, byte[] chunkBuf, int byteCount)
    {
        var remaining = byteCount;
        while (remaining > 0)
        {
            var copy = Math.Min(remaining, accum.Length - accumLen);
            Array.Clear(accum, accumLen, copy);
            accumLen += copy;
            remaining -= copy;
            if (accumLen == accum.Length)
            {
                Buffer.BlockCopy(accum, 0, chunkBuf, HeaderSize, accum.Length);
                _onChunk(chunkBuf);
                accumLen = 0;
            }
        }
    }

    private void EmitPcmSpan(ReadOnlySpan<byte> src, ref int accumLen, byte[] accum, byte[] chunkBuf)
    {
        var offset = 0;
        while (offset < src.Length)
        {
            var copy = Math.Min(src.Length - offset, accum.Length - accumLen);
            src.Slice(offset, copy).CopyTo(accum.AsSpan(accumLen));
            accumLen += copy;
            offset += copy;
            if (accumLen == accum.Length)
            {
                Buffer.BlockCopy(accum, 0, chunkBuf, HeaderSize, accum.Length);
                _onChunk(chunkBuf);
                accumLen = 0;
            }
        }
    }

    private static bool IsAllZeroPcm(ReadOnlySpan<byte> pcm)
    {
        foreach (var b in pcm)
        {
            if (b != 0) return false;
        }
        return true;
    }

    private readonly record struct ComObjects(nint Enumerator, nint Device, nint AudioClient, nint CaptureClient)
    {
        public nint Client => CaptureClient;
    }

    private static ComObjects OpenCaptureObjects(string? deviceId, out string? reason)
    {
        reason = null;
        var clsidEnum = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        var iidEnum = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
        var iidAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        var iidCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

        nint enumerator = nint.Zero, device = nint.Zero, audioClient = nint.Zero, captureClient = nint.Zero;
        var hr = CoCreateInstance(in clsidEnum, nint.Zero, CLSCTX_ALL, in iidEnum, out enumerator);
        if (hr < 0 || enumerator == nint.Zero)
        {
            reason = $"CoCreateInstance(MMDeviceEnumerator) failed (0x{hr:X8})";
            return default;
        }

        try
        {
            device = WasapiAudioDevices.OpenRenderDeviceOrDefault(enumerator, deviceId);
            if (device == nint.Zero)
            {
                reason = "No default playback audio endpoint available";
                ReleaseCom(enumerator);
                return default;
            }

            hr = ActivateDevice(device, in iidAudioClient, CLSCTX_ALL, nint.Zero, out audioClient);
            if (hr < 0 || audioClient == nint.Zero)
            {
                reason = $"IMMDevice::Activate(IAudioClient) failed (0x{hr:X8})";
                ReleaseCom(device);
                ReleaseCom(enumerator);
                return default;
            }

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = BitsPerSample,
                nBlockAlign = BlockAlign,
                nAvgBytesPerSec = SampleRate * BlockAlign,
                cbSize = 0,
            };

            const uint streamFlags = AUDCLNT_STREAMFLAGS_LOOPBACK |
                                     AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                                     AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            hr = InitializeAudioClient(audioClient, AUDCLNT_SHAREMODE_SHARED, streamFlags, 400_000 /* 40 ms */, 0, &fmt, nint.Zero);
            if (hr < 0)
            {
                reason = $"IAudioClient::Initialize(loopback) failed (0x{hr:X8})";
                ReleaseCom(audioClient);
                ReleaseCom(device);
                ReleaseCom(enumerator);
                return default;
            }

            hr = GetService(audioClient, in iidCaptureClient, out captureClient);
            if (hr < 0 || captureClient == nint.Zero)
            {
                reason = $"IAudioClient::GetService(IAudioCaptureClient) failed (0x{hr:X8})";
                ReleaseCom(audioClient);
                ReleaseCom(device);
                ReleaseCom(enumerator);
                return default;
            }

            return new ComObjects(enumerator, device, audioClient, captureClient);
        }
        catch
        {
            ReleaseCom(captureClient);
            ReleaseCom(audioClient);
            ReleaseCom(device);
            ReleaseCom(enumerator);
            throw;
        }
    }

    // ---- raw COM vtable calls -------------------------------------------------------

    private static int GetDefaultAudioEndpoint(nint enumerator, int dataFlow, int role, out nint device)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int, int, out nint, int>)(*(nint**)enumerator)[4];
        return fn(enumerator, dataFlow, role, out device);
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

    private static int GetBuffer(nint captureClient, out nint data, out uint numFrames, out uint flags)
    {
        ulong devPos = 0, qpcPos = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, out nint, out uint, out uint, out ulong, out ulong, int>)(*(nint**)captureClient)[3];
        return fn(captureClient, out data, out numFrames, out flags, out devPos, out qpcPos);
    }

    private static int ReleaseBuffer(nint captureClient, uint numFrames)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, int>)(*(nint**)captureClient)[4];
        return fn(captureClient, numFrames);
    }

    private static int GetNextPacketSize(nint captureClient, out uint numFrames)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, out uint, int>)(*(nint**)captureClient)[5];
        return fn(captureClient, out numFrames);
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
    /// Names the endpoint being captured, for the session status line.
    /// </summary>
    public string Description => _deviceId is null
        ? "WASAPI loopback (default playback device)"
        : $"WASAPI loopback ({_deviceId})";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop = true;
        _thread.Join(1000);
    }
}
