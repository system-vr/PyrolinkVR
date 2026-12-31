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
#include "decode/v4l2_video_decoder.h"
#include "log.h"
#include "platform_linux.h"
#include "presenter.h"
#include "vortex_renderer.h"

#include <vulkan/vulkan.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <functional>
#include <string>
#include <sys/socket.h>
#include <sys/un.h>
#include <thread>
#include <unistd.h>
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
    ici.usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_SAMPLED_BIT |
                VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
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
    std::vector<uint8_t> panel_rgba(
        static_cast<size_t>(pyrolinkvr::VortexRenderer::kPanelWidth) *
        static_cast<size_t>(pyrolinkvr::VortexRenderer::kPanelHeight) * 4u, 0xFFu);
    pyrolinkvr::VortexRenderer::OverlayQuad quad{};
    quad.c00[0] = -0.5f; quad.c00[1] = -0.5f; quad.c00[3] = 1.0f;
    quad.c10[0] =  0.5f; quad.c10[1] = -0.5f; quad.c10[3] = 1.0f;
    quad.c01[0] = -0.5f; quad.c01[1] =  0.5f; quad.c01[3] = 1.0f;
    quad.c11[0] =  0.5f; quad.c11[1] =  0.5f; quad.c11[3] = 1.0f;
    quad.color[0] = quad.color[1] = quad.color[2] = quad.color[3] = 1.0f;
    quad.style[0] = 0.0f;
    TestImage panel_quad_img{};
    TestImage reticle_quad_img{};
    const bool have_quad_imgs =
        CreateTestImage(phys, device, pyrolinkvr::VortexRenderer::kPanelWidth,
                        pyrolinkvr::VortexRenderer::kPanelHeight, VK_FORMAT_B8G8R8A8_SRGB, panel_quad_img) &&
        CreateTestImage(phys, device, 64, 64, VK_FORMAT_B8G8R8A8_SRGB, reticle_quad_img);
    // Upload panel twice to exercise UNDEFINED -> mipmap blit -> SHADER_READ_ONLY, re-upload barriers,
    // native OpenXR quad panel copy, and reticle quad rendering.
    for (int pass = 0; pass < 2; ++pass) {
        vortex.UpdatePanelPixels(panel_rgba.data(), panel_rgba.size());
        const uint32_t off_cap = (pass == 0)
            ? pyrolinkvr::VortexRenderer::kLobbyMaxOffscreenDim
            : pyrolinkvr::VortexRenderer::kMaxOffscreenDim;
        if (vortex.BeginFrame()) {
            vortex.RecordEye(0, eye_img.image, 2160, 2160, VK_NULL_HANDLE, pc, &quad, 1, false, off_cap);
            vortex.RecordEye(1, eye_img.image, 2160, 2160, VK_NULL_HANDLE, pc, &quad, 1, false, off_cap);
            if (have_quad_imgs) {
                vortex.RecordQuadPanel(panel_quad_img.image,
                                       pyrolinkvr::VortexRenderer::kPanelWidth,
                                       pyrolinkvr::VortexRenderer::kPanelHeight,
                                       /*use_transfer_dst=*/false);
                vortex.RecordReticleQuad(reticle_quad_img.image, 64, 64, pass == 1);
            }
            vortex.EndAndSubmit();
            vortex.WaitIdle();
        }
    }

    vortex.Shutdown();
    DestroyTestImage(device, reticle_quad_img);
    DestroyTestImage(device, panel_quad_img);
    DestroyTestImage(device, eye_img);
    std::fprintf(stderr, "Case 3 PASSED.\n");
    return true;
}

uint32_t FindMemoryType(VkPhysicalDevice phys, uint32_t bits, VkMemoryPropertyFlags req) {
    VkPhysicalDeviceMemoryProperties mp{};
    vkGetPhysicalDeviceMemoryProperties(phys, &mp);
    for (uint32_t i = 0; i < mp.memoryTypeCount; ++i) {
        if ((bits & (1u << i)) && (mp.memoryTypes[i].propertyFlags & req) == req) return i;
    }
    return UINT32_MAX;
}

bool SubmitOneShot(VkDevice device, uint32_t qfam, VkQueue queue,
                   const std::function<void(VkCommandBuffer)>& rec) {
    VkCommandPoolCreateInfo cpci{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    cpci.flags = VK_COMMAND_POOL_CREATE_TRANSIENT_BIT;
    cpci.queueFamilyIndex = qfam;
    VkCommandPool pool = VK_NULL_HANDLE;
    if (vkCreateCommandPool(device, &cpci, nullptr, &pool) != VK_SUCCESS) return false;
    VkCommandBufferAllocateInfo ai{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
    ai.commandPool = pool;
    ai.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    ai.commandBufferCount = 1;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    if (vkAllocateCommandBuffers(device, &ai, &cmd) != VK_SUCCESS) {
        vkDestroyCommandPool(device, pool, nullptr);
        return false;
    }
    VkCommandBufferBeginInfo bi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    bi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    vkBeginCommandBuffer(cmd, &bi);
    rec(cmd);
    vkEndCommandBuffer(cmd);
    VkFenceCreateInfo fci{VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fence = VK_NULL_HANDLE;
    vkCreateFence(device, &fci, nullptr, &fence);
    VkSubmitInfo si{VK_STRUCTURE_TYPE_SUBMIT_INFO};
    si.commandBufferCount = 1;
    si.pCommandBuffers = &cmd;
    const bool ok = (vkQueueSubmit(queue, 1, &si, fence) == VK_SUCCESS) &&
                    (vkWaitForFences(device, 1, &fence, VK_TRUE, 5'000'000'000ULL) == VK_SUCCESS);
    vkDestroyFence(device, fence, nullptr);
    vkDestroyCommandPool(device, pool, nullptr);
    return ok;
}

bool ReadBackCenterPixelBgra(VkPhysicalDevice phys, VkDevice device, uint32_t qfam, VkQueue queue,
                             VkImage eye_img, uint32_t px, uint32_t py, uint8_t out_bgra[4]) {
    VkBufferCreateInfo bci{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    bci.size = 16;
    bci.usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    VkBuffer buf = VK_NULL_HANDLE;
    if (vkCreateBuffer(device, &bci, nullptr, &buf) != VK_SUCCESS) return false;
    VkMemoryRequirements req{};
    vkGetBufferMemoryRequirements(device, buf, &req);
    const uint32_t mem_idx = FindMemoryType(phys, req.memoryTypeBits,
        VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    if (mem_idx == UINT32_MAX) { vkDestroyBuffer(device, buf, nullptr); return false; }
    VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    mai.allocationSize = req.size;
    mai.memoryTypeIndex = mem_idx;
    VkDeviceMemory mem = VK_NULL_HANDLE;
    if (vkAllocateMemory(device, &mai, nullptr, &mem) != VK_SUCCESS ||
        vkBindBufferMemory(device, buf, mem, 0) != VK_SUCCESS) {
        vkDestroyBuffer(device, buf, nullptr);
        if (mem != VK_NULL_HANDLE) vkFreeMemory(device, mem, nullptr);
        return false;
    }
    const bool ok = SubmitOneShot(device, qfam, queue, [&](VkCommandBuffer cmd) {
        VkImageMemoryBarrier to_src{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        to_src.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        to_src.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
        to_src.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        to_src.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        to_src.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_src.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_src.image = eye_img;
        to_src.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                             VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &to_src);
        VkBufferImageCopy region{};
        region.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
        region.imageOffset = {static_cast<int32_t>(px), static_cast<int32_t>(py), 0};
        region.imageExtent = {1, 1, 1};
        vkCmdCopyImageToBuffer(cmd, eye_img, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, buf, 1, &region);
        VkImageMemoryBarrier to_att = to_src;
        to_att.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
        to_att.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        to_att.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        to_att.newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
                             VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0, nullptr, 0, nullptr, 1, &to_att);
    });
    if (ok) {
        void* mapped = nullptr;
        if (vkMapMemory(device, mem, 0, 4, 0, &mapped) == VK_SUCCESS && mapped) {
            std::memcpy(out_bgra, mapped, 4);
            vkUnmapMemory(device, mem);
        }
    }
    vkDestroyBuffer(device, buf, nullptr);
    vkFreeMemory(device, mem, nullptr);
    return ok;
}

bool TestHybridDirectYcbcrAndStereoReadback(VkInstance instance, VkPhysicalDevice phys, VkDevice device,
                                            uint32_t qfam, VkQueue queue, bool has_ycbcr, bool has_foreign) {
    std::fprintf(stderr, "\n=== Case 4: Hybrid Direct 1-pass YCbCr->Eye + Stereo Readback + Live Resize ===\n");
    // Use a padded surface (1024x512) with smaller active crop (896x448): left active half = bright green,
    // right active half = bright red, inactive padding = bright blue (verifies crop UV math).
    constexpr uint32_t kSurfW = 1024u;
    constexpr uint32_t kSurfH = 512u;
    constexpr uint32_t kActW = 896u;
    constexpr uint32_t kActH = 448u;
    constexpr uint32_t kEyeSz = 512u;

    VkFormatProperties nv12_fp{};
    VkFormatProperties p010_fp{};
    if (has_ycbcr) {
        vkGetPhysicalDeviceFormatProperties(phys, VK_FORMAT_G8_B8R8_2PLANE_420_UNORM, &nv12_fp);
        vkGetPhysicalDeviceFormatProperties(phys, VK_FORMAT_G10X6_B10X6R10X6_2PLANE_420_UNORM_3PACK16, &p010_fp);
    }
    const bool use_p010 = has_ycbcr && ((p010_fp.linearTilingFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT) != 0);
    const bool use_nv12 = !use_p010 && has_ycbcr && ((nv12_fp.linearTilingFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT) != 0);
    const VkFormat src_fmt = use_p010
        ? VK_FORMAT_G10X6_B10X6R10X6_2PLANE_420_UNORM_3PACK16
        : (use_nv12 ? VK_FORMAT_G8_B8R8_2PLANE_420_UNORM : VK_FORMAT_R8G8B8A8_UNORM);
    const bool use_ycbcr = use_p010 || use_nv12;
    std::fprintf(stderr, "  Hybrid direct surface format: %s (has_foreign=%d)\n",
                 use_p010 ? "P010 (10-bit 2-plane YCbCr)" : (use_nv12 ? "NV12 (8-bit 2-plane YCbCr)" : "RGBA8 fallback"),
                 has_foreign ? 1 : 0);

    VkSamplerYcbcrConversion ycbcr_conv = VK_NULL_HANDLE;
    VkSampler immutable_sampler = VK_NULL_HANDLE;
    if (use_ycbcr) {
        const VkFormatFeatureFlags feats = use_p010 ? p010_fp.linearTilingFeatures : nv12_fp.linearTilingFeatures;
        const VkFilter flt = (feats & VK_FORMAT_FEATURE_SAMPLED_IMAGE_YCBCR_CONVERSION_LINEAR_FILTER_BIT)
            ? VK_FILTER_LINEAR : VK_FILTER_NEAREST;
        VkSamplerYcbcrConversionCreateInfo yci{VK_STRUCTURE_TYPE_SAMPLER_YCBCR_CONVERSION_CREATE_INFO};
        yci.format = src_fmt;
        yci.ycbcrModel = VK_SAMPLER_YCBCR_MODEL_CONVERSION_YCBCR_709;
        yci.ycbcrRange = VK_SAMPLER_YCBCR_RANGE_ITU_FULL;
        yci.xChromaOffset = VK_CHROMA_LOCATION_COSITED_EVEN;
        yci.yChromaOffset = VK_CHROMA_LOCATION_COSITED_EVEN;
        yci.chromaFilter = flt;
        if (vkCreateSamplerYcbcrConversion(device, &yci, nullptr, &ycbcr_conv) != VK_SUCCESS) {
            std::fprintf(stderr, "FAIL: vkCreateSamplerYcbcrConversion\n");
            return false;
        }
        VkSamplerYcbcrConversionInfo ci{VK_STRUCTURE_TYPE_SAMPLER_YCBCR_CONVERSION_INFO};
        ci.conversion = ycbcr_conv;
        VkSamplerCreateInfo sci{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
        sci.pNext = &ci;
        sci.magFilter = flt;
        sci.minFilter = flt;
        sci.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
        sci.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        sci.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        sci.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        if (vkCreateSampler(device, &sci, nullptr, &immutable_sampler) != VK_SUCCESS) {
            vkDestroySamplerYcbcrConversion(device, ycbcr_conv, nullptr);
            return false;
        }
    } else {
        VkSamplerCreateInfo sci{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
        sci.magFilter = VK_FILTER_LINEAR;
        sci.minFilter = VK_FILTER_LINEAR;
        sci.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
        sci.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        sci.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        sci.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        if (vkCreateSampler(device, &sci, nullptr, &immutable_sampler) != VK_SUCCESS) return false;
    }

    VkImageCreateInfo sici{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    sici.imageType = VK_IMAGE_TYPE_2D;
    sici.format = src_fmt;
    sici.extent = {kSurfW, kSurfH, 1};
    sici.mipLevels = 1;
    sici.arrayLayers = 1;
    sici.samples = VK_SAMPLE_COUNT_1_BIT;
    sici.tiling = VK_IMAGE_TILING_LINEAR;
    sici.usage = VK_IMAGE_USAGE_SAMPLED_BIT;
    sici.initialLayout = VK_IMAGE_LAYOUT_PREINITIALIZED;
    VkImage surf_img = VK_NULL_HANDLE;
    if (vkCreateImage(device, &sici, nullptr, &surf_img) != VK_SUCCESS) {
        std::fprintf(stderr, "FAIL: vkCreateImage(hybrid direct surface)\n");
        vkDestroySampler(device, immutable_sampler, nullptr);
        if (ycbcr_conv != VK_NULL_HANDLE) vkDestroySamplerYcbcrConversion(device, ycbcr_conv, nullptr);
        return false;
    }
    VkMemoryRequirements sreq{};
    vkGetImageMemoryRequirements(device, surf_img, &sreq);
    const uint32_t smem_idx = FindMemoryType(phys, sreq.memoryTypeBits,
        VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    VkMemoryAllocateInfo smai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    smai.allocationSize = sreq.size;
    smai.memoryTypeIndex = smem_idx;
    VkDeviceMemory surf_mem = VK_NULL_HANDLE;
    if (smem_idx == UINT32_MAX || vkAllocateMemory(device, &smai, nullptr, &surf_mem) != VK_SUCCESS ||
        vkBindImageMemory(device, surf_img, surf_mem, 0) != VK_SUCCESS) {
        std::fprintf(stderr, "FAIL: alloc/bind hybrid direct surface\n");
        vkDestroyImage(device, surf_img, nullptr);
        if (surf_mem != VK_NULL_HANDLE) vkFreeMemory(device, surf_mem, nullptr);
        vkDestroySampler(device, immutable_sampler, nullptr);
        if (ycbcr_conv != VK_NULL_HANDLE) vkDestroySamplerYcbcrConversion(device, ycbcr_conv, nullptr);
        return false;
    }

    // Fill synthetic stereo test frame (Left active = green, Right active = red, inactive padding = blue).
    void* smapped = nullptr;
    vkMapMemory(device, surf_mem, 0, sreq.size, 0, &smapped);
    auto* base = static_cast<uint8_t*>(smapped);
    auto rgb_for = [&](uint32_t x, uint32_t y, float& r, float& g, float& b) {
        if (x >= kActW || y >= kActH) { r = 0.0f; g = 0.0f; b = 1.0f; return; }
        if (x < kActW / 2u) { r = 0.0f; g = 1.0f; b = 0.0f; }
        else { r = 1.0f; g = 0.0f; b = 0.0f; }
    };
    if (use_ycbcr) {
        VkImageSubresource sub0{VK_IMAGE_ASPECT_PLANE_0_BIT, 0, 0};
        VkImageSubresource sub1{VK_IMAGE_ASPECT_PLANE_1_BIT, 0, 0};
        VkSubresourceLayout lay0{}, lay1{};
        vkGetImageSubresourceLayout(device, surf_img, &sub0, &lay0);
        vkGetImageSubresourceLayout(device, surf_img, &sub1, &lay1);
        for (uint32_t y = 0; y < kSurfH; ++y) {
            for (uint32_t x = 0; x < kSurfW; ++x) {
                float r, g, b;
                rgb_for(x, y, r, g, b);
                const float yf = std::clamp(0.2126f * r + 0.7152f * g + 0.0722f * b, 0.0f, 1.0f);
                if (use_p010) {
                    const uint16_t y16 = static_cast<uint16_t>(std::lround(yf * 1023.0f)) << 6;
                    *reinterpret_cast<uint16_t*>(base + lay0.offset + y * lay0.rowPitch + x * 2) = y16;
                } else {
                    base[lay0.offset + y * lay0.rowPitch + x] = static_cast<uint8_t>(std::lround(yf * 255.0f));
                }
            }
        }
        for (uint32_t cy = 0; cy < kSurfH / 2u; ++cy) {
            for (uint32_t cx = 0; cx < kSurfW / 2u; ++cx) {
                float r, g, b;
                rgb_for(cx * 2u, cy * 2u, r, g, b);
                const float cbf = std::clamp(-0.114572f * r - 0.385428f * g + 0.5f * b + 0.5f, 0.0f, 1.0f);
                const float crf = std::clamp(0.5f * r - 0.454153f * g - 0.045847f * b + 0.5f, 0.0f, 1.0f);
                if (use_p010) {
                    auto* dst = reinterpret_cast<uint16_t*>(base + lay1.offset + cy * lay1.rowPitch + cx * 4);
                    dst[0] = static_cast<uint16_t>(std::lround(cbf * 1023.0f)) << 6;
                    dst[1] = static_cast<uint16_t>(std::lround(crf * 1023.0f)) << 6;
                } else {
                    uint8_t* dst = base + lay1.offset + cy * lay1.rowPitch + cx * 2;
                    dst[0] = static_cast<uint8_t>(std::lround(cbf * 255.0f));
                    dst[1] = static_cast<uint8_t>(std::lround(crf * 255.0f));
                }
            }
        }
    } else {
        VkImageSubresource sub{VK_IMAGE_ASPECT_COLOR_BIT, 0, 0};
        VkSubresourceLayout lay{};
        vkGetImageSubresourceLayout(device, surf_img, &sub, &lay);
        for (uint32_t y = 0; y < kSurfH; ++y) {
            for (uint32_t x = 0; x < kSurfW; ++x) {
                float r, g, b;
                rgb_for(x, y, r, g, b);
                uint8_t* dst = base + lay.offset + y * lay.rowPitch + x * 4;
                dst[0] = static_cast<uint8_t>(r * 255.0f);
                dst[1] = static_cast<uint8_t>(g * 255.0f);
                dst[2] = static_cast<uint8_t>(b * 255.0f);
                dst[3] = 255u;
            }
        }
    }
    vkUnmapMemory(device, surf_mem);

    // Step 1: transition PREINITIALIZED -> GENERAL on qfam (non-QFOT so validation commits
    // the layout on all planes), then Step 2: release GENERAL -> GENERAL to FOREIGN_EXT.
    SubmitOneShot(device, qfam, queue, [&](VkCommandBuffer cmd) {
        VkImageMemoryBarrier lb{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        lb.srcAccessMask = VK_ACCESS_HOST_WRITE_BIT;
        lb.dstAccessMask = has_foreign ? 0 : VK_ACCESS_SHADER_READ_BIT;
        lb.oldLayout = VK_IMAGE_LAYOUT_PREINITIALIZED;
        lb.newLayout = VK_IMAGE_LAYOUT_GENERAL;
        lb.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        lb.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        lb.image = surf_img;
        lb.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_HOST_BIT,
                             has_foreign ? VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT : VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &lb);
        if (has_foreign) {
            VkImageMemoryBarrier rb = lb;
            rb.srcAccessMask = 0;
            rb.dstAccessMask = 0;
            rb.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
            rb.newLayout = VK_IMAGE_LAYOUT_GENERAL;
            rb.srcQueueFamilyIndex = qfam;
            rb.dstQueueFamilyIndex = VK_QUEUE_FAMILY_FOREIGN_EXT;
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                                 VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
                                 0, 0, nullptr, 0, nullptr, 1, &rb);
        }
    });

    VkSamplerYcbcrConversionInfo view_yci{VK_STRUCTURE_TYPE_SAMPLER_YCBCR_CONVERSION_INFO};
    view_yci.conversion = ycbcr_conv;
    VkImageViewCreateInfo ivci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
    ivci.pNext = use_ycbcr ? &view_yci : nullptr;
    ivci.image = surf_img;
    ivci.viewType = VK_IMAGE_VIEW_TYPE_2D;
    ivci.format = src_fmt;
    ivci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    VkImageView surf_view = VK_NULL_HANDLE;
    if (vkCreateImageView(device, &ivci, nullptr, &surf_view) != VK_SUCCESS) {
        std::fprintf(stderr, "FAIL: vkCreateImageView(hybrid direct)\n");
        return false;
    }

    pyrolinkvr::Presenter presenter;
    presenter.set_layout(pyrolinkvr::Presenter::Layout::Foveated);
    presenter.set_chroma444(false);
    presenter.set_ycocg(false);
    presenter.set_frame_period_ms(1000.0f / 90.0f);
    presenter.SetLumaSharpen(true);
    presenter.set_foveation_fdm(false);
    presenter.set_direct_fdm(false);
    presenter.set_optical_flow_enabled(false);
    presenter.set_foveated_extents(kActW / 2u, kActH, 256, 256);
    std::string err;
    if (!presenter.Init(instance, phys, device, qfam, queue,
                        VK_FORMAT_B8G8R8A8_SRGB, 2048, 1024, /*fragment_path=*/false, err)) {
        std::fprintf(stderr, "FAIL: Presenter::Init (Case 4): %s\n", err.c_str());
        return false;
    }
    if (!presenter.ConfigureHybridPeriphStereoView(kActW, kActH) ||
        !presenter.ConfigureDirectAhbPipeline(0x12345678ULL, immutable_sampler)) {
        std::fprintf(stderr, "FAIL: ConfigureHybridPeriphStereoView / ConfigureDirectAhbPipeline\n");
        presenter.Shutdown();
        return false;
    }

    TestImage eye0{}, eye1{}, focus_img{};
    if (!CreateTestImage(phys, device, kEyeSz, kEyeSz, VK_FORMAT_B8G8R8A8_SRGB, eye0) ||
        !CreateTestImage(phys, device, kEyeSz, kEyeSz, VK_FORMAT_B8G8R8A8_SRGB, eye1) ||
        !CreateTestImage(phys, device, 256, 256, VK_FORMAT_B8G8R8A8_SRGB, focus_img)) {
        std::fprintf(stderr, "FAIL: CreateTestImage (Case 4)\n");
        presenter.Shutdown();
        return false;
    }

    VkCommandBuffer dec_cmd = VK_NULL_HANDLE;
    if (presenter.BeginDecodeRecording(0, dec_cmd, 0, false)) {
        presenter.RecordBeforeDecode(dec_cmd, 2, 2);
        presenter.RecordAfterDecode(dec_cmd, 2, 2);
        presenter.SubmitDecodeRecording();
        presenter.WaitForDecodePending();
    }

    presenter.BindDirectAhbSlot(0, surf_view, kActW, kActH, kSurfW, kSurfH,
                                has_foreign ? surf_img : VK_NULL_HANDLE,
                                /*use_general_layout=*/true);
    const float rects[2][4] = {{0.4f, 0.4f, 0.2f, 0.2f}, {0.4f, 0.4f, 0.2f, 0.2f}};
    presenter.SetActiveFrame(0, rects, false);
    if (VkCommandBuffer cmd = presenter.Begin()) {
        presenter.RecordEye(cmd, eye0.image, kEyeSz, kEyeSz, 0, VK_NULL_HANDLE, /*periph_only=*/true, kEyeSz, kEyeSz);
        presenter.RecordEye(cmd, eye1.image, kEyeSz, kEyeSz, 1, VK_NULL_HANDLE, /*periph_only=*/true, kEyeSz, kEyeSz);
        presenter.RecordFocusEye(cmd, focus_img.image, 256, 256, 256, 256, 0);
        presenter.RecordFocusEye(cmd, focus_img.image, 256, 256, 256, 256, 1);
        presenter.SubmitAndWait();
        presenter.WaitForPending();
    }

    uint8_t px0[4]{}, px1[4]{}, px1_edge[4]{};
    const bool rb_ok =
        ReadBackCenterPixelBgra(phys, device, qfam, queue, eye0.image, kEyeSz / 2, kEyeSz / 2, px0) &&
        ReadBackCenterPixelBgra(phys, device, qfam, queue, eye1.image, kEyeSz / 2, kEyeSz / 2, px1) &&
        ReadBackCenterPixelBgra(phys, device, qfam, queue, eye1.image, kEyeSz - 4, kEyeSz - 4, px1_edge);
    std::fprintf(stderr, "  Readback BGRA: Eye0=(%u,%u,%u) Eye1=(%u,%u,%u) Eye1Edge=(%u,%u,%u)\n",
                 px0[0], px0[1], px0[2], px1[0], px1[1], px1[2], px1_edge[0], px1_edge[1], px1_edge[2]);
    const bool colors_ok = rb_ok &&
        (px0[1] >= 180 && px0[2] <= 40 && px0[0] <= 40) &&
        (px1[2] >= 180 && px1[1] <= 40 && px1[0] <= 40) &&
        (px1_edge[2] >= 180 && px1_edge[0] <= 40);
    if (!colors_ok) {
        std::fprintf(stderr, "FAIL: Stereo YCbCr/crop readback mismatch!\n");
    }

    // Exercise live Hybrid peripheral resize + teardown back to pure PyroWave.
    const bool resize_ok = presenter.ConfigureHybridPeriphStereoView(768, 384) &&
                           presenter.DisableHybridPeriphStereoView();
    presenter.Shutdown();
    DestroyTestImage(device, eye0);
    DestroyTestImage(device, eye1);
    DestroyTestImage(device, focus_img);
    vkDestroyImageView(device, surf_view, nullptr);
    vkDestroyImage(device, surf_img, nullptr);
    vkFreeMemory(device, surf_mem, nullptr);
    vkDestroySampler(device, immutable_sampler, nullptr);
    if (ycbcr_conv != VK_NULL_HANDLE) vkDestroySamplerYcbcrConversion(device, ycbcr_conv, nullptr);
    if (colors_ok && resize_ok) std::fprintf(stderr, "Case 4 PASSED.\n");
    return colors_ok && resize_ok;
}

bool TestV4l2NoHardwareFallback(VkInstance instance, VkPhysicalDevice phys, VkDevice device,
                                uint32_t qfam, VkQueue queue) {
    std::fprintf(stderr, "\n=== Case 5: V4l2HevcDecoderBackend safe fallback when /dev/video* absent ===\n");
    const bool hw_avail = pyrolinkvr::V4l2HevcDecoderBackend::IsHardwareAvailable();
    std::fprintf(stderr, "  V4l2HevcDecoderBackend::IsHardwareAvailable() = %d\n", hw_avail ? 1 : 0);

    pyrolinkvr::Presenter presenter;
    pyrolinkvr::V4l2HevcDecoderBackend v4l2;
    pyrolinkvr::VideoDecoderDeviceContext ctx{};
    ctx.instance = instance;
    ctx.physical = phys;
    ctx.device = device;
    ctx.queue = queue;
    ctx.queue_family = qfam;
    ctx.presenter = &presenter;
    ctx.supports_dmabuf_ycbcr = false;
    ctx.supports_foreign_queue = false;

    std::string err;
    if (v4l2.InitDevice(ctx, err) || err.empty()) {
        std::fprintf(stderr, "FAIL: expected InitDevice to fail cleanly without DMA-BUF extensions\n");
        return false;
    }
    v4l2.NotifyInterFrameLoss();
    int push_err = 0;
    const uint8_t dummy[8] = {0, 0, 0, 1, 0x40, 0x01, 0, 0};
    if (v4l2.PushViewBitstream(0, dummy, sizeof(dummy), {}, push_err) || push_err == 0) {
        std::fprintf(stderr, "FAIL: expected PushViewBitstream to reject uninitialized V4L2 backend\n");
        return false;
    }
    v4l2.DestroyViewDecoder(0);
    if (v4l2.HasAnyDecoder()) {
        std::fprintf(stderr, "FAIL: HasAnyDecoder should be false after teardown\n");
        return false;
    }
    std::fprintf(stderr, "Case 5 PASSED.\n");
    return true;
}

bool TestSteamOsScanGuardUnixSocket() {
    std::fprintf(stderr, "\n=== Case 6: SteamOsScanGuard real AF_UNIX socket + route-aware phy80211 filter ===\n");
    namespace fs = std::filesystem;
    const fs::path tmp_root = fs::temp_directory_path() /
        ("pyrolink_scanguard_test_" + std::to_string(static_cast<unsigned long>(::getpid())));
    std::error_code ec;
    fs::remove_all(tmp_root, ec);
    const fs::path phy0 = tmp_root / "phy0";
    const fs::path sys_net = tmp_root / "sys_net";
    fs::create_directories(phy0, ec);
    fs::create_directories(sys_net / "wlan0", ec);
    fs::create_directories(sys_net / "wlanap", ec);
    fs::create_directories(sys_net / "eth0", ec);
    fs::create_symlink(phy0, sys_net / "wlan0" / "phy80211", ec);
    fs::create_symlink(phy0, sys_net / "wlanap" / "phy80211", ec);

    const std::string sock_path = (tmp_root / "softap.sock").string();
    const int srv = ::socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (srv < 0) { fs::remove_all(tmp_root, ec); return false; }
    sockaddr_un addr{};
    addr.sun_family = AF_UNIX;
    std::strncpy(addr.sun_path, sock_path.c_str(), sizeof(addr.sun_path) - 1);
    if (::bind(srv, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) != 0 || ::listen(srv, 4) != 0) {
        ::close(srv);
        fs::remove_all(tmp_root, ec);
        return false;
    }

    std::string received;
    std::atomic<bool> saw_eof{false};
    std::thread server_thread([&]() {
        const int cli = ::accept(srv, nullptr, nullptr);
        if (cli < 0) return;
        char buf[256];
        while (true) {
            const ssize_t n = ::recv(cli, buf, sizeof(buf), 0);
            if (n > 0) received.append(buf, static_cast<size_t>(n));
            else { saw_eof.store(true); break; }
        }
        ::close(cli);
    });

    bool ok = true;
    {
        pyrolinkvr::SteamOsScanGuard guard;
        // Non-wireless route (127.0.0.1 -> lo has no phy80211) must skip lock completely.
        guard.AcquireWithOverrides(sock_path, sys_net.string(), "127.0.0.1");
        if (guard.IsActive()) {
            std::fprintf(stderr, "FAIL: guard should not lock on non-wireless loopback route\n");
            ok = false;
        }
        // Wireless acquisition locks sorted sibling phy80211 interfaces (wlan0 + wlanap, not eth0).
        guard.AcquireWithOverrides(sock_path, sys_net.string(), "");
        if (!guard.IsActive()) {
            std::fprintf(stderr, "FAIL: guard failed to acquire mock softapmanager socket\n");
            ok = false;
        }
        guard.Release();
        if (guard.IsActive()) {
            std::fprintf(stderr, "FAIL: guard still active after Release()\n");
            ok = false;
        }
    }
    server_thread.join();
    ::close(srv);
    fs::remove_all(tmp_root, ec);

    const std::string expected = "streamon\twlan0\nstreamon\twlanap\n";
    if (received != expected || !saw_eof.load()) {
        std::fprintf(stderr, "FAIL: scan-guard payload mismatch: got='%s' eof=%d\n",
                     received.c_str(), saw_eof.load() ? 1 : 0);
        ok = false;
    }
    if (ok) std::fprintf(stderr, "Case 6 PASSED.\n");
    return ok;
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

    VkPhysicalDeviceVulkan11Features supported_vk11{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_1_FEATURES};
    VkPhysicalDeviceFeatures2 supported_f2{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2};
    supported_f2.pNext = &supported_vk11;
    vkGetPhysicalDeviceFeatures2(phys, &supported_f2);
    const bool has_ycbcr = (supported_vk11.samplerYcbcrConversion == VK_TRUE);
    const bool has_foreign = HasExt(avail_exts, VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME);

    std::vector<const char*> dev_exts;
    const bool has_sync2 = HasExt(avail_exts, VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME);
    if (has_sync2) dev_exts.push_back(VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME);
    if (HasExt(avail_exts, VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME)) {
        dev_exts.push_back(VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME);
    }
    if (has_foreign) {
        dev_exts.push_back(VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME);
    }

    VkPhysicalDeviceVulkan11Features vk11_enable{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_1_FEATURES};
    vk11_enable.samplerYcbcrConversion = has_ycbcr ? VK_TRUE : VK_FALSE;

    VkPhysicalDeviceTimelineSemaphoreFeatures timeline_feat{
        VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES};
    timeline_feat.timelineSemaphore = VK_TRUE;
    timeline_feat.pNext = &vk11_enable;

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
    const bool ok4 = TestHybridDirectYcbcrAndStereoReadback(instance, phys, device, qfam, queue, has_ycbcr, has_foreign);
    const bool ok5 = TestV4l2NoHardwareFallback(instance, phys, device, qfam, queue);
    const bool ok6 = TestSteamOsScanGuardUnixSocket();

    vkDestroyDevice(device, nullptr);
    auto pfnDestroy = reinterpret_cast<PFN_vkDestroyDebugUtilsMessengerEXT>(
        vkGetInstanceProcAddr(instance, "vkDestroyDebugUtilsMessengerEXT"));
    if (pfnDestroy && messenger) pfnDestroy(instance, messenger, nullptr);
    vkDestroyInstance(instance, nullptr);

    const int passed = (ok1 ? 1 : 0) + (ok2 ? 1 : 0) + (ok3 ? 1 : 0) +
                       (ok4 ? 1 : 0) + (ok5 ? 1 : 0) + (ok6 ? 1 : 0);
    std::fprintf(stderr, "\n=== STEAM FRAME VULKAN VALIDATION SUMMARY: cases=%d/%d errors=%d warnings=%d ===\n",
                 passed, 6, g_validation_errors, g_validation_warnings);
    return (passed == 6 && g_validation_errors == 0) ? 0 : 1;
}
