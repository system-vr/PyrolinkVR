// Automated headless Vulkan validation test targeting the Steam Frame client stack
// (Mesa Lavapipe + VK_LAYER_KHRONOS_validation, zero OpenXR/HMD required).
//
// Exercises:
//  1. Presenter::Init, decode layout transitions, single-layer foveated RecordEye,
//     HUD warning banner & full telemetry HUD upload, and mid-session ResizeFoveatedViews
//     with exact Steam Frame parameters (5688x2880, B8G8R8A8_SRGB, 2160x2160 eyes, fdm=no).
//  2. Presenter with YCoCg + 4:4:4 + optical flow enabled + 2-layer sub-rect guard-band
//     (RecordEye sub-rect + RecordFocusEye + vkCmdClearAttachments outer wipes).
//  3. VortexRenderer::Init + lobby/vortex RecordEye + Shutdown.
//
// Fails on any Vulkan validation ERROR or crash so shader/descriptor/layout bugs that
// Qualcomm's proprietary Adreno driver tolerates are caught before reaching Steam Frame.
#include "log.h"
#include "presenter.h"
#include "vortex_renderer.h"

#include <vulkan/vulkan.h>

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

namespace {

int g_validation_errors = 0;
int g_validation_warnings = 0;

VKAPI_ATTR VkBool32 VKAPI_CALL DebugCallback(
    VkDebugUtilsMessageSeverityFlagBitsEXT severity,
    VkDebugUtilsMessageTypeFlagsEXT type,
    const VkDebugUtilsMessengerCallbackDataEXT* data,
    void* /*user*/) {
    const char* sev = "INFO";
    if (severity & VK_DEBUG_UTILS_MESSAGE_SEVERITY_ERROR_BIT_EXT) {
        sev = "ERROR";
        ++g_validation_errors;
    } else if (severity & VK_DEBUG_UTILS_MESSAGE_SEVERITY_WARNING_BIT_EXT) {
        sev = "WARN";
        ++g_validation_warnings;
    }
    std::fprintf(stderr, "[VULKAN %s] (type=0x%x) %s: %s\n",
                 sev, (unsigned)type,
                 data->pMessageIdName ? data->pMessageIdName : "(null)",
                 data->pMessage ? data->pMessage : "(null)");
    return VK_FALSE;
}

bool HasExt(const std::vector<VkExtensionProperties>& exts, const char* name) {
    for (const auto& e : exts) {
        if (std::strcmp(e.extensionName, name) == 0) return true;
    }
    return false;
}

struct TestImage {
    VkImage image = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
};

bool CreateTestImage(VkPhysicalDevice phys, VkDevice device, uint32_t w, uint32_t h,
                     VkFormat fmt, TestImage& out) {
    VkImageCreateInfo ici{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    ici.imageType = VK_IMAGE_TYPE_2D;
    ici.format = fmt;
    ici.extent = {w, h, 1};
    ici.mipLevels = 1;
    ici.arrayLayers = 1;
    ici.samples = VK_SAMPLE_COUNT_1_BIT;
    ici.tiling = VK_IMAGE_TILING_OPTIMAL;
    ici.usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
    ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    if (vkCreateImage(device, &ici, nullptr, &out.image) != VK_SUCCESS) return false;

    VkMemoryRequirements req{};
    vkGetImageMemoryRequirements(device, out.image, &req);
    VkPhysicalDeviceMemoryProperties mp{};
    vkGetPhysicalDeviceMemoryProperties(phys, &mp);
    uint32_t mem_idx = UINT32_MAX;
    for (uint32_t i = 0; i < mp.memoryTypeCount; ++i) {
        if ((req.memoryTypeBits & (1u << i)) &&
            (mp.memoryTypes[i].propertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT)) {
            mem_idx = i;
            break;
        }
    }
    if (mem_idx == UINT32_MAX) return false;

    VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    mai.allocationSize = req.size;
    mai.memoryTypeIndex = mem_idx;
    if (vkAllocateMemory(device, &mai, nullptr, &out.memory) != VK_SUCCESS ||
        vkBindImageMemory(device, out.image, out.memory, 0) != VK_SUCCESS) {
        return false;
    }
    return true;
}

void DestroyTestImage(VkDevice device, TestImage& img) {
    if (img.image != VK_NULL_HANDLE) { vkDestroyImage(device, img.image, nullptr); img.image = VK_NULL_HANDLE; }
    if (img.memory != VK_NULL_HANDLE) { vkFreeMemory(device, img.memory, nullptr); img.memory = VK_NULL_HANDLE; }
}

bool TestSteamFrameSingleLayer(VkInstance instance, VkPhysicalDevice phys, VkDevice device,
                               uint32_t qfam, VkQueue queue) {
    std::fprintf(stderr, "\n=== Case 1: Steam Frame single-layer foveated (BT.709, 4:2:0, optflow=off) ===\n");
    pyrolinkvr::Presenter presenter;
    presenter.set_layout(pyrolinkvr::Presenter::Layout::Foveated);
    presenter.set_chroma444(false);
    presenter.set_ycocg(false);
    presenter.set_frame_period_ms(1000.0f / 72.0f);
    presenter.SetLumaSharpen(true);
    presenter.set_foveation_fdm(false);
    presenter.set_direct_fdm(false);
    presenter.set_optical_flow_enabled(false);
    presenter.set_foveated_extents(1422, 1440, 568, 576);

    std::string err;
    if (!presenter.Init(instance, phys, device, qfam, queue,
                        VK_FORMAT_B8G8R8A8_SRGB, 5688, 2880, /*fragment_path=*/false, err)) {
        std::fprintf(stderr, "FAIL: Presenter::Init: %s\n", err.c_str());
        return false;
    }

    TestImage eye_img{};
    if (!CreateTestImage(phys, device, 2160, 2160, VK_FORMAT_B8G8R8A8_SRGB, eye_img)) {
        std::fprintf(stderr, "FAIL: CreateTestImage\n");
        presenter.Shutdown();
        return false;
    }

    // Decode layout transition on slot 0
    VkCommandBuffer dec_cmd = VK_NULL_HANDLE;
    if (!presenter.BeginDecodeRecording(0, dec_cmd, 0, false)) {
        std::fprintf(stderr, "FAIL: BeginDecodeRecording\n");
        presenter.Shutdown();
        DestroyTestImage(device, eye_img);
        return false;
    }
    presenter.RecordBeforeDecode(dec_cmd);
    presenter.RecordAfterDecode(dec_cmd);
    presenter.SubmitDecodeRecording();
    presenter.WaitForDecodePending();

    // Draw with HUD warning banner + full telemetry HUD
    const float rects[2][4] = {{0.4f, 0.4f, 0.2f, 0.2f}, {0.4f, 0.4f, 0.2f, 0.2f}};
    presenter.SetActiveFrame(0, rects, false);
    presenter.SetHudVisible(true);
    presenter.UpdateHudWarningBanner("Version mismatch: Client 0.107 vs Streamer 0.106 - Aligning versions is recommended");
    if (VkCommandBuffer cmd = presenter.Begin()) {
        presenter.RecordHudUpload(cmd);
        presenter.RecordEye(cmd, eye_img.image, 2160, 2160, 0, VK_NULL_HANDLE, false, 2160, 2160);
        presenter.RecordEye(cmd, eye_img.image, 2160, 2160, 1, VK_NULL_HANDLE, false, 2160, 2160);
        presenter.SubmitAndWait();
        presenter.WaitForPending();
    }

    pyrolinkvr::Presenter::HudStats hs{};
    hs.present_fps = 72.0;
    hs.stream_fps = 72.0;
    hs.latency_ms = 24.5;
    hs.foveated_streaming = true;
    std::snprintf(hs.warning_banner, sizeof(hs.warning_banner), "Version mismatch test");
    presenter.UpdateHud(hs);
    if (VkCommandBuffer cmd = presenter.Begin()) {
        presenter.RecordHudUpload(cmd);
        presenter.RecordEye(cmd, eye_img.image, 2160, 2160, 0, VK_NULL_HANDLE, false, 2160, 2160);
        presenter.RecordEye(cmd, eye_img.image, 2160, 2160, 1, VK_NULL_HANDLE, false, 2160, 2160);
        presenter.SubmitAndWait();
        presenter.WaitForPending();
    }

    // Exercise mid-session foveated resize (both focus and peripheral)
    if (!presenter.ResizeFoveatedViews(2, 640, 640, false) ||
        !presenter.ResizeFoveatedViews(0, 1136, 1152, false)) {
        std::fprintf(stderr, "FAIL: ResizeFoveatedViews\n");
        presenter.Shutdown();
        DestroyTestImage(device, eye_img);
        return false;
    }
    if (presenter.BeginDecodeRecording(0, dec_cmd, 0, false)) {
        presenter.RecordBeforeDecode(dec_cmd);
        presenter.RecordAfterDecode(dec_cmd);
        presenter.SubmitDecodeRecording();
        presenter.WaitForDecodePending();
    }
    if (VkCommandBuffer cmd = presenter.Begin()) {
        presenter.RecordEye(cmd, eye_img.image, 2160, 2160, 0, VK_NULL_HANDLE, false, 2160, 2160);
        presenter.SubmitAndWait();
        presenter.WaitForPending();
    }

    presenter.Shutdown();
    DestroyTestImage(device, eye_img);
    std::fprintf(stderr, "Case 1 PASSED.\n");
    return true;
}

bool TestTwoLayerGuardBandAndOptFlow(VkInstance instance, VkPhysicalDevice phys, VkDevice device,
                                     uint32_t qfam, VkQueue queue) {
    std::fprintf(stderr, "\n=== Case 2: YCoCg + 4:4:4 + optflow=on + 2-layer sub-rect guard band ===\n");
    pyrolinkvr::Presenter presenter;
    presenter.set_layout(pyrolinkvr::Presenter::Layout::Foveated);
    presenter.set_chroma444(true);
    presenter.set_ycocg(true);
    presenter.set_frame_period_ms(1000.0f / 80.0f);
    presenter.SetLumaSharpen(true);
    presenter.set_foveation_fdm(false);
    presenter.set_direct_fdm(false);
    presenter.set_optical_flow_enabled(true);
    presenter.set_foveated_extents(1422, 1440, 568, 576);

    std::string err;
    if (!presenter.Init(instance, phys, device, qfam, queue,
                        VK_FORMAT_B8G8R8A8_SRGB, 5688, 2880, /*fragment_path=*/false, err)) {
        std::fprintf(stderr, "FAIL: Presenter::Init (Case 2): %s\n", err.c_str());
        return false;
    }

    TestImage eye_img{}, focus_img{};
    if (!CreateTestImage(phys, device, 2160, 2160, VK_FORMAT_B8G8R8A8_SRGB, eye_img) ||
        !CreateTestImage(phys, device, 800, 800, VK_FORMAT_B8G8R8A8_SRGB, focus_img)) {
        std::fprintf(stderr, "FAIL: CreateTestImage (Case 2)\n");
        presenter.Shutdown();
        DestroyTestImage(device, eye_img);
        DestroyTestImage(device, focus_img);
        return false;
    }

    VkCommandBuffer dec_cmd = VK_NULL_HANDLE;
    for (int slot = 0; slot < 2; ++slot) {
        if (presenter.BeginDecodeRecording(slot, dec_cmd, 0, false)) {
            presenter.RecordBeforeDecode(dec_cmd);
            presenter.RecordAfterDecode(dec_cmd);
            presenter.SubmitDecodeRecording();
            presenter.WaitForDecodePending();
        }
    }

    const float rects[2][4] = {{0.35f, 0.35f, 0.30f, 0.30f}, {0.35f, 0.35f, 0.30f, 0.30f}};
    presenter.SetActiveFrame(1, rects, false);
    presenter.SetHudVisible(true);
    presenter.SetReprojectionWarpFactor(0.5f);
    if (VkCommandBuffer cmd = presenter.Begin()) {
        presenter.RecordHudUpload(cmd);
        // Exercise optical_flow.comp compute dispatch + barriers between slots 0 and 1.
        for (int e = 0; e < 2; ++e) {
            presenter.DispatchOpticalFlow(
                cmd, e, /*prev_slot=*/0, /*curr_slot=*/1,
                presenter.InternalMvView(e, 1), presenter.mv_width(), presenter.mv_height());
        }
        // Sub-rect Layer 0 (1600x1600 inside 2160x2160) -> exercises 8px guard band + outer clear
        presenter.RecordEye(cmd, eye_img.image, 2160, 2160, 0, VK_NULL_HANDLE, /*periph_only=*/true, 1600, 1600);
        presenter.RecordEye(cmd, eye_img.image, 2160, 2160, 1, VK_NULL_HANDLE, /*periph_only=*/true, 1600, 1600);
        // Sub-rect Layer 1 (600x600 inside 800x800) -> exercises 8px transparent guard band clear
        presenter.RecordFocusEye(cmd, focus_img.image, 800, 800, 600, 600, 0);
        presenter.RecordFocusEye(cmd, focus_img.image, 800, 800, 600, 600, 1);
        presenter.SubmitAndWait();
        presenter.WaitForPending();
    }

    presenter.Shutdown();
    DestroyTestImage(device, eye_img);
    DestroyTestImage(device, focus_img);
    std::fprintf(stderr, "Case 2 PASSED.\n");
    return true;
}

bool TestVortexRenderer(VkPhysicalDevice phys, VkDevice device, uint32_t qfam, VkQueue queue) {
    std::fprintf(stderr, "\n=== Case 3: VortexRenderer Init + Lobby RecordEye + Shutdown ===\n");
    pyrolinkvr::VortexRenderer vortex;
    std::string err;
    if (!vortex.Init(phys, device, qfam, queue, VK_FORMAT_B8G8R8A8_SRGB, /*use_foveation_fdm=*/false, err)) {
        std::fprintf(stderr, "FAIL: VortexRenderer::Init: %s\n", err.c_str());
        return false;
    }

    TestImage eye_img{};
    if (!CreateTestImage(phys, device, 2160, 2160, VK_FORMAT_B8G8R8A8_SRGB, eye_img)) {
        std::fprintf(stderr, "FAIL: CreateTestImage (Case 3)\n");
        vortex.Shutdown();
        return false;
    }

    pyrolinkvr::VortexRenderer::PushConstants pc{};
    pc.basis_c[2] = -1.0f;
    pc.basis_c[3] = 1.0f;
    pc.basis_rx[0] = 1.0f;
    pc.basis_rx[3] = 1.0f;
    pc.basis_ry[1] = -1.0f;
    if (vortex.BeginFrame()) {
        vortex.RecordEye(0, eye_img.image, 2160, 2160, VK_NULL_HANDLE, pc);
        vortex.RecordEye(1, eye_img.image, 2160, 2160, VK_NULL_HANDLE, pc);
        vortex.EndAndSubmit();
        vortex.WaitIdle();
    }

    vortex.Shutdown();
    DestroyTestImage(device, eye_img);
    std::fprintf(stderr, "Case 3 PASSED.\n");
    return true;
}

} // namespace

int main() {
    VkApplicationInfo ai{VK_STRUCTURE_TYPE_APPLICATION_INFO};
    ai.pApplicationName = "PyrolinkVR-SteamFrameVulkanTest";
    ai.apiVersion = VK_API_VERSION_1_2;

    const char* layers[] = {"VK_LAYER_KHRONOS_validation"};
    const char* inst_exts[] = {VK_EXT_DEBUG_UTILS_EXTENSION_NAME};

    VkInstanceCreateInfo ici{VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO};
    ici.pApplicationInfo = &ai;
    ici.enabledLayerCount = 1;
    ici.ppEnabledLayerNames = layers;
    ici.enabledExtensionCount = 1;
    ici.ppEnabledExtensionNames = inst_exts;

    VkInstance instance = VK_NULL_HANDLE;
    if (vkCreateInstance(&ici, nullptr, &instance) != VK_SUCCESS) {
        std::fprintf(stderr, "FAIL: vkCreateInstance (ensure mesa-vulkan-drivers + vulkan-validationlayers are installed)\n");
        return 1;
    }

    VkDebugUtilsMessengerEXT messenger = VK_NULL_HANDLE;
    auto pfnCreate = reinterpret_cast<PFN_vkCreateDebugUtilsMessengerEXT>(
        vkGetInstanceProcAddr(instance, "vkCreateDebugUtilsMessengerEXT"));
    if (pfnCreate) {
        VkDebugUtilsMessengerCreateInfoEXT dci{VK_STRUCTURE_TYPE_DEBUG_UTILS_MESSENGER_CREATE_INFO_EXT};
        dci.messageSeverity = VK_DEBUG_UTILS_MESSAGE_SEVERITY_WARNING_BIT_EXT |
                              VK_DEBUG_UTILS_MESSAGE_SEVERITY_ERROR_BIT_EXT;
        dci.messageType = VK_DEBUG_UTILS_MESSAGE_TYPE_GENERAL_BIT_EXT |
                          VK_DEBUG_UTILS_MESSAGE_TYPE_VALIDATION_BIT_EXT |
                          VK_DEBUG_UTILS_MESSAGE_TYPE_PERFORMANCE_BIT_EXT;
        dci.pfnUserCallback = DebugCallback;
        pfnCreate(instance, &dci, nullptr, &messenger);
    }

    uint32_t phys_count = 0;
    vkEnumeratePhysicalDevices(instance, &phys_count, nullptr);
    if (phys_count == 0) {
        std::fprintf(stderr, "FAIL: No Vulkan physical devices found\n");
        return 1;
    }
    std::vector<VkPhysicalDevice> phys_list(phys_count);
    vkEnumeratePhysicalDevices(instance, &phys_count, phys_list.data());
    VkPhysicalDevice phys = phys_list[0];
    VkPhysicalDeviceProperties props{};
    vkGetPhysicalDeviceProperties(phys, &props);
    std::fprintf(stderr, "Vulkan ICD: %s (api %u.%u.%u)\n",
                 props.deviceName,
                 VK_VERSION_MAJOR(props.apiVersion),
                 VK_VERSION_MINOR(props.apiVersion),
                 VK_VERSION_PATCH(props.apiVersion));

    uint32_t qcount = 0;
    vkGetPhysicalDeviceQueueFamilyProperties(phys, &qcount, nullptr);
    std::vector<VkQueueFamilyProperties> qprops(qcount);
    vkGetPhysicalDeviceQueueFamilyProperties(phys, &qcount, qprops.data());
    uint32_t qfam = 0;
    for (uint32_t i = 0; i < qcount; ++i) {
        if ((qprops[i].queueFlags & (VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT)) ==
            (VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT)) {
            qfam = i;
            break;
        }
    }

    uint32_t ext_count = 0;
    vkEnumerateDeviceExtensionProperties(phys, nullptr, &ext_count, nullptr);
    std::vector<VkExtensionProperties> avail_exts(ext_count);
    vkEnumerateDeviceExtensionProperties(phys, nullptr, &ext_count, avail_exts.data());

    std::vector<const char*> dev_exts;
    const bool has_sync2 = HasExt(avail_exts, VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME);
    if (has_sync2) dev_exts.push_back(VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME);
    if (HasExt(avail_exts, VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME)) {
        dev_exts.push_back(VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME);
    }

    VkPhysicalDeviceTimelineSemaphoreFeatures timeline_feat{
        VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES};
    timeline_feat.timelineSemaphore = VK_TRUE;

    VkPhysicalDeviceSynchronization2FeaturesKHR sync2{
        VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES_KHR};
    sync2.synchronization2 = VK_TRUE;
    sync2.pNext = &timeline_feat;

    float prio = 1.0f;
    VkDeviceQueueCreateInfo qci{VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO};
    qci.queueFamilyIndex = qfam;
    qci.queueCount = 1;
    qci.pQueuePriorities = &prio;

    VkDeviceCreateInfo dci{VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO};
    dci.pNext = has_sync2 ? static_cast<void*>(&sync2) : static_cast<void*>(&timeline_feat);
    dci.queueCreateInfoCount = 1;
    dci.pQueueCreateInfos = &qci;
    dci.enabledExtensionCount = (uint32_t)dev_exts.size();
    dci.ppEnabledExtensionNames = dev_exts.data();

    VkDevice device = VK_NULL_HANDLE;
    if (vkCreateDevice(phys, &dci, nullptr, &device) != VK_SUCCESS) {
        std::fprintf(stderr, "FAIL: vkCreateDevice\n");
        return 1;
    }
    VkQueue queue = VK_NULL_HANDLE;
    vkGetDeviceQueue(device, qfam, 0, &queue);

    const bool ok1 = TestSteamFrameSingleLayer(instance, phys, device, qfam, queue);
    const bool ok2 = TestTwoLayerGuardBandAndOptFlow(instance, phys, device, qfam, queue);
    const bool ok3 = TestVortexRenderer(phys, device, qfam, queue);

    vkDestroyDevice(device, nullptr);
    auto pfnDestroy = reinterpret_cast<PFN_vkDestroyDebugUtilsMessengerEXT>(
        vkGetInstanceProcAddr(instance, "vkDestroyDebugUtilsMessengerEXT"));
    if (pfnDestroy && messenger) pfnDestroy(instance, messenger, nullptr);
    vkDestroyInstance(instance, nullptr);

    std::fprintf(stderr, "\n=== STEAM FRAME VULKAN VALIDATION SUMMARY: cases=%d/%d errors=%d warnings=%d ===\n",
                 (ok1 ? 1 : 0) + (ok2 ? 1 : 0) + (ok3 ? 1 : 0), 3,
                 g_validation_errors, g_validation_warnings);
    return (ok1 && ok2 && ok3 && g_validation_errors == 0) ? 0 : 1;
}
