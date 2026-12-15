// Standalone Linux Vulkan (lavapipe/hardware) OpenVR DirectMode driver harness.
// Tests driver_pyrolinkvr.so end-to-end: HmdDriverFactory -> Init -> Activate ->
// IVRDriverDirectModeComponent (CreateSwapTextureSet, SubmitLayer, Present,
// DestroyAllSwapTextureSets + resize recreate, SCM_RIGHTS zero-copy handoff) -> Cleanup.

#include "openvr_driver.h"
#include "frame_channel.h"
#include "vr_platform.h"

#include <vulkan/vulkan.h>

#include <algorithm>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <dlfcn.h>
#include <poll.h>
#include <sstream>
#include <string>
#include <sys/socket.h>
#include <sys/un.h>
#include <thread>
#include <unistd.h>
#include <unordered_map>
#include <vector>

namespace {

using HmdDriverFactoryFn = void* (*)(const char*, int*);

struct MockVulkanContext {
    void* lib = nullptr;
    VkInstance instance = VK_NULL_HANDLE;
    VkPhysicalDevice phys = VK_NULL_HANDLE;
    VkDevice device = VK_NULL_HANDLE;
    VkQueue queue = VK_NULL_HANDLE;
    uint32_t queue_family = 0;
    VkCommandPool cmd_pool = VK_NULL_HANDLE;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    VkFence fence = VK_NULL_HANDLE;
    VkPhysicalDeviceMemoryProperties mem_props{};

    PFN_vkGetInstanceProcAddr vkGetInstanceProcAddr = nullptr;
    PFN_vkDestroyInstance vkDestroyInstance = nullptr;
    PFN_vkEnumeratePhysicalDevices vkEnumeratePhysicalDevices = nullptr;
    PFN_vkGetPhysicalDeviceProperties vkGetPhysicalDeviceProperties = nullptr;
    PFN_vkGetPhysicalDeviceQueueFamilyProperties vkGetPhysicalDeviceQueueFamilyProperties = nullptr;
    PFN_vkGetPhysicalDeviceMemoryProperties vkGetPhysicalDeviceMemoryProperties = nullptr;
    PFN_vkCreateDevice vkCreateDevice = nullptr;
    PFN_vkDestroyDevice vkDestroyDevice = nullptr;
    PFN_vkGetDeviceQueue vkGetDeviceQueue = nullptr;
    PFN_vkCreateCommandPool vkCreateCommandPool = nullptr;
    PFN_vkDestroyCommandPool vkDestroyCommandPool = nullptr;
    PFN_vkAllocateCommandBuffers vkAllocateCommandBuffers = nullptr;
    PFN_vkResetCommandBuffer vkResetCommandBuffer = nullptr;
    PFN_vkBeginCommandBuffer vkBeginCommandBuffer = nullptr;
    PFN_vkEndCommandBuffer vkEndCommandBuffer = nullptr;
    PFN_vkCreateFence vkCreateFence = nullptr;
    PFN_vkDestroyFence vkDestroyFence = nullptr;
    PFN_vkWaitForFences vkWaitForFences = nullptr;
    PFN_vkResetFences vkResetFences = nullptr;
    PFN_vkQueueSubmit vkQueueSubmit = nullptr;
    PFN_vkQueueWaitIdle vkQueueWaitIdle = nullptr;
    PFN_vkCreateImage vkCreateImage = nullptr;
    PFN_vkDestroyImage vkDestroyImage = nullptr;
    PFN_vkGetImageMemoryRequirements vkGetImageMemoryRequirements = nullptr;
    PFN_vkAllocateMemory vkAllocateMemory = nullptr;
    PFN_vkFreeMemory vkFreeMemory = nullptr;
    PFN_vkBindImageMemory vkBindImageMemory = nullptr;
    PFN_vkGetMemoryFdKHR vkGetMemoryFdKHR = nullptr;
    PFN_vkCmdPipelineBarrier vkCmdPipelineBarrier = nullptr;
    PFN_vkCmdClearColorImage vkCmdClearColorImage = nullptr;

    template <typename T>
    T load_inst(const char* name) {
        return reinterpret_cast<T>(vkGetInstanceProcAddr(instance, name));
    }

    template <typename T>
    T load_dev(PFN_vkGetDeviceProcAddr gda, const char* name) {
        return reinterpret_cast<T>(gda(device, name));
    }

    bool init() {
        lib = ::dlopen("libvulkan.so.1", RTLD_NOW | RTLD_LOCAL);
        if (!lib) lib = ::dlopen("libvulkan.so", RTLD_NOW | RTLD_LOCAL);
        if (!lib) {
            std::fprintf(stderr, "MockVulkan: dlopen libvulkan failed\n");
            return false;
        }
        vkGetInstanceProcAddr = reinterpret_cast<PFN_vkGetInstanceProcAddr>(::dlsym(lib, "vkGetInstanceProcAddr"));
        if (!vkGetInstanceProcAddr) return false;

        auto vkCreateInstance = reinterpret_cast<PFN_vkCreateInstance>(vkGetInstanceProcAddr(VK_NULL_HANDLE, "vkCreateInstance"));
        if (!vkCreateInstance) return false;

        const char* inst_exts[] = {
            VK_KHR_EXTERNAL_MEMORY_CAPABILITIES_EXTENSION_NAME,
            VK_KHR_GET_PHYSICAL_DEVICE_PROPERTIES_2_EXTENSION_NAME,
        };
        VkApplicationInfo app{};
        app.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO;
        app.pApplicationName = "PyrolinkVRDriverHarness";
        app.apiVersion = VK_API_VERSION_1_2;

        VkInstanceCreateInfo ici{};
        ici.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO;
        ici.pApplicationInfo = &app;
        ici.enabledExtensionCount = 2;
        ici.ppEnabledExtensionNames = inst_exts;
        const VkResult inst_rc = vkCreateInstance(&ici, nullptr, &instance);
        if (inst_rc != VK_SUCCESS) {
            std::fprintf(stderr, "MockVulkan: vkCreateInstance failed (rc=%d)\n", static_cast<int>(inst_rc));
            return false;
        }

        vkDestroyInstance = load_inst<PFN_vkDestroyInstance>("vkDestroyInstance");
        vkEnumeratePhysicalDevices = load_inst<PFN_vkEnumeratePhysicalDevices>("vkEnumeratePhysicalDevices");
        vkGetPhysicalDeviceProperties = load_inst<PFN_vkGetPhysicalDeviceProperties>("vkGetPhysicalDeviceProperties");
        vkGetPhysicalDeviceQueueFamilyProperties = load_inst<PFN_vkGetPhysicalDeviceQueueFamilyProperties>("vkGetPhysicalDeviceQueueFamilyProperties");
        vkGetPhysicalDeviceMemoryProperties = load_inst<PFN_vkGetPhysicalDeviceMemoryProperties>("vkGetPhysicalDeviceMemoryProperties");
        vkCreateDevice = load_inst<PFN_vkCreateDevice>("vkCreateDevice");
        auto vkGetDeviceProcAddr = load_inst<PFN_vkGetDeviceProcAddr>("vkGetDeviceProcAddr");

        uint32_t count = 0;
        vkEnumeratePhysicalDevices(instance, &count, nullptr);
        if (count == 0) {
            std::fprintf(stderr, "MockVulkan: no Vulkan physical devices found\n");
            return false;
        }
        std::vector<VkPhysicalDevice> devs(count);
        vkEnumeratePhysicalDevices(instance, &count, devs.data());

        phys = devs[0];
        for (VkPhysicalDevice d : devs) {
            VkPhysicalDeviceProperties p{};
            vkGetPhysicalDeviceProperties(d, &p);
            if (p.deviceType == VK_PHYSICAL_DEVICE_TYPE_CPU) {
                phys = d;
                break;
            }
        }
        VkPhysicalDeviceProperties chosen{};
        vkGetPhysicalDeviceProperties(phys, &chosen);
        std::printf("MockVulkan: selected physical device '%s'\n", chosen.deviceName);
        vkGetPhysicalDeviceMemoryProperties(phys, &mem_props);

        uint32_t qcount = 0;
        vkGetPhysicalDeviceQueueFamilyProperties(phys, &qcount, nullptr);
        std::vector<VkQueueFamilyProperties> qprops(qcount);
        vkGetPhysicalDeviceQueueFamilyProperties(phys, &qcount, qprops.data());
        for (uint32_t i = 0; i < qcount; ++i) {
            if ((qprops[i].queueFlags & VK_QUEUE_GRAPHICS_BIT) != 0) {
                queue_family = i;
                break;
            }
        }

        float prio = 1.0f;
        VkDeviceQueueCreateInfo dqci{};
        dqci.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO;
        dqci.queueFamilyIndex = queue_family;
        dqci.queueCount = 1;
        dqci.pQueuePriorities = &prio;

        const char* dev_exts[] = {
            VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME,
            VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME,
        };
        VkDeviceCreateInfo dci{};
        dci.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO;
        dci.queueCreateInfoCount = 1;
        dci.pQueueCreateInfos = &dqci;
        dci.enabledExtensionCount = 2;
        dci.ppEnabledExtensionNames = dev_exts;
        if (vkCreateDevice(phys, &dci, nullptr, &device) != VK_SUCCESS) {
            std::fprintf(stderr, "MockVulkan: vkCreateDevice failed\n");
            return false;
        }

        vkDestroyDevice = load_dev<PFN_vkDestroyDevice>(vkGetDeviceProcAddr, "vkDestroyDevice");
        vkGetDeviceQueue = load_dev<PFN_vkGetDeviceQueue>(vkGetDeviceProcAddr, "vkGetDeviceQueue");
        vkCreateCommandPool = load_dev<PFN_vkCreateCommandPool>(vkGetDeviceProcAddr, "vkCreateCommandPool");
        vkDestroyCommandPool = load_dev<PFN_vkDestroyCommandPool>(vkGetDeviceProcAddr, "vkDestroyCommandPool");
        vkAllocateCommandBuffers = load_dev<PFN_vkAllocateCommandBuffers>(vkGetDeviceProcAddr, "vkAllocateCommandBuffers");
        vkResetCommandBuffer = load_dev<PFN_vkResetCommandBuffer>(vkGetDeviceProcAddr, "vkResetCommandBuffer");
        vkBeginCommandBuffer = load_dev<PFN_vkBeginCommandBuffer>(vkGetDeviceProcAddr, "vkBeginCommandBuffer");
        vkEndCommandBuffer = load_dev<PFN_vkEndCommandBuffer>(vkGetDeviceProcAddr, "vkEndCommandBuffer");
        vkCreateFence = load_dev<PFN_vkCreateFence>(vkGetDeviceProcAddr, "vkCreateFence");
        vkDestroyFence = load_dev<PFN_vkDestroyFence>(vkGetDeviceProcAddr, "vkDestroyFence");
        vkWaitForFences = load_dev<PFN_vkWaitForFences>(vkGetDeviceProcAddr, "vkWaitForFences");
        vkResetFences = load_dev<PFN_vkResetFences>(vkGetDeviceProcAddr, "vkResetFences");
        vkQueueSubmit = load_dev<PFN_vkQueueSubmit>(vkGetDeviceProcAddr, "vkQueueSubmit");
        vkQueueWaitIdle = load_dev<PFN_vkQueueWaitIdle>(vkGetDeviceProcAddr, "vkQueueWaitIdle");
        vkCreateImage = load_dev<PFN_vkCreateImage>(vkGetDeviceProcAddr, "vkCreateImage");
        vkDestroyImage = load_dev<PFN_vkDestroyImage>(vkGetDeviceProcAddr, "vkDestroyImage");
        vkGetImageMemoryRequirements = load_dev<PFN_vkGetImageMemoryRequirements>(vkGetDeviceProcAddr, "vkGetImageMemoryRequirements");
        vkAllocateMemory = load_dev<PFN_vkAllocateMemory>(vkGetDeviceProcAddr, "vkAllocateMemory");
        vkFreeMemory = load_dev<PFN_vkFreeMemory>(vkGetDeviceProcAddr, "vkFreeMemory");
        vkBindImageMemory = load_dev<PFN_vkBindImageMemory>(vkGetDeviceProcAddr, "vkBindImageMemory");
        vkGetMemoryFdKHR = load_dev<PFN_vkGetMemoryFdKHR>(vkGetDeviceProcAddr, "vkGetMemoryFdKHR");
        vkCmdPipelineBarrier = load_dev<PFN_vkCmdPipelineBarrier>(vkGetDeviceProcAddr, "vkCmdPipelineBarrier");
        vkCmdClearColorImage = load_dev<PFN_vkCmdClearColorImage>(vkGetDeviceProcAddr, "vkCmdClearColorImage");

        vkGetDeviceQueue(device, queue_family, 0, &queue);

        VkCommandPoolCreateInfo cpci{};
        cpci.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO;
        cpci.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
        cpci.queueFamilyIndex = queue_family;
        if (vkCreateCommandPool(device, &cpci, nullptr, &cmd_pool) != VK_SUCCESS) return false;

        VkCommandBufferAllocateInfo cbai{};
        cbai.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO;
        cbai.commandPool = cmd_pool;
        cbai.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
        cbai.commandBufferCount = 1;
        if (vkAllocateCommandBuffers(device, &cbai, &cmd) != VK_SUCCESS) return false;

        VkFenceCreateInfo fci{};
        fci.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO;
        if (vkCreateFence(device, &fci, nullptr, &fence) != VK_SUCCESS) return false;
        return true;
    }

    uint32_t find_mem(uint32_t type_bits, VkMemoryPropertyFlags required) {
        for (uint32_t i = 0; i < mem_props.memoryTypeCount; ++i) {
            if ((type_bits & (1u << i)) != 0 &&
                (mem_props.memoryTypes[i].propertyFlags & required) == required) {
                return i;
            }
        }
        return UINT32_MAX;
    }

    struct SharedImage {
        VkImage image = VK_NULL_HANDLE;
        VkDeviceMemory mem = VK_NULL_HANDLE;
        int fd = -1;
        uint32_t width = 0;
        uint32_t height = 0;
        VkFormat format = VK_FORMAT_UNDEFINED;
        bool initialized = false;
    };

    bool create_shared_image(uint32_t w, uint32_t h, VkFormat fmt, SharedImage& out) {
        VkExternalMemoryImageCreateInfo ext_img{};
        ext_img.sType = VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO;
        ext_img.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;

        VkImageCreateInfo ici{};
        ici.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO;
        ici.pNext = &ext_img;
        ici.imageType = VK_IMAGE_TYPE_2D;
        ici.format = fmt;
        ici.extent = {w, h, 1};
        ici.mipLevels = 1;
        ici.arrayLayers = 1;
        ici.samples = VK_SAMPLE_COUNT_1_BIT;
        ici.tiling = VK_IMAGE_TILING_OPTIMAL;
        ici.usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
        ici.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        if (vkCreateImage(device, &ici, nullptr, &out.image) != VK_SUCCESS) return false;

        VkMemoryRequirements req{};
        vkGetImageMemoryRequirements(device, out.image, &req);
        uint32_t mem_idx = find_mem(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        if (mem_idx == UINT32_MAX) mem_idx = find_mem(req.memoryTypeBits, 0);

        VkExportMemoryAllocateInfo export_alloc{};
        export_alloc.sType = VK_STRUCTURE_TYPE_EXPORT_MEMORY_ALLOCATE_INFO;
        export_alloc.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;

        VkMemoryDedicatedAllocateInfo dedicated{};
        dedicated.sType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO;
        dedicated.pNext = &export_alloc;
        dedicated.image = out.image;

        VkMemoryAllocateInfo mai{};
        mai.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO;
        mai.pNext = &dedicated;
        mai.allocationSize = req.size;
        mai.memoryTypeIndex = mem_idx;
        if (vkAllocateMemory(device, &mai, nullptr, &out.mem) != VK_SUCCESS) return false;
        if (vkBindImageMemory(device, out.image, out.mem, 0) != VK_SUCCESS) return false;

        VkMemoryGetFdInfoKHR gfdi{};
        gfdi.sType = VK_STRUCTURE_TYPE_MEMORY_GET_FD_INFO_KHR;
        gfdi.memory = out.mem;
        gfdi.handleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;
        if (vkGetMemoryFdKHR(device, &gfdi, &out.fd) != VK_SUCCESS) return false;

        out.width = w;
        out.height = h;
        out.format = fmt;
        return true;
    }

    bool clear_image(SharedImage& img, float r, float g, float b, float a) {
        vkResetCommandBuffer(cmd, 0);
        VkCommandBufferBeginInfo cbi{};
        cbi.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO;
        cbi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
        if (vkBeginCommandBuffer(cmd, &cbi) != VK_SUCCESS) return false;

        VkImageMemoryBarrier to_dst{};
        to_dst.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
        to_dst.oldLayout = img.initialized ? VK_IMAGE_LAYOUT_GENERAL : VK_IMAGE_LAYOUT_UNDEFINED;
        to_dst.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        to_dst.srcAccessMask = VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT;
        to_dst.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        to_dst.image = img.image;
        to_dst.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &to_dst);

        VkClearColorValue color{};
        color.float32[0] = r;
        color.float32[1] = g;
        color.float32[2] = b;
        color.float32[3] = a;
        VkImageSubresourceRange range{VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdClearColorImage(cmd, img.image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &color, 1, &range);

        VkImageMemoryBarrier to_general{};
        to_general.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
        to_general.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        to_general.newLayout = VK_IMAGE_LAYOUT_GENERAL;
        to_general.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        to_general.dstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_MEMORY_READ_BIT;
        to_general.image = img.image;
        to_general.subresourceRange = range;
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &to_general);

        if (vkEndCommandBuffer(cmd) != VK_SUCCESS) return false;

        vkResetFences(device, 1, &fence);
        VkSubmitInfo si{};
        si.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO;
        si.commandBufferCount = 1;
        si.pCommandBuffers = &cmd;
        if (vkQueueSubmit(queue, 1, &si, fence) != VK_SUCCESS) return false;
        vkWaitForFences(device, 1, &fence, VK_TRUE, UINT64_MAX);
        img.initialized = true;
        return true;
    }

    void destroy_image(SharedImage& img) {
        if (img.fd >= 0) { ::close(img.fd); img.fd = -1; }
        if (img.image != VK_NULL_HANDLE) { vkDestroyImage(device, img.image, nullptr); img.image = VK_NULL_HANDLE; }
        if (img.mem != VK_NULL_HANDLE) { vkFreeMemory(device, img.mem, nullptr); img.mem = VK_NULL_HANDLE; }
    }

    void release() {
        if (device != VK_NULL_HANDLE) vkQueueWaitIdle(queue);
        if (fence != VK_NULL_HANDLE) { vkDestroyFence(device, fence, nullptr); fence = VK_NULL_HANDLE; }
        if (cmd_pool != VK_NULL_HANDLE) { vkDestroyCommandPool(device, cmd_pool, nullptr); cmd_pool = VK_NULL_HANDLE; }
        if (device != VK_NULL_HANDLE) { vkDestroyDevice(device, nullptr); device = VK_NULL_HANDLE; }
        if (instance != VK_NULL_HANDLE) { vkDestroyInstance(instance, nullptr); instance = VK_NULL_HANDLE; }
        if (lib != nullptr) { ::dlclose(lib); lib = nullptr; }
    }
};

class MockIPC : public vr::IVRIPCResourceManagerClient {
public:
    explicit MockIPC(MockVulkanContext* vk) : vk_(vk) {}

    bool NewSharedVulkanImage(uint32_t nImageFormat, uint32_t nWidth, uint32_t nHeight, bool, bool, bool,
                              uint32_t, uint32_t, uint32_t, uint32_t, vr::SharedTextureHandle_t* pSharedHandle) override {
        MockVulkanContext::SharedImage img;
        if (!vk_->create_shared_image(nWidth, nHeight, static_cast<VkFormat>(nImageFormat), img)) {
            return false;
        }
        const vr::SharedTextureHandle_t handle = next_handle_++;
        images_[handle] = img;
        *pSharedHandle = handle;
        return true;
    }

    bool NewSharedVulkanBuffer(uint32_t, uint32_t, vr::SharedTextureHandle_t*) override { return false; }
    bool NewSharedVulkanSemaphore(bool, vr::SharedTextureHandle_t*) override { return false; }

    bool RefResource(vr::SharedTextureHandle_t hSharedHandle, uint64_t* pNewIpcHandle) override {
        auto it = images_.find(hSharedHandle);
        if (it == images_.end()) return false;
        if (pNewIpcHandle) *pNewIpcHandle = hSharedHandle;
        return true;
    }

    bool UnrefResource(vr::SharedTextureHandle_t hSharedHandle) override {
        auto it = images_.find(hSharedHandle);
        if (it == images_.end()) return false;
        vk_->destroy_image(it->second);
        images_.erase(it);
        return true;
    }

    bool GetDmabufFormats(uint32_t* pOutFormatCount, uint32_t*) override {
        if (pOutFormatCount) *pOutFormatCount = 0;
        return false;
    }
    bool GetDmabufModifiers(vr::EVRApplicationType, uint32_t, uint32_t* pOutModifierCount, uint64_t*) override {
        if (pOutModifierCount) *pOutModifierCount = 0;
        return false;
    }
    bool ImportDmabuf(vr::EVRApplicationType, vr::DmabufAttributes_t*, vr::SharedTextureHandle_t*) override { return false; }

    bool ReceiveSharedFd(uint64_t ulIpcHandle, int* pOutFd) override {
        auto it = images_.find(ulIpcHandle);
        if (it == images_.end() || it->second.fd < 0) return false;
        *pOutFd = ::dup(it->second.fd);
        return *pOutFd >= 0;
    }

    MockVulkanContext::SharedImage* find(vr::SharedTextureHandle_t h) {
        auto it = images_.find(h);
        return it == images_.end() ? nullptr : &it->second;
    }

    void cleanup_all() {
        for (auto& kv : images_) vk_->destroy_image(kv.second);
        images_.clear();
    }

private:
    MockVulkanContext* vk_;
    vr::SharedTextureHandle_t next_handle_ = 1;
    std::unordered_map<vr::SharedTextureHandle_t, MockVulkanContext::SharedImage> images_;
};

class MockSettings : public vr::IVRSettings {
public:
    const char* GetSettingsErrorNameFromEnum(vr::EVRSettingsError) override { return "None"; }
    void SetBool(const char*, const char*, bool, vr::EVRSettingsError* e) override { if (e) *e = vr::VRSettingsError_None; }
    void SetInt32(const char*, const char*, int32_t, vr::EVRSettingsError* e) override { if (e) *e = vr::VRSettingsError_None; }
    void SetFloat(const char*, const char*, float, vr::EVRSettingsError* e) override { if (e) *e = vr::VRSettingsError_None; }
    void SetString(const char*, const char*, const char*, vr::EVRSettingsError* e) override { if (e) *e = vr::VRSettingsError_None; }
    bool GetBool(const char*, const char*, vr::EVRSettingsError* e) override { if (e) *e = vr::VRSettingsError_UnsetSettingHasNoDefault; return false; }
    int32_t GetInt32(const char*, const char*, vr::EVRSettingsError* e) override { if (e) *e = vr::VRSettingsError_UnsetSettingHasNoDefault; return 0; }
    float GetFloat(const char*, const char*, vr::EVRSettingsError* e) override { if (e) *e = vr::VRSettingsError_UnsetSettingHasNoDefault; return 0.0f; }
    void GetString(const char*, const char*, char* val, uint32_t len, vr::EVRSettingsError* e) override {
        if (val && len > 0) val[0] = '\0';
        if (e) *e = vr::VRSettingsError_UnsetSettingHasNoDefault;
    }
    void RemoveSection(const char*, vr::EVRSettingsError* e) override { if (e) *e = vr::VRSettingsError_None; }
    void RemoveKeyInSection(const char*, const char*, vr::EVRSettingsError* e) override { if (e) *e = vr::VRSettingsError_None; }
};

class MockProperties : public vr::IVRProperties {
public:
    vr::ETrackedPropertyError ReadPropertyBatch(vr::PropertyContainerHandle_t, vr::PropertyRead_t*, uint32_t) override {
        return vr::TrackedProp_ValueNotProvidedByDevice;
    }
    vr::ETrackedPropertyError WritePropertyBatch(vr::PropertyContainerHandle_t, vr::PropertyWrite_t*, uint32_t) override {
        return vr::TrackedProp_Success;
    }
    const char* GetPropErrorNameFromEnum(vr::ETrackedPropertyError) override { return "TrackedProp_Success"; }
    vr::PropertyContainerHandle_t TrackedDeviceToPropertyContainer(vr::TrackedDeviceIndex_t nDevice) override {
        return static_cast<vr::PropertyContainerHandle_t>(nDevice) + 100;
    }
};

class MockDriverLog : public vr::IVRDriverLog {
public:
    void Log(const char* pchLogMessage) override {
        if (pchLogMessage) std::printf("[driver] %s", pchLogMessage);
    }
};

class MockDriverManager : public vr::IVRDriverManager {
public:
    uint32_t GetDriverCount() const override { return 1; }
    uint32_t GetDriverName(vr::DriverId_t, char* val, uint32_t len) override {
        const char* name = "pyrolinkvr";
        if (val && len > 0) std::snprintf(val, len, "%s", name);
        return static_cast<uint32_t>(std::strlen(name) + 1);
    }
    vr::DriverHandle_t GetDriverHandle(const char*) override { return 1; }
    bool IsEnabled(vr::DriverId_t) const override { return true; }
};

class MockResources : public vr::IVRResources {
public:
    uint32_t LoadSharedResource(const char*, char*, uint32_t) override { return 0; }
    uint32_t GetResourceFullPath(const char*, const char*, char* buf, uint32_t len) override {
        if (buf && len > 0) buf[0] = '\0';
        return 0;
    }
};

class MockDriverInput : public vr::IVRDriverInput {
public:
    vr::EVRInputError CreateBooleanComponent(vr::PropertyContainerHandle_t, const char*, vr::VRInputComponentHandle_t* h) override {
        if (h) *h = next_++;
        return vr::VRInputError_None;
    }
    vr::EVRInputError UpdateBooleanComponent(vr::VRInputComponentHandle_t, bool, double) override { return vr::VRInputError_None; }
    vr::EVRInputError CreateScalarComponent(vr::PropertyContainerHandle_t, const char*, vr::VRInputComponentHandle_t* h, vr::EVRScalarType, vr::EVRScalarUnits) override {
        if (h) *h = next_++;
        return vr::VRInputError_None;
    }
    vr::EVRInputError UpdateScalarComponent(vr::VRInputComponentHandle_t, float, double) override { return vr::VRInputError_None; }
    vr::EVRInputError CreateHapticComponent(vr::PropertyContainerHandle_t, const char*, vr::VRInputComponentHandle_t* h) override {
        if (h) *h = next_++;
        return vr::VRInputError_None;
    }
    vr::EVRInputError CreateSkeletonComponent(vr::PropertyContainerHandle_t, const char*, const char*, const char*, vr::EVRSkeletalTrackingLevel, const vr::VRBoneTransform_t*, uint32_t, vr::VRInputComponentHandle_t* h) override {
        if (h) *h = next_++;
        return vr::VRInputError_None;
    }
    vr::EVRInputError UpdateSkeletonComponent(vr::VRInputComponentHandle_t, vr::EVRSkeletalMotionRange, const vr::VRBoneTransform_t*, uint32_t) override { return vr::VRInputError_None; }
    vr::EVRInputError CreatePoseComponent(vr::PropertyContainerHandle_t, const char*, vr::VRInputComponentHandle_t* h) override {
        if (h) *h = next_++;
        return vr::VRInputError_None;
    }
    vr::EVRInputError UpdatePoseComponent(vr::VRInputComponentHandle_t, const vr::HmdMatrix34_t*, double) override { return vr::VRInputError_None; }
    vr::EVRInputError CreateEyeTrackingComponent(vr::PropertyContainerHandle_t, const char*, vr::VRInputComponentHandle_t* h) override {
        if (h) *h = next_++;
        return vr::VRInputError_None;
    }
    vr::EVRInputError UpdateEyeTrackingComponent(vr::VRInputComponentHandle_t, const vr::VREyeTrackingData_t*, double) override { return vr::VRInputError_None; }
private:
    vr::VRInputComponentHandle_t next_ = 10;
};

class MockServerDriverHost : public vr::IVRServerDriverHost {
public:
    vr::ITrackedDeviceServerDriver* hmd = nullptr;
    std::vector<vr::ITrackedDeviceServerDriver*> devices;

    bool TrackedDeviceAdded(const char* serial, vr::ETrackedDeviceClass cls, vr::ITrackedDeviceServerDriver* drv) override {
        std::printf("MockHost: TrackedDeviceAdded('%s', class=%d)\n", serial ? serial : "", static_cast<int>(cls));
        const uint32_t id = static_cast<uint32_t>(devices.size());
        devices.push_back(drv);
        if (cls == vr::TrackedDeviceClass_HMD) hmd = drv;
        return drv->Activate(id) == vr::VRInitError_None;
    }
    void TrackedDevicePoseUpdated(uint32_t, const vr::DriverPose_t&, uint32_t) override {}
    void VsyncEvent(double) override {}
    void VendorSpecificEvent(uint32_t, vr::EVREventType, const vr::VREvent_Data_t&, double) override {}
    bool IsExiting() override { return false; }
    bool PollNextEvent(vr::VREvent_t*, uint32_t) override { return false; }
    void GetRawTrackedDevicePoses(float, vr::TrackedDevicePose_t*, uint32_t) override {}
    void RequestRestart(const char*, const char*, const char*, const char*) override {}
    uint32_t GetFrameTimings(vr::Compositor_FrameTiming* pt, uint32_t n) override {
        if (pt && n > 0) {
            pt[0].m_flPreSubmitGpuMs = 1.2f;
            pt[0].m_flPostSubmitGpuMs = 0.5f;
            return 1;
        }
        return 0;
    }
    void SetDisplayEyeToHead(uint32_t, const vr::HmdMatrix34_t&, const vr::HmdMatrix34_t&) override {}
    void SetDisplayProjectionRaw(uint32_t, const vr::HmdRect2_t&, const vr::HmdRect2_t&) override {}
    void SetRecommendedRenderTargetSize(uint32_t, uint32_t, uint32_t) override {}
};

class MockDriverContext : public vr::IVRDriverContext {
public:
    MockDriverContext(MockServerDriverHost* host, MockSettings* settings, MockProperties* props,
                      MockDriverLog* log, MockDriverManager* mgr, MockResources* res,
                      MockDriverInput* input, MockIPC* ipc)
        : host_(host), settings_(settings), props_(props), log_(log), mgr_(mgr), res_(res), input_(input), ipc_(ipc) {}

    void* GetGenericInterface(const char* iface, vr::EVRInitError* err) override {
        auto ok = [&](void* p) { if (err) *err = vr::VRInitError_None; return p; };
        if (std::strcmp(iface, vr::IVRServerDriverHost_Version) == 0) return ok(host_);
        if (std::strcmp(iface, vr::IVRSettings_Version) == 0) return ok(settings_);
        if (std::strcmp(iface, vr::IVRProperties_Version) == 0) return ok(props_);
        if (std::strcmp(iface, vr::IVRDriverLog_Version) == 0) return ok(log_);
        if (std::strcmp(iface, vr::IVRDriverManager_Version) == 0) return ok(mgr_);
        if (std::strcmp(iface, vr::IVRResources_Version) == 0) return ok(res_);
        if (std::strcmp(iface, vr::IVRDriverInput_Version) == 0) return ok(input_);
        if (std::strcmp(iface, vr::IVRIPCResourceManagerClient_Version) == 0) return ok(ipc_);
        if (err) *err = vr::VRInitError_Init_InterfaceNotFound;
        return nullptr;
    }
    vr::DriverHandle_t GetDriverHandle() override { return 1; }

private:
    MockServerDriverHost* host_;
    MockSettings* settings_;
    MockProperties* props_;
    MockDriverLog* log_;
    MockDriverManager* mgr_;
    MockResources* res_;
    MockDriverInput* input_;
    MockIPC* ipc_;
};

std::string target_socket_path() {
    if (::access("/dev/shm", W_OK | X_OK) == 0) {
        std::ostringstream oss;
        oss << "/dev/shm/pyrolinkvr-vr-targets-" << static_cast<unsigned long>(::geteuid()) << ".sock";
        return oss.str();
    }
    if (const char* xdg = std::getenv("XDG_RUNTIME_DIR"); xdg != nullptr && xdg[0] != '\0') {
        return std::string(xdg) + "/pyrolinkvr-vr-targets.sock";
    }
    std::ostringstream oss;
    oss << "/tmp/pyrolinkvr-vr-targets-" << static_cast<unsigned long>(::geteuid()) << ".sock";
    return oss.str();
}

int connect_zero_copy_socket(std::vector<int>& out_fds, uint32_t& out_w, uint32_t& out_h, uint32_t& out_stride) {
    const std::string sock = target_socket_path();
    int fd = ::socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd < 0) return -1;
    sockaddr_un addr{};
    addr.sun_family = AF_UNIX;
    std::strncpy(addr.sun_path, sock.c_str(), sizeof(addr.sun_path) - 1);
    if (::connect(fd, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) != 0) {
        ::close(fd);
        return -1;
    }

    struct TargetHeader {
        uint32_t magic;
        uint32_t width;
        uint32_t height;
        uint32_t stride;
        uint32_t format;
        uint32_t count;
    } hdr{};

    alignas(cmsghdr) uint8_t ctrl[CMSG_SPACE(sizeof(int) * 4)]{};
    iovec iov{&hdr, sizeof(hdr)};
    msghdr msg{};
    msg.msg_iov = &iov;
    msg.msg_iovlen = 1;
    msg.msg_control = ctrl;
    msg.msg_controllen = sizeof(ctrl);
    if (::recvmsg(fd, &msg, 0) != static_cast<ssize_t>(sizeof(hdr)) || hdr.magic != 0x54564C50u || hdr.count < 3 || hdr.count > 4) {
        ::close(fd);
        return -1;
    }
    out_w = hdr.width;
    out_h = hdr.height;
    out_stride = hdr.stride;
    for (cmsghdr* c = CMSG_FIRSTHDR(&msg); c != nullptr; c = CMSG_NXTHDR(&msg, c)) {
        if (c->cmsg_level == SOL_SOCKET && c->cmsg_type == SCM_RIGHTS) {
            out_fds.resize(hdr.count);
            std::memcpy(out_fds.data(), CMSG_DATA(c), hdr.count * sizeof(int));
        }
    }
    uint8_t ack = 1;
    if (::send(fd, &ack, 1, 0) != 1) {
        ::close(fd);
        return -1;
    }
    return fd;
}

bool read_shm_snapshot(uint32_t expect_w, uint32_t expect_h, uint64_t& out_frame_idx, uint32_t& out_flags,
                       uint8_t out_left_bgra[4], uint8_t out_right_bgra[4]) {
    pyrolinkvr::bridge::SharedMemoryRegion shm;
    const size_t expected_bytes = static_cast<size_t>(pyrolinkvr::FrameChannelBytes(expect_w, expect_h));
    if (!shm.open_read_only(pyrolinkvr::kFrameChannelName, expected_bytes)) return false;

    const auto* hdr = reinterpret_cast<const pyrolinkvr::FrameChannelHeader*>(shm.data());
    for (int attempt = 0; attempt < 20; ++attempt) {
        const uint64_t seq1 = __atomic_load_n(&hdr->sequence, __ATOMIC_ACQUIRE);
        if ((seq1 & 1u) != 0) { std::this_thread::sleep_for(std::chrono::milliseconds(1)); continue; }
        if (hdr->magic != pyrolinkvr::kFrameChannelMagic || hdr->width != expect_w || hdr->height != expect_h) return false;
        const uint64_t fidx = hdr->frame_index;
        const uint32_t flags = hdr->reserved0;
        const uint32_t stride = hdr->stride;
        const uint8_t* pixels = shm.data() + pyrolinkvr::kFrameChannelHeaderSize;
        const uint32_t mid_y = expect_h / 2;
        const uint8_t* lp = pixels + static_cast<size_t>(mid_y) * stride + (expect_w / 4) * 4;
        const uint8_t* rp = pixels + static_cast<size_t>(mid_y) * stride + ((expect_w * 3) / 4) * 4;
        std::memcpy(out_left_bgra, lp, 4);
        std::memcpy(out_right_bgra, rp, 4);
        const uint64_t seq2 = __atomic_load_n(&hdr->sequence, __ATOMIC_ACQUIRE);
        if (seq1 == seq2) {
            out_frame_idx = fidx;
            out_flags = flags;
            return true;
        }
    }
    return false;
}

bool run_batch(vr::IVRDriverDirectModeComponent* dm, MockVulkanContext& vk, MockIPC& ipc,
               vr::IServerTrackedDeviceProvider* provider, uint32_t pid, uint32_t eye_w, uint32_t eye_h, int frames) {
    vr::IVRDriverDirectModeComponent::SwapTextureSetDesc_t desc{};
    desc.nWidth = eye_w;
    desc.nHeight = eye_h;
    desc.nFormat = static_cast<uint32_t>(VK_FORMAT_R8G8B8A8_UNORM);
    desc.nSampleCount = 1;

    vr::IVRDriverDirectModeComponent::SwapTextureSet_t left_set{};
    vr::IVRDriverDirectModeComponent::SwapTextureSet_t right_set{};
    dm->CreateSwapTextureSet(pid, &desc, &left_set);
    dm->CreateSwapTextureSet(pid, &desc, &right_set);
    if (left_set.rSharedTextureHandles[0] == 0 || right_set.rSharedTextureHandles[0] == 0) {
        std::fprintf(stderr, "CreateSwapTextureSet failed\n");
        return false;
    }

    uint32_t indices[2] = {0, 0};
    for (int f = 0; f < frames; ++f) {
        auto* l_img = ipc.find(left_set.rSharedTextureHandles[indices[0]]);
        auto* r_img = ipc.find(right_set.rSharedTextureHandles[indices[1]]);
        if (!l_img || !r_img) return false;

        if (!vk.clear_image(*l_img, 0.8f, 0.1f, 0.05f, 1.0f) ||
            !vk.clear_image(*r_img, 0.05f, 0.2f, 0.85f, 1.0f)) {
            return false;
        }

        vr::IVRDriverDirectModeComponent::SubmitLayerPerEye_t per_eye[2]{};
        for (int eye = 0; eye < 2; ++eye) {
            per_eye[eye].hTexture = eye == 0 ? left_set.rSharedTextureHandles[indices[0]]
                                             : right_set.rSharedTextureHandles[indices[1]];
            per_eye[eye].bounds = {0.0f, 0.0f, 1.0f, 1.0f};
            per_eye[eye].mHmdPose.m[0][0] = 1.0f;
            per_eye[eye].mHmdPose.m[1][1] = 1.0f;
            per_eye[eye].mHmdPose.m[2][2] = 1.0f;
        }

        provider->RunFrame();
        dm->SubmitLayer(per_eye);
        dm->Present(0);
        dm->PostPresent(nullptr);
        vr::DriverDirectMode_FrameTiming ft{};
        ft.m_nSize = sizeof(ft);
        dm->GetFrameTiming(&ft);
        vr::SharedTextureHandle_t handles[2] = {
            left_set.rSharedTextureHandles[indices[0]],
            right_set.rSharedTextureHandles[indices[1]],
        };
        dm->GetNextSwapTextureSetIndex(handles, &indices);
        std::this_thread::sleep_for(std::chrono::milliseconds(16));
    }
    return true;
}

} // namespace

int main(int argc, char** argv) {
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    const char* driver_path = argc > 1 ? argv[1]
        : "streamer/vrbridge/pkg/pyrolinkvr/bin/linux64/driver_pyrolinkvr.so";
    int serve_frames = 0;
    const char* ready_file = nullptr;
    for (int i = 2; i < argc; ++i) {
        if (std::strcmp(argv[i], "--serve-frames") == 0 && i + 1 < argc) {
            serve_frames = std::atoi(argv[++i]);
        } else if (std::strcmp(argv[i], "--ready-file") == 0 && i + 1 < argc) {
            ready_file = argv[++i];
        }
    }

    MockVulkanContext vk;
    if (!vk.init()) return 10;

    void* drv_so = ::dlopen(driver_path, RTLD_NOW | RTLD_LOCAL);
    if (!drv_so) {
        std::fprintf(stderr, "dlopen(%s) failed: %s\n", driver_path, ::dlerror());
        return 11;
    }
    auto factory = reinterpret_cast<HmdDriverFactoryFn>(::dlsym(drv_so, "HmdDriverFactory"));
    if (!factory) {
        std::fprintf(stderr, "HmdDriverFactory symbol missing\n");
        return 12;
    }

    int err = 0;
    auto* provider = static_cast<vr::IServerTrackedDeviceProvider*>(
        factory(vr::IServerTrackedDeviceProvider_Version, &err));
    if (!provider) {
        std::fprintf(stderr, "HmdDriverFactory returned null (err=%d)\n", err);
        return 13;
    }

    MockServerDriverHost host;
    MockSettings settings;
    MockProperties props;
    MockDriverLog dlog;
    MockDriverManager dmgr;
    MockResources res;
    MockDriverInput input;
    MockIPC ipc(&vk);
    MockDriverContext ctx(&host, &settings, &props, &dlog, &dmgr, &res, &input, &ipc);

    // Allow the standalone Vulkan driver harness to initialize driver_pyrolinkvr.so
    // without requiring the C# streamer to hold /dev/shm/pyrolinkvr_driver_active.lock.
    if (std::getenv("PYROLINKVR_FORCE_DRIVER_ACTIVE") == nullptr) {
        ::setenv("PYROLINKVR_FORCE_DRIVER_ACTIVE", "1", 0);
    }

    if (provider->Init(&ctx) != vr::VRInitError_None || host.hmd == nullptr) {
        std::fprintf(stderr, "Provider::Init failed\n");
        return 14;
    }

    auto* dm = static_cast<vr::IVRDriverDirectModeComponent*>(
        host.hmd->GetComponent(vr::IVRDriverDirectModeComponent_Version));
    if (!dm) {
        std::fprintf(stderr, "HMD missing IVRDriverDirectModeComponent\n");
        return 15;
    }

    // Batch 1: 12 frames at 512x512 -> 1024x512 CPU SHM path
    if (!run_batch(dm, vk, ipc, provider, 1001, 512, 512, 12)) return 16;
    std::this_thread::sleep_for(std::chrono::milliseconds(100));

    uint64_t f1 = 0;
    uint32_t flags1 = 0;
    uint8_t lbgra[4]{}, rbgra[4]{};
    if (!read_shm_snapshot(1024, 512, f1, flags1, lbgra, rbgra) || f1 < 10) {
        std::fprintf(stderr, "Batch 1 SHM verification failed (frame=%llu)\n", static_cast<unsigned long long>(f1));
        return 17;
    }
    std::printf("Batch 1 OK: frame=%llu left_BGRA=(%u,%u,%u,%u) right_BGRA=(%u,%u,%u,%u)\n",
                static_cast<unsigned long long>(f1),
                lbgra[0], lbgra[1], lbgra[2], lbgra[3],
                rbgra[0], rbgra[1], rbgra[2], rbgra[3]);
    if (lbgra[2] < 180 || lbgra[0] > 40 || rbgra[0] < 180 || rbgra[2] > 40) {
        std::fprintf(stderr, "Batch 1 color mismatch!\n");
        return 18;
    }

    // DestroyAllSwapTextureSets + recreate at 640x480 (DirectMode keeps original 1024x512 target dimensions)
    dm->DestroyAllSwapTextureSets(1001);
    if (!run_batch(dm, vk, ipc, provider, 1002, 640, 480, 12)) {
        ipc.cleanup_all(); provider->Cleanup(); ::dlclose(drv_so); vk.release(); return 19;
    }
    std::this_thread::sleep_for(std::chrono::milliseconds(100));

    uint64_t f2 = 0;
    uint32_t flags2 = 0;
    if (!read_shm_snapshot(1024, 512, f2, flags2, lbgra, rbgra) || f2 <= f1 + 8) {
        std::fprintf(stderr, "Batch 2 resize SHM verification failed (f1=%llu f2=%llu)\n",
                     static_cast<unsigned long long>(f1), static_cast<unsigned long long>(f2));
        ipc.cleanup_all(); provider->Cleanup(); ::dlclose(drv_so); vk.release();
        return 20;
    }
    std::printf("Batch 2 (post-DestroyAllSwapTextureSets 640x480 -> 1024x512) OK: frame=%llu\n",
                static_cast<unsigned long long>(f2));

    // Zero-copy Unix socket test (SCM_RIGHTS)
    std::vector<int> zc_fds;
    uint32_t zc_w = 0, zc_h = 0, zc_stride = 0;
    int zc_sock = connect_zero_copy_socket(zc_fds, zc_w, zc_h, zc_stride);
    if (zc_sock < 0) {
        std::fprintf(stderr, "Zero-copy SCM_RIGHTS socket connect failed\n");
        ipc.cleanup_all(); provider->Cleanup(); ::dlclose(drv_so); vk.release();
        return 21;
    }
    std::printf("Zero-copy SCM_RIGHTS OK: %ux%u stride=%u fds=%zu\n", zc_w, zc_h, zc_stride, zc_fds.size());

    if (!run_batch(dm, vk, ipc, provider, 1003, 640, 480, 6)) {
        for (int fd : zc_fds) ::close(fd);
        ::close(zc_sock);
        ipc.cleanup_all(); provider->Cleanup(); ::dlclose(drv_so); vk.release();
        return 22;
    }
    std::this_thread::sleep_for(std::chrono::milliseconds(100));

    uint64_t f3 = 0;
    uint32_t flags3 = 0;
    if (!read_shm_snapshot(1024, 512, f3, flags3, lbgra, rbgra) || f3 <= f2 + 3 ||
        (flags3 & pyrolinkvr::kFrameFlagZeroCopy) == 0) {
        std::fprintf(stderr, "Batch 3 zero-copy SHM check failed (f2=%llu f3=%llu flags=0x%x)\n",
                     static_cast<unsigned long long>(f2), static_cast<unsigned long long>(f3), flags3);
        for (int fd : zc_fds) ::close(fd);
        ::close(zc_sock);
        ipc.cleanup_all(); provider->Cleanup(); ::dlclose(drv_so); vk.release();
        return 23;
    }
    std::printf("Batch 3 Zero-copy frames OK: frame=%llu flags=0x%08x\n",
                static_cast<unsigned long long>(f3), flags3);

    for (int fd : zc_fds) ::close(fd);
    ::close(zc_sock);

    if (serve_frames > 0) {
        if (ready_file != nullptr) {
            if (FILE* rf = std::fopen(ready_file, "w")) {
                std::fprintf(rf, "ready\n");
                std::fclose(rf);
            }
        }
        std::printf("Serving %d live frames for external .NET reader...\n", serve_frames);
        if (!run_batch(dm, vk, ipc, provider, 1004, 640, 480, serve_frames)) {
            ipc.cleanup_all(); provider->Cleanup(); ::dlclose(drv_so); vk.release(); return 24;
        }
    }

    dm->DestroyAllSwapTextureSets(1002);
    dm->DestroyAllSwapTextureSets(1003);
    if (serve_frames > 0) dm->DestroyAllSwapTextureSets(1004);
    ipc.cleanup_all();
    provider->Cleanup();
    ::dlclose(drv_so);
    vk.release();
    std::printf("ALL LINUX VR DRIVER HARNESS CHECKS PASSED\n");
    return 0;
}
