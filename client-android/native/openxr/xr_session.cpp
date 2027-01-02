// PyrolinkVR client OpenXR session implementation. See xr_session.h.
#include "xr_session.h"
#include "tracking/tracking_uplink.h"
#include "log.h"

#ifdef __ANDROID__
#include <android/log.h>
#endif
#include <time.h>
#include <unistd.h>
#include <cmath>
#include <cstring>
#include <algorithm>
#include <array>
#include <chrono>

#define LOG_TAG "PyrolinkXR"
#ifdef __ANDROID__
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, LOG_TAG, __VA_ARGS__)
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, __VA_ARGS__)
#else
#define LOGI(...) CLOG(__VA_ARGS__)
#define LOGE(...) CLOG(__VA_ARGS__)
#endif

namespace pyrolinkvr {
namespace {

int64_t NowNs() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
}

const char* XrResultString(XrResult r) {
    switch (r) {
        case XR_SUCCESS: return "XR_SUCCESS";
        case XR_TIMEOUT_EXPIRED: return "XR_TIMEOUT_EXPIRED";
        case XR_SESSION_LOSS_PENDING: return "XR_SESSION_LOSS_PENDING";
        case XR_EVENT_UNAVAILABLE: return "XR_EVENT_UNAVAILABLE";
        case XR_ERROR_RUNTIME_FAILURE: return "XR_ERROR_RUNTIME_FAILURE";
        case XR_ERROR_INSTANCE_LOST: return "XR_ERROR_INSTANCE_LOST";
        case XR_ERROR_SESSION_LOST: return "XR_ERROR_SESSION_LOST";
        case XR_ERROR_SESSION_NOT_RUNNING: return "XR_ERROR_SESSION_NOT_RUNNING";
        case XR_ERROR_EXTENSION_NOT_PRESENT: return "XR_ERROR_EXTENSION_NOT_PRESENT";
        case XR_ERROR_FEATURE_UNSUPPORTED: return "XR_ERROR_FEATURE_UNSUPPORTED";
        case XR_ERROR_FUNCTION_UNSUPPORTED: return "XR_ERROR_FUNCTION_UNSUPPORTED";
        case XR_ERROR_VALIDATION_FAILURE: return "XR_ERROR_VALIDATION_FAILURE";
        case XR_ERROR_INITIALIZATION_FAILED: return "XR_ERROR_INITIALIZATION_FAILED";
        case XR_ERROR_API_VERSION_UNSUPPORTED: return "XR_ERROR_API_VERSION_UNSUPPORTED";
        case XR_ERROR_LIMIT_REACHED: return "XR_ERROR_LIMIT_REACHED";
        case XR_ERROR_SIZE_INSUFFICIENT: return "XR_ERROR_SIZE_INSUFFICIENT";
        case XR_ERROR_HANDLE_INVALID: return "XR_ERROR_HANDLE_INVALID";
        case XR_ERROR_RUNTIME_UNAVAILABLE: return "XR_ERROR_RUNTIME_UNAVAILABLE";
        default: return "XR_ERROR(other)";
    }
}

// Logs an XrResult with its numeric value so an unmapped code is still diagnosable.
void LogXrResult(const char* what, XrResult r) {
    CLOG("%s: %s (%d)", what, XrResultString(r), (int)r);
}

// Polls the event queue and tracks session state. Returns false if the session was lost.
// space_generation is incremented whenever the runtime moves the reference space, so the
// caller can discard poses recorded in the old space.
bool PumpEvents(XrInstance instance, XrSession session, bool& running, bool& ready,
                bool& focused, uint64_t& space_generation, float* current_refresh_hz_out = nullptr,
                bool* interaction_profile_changed_out = nullptr,
                int* perf_thermal_change_out = nullptr,
                bool* was_stopping_io = nullptr,
                bool* resumed_from_stop_out = nullptr) {
    while (true) {
        XrEventDataBuffer event{XR_TYPE_EVENT_DATA_BUFFER};
        XrResult r = xrPollEvent(instance, &event);
        if (r == XR_EVENT_UNAVAILABLE) break;
        if (r != XR_SUCCESS) { LOGE("xrPollEvent: %s", XrResultString(r)); return false; }

        if (event.type == XR_TYPE_EVENT_DATA_REFERENCE_SPACE_CHANGE_PENDING) {
            // The runtime re-created the tracking space (a recenter, or the floor estimate
            // settling). Every pose recorded before this is expressed in the OLD space, so
            // keeping them makes the view jump -- and the headset's first floor estimate can
            // be a metre off, which is exactly the initial floor height jump if ignored.
            auto* sc = reinterpret_cast<XrEventDataReferenceSpaceChangePending*>(&event);
            const XrVector3f& p = sc->poseInPreviousSpace.position;
            CLOG("reference space %d moved by %.3f m (recentered); discarding old poses",
                 (int)sc->referenceSpaceType, std::sqrt(p.x * p.x + p.y * p.y + p.z * p.z));
                        // Which space moved matters: LOCAL (2) is the parent LOCAL_FLOOR derives from, so a
                        // LOCAL recenter shifts the floor origin too. Logging the type makes a height jump
                        // attributable instead of mysterious.
            space_generation++;
        } else if (event.type == XR_TYPE_EVENT_DATA_SESSION_STATE_CHANGED) {
            auto* sc = reinterpret_cast<XrEventDataSessionStateChanged*>(&event);
                    CLOG("session state -> %d", (int)sc->state);
            switch (sc->state) {
                case XR_SESSION_STATE_READY: {
                    XrSessionBeginInfo begin{XR_TYPE_SESSION_BEGIN_INFO};
                    begin.primaryViewConfigurationType = XR_VIEW_CONFIGURATION_TYPE_PRIMARY_STEREO;
                    r = xrBeginSession(session, &begin);
                            if (r != XR_SUCCESS) { LogXrResult("xrBeginSession", r); return false; }
                            CLOG("xrBeginSession ok");
                    ready = true;
                            // The runtime only advances to SYNCHRONIZED/VISIBLE once the app starts
                            // calling xrWaitFrame/xrEndFrame. Mark running here (as the YVR sample
                            // does) so the frame loop drives the session forward; gating on
                            // SYNCHRONIZED would deadlock (it never arrives without xrWaitFrame).
                            running = true;
                    if (was_stopping_io != nullptr && *was_stopping_io) {
                        *was_stopping_io = false;
                        if (resumed_from_stop_out != nullptr) *resumed_from_stop_out = true;
                    }
                    break;
                }
                case XR_SESSION_STATE_SYNCHRONIZED:
                case XR_SESSION_STATE_VISIBLE:
                    running = true;
                    focused = false;
                    break;
                case XR_SESSION_STATE_FOCUSED:
                    running = true;
                    focused = true;
                    break;
                case XR_SESSION_STATE_STOPPING:
                    running = false;
                    focused = false;
                    if (was_stopping_io != nullptr) *was_stopping_io = true;
                    xrEndSession(session);
                    break;
                case XR_SESSION_STATE_EXITING:
                case XR_SESSION_STATE_LOSS_PENDING:
                    running = false;
                    focused = false;
                    return false;
                default:
                    break;
            }
        } else if (event.type == XR_TYPE_EVENT_DATA_INSTANCE_LOSS_PENDING) {
            running = false;
            return false;
        } else if (event.type == XR_TYPE_EVENT_DATA_INTERACTION_PROFILE_CHANGED) {
            if (interaction_profile_changed_out) {
                *interaction_profile_changed_out = true;
            }
        } else if (event.type == XR_TYPE_EVENT_DATA_DISPLAY_REFRESH_RATE_CHANGED_FB) {
            auto* dr = reinterpret_cast<XrEventDataDisplayRefreshRateChangedFB*>(&event);
            CLOG("display refresh rate changed: %.1f -> %.1f Hz",
                 dr->fromDisplayRefreshRate, dr->toDisplayRefreshRate);
            if (current_refresh_hz_out && std::isfinite(dr->toDisplayRefreshRate) &&
                dr->toDisplayRefreshRate >= 50.0f &&
                dr->toDisplayRefreshRate <= 241.0f) {
                *current_refresh_hz_out = dr->toDisplayRefreshRate;
            }
        } else if (event.type == XR_TYPE_EVENT_DATA_PERF_SETTINGS_EXT) {
            auto* pe = reinterpret_cast<XrEventDataPerfSettingsEXT*>(&event);
            CLOG("XR_EXT_performance_settings notification: domain=%d subDomain=%d from=%d to=%d",
                 (int)pe->domain, (int)pe->subDomain, (int)pe->fromLevel, (int)pe->toLevel);
            if (perf_thermal_change_out) {
                if (pe->toLevel == XR_PERF_SETTINGS_NOTIF_LEVEL_WARNING_EXT ||
                    pe->toLevel == XR_PERF_SETTINGS_NOTIF_LEVEL_IMPAIRED_EXT) {
                    *perf_thermal_change_out = 1;
                } else if (pe->toLevel == XR_PERF_SETTINGS_NOTIF_LEVEL_NORMAL_EXT) {
                    *perf_thermal_change_out = -1;
                }
            }
        }
    }
    return true;
}

} // namespace

bool XrSessionManager::CreateInstanceAndSystem(void* application_vm, void* application_activity,
                                               std::string& error) {
    CLOG("CreateInstanceAndSystem begin (vm=%p activity=%p)", application_vm, application_activity);

#ifdef __ANDROID__
    // --- initialise the Android loader ---
    // The YVR loader needs xrInitializeLoaderKHR with the app's JavaVM + context before
    // any other OpenXR call; without it, runtime discovery fails (INITIALIZATION_FAILED).
    PFN_xrInitializeLoaderKHR initialize_loader = nullptr;
    XrResult lr = xrGetInstanceProcAddr(XR_NULL_HANDLE, "xrInitializeLoaderKHR",
                                        reinterpret_cast<PFN_xrVoidFunction*>(&initialize_loader));
    if (lr == XR_SUCCESS && initialize_loader) {
        XrLoaderInitInfoAndroidKHR loader_init{XR_TYPE_LOADER_INIT_INFO_ANDROID_KHR};
        loader_init.applicationVM = application_vm;
        loader_init.applicationContext = application_activity;
        lr = initialize_loader(reinterpret_cast<const XrLoaderInitInfoBaseHeaderKHR*>(&loader_init));
        CLOG("xrInitializeLoaderKHR: %s (%d)", XrResultString(lr), (int)lr);
    } else {
        CLOG("xrInitializeLoaderKHR not available (%d) - continuing", (int)lr);
    }

    // --- instance ---
    XrInstanceCreateInfoAndroidKHR android_info{XR_TYPE_INSTANCE_CREATE_INFO_ANDROID_KHR};
    android_info.applicationVM = application_vm;
    android_info.applicationActivity = application_activity;

    // vulkan_enable2 lets OpenXR create the Vulkan device (what the YVR runtime requires);
    // android_create_instance carries the JavaVM/Activity.
    std::vector<const char*> extensions = {
        XR_KHR_VULKAN_ENABLE2_EXTENSION_NAME,
        XR_KHR_ANDROID_CREATE_INSTANCE_EXTENSION_NAME,
    };
#else
    (void)application_vm;
    (void)application_activity;
    std::vector<const char*> extensions = {
        XR_KHR_VULKAN_ENABLE2_EXTENSION_NAME,
    };
#endif

    // LOCAL_FLOOR gives an origin on the floor. Plain LOCAL puts the origin at the head's
    // starting position, so the reported height is ~0 and SteamVR places the player below
    // its floor. Requested only if the runtime offers it: enabling an unsupported extension
    // fails xrCreateInstance outright.
    has_local_floor_ = false;
    has_perf_settings_ = false;
    has_thread_settings_ = false;
    has_layer_settings_ = false;
    has_display_refresh_rate_ = false;
    has_fb_foveation_ = false;
    has_fb_foveation_config_ = false;
    has_fb_foveation_vulkan_ = false;
    has_fb_swapchain_update_ = false;
    has_vk_fdm_ = false;
    has_foveation_fdm_ = false;
    has_convert_timespec_ = false;
    has_valve_frame_controller_ = false;
    tracker_caps_ = XrTrackerCaps{};
    uint32_t ext_count = 0;
    if (xrEnumerateInstanceExtensionProperties(nullptr, 0, &ext_count, nullptr) == XR_SUCCESS && ext_count > 0) {
        std::vector<XrExtensionProperties> props(ext_count, {XR_TYPE_EXTENSION_PROPERTIES});
        if (xrEnumerateInstanceExtensionProperties(nullptr, ext_count, &ext_count, props.data()) == XR_SUCCESS) {
            for (uint32_t i = 0; i < ext_count; i++) {
                if (strcmp(props[i].extensionName, XR_EXT_LOCAL_FLOOR_EXTENSION_NAME) == 0) {
                    has_local_floor_ = true;
                } else if (strcmp(props[i].extensionName, XR_EXT_PERFORMANCE_SETTINGS_EXTENSION_NAME) == 0) {
                    has_perf_settings_ = true;
#ifdef __ANDROID__
                } else if (strcmp(props[i].extensionName, XR_KHR_ANDROID_THREAD_SETTINGS_EXTENSION_NAME) == 0) {
                    has_thread_settings_ = true;
#endif
                } else if (strcmp(props[i].extensionName, XR_FB_COMPOSITION_LAYER_SETTINGS_EXTENSION_NAME) == 0) {
                    has_layer_settings_ = true;
                } else if (strcmp(props[i].extensionName, XR_FB_DISPLAY_REFRESH_RATE_EXTENSION_NAME) == 0) {
                    has_display_refresh_rate_ = true;
                } else if (strcmp(props[i].extensionName, XR_FB_FOVEATION_EXTENSION_NAME) == 0) {
                    has_fb_foveation_ = true;
                } else if (strcmp(props[i].extensionName, XR_FB_FOVEATION_CONFIGURATION_EXTENSION_NAME) == 0) {
                    has_fb_foveation_config_ = true;
                } else if (strcmp(props[i].extensionName, XR_FB_FOVEATION_VULKAN_EXTENSION_NAME) == 0) {
                    has_fb_foveation_vulkan_ = true;
                } else if (strcmp(props[i].extensionName, XR_FB_SWAPCHAIN_UPDATE_STATE_EXTENSION_NAME) == 0) {
                    has_fb_swapchain_update_ = true;
                } else if (strcmp(props[i].extensionName, XR_FB_SPACE_WARP_EXTENSION_NAME) == 0) {
                    has_fb_space_warp_ = true;
                } else if (strcmp(props[i].extensionName, XR_KHR_CONVERT_TIMESPEC_TIME_EXTENSION_NAME) == 0) {
                    has_convert_timespec_ = true;
                } else if (strcmp(props[i].extensionName, XR_VALVE_FRAME_CONTROLLER_INTERACTION_EXTENSION_NAME) == 0) {
                    has_valve_frame_controller_ = true;
                } else if (strcmp(props[i].extensionName, XR_EXT_EYE_GAZE_INTERACTION_EXTENSION_NAME) == 0) {
                    tracker_caps_.has_eye_gaze = true;
                } else if (strcmp(props[i].extensionName, XR_FB_EYE_TRACKING_SOCIAL_EXTENSION_NAME) == 0) {
                    tracker_caps_.has_fb_eye_social = true;
                } else if (strcmp(props[i].extensionName, XR_FB_FACE_TRACKING2_EXTENSION_NAME) == 0) {
                    tracker_caps_.has_fb_face2 = true;
                } else if (strcmp(props[i].extensionName, XR_FB_FACE_TRACKING_EXTENSION_NAME) == 0) {
                    tracker_caps_.has_fb_face1 = true;
                } else if (strcmp(props[i].extensionName, XR_ANDROID_FACE_TRACKING_EXTENSION_NAME) == 0) {
                    tracker_caps_.has_android_face = true;
                } else if (strcmp(props[i].extensionName, XR_HTC_FACIAL_TRACKING_EXTENSION_NAME) == 0) {
                    tracker_caps_.has_htc_facial = true;
                } else if (strcmp(props[i].extensionName, XR_EXT_HAND_TRACKING_EXTENSION_NAME) == 0) {
                    tracker_caps_.has_hand_tracking = true;
#ifdef XR_EXT_hand_tracking_data_source
                } else if (strcmp(props[i].extensionName, XR_EXT_HAND_TRACKING_DATA_SOURCE_EXTENSION_NAME) == 0) {
                    tracker_caps_.has_hand_data_source = true;
#endif
#ifdef XR_META_simultaneous_hands_and_controllers
                } else if (strcmp(props[i].extensionName, XR_META_SIMULTANEOUS_HANDS_AND_CONTROLLERS_EXTENSION_NAME) == 0) {
                    tracker_caps_.has_simultaneous_hands = true;
#endif
#ifdef XR_FB_hand_tracking_aim
                } else if (strcmp(props[i].extensionName, XR_FB_HAND_TRACKING_AIM_EXTENSION_NAME) == 0) {
                    tracker_caps_.has_hand_tracking_aim = true;
#endif
                }
            }
        }
    }
    if (has_local_floor_) {
        extensions.push_back(XR_EXT_LOCAL_FLOOR_EXTENSION_NAME);
        CLOG("XR_EXT_local_floor available: using a floor-relative origin");
    } else {
        CLOG("XR_EXT_local_floor NOT available: origin is head-relative, applying a height offset");
    }
    if (has_perf_settings_) {
        extensions.push_back(XR_EXT_PERFORMANCE_SETTINGS_EXTENSION_NAME);
    }
    if (has_fb_space_warp_) {
        extensions.push_back(XR_FB_SPACE_WARP_EXTENSION_NAME);
        CLOG("XR_FB_space_warp available");
    }
#ifdef __ANDROID__
    if (has_thread_settings_) {
        extensions.push_back(XR_KHR_ANDROID_THREAD_SETTINGS_EXTENSION_NAME);
    }
#endif
    if (has_layer_settings_) {
        extensions.push_back(XR_FB_COMPOSITION_LAYER_SETTINGS_EXTENSION_NAME);
        layer_flags_.store(
            XR_COMPOSITION_LAYER_SETTINGS_QUALITY_SUPER_SAMPLING_BIT_FB |
            XR_COMPOSITION_LAYER_SETTINGS_QUALITY_SHARPENING_BIT_FB,
            std::memory_order_relaxed);
        CLOG("XR_FB_composition_layer_settings available: enabling supersample+sharpen");
    }
    if (has_display_refresh_rate_) {
        extensions.push_back(XR_FB_DISPLAY_REFRESH_RATE_EXTENSION_NAME);
    }
    if (has_fb_foveation_) {
        extensions.push_back(XR_FB_FOVEATION_EXTENSION_NAME);
    }
    if (has_fb_foveation_config_) {
        extensions.push_back(XR_FB_FOVEATION_CONFIGURATION_EXTENSION_NAME);
    }
    if (has_fb_foveation_vulkan_) {
        extensions.push_back(XR_FB_FOVEATION_VULKAN_EXTENSION_NAME);
    }
    if (has_fb_swapchain_update_) {
        extensions.push_back(XR_FB_SWAPCHAIN_UPDATE_STATE_EXTENSION_NAME);
    }
    if (has_convert_timespec_) {
        extensions.push_back(XR_KHR_CONVERT_TIMESPEC_TIME_EXTENSION_NAME);
    }
    if (has_valve_frame_controller_) {
        extensions.push_back(XR_VALVE_FRAME_CONTROLLER_INTERACTION_EXTENSION_NAME);
        CLOG("OpenXR: enabling %s", XR_VALVE_FRAME_CONTROLLER_INTERACTION_EXTENSION_NAME);
    }
    if (tracker_caps_.has_eye_gaze) extensions.push_back(XR_EXT_EYE_GAZE_INTERACTION_EXTENSION_NAME);
    if (tracker_caps_.has_fb_eye_social) extensions.push_back(XR_FB_EYE_TRACKING_SOCIAL_EXTENSION_NAME);
    if (tracker_caps_.has_fb_face2) extensions.push_back(XR_FB_FACE_TRACKING2_EXTENSION_NAME);
    else if (tracker_caps_.has_fb_face1) extensions.push_back(XR_FB_FACE_TRACKING_EXTENSION_NAME);
    if (tracker_caps_.has_android_face) extensions.push_back(XR_ANDROID_FACE_TRACKING_EXTENSION_NAME);
    if (tracker_caps_.has_htc_facial) extensions.push_back(XR_HTC_FACIAL_TRACKING_EXTENSION_NAME);
    if (tracker_caps_.has_hand_tracking) extensions.push_back(XR_EXT_HAND_TRACKING_EXTENSION_NAME);
#ifdef XR_EXT_hand_tracking_data_source
    if (tracker_caps_.has_hand_tracking && tracker_caps_.has_hand_data_source)
        extensions.push_back(XR_EXT_HAND_TRACKING_DATA_SOURCE_EXTENSION_NAME);
#endif
#ifdef XR_META_simultaneous_hands_and_controllers
    if (tracker_caps_.has_hand_tracking && tracker_caps_.has_simultaneous_hands)
        extensions.push_back(XR_META_SIMULTANEOUS_HANDS_AND_CONTROLLERS_EXTENSION_NAME);
#endif
#ifdef XR_FB_hand_tracking_aim
    if (tracker_caps_.has_hand_tracking && tracker_caps_.has_hand_tracking_aim) {
        extensions.push_back(XR_FB_HAND_TRACKING_AIM_EXTENSION_NAME);
        CLOG("openxr: enabling %s for stabilized hand-tracking lobby aim",
             XR_FB_HAND_TRACKING_AIM_EXTENSION_NAME);
    }
#endif

    XrInstanceCreateInfo ici{XR_TYPE_INSTANCE_CREATE_INFO};
#ifdef __ANDROID__
    ici.next = &android_info;
#else
    ici.next = nullptr;
#endif
    ici.enabledExtensionCount = (uint32_t)extensions.size();
    ici.enabledExtensionNames = extensions.data();
    strncpy(ici.applicationInfo.applicationName, "PyrolinkVR", XR_MAX_APPLICATION_NAME_SIZE);
    ici.applicationInfo.applicationVersion = 1;
    strncpy(ici.applicationInfo.engineName, "PyrolinkVR", XR_MAX_ENGINE_NAME_SIZE);
    ici.applicationInfo.engineVersion = 1;
    ici.applicationInfo.apiVersion = XR_API_VERSION_1_0;

    CLOG("calling xrCreateInstance");
    XrResult r = xrCreateInstance(&ici, &instance_);
    if (r != XR_SUCCESS) { LogXrResult("xrCreateInstance", r); error = std::string("xrCreateInstance: ") + XrResultString(r); return false; }
    CLOG("xrCreateInstance ok");

    // --- system ---
    XrSystemGetInfo sgi{XR_TYPE_SYSTEM_GET_INFO};
    sgi.formFactor = XR_FORM_FACTOR_HEAD_MOUNTED_DISPLAY;
    r = xrGetSystem(instance_, &sgi, &system_id_);
    if (r != XR_SUCCESS) { LogXrResult("xrGetSystem", r); error = std::string("xrGetSystem: ") + XrResultString(r); return false; }
    CLOG("xrGetSystem ok");

    auto contains_ci = [](const char* haystack, const char* needle) -> bool {
        if (!haystack || !needle) return false;
        const size_t nlen = strlen(needle);
        for (const char* p = haystack; *p; p++) {
            size_t i = 0;
            while (i < nlen && p[i]) {
                char a = p[i];
                char b = needle[i];
                if (a >= 'A' && a <= 'Z') a = char(a + ('a' - 'A'));
                if (b >= 'A' && b <= 'Z') b = char(b + ('a' - 'A'));
                if (a != b) break;
                i++;
            }
            if (i == nlen) return true;
        }
        return false;
    };

    XrInstanceProperties inst_props{XR_TYPE_INSTANCE_PROPERTIES};
    xrGetInstanceProperties(instance_, &inst_props);

    XrSystemEyeGazeInteractionPropertiesEXT gaze_props{XR_TYPE_SYSTEM_EYE_GAZE_INTERACTION_PROPERTIES_EXT};
    XrSystemEyeTrackingPropertiesFB fb_eye_props{XR_TYPE_SYSTEM_EYE_TRACKING_PROPERTIES_FB};
    XrSystemFaceTrackingProperties2FB fb_face2_props{XR_TYPE_SYSTEM_FACE_TRACKING_PROPERTIES2_FB};
    XrSystemFaceTrackingPropertiesFB fb_face1_props{XR_TYPE_SYSTEM_FACE_TRACKING_PROPERTIES_FB};
    XrSystemFaceTrackingPropertiesANDROID android_face_props{XR_TYPE_SYSTEM_FACE_TRACKING_PROPERTIES_ANDROID};
    XrSystemFacialTrackingPropertiesHTC htc_facial_props{XR_TYPE_SYSTEM_FACIAL_TRACKING_PROPERTIES_HTC};
    XrSystemHandTrackingPropertiesEXT hand_props{XR_TYPE_SYSTEM_HAND_TRACKING_PROPERTIES_EXT};
#ifdef XR_META_simultaneous_hands_and_controllers
    XrSystemSimultaneousHandsAndControllersPropertiesMETA sim_hands_props{
        XR_TYPE_SYSTEM_SIMULTANEOUS_HANDS_AND_CONTROLLERS_PROPERTIES_META};
#endif

    XrSystemProperties sys_props{XR_TYPE_SYSTEM_PROPERTIES};
    void** next_tail = &sys_props.next;
    auto chain_prop = [&](auto& s) { *next_tail = &s; next_tail = &s.next; };
    if (tracker_caps_.has_eye_gaze) chain_prop(gaze_props);
    if (tracker_caps_.has_fb_eye_social) chain_prop(fb_eye_props);
    if (tracker_caps_.has_fb_face2) chain_prop(fb_face2_props);
    else if (tracker_caps_.has_fb_face1) chain_prop(fb_face1_props);
    if (tracker_caps_.has_android_face) chain_prop(android_face_props);
    XrSystemSpaceWarpPropertiesFB sw_props{XR_TYPE_SYSTEM_SPACE_WARP_PROPERTIES_FB};
    if (has_fb_space_warp_) chain_prop(sw_props);
    if (tracker_caps_.has_htc_facial) chain_prop(htc_facial_props);
    if (tracker_caps_.has_hand_tracking) chain_prop(hand_props);
#ifdef XR_META_simultaneous_hands_and_controllers
    if (tracker_caps_.has_hand_tracking && tracker_caps_.has_simultaneous_hands) chain_prop(sim_hands_props);
#endif

    if (xrGetSystemProperties(instance_, system_id_, &sys_props) == XR_SUCCESS) {
        if (has_fb_space_warp_) {
            sw_mv_width_ = sw_props.recommendedMotionVectorImageRectWidth;
            sw_mv_height_ = sw_props.recommendedMotionVectorImageRectHeight;
            if (sw_mv_width_ == 0 || sw_mv_height_ == 0) {
                has_fb_space_warp_ = false;
            } else {
                CLOG("XR_FB_space_warp recommended MV=%ux%u", sw_mv_width_, sw_mv_height_);
            }
        }
        max_layer_count_ = sys_props.graphicsProperties.maxLayerCount;
        CLOG("OpenXR graphicsProperties: maxSwapchain=%ux%u maxLayerCount=%u",
             sys_props.graphicsProperties.maxSwapchainImageWidth,
             sys_props.graphicsProperties.maxSwapchainImageHeight,
             max_layer_count_);
        if (tracker_caps_.has_eye_gaze && gaze_props.supportsEyeGazeInteraction == XR_TRUE) {
            tracker_caps_.supports_eye_gaze = true;
            CLOG("XR_EXT_eye_gaze_interaction supported by system");
        }
        if (tracker_caps_.has_fb_eye_social && fb_eye_props.supportsEyeTracking == XR_TRUE) {
            tracker_caps_.supports_fb_eye_social = true;
            CLOG("XR_FB_eye_tracking_social supported");
        }
        if (tracker_caps_.has_fb_face2 && fb_face2_props.supportsVisualFaceTracking == XR_TRUE) {
            tracker_caps_.supports_fb_face2 = true;
            CLOG("XR_FB_face_tracking2 supported");
        } else if (tracker_caps_.has_fb_face1 && fb_face1_props.supportsFaceTracking == XR_TRUE) {
            tracker_caps_.supports_fb_face1 = true;
            CLOG("XR_FB_face_tracking supported");
        }
        if (tracker_caps_.has_android_face && android_face_props.supportsFaceTracking == XR_TRUE) {
            tracker_caps_.supports_android_face = true;
            CLOG("XR_ANDROID_face_tracking supported");
        }
        if (tracker_caps_.has_htc_facial) {
            tracker_caps_.supports_htc_eye = (htc_facial_props.supportEyeFacialTracking == XR_TRUE);
            tracker_caps_.supports_htc_lip = (htc_facial_props.supportLipFacialTracking == XR_TRUE);
            if (tracker_caps_.supports_htc_eye || tracker_caps_.supports_htc_lip) {
                CLOG("XR_HTC_facial_tracking supported (eye=%d lip=%d)",
                     (int)tracker_caps_.supports_htc_eye, (int)tracker_caps_.supports_htc_lip);
            }
        }
        if (tracker_caps_.has_hand_tracking && hand_props.supportsHandTracking == XR_TRUE) {
            tracker_caps_.supports_hand_tracking = true;
#ifdef XR_META_simultaneous_hands_and_controllers
            if (tracker_caps_.has_simultaneous_hands &&
                sim_hands_props.supportsSimultaneousHandsAndControllers == XR_TRUE) {
                tracker_caps_.supports_simultaneous_hands = true;
            }
#endif
            CLOG("XR_EXT_hand_tracking supported (data_source=%d simultaneous=%d)",
                 (int)tracker_caps_.has_hand_data_source,
                 (int)tracker_caps_.supports_simultaneous_hands);
        }
    }
    traits_ = ReadLocalDeviceTraits(inst_props.runtimeName, sys_props.systemName);
    if (yvr_hint_) {
        traits_.is_yvr_runtime = true;
    }
    is_yvr_runtime_ = traits_.is_yvr_runtime;
    CLOG("OpenXR runtime='%s' system='%s' mfg='%s' model='%s' family='%s' (yvr_quirk=%d)",
         inst_props.runtimeName, sys_props.systemName,
         traits_.manufacturer.c_str(), traits_.model.c_str(),
         traits_.controller_family.c_str(), (int)is_yvr_runtime_);
    if ((is_yvr_runtime_ || !traits_.allow_space_warp) && has_fb_space_warp_) {
        has_fb_space_warp_ = false;
        sw_mv_width_ = 0;
        sw_mv_height_ = 0;
        CLOG("XR_FB_space_warp disabled on %s (%s); Auto will use Half-Rate Lock",
             traits_.controller_family.c_str(), inst_props.runtimeName);
    }

    // --- load the vulkan_enable2 and face/eye entry points ---
    auto load = [&](const char* name, void** fn) {
        XrResult pr = xrGetInstanceProcAddr(instance_, name, reinterpret_cast<PFN_xrVoidFunction*>(fn));
        if (pr != XR_SUCCESS) CLOG("proc %s: %s (%d)", name, XrResultString(pr), (int)pr);
        return pr == XR_SUCCESS;
    };
    trackers_.LoadProcs(instance_, tracker_caps_);
    bool ok = load("xrGetVulkanGraphicsRequirements2KHR", (void**)&get_vk_requirements2_);
    ok &= load("xrCreateVulkanInstanceKHR", (void**)&create_vk_instance_);
    ok &= load("xrGetVulkanGraphicsDevice2KHR", (void**)&get_vk_device2_);
    ok &= load("xrCreateVulkanDeviceKHR", (void**)&create_vk_device_);
    if (!ok) { error = "vulkan_enable2 entry points missing"; return false; }

    if (has_display_refresh_rate_) {
        load("xrEnumerateDisplayRefreshRatesFB", (void**)&enumerate_refresh_rates_fb_);
        load("xrGetDisplayRefreshRateFB", (void**)&get_refresh_rate_fb_);
        load("xrRequestDisplayRefreshRateFB", (void**)&request_refresh_rate_fb_);
    }
    if (has_fb_foveation_ && has_fb_swapchain_update_) {
        load("xrCreateFoveationProfileFB", (void**)&create_foveation_profile_fb_);
        load("xrDestroyFoveationProfileFB", (void**)&destroy_foveation_profile_fb_);
        load("xrUpdateSwapchainFB", (void**)&update_swapchain_fb_);
    }
    if (has_convert_timespec_) {
        load("xrConvertTimespecTimeToTimeKHR", (void**)&convert_timespec_to_time_);
    }

    // --- view configuration ---
    uint32_t view_count = 0;
    r = xrEnumerateViewConfigurationViews(instance_, system_id_, view_config_, 0, &view_count, nullptr);
    if (r != XR_SUCCESS || view_count == 0 || view_count > 2) { error = "unexpected stereo view count"; return false; }
    eye_count_ = view_count;
    config_views_.assign(view_count, {XR_TYPE_VIEW_CONFIGURATION_VIEW});
    r = xrEnumerateViewConfigurationViews(instance_, system_id_, view_config_, view_count, &view_count,
                                          config_views_.data());
    if (r != XR_SUCCESS) { error = std::string("EnumerateViewConfigurationViews: ") + XrResultString(r); return false; }
    views_.assign(view_count, {XR_TYPE_VIEW});
    CLOG("view config: %u eyes", eye_count_);
    return true;
}

bool XrSessionManager::CreateVulkanDevice(std::string& error) {
    // Graphics requirements first (the runtime validates this was called).
    XrGraphicsRequirementsVulkan2KHR req{XR_TYPE_GRAPHICS_REQUIREMENTS_VULKAN2_KHR};
    XrResult r = get_vk_requirements2_(instance_, system_id_, &req);
    if (r != XR_SUCCESS) { error = std::string("GetVulkanGraphicsRequirements2: ") + XrResultString(r); return false; }
    CLOG("Vulkan api requirement: min %llu max %llu",
         (unsigned long long)req.minApiVersionSupported, (unsigned long long)req.maxApiVersionSupported);

    // --- Vulkan instance, created through OpenXR ---
    // SteamVR/OpenXR on Steam Frame caps XR_KHR_vulkan_enable2 instance creation at
    // Vulkan 1.2 even though Turnip reports 1.4. Clamp to 1.2 within [min, max].
    uint32_t target_vk_api = VK_API_VERSION_1_2;
    const uint32_t min_vk_api = VK_MAKE_API_VERSION(
        0,
        XR_VERSION_MAJOR(req.minApiVersionSupported),
        XR_VERSION_MINOR(req.minApiVersionSupported),
        0);
    const uint32_t max_vk_api = VK_MAKE_API_VERSION(
        0,
        XR_VERSION_MAJOR(req.maxApiVersionSupported),
        XR_VERSION_MINOR(req.maxApiVersionSupported),
        0);
    if (target_vk_api > max_vk_api && max_vk_api >= VK_API_VERSION_1_0) {
        target_vk_api = max_vk_api;
    }
    if (target_vk_api < min_vk_api) {
        target_vk_api = min_vk_api;
    }
    CLOG("Vulkan instance target apiVersion: %u.%u (runtime [%u.%u .. %u.%u])",
         VK_API_VERSION_MAJOR(target_vk_api), VK_API_VERSION_MINOR(target_vk_api),
         VK_API_VERSION_MAJOR(min_vk_api), VK_API_VERSION_MINOR(min_vk_api),
         VK_API_VERSION_MAJOR(max_vk_api), VK_API_VERSION_MINOR(max_vk_api));

    vk_app_info_ = {VK_STRUCTURE_TYPE_APPLICATION_INFO};
    vk_app_info_.pApplicationName = "PyrolinkVR";
    vk_app_info_.applicationVersion = 1;
    vk_app_info_.pEngineName = "PyrolinkVR";
    vk_app_info_.engineVersion = 1;
    vk_app_info_.apiVersion = target_vk_api;

    vk_instance_info_ = {VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO};
    vk_instance_info_.pApplicationInfo = &vk_app_info_;

    XrVulkanInstanceCreateInfoKHR vici{XR_TYPE_VULKAN_INSTANCE_CREATE_INFO_KHR};
    vici.systemId = system_id_;
    vici.pfnGetInstanceProcAddr = &vkGetInstanceProcAddr;
    vici.vulkanCreateInfo = &vk_instance_info_;
    VkResult vr = VK_SUCCESS;
    r = create_vk_instance_(instance_, &vici, &vk_instance_, &vr);
    if (r != XR_SUCCESS || vr != VK_SUCCESS) {
        error = "CreateVulkanInstanceKHR failed: xr=" + std::string(XrResultString(r)) + " vk=" + std::to_string((int)vr);
        CLOG("%s", error.c_str()); return false;
    }
    CLOG("CreateVulkanInstanceKHR ok");

    // --- physical device the runtime wants ---
    XrVulkanGraphicsDeviceGetInfoKHR dgi{XR_TYPE_VULKAN_GRAPHICS_DEVICE_GET_INFO_KHR};
    dgi.systemId = system_id_;
    dgi.vulkanInstance = vk_instance_;
    r = get_vk_device2_(instance_, &dgi, &physical_);
    if (r != XR_SUCCESS) { error = std::string("GetVulkanGraphicsDevice2: ") + XrResultString(r); return false; }

    // --- pick a graphics queue family ---
    uint32_t family_count = 0;
    vkGetPhysicalDeviceQueueFamilyProperties(physical_, &family_count, nullptr);
    std::vector<VkQueueFamilyProperties> families(family_count);
    vkGetPhysicalDeviceQueueFamilyProperties(physical_, &family_count, families.data());
    queue_family_ = UINT32_MAX;
    for (uint32_t i = 0; i < family_count; i++) {
        if (families[i].queueFlags & VK_QUEUE_GRAPHICS_BIT) { queue_family_ = i; break; }
    }
    if (queue_family_ == UINT32_MAX) { error = "no graphics queue family"; return false; }

    // --- features the codec decoder needs (subgroup ops, size control, int16, 8-bit storage) ---
    vk_device_extensions_.clear();
    has_vk_fdm_ = false;
    has_nonsub_fdm_ = false;
    supports_ahb_ycbcr_ = false;

    VkPhysicalDeviceProperties phys_props{};
    vkGetPhysicalDeviceProperties(physical_, &phys_props);
    const uint32_t effective_vk_api = std::min(phys_props.apiVersion, vk_app_info_.apiVersion);
    const bool is_vk12 = effective_vk_api >= VK_API_VERSION_1_2;
    const bool is_vk13 = effective_vk_api >= VK_API_VERSION_1_3;

    std::vector<VkExtensionProperties> dev_exts;
    uint32_t dev_ext_count = 0;
    if (vkEnumerateDeviceExtensionProperties(physical_, nullptr, &dev_ext_count, nullptr) == VK_SUCCESS && dev_ext_count > 0) {
        dev_exts.resize(dev_ext_count);
        if (vkEnumerateDeviceExtensionProperties(physical_, nullptr, &dev_ext_count, dev_exts.data()) != VK_SUCCESS) {
            dev_exts.clear();
        }
    }
    auto has_dev_ext = [&](const char* name) -> bool {
        for (const auto& e : dev_exts) {
            if (strcmp(e.extensionName, name) == 0) return true;
        }
        return false;
    };
    auto add_dev_ext = [&](const char* name) {
        for (const char* existing : vk_device_extensions_) {
            if (strcmp(existing, name) == 0) return;
        }
        vk_device_extensions_.push_back(name);
    };

    const bool has_16bit_ext = has_dev_ext(VK_KHR_16BIT_STORAGE_EXTENSION_NAME);
    const bool has_8bit_ext = has_dev_ext(VK_KHR_8BIT_STORAGE_EXTENSION_NAME);
    const bool has_fp16_ext = has_dev_ext(VK_KHR_SHADER_FLOAT16_INT8_EXTENSION_NAME);
    const bool has_timeline_ext = has_dev_ext(VK_KHR_TIMELINE_SEMAPHORE_EXTENSION_NAME);
    const bool has_driver_props_ext = has_dev_ext(VK_KHR_DRIVER_PROPERTIES_EXTENSION_NAME);
    const bool has_renderpass2_ext = has_dev_ext(VK_KHR_CREATE_RENDERPASS_2_EXTENSION_NAME);
    const bool has_img_fmt_list_ext = has_dev_ext(VK_KHR_IMAGE_FORMAT_LIST_EXTENSION_NAME);
    const bool has_multiview_ext = has_dev_ext(VK_KHR_MULTIVIEW_EXTENSION_NAME);
    const bool has_maint2_ext = has_dev_ext(VK_KHR_MAINTENANCE2_EXTENSION_NAME);
    const bool has_sync2_ext = has_dev_ext(VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME);
    const bool has_subgroup_ext = has_dev_ext(VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME);
    const bool dev_has_fdm_ext = has_dev_ext(VK_EXT_FRAGMENT_DENSITY_MAP_EXTENSION_NAME);
#ifdef __ANDROID__
    const bool has_ahb_ext = has_dev_ext(VK_ANDROID_EXTERNAL_MEMORY_ANDROID_HARDWARE_BUFFER_EXTENSION_NAME);
    const bool has_ycbcr_ext = has_dev_ext(VK_KHR_SAMPLER_YCBCR_CONVERSION_EXTENSION_NAME);
    const bool has_ext_mem_ext = has_dev_ext(VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME);
    const bool has_ded_alloc_ext = has_dev_ext(VK_KHR_DEDICATED_ALLOCATION_EXTENSION_NAME);
    const bool has_get_mr2_ext = has_dev_ext(VK_KHR_GET_MEMORY_REQUIREMENTS_2_EXTENSION_NAME);
    const bool has_bind_mem2_ext = has_dev_ext(VK_KHR_BIND_MEMORY_2_EXTENSION_NAME);
    const bool has_foreign_q_ext = has_dev_ext(VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME);
#endif
#if defined(__linux__) && !defined(__ANDROID__)
    const bool has_global_priority_ext = has_dev_ext(VK_KHR_GLOBAL_PRIORITY_EXTENSION_NAME);
    const bool has_ycbcr_ext = has_dev_ext(VK_KHR_SAMPLER_YCBCR_CONVERSION_EXTENSION_NAME);
    const bool has_ext_mem_ext = has_dev_ext(VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME);
    const bool has_ext_mem_fd_ext = has_dev_ext(VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME);
    const bool has_dmabuf_ext = has_dev_ext(VK_EXT_EXTERNAL_MEMORY_DMA_BUF_EXTENSION_NAME);
    const bool has_drm_mod_ext = has_dev_ext(VK_EXT_IMAGE_DRM_FORMAT_MODIFIER_EXTENSION_NAME);
    const bool has_foreign_q_ext = has_dev_ext(VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME);
    const bool has_ded_alloc_ext = has_dev_ext(VK_KHR_DEDICATED_ALLOCATION_EXTENSION_NAME);
    const bool has_get_mr2_ext = has_dev_ext(VK_KHR_GET_MEMORY_REQUIREMENTS_2_EXTENSION_NAME);
    const bool has_bind_mem2_ext = has_dev_ext(VK_KHR_BIND_MEMORY_2_EXTENSION_NAME);
#endif

    // Query supported features using a spec-compliant pNext chain for Vulkan 1.1 vs 1.2/1.3.
    VkPhysicalDeviceFeatures2 supported_features2{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2};
    VkPhysicalDeviceVulkan11Features supported_vk11{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_1_FEATURES};
    VkPhysicalDeviceVulkan12Features supported_vk12{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES};
    VkPhysicalDeviceVulkan13Features supported_vk13{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES};
    VkPhysicalDevice16BitStorageFeatures supported_16bit{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_16BIT_STORAGE_FEATURES};
    VkPhysicalDevice8BitStorageFeaturesKHR supported_8bit{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_8BIT_STORAGE_FEATURES_KHR};
    VkPhysicalDeviceShaderFloat16Int8FeaturesKHR supported_fp16_int8{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_FLOAT16_INT8_FEATURES_KHR};
    VkPhysicalDeviceTimelineSemaphoreFeaturesKHR supported_timeline{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES_KHR};
    VkPhysicalDeviceSynchronization2FeaturesKHR supported_sync2{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES_KHR};
    VkPhysicalDeviceSubgroupSizeControlFeaturesEXT supported_subgroup{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SUBGROUP_SIZE_CONTROL_FEATURES_EXT};
    VkPhysicalDeviceFragmentDensityMapFeaturesEXT supported_fdm{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FRAGMENT_DENSITY_MAP_FEATURES_EXT};
    VkPhysicalDeviceSamplerYcbcrConversionFeatures supported_ycbcr{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SAMPLER_YCBCR_CONVERSION_FEATURES};

    void** query_tail = &supported_features2.pNext;
    auto chain_query = [&](auto& s) {
        s.pNext = nullptr;
        *query_tail = &s;
        query_tail = &s.pNext;
    };
    if (is_vk12) {
        chain_query(supported_vk11);
        chain_query(supported_vk12);
    } else {
        chain_query(supported_16bit);
        if (has_8bit_ext) chain_query(supported_8bit);
        if (has_fp16_ext) chain_query(supported_fp16_int8);
        if (has_timeline_ext) chain_query(supported_timeline);
    }
    if (is_vk13) {
        chain_query(supported_vk13);
    } else {
        if (has_subgroup_ext) chain_query(supported_subgroup);
        if (has_sync2_ext) chain_query(supported_sync2);
    }
    if (dev_has_fdm_ext) {
        chain_query(supported_fdm);
    }
#if defined(__ANDROID__) || defined(__linux__)
    if (!is_vk12 && has_ycbcr_ext) {
        chain_query(supported_ycbcr);
    }
#endif
    vkGetPhysicalDeviceFeatures2(physical_, &supported_features2);

    VkPhysicalDeviceDriverProperties driver_props{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRIVER_PROPERTIES};
    VkPhysicalDeviceVulkan13Properties vk13_props{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_PROPERTIES};
    VkPhysicalDeviceSubgroupSizeControlPropertiesEXT subgroup_props{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SUBGROUP_SIZE_CONTROL_PROPERTIES_EXT};
    VkPhysicalDeviceProperties2 props2{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2};
    void** props_tail = &props2.pNext;
    auto chain_props = [&](auto& s) {
        s.pNext = nullptr;
        *props_tail = &s;
        props_tail = &s.pNext;
    };
    if (is_vk12 || has_driver_props_ext) chain_props(driver_props);
    if (is_vk13) chain_props(vk13_props);
    else if (has_subgroup_ext) chain_props(subgroup_props);
    vkGetPhysicalDeviceProperties2(physical_, &props2);

    const VkBool32 can_int16 = supported_features2.features.shaderInt16;
    const VkBool32 can_storage16 = is_vk12 ? supported_vk11.storageBuffer16BitAccess : supported_16bit.storageBuffer16BitAccess;
    const VkBool32 can_storage8 = is_vk12 ? supported_vk12.storageBuffer8BitAccess : (has_8bit_ext ? supported_8bit.storageBuffer8BitAccess : VK_FALSE);
    const VkBool32 can_fp16 = is_vk12 ? supported_vk12.shaderFloat16 : (has_fp16_ext ? supported_fp16_int8.shaderFloat16 : VK_FALSE);
    const VkBool32 can_timeline = is_vk12 ? supported_vk12.timelineSemaphore : (has_timeline_ext ? supported_timeline.timelineSemaphore : VK_FALSE);
    const VkBool32 can_sync2 = is_vk13 ? supported_vk13.synchronization2 : (has_sync2_ext ? supported_sync2.synchronization2 : VK_FALSE);
    const VkBool32 can_subgroup_ctrl = is_vk13 ? supported_vk13.subgroupSizeControl : (has_subgroup_ext ? supported_subgroup.subgroupSizeControl : VK_FALSE);
    const VkBool32 can_full_subgroups = is_vk13 ? supported_vk13.computeFullSubgroups : (has_subgroup_ext ? supported_subgroup.computeFullSubgroups : VK_FALSE);
    const VkBool32 can_fdm = dev_has_fdm_ext ? supported_fdm.fragmentDensityMap : VK_FALSE;
    const VkBool32 can_fdm_nonsub = dev_has_fdm_ext ? supported_fdm.fragmentDensityMapNonSubsampledImages : VK_FALSE;

    const uint32_t min_sg = is_vk13 ? vk13_props.minSubgroupSize : subgroup_props.minSubgroupSize;
    const uint32_t max_sg = is_vk13 ? vk13_props.maxSubgroupSize : subgroup_props.maxSubgroupSize;
    const uint32_t sg_stages = is_vk13 ? (uint32_t)vk13_props.requiredSubgroupSizeStages : (uint32_t)subgroup_props.requiredSubgroupSizeStages;
    CLOG("features (vk %u.%u.%u): shaderInt16=%d storageBuffer8BitAccess=%d storageBuffer16BitAccess=%d shaderFloat16=%d timeline=%d sync2=%d subgroupSizeControl=%d computeFullSubgroups=%d fdm=%d fdm_nonsub=%d",
         VK_VERSION_MAJOR(phys_props.apiVersion), VK_VERSION_MINOR(phys_props.apiVersion), VK_VERSION_PATCH(phys_props.apiVersion),
         (int)can_int16, (int)can_storage8, (int)can_storage16, (int)can_fp16, (int)can_timeline, (int)can_sync2,
         (int)can_subgroup_ctrl, (int)can_full_subgroups, (int)can_fdm, (int)can_fdm_nonsub);
    CLOG("gpu: driver=%d (%s) subgroup=[%u,%u] stages=0x%x maxTexelBuf=%u",
         (int)driver_props.driverID, driver_props.driverName,
         min_sg, max_sg, sg_stages, phys_props.limits.maxTexelBufferElements);

    // Fail early with a clear diagnostic only if neither 8-bit SSBO nor PyroWave's texel-buffer fallback is viable.
    if (!can_storage8 && phys_props.limits.maxTexelBufferElements < (16u << 20)) {
        error = "Vulkan GPU lacks storageBuffer8BitAccess and maxTexelBufferElements < 16M";
        CLOG("%s", error.c_str());
        return false;
    }

    // Build enabled feature chain in member structs (must outlive device for Granite/PyroWave).
    // Preserve all queried features while NEVER forcing an unsupported feature to VK_TRUE.
    vk_features2_ = supported_features2;
    vk_features2_.pNext = nullptr;
    vk11_features_ = supported_vk11;
    vk11_features_.pNext = nullptr;
    vk12_features_ = supported_vk12;
    vk12_features_.pNext = nullptr;
    vk13_features_ = supported_vk13;
    vk13_features_.pNext = nullptr;
    vk_16bit_features_ = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_16BIT_STORAGE_FEATURES};
    vk_8bit_features_ = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_8BIT_STORAGE_FEATURES_KHR};
    vk_fp16_int8_features_ = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_FLOAT16_INT8_FEATURES_KHR};
    vk_timeline_features_ = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES_KHR};
    vk_sync2_features_ = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES_KHR};
    vk_subgroup_features_ = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SUBGROUP_SIZE_CONTROL_FEATURES_EXT};
    vk_fdm_features_ = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FRAGMENT_DENSITY_MAP_FEATURES_EXT};
    vk_ycbcr_features_ = {VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SAMPLER_YCBCR_CONVERSION_FEATURES};

    void** enable_tail = &vk_features2_.pNext;
    auto chain_enable = [&](auto& s) {
        s.pNext = nullptr;
        *enable_tail = &s;
        enable_tail = &s.pNext;
    };

    if (is_vk12) {
        chain_enable(vk11_features_);
        chain_enable(vk12_features_);
    } else {
        // Granite inspects vk_device_info_.ppEnabledExtensionNames when wrapping an existing
        // VkDevice on Vulkan 1.1; VK_KHR_create_renderpass2 is a hard requirement (context.cpp)
        // and VK_KHR_16bit_storage is required for Granite to read storageBuffer16BitAccess.
        if (has_driver_props_ext) add_dev_ext(VK_KHR_DRIVER_PROPERTIES_EXTENSION_NAME);
        if (has_multiview_ext) add_dev_ext(VK_KHR_MULTIVIEW_EXTENSION_NAME);
        if (has_maint2_ext) add_dev_ext(VK_KHR_MAINTENANCE2_EXTENSION_NAME);
        if (has_renderpass2_ext) add_dev_ext(VK_KHR_CREATE_RENDERPASS_2_EXTENSION_NAME);
        if (has_img_fmt_list_ext) add_dev_ext(VK_KHR_IMAGE_FORMAT_LIST_EXTENSION_NAME);
        if (has_16bit_ext) add_dev_ext(VK_KHR_16BIT_STORAGE_EXTENSION_NAME);
        vk_16bit_features_ = supported_16bit;
        vk_16bit_features_.pNext = nullptr;
        chain_enable(vk_16bit_features_);
        if (can_storage8 && has_8bit_ext) {
            add_dev_ext(VK_KHR_8BIT_STORAGE_EXTENSION_NAME);
            vk_8bit_features_.storageBuffer8BitAccess = VK_TRUE;
            chain_enable(vk_8bit_features_);
        }
        if ((can_fp16 || supported_fp16_int8.shaderInt8) && has_fp16_ext) {
            add_dev_ext(VK_KHR_SHADER_FLOAT16_INT8_EXTENSION_NAME);
            vk_fp16_int8_features_.shaderFloat16 = can_fp16;
            vk_fp16_int8_features_.shaderInt8 = supported_fp16_int8.shaderInt8;
            chain_enable(vk_fp16_int8_features_);
        }
        if (can_timeline && has_timeline_ext) {
            add_dev_ext(VK_KHR_TIMELINE_SEMAPHORE_EXTENSION_NAME);
            vk_timeline_features_.timelineSemaphore = VK_TRUE;
            chain_enable(vk_timeline_features_);
        }
        CLOG("vk11 exts avail: rp2=%d mv=%d m2=%d fmtlist=%d drvprops=%d 16b=%d 8b=%d fp16=%d tl=%d sync2=%d sg=%d",
             (int)has_renderpass2_ext, (int)has_multiview_ext, (int)has_maint2_ext,
             (int)has_img_fmt_list_ext, (int)has_driver_props_ext, (int)has_16bit_ext,
             (int)has_8bit_ext, (int)has_fp16_ext, (int)has_timeline_ext,
             (int)has_sync2_ext, (int)has_subgroup_ext);
    }

    if (is_vk13) {
        chain_enable(vk13_features_);
    } else {
        if (has_subgroup_ext && (can_subgroup_ctrl || can_full_subgroups)) {
            add_dev_ext(VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME);
            vk_subgroup_features_.subgroupSizeControl = can_subgroup_ctrl;
            vk_subgroup_features_.computeFullSubgroups = can_full_subgroups;
            chain_enable(vk_subgroup_features_);
        }
        if (has_sync2_ext && can_sync2) {
            add_dev_ext(VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME);
            vk_sync2_features_.synchronization2 = VK_TRUE;
            chain_enable(vk_sync2_features_);
        }
    }

    if (traits_.allow_fdm_foveation && dev_has_fdm_ext && can_fdm == VK_TRUE &&
        has_fb_foveation_ && has_fb_foveation_config_ && has_fb_foveation_vulkan_ && has_fb_swapchain_update_) {
        vk_fdm_features_.fragmentDensityMap = VK_TRUE;
        vk_fdm_features_.fragmentDensityMapDynamic = VK_FALSE;
        vk_fdm_features_.fragmentDensityMapNonSubsampledImages = VK_FALSE;
        add_dev_ext(VK_EXT_FRAGMENT_DENSITY_MAP_EXTENSION_NAME);
        chain_enable(vk_fdm_features_);
        has_vk_fdm_ = true;
    } else if (traits_.allow_fdm_foveation && dev_has_fdm_ext && can_fdm == VK_TRUE && can_fdm_nonsub == VK_TRUE) {
        vk_fdm_features_.fragmentDensityMap = VK_TRUE;
        vk_fdm_features_.fragmentDensityMapDynamic = VK_FALSE;
        vk_fdm_features_.fragmentDensityMapNonSubsampledImages = VK_TRUE;
        add_dev_ext(VK_EXT_FRAGMENT_DENSITY_MAP_EXTENSION_NAME);
        chain_enable(vk_fdm_features_);
        has_nonsub_fdm_ = true;
    } else if (!traits_.allow_fdm_foveation && dev_has_fdm_ext && can_fdm == VK_TRUE) {
        CLOG("FDM disabled by device traits (allow_fdm_foveation=false); skipping VK_EXT_fragment_density_map");
        has_vk_fdm_ = false;
        has_nonsub_fdm_ = false;
    }

#ifdef __ANDROID__
    const VkBool32 can_ycbcr = is_vk12 ? supported_vk11.samplerYcbcrConversion : supported_ycbcr.samplerYcbcrConversion;
    if (has_ahb_ext && can_ycbcr == VK_TRUE && (is_vk12 || (has_ycbcr_ext && has_ext_mem_ext))) {
        add_dev_ext(VK_ANDROID_EXTERNAL_MEMORY_ANDROID_HARDWARE_BUFFER_EXTENSION_NAME);
        if (has_foreign_q_ext) {
            add_dev_ext(VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME);
            supports_foreign_queue_ = true;
        }
        if (!is_vk12) {
            add_dev_ext(VK_KHR_SAMPLER_YCBCR_CONVERSION_EXTENSION_NAME);
            add_dev_ext(VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME);
            if (has_ded_alloc_ext) add_dev_ext(VK_KHR_DEDICATED_ALLOCATION_EXTENSION_NAME);
            if (has_get_mr2_ext) add_dev_ext(VK_KHR_GET_MEMORY_REQUIREMENTS_2_EXTENSION_NAME);
            if (has_bind_mem2_ext) add_dev_ext(VK_KHR_BIND_MEMORY_2_EXTENSION_NAME);
            vk_ycbcr_features_.samplerYcbcrConversion = VK_TRUE;
            chain_enable(vk_ycbcr_features_);
        }
        supports_ahb_ycbcr_ = true;
        CLOG("xr: zero-copy Android AHardwareBuffer + VkSamplerYcbcrConversion enabled");
    }
#elif defined(__linux__)
    const VkBool32 can_ycbcr = is_vk12 ? supported_vk11.samplerYcbcrConversion : supported_ycbcr.samplerYcbcrConversion;
    if (can_ycbcr == VK_TRUE && has_ext_mem_fd_ext && has_dmabuf_ext && has_drm_mod_ext &&
        has_foreign_q_ext && (is_vk12 || (has_ycbcr_ext && has_ext_mem_ext))) {
        add_dev_ext(VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME);
        add_dev_ext(VK_EXT_EXTERNAL_MEMORY_DMA_BUF_EXTENSION_NAME);
        add_dev_ext(VK_EXT_IMAGE_DRM_FORMAT_MODIFIER_EXTENSION_NAME);
        add_dev_ext(VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME);
        if (!is_vk12) {
            add_dev_ext(VK_KHR_SAMPLER_YCBCR_CONVERSION_EXTENSION_NAME);
            add_dev_ext(VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME);
            if (has_ded_alloc_ext) add_dev_ext(VK_KHR_DEDICATED_ALLOCATION_EXTENSION_NAME);
            if (has_get_mr2_ext) add_dev_ext(VK_KHR_GET_MEMORY_REQUIREMENTS_2_EXTENSION_NAME);
            if (has_bind_mem2_ext) add_dev_ext(VK_KHR_BIND_MEMORY_2_EXTENSION_NAME);
            vk_ycbcr_features_.samplerYcbcrConversion = VK_TRUE;
            chain_enable(vk_ycbcr_features_);
        }
        supports_foreign_queue_ = true;
        supports_dmabuf_ycbcr_ = true;
        CLOG("xr: zero-copy Linux DMA-BUF + DRM modifier + VkSamplerYcbcrConversion enabled");
    }
#endif

    vk_queue_info_ = {VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO};
    vk_queue_info_.queueFamilyIndex = queue_family_;
    vk_queue_info_.queueCount = 1;
    vk_queue_info_.pQueuePriorities = &vk_queue_priority_;

    bool requested_high_priority = false;
#if defined(__linux__) && !defined(__ANDROID__)
    VkDeviceQueueGlobalPriorityCreateInfoKHR global_prio_info{
        VK_STRUCTURE_TYPE_DEVICE_QUEUE_GLOBAL_PRIORITY_CREATE_INFO_KHR};
    if (has_global_priority_ext) {
        global_prio_info.pNext = vk_queue_info_.pNext;
        global_prio_info.globalPriority = VK_QUEUE_GLOBAL_PRIORITY_HIGH_KHR;
        vk_queue_info_.pNext = &global_prio_info;
        add_dev_ext(VK_KHR_GLOBAL_PRIORITY_EXTENSION_NAME);
        requested_high_priority = true;
    }
#endif

    vk_device_info_ = {VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO};
    vk_device_info_.pNext = &vk_features2_;
    vk_device_info_.queueCreateInfoCount = 1;
    vk_device_info_.pQueueCreateInfos = &vk_queue_info_;
    vk_device_info_.enabledExtensionCount = (uint32_t)vk_device_extensions_.size();
    vk_device_info_.ppEnabledExtensionNames = vk_device_extensions_.empty() ? nullptr : vk_device_extensions_.data();

    {
        std::string ext_list;
        for (size_t i = 0; i < vk_device_extensions_.size(); ++i) {
            if (i > 0) ext_list += ", ";
            ext_list += vk_device_extensions_[i];
        }
        CLOG("vk_device_info: %u exts [%s]", vk_device_info_.enabledExtensionCount, ext_list.c_str());
    }

    XrVulkanDeviceCreateInfoKHR vdci{XR_TYPE_VULKAN_DEVICE_CREATE_INFO_KHR};
    vdci.systemId = system_id_;
    vdci.pfnGetInstanceProcAddr = &vkGetInstanceProcAddr;
    vdci.vulkanPhysicalDevice = physical_;
    vdci.vulkanCreateInfo = &vk_device_info_;
    r = create_vk_device_(instance_, &vdci, &device_, &vr);
#if defined(__linux__) && !defined(__ANDROID__)
    if ((r != XR_SUCCESS || vr != VK_SUCCESS) && requested_high_priority) {
        CLOG("xr: VK_QUEUE_GLOBAL_PRIORITY_HIGH_KHR refused (xr=%s vk=%d); retrying with default priority",
             XrResultString(r), static_cast<int>(vr));
        vk_queue_info_.pNext = global_prio_info.pNext;
        if (!vk_device_extensions_.empty() &&
            strcmp(vk_device_extensions_.back(), VK_KHR_GLOBAL_PRIORITY_EXTENSION_NAME) == 0) {
            vk_device_extensions_.pop_back();
        }
        vk_device_info_.enabledExtensionCount = (uint32_t)vk_device_extensions_.size();
        vk_device_info_.ppEnabledExtensionNames = vk_device_extensions_.empty() ? nullptr : vk_device_extensions_.data();
        device_ = VK_NULL_HANDLE;
        vr = VK_SUCCESS;
        r = create_vk_device_(instance_, &vdci, &device_, &vr);
    } else if (r == XR_SUCCESS && vr == VK_SUCCESS && requested_high_priority) {
        CLOG("xr: Vulkan device created with VK_QUEUE_GLOBAL_PRIORITY_HIGH_KHR");
    }
    vk_queue_info_.pNext = global_prio_info.pNext;
#endif
    (void)requested_high_priority;
    if (r != XR_SUCCESS || vr != VK_SUCCESS) {
        error = "CreateVulkanDeviceKHR failed: xr=" + std::string(XrResultString(r)) + " vk=" + std::to_string((int)vr);
        CLOG("%s", error.c_str()); return false;
    }
    vkGetDeviceQueue(device_, queue_family_, 0, &queue_);
    CLOG("CreateVulkanDeviceKHR ok (queue family %u)", queue_family_);
    return true;
}

bool XrSessionManager::InitSession(std::string& error) {
    // --- session, bound to the OpenXR-created Vulkan device ---
    XrGraphicsBindingVulkanKHR binding{XR_TYPE_GRAPHICS_BINDING_VULKAN_KHR};
    binding.instance = vk_instance_;
    binding.physicalDevice = physical_;
    binding.device = device_;
    binding.queueFamilyIndex = queue_family_;
    binding.queueIndex = 0;

    XrSessionCreateInfo sci{XR_TYPE_SESSION_CREATE_INFO};
    sci.next = &binding;
    sci.systemId = system_id_;
    XrResult r = xrCreateSession(instance_, &sci, &session_);
    if (r != XR_SUCCESS) { LogXrResult("xrCreateSession", r); error = std::string("xrCreateSession: ") + XrResultString(r); return false; }
    CLOG("xrCreateSession ok");

    {
        uint32_t bm_count = 0;
        if (xrEnumerateEnvironmentBlendModes(instance_, system_id_, view_config_, 0, &bm_count, nullptr) == XR_SUCCESS &&
            bm_count > 0) {
            std::vector<XrEnvironmentBlendMode> bms(bm_count);
            if (xrEnumerateEnvironmentBlendModes(instance_, system_id_, view_config_, bm_count, &bm_count, bms.data()) == XR_SUCCESS) {
                std::string modes;
                for (uint32_t i = 0; i < bm_count; ++i) {
                    if (i) modes += ",";
                    modes += std::to_string((int)bms[i]);
                }
                CLOG("runtime environment blend modes (%u): [%s] (using OPAQUE=%d)",
                     bm_count, modes.c_str(), (int)XR_ENVIRONMENT_BLEND_MODE_OPAQUE);
            }
        }
    }

    if (has_perf_settings_) {
        if (xrGetInstanceProcAddr(instance_, "xrPerfSettingsSetPerformanceLevelEXT",
                                  reinterpret_cast<PFN_xrVoidFunction*>(&perf_settings_set_level_)) == XR_SUCCESS &&
            perf_settings_set_level_) {
            thermal_gpu_stepped_down_ = false;
            UpdatePerformanceLevels(true);
        }
    }
#ifdef __ANDROID__
    if (has_thread_settings_) {
        if (xrGetInstanceProcAddr(instance_, "xrSetAndroidApplicationThreadKHR",
                                  reinterpret_cast<PFN_xrVoidFunction*>(&set_thread_fn_)) == XR_SUCCESS && set_thread_fn_) {
            set_thread_fn_(session_, XR_ANDROID_THREAD_TYPE_RENDERER_MAIN_KHR, (uint32_t)gettid());
            CLOG("XR_KHR_android_thread_settings: registered render thread tid=%u", (unsigned)gettid());
        }
    }
#endif

    // --- reference space ---
        // LOCAL_FLOOR first, then STAGE, then LOCAL. LOCAL_FLOOR is the runtime's floor-level
        // origin that follows the user on Quest and generic Android XR headsets (with STAGE
        // preferred only on runtimes such as PICO that require it). STAGE is the fixed play-area
        // origin: on this headset it reported 0.82 m for a standing user, i.e. its origin is not
        // at the floor, so preferring it put the player near the ground however correct
        // everything else was.
        //
        // STAGE remains the fallback for runtimes without LOCAL_FLOOR, and is the right choice
        // when external trackers are calibrated against the play area.
        //
        // No height offset is applied for either floor origin: the reported height is already
        // the player's real eye height.
        const XrReferenceSpaceType candidates[] = {
            traits_.prefer_stage_space ? XR_REFERENCE_SPACE_TYPE_STAGE : XR_REFERENCE_SPACE_TYPE_LOCAL_FLOOR_EXT,
            traits_.prefer_stage_space ? XR_REFERENCE_SPACE_TYPE_LOCAL_FLOOR_EXT : XR_REFERENCE_SPACE_TYPE_STAGE,
            XR_REFERENCE_SPACE_TYPE_LOCAL,
        };
        const char* const names[] = {
            traits_.prefer_stage_space ? "STAGE (play-area origin)" : "LOCAL_FLOOR (floor-relative)",
            traits_.prefer_stage_space ? "LOCAL_FLOOR (floor-relative)" : "STAGE (play-area origin)",
            "LOCAL (head-relative)",
        };
        bool space_ok = false;
        for (int i = 0; i < 3; ++i) {
            if (candidates[i] == XR_REFERENCE_SPACE_TYPE_LOCAL_FLOOR_EXT && !has_local_floor_) continue;
            XrReferenceSpaceCreateInfo rsci{XR_TYPE_REFERENCE_SPACE_CREATE_INFO};
            rsci.referenceSpaceType = candidates[i];
            rsci.poseInReferenceSpace = {{0, 0, 0, 1}, {0, 0, 0}};
            r = xrCreateReferenceSpace(session_, &rsci, &reference_space_);
            if (r == XR_SUCCESS) {
                reference_space_kind_ = (candidates[i] == XR_REFERENCE_SPACE_TYPE_STAGE) ? 0
                                      : (candidates[i] == XR_REFERENCE_SPACE_TYPE_LOCAL_FLOOR_EXT ? 1 : 2);
                has_local_floor_ = candidates[i] != XR_REFERENCE_SPACE_TYPE_LOCAL;
                space_is_floor_ = candidates[i] != XR_REFERENCE_SPACE_TYPE_LOCAL;
                floor_offset_ = space_is_floor_ ? 0.0f : kNominalStandingHeight;
                floor_calibrated_ = false;
                floor_recenter_pending_ = false;
                last_floor_space_gen_ = space_generation_;
                CLOG("reference space: %s", names[i]);
                space_ok = true;
                break;
            }
            CLOG("reference space %s unavailable (%s); trying the next", names[i], XrResultString(r));
        }
        if (!space_ok) { error = "xrCreateReferenceSpace: no usable reference space"; return false; }

    // A VIEW space is the only way to read head velocity: xrLocateSpace(view, reference)
    // reports how the head is moving through the tracking space. SteamVR needs those
    // velocities to extrapolate to the photon time. Non-fatal if unavailable — the uplink
    // then sends zero velocities and the PC simply cannot predict.
    XrReferenceSpaceCreateInfo vsci{XR_TYPE_REFERENCE_SPACE_CREATE_INFO};
    vsci.referenceSpaceType = XR_REFERENCE_SPACE_TYPE_VIEW;
    vsci.poseInReferenceSpace = {{0, 0, 0, 1}, {0, 0, 0}};
    const XrResult vr = xrCreateReferenceSpace(session_, &vsci, &view_space_);
    if (vr != XR_SUCCESS) {
        CLOG("VIEW reference space unavailable (%s); head velocity will be zero", XrResultString(vr));
        view_space_ = XR_NULL_HANDLE;
    }

    if (!CreateSwapchains(error)) return false;

    // Must come after xrCreateSession: the action set is attached to the session.
    if (!CreateInputActions(error)) {
        // Non-fatal: presentation may still work, but log loudly because a session with no
        // attached action set is what this build is testing.
        CLOG("input actions unavailable: %s", error.c_str());
    }

    // Create optional runtime eye & face trackers (non-fatal if permission denied or unsupported).
    trackers_.CreateTrackers(session_, tracker_caps_);

    // --- command pool for the per-frame copy ---
    VkCommandPoolCreateInfo pci{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    pci.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
    pci.queueFamilyIndex = queue_family_;
    if (vkCreateCommandPool(device_, &pci, nullptr, &cmd_pool_) != VK_SUCCESS) {
        error = "vkCreateCommandPool failed"; return false;
    }
    VkCommandBufferAllocateInfo ai{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
    ai.commandPool = cmd_pool_;
    ai.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    ai.commandBufferCount = 1;
    if (vkAllocateCommandBuffers(device_, &ai, &cmd_) != VK_SUCCESS) {
        error = "vkAllocateCommandBuffers failed"; return false;
    }

    CLOG("OpenXR session initialised, %u eyes", eye_count_);
    return true;
}

void XrSessionManager::RequestRefreshRate(float hz) {
    if (hz <= 0.0f) return;
    pending_refresh_hz_ = hz;
    refresh_attempts_ = 0;
    if (session_focused_) {
        ApplyPendingRefreshRate();
    }
}

bool XrSessionManager::EnsureSupportedRefreshRatesEnumerated() {
    if (!session_focused_ || session_ == XR_NULL_HANDLE) {
        return false;
    }
    {
        std::lock_guard<std::mutex> lk(supported_refresh_rates_mu_);
        if (refresh_rates_enumerated_) {
            return true;
        }
    }
    if (!has_display_refresh_rate_ || !enumerate_refresh_rates_fb_) {
        std::lock_guard<std::mutex> lk(supported_refresh_rates_mu_);
        refresh_rates_enumerated_ = true;
        return true;
    }
    uint32_t count = 0;
    const XrResult er = enumerate_refresh_rates_fb_(session_, 0, &count, nullptr);
    if (er == XR_SUCCESS && count > 0) {
        std::vector<float> rates(count);
        if (enumerate_refresh_rates_fb_(session_, count, &count, rates.data()) == XR_SUCCESS && count > 0) {
            rates.resize(count);
            const std::vector<int> normalized = NormalizeSupportedRefreshRates(rates);
            std::string list;
            for (size_t i = 0; i < normalized.size(); ++i) {
                if (i > 0) list += ",";
                list += std::to_string(normalized[i]);
            }
            CLOG("display refresh rates supported: [%s]", list.c_str());
            std::lock_guard<std::mutex> lk(supported_refresh_rates_mu_);
            supported_refresh_rates_raw_ = std::move(rates);
            supported_refresh_rates_ = normalized;
            refresh_rates_enumerated_ = true;
            refresh_enum_attempts_ = 0;
            return true;
        }
    } else {
        CLOG("xrEnumerateDisplayRefreshRatesFB: %s (%d), count=%u (attempt=%d)",
             XrResultString(er), (int)er, count, refresh_enum_attempts_ + 1);
    }
    if (refresh_enum_attempts_ < 10) {
        refresh_enum_attempts_++;
        return false;
    }
    std::lock_guard<std::mutex> lk(supported_refresh_rates_mu_);
    refresh_rates_enumerated_ = true;
    return true;
}

void XrSessionManager::ApplyPendingRefreshRate() {
    if (pending_refresh_hz_ <= 0.0f || !has_display_refresh_rate_ ||
        !request_refresh_rate_fb_ || session_ == XR_NULL_HANDLE || !session_focused_) {
        return;
    }
    const float hz = pending_refresh_hz_;
    if (!EnsureSupportedRefreshRatesEnumerated()) {
        if (refresh_attempts_ < 10) {
            refresh_attempts_++;
            return;
        }
    }
    std::vector<float> rates;
    {
        std::lock_guard<std::mutex> lk(supported_refresh_rates_mu_);
        rates = supported_refresh_rates_raw_;
    }
    pending_refresh_hz_ = 0.0f;
    refresh_attempts_ = 0;
    float cur_hz = 0.0f;
    if (get_refresh_rate_fb_ && get_refresh_rate_fb_(session_, &cur_hz) == XR_SUCCESS &&
        std::isfinite(cur_hz) && cur_hz >= 50.0f && cur_hz <= 241.0f) {
        current_refresh_hz_ = cur_hz;
    }
    const float measured_hz = refresh_hz();
    const bool is_steam_frame = (traits_.controller_family == "SteamFrame");
    const RefreshRateDecision decision = rates.empty()
        ? RefreshRateDecision{true, hz, "runtime did not enumerate rates; requesting directly"}
        : DecideDisplayRefreshRateRequest(is_steam_frame, rates, hz, measured_hz);
    CLOG("xr: refresh rate decision — family=%s requested=%.1fHz measured=%.1fHz supported_count=%zu -> call_xr=%d target=%.1fHz (%s)",
         traits_.controller_family.c_str(), hz, measured_hz, rates.size(),
         decision.should_call_xr ? 1 : 0, decision.target_hz, decision.reason.c_str());
    if (!decision.should_call_xr) {
        return;
    }
    const float target = decision.target_hz;
    const XrResult rr = request_refresh_rate_fb_(session_, target);
    if (rr == XR_SUCCESS && std::isfinite(target) && target >= 50.0f && target <= 241.0f) {
        current_refresh_hz_ = target;
    }
    CLOG("xrRequestDisplayRefreshRateFB(%.1f, cur=%.1f): %s (%d)",
         target, cur_hz, XrResultString(rr), (int)rr);
}

bool XrSessionManager::CreateSwapchains(std::string& error) {
    // Enumerate the formats the runtime actually supports and pick one we can render.
    // Hard-coding a format the runtime accepts but does not composite shows as a black
    // screen even though xrEndFrame succeeds. The YVR runtime prefers SRGB formats.
    uint32_t format_count = 0;
    XrResult r = xrEnumerateSwapchainFormats(session_, 0, &format_count, nullptr);
    if (r != XR_SUCCESS) { error = std::string("xrEnumerateSwapchainFormats: ") + XrResultString(r); return false; }
    std::vector<int64_t> formats(format_count);
    r = xrEnumerateSwapchainFormats(session_, format_count, &format_count, formats.data());
    if (r != XR_SUCCESS) { error = std::string("xrEnumerateSwapchainFormats: ") + XrResultString(r); return false; }
    CLOG("runtime swapchain formats (%u):", format_count);
    for (uint32_t i = 0; i < format_count; i++) CLOG("  %lld", (long long)formats[i]);

    const int64_t preferred[] = {
        VK_FORMAT_R8G8B8A8_SRGB, VK_FORMAT_B8G8R8A8_SRGB,
        VK_FORMAT_R8G8B8A8_UNORM, VK_FORMAT_B8G8R8A8_UNORM,
    };
    swapchain_format_ = 0;
    for (int64_t want : preferred) {
        for (int64_t have : formats) {
            if (have == want) { swapchain_format_ = want; break; }
        }
        if (swapchain_format_) break;
    }
    if (!swapchain_format_) { error = "no supported RGBA swapchain format"; return false; }
    CLOG("selected swapchain format %lld", (long long)swapchain_format_);

    const uint32_t floor_w = traits_.swapchain_floor_w;
    const uint32_t floor_h = traits_.swapchain_floor_h;
    bool try_fdm = traits_.allow_fdm_foveation && has_vk_fdm_ && create_foveation_profile_fb_ && update_swapchain_fb_;
    has_foveation_fdm_ = false;

    for (uint32_t i = 0; i < eye_count_; i++) {
        XrEye& eye = eyes_[i];
        uint32_t target_w = std::max(config_views_[i].recommendedImageRectWidth, floor_w);
        uint32_t target_h = std::max(config_views_[i].recommendedImageRectHeight, floor_h);
        if (config_views_[i].maxImageRectWidth > 0)
            target_w = std::min(target_w, config_views_[i].maxImageRectWidth);
        if (config_views_[i].maxImageRectHeight > 0)
            target_h = std::min(target_h, config_views_[i].maxImageRectHeight);
        eye.width = target_w;
        eye.height = target_h;
        eye.format = swapchain_format_;
        CLOG("eye %u view config: rec=%ux%u max=%ux%u -> swapchain=%ux%u",
             i, config_views_[i].recommendedImageRectWidth, config_views_[i].recommendedImageRectHeight,
             config_views_[i].maxImageRectWidth, config_views_[i].maxImageRectHeight,
             eye.width, eye.height);

        XrSwapchainCreateInfoFoveationFB fci{XR_TYPE_SWAPCHAIN_CREATE_INFO_FOVEATION_FB};
        fci.flags = XR_SWAPCHAIN_CREATE_FOVEATION_FRAGMENT_DENSITY_MAP_BIT_FB;

        XrSwapchainCreateInfo sci{XR_TYPE_SWAPCHAIN_CREATE_INFO};
        sci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT | XR_SWAPCHAIN_USAGE_TRANSFER_DST_BIT;
        if (try_fdm) sci.next = &fci;
        sci.format = swapchain_format_;
        sci.width = eye.width;
        sci.height = eye.height;
        sci.faceCount = 1;
        sci.arraySize = 1;
        sci.mipCount = 1;
        sci.sampleCount = 1;
        r = xrCreateSwapchain(session_, &sci, &eye.swapchain);
        if (r != XR_SUCCESS && try_fdm) {
            CLOG("xrCreateSwapchain(%u) foveation failed (%s); retrying without FDM", i, XrResultString(r));
            try_fdm = false;
            sci.next = nullptr;
            r = xrCreateSwapchain(session_, &sci, &eye.swapchain);
        }
        if (r != XR_SUCCESS) { error = std::string("xrCreateSwapchain: ") + XrResultString(r); return false; }

        uint32_t image_count = 0;
        xrEnumerateSwapchainImages(eye.swapchain, 0, &image_count, nullptr);
        eye.images.assign(image_count, {XR_TYPE_SWAPCHAIN_IMAGE_VULKAN_KHR});
        if (try_fdm) {
            eye.foveation_images.assign(image_count, {XR_TYPE_SWAPCHAIN_IMAGE_FOVEATION_VULKAN_FB});
            for (uint32_t j = 0; j < image_count; j++) {
                eye.images[j].next = &eye.foveation_images[j];
            }
        } else {
            eye.foveation_images.clear();
        }
        r = xrEnumerateSwapchainImages(eye.swapchain, image_count, &image_count,
                                       reinterpret_cast<XrSwapchainImageBaseHeader*>(eye.images.data()));
        if (r != XR_SUCCESS) { error = std::string("EnumerateSwapchainImages: ") + XrResultString(r); return false; }
        if (try_fdm && (eye.foveation_images.empty() || eye.foveation_images[0].image == VK_NULL_HANDLE)) {
            CLOG("eye %u foveation FDM image handle missing; disabling FDM", i);
            try_fdm = false;
            eye.foveation_images.clear();
        }
        CLOG("eye %u swapchain %ux%u fmt %lld, %u images (fdm=%s)",
             i, eye.width, eye.height, (long long)eye.format, image_count,
             (!eye.foveation_images.empty()
                 ? (std::to_string(eye.foveation_images[0].width) + "x" + std::to_string(eye.foveation_images[0].height)).c_str()
                 : "off"));
    }

    if (IsSpaceWarpSupported()) {
        bool sw_ok = true;
        for (uint32_t i = 0; i < 2; ++i) {
            XrSwapchainCreateInfo mv_ci{XR_TYPE_SWAPCHAIN_CREATE_INFO};
            mv_ci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT |
                               XR_SWAPCHAIN_USAGE_SAMPLED_BIT |
                               XR_SWAPCHAIN_USAGE_UNORDERED_ACCESS_BIT |
                               XR_SWAPCHAIN_USAGE_TRANSFER_DST_BIT;
            mv_ci.format = VK_FORMAT_R16G16B16A16_SFLOAT;
            mv_ci.sampleCount = 1;
            mv_ci.width = sw_mv_width_;
            mv_ci.height = sw_mv_height_;
            mv_ci.faceCount = 1;
            mv_ci.arraySize = 1;
            mv_ci.mipCount = 1;
            if (xrCreateSwapchain(session_, &mv_ci, &sw_mv_swapchain_[i]) != XR_SUCCESS) {
                sw_ok = false;
                break;
            }
            uint32_t mv_count = 0;
            if (xrEnumerateSwapchainImages(sw_mv_swapchain_[i], 0, &mv_count, nullptr) != XR_SUCCESS || mv_count == 0) {
                sw_ok = false;
                break;
            }
            sw_mv_images_[i].assign(mv_count, {XR_TYPE_SWAPCHAIN_IMAGE_VULKAN_KHR});
            if (xrEnumerateSwapchainImages(sw_mv_swapchain_[i], mv_count, &mv_count,
                    reinterpret_cast<XrSwapchainImageBaseHeader*>(sw_mv_images_[i].data())) != XR_SUCCESS) {
                sw_ok = false;
                break;
            }
            sw_mv_views_[i].assign(mv_count, VK_NULL_HANDLE);
            for (uint32_t j = 0; j < mv_count; ++j) {
                VkImageViewCreateInfo ivci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
                ivci.image = sw_mv_images_[i][j].image;
                ivci.viewType = VK_IMAGE_VIEW_TYPE_2D;
                ivci.format = VK_FORMAT_R16G16B16A16_SFLOAT;
                ivci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
                if (vkCreateImageView(device_, &ivci, nullptr, &sw_mv_views_[i][j]) != VK_SUCCESS) {
                    sw_ok = false;
                    break;
                }
            }
            if (!sw_ok) break;

            XrSwapchainCreateInfo dp_ci{XR_TYPE_SWAPCHAIN_CREATE_INFO};
            dp_ci.usageFlags = XR_SWAPCHAIN_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT |
                               XR_SWAPCHAIN_USAGE_SAMPLED_BIT |
                               XR_SWAPCHAIN_USAGE_TRANSFER_DST_BIT;
            dp_ci.format = VK_FORMAT_D16_UNORM;
            dp_ci.sampleCount = 1;
            dp_ci.width = sw_mv_width_;
            dp_ci.height = sw_mv_height_;
            dp_ci.faceCount = 1;
            dp_ci.arraySize = 1;
            dp_ci.mipCount = 1;
            if (xrCreateSwapchain(session_, &dp_ci, &sw_depth_swapchain_[i]) != XR_SUCCESS) {
                sw_ok = false;
                break;
            }
            uint32_t dp_count = 0;
            if (xrEnumerateSwapchainImages(sw_depth_swapchain_[i], 0, &dp_count, nullptr) != XR_SUCCESS || dp_count == 0) {
                sw_ok = false;
                break;
            }
            sw_depth_images_[i].assign(dp_count, {XR_TYPE_SWAPCHAIN_IMAGE_VULKAN_KHR});
            if (xrEnumerateSwapchainImages(sw_depth_swapchain_[i], dp_count, &dp_count,
                    reinterpret_cast<XrSwapchainImageBaseHeader*>(sw_depth_images_[i].data())) != XR_SUCCESS) {
                sw_ok = false;
                break;
            }
        }
        if (!sw_ok) {
            for (int i = 0; i < 2; ++i) {
                for (VkImageView v : sw_mv_views_[i]) {
                    if (v != VK_NULL_HANDLE) vkDestroyImageView(device_, v, nullptr);
                }
                sw_mv_views_[i].clear();
                sw_mv_images_[i].clear();
                sw_depth_images_[i].clear();
                if (sw_mv_swapchain_[i] != XR_NULL_HANDLE) { xrDestroySwapchain(sw_mv_swapchain_[i]); sw_mv_swapchain_[i] = XR_NULL_HANDLE; }
                if (sw_depth_swapchain_[i] != XR_NULL_HANDLE) { xrDestroySwapchain(sw_depth_swapchain_[i]); sw_depth_swapchain_[i] = XR_NULL_HANDLE; }
            }
            has_fb_space_warp_ = false;
            CLOG("XR_FB_space_warp swapchain creation failed; falling back to Optical Flow");
        } else {
            CLOG("XR_FB_space_warp swapchains ready (%ux%u, %zu mv / %zu depth images)",
                 sw_mv_width_, sw_mv_height_, sw_mv_images_[0].size(), sw_depth_images_[0].size());
        }
    }

    // Create dedicated high-res focus swapchains for two-layer OpenXR foveated presentation
    // (1:1 focus pixels warped directly to panel without peripheral-swapchain downscaling).
    focus_layer_supported_ = false;
    if (!traits_.allow_focus_layer) {
        CLOG("focus layer disabled by device traits (family=%s); using single-layer presentation",
             traits_.controller_family.c_str());
    } else if (max_layer_count_ >= 2 && eye_count_ > 0) {
        bool all_focus_ok = true;
        for (uint32_t i = 0; i < eye_count_; i++) {
            XrEye& fe = focus_eyes_[i];
            uint32_t fw = (config_views_[i].maxImageRectWidth >= 4096) ? 2048u : 1536u;
            uint32_t fh = (config_views_[i].maxImageRectHeight >= 4096) ? 2048u : 1536u;
            if (config_views_[i].maxImageRectWidth > 0) fw = std::min(fw, config_views_[i].maxImageRectWidth);
            if (config_views_[i].maxImageRectHeight > 0) fh = std::min(fh, config_views_[i].maxImageRectHeight);
            fe.width = fw;
            fe.height = fh;
            fe.format = swapchain_format_;

            XrSwapchainCreateInfo fsci{XR_TYPE_SWAPCHAIN_CREATE_INFO};
            fsci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT | XR_SWAPCHAIN_USAGE_SAMPLED_BIT;
            fsci.format = swapchain_format_;
            fsci.width = fe.width;
            fsci.height = fe.height;
            fsci.faceCount = 1;
            fsci.arraySize = 1;
            fsci.mipCount = 1;
            fsci.sampleCount = 1;
            XrResult fr = xrCreateSwapchain(session_, &fsci, &fe.swapchain);
            if (fr != XR_SUCCESS) {
                // Retry without SAMPLED_BIT in case runtime only permits COLOR_ATTACHMENT_BIT.
                fsci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT;
                fr = xrCreateSwapchain(session_, &fsci, &fe.swapchain);
            }
            if (fr != XR_SUCCESS) {
                CLOG("focus swapchain(%u) creation failed (%s); using single-layer presentation", i, XrResultString(fr));
                all_focus_ok = false;
                break;
            }
            uint32_t fcount = 0;
            xrEnumerateSwapchainImages(fe.swapchain, 0, &fcount, nullptr);
            fe.images.assign(fcount, {XR_TYPE_SWAPCHAIN_IMAGE_VULKAN_KHR});
            fr = xrEnumerateSwapchainImages(fe.swapchain, fcount, &fcount,
                                            reinterpret_cast<XrSwapchainImageBaseHeader*>(fe.images.data()));
            if (fr != XR_SUCCESS || fcount == 0) {
                CLOG("focus swapchain(%u) enumerate failed (%s); using single-layer presentation", i, XrResultString(fr));
                all_focus_ok = false;
                break;
            }
        }
        if (all_focus_ok) {
            focus_layer_supported_ = true;
            CLOG("focus layer swapchains ready: %ux%u x%u eyes (maxLayerCount=%u)",
                 focus_eyes_[0].width, focus_eyes_[0].height, eye_count_, max_layer_count_);
        } else {
            for (uint32_t i = 0; i < eye_count_; i++) {
                if (focus_eyes_[i].swapchain != XR_NULL_HANDLE) {
                    xrDestroySwapchain(focus_eyes_[i].swapchain);
                    focus_eyes_[i].swapchain = XR_NULL_HANDLE;
                }
                focus_eyes_[i].images.clear();
                focus_eyes_[i].width = focus_eyes_[i].height = 0;
            }
        }
    }

    // Create dedicated 768x320 OpenXR quad swapchain for the head-locked Performance HUD
    // (Layer 2) so enabling the HUD never double-blends across Layer 1's feathered focus
    // border or exposes Layer 0's scissored interior.
    hud_layer_supported_ = false;
    hud_quad_frame_acquired_ = false;
    hud_quad_has_image_ = false;
    hud_layer_active_ = false;
    logged_hud_layer_ok_ = false;
    if (max_layer_count_ >= 2 && view_space_ != XR_NULL_HANDLE) {
        hud_quad_.width = 768u;
        hud_quad_.height = 320u;
        hud_quad_.format = swapchain_format_;
        XrSwapchainCreateInfo hsci{XR_TYPE_SWAPCHAIN_CREATE_INFO};
        hsci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT | XR_SWAPCHAIN_USAGE_SAMPLED_BIT;
        hsci.format = swapchain_format_;
        hsci.width = hud_quad_.width;
        hsci.height = hud_quad_.height;
        hsci.faceCount = 1;
        hsci.arraySize = 1;
        hsci.mipCount = 1;
        hsci.sampleCount = 1;
        XrResult hr = xrCreateSwapchain(session_, &hsci, &hud_quad_.swapchain);
        if (hr != XR_SUCCESS) {
            hsci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT;
            hr = xrCreateSwapchain(session_, &hsci, &hud_quad_.swapchain);
        }
        if (hr == XR_SUCCESS && hud_quad_.swapchain != XR_NULL_HANDLE) {
            uint32_t hcount = 0;
            xrEnumerateSwapchainImages(hud_quad_.swapchain, 0, &hcount, nullptr);
            hud_quad_.images.assign(hcount, {XR_TYPE_SWAPCHAIN_IMAGE_VULKAN_KHR});
            hr = xrEnumerateSwapchainImages(hud_quad_.swapchain, hcount, &hcount,
                                            reinterpret_cast<XrSwapchainImageBaseHeader*>(hud_quad_.images.data()));
            if (hr == XR_SUCCESS && hcount > 0) {
                hud_layer_supported_ = true;
                CLOG("hud quad swapchain ready: %ux%u (maxLayerCount=%u)",
                     hud_quad_.width, hud_quad_.height, max_layer_count_);
            } else {
                xrDestroySwapchain(hud_quad_.swapchain);
                hud_quad_.swapchain = XR_NULL_HANDLE;
                hud_quad_.images.clear();
                hud_quad_.width = hud_quad_.height = 0;
            }
        } else {
            hud_quad_.swapchain = XR_NULL_HANDLE;
            hud_quad_.width = hud_quad_.height = 0;
            CLOG("hud quad swapchain creation failed (%s); falling back to in-eye HUD", XrResultString(hr));
        }
    }

    // Create dedicated 2560x1600 OpenXR quad swapchain for the floating in-VR lobby panel
    // plus two static 64x64 reticle swapchains (cyan hover / magenta pressed) so the
    // runtime compositor samples the UI directly at full resolution without eye double-resampling.
    lobby_layer_supported_ = false;
    lobby_quad_has_transfer_dst_ = false;
    lobby_quad_frame_acquired_ = false;
    lobby_quad_has_image_ = false;
    lobby_layer_active_ = false;
    lobby_layer_settings_supported_ = true;
    logged_lobby_layer_ok_ = false;
    lobby_reticle_supported_ = false;
    lobby_reticle_count_ = 0;
    for (int ri = 0; ri < 2; ++ri) {
        lobby_reticle_frame_acquired_[ri] = false;
        lobby_reticle_has_image_[ri] = false;
    }
    if (max_layer_count_ >= 2 && reference_space_ != XR_NULL_HANDLE) {
        lobby_quad_.width = kLobbyQuadWidth;
        lobby_quad_.height = kLobbyQuadHeight;
        lobby_quad_.format = swapchain_format_;
        XrSwapchainCreateInfo lsci{XR_TYPE_SWAPCHAIN_CREATE_INFO};
        lsci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT |
                          XR_SWAPCHAIN_USAGE_TRANSFER_DST_BIT |
                          XR_SWAPCHAIN_USAGE_SAMPLED_BIT;
        lsci.format = swapchain_format_;
        lsci.width = lobby_quad_.width;
        lsci.height = lobby_quad_.height;
        lsci.faceCount = 1;
        lsci.arraySize = 1;
        lsci.mipCount = 1;
        lsci.sampleCount = 1;
        bool has_xfer = true;
        XrResult lr = xrCreateSwapchain(session_, &lsci, &lobby_quad_.swapchain);
        if (lr != XR_SUCCESS) {
            has_xfer = false;
            lsci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT | XR_SWAPCHAIN_USAGE_SAMPLED_BIT;
            lr = xrCreateSwapchain(session_, &lsci, &lobby_quad_.swapchain);
        }
        if (lr != XR_SUCCESS) {
            lsci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT;
            lr = xrCreateSwapchain(session_, &lsci, &lobby_quad_.swapchain);
        }
        if (lr == XR_SUCCESS && lobby_quad_.swapchain != XR_NULL_HANDLE) {
            uint32_t lcount = 0;
            xrEnumerateSwapchainImages(lobby_quad_.swapchain, 0, &lcount, nullptr);
            lobby_quad_.images.assign(lcount, {XR_TYPE_SWAPCHAIN_IMAGE_VULKAN_KHR});
            lr = xrEnumerateSwapchainImages(lobby_quad_.swapchain, lcount, &lcount,
                                            reinterpret_cast<XrSwapchainImageBaseHeader*>(lobby_quad_.images.data()));
            if (lr == XR_SUCCESS && lcount > 0) {
                lobby_layer_supported_ = true;
                lobby_quad_has_transfer_dst_ = has_xfer;
                CLOG("lobby quad swapchain ready: %ux%u (xfer=%d, images=%u, maxLayerCount=%u)",
                     lobby_quad_.width, lobby_quad_.height, has_xfer ? 1 : 0, lcount, max_layer_count_);
            } else {
                xrDestroySwapchain(lobby_quad_.swapchain);
                lobby_quad_.swapchain = XR_NULL_HANDLE;
                lobby_quad_.images.clear();
                lobby_quad_.width = lobby_quad_.height = 0;
            }
        } else {
            lobby_quad_.swapchain = XR_NULL_HANDLE;
            lobby_quad_.width = lobby_quad_.height = 0;
            CLOG("lobby quad swapchain creation failed (%s); falling back to in-eye lobby panel", XrResultString(lr));
        }
    }
    if (lobby_layer_supported_ && max_layer_count_ >= 3) {
        bool ret_ok = true;
        for (int ri = 0; ri < 2; ++ri) {
            lobby_reticle_quad_[ri].width = kLobbyReticleSize;
            lobby_reticle_quad_[ri].height = kLobbyReticleSize;
            lobby_reticle_quad_[ri].format = swapchain_format_;
            XrSwapchainCreateInfo rsci{XR_TYPE_SWAPCHAIN_CREATE_INFO};
            rsci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT | XR_SWAPCHAIN_USAGE_SAMPLED_BIT;
            rsci.format = swapchain_format_;
            rsci.width = kLobbyReticleSize;
            rsci.height = kLobbyReticleSize;
            rsci.faceCount = 1;
            rsci.arraySize = 1;
            rsci.mipCount = 1;
            rsci.sampleCount = 1;
            XrResult rr = xrCreateSwapchain(session_, &rsci, &lobby_reticle_quad_[ri].swapchain);
            if (rr != XR_SUCCESS) {
                rsci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT;
                rr = xrCreateSwapchain(session_, &rsci, &lobby_reticle_quad_[ri].swapchain);
            }
            if (rr == XR_SUCCESS && lobby_reticle_quad_[ri].swapchain != XR_NULL_HANDLE) {
                uint32_t rcount = 0;
                xrEnumerateSwapchainImages(lobby_reticle_quad_[ri].swapchain, 0, &rcount, nullptr);
                lobby_reticle_quad_[ri].images.assign(rcount, {XR_TYPE_SWAPCHAIN_IMAGE_VULKAN_KHR});
                rr = xrEnumerateSwapchainImages(
                    lobby_reticle_quad_[ri].swapchain, rcount, &rcount,
                    reinterpret_cast<XrSwapchainImageBaseHeader*>(lobby_reticle_quad_[ri].images.data()));
                if (rr != XR_SUCCESS || rcount == 0) {
                    ret_ok = false;
                    break;
                }
            } else {
                ret_ok = false;
                break;
            }
        }
        if (ret_ok) {
            lobby_reticle_supported_ = true;
            CLOG("lobby reticle quad swapchains ready: %ux%u x2", kLobbyReticleSize, kLobbyReticleSize);
        } else {
            for (int ri = 0; ri < 2; ++ri) {
                if (lobby_reticle_quad_[ri].swapchain != XR_NULL_HANDLE) {
                    xrDestroySwapchain(lobby_reticle_quad_[ri].swapchain);
                    lobby_reticle_quad_[ri].swapchain = XR_NULL_HANDLE;
                }
                lobby_reticle_quad_[ri].images.clear();
                lobby_reticle_quad_[ri].width = lobby_reticle_quad_[ri].height = 0;
            }
            CLOG("lobby reticle quad swapchain creation failed; falling back to in-eye lobby panel");
        }
    }

    if (try_fdm) {
        XrFoveationLevelProfileCreateInfoFB level_ci{XR_TYPE_FOVEATION_LEVEL_PROFILE_CREATE_INFO_FB};
        level_ci.level = XR_FOVEATION_LEVEL_MEDIUM_FB;
        level_ci.verticalOffset = 0.0f;
        level_ci.dynamic = XR_FOVEATION_DYNAMIC_DISABLED_FB;

        XrFoveationProfileCreateInfoFB fpci{XR_TYPE_FOVEATION_PROFILE_CREATE_INFO_FB};
        fpci.next = &level_ci;
        XrResult fr = create_foveation_profile_fb_(session_, &fpci, &foveation_profile_);
        if (fr == XR_SUCCESS && foveation_profile_ != XR_NULL_HANDLE) {
            bool updated_all = true;
            for (uint32_t i = 0; i < eye_count_; i++) {
                if (eyes_[i].foveation_images.empty()) { updated_all = false; break; }
                XrSwapchainStateFoveationFB fstate{XR_TYPE_SWAPCHAIN_STATE_FOVEATION_FB};
                fstate.profile = foveation_profile_;
                XrResult ur = update_swapchain_fb_(eyes_[i].swapchain,
                    reinterpret_cast<XrSwapchainStateBaseHeaderFB*>(&fstate));
                if (ur != XR_SUCCESS) {
                    CLOG("xrUpdateSwapchainFB(%u) foveation failed: %s (%d)", i, XrResultString(ur), (int)ur);
                    updated_all = false;
                    break;
                }
            }
            if (updated_all) {
                has_foveation_fdm_ = true;
                CLOG("XR_FB_foveation_vulkan active: level=MEDIUM");
            } else {
                for (uint32_t i = 0; i < eye_count_; i++) eyes_[i].foveation_images.clear();
            }
        } else {
            CLOG("xrCreateFoveationProfileFB failed: %s (%d)", XrResultString(fr), (int)fr);
            for (uint32_t i = 0; i < eye_count_; i++) eyes_[i].foveation_images.clear();
        }
    }
    return true;
}

bool XrSessionManager::CreateInputActions(std::string& error) {
    return input_.Init(instance_, session_, traits_, tracker_caps_.supports_eye_gaze,
                       has_valve_frame_controller_, error);
}

void XrSessionManager::SyncActions() {
    input_.SyncActions();
    if (traits_.active_interaction_profile.empty() || interaction_profile_dirty_) {
        interaction_profile_dirty_ = false;
        const std::string p = input_.QueryActiveInteractionProfile();
        if (!p.empty() && p != traits_.active_interaction_profile) {
            traits_.active_interaction_profile = p;
            CLOG("active interaction profile: %s", p.c_str());
        }
    }
}

void XrSessionManager::SetPerformanceTier(PerfTier tier) {
    if (!perf_settings_set_level_ || session_ == XR_NULL_HANDLE || !perf_level_focused_) {
        return;
    }
    if (perf_tier_applied_ && tier == applied_perf_tier_) {
        return;
    }
    applied_perf_tier_ = tier;
    perf_tier_applied_ = true;

    XrPerfSettingsLevelEXT cpu_level = XR_PERF_SETTINGS_LEVEL_SUSTAINED_LOW_EXT;
    XrPerfSettingsLevelEXT gpu_level = XR_PERF_SETTINGS_LEVEL_SUSTAINED_LOW_EXT;
    switch (tier) {
        case PerfTier::LobbyLow:
            cpu_level = XR_PERF_SETTINGS_LEVEL_SUSTAINED_LOW_EXT;
            gpu_level = XR_PERF_SETTINGS_LEVEL_SUSTAINED_HIGH_EXT;
            break;
        case PerfTier::StreamNormal:
            cpu_level = XR_PERF_SETTINGS_LEVEL_SUSTAINED_HIGH_EXT;
            gpu_level = XR_PERF_SETTINGS_LEVEL_SUSTAINED_HIGH_EXT;
            break;
        case PerfTier::StreamBoost:
            cpu_level = XR_PERF_SETTINGS_LEVEL_SUSTAINED_HIGH_EXT;
            gpu_level = thermal_gpu_stepped_down_
                ? XR_PERF_SETTINGS_LEVEL_SUSTAINED_HIGH_EXT
                : XR_PERF_SETTINGS_LEVEL_BOOST_EXT;
            break;
    }
    perf_settings_set_level_(session_, XR_PERF_SETTINGS_DOMAIN_CPU_EXT, cpu_level);
    perf_settings_set_level_(session_, XR_PERF_SETTINGS_DOMAIN_GPU_EXT, gpu_level);
    CLOG("xr: perf tier -> %s (thermal_stepdown=%d cpu=%d gpu=%d)",
         PerfTierName(tier), thermal_gpu_stepped_down_ ? 1 : 0,
         static_cast<int>(cpu_level), static_cast<int>(gpu_level));
}

void XrSessionManager::UpdateAdaptivePerformance(
    bool is_streaming, double gpu_busy_ms, double frame_period_ms,
    bool had_decode_repeat, uint64_t now_ms) {
    const PerfTier next = UpdateAdaptivePerfTier(
        perf_state_, is_streaming, gpu_busy_ms, frame_period_ms, had_decode_repeat, now_ms);
    SetPerformanceTier(next);
}

void XrSessionManager::UpdatePerformanceLevels(bool focused) {
    perf_level_focused_ = focused;
    if (!perf_settings_set_level_ || session_ == XR_NULL_HANDLE) {
        return;
    }
    if (!focused) {
        perf_tier_applied_ = false;
        perf_settings_set_level_(session_, XR_PERF_SETTINGS_DOMAIN_CPU_EXT, XR_PERF_SETTINGS_LEVEL_SUSTAINED_LOW_EXT);
        perf_settings_set_level_(session_, XR_PERF_SETTINGS_DOMAIN_GPU_EXT, XR_PERF_SETTINGS_LEVEL_SUSTAINED_LOW_EXT);
        CLOG("XR perf levels updated: focused=0 cpu=%d gpu=%d",
             static_cast<int>(XR_PERF_SETTINGS_LEVEL_SUSTAINED_LOW_EXT),
             static_cast<int>(XR_PERF_SETTINGS_LEVEL_SUSTAINED_LOW_EXT));
        return;
    }
    perf_tier_applied_ = false;
    SetPerformanceTier(perf_state_.current);
}

bool XrSessionManager::WaitForFrame(bool& should_render) {
    should_render = false;
    if (frame_open_) return false;  // a previous frame was not ended

    const int64_t wait_start = NowNs();

    const bool was_focused = session_focused_;
    int perf_thermal_change = 0;
    bool resumed_from_stop = false;
    if (!PumpEvents(instance_, session_, running_, session_ready_, session_focused_, space_generation_,
                    &current_refresh_hz_, &interaction_profile_dirty_, &perf_thermal_change,
                    &was_stopping_, &resumed_from_stop)) {
        if (!logged_pump_fail_) { CLOG("WaitForFrame: PumpEvents reported session lost"); logged_pump_fail_ = true; }
        return false;
    }
    if (resumed_from_stop && is_yvr_runtime_) {
        yvr_resume_floor_log_pending_ = true;
    }
    bool perf_dirty = (session_focused_ != was_focused);
    if (perf_thermal_change > 0 && !thermal_gpu_stepped_down_) {
        thermal_gpu_stepped_down_ = true;
        perf_dirty = true;
    } else if (perf_thermal_change < 0 && thermal_gpu_stepped_down_) {
        thermal_gpu_stepped_down_ = false;
        perf_dirty = true;
    }
    if (perf_dirty) {
        UpdatePerformanceLevels(session_focused_);
    }
    if (session_focused_ && !was_focused) {
        // Re-try any supported eye/face tracker that failed before an Android runtime
        // permission dialog (e.g. Quest Pro EYE_TRACKING) was approved.
        trackers_.RetryPendingEyeFaceTrackers(/*force=*/true);
    }
    if (!running_ || !session_ready_) {
        if (!logged_not_running_) {
            CLOG("WaitForFrame: not running yet (running=%d ready=%d)", (int)running_, (int)session_ready_);
            logged_not_running_ = true;
        }
        return false;
    }
    if (!logged_first_render_) { CLOG("WaitForFrame: first frame"); logged_first_render_ = true; }
    if (session_focused_ && session_ != XR_NULL_HANDLE) {
        EnsureSupportedRefreshRatesEnumerated();
    }
    if (pending_refresh_hz_ > 0.0f && session_focused_) {
        ApplyPendingRefreshRate();
    } else if (session_focused_ && !queried_auto_refresh_rate_ && get_refresh_rate_fb_ && session_ != XR_NULL_HANDLE) {
        queried_auto_refresh_rate_ = true;
        float cur_hz = 0.0f;
        if (get_refresh_rate_fb_(session_, &cur_hz) == XR_SUCCESS &&
            std::isfinite(cur_hz) && cur_hz >= 50.0f && cur_hz <= 240.0f) {
            current_refresh_hz_ = cur_hz;
            CLOG("xrGetDisplayRefreshRateFB (auto): %.1f Hz", cur_hz);
        }
    }

    XrFrameWaitInfo wait_info{XR_TYPE_FRAME_WAIT_INFO};
    frame_state_ = {XR_TYPE_FRAME_STATE};
    XrResult r = xrWaitFrame(session_, &wait_info, &frame_state_);
    if (r != XR_SUCCESS) {
        LOGE("xrWaitFrame: %s", XrResultString(r));
        if (r == XR_ERROR_SESSION_LOST || r == XR_ERROR_INSTANCE_LOST) {
            logged_pump_fail_ = true;
            running_ = false;
            session_focused_ = false;
        }
        return false;
    }

    struct timespec wake_mono_ts{};
    clock_gettime(CLOCK_MONOTONIC, &wake_mono_ts);
    const int64_t wake_steady_ns = NowNs();
    XrTime wake_xr = 0;
    const char* slack_src = nullptr;
    if (convert_timespec_to_time_ &&
        convert_timespec_to_time_(instance_, &wake_mono_ts, &wake_xr) == XR_SUCCESS) {
        wake_slack_ms_ = double(frame_state_.predictedDisplayTime - wake_xr) / 1e6;
        slack_src = "XR_KHR_convert_timespec_time";
    } else {
        const int64_t mono_ns = int64_t(wake_mono_ts.tv_sec) * 1000000000LL + wake_mono_ts.tv_nsec;
        struct timespec boot_ts{};
        clock_gettime(CLOCK_BOOTTIME, &boot_ts);
        const int64_t boot_ns = int64_t(boot_ts.tv_sec) * 1000000000LL + boot_ts.tv_nsec;
        constexpr int64_t kMaxEpochDeltaNs = 5000000000LL;
        const int64_t d_mono = frame_state_.predictedDisplayTime - mono_ns;
        const int64_t d_boot = frame_state_.predictedDisplayTime - boot_ns;
        if (std::abs(d_mono) < kMaxEpochDeltaNs) {
            wake_slack_ms_ = double(d_mono) / 1e6;
            slack_src = "CLOCK_MONOTONIC";
        } else if (std::abs(d_boot) < kMaxEpochDeltaNs) {
            wake_slack_ms_ = double(d_boot) / 1e6;
            slack_src = "CLOCK_BOOTTIME";
        } else {
            wake_slack_ms_ = -1.0;
        }
    }
    predicted_display_steady_ms_ = (wake_slack_ms_ >= 0.0)
        ? (double(wake_steady_ns) * 1e-6 + wake_slack_ms_)
        : 0.0;
    if (!logged_slack_clock_) {
        logged_slack_clock_ = true;
        CLOG("timing: compositor slack source=%s S=%.2f ms (period=%.2f ms)",
             slack_src ? slack_src : "unavailable", wake_slack_ms_,
             double(frame_state_.predictedDisplayPeriod) / 1e6);
    }

    XrFrameBeginInfo begin_info{XR_TYPE_FRAME_BEGIN_INFO};
    // Per OpenXR Vulkan spec, xrBeginFrame does not submit on the graphics queue; avoid
    // contending with DecodeWorker's queue lock right before pose & gaze sampling.
    r = xrBeginFrame(session_, &begin_info);
    if (r != XR_SUCCESS) {
        LOGE("xrBeginFrame: %s", XrResultString(r));
        if (r == XR_ERROR_SESSION_LOST || r == XR_ERROR_INSTANCE_LOST) {
            logged_pump_fail_ = true;
            running_ = false;
            session_focused_ = false;
        }
        return false;
    }
    frame_open_ = true;

    // Locate views for the predicted display time. This must happen every frame: the runtime
    // rejects stale or missing projection views.
    XrViewLocateInfo locate_info{XR_TYPE_VIEW_LOCATE_INFO};
    locate_info.viewConfigurationType = view_config_;
    locate_info.displayTime = frame_state_.predictedDisplayTime;
    locate_info.space = reference_space_;
    XrViewState view_state{XR_TYPE_VIEW_STATE};
    uint32_t view_count = eye_count_;
    r = xrLocateViews(session_, &locate_info, &view_state, view_count, &view_count, views_.data());
    if (r != XR_SUCCESS) {
        LOGE("xrLocateViews: %s", XrResultString(r));
        // The frame is already begun; end it with no layers so the runtime is not left
        // waiting for a matching xrEndFrame.
        XrFrameEndInfo end_info{XR_TYPE_FRAME_END_INFO};
        end_info.displayTime = frame_state_.predictedDisplayTime;
        end_info.environmentBlendMode = XR_ENVIRONMENT_BLEND_MODE_OPAQUE;
        end_info.layerCount = 0;
        end_info.layers = nullptr;
        {
            auto qlk = LockQueue();
            xrEndFrame(session_, &end_info);
        }
        frame_open_ = false;
        if (r == XR_ERROR_SESSION_LOST || r == XR_ERROR_INSTANCE_LOST) {
            logged_pump_fail_ = true;
            running_ = false;
            session_focused_ = false;
        }
        return false;
    }

    auto compute_head_from_views = [](const XrView* v, uint32_t cnt, XrViewStateFlags flags) -> XrPosef {
        if (cnt == 2 && (flags & XR_VIEW_STATE_POSITION_VALID_BIT) != 0) {
            const XrQuaternionf& q0 = v[0].pose.orientation;
            XrQuaternionf q1 = v[1].pose.orientation;
            if (q0.x * q1.x + q0.y * q1.y + q0.z * q1.z + q0.w * q1.w < 0.0f) {
                q1.x = -q1.x; q1.y = -q1.y; q1.z = -q1.z; q1.w = -q1.w;
            }
            float mx = q0.x + q1.x, my = q0.y + q1.y, mz = q0.z + q1.z, mw = q0.w + q1.w;
            float len = std::sqrt(mx * mx + my * my + mz * mz + mw * mw);
            XrPosef out{};
            out.orientation = (len > 1e-5f) ? XrQuaternionf{mx / len, my / len, mz / len, mw / len} : q0;
            out.position = {
                (v[0].pose.position.x + v[1].pose.position.x) * 0.5f,
                (v[0].pose.position.y + v[1].pose.position.y) * 0.5f,
                (v[0].pose.position.z + v[1].pose.position.z) * 0.5f,
            };
            return out;
        }
        return v[0].pose;
    };

    // The head is the MIDPOINT between the eyes, not the left eye.
    have_pose = true;
    head_pose = compute_head_from_views(views_.data(), eye_count_, view_state.viewStateFlags);
    const bool stabilize_fov = (traits_.controller_family == "SteamFrame");
    for (uint32_t i = 0; i < eye_count_ && i < 2; i++) {
        if (stabilize_fov) {
            const FovAngles curr{
                views_[i].fov.angleLeft, views_[i].fov.angleRight,
                views_[i].fov.angleUp, views_[i].fov.angleDown};
            const FovAngles stable = StabilizeSteamFrameFov(last_stable_fov_[i], has_stable_fov_[i], curr);
            last_stable_fov_[i] = stable;
            has_stable_fov_[i] = true;
            views_[i].fov = XrFovf{stable.left, stable.right, stable.up, stable.down};
        }
        eye_fov[i] = views_[i].fov;
    }
    head_fov = eye_fov[0];
    eyes_positioned = (view_state.viewStateFlags & XR_VIEW_STATE_POSITION_VALID_BIT) != 0 &&
                      eye_count_ == 2;
    if (eyes_positioned) {
        for (uint32_t i = 0; i < 2; i++) eye_position[i] = views_[i].pose.position;
    }
    predicted_display_time = frame_state_.predictedDisplayTime;
    predicted_display_period = frame_state_.predictedDisplayPeriod;
    if (predicted_display_period > 0) {
        const float period_hz = 1e9f / float(predicted_display_period);
        if (std::isfinite(period_hz) && period_hz >= 50.0f && period_hz <= 240.0f) {
            current_refresh_hz_ = period_hz;
        }
    }

    // Velocities are what let the PC extrapolate to the photon time instead of rendering
    // for a pose that is already stale by the whole pipeline latency.
    XrSpaceVelocity velocity{XR_TYPE_SPACE_VELOCITY};
    XrSpaceLocation location{XR_TYPE_SPACE_LOCATION};
    location.next = &velocity;
    have_velocity = false;
    linear_velocity = XrVector3f{0.0f, 0.0f, 0.0f};
    angular_velocity = XrVector3f{0.0f, 0.0f, 0.0f};
    if (view_space_ != XR_NULL_HANDLE &&
        xrLocateSpace(view_space_, reference_space_, frame_state_.predictedDisplayTime, &location) == XR_SUCCESS) {
        if ((velocity.velocityFlags & XR_SPACE_VELOCITY_LINEAR_VALID_BIT) != 0) {
            linear_velocity = velocity.linearVelocity;
            have_velocity = true;
        }
        if ((velocity.velocityFlags & XR_SPACE_VELOCITY_ANGULAR_VALID_BIT) != 0) {
            angular_velocity = velocity.angularVelocity;
            have_velocity = true;
        }
    }
    // Some runtimes (e.g. YVR / Play For Dream MR) report OpenXR velocities in an unexpected
    // reference frame. Derive linear and angular velocities directly in reference_space_ by
    // locating view_space_ at predictedDisplayTime + dt.
    if (view_space_ != XR_NULL_HANDLE && (is_yvr_runtime_ || !have_velocity)) {
        const XrDuration dt_ns = std::max<XrDuration>(frame_state_.predictedDisplayPeriod, 10000000LL);
        XrSpaceLocation cur_loc{XR_TYPE_SPACE_LOCATION};
        XrSpaceLocation fut_loc{XR_TYPE_SPACE_LOCATION};
        if (xrLocateSpace(view_space_, reference_space_, frame_state_.predictedDisplayTime, &cur_loc) == XR_SUCCESS &&
            xrLocateSpace(view_space_, reference_space_, frame_state_.predictedDisplayTime + dt_ns, &fut_loc) == XR_SUCCESS &&
            (cur_loc.locationFlags & XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) != 0 &&
            (fut_loc.locationFlags & XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) != 0) {
            const float dt_s = float(double(dt_ns) * 1e-9);
            if ((cur_loc.locationFlags & XR_SPACE_LOCATION_POSITION_VALID_BIT) != 0 &&
                (fut_loc.locationFlags & XR_SPACE_LOCATION_POSITION_VALID_BIT) != 0) {
                linear_velocity = {
                    (fut_loc.pose.position.x - cur_loc.pose.position.x) / dt_s,
                    (fut_loc.pose.position.y - cur_loc.pose.position.y) / dt_s,
                    (fut_loc.pose.position.z - cur_loc.pose.position.z) / dt_s,
                };
            }
            const XrQuaternionf qc = cur_loc.pose.orientation;
            const XrQuaternionf qf = fut_loc.pose.orientation;
            const XrQuaternionf qi{-qc.x, -qc.y, -qc.z, qc.w};
            XrQuaternionf dq{
                qf.w * qi.x + qf.x * qi.w + qf.y * qi.z - qf.z * qi.y,
                qf.w * qi.y - qf.x * qi.z + qf.y * qi.w + qf.z * qi.x,
                qf.w * qi.z + qf.x * qi.y - qf.y * qi.x + qf.z * qi.w,
                qf.w * qi.w - qf.x * qi.x - qf.y * qi.y - qf.z * qi.z,
            };
            if (dq.w < 0.0f) { dq.x = -dq.x; dq.y = -dq.y; dq.z = -dq.z; dq.w = -dq.w; }
            const float sin_half = std::sqrt(dq.x * dq.x + dq.y * dq.y + dq.z * dq.z);
            if (sin_half > 1e-6f) {
                const float angle = 2.0f * std::atan2(sin_half, dq.w);
                const float scale = (angle / sin_half) / dt_s;
                angular_velocity = {dq.x * scale, dq.y * scale, dq.z * scale};
            } else {
                angular_velocity = {0.0f, 0.0f, 0.0f};
            }
            have_velocity = true;
            if (!logged_yvr_velocity_fix_) {
                logged_yvr_velocity_fix_ = true;
                CLOG("tracking: using reference-space future locate velocity (dt=%.2f ms, yvr=%s)",
                     dt_s * 1000.0f, is_yvr_runtime_ ? "yes" : "fallback");
            }
        }
    }

    should_render = frame_state_.shouldRender != XR_FALSE;
    wait_ms_ = (double)(NowNs() - wait_start) / 1e6;
    view_state_flags_ = view_state.viewStateFlags;

    // Update floor height offset BEFORE reading hands so head, eyes, and controllers move in lockstep.
    if (space_generation_ != last_floor_space_gen_) {
        last_floor_space_gen_ = space_generation_;
        floor_recenter_pending_ = true;
    }
    if ((view_state.viewStateFlags & XR_VIEW_STATE_POSITION_VALID_BIT) != 0) {
        const float raw_y = head_pose.position.y;
        if (floor_target_cm_ < 0) {
            floor_offset_ = 0.0f;
            floor_calibrated_ = true;
            floor_recenter_pending_ = false;
        } else if (floor_target_cm_ > 0) {
            if (!floor_calibrated_ || floor_recenter_pending_) {
                floor_offset_ = float(floor_target_cm_) / 100.0f - raw_y;
                floor_calibrated_ = true;
                floor_recenter_pending_ = false;
                CLOG("floor: target %.2f m -> offset %+.3f m (raw_y=%.3f m)",
                     float(floor_target_cm_) / 100.0f, floor_offset_, raw_y);
            }
        } else if (!space_is_floor_) {
            if (!floor_calibrated_ || floor_recenter_pending_) {
                floor_offset_ = kNominalStandingHeight - raw_y;
                floor_calibrated_ = true;
                floor_recenter_pending_ = false;
                CLOG("floor: LOCAL auto offset %+.3f m (raw_y=%.3f -> %.3f m)",
                     floor_offset_, raw_y, raw_y + floor_offset_);
            }
        } else if (is_yvr_runtime_) {
            bool has_stage_y = false;
            float stage_y = 0.0f;
            const bool want_stage_probe =
                (!logged_stage_diag_ || yvr_resume_floor_log_pending_ ||
                 !floor_calibrated_ || floor_recenter_pending_) &&
                reference_space_kind_ == 1 && view_space_ != XR_NULL_HANDLE;
            if (want_stage_probe) {
                const bool is_resume_check = yvr_resume_floor_log_pending_;
                const bool log_diag = !logged_stage_diag_ || is_resume_check;
                logged_stage_diag_ = true;
                yvr_resume_floor_log_pending_ = false;
                XrSpace stage_sp = XR_NULL_HANDLE;
                XrReferenceSpaceCreateInfo sci{XR_TYPE_REFERENCE_SPACE_CREATE_INFO};
                sci.referenceSpaceType = XR_REFERENCE_SPACE_TYPE_STAGE;
                sci.poseInReferenceSpace = {{0, 0, 0, 1}, {0, 0, 0}};
                if (xrCreateReferenceSpace(session_, &sci, &stage_sp) == XR_SUCCESS && stage_sp != XR_NULL_HANDLE) {
                    XrSpaceLocation sloc{XR_TYPE_SPACE_LOCATION};
                    if (xrLocateSpace(view_space_, stage_sp, frame_state_.predictedDisplayTime, &sloc) == XR_SUCCESS &&
                        (sloc.locationFlags & XR_SPACE_LOCATION_POSITION_VALID_BIT) != 0) {
                        has_stage_y = true;
                        stage_y = sloc.pose.position.y;
                        have_last_stage_y_ = true;
                        last_stage_y_ = stage_y;
                        if (log_diag) {
                            if (is_resume_check) {
                                CLOG("YVR resume floor check: local_floor_y=%.3f stage_y=%.3f floor_offset=%.3f",
                                     raw_y, stage_y, floor_offset_);
                            } else {
                                CLOG("floor: YVR diagnostic STAGE_y=%.3f m vs LOCAL_FLOOR_y=%.3f m",
                                     stage_y, raw_y);
                            }
                        }
                    }
                    xrDestroySpace(stage_sp);
                }
            }
            if (ShouldClearYvrFloorOffset(raw_y, floor_offset_, have_last_floor_raw_y_, last_floor_raw_y_)) {
                floor_offset_ = 0.0f;
                floor_calibrated_ = true;
                floor_recenter_pending_ = false;
                CLOG("floor: calibrated headset floor detected (raw_y=%.3f m); cleared offset", raw_y);
            } else if (!floor_calibrated_ || floor_recenter_pending_) {
                floor_offset_ = ComputeYvrAutoFloorOffset(
                    raw_y, has_stage_y, stage_y, kNominalStandingHeight);
                floor_calibrated_ = true;
                floor_recenter_pending_ = false;
                CLOG("floor: YVR auto offset %+.3f m (raw_y=%.3f -> %.3f m, stage_y=%s%.3f)",
                     floor_offset_, raw_y, raw_y + floor_offset_,
                     has_stage_y ? "" : "n/a:", stage_y);
            }
            last_floor_raw_y_ = raw_y;
            have_last_floor_raw_y_ = true;
        } else {
            floor_offset_ = 0.0f;
        }
    }

    // Actions must be synchronised once per frame, after xrBeginFrame, before any state read.
    SyncActions();
    ReadHands();
    return true;
}

bool XrSessionManager::ProbeStageHeightMeters(float& out_stage_y) const {
    out_stage_y = 0.0f;
    if (session_ == XR_NULL_HANDLE || !have_pose) return false;
    if (reference_space_kind_ == 0) {
        out_stage_y = head_pose.position.y;
        return std::isfinite(out_stage_y);
    }
    if (view_space_ == XR_NULL_HANDLE || frame_state_.predictedDisplayTime <= 0) {
        if (have_last_stage_y_) {
            out_stage_y = last_stage_y_;
            return true;
        }
        return false;
    }
    XrSpace stage_sp = XR_NULL_HANDLE;
    XrReferenceSpaceCreateInfo sci{XR_TYPE_REFERENCE_SPACE_CREATE_INFO};
    sci.referenceSpaceType = XR_REFERENCE_SPACE_TYPE_STAGE;
    sci.poseInReferenceSpace = {{0, 0, 0, 1}, {0, 0, 0}};
    if (xrCreateReferenceSpace(session_, &sci, &stage_sp) != XR_SUCCESS || stage_sp == XR_NULL_HANDLE) {
        return false;
    }
    XrSpaceLocation sloc{XR_TYPE_SPACE_LOCATION};
    const bool ok =
        (xrLocateSpace(view_space_, stage_sp, frame_state_.predictedDisplayTime, &sloc) == XR_SUCCESS) &&
        ((sloc.locationFlags & XR_SPACE_LOCATION_POSITION_VALID_BIT) != 0) &&
        std::isfinite(sloc.pose.position.y);
    if (ok) {
        out_stage_y = sloc.pose.position.y;
    }
    xrDestroySpace(stage_sp);
    return ok;
}

bool XrSessionManager::SamplePoseAtElapsedNs(int64_t elapsed_since_wake_ns, TrackedPoseSnapshot& out) {
    if (!running_ || !session_ready_ || session_ == XR_NULL_HANDLE ||
        reference_space_ == XR_NULL_HANDLE || predicted_display_time <= 0) {
        return false;
    }
    const XrTime target_time = predicted_display_time + std::max<XrDuration>(0, elapsed_since_wake_ns);
    std::array<XrView, 2> tmp_views{{{XR_TYPE_VIEW}, {XR_TYPE_VIEW}}};
    XrViewLocateInfo locate_info{XR_TYPE_VIEW_LOCATE_INFO};
    locate_info.viewConfigurationType = view_config_;
    locate_info.displayTime = target_time;
    locate_info.space = reference_space_;
    XrViewState view_state{XR_TYPE_VIEW_STATE};
    uint32_t view_count = std::min<uint32_t>(eye_count_, 2);
    if (view_count == 0 ||
        xrLocateViews(session_, &locate_info, &view_state, view_count, &view_count, tmp_views.data()) != XR_SUCCESS ||
        (view_state.viewStateFlags & XR_VIEW_STATE_ORIENTATION_VALID_BIT) == 0 || view_count == 0) {
        return false;
    }

    out = {};
    out.display_time = target_time;
    out.have_pose = true;
    out.eyes_positioned = (view_state.viewStateFlags & XR_VIEW_STATE_POSITION_VALID_BIT) != 0 && view_count == 2;
    if (out.eyes_positioned) {
        const XrQuaternionf& q0 = tmp_views[0].pose.orientation;
        XrQuaternionf q1 = tmp_views[1].pose.orientation;
        if (q0.x * q1.x + q0.y * q1.y + q0.z * q1.z + q0.w * q1.w < 0.0f) {
            q1.x = -q1.x; q1.y = -q1.y; q1.z = -q1.z; q1.w = -q1.w;
        }
        float mx = q0.x + q1.x, my = q0.y + q1.y, mz = q0.z + q1.z, mw = q0.w + q1.w;
        float len = std::sqrt(mx * mx + my * my + mz * mz + mw * mw);
        out.head_pose.orientation = (len > 1e-5f) ? XrQuaternionf{mx / len, my / len, mz / len, mw / len} : q0;
        out.head_pose.position = {
            (tmp_views[0].pose.position.x + tmp_views[1].pose.position.x) * 0.5f,
            (tmp_views[0].pose.position.y + tmp_views[1].pose.position.y) * 0.5f,
            (tmp_views[0].pose.position.z + tmp_views[1].pose.position.z) * 0.5f,
        };
    } else {
        out.head_pose = tmp_views[0].pose;
    }
    for (uint32_t i = 0; i < view_count && i < 2; i++) {
        out.eye_views[i] = tmp_views[i].pose;
        out.eye_fov[i] = tmp_views[i].fov;
    }

    if (view_space_ != XR_NULL_HANDLE) {
        XrSpaceVelocity velocity{XR_TYPE_SPACE_VELOCITY};
        XrSpaceLocation location{XR_TYPE_SPACE_LOCATION};
        location.next = &velocity;
        if (!is_yvr_runtime_ &&
            xrLocateSpace(view_space_, reference_space_, target_time, &location) == XR_SUCCESS) {
            if ((velocity.velocityFlags & XR_SPACE_VELOCITY_LINEAR_VALID_BIT) != 0) {
                out.linear_velocity = velocity.linearVelocity;
                out.have_velocity = true;
            }
            if ((velocity.velocityFlags & XR_SPACE_VELOCITY_ANGULAR_VALID_BIT) != 0) {
                out.angular_velocity = velocity.angularVelocity;
                out.have_velocity = true;
            }
        }
        if (is_yvr_runtime_ || !out.have_velocity) {
            const XrDuration dt_ns = std::max<XrDuration>(predicted_display_period, 10000000LL);
            XrSpaceLocation cur_loc{XR_TYPE_SPACE_LOCATION};
            XrSpaceLocation fut_loc{XR_TYPE_SPACE_LOCATION};
            if (xrLocateSpace(view_space_, reference_space_, target_time, &cur_loc) == XR_SUCCESS &&
                xrLocateSpace(view_space_, reference_space_, target_time + dt_ns, &fut_loc) == XR_SUCCESS &&
                (cur_loc.locationFlags & XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) != 0 &&
                (fut_loc.locationFlags & XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) != 0) {
                const float dt_s = float(double(dt_ns) * 1e-9);
                if ((cur_loc.locationFlags & XR_SPACE_LOCATION_POSITION_VALID_BIT) != 0 &&
                    (fut_loc.locationFlags & XR_SPACE_LOCATION_POSITION_VALID_BIT) != 0) {
                    out.linear_velocity = {
                        (fut_loc.pose.position.x - cur_loc.pose.position.x) / dt_s,
                        (fut_loc.pose.position.y - cur_loc.pose.position.y) / dt_s,
                        (fut_loc.pose.position.z - cur_loc.pose.position.z) / dt_s,
                    };
                }
                const XrQuaternionf qc = cur_loc.pose.orientation;
                const XrQuaternionf qf = fut_loc.pose.orientation;
                const XrQuaternionf qi{-qc.x, -qc.y, -qc.z, qc.w};
                XrQuaternionf dq{
                    qf.w * qi.x + qf.x * qi.w + qf.y * qi.z - qf.z * qi.y,
                    qf.w * qi.y - qf.x * qi.z + qf.y * qi.w + qf.z * qi.x,
                    qf.w * qi.z + qf.x * qi.y - qf.y * qi.x + qf.z * qi.w,
                    qf.w * qi.w - qf.x * qi.x - qf.y * qi.y - qf.z * qi.z,
                };
                if (dq.w < 0.0f) { dq.x = -dq.x; dq.y = -dq.y; dq.z = -dq.z; dq.w = -dq.w; }
                const float sin_half = std::sqrt(dq.x * dq.x + dq.y * dq.y + dq.z * dq.z);
                if (sin_half > 1e-6f) {
                    const float angle = 2.0f * std::atan2(sin_half, dq.w);
                    const float scale = (angle / sin_half) / dt_s;
                    out.angular_velocity = {dq.x * scale, dq.y * scale, dq.z * scale};
                }
                out.have_velocity = true;
            }
        }
    }
    // On mid-poses, prefer direct XR_FB_eye_tracking_social sampling at current XR time when
    // available, because XR_EXT_eye_gaze_interaction only refreshes on xrSyncActions (1x/frame).
    bool got_social_gaze = false;
    if (trackers_.HasSocialEyeTracking()) {
        XrTime gaze_time = target_time;
        if (convert_timespec_to_time_) {
            struct timespec now_ts{};
            if (::clock_gettime(CLOCK_MONOTONIC, &now_ts) == 0) {
                XrTime now_xr = 0;
                if (convert_timespec_to_time_(instance_, &now_ts, &now_xr) == XR_SUCCESS && now_xr > 0) {
                    gaze_time = now_xr;
                }
            }
        }
        got_social_gaze = trackers_.SampleEyeGazeOnly(view_space_, gaze_time, out.gaze_pose);
        out.have_gaze = got_social_gaze;
    }
    if (!got_social_gaze) {
        input_.ReadGaze(view_space_, target_time, out.have_gaze, out.gaze_pose);
    }
    return true;
}

void XrSessionManager::ReadHands() {
    face_eye_ = FaceEyeSample{};
    input_.Read(reference_space_, view_space_, frame_state_.predictedDisplayTime,
                floor_height_offset(), have_gaze, gaze_pose, face_eye_);
    trackers_.Sample(view_space_, frame_state_.predictedDisplayTime,
                     have_gaze, gaze_pose, face_eye_);
    has_hand_tracking_packet_ = trackers_.SampleHands(
        reference_space_, frame_state_.predictedDisplayTime, floor_height_offset(), hand_tracking_packet_);
}

bool XrSessionManager::AcquireEye(uint32_t eye, uint32_t& image_index) {
    if (eye >= eye_count_) return false;
    XrEye& e = eyes_[eye];
    uint32_t index = 0;
    XrSwapchainImageAcquireInfo acq{XR_TYPE_SWAPCHAIN_IMAGE_ACQUIRE_INFO};
    XrResult r = XR_ERROR_RUNTIME_FAILURE;
    {
        auto qlk = LockQueue();
        r = xrAcquireSwapchainImage(e.swapchain, &acq, &index);
    }
    if (r != XR_SUCCESS) { LOGE("xrAcquireSwapchainImage(%u): %s", eye, XrResultString(r)); return false; }
    XrSwapchainImageWaitInfo wait{XR_TYPE_SWAPCHAIN_IMAGE_WAIT_INFO};
    wait.timeout = 1000000000LL; // 1 s: never hang the render thread silently
    r = xrWaitSwapchainImage(e.swapchain, &wait);
    if (r != XR_SUCCESS) {
        LOGE("xrWaitSwapchainImage(%u): %s", eye, XrResultString(r));
        CLOG("xrWaitSwapchainImage(%u) failed: %s (%d)", eye, XrResultString(r), (int)r);
        XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
        auto qlk = LockQueue();
        xrReleaseSwapchainImage(e.swapchain, &rel);
        return false;
    }

    image_index = index;
    frame_image_index_[eye] = index;
    frame_acquired_[eye] = true;
    if (acquired_count_ == 0) { acquired_any_ = true; }
    acquired_count_++;
    return true;
}

bool XrSessionManager::AcquireFocusEye(uint32_t eye, uint32_t& image_index) {
    if (eye >= eye_count_ || !supports_focus_layer()) return false;
    XrEye& fe = focus_eyes_[eye];
    uint32_t index = 0;
    XrSwapchainImageAcquireInfo acq{XR_TYPE_SWAPCHAIN_IMAGE_ACQUIRE_INFO};
    XrResult r = XR_ERROR_RUNTIME_FAILURE;
    {
        auto qlk = LockQueue();
        r = xrAcquireSwapchainImage(fe.swapchain, &acq, &index);
    }
    if (r != XR_SUCCESS) { LOGE("xrAcquireSwapchainImage(focus %u): %s", eye, XrResultString(r)); return false; }
    XrSwapchainImageWaitInfo wait{XR_TYPE_SWAPCHAIN_IMAGE_WAIT_INFO};
    wait.timeout = 1000000000LL;
    r = xrWaitSwapchainImage(fe.swapchain, &wait);
    if (r != XR_SUCCESS) {
        LOGE("xrWaitSwapchainImage(focus %u): %s", eye, XrResultString(r));
        XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
        auto qlk = LockQueue();
        xrReleaseSwapchainImage(fe.swapchain, &rel);
        return false;
    }
    image_index = index;
    focus_frame_acquired_[eye] = true;
    return true;
}

bool XrSessionManager::AcquireHudQuad(uint32_t& image_index) {
    if (!supports_hud_layer() || hud_quad_frame_acquired_) return false;
    uint32_t index = 0;
    XrSwapchainImageAcquireInfo acq{XR_TYPE_SWAPCHAIN_IMAGE_ACQUIRE_INFO};
    XrResult r = XR_ERROR_RUNTIME_FAILURE;
    {
        auto qlk = LockQueue();
        r = xrAcquireSwapchainImage(hud_quad_.swapchain, &acq, &index);
    }
    if (r != XR_SUCCESS) { LOGE("xrAcquireSwapchainImage(hud): %s", XrResultString(r)); return false; }
    XrSwapchainImageWaitInfo wait{XR_TYPE_SWAPCHAIN_IMAGE_WAIT_INFO};
    wait.timeout = 1000000000LL;
    r = xrWaitSwapchainImage(hud_quad_.swapchain, &wait);
    if (r != XR_SUCCESS) {
        LOGE("xrWaitSwapchainImage(hud): %s", XrResultString(r));
        XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
        auto qlk = LockQueue();
        xrReleaseSwapchainImage(hud_quad_.swapchain, &rel);
        return false;
    }
    image_index = index;
    hud_quad_frame_acquired_ = true;
    return true;
}

bool XrSessionManager::AcquireLobbyQuad(uint32_t& image_index) {
    if (!supports_lobby_quad() || lobby_quad_frame_acquired_) return false;
    uint32_t index = 0;
    XrSwapchainImageAcquireInfo acq{XR_TYPE_SWAPCHAIN_IMAGE_ACQUIRE_INFO};
    XrResult r = XR_ERROR_RUNTIME_FAILURE;
    {
        auto qlk = LockQueue();
        r = xrAcquireSwapchainImage(lobby_quad_.swapchain, &acq, &index);
    }
    if (r != XR_SUCCESS) { LOGE("xrAcquireSwapchainImage(lobby): %s", XrResultString(r)); return false; }
    XrSwapchainImageWaitInfo wait{XR_TYPE_SWAPCHAIN_IMAGE_WAIT_INFO};
    wait.timeout = 1000000000LL;
    r = xrWaitSwapchainImage(lobby_quad_.swapchain, &wait);
    if (r != XR_SUCCESS) {
        LOGE("xrWaitSwapchainImage(lobby): %s", XrResultString(r));
        XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
        auto qlk = LockQueue();
        xrReleaseSwapchainImage(lobby_quad_.swapchain, &rel);
        return false;
    }
    if (index >= lobby_quad_.images.size()) {
        XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
        auto qlk = LockQueue();
        xrReleaseSwapchainImage(lobby_quad_.swapchain, &rel);
        return false;
    }
    image_index = index;
    lobby_quad_frame_acquired_ = true;
    return true;
}

bool XrSessionManager::AcquireLobbyReticleQuad(uint32_t style_idx, uint32_t& image_index) {
    if (style_idx >= 2u || !supports_lobby_reticle() || lobby_reticle_frame_acquired_[style_idx]) return false;
    XrEye& rq = lobby_reticle_quad_[style_idx];
    uint32_t index = 0;
    XrSwapchainImageAcquireInfo acq{XR_TYPE_SWAPCHAIN_IMAGE_ACQUIRE_INFO};
    XrResult r = XR_ERROR_RUNTIME_FAILURE;
    {
        auto qlk = LockQueue();
        r = xrAcquireSwapchainImage(rq.swapchain, &acq, &index);
    }
    if (r != XR_SUCCESS) { LOGE("xrAcquireSwapchainImage(reticle %u): %s", style_idx, XrResultString(r)); return false; }
    XrSwapchainImageWaitInfo wait{XR_TYPE_SWAPCHAIN_IMAGE_WAIT_INFO};
    wait.timeout = 1000000000LL;
    r = xrWaitSwapchainImage(rq.swapchain, &wait);
    if (r != XR_SUCCESS) {
        LOGE("xrWaitSwapchainImage(reticle %u): %s", style_idx, XrResultString(r));
        XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
        auto qlk = LockQueue();
        xrReleaseSwapchainImage(rq.swapchain, &rel);
        return false;
    }
    if (index >= rq.images.size()) {
        XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
        auto qlk = LockQueue();
        xrReleaseSwapchainImage(rq.swapchain, &rel);
        return false;
    }
    image_index = index;
    lobby_reticle_frame_acquired_[style_idx] = true;
    return true;
}

bool XrSessionManager::AcquireSpaceWarpImages(uint32_t eye, VkImage& out_mv_img, VkImageView& out_mv_view, VkImage& out_depth_img) {
    out_mv_img = VK_NULL_HANDLE;
    out_mv_view = VK_NULL_HANDLE;
    out_depth_img = VK_NULL_HANDLE;
    if (eye >= 2 || !IsSpaceWarpSupported() ||
        sw_mv_swapchain_[eye] == XR_NULL_HANDLE || sw_depth_swapchain_[eye] == XR_NULL_HANDLE) {
        return false;
    }
    if (sw_frame_acquired_[eye]) return false;

    uint32_t mv_idx = 0, dp_idx = 0;
    XrSwapchainImageAcquireInfo acq{XR_TYPE_SWAPCHAIN_IMAGE_ACQUIRE_INFO};
    XrResult r_mv = XR_ERROR_RUNTIME_FAILURE;
    XrResult r_dp = XR_ERROR_RUNTIME_FAILURE;
    {
        auto qlk = LockQueue();
        r_mv = xrAcquireSwapchainImage(sw_mv_swapchain_[eye], &acq, &mv_idx);
        if (r_mv == XR_SUCCESS) {
            r_dp = xrAcquireSwapchainImage(sw_depth_swapchain_[eye], &acq, &dp_idx);
            if (r_dp != XR_SUCCESS) {
                XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
                xrReleaseSwapchainImage(sw_mv_swapchain_[eye], &rel);
            }
        }
    }
    if (r_mv != XR_SUCCESS || r_dp != XR_SUCCESS) {
        LOGE("xrAcquireSwapchainImage(space_warp %u): mv=%s dp=%s", eye, XrResultString(r_mv), XrResultString(r_dp));
        return false;
    }

    XrSwapchainImageWaitInfo wait{XR_TYPE_SWAPCHAIN_IMAGE_WAIT_INFO};
    wait.timeout = 1000000000LL;
    if (xrWaitSwapchainImage(sw_mv_swapchain_[eye], &wait) != XR_SUCCESS ||
        xrWaitSwapchainImage(sw_depth_swapchain_[eye], &wait) != XR_SUCCESS) {
        auto qlk = LockQueue();
        XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
        xrReleaseSwapchainImage(sw_mv_swapchain_[eye], &rel);
        xrReleaseSwapchainImage(sw_depth_swapchain_[eye], &rel);
        return false;
    }
    if (mv_idx >= sw_mv_images_[eye].size() || dp_idx >= sw_depth_images_[eye].size()) {
        auto qlk = LockQueue();
        XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
        xrReleaseSwapchainImage(sw_mv_swapchain_[eye], &rel);
        xrReleaseSwapchainImage(sw_depth_swapchain_[eye], &rel);
        return false;
    }
    out_mv_img = sw_mv_images_[eye][mv_idx].image;
    out_mv_view = sw_mv_views_[eye][mv_idx];
    out_depth_img = sw_depth_images_[eye][dp_idx].image;
    sw_frame_acquired_[eye] = true;
    return true;
}

bool XrSessionManager::EndFrame(bool rendered) {
    if (!frame_open_) return false;

    // Release whatever was acquired, and build the projection layers from those eyes.
    // An eye that was never acquired cannot be referenced by a layer.
    uint32_t layer_views = 0;
    bool all_focus_acquired = (eye_count_ > 0);
    bool all_sw_acquired = (eye_count_ >= 2);
    {
        auto qlk = LockQueue();
        for (uint32_t i = 0; i < eye_count_; i++) {
            if (frame_acquired_[i]) {
                XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
                xrReleaseSwapchainImage(eyes_[i].swapchain, &rel);
                frame_acquired_[i] = false;
            }
            if (focus_frame_acquired_[i]) {
                XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
                xrReleaseSwapchainImage(focus_eyes_[i].swapchain, &rel);
                focus_frame_acquired_[i] = false;
            } else {
                all_focus_acquired = false;
            }
            if (i < 2) {
                if (sw_frame_acquired_[i]) {
                    XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
                    xrReleaseSwapchainImage(sw_mv_swapchain_[i], &rel);
                    xrReleaseSwapchainImage(sw_depth_swapchain_[i], &rel);
                    sw_frame_acquired_[i] = false;
                } else {
                    all_sw_acquired = false;
                }
            }
        }
        if (hud_quad_frame_acquired_) {
            XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
            xrReleaseSwapchainImage(hud_quad_.swapchain, &rel);
            hud_quad_frame_acquired_ = false;
            if (rendered) hud_quad_has_image_ = true;
        }
        if (lobby_quad_frame_acquired_) {
            XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
            xrReleaseSwapchainImage(lobby_quad_.swapchain, &rel);
            lobby_quad_frame_acquired_ = false;
            if (rendered) lobby_quad_has_image_ = true;
        }
        for (uint32_t ri = 0; ri < 2u; ++ri) {
            if (lobby_reticle_frame_acquired_[ri]) {
                XrSwapchainImageReleaseInfo rel{XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO};
                xrReleaseSwapchainImage(lobby_reticle_quad_[ri].swapchain, &rel);
                lobby_reticle_frame_acquired_[ri] = false;
                if (rendered) lobby_reticle_has_image_[ri] = true;
            }
        }
    }
    acquired_count_ = 0;

    bool submit_focus_layer = false;
    if (rendered) {
        for (uint32_t i = 0; i < eye_count_; i++) {
            XrEye& eye = eyes_[i];
            sub_images_[i].swapchain = eye.swapchain;
            const uint32_t eye_rw = (eye_layer_rect_w_[i] >= 2 && eye_layer_rect_w_[i] <= eye.width)
                ? eye_layer_rect_w_[i] : eye.width;
            const uint32_t eye_rh = (eye_layer_rect_h_[i] >= 2 && eye_layer_rect_h_[i] <= eye.height)
                ? eye_layer_rect_h_[i] : eye.height;
            sub_images_[i].imageRect = {{0, 0}, {(int32_t)eye_rw, (int32_t)eye_rh}};
            sub_images_[i].imageArrayIndex = 0;

            proj_views_[i].type = XR_TYPE_COMPOSITION_LAYER_PROJECTION_VIEW;
            proj_views_[i].next = nullptr;
            // The pose the image was RENDERED for, when the caller knows it. Submitting the
            // live pose instead applies the head's motion twice -- once baked into the image
            // by SteamVR, once by the layer -- which pushes the eyes apart. The runtime
            // reprojects from this pose to the display time on its own.
            proj_views_[i].pose = have_periph_layer_pose_
                ? periph_layer_pose_[i]
                : (have_layer_pose_ ? layer_pose_[i] : views_[i].pose);
            proj_views_[i].fov = have_periph_layer_pose_
                ? periph_layer_fov_[i]
                : (have_layer_pose_ ? layer_fov_[i] : views_[i].fov);
            proj_views_[i].subImage = sub_images_[i];
            layer_views++;
        }
        layer_.space = reference_space_;
        layer_.viewCount = layer_views;
        layer_.views = proj_views_;
        const uint64_t active_layer_flags = layer_flags_.load(std::memory_order_relaxed);
        if (has_layer_settings_ && active_layer_flags != 0) {
            layer_settings_.type = XR_TYPE_COMPOSITION_LAYER_SETTINGS_FB;
            layer_settings_.next = nullptr;
            layer_settings_.layerFlags = active_layer_flags;
            layer_.next = &layer_settings_;
        } else {
            layer_.next = nullptr;
        }

        if (focus_layer_active_ && all_focus_acquired && supports_focus_layer()) {
            bool valid_sub_fov = true;
            for (uint32_t i = 0; i < eye_count_; i++) {
                const uint32_t rw = std::min(focus_rect_w_[i], focus_eyes_[i].width);
                const uint32_t rh = std::min(focus_rect_h_[i], focus_eyes_[i].height);
                const float* fr = focus_uv_[i];
                if (rw < 2 || rh < 2 || fr[2] <= 0.01f || fr[3] <= 0.01f) {
                    valid_sub_fov = false;
                    break;
                }
                const XrFovf& base = proj_views_[i].fov;
                const float tl = std::tan(base.angleLeft);
                const float tr = std::tan(base.angleRight);
                const float tu = std::tan(base.angleUp);
                const float td = std::tan(base.angleDown);
                const float fl = std::atan(tl + fr[0] * (tr - tl));
                const float fr_ang = std::atan(tl + (fr[0] + fr[2]) * (tr - tl));
                const float fu = std::atan(tu - fr[1] * (tu - td));
                const float fd = std::atan(tu - (fr[1] + fr[3]) * (tu - td));
                if (!(fr_ang > fl && fu > fd)) {
                    valid_sub_fov = false;
                    break;
                }
                focus_sub_images_[i].swapchain = focus_eyes_[i].swapchain;
                focus_sub_images_[i].imageRect = {{0, 0}, {(int32_t)rw, (int32_t)rh}};
                focus_sub_images_[i].imageArrayIndex = 0;

                focus_proj_views_[i].type = XR_TYPE_COMPOSITION_LAYER_PROJECTION_VIEW;
                focus_proj_views_[i].next = nullptr;
                focus_proj_views_[i].pose = have_layer_pose_ ? layer_pose_[i] : views_[i].pose;
                focus_proj_views_[i].fov = {fl, fr_ang, fu, fd};
                focus_proj_views_[i].subImage = focus_sub_images_[i];
            }
            if (valid_sub_fov) {
                layer_focus_.type = XR_TYPE_COMPOSITION_LAYER_PROJECTION;
                // Use unpremultiplied alpha (unattenuated RGB in yuv2rgb.frag / ahb_direct.frag)
                // so per-layer OS contrast curves transform full-strength RGB before alpha blending
                // instead of distorting premultiplied feather/corner pixels into a visible rectangle.
                layer_focus_.layerFlags = XR_COMPOSITION_LAYER_BLEND_TEXTURE_SOURCE_ALPHA_BIT |
                                          XR_COMPOSITION_LAYER_UNPREMULTIPLIED_ALPHA_BIT;
                layer_focus_.space = reference_space_;
                layer_focus_.viewCount = layer_views;
                layer_focus_.views = focus_proj_views_;
                if (has_layer_settings_ && active_layer_flags != 0) {
                    layer_focus_settings_.type = XR_TYPE_COMPOSITION_LAYER_SETTINGS_FB;
                    layer_focus_settings_.next = nullptr;
                    layer_focus_settings_.layerFlags = active_layer_flags;
                    layer_focus_.next = &layer_focus_settings_;

                    // Strip BOTH supersampling and sharpening from Layer 0 (periphery):
                    // supersampling already-upsampled 1546x1536 peripheral content across 27 Mpx
                    // adds no recoverable detail and collapses 90 Hz Adreno throughput; keep
                    // QUALITY_SUPER_SAMPLING + QUALITY_SHARPENING exclusively on Layer 1 (focus).
                    const uint64_t periph_flags = active_layer_flags &
                        ~(uint64_t(XR_COMPOSITION_LAYER_SETTINGS_QUALITY_SUPER_SAMPLING_BIT_FB) |
                          uint64_t(XR_COMPOSITION_LAYER_SETTINGS_NORMAL_SUPER_SAMPLING_BIT_FB) |
                          uint64_t(XR_COMPOSITION_LAYER_SETTINGS_QUALITY_SHARPENING_BIT_FB) |
                          uint64_t(XR_COMPOSITION_LAYER_SETTINGS_NORMAL_SHARPENING_BIT_FB));
                    if (periph_flags != 0) {
                        layer_settings_.layerFlags = periph_flags;
                        layer_.next = &layer_settings_;
                    } else {
                        layer_.next = nullptr;
                    }
                } else {
                    layer_focus_.next = nullptr;
                }
                submit_focus_layer = true;
            }
        }
    }
    focus_layer_active_ = false;
    eye_layer_rect_w_[0] = eye_layer_rect_w_[1] = 0;
    eye_layer_rect_h_[0] = eye_layer_rect_h_[1] = 0;

    XrCompositionLayerSpaceWarpInfoFB sw_info[2]{};
    if (rendered && reproj_runtime_active_ && all_sw_acquired && IsSpaceWarpSupported() &&
        sw_mv_swapchain_[0] != XR_NULL_HANDLE && sw_depth_swapchain_[0] != XR_NULL_HANDLE) {
        const uint32_t sw_eyes = std::min<uint32_t>(layer_.viewCount, 2u);
        for (uint32_t i = 0; i < sw_eyes; ++i) {
            sw_info[i].type = XR_TYPE_COMPOSITION_LAYER_SPACE_WARP_INFO_FB;
            sw_info[i].next = proj_views_[i].next;
            sw_info[i].layerFlags = 0;
            sw_info[i].motionVectorSubImage.swapchain = sw_mv_swapchain_[i];
            sw_info[i].motionVectorSubImage.imageRect = {{0, 0}, {(int32_t)sw_mv_width_, (int32_t)sw_mv_height_}};
            sw_info[i].motionVectorSubImage.imageArrayIndex = 0;
            sw_info[i].appSpaceDeltaPose = reproj_app_space_delta_pose_;
            sw_info[i].depthSubImage.swapchain = sw_depth_swapchain_[i];
            sw_info[i].depthSubImage.imageRect = {{0, 0}, {(int32_t)sw_mv_width_, (int32_t)sw_mv_height_}};
            sw_info[i].depthSubImage.imageArrayIndex = 0;
            sw_info[i].minDepth = 0.0f;
            sw_info[i].maxDepth = 1.0f;
            sw_info[i].nearZ = 0.1f;
            sw_info[i].farZ = 100.0f;
            proj_views_[i].next = &sw_info[i];
        }
    }

    bool submit_lobby_layer = false;
    uint32_t submit_reticle_count = 0;
    if (rendered && lobby_layer_active_ && lobby_quad_has_image_ && supports_lobby_quad()) {
        layer_lobby_.type = XR_TYPE_COMPOSITION_LAYER_QUAD;
        if (has_layer_settings_ && lobby_layer_settings_supported_) {
            layer_lobby_settings_.type = XR_TYPE_COMPOSITION_LAYER_SETTINGS_FB;
            layer_lobby_settings_.next = nullptr;
            layer_lobby_settings_.layerFlags = XR_COMPOSITION_LAYER_SETTINGS_QUALITY_SUPER_SAMPLING_BIT_FB;
            layer_lobby_.next = &layer_lobby_settings_;
        } else {
            layer_lobby_.next = nullptr;
        }
        // Strip compositor supersampling/sharpening from Layer 0 (vortex backdrop) while the
        // native lobby quad layer is active to cut Quest 3 compositor load and prevent backdrop sparkles.
        if (!submit_focus_layer && layer_.next == &layer_settings_) {
            layer_.next = nullptr;
        }
        // Android ARGB_8888 Canvas and LinuxLobbyUi emit premultiplied alpha matching OpenXR's default.
        layer_lobby_.layerFlags = XR_COMPOSITION_LAYER_BLEND_TEXTURE_SOURCE_ALPHA_BIT;
        layer_lobby_.space = reference_space_;
        layer_lobby_.eyeVisibility = XR_EYE_VISIBILITY_BOTH;
        layer_lobby_.subImage.swapchain = lobby_quad_.swapchain;
        layer_lobby_.subImage.imageRect = {{0, 0}, {(int32_t)lobby_quad_.width, (int32_t)lobby_quad_.height}};
        layer_lobby_.subImage.imageArrayIndex = 0;
        layer_lobby_.pose = lobby_pose_;
        layer_lobby_.size = lobby_size_;
        submit_lobby_layer = true;

        if (supports_lobby_reticle()) {
            for (uint32_t ri = 0; ri < lobby_reticle_count_ && ri < 2u; ++ri) {
                const uint32_t sidx = lobby_reticle_style_[ri] & 1u;
                if (!lobby_reticle_has_image_[sidx]) continue;
                XrCompositionLayerQuad& rl = layer_lobby_reticle_[submit_reticle_count++];
                rl.type = XR_TYPE_COMPOSITION_LAYER_QUAD;
                rl.next = nullptr;
                rl.layerFlags = XR_COMPOSITION_LAYER_BLEND_TEXTURE_SOURCE_ALPHA_BIT;
                rl.space = reference_space_;
                rl.eyeVisibility = XR_EYE_VISIBILITY_BOTH;
                rl.subImage.swapchain = lobby_reticle_quad_[sidx].swapchain;
                rl.subImage.imageRect = {{0, 0},
                                         {(int32_t)lobby_reticle_quad_[sidx].width,
                                          (int32_t)lobby_reticle_quad_[sidx].height}};
                rl.subImage.imageArrayIndex = 0;
                rl.pose = lobby_reticle_pose_[ri];
                rl.size = lobby_reticle_size_[ri];
            }
        }
    }
    lobby_layer_active_ = false;
    lobby_reticle_count_ = 0;

    bool submit_hud_layer = false;
    if (rendered && hud_layer_active_ && hud_quad_has_image_ && supports_hud_layer()) {
        layer_hud_.type = XR_TYPE_COMPOSITION_LAYER_QUAD;
        layer_hud_.next = nullptr;
        layer_hud_.layerFlags = XR_COMPOSITION_LAYER_BLEND_TEXTURE_SOURCE_ALPHA_BIT |
                                XR_COMPOSITION_LAYER_UNPREMULTIPLIED_ALPHA_BIT;
        layer_hud_.space = view_space_;
        layer_hud_.eyeVisibility = XR_EYE_VISIBILITY_BOTH;
        layer_hud_.subImage.swapchain = hud_quad_.swapchain;
        layer_hud_.subImage.imageRect = {{0, 0}, {(int32_t)hud_quad_.width, (int32_t)hud_quad_.height}};
        layer_hud_.subImage.imageArrayIndex = 0;
        layer_hud_.pose.orientation = {0.0f, 0.0f, 0.0f, 1.0f};
        layer_hud_.pose.position = {0.0f, -0.685f, -2.5f};
        layer_hud_.size = {1.56f, 0.65f};
        submit_hud_layer = true;
    }
    hud_layer_active_ = false;

    const XrCompositionLayerBaseHeader* layers[6]{};
    auto build_layers = [&]() -> uint32_t {
        uint32_t n = 0;
        if (!rendered) return 0u;
        layers[n++] = reinterpret_cast<const XrCompositionLayerBaseHeader*>(&layer_);
        if (submit_focus_layer && n < max_layer_count_) {
            layers[n++] = reinterpret_cast<const XrCompositionLayerBaseHeader*>(&layer_focus_);
        } else {
            submit_focus_layer = false;
        }
        if (submit_lobby_layer && n < max_layer_count_) {
            layers[n++] = reinterpret_cast<const XrCompositionLayerBaseHeader*>(&layer_lobby_);
            uint32_t kept_reticles = 0;
            for (uint32_t ri = 0; ri < submit_reticle_count && n < max_layer_count_; ++ri) {
                layers[n++] = reinterpret_cast<const XrCompositionLayerBaseHeader*>(&layer_lobby_reticle_[ri]);
                kept_reticles++;
            }
            submit_reticle_count = kept_reticles;
        } else {
            submit_lobby_layer = false;
            submit_reticle_count = 0;
        }
        if (submit_hud_layer && n < max_layer_count_) {
            layers[n++] = reinterpret_cast<const XrCompositionLayerBaseHeader*>(&layer_hud_);
        } else {
            submit_hud_layer = false;
        }
        return n;
    };
    uint32_t layer_count = build_layers();
    XrFrameEndInfo end_info{XR_TYPE_FRAME_END_INFO};
    end_info.displayTime = frame_state_.predictedDisplayTime;
    end_info.environmentBlendMode = XR_ENVIRONMENT_BLEND_MODE_OPAQUE;
    end_info.layerCount = layer_count;
    end_info.layers = (layer_count > 0) ? layers : nullptr;
    XrResult r = XR_ERROR_RUNTIME_FAILURE;
    {
        auto qlk = LockQueue();
        r = xrEndFrame(session_, &end_info);
        if (r != XR_SUCCESS && submit_reticle_count > 0u) {
            CLOG("xrEndFrame with lobby reticle quad layers failed (%s); disabling reticle quad", XrResultString(r));
            lobby_reticle_supported_ = false;
            submit_reticle_count = 0;
            layer_count = build_layers();
            end_info.layerCount = layer_count;
            r = xrEndFrame(session_, &end_info);
        }
        if (r != XR_SUCCESS && submit_lobby_layer && layer_lobby_.next != nullptr) {
            CLOG("xrEndFrame with lobby quad layer settings failed (%s); retrying without layer settings", XrResultString(r));
            lobby_layer_settings_supported_ = false;
            layer_lobby_.next = nullptr;
            r = xrEndFrame(session_, &end_info);
        }
        if (r != XR_SUCCESS && submit_lobby_layer) {
            CLOG("xrEndFrame with lobby quad layer failed (%s); falling back to in-eye lobby panel", XrResultString(r));
            lobby_layer_supported_ = false;
            submit_lobby_layer = false;
            submit_reticle_count = 0;
            layer_count = build_layers();
            end_info.layerCount = layer_count;
            r = xrEndFrame(session_, &end_info);
        }
        if (r != XR_SUCCESS && submit_hud_layer) {
            CLOG("xrEndFrame with HUD quad layer failed (%s); falling back to in-eye HUD", XrResultString(r));
            hud_layer_supported_ = false;
            submit_hud_layer = false;
            layer_count = build_layers();
            end_info.layerCount = layer_count;
            r = xrEndFrame(session_, &end_info);
        }
        if (r != XR_SUCCESS && submit_focus_layer) {
            CLOG("xrEndFrame with 2 projection layers failed (%s); falling back to single-layer", XrResultString(r));
            focus_layer_supported_ = false;
            submit_focus_layer = false;
            layer_count = build_layers();
            end_info.layerCount = layer_count;
            r = xrEndFrame(session_, &end_info);
        }
    }
    for (uint32_t i = 0; i < 2; ++i) {
        proj_views_[i].next = nullptr;
    }
    frame_open_ = false;
        // Consumed: the next frame must supply its own rendered pose or fall back to the live
        // views. Leaving it set would submit a stale pose for a frame that has none.
        have_layer_pose_ = false;
        have_periph_layer_pose_ = false;
        if (r != XR_SUCCESS) {
            LOGE("xrEndFrame: %s", XrResultString(r));
            // Only the first failure is logged in detail; a throttled loop would repeat it.
            if (!logged_endframe_detail_) {
                logged_endframe_detail_ = true;
                CLOG("xrEndFrame FAILED %s (%d); layerCount=%u", XrResultString(r), (int)r,
                     end_info.layerCount);
                if (rendered) {
                    CLOG("  layer: space=%p viewCount=%u views=%p",
                         (void*)layer_.space, layer_.viewCount, (void*)layer_.views);
                    for (uint32_t i = 0; i < layer_views; i++) {
                        CLOG("  view[%u]: pose=(%.3f,%.3f,%.3f) fov=(%.3f,%.3f,%.3f,%.3f) swapchain=%p "
                             "rect=({%d,%d},{%d,%d}) array=%u",
                             i, proj_views_[i].pose.position.x, proj_views_[i].pose.position.y,
                             proj_views_[i].pose.position.z, proj_views_[i].fov.angleLeft,
                             proj_views_[i].fov.angleRight, proj_views_[i].fov.angleUp,
                             proj_views_[i].fov.angleDown, (void*)proj_views_[i].subImage.swapchain,
                             proj_views_[i].subImage.imageRect.offset.x,
                             proj_views_[i].subImage.imageRect.offset.y,
                             proj_views_[i].subImage.imageRect.extent.width,
                             proj_views_[i].subImage.imageRect.extent.height,
                             proj_views_[i].subImage.imageArrayIndex);
                    }
                }
            }
            return false;
        }
        if (rendered && submit_lobby_layer && !logged_lobby_layer_ok_) {
            logged_lobby_layer_ok_ = true;
            CLOG("xrEndFrame ok with native lobby quad layer (%ux%u, reticles=%u, total layers=%u)",
                 lobby_quad_.width, lobby_quad_.height, submit_reticle_count, end_info.layerCount);
        }
        if (rendered && submit_hud_layer && !logged_hud_layer_ok_) {
            logged_hud_layer_ok_ = true;
            CLOG("xrEndFrame ok with dedicated HUD quad layer (%ux%u, total layers=%u)",
                 hud_quad_.width, hud_quad_.height, end_info.layerCount);
        }
        if (rendered && submit_focus_layer && !logged_focus_layer_ok_) {
            logged_focus_layer_ok_ = true;
            CLOG("xrEndFrame ok with 2-layer foveated focus (%ux%u over %ux%u)",
                 focus_sub_images_[0].imageRect.extent.width,
                 focus_sub_images_[0].imageRect.extent.height,
                 eyes_[0].width, eyes_[0].height);
        } else if (rendered && !logged_endframe_ok_) {
            logged_endframe_ok_ = true;
            CLOG("xrEndFrame ok with 1 projection layer, %u views, displayTime=%lld",
                 layer_views, (long long)end_info.displayTime);
        }
    return true;
}

void XrSessionManager::RegisterWorkerThread(uint32_t tid) {
#ifdef __ANDROID__
    if (has_thread_settings_ && set_thread_fn_ && session_ != XR_NULL_HANDLE) {
        set_thread_fn_(session_, XR_ANDROID_THREAD_TYPE_APPLICATION_WORKER_KHR, tid);
        CLOG("XR_KHR_android_thread_settings: registered worker thread tid=%u", (unsigned)tid);
    }
#else
    (void)tid;
#endif
}

bool XrSessionManager::RegisterRealtimeThread(uint32_t tid) {
#ifdef __ANDROID__
    if (has_thread_settings_ && set_thread_fn_ && session_ != XR_NULL_HANDLE) {
        XrResult res = set_thread_fn_(session_, XR_ANDROID_THREAD_TYPE_RENDERER_WORKER_KHR, tid);
        if (res == XR_SUCCESS) {
            CLOG("XR_KHR_android_thread_settings: registered renderer-worker thread tid=%u", (unsigned)tid);
            return true;
        }
        CLOG("XR_KHR_android_thread_settings: renderer-worker thread tid=%u failed (%s)", (unsigned)tid, XrResultString(res));
    }
#else
    (void)tid;
#endif
    return false;
}

bool XrSessionManager::EnsureFocusSwapchainSize(uint32_t req_w, uint32_t req_h) {
    if (!focus_layer_supported_ || eye_count_ == 0 || session_ == XR_NULL_HANDLE || req_w < 2 || req_h < 2) {
        return false;
    }
    const uint32_t max_w = focus_max_width();
    const uint32_t max_h = focus_max_height();
    if (max_w < 2 || max_h < 2) {
        return false;
    }
    const uint32_t aligned_w = (req_w + 1u) & ~1u;
    const uint32_t aligned_h = (req_h + 1u) & ~1u;
    const uint32_t target_w = std::min(aligned_w, max_w);
    const uint32_t target_h = std::min(aligned_h, max_h);

    if (focus_eyes_[0].width >= target_w && focus_eyes_[0].height >= target_h) {
        return true;
    }

    if (device_ != VK_NULL_HANDLE) {
        auto q_lock = LockQueue();
        vkDeviceWaitIdle(device_);
    }

    for (uint32_t i = 0; i < eye_count_; i++) {
        if (focus_eyes_[i].swapchain != XR_NULL_HANDLE) {
            xrDestroySwapchain(focus_eyes_[i].swapchain);
            focus_eyes_[i].swapchain = XR_NULL_HANDLE;
        }
        focus_eyes_[i].images.clear();
        focus_eyes_[i].width = 0;
        focus_eyes_[i].height = 0;
        focus_frame_acquired_[i] = false;
    }

    bool all_ok = true;
    for (uint32_t i = 0; i < eye_count_; i++) {
        XrEye& fe = focus_eyes_[i];
        fe.width = target_w;
        fe.height = target_h;
        fe.format = swapchain_format_;

        XrSwapchainCreateInfo fsci{XR_TYPE_SWAPCHAIN_CREATE_INFO};
        fsci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT | XR_SWAPCHAIN_USAGE_SAMPLED_BIT;
        fsci.format = swapchain_format_;
        fsci.width = fe.width;
        fsci.height = fe.height;
        fsci.faceCount = 1;
        fsci.arraySize = 1;
        fsci.mipCount = 1;
        fsci.sampleCount = 1;
        XrResult fr = xrCreateSwapchain(session_, &fsci, &fe.swapchain);
        if (fr != XR_SUCCESS) {
            fsci.usageFlags = XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT;
            fr = xrCreateSwapchain(session_, &fsci, &fe.swapchain);
        }
        if (fr != XR_SUCCESS) {
            CLOG("focus swapchain(%u) resize to %ux%u failed (%s)", i, target_w, target_h, XrResultString(fr));
            all_ok = false;
            break;
        }
        uint32_t fcount = 0;
        xrEnumerateSwapchainImages(fe.swapchain, 0, &fcount, nullptr);
        fe.images.assign(fcount, {XR_TYPE_SWAPCHAIN_IMAGE_VULKAN_KHR});
        fr = xrEnumerateSwapchainImages(fe.swapchain, fcount, &fcount,
                                        reinterpret_cast<XrSwapchainImageBaseHeader*>(fe.images.data()));
        if (fr != XR_SUCCESS || fcount == 0) {
            CLOG("focus swapchain(%u) enumerate after resize failed (%s)", i, XrResultString(fr));
            all_ok = false;
            break;
        }
    }

    if (!all_ok) {
        for (uint32_t i = 0; i < eye_count_; i++) {
            if (focus_eyes_[i].swapchain != XR_NULL_HANDLE) {
                xrDestroySwapchain(focus_eyes_[i].swapchain);
                focus_eyes_[i].swapchain = XR_NULL_HANDLE;
            }
            focus_eyes_[i].images.clear();
            focus_eyes_[i].width = 0;
            focus_eyes_[i].height = 0;
            focus_frame_acquired_[i] = false;
        }
        focus_layer_supported_ = false;
        return false;
    }

    CLOG("Resized Layer-1 focus swapchains to %ux%u (runtime max %ux%u)",
         target_w, target_h, max_w, max_h);
    return true;
}

void XrSessionManager::Shutdown() {
    if (session_ != XR_NULL_HANDLE && running_) {
        xrRequestExitSession(session_);
        xrEndSession(session_);
    }
    if (foveation_profile_ != XR_NULL_HANDLE && destroy_foveation_profile_fb_) {
        destroy_foveation_profile_fb_(foveation_profile_);
        foveation_profile_ = XR_NULL_HANDLE;
    }
    for (uint32_t i = 0; i < eye_count_; i++) {
        if (eyes_[i].swapchain != XR_NULL_HANDLE) {
            xrDestroySwapchain(eyes_[i].swapchain);
            eyes_[i].swapchain = XR_NULL_HANDLE;
        }
        eyes_[i].images.clear();
        eyes_[i].foveation_images.clear();
        eyes_[i].width = eyes_[i].height = 0;
        eyes_[i].format = 0;
        if (focus_eyes_[i].swapchain != XR_NULL_HANDLE) {
            xrDestroySwapchain(focus_eyes_[i].swapchain);
            focus_eyes_[i].swapchain = XR_NULL_HANDLE;
        }
        focus_eyes_[i].images.clear();
        focus_eyes_[i].foveation_images.clear();
        focus_eyes_[i].width = focus_eyes_[i].height = 0;
        focus_eyes_[i].format = 0;
        focus_frame_acquired_[i] = false;
    }
    if (hud_quad_.swapchain != XR_NULL_HANDLE) {
        xrDestroySwapchain(hud_quad_.swapchain);
        hud_quad_.swapchain = XR_NULL_HANDLE;
    }
    hud_quad_.images.clear();
    hud_quad_.foveation_images.clear();
    hud_quad_.width = hud_quad_.height = 0;
    hud_quad_.format = 0;
    hud_layer_supported_ = false;
    hud_quad_frame_acquired_ = false;
    hud_quad_has_image_ = false;
    hud_layer_active_ = false;
    logged_hud_layer_ok_ = false;
    if (lobby_quad_.swapchain != XR_NULL_HANDLE) {
        xrDestroySwapchain(lobby_quad_.swapchain);
        lobby_quad_.swapchain = XR_NULL_HANDLE;
    }
    lobby_quad_.images.clear();
    lobby_quad_.foveation_images.clear();
    lobby_quad_.width = lobby_quad_.height = 0;
    lobby_quad_.format = 0;
    lobby_layer_supported_ = false;
    lobby_quad_has_transfer_dst_ = false;
    lobby_quad_frame_acquired_ = false;
    lobby_quad_has_image_ = false;
    lobby_layer_active_ = false;
    lobby_layer_settings_supported_ = true;
    logged_lobby_layer_ok_ = false;
    for (int ri = 0; ri < 2; ++ri) {
        if (lobby_reticle_quad_[ri].swapchain != XR_NULL_HANDLE) {
            xrDestroySwapchain(lobby_reticle_quad_[ri].swapchain);
            lobby_reticle_quad_[ri].swapchain = XR_NULL_HANDLE;
        }
        lobby_reticle_quad_[ri].images.clear();
        lobby_reticle_quad_[ri].foveation_images.clear();
        lobby_reticle_quad_[ri].width = lobby_reticle_quad_[ri].height = 0;
        lobby_reticle_quad_[ri].format = 0;
        lobby_reticle_frame_acquired_[ri] = false;
        lobby_reticle_has_image_[ri] = false;
    }
    lobby_reticle_supported_ = false;
    lobby_reticle_count_ = 0;
    for (int i = 0; i < 2; ++i) {
        for (VkImageView v : sw_mv_views_[i]) {
            if (v != VK_NULL_HANDLE && device_ != VK_NULL_HANDLE) vkDestroyImageView(device_, v, nullptr);
        }
        sw_mv_views_[i].clear();
        sw_mv_images_[i].clear();
        sw_depth_images_[i].clear();
        sw_frame_acquired_[i] = false;
        if (sw_mv_swapchain_[i] != XR_NULL_HANDLE) {
            xrDestroySwapchain(sw_mv_swapchain_[i]);
            sw_mv_swapchain_[i] = XR_NULL_HANDLE;
        }
        if (sw_depth_swapchain_[i] != XR_NULL_HANDLE) {
            xrDestroySwapchain(sw_depth_swapchain_[i]);
            sw_depth_swapchain_[i] = XR_NULL_HANDLE;
        }
    }
    reproj_runtime_active_ = false;
    focus_layer_supported_ = false;
    focus_layer_active_ = false;
    eye_layer_rect_w_[0] = eye_layer_rect_w_[1] = 0;
    eye_layer_rect_h_[0] = eye_layer_rect_h_[1] = 0;
    logged_focus_layer_ok_ = false;
    has_foveation_fdm_ = false;
    has_vk_fdm_ = false;
    session_focused_ = false;
    pending_refresh_hz_ = 0.0f;
    queried_auto_refresh_rate_ = false;
    {
        std::lock_guard<std::mutex> lk(supported_refresh_rates_mu_);
        supported_refresh_rates_raw_.clear();
        supported_refresh_rates_.clear();
        refresh_rates_enumerated_ = false;
    }
    refresh_enum_attempts_ = 0;
    has_stable_fov_[0] = false;
    has_stable_fov_[1] = false;
    refresh_attempts_ = 0;
    vk_device_extensions_.clear();
    eye_count_ = 0;
    if (cmd_pool_ != VK_NULL_HANDLE && device_ != VK_NULL_HANDLE) { vkDestroyCommandPool(device_, cmd_pool_, nullptr); cmd_pool_ = VK_NULL_HANDLE; }
    cmd_ = VK_NULL_HANDLE;
    face_eye_ = FaceEyeSample{};
    trackers_.Shutdown();
    input_.Shutdown();
    if (view_space_ != XR_NULL_HANDLE) { xrDestroySpace(view_space_); view_space_ = XR_NULL_HANDLE; }
    if (reference_space_ != XR_NULL_HANDLE) { xrDestroySpace(reference_space_); reference_space_ = XR_NULL_HANDLE; }
    if (session_ != XR_NULL_HANDLE) { xrDestroySession(session_); session_ = XR_NULL_HANDLE; }
    // The Vulkan device/instance were created through OpenXR (vulkan_enable2); destroy
    // them after the session is gone. The codec device must already be destroyed.
    if (device_ != VK_NULL_HANDLE) { vkDestroyDevice(device_, nullptr); device_ = VK_NULL_HANDLE; }
    if (vk_instance_ != VK_NULL_HANDLE) { vkDestroyInstance(vk_instance_, nullptr); vk_instance_ = VK_NULL_HANDLE; }
    if (instance_ != XR_NULL_HANDLE) { xrDestroyInstance(instance_); instance_ = XR_NULL_HANDLE; }
    physical_ = VK_NULL_HANDLE;
    queue_ = VK_NULL_HANDLE;
    system_id_ = XR_NULL_SYSTEM_ID;
#ifdef __ANDROID__
    set_thread_fn_ = nullptr;
#endif
    frame_open_ = false;
    session_ready_ = false;
    running_ = false;
    have_pose = false;
    have_gaze = false;
    have_velocity = false;
    eyes_positioned = false;
    have_layer_pose_ = false;
    space_generation_ = 0;
    floor_calibrated_ = false;
    floor_recenter_pending_ = false;
    last_floor_space_gen_ = 0;
    last_floor_raw_y_ = 0.0f;
    have_last_floor_raw_y_ = false;
    last_stage_y_ = 0.0f;
    have_last_stage_y_ = false;
    logged_stage_diag_ = false;
    logged_not_running_ = false;
    logged_first_render_ = false;
    logged_pump_fail_ = false;
    logged_endframe_ok_ = false;
    perf_state_ = {};
    applied_perf_tier_ = PerfTier::LobbyLow;
    perf_tier_applied_ = false;
}

} // namespace pyrolinkvr