// GPU present path for the PyrolinkVR client.
//
// Decodes Pyrowave straight into double-buffered R8/RG8 planes on the GPU and renders them to
// each eye through a fullscreen pass that performs YCbCr->RGB. Decode commands are recorded by
// a dedicated worker thread into its own command pool/fence and synchronized cleanly against the
// render thread's quad-buffered draw ring via a short queue mutex and monotonic draw-sequence
// timeline tracking, keeping decode work off the post-wakeup OpenXR presentation path.
#pragma once

#include <vulkan/vulkan.h>

#include "pyrowave.h"
#include "decode/decode_timing.h"
#include "../../codec/hwcodec/foveation_warp_math.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <map>
#include <mutex>
#include <string>

namespace pyrolinkvr {

class Presenter {
public:
    static constexpr int kPlaneSlots = 4;

    // swapchain_format is the format the OpenXR runtime offered and the eye swapchains
    // were created with; the render pass and pipeline are built for it. canvas_width /
    // canvas_height are the decoded frame size (from the handshake). fragment_path must
    // be pyrowave_decoder_device_prefers_fragment_path() — it selects the plane layout the
    // decoder writes in, which is the one thing that must match the decoder exactly.
    bool Init(VkInstance instance, VkPhysicalDevice physical, VkDevice device,
              uint32_t queue_family, VkQueue queue, VkFormat swapchain_format,
              uint32_t canvas_width, uint32_t canvas_height, bool fragment_path,
              std::string& error);

    void Shutdown();
    // Destroys cached Layer-1 focus VkFramebuffers/VkImageViews before focus swapchains are recreated.
    void ClearFocusFramebuffers();

    // The decode targets, filled in for pyrowave_decoder_decode_gpu_buffer.
    pyrowave_gpu_buffers& buffers(int view = 0) { return view_buffers_[recording_plane_slot_][view]; }
    pyrowave_gpu_buffers& slot_buffers(int plane_slot, int view = 0) { return view_buffers_[plane_slot][view]; }

    // Records the plane transitions that must precede the decode.
    void RecordBeforeDecode(VkCommandBuffer cmd, int start_view = 0, int view_count = -1);
    // Records the plane transitions that let the fragment shader sample the result.
    void RecordAfterDecode(VkCommandBuffer cmd, int start_view = 0, int view_count = -1);

    // Uploads a CPU-mapped YUV 4:2:0 frame (NV12 semi-planar or I420 planar) decoded by
    // MediaCodec into view_planes_[plane_slot][view] via a persistent host-visible staging
    // buffer + vkCmdCopyBufferToImage. Expects planes in DecodeLayout and leaves them in DecodeLayout.
    bool UploadYuv420View(VkCommandBuffer cmd, int plane_slot, int view,
                          const uint8_t* y_ptr, int y_stride,
                          const uint8_t* uv_ptr, int uv_stride,
                          const uint8_t* v_ptr, int v_stride,
                          bool is_semi_planar, uint32_t src_w, uint32_t src_h);

    struct ViewStorageTargets {
        VkImageView y_view = VK_NULL_HANDLE;
        VkImageView u_view = VK_NULL_HANDLE;
        VkImageView v_view = VK_NULL_HANDLE;
        uint32_t width = 0;
        uint32_t height = 0;
        bool dual_chroma = false;
    };
    ViewStorageTargets GetViewStorageTargets(int plane_slot, int view) const {
        ViewStorageTargets out{};
        if (plane_slot < 0 || plane_slot >= kPlaneSlots || view < 0 || view >= view_count_) return out;
        out.y_view = view_planes_[plane_slot][view][0].view;
        out.u_view = view_planes_[plane_slot][view][1].view;
        out.v_view = view_planes_[plane_slot][view][2].view;
        out.width = view_planes_[plane_slot][view][0].width;
        out.height = view_planes_[plane_slot][view][0].height;
        out.dual_chroma = (out.v_view == VK_NULL_HANDLE && out.u_view != VK_NULL_HANDLE);
        return out;
    }

    // How the decoded canvas carries the two eyes.
    enum class Layout {
        // One image shown to both eyes: the desktop-mirror bring-up, and the fallback when
        // the streamer is not sending stereo.
        Mono = 0,
        // Left eye in the left half, right eye in the right half. What the SteamVR driver
        // publishes, and what makes the image have depth.
        SideBySide = 1,
        // Four views: peripheral left/right (0,1) + focus left/right (2,3).
        Foveated = 2,
    };

    void set_layout(Layout layout) { layout_ = layout; }
    void set_chroma444(bool chroma444) { chroma444_ = chroma444; }
    void set_focus_cdf97(bool cdf97) { focus_cdf97_ = cdf97; }
    void set_ycocg(bool ycocg) {
        ycocg_.store(ycocg, std::memory_order_release);
        focus_ycocg_.store(ycocg, std::memory_order_release);
    }
    void set_color_spaces(bool periph_ycocg, bool focus_ycocg) {
        ycocg_.store(periph_ycocg, std::memory_order_release);
        focus_ycocg_.store(focus_ycocg, std::memory_order_release);
    }
    bool ycocg() const { return ycocg_.load(std::memory_order_acquire); }
    bool focus_ycocg() const { return focus_ycocg_.load(std::memory_order_acquire); }
    bool SetYCoCgLive(bool ycocg) { return SetYCoCgLive(ycocg, ycocg); }
    bool SetYCoCgLive(bool periph_ycocg, bool focus_ycocg);
    void set_frame_period_ms(float period_ms) { if (period_ms > 1.0f && period_ms < 100.0f) frame_period_ms_ = period_ms; }
    void SetLumaSharpen(bool enabled) { luma_sharpen_.store(enabled, std::memory_order_relaxed); }
    bool luma_sharpen() const { return luma_sharpen_.load(std::memory_order_relaxed); }
    void set_foveation_fdm(bool enabled) { foveation_fdm_ = enabled; }
    void set_direct_fdm(bool enabled) { direct_fdm_ = enabled; }
    void set_optical_flow_enabled(bool enabled) { optical_flow_enabled_ = enabled; }
    Layout layout() const { return layout_; }
    void set_foveated_extents(uint32_t periph_w, uint32_t periph_h, uint32_t focus_w, uint32_t focus_h) {
        periph_w_ = periph_w; periph_h_ = periph_h; focus_w_ = focus_w; focus_h_ = focus_h;
    }
    void set_initial_hybrid_periph(bool enabled) { init_hybrid_periph_ = enabled; }
    uint32_t focus_w() const { return focus_w_; }
    uint32_t focus_h() const { return focus_h_; }
    const float* focus_region(uint32_t eye) const { return focus_regions_[eye & 1]; }
    bool ResizeFoveatedViews(int start_view, uint32_t width, uint32_t height, bool force_recreate = false);
    bool ConfigureSingleWarpedView(uint32_t stereo_width, uint32_t stereo_height);
    bool DisableSingleWarpedView();
    bool single_warped_stereo() const { return single_warped_stereo_; }
    bool ConfigureHybridPeriphStereoView(uint32_t stereo_width, uint32_t stereo_height);
    bool DisableHybridPeriphStereoView();
    bool hybrid_periph_stereo() const { return hybrid_periph_stereo_; }
    void SetActiveWarpParams(const SingleWarpParams& params) {
        active_warp_params_ = params;
        if (single_warped_stereo_) {
            const float fx = params.effective_fovea_x();
            const float fy = params.effective_fovea_y();
            focus_regions_[0][0] = std::clamp(params.left_ax, 0.0f, 1.0f - fx);
            focus_regions_[0][1] = std::clamp(params.left_ay, 0.0f, 1.0f - fy);
            focus_regions_[0][2] = fx;
            focus_regions_[0][3] = fy;
            focus_regions_[1][0] = std::clamp(params.right_ax, 0.0f, 1.0f - fx);
            focus_regions_[1][1] = std::clamp(params.right_ay, 0.0f, 1.0f - fy);
            focus_regions_[1][2] = fx;
            focus_regions_[1][3] = fy;
        }
    }
    // Direct 1-pass AHardwareBuffer -> Eye swapchain sampling (bypasses ahb_to_yuv.comp double conversion).
    bool ConfigureDirectAhbPipeline(uint64_t external_format, VkSampler immutable_ycbcr_sampler);
    void BindDirectAhbSlot(int plane_slot, VkImageView ahb_view,
                           uint32_t active_w, uint32_t active_h,
                           uint32_t ahb_w, uint32_t ahb_h,
                           VkImage foreign_image = VK_NULL_HANDLE,
                           bool use_general_layout = false);
    void ClearDirectAhbBindings();
    bool direct_ahb_active() const { return direct_ahb_pipeline_ != VK_NULL_HANDLE; }
    bool direct_ahb_focus_active() const { return direct_ahb_focus_pipeline_ != VK_NULL_HANDLE; }
    // Returns true and the exact 1:1 coded fovea pixel extent when single-stream warped direct AHB
    // should submit its foveal rect on OpenXR Layer 1 (dedicated supersample + sharpen focus layer).
    bool SingleWarpedFocusExtent(uint32_t& out_w, uint32_t& out_h) const;
    bool SingleWarpedPeriphExtent(uint32_t& out_w, uint32_t& out_h) const;
    void set_focus_region(uint32_t eye, float off_x, float off_y, float scale_x, float scale_y) {
        if (eye < 2) {
            focus_regions_[eye][0] = off_x;
            focus_regions_[eye][1] = off_y;
            focus_regions_[eye][2] = scale_x;
            focus_regions_[eye][3] = scale_y;
        }
    }
    void SetActiveFrame(int plane_slot, const float focus_rects[2][4] = nullptr, bool keep_prev_periph = false) {
        active_decode_slot_ = plane_slot;
        if (!keep_prev_periph) {
            active_periph_slot_ = plane_slot;
        }
        if (focus_rects) {
            for (int e = 0; e < 2; ++e) {
                for (int c = 0; c < 4; ++c) focus_regions_[e][c] = focus_rects[e][c];
            }
        }
    }
    int active_decode_slot() const { return active_decode_slot_; }
    int active_periph_slot() const { return active_periph_slot_; }
    void SetReprojectionWarpFactor(float factor) { reproj_warp_factor_ = factor; }
    VkImageView InternalMvView(int eye, int slot = 0) const { return mv_view_[slot & 1][eye & 1]; }
    uint32_t mv_width() const { return mv_width_; }
    uint32_t mv_height() const { return mv_height_; }
    void DispatchOpticalFlow(VkCommandBuffer cmd, int eye, int prev_slot, int curr_slot,
                             VkImageView dst_mv_view, uint32_t dst_w, uint32_t dst_h,
                             VkImage dst_mv_img = VK_NULL_HANDLE);
    uint64_t LastDrawSeqForSlot(int plane_slot) const;
    bool WaitForPlaneSlotDraw(uint64_t wait_seq);
    bool WaitForPlaneSlotDecode(int plane_slot);
    void AbortDrawWaits();
    std::mutex& queue_mutex() { return queue_mutex_; }
    void LockQueue() { queue_mutex_.lock(); }
    void UnlockQueue() { queue_mutex_.unlock(); }

    struct EyeOptics {
        float rel_quat[4] = {0.0f, 0.0f, 0.0f, 1.0f};
        float head_offset[3] = {0.0f, 0.0f, 0.0f};
        float fov[4] = {-0.85f, 0.85f, 0.85f, -0.85f};
    };
    void SetEyeOptics(uint32_t eye, const EyeOptics& optics) {
        if (eye < 2) {
            eye_optics_[eye] = optics;
            have_eye_optics_ = true;
        }
    }

    // Records a fullscreen render of the decoded planes into one eye's swapchain image.
    // eye selects which half of the canvas is sampled when the layout is SideBySide.
    // Leaves the image in COLOR_ATTACHMENT_OPTIMAL, which is the layout the OpenXR
    // runtime requires at xrEndFrame. Returns false if the image view / framebuffer could
    // not be created, in which case nothing was recorded for that eye.
    bool RecordEye(VkCommandBuffer cmd, VkImage eye_image, uint32_t width, uint32_t height,
                   uint32_t eye, VkImage fdm_image = VK_NULL_HANDLE, bool periph_only = false,
                   uint32_t viewport_w = 0, uint32_t viewport_h = 0);
    bool RecordFocusEye(VkCommandBuffer cmd, VkImage focus_image,
                        uint32_t swapchain_w, uint32_t swapchain_h,
                        uint32_t rect_w, uint32_t rect_h, uint32_t eye);

    // Command buffer lifecycle. Double-buffered decode planes + command slots let the next frame's
    // decode and draw start without waiting on the previous frame's GPU work unless both slots
    // are still busy (or a repeat frame still holds the target slot).
    VkCommandBuffer Begin(bool preserve_decode_timing = false);
    VkCommandBuffer PrepareDecode();
    bool SubmitDecodeOnly();
    bool SubmitAndWait();

    // Off-ring decode worker recording lifecycle (dedicated command pool, fence, and query pool).
    bool BeginDecodeRecording(int target_plane_slot, VkCommandBuffer& out_cmd, uint64_t wait_draw_seq = 0,
                              bool timed = true, uint32_t frame_index = UINT32_MAX, bool is_final_submit = true);
    void CancelDecodeRecording();
    bool SubmitDecodeRecording();
    bool WaitForDecodePending();
    // Bounded drain of in-flight decode fences for shutdown (ignores draw_wait_abort_ so
    // worker-thread codec teardown never destroys Vulkan resources still used by the GPU).
    void DrainDecodeFencesForShutdown();

    /// <summary>
    /// Waits for the last submit to finish, publishing the planes' read-only layout.
    /// </summary>
    /// <remarks>
    /// Called before the next decode reuses the planes, and before any readback. Deferring the
    /// wait to here lets the GPU draw overlap the CPU and network work instead of stalling the
    /// frame; the OpenXR swapchain release already orders the compositor's read of the eye
    /// images, so correctness does not depend on waiting inside SubmitAndWait.
    /// </remarks>
    bool WaitForPending();
        // Discards a partially recorded frame so the command buffer is reusable. Required
        // whenever a frame is abandoned mid-recording (e.g. the decode failed).
        void Cancel();

    /// <summary>
    /// GPU-side timings for the last completed frame, in milliseconds.
    /// </summary>
    /// <remarks>
    /// Wall-clock timing around the decode call measures only how long it takes to RECORD
    /// commands, not to execute them: the decode is queued and runs later, so its real cost
    /// showed up in the fence wait instead and "decode" read as 0.0 ms while the GPU was the
    /// bottleneck. These come from Vulkan timestamp queries written into the command buffer,
    /// so they attribute GPU time to the stage that actually used it. Valid after
    /// WaitForPending; zero when the device has no usable timestamp support.
    /// </remarks>
    // Critical-path decode latency added after the frame's final packet arrives (for HUD,
    // phase lead, and total latency; excludes pre-decoded work overlapped with Wi-Fi RX).
    double gpu_decode_latency_ms() const { return gpu_decode_latency_ms_.load(std::memory_order_relaxed); }
    // Records real off-Vulkan hardware decoder latency (e.g. MediaCodec Venus DSP) so the
    // VR HUD, client log, and session.json report true decode time when direct AHB bypasses
    // Vulkan compute shaders (leaves gpu_decode_busy_ms_ untouched for Adreno 3D DVFS).
    void ReportExternalDecodeMs(double decode_ms);
    // Reports post-arrival decode wall time (push + remaining MediaCodec wait + record)
    // for Hybrid mode so gpu_decode_latency_ms() reflects true critical-path post-arrival
    // decode latency max(post_arrival_ms, gpu_decode_busy_ms) instead of pre-push Venus time.
    void ReportHybridPostArrivalDecodeMs(double post_arrival_ms);
    // Non-overlapping GPU interval-union decode busy time across a frame's submits (for
    // ClientGpuGovernor, DVFS perf tiers, and GPU headroom gates).
    double gpu_decode_busy_ms() const { return gpu_decode_busy_ms_.load(std::memory_order_relaxed); }
    // Backward-compatible alias returning critical-path decode latency.
    double gpu_decode_ms() const { return gpu_decode_latency_ms(); }
    double gpu_draw_ms() const { return gpu_draw_ms_; }

    // Bracket the decode with timestamps. No-ops when timestamps are unavailable.
    void WriteDecodeStart(VkCommandBuffer cmd, int start_view = 0, int view_count = -1);
    void WriteDecodeEnd(VkCommandBuffer cmd);
    // Marks start/end of eye draws (start is used on repeat frames that skip decode).
    void WriteDrawStart(VkCommandBuffer cmd);
    void WriteDrawEnd(VkCommandBuffer cmd);

    // Performance stats HUD overlay (toggled by Both Thumbstick Clicks).
    struct HudStats {
        double present_fps = 0.0;
        double stream_fps = 0.0;
        double latency_ms = 0.0;
        double game_ms = 0.0;
        double encoding_ms = 0.0;
        double networking_ms = 0.0;
        double decoding_ms = 0.0;
        double bitrate_mbps = 0.0;
        double focus_psnr_db = 0.0;
        double periph_psnr_db = 0.0;
        double repeat_percent = 0.0;
        double repeat_link_percent = 0.0;
        double repeat_pc_percent = 0.0;
        double repeat_load_percent = 0.0;
        uint64_t frames_dropped = 0;
        int target_fps = 90;
        int wifi_freq_mhz = 0;
        int wifi_link_mbps = 0;
        int wifi_rssi_dbm = -127;
        uint8_t transport_mode = 0; // 0 = Wi-Fi, 1 = USB, 2 = Ethernet
        int motion_pct = 100;
        bool foveated_streaming = false;
        bool motion_abr = false;
        bool eye_tracking = false;
        bool chroma_444 = false;
        int reproj_mode = 0;       // 0 = Off, 1 = Auto, 2 = On
        bool reproj_active = false;
        bool has_pc_stats = false;
        char gpu_name[48]{};
        char warning_banner[160]{};
#ifndef PYROLINKVR_VER_MAJOR
#define PYROLINKVR_VER_MAJOR 0
#endif
#ifndef PYROLINKVR_VER_MINOR
#define PYROLINKVR_VER_MINOR 60
#endif
#define PYROLINKVR_STR2(x) #x
#define PYROLINKVR_STR(x) PYROLINKVR_STR2(x)
        char version[16]{"v" PYROLINKVR_STR(PYROLINKVR_VER_MAJOR) "." PYROLINKVR_STR(PYROLINKVR_VER_MINOR)};
    };

    void SetHudVisible(bool visible) {
        const bool prev = hud_visible_.exchange(visible, std::memory_order_relaxed);
        if (!visible && prev) {
            hud_sparkline_head_ = 0;
            hud_sparkline_count_ = 0;
            hud_sparkline_ceil_ms_ = 40.0f;
            last_hud_upload_ms_ = 0.0;
        } else if (visible && !prev) {
            last_hud_upload_ms_ = 0.0;
            hud_quad_dirty_ = true;
        }
    }
    bool hud_visible() const { return hud_visible_.load(std::memory_order_relaxed); }
    void SetHudQuadMode(bool enabled) {
        if (enabled && !hud_quad_mode_) hud_quad_dirty_ = true;
        hud_quad_mode_ = enabled;
    }
    bool hud_quad_mode() const { return hud_quad_mode_; }
    bool hud_quad_dirty() const { return hud_quad_dirty_; }
    bool RecordHudQuad(VkCommandBuffer cmd, VkImage hud_swapchain_image, uint32_t width, uint32_t height);
    void SetWhiteFade(float fade) { white_fade_ = fade; }
    void SetDimFactor(float factor) { dim_factor_ = std::clamp(factor, 0.0f, 1.0f); }
    void UpdateHudText(const char* text);
    void UpdateHudWarningBanner(const char* text);
    void UpdateHud(const HudStats& stats);
    void RecordHudUpload(VkCommandBuffer cmd);

    bool fragment_path() const { return fragment_path_; }
    static bool DeviceSupportsDualChroma(VkPhysicalDevice physical);
    bool view_uses_dual_chroma(int view) const {
        if (!dual_chroma_supported_ || fragment_path_) return false;
        const bool view_444 = chroma444_ && (layout_ != Layout::Foveated || view >= 2);
        const bool view_cdf97 = focus_cdf97_ && layout_ == Layout::Foveated && view >= 2;
        return !view_444 && !view_cdf97;
    }

        // Diagnostic: reads back the centre pixel of an eye swapchain image, so the log proves
        // what was rendered regardless of what the compositor displays. One blocking copy;
        // called at most a few times per session.
        bool ProbeEye(VkImage eye_image, uint32_t width, uint32_t height, uint8_t out_rgba[4]);

        // Diagnostic: mean luma of each `band_rows`-tall band of a decoded view plane's Y
        // component, written as integers to out. This exists to make "horizontal grey bars"
        // measurable rather than something that needs eyes on the headset: a band whose
        // Level-4 LL contribution is zero reads as a flat ~128 regardless of content, so it
        // stands out as a low-variance band next to textured neighbours.
        // view: 0=periph L, 1=periph R, 2=focus L, 3=focus R. Returns false on any failure.

private:
    bool CreatePlanes(std::string& error);
    bool CreateViewPlanes(int slot, int view, uint32_t vw, uint32_t vh, VkImageUsageFlags usage, std::string& error);
    void DestroyViewPlanes(int slot, int view);
    void ClearDecodePlanesNeutral(int start_view, int view_count);
    void UpdateEyeDescriptors(int slot, int eye);
    bool CreateDirectFdm(std::string& error);
    void UpdateDirectFdmIfNeeded(VkCommandBuffer cmd, uint32_t eye, bool all_half_density = false);
    bool CreatePipeline(std::string& error);
    bool RebuildGraphicsPipelines(std::string& error);
    bool CreateRenderPass(std::string& error);
    bool CreateHud(std::string& error);

    VkPhysicalDevice physical_ = VK_NULL_HANDLE;
    VkDevice device_ = VK_NULL_HANDLE;
    uint32_t queue_family_ = 0;
    VkQueue queue_ = VK_NULL_HANDLE;
    VkFormat format_ = VK_FORMAT_UNDEFINED;
    uint32_t canvas_width_ = 0;
    uint32_t canvas_height_ = 0;
    bool fragment_path_ = false;
    Layout layout_ = Layout::Mono;
    bool chroma444_ = false;
    bool focus_cdf97_ = false;
    std::atomic<bool> ycocg_{false};
    std::atomic<bool> focus_ycocg_{false};
    float frame_period_ms_ = 12.5f;
    bool foveation_fdm_ = false;
    bool direct_fdm_ = false;
    bool dual_chroma_supported_ = false;
        // Per-slot layout the planes are *actually* in — i.e. what the last successfully submitted
        // command buffer left them in. Tracking this stays correct when a frame is abandoned.
        VkImageLayout plane_layout_[kPlaneSlots] = {
            VK_IMAGE_LAYOUT_UNDEFINED,
            VK_IMAGE_LAYOUT_UNDEFINED,
            VK_IMAGE_LAYOUT_UNDEFINED,
        };

    // Decode targets: three single-channel planes (Y at full size, Cb/Cr at half), double-buffered.
    struct Plane {
        VkImage image = VK_NULL_HANDLE;
        VkDeviceMemory memory = VK_NULL_HANDLE;
        VkImageView view = VK_NULL_HANDLE;
        uint32_t width = 0;
        uint32_t height = 0;
    };
    Plane view_planes_[kPlaneSlots][4][3]{};
    pyrowave_gpu_buffers view_buffers_[kPlaneSlots][4]{};
    int view_count_ = 1;
    int active_decode_slot_ = 0;
    int recording_plane_slot_ = 0;
    uint32_t periph_w_ = 0, periph_h_ = 0, focus_w_ = 0, focus_h_ = 0;
    float focus_regions_[2][4] = {{0.325f, 0.325f, 0.35f, 0.35f}, {0.325f, 0.325f, 0.35f, 0.35f}};
    EyeOptics eye_optics_[2] = {
        {{0.0f, 0.0f, 0.0f, 1.0f}, {-0.0315f, 0.0f, 0.0f}, {-0.85f, 0.85f, 0.85f, -0.85f}},
        {{0.0f, 0.0f, 0.0f, 1.0f}, { 0.0315f, 0.0f, 0.0f}, {-0.85f, 0.85f, 0.85f, -0.85f}},
    };
    bool have_eye_optics_ = false;

    VkSampler sampler_ = VK_NULL_HANDLE;
    VkDescriptorSetLayout descriptor_layout_ = VK_NULL_HANDLE;
    VkDescriptorPool descriptor_pool_ = VK_NULL_HANDLE;
    VkDescriptorSet eye_descriptor_sets_[kPlaneSlots][2]{};
    VkPipelineLayout pipeline_layout_ = VK_NULL_HANDLE;
    VkRenderPass render_pass_ = VK_NULL_HANDLE;
    VkRenderPass focus_render_pass_ = VK_NULL_HANDLE;
    VkPipelineCache pipeline_cache_ = VK_NULL_HANDLE;
    VkPipeline pipeline_ = VK_NULL_HANDLE;
    VkPipeline pipeline_periph_ = VK_NULL_HANDLE;
    VkPipeline pipeline_focus_ = VK_NULL_HANDLE;
    VkPipeline pipeline_focus_layer_ = VK_NULL_HANDLE;
    VkPipeline pipeline_focus_overlay_ = VK_NULL_HANDLE;
    VkPipeline pipeline_single_warped_ = VK_NULL_HANDLE;
    VkPipeline pipeline_single_warped_focus_ = VK_NULL_HANDLE;
    bool pipeline_focus_dual_chroma_ = false;
    bool single_warped_stereo_ = false;
    uint32_t single_warped_w_ = 0;
    uint32_t single_warped_h_ = 0;
    bool init_hybrid_periph_ = false;
    bool hybrid_periph_stereo_ = false;
    uint32_t hybrid_periph_w_ = 0;
    uint32_t hybrid_periph_h_ = 0;
    SingleWarpParams active_warp_params_{};

    // Direct 1-pass AHB external Ycbcr graphics pipeline (eliminates RGB->YUV->RGB double conversion).
    struct DirectAhbSlotInfo {
        bool bound = false;
        uint32_t active_w = 0;
        uint32_t active_h = 0;
        uint32_t ahb_w = 0;
        uint32_t ahb_h = 0;
        VkImage image = VK_NULL_HANDLE;
        bool foreign_transfer = false;
    };
    VkImage recording_foreign_image_ = VK_NULL_HANDLE;
    uint64_t direct_ahb_ext_format_ = 0;
    VkSampler direct_ahb_sampler_ = VK_NULL_HANDLE;
    VkDescriptorSetLayout direct_ahb_ds_layout_ = VK_NULL_HANDLE;
    VkPipelineLayout direct_ahb_pipe_layout_ = VK_NULL_HANDLE;
    VkPipeline direct_ahb_pipeline_ = VK_NULL_HANDLE;
    VkPipeline direct_ahb_focus_pipeline_ = VK_NULL_HANDLE;
    VkDescriptorPool direct_ahb_ds_pool_ = VK_NULL_HANDLE;
    VkDescriptorSet direct_ahb_ds_[kPlaneSlots][2]{};
    DirectAhbSlotInfo direct_ahb_slots_[kPlaneSlots]{};

    // Optical-flow compute resources & internal RGBA16F motion-vector textures for motion reprojection.
    VkPipeline optical_flow_pipeline_ = VK_NULL_HANDLE;
    VkPipelineLayout optical_flow_layout_ = VK_NULL_HANDLE;
    VkDescriptorSetLayout optical_flow_ds_layout_ = VK_NULL_HANDLE;
    static constexpr int kOpticalFlowRing = 4;
    VkDescriptorPool optical_flow_ds_pool_ = VK_NULL_HANDLE;
    VkDescriptorSet optical_flow_ds_[kOpticalFlowRing][2]{};
    int optical_flow_ring_idx_ = 0;
    VkImage mv_image_[2][2]{};
    VkDeviceMemory mv_memory_[2][2]{};
    VkImageView mv_view_[2][2]{};
    uint32_t mv_width_ = 0;
    uint32_t mv_height_ = 0;
    float reproj_warp_factor_ = 0.0f;
    bool optical_flow_enabled_ = true;
    bool mv_layout_inited_ = false;
    void CreateOpticalFlowResources();
    void DestroyOpticalFlowResources();

    VkBuffer yuv_staging_[kPlaneSlots][4]{};
    VkDeviceMemory yuv_staging_mem_[kPlaneSlots][4]{};
    void* yuv_staging_mapped_[kPlaneSlots][4]{};
    VkDeviceSize yuv_staging_size_[kPlaneSlots][4]{};
    bool EnsureYuvStaging(int plane_slot, int view, VkDeviceSize needed_bytes);
    void DestroyYuvStaging(int plane_slot, int view);

    static constexpr uint32_t kDirectFdmSize = 64;
    VkImage direct_fdm_images_[2]{};
    VkDeviceMemory direct_fdm_memories_[2]{};
    VkBuffer direct_fdm_staging_[2]{};
    VkDeviceMemory direct_fdm_staging_mem_[2]{};
    uint8_t* direct_fdm_staging_mapped_[2]{};
    float direct_fdm_last_focus_[2][4]{};
    bool direct_fdm_dirty_[2]{};
    bool direct_fdm_inited_[2]{};
    bool direct_fdm_last_half_only_[2]{};

    // HUD overlay resources (768x320 RGBA, 2.4:1 cyberpunk telemetry HUD + 60-sample sparkline)
    static constexpr uint32_t kHudWidth = 768;
    static constexpr uint32_t kHudHeight = 320;
    static constexpr size_t kHudSparklineSamples = 60;
    std::array<float, kHudSparklineSamples> hud_sparkline_{};
    size_t hud_sparkline_head_ = 0;
    size_t hud_sparkline_count_ = 0;
    float hud_sparkline_ceil_ms_ = 40.0f;
    double last_hud_upload_ms_ = 0.0;
    std::atomic<bool> hud_visible_{false};
    std::atomic<bool> luma_sharpen_{true};
    bool hud_upload_pending_ = false;
    bool hud_image_inited_ = false;
    bool hud_quad_mode_ = false;
    bool hud_quad_dirty_ = false;
    int hud_upload_slot_ = -1;
    void WaitForHudStagingIdle();
    float white_fade_ = 0.0f;
    float dim_factor_ = 1.0f;
    // Per-eye countdown of frames to wipe unused outer swapchain strips [pad_w..width) / [pad_h..height)
    // to opaque black via vkCmdClearAttachments (covers startup FlashIn + mid-session shrinks).
    uint32_t outer_clear_frames_[2] = {4u, 4u};
    uint32_t last_render_w_[2]      = {0u, 0u};
    uint32_t last_render_h_[2]      = {0u, 0u};
    VkImage hud_image_ = VK_NULL_HANDLE;
    VkDeviceMemory hud_memory_ = VK_NULL_HANDLE;
    VkImageView hud_view_ = VK_NULL_HANDLE;
    VkBuffer hud_staging_ = VK_NULL_HANDLE;
    VkDeviceMemory hud_staging_memory_ = VK_NULL_HANDLE;
    void* hud_staging_mapped_ = nullptr;
    VkDescriptorSetLayout hud_descriptor_layout_ = VK_NULL_HANDLE;
    VkDescriptorPool hud_descriptor_pool_ = VK_NULL_HANDLE;
    VkDescriptorSet hud_descriptor_set_ = VK_NULL_HANDLE;
    VkPipelineLayout hud_pipeline_layout_ = VK_NULL_HANDLE;
    VkRenderPass hud_quad_render_pass_ = VK_NULL_HANDLE;
    VkPipeline hud_pipeline_ = VK_NULL_HANDLE;
    VkPipeline focus_hud_pipeline_ = VK_NULL_HANDLE;
    VkPipeline hud_quad_pipeline_ = VK_NULL_HANDLE;

        // A framebuffer is per (render pass, image view) pair, so the swapchain image views and
        // framebuffers are cached by VkImage — the runtime owns the images and they are stable
        // for the session's lifetime.
        struct EyeFramebuffer {
            VkImageView view = VK_NULL_HANDLE;
            VkImageView fdm_view = VK_NULL_HANDLE;
            VkFramebuffer framebuffer = VK_NULL_HANDLE;
        };
        std::map<VkImage, EyeFramebuffer> eye_framebuffers_;
        std::map<VkImage, EyeFramebuffer> focus_framebuffers_;
        std::map<VkImage, EyeFramebuffer> hud_quad_framebuffers_;

    static constexpr int kFlightSlots = 4;
    VkCommandPool cmd_pool_ = VK_NULL_HANDLE;
    VkCommandBuffer cmd_ = VK_NULL_HANDLE;
    VkFence fence_ = VK_NULL_HANDLE;
    bool recording_ = false;
    // Quad-buffered command/fence slots so overlapping draws never stall on WaitForOldest().
    VkCommandBuffer cmd_buffers_[kFlightSlots] = {};
    VkFence fences_[kFlightSlots] = {};
    bool in_flight_[kFlightSlots] = {};
    int slot_sampled_[kFlightSlots] = {-1, -1, -1, -1};
    int current_ = 0;
    int flight_count_ = 0;
    // Where to start searching for the oldest outstanding submit.
    int oldest_ = 0;
    bool AcquireCommandSlot();
    bool WaitForOldest();

    // Dedicated worker-thread decode recording state (separate pool/multi-buffered cmds+fences/queries).
    static constexpr int kDecodeSlots = 8;
    VkCommandPool decode_cmd_pool_ = VK_NULL_HANDLE;
    VkCommandBuffer decode_cmds_[kDecodeSlots] = {};
    VkFence decode_fences_[kDecodeSlots] = {};
    bool decode_fence_in_flight_[kDecodeSlots] = {};
    int plane_last_decode_slot_[kPlaneSlots] = {-1, -1, -1, -1};
    int decode_slot_ = 0;
    bool decode_recording_ = false;
    int decode_recording_plane_slot_ = 0;
    int active_periph_slot_ = 0;
    int recording_periph_slot_ = 0;
    bool decode_recording_timed_ = true;
    uint64_t decode_recording_wait_seq_ = 0;
    VkQueryPool decode_query_pool_ = VK_NULL_HANDLE;
    bool decode_slot_timed_[kDecodeSlots] = {};
    uint32_t decode_slot_frame_[kDecodeSlots] = {};
    bool decode_slot_final_[kDecodeSlots] = {};
    double decode_slot_submit_ms_[kDecodeSlots] = {};
    SplitDecodeTimingTracker decode_timing_tracker_{};
    bool WaitForDecodeSlot(int dslot);
    bool IsDecodeCmd(VkCommandBuffer cmd) const {
        for (int i = 0; i < kDecodeSlots; ++i) {
            if (cmd == decode_cmds_[i]) return true;
        }
        return false;
    }

    std::mutex queue_mutex_;
    VkSemaphore draw_timeline_sem_ = VK_NULL_HANDLE;
    PFN_vkWaitSemaphores wait_semaphores_fn_ = nullptr;
    mutable std::mutex draw_sync_mutex_;
    std::condition_variable draw_sync_cv_;
    bool draw_wait_abort_ = false;
    uint64_t next_draw_seq_ = 1;
    uint64_t completed_draw_seq_ = 0;
    uint64_t ring_slot_seq_[kFlightSlots] = {};
    uint64_t slot_last_draw_seq_[kPlaneSlots] = {};

    // GPU timestamps: 3 queries per slot (decode start, decode end, draw end), buffered
    // alongside the fences so a read never races a submit still in flight.
    VkQueryPool query_pool_ = VK_NULL_HANDLE;
    float timestamp_period_ = 0.0f;
    bool timestamps_ok_ = false;
    std::atomic<double> gpu_decode_latency_ms_{0.0};
    std::atomic<double> gpu_decode_busy_ms_{0.0};
    std::atomic<double> external_decode_ema_ms_{0.0};
    std::atomic<double> hybrid_post_decode_ema_ms_{0.0};
    std::atomic<bool> gpu_lost_{false};
    double gpu_draw_ms_ = 0.0;
    // Whether the frame being recorded actually decoded; a re-present has no decode span.
    bool timing_decode_ = false;
    bool slot_decoded_[kFlightSlots] = {};
    bool slot_drew_[kFlightSlots] = {};
    bool slot_preserve_decode_[kFlightSlots] = {};
    bool logged_query_fail_ = false;
    void ReadTimestamps(int slot);
    void ReadDecodeTimestamps(int dslot);
};

} // namespace pyrolinkvr