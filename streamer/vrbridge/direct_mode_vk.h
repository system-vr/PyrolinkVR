#pragma once

#include "blitter_vk.h"
#include "frame_publisher.h"
#include "pose_state.h"
#include "vr_config.h"

#include <openvr_driver.h>

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

namespace pyrolinkvr::bridge {

class DirectMode final : public vr::IVRDriverDirectModeComponent {
public:
    static constexpr int kTargets = 3;

    DirectMode(VkBlitter* blitter, const Config& config, PoseState* pose, FramePublisher* publisher);
    ~DirectMode();

    void ensure_targets(uint32_t eye_width, uint32_t eye_height);
    void CreateSwapTextureSet(uint32_t pid, const SwapTextureSetDesc_t* desc,
                              SwapTextureSet_t* out) override;
    void DestroySwapTextureSet(vr::SharedTextureHandle_t handle) override;
    void DestroyAllSwapTextureSets(uint32_t pid) override;
    void GetNextSwapTextureSetIndex(vr::SharedTextureHandle_t[2], uint32_t (*indices)[2]) override;
    void SubmitLayer(const SubmitLayerPerEye_t (&per_eye)[2]) override;
    void Present(vr::SharedTextureHandle_t sync_texture) override;
    void PostPresent(const Throttling_t*) override {}
    void GetFrameTiming(vr::DriverDirectMode_FrameTiming* timing) override;

    void set_max_eye_height(uint32_t max_h) {
        max_eye_height_.store(max_h, std::memory_order_relaxed);
    }

    void start_publish_thread();
    void stop_publish_thread();

    uint64_t frames() const { return frames_; }
    uint64_t compositor_presents() const { return frames_; }
    uint64_t published() const { return published_.load(); }
    uint64_t pose_matched() const { return pose_matched_.load(); }
    uint64_t pose_missed() const { return pose_missed_.load(); }
    void set_game_gpu_ms(float gpu_ms) {
        if (gpu_ms >= 0.0f && std::isfinite(gpu_ms)) {
            const float clamped = (std::min)(gpu_ms, 655.35f);
            game_gpu_10us_.store(static_cast<uint32_t>(std::lround(clamped * 100.0f)),
                                 std::memory_order_relaxed);
        }
    }
    void set_full_rate_presents(bool full_rate) {
        full_rate_presents_.store(full_rate, std::memory_order_relaxed);
    }
    uint64_t overwritten() const {
        std::lock_guard<std::mutex> lock(const_cast<std::mutex&>(publish_mutex_));
        return overwritten_;
    }

private:
    std::atomic<uint32_t> max_eye_height_{0};
    std::atomic<bool> full_rate_presents_{false};
    struct VkSwapSet {
        uint32_t pid = 0;
        vr::SharedTextureHandle_t handles[3] = {};
        VkImportedImage images[3] = {};
    };

    void publish_loop();
    void target_socket_loop();
    void start_target_socket();
    void stop_target_socket();
    VkImportedImage* shared_texture(vr::SharedTextureHandle_t handle);
    uint32_t texture_pid(vr::SharedTextureHandle_t handle) const;

    VkBlitter* blitter_;
    Config config_;
    PoseState* pose_;
    FramePublisher* publisher_;
    VkExportedTarget targets_[kTargets] = {};
    uint32_t eye_width_ = 0, eye_height_ = 0;
    uint32_t rendered_eye_width_ = 0, rendered_eye_height_ = 0;
    uint32_t compositor_pid_ = 0;
    uint32_t latched_game_pid_ = 0;
    uint32_t latched_game_eye_w_ = 0;
    uint32_t latched_game_eye_h_ = 0;
    std::mutex mutex_;
    std::map<vr::SharedTextureHandle_t, std::pair<VkSwapSet*, int>> sets_;
    std::map<vr::SharedTextureHandle_t, VkImportedImage> opened_handles_;
    SubmitLayerPerEye_t submitted_layers_[16][2] = {};
    int layers_ = 0;
    int target_index_ = 0;
    uint64_t frames_ = 0;
    uint64_t frame_pose_id_ = 0;
    uint64_t submit_time_us_ = 0;
    uint64_t fence_value_ = 0;
    bool logged_bounds_ = false;
    vr::VRTextureBounds_t last_bounds_[2] = {};
    bool logged_missing_eye_ = false;
    bool logged_no_eyes_ = false;
    bool logged_pose_match_ = false;
    static constexpr int kMaxSubmittedLayers = 16;
    struct PublishedLayerIdentity {
        vr::SharedTextureHandle_t left_handle = 0;
        vr::SharedTextureHandle_t right_handle = 0;
        vr::VRTextureBounds_t left_bounds = {};
        vr::VRTextureBounds_t right_bounds = {};
    };
    int prev_pub_layers_ = 0;
    uint64_t prev_pub_pose_id_ = 0;
    bool has_prev_pub_ = false;
    PublishedLayerIdentity prev_pub_layer_id_[kMaxSubmittedLayers] = {};

    std::mutex publish_mutex_;
    std::condition_variable publish_cv_;
    std::thread publish_thread_;
    std::atomic<bool> publish_running_{false};
    bool have_pending_ = false;
    std::atomic<bool> fallback_busy_{false};
    int pending_slot_ = -1;
    bool pending_is_zero_copy_ = false;
    uint64_t pending_frame_ = 0, pending_pose_ = 0, pending_submit_us_ = 0, pending_fence_value_ = 0;
    uint32_t pending_game_eye_w_ = 0, pending_game_eye_h_ = 0;
    bool pending_is_dup_ = false;
    uint64_t overwritten_ = 0;
    std::atomic<uint64_t> published_{0};
    std::atomic<uint64_t> pose_matched_{0};
    std::atomic<uint64_t> pose_missed_{0};
    std::atomic<uint32_t> game_gpu_10us_{UINT32_MAX};
    std::vector<uint8_t> publish_scratch_;

    int listen_fd_ = -1;
    std::string socket_path_;
    std::thread socket_thread_;
    std::atomic<bool> socket_running_{false};
    std::atomic<int> zero_copy_clients_{0};
};

} // namespace pyrolinkvr::bridge
