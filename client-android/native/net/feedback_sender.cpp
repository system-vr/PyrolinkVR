#include "feedback_sender.h"

#include <sys/socket.h>
#include <algorithm>
#include <cmath>
#include <cstring>

namespace pyrolinkvr {
namespace {

void WriteU16Le(uint8_t* dst, uint16_t v) {
    dst[0] = uint8_t(v);
    dst[1] = uint8_t(v >> 8);
}

void WriteU32Le(uint8_t* dst, uint32_t v) {
    dst[0] = uint8_t(v);
    dst[1] = uint8_t(v >> 8);
    dst[2] = uint8_t(v >> 16);
    dst[3] = uint8_t(v >> 24);
}

void WriteF32Le(uint8_t* dst, float v) {
    uint32_t bits = 0;
    std::memcpy(&bits, &v, sizeof(bits));
    WriteU32Le(dst, bits);
}

} // namespace

void FeedbackSender::ResetSession() {
    rtt_sum_ms_ = 0.0;
    rtt_count_ = 0;
    phase_sum_ms_ = 0.0;
    phase_count_ = 0;
    has_window_min_lead_ = false;
    window_min_lead_ms_ = 0.0;
    has_lead_ema_ = false;
    lead_mean_ms_ = 0.0;
    lead_jitter_mad_ms_ = 0.5;
    safe_wait_ms_ = 2.5;
    has_smoothed_phase_ = false;
    smoothed_phase_err_ms_ = 0.0;
    headroom_ring_.fill(0.0);
    headroom_count_ = 0;
    headroom_cursor_ = 0;
    win_lead_ring_.fill(0.0);
    win_lead_count_ = 0;
    last_period_ms_ = 12.5;
    window_rx_span_sum_ms_ = 0.0;
    window_rx_span_count_ = 0;
    window_pkt_gap_max_ms_ = 0.0;
    repeat_count_ = 0;
    decode_repeat_count_ = 0;
    new_count_ = 0;
    max_burst_loss_.store(0, std::memory_order_relaxed);
    last_feedback_ms_ = 0.0;
    last_superseded_ = 0;
    last_dropped_ = 0;
    last_fec_repairs_ = 0;
    target_lead_ms_ = 4.0;
    smoothed_decode_ms_ = 0.0;
    decode_tail_ms_ = 1.5;
    min_delivery_rtt_ms_ = 0.0;
    net_jitter_tail_ms_ = 1.5;
    repeat_bump_ms_ = 0.0;
    rf_burst_cushion_ms_ = 0.0;
    extra_buffer_frames_ = 0;
    recovering_single_queue_ = false;
    last_raw_phase_err_ms_ = 0.0f;
    last_adj_phase_err_ms_ = 0.0f;
    seq_ = 0;
}

void FeedbackSender::ComputeTargetLeadBounds(double period_ms, double decode_tail_ms,
                                             double net_jitter_tail_ms, double repeat_bump_ms,
                                             double& out_min_lead, double& out_max_lead) {
    const double safe_period = period_ms > 0.0 ? period_ms : 12.5;
    const double min_floor = std::min(safe_period * 0.18, 2.2);
    const double dec_term = std::clamp(decode_tail_ms, 0.3, safe_period * 0.30);
    const double jit_term = std::clamp(net_jitter_tail_ms * 0.50, 0.4, safe_period * 0.25);
    const double bump_term = std::clamp(repeat_bump_ms, 0.0, 2.0);
    const double needed = dec_term + jit_term + bump_term + 0.5;
    out_min_lead = std::clamp(needed, min_floor, safe_period * 0.45);
    out_max_lead = std::clamp(out_min_lead + std::max(0.8, safe_period * 0.12),
                              out_min_lead + 0.6, safe_period * 0.54);
}

void FeedbackSender::RecordBurstLossRun(uint16_t run) {
    if (run == 0) return;
    uint16_t cur = max_burst_loss_.load(std::memory_order_relaxed);
    while (run > cur && !max_burst_loss_.compare_exchange_weak(
            cur, run, std::memory_order_relaxed, std::memory_order_relaxed)) {
    }
}

void FeedbackSender::RecordRepeat(bool in_flight, bool link_caused) {
    repeat_count_++;
    if (in_flight) decode_repeat_count_++;
    // Step the transient RF-burst lead cushion proportionally on link-caused repeats so an
    // isolated 1-frame 6 GHz beacon glitch nudges lead gently (+0.08 * period ~ 1.0 ms) instead
    // of pinning a 3+ ms penalty, while multi-frame bursts still jump to 0.22 * period immediately.
    if (link_caused && !is_usb_transport_) {
        const double safe_period = last_period_ms_ > 0.0 ? last_period_ms_ : 12.5;
        if (repeat_count_ >= 2) {
            rf_burst_cushion_ms_ = std::clamp(
                std::max(rf_burst_cushion_ms_, safe_period * 0.22),
                0.0, safe_period * 0.30);
        } else {
            rf_burst_cushion_ms_ = std::min(safe_period * 0.25, rf_burst_cushion_ms_ + safe_period * 0.08);
        }
    }
}

void FeedbackSender::RecordNewFrame(double lead_ms, bool has_lead, double delivery_rtt_ms, bool has_rtt,
                                    bool had_skipped, double decode_wall_ms, double period_ms,
                                    double safe_wait_ms, double rx_span_ms, double pkt_gap_max_ms,
                                    int extra_buffer_frames, bool recovering_single_queue) {
    (void)had_skipped;
    new_count_++;
    extra_buffer_frames_ = extra_buffer_frames;
    recovering_single_queue_ = recovering_single_queue;
    const double safe_period = period_ms > 0.0 ? period_ms : 12.5;
    last_period_ms_ = safe_period;
    if (safe_wait_ms > 0.0) {
        safe_wait_ms_ = safe_wait_ms_ * 0.8 + std::clamp(safe_wait_ms, 0.5, safe_period * 0.65) * 0.2;
    }
    if (rx_span_ms > 0.0) {
        window_rx_span_sum_ms_ += rx_span_ms;
        window_rx_span_count_++;
    }
    if (pkt_gap_max_ms > window_pkt_gap_max_ms_) window_pkt_gap_max_ms_ = pkt_gap_max_ms;
    // Dynamically raise a bounded pre-wake lead cushion when sub-period RF packet gaps occur
    // (> 45% of display period) and smoothly decay it back to 0 on clean Ethernet/Wi-Fi frames.
    const double burst_thresh_ms = safe_period * 0.45;
    if (is_usb_transport_) {
        rf_burst_cushion_ms_ = 0.0;
    } else if (pkt_gap_max_ms > burst_thresh_ms) {
        const double desired = std::min(safe_period * 0.30, (pkt_gap_max_ms - burst_thresh_ms) * 0.60);
        rf_burst_cushion_ms_ = std::max(rf_burst_cushion_ms_, desired);
    } else if (pkt_gap_max_ms <= safe_period * 0.40 && repeat_count_ == 0 && rf_burst_cushion_ms_ > 0.0) {
        // Smooth ~1.5 s exponential decay (0.992^120 ~ 0.38 at 80 Hz) prevents occasional isolated
        // repeats from permanently ratcheting clean Wi-Fi lead high.
        rf_burst_cushion_ms_ = (rf_burst_cushion_ms_ < 0.05) ? 0.0 : (rf_burst_cushion_ms_ * 0.992);
    }

    if (decode_wall_ms >= 0.0 && decode_wall_ms < 25.0) {
        smoothed_decode_ms_ = (smoothed_decode_ms_ <= 0.0)
            ? decode_wall_ms
            : (smoothed_decode_ms_ * 0.88 + decode_wall_ms * 0.12);
        decode_tail_ms_ = (decode_wall_ms > decode_tail_ms_)
            ? decode_wall_ms
            : std::max(smoothed_decode_ms_, decode_tail_ms_ * 0.992);
    }
    if (has_lead && std::isfinite(lead_ms)) {
        const double folded_lead = UnwrapFrameLeadMs(lead_ms, safe_period);
        if (!has_window_min_lead_ || folded_lead < window_min_lead_ms_) {
            window_min_lead_ms_ = folded_lead;
            has_window_min_lead_ = true;
        }
        lead_mean_ms_ = has_lead_ema_ ? (lead_mean_ms_ * 0.90 + folded_lead * 0.10) : folded_lead;
        const double dev_lead = std::abs(FoldPeriodSignedMs(folded_lead - lead_mean_ms_, safe_period));
        lead_jitter_mad_ms_ = has_lead_ema_
            ? (lead_jitter_mad_ms_ * 0.90 + dev_lead * 0.10)
            : dev_lead;
        has_lead_ema_ = true;

        headroom_ring_[headroom_cursor_] = folded_lead;
        headroom_cursor_ = (headroom_cursor_ + 1) % kHeadroomWindow;
        if (headroom_count_ < kHeadroomWindow) headroom_count_++;

        if (win_lead_count_ < kFeedbackWindowMax) {
            win_lead_ring_[win_lead_count_++] = folded_lead;
        }

        const double err = std::clamp(FoldPeriodSignedMs(folded_lead - target_lead_ms_, safe_period), -5.0, 5.0);
        phase_sum_ms_ += err;
        phase_count_++;
    }
    if (has_rtt && delivery_rtt_ms > 0.0) {
        rtt_sum_ms_ += delivery_rtt_ms;
        rtt_count_++;
        if (min_delivery_rtt_ms_ <= 0.0 || delivery_rtt_ms < min_delivery_rtt_ms_) {
            min_delivery_rtt_ms_ = delivery_rtt_ms;
        } else {
            min_delivery_rtt_ms_ += std::min(0.05, (delivery_rtt_ms - min_delivery_rtt_ms_) * 0.005);
        }
        const double dev = std::max(0.0, delivery_rtt_ms - min_delivery_rtt_ms_);
        // Track sub-period Wi-Fi/encode scatter rather than discrete +1 period game render steps.
        if (dev <= safe_period * 0.48) {
            net_jitter_tail_ms_ = (dev > net_jitter_tail_ms_)
                ? (net_jitter_tail_ms_ * 0.75 + dev * 0.25)
                : (net_jitter_tail_ms_ * 0.985 + dev * 0.015);
        }
    }
}

float FeedbackSender::AdjustPhaseErrorForTailSafety(float raw_mean_err, double window_min_lead_ms,
                                                   double target_lead_ms, uint64_t repeat_count,
                                                   double cliff_guard_ms) {
    (void)target_lead_ms;
    float err = raw_mean_err;
    const double guard = std::clamp(cliff_guard_ms, 0.8, 3.0);
    if (repeat_count > 0) {
        // Freeze any slowdown trim immediately on repeat; only nudge earlier gently if mean lead
        // wasn't already clearly early, avoiding giant -2..-4 ms oscillations.
        if (err > 0.0f) err = 0.0f;
        if (raw_mean_err < 0.8f) {
            err = std::min(err, -0.35f);
        }
    } else if (window_min_lead_ms > -500.0 && window_min_lead_ms < guard * 0.55 && err > 0.0f) {
        err = 0.0f;
    }
    return err;
}

void FeedbackSender::EncodePayload(uint8_t out[kPayloadSize], uint32_t sup_delta, uint32_t drop_delta,
                                   float mean_rtt, float mean_phase_err, uint32_t rep_delta, uint16_t max_burst,
                                   uint16_t client_repeat_delta, float rx_span_ms, float pkt_gap_max_ms,
                                   uint16_t decode_repeat_delta, float gpu_decode_ms, float ping_min_rtt_ms,
                                   float gpu_draw_ms, float wait_period_ratio) {
    WriteU32Le(out + 0, sup_delta);
    WriteU32Le(out + 4, drop_delta);
    WriteF32Le(out + 8, mean_rtt);
    WriteF32Le(out + 12, mean_phase_err);
    WriteU32Le(out + 16, rep_delta);
    WriteU16Le(out + 20, max_burst);
    WriteU16Le(out + 22, client_repeat_delta);
    WriteF32Le(out + 24, rx_span_ms);
    WriteF32Le(out + 28, pkt_gap_max_ms);
    WriteU16Le(out + 32, decode_repeat_delta);
    WriteF32Le(out + 34, gpu_decode_ms);
    WriteF32Le(out + 38, ping_min_rtt_ms);
    WriteF32Le(out + 42, gpu_draw_ms);
    WriteF32Le(out + 46, wait_period_ratio);
}

void FeedbackSender::MaybeSend(double now_ms, int sock, const sockaddr_in& peer, const SessionKeys& keys,
                               float refresh_hz, uint32_t last_sent_pose_id,
                               uint64_t cur_superseded, uint64_t cur_dropped, uint64_t cur_fec_repairs,
                               float gpu_decode_ms, float ping_min_rtt_ms,
                               FramedTcpSocket* tcp,
                               float gpu_draw_ms, float wait_period_ratio) {
    if (last_feedback_ms_ <= 0.0) last_feedback_ms_ = now_ms;
    if (sock < 0 && tcp == nullptr) return;
    const double period_check_ms = refresh_hz > 0.0f ? (1000.0 / double(refresh_hz)) : last_period_ms_;
    const double latest_abs_err = has_window_min_lead_
        ? std::fabs(FoldPeriodSignedMs(window_min_lead_ms_ - target_lead_ms_, period_check_ms))
        : std::fabs(double(last_adj_phase_err_ms_));
    const double due_ms = ComputeFeedbackIntervalMs(
        repeat_count_, max_burst_loss_.load(std::memory_order_relaxed), latest_abs_err, period_check_ms);
    if ((now_ms - last_feedback_ms_) < due_ms) return;
    last_feedback_ms_ = now_ms;

    const uint32_t sup_delta = uint32_t(std::min<uint64_t>(UINT32_MAX, cur_superseded - last_superseded_));
    const uint32_t drop_delta = (cur_dropped >= last_dropped_)
        ? uint32_t(std::min<uint64_t>(UINT32_MAX, cur_dropped - last_dropped_))
        : 0u;
    const uint32_t rep_delta = uint32_t(std::min<uint64_t>(UINT32_MAX, cur_fec_repairs - last_fec_repairs_));
    last_superseded_ = cur_superseded;
    last_dropped_ = cur_dropped;
    last_fec_repairs_ = cur_fec_repairs;

    const double period_ms = refresh_hz > 0.0f ? (1000.0 / double(refresh_hz)) : last_period_ms_;
    const float mean_rtt = rtt_count_ > 0 ? float(rtt_sum_ms_ / double(rtt_count_)) : 0.0f;
    const bool phase_repeats = (sup_delta == 0 && repeat_count_ > 0);
    if (phase_repeats) {
        const size_t miss_samples = (win_lead_count_ == 0)
            ? size_t(std::min<uint64_t>(repeat_count_, 2))
            : (repeat_count_ >= 2 ? size_t(1) : size_t(0));
        const double miss_val = (win_lead_count_ == 0)
            ? -std::clamp(period_ms * 0.14, 1.2, 2.2)
            : -std::clamp(period_ms * 0.08, 0.7, 1.1);
        for (size_t i = 0; i < miss_samples; ++i) {
            headroom_ring_[headroom_cursor_] = miss_val;
            headroom_cursor_ = (headroom_cursor_ + 1) % kHeadroomWindow;
            if (headroom_count_ < kHeadroomWindow) headroom_count_++;
        }
    }

    // Period-circular phase & spread controller:
    // Folding decode completion onto [-period/2, +period/2) makes phase error immune both to
    // OpenXR +k*period compositor slack jumps and to post-repeat wakeup wraparound; circular median
    // over the rolling headroom ring rejects transient burst scatter without inducing limit-cycle hunting.
    float raw_mean_phase_err = 0.0f;
    if (headroom_count_ >= 4 && (win_lead_count_ > 0 || phase_repeats)) {
        const size_t n = std::min(headroom_count_, kHeadroomWindow);
        double roll_mean_unused = 0.0;
        double roll_std_ms = 0.0;
        ComputeCircularMeanAndStdMs(headroom_ring_.data(), n, period_ms, roll_mean_unused, roll_std_ms);
        const double roll_med_ms = ComputeCircularMedianMs(headroom_ring_.data(), n, period_ms);
        target_lead_ms_ = ComputeTargetLeadMs(period_ms, smoothed_decode_ms_, roll_std_ms,
                                               extra_buffer_frames_, recovering_single_queue_,
                                               rf_burst_cushion_ms_, is_usb_transport_);
        if (is_usb_transport_) {
            target_lead_ms_ = std::clamp(target_lead_ms_, 1.8, 3.0);
        }

        double err_ms = FoldPeriodSignedMs(roll_med_ms - target_lead_ms_, period_ms);
        if (phase_repeats) {
            if (err_ms > 0.0) err_ms = 0.0;
            if (win_lead_count_ == 0) {
                err_ms = std::min(err_ms, -0.65);
            }
        }
        raw_mean_phase_err = float(std::clamp(err_ms, -5.0, 5.0));
        smoothed_phase_err_ms_ = has_smoothed_phase_
            ? (smoothed_phase_err_ms_ * 0.60 + double(raw_mean_phase_err) * 0.40)
            : double(raw_mean_phase_err);
        has_smoothed_phase_ = true;
    } else if (phase_count_ > 0) {
        raw_mean_phase_err = float(std::clamp(phase_sum_ms_ / double(phase_count_), -5.0, 5.0));
        smoothed_phase_err_ms_ = has_smoothed_phase_
            ? (smoothed_phase_err_ms_ * 0.55 + double(raw_mean_phase_err) * 0.45)
            : double(raw_mean_phase_err);
        has_smoothed_phase_ = true;
    } else if (has_smoothed_phase_) {
        smoothed_phase_err_ms_ *= 0.6;
    }

    float mean_phase_err = float(has_smoothed_phase_ ? smoothed_phase_err_ms_ : double(raw_mean_phase_err));
    if (phase_repeats && mean_phase_err > 0.0f) {
        mean_phase_err = 0.0f;
    }
    last_raw_phase_err_ms_ = raw_mean_phase_err;
    last_adj_phase_err_ms_ = mean_phase_err;

    const uint16_t client_repeat_delta = uint16_t(std::min<uint64_t>(UINT16_MAX, repeat_count_));
    const uint16_t decode_repeat_delta = uint16_t(std::min<uint64_t>(UINT16_MAX, decode_repeat_count_));
    const float rx_span_win = window_rx_span_count_ > 0
        ? float(window_rx_span_sum_ms_ / double(window_rx_span_count_))
        : 0.0f;
    const float pkt_gap_win = float(window_pkt_gap_max_ms_);

    rtt_sum_ms_ = 0.0;
    rtt_count_ = 0;
    phase_sum_ms_ = 0.0;
    phase_count_ = 0;
    win_lead_count_ = 0;
    has_window_min_lead_ = false;
    window_min_lead_ms_ = 0.0;
    window_rx_span_sum_ms_ = 0.0;
    window_rx_span_count_ = 0;
    window_pkt_gap_max_ms_ = 0.0;
    repeat_count_ = 0;
    decode_repeat_count_ = 0;
    new_count_ = 0;

    const uint16_t max_burst = max_burst_loss_.exchange(0, std::memory_order_relaxed);
    uint8_t fb_plain[kPayloadSize];
    EncodePayload(fb_plain, sup_delta, drop_delta, mean_rtt, mean_phase_err, rep_delta, max_burst,
                  client_repeat_delta, rx_span_win, pkt_gap_win,
                  decode_repeat_delta, gpu_decode_ms, ping_min_rtt_ms,
                  gpu_draw_ms, wait_period_ratio);

    DatagramHeader fh;
    fh.version = kProtocolVersion;
    fh.channel = Channel::Feedback;
    fh.flags = 0;
    fh.session_id = kSessionId;
    fh.sequence = seq_++;
    fh.frame_index = last_sent_pose_id;
    fh.fragment_index = 0;
    fh.fragment_count = 1;
    fh.view_index = 0;
    uint8_t fb_dgram[kDatagramHeaderSize + sizeof(fb_plain) + kTagSize];
    fh.WriteTo(fb_dgram);
    ProtectDatagram(keys, fh, fb_plain, sizeof(fb_plain), fb_dgram + kDatagramHeaderSize);
    if (tcp != nullptr) {
        tcp->SendDatagram(fb_dgram, sizeof(fb_dgram));
    } else {
        sendto(sock, fb_dgram, sizeof(fb_dgram), MSG_DONTWAIT, reinterpret_cast<const sockaddr*>(&peer), sizeof(peer));
    }
}

} // namespace pyrolinkvr
