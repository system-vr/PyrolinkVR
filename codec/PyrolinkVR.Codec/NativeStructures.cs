using System.Runtime.InteropServices;

namespace PyrolinkVR.Codec;

/// <summary>
/// Results returned by the native codec. Mirrors <c>pyrowave_result</c> in
/// <c>codec/vendor/pyrowave.h</c>; the numeric values are the ABI.
/// </summary>
public enum PyrowaveResult
{
    Success = 0,
    Timeout = 1,
    ErrorGeneric = -1,
    ErrorInvalidArgument = -2,
    ErrorOutOfHostMemory = -3,
    ErrorOutOfDeviceMemory = -4,
    ErrorNoVulkan = -5,
    ErrorNotImplemented = -6,
    ErrorUnsupportedExternalHandle = -7,
    ErrorFailedExternalHandle = -8,
}

/// <summary>Mirrors <c>pyrowave_chroma_subsampling</c>.</summary>
public enum PyrowaveChromaSubsampling
{
    Chroma420 = 0,
    Chroma444 = 1,
}

/// <summary>Mirrors <c>pyrowave_wavelet</c>.</summary>
public enum PyrowaveWavelet
{
    Cdf97 = 0,
    Cdf53 = 1,
}

/// <summary>Mirrors <c>pyrowave_cpu_buffer_format</c>.</summary>
public enum PyrowaveCpuBufferFormat
{
    /// <summary>Two planes, Y then interleaved CbCr. Encoding only.</summary>
    Nv12 = 0,

    /// <summary>Three planes. The codec's native format.</summary>
    Yuv420p = 1,

    /// <summary>Three planes, full chroma. The codec's native format.</summary>
    Yuv444p = 2,
}

/// <summary>Mirrors <c>pyrowave_encoder_create_info</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeEncoderCreateInfo
{
    public IntPtr Device;
    public int Width;
    public int Height;
    public PyrowaveChromaSubsampling Chroma;
    public PyrowaveWavelet Wavelet;
}

/// <summary>Mirrors <c>pyrowave_decoder_create_info</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeDecoderCreateInfo
{
    public IntPtr Device;
    public int Width;
    public int Height;
    public PyrowaveChromaSubsampling Chroma;
    public byte FragmentPath;
    public PyrowaveWavelet Wavelet;
}

/// <summary>Mirrors <c>pyrowave_rate_control</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeRateControl
{
    public nuint MaximumBitstreamSize;
}

/// <summary>Mirrors <c>pyrowave_image_view</c> (the header's single-plane view).</summary>
/// <remarks>
/// Field order follows the header exactly. The two <c>VkFormat</c>/<c>VkImageAspectFlagBits</c>
/// fields are 32-bit enums, and <c>VkComponentSwizzle</c>/<c>VkImageLayout</c> likewise.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeImageView
{
    public ulong Image;
    public uint Width;
    public uint Height;
    public int ImageFormat;
    public int ViewFormat;
    public uint MipLevel;
    public uint Layer;
    public uint Aspect;
    public int Swizzle;
    public int Layout;
}

/// <summary>Mirrors <c>pyrowave_gpu_buffers</c>: three plane views.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeGpuBuffers
{
    public NativeImageView Plane0;
    public NativeImageView Plane1;
    public NativeImageView Plane2;
}

/// <summary>Mirrors <c>pyrowave_scaled_encode_info</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeScaledEncodeInfo
{
    public NativeImageView View;
    public int InputColorSpace;
    public int OutputColorSpace;
    public int IntermediatePlaneFormat;
    public float YcbcrChromaMidpoint;
    public byte ForceLinearFiltering;
    public byte SkipDither;
    public nint CropRect;
}

/// <summary>Mirrors <c>VkRect2D</c>, which <c>pyrowave_scaled_encode_info</c> points at.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeRect2D
{
    public int OffsetX;
    public int OffsetY;
    public uint Width;
    public uint Height;
}

/// <summary>Mirrors <c>pyrowave_packet</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativePacket
{
    public nuint Offset;
    public nuint Size;
}

/// <summary>
/// Mirrors <c>pyrowave_cpu_buffer</c>. The native struct declares each field as a
/// three-element array; declaring them as separate fields here is layout-identical
/// and avoids <c>fixed</c> buffers, which would force the whole binding to be unsafe.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeCpuBuffer
{
    public IntPtr Data0;
    public IntPtr Data1;
    public IntPtr Data2;
    public nuint RowStride0;
    public nuint RowStride1;
    public nuint RowStride2;
    public nuint PlaneSize0;
    public nuint PlaneSize1;
    public nuint PlaneSize2;
    public int Width;
    public int Height;
    public PyrowaveCpuBufferFormat Format;
}

/// <summary>Mirrors <c>pyrowave_spatial_roi_mode</c>.</summary>
internal enum PyrowaveSpatialRoiMode : int
{
    None = 0,
    Focus = 1,
    PeripheralDonut = 2,
}

/// <summary>Mirrors <c>pyrowave_spatial_roi</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeSpatialRoi
{
    public PyrowaveSpatialRoiMode Mode;
    public float Rect0;
    public float Rect1;
    public float Rect2;
    public float Rect3;
    public float Weight0;
    public float Weight1;
    public float Weight2;
    public float Weight3;
}

/// <summary>Mirrors <c>pyrowave_efficiency_tuning</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeEfficiencyTuning
{
    public uint MinRdoBucket;
    public float Level0HfDeadzone;
    public float PeriphHfOuterScale;
    public float PeriphChromaOuterScale;
}

/// <summary>Mirrors <c>pyrowave_sync_point</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeSyncPoint
{
    public ulong Semaphore;
    public ulong Value;
}

/// <summary>Mirrors <c>pyrowave_gpu_sync_operation</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeGpuSyncOperation
{
    public nint Images;
    public nuint NumImages;
    public NativeSyncPoint Sync;
}