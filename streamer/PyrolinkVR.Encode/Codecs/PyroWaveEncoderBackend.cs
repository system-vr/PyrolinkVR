using PyrolinkVR.Codec;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode.Codecs;

/// <summary>
/// Zero-overhead <see cref="IVideoViewEncoder"/> adapter over PyroWave's native
/// <see cref="CodecEncoder"/>. Implements <see cref="IPyroWaveViewTuning"/> for
/// wavelet-specific RDO, ROI, and Conditional Replenishment controls.
/// </summary>
public sealed class PyroWaveViewEncoder : IVideoViewEncoder, IPyroWaveViewTuning
{
    private readonly CodecEncoder _inner;

    public PyroWaveViewEncoder(CodecEncoder inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    internal CodecEncoder Inner => _inner;

    public VideoCodecId CodecId => VideoCodecId.PyroWave;
    public int Width => _inner.Width;
    public int Height => _inner.Height;
    public bool IsInterFrame => false;

    public void RequestKeyframe()
    {
        // PyroWave is strictly intra-frame; every frame is independently decodable.
    }

    public void Warmup() => _inner.Warmup();

    public EncodedFrame Encode(
        ReadOnlySpan<byte> luma,
        ReadOnlySpan<byte> chroma,
        int maxBitstreamBytes,
        int packetSizeBytes) =>
        _inner.Encode(luma, chroma, maxBitstreamBytes, packetSizeBytes);

    public int EncodeGpuViewInto(
        GpuCanvas canvas,
        int sourceOffsetX,
        int sourceOffsetY,
        int maxBitstreamBytes,
        int packetSizeBytes,
        byte[] destination,
        int destinationOffset,
        int sourceWidth = 0,
        int sourceHeight = 0,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0) =>
        _inner.EncodeGpuViewInto(
            canvas, sourceOffsetX, sourceOffsetY, maxBitstreamBytes, packetSizeBytes,
            destination, destinationOffset, sourceWidth, sourceHeight, acquireFence, acquireFenceValue);

    public int WaitAndPreparePacketize(int packetSizeBytes) =>
        _inner.WaitAndPreparePacketize(packetSizeBytes);

    public int ComputeCriticalPackets(int minCoarseLevel, int packetSizeBytes) =>
        _inner.ComputeCriticalPackets(minCoarseLevel, packetSizeBytes);

    public int PacketizePreparedInto(
        int numPackets,
        int maxBitstreamBytes,
        int packetSizeBytes,
        byte[] destination,
        int destinationOffset) =>
        _inner.PacketizePreparedInto(numPackets, maxBitstreamBytes, packetSizeBytes, destination, destinationOffset);

    public void SetYCoCg(bool enabled) => _inner.SetYCoCg(enabled);

    public void SetLogQuantCompact1(bool enabled) => _inner.SetLogQuantCompact1(enabled);

    public void SetConditionalReplenishment(bool enabled) => _inner.SetConditionalReplenishment(enabled);

    public void SetEfficiencyTuning(
        uint minRdoBucket = 20u,
        float level0HfDeadzone = 0.0f,
        float periphHfOuterScale = 1.0f,
        float periphChromaOuterScale = 1.0f) =>
        _inner.SetEfficiencyTuning(minRdoBucket, level0HfDeadzone, periphHfOuterScale, periphChromaOuterScale);

    public void ClearSpatialRoi() => _inner.ClearSpatialRoi();

    public void SetFocusRoi(
        float centerX,
        float centerY,
        float radiusX = 0.55f,
        float radiusY = 0.55f,
        float centerWeight = 1.00f,
        float edgeWeight = 0.28f) =>
        _inner.SetFocusRoi(centerX, centerY, radiusX, radiusY, centerWeight, edgeWeight);

    public void SetPeripheralDonutRoi(
        float focusLeft,
        float focusTop,
        float focusRight,
        float focusBottom,
        float coreWeight = 0.04f,
        float borderWeight = 1.00f,
        float outerWeight = 0.20f,
        float outerSpan = 0.24f) =>
        _inner.SetPeripheralDonutRoi(
            focusLeft, focusTop, focusRight, focusBottom,
            coreWeight, borderWeight, outerWeight, outerSpan);

    public void Dispose() => _inner.Dispose();
}

/// <summary>
/// <see cref="IVideoEncoderBackend"/> implementation backed by PyroWave's Vulkan
/// <see cref="CodecDevice"/>.
/// </summary>
public sealed class PyroWaveEncoderBackend : IVideoEncoderBackend
{
    private readonly CodecDevice _device;
    private CodecEncoder.GpuViewBatchItem[] _batchScratch = new CodecEncoder.GpuViewBatchItem[4];

    public PyroWaveEncoderBackend(CodecDevice device)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
    }

    /// <summary>
    /// Exposes the underlying <see cref="CodecDevice"/> for zero-copy <see cref="GpuCanvas"/>
    /// import until hardware codecs share a generic GPU surface abstraction.
    /// </summary>
    internal CodecDevice Device => _device;

    public VideoCodecId CodecId => VideoCodecId.PyroWave;
    public VideoCodecCapabilities Capabilities => VideoCodecCatalog.PyroWave;
    public bool SupportsGpuEncoding => _device.SupportsGpuEncoding;
    public bool SupportsLogQuantCompact1 => _device.SupportsLogQuantCompact1;
    public bool Supports10Bit => false;
    public string? GpuDeviceName => _device.GpuDeviceName;
    public string GlobalComputePriorityName => _device.GlobalComputePriorityName;

    public IVideoViewEncoder CreateViewEncoder(VideoViewEncoderConfig config)
    {
        var chroma = config.Chroma444
            ? PyrowaveChromaSubsampling.Chroma444
            : PyrowaveChromaSubsampling.Chroma420;
        var wavelet = config.UseCdf97Wavelet
            ? PyrowaveWavelet.Cdf97
            : PyrowaveWavelet.Cdf53;
        var raw = CodecEncoder.Create(_device, config.Width, config.Height, chroma, wavelet);
        if (config.UseLogQuantCompact1)
            raw.SetLogQuantCompact1(true);
        if (config.UseConditionalReplenishment)
            raw.SetConditionalReplenishment(true);
        return new PyroWaveViewEncoder(raw);
    }

    public void StartEncodeGpuViewBatch(
        GpuCanvas canvas,
        ReadOnlySpan<VideoGpuViewBatchItem> items,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0)
    {
        if (items.IsEmpty) return;
        if (_batchScratch.Length < items.Length)
            _batchScratch = new CodecEncoder.GpuViewBatchItem[items.Length];
        var nativeItems = _batchScratch.AsSpan(0, items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (item.Encoder is not PyroWaveViewEncoder pw)
                throw new ArgumentException($"Expected {nameof(PyroWaveViewEncoder)} in batch item {i}.", nameof(items));
            nativeItems[i] = new CodecEncoder.GpuViewBatchItem(
                pw.Inner, item.SourceOffsetX, item.SourceOffsetY, item.MaxBitstreamBytes,
                item.SourceWidth, item.SourceHeight, item.ForceLinearFiltering);
        }
        CodecEncoder.StartEncodeGpuViewBatch(canvas, nativeItems, acquireFence, acquireFenceValue);
    }

    public IReadOnlyList<string> ReportPerformanceStats(bool reset = true) =>
        _device.ReportPerformanceStats(reset);

    public void Dispose() => _device.Dispose();
}
