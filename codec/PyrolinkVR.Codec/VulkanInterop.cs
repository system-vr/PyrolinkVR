using System.Runtime.InteropServices;

namespace PyrolinkVR.Codec;

/// <summary>
/// The subset of Vulkan the codec's GPU path needs, resolved at runtime.
/// </summary>
/// <remarks>
/// <para>
/// The codec does not expose its own image allocation: on the
/// <c>pyrowave_create_device</c> path the header says the application "should create
/// its own images and set the image view struct", so a GPU-resident encode requires
/// real Vulkan calls from managed code. This type is the minimum surface for that.
/// </para>
/// <para>
/// Loaded through <see cref="NativeLibrary"/> rather than P/Invoke because there is no
/// Vulkan development SDK on the build machines; the loader is present at runtime
/// (driver-supplied) but no import library is. <c>vulkan-1.dll</c> is always already
/// loaded by the driver, so <see cref="NativeLibrary.Load(string)"/> returns that
/// existing module rather than loading a second copy.
/// </para>
/// <para>
/// Deliberately internal: the public surface is <see cref="GpuCanvas"/>, not
/// Vulkan. Nothing outside this assembly should be handling raw handles.
/// </para>
/// </remarks>
internal static unsafe class Vulkan
{
    private static readonly object _loadLock = new();
    private static nint _library;
    private static volatile bool _loaded;

    /// <summary>Whether a Vulkan loader was found and every entry point resolved.</summary>
    internal static bool IsAvailable => _loaded;

    /// <summary>Human-readable reason <see cref="IsAvailable"/> is false.</summary>
    internal static string? UnavailableReason { get; private set; }

    internal static void EnsureLoaded()
    {
        if (_loaded) return;

        lock (_loadLock)
        {
            if (_loaded) return;

            var names = OperatingSystem.IsWindows()
            ? new[] { "vulkan-1.dll" }
            : new[] { "libvulkan.so.1", "libvulkan.so.1.0", "libvulkan.so" };

            foreach (var name in names)
            {
                if (!NativeLibrary.TryLoad(name, out _library)) continue;

                try
                {
                    vkGetPhysicalDeviceQueueFamilyProperties = (delegate* unmanaged<nint, uint*, VkQueueFamilyProperties*, void>)Export("vkGetPhysicalDeviceQueueFamilyProperties");
                    vkGetPhysicalDeviceMemoryProperties = (delegate* unmanaged<nint, VkPhysicalDeviceMemoryProperties*, void>)Export("vkGetPhysicalDeviceMemoryProperties");
                    vkGetPhysicalDeviceProperties = (delegate* unmanaged<nint, byte*, void>)Export("vkGetPhysicalDeviceProperties");
                    vkGetPhysicalDeviceProperties2 = NativeLibrary.TryGetExport(_library, "vkGetPhysicalDeviceProperties2", out var pProps2)
                        ? (delegate* unmanaged<nint, void*, void>)pProps2
                        : null;
                    vkGetDeviceQueue = (delegate* unmanaged<nint, uint, uint, nint*, void>)Export("vkGetDeviceQueue");
                    vkCreateCommandPool = (delegate* unmanaged<nint, VkCommandPoolCreateInfo*, nint, ulong*, int>)Export("vkCreateCommandPool");
                    vkDestroyCommandPool = (delegate* unmanaged<nint, ulong, nint, void>)Export("vkDestroyCommandPool");
                    vkAllocateCommandBuffers = (delegate* unmanaged<nint, VkCommandBufferAllocateInfo*, nint*, int>)Export("vkAllocateCommandBuffers");
                    vkFreeCommandBuffers = (delegate* unmanaged<nint, ulong, uint, nint*, void>)Export("vkFreeCommandBuffers");
                    vkBeginCommandBuffer = (delegate* unmanaged<nint, VkCommandBufferBeginInfo*, int>)Export("vkBeginCommandBuffer");
                    vkEndCommandBuffer = (delegate* unmanaged<nint, int>)Export("vkEndCommandBuffer");
                    vkCmdPipelineBarrier = (delegate* unmanaged<nint, uint, uint, uint, uint, nint, uint, nint, uint, VkImageMemoryBarrier*, void>)Export("vkCmdPipelineBarrier");
                    vkCmdCopyBufferToImage = (delegate* unmanaged<nint, ulong, ulong, int, uint, VkBufferImageCopy*, void>)Export("vkCmdCopyBufferToImage");
                    vkCmdCopyImageToBuffer = (delegate* unmanaged<nint, ulong, int, ulong, uint, VkBufferImageCopy*, void>)Export("vkCmdCopyImageToBuffer");
                    vkCreateImage = (delegate* unmanaged<nint, VkImageCreateInfo*, nint, ulong*, int>)Export("vkCreateImage");
                    vkDestroyImage = (delegate* unmanaged<nint, ulong, nint, void>)Export("vkDestroyImage");
                    vkGetImageMemoryRequirements = (delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void>)Export("vkGetImageMemoryRequirements");
                    vkAllocateMemory = (delegate* unmanaged<nint, VkMemoryAllocateInfo*, nint, ulong*, int>)Export("vkAllocateMemory");
                    vkFreeMemory = (delegate* unmanaged<nint, ulong, nint, void>)Export("vkFreeMemory");
                    vkBindImageMemory = (delegate* unmanaged<nint, ulong, ulong, ulong, int>)Export("vkBindImageMemory");
                    vkCreateBuffer = (delegate* unmanaged<nint, VkBufferCreateInfo*, nint, ulong*, int>)Export("vkCreateBuffer");
                    vkDestroyBuffer = (delegate* unmanaged<nint, ulong, nint, void>)Export("vkDestroyBuffer");
                    vkGetBufferMemoryRequirements = (delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void>)Export("vkGetBufferMemoryRequirements");
                    vkBindBufferMemory = (delegate* unmanaged<nint, ulong, ulong, ulong, int>)Export("vkBindBufferMemory");
                    vkMapMemory = (delegate* unmanaged<nint, ulong, ulong, ulong, uint, void**, int>)Export("vkMapMemory");
                    vkUnmapMemory = (delegate* unmanaged<nint, ulong, void>)Export("vkUnmapMemory");
                    vkQueueSubmit = (delegate* unmanaged<nint, uint, VkSubmitInfo*, ulong, int>)Export("vkQueueSubmit");
                    vkQueueWaitIdle = (delegate* unmanaged<nint, int>)Export("vkQueueWaitIdle");
                    vkDeviceWaitIdle = (delegate* unmanaged<nint, int>)Export("vkDeviceWaitIdle");
                    vkGetDeviceProcAddr = (delegate* unmanaged<nint, byte*, nint>)Export("vkGetDeviceProcAddr");
                    vkCreateSemaphore = (delegate* unmanaged<nint, VkSemaphoreCreateInfo*, nint, ulong*, int>)Export("vkCreateSemaphore");
                    vkDestroySemaphore = (delegate* unmanaged<nint, ulong, nint, void>)Export("vkDestroySemaphore");

                    _loaded = true;
                    UnavailableReason = null;
                    return;
                }
                catch (EntryPointNotFoundException ex)
                {
                    NativeLibrary.Free(_library);
                    _library = 0;
                    UnavailableReason = $"vulkan loader '{name}' is present but incomplete: {ex.Message}";
                }
            }

            UnavailableReason ??= "no Vulkan loader found (tried " + string.Join(", ", names) + ")";
        }
    }

    private static nint Export(string name) => NativeLibrary.GetExport(_library, name);

    internal static delegate* unmanaged<nint, uint*, VkQueueFamilyProperties*, void> vkGetPhysicalDeviceQueueFamilyProperties;
    internal static delegate* unmanaged<nint, VkPhysicalDeviceMemoryProperties*, void> vkGetPhysicalDeviceMemoryProperties;
    internal static delegate* unmanaged<nint, byte*, void> vkGetPhysicalDeviceProperties;
    internal static delegate* unmanaged<nint, void*, void> vkGetPhysicalDeviceProperties2;
    internal static delegate* unmanaged<nint, uint, uint, nint*, void> vkGetDeviceQueue;
    internal static delegate* unmanaged<nint, VkCommandPoolCreateInfo*, nint, ulong*, int> vkCreateCommandPool;
    internal static delegate* unmanaged<nint, ulong, nint, void> vkDestroyCommandPool;
    internal static delegate* unmanaged<nint, VkCommandBufferAllocateInfo*, nint*, int> vkAllocateCommandBuffers;
    internal static delegate* unmanaged<nint, ulong, uint, nint*, void> vkFreeCommandBuffers;
    internal static delegate* unmanaged<nint, VkCommandBufferBeginInfo*, int> vkBeginCommandBuffer;
    internal static delegate* unmanaged<nint, int> vkEndCommandBuffer;
    internal static delegate* unmanaged<nint, uint, uint, uint, uint, nint, uint, nint, uint, VkImageMemoryBarrier*, void> vkCmdPipelineBarrier;
    internal static delegate* unmanaged<nint, ulong, ulong, int, uint, VkBufferImageCopy*, void> vkCmdCopyBufferToImage;
    internal static delegate* unmanaged<nint, ulong, int, ulong, uint, VkBufferImageCopy*, void> vkCmdCopyImageToBuffer;
    internal static delegate* unmanaged<nint, VkImageCreateInfo*, nint, ulong*, int> vkCreateImage;
    internal static delegate* unmanaged<nint, ulong, nint, void> vkDestroyImage;
    internal static delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void> vkGetImageMemoryRequirements;
    internal static delegate* unmanaged<nint, VkMemoryAllocateInfo*, nint, ulong*, int> vkAllocateMemory;
    internal static delegate* unmanaged<nint, ulong, nint, void> vkFreeMemory;
    internal static delegate* unmanaged<nint, ulong, ulong, ulong, int> vkBindImageMemory;
    internal static delegate* unmanaged<nint, VkBufferCreateInfo*, nint, ulong*, int> vkCreateBuffer;
    internal static delegate* unmanaged<nint, ulong, nint, void> vkDestroyBuffer;
    internal static delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void> vkGetBufferMemoryRequirements;
    internal static delegate* unmanaged<nint, ulong, ulong, ulong, int> vkBindBufferMemory;
    internal static delegate* unmanaged<nint, ulong, ulong, ulong, uint, void**, int> vkMapMemory;
    internal static delegate* unmanaged<nint, ulong, void> vkUnmapMemory;
    internal static delegate* unmanaged<nint, uint, VkSubmitInfo*, ulong, int> vkQueueSubmit;
    internal static delegate* unmanaged<nint, int> vkQueueWaitIdle;
    internal static delegate* unmanaged<nint, int> vkDeviceWaitIdle;
    internal static delegate* unmanaged<nint, byte*, nint> vkGetDeviceProcAddr;
    internal static delegate* unmanaged<nint, VkSemaphoreCreateInfo*, nint, ulong*, int> vkCreateSemaphore;
    internal static delegate* unmanaged<nint, ulong, nint, void> vkDestroySemaphore;

    // ---- constants -----------------------------------------------------------------

    internal const int VK_SUCCESS = 0;
    internal const uint VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO = 9;
    internal const uint VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO = 14;
    internal const uint VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO = 1000207002;
    internal const uint VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO = 1000207003;
    internal const uint VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO = 1000207004;
    internal const uint VK_STRUCTURE_TYPE_IMPORT_SEMAPHORE_WIN32_HANDLE_INFO_KHR = 1000078000;
    internal const int VK_SEMAPHORE_TYPE_TIMELINE = 1;
    internal const uint VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_D3D12_FENCE_BIT = 0x00000008;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO = 5;
    internal const uint VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO = 12;
    internal const uint VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO = 39;
    internal const uint VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO = 40;
    internal const uint VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO = 42;
    internal const uint VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER = 45;
    internal const uint VK_STRUCTURE_TYPE_SUBMIT_INFO = 4;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2 = 1000059001;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES = 1000071004;
    internal const uint VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO = 1000072001;
    internal const uint VK_STRUCTURE_TYPE_IMPORT_MEMORY_WIN32_HANDLE_INFO_KHR = 1000073000;
    internal const uint VK_STRUCTURE_TYPE_IMPORT_MEMORY_FD_INFO_KHR = 1000074000;
    internal const uint VK_STRUCTURE_TYPE_IMPORT_SEMAPHORE_FD_INFO_KHR = 1000079000;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO = 1000127001;
    internal const uint VK_STRUCTURE_TYPE_IMAGE_DRM_FORMAT_MODIFIER_EXPLICIT_CREATE_INFO_EXT = 1000158004;
    internal const uint VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT = 0x00000001;
    internal const uint VK_EXTERNAL_MEMORY_HANDLE_TYPE_D3D11_TEXTURE_BIT = 0x00000008;
    internal const uint VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT = 0x00000200;
    internal const uint VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_FD_BIT = 0x00000001;

    internal const int VK_IMAGE_TYPE_2D = 1;
    internal const int VK_IMAGE_TILING_OPTIMAL = 0;
    internal const int VK_IMAGE_TILING_DRM_FORMAT_MODIFIER_EXT = 1000158000;
    internal const uint VK_SAMPLE_COUNT_1_BIT = 1;
    internal const uint VK_SHARING_MODE_EXCLUSIVE = 0;

    internal const int VK_FORMAT_R8_UNORM = 9;
    internal const int VK_FORMAT_R8G8_UNORM = 16;
    internal const int VK_FORMAT_R8G8B8A8_UNORM = 37;
    internal const int VK_FORMAT_R8G8B8A8_SRGB = 43;
    // Native BGRA. A captured DXGI surface is BGRA, so sampling it in its own order
    // removes a per-pixel channel shuffle from the upload.
    internal const int VK_FORMAT_B8G8R8A8_UNORM = 44;
    internal const int VK_FORMAT_B8G8R8A8_SRGB = 50;
    internal const int VK_FORMAT_R16_UNORM = 70;

    internal const uint VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT = 0x00000008;
    internal const uint VK_IMAGE_ASPECT_PLANE_0_BIT = 0x00000010;
    internal const uint VK_IMAGE_ASPECT_PLANE_1_BIT = 0x00000020;
    internal const uint VK_ACCESS_SHADER_WRITE_BIT = 0x00000040;

    internal const int VK_COMPONENT_SWIZZLE_IDENTITY = 0;
    internal const int VK_COMPONENT_SWIZZLE_R = 3;
    internal const int VK_COMPONENT_SWIZZLE_G = 4;

    internal const int VK_COLOR_SPACE_SRGB_NONLINEAR = 0;

    internal const int VK_IMAGE_LAYOUT_UNDEFINED = 0;
    internal const int VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL = 7;
    internal const int VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL = 5;

    internal const uint VK_IMAGE_ASPECT_COLOR_BIT = 1;
    internal const uint VK_IMAGE_USAGE_TRANSFER_SRC_BIT = 0x00000001;
    internal const uint VK_IMAGE_USAGE_TRANSFER_DST_BIT = 2;
    internal const uint VK_IMAGE_USAGE_SAMPLED_BIT = 4;
    internal const uint VK_IMAGE_USAGE_STORAGE_BIT = 0x00000008;
    internal const uint VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT = 0x00000010;
    internal const uint VK_BUFFER_USAGE_TRANSFER_SRC_BIT = 0x00000001;
    internal const uint VK_BUFFER_USAGE_TRANSFER_DST_BIT = 0x00000002;

    internal const uint VK_ACCESS_TRANSFER_READ_BIT = 0x0800;
    internal const int VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL = 6;

    internal const uint VK_ACCESS_TRANSFER_WRITE_BIT = 0x1000;
    internal const uint VK_ACCESS_SHADER_READ_BIT = 0x20;

    internal const uint VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT = 1;
    internal const uint VK_PIPELINE_STAGE_TRANSFER_BIT = 0x1000;
    internal const uint VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT = 0x800;

    internal const uint VK_QUEUE_COMPUTE_BIT = 2;
    internal const uint VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT = 2;
    internal const uint VK_COMMAND_BUFFER_LEVEL_PRIMARY = 0;
    internal const uint VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT = 1;
    internal const uint VK_QUEUE_FAMILY_IGNORED = 0xFFFFFFFF;

    internal const int VK_QUEUE_GLOBAL_PRIORITY_LOW = 0x080;
    internal const int VK_QUEUE_GLOBAL_PRIORITY_MEDIUM = 0x100;
    internal const int VK_QUEUE_GLOBAL_PRIORITY_HIGH = 0x200;
    internal const int VK_QUEUE_GLOBAL_PRIORITY_REALTIME = 0x400;
    internal const ulong DRM_FORMAT_MOD_INVALID = 0x00FFFFFFFFFFFFFFUL;

    internal const uint VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT = 0x00000001;
    internal const uint VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT = 0x00000002;
    internal const uint VK_MEMORY_PROPERTY_HOST_COHERENT_BIT = 0x00000004;

    // ---- structures ----------------------------------------------------------------
    // Field order and widths are the Vulkan ABI. Non-dispatchable handles
    // (VkImage, VkBuffer, VkDeviceMemory, VkCommandPool) are 64-bit values; dispatchable
    // ones (VkDevice, VkQueue, VkPhysicalDevice, VkCommandBuffer) are pointers.

    internal struct VkExtent3D
    {
        public uint Width;
        public uint Height;
        public uint Depth;
    }

    internal struct VkMemoryType
    {
        public uint PropertyFlags;
        public uint HeapIndex;
    }

    internal struct VkMemoryHeap
    {
        public ulong Size;
        public uint Flags;
#pragma warning disable CS0169
        private readonly uint _padding;
#pragma warning restore CS0169
    }

    /// <summary>Mirrors <c>VkPhysicalDeviceMemoryProperties</c> (array sizes are spec maxima).</summary>
    /// <remarks>
    /// The heap array is not read; <see cref="MemoryHeapsRaw"/> is a same-size placeholder
    /// so the struct layout (and therefore <c>MemoryTypeCount</c>/<c>MemoryTypes</c>) lines
    /// up with the native struct without 16 unused fields.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceMemoryProperties
    {
        public uint MemoryTypeCount;
        public VkMemoryType MemoryTypes0;
        public VkMemoryType MemoryTypes1;
        public VkMemoryType MemoryTypes2;
        public VkMemoryType MemoryTypes3;
        public VkMemoryType MemoryTypes4;
        public VkMemoryType MemoryTypes5;
        public VkMemoryType MemoryTypes6;
        public VkMemoryType MemoryTypes7;
        public VkMemoryType MemoryTypes8;
        public VkMemoryType MemoryTypes9;
        public VkMemoryType MemoryTypes10;
        public VkMemoryType MemoryTypes11;
        public VkMemoryType MemoryTypes12;
        public VkMemoryType MemoryTypes13;
        public VkMemoryType MemoryTypes14;
        public VkMemoryType MemoryTypes15;
        public VkMemoryType MemoryTypes16;
        public VkMemoryType MemoryTypes17;
        public VkMemoryType MemoryTypes18;
        public VkMemoryType MemoryTypes19;
        public VkMemoryType MemoryTypes20;
        public VkMemoryType MemoryTypes21;
        public VkMemoryType MemoryTypes22;
        public VkMemoryType MemoryTypes23;
        public VkMemoryType MemoryTypes24;
        public VkMemoryType MemoryTypes25;
        public VkMemoryType MemoryTypes26;
        public VkMemoryType MemoryTypes27;
        public VkMemoryType MemoryTypes28;
        public VkMemoryType MemoryTypes29;
        public VkMemoryType MemoryTypes30;
        public VkMemoryType MemoryTypes31;
        public uint MemoryHeapCount;
        // The heap array is only read for completeness; 16 heaps is the spec maximum.
        // Left as opaque bytes so the struct size matches without 16 explicit fields.
        public MemoryHeapsRaw Heaps;

        /// <summary>Reads one memory type by index without exposing the array fields.</summary>
        internal VkMemoryType GetMemoryType(int index) => index switch
        {
            0 => MemoryTypes0,
            1 => MemoryTypes1,
            2 => MemoryTypes2,
            3 => MemoryTypes3,
            4 => MemoryTypes4,
            5 => MemoryTypes5,
            6 => MemoryTypes6,
            7 => MemoryTypes7,
            8 => MemoryTypes8,
            9 => MemoryTypes9,
            10 => MemoryTypes10,
            11 => MemoryTypes11,
            12 => MemoryTypes12,
            13 => MemoryTypes13,
            14 => MemoryTypes14,
            15 => MemoryTypes15,
            16 => MemoryTypes16,
            17 => MemoryTypes17,
            18 => MemoryTypes18,
            19 => MemoryTypes19,
            20 => MemoryTypes20,
            21 => MemoryTypes21,
            22 => MemoryTypes22,
            23 => MemoryTypes23,
            24 => MemoryTypes24,
            25 => MemoryTypes25,
            26 => MemoryTypes26,
            27 => MemoryTypes27,
            28 => MemoryTypes28,
            29 => MemoryTypes29,
            30 => MemoryTypes30,
            31 => MemoryTypes31,
            _ => throw new ArgumentOutOfRangeException(nameof(index)),
        };
    }

    [StructLayout(LayoutKind.Sequential, Size = 16 * 24)]
    internal struct MemoryHeapsRaw
    {
    }

    internal struct VkMemoryRequirements
    {
        public ulong Size;
        public ulong Alignment;
        public uint MemoryTypeBits;
    }

    internal struct VkImageCreateInfo
    {
        public uint SType;
        public nint PNext;
        public uint Flags;
        public int ImageType;
        public int Format;
        public VkExtent3D Extent;
        public uint MipLevels;
        public uint ArrayLayers;
        public uint Samples;
        public int Tiling;
        public uint Usage;
        public uint SharingMode;
        public uint QueueFamilyIndexCount;
        public nint PQueueFamilyIndices;
        public int InitialLayout;
    }

    internal struct VkMemoryAllocateInfo
    {
        public uint SType;
        public nint PNext;
        public ulong AllocationSize;
        public uint MemoryTypeIndex;
    }

    internal struct VkExternalMemoryImageCreateInfo
    {
        public uint SType;
        public nint PNext;
        public uint HandleTypes;
    }

    internal struct VkImportMemoryWin32HandleInfoKHR
    {
        public uint SType;
        public nint PNext;
        public uint HandleType;
        public nint Handle;
        public nint Name;
    }

    internal struct VkMemoryDedicatedAllocateInfo
    {
        public uint SType;
        public nint PNext;
        public ulong Image;
        public ulong Buffer;
    }

    internal struct VkBufferCreateInfo
    {
        public uint SType;
        public nint PNext;
        public uint Flags;
        public ulong Size;
        public uint Usage;
        public uint SharingMode;
        public uint QueueFamilyIndexCount;
        public nint PQueueFamilyIndices;
    }

    internal struct VkCommandPoolCreateInfo
    {
        public uint SType;
        public nint PNext;
        public uint Flags;
        public uint QueueFamilyIndex;
    }

    internal struct VkCommandBufferAllocateInfo
    {
        public uint SType;
        public nint PNext;
        public nint CommandPool;
        public uint Level;
        public uint CommandBufferCount;
    }

    internal struct VkCommandBufferBeginInfo
    {
        public uint SType;
        public nint PNext;
        public uint Flags;
        public nint PInheritanceInfo;
    }

    internal struct VkImageSubresourceRange
    {
        public uint AspectMask;
        public uint BaseMipLevel;
        public uint LevelCount;
        public uint BaseArrayLayer;
        public uint LayerCount;
    }

    internal struct VkImageSubresourceLayers
    {
        public uint AspectMask;
        public uint MipLevel;
        public uint BaseArrayLayer;
        public uint LayerCount;
    }

    internal struct VkImageMemoryBarrier
    {
        public uint SType;
        public nint PNext;
        public uint SrcAccessMask;
        public uint DstAccessMask;
        public int OldLayout;
        public int NewLayout;
        public uint SrcQueueFamilyIndex;
        public uint DstQueueFamilyIndex;
        public ulong Image;
        public VkImageSubresourceRange SubresourceRange;
    }

    internal struct VkBufferImageCopy
    {
        public ulong BufferOffset;
        public uint BufferRowLength;
        public uint BufferImageHeight;
        public VkImageSubresourceLayers ImageSubresource;
        public VkOffset3D ImageOffset;
        public VkExtent3D ImageExtent;
    }

    internal struct VkOffset3D
    {
        public int X;
        public int Y;
        public int Z;
    }

    internal struct VkSubmitInfo
    {
        public uint SType;
        public nint PNext;
        public uint WaitSemaphoreCount;
        public nint PWaitSemaphores;
        public nint PWaitDstStageMask;
        public uint CommandBufferCount;
        public nint PCommandBuffers;
        public uint SignalSemaphoreCount;
        public nint PSignalSemaphores;
    }

    internal struct VkQueueFamilyProperties
    {
        public uint QueueFlags;
        public uint QueueCount;
        public uint TimestampValidBits;
        public VkExtent3D MinImageTransferGranularity;
    }

    internal struct VkSemaphoreCreateInfo
    {
        public uint SType;
        public nint PNext;
        public uint Flags;
    }

    internal struct VkSemaphoreTypeCreateInfo
    {
        public uint SType;
        public nint PNext;
        public int SemaphoreType;
        public ulong InitialValue;
    }

    internal struct VkImportSemaphoreWin32HandleInfoKHR
    {
        public uint SType;
        public nint PNext;
        public ulong Semaphore;
        public uint Flags;
        public uint HandleType;
        public nint Handle;
        public nint Name;
    }

    internal struct VkImportMemoryFdInfoKHR
    {
        public uint SType;
        public nint PNext;
        public uint HandleType;
        public int Fd;
    }

    internal struct VkSubresourceLayout
    {
        public ulong Offset;
        public ulong Size;
        public ulong RowPitch;
        public ulong ArrayPitch;
        public ulong DepthPitch;
    }

    internal struct VkImageDrmFormatModifierExplicitCreateInfoEXT
    {
        public uint SType;
        public nint PNext;
        public ulong DrmFormatModifier;
        public uint DrmFormatModifierPlaneCount;
        public nint PPlaneLayouts;
    }

    internal struct VkImportSemaphoreFdInfoKHR
    {
        public uint SType;
        public nint PNext;
        public ulong Semaphore;
        public uint Flags;
        public uint HandleType;
        public int Fd;
    }

    internal struct VkTimelineSemaphoreSubmitInfo
    {
        public uint SType;
        public nint PNext;
        public uint WaitSemaphoreValueCount;
        public nint PWaitSemaphoreValues;
        public uint SignalSemaphoreValueCount;
        public nint PSignalSemaphoreValues;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceIDProperties
    {
        public uint SType;
        public nint PNext;
        public fixed byte DeviceUuid[16];
        public fixed byte DriverUuid[16];
        public fixed byte DeviceLuid[8];
        public uint DeviceNodeMask;
        public uint DeviceLuidValid;
    }

    internal struct VkSemaphoreWaitInfo
    {
        public uint SType;
        public nint PNext;
        public uint Flags;
        public uint SemaphoreCount;
        public ulong* PSemaphores;
        public ulong* PValues;
    }
}