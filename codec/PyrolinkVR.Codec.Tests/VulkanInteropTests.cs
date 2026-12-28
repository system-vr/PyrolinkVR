using System.Runtime.InteropServices;
using Xunit;

namespace PyrolinkVR.Codec.Tests;

public sealed class VulkanInteropTests
{
    [Fact]
    public void Vulkan_external_memory_and_timeline_structure_types_match_spec()
    {
        // Guard the exact Khronos VkStructureType values used across VkImageCreateInfo,
        // VkMemoryAllocateInfo, VkImportMemoryFdInfoKHR, VkImportSemaphoreFdInfoKHR, and
        // VkSubmitInfo pNext chains; wrong sType values cause drivers to ignore external flags.
        Assert.Equal(1000059001u, Vulkan.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2);
        Assert.Equal(1000071004u, Vulkan.VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES);
        Assert.Equal(1000072001u, Vulkan.VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO);
        Assert.Equal(1000073000u, Vulkan.VK_STRUCTURE_TYPE_IMPORT_MEMORY_WIN32_HANDLE_INFO_KHR);
        Assert.Equal(1000074000u, Vulkan.VK_STRUCTURE_TYPE_IMPORT_MEMORY_FD_INFO_KHR);
        Assert.Equal(1000078000u, Vulkan.VK_STRUCTURE_TYPE_IMPORT_SEMAPHORE_WIN32_HANDLE_INFO_KHR);
        Assert.Equal(1000079000u, Vulkan.VK_STRUCTURE_TYPE_IMPORT_SEMAPHORE_FD_INFO_KHR);
        Assert.Equal(1000127001u, Vulkan.VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO);
        Assert.Equal(1000158004u, Vulkan.VK_STRUCTURE_TYPE_IMAGE_DRM_FORMAT_MODIFIER_EXPLICIT_CREATE_INFO_EXT);
        Assert.Equal(1000207002u, Vulkan.VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO);
        Assert.Equal(1000207003u, Vulkan.VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO);
    }

    [Fact]
    public unsafe void Vulkan_external_interop_structs_match_64bit_c_abi_sizes()
    {
        if (IntPtr.Size != 8)
            return;

        Assert.Equal(24, Marshal.SizeOf<Vulkan.VkExternalMemoryImageCreateInfo>());
        Assert.Equal(32, Marshal.SizeOf<Vulkan.VkMemoryDedicatedAllocateInfo>());
        Assert.Equal(24, Marshal.SizeOf<Vulkan.VkImportMemoryFdInfoKHR>());
        Assert.Equal(40, Marshal.SizeOf<Vulkan.VkImportSemaphoreFdInfoKHR>());
        Assert.Equal(48, Marshal.SizeOf<Vulkan.VkTimelineSemaphoreSubmitInfo>());
        Assert.Equal(64, Marshal.SizeOf<Vulkan.VkPhysicalDeviceIDProperties>());
    }

    [Fact]
    public void Dxgi_adapter_scoring_prefers_discrete_gpu_over_igpu_and_rejects_warp()
    {
        const ulong gb = 1024UL * 1024UL * 1024UL;
        var rtx3080 = CodecDevice.ScoreDxgiAdapter(0x10DEu, 10UL * gb, isSoftware: false);
        var radeon = CodecDevice.ScoreDxgiAdapter(0x1002u, 16UL * gb, isSoftware: false);
        var intelArc = CodecDevice.ScoreDxgiAdapter(0x8086u, 8UL * gb, isSoftware: false);
        var intelUhd770 = CodecDevice.ScoreDxgiAdapter(0x8086u, 128UL * 1024UL * 1024UL, isSoftware: false);
        var warp = CodecDevice.ScoreDxgiAdapter(0x1414u, 0UL, isSoftware: true);

        Assert.True(rtx3080 > intelUhd770);
        Assert.True(radeon > intelUhd770);
        Assert.True(intelArc > intelUhd770);
        Assert.True(intelUhd770 > 0);
        Assert.True(warp < 0);
    }
}
