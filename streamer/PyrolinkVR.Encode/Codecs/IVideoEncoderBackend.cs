using PyrolinkVR.Codec;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode.Codecs;

/// <summary>
/// One view item submitted as part of a batched GPU encode pass via
/// <see cref="IVideoEncoderBackend.StartEncodeGpuViewBatch"/>.
/// </summary>
public readonly record struct VideoGpuViewBatchItem(
    IVideoViewEncoder Encoder,
    int SourceOffsetX,
    int SourceOffsetY,
    int MaxBitstreamBytes,
    int SourceWidth = 0,
    int SourceHeight = 0,
    bool ForceLinearFiltering = false);

/// <summary>
/// Creation parameters for a single encoded view (either full-frame mono/stereo or one
/// of the four foveated streaming views).
/// </summary>
public readonly record struct VideoViewEncoderConfig(
    int Width,
    int Height,
    bool Chroma444 = false,
    bool UseCdf97Wavelet = false,
    bool UseLogQuantCompact1 = false,
    bool UseConditionalReplenishment = false,
    int TargetFps = 90,
    bool TenBit = false,
    int InitialBitrateBps = 50_000_000,
    bool IsFocus = true);

/// <summary>
/// Optional PyroWave-specific RDO/ROI/wavelet tuning hooks exposed by
/// <see cref="PyroWaveViewEncoder"/>. Hardware inter-frame codecs (H.264 / HEVC / AV1)
/// do not need to implement this interface.
/// </summary>
public interface IPyroWaveViewTuning
{
    void SetYCoCg(bool enabled);
    void SetLogQuantCompact1(bool enabled);
    void SetConditionalReplenishment(bool enabled);
    void SetEfficiencyTuning(
        uint minRdoBucket = 20u,
        float level0HfDeadzone = 0.0f,
        float periphHfOuterScale = 1.0f,
        float periphChromaOuterScale = 1.0f);
    void ClearSpatialRoi();
    void SetFocusRoi(
        float centerX,
        float centerY,
        float radiusX = 0.55f,
        float radiusY = 0.55f,
        float centerWeight = 1.00f,
        float edgeWeight = 0.28f);
    void SetPeripheralDonutRoi(
        float focusLeft,
        float focusTop,
        float focusRight,
        float focusBottom,
        float coreWeight = 0.04f,
        float borderWeight = 1.00f,
        float outerWeight = 0.20f,
        float outerSpan = 0.24f);
}

/// <summary>
/// Codec-agnostic single-view video encoder contract.
/// PyroWave wraps <see cref="CodecEncoder"/> with zero extra allocations; future H.264,
/// HEVC, and AV1 backends (NVENC / AMF / QuickSync / Vulkan Video) implement this same
/// contract plus <see cref="RequestKeyframe"/> for inter-frame recovery.
/// </summary>
public interface IVideoViewEncoder : IDisposable
{
    VideoCodecId CodecId { get; }
    int Width { get; }
    int Height { get; }
    bool IsInterFrame { get; }

    /// <summary>
    /// Requests an immediate IDR / keyframe on the next encode call (no-op for intra-frame codecs).
    /// </summary>
    void RequestKeyframe();

    /// <summary>
    /// Compiles GPU pipelines and warms allocator pools on a neutral input before live streaming.
    /// </summary>
    void Warmup();

    /// <summary>
    /// Encodes one CPU NV12 frame into a fresh <see cref="EncodedFrame"/> (fallback path).
    /// </summary>
    EncodedFrame Encode(
        ReadOnlySpan<byte> luma,
        ReadOnlySpan<byte> chroma,
        int maxBitstreamBytes,
        int packetSizeBytes);

    /// <summary>
    /// Synchronously encodes one GPU canvas view directly into <paramref name="destination"/>.
    /// </summary>
    int EncodeGpuViewInto(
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
        ulong acquireFenceValue = 0);

    /// <summary>
    /// Waits on the in-flight GPU encode fence and prepares the encoded bitstream for packetization.
    /// </summary>
    int WaitAndPreparePacketize(int packetSizeBytes);

    /// <summary>
    /// Returns the number of leading critical-priority packets (e.g. coarse LL wavelet bands);
    /// returns 0 for codecs without progressive band ordering.
    /// </summary>
    int ComputeCriticalPackets(int minCoarseLevel, int packetSizeBytes);

    /// <summary>
    /// Writes the prepared bitstream into <paramref name="destination"/> starting at
    /// <paramref name="destinationOffset"/> and returns the exact payload byte length.
    /// </summary>
    int PacketizePreparedInto(
        int numPackets,
        int maxBitstreamBytes,
        int packetSizeBytes,
        byte[] destination,
        int destinationOffset);
}

/// <summary>
/// Codec-agnostic GPU encoder backend owning device-level resources and creating
/// per-view <see cref="IVideoViewEncoder"/> instances.
/// </summary>
public interface IVideoEncoderBackend : IDisposable
{
    VideoCodecId CodecId { get; }
    VideoCodecCapabilities Capabilities { get; }
    bool SupportsGpuEncoding { get; }
    bool SupportsLogQuantCompact1 { get; }
    bool Supports10Bit { get; }
    string? GpuDeviceName { get; }
    string GlobalComputePriorityName { get; }

    /// <summary>
    /// Creates a new per-view encoder configured with <paramref name="config"/>.
    /// </summary>
    IVideoViewEncoder CreateViewEncoder(VideoViewEncoderConfig config);

    /// <summary>
    /// Submits a batch of views against a shared GPU canvas in a single GPU queue submit.
    /// </summary>
    void StartEncodeGpuViewBatch(
        GpuCanvas canvas,
        ReadOnlySpan<VideoGpuViewBatchItem> items,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0);

    /// <summary>
    /// Returns optional per-stage GPU profiling lines (empty if unsupported by backend).
    /// </summary>
    IReadOnlyList<string> ReportPerformanceStats(bool reset = true);
}
