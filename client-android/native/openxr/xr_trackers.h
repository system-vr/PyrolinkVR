#pragma once

#include "hand_tracking_channel.h"
#include "tracking/tracking_uplink.h"

#include <openxr/openxr.h>
#include <atomic>
#include <mutex>

namespace pyrolinkvr {

struct XrTrackerCaps {
    bool has_eye_gaze = false;
    bool has_fb_eye_social = false;
    bool has_fb_face2 = false;
    bool has_fb_face1 = false;
    bool has_android_face = false;
    bool has_htc_facial = false;
    bool has_hand_tracking = false;
    bool has_hand_data_source = false;
    bool has_hand_tracking_aim = false;
    bool has_simultaneous_hands = false;

    bool supports_eye_gaze = false;
    bool supports_fb_eye_social = false;
    bool supports_fb_face2 = false;
    bool supports_fb_face1 = false;
    bool supports_android_face = false;
    bool supports_htc_eye = false;
    bool supports_htc_lip = false;
    bool supports_hand_tracking = false;
    bool supports_simultaneous_hands = false;
};

class XrTrackerManager {
public:
    void LoadProcs(XrInstance instance, const XrTrackerCaps& caps);
    void CreateTrackers(XrSession session, const XrTrackerCaps& caps);
    // Retries creating any supported eye/face tracker that previously failed (e.g. while an
    // Android runtime permission dialog on Quest Pro was still awaiting user approval).
    void RetryPendingEyeFaceTrackers(bool force = false);
    void Sample(XrSpace view_space, XrTime display_time,
                bool& have_gaze, XrPosef& gaze_pose, FaceEyeSample& sample);
    bool HasSocialEyeTracking() const { return eye_tracker_fb_ != XR_NULL_HANDLE && get_eye_gazes_fb_ != nullptr; }
    bool SampleEyeGazeOnly(XrSpace view_space, XrTime display_time, XrPosef& gaze_pose_out);
    void SetHandTrackingMode(HandTrackingMode mode);
    HandTrackingMode hand_tracking_mode() const { return hand_mode_; }
    struct HandAimPoseState {
        bool valid = false;
        bool index_pinching = false;
        float pinch_strength_index = 0.0f;
        XrPosef aim_pose{{0.0f, 0.0f, 0.0f, 1.0f}, {0.0f, 0.0f, 0.0f}};
    };

    bool SampleHands(XrSpace ref_space, XrTime display_time, float floor_height_offset,
                     HandTrackingPacket& out);
    const HandAimPoseState& hand_aim_state(int hand_index) const {
        return hand_aim_[hand_index & 1];
    }
    void Shutdown();

private:
    HandAimPoseState hand_aim_[2]{};
    PFN_xrCreateEyeTrackerFB create_eye_tracker_fb_ = nullptr;
    PFN_xrDestroyEyeTrackerFB destroy_eye_tracker_fb_ = nullptr;
    PFN_xrGetEyeGazesFB get_eye_gazes_fb_ = nullptr;
    XrEyeTrackerFB eye_tracker_fb_ = XR_NULL_HANDLE;

    PFN_xrCreateFaceTracker2FB create_face_tracker2_fb_ = nullptr;
    PFN_xrDestroyFaceTracker2FB destroy_face_tracker2_fb_ = nullptr;
    PFN_xrGetFaceExpressionWeights2FB get_face_weights2_fb_ = nullptr;
    XrFaceTracker2FB face_tracker2_fb_ = XR_NULL_HANDLE;

    PFN_xrCreateFaceTrackerFB create_face_tracker1_fb_ = nullptr;
    PFN_xrDestroyFaceTrackerFB destroy_face_tracker1_fb_ = nullptr;
    PFN_xrGetFaceExpressionWeightsFB get_face_weights1_fb_ = nullptr;
    XrFaceTrackerFB face_tracker1_fb_ = XR_NULL_HANDLE;

    PFN_xrCreateFaceTrackerANDROID create_face_tracker_android_ = nullptr;
    PFN_xrDestroyFaceTrackerANDROID destroy_face_tracker_android_ = nullptr;
    PFN_xrGetFaceStateANDROID get_face_state_android_ = nullptr;
    XrFaceTrackerANDROID face_tracker_android_ = XR_NULL_HANDLE;

    PFN_xrCreateFacialTrackerHTC create_facial_tracker_htc_ = nullptr;
    PFN_xrDestroyFacialTrackerHTC destroy_facial_tracker_htc_ = nullptr;
    PFN_xrGetFacialExpressionsHTC get_facial_expressions_htc_ = nullptr;
    XrFacialTrackerHTC htc_eye_tracker_ = XR_NULL_HANDLE;
    XrFacialTrackerHTC htc_lip_tracker_ = XR_NULL_HANDLE;

    XrSession session_ = XR_NULL_HANDLE;
    XrTrackerCaps caps_{};
    HandTrackingMode hand_mode_ = HandTrackingMode::Off;
    uint32_t hand_seq_ = 0;
    bool simultaneous_hands_active_ = false;
    bool logged_hand_tracking_ = false;

    PFN_xrCreateHandTrackerEXT create_hand_tracker_ext_ = nullptr;
    PFN_xrDestroyHandTrackerEXT destroy_hand_tracker_ext_ = nullptr;
    PFN_xrLocateHandJointsEXT locate_hand_joints_ext_ = nullptr;
    XrHandTrackerEXT left_hand_tracker_ = XR_NULL_HANDLE;
    XrHandTrackerEXT right_hand_tracker_ = XR_NULL_HANDLE;

    std::atomic<uint64_t> social_conf_accepted_{0};
    std::atomic<uint64_t> social_conf_zero_{0};
    std::atomic<uint64_t> social_conf_rej_left_{0};
    std::atomic<uint64_t> social_conf_rej_right_{0};
    std::atomic<uint64_t> social_conf_rej_both_{0};
    std::mutex social_conf_log_mu_;
    float social_conf_min_seen_ = 1.0f;
    double last_social_conf_log_ms_ = 0.0;
    bool social_conf_logged_once_ = false;
    void RecordSocialGazeConfidence(const XrEyeGazesFB& gazes, bool valid_l, bool valid_r);

#ifdef XR_META_simultaneous_hands_and_controllers
    PFN_xrResumeSimultaneousHandsAndControllersTrackingMETA resume_simultaneous_hands_meta_ = nullptr;
    PFN_xrPauseSimultaneousHandsAndControllersTrackingMETA pause_simultaneous_hands_meta_ = nullptr;
#endif

    void DestroyHandTrackers();

    void CreatePendingEyeFaceTrackers(bool is_retry);
    bool HasPendingEyeFaceTrackers() const;
    double last_tracker_retry_ms_ = 0.0;
    int tracker_retry_count_ = 0;
    bool logged_face_eye_ = false;
};

} // namespace pyrolinkvr
