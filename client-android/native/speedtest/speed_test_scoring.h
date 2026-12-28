// Settled per-tier speed test scorer for UDP/TCP stepped-rate download probes.
#pragma once

#include <algorithm>
#include <cstdint>

namespace pyrolinkvr {

// Tracks clean sustained throughput per offered rate tier rather than promoting any single
// short 220 ms burst window. Discards the initial settle period of each tier while router/AP
// queues fill, evaluates loss across the entire settled span (including tail drops detected
// by the next tier's sequence number or the SPDE total-sent count), and caps each tier's
// scored throughput at 1.05x its offered rate to prevent burst-drain overshoot.
class SpeedTestTierScorer {
public:
    static constexpr double kSettleMs = 250.0;
    static constexpr double kMinScoredDurationMs = 200.0;
    static constexpr double kMaxCleanLossPct = 1.0;
    static constexpr float kOfferedCapMultiplier = 1.05f;

    void Reset() {
        active_ = false;
        tier_offered_x10_ = 0;
        tier_start_ms_ = 0.0;
        settled_ = false;
        settled_start_ms_ = 0.0;
        settled_last_ms_ = 0.0;
        settled_first_seq_ = 0;
        settled_last_seq_ = 0;
        settled_bytes_ = 0;
        settled_pkts_ = 0;
        peak_clean_mbps_ = 0.0f;
    }

    void OnPacket(uint32_t seq, uint32_t offered_x10, uint64_t packet_bytes, double rx_now_ms) {
        if (!active_) {
            StartTier(offered_x10, rx_now_ms);
        } else if (offered_x10 != tier_offered_x10_) {
            // Ignore late out-of-order stragglers from an earlier lower tier.
            if (offered_x10 < tier_offered_x10_) {
                return;
            }
            FinalizeCurrentTier(rx_now_ms, seq, /*has_next_seq=*/true);
            StartTier(offered_x10, rx_now_ms);
        }

        if ((rx_now_ms - tier_start_ms_) < kSettleMs) {
            return;
        }

        if (!settled_) {
            settled_ = true;
            settled_start_ms_ = rx_now_ms;
            settled_last_ms_ = rx_now_ms;
            settled_first_seq_ = seq;
            settled_last_seq_ = seq;
        } else {
            if (rx_now_ms > settled_last_ms_) settled_last_ms_ = rx_now_ms;
            if (static_cast<int32_t>(seq - settled_first_seq_) < 0) settled_first_seq_ = seq;
            if (static_cast<int32_t>(seq - settled_last_seq_) > 0) settled_last_seq_ = seq;
        }

        settled_bytes_ += packet_bytes;
        settled_pkts_++;
    }

    // Evaluates the final active tier when SPDE arrives (with has_end_seq=true and end_seq set
    // to the total packets sent) or when the receive loop times out (has_end_seq=false).
    void Finalize(double end_ms, uint32_t end_seq = 0, bool has_end_seq = false) {
        if (!active_) {
            return;
        }
        FinalizeCurrentTier(end_ms, end_seq, has_end_seq);
        active_ = false;
    }

    float peak_clean_mbps() const { return peak_clean_mbps_; }

private:
    void StartTier(uint32_t offered_x10, double now_ms) {
        active_ = true;
        tier_offered_x10_ = offered_x10;
        tier_start_ms_ = now_ms;
        settled_ = false;
        settled_start_ms_ = 0.0;
        settled_last_ms_ = 0.0;
        settled_first_seq_ = 0;
        settled_last_seq_ = 0;
        settled_bytes_ = 0;
        settled_pkts_ = 0;
    }

    void FinalizeCurrentTier(double end_ms, uint32_t next_seq, bool has_next_seq) {
        if (!settled_ || settled_pkts_ < 2) {
            return;
        }

        const double effective_end_ms = std::max(settled_last_ms_, end_ms);
        const double elapsed_ms = effective_end_ms - settled_start_ms_;
        if (elapsed_ms < kMinScoredDurationMs) {
            return;
        }

        const int32_t span = static_cast<int32_t>(settled_last_seq_ - settled_first_seq_);
        uint64_t expected_pkts = (span >= 0)
            ? (static_cast<uint64_t>(span) + 1u)
            : settled_pkts_;
        if (has_next_seq &&
            static_cast<int32_t>(next_seq - settled_last_seq_) > 0 &&
            static_cast<int32_t>(next_seq - settled_first_seq_) > 0) {
            expected_pkts = static_cast<uint64_t>(static_cast<uint32_t>(next_seq - settled_first_seq_));
        }

        const double loss_pct = expected_pkts > settled_pkts_
            ? (100.0 * double(expected_pkts - settled_pkts_) / double(expected_pkts))
            : 0.0;
        if (loss_pct >= kMaxCleanLossPct) {
            return;
        }

        float tier_mbps = static_cast<float>((static_cast<double>(settled_bytes_) * 8.0) / (elapsed_ms * 1000.0));
        const float offered_mbps = static_cast<float>(tier_offered_x10_) * 0.1f;
        if (offered_mbps > 0.0f) {
            tier_mbps = std::min(tier_mbps, offered_mbps * kOfferedCapMultiplier);
        }
        if (tier_mbps > peak_clean_mbps_) {
            peak_clean_mbps_ = tier_mbps;
        }
    }

    bool active_ = false;
    uint32_t tier_offered_x10_ = 0;
    double tier_start_ms_ = 0.0;
    bool settled_ = false;
    double settled_start_ms_ = 0.0;
    double settled_last_ms_ = 0.0;
    uint32_t settled_first_seq_ = 0;
    uint32_t settled_last_seq_ = 0;
    uint64_t settled_bytes_ = 0;
    uint64_t settled_pkts_ = 0;
    float peak_clean_mbps_ = 0.0f;
};

} // namespace pyrolinkvr
