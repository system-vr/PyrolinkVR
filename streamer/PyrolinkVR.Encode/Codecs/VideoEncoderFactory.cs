using PyrolinkVR.Codec;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode.Codecs;

/// <summary>
/// Central factory for creating an <see cref="IVideoEncoderBackend"/> from a requested
/// <see cref="VideoCodecId"/>. Supports PyroWave (default) plus Windows D3D11/Media Foundation
/// hardware H.264, HEVC (H.265), and AV1 low-latency encoders.
/// </summary>
public static class VideoEncoderFactory
{
    public static IVideoEncoderBackend Create(
        VideoCodecId codecId,
        bool preferAsyncCompute = true,
        byte[]? preferredAdapterLuid = null) => codecId switch
    {
        VideoCodecId.PyroWave => new PyroWaveEncoderBackend(
            CodecDevice.CreateForGpuEncoding(preferAsyncCompute: preferAsyncCompute, deviceLuid: preferredAdapterLuid)),
        VideoCodecId.H264 => new HardwareVideoEncoderBackend(VideoCodecId.H264, preferredAdapterLuid),
        VideoCodecId.Hevc => new HardwareVideoEncoderBackend(VideoCodecId.Hevc, preferredAdapterLuid),
        VideoCodecId.Av1 => new HardwareVideoEncoderBackend(VideoCodecId.Av1, preferredAdapterLuid),
        VideoCodecId.HybridHevcPyroWave => OperatingSystem.IsWindows() && HardwareVideoEncoderBackend.IsCodecSupported(VideoCodecId.Hevc)
            ? new HybridFoveatedEncoderBackend(preferAsyncCompute: preferAsyncCompute, targetAdapterLuid: preferredAdapterLuid)
            : new PyroWaveEncoderBackend(CodecDevice.CreateForGpuEncoding(preferAsyncCompute: preferAsyncCompute, deviceLuid: preferredAdapterLuid)),
        _ => throw new ArgumentOutOfRangeException(nameof(codecId), codecId, "Unknown video codec."),
    };

    public static bool IsImplemented(VideoCodecId codecId) => codecId switch
    {
        VideoCodecId.PyroWave => true,
        VideoCodecId.H264 or VideoCodecId.Hevc or VideoCodecId.Av1 or VideoCodecId.HybridHevcPyroWave => OperatingSystem.IsWindows(),
        _ => false,
    };

    public static bool IsSupportedOnThisMachine(VideoCodecId codecId) => codecId switch
    {
        VideoCodecId.PyroWave => true,
        VideoCodecId.H264 or VideoCodecId.Hevc or VideoCodecId.Av1 => HardwareVideoEncoderBackend.IsCodecSupported(codecId),
        VideoCodecId.HybridHevcPyroWave => OperatingSystem.IsWindows() && HardwareVideoEncoderBackend.IsCodecSupported(VideoCodecId.Hevc),
        _ => false,
    };
}
