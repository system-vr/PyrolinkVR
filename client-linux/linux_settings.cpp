#include "linux_settings.h"

#include <fstream>
#include <string>

namespace pyrolinkvr {

namespace {

std::string Trim(std::string s) {
    while (!s.empty() && (s.back() == '\r' || s.back() == '\n' || s.back() == ' ' || s.back() == '\t')) {
        s.pop_back();
    }
    size_t i = 0;
    while (i < s.size() && (s[i] == ' ' || s[i] == '\t')) ++i;
    return s.substr(i);
}

} // namespace

LinuxSettings LoadLinuxSettings(const std::string& config_dir) {
    LinuxSettings s;
    std::ifstream f(config_dir + "/settings.ini");
    if (!f.is_open()) return s;

    std::string line;
    while (std::getline(f, line)) {
        const size_t eq = line.find('=');
        if (eq == std::string::npos) continue;
        const std::string key = Trim(line.substr(0, eq));
        const std::string val = Trim(line.substr(eq + 1));
        if (key == "last_host_ip") {
            s.last_host_ip = val;
        } else if (key == "disable_vortex_animation") {
            s.disable_vortex_animation = (val == "1" || val == "true");
        } else if (key == "req_height") {
            try { s.req_height = std::stoi(val); } catch (...) {}
        } else if (key == "req_refresh_hz") {
            try { s.req_refresh_hz = std::stoi(val); } catch (...) {}
        } else if (key == "floor_cm") {
            try { s.floor_cm = std::stoi(val); } catch (...) {}
        }
    }
    return s;
}

bool SaveLinuxSettings(const std::string& config_dir, const LinuxSettings& s) {
    std::ofstream f(config_dir + "/settings.ini", std::ios::trunc);
    if (!f.is_open()) return false;
    f << "last_host_ip=" << s.last_host_ip << "\n";
    f << "disable_vortex_animation=" << (s.disable_vortex_animation ? "1" : "0") << "\n";
    f << "req_height=" << s.req_height << "\n";
    f << "req_refresh_hz=" << s.req_refresh_hz << "\n";
    f << "floor_cm=" << s.floor_cm << "\n";
    return true;
}

} // namespace pyrolinkvr
