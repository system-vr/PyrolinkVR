#pragma once

#include <string>

namespace pyrolinkvr {

struct LinuxSettings {
    std::string last_host_ip;
    bool disable_vortex_animation = false;
    int req_height = 0;
    int req_refresh_hz = 0;
    int floor_cm = 0;
};

LinuxSettings LoadLinuxSettings(const std::string& config_dir);
bool SaveLinuxSettings(const std::string& config_dir, const LinuxSettings& settings);

} // namespace pyrolinkvr
