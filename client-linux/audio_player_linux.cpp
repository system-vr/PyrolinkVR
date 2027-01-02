#include "audio/audio_player.h"
#include "clock.h"
#include "log.h"

#include <pulse/error.h>
#include <pulse/pulseaudio.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <vector>

namespace pyrolinkvr {

namespace {

struct LinuxAudioPlayerState {
    AudioPlayer* owner = nullptr;
    pa_threaded_mainloop* ml = nullptr;
    pa_context* ctx = nullptr;
    pa_stream* stream = nullptr;
    int channels = 2;
    bool ml_started = false;
    std::atomic<bool> failed{false};
};

void DestroyPulseState(LinuxAudioPlayerState* st) {
    if (!st) return;
    if (st->ml) {
        if (st->ml_started) {
            pa_threaded_mainloop_lock(st->ml);
        }
        if (st->stream) {
            pa_stream_set_write_callback(st->stream, nullptr, nullptr);
            pa_stream_set_state_callback(st->stream, nullptr, nullptr);
            pa_stream_disconnect(st->stream);
            pa_stream_unref(st->stream);
            st->stream = nullptr;
        }
        if (st->ctx) {
            pa_context_set_state_callback(st->ctx, nullptr, nullptr);
            pa_context_disconnect(st->ctx);
            pa_context_unref(st->ctx);
            st->ctx = nullptr;
        }
        if (st->ml_started) {
            pa_threaded_mainloop_unlock(st->ml);
            pa_threaded_mainloop_stop(st->ml);
            st->ml_started = false;
        }
        pa_threaded_mainloop_free(st->ml);
        st->ml = nullptr;
    }
    delete st;
}

void ContextStateCb(pa_context* c, void* userdata) {
    auto* st = static_cast<LinuxAudioPlayerState*>(userdata);
    const pa_context_state_t s = pa_context_get_state(c);
    if (s == PA_CONTEXT_READY || s == PA_CONTEXT_FAILED || s == PA_CONTEXT_TERMINATED) {
        if (s != PA_CONTEXT_READY) st->failed.store(true, std::memory_order_release);
        pa_threaded_mainloop_signal(st->ml, 0);
    }
}

void StreamStateCb(pa_stream* p, void* userdata) {
    auto* st = static_cast<LinuxAudioPlayerState*>(userdata);
    const pa_stream_state_t s = pa_stream_get_state(p);
    if (s == PA_STREAM_READY || s == PA_STREAM_FAILED || s == PA_STREAM_TERMINATED) {
        if (s != PA_STREAM_READY) st->failed.store(true, std::memory_order_release);
        pa_threaded_mainloop_signal(st->ml, 0);
    }
}

} // namespace

AudioPlayer::~AudioPlayer() {
    Stop();
}

void AudioPlayer::Stop() {
    std::lock_guard<std::mutex> lk(push_mutex_);
    if (stream_) {
        auto* st = reinterpret_cast<LinuxAudioPlayerState*>(stream_);
        if (st->failed.load(std::memory_order_acquire)) {
            open_failed_ = false;
        }
        DestroyPulseState(st);
        stream_ = nullptr;
    }
    sample_rate_ = 0;
    channels_ = 0;
    open_failed_ = false;
    last_open_fail_ms_ = 0.0;
    primed_.store(false, std::memory_order_relaxed);
    needs_restart_.store(false, std::memory_order_relaxed);
    write_pos_.store(0, std::memory_order_relaxed);
    read_pos_.store(0, std::memory_order_relaxed);
    clean_frames_ = 0;
    startup_grace_frames_ = 0;
    adaptive_target_ms_.store(kMinTargetMs, std::memory_order_relaxed);
}

void AudioPlayer::NotifyPacketGapMs(double pkt_gap_max_ms) {
    if (pkt_gap_max_ms <= 0.0) return;
    int cur = adaptive_target_ms_.load(std::memory_order_relaxed);
    if (pkt_gap_max_ms > double(cur) * 0.60 && cur < kMaxTargetMs) {
        const int desired = std::min(kMaxTargetMs, std::max(cur + 10, int(pkt_gap_max_ms + 8.0)));
        adaptive_target_ms_.compare_exchange_strong(cur, desired, std::memory_order_relaxed);
    }
}

bool AudioPlayer::EnsureStarted(int sample_rate, int channels) {
    if (stream_ && sample_rate == sample_rate_ && channels == channels_ &&
        !needs_restart_.load(std::memory_order_relaxed)) {
        auto* st = reinterpret_cast<LinuxAudioPlayerState*>(stream_);
        if (!st->failed.load(std::memory_order_acquire)) {
            return true;
        }
    }
    if (open_failed_ && sample_rate == sample_rate_ && channels == channels_) {
        if (last_open_fail_ms_ > 0.0 && (SteadyNowMs() - last_open_fail_ms_) < kOpenRetryCooldownMs) {
            return false;
        }
        open_failed_ = false;
        last_open_fail_ms_ = 0.0;
    }

    if (stream_) {
        auto* st = reinterpret_cast<LinuxAudioPlayerState*>(stream_);
        if (st->failed.load(std::memory_order_acquire)) {
            open_failed_ = false;
        }
        DestroyPulseState(st);
        stream_ = nullptr;
    }

    if (sample_rate < 8000 || sample_rate > 192000 || (channels != 1 && channels != 2)) {
        return false;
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
    // Initialize startup grace BEFORE starting the PulseAudio mainloop thread so OnData()
    // never races on clean_frames_ or startup_grace_frames_ on the first audio callback.
    startup_grace_frames_ = static_cast<size_t>(sample_rate) * 3 / 2; // 1.5 s startup grace

    auto* st = new LinuxAudioPlayerState();
    st->owner = this;
    st->channels = channels;
    st->ml = pa_threaded_mainloop_new();
    if (!st->ml) {
        delete st;
        open_failed_ = true;
        last_open_fail_ms_ = SteadyNowMs();
        return false;
    }

    pa_mainloop_api* api = pa_threaded_mainloop_get_api(st->ml);
    st->ctx = pa_context_new(api, "PyrolinkVR");
    if (!st->ctx) {
        DestroyPulseState(st);
        open_failed_ = true;
        last_open_fail_ms_ = SteadyNowMs();
        return false;
    }

    pa_context_set_state_callback(st->ctx, ContextStateCb, st);
    if (pa_context_connect(st->ctx, nullptr, PA_CONTEXT_NOFLAGS, nullptr) < 0) {
        CLOG("audio: pa_context_connect failed: %s", pa_strerror(pa_context_errno(st->ctx)));
        DestroyPulseState(st);
        open_failed_ = true;
        last_open_fail_ms_ = SteadyNowMs();
        return false;
    }

    pa_threaded_mainloop_lock(st->ml);
    if (pa_threaded_mainloop_start(st->ml) < 0) {
        pa_threaded_mainloop_unlock(st->ml);
        DestroyPulseState(st);
        open_failed_ = true;
        last_open_fail_ms_ = SteadyNowMs();
        return false;
    }
    st->ml_started = true;

    while (true) {
        const pa_context_state_t cs = pa_context_get_state(st->ctx);
        if (cs == PA_CONTEXT_READY) break;
        if (cs == PA_CONTEXT_FAILED || cs == PA_CONTEXT_TERMINATED) {
            CLOG("audio: PulseAudio context failed: %s", pa_strerror(pa_context_errno(st->ctx)));
            pa_threaded_mainloop_unlock(st->ml);
            DestroyPulseState(st);
            open_failed_ = true;
            last_open_fail_ms_ = SteadyNowMs();
            return false;
        }
        pa_threaded_mainloop_wait(st->ml);
    }

    pa_sample_spec ss{};
    ss.format = PA_SAMPLE_S16LE;
    ss.rate = static_cast<uint32_t>(sample_rate);
    ss.channels = static_cast<uint8_t>(channels);

    st->stream = pa_stream_new(st->ctx, "VR Stream Audio", &ss, nullptr);
    if (!st->stream) {
        CLOG("audio: pa_stream_new failed: %s", pa_strerror(pa_context_errno(st->ctx)));
        pa_threaded_mainloop_unlock(st->ml);
        DestroyPulseState(st);
        open_failed_ = true;
        last_open_fail_ms_ = SteadyNowMs();
        return false;
    }

    pa_stream_set_state_callback(st->stream, StreamStateCb, st);
    pa_stream_set_write_callback(
        st->stream,
        [](pa_stream* p, size_t nbytes, void* userdata) {
            auto* s = static_cast<LinuxAudioPlayerState*>(userdata);
            const size_t frame_bytes = static_cast<size_t>(s->channels) * sizeof(int16_t);
            size_t remaining = nbytes;
            while (remaining >= frame_bytes) {
                void* buf = nullptr;
                size_t to_write = remaining;
                if (pa_stream_begin_write(p, &buf, &to_write) < 0 || !buf) {
                    break;
                }
                if (to_write < frame_bytes) {
                    pa_stream_cancel_write(p);
                    break;
                }
                const int32_t frames = static_cast<int32_t>(to_write / frame_bytes);
                const size_t write_bytes = static_cast<size_t>(frames) * frame_bytes;
                AudioPlayer::Callback(nullptr, s->owner, buf, frames);
                if (pa_stream_write(p, buf, write_bytes, nullptr, 0, PA_SEEK_RELATIVE) < 0) {
                    s->failed.store(true, std::memory_order_release);
                    break;
                }
                remaining = (remaining > write_bytes) ? (remaining - write_bytes) : 0;
            }
        },
        st);

    const uint32_t frame_bytes = static_cast<uint32_t>(channels * sizeof(int16_t));
    const uint32_t tlength = static_cast<uint32_t>(std::max(1, sample_rate / 100)) * frame_bytes; // 10 ms target
    const uint32_t minreq = static_cast<uint32_t>(std::max(1, sample_rate / 200)) * frame_bytes;  // 5 ms quantum

    pa_buffer_attr attr{};
    attr.maxlength = tlength * 4;
    attr.tlength = tlength;
    attr.prebuf = 0; // SPSC ring primed_ handles jitter priming without double-priming
    attr.minreq = minreq;
    attr.fragsize = static_cast<uint32_t>(-1);

    const pa_stream_flags_t flags = static_cast<pa_stream_flags_t>(
        PA_STREAM_ADJUST_LATENCY | PA_STREAM_INTERPOLATE_TIMING | PA_STREAM_AUTO_TIMING_UPDATE);

    if (pa_stream_connect_playback(st->stream, nullptr, &attr, flags, nullptr, nullptr) < 0) {
        CLOG("audio: pa_stream_connect_playback failed: %s", pa_strerror(pa_context_errno(st->ctx)));
        pa_threaded_mainloop_unlock(st->ml);
        DestroyPulseState(st);
        open_failed_ = true;
        last_open_fail_ms_ = SteadyNowMs();
        return false;
    }

    while (true) {
        const pa_stream_state_t ps = pa_stream_get_state(st->stream);
        if (ps == PA_STREAM_READY) break;
        if (ps == PA_STREAM_FAILED || ps == PA_STREAM_TERMINATED ||
            !PA_CONTEXT_IS_GOOD(pa_context_get_state(st->ctx))) {
            CLOG("audio: PulseAudio stream failed: %s", pa_strerror(pa_context_errno(st->ctx)));
            pa_threaded_mainloop_unlock(st->ml);
            DestroyPulseState(st);
            open_failed_ = true;
            last_open_fail_ms_ = SteadyNowMs();
            return false;
        }
        pa_threaded_mainloop_wait(st->ml);
    }

    pa_threaded_mainloop_unlock(st->ml);
    stream_ = reinterpret_cast<AAudioStreamStruct*>(st);
    open_failed_ = false;
    last_open_fail_ms_ = 0.0;
    CLOG("audio: PulseAudio async stream started %d Hz %d ch (10 ms tlength, 5 ms quantum)", sample_rate, channels);
    return true;
}

void AudioPlayer::PushPcm(const int16_t* samples, size_t frame_count, int sample_rate, int channels) {
    if (!samples || frame_count == 0 || sample_rate < 8000 || sample_rate > 192000 || (channels != 1 && channels != 2)) return;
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

    // Consumer-side latency trim: if backlog exceeds ~48 ms (or 2x adaptive target),
    // skip ahead to ~16 ms (or adaptive target) so Wi-Fi stalls do not leave permanent audio lag.
    if (sample_rate_ > 0) {
        const size_t target_ms = static_cast<size_t>(adaptive_target_ms_.load(std::memory_order_relaxed));
        const size_t target_frames = std::max<size_t>((static_cast<size_t>(sample_rate_) * target_ms) / 1000,
                                                      (static_cast<size_t>(sample_rate_) * 16) / 1000);
        const size_t max_frames = std::max<size_t>(target_frames * 2,
                                                   (static_cast<size_t>(sample_rate_) * 48) / 1000);
        if (avail > max_frames) {
            const size_t skip = avail - target_frames;
            r += skip;
            avail -= skip;
            fade_in_rem_ = std::max(fade_in_rem_, 32);
        }
    }

    if (avail < want) {
        // Play whatever samples are available and smoothly decay the remainder to zero
        // to avoid hard clicks/pops on brief Wi-Fi stalls.
        int16_t last[2] = {0, 0};
        for (size_t i = 0; i < avail; ++i) {
            const size_t src_idx = ((r + i) & kRingMask) * ch;
            const float gain = (fade_in_rem_ > 0) ? (1.0f - static_cast<float>(fade_in_rem_--) / 64.0f) : 1.0f;
            for (size_t c = 0; c < ch; ++c) {
                const float s = static_cast<float>(ring_[src_idx + c]) * gain;
                const int16_t clamped = static_cast<int16_t>(std::clamp(s, -32768.0f, 32767.0f));
                out[i * ch + c] = clamped;
                if (c < 2) last[c] = clamped;
            }
        }
        const size_t rem = want - avail;
        for (size_t i = 0; i < rem; ++i) {
            const float decay = (i < 64) ? (1.0f - static_cast<float>(i + 1) / 64.0f) : 0.0f;
            for (size_t c = 0; c < ch; ++c) {
                out[(avail + i) * ch + c] = static_cast<int16_t>(static_cast<float>(c < 2 ? last[c] : 0) * decay);
            }
        }
        read_pos_.store(r + avail, std::memory_order_release);
        underruns_.fetch_add(1, std::memory_order_relaxed);
        primed_.store(false, std::memory_order_release);
        fade_in_rem_ = 64;
        clean_frames_ = 0;
        if (startup_grace_frames_ > 0) {
            startup_grace_frames_ = (startup_grace_frames_ > want) ? (startup_grace_frames_ - want) : 0;
        } else {
            const int cur = adaptive_target_ms_.load(std::memory_order_relaxed);
            if (cur < kMaxTargetMs) {
                adaptive_target_ms_.store(std::min(kMaxTargetMs, cur + 8), std::memory_order_relaxed);
            }
        }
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

    if (startup_grace_frames_ > 0) {
        startup_grace_frames_ = (startup_grace_frames_ > want) ? (startup_grace_frames_ - want) : 0;
    }
    // Slowly decay adaptive_target_ms_ back toward kMinTargetMs during clean playback
    // (-4 ms every 3 s after 8 s clean, matching Android AudioPlayer).
    if (sample_rate_ > 0) {
        const int cur = adaptive_target_ms_.load(std::memory_order_relaxed);
        if (cur > kMinTargetMs) {
            clean_frames_ += want;
            const size_t decay_thresh = static_cast<size_t>(sample_rate_) * 8;
            if (clean_frames_ >= decay_thresh) {
                clean_frames_ = static_cast<size_t>(sample_rate_) * 5; // step again in 3 s
                adaptive_target_ms_.store(std::max(kMinTargetMs, cur - 4), std::memory_order_relaxed);
            }
        } else {
            clean_frames_ = 0;
        }
    }
    return 0;
}

int AudioPlayer::Callback(AAudioStreamStruct*, void* user_data, void* audio_data, int32_t num_frames) {
    return static_cast<AudioPlayer*>(user_data)->OnData(audio_data, num_frames);
}

} // namespace pyrolinkvr
