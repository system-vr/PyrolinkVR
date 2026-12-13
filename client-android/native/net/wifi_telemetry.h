// Passive Wi-Fi radio-link telemetry ring buffer and fade/roam/rate-drop event detector.
#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <climits>
#include <cstdint>
#include <mutex>

namespace pyrolinkvr {

struct WifiSample {
    double ts_ms = 0.0;
    int rssi_dbm = INT_MIN;
    int freq_mhz = 0;
    int link_mbps = 0;
    int rx_mbps = -1;
    int tx_mbps = -1;
};

struct WifiEvents {
    bool fade = false;
    int fade_prev_rssi = 0;
    int fade_new_rssi = 0;
    double fade_dt_s = 0.0;

    bool roam = false;
    int roam_prev_freq = 0;
    int roam_new_freq = 0;

    bool rate_drop = false;
    int rate_prev_mbps = 0;
    int rate_new_mbps = 0;
    int rate_rssi = INT_MIN;
};

struct WifiWindowSummary {
    int rssi_last = INT_MIN;
    int rssi_min = INT_MIN;
    int rssi_max = INT_MIN;
    int freq_mhz = 0;
    int link_mbps = 0;
    int rx_mbps = -1;
    int tx_mbps = -1;
    int samples = 0;
    uint32_t fade_events = 0;
    uint32_t roam_events = 0;
    uint32_t rate_drop_events = 0;
};

struct HostLagSummary {
    uint64_t total_pkts = 0;
    uint64_t kts_pkts = 0;
    uint64_t gt2ms_pkts = 0;
    uint64_t anomalies = 0;
    uint32_t p50_us = 0;
    uint32_t p95_us = 0;
    uint32_t max_us = 0;
};

// Lock-free-friendly per-window histogram of host-side RX lag (u_rt_ns - k_rt_ns from SO_TIMESTAMPNS).
// Single-writer on rx_thread_ (Record), single-reader on render thread (ConsumeWindow).
class HostLagTracker {
public:
    static constexpr size_t kNumEdges = 12;
    static constexpr uint32_t kEdgesUs[kNumEdges] = {
        100, 250, 500, 750, 1000, 1500, 2000, 3000, 4000, 6000, 8000, 12000
    };

    void Reset() {
        for (auto& b : bins_) b.store(0, std::memory_order_relaxed);
        total_pkts_.store(0, std::memory_order_relaxed);
        kts_pkts_.store(0, std::memory_order_relaxed);
        gt2ms_pkts_.store(0, std::memory_order_relaxed);
        anomalies_.store(0, std::memory_order_relaxed);
        max_us_.store(0, std::memory_order_relaxed);
    }

    // Lock-free hot path called on rx_thread_ for every UDP datagram (50-65k pkt/s).
    void Record(bool has_k, int64_t lag_ns) noexcept {
        total_pkts_.fetch_add(1, std::memory_order_relaxed);
        if (!has_k) return;
        if (lag_ns < 0 || lag_ns > 500000000LL) {
            anomalies_.fetch_add(1, std::memory_order_relaxed);
            return;
        }
        kts_pkts_.fetch_add(1, std::memory_order_relaxed);
        const uint32_t us = uint32_t(lag_ns / 1000LL);
        uint32_t prev_max = max_us_.load(std::memory_order_relaxed);
        while (us > prev_max &&
               !max_us_.compare_exchange_weak(prev_max, us, std::memory_order_relaxed)) {
        }
        if (us > 2000u) gt2ms_pkts_.fetch_add(1, std::memory_order_relaxed);
        size_t idx = kNumEdges;
        for (size_t i = 0; i < kNumEdges; ++i) {
            if (us <= kEdgesUs[i]) { idx = i; break; }
        }
        bins_[idx].fetch_add(1, std::memory_order_relaxed);
    }

    HostLagSummary ConsumeWindow() {
        HostLagSummary out{};
        std::array<uint64_t, kNumEdges + 1> snap{};
        for (size_t i = 0; i <= kNumEdges; ++i) {
            snap[i] = bins_[i].exchange(0, std::memory_order_relaxed);
        }
        out.total_pkts = total_pkts_.exchange(0, std::memory_order_relaxed);
        out.kts_pkts = kts_pkts_.exchange(0, std::memory_order_relaxed);
        out.gt2ms_pkts = gt2ms_pkts_.exchange(0, std::memory_order_relaxed);
        out.anomalies = anomalies_.exchange(0, std::memory_order_relaxed);
        out.max_us = max_us_.exchange(0, std::memory_order_relaxed);
        out.p50_us = Percentile(snap, out.kts_pkts, 0.50f);
        out.p95_us = Percentile(snap, out.kts_pkts, 0.95f);
        return out;
    }

private:
    static uint32_t Percentile(const std::array<uint64_t, kNumEdges + 1>& bins, uint64_t total, float p) {
        if (total == 0) return 0;
        uint64_t want = uint64_t(p * float(total) + 0.5f);
        if (want == 0) want = 1;
        uint64_t acc = 0;
        for (size_t i = 0; i <= kNumEdges; ++i) {
            acc += bins[i];
            if (acc >= want) {
                return (i == kNumEdges) ? kEdgesUs[kNumEdges - 1] : kEdgesUs[i];
            }
        }
        return kEdgesUs[kNumEdges - 1];
    }

    std::array<std::atomic<uint64_t>, kNumEdges + 1> bins_{};
    std::atomic<uint64_t> total_pkts_{0};
    std::atomic<uint64_t> kts_pkts_{0};
    std::atomic<uint64_t> gt2ms_pkts_{0};
    std::atomic<uint64_t> anomalies_{0};
    std::atomic<uint32_t> max_us_{0};
};

// Stores 2 Hz Wi-Fi connection samples in a 64-entry ring (~32 s lookback), detects
// fade / roam / rate-drop events with 5 s cooldowns, and produces per-window summaries.
class WifiTelemetryTracker {
public:
    static constexpr size_t kRingSize = 64;
    static constexpr int kInvalidRssi = -127;
    static constexpr double kEventCooldownMs = 5000.0;

    static bool IsValidRssi(int rssi_dbm) {
        return rssi_dbm != kInvalidRssi && rssi_dbm >= -120 && rssi_dbm <= 0;
    }

    static const char* BandLabel(int freq_mhz) {
        if (freq_mhz >= 5925) return "6G";
        if (freq_mhz >= 4900) return "5G";
        if (freq_mhz > 0 && freq_mhz < 2484) return "2.4G";
        return "?";
    }

    void Reset() {
        std::lock_guard<std::mutex> lk(mu_);
        ring_.fill(WifiSample{});
        head_ = 0;
        count_ = 0;
        has_valid_rssi_ = false;
        last_rssi_ = INT_MIN;
        last_rssi_ts_ms_ = 0.0;
        last_freq_ = 0;
        last_link_ = 0;
        last_rx_ = -1;
        last_tx_ = -1;
        last_fade_event_ms_ = -1e9;
        last_roam_event_ms_ = -1e9;
        last_rate_event_ms_ = -1e9;
        win_fade_ = 0;
        win_roam_ = 0;
        win_rate_drop_ = 0;
    }

    WifiEvents RecordSample(double now_ms, int freq_mhz, int link_mbps, int rssi_dbm,
                            int rx_mbps, int tx_mbps) {
        WifiEvents ev{};
        std::lock_guard<std::mutex> lk(mu_);

        const bool rssi_ok = IsValidRssi(rssi_dbm);
        if (rssi_ok) {
            if (has_valid_rssi_) {
                const int delta = rssi_dbm - last_rssi_;
                if (delta <= -6 && rssi_dbm <= -60 &&
                    (now_ms - last_fade_event_ms_) >= kEventCooldownMs) {
                    ev.fade = true;
                    ev.fade_prev_rssi = last_rssi_;
                    ev.fade_new_rssi = rssi_dbm;
                    ev.fade_dt_s = std::max(0.0, (now_ms - last_rssi_ts_ms_) * 0.001);
                    last_fade_event_ms_ = now_ms;
                    win_fade_++;
                }
            }
            last_rssi_ = rssi_dbm;
            last_rssi_ts_ms_ = now_ms;
            has_valid_rssi_ = true;
        }

        if (freq_mhz > 0) {
            if (last_freq_ > 0 && freq_mhz != last_freq_ &&
                (now_ms - last_roam_event_ms_) >= kEventCooldownMs) {
                ev.roam = true;
                ev.roam_prev_freq = last_freq_;
                ev.roam_new_freq = freq_mhz;
                last_roam_event_ms_ = now_ms;
                win_roam_++;
            }
            last_freq_ = freq_mhz;
        }

        if (link_mbps > 0) {
            if (last_link_ > 0 && link_mbps * 4 <= last_link_ * 3 &&
                (now_ms - last_rate_event_ms_) >= kEventCooldownMs) {
                ev.rate_drop = true;
                ev.rate_prev_mbps = last_link_;
                ev.rate_new_mbps = link_mbps;
                ev.rate_rssi = rssi_ok ? rssi_dbm : last_rssi_;
                last_rate_event_ms_ = now_ms;
                win_rate_drop_++;
            }
            last_link_ = link_mbps;
        }

        if (rx_mbps > 0) last_rx_ = rx_mbps;
        if (tx_mbps > 0) last_tx_ = tx_mbps;

        if (rssi_ok) {
            ring_[head_] = WifiSample{
                now_ms,
                rssi_dbm,
                freq_mhz > 0 ? freq_mhz : last_freq_,
                link_mbps > 0 ? link_mbps : last_link_,
                rx_mbps > 0 ? rx_mbps : -1,
                tx_mbps > 0 ? tx_mbps : -1,
            };
            head_ = (head_ + 1) % kRingSize;
            if (count_ < kRingSize) count_++;
        }
        return ev;
    }

    WifiWindowSummary ConsumeWindowSummary(double window_start_ms) {
        WifiWindowSummary out{};
        std::lock_guard<std::mutex> lk(mu_);
        out.freq_mhz = last_freq_;
        out.link_mbps = last_link_;
        out.rx_mbps = last_rx_;
        out.tx_mbps = last_tx_;
        out.rssi_last = has_valid_rssi_ ? last_rssi_ : INT_MIN;
        out.fade_events = win_fade_;
        out.roam_events = win_roam_;
        out.rate_drop_events = win_rate_drop_;
        win_fade_ = 0;
        win_roam_ = 0;
        win_rate_drop_ = 0;

        int rmin = INT_MAX;
        int rmax = INT_MIN;
        int n = 0;
        for (size_t i = 0; i < count_; ++i) {
            const WifiSample& s = ring_[i];
            if (s.ts_ms < window_start_ms || !IsValidRssi(s.rssi_dbm)) continue;
            if (s.rssi_dbm < rmin) rmin = s.rssi_dbm;
            if (s.rssi_dbm > rmax) rmax = s.rssi_dbm;
            n++;
        }
        out.samples = n;
        if (n > 0) {
            out.rssi_min = rmin;
            out.rssi_max = rmax;
        } else if (has_valid_rssi_) {
            out.rssi_min = last_rssi_;
            out.rssi_max = last_rssi_;
        }
        return out;
    }

private:
    mutable std::mutex mu_;
    std::array<WifiSample, kRingSize> ring_{};
    size_t head_ = 0;
    size_t count_ = 0;
    bool has_valid_rssi_ = false;
    int last_rssi_ = INT_MIN;
    double last_rssi_ts_ms_ = 0.0;
    int last_freq_ = 0;
    int last_link_ = 0;
    int last_rx_ = -1;
    int last_tx_ = -1;
    double last_fade_event_ms_ = -1e9;
    double last_roam_event_ms_ = -1e9;
    double last_rate_event_ms_ = -1e9;
    uint32_t win_fade_ = 0;
    uint32_t win_roam_ = 0;
    uint32_t win_rate_drop_ = 0;
};

} // namespace pyrolinkvr
