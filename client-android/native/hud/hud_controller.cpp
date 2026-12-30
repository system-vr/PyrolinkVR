#include "hud_controller.h"
#include "clock.h"
#include "log.h"
#include "presenter.h"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace pyrolinkvr {

void HudController::ResetSession() {
    visible_.store(false, std::memory_order_relaxed);
    last_pc_seq_ = 0;
    {
        std::lock_guard<std::mutex> lk(state_tx_mutex_);
        local_state_seq_ = 0;
        pending_state_sends_ = 0;
        next_state_send_ms_ = 0;
    }
    last_update_ms_.store(0.0, std::memory_order_relaxed);

    {
        std::lock_guard<std::mutex> blk(banner_mutex_);
        warning_banner_text_.clear();
        warning_banner_until_ms_ = 0.0;
        warning_banner_drawn_ = false;
    }

    std::lock_guard<std::mutex> lk(pc_stat_mutex_);
    has_pc_stat_ = false;
    pc_game_ms_ = 0.0f;
    pc_encoding_ms_ = 0.0f;
    pc_bitrate_mbps_ = 0.0f;
    pc_target_fps_ = 90;
    pc_flags_ = 0;
    pc_motion_pct_ = 100;
    pc_focus_psnr_db_ = 0.0f;
    pc_periph_psnr_db_ = 0.0f;
    std::memset(pc_gpu_name_, 0, sizeof(pc_gpu_name_));
}

void HudController::ApplyRemoteToggle(bool want_hud, uint8_t hud_seq, Presenter& presenter) {
    if (hud_seq == 0 || hud_seq == last_pc_seq_) return;
    last_pc_seq_ = hud_seq;
    {
        std::lock_guard<std::mutex> lk(state_tx_mutex_);
        pending_state_sends_ = 0;
        next_state_send_ms_ = 0;
    }
    if (want_hud == visible_.load(std::memory_order_relaxed)) return;

    visible_.store(want_hud, std::memory_order_relaxed);
    bool banner_active = false;
    {
        std::lock_guard<std::mutex> blk(banner_mutex_);
        banner_active = !warning_banner_text_.empty() && SteadyNowMs() < warning_banner_until_ms_;
        if (!want_hud && banner_active) warning_banner_drawn_ = false;
    }
    presenter.SetHudVisible(want_hud || banner_active);
    last_update_ms_.store(0.0, std::memory_order_relaxed);
    CLOG("HUD overlay: %s (streamer)", want_hud ? "ON" : "OFF");
}

void HudController::OnRemoteHudPacket(const uint8_t* plaintext, size_t plaintext_len, Presenter& presenter) {
    if (plaintext_len < 6) return;
    const bool want_hud = plaintext[4] != 0;
    const uint8_t hud_seq = plaintext[5];
    ApplyRemoteToggle(want_hud, hud_seq, presenter);
}

void HudController::OnRemoteStatPacket(const uint8_t* plaintext, size_t plaintext_len, Presenter& presenter) {
    if (plaintext_len < 72) return;
    float gm = 0.0f, em = 0.0f, mbps = 0.0f;
    std::memcpy(&gm, plaintext + 4, 4);
    std::memcpy(&em, plaintext + 8, 4);
    std::memcpy(&mbps, plaintext + 12, 4);
    const uint16_t tfps = uint16_t(plaintext[16] | (plaintext[17] << 8));
    const uint8_t fl = plaintext[18];
    const uint8_t mpct = plaintext[19];
    const uint8_t hud_seq = plaintext[22];
    ApplyRemoteToggle((fl & (1u << 3)) != 0, hud_seq, presenter);
    float focus_psnr_db = 0.0f;
    float periph_psnr_db = 0.0f;
    if (plaintext_len >= 76) {
        const uint16_t f_x10 = uint16_t(plaintext[72] | (plaintext[73] << 8));
        const uint16_t p_x10 = uint16_t(plaintext[74] | (plaintext[75] << 8));
        focus_psnr_db = (f_x10 > 0) ? (float(f_x10) * 0.1f) : 0.0f;
        periph_psnr_db = (p_x10 > 0) ? (float(p_x10) * 0.1f) : 0.0f;
    }

    std::lock_guard<std::mutex> lk(pc_stat_mutex_);
    has_pc_stat_ = true;
    pc_game_ms_ = gm;
    pc_encoding_ms_ = em;
    pc_bitrate_mbps_ = mbps;
    pc_target_fps_ = tfps;
    pc_flags_ = fl;
    pc_motion_pct_ = mpct;
    pc_focus_psnr_db_ = focus_psnr_db;
    pc_periph_psnr_db_ = periph_psnr_db;
    std::memcpy(pc_gpu_name_, plaintext + 24, sizeof(pc_gpu_name_) - 1);
    pc_gpu_name_[sizeof(pc_gpu_name_) - 1] = '\0';
}

bool HudController::PollOutgoingHudStatePacket(uint64_t now_ms, uint8_t out_pkt[6]) {
    std::lock_guard<std::mutex> lk(state_tx_mutex_);
    if (pending_state_sends_ <= 0) return false;
    if (next_state_send_ms_ != 0 && now_ms < next_state_send_ms_) return false;

    EncodeHudStatePacket(visible_.load(std::memory_order_relaxed), local_state_seq_, out_pkt);
    --pending_state_sends_;
    next_state_send_ms_ = (pending_state_sends_ > 0) ? (now_ms + 50) : 0;
    return true;
}

void HudController::ToggleLocal(Presenter& presenter) {
    const bool next_hud = !visible_.load(std::memory_order_relaxed);
    visible_.store(next_hud, std::memory_order_relaxed);
    {
        std::lock_guard<std::mutex> lk(state_tx_mutex_);
        local_state_seq_ = static_cast<uint8_t>(local_state_seq_ + 1);
        pending_state_sends_ = 3;
        next_state_send_ms_ = 0;
    }
    bool banner_active = false;
    {
        std::lock_guard<std::mutex> blk(banner_mutex_);
        banner_active = !warning_banner_text_.empty() && SteadyNowMs() < warning_banner_until_ms_;
        if (!next_hud && banner_active) warning_banner_drawn_ = false;
    }
    presenter.SetHudVisible(next_hud || banner_active);
    last_update_ms_.store(0.0, std::memory_order_relaxed);
    CLOG("HUD overlay: %s", next_hud ? "ON" : "OFF");
}

void HudController::ShowWarningBanner(const std::string& message, double duration_sec, Presenter& presenter) {
    if (message.empty() || duration_sec <= 0.0) return;
    {
        std::lock_guard<std::mutex> blk(banner_mutex_);
        warning_banner_text_ = message;
        warning_banner_until_ms_ = SteadyNowMs() + duration_sec * 1000.0;
        warning_banner_drawn_ = false;
    }
    presenter.SetHudVisible(true);
    last_update_ms_.store(0.0, std::memory_order_relaxed);
}

bool HudController::HasActiveWarningBanner(double now_ms) const {
    std::lock_guard<std::mutex> blk(banner_mutex_);
    return !warning_banner_text_.empty() && now_ms < warning_banner_until_ms_;
}

bool HudController::IsActive(double now_ms) const {
    if (visible_.load(std::memory_order_relaxed)) return true;
    std::lock_guard<std::mutex> blk(banner_mutex_);
    return !warning_banner_text_.empty() && warning_banner_until_ms_ > 0.0;
}

bool HudController::IsDue(double now_ms) const {
    if (visible_.load(std::memory_order_relaxed)) {
        const double prev = last_update_ms_.load(std::memory_order_relaxed);
        return prev <= 0.0 || (now_ms - prev) >= 250.0;
    }
    std::lock_guard<std::mutex> blk(banner_mutex_);
    if (warning_banner_text_.empty() || warning_banner_until_ms_ <= 0.0) return false;
    return !warning_banner_drawn_ || now_ms >= warning_banner_until_ms_;
}

void HudController::RefreshIfDue(double now_ms, const HudRuntimeInputs& inputs, Presenter& presenter) {
    const bool hud_on = visible_.load(std::memory_order_relaxed);
    std::string active_banner;
    bool banner_needs_draw = false;
    bool banner_expired = false;
    {
        std::lock_guard<std::mutex> blk(banner_mutex_);
        if (!warning_banner_text_.empty() && warning_banner_until_ms_ > 0.0) {
            if (now_ms >= warning_banner_until_ms_) {
                warning_banner_text_.clear();
                warning_banner_until_ms_ = 0.0;
                warning_banner_drawn_ = false;
                banner_expired = true;
            } else {
                active_banner = warning_banner_text_;
                if (!hud_on && !warning_banner_drawn_) {
                    warning_banner_drawn_ = true;
                    banner_needs_draw = true;
                }
            }
        }
    }

    if (!hud_on) {
        if (banner_expired) {
            presenter.SetHudVisible(false);
            last_update_ms_.store(now_ms, std::memory_order_relaxed);
            return;
        }
        if (banner_needs_draw && !active_banner.empty()) {
            presenter.SetHudVisible(true);
            presenter.UpdateHudWarningBanner(active_banner.c_str());
            last_update_ms_.store(now_ms, std::memory_order_relaxed);
        }
        return;
    }

    const double prev_ms = last_update_ms_.load(std::memory_order_relaxed);
    if (!banner_expired && prev_ms > 0.0 && (now_ms - prev_ms) < 250.0) return;
    last_update_ms_.store(now_ms, std::memory_order_relaxed);

    Presenter::HudStats hs{};
    const double cur_win = (inputs.first_frame_ms >= 0.0) ? (now_ms - inputs.first_frame_ms) : 0.0;
    hs.present_fps = (inputs.rt_present_fps > 0.0)
        ? inputs.rt_present_fps
        : (cur_win > 100.0 ? double(inputs.window_presented) * 1000.0 / cur_win : double(inputs.xr_refresh_hz));
    hs.stream_fps = (inputs.rt_fps > 0.0)
        ? inputs.rt_fps
        : (cur_win > 100.0 ? double(inputs.window_decoded) * 1000.0 / cur_win : 0.0);
    hs.repeat_percent = inputs.rt_repeat_percent;
    hs.repeat_link_percent = inputs.rt_repeat_link_percent;
    hs.repeat_pc_percent = inputs.rt_repeat_pc_percent;
    hs.repeat_load_percent = inputs.rt_repeat_load_percent;
    hs.frames_dropped = inputs.rt_frames_dropped;
    const double dec_lat_ms = presenter.gpu_decode_latency_ms();
    hs.decoding_ms = dec_lat_ms > 0.0 ? dec_lat_ms : inputs.rt_decode_ms;

    {
        std::lock_guard<std::mutex> lk(pc_stat_mutex_);
        hs.has_pc_stats = has_pc_stat_;
        hs.game_ms = pc_game_ms_;
        hs.encoding_ms = pc_encoding_ms_;
        hs.bitrate_mbps = pc_bitrate_mbps_;
        hs.target_fps = pc_target_fps_ > 0 ? int(pc_target_fps_) : int(std::lround(inputs.xr_refresh_hz));
        hs.foveated_streaming = has_pc_stat_ ? ((pc_flags_ & 1) != 0) : inputs.layout_foveated;
        hs.motion_abr = has_pc_stat_ && ((pc_flags_ & 2) != 0);
        hs.chroma_444 = has_pc_stat_ ? ((pc_flags_ & 4) != 0) : inputs.chroma444;
        hs.reproj_mode = has_pc_stat_ ? int((pc_flags_ >> 5) & 0x03u) : 0;
        hs.reproj_active = (has_pc_stat_ && ((pc_flags_ & 0x80u) != 0)) || inputs.reproj_active;
        hs.motion_pct = int(pc_motion_pct_);
        hs.focus_psnr_db = pc_focus_psnr_db_;
        hs.periph_psnr_db = pc_periph_psnr_db_;
        std::memcpy(hs.gpu_name, pc_gpu_name_, sizeof(hs.gpu_name));
    }
    hs.eye_tracking = inputs.have_gaze;
    hs.wifi_freq_mhz = inputs.wifi_freq_mhz;
    hs.wifi_link_mbps = inputs.wifi_link_mbps;
    hs.wifi_rssi_dbm = inputs.wifi_rssi_dbm;
    hs.transport_mode = static_cast<uint8_t>(inputs.transport_mode);

    // Network stage combines unloaded one-way propagation (min ping / 2) with the non-overlapping
    // wire burst serialization span (excluding queued burst-delayed ping RTT and PC encode overlap).
    const double prop_oneway_ms = inputs.ping_min_rtt_ms > 0.0
        ? inputs.ping_min_rtt_ms * 0.5
        : (inputs.ping_rtt_ms > 0.0 ? inputs.ping_rtt_ms * 0.5 : 0.0);
    const double wire_span_adj = std::max(0.0, inputs.rx_span_mean_ms);
    hs.networking_ms = prop_oneway_ms > 0.0
        ? std::max(0.5, prop_oneway_ms + wire_span_adj)
        : (inputs.pose_rtt_mean_ms > hs.game_ms + hs.encoding_ms
            ? std::max(1.0, (inputs.pose_rtt_mean_ms - hs.game_ms - hs.encoding_ms) * 0.5 + wire_span_adj * 0.5)
            : wire_span_adj);
    // pose_rtt_mean_ms measures full motion-to-present up to DrawEnd (covering pre-wakeup lead and
    // overlapped GPU decode). Add only post-submit decode duration exceeding lead_mean so pre-submit
    // waits (e.g. Hybrid View 0 HEVC already included in pose_rtt_mean_ms) are never double-counted.
    const double spill_dec_ms = (inputs.post_submit_decode_ms >= 0.0)
        ? inputs.post_submit_decode_ms
        : hs.decoding_ms;
    const double decode_spill_ms = (inputs.lead_mean_ms >= 0.0)
        ? std::max(0.0, spill_dec_ms - inputs.lead_mean_ms)
        : 0.0;
    const double sum_stages = hs.game_ms + hs.encoding_ms + hs.networking_ms + hs.decoding_ms;
    hs.latency_ms = inputs.pose_rtt_mean_ms > 0.0
        ? (inputs.pose_rtt_mean_ms + decode_spill_ms)
        : sum_stages;

    if (!active_banner.empty()) {
        std::strncpy(hs.warning_banner, active_banner.c_str(), sizeof(hs.warning_banner) - 1);
        hs.warning_banner[sizeof(hs.warning_banner) - 1] = '\0';
    }
    presenter.UpdateHud(hs);
}

} // namespace pyrolinkvr
