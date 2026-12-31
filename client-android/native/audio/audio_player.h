#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <vector>

struct AAudioStreamStruct;

namespace pyrolinkvr {

/// Low-latency AAudio stereo PCM16 output fed by network Channel::Audio datagrams.
class AudioPlayer {
public:
    static constexpr int kDefaultSampleRate = 48000;
    static constexpr int kDefaultChannels = 2;

    ~AudioPlayer();

    void PushPcm(const int16_t* samples, size_t frame_count, int sample_rate, int channels);
    // Proactively expands the jitter target before an underrun when Wi-Fi packet gaps spike.
    void NotifyPacketGapMs(double pkt_gap_max_ms);
    void Stop();

    uint64_t packets_received() const { return packets_received_.load(std::memory_order_relaxed); }
    uint64_t underruns() const { return underruns_.load(std::memory_order_relaxed); }
    int adaptive_target_ms() const { return adaptive_target_ms_.load(std::memory_order_relaxed); }

private:
    bool EnsureStarted(int sample_rate, int channels);
    int OnData(void* audio_data, int32_t num_frames);
    static int Callback(AAudioStreamStruct* stream, void* user_data, void* audio_data, int32_t num_frames);
    static void ErrorCallback(AAudioStreamStruct* stream, void* user_data, int32_t error);

    // Power-of-two stereo frame ring (~341 ms @ 48 kHz) with atomic SPSC read/write cursors.
    static constexpr size_t kRingFrames = 16384;
    static constexpr size_t kRingMask = kRingFrames - 1;
    static constexpr int kMinTargetMs = 24;
    static constexpr int kMaxTargetMs = 64;
    static constexpr double kOpenRetryCooldownMs = 3000.0;
    std::vector<int16_t> ring_;
    std::atomic<size_t> write_pos_{0};
    std::atomic<size_t> read_pos_{0};
    std::atomic<bool> primed_{false};
    std::atomic<bool> needs_restart_{false};

    // Clickless fade / continuity & adaptive jitter state (owned solely by the AAudio callback once started).
    float last_sample_[2]{};
    int32_t fade_in_rem_ = 0;
    size_t clean_frames_ = 0;
    size_t startup_grace_frames_ = 0;
    std::atomic<int> adaptive_target_ms_{kMinTargetMs};

    AAudioStreamStruct* stream_ = nullptr;
    int sample_rate_ = 0;
    int channels_ = 0;
    bool open_failed_ = false;
    double last_open_fail_ms_ = 0.0;
    std::mutex push_mutex_;
    std::atomic<uint64_t> packets_received_{0};
    std::atomic<uint64_t> underruns_{0};
};

} // namespace pyrolinkvr
