#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace pyrolinkvr {

struct DeviceTraits {
    std::string manufacturer;
    std::string model;
    std::string device;
    std::string pico_model;
    std::string runtime_name;
    std::string system_name;
    std::string controller_family = "Generic";
    std::string active_interaction_profile;

    bool is_yvr_runtime = false;
    bool allow_fdm_foveation = true;
    bool allow_space_warp = true;
    bool allow_meta_eye_tracked_foveation = true;
    bool allow_focus_layer = true;
    bool prefer_ext_eye_gaze = false;
    bool prefer_valve_frame_controller = false;
    bool bind_simple_controller = true;
    bool prefer_stage_space = false;
    uint32_t swapchain_floor_w = 2560;
    uint32_t swapchain_floor_h = 2688;
    uint32_t native_panel_eye_width = 0;
    std::vector<int> drm_refresh_rates;
    std::vector<std::string> interaction_profiles;
};

bool IsSteamFrameModelString(const std::string& model);

DeviceTraits DetectDeviceTraits(
    const std::string& manufacturer,
    const std::string& model,
    const std::string& device,
    const std::string& pico_model,
    const std::string& runtime_name,
    const std::string& system_name);

DeviceTraits ReadLocalDeviceTraits(
    const std::string& runtime_name = "",
    const std::string& system_name = "");

} // namespace pyrolinkvr
