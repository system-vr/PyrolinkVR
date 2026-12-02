#pragma once

#include "tracking/tracking_uplink.h"

#include <openxr/openxr.h>

namespace pyrolinkvr {

struct XrTrackerCaps {
    bool has_eye_gaze = false;
    bool has_fb_eye_social = false;
    bool has_fb_face2 = false;
    bool has_fb_face1 = false;
    bool has_android_face = false;
    bool has_htc_facial = false;

    bool supports_eye_gaze = false;
    bool supports_fb_eye_social = false;
    bool supports_fb_face2 = false;
    bool supports_fb_face1 = false;
    bool supports_android_face = false;
    bool supports_htc_eye = false;
    bool supports_htc_lip = false;
};

class XrTrackerManager {
public:
    void LoadProcs(XrInstance instance, const XrTrackerCaps& caps);
    void CreateTrackers(XrSession session, const XrTrackerCaps& caps);
    void Sample(XrSpace view_space, XrTime display_time,
                bool& have_gaze, XrPosef& gaze_pose, FaceEyeSample& sample);
    bool SampleEyeGazeOnly(XrSpace view_space, XrTime display_time, XrPosef& gaze_pose_out);
    void Shutdown();

private:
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

    bool logged_face_eye_ = false;
};

} // namespace pyrolinkvr
