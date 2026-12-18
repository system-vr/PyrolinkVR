// 10 Hz feedback accumulator, VSync phase-lead tracker, and Channel::Feedback transmitter.
#pragma once

#include "phase_math.h"
#include "transport.h"

#include <netinet/in.h>
#include <array>
#include <atomic>
#include <cstdint>

namespace pyrolinkvr {

// Accumulates per-frame arrival phase error, delivery RTT, repeat/drop/fec counters,
// Wi-Fi airtime span metrics, and burst packet-loss runs, sending encrypted 42-byte
// feedback packets every 100 ms.
class FeedbackSender {
public:
    static constexpr size_t kPayloadSize = 50;

    void ResetSession();
    void SetUsbTransport(bool is_usb) { is_usb_transport_ = is_usb; }
    bool IsUsbTransport() const { return is_usb_transport_; }

    // Thread-safe max-hold invoked from the receive thread on FEC/frame burst losses.
    void RecordBurstLossRun(uint16_t run);

    // Records a repeated display period (in_flight=true means headset decode/pipeline slow,
    // false means no fresh frame arrived from link/PC).
    void RecordRepeat(bool in_flight = false, bool link_caused = true);

    // Records a freshly picked frame's signed display lead (positive=pre-wakeup,
    // negative=inside post-wakeup grace wait), optional delivery RTT, CPU decode submit time,
    // and Wi-Fi burst span metrics.
    void RecordNewFrame(double lead_ms, bool has_lead, double delivery_rtt_ms, bool has_rtt,
                        bool had_skipped, double decode_wall_ms = 0.0, double period_ms = 12.5,
                        double safe_wait_ms = 2.5, double rx_span_ms = 0.0, double pkt_gap_max_ms = 0.0,
                        int extra_buffer_frames = 0, bool recovering_single_queue = false);

    // Computes self-tuning [min, max] target arrival lead bounds from measured decode submit tail,
    // sub-period network delivery jitter tail, and repeat backoff headroom.
    static void ComputeTargetLeadBounds(double period_ms, double decode_tail_ms,
                                        double net_jitter_tail_ms, double repeat_bump_ms,
                                        double& out_min_lead, double& out_max_lead);

    // Guards phase error against commanding VSync slowdown while any frame in the window
    // already landed inside or dangerously close to the OpenXR wakeup margin.
    static float AdjustPhaseErrorForTailSafety(float raw_mean_err, double window_min_lead_ms,
                                             double target_lead_ms, uint64_t repeat_count,
                                             double cliff_guard_ms = 3.0);

    // Packs the 50-byte little-endian Channel::Feedback wire payload (preserving the 42-byte prefix).
    static void EncodePayload(uint8_t out[kPayloadSize], uint32_t sup_delta, uint32_t drop_delta,
                              float mean_rtt, float mean_phase_err, uint32_t rep_delta, uint16_t max_burst,
                              uint16_t client_repeat_delta = 0, float rx_span_ms = 0.0f,
                              float pkt_gap_max_ms = 0.0f, uint16_t decode_repeat_delta = 0,
                              float gpu_decode_ms = 0.0f, float ping_min_rtt_ms = 0.0f,
                              float gpu_draw_ms = 0.0f, float wait_period_ratio = 1.0f);

    // Sends a feedback datagram at 100 Hz / 10 Hz when due and sock >= 0 (or tcp != nullptr).
    void MaybeSend(double now_ms, int sock, const sockaddr_in& peer, const SessionKeys& keys,
                   float refresh_hz, uint32_t last_sent_pose_id,
                   uint64_t cur_superseded, uint64_t cur_dropped, uint64_t cur_fec_repairs,
                   float gpu_decode_ms = 0.0f, float ping_min_rtt_ms = 0.0f,
                   FramedTcpSocket* tcp = nullptr,
                   float gpu_draw_ms = 0.0f, float wait_period_ratio = 1.0f);

    double target_lead_ms() const { return target_lead_ms_; }
    double rf_burst_cushion_ms() const { return rf_burst_cushion_ms_; }
    float last_raw_phase_err_ms() const { return last_raw_phase_err_ms_; }
    float last_adj_phase_err_ms() const { return last_adj_phase_err_ms_; }

private:
    static constexpr size_t kHeadroomWindow = 48;
    static constexpr size_t kFeedbackWindowMax = 32;
    std::array<double, kHeadroomWindow> headroom_ring_{};
    size_t headroom_count_ = 0;
    size_t headroom_cursor_ = 0;
    std::array<double, kFeedbackWindowMax> win_lead_ring_{};
    size_t win_lead_count_ = 0;
    double last_period_ms_ = 12.5;

    std::atomic<uint16_t> max_burst_loss_{0};
    double last_feedback_ms_ = 0.0;
    uint64_t last_superseded_ = 0;
    uint64_t last_dropped_ = 0;
    uint64_t last_fec_repairs_ = 0;
    double rtt_sum_ms_ = 0.0;
    uint64_t rtt_count_ = 0;
    double phase_sum_ms_ = 0.0;
    uint64_t phase_count_ = 0;
    bool has_window_min_lead_ = false;
    double window_min_lead_ms_ = 0.0;
    bool has_lead_ema_ = false;
    double lead_mean_ms_ = 0.0;
    double lead_jitter_mad_ms_ = 0.5;
    double safe_wait_ms_ = 2.5;
    bool has_smoothed_phase_ = false;
    double smoothed_phase_err_ms_ = 0.0;
    double window_rx_span_sum_ms_ = 0.0;
    uint64_t window_rx_span_count_ = 0;
    double window_pkt_gap_max_ms_ = 0.0;
    double smoothed_decode_ms_ = 0.0;
    double decode_tail_ms_ = 1.5;
    double min_delivery_rtt_ms_ = 0.0;
    double net_jitter_tail_ms_ = 1.5;
    double repeat_bump_ms_ = 0.0;
    double rf_burst_cushion_ms_ = 0.0;
    bool is_usb_transport_ = false;
    int extra_buffer_frames_ = 0;
    bool recovering_single_queue_ = false;
    uint64_t repeat_count_ = 0;
    uint64_t decode_repeat_count_ = 0;
    uint64_t new_count_ = 0;
    double target_lead_ms_ = 3.5;
    float last_raw_phase_err_ms_ = 0.0f;
    float last_adj_phase_err_ms_ = 0.0f;
    uint32_t seq_ = 0;
};

} // namespace pyrolinkvr
