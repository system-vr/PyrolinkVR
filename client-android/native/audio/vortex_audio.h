#pragma once
// Procedural 48 kHz stereo cyberpunk "braindance" SFX generator fed into AudioPlayer
// during OpenXR startup, connection vortex, and the white-flash lock-in transition.

#include <cstddef>
#include <cstdint>
#include <vector>

namespace pyrolinkvr {

class VortexAudioSynth {
public:
    enum class Phase {
        Connecting, // Jack-in chime + pulsing BD carrier hum while waiting for stream
        FlashIn,    // 260 ms upward sync riser leading into peak white
        FlashOut,   // 640 ms radiant harmonic chord + filtered exhale dissolving into stream
        Done,
    };

    void Reset();
    // Generates ~`frames` stereo PCM16 samples at 48 kHz and passes them to `push_fn(pcm, frames)`.
    template <typename PushFn>
    void GenerateStep(Phase phase, double dt_ms, PushFn&& push_fn) {
        if (phase == Phase::Done) return;
        if (phase != prev_phase_) {
            phase_time_s_ = 0.0f;
            prev_phase_ = phase;
        }
        int frames = (int)(dt_ms * 48.0 + 0.5);
        if (frames <= 0) frames = 480;
        if (frames > 2400) frames = 2400; // cap at 50 ms chunk
        buf_.resize((size_t)frames * 2);
        SynthesizeChunk(phase, frames, buf_.data());
        push_fn(buf_.data(), (size_t)frames);
    }

private:
    void SynthesizeChunk(Phase phase, int frames, int16_t* out_stereo);

    Phase prev_phase_ = Phase::Done;
    float total_time_s_ = 0.0f;
    float phase_time_s_ = 0.0f;
    float drone_p1_ = 0.0f;
    float drone_p2_ = 0.0f;
    float drone_p3_ = 0.0f;
    float chime_p1_ = 0.0f;
    float chime_p2_ = 0.0f;
    float riser_p_ = 0.0f;
    float chord_p_[5]{};
    float lp_l_ = 0.0f;
    float lp_r_ = 0.0f;
    uint32_t rng_ = 0x5A17C0DEu;
    std::vector<int16_t> buf_;
};

} // namespace pyrolinkvr
