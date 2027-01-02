#include "audio/audio_capturer.h"
#include "log.h"

#include <pulse/pulseaudio.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <vector>

namespace pyrolinkvr {

namespace {

struct LinuxAudioCapturerState {
    pa_threaded_mainloop* ml = nullptr;
    pa_context* ctx = nullptr;
    pa_stream* stream = nullptr;
    AudioCapturer* owner = nullptr;
    bool ml_started = false;
};

void ContextStateCb(pa_context*, void* userdata) {
    auto* st = static_cast<LinuxAudioCapturerState*>(userdata);
    pa_threaded_mainloop_signal(st->ml, 0);
}

void DestroyPulseCapturer(LinuxAudioCapturerState* st) {
    if (!st) return;
    if (st->ml) {
        if (st->ml_started) {
            pa_threaded_mainloop_lock(st->ml);
        }
        if (st->stream) {
            pa_stream_set_read_callback(st->stream, nullptr, nullptr);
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

} // namespace

AudioCapturer::~AudioCapturer() {
    Stop();
}

void AudioCapturer::ErrorCallback(AAudioStreamStruct*, void* user_data, int32_t) {
    auto* self = static_cast<AudioCapturer*>(user_data);
    if (self && self->running_.load(std::memory_order_acquire)) {
        self->needs_restart_.store(true, std::memory_order_release);
    }
}

int AudioCapturer::Callback(AAudioStreamStruct*, void* user_data, void* audio_data, int32_t num_frames) {
    auto* self = static_cast<AudioCapturer*>(user_data);
    if (self && audio_data && num_frames > 0) {
        self->PushSamples(static_cast<const int16_t*>(audio_data), static_cast<size_t>(num_frames));
    }
    return 0;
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

    auto* st = new LinuxAudioCapturerState();
    st->owner = this;
    st->ml = pa_threaded_mainloop_new();
    if (!st->ml) {
        delete st;
        CLOG("audio mic: pa_threaded_mainloop_new failed");
        return false;
    }

    pa_mainloop_api* api = pa_threaded_mainloop_get_api(st->ml);
    st->ctx = pa_context_new(api, "PyrolinkVR-Mic");
    if (!st->ctx) {
        pa_threaded_mainloop_free(st->ml);
        st->ml = nullptr;
        delete st;
        CLOG("audio mic: pa_context_new failed");
        return false;
    }

    pa_context_set_state_callback(st->ctx, ContextStateCb, st);
    if (pa_context_connect(st->ctx, nullptr, PA_CONTEXT_NOFLAGS, nullptr) < 0) {
        CLOG("audio mic: pa_context_connect failed: %s", pa_strerror(pa_context_errno(st->ctx)));
        pa_context_unref(st->ctx);
        st->ctx = nullptr;
        pa_threaded_mainloop_free(st->ml);
        st->ml = nullptr;
        delete st;
        return false;
    }

    // Hold mainloop lock before starting the thread so ContextStateCb cannot race startup.
    pa_threaded_mainloop_lock(st->ml);
    if (pa_threaded_mainloop_start(st->ml) < 0) {
        CLOG("audio mic: pa_threaded_mainloop_start failed");
        pa_threaded_mainloop_unlock(st->ml);
        DestroyPulseCapturer(st);
        return false;
    }
    st->ml_started = true;
    while (true) {
        const pa_context_state_t cs = pa_context_get_state(st->ctx);
        if (cs == PA_CONTEXT_READY) break;
        if (cs == PA_CONTEXT_FAILED || cs == PA_CONTEXT_TERMINATED) {
            CLOG("audio mic: PulseAudio context failed: %s", pa_strerror(pa_context_errno(st->ctx)));
            pa_threaded_mainloop_unlock(st->ml);
            DestroyPulseCapturer(st);
            return false;
        }
        pa_threaded_mainloop_wait(st->ml);
    }

    pa_sample_spec ss{};
    ss.format = PA_SAMPLE_S16LE;
    ss.rate = kSampleRate;
    ss.channels = kChannels;

    st->stream = pa_stream_new(st->ctx, "VR Microphone", &ss, nullptr);
    if (!st->stream) {
        CLOG("audio mic: pa_stream_new failed: %s", pa_strerror(pa_context_errno(st->ctx)));
        pa_threaded_mainloop_unlock(st->ml);
        DestroyPulseCapturer(st);
        return false;
    }

    pa_stream_set_state_callback(
        st->stream,
        [](pa_stream* p, void* userdata) {
            auto* s = static_cast<LinuxAudioCapturerState*>(userdata);
            const pa_stream_state_t state = pa_stream_get_state(p);
            if (state == PA_STREAM_FAILED || state == PA_STREAM_TERMINATED) {
                if (s->owner) {
                    AudioCapturer::ErrorCallback(nullptr, s->owner, -1);
                }
            }
            pa_threaded_mainloop_signal(s->ml, 0);
        },
        st);
    pa_stream_set_read_callback(
        st->stream,
        [](pa_stream* p, size_t, void* userdata) {
            auto* s = static_cast<LinuxAudioCapturerState*>(userdata);
            const size_t frame_bytes = static_cast<size_t>(kChannels) * sizeof(int16_t);
            while (pa_stream_readable_size(p) > 0) {
                const void* data = nullptr;
                size_t nbytes = 0;
                if (pa_stream_peek(p, &data, &nbytes) < 0 || nbytes == 0) {
                    break;
                }
                if (data != nullptr && s->owner != nullptr) {
                    const int32_t frames = static_cast<int32_t>(nbytes / frame_bytes);
                    if (frames > 0) {
                        AudioCapturer::Callback(nullptr, s->owner, const_cast<void*>(data), frames);
                    }
                }
                pa_stream_drop(p);
            }
        },
        st);

    pa_buffer_attr attr{};
    attr.maxlength = static_cast<uint32_t>(-1);
    attr.fragsize = static_cast<uint32_t>(kChunkFrames * kChannels * sizeof(int16_t));

    const pa_stream_flags_t flags = static_cast<pa_stream_flags_t>(PA_STREAM_ADJUST_LATENCY);
    if (pa_stream_connect_record(st->stream, nullptr, &attr, flags) < 0) {
        CLOG("audio mic: pa_stream_connect_record failed: %s", pa_strerror(pa_context_errno(st->ctx)));
        pa_threaded_mainloop_unlock(st->ml);
        DestroyPulseCapturer(st);
        return false;
    }

    while (true) {
        const pa_stream_state_t ps = pa_stream_get_state(st->stream);
        if (ps == PA_STREAM_READY) break;
        if (ps == PA_STREAM_FAILED || ps == PA_STREAM_TERMINATED ||
            !PA_CONTEXT_IS_GOOD(pa_context_get_state(st->ctx))) {
            CLOG("audio mic: PulseAudio record stream failed: %s", pa_strerror(pa_context_errno(st->ctx)));
            pa_threaded_mainloop_unlock(st->ml);
            DestroyPulseCapturer(st);
            return false;
        }
        pa_threaded_mainloop_wait(st->ml);
    }

    running_.store(true, std::memory_order_release);
    pa_threaded_mainloop_unlock(st->ml);

    stream_ = reinterpret_cast<AAudioStreamStruct*>(st);
    CLOG("audio mic: started PulseAudio async input (%d Hz, %d ch)", kSampleRate, kChannels);
    return true;
}

void AudioCapturer::Stop() {
    running_.store(false, std::memory_order_release);
    if (stream_) {
        auto* st = reinterpret_cast<LinuxAudioCapturerState*>(stream_);
        stream_ = nullptr;
        DestroyPulseCapturer(st);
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

} // namespace pyrolinkvr
