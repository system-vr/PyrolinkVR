using PyrolinkVR.Codec;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode.Codecs;

/// <summary>
/// Composite PC video encoder backend for <see cref="VideoCodecId.HybridHevcPyroWave"/>:
/// encodes View 0 (packed side-by-side stereo full-FOV periphery) on D3D11 + NVENC/AMF/MFT HEVC
/// while encoding Views 2 &amp; 3 (eye-tracked focus tiles) on Vulkan AsyncCompute PyroWave in parallel.
/// </summary>
public sealed class HybridFoveatedEncoderBackend : IVideoEncoderBackend
{
    private bool _disposed;

    public HybridFoveatedEncoderBackend(bool preferAsyncCompute = true, byte[]? targetAdapterLuid = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Hybrid HEVC + PyroWave encoding is only supported on Windows.");

        HardwareVideoEncoderBackend? hevc = null;
        PyroWaveEncoderBackend? pw = null;
        try
        {
            hevc = new HardwareVideoEncoderBackend(VideoCodecId.Hevc, targetAdapterLuid);
            var matchedLuid = targetAdapterLuid ?? hevc.AdapterLuid;
            pw = new PyroWaveEncoderBackend(CodecDevice.CreateForGpuEncoding(preferAsyncCompute: preferAsyncCompute, deviceLuid: matchedLuid));
            HevcPeriph = hevc;
            PyroWave = pw;
        }
        catch
        {
            pw?.Dispose();
            hevc?.Dispose();
            throw;
        }
    }

    public HardwareVideoEncoderBackend HevcPeriph { get; }
    public PyroWaveEncoderBackend PyroWave { get; }
    public CodecDevice? Device => PyroWave.Device;

    public VideoCodecId CodecId => VideoCodecId.HybridHevcPyroWave;
    public VideoCodecCapabilities Capabilities => VideoCodecCatalog.HybridHevcPyroWave;
    public bool SupportsGpuEncoding => PyroWave.SupportsGpuEncoding && HevcPeriph.SupportsGpuEncoding;
    public bool SupportsLogQuantCompact1 => PyroWave.SupportsLogQuantCompact1;
    public bool Supports10Bit => HevcPeriph.Supports10Bit;
    public string? GpuDeviceName => PyroWave.GpuDeviceName ?? HevcPeriph.GpuDeviceName;
    public string GlobalComputePriorityName => $"{HevcPeriph.GlobalComputePriorityName} + {PyroWave.GlobalComputePriorityName}";

    public IVideoViewEncoder CreateViewEncoder(VideoViewEncoderConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return config.IsFocus
            ? PyroWave.CreateViewEncoder(config)
            : HevcPeriph.CreateViewEncoder(config);
    }

    public void StartEncodeGpuViewBatch(
        GpuCanvas canvas,
        ReadOnlySpan<VideoGpuViewBatchItem> items,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        PyroWave.StartEncodeGpuViewBatch(canvas, items, acquireFence, acquireFenceValue);
    }

    public IReadOnlyList<string> ReportPerformanceStats(bool reset = false)
    {
        if (_disposed) return [];
        return PyroWave.ReportPerformanceStats(reset);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { HevcPeriph.Dispose(); } catch { }
        try { PyroWave.Dispose(); } catch { }
    }
}
