#include "audio/audio_capturer.h"
#include "log.h"

#include <pulse/error.h>
#include <pulse/simple.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <thread>
#include <vector>

namespace pyrolinkvr {

namespace {

struct LinuxAudioCapturerState {
    pa_simple* pa = nullptr;
    std::atomic<bool> stop{false};
    std::thread reader;
};

} // namespace

AudioCapturer::~AudioCapturer() {
    Stop();
}

bool AudioCapturer::Start() {
    if (running_.load(std::memory_order_relaxed)) return true;

    ring_.assign(kRingFrames * kChannels, 0);
    write_pos_.store(0, std::memory_order_relaxed);
    read_pos_.store(0, std::memory_order_relaxed);
    needs_restart_.store(false, std::memory_order_relaxed);
    overflows_.store(0, std::memory_order_relaxed);
    actual_sample_rate_ = static_cast<uint32_t>(kSampleRate);
    actual_channels_ = static_cast<uint32_t>(kChannels);

    pa_sample_spec ss{};
    ss.format = PA_SAMPLE_S16LE;
    ss.rate = kSampleRate;
    ss.channels = kChannels;

    pa_buffer_attr attr{};
    attr.maxlength = static_cast<uint32_t>(-1);
    attr.fragsize = static_cast<uint32_t>(kChunkFrames * kChannels * sizeof(int16_t));

    int err = 0;
    pa_simple* pa = pa_simple_new(
        nullptr, "PyrolinkVR", PA_STREAM_RECORD, nullptr,
        "VR Microphone", &ss, nullptr, &attr, &err);
    if (!pa) {
        CLOG("audio mic: PulseAudio record open failed: %s (mic uplink disabled)", pa_strerror(err));
        return false;
    }

    auto* st = new LinuxAudioCapturerState();
    st->pa = pa;
    running_.store(true, std::memory_order_release);
    st->reader = std::thread([this, st]() {
        std::vector<int16_t> buf(kChunkFrames * kChannels, 0);
        while (!st->stop.load(std::memory_order_acquire)) {
            int rerr = 0;
            if (pa_simple_read(st->pa, buf.data(), buf.size() * sizeof(int16_t), &rerr) < 0) {
                CLOG("audio mic: pa_simple_read failed: %s", pa_strerror(rerr));
                needs_restart_.store(true, std::memory_order_release);
                break;
            }
            PushSamples(buf.data(), kChunkFrames);
        }
    });

    stream_ = reinterpret_cast<AAudioStreamStruct*>(st);
    CLOG("audio mic: started PulseAudio input (%d Hz, %d ch)", kSampleRate, kChannels);
    return true;
}

void AudioCapturer::Stop() {
    running_.store(false, std::memory_order_release);
    if (stream_) {
        auto* st = reinterpret_cast<LinuxAudioCapturerState*>(stream_);
        st->stop.store(true, std::memory_order_release);
        if (st->reader.joinable()) st->reader.join();
        if (st->pa) {
            pa_simple_free(st->pa);
            st->pa = nullptr;
        }
        delete st;
        stream_ = nullptr;
    }
}

void AudioCapturer::PushSamples(const int16_t* samples, size_t frame_count) {
    if (!samples || frame_count == 0) return;
    size_t w = write_pos_.load(std::memory_order_relaxed);
    const size_t r = read_pos_.load(std::memory_order_acquire);
    const size_t free_frames = (w - r < kRingFrames) ? (kRingFrames - (w - r)) : 0;
    if (frame_count > free_frames) {
        overflows_.fetch_add(1, std::memory_order_relaxed);
    }
    const size_t take = std::min(frame_count, free_frames);
    for (size_t i = 0; i < take; ++i) {
        ring_[(w + i) & kRingMask] = samples[i];
    }
    write_pos_.store(w + take, std::memory_order_release);
}

size_t AudioCapturer::PopFrames(int16_t* dst, size_t max_frames) {
    if (!dst || max_frames == 0 || !running_.load(std::memory_order_acquire)) return 0;
    const size_t r = read_pos_.load(std::memory_order_relaxed);
    const size_t w = write_pos_.load(std::memory_order_acquire);
    const size_t avail = w - r;
    const size_t take = std::min(max_frames, avail);
    for (size_t i = 0; i < take; ++i) {
        dst[i] = ring_[(r + i) & kRingMask];
    }
    read_pos_.store(r + take, std::memory_order_release);
    return take;
}

bool AudioCapturer::PopExactChunk(int16_t* dst, size_t frames) {
    if (!dst || frames == 0 || !running_.load(std::memory_order_acquire)) return false;
    const size_t r = read_pos_.load(std::memory_order_relaxed);
    const size_t w = write_pos_.load(std::memory_order_acquire);
    if (w - r < frames) return false;
    for (size_t i = 0; i < frames; ++i) {
        dst[i] = ring_[(r + i) & kRingMask];
    }
    read_pos_.store(r + frames, std::memory_order_release);
    return true;
}

int AudioCapturer::Callback(AAudioStreamStruct*, void*, void*, int32_t) {
    return 0;
}

void AudioCapturer::ErrorCallback(AAudioStreamStruct*, void*, int32_t) {
}

} // namespace pyrolinkvr
