#pragma once

#include "blitter_d3d11.h"
#include "pose_state.h"
#include "void_hand_renderer_d3d11.h"
#include "vr_config.h"

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <functional>
#include <map>
#include <mutex>
#include <thread>

namespace pyrolinkvr::bridge {

class DirectMode final : public vr::IVRDriverDirectModeComponent {
public:
    static constexpr int kTargets = 3;

    DirectMode(ID3D11Device* device, ID3D11DeviceContext* context, const Config& config,
               PoseState* pose, FramePublisher* publisher, Blitter* blitter,
               ID3D11Texture2D** targets, ID3D11RenderTargetView** views,
               ID3D11Texture2D** staging);

    void ensure_targets(uint32_t eye_width, uint32_t eye_height);
    void CreateSwapTextureSet(uint32_t pid, const SwapTextureSetDesc_t* desc,
                              SwapTextureSet_t* out) override;
    void DestroySwapTextureSet(vr::SharedTextureHandle_t handle) override;
    void DestroyAllSwapTextureSets(uint32_t pid) override;
    void GetNextSwapTextureSetIndex(vr::SharedTextureHandle_t[2], uint32_t (*indices)[2]) override;
    void SubmitLayer(const SubmitLayerPerEye_t (&per_eye)[2]) override;
    void Present(vr::SharedTextureHandle_t sync_texture) override;
    void PostPresent(const Throttling_t*) override;
    void GetFrameTiming(vr::DriverDirectMode_FrameTiming* timing) override;

    void set_post_present_wait(std::function<void()> wait_fn) {
        std::lock_guard<std::mutex> lock(post_present_mutex_);
        post_present_wait_ = std::move(wait_fn);
    }

    void set_max_eye_height(uint32_t max_h) {
        max_eye_height_.store(max_h, std::memory_order_relaxed);
    }

    void start_publish_thread();
    void stop_publish_thread();

    uint64_t frames() const { return frames_.load(std::memory_order_relaxed); }
    uint64_t compositor_presents() const { return compositor_presents_.load(std::memory_order_relaxed); }
    uint64_t published() const { return published_.load(); }
    uint64_t pose_matched() const { return pose_matched_.load(); }
    uint64_t pose_missed() const { return pose_missed_.load(); }
    float pose_to_submit_ms() const { return float(last_pose_to_sub_10us_.load(std::memory_order_relaxed)) * 0.01f; }
    float submit_to_present_ms() const { return float(last_sub_to_pres_10us_.load(std::memory_order_relaxed)) * 0.01f; }
    float vsync_to_submit_ms() const { return float(last_vsync_to_sub_10us_.load(std::memory_order_relaxed)) * 0.01f; }
    float pose_lag_ms() const { return float(last_pose_lag_10us_.load(std::memory_order_relaxed)) * 0.01f; }
    uint32_t pose_lag_ids() const { return last_pose_lag_ids_.load(std::memory_order_relaxed); }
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
    void publish_loop();
    void release_zero_copy();
    struct CachedOpenedHandle {
        ID3D11Texture2D* texture = nullptr;
        uint64_t last_used_frame = 0;
    };
    static constexpr size_t kMaxOpenedHandles = 64;
    static constexpr uint64_t kOpenedHandleMaxIdleFrames = 120;
    ID3D11Texture2D* shared_texture(HANDLE handle);
    void prune_stale_opened_handles(uint64_t current_frame);
    uint32_t texture_pid(HANDLE handle) const;
    static double relative_yaw_deg(const vr::HmdMatrix34_t& a, const vr::HmdMatrix34_t& b);

    struct LayerSig {
        uint32_t w = 0, h = 0, fmt = 0, pid = 0;
        float u0 = 0, u1 = 0, v0 = 0, v1 = 0;
        float p00 = 0, p11 = 0, p02 = 0, p12 = 0;
        bool operator!=(const LayerSig& o) const;
    };

    bool should_log_layer_state(int layers);
    bool sample_center_pixel(ID3D11Texture2D* tex, const vr::VRTextureBounds_t& bounds, uint8_t out[4]);
    void log_submitted_layers(int layers);

    ID3D11Device* device_;
    ID3D11DeviceContext* context_;
    Config config_;
    PoseState* pose_;
    FramePublisher* publisher_;
    Blitter* blitter_;
    VoidHandRenderer void_hand_renderer_;
    ID3D11Texture2D** targets_;
    ID3D11RenderTargetView** views_;
    ID3D11Texture2D** staging_;
    uint32_t eye_width_ = 0, eye_height_ = 0;
    uint32_t rendered_eye_width_ = 0, rendered_eye_height_ = 0;
    std::atomic<uint32_t> max_eye_height_{0};
    uint32_t last_scene_pid_ = 0;
    uint32_t compositor_pid_ = 0;
    uint32_t latched_game_pid_ = 0;
    uint32_t latched_game_eye_w_ = 0;
    uint32_t latched_game_eye_h_ = 0;
    std::mutex mutex_;
    std::map<HANDLE, std::pair<TextureSet*, int>> sets_;
    std::map<HANDLE, CachedOpenedHandle> opened_handles_;
    ID3D11Texture2D* probe_staging_ = nullptr;
    DXGI_FORMAT probe_format_ = DXGI_FORMAT_UNKNOWN;
    SubmitLayerPerEye_t submitted_layers_[16][2] = {};
    int layers_ = 0;
    int target_index_ = 0;
    std::atomic<uint64_t> frames_{0};
    std::atomic<uint64_t> compositor_presents_{0};
    uint64_t frame_pose_id_ = 0;
    uint64_t frame_pose_recv_us_ = 0;
    uint64_t submit_time_us_ = 0;
    bool logged_bounds_ = false;
    vr::VRTextureBounds_t last_bounds_[2] = {};
    int last_logged_layers_ = 0;
    LayerSig last_layer_sigs_[4][2] = {};
    double last_layer_dyaw_[4] = {};
    double last_layer_l0_dyaw_[4][2] = {};
    // (layer_sample_tick_ / last_l1_opaque_ removed: no periodic Present() GPU readback)
    bool logged_missing_eye_ = false;
    bool logged_no_eyes_ = false;
    bool logged_void_hands_ = false;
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
    std::mutex post_present_mutex_;
    std::function<void()> post_present_wait_;
    std::condition_variable publish_cv_;
    std::thread publish_thread_;
    bool publish_running_ = false;
    bool have_pending_ = false;
    std::atomic<bool> fallback_busy_{false};
    int pending_slot_ = -1;
    uint64_t pending_frame_ = 0, pending_pose_ = 0, pending_submit_us_ = 0, pending_fence_value_ = 0;
    uint32_t pending_game_eye_w_ = 0, pending_game_eye_h_ = 0;
    bool pending_is_dup_ = false;
    uint64_t overwritten_ = 0;
    std::atomic<uint64_t> published_{0};
    std::atomic<uint64_t> pose_matched_{0};
    std::atomic<uint64_t> pose_missed_{0};
    std::atomic<uint32_t> last_pose_to_sub_10us_{0};
    std::atomic<uint32_t> last_sub_to_pres_10us_{0};
    std::atomic<uint32_t> last_vsync_to_sub_10us_{0};
    std::atomic<uint32_t> last_pose_lag_10us_{0};
    std::atomic<uint32_t> last_pose_lag_ids_{0};
    std::atomic<uint32_t> game_gpu_10us_{UINT32_MAX};
    std::atomic<bool> full_rate_presents_{false};
    uint64_t last_matched_pose_id_ = 0;
    HANDLE target_handles_[kTargets] = {};
    IDXGIKeyedMutex* target_mutexes_[kTargets] = {};
    ID3D11Query* target_queries_[kTargets] = {};
    ID3D11Device5* d3d_device5_ = nullptr;
    ID3D11DeviceContext4* d3d_context4_ = nullptr;
    ID3D11Fence* d3d_fence_ = nullptr;
    HANDLE fence_handle_ = nullptr;
    uint64_t fence_value_ = 0;
    bool fence_sync_ = false;
    bool zero_copy_ = false;
    uint64_t acquire_sync_timeout_count_ = 0;
    std::chrono::steady_clock::time_point last_acquire_timeout_log_{};
};

} // namespace pyrolinkvr::bridge
