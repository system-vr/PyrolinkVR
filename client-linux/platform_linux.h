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

struct ControllerBatteries {
    BatteryInfo left;
    BatteryInfo right;
};

struct WifiStats {
    bool valid = false;
    int freq_mhz = 0;
    int link_mbps = 0;
    int rssi_dbm = 0;
    int rx_mbps = 0;
    int tx_mbps = 0;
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

// Scans /sys/class/power_supply/* for wireless controller batteries (HID/Bluetooth/USB).
ControllerBatteries ReadControllerBatteries();

// Interprets Linux SIOCGIWRATE 32-bit bitrate value as unsigned bps (avoids signed
// 32-bit overflow above 2147 Mbps on Wi-Fi 6E / Wi-Fi 7 2402-2882 Mbps links).
inline int DecodeWirelessLinkRateMbps(int32_t raw_bitrate_value) {
    if (raw_bitrate_value == 0) return 0;
    const uint32_t bps = static_cast<uint32_t>(raw_bitrate_value);
    return static_cast<int>(bps / 1000000u);
}

// Returns true when a Linux /sys/class/power_supply entry belongs to the main
// headset system battery rather than an attached HID/Bluetooth controller.
inline bool IsSystemBatterySupply(const std::string& name, const std::string& scope) {
    if (scope == "Device") return false;
    auto contains_ci = [](const std::string& hay, const char* needle) {
        size_t nlen = 0;
        while (needle[nlen] != '\0') ++nlen;
        if (nlen == 0 || hay.size() < nlen) return false;
        for (size_t i = 0; i + nlen <= hay.size(); ++i) {
            bool match = true;
            for (size_t j = 0; j < nlen; ++j) {
                unsigned char a = static_cast<unsigned char>(hay[i + j]);
                unsigned char b = static_cast<unsigned char>(needle[j]);
                if (a >= 'A' && a <= 'Z') a = static_cast<unsigned char>(a + ('a' - 'A'));
                if (b >= 'A' && b <= 'Z') b = static_cast<unsigned char>(b + ('a' - 'A'));
                if (a != b) { match = false; break; }
            }
            if (match) return true;
        }
        return false;
    };
    if (contains_ci(name, "hid") || contains_ci(name, "controller") ||
        contains_ci(name, "left") || contains_ci(name, "right")) {
        return false;
    }
    return true;
}

// Reads active Wi-Fi RSSI/frequency/bitrate from /proc/net/wireless + wireless ioctls.
// When peer_ip is non-empty, selects the egress interface used to reach that peer.
WifiStats ReadWifiStats(const std::string& peer_ip = "");

// Reads /sys/firmware/devicetree/base/model, falling back to DMI product_name.
std::string ReadDeviceModel();

// SteamOS has no Android runtime permission prompts.
inline bool HasMicPermission() { return true; }

} // namespace linux_platform

/// RAII guard that connects to SteamOS's /run/softapmanager.streaming.socket and
/// suppresses background cfg80211 Wi-Fi scans across the egress wireless interface
/// and all sibling interfaces sharing the same phy80211 radio.
/// Safe no-op on non-SteamOS Linux systems where the socket does not exist.
class SteamOsScanGuard {
public:
    SteamOsScanGuard() = default;
    ~SteamOsScanGuard();

    SteamOsScanGuard(const SteamOsScanGuard&) = delete;
    SteamOsScanGuard& operator=(const SteamOsScanGuard&) = delete;

    void Acquire(const std::string& peer_ip = "");
    void AcquireWithOverrides(const std::string& socket_path,
                              const std::string& sysfs_net_root,
                              const std::string& peer_ip = "");
    void Release();
    bool IsActive() const { return sock_fd_ >= 0; }

private:
    int sock_fd_ = -1;
};

/// Resolves <steamvr_root>/bin/<arch>/vrcmd from an OpenXR runtime JSON's library_path.
inline std::string ResolveVrCmdFromRuntimeJson(const std::string& json_path, const std::string& json_contents) {
    const std::string needle = "\"library_path\"";
    auto pos = json_contents.find(needle);
    if (pos == std::string::npos) return {};
    pos = json_contents.find(':', pos + needle.size());
    if (pos == std::string::npos) return {};
    auto q1 = json_contents.find('"', pos + 1);
    if (q1 == std::string::npos) return {};
    auto q2 = json_contents.find('"', q1 + 1);
    if (q2 == std::string::npos) return {};
    std::string lib_path = json_contents.substr(q1 + 1, q2 - q1 - 1);
    if (lib_path.empty()) return {};

    // Normalize slashes and resolve relative paths against json_path's parent directory.
    std::string base_dir;
    auto slash = json_path.find_last_of("/\\");
    if (slash != std::string::npos) base_dir = json_path.substr(0, slash);

    std::string full_lib = lib_path;
    if (!lib_path.empty() && lib_path[0] != '/' && lib_path[0] != '\\' && !base_dir.empty()) {
        if (lib_path.rfind("./", 0) == 0) lib_path = lib_path.substr(2);
        full_lib = base_dir + "/" + lib_path;
    }

    auto lib_slash = full_lib.find_last_of("/\\");
    if (lib_slash == std::string::npos) return {};
    return full_lib.substr(0, lib_slash) + "/vrcmd";
}

/// On Steam Frame / SteamOS, updates SteamVR's per-app preferredRefreshRate via `vrcmd`
/// when unset/lower than target_hz (default 144.0f) or when force_update is true.
/// Safe no-op if `vrcmd` is absent.
void UnlockSteamFrameRefreshRate(float target_hz = 144.0f, bool force_update = false);

} // namespace pyrolinkvr
