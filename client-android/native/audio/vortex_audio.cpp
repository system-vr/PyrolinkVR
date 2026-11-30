#include "vortex_audio.h"

#include <algorithm>
#include <cmath>

namespace pyrolinkvr {
namespace {

constexpr float kSampleRate = 48000.0f;
constexpr float kTwoPi = 6.28318530718f;

inline float WrapPhase(float p) {
    return p - std::floor(p);
}

inline float FastSoftClip(float x) {
    return x / (1.0f + std::fabs(x) * 0.45f);
}

} // namespace

void VortexAudioSynth::Reset() {
    prev_phase_ = Phase::Done;
    total_time_s_ = 0.0f;
    phase_time_s_ = 0.0f;
    drone_p1_ = drone_p2_ = drone_p3_ = 0.0f;
    chime_p1_ = chime_p2_ = 0.0f;
    riser_p_ = 0.0f;
    for (float& p : chord_p_) p = 0.0f;
    lp_l_ = lp_r_ = 0.0f;
    rng_ = 0x5A17C0DEu;
}

void VortexAudioSynth::SynthesizeChunk(Phase phase, int frames, int16_t* out_stereo) {
    const float dt = 1.0f / kSampleRate;
    constexpr float kMasterGain = 9200.0f; // clean headroom (-11 dBFS) for comfortable VR listening

    for (int i = 0; i < frames; i++) {
        // White noise [-1, 1] via xorshift32 for cyber data clicks & airy sweep
        rng_ ^= rng_ << 13;
        rng_ ^= rng_ >> 17;
        rng_ ^= rng_ << 5;
        const float noise = float(int32_t(rng_)) * (1.0f / 2147483648.0f);

        float sig_l = 0.0f;
        float sig_r = 0.0f;

        if (phase == Phase::Connecting) {
            const float t = total_time_s_;

            // 1) Initial "jack-in" sub drop + low cyber deck lock pulses (0..0.85s)
            if (t < 0.85f) {
                const float sub_f = 34.0f + 58.0f * std::exp(-t * 9.0f);
                const float sub_env = std::exp(-t * 4.0f) * std::min(1.0f, t * 80.0f);
                chime_p1_ = WrapPhase(chime_p1_ + sub_f * dt);
                const float sub = std::sin(kTwoPi * chime_p1_) * sub_env * 0.72f;

                // Warm low-mid analog FM lock pulse (E3 / B3 instead of high crystal bells)
                const float ping_env = std::exp(-std::max(0.0f, t - 0.04f) * 5.2f) * (t > 0.04f ? 1.0f : 0.0f);
                const float ping_fm = std::sin(kTwoPi * (t * 55.0f)) * (1.1f * ping_env);
                const float p_l = std::sin(kTwoPi * (t * 164.81f + ping_fm)) * ping_env * 0.28f;
                const float p_r = std::sin(kTwoPi * (t * 246.94f - ping_fm * 0.8f)) * ping_env * 0.24f;

                // Darkened neural relay micro-ticks at ~12 Hz (damped low-frequency clicks)
                const float pulse_pos = std::fmod(t * 12.0f, 1.0f);
                const float tick_env = (t > 0.08f && t < 0.55f && pulse_pos < 0.16f) ? (1.0f - pulse_pos / 0.16f) : 0.0f;
                const float pan = 0.5f + 0.45f * std::sin(t * 14.0f);
                chime_p2_ = WrapPhase(chime_p2_ + (135.0f - 55.0f * pulse_pos) * dt);
                const float tick = (std::sin(kTwoPi * chime_p2_) * 0.65f + noise * 0.18f) * tick_env * 0.24f;

                sig_l += sub + p_l + tick * (1.0f - pan);
                sig_r += sub + p_r + tick * pan;
            }

            // 2) Continuous cyberpunk braindance bass carrier hum + dark analog harmonics
            const float fade_in = std::min(1.0f, t / 0.25f);
            const float lfo = 0.5f + 0.5f * std::sin(kTwoPi * 0.38f * t);
            const float wobble = 0.92f + 0.08f * std::sin(kTwoPi * 5.5f * t);

            drone_p1_ = WrapPhase(drone_p1_ + 41.20f * dt);  // E1 sub root
            drone_p2_ = WrapPhase(drone_p2_ + 41.52f * dt);  // detuned analog twin
            drone_p3_ = WrapPhase(drone_p3_ + 61.74f * dt);  // B1 dark fifth

            const float saw_mix =
                0.55f * (std::sin(kTwoPi * drone_p1_) + 0.45f * std::sin(kTwoPi * 2.0f * drone_p1_)) +
                0.45f * (std::sin(kTwoPi * drone_p2_) + 0.25f * std::sin(kTwoPi * 3.0f * drone_p2_)) +
                0.35f * std::sin(kTwoPi * drone_p3_);

            // Dark resonant low-pass sweep bed
            const float cutoff = 0.014f + 0.028f * lfo;
            lp_l_ += cutoff * ((saw_mix * 0.52f + noise * 0.025f) - lp_l_);
            lp_r_ += cutoff * ((saw_mix * 0.52f - noise * 0.025f) - lp_r_);

            // Periodic low-mid telemetry pulse every ~0.55s (E3 / B3, >2.5 octaves lower)
            const float cyc = std::fmod(t, 0.55f);
            const float blip_env = (t > 0.70f && cyc < 0.11f) ? std::exp(-cyc * 34.0f) * std::min(1.0f, cyc * 320.0f) : 0.0f;
            const float blip_f = (int(t / 0.55f) % 2 == 0) ? 164.81f : 246.94f;
            const float blip = (std::sin(kTwoPi * blip_f * cyc) + 0.25f * std::sin(kTwoPi * 2.0f * blip_f * cyc)) *
                               blip_env * 0.16f;
            const float blip_pan = (int(t / 0.55f) % 2 == 0) ? 0.30f : 0.70f;

            sig_l += (lp_l_ * wobble + blip * (1.0f - blip_pan)) * fade_in;
            sig_r += (lp_r_ * wobble + blip * blip_pan) * fade_in;
        } else if (phase == Phase::FlashIn) {
            // 260 ms braindance sync-lock bass power swell -> warm low-pass sweep without shrillness
            const float u = std::clamp(phase_time_s_ / 0.26f, 0.0f, 1.0f);
            const float riser_f = 73.42f + 265.0f * (u * u);
            riser_p_ = WrapPhase(riser_p_ + riser_f * dt);

            drone_p1_ = WrapPhase(drone_p1_ + (41.20f + 41.20f * u) * dt);
            const float bed = std::sin(kTwoPi * drone_p1_) * (0.45f - u * 0.15f);
            const float riser = (std::sin(kTwoPi * riser_p_) + 0.40f * std::sin(kTwoPi * 0.5f * riser_p_)) *
                                (0.30f + 0.55f * u);
            const float whoosh = noise * (0.05f + 0.24f * u * u);

            const float alpha = 0.032f + 0.095f * u;
            lp_l_ += alpha * ((bed + riser + whoosh) - lp_l_);
            lp_r_ += alpha * ((bed + riser - whoosh * 0.7f) - lp_r_);
            sig_l = lp_l_;
            sig_r = lp_r_;
        } else if (phase == Phase::FlashOut) {
            // 640 ms warm analog braindance chord + deep filtered exhale dissolving into VR stream
            const float u = std::clamp(phase_time_s_ / 0.64f, 0.0f, 1.0f);
            const float env = std::pow(1.0f - u, 1.75f) * std::min(1.0f, phase_time_s_ * 120.0f);

            // Deep Cyberpunk E-minor-7 / sus2 analog pad (~1.5 octaves lower than before)
            constexpr float kFreqs[5] = {82.41f, 123.47f, 164.81f, 246.94f, 293.66f};
            constexpr float kDetune[5] = {1.000f, 1.003f, 0.997f, 1.004f, 0.996f};
            float ch_l = 0.0f, ch_r = 0.0f;
            for (int k = 0; k < 5; k++) {
                chord_p_[k] = WrapPhase(chord_p_[k] + kFreqs[k] * kDetune[k] * dt);
                const float s = std::sin(kTwoPi * chord_p_[k]);
                const float w = (k == 0) ? 0.34f : (0.22f / float(k + 1) + 0.11f);
                const float pan = 0.25f + 0.5f * (float(k) / 4.0f);
                ch_l += s * w * (1.0f - pan * 0.4f);
                ch_r += s * w * (0.6f + pan * 0.4f);
            }

            // Warm sub-filtered breath exhale
            const float air_alpha = std::max(0.008f, 0.075f * (1.0f - u));
            lp_l_ += air_alpha * ((noise * 0.26f * (1.0f - u)) - lp_l_);
            lp_r_ += air_alpha * ((-noise * 0.26f * (1.0f - u)) - lp_r_);

            sig_l = (ch_l * 0.92f + lp_l_) * env;
            sig_r = (ch_r * 0.92f + lp_r_) * env;
        }

        const float out_l = FastSoftClip(sig_l) * kMasterGain;
        const float out_r = FastSoftClip(sig_r) * kMasterGain;
        out_stereo[i * 2 + 0] = (int16_t)std::clamp((int32_t)out_l, -32767, 32767);
        out_stereo[i * 2 + 1] = (int16_t)std::clamp((int32_t)out_r, -32767, 32767);

        total_time_s_ += dt;
        phase_time_s_ += dt;
    }
}

} // namespace pyrolinkvr
