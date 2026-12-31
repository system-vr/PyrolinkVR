// PyrolinkVR OpenXR Implicit API Layer (Windows & Linux).
// Exposes streamed headset eye gaze, social per-eye tracking, and 70-blendshape face tracking
// to PCVR OpenXR applications (games, VRCFaceTracking OpenXR/Meta/HTC modules,
// Dynamic Foveated Rendering / Quad-Views-Foveated) by reading Local\PyrolinkVR.FaceEye
// (POSIX /PyrolinkVR.FaceEye on Linux).
#include "vr_platform.h"

#include <openxr/openxr.h>
#include <openxr/openxr_loader_negotiation.h>

#include "face_eye_channel.h"
#include "frame_channel.h"
#include "hand_tracking_channel.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <fstream>
#include <memory>
#include <mutex>
#include <sstream>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace {

using namespace pyrolinkvr;

void WriteXrLog(const std::string& line);

struct ShmReader {
    pyrolinkvr::bridge::SharedMemoryRegion mapping;
    const FaceEyeSharedMemory* view = nullptr;
    uint64_t last_open_attempt_ms = 0;
    uint64_t last_driver_probe_ms = 0;
    bool last_driver_active = false;
    bool logged_shm_connected = false;

    ~ShmReader() { Close(); }

    void Close() {
        mapping.close();
        view = nullptr;
    }

    // Lightweight throttled probe (250 ms) that checks whether PyrolinkVR's SteamVR driver
    // frame channel is currently active without holding a mapping handle open.
    bool IsPyrolinkDriverActive(bool force_probe = false) {
        const uint64_t now_ms = pyrolinkvr::bridge::now_us() / 1000ULL;
        if (!force_probe && last_driver_probe_ms != 0 && (now_ms - last_driver_probe_ms) < 250ULL) {
            return last_driver_active;
        }
        last_driver_probe_ms = now_ms;
        pyrolinkvr::bridge::SharedMemoryRegion probe;
        if (!probe.open_read_only(kFrameChannelName, sizeof(uint32_t) * 2)) {
            last_driver_active = false;
            return false;
        }
        const auto* hdr = reinterpret_cast<const uint32_t*>(probe.data());
        last_driver_active = (hdr != nullptr && hdr[0] == kFrameChannelMagic);
        probe.close();
        return last_driver_active;
    }

    bool ReadFresh(FaceEyeWirePacket& out, bool force_open = false) {
        const uint64_t now_ms = pyrolinkvr::bridge::now_us() / 1000ULL;
        if (!view) {
            if (!force_open && last_open_attempt_ms != 0 && (now_ms - last_open_attempt_ms) < 250ULL) return false;
            last_open_attempt_ms = now_ms;
            if (!mapping.open_read_only(kFaceEyeChannelName, kFaceEyeShmSize)) return false;
            view = reinterpret_cast<const FaceEyeSharedMemory*>(mapping.data());
            if (!view) { Close(); return false; }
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

        for (int tries = 0; tries < 4; tries++) {
            const uint64_t s1 = view->sequence;
            pyrolinkvr::bridge::memory_barrier();
            if (s1 == 0 || (s1 & 1u) != 0) continue;

            const int64_t ts = view->timestamp_qpc;
            FaceEyeWirePacket pkt = view->packet;
            pyrolinkvr::bridge::memory_barrier();
            const uint64_t s2 = view->sequence;
            if (s1 != s2) continue;

            if (pkt.magic != kFaceEyeMagic || pkt.version != kFaceEyeVersion || pkt.pose_id == 0)
                return false;

            // Consider stale after 1.0 s without updates from headset/streamer; release the
            // stale mapping after 2.0 s so recreated channels are picked up and idle
            // background apps never pin an orphaned section.
            double age_sec = 0.0;
#ifdef _WIN32
            if (freq.QuadPart > 0 && now_qpc.QuadPart > ts) {
                age_sec = double(now_qpc.QuadPart - ts) / double(freq.QuadPart);
            }
#else
            if (now_mono_ns > ts) {
                age_sec = double(now_mono_ns - ts) / 1000000000.0;
            }
#endif
            if (age_sec > 1.0) {
                if (age_sec > 2.0) {
                    Close();
                    last_open_attempt_ms = now_ms;
                }
                return false;
            }
            if (!logged_shm_connected) {
                logged_shm_connected = true;
                char msg[160];
                std::snprintf(msg, sizeof(msg),
                              "face_eye shm: connected (flags=0x%x pose=%llu)",
                              unsigned(pkt.flags), static_cast<unsigned long long>(pkt.pose_id));
                WriteXrLog(msg);
            }
            out = pkt;
            return true;
        }
        return false;
    }
};

struct HandShmReader {
    pyrolinkvr::bridge::SharedMemoryRegion mapping;
    const HandTrackingSharedMemory* view = nullptr;
    uint64_t last_open_attempt_ms = 0;

    ~HandShmReader() { Close(); }

    void Close() {
        mapping.close();
        view = nullptr;
    }

    bool EnsureOpen() {
        if (view) return true;
        const uint64_t now_ms = pyrolinkvr::bridge::now_us() / 1000ULL;
        if (now_ms - last_open_attempt_ms < 250) return false;
        last_open_attempt_ms = now_ms;
        if (!mapping.open_read_only(kHandTrackingChannelName, kHandTrackingShmSize)) return false;
        view = reinterpret_cast<const HandTrackingSharedMemory*>(mapping.data());
        if (!view) { Close(); return false; }
        return true;
    }

    bool IsEnabled() {
        if (!EnsureOpen()) return false;
        pyrolinkvr::bridge::memory_barrier();
        return view->enabled != 0;
    }

    bool ReadFresh(HandTrackingPacket& out, uint32_t& out_enabled) {
        out_enabled = 0;
        if (!EnsureOpen()) return false;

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
            const uint64_t s1 = view->sequence;
            pyrolinkvr::bridge::memory_barrier();
            if (s1 == 0 || (s1 & 1u) != 0) continue;

            const int64_t ts = view->timestamp_qpc;
            const uint32_t en = view->enabled;
            HandTrackingPacket pkt = view->packet;
            pyrolinkvr::bridge::memory_barrier();
            const uint64_t s2 = view->sequence;
            if (s1 != s2) continue;

            out_enabled = en;
            if (en == 0 || pkt.magic != kHandTrackingMagic || pkt.version != kHandTrackingVersion || ts == 0)
                return false;

            // Consider hand-tracking packet stale after 250 ms without updates.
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
            out = pkt;
            return true;
        }
        return false;
    }
};

struct LayerInstance {
    XrInstance handle = XR_NULL_HANDLE;
    PFN_xrGetInstanceProcAddr next_gipa = nullptr;
    PFN_xrDestroyInstance next_destroy_instance = nullptr;
    PFN_xrGetSystemProperties next_get_system_properties = nullptr;
    PFN_xrCreateSession next_create_session = nullptr;
    PFN_xrDestroySession next_destroy_session = nullptr;
    PFN_xrCreateAction next_create_action = nullptr;
    PFN_xrDestroyAction next_destroy_action = nullptr;
    PFN_xrSuggestInteractionProfileBindings next_suggest_bindings = nullptr;
    PFN_xrGetCurrentInteractionProfile next_get_current_interaction_profile = nullptr;
    PFN_xrCreateActionSpace next_create_action_space = nullptr;
    PFN_xrDestroySpace next_destroy_space = nullptr;
    PFN_xrGetActionStatePose next_get_action_state_pose = nullptr;
    PFN_xrLocateSpace next_locate_space = nullptr;
    PFN_xrCreateReferenceSpace next_create_reference_space = nullptr;
    PFN_xrLocateViews next_locate_views = nullptr;
    PFN_xrEndFrame next_end_frame = nullptr;
    PFN_xrStringToPath next_string_to_path = nullptr;
    PFN_xrPathToString next_path_to_string = nullptr;
    PFN_xrCreateEyeTrackerFB next_create_eye_tracker_fb = nullptr;
    PFN_xrDestroyEyeTrackerFB next_destroy_eye_tracker_fb = nullptr;
    PFN_xrGetEyeGazesFB next_get_eye_gazes_fb = nullptr;
    PFN_xrCreateFaceTracker2FB next_create_face_tracker2_fb = nullptr;
    PFN_xrDestroyFaceTracker2FB next_destroy_face_tracker2_fb = nullptr;
    PFN_xrGetFaceExpressionWeights2FB next_get_face_weights2_fb = nullptr;
    PFN_xrCreateFaceTrackerFB next_create_face_tracker1_fb = nullptr;
    PFN_xrDestroyFaceTrackerFB next_destroy_face_tracker1_fb = nullptr;
    PFN_xrGetFaceExpressionWeightsFB next_get_face_weights1_fb = nullptr;
    PFN_xrCreateFacialTrackerHTC next_create_facial_tracker_htc = nullptr;
    PFN_xrDestroyFacialTrackerHTC next_destroy_facial_tracker_htc = nullptr;
    PFN_xrGetFacialExpressionsHTC next_get_facial_expressions_htc = nullptr;
    PFN_xrCreateHandTrackerEXT next_create_hand_tracker = nullptr;
    PFN_xrDestroyHandTrackerEXT next_destroy_hand_tracker = nullptr;
    PFN_xrLocateHandJointsEXT next_locate_hand_joints = nullptr;

    bool app_ext_eye_gaze = false;
    bool app_ext_fb_eye_social = false;
    bool app_ext_fb_face2 = false;
    bool app_ext_fb_face1 = false;
    bool app_ext_htc_facial = false;
    bool app_ext_hand_tracking = false;

    bool rt_ext_eye_gaze = false;
    bool rt_ext_fb_eye_social = false;
    bool rt_ext_fb_face2 = false;
    bool rt_ext_fb_face1 = false;
    bool rt_ext_htc_facial = false;
    bool rt_ext_hand_tracking = false;
};

struct LayerSession {
    LayerInstance* inst = nullptr;
    XrSession handle = XR_NULL_HANDLE;
    XrSpace view_space = XR_NULL_HANDLE;
    XrSpace stage_space = XR_NULL_HANDLE;
};

struct ActionSpaceInfo {
    XrSession session = XR_NULL_HANDLE;
    XrAction action = XR_NULL_HANDLE;
    bool synthetic = false;
    XrPosef pose_in_action_space{{0.0f, 0.0f, 0.0f, 1.0f}, {0.0f, 0.0f, 0.0f}};
};

struct RefSpaceInfo {
    XrSession session = XR_NULL_HANDLE;
    XrReferenceSpaceType type = XR_REFERENCE_SPACE_TYPE_LOCAL;
    XrPosef pose{{0.0f, 0.0f, 0.0f, 1.0f}, {0.0f, 0.0f, 0.0f}};
};

struct HandTrackerInfo {
    LayerSession* session = nullptr;
    XrHandEXT hand = XR_HAND_LEFT_EXT;
};

std::mutex g_lock;
ShmReader g_shm;
HandShmReader g_hand_shm;
std::unordered_map<XrInstance, std::unique_ptr<LayerInstance>> g_instances;
std::unordered_map<XrSession, std::unique_ptr<LayerSession>> g_sessions;
std::unordered_set<XrAction> g_gaze_actions;
std::unordered_map<XrSpace, ActionSpaceInfo> g_action_spaces;
std::unordered_map<XrSpace, RefSpaceInfo> g_ref_spaces;
std::unordered_map<XrEyeTrackerFB, LayerSession*> g_eye_trackers;
std::unordered_map<XrFaceTracker2FB, LayerSession*> g_face2_trackers;
std::unordered_map<XrFaceTrackerFB, LayerSession*> g_face1_trackers;
std::unordered_map<XrFacialTrackerHTC, std::pair<LayerSession*, XrFacialTrackingTypeHTC>> g_htc_trackers;
std::unordered_map<XrHandTrackerEXT, HandTrackerInfo> g_hand_trackers;
std::atomic<uint64_t> g_synth_handle_counter{0x504C0001ULL};

template <typename H>
H AllocSyntheticHandle() {
    return reinterpret_cast<H>(static_cast<uintptr_t>(g_synth_handle_counter.fetch_add(1)));
}

XrQuaternionf NormalizeQuat(const float q[4]) {
    if (!q) return {0.0f, 0.0f, 0.0f, 1.0f};
    const float x = q[0], y = q[1], z = q[2], w = q[3];
    if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z) || !std::isfinite(w)) {
        return {0.0f, 0.0f, 0.0f, 1.0f};
    }
    const float n = std::sqrt(x * x + y * y + z * z + w * w);
    if (n <= 1e-5f) return {0.0f, 0.0f, 0.0f, 1.0f};
    return {x / n, y / n, z / n, w / n};
}

XrPosef InvPose(const XrPosef& p) {
    const XrQuaternionf inv_q{-p.orientation.x, -p.orientation.y, -p.orientation.z, p.orientation.w};
    const float qx = inv_q.x, qy = inv_q.y, qz = inv_q.z, qw = inv_q.w;
    const float vx = -p.position.x, vy = -p.position.y, vz = -p.position.z;
    const float tx = 2.0f * (qy * vz - qz * vy);
    const float ty = 2.0f * (qz * vx - qx * vz);
    const float tz = 2.0f * (qx * vy - qy * vx);
    return {
        inv_q,
        {
            vx + qw * tx + (qy * tz - qz * ty),
            vy + qw * ty + (qz * tx - qx * tz),
            vz + qw * tz + (qx * ty - qy * tx),
        },
    };
}

XrPosef MulPose(const XrPosef& a, const XrPosef& b) {
    const XrQuaternionf& qa = a.orientation;
    const XrQuaternionf& qb = b.orientation;
    XrPosef out{};
    out.orientation = {
        qa.w * qb.x + qa.x * qb.w + qa.y * qb.z - qa.z * qb.y,
        qa.w * qb.y - qa.x * qb.z + qa.y * qb.w + qa.z * qb.x,
        qa.w * qb.z + qa.x * qb.y - qa.y * qb.x + qa.z * qb.w,
        qa.w * qb.w - qa.x * qb.x - qa.y * qb.y - qa.z * qb.z,
    };
    const float qx = qa.x, qy = qa.y, qz = qa.z, qw = qa.w;
    const float vx = b.position.x, vy = b.position.y, vz = b.position.z;
    const float tx = 2.0f * (qy * vz - qz * vy);
    const float ty = 2.0f * (qz * vx - qx * vz);
    const float tz = 2.0f * (qx * vy - qy * vx);
    out.position = {
        a.position.x + vx + qw * tx + (qy * tz - qz * ty),
        a.position.y + vy + qw * ty + (qz * tx - qx * tz),
        a.position.z + vz + qw * tz + (qx * ty - qy * tx),
    };
    return out;
}

bool TryReadSnapshotLocked(FaceEyeWirePacket& out, bool force_open = false) {
    return g_shm.ReadFresh(out, force_open);
}

bool HasFreshFaceEyeLocked(uint16_t required_mask = 0, bool force_open = false) {
    FaceEyeWirePacket pkt{};
    if (!g_shm.ReadFresh(pkt, force_open)) return false;
    return required_mask == 0 || ((pkt.flags & required_mask) != 0);
}

// True when PyrolinkVR should handle an extension locally rather than passing through.
// - When the downstream runtime lacks the extension (e.g. SteamVR for FB/HTC), PyrolinkVR always handles it.
// - When the downstream runtime natively implements it (e.g. VDXR / Meta Link), PyrolinkVR only
//   intercepts if fresh PyrolinkVR face/eye data is actively streaming right now.
bool ShouldPyrolinkHandleExtensionLocked(bool runtime_supports_ext, uint16_t required_mask = 0, bool force_open = false) {
    if (!runtime_supports_ext) return true;
    return HasFreshFaceEyeLocked(required_mask, force_open);
}

std::string GetPathStr(LayerInstance* inst, XrPath path) {
    if (!inst || !inst->next_path_to_string || path == XR_NULL_PATH) return {};
    uint32_t out_len = 0;
    if (inst->next_path_to_string(inst->handle, path, 0, &out_len, nullptr) != XR_SUCCESS || out_len == 0) return {};
    std::string buf(out_len, '\0');
    if (inst->next_path_to_string(inst->handle, path, out_len, &out_len, buf.data()) != XR_SUCCESS) return {};
    if (!buf.empty() && buf.back() == '\0') buf.pop_back();
    return buf;
}

// --- Hook implementations ---

// Caller must hold g_lock. Removes all child spaces/trackers belonging to a LayerSession.
void CleanupSessionChildrenLocked(XrSession session, const LayerSession* ls) {
    for (auto sit = g_action_spaces.begin(); sit != g_action_spaces.end();) {
        if (sit->second.session == session) sit = g_action_spaces.erase(sit);
        else ++sit;
    }
    for (auto rit = g_ref_spaces.begin(); rit != g_ref_spaces.end();) {
        if (rit->second.session == session) rit = g_ref_spaces.erase(rit);
        else ++rit;
    }
    for (auto et = g_eye_trackers.begin(); et != g_eye_trackers.end();) {
        if (et->second == ls) et = g_eye_trackers.erase(et);
        else ++et;
    }
    for (auto ht = g_hand_trackers.begin(); ht != g_hand_trackers.end();) {
        if (ht->second.session == ls) ht = g_hand_trackers.erase(ht);
        else ++ht;
    }
    for (auto ft = g_face2_trackers.begin(); ft != g_face2_trackers.end();) {
        if (ft->second == ls) ft = g_face2_trackers.erase(ft);
        else ++ft;
    }
    for (auto ft = g_face1_trackers.begin(); ft != g_face1_trackers.end();) {
        if (ft->second == ls) ft = g_face1_trackers.erase(ft);
        else ++ft;
    }
    for (auto ht = g_htc_trackers.begin(); ht != g_htc_trackers.end();) {
        if (ht->second.first == ls) ht = g_htc_trackers.erase(ht);
        else ++ht;
    }
}

XrResult XRAPI_CALL Hook_xrDestroyInstance(XrInstance instance) {
    PFN_xrDestroyInstance next_fn = nullptr;
    PFN_xrDestroySpace destroy_space_fn = nullptr;
    std::vector<XrSpace> orphan_view_spaces;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_instances.find(instance);
        if (it != g_instances.end()) {
            next_fn = it->second->next_destroy_instance;
            destroy_space_fn = it->second->next_destroy_space;
            for (auto sit = g_sessions.begin(); sit != g_sessions.end();) {
                if (sit->second->inst == it->second.get()) {
                    if (sit->second->view_space != XR_NULL_HANDLE) {
                        orphan_view_spaces.push_back(sit->second->view_space);
                    }
                    if (sit->second->stage_space != XR_NULL_HANDLE) {
                        orphan_view_spaces.push_back(sit->second->stage_space);
                    }
                    CleanupSessionChildrenLocked(sit->first, sit->second.get());
                    sit = g_sessions.erase(sit);
                } else {
                    ++sit;
                }
            }
            g_instances.erase(it);
        }
    }
    if (destroy_space_fn) {
        for (XrSpace sp : orphan_view_spaces) destroy_space_fn(sp);
    }
    return next_fn ? next_fn(instance) : XR_ERROR_HANDLE_INVALID;
}

XrResult XRAPI_CALL Hook_xrGetSystemProperties(XrInstance instance, XrSystemId systemId, XrSystemProperties* properties) {
    LayerInstance* inst = nullptr;
    PFN_xrGetSystemProperties next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_instances.find(instance);
        if (it == g_instances.end()) return XR_ERROR_HANDLE_INVALID;
        inst = it->second.get();
        next_fn = inst->next_get_system_properties;
    }

    // Temporarily unlink synthetic system property structs the downstream runtime does not
    // advertise so strict runtimes/layers never reject unknown extension structs.
    std::vector<XrBaseOutStructure*> orig_chain;
    if (properties && properties->next) {
        auto should_unlink = [&](XrStructureType t) -> bool {
            if (t == XR_TYPE_SYSTEM_EYE_GAZE_INTERACTION_PROPERTIES_EXT && !inst->rt_ext_eye_gaze) return true;
            if (t == XR_TYPE_SYSTEM_EYE_TRACKING_PROPERTIES_FB && !inst->rt_ext_fb_eye_social) return true;
            if (t == XR_TYPE_SYSTEM_FACE_TRACKING_PROPERTIES2_FB && !inst->rt_ext_fb_face2) return true;
            if (t == XR_TYPE_SYSTEM_FACE_TRACKING_PROPERTIES_FB && !inst->rt_ext_fb_face1) return true;
            if (t == XR_TYPE_SYSTEM_FACIAL_TRACKING_PROPERTIES_HTC && !inst->rt_ext_htc_facial) return true;
            if (t == XR_TYPE_SYSTEM_HAND_TRACKING_PROPERTIES_EXT && !inst->rt_ext_hand_tracking) return true;
            return false;
        };
        bool any_unlinked = false;
        for (auto* cur = reinterpret_cast<XrBaseOutStructure*>(properties->next); cur; cur = cur->next) {
            orig_chain.push_back(cur);
            if (should_unlink(cur->type)) any_unlinked = true;
        }
        if (any_unlinked) {
            XrBaseOutStructure* filtered_head = nullptr;
            XrBaseOutStructure* filtered_tail = nullptr;
            for (auto* node : orig_chain) {
                if (should_unlink(node->type)) continue;
                if (!filtered_head) filtered_head = node;
                else filtered_tail->next = node;
                filtered_tail = node;
            }
            if (filtered_tail) filtered_tail->next = nullptr;
            properties->next = filtered_head;
        } else {
            orig_chain.clear();
        }
    }

    const XrResult res = next_fn(instance, systemId, properties);

    if (properties && !orig_chain.empty()) {
        properties->next = orig_chain[0];
        for (size_t i = 0; i + 1 < orig_chain.size(); ++i) {
            orig_chain[i]->next = orig_chain[i + 1];
        }
        orig_chain.back()->next = nullptr;
    }
    if (XR_FAILED(res) || !properties) return res;

    bool has_fresh_fe = false;
    bool driver_active = false;
    bool hand_enabled = false;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        has_fresh_fe = HasFreshFaceEyeLocked(/*required_mask=*/0, /*force_open=*/true);
        driver_active = g_shm.IsPyrolinkDriverActive(/*force_probe=*/true);
        if (inst->app_ext_hand_tracking) hand_enabled = g_hand_shm.IsEnabled();
    }
    // On SteamVR (which advertises EXT_eye_gaze but not FB_eye_social), advertise eye gaze
    // whenever PyrolinkVR's driver or face/eye channel is active; on native runtimes like
    // VDXR / Meta Link (where PyrolinkVR is idle), preserve the runtime's own properties.
    const bool advertise_ext_gaze =
        !inst->rt_ext_eye_gaze || has_fresh_fe || (driver_active && !inst->rt_ext_fb_eye_social);

    for (auto* hdr = reinterpret_cast<XrBaseOutStructure*>(properties->next); hdr; hdr = hdr->next) {
        if (hdr->type == XR_TYPE_SYSTEM_EYE_GAZE_INTERACTION_PROPERTIES_EXT && inst->app_ext_eye_gaze) {
            if (advertise_ext_gaze) {
                reinterpret_cast<XrSystemEyeGazeInteractionPropertiesEXT*>(hdr)->supportsEyeGazeInteraction = XR_TRUE;
            }
        } else if (hdr->type == XR_TYPE_SYSTEM_EYE_TRACKING_PROPERTIES_FB && inst->app_ext_fb_eye_social) {
            if (!inst->rt_ext_fb_eye_social || has_fresh_fe) {
                reinterpret_cast<XrSystemEyeTrackingPropertiesFB*>(hdr)->supportsEyeTracking = XR_TRUE;
            }
        } else if (hdr->type == XR_TYPE_SYSTEM_FACE_TRACKING_PROPERTIES2_FB && inst->app_ext_fb_face2) {
            if (!inst->rt_ext_fb_face2 || has_fresh_fe) {
                auto* p = reinterpret_cast<XrSystemFaceTrackingProperties2FB*>(hdr);
                p->supportsVisualFaceTracking = XR_TRUE;
            }
        } else if (hdr->type == XR_TYPE_SYSTEM_FACE_TRACKING_PROPERTIES_FB && inst->app_ext_fb_face1) {
            if (!inst->rt_ext_fb_face1 || has_fresh_fe) {
                reinterpret_cast<XrSystemFaceTrackingPropertiesFB*>(hdr)->supportsFaceTracking = XR_TRUE;
            }
        } else if (hdr->type == XR_TYPE_SYSTEM_FACIAL_TRACKING_PROPERTIES_HTC && inst->app_ext_htc_facial) {
            if (!inst->rt_ext_htc_facial || has_fresh_fe) {
                auto* p = reinterpret_cast<XrSystemFacialTrackingPropertiesHTC*>(hdr);
                p->supportEyeFacialTracking = XR_TRUE;
                p->supportLipFacialTracking = XR_TRUE;
            }
        } else if (hdr->type == XR_TYPE_SYSTEM_HAND_TRACKING_PROPERTIES_EXT && inst->app_ext_hand_tracking) {
            auto* p = reinterpret_cast<XrSystemHandTrackingPropertiesEXT*>(hdr);
            if (hand_enabled) {
                p->supportsHandTracking = XR_TRUE;
            } else if (!inst->rt_ext_hand_tracking) {
                p->supportsHandTracking = XR_FALSE;
            }
        }
    }
    return res;
}

XrResult XRAPI_CALL Hook_xrCreateSession(XrInstance instance, const XrSessionCreateInfo* createInfo, XrSession* session) {
    LayerInstance* inst = nullptr;
    PFN_xrCreateSession next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_instances.find(instance);
        if (it == g_instances.end()) return XR_ERROR_HANDLE_INVALID;
        inst = it->second.get();
        next_fn = inst->next_create_session;
    }
    const XrResult r = next_fn(instance, createInfo, session);
    if (XR_SUCCEEDED(r) && session && *session != XR_NULL_HANDLE) {
        auto ls = std::make_unique<LayerSession>();
        ls->inst = inst;
        ls->handle = *session;
        if (inst->next_create_reference_space) {
            XrReferenceSpaceCreateInfo rsci{};
            rsci.type = XR_TYPE_REFERENCE_SPACE_CREATE_INFO;
            rsci.referenceSpaceType = XR_REFERENCE_SPACE_TYPE_VIEW;
            rsci.poseInReferenceSpace = {{0, 0, 0, 1}, {0, 0, 0}};
            if (inst->next_create_reference_space(*session, &rsci, &ls->view_space) != XR_SUCCESS) {
                ls->view_space = XR_NULL_HANDLE;
            }
            rsci.referenceSpaceType = XR_REFERENCE_SPACE_TYPE_STAGE;
            if (inst->next_create_reference_space(*session, &rsci, &ls->stage_space) != XR_SUCCESS) {
                ls->stage_space = XR_NULL_HANDLE;
            }
        }
        std::lock_guard<std::mutex> lk(g_lock);
        g_sessions[*session] = std::move(ls);
    }
    return r;
}

XrResult XRAPI_CALL Hook_xrDestroySession(XrSession session) {
    LayerInstance* inst = nullptr;
    PFN_xrDestroySession next_fn = nullptr;
    XrSpace view_sp = XR_NULL_HANDLE;
    XrSpace stage_sp = XR_NULL_HANDLE;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_sessions.find(session);
        if (it != g_sessions.end()) {
            inst = it->second->inst;
            next_fn = inst->next_destroy_session;
            view_sp = it->second->view_space;
            stage_sp = it->second->stage_space;
            CleanupSessionChildrenLocked(session, it->second.get());
            g_sessions.erase(it);
        }
    }
    if (view_sp != XR_NULL_HANDLE && inst && inst->next_destroy_space) {
        inst->next_destroy_space(view_sp);
    }
    if (stage_sp != XR_NULL_HANDLE && inst && inst->next_destroy_space) {
        inst->next_destroy_space(stage_sp);
    }
    return next_fn ? next_fn(session) : XR_ERROR_HANDLE_INVALID;
}

XrResult XRAPI_CALL Hook_xrDestroyAction(XrAction action) {
    PFN_xrDestroyAction next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        g_gaze_actions.erase(action);
        if (!g_instances.empty()) next_fn = g_instances.begin()->second->next_destroy_action;
    }
    return next_fn ? next_fn(action) : XR_SUCCESS;
}

XrResult XRAPI_CALL Hook_xrSuggestInteractionProfileBindings(
    XrInstance instance, const XrInteractionProfileSuggestedBinding* suggestedBindings) {
    LayerInstance* inst = nullptr;
    PFN_xrSuggestInteractionProfileBindings next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_instances.find(instance);
        if (it == g_instances.end()) return XR_ERROR_HANDLE_INVALID;
        inst = it->second.get();
        next_fn = inst->next_suggest_bindings;
    }

    bool is_gaze_profile = false;
    if (suggestedBindings) {
        const std::string prof = GetPathStr(inst, suggestedBindings->interactionProfile);
        is_gaze_profile = (prof == "/interaction_profiles/ext/eye_gaze_interaction");
        for (uint32_t i = 0; i < suggestedBindings->countSuggestedBindings; i++) {
            const auto& b = suggestedBindings->suggestedBindings[i];
            if (is_gaze_profile || GetPathStr(inst, b.binding) == "/user/eyes_ext/input/gaze_ext/pose") {
                std::lock_guard<std::mutex> lk(g_lock);
                g_gaze_actions.insert(b.action);
            }
        }
        if (is_gaze_profile && !inst->rt_ext_eye_gaze) {
            return XR_SUCCESS;
        }
    }
    const XrResult r = next_fn(instance, suggestedBindings);
    if (XR_FAILED(r) && is_gaze_profile) {
        std::lock_guard<std::mutex> lk(g_lock);
        if (HasFreshFaceEyeLocked(0, true) || (g_shm.IsPyrolinkDriverActive(true) && !inst->rt_ext_fb_eye_social)) {
            return XR_SUCCESS;
        }
    }
    return r;
}

XrResult XRAPI_CALL Hook_xrGetCurrentInteractionProfile(
    XrSession session, XrPath topLevelUserPath, XrInteractionProfileState* interactionProfile) {
    LayerSession* ls = nullptr;
    PFN_xrGetCurrentInteractionProfile next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto sit = g_sessions.find(session);
        if (sit == g_sessions.end()) return XR_ERROR_HANDLE_INVALID;
        ls = sit->second.get();
        next_fn = ls->inst ? ls->inst->next_get_current_interaction_profile : nullptr;
    }
    if (interactionProfile && ls && ls->inst && ls->inst->app_ext_eye_gaze &&
        GetPathStr(ls->inst, topLevelUserPath) == "/user/eyes_ext") {
        bool should_supply = false;
        {
            std::lock_guard<std::mutex> lk(g_lock);
            const bool fresh_gaze = HasFreshFaceEyeLocked(kFaceEyeFlagGaze | kFaceEyeFlagSocialEyes, /*force_open=*/true);
            should_supply = fresh_gaze || (!ls->inst->rt_ext_eye_gaze && !g_gaze_actions.empty());
        }
        if (should_supply && ls->inst->next_string_to_path) {
            XrPath eye_prof = XR_NULL_PATH;
            if (ls->inst->next_string_to_path(
                    ls->inst->handle, "/interaction_profiles/ext/eye_gaze_interaction", &eye_prof) == XR_SUCCESS &&
                eye_prof != XR_NULL_PATH) {
                interactionProfile->type = XR_TYPE_INTERACTION_PROFILE_STATE;
                interactionProfile->interactionProfile = eye_prof;
                return XR_SUCCESS;
            }
        }
    }
    return next_fn ? next_fn(session, topLevelUserPath, interactionProfile) : XR_ERROR_HANDLE_INVALID;
}

XrResult XRAPI_CALL Hook_xrCreateActionSpace(
    XrSession session, const XrActionSpaceCreateInfo* createInfo, XrSpace* space) {
    LayerSession* ls = nullptr;
    bool is_gaze = false;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto sit = g_sessions.find(session);
        if (sit == g_sessions.end()) return XR_ERROR_HANDLE_INVALID;
        ls = sit->second.get();
        if (createInfo && g_gaze_actions.count(createInfo->action) != 0) is_gaze = true;
    }

    const XrPosef action_pose = createInfo
        ? createInfo->poseInActionSpace
        : XrPosef{{0.0f, 0.0f, 0.0f, 1.0f}, {0.0f, 0.0f, 0.0f}};
    if (is_gaze && !ls->inst->rt_ext_eye_gaze && createInfo && space) {
        XrSpace sp = AllocSyntheticHandle<XrSpace>();
        std::lock_guard<std::mutex> lk(g_lock);
        g_action_spaces[sp] = {session, createInfo->action, true, action_pose};
        *space = sp;
        return XR_SUCCESS;
    }

    const XrResult r = ls->inst->next_create_action_space(session, createInfo, space);
    if (XR_SUCCEEDED(r) && createInfo && space) {
        // Always record action spaces even if xrSuggestInteractionProfileBindings is called later
        // (as OpenXR layers like Quad-Views-Foveated do when attaching session action sets).
        std::lock_guard<std::mutex> lk(g_lock);
        g_action_spaces[*space] = {session, createInfo->action, false, action_pose};
    } else if (XR_FAILED(r) && is_gaze && createInfo && space) {
        std::lock_guard<std::mutex> lk(g_lock);
        if (HasFreshFaceEyeLocked(0, true) || (g_shm.IsPyrolinkDriverActive(true) && !ls->inst->rt_ext_fb_eye_social)) {
            XrSpace sp = AllocSyntheticHandle<XrSpace>();
            g_action_spaces[sp] = {session, createInfo->action, true, action_pose};
            *space = sp;
            return XR_SUCCESS;
        }
    }
    return r;
}

XrResult XRAPI_CALL Hook_xrCreateReferenceSpace(
    XrSession session, const XrReferenceSpaceCreateInfo* createInfo, XrSpace* space) {
    LayerSession* ls = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto sit = g_sessions.find(session);
        if (sit == g_sessions.end()) return XR_ERROR_HANDLE_INVALID;
        ls = sit->second.get();
    }
    const XrResult r = ls->inst->next_create_reference_space(session, createInfo, space);
    if (XR_SUCCEEDED(r) && createInfo && space) {
        std::lock_guard<std::mutex> lk(g_lock);
        g_ref_spaces[*space] = {session, createInfo->referenceSpaceType, createInfo->poseInReferenceSpace};
    }
    return r;
}

XrResult XRAPI_CALL Hook_xrDestroySpace(XrSpace space) {
    PFN_xrDestroySpace next_fn = nullptr;
    bool is_synth = false;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        g_ref_spaces.erase(space);
        auto it = g_action_spaces.find(space);
        if (it != g_action_spaces.end()) {
            auto sit = g_sessions.find(it->second.session);
            if (sit != g_sessions.end()) {
                next_fn = sit->second->inst->next_destroy_space;
            }
            is_synth = it->second.synthetic;
            g_action_spaces.erase(it);
        } else if (!g_instances.empty()) {
            next_fn = g_instances.begin()->second->next_destroy_space;
        }
    }
    if (is_synth) return XR_SUCCESS;
    return next_fn ? next_fn(space) : XR_SUCCESS;
}

XrResult XRAPI_CALL Hook_xrGetActionStatePose(
    XrSession session, const XrActionStateGetInfo* getInfo, XrActionStatePose* state) {
    LayerSession* ls = nullptr;
    bool is_gaze = false;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto sit = g_sessions.find(session);
        if (sit == g_sessions.end()) return XR_ERROR_HANDLE_INVALID;
        ls = sit->second.get();
        if (getInfo && g_gaze_actions.count(getInfo->action) != 0) is_gaze = true;
    }

    if (is_gaze && state) {
        FaceEyeWirePacket pkt{};
        std::lock_guard<std::mutex> lk(g_lock);
        const bool ok = TryReadSnapshotLocked(pkt) && ((pkt.flags & (kFaceEyeFlagGaze | kFaceEyeFlagSocialEyes)) != 0);
        if (ok || !ls->inst->rt_ext_eye_gaze) {
            state->type = XR_TYPE_ACTION_STATE_POSE;
            state->isActive = ok ? XR_TRUE : XR_FALSE;
            return XR_SUCCESS;
        }
    }
    return ls->inst->next_get_action_state_pose(session, getInfo, state);
}

XrResult XRAPI_CALL Hook_xrLocateSpace(
    XrSpace space, XrSpace baseSpace, XrTime time, XrSpaceLocation* location) {
    LayerSession* ls = nullptr;
    bool base_is_view_ref = false;
    RefSpaceInfo base_ref{};
    bool own_gaze_channel = false;
    XrPosef action_pose{{0.0f, 0.0f, 0.0f, 1.0f}, {0.0f, 0.0f, 0.0f}};
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_action_spaces.find(space);
        if (it != g_action_spaces.end() && g_gaze_actions.count(it->second.action) != 0) {
            auto sit = g_sessions.find(it->second.session);
            if (sit != g_sessions.end()) ls = sit->second.get();
            auto rit = g_ref_spaces.find(baseSpace);
            if (rit != g_ref_spaces.end() && rit->second.type == XR_REFERENCE_SPACE_TYPE_VIEW) {
                base_is_view_ref = true;
                base_ref = rit->second;
            }
            action_pose = it->second.pose_in_action_space;
            own_gaze_channel = it->second.synthetic || (ls && !ls->inst->rt_ext_eye_gaze);
        }
    }

    if (ls) {
        if (!location || location->type != XR_TYPE_SPACE_LOCATION) return XR_ERROR_VALIDATION_FAILURE;
        if (time <= 0) return XR_ERROR_TIME_INVALID;

        FaceEyeWirePacket pkt{};
        bool ok = false;
        {
            std::lock_guard<std::mutex> lk(g_lock);
            ok = TryReadSnapshotLocked(pkt) && ((pkt.flags & (kFaceEyeFlagGaze | kFaceEyeFlagSocialEyes)) != 0);
        }
        if (ok) {
            const float* q = (pkt.flags & kFaceEyeFlagGaze) ? pkt.gaze_rot : pkt.eye_l_rot;
            const XrPosef gaze_local = MulPose({NormalizeQuat(q), {0.0f, 0.0f, 0.0f}}, action_pose);
            auto fill_valid = [&](const XrPosef& world_or_base_pose) {
                location->pose = MulPose(world_or_base_pose, gaze_local);
                location->locationFlags =
                    XR_SPACE_LOCATION_ORIENTATION_VALID_BIT |
                    XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT |
                    XR_SPACE_LOCATION_POSITION_VALID_BIT |
                    XR_SPACE_LOCATION_POSITION_TRACKED_BIT;
                if (location->next) {
                    for (auto* hdr = reinterpret_cast<XrBaseOutStructure*>(location->next); hdr; hdr = hdr->next) {
                        if (hdr->type == XR_TYPE_EYE_GAZE_SAMPLE_TIME_EXT) {
                            reinterpret_cast<XrEyeGazeSampleTimeEXT*>(hdr)->time = time;
                        }
                    }
                }
            };

            if (base_is_view_ref) {
                fill_valid(InvPose(base_ref.pose));
                return XR_SUCCESS;
            }
            if (ls->view_space != XR_NULL_HANDLE && ls->inst->next_locate_space) {
                XrSpaceLocation view_loc{};
                view_loc.type = XR_TYPE_SPACE_LOCATION;
                const XrResult vr = ls->inst->next_locate_space(ls->view_space, baseSpace, time, &view_loc);
                if (XR_SUCCEEDED(vr) &&
                    (view_loc.locationFlags & XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) != 0) {
                    fill_valid(view_loc.pose);
                    return XR_SUCCESS;
                }
            }
        }
        if (own_gaze_channel) {
            location->locationFlags = 0;
            location->pose = {{0.0f, 0.0f, 0.0f, 1.0f}, {0.0f, 0.0f, 0.0f}};
            return XR_SUCCESS;
        }
    }

    PFN_xrLocateSpace next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        if (!g_instances.empty()) next_fn = g_instances.begin()->second->next_locate_space;
    }
    return next_fn ? next_fn(space, baseSpace, time, location) : XR_ERROR_HANDLE_INVALID;
}

// --- XR_FB_eye_tracking_social ---

XrResult XRAPI_CALL Hook_xrCreateEyeTrackerFB(
    XrSession session, const XrEyeTrackerCreateInfoFB* createInfo, XrEyeTrackerFB* eyeTracker) {
    if (!eyeTracker) return XR_ERROR_VALIDATION_FAILURE;
    LayerSession* ls = nullptr;
    PFN_xrCreateEyeTrackerFB next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto sit = g_sessions.find(session);
        if (sit == g_sessions.end()) return XR_ERROR_HANDLE_INVALID;
        ls = sit->second.get();
        if (ls->inst && !ShouldPyrolinkHandleExtensionLocked(ls->inst->rt_ext_fb_eye_social, 0, true) &&
            ls->inst->next_create_eye_tracker_fb) {
            next_fn = ls->inst->next_create_eye_tracker_fb;
        } else {
            *eyeTracker = AllocSyntheticHandle<XrEyeTrackerFB>();
            g_eye_trackers[*eyeTracker] = ls;
            return XR_SUCCESS;
        }
    }
    return next_fn(session, createInfo, eyeTracker);
}

XrResult XRAPI_CALL Hook_xrDestroyEyeTrackerFB(XrEyeTrackerFB eyeTracker) {
    PFN_xrDestroyEyeTrackerFB next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        if (g_eye_trackers.erase(eyeTracker)) return XR_SUCCESS;
        for (const auto& kv : g_instances) {
            if (kv.second->next_destroy_eye_tracker_fb) {
                next_fn = kv.second->next_destroy_eye_tracker_fb;
                break;
            }
        }
    }
    return next_fn ? next_fn(eyeTracker) : XR_ERROR_HANDLE_INVALID;
}

XrResult XRAPI_CALL Hook_xrGetEyeGazesFB(
    XrEyeTrackerFB eyeTracker, const XrEyeGazesInfoFB* gazeInfo, XrEyeGazesFB* eyeGazes) {
    if (!gazeInfo || !eyeGazes) return XR_ERROR_VALIDATION_FAILURE;
    LayerSession* ls = nullptr;
    PFN_xrGetEyeGazesFB next_fn = nullptr;
    FaceEyeWirePacket pkt{};
    bool ok = false;
    bool base_is_view_ref = false;
    RefSpaceInfo base_ref{};
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_eye_trackers.find(eyeTracker);
        if (it == g_eye_trackers.end()) {
            for (const auto& kv : g_instances) {
                if (kv.second->next_get_eye_gazes_fb) {
                    next_fn = kv.second->next_get_eye_gazes_fb;
                    break;
                }
            }
        } else {
            ls = it->second;
            ok = TryReadSnapshotLocked(pkt) && ((pkt.flags & (kFaceEyeFlagSocialEyes | kFaceEyeFlagGaze)) != 0);
            auto rit = g_ref_spaces.find(gazeInfo->baseSpace);
            if (rit != g_ref_spaces.end() && rit->second.type == XR_REFERENCE_SPACE_TYPE_VIEW) {
                base_is_view_ref = true;
                base_ref = rit->second;
            }
        }
    }
    if (!ls) {
        return next_fn ? next_fn(eyeTracker, gazeInfo, eyeGazes) : XR_ERROR_HANDLE_INVALID;
    }

    eyeGazes->time = gazeInfo->time;
    eyeGazes->gaze[0].isValid = XR_FALSE;
    eyeGazes->gaze[1].isValid = XR_FALSE;
    if (!ok) return XR_SUCCESS;

    auto fill_gazes = [&](const XrPosef& view_in_base) {
        const bool social = (pkt.flags & kFaceEyeFlagSocialEyes) != 0;
        const XrQuaternionf ql = NormalizeQuat(social ? pkt.eye_l_rot : pkt.gaze_rot);
        const XrQuaternionf qr = NormalizeQuat(social ? pkt.eye_r_rot : pkt.gaze_rot);
        const XrPosef pl{ql, {-0.032f, 0.0f, 0.0f}};
        const XrPosef pr{qr, {+0.032f, 0.0f, 0.0f}};
        eyeGazes->gaze[0] = {XR_TRUE, MulPose(view_in_base, pl), 1.0f};
        eyeGazes->gaze[1] = {XR_TRUE, MulPose(view_in_base, pr), 1.0f};
    };

    // VIEW-space fast path: headless/background OpenXR apps (e.g. VRCFaceTracking) often
    // query XR_FB_eye_tracking_social against a VIEW reference space where SteamVR's
    // xrLocateSpace(view, view) may return invalid flags outside a compositor frame loop.
    if (base_is_view_ref) {
        fill_gazes(InvPose(base_ref.pose));
        return XR_SUCCESS;
    }
    if (ls->view_space == XR_NULL_HANDLE || !ls->inst->next_locate_space) return XR_SUCCESS;

    XrSpaceLocation view_loc{};
    view_loc.type = XR_TYPE_SPACE_LOCATION;
    if (XR_SUCCEEDED(ls->inst->next_locate_space(ls->view_space, gazeInfo->baseSpace, gazeInfo->time, &view_loc)) &&
        (view_loc.locationFlags & XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) != 0) {
        fill_gazes(view_loc.pose);
    }
    return XR_SUCCESS;
}

// --- XR_FB_face_tracking2 & XR_FB_face_tracking ---

XrResult XRAPI_CALL Hook_xrCreateFaceTracker2FB(
    XrSession session, const XrFaceTrackerCreateInfo2FB* createInfo, XrFaceTracker2FB* faceTracker) {
    if (!faceTracker) return XR_ERROR_VALIDATION_FAILURE;
    LayerSession* ls = nullptr;
    PFN_xrCreateFaceTracker2FB next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto sit = g_sessions.find(session);
        if (sit == g_sessions.end()) return XR_ERROR_HANDLE_INVALID;
        ls = sit->second.get();
        if (ls->inst && !ShouldPyrolinkHandleExtensionLocked(ls->inst->rt_ext_fb_face2, 0, true) &&
            ls->inst->next_create_face_tracker2_fb) {
            next_fn = ls->inst->next_create_face_tracker2_fb;
        } else {
            *faceTracker = AllocSyntheticHandle<XrFaceTracker2FB>();
            g_face2_trackers[*faceTracker] = ls;
            return XR_SUCCESS;
        }
    }
    return next_fn(session, createInfo, faceTracker);
}

XrResult XRAPI_CALL Hook_xrDestroyFaceTracker2FB(XrFaceTracker2FB faceTracker) {
    PFN_xrDestroyFaceTracker2FB next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        if (g_face2_trackers.erase(faceTracker)) return XR_SUCCESS;
        for (const auto& kv : g_instances) {
            if (kv.second->next_destroy_face_tracker2_fb) {
                next_fn = kv.second->next_destroy_face_tracker2_fb;
                break;
            }
        }
    }
    return next_fn ? next_fn(faceTracker) : XR_ERROR_HANDLE_INVALID;
}

XrResult XRAPI_CALL Hook_xrGetFaceExpressionWeights2FB(
    XrFaceTracker2FB faceTracker, const XrFaceExpressionInfo2FB* info, XrFaceExpressionWeights2FB* out) {
    if (!out) return XR_ERROR_VALIDATION_FAILURE;
    FaceEyeWirePacket pkt{};
    bool ok = false;
    bool is_synthetic = false;
    PFN_xrGetFaceExpressionWeights2FB next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        if (g_face2_trackers.find(faceTracker) != g_face2_trackers.end()) {
            is_synthetic = true;
            ok = TryReadSnapshotLocked(pkt) && ((pkt.flags & kFaceEyeFlagFace) != 0);
        } else {
            for (const auto& kv : g_instances) {
                if (kv.second->next_get_face_weights2_fb) {
                    next_fn = kv.second->next_get_face_weights2_fb;
                    break;
                }
            }
        }
    }
    if (!is_synthetic) {
        return next_fn ? next_fn(faceTracker, info, out) : XR_ERROR_HANDLE_INVALID;
    }
    out->isValid = ok ? XR_TRUE : XR_FALSE;
    out->isEyeFollowingBlendshapesValid = (ok || (pkt.flags & (kFaceEyeFlagGaze | kFaceEyeFlagSocialEyes))) ? XR_TRUE : XR_FALSE;
    out->dataSource = XR_FACE_TRACKING_DATA_SOURCE2_VISUAL_FB;
    out->time = info ? info->time : 0;
    if (out->weights && out->weightCount > 0) {
        const uint32_t n = std::min<uint32_t>(out->weightCount, kFaceExpressionCount);
        if (ok) std::memcpy(out->weights, pkt.weights, n * sizeof(float));
        else std::memset(out->weights, 0, n * sizeof(float));
    }
    if (out->confidences && out->confidenceCount > 0) {
        for (uint32_t i = 0; i < out->confidenceCount; i++) out->confidences[i] = ok ? 1.0f : 0.0f;
    }
    return XR_SUCCESS;
}

XrResult XRAPI_CALL Hook_xrCreateFaceTrackerFB(
    XrSession session, const XrFaceTrackerCreateInfoFB* createInfo, XrFaceTrackerFB* faceTracker) {
    if (!faceTracker) return XR_ERROR_VALIDATION_FAILURE;
    LayerSession* ls = nullptr;
    PFN_xrCreateFaceTrackerFB next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto sit = g_sessions.find(session);
        if (sit == g_sessions.end()) return XR_ERROR_HANDLE_INVALID;
        ls = sit->second.get();
        if (ls->inst && !ShouldPyrolinkHandleExtensionLocked(ls->inst->rt_ext_fb_face1, 0, true) &&
            ls->inst->next_create_face_tracker1_fb) {
            next_fn = ls->inst->next_create_face_tracker1_fb;
        } else {
            *faceTracker = AllocSyntheticHandle<XrFaceTrackerFB>();
            g_face1_trackers[*faceTracker] = ls;
            return XR_SUCCESS;
        }
    }
    return next_fn(session, createInfo, faceTracker);
}

XrResult XRAPI_CALL Hook_xrDestroyFaceTrackerFB(XrFaceTrackerFB faceTracker) {
    PFN_xrDestroyFaceTrackerFB next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        if (g_face1_trackers.erase(faceTracker)) return XR_SUCCESS;
        for (const auto& kv : g_instances) {
            if (kv.second->next_destroy_face_tracker1_fb) {
                next_fn = kv.second->next_destroy_face_tracker1_fb;
                break;
            }
        }
    }
    return next_fn ? next_fn(faceTracker) : XR_ERROR_HANDLE_INVALID;
}

XrResult XRAPI_CALL Hook_xrGetFaceExpressionWeightsFB(
    XrFaceTrackerFB faceTracker, const XrFaceExpressionInfoFB* info, XrFaceExpressionWeightsFB* out) {
    if (!out) return XR_ERROR_VALIDATION_FAILURE;
    FaceEyeWirePacket pkt{};
    bool ok = false;
    bool is_synthetic = false;
    PFN_xrGetFaceExpressionWeightsFB next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        if (g_face1_trackers.find(faceTracker) != g_face1_trackers.end()) {
            is_synthetic = true;
            ok = TryReadSnapshotLocked(pkt) && ((pkt.flags & kFaceEyeFlagFace) != 0);
        } else {
            for (const auto& kv : g_instances) {
                if (kv.second->next_get_face_weights1_fb) {
                    next_fn = kv.second->next_get_face_weights1_fb;
                    break;
                }
            }
        }
    }
    if (!is_synthetic) {
        return next_fn ? next_fn(faceTracker, info, out) : XR_ERROR_HANDLE_INVALID;
    }
    out->status.isValid = ok ? XR_TRUE : XR_FALSE;
    out->status.isEyeFollowingBlendshapesValid = (ok || (pkt.flags & (kFaceEyeFlagGaze | kFaceEyeFlagSocialEyes))) ? XR_TRUE : XR_FALSE;
    out->time = info ? info->time : 0;
    if (out->weights && out->weightCount > 0) {
        const uint32_t n = std::min<uint32_t>(out->weightCount, XR_FACE_EXPRESSION_COUNT_FB);
        if (ok) std::memcpy(out->weights, pkt.weights, n * sizeof(float));
        else std::memset(out->weights, 0, n * sizeof(float));
    }
    if (out->confidences && out->confidenceCount > 0) {
        for (uint32_t i = 0; i < out->confidenceCount; i++) out->confidences[i] = ok ? 1.0f : 0.0f;
    }
    return XR_SUCCESS;
}

// --- XR_HTC_facial_tracking ---

XrResult XRAPI_CALL Hook_xrCreateFacialTrackerHTC(
    XrSession session, const XrFacialTrackerCreateInfoHTC* createInfo, XrFacialTrackerHTC* facialTracker) {
    if (!createInfo || !facialTracker) return XR_ERROR_VALIDATION_FAILURE;
    LayerSession* ls = nullptr;
    PFN_xrCreateFacialTrackerHTC next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto sit = g_sessions.find(session);
        if (sit == g_sessions.end()) return XR_ERROR_HANDLE_INVALID;
        ls = sit->second.get();
        if (ls->inst && !ShouldPyrolinkHandleExtensionLocked(ls->inst->rt_ext_htc_facial, 0, true) &&
            ls->inst->next_create_facial_tracker_htc) {
            next_fn = ls->inst->next_create_facial_tracker_htc;
        } else {
            *facialTracker = AllocSyntheticHandle<XrFacialTrackerHTC>();
            g_htc_trackers[*facialTracker] = {ls, createInfo->facialTrackingType};
            return XR_SUCCESS;
        }
    }
    return next_fn(session, createInfo, facialTracker);
}

XrResult XRAPI_CALL Hook_xrDestroyFacialTrackerHTC(XrFacialTrackerHTC facialTracker) {
    PFN_xrDestroyFacialTrackerHTC next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        if (g_htc_trackers.erase(facialTracker)) return XR_SUCCESS;
        for (const auto& kv : g_instances) {
            if (kv.second->next_destroy_facial_tracker_htc) {
                next_fn = kv.second->next_destroy_facial_tracker_htc;
                break;
            }
        }
    }
    return next_fn ? next_fn(facialTracker) : XR_ERROR_HANDLE_INVALID;
}

XrResult XRAPI_CALL Hook_xrGetFacialExpressionsHTC(
    XrFacialTrackerHTC facialTracker, XrFacialExpressionsHTC* out) {
    if (!out || !out->expressionWeightings) return XR_ERROR_VALIDATION_FAILURE;
    XrFacialTrackingTypeHTC kind{};
    FaceEyeWirePacket pkt{};
    bool fresh = false;
    bool is_synthetic = false;
    PFN_xrGetFacialExpressionsHTC next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_htc_trackers.find(facialTracker);
        if (it != g_htc_trackers.end()) {
            is_synthetic = true;
            kind = it->second.second;
            fresh = TryReadSnapshotLocked(pkt);
        } else {
            for (const auto& kv : g_instances) {
                if (kv.second->next_get_facial_expressions_htc) {
                    next_fn = kv.second->next_get_facial_expressions_htc;
                    break;
                }
            }
        }
    }
    if (!is_synthetic) {
        return next_fn ? next_fn(facialTracker, out) : XR_ERROR_HANDLE_INVALID;
    }

    if (!fresh) {
        out->isActive = XR_FALSE;
        return XR_SUCCESS;
    }

    const float* w = pkt.weights;
    const bool has_face = (pkt.flags & kFaceEyeFlagFace) != 0;
    const bool has_open = (pkt.flags & kFaceEyeFlagOpenness) != 0;
    if (kind == XR_FACIAL_TRACKING_TYPE_EYE_DEFAULT_HTC && out->expressionCount >= 14) {
        out->isActive = (has_face || has_open) ? XR_TRUE : XR_FALSE;
        float* e = out->expressionWeightings;
        std::memset(e, 0, out->expressionCount * sizeof(float));
        e[XR_EYE_EXPRESSION_LEFT_BLINK_HTC] = has_face ? w[XR_FACE_EXPRESSION2_EYES_CLOSED_L_FB] : pkt.openness_blink[2];
        e[XR_EYE_EXPRESSION_RIGHT_BLINK_HTC] = has_face ? w[XR_FACE_EXPRESSION2_EYES_CLOSED_R_FB] : pkt.openness_blink[3];
        e[XR_EYE_EXPRESSION_LEFT_WIDE_HTC] = w[XR_FACE_EXPRESSION2_UPPER_LID_RAISER_L_FB];
        e[XR_EYE_EXPRESSION_RIGHT_WIDE_HTC] = w[XR_FACE_EXPRESSION2_UPPER_LID_RAISER_R_FB];
        e[XR_EYE_EXPRESSION_LEFT_SQUEEZE_HTC] = w[XR_FACE_EXPRESSION2_LID_TIGHTENER_L_FB];
        e[XR_EYE_EXPRESSION_RIGHT_SQUEEZE_HTC] = w[XR_FACE_EXPRESSION2_LID_TIGHTENER_R_FB];
        e[XR_EYE_EXPRESSION_LEFT_DOWN_HTC] = w[XR_FACE_EXPRESSION2_EYES_LOOK_DOWN_L_FB];
        e[XR_EYE_EXPRESSION_RIGHT_DOWN_HTC] = w[XR_FACE_EXPRESSION2_EYES_LOOK_DOWN_R_FB];
        e[XR_EYE_EXPRESSION_LEFT_OUT_HTC] = w[XR_FACE_EXPRESSION2_EYES_LOOK_LEFT_L_FB];
        e[XR_EYE_EXPRESSION_RIGHT_IN_HTC] = w[XR_FACE_EXPRESSION2_EYES_LOOK_LEFT_R_FB];
        e[XR_EYE_EXPRESSION_LEFT_IN_HTC] = w[XR_FACE_EXPRESSION2_EYES_LOOK_RIGHT_L_FB];
        e[XR_EYE_EXPRESSION_RIGHT_OUT_HTC] = w[XR_FACE_EXPRESSION2_EYES_LOOK_RIGHT_R_FB];
        e[XR_EYE_EXPRESSION_LEFT_UP_HTC] = w[XR_FACE_EXPRESSION2_EYES_LOOK_UP_L_FB];
        e[XR_EYE_EXPRESSION_RIGHT_UP_HTC] = w[XR_FACE_EXPRESSION2_EYES_LOOK_UP_R_FB];
        return XR_SUCCESS;
    }

    if (kind == XR_FACIAL_TRACKING_TYPE_LIP_DEFAULT_HTC && out->expressionCount >= 37) {
        out->isActive = has_face ? XR_TRUE : XR_FALSE;
        float* l = out->expressionWeightings;
        std::memset(l, 0, out->expressionCount * sizeof(float));
        l[XR_LIP_EXPRESSION_JAW_RIGHT_HTC] = w[XR_FACE_EXPRESSION2_JAW_SIDEWAYS_RIGHT_FB];
        l[XR_LIP_EXPRESSION_JAW_LEFT_HTC] = w[XR_FACE_EXPRESSION2_JAW_SIDEWAYS_LEFT_FB];
        l[XR_LIP_EXPRESSION_JAW_FORWARD_HTC] = w[XR_FACE_EXPRESSION2_JAW_THRUST_FB];
        l[XR_LIP_EXPRESSION_JAW_OPEN_HTC] = w[XR_FACE_EXPRESSION2_JAW_DROP_FB];
        l[XR_LIP_EXPRESSION_MOUTH_APE_SHAPE_HTC] = w[XR_FACE_EXPRESSION2_LIPS_TOWARD_FB];
        l[XR_LIP_EXPRESSION_MOUTH_UPPER_RIGHT_HTC] = w[XR_FACE_EXPRESSION2_UPPER_LIP_RAISER_R_FB];
        l[XR_LIP_EXPRESSION_MOUTH_UPPER_LEFT_HTC] = w[XR_FACE_EXPRESSION2_UPPER_LIP_RAISER_L_FB];
        l[XR_LIP_EXPRESSION_MOUTH_LOWER_RIGHT_HTC] = w[XR_FACE_EXPRESSION2_LOWER_LIP_DEPRESSOR_R_FB];
        l[XR_LIP_EXPRESSION_MOUTH_LOWER_LEFT_HTC] = w[XR_FACE_EXPRESSION2_LOWER_LIP_DEPRESSOR_L_FB];
        l[XR_LIP_EXPRESSION_MOUTH_UPPER_OVERTURN_HTC] =
            0.5f * (w[XR_FACE_EXPRESSION2_LIP_FUNNELER_LT_FB] + w[XR_FACE_EXPRESSION2_LIP_FUNNELER_RT_FB]);
        l[XR_LIP_EXPRESSION_MOUTH_LOWER_OVERTURN_HTC] =
            0.5f * (w[XR_FACE_EXPRESSION2_LIP_FUNNELER_LB_FB] + w[XR_FACE_EXPRESSION2_LIP_FUNNELER_RB_FB]);
        l[XR_LIP_EXPRESSION_MOUTH_POUT_HTC] =
            0.5f * (w[XR_FACE_EXPRESSION2_LIP_PUCKER_L_FB] + w[XR_FACE_EXPRESSION2_LIP_PUCKER_R_FB]);
        l[XR_LIP_EXPRESSION_MOUTH_RAISER_RIGHT_HTC] = w[XR_FACE_EXPRESSION2_LIP_CORNER_PULLER_R_FB];
        l[XR_LIP_EXPRESSION_MOUTH_RAISER_LEFT_HTC] = w[XR_FACE_EXPRESSION2_LIP_CORNER_PULLER_L_FB];
        l[XR_LIP_EXPRESSION_MOUTH_STRETCHER_RIGHT_HTC] = w[XR_FACE_EXPRESSION2_LIP_STRETCHER_R_FB];
        l[XR_LIP_EXPRESSION_MOUTH_STRETCHER_LEFT_HTC] = w[XR_FACE_EXPRESSION2_LIP_STRETCHER_L_FB];
        l[XR_LIP_EXPRESSION_CHEEK_PUFF_RIGHT_HTC] = w[XR_FACE_EXPRESSION2_CHEEK_PUFF_R_FB];
        l[XR_LIP_EXPRESSION_CHEEK_PUFF_LEFT_HTC] = w[XR_FACE_EXPRESSION2_CHEEK_PUFF_L_FB];
        l[XR_LIP_EXPRESSION_CHEEK_SUCK_HTC] =
            0.5f * (w[XR_FACE_EXPRESSION2_CHEEK_SUCK_L_FB] + w[XR_FACE_EXPRESSION2_CHEEK_SUCK_R_FB]);
        l[XR_LIP_EXPRESSION_MOUTH_UPPER_INSIDE_HTC] =
            0.5f * (w[XR_FACE_EXPRESSION2_LIP_SUCK_LT_FB] + w[XR_FACE_EXPRESSION2_LIP_SUCK_RT_FB]);
        l[XR_LIP_EXPRESSION_MOUTH_LOWER_INSIDE_HTC] =
            0.5f * (w[XR_FACE_EXPRESSION2_LIP_SUCK_LB_FB] + w[XR_FACE_EXPRESSION2_LIP_SUCK_RB_FB]);
        l[XR_LIP_EXPRESSION_MOUTH_LOWER_OVERLAY_HTC] = w[XR_FACE_EXPRESSION2_CHIN_RAISER_T_FB];
        l[XR_LIP_EXPRESSION_TONGUE_LONGSTEP1_HTC] = w[XR_FACE_EXPRESSION2_TONGUE_OUT_FB];
        l[XR_LIP_EXPRESSION_TONGUE_LONGSTEP2_HTC] = w[XR_FACE_EXPRESSION2_TONGUE_OUT_FB];
        return XR_SUCCESS;
    }

    out->isActive = XR_FALSE;
    return XR_SUCCESS;
}

// --- Diagnostic pass-through logging (LocateViews / EndFrame) ---

std::mutex g_xr_log_lock;
std::mutex g_xr_file_lock;
std::string g_last_locate_sig;
std::string g_last_endframe_sig;
std::atomic<uint64_t> g_endframe_count{0};
std::atomic<uint32_t> g_last_locate_fast_key{0};
std::atomic<uint32_t> g_last_endframe_fast_key{0};
constexpr uint32_t kMaxXrLogLines = 512;

bool IsVerboseXrTraceEnabled() {
    static const bool enabled = []() {
        const char* v = std::getenv("PYROLINKVR_OPENXR_TRACE");
        return v != nullptr && v[0] == '1' && v[1] == '\0';
    }();
    return enabled;
}

void WriteXrLog(const std::string& line) {
    std::lock_guard<std::mutex> flk(g_xr_file_lock);
    static uint32_t lines_written = 0;
    if (lines_written >= kMaxXrLogLines) return;
    const std::string dir = pyrolinkvr::bridge::state_directory_path();
    if (dir.empty()) return;
    pyrolinkvr::bridge::ensure_dir_exists(dir);
    const std::string path = pyrolinkvr::bridge::join_path(dir, "openxr_layer.log");
    static bool cleared = false;
    std::ofstream out(path, cleared ? std::ios::app : std::ios::trunc);
    cleared = true;
    if (!out) return;
    const auto now = std::chrono::system_clock::now();
    const auto t = std::chrono::system_clock::to_time_t(now);
    const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(now.time_since_epoch()).count() % 1000;
    std::tm tm_now{};
#ifdef _WIN32
    localtime_s(&tm_now, &t);
#else
    localtime_r(&t, &tm_now);
#endif
    char ts[32];
    std::snprintf(ts, sizeof(ts), "%02d:%02d:%02d.%03lld ",
                  tm_now.tm_hour, tm_now.tm_min, tm_now.tm_sec, static_cast<long long>(ms));
    out << ts << line << "\n";
    ++lines_written;
}

double QuatRelYawDeg(const XrQuaternionf& a, const XrQuaternionf& b) {
    const double aw = a.w, ax = -a.x, ay = -a.y, az = -a.z;
    const double bw = b.w, bx = b.x, by = b.y, bz = b.z;
    const double rw = aw * bw - ax * bx - ay * by - az * bz;
    const double rx = aw * bx + ax * bw + ay * bz - az * by;
    const double ry = aw * by - ax * bz + ay * bw + az * bx;
    const double rz = aw * bz + ax * by - ay * bx + az * bw;
    const double siny = 2.0 * (rw * ry + rx * rz);
    const double cosy = 1.0 - 2.0 * (ry * ry + rz * rz);
    return std::atan2(siny, cosy) * (180.0 / 3.14159265358979323846);
}

const char* RefSpaceName(XrSpace sp) {
    std::lock_guard<std::mutex> lk(g_lock);
    auto it = g_ref_spaces.find(sp);
    if (it == g_ref_spaces.end()) return "UNKNOWN";
    switch (it->second.type) {
    case XR_REFERENCE_SPACE_TYPE_VIEW: return "VIEW";
    case XR_REFERENCE_SPACE_TYPE_LOCAL: return "LOCAL";
    case XR_REFERENCE_SPACE_TYPE_STAGE: return "STAGE";
    default: return "OTHER";
    }
}

XrResult XRAPI_CALL Hook_xrLocateViews(
    XrSession session,
    const XrViewLocateInfo* viewLocateInfo,
    XrViewState* viewState,
    uint32_t viewCapacityInput,
    uint32_t* viewCountOutput,
    XrView* views) {
    LayerSession* ls = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto sit = g_sessions.find(session);
        if (sit == g_sessions.end()) return XR_ERROR_HANDLE_INVALID;
        ls = sit->second.get();
    }
    if (!ls->inst || !ls->inst->next_locate_views) return XR_ERROR_RUNTIME_FAILURE;
    const XrResult r = ls->inst->next_locate_views(
        session, viewLocateInfo, viewState, viewCapacityInput, viewCountOutput, views);
    if (XR_SUCCEEDED(r) && viewLocateInfo && viewCountOutput && *viewCountOutput > 0 && views && viewCapacityInput > 0) {
        const bool verbose = IsVerboseXrTraceEnabled();
        // Zero-allocation steady-state fast path when verbose trace is off: only inspect when
        // view configuration or view count changes (avoids per-frame stringstream + disk I/O).
        const uint32_t fast_key =
            (static_cast<uint32_t>(viewLocateInfo->viewConfigurationType) << 8) | (*viewCountOutput & 0xFFu);
        if (verbose || fast_key != g_last_locate_fast_key.load(std::memory_order_relaxed)) {
            std::ostringstream sig;
            sig.setf(std::ios::fixed);
            sig.precision(verbose ? 4 : 2);
            sig << int(viewLocateInfo->viewConfigurationType) << ":" << *viewCountOutput;
            if (verbose) {
                for (uint32_t i = 0; i < *viewCountOutput && i < 4; ++i) {
                    sig << "|" << views[i].fov.angleLeft << "," << views[i].fov.angleRight
                        << "," << views[i].fov.angleUp << "," << views[i].fov.angleDown;
                }
                if (*viewCountOutput >= 2) {
                    const int dyaw10 = int(std::round(QuatRelYawDeg(views[0].pose.orientation, views[1].pose.orientation) * 10.0));
                    sig << "|dy10=" << dyaw10;
                }
            }
            const std::string s = sig.str();
            std::lock_guard<std::mutex> lk(g_xr_log_lock);
            g_last_locate_fast_key.store(fast_key, std::memory_order_relaxed);
            if (s != g_last_locate_sig) {
            g_last_locate_sig = s;
            std::ostringstream msg;
            msg.setf(std::ios::fixed);
            msg.precision(4);
            msg << "xrLocateViews cfg=" << int(viewLocateInfo->viewConfigurationType)
                << " space=" << RefSpaceName(viewLocateInfo->space)
                << " count=" << *viewCountOutput
                << " flags=" << (viewState ? viewState->viewStateFlags : 0);
            for (uint32_t i = 0; i < *viewCountOutput && i < 4; ++i) {
                msg << " | v" << i << " pos(" << views[i].pose.position.x << ","
                    << views[i].pose.position.y << "," << views[i].pose.position.z << ")"
                    << " fov(" << views[i].fov.angleLeft << "," << views[i].fov.angleRight
                    << "," << views[i].fov.angleUp << "," << views[i].fov.angleDown << ")";
            }
            if (*viewCountOutput >= 2) {
                msg << " | v1-v0 dYaw=" << QuatRelYawDeg(views[0].pose.orientation, views[1].pose.orientation);
            }
            WriteXrLog(msg.str());
            }
        }
    }
    return r;
}

XrResult XRAPI_CALL Hook_xrEndFrame(XrSession session, const XrFrameEndInfo* frameEndInfo) {
    LayerSession* ls = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto sit = g_sessions.find(session);
        if (sit == g_sessions.end()) return XR_ERROR_HANDLE_INVALID;
        ls = sit->second.get();
    }
    if (!ls->inst || !ls->inst->next_end_frame) return XR_ERROR_RUNTIME_FAILURE;
    if (frameEndInfo && frameEndInfo->layerCount > 0 && frameEndInfo->layers) {
        const uint64_t frame_num = g_endframe_count.fetch_add(1, std::memory_order_relaxed) + 1u;
        const bool verbose = IsVerboseXrTraceEnabled();
        // Structural hash (layer count, types, projection extents) without live poses/FOV
        // so steady-state frames do zero heap allocations, zero locks, and zero disk I/O.
        uint32_t fast_key = frameEndInfo->layerCount * 2654435761u;
        for (uint32_t i = 0; i < frameEndInfo->layerCount && i < 8; ++i) {
            const auto* hdr = frameEndInfo->layers[i];
            if (!hdr) { fast_key ^= (i + 1u) * 0x9E3779B9u; continue; }
            fast_key = (fast_key * 33u) ^ static_cast<uint32_t>(hdr->type);
            if (hdr->type == XR_TYPE_COMPOSITION_LAYER_PROJECTION) {
                const auto* p = reinterpret_cast<const XrCompositionLayerProjection*>(hdr);
                fast_key = (fast_key * 33u) ^ p->viewCount;
                if (p->viewCount > 0) {
                    fast_key = (fast_key * 33u) ^ static_cast<uint32_t>(p->views[0].subImage.imageRect.extent.width);
                    fast_key = (fast_key * 33u) ^ static_cast<uint32_t>(p->views[0].subImage.imageRect.extent.height);
                }
            } else if (hdr->type == XR_TYPE_COMPOSITION_LAYER_QUAD) {
                const auto* q = reinterpret_cast<const XrCompositionLayerQuad*>(hdr);
                fast_key = (fast_key * 33u) ^ static_cast<uint32_t>(q->subImage.imageRect.extent.width);
                fast_key = (fast_key * 33u) ^ static_cast<uint32_t>(q->subImage.imageRect.extent.height);
            }
        }
        if (fast_key == 0u) fast_key = 1u;
        if (verbose || fast_key != g_last_endframe_fast_key.load(std::memory_order_relaxed)) {
            std::ostringstream sig;
            sig.setf(std::ios::fixed);
            sig.precision(verbose ? 3 : 2);
            sig << frameEndInfo->layerCount;
            for (uint32_t i = 0; i < frameEndInfo->layerCount && i < 8; ++i) {
                const auto* hdr = frameEndInfo->layers[i];
                if (!hdr) { sig << "|null"; continue; }
                sig << "|" << int(hdr->type) << ":" << hdr->layerFlags << ":" << RefSpaceName(hdr->space);
                if (hdr->type == XR_TYPE_COMPOSITION_LAYER_PROJECTION) {
                    const auto* p = reinterpret_cast<const XrCompositionLayerProjection*>(hdr);
                    sig << ":vc=" << p->viewCount;
                    for (uint32_t v = 0; v < p->viewCount && v < 2; ++v) {
                        const auto& pv = p->views[v];
                        sig << ":rect(" << pv.subImage.imageRect.offset.x << "," << pv.subImage.imageRect.offset.y
                            << "," << pv.subImage.imageRect.extent.width << "x" << pv.subImage.imageRect.extent.height << ")";
                        if (verbose) {
                            sig << "fov(" << pv.fov.angleLeft << "," << pv.fov.angleRight << ","
                                << pv.fov.angleUp << "," << pv.fov.angleDown << ")";
                        }
                    }
                } else if (hdr->type == XR_TYPE_COMPOSITION_LAYER_QUAD) {
                    const auto* q = reinterpret_cast<const XrCompositionLayerQuad*>(hdr);
                    sig << ":ev=" << int(q->eyeVisibility)
                        << ":rect(" << q->subImage.imageRect.offset.x << "," << q->subImage.imageRect.offset.y
                        << "," << q->subImage.imageRect.extent.width << "x" << q->subImage.imageRect.extent.height << ")";
                    if (verbose) {
                        sig << ":sz(" << q->size.width << "x" << q->size.height << ")"
                            << ":pos(" << q->pose.position.x << "," << q->pose.position.y << "," << q->pose.position.z << ")";
                    }
                }
            }
            const std::string s = sig.str();
            std::lock_guard<std::mutex> lk(g_xr_log_lock);
            g_last_endframe_fast_key.store(fast_key, std::memory_order_relaxed);
            if (s != g_last_endframe_sig) {
                g_last_endframe_sig = s;
                std::ostringstream msg;
                msg.setf(std::ios::fixed);
                msg.precision(4);
                msg << "xrEndFrame #" << frame_num << " layers=" << frameEndInfo->layerCount;
            for (uint32_t i = 0; i < frameEndInfo->layerCount && i < 8; ++i) {
                const auto* hdr = frameEndInfo->layers[i];
                if (!hdr) { msg << " | L" << i << "=null"; continue; }
                msg << " | L" << i << " type=" << int(hdr->type)
                    << " flags=0x" << std::hex << hdr->layerFlags << std::dec
                    << " space=" << RefSpaceName(hdr->space);
                if (hdr->type == XR_TYPE_COMPOSITION_LAYER_PROJECTION) {
                    const auto* p = reinterpret_cast<const XrCompositionLayerProjection*>(hdr);
                    msg << " views=" << p->viewCount;
                    for (uint32_t v = 0; v < p->viewCount && v < 4; ++v) {
                        const auto& pv = p->views[v];
                        msg << " [v" << v << " rect=(" << pv.subImage.imageRect.offset.x << ","
                            << pv.subImage.imageRect.offset.y << " " << pv.subImage.imageRect.extent.width
                            << "x" << pv.subImage.imageRect.extent.height << ")"
                            << " fov=(" << pv.fov.angleLeft << "," << pv.fov.angleRight
                            << "," << pv.fov.angleUp << "," << pv.fov.angleDown << ")"
                            << " pos=(" << pv.pose.position.x << "," << pv.pose.position.y
                            << "," << pv.pose.position.z << ")]";
                    }
                    if (p->viewCount >= 2) {
                        msg << " v1-v0 dYaw=" << QuatRelYawDeg(p->views[0].pose.orientation, p->views[1].pose.orientation);
                    }
                } else if (hdr->type == XR_TYPE_COMPOSITION_LAYER_QUAD) {
                    const auto* q = reinterpret_cast<const XrCompositionLayerQuad*>(hdr);
                    msg << " eyeVis=" << int(q->eyeVisibility)
                        << " size=(" << q->size.width << "x" << q->size.height << ")"
                        << " pose=(" << q->pose.position.x << "," << q->pose.position.y << "," << q->pose.position.z << ")"
                        << " rect=(" << q->subImage.imageRect.offset.x << "," << q->subImage.imageRect.offset.y
                        << " " << q->subImage.imageRect.extent.width << "x" << q->subImage.imageRect.extent.height << ")";
                }
            }
            WriteXrLog(msg.str());
            }
        }
    }
    return ls->inst->next_end_frame(session, frameEndInfo);
}

XrResult XRAPI_CALL Hook_xrCreateHandTrackerEXT(
    XrSession session,
    const XrHandTrackerCreateInfoEXT* createInfo,
    XrHandTrackerEXT* handTracker) {
    if (!createInfo || !handTracker) return XR_ERROR_VALIDATION_FAILURE;
    LayerSession* ls = nullptr;
    bool hand_enabled = false;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_sessions.find(session);
        if (it == g_sessions.end()) return XR_ERROR_HANDLE_INVALID;
        ls = it->second.get();
        hand_enabled = g_hand_shm.IsEnabled();
    }
    if (!hand_enabled && ls->inst && ls->inst->rt_ext_hand_tracking && ls->inst->next_create_hand_tracker) {
        return ls->inst->next_create_hand_tracker(session, createInfo, handTracker);
    }
    if (createInfo->hand != XR_HAND_LEFT_EXT && createInfo->hand != XR_HAND_RIGHT_EXT) {
        return XR_ERROR_VALIDATION_FAILURE;
    }
    const XrHandTrackerEXT handle = AllocSyntheticHandle<XrHandTrackerEXT>();
    {
        std::lock_guard<std::mutex> lk(g_lock);
        g_hand_trackers[handle] = HandTrackerInfo{ls, createInfo->hand};
    }
    *handTracker = handle;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL Hook_xrDestroyHandTrackerEXT(XrHandTrackerEXT handTracker) {
    PFN_xrDestroyHandTrackerEXT next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_hand_trackers.find(handTracker);
        if (it != g_hand_trackers.end()) {
            g_hand_trackers.erase(it);
            return XR_SUCCESS;
        }
        for (const auto& kv : g_instances) {
            if (kv.second->next_destroy_hand_tracker) {
                next_fn = kv.second->next_destroy_hand_tracker;
                break;
            }
        }
    }
    return next_fn ? next_fn(handTracker) : XR_ERROR_HANDLE_INVALID;
}

XrResult XRAPI_CALL Hook_xrLocateHandJointsEXT(
    XrHandTrackerEXT handTracker,
    const XrHandJointsLocateInfoEXT* locateInfo,
    XrHandJointLocationsEXT* locations) {
    if (!locateInfo || !locations) return XR_ERROR_VALIDATION_FAILURE;
    HandTrackerInfo info{};
    bool is_synthetic = false;
    PFN_xrLocateHandJointsEXT next_fn = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_hand_trackers.find(handTracker);
        if (it != g_hand_trackers.end()) {
            info = it->second;
            is_synthetic = true;
        } else {
            for (const auto& kv : g_instances) {
                if (kv.second->next_locate_hand_joints) {
                    next_fn = kv.second->next_locate_hand_joints;
                    break;
                }
            }
        }
    }
    if (!is_synthetic) {
        return next_fn ? next_fn(handTracker, locateInfo, locations) : XR_ERROR_HANDLE_INVALID;
    }

    locations->isActive = XR_FALSE;
    HandTrackingPacket pkt{};
    uint32_t enabled = 0;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        if (!g_hand_shm.ReadFresh(pkt, enabled) || enabled == 0) {
            return XR_SUCCESS;
        }
    }

    const PackedHandState& src_hand = (info.hand == XR_HAND_RIGHT_EXT) ? pkt.right : pkt.left;
    if ((src_hand.flags & kHandFlagActive) == 0) {
        return XR_SUCCESS;
    }

    XrPosef inv_base{{0.0f, 0.0f, 0.0f, 1.0f}, {0.0f, 0.0f, 0.0f}};
    bool apply_inv_base = false;
    XrSpace stage_space = XR_NULL_HANDLE;
    PFN_xrLocateSpace next_locate_space_fn = nullptr;
    bool need_stage_locate = false;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto rit = g_ref_spaces.find(locateInfo->baseSpace);
        const bool base_is_stage = (rit != g_ref_spaces.end() && rit->second.type == XR_REFERENCE_SPACE_TYPE_STAGE);
        if (base_is_stage) {
            // Base space is already STAGE (possibly with a poseInReferenceSpace offset).
            inv_base = InvPose(rit->second.pose);
            apply_inv_base = true;
        } else {
            // Non-STAGE base space (LOCAL, LOCAL_FLOOR, VIEW, or custom action space): locate the
            // session's internal STAGE space relative to baseSpace so joints map accurately even
            // in apps that never created their own STAGE reference space.
            LayerSession* ls = nullptr;
            if (info.session != nullptr) {
                for (const auto& kv : g_sessions) {
                    if (kv.second.get() == info.session) { ls = kv.second.get(); break; }
                }
            }
            if (!ls && rit != g_ref_spaces.end()) {
                auto sit = g_sessions.find(rit->second.session);
                if (sit != g_sessions.end()) ls = sit->second.get();
            }
            if (ls && ls->inst && ls->inst->next_locate_space) {
                next_locate_space_fn = ls->inst->next_locate_space;
                if (ls->stage_space != XR_NULL_HANDLE) {
                    stage_space = ls->stage_space;
                } else {
                    for (const auto& kv : g_ref_spaces) {
                        if (kv.second.session == ls->handle && kv.second.type == XR_REFERENCE_SPACE_TYPE_STAGE) {
                            stage_space = kv.first;
                            break;
                        }
                    }
                }
                need_stage_locate = (stage_space != XR_NULL_HANDLE);
            }
            if (!need_stage_locate && rit != g_ref_spaces.end()) {
                inv_base = InvPose(rit->second.pose);
                apply_inv_base = true;
            }
        }
    }
    if (need_stage_locate && next_locate_space_fn) {
        XrSpaceLocation loc{};
        loc.type = XR_TYPE_SPACE_LOCATION;
        const XrResult lres = next_locate_space_fn(stage_space, locateInfo->baseSpace, locateInfo->time, &loc);
        if (XR_SUCCEEDED(lres) &&
            (loc.locationFlags & XR_SPACE_LOCATION_POSITION_VALID_BIT) != 0 &&
            (loc.locationFlags & XR_SPACE_LOCATION_ORIENTATION_VALID_BIT) != 0) {
            inv_base = loc.pose;
            apply_inv_base = true;
        }
    }

    const uint32_t count = std::min<uint32_t>(locations->jointCount, kHandJointCount);
    if (locations->jointLocations && count > 0) {
        for (uint32_t i = 0; i < count; ++i) {
            const PackedHandJoint& pj = src_hand.joints[i];
            float qx = static_cast<float>(pj.qx) / 32767.0f;
            float qy = static_cast<float>(pj.qy) / 32767.0f;
            float qz = static_cast<float>(pj.qz) / 32767.0f;
            float qw = static_cast<float>(pj.qw) / 32767.0f;
            const float n = std::sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
            if (n > 1e-5f) {
                qx /= n; qy /= n; qz /= n; qw /= n;
            } else {
                qx = 0.0f; qy = 0.0f; qz = 0.0f; qw = 1.0f;
            }

            XrPosef pose{{qx, qy, qz, qw}, {pj.px, pj.py, pj.pz}};
            if (apply_inv_base) {
                pose = MulPose(inv_base, pose);
            }

            XrSpaceLocationFlags loc_flags = 0;
            if (pj.flags & kJointOrientationValid) loc_flags |= XR_SPACE_LOCATION_ORIENTATION_VALID_BIT;
            if (pj.flags & kJointPositionValid) loc_flags |= XR_SPACE_LOCATION_POSITION_VALID_BIT;
            if (pj.flags & kJointOrientationTracked) loc_flags |= XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
            if (pj.flags & kJointPositionTracked) loc_flags |= XR_SPACE_LOCATION_POSITION_TRACKED_BIT;

            locations->jointLocations[i].locationFlags = loc_flags;
            locations->jointLocations[i].pose = pose;
            locations->jointLocations[i].radius = static_cast<float>(pj.radius_mm) * 0.001f;
        }
    }
    locations->isActive = XR_TRUE;
    return XR_SUCCESS;
}

XrResult XRAPI_CALL PyrolinkXrGetInstanceProcAddr(
    XrInstance instance, const char* name, PFN_xrVoidFunction* function) {
    if (!name || !function) return XR_ERROR_VALIDATION_FAILURE;
    *function = nullptr;

    LayerInstance* inst = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_lock);
        auto it = g_instances.find(instance);
        if (it != g_instances.end()) inst = it->second.get();
    }

    if (std::strcmp(name, "xrDestroyInstance") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrDestroyInstance); return XR_SUCCESS; }
    if (std::strcmp(name, "xrGetSystemProperties") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrGetSystemProperties); return XR_SUCCESS; }
    if (std::strcmp(name, "xrCreateSession") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrCreateSession); return XR_SUCCESS; }
    if (std::strcmp(name, "xrDestroySession") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrDestroySession); return XR_SUCCESS; }
    if (std::strcmp(name, "xrDestroyAction") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrDestroyAction); return XR_SUCCESS; }
    if (std::strcmp(name, "xrSuggestInteractionProfileBindings") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrSuggestInteractionProfileBindings); return XR_SUCCESS; }
    if (std::strcmp(name, "xrGetCurrentInteractionProfile") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrGetCurrentInteractionProfile); return XR_SUCCESS; }
    if (std::strcmp(name, "xrCreateActionSpace") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrCreateActionSpace); return XR_SUCCESS; }
    if (std::strcmp(name, "xrCreateReferenceSpace") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrCreateReferenceSpace); return XR_SUCCESS; }
    if (std::strcmp(name, "xrDestroySpace") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrDestroySpace); return XR_SUCCESS; }
    if (std::strcmp(name, "xrGetActionStatePose") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrGetActionStatePose); return XR_SUCCESS; }
    if (std::strcmp(name, "xrLocateSpace") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrLocateSpace); return XR_SUCCESS; }
    if (std::strcmp(name, "xrLocateViews") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrLocateViews); return XR_SUCCESS; }
    if (std::strcmp(name, "xrEndFrame") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrEndFrame); return XR_SUCCESS; }

    if (inst && inst->app_ext_fb_eye_social) {
        if (std::strcmp(name, "xrCreateEyeTrackerFB") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrCreateEyeTrackerFB); return XR_SUCCESS; }
        if (std::strcmp(name, "xrDestroyEyeTrackerFB") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrDestroyEyeTrackerFB); return XR_SUCCESS; }
        if (std::strcmp(name, "xrGetEyeGazesFB") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrGetEyeGazesFB); return XR_SUCCESS; }
    }
    if (inst && inst->app_ext_fb_face2) {
        if (std::strcmp(name, "xrCreateFaceTracker2FB") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrCreateFaceTracker2FB); return XR_SUCCESS; }
        if (std::strcmp(name, "xrDestroyFaceTracker2FB") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrDestroyFaceTracker2FB); return XR_SUCCESS; }
        if (std::strcmp(name, "xrGetFaceExpressionWeights2FB") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrGetFaceExpressionWeights2FB); return XR_SUCCESS; }
    }
    if (inst && inst->app_ext_fb_face1) {
        if (std::strcmp(name, "xrCreateFaceTrackerFB") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrCreateFaceTrackerFB); return XR_SUCCESS; }
        if (std::strcmp(name, "xrDestroyFaceTrackerFB") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrDestroyFaceTrackerFB); return XR_SUCCESS; }
        if (std::strcmp(name, "xrGetFaceExpressionWeightsFB") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrGetFaceExpressionWeightsFB); return XR_SUCCESS; }
    }
    if (inst && inst->app_ext_htc_facial) {
        if (std::strcmp(name, "xrCreateFacialTrackerHTC") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrCreateFacialTrackerHTC); return XR_SUCCESS; }
        if (std::strcmp(name, "xrDestroyFacialTrackerHTC") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrDestroyFacialTrackerHTC); return XR_SUCCESS; }
        if (std::strcmp(name, "xrGetFacialExpressionsHTC") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrGetFacialExpressionsHTC); return XR_SUCCESS; }
    }
    if (inst && inst->app_ext_hand_tracking) {
        if (std::strcmp(name, "xrCreateHandTrackerEXT") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrCreateHandTrackerEXT); return XR_SUCCESS; }
        if (std::strcmp(name, "xrDestroyHandTrackerEXT") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrDestroyHandTrackerEXT); return XR_SUCCESS; }
        if (std::strcmp(name, "xrLocateHandJointsEXT") == 0) { *function = reinterpret_cast<PFN_xrVoidFunction>(&Hook_xrLocateHandJointsEXT); return XR_SUCCESS; }
    }

    if (!inst || !inst->next_gipa) return XR_ERROR_HANDLE_INVALID;
    return inst->next_gipa(instance, name, function);
}

XrResult XRAPI_CALL PyrolinkXrCreateApiLayerInstance(
    const XrInstanceCreateInfo* info,
    const XrApiLayerCreateInfo* apiLayerInfo,
    XrInstance* instance) {
    if (!info || !apiLayerInfo || !apiLayerInfo->nextInfo || !instance) return XR_ERROR_VALIDATION_FAILURE;

    auto next_info = *apiLayerInfo->nextInfo;
    const PFN_xrGetInstanceProcAddr next_gipa = next_info.nextGetInstanceProcAddr;
    const PFN_xrCreateApiLayerInstance next_create = next_info.nextCreateApiLayerInstance;
    if (!next_gipa || !next_create) return XR_ERROR_INITIALIZATION_FAILED;

    bool rt_eye_gaze = false, rt_fb_eye = false, rt_fb_face2 = false, rt_fb_face1 = false, rt_htc = false, rt_hand = false;
    PFN_xrEnumerateInstanceExtensionProperties next_enum_ext = nullptr;
    if (next_gipa(XR_NULL_HANDLE, "xrEnumerateInstanceExtensionProperties",
                  reinterpret_cast<PFN_xrVoidFunction*>(&next_enum_ext)) == XR_SUCCESS && next_enum_ext) {
        uint32_t cnt = 0;
        if (next_enum_ext(nullptr, 0, &cnt, nullptr) == XR_SUCCESS && cnt > 0) {
            XrExtensionProperties ext_proto{};
            ext_proto.type = XR_TYPE_EXTENSION_PROPERTIES;
            std::vector<XrExtensionProperties> exts(cnt, ext_proto);
            if (next_enum_ext(nullptr, cnt, &cnt, exts.data()) == XR_SUCCESS) {
                for (uint32_t i = 0; i < cnt; i++) {
                    if (std::strcmp(exts[i].extensionName, XR_EXT_EYE_GAZE_INTERACTION_EXTENSION_NAME) == 0) rt_eye_gaze = true;
                    else if (std::strcmp(exts[i].extensionName, XR_FB_EYE_TRACKING_SOCIAL_EXTENSION_NAME) == 0) rt_fb_eye = true;
                    else if (std::strcmp(exts[i].extensionName, XR_FB_FACE_TRACKING2_EXTENSION_NAME) == 0) rt_fb_face2 = true;
                    else if (std::strcmp(exts[i].extensionName, XR_FB_FACE_TRACKING_EXTENSION_NAME) == 0) rt_fb_face1 = true;
                    else if (std::strcmp(exts[i].extensionName, XR_HTC_FACIAL_TRACKING_EXTENSION_NAME) == 0) rt_htc = true;
                    else if (std::strcmp(exts[i].extensionName, XR_EXT_HAND_TRACKING_EXTENSION_NAME) == 0) rt_hand = true;
                }
            }
        }
    }

    auto inst = std::make_unique<LayerInstance>();
    inst->next_gipa = next_gipa;
    inst->rt_ext_eye_gaze = rt_eye_gaze;
    inst->rt_ext_fb_eye_social = rt_fb_eye;
    inst->rt_ext_fb_face2 = rt_fb_face2;
    inst->rt_ext_fb_face1 = rt_fb_face1;
    inst->rt_ext_htc_facial = rt_htc;
    inst->rt_ext_hand_tracking = rt_hand;

    std::vector<const char*> forwarded_exts;
    forwarded_exts.reserve(info->enabledExtensionCount);
    for (uint32_t i = 0; i < info->enabledExtensionCount; i++) {
        const char* ext = info->enabledExtensionNames[i];
        if (!ext) continue;
        if (std::strcmp(ext, XR_EXT_EYE_GAZE_INTERACTION_EXTENSION_NAME) == 0) {
            inst->app_ext_eye_gaze = true;
            if (!rt_eye_gaze) continue;
        } else if (std::strcmp(ext, XR_FB_EYE_TRACKING_SOCIAL_EXTENSION_NAME) == 0) {
            inst->app_ext_fb_eye_social = true;
            if (!rt_fb_eye) continue;
        } else if (std::strcmp(ext, XR_FB_FACE_TRACKING2_EXTENSION_NAME) == 0) {
            inst->app_ext_fb_face2 = true;
            if (!rt_fb_face2) continue;
        } else if (std::strcmp(ext, XR_FB_FACE_TRACKING_EXTENSION_NAME) == 0) {
            inst->app_ext_fb_face1 = true;
            if (!rt_fb_face1) continue;
        } else if (std::strcmp(ext, XR_HTC_FACIAL_TRACKING_EXTENSION_NAME) == 0) {
            inst->app_ext_htc_facial = true;
            if (!rt_htc) continue;
        } else if (std::strcmp(ext, XR_EXT_HAND_TRACKING_EXTENSION_NAME) == 0) {
            inst->app_ext_hand_tracking = true;
            if (!rt_hand) continue;
        }
        forwarded_exts.push_back(ext);
    }

    XrInstanceCreateInfo modified_info = *info;
    modified_info.enabledExtensionCount = (uint32_t)forwarded_exts.size();
    modified_info.enabledExtensionNames = forwarded_exts.data();

    XrApiLayerCreateInfo modified_layer_info = *apiLayerInfo;
    modified_layer_info.nextInfo = next_info.next;

    const XrResult r = next_create(&modified_info, &modified_layer_info, instance);
    if (XR_FAILED(r)) return r;

    inst->handle = *instance;
    auto load = [&](const char* fn_name, void** fn) {
        next_gipa(*instance, fn_name, reinterpret_cast<PFN_xrVoidFunction*>(fn));
    };
    load("xrDestroyInstance", (void**)&inst->next_destroy_instance);
    load("xrGetSystemProperties", (void**)&inst->next_get_system_properties);
    load("xrCreateSession", (void**)&inst->next_create_session);
    load("xrDestroySession", (void**)&inst->next_destroy_session);
    load("xrCreateAction", (void**)&inst->next_create_action);
    load("xrDestroyAction", (void**)&inst->next_destroy_action);
    load("xrSuggestInteractionProfileBindings", (void**)&inst->next_suggest_bindings);
    load("xrGetCurrentInteractionProfile", (void**)&inst->next_get_current_interaction_profile);
    load("xrCreateActionSpace", (void**)&inst->next_create_action_space);
    load("xrDestroySpace", (void**)&inst->next_destroy_space);
    load("xrGetActionStatePose", (void**)&inst->next_get_action_state_pose);
    load("xrLocateSpace", (void**)&inst->next_locate_space);
    load("xrCreateReferenceSpace", (void**)&inst->next_create_reference_space);
    load("xrLocateViews", (void**)&inst->next_locate_views);
    load("xrEndFrame", (void**)&inst->next_end_frame);
    load("xrStringToPath", (void**)&inst->next_string_to_path);
    load("xrPathToString", (void**)&inst->next_path_to_string);
    if (rt_fb_eye) {
        load("xrCreateEyeTrackerFB", (void**)&inst->next_create_eye_tracker_fb);
        load("xrDestroyEyeTrackerFB", (void**)&inst->next_destroy_eye_tracker_fb);
        load("xrGetEyeGazesFB", (void**)&inst->next_get_eye_gazes_fb);
    }
    if (rt_fb_face2) {
        load("xrCreateFaceTracker2FB", (void**)&inst->next_create_face_tracker2_fb);
        load("xrDestroyFaceTracker2FB", (void**)&inst->next_destroy_face_tracker2_fb);
        load("xrGetFaceExpressionWeights2FB", (void**)&inst->next_get_face_weights2_fb);
    }
    if (rt_fb_face1) {
        load("xrCreateFaceTrackerFB", (void**)&inst->next_create_face_tracker1_fb);
        load("xrDestroyFaceTrackerFB", (void**)&inst->next_destroy_face_tracker1_fb);
        load("xrGetFaceExpressionWeightsFB", (void**)&inst->next_get_face_weights1_fb);
    }
    if (rt_htc) {
        load("xrCreateFacialTrackerHTC", (void**)&inst->next_create_facial_tracker_htc);
        load("xrDestroyFacialTrackerHTC", (void**)&inst->next_destroy_facial_tracker_htc);
        load("xrGetFacialExpressionsHTC", (void**)&inst->next_get_facial_expressions_htc);
    }
    if (rt_hand) {
        load("xrCreateHandTrackerEXT", (void**)&inst->next_create_hand_tracker);
        load("xrDestroyHandTrackerEXT", (void**)&inst->next_destroy_hand_tracker);
        load("xrLocateHandJointsEXT", (void**)&inst->next_locate_hand_joints);
    }

    {
        char init_msg[256];
        std::snprintf(
            init_msg, sizeof(init_msg),
            "layer init: app(eye=%d fbEye=%d fbFace2=%d fbFace1=%d htc=%d hand=%d) "
            "rt(eye=%d fbEye=%d fbFace2=%d fbFace1=%d htc=%d hand=%d)",
            (int)inst->app_ext_eye_gaze, (int)inst->app_ext_fb_eye_social,
            (int)inst->app_ext_fb_face2, (int)inst->app_ext_fb_face1,
            (int)inst->app_ext_htc_facial, (int)inst->app_ext_hand_tracking,
            (int)rt_eye_gaze, (int)rt_fb_eye, (int)rt_fb_face2,
            (int)rt_fb_face1, (int)rt_htc, (int)rt_hand);
        WriteXrLog(init_msg);
    }

    std::lock_guard<std::mutex> lk(g_lock);
    g_instances[*instance] = std::move(inst);
    return XR_SUCCESS;
}

} // namespace

extern "C" {

#ifdef _WIN32
#define PYROLINKVR_XR_EXPORT __declspec(dllexport)
#else
#define PYROLINKVR_XR_EXPORT __attribute__((visibility("default")))
#endif

PYROLINKVR_XR_EXPORT XrResult XRAPI_CALL xrNegotiateLoaderApiLayerInterface(
    const XrNegotiateLoaderInfo* loaderInfo,
    const char* /*layerName*/,
    XrNegotiateApiLayerRequest* apiLayerRequest) {
    if (!loaderInfo || !apiLayerRequest) return XR_ERROR_INITIALIZATION_FAILED;
    if (loaderInfo->structType != XR_LOADER_INTERFACE_STRUCT_LOADER_INFO ||
        loaderInfo->structVersion != XR_LOADER_INFO_STRUCT_VERSION ||
        loaderInfo->structSize != sizeof(XrNegotiateLoaderInfo)) {
        return XR_ERROR_INITIALIZATION_FAILED;
    }
    if (apiLayerRequest->structType != XR_LOADER_INTERFACE_STRUCT_API_LAYER_REQUEST ||
        apiLayerRequest->structVersion != XR_API_LAYER_INFO_STRUCT_VERSION ||
        apiLayerRequest->structSize != sizeof(XrNegotiateApiLayerRequest)) {
        return XR_ERROR_INITIALIZATION_FAILED;
    }
    if (loaderInfo->minInterfaceVersion > XR_CURRENT_LOADER_API_LAYER_VERSION ||
        loaderInfo->maxInterfaceVersion < XR_CURRENT_LOADER_API_LAYER_VERSION) {
        return XR_ERROR_INITIALIZATION_FAILED;
    }

    apiLayerRequest->layerInterfaceVersion = XR_CURRENT_LOADER_API_LAYER_VERSION;
    apiLayerRequest->layerApiVersion = XR_API_VERSION_1_0;
    apiLayerRequest->getInstanceProcAddr = &PyrolinkXrGetInstanceProcAddr;
    apiLayerRequest->createApiLayerInstance = &PyrolinkXrCreateApiLayerInstance;
    return XR_SUCCESS;
}

} // extern "C"
