using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PyrolinkVR.Codec;
using PyrolinkVR.Platform;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode.Codecs;

/// <summary>
/// Windows hardware video encoder backend (H.264 / HEVC / AV1) powered by
/// <c>pyrolinkvr_hwcodec.dll</c> (D3D11 VideoProcessor BGRA→NV12 + Media Foundation
/// Hardware MFTs configured for ultra-low latency: 0 B-frames, CBR, instant IDR).
/// </summary>
public sealed class HardwareVideoEncoderBackend : IVideoEncoderBackend
{
    private const string DllName = "pyrolinkvr_hwcodec";
    private static readonly ConcurrentDictionary<VideoCodecId, bool> s_supportCache = new();
    private static readonly ConcurrentDictionary<string, double> s_warmupMedianMsCache = new(StringComparer.Ordinal);
    private static readonly object s_warmupCacheFileLock = new();
    private static bool s_warmupCacheLoaded;
    private static int s_resolverRegistered;

    private nint _device;
    private readonly VideoCodecId _codecId;
    private readonly string _adapterName;
    private readonly byte[]? _adapterLuid;
    private readonly uint _deviceId;
    private readonly bool _isNvEnc;
    private readonly bool _isAmf;
    private readonly int _encoderEngineCount;
    private readonly bool _supportsAv1HardwareEncode;
    private bool _disposed;

    static HardwareVideoEncoderBackend()
    {
        EnsureDllResolver();
    }

    public HardwareVideoEncoderBackend(VideoCodecId codecId, byte[]? targetAdapterLuid = null)
    {
        if (codecId is not (VideoCodecId.H264 or VideoCodecId.Hevc or VideoCodecId.Av1))
            throw new ArgumentException($"HardwareVideoEncoderBackend does not handle codec {codecId}.", nameof(codecId));
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Hardware Media Foundation encoding is only supported on Windows.");
        if (targetAdapterLuid is not null && targetAdapterLuid.Length != 8)
            throw new ArgumentException("DXGI adapter LUID must be exactly 8 bytes.", nameof(targetAdapterLuid));

        EnsureDllResolver();

        var errBuf = new byte[512];
        nint dev;
        if (targetAdapterLuid is not null)
        {
            try
            {
                dev = Native.CreateDeviceForLuid(targetAdapterLuid, errBuf, errBuf.Length);
            }
            catch (EntryPointNotFoundException)
            {
                dev = Native.CreateDevice(errBuf, errBuf.Length);
            }
        }
        else
        {
            dev = Native.CreateDevice(errBuf, errBuf.Length);
        }
        if (dev == 0)
        {
            var err = ReadUtf8Z(errBuf);
            throw new InvalidOperationException(
                string.IsNullOrEmpty(err)
                    ? "Failed to initialize D3D11/Media Foundation hardware encoder device."
                    : $"Failed to initialize hardware encoder device: {err}");
        }

        try
        {
            if (Native.SupportsCodec(dev, (int)codecId) == 0)
            {
                throw new NotSupportedException(
                    $"This GPU does not expose a hardware Media Foundation encoder for {VideoCodecCatalog.GetCapabilities(codecId).DisplayName}.");
            }

            var nameBuf = new byte[256];
            var nameLen = Native.GetAdapterName(dev, nameBuf, nameBuf.Length);
            _adapterName = nameLen > 0 ? Encoding.UTF8.GetString(nameBuf, 0, nameLen) : "D3D11 Hardware GPU";
            try
            {
                var luidBuf = new byte[8];
                if (Native.GetAdapterLuid(dev, luidBuf) != 0)
                    _adapterLuid = luidBuf;
            }
            catch (EntryPointNotFoundException)
            {
            }
            _deviceId = Native.GetDeviceId(dev);
            _isNvEnc = Native.IsNvEnc(dev) != 0;
            _isAmf = Native.IsAmf(dev) != 0;
            _encoderEngineCount = Math.Max(1, Native.GetEncoderEngines(dev, (int)codecId));
            _supportsAv1HardwareEncode = codecId == VideoCodecId.Av1 || Native.SupportsCodec(dev, (int)VideoCodecId.Av1) != 0;
            _device = dev;
            _codecId = codecId;
        }
        catch
        {
            Native.DestroyDevice(dev);
            throw;
        }
    }

    public VideoCodecId CodecId => _codecId;
    public VideoCodecCapabilities Capabilities => VideoCodecCatalog.GetCapabilities(_codecId);
    public bool SupportsGpuEncoding => true;
    public bool SupportsLogQuantCompact1 => false;
    public string? GpuDeviceName => _adapterName;
    public byte[]? AdapterLuid => _adapterLuid;
    public string GlobalComputePriorityName => _isNvEnc
        ? "Direct NVENC (HLSL YUV)"
        : (_isAmf ? "Direct AMF (HLSL YUV)" : "HW MFT Low-Latency");
    public bool Supports10Bit => !_disposed && _device != 0 && Native.Supports10Bit(_device, (int)_codecId) != 0;
    public uint GpuDeviceId => _deviceId;
    public bool IsNvEnc => _isNvEnc;
    public bool IsAmf => _isAmf;
    public int EncoderEngineCount => _encoderEngineCount;
    public bool SupportsAv1HardwareEncode => _supportsAv1HardwareEncode;

    public string GetSharedFenceDiagnostic()
    {
        if (_disposed || _device == 0) return string.Empty;
        try
        {
            var buf = new byte[384];
            var n = Native.GetFenceDiag(_device, buf, buf.Length);
            return n > 0 ? Encoding.UTF8.GetString(buf, 0, n) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Drops cached D3D11 shared stereo textures and the shared fence so the next frame
    /// reopens fresh named NT handles (recovers from cold-boot or SteamVR swapchain races).
    /// </summary>
    public void InvalidateSharedCache()
    {
        if (_disposed || _device == 0) return;
        try
        {
            Native.InvalidateSharedCache(_device);
        }
        catch (EntryPointNotFoundException)
        {
        }
        catch
        {
        }
    }

    /// <summary>
    /// Returns the cached (or freshly measured via 4 timed GPU warp+encode frames) median encode
    /// duration in milliseconds for this GPU, codec, bit depth, and probe resolution.
    /// </summary>
    public bool TryGetOrCalibrateWarmupMedianMs(
        int srcStereoWidth,
        int srcStereoHeight,
        int probeWidth,
        int probeHeight,
        int targetFps,
        int targetBitrateBps,
        bool tenBit,
        float preEncodeCasStrength,
        out double medianMs,
        out bool fromCache)
    {
        medianMs = 0.0;
        fromCache = false;
        if (_disposed || _device == 0) return false;
        var sw = srcStereoWidth >= 512 ? Math.Clamp(srcStereoWidth, 512, 8192) & ~1 : 1024;
        var sh = srcStereoHeight >= 256 ? Math.Clamp(srcStereoHeight, 256, 4320) & ~1 : 512;
        var pw = Math.Max(128, probeWidth & ~63);
        var ph = Math.Max(64, probeHeight & ~63);
        var casTag = preEncodeCasStrength > 0.001f ? "cas1" : "cas0";
        // v4 invalidates prior single-slice warmup cache entries so 5568x2112 re-calibrates with slices=4 + split.
        var key = $"{_adapterName}|{_deviceId:X4}|{(int)_codecId}|{(tenBit ? 10 : 8)}b|{casTag}|v4|src={sw}x{sh}|dst={pw}x{ph}";
        var forceRecal = string.Equals(
            Environment.GetEnvironmentVariable("PYROLINKVR_HWENC_RECALIBRATE"), "1", StringComparison.Ordinal);
        EnsureWarmupCacheLoaded();
        if (!forceRecal && s_warmupMedianMsCache.TryGetValue(key, out var cached) && double.IsFinite(cached) && cached > 0.1)
        {
            medianMs = cached;
            fromCache = true;
            return true;
        }
        try
        {
            using var probe = (HardwareViewEncoder)CreateViewEncoder(new VideoViewEncoderConfig(
                pw, ph, TargetFps: targetFps, TenBit: tenBit, InitialBitrateBps: targetBitrateBps, IsFocus: true));
            if (preEncodeCasStrength > 0.001f)
                probe.SetPreEncodeSharpen(preEncodeCasStrength);
            if (probe.TryBenchmarkWarmup(targetBitrateBps, timedFrames: 6, out var measured, sw, sh) && measured > 0.1)
            {
                medianMs = measured;
                s_warmupMedianMsCache[key] = measured;
                SaveWarmupCacheBestEffort();
                return true;
            }
        }
        catch
        {
            // Best-effort calibration: callers fall back to static GPU capability tiers.
        }
        return false;
    }

    private static string WarmupCacheFilePath => Path.Combine(AppPaths.StateDirectory, "hwcodec_warmup_cache.json");

    private static void EnsureWarmupCacheLoaded()
    {
        lock (s_warmupCacheFileLock)
        {
            if (s_warmupCacheLoaded) return;
            s_warmupCacheLoaded = true;
            try
            {
                var path = WarmupCacheFilePath;
                if (!File.Exists(path)) return;
                var json = File.ReadAllText(path);
                var map = JsonSerializer.Deserialize<Dictionary<string, double>>(json);
                if (map is null) return;
                foreach (var (k, v) in map)
                {
                    if (!string.IsNullOrWhiteSpace(k) && double.IsFinite(v) && v > 0.1 && v < 100.0)
                        s_warmupMedianMsCache[k] = v;
                }
            }
            catch { /* best-effort */ }
        }
    }

    private static void SaveWarmupCacheBestEffort()
    {
        lock (s_warmupCacheFileLock)
        {
            try
            {
                var path = WarmupCacheFilePath;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var snap = new Dictionary<string, double>(s_warmupMedianMsCache, StringComparer.Ordinal);
                var json = JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
            }
            catch { /* best-effort */ }
        }
    }

    /// <summary>
    /// Probes whether the current machine has a hardware MFT encoder for <paramref name="codecId"/>.
    /// Results are cached for the lifetime of the process.
    /// </summary>
    public static bool IsCodecSupported(VideoCodecId codecId)
    {
        if (codecId == VideoCodecId.PyroWave)
            return true;
        if (!OperatingSystem.IsWindows())
            return false;

        if (s_supportCache.TryGetValue(codecId, out var cached))
            return cached;

        try
        {
            EnsureDllResolver();
            var errBuf = new byte[256];
            var dev = Native.CreateDevice(errBuf, errBuf.Length);
            if (dev == 0)
                return false; // Do not permanently latch transient early-boot device init failures.
            try
            {
                var supported = Native.SupportsCodec(dev, (int)codecId) != 0;
                s_supportCache[codecId] = supported;
                return supported;
            }
            finally
            {
                Native.DestroyDevice(dev);
            }
        }
        catch
        {
            return false;
        }
    }

    public IVideoViewEncoder CreateViewEncoder(VideoViewEncoderConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Hardware H.264/HEVC/AV1 MFTs (NVENC/AMF/QSV) and Android MediaCodec decoders
        // require 8-pixel (macroblock/CTU) alignment at high VR resolutions.
        var w = Math.Max(64, config.Width & ~7);
        var h = Math.Max(64, config.Height & ~7);
        var fps = Math.Clamp(config.TargetFps, 30, 240);
        var initialBitrate = Math.Clamp(config.InitialBitrateBps, 2_000_000, 1_000_000_000);
        var errBuf = new byte[512];
        var enc = Native.CreateEncoder(_device, (int)_codecId, w, h, fps, initialBitrate, config.IsFocus ? 1 : 0, config.TenBit ? 1 : 0, errBuf, errBuf.Length);
        if (enc == 0)
        {
            var err = ReadUtf8Z(errBuf);
            throw new InvalidOperationException(
                $"Failed to create {_codecId} hardware encoder ({w}x{h}@{fps}): {err}");
        }
        var infoBuf = new byte[160];
        var infoLen = Native.GetEncoderInfo(enc, infoBuf, infoBuf.Length);
        var info = infoLen > 0 ? Encoding.UTF8.GetString(infoBuf, 0, infoLen) : (_isNvEnc ? "NVENC" : (_isAmf ? "AMF" : "MFT HW"));
        return new HardwareViewEncoder(enc, _codecId, w, h, fps, initialBitrate, info);
    }

    /// <summary>
    /// Prepares up to 8 views from the shared D3D11 stereo texture under a single D3D11 lock,
    /// single fence wait, single KeyedMutex acquire/release, and single GPU flush.
    /// </summary>
    public int PrepareD3D11SharedBatch(
        string sharedHandleName,
        string? fenceHandleName,
        ulong fenceValue,
        ReadOnlySpan<HardwareBatchViewPrep> views)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (views.IsEmpty || views.Length > 8) return -1;
        Span<Native.NativeBatchViewPrep> nativeViews = stackalloc Native.NativeBatchViewPrep[views.Length];
        for (var i = 0; i < views.Length; i++)
        {
            var v = views[i];
            var h = v.Encoder.NativeHandle;
            if (h == 0) return -1;
            nativeViews[i] = new Native.NativeBatchViewPrep
            {
                Enc = h,
                SrcX = v.SrcX,
                SrcY = v.SrcY,
                SrcW = v.SrcW,
                SrcH = v.SrcH,
            };
        }
        return Native.PrepareD3D11SharedBatch(
            _device, sharedHandleName, fenceHandleName, fenceValue, ref nativeViews[0], views.Length);
    }

    public void StartEncodeGpuViewBatch(
        GpuCanvas canvas,
        ReadOnlySpan<VideoGpuViewBatchItem> items,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0)
    {
        throw new NotSupportedException(
            "HardwareVideoEncoderBackend encodes via D3D11 shared handles or BGRA buffers, not Vulkan GpuCanvas.");
    }

    public IReadOnlyList<string> ReportPerformanceStats(bool reset = true) => Array.Empty<string>();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_device != 0)
        {
            Native.DestroyDevice(_device);
            _device = 0;
        }
    }

    private static void EnsureDllResolver()
    {
        if (Interlocked.Exchange(ref s_resolverRegistered, 1) != 0)
            return;

        NativeLibrary.SetDllImportResolver(typeof(HardwareVideoEncoderBackend).Assembly, ResolveHwCodecDll);
    }

    private static nint ResolveHwCodecDll(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
            return 0;

        // 1. Check alongside the executable / app base directory (installer & published builds).
        var baseDir = AppContext.BaseDirectory;
        var direct = Path.Combine(baseDir, "pyrolinkvr_hwcodec.dll");
        if (File.Exists(direct) && NativeLibrary.TryLoad(direct, out var handle))
            return handle;

        // 2. Walk up to repo root and check codec\build-pc\bin\pyrolinkvr_hwcodec.dll (dev tree).
        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "codec", "build-pc", "bin", "pyrolinkvr_hwcodec.dll");
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out handle))
                return handle;
        }

        return 0;
    }

    private static string ReadUtf8Z(byte[] buf)
    {
        var len = Array.IndexOf(buf, (byte)0);
        if (len < 0) len = buf.Length;
        return len == 0 ? string.Empty : Encoding.UTF8.GetString(buf, 0, len);
    }

    internal static class Native
    {
        [DllImport(DllName, EntryPoint = "hwenc_create_device", CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint CreateDevice(byte[] errBuf, int errCap);

        [DllImport(DllName, EntryPoint = "hwenc_create_device_for_luid", CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint CreateDeviceForLuid(byte[] targetLuid8b, byte[] errBuf, int errCap);

        [DllImport(DllName, EntryPoint = "hwenc_destroy_device", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void DestroyDevice(nint dev);

        [DllImport(DllName, EntryPoint = "hwenc_get_adapter_name", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int GetAdapterName(nint dev, byte[] outBuf, int outCap);

        [DllImport(DllName, EntryPoint = "hwenc_get_adapter_luid", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int GetAdapterLuid(nint dev, byte[] outLuid8b);

        [DllImport(DllName, EntryPoint = "hwenc_is_nvenc", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int IsNvEnc(nint dev);

        [DllImport(DllName, EntryPoint = "hwenc_is_amf", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int IsAmf(nint dev);

        [DllImport(DllName, EntryPoint = "hwenc_supports_codec", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SupportsCodec(nint dev, int codecId);

        [DllImport(DllName, EntryPoint = "hwenc_supports_10bit", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Supports10Bit(nint dev, int codecId);

        [DllImport(DllName, EntryPoint = "hwenc_get_device_id", CallingConvention = CallingConvention.Cdecl)]
        internal static extern uint GetDeviceId(nint dev);

        [DllImport(DllName, EntryPoint = "hwenc_get_encoder_engines", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int GetEncoderEngines(nint dev, int codecId);

        [DllImport(DllName, EntryPoint = "hwenc_get_fence_diag", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int GetFenceDiag(nint dev, byte[] outBuf, int outCap);

        [DllImport(DllName, EntryPoint = "hwenc_invalidate_shared_cache", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void InvalidateSharedCache(nint dev);

        [DllImport(DllName, EntryPoint = "hwenc_create_encoder", CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint CreateEncoder(
            nint dev, int codecId, int width, int height, int fps, int initialBitrateBps, int isFocus, int tenBit,
            byte[] errBuf, int errCap);

        [DllImport(DllName, EntryPoint = "hwenc_destroy_encoder", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void DestroyEncoder(nint enc);

        [DllImport(DllName, EntryPoint = "hwenc_request_keyframe", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void RequestKeyframe(nint enc);

        [DllImport(DllName, EntryPoint = "hwenc_invalidate_ref_frames", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int InvalidateRefFrames(nint enc, ulong lastGoodFrameIdx);

        [DllImport(DllName, EntryPoint = "hwenc_set_foveated_qp_map", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetFoveatedQpMap(nint enc, float centerU, float centerV, float innerRadius, int maxDelta);

        [DllImport(DllName, EntryPoint = "hwenc_set_stereo_warped_qp_map", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetStereoWarpedQpMap(
            nint enc, float leftAx, float leftAy, float rightAx, float rightAy,
            float foveaFracX, float foveaFracY, float densityX, float densityY, int maxDelta);

        [DllImport(DllName, EntryPoint = "hwenc_set_bitrate", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetBitrate(nint enc, int bitrateBps);

        [DllImport(DllName, EntryPoint = "hwenc_set_pre_encode_sharpen", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPreEncodeSharpen(nint enc, float strength);

        [DllImport(DllName, EntryPoint = "hwenc_set_hybrid_periph_mask", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetHybridPeriphMask(
            nint enc, int enableHam, int enableCore, float coreX0, float coreY0, float coreX1, float coreY1);

        [DllImport(DllName, EntryPoint = "hwenc_get_encoder_info", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int GetEncoderInfo(nint enc, byte[] outBuf, int outCap);

        [DllImport(DllName, EntryPoint = "hwenc_is_async", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int IsAsync(nint enc);

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeBatchViewPrep
        {
            public nint Enc;
            public int SrcX;
            public int SrcY;
            public int SrcW;
            public int SrcH;
        }

        [DllImport(DllName, EntryPoint = "hwenc_prepare_d3d11_shared_batch", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        internal static extern int PrepareD3D11SharedBatch(
            nint dev,
            string sharedHandleName,
            string? fenceHandleName,
            ulong fenceValue,
            ref NativeBatchViewPrep views,
            int viewCount);

        [DllImport(DllName, EntryPoint = "hwenc_encode_prepared", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int EncodePrepared(
            nint enc,
            int targetBitrateBps,
            ref byte outBuf,
            int outCap,
            out int outIsKeyframe);

        [DllImport(DllName, EntryPoint = "hwenc_encode_d3d11_shared", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        internal static extern int EncodeD3D11Shared(
            nint enc,
            string sharedHandleName,
            string? fenceHandleName,
            ulong fenceValue,
            int srcX, int srcY, int srcW, int srcH,
            int targetBitrateBps,
            ref byte outBuf, int outCap,
            out int outIsKeyframe);

        [DllImport(DllName, EntryPoint = "hwenc_encode_bgra", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int EncodeBgra(
            nint enc,
            ref byte bgra, int bgraWidth, int bgraHeight, int bgraStride,
            int srcX, int srcY, int srcW, int srcH,
            int targetBitrateBps,
            ref byte outBuf, int outCap,
            out int outIsKeyframe);

        [DllImport(DllName, EntryPoint = "hwenc_prepare_d3d11_foveated_stereo", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        internal static extern int PrepareD3D11FoveatedStereo(
            nint enc,
            string sharedHandleName, string? fenceHandleName, ulong fenceValue,
            float leftAx, float leftAy, float rightAx, float rightAy,
            float foveaFracX, float foveaFracY, float densityX, float densityY);

        [DllImport(DllName, EntryPoint = "hwenc_prepare_d3d11_foveated_stereo_slot", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        internal static extern int PrepareD3D11FoveatedStereoSlot(
            nint enc, int slot,
            string sharedHandleName, string? fenceHandleName, ulong fenceValue,
            float leftAx, float leftAy, float rightAx, float rightAy,
            float foveaFracX, float foveaFracY, float densityX, float densityY);

        [DllImport(DllName, EntryPoint = "hwenc_submit_prepared_async", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SubmitPreparedAsync(nint enc, int slot, int targetBitrateBps);

        [DllImport(DllName, EntryPoint = "hwenc_finish_async", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        internal static extern int FinishAsync(
            nint enc, int slot, int targetBitrateBps,
            string? fenceHandleName, ulong fenceValue,
            ref byte outBuf, int outCap,
            out int outIsKeyframe,
            out double outFenceWaitMs,
            out double outWarpMs,
            out double outEncodeMs);

        [DllImport(DllName, EntryPoint = "hwenc_encode_bgra_foveated_stereo", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int EncodeBgraFoveatedStereo(
            nint enc,
            ref byte bgra, int bgraWidth, int bgraHeight, int bgraStride,
            float leftAx, float leftAy, float rightAx, float rightAy,
            float foveaFracX, float foveaFracY, float densityX, float densityY,
            int targetBitrateBps,
            ref byte outBuf, int outCap,
            out int outIsKeyframe);

        [DllImport(DllName, EntryPoint = "hwenc_benchmark_warmup", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BenchmarkWarmup(
            nint enc, int srcStereoW, int srcStereoH, int targetBitrateBps, int timedFrames, out double outMedianMs);
    }
}

/// <summary>
/// Describes one view sub-rectangle for <see cref="HardwareVideoEncoderBackend.PrepareD3D11SharedBatch"/>.
/// </summary>
public readonly record struct HardwareBatchViewPrep(
    HardwareViewEncoder Encoder, int SrcX, int SrcY, int SrcW, int SrcH);

/// <summary>
/// Per-view hardware encoder instance (H.264 / HEVC / AV1).
/// </summary>
public sealed class HardwareViewEncoder : IVideoViewEncoder
{
    private nint _handle;
    private readonly object _lock = new();
    private readonly int _initialBitrateBps;
    private bool _disposed;

    internal HardwareViewEncoder(nint handle, VideoCodecId codecId, int width, int height, int configuredFps, int initialBitrateBps, string encoderInfo)
    {
        _handle = handle;
        CodecId = codecId;
        Width = width;
        Height = height;
        ConfiguredFps = configuredFps;
        _initialBitrateBps = initialBitrateBps;
        EncoderInfo = encoderInfo;
    }

    internal nint NativeHandle
    {
        get { lock (_lock) return _disposed ? 0 : _handle; }
    }

    public VideoCodecId CodecId { get; }
    public int Width { get; }
    public int Height { get; }
    public int ConfiguredFps { get; }
    public bool IsInterFrame => true;
    public string EncoderInfo { get; }

    public void RequestKeyframe()
    {
        lock (_lock)
        {
            if (_disposed || _handle == 0) return;
            HardwareVideoEncoderBackend.Native.RequestKeyframe(_handle);
        }
    }

    /// <summary>
    /// Invalidates lost reference frames on HEVC/AV1 NVENC sessions without forcing a full IDR spike.
    /// Returns true if reference invalidation succeeded; callers should fall back to <see cref="RequestKeyframe"/> otherwise.
    /// </summary>
    public bool TryInvalidateRefFrames(ulong lastGoodFrameIdx)
    {
        lock (_lock)
        {
            if (_disposed || _handle == 0) return false;
            return HardwareVideoEncoderBackend.Native.InvalidateRefFrames(_handle, lastGoodFrameIdx) != 0;
        }
    }

    /// <summary>
    /// Updates the radial per-CTU QP delta map (<c>NV_ENC_QP_MAP_DELTA</c>) so CBR rate control
    /// allocates more bits inside <paramref name="innerRadius"/> around (<paramref name="centerU"/>, <paramref name="centerV"/>).
    /// </summary>
    public void SetFoveatedQpMap(float centerU = 0.5f, float centerV = 0.5f, float innerRadius = 0.35f, int maxDelta = -1)
    {
        lock (_lock)
        {
            if (_disposed || _handle == 0) return;
            HardwareVideoEncoderBackend.Native.SetFoveatedQpMap(_handle, centerU, centerV, innerRadius, maxDelta);
        }
    }

    public void SetStereoWarpedQpMap(
        float leftAx, float leftAy, float rightAx, float rightAy,
        float foveaFrac, float densityX, float densityY, int maxDelta = -1, float? foveaFracY = null)
    {
        lock (_lock)
        {
            if (_disposed || _handle == 0) return;
            HardwareVideoEncoderBackend.Native.SetStereoWarpedQpMap(
                _handle, leftAx, leftAy, rightAx, rightAy, foveaFrac, foveaFracY ?? foveaFrac, densityX, densityY, maxDelta);
        }
    }

    public void SetPreEncodeSharpen(float strength)
    {
        lock (_lock)
        {
            if (_disposed || _handle == 0) return;
            HardwareVideoEncoderBackend.Native.SetPreEncodeSharpen(_handle, Math.Clamp(strength, 0f, 0.40f));
        }
    }

    public void SetHybridPeriphMask(bool enableHam, bool enableCore, float coreX0, float coreY0, float coreX1, float coreY1)
    {
        lock (_lock)
        {
            if (_disposed || _handle == 0) return;
            try
            {
                HardwareVideoEncoderBackend.Native.SetHybridPeriphMask(
                    _handle, enableHam ? 1 : 0, enableCore ? 1 : 0,
                    coreX0, coreY0, coreX1, coreY1);
            }
            catch (EntryPointNotFoundException)
            {
                // Older native DLL without static HAM/core lowpass support.
            }
        }
    }

    public bool IsAsync
    {
        get
        {
            lock (_lock)
            {
                if (_disposed || _handle == 0) return false;
                return HardwareVideoEncoderBackend.Native.IsAsync(_handle) != 0;
            }
        }
    }

    public int PrepareD3D11FoveatedStereo(
        string sharedHandleName, string? fenceHandleName, ulong fenceValue,
        float leftAx, float leftAy, float rightAx, float rightAy,
        float foveaFrac, float densityX, float densityY, float? foveaFracY = null)
    {
        lock (_lock)
        {
            if (_disposed || _handle == 0) return -1;
            return HardwareVideoEncoderBackend.Native.PrepareD3D11FoveatedStereo(
                _handle, sharedHandleName, fenceHandleName, fenceValue,
                leftAx, leftAy, rightAx, rightAy, foveaFrac, foveaFracY ?? foveaFrac, densityX, densityY);
        }
    }

    public int PrepareD3D11FoveatedStereoSlot(
        int slot,
        string sharedHandleName, string? fenceHandleName, ulong fenceValue,
        float leftAx, float leftAy, float rightAx, float rightAy,
        float foveaFrac, float densityX, float densityY, float? foveaFracY = null)
    {
        nint h;
        lock (_lock)
        {
            if (_disposed || _handle == 0) return -1;
            h = _handle;
        }
        return HardwareVideoEncoderBackend.Native.PrepareD3D11FoveatedStereoSlot(
            h, slot, sharedHandleName, fenceHandleName, fenceValue,
            leftAx, leftAy, rightAx, rightAy, foveaFrac, foveaFracY ?? foveaFrac, densityX, densityY);
    }

    public int SubmitPreparedAsync(int slot, int targetBitrateBps)
    {
        nint h;
        lock (_lock)
        {
            if (_disposed || _handle == 0) return -1;
            h = _handle;
        }
        return HardwareVideoEncoderBackend.Native.SubmitPreparedAsync(h, slot, targetBitrateBps);
    }

    public int FinishAsync(
        int slot, int targetBitrateBps,
        string? fenceHandleName, ulong fenceValue,
        byte[] destination, int destinationOffset,
        out bool isKeyframe, out double fenceWaitMs, out double warpMs, out double encodeMs)
    {
        isKeyframe = false;
        fenceWaitMs = 0.0;
        warpMs = 0.0;
        encodeMs = 0.0;
        nint h;
        lock (_lock)
        {
            if (_disposed || _handle == 0) return -1;
            h = _handle;
        }
        var cap = destination.Length - destinationOffset;
        if (cap <= 0) return -1;
        var written = HardwareVideoEncoderBackend.Native.FinishAsync(
            h, slot, targetBitrateBps, fenceHandleName, fenceValue,
            ref destination[destinationOffset], cap,
            out var kf, out fenceWaitMs, out warpMs, out encodeMs);
        isKeyframe = kf != 0;
        return written;
    }

    public int EncodeBgraFoveatedStereo(
        byte[] bgra, int bgraWidth, int bgraHeight, int bgraStride,
        float leftAx, float leftAy, float rightAx, float rightAy,
        float foveaFrac, float densityX, float densityY,
        int targetBitrateBps, byte[] destination, int destinationOffset, out bool isKeyframe,
        float? foveaFracY = null)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var cap = destination.Length - destinationOffset;
            if (cap <= 0 || bgra.Length == 0)
            {
                isKeyframe = false;
                return -1;
            }
            var written = HardwareVideoEncoderBackend.Native.EncodeBgraFoveatedStereo(
                _handle,
                ref bgra[0], bgraWidth, bgraHeight, bgraStride,
                leftAx, leftAy, rightAx, rightAy, foveaFrac, foveaFracY ?? foveaFrac, densityX, densityY,
                targetBitrateBps,
                ref destination[destinationOffset], cap,
                out var kf);
            isKeyframe = kf != 0;
            return written;
        }
    }

    public bool TryBenchmarkWarmup(int targetBitrateBps, int timedFrames, out double medianMs, int srcStereoWidth = 0, int srcStereoHeight = 0)
    {
        medianMs = 0.0;
        lock (_lock)
        {
            if (_disposed || _handle == 0) return false;
            var bps = targetBitrateBps > 0 ? targetBitrateBps : _initialBitrateBps;
            return HardwareVideoEncoderBackend.Native.BenchmarkWarmup(_handle, srcStereoWidth, srcStereoHeight, bps, timedFrames, out medianMs) == 0;
        }
    }

    public void Warmup()
    {
        // Prime GPU HLSL warp shaders + NVENC/AMF silicon with 1 untimed IDR frame so
        // Frame 1 of live VR never pays cold shader/encoder initialization latency.
        if (Width >= 128 && Height >= 64)
        {
            TryBenchmarkWarmup(_initialBitrateBps, timedFrames: 0, out _);
        }
    }

    public int EncodePrepared(
        int targetBitrateBps,
        byte[] destination,
        int destinationOffset,
        out bool isKeyframe)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var cap = destination.Length - destinationOffset;
            var written = HardwareVideoEncoderBackend.Native.EncodePrepared(
                _handle,
                targetBitrateBps,
                ref destination[destinationOffset], cap,
                out var kf);
            isKeyframe = kf != 0;
            return written;
        }
    }

    public int EncodeD3D11Shared(
        string sharedHandleName,
        string? fenceHandleName,
        ulong fenceValue,
        int srcX, int srcY, int srcW, int srcH,
        int targetBitrateBps,
        byte[] destination,
        int destinationOffset,
        out bool isKeyframe)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var cap = destination.Length - destinationOffset;
            var written = HardwareVideoEncoderBackend.Native.EncodeD3D11Shared(
                _handle,
                sharedHandleName,
                fenceHandleName,
                fenceValue,
                srcX, srcY, srcW, srcH,
                targetBitrateBps,
                ref destination[destinationOffset], cap,
                out var kf);
            isKeyframe = kf != 0;
            return written;
        }
    }

    public int EncodeBgra(
        byte[] bgra,
        int bgraWidth,
        int bgraHeight,
        int bgraStride,
        int srcX, int srcY, int srcW, int srcH,
        int targetBitrateBps,
        byte[] destination,
        int destinationOffset,
        out bool isKeyframe)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var cap = destination.Length - destinationOffset;
            var written = HardwareVideoEncoderBackend.Native.EncodeBgra(
                _handle,
                ref bgra[0], bgraWidth, bgraHeight, bgraStride,
                srcX, srcY, srcW, srcH,
                targetBitrateBps,
                ref destination[destinationOffset], cap,
                out var kf);
            isKeyframe = kf != 0;
            return written;
        }
    }

    public EncodedFrame Encode(ReadOnlySpan<byte> luma, ReadOnlySpan<byte> chroma, int maxBitstreamBytes, int packetSizeBytes)
        => throw new NotSupportedException("Use EncodeD3D11Shared or EncodeBgra for HardwareViewEncoder.");

    public int EncodeGpuViewInto(
        GpuCanvas canvas, int sourceOffsetX, int sourceOffsetY, int maxBitstreamBytes, int packetSizeBytes,
        byte[] destination, int destinationOffset, int sourceWidth = 0, int sourceHeight = 0,
        GpuExternalFence? acquireFence = null, ulong acquireFenceValue = 0)
        => throw new NotSupportedException("Use EncodeD3D11Shared or EncodeBgra for HardwareViewEncoder.");

    public int WaitAndPreparePacketize(int packetSizeBytes) => 0;
    public int ComputeCriticalPackets(int minCoarseLevel, int packetSizeBytes) => 0;
    public int PacketizePreparedInto(int numPackets, int maxBitstreamBytes, int packetSizeBytes, byte[] destination, int destinationOffset) => 0;

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_handle != 0)
            {
                HardwareVideoEncoderBackend.Native.DestroyEncoder(_handle);
                _handle = 0;
            }
        }
    }
}
