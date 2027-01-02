// PyrolinkVR client OpenXR session. Owns the OpenXR instance, session, reference spaces,
// controllers/hand input, optional eye/face trackers, and per-eye swapchains built on top
// of the shared Vulkan device. Handles frame timing, space recentering, and layer submission.
#pragma once

#include <vulkan/vulkan.h>
#ifdef __ANDROID__
#include <jni.h>
#endif
#include <ctime>
#include <openxr/openxr.h>
#ifndef XR_USE_TIMESPEC
#define XR_USE_TIMESPEC
#endif
#include <openxr/openxr_platform.h>

#ifndef XR_VALVE_FRAME_CONTROLLER_INTERACTION_EXTENSION_NAME
#define XR_VALVE_FRAME_CONTROLLER_INTERACTION_EXTENSION_NAME "XR_VALVE_frame_controller_interaction"
#endif

#include <atomic>
#include <cstdint>
#include <mutex>
#include <vector>
#include <string>

#include "xr_perf_policy.h"
#include "xr_refresh_policy.h"

#include "device_traits.h"
#include "tracking/tracking_uplink.h"
#include "xr_input.h"
#include "xr_trackers.h"

namespace pyrolinkvr {

struct XrEye {
    XrSwapchain swapchain = XR_NULL_HANDLE;
    std::vector<XrSwapchainImageVulkanKHR> images;
    std::vector<XrSwapchainImageFoveationVulkanFB> foveation_images;
    uint32_t width = 0;
    uint32_t height = 0;
    int64_t format = 0;
};

class XrSessionManager {
public:
    // Creates the OpenXR instance and system, then creates the Vulkan instance/device
        // *through* OpenXR (XR_KHR_vulkan_enable2) so the runtime owns the device — this is
        // what the YVR runtime requires; binding a separately-created device fails session
        // validation. The created handles are returned via the out-params so the codec can
        // share the same device. application_vm/activity are the app's JavaVM and Activity.
        bool CreateInstanceAndSystem(void* application_vm, void* application_activity,
                                     std::string& error);
        bool CreateVulkanDevice(std::string& error);

        // Binds the session to the Vulkan device created by CreateVulkanDevice and sets up
        // swapchains + reference space. Call after CreateInstanceAndSystem + CreateVulkanDevice.
        bool InitSession(std::string& error);

        VkInstance vk_instance() const { return vk_instance_; }
        VkPhysicalDevice vk_physical() const { return physical_; }
        VkDevice vk_device() const { return device_; }
        uint32_t queue_family() const { return queue_family_; }
        VkQueue queue() const { return queue_; }
    bool supports_ahb_ycbcr() const { return supports_ahb_ycbcr_; }
    bool supports_dmabuf_ycbcr() const { return supports_dmabuf_ycbcr_; }
    bool supports_foreign_queue() const { return supports_foreign_queue_; }
        XrInstance xr_instance() const { return instance_; }
        XrSystemId xr_system() const { return system_id_; }
        // The codec keeps pointers to these for the device lifetime, so they live as members.
        const VkInstanceCreateInfo* vk_instance_create_info() const { return &vk_instance_info_; }
        const VkDeviceCreateInfo* vk_device_create_info() const { return &vk_device_info_; }
        int64_t swapchain_format() const { return swapchain_format_; }
        bool IsSpaceWarpSupported() const { return has_fb_space_warp_ && sw_mv_width_ > 0 && sw_mv_height_ > 0; }
        uint32_t space_warp_mv_width() const { return sw_mv_width_; }
        uint32_t space_warp_mv_height() const { return sw_mv_height_; }
        void SetRuntimeSpaceWarpState(bool active, const XrPosef& app_space_delta_pose) {
            reproj_runtime_active_ = active && IsSpaceWarpSupported();
            reproj_app_space_delta_pose_ = app_space_delta_pose;
        }
        bool AcquireSpaceWarpImages(uint32_t eye, VkImage& out_mv_img, VkImageView& out_mv_view, VkImage& out_depth_img);
        bool has_foveation_fdm() const { return has_foveation_fdm_; }
        bool has_nonsub_fdm() const { return has_nonsub_fdm_; }
        bool has_layer_settings() const { return has_layer_settings_; }
        void SetCompositionLayerFilter(bool enabled, bool quality = true) {
            if (!has_layer_settings_ || !enabled) {
                layer_flags_.store(0, std::memory_order_relaxed);
                return;
            }
            const uint64_t flags = quality
                ? (XR_COMPOSITION_LAYER_SETTINGS_QUALITY_SUPER_SAMPLING_BIT_FB |
                   XR_COMPOSITION_LAYER_SETTINGS_QUALITY_SHARPENING_BIT_FB)
                : (XR_COMPOSITION_LAYER_SETTINGS_NORMAL_SUPER_SAMPLING_BIT_FB |
                   XR_COMPOSITION_LAYER_SETTINGS_NORMAL_SHARPENING_BIT_FB);
            layer_flags_.store(flags, std::memory_order_relaxed);
        }
        void RequestRefreshRate(float hz);
        void SetPerformanceTier(PerfTier tier);
        void UpdateAdaptivePerformance(bool is_streaming, double gpu_busy_ms,
                                       double frame_period_ms, bool had_decode_repeat,
                                       uint64_t now_ms);

    // --- frame-context API ---
        // Splits the OpenXR frame lifecycle so decode submits can run asynchronously on the
        // decode worker while the render thread acquires swapchains, draws both eyes, and ends
        // the frame immediately after wakeup.
        //
        // WaitForFrame acquires the predicted display time and returns whether the runtime
        // wants this frame rendered. It also begins the OpenXR frame. False means the frame
        // was ended already (or the session is not running) and the engine should skip it.
        bool WaitForFrame(bool& should_render);
        // Acquires and waits one eye's swapchain image, recording nothing.
        bool AcquireEye(uint32_t eye, uint32_t& image_index);
        VkImage eye_image(uint32_t eye, uint32_t image_index) const { return eyes_[eye].images[image_index].image; }
        VkImage eye_foveation_image(uint32_t eye, uint32_t image_index) const {
            return image_index < eyes_[eye].foveation_images.size()
                ? eyes_[eye].foveation_images[image_index].image
                : VK_NULL_HANDLE;
        }
        uint32_t eye_width(uint32_t eye) const { return eyes_[eye].width; }
        uint32_t eye_height(uint32_t eye) const { return eyes_[eye].height; }
        uint32_t eye_count() const { return eye_count_; }

        // Optional second OpenXR projection layer for 1:1 native-resolution foveated focus presentation.
        bool supports_focus_layer() const {
            return focus_layer_supported_ && eye_count_ > 0 && focus_eyes_[0].swapchain != XR_NULL_HANDLE;
        }
        bool AcquireFocusEye(uint32_t eye, uint32_t& image_index);
        VkImage focus_eye_image(uint32_t eye, uint32_t image_index) const {
            return focus_eyes_[eye].images[image_index].image;
        }
        uint32_t focus_eye_width(uint32_t eye) const { return focus_eyes_[eye].width; }
        uint32_t focus_eye_height(uint32_t eye) const { return focus_eyes_[eye].height; }
        uint32_t focus_max_width() const {
            if (eye_count_ == 0) return 0;
            uint32_t w = eyes_[0].width;
            if (config_views_[0].maxImageRectWidth > 0) w = std::min(w, config_views_[0].maxImageRectWidth);
            return w & ~1u;
        }
        uint32_t focus_max_height() const {
            if (eye_count_ == 0) return 0;
            uint32_t h = eyes_[0].height;
            if (config_views_[0].maxImageRectHeight > 0) h = std::min(h, config_views_[0].maxImageRectHeight);
            return h & ~1u;
        }
        // Dynamically grows Layer-1 focus swapchains on demand (up to min(eye, maxImageRect))
        // so large focus regions render 1:1 without bilinear downscale aliasing.
        // Caller must drain GPU work and clear any cached focus VkFramebuffers before calling.
        bool EnsureFocusSwapchainSize(uint32_t req_w, uint32_t req_h);
        void SetFocusLayerFrame(uint32_t eye, uint32_t rect_w, uint32_t rect_h, const float focus_rect[4]) {
            if (eye >= 2 || !focus_rect) return;
            focus_rect_w_[eye] = rect_w;
            focus_rect_h_[eye] = rect_h;
            for (int i = 0; i < 4; ++i) focus_uv_[eye][i] = focus_rect[i];
            focus_layer_active_ = true;
        }
        // Optional per-frame subImage.imageRect extent for Layer 0 (0 = full swapchain extent).
        void SetEyeLayerExtent(uint32_t eye, uint32_t rect_w, uint32_t rect_h) {
            if (eye >= 2) return;
            eye_layer_rect_w_[eye] = rect_w;
            eye_layer_rect_h_[eye] = rect_h;
        }
        uint32_t max_layer_count() const { return max_layer_count_; }
        // Dedicated head-locked OpenXR Quad Layer (Layer 2) for the Performance HUD so
        // it never double-blends across Layer 1's feathered fovea border or Layer 0's scissor.
        bool supports_hud_layer() const {
            return hud_layer_supported_ && hud_quad_.swapchain != XR_NULL_HANDLE && view_space_ != XR_NULL_HANDLE;
        }
        bool hud_quad_has_image() const { return hud_quad_has_image_; }
        uint32_t hud_quad_width() const { return hud_quad_.width; }
        uint32_t hud_quad_height() const { return hud_quad_.height; }
        bool AcquireHudQuad(uint32_t& image_index);
        VkImage hud_quad_image(uint32_t image_index) const { return hud_quad_.images[image_index].image; }
        void SetHudLayerActive(bool active) { hud_layer_active_ = active; }

        // Native world-locked OpenXR Quad Layers for the 2560x1600 lobby setup panel
        // and 64x64 controller reticle dots so the compositor samples the UI directly
        // in its single distortion pass without eye-swapchain double-resampling.
        static constexpr uint32_t kLobbyQuadWidth = 2560u;
        static constexpr uint32_t kLobbyQuadHeight = 1600u;
        static constexpr uint32_t kLobbyReticleSize = 64u;
        bool supports_lobby_quad() const {
            return lobby_layer_supported_ && lobby_quad_.swapchain != XR_NULL_HANDLE &&
                   reference_space_ != XR_NULL_HANDLE;
        }
        bool supports_lobby_reticle() const {
            return lobby_reticle_supported_ &&
                   lobby_reticle_quad_[0].swapchain != XR_NULL_HANDLE &&
                   lobby_reticle_quad_[1].swapchain != XR_NULL_HANDLE &&
                   reference_space_ != XR_NULL_HANDLE;
        }
        bool lobby_quad_has_image() const { return lobby_quad_has_image_; }
        bool lobby_quad_has_transfer_dst() const { return lobby_quad_has_transfer_dst_; }
        uint32_t lobby_quad_width() const { return lobby_quad_.width; }
        uint32_t lobby_quad_height() const { return lobby_quad_.height; }
        bool AcquireLobbyQuad(uint32_t& image_index);
        VkImage lobby_quad_image(uint32_t image_index) const { return lobby_quad_.images[image_index].image; }
        void SetLobbyQuadLayer(const float position[3], const float orientation[4],
                               float width_m, float height_m) {
            if (!position || !orientation || width_m <= 0.0f || height_m <= 0.0f) return;
            lobby_pose_.position = {position[0], position[1], position[2]};
            lobby_pose_.orientation = {orientation[0], orientation[1], orientation[2], orientation[3]};
            lobby_size_ = {width_m, height_m};
            lobby_layer_active_ = true;
        }
        bool reticle_quad_has_image(uint32_t style_idx) const {
            return style_idx < 2u && lobby_reticle_has_image_[style_idx];
        }
        uint32_t reticle_quad_width() const { return lobby_reticle_quad_[0].width; }
        uint32_t reticle_quad_height() const { return lobby_reticle_quad_[0].height; }
        bool AcquireLobbyReticleQuad(uint32_t style_idx, uint32_t& image_index);
        VkImage reticle_quad_image(uint32_t style_idx, uint32_t image_index) const {
            return lobby_reticle_quad_[style_idx & 1u].images[image_index].image;
        }
        void AddLobbyReticleQuadLayer(uint32_t style_idx, const float position[3],
                                      const float orientation[4], float size_m) {
            if (style_idx >= 2u || !position || !orientation || size_m <= 0.0f || lobby_reticle_count_ >= 2u) return;
            const uint32_t slot = lobby_reticle_count_++;
            lobby_reticle_style_[slot] = style_idx;
            lobby_reticle_pose_[slot].position = {position[0], position[1], position[2]};
            lobby_reticle_pose_[slot].orientation = {orientation[0], orientation[1], orientation[2], orientation[3]};
            lobby_reticle_size_[slot] = {size_m, size_m};
        }
    // Diagnostics for the frame loop: how long xrWaitFrame blocked, and the view state flags
    // it reported (position/orientation validity). A wait near the display period with valid
    // views means the runtime is scheduling us; a long wait means it is not.
    double wait_ms() const { return wait_ms_; }
    double wake_slack_ms() const { return wake_slack_ms_; }
    double predicted_display_steady_ms() const { return predicted_display_steady_ms_; }
    XrViewStateFlags view_state_flags() const { return view_state_flags_; }

    struct TrackedPoseSnapshot {
        XrPosef head_pose{};
        XrPosef eye_views[2]{};
        XrFovf eye_fov[2]{};
        XrVector3f linear_velocity{};
        XrVector3f angular_velocity{};
        XrTime display_time = 0;
        bool have_pose = false;
        bool have_velocity = false;
        bool eyes_positioned = false;
        bool have_gaze = false;
        XrPosef gaze_pose{};
    };
    // Samples a fresh mid-period pose at predicted_display_time + elapsed_since_wake_ns
    // without disturbing the current OpenXR frame state (call only from the OpenXR thread).
    bool SamplePoseAtElapsedNs(int64_t elapsed_since_wake_ns, TrackedPoseSnapshot& out);

        // Releases every acquired eye and submits the layers via xrEndFrame.
        bool EndFrame(bool rendered);

    bool IsRunning() const { return running_; }
    bool session_focused() const { return session_focused_; }
    void SetHandTrackingMode(HandTrackingMode mode) { trackers_.SetHandTrackingMode(mode); }
    HandTrackingMode hand_tracking_mode() const { return trackers_.hand_tracking_mode(); }
    bool has_hand_tracking_packet() const { return has_hand_tracking_packet_; }
    const HandTrackingPacket& hand_tracking_packet() const { return hand_tracking_packet_; }
    const XrTrackerManager::HandAimPoseState& GetHandAimState(int hand_index) const {
        return trackers_.hand_aim_state(hand_index);
    }
    bool session_lost() const { return logged_pump_fail_; }
    void RegisterWorkerThread(uint32_t tid);
    bool RegisterRealtimeThread(uint32_t tid);
    void SetQueueMutex(std::mutex* queue_mutex) { queue_mutex_ = queue_mutex; }
    void Shutdown();

    // Height to add to the reported pose so it is floor-relative. Zero when the runtime gave
    // a calibrated floor origin; auto-calibrated for LOCAL or YVR's ~0.82 m floor quirk, or
    // anchored to the user's explicit target height (standing/seated) on connect & recenter.
    float floor_height_offset() const { return floor_offset_; }
    int floor_target_cm() const { return floor_target_cm_; }
    const char* reference_space_name() const {
        return reference_space_kind_ == 0 ? "STAGE"
             : (reference_space_kind_ == 1 ? "LOCAL_FLOOR" : "LOCAL");
    }
    // Returns the live eye height (meters) that Auto floor mode (floor_target_cm == 0)
    // would report to SteamVR right now, or 0.0f when no valid head pose is available.
    float PreviewAutoEyeHeightMeters() const {
        if (!have_pose) return 0.0f;
        const float raw_y = head_pose.position.y;
        float h = raw_y;
        if (!space_is_floor_) {
            h = (floor_target_cm_ == 0) ? (raw_y + floor_offset_) : kNominalStandingHeight;
        } else if (is_yvr_runtime_) {
            h = (floor_target_cm_ == 0)
                ? (raw_y + floor_offset_)
                : (raw_y + ComputeYvrAutoFloorOffset(raw_y, have_last_stage_y_, last_stage_y_, kNominalStandingHeight));
        }
        return (std::isfinite(h) && h > 0.05f && h < 4.0f) ? h : 0.0f;
    }
    // One-shot OpenXR STAGE eye-height probe for stream-start diagnostics (render thread only).
    bool ProbeStageHeightMeters(float& out_stage_y) const;
    void set_floor_target_cm(int cm) { floor_target_cm_ = cm; floor_calibrated_ = false; }
    void set_yvr_device_hint(bool is_yvr) { if (is_yvr) { yvr_hint_ = true; is_yvr_runtime_ = true; } }
    bool has_local_floor() const { return has_local_floor_; }
    bool has_valve_frame_controller() const { return has_valve_frame_controller_; }
    const DeviceTraits& device_traits() const { return traits_; }
    void RefreshActiveInteractionProfile() {
        const std::string p = input_.QueryActiveInteractionProfile();
        if (!p.empty()) traits_.active_interaction_profile = p;
    }
    void ApplyHaptic(int hand, float duration_s, float frequency_hz, float amplitude) {
        input_.ApplyHaptic(hand, duration_s, frequency_hz, amplitude);
    }

    using HandState = XrHandState;
    const HandState& hand(int index) const { return input_.hand(index); }

    // Latest head pose, for the tracking uplink. Valid after WaitForFrame.
    XrPosef head_pose{};
    bool have_pose = false;
    // Latest eye gaze pose in VIEW (head) space from XR_EXT_eye_gaze_interaction (or social eye fallback).
    XrPosef gaze_pose{};
    bool have_gaze = false;
    bool supports_eye_gaze() const { return tracker_caps_.supports_eye_gaze; }
    const FaceEyeSample& face_eye() const { return face_eye_; }

    // Everything the PC needs to render this frame's view: pose, the velocities SteamVR
    // extrapolates with, and the headset's real optics. Filled by WaitForFrame from the
    // same xrLocateViews call that positions the eyes, so the sample and the presented
    // image agree on which pose they describe.
    //
    // fov is eye 0's, in OpenXR's convention (left/down negative). predicted_display_time
    // is the headset-clock time the frame is intended for, in nanoseconds.
    XrFovf head_fov{};
    // Per-eye optics. Real headsets are asymmetric (the nose side is narrower), so mirroring
    // one eye's angles onto both makes the two projections inconsistent with the poses they
    // were rendered from, which reads as wrong depth rather than as a flat image.
    XrFovf eye_fov[2]{};
        // Each eye's own position in the reference space, from XrView.pose. The gap between them
        // is the headset's real stereo baseline; sending it means the PC never has to assume an
        // IPD, and on a headset whose eyes are not symmetric about the head it is the only
        // correct source. A runtime that does not position views leaves this false.
        XrVector3f eye_position[2]{};
        bool eyes_positioned = false;
        // Each eye's full view pose, not just its position: the layer must be submitted at the
        // pose the image was rendered for, which includes orientation.
        XrPosef eye_view(int index) const { return views_[index].pose; }

    /// <summary>Increments whenever the runtime moves the tracking space (a recenter).</summary>
    uint64_t space_generation() const { return space_generation_; }

        /// <summary>
        /// Sets the pose the next layer should be submitted at: the one the image was rendered
        /// for, not the live head pose. Cleared by EndFrame so a frame with no known pose falls
        /// back to the live views rather than reusing a stale one.
        /// </summary>
        void SetLayerPose(const XrPosef views[2], const XrFovf fov[2]) {
            for (int i = 0; i < 2; i++) { layer_pose_[i] = views[i]; layer_fov_[i] = fov[i]; }
            have_layer_pose_ = true;
        }
        // Rendered pose of the frame whose periphery texture is currently displayed. Set only
        // when a focus-only present reuses the previous frame's periphery; cleared by EndFrame.
        void SetPeriphLayerPose(const XrPosef views[2], const XrFovf fov[2]) {
            for (int i = 0; i < 2; i++) { periph_layer_pose_[i] = views[i]; periph_layer_fov_[i] = fov[i]; }
            have_periph_layer_pose_ = true;
        }
        // Which reference space won: 0 STAGE, 1 LOCAL_FLOOR, 2 LOCAL. Logged so a height problem
        // can be attributed to the origin rather than guessed at.
        int reference_space_kind_ = 2;
    // True when the chosen origin is at the floor, so no standing-height offset is needed.
    bool space_is_floor_ = false;
    // Bumped whenever the runtime moves the tracking space. Poses recorded before a bump are
    // in the old space and must not be used to place a layer.
    uint64_t space_generation_ = 0;
    bool is_yvr_runtime_ = false;
    bool yvr_hint_ = false;
    DeviceTraits traits_;
    int floor_target_cm_ = 0;
    float floor_offset_ = 0.0f;
    bool floor_calibrated_ = false;
    bool floor_recenter_pending_ = false;
    uint64_t last_floor_space_gen_ = 0;
    float last_floor_raw_y_ = 0.0f;
    bool have_last_floor_raw_y_ = false;
    float last_stage_y_ = 0.0f;
    bool have_last_stage_y_ = false;
    bool logged_stage_diag_ = false;
    bool was_stopping_ = false;
    bool yvr_resume_floor_log_pending_ = false;
    // The pose the current frame's image was rendered for, when known. See SetLayerPose.
    XrPosef layer_pose_[2]{};
    XrFovf layer_fov_[2]{};
    bool have_layer_pose_ = false;
    XrPosef periph_layer_pose_[2]{};
    XrFovf periph_layer_fov_[2]{};
    bool have_periph_layer_pose_ = false;
    XrVector3f linear_velocity{};
    XrVector3f angular_velocity{};
    bool have_velocity = false;
    XrTime predicted_display_time = 0;
    // The headset's real display period, from xrWaitFrame. SteamVR must be paced at this rate,
    // not at a configured guess: the headset can be set to 80 Hz while the driver assumes 90,
    // and the mismatch shows up as a wrong refresh rate in SteamVR and uneven frame pacing.
    XrDuration predicted_display_period = 0;
    /// <summary>The headset's refresh rate in Hz, or 0 before a valid frame period is known.</summary>
    float refresh_hz() const {
        if (predicted_display_period > 0) {
            const float hz = 1e9f / float(predicted_display_period);
            if (hz >= 50.0f && hz <= 240.0f) return hz;
        }
        if (current_refresh_hz_ >= 50.0f && current_refresh_hz_ <= 240.0f) {
            return current_refresh_hz_;
        }
        return 0.0f;
    }
    std::vector<int> supported_refresh_rates() const {
        std::lock_guard<std::mutex> lk(supported_refresh_rates_mu_);
        return supported_refresh_rates_;
    }
    bool refresh_rates_enumerated() const {
        std::lock_guard<std::mutex> lk(supported_refresh_rates_mu_);
        return refresh_rates_enumerated_;
    }

private:
    std::unique_lock<std::mutex> LockQueue() {
        return queue_mutex_ ? std::unique_lock<std::mutex>(*queue_mutex_) : std::unique_lock<std::mutex>{};
    }

    bool CreateSwapchains(std::string& error);
    bool CreateInputActions(std::string& error);
    void SyncActions();
    std::string InteractionProfileName() const { return traits_.active_interaction_profile; }

    std::mutex* queue_mutex_ = nullptr;
    XrInputManager input_;
    XrTrackerManager trackers_;
    XrTrackerCaps tracker_caps_{};
    HandTrackingPacket hand_tracking_packet_{};
    bool has_hand_tracking_packet_ = false;

    XrInstance instance_ = XR_NULL_HANDLE;
    XrSystemId system_id_ = XR_NULL_SYSTEM_ID;
    XrSession session_ = XR_NULL_HANDLE;
    XrSpace reference_space_ = XR_NULL_HANDLE;
    XrSpace view_space_ = XR_NULL_HANDLE;
    bool has_local_floor_ = false;
    bool has_perf_settings_ = false;
    PFN_xrPerfSettingsSetPerformanceLevelEXT perf_settings_set_level_ = nullptr;
    bool perf_level_focused_ = true;
    bool thermal_gpu_stepped_down_ = false;
    PerfLevelState perf_state_{};
    PerfTier applied_perf_tier_ = PerfTier::LobbyLow;
    bool perf_tier_applied_ = false;
    void UpdatePerformanceLevels(bool focused);
    bool has_thread_settings_ = false;
    bool has_layer_settings_ = false;
    bool has_display_refresh_rate_ = false;
    bool has_fb_foveation_ = false;
    bool has_fb_foveation_config_ = false;
    bool has_fb_foveation_vulkan_ = false;
    bool has_fb_swapchain_update_ = false;
    bool has_fb_space_warp_ = false;
    uint32_t sw_mv_width_ = 0;
    uint32_t sw_mv_height_ = 0;
    XrSwapchain sw_mv_swapchain_[2] = {XR_NULL_HANDLE, XR_NULL_HANDLE};
    XrSwapchain sw_depth_swapchain_[2] = {XR_NULL_HANDLE, XR_NULL_HANDLE};
    std::vector<XrSwapchainImageVulkanKHR> sw_mv_images_[2];
    std::vector<VkImageView> sw_mv_views_[2];
    std::vector<XrSwapchainImageVulkanKHR> sw_depth_images_[2];
    bool sw_frame_acquired_[2] = {false, false};
    bool reproj_runtime_active_ = false;
    XrPosef reproj_app_space_delta_pose_{{0.0f, 0.0f, 0.0f, 1.0f}, {0.0f, 0.0f, 0.0f}};
    bool has_vk_fdm_ = false;
    bool has_foveation_fdm_ = false;
    bool has_nonsub_fdm_ = false;
    bool has_convert_timespec_ = false;
    bool has_valve_frame_controller_ = false;
    bool interaction_profile_dirty_ = false;

    FaceEyeSample face_eye_{};
#ifdef __ANDROID__
    PFN_xrSetAndroidApplicationThreadKHR set_thread_fn_ = nullptr;
#endif
    PFN_xrConvertTimespecTimeToTimeKHR convert_timespec_to_time_ = nullptr;
    PFN_xrEnumerateDisplayRefreshRatesFB enumerate_refresh_rates_fb_ = nullptr;
    PFN_xrGetDisplayRefreshRateFB get_refresh_rate_fb_ = nullptr;
    PFN_xrRequestDisplayRefreshRateFB request_refresh_rate_fb_ = nullptr;
    PFN_xrCreateFoveationProfileFB create_foveation_profile_fb_ = nullptr;
    PFN_xrDestroyFoveationProfileFB destroy_foveation_profile_fb_ = nullptr;
    PFN_xrUpdateSwapchainFB update_swapchain_fb_ = nullptr;
    XrFoveationProfileFB foveation_profile_ = XR_NULL_HANDLE;
    float pending_refresh_hz_ = 0.0f;
    float current_refresh_hz_ = 0.0f;
    bool queried_auto_refresh_rate_ = false;
    mutable std::mutex supported_refresh_rates_mu_;
    std::vector<float> supported_refresh_rates_raw_;
    std::vector<int> supported_refresh_rates_;
    bool refresh_rates_enumerated_ = false;
    int refresh_enum_attempts_ = 0;
    FovAngles last_stable_fov_[2]{};
    bool has_stable_fov_[2]{};
    int refresh_attempts_ = 0;
    bool EnsureSupportedRefreshRatesEnumerated();
    void ApplyPendingRefreshRate();
    void ReadHands();
    bool logged_yvr_velocity_fix_ = false;
    // Fallback eye height above the floor when only a head-relative or uncalibrated origin is available.
    static constexpr float kNominalStandingHeight = 1.65f;
    XrViewConfigurationType view_config_ = XR_VIEW_CONFIGURATION_TYPE_PRIMARY_STEREO;
    std::vector<XrView> views_;
    std::vector<XrViewConfigurationView> config_views_;
    XrEye eyes_[2];
    XrEye focus_eyes_[2];
    XrEye hud_quad_{};
    XrEye lobby_quad_{};
    XrEye lobby_reticle_quad_[2]{};
    uint32_t max_layer_count_ = 1;
    bool focus_layer_supported_ = false;
    bool hud_layer_supported_ = false;
    bool lobby_layer_supported_ = false;
    bool lobby_quad_has_transfer_dst_ = false;
    bool lobby_reticle_supported_ = false;
    uint32_t eye_count_ = 0;
        int64_t swapchain_format_ = 0;

        VkInstance vk_instance_ = VK_NULL_HANDLE;
    VkDevice device_ = VK_NULL_HANDLE;
    VkPhysicalDevice physical_ = VK_NULL_HANDLE;
    VkQueue queue_ = VK_NULL_HANDLE;
    uint32_t queue_family_ = 0;
    VkCommandPool cmd_pool_ = VK_NULL_HANDLE;
    VkCommandBuffer cmd_ = VK_NULL_HANDLE;

        // Vulkan enable2 entry points (loaded by name from the instance).
        PFN_xrGetVulkanGraphicsRequirements2KHR get_vk_requirements2_ = nullptr;
        PFN_xrCreateVulkanInstanceKHR create_vk_instance_ = nullptr;
        PFN_xrGetVulkanGraphicsDevice2KHR get_vk_device2_ = nullptr;
        PFN_xrCreateVulkanDeviceKHR create_vk_device_ = nullptr;

        // The CreateInfos passed to OpenXR must outlive the device (the codec keeps pointers).
        VkApplicationInfo vk_app_info_{};
        VkInstanceCreateInfo vk_instance_info_{};
        VkDeviceCreateInfo vk_device_info_{};
        VkDeviceQueueCreateInfo vk_queue_info_{};
        float vk_queue_priority_ = 0.0f;
        VkPhysicalDeviceFeatures2 vk_features2_{};
        VkPhysicalDeviceVulkan11Features vk11_features_{};
        VkPhysicalDeviceVulkan12Features vk12_features_{};
        VkPhysicalDeviceVulkan13Features vk13_features_{};
        VkPhysicalDevice16BitStorageFeatures vk_16bit_features_{};
        VkPhysicalDevice8BitStorageFeaturesKHR vk_8bit_features_{};
        VkPhysicalDeviceShaderFloat16Int8FeaturesKHR vk_fp16_int8_features_{};
        VkPhysicalDeviceTimelineSemaphoreFeaturesKHR vk_timeline_features_{};
        VkPhysicalDeviceSynchronization2FeaturesKHR vk_sync2_features_{};
        VkPhysicalDeviceSubgroupSizeControlFeaturesEXT vk_subgroup_features_{};
        VkPhysicalDeviceFragmentDensityMapFeaturesEXT vk_fdm_features_{};
        VkPhysicalDeviceSamplerYcbcrConversionFeatures vk_ycbcr_features_{};
        bool supports_ahb_ycbcr_ = false;
        bool supports_dmabuf_ycbcr_ = false;
        bool supports_foreign_queue_ = false;
        std::vector<const char*> vk_device_extensions_;

    bool running_ = false;
    bool session_ready_ = false;
    bool session_focused_ = false;
        bool logged_pump_fail_ = false;
        bool logged_not_running_ = false;
        bool logged_first_render_ = false;
        bool logged_copy_ok_ = false;
        bool logged_copy_fail_ = false;

        // State for the split frame API (WaitForFrame / AcquireEye / EndFrame).
        double wait_ms_ = 0.0;
        double wake_slack_ms_ = -1.0;
        double predicted_display_steady_ms_ = 0.0;
        bool logged_slack_clock_ = false;
        XrViewStateFlags view_state_flags_ = 0;
        XrFrameState frame_state_{XR_TYPE_FRAME_STATE};
        XrCompositionLayerProjectionView proj_views_[2]{};
        XrSwapchainSubImage sub_images_[2]{};
        XrCompositionLayerProjection layer_{XR_TYPE_COMPOSITION_LAYER_PROJECTION};
        XrCompositionLayerSettingsFB layer_settings_{XR_TYPE_COMPOSITION_LAYER_SETTINGS_FB};
        XrCompositionLayerProjectionView focus_proj_views_[2]{};
        XrSwapchainSubImage focus_sub_images_[2]{};
        XrCompositionLayerProjection layer_focus_{XR_TYPE_COMPOSITION_LAYER_PROJECTION};
        XrCompositionLayerSettingsFB layer_focus_settings_{XR_TYPE_COMPOSITION_LAYER_SETTINGS_FB};
        uint32_t focus_rect_w_[2]{};
        uint32_t eye_layer_rect_w_[2]{};
        uint32_t eye_layer_rect_h_[2]{};
        uint32_t focus_rect_h_[2]{};
        float focus_uv_[2][4]{};
        bool focus_frame_acquired_[2]{};
        bool focus_layer_active_ = false;
        bool logged_focus_layer_ok_ = false;
        XrCompositionLayerQuad layer_hud_{XR_TYPE_COMPOSITION_LAYER_QUAD};
        bool hud_quad_frame_acquired_ = false;
        bool hud_quad_has_image_ = false;
        bool hud_layer_active_ = false;
        bool logged_hud_layer_ok_ = false;
        XrCompositionLayerQuad layer_lobby_{XR_TYPE_COMPOSITION_LAYER_QUAD};
        XrCompositionLayerSettingsFB layer_lobby_settings_{XR_TYPE_COMPOSITION_LAYER_SETTINGS_FB};
        XrPosef lobby_pose_{};
        XrExtent2Df lobby_size_{};
        bool lobby_quad_frame_acquired_ = false;
        bool lobby_quad_has_image_ = false;
        bool lobby_layer_active_ = false;
        bool lobby_layer_settings_supported_ = true;
        bool logged_lobby_layer_ok_ = false;
        XrCompositionLayerQuad layer_lobby_reticle_[2]{};
        XrPosef lobby_reticle_pose_[2]{};
        XrExtent2Df lobby_reticle_size_[2]{};
        uint32_t lobby_reticle_style_[2]{};
        uint32_t lobby_reticle_count_ = 0;
        bool lobby_reticle_frame_acquired_[2]{};
        bool lobby_reticle_has_image_[2]{};
        std::atomic<uint64_t> layer_flags_{0};
        uint32_t frame_image_index_[2]{};
        bool frame_acquired_[2]{};
        uint32_t acquired_count_ = 0;
        bool frame_open_ = false;
        bool acquired_any_ = false;
        bool logged_endframe_detail_ = false;
        bool logged_endframe_ok_ = false;
};

} // namespace pyrolinkvr