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

// YVR (Play For Dream MR) seated-safe auto floor-offset policy.
// Only applies an upward lift for the legacy YVR ~0.82 m floor quirk (raw_y < 0.92 m),
// never lifting seated pilots (0.95-1.25 m) up to standing height. When STAGE and
// LOCAL_FLOOR agree on a valid eye height (>= 0.90 m), trusts the headset floor directly.
inline float ComputeYvrAutoFloorOffset(
    float raw_y,
    bool has_stage_y,
    float stage_y,
    float nominal_standing_height = 1.65f) noexcept
{
    if (has_stage_y && std::fabs(stage_y - raw_y) <= 0.12f &&
        raw_y >= 0.90f && raw_y <= 2.05f) {
        return 0.0f;
    }
    if (raw_y > 0.25f && raw_y < 0.92f) {
        float off = nominal_standing_height - raw_y;
        if (off < 0.0f) off = 0.0f;
        if (off > 1.20f) off = 1.20f;
        return off;
    }
    if (raw_y > 2.05f && raw_y < 3.50f) {
        float off = nominal_standing_height - raw_y;
        if (off > 0.0f) off = 0.0f;
        if (off < -1.20f) off = -1.20f;
        return off;
    }
    return 0.0f;
}

// Clears any stale YVR auto floor offset once raw_y settles into a valid seated/standing
// height range (>= 0.95 m), including silent high-origin wake settle steps.
inline bool ShouldClearYvrFloorOffset(
    float raw_y,
    float floor_offset,
    bool have_last_raw_y,
    float last_raw_y) noexcept
{
    const bool silent_high_settle =
        floor_offset < -0.01f && have_last_raw_y &&
        (last_raw_y - raw_y) > 0.25f &&
        raw_y >= 0.95f && raw_y <= 2.00f;
    const bool positive_settled =
        floor_offset > 0.01f && raw_y >= 0.95f && raw_y <= 2.05f;
    return positive_settled || silent_high_settle;
}

} // namespace pyrolinkvr
