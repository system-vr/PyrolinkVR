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
#include "openvr_hand_skeleton_ref.h"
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
    HandTrackerDevice(bool right, PoseState* pose) : right_(right), pose_(pose) {}

    vr::EVRInitError Activate(uint32_t object_id) override {
        object_id_ = object_id;
        const vr::PropertyContainerHandle_t c = vr::VRProperties()->TrackedDeviceToPropertyContainer(object_id);
        const char* side = right_ ? "right" : "left";

        vr::VRProperties()->SetStringProperty(c, vr::Prop_ModelNumber_String,
                                              right_ ? "PyrolinkVR Hand Tracker (Right Hand)"
                                                     : "PyrolinkVR Hand Tracker (Left Hand)");
        vr::VRProperties()->SetStringProperty(c, vr::Prop_SerialNumber_String,
                                              right_ ? "PLVR-HAND-R" : "PLVR-HAND-L");
        vr::VRProperties()->SetStringProperty(c, vr::Prop_TrackingSystemName_String, "pyrolinkvr");
        vr::VRProperties()->SetStringProperty(c, vr::Prop_ManufacturerName_String, "PyrolinkVR");
        vr::VRProperties()->SetStringProperty(c, vr::Prop_RenderModelName_String, "");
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
        vr::VRProperties()->SetUint64Property(c, vr::Prop_CurrentUniverseId_Uint64, kUniverseId);

        auto boolean = [&](const char* path, vr::VRInputComponentHandle_t& handle) {
            vr::VRDriverInput()->CreateBooleanComponent(c, path, &handle);
        };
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
        pose_->bare_hand_active[right_ ? 1 : 0].store(false, std::memory_order_release);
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
        const bool ctrl_touched = cs.active && (cs.buttons != 0 || cs.trigger > 0.05f || cs.grip > 0.05f);

        const uint64_t now = now_us();
        pyrolinkvr::HandTrackingPacket pkt{};
        uint32_t enabled = 0;
        uint32_t mode = 0;
        bool fresh_optical = false;
        bool controller_hand = false;

        if (!ctrl_touched &&
            read_hand_shm(pkt, enabled, mode) &&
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
            // and never when kHandFlagController or a controller input is active.
            if (is_active && !controller_hand && (is_optical || !cs.active) &&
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
                last_valid_hand_us_ = now;
                has_last_valid_hand_ = true;
                fresh_optical = true;
            }
        }

        // Immediately release bare-hand takeover if the user picks up or touches a controller.
        if (ctrl_touched || controller_hand) {
            has_last_valid_hand_ = false;
        }

        // 2.0 s grace hold across brief optical occlusions.
        constexpr uint64_t kGraceHoldUs = 2'000'000ULL;
        const bool within_grace = has_last_valid_hand_ && (now - last_valid_hand_us_) <= kGraceHoldUs;
        const bool connected = fresh_optical || within_grace;
        pose_->bare_hand_active[side_idx].store(connected, std::memory_order_release);

        if (connected != was_connected_) {
            was_connected_ = connected;
            log(std::string("hand tracker ") + (right_ ? "right" : "left") +
                (connected ? ": CONNECTED (bare hand takeover)" : ": DISCONNECTED (controller active)"));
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

        const Quat wrist_fix = openvr_wrist_fix(right_);
        const Quat dev_q = has_last_valid_hand_ ? last_dev_q_ : xr_q[1];
        const Vec3 dev_p = has_last_valid_hand_ ? last_dev_p_ : xr_p[1];
        const Quat dev_inv = q_conj(dev_q);

        if ((hand_state.joints[1].flags & pyrolinkvr::kJointOrientationValid) != 0 &&
            (hand_state.joints[1].flags & pyrolinkvr::kJointPositionValid) != 0) {
            const Vec3 rel_pos = q_rot(dev_inv, {xr_p[1].x - dev_p.x, xr_p[1].y - dev_p.y, xr_p[1].z - dev_p.z});
            const Quat rel_q = q_mul(dev_inv, xr_q[1]);
            const Quat ovr_wrist_q = q_mul(rel_q, wrist_fix);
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
            const int xr_j = kXrForSteamVr[b];
            const int xr_p_idx = kXrForSteamVr[kSteamVrParentBone[b]];
            if (xr_j < 0 || xr_p_idx < 0) continue;
            if ((hand_state.joints[xr_j].flags & pyrolinkvr::kJointOrientationValid) == 0 ||
                (hand_state.joints[xr_p_idx].flags & pyrolinkvr::kJointOrientationValid) == 0) {
                continue;
            }
            const Quat q_p_inv = q_conj(xr_q[xr_p_idx]);
            const Quat q_rel = q_mul(q_p_inv, xr_q[xr_j]);
            const Vec3 p_rel = q_rot(q_p_inv, {
                xr_p[xr_j].x - xr_p[xr_p_idx].x,
                xr_p[xr_j].y - xr_p[xr_p_idx].y,
                xr_p[xr_j].z - xr_p[xr_p_idx].z,
            });
            bones[b] = to_openvr_finger_bone(q_rel, p_rel, right_);
        }

        populate_aux_tip_bones(bones);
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

        if ((hand_state.joints[5].flags & pyrolinkvr::kJointPositionValid) != 0 &&
            (hand_state.joints[10].flags & pyrolinkvr::kJointPositionValid) != 0) {
            const float pinch = std::clamp((0.055f - joint_dist(5, 10)) / 0.035f, 0.0f, 1.0f);
            set_scalar(trigger_, pinch);
            set_bool(trigger_touch_, pinch > 0.15f);
            set_bool(trigger_click_, pinch > 0.85f);
        }
        if ((hand_state.joints[0].flags & pyrolinkvr::kJointPositionValid) != 0 &&
            (hand_state.joints[15].flags & pyrolinkvr::kJointPositionValid) != 0 &&
            (hand_state.joints[20].flags & pyrolinkvr::kJointPositionValid) != 0) {
            const float avg_d = 0.5f * (joint_dist(0, 15) + joint_dist(0, 20));
            const float grip = std::clamp((0.105f - avg_d) / 0.050f, 0.0f, 1.0f);
            set_scalar(grip_, grip);
            set_bool(grip_touch_, grip > 0.20f);
            set_bool(grip_click_, grip > 0.80f);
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
    vr::VRInputComponentHandle_t skeleton_ = vr::k_ulInvalidInputComponentHandle;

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
    uint32_t last_hand_packet_seq_ = 0;
    Quat last_dev_q_{1.0f, 0.0f, 0.0f, 0.0f};
    Vec3 last_dev_p_{0.0f, 0.0f, 0.0f};
    bool has_last_valid_hand_ = false;
    bool was_connected_ = false;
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

    static Quat openvr_wrist_fix(bool is_right) {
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
            pyrolinkvr::HandTrackingPacket pkt = hand_view_->packet;
            memory_barrier();
            const uint64_t s2 = hand_view_->sequence;
            if (s1 != s2) {
                std::this_thread::yield();
                continue;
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

} // namespace pyrolinkvr::bridge
