namespace PyrolinkVR.Codec;

/// <summary>
/// An image resident on the codec's VkDevice, in a layout the encoder can sample.
/// </summary>
/// <remarks>
/// <para>
/// Two shapes are supported, and they correspond to the codec's two encode paths:
/// </para>
/// <list type="bullet">
/// <item><c>R8_UNORM</c> at full extent — a luma plane.</item>
/// <item><c>R8G8_UNORM</c> at half extent — interleaved chroma for NV12 without a
/// scaler, with component swizzles selecting R and G as the two chroma planes. This is
/// what the codec header prescribes and it avoids a chroma-plane copy.</item>
/// <item><c>R8G8B8A8_UNORM</c> or <c>R8G8B8A8_SRGB</c> at full extent — an RGB(A)
/// surface for the <em>scaled</em> path, which performs the colour conversion itself.
/// This is the shape a captured desktop frame arrives in.</item>
/// </list>
/// <para>
/// Upload happens once, at construction. An encoder then samples the same image every
/// frame, which is exactly the measurement that produced 0.500 ms at 4K. Re-uploading
/// per frame is the mistake the CPU wrapper makes and costs ~39× as much.
/// </para>
/// </remarks>
internal sealed unsafe class GpuPlane : IDisposable
{
    private readonly GpuContext _context;
    private readonly ulong _image;
    private readonly ulong _memory;
    private readonly bool _hasMutableSrgbView;
        // Persistent upload staging for the in-place update path (UpdateInPlace). Created lazily
        // on the first update and kept mapped for the plane's lifetime, so refreshing a surface
        // every frame allocates nothing. Zero for one-shot planes (NV12 luma/chroma) that never
        // update. This is what separates the streaming path from the ~39x-slower per-frame
        // re-upload the CPU wrapper does.
        private ulong _stagingBuffer;
        private ulong _stagingMemory;
        private void* _mapped;
    private bool _disposed;

    private GpuPlane(GpuContext context, ulong image, ulong memory, int width, int height, int format, ulong textureCapableImage, bool hasMutableSrgbView = false)
    {
        _context = context;
        _image = image;
        _memory = memory;
        _hasMutableSrgbView = hasMutableSrgbView;
        Width = width;
        Height = height;
        Format = format;
        TextureCapableImage = textureCapableImage;
    }

    internal int Width { get; }

    internal int Height { get; }

    internal int Format { get; }

    /// <summary>
    /// The image to hand to the encoder when it needs <em>texture</em> usage.
    /// </summary>
    /// <remarks>
    /// Vulkan forbids one image from carrying both <c>SAMPLED_BIT</c> and
    /// <c>STORAGE_BIT</c> for non-YCbCr formats with more than one component, and the
    /// scaled encode path wants both (it samples the input and writes intermediate
    /// planes). The convention, taken from upstream's own interop test, is a second
    /// image with identical extent and memory but a different usage set. It is the same
    /// object when no second image was needed.
    /// </remarks>
    internal ulong TextureCapableImage { get; }

    /// <summary>Bytes per texel, derived from the format.</summary>
    internal int TexelSize => Format switch
    {
        Vulkan.VK_FORMAT_R8G8_UNORM => 2,
        Vulkan.VK_FORMAT_R8G8B8A8_UNORM or Vulkan.VK_FORMAT_R8G8B8A8_SRGB
            or Vulkan.VK_FORMAT_B8G8R8A8_UNORM or Vulkan.VK_FORMAT_B8G8R8A8_SRGB => 4,
        _ => 1,
    };

    private static bool IsSupportedFormat(int format) => format is
        Vulkan.VK_FORMAT_R8_UNORM or
        Vulkan.VK_FORMAT_R8G8_UNORM or
        Vulkan.VK_FORMAT_R8G8B8A8_UNORM or
        Vulkan.VK_FORMAT_R8G8B8A8_SRGB or
        Vulkan.VK_FORMAT_B8G8R8A8_UNORM or
        Vulkan.VK_FORMAT_B8G8R8A8_SRGB;

    /// <summary>
    /// Creates a device-local image, uploads <paramref name="source"/> once, and leaves
    /// it in <c>SHADER_READ_ONLY_OPTIMAL</c> — the only layout the encode path accepts.
    /// </summary>
    /// <param name="textureCapable">
    /// Also create the sampled+storage variant described by
    /// <see cref="TextureCapableImage"/>. Only the scaled path needs it, and it costs a
    /// second image object over the same memory, so it is opt-in.
    /// </param>
    internal static GpuPlane Create(
        GpuContext context,
        int width,
        int height,
        int format,
        ReadOnlySpan<byte> source,
        bool textureCapable = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!IsSupportedFormat(format))
            throw new ArgumentOutOfRangeException(nameof(format), "unsupported plane format");

        var texelSize = format switch
        {
            Vulkan.VK_FORMAT_R8G8_UNORM => 2,
            Vulkan.VK_FORMAT_R8G8B8A8_UNORM or Vulkan.VK_FORMAT_R8G8B8A8_SRGB
                or Vulkan.VK_FORMAT_B8G8R8A8_UNORM or Vulkan.VK_FORMAT_B8G8R8A8_SRGB => 4,
            _ => 1,
        };
        var expected = width * height * texelSize;
        if (source.Length < expected)
            throw new ArgumentException($"plane needs {expected} bytes, got {source.Length}", nameof(source));

        var usage = Vulkan.VK_IMAGE_USAGE_SAMPLED_BIT | Vulkan.VK_IMAGE_USAGE_TRANSFER_DST_BIT | 0x00000001u;
        // Storage usage is only legal for single-component formats, or for YCbCr. The
        // scaled path's input is RGB, so asking for storage there would be rejected.
        var canCarryStorage = format is Vulkan.VK_FORMAT_R8_UNORM or Vulkan.VK_FORMAT_R8G8_UNORM;
        if (canCarryStorage)
            usage |= Vulkan.VK_IMAGE_USAGE_STORAGE_BIT;

        ulong image = 0;
                var createInfo = CreateInfo(width, height, format, usage);
                var result = Vulkan.vkCreateImage(context.Device, &createInfo, 0, &image);
        if (result != Vulkan.VK_SUCCESS)
            throw new PyrowaveException(PyrowaveResult.ErrorOutOfDeviceMemory, $"vkCreateImage failed (VkResult {result})");

        ulong imageMemory = 0;
        ulong textureImage = 0;
        try
        {
            Vulkan.VkMemoryRequirements requirements;
            Vulkan.vkGetImageMemoryRequirements(context.Device, image, &requirements);

            var memoryType = context.FindMemoryType(requirements.MemoryTypeBits, Vulkan.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
            var allocateInfo = new Vulkan.VkMemoryAllocateInfo
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = memoryType,
            };
            result = Vulkan.vkAllocateMemory(context.Device, &allocateInfo, 0, &imageMemory);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorOutOfDeviceMemory, $"vkAllocateMemory (image) failed (VkResult {result})");

            result = Vulkan.vkBindImageMemory(context.Device, image, imageMemory, 0);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkBindImageMemory failed (VkResult {result})");

            if (textureCapable && !canCarryStorage)
            {
                var textureUsage = Vulkan.VK_IMAGE_USAGE_SAMPLED_BIT | Vulkan.VK_IMAGE_USAGE_STORAGE_BIT;
                                var textureCreateInfo = CreateInfo(width, height, format, textureUsage);
                                result = Vulkan.vkCreateImage(context.Device, &textureCreateInfo, 0, &textureImage);
                if (result != Vulkan.VK_SUCCESS)
                    throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkCreateImage (sampled+storage) failed (VkResult {result})");

                // Compatible image requirements are guaranteed by using the same format,
                // extent and tiling, so the same memory binds both.
                result = Vulkan.vkBindImageMemory(context.Device, textureImage, imageMemory, 0);
                if (result != Vulkan.VK_SUCCESS)
                    throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkBindImageMemory (sampled+storage) failed (VkResult {result})");
            }

            // Both images alias one memory but carry independent layout state, and the
            // scaled encode path samples the texture-capable one. Transitioning only the
            // first would leave the image the codec actually reads in UNDEFINED while its
            // view declares SHADER_READ_ONLY_OPTIMAL.
            Upload(context, image, textureImage, width, height, expected, source);

            return new GpuPlane(
                context, image, imageMemory, width, height, format,
                textureImage != 0 ? textureImage : image);
        }
        catch
        {
            if (textureImage != 0) Vulkan.vkDestroyImage(context.Device, textureImage, 0);
            if (imageMemory != 0) Vulkan.vkFreeMemory(context.Device, imageMemory, 0);
            if (image != 0) Vulkan.vkDestroyImage(context.Device, image, 0);
            throw;
        }
    }

    /// <summary>
    /// Imports a D3D11 shared texture by its named NT handle (<c>Local\...</c>) as a
    /// zero-copy <see cref="GpuPlane"/> in <c>SHADER_READ_ONLY_OPTIMAL</c>.
    /// </summary>
    /// <remarks>
    /// Windows-only by construction: <c>VK_EXTERNAL_MEMORY_HANDLE_TYPE_D3D11_TEXTURE_BIT</c>
    /// has no meaning on another platform, so the guard is here rather than only at the public
    /// entry point.
    /// </remarks>
    internal static GpuPlane ImportWin32D3D11Texture(
        GpuContext context,
        int width,
        int height,
        int format,
        string handleName)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!IsSupportedFormat(format))
            throw new ArgumentOutOfRangeException(nameof(format), "unsupported plane format");
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("D3D11 shared textures are Windows-only.");

        var externalInfo = new Vulkan.VkExternalMemoryImageCreateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO,
            HandleTypes = Vulkan.VK_EXTERNAL_MEMORY_HANDLE_TYPE_D3D11_TEXTURE_BIT,
        };
        var createInfo = CreateInfo(width, height, format, Vulkan.VK_IMAGE_USAGE_SAMPLED_BIT | 0x00000001u);
        createInfo.PNext = (nint)(&externalInfo);
        // Enable VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT on BGRA/RGBA UNORM textures so the scaler
        // can sample through an _SRGB view (hardware EOTF, skipping 65% of in-shader pow() ALU),
        // falling back cleanly to Flags = 0 if a driver rejects mutable external D3D11 images.
        var wantsSrgbView = format is Vulkan.VK_FORMAT_B8G8R8A8_UNORM or Vulkan.VK_FORMAT_R8G8B8A8_UNORM;
        var hasMutableSrgbView = false;

        ulong image = 0;
        var result = Vulkan.VK_SUCCESS;
        if (wantsSrgbView)
        {
            createInfo.Flags = Vulkan.VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT;
            result = Vulkan.vkCreateImage(context.Device, &createInfo, 0, &image);
            if (result == Vulkan.VK_SUCCESS)
            {
                hasMutableSrgbView = true;
            }
            else
            {
                createInfo.Flags = 0;
                result = Vulkan.vkCreateImage(context.Device, &createInfo, 0, &image);
            }
        }
        else
        {
            result = Vulkan.vkCreateImage(context.Device, &createInfo, 0, &image);
        }
        if (result != Vulkan.VK_SUCCESS)
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkCreateImage (external D3D11) failed (VkResult {result})");

        ulong imageMemory = 0;
        try
        {
            Vulkan.VkMemoryRequirements requirements;
            Vulkan.vkGetImageMemoryRequirements(context.Device, image, &requirements);

            var memoryType = context.FindMemoryType(requirements.MemoryTypeBits, Vulkan.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);

            var dedicatedInfo = new Vulkan.VkMemoryDedicatedAllocateInfo
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO,
                Image = image,
            };

            fixed (char* namePtr = handleName)
            {
                var importInfo = new Vulkan.VkImportMemoryWin32HandleInfoKHR
                {
                    SType = Vulkan.VK_STRUCTURE_TYPE_IMPORT_MEMORY_WIN32_HANDLE_INFO_KHR,
                    PNext = (nint)(&dedicatedInfo),
                    HandleType = Vulkan.VK_EXTERNAL_MEMORY_HANDLE_TYPE_D3D11_TEXTURE_BIT,
                    Handle = 0,
                    Name = (nint)namePtr,
                };

                var allocateInfo = new Vulkan.VkMemoryAllocateInfo
                {
                    SType = Vulkan.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                    PNext = (nint)(&importInfo),
                    AllocationSize = requirements.Size,
                    MemoryTypeIndex = memoryType,
                };
                result = Vulkan.vkAllocateMemory(context.Device, &allocateInfo, 0, &imageMemory);
                if (result != Vulkan.VK_SUCCESS)
                    throw new PyrowaveException(PyrowaveResult.ErrorOutOfDeviceMemory, $"vkAllocateMemory (import D3D11) failed (VkResult {result})");
            }

            result = Vulkan.vkBindImageMemory(context.Device, image, imageMemory, 0);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkBindImageMemory (import D3D11) failed (VkResult {result})");

            var barrier = new Vulkan.VkImageMemoryBarrier
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                OldLayout = Vulkan.VK_IMAGE_LAYOUT_UNDEFINED,
                NewLayout = Vulkan.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                SrcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
                Image = image,
                SubresourceRange = new Vulkan.VkImageSubresourceRange
                {
                    AspectMask = Vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = 0,
                    LayerCount = 1,
                },
                SrcAccessMask = 0,
                DstAccessMask = Vulkan.VK_ACCESS_SHADER_READ_BIT,
            };
            context.SubmitAndWait(&RecordTransitionToShaderReadOnly, &barrier);

            return new GpuPlane(context, image, imageMemory, width, height, format, image, hasMutableSrgbView);
        }
        catch
        {
            if (imageMemory != 0) Vulkan.vkFreeMemory(context.Device, imageMemory, 0);
            if (image != 0) Vulkan.vkDestroyImage(context.Device, image, 0);
            throw;
        }
    }

    /// <summary>
    /// Imports a Linux DMA-BUF or OPAQUE_FD shared texture into Vulkan as a zero-copy
    /// <see cref="GpuPlane"/> in <c>SHADER_READ_ONLY_OPTIMAL</c>.
    /// </summary>
    internal static GpuPlane ImportLinuxFdTexture(
        GpuContext context,
        int width,
        int height,
        int format,
        int fd,
        bool isDmaBuf,
        ulong drmModifier,
        uint offset,
        uint rowPitch,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!IsSupportedFormat(format))
            throw new ArgumentOutOfRangeException(nameof(format), "unsupported plane format");
        if (fd < 0)
            throw new ArgumentOutOfRangeException(nameof(fd), "file descriptor must be non-negative");
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("DMA-BUF / OPAQUE_FD import is Linux-only.");

        const ulong InvalidDrmModifier = 0x00FFFFFFFFFFFFFFUL;
        var useExplicitModifier = isDmaBuf && drmModifier != InvalidDrmModifier && rowPitch > 0;
        var handleType = isDmaBuf
            ? Vulkan.VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT
            : Vulkan.VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;

        var layout = new Vulkan.VkSubresourceLayout
        {
            Offset = offset,
            Size = 0,
            RowPitch = rowPitch,
            ArrayPitch = 0,
            DepthPitch = 0,
        };
        var modInfo = new Vulkan.VkImageDrmFormatModifierExplicitCreateInfoEXT
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_IMAGE_DRM_FORMAT_MODIFIER_EXPLICIT_CREATE_INFO_EXT,
            DrmFormatModifier = drmModifier,
            DrmFormatModifierPlaneCount = 1,
            PPlaneLayouts = (nint)(&layout),
        };
        var externalInfo = new Vulkan.VkExternalMemoryImageCreateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO,
            PNext = useExplicitModifier ? (nint)(&modInfo) : 0,
            HandleTypes = handleType,
        };
        var imageUsage = isDmaBuf
            ? (Vulkan.VK_IMAGE_USAGE_SAMPLED_BIT | 0x00000001u)
            : (Vulkan.VK_IMAGE_USAGE_SAMPLED_BIT | 0x00000001u | 0x00000010u);
        var createInfo = CreateInfo(width, height, format, imageUsage);
        createInfo.PNext = (nint)(&externalInfo);
        if (useExplicitModifier)
            createInfo.Tiling = Vulkan.VK_IMAGE_TILING_DRM_FORMAT_MODIFIER_EXT;

        ulong image = 0;
        var result = Vulkan.vkCreateImage(context.Device, &createInfo, 0, &image);
        if (result != Vulkan.VK_SUCCESS)
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkCreateImage (external FD) failed (VkResult {result})");

        ulong imageMemory = 0;
        var dupFd = GpuContext.LinuxFd.Dup(fd);
        if (dupFd < 0)
        {
            Vulkan.vkDestroyImage(context.Device, image, 0);
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, "dup() on external memory FD failed");
        }

        try
        {
            Vulkan.VkMemoryRequirements requirements;
            Vulkan.vkGetImageMemoryRequirements(context.Device, image, &requirements);

            uint memoryType;
            try
            {
                memoryType = context.FindMemoryType(requirements.MemoryTypeBits, Vulkan.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
            }
            catch (PyrowaveException)
            {
                memoryType = context.FindMemoryType(requirements.MemoryTypeBits, 0);
            }

            var dedicatedInfo = new Vulkan.VkMemoryDedicatedAllocateInfo
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO,
                Image = image,
            };
            var importInfo = new Vulkan.VkImportMemoryFdInfoKHR
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_IMPORT_MEMORY_FD_INFO_KHR,
                PNext = (nint)(&dedicatedInfo),
                HandleType = handleType,
                Fd = dupFd,
            };
            var allocateInfo = new Vulkan.VkMemoryAllocateInfo
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                PNext = (nint)(&importInfo),
                AllocationSize = requirements.Size,
                MemoryTypeIndex = memoryType,
            };

            result = Vulkan.vkAllocateMemory(context.Device, &allocateInfo, 0, &imageMemory);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorOutOfDeviceMemory, $"vkAllocateMemory (import FD) failed (VkResult {result})");

            // Vulkan took ownership of dupFd on successful vkAllocateMemory.
            dupFd = -1;

            result = Vulkan.vkBindImageMemory(context.Device, image, imageMemory, 0);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkBindImageMemory (import FD) failed (VkResult {result})");

            var barrier = new Vulkan.VkImageMemoryBarrier
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                OldLayout = Vulkan.VK_IMAGE_LAYOUT_UNDEFINED,
                NewLayout = Vulkan.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                SrcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
                Image = image,
                SubresourceRange = new Vulkan.VkImageSubresourceRange
                {
                    AspectMask = Vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = 0,
                    LayerCount = 1,
                },
                SrcAccessMask = 0,
                DstAccessMask = Vulkan.VK_ACCESS_SHADER_READ_BIT,
            };
            context.SubmitAndWait(
                &RecordTransitionToShaderReadOnly,
                &barrier,
                waitSemaphore: acquireFence?.Semaphore ?? 0,
                waitValue: acquireFenceValue);

            return new GpuPlane(context, image, imageMemory, width, height, format, image);
        }
        catch
        {
            if (dupFd >= 0) GpuContext.LinuxFd.Close(dupFd);
            if (imageMemory != 0) Vulkan.vkFreeMemory(context.Device, imageMemory, 0);
            if (image != 0) Vulkan.vkDestroyImage(context.Device, image, 0);
            throw;
        }
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static void RecordTransitionToShaderReadOnly(nint commandBuffer, void* state)
    {
        var barrier = (Vulkan.VkImageMemoryBarrier*)state;
        Vulkan.vkCmdPipelineBarrier(
            commandBuffer,
            Vulkan.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
            Vulkan.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            0, 0, (nint)0, 0, (nint)0, 1, barrier);
    }

    private static Vulkan.VkImageCreateInfo CreateInfo(int width, int height, int format, uint usage) => new()
    {
        SType = Vulkan.VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
        ImageType = Vulkan.VK_IMAGE_TYPE_2D,
        Format = format,
        Extent = new Vulkan.VkExtent3D { Width = (uint)width, Height = (uint)height, Depth = 1 },
        MipLevels = 1,
        ArrayLayers = 1,
        Samples = Vulkan.VK_SAMPLE_COUNT_1_BIT,
        Tiling = Vulkan.VK_IMAGE_TILING_OPTIMAL,
        Usage = usage,
        SharingMode = Vulkan.VK_SHARING_MODE_EXCLUSIVE,
        InitialLayout = Vulkan.VK_IMAGE_LAYOUT_UNDEFINED,
    };

    /// <summary>
    /// Copies host bytes into a staging buffer, then into the image, and transitions the
    /// image to the sampled-only layout the encoder requires.
    /// </summary>
    private static void Upload(GpuContext context, ulong image, ulong textureImage, int width, int height, int byteCount, ReadOnlySpan<byte> source)
    {
        var bufferInfo = new Vulkan.VkBufferCreateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
            Size = (ulong)byteCount,
            Usage = Vulkan.VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
            SharingMode = Vulkan.VK_SHARING_MODE_EXCLUSIVE,
        };

        ulong staging = 0;
        var result = Vulkan.vkCreateBuffer(context.Device, &bufferInfo, 0, &staging);
        if (result != Vulkan.VK_SUCCESS)
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkCreateBuffer failed (VkResult {result})");

        ulong stagingMemory = 0;
        try
        {
            Vulkan.VkMemoryRequirements requirements;
            Vulkan.vkGetBufferMemoryRequirements(context.Device, staging, &requirements);

            // HOST_VISIBLE | HOST_COHERENT rather than HOST_VISIBLE | DEVICE_LOCAL: the
            // spec guarantees a coherent host-visible type exists, whereas device-local
            // host-visible memory is usually *not* coherent and then needs an explicit
            // vkFlushMappedMemoryRanges. Omitting that flush is silent — the GPU reads
            // zeros and the encode succeeds with a flat frame — so the upload path
            // deliberately picks the type that cannot make that mistake. This is a
            // one-time upload, so the bandwidth difference is irrelevant.
            var hostVisible = context.FindMemoryType(
                requirements.MemoryTypeBits,
                Vulkan.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | Vulkan.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);

            var allocateInfo = new Vulkan.VkMemoryAllocateInfo
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = hostVisible,
            };
            result = Vulkan.vkAllocateMemory(context.Device, &allocateInfo, 0, &stagingMemory);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorOutOfDeviceMemory, $"vkAllocateMemory (staging) failed (VkResult {result})");

            result = Vulkan.vkBindBufferMemory(context.Device, staging, stagingMemory, 0);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkBindBufferMemory failed (VkResult {result})");

            void* mapped = null;
            result = Vulkan.vkMapMemory(context.Device, stagingMemory, 0, (ulong)byteCount, 0, &mapped);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkMapMemory failed (VkResult {result})");

            fixed (byte* sourcePtr = source)
                Buffer.MemoryCopy(sourcePtr, mapped, byteCount, byteCount);
            Vulkan.vkUnmapMemory(context.Device, stagingMemory);

            var upload = new UploadState
            {
                Barrier = new Vulkan.VkImageMemoryBarrier
                {
                    SType = Vulkan.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                    OldLayout = Vulkan.VK_IMAGE_LAYOUT_UNDEFINED,
                    NewLayout = Vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    SrcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
                    Image = image,
                    SubresourceRange = new Vulkan.VkImageSubresourceRange
                    {
                        AspectMask = Vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
                        BaseMipLevel = 0,
                        LevelCount = 1,
                        BaseArrayLayer = 0,
                        LayerCount = 1,
                    },
                    DstAccessMask = Vulkan.VK_ACCESS_TRANSFER_WRITE_BIT,
                },
                Copy = new Vulkan.VkBufferImageCopy
                {
                    ImageSubresource = new Vulkan.VkImageSubresourceLayers
                    {
                        AspectMask = Vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
                        MipLevel = 0,
                        BaseArrayLayer = 0,
                        LayerCount = 1,
                    },
                    ImageExtent = new Vulkan.VkExtent3D { Width = (uint)width, Height = (uint)height, Depth = 1 },
                },
                Staging = staging,
                TextureImage = textureImage,
                SrcStage = Vulkan.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
            };

            context.SubmitAndWait(&RecordUpload, &upload);
        }
        finally
        {
            if (stagingMemory != 0) Vulkan.vkFreeMemory(context.Device, stagingMemory, 0);
            if (staging != 0) Vulkan.vkDestroyBuffer(context.Device, staging, 0);
        }
    }

    /// <summary>Carries the descriptors into <see cref="RecordUpload"/> without a closure.</summary>
    private struct UploadState
    {
        public Vulkan.VkImageMemoryBarrier Barrier;
        public Vulkan.VkBufferImageCopy Copy;
        public ulong Staging;
        /// <summary>The sampled+storage alias, or 0. It has its own layout state.</summary>
        public ulong TextureImage;
        /// <summary>Stage the previous contents were last used in: TOP_OF_PIPE for a first
        /// upload (nothing to wait for), COMPUTE_SHADER for an in-place refresh.</summary>
        public uint SrcStage;
    }

    /// <summary>
    /// Records: UNDEFINED → TRANSFER_DST, buffer→image copy, TRANSFER_DST → SHADER_READ.
    /// </summary>
    /// <remarks>
    /// The final transition matters: the encoder "will not perform any image layout
    /// transitions on its own in the GPU buffer paths", so an image left in
    /// TRANSFER_DST_OPTIMAL would produce garbage or validation failures.
    /// </remarks>
    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static void RecordUpload(nint commandBuffer, void* state)
    {
        var upload = (UploadState*)state;

        var toTransfer = upload->Barrier;

        Vulkan.vkCmdPipelineBarrier(
            commandBuffer,
            upload->SrcStage,
            Vulkan.VK_PIPELINE_STAGE_TRANSFER_BIT,
            0, 0, (nint)0, 0, (nint)0, 1, &toTransfer);

        var copy = upload->Copy;
        Vulkan.vkCmdCopyBufferToImage(
            commandBuffer, upload->Staging, upload->Barrier.Image, Vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &copy);

        var toRead = upload->Barrier;
        toRead.OldLayout = Vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        toRead.NewLayout = Vulkan.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        toRead.SrcAccessMask = Vulkan.VK_ACCESS_TRANSFER_WRITE_BIT;
        toRead.DstAccessMask = Vulkan.VK_ACCESS_SHADER_READ_BIT;

        var barriers = stackalloc Vulkan.VkImageMemoryBarrier[2];
        barriers[0] = toRead;
        var barrierCount = 1u;
        var finalSrcStage = Vulkan.VK_PIPELINE_STAGE_TRANSFER_BIT;

        if (upload->TextureImage != 0)
        {
            var isFirstUpload = upload->SrcStage == Vulkan.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT;
            var readTexture = toRead;
            readTexture.Image = upload->TextureImage;
            readTexture.OldLayout = isFirstUpload
                ? Vulkan.VK_IMAGE_LAYOUT_UNDEFINED
                : Vulkan.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            readTexture.NewLayout = Vulkan.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            readTexture.SrcAccessMask = isFirstUpload ? 0u : Vulkan.VK_ACCESS_SHADER_READ_BIT;
            barriers[1] = readTexture;
            barrierCount = 2u;
            finalSrcStage |= upload->SrcStage;
        }

        Vulkan.vkCmdPipelineBarrier(
            commandBuffer,
            finalSrcStage,
            Vulkan.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            0, 0, (nint)0, 0, (nint)0, barrierCount, barriers);
    }

    /// <summary>
    /// Replaces the image contents in place, reusing the image and a persistently mapped
    /// staging buffer. Allocates nothing after the first call.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the streaming path. <see cref="Create"/> uploads once and is right for a
    /// frame that is encoded repeatedly, but a capture loop delivers new pixels every
    /// frame; rebuilding the image and staging each time is the ~39× mistake the CPU
    /// wrapper makes. Here the only per-frame work is one copy into already-mapped memory
    /// and one buffer→image transfer.
    /// </para>
    /// <para>
    /// <paramref name="reorderBgra"/> fuses the BGRA→RGBA channel swap into that copy, so a
    /// captured DXGI surface needs no intermediate array: the swap happens as the bytes
    /// are written to the mapped staging memory.
    /// </para>
    /// </remarks>
    internal void UpdateInPlace(ReadOnlySpan<byte> source, bool reorderBgra = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var byteCount = Width * Height * TexelSize;
        if (source.Length < byteCount)
            throw new ArgumentException($"plane needs {byteCount} bytes, got {source.Length}", nameof(source));
        if (reorderBgra && TexelSize != 4)
            throw new ArgumentException("BGRA reordering needs a four-component format", nameof(reorderBgra));

        EnsureStaging(byteCount);

        // Write straight into the mapped staging memory. HOST_COHERENT means no flush is
        // needed, which is the whole reason that memory type was chosen.
        if (reorderBgra)
        {
            fixed (byte* src = source)
            {
                var dst = (byte*)_mapped;
                for (var i = 0; i < byteCount; i += 4)
                {
                    dst[i] = src[i + 2];
                    dst[i + 1] = src[i + 1];
                    dst[i + 2] = src[i];
                    dst[i + 3] = src[i + 3];
                }
            }
        }
        else
        {
            fixed (byte* src = source)
                Buffer.MemoryCopy(src, _mapped, byteCount, byteCount);
        }

        var state = new UploadState
        {
            Barrier = new Vulkan.VkImageMemoryBarrier
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                // The previous frame was sampled by the encoder, so its contents are in
                // SHADER_READ_ONLY_OPTIMAL and the compute stage must finish first.
                OldLayout = Vulkan.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                NewLayout = Vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                SrcAccessMask = Vulkan.VK_ACCESS_SHADER_READ_BIT,
                DstAccessMask = Vulkan.VK_ACCESS_TRANSFER_WRITE_BIT,
                SrcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
                Image = _image,
                SubresourceRange = new Vulkan.VkImageSubresourceRange
                {
                    AspectMask = Vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = 0,
                    LayerCount = 1,
                },
            },
            Copy = new Vulkan.VkBufferImageCopy
            {
                ImageSubresource = new Vulkan.VkImageSubresourceLayers
                {
                    AspectMask = Vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
                    MipLevel = 0,
                    BaseArrayLayer = 0,
                    LayerCount = 1,
                },
                ImageExtent = new Vulkan.VkExtent3D { Width = (uint)Width, Height = (uint)Height, Depth = 1 },
            },
            Staging = _stagingBuffer,
            TextureImage = TextureCapableImage != _image ? TextureCapableImage : 0,
            SrcStage = Vulkan.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
        };

        _context.SubmitAndWait(&RecordUpload, &state);
    }

    /// <summary>Creates the persistent staging buffer and maps it once.</summary>
    private void EnsureStaging(int byteCount)
    {
        if (_stagingBuffer != 0) return;

        var bufferInfo = new Vulkan.VkBufferCreateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
            Size = (ulong)byteCount,
            Usage = Vulkan.VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
            SharingMode = Vulkan.VK_SHARING_MODE_EXCLUSIVE,
        };
        // Locals: a class field cannot have its address taken, and the out-params need one.
        ulong staging = 0;
        ulong stagingMemory = 0;
        var result = Vulkan.vkCreateBuffer(_context.Device, &bufferInfo, 0, &staging);
        if (result != Vulkan.VK_SUCCESS)
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkCreateBuffer (persistent staging) failed (VkResult {result})");
        _stagingBuffer = staging;

        try
        {
            Vulkan.VkMemoryRequirements requirements;
            Vulkan.vkGetBufferMemoryRequirements(_context.Device, _stagingBuffer, &requirements);

            var hostVisible = _context.FindMemoryType(
                requirements.MemoryTypeBits,
                Vulkan.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | Vulkan.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);

            var allocateInfo = new Vulkan.VkMemoryAllocateInfo
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = hostVisible,
            };
            result = Vulkan.vkAllocateMemory(_context.Device, &allocateInfo, 0, &stagingMemory);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorOutOfDeviceMemory, $"vkAllocateMemory (persistent staging) failed (VkResult {result})");
            _stagingMemory = stagingMemory;

            result = Vulkan.vkBindBufferMemory(_context.Device, _stagingBuffer, _stagingMemory, 0);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkBindBufferMemory (persistent staging) failed (VkResult {result})");

            void* mapped = null;
            result = Vulkan.vkMapMemory(_context.Device, _stagingMemory, 0, (ulong)byteCount, 0, &mapped);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkMapMemory (persistent staging) failed (VkResult {result})");
            _mapped = mapped;
        }
        catch
        {
            if (_stagingMemory != 0) { Vulkan.vkFreeMemory(_context.Device, _stagingMemory, 0); _stagingMemory = 0; }
            Vulkan.vkDestroyBuffer(_context.Device, _stagingBuffer, 0);
            _stagingBuffer = 0;
            throw;
        }
    }

    internal ulong Image => _image;

    /// <summary>A plane view for <c>pyrowave_gpu_buffers</c>.</summary>
    /// <param name="swizzle">
    /// <c>IDENTITY</c> for luma; <c>R</c> or <c>G</c> to select one component of a
    /// two-component chroma image as a plane.
    /// </param>
    internal NativeImageView View(int swizzle) => new()
    {
        Image = _image,
        Width = (uint)Width,
        Height = (uint)Height,
        ImageFormat = Format,
        ViewFormat = Format,
        MipLevel = 0,
        Layer = 0,
        Aspect = Vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
        Swizzle = swizzle,
        Layout = Vulkan.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
    };

    /// <summary>
    /// A view for the scaled path: the sampled+storage image, full extent, no swizzle.
    /// </summary>
    internal NativeImageView TextureView() => new()
    {
        Image = TextureCapableImage,
        Width = (uint)Width,
        Height = (uint)Height,
        ImageFormat = Format,
        // When the image was created with MUTABLE_FORMAT_BIT (Win32 D3D11 shared UNORM textures),
        // expose the matching _SRGB view so Granite's VideoScaler uses hardware texture-unit sRGB
        // decode (format_is_srgb -> skips in-shader pow(x, 2.4) EOTF). Otherwise keep UNORM.
        ViewFormat = _hasMutableSrgbView
            ? Format switch
            {
                Vulkan.VK_FORMAT_B8G8R8A8_UNORM => Vulkan.VK_FORMAT_B8G8R8A8_SRGB,
                Vulkan.VK_FORMAT_R8G8B8A8_UNORM => Vulkan.VK_FORMAT_R8G8B8A8_SRGB,
                _ => Format,
            }
            : Format switch
            {
                Vulkan.VK_FORMAT_R8G8B8A8_SRGB => Vulkan.VK_FORMAT_R8G8B8A8_UNORM,
                Vulkan.VK_FORMAT_B8G8R8A8_SRGB => Vulkan.VK_FORMAT_B8G8R8A8_UNORM,
                _ => Format,
            },
        MipLevel = 0,
        Layer = 0,
        Aspect = Vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
        Swizzle = Vulkan.VK_COMPONENT_SWIZZLE_IDENTITY,
        Layout = Vulkan.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
    };

    /// <summary>
    /// Reads the image's current contents back to the host. Test-only diagnostic: it
    /// round-trips through PCIe and is far too slow for a frame loop.
    /// </summary>
    /// <remarks>
    /// Worth keeping even though the scaled path is verified by its own decoded output:
    /// when an upload is wrong, this is what distinguishes "the image never received the
    /// bytes" from "the encode read it wrong". Without it a divergence test cannot say
    /// which half broke.
    /// </remarks>
    internal byte[] ReadBack()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var byteCount = Width * Height * TexelSize;

        var bufferInfo = new Vulkan.VkBufferCreateInfo
        {
            SType = Vulkan.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
            Size = (ulong)byteCount,
            Usage = Vulkan.VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            SharingMode = Vulkan.VK_SHARING_MODE_EXCLUSIVE,
        };

        ulong staging = 0;
        var result = Vulkan.vkCreateBuffer(_context.Device, &bufferInfo, 0, &staging);
        if (result != Vulkan.VK_SUCCESS)
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkCreateBuffer (readback) failed (VkResult {result})");

        ulong stagingMemory = 0;
        try
        {
            Vulkan.VkMemoryRequirements requirements;
            Vulkan.vkGetBufferMemoryRequirements(_context.Device, staging, &requirements);

            var hostVisible = _context.FindMemoryType(
                requirements.MemoryTypeBits,
                Vulkan.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | Vulkan.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);

            var allocateInfo = new Vulkan.VkMemoryAllocateInfo
            {
                SType = Vulkan.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = hostVisible,
            };
            result = Vulkan.vkAllocateMemory(_context.Device, &allocateInfo, 0, &stagingMemory);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorOutOfDeviceMemory, $"vkAllocateMemory (readback) failed (VkResult {result})");

            result = Vulkan.vkBindBufferMemory(_context.Device, staging, stagingMemory, 0);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkBindBufferMemory (readback) failed (VkResult {result})");

            var state = new ReadbackState
            {
                Barrier = new Vulkan.VkImageMemoryBarrier
                {
                    SType = Vulkan.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                    SrcQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
                    DstQueueFamilyIndex = Vulkan.VK_QUEUE_FAMILY_IGNORED,
                    Image = _image,
                    SubresourceRange = new Vulkan.VkImageSubresourceRange
                    {
                        AspectMask = Vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
                        BaseMipLevel = 0,
                        LevelCount = 1,
                        BaseArrayLayer = 0,
                        LayerCount = 1,
                    },
                },
                Copy = new Vulkan.VkBufferImageCopy
                {
                    ImageSubresource = new Vulkan.VkImageSubresourceLayers
                    {
                        AspectMask = Vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
                        MipLevel = 0,
                        BaseArrayLayer = 0,
                        LayerCount = 1,
                    },
                    ImageExtent = new Vulkan.VkExtent3D { Width = (uint)Width, Height = (uint)Height, Depth = 1 },
                },
                SourceImage = _image,
                Staging = staging,
            };

            _context.SubmitAndWait(&RecordReadback, &state);

            void* mapped = null;
            result = Vulkan.vkMapMemory(_context.Device, stagingMemory, 0, (ulong)byteCount, 0, &mapped);
            if (result != Vulkan.VK_SUCCESS)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, $"vkMapMemory (readback) failed (VkResult {result})");

            var bytes = new byte[byteCount];
            fixed (byte* destination = bytes)
                Buffer.MemoryCopy(mapped, destination, byteCount, byteCount);
            Vulkan.vkUnmapMemory(_context.Device, stagingMemory);
            return bytes;
        }
        finally
        {
            if (stagingMemory != 0) Vulkan.vkFreeMemory(_context.Device, stagingMemory, 0);
            if (staging != 0) Vulkan.vkDestroyBuffer(_context.Device, staging, 0);
        }
    }

    private struct ReadbackState
    {
        public Vulkan.VkImageMemoryBarrier Barrier;
        public Vulkan.VkBufferImageCopy Copy;
        public ulong SourceImage;
        public ulong Staging;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static void RecordReadback(nint commandBuffer, void* state)
    {
        var readback = (ReadbackState*)state;

        var toTransfer = readback->Barrier;
        toTransfer.OldLayout = Vulkan.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        toTransfer.NewLayout = Vulkan.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        toTransfer.SrcAccessMask = Vulkan.VK_ACCESS_SHADER_READ_BIT;
        toTransfer.DstAccessMask = Vulkan.VK_ACCESS_TRANSFER_READ_BIT;
        Vulkan.vkCmdPipelineBarrier(
            commandBuffer,
            Vulkan.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            Vulkan.VK_PIPELINE_STAGE_TRANSFER_BIT,
            0, 0, (nint)0, 0, (nint)0, 1, &toTransfer);

        var copy = readback->Copy;
        Vulkan.vkCmdCopyImageToBuffer(
            commandBuffer, readback->SourceImage, Vulkan.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback->Staging, 1, &copy);

        var back = readback->Barrier;
        back.OldLayout = Vulkan.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        back.NewLayout = Vulkan.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        back.SrcAccessMask = Vulkan.VK_ACCESS_TRANSFER_READ_BIT;
        back.DstAccessMask = Vulkan.VK_ACCESS_SHADER_READ_BIT;
        Vulkan.vkCmdPipelineBarrier(
            commandBuffer,
            Vulkan.VK_PIPELINE_STAGE_TRANSFER_BIT,
            Vulkan.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            0, 0, (nint)0, 0, (nint)0, 1, &back);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_mapped is not null)
        {
            Vulkan.vkUnmapMemory(_context.Device, _stagingMemory);
            _mapped = null;
        }
        _context.DestroyBuffer(_stagingBuffer);
        _context.FreeMemory(_stagingMemory);
        _stagingBuffer = 0;
        _stagingMemory = 0;
        if (TextureCapableImage != 0 && TextureCapableImage != _image)
            _context.DestroyImage(TextureCapableImage);
        _context.DestroyImage(_image);
        _context.FreeMemory(_memory);
    }
}