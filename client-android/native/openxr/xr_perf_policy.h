// Pure adaptive OpenXR performance-level policy (header-only for host unit tests).
#pragma once

#include <cstdint>

namespace pyrolinkvr {

enum class PerfTier {
    LobbyLow,      // CPU: SUSTAINED_LOW,  GPU: SUSTAINED_HIGH
    StreamNormal,  // CPU: SUSTAINED_HIGH, GPU: SUSTAINED_HIGH
    StreamBoost,   // CPU: SUSTAINED_HIGH, GPU: BOOST
};

struct PerfLevelState {
    PerfTier current = PerfTier::LobbyLow;
    uint64_t boost_hold_until_ms = 0;
};

// Pure adaptive OpenXR performance-level state machine:
// - Lobby -> LobbyLow
// - Streaming: starts at StreamNormal; promotes immediately to StreamBoost if
//   gpu_busy_ms > 0.60 * frame_period_ms OR had_decode_repeat is true (holds >= 5000 ms).
// - Drops back from StreamBoost -> StreamNormal only after boost_hold_until_ms expires
//   AND gpu_busy_ms < 0.45 * frame_period_ms.
inline PerfTier UpdateAdaptivePerfTier(
    PerfLevelState& state,
    bool is_streaming,
    double gpu_busy_ms,
    double frame_period_ms,
    bool had_decode_repeat,
    uint64_t now_ms)
{
    if (!is_streaming) {
        state.current = PerfTier::LobbyLow;
        state.boost_hold_until_ms = 0;
        return state.current;
    }

    const bool high_load =
        had_decode_repeat ||
        (frame_period_ms > 0.0 && gpu_busy_ms > frame_period_ms * 0.60);

    if (high_load) {
        state.current = PerfTier::StreamBoost;
        state.boost_hold_until_ms = now_ms + 5000;
        return state.current;
    }

    if (state.current == PerfTier::LobbyLow) {
        state.current = PerfTier::StreamNormal;
        return state.current;
    }

    if (state.current == PerfTier::StreamBoost) {
        const bool low_enough = (frame_period_ms <= 0.0 || gpu_busy_ms < frame_period_ms * 0.45);
        if (now_ms >= state.boost_hold_until_ms && low_enough) {
            state.current = PerfTier::StreamNormal;
        }
    }

    return state.current;
}

inline const char* PerfTierName(PerfTier tier) {
    switch (tier) {
        case PerfTier::LobbyLow: return "LobbyLow";
        case PerfTier::StreamNormal: return "StreamNormal";
        case PerfTier::StreamBoost: return "StreamBoost";
    }
    return "Unknown";
}

} // namespace pyrolinkvr
