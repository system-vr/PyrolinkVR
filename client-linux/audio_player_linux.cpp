#include "audio/audio_player.h"
#include "log.h"

#include <pulse/error.h>
#include <pulse/simple.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstring>
#include <thread>
#include <vector>

namespace pyrolinkvr {

namespace {

struct LinuxAudioPlayerState {
    pa_simple* pa = nullptr;
    std::atomic<bool> stop{false};
    std::thread writer;
};

} // namespace

AudioPlayer::~AudioPlayer() {
    Stop();
}

void AudioPlayer::Stop() {
    std::lock_guard<std::mutex> lk(push_mutex_);
    if (stream_) {
        auto* st = reinterpret_cast<LinuxAudioPlayerState*>(stream_);
        st->stop.store(true, std::memory_order_release);
        if (st->writer.joinable()) st->writer.join();
        if (st->pa) {
            int err = 0;
            pa_simple_flush(st->pa, &err);
            pa_simple_free(st->pa);
            st->pa = nullptr;
        }
        delete st;
        stream_ = nullptr;
    }
    sample_rate_ = 0;
    channels_ = 0;
    open_failed_ = false;
    primed_.store(false, std::memory_order_relaxed);
    needs_restart_.store(false, std::memory_order_relaxed);
    write_pos_.store(0, std::memory_order_relaxed);
    read_pos_.store(0, std::memory_order_relaxed);
    adaptive_target_ms_.store(kMinTargetMs, std::memory_order_relaxed);
}

void AudioPlayer::NotifyPacketGapMs(double pkt_gap_max_ms) {
    if (pkt_gap_max_ms > 20.0) {
        const int want = std::clamp(static_cast<int>(std::ceil(pkt_gap_max_ms)) + 8, kMinTargetMs, kMaxTargetMs);
        int cur = adaptive_target_ms_.load(std::memory_order_relaxed);
        if (want > cur) {
            adaptive_target_ms_.store(want, std::memory_order_relaxed);
        }
    }
}

bool AudioPlayer::EnsureStarted(int sample_rate, int channels) {
    if (stream_ && sample_rate == sample_rate_ && channels == channels_ &&
        !needs_restart_.load(std::memory_order_relaxed)) {
        return true;
    }
    if (open_failed_ && sample_rate == sample_rate_ && channels == channels_) {
        return false;
    }

    if (stream_) {
        auto* st = reinterpret_cast<LinuxAudioPlayerState*>(stream_);
        st->stop.store(true, std::memory_order_release);
        if (st->writer.joinable()) st->writer.join();
        if (st->pa) {
            int err = 0;
            pa_simple_flush(st->pa, &err);
            pa_simple_free(st->pa);
        }
        delete st;
        stream_ = nullptr;
    }

    sample_rate_ = sample_rate;
    channels_ = channels;
    ring_.assign(kRingFrames * static_cast<size_t>(channels), 0);
    write_pos_.store(0, std::memory_order_relaxed);
    read_pos_.store(0, std::memory_order_relaxed);
    primed_.store(false, std::memory_order_relaxed);
    needs_restart_.store(false, std::memory_order_relaxed);
    last_sample_[0] = last_sample_[1] = 0.0f;
    fade_in_rem_ = 0;
    clean_frames_ = 0;

    pa_sample_spec ss{};
    ss.format = PA_SAMPLE_S16LE;
    ss.rate = static_cast<uint32_t>(sample_rate);
    ss.channels = static_cast<uint8_t>(channels);

    pa_buffer_attr attr{};
    attr.maxlength = static_cast<uint32_t>(-1);
    attr.tlength = static_cast<uint32_t>((sample_rate / 50) * channels * 2); // 20 ms target buffer
    attr.prebuf = static_cast<uint32_t>(-1);
    attr.minreq = static_cast<uint32_t>((sample_rate / 200) * channels * 2); // 5 ms chunk
    attr.fragsize = static_cast<uint32_t>(-1);

    int err = 0;
    pa_simple* pa = pa_simple_new(
        nullptr, "PyrolinkVR", PA_STREAM_PLAYBACK, nullptr,
        "VR Stream Audio", &ss, nullptr, &attr, &err);
    if (!pa) {
        CLOG("audio: PulseAudio playback open failed: %s", pa_strerror(err));
        open_failed_ = true;
        return false;
    }

    auto* st = new LinuxAudioPlayerState();
    st->pa = pa;
    const int sr = sample_rate;
    const int ch = channels;
    st->writer = std::thread([this, st, sr, ch]() {
        const size_t chunk_frames = static_cast<size_t>(std::max(1, sr / 100)); // 10 ms
        std::vector<int16_t> out(chunk_frames * static_cast<size_t>(ch), 0);
        while (!st->stop.load(std::memory_order_acquire)) {
            OnData(out.data(), static_cast<int32_t>(chunk_frames));
            int werr = 0;
            if (pa_simple_write(st->pa, out.data(), out.size() * sizeof(int16_t), &werr) < 0) {
                CLOG("audio: pa_simple_write failed: %s", pa_strerror(werr));
                needs_restart_.store(true, std::memory_order_relaxed);
                break;
            }
        }
    });

    stream_ = reinterpret_cast<AAudioStreamStruct*>(st);
    open_failed_ = false;
    CLOG("audio: PulseAudio started %d Hz %d ch (20 ms target)", sample_rate, channels);
    return true;
}

void AudioPlayer::PushPcm(const int16_t* samples, size_t frame_count, int sample_rate, int channels) {
    if (!samples || frame_count == 0 || sample_rate <= 0 || (channels != 1 && channels != 2)) return;
    std::lock_guard<std::mutex> lk(push_mutex_);
    if (!EnsureStarted(sample_rate, channels)) return;

    packets_received_.fetch_add(1, std::memory_order_relaxed);

    const size_t r = read_pos_.load(std::memory_order_acquire);
    size_t w = write_pos_.load(std::memory_order_relaxed);
    const size_t used = w - r;
    const size_t free_frames = (used < kRingFrames) ? (kRingFrames - used) : 0;

    // Strict SPSC: producer NEVER mutates read_pos_. Drop excess incoming frames if full.
    const size_t to_write = std::min(frame_count, free_frames);
    if (to_write == 0) return;

    const size_t ch = static_cast<size_t>(channels_);
    for (size_t i = 0; i < to_write; ++i) {
        const size_t dst_idx = ((w + i) & kRingMask) * ch;
        for (size_t c = 0; c < ch; ++c) {
            ring_[dst_idx + c] = samples[i * ch + c];
        }
    }
    w += to_write;
    write_pos_.store(w, std::memory_order_release);

    const size_t target_frames =
        static_cast<size_t>((sample_rate_ * adaptive_target_ms_.load(std::memory_order_relaxed)) / 1000);
    if (!primed_.load(std::memory_order_relaxed) && (w - read_pos_.load(std::memory_order_acquire)) >= target_frames) {
        primed_.store(true, std::memory_order_release);
    }
}

int AudioPlayer::OnData(void* audio_data, int32_t num_frames) {
    auto* out = static_cast<int16_t*>(audio_data);
    const size_t ch = static_cast<size_t>(channels_);
    const size_t want = static_cast<size_t>(std::max(0, num_frames));
    if (want == 0 || ch == 0) return 0;

    if (!primed_.load(std::memory_order_acquire)) {
        std::memset(out, 0, want * ch * sizeof(int16_t));
        return 0;
    }

    size_t r = read_pos_.load(std::memory_order_relaxed);
    const size_t w = write_pos_.load(std::memory_order_acquire);
    size_t avail = w - r;

    // Consumer-side latency trim: if backlog exceeds ~80 ms (or 2x adaptive target),
    // skip ahead to ~40 ms (or adaptive target) so Wi-Fi stalls do not leave permanent audio lag.
    if (sample_rate_ > 0) {
        const size_t target_ms = static_cast<size_t>(adaptive_target_ms_.load(std::memory_order_relaxed));
        const size_t target_frames = std::max<size_t>((static_cast<size_t>(sample_rate_) * target_ms) / 1000,
                                                      (static_cast<size_t>(sample_rate_) * 40) / 1000);
        const size_t max_frames = std::max<size_t>(target_frames * 2,
                                                   (static_cast<size_t>(sample_rate_) * 80) / 1000);
        if (avail > max_frames) {
            const size_t skip = avail - target_frames;
            r += skip;
            avail -= skip;
            fade_in_rem_ = std::max(fade_in_rem_, 32);
        }
    }

    if (avail < want) {
        underruns_.fetch_add(1, std::memory_order_relaxed);
        primed_.store(false, std::memory_order_release);
        std::memset(out, 0, want * ch * sizeof(int16_t));
        fade_in_rem_ = 64;
        return 0;
    }

    for (size_t i = 0; i < want; ++i) {
        const size_t src_idx = ((r + i) & kRingMask) * ch;
        const float gain = (fade_in_rem_ > 0) ? (1.0f - static_cast<float>(fade_in_rem_--) / 64.0f) : 1.0f;
        for (size_t c = 0; c < ch; ++c) {
            const float s = static_cast<float>(ring_[src_idx + c]) * gain;
            out[i * ch + c] = static_cast<int16_t>(std::clamp(s, -32768.0f, 32767.0f));
        }
    }
    read_pos_.store(r + want, std::memory_order_release);
    return 0;
}

int AudioPlayer::Callback(AAudioStreamStruct*, void*, void*, int32_t) {
    return 0;
}

} // namespace pyrolinkvr
