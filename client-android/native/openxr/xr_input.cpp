#include "xr_input.h"
#include "log.h"
#include "net/phase_math.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <vector>

namespace pyrolinkvr {

bool XrInputManager::Init(XrInstance instance, XrSession session, const DeviceTraits& traits,
                          bool supports_eye_gaze, bool enable_valve_frame_controller, std::string& error) {
    instance_ = instance;
    session_ = session;
    enable_gaze_blink_hold_ = traits.prefer_ext_eye_gaze;

    XrActionSetCreateInfo asci{XR_TYPE_ACTION_SET_CREATE_INFO};
    strncpy(asci.actionSetName, "streaming", XR_MAX_ACTION_SET_NAME_SIZE);
    strncpy(asci.localizedActionSetName, "Streaming", XR_MAX_LOCALIZED_ACTION_SET_NAME_SIZE);
    XrResult r = xrCreateActionSet(instance_, &asci, &action_set_);
    if (r != XR_SUCCESS) { error = "xrCreateActionSet failed"; return false; }

    xrStringToPath(instance_, "/user/hand/left", &hand_paths_[0]);
    xrStringToPath(instance_, "/user/hand/right", &hand_paths_[1]);

    auto make_action = [&](XrActionType type, const char* name, XrAction& out) -> bool {
        XrActionCreateInfo aci{XR_TYPE_ACTION_CREATE_INFO};
        aci.actionType = type;
        strncpy(aci.actionName, name, XR_MAX_ACTION_NAME_SIZE);
        strncpy(aci.localizedActionName, name, XR_MAX_LOCALIZED_ACTION_NAME_SIZE);
        aci.countSubactionPaths = 2;
        aci.subactionPaths = hand_paths_;
        if (xrCreateAction(action_set_, &aci, &out) != XR_SUCCESS) {
            error = std::string("xrCreateAction(") + name + ") failed";
            return false;
        }
        return true;
    };

    if (!make_action(XR_ACTION_TYPE_POSE_INPUT, "grip_pose", pose_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_POSE_INPUT, "aim_pose", aim_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "select", select_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "primary", primary_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "secondary", secondary_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "primary_touch", primary_touch_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "secondary_touch", secondary_touch_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "menu", menu_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "system", system_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "thumbstick_click", thumbstick_click_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "thumbstick_touch", thumbstick_touch_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "trigger_touch", trigger_touch_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_FLOAT_INPUT, "trigger", trigger_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_FLOAT_INPUT, "squeeze", squeeze_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_VECTOR2F_INPUT, "thumbstick", thumbstick_action_)) return false;
    if (!make_action(XR_ACTION_TYPE_VIBRATION_OUTPUT, "haptic", haptic_action_)) return false;

    if (enable_valve_frame_controller) {
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_right_x", frame_right_x_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_right_y", frame_right_y_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_right_x_touch", frame_right_x_touch_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_right_y_touch", frame_right_y_touch_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_right_menu", frame_right_menu_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_bumper", frame_bumper_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_dpad_up", frame_dpad_up_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_dpad_down", frame_dpad_down_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_dpad_left", frame_dpad_left_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_dpad_right", frame_dpad_right_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_dpad_up_touch", frame_dpad_up_touch_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_dpad_down_touch", frame_dpad_down_touch_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_dpad_left_touch", frame_dpad_left_touch_action_);
        make_action(XR_ACTION_TYPE_BOOLEAN_INPUT, "frame_dpad_right_touch", frame_dpad_right_touch_action_);
    }

    for (int hand = 0; hand < 2; hand++) {
        XrActionSpaceCreateInfo sci{XR_TYPE_ACTION_SPACE_CREATE_INFO};
        sci.action = pose_action_;
        sci.subactionPath = hand_paths_[hand];
        sci.poseInActionSpace = {{0, 0, 0, 1}, {0, 0, 0}};
        if (xrCreateActionSpace(session_, &sci, &grip_spaces_[hand]) != XR_SUCCESS) {
            CLOG("grip space for hand %d unavailable", hand);
        }
        sci.action = aim_action_;
        if (xrCreateActionSpace(session_, &sci, &aim_spaces_[hand]) != XR_SUCCESS) {
            CLOG("aim space for hand %d unavailable", hand);
        }
    }

    struct Binding { XrAction action; const char* suffix; };
    const Binding poses[] = {
        {pose_action_, "input/grip/pose"},
        {aim_action_, "input/aim/pose"},
    };
    const Binding simple_extras[] = {
        {select_action_, "input/select/click"},
        {menu_action_, "input/menu/click"},
    };
    const Binding touch_core[] = {
        {trigger_action_, "input/trigger/value"},
        {squeeze_action_, "input/squeeze/value"},
        {thumbstick_action_, "input/thumbstick"},
        {thumbstick_click_action_, "input/thumbstick/click"},
    };
    const Binding touch_optional[] = {
        {thumbstick_touch_action_, "input/thumbstick/touch"},
        {trigger_touch_action_, "input/trigger/touch"},
    };

    for (const std::string& profile_str : traits.interaction_profiles) {
        const char* profile = profile_str.c_str();
        const bool is_simple = strstr(profile, "khr/simple_controller") != nullptr;
        if (is_simple && !traits.bind_simple_controller) continue;

        XrPath profile_path = XR_NULL_PATH;
        if (XR_FAILED(xrStringToPath(instance_, profile, &profile_path))) continue;

        for (int rung = 0; rung < 4; rung++) {
            std::vector<XrActionSuggestedBinding> bindings;
            auto add = [&](const Binding& b, const char* hand) {
                const std::string path = std::string(hand) + "/" + b.suffix;
                XrPath p = XR_NULL_PATH;
                if (XR_FAILED(xrStringToPath(instance_, path.c_str(), &p))) return;
                bindings.push_back({b.action, p});
            };
            for (int h = 0; h < 2; h++) {
                const char* hand = h == 0 ? "/user/hand/left" : "/user/hand/right";
                const bool left = h == 0;
                for (const auto& b : poses) add(b, hand);
                if (is_simple) {
                    for (const auto& b : simple_extras) add(b, hand);
                    continue;
                }
                if (rung <= 2) {
                    for (const auto& b : touch_core) add(b, hand);
                    add({haptic_action_, "output/haptic"}, hand);
                } else {
                    add({trigger_action_, "input/trigger/value"}, hand);
                    add({select_action_, "input/trigger/click"}, hand);
                }
                if (rung <= 1) {
                    for (const auto& b : touch_optional) add(b, hand);
                    add({primary_touch_action_, left ? "input/x/touch" : "input/a/touch"}, hand);
                    add({secondary_touch_action_, left ? "input/y/touch" : "input/b/touch"}, hand);
                }
                if (rung <= 2) {
                    add({primary_action_, left ? "input/x/click" : "input/a/click"}, hand);
                    add({secondary_action_, left ? "input/y/click" : "input/b/click"}, hand);
                }
                if (left) {
                    add({menu_action_, "input/menu/click"}, hand);
                    if (rung == 0) add({system_action_, "input/system/click"}, hand);
                }
            }

            XrInteractionProfileSuggestedBinding suggested{XR_TYPE_INTERACTION_PROFILE_SUGGESTED_BINDING};
            suggested.interactionProfile = profile_path;
            suggested.suggestedBindings = bindings.data();
            suggested.countSuggestedBindings = (uint32_t)bindings.size();
            r = xrSuggestInteractionProfileBindings(instance_, &suggested);
            CLOG("  bindings %s rung %d (%u paths): %d", profile, rung, (unsigned)bindings.size(), (int)r);
            if (r == XR_SUCCESS) break;
        }
    }

    if (enable_valve_frame_controller) {
        XrPath frame_profile = XR_NULL_PATH;
        if (xrStringToPath(instance_, "/interaction_profiles/valve/frame_controller_valve", &frame_profile) == XR_SUCCESS) {
            std::vector<XrActionSuggestedBinding> bindings;
            auto bind = [&](XrAction action, const char* path_str) {
                if (action == XR_NULL_HANDLE) return;
                XrPath p = XR_NULL_PATH;
                if (xrStringToPath(instance_, path_str, &p) == XR_SUCCESS) {
                    bindings.push_back({action, p});
                }
            };
            // Common poses & haptics (both hands)
            bind(pose_action_,             "/user/hand/left/input/grip/pose");
            bind(pose_action_,             "/user/hand/right/input/grip/pose");
            bind(aim_action_,              "/user/hand/left/input/aim/pose");
            bind(aim_action_,              "/user/hand/right/input/aim/pose");
            bind(haptic_action_,           "/user/hand/left/output/haptic");
            bind(haptic_action_,           "/user/hand/right/output/haptic");
            // Analog controls & thumbsticks (both hands)
            bind(trigger_action_,          "/user/hand/left/input/trigger/value");
            bind(trigger_action_,          "/user/hand/right/input/trigger/value");
            bind(select_action_,           "/user/hand/left/input/trigger/click");
            bind(select_action_,           "/user/hand/right/input/trigger/click");
            bind(trigger_touch_action_,    "/user/hand/left/input/trigger/touch");
            bind(trigger_touch_action_,    "/user/hand/right/input/trigger/touch");
            bind(squeeze_action_,          "/user/hand/left/input/squeeze/value");
            bind(squeeze_action_,          "/user/hand/right/input/squeeze/value");
            bind(thumbstick_action_,       "/user/hand/left/input/thumbstick");
            bind(thumbstick_action_,       "/user/hand/right/input/thumbstick");
            bind(thumbstick_click_action_, "/user/hand/left/input/thumbstick/click");
            bind(thumbstick_click_action_, "/user/hand/right/input/thumbstick/click");
            bind(thumbstick_touch_action_, "/user/hand/left/input/thumbstick/touch");
            bind(thumbstick_touch_action_, "/user/hand/right/input/thumbstick/touch");
            // Right hand: A, B, X, Y, Menu, Bumper (click + capacitive touch)
            bind(primary_action_,             "/user/hand/right/input/a/click");
            bind(secondary_action_,           "/user/hand/right/input/b/click");
            bind(primary_touch_action_,       "/user/hand/right/input/a/touch");
            bind(secondary_touch_action_,     "/user/hand/right/input/b/touch");
            bind(frame_right_x_action_,       "/user/hand/right/input/x/click");
            bind(frame_right_y_action_,       "/user/hand/right/input/y/click");
            bind(frame_right_x_touch_action_, "/user/hand/right/input/x/touch");
            bind(frame_right_y_touch_action_, "/user/hand/right/input/y/touch");
            bind(frame_right_menu_action_,    "/user/hand/right/input/menu/click");
            bind(frame_bumper_action_,        "/user/hand/right/input/bumper/click");
            // Left hand: View (mapped to Menu), Bumper, D-Pad (click + capacitive touch)
            bind(menu_action_,                "/user/hand/left/input/view/click");
            bind(frame_bumper_action_,        "/user/hand/left/input/bumper/click");
            bind(frame_dpad_up_action_,       "/user/hand/left/input/dpad_up/click");
            bind(frame_dpad_down_action_,     "/user/hand/left/input/dpad_down/click");
            bind(frame_dpad_left_action_,     "/user/hand/left/input/dpad_left/click");
            bind(frame_dpad_right_action_,    "/user/hand/left/input/dpad_right/click");
            bind(frame_dpad_up_touch_action_,    "/user/hand/left/input/dpad_up/touch");
            bind(frame_dpad_down_touch_action_,  "/user/hand/left/input/dpad_down/touch");
            bind(frame_dpad_left_touch_action_,  "/user/hand/left/input/dpad_left/touch");
            bind(frame_dpad_right_touch_action_, "/user/hand/left/input/dpad_right/touch");

            XrInteractionProfileSuggestedBinding suggested{XR_TYPE_INTERACTION_PROFILE_SUGGESTED_BINDING};
            suggested.interactionProfile = frame_profile;
            suggested.suggestedBindings = bindings.data();
            suggested.countSuggestedBindings = (uint32_t)bindings.size();
            XrResult fr = xrSuggestInteractionProfileBindings(instance_, &suggested);
            if (XR_SUCCEEDED(fr)) {
                CLOG("OpenXR: suggested bindings for /interaction_profiles/valve/frame_controller_valve (%u bindings)",
                     (unsigned)bindings.size());
            } else {
                CLOG("OpenXR: frame_controller_valve binding suggestion failed (%d); falling back to Touch", (int)fr);
            }
        }
    }

    if (supports_eye_gaze) {
        XrActionCreateInfo gaci{XR_TYPE_ACTION_CREATE_INFO};
        gaci.actionType = XR_ACTION_TYPE_POSE_INPUT;
        strncpy(gaci.actionName, "eye_gaze", XR_MAX_ACTION_NAME_SIZE);
        strncpy(gaci.localizedActionName, "eye_gaze", XR_MAX_LOCALIZED_ACTION_NAME_SIZE);
        if (xrCreateAction(action_set_, &gaci, &gaze_action_) == XR_SUCCESS) {
            XrActionSpaceCreateInfo gsci{XR_TYPE_ACTION_SPACE_CREATE_INFO};
            gsci.action = gaze_action_;
            gsci.poseInActionSpace = {{0, 0, 0, 1}, {0, 0, 0}};
            if (xrCreateActionSpace(session_, &gsci, &gaze_space_) == XR_SUCCESS) {
                XrPath gaze_profile = XR_NULL_PATH;
                XrPath gaze_pose_path = XR_NULL_PATH;
                if (xrStringToPath(instance_, "/interaction_profiles/ext/eye_gaze_interaction", &gaze_profile) == XR_SUCCESS &&
                    xrStringToPath(instance_, "/user/eyes_ext/input/gaze_ext/pose", &gaze_pose_path) == XR_SUCCESS) {
                    XrActionSuggestedBinding gb{gaze_action_, gaze_pose_path};
                    XrInteractionProfileSuggestedBinding g_suggested{XR_TYPE_INTERACTION_PROFILE_SUGGESTED_BINDING};
                    g_suggested.interactionProfile = gaze_profile;
                    g_suggested.suggestedBindings = &gb;
                    g_suggested.countSuggestedBindings = 1;
                    XrResult gr = xrSuggestInteractionProfileBindings(instance_, &g_suggested);
                    CLOG("  bindings /interaction_profiles/ext/eye_gaze_interaction: %d", (int)gr);
                }
            }
        }
    }

    XrSessionActionSetsAttachInfo attach{XR_TYPE_SESSION_ACTION_SETS_ATTACH_INFO};
    attach.countActionSets = 1;
    attach.actionSets = &action_set_;
    r = xrAttachSessionActionSets(session_, &attach);
    if (r != XR_SUCCESS) {
        error = "xrAttachSessionActionSets failed";
        return false;
    }
    actions_attached_ = true;
    CLOG("input action set created and attached");
    return true;
}

void XrInputManager::SyncActions() {
    if (!actions_attached_ || action_set_ == XR_NULL_HANDLE) return;
    XrActiveActionSet active{action_set_, XR_NULL_PATH};
    XrActionsSyncInfo sync{XR_TYPE_ACTIONS_SYNC_INFO};
    sync.countActiveActionSets = 1;
    sync.activeActionSets = &active;
    const XrResult r = xrSyncActions(session_, &sync);
    if (r != XR_SUCCESS && !logged_sync_) {
        logged_sync_ = true;
        CLOG("xrSyncActions failed: %d", (int)r);
    }
}

void XrInputManager::Read(XrSpace reference_space, XrSpace view_space, XrTime display_time,
                          float floor_height_offset, bool& have_gaze_out, XrPosef& gaze_pose_out,
                          FaceEyeSample& face_eye_out) {
    if (!actions_attached_) return;

    for (int h = 0; h < 2; h++) {
        XrHandState& hand = hands_[h];
        hand.active = false;
        hand.buttons = 0;
        hand.trigger = 0.0f;
        hand.squeeze = 0.0f;
        hand.thumbstick_x = 0.0f;
        hand.thumbstick_y = 0.0f;

        XrSpaceLocation location{XR_TYPE_SPACE_LOCATION};
        XrSpaceVelocity velocity{XR_TYPE_SPACE_VELOCITY};
        location.next = &velocity;
        if (grip_spaces_[h] != XR_NULL_HANDLE &&
            xrLocateSpace(grip_spaces_[h], reference_space, display_time, &location) == XR_SUCCESS &&
            (location.locationFlags & XR_SPACE_LOCATION_POSITION_VALID_BIT) != 0 &&
            (location.locationFlags & XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) != 0) {
            hand.grip_position[0] = location.pose.position.x;
            hand.grip_position[1] = location.pose.position.y + floor_height_offset;
            hand.grip_position[2] = location.pose.position.z;
            hand.grip_orientation[0] = location.pose.orientation.x;
            hand.grip_orientation[1] = location.pose.orientation.y;
            hand.grip_orientation[2] = location.pose.orientation.z;
            hand.grip_orientation[3] = location.pose.orientation.w;
            if ((velocity.velocityFlags & XR_SPACE_VELOCITY_LINEAR_VALID_BIT) != 0) {
                hand.linear_velocity[0] = velocity.linearVelocity.x;
                hand.linear_velocity[1] = velocity.linearVelocity.y;
                hand.linear_velocity[2] = velocity.linearVelocity.z;
            }
            if ((velocity.velocityFlags & XR_SPACE_VELOCITY_ANGULAR_VALID_BIT) != 0) {
                hand.angular_velocity[0] = velocity.angularVelocity.x;
                hand.angular_velocity[1] = velocity.angularVelocity.y;
                hand.angular_velocity[2] = velocity.angularVelocity.z;
            }
            hand.active = true;
        }

        if (aim_spaces_[h] != XR_NULL_HANDLE) {
            XrSpaceLocation aim{XR_TYPE_SPACE_LOCATION};
            if (xrLocateSpace(aim_spaces_[h], reference_space, display_time, &aim) == XR_SUCCESS &&
                (aim.locationFlags & XR_SPACE_LOCATION_POSITION_VALID_BIT) != 0) {
                hand.aim_position[0] = aim.pose.position.x;
                hand.aim_position[1] = aim.pose.position.y + floor_height_offset;
                hand.aim_position[2] = aim.pose.position.z;
                hand.aim_orientation[0] = aim.pose.orientation.x;
                hand.aim_orientation[1] = aim.pose.orientation.y;
                hand.aim_orientation[2] = aim.pose.orientation.z;
                hand.aim_orientation[3] = aim.pose.orientation.w;
            } else {
                std::memcpy(hand.aim_position, hand.grip_position, sizeof(hand.aim_position));
                std::memcpy(hand.aim_orientation, hand.grip_orientation, sizeof(hand.aim_orientation));
            }
        }

        if (!hand.active) continue;

        auto read_bool = [&](XrAction action, uint32_t bit) {
            if (action == XR_NULL_HANDLE) return;
            XrActionStateBoolean state{XR_TYPE_ACTION_STATE_BOOLEAN};
            XrActionStateGetInfo info{XR_TYPE_ACTION_STATE_GET_INFO};
            info.action = action;
            info.subactionPath = hand_paths_[h];
            if (xrGetActionStateBoolean(session_, &info, &state) == XR_SUCCESS &&
                state.isActive && state.currentState) {
                hand.buttons |= bit;
            }
        };
        auto read_float = [&](XrAction action, float& out) {
            if (action == XR_NULL_HANDLE) return;
            XrActionStateFloat state{XR_TYPE_ACTION_STATE_FLOAT};
            XrActionStateGetInfo info{XR_TYPE_ACTION_STATE_GET_INFO};
            info.action = action;
            info.subactionPath = hand_paths_[h];
            if (xrGetActionStateFloat(session_, &info, &state) == XR_SUCCESS && state.isActive) {
                out = state.currentState;
            }
        };

        read_bool(select_action_, kTriggerClick);
        read_bool(primary_action_, kPrimaryClick);
        read_bool(secondary_action_, kSecondaryClick);
        read_bool(menu_action_, kMenuClick);
        read_bool(system_action_, kSystemClick);
        read_bool(thumbstick_click_action_, kThumbstickClick);
        read_bool(thumbstick_touch_action_, kThumbstickTouch);
        read_bool(trigger_touch_action_, kTriggerTouch);
        read_bool(primary_touch_action_, kPrimaryTouch);
        read_bool(secondary_touch_action_, kSecondaryTouch);
        read_float(trigger_action_, hand.trigger);
        read_float(squeeze_action_, hand.squeeze);

        auto read_bool_flag = [&](XrAction action) -> bool {
            if (action == XR_NULL_HANDLE) return false;
            XrActionStateBoolean state{XR_TYPE_ACTION_STATE_BOOLEAN};
            XrActionStateGetInfo info{XR_TYPE_ACTION_STATE_GET_INFO};
            info.action = action;
            info.subactionPath = hand_paths_[h];
            return xrGetActionStateBoolean(session_, &info, &state) == XR_SUCCESS &&
                   state.isActive && state.currentState;
        };
        if (read_bool_flag(frame_bumper_action_) && hand.squeeze < 0.25f) {
            hand.squeeze = 1.0f;
        }
        if (h == 0) {
            // Match Valve's Oculus Touch compatibility mapping:
            // bottom D-pad -> X (Primary), upper three (left/up/right) -> Y (Secondary).
            if (read_bool_flag(frame_dpad_down_action_)) {
                hand.buttons |= kPrimaryClick;
            }
            if (read_bool_flag(frame_dpad_left_action_) ||
                read_bool_flag(frame_dpad_up_action_) ||
                read_bool_flag(frame_dpad_right_action_)) {
                hand.buttons |= kSecondaryClick;
            }
            if (read_bool_flag(frame_dpad_down_touch_action_)) {
                hand.buttons |= kPrimaryTouch;
            }
            if (read_bool_flag(frame_dpad_left_touch_action_) ||
                read_bool_flag(frame_dpad_up_touch_action_) ||
                read_bool_flag(frame_dpad_right_touch_action_)) {
                hand.buttons |= kSecondaryTouch;
            }
        } else {
            if (read_bool_flag(frame_right_menu_action_)) {
                hand.buttons |= kMenuClick;
            }
            if (read_bool_flag(frame_right_x_action_)) {
                hands_[0].buttons |= kPrimaryClick;
            }
            if (read_bool_flag(frame_right_y_action_)) {
                hands_[0].buttons |= kSecondaryClick;
            }
            if (read_bool_flag(frame_right_x_touch_action_)) {
                hands_[0].buttons |= kPrimaryTouch;
            }
            if (read_bool_flag(frame_right_y_touch_action_)) {
                hands_[0].buttons |= kSecondaryTouch;
            }
        }

        if (thumbstick_action_ != XR_NULL_HANDLE) {
            XrActionStateVector2f state{XR_TYPE_ACTION_STATE_VECTOR2F};
            XrActionStateGetInfo info{XR_TYPE_ACTION_STATE_GET_INFO};
            info.action = thumbstick_action_;
            info.subactionPath = hand_paths_[h];
            if (xrGetActionStateVector2f(session_, &info, &state) == XR_SUCCESS && state.isActive) {
                hand.thumbstick_x = state.currentState.x;
                hand.thumbstick_y = state.currentState.y;
            }
        }

        if (!logged_hands_) {
            logged_hands_ = true;
            CLOG("controllers: hand %d active, grip(%.2f,%.2f,%.2f) trigger %.2f stick(%.2f,%.2f) buttons 0x%x",
                 h, hand.grip_position[0], hand.grip_position[1], hand.grip_position[2],
                 hand.trigger, hand.thumbstick_x, hand.thumbstick_y, hand.buttons);
        }
    }

    ReadGaze(view_space, display_time, have_gaze_out, gaze_pose_out);
    if (have_gaze_out) {
        face_eye_out.has_gaze = true;
        face_eye_out.gaze_rot[0] = gaze_pose_out.orientation.x;
        face_eye_out.gaze_rot[1] = gaze_pose_out.orientation.y;
        face_eye_out.gaze_rot[2] = gaze_pose_out.orientation.z;
        face_eye_out.gaze_rot[3] = gaze_pose_out.orientation.w;
    }
}

bool XrInputManager::ReadGaze(XrSpace view_space, XrTime display_time, bool& have_gaze_out, XrPosef& gaze_pose_out) {
    have_gaze_out = false;
    if (!actions_attached_ || gaze_space_ == XR_NULL_HANDLE || view_space == XR_NULL_HANDLE) return false;

    XrSpaceLocation gloc{XR_TYPE_SPACE_LOCATION};
    constexpr XrSpaceLocationFlags kValidTracked =
        XR_SPACE_LOCATION_ORIENTATION_VALID_BIT | XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
    constexpr XrTime kBlinkHoldNs = 200'000'000LL; // 200 ms
    constexpr XrTime kDiagIntervalNs = 10'000'000'000LL; // 10 s

    const XrResult lr = xrLocateSpace(gaze_space_, view_space, display_time, &gloc);
    gaze_last_flags_ = (lr == XR_SUCCESS) ? gloc.locationFlags : 0;
    if (lr == XR_SUCCESS && (gloc.locationFlags & kValidTracked) == kValidTracked) {
        XrPosef candidate = gloc.pose;
        if (!std::isfinite(candidate.position.x)) candidate.position.x = 0.0f;
        if (!std::isfinite(candidate.position.y)) candidate.position.y = 0.0f;
        if (!std::isfinite(candidate.position.z)) candidate.position.z = 0.0f;
        if (SanitizeGazeQuaternion(candidate.orientation.x, candidate.orientation.y,
                                   candidate.orientation.z, candidate.orientation.w)) {
            gaze_pose_out = candidate;
            have_gaze_out = true;
            last_valid_gaze_pose_ = candidate;
            last_valid_gaze_time_ = display_time;
            has_last_valid_gaze_ = true;
            gaze_ok_count_++;
            if (!logged_gaze_) {
                logged_gaze_ = true;
                CLOG("eye tracking: first gaze sample rot(%.3f,%.3f,%.3f,%.3f)",
                     gaze_pose_out.orientation.x, gaze_pose_out.orientation.y,
                     gaze_pose_out.orientation.z, gaze_pose_out.orientation.w);
            }
        } else {
            gaze_reject_count_++;
        }
    }

    if (!have_gaze_out && enable_gaze_blink_hold_ && has_last_valid_gaze_ &&
        display_time >= last_valid_gaze_time_ &&
        (display_time - last_valid_gaze_time_) <= kBlinkHoldNs) {
        gaze_pose_out = last_valid_gaze_pose_;
        have_gaze_out = true;
        gaze_hold_count_++;
    } else if (!have_gaze_out) {
        gaze_miss_count_++;
    }

    if (enable_gaze_blink_hold_ && display_time > 0) {
        if (gaze_diag_last_log_time_ == 0) {
            gaze_diag_last_log_time_ = display_time;
        } else if (display_time - gaze_diag_last_log_time_ >= kDiagIntervalNs) {
            gaze_diag_last_log_time_ = display_time;
            CLOG("eye tracking (ext): ok=%llu hold=%llu reject=%llu miss=%llu last_flags=0x%llx",
                 (unsigned long long)gaze_ok_count_,
                 (unsigned long long)gaze_hold_count_,
                 (unsigned long long)gaze_reject_count_,
                 (unsigned long long)gaze_miss_count_,
                 (unsigned long long)gaze_last_flags_);
        }
    }

    return have_gaze_out;
}

void XrInputManager::ApplyHaptic(int hand, float duration_s, float frequency_hz, float amplitude) {
    if (!actions_attached_ || haptic_action_ == XR_NULL_HANDLE || (hand != 0 && hand != 1)) return;
    if (amplitude <= 0.0f || duration_s <= 0.0f) return;
    XrHapticVibration vib{XR_TYPE_HAPTIC_VIBRATION};
    vib.duration = XrDuration(std::clamp(duration_s, 0.004f, 2.0f) * 1e9f);
    vib.frequency = frequency_hz > 1.0f ? frequency_hz : XR_FREQUENCY_UNSPECIFIED;
    vib.amplitude = std::clamp(amplitude, 0.0f, 1.0f);
    XrHapticActionInfo hi{XR_TYPE_HAPTIC_ACTION_INFO};
    hi.action = haptic_action_;
    hi.subactionPath = hand_paths_[hand];
    xrApplyHapticFeedback(session_, &hi, reinterpret_cast<const XrHapticBaseHeader*>(&vib));
}

std::string XrInputManager::QueryActiveInteractionProfile() const {
    if (!actions_attached_ || instance_ == XR_NULL_HANDLE || session_ == XR_NULL_HANDLE) return {};
    for (int h = 0; h < 2; ++h) {
        if (hand_paths_[h] == XR_NULL_PATH) continue;
        XrInteractionProfileState state{XR_TYPE_INTERACTION_PROFILE_STATE};
        if (xrGetCurrentInteractionProfile(session_, hand_paths_[h], &state) == XR_SUCCESS &&
            state.interactionProfile != XR_NULL_PATH) {
            uint32_t out_len = 0;
            char buf[256] = {};
            if (xrPathToString(instance_, state.interactionProfile, sizeof(buf), &out_len, buf) == XR_SUCCESS &&
                out_len > 0) {
                return std::string(buf);
            }
        }
    }
    return {};
}

void XrInputManager::Shutdown() {
    if (gaze_space_ != XR_NULL_HANDLE) { xrDestroySpace(gaze_space_); gaze_space_ = XR_NULL_HANDLE; }
    if (gaze_action_ != XR_NULL_HANDLE) { xrDestroyAction(gaze_action_); gaze_action_ = XR_NULL_HANDLE; }
    for (int h = 0; h < 2; h++) {
        if (grip_spaces_[h] != XR_NULL_HANDLE) { xrDestroySpace(grip_spaces_[h]); grip_spaces_[h] = XR_NULL_HANDLE; }
        if (aim_spaces_[h] != XR_NULL_HANDLE) { xrDestroySpace(aim_spaces_[h]); aim_spaces_[h] = XR_NULL_HANDLE; }
        hand_paths_[h] = XR_NULL_PATH;
    }
    if (action_set_ != XR_NULL_HANDLE) { xrDestroyActionSet(action_set_); action_set_ = XR_NULL_HANDLE; }
    pose_action_ = aim_action_ = select_action_ = primary_action_ = secondary_action_ =
        primary_touch_action_ = secondary_touch_action_ =
        menu_action_ = system_action_ = thumbstick_click_action_ = thumbstick_touch_action_ =
        trigger_touch_action_ = trigger_action_ = squeeze_action_ = thumbstick_action_ =
        haptic_action_ = frame_right_x_action_ = frame_right_y_action_ =
        frame_right_x_touch_action_ = frame_right_y_touch_action_ =
        frame_right_menu_action_ = frame_bumper_action_ = frame_dpad_up_action_ =
        frame_dpad_down_action_ = frame_dpad_left_action_ = frame_dpad_right_action_ =
        frame_dpad_up_touch_action_ = frame_dpad_down_touch_action_ =
        frame_dpad_left_touch_action_ = frame_dpad_right_touch_action_ =
        XR_NULL_HANDLE;
    actions_attached_ = false;
    logged_sync_ = false;
    logged_hands_ = false;
    logged_gaze_ = false;
    enable_gaze_blink_hold_ = false;
    has_last_valid_gaze_ = false;
    last_valid_gaze_pose_ = {};
    last_valid_gaze_time_ = 0;
    gaze_ok_count_ = 0;
    gaze_hold_count_ = 0;
    gaze_reject_count_ = 0;
    gaze_miss_count_ = 0;
    gaze_last_flags_ = 0;
    gaze_diag_last_log_time_ = 0;
    instance_ = XR_NULL_HANDLE;
    session_ = XR_NULL_HANDLE;
}

} // namespace pyrolinkvr
