// In-headset telemetry HUD overlay controller (remote toggles, PC STAT packets, 4 Hz refresh).
#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <string>

namespace pyrolinkvr {

class Presenter;

enum class HudTransportMode : uint8_t {
    Wifi = 0,
    Usb = 1,
    Ethernet = 2,
};

// Per-frame headset/session runtime inputs used by HudController when rasterizing an update.
struct HudRuntimeInputs {
    HudTransportMode transport_mode = HudTransportMode::Wifi;
    double first_frame_ms = -1.0;
    uint64_t window_decoded = 0;
    uint64_t window_presented = 0;
    double rt_fps = 0.0;
    double rt_present_fps = 0.0;
    double rt_repeat_percent = 0.0;
    double rt_repeat_link_percent = 0.0;
    double rt_repeat_pc_percent = 0.0;
    double rt_repeat_load_percent = 0.0;
    uint64_t rt_frames_dropped = 0;
    double rt_decode_ms = 0.0;
    // Optional post-submit GPU decode time (ms) used for HUD decode_spill_ms when >= 0;
    // in Hybrid mode View 0 HEVC finishes before DecodeWorker publishes the frame, so
    // only Adreno's post-submit PyroWave Focus compute can spill past wakeup.
    double post_submit_decode_ms = -1.0;
    float xr_refresh_hz = 0.0f;
    bool have_gaze = false;
    bool layout_foveated = false;
    bool chroma444 = false;
    int wifi_freq_mhz = 0;
    int wifi_link_mbps = 0;
    int wifi_rssi_dbm = -127;
    double ping_rtt_ms = 0.0;
    double ping_min_rtt_ms = 0.0;
    double pose_rtt_mean_ms = 0.0;
    double lead_mean_ms = -1.0;
    double rx_span_mean_ms = 0.0;
    bool reproj_active = false;
};

// Coordinates HUD overlay visibility, streamer STAT ingestion, and throttled 250 ms raster updates.
class HudController {
public:
    // Clears visibility, sequence tracking, and cached PC stats for a fresh streaming session.
    void ResetSession();

    // Handles a remote HUDO packet on the receive thread.
    void OnRemoteHudPacket(const uint8_t* plaintext, size_t plaintext_len, Presenter& presenter);

    // Handles a remote STAT packet (telemetry + optional HUD visibility sync) on the receive thread.
    void OnRemoteStatPacket(const uint8_t* plaintext, size_t plaintext_len, Presenter& presenter);

    // Flips HUD visibility from local controller input (both thumbsticks clicked).
    void ToggleLocal(Presenter& presenter);

    // Fills a 6-byte HUDS packet if a local toggle needs to be sent (or resent for UDP reliability).
    bool PollOutgoingHudStatePacket(uint64_t now_ms, uint8_t out_pkt[6]);

    // Pure helper for encoding a 6-byte HUDS packet.
    static void EncodeHudStatePacket(bool visible, uint8_t seq, uint8_t out_pkt[6]) {
        out_pkt[0] = 'H';
        out_pkt[1] = 'U';
        out_pkt[2] = 'D';
        out_pkt[3] = 'S';
        out_pkt[4] = visible ? 1 : 0;
        out_pkt[5] = seq;
    }

    // Displays a non-blocking timed amber warning banner (even if the full telemetry HUD is off).
    void ShowWarningBanner(const std::string& message, double duration_sec, Presenter& presenter);

    // Re-rasterizes the HUD onto Presenter at most once every 250 ms (or immediately when dirtied).
    void RefreshIfDue(double now_ms, const HudRuntimeInputs& inputs, Presenter& presenter);

    bool visible() const { return visible_.load(std::memory_order_relaxed); }
    bool HasActiveWarningBanner(double now_ms) const;
    bool IsActive(double now_ms) const;
    double last_update_ms() const { return last_update_ms_.load(std::memory_order_relaxed); }
    bool IsDue(double now_ms) const;

private:
    void ApplyRemoteToggle(bool want_hud, uint8_t hud_seq, Presenter& presenter);

    std::atomic<bool> visible_{false};
    uint8_t last_pc_seq_ = 0;
    mutable std::mutex state_tx_mutex_;
    uint8_t local_state_seq_ = 0;
    int pending_state_sends_ = 0;
    uint64_t next_state_send_ms_ = 0;
    std::atomic<double> last_update_ms_{0.0};

    mutable std::mutex banner_mutex_;
    std::string warning_banner_text_;
    double warning_banner_until_ms_ = 0.0;
    bool warning_banner_drawn_ = false;

    std::mutex pc_stat_mutex_;
    bool has_pc_stat_ = false;
    float pc_game_ms_ = 0.0f;
    float pc_encoding_ms_ = 0.0f;
    float pc_bitrate_mbps_ = 0.0f;
    uint16_t pc_target_fps_ = 90;
    uint8_t pc_flags_ = 0;
    uint8_t pc_motion_pct_ = 100;
    float pc_focus_psnr_db_ = 0.0f;
    float pc_periph_psnr_db_ = 0.0f;
    char pc_gpu_name_[48]{};
};

} // namespace pyrolinkvr
