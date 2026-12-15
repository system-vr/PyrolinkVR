#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <vector>

struct AAudioStreamStruct;

namespace pyrolinkvr {

/// Low-latency AAudio mono PCM16 microphone capture feeding an SPSC lock-free ring buffer.
/// ClientEngine drains chunks on the OpenXR thread and encrypts them over Channel::Audio.
class AudioCapturer {
public:
    static constexpr int kSampleRate = 48000;
    static constexpr int kChannels = 1;
    static constexpr size_t kChunkFrames = 480; // 10 ms @ 48 kHz = 960 bytes PCM

    ~AudioCapturer();

    bool Start();
    void Stop();

    /// Copies up to max_frames (typically kChunkFrames) into dst. Returns frame count read.
    size_t PopFrames(int16_t* dst, size_t max_frames);
    /// Pops exactly frames (default kChunkFrames) if available; returns false if fewer are buffered.
    bool PopExactChunk(int16_t* dst, size_t frames = kChunkFrames);

    bool is_running() const { return running_.load(std::memory_order_acquire); }
    bool ConsumeRestartRequest() { return needs_restart_.exchange(false, std::memory_order_acq_rel); }
    uint64_t OverflowCount() const { return overflows_.load(std::memory_order_relaxed); }
    uint32_t ActualSampleRate() const { return actual_sample_rate_; }
    uint32_t ActualChannels() const { return actual_channels_; }

private:
    static int Callback(AAudioStreamStruct* stream, void* user_data, void* audio_data, int32_t num_frames);
    static void ErrorCallback(AAudioStreamStruct* stream, void* user_data, int32_t error);
    void PushSamples(const int16_t* samples, size_t frame_count);

    static constexpr size_t kRingFrames = 16384;
    static constexpr size_t kRingMask = kRingFrames - 1;
    std::vector<int16_t> ring_;
    std::atomic<size_t> write_pos_{0};
    std::atomic<size_t> read_pos_{0};
    std::atomic<bool> running_{false};
    std::atomic<bool> needs_restart_{false};
    std::atomic<uint64_t> overflows_{0};
    uint32_t actual_sample_rate_{static_cast<uint32_t>(kSampleRate)};
    uint32_t actual_channels_{static_cast<uint32_t>(kChannels)};
    AAudioStreamStruct* stream_ = nullptr;
};

} // namespace pyrolinkvr
