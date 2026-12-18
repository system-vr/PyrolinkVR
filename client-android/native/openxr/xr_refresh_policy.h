#pragma once

#include <cmath>
#include <string>
#include <vector>

namespace pyrolinkvr {

struct RefreshRateDecision {
    bool should_call_xr = false;
    float target_hz = 0.0f;
    std::string reason;
};

inline RefreshRateDecision DecideDisplayRefreshRateRequest(
    bool is_steam_frame,
    const std::vector<float>& supported_rates,
    float requested_hz,
    float current_measured_hz)
{
    if (supported_rates.empty()) {
        return {false, 0.0f, "runtime returned no supported refresh rates"};
    }

    float best = supported_rates[0];
    float best_diff = std::fabs(best - requested_hz);
    for (float r : supported_rates) {
        const float d = std::fabs(r - requested_hz);
        if (d < best_diff) {
            best = r;
            best_diff = d;
        }
    }

    // Steam Frame (SteamVR/OpenXR) often enumerates only [72] via XR_FB_display_refresh_rate
    // even when SteamOS is actively driving the panel at 90/120/144 Hz.
    // Never call xrRequestDisplayRefreshRateFB with a rate LOWER than what was requested
    // or what the display is already running at.
    if (is_steam_frame) {
        const bool would_downgrade_request = (requested_hz > 0.0f && best + 1.0f < requested_hz);
        const bool would_downgrade_current = (current_measured_hz > 0.0f && best + 1.0f < current_measured_hz);
        if (would_downgrade_request || would_downgrade_current) {
            return {
                false,
                current_measured_hz > 0.0f ? current_measured_hz : requested_hz,
                "skipping XR_FB_display_refresh_rate downgrade on Steam Frame (runtime only enumerated lower rate)"
            };
        }
    }

    return {true, best, "applying closest supported refresh rate"};
}

struct FovAngles {
    float left = 0.0f;
    float right = 0.0f;
    float up = 0.0f;
    float down = 0.0f;
};

// Damps sub-milliradian per-frame FOV jitter on Steam Frame while passing genuine IPD/FOV changes.
inline FovAngles StabilizeSteamFrameFov(
    const FovAngles& prev,
    bool has_prev,
    const FovAngles& curr,
    float deadband_rad = 0.002f)
{
    if (!has_prev) return curr;
    const bool within_deadband =
        std::fabs(curr.left  - prev.left)  < deadband_rad &&
        std::fabs(curr.right - prev.right) < deadband_rad &&
        std::fabs(curr.up    - prev.up)    < deadband_rad &&
        std::fabs(curr.down  - prev.down)  < deadband_rad;
    return within_deadband ? prev : curr;
}

} // namespace pyrolinkvr
