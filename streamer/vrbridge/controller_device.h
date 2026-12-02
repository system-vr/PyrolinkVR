#pragma once

#include "pose_channel.h"
#include "pose_state.h"
#include "vr_config.h"
#include "vr_log.h"
#include "vr_math.h"

#include <chrono>
#include <cmath>
#include <fstream>
#include <sstream>
#include <string>
#include <vector>

namespace pyrolinkvr::bridge {

inline bool pfd_driver_available() {
    static int cached = -1;
    if (cached >= 0) return cached != 0;
    cached = 0;
    const std::string path = openvrpaths_vrpath_file();
    if (path.empty()) return false;
    std::ifstream file(path);
    if (!file) return false;
    std::string text((std::istreambuf_iterator<char>(file)), std::istreambuf_iterator<char>());
    if (text.find("vrlink_pfd_mr") != std::string::npos) cached = 1;
    return cached != 0;
}

class Controller : public vr::ITrackedDeviceServerDriver {
public:
    Controller(bool right, PoseState* pose, const DeviceSpecs& specs)
        : right_(right), pose_(pose), specs_(specs) {}

    std::string choose_render_model(const char* side) {
        const auto& candidates = right_ ? specs_.right_render_candidates : specs_.left_render_candidates;
        for (const std::string& name : candidates) {
            char path[1024] = {};
            const uint32_t n = vr::VRResources()->GetResourceFullPath(name.c_str(), "rendermodels",
                                                                      path, sizeof(path));
            if (n == 0 || path[0] == '\0') {
                std::ostringstream text;
                text << "controller " << side << " candidate '" << name << "': resolver returned nothing";
                log(text.str());
                continue;
            }
            const std::string base(path);
            const auto slash = base.find_last_of("\\/");
            const std::string leaf = slash == std::string::npos ? base : base.substr(slash + 1);
            const std::string manifest = join_path(base, leaf + ".json");
            if (!file_exists(manifest)) {
                std::ostringstream text;
                text << "controller " << side << " candidate '" << name << "' -> " << base
                     << " but no manifest at " << manifest;
                log(text.str());
                continue;
            }
            std::ostringstream text;
            text << "controller " << side << " render model '" << name << "' resolves to " << manifest;
            log(text.str());
            return name;
        }
        log(std::string("controller ") + side + ": NO render model resolved; using fallback");
        return candidates.empty() ? "generic_controller" : candidates.back();
    }

    vr::EVRInitError Activate(uint32_t object_id) override {
        object_id_ = object_id;
        const vr::PropertyContainerHandle_t c = vr::VRProperties()->TrackedDeviceToPropertyContainer(object_id);
        const char* side = right_ ? "right" : "left";
        const std::string& model_num = right_ ? specs_.ctrl_model_right : specs_.ctrl_model_left;
        vr::VRProperties()->SetStringProperty(c, vr::Prop_ModelNumber_String, model_num.c_str());
        vr::VRProperties()->SetStringProperty(c, vr::Prop_SerialNumber_String,
                                              right_ ? "PLVR-CTRL-R" : "PLVR-CTRL-L");
        vr::VRProperties()->SetStringProperty(c, vr::Prop_TrackingSystemName_String, specs_.tracking_system.c_str());
        vr::VRProperties()->SetStringProperty(c, vr::Prop_ManufacturerName_String, specs_.ctrl_manufacturer.c_str());

        const std::string model = choose_render_model(side);
        vr::VRProperties()->SetStringProperty(c, vr::Prop_RenderModelName_String, model.c_str());
        {
            char path[1024] = {};
            if (vr::VRResources()->GetResourceFullPath(model.c_str(), "rendermodels", path, sizeof(path)) != 0 &&
                path[0] != '\0') {
                const std::string base(path);
                const auto slash = base.find_last_of("\\/");
                const std::string leaf = slash == std::string::npos ? base : base.substr(slash + 1);
                grip_transform_ = load_grip_transform(join_path(base, leaf + ".json"));
            }
            std::ostringstream text;
            if (grip_transform_.valid) {
                text << "controller " << side << " grip transform from manifest: origin("
                     << grip_transform_.origin[0] << "," << grip_transform_.origin[1] << ","
                     << grip_transform_.origin[2] << ") pitch " << grip_transform_.pitch_deg << " deg";
            } else {
                text << "controller " << side << ": no openxr_grip in the manifest; grip pose used as-is";
            }
            log(text.str());
        }

        vr::VRProperties()->SetStringProperty(c, vr::Prop_ControllerType_String, specs_.controller_type.c_str());
        vr::VRProperties()->SetStringProperty(c, vr::Prop_InputProfilePath_String, specs_.input_profile.c_str());
        const std::string reg_type = specs_.registered_prefix + (right_ ? "Right" : "Left");
        vr::VRProperties()->SetStringProperty(c, vr::Prop_RegisteredDeviceType_String, reg_type.c_str());
        vr::VRProperties()->SetBoolProperty(c, vr::Prop_WillDriftInYaw_Bool, false);
        vr::VRProperties()->SetBoolProperty(c, vr::Prop_DeviceProvidesBatteryStatus_Bool, false);
        const IconSet& ctrl_icons = right_ ? specs_.ctrl_right_icons : specs_.ctrl_left_icons;
        if (!ctrl_icons.empty()) {
            apply_icon_set_properties(c, ctrl_icons, /*is_controller=*/true, right_);
            log(std::string("controller ") + side + " icons applied (" +
                std::to_string(ctrl_icons.count()) + " states, ready='" + ctrl_icons.ready + "')");
        }
        vr::VRProperties()->SetInt32Property(c, vr::Prop_ControllerRoleHint_Int32,
                                             right_ ? vr::TrackedControllerRole_RightHand
                                                    : vr::TrackedControllerRole_LeftHand);
        vr::VRProperties()->SetUint64Property(c, vr::Prop_CurrentUniverseId_Uint64, kUniverseId);

        auto boolean = [&](const char* path, vr::VRInputComponentHandle_t& handle) {
            vr::VRDriverInput()->CreateBooleanComponent(c, path, &handle);
        };
        auto scalar = [&](const char* path, vr::VRInputComponentHandle_t& handle) {
            vr::VRDriverInput()->CreateScalarComponent(c, path, &handle, vr::VRScalarType_Absolute,
                                                       vr::VRScalarUnits_NormalizedOneSided);
        };
        auto axis = [&](const char* path, vr::VRInputComponentHandle_t& handle) {
            vr::VRDriverInput()->CreateScalarComponent(c, path, &handle, vr::VRScalarType_Absolute,
                                                       vr::VRScalarUnits_NormalizedTwoSided);
        };

        const char* stick = "/input/joystick";
        if (!right_) {
            boolean("/input/system/click", system_);
            boolean("/input/system/touch", system_touch_);
        }
        boolean("/input/application_menu/click", menu_);
        boolean("/input/grip/click", grip_click_);
        boolean("/input/grip/touch", grip_touch_);
        boolean("/input/trigger/click", trigger_click_);
        boolean("/input/trigger/touch", trigger_touch_);
        boolean((std::string(stick) + "/click").c_str(), stick_click_);
        boolean((std::string(stick) + "/touch").c_str(), stick_touch_);
        boolean(right_ ? "/input/a/click" : "/input/x/click", primary_);
        boolean(right_ ? "/input/a/touch" : "/input/x/touch", primary_touch_);
        boolean(right_ ? "/input/b/click" : "/input/y/click", secondary_);
        boolean(right_ ? "/input/b/touch" : "/input/y/touch", secondary_touch_);
        scalar("/input/trigger/value", trigger_);
        scalar("/input/grip/value", grip_);
        axis((std::string(stick) + "/x").c_str(), stick_x_);
        axis((std::string(stick) + "/y").c_str(), stick_y_);
        vr::VRDriverInput()->CreateHapticComponent(c, "/output/haptic", &haptic_);

        std::ostringstream text;
        text << "controller " << side << " activated, render_model=" << model
             << ", profile=" << specs_.controller_type
             << ", model_number='" << model_num << "'"
             << ", haptic=" << (haptic_ != vr::k_ulInvalidInputComponentHandle ? "created" : "FAILED");
        log(text.str());
        return vr::VRInitError_None;
    }

    void Deactivate() override { object_id_ = vr::k_unTrackedDeviceIndexInvalid; }
    void EnterStandby() override {}
    void DebugRequest(const char*, char* response, uint32_t size) override {
        if (size > 0) response[0] = 0;
    }
    void* GetComponent(const char*) override { return nullptr; }

    bool hold_last_pose() {
        const auto now = std::chrono::steady_clock::now();
        const ControllerState& s = right_ ? pose_->right : pose_->left;
        if (s.active) {
            last_active_ = now;
            had_pose_ = true;
            return false;
        }
        if (!had_pose_) return false;
        return now - last_active_ < std::chrono::milliseconds(250);
    }

    vr::DriverPose_t GetPose() override {
        vr::DriverPose_t p = {};
        const ControllerState& s = right_ ? pose_->right : pose_->left;
        p.deviceIsConnected = true;
        const bool tracked = s.active || hold_last_pose();
        p.poseIsValid = tracked;
        p.result = tracked ? vr::TrackingResult_Running_OK : vr::TrackingResult_Uninitialized;
        p.qWorldFromDriverRotation.w = 1;
        p.qDriverFromHeadRotation.w = 1;
        double device_pos[3];
        vr::HmdQuaternion_t device_rot{};
        grip_to_device(s, grip_transform_, device_pos, device_rot);
        p.qRotation = device_rot;
        for (int i = 0; i < 3; ++i) {
            p.vecPosition[i] = device_pos[i];
            p.vecVelocity[i] = s.linear_velocity[i];
            p.vecAngularVelocity[i] = s.angular_velocity[i];
        }
        return p;
    }

    void UpdateInput() {
        if (object_id_ == vr::k_unTrackedDeviceIndexInvalid) return;
        const ControllerState& s = right_ ? pose_->right : pose_->left;
        if (!s.active) return;
        auto set_bool = [&](vr::VRInputComponentHandle_t h, bool v) {
            if (h != vr::k_ulInvalidInputComponentHandle) vr::VRDriverInput()->UpdateBooleanComponent(h, v, 0.0);
        };
        auto set_scalar = [&](vr::VRInputComponentHandle_t h, float v) {
            if (h != vr::k_ulInvalidInputComponentHandle) vr::VRDriverInput()->UpdateScalarComponent(h, v, 0.0);
        };
        const bool menu = (s.buttons & pyrolinkvr::kBtnMenuClick) != 0;
        const bool system = (s.buttons & pyrolinkvr::kBtnSystemClick) != 0;
        const bool secondary = (s.buttons & pyrolinkvr::kBtnSecondaryClick) != 0;
        const bool system_press = !right_ && (system || menu || (s.grip > 0.5f && secondary));
        set_bool(system_, system_press);
        set_bool(system_touch_, system_press);
        set_bool(menu_, menu);
        set_bool(grip_click_, s.grip > 0.5f);
        set_bool(grip_touch_, s.grip > 0.05f);
        set_bool(trigger_click_, (s.buttons & pyrolinkvr::kBtnTriggerClick) != 0 || s.trigger > 0.9f);
        set_bool(trigger_touch_, (s.buttons & pyrolinkvr::kBtnTriggerTouch) != 0 || s.trigger > 0.05f);
        set_bool(stick_click_, (s.buttons & pyrolinkvr::kBtnThumbstickClick) != 0);
        const bool stick_moved = std::fabs(s.thumbstick_x) > 0.1f || std::fabs(s.thumbstick_y) > 0.1f;
        set_bool(stick_touch_, (s.buttons & pyrolinkvr::kBtnThumbstickTouch) != 0 || stick_moved);
        const bool pri = (s.buttons & pyrolinkvr::kBtnPrimaryClick) != 0;
        const bool sec = (s.buttons & pyrolinkvr::kBtnSecondaryClick) != 0;
        set_bool(primary_, pri);
        set_bool(primary_touch_, pri);
        set_bool(secondary_, sec);
        set_bool(secondary_touch_, sec);
        set_scalar(trigger_, s.trigger);
        set_scalar(grip_, s.grip);
        set_scalar(stick_x_, s.thumbstick_x);
        set_scalar(stick_y_, s.thumbstick_y);

        const uint32_t signature = s.buttons | (s.trigger > 0.5f ? 0x80000000u : 0)
                                 | (s.active ? 0x40000000u : 0)
                                 | (stick_moved ? 0x20000000u : 0);
        if (signature != last_logged_signature_) {
            last_logged_signature_ = signature;
            std::ostringstream text;
            text << "controller " << (right_ ? "right" : "left") << " buttons 0x" << std::hex << s.buttons
                 << std::dec << " trigger " << s.trigger << " grip " << s.grip
                 << " stick(" << s.thumbstick_x << "," << s.thumbstick_y << ") active " << s.active;
            log(text.str());
        }
    }

    void set_battery(uint8_t percent, bool charging) {
        if (object_id_ == vr::k_unTrackedDeviceIndexInvalid) return;
        if (percent > 100) {
            clear_battery();
            return;
        }
        const bool first_valid = !battery_enabled_;
        const bool pct_changed = first_valid || (percent != last_battery_pct_);
        const bool chg_changed = first_valid || (charging != last_battery_charging_);
        if (!pct_changed && !chg_changed) return;

        const vr::PropertyContainerHandle_t c = vr::VRProperties()->TrackedDeviceToPropertyContainer(object_id_);
        auto fire = [&](vr::ETrackedDeviceProperty prop) {
            vr::VREvent_Data_t data{};
            data.property.container = c;
            data.property.prop = prop;
            vr::VRServerDriverHost()->VendorSpecificEvent(object_id_, vr::VREvent_PropertyChanged, data, 0.0);
        };
        if (first_valid) {
            vr::VRProperties()->SetBoolProperty(c, vr::Prop_DeviceProvidesBatteryStatus_Bool, true);
            battery_enabled_ = true;
            fire(vr::Prop_DeviceProvidesBatteryStatus_Bool);
        }
        if (pct_changed) {
            vr::VRProperties()->SetFloatProperty(c, vr::Prop_DeviceBatteryPercentage_Float, float(percent) / 100.0f);
            last_battery_pct_ = percent;
            fire(vr::Prop_DeviceBatteryPercentage_Float);
        }
        if (chg_changed) {
            vr::VRProperties()->SetBoolProperty(c, vr::Prop_DeviceIsCharging_Bool, charging);
            last_battery_charging_ = charging;
            fire(vr::Prop_DeviceIsCharging_Bool);
        }
    }

    void clear_battery() {
        if (object_id_ == vr::k_unTrackedDeviceIndexInvalid || !battery_enabled_) return;
        const vr::PropertyContainerHandle_t c = vr::VRProperties()->TrackedDeviceToPropertyContainer(object_id_);
        vr::VRProperties()->EraseProperty(c, vr::Prop_DeviceBatteryPercentage_Float);
        vr::VRProperties()->SetBoolProperty(c, vr::Prop_DeviceProvidesBatteryStatus_Bool, false);
        vr::VREvent_Data_t data{};
        data.property.container = c;
        data.property.prop = vr::Prop_DeviceProvidesBatteryStatus_Bool;
        vr::VRServerDriverHost()->VendorSpecificEvent(object_id_, vr::VREvent_PropertyChanged, data, 0.0);
        battery_enabled_ = false;
        last_battery_pct_ = 255;
        last_battery_charging_ = false;
    }

    uint32_t object_id() const { return object_id_; }
    vr::VRInputComponentHandle_t haptic_handle() const { return haptic_; }
    bool is_right() const { return right_; }

private:
    bool right_;
    PoseState* pose_;
    DeviceSpecs specs_;
    uint32_t object_id_ = vr::k_unTrackedDeviceIndexInvalid;
    vr::VRInputComponentHandle_t system_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t system_touch_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t menu_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t grip_click_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t grip_touch_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t trigger_click_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t trigger_touch_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t stick_click_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t stick_touch_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t primary_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t primary_touch_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t secondary_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t secondary_touch_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t trigger_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t grip_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t stick_x_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t stick_y_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t haptic_ = vr::k_ulInvalidInputComponentHandle;
    uint32_t last_logged_signature_ = 0xFFFFFFFFu;
    GripTransform grip_transform_;
    std::chrono::steady_clock::time_point last_active_{};
    bool had_pose_ = false;
    bool battery_enabled_ = false;
    uint8_t last_battery_pct_ = 255;
    bool last_battery_charging_ = false;
};

} // namespace pyrolinkvr::bridge
