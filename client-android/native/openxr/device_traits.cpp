#include "device_traits.h"

#include <algorithm>
#include <cctype>

#ifdef __ANDROID__
#include <sys/system_properties.h>
#elif defined(__linux__)
#include <dirent.h>
#include <fstream>
#endif

namespace pyrolinkvr {
namespace {

bool ContainsCI(const std::string& haystack, const std::string& needle) {
    if (needle.empty() || haystack.size() < needle.size()) return false;
    auto it = std::search(haystack.begin(), haystack.end(), needle.begin(), needle.end(),
                          [](unsigned char a, unsigned char b) {
                              return std::tolower(a) == std::tolower(b);
                          });
    return it != haystack.end();
}

#ifdef __ANDROID__
std::string GetAndroidProp(const char* name) {
    char buf[PROP_VALUE_MAX + 1] = {};
    const int len = __system_property_get(name, buf);
    return len > 0 ? std::string(buf, size_t(len)) : std::string();
}
#elif defined(__linux__)
std::string ReadTrimmedFile(const char* path) {
    std::ifstream f(path);
    if (!f.is_open()) return {};
    std::string line;
    std::getline(f, line);
    while (!line.empty() &&
           (line.back() == '\n' || line.back() == '\r' || line.back() == '\0' || line.back() == ' ')) {
        line.pop_back();
    }
    return line;
}

std::string DetectLinuxDeviceModel() {
    std::string model = ReadTrimmedFile("/sys/firmware/devicetree/base/model");
    if (!model.empty()) return model;
    model = ReadTrimmedFile("/proc/device-tree/model");
    if (!model.empty()) return model;
    return ReadTrimmedFile("/sys/devices/virtual/dmi/id/product_name");
}

// Steam Frame exposes dual-eye modes in /sys/class/drm/*/modes prefixed with "2*",
// e.g. "2*2160x2160_120" -> returns 2160. Returns 0 if not found.
uint32_t ProbeSteamFrameDrmEyeWidth() {
    DIR* dir = ::opendir("/sys/class/drm");
    if (!dir) return 0;
    uint32_t max_eye_width = 0;
    while (struct dirent* ent = ::readdir(dir)) {
        if (ent->d_name[0] == '.') continue;
        std::string modes_path = std::string("/sys/class/drm/") + ent->d_name + "/modes";
        std::ifstream f(modes_path);
        if (!f.is_open()) continue;
        std::string line;
        while (std::getline(f, line)) {
            if (line.rfind("2*", 0) == 0) {
                const size_t x_pos = line.find('x', 2);
                if (x_pos != std::string::npos && x_pos > 2) {
                    try {
                        uint32_t w = static_cast<uint32_t>(std::stoul(line.substr(2, x_pos - 2)));
                        if (w >= 1024 && w <= 8192 && w > max_eye_width) {
                            max_eye_width = w;
                        }
                    } catch (...) {
                    }
                }
            }
        }
    }
    ::closedir(dir);
    return max_eye_width;
}
#endif

} // namespace

bool IsSteamFrameModelString(const std::string& model) {
    // Strip any trailing NUL bytes from device-tree strings before matching.
    const size_t nul = model.find('\0');
    const std::string trimmed = nul == std::string::npos ? model : model.substr(0, nul);
    if (ContainsCI(trimmed, "steam frame") ||
        ContainsCI(trimmed, "steamframe") ||
        ContainsCI(trimmed, "deckard")) {
        return true;
    }
    // Shipping Steam Frame firmware can report Qualcomm board + camera topology
    // (e.g. "SM8650 MP rev1 4slam 2et").
    if (ContainsCI(trimmed, "sm8650") &&
        ContainsCI(trimmed, "4slam") &&
        ContainsCI(trimmed, "2et")) {
        return true;
    }
    return false;
}

DeviceTraits DetectDeviceTraits(
    const std::string& manufacturer,
    const std::string& model,
    const std::string& device,
    const std::string& pico_model,
    const std::string& runtime_name,
    const std::string& system_name) {
    DeviceTraits t;
    t.manufacturer = manufacturer;
    t.model = model;
    t.device = device;
    t.pico_model = pico_model;
    t.runtime_name = runtime_name;
    t.system_name = system_name;

    const bool is_yvr = ContainsCI(manufacturer, "Play For Dream") ||
                        ContainsCI(model, "PFDM") ||
                        ContainsCI(runtime_name, "yvr") ||
                        ContainsCI(runtime_name, "pfd") ||
                        ContainsCI(runtime_name, "dream") ||
                        ContainsCI(system_name, "yvr") ||
                        ContainsCI(system_name, "pfd") ||
                        ContainsCI(system_name, "dream");
    if (is_yvr) {
        t.controller_family = "PlayForDreamMR";
        if (t.manufacturer.empty()) t.manufacturer = "Play For Dream";
        if (t.model.empty()) t.model = "Play For Dream MR";
        t.is_yvr_runtime = true;
        t.allow_fdm_foveation = false; // PFD MR displays are ±4° canted; Quest-compat FDM alters projection
        t.allow_space_warp = false;    // YVR XR Runtime hangs xrWaitFrame after XR_FB_space_warp submit
        t.swapchain_floor_w = 3840;
        t.swapchain_floor_h = 3552;
        t.interaction_profiles = {
            "/interaction_profiles/yvr/touch_controller",
            "/interaction_profiles/oculus/touch_controller",
            "/interaction_profiles/khr/simple_controller",
        };
        return t;
    }

    if (ContainsCI(manufacturer, "Oculus") || ContainsCI(manufacturer, "Meta") ||
        ContainsCI(runtime_name, "Oculus")) {
        if (t.manufacturer.empty()) t.manufacturer = "Meta";
        // Quest hand tracking generates a synthetic simple_controller when enabled, which can fight Touch bindings.
        t.bind_simple_controller = false;
        t.allow_fdm_foveation = true;
        t.interaction_profiles = {
            "/interaction_profiles/oculus/touch_controller",
        };
        if (device == "seacliff" || ContainsCI(model, "Quest Pro")) {
            t.controller_family = "QuestPro";
            t.swapchain_floor_w = 1800;
            t.swapchain_floor_h = 1920;
        } else if (device == "panther" || ContainsCI(model, "Quest 3S")) {
            t.controller_family = "Quest3S";
            t.swapchain_floor_w = 1832;
            t.swapchain_floor_h = 1920;
        } else if (device == "eureka" || ContainsCI(model, "Quest 3")) {
            t.controller_family = "Quest3";
            t.swapchain_floor_w = 2560;
            t.swapchain_floor_h = 2688;
        } else if (device == "hollywood" || ContainsCI(model, "Quest 2")) {
            t.controller_family = "Quest2";
            t.swapchain_floor_w = 1832;
            t.swapchain_floor_h = 1920;
        } else if (device == "monterey" || ContainsCI(model, "Quest")) {
            t.controller_family = "Quest1";
            t.swapchain_floor_w = 1440;
            t.swapchain_floor_h = 1600;
        } else {
            t.controller_family = "Quest3";
            t.swapchain_floor_w = 2560;
            t.swapchain_floor_h = 2688;
        }
        return t;
    }

    if (ContainsCI(manufacturer, "Pico") || ContainsCI(manufacturer, "ByteDance") ||
        ContainsCI(runtime_name, "Pico")) {
        if (t.manufacturer.empty()) t.manufacturer = "PICO";
        t.prefer_stage_space = true;
        t.allow_fdm_foveation = false;
        if (ContainsCI(pico_model, "Neo 3") || ContainsCI(model, "Neo 3")) {
            t.controller_family = "PicoNeo3";
            t.swapchain_floor_w = 1832;
            t.swapchain_floor_h = 1920;
            t.interaction_profiles = {
                "/interaction_profiles/bytedance/pico_neo3_controller",
                "/interaction_profiles/oculus/touch_controller",
                "/interaction_profiles/khr/simple_controller",
            };
        } else if (ContainsCI(pico_model, "Ultra") || ContainsCI(model, "Ultra")) {
            t.controller_family = "Pico4Ultra";
            t.swapchain_floor_w = 2160;
            t.swapchain_floor_h = 2160;
            t.interaction_profiles = {
                "/interaction_profiles/bytedance/pico4_controller",
                "/interaction_profiles/oculus/touch_controller",
                "/interaction_profiles/khr/simple_controller",
            };
        } else {
            t.controller_family = "Pico4";
            t.swapchain_floor_w = 2160;
            t.swapchain_floor_h = 2160;
            t.interaction_profiles = {
                "/interaction_profiles/bytedance/pico4_controller",
                "/interaction_profiles/bytedance/pico_neo3_controller",
                "/interaction_profiles/oculus/touch_controller",
                "/interaction_profiles/khr/simple_controller",
            };
        }
        return t;
    }

    if (ContainsCI(manufacturer, "HTC") || ContainsCI(runtime_name, "HTC") ||
        ContainsCI(model, "VIVE Focus") || ContainsCI(model, "VIVE XR")) {
        if (t.manufacturer.empty()) t.manufacturer = "HTC";
        t.controller_family = "ViveFocus";
        t.allow_fdm_foveation = false;
        t.swapchain_floor_w = ContainsCI(model, "XR Series") ? 1920 : 2448;
        t.swapchain_floor_h = ContainsCI(model, "XR Series") ? 1920 : 2448;
        t.interaction_profiles = {
            "/interaction_profiles/htc/vive_focus3_controller",
            "/interaction_profiles/oculus/touch_controller",
            "/interaction_profiles/khr/simple_controller",
        };
        return t;
    }

#if defined(__linux__) && !defined(__ANDROID__)
    const uint32_t drm_eye_width = ProbeSteamFrameDrmEyeWidth();
#else
    const uint32_t drm_eye_width = 0;
#endif

    const bool is_steam_frame = ContainsCI(manufacturer, "Valve") ||
                                ContainsCI(model, "Valve") ||
                                ContainsCI(model, "Lepton") ||
                                IsSteamFrameModelString(model) ||
                                ContainsCI(device, "lepton") ||
                                ContainsCI(device, "deckard") ||
                                ContainsCI(runtime_name, "lepton") ||
                                ContainsCI(runtime_name, "steam frame") ||
                                ContainsCI(runtime_name, "steamframe") ||
                                ContainsCI(system_name, "lepton") ||
                                ContainsCI(system_name, "steam frame") ||
                                ContainsCI(system_name, "steamframe") ||
                                ContainsCI(system_name, "deckard") ||
                                ContainsCI(system_name, "SteamVR/OpenXR : cv") ||
                                drm_eye_width > 0;
    if (is_steam_frame) {
        t.controller_family = "SteamFrame";
        if (t.manufacturer.empty()) t.manufacturer = "Valve";
        if (t.model.empty()) t.model = "Steam Frame";
        t.allow_fdm_foveation = false;
        t.allow_space_warp = false; // Disable XR_FB_space_warp until verified on Steam Frame
        t.allow_meta_eye_tracked_foveation = false;
        t.allow_focus_layer = false; // Composite focus inset into Layer 0; avoids SteamVR-Linux dual-projection flicker
        t.prefer_ext_eye_gaze = true;
        t.prefer_valve_frame_controller = true;
        t.swapchain_floor_w = 2160;
        t.swapchain_floor_h = 2160;
        if (drm_eye_width > 0) {
            t.native_panel_eye_width = drm_eye_width;
            t.swapchain_floor_w = drm_eye_width;
            t.swapchain_floor_h = drm_eye_width;
        }
        t.interaction_profiles = {
            "/interaction_profiles/oculus/touch_controller",
            "/interaction_profiles/khr/simple_controller",
        };
        return t;
    }

    t.controller_family = "Generic";
    t.allow_fdm_foveation = false;
    t.swapchain_floor_w = 2048;
    t.swapchain_floor_h = 2048;
    t.interaction_profiles = {
        "/interaction_profiles/oculus/touch_controller",
        "/interaction_profiles/khr/simple_controller",
    };
    return t;
}

DeviceTraits ReadLocalDeviceTraits(
    const std::string& runtime_name,
    const std::string& system_name) {
#ifdef __ANDROID__
    return DetectDeviceTraits(
        GetAndroidProp("ro.product.manufacturer"),
        GetAndroidProp("ro.product.model"),
        GetAndroidProp("ro.product.device"),
        GetAndroidProp("pxr.vendorhw.product.model"),
        runtime_name,
        system_name);
#elif defined(__linux__)
    return DetectDeviceTraits("", DetectLinuxDeviceModel(), "", "", runtime_name, system_name);
#else
    return DetectDeviceTraits("", "", "", "", runtime_name, system_name);
#endif
}

} // namespace pyrolinkvr
