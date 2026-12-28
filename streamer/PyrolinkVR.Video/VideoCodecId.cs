namespace PyrolinkVR.Video;

/// <summary>
/// Wire-level video codec identifier negotiated between streamer and headset client.
/// Numeric values are stable across releases and match the native C++ <c>VideoCodecId</c> enum.
/// </summary>
public enum VideoCodecId : byte
{
    /// <summary>PyroWave intra-frame GPU wavelet codec (default).</summary>
    PyroWave = 0,

    /// <summary>H.264 / AVC ultra-low-latency hardware codec (non-default option).</summary>
    H264 = 1,

    /// <summary>H.265 / HEVC ultra-low-latency hardware codec (non-default option).</summary>
    Hevc = 2,

    /// <summary>AV1 ultra-low-latency hardware codec (non-default option).</summary>
    Av1 = 3,

    /// <summary>Hybrid foveated mode: 1x packed stereo HEVC periphery (View 0) + 2x PyroWave focus (Views 2 &amp; 3).</summary>
    HybridHevcPyroWave = 4,
}

/// <summary>
/// Static capability descriptor for a <see cref="VideoCodecId"/> so transport, ABR,
/// foveated scheduling, and UI layers can adapt cleanly without hardcoding codec checks.
/// </summary>
public sealed record VideoCodecCapabilities(
    VideoCodecId CodecId,
    string DisplayName,
    string ShortName,
    bool IsInterFrame,
    bool SupportsPartialPrefixDecode,
    bool SupportsFoveatedMultiView,
    bool SupportsDynamicRoi,
    bool SupportsConditionalReplenishment,
    bool SupportsWaveletProfile,
    bool SupportsChroma444,
    bool Supports10Bit);

/// <summary>
/// Canonical metadata and capability lookup for all supported and planned video codecs.
/// </summary>
public static class VideoCodecCatalog
{
    public static readonly VideoCodecCapabilities PyroWave = new(
        CodecId: VideoCodecId.PyroWave,
        DisplayName: "PyroWave",
        ShortName: "PyroWave",
        IsInterFrame: false,
        SupportsPartialPrefixDecode: true,
        SupportsFoveatedMultiView: true,
        SupportsDynamicRoi: true,
        SupportsConditionalReplenishment: true,
        SupportsWaveletProfile: true,
        SupportsChroma444: true,
        Supports10Bit: false);

    public static readonly VideoCodecCapabilities H264 = new(
        CodecId: VideoCodecId.H264,
        DisplayName: "H.264",
        ShortName: "H.264",
        IsInterFrame: true,
        SupportsPartialPrefixDecode: false,
        SupportsFoveatedMultiView: true,
        SupportsDynamicRoi: false,
        SupportsConditionalReplenishment: false,
        SupportsWaveletProfile: false,
        SupportsChroma444: false,
        Supports10Bit: false);

    public static readonly VideoCodecCapabilities Hevc = new(
        CodecId: VideoCodecId.Hevc,
        DisplayName: "HEVC (H.265)",
        ShortName: "HEVC",
        IsInterFrame: true,
        SupportsPartialPrefixDecode: false,
        SupportsFoveatedMultiView: true,
        SupportsDynamicRoi: false,
        SupportsConditionalReplenishment: false,
        SupportsWaveletProfile: false,
        SupportsChroma444: false,
        Supports10Bit: true);

    public static readonly VideoCodecCapabilities Av1 = new(
        CodecId: VideoCodecId.Av1,
        DisplayName: "AV1",
        ShortName: "AV1",
        IsInterFrame: true,
        SupportsPartialPrefixDecode: false,
        SupportsFoveatedMultiView: true,
        SupportsDynamicRoi: false,
        SupportsConditionalReplenishment: false,
        SupportsWaveletProfile: false,
        SupportsChroma444: false,
        Supports10Bit: true);

    public static readonly VideoCodecCapabilities HybridHevcPyroWave = new(
        CodecId: VideoCodecId.HybridHevcPyroWave,
        DisplayName: "Hybrid (Default)",
        ShortName: "Hybrid",
        IsInterFrame: false,
        SupportsPartialPrefixDecode: true,
        SupportsFoveatedMultiView: true,
        SupportsDynamicRoi: true,
        SupportsConditionalReplenishment: true,
        SupportsWaveletProfile: true,
        SupportsChroma444: true,
        Supports10Bit: true);

    public static bool IsHybrid(VideoCodecId codecId) => codecId == VideoCodecId.HybridHevcPyroWave;

    public static bool IsViewInterFrame(VideoCodecId codecId, int viewIndex) => codecId switch
    {
        VideoCodecId.HybridHevcPyroWave => viewIndex == 0,
        VideoCodecId.H264 or VideoCodecId.Hevc or VideoCodecId.Av1 => true,
        _ => false,
    };

    public static VideoCodecCapabilities GetCapabilities(VideoCodecId codecId) => codecId switch
    {
        VideoCodecId.PyroWave => PyroWave,
        VideoCodecId.H264 => H264,
        VideoCodecId.Hevc => Hevc,
        VideoCodecId.Av1 => Av1,
        VideoCodecId.HybridHevcPyroWave => HybridHevcPyroWave,
        _ => PyroWave,
    };

    public static VideoCodecId ParseOrDefault(string? value, VideoCodecId fallback = VideoCodecId.PyroWave)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        return value.Trim().ToLowerInvariant() switch
        {
            "pyrowave" or "wavelet" => VideoCodecId.PyroWave,
            "h264" or "h.264" or "avc" => VideoCodecId.H264,
            "hevc" or "h265" or "h.265" => VideoCodecId.Hevc,
            "av1" => VideoCodecId.Av1,
            "hybrid" or "hybrid-hevc" or "hybridhevcpyrowave" or "hybrid_hevc_pyrowave" => VideoCodecId.HybridHevcPyroWave,
            _ => fallback,
        };
    }

    public static string ToConfigString(VideoCodecId codecId) => codecId switch
    {
        VideoCodecId.H264 => "h264",
        VideoCodecId.Hevc => "hevc",
        VideoCodecId.Av1 => "av1",
        VideoCodecId.HybridHevcPyroWave => "hybrid",
        _ => "pyrowave",
    };
}
