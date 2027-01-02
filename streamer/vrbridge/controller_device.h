#pragma once

#include "hand_tracking_channel.h"
#include "lighthouse_finger_overlay.h"
#include "openvr_hand_skeleton_ref.h"
#include "pose_channel.h"
#include "pose_state.h"
#include "vr_config.h"
#include "vr_log.h"
#include "vr_math.h"
#include "vr_platform.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstring>
#include <fstream>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>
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

class Controller final : public vr::ITrackedDeviceServerDriver {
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
        // Register our own property container BEFORE creating any input components so
        // LighthouseFingerOverlay's IVRDriverInput hooks can never mistake PLVR-CTRL-L/R
        // for external Lighthouse controllers.
        LighthouseFingerOverlay::Instance().RegisterOwnContainer(c);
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
        // Priority 0 beats optical HandTrackerDevice (-1) whenever physical controllers are active.
        // In Lighthouse + Camera Fingers mode (3), SetLighthouseSuppressed(true) drops this to -2.
        vr::VRProperties()->SetInt32Property(
            c, vr::Prop_ControllerHandSelectionPriority_Int32, lighthouse_suppressed_ ? -2 : 0);
        vr::VRProperties()->SetUint64Property(
            c, vr::Prop_CurrentUniverseId_Uint64, ComputeHeadsetUniverseId(specs_.hmd_model_number));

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
        boolean("/input/system/click", system_);
        boolean("/input/system/touch", system_touch_);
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
        boolean("/input/thumbrest/touch", thumbrest_touch_);
        scalar("/input/trigger/value", trigger_);
        scalar("/input/grip/value", grip_);
        axis((std::string(stick) + "/x").c_str(), stick_x_);
        axis((std::string(stick) + "/y").c_str(), stick_y_);
        vr::VRDriverInput()->CreateHapticComponent(c, "/output/haptic", &haptic_);
        LighthouseFingerOverlay::Instance().RegisterOwnHapticHandle(haptic_);

        // Only register a custom SteamVR skeletal component when Hand Tracking is explicitly enabled.
        // When Off, leaving skeleton_ invalid lets SteamVR use its native calibrated oculus_touch
        // skeleton with zero impact on games like Half-Life: Alyx.
        skeleton_ = vr::k_ulInvalidInputComponentHandle;
        if (is_hand_tracking_enabled_at_startup()) {
            std::array<vr::VRBoneTransform_t, 31> grip_limit{};
            build_curled_skeleton(grip_limit, right_, /*thumb_curl=*/0.55f, /*index_curl=*/0.85f, /*grip_curl=*/1.0f);
            sanitize_skeleton_bones(grip_limit);

            const vr::EVRInputError skel_err = vr::VRDriverInput()->CreateSkeletonComponent(
                c,
                right_ ? "/input/skeleton/right" : "/input/skeleton/left",
                right_ ? "/skeleton/hand/right" : "/skeleton/hand/left",
                "/pose/raw",
                vr::VRSkeletalTracking_Partial,
                grip_limit.data(),
                static_cast<uint32_t>(grip_limit.size()),
                &skeleton_);
            if (skel_err == vr::VRInputError_None && skeleton_ != vr::k_ulInvalidInputComponentHandle) {
                // Stage initial distinct WithController / WithoutController poses for the first
                // Driver::RunFrame() tick rather than calling UpdateSkeletonComponent inside Activate().
                std::array<vr::VRBoneTransform_t, 31> init_with{};
                std::array<vr::VRBoneTransform_t, 31> init_without{};
                build_curled_skeleton(init_with,    right_, 0.15f, 0.12f, 0.25f);
                build_curled_skeleton(init_without, right_, 0.00f, 0.00f, 0.00f);
                sanitize_skeleton_bones(init_with);
                sanitize_skeleton_bones(init_without);
                {
                    std::lock_guard<std::mutex> lock(skeleton_mu_);
                    pending_skeleton_with_ctrl_ = init_with;
                    pending_skeleton_without_ctrl_ = init_without;
                }
                skeleton_dirty_.store(true, std::memory_order_release);
            } else {
                std::ostringstream err_text;
                err_text << "controller " << side << " CreateSkeletonComponent failed: err="
                         << static_cast<int>(skel_err);
                log(err_text.str());
                skeleton_ = vr::k_ulInvalidInputComponentHandle;
            }
        }

        std::ostringstream text;
        text << "controller " << side << " activated, render_model=" << model
             << ", profile=" << specs_.controller_type
             << ", model_number='" << model_num << "'"
             << ", haptic=" << (haptic_ != vr::k_ulInvalidInputComponentHandle ? "created" : "FAILED")
             << ", skeleton=" << (skeleton_ != vr::k_ulInvalidInputComponentHandle ? "created" : "disabled(native)");
        log(text.str());
        return vr::VRInitError_None;
    }

    void Deactivate() override {
        object_id_ = vr::k_unTrackedDeviceIndexInvalid;
        skeleton_ = vr::k_ulInvalidInputComponentHandle;
        skeleton_dirty_.store(false, std::memory_order_relaxed);
        logged_first_skeleton_flush_ = false;
    }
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

    void SetLighthouseSuppressed(bool suppressed) {
        if (lighthouse_suppressed_ == suppressed) return;
        lighthouse_suppressed_ = suppressed;
        log(std::string("controller ") + (right_ ? "R" : "L") +
            (suppressed ? " suppressed (external Lighthouse controller detected)" : " unsuppressed"));
        if (object_id_ != vr::k_unTrackedDeviceIndexInvalid) {
            const vr::PropertyContainerHandle_t c =
                vr::VRProperties()->TrackedDeviceToPropertyContainer(object_id_);
            if (c != vr::k_ulInvalidPropertyContainer) {
                vr::VRProperties()->SetInt32Property(
                    c,
                    vr::Prop_ControllerHandSelectionPriority_Int32,
                    suppressed ? -2 : 0);
            }
            if (suppressed) {
                vr::DriverPose_t off_pose{};
                off_pose.poseIsValid = false;
                off_pose.result = vr::TrackingResult_Uninitialized;
                off_pose.deviceIsConnected = false;
                off_pose.qWorldFromDriverRotation.w = 1.0;
                off_pose.qDriverFromHeadRotation.w = 1.0;
                off_pose.qRotation.w = 1.0;
                vr::VRServerDriverHost()->TrackedDevicePoseUpdated(
                    object_id_, off_pose, sizeof(vr::DriverPose_t));
            }
        }
    }

    vr::DriverPose_t GetPose() override {
        vr::DriverPose_t p = {};
        const ControllerState& s = right_ ? pose_->right : pose_->left;
        p.qWorldFromDriverRotation.w = 1;
        p.qDriverFromHeadRotation.w = 1;

        if (lighthouse_suppressed_) {
            p.deviceIsConnected = false;
            p.poseIsValid = false;
            p.result = vr::TrackingResult_Uninitialized;
            p.qRotation.w = 1;
            return p;
        }

        // When bare-hand optical tracking has taken over this side (and no controller input is
        // pressed), disconnect the physical controller device so SteamVR immediately yields
        // hand assignment to PLVR-HAND-L/R (priority -1).
        const bool ctrl_touched = s.active && (s.buttons != 0 || s.trigger > 0.05f || s.grip > 0.05f);
        if (!pose_->hmd_connected.load(std::memory_order_acquire) ||
            (!ctrl_touched && pose_->bare_hand_active[right_ ? 1 : 0].load(std::memory_order_acquire))) {
            p.deviceIsConnected = false;
            p.poseIsValid = false;
            p.result = vr::TrackingResult_Uninitialized;
            p.qRotation.w = 1;
            return p;
        }

        p.deviceIsConnected = true;

        if (s.active || hold_last_pose()) {
            p.poseIsValid = true;
            p.result = vr::TrackingResult_Running_OK;
            double device_pos[3];
            vr::HmdQuaternion_t device_rot{};
            grip_to_device(s, grip_transform_, device_pos, device_rot);
            p.qRotation = device_rot;
            for (int i = 0; i < 3; ++i) {
                p.vecPosition[i] = device_pos[i];
                p.vecVelocity[i] = s.linear_velocity[i];
                p.vecAngularVelocity[i] = s.angular_velocity[i];
            }
            last_dev_q_ = {
                static_cast<float>(device_rot.w),
                static_cast<float>(device_rot.x),
                static_cast<float>(device_rot.y),
                static_cast<float>(device_rot.z),
            };
            last_dev_p_ = {
                static_cast<float>(device_pos[0]),
                static_cast<float>(device_pos[1]),
                static_cast<float>(device_pos[2]),
            };
            has_last_dev_pose_ = true;
            return p;
        }

        // Auto bare-hand takeover: only when custom skeleton is active at startup, controller is
        // put down (!s.active), and HandsAndControllers mode has a fresh active palm joint.
        if (skeleton_ != vr::k_ulInvalidInputComponentHandle) {
            pyrolinkvr::HandTrackingPacket hand_pkt{};
            uint32_t hand_enabled = 0;
            uint32_t hand_mode = 0;
            if (read_hand_shm(hand_pkt, hand_enabled, hand_mode) &&
                hand_enabled != 0 &&
                hand_mode == static_cast<uint32_t>(pyrolinkvr::HandTrackingMode::HandsAndControllers)) {
                const pyrolinkvr::PackedHandState& hs = right_ ? hand_pkt.right : hand_pkt.left;
                const auto& palm = hs.joints[0]; // XR_HAND_JOINT_PALM_EXT
                if ((hs.flags & pyrolinkvr::kHandFlagActive) != 0 &&
                    (palm.flags & pyrolinkvr::kJointPositionValid) != 0 &&
                    (palm.flags & pyrolinkvr::kJointOrientationValid) != 0) {
                    const Quat palm_q = unpack_joint_q(palm);
                    const Vec3 palm_p = {palm.px, palm.py, palm.pz};
                    constexpr float kQuarterPi = 0.78539816339f;
                    constexpr float kHalfPi    = 1.57079632679f;
                    const float sign = right_ ? 1.0f : -1.0f;

                    const Quat device_in_palm_q = q_mul(
                        q_axis_angle(0.0f, 1.0f, 0.0f, -sign * kQuarterPi),
                        q_axis_angle(0.0f, 0.0f, 1.0f, -sign * kHalfPi));
                    const Vec3 device_in_palm_p = {sign * 0.04f, -0.02f, -0.13f};

                    const Quat dev_q = q_mul(palm_q, device_in_palm_q);
                    const Vec3 offset_world = q_rot(palm_q, device_in_palm_p);
                    const Vec3 dev_p = {
                        palm_p.x + offset_world.x,
                        palm_p.y + offset_world.y,
                        palm_p.z + offset_world.z,
                    };

                    last_dev_q_ = dev_q;
                    last_dev_p_ = dev_p;
                    has_last_dev_pose_ = true;

                    p.poseIsValid = true;
                    p.result = vr::TrackingResult_Running_OK;
                    p.qRotation = {dev_q.w, dev_q.x, dev_q.y, dev_q.z};
                    p.vecPosition[0] = static_cast<double>(dev_p.x);
                    p.vecPosition[1] = static_cast<double>(dev_p.y);
                    p.vecPosition[2] = static_cast<double>(dev_p.z);
                    return p;
                }
            }
        }

        p.poseIsValid = false;
        p.result = vr::TrackingResult_Uninitialized;
        double device_pos[3];
        vr::HmdQuaternion_t device_rot{};
        grip_to_device(s, grip_transform_, device_pos, device_rot);
        p.qRotation = device_rot;
        for (int i = 0; i < 3; ++i) {
            p.vecPosition[i] = device_pos[i];
        }
        return p;
    }

    void UpdateInput() {
        if (object_id_ == vr::k_unTrackedDeviceIndexInvalid) return;
        if (lighthouse_suppressed_) return;
        const ControllerState& s = right_ ? pose_->right : pose_->left;
        auto set_bool = [&](vr::VRInputComponentHandle_t h, bool v) {
            if (h != vr::k_ulInvalidInputComponentHandle) vr::VRDriverInput()->UpdateBooleanComponent(h, v, 0.0);
        };
        auto set_scalar = [&](vr::VRInputComponentHandle_t h, float v) {
            if (h != vr::k_ulInvalidInputComponentHandle) vr::VRDriverInput()->UpdateScalarComponent(h, v, 0.0);
        };

        // Only update skeletal input when a custom skeleton component was registered at Activate().
        float bare_hand_pinch = -1.0f;
        if (skeleton_ != vr::k_ulInvalidInputComponentHandle) {
            update_skeleton(now_us(), s, bare_hand_pinch);
        }

        if (!s.active) {
            // When bare hands are active in Auto mode, map thumb-index pinch to trigger so
            // users can interact with SteamVR Dashboard / menus without picking up controllers.
            if (bare_hand_pinch >= 0.0f) {
                set_scalar(trigger_, bare_hand_pinch);
                set_bool(trigger_touch_, bare_hand_pinch > 0.15f);
                set_bool(trigger_click_, bare_hand_pinch > 0.85f);
            }
            return;
        }
        const bool menu = (s.buttons & pyrolinkvr::kBtnMenuClick) != 0;
        const bool system = (s.buttons & pyrolinkvr::kBtnSystemClick) != 0;
        const bool secondary = (s.buttons & pyrolinkvr::kBtnSecondaryClick) != 0;
        // Keep Grip+Y dashboard shortcut left-hand only so right Grip+B stays free for games,
        // while mapping right-hand Menu/System (e.g. Steam Frame right menu) to /input/system.
        const bool system_press = right_
            ? (system || menu)
            : (system || menu || (s.grip > 0.5f && secondary));
        set_bool(system_, system_press);
        set_bool(system_touch_, system_press);
        set_bool(menu_, menu);
        set_bool(grip_click_, s.grip > 0.5f);
        set_bool(grip_touch_, (s.buttons & pyrolinkvr::kBtnGripTouch) != 0 || s.grip > 0.05f);
        set_bool(trigger_click_, (s.buttons & pyrolinkvr::kBtnTriggerClick) != 0 || s.trigger > 0.9f);
        set_bool(trigger_touch_, (s.buttons & pyrolinkvr::kBtnTriggerTouch) != 0 || s.trigger > 0.05f);
        set_bool(stick_click_, (s.buttons & pyrolinkvr::kBtnThumbstickClick) != 0);
        const bool stick_moved = std::fabs(s.thumbstick_x) > 0.1f || std::fabs(s.thumbstick_y) > 0.1f;
        set_bool(stick_touch_, (s.buttons & pyrolinkvr::kBtnThumbstickTouch) != 0 || stick_moved);
        const bool pri = (s.buttons & pyrolinkvr::kBtnPrimaryClick) != 0;
        const bool sec = (s.buttons & pyrolinkvr::kBtnSecondaryClick) != 0;
        set_bool(primary_, pri);
        set_bool(primary_touch_, pri || (s.buttons & pyrolinkvr::kBtnPrimaryTouch) != 0);
        set_bool(secondary_, sec);
        set_bool(secondary_touch_, sec || (s.buttons & pyrolinkvr::kBtnSecondaryTouch) != 0);
        set_bool(thumbrest_touch_, (s.buttons & pyrolinkvr::kBtnThumbrestTouch) != 0);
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

    // Must only be called on SteamVR's RunFrame() main thread.
    void FlushPendingSkeleton() {
        if (skeleton_ == vr::k_ulInvalidInputComponentHandle) return;
        if (!skeleton_dirty_.exchange(false, std::memory_order_acq_rel)) return;

        std::array<vr::VRBoneTransform_t, 31> local_with{};
        std::array<vr::VRBoneTransform_t, 31> local_without{};
        {
            std::lock_guard<std::mutex> lock(skeleton_mu_);
            local_with = pending_skeleton_with_ctrl_;
            local_without = pending_skeleton_without_ctrl_;
        }

        sanitize_skeleton_bones(local_with);
        sanitize_skeleton_bones(local_without);

        const vr::EVRInputError err_with = vr::VRDriverInput()->UpdateSkeletonComponent(
            skeleton_, vr::VRSkeletalMotionRange_WithController,
            local_with.data(), static_cast<uint32_t>(local_with.size()));
        const vr::EVRInputError err_without = vr::VRDriverInput()->UpdateSkeletonComponent(
            skeleton_, vr::VRSkeletalMotionRange_WithoutController,
            local_without.data(), static_cast<uint32_t>(local_without.size()));
        if (!logged_first_skeleton_flush_) {
            logged_first_skeleton_flush_ = true;
            std::ostringstream text;
            text << "controller " << (right_ ? "right" : "left")
                 << " first skeleton flush: with_ctrl_err=" << static_cast<int>(err_with)
                 << " without_ctrl_err=" << static_cast<int>(err_without);
            log(text.str());
        }
    }

private:
    bool right_;
    PoseState* pose_;
    DeviceSpecs specs_;
    uint32_t object_id_ = vr::k_unTrackedDeviceIndexInvalid;
    bool lighthouse_suppressed_ = false;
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
    vr::VRInputComponentHandle_t thumbrest_touch_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t trigger_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t grip_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t stick_x_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t stick_y_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t haptic_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t skeleton_ = vr::k_ulInvalidInputComponentHandle;
    std::array<vr::VRBoneTransform_t, 31> skeleton_bones_{};
    SharedMemoryRegion hand_shm_;
    const pyrolinkvr::HandTrackingSharedMemory* hand_view_ = nullptr;
    uint64_t last_hand_open_ms_ = 0;
    uint32_t last_logged_signature_ = 0xFFFFFFFFu;
    GripTransform grip_transform_;
    std::chrono::steady_clock::time_point last_active_{};
    bool had_pose_ = false;
    bool battery_enabled_ = false;
    uint8_t last_battery_pct_ = 255;
    bool last_battery_charging_ = false;

    struct Quat { float w, x, y, z; };
    struct Vec3 { float x, y, z; };

    uint64_t last_skeleton_update_us_ = 0;
    uint32_t last_hand_packet_seq_ = 0;
    uint32_t last_skel_input_sig_ = 0xFFFFFFFFu;
    float curl_thumb_ = 0.0f;
    float curl_index_ = 0.0f;
    float curl_grip_ = 0.0f;
    Quat last_dev_q_{1.0f, 0.0f, 0.0f, 0.0f};
    Vec3 last_dev_p_{0.0f, 0.0f, 0.0f};
    bool has_last_dev_pose_ = false;
    std::mutex skeleton_mu_;
    std::array<vr::VRBoneTransform_t, 31> pending_skeleton_with_ctrl_{};
    std::array<vr::VRBoneTransform_t, 31> pending_skeleton_without_ctrl_{};
    std::atomic<bool> skeleton_dirty_{false};
    bool logged_first_skeleton_flush_ = false;

    static constexpr int kSteamVrParentBone[31] = {
        -1, 0,
        1, 2, 3, 4,       // thumb (2..5)
        1, 6, 7, 8, 9,    // index (6..10)
        1, 11, 12, 13, 14,// middle (11..15)
        1, 16, 17, 18, 19,// ring (16..20)
        1, 21, 22, 23, 24,// pinky (21..25)
        0, 0, 0, 0, 0,    // aux tips (26..30) are root-relative
    };

    static Quat q_mul(Quat a, Quat b) {
        return {
            a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z,
            a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
            a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
        };
    }

    static Quat q_conj(Quat q) { return {q.w, -q.x, -q.y, -q.z}; }

    static Quat q_norm(Quat q) {
        const float n = std::sqrt(q.w * q.w + q.x * q.x + q.y * q.y + q.z * q.z);
        return n > 1e-6f ? Quat{q.w / n, q.x / n, q.y / n, q.z / n} : Quat{1.0f, 0.0f, 0.0f, 0.0f};
    }

    static Vec3 q_rot(Quat q, Vec3 v) {
        const Quat p{0.0f, v.x, v.y, v.z};
        const Quat r = q_mul(q_mul(q, p), q_conj(q));
        return {r.x, r.y, r.z};
    }

    static Quat q_axis_angle(float ax, float ay, float az, float radians) {
        const float h = radians * 0.5f;
        const float s = std::sin(h);
        return {std::cos(h), ax * s, ay * s, az * s};
    }

    static bool is_finite_f(float v) { return std::isfinite(v); }

    static void sanitize_skeleton_bones(std::array<vr::VRBoneTransform_t, 31>& bones) {
        for (auto& b : bones) {
            for (int k = 0; k < 3; ++k) {
                if (!is_finite_f(b.position.v[k])) {
                    b.position.v[k] = 0.0f;
                }
            }
            b.position.v[3] = 1.0f;

            const float w = b.orientation.w;
            const float x = b.orientation.x;
            const float y = b.orientation.y;
            const float z = b.orientation.z;
            if (!is_finite_f(w) || !is_finite_f(x) || !is_finite_f(y) || !is_finite_f(z)) {
                b.orientation = {1.0f, 0.0f, 0.0f, 0.0f};
                continue;
            }
            const float len2 = w * w + x * x + y * y + z * z;
            if (len2 < 1e-10f) {
                b.orientation = {1.0f, 0.0f, 0.0f, 0.0f};
            } else {
                const float inv = 1.0f / std::sqrt(len2);
                b.orientation = {w * inv, x * inv, y * inv, z * inv};
            }
        }
    }

    static Quat unpack_joint_q(const pyrolinkvr::PackedHandJoint& pj) {
        float x = static_cast<float>(pj.qx) / 32767.0f;
        float y = static_cast<float>(pj.qy) / 32767.0f;
        float z = static_cast<float>(pj.qz) / 32767.0f;
        float w = static_cast<float>(pj.qw) / 32767.0f;
        const float n = std::sqrt(x * x + y * y + z * z + w * w);
        if (n > 1e-5f) { x /= n; y /= n; z /= n; w /= n; }
        else { x = 0.0f; y = 0.0f; z = 0.0f; w = 1.0f; }
        return {w, x, y, z};
    }

    static vr::VRBoneTransform_t to_openvr_finger_bone(Quat q_rel, Vec3 p_rel, bool is_right) {
        vr::VRBoneTransform_t b{};
        if (is_right) {
            b.orientation = {q_rel.w, q_rel.z, q_rel.y, -q_rel.x};
            b.position    = {p_rel.z, p_rel.y, -p_rel.x, 1.0f};
        } else {
            b.orientation = {q_rel.w, -q_rel.z, -q_rel.y, -q_rel.x};
            b.position    = {-p_rel.z, -p_rel.y, -p_rel.x, 1.0f};
        }
        return b;
    }

    // Exact inverse of the per-hand OpenXR -> OpenVR finger basis transform used in
    // to_openvr_finger_bone():
    //   Right: M_R maps (x,y,z) -> (+z,+y,-x) => q_M_R = +90 deg Y => conj(q_M_R) = -90 deg Y
    //   Left : M_L maps (x,y,z) -> (-z,-y,-x) => q_M_L = (0, -s, 0, +s) => conj(q_M_L) = (0, +s, 0, -s)
    // Multiplying wrist orientation on the right by openvr_wrist_fix(is_right) guarantees
    // bones[1] * bones[2..25] reconstructs the exact OpenXR world joint positions.
    static Quat openvr_wrist_basis(bool is_right) {
        constexpr float kInvSqrt2 = 0.7071067811865475f;
        return is_right ? Quat{0.0f, -kInvSqrt2, +kInvSqrt2, 0.0f}
                        : Quat{0.0f, +kInvSqrt2, +kInvSqrt2, 0.0f};
    }

    static Quat openvr_finger_basis(bool is_right) {
        constexpr float kInvSqrt2 = 0.7071067811865475f;
        if (is_right) {
            return {kInvSqrt2, 0.0f, -kInvSqrt2, 0.0f};
        }
        return {0.0f, kInvSqrt2, 0.0f, -kInvSqrt2};
    }

    bool is_hand_tracking_enabled_at_startup() {
        // Only register a custom controller skeleton in ControllerFingers mode (1).
        // In Hands + Controllers (Auto) mode (2), keep SteamVR's native oculus_touch controller hands.
        return load_hand_tracking_mode_config() == 1;
    }

    // Official Valve 31-bone OpenVR hand rest skeleton (from vr_glove_{left,right}_skeleton.glb),
    // oriented forward along -Z in /pose/raw controller space (180 deg Y on wrist).
    static void init_valve_rest_skeleton(std::array<vr::VRBoneTransform_t, 31>& bones, bool is_right) {
        bones = is_right ? kValveHandRestRight : kValveHandRestLeft;
        bones[0].position = {0.0f, 0.0f, 0.0f, 1.0f};
        bones[0].orientation = {1.0f, 0.0f, 0.0f, 0.0f};
        // In Valve's GLB, fingers extend along +Z with thumb on +Y and palms facing inward
        // (-X on left, +X on right). Rotating wrist by 180 deg around Y aligns fingers to -Z
        // (forward in /pose/raw) while keeping thumb on +Y and palms facing inward.
        bones[1].position = {0.0f, -0.02f, 0.08f, 1.0f};
        bones[1].orientation = {0.0f, 0.0f, 1.0f, 0.0f};
        populate_aux_tip_bones(bones);
        sanitize_skeleton_bones(bones);
    }

    // Composes parent-relative bone transforms from eBone_Root (0) -> eBone_Wrist (1) -> distal phalanx
    // so aux bones 26..30 hold valid root-relative distal transforms matching OpenVR's skeletal spec.
    static void populate_aux_tip_bones(std::array<vr::VRBoneTransform_t, 31>& bones) {
        static constexpr int kDistalBone[5] = {4, 9, 14, 19, 24};
        Quat world_q[26]{};
        Vec3 world_p[26]{};
        world_q[0] = {1.0f, 0.0f, 0.0f, 0.0f};
        world_p[0] = {0.0f, 0.0f, 0.0f};

        for (int i = 1; i < 26; ++i) {
            const int p = kSteamVrParentBone[i];
            const Quat lq = {
                bones[i].orientation.w,
                bones[i].orientation.x,
                bones[i].orientation.y,
                bones[i].orientation.z,
            };
            const Vec3 lp = {
                bones[i].position.v[0],
                bones[i].position.v[1],
                bones[i].position.v[2],
            };
            const Vec3 rp = q_rot(world_q[p], lp);
            world_p[i] = {world_p[p].x + rp.x, world_p[p].y + rp.y, world_p[p].z + rp.z};
            world_q[i] = q_mul(world_q[p], lq);
        }

        for (int f = 0; f < 5; ++f) {
            const int d = kDistalBone[f];
            bones[26 + f].orientation = {world_q[d].w, world_q[d].x, world_q[d].y, world_q[d].z};
            bones[26 + f].position    = {world_p[d].x, world_p[d].y, world_p[d].z, 1.0f};
        }
    }

    static void build_curled_skeleton(
        std::array<vr::VRBoneTransform_t, 31>& bones,
        bool is_right,
        float thumb_curl,
        float index_curl,
        float grip_curl) {
        init_valve_rest_skeleton(bones, is_right);

        // In Valve's official OpenVR skeleton (both left and right), positive +Z rotation
        // curls every finger inward toward the palm.
        auto mul_into = [](vr::VRBoneTransform_t& b, Quat dq) {
            const Quat cur{b.orientation.w, b.orientation.x, b.orientation.y, b.orientation.z};
            const Quat res = q_mul(cur, dq);
            b.orientation = {res.w, res.x, res.y, res.z};
        };
        auto apply_finger_curl = [&](int proximal_idx, float curl) {
            const float c = std::clamp(curl, 0.0f, 1.0f);
            mul_into(bones[proximal_idx + 0], q_axis_angle(0.0f, 0.0f, 1.0f, c * 0.85f));
            mul_into(bones[proximal_idx + 1], q_axis_angle(0.0f, 0.0f, 1.0f, c * 1.10f));
            mul_into(bones[proximal_idx + 2], q_axis_angle(0.0f, 0.0f, 1.0f, c * 0.65f));
        };

        const float tc = std::clamp(thumb_curl, 0.0f, 1.0f);
        mul_into(bones[3], q_axis_angle(0.0f, 0.0f, 1.0f, tc * 0.60f));
        mul_into(bones[4], q_axis_angle(0.0f, 0.0f, 1.0f, tc * 0.80f));

        apply_finger_curl(7,  index_curl);
        apply_finger_curl(12, grip_curl);
        apply_finger_curl(17, grip_curl * 1.05f);
        apply_finger_curl(22, grip_curl * 1.10f);

        populate_aux_tip_bones(bones);
        sanitize_skeleton_bones(bones);
    }

    bool read_hand_shm(pyrolinkvr::HandTrackingPacket& out_pkt, uint32_t& out_enabled, uint32_t& out_mode) {
        out_enabled = 0;
        out_mode = 0;
        if (!hand_view_) {
            const uint64_t now_ms = now_us() / 1000ULL;
            if (now_ms - last_hand_open_ms_ < 500) return false;
            last_hand_open_ms_ = now_ms;
            if (!hand_shm_.open_read_only(pyrolinkvr::kHandTrackingChannelName, pyrolinkvr::kHandTrackingShmSize))
                return false;
            hand_view_ = reinterpret_cast<const pyrolinkvr::HandTrackingSharedMemory*>(hand_shm_.data());
            if (!hand_view_) { hand_shm_.close(); return false; }
        }

#ifdef _WIN32
        LARGE_INTEGER freq{}, now_qpc{};
        QueryPerformanceFrequency(&freq);
        QueryPerformanceCounter(&now_qpc);
#else
        struct timespec mono_ts{};
        ::clock_gettime(CLOCK_MONOTONIC, &mono_ts);
        const int64_t now_mono_ns =
            static_cast<int64_t>(mono_ts.tv_sec) * 1000000000LL + static_cast<int64_t>(mono_ts.tv_nsec);
#endif

        for (int tries = 0; tries < 4; ++tries) {
            const uint64_t s1 = hand_view_->sequence;
            memory_barrier();
            if (s1 == 0 || (s1 & 1u) != 0) {
                std::this_thread::yield();
                continue;
            }
            const int64_t ts = hand_view_->timestamp_qpc;
            const uint32_t en = hand_view_->enabled;
            const uint32_t mode = hand_view_->host_mode;
            pyrolinkvr::HandTrackingPacket pkt = hand_view_->packet;
            memory_barrier();
            const uint64_t s2 = hand_view_->sequence;
            if (s1 != s2) {
                std::this_thread::yield();
                continue;
            }

            out_enabled = en;
            out_mode = mode;
            if (en == 0 || ts == 0 || pkt.magic != pyrolinkvr::kHandTrackingMagic ||
                pkt.version != pyrolinkvr::kHandTrackingVersion) {
                return false;
            }
#ifdef _WIN32
            if (freq.QuadPart > 0 && now_qpc.QuadPart > ts &&
                double(now_qpc.QuadPart - ts) / double(freq.QuadPart) > 0.25) {
                return false;
            }
#else
            if (now_mono_ns > ts && double(now_mono_ns - ts) / 1000000000.0 > 0.25) {
                return false;
            }
#endif
            out_pkt = pkt;
            return true;
        }
        return false;
    }

    void update_skeleton(uint64_t now, const ControllerState& s, float& out_bare_hand_pinch) {
        out_bare_hand_pinch = -1.0f;
        if (skeleton_ == vr::k_ulInvalidInputComponentHandle) return;

        // Throttle skeletal IPC to ~80 Hz (12 ms) to avoid flooding SteamVR Input on the 400 Hz
        // pose loop (which can deadlock Source 2 titles like Half-Life: Alyx).
        constexpr uint64_t kMinSkeletonIntervalUs = 12'000;
        const uint32_t input_sig =
            (s.buttons & 0x0FFFu)
            | (static_cast<uint32_t>(std::clamp(s.trigger, 0.0f, 1.0f) * 63.0f) << 12)
            | (static_cast<uint32_t>(std::clamp(s.grip, 0.0f, 1.0f) * 63.0f) << 18)
            | (s.active ? 0x40000000u : 0u);
        const bool ctrl_changed = (input_sig != last_skel_input_sig_);
        if (!ctrl_changed && (now - last_skeleton_update_us_) < kMinSkeletonIntervalUs) {
            return;
        }

        pyrolinkvr::HandTrackingPacket pkt{};
        uint32_t enabled = 0;
        uint32_t host_mode = 0;
        const bool have_fresh_pkt = read_hand_shm(pkt, enabled, host_mode);
        if (enabled == 0) return;

        const pyrolinkvr::PackedHandState& hand_state = right_ ? pkt.right : pkt.left;
        const bool have_active_xr_hand = have_fresh_pkt && ((hand_state.flags & pyrolinkvr::kHandFlagActive) != 0);

        std::array<vr::VRBoneTransform_t, 31> bones_with_ctrl{};
        std::array<vr::VRBoneTransform_t, 31> bones_without_ctrl{};

        if (have_active_xr_hand) {
            if (pkt.sequence == last_hand_packet_seq_ && (now - last_skeleton_update_us_) < kMinSkeletonIntervalUs) {
                return;
            }
            last_hand_packet_seq_ = pkt.sequence;
            last_skeleton_update_us_ = now;
            last_skel_input_sig_ = input_sig;

            init_valve_rest_skeleton(skeleton_bones_, right_);

            Quat xr_q[pyrolinkvr::kHandJointCount]{};
            Vec3 xr_p[pyrolinkvr::kHandJointCount]{};
            for (uint32_t j = 0; j < pyrolinkvr::kHandJointCount; ++j) {
                xr_q[j] = unpack_joint_q(hand_state.joints[j]);
                xr_p[j] = {hand_state.joints[j].px, hand_state.joints[j].py, hand_state.joints[j].pz};
            }

            // Bone 1 (Wrist): express OpenXR wrist directly in /pose/raw controller space, then
            // Valve's OpenVR skeleton uses two distinct local coordinate bases:
            //   - eBone_Wrist (bones[1]): +Z distal, +Y radial (toward thumb), +X dorsal(L)/palmar(R).
            //   - Finger bones (bones[2..25]): +X(L)/-X(R) distal, +Z curl axis.
            const Quat q_wrist_basis = openvr_wrist_basis(right_);
            const Quat q_wrist_basis_inv = q_conj(q_wrist_basis);
            const Quat q_finger_basis = openvr_finger_basis(right_);
            const Quat dev_q = has_last_dev_pose_ ? last_dev_q_ : xr_q[1];
            const Vec3 dev_p = has_last_dev_pose_ ? last_dev_p_ : xr_p[1];
            const Quat dev_inv = q_conj(dev_q);

            if ((hand_state.joints[1].flags & pyrolinkvr::kJointOrientationValid) != 0 &&
                (hand_state.joints[1].flags & pyrolinkvr::kJointPositionValid) != 0) {
                const Vec3 rel_pos = q_rot(dev_inv, {xr_p[1].x - dev_p.x, xr_p[1].y - dev_p.y, xr_p[1].z - dev_p.z});
                const Quat rel_q = q_mul(dev_inv, xr_q[1]);
                const Quat ovr_wrist_q = q_mul(rel_q, q_wrist_basis);
                skeleton_bones_[1].orientation = {ovr_wrist_q.w, ovr_wrist_q.x, ovr_wrist_q.y, ovr_wrist_q.z};
                skeleton_bones_[1].position = {rel_pos.x, rel_pos.y, rel_pos.z, 1.0f};
            }

            // Bones 2..25: parent-relative OpenXR joints converted into OpenVR bone basis.
            static constexpr int kXrForSteamVr[26] = {
                -1, 1,
                2, 3, 4, 5,
                6, 7, 8, 9, 10,
                11, 12, 13, 14, 15,
                16, 17, 18, 19, 20,
                21, 22, 23, 24, 25,
            };
            for (int b = 2; b < 26; ++b) {
                const int parent_b = kSteamVrParentBone[b];
                const int xr_j = kXrForSteamVr[b];
                const int xr_p_idx = kXrForSteamVr[parent_b];
                if (xr_j < 0 || xr_p_idx < 0) continue;
                if ((hand_state.joints[xr_j].flags & pyrolinkvr::kJointOrientationValid) == 0 ||
                    (hand_state.joints[xr_p_idx].flags & pyrolinkvr::kJointOrientationValid) == 0) {
                    continue;
                }
                const Quat q_p_inv = q_conj(xr_q[xr_p_idx]);
                const Quat q_rel = q_mul(q_p_inv, xr_q[xr_j]);
                // Preserve Valve rest bone positions (skeleton_bones_[b].position) and keep the
                // 4 rigid palm metacarpals (6, 11, 16, 21) at Valve's canonical rest fan-out
                // orientation so the palm keeps its full 7.50 cm anatomical width & dorsal arch.
                if (parent_b == 1) {
                    if (b == 2) {
                        const Quat rel_q_ovr = q_mul(q_mul(q_wrist_basis_inv, q_rel), q_finger_basis);
                        skeleton_bones_[b].orientation = {rel_q_ovr.w, rel_q_ovr.x, rel_q_ovr.y, rel_q_ovr.z};
                    }
                } else if (parent_b == 6 || parent_b == 11 || parent_b == 16 || parent_b == 21) {
                    if ((hand_state.joints[1].flags & pyrolinkvr::kJointOrientationValid) != 0) {
                        const Quat rel_wrist_q = q_mul(q_conj(xr_q[1]), xr_q[xr_j]);
                        const Quat target_in_wrist_ovr = q_mul(q_mul(q_wrist_basis_inv, rel_wrist_q), q_finger_basis);
                        const auto& mr = skeleton_bones_[parent_b].orientation;
                        const Quat q_meta_rest_ovr{mr.w, mr.x, mr.y, mr.z};
                        const Quat rel_q_ovr = q_norm(q_mul(q_conj(q_meta_rest_ovr), target_in_wrist_ovr));
                        skeleton_bones_[b].orientation = {rel_q_ovr.w, rel_q_ovr.x, rel_q_ovr.y, rel_q_ovr.z};
                    }
                } else {
                    const vr::VRBoneTransform_t fb = to_openvr_finger_bone(q_rel, {0.0f, 0.0f, 0.0f}, right_);
                    skeleton_bones_[b].orientation = fb.orientation;
                }
            }

            // Bones 26..30 (Aux distal): compose exact root-relative transforms from bones 0..25.
            populate_aux_tip_bones(skeleton_bones_);
            sanitize_skeleton_bones(skeleton_bones_);
            bones_with_ctrl = skeleton_bones_;
            bones_without_ctrl = skeleton_bones_;

            // Thumb-tip (5) to index-tip (10) pinch strength when bare hands drive input.
            if (!s.active &&
                (hand_state.joints[5].flags & pyrolinkvr::kJointPositionValid) != 0 &&
                (hand_state.joints[10].flags & pyrolinkvr::kJointPositionValid) != 0) {
                const float dx = xr_p[5].x - xr_p[10].x;
                const float dy = xr_p[5].y - xr_p[10].y;
                const float dz = xr_p[5].z - xr_p[10].z;
                const float dist = std::sqrt(dx * dx + dy * dy + dz * dz);
                out_bare_hand_pinch = std::clamp((0.055f - dist) / 0.035f, 0.0f, 1.0f);
            }
        } else if (s.active &&
                   (host_mode == static_cast<uint32_t>(pyrolinkvr::HandTrackingMode::ControllerFingers) ||
                    host_mode == static_cast<uint32_t>(pyrolinkvr::HandTrackingMode::HandsAndControllers))) {
            const bool thumb_click = (s.buttons & (pyrolinkvr::kBtnPrimaryClick | pyrolinkvr::kBtnSecondaryClick |
                                                   pyrolinkvr::kBtnThumbstickClick)) != 0;
            const bool thumb_touch = (s.buttons & (pyrolinkvr::kBtnPrimaryTouch | pyrolinkvr::kBtnSecondaryTouch |
                                                   pyrolinkvr::kBtnThumbstickTouch | pyrolinkvr::kBtnThumbrestTouch)) != 0;
            const float target_thumb = thumb_click ? 0.55f : (thumb_touch ? 0.25f : 0.0f);
            const float target_index = std::clamp(
                s.trigger > 0.0f ? s.trigger : ((s.buttons & pyrolinkvr::kBtnTriggerTouch) ? 0.15f : 0.0f),
                0.0f, 1.0f);
            const float target_grip = std::clamp(
                s.grip > 0.0f ? s.grip : ((s.buttons & pyrolinkvr::kBtnGripTouch) ? 0.15f : 0.0f),
                0.0f, 1.0f);

            const bool still_lerping =
                std::fabs(curl_thumb_ - target_thumb) > 0.005f ||
                std::fabs(curl_index_ - target_index) > 0.005f ||
                std::fabs(curl_grip_ - target_grip) > 0.005f;
            if (!ctrl_changed && !still_lerping) {
                return;
            }
            if ((now - last_skeleton_update_us_) < kMinSkeletonIntervalUs) {
                return;
            }

            last_skeleton_update_us_ = now;
            last_skel_input_sig_ = input_sig;

            curl_thumb_ += (target_thumb - curl_thumb_) * 0.35f;
            curl_index_ += (target_index - curl_index_) * 0.35f;
            curl_grip_  += (target_grip  - curl_grip_)  * 0.35f;

            build_curled_skeleton(
                bones_with_ctrl, right_,
                std::max(curl_thumb_, 0.15f),
                std::max(curl_index_, 0.12f),
                std::max(curl_grip_,  0.25f));
            build_curled_skeleton(bones_without_ctrl, right_, curl_thumb_, curl_index_, curl_grip_);
            skeleton_bones_ = bones_without_ctrl;
        } else {
            return;
        }

        // Stage for main-thread flush in Driver::RunFrame() (never call UpdateSkeletonComponent
        // directly from the background pacer thread).
        {
            std::lock_guard<std::mutex> lock(skeleton_mu_);
            pending_skeleton_with_ctrl_ = bones_with_ctrl;
            pending_skeleton_without_ctrl_ = bones_without_ctrl;
        }
        skeleton_dirty_.store(true, std::memory_order_release);
    }
};

} // namespace pyrolinkvr::bridge
