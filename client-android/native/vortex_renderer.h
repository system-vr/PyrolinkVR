#pragma once
// Self-contained stereoscopic 3D cyber-vortex bridge renderer for OpenXR connection/wait gaps.
// Initialized as soon as xr_.InitSession() succeeds so the headset shows a responsive,
// head-tracked 3D warp tunnel during SteamVR/PC handshake and until the first decoded stream
// frame arrives.

#include <vulkan/vulkan.h>

#include <cstdint>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

namespace pyrolinkvr {

class VortexRenderer {
public:
    static constexpr uint32_t kPanelWidth = 2560;
    static constexpr uint32_t kPanelHeight = 1600;
    static constexpr uint32_t kLobbyMaxOffscreenDim = 720;
    static constexpr uint32_t kMaxOffscreenDim = 1440;

    struct PushConstants {
        float basis_c[4];     // xyz = center ray in tunnel space, w = time_sec
        float basis_rx[4];    // xyz = right half-span,          w = intensity
        float basis_ry[4];    // xyz = down half-span,           w = unused
        float eye_offset[4];  // xyz = eye position offset in tunnel space
    };

    struct OverlayQuad {
        float c00[4];
        float c10[4];
        float c01[4];
        float c11[4];
        float color[4];
        float style[4]; // x: 0 = UI panel, 1 = laser beam, 2 = reticle dot
    };

    VortexRenderer() = default;
    ~VortexRenderer() { Shutdown(); }

    VortexRenderer(const VortexRenderer&) = delete;
    VortexRenderer& operator=(const VortexRenderer&) = delete;

    bool Init(VkPhysicalDevice physical, VkDevice device, uint32_t queue_family,
              VkQueue queue, VkFormat swapchain_format, bool use_foveation_fdm, std::string& error);
    void WaitIdle();
    void Shutdown(bool device_wide_idle = true);
    void SetQueueMutex(std::mutex* m) { queue_mutex_ = m; }

    bool is_ready() const { return ready_; }
    bool has_panel_uploaded() const { return panel_uploaded_ || panel_staging_valid_; }
    bool panel_quad_dirty() const { return panel_quad_dirty_; }

    // Stages an updated RGBA8 (sRGB) bitmap for the floating VR setup panel; thread-safe.
    void UpdatePanelPixels(const uint8_t* rgba, size_t byte_len);

    // When defer_panel_image_upload is true (native OpenXR RGBA8_SRGB TRANSFER_DST quad layer
    // active), panel updates stage into host-coherent VRAM and bypass panel_image_ + 11 mipmap
    // blits so RecordQuadPanel() can DMA-copy directly from panel_staging_ into the quad image.
    bool BeginFrame(bool defer_panel_image_upload = false);
    bool RecordEye(uint32_t eye, VkImage eye_image, uint32_t width, uint32_t height,
                   VkImage fdm_image, const PushConstants& push,
                   const OverlayQuad* overlays = nullptr, uint32_t overlay_count = 0,
                   bool black_void = false, uint32_t max_offscreen_dim = kMaxOffscreenDim);
    // Populates an OpenXR XrCompositionLayerQuad swapchain image (COLOR_ATTACHMENT_OPTIMAL)
    // with the latest 2560x1600 lobby panel texture (bit-exact transfer copy when formats match).
    bool RecordQuadPanel(VkImage quad_image, uint32_t width, uint32_t height, bool use_transfer_dst);
    // Populates a 64x64 OpenXR reticle quad swapchain image (cyan hover or magenta pressed).
    bool RecordReticleQuad(VkImage quad_image, uint32_t width, uint32_t height, bool pressed);
    bool EndAndSubmit();
    void Cancel();

private:
    struct EyeTarget {
        VkImageView view = VK_NULL_HANDLE;
        VkImageView fdm_view = VK_NULL_HANDLE;
        VkFramebuffer framebuffer = VK_NULL_HANDLE;
    };

    struct OffscreenTarget {
        uint32_t width = 0;
        uint32_t height = 0;
        VkImage image = VK_NULL_HANDLE;
        VkDeviceMemory memory = VK_NULL_HANDLE;
        VkImageView view = VK_NULL_HANDLE;
        VkFramebuffer framebuffer = VK_NULL_HANDLE;
        VkDescriptorSet descriptor_set = VK_NULL_HANDLE;
    };

    bool CreateRenderPasses(std::string& error);
    bool CreatePipelines(std::string& error);
    bool CreatePanelResources(std::string& error);
    void DestroyOffscreenTarget(OffscreenTarget& t);
    bool EnsureOffscreenTarget(int slot, uint32_t eye, uint32_t eye_w, uint32_t eye_h, uint32_t max_dim_cap);

    static constexpr int kSlots = 2;

    VkPhysicalDevice physical_ = VK_NULL_HANDLE;
    VkDevice device_ = VK_NULL_HANDLE;
    uint32_t queue_family_ = 0;
    VkQueue queue_ = VK_NULL_HANDLE;
    std::mutex* queue_mutex_ = nullptr;
    VkFormat format_ = VK_FORMAT_R8G8B8A8_SRGB;
    bool use_foveation_fdm_ = false;

    VkRenderPass offscreen_render_pass_ = VK_NULL_HANDLE;
    VkRenderPass render_pass_ = VK_NULL_HANDLE;
    VkRenderPass quad_render_pass_ = VK_NULL_HANDLE;
    VkPipelineLayout pipeline_layout_ = VK_NULL_HANDLE;
    VkPipeline pipeline_ = VK_NULL_HANDLE;

    VkSampler sampler_ = VK_NULL_HANDLE;
    VkDescriptorSetLayout descriptor_layout_ = VK_NULL_HANDLE;
    VkDescriptorPool descriptor_pool_ = VK_NULL_HANDLE;
    VkPipelineLayout copy_pipeline_layout_ = VK_NULL_HANDLE;
    VkPipeline copy_pipeline_ = VK_NULL_HANDLE;
    VkPipeline quad_copy_pipeline_ = VK_NULL_HANDLE;
    VkPipelineLayout ui_pipeline_layout_ = VK_NULL_HANDLE;
    VkPipeline ui_pipeline_ = VK_NULL_HANDLE;
    VkPipeline quad_ui_pipeline_ = VK_NULL_HANDLE;

    VkImage panel_image_ = VK_NULL_HANDLE;
    VkDeviceMemory panel_memory_ = VK_NULL_HANDLE;
    VkImageView panel_view_ = VK_NULL_HANDLE;
    VkSampler panel_sampler_ = VK_NULL_HANDLE;
    uint32_t panel_mip_levels_ = 1;
    VkBuffer panel_staging_ = VK_NULL_HANDLE;
    VkDeviceMemory panel_staging_mem_ = VK_NULL_HANDLE;
    void* panel_staging_mapped_ = nullptr;
    VkDescriptorSet panel_descriptor_set_ = VK_NULL_HANDLE;
    VkImageLayout panel_layout_ = VK_IMAGE_LAYOUT_UNDEFINED;
    bool panel_uploaded_ = false;
    bool panel_staging_valid_ = false;
    bool panel_image_stale_ = false;
    std::mutex panel_mutex_;
    std::vector<uint8_t> panel_cpu_;
    bool panel_dirty_ = false;
    bool panel_quad_dirty_ = false;

    VkCommandPool cmd_pool_ = VK_NULL_HANDLE;
    VkCommandBuffer cmd_buffers_[kSlots]{};
    VkFence fences_[kSlots]{};
    bool in_flight_[kSlots]{};
    OffscreenTarget offscreen_[kSlots][2]{};
    uint32_t logged_offscreen_w_ = 0;
    uint32_t logged_offscreen_h_ = 0;
    int slot_ = 0;
    bool recording_ = false;
    bool ready_ = false;

    std::unordered_map<VkImage, EyeTarget> targets_;
    std::unordered_map<VkImage, EyeTarget> quad_targets_;
};

} // namespace pyrolinkvr
