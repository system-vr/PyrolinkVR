namespace PyrolinkVR.Codec;

/// <summary>
/// A frame resident on the codec's GPU, uploaded once, ready to encode repeatedly.
/// </summary>
/// <remarks>
/// <para>
/// This is the container the zero-copy path needs and the reason it exists: the codec's
/// CPU entry point allocates a device image and copies the plane across PCIe on *every*
/// frame, which measured at ~39× the cost of the encode it wraps (19.46 ms versus
/// 0.500 ms for 4K).
/// </para>
/// <para>
/// Two resident forms are supported, matching the codec's two encode paths:
/// </para>
/// <list type="bullet">
/// <item><b>NV12 planes</b> (<see cref="Upload"/>) — one <c>R8</c> luma image plus one
/// <c>R8G8</c> chroma image. Encoded whole with <see cref="CodecEncoder.EncodeGpu"/>.
/// This is the measured path.</item>
/// <item><b>RGB(A) surface</b> (<see cref="UploadRgb"/>) — one full-extent image of the
/// captured desktop, encoded at an arbitrary sub-rectangle with
/// <see cref="CodecEncoder.EncodeGpuView"/>. The codec performs the crop <em>and</em>
/// the BT.709 conversion in a single dispatch, which removes any CPU colour convert and
/// any per-view copy from the capture hand-off.</item>
/// </list>
/// <para>
/// The image is immutable after construction. A real streaming pipeline swaps in a new
/// canvas per captured frame (double-buffered), keeping the upload off the encode's
/// critical path.
/// </para>
/// </remarks>
public sealed class GpuCanvas : IDisposable
{
    private readonly GpuPlane _plane;
    private readonly GpuPlane? _chroma;
    private bool _disposed;

    private GpuCanvas(GpuPlane plane, GpuPlane? chroma, int width, int height, bool isRgb)
    {
        _plane = plane;
        _chroma = chroma;
        Width = width;
        Height = height;
        IsRgb = isRgb;
    }

    /// <summary>Canvas width in pixels — luma width for NV12, surface width for RGB.</summary>
    public int Width { get; }

    /// <summary>Canvas height in pixels — luma height for NV12, surface height for RGB.</summary>
    public int Height { get; }

    /// <summary>Whether this canvas carries an RGB(A) surface rather than NV12 planes.</summary>
    public bool IsRgb { get; }

    /// <summary>
    /// Uploads one NV12 frame to the device.
    /// </summary>
    /// <param name="device">A device created with <see cref="CodecDevice.CreateForGpuEncoding"/>.</param>
    /// <param name="width">Luma width. Must be even.</param>
    /// <param name="height">Luma height. Must be even.</param>
    /// <param name="luma">Luma plane, <c>width × height</c> bytes.</param>
    /// <param name="interleavedCbCr">Interleaved CbCr, <c>width × height / 2</c> bytes.</param>
    public static GpuCanvas Upload(
        CodecDevice device,
        int width,
        int height,
        ReadOnlySpan<byte> luma,
        ReadOnlySpan<byte> interleavedCbCr)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 2);
        if ((width & 1) != 0 || (height & 1) != 0)
            throw new ArgumentException("4:2:0 requires even dimensions", nameof(width));

        var context = device.Gpu;

        var lumaPlane = GpuPlane.Create(context, width, height, Vulkan.VK_FORMAT_R8_UNORM, luma);
        try
        {
            // One R8G8 image holds both chroma planes; the encoder's views pick R and G.
            var chromaPlane = GpuPlane.Create(context, width / 2, height / 2, Vulkan.VK_FORMAT_R8G8_UNORM, interleavedCbCr);
            return new GpuCanvas(lumaPlane, chromaPlane, width, height, isRgb: false);
        }
        catch
        {
            lumaPlane.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Uploads one RGBA or BGRA surface to the device for the scaled encode path.
    /// </summary>
    /// <remarks>
    /// Vulkan has no BGRA-with-UNORM-and-sRGB-cast distinction worth making here: the
    /// codec's colour conversion operates on the sampled tuple, so channel order must be
    /// R,G,B,A. A captured DXGI surface is BGRA, so either swizzle it on upload or ask
    /// this to reorder — <paramref name="bgra"/> does the latter, which costs one pass
    /// over the pixels at upload time and nothing per frame.
    /// </remarks>
    /// <param name="bgra">Treat the source bytes as B,G,R,A and reorder to R,G,B,A.</param>
    /// <param name="sourceIsSrgb">
    /// Mark the image sRGB. The codec samples it as the UNORM equivalent either way, so
    /// this only affects how a validation layer would describe it.
    /// </param>
    public static GpuCanvas UploadRgb(
        CodecDevice device,
        int width,
        int height,
        ReadOnlySpan<byte> pixels,
        bool bgra = true,
        bool sourceIsSrgb = true)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);

        var expected = width * height * 4;
        if (pixels.Length < expected)
            throw new ArgumentException($"surface needs {expected} bytes, got {pixels.Length}", nameof(pixels));

        var format = sourceIsSrgb ? Vulkan.VK_FORMAT_R8G8B8A8_SRGB : Vulkan.VK_FORMAT_R8G8B8A8_UNORM;

        var source = pixels.Length == expected ? pixels : pixels[..expected];
        if (bgra)
        {
            var reordered = new byte[expected];
            for (var i = 0; i < expected; i += 4)
            {
                reordered[i] = source[i + 2];
                reordered[i + 1] = source[i + 1];
                reordered[i + 2] = source[i];
                reordered[i + 3] = source[i + 3];
            }
            source = reordered;
        }

        var plane = GpuPlane.Create(device.Gpu, width, height, format, source, textureCapable: true);
        return new GpuCanvas(plane, chroma: null, width, height, isRgb: true);
    }

    /// <summary>
    /// Uploads a BGRA surface in its native channel order, with no CPU reordering.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A captured DXGI surface is BGRA. <see cref="UploadRgb"/> with <c>bgra: true</c> swaps
    /// every pixel to RGBA on the CPU, which at 3440×1440 is a 20 MB byte-by-byte pass on
    /// the frame's critical path. Vulkan can describe the surface as
    /// <c>B8G8R8A8</c> instead and the sampler presents R,G,B,A to the shader regardless of
    /// storage order, so the swap is free.
    /// </para>
    /// <para>
    /// Refresh with <c>UpdateRgb(pixels, bgra: false)</c>: the bytes are already in the
    /// image's own order, so the update is a straight copy.
    /// </para>
    /// </remarks>
    public static GpuCanvas UploadBgra(
        CodecDevice device,
        int width,
        int height,
        ReadOnlySpan<byte> pixels,
        bool sourceIsSrgb = true)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);

        var expected = width * height * 4;
        if (pixels.Length < expected)
            throw new ArgumentException($"surface needs {expected} bytes, got {pixels.Length}", nameof(pixels));

        var format = sourceIsSrgb ? Vulkan.VK_FORMAT_B8G8R8A8_SRGB : Vulkan.VK_FORMAT_B8G8R8A8_UNORM;
        var plane = GpuPlane.Create(device.Gpu, width, height, format, pixels[..expected], textureCapable: true);
        return new GpuCanvas(plane, chroma: null, width, height, isRgb: true);
    }

    /// <summary>
    /// Imports a D3D11 shared BGRA texture by its named NT handle (<c>Local\...</c>) for
    /// zero-copy GPU encoding.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">
    /// The platform has no D3D11 shared textures to import.
    /// </exception>
    /// <remarks>
    /// D3D11 external memory is a Windows-only Vulkan extension, so this throws rather than
    /// letting a Linux build reach <c>vkCreateImage</c> with a handle type the driver will
    /// reject. The caller's zero-copy path is already Windows-only; this makes that explicit
    /// instead of implicit.
    /// </remarks>
    public static GpuCanvas ImportD3D11Texture(
        CodecDevice device,
        int width,
        int height,
        string namedNtHandle,
        bool sourceIsSrgb = true,
        byte[]? expectedAdapterLuid = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentException.ThrowIfNullOrEmpty(namedNtHandle);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Zero-copy D3D11 texture import needs Windows; use the CPU upload path instead.");
        }

        var format = sourceIsSrgb ? Vulkan.VK_FORMAT_B8G8R8A8_SRGB : Vulkan.VK_FORMAT_B8G8R8A8_UNORM;
        var plane = GpuPlane.ImportWin32D3D11Texture(device.Gpu, width, height, format, namedNtHandle, expectedAdapterLuid);
        return new GpuCanvas(plane, chroma: null, width, height, isRgb: true);
    }

    /// <summary>
    /// Imports a Linux DMA-BUF or OPAQUE_FD shared texture into Vulkan for zero-copy GPU encoding.
    /// </summary>
    public static GpuCanvas ImportLinuxFdTexture(
        CodecDevice device,
        int width,
        int height,
        int fd,
        bool isDmaBuf = true,
        ulong drmModifier = 0x00FFFFFFFFFFFFFFUL,
        uint offset = 0,
        uint rowPitch = 0,
        bool isRgbOrder = false,
        bool sourceIsSrgb = false,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(fd);
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException(
                "Zero-copy Linux FD texture import requires Linux.");
        }

        var format = isRgbOrder
            ? (sourceIsSrgb ? Vulkan.VK_FORMAT_R8G8B8A8_SRGB : Vulkan.VK_FORMAT_R8G8B8A8_UNORM)
            : (sourceIsSrgb ? Vulkan.VK_FORMAT_B8G8R8A8_SRGB : Vulkan.VK_FORMAT_B8G8R8A8_UNORM);
        var plane = GpuPlane.ImportLinuxFdTexture(
            device.Gpu, width, height, format, fd, isDmaBuf, drmModifier, offset, rowPitch,
            acquireFence, acquireFenceValue);
        return new GpuCanvas(plane, chroma: null, width, height, isRgb: true);
    }

    /// <summary>
    /// Replaces this RGB canvas's pixels without reallocating anything.
    /// </summary>
    /// <remarks>
    /// The capture loop's per-frame entry point. <see cref="UploadRgb"/> builds a new image
    /// and staging buffer and allocates a reordered copy of the whole surface, which is
    /// right for a one-shot upload and wrong for a stream: at 3440×1440 that is a 20 MB
    /// allocation and copy every frame. This reuses the image and a persistently mapped
    /// staging buffer, and folds the BGRA→RGBA swap into the write to mapped memory.
    /// </remarks>
    /// <param name="bgra">Treat the source as B,G,R,A and swap channels during the copy.</param>
    public void UpdateRgb(ReadOnlySpan<byte> pixels, bool bgra = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsRgb)
            throw new InvalidOperationException("This canvas carries NV12 planes; UpdateRgb needs an RGB surface from UploadRgb.");

        _plane.UpdateInPlace(pixels, reorderBgra: bgra);
    }

    internal NativeImageView LumaView
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _plane.View(swizzle: Vulkan.VK_COMPONENT_SWIZZLE_IDENTITY);
        }
    }

    /// <summary>The RGB surface view the scaled encode path samples.</summary>
    internal NativeImageView RgbView
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IsRgb)
                throw new InvalidOperationException("This canvas carries NV12 planes, not an RGB surface. Use UploadRgb.");
            return _plane.TextureView();
        }
    }

    /// <summary>Test-only: the uploaded plane, for readback assertions.</summary>
    internal GpuPlane LumaPlane => _plane;

    /// <summary>Test-only: the uploaded chroma image, for readback assertions.</summary>
    internal GpuPlane? ChromaPlane => _chroma;

    internal NativeImageView ChromaView(bool swizzleR)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_chroma is null)
            throw new InvalidOperationException("This canvas carries an RGB surface, not NV12 chroma planes.");
        return _chroma.View(swizzle: swizzleR ? Vulkan.VK_COMPONENT_SWIZZLE_R : Vulkan.VK_COMPONENT_SWIZZLE_G);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _chroma?.Dispose();
        _plane.Dispose();
    }
}