#include "lighthouse_finger_overlay.h"

#include "openvr_hand_skeleton_ref.h"
#include "vr_log.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <cstring>
#include <map>
#include <mutex>
#include <set>
#include <sstream>
#include <string>
#include <vector>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#else
#include <sys/mman.h>
#include <unistd.h>
#endif

namespace pyrolinkvr::bridge {
namespace {

// Exact vtable slot indices for vr::IVRDriverInput (IVRDriverInput_004) verified in openvr_driver.h:
//   0: CreateBooleanComponent
//   1: UpdateBooleanComponent
//   2: CreateScalarComponent
//   3: UpdateScalarComponent
//   4: CreateHapticComponent
//   5: CreateSkeletonComponent
//   6: UpdateSkeletonComponent
constexpr size_t kCreateBooleanVTableIndex = 0;
constexpr size_t kUpdateBooleanVTableIndex = 1;
constexpr size_t kCreateScalarVTableIndex = 2;
constexpr size_t kUpdateScalarVTableIndex = 3;
constexpr size_t kCreateSkeletonVTableIndex = 5;
constexpr size_t kUpdateSkeletonVTableIndex = 6;
constexpr size_t kVTableSpanSlots = 7;
constexpr size_t kTrackedDeviceAddedVTableIndex = 0;
constexpr size_t kPollNextEventVTableIndex = 5;
constexpr size_t kHostVTableSpanSlots = 6;
constexpr size_t kDriverActivateVTableIndex = 0;
constexpr uint64_t kOpticalFreshnessUs = 150000ULL; // 150 ms
constexpr uint64_t kDeviceScanIntervalUs = 500000ULL; // 500 ms

using TrackedDeviceAddedFn = bool (*)(
    vr::IVRServerDriverHost* self,
    const char* pchDeviceSerialNumber,
    vr::ETrackedDeviceClass eDeviceClass,
    vr::ITrackedDeviceServerDriver* pDriver);

using PollNextEventFn = bool (*)(
    vr::IVRServerDriverHost* self,
    vr::VREvent_t* pEvent,
    uint32_t uncbVREvent);

using DriverActivateFn = vr::EVRInitError (*)(
    vr::ITrackedDeviceServerDriver* self,
    uint32_t unObjectId);

using CreateBooleanFn = vr::EVRInputError (*)(
    vr::IVRDriverInput* self,
    vr::PropertyContainerHandle_t ulContainer,
    const char* pchName,
    vr::VRInputComponentHandle_t* pHandle);

using UpdateBooleanFn = vr::EVRInputError (*)(
    vr::IVRDriverInput* self,
    vr::VRInputComponentHandle_t ulComponent,
    bool bNewValue,
    double fTimeOffset);

using CreateScalarFn = vr::EVRInputError (*)(
    vr::IVRDriverInput* self,
    vr::PropertyContainerHandle_t ulContainer,
    const char* pchName,
    vr::VRInputComponentHandle_t* pHandle,
    vr::EVRScalarType eType,
    vr::EVRScalarUnits eUnits);

using UpdateScalarFn = vr::EVRInputError (*)(
    vr::IVRDriverInput* self,
    vr::VRInputComponentHandle_t ulComponent,
    float fNewValue,
    double fTimeOffset);

using CreateSkeletonFn = vr::EVRInputError (*)(
    vr::IVRDriverInput* self,
    vr::PropertyContainerHandle_t ulContainer,
    const char* pchName,
    const char* pchSkeletonPath,
    const char* pchBasePosePath,
    vr::EVRSkeletalTrackingLevel eSkeletalTrackingLevel,
    const vr::VRBoneTransform_t* pGripLimitTransforms,
    uint32_t unGripLimitTransformCount,
    vr::VRInputComponentHandle_t* pHandle);

using UpdateSkeletonFn = vr::EVRInputError (*)(
    vr::IVRDriverInput* self,
    vr::VRInputComponentHandle_t ulComponent,
    vr::EVRSkeletalMotionRange eMotionRange,
    const vr::VRBoneTransform_t* pTransforms,
    uint32_t unTransformCount);

struct OpticalHandSlot {
    std::array<vr::VRBoneTransform_t, 31> bones{};
    uint64_t timestamp_us = 0;
    bool valid = false;
    uint64_t last_update_us = 0;
};

struct DriverInputVTableOriginals {
    CreateBooleanFn orig_create_boolean = nullptr;
    UpdateBooleanFn orig_update_boolean = nullptr;
    CreateScalarFn orig_create_scalar = nullptr;
    UpdateScalarFn orig_update_scalar = nullptr;
    CreateSkeletonFn orig_create_skeleton = nullptr;
    UpdateSkeletonFn orig_update_skeleton = nullptr;
};

struct HostVTableOriginals {
    TrackedDeviceAddedFn orig_tracked_device_added = nullptr;
    PollNextEventFn orig_poll_next_event = nullptr;
};

struct OverlayState {
    std::mutex mu;
    bool hook_installed = false;
    vr::IVRDriverInput* driver_input = nullptr;
    void** vtable = nullptr;
    CreateBooleanFn orig_create_boolean = nullptr;
    UpdateBooleanFn orig_update_boolean = nullptr;
    CreateScalarFn orig_create_scalar = nullptr;
    UpdateScalarFn orig_update_scalar = nullptr;
    CreateSkeletonFn orig_create_skeleton = nullptr;
    UpdateSkeletonFn orig_update_skeleton = nullptr;
    std::map<void**, DriverInputVTableOriginals> hooked_input_vtables;
    int logged_external_comp_count = 0;

    struct SensorBinding {
        int side = -1;
        FingerSensorTarget target = FingerSensorTarget::None;
        bool bool_val = false;
        float scalar_val = 0.0f;
    };
    struct PendingSensor {
        vr::VRInputComponentHandle_t handle = vr::k_ulInvalidInputComponentHandle;
        std::string name;
        bool is_scalar = false;
    };
    std::map<vr::VRInputComponentHandle_t, SensorBinding> sensor_bindings;
    std::map<vr::PropertyContainerHandle_t, std::vector<PendingSensor>> pending_sensors;

    bool host_hook_installed = false;
    vr::IVRServerDriverHost* driver_host = nullptr;
    void** host_vtable = nullptr;
    TrackedDeviceAddedFn orig_tracked_device_added = nullptr;
    PollNextEventFn orig_poll_next_event = nullptr;
    std::map<void**, HostVTableOriginals> hooked_host_vtables;
    std::map<void**, DriverActivateFn> hooked_driver_vtables;
    std::map<vr::ITrackedDeviceServerDriver*, std::string> pending_driver_serials;

    std::atomic<bool> enabled{false};
    std::atomic<int> external_haptics_strength_pct{100};
    std::atomic<bool> external_controller_present[2]{{false}, {false}};
    LighthouseHandSlot hands[2]{}; // 0 = left, 1 = right
    std::atomic<vr::VRInputComponentHandle_t> lighthouse_left_handle{vr::k_ulInvalidInputComponentHandle};
    std::atomic<vr::VRInputComponentHandle_t> lighthouse_right_handle{vr::k_ulInvalidInputComponentHandle};
    std::set<vr::PropertyContainerHandle_t> own_containers;
    std::set<vr::VRInputComponentHandle_t> own_haptic_handles;
    bool logged_left_attach = false;
    bool logged_right_attach = false;
    bool logged_external_haptics = false;
    uint64_t last_device_scan_us = 0;
    OpticalHandSlot optical[2]{}; // 0 = left, 1 = right
};

OverlayState& GetState() {
    static OverlayState s;
    return s;
}

uint64_t NowSteadyUs() {
    using namespace std::chrono;
    return static_cast<uint64_t>(
        duration_cast<microseconds>(steady_clock::now().time_since_epoch()).count());
}

void ReadContainerStringProp(
    vr::PropertyContainerHandle_t container,
    vr::ETrackedDeviceProperty prop,
    char* out_buf,
    size_t out_cap) {
    if (out_buf == nullptr || out_cap == 0) return;
    out_buf[0] = '\0';
    if (vr::VRProperties() == nullptr || container == vr::k_ulInvalidPropertyContainer) return;
    vr::ETrackedPropertyError perr = vr::TrackedProp_Success;
    const uint32_t written = vr::VRProperties()->GetStringProperty(
        container, prop, out_buf, static_cast<uint32_t>(out_cap), &perr);
    if (perr != vr::TrackedProp_Success || written == 0) {
        out_buf[0] = '\0';
        return;
    }
    out_buf[out_cap - 1] = '\0';
}

bool SetVTableWritableSpan(void** base_slot, size_t slot_count, bool writable, unsigned long* old_prot) {
#ifdef _WIN32
    DWORD new_prot = writable ? PAGE_READWRITE : static_cast<DWORD>(*old_prot);
    DWORD prev = 0;
    if (!VirtualProtect(base_slot, sizeof(void*) * slot_count, new_prot, &prev)) {
        return false;
    }
    if (writable && old_prot != nullptr) {
        *old_prot = static_cast<unsigned long>(prev);
    }
    return true;
#else
    (void)old_prot;
    const long page_size = sysconf(_SC_PAGESIZE);
    if (page_size <= 0) return false;
    const uintptr_t addr = reinterpret_cast<uintptr_t>(base_slot);
    const uintptr_t page_start = addr & ~(static_cast<uintptr_t>(page_size) - 1);
    const size_t span = (addr + sizeof(void*) * slot_count) - page_start;
    const int prot = writable ? (PROT_READ | PROT_WRITE) : PROT_READ;
    return mprotect(reinterpret_cast<void*>(page_start), span, prot) == 0;
#endif
}

bool SetVTableWritable(void** base_slot, bool writable, unsigned long* old_prot) {
    return SetVTableWritableSpan(base_slot, kVTableSpanSlots, writable, old_prot);
}

bool IsFiniteFloat(float v) {
    return std::isfinite(v);
}

vr::HmdQuaternionf_t NormalizedShortestNlerp(
    const vr::HmdQuaternionf_t& a,
    const vr::HmdQuaternionf_t& b,
    float t) {
    float bw = b.w, bx = b.x, by = b.y, bz = b.z;
    const float dot = a.w * bw + a.x * bx + a.y * by + a.z * bz;
    if (dot < 0.0f) {
        bw = -bw;
        bx = -bx;
        by = -by;
        bz = -bz;
    }
    float w = a.w + (bw - a.w) * t;
    float x = a.x + (bx - a.x) * t;
    float y = a.y + (by - a.y) * t;
    float z = a.z + (bz - a.z) * t;
    if (!IsFiniteFloat(w) || !IsFiniteFloat(x) || !IsFiniteFloat(y) || !IsFiniteFloat(z)) {
        return a;
    }
    const float len2 = w * w + x * x + y * y + z * z;
    if (len2 < 1e-10f) {
        return {1.0f, 0.0f, 0.0f, 0.0f};
    }
    const float inv = 1.0f / std::sqrt(len2);
    return {w * inv, x * inv, y * inv, z * inv};
}

constexpr int kSteamVrParentBone[26] = {
    -1, 0,
    1, 2, 3, 4,
    1, 6, 7, 8, 9,
    1, 11, 12, 13, 14,
    1, 16, 17, 18, 19,
    1, 21, 22, 23, 24,
};

// Returns true ONLY for the 15 articulating finger joints (thumb 2..4, index 7..9,
// middle 12..14, ring 17..19, pinky 22..24). Keeps root/wrist (0..1), rigid palm
// metacarpals (6, 11, 16, 21), and leaf tip ends (5, 10, 15, 20, 25) locked to the
// controller skeleton so optical noise cannot squash or twist the palm.
bool IsArticulatingFingerJoint(uint32_t bone_idx) {
    switch (bone_idx) {
        case 2: case 3: case 4:
        case 7: case 8: case 9:
        case 12: case 13: case 14:
        case 17: case 18: case 19:
        case 22: case 23: case 24:
            return true;
        default:
            return false;
    }
}

vr::HmdQuaternionf_t QuatMul(const vr::HmdQuaternionf_t& a, const vr::HmdQuaternionf_t& b) {
    return {
        a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z,
        a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
        a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
        a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
    };
}

void QuatRotateVec3(const vr::HmdQuaternionf_t& q, const float v[3], float out[3]) {
    const float tx = 2.0f * (q.y * v[2] - q.z * v[1]);
    const float ty = 2.0f * (q.z * v[0] - q.x * v[2]);
    const float tz = 2.0f * (q.x * v[1] - q.y * v[0]);
    out[0] = v[0] + q.w * tx + (q.y * tz - q.z * ty);
    out[1] = v[1] + q.w * ty + (q.z * tx - q.x * tz);
    out[2] = v[2] + q.w * tz + (q.x * ty - q.y * tx);
}

// Recomputes OpenVR aux tip bones[26..30] via forward kinematics from controller-anchored
// bones[0..25] so aux distal transforms always stay locked to the controller.
void PopulateAuxTipBonesFromFk(vr::VRBoneTransform_t bones[31]) {
    static constexpr int kDistalBone[5] = {4, 9, 14, 19, 24};
    vr::HmdQuaternionf_t world_q[26]{};
    float world_p[26][3]{};
    world_q[0] = {1.0f, 0.0f, 0.0f, 0.0f};
    for (int i = 1; i < 26; ++i) {
        const int p = kSteamVrParentBone[i];
        const float lp[3] = {
            IsFiniteFloat(bones[i].position.v[0]) ? bones[i].position.v[0] : 0.0f,
            IsFiniteFloat(bones[i].position.v[1]) ? bones[i].position.v[1] : 0.0f,
            IsFiniteFloat(bones[i].position.v[2]) ? bones[i].position.v[2] : 0.0f,
        };
        float rp[3]{};
        QuatRotateVec3(world_q[p], lp, rp);
        world_p[i][0] = world_p[p][0] + rp[0];
        world_p[i][1] = world_p[p][1] + rp[1];
        world_p[i][2] = world_p[p][2] + rp[2];
        world_q[i] = QuatMul(world_q[p], bones[i].orientation);
        const float len2 =
            world_q[i].w * world_q[i].w + world_q[i].x * world_q[i].x +
            world_q[i].y * world_q[i].y + world_q[i].z * world_q[i].z;
        if (IsFiniteFloat(len2) && len2 > 1e-10f) {
            const float inv = 1.0f / std::sqrt(len2);
            world_q[i] = {world_q[i].w * inv, world_q[i].x * inv, world_q[i].y * inv, world_q[i].z * inv};
        } else {
            world_q[i] = {1.0f, 0.0f, 0.0f, 0.0f};
        }
    }
    for (int f = 0; f < 5; ++f) {
        const int d = kDistalBone[f];
        bones[26 + f].orientation = world_q[d];
        bones[26 + f].position = {world_p[d][0], world_p[d][1], world_p[d][2], 1.0f};
    }
}

int ResolveControllerHandSide(vr::PropertyContainerHandle_t container, const char* comp_name) {
    if (vr::VRProperties() != nullptr && container != vr::k_ulInvalidPropertyContainer) {
        vr::ETrackedPropertyError perr = vr::TrackedProp_Success;
        const int32_t role = vr::VRProperties()->GetInt32Property(
            container, vr::Prop_ControllerRoleHint_Int32, &perr);
        if (perr == vr::TrackedProp_Success) {
            if (role == vr::TrackedControllerRole_LeftHand) return 0;
            if (role == vr::TrackedControllerRole_RightHand) return 1;
        }
        char render_model[128] = {};
        ReadContainerStringProp(container, vr::Prop_RenderModelName_String, render_model, sizeof(render_model));
        if (std::strstr(render_model, "_left") != nullptr) return 0;
        if (std::strstr(render_model, "_right") != nullptr) return 1;
        char ctrl_type[128] = {};
        ReadContainerStringProp(container, vr::Prop_ControllerType_String, ctrl_type, sizeof(ctrl_type));
        if (std::strstr(ctrl_type, "_left") != nullptr) return 0;
        if (std::strstr(ctrl_type, "_right") != nullptr) return 1;
    }
    if (comp_name != nullptr) {
        if (std::strstr(comp_name, "/skeleton/hand/left") != nullptr ||
            std::strstr(comp_name, "/input/skeleton/left") != nullptr) {
            return 0;
        }
        if (std::strstr(comp_name, "/skeleton/hand/right") != nullptr ||
            std::strstr(comp_name, "/input/skeleton/right") != nullptr) {
            return 1;
        }
    }
    return -1;
}

int ObserveControllerContainer(vr::PropertyContainerHandle_t container, const char* comp_name) {
    if (container == vr::k_ulInvalidPropertyContainer) {
        return -1;
    }
    OverlayState& st = GetState();
    {
        std::lock_guard<std::mutex> lock(st.mu);
        if (st.own_containers.find(container) != st.own_containers.end()) {
            return -1;
        }
    }

    char tracking_system[64] = {};
    char serial[64] = {};
    ReadContainerStringProp(container, vr::Prop_TrackingSystemName_String, tracking_system, sizeof(tracking_system));
    ReadContainerStringProp(container, vr::Prop_SerialNumber_String, serial, sizeof(serial));
    if (!IsExternalControllerIdentity(tracking_system, serial)) {
        std::lock_guard<std::mutex> lock(st.mu);
        st.own_containers.insert(container);
        return -1;
    }

    const int side = ResolveControllerHandSide(container, comp_name);
    if (side < 0) {
        return -1;
    }

    int discovered_side = -1;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        if (st.own_containers.find(container) != st.own_containers.end()) {
            return -1;
        }
        LighthouseHandSlot& slot = st.hands[side];
        if (slot.container == vr::k_ulInvalidPropertyContainer) {
            slot.container = container;
            std::strncpy(slot.serial, serial, sizeof(slot.serial) - 1);
            slot.serial[sizeof(slot.serial) - 1] = '\0';
            st.external_controller_present[side].store(true, std::memory_order_release);
            if (!slot.logged_discovered) {
                slot.logged_discovered = true;
                discovered_side = side;
            }
        }
    }
    if (discovered_side >= 0) {
        std::ostringstream msg;
        msg << "pyrolinkvr: lighthouse-fingers discovered "
            << (discovered_side == 0 ? "left" : "right")
            << " controller serial=" << (serial[0] ? serial : "<unknown>")
            << " system=" << (tracking_system[0] ? tracking_system : "<unknown>")
            << " container=" << static_cast<unsigned long long>(container);
        log(msg.str());
    }

    // Bind any capacitive/analog sensors that driver_lighthouse created on this container
    // before Prop_ControllerRoleHint_Int32 / render model properties were populated.
    std::vector<OverlayState::PendingSensor> flushed;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        auto pit = st.pending_sensors.find(container);
        if (pit != st.pending_sensors.end()) {
            flushed = std::move(pit->second);
            st.pending_sensors.erase(pit);
        }
    }
    if (!flushed.empty()) {
        size_t bound_count = 0;
        std::string first_name;
        bool log_first = false;
        {
            std::lock_guard<std::mutex> lock(st.mu);
            for (const auto& ps : flushed) {
                const FingerSensorTarget target = ClassifyFingerSensorPath(ps.name.c_str(), ps.is_scalar);
                if (target == FingerSensorTarget::None) continue;
                st.sensor_bindings[ps.handle] = {side, target, false, 0.0f};
                if (first_name.empty()) first_name = ps.name;
                ++bound_count;
            }
            if (bound_count > 0 && !st.hands[side].logged_first_capacitive_sensor) {
                st.hands[side].logged_first_capacitive_sensor = true;
                log_first = true;
            }
        }
        if (log_first) {
            std::ostringstream smsg;
            smsg << "pyrolinkvr: lighthouse-fingers capacitive sensor priority active for "
                 << (side == 1 ? "right" : "left")
                 << " (deferred bind: " << bound_count << " sensors, first=" << first_name << ")";
            log(smsg.str());
        }
    }
    return side;
}

vr::VRInputComponentHandle_t CreateSyntheticSkeletonForSlot(int side) {
    OverlayState& st = GetState();
    const bool is_right = (side == 1);
    vr::PropertyContainerHandle_t container = vr::k_ulInvalidPropertyContainer;
    char serial_copy[64] = {};
    vr::IVRDriverInput* driver_input = nullptr;
    CreateSkeletonFn orig_create = nullptr;

    {
        std::lock_guard<std::mutex> lock(st.mu);
        if (!st.hook_installed || st.driver_input == nullptr || st.orig_create_skeleton == nullptr) {
            return vr::k_ulInvalidInputComponentHandle;
        }
        LighthouseHandSlot& h = st.hands[side];
        if (h.container == vr::k_ulInvalidPropertyContainer || h.driver_owns_skeleton || h.synthetic_created) {
            return h.skeleton_handle;
        }
        h.synthetic_created = true;
        container = h.container;
        driver_input = st.driver_input;
        orig_create = st.orig_create_skeleton;
        std::strncpy(serial_copy, h.serial, sizeof(serial_copy) - 1);
        serial_copy[sizeof(serial_copy) - 1] = '\0';
    }

    vr::VRBoneTransform_t base_pose[31]{};
    BuildNeutralControllerSkeleton(is_right, base_pose);
    vr::VRInputComponentHandle_t created = vr::k_ulInvalidInputComponentHandle;
    const vr::EVRInputError err = orig_create(
        driver_input,
        container,
        is_right ? "/input/skeleton/right" : "/input/skeleton/left",
        is_right ? "/skeleton/hand/right" : "/skeleton/hand/left",
        "/pose/raw",
        vr::VRSkeletalTracking_Partial,
        base_pose,
        31,
        &created);
    {
        std::lock_guard<std::mutex> lock(st.mu);
        if (err == vr::VRInputError_None && created != vr::k_ulInvalidInputComponentHandle) {
            st.hands[side].skeleton_handle = created;
        }
    }
    std::ostringstream msg;
    msg << "pyrolinkvr: lighthouse-fingers created synthetic skeleton for "
        << (is_right ? "right" : "left")
        << " (serial=" << (serial_copy[0] ? serial_copy : "<unknown>")
        << ", container=" << static_cast<unsigned long long>(container)
        << ", handle=" << static_cast<unsigned long long>(created)
        << ", err=" << static_cast<int>(err) << ")";
    log(msg.str());
    return created;
}

bool SetVTableWritableSpan(void** vtable, size_t slot_count, bool writable, unsigned long* old_prot);

vr::EVRInitError Hook_TrackedDeviceActivate(
    vr::ITrackedDeviceServerDriver* self,
    uint32_t unObjectId) {
    OverlayState& st = GetState();
    DriverActivateFn orig = nullptr;
    std::string tracked_serial;
    bool is_pending_controller = false;
    void** drv_vtable = (self != nullptr) ? *reinterpret_cast<void***>(self) : nullptr;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        auto it = st.hooked_driver_vtables.find(drv_vtable);
        if (it != st.hooked_driver_vtables.end()) {
            orig = it->second;
        }
        auto sit = st.pending_driver_serials.find(self);
        if (sit != st.pending_driver_serials.end()) {
            tracked_serial = sit->second;
            is_pending_controller = true;
        }
    }
    if (!orig) {
        return vr::VRInitError_Driver_Failed;
    }

    // Let the external driver (e.g. driver_lighthouse) complete its own Activate() first
    // so all controller properties and native boolean/scalar components are populated.
    const vr::EVRInitError err = orig(self, unObjectId);
    if (err != vr::VRInitError_None || !st.enabled.load(std::memory_order_acquire) ||
        vr::VRProperties() == nullptr) {
        return err;
    }

    const vr::PropertyContainerHandle_t c =
        vr::VRProperties()->TrackedDeviceToPropertyContainer(unObjectId);
    if (c == vr::k_ulInvalidPropertyContainer) {
        return err;
    }

    vr::ETrackedPropertyError perr = vr::TrackedProp_Success;
    const int32_t dev_class = vr::VRProperties()->GetInt32Property(c, vr::Prop_DeviceClass_Int32, &perr);
    const bool is_controller =
        is_pending_controller ||
        (perr == vr::TrackedProp_Success && dev_class == vr::TrackedDeviceClass_Controller);
    if (!is_controller) {
        return err;
    }

    const int side = ObserveControllerContainer(c, nullptr);
    vr::VRInputComponentHandle_t skel = vr::k_ulInvalidInputComponentHandle;
    if (side >= 0) {
        skel = CreateSyntheticSkeletonForSlot(side);
    }
    std::ostringstream amsg;
    amsg << "pyrolinkvr: lighthouse-fingers Activate() hook serial="
         << (!tracked_serial.empty() ? tracked_serial : "<unknown>")
         << " object_id=" << unObjectId
         << " container=" << static_cast<unsigned long long>(c)
         << " side=" << side
         << " skel_handle=" << static_cast<unsigned long long>(skel);
    log(amsg.str());
    return err;
}

void InstallDriverActivateHook(vr::ITrackedDeviceServerDriver* driver, const char* serial) {
    if (driver == nullptr) return;
    void** drv_vtable = *reinterpret_cast<void***>(driver);
    if (drv_vtable == nullptr) return;
    OverlayState& st = GetState();
    std::lock_guard<std::mutex> lock(st.mu);
    if (serial != nullptr && serial[0] != '\0') {
        st.pending_driver_serials[driver] = serial;
    }
    if (st.hooked_driver_vtables.find(drv_vtable) != st.hooked_driver_vtables.end()) {
        return;
    }
    unsigned long old_prot = 0;
    if (!SetVTableWritableSpan(&drv_vtable[kDriverActivateVTableIndex], 1, true, &old_prot)) {
        log("pyrolinkvr: lighthouse-fingers failed to make external ITrackedDeviceServerDriver vtable writable");
        return;
    }
    auto orig_activate = reinterpret_cast<DriverActivateFn>(drv_vtable[kDriverActivateVTableIndex]);
    if (orig_activate != &Hook_TrackedDeviceActivate) {
        st.hooked_driver_vtables[drv_vtable] = orig_activate;
        drv_vtable[kDriverActivateVTableIndex] = reinterpret_cast<void*>(&Hook_TrackedDeviceActivate);
    }
    SetVTableWritableSpan(&drv_vtable[kDriverActivateVTableIndex], 1, false, &old_prot);
    log("pyrolinkvr: lighthouse-fingers hooked external ITrackedDeviceServerDriver::Activate()");
}

bool Hook_TrackedDeviceAdded(
    vr::IVRServerDriverHost* self,
    const char* pchDeviceSerialNumber,
    vr::ETrackedDeviceClass eDeviceClass,
    vr::ITrackedDeviceServerDriver* pDriver) {
    OverlayState& st = GetState();
    TrackedDeviceAddedFn orig = nullptr;
    void** self_vt = (self != nullptr) ? *reinterpret_cast<void***>(self) : nullptr;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        auto it = st.hooked_host_vtables.find(self_vt);
        orig = (it != st.hooked_host_vtables.end()) ? it->second.orig_tracked_device_added : st.orig_tracked_device_added;
    }
    if (!orig) {
        return false;
    }

    // Hook pDriver->Activate() BEFORE SteamVR queues or invokes it so synthetic skeletons
    // are registered synchronously inside Activate() before SteamVR loads input bindings.
    if (st.enabled.load(std::memory_order_acquire) &&
        eDeviceClass == vr::TrackedDeviceClass_Controller &&
        IsExternalControllerIdentity(nullptr, pchDeviceSerialNumber) &&
        pDriver != nullptr) {
        InstallDriverActivateHook(pDriver, pchDeviceSerialNumber);
    }

    const bool ok = orig(self, pchDeviceSerialNumber, eDeviceClass, pDriver);
    if (st.enabled.load(std::memory_order_acquire) &&
        IsExternalControllerIdentity(nullptr, pchDeviceSerialNumber)) {
        std::ostringstream dmsg;
        dmsg << "pyrolinkvr: lighthouse-fingers TrackedDeviceAdded serial="
             << (pchDeviceSerialNumber ? pchDeviceSerialNumber : "<null>")
             << " class=" << static_cast<int>(eDeviceClass)
             << " added=" << (ok ? 1 : 0)
             << " enabled=" << (st.enabled.load(std::memory_order_acquire) ? 1 : 0);
        log(dmsg.str());
    }
    if (!ok || !st.enabled.load(std::memory_order_acquire) ||
        eDeviceClass != vr::TrackedDeviceClass_Controller ||
        !IsExternalControllerIdentity(nullptr, pchDeviceSerialNumber) ||
        vr::VRProperties() == nullptr) {
        return ok;
    }

    // Find the newly added external controller's property container and attach
    // the synthetic skeleton synchronously during activation.
    for (uint32_t idx = vr::k_unTrackedDeviceIndex_Hmd + 1; idx < vr::k_unMaxTrackedDeviceCount; ++idx) {
        const vr::PropertyContainerHandle_t c = vr::VRProperties()->TrackedDeviceToPropertyContainer(idx);
        if (c == vr::k_ulInvalidPropertyContainer) continue;
        char serial[64] = {};
        ReadContainerStringProp(c, vr::Prop_SerialNumber_String, serial, sizeof(serial));
        if (pchDeviceSerialNumber != nullptr && serial[0] != '\0' &&
            std::strcmp(serial, pchDeviceSerialNumber) == 0) {
            vr::ETrackedPropertyError perr = vr::TrackedProp_Success;
            const int32_t role_hint = vr::VRProperties()->GetInt32Property(
                c, vr::Prop_ControllerRoleHint_Int32, &perr);
            char ctrl_type[128] = {};
            ReadContainerStringProp(c, vr::Prop_ControllerType_String, ctrl_type, sizeof(ctrl_type));
            std::ostringstream rmsg;
            rmsg << "pyrolinkvr: lighthouse-fingers resolved serial=" << serial
                 << " object_id=" << idx
                 << " container=" << static_cast<unsigned long long>(c)
                 << " role_hint=" << (perr == vr::TrackedProp_Success ? role_hint : -1)
                 << " controller_type=" << (ctrl_type[0] ? ctrl_type : "<empty>");
            log(rmsg.str());
            const int side = ObserveControllerContainer(c, nullptr);
            if (side >= 0) {
                CreateSyntheticSkeletonForSlot(side);
            }
            break;
        }
    }
    return ok;
}

bool Hook_PollNextEvent(
    vr::IVRServerDriverHost* self,
    vr::VREvent_t* pEvent,
    uint32_t uncbVREvent) {
    OverlayState& st = GetState();
    PollNextEventFn orig = nullptr;
    void** self_vt = (self != nullptr) ? *reinterpret_cast<void***>(self) : nullptr;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        auto it = st.hooked_host_vtables.find(self_vt);
        orig = (it != st.hooked_host_vtables.end()) ? it->second.orig_poll_next_event : st.orig_poll_next_event;
    }
    if (!orig) {
        return false;
    }

    const int strength_pct = st.external_haptics_strength_pct.load(std::memory_order_acquire);
    constexpr uint32_t kMinHapticEventSize =
        static_cast<uint32_t>(offsetof(vr::VREvent_t, data) + sizeof(vr::VREvent_HapticVibration_t));
    if (strength_pct == 100 || pEvent == nullptr || uncbVREvent < kMinHapticEventSize) {
        return orig(self, pEvent, uncbVREvent);
    }

    while (orig(self, pEvent, uncbVREvent)) {
        if (pEvent->eventType != vr::VREvent_Input_HapticVibration) {
            return true;
        }
        // Copy out/in via memcpy because VREvent_t is 4-byte packed on Linux/macOS.
        vr::VREvent_HapticVibration_t hv{};
        std::memcpy(&hv, &pEvent->data.hapticVibration, sizeof(hv));
        bool is_own = false;
        bool should_log = false;
        {
            std::lock_guard<std::mutex> lock(st.mu);
            if ((hv.containerHandle != vr::k_ulInvalidPropertyContainer &&
                 st.own_containers.find(hv.containerHandle) != st.own_containers.end()) ||
                (hv.componentHandle != vr::k_ulInvalidInputComponentHandle &&
                 st.own_haptic_handles.find(hv.componentHandle) != st.own_haptic_handles.end())) {
                is_own = true;
            } else if (!st.logged_external_haptics) {
                st.logged_external_haptics = true;
                should_log = true;
            }
        }
        if (is_own) {
            // Leave PyrolinkVR's own headset controllers untouched here; BringUpStreamer
            // scales them once in PumpHaptics() before sending over the network.
            return true;
        }
        const float raw_amp = hv.fAmplitude;
        float scaled_amp = 0.0f;
        const bool keep = ScaleExternalHapticAmplitude(raw_amp, strength_pct, scaled_amp);
        if (should_log) {
            std::ostringstream msg;
            msg << "pyrolinkvr: external controller haptics scaling active (strength="
                << strength_pct << "%, raw=" << raw_amp << ", scaled=" << scaled_amp
                << (keep ? "" : ", suppressed") << ")";
            log(msg.str());
        }
        if (!keep) {
            continue;
        }
        hv.fAmplitude = scaled_amp;
        std::memcpy(&pEvent->data.hapticVibration, &hv, sizeof(hv));
        return true;
    }
    return false;
}

void ResetSlotsLocked(OverlayState& st) {
    st.hands[0] = LighthouseHandSlot{};
    st.hands[1] = LighthouseHandSlot{};
    st.external_controller_present[0].store(false, std::memory_order_release);
    st.external_controller_present[1].store(false, std::memory_order_release);
    st.pending_driver_serials.clear();
    st.sensor_bindings.clear();
    st.pending_sensors.clear();
    st.own_containers.clear();
    st.own_haptic_handles.clear();
    st.external_haptics_strength_pct.store(100, std::memory_order_release);
    st.lighthouse_left_handle.store(vr::k_ulInvalidInputComponentHandle, std::memory_order_release);
    st.lighthouse_right_handle.store(vr::k_ulInvalidInputComponentHandle, std::memory_order_release);
    st.logged_left_attach = false;
    st.logged_right_attach = false;
    st.logged_external_haptics = false;
    st.last_device_scan_us = 0;
    st.optical[0] = OpticalHandSlot{};
    st.optical[1] = OpticalHandSlot{};
}

void RecomputeHandSensorsLocked(OverlayState& st, int side) {
    if (side < 0 || side > 1) return;
    ControllerFingerSensors s{};
    for (const auto& kv : st.sensor_bindings) {
        const auto& b = kv.second;
        if (b.side != side) continue;
        switch (b.target) {
            case FingerSensorTarget::ThumbTouch: s.thumb_touch = s.thumb_touch || b.bool_val; break;
            case FingerSensorTarget::ThumbClick: s.thumb_click = s.thumb_click || b.bool_val; break;
            case FingerSensorTarget::IndexTouch: s.index_touch = s.index_touch || b.bool_val; break;
            case FingerSensorTarget::IndexClick: s.index_click = s.index_click || b.bool_val; break;
            case FingerSensorTarget::IndexValue: s.index_value = std::max(s.index_value, b.scalar_val); break;
            case FingerSensorTarget::GripTouch:  s.grip_touch  = s.grip_touch  || b.bool_val; break;
            case FingerSensorTarget::GripClick:  s.grip_click  = s.grip_click  || b.bool_val; break;
            case FingerSensorTarget::GripValue:  s.grip_value  = std::max(s.grip_value,  b.scalar_val); break;
            case FingerSensorTarget::MiddleValue: s.middle_value = std::max(s.middle_value, b.scalar_val); break;
            case FingerSensorTarget::RingValue:   s.ring_value   = std::max(s.ring_value,   b.scalar_val); break;
            case FingerSensorTarget::PinkyValue:  s.pinky_value  = std::max(s.pinky_value,  b.scalar_val); break;
            case FingerSensorTarget::None: break;
        }
    }
    st.hands[side].sensors = s;
}

void RegisterFingerSensorComponent(
    int side, const char* pchName, vr::VRInputComponentHandle_t handle, bool is_scalar) {
    if (side < 0 || side > 1 || handle == vr::k_ulInvalidInputComponentHandle) return;
    const FingerSensorTarget target = ClassifyFingerSensorPath(pchName, is_scalar);
    if (target == FingerSensorTarget::None) return;
    OverlayState& st = GetState();
    bool log_first = false;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        st.sensor_bindings[handle] = {side, target, false, 0.0f};
        if (!st.hands[side].logged_first_capacitive_sensor) {
            st.hands[side].logged_first_capacitive_sensor = true;
            log_first = true;
        }
    }
    if (log_first) {
        std::ostringstream msg;
        msg << "pyrolinkvr: lighthouse-fingers capacitive sensor priority active for "
            << (side == 1 ? "right" : "left")
            << " (first sensor=" << (pchName ? pchName : "<null>") << ")";
        log(msg.str());
    }
}

vr::EVRInputError Hook_CreateBooleanComponent(
    vr::IVRDriverInput* self,
    vr::PropertyContainerHandle_t ulContainer,
    const char* pchName,
    vr::VRInputComponentHandle_t* pHandle) {
    OverlayState& st = GetState();
    CreateBooleanFn orig = nullptr;
    void** self_vt = (self != nullptr) ? *reinterpret_cast<void***>(self) : nullptr;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        auto it = st.hooked_input_vtables.find(self_vt);
        orig = (it != st.hooked_input_vtables.end()) ? it->second.orig_create_boolean : st.orig_create_boolean;
    }
    if (!orig) {
        return vr::VRInputError_InvalidHandle;
    }
    const vr::EVRInputError err = orig(self, ulContainer, pchName, pHandle);
    if (err == vr::VRInputError_None && pHandle != nullptr && *pHandle != vr::k_ulInvalidInputComponentHandle) {
        const int side = ObserveControllerContainer(ulContainer, pchName);
        if (side >= 0) {
            RegisterFingerSensorComponent(side, pchName, *pHandle, /*is_scalar=*/false);
        } else if (pchName != nullptr && ClassifyFingerSensorPath(pchName, false) != FingerSensorTarget::None) {
            std::lock_guard<std::mutex> lock(st.mu);
            if (st.own_containers.find(ulContainer) == st.own_containers.end()) {
                st.pending_sensors[ulContainer].push_back({*pHandle, pchName, false});
            }
        }
        bool log_diag = false;
        {
            std::lock_guard<std::mutex> lock(st.mu);
            if (st.own_containers.find(ulContainer) == st.own_containers.end() &&
                st.logged_external_comp_count < 8) {
                ++st.logged_external_comp_count;
                log_diag = true;
            }
        }
        if (log_diag) {
            std::ostringstream msg;
            msg << "pyrolinkvr: lighthouse-fingers observed bool component path="
                << (pchName ? pchName : "<null>")
                << " container=" << static_cast<unsigned long long>(ulContainer)
                << " side=" << side;
            log(msg.str());
        }
    }
    return err;
}

vr::EVRInputError Hook_UpdateBooleanComponent(
    vr::IVRDriverInput* self,
    vr::VRInputComponentHandle_t ulComponent,
    bool bNewValue,
    double fTimeOffset) {
    OverlayState& st = GetState();
    UpdateBooleanFn orig = nullptr;
    void** self_vt = (self != nullptr) ? *reinterpret_cast<void***>(self) : nullptr;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        auto it = st.hooked_input_vtables.find(self_vt);
        orig = (it != st.hooked_input_vtables.end()) ? it->second.orig_update_boolean : st.orig_update_boolean;
    }
    if (!orig) {
        return vr::VRInputError_InvalidHandle;
    }
    const vr::EVRInputError err = orig(self, ulComponent, bNewValue, fTimeOffset);
    if (err == vr::VRInputError_None && st.enabled.load(std::memory_order_acquire)) {
        std::lock_guard<std::mutex> lock(st.mu);
        auto it = st.sensor_bindings.find(ulComponent);
        if (it != st.sensor_bindings.end() && it->second.bool_val != bNewValue) {
            it->second.bool_val = bNewValue;
            RecomputeHandSensorsLocked(st, it->second.side);
        }
    }
    return err;
}

vr::EVRInputError Hook_CreateScalarComponent(
    vr::IVRDriverInput* self,
    vr::PropertyContainerHandle_t ulContainer,
    const char* pchName,
    vr::VRInputComponentHandle_t* pHandle,
    vr::EVRScalarType eType,
    vr::EVRScalarUnits eUnits) {
    OverlayState& st = GetState();
    CreateScalarFn orig = nullptr;
    void** self_vt = (self != nullptr) ? *reinterpret_cast<void***>(self) : nullptr;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        auto it = st.hooked_input_vtables.find(self_vt);
        orig = (it != st.hooked_input_vtables.end()) ? it->second.orig_create_scalar : st.orig_create_scalar;
    }
    if (!orig) {
        return vr::VRInputError_InvalidHandle;
    }
    const vr::EVRInputError err = orig(self, ulContainer, pchName, pHandle, eType, eUnits);
    if (err == vr::VRInputError_None && pHandle != nullptr && *pHandle != vr::k_ulInvalidInputComponentHandle) {
        const int side = ObserveControllerContainer(ulContainer, pchName);
        if (side >= 0) {
            RegisterFingerSensorComponent(side, pchName, *pHandle, /*is_scalar=*/true);
        } else if (pchName != nullptr && ClassifyFingerSensorPath(pchName, true) != FingerSensorTarget::None) {
            std::lock_guard<std::mutex> lock(st.mu);
            if (st.own_containers.find(ulContainer) == st.own_containers.end()) {
                st.pending_sensors[ulContainer].push_back({*pHandle, pchName, true});
            }
        }
        bool log_diag = false;
        {
            std::lock_guard<std::mutex> lock(st.mu);
            if (st.own_containers.find(ulContainer) == st.own_containers.end() &&
                st.logged_external_comp_count < 8) {
                ++st.logged_external_comp_count;
                log_diag = true;
            }
        }
        if (log_diag) {
            std::ostringstream msg;
            msg << "pyrolinkvr: lighthouse-fingers observed scalar component path="
                << (pchName ? pchName : "<null>")
                << " container=" << static_cast<unsigned long long>(ulContainer)
                << " side=" << side;
            log(msg.str());
        }
    }
    return err;
}

vr::EVRInputError Hook_UpdateScalarComponent(
    vr::IVRDriverInput* self,
    vr::VRInputComponentHandle_t ulComponent,
    float fNewValue,
    double fTimeOffset) {
    OverlayState& st = GetState();
    UpdateScalarFn orig = nullptr;
    void** self_vt = (self != nullptr) ? *reinterpret_cast<void***>(self) : nullptr;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        auto it = st.hooked_input_vtables.find(self_vt);
        orig = (it != st.hooked_input_vtables.end()) ? it->second.orig_update_scalar : st.orig_update_scalar;
    }
    if (!orig) {
        return vr::VRInputError_InvalidHandle;
    }
    const vr::EVRInputError err = orig(self, ulComponent, fNewValue, fTimeOffset);
    if (err == vr::VRInputError_None && st.enabled.load(std::memory_order_acquire)) {
        const float clamped = IsFiniteFloat(fNewValue) ? std::clamp(fNewValue, 0.0f, 1.0f) : 0.0f;
        std::lock_guard<std::mutex> lock(st.mu);
        auto it = st.sensor_bindings.find(ulComponent);
        if (it != st.sensor_bindings.end() && std::fabs(it->second.scalar_val - clamped) > 0.002f) {
            it->second.scalar_val = clamped;
            RecomputeHandSensorsLocked(st, it->second.side);
        }
    }
    return err;
}

vr::EVRInputError Hook_CreateSkeletonComponent(
    vr::IVRDriverInput* self,
    vr::PropertyContainerHandle_t ulContainer,
    const char* pchName,
    const char* pchSkeletonPath,
    const char* pchBasePosePath,
    vr::EVRSkeletalTrackingLevel eSkeletalTrackingLevel,
    const vr::VRBoneTransform_t* pGripLimitTransforms,
    uint32_t unGripLimitTransformCount,
    vr::VRInputComponentHandle_t* pHandle) {
    OverlayState& st = GetState();
    CreateSkeletonFn orig = nullptr;
    void** self_vt = (self != nullptr) ? *reinterpret_cast<void***>(self) : nullptr;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        auto it = st.hooked_input_vtables.find(self_vt);
        orig = (it != st.hooked_input_vtables.end()) ? it->second.orig_create_skeleton : st.orig_create_skeleton;
    }
    if (!orig) {
        return vr::VRInputError_InvalidHandle;
    }

    const vr::EVRInputError err = orig(
        self, ulContainer, pchName, pchSkeletonPath, pchBasePosePath,
        eSkeletalTrackingLevel, pGripLimitTransforms, unGripLimitTransformCount, pHandle);

    if (err == vr::VRInputError_None && pHandle != nullptr &&
        *pHandle != vr::k_ulInvalidInputComponentHandle && pchSkeletonPath != nullptr) {
        char tracking_system[64] = {};
        char serial[64] = {};
        ReadContainerStringProp(ulContainer, vr::Prop_TrackingSystemName_String, tracking_system, sizeof(tracking_system));
        ReadContainerStringProp(ulContainer, vr::Prop_SerialNumber_String, serial, sizeof(serial));
        if (!IsExternalControllerIdentity(tracking_system, serial)) {
            std::lock_guard<std::mutex> lock(st.mu);
            st.own_containers.insert(ulContainer);
            return err;
        }

        bool should_log = false;
        {
            std::lock_guard<std::mutex> lock(st.mu);
            const bool is_own = st.own_containers.find(ulContainer) != st.own_containers.end();
            if (!is_own) {
                if (std::strstr(pchSkeletonPath, "/skeleton/hand/left") != nullptr) {
                    st.hands[0].container = ulContainer;
                    st.hands[0].skeleton_handle = *pHandle;
                    st.hands[0].driver_owns_skeleton = true;
                    std::strncpy(st.hands[0].serial, serial, sizeof(st.hands[0].serial) - 1);
                    st.hands[0].serial[sizeof(st.hands[0].serial) - 1] = '\0';
                    st.external_controller_present[0].store(true, std::memory_order_release);
                    st.lighthouse_left_handle.store(*pHandle, std::memory_order_release);
                    if (!st.logged_left_attach) {
                        st.logged_left_attach = true;
                        should_log = true;
                    }
                } else if (std::strstr(pchSkeletonPath, "/skeleton/hand/right") != nullptr) {
                    st.hands[1].container = ulContainer;
                    st.hands[1].skeleton_handle = *pHandle;
                    st.hands[1].driver_owns_skeleton = true;
                    std::strncpy(st.hands[1].serial, serial, sizeof(st.hands[1].serial) - 1);
                    st.hands[1].serial[sizeof(st.hands[1].serial) - 1] = '\0';
                    st.external_controller_present[1].store(true, std::memory_order_release);
                    st.lighthouse_right_handle.store(*pHandle, std::memory_order_release);
                    if (!st.logged_right_attach) {
                        st.logged_right_attach = true;
                        should_log = true;
                    }
                }
            }
        }
        if (should_log) {
            std::ostringstream msg;
            msg << "pyrolinkvr: lighthouse-fingers attached to " << pchSkeletonPath
                << " (serial=" << (serial[0] ? serial : "<unknown>")
                << ", handle=" << static_cast<unsigned long long>(*pHandle)
                << ", level=" << static_cast<int>(eSkeletalTrackingLevel) << ")";
            log(msg.str());
        }
    }
    return err;
}

vr::EVRInputError Hook_UpdateSkeletonComponent(
    vr::IVRDriverInput* self,
    vr::VRInputComponentHandle_t ulComponent,
    vr::EVRSkeletalMotionRange eMotionRange,
    const vr::VRBoneTransform_t* pTransforms,
    uint32_t unTransformCount) {
    OverlayState& st = GetState();
    UpdateSkeletonFn orig = nullptr;
    void** self_vt = (self != nullptr) ? *reinterpret_cast<void***>(self) : nullptr;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        auto it = st.hooked_input_vtables.find(self_vt);
        orig = (it != st.hooked_input_vtables.end()) ? it->second.orig_update_skeleton : st.orig_update_skeleton;
    }
    if (!orig) {
        return vr::VRInputError_InvalidHandle;
    }

    if (!st.enabled.load(std::memory_order_acquire) || pTransforms == nullptr || unTransformCount < 2) {
        return orig(self, ulComponent, eMotionRange, pTransforms, unTransformCount);
    }

    int hand_idx = -1;
    if (ulComponent == st.lighthouse_left_handle.load(std::memory_order_acquire)) {
        hand_idx = 0;
    } else if (ulComponent == st.lighthouse_right_handle.load(std::memory_order_acquire)) {
        hand_idx = 1;
    }

    if (hand_idx < 0) {
        return orig(self, ulComponent, eMotionRange, pTransforms, unTransformCount);
    }

    vr::VRBoneTransform_t blended[31]{};
    const uint32_t count = std::min<uint32_t>(unTransformCount, 31u);
    {
        std::lock_guard<std::mutex> lock(st.mu);
        OpticalHandSlot& slot = st.optical[hand_idx];
        const uint64_t now_us = NowSteadyUs();
        const bool fresh = slot.valid && now_us >= slot.timestamp_us &&
                           (now_us - slot.timestamp_us) < kOpticalFreshnessUs;
        float dt_sec = 1.0f / 90.0f;
        if (slot.last_update_us != 0 && now_us > slot.last_update_us) {
            dt_sec = std::clamp(static_cast<float>(now_us - slot.last_update_us) * 1e-6f, 0.001f, 0.1f);
        }
        slot.last_update_us = now_us;

        if (!fresh && st.hands[hand_idx].blend.alpha <= 0.0001f) {
            return orig(self, ulComponent, eMotionRange, pTransforms, unTransformCount);
        }

        vr::VRBoneTransform_t refined_opt[31]{};
        std::memcpy(refined_opt, slot.bones.data(), sizeof(refined_opt));
        RefineOpticalFingerPose(refined_opt);
        SpliceAndBlendFingerBones(
            pTransforms, refined_opt, count, fresh, dt_sec, st.hands[hand_idx].blend, blended);
        ApplyCapacitiveFingerPriority(
            pTransforms, st.hands[hand_idx].sensors, dt_sec, st.hands[hand_idx].cap_blend, blended, count);
    }

    return orig(self, ulComponent, eMotionRange, blended, count);
}

} // namespace

bool IsExternalControllerIdentity(const char* tracking_system, const char* serial_number) {
    if (tracking_system != nullptr && std::strcmp(tracking_system, "pyrolinkvr") == 0) {
        return false;
    }
    if (serial_number != nullptr && std::strncmp(serial_number, "PLVR-", 5) == 0) {
        return false;
    }
    return true;
}

bool ScaleExternalHapticAmplitude(float raw_amplitude, int strength_percent, float& out_amplitude) {
    const int clamped = std::clamp(strength_percent, 0, 200);
    if (clamped == 0 || !IsFiniteFloat(raw_amplitude) || raw_amplitude <= 0.0f) {
        out_amplitude = 0.0f;
        return false;
    }
    out_amplitude = std::clamp(raw_amplitude * (static_cast<float>(clamped) / 100.0f), 0.0f, 1.0f);
    return out_amplitude > 0.0f;
}

void BuildNeutralControllerSkeleton(bool is_right, vr::VRBoneTransform_t out_bones[31]) {
    if (out_bones == nullptr) {
        return;
    }
    const auto& ref = is_right ? kValveHandRestRight : kValveHandRestLeft;
    std::memcpy(out_bones, ref.data(), sizeof(vr::VRBoneTransform_t) * 31);
    // In Valve's GLB rest rig, fingers extend along +Z with thumb on +Y and palms inward.
    // Rotating wrist (bone 1) by 180 deg around Y snaps the hand forward along -Z in
    // SteamVR's /pose/raw controller space (matching controller_device.h).
    out_bones[0].position = {0.0f, 0.0f, 0.0f, 1.0f};
    out_bones[0].orientation = {1.0f, 0.0f, 0.0f, 0.0f};
    out_bones[1].position = {0.0f, -0.02f, 0.08f, 1.0f};
    out_bones[1].orientation = {0.0f, 0.0f, 1.0f, 0.0f};
    for (int i = 2; i < 26; ++i) {
        for (int c = 0; c < 3; ++c) {
            if (!IsFiniteFloat(out_bones[i].position.v[c])) {
                out_bones[i].position.v[c] = 0.0f;
            }
        }
        out_bones[i].position.v[3] = 1.0f;
        const auto& q = out_bones[i].orientation;
        const float len2 = q.w * q.w + q.x * q.x + q.y * q.y + q.z * q.z;
        if (!IsFiniteFloat(len2) || len2 < 1e-10f) {
            out_bones[i].orientation = {1.0f, 0.0f, 0.0f, 0.0f};
        } else {
            const float inv = 1.0f / std::sqrt(len2);
            out_bones[i].orientation = {q.w * inv, q.x * inv, q.y * inv, q.z * inv};
        }
    }
    PopulateAuxTipBonesFromFk(out_bones);
}

void SpliceAndBlendFingerBones(
    const vr::VRBoneTransform_t* native_bones,
    const vr::VRBoneTransform_t* optical_bones,
    uint32_t bone_count,
    bool optical_valid,
    float dt_seconds,
    FingerBlendState& state,
    vr::VRBoneTransform_t* out_bones) {
    if (native_bones == nullptr || out_bones == nullptr || bone_count == 0) {
        return;
    }

    const float target = optical_valid ? 1.0f : 0.0f;
    const float k = std::clamp(dt_seconds / 0.05f, 0.0f, 1.0f);
    state.alpha = std::clamp(state.alpha + (target - state.alpha) * k, 0.0f, 1.0f);

    const uint32_t count = std::min<uint32_t>(bone_count, 31u);
    // Start from the controller-anchored native skeleton so root/wrist (0..1),
    // palm metacarpals (6, 11, 16, 21), leaf tip ends, and all bone lengths stay intact.
    for (uint32_t i = 0; i < count; ++i) {
        out_bones[i] = native_bones[i];
    }

    if (optical_bones == nullptr || state.alpha <= 0.0f) {
        return;
    }

    // Finger-movement-only splice: blend rotations ONLY on the 15 articulating finger
    // joints while keeping every bone position and the rigid palm locked to native_bones.
    const float a = state.alpha;
    const uint32_t limb_count = std::min<uint32_t>(count, 26u);
    for (uint32_t i = 2; i < limb_count; ++i) {
        if (!IsArticulatingFingerJoint(i)) {
            continue;
        }
        out_bones[i].orientation = NormalizedShortestNlerp(
            native_bones[i].orientation, optical_bones[i].orientation, a);
    }

    // Recompute aux tip bones[26..30] via FK from the controller-anchored bones[0..25]
    // instead of blending camera-space optical aux transforms.
    if (count == 31u) {
        PopulateAuxTipBonesFromFk(out_bones);
    }
}

void RefineOpticalFingerPose(vr::VRBoneTransform_t bones[31]) {
    if (bones == nullptr) {
        return;
    }
    auto refine_joint = [](vr::HmdQuaternionf_t q, float splay_scale, float curl_gain, float curl_bias, float max_curl_rad) {
        const float len2 = q.w * q.w + q.x * q.x + q.y * q.y + q.z * q.z;
        if (!IsFiniteFloat(len2) || len2 < 1e-10f) {
            return vr::HmdQuaternionf_t{1.0f, 0.0f, 0.0f, 0.0f};
        }
        const float inv = 1.0f / std::sqrt(len2);
        q = {q.w * inv, q.x * inv, q.y * inv, q.z * inv};
        if (q.w < 0.0f) {
            q = {-q.w, -q.x, -q.y, -q.z};
        }
        // Twist-swing decomposition around +Z (OpenVR finger flexion axis).
        const float z_norm = std::sqrt(q.w * q.w + q.z * q.z);
        vr::HmdQuaternionf_t q_twist{1.0f, 0.0f, 0.0f, 0.0f};
        if (z_norm > 1e-6f) {
            q_twist = {q.w / z_norm, 0.0f, 0.0f, q.z / z_norm};
        }
        const vr::HmdQuaternionf_t q_twist_inv{q_twist.w, 0.0f, 0.0f, -q_twist.z};
        vr::HmdQuaternionf_t q_swing = QuatMul(q, q_twist_inv);
        if (q_swing.w < 0.0f) {
            q_swing = {-q_swing.w, -q_swing.x, -q_swing.y, -q_swing.z};
        }
        // Dampen off-axis splay/abduction (swing in X/Y) so fingers don't fan too wide.
        const vr::HmdQuaternionf_t q_id{1.0f, 0.0f, 0.0f, 0.0f};
        const vr::HmdQuaternionf_t q_swing_damped = NormalizedShortestNlerp(q_id, q_swing, splay_scale);

        // Boost +Z flexion slightly to compensate for camera occlusion when gripping.
        float z_angle = 2.0f * std::atan2(q_twist.z, q_twist.w);
        if (z_angle > 0.05f) {
            z_angle = std::min(max_curl_rad, z_angle * curl_gain + curl_bias);
        } else if (z_angle < -0.10f) {
            z_angle = -0.10f + (z_angle + 0.10f) * 0.35f;
        }
        const vr::HmdQuaternionf_t q_twist_boosted{std::cos(0.5f * z_angle), 0.0f, 0.0f, std::sin(0.5f * z_angle)};
        vr::HmdQuaternionf_t out = QuatMul(q_swing_damped, q_twist_boosted);
        const float out_len2 = out.w * out.w + out.x * out.x + out.y * out.y + out.z * out.z;
        if (IsFiniteFloat(out_len2) && out_len2 > 1e-10f) {
            const float oinv = 1.0f / std::sqrt(out_len2);
            return vr::HmdQuaternionf_t{out.w * oinv, out.x * oinv, out.y * oinv, out.z * oinv};
        }
        return q;
    };

    // Thumb distal joints (3..4): mild flexion gain. Leave bones[2] (finger_thumb_0) untouched
    // because it is parented directly to wrist and carries a large hand-asymmetric basis rotation.
    for (uint32_t b = 3; b <= 4; ++b) {
        bones[b].orientation = refine_joint(bones[b].orientation, 0.85f, 1.12f, 0.03f, 1.15f);
    }
    // Index, Middle, Ring, Pinky: strongly dampen proximal splay (0.30x) and apply curl gain.
    static constexpr uint32_t kFingerRoots[4] = {7, 12, 17, 22};
    for (uint32_t root : kFingerRoots) {
        bones[root].orientation = refine_joint(bones[root].orientation, 0.30f, 1.22f, 0.08f, 1.55f);
        bones[root + 1].orientation = refine_joint(bones[root + 1].orientation, 0.40f, 1.22f, 0.06f, 1.65f);
        bones[root + 2].orientation = refine_joint(bones[root + 2].orientation, 0.40f, 1.18f, 0.04f, 1.35f);
    }
}

FingerSensorTarget ClassifyFingerSensorPath(const char* comp_name, bool is_scalar) {
    if (comp_name == nullptr || comp_name[0] == '\0') {
        return FingerSensorTarget::None;
    }
    if (is_scalar) {
        if (std::strcmp(comp_name, "/input/trigger/value") == 0 ||
            std::strcmp(comp_name, "/input/trigger/pull") == 0 ||
            std::strcmp(comp_name, "/input/finger/index") == 0) {
            return FingerSensorTarget::IndexValue;
        }
        if (std::strcmp(comp_name, "/input/grip/value") == 0 ||
            std::strcmp(comp_name, "/input/grip/force") == 0 ||
            std::strcmp(comp_name, "/input/grip/pull") == 0) {
            return FingerSensorTarget::GripValue;
        }
        if (std::strcmp(comp_name, "/input/finger/middle") == 0) {
            return FingerSensorTarget::MiddleValue;
        }
        if (std::strcmp(comp_name, "/input/finger/ring") == 0) {
            return FingerSensorTarget::RingValue;
        }
        if (std::strcmp(comp_name, "/input/finger/pinky") == 0) {
            return FingerSensorTarget::PinkyValue;
        }
        return FingerSensorTarget::None;
    }
    if (std::strcmp(comp_name, "/input/a/touch") == 0 ||
        std::strcmp(comp_name, "/input/b/touch") == 0 ||
        std::strcmp(comp_name, "/input/x/touch") == 0 ||
        std::strcmp(comp_name, "/input/y/touch") == 0 ||
        std::strcmp(comp_name, "/input/thumbstick/touch") == 0 ||
        std::strcmp(comp_name, "/input/joystick/touch") == 0 ||
        std::strcmp(comp_name, "/input/trackpad/touch") == 0 ||
        std::strcmp(comp_name, "/input/thumbrest/touch") == 0 ||
        std::strcmp(comp_name, "/input/system/touch") == 0) {
        return FingerSensorTarget::ThumbTouch;
    }
    if (std::strcmp(comp_name, "/input/a/click") == 0 ||
        std::strcmp(comp_name, "/input/b/click") == 0 ||
        std::strcmp(comp_name, "/input/x/click") == 0 ||
        std::strcmp(comp_name, "/input/y/click") == 0 ||
        std::strcmp(comp_name, "/input/thumbstick/click") == 0 ||
        std::strcmp(comp_name, "/input/joystick/click") == 0 ||
        std::strcmp(comp_name, "/input/trackpad/click") == 0 ||
        std::strcmp(comp_name, "/input/system/click") == 0) {
        return FingerSensorTarget::ThumbClick;
    }
    if (std::strcmp(comp_name, "/input/trigger/touch") == 0) {
        return FingerSensorTarget::IndexTouch;
    }
    if (std::strcmp(comp_name, "/input/trigger/click") == 0) {
        return FingerSensorTarget::IndexClick;
    }
    if (std::strcmp(comp_name, "/input/grip/touch") == 0) {
        return FingerSensorTarget::GripTouch;
    }
    if (std::strcmp(comp_name, "/input/grip/click") == 0) {
        return FingerSensorTarget::GripClick;
    }
    return FingerSensorTarget::None;
}

void ApplyCapacitiveFingerPriority(
    const vr::VRBoneTransform_t* rest_bones,
    const ControllerFingerSensors& sensors,
    float dt_seconds,
    CapacitiveBlendState& cap_state,
    vr::VRBoneTransform_t* out_bones,
    uint32_t bone_count) {
    if (rest_bones == nullptr || out_bones == nullptr || bone_count < 25u) {
        return;
    }

    const float grip_val = std::clamp(sensors.grip_value, 0.0f, 1.0f);
    const float idx_val = std::clamp(sensors.index_value, 0.0f, 1.0f);
    const float mid_val = std::clamp(sensors.middle_value, 0.0f, 1.0f);
    const float rng_val = std::clamp(sensors.ring_value, 0.0f, 1.0f);
    const float pnk_val = std::clamp(sensors.pinky_value, 0.0f, 1.0f);

    const bool active[5] = {
        sensors.thumb_touch || sensors.thumb_click,
        sensors.index_touch || sensors.index_click || idx_val > 0.05f,
        sensors.grip_touch || sensors.grip_click || grip_val > 0.05f || mid_val > 0.05f,
        sensors.grip_touch || sensors.grip_click || grip_val > 0.05f || rng_val > 0.05f,
        sensors.grip_touch || sensors.grip_click || grip_val > 0.05f || pnk_val > 0.05f,
    };
    const float curl[5] = {
        sensors.thumb_click ? 0.85f : (sensors.thumb_touch ? 0.45f : 0.0f),
        sensors.index_click ? 1.00f : std::max(idx_val, sensors.index_touch ? 0.35f : 0.0f),
        std::max({sensors.grip_click ? 1.00f : 0.0f, grip_val, mid_val, sensors.grip_touch ? 0.40f : 0.0f}),
        std::max({sensors.grip_click ? 1.00f : 0.0f, grip_val, rng_val, sensors.grip_touch ? 0.40f : 0.0f}),
        std::max({sensors.grip_click ? 1.00f : 0.0f, grip_val, pnk_val, sensors.grip_touch ? 0.40f : 0.0f}),
    };

    static constexpr uint32_t kFingerBones[5][3] = {
        {2, 3, 4},    // Thumb
        {7, 8, 9},    // Index
        {12, 13, 14}, // Middle
        {17, 18, 19}, // Ring
        {22, 23, 24}, // Pinky
    };
    static constexpr float kMaxCurlRad[5][3] = {
        {0.35f, 0.55f, 0.70f},
        {1.15f, 1.35f, 0.95f},
        {1.15f, 1.35f, 0.95f},
        {1.15f, 1.35f, 0.95f},
        {1.15f, 1.35f, 0.95f},
    };

    const float k = std::clamp(dt_seconds / 0.035f, 0.0f, 1.0f);
    bool any_applied = false;
    for (int f = 0; f < 5; ++f) {
        const float target = active[f] ? 1.0f : 0.0f;
        cap_state.finger_alpha[f] = std::clamp(
            cap_state.finger_alpha[f] + (target - cap_state.finger_alpha[f]) * k, 0.0f, 1.0f);
        const float w = cap_state.finger_alpha[f];
        if (w <= 0.0001f) {
            continue;
        }
        any_applied = true;
        const float c = std::clamp(curl[f], 0.0f, 1.0f);
        for (int j = 0; j < 3; ++j) {
            const uint32_t b = kFingerBones[f][j];
            if (b >= bone_count) continue;
            const float half_angle = 0.5f * c * kMaxCurlRad[f][j];
            const vr::HmdQuaternionf_t q_curl{std::cos(half_angle), 0.0f, 0.0f, std::sin(half_angle)};
            const vr::HmdQuaternionf_t q_target = QuatMul(rest_bones[b].orientation, q_curl);
            out_bones[b].orientation = NormalizedShortestNlerp(out_bones[b].orientation, q_target, w);
        }
    }
    if (any_applied && bone_count == 31u) {
        PopulateAuxTipBonesFromFk(out_bones);
    }
}

LighthouseFingerOverlay& LighthouseFingerOverlay::Instance() {
    static LighthouseFingerOverlay inst;
    return inst;
}

bool LighthouseFingerOverlay::InstallHook(vr::IVRDriverInput* driver_input, vr::IVRDriverContext* driver_ctx) {
    if (driver_input == nullptr) {
        return false;
    }
    OverlayState& st = GetState();
    std::lock_guard<std::mutex> lock(st.mu);
    if (st.hook_installed) {
        return true;
    }

    auto hook_one_vtable = [&](void** vt, const char* iface_name) -> bool {
        if (vt == nullptr) return false;
        if (st.hooked_input_vtables.find(vt) != st.hooked_input_vtables.end()) {
            return true; // already hooked (shared vtable)
        }
        unsigned long old_prot = 0;
        if (!SetVTableWritable(&vt[0], true, &old_prot)) {
            return false;
        }
        DriverInputVTableOriginals orig{};
        orig.orig_create_boolean = reinterpret_cast<CreateBooleanFn>(vt[kCreateBooleanVTableIndex]);
        orig.orig_update_boolean = reinterpret_cast<UpdateBooleanFn>(vt[kUpdateBooleanVTableIndex]);
        orig.orig_create_scalar = reinterpret_cast<CreateScalarFn>(vt[kCreateScalarVTableIndex]);
        orig.orig_update_scalar = reinterpret_cast<UpdateScalarFn>(vt[kUpdateScalarVTableIndex]);
        orig.orig_create_skeleton = reinterpret_cast<CreateSkeletonFn>(vt[kCreateSkeletonVTableIndex]);
        orig.orig_update_skeleton = reinterpret_cast<UpdateSkeletonFn>(vt[kUpdateSkeletonVTableIndex]);
        vt[kCreateBooleanVTableIndex] = reinterpret_cast<void*>(&Hook_CreateBooleanComponent);
        vt[kUpdateBooleanVTableIndex] = reinterpret_cast<void*>(&Hook_UpdateBooleanComponent);
        vt[kCreateScalarVTableIndex] = reinterpret_cast<void*>(&Hook_CreateScalarComponent);
        vt[kUpdateScalarVTableIndex] = reinterpret_cast<void*>(&Hook_UpdateScalarComponent);
        vt[kCreateSkeletonVTableIndex] = reinterpret_cast<void*>(&Hook_CreateSkeletonComponent);
        vt[kUpdateSkeletonVTableIndex] = reinterpret_cast<void*>(&Hook_UpdateSkeletonComponent);
        SetVTableWritable(&vt[0], false, &old_prot);
        st.hooked_input_vtables[vt] = orig;
        std::ostringstream msg;
        msg << "pyrolinkvr: lighthouse-fingers hooked " << iface_name << " vtable";
        log(msg.str());
        return true;
    };

    void** vtable = *reinterpret_cast<void***>(driver_input);
    if (!hook_one_vtable(vtable, "IVRDriverInput_004")) {
        log("pyrolinkvr: lighthouse-fingers failed to make IVRDriverInput vtable writable");
        return false;
    }

    const auto& primary_orig = st.hooked_input_vtables[vtable];
    st.driver_input = driver_input;
    st.vtable = vtable;
    st.orig_create_boolean = primary_orig.orig_create_boolean;
    st.orig_update_boolean = primary_orig.orig_update_boolean;
    st.orig_create_scalar = primary_orig.orig_create_scalar;
    st.orig_update_scalar = primary_orig.orig_update_scalar;
    st.orig_create_skeleton = primary_orig.orig_create_skeleton;
    st.orig_update_skeleton = primary_orig.orig_update_skeleton;

    // Also hook IVRDriverInput_003..001 if SteamVR exposes distinct wrapper vtables
    // (driver_lighthouse frequently uses IVRDriverInput_003 for boolean/scalar inputs).
    if (driver_ctx != nullptr) {
        static constexpr const char* kCompatVersions[] = {
            "IVRDriverInput_003",
            "IVRDriverInput_002",
            "IVRDriverInput_001",
        };
        for (const char* ver : kCompatVersions) {
            vr::EVRInitError ierr = vr::VRInitError_None;
            void* iface = driver_ctx->GetGenericInterface(ver, &ierr);
            if (iface != nullptr && ierr == vr::VRInitError_None) {
                void** compat_vt = *reinterpret_cast<void***>(iface);
                hook_one_vtable(compat_vt, ver);
            }
        }
    }

    st.hook_installed = true;
    log("pyrolinkvr: lighthouse-fingers IVRDriverInput vtable hook installed (bool/scalar/skeleton)");
    return true;
}

void LighthouseFingerOverlay::UninstallHook() {
    OverlayState& st = GetState();
    std::lock_guard<std::mutex> lock(st.mu);
    if (!st.hook_installed) {
        return;
    }

    for (const auto& entry : st.hooked_input_vtables) {
        void** vt = entry.first;
        const auto& orig = entry.second;
        if (vt == nullptr) continue;
        unsigned long old_prot = 0;
        if (SetVTableWritable(&vt[0], true, &old_prot)) {
            vt[kCreateBooleanVTableIndex] = reinterpret_cast<void*>(orig.orig_create_boolean);
            vt[kUpdateBooleanVTableIndex] = reinterpret_cast<void*>(orig.orig_update_boolean);
            vt[kCreateScalarVTableIndex] = reinterpret_cast<void*>(orig.orig_create_scalar);
            vt[kUpdateScalarVTableIndex] = reinterpret_cast<void*>(orig.orig_update_scalar);
            vt[kCreateSkeletonVTableIndex] = reinterpret_cast<void*>(orig.orig_create_skeleton);
            vt[kUpdateSkeletonVTableIndex] = reinterpret_cast<void*>(orig.orig_update_skeleton);
            SetVTableWritable(&vt[0], false, &old_prot);
        }
    }
    st.hooked_input_vtables.clear();
    st.logged_external_comp_count = 0;

    st.hook_installed = false;
    st.driver_input = nullptr;
    st.vtable = nullptr;
    st.enabled.store(false, std::memory_order_release);
}

bool LighthouseFingerOverlay::InstallHostHook(vr::IVRServerDriverHost* driver_host, vr::IVRDriverContext* driver_ctx) {
    if (driver_host == nullptr) {
        return false;
    }
    OverlayState& st = GetState();
    std::lock_guard<std::mutex> lock(st.mu);
    if (st.host_hook_installed) {
        return true;
    }

    auto hook_one_host_vtable = [&](void** vt, const char* iface_name) -> bool {
        if (vt == nullptr) return false;
        if (st.hooked_host_vtables.find(vt) != st.hooked_host_vtables.end()) {
            return true;
        }
        unsigned long old_prot = 0;
        if (!SetVTableWritableSpan(&vt[0], kHostVTableSpanSlots, true, &old_prot)) {
            return false;
        }
        HostVTableOriginals orig{};
        orig.orig_tracked_device_added =
            reinterpret_cast<TrackedDeviceAddedFn>(vt[kTrackedDeviceAddedVTableIndex]);
        orig.orig_poll_next_event =
            reinterpret_cast<PollNextEventFn>(vt[kPollNextEventVTableIndex]);
        vt[kTrackedDeviceAddedVTableIndex] = reinterpret_cast<void*>(&Hook_TrackedDeviceAdded);
        vt[kPollNextEventVTableIndex] = reinterpret_cast<void*>(&Hook_PollNextEvent);
        SetVTableWritableSpan(&vt[0], kHostVTableSpanSlots, false, &old_prot);
        st.hooked_host_vtables[vt] = orig;
        std::ostringstream msg;
        msg << "pyrolinkvr: lighthouse-fingers hooked " << iface_name << " vtable (TrackedDeviceAdded + PollNextEvent)";
        log(msg.str());
        return true;
    };

    void** host_vtable = *reinterpret_cast<void***>(driver_host);
    if (!hook_one_host_vtable(host_vtable, "IVRServerDriverHost_006")) {
        log("pyrolinkvr: lighthouse-fingers failed to make IVRServerDriverHost vtable writable");
        return false;
    }

    const auto& primary_orig = st.hooked_host_vtables[host_vtable];
    st.driver_host = driver_host;
    st.host_vtable = host_vtable;
    st.orig_tracked_device_added = primary_orig.orig_tracked_device_added;
    st.orig_poll_next_event = primary_orig.orig_poll_next_event;

    (void)driver_ctx;

    st.host_hook_installed = true;
    return true;
}

void LighthouseFingerOverlay::UninstallHostHook() {
    OverlayState& st = GetState();
    std::lock_guard<std::mutex> lock(st.mu);
    if (!st.host_hook_installed) {
        return;
    }

    for (const auto& entry : st.hooked_host_vtables) {
        void** vt = entry.first;
        const auto& orig = entry.second;
        if (vt == nullptr) continue;
        unsigned long old_prot = 0;
        if (SetVTableWritableSpan(&vt[0], kHostVTableSpanSlots, true, &old_prot)) {
            vt[kTrackedDeviceAddedVTableIndex] = reinterpret_cast<void*>(orig.orig_tracked_device_added);
            vt[kPollNextEventVTableIndex] = reinterpret_cast<void*>(orig.orig_poll_next_event);
            SetVTableWritableSpan(&vt[0], kHostVTableSpanSlots, false, &old_prot);
        }
    }
    st.hooked_host_vtables.clear();
    st.orig_tracked_device_added = nullptr;
    st.orig_poll_next_event = nullptr;

    for (const auto& entry : st.hooked_driver_vtables) {
        void** drv_vtable = entry.first;
        DriverActivateFn orig_activate = entry.second;
        if (drv_vtable == nullptr || orig_activate == nullptr) continue;
#ifdef _WIN32
        MEMORY_BASIC_INFORMATION mbi{};
        if (VirtualQuery(&drv_vtable[kDriverActivateVTableIndex], &mbi, sizeof(mbi)) == 0 ||
            mbi.State != MEM_COMMIT) {
            continue;
        }
#endif
        unsigned long drv_old_prot = 0;
        if (SetVTableWritableSpan(&drv_vtable[kDriverActivateVTableIndex], 1, true, &drv_old_prot)) {
            drv_vtable[kDriverActivateVTableIndex] = reinterpret_cast<void*>(orig_activate);
            SetVTableWritableSpan(&drv_vtable[kDriverActivateVTableIndex], 1, false, &drv_old_prot);
        }
    }
    st.hooked_driver_vtables.clear();
    st.pending_driver_serials.clear();

    st.host_hook_installed = false;
    st.driver_host = nullptr;
    st.host_vtable = nullptr;
    ResetSlotsLocked(st);
}

void LighthouseFingerOverlay::ResetSlots() {
    OverlayState& st = GetState();
    std::lock_guard<std::mutex> lock(st.mu);
    ResetSlotsLocked(st);
}

void LighthouseFingerOverlay::SetEnabled(bool enabled) {
    GetState().enabled.store(enabled, std::memory_order_release);
}

bool LighthouseFingerOverlay::IsEnabled() const {
    return GetState().enabled.load(std::memory_order_acquire);
}

void LighthouseFingerOverlay::SetExternalHapticsStrengthPercent(int strength_percent) {
    GetState().external_haptics_strength_pct.store(std::clamp(strength_percent, 0, 200), std::memory_order_release);
}

int LighthouseFingerOverlay::ExternalHapticsStrengthPercent() const {
    return GetState().external_haptics_strength_pct.load(std::memory_order_acquire);
}

bool LighthouseFingerOverlay::HasDiscoveredExternalController(int side) const {
    if (side < 0 || side > 1) return false;
    return GetState().external_controller_present[side].load(std::memory_order_acquire);
}

bool LighthouseFingerOverlay::HasAnyDiscoveredExternalController() const {
    return HasDiscoveredExternalController(0) || HasDiscoveredExternalController(1);
}

void LighthouseFingerOverlay::UpdateOpticalHand(
    bool is_right,
    const vr::VRBoneTransform_t bones[31],
    uint64_t timestamp_us,
    bool valid) {
    OverlayState& st = GetState();
    std::lock_guard<std::mutex> lock(st.mu);
    OpticalHandSlot& slot = st.optical[is_right ? 1 : 0];
    if (valid && bones != nullptr) {
        std::memcpy(slot.bones.data(), bones, sizeof(vr::VRBoneTransform_t) * 31);
        slot.timestamp_us = timestamp_us != 0 ? timestamp_us : NowSteadyUs();
        slot.valid = true;
    } else {
        slot.valid = false;
    }
}

void LighthouseFingerOverlay::PushSyntheticSkeletonsIfNeeded() {
    OverlayState& st = GetState();
    if (!st.enabled.load(std::memory_order_acquire)) {
        return;
    }

    const uint64_t now_us = NowSteadyUs();

    // Throttled tracked-device property scan fallback in case driver_lighthouse activated
    // before driver_pyrolinkvr or missed a component-creation hook.
    bool should_scan = false;
    {
        std::lock_guard<std::mutex> lock(st.mu);
        const bool missing_hand = (st.hands[0].container == vr::k_ulInvalidPropertyContainer) ||
                                  (st.hands[1].container == vr::k_ulInvalidPropertyContainer);
        if (missing_hand && (now_us - st.last_device_scan_us) >= kDeviceScanIntervalUs) {
            st.last_device_scan_us = now_us;
            should_scan = true;
        }
    }
    if (should_scan && vr::VRProperties() != nullptr) {
        for (uint32_t idx = 1; idx < vr::k_unMaxTrackedDeviceCount; ++idx) {
            const vr::PropertyContainerHandle_t c = vr::VRProperties()->TrackedDeviceToPropertyContainer(idx);
            if (c == vr::k_ulInvalidPropertyContainer) continue;
            vr::ETrackedPropertyError perr = vr::TrackedProp_Success;
            const int32_t dev_class = vr::VRProperties()->GetInt32Property(c, vr::Prop_DeviceClass_Int32, &perr);
            if (perr == vr::TrackedProp_Success && dev_class == vr::TrackedDeviceClass_Controller) {
                ObserveControllerContainer(c, nullptr);
            }
        }
    }

    for (int side = 0; side < 2; ++side) {
        const bool is_right = (side == 1);
        vr::VRInputComponentHandle_t skel_handle = vr::k_ulInvalidInputComponentHandle;
        char serial_copy[64] = {};
        bool need_create = false;
        vr::IVRDriverInput* driver_input = nullptr;
        UpdateSkeletonFn orig_update = nullptr;
        vr::VRBoneTransform_t blended[31]{};

        {
            std::lock_guard<std::mutex> lock(st.mu);
            if (!st.hook_installed || st.driver_input == nullptr) {
                return;
            }
            driver_input = st.driver_input;
            orig_update = st.orig_update_skeleton;

            LighthouseHandSlot& h = st.hands[side];
            if (h.container == vr::k_ulInvalidPropertyContainer || h.driver_owns_skeleton) {
                continue;
            }
            std::strncpy(serial_copy, h.serial, sizeof(serial_copy) - 1);
            serial_copy[sizeof(serial_copy) - 1] = '\0';
            if (!h.synthetic_created) {
                need_create = true;
            } else {
                skel_handle = h.skeleton_handle;
            }
        }

        if (need_create) {
            skel_handle = CreateSyntheticSkeletonForSlot(side);
        }

        if (skel_handle != vr::k_ulInvalidInputComponentHandle && orig_update != nullptr) {
            vr::VRBoneTransform_t native_bones[31]{};
            BuildNeutralControllerSkeleton(is_right, native_bones);
            bool log_first_push = false;
            float pushed_alpha = 0.0f;
            {
                std::lock_guard<std::mutex> lock(st.mu);
                OpticalHandSlot& opt = st.optical[side];
                const bool fresh = opt.valid && now_us >= opt.timestamp_us &&
                                   (now_us - opt.timestamp_us) < kOpticalFreshnessUs;
                float dt_s = 1.0f / 90.0f;
                if (opt.last_update_us != 0 && now_us > opt.last_update_us) {
                    dt_s = std::clamp(static_cast<float>(now_us - opt.last_update_us) * 1e-6f, 0.001f, 0.1f);
                }
                opt.last_update_us = now_us;
                vr::VRBoneTransform_t refined_opt[31]{};
                std::memcpy(refined_opt, opt.bones.data(), sizeof(refined_opt));
                RefineOpticalFingerPose(refined_opt);
                SpliceAndBlendFingerBones(
                    native_bones, refined_opt, 31, fresh, dt_s, st.hands[side].blend, blended);
                ApplyCapacitiveFingerPriority(
                    native_bones, st.hands[side].sensors, dt_s, st.hands[side].cap_blend, blended, 31);
                pushed_alpha = st.hands[side].blend.alpha;
                if (fresh && pushed_alpha > 0.1f && !st.hands[side].logged_first_optical_push) {
                    st.hands[side].logged_first_optical_push = true;
                    log_first_push = true;
                }
            }
            const vr::EVRInputError err_with =
                orig_update(driver_input, skel_handle, vr::VRSkeletalMotionRange_WithController, blended, 31);
            const vr::EVRInputError err_without =
                orig_update(driver_input, skel_handle, vr::VRSkeletalMotionRange_WithoutController, blended, 31);
            if (log_first_push) {
                std::ostringstream msg;
                msg << "pyrolinkvr: lighthouse-fingers first live optical skeleton push for "
                    << (is_right ? "right" : "left")
                    << " (serial=" << (serial_copy[0] ? serial_copy : "<unknown>")
                    << ", handle=" << static_cast<unsigned long long>(skel_handle)
                    << ", alpha=" << pushed_alpha
                    << ", err_with=" << static_cast<int>(err_with)
                    << ", err_without=" << static_cast<int>(err_without) << ")";
                log(msg.str());
            }
        }
    }
}

void LighthouseFingerOverlay::RegisterOwnContainer(vr::PropertyContainerHandle_t container) {
    if (container == vr::k_ulInvalidPropertyContainer) {
        return;
    }
    OverlayState& st = GetState();
    std::lock_guard<std::mutex> lock(st.mu);
    st.own_containers.insert(container);
}

void LighthouseFingerOverlay::RegisterOwnHapticHandle(vr::VRInputComponentHandle_t handle) {
    if (handle == vr::k_ulInvalidInputComponentHandle) {
        return;
    }
    OverlayState& st = GetState();
    std::lock_guard<std::mutex> lock(st.mu);
    st.own_haptic_handles.insert(handle);
}

} // namespace pyrolinkvr::bridge
