#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <sstream>
#include <string>
#include <vector>

namespace pyrolinkvr {

constexpr int kMinSupportedRefreshHz = 50;
constexpr int kMaxSupportedRefreshHz = 240;

// Filters, rounds, sorts, and deduplicates OpenXR-enumerated display refresh rates
// (supports high-refresh headsets such as 144, 180, 200, and 207 Hz up to 240 Hz).
inline std::vector<int> NormalizeSupportedRefreshRates(const std::vector<float>& raw_rates) {
    std::vector<int> out;
    out.reserve(raw_rates.size());
    for (float r : raw_rates) {
        if (!std::isfinite(r) || r < static_cast<float>(kMinSupportedRefreshHz) ||
            r > static_cast<float>(kMaxSupportedRefreshHz) + 1.0f) {
            continue;
        }
        const int hz = std::clamp(static_cast<int>(std::lround(r)),
                                  kMinSupportedRefreshHz, kMaxSupportedRefreshHz);
        out.push_back(hz);
    }
    std::sort(out.begin(), out.end());
    out.erase(std::unique(out.begin(), out.end()), out.end());
    return out;
}

// Parses Steam Frame dual-eye DRM mode lines from /sys/class/drm/*/modes prefixed with
// "2*" (e.g. "2*2160x2160_120", "2*2160x2160@144", "2*2160x2160p90"), updating
// out_max_eye_width and appending normalized [50..240] Hz refresh rates.
inline void ParseSteamFrameDrmModes(
    const std::string& modes_text,
    uint32_t& out_max_eye_width,
    std::vector<int>& out_refresh_rates) {
    std::istringstream iss(modes_text);
    std::string line;
    while (std::getline(iss, line)) {
        while (!line.empty() && (line.back() == '\r' || line.back() == '\n' || line.back() == ' ')) {
            line.pop_back();
        }
        if (line.rfind("2*", 0) != 0) continue;
        const size_t x_pos = line.find('x', 2);
        if (x_pos == std::string::npos || x_pos <= 2) continue;
        char* w_end = nullptr;
        const unsigned long w = std::strtoul(line.c_str() + 2, &w_end, 10);
        if (w_end != line.c_str() + x_pos || w < 1024ul || w > 8192ul) continue;
        if (static_cast<uint32_t>(w) > out_max_eye_width) {
            out_max_eye_width = static_cast<uint32_t>(w);
        }
        char* h_end = nullptr;
        const unsigned long h = std::strtoul(line.c_str() + x_pos + 1, &h_end, 10);
        if (h_end == line.c_str() + x_pos + 1 || h < 512ul || h > 8192ul) continue;
        if (*h_end == '_' || *h_end == '@' || *h_end == 'p' || *h_end == 'P') {
            char* hz_end = nullptr;
            const float hz_f = std::strtof(h_end + 1, &hz_end);
            if (hz_end != h_end + 1 && std::isfinite(hz_f) &&
                hz_f >= static_cast<float>(kMinSupportedRefreshHz) &&
                hz_f <= static_cast<float>(kMaxSupportedRefreshHz) + 1.0f) {
                const int hz = std::clamp(static_cast<int>(std::lround(hz_f)),
                                          kMinSupportedRefreshHz, kMaxSupportedRefreshHz);
                out_refresh_rates.push_back(hz);
            }
        }
    }
    std::sort(out_refresh_rates.begin(), out_refresh_rates.end());
    out_refresh_rates.erase(
        std::unique(out_refresh_rates.begin(), out_refresh_rates.end()),
        out_refresh_rates.end());
}

// Builds the sorted, unique non-Auto refresh-rate choices for the in-VR lobby UI.
// - When the runtime enumerates real rates (e.g. PFD MR [72,80,90] or a 207 Hz headset),
//   returns only those real rates (hiding unsupported choices like 120 Hz on PFD MR).
// - Protects against the Steam Frame quirk where XR_FB_display_refresh_rate reports only
//   [72] regardless of whether SteamOS is currently at 72 or 90/120/144 Hz, preferring
//   kernel-probed DRM panel modes (platform_rates) before static presets.
inline std::vector<int> BuildLobbyRefreshRateOptions(
    bool is_steam_frame,
    const std::vector<int>& enumerated_rates,
    int live_measured_hz,
    const std::vector<int>& platform_rates = {}) {
    const bool valid_live =
        live_measured_hz >= kMinSupportedRefreshHz && live_measured_hz <= kMaxSupportedRefreshHz;
    const bool steam_frame_stub_only =
        is_steam_frame && enumerated_rates.size() == 1 && enumerated_rates[0] <= 75;

    std::vector<int> out;
    if (!enumerated_rates.empty() && !steam_frame_stub_only) {
        for (int hz : enumerated_rates) {
            if (hz >= kMinSupportedRefreshHz && hz <= kMaxSupportedRefreshHz) {
                out.push_back(hz);
            }
        }
    }
    if (out.empty() && !platform_rates.empty()) {
        for (int hz : platform_rates) {
            if (hz >= kMinSupportedRefreshHz && hz <= kMaxSupportedRefreshHz) {
                out.push_back(hz);
            }
        }
    }
    if (out.empty()) {
        if (is_steam_frame) {
            out = {72, 90, 120, 144};
        } else {
            out = {72, 80, 90, 120};
        }
    }
    if (valid_live) {
        bool already_present = false;
        for (int hz : out) {
            if (std::abs(hz - live_measured_hz) <= 1) {
                already_present = true;
                break;
            }
        }
        if (!already_present) {
            out.push_back(live_measured_hz);
        }
    }
    std::sort(out.begin(), out.end());
    out.erase(std::unique(out.begin(), out.end()), out.end());
    return out;
}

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
