// UDP downlink throughput & jitter speed test worker for the VR lobby.
#pragma once

#include <atomic>
#include <cstdint>
#include <mutex>
#include <string>
#include <thread>

namespace pyrolinkvr {

// Runs the 'SPD1'/'SPD2'/'SPDE'/'SPD0' UDP speed test probe on a dedicated worker thread
// and publishes progress snapshots for polling by JNI/lobby UI.
class SpeedTestWorker {
public:
    static constexpr int kDefaultDurationMs = 12000;
    static constexpr int kDefaultMaxMbps = 2000;

    struct Stats {
        bool ui_active = false;
        bool running = false;
        bool completed = false;
        float progress = 0.0f;
        float current_mbps = 0.0f;
        float peak_clean_mbps = 0.0f;
        float avg_mbps = 0.0f;
        float offered_mbps = 0.0f;
        float loss_pct = 0.0f;
        float jitter_ms = 0.0f;
        uint64_t packets_received = 0;
        uint64_t packets_lost = 0;
        std::string error;
    };

    SpeedTestWorker() = default;
    ~SpeedTestWorker();

    SpeedTestWorker(const SpeedTestWorker&) = delete;
    SpeedTestWorker& operator=(const SpeedTestWorker&) = delete;

    // Launches a new speed test worker thread against host_ip:port.
    // engine_stop_requested is observed alongside internal worker stop so shutdown aborts promptly.
    void Start(const std::string& host_ip, int port, int duration_ms, int max_mbps,
               const std::atomic<bool>& engine_stop_requested);

    // Stops the worker thread. If exit_ui_mode is true, exits speed test UI mode and returns
    // true if UI mode had previously been active.
    bool Stop(bool exit_ui_mode = true);

    Stats GetStats() const;

    bool ui_active() const { return ui_active_.load(std::memory_order_acquire); }
    double vortex_start_ms() const { return vortex_start_ms_.load(std::memory_order_relaxed); }

private:
    void StopWorker();
    void RunWorker(std::string host_ip, int port, int duration_ms, int max_mbps,
                   const std::atomic<bool>& engine_stop_requested);

    std::thread thread_;
    std::atomic<bool> ui_active_{false};
    std::atomic<bool> worker_stop_{false};
    std::atomic<double> vortex_start_ms_{0.0};
    mutable std::mutex mutex_;
    Stats stats_{};
};

} // namespace pyrolinkvr
