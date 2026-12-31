#include "audio_player.h"
#include "../clock.h"
#include "../log.h"

#include <aaudio/AAudio.h>
#include <algorithm>
#include <cstring>

namespace pyrolinkvr {

AudioPlayer::~AudioPlayer() {
    Stop();
}

void AudioPlayer::Stop() {
    std::lock_guard<std::mutex> lk(push_mutex_);
    if (stream_) {
        AAudioStream_requestStop(stream_);
        AAudioStream_close(stream_);
        stream_ = nullptr;
    }
    write_pos_.store(0, std::memory_order_relaxed);
    read_pos_.store(0, std::memory_order_relaxed);
    primed_.store(false, std::memory_order_relaxed);
    needs_restart_.store(false, std::memory_order_relaxed);
    last_sample_[0] = 0.0f;
    last_sample_[1] = 0.0f;
    fade_in_rem_ = 0;
    clean_frames_ = 0;
    startup_grace_frames_ = 0;
    adaptive_target_ms_.store(kMinTargetMs, std::memory_order_relaxed);
    sample_rate_ = 0;
    channels_ = 0;
    open_failed_ = false;
    last_open_fail_ms_ = 0.0;
}

bool AudioPlayer::EnsureStarted(int sample_rate, int channels) {
    if (needs_restart_.exchange(false, std::memory_order_acq_rel) ||
        (stream_ != nullptr && (sample_rate_ != sample_rate || channels_ != channels))) {
        if (stream_) {
            AAudioStream_requestStop(stream_);
            AAudioStream_close(stream_);
            stream_ = nullptr;
        }
        write_pos_.store(0, std::memory_order_relaxed);
        read_pos_.store(0, std::memory_order_relaxed);
        primed_.store(false, std::memory_order_relaxed);
        last_sample_[0] = last_sample_[1] = 0.0f;
        fade_in_rem_ = 0;
        sample_rate_ = 0;
        channels_ = 0;
        open_failed_ = false;
        last_open_fail_ms_ = 0.0;
    }
    if (stream_ != nullptr) return true;
    if (open_failed_) {
        if (last_open_fail_ms_ > 0.0 && (SteadyNowMs() - last_open_fail_ms_) < kOpenRetryCooldownMs) {
            return false;
        }
        open_failed_ = false;
        last_open_fail_ms_ = 0.0;
    }

    if (sample_rate < 8000 || sample_rate > 192000 || (channels != 1 && channels != 2)) {
        return false;
    }

    ring_.assign(kRingFrames * (size_t)channels, 0);
    write_pos_.store(0, std::memory_order_relaxed);
    read_pos_.store(0, std::memory_order_relaxed);
    primed_.store(false, std::memory_order_relaxed);
    last_sample_[0] = 0.0f;
    last_sample_[1] = 0.0f;
    fade_in_rem_ = 0;
    clean_frames_ = 0;
    // Ignore transient underruns during the first 1.5 s of startup/route switch so lobby->stream
    // transition stalls do not pin audio latency at 64 ms for the rest of the session.
    startup_grace_frames_ = (size_t)sample_rate * 3 / 2;
    adaptive_target_ms_.store(kMinTargetMs, std::memory_order_relaxed);

    AAudioStreamBuilder* builder = nullptr;
    aaudio_result_t r = AAudio_createStreamBuilder(&builder);
    if (r != AAUDIO_OK || !builder) {
        CLOG("audio: createStreamBuilder failed (%d)", (int)r);
        open_failed_ = true;
        last_open_fail_ms_ = SteadyNowMs();
        return false;
    }

    AAudioStreamBuilder_setDirection(builder, AAUDIO_DIRECTION_OUTPUT);
    AAudioStreamBuilder_setSampleRate(builder, sample_rate);
    AAudioStreamBuilder_setChannelCount(builder, channels);
    AAudioStreamBuilder_setFormat(builder, AAUDIO_FORMAT_PCM_I16);
    AAudioStreamBuilder_setSharingMode(builder, AAUDIO_SHARING_MODE_SHARED);
    AAudioStreamBuilder_setPerformanceMode(builder, AAUDIO_PERFORMANCE_MODE_LOW_LATENCY);
    AAudioStreamBuilder_setUsage(builder, AAUDIO_USAGE_GAME);
    AAudioStreamBuilder_setDataCallback(builder, &AudioPlayer::Callback, this);
    AAudioStreamBuilder_setErrorCallback(builder, &AudioPlayer::ErrorCallback, this);

    AAudioStream* stream = nullptr;
    r = AAudioStreamBuilder_openStream(builder, &stream);
    AAudioStreamBuilder_delete(builder);
    if (r != AAUDIO_OK || !stream) {
        CLOG("audio: openStream failed (%d)", (int)r);
        open_failed_ = true;
        last_open_fail_ms_ = SteadyNowMs();
        return false;
    }

    // Moderate burst headroom avoids HAL underruns during OpenXR reprojection/compositor spikes
    // while keeping total audio latency tight.
    const int32_t burst = AAudioStream_getFramesPerBurst(stream);
    if (burst > 0) {
        const int32_t target_buf = std::max(burst * 6, (sample_rate * 24) / 1000);
        AAudioStream_setBufferSizeInFrames(stream, target_buf);
    }

    // Publish stream format before starting the real-time AAudio callback thread so OnData()
    // never observes channels_ == 0 or sample_rate_ == 0 on the first audio burst.
    sample_rate_ = sample_rate;
    channels_ = channels;

    r = AAudioStream_requestStart(stream);
    if (r != AAUDIO_OK) {
        CLOG("audio: requestStart failed (%d)", (int)r);
        AAudioStream_close(stream);
        sample_rate_ = 0;
        channels_ = 0;
        open_failed_ = true;
        last_open_fail_ms_ = SteadyNowMs();
        return false;
    }

    stream_ = stream;
    open_failed_ = false;
    last_open_fail_ms_ = 0.0;
    CLOG("audio: AAudio started %d Hz %d ch (burst %d frames)", sample_rate, channels, burst);
    return true;
}

void AudioPlayer::PushPcm(const int16_t* samples, size_t frame_count, int sample_rate, int channels) {
    if (!samples || frame_count == 0) return;
    std::lock_guard<std::mutex> lk(push_mutex_);
    if (!EnsureStarted(sample_rate, channels)) return;

    packets_received_.fetch_add(1, std::memory_order_relaxed);

    const size_t rp = read_pos_.load(std::memory_order_acquire);
    size_t wp = write_pos_.load(std::memory_order_relaxed);
    const size_t avail = kRingFrames - (wp - rp);
    const size_t to_write = std::min(frame_count, avail);

    for (size_t i = 0; i < to_write; i++) {
        const size_t idx = ((wp + i) & kRingMask) * (size_t)channels;
        for (int c = 0; c < channels; c++) {
            ring_[idx + (size_t)c] = samples[i * (size_t)channels + (size_t)c];
        }
    }
    write_pos_.store(wp + to_write, std::memory_order_release);
}

void AudioPlayer::NotifyPacketGapMs(double pkt_gap_max_ms) {
    if (pkt_gap_max_ms <= 0.0) return;
    int cur = adaptive_target_ms_.load(std::memory_order_relaxed);
    if (pkt_gap_max_ms > double(cur) * 0.60 && cur < kMaxTargetMs) {
        const int desired = std::min(kMaxTargetMs, std::max(cur + 10, int(pkt_gap_max_ms + 8.0)));
        adaptive_target_ms_.compare_exchange_strong(cur, desired, std::memory_order_relaxed);
    }
}

int AudioPlayer::Callback(AAudioStreamStruct*, void* user_data, void* audio_data, int32_t num_frames) {
    return static_cast<AudioPlayer*>(user_data)->OnData(audio_data, num_frames);
}

void AudioPlayer::ErrorCallback(AAudioStreamStruct*, void* user_data, int32_t error) {
    auto* self = static_cast<AudioPlayer*>(user_data);
    if (!self) return;
    CLOG("audio: AAudio error callback (%s, %d); scheduling output stream restart",
         AAudio_convertResultToText(static_cast<aaudio_result_t>(error)), error);
    self->needs_restart_.store(true, std::memory_order_release);
}

int AudioPlayer::OnData(void* audio_data, int32_t num_frames) {
    auto* out = static_cast<int16_t*>(audio_data);
    const size_t ch = (size_t)channels_;
    const size_t want = (size_t)std::max(0, num_frames);
    if (want == 0 || ch == 0) return AAUDIO_CALLBACK_RESULT_CONTINUE;

    static constexpr int32_t kFadeInFrames = 128;
    static constexpr size_t kCrossfadeFrames = 256;

    auto emit_decay_tail = [&](size_t start_frame, size_t end_frame) {
        for (size_t i = start_frame; i < end_frame; i++) {
            for (size_t c = 0; c < ch; c++) {
                last_sample_[c] *= 0.94f;
                const int32_t s = (int32_t)last_sample_[c];
                out[i * ch + c] = (int16_t)std::clamp(s, -32768, 32767);
            }
        }
    };

    size_t wp = write_pos_.load(std::memory_order_acquire);
    size_t rp = read_pos_.load(std::memory_order_relaxed);
    size_t queued = wp - rp;

    // Adaptive jitter prefill: starts at 24 ms and expands up to 64 ms on Wi-Fi stall underruns
    // so subsequent 45-64 ms RF dips do not cut out or pop, then gently relaxes back after 15 s clean.
    const int cur_target_ms = std::clamp(adaptive_target_ms_.load(std::memory_order_relaxed), kMinTargetMs, kMaxTargetMs);
    const size_t prefill = (size_t)(sample_rate_ * std::min(cur_target_ms, 48) / 1000);
    if (!primed_.load(std::memory_order_relaxed)) {
        if (queued < prefill) {
            emit_decay_tail(0, want);
            fade_in_rem_ = kFadeInFrames;
            return AAUDIO_CALLBACK_RESULT_CONTINUE;
        }
        primed_.store(true, std::memory_order_relaxed);
        fade_in_rem_ = kFadeInFrames;
    }

    // If Wi-Fi stalled and delivered a large burst of audio, crossfade smoothly down to the
    // adaptive target cushion (with >=40 ms headroom above it) instead of hard-cutting.
    const int max_queue_ms = std::max(75, cur_target_ms + 40);
    const size_t max_queue = (size_t)(sample_rate_ * max_queue_ms / 1000);
    const size_t target_queue = (size_t)(sample_rate_ * std::max(28, cur_target_ms) / 1000);
    if (queued > max_queue) {
        const size_t new_rp = wp - target_queue;
        const size_t xfade = std::min(kCrossfadeFrames, target_queue);
        if (new_rp > rp + xfade) {
            for (size_t i = 0; i < xfade; i++) {
                const float g_new = float(i + 1) / float(xfade + 1);
                const float g_old = 1.0f - g_new;
                const size_t old_idx = ((rp + i) & kRingMask) * ch;
                const size_t new_idx = ((new_rp + i) & kRingMask) * ch;
                for (size_t c = 0; c < ch; c++) {
                    const float mixed = g_old * float(ring_[old_idx + c]) + g_new * float(ring_[new_idx + c]);
                    ring_[new_idx + c] = (int16_t)std::clamp(int32_t(mixed), -32768, 32767);
                }
            }
        }
        rp = new_rp;
        queued = target_queue;
    }

    const size_t copy = std::min(want, queued);
    for (size_t i = 0; i < copy; i++) {
        float gain = 1.0f;
        if (fade_in_rem_ > 0) {
            gain = 1.0f - float(fade_in_rem_) / float(kFadeInFrames);
            fade_in_rem_--;
        }
        const size_t idx = ((rp + i) & kRingMask) * ch;
        for (size_t c = 0; c < ch; c++) {
            const float s = float(ring_[idx + c]) * gain;
            last_sample_[c] = s;
            out[i * ch + c] = (int16_t)std::clamp(int32_t(s), -32768, 32767);
        }
    }
    if (startup_grace_frames_ > 0) {
        startup_grace_frames_ = (startup_grace_frames_ > want) ? (startup_grace_frames_ - want) : 0;
    }
    if (copy < want) {
        emit_decay_tail(copy, want);
        underruns_.fetch_add(1, std::memory_order_relaxed);
        fade_in_rem_ = kFadeInFrames;
        clean_frames_ = 0;
        if (startup_grace_frames_ == 0) {
            const int next_target_ms = std::min(kMaxTargetMs, cur_target_ms + 12);
            adaptive_target_ms_.store(next_target_ms, std::memory_order_relaxed);
        }
        if (copy == 0) primed_.store(false, std::memory_order_relaxed);
    } else if (cur_target_ms > kMinTargetMs) {
        clean_frames_ += want;
        const size_t relax_threshold = (size_t)sample_rate_ * 8;
        if (clean_frames_ >= relax_threshold) {
            clean_frames_ = (size_t)sample_rate_ * 5; // relax -4 ms every 3 s after 8 s clean
            adaptive_target_ms_.store(std::max(kMinTargetMs, cur_target_ms - 4), std::memory_order_relaxed);
        }
    }
    read_pos_.store(rp + copy, std::memory_order_release);
    return AAUDIO_CALLBACK_RESULT_CONTINUE;
}

} // namespace pyrolinkvr
