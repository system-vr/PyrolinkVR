#include "audio/audio_capturer.h"
#include "log.h"

#include <aaudio/AAudio.h>
#include <algorithm>
#include <cstring>

namespace pyrolinkvr {

AudioCapturer::~AudioCapturer() {
    Stop();
}

bool AudioCapturer::Start() {
    if (stream_) return true;
    ring_.assign(kRingFrames, 0);
    write_pos_.store(0, std::memory_order_relaxed);
    read_pos_.store(0, std::memory_order_relaxed);
    needs_restart_.store(false, std::memory_order_relaxed);
    overflows_.store(0, std::memory_order_relaxed);
    actual_sample_rate_ = static_cast<uint32_t>(kSampleRate);
    actual_channels_ = static_cast<uint32_t>(kChannels);

    AAudioStreamBuilder* builder = nullptr;
    if (AAudio_createStreamBuilder(&builder) != AAUDIO_OK || !builder) {
        return false;
    }

    AAudioStreamBuilder_setDirection(builder, AAUDIO_DIRECTION_INPUT);
    AAudioStreamBuilder_setSharingMode(builder, AAUDIO_SHARING_MODE_SHARED);
    AAudioStreamBuilder_setPerformanceMode(builder, AAUDIO_PERFORMANCE_MODE_LOW_LATENCY);
    AAudioStreamBuilder_setSampleRate(builder, kSampleRate);
    AAudioStreamBuilder_setChannelCount(builder, kChannels);
    AAudioStreamBuilder_setFormat(builder, AAUDIO_FORMAT_PCM_I16);
    // VOICE_RECOGNITION avoids telephony 16 kHz fallback and aggressive AEC/NS gating
    // that suppresses speech when game audio plays through headset speakers.
    AAudioStreamBuilder_setInputPreset(builder, AAUDIO_INPUT_PRESET_VOICE_RECOGNITION);
    AAudioStreamBuilder_setDataCallback(builder, Callback, this);
    AAudioStreamBuilder_setErrorCallback(builder, ErrorCallback, this);

    AAudioStream* stream = nullptr;
    const aaudio_result_t open_res = AAudioStreamBuilder_openStream(builder, &stream);
    AAudioStreamBuilder_delete(builder);
    if (open_res != AAUDIO_OK || !stream) {
        CLOG("audio mic: AAudioStreamBuilder_openStream failed (%d); mic uplink disabled", (int)open_res);
        return false;
    }

    actual_sample_rate_ = static_cast<uint32_t>(AAudioStream_getSampleRate(stream));
    actual_channels_ = static_cast<uint32_t>(AAudioStream_getChannelCount(stream));
    if (actual_sample_rate_ != static_cast<uint32_t>(kSampleRate) ||
        actual_channels_ != static_cast<uint32_t>(kChannels)) {
        CLOG("audio mic: HAL opened at %u Hz, %u ch (requested %d Hz, %d ch)",
             actual_sample_rate_, actual_channels_, kSampleRate, kChannels);
    }

    const aaudio_result_t start_res = AAudioStream_requestStart(stream);
    if (start_res != AAUDIO_OK) {
        CLOG("audio mic: AAudioStream_requestStart failed (%d); mic uplink disabled", (int)start_res);
        AAudioStream_close(stream);
        return false;
    }

    stream_ = stream;
    running_.store(true, std::memory_order_release);
    CLOG("audio mic: started AAudio input (%u Hz, %u ch, preset=VOICE_RECOGNITION)",
         actual_sample_rate_, actual_channels_);
    return true;
}

void AudioCapturer::Stop() {
    running_.store(false, std::memory_order_release);
    if (stream_) {
        AAudioStream_requestStop(stream_);
        AAudioStream_close(stream_);
        stream_ = nullptr;
    }
}

int AudioCapturer::Callback(AAudioStreamStruct* /*stream*/, void* user_data, void* audio_data, int32_t num_frames) {
    auto* self = static_cast<AudioCapturer*>(user_data);
    if (self && audio_data && num_frames > 0) {
        const auto* src = static_cast<const int16_t*>(audio_data);
        const uint32_t ch = self->actual_channels_;
        if (ch <= 1) {
            self->PushSamples(src, size_t(num_frames));
        } else {
            int16_t mono_tmp[1024];
            size_t remaining = size_t(num_frames);
            size_t offset = 0;
            while (remaining > 0) {
                const size_t batch = std::min(remaining, sizeof(mono_tmp) / sizeof(mono_tmp[0]));
                for (size_t i = 0; i < batch; ++i) {
                    int32_t sum = 0;
                    for (uint32_t c = 0; c < ch; ++c) sum += src[(offset + i) * ch + c];
                    mono_tmp[i] = static_cast<int16_t>(sum / static_cast<int32_t>(ch));
                }
                self->PushSamples(mono_tmp, batch);
                offset += batch;
                remaining -= batch;
            }
        }
    }
    return AAUDIO_CALLBACK_RESULT_CONTINUE;
}

void AudioCapturer::ErrorCallback(AAudioStreamStruct* /*stream*/, void* user_data, int32_t error) {
    auto* self = static_cast<AudioCapturer*>(user_data);
    if (!self) return;
    CLOG("audio mic: AAudio error callback (%s, %d); scheduling stream restart",
         AAudio_convertResultToText(static_cast<aaudio_result_t>(error)), error);
    self->needs_restart_.store(true, std::memory_order_release);
}

void AudioCapturer::PushSamples(const int16_t* samples, size_t frame_count) {
    size_t w = write_pos_.load(std::memory_order_relaxed);
    const size_t r = read_pos_.load(std::memory_order_acquire);
    const size_t free_space = kRingFrames - (w - r);
    if (frame_count > free_space) {
        overflows_.fetch_add(1, std::memory_order_relaxed);
    }
    const size_t to_write = std::min(frame_count, free_space);
    for (size_t i = 0; i < to_write; ++i) {
        ring_[(w + i) & kRingMask] = samples[i];
    }
    write_pos_.store(w + to_write, std::memory_order_release);
}

bool AudioCapturer::PopExactChunk(int16_t* dst, size_t frames) {
    const size_t w = write_pos_.load(std::memory_order_acquire);
    const size_t r = read_pos_.load(std::memory_order_relaxed);
    if (w - r < frames) return false;
    for (size_t i = 0; i < frames; ++i) {
        dst[i] = ring_[(r + i) & kRingMask];
    }
    read_pos_.store(r + frames, std::memory_order_release);
    return true;
}

size_t AudioCapturer::PopFrames(int16_t* dst, size_t max_frames) {
    const size_t w = write_pos_.load(std::memory_order_acquire);
    size_t r = read_pos_.load(std::memory_order_relaxed);
    const size_t avail = w - r;
    const size_t to_read = std::min(avail, max_frames);
    for (size_t i = 0; i < to_read; ++i) {
        dst[i] = ring_[(r + i) & kRingMask];
    }
    read_pos_.store(r + to_read, std::memory_order_release);
    return to_read;
}

} // namespace pyrolinkvr
