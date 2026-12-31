using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>
/// Captures Windows system playback audio via WASAPI loopback (48 kHz, 2-channel, 16-bit PCM)
/// for low-latency streaming to the headset over UDP Channel.Audio.
/// </summary>
internal sealed class EndpointMuteGuard : IDisposable
{
    private readonly Func<bool> _getMute;
    private readonly Action<bool> _setMute;
    private bool _didMute;
    private bool _disposed;

    public EndpointMuteGuard(Func<bool> getMute, Action<bool> setMute)
    {
        _getMute = getMute ?? throw new ArgumentNullException(nameof(getMute));
        _setMute = setMute ?? throw new ArgumentNullException(nameof(setMute));
    }

    public bool DidMute => _didMute;

    public void Engage()
    {
        if (_disposed || _didMute) return;
        bool wasMuted = false;
        try { wasMuted = _getMute(); }
        catch { return; }
        if (!wasMuted)
        {
            try
            {
                _setMute(true);
                _didMute = true;
            }
            catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_didMute)
        {
            _didMute = false;
            try { _setMute(false); }
            catch { }
        }
    }
}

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
    private const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = "VAD\\Process_Loopback";
    private const uint AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1;
    private const uint PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE = 1;
    private const ushort VT_BLOB = 65;
    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int E_POINTER = unchecked((int)0x80004003);

    [StructLayout(LayoutKind.Sequential)]
    internal struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
    {
        public uint TargetProcessId;
        public uint ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AUDIOCLIENT_ACTIVATION_PARAMS
    {
        public uint ActivationType;
        public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROPVARIANT_BLOB
    {
        public ushort vt;
        public ushort r1;
        public ushort r2;
        public ushort r3;
        public uint cbSize;
        public nint pBlobData;
    }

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
    private readonly bool _useProcessLoopback;
    private readonly Thread _thread;
    private EndpointMuteGuard? _muteGuard;
    private readonly object _muteGuardLock = new();
    private volatile bool _stop;
    private bool _disposed;
    private bool _loggedProcessLoopbackFallback;

    private WasapiLoopbackCapture(Action<ReadOnlySpan<byte>> onChunk, string? deviceId, bool useProcessLoopback)
    {
        _onChunk = onChunk;
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
        _useProcessLoopback = useProcessLoopback;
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
    /// When <paramref name="useProcessLoopback"/> is true (Headset Only mode), captures pre-mute system audio
    /// via Windows Process Loopback (excluding this process) and mutes the target render endpoint for the session.
    /// </summary>
    public static WasapiLoopbackCapture? TryStart(
        Action<ReadOnlySpan<byte>> onChunk,
        out string? reason,
        string? deviceId = null,
        bool useProcessLoopback = false)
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
            return new WasapiLoopbackCapture(onChunk, deviceId, useProcessLoopback);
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
                ComObjects objects = default;
                if (_useProcessLoopback && OperatingSystem.IsWindows())
                {
                    objects = OpenProcessLoopbackObjects(_deviceId, out var procReason);
                    if (objects.Client == nint.Zero && !_loggedProcessLoopbackFallback)
                    {
                        _loggedProcessLoopbackFallback = true;
                        Console.WriteLine($"  audio       Windows Process Loopback unavailable ({procReason}); falling back to unmuted endpoint loopback so headset audio stays audible");
                    }
                }
                if (objects.Client == nint.Zero)
                {
                    objects = OpenCaptureObjects(_deviceId, out _);
                }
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
                    // Only mute the render endpoint when pre-mute Process Loopback is active;
                    // muting an endpoint under standard endpoint loopback silences the capture tap.
                    if (objects.IsProcessLoopback && OperatingSystem.IsWindows())
                    {
                        EngageEndpointMute(objects.Device);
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
                    ReleaseEndpointMute();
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

    private readonly record struct ComObjects(
        nint Enumerator,
        nint Device,
        nint AudioClient,
        nint CaptureClient,
        bool IsProcessLoopback = false)
    {
        public nint Client => CaptureClient;
    }

    private sealed class ActivationCompletionState
    {
        public readonly object Lock = new();
        public readonly ManualResetEventSlim Done = new(false);
        public int ActivateHr = unchecked((int)0x80004005);
        public nint AudioClient;
        public bool Abandoned;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCompletionHandler
    {
        public nint Vtbl;
        public int RefCount;
        public nint StateHandle;
    }

    private static readonly nint s_completionHandlerVtbl = CreateCompletionHandlerVtbl();
    private static readonly Guid s_iidUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid s_iidCompletionHandler = new("41D949AB-9862-444A-80F6-C261334DA5EB");
    private static readonly Guid s_iidAgileObject = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");

    private static nint CreateCompletionHandlerVtbl()
    {
        var vtbl = (nint*)NativeMemory.Alloc(4, (nuint)sizeof(nint));
        vtbl[0] = (nint)(delegate* unmanaged[Stdcall]<NativeCompletionHandler*, Guid*, nint*, int>)&HandlerQueryInterface;
        vtbl[1] = (nint)(delegate* unmanaged[Stdcall]<NativeCompletionHandler*, uint>)&HandlerAddRef;
        vtbl[2] = (nint)(delegate* unmanaged[Stdcall]<NativeCompletionHandler*, uint>)&HandlerRelease;
        vtbl[3] = (nint)(delegate* unmanaged[Stdcall]<NativeCompletionHandler*, nint, int>)&HandlerActivateCompleted;
        return (nint)vtbl;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int HandlerQueryInterface(NativeCompletionHandler* self, Guid* riid, nint* ppv)
    {
        if (ppv == null) return E_POINTER;
        *ppv = nint.Zero;
        if (riid == null) return E_NOINTERFACE;
        var id = *riid;
        if (id == s_iidUnknown || id == s_iidCompletionHandler || id == s_iidAgileObject)
        {
            Interlocked.Increment(ref self->RefCount);
            *ppv = (nint)self;
            return 0;
        }
        return E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint HandlerAddRef(NativeCompletionHandler* self) =>
        (uint)Interlocked.Increment(ref self->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint HandlerRelease(NativeCompletionHandler* self)
    {
        int count = Interlocked.Decrement(ref self->RefCount);
        if (count == 0)
        {
            if (self->StateHandle != nint.Zero)
            {
                var gch = GCHandle.FromIntPtr(self->StateHandle);
                if (gch.Target is ActivationCompletionState st)
                    st.Done.Dispose();
                gch.Free();
                self->StateHandle = nint.Zero;
            }
            NativeMemory.Free(self);
        }
        return (uint)Math.Max(0, count);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int HandlerActivateCompleted(NativeCompletionHandler* self, nint operation)
    {
        try
        {
            if (self == null || self->StateHandle == nint.Zero || operation == nint.Zero) return 0;
            if (GCHandle.FromIntPtr(self->StateHandle).Target is not ActivationCompletionState state) return 0;

            int activateHr = unchecked((int)0x80004005);
            nint iface = nint.Zero;
            var getResult = (delegate* unmanaged[Stdcall]<nint, out int, out nint, int>)(*(nint**)operation)[3];
            int opHr = getResult(operation, out activateHr, out iface);
            if (opHr < 0)
            {
                activateHr = opHr;
                if (iface != nint.Zero) { ReleaseCom(iface); iface = nint.Zero; }
            }

            lock (state.Lock)
            {
                if (state.Abandoned)
                {
                    if (iface != nint.Zero) ReleaseCom(iface);
                }
                else
                {
                    state.ActivateHr = activateHr;
                    state.AudioClient = iface;
                }
            }
            state.Done.Set();
        }
        catch { }
        return 0;
    }

    private static ComObjects OpenProcessLoopbackObjects(string? deviceId, out string? reason)
    {
        reason = null;
        var clsidEnum = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        var iidEnum = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
        var iidAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        var iidCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

        nint enumerator = nint.Zero, device = nint.Zero, audioClient = nint.Zero, captureClient = nint.Zero;
        nint asyncOp = nint.Zero;
        var state = new ActivationCompletionState();
        NativeCompletionHandler* handler = null;
        try
        {
            handler = (NativeCompletionHandler*)NativeMemory.AllocZeroed((nuint)sizeof(NativeCompletionHandler));
            handler->Vtbl = s_completionHandlerVtbl;
            handler->RefCount = 1;
            handler->StateHandle = GCHandle.ToIntPtr(GCHandle.Alloc(state));

            var actParams = new AUDIOCLIENT_ACTIVATION_PARAMS
            {
                ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
                ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
                {
                    TargetProcessId = (uint)Environment.ProcessId,
                    ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE,
                },
            };
            var pv = new PROPVARIANT_BLOB
            {
                vt = VT_BLOB,
                cbSize = (uint)sizeof(AUDIOCLIENT_ACTIVATION_PARAMS),
                pBlobData = (nint)(&actParams),
            };

            int hr = ActivateAudioInterfaceAsync(
                VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                in iidAudioClient,
                ref pv,
                (nint)handler,
                out asyncOp);
            if (hr < 0)
            {
                reason = $"ActivateAudioInterfaceAsync failed (0x{hr:X8})";
                return default;
            }

            if (!state.Done.Wait(2000))
            {
                lock (state.Lock)
                {
                    state.Abandoned = true;
                    if (state.AudioClient != nint.Zero)
                    {
                        ReleaseCom(state.AudioClient);
                        state.AudioClient = nint.Zero;
                    }
                }
                reason = "ActivateAudioInterfaceAsync timed out";
                return default;
            }

            lock (state.Lock)
            {
                hr = state.ActivateHr;
                audioClient = state.AudioClient;
                state.AudioClient = nint.Zero;
            }
            if (hr < 0 || audioClient == nint.Zero)
            {
                reason = $"Process loopback activation result 0x{hr:X8}";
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
            const uint streamFlags = AUDCLNT_STREAMFLAGS_LOOPBACK |
                                     AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                                     AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            hr = InitializeAudioClient(audioClient, AUDCLNT_SHAREMODE_SHARED, streamFlags, 400_000, 0, &fmt, nint.Zero);
            if (hr < 0)
            {
                reason = $"IAudioClient::Initialize(process loopback) failed (0x{hr:X8})";
                ReleaseCom(audioClient);
                return default;
            }

            hr = GetService(audioClient, in iidCaptureClient, out captureClient);
            if (hr < 0 || captureClient == nint.Zero)
            {
                reason = $"IAudioClient::GetService(process loopback) failed (0x{hr:X8})";
                ReleaseCom(audioClient);
                return default;
            }

            // Open the target render endpoint solely to mute/unmute PC speakers by concrete device ID.
            if (CoCreateInstance(in clsidEnum, nint.Zero, CLSCTX_ALL, in iidEnum, out enumerator) >= 0 && enumerator != nint.Zero)
            {
                device = WasapiAudioDevices.OpenRenderDeviceOrDefault(enumerator, deviceId);
            }
            return new ComObjects(enumerator, device, audioClient, captureClient, IsProcessLoopback: true);
        }
        catch (Exception ex)
        {
            ReleaseCom(captureClient);
            ReleaseCom(audioClient);
            ReleaseCom(device);
            ReleaseCom(enumerator);
            reason = ex.Message;
            return default;
        }
        finally
        {
            ReleaseCom(asyncOp);
            if (handler != null) ReleaseCom((nint)handler);
        }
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

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(
        string deviceInterfacePath,
        in Guid riid,
        ref PROPVARIANT_BLOB activationParams,
        nint completionHandler,
        out nint activationOperation);

    /// <summary>
    /// Names the endpoint being captured, for the session status line.
    /// </summary>
    public string Description => _deviceId is null
        ? (_useProcessLoopback ? "WASAPI Headset Only (default playback device muted)" : "WASAPI loopback (default playback device)")
        : (_useProcessLoopback ? $"WASAPI Headset Only ({_deviceId} muted)" : $"WASAPI loopback ({_deviceId})");

    private void EngageEndpointMute(nint device)
    {
        if (device == nint.Zero) return;
        var iidEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
        var hr = ActivateDevice(device, in iidEndpointVolume, CLSCTX_ALL, nint.Zero, out var volPtr);
        if (hr < 0 || volPtr == nint.Zero) return;

        bool didMute = false;
        try
        {
            var initialGuard = new EndpointMuteGuard(
                getMute: () =>
                {
                    int muted = 0;
                    var fn = (delegate* unmanaged[Stdcall]<nint, out int, int>)(*(nint**)volPtr)[15];
                    return fn(volPtr, out muted) >= 0 && muted != 0;
                },
                setMute: mute =>
                {
                    var fn = (delegate* unmanaged[Stdcall]<nint, int, nint, int>)(*(nint**)volPtr)[14];
                    fn(volPtr, mute ? 1 : 0, nint.Zero);
                });
            initialGuard.Engage();
            didMute = initialGuard.DidMute;
        }
        finally
        {
            ReleaseCom(volPtr);
        }

        if (didMute)
        {
            // Capture the concrete IMMDevice ID so Dispose() always unmutes the exact
            // endpoint we muted even if Windows switches the default playback device mid-session.
            var mutedDeviceId = WasapiAudioDevices.ReadDeviceId(device) ?? _deviceId;
            lock (_muteGuardLock)
            {
                _muteGuard?.Dispose();
                // Already muted above; use a fresh guard with getMute=false so Dispose() restores unmute.
                _muteGuard = new EndpointMuteGuard(
                    getMute: () => false,
                    setMute: mute =>
                    {
                        if (!mute) SetEndpointMuteByDeviceId(mutedDeviceId, false);
                    });
                _muteGuard.Engage();
            }
        }
    }

    private void ReleaseEndpointMute()
    {
        EndpointMuteGuard? guard;
        lock (_muteGuardLock)
        {
            guard = _muteGuard;
            _muteGuard = null;
        }
        guard?.Dispose();
    }

    private static void SetEndpointMuteByDeviceId(string? deviceId, bool mute)
    {
        if (!OperatingSystem.IsWindows()) return;
        var initHr = CoInitializeEx(nint.Zero, 0);
        var didInit = initHr >= 0;
        nint enumerator = nint.Zero, device = nint.Zero, volPtr = nint.Zero;
        try
        {
            var clsidEnum = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
            var iidEnum = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
            var iidVol = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
            if (CoCreateInstance(in clsidEnum, nint.Zero, CLSCTX_ALL, in iidEnum, out enumerator) < 0 || enumerator == nint.Zero)
                return;
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                fixed (char* pId = deviceId)
                {
                    var getDev = (delegate* unmanaged[Stdcall]<nint, char*, out nint, int>)(*(nint**)enumerator)[5];
                    getDev(enumerator, pId, out device);
                }
            }
            if (device == nint.Zero)
            {
                var getDef = (delegate* unmanaged[Stdcall]<nint, int, int, out nint, int>)(*(nint**)enumerator)[4];
                getDef(enumerator, eRender, eConsole, out device);
            }
            if (device == nint.Zero) return;
            if (ActivateDevice(device, in iidVol, CLSCTX_ALL, nint.Zero, out volPtr) < 0 || volPtr == nint.Zero)
                return;
            var setMute = (delegate* unmanaged[Stdcall]<nint, int, nint, int>)(*(nint**)volPtr)[14];
            setMute(volPtr, mute ? 1 : 0, nint.Zero);
        }
        catch { }
        finally
        {
            ReleaseCom(volPtr);
            ReleaseCom(device);
            ReleaseCom(enumerator);
            if (didInit) CoUninitialize();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop = true;
        _thread.Join(1000);
        ReleaseEndpointMute();
    }
}
