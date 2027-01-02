#pragma once

#include "vr_icons.h"
#include "vr_log.h"

#include <algorithm>
#include <cctype>
#include <fstream>
#include <sstream>
#include <string>
#include <vector>

namespace pyrolinkvr::bridge {

struct Config {
    int width = 3840;       // full side-by-side canvas (both eyes)
    int height = 1920;
    uint32_t requested_height = 0; // Actual client requested eye height (0 = Auto / no clamp)
    int fps = 90;
    float ipd = 0.063f;
    float fov_tan = 1.0f;
    float eye_aspect = 0.0f;
    float render_scale = 1.0f;
    float publish_scale = 1.0f;
    bool parallel_projections = true;
};

struct DeviceProfileHint {
    std::string manufacturer;
    std::string model;
    std::string device;
    std::string runtime_name;
    std::string interaction_profile;
    std::string controller_family;
    bool valid = false;
};

enum class ControllerFamily {
    GenericTouch,
    Quest1,
    Quest2,
    QuestPro,
    Quest3,
    Quest3S,
    PlayForDreamMR,
    PicoNeo3,
    Pico4,
    Pico4Ultra,
    ViveFocus,
    SteamFrame,
};

struct DeviceSpecs {
    ControllerFamily family = ControllerFamily::GenericTouch;
    std::string hmd_model_number = "PyrolinkVR HMD";
    std::string hmd_manufacturer = "PyrolinkVR";
    std::string ctrl_model_left = "PyrolinkVR Controller (Left)";
    std::string ctrl_model_right = "PyrolinkVR Controller (Right)";
    std::string ctrl_manufacturer = "PyrolinkVR";
    std::string tracking_system = "pyrolinkvr";
    std::string controller_type = "oculus_touch";
    std::string input_profile = "{oculus}/input/touch_profile.json";
    std::string registered_prefix = "oculus/1WMHH000X00000_Controller_";
    std::vector<std::string> left_render_candidates;
    std::vector<std::string> right_render_candidates;
    bool allow_pfd_driver_model = false;
    IconSet hmd_icons;
    IconSet ctrl_left_icons;
    IconSet ctrl_right_icons;
};

inline bool contains_ci(const std::string& haystack, const std::string& needle) {
    if (needle.empty() || haystack.size() < needle.size()) return false;
    auto it = std::search(haystack.begin(), haystack.end(), needle.begin(), needle.end(),
                          [](unsigned char a, unsigned char b) {
                              return std::tolower(a) == std::tolower(b);
                          });
    return it != haystack.end();
}

inline DeviceProfileHint parse_device_profile_hint(const std::string& text) {
    DeviceProfileHint hint;
    std::istringstream iss(text);
    std::string line;
    while (std::getline(iss, line)) {
        while (!line.empty() && (line.back() == '\r' || line.back() == ' ')) line.pop_back();
        const auto eq = line.find('=');
        if (eq == std::string::npos) continue;
        const std::string key = line.substr(0, eq);
        const std::string val = line.substr(eq + 1);
        if (key == "manufacturer") hint.manufacturer = val;
        else if (key == "model") hint.model = val;
        else if (key == "device") hint.device = val;
        else if (key == "runtime") hint.runtime_name = val;
        else if (key == "interaction") hint.interaction_profile = val;
        else if (key == "family") hint.controller_family = val;
    }
    hint.valid = !hint.manufacturer.empty() || !hint.model.empty() ||
                 !hint.controller_family.empty() || !hint.interaction_profile.empty();
    return hint;
}

inline std::string appdata_pyro_path(const char* filename) {
    const std::string state = state_directory_path();
    if (!state.empty()) {
        ensure_dir_exists(state);
        return join_path(state, filename);
    }
    return join_path(module_directory(), filename);
}

inline DeviceProfileHint load_device_profile_hint() {
    std::ifstream f(appdata_pyro_path("device_profile.cache"));
    if (!f) return {};
    std::string text((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
    return parse_device_profile_hint(text);
}

inline int load_hand_tracking_mode_config() {
    std::ifstream f(appdata_pyro_path("hand_tracking.cfg"));
    if (!f) return 0;
    int mode = 0;
    f >> mode;
    return (mode >= 1 && mode <= 3) ? mode : 0;
}

inline bool load_hand_tracking_enabled_config() {
    return load_hand_tracking_mode_config() != 0;
}

inline DeviceSpecs select_device_specs(const DeviceProfileHint& hint, bool has_pfd_driver) {
    DeviceSpecs s;
    const std::string& mf = hint.manufacturer;
    const std::string& mdl = hint.model;
    const std::string& dev = hint.device;
    const std::string& rt = hint.runtime_name;
    const std::string& ip = hint.interaction_profile;
    const std::string& fam = hint.controller_family;

    if (contains_ci(fam, "PlayForDream") || contains_ci(mf, "Play For Dream") ||
        contains_ci(mdl, "PFDM") || contains_ci(rt, "YVR") || contains_ci(ip, "yvr/touch_controller")) {
        s.family = ControllerFamily::PlayForDreamMR;
        s.hmd_model_number = mdl.empty() ? "Play For Dream MR" : mdl;
        s.hmd_manufacturer = mf.empty() ? "Play For Dream" : mf;
        s.ctrl_manufacturer = s.hmd_manufacturer;
        s.ctrl_model_left = "Play For Dream MR (Left Controller)";
        s.ctrl_model_right = "Play For Dream MR (Right Controller)";
        s.allow_pfd_driver_model = has_pfd_driver;
        if (has_pfd_driver) {
            s.left_render_candidates.push_back("{vrlink_pfd_mr}/rendermodels/pfd_mr_controller_left");
            s.right_render_candidates.push_back("{vrlink_pfd_mr}/rendermodels/pfd_mr_controller_right");
        }
        s.left_render_candidates.push_back("oculus_quest_plus_controller_left");
        s.left_render_candidates.push_back("oculus_quest2_controller_left");
        s.right_render_candidates.push_back("oculus_quest_plus_controller_right");
        s.right_render_candidates.push_back("oculus_quest2_controller_right");
        return s;
    }

    if (contains_ci(fam, "QuestPro") || contains_ci(dev, "seacliff") || contains_ci(mdl, "Quest Pro")) {
        s.family = ControllerFamily::QuestPro;
        s.hmd_model_number = "Meta Quest Pro";
        s.hmd_manufacturer = "Meta";
        s.ctrl_manufacturer = "Meta";
        s.ctrl_model_left = "Meta Quest Pro (Left Controller)";
        s.ctrl_model_right = "Meta Quest Pro (Right Controller)";
        s.left_render_candidates = {"oculus_quest_pro_controller_left", "oculus_quest_plus_controller_left", "oculus_quest2_controller_left"};
        s.right_render_candidates = {"oculus_quest_pro_controller_right", "oculus_quest_plus_controller_right", "oculus_quest2_controller_right"};
        return s;
    }

    if (contains_ci(fam, "Quest3") || contains_ci(dev, "eureka") || contains_ci(dev, "panther") ||
        contains_ci(mdl, "Quest 3")) {
        const bool is_3s = contains_ci(fam, "Quest3S") || contains_ci(dev, "panther") || contains_ci(mdl, "3S");
        s.family = is_3s ? ControllerFamily::Quest3S : ControllerFamily::Quest3;
        s.hmd_model_number = is_3s ? "Meta Quest 3S" : "Meta Quest 3";
        s.hmd_manufacturer = "Meta";
        s.ctrl_manufacturer = "Meta";
        s.ctrl_model_left = s.hmd_model_number + " (Left Controller)";
        s.ctrl_model_right = s.hmd_model_number + " (Right Controller)";
        s.left_render_candidates = {"oculus_quest_plus_controller_left", "oculus_quest2_controller_left"};
        s.right_render_candidates = {"oculus_quest_plus_controller_right", "oculus_quest2_controller_right"};
        return s;
    }

    if (contains_ci(fam, "Quest2") || contains_ci(dev, "hollywood") || contains_ci(mdl, "Quest 2")) {
        s.family = ControllerFamily::Quest2;
        s.hmd_model_number = "Meta Quest 2";
        s.hmd_manufacturer = "Meta";
        s.ctrl_manufacturer = "Meta";
        s.ctrl_model_left = "Meta Quest 2 (Left Controller)";
        s.ctrl_model_right = "Meta Quest 2 (Right Controller)";
        s.left_render_candidates = {"oculus_quest2_controller_left", "{oculus}/rendermodels/oculus_quest2_controller_left"};
        s.right_render_candidates = {"oculus_quest2_controller_right", "{oculus}/rendermodels/oculus_quest2_controller_right"};
        return s;
    }

    if (contains_ci(fam, "Quest1") || contains_ci(dev, "monterey") || contains_ci(mdl, "Quest")) {
        s.family = ControllerFamily::Quest1;
        s.hmd_model_number = mdl.empty() ? "Meta Quest" : mdl;
        s.hmd_manufacturer = "Meta";
        s.ctrl_manufacturer = "Meta";
        s.ctrl_model_left = s.hmd_model_number + " (Left Controller)";
        s.ctrl_model_right = s.hmd_model_number + " (Right Controller)";
        s.left_render_candidates = {"oculus_quest_controller_left", "oculus_quest2_controller_left"};
        s.right_render_candidates = {"oculus_quest_controller_right", "oculus_quest2_controller_right"};
        return s;
    }

    if (contains_ci(fam, "Pico") || contains_ci(mf, "Pico") || contains_ci(mf, "ByteDance") ||
        contains_ci(ip, "bytedance/pico")) {
        s.family = contains_ci(fam, "Neo3") ? ControllerFamily::PicoNeo3
                 : (contains_ci(fam, "Ultra") ? ControllerFamily::Pico4Ultra : ControllerFamily::Pico4);
        s.hmd_model_number = mdl.empty() ? "PICO Headset" : mdl;
        s.hmd_manufacturer = "PICO";
        s.ctrl_manufacturer = "PICO";
        s.ctrl_model_left = s.hmd_model_number + " (Left Controller)";
        s.ctrl_model_right = s.hmd_model_number + " (Right Controller)";
        s.left_render_candidates = {"oculus_quest_plus_controller_left", "oculus_quest2_controller_left"};
        s.right_render_candidates = {"oculus_quest_plus_controller_right", "oculus_quest2_controller_right"};
        return s;
    }

    if (contains_ci(fam, "ViveFocus") || contains_ci(mf, "HTC") || contains_ci(ip, "htc/vive_focus")) {
        s.family = ControllerFamily::ViveFocus;
        s.hmd_model_number = mdl.empty() ? "HTC VIVE Focus" : mdl;
        s.hmd_manufacturer = "HTC";
        s.ctrl_manufacturer = "HTC";
        s.ctrl_model_left = s.hmd_model_number + " (Left Controller)";
        s.ctrl_model_right = s.hmd_model_number + " (Right Controller)";
        s.left_render_candidates = {"oculus_quest_plus_controller_left", "oculus_quest2_controller_left"};
        s.right_render_candidates = {"oculus_quest_plus_controller_right", "oculus_quest2_controller_right"};
        return s;
    }

    if (contains_ci(fam, "SteamFrame") || contains_ci(ip, "valve/frame_controller") ||
        contains_ci(mdl, "Steam Frame") || contains_ci(mdl, "SteamFrame") ||
        contains_ci(mdl, "Deckard") || contains_ci(dev, "deckard") ||
        (contains_ci(mf, "Valve") && contains_ci(mdl, "SM8650"))) {
        s.family = ControllerFamily::SteamFrame;
        s.hmd_model_number = mdl.empty() ? "Steam Frame" : mdl;
        s.hmd_manufacturer = "Valve";
        s.ctrl_manufacturer = "Valve";
        s.ctrl_model_left = "Steam Frame (Left Controller)";
        s.ctrl_model_right = "Steam Frame (Right Controller)";
        s.left_render_candidates = {"oculus_quest_plus_controller_left", "oculus_quest2_controller_left", "generic_controller"};
        s.right_render_candidates = {"oculus_quest_plus_controller_right", "oculus_quest2_controller_right", "generic_controller"};
        return s;
    }

    // Generic fallback when no headset-specific hint matched: never assume PFD MR!
    if (!mdl.empty()) s.hmd_model_number = mdl;
    if (!mf.empty()) {
        s.hmd_manufacturer = mf;
        s.ctrl_manufacturer = mf;
    }
    if (!mdl.empty()) {
        s.ctrl_model_left = mdl + " (Left Controller)";
        s.ctrl_model_right = mdl + " (Right Controller)";
    }
    s.left_render_candidates = {"oculus_quest_plus_controller_left", "oculus_quest2_controller_left", "generic_controller"};
    s.right_render_candidates = {"oculus_quest_plus_controller_right", "oculus_quest2_controller_right", "generic_controller"};
    return s;
}

inline void resolve_device_icons(
    DeviceSpecs& s,
    const std::vector<OpenVrDriverRoot>& roots,
    bool has_vr_resources = false,
    bool (*vr_probe)(const char* token) = nullptr)
{
    switch (s.family) {
        case ControllerFamily::PlayForDreamMR:
            if (s.allow_pfd_driver_model) {
                s.hmd_icons = resolve_vendor_driver_icons(
                    "vrlink_pfd_mr", roots, /*is_hmd=*/true, /*is_right=*/false,
                    {s.hmd_model_number, "Play For Dream MR", "PlayForDream", "PFD", "HMD"},
                    {"pfd", "playfordream", "headset"});
                if (s.hmd_icons.empty()) {
                    s.hmd_icons = build_named_icon_set("vrlink_pfd_mr", "headset_pfd_mr", roots, has_vr_resources, vr_probe);
                }
                s.ctrl_left_icons = resolve_vendor_driver_icons(
                    "vrlink_pfd_mr", roots, /*is_hmd=*/false, /*is_right=*/false,
                    {s.ctrl_model_left, "Play For Dream MR (Left Controller)", "ControllerLeft", "Controller"},
                    {"pfd", "playfordream", "left"});
                if (s.ctrl_left_icons.empty()) {
                    s.ctrl_left_icons = build_named_icon_set("vrlink_pfd_mr", "left_pfd_mr", roots, has_vr_resources, vr_probe);
                }
                s.ctrl_right_icons = resolve_vendor_driver_icons(
                    "vrlink_pfd_mr", roots, /*is_hmd=*/false, /*is_right=*/true,
                    {s.ctrl_model_right, "Play For Dream MR (Right Controller)", "ControllerRight", "Controller"},
                    {"pfd", "playfordream", "right"});
                if (s.ctrl_right_icons.empty()) {
                    s.ctrl_right_icons = build_named_icon_set("vrlink_pfd_mr", "right_pfd_mr", roots, has_vr_resources, vr_probe);
                }
            }
            if (s.hmd_icons.empty()) {
                s.hmd_icons = build_named_icon_set("oculus", "quest_headset", roots, has_vr_resources, vr_probe);
            }
            if (s.ctrl_left_icons.empty()) {
                s.ctrl_left_icons = build_named_icon_set("oculus", "rifts_left_controller", roots, has_vr_resources, vr_probe);
            }
            if (s.ctrl_right_icons.empty()) {
                s.ctrl_right_icons = build_named_icon_set("oculus", "rifts_right_controller", roots, has_vr_resources, vr_probe);
            }
            break;

        case ControllerFamily::Quest1:
        case ControllerFamily::Quest2:
        case ControllerFamily::QuestPro:
        case ControllerFamily::Quest3:
        case ControllerFamily::Quest3S:
            s.hmd_icons = build_named_icon_set("oculus", "quest_headset", roots, has_vr_resources, vr_probe);
            s.ctrl_left_icons = build_named_icon_set("oculus", "rifts_left_controller", roots, has_vr_resources, vr_probe);
            s.ctrl_right_icons = build_named_icon_set("oculus", "rifts_right_controller", roots, has_vr_resources, vr_probe);
            break;

        case ControllerFamily::Pico4Ultra:
            s.hmd_icons = build_named_icon_set("vrlink", "headset_pico4", roots, has_vr_resources, vr_probe);
            s.ctrl_left_icons = build_named_icon_set("vrlink", "left_pico4u", roots, has_vr_resources, vr_probe);
            if (s.ctrl_left_icons.empty()) {
                s.ctrl_left_icons = build_named_icon_set("vrlink", "left_pico4", roots, has_vr_resources, vr_probe);
            }
            s.ctrl_right_icons = build_named_icon_set("vrlink", "right_pico4u", roots, has_vr_resources, vr_probe);
            if (s.ctrl_right_icons.empty()) {
                s.ctrl_right_icons = build_named_icon_set("vrlink", "right_pico4", roots, has_vr_resources, vr_probe);
            }
            break;

        case ControllerFamily::Pico4:
        case ControllerFamily::PicoNeo3:
            s.hmd_icons = build_named_icon_set("vrlink", "headset_pico4", roots, has_vr_resources, vr_probe);
            s.ctrl_left_icons = build_named_icon_set("vrlink", "left_pico4", roots, has_vr_resources, vr_probe);
            s.ctrl_right_icons = build_named_icon_set("vrlink", "right_pico4", roots, has_vr_resources, vr_probe);
            break;

        case ControllerFamily::ViveFocus:
            s.hmd_icons = build_named_icon_set("vrlink", "headset_vivefocusvision", roots, has_vr_resources, vr_probe);
            s.ctrl_left_icons = build_named_icon_set("vrlink", "left_vivefocusvision", roots, has_vr_resources, vr_probe);
            s.ctrl_right_icons = build_named_icon_set("vrlink", "right_vivefocusvision", roots, has_vr_resources, vr_probe);
            break;

        case ControllerFamily::SteamFrame:
        case ControllerFamily::GenericTouch:
        default:
            break;
    }
}

inline void apply_client_request(Config& config, int req_h, int req_hz, int req_full_h = 0) {
    if (req_h >= 480 && req_h <= 6144) {
        config.height = req_h;
        config.width = req_h * 2;
    }
    if (req_hz >= 24 && req_hz <= 240) {
        config.fps = req_hz;
    }
    if (req_full_h >= 480 && req_full_h <= 8192) {
        config.requested_height = static_cast<uint32_t>(req_full_h);
    } else {
        config.requested_height = 0;
    }
}

inline Config load_config(const std::string& path) {
    Config config;
    std::ifstream file(path);
    std::string line;
    while (std::getline(file, line)) {
        const auto eq = line.find('=');
        if (eq == std::string::npos) continue;
        const std::string key = line.substr(0, eq);
        const std::string value = line.substr(eq + 1);
        try {
            if (key == "width") config.width = std::stoi(value);
            else if (key == "height") config.height = std::stoi(value);
            else if (key == "fps") config.fps = std::stoi(value);
            else if (key == "ipd") config.ipd = std::stof(value);
            else if (key == "fov_tan") config.fov_tan = std::stof(value);
            else if (key == "eye_aspect") config.eye_aspect = std::stof(value);
            else if (key == "render_scale") config.render_scale = std::stof(value);
            else if (key == "publish_scale") config.publish_scale = std::stof(value);
            else if (key == "parallel_projections") config.parallel_projections = std::stoi(value) != 0;
        } catch (...) {
            log("ignoring bad config line: " + line);
        }
    }
    std::ifstream req(appdata_pyro_path("client_request.txt"));
    int req_h = 0, req_hz = 0, req_full_h = 0;
    if (req >> req_h >> req_hz) {
        if (!(req >> req_full_h)) req_full_h = 0;
        apply_client_request(config, req_h, req_hz, req_full_h);
    }
    config.width &= ~3;
    config.height &= ~1;
    if (config.width < 64) config.width = 64;
    if (config.height < 64) config.height = 64;
    if (config.fps < 30) config.fps = 30;
    if (config.fps > 240) config.fps = 240;

    std::ostringstream summary;
    summary << "config " << config.width << "x" << config.height << "@" << config.fps
            << " ipd " << config.ipd;
    log(summary.str());
    return config;
}

} // namespace pyrolinkvr::bridge
