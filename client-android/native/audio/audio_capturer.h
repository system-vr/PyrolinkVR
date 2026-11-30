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
    bool is_running() const { return running_.load(std::memory_order_relaxed); }

private:
    static int Callback(AAudioStreamStruct* stream, void* user_data, void* audio_data, int32_t num_frames);
    void PushSamples(const int16_t* samples, size_t frame_count);

    static constexpr size_t kRingFrames = 16384;
    static constexpr size_t kRingMask = kRingFrames - 1;
    std::vector<int16_t> ring_;
    std::atomic<size_t> write_pos_{0};
    std::atomic<size_t> read_pos_{0};
    std::atomic<bool> running_{false};
    AAudioStreamStruct* stream_ = nullptr;
};

} // namespace pyrolinkvr
