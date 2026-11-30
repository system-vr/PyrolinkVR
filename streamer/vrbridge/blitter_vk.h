#pragma once

#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>

#include "frame_channel.h"
#include "pose_state.h"
#include "vr_log.h"
#include "vr_math.h"
#include "vr_shaders_spv.inc"

#include <dlfcn.h>
#include <unistd.h>

#include <algorithm>
#include <array>
#include <cstring>
#include <map>
#include <sstream>
#include <string>
#include <vector>

namespace pyrolinkvr::bridge {

struct VkBlitPushConstants {
    float uv_offset[2];
    float uv_scale[2];
    float encode_srgb;
    float reproject;
    float alpha_out_border;
    float pad0;
    float eye_tan[4];
    float par_tan[4];
    float rot_r0[4];
    float rot_r1[4];
    float rot_r2[4];
};
static_assert(sizeof(VkBlitPushConstants) == 112);

struct VkImportedImage {
    VkImage image = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    VkImageView view = VK_NULL_HANDLE;
    uint32_t width = 0;
    uint32_t height = 0;
    VkFormat format = VK_FORMAT_UNDEFINED;
    bool is_linear_in_shader = false;
    bool initialized_layout = false;
};

struct VkExportedTarget {
    VkImage image = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    VkImageView view = VK_NULL_HANDLE;
    VkFramebuffer framebuffer = VK_NULL_HANDLE;
    VkBuffer staging = VK_NULL_HANDLE;
    VkDeviceMemory staging_memory = VK_NULL_HANDLE;
    void* staging_mapped = nullptr;
    VkFence fence = VK_NULL_HANDLE;
    VkCommandPool cmd_pool = VK_NULL_HANDLE;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    VkDescriptorPool desc_pool = VK_NULL_HANDLE;
    int exported_fd = -1;
    uint32_t stride = 0;
};

class VkBlitter {
public:
    ~VkBlitter() { release(); }

    bool init() {
        lib_ = ::dlopen("libvulkan.so.1", RTLD_NOW | RTLD_LOCAL);
        if (lib_ == nullptr) lib_ = ::dlopen("libvulkan.so", RTLD_NOW | RTLD_LOCAL);
        if (lib_ == nullptr) {
            log("libvulkan.so.1 not found; Linux VR driver requires Vulkan");
            return false;
        }

        vkGetInstanceProcAddr_ = reinterpret_cast<PFN_vkGetInstanceProcAddr>(
            ::dlsym(lib_, "vkGetInstanceProcAddr"));
        if (vkGetInstanceProcAddr_ == nullptr) {
            log("vkGetInstanceProcAddr missing in libvulkan.so.1");
            return false;
        }

        auto vkEnumInstanceExts = reinterpret_cast<PFN_vkEnumerateInstanceExtensionProperties>(
            vkGetInstanceProcAddr_(VK_NULL_HANDLE, "vkEnumerateInstanceExtensionProperties"));
        auto vkCreateInstance = reinterpret_cast<PFN_vkCreateInstance>(
            vkGetInstanceProcAddr_(VK_NULL_HANDLE, "vkCreateInstance"));
        if (vkEnumInstanceExts == nullptr || vkCreateInstance == nullptr) {
            log("Vulkan loader missing global entrypoints");
            return false;
        }

        std::vector<const char*> inst_exts;
        uint32_t inst_ext_count = 0;
        if (vkEnumInstanceExts(nullptr, &inst_ext_count, nullptr) == VK_SUCCESS && inst_ext_count > 0) {
            std::vector<VkExtensionProperties> avail(inst_ext_count);
            vkEnumInstanceExts(nullptr, &inst_ext_count, avail.data());
            auto has_ext = [&](const char* name) {
                for (const auto& e : avail) {
                    if (std::strcmp(e.extensionName, name) == 0) return true;
                }
                return false;
            };
            if (has_ext(VK_KHR_GET_PHYSICAL_DEVICE_PROPERTIES_2_EXTENSION_NAME)) {
                inst_exts.push_back(VK_KHR_GET_PHYSICAL_DEVICE_PROPERTIES_2_EXTENSION_NAME);
            }
            if (has_ext(VK_KHR_EXTERNAL_MEMORY_CAPABILITIES_EXTENSION_NAME)) {
                inst_exts.push_back(VK_KHR_EXTERNAL_MEMORY_CAPABILITIES_EXTENSION_NAME);
            }
            if (has_ext(VK_KHR_EXTERNAL_SEMAPHORE_CAPABILITIES_EXTENSION_NAME)) {
                inst_exts.push_back(VK_KHR_EXTERNAL_SEMAPHORE_CAPABILITIES_EXTENSION_NAME);
            }
        }

        VkApplicationInfo app{};
        app.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO;
        app.pApplicationName = "PyrolinkVR-Driver";
        app.applicationVersion = 1;
        app.pEngineName = "PyrolinkVR";
        app.engineVersion = 1;
        app.apiVersion = VK_API_VERSION_1_2;

        VkInstanceCreateInfo ici{};
        ici.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO;
        ici.pApplicationInfo = &app;
        ici.enabledExtensionCount = static_cast<uint32_t>(inst_exts.size());
        ici.ppEnabledExtensionNames = inst_exts.data();
        if (vkCreateInstance(&ici, nullptr, &instance_) != VK_SUCCESS || instance_ == VK_NULL_HANDLE) {
            // Retry with Vulkan 1.1 if loader rejected 1.2 apiVersion.
            app.apiVersion = VK_API_VERSION_1_1;
            if (vkCreateInstance(&ici, nullptr, &instance_) != VK_SUCCESS || instance_ == VK_NULL_HANDLE) {
                log("vkCreateInstance failed");
                return false;
            }
        }

        if (!load_instance_procs()) {
            log("failed to load Vulkan instance functions");
            return false;
        }

        if (!pick_physical_device()) {
            log("no suitable Vulkan physical device found");
            return false;
        }

        if (!create_device_and_queues()) {
            log("failed to create Vulkan logical device");
            return false;
        }

        if (!create_pipeline_objects()) {
            log("failed to create Vulkan blit pipeline");
            return false;
        }

        if (ext_semaphore_fd_ && timeline_sem_supported_) {
            create_exported_semaphore();
        }
        return true;
    }

    bool supports_external_fd() const { return ext_memory_fd_; }
    bool supports_timeline_sem() const { return exported_semaphore_ != VK_NULL_HANDLE && exported_sem_fd_ >= 0; }
    int exported_semaphore_fd() const { return exported_sem_fd_; }
    uint32_t queue_family_index() const { return queue_family_; }

    bool import_external_fd_image(int fd, uint32_t width, uint32_t height, VkFormat fmt,
                                  uint32_t samples, bool is_depth, VkImportedImage& out) {
        if (device_ == VK_NULL_HANDLE || fd < 0 || width == 0 || height == 0) {
            if (fd >= 0) ::close(fd);
            return false;
        }

        VkExternalMemoryImageCreateInfo ext_info{};
        ext_info.sType = VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO;
        ext_info.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;

        VkImageCreateInfo ici{};
        ici.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO;
        ici.pNext = &ext_info;
        ici.imageType = VK_IMAGE_TYPE_2D;
        ici.format = fmt;
        ici.extent = {width, height, 1};
        ici.mipLevels = 1;
        ici.arrayLayers = 1;
        ici.samples = samples > 1 ? static_cast<VkSampleCountFlagBits>(samples) : VK_SAMPLE_COUNT_1_BIT;
        ici.tiling = VK_IMAGE_TILING_OPTIMAL;
        ici.usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT |
                    VK_IMAGE_USAGE_TRANSFER_DST_BIT |
                    (is_depth ? VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT
                              : VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT);
        ici.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;

        VkImage image = VK_NULL_HANDLE;
        if (vkCreateImage_(device_, &ici, nullptr, &image) != VK_SUCCESS) {
            ::close(fd);
            return false;
        }

        VkMemoryRequirements req{};
        vkGetImageMemoryRequirements_(device_, image, &req);
        uint32_t mem_type = find_memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        if (mem_type == UINT32_MAX) mem_type = find_memory_type(req.memoryTypeBits, 0);
        if (mem_type == UINT32_MAX) {
            vkDestroyImage_(device_, image, nullptr);
            ::close(fd);
            return false;
        }

        VkMemoryDedicatedAllocateInfo ded_info{};
        ded_info.sType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO;
        ded_info.image = image;

        VkImportMemoryFdInfoKHR import_info{};
        import_info.sType = VK_STRUCTURE_TYPE_IMPORT_MEMORY_FD_INFO_KHR;
        import_info.pNext = &ded_info;
        import_info.handleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;
        import_info.fd = fd;

        VkMemoryAllocateInfo mai{};
        mai.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO;
        mai.pNext = &import_info;
        mai.allocationSize = req.size;
        mai.memoryTypeIndex = mem_type;

        VkDeviceMemory memory = VK_NULL_HANDLE;
        if (vkAllocateMemory_(device_, &mai, nullptr, &memory) != VK_SUCCESS) {
            // Retry without dedicated allocation in case creator suballocated.
            import_info.pNext = nullptr;
            if (vkAllocateMemory_(device_, &mai, nullptr, &memory) != VK_SUCCESS) {
                vkDestroyImage_(device_, image, nullptr);
                ::close(fd);
                return false;
            }
        }
        // Vulkan owns `fd` once vkAllocateMemory succeeds.
        if (vkBindImageMemory_(device_, image, memory, 0) != VK_SUCCESS) {
            vkFreeMemory_(device_, memory, nullptr);
            vkDestroyImage_(device_, image, nullptr);
            return false;
        }

        VkImageView view = VK_NULL_HANDLE;
        if (!is_depth) {
            VkImageViewCreateInfo vci{};
            vci.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
            vci.image = image;
            vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
            vci.format = fmt;
            vci.components = {VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY,
                              VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY};
            vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            if (vkCreateImageView_(device_, &vci, nullptr, &view) != VK_SUCCESS) {
                vkFreeMemory_(device_, memory, nullptr);
                vkDestroyImage_(device_, image, nullptr);
                return false;
            }
        }

        out.image = image;
        out.memory = memory;
        out.view = view;
        out.width = width;
        out.height = height;
        out.format = fmt;
        out.is_linear_in_shader = format_linearizes_on_sample(fmt);
        out.initialized_layout = false;
        return true;
    }

    void destroy_imported_image(VkImportedImage& img) {
        if (device_ == VK_NULL_HANDLE) return;
        if (img.view != VK_NULL_HANDLE) { vkDestroyImageView_(device_, img.view, nullptr); img.view = VK_NULL_HANDLE; }
        if (img.image != VK_NULL_HANDLE) { vkDestroyImage_(device_, img.image, nullptr); img.image = VK_NULL_HANDLE; }
        if (img.memory != VK_NULL_HANDLE) { vkFreeMemory_(device_, img.memory, nullptr); img.memory = VK_NULL_HANDLE; }
    }

    bool create_target(uint32_t width, uint32_t height, VkExportedTarget& t) {
        t.stride = pyrolinkvr::FrameChannelStride(width);
        const VkDeviceSize staging_bytes = static_cast<VkDeviceSize>(t.stride) * height;

        VkExternalMemoryImageCreateInfo ext_info{};
        ext_info.sType = VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO;
        ext_info.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;

        VkImageCreateInfo ici{};
        ici.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO;
        ici.pNext = (ext_memory_fd_ && vkGetMemoryFdKHR_ != nullptr) ? &ext_info : nullptr;
        ici.imageType = VK_IMAGE_TYPE_2D;
        ici.format = VK_FORMAT_B8G8R8A8_UNORM;
        ici.extent = {width, height, 1};
        ici.mipLevels = 1;
        ici.arrayLayers = 1;
        ici.samples = VK_SAMPLE_COUNT_1_BIT;
        ici.tiling = VK_IMAGE_TILING_OPTIMAL;
        // Must match GpuPlane.ImportLinuxFdTexture(isDmaBuf=false) identically for OPAQUE_FD dedicated import.
        ici.usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
        ici.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;

        if (vkCreateImage_(device_, &ici, nullptr, &t.image) != VK_SUCCESS) return false;

        VkMemoryRequirements req{};
        vkGetImageMemoryRequirements_(device_, t.image, &req);
        uint32_t mem_type = find_memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        if (mem_type == UINT32_MAX) mem_type = find_memory_type(req.memoryTypeBits, 0);
        if (mem_type == UINT32_MAX) { destroy_target(t); return false; }

        VkMemoryDedicatedAllocateInfo ded_info{};
        ded_info.sType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO;
        ded_info.image = t.image;

        VkExportMemoryAllocateInfo export_info{};
        export_info.sType = VK_STRUCTURE_TYPE_EXPORT_MEMORY_ALLOCATE_INFO;
        export_info.pNext = &ded_info;
        export_info.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;

        VkMemoryAllocateInfo mai{};
        mai.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO;
        mai.pNext = (ext_memory_fd_ && vkGetMemoryFdKHR_ != nullptr) ? static_cast<void*>(&export_info)
                                                                     : static_cast<void*>(&ded_info);
        mai.allocationSize = req.size;
        mai.memoryTypeIndex = mem_type;

        if (vkAllocateMemory_(device_, &mai, nullptr, &t.memory) != VK_SUCCESS) {
            destroy_target(t);
            return false;
        }
        if (vkBindImageMemory_(device_, t.image, t.memory, 0) != VK_SUCCESS) {
            destroy_target(t);
            return false;
        }

        if (ext_memory_fd_ && vkGetMemoryFdKHR_ != nullptr) {
            VkMemoryGetFdInfoKHR get_fd{};
            get_fd.sType = VK_STRUCTURE_TYPE_MEMORY_GET_FD_INFO_KHR;
            get_fd.memory = t.memory;
            get_fd.handleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;
            if (vkGetMemoryFdKHR_(device_, &get_fd, &t.exported_fd) != VK_SUCCESS) {
                t.exported_fd = -1;
            }
        }

        VkImageViewCreateInfo vci{};
        vci.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
        vci.image = t.image;
        vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vci.format = VK_FORMAT_B8G8R8A8_UNORM;
        vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        if (vkCreateImageView_(device_, &vci, nullptr, &t.view) != VK_SUCCESS) {
            destroy_target(t);
            return false;
        }

        VkFramebufferCreateInfo fbci{};
        fbci.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO;
        fbci.renderPass = render_pass_;
        fbci.attachmentCount = 1;
        fbci.pAttachments = &t.view;
        fbci.width = width;
        fbci.height = height;
        fbci.layers = 1;
        if (vkCreateFramebuffer_(device_, &fbci, nullptr, &t.framebuffer) != VK_SUCCESS) {
            destroy_target(t);
            return false;
        }

        VkBufferCreateInfo bci{};
        bci.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO;
        bci.size = staging_bytes;
        bci.usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT;
        bci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        if (vkCreateBuffer_(device_, &bci, nullptr, &t.staging) != VK_SUCCESS) {
            destroy_target(t);
            return false;
        }

        VkMemoryRequirements breq{};
        vkGetBufferMemoryRequirements_(device_, t.staging, &breq);
        uint32_t host_type = find_memory_type(
            breq.memoryTypeBits,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT | VK_MEMORY_PROPERTY_HOST_CACHED_BIT);
        if (host_type == UINT32_MAX) {
            host_type = find_memory_type(
                breq.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
        }
        if (host_type == UINT32_MAX) { destroy_target(t); return false; }

        VkMemoryAllocateInfo bmai{};
        bmai.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO;
        bmai.allocationSize = breq.size;
        bmai.memoryTypeIndex = host_type;
        if (vkAllocateMemory_(device_, &bmai, nullptr, &t.staging_memory) != VK_SUCCESS ||
            vkBindBufferMemory_(device_, t.staging, t.staging_memory, 0) != VK_SUCCESS ||
            vkMapMemory_(device_, t.staging_memory, 0, staging_bytes, 0, &t.staging_mapped) != VK_SUCCESS) {
            destroy_target(t);
            return false;
        }

        VkFenceCreateInfo fci{};
        fci.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO;
        fci.flags = VK_FENCE_CREATE_SIGNALED_BIT;
        if (vkCreateFence_(device_, &fci, nullptr, &t.fence) != VK_SUCCESS) {
            destroy_target(t);
            return false;
        }

        VkCommandPoolCreateInfo cpci{};
        cpci.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO;
        cpci.queueFamilyIndex = queue_family_;
        cpci.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
        if (vkCreateCommandPool_(device_, &cpci, nullptr, &t.cmd_pool) != VK_SUCCESS) {
            destroy_target(t);
            return false;
        }

        VkCommandBufferAllocateInfo cbai{};
        cbai.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO;
        cbai.commandPool = t.cmd_pool;
        cbai.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
        cbai.commandBufferCount = 1;
        if (vkAllocateCommandBuffers_(device_, &cbai, &t.cmd) != VK_SUCCESS) {
            destroy_target(t);
            return false;
        }

        VkDescriptorPoolSize pool_size{VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 64};
        VkDescriptorPoolCreateInfo dpci{};
        dpci.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO;
        dpci.maxSets = 64;
        dpci.poolSizeCount = 1;
        dpci.pPoolSizes = &pool_size;
        if (vkCreateDescriptorPool_(device_, &dpci, nullptr, &t.desc_pool) != VK_SUCCESS) {
            destroy_target(t);
            return false;
        }
        return true;
    }

    void destroy_target(VkExportedTarget& t) {
        if (device_ == VK_NULL_HANDLE) return;
        if (t.exported_fd >= 0) { ::close(t.exported_fd); t.exported_fd = -1; }
        if (t.desc_pool != VK_NULL_HANDLE) { vkDestroyDescriptorPool_(device_, t.desc_pool, nullptr); t.desc_pool = VK_NULL_HANDLE; }
        if (t.cmd_pool != VK_NULL_HANDLE) { vkDestroyCommandPool_(device_, t.cmd_pool, nullptr); t.cmd_pool = VK_NULL_HANDLE; }
        t.cmd = VK_NULL_HANDLE;
        if (t.fence != VK_NULL_HANDLE) { vkDestroyFence_(device_, t.fence, nullptr); t.fence = VK_NULL_HANDLE; }
        if (t.staging_mapped != nullptr) { vkUnmapMemory_(device_, t.staging_memory); t.staging_mapped = nullptr; }
        if (t.staging != VK_NULL_HANDLE) { vkDestroyBuffer_(device_, t.staging, nullptr); t.staging = VK_NULL_HANDLE; }
        if (t.staging_memory != VK_NULL_HANDLE) { vkFreeMemory_(device_, t.staging_memory, nullptr); t.staging_memory = VK_NULL_HANDLE; }
        if (t.framebuffer != VK_NULL_HANDLE) { vkDestroyFramebuffer_(device_, t.framebuffer, nullptr); t.framebuffer = VK_NULL_HANDLE; }
        if (t.view != VK_NULL_HANDLE) { vkDestroyImageView_(device_, t.view, nullptr); t.view = VK_NULL_HANDLE; }
        if (t.image != VK_NULL_HANDLE) { vkDestroyImage_(device_, t.image, nullptr); t.image = VK_NULL_HANDLE; }
        if (t.memory != VK_NULL_HANDLE) { vkFreeMemory_(device_, t.memory, nullptr); t.memory = VK_NULL_HANDLE; }
    }

    struct BlitDraw {
        VkImportedImage* source = nullptr;
        vr::VRTextureBounds_t bounds{};
        float x = 0, y = 0, w = 0, h = 0;
        bool alpha_blend = false;
        const EyeReprojParams* reproj = nullptr;
    };

    bool submit_frame_blit(VkExportedTarget& target, uint32_t target_w, uint32_t target_h,
                           const std::vector<BlitDraw>& draws, bool copy_to_staging,
                           uint64_t signal_timeline_val) {
        if (draws.empty() || target.framebuffer == VK_NULL_HANDLE ||
            target.cmd_pool == VK_NULL_HANDLE || target.cmd == VK_NULL_HANDLE ||
            target.desc_pool == VK_NULL_HANDLE) {
            return false;
        }

        vkWaitForFences_(device_, 1, &target.fence, VK_TRUE, UINT64_MAX);
        vkResetFences_(device_, 1, &target.fence);
        vkResetCommandPool_(device_, target.cmd_pool, 0);
        vkResetDescriptorPool_(device_, target.desc_pool, 0);

        VkCommandBufferBeginInfo cbi{};
        cbi.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO;
        cbi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
        if (vkBeginCommandBuffer_(target.cmd, &cbi) != VK_SUCCESS) {
            log("vkBeginCommandBuffer failed");
            return false;
        }

        std::vector<VkImageMemoryBarrier> pre_barriers;
        for (const auto& d : draws) {
            if (d.source == nullptr || d.source->image == VK_NULL_HANDLE) continue;
            if (!d.source->initialized_layout) {
                VkImageMemoryBarrier b{};
                b.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
                b.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
                b.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                b.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                b.image = d.source->image;
                b.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
                b.srcAccessMask = VK_ACCESS_MEMORY_WRITE_BIT;
                b.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
                pre_barriers.push_back(b);
                d.source->initialized_layout = true;
            }
        }
        {
            VkImageMemoryBarrier tb{};
            tb.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
            tb.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
            tb.newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
            tb.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            tb.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            tb.image = target.image;
            tb.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            tb.srcAccessMask = 0;
            tb.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            pre_barriers.push_back(tb);
        }
        vkCmdPipelineBarrier_(target.cmd, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT,
                              VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                              0, 0, nullptr, 0, nullptr,
                              static_cast<uint32_t>(pre_barriers.size()), pre_barriers.data());

        VkClearValue clear_val{};
        VkRenderPassBeginInfo rpbi{};
        rpbi.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO;
        rpbi.renderPass = render_pass_;
        rpbi.framebuffer = target.framebuffer;
        rpbi.renderArea = {{0, 0}, {target_w, target_h}};
        rpbi.clearValueCount = 1;
        rpbi.pClearValues = &clear_val;
        vkCmdBeginRenderPass_(target.cmd, &rpbi, VK_SUBPASS_CONTENTS_INLINE);

        for (const auto& d : draws) {
            if (d.source == nullptr || d.source->view == VK_NULL_HANDLE) continue;
            VkDescriptorSet dset = VK_NULL_HANDLE;
            VkDescriptorSetAllocateInfo dsai{};
            dsai.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO;
            dsai.descriptorPool = target.desc_pool;
            dsai.descriptorSetCount = 1;
            dsai.pSetLayouts = &desc_layout_;
            if (vkAllocateDescriptorSets_(device_, &dsai, &dset) != VK_SUCCESS) continue;

            VkDescriptorImageInfo img_info{};
            img_info.sampler = sampler_;
            img_info.imageView = d.source->view;
            img_info.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

            VkWriteDescriptorSet write{};
            write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
            write.dstSet = dset;
            write.dstBinding = 0;
            write.descriptorCount = 1;
            write.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
            write.pImageInfo = &img_info;
            vkUpdateDescriptorSets_(device_, 1, &write, 0, nullptr);

            VkViewport vp{d.x, d.y, d.w, d.h, 0.0f, 1.0f};
            VkRect2D scissor{
                {static_cast<int32_t>(d.x), static_cast<int32_t>(d.y)},
                {static_cast<uint32_t>(d.w), static_cast<uint32_t>(d.h)}
            };
            vkCmdSetViewport_(target.cmd, 0, 1, &vp);
            vkCmdSetScissor_(target.cmd, 0, 1, &scissor);
            vkCmdBindPipeline_(target.cmd, VK_PIPELINE_BIND_POINT_GRAPHICS,
                               d.alpha_blend ? pipeline_blend_ : pipeline_opaque_);
            vkCmdBindDescriptorSets_(target.cmd, VK_PIPELINE_BIND_POINT_GRAPHICS,
                                     pipeline_layout_, 0, 1, &dset, 0, nullptr);

            VkBlitPushConstants pc{};
            pc.uv_offset[0] = d.bounds.uMin;
            pc.uv_offset[1] = d.bounds.vMin;
            pc.uv_scale[0] = d.bounds.uMax - d.bounds.uMin;
            pc.uv_scale[1] = d.bounds.vMax - d.bounds.vMin;
            pc.encode_srgb = d.source->is_linear_in_shader ? 1.0f : 0.0f;
            if (d.reproj != nullptr && d.reproj->active) {
                pc.reproject = 1.0f;
                pc.alpha_out_border = d.alpha_blend ? 0.0f : 1.0f;
                for (int k = 0; k < 4; ++k) {
                    pc.eye_tan[k] = d.reproj->eye_tan[k];
                    pc.par_tan[k] = d.reproj->par_tan[k];
                }
                for (int k = 0; k < 3; ++k) {
                    pc.rot_r0[k] = d.reproj->rot_r0[k];
                    pc.rot_r1[k] = d.reproj->rot_r1[k];
                    pc.rot_r2[k] = d.reproj->rot_r2[k];
                }
            }
            vkCmdPushConstants_(target.cmd, pipeline_layout_,
                                VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                                0, sizeof(pc), &pc);
            vkCmdDraw_(target.cmd, 3, 1, 0, 0);
        }

        vkCmdEndRenderPass_(target.cmd);

        if (copy_to_staging) {
            VkImageMemoryBarrier to_src{};
            to_src.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
            to_src.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
            to_src.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            to_src.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            to_src.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            to_src.image = target.image;
            to_src.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            to_src.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            to_src.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            vkCmdPipelineBarrier_(target.cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                                  VK_PIPELINE_STAGE_TRANSFER_BIT,
                                  0, 0, nullptr, 0, nullptr, 1, &to_src);

            VkBufferImageCopy region{};
            region.bufferRowLength = target.stride / 4;
            region.bufferImageHeight = target_h;
            region.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
            region.imageExtent = {target_w, target_h, 1};
            vkCmdCopyImageToBuffer_(target.cmd, target.image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                    target.staging, 1, &region);
        } else {
            VkImageMemoryBarrier to_read{};
            to_read.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
            to_read.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
            to_read.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            to_read.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            to_read.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            to_read.image = target.image;
            to_read.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            to_read.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            to_read.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
            vkCmdPipelineBarrier_(target.cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                                  VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                                  0, 0, nullptr, 0, nullptr, 1, &to_read);
        }

        if (vkEndCommandBuffer_(target.cmd) != VK_SUCCESS) {
            log("vkEndCommandBuffer failed");
            return false;
        }

        VkTimelineSemaphoreSubmitInfo tsi{};
        VkSubmitInfo si{};
        si.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO;
        si.commandBufferCount = 1;
        si.pCommandBuffers = &target.cmd;
        if (signal_timeline_val != 0 && exported_semaphore_ != VK_NULL_HANDLE) {
            tsi.sType = VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO;
            tsi.signalSemaphoreValueCount = 1;
            tsi.pSignalSemaphoreValues = &signal_timeline_val;
            si.pNext = &tsi;
            si.signalSemaphoreCount = 1;
            si.pSignalSemaphores = &exported_semaphore_;
        }
        const VkResult sub_res = vkQueueSubmit_(queue_, 1, &si, target.fence);
        if (sub_res != VK_SUCCESS) {
            std::ostringstream err;
            err << "vkQueueSubmit failed: " << static_cast<int>(sub_res);
            log(err.str());
            return false;
        }
        return true;
    }

    void wait_idle() {
        if (device_ != VK_NULL_HANDLE && vkDeviceWaitIdle_ != nullptr) {
            vkDeviceWaitIdle_(device_);
        }
    }

    void wait_target_fence(VkExportedTarget& target) {
        if (device_ != VK_NULL_HANDLE && target.fence != VK_NULL_HANDLE) {
            vkWaitForFences_(device_, 1, &target.fence, VK_TRUE, UINT64_MAX);
        }
    }

    void release() {
        if (device_ != VK_NULL_HANDLE) {
            if (vkDeviceWaitIdle_) vkDeviceWaitIdle_(device_);
            if (exported_sem_fd_ >= 0) { ::close(exported_sem_fd_); exported_sem_fd_ = -1; }
            if (exported_semaphore_ != VK_NULL_HANDLE) {
                vkDestroySemaphore_(device_, exported_semaphore_, nullptr);
                exported_semaphore_ = VK_NULL_HANDLE;
            }
            if (pipeline_opaque_ != VK_NULL_HANDLE) { vkDestroyPipeline_(device_, pipeline_opaque_, nullptr); pipeline_opaque_ = VK_NULL_HANDLE; }
            if (pipeline_blend_ != VK_NULL_HANDLE) { vkDestroyPipeline_(device_, pipeline_blend_, nullptr); pipeline_blend_ = VK_NULL_HANDLE; }
            if (pipeline_layout_ != VK_NULL_HANDLE) { vkDestroyPipelineLayout_(device_, pipeline_layout_, nullptr); pipeline_layout_ = VK_NULL_HANDLE; }
            if (desc_layout_ != VK_NULL_HANDLE) { vkDestroyDescriptorSetLayout_(device_, desc_layout_, nullptr); desc_layout_ = VK_NULL_HANDLE; }
            if (render_pass_ != VK_NULL_HANDLE) { vkDestroyRenderPass_(device_, render_pass_, nullptr); render_pass_ = VK_NULL_HANDLE; }
            if (sampler_ != VK_NULL_HANDLE) { vkDestroySampler_(device_, sampler_, nullptr); sampler_ = VK_NULL_HANDLE; }
            if (vkDestroyDevice_) vkDestroyDevice_(device_, nullptr);
            device_ = VK_NULL_HANDLE;
        }
        if (instance_ != VK_NULL_HANDLE) {
            if (vkDestroyInstance_) vkDestroyInstance_(instance_, nullptr);
            instance_ = VK_NULL_HANDLE;
        }
        if (lib_ != nullptr) {
            ::dlclose(lib_);
            lib_ = nullptr;
        }
    }

private:
    static bool format_linearizes_on_sample(VkFormat fmt) {
        switch (fmt) {
        case VK_FORMAT_R8G8B8A8_SRGB:
        case VK_FORMAT_B8G8R8A8_SRGB:
        case VK_FORMAT_R16G16B16A16_SFLOAT:
        case VK_FORMAT_B10G11R11_UFLOAT_PACK32:
            return true;
        default:
            return false;
        }
    }

    uint32_t find_memory_type(uint32_t type_bits, VkMemoryPropertyFlags required) const {
        for (uint32_t i = 0; i < mem_props_.memoryTypeCount; ++i) {
            if ((type_bits & (1u << i)) != 0 &&
                (mem_props_.memoryTypes[i].propertyFlags & required) == required) {
                return i;
            }
        }
        return UINT32_MAX;
    }

    bool load_instance_procs() {
        auto load = [&](auto& fn, const char* name) {
            fn = reinterpret_cast<std::remove_reference_t<decltype(fn)>>(vkGetInstanceProcAddr_(instance_, name));
            return fn != nullptr;
        };
        if (!load(vkDestroyInstance_, "vkDestroyInstance") ||
            !load(vkEnumeratePhysicalDevices_, "vkEnumeratePhysicalDevices") ||
            !load(vkGetPhysicalDeviceProperties_, "vkGetPhysicalDeviceProperties") ||
            !load(vkGetPhysicalDeviceMemoryProperties_, "vkGetPhysicalDeviceMemoryProperties") ||
            !load(vkGetPhysicalDeviceQueueFamilyProperties_, "vkGetPhysicalDeviceQueueFamilyProperties") ||
            !load(vkEnumerateDeviceExtensionProperties_, "vkEnumerateDeviceExtensionProperties") ||
            !load(vkCreateDevice_, "vkCreateDevice") ||
            !load(vkGetDeviceProcAddr_, "vkGetDeviceProcAddr")) {
            return false;
        }
        vkGetPhysicalDeviceFeatures2_ = reinterpret_cast<PFN_vkGetPhysicalDeviceFeatures2>(
            vkGetInstanceProcAddr_(instance_, "vkGetPhysicalDeviceFeatures2"));
        return true;
    }

    bool pick_physical_device() {
        uint32_t count = 0;
        if (vkEnumeratePhysicalDevices_(instance_, &count, nullptr) != VK_SUCCESS || count == 0) return false;
        std::vector<VkPhysicalDevice> devs(count);
        vkEnumeratePhysicalDevices_(instance_, &count, devs.data());

        int best_score = -1;
        for (VkPhysicalDevice pd : devs) {
            VkPhysicalDeviceProperties props{};
            vkGetPhysicalDeviceProperties_(pd, &props);
            uint32_t qf_count = 0;
            vkGetPhysicalDeviceQueueFamilyProperties_(pd, &qf_count, nullptr);
            std::vector<VkQueueFamilyProperties> qfs(qf_count);
            vkGetPhysicalDeviceQueueFamilyProperties_(pd, &qf_count, qfs.data());
            uint32_t gfx_q = UINT32_MAX;
            for (uint32_t i = 0; i < qf_count; ++i) {
                if ((qfs[i].queueFlags & VK_QUEUE_GRAPHICS_BIT) != 0) {
                    gfx_q = i;
                    break;
                }
            }
            if (gfx_q == UINT32_MAX) continue;
            int score = 1;
            if (props.deviceType == VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU) score = 100;
            else if (props.deviceType == VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU) score = 80;
            else if (props.deviceType == VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU) score = 40;
            if (score > best_score) {
                best_score = score;
                physical_device_ = pd;
                queue_family_ = gfx_q;
                gpu_name_ = props.deviceName;
            }
        }
        if (physical_device_ == VK_NULL_HANDLE) return false;
        vkGetPhysicalDeviceMemoryProperties_(physical_device_, &mem_props_);
        return true;
    }

    bool create_device_and_queues() {
        uint32_t ext_count = 0;
        vkEnumerateDeviceExtensionProperties_(physical_device_, nullptr, &ext_count, nullptr);
        std::vector<VkExtensionProperties> avail(ext_count);
        vkEnumerateDeviceExtensionProperties_(physical_device_, nullptr, &ext_count, avail.data());
        auto has_ext = [&](const char* name) {
            for (const auto& e : avail) {
                if (std::strcmp(e.extensionName, name) == 0) return true;
            }
            return false;
        };

        std::vector<const char*> exts;
        if (has_ext(VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME)) exts.push_back(VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME);
        if (has_ext(VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME)) {
            exts.push_back(VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME);
            ext_memory_fd_ = true;
        }
        if (has_ext(VK_KHR_EXTERNAL_SEMAPHORE_EXTENSION_NAME)) exts.push_back(VK_KHR_EXTERNAL_SEMAPHORE_EXTENSION_NAME);
        if (has_ext(VK_KHR_EXTERNAL_SEMAPHORE_FD_EXTENSION_NAME)) {
            exts.push_back(VK_KHR_EXTERNAL_SEMAPHORE_FD_EXTENSION_NAME);
            ext_semaphore_fd_ = true;
        }
        bool has_timeline_ext = has_ext(VK_KHR_TIMELINE_SEMAPHORE_EXTENSION_NAME);
        if (has_timeline_ext) exts.push_back(VK_KHR_TIMELINE_SEMAPHORE_EXTENSION_NAME);

        VkPhysicalDeviceTimelineSemaphoreFeatures timeline_feat{};
        timeline_feat.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES;
        if (vkGetPhysicalDeviceFeatures2_ != nullptr) {
            VkPhysicalDeviceFeatures2 f2{};
            f2.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2;
            f2.pNext = &timeline_feat;
            vkGetPhysicalDeviceFeatures2_(physical_device_, &f2);
            timeline_sem_supported_ = (timeline_feat.timelineSemaphore == VK_TRUE);
        }

        const float prio = 1.0f;
        VkDeviceQueueCreateInfo qci{};
        qci.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO;
        qci.queueFamilyIndex = queue_family_;
        qci.queueCount = 1;
        qci.pQueuePriorities = &prio;

        VkDeviceCreateInfo dci{};
        dci.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO;
        dci.pNext = timeline_sem_supported_ ? &timeline_feat : nullptr;
        dci.queueCreateInfoCount = 1;
        dci.pQueueCreateInfos = &qci;
        dci.enabledExtensionCount = static_cast<uint32_t>(exts.size());
        dci.ppEnabledExtensionNames = exts.data();
        if (vkCreateDevice_(physical_device_, &dci, nullptr, &device_) != VK_SUCCESS || device_ == VK_NULL_HANDLE) {
            return false;
        }

        auto load_dev = [&](auto& fn, const char* name) {
            fn = reinterpret_cast<std::remove_reference_t<decltype(fn)>>(vkGetDeviceProcAddr_(device_, name));
            return fn != nullptr;
        };
        if (!load_dev(vkDestroyDevice_, "vkDestroyDevice") ||
            !load_dev(vkDeviceWaitIdle_, "vkDeviceWaitIdle") ||
            !load_dev(vkGetDeviceQueue_, "vkGetDeviceQueue") ||
            !load_dev(vkCreateCommandPool_, "vkCreateCommandPool") ||
            !load_dev(vkResetCommandPool_, "vkResetCommandPool") ||
            !load_dev(vkDestroyCommandPool_, "vkDestroyCommandPool") ||
            !load_dev(vkAllocateCommandBuffers_, "vkAllocateCommandBuffers") ||
            !load_dev(vkBeginCommandBuffer_, "vkBeginCommandBuffer") ||
            !load_dev(vkEndCommandBuffer_, "vkEndCommandBuffer") ||
            !load_dev(vkCreateImage_, "vkCreateImage") ||
            !load_dev(vkDestroyImage_, "vkDestroyImage") ||
            !load_dev(vkGetImageMemoryRequirements_, "vkGetImageMemoryRequirements") ||
            !load_dev(vkCreateImageView_, "vkCreateImageView") ||
            !load_dev(vkDestroyImageView_, "vkDestroyImageView") ||
            !load_dev(vkCreateBuffer_, "vkCreateBuffer") ||
            !load_dev(vkDestroyBuffer_, "vkDestroyBuffer") ||
            !load_dev(vkGetBufferMemoryRequirements_, "vkGetBufferMemoryRequirements") ||
            !load_dev(vkAllocateMemory_, "vkAllocateMemory") ||
            !load_dev(vkFreeMemory_, "vkFreeMemory") ||
            !load_dev(vkBindImageMemory_, "vkBindImageMemory") ||
            !load_dev(vkBindBufferMemory_, "vkBindBufferMemory") ||
            !load_dev(vkMapMemory_, "vkMapMemory") ||
            !load_dev(vkUnmapMemory_, "vkUnmapMemory") ||
            !load_dev(vkCreateSampler_, "vkCreateSampler") ||
            !load_dev(vkDestroySampler_, "vkDestroySampler") ||
            !load_dev(vkCreateRenderPass_, "vkCreateRenderPass") ||
            !load_dev(vkDestroyRenderPass_, "vkDestroyRenderPass") ||
            !load_dev(vkCreateFramebuffer_, "vkCreateFramebuffer") ||
            !load_dev(vkDestroyFramebuffer_, "vkDestroyFramebuffer") ||
            !load_dev(vkCreateShaderModule_, "vkCreateShaderModule") ||
            !load_dev(vkDestroyShaderModule_, "vkDestroyShaderModule") ||
            !load_dev(vkCreateDescriptorSetLayout_, "vkCreateDescriptorSetLayout") ||
            !load_dev(vkDestroyDescriptorSetLayout_, "vkDestroyDescriptorSetLayout") ||
            !load_dev(vkCreateDescriptorPool_, "vkCreateDescriptorPool") ||
            !load_dev(vkResetDescriptorPool_, "vkResetDescriptorPool") ||
            !load_dev(vkDestroyDescriptorPool_, "vkDestroyDescriptorPool") ||
            !load_dev(vkAllocateDescriptorSets_, "vkAllocateDescriptorSets") ||
            !load_dev(vkUpdateDescriptorSets_, "vkUpdateDescriptorSets") ||
            !load_dev(vkCreatePipelineLayout_, "vkCreatePipelineLayout") ||
            !load_dev(vkDestroyPipelineLayout_, "vkDestroyPipelineLayout") ||
            !load_dev(vkCreateGraphicsPipelines_, "vkCreateGraphicsPipelines") ||
            !load_dev(vkDestroyPipeline_, "vkDestroyPipeline") ||
            !load_dev(vkCreateFence_, "vkCreateFence") ||
            !load_dev(vkDestroyFence_, "vkDestroyFence") ||
            !load_dev(vkResetFences_, "vkResetFences") ||
            !load_dev(vkWaitForFences_, "vkWaitForFences") ||
            !load_dev(vkCreateSemaphore_, "vkCreateSemaphore") ||
            !load_dev(vkDestroySemaphore_, "vkDestroySemaphore") ||
            !load_dev(vkQueueSubmit_, "vkQueueSubmit") ||
            !load_dev(vkCmdPipelineBarrier_, "vkCmdPipelineBarrier") ||
            !load_dev(vkCmdBeginRenderPass_, "vkCmdBeginRenderPass") ||
            !load_dev(vkCmdEndRenderPass_, "vkCmdEndRenderPass") ||
            !load_dev(vkCmdSetViewport_, "vkCmdSetViewport") ||
            !load_dev(vkCmdSetScissor_, "vkCmdSetScissor") ||
            !load_dev(vkCmdBindPipeline_, "vkCmdBindPipeline") ||
            !load_dev(vkCmdBindDescriptorSets_, "vkCmdBindDescriptorSets") ||
            !load_dev(vkCmdPushConstants_, "vkCmdPushConstants") ||
            !load_dev(vkCmdDraw_, "vkCmdDraw") ||
            !load_dev(vkCmdCopyImageToBuffer_, "vkCmdCopyImageToBuffer")) {
            return false;
        }
        vkGetMemoryFdKHR_ = reinterpret_cast<PFN_vkGetMemoryFdKHR>(
            vkGetDeviceProcAddr_(device_, "vkGetMemoryFdKHR"));
        vkGetSemaphoreFdKHR_ = reinterpret_cast<PFN_vkGetSemaphoreFdKHR>(
            vkGetDeviceProcAddr_(device_, "vkGetSemaphoreFdKHR"));

        vkGetDeviceQueue_(device_, queue_family_, 0, &queue_);

        log("Vulkan blitter initialized on '" + gpu_name_ + "' (ext_fd=" +
            std::string(ext_memory_fd_ ? "1" : "0") + ")");
        return true;
    }

    bool create_pipeline_objects() {
        VkSamplerCreateInfo sci{};
        sci.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO;
        sci.magFilter = VK_FILTER_LINEAR;
        sci.minFilter = VK_FILTER_LINEAR;
        sci.mipmapMode = VK_SAMPLER_MIPMAP_MODE_LINEAR;
        sci.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        sci.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        sci.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        sci.maxLod = 32.0f;
        if (vkCreateSampler_(device_, &sci, nullptr, &sampler_) != VK_SUCCESS) return false;

        VkAttachmentDescription att{};
        att.format = VK_FORMAT_B8G8R8A8_UNORM;
        att.samples = VK_SAMPLE_COUNT_1_BIT;
        att.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR;
        att.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
        att.stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
        att.stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
        att.initialLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        att.finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;

        VkAttachmentReference ref{0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
        VkSubpassDescription sub{};
        sub.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS;
        sub.colorAttachmentCount = 1;
        sub.pColorAttachments = &ref;

        VkRenderPassCreateInfo rpci{};
        rpci.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO;
        rpci.attachmentCount = 1;
        rpci.pAttachments = &att;
        rpci.subpassCount = 1;
        rpci.pSubpasses = &sub;
        if (vkCreateRenderPass_(device_, &rpci, nullptr, &render_pass_) != VK_SUCCESS) return false;

        VkDescriptorSetLayoutBinding binding{};
        binding.binding = 0;
        binding.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
        binding.descriptorCount = 1;
        binding.stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT;

        VkDescriptorSetLayoutCreateInfo dslci{};
        dslci.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO;
        dslci.bindingCount = 1;
        dslci.pBindings = &binding;
        if (vkCreateDescriptorSetLayout_(device_, &dslci, nullptr, &desc_layout_) != VK_SUCCESS) return false;

        VkPushConstantRange pcr{VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(VkBlitPushConstants)};
        VkPipelineLayoutCreateInfo plci{};
        plci.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO;
        plci.setLayoutCount = 1;
        plci.pSetLayouts = &desc_layout_;
        plci.pushConstantRangeCount = 1;
        plci.pPushConstantRanges = &pcr;
        if (vkCreatePipelineLayout_(device_, &plci, nullptr, &pipeline_layout_) != VK_SUCCESS) return false;

        VkShaderModuleCreateInfo vsm{};
        vsm.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
        vsm.codeSize = sizeof(kBlitVertSpv);
        vsm.pCode = kBlitVertSpv;
        VkShaderModule vs = VK_NULL_HANDLE;
        if (vkCreateShaderModule_(device_, &vsm, nullptr, &vs) != VK_SUCCESS) return false;

        VkShaderModuleCreateInfo fsm{};
        fsm.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
        fsm.codeSize = sizeof(kBlitFragSpv);
        fsm.pCode = kBlitFragSpv;
        VkShaderModule fs = VK_NULL_HANDLE;
        if (vkCreateShaderModule_(device_, &fsm, nullptr, &fs) != VK_SUCCESS) {
            vkDestroyShaderModule_(device_, vs, nullptr);
            return false;
        }

        auto make_pipeline = [&](bool blend, VkPipeline& out_pipe) -> bool {
            VkPipelineShaderStageCreateInfo stages[2]{};
            stages[0].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
            stages[0].stage = VK_SHADER_STAGE_VERTEX_BIT;
            stages[0].module = vs;
            stages[0].pName = "main";
            stages[1].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
            stages[1].stage = VK_SHADER_STAGE_FRAGMENT_BIT;
            stages[1].module = fs;
            stages[1].pName = "main";

            VkPipelineVertexInputStateCreateInfo vi{};
            vi.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO;

            VkPipelineInputAssemblyStateCreateInfo ia{};
            ia.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO;
            ia.topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;

            VkPipelineViewportStateCreateInfo vp{};
            vp.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO;
            vp.viewportCount = 1;
            vp.scissorCount = 1;

            VkPipelineRasterizationStateCreateInfo rs{};
            rs.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO;
            rs.polygonMode = VK_POLYGON_MODE_FILL;
            rs.cullMode = VK_CULL_MODE_NONE;
            rs.frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE;
            rs.lineWidth = 1.0f;

            VkPipelineMultisampleStateCreateInfo ms{};
            ms.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO;
            ms.rasterizationSamples = VK_SAMPLE_COUNT_1_BIT;

            VkPipelineColorBlendAttachmentState cb_att{};
            cb_att.colorWriteMask = VK_COLOR_COMPONENT_R_BIT | VK_COLOR_COMPONENT_G_BIT |
                                    VK_COLOR_COMPONENT_B_BIT | VK_COLOR_COMPONENT_A_BIT;
            if (blend) {
                cb_att.blendEnable = VK_TRUE;
                cb_att.srcColorBlendFactor = VK_BLEND_FACTOR_ONE;
                cb_att.dstColorBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
                cb_att.colorBlendOp = VK_BLEND_OP_ADD;
                cb_att.srcAlphaBlendFactor = VK_BLEND_FACTOR_ONE;
                cb_att.dstAlphaBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
                cb_att.alphaBlendOp = VK_BLEND_OP_ADD;
            }
            VkPipelineColorBlendStateCreateInfo cb{};
            cb.sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO;
            cb.attachmentCount = 1;
            cb.pAttachments = &cb_att;

            VkDynamicState dyn_states[2] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR};
            VkPipelineDynamicStateCreateInfo dyn{};
            dyn.sType = VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO;
            dyn.dynamicStateCount = 2;
            dyn.pDynamicStates = dyn_states;

            VkGraphicsPipelineCreateInfo gpci{};
            gpci.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO;
            gpci.stageCount = 2;
            gpci.pStages = stages;
            gpci.pVertexInputState = &vi;
            gpci.pInputAssemblyState = &ia;
            gpci.pViewportState = &vp;
            gpci.pRasterizationState = &rs;
            gpci.pMultisampleState = &ms;
            gpci.pColorBlendState = &cb;
            gpci.pDynamicState = &dyn;
            gpci.layout = pipeline_layout_;
            gpci.renderPass = render_pass_;
            return vkCreateGraphicsPipelines_(device_, VK_NULL_HANDLE, 1, &gpci, nullptr, &out_pipe) == VK_SUCCESS;
        };

        const bool ok = make_pipeline(false, pipeline_opaque_) && make_pipeline(true, pipeline_blend_);
        vkDestroyShaderModule_(device_, vs, nullptr);
        vkDestroyShaderModule_(device_, fs, nullptr);
        return ok;
    }

    void create_exported_semaphore() {
        if (vkGetSemaphoreFdKHR_ == nullptr) return;
        VkExportSemaphoreCreateInfo export_info{};
        export_info.sType = VK_STRUCTURE_TYPE_EXPORT_SEMAPHORE_CREATE_INFO;
        export_info.handleTypes = VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_FD_BIT;

        VkSemaphoreTypeCreateInfo type_info{};
        type_info.sType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO;
        type_info.pNext = &export_info;
        type_info.semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE;
        type_info.initialValue = 0;

        VkSemaphoreCreateInfo sci{};
        sci.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO;
        sci.pNext = &type_info;
        if (vkCreateSemaphore_(device_, &sci, nullptr, &exported_semaphore_) != VK_SUCCESS) {
            exported_semaphore_ = VK_NULL_HANDLE;
            return;
        }

        VkSemaphoreGetFdInfoKHR get_fd{};
        get_fd.sType = VK_STRUCTURE_TYPE_SEMAPHORE_GET_FD_INFO_KHR;
        get_fd.semaphore = exported_semaphore_;
        get_fd.handleType = VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_FD_BIT;
        if (vkGetSemaphoreFdKHR_(device_, &get_fd, &exported_sem_fd_) != VK_SUCCESS) {
            exported_sem_fd_ = -1;
            vkDestroySemaphore_(device_, exported_semaphore_, nullptr);
            exported_semaphore_ = VK_NULL_HANDLE;
        }
    }

    void* lib_ = nullptr;
    PFN_vkGetInstanceProcAddr vkGetInstanceProcAddr_ = nullptr;
    VkInstance instance_ = VK_NULL_HANDLE;
    VkPhysicalDevice physical_device_ = VK_NULL_HANDLE;
    VkPhysicalDeviceMemoryProperties mem_props_{};
    uint32_t queue_family_ = 0;
    std::string gpu_name_;
    VkDevice device_ = VK_NULL_HANDLE;
    VkQueue queue_ = VK_NULL_HANDLE;
    VkSampler sampler_ = VK_NULL_HANDLE;
    VkRenderPass render_pass_ = VK_NULL_HANDLE;
    VkDescriptorSetLayout desc_layout_ = VK_NULL_HANDLE;
    VkPipelineLayout pipeline_layout_ = VK_NULL_HANDLE;
    VkPipeline pipeline_opaque_ = VK_NULL_HANDLE;
    VkPipeline pipeline_blend_ = VK_NULL_HANDLE;
    VkSemaphore exported_semaphore_ = VK_NULL_HANDLE;
    int exported_sem_fd_ = -1;
    bool ext_memory_fd_ = false;
    bool ext_semaphore_fd_ = false;
    bool timeline_sem_supported_ = false;

    PFN_vkDestroyInstance vkDestroyInstance_ = nullptr;
    PFN_vkEnumeratePhysicalDevices vkEnumeratePhysicalDevices_ = nullptr;
    PFN_vkGetPhysicalDeviceProperties vkGetPhysicalDeviceProperties_ = nullptr;
    PFN_vkGetPhysicalDeviceMemoryProperties vkGetPhysicalDeviceMemoryProperties_ = nullptr;
    PFN_vkGetPhysicalDeviceQueueFamilyProperties vkGetPhysicalDeviceQueueFamilyProperties_ = nullptr;
    PFN_vkGetPhysicalDeviceFeatures2 vkGetPhysicalDeviceFeatures2_ = nullptr;
    PFN_vkEnumerateDeviceExtensionProperties vkEnumerateDeviceExtensionProperties_ = nullptr;
    PFN_vkCreateDevice vkCreateDevice_ = nullptr;
    PFN_vkGetDeviceProcAddr vkGetDeviceProcAddr_ = nullptr;

    PFN_vkDestroyDevice vkDestroyDevice_ = nullptr;
    PFN_vkDeviceWaitIdle vkDeviceWaitIdle_ = nullptr;
    PFN_vkGetDeviceQueue vkGetDeviceQueue_ = nullptr;
    PFN_vkCreateCommandPool vkCreateCommandPool_ = nullptr;
    PFN_vkResetCommandPool vkResetCommandPool_ = nullptr;
    PFN_vkDestroyCommandPool vkDestroyCommandPool_ = nullptr;
    PFN_vkAllocateCommandBuffers vkAllocateCommandBuffers_ = nullptr;
    PFN_vkBeginCommandBuffer vkBeginCommandBuffer_ = nullptr;
    PFN_vkEndCommandBuffer vkEndCommandBuffer_ = nullptr;
    PFN_vkCreateImage vkCreateImage_ = nullptr;
    PFN_vkDestroyImage vkDestroyImage_ = nullptr;
    PFN_vkGetImageMemoryRequirements vkGetImageMemoryRequirements_ = nullptr;
    PFN_vkCreateImageView vkCreateImageView_ = nullptr;
    PFN_vkDestroyImageView vkDestroyImageView_ = nullptr;
    PFN_vkCreateBuffer vkCreateBuffer_ = nullptr;
    PFN_vkDestroyBuffer vkDestroyBuffer_ = nullptr;
    PFN_vkGetBufferMemoryRequirements vkGetBufferMemoryRequirements_ = nullptr;
    PFN_vkAllocateMemory vkAllocateMemory_ = nullptr;
    PFN_vkFreeMemory vkFreeMemory_ = nullptr;
    PFN_vkBindImageMemory vkBindImageMemory_ = nullptr;
    PFN_vkBindBufferMemory vkBindBufferMemory_ = nullptr;
    PFN_vkMapMemory vkMapMemory_ = nullptr;
    PFN_vkUnmapMemory vkUnmapMemory_ = nullptr;
    PFN_vkCreateSampler vkCreateSampler_ = nullptr;
    PFN_vkDestroySampler vkDestroySampler_ = nullptr;
    PFN_vkCreateRenderPass vkCreateRenderPass_ = nullptr;
    PFN_vkDestroyRenderPass vkDestroyRenderPass_ = nullptr;
    PFN_vkCreateFramebuffer vkCreateFramebuffer_ = nullptr;
    PFN_vkDestroyFramebuffer vkDestroyFramebuffer_ = nullptr;
    PFN_vkCreateShaderModule vkCreateShaderModule_ = nullptr;
    PFN_vkDestroyShaderModule vkDestroyShaderModule_ = nullptr;
    PFN_vkCreateDescriptorSetLayout vkCreateDescriptorSetLayout_ = nullptr;
    PFN_vkDestroyDescriptorSetLayout vkDestroyDescriptorSetLayout_ = nullptr;
    PFN_vkCreateDescriptorPool vkCreateDescriptorPool_ = nullptr;
    PFN_vkResetDescriptorPool vkResetDescriptorPool_ = nullptr;
    PFN_vkDestroyDescriptorPool vkDestroyDescriptorPool_ = nullptr;
    PFN_vkAllocateDescriptorSets vkAllocateDescriptorSets_ = nullptr;
    PFN_vkUpdateDescriptorSets vkUpdateDescriptorSets_ = nullptr;
    PFN_vkCreatePipelineLayout vkCreatePipelineLayout_ = nullptr;
    PFN_vkDestroyPipelineLayout vkDestroyPipelineLayout_ = nullptr;
    PFN_vkCreateGraphicsPipelines vkCreateGraphicsPipelines_ = nullptr;
    PFN_vkDestroyPipeline vkDestroyPipeline_ = nullptr;
    PFN_vkCreateFence vkCreateFence_ = nullptr;
    PFN_vkDestroyFence vkDestroyFence_ = nullptr;
    PFN_vkResetFences vkResetFences_ = nullptr;
    PFN_vkWaitForFences vkWaitForFences_ = nullptr;
    PFN_vkCreateSemaphore vkCreateSemaphore_ = nullptr;
    PFN_vkDestroySemaphore vkDestroySemaphore_ = nullptr;
    PFN_vkQueueSubmit vkQueueSubmit_ = nullptr;
    PFN_vkCmdPipelineBarrier vkCmdPipelineBarrier_ = nullptr;
    PFN_vkCmdBeginRenderPass vkCmdBeginRenderPass_ = nullptr;
    PFN_vkCmdEndRenderPass vkCmdEndRenderPass_ = nullptr;
    PFN_vkCmdSetViewport vkCmdSetViewport_ = nullptr;
    PFN_vkCmdSetScissor vkCmdSetScissor_ = nullptr;
    PFN_vkCmdBindPipeline vkCmdBindPipeline_ = nullptr;
    PFN_vkCmdBindDescriptorSets vkCmdBindDescriptorSets_ = nullptr;
    PFN_vkCmdPushConstants vkCmdPushConstants_ = nullptr;
    PFN_vkCmdDraw vkCmdDraw_ = nullptr;
    PFN_vkCmdCopyImageToBuffer vkCmdCopyImageToBuffer_ = nullptr;
    PFN_vkGetMemoryFdKHR vkGetMemoryFdKHR_ = nullptr;
    PFN_vkGetSemaphoreFdKHR vkGetSemaphoreFdKHR_ = nullptr;
};

} // namespace pyrolinkvr::bridge
