#pragma once

// Dedicated SteamVR optical hand-tracker device (PLVR-HAND-L / PLVR-HAND-R):
//   - Separate from physical oculus_touch controllers (PLVR-CTRL-L/R), so physical controllers
//     keep SteamVR's native calibrated oculus_touch skeleton.
//   - Prop_ControllerHandSelectionPriority_Int32 = -1 so physical controllers (priority 0) always
//     win hand assignment when held, and bare hands take over automatically when controllers are
//     put down.
//   - Reports deviceIsConnected = false while physical controllers are active; uses a 480 ms
//     sample staleness window and a 2.0 s grace hold across brief optical occlusions.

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
#include <mutex>
#include <sstream>
#include <string>
#include <thread>

namespace pyrolinkvr::bridge {

class HandTrackerDevice final : public vr::ITrackedDeviceServerDriver {
public:
    HandTrackerDevice(bool right, PoseState* pose, const DeviceSpecs& specs = DeviceSpecs{})
        : right_(right), pose_(pose), specs_(specs) {}

    vr::EVRInitError Activate(uint32_t object_id) override {
        object_id_ = object_id;
        const vr::PropertyContainerHandle_t c = vr::VRProperties()->TrackedDeviceToPropertyContainer(object_id);
        LighthouseFingerOverlay::Instance().RegisterOwnContainer(c);
        const char* side = right_ ? "right" : "left";

        vr::VRProperties()->SetStringProperty(c, vr::Prop_ModelNumber_String,
                                              right_ ? "PyrolinkVR Hand Tracker (Right Hand)"
                                                     : "PyrolinkVR Hand Tracker (Left Hand)");
        vr::VRProperties()->SetStringProperty(c, vr::Prop_SerialNumber_String,
                                              right_ ? "PLVR-HAND-R" : "PLVR-HAND-L");
        vr::VRProperties()->SetStringProperty(c, vr::Prop_TrackingSystemName_String, "pyrolinkvr");
        vr::VRProperties()->SetStringProperty(c, vr::Prop_ManufacturerName_String, "PyrolinkVR");
        // Use our bundled invisible hand render model manifest so SteamVR registers exact
        // oculus_touch pose components (grip, handgrip, openxr_grip, tip) without drawing a
        // static controller mesh over our live articulating DirectMode void hands.
        const char* hand_model = right_ ? "{pyrolinkvr}pyrolinkvr_hand_right"
                                        : "{pyrolinkvr}pyrolinkvr_hand_left";
        vr::VRProperties()->SetStringProperty(c, vr::Prop_RenderModelName_String, hand_model);
        grip_transform_ = {};
        grip_transform_.origin[0] = right_ ? -0.007 : 0.007;
        grip_transform_.origin[1] = -0.00182941;
        grip_transform_.origin[2] = 0.101948;
        grip_transform_.pitch_deg = 20.6;
        grip_transform_.valid = true;
        char rm_path[1024] = {};
        if (vr::VRResources()->GetResourceFullPath(hand_model, "rendermodels", rm_path, sizeof(rm_path)) != 0 &&
            rm_path[0] != '\0') {
            const std::string base(rm_path);
            const auto slash = base.find_last_of("\\/");
            const std::string leaf = slash == std::string::npos ? base : base.substr(slash + 1);
            const GripTransform parsed = load_grip_transform(join_path(base, leaf + ".json"));
            if (parsed.valid) grip_transform_ = parsed;
        }
        vr::VRProperties()->SetStringProperty(c, vr::Prop_ControllerType_String, "oculus_touch");
        vr::VRProperties()->SetStringProperty(c, vr::Prop_InputProfilePath_String, "{oculus}/input/touch_profile.json");
        vr::VRProperties()->SetStringProperty(c, vr::Prop_RegisteredDeviceType_String,
                                              right_ ? "pyrolinkvr/hand_tracker_right" : "pyrolinkvr/hand_tracker_left");
        vr::VRProperties()->SetBoolProperty(c, vr::Prop_WillDriftInYaw_Bool, false);
        vr::VRProperties()->SetBoolProperty(c, vr::Prop_DeviceProvidesBatteryStatus_Bool, false);
        vr::VRProperties()->SetInt32Property(c, vr::Prop_ControllerRoleHint_Int32,
                                             right_ ? vr::TrackedControllerRole_RightHand
                                                    : vr::TrackedControllerRole_LeftHand);
        // Priority -1 (lower than physical controllers at 0): loses to held controllers and
        // wins hand assignment automatically when controllers are put down.
        vr::VRProperties()->SetInt32Property(c, vr::Prop_ControllerHandSelectionPriority_Int32, -1);
        vr::VRProperties()->SetUint64Property(
            c, vr::Prop_CurrentUniverseId_Uint64, ComputeHeadsetUniverseId(specs_.hmd_model_number));

        auto boolean = [&](const char* path, vr::VRInputComponentHandle_t& handle) {
            vr::VRDriverInput()->CreateBooleanComponent(c, path, &handle);
        };
        {
            auto try_load_manifest = [&](const std::string& model_name) -> bool {
                if (model_name.empty() || !vr::VRResources()) return false;
                char full_dir[1024] = {};
                const uint32_t len = vr::VRResources()->GetResourceFullPath(
                    model_name.c_str(), "rendermodels", full_dir, sizeof(full_dir));
                if (len == 0 || full_dir[0] == '\0') return false;
                std::string base_dir(full_dir);
                while (!base_dir.empty() && (base_dir.back() == '/' || base_dir.back() == '\\')) {
                    base_dir.pop_back();
                }
                const size_t slash = base_dir.find_last_of("/\\");
                const std::string leaf = (slash == std::string::npos) ? base_dir : base_dir.substr(slash + 1);
                if (leaf.empty()) return false;
                const std::string json_path = base_dir + "/" + leaf + ".json";
                if (LoadControllerPoseManifestFile(json_path, manifest_)) {
                    std::ostringstream mlog;
                    mlog << "hand_tracker(" << (right_ ? "R" : "L")
                         << "): inherited controller manifest '" << model_name << "' (" << json_path << ")";
                    log(mlog.str());
                    return true;
                }
                return false;
            };

            bool loaded = false;
            {
                const auto& candidates = right_ ? specs_.right_render_candidates : specs_.left_render_candidates;
                for (const auto& cand : candidates) {
                    if (try_load_manifest(cand)) { loaded = true; break; }
                }
            }
            if (!loaded) {
                loaded = try_load_manifest(right_ ? "oculus_quest_plus_controller_right" : "oculus_quest_plus_controller_left") ||
                         try_load_manifest(right_ ? "oculus_quest2_controller_right"     : "oculus_quest2_controller_left");
            }
            anchor_in_device_ = manifest_.ResolveAnatomicalAnchor();
            anchor_name_ = manifest_.ResolveAnatomicalAnchorName();

            auto register_static_pose = [&](const char* path, const PoseComponentLocal& comp,
                                            vr::VRInputComponentHandle_t& handle) {
                if (!comp.present) return;
                const Quat q{comp.rotation[0], comp.rotation[1], comp.rotation[2], comp.rotation[3]};
                const Vec3 p{comp.origin[0], comp.origin[1], comp.origin[2]};
                const vr::HmdMatrix34_t mat = QuatPosToMatrix34(q, p);
                const vr::EVRInputError err = vr::VRDriverInput()->CreatePoseComponent(c, path, &handle);
                if (err == vr::VRInputError_None && handle != vr::k_ulInvalidInputComponentHandle) {
                    vr::VRDriverInput()->UpdatePoseComponent(handle, &mat, 0.0);
                }
                std::ostringstream plog;
                plog << "hand_tracker(" << (right_ ? "R" : "L") << "): CreatePoseComponent " << path
                     << " err=" << static_cast<int>(err);
                log(plog.str());
            };

            const PoseComponentLocal effective_grip =
                manifest_.grip.present ? manifest_.grip : manifest_.handgrip;
            const PoseComponentLocal effective_handmodel =
                manifest_.openxr_handmodel.present ? manifest_.openxr_handmodel : anchor_in_device_;

            register_static_pose("/pose/grip",             effective_grip,         grip_pose_handle_);
            register_static_pose("/pose/handgrip",         manifest_.handgrip,     handgrip_pose_handle_);
            register_static_pose("/pose/openxr_grip",      manifest_.openxr_grip,  openxr_grip_handle_);
            register_static_pose("/pose/openxr_aim",       manifest_.openxr_aim,   openxr_aim_handle_);
            register_static_pose("/pose/openxr_handmodel", effective_handmodel,    handmodel_pose_handle_);
            register_static_pose("/pose/openxr_pinch",     manifest_.openxr_pinch, openxr_pinch_handle_);
            register_static_pose("/pose/openxr_poke",      manifest_.openxr_poke,  openxr_poke_handle_);
            register_static_pose("/pose/tip",              manifest_.tip,          tip_pose_handle_);

            if (tip_pose_handle_ == vr::k_ulInvalidInputComponentHandle) {
                vr::HmdMatrix34_t default_tip_offset{};
                default_tip_offset.m[0][0] = 1.0f;
                default_tip_offset.m[1][1] = 1.0f;
                default_tip_offset.m[2][2] = 1.0f;
                default_tip_offset.m[2][3] = -0.04f;
                const vr::EVRInputError tip_err = vr::VRDriverInput()->CreatePoseComponent(
                    c, "/pose/tip", &tip_pose_handle_);
                if (tip_err == vr::VRInputError_None && tip_pose_handle_ != vr::k_ulInvalidInputComponentHandle) {
                    vr::VRDriverInput()->UpdatePoseComponent(tip_pose_handle_, &default_tip_offset, 0.0);
                }
            }
            dynamic_aim_pose_supported_ = (tip_pose_handle_ != vr::k_ulInvalidInputComponentHandle);
        }
        auto scalar = [&](const char* path, vr::VRInputComponentHandle_t& handle) {
            vr::VRDriverInput()->CreateScalarComponent(c, path, &handle, vr::VRScalarType_Absolute,
                                                       vr::VRScalarUnits_NormalizedOneSided);
        };

        if (!right_) {
            boolean("/input/system/click", system_);
            boolean("/input/system/touch", system_touch_);
        }
        boolean("/input/trigger/click", trigger_click_);
        boolean("/input/trigger/touch", trigger_touch_);
        scalar("/input/trigger/value", trigger_);
        boolean("/input/grip/click", grip_click_);
        boolean("/input/grip/touch", grip_touch_);
        scalar("/input/grip/value", grip_);

        // Register the remaining oculus_touch input/output contract as stubs so SteamVR Input
        // bindings (e.g. Half-Life: Alyx bindings_touch.json) never emit Invalid input type or
        // missing-haptic warnings on bare-hand takeover.
        auto scalar_two_sided = [&](const char* path) {
            vr::VRInputComponentHandle_t stub = vr::k_ulInvalidInputComponentHandle;
            vr::VRDriverInput()->CreateScalarComponent(c, path, &stub, vr::VRScalarType_Absolute,
                                                       vr::VRScalarUnits_NormalizedTwoSided);
        };
        auto stub_bool = [&](const char* path) {
            vr::VRInputComponentHandle_t stub = vr::k_ulInvalidInputComponentHandle;
            vr::VRDriverInput()->CreateBooleanComponent(c, path, &stub);
        };
        scalar_two_sided("/input/joystick/x");
        scalar_two_sided("/input/joystick/y");
        stub_bool("/input/joystick/click");
        stub_bool("/input/joystick/touch");
        stub_bool("/input/thumbrest/touch");
        if (right_) {
            stub_bool("/input/a/click");
            stub_bool("/input/a/touch");
            stub_bool("/input/b/click");
            stub_bool("/input/b/touch");
        } else {
            stub_bool("/input/x/click");
            stub_bool("/input/x/touch");
            stub_bool("/input/y/click");
            stub_bool("/input/y/touch");
        }
        vr::VRDriverInput()->CreateHapticComponent(c, "/output/haptic", &haptic_);
        LighthouseFingerOverlay::Instance().RegisterOwnHapticHandle(haptic_);

        std::array<vr::VRBoneTransform_t, 31> grip_limit{};
        init_valve_rest_skeleton(grip_limit, right_);
        const vr::EVRInputError skel_err = vr::VRDriverInput()->CreateSkeletonComponent(
            c,
            right_ ? "/input/skeleton/right" : "/input/skeleton/left",
            right_ ? "/skeleton/hand/right" : "/skeleton/hand/left",
            "/pose/raw",
            vr::VRSkeletalTracking_Full,
            grip_limit.data(),
            static_cast<uint32_t>(grip_limit.size()),
            &skeleton_);
        if (skel_err == vr::VRInputError_None && skeleton_ != vr::k_ulInvalidInputComponentHandle) {
            {
                std::lock_guard<std::mutex> lock(skeleton_mu_);
                pending_skeleton_ = grip_limit;
            }
            skeleton_dirty_.store(true, std::memory_order_release);
        } else {
            std::ostringstream err_text;
            err_text << "hand tracker " << side << " CreateSkeletonComponent failed: err="
                     << static_cast<int>(skel_err);
            log(err_text.str());
            skeleton_ = vr::k_ulInvalidInputComponentHandle;
        }

        std::ostringstream text;
        text << "hand tracker " << side << " activated (priority=-1, skeleton="
             << (skeleton_ != vr::k_ulInvalidInputComponentHandle ? "created" : "FAILED") << ")";
        log(text.str());
        return vr::VRInitError_None;
    }

    void Deactivate() override {
        object_id_ = vr::k_unTrackedDeviceIndexInvalid;
        skeleton_ = vr::k_ulInvalidInputComponentHandle;
        skeleton_dirty_.store(false, std::memory_order_relaxed);
        logged_first_flush_ = false;
        has_last_valid_hand_ = false;
        was_connected_ = false;
        hand_active_ = false;
        // (Tier-1 calibration removed; manifest anchor_in_device_ is used directly)
        optical_since_us_ = 0;
        last_role_switch_us_ = 0;
        haptic_ = vr::k_ulInvalidInputComponentHandle;
        pose_->bare_hand_active[right_ ? 1 : 0].store(false, std::memory_order_release);
        {
            std::lock_guard<std::mutex> lock(pose_->void_hand_mutex);
            pose_->void_hands[right_ ? 1 : 0] = {};
        }
    }
    void EnterStandby() override {}
    void DebugRequest(const char*, char* response, uint32_t size) override {
        if (size > 0) response[0] = 0;
    }
    void* GetComponent(const char*) override { return nullptr; }

    uint32_t object_id() const { return object_id_; }

    vr::DriverPose_t GetPose() override {
        vr::DriverPose_t p = {};
        p.qWorldFromDriverRotation.w = 1;
        p.qDriverFromHeadRotation.w = 1;

        const int side_idx = right_ ? 1 : 0;
        const ControllerState& cs = right_ ? pose_->right : pose_->left;
        // Deliberate controller input (clicks / trigger / grip / thumbstick deflection) --
        // explicitly exclude capacitive touch bits so resting a finger or touch noise never
        // rips bare-hand tracking back to a controller.
        static constexpr uint32_t kDeliberateClickMask =
            pyrolinkvr::kBtnPrimaryClick |
            pyrolinkvr::kBtnSecondaryClick |
            pyrolinkvr::kBtnMenuClick |
            pyrolinkvr::kBtnSystemClick |
            pyrolinkvr::kBtnThumbstickClick |
            pyrolinkvr::kBtnTriggerClick;
        const bool deliberate_ctrl_input = cs.active && (
            (cs.trigger > 0.15f) ||
            (cs.grip > 0.15f) ||
            (std::fabs(cs.thumbstick_x) > 0.25f) ||
            (std::fabs(cs.thumbstick_y) > 0.25f) ||
            ((cs.buttons & kDeliberateClickMask) != 0));

        const uint64_t now = now_us();
        pyrolinkvr::HandTrackingPacket pkt{};
        uint32_t enabled = 0;
        uint32_t mode = 0;
        bool fresh_optical = false;
        bool controller_hand = false;

        if (read_hand_shm(pkt, enabled, mode) &&
            enabled != 0 &&
            mode == static_cast<uint32_t>(pyrolinkvr::HandTrackingMode::HandsAndControllers)) {
            const pyrolinkvr::PackedHandState& hs = right_ ? pkt.right : pkt.left;
            const bool is_active = (hs.flags & pyrolinkvr::kHandFlagActive) != 0;
            const bool is_optical = (hs.flags & pyrolinkvr::kHandFlagOptical) != 0;
            controller_hand = (hs.flags & pyrolinkvr::kHandFlagController) != 0;
            const auto& palm = hs.joints[0]; // XR_HAND_JOINT_PALM_EXT

            // On headsets with simultaneous hands + controllers (e.g. Quest 3), cs.active can stay
            // true even after controllers are set down. Treat the hand as bare-hand whenever the
            // OpenXR data source explicitly reports optical (kHandFlagOptical) OR cs.active is false,
            // and never when kHandFlagController or deliberate controller input is active.
            if (!deliberate_ctrl_input && is_active && !controller_hand && (is_optical || !cs.active) &&
                (palm.flags & pyrolinkvr::kJointPositionValid) != 0 &&
                (palm.flags & pyrolinkvr::kJointOrientationValid) != 0) {
                Quat dev_q{};
                Vec3 dev_p{};
                const bool use_void_aim_fallback =
                    !dynamic_aim_pose_supported_ &&
                    (pose_ != nullptr && pose_->in_steamvr_void.load(std::memory_order_relaxed)) &&
                    ((hs.aim_flags & pyrolinkvr::kHandAimFlagValid) != 0);
                if (use_void_aim_fallback) {
                    const Quat aim_q = q_norm({
                        static_cast<float>(hs.aim_qw) / 32767.0f,
                        static_cast<float>(hs.aim_qx) / 32767.0f,
                        static_cast<float>(hs.aim_qy) / 32767.0f,
                        static_cast<float>(hs.aim_qz) / 32767.0f,
                    });
                    // Cancel the [0, 0, -0.04] local tip/openxr_aim offset in pyrolinkvr_hand_*.json
                    // so SteamVR's dashboard ray starts at aimPose.position along aimPose.orientation (-Z).
                    const Vec3 back_offset = q_rot(aim_q, {0.0f, 0.0f, 0.04f});
                    dev_q = aim_q;
                    dev_p = {
                        hs.aim_px + back_offset.x,
                        hs.aim_py + back_offset.y,
                        hs.aim_pz + back_offset.z,
                    };
                } else {
                    const Quat palm_q = unpack_joint_q(palm);
                    const Vec3 palm_p = {palm.px, palm.py, palm.pz};

                    // Step 1: Convert live XR_HAND_JOINT_PALM_EXT (+Y dorsal) -> XR_EXT_palm_pose (+X right, +Y thumb-up, -Z fingers)
                    constexpr float kHalfPi = 1.5707963267948966f;
                    const Quat q_palm_to_ext = q_axis_angle(0.0f, 0.0f, 1.0f, right_ ? +kHalfPi : -kHalfPi);
                    const Quat palm_ext_q = q_norm(q_mul(palm_q, q_palm_to_ext));

                    // Step 2: Invert the active controller manifest's anatomical anchor:
                    //   T_device_world = T_palm_ext_world * inv(T_anchor_device)
                    const Quat anchor_q{
                        anchor_in_device_.rotation[0],
                        anchor_in_device_.rotation[1],
                        anchor_in_device_.rotation[2],
                        anchor_in_device_.rotation[3],
                    };
                    const Vec3 anchor_p{
                        anchor_in_device_.origin[0],
                        anchor_in_device_.origin[1],
                        anchor_in_device_.origin[2],
                    };
                    dev_q = q_norm(q_mul(palm_ext_q, q_conj(anchor_q)));
                    const Vec3 anchor_world_offset = q_rot(dev_q, anchor_p);
                    dev_p = {
                        palm_p.x - anchor_world_offset.x,
                        palm_p.y - anchor_world_offset.y,
                        palm_p.z - anchor_world_offset.z,
                    };
                }

                last_dev_q_ = dev_q;
                last_dev_p_ = dev_p;
                last_palm_p_ = {palm.px, palm.py, palm.pz};
                last_valid_hand_us_ = now;
                has_last_valid_hand_ = true;
                fresh_optical = true;

                // Publish live 26-joint snapshot for DirectMode's SteamVR void hand renderer.
                float pinch_val = 0.0f;
                if ((hs.joints[5].flags & pyrolinkvr::kJointPositionValid) != 0 &&
                    (hs.joints[10].flags & pyrolinkvr::kJointPositionValid) != 0) {
                    const float dx = hs.joints[5].px - hs.joints[10].px;
                    const float dy = hs.joints[5].py - hs.joints[10].py;
                    const float dz = hs.joints[5].pz - hs.joints[10].pz;
                    const float dist = std::sqrt(dx * dx + dy * dy + dz * dz);
                    pinch_val = std::clamp((0.055f - dist) / 0.035f, 0.0f, 1.0f);
                }
                {
                    std::lock_guard<std::mutex> lock(pose_->void_hand_mutex);
                    auto& vh = pose_->void_hands[side_idx];
                    vh.active = true;
                    vh.pinch = pinch_val;
                    std::memcpy(vh.joints, hs.joints, sizeof(vh.joints));
                }
            }
        }

        // Hysteresis + cooldown to prevent sub-second CONNECTED/DISCONNECTED storms that
        // trigger full SteamVR Input reloads and can deadlock scene apps (e.g. Half-Life: Alyx).
        constexpr uint64_t kEnterOpticalDebounceUs = 800'000ULL;   // 800 ms sustained optical-only
        constexpr uint64_t kRoleSwitchCooldownUs   = 1'500'000ULL; // 1.5 s min between flips
        constexpr uint64_t kGraceHoldUs            = 2'000'000ULL; // 2.0 s across brief occlusions
        const bool cooldown_ok = (last_role_switch_us_ == 0) || ((now - last_role_switch_us_) >= kRoleSwitchCooldownUs);
        const bool pure_optical_hand = fresh_optical && !controller_hand && !deliberate_ctrl_input;

        if (!hand_active_) {
            if (pure_optical_hand) {
                if (optical_since_us_ == 0) {
                    optical_since_us_ = now;
                }
                if (cooldown_ok && (now - optical_since_us_) >= kEnterOpticalDebounceUs) {
                    hand_active_ = true;
                    last_role_switch_us_ = now;
                }
            } else {
                optical_since_us_ = 0;
            }
        } else {
            const bool within_grace = has_last_valid_hand_ && (now - last_valid_hand_us_) <= kGraceHoldUs;
            const bool should_exit = deliberate_ctrl_input || controller_hand || (!fresh_optical && !within_grace);
            if (should_exit && cooldown_ok) {
                hand_active_ = false;
                optical_since_us_ = 0;
                has_last_valid_hand_ = false;
                last_role_switch_us_ = now;
            }
        }

        const bool connected = hand_active_;
        pose_->bare_hand_active[side_idx].store(connected, std::memory_order_release);

        if (!connected) {
            std::lock_guard<std::mutex> lock(pose_->void_hand_mutex);
            pose_->void_hands[side_idx].active = false;
        }

        if (connected != was_connected_) {
            was_connected_ = connected;
            std::ostringstream text;
            text << "hand tracker " << (right_ ? "right" : "left")
                 << (connected ? ": CONNECTED (bare hand takeover" : ": DISCONNECTED (controller active)");
            if (connected) {
                text << ", anchor=" << anchor_name_ << ")";
            }
            if (connected) {
                const vr::HmdQuaternion_t dq{last_dev_q_.w, last_dev_q_.x, last_dev_q_.y, last_dev_q_.z};
                text << " palm(" << last_palm_p_.x << "," << last_palm_p_.y << "," << last_palm_p_.z
                     << ") dev(" << last_dev_p_.x << "," << last_dev_p_.y << "," << last_dev_p_.z
                     << ") yaw=" << quat_yaw_deg(dq) << "deg"
                     << " ctrl_grip(" << cs.grip_position[0] << "," << cs.grip_position[1] << "," << cs.grip_position[2] << ")";
            }
            log(text.str());
        }

        if (connected) {
            p.deviceIsConnected = true;
            p.poseIsValid = true;
            p.result = vr::TrackingResult_Running_OK;
            p.qRotation = {last_dev_q_.w, last_dev_q_.x, last_dev_q_.y, last_dev_q_.z};
            p.vecPosition[0] = static_cast<double>(last_dev_p_.x);
            p.vecPosition[1] = static_cast<double>(last_dev_p_.y);
            p.vecPosition[2] = static_cast<double>(last_dev_p_.z);
            return p;
        }

        p.deviceIsConnected = false;
        p.poseIsValid = false;
        p.result = vr::TrackingResult_Uninitialized;
        return p;
    }

    void UpdateInput() {
        if (object_id_ == vr::k_unTrackedDeviceIndexInvalid ||
            skeleton_ == vr::k_ulInvalidInputComponentHandle) {
            return;
        }
        if (!pose_->bare_hand_active[right_ ? 1 : 0].load(std::memory_order_acquire)) {
            return;
        }

        const uint64_t now = now_us();
        constexpr uint64_t kMinSkeletonIntervalUs = 12'000ULL; // ~80 Hz
        pyrolinkvr::HandTrackingPacket pkt{};
        uint32_t enabled = 0;
        uint32_t mode = 0;
        if (!read_hand_shm(pkt, enabled, mode) ||
            enabled == 0 ||
            mode != static_cast<uint32_t>(pyrolinkvr::HandTrackingMode::HandsAndControllers)) {
            return;
        }
        const pyrolinkvr::PackedHandState& hand_state = right_ ? pkt.right : pkt.left;
        if ((hand_state.flags & pyrolinkvr::kHandFlagActive) == 0) {
            return;
        }
        if (pkt.sequence == last_hand_packet_seq_ && (now - last_skeleton_update_us_) < kMinSkeletonIntervalUs) {
            return;
        }
        last_hand_packet_seq_ = pkt.sequence;
        last_skeleton_update_us_ = now;

        std::array<vr::VRBoneTransform_t, 31> bones{};
        init_valve_rest_skeleton(bones, right_);

        Quat xr_q[pyrolinkvr::kHandJointCount]{};
        Vec3 xr_p[pyrolinkvr::kHandJointCount]{};
        for (uint32_t j = 0; j < pyrolinkvr::kHandJointCount; ++j) {
            xr_q[j] = unpack_joint_q(hand_state.joints[j]);
            xr_p[j] = {hand_state.joints[j].px, hand_state.joints[j].py, hand_state.joints[j].pz};
        }

        // Valve's OpenVR skeleton uses two distinct local coordinate bases:
        //   - eBone_Wrist (bones[1]): +Z distal, +Y radial (toward thumb), +X dorsal(L)/palmar(R).
        //   - Finger bones (bones[2..25]): +X(L)/-X(R) distal, +Z curl axis.
        const Quat q_wrist_basis = openvr_wrist_basis(right_);
        const Quat q_wrist_basis_inv = q_conj(q_wrist_basis);
        const Quat q_finger_basis = openvr_finger_basis(right_);
        const Quat dev_q = has_last_valid_hand_ ? last_dev_q_ : xr_q[0];
        const Vec3 dev_p = has_last_valid_hand_ ? last_dev_p_ : xr_p[0];
        const Quat dev_inv = q_conj(dev_q);

        if ((hand_state.joints[1].flags & pyrolinkvr::kJointOrientationValid) != 0 &&
            (hand_state.joints[1].flags & pyrolinkvr::kJointPositionValid) != 0) {
            const Vec3 rel_pos = q_rot(dev_inv, {xr_p[1].x - dev_p.x, xr_p[1].y - dev_p.y, xr_p[1].z - dev_p.z});
            const Quat rel_q = q_mul(dev_inv, xr_q[1]);
            const Quat ovr_wrist_q = q_mul(rel_q, q_wrist_basis);
            bones[1].orientation = {ovr_wrist_q.w, ovr_wrist_q.x, ovr_wrist_q.y, ovr_wrist_q.z};
            bones[1].position = {rel_pos.x, rel_pos.y, rel_pos.z, 1.0f};
        }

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
            // Dynamically convert all 26 OpenXR joint orientations (including metacarpals 2, 6, 11, 16, 21)
            // while preserving Valve's rest skeleton positions on bones[2..25] so skinned meshes keep natural proportions.
            if (parent_b == 1) {
                const Quat rel_q_ovr = q_mul(q_mul(q_wrist_basis_inv, q_rel), q_finger_basis);
                bones[b].orientation = {rel_q_ovr.w, rel_q_ovr.x, rel_q_ovr.y, rel_q_ovr.z};
            } else {
                const vr::VRBoneTransform_t fb = to_openvr_finger_bone(q_rel, {0.0f, 0.0f, 0.0f}, right_);
                bones[b].orientation = fb.orientation;
            }
        }

        populate_aux_tip_bones(bones);
        {
            constexpr int kAuxTipXr[5] = {5, 10, 15, 20, 25};
            constexpr int kAuxDistalXr[5] = {4, 9, 14, 19, 24};
            for (int i = 0; i < 5; ++i) {
                const int b = 26 + i;
                if ((hand_state.joints[kAuxTipXr[i]].flags & pyrolinkvr::kJointPositionValid) != 0 &&
                    (hand_state.joints[kAuxDistalXr[i]].flags & pyrolinkvr::kJointOrientationValid) != 0) {
                    const Vec3 tip_rel = q_rot(dev_inv, {
                        xr_p[kAuxTipXr[i]].x - dev_p.x,
                        xr_p[kAuxTipXr[i]].y - dev_p.y,
                        xr_p[kAuxTipXr[i]].z - dev_p.z,
                    });
                    const Quat dist_ovr_q = q_mul(xr_q[kAuxDistalXr[i]], q_finger_basis);
                    const Quat tip_q = q_norm(q_mul(dev_inv, dist_ovr_q));
                    bones[b].orientation = {tip_q.w, tip_q.x, tip_q.y, tip_q.z};
                    bones[b].position = {tip_rel.x, tip_rel.y, tip_rel.z, 1.0f};
                }
            }
        }
        sanitize_skeleton_bones(bones);

        {
            std::lock_guard<std::mutex> lock(skeleton_mu_);
            pending_skeleton_ = bones;
        }
        skeleton_dirty_.store(true, std::memory_order_release);

        // Compute pinch (thumb tip 5 <-> index tip 10) and grip (middle/ring/pinky tips 15/20/25 <-> palm 0).
        auto set_bool = [&](vr::VRInputComponentHandle_t h, bool v) {
            if (h != vr::k_ulInvalidInputComponentHandle) vr::VRDriverInput()->UpdateBooleanComponent(h, v, 0.0);
        };
        auto set_scalar = [&](vr::VRInputComponentHandle_t h, float v) {
            if (h != vr::k_ulInvalidInputComponentHandle) vr::VRDriverInput()->UpdateScalarComponent(h, v, 0.0);
        };
        auto joint_dist = [&](int a, int b) -> float {
            const float dx = xr_p[a].x - xr_p[b].x;
            const float dy = xr_p[a].y - xr_p[b].y;
            const float dz = xr_p[a].z - xr_p[b].z;
            return std::sqrt(dx * dx + dy * dy + dz * dz);
        };

        const bool tips_valid =
            (hand_state.joints[5].flags & pyrolinkvr::kJointPositionValid) != 0 &&
            (hand_state.joints[10].flags & pyrolinkvr::kJointPositionValid) != 0;
        const float tip_dist = tips_valid ? joint_dist(5, 10) : 1.0f;
        const HandTriggerInput trig = ComputeHandTriggerInput(
            hand_state.aim_flags, hand_state.aim_pinch_index, tips_valid, tip_dist);
        set_scalar(trigger_, trig.value);
        set_bool(trigger_touch_, trig.touch);
        set_bool(trigger_click_, trig.click);
        {
            const float grip = ComputeAngularHandGrip(hand_state);
            set_scalar(grip_, grip);
            set_bool(grip_touch_, grip > 0.20f);
            set_bool(grip_click_, grip > 0.80f);
        }
        if (dynamic_aim_pose_supported_ &&
            (hand_state.aim_flags & pyrolinkvr::kHandAimFlagValid) != 0 &&
            vr::VRDriverInput()) {
            const Quat aim_q = q_norm({
                static_cast<float>(hand_state.aim_qw) / 32767.0f,
                static_cast<float>(hand_state.aim_qx) / 32767.0f,
                static_cast<float>(hand_state.aim_qy) / 32767.0f,
                static_cast<float>(hand_state.aim_qz) / 32767.0f,
            });
            const Vec3 aim_p{
                hand_state.aim_px,
                hand_state.aim_py,
                hand_state.aim_pz,
            };
            const Quat dev_q_inv = q_conj(dev_q);
            const Quat q_offset = q_norm(q_mul(dev_q_inv, aim_q));
            const Vec3 dp{
                aim_p.x - last_dev_p_.x,
                aim_p.y - last_dev_p_.y,
                aim_p.z - last_dev_p_.z,
            };
            const Vec3 p_offset = q_rot(dev_q_inv, dp);
            const vr::HmdMatrix34_t aim_mat = QuatPosToMatrix34(q_offset, p_offset);
            if (tip_pose_handle_ != vr::k_ulInvalidInputComponentHandle) {
                vr::VRDriverInput()->UpdatePoseComponent(tip_pose_handle_, &aim_mat, 0.0);
            }
        }
        if (handmodel_pose_handle_ != vr::k_ulInvalidInputComponentHandle &&
            (hand_state.joints[0].flags & pyrolinkvr::kJointPositionValid) != 0 &&
            (hand_state.joints[0].flags & pyrolinkvr::kJointOrientationValid) != 0 &&
            vr::VRDriverInput()) {
            const Quat palm_q = unpack_joint_q(hand_state.joints[0]);
            const Vec3 palm_p{
                hand_state.joints[0].px,
                hand_state.joints[0].py,
                hand_state.joints[0].pz,
            };
            // Convert XR_HAND_JOINT_PALM_EXT (+Y dorsal) to XR_EXT_palm_pose (+Y thumb-up, +X right):
            // Rz(-90 deg) for left hand, Rz(+90 deg) for right hand.
            constexpr float kInvSqrt2 = 0.70710678118654752440f;
            const Quat q_palm_to_ext = right_
                ? Quat{kInvSqrt2, 0.0f, 0.0f, +kInvSqrt2}
                : Quat{kInvSqrt2, 0.0f, 0.0f, -kInvSqrt2};
            const Quat xr_palm_ext_q = q_norm(q_mul(palm_q, q_palm_to_ext));
            const Quat dev_q_inv = q_conj(dev_q);
            const Quat q_hm = q_norm(q_mul(dev_q_inv, xr_palm_ext_q));
            const Vec3 p_hm = q_rot(dev_q_inv, {
                palm_p.x - last_dev_p_.x,
                palm_p.y - last_dev_p_.y,
                palm_p.z - last_dev_p_.z,
            });
            const vr::HmdMatrix34_t hm_mat = QuatPosToMatrix34(q_hm, p_hm);
            vr::VRDriverInput()->UpdatePoseComponent(handmodel_pose_handle_, &hm_mat, 0.0);
        }
    }

    // Must only be called on SteamVR's RunFrame() main thread.
    void FlushPendingSkeleton() {
        if (skeleton_ == vr::k_ulInvalidInputComponentHandle) return;
        if (!skeleton_dirty_.exchange(false, std::memory_order_acq_rel)) return;

        std::array<vr::VRBoneTransform_t, 31> local{};
        {
            std::lock_guard<std::mutex> lock(skeleton_mu_);
            local = pending_skeleton_;
        }
        sanitize_skeleton_bones(local);

        const vr::EVRInputError err_with = vr::VRDriverInput()->UpdateSkeletonComponent(
            skeleton_, vr::VRSkeletalMotionRange_WithController,
            local.data(), static_cast<uint32_t>(local.size()));
        const vr::EVRInputError err_without = vr::VRDriverInput()->UpdateSkeletonComponent(
            skeleton_, vr::VRSkeletalMotionRange_WithoutController,
            local.data(), static_cast<uint32_t>(local.size()));
        if (!logged_first_flush_) {
            logged_first_flush_ = true;
            std::ostringstream text;
            text << "hand tracker " << (right_ ? "right" : "left")
                 << " first skeleton flush: with_ctrl_err=" << static_cast<int>(err_with)
                 << " without_ctrl_err=" << static_cast<int>(err_without);
            log(text.str());
        }
    }

private:
    struct Quat { float w, x, y, z; };
    struct Vec3 { float x, y, z; };

    bool right_;
    PoseState* pose_;
    uint32_t object_id_ = vr::k_unTrackedDeviceIndexInvalid;
    vr::VRInputComponentHandle_t system_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t system_touch_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t trigger_click_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t trigger_touch_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t trigger_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t grip_click_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t grip_touch_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t grip_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t haptic_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t skeleton_ = vr::k_ulInvalidInputComponentHandle;
    DeviceSpecs specs_{};
    ControllerPoseManifest manifest_{};
    PoseComponentLocal anchor_in_device_{};
    vr::VRInputComponentHandle_t grip_pose_handle_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t handgrip_pose_handle_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t openxr_grip_handle_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t openxr_aim_handle_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t handmodel_pose_handle_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t openxr_pinch_handle_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t openxr_poke_handle_ = vr::k_ulInvalidInputComponentHandle;
    vr::VRInputComponentHandle_t tip_pose_handle_ = vr::k_ulInvalidInputComponentHandle;
    bool dynamic_aim_pose_supported_ = false;

    struct HandTriggerInput {
        float value = 0.0f;
        bool touch = false;
        bool click = false;
    };

    static HandTriggerInput ComputeHandTriggerInput(
        uint8_t aim_flags,
        uint8_t aim_pinch_index,
        bool tip_joints_valid,
        float thumb_index_tip_dist_m) {
        HandTriggerInput out{};
        const bool aim_supported = (aim_flags & pyrolinkvr::kHandAimFlagSupported) != 0;
        const bool aim_valid     = (aim_flags & pyrolinkvr::kHandAimFlagValid) != 0;

        if (aim_valid) {
            out.value = static_cast<float>(aim_pinch_index) / 255.0f;
            out.touch = out.value > 0.10f;
            out.click = ((aim_flags & pyrolinkvr::kHandAimFlagIndexPinching) != 0) || (out.value >= 0.85f);
            return out;
        }
        if (aim_supported) {
            // Runtime supports XR_FB_hand_tracking_aim, but hand is lowered/outside aim cone.
            // Never fall back to raw fingertip distance (prevents resting-hand phantom clicks).
            return out;
        }
        if (tip_joints_valid) {
            const float norm = (0.055f - thumb_index_tip_dist_m) / 0.035f;
            out.value = std::clamp(norm, 0.0f, 1.0f);
            out.touch = out.value > 0.15f;
            out.click = out.value >= 0.80f;
        }
        return out;
    }

    static float ComputeAngularHandGrip(const pyrolinkvr::PackedHandState& hs) {
        constexpr int kFingerRoots[3] = {11, 16, 21};
        float total_curl = 0.0f;
        int valid_fingers = 0;
        for (int f = 0; f < 3; ++f) {
            const int m = kFingerRoots[f];
            const int p = m + 1;
            const int d = m + 2;
            const int t = m + 3;
            auto valid_q = [&](int idx) {
                return (hs.joints[idx].flags & pyrolinkvr::kJointOrientationValid) != 0;
            };
            if (!valid_q(m) || !valid_q(p) || !valid_q(d) || !valid_q(t)) continue;
            auto angle_between = [&](int a, int b) -> float {
                const Quat qa = unpack_joint_q(hs.joints[a]);
                const Quat qb = unpack_joint_q(hs.joints[b]);
                const Vec3 fa = q_rot(qa, {0.0f, 0.0f, -1.0f});
                const Vec3 fb = q_rot(qb, {0.0f, 0.0f, -1.0f});
                const float dot = std::clamp(fa.x * fb.x + fa.y * fb.y + fa.z * fb.z, -1.0f, 1.0f);
                return std::acos(dot);
            };
            const float finger_rad = angle_between(m, p) + angle_between(p, d) + angle_between(d, t);
            total_curl += std::clamp((finger_rad - 0.55f) / 2.60f, 0.0f, 1.0f);
            ++valid_fingers;
        }
        return (valid_fingers > 0) ? (total_curl / static_cast<float>(valid_fingers)) : 0.0f;
    }

    static vr::HmdMatrix34_t QuatPosToMatrix34(const Quat& q, const Vec3& p) {
        const float xx = q.x * q.x, yy = q.y * q.y, zz = q.z * q.z;
        const float xy = q.x * q.y, xz = q.x * q.z, yz = q.y * q.z;
        const float wx = q.w * q.x, wy = q.w * q.y, wz = q.w * q.z;
        vr::HmdMatrix34_t m{};
        m.m[0][0] = 1.0f - 2.0f * (yy + zz);
        m.m[0][1] = 2.0f * (xy - wz);
        m.m[0][2] = 2.0f * (xz + wy);
        m.m[0][3] = p.x;
        m.m[1][0] = 2.0f * (xy + wz);
        m.m[1][1] = 1.0f - 2.0f * (xx + zz);
        m.m[1][2] = 2.0f * (yz - wx);
        m.m[1][3] = p.y;
        m.m[2][0] = 2.0f * (xz - wy);
        m.m[2][1] = 2.0f * (yz + wx);
        m.m[2][2] = 1.0f - 2.0f * (xx + yy);
        m.m[2][3] = p.z;
        return m;
    }

    SharedMemoryRegion hand_shm_;
    const pyrolinkvr::HandTrackingSharedMemory* hand_view_ = nullptr;
    uint64_t cached_shm_seq_ = 0;
    int64_t cached_shm_ts_ = 0;
    uint32_t cached_shm_enabled_ = 0;
    uint32_t cached_shm_mode_ = 0;
    pyrolinkvr::HandTrackingPacket cached_shm_pkt_{};
    uint64_t last_hand_open_ms_ = 0;
    uint64_t last_skeleton_update_us_ = 0;
    uint64_t last_valid_hand_us_ = 0;
    uint64_t optical_since_us_ = 0;
    uint64_t last_role_switch_us_ = 0;
    uint32_t last_hand_packet_seq_ = 0;
    Quat last_dev_q_{1.0f, 0.0f, 0.0f, 0.0f};
    Vec3 last_dev_p_{0.0f, 0.0f, 0.0f};
    Vec3 last_palm_p_{0.0f, 0.0f, 0.0f};
    bool has_last_valid_hand_ = false;
    bool hand_active_ = false;
    bool was_connected_ = false;
    GripTransform grip_transform_{};
    // Tier-1 live runtime calibration learned whenever controller-assisted hand tracking
    // and physical controller grip pose are both valid (headset-agnostic).
    const char* anchor_name_ = "identity";
    Quat cal_q_palm_to_grip_{1.0f, 0.0f, 0.0f, 0.0f};
    Vec3 cal_p_palm_to_grip_{0.0f, 0.0f, 0.0f};
    bool logged_first_flush_ = false;
    std::mutex skeleton_mu_;
    std::array<vr::VRBoneTransform_t, 31> pending_skeleton_{};
    std::atomic<bool> skeleton_dirty_{false};

    static constexpr int kSteamVrParentBone[31] = {
        -1, 0,
        1, 2, 3, 4,
        1, 6, 7, 8, 9,
        1, 11, 12, 13, 14,
        1, 16, 17, 18, 19,
        1, 21, 22, 23, 24,
        0, 0, 0, 0, 0,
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

    static void sanitize_skeleton_bones(std::array<vr::VRBoneTransform_t, 31>& bones) {
        for (auto& b : bones) {
            for (int k = 0; k < 3; ++k) {
                if (!std::isfinite(b.position.v[k])) b.position.v[k] = 0.0f;
            }
            b.position.v[3] = 1.0f;
            const float w = b.orientation.w, x = b.orientation.x, y = b.orientation.y, z = b.orientation.z;
            if (!std::isfinite(w) || !std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z)) {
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

public:
    static void ConvertPlhtToValveSkeleton(
        const pyrolinkvr::PackedHandState& hand_state,
        bool is_right,
        vr::VRBoneTransform_t out_bones[31]) {
        std::array<vr::VRBoneTransform_t, 31> bones{};
        init_valve_rest_skeleton(bones, is_right);

        Quat xr_q[pyrolinkvr::kHandJointCount]{};
        Vec3 xr_p[pyrolinkvr::kHandJointCount]{};
        for (uint32_t j = 0; j < pyrolinkvr::kHandJointCount; ++j) {
            xr_q[j] = unpack_joint_q(hand_state.joints[j]);
            xr_p[j] = {hand_state.joints[j].px, hand_state.joints[j].py, hand_state.joints[j].pz};
        }

        const Quat q_wrist_basis = openvr_wrist_basis(is_right);
        const Quat q_wrist_basis_inv = q_conj(q_wrist_basis);
        const Quat q_finger_basis = openvr_finger_basis(is_right);
        const Quat dev_q = xr_q[0];
        const Vec3 dev_p = xr_p[0];
        const Quat dev_inv = q_conj(dev_q);

        if ((hand_state.joints[1].flags & pyrolinkvr::kJointOrientationValid) != 0 &&
            (hand_state.joints[1].flags & pyrolinkvr::kJointPositionValid) != 0) {
            const Vec3 rel_pos = q_rot(dev_inv, {xr_p[1].x - dev_p.x, xr_p[1].y - dev_p.y, xr_p[1].z - dev_p.z});
            const Quat rel_q = q_mul(dev_inv, xr_q[1]);
            const Quat ovr_wrist_q = q_mul(rel_q, q_wrist_basis);
            bones[1].orientation = {ovr_wrist_q.w, ovr_wrist_q.x, ovr_wrist_q.y, ovr_wrist_q.z};
            bones[1].position = {rel_pos.x, rel_pos.y, rel_pos.z, 1.0f};
        }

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
            if (parent_b == 1) {
                const Quat rel_q_ovr = q_mul(q_mul(q_wrist_basis_inv, q_rel), q_finger_basis);
                bones[b].orientation = {rel_q_ovr.w, rel_q_ovr.x, rel_q_ovr.y, rel_q_ovr.z};
            } else {
                const vr::VRBoneTransform_t fb = to_openvr_finger_bone(q_rel, {0.0f, 0.0f, 0.0f}, is_right);
                bones[b].orientation = fb.orientation;
            }
        }

        populate_aux_tip_bones(bones);
        {
            constexpr int kAuxTipXr[5] = {5, 10, 15, 20, 25};
            constexpr int kAuxDistalXr[5] = {4, 9, 14, 19, 24};
            for (int i = 0; i < 5; ++i) {
                const int b = 26 + i;
                if ((hand_state.joints[kAuxTipXr[i]].flags & pyrolinkvr::kJointPositionValid) != 0 &&
                    (hand_state.joints[kAuxDistalXr[i]].flags & pyrolinkvr::kJointOrientationValid) != 0) {
                    const Vec3 tip_rel = q_rot(dev_inv, {
                        xr_p[kAuxTipXr[i]].x - dev_p.x,
                        xr_p[kAuxTipXr[i]].y - dev_p.y,
                        xr_p[kAuxTipXr[i]].z - dev_p.z,
                    });
                    const Quat dist_ovr_q = q_mul(xr_q[kAuxDistalXr[i]], q_finger_basis);
                    const Quat tip_q = q_norm(q_mul(dev_inv, dist_ovr_q));
                    bones[b].orientation = {tip_q.w, tip_q.x, tip_q.y, tip_q.z};
                    bones[b].position = {tip_rel.x, tip_rel.y, tip_rel.z, 1.0f};
                }
            }
        }
        sanitize_skeleton_bones(bones);
        std::memcpy(out_bones, bones.data(), sizeof(vr::VRBoneTransform_t) * 31);
    }

private:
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

    // Transforms a vector from OpenVR eBone_Wrist local space (+Z distal, +Y radial,
    // +X dorsal(L)/palmar(R)) into OpenXR joint local space (-Z distal, +Y dorsal,
    // +X radial(L)/ulnar(R)). Verified against kValveHandRestLeft/Right.
    static Quat openvr_wrist_basis(bool is_right) {
        constexpr float kInvSqrt2 = 0.7071067811865475f;
        return is_right ? Quat{0.0f, -kInvSqrt2, +kInvSqrt2, 0.0f}
                        : Quat{0.0f, +kInvSqrt2, +kInvSqrt2, 0.0f};
    }

    // Transforms a vector from OpenVR finger bone local space (+X(L)/-X(R) distal, +Z curl)
    // into OpenXR joint local space.
    static Quat openvr_finger_basis(bool is_right) {
        constexpr float kInvSqrt2 = 0.7071067811865475f;
        return is_right ? Quat{kInvSqrt2, 0.0f, -kInvSqrt2, 0.0f}
                        : Quat{0.0f, kInvSqrt2, 0.0f, -kInvSqrt2};
    }

    static void populate_aux_tip_bones(std::array<vr::VRBoneTransform_t, 31>& bones) {
        static constexpr int kDistalBone[5] = {4, 9, 14, 19, 24};
        Quat world_q[26]{};
        Vec3 world_p[26]{};
        world_q[0] = {1.0f, 0.0f, 0.0f, 0.0f};
        world_p[0] = {0.0f, 0.0f, 0.0f};
        for (int i = 1; i < 26; ++i) {
            const int p = kSteamVrParentBone[i];
            const Quat lq = {bones[i].orientation.w, bones[i].orientation.x,
                             bones[i].orientation.y, bones[i].orientation.z};
            const Vec3 lp = {bones[i].position.v[0], bones[i].position.v[1], bones[i].position.v[2]};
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

    static void init_valve_rest_skeleton(std::array<vr::VRBoneTransform_t, 31>& bones, bool is_right) {
        bones = is_right ? kValveHandRestRight : kValveHandRestLeft;
        bones[0].position = {0.0f, 0.0f, 0.0f, 1.0f};
        bones[0].orientation = {1.0f, 0.0f, 0.0f, 0.0f};
        bones[1].position = {0.0f, -0.02f, 0.08f, 1.0f};
        bones[1].orientation = {0.0f, 0.0f, 1.0f, 0.0f};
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
        static const int64_t qpc_freq = []() {
            LARGE_INTEGER f{};
            QueryPerformanceFrequency(&f);
            return static_cast<int64_t>(f.QuadPart);
        }();
        LARGE_INTEGER now_qpc{};
        QueryPerformanceCounter(&now_qpc);
        auto is_stale = [&](int64_t ts) {
            return qpc_freq > 0 && now_qpc.QuadPart > ts &&
                   double(now_qpc.QuadPart - ts) / double(qpc_freq) > 0.48;
        };
#else
        struct timespec mono_ts{};
        ::clock_gettime(CLOCK_MONOTONIC, &mono_ts);
        const int64_t now_mono_ns =
            static_cast<int64_t>(mono_ts.tv_sec) * 1000000000LL + static_cast<int64_t>(mono_ts.tv_nsec);
        auto is_stale = [&](int64_t ts) {
            return now_mono_ns > ts && double(now_mono_ns - ts) / 1000000000.0 > 0.48;
        };
#endif

        // Sequence-cached fast path: skip copying the 1,176-byte HandTrackingPacket on the
        // 400-500 Hz pose loop whenever the writer sequence has not advanced.
        const uint64_t cur_seq = hand_view_->sequence;
        if (cur_seq != 0 && (cur_seq & 1u) == 0 && cur_seq == cached_shm_seq_) {
            out_enabled = cached_shm_enabled_;
            out_mode = cached_shm_mode_;
            if (cached_shm_enabled_ == 0 || cached_shm_ts_ == 0 || is_stale(cached_shm_ts_)) {
                return false;
            }
            out_pkt = cached_shm_pkt_;
            return true;
        }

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
            const uint32_t hand_color = hand_view_->void_hand_color;
            pyrolinkvr::HandTrackingPacket pkt = hand_view_->packet;
            memory_barrier();
            const uint64_t s2 = hand_view_->sequence;
            if (s1 != s2) {
                std::this_thread::yield();
                continue;
            }
            if (pose_) {
                pose_->void_hand_color.store(hand_color, std::memory_order_relaxed);
            }

            cached_shm_seq_ = s1;
            cached_shm_ts_ = ts;
            cached_shm_enabled_ = en;
            cached_shm_mode_ = mode;
            cached_shm_pkt_ = pkt;

            out_enabled = en;
            out_mode = mode;
            if (en == 0 || ts == 0 || pkt.magic != pyrolinkvr::kHandTrackingMagic ||
                pkt.version != pyrolinkvr::kHandTrackingVersion || is_stale(ts)) {
                return false;
            }
            out_pkt = pkt;
            return true;
        }
        return false;
    }
};

// Populates out_bones[0..30] from a 26-joint PLHT hand sample.
// Caller can preserve out_bones[0..1] (root/wrist) when splicing onto a Lighthouse controller.
inline void ConvertPlhtToValveSkeleton(
    const pyrolinkvr::PackedHandState& sample,
    bool is_right_hand,
    vr::VRBoneTransform_t out_bones[31]) {
    HandTrackerDevice::ConvertPlhtToValveSkeleton(sample, is_right_hand, out_bones);
}

} // namespace pyrolinkvr::bridge
