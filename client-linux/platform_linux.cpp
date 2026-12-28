#include "platform_linux.h"
#include "log.h"

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <arpa/inet.h>
#include <dirent.h>
#include <filesystem>
#include <fstream>
#include <ifaddrs.h>
#include <linux/wireless.h>
#include <netdb.h>
#include <netinet/in.h>
#include <sstream>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <thread>
#include <unistd.h>
#include <vector>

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

namespace {

bool ContainsCI(const std::string& hay, const char* needle) {
    const size_t nlen = std::strlen(needle);
    if (nlen == 0 || hay.size() < nlen) return false;
    auto it = std::search(hay.begin(), hay.end(), needle, needle + nlen,
                          [](unsigned char a, unsigned char b) {
                              return std::tolower(a) == std::tolower(b);
                          });
    return it != hay.end();
}

} // namespace

ControllerBatteries ReadControllerBatteries() {
    ControllerBatteries out;
    DIR* dir = ::opendir("/sys/class/power_supply");
    if (!dir) return out;
    while (struct dirent* ent = ::readdir(dir)) {
        if (ent->d_name[0] == '.') continue;
        const std::string name(ent->d_name);
        const std::string base = "/sys/class/power_supply/" + name;
        if (ReadFirstLine(base + "/type") != "Battery") continue;
        // Skip the main headset battery (scope == System or empty)
        const std::string scope = ReadFirstLine(base + "/scope");
        if (scope != "Device" && !ContainsCI(name, "hid") && !ContainsCI(name, "controller") &&
            !ContainsCI(name, "left") && !ContainsCI(name, "right")) {
            continue;
        }
        const std::string cap = ReadFirstLine(base + "/capacity");
        if (cap.empty()) continue;
        BatteryInfo bi;
        try {
            bi.percent = std::stoi(cap);
            bi.valid = (bi.percent >= 0 && bi.percent <= 100);
            const std::string st = ReadFirstLine(base + "/status");
            bi.charging = (st == "Charging" || st == "Full");
        } catch (...) {
            continue;
        }
        if (!bi.valid) continue;

        const std::string model = ReadFirstLine(base + "/model_name");
        const std::string id = name + " " + model;
        if (ContainsCI(id, "left") || (!out.left.valid && !ContainsCI(id, "right"))) {
            out.left = bi;
        } else if (ContainsCI(id, "right") || !out.right.valid) {
            out.right = bi;
        }
    }
    ::closedir(dir);
    return out;
}

WifiStats ReadWifiStats() {
    WifiStats out;
    std::ifstream f("/proc/net/wireless");
    if (!f.is_open()) return out;

    std::string line;
    // Skip two header lines
    std::getline(f, line);
    std::getline(f, line);

    std::string iface;
    int rssi = 0;
    while (std::getline(f, line)) {
        const size_t colon = line.find(':');
        if (colon == std::string::npos) continue;
        std::string cand = line.substr(0, colon);
        while (!cand.empty() && std::isspace(static_cast<unsigned char>(cand.front()))) cand.erase(cand.begin());
        while (!cand.empty() && std::isspace(static_cast<unsigned char>(cand.back()))) cand.pop_back();
        if (cand.empty()) continue;

        std::istringstream iss(line.substr(colon + 1));
        int status = 0;
        double link_q = 0.0, level = 0.0;
        if (!(iss >> status >> link_q >> level)) continue;
        iface = cand;
        // Drivers report dBm directly (negative) or 0..255 offset by -256
        rssi = (level <= 0.0) ? static_cast<int>(std::lround(level))
                              : (level > 100.0 ? static_cast<int>(std::lround(level)) - 256 : 0);
        break;
    }
    if (iface.empty()) return out;

    out.valid = true;
    out.rssi_dbm = rssi;

    const int fd = ::socket(AF_INET, SOCK_DGRAM, 0);
    if (fd >= 0) {
        struct iwreq req{};
        std::strncpy(req.ifr_name, iface.c_str(), IFNAMSIZ - 1);
        if (::ioctl(fd, SIOCGIWRATE, &req) == 0 && req.u.bitrate.value > 0) {
            out.link_mbps = req.u.bitrate.value / 1000000;
            out.rx_mbps = out.link_mbps;
            out.tx_mbps = out.link_mbps;
        }
        std::memset(&req, 0, sizeof(req));
        std::strncpy(req.ifr_name, iface.c_str(), IFNAMSIZ - 1);
        if (::ioctl(fd, SIOCGIWFREQ, &req) == 0) {
            const double hz = static_cast<double>(req.u.freq.m) * std::pow(10.0, req.u.freq.e);
            if (hz > 1e8) {
                out.freq_mhz = static_cast<int>(std::lround(hz / 1e6));
            }
        }
        ::close(fd);
    }
    return out;
}

} // namespace linux_platform

namespace {

constexpr const char* kSoftApSocketPath = "/run/softapmanager.streaming.socket";

std::string GetWirelessPhyPath(const std::string& sysfs_net_root, const std::string& ifname) {
    namespace fs = std::filesystem;
    std::error_code ec;
    fs::path phy = fs::path(sysfs_net_root) / ifname / "phy80211";
    if (!fs::exists(phy, ec)) return {};
    fs::path canon = fs::canonical(phy, ec);
    return ec ? std::string{} : canon.string();
}

std::string ResolveEgressInterfaceForPeer(const std::string& peer_ip) {
    if (peer_ip.empty()) return {};
    addrinfo hints{};
    hints.ai_family = AF_UNSPEC;
    hints.ai_socktype = SOCK_DGRAM;
    hints.ai_flags = AI_NUMERICHOST;
    addrinfo* res = nullptr;
    if (::getaddrinfo(peer_ip.c_str(), "40221", &hints, &res) != 0 || !res) {
        return {};
    }
    std::string iface;
    const int probe = ::socket(res->ai_family, SOCK_DGRAM | SOCK_CLOEXEC, 0);
    if (probe >= 0) {
        sockaddr_storage local{};
        socklen_t local_len = sizeof(local);
        if (::connect(probe, res->ai_addr, res->ai_addrlen) == 0 &&
            ::getsockname(probe, reinterpret_cast<sockaddr*>(&local), &local_len) == 0) {
            ifaddrs* addrs = nullptr;
            if (::getifaddrs(&addrs) == 0) {
                for (ifaddrs* it = addrs; it != nullptr; it = it->ifa_next) {
                    if (!it->ifa_addr || !it->ifa_name || it->ifa_addr->sa_family != local.ss_family) continue;
                    bool match = false;
                    if (local.ss_family == AF_INET) {
                        const auto* a = reinterpret_cast<const sockaddr_in*>(it->ifa_addr);
                        const auto* b = reinterpret_cast<const sockaddr_in*>(&local);
                        match = (a->sin_addr.s_addr == b->sin_addr.s_addr);
                    } else if (local.ss_family == AF_INET6) {
                        const auto* a = reinterpret_cast<const sockaddr_in6*>(it->ifa_addr);
                        const auto* b = reinterpret_cast<const sockaddr_in6*>(&local);
                        match = (std::memcmp(&a->sin6_addr, &b->sin6_addr, sizeof(in6_addr)) == 0);
                    }
                    if (match) {
                        iface = it->ifa_name;
                        break;
                    }
                }
                ::freeifaddrs(addrs);
            }
        }
        ::close(probe);
    }
    ::freeaddrinfo(res);
    return iface;
}

std::vector<std::string> EnumerateWirelessInterfaces(const std::string& sysfs_net_root,
                                                     const std::string& target_phy) {
    namespace fs = std::filesystem;
    std::vector<std::string> result;
    std::error_code ec;
    for (const auto& entry : fs::directory_iterator(sysfs_net_root, ec)) {
        const std::string name = entry.path().filename().string();
        const std::string phy = GetWirelessPhyPath(sysfs_net_root, name);
        if (phy.empty()) continue;
        if (target_phy.empty() || phy == target_phy) {
            result.push_back(name);
        }
    }
    std::sort(result.begin(), result.end());
    return result;
}

std::string RunCommandCapture(const std::string& cmd) {
    FILE* pipe = ::popen(cmd.c_str(), "r");
    if (!pipe) return {};
    std::string out;
    char buf[512];
    while (std::fgets(buf, sizeof(buf), pipe) != nullptr) {
        out += buf;
    }
    ::pclose(pipe);
    return out;
}

std::string ReadTextFile(const std::string& path) {
    std::ifstream f(path);
    if (!f.is_open()) return {};
    std::stringstream ss;
    ss << f.rdbuf();
    return ss.str();
}

std::string FindVrCmdBinary() {
    std::vector<std::string> candidate_jsons;
    if (const char* env_rt = std::getenv("XR_RUNTIME_JSON"); env_rt && env_rt[0] != '\0') {
        candidate_jsons.emplace_back(env_rt);
    }
    if (const char* home = std::getenv("HOME"); home && home[0] != '\0') {
        candidate_jsons.emplace_back(std::string(home) + "/.config/openxr/1/active_runtime.json");
    }
    for (const auto& json_path : candidate_jsons) {
        const std::string contents = ReadTextFile(json_path);
        if (contents.empty()) continue;
        const std::string resolved = ResolveVrCmdFromRuntimeJson(json_path, contents);
        if (!resolved.empty() && ::access(resolved.c_str(), X_OK) == 0) {
            return resolved;
        }
    }
#if defined(__aarch64__)
    if (::access("/opt/steamvr/bin/linuxarm64/vrcmd", X_OK) == 0) {
        return "/opt/steamvr/bin/linuxarm64/vrcmd";
    }
#else
    if (::access("/opt/steamvr/bin/linux64/vrcmd", X_OK) == 0) {
        return "/opt/steamvr/bin/linux64/vrcmd";
    }
#endif
    return {};
}

} // namespace

SteamOsScanGuard::~SteamOsScanGuard() {
    Release();
}

void SteamOsScanGuard::Acquire(const std::string& peer_ip) {
    AcquireWithOverrides(kSoftApSocketPath, "/sys/class/net", peer_ip);
}

void SteamOsScanGuard::AcquireWithOverrides(const std::string& socket_path,
                                            const std::string& sysfs_net_root,
                                            const std::string& peer_ip) {
    Release();

    namespace fs = std::filesystem;
    std::error_code ec;
    if (socket_path.empty() || !fs::exists(socket_path, ec)) {
        return;
    }

    std::string target_phy;
    const std::string egress = ResolveEgressInterfaceForPeer(peer_ip);
    if (!egress.empty()) {
        target_phy = GetWirelessPhyPath(sysfs_net_root, egress);
        if (target_phy.empty()) {
            CLOG("scan-guard: route to %s uses non-wireless interface '%s'; skipping Wi-Fi scan lock",
                 peer_ip.c_str(), egress.c_str());
            return;
        }
    }

    std::vector<std::string> ifaces = EnumerateWirelessInterfaces(sysfs_net_root, target_phy);
    if (ifaces.empty()) {
        return;
    }

    int fd = ::socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return;

    sockaddr_un addr{};
    addr.sun_family = AF_UNIX;
    std::strncpy(addr.sun_path, socket_path.c_str(), sizeof(addr.sun_path) - 1);

    if (::connect(fd, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) != 0) {
        CLOG("scan-guard: connect(%s) failed: %s", socket_path.c_str(), std::strerror(errno));
        ::close(fd);
        return;
    }

    std::string joined;
    for (size_t i = 0; i < ifaces.size(); ++i) {
        if (i > 0) {
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
            joined += ",";
        }
        joined += ifaces[i];
        std::string msg = "streamon\t" + ifaces[i] + "\n";
        ssize_t n = ::send(fd, msg.data(), msg.size(), MSG_NOSIGNAL);
        if (n <= 0) {
            CLOG("scan-guard: send(streamon %s) failed: %s", ifaces[i].c_str(), std::strerror(errno));
            ::close(fd);
            return;
        }
    }

    sock_fd_ = fd;
    CLOG("scan-guard: suppressed SteamOS background Wi-Fi scans on [%s] (peer=%s)",
         joined.c_str(), peer_ip.empty() ? "<any>" : peer_ip.c_str());
}

void SteamOsScanGuard::Release() {
    if (sock_fd_ >= 0) {
        ::close(sock_fd_);
        sock_fd_ = -1;
        CLOG("scan-guard: released SteamOS Wi-Fi scan lock");
    }
}

void UnlockSteamFrameRefreshRate(float target_hz, bool force_update) {
    const float effective_hz = (target_hz > 1.0f) ? target_hz : 144.0f;
    const std::string vrcmd = FindVrCmdBinary();
    if (vrcmd.empty()) {
        const char* env_rt = std::getenv("XR_RUNTIME_JSON");
        CLOG("steamframe: UnlockSteamFrameRefreshRate skipped (vrcmd not found; XR_RUNTIME_JSON=%s)",
             (env_rt && env_rt[0]) ? env_rt : "<unset>");
        return;
    }

    std::string app_key;
    if (const char* steam_app_id = std::getenv("SteamAppId");
        steam_app_id && steam_app_id[0] != '\0' && std::strcmp(steam_app_id, "0") != 0) {
        app_key = std::string("steam.app.") + steam_app_id;
    } else {
        std::string apps = RunCommandCapture("\"" + vrcmd + "\" --dumpapps 2>/dev/null");
        std::istringstream iss(apps);
        std::string line;
        while (std::getline(iss, line)) {
            if (line.find("pyrolinkvr") != std::string::npos &&
                line.find("system.generated.openxr.") != std::string::npos) {
                auto start = line.find("system.generated.openxr.");
                auto end = line.find_first_of(" \t\r\n\"'", start);
                app_key = (end == std::string::npos) ? line.substr(start)
                                                     : line.substr(start, end - start);
                break;
            }
        }
    }

    if (app_key.empty()) {
        CLOG("steamframe: UnlockSteamFrameRefreshRate skipped (app_key not yet in vrcmd --dumpapps; vrcmd=%s)",
             vrcmd.c_str());
        return;
    }

    const std::string setting_key = app_key + ".preferredRefreshRate";
    float existing = 0.0f;
    {
        std::string current = RunCommandCapture(
            "\"" + vrcmd + "\" --settings-float \"" + setting_key + "\" 2>/dev/null");
        if (!current.empty()) {
            existing = std::strtof(current.c_str(), nullptr);
        }
    }
    if (!force_update && existing >= effective_hz - 0.5f) {
        CLOG("steamframe: preferredRefreshRate already %.1f Hz for %s (target=%.1f Hz)",
             existing, app_key.c_str(), effective_hz);
        return;
    }

    char hz_buf[32];
    std::snprintf(hz_buf, sizeof(hz_buf), "%.1f", effective_hz);
    std::string set_cmd = "\"" + vrcmd + "\" --set-settings-float \"" +
                          setting_key + "\" " + hz_buf + " >/dev/null 2>&1";
    const int rc = std::system(set_cmd.c_str());
    CLOG("steamframe: vrcmd=%s app_key=%s preferredRefreshRate %.1f -> %.1f Hz (force=%d, rc=%d)",
         vrcmd.c_str(), app_key.c_str(), existing, effective_hz, force_update ? 1 : 0, rc);
}

} // namespace pyrolinkvr
