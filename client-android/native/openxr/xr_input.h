#pragma once

#include "device_traits.h"
#include "tracking/tracking_uplink.h"

#include <openxr/openxr.h>
#include <cstdint>
#include <string>

namespace pyrolinkvr {

struct XrHandState {
    float grip_position[3] = {0, 0, 0};
    float grip_orientation[4] = {0, 0, 0, 1};
    float aim_position[3] = {0, 0, 0};
    float aim_orientation[4] = {0, 0, 0, 1};
    float linear_velocity[3] = {0, 0, 0};
    float angular_velocity[3] = {0, 0, 0};
    uint32_t buttons = 0;
    float trigger = 0.0f;
    float squeeze = 0.0f;
    float thumbstick_x = 0.0f;
    float thumbstick_y = 0.0f;
    bool active = false;
};

class XrInputManager {
public:
    bool Init(XrInstance instance, XrSession session, const DeviceTraits& traits,
              bool supports_eye_gaze, bool enable_valve_frame_controller, std::string& error);
    void SyncActions();
    void Read(XrSpace reference_space, XrSpace view_space, XrTime display_time,
              float floor_height_offset, bool& have_gaze_out, XrPosef& gaze_pose_out,
              FaceEyeSample& face_eye_out);
    bool ReadGaze(XrSpace view_space, XrTime display_time, bool& have_gaze_out, XrPosef& gaze_pose_out);
    void ApplyHaptic(int hand, float duration_s, float frequency_hz, float amplitude);
    std::string QueryActiveInteractionProfile() const;
    void Shutdown();

    const XrHandState& hand(int index) const { return hands_[index]; }
    bool is_attached() const { return actions_attached_; }

private:
    XrInstance instance_ = XR_NULL_HANDLE;
    XrSession session_ = XR_NULL_HANDLE;
    XrActionSet action_set_ = XR_NULL_HANDLE;
    XrAction pose_action_ = XR_NULL_HANDLE;
    XrAction aim_action_ = XR_NULL_HANDLE;
    XrAction select_action_ = XR_NULL_HANDLE;
    XrAction primary_action_ = XR_NULL_HANDLE;
    XrAction secondary_action_ = XR_NULL_HANDLE;
    XrAction primary_touch_action_ = XR_NULL_HANDLE;
    XrAction secondary_touch_action_ = XR_NULL_HANDLE;
    XrAction menu_action_ = XR_NULL_HANDLE;
    XrAction system_action_ = XR_NULL_HANDLE;
    XrAction thumbstick_click_action_ = XR_NULL_HANDLE;
    XrAction thumbstick_touch_action_ = XR_NULL_HANDLE;
    XrAction trigger_touch_action_ = XR_NULL_HANDLE;
    XrAction trigger_action_ = XR_NULL_HANDLE;
    XrAction squeeze_action_ = XR_NULL_HANDLE;
    XrAction thumbstick_action_ = XR_NULL_HANDLE;
    XrAction haptic_action_ = XR_NULL_HANDLE;
    // Steam Frame asymmetric controller extras (optional, only bound when runtime exposes extension).
    XrAction frame_right_x_action_ = XR_NULL_HANDLE;
    XrAction frame_right_y_action_ = XR_NULL_HANDLE;
    XrAction frame_right_x_touch_action_ = XR_NULL_HANDLE;
    XrAction frame_right_y_touch_action_ = XR_NULL_HANDLE;
    XrAction frame_right_menu_action_ = XR_NULL_HANDLE;
    XrAction frame_bumper_action_ = XR_NULL_HANDLE;
    XrAction frame_dpad_up_action_ = XR_NULL_HANDLE;
    XrAction frame_dpad_down_action_ = XR_NULL_HANDLE;
    XrAction frame_dpad_left_action_ = XR_NULL_HANDLE;
    XrAction frame_dpad_right_action_ = XR_NULL_HANDLE;
    XrAction frame_dpad_up_touch_action_ = XR_NULL_HANDLE;
    XrAction frame_dpad_down_touch_action_ = XR_NULL_HANDLE;
    XrAction frame_dpad_left_touch_action_ = XR_NULL_HANDLE;
    XrAction frame_dpad_right_touch_action_ = XR_NULL_HANDLE;
    XrAction gaze_action_ = XR_NULL_HANDLE;
    XrSpace gaze_space_ = XR_NULL_HANDLE;
    XrSpace grip_spaces_[2] = {XR_NULL_HANDLE, XR_NULL_HANDLE};
    XrSpace aim_spaces_[2] = {XR_NULL_HANDLE, XR_NULL_HANDLE};
    XrPath hand_paths_[2] = {XR_NULL_PATH, XR_NULL_PATH};
    XrHandState hands_[2]{};
    bool actions_attached_ = false;
    bool logged_sync_ = false;
    bool logged_hands_ = false;
    bool logged_gaze_ = false;
    bool enable_gaze_blink_hold_ = false;
    bool has_last_valid_gaze_ = false;
    XrPosef last_valid_gaze_pose_{};
    XrTime last_valid_gaze_time_ = 0;
    uint64_t gaze_ok_count_ = 0;
    uint64_t gaze_hold_count_ = 0;
    uint64_t gaze_reject_count_ = 0;
    uint64_t gaze_miss_count_ = 0;
    XrSpaceLocationFlags gaze_last_flags_ = 0;
    XrTime gaze_diag_last_log_time_ = 0;
};

} // namespace pyrolinkvr
