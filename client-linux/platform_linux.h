#pragma once

#include <cstdint>
#include <string>

namespace pyrolinkvr {
namespace linux_platform {

struct BatteryInfo {
    bool valid = false;
    int percent = -1;       // 0..100
    bool charging = false;
};

// Returns ~/.local/share/pyrolinkvr (or $XDG_DATA_HOME/pyrolinkvr), creating it if needed.
std::string GetDataDir();

// Returns ~/.config/pyrolinkvr (or $XDG_CONFIG_HOME/pyrolinkvr), creating it if needed.
std::string GetConfigDir();

// Returns ~/Downloads if writable, else GetDataDir().
std::string GetDownloadsDir();

// Reads /run/deckardcharger/battery_percent + battery_status (Steam Frame exact UI value),
// falling back to /sys/class/power_supply/*/capacity.
BatteryInfo ReadBattery();

// Reads /sys/firmware/devicetree/base/model, falling back to DMI product_name.
std::string ReadDeviceModel();

// SteamOS has no Android runtime permission prompts.
inline bool HasMicPermission() { return true; }

} // namespace linux_platform
} // namespace pyrolinkvr
