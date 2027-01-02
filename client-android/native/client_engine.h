// PyrolinkVR client engine: orchestrates the encrypted UDP transport, codec decoders,
// Vulkan presenter, audio pipelines, in-VR lobby, HUD, and OpenXR session loop.
//
// A background RX thread drains/decrypts UDP datagrams and reassembles frame views, a
// dedicated decode worker thread consumes complete frames and records GPU decode commands into
// its own Vulkan command pool, and the OpenXR render thread draws and presents decoded frames.
// Head/eye poses, velocities, gaze, and headset optics are uploaded on Tracking every display
// period and mid-period so the PC driver extrapolates accurately for the target display time.
#pragma once

#include "client_status.h"
#include "presenter.h"
#include "vortex_renderer.h"
#include "transport.h"
#include "audio/audio_capturer.h"
#include "audio/audio_player.h"
#include "audio/vortex_audio.h"
#include "decode/decode_worker.h"
#include "decode/mediacodec_tuning.h"
#include "hud/hud_controller.h"
#include "lobby/lobby_presenter.h"
#include "net/feedback_sender.h"
#include "net/wifi_telemetry.h"
#include "openxr/xr_session.h"
#include "speedtest/speed_test_worker.h"
#include "tracking/tracking_uplink.h"

#include <vulkan/vulkan.h>
#include "decode/video_decoder.h"
#include <netinet/in.h>
#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <cstring>
#include <deque>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace pyrolinkvr {

struct ClientStats {
    uint64_t datagrams = 0;
    uint64_t rejected = 0;
    uint64_t frames_decoded = 0;
    uint64_t frames_presented = 0;
    uint64_t frames_dropped = 0;
    uint64_t frames_repeated = 0;   // display-rate presents with no new frame from the PC
    uint64_t tracking_sent = 0;
    uint64_t tracking_failed = 0;
    double decode_ms = 0;
    double present_ms = 0;
    double frame_cost_ms = 0;
    // Where the frame's time goes on this side, in the order it happens. The PC logs its own
    // stages; without these the total cannot be split between the network, the decoder and
    // the wait for the next display period, which is what a "low FPS" report needs.
    double assemble_ms = 0;      // reassembling fragments into a complete frame
    double submit_ms = 0;        // GPU draw + submit + wait for completion
    double wait_ms = 0;          // xrWaitFrame: blocking until the next display period
    double interval_ms = 0;      // the headset's display period, so the budget is explicit
    double repeat_percent = 0;   // presents with no new frame: the reprojection rate
    double fps = 0;          // rate of NEW frames arriving from the PC
    double present_fps = 0;  // display-rate loop, independent of stream arrival
    std::string state = "idle";
    std::string last_error;
};

class ClientEngine {
public:
    // Begins connecting on a background thread and returns immediately — the handshake
    // and OpenXR init must never run on the UI thread (a blocked handshake would ANR and
    // the system would kill the app). Progress and failures are reported via GetStats:
    // state goes connecting -> streaming, or -> error with last_error set.
    // application_vm / application_activity are the app's JavaVM and Activity, required
    // by the Android OpenXR loader.
    void Start(const std::string& host_ip, int port, void* application_vm,
               void* application_activity, int req_height = 0, int req_refresh_hz = 0);
    void StartLobby(const std::string& host_ip, int port, void* application_vm,
                    void* application_activity, int req_height = 0, int req_refresh_hz = 0,
                    bool auto_connect = false);
    void ConnectFromLobby(const std::string& host_ip, int port,
                          int req_height, int req_refresh_hz, int floor_target_cm);
    void CancelPendingConnect() { cancel_connect_requested_.store(true, std::memory_order_release); }
    void RecenterLobby();
    void UpdateLobbyPixels(const uint8_t* rgba, size_t byte_len);

    using LobbyInputState = LobbyPresenter::InputState;
    LobbyInputState GetLobbyInput() const;

    using SpeedTestStats = SpeedTestWorker::Stats;
    void StartSpeedTest(const std::string& host_ip, int port, int duration_ms = SpeedTestWorker::kDefaultDurationMs, int max_mbps = SpeedTestWorker::kDefaultMaxMbps);
    void StopSpeedTest(bool exit_ui_mode = true);
    SpeedTestStats GetSpeedTestStats() const;

    void SetFloorTargetCm(int cm) { floor_target_cm_ = cm; xr_.set_floor_target_cm(cm); }
    void SetYvrDeviceHint(bool is_yvr) { xr_.set_yvr_device_hint(is_yvr); }
    void SetEthernetHint(bool active) { ethernet_hint_.store(active, std::memory_order_relaxed); }
    void SetWifiStats(int freq_mhz, int link_mbps) {
        wifi_freq_mhz_.store(freq_mhz, std::memory_order_relaxed);
        wifi_link_mbps_.store(link_mbps, std::memory_order_relaxed);
    }
    void SetWifiStatsV2(int freq_mhz, int link_mbps, int rssi_dbm, int rx_mbps, int tx_mbps);
    void SetBatteryStats(int headset_pct, bool headset_charging,
                         int left_pct, bool left_charging,
                         int right_pct, bool right_charging) {
        auto clamp_pct = [](int v) -> uint8_t {
            return (v >= 0 && v <= 100) ? static_cast<uint8_t>(v) : static_cast<uint8_t>(255);
        };
        battery_hmd_pct_.store(clamp_pct(headset_pct), std::memory_order_relaxed);
        battery_hmd_chg_.store(headset_charging, std::memory_order_relaxed);
        battery_left_pct_.store(clamp_pct(left_pct), std::memory_order_relaxed);
        battery_left_chg_.store(left_charging, std::memory_order_relaxed);
        battery_right_pct_.store(clamp_pct(right_pct), std::memory_order_relaxed);
        battery_right_chg_.store(right_charging, std::memory_order_relaxed);
    }
    void Stop();
    ClientStats GetStats() const;
    bool IsRunning() const { return session_active_.load(); }
    bool IsXrSessionReady() const { return xr_session_ready_.load(std::memory_order_acquire); }
    float GetEyeAspect() const { return eye_aspect_.load(std::memory_order_relaxed); }
    int GetAutoResolutionHeight() const { return auto_res_height_.load(std::memory_order_relaxed); }
    float GetLiveEyeHeightMeters() const { return live_eye_height_m_.load(std::memory_order_relaxed); }
    int GetAutoRefreshHz() const { return auto_refresh_hz_.load(std::memory_order_relaxed); }
    std::vector<int> GetSupportedRefreshRates() const {
        std::lock_guard<std::mutex> lk(supported_refresh_rates_mu_);
        return supported_refresh_rates_;
    }
    static int ComputeAutoResolutionHeight(uint32_t panel_eye_w, uint32_t panel_eye_h) {
        const uint32_t base = (panel_eye_h > 0) ? panel_eye_h : panel_eye_w;
        if (base == 0) return 0;
        const int scaled = static_cast<int>(std::lround(static_cast<double>(base) * 1.5));
        const int aligned = ((scaled + 16) / 32) * 32;
        return std::clamp(aligned, 1440, 5024);
    }

private:
    void EngineMainLoop(const std::string& initial_host, int initial_port, bool auto_connect);
    bool RunConnectSession(const std::string& host_ip, int port, bool return_to_lobby,
                           bool& out_xr_lost, bool& out_was_streaming, bool suppress_disconnect_report = false);
    bool OpenSessionSocket(const std::string& host_ip, int port);
    bool HasSessionTransport() const { return use_usb_tcp_ ? usb_tcp_.IsOpen() : (sock_ >= 0); }
    bool SendSessionDatagram(const uint8_t* data, size_t len);
    bool ProbeAndHandshake(const std::string& host_ip, int port, bool& out_xr_lost);
    bool InitStreamingPipeline();
    void ResetStreamSessionState();
    void CleanupStreamSessionResources();
    void ReportSessionFailure(const std::string& reason);
    void ReceiveLoop();
    void ComputeInitialFoveatedExtents();
    DecodeWorker::HostOps BuildDecodeWorkerOps();
    bool InitCodec(std::string& error);
    void WarmupDecoders();
    void ShutdownCodec();
    void AssertCodecThread(const char* caller) const;
    bool CreateFoveatedDecoder(int v, uint32_t w, uint32_t h, std::string& error);
    bool NeedsFoveatedResize(int required_views, uint16_t& out_pw, uint16_t& out_ph,
                             uint16_t& out_fw, uint16_t& out_fh, bool& out_focus_444, bool& out_focus_cdf97,
                             bool& out_ycocg, bool& out_focus_ycocg) const;
    bool ResizeFoveatedPair(int start_view, uint32_t new_w, uint32_t new_h, std::string& error,
                            bool force_recreate = false);
    bool HasReadyFrame();
    bool TrimReadyQueueLocked(size_t max_keep);
    bool PickReadyFrame(double wait_ms, int required_views, uint32_t skip_focus_frame_index,
                        uint32_t& out_frame_index, DecodeWorker::ReadyMeta& out_meta,
                        bool& out_had_skipped);
    bool PickPendingFocus(uint32_t& out_frame_index, double& out_focus_ready_ms);
    bool PickPendingPeriph0(uint32_t expected_frame_index);
    bool PushPendingHybridPeriph(uint32_t& out_frame_index);
    void SendPoseSnapshot(const XrPosef& head_pose, const XrPosef eye_views[2],
                          const XrFovf eye_fov[2], const XrVector3f& linear_velocity,
                          const XrVector3f& angular_velocity, bool have_velocity,
                          bool eyes_positioned, XrTime display_time,
                          bool have_gaze, const XrPosef& gaze_pose,
                          bool send_face_eye = true);
    void MaybeSendMidPose();
    void SendDeviceProfileControl();
    void MaybeSendBatteryStatusControl();
    void FlushPendingHaptics();
    void FlushMicAudio();
    bool PushAndRecordDecode(uint32_t frame_index, VkCommandBuffer cmd, int plane_slot,
                             int required_views, int start_view, int view_count,
                             double& out_push_ms, double& out_rec_ms,
                             bool& out_has_focus, float out_focus[2][4]);
    void RecordFrameArrivalTiming(uint32_t frame_index, uint64_t& out_pose_id);
    // One iteration of the streaming loop: check completed frames from the receive thread
    // and decode/present. Returns false when the loop should exit.
    bool StreamOnce();
    HudRuntimeInputs BuildHudInputs() const;
    void RunPreDecodeWindow(int required_views);
    void SendSessionPingsAndFeedback();
    bool TryAcquireOrDecodeFrame(int required_views, bool& out_new_frame, uint32_t& out_frame_index,
                                 double& out_picked_ready_ms, bool& out_had_skipped,
                                 double& out_push_ms, double& out_prep_ms, double& out_decode_ms,
                                 VkCommandBuffer& out_cmd);
    void ApplyEyeOpticsAndTransition();
    bool SubmitAndPresentFrame(VkCommandBuffer cmd, bool new_frame, double& out_acquire_ms,
                               double& out_rec_eye_ms, double& out_submit_ms, double& out_endframe_ms);
    void RecordFrameStatsAndLog(bool new_frame, bool should_render, double frame_start,
                                double decode_ms, double push_ms, double prep_ms,
                                double acquire_ms, double rec_eye_ms, double submit_ms, double endframe_ms);
    void SetState(const std::string& state);
    void SetError(const std::string& error);
    void WriteStatusFile(const std::string& raw_state, bool first_frame_presented,
                         const std::string& error_text = std::string());

    // transport
    int sock_ = -1;
    bool use_usb_tcp_ = false;
    bool is_wired_ethernet_ = false;
    bool eth_tcp_timed_out_ = false;
    std::atomic<bool> ethernet_hint_{false};
    FramedTcpSocket usb_tcp_;
    FramedTcpSocket usb_ctrl_tcp_;
    SessionKeys keys_{};
    KeyPair own_keys_{};
    int canvas_width_ = 0;
    int canvas_height_ = 0;
    int req_height_ = 0;
    int req_refresh_hz_ = 0;
    int floor_target_cm_ = 0;
    // Announced by the streamer, not guessed from the canvas aspect: a 2:1 desktop would
    // otherwise be shown as two bogus eyes.
    uint8_t layout_ = kLayoutMono;
    uint8_t focus_x_pct_ = 35;
    uint8_t focus_y_pct_ = 35;
    uint8_t periph_pct_ = 30;
    uint8_t focus_mult_pct_ = 100;
    std::atomic<bool> chroma444_{false};
    std::atomic<bool> focus_cdf97_{false};
    bool use_ycocg_ = false;
    bool use_focus_ycocg_ = false;
    bool use_logquant_compact1_ = false;
    static constexpr uint16_t kCodedWidthColorFlagPresent = 0x8000u;
    static constexpr uint16_t kCodedWidthYCoCgFlag = 0x4000u;
    static constexpr uint16_t kCodedWidthMask = 0x3FFFu;
    static constexpr uint16_t kCodedHeightChroma444Flag = 0x8000u;
    static constexpr uint16_t kCodedHeightSkipFlag = 0x4000u;
    static constexpr uint16_t kCodedHeightCdf97Flag = 0x2000u;
    static constexpr uint16_t kCodedHeightMask = 0x1FFFu;
    bool compositor_filter_ = true;
    bool compositor_quality_ = true;
    int comp_gov_tier_ = 0; // 0=QUALITY, 1=NORMAL, 2=off
    int comp_gov_hot_windows_ = 0;
    int comp_gov_cool_windows_ = 0;
    bool defer_vortex_shutdown_ = false;
    uint32_t vortex_frame_counter_ = 0;
    bool client_luma_sharpen_ = true;
    bool smooth_jitter_buffer_ = true;
    float last_presenter_hz_ = 0.0f;
    uint8_t last_sharp_seq_ = 0;
    uint16_t last_codec_seq_ = 0;
    std::atomic<uint8_t> pending_codec_id_{0};
    std::atomic<bool> codec_switch_pending_{false};
    std::atomic<bool> active_codec_is_inter_frame_{false};
    std::atomic<bool> active_codec_is_hybrid_{false};
    std::atomic<bool> inter_frame_loss_pending_{false};
    std::atomic<double> last_keyr_sent_ms_{0.0};
    void MarkInterFrameLossFromAnyThread(uint32_t frame_index);
    bool ApplyPendingCodecSwitchOnCodecThread();
    void SendKeyframeRequest(uint32_t frame_index);
    void ApplyRemoteSharpnessOptions(uint8_t flags, uint8_t seq);
    void EnqueueRemoteSharpnessOptions(uint8_t flags, uint8_t seq);
    void DrainPendingRemoteConfigOnRenderThread();
    struct PendingRemoteSharpness {
        uint8_t flags = 0;
        uint8_t seq = 0;
    };
    enum class ReprojectionBackend : uint8_t {
        Auto = 0,
        OpenXrSpaceWarp = 1,
        OpticalFlow = 2,
        HalfRateLock = 3,
    };
    struct PendingReprojectionConfig {
        bool active = false;
        ReprojectionBackend backend = ReprojectionBackend::Auto;
    };
    std::mutex remote_config_mutex_;
    bool has_pending_remote_sharpness_ = false;
    PendingRemoteSharpness pending_remote_sharpness_{};
    bool has_pending_reproj_config_ = false;
    PendingReprojectionConfig pending_reproj_config_{};
    bool has_pending_hand_tracking_mode_ = false;
    HandTrackingMode pending_hand_tracking_mode_ = HandTrackingMode::Off;
    bool reproj_active_ = false;
    ReprojectionBackend reproj_backend_ = ReprojectionBackend::Auto;
    uint32_t reproj_repeat_streak_ = 0;
    int reproj_prev_periph_slot_ = -1;
    bool reproj_logged_active_ = false;

    ReprojectionBackend ResolveEffectiveReprojectionBackend(bool runtime_space_warp_supported) const noexcept {
        if (!reproj_active_) return ReprojectionBackend::HalfRateLock;
        switch (reproj_backend_) {
            case ReprojectionBackend::Auto:
                return runtime_space_warp_supported ? ReprojectionBackend::OpenXrSpaceWarp : ReprojectionBackend::HalfRateLock;
            case ReprojectionBackend::OpenXrSpaceWarp:
                return runtime_space_warp_supported ? ReprojectionBackend::OpenXrSpaceWarp : ReprojectionBackend::HalfRateLock;
            case ReprojectionBackend::OpticalFlow:
                return ReprojectionBackend::OpticalFlow;
            case ReprojectionBackend::HalfRateLock:
            default:
                return ReprojectionBackend::HalfRateLock;
        }
    }
    EpochReplayWindow control_replay_window_;
    static constexpr int kAssemblerSlots = 8;
    using SharedViewBuf = std::shared_ptr<std::vector<uint8_t>>;
    static std::vector<uint8_t>& EnsureWritableViewBuf(SharedViewBuf& buf) {
        if (!buf || buf.use_count() > 1) {
            buf = std::make_shared<std::vector<uint8_t>>();
        }
        return *buf;
    }
    struct ReadyFrame {
        uint32_t frame_index = UINT32_MAX;
        uint64_t seq_order = 0;
        double ready_ms = 0.0;
        double rx_span_ms = 0.0;
        double rx_focus_ms = 0.0;
        double pkt_gap_max_ms = 0.0;
        uint32_t fec_repairs = 0;
        uint32_t frame_kb = 0;
        bool is_partial = false;
        bool focus_only = false;
        bool skip_all = false;
        bool single_warped = false;
        SharedViewBuf views[4];
        size_t view_bytes[4]{};
    };
    struct AssemblerSlot {
        uint32_t frame_index = UINT32_MAX;
        FrameAssembler views[4];
        uint64_t seq_order = 0;
        double first_pkt_ms = 0.0;
        double first_focus_pkt_ms = 0.0;
        double first_periph_pkt_ms = 0.0;
        double last_pkt_ms = 0.0;
        int64_t last_pkt_k_ns = 0;
        double focus_ready_ms = 0.0;
        double max_pkt_gap_ms = 0.0;
        uint32_t fec_repairs = 0;
        bool completed = false;
        bool focus_staged = false;
        bool periph0_staged = false;
        bool is_single_warped = false;
        ReadyFrame staged;
        bool view_copied[4]{};
    };
    struct RetiredFrameRing {
        uint32_t ids[32];
        int pos = 0;
        RetiredFrameRing() { for (auto& id : ids) id = UINT32_MAX; }
        bool Contains(uint32_t frame_index) const {
            if (frame_index == UINT32_MAX) return false;
            for (uint32_t id : ids) {
                if (id == frame_index) return true;
            }
            return false;
        }
        void Add(uint32_t frame_index) {
            if (frame_index == UINT32_MAX) return;
            ids[pos] = frame_index;
            pos = (pos + 1) & 31;
        }
    };
    AssemblerSlot slots_[kAssemblerSlots];
    RetiredFrameRing retired_frames_;
    uint64_t next_slot_seq_ = 0;
    std::atomic<uint32_t> decoded_frame_{UINT32_MAX};
    std::mutex ready_mutex_;
    std::condition_variable ready_cv_;
    std::deque<ReadyFrame> ready_queue_;
    // Recycled frame buffers so ReceiveLoop reuses vector capacity without per-frame heap allocs.
    std::deque<ReadyFrame> ready_pool_;
    struct PendingFocusFrame {
        bool valid = false;
        uint32_t frame_index = UINT32_MAX;
        double focus_ready_ms = 0.0;
        SharedViewBuf views[2];
        size_t view_bytes[2]{};
    };
    PendingFocusFrame pending_focus_;
    struct PendingPeriph0Frame {
        bool valid = false;
        uint32_t frame_index = UINT32_MAX;
        uint64_t seq_order = 0;
        SharedViewBuf view;
        size_t view_bytes = 0;
    };
    PendingPeriph0Frame pending_periph0_;
    SharedViewBuf focus_decode_views_[2];
    size_t focus_decode_view_bytes_[2]{};
    SharedViewBuf periph0_decode_view_;
    size_t periph0_decode_view_bytes_ = 0;
    SharedViewBuf decode_views_[4];
    size_t decode_view_bytes_[4]{};
    bool decode_view_is_partial_ = false;
    bool focus_decode_is_partial_ = false;
    std::mutex partial_wake_mu_;
    int partial_wake_fd_ = -1;
    void WakePartialFd();
    void ClosePartialFd();
    std::atomic<bool> partial_flush_requested_{false};
    std::atomic<uint64_t> partial_decodes_{0};
    std::atomic<uint64_t> focus_only_decodes_{0};
    std::atomic<uint64_t> skip_frames_honored_{0};
    // Server caps consecutive skips at 30 (~375 ms at 80 Hz); allow 50% margin before
    // treating an unbroken stream of skip_all frames as a sender/link stall.
    static constexpr uint32_t kMaxConsecutiveClientSkips = 45;
    uint32_t consecutive_skip_frames_ = 0;
    std::atomic<uint64_t> inflight_diag_{0}; // valid|focL%|focR%|periphL prefix%|periphR prefix%
    uint64_t partial_decodes_reported_ = 0;
    uint64_t focus_only_decodes_reported_ = 0;
    uint64_t skip_frames_honored_reported_ = 0;
    void RequestPartialFrameFlush();
    bool TryFlushPartialFrameLocked(int required_views);
    bool have_decoded_frame_ = false;
    std::atomic<double> last_video_ms_{0.0};
    std::atomic<double> last_frame_complete_ms_{0.0};
    std::atomic<double> stream_started_ms_{0.0};
    std::atomic<double> rx_last_any_ms_{0.0};
    std::atomic<uint64_t> rx_datagrams_{0};
    std::atomic<uint64_t> rx_rejected_{0};
    std::atomic<uint64_t> rx_completed_skips_{0};
    std::atomic<uint64_t> rx_retired_skips_{0};
    std::atomic<uint64_t> rx_audio_pkts_{0};
    std::atomic<uint64_t> rx_ctrl_pkts_{0};
    std::atomic<uint32_t> rx_last_frame_idx_{0};
    std::mutex exit_mutex_;
    std::string exit_error_;
    mutable std::mutex version_warn_mu_;
    std::string version_mismatch_warning_;
    bool prev_both_sticks_ = false;
    std::vector<uint8_t> bitstream_;

    // codec (created, warmed up, resized, decoded, and destroyed strictly on DecodeWorker)
    VideoCodecId active_codec_id_ = VideoCodecId::PyroWave;
    std::atomic<uint64_t> codec_switch_generation_{0};
    bool decode_frame_is_single_warped_ = false;
    bool single_warped_active_ = false;
    uint32_t single_warped_w_ = 0;
    uint32_t single_warped_h_ = 0;
    bool hybrid_periph_active_ = false;
    uint32_t hybrid_periph_w_ = 0;
    uint32_t hybrid_periph_h_ = 0;
    std::atomic<uint32_t> hybrid_pre_pushed_frame_{UINT32_MAX};
    uint64_t decode_frame_seq_order_ = 0;
    HybridPeriphOrderGuard hybrid_periph_guard_{};
    int last_push_failed_view_ = -1;
    SingleWarpParams slot_warp_params_[Presenter::kPlaneSlots]{};
    std::unique_ptr<IVideoDecoderBackend> decoder_backend_;
    std::thread::id codec_thread_id_{};
    bool use_dual_chroma_ = false;
    uint32_t periph_w_ = 0, periph_h_ = 0, focus_w_ = 0, focus_h_ = 0;
    float last_focus_rects_[2][4]{};
    float prev_focus_rects_[2][4]{};
    uint32_t last_focus_rects_frame_ = UINT32_MAX;
    bool has_prev_focus_rects_ = false;
    bool has_identity_keypair_ = false;
    uint8_t identity_ed25519_pk_[32]{};
    uint8_t identity_ed25519_sk_[64]{};

public:
    void SetIdentityKeyPath(const std::string& path) {
        has_identity_keypair_ = LoadOrCreateIdentityKeypair(
            path, identity_ed25519_pk_, identity_ed25519_sk_);
    }
    void SetStatusPath(const std::string& path) {
        std::lock_guard<std::mutex> lk(status_file_mutex_);
        status_file_path_ = path;
    }
    void SetStatusHeartbeatIntervalMs(int interval_ms) {
        status_heartbeat_interval_ms_.store(
            ClampStatusHeartbeatIntervalMs(interval_ms), std::memory_order_relaxed);
    }
    void SetTurnOffAnimation(bool off) { turn_off_animation_.store(off, std::memory_order_relaxed); }
    bool IsTurnOffAnimation() const { return turn_off_animation_.load(std::memory_order_relaxed); }
    std::string GetVersionMismatchWarning() const {
        std::lock_guard<std::mutex> lk(version_warn_mu_);
        return version_mismatch_warning_;
    }

private:

    struct FoveatedGeometrySnapshot {
        uint16_t focus_w = 0;
        uint16_t focus_h = 0;
        uint16_t periph_w = 0;
        uint16_t periph_h = 0;
    };
    static_assert(sizeof(FoveatedGeometrySnapshot) == sizeof(uint64_t),
                  "FoveatedGeometrySnapshot must pack into uint64_t");

    std::atomic<uint64_t> foveated_geom_atomic_{0};

    void PublishFoveatedGeometry(uint16_t focus_w, uint16_t focus_h,
                                 uint16_t periph_w, uint16_t periph_h) noexcept {
        FoveatedGeometrySnapshot snap{focus_w, focus_h, periph_w, periph_h};
        uint64_t raw = 0;
        std::memcpy(&raw, &snap, sizeof(raw));
        foveated_geom_atomic_.store(raw, std::memory_order_release);
    }

    FoveatedGeometrySnapshot LoadFoveatedGeometry() const noexcept {
        const uint64_t raw = foveated_geom_atomic_.load(std::memory_order_acquire);
        FoveatedGeometrySnapshot snap{};
        std::memcpy(&snap, &raw, sizeof(snap));
        return snap;
    }
    bool RenderVortexFrame(float white_fade = 0.0f, bool lobby_backdrop = false,
                           const VortexRenderer::OverlayQuad* eye0_overlays = nullptr, uint32_t eye0_count = 0,
                           const VortexRenderer::OverlayQuad* eye1_overlays = nullptr, uint32_t eye1_count = 0,
                           double custom_start_ms = -1.0, float custom_intensity = -1.0f,
                           const LobbyPresenter::QuadLayerInfo* quad_layer = nullptr);
    void PumpVortexAudio(bool force_step = false);

    Presenter presenter_;
    VortexRenderer vortex_;
    VortexAudioSynth vortex_audio_;
    enum class TransitionPhase : int { Connecting = 0, FlashIn = 1, FlashOut = 2, Streaming = 3 };
    TransitionPhase transition_phase_ = TransitionPhase::Connecting;
    double transition_phase_start_ms_ = 0.0;
    double last_vortex_audio_ms_ = 0.0;
    std::atomic<bool> vortex_sfx_active_{false};
    std::atomic<bool> turn_off_animation_{false};
    double vortex_start_ms_ = 0.0;
    bool vortex_yaw_inited_ = false;
    float vortex_yaw_inv_[4]{0.0f, 0.0f, 0.0f, 1.0f};
    XrSessionManager xr_;
    AudioPlayer audio_;
    static constexpr uint16_t kAudioFlagPcm16 = 0x0001u;
    static constexpr uint16_t kAudioFlagRedundant = 0x0002u;
    AudioCapturer mic_;
    uint32_t mic_tx_seq_ = 1;
    uint32_t mic_frame_index_ = 0;
    int16_t mic_prev_pcm_[AudioCapturer::kChunkFrames]{};
    uint32_t mic_prev_frame_index_ = 0;
    bool mic_has_prev_ = false;
    bool mic_prev_focused_ = false;
    double mic_last_start_attempt_ms_ = 0.0;
    int mic_start_retries_ = 0;
    uint64_t mic_packets_sent_ = 0;
    int64_t mic_watchdog_window_start_ns_ = 0;
    uint64_t mic_watchdog_window_pkts_ = 0;

    // Tracking uplink: the PC cannot render the correct view without the head pose, and
    // SteamVR cannot extrapolate to the photon time without the velocities.
    TrackingUplink tracking_;
    sockaddr_in peer_{};
    // True once the streamer's video endpoint has been learned from an arriving video
    // datagram. The handshake port is a different socket and discards tracking silently.
    std::atomic<bool> video_peer_known_{false};
    bool device_profile_sent_ = false;
    std::atomic<uint32_t> control_tx_seq_{1};
    struct PendingHaptic {
        bool pending = false;
        float duration_s = 0.0f;
        float frequency_hz = 0.0f;
        float amplitude = 0.0f;
    };
    std::mutex haptic_mutex_;
    PendingHaptic pending_haptics_[2]{};
    uint64_t next_pose_id_ = 1;

    // Every pose we asked the PC to render for, keyed by the id we sent. The PC stamps each
    // frame with the pose it was rendered from, and the frame must be presented at THAT pose:
    // SteamVR samples a pose when it starts a frame, so by the time the image arrives the head
    // has moved on. Submitting the layer at the current pose instead applies that motion twice
    // -- once in the image, once in the layer -- which pushes the two eyes apart and makes text
    // impossible to fuse. The runtime then reprojects only the small remaining delta.
    struct RenderedPose {
        uint64_t pose_id = 0;
        double sent_ms = 0.0;
        XrPosef views[2]{};
        XrFovf fov[2]{};
    };
    static constexpr size_t kPoseRingSize = 512;
    RenderedPose pose_ring_[kPoseRingSize]{};
    bool has_last_matched_pose_ = false;
    RenderedPose last_matched_pose_{};
    size_t pose_history_count_ = 0;
    uint64_t oldest_pose_id_ = 0;
    uint64_t newest_pose_id_ = 0;
    // The pose id of the frame currently in the planes, from the wire frame index.
    uint64_t displayed_pose_id_ = 0;
    uint64_t periph_pose_id_ = 0;
    std::atomic<int> consec_focus_only_{0};
    std::atomic<bool> low_latency_mode_{false};
    bool logged_pose_match_ = false;
    // How often a presented frame was matched to the pose it was rendered from, versus
    // falling back to the live pose. The fallback is the "jumpy when I turn my head"
    // symptom, and it is otherwise invisible: the one-shot log below reports the first
    // frame only, which is exactly the frame that cannot have a pose yet.
    uint64_t pose_matches_ = 0;
    uint64_t pose_fallbacks_ = 0;
    // The last pose id handed to the streamer, printed beside the wire id so the two
    // sequences can be compared directly rather than inferred.
    uint64_t last_sent_pose_id_ = 0;
    // The tracking-space generation the history belongs to. See space_generation().
    uint64_t space_generation_ = 0;

    // Cadence and age instrumentation: tracks when each pose was requested so we can
    // measure round-trip age at display, plus frame index gaps, superseded incomplete frames,
    // and repeat streaks.
    void RetireIncompleteAssemblerSlot(AssemblerSlot& slot, int required_views, bool expired);
    std::atomic<uint64_t> frames_superseded_{0};   // incomplete frames abandoned when a newer one arrived
    std::atomic<uint64_t> evict_missing_focus_{0};
    std::atomic<uint64_t> evict_missing_periph_{0};
    std::atomic<uint64_t> evict_expired_{0};
    std::atomic<uint64_t> frames_skipped_newer_{0}; // complete frames replaced by a newer complete frame in the same period
    std::atomic<uint64_t> fec_repairs_total_{0};
    std::atomic<uint64_t> frames_skipped_gap_{0};  // wire frame index jumps > 1 between decoded frames
    uint32_t current_repeat_run_ = 0;
    uint32_t max_repeat_run_ = 0;
    double pose_rtt_sum_ms_ = 0.0;
    double pose_rtt_min_ms_ = 1e9;
    double pose_rtt_max_ms_ = 0.0;
    uint64_t pose_rtt_count_ = 0;
    double smoothed_rtt_ms_ = 45.0;
    double last_wake_ms_ = 0.0;
    double prev_wake_ms_ = 0.0;
    double last_wait_period_ms_ = 0.0;
    int64_t last_wake_ns_ = 0;
    std::atomic<double> display_deadline_ms_{0.0};
    std::atomic<double> decode_cost_ema_ms_{3.5};
    double natural_wake_slack_ms_ = 0.0;
    double last_decode_lead_ms_ = 0.0;
    double last_spare_raw_ms_ = 0.0;
    double last_grace_cap_ms_ = 0.0;
    double mid_pose_wake_ms_ = 0.0;
    int sub_poses_sent_ = 0;
    uint64_t predecoded_hits_ = 0;
    uint64_t inline_decode_hits_ = 0;
    uint64_t repeat_decoding_ = 0;
    uint64_t repeat_no_frame_ = 0;
    uint64_t repeat_link_ = 0;
    uint64_t repeat_pc_ = 0;
    uint64_t repeat_load_ = 0;
    RepeatCause last_repeat_cause_ = RepeatCause::Link;
    double repeat_in_flight_age_sum_ms_ = 0.0;
    double repeat_in_flight_age_max_ms_ = 0.0;
    double wait_period_min_ms_ = 1e9;
    double wait_period_max_ms_ = 0.0;
    double wait_ms_max_ = 0.0;
    double present_ms_max_ = 0.0;
    double gpu_decode_max_ms_ = 0.0;
    double gpu_decode_sum_ms_ = 0.0;
    double gpu_draw_max_ms_ = 0.0;
    double gpu_draw_sum_ms_ = 0.0;
    uint64_t gpu_stat_count_ = 0;
    double decode_wall_sum_ms_ = 0.0;
    double decode_wall_max_ms_ = 0.0;
    double rx_span_sum_ms_ = 0.0;
    double rx_span_max_ms_ = 0.0;
    double rx_focus_sum_ms_ = 0.0;
    double rx_focus_max_ms_ = 0.0;
    double rx_pkt_gap_max_ms_ = 0.0;
    double last_diag_log_ms_ = 0.0;
    double last_trace_log_ms_ = 0.0;
    double dec_q_sum_ms_ = 0.0;
    double dec_q_max_ms_ = 0.0;
    uint64_t stage_count_ = 0;
    double pred_sum_ms_ = 0.0;
    double pred_max_ms_ = 0.0;
    uint64_t pred_count_ = 0;
    uint64_t fec_repairs_reported_ = 0;
    uint64_t evicted_incomplete_reported_ = 0;
    uint64_t evict_focus_reported_ = 0;
    uint64_t evict_periph_reported_ = 0;
    uint64_t evict_expired_reported_ = 0;
    uint64_t skipped_newer_reported_ = 0;
    uint64_t skipped_gap_reported_ = 0;
    uint64_t mailbox_overwritten_reported_ = 0;
    uint64_t arr_hist_[5]{};
    uint64_t near_miss_repeats_ = 0;
    uint64_t grace_wait_hits_ = 0;
    uint64_t predecoded_focus_hits_ = 0;
    double last_repeat_wake_ms_ = -1.0;
    double lead_sum_ms_ = 0.0;
    double lead_min_ms_ = 1e9;
    double lead_max_ms_ = -1e9;
    uint64_t lead_count_ = 0;
    double hud_lead_ema_ms_ = -1.0;
    AdaptiveJitterController jitter_ctrl_{};
    std::atomic<int> ready_keep_depth_{1};
    double hud_rx_span_ema_ms_ = 0.0;
    std::mutex lifecycle_mutex_;
    bool session_return_to_lobby_ = false;
    bool suppress_connect_failure_report_ = false;
    double slack_sum_ms_ = 0.0;
    double slack_min_ms_ = 1e9;
    double slack_max_ms_ = 0.0;
    double slack_rem_sum_ms_ = 0.0;
    uint64_t slack_count_ = 0;
    double last_ping_ms_ = 0.0;
    uint32_t ping_seq_ = 0;
    std::atomic<double> ping_rtt_ms_{0.0};
    std::atomic<double> ping_min_rtt_ms_{0.0};
    std::atomic<int> wifi_freq_mhz_{0};
    std::atomic<int> wifi_link_mbps_{0};
    std::atomic<int> wifi_rssi_dbm_{-127};
    std::atomic<double> wifi_period_ms_{12.5};
    std::atomic<uint64_t> wifi_gap_hist_[4]{};
    double wifi_window_start_ms_ = 0.0;
    WifiTelemetryTracker wifi_telemetry_;
    HostLagTracker host_lag_;
    std::atomic<uint8_t> battery_hmd_pct_{255};
    std::atomic<bool> battery_hmd_chg_{false};
    std::atomic<uint8_t> battery_left_pct_{255};
    std::atomic<bool> battery_left_chg_{false};
    std::atomic<uint8_t> battery_right_pct_{255};
    std::atomic<bool> battery_right_chg_{false};
    int battery_sent_count_ = 0;
    double last_battery_send_ms_ = 0.0;
    uint8_t last_sent_hmd_pct_ = 255;
    bool last_sent_hmd_chg_ = false;
    uint8_t last_sent_left_pct_ = 255;
    bool last_sent_left_chg_ = false;
    uint8_t last_sent_right_pct_ = 255;
    bool last_sent_right_chg_ = false;

    HudController hud_;
    LobbyPresenter lobby_;
    FeedbackSender feedback_;
    SpeedTestWorker speed_test_;
    DecodeWorker decode_worker_;
    int64_t refocus_wait_grace_until_ns_ = 0;
    float unfocused_dim_factor_ = 1.0f;
    int64_t last_dim_update_ns_ = 0;

    void* application_vm_ = nullptr;
    void* application_activity_ = nullptr;

    std::thread thread_;
    std::thread rx_thread_;
    std::atomic<bool> session_active_{false};
    std::atomic<bool> xr_session_ready_{false};
    std::atomic<float> eye_aspect_{1.0f};
    std::atomic<int> auto_res_height_{0};
    std::atomic<float> live_eye_height_m_{0.0f};
    std::atomic<int> auto_refresh_hz_{0};
    mutable std::mutex supported_refresh_rates_mu_;
    std::vector<int> supported_refresh_rates_;
    std::atomic<bool> running_{false};
    std::atomic<bool> stop_requested_{false};
    std::atomic<bool> cancel_connect_requested_{false};
    std::atomic<bool> clean_bye_received_{false};
    std::atomic<bool> client_bye_sent_{false};
    std::atomic<bool> reconnect_requested_{false};
    std::atomic<bool> debug_log_{false};
    uint8_t last_log_seq_ = 0;
    void ApplyRemoteLogLevel(bool debug, uint8_t seq);

    // Client log transfer. The streamer asks with LOGR and the client answers with a
    // numbered sequence of CLOG chunks, paced so the upload does not disturb the tracking
    // uplink that shares this socket.
    void HandleLogRequest(const uint8_t* payload, size_t len);
    void HandleLogAck(const uint8_t* payload, size_t len);
    void ServicePendingLogRequest();
    void SendLogChunk(uint8_t request_seq, uint16_t index, uint16_t count, uint32_t total);
    void SendControlPayload(const uint8_t* payload, size_t len);
    void SendClientBye();

    // The request being served, or 0 when idle. Written by the receive thread and read by
    // the frame thread, so it is atomic rather than mutex-guarded.
    std::atomic<uint8_t> pending_log_seq_{0};
    std::atomic<uint16_t> pending_log_next_chunk_{0};
    std::atomic<uint16_t> pending_log_chunk_count_{0};
    std::atomic<uint32_t> pending_log_total_{0};
    std::atomic<uint8_t> pending_log_attempt_{0};
    std::atomic<double> pending_log_next_send_ms_{0.0};
    std::atomic<double> last_log_activity_ms_{0.0};
    std::string pending_log_text_;
    std::mutex pending_log_mutex_;
    uint8_t last_log_request_seq_ = 0;
    // Diagnostics: logged once each so the log is self-explanatory without per-frame spam.
    bool logged_layer_ = false;
    bool logged_tracking_ = false;
    // Rolling rate window: counts since first_frame_ms_, reset every ~2 s so an idle period
    // does not permanently depress the reported rate.
    double first_frame_ms_ = -1.0;
    uint64_t window_decoded_ = 0;
    uint64_t window_presented_ = 0;
    uint64_t window_repeated_ = 0;
    uint64_t window_repeated_link_ = 0;
    uint64_t window_repeated_pc_ = 0;
    uint64_t window_repeated_load_ = 0;
    uint64_t endframe_failures_ = 0;
    uint64_t acquire_failures_ = 0;
    mutable std::mutex stats_mutex_;
    ClientStats stats_;
    mutable std::mutex status_file_mutex_;
    std::string status_file_path_;
    std::string status_host_;
    std::atomic<bool> status_first_frame_published_{false};
    std::atomic<int> status_transport_kind_{0}; // 0=none, 1=wifi, 2=usb, 3=ethernet
    std::atomic<int> status_heartbeat_interval_ms_{0}; // 0=event-driven only; optional opt-in >=1000 ms
    std::atomic<double> last_status_write_ms_{0.0};
    // Render-thread telemetry mirrors; published into stats_ under stats_mutex_ so
    // concurrent 60 Hz UI GetStats() snapshots never race render-thread mutations.
    uint64_t rt_frames_decoded_ = 0;
    uint64_t rt_frames_presented_ = 0;
    uint64_t rt_frames_dropped_ = 0;
    uint64_t rt_frames_repeated_ = 0;
    double rt_decode_ms_ = 0.0;
    double rt_fps_ = 0.0;
    double rt_present_fps_ = 0.0;
    double rt_repeat_percent_ = 0.0;
    double rt_repeat_link_percent_ = 0.0;
    double rt_repeat_pc_percent_ = 0.0;
    double rt_repeat_load_percent_ = 0.0;
    bool connect_from_lobby_ = false;
};

} // namespace pyrolinkvr