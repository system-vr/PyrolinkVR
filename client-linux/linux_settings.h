#pragma once

#include <string>

namespace pyrolinkvr {

struct LinuxSettings {
    std::string last_host_ip;
    bool disable_vortex_animation = false;
    int req_height = 0;
    bool resolution_is_custom = false;
    int custom_resolution_height = 3200;
    int req_refresh_hz = 0;
    int floor_cm = 0;
};

inline int ClampCustomResolutionHeight(int h) {
    if (h < 1440) h = 1440;
    if (h > 5888) h = 5888;  // ~34 MP/eye ceiling (5440 base width @ SteamVR 150%)
    return ((h + 16) / 32) * 32;
}

LinuxSettings LoadLinuxSettings(const std::string& config_dir);
bool SaveLinuxSettings(const std::string& config_dir, const LinuxSettings& settings);

} // namespace pyrolinkvr
