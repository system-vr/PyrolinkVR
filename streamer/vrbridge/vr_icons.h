#pragma once

#include "vr_log.h"
#include "vr_platform.h"

#include <algorithm>
#include <cctype>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <sstream>
#include <string>
#include <vector>

namespace pyrolinkvr::bridge {

struct IconSet {
    std::string off;             // 5001 Prop_NamedIconPathDeviceOff_String
    std::string searching;       // 5002 Prop_NamedIconPathDeviceSearching_String
    std::string searching_alert; // 5003 Prop_NamedIconPathDeviceSearchingAlert_String
    std::string ready;           // 5004 Prop_NamedIconPathDeviceReady_String
    std::string ready_alert;     // 5005 Prop_NamedIconPathDeviceReadyAlert_String
    std::string not_ready;       // 5006 Prop_NamedIconPathDeviceNotReady_String
    std::string standby;         // 5007 Prop_NamedIconPathDeviceStandby_String
    std::string alert_low;       // 5008 Prop_NamedIconPathDeviceAlertLow_String
    std::string standby_alert;   // 5009 Prop_NamedIconPathDeviceStandbyAlert_String

    bool empty() const {
        return off.empty() && searching.empty() && searching_alert.empty() &&
               ready.empty() && ready_alert.empty() && not_ready.empty() &&
               standby.empty() && alert_low.empty() && standby_alert.empty();
    }

    int count() const {
        int n = 0;
        if (!off.empty()) n++;
        if (!searching.empty()) n++;
        if (!searching_alert.empty()) n++;
        if (!ready.empty()) n++;
        if (!ready_alert.empty()) n++;
        if (!not_ready.empty()) n++;
        if (!standby.empty()) n++;
        if (!alert_low.empty()) n++;
        if (!standby_alert.empty()) n++;
        return n;
    }
};

struct OpenVrDriverRoot {
    std::string driver_name;
    std::string root_dir;
};

namespace detail {

inline std::string to_lower_ascii(std::string s) {
    for (char& ch : s) ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
    return s;
}

inline std::string strip_sep_lower(const std::string& s) {
    std::string out;
    out.reserve(s.size());
    for (unsigned char ch : s) {
        if (ch == '_' || ch == '-' || ch == '.' || ch == ' ') continue;
        out.push_back(static_cast<char>(std::tolower(ch)));
    }
    return out;
}

inline std::string json_unescape(const std::string& raw) {
    std::string out;
    out.reserve(raw.size());
    for (size_t i = 0; i < raw.size(); ++i) {
        if (raw[i] == '\\' && i + 1 < raw.size()) {
            const char next = raw[++i];
            if (next == '\\' || next == '"' || next == '/') out.push_back(next);
            else if (next == 'n') out.push_back('\n');
            else if (next == 'r') out.push_back('\r');
            else if (next == 't') out.push_back('\t');
            else out.push_back(next);
        } else {
            out.push_back(raw[i]);
        }
    }
    return out;
}

inline bool read_quoted_string(const std::string& text, size_t& pos, std::string& out) {
    while (pos < text.size() && std::isspace(static_cast<unsigned char>(text[pos]))) ++pos;
    if (pos >= text.size() || text[pos] != '"') return false;
    ++pos;
    std::string raw;
    while (pos < text.size()) {
        const char c = text[pos++];
        if (c == '\\' && pos < text.size()) {
            raw.push_back(c);
            raw.push_back(text[pos++]);
            continue;
        }
        if (c == '"') {
            out = json_unescape(raw);
            return true;
        }
        raw.push_back(c);
    }
    return false;
}

inline std::vector<std::string> parse_json_string_array_field(const std::string& json, const std::string& key) {
    std::vector<std::string> result;
    const std::string needle = "\"" + key + "\"";
    size_t pos = json.find(needle);
    if (pos == std::string::npos) return result;
    pos = json.find('[', pos + needle.size());
    if (pos == std::string::npos) return result;
    ++pos;
    while (pos < json.size()) {
        while (pos < json.size() && (std::isspace(static_cast<unsigned char>(json[pos])) || json[pos] == ',')) ++pos;
        if (pos >= json.size() || json[pos] == ']') break;
        std::string item;
        if (!read_quoted_string(json, pos, item)) break;
        if (!item.empty()) result.push_back(std::move(item));
    }
    return result;
}

inline std::string parse_json_string_field(const std::string& json, const std::string& key) {
    const std::string needle = "\"" + key + "\"";
    size_t pos = json.find(needle);
    if (pos == std::string::npos) return {};
    pos = json.find(':', pos + needle.size());
    if (pos == std::string::npos) return {};
    ++pos;
    std::string val;
    if (!read_quoted_string(json, pos, val)) return {};
    return val;
}

inline std::string read_text_file(const std::string& path) {
    std::ifstream f(path, std::ios::binary);
    if (!f) return {};
    return std::string((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
}

inline bool read_image_dimensions(const std::string& path, uint32_t& out_w, uint32_t& out_h) {
    out_w = 0;
    out_h = 0;
    std::ifstream f(path, std::ios::binary);
    if (!f) return false;
    uint8_t hdr[24] = {};
    f.read(reinterpret_cast<char*>(hdr), sizeof(hdr));
    const std::streamsize got = f.gcount();
    // PNG signature + IHDR width/height (bytes 16..23 big-endian)
    if (got >= 24 && hdr[0] == 0x89 && hdr[1] == 'P' && hdr[2] == 'N' && hdr[3] == 'G') {
        out_w = (uint32_t(hdr[16]) << 24) | (uint32_t(hdr[17]) << 16) | (uint32_t(hdr[18]) << 8) | uint32_t(hdr[19]);
        out_h = (uint32_t(hdr[20]) << 24) | (uint32_t(hdr[21]) << 16) | (uint32_t(hdr[22]) << 8) | uint32_t(hdr[23]);
        return out_w > 0 && out_h > 0;
    }
    // GIF87a / GIF89a logical screen width/height (bytes 6..9 little-endian)
    if (got >= 10 && hdr[0] == 'G' && hdr[1] == 'I' && hdr[2] == 'F' && hdr[3] == '8') {
        out_w = uint32_t(hdr[6]) | (uint32_t(hdr[7]) << 8);
        out_h = uint32_t(hdr[8]) | (uint32_t(hdr[9]) << 8);
        return out_w > 0 && out_h > 0;
    }
    return false;
}

inline std::string driver_name_for_root(const std::string& root_dir) {
    const std::string manifest = read_text_file(join_path(root_dir, "driver.vrdrivermanifest"));
    if (!manifest.empty()) {
        const std::string name = parse_json_string_field(manifest, "name");
        if (!name.empty()) return name;
    }
    std::error_code ec;
    const auto p = std::filesystem::path(root_dir);
    return p.filename().string();
}

inline bool is_icon_size_valid(uint32_t w, uint32_t h, bool /*is_hmd*/) {
    // SteamVR status icons are typically 32x32..50x32 (and 2x variants up to 100x64),
    // with some vendor icons (e.g. Play For Dream MR) authored at 33x32 / 33x33.
    return w >= 24 && w <= 128 && h >= 24 && h <= 128;
}

// Minimal parser for driver.vrresources "statusicons" object:
// { "statusicons": { "<model>": { "Off": "...", "Ready": "...", "Alias": "..." }, ... } }
inline std::map<std::string, std::map<std::string, std::string>> parse_vrresources_statusicons(const std::string& json) {
    std::map<std::string, std::map<std::string, std::string>> out;
    size_t pos = json.find("\"statusicons\"");
    if (pos == std::string::npos) return out;
    pos = json.find('{', pos + 13);
    if (pos == std::string::npos) return out;
    ++pos;

    auto skip_ws = [&]() {
        while (pos < json.size() && (std::isspace(static_cast<unsigned char>(json[pos])) || json[pos] == ',')) ++pos;
    };

    while (pos < json.size()) {
        skip_ws();
        if (pos >= json.size() || json[pos] == '}') break;
        std::string model_key;
        if (!read_quoted_string(json, pos, model_key)) break;
        pos = json.find(':', pos);
        if (pos == std::string::npos) break;
        ++pos;
        skip_ws();
        if (pos >= json.size() || json[pos] != '{') break;
        ++pos;

        std::map<std::string, std::string> entries;
        while (pos < json.size()) {
            skip_ws();
            if (pos >= json.size() || json[pos] == '}') {
                if (pos < json.size()) ++pos;
                break;
            }
            std::string k;
            if (!read_quoted_string(json, pos, k)) break;
            pos = json.find(':', pos);
            if (pos == std::string::npos) break;
            ++pos;
            skip_ws();
            std::string v;
            if (read_quoted_string(json, pos, v)) {
                entries[to_lower_ascii(k)] = v;
            } else {
                // Skip non-string value defensively until ',' or '}'
                while (pos < json.size() && json[pos] != ',' && json[pos] != '}') ++pos;
            }
        }
        if (!model_key.empty() && !entries.empty()) {
            out[to_lower_ascii(model_key)] = std::move(entries);
        }
    }
    return out;
}

inline std::string normalize_icon_token(const std::string& driver_name, const std::string& val) {
    if (val.empty()) return {};
    if (val.front() == '{') return val;
    if (val.rfind("icons/", 0) == 0 || val.rfind("icons\\", 0) == 0) {
        return "{" + driver_name + "}/" + val;
    }
    return "{" + driver_name + "}/icons/" + val;
}

inline void fill_from_vrresources_map(
    const std::map<std::string, std::map<std::string, std::string>>& table,
    const std::string& driver_name,
    const std::vector<std::string>& key_candidates,
    IconSet& dst)
{
    const std::map<std::string, std::string>* found = nullptr;
    for (const auto& raw_k : key_candidates) {
        const std::string lk = to_lower_ascii(raw_k);
        auto it = table.find(lk);
        if (it != table.end()) {
            found = &it->second;
            break;
        }
    }
    if (!found) return;

    // Follow at most one Alias indirection.
    auto alias_it = found->find("alias");
    if (alias_it != found->end()) {
        auto target = table.find(to_lower_ascii(alias_it->second));
        if (target != table.end()) found = &target->second;
    }

    auto assign_if_empty = [&](std::string& field, const char* k1, const char* k2 = nullptr, const char* k3 = nullptr) {
        if (!field.empty()) return;
        auto it = found->find(k1);
        if (it == found->end() && k2 != nullptr) it = found->find(k2);
        if (it == found->end() && k3 != nullptr) it = found->find(k3);
        if (it != found->end() && !it->second.empty()) {
            field = normalize_icon_token(driver_name, it->second);
        }
    };

    assign_if_empty(dst.off, "prop_namediconpathdeviceoff_string", "off", "deviceoff");
    assign_if_empty(dst.searching, "prop_namediconpathdevicesearching_string", "searching", "devicesearching");
    assign_if_empty(dst.searching_alert, "prop_namediconpathdevicesearchingalert_string", "searchingalert", "devicesearchingalert");
    assign_if_empty(dst.ready, "prop_namediconpathdeviceready_string", "ready", "deviceready");
    assign_if_empty(dst.ready_alert, "prop_namediconpathdevicereadyalert_string", "readyalert", "devicereadyalert");
    assign_if_empty(dst.not_ready, "prop_namediconpathdevicenotready_string", "notready", "devicenotready");
    assign_if_empty(dst.standby, "prop_namediconpathdevicestandby_string", "standby", "devicestandby");
    assign_if_empty(dst.alert_low, "prop_namediconpathdevicealertlow_string", "alertlow", "devicealertlow");
    assign_if_empty(dst.standby_alert, "prop_namediconpathdevicestandbyalert_string", "standbyalert", "devicestandbyalert");
}

inline void scan_icons_dir_into(
    const std::string& driver_name,
    const std::string& root_dir,
    bool is_hmd,
    bool is_right_ctrl,
    const std::vector<std::string>& model_tokens,
    IconSet& dst)
{
    const std::string icons_dir = join_path(join_path(root_dir, "resources"), "icons");
    std::error_code ec;
    if (!std::filesystem::is_directory(icons_dir, ec)) return;

    struct Candidate {
        std::string filename;
        std::string lower;
        std::string compact;
        int base_score = 0;
    };
    std::vector<Candidate> files;

    for (const auto& entry : std::filesystem::directory_iterator(icons_dir, ec)) {
        if (!entry.is_regular_file(ec)) continue;
        const std::string fname = entry.path().filename().string();
        const std::string lower = to_lower_ascii(fname);
        const bool is_png = lower.size() > 4 && lower.rfind(".png") == lower.size() - 4;
        const bool is_gif = lower.size() > 4 && lower.rfind(".gif") == lower.size() - 4;
        if (!is_png && !is_gif) continue;
        // Skip @2x / _2x density variants and SteamVR hex-hash suffixed theme variants (e.g. .b4bfb144.png).
        if (lower.find("_2x.") != std::string::npos || lower.find("@2x.") != std::string::npos) continue;
        const size_t first_dot = lower.find('.');
        const size_t last_dot = lower.rfind('.');
        if (first_dot != std::string::npos && last_dot != first_dot) continue;

        uint32_t w = 0, h = 0;
        if (!read_image_dimensions(entry.path().string(), w, h)) continue;
        if (!is_icon_size_valid(w, h, is_hmd)) continue;

        const std::string compact = strip_sep_lower(fname);
        int score = 0;
        if (is_hmd) {
            if (lower.find("headset") != std::string::npos || lower.find("hmd") != std::string::npos) score += 20;
            if (lower.find("controller") != std::string::npos || lower.find("handtracking") != std::string::npos) score -= 30;
        } else {
            if (lower.find("controller") != std::string::npos ||
                lower.find("left") != std::string::npos ||
                lower.find("right") != std::string::npos) score += 15;
            if (lower.find("headset") != std::string::npos || lower.find("hmd") != std::string::npos ||
                lower.find("handtracking") != std::string::npos) score -= 30;
            if (is_right_ctrl) {
                if (lower.find("right") != std::string::npos) score += 25;
                if (lower.find("left") != std::string::npos) score -= 25;
            } else {
                if (lower.find("left") != std::string::npos) score += 25;
                if (lower.find("right") != std::string::npos) score -= 25;
            }
        }
        for (const auto& tok : model_tokens) {
            if (!tok.empty() && compact.find(strip_sep_lower(tok)) != std::string::npos) score += 15;
        }
        if (score > 0) {
            files.push_back(Candidate{fname, lower, compact, score});
        }
    }

    auto pick_state = [&](std::string& field, auto matcher) {
        if (!field.empty()) return;
        int best_score = 0;
        std::string best_file;
        for (const auto& c : files) {
            const int s = matcher(c.lower);
            if (s > 0 && c.base_score + s > best_score) {
                best_score = c.base_score + s;
                best_file = c.filename;
            }
        }
        if (!best_file.empty()) {
            field = "{" + driver_name + "}/icons/" + best_file;
        }
    };

    pick_state(dst.off, [](const std::string& l) {
        return (l.find("_off.") != std::string::npos || l.find("off.") != std::string::npos) ? 20 : 0;
    });
    pick_state(dst.searching_alert, [](const std::string& l) {
        return (l.find("searching") != std::string::npos && l.find("alert") != std::string::npos) ? 25 : 0;
    });
    pick_state(dst.searching, [](const std::string& l) {
        return (l.find("searching") != std::string::npos && l.find("alert") == std::string::npos) ? 20 : 0;
    });
    pick_state(dst.alert_low, [](const std::string& l) {
        return (l.find("ready_low") != std::string::npos || l.find("alert_low") != std::string::npos ||
                l.find("_low.") != std::string::npos) ? 25 : 0;
    });
    pick_state(dst.ready_alert, [](const std::string& l) {
        return (l.find("ready_alert") != std::string::npos || l.find("_info.") != std::string::npos) ? 22 : 0;
    });
    pick_state(dst.ready, [](const std::string& l) {
        return (l.find("_ready.") != std::string::npos) ? 20 : 0;
    });
    pick_state(dst.not_ready, [](const std::string& l) {
        return (l.find("not_ready") != std::string::npos || l.find("_error.") != std::string::npos) ? 20 : 0;
    });
    pick_state(dst.standby_alert, [](const std::string& l) {
        return (l.find("standby") != std::string::npos && l.find("alert") != std::string::npos) ? 25 : 0;
    });
    pick_state(dst.standby, [](const std::string& l) {
        return (l.find("standby") != std::string::npos && l.find("alert") == std::string::npos) ? 20 : 0;
    });
}

} // namespace detail

inline std::vector<OpenVrDriverRoot> parse_openvrpaths_driver_roots(const std::string& vrpath_json) {
    std::vector<OpenVrDriverRoot> roots;
    std::error_code ec;

    // 1) External drivers registered in openvrpaths.vrpath (e.g. vrlink_pfd_mr).
    for (const auto& dir : detail::parse_json_string_array_field(vrpath_json, "external_drivers")) {
        if (std::filesystem::is_directory(dir, ec)) {
            const std::string name = detail::driver_name_for_root(dir);
            if (!name.empty()) roots.push_back(OpenVrDriverRoot{name, dir});
        }
    }

    // 2) Built-in SteamVR drivers under <runtime>/drivers/* (e.g. oculus, vrlink).
    for (const auto& rt : detail::parse_json_string_array_field(vrpath_json, "runtime")) {
        const std::string drivers_dir = join_path(rt, "drivers");
        if (!std::filesystem::is_directory(drivers_dir, ec)) continue;
        for (const auto& entry : std::filesystem::directory_iterator(drivers_dir, ec)) {
            if (!entry.is_directory(ec)) continue;
            const std::string dir = entry.path().string();
            const std::string name = detail::driver_name_for_root(dir);
            if (!name.empty()) roots.push_back(OpenVrDriverRoot{name, dir});
        }
    }
    return roots;
}

inline std::vector<OpenVrDriverRoot> discover_openvr_driver_roots() {
    const std::string vrpath = openvrpaths_vrpath_file();
    if (vrpath.empty()) return {};
    const std::string text = detail::read_text_file(vrpath);
    if (text.empty()) return {};
    return parse_openvrpaths_driver_roots(text);
}

inline bool token_exists_in_roots(const std::string& token, const std::vector<OpenVrDriverRoot>& roots) {
    if (token.size() < 4 || token.front() != '{') return false;
    const size_t close = token.find('}');
    if (close == std::string::npos || close + 2 >= token.size() || token[close + 1] != '/') return false;
    const std::string driver = token.substr(1, close - 1);
    const std::string rel = token.substr(close + 2);
    for (const auto& r : roots) {
        if (detail::to_lower_ascii(r.driver_name) != detail::to_lower_ascii(driver)) continue;
        const std::string full = join_path(join_path(r.root_dir, "resources"), rel);
        if (file_exists(full)) return true;
    }
    return false;
}

inline IconSet build_named_icon_set(
    const std::string& driver,
    const std::string& prefix,
    const std::vector<OpenVrDriverRoot>& roots,
    bool has_vr_resources,
    bool (*vr_probe)(const char* token) = nullptr)
{
    IconSet out;
    auto probe = [&](const std::string& filename) -> std::string {
        const std::string tok = "{" + driver + "}/icons/" + filename;
        if (has_vr_resources && vr_probe != nullptr && vr_probe(tok.c_str())) return tok;
        if (token_exists_in_roots(tok, roots)) return tok;
        return {};
    };
    auto pick = [&](std::initializer_list<const char*> suffixes) -> std::string {
        for (const char* suf : suffixes) {
            const std::string hit = probe(prefix + suf);
            if (!hit.empty()) return hit;
        }
        return {};
    };

    out.off             = pick({"_off.png"});
    out.searching       = pick({"_searching.gif", "_searching.png", "_seaching.gif"});
    out.searching_alert = pick({"_searching_alert.gif", "_searching_alert.png", "_alert_searching.gif"});
    out.ready           = pick({"_ready.png"});
    out.ready_alert     = pick({"_ready_alert.png", "_info.png"});
    out.not_ready       = pick({"_error.png", "_not_ready.png"});
    out.standby         = pick({"_standby.png"});
    out.alert_low       = pick({"_ready_low.png", "_alert_low.png"});
    out.standby_alert   = pick({"_standby_alert.png"});
    return out;
}

inline IconSet resolve_vendor_driver_icons(
    const std::string& driver_name,
    const std::vector<OpenVrDriverRoot>& roots,
    bool is_hmd,
    bool is_right_ctrl,
    const std::vector<std::string>& vrres_keys,
    const std::vector<std::string>& scan_tokens)
{
    IconSet out;
    for (const auto& r : roots) {
        if (detail::to_lower_ascii(r.driver_name) != detail::to_lower_ascii(driver_name)) continue;
        // Strategy 1: driver.vrresources statusicons map (authoritative per-model mapping).
        const std::string vrres = detail::read_text_file(
            join_path(join_path(r.root_dir, "resources"), "driver.vrresources"));
        if (!vrres.empty()) {
            const auto table = detail::parse_vrresources_statusicons(vrres);
            detail::fill_from_vrresources_map(table, r.driver_name, vrres_keys, out);
        }
        // Strategy 2: directory scan with PNG/GIF dimension validation & keyword scoring.
        detail::scan_icons_dir_into(r.driver_name, r.root_dir, is_hmd, is_right_ctrl, scan_tokens, out);
        if (!out.empty()) break;
    }
    return out;
}

#ifdef VR_INIT_SERVER_DRIVER_CONTEXT
inline bool vr_resources_probe_icon(const char* token) {
    if (!token || token[0] == '\0' || vr::VRResources() == nullptr) return false;
    char path[1024] = {};
    const uint32_t n = vr::VRResources()->GetResourceFullPath(token, "icons", path, sizeof(path));
    return n > 0 && path[0] != '\0';
}

inline void apply_icon_set_properties(
    vr::PropertyContainerHandle_t container,
    const IconSet& icons,
    bool is_controller,
    bool is_right)
{
    auto set_if = [&](vr::ETrackedDeviceProperty prop, const std::string& val) {
        if (!val.empty()) {
            vr::VRProperties()->SetStringProperty(container, prop, val.c_str());
        }
    };
    set_if(vr::Prop_NamedIconPathDeviceOff_String, icons.off);
    set_if(vr::Prop_NamedIconPathDeviceSearching_String, icons.searching);
    set_if(vr::Prop_NamedIconPathDeviceSearchingAlert_String, icons.searching_alert);
    set_if(vr::Prop_NamedIconPathDeviceReady_String, icons.ready);
    set_if(vr::Prop_NamedIconPathDeviceReadyAlert_String, icons.ready_alert);
    set_if(vr::Prop_NamedIconPathDeviceNotReady_String, icons.not_ready);
    set_if(vr::Prop_NamedIconPathDeviceStandby_String, icons.standby);
    set_if(vr::Prop_NamedIconPathDeviceAlertLow_String, icons.alert_low);
    set_if(vr::Prop_NamedIconPathDeviceStandbyAlert_String, icons.standby_alert);
    if (is_controller && !icons.off.empty()) {
        set_if(is_right ? vr::Prop_NamedIconPathControllerRightDeviceOff_String
                        : vr::Prop_NamedIconPathControllerLeftDeviceOff_String,
               icons.off);
    }
}
#endif

} // namespace pyrolinkvr::bridge
