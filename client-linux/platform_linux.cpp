#include "platform_linux.h"

#include <cstdlib>
#include <dirent.h>
#include <fstream>
#include <sys/stat.h>

namespace pyrolinkvr {
namespace linux_platform {

namespace {

std::string ReadFirstLine(const std::string& path) {
    std::ifstream f(path);
    if (!f.is_open()) return {};
    std::string s;
    std::getline(f, s);
    while (!s.empty() &&
           (s.back() == '\n' || s.back() == '\r' || s.back() == '\0' || s.back() == ' ')) {
        s.pop_back();
    }
    return s;
}

void EnsureDir(const std::string& path) {
    if (path.empty()) return;
    std::string cur;
    for (size_t i = 0; i < path.size(); ++i) {
        cur.push_back(path[i]);
        if (path[i] == '/' && cur.size() > 1) {
            ::mkdir(cur.c_str(), 0755);
        }
    }
    ::mkdir(cur.c_str(), 0755);
}

std::string GetHomeDir() {
    const char* home = std::getenv("HOME");
    return (home && home[0]) ? std::string(home) : std::string("/tmp");
}

} // namespace

std::string GetDataDir() {
    const char* xdg = std::getenv("XDG_DATA_HOME");
    std::string base = (xdg && xdg[0]) ? std::string(xdg) : (GetHomeDir() + "/.local/share");
    std::string dir = base + "/pyrolinkvr";
    EnsureDir(dir);
    return dir;
}

std::string GetConfigDir() {
    const char* xdg = std::getenv("XDG_CONFIG_HOME");
    std::string base = (xdg && xdg[0]) ? std::string(xdg) : (GetHomeDir() + "/.config");
    std::string dir = base + "/pyrolinkvr";
    EnsureDir(dir);
    return dir;
}

std::string GetDownloadsDir() {
    std::string dl = GetHomeDir() + "/Downloads";
    struct stat st{};
    if (::stat(dl.c_str(), &st) == 0 && S_ISDIR(st.st_mode)) {
        return dl;
    }
    return GetDataDir();
}

BatteryInfo ReadBattery() {
    BatteryInfo info;

    // 1. Steam Frame charger daemon battery source
    std::string deckard_pct = ReadFirstLine("/run/deckardcharger/battery_percent");
    if (!deckard_pct.empty()) {
        try {
            info.percent = std::stoi(deckard_pct);
            info.valid = (info.percent >= 0 && info.percent <= 100);
            std::string status = ReadFirstLine("/run/deckardcharger/battery_status");
            info.charging = (status == "Charging" || status == "Full");
            if (info.valid) return info;
        } catch (...) {
        }
    }

    // 2. Standard Linux power_supply fallback
    DIR* dir = ::opendir("/sys/class/power_supply");
    if (!dir) return info;
    while (struct dirent* ent = ::readdir(dir)) {
        if (ent->d_name[0] == '.') continue;
        std::string base = std::string("/sys/class/power_supply/") + ent->d_name;
        if (ReadFirstLine(base + "/type") != "Battery") continue;
        std::string cap = ReadFirstLine(base + "/capacity");
        if (!cap.empty()) {
            try {
                info.percent = std::stoi(cap);
                info.valid = (info.percent >= 0 && info.percent <= 100);
                std::string st = ReadFirstLine(base + "/status");
                info.charging = (st == "Charging" || st == "Full");
                break;
            } catch (...) {
            }
        }
    }
    ::closedir(dir);
    return info;
}

std::string ReadDeviceModel() {
    std::string model = ReadFirstLine("/sys/firmware/devicetree/base/model");
    if (!model.empty()) return model;
    model = ReadFirstLine("/sys/devices/virtual/dmi/id/product_name");
    return model.empty() ? std::string("Linux VR Headset") : model;
}

} // namespace linux_platform
} // namespace pyrolinkvr
