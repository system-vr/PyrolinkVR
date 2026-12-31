#include "xr_trackers.h"
#include "clock.h"
#include "log.h"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace pyrolinkvr {

void XrTrackerManager::LoadProcs(XrInstance instance, const XrTrackerCaps& caps) {
    auto load = [&](const char* name, void** fn) {
        return xrGetInstanceProcAddr(instance, name, reinterpret_cast<PFN_xrVoidFunction*>(fn)) == XR_SUCCESS;
    };
    if (caps.supports_fb_eye_social) {
        load("xrCreateEyeTrackerFB", (void**)&create_eye_tracker_fb_);
        load("xrDestroyEyeTrackerFB", (void**)&destroy_eye_tracker_fb_);
        load("xrGetEyeGazesFB", (void**)&get_eye_gazes_fb_);
    }
    if (caps.supports_fb_face2) {
        load("xrCreateFaceTracker2FB", (void**)&create_face_tracker2_fb_);
        load("xrDestroyFaceTracker2FB", (void**)&destroy_face_tracker2_fb_);
        load("xrGetFaceExpressionWeights2FB", (void**)&get_face_weights2_fb_);
    } else if (caps.supports_fb_face1) {
        load("xrCreateFaceTrackerFB", (void**)&create_face_tracker1_fb_);
        load("xrDestroyFaceTrackerFB", (void**)&destroy_face_tracker1_fb_);
        load("xrGetFaceExpressionWeightsFB", (void**)&get_face_weights1_fb_);
    }
    if (caps.supports_android_face) {
        load("xrCreateFaceTrackerANDROID", (void**)&create_face_tracker_android_);
        load("xrDestroyFaceTrackerANDROID", (void**)&destroy_face_tracker_android_);
        load("xrGetFaceStateANDROID", (void**)&get_face_state_android_);
    }
    if (caps.supports_htc_eye || caps.supports_htc_lip) {
        load("xrCreateFacialTrackerHTC", (void**)&create_facial_tracker_htc_);
        load("xrDestroyFacialTrackerHTC", (void**)&destroy_facial_tracker_htc_);
        load("xrGetFacialExpressionsHTC", (void**)&get_facial_expressions_htc_);
    }
    if (caps.supports_hand_tracking) {
        load("xrCreateHandTrackerEXT", (void**)&create_hand_tracker_ext_);
        load("xrDestroyHandTrackerEXT", (void**)&destroy_hand_tracker_ext_);
        load("xrLocateHandJointsEXT", (void**)&locate_hand_joints_ext_);
    }
#ifdef XR_META_simultaneous_hands_and_controllers
    if (caps.supports_simultaneous_hands) {
        load("xrResumeSimultaneousHandsAndControllersTrackingMETA", (void**)&resume_simultaneous_hands_meta_);
        load("xrPauseSimultaneousHandsAndControllersTrackingMETA", (void**)&pause_simultaneous_hands_meta_);
    }
#endif
}

bool XrTrackerManager::HasPendingEyeFaceTrackers() const {
    if (session_ == XR_NULL_HANDLE) return false;
    if (caps_.supports_fb_eye_social && create_eye_tracker_fb_ && eye_tracker_fb_ == XR_NULL_HANDLE) return true;
    const bool has_any_face =
        (face_tracker2_fb_ != XR_NULL_HANDLE) ||
        (face_tracker1_fb_ != XR_NULL_HANDLE) ||
        (face_tracker_android_ != XR_NULL_HANDLE) ||
        (htc_eye_tracker_ != XR_NULL_HANDLE) ||
        (htc_lip_tracker_ != XR_NULL_HANDLE);
    if (!has_any_face) {
        if (caps_.supports_fb_face2 && create_face_tracker2_fb_) return true;
        if (caps_.supports_fb_face1 && create_face_tracker1_fb_) return true;
        if (caps_.supports_android_face && create_face_tracker_android_) return true;
        if ((caps_.supports_htc_eye || caps_.supports_htc_lip) && create_facial_tracker_htc_) return true;
    }
    return false;
}

void XrTrackerManager::CreatePendingEyeFaceTrackers(bool is_retry) {
    if (session_ == XR_NULL_HANDLE) return;
    if (caps_.supports_fb_eye_social && create_eye_tracker_fb_ && eye_tracker_fb_ == XR_NULL_HANDLE) {
        XrEyeTrackerCreateInfoFB eci{XR_TYPE_EYE_TRACKER_CREATE_INFO_FB};
        const XrResult r = create_eye_tracker_fb_(session_, &eci, &eye_tracker_fb_);
        if (r != XR_SUCCESS) {
            eye_tracker_fb_ = XR_NULL_HANDLE;
            if (!is_retry) {
                CLOG("eye/face: xrCreateEyeTrackerFB failed (res=%d; grant Eye Tracking permission if denied)", (int)r);
            }
        } else {
            CLOG("eye/face: xrCreateEyeTrackerFB ok%s", is_retry ? " (after retry)" : "");
        }
    }
    if (caps_.supports_fb_face2 && create_face_tracker2_fb_ && face_tracker2_fb_ == XR_NULL_HANDLE) {
        XrFaceTrackingDataSource2FB ds = XR_FACE_TRACKING_DATA_SOURCE2_VISUAL_FB;
        XrFaceTrackerCreateInfo2FB fci{XR_TYPE_FACE_TRACKER_CREATE_INFO2_FB};
        fci.faceExpressionSet = XR_FACE_EXPRESSION_SET2_DEFAULT_FB;
        fci.requestedDataSourceCount = 1;
        fci.requestedDataSources = &ds;
        const XrResult r = create_face_tracker2_fb_(session_, &fci, &face_tracker2_fb_);
        if (r != XR_SUCCESS) {
            face_tracker2_fb_ = XR_NULL_HANDLE;
            if (!is_retry) {
                CLOG("eye/face: xrCreateFaceTracker2FB failed (res=%d)", (int)r);
            }
        } else {
            CLOG("eye/face: xrCreateFaceTracker2FB ok%s", is_retry ? " (after retry)" : "");
        }
    } else if (caps_.supports_fb_face1 && create_face_tracker1_fb_ && face_tracker1_fb_ == XR_NULL_HANDLE) {
        XrFaceTrackerCreateInfoFB fci{XR_TYPE_FACE_TRACKER_CREATE_INFO_FB};
        fci.faceExpressionSet = XR_FACE_EXPRESSION_SET_DEFAULT_FB;
        const XrResult r = create_face_tracker1_fb_(session_, &fci, &face_tracker1_fb_);
        if (r != XR_SUCCESS) {
            face_tracker1_fb_ = XR_NULL_HANDLE;
            if (!is_retry) {
                CLOG("eye/face: xrCreateFaceTrackerFB failed (res=%d)", (int)r);
            }
        } else {
            CLOG("eye/face: xrCreateFaceTrackerFB ok%s", is_retry ? " (after retry)" : "");
        }
    }
    if (face_tracker2_fb_ == XR_NULL_HANDLE && face_tracker1_fb_ == XR_NULL_HANDLE &&
        caps_.supports_android_face && create_face_tracker_android_ && face_tracker_android_ == XR_NULL_HANDLE) {
        XrFaceTrackerCreateInfoANDROID fci{XR_TYPE_FACE_TRACKER_CREATE_INFO_ANDROID};
        const XrResult r = create_face_tracker_android_(session_, &fci, &face_tracker_android_);
        if (r != XR_SUCCESS) {
            face_tracker_android_ = XR_NULL_HANDLE;
            if (!is_retry) {
                CLOG("eye/face: xrCreateFaceTrackerANDROID failed (res=%d)", (int)r);
            }
        } else {
            CLOG("eye/face: xrCreateFaceTrackerANDROID ok%s", is_retry ? " (after retry)" : "");
        }
    }
    if (face_tracker2_fb_ == XR_NULL_HANDLE && face_tracker1_fb_ == XR_NULL_HANDLE &&
        face_tracker_android_ == XR_NULL_HANDLE && create_facial_tracker_htc_) {
        if (caps_.supports_htc_eye && htc_eye_tracker_ == XR_NULL_HANDLE) {
            XrFacialTrackerCreateInfoHTC hci{XR_TYPE_FACIAL_TRACKER_CREATE_INFO_HTC};
            hci.facialTrackingType = XR_FACIAL_TRACKING_TYPE_EYE_DEFAULT_HTC;
            if (create_facial_tracker_htc_(session_, &hci, &htc_eye_tracker_) != XR_SUCCESS) {
                htc_eye_tracker_ = XR_NULL_HANDLE;
            }
        }
        if (caps_.supports_htc_lip && htc_lip_tracker_ == XR_NULL_HANDLE) {
            XrFacialTrackerCreateInfoHTC hci{XR_TYPE_FACIAL_TRACKER_CREATE_INFO_HTC};
            hci.facialTrackingType = XR_FACIAL_TRACKING_TYPE_LIP_DEFAULT_HTC;
            if (create_facial_tracker_htc_(session_, &hci, &htc_lip_tracker_) != XR_SUCCESS) {
                htc_lip_tracker_ = XR_NULL_HANDLE;
            }
        }
    }
}

void XrTrackerManager::RetryPendingEyeFaceTrackers(bool force) {
    if (!HasPendingEyeFaceTrackers()) return;
    const double now_ms = SteadyNowMs();
    if (!force) {
        if (tracker_retry_count_ >= 8) return;
        if (last_tracker_retry_ms_ > 0.0 && (now_ms - last_tracker_retry_ms_) < 3000.0) return;
        tracker_retry_count_++;
    }
    last_tracker_retry_ms_ = now_ms;
    CreatePendingEyeFaceTrackers(/*is_retry=*/true);
}

void XrTrackerManager::CreateTrackers(XrSession session, const XrTrackerCaps& caps) {
    session_ = session;
    caps_ = caps;
    last_tracker_retry_ms_ = SteadyNowMs();
    tracker_retry_count_ = 0;
    CreatePendingEyeFaceTrackers(/*is_retry=*/false);
    if (hand_mode_ != HandTrackingMode::Off) {
        const HandTrackingMode desired = hand_mode_;
        hand_mode_ = HandTrackingMode::Off;
        SetHandTrackingMode(desired);
    }
}

void XrTrackerManager::DestroyHandTrackers() {
#ifdef XR_META_simultaneous_hands_and_controllers
    if (simultaneous_hands_active_ && pause_simultaneous_hands_meta_ && session_ != XR_NULL_HANDLE) {
        XrSimultaneousHandsAndControllersTrackingPauseInfoMETA pause_info{
            XR_TYPE_SIMULTANEOUS_HANDS_AND_CONTROLLERS_TRACKING_PAUSE_INFO_META};
        pause_simultaneous_hands_meta_(session_, &pause_info);
    }
    simultaneous_hands_active_ = false;
#endif
    if (left_hand_tracker_ != XR_NULL_HANDLE && destroy_hand_tracker_ext_) {
        destroy_hand_tracker_ext_(left_hand_tracker_);
        left_hand_tracker_ = XR_NULL_HANDLE;
    }
    if (right_hand_tracker_ != XR_NULL_HANDLE && destroy_hand_tracker_ext_) {
        destroy_hand_tracker_ext_(right_hand_tracker_);
        right_hand_tracker_ = XR_NULL_HANDLE;
    }
    logged_hand_tracking_ = false;
}

void XrTrackerManager::SetHandTrackingMode(HandTrackingMode mode) {
    const bool needs_trackers =
        (mode == HandTrackingMode::HandsAndControllers) ||
        (mode == HandTrackingMode::LighthouseCameraFingers) ||
        (mode == HandTrackingMode::ControllerFingers && caps_.has_hand_data_source);
    const bool has_trackers =
        (left_hand_tracker_ != XR_NULL_HANDLE) || (right_hand_tracker_ != XR_NULL_HANDLE);

    if (mode == hand_mode_ && (!needs_trackers || has_trackers)) {
        return;
    }

    if (!needs_trackers && !has_trackers) {
        hand_mode_ = mode;
        CLOG("hand tracking: mode=%u (no XR trackers needed; supports_ht=%d data_source=%d; using %s)",
             (unsigned)mode,
             caps_.supports_hand_tracking ? 1 : 0,
             caps_.has_hand_data_source ? 1 : 0,
             mode == HandTrackingMode::Off ? "disabled" : "native controller capacitive fingers");
        return;
    }

    DestroyHandTrackers();
    hand_mode_ = mode;
    if (mode == HandTrackingMode::Off) {
        CLOG("hand tracking: mode=Off (trackers destroyed)");
        return;
    }
    if (session_ == XR_NULL_HANDLE || !caps_.supports_hand_tracking ||
        !create_hand_tracker_ext_ || !locate_hand_joints_ext_) {
        CLOG("hand tracking: mode=%u requested, but XR_EXT_hand_tracking unavailable on runtime", (unsigned)mode);
        return;
    }

    auto create_one = [&](XrHandEXT hand, XrHandTrackerEXT& out_tracker) {
        XrHandTrackerCreateInfoEXT ci{XR_TYPE_HAND_TRACKER_CREATE_INFO_EXT};
        ci.hand = hand;
        ci.handJointSet = XR_HAND_JOINT_SET_DEFAULT_EXT;
#ifdef XR_EXT_hand_tracking_data_source
        XrHandTrackingDataSourceEXT sources[2]{};
        XrHandTrackingDataSourceInfoEXT ds_info{XR_TYPE_HAND_TRACKING_DATA_SOURCE_INFO_EXT};
        if (caps_.has_hand_data_source) {
            if (mode == HandTrackingMode::ControllerFingers) {
                sources[0] = XR_HAND_TRACKING_DATA_SOURCE_CONTROLLER_EXT;
                ds_info.requestedDataSourceCount = 1;
            } else if (mode == HandTrackingMode::LighthouseCameraFingers) {
                sources[0] = XR_HAND_TRACKING_DATA_SOURCE_UNOBSTRUCTED_EXT;
                ds_info.requestedDataSourceCount = 1;
            } else {
                sources[0] = XR_HAND_TRACKING_DATA_SOURCE_UNOBSTRUCTED_EXT;
                sources[1] = XR_HAND_TRACKING_DATA_SOURCE_CONTROLLER_EXT;
                ds_info.requestedDataSourceCount = 2;
            }
            ds_info.requestedDataSources = sources;
            ci.next = &ds_info;
        }
#endif
        XrResult r = create_hand_tracker_ext_(session_, &ci, &out_tracker);
        if (r != XR_SUCCESS && ci.next != nullptr) {
            ci.next = nullptr;
            r = create_hand_tracker_ext_(session_, &ci, &out_tracker);
        }
        if (r != XR_SUCCESS) {
            out_tracker = XR_NULL_HANDLE;
            CLOG("hand tracking: xrCreateHandTrackerEXT(%d) failed (%d)", (int)hand, (int)r);
        }
    };

    create_one(XR_HAND_LEFT_EXT, left_hand_tracker_);
    create_one(XR_HAND_RIGHT_EXT, right_hand_tracker_);

#ifdef XR_META_simultaneous_hands_and_controllers
    if (mode == HandTrackingMode::HandsAndControllers &&
        caps_.supports_simultaneous_hands &&
        resume_simultaneous_hands_meta_ &&
        (left_hand_tracker_ != XR_NULL_HANDLE || right_hand_tracker_ != XR_NULL_HANDLE)) {
        XrSimultaneousHandsAndControllersTrackingResumeInfoMETA resume_info{
            XR_TYPE_SIMULTANEOUS_HANDS_AND_CONTROLLERS_TRACKING_RESUME_INFO_META};
        if (resume_simultaneous_hands_meta_(session_, &resume_info) == XR_SUCCESS) {
            simultaneous_hands_active_ = true;
        }
    }
#endif

    CLOG("hand tracking: mode=%u active (L=%d R=%d data_source=%d simultaneous=%d)",
         (unsigned)mode,
         left_hand_tracker_ != XR_NULL_HANDLE ? 1 : 0,
         right_hand_tracker_ != XR_NULL_HANDLE ? 1 : 0,
         caps_.has_hand_data_source ? 1 : 0,
         simultaneous_hands_active_ ? 1 : 0);
}

bool XrTrackerManager::SampleHands(XrSpace ref_space, XrTime display_time, float floor_height_offset,
                                   HandTrackingPacket& out) {
    if (hand_mode_ == HandTrackingMode::Off || !locate_hand_joints_ext_ || ref_space == XR_NULL_HANDLE) {
        return false;
    }
    if (left_hand_tracker_ == XR_NULL_HANDLE && right_hand_tracker_ == XR_NULL_HANDLE) {
        return false;
    }

    std::memset(&out, 0, sizeof(out));
    out.magic = kHandTrackingMagic;
    out.version = kHandTrackingVersion;
    out.mode = static_cast<uint8_t>(hand_mode_);
    out.timestamp_ns = display_time > 0 ? static_cast<uint64_t>(display_time) : 0ULL;
    out.sequence = ++hand_seq_;

    auto quantize_q = [](float v) -> int16_t {
        if (!std::isfinite(v)) return 0;
        const long q = std::lround(std::clamp(v, -1.0f, 1.0f) * 32767.0f);
        return static_cast<int16_t>(std::clamp(q, -32767L, 32767L));
    };

    hand_aim_[0] = HandAimPoseState{};
    hand_aim_[1] = HandAimPoseState{};
    auto sample_one = [&](XrHandTrackerEXT tracker, PackedHandState& dst, HandAimPoseState& dst_aim) {
        if (tracker == XR_NULL_HANDLE) return;
        XrHandJointLocationEXT joint_locs[XR_HAND_JOINT_COUNT_EXT]{};
        XrHandJointLocationsEXT locations{XR_TYPE_HAND_JOINT_LOCATIONS_EXT};
        locations.jointCount = XR_HAND_JOINT_COUNT_EXT;
        locations.jointLocations = joint_locs;
#ifdef XR_FB_hand_tracking_aim
        XrHandTrackingAimStateFB aim_state{XR_TYPE_HAND_TRACKING_AIM_STATE_FB};
        if (caps_.has_hand_tracking_aim) {
            aim_state.next = locations.next;
            locations.next = &aim_state;
        }
#endif
#ifdef XR_EXT_hand_tracking_data_source
        XrHandTrackingDataSourceStateEXT ds_state{XR_TYPE_HAND_TRACKING_DATA_SOURCE_STATE_EXT};
        if (caps_.has_hand_data_source) {
            ds_state.next = locations.next;
            locations.next = &ds_state;
        }
#endif
        XrHandJointsLocateInfoEXT locate_info{XR_TYPE_HAND_JOINTS_LOCATE_INFO_EXT};
        locate_info.baseSpace = ref_space;
        locate_info.time = display_time;
        if (locate_hand_joints_ext_(tracker, &locate_info, &locations) != XR_SUCCESS ||
            locations.isActive != XR_TRUE) {
            return;
        }
#ifdef XR_FB_hand_tracking_aim
        if (caps_.has_hand_tracking_aim) {
            dst.aim_flags = kHandAimFlagSupported;
        }
        if (caps_.has_hand_tracking_aim &&
            (aim_state.status & XR_HAND_TRACKING_AIM_VALID_BIT_FB) != 0) {
            dst_aim.valid = true;
            dst_aim.aim_pose = aim_state.aimPose;
            dst_aim.index_pinching =
                (aim_state.status & XR_HAND_TRACKING_AIM_INDEX_PINCHING_BIT_FB) != 0;
            dst_aim.pinch_strength_index = aim_state.pinchStrengthIndex;

            dst.aim_flags |= kHandAimFlagValid;
            if (dst_aim.index_pinching) {
                dst.aim_flags |= kHandAimFlagIndexPinching;
            }
            dst.aim_px = aim_state.aimPose.position.x;
            dst.aim_py = aim_state.aimPose.position.y + floor_height_offset;
            dst.aim_pz = aim_state.aimPose.position.z;
            dst.aim_qx = quantize_q(aim_state.aimPose.orientation.x);
            dst.aim_qy = quantize_q(aim_state.aimPose.orientation.y);
            dst.aim_qz = quantize_q(aim_state.aimPose.orientation.z);
            dst.aim_qw = quantize_q(aim_state.aimPose.orientation.w);
            const long pinch_u8 = std::isfinite(aim_state.pinchStrengthIndex)
                ? std::lround(std::clamp(aim_state.pinchStrengthIndex, 0.0f, 1.0f) * 255.0f)
                : 0L;
            dst.aim_pinch_index = static_cast<uint8_t>(std::clamp(pinch_u8, 0L, 255L));
        }
#endif

        uint8_t hand_flags = kHandFlagActive;
#ifdef XR_EXT_hand_tracking_data_source
        if (caps_.has_hand_data_source && ds_state.isActive == XR_TRUE) {
            if (ds_state.dataSource == XR_HAND_TRACKING_DATA_SOURCE_UNOBSTRUCTED_EXT) {
                hand_flags |= kHandFlagOptical;
            } else if (ds_state.dataSource == XR_HAND_TRACKING_DATA_SOURCE_CONTROLLER_EXT) {
                hand_flags |= kHandFlagController;
            }
        }
#endif
        if ((hand_flags & (kHandFlagOptical | kHandFlagController)) == 0) {
            hand_flags |= (hand_mode_ == HandTrackingMode::ControllerFingers)
                ? kHandFlagController
                : kHandFlagOptical;
        }
        dst.flags = hand_flags;

        const uint32_t count = std::min<uint32_t>(kHandJointCount, XR_HAND_JOINT_COUNT_EXT);
        for (uint32_t i = 0; i < count; ++i) {
            const auto& src = joint_locs[i];
            auto& j = dst.joints[i];
            j.px = src.pose.position.x;
            j.py = src.pose.position.y + floor_height_offset;
            j.pz = src.pose.position.z;
            j.qx = quantize_q(src.pose.orientation.x);
            j.qy = quantize_q(src.pose.orientation.y);
            j.qz = quantize_q(src.pose.orientation.z);
            j.qw = quantize_q(src.pose.orientation.w);
            const long r_mm = std::isfinite(src.radius) ? std::lround(src.radius * 1000.0f) : 0L;
            j.radius_mm = static_cast<uint8_t>(std::clamp(r_mm, 0L, 255L));
            uint8_t jf = 0;
            if (src.locationFlags & XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) jf |= kJointOrientationValid;
            if (src.locationFlags & XR_SPACE_LOCATION_POSITION_VALID_BIT) jf |= kJointPositionValid;
            if (src.locationFlags & XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT) jf |= kJointOrientationTracked;
            if (src.locationFlags & XR_SPACE_LOCATION_POSITION_TRACKED_BIT) jf |= kJointPositionTracked;
            j.flags = jf;
        }
    };

    sample_one(left_hand_tracker_, out.left, hand_aim_[0]);
    sample_one(right_hand_tracker_, out.right, hand_aim_[1]);

    const bool any_active = ((out.left.flags & kHandFlagActive) != 0) ||
                            ((out.right.flags & kHandFlagActive) != 0);
    if (any_active && !logged_hand_tracking_) {
        logged_hand_tracking_ = true;
        CLOG("hand tracking: first active frame (mode=%u L=0x%02x R=0x%02x)",
             (unsigned)hand_mode_, out.left.flags, out.right.flags);
    }
    return any_active;
}

// Treat a social eye ray as usable only if isValid == XR_TRUE AND its confidence
// is >= 0.50f (falling back to isValid alone when a runtime leaves gazeConfidence == 0.0f).
static inline bool IsSocialEyeGazeConfident(const XrEyeGazeFB& g) noexcept {
    if (g.isValid != XR_TRUE) {
        return false;
    }
    if (g.gazeConfidence > 0.0f && g.gazeConfidence < 0.50f) {
        return false;
    }
    return true;
}

void XrTrackerManager::RecordSocialGazeConfidence(const XrEyeGazesFB& gazes, bool valid_l, bool valid_r) {
    const auto& gl = gazes.gaze[XR_EYE_POSITION_LEFT_FB];
    const auto& gr = gazes.gaze[XR_EYE_POSITION_RIGHT_FB];
    const bool raw_l = (gl.isValid == XR_TRUE);
    const bool raw_r = (gr.isValid == XR_TRUE);
    const bool rej_l = raw_l && !valid_l;
    const bool rej_r = raw_r && !valid_r;

    if ((raw_l && gl.gazeConfidence == 0.0f) || (raw_r && gr.gazeConfidence == 0.0f)) {
        social_conf_zero_.fetch_add(1, std::memory_order_relaxed);
    }

    if (rej_l && rej_r) social_conf_rej_both_.fetch_add(1, std::memory_order_relaxed);
    else if (rej_l) social_conf_rej_left_.fetch_add(1, std::memory_order_relaxed);
    else if (rej_r) social_conf_rej_right_.fetch_add(1, std::memory_order_relaxed);
    else if (valid_l || valid_r) social_conf_accepted_.fetch_add(1, std::memory_order_relaxed);

    const double now_ms = SteadyNowMs();
    std::lock_guard<std::mutex> lock(social_conf_log_mu_);
    if (raw_l && gl.gazeConfidence > 0.0f) social_conf_min_seen_ = std::min(social_conf_min_seen_, gl.gazeConfidence);
    if (raw_r && gr.gazeConfidence > 0.0f) social_conf_min_seen_ = std::min(social_conf_min_seen_, gr.gazeConfidence);

    if (last_social_conf_log_ms_ == 0.0) {
        last_social_conf_log_ms_ = now_ms;
        return;
    }

    const double elapsed_ms = now_ms - last_social_conf_log_ms_;
    const uint64_t rl = social_conf_rej_left_.load(std::memory_order_relaxed);
    const uint64_t rr = social_conf_rej_right_.load(std::memory_order_relaxed);
    const uint64_t rb = social_conf_rej_both_.load(std::memory_order_relaxed);
    const bool has_rej = (rl > 0 || rr > 0 || rb > 0);
    const bool should_log =
        (!social_conf_logged_once_ && elapsed_ms >= 10000.0) ||
        (has_rej && elapsed_ms >= 10000.0) ||
        (elapsed_ms >= 30000.0);

    if (should_log) {
        const uint64_t ok = social_conf_accepted_.exchange(0, std::memory_order_relaxed);
        const uint64_t zc = social_conf_zero_.exchange(0, std::memory_order_relaxed);
        const uint64_t rej_left = social_conf_rej_left_.exchange(0, std::memory_order_relaxed);
        const uint64_t rej_right = social_conf_rej_right_.exchange(0, std::memory_order_relaxed);
        const uint64_t rej_both = social_conf_rej_both_.exchange(0, std::memory_order_relaxed);
        CLOG("gaze conf (%.0fs): ok=%llu zeroConf=%llu rejL=%llu rejR=%llu rejBoth=%llu minConf=%.2f",
             elapsed_ms / 1000.0,
             (unsigned long long)ok,
             (unsigned long long)zc,
             (unsigned long long)rej_left,
             (unsigned long long)rej_right,
             (unsigned long long)rej_both,
             social_conf_min_seen_);
        social_conf_logged_once_ = true;
        social_conf_min_seen_ = 1.0f;
        last_social_conf_log_ms_ = now_ms;
    }
}

bool XrTrackerManager::SampleEyeGazeOnly(XrSpace view_space, XrTime display_time, XrPosef& gaze_pose_out) {
    if (eye_tracker_fb_ == XR_NULL_HANDLE || !get_eye_gazes_fb_ || view_space == XR_NULL_HANDLE) {
        return false;
    }
    XrEyeGazesInfoFB gi{XR_TYPE_EYE_GAZES_INFO_FB};
    gi.baseSpace = view_space;
    gi.time = display_time;
    XrEyeGazesFB gazes{XR_TYPE_EYE_GAZES_FB};
    if (get_eye_gazes_fb_(eye_tracker_fb_, &gi, &gazes) != XR_SUCCESS) {
        return false;
    }
    const bool valid_l = IsSocialEyeGazeConfident(gazes.gaze[XR_EYE_POSITION_LEFT_FB]);
    const bool valid_r = IsSocialEyeGazeConfident(gazes.gaze[XR_EYE_POSITION_RIGHT_FB]);
    RecordSocialGazeConfidence(gazes, valid_l, valid_r);
    if (!valid_l && !valid_r) {
        return false;
    }
    // Single-eye fallback: at steep gaze angles one eye may drop out; mirror the valid eye
    // so foveation stays locked instead of snapping back to static center.
    const auto& ql = valid_l ? gazes.gaze[XR_EYE_POSITION_LEFT_FB].gazePose.orientation
                             : gazes.gaze[XR_EYE_POSITION_RIGHT_FB].gazePose.orientation;
    const auto& qr = valid_r ? gazes.gaze[XR_EYE_POSITION_RIGHT_FB].gazePose.orientation
                             : gazes.gaze[XR_EYE_POSITION_LEFT_FB].gazePose.orientation;
    const float dot = ql.x * qr.x + ql.y * qr.y + ql.z * qr.z + ql.w * qr.w;
    const float sgn = (dot < 0.0f) ? -1.0f : 1.0f;
    const float sx = ql.x + sgn * qr.x, sy = ql.y + sgn * qr.y, sz = ql.z + sgn * qr.z, sw = ql.w + sgn * qr.w;
    const float n = std::sqrt(sx * sx + sy * sy + sz * sz + sw * sw);
    if (n <= 1e-5f) return false;
    gaze_pose_out.orientation = {sx / n, sy / n, sz / n, sw / n};
    gaze_pose_out.position = {0.0f, 0.0f, 0.0f};
    return true;
}

void XrTrackerManager::Sample(XrSpace view_space, XrTime display_time,
                              bool& have_gaze, XrPosef& gaze_pose, FaceEyeSample& face_eye) {
    if (HasPendingEyeFaceTrackers()) {
        RetryPendingEyeFaceTrackers(/*force=*/false);
    }
    if (eye_tracker_fb_ != XR_NULL_HANDLE && get_eye_gazes_fb_ && view_space != XR_NULL_HANDLE) {
        XrEyeGazesInfoFB gi{XR_TYPE_EYE_GAZES_INFO_FB};
        gi.baseSpace = view_space;
        gi.time = display_time;
        XrEyeGazesFB gazes{XR_TYPE_EYE_GAZES_FB};
        if (get_eye_gazes_fb_(eye_tracker_fb_, &gi, &gazes) == XR_SUCCESS) {
            const bool valid_l = IsSocialEyeGazeConfident(gazes.gaze[XR_EYE_POSITION_LEFT_FB]);
            const bool valid_r = IsSocialEyeGazeConfident(gazes.gaze[XR_EYE_POSITION_RIGHT_FB]);
            RecordSocialGazeConfidence(gazes, valid_l, valid_r);
            if (valid_l || valid_r) {
                face_eye.has_social_eyes = true;
                const auto& ql = valid_l ? gazes.gaze[XR_EYE_POSITION_LEFT_FB].gazePose.orientation
                                         : gazes.gaze[XR_EYE_POSITION_RIGHT_FB].gazePose.orientation;
                const auto& qr = valid_r ? gazes.gaze[XR_EYE_POSITION_RIGHT_FB].gazePose.orientation
                                         : gazes.gaze[XR_EYE_POSITION_LEFT_FB].gazePose.orientation;
                face_eye.eye_l_rot[0] = ql.x; face_eye.eye_l_rot[1] = ql.y; face_eye.eye_l_rot[2] = ql.z; face_eye.eye_l_rot[3] = ql.w;
                face_eye.eye_r_rot[0] = qr.x; face_eye.eye_r_rot[1] = qr.y; face_eye.eye_r_rot[2] = qr.z; face_eye.eye_r_rot[3] = qr.w;
                if (!have_gaze) {
                    const float dot = ql.x * qr.x + ql.y * qr.y + ql.z * qr.z + ql.w * qr.w;
                    const float sgn = (dot < 0.0f) ? -1.0f : 1.0f;
                    const float sx = ql.x + sgn * qr.x, sy = ql.y + sgn * qr.y, sz = ql.z + sgn * qr.z, sw = ql.w + sgn * qr.w;
                    const float n = std::sqrt(sx * sx + sy * sy + sz * sz + sw * sw);
                    if (n > 1e-5f) {
                        gaze_pose.orientation = {sx / n, sy / n, sz / n, sw / n};
                        gaze_pose.position = {0, 0, 0};
                        have_gaze = true;
                        face_eye.has_gaze = true;
                        face_eye.gaze_rot[0] = sx / n; face_eye.gaze_rot[1] = sy / n; face_eye.gaze_rot[2] = sz / n; face_eye.gaze_rot[3] = sw / n;
                    }
                }
            }
        }
    }

    if (face_tracker2_fb_ != XR_NULL_HANDLE && get_face_weights2_fb_) {
        float conf[XR_FACE_CONFIDENCE2_COUNT_FB]{};
        XrFaceExpressionInfo2FB fi{XR_TYPE_FACE_EXPRESSION_INFO2_FB};
        fi.time = display_time;
        XrFaceExpressionWeights2FB fw{XR_TYPE_FACE_EXPRESSION_WEIGHTS2_FB};
        fw.weightCount = XR_FACE_EXPRESSION2_COUNT_FB;
        fw.weights = face_eye.weights;
        fw.confidenceCount = XR_FACE_CONFIDENCE2_COUNT_FB;
        fw.confidences = conf;
        if (get_face_weights2_fb_(face_tracker2_fb_, &fi, &fw) == XR_SUCCESS && fw.isValid == XR_TRUE) {
            face_eye.has_face = true;
        }
    } else if (face_tracker1_fb_ != XR_NULL_HANDLE && get_face_weights1_fb_) {
        float conf[XR_FACE_CONFIDENCE_COUNT_FB]{};
        XrFaceExpressionInfoFB fi{XR_TYPE_FACE_EXPRESSION_INFO_FB};
        fi.time = display_time;
        XrFaceExpressionWeightsFB fw{XR_TYPE_FACE_EXPRESSION_WEIGHTS_FB};
        fw.weightCount = XR_FACE_EXPRESSION_COUNT_FB;
        fw.weights = face_eye.weights;
        fw.confidenceCount = XR_FACE_CONFIDENCE_COUNT_FB;
        fw.confidences = conf;
        if (get_face_weights1_fb_(face_tracker1_fb_, &fi, &fw) == XR_SUCCESS && fw.status.isValid == XR_TRUE) {
            face_eye.has_face = true;
        }
    } else if (face_tracker_android_ != XR_NULL_HANDLE && get_face_state_android_) {
        float params[XR_FACE_PARAMETER_COUNT_ANDROID]{};
        float conf[XR_FACE_REGION_CONFIDENCE_COUNT_ANDROID]{};
        XrFaceStateGetInfoANDROID fi{XR_TYPE_FACE_STATE_GET_INFO_ANDROID};
        fi.time = display_time;
        XrFaceStateANDROID fs{XR_TYPE_FACE_STATE_ANDROID};
        fs.parametersCapacityInput = XR_FACE_PARAMETER_COUNT_ANDROID;
        fs.parameters = params;
        fs.regionConfidencesCapacityInput = XR_FACE_REGION_CONFIDENCE_COUNT_ANDROID;
        fs.regionConfidences = conf;
        if (get_face_state_android_(face_tracker_android_, &fi, &fs) == XR_SUCCESS &&
            fs.isValid == XR_TRUE && fs.faceTrackingState == XR_FACE_TRACKING_STATE_TRACKING_ANDROID) {
            for (int i = 0; i < 63; i++) face_eye.weights[i] = params[i];
            face_eye.weights[XR_FACE_EXPRESSION2_TONGUE_OUT_FB] = params[XR_FACE_PARAMETER_INDICES_TONGUE_OUT_ANDROID];
            face_eye.has_face = true;
        }
    } else if ((htc_eye_tracker_ != XR_NULL_HANDLE || htc_lip_tracker_ != XR_NULL_HANDLE) && get_facial_expressions_htc_) {
        if (htc_eye_tracker_ != XR_NULL_HANDLE) {
            float eye_w[14]{};
            XrFacialExpressionsHTC he{XR_TYPE_FACIAL_EXPRESSIONS_HTC};
            he.sampleTime = display_time;
            he.expressionCount = 14;
            he.expressionWeightings = eye_w;
            if (get_facial_expressions_htc_(htc_eye_tracker_, &he) == XR_SUCCESS && he.isActive == XR_TRUE) {
                face_eye.weights[XR_FACE_EXPRESSION2_EYES_CLOSED_L_FB] = eye_w[XR_EYE_EXPRESSION_LEFT_BLINK_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_EYES_CLOSED_R_FB] = eye_w[XR_EYE_EXPRESSION_RIGHT_BLINK_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_UPPER_LID_RAISER_L_FB] = eye_w[XR_EYE_EXPRESSION_LEFT_WIDE_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_UPPER_LID_RAISER_R_FB] = eye_w[XR_EYE_EXPRESSION_RIGHT_WIDE_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LID_TIGHTENER_L_FB] = eye_w[XR_EYE_EXPRESSION_LEFT_SQUEEZE_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LID_TIGHTENER_R_FB] = eye_w[XR_EYE_EXPRESSION_RIGHT_SQUEEZE_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_EYES_LOOK_DOWN_L_FB] = eye_w[XR_EYE_EXPRESSION_LEFT_DOWN_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_EYES_LOOK_DOWN_R_FB] = eye_w[XR_EYE_EXPRESSION_RIGHT_DOWN_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_EYES_LOOK_LEFT_L_FB] = eye_w[XR_EYE_EXPRESSION_LEFT_OUT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_EYES_LOOK_LEFT_R_FB] = eye_w[XR_EYE_EXPRESSION_RIGHT_IN_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_EYES_LOOK_RIGHT_L_FB] = eye_w[XR_EYE_EXPRESSION_LEFT_IN_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_EYES_LOOK_RIGHT_R_FB] = eye_w[XR_EYE_EXPRESSION_RIGHT_OUT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_EYES_LOOK_UP_L_FB] = eye_w[XR_EYE_EXPRESSION_LEFT_UP_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_EYES_LOOK_UP_R_FB] = eye_w[XR_EYE_EXPRESSION_RIGHT_UP_HTC];
                face_eye.has_face = true;
            }
        }
        if (htc_lip_tracker_ != XR_NULL_HANDLE) {
            float lip_w[37]{};
            XrFacialExpressionsHTC hl{XR_TYPE_FACIAL_EXPRESSIONS_HTC};
            hl.sampleTime = display_time;
            hl.expressionCount = 37;
            hl.expressionWeightings = lip_w;
            if (get_facial_expressions_htc_(htc_lip_tracker_, &hl) == XR_SUCCESS && hl.isActive == XR_TRUE) {
                face_eye.weights[XR_FACE_EXPRESSION2_JAW_SIDEWAYS_RIGHT_FB] = lip_w[XR_LIP_EXPRESSION_JAW_RIGHT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_JAW_SIDEWAYS_LEFT_FB] = lip_w[XR_LIP_EXPRESSION_JAW_LEFT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_JAW_THRUST_FB] = lip_w[XR_LIP_EXPRESSION_JAW_FORWARD_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_JAW_DROP_FB] = lip_w[XR_LIP_EXPRESSION_JAW_OPEN_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIPS_TOWARD_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_APE_SHAPE_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_UPPER_LIP_RAISER_R_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_UPPER_RIGHT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_UPPER_LIP_RAISER_L_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_UPPER_LEFT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LOWER_LIP_DEPRESSOR_R_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_LOWER_RIGHT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LOWER_LIP_DEPRESSOR_L_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_LOWER_LEFT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_FUNNELER_LT_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_UPPER_OVERTURN_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_FUNNELER_RT_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_UPPER_OVERTURN_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_FUNNELER_LB_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_LOWER_OVERTURN_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_FUNNELER_RB_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_LOWER_OVERTURN_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_PUCKER_L_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_POUT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_PUCKER_R_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_POUT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_CORNER_PULLER_R_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_RAISER_RIGHT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_CORNER_PULLER_L_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_RAISER_LEFT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_STRETCHER_R_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_STRETCHER_RIGHT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_STRETCHER_L_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_STRETCHER_LEFT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_CHEEK_PUFF_R_FB] = lip_w[XR_LIP_EXPRESSION_CHEEK_PUFF_RIGHT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_CHEEK_PUFF_L_FB] = lip_w[XR_LIP_EXPRESSION_CHEEK_PUFF_LEFT_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_CHEEK_SUCK_L_FB] = lip_w[XR_LIP_EXPRESSION_CHEEK_SUCK_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_CHEEK_SUCK_R_FB] = lip_w[XR_LIP_EXPRESSION_CHEEK_SUCK_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_SUCK_LT_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_UPPER_INSIDE_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_SUCK_RT_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_UPPER_INSIDE_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_SUCK_LB_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_LOWER_INSIDE_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_LIP_SUCK_RB_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_LOWER_INSIDE_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_CHIN_RAISER_T_FB] = lip_w[XR_LIP_EXPRESSION_MOUTH_LOWER_OVERLAY_HTC];
                face_eye.weights[XR_FACE_EXPRESSION2_TONGUE_OUT_FB] = lip_w[XR_LIP_EXPRESSION_TONGUE_LONGSTEP1_HTC];
                face_eye.has_face = true;
            }
        }
    }

    if (face_eye.has_face) {
        face_eye.left_blink = std::clamp(face_eye.weights[XR_FACE_EXPRESSION2_EYES_CLOSED_L_FB], 0.0f, 1.0f);
        face_eye.right_blink = std::clamp(face_eye.weights[XR_FACE_EXPRESSION2_EYES_CLOSED_R_FB], 0.0f, 1.0f);
        face_eye.left_open = 1.0f - face_eye.left_blink;
        face_eye.right_open = 1.0f - face_eye.right_blink;
        face_eye.has_openness = true;
    }
    if (face_eye.AnyValid() && !logged_face_eye_) {
        logged_face_eye_ = true;
        CLOG("face/eye active: gaze=%d social_eyes=%d face=%d openness=%d",
             (int)face_eye.has_gaze, (int)face_eye.has_social_eyes,
             (int)face_eye.has_face, (int)face_eye.has_openness);
    }
}

void XrTrackerManager::Shutdown() {
    DestroyHandTrackers();
    hand_mode_ = HandTrackingMode::Off;
    session_ = XR_NULL_HANDLE;
    if (eye_tracker_fb_ != XR_NULL_HANDLE && destroy_eye_tracker_fb_) { destroy_eye_tracker_fb_(eye_tracker_fb_); eye_tracker_fb_ = XR_NULL_HANDLE; }
    if (face_tracker2_fb_ != XR_NULL_HANDLE && destroy_face_tracker2_fb_) { destroy_face_tracker2_fb_(face_tracker2_fb_); face_tracker2_fb_ = XR_NULL_HANDLE; }
    if (face_tracker1_fb_ != XR_NULL_HANDLE && destroy_face_tracker1_fb_) { destroy_face_tracker1_fb_(face_tracker1_fb_); face_tracker1_fb_ = XR_NULL_HANDLE; }
    if (face_tracker_android_ != XR_NULL_HANDLE && destroy_face_tracker_android_) { destroy_face_tracker_android_(face_tracker_android_); face_tracker_android_ = XR_NULL_HANDLE; }
    if (htc_eye_tracker_ != XR_NULL_HANDLE && destroy_facial_tracker_htc_) { destroy_facial_tracker_htc_(htc_eye_tracker_); htc_eye_tracker_ = XR_NULL_HANDLE; }
    if (htc_lip_tracker_ != XR_NULL_HANDLE && destroy_facial_tracker_htc_) { destroy_facial_tracker_htc_(htc_lip_tracker_); htc_lip_tracker_ = XR_NULL_HANDLE; }
    last_tracker_retry_ms_ = 0.0;
    tracker_retry_count_ = 0;
    logged_face_eye_ = false;
}

} // namespace pyrolinkvr
