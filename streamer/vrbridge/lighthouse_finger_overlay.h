#pragma once

#include <cstdint>
#include <openvr_driver.h>

namespace pyrolinkvr::bridge {

struct FingerBlendState {
    float alpha = 0.0f; // 0.0 = 100% native controller skeleton, 1.0 = 100% optical camera fingers
};

enum class FingerSensorTarget : uint8_t {
    None = 0,
    ThumbTouch,
    ThumbClick,
    IndexTouch,
    IndexClick,
    IndexValue,
    GripTouch,
    GripClick,
    GripValue,
    MiddleValue,
    RingValue,
    PinkyValue,
};

struct ControllerFingerSensors {
    bool thumb_touch = false;
    bool thumb_click = false;
    bool index_touch = false;
    bool index_click = false;
    float index_value = 0.0f;
    bool grip_touch = false;
    bool grip_click = false;
    float grip_value = 0.0f;
    float middle_value = 0.0f;
    float ring_value = 0.0f;
    float pinky_value = 0.0f;
};

struct CapacitiveBlendState {
    float finger_alpha[5] = {}; // 0 = thumb, 1 = index, 2 = middle, 3 = ring, 4 = pinky
};

struct LighthouseHandSlot {
    vr::PropertyContainerHandle_t container = vr::k_ulInvalidPropertyContainer;
    vr::VRInputComponentHandle_t skeleton_handle = vr::k_ulInvalidInputComponentHandle;
    char serial[64] = {};
    bool driver_owns_skeleton = false; // true if driver_lighthouse called CreateSkeletonComponent itself
    bool synthetic_created = false;    // true if PyrolinkVR created the skeleton component on its behalf
    bool logged_discovered = false;
    bool logged_first_optical_push = false;
    bool logged_first_capacitive_sensor = false;
    FingerBlendState blend{};
    ControllerFingerSensors sensors{};
    CapacitiveBlendState cap_blend{};
};

// Pure helper (unit-tested in native_tests.cpp):
// Returns true ONLY for non-PyrolinkVR external controllers (e.g. "lighthouse" / "LHR-...").
// Rejects tracking_system == "pyrolinkvr" or serial starting with "PLVR-".
bool IsExternalControllerIdentity(const char* tracking_system, const char* serial_number);

// Pure helper (unit-tested in native_tests.cpp):
// Scales a SteamVR haptic pulse amplitude by strength_percent (0..200, 100 = default).
// Returns false when the pulse should be suppressed (0% or non-positive/non-finite input).
bool ScaleExternalHapticAmplitude(float raw_amplitude, int strength_percent, float& out_amplitude);

// Pure helper (unit-tested in native_tests.cpp):
// Builds a controller-aligned neutral skeleton (bones[1] oriented forward along -Z in /pose/raw
// space with 180 deg Y rotation, matching controller_device.h, plus FK-populated aux tips).
void BuildNeutralControllerSkeleton(bool is_right, vr::VRBoneTransform_t out_bones[31]);

// Pure helper (unit-tested in native_tests.cpp):
// Advances alpha smoothly (~50 ms time constant) toward target_confidence (0 or 1),
// keeps root/wrist bones[0..1], palm metacarpals[6,11,16,21], tip ends[5,10,15,20,25],
// and all bone positions[0..25] locked to native_bones so the hand stays snapped to the
// controller without palm squashing, blends rotations only on articulating finger joints
// (thumb 2..4, index 7..9, middle 12..14, ring 17..19, pinky 22..24), and recomputes
// aux tip bones[26..30] via forward kinematics from the final controller-anchored bones.
void SpliceAndBlendFingerBones(
    const vr::VRBoneTransform_t* native_bones,
    const vr::VRBoneTransform_t* optical_bones,
    uint32_t bone_count,
    bool optical_valid,
    float dt_seconds,
    FingerBlendState& state,
    vr::VRBoneTransform_t* out_bones);

// Pure helper (unit-tested in native_tests.cpp):
// Dampens excessive optical finger splay on proximal joints (7, 12, 17, 22) that otherwise
// stacks on top of Valve's metacarpal fan, and applies a mild +Z flexion curl gain so
// partially occluded fingers close naturally.
void RefineOpticalFingerPose(vr::VRBoneTransform_t bones[31]);

// Pure helper (unit-tested in native_tests.cpp):
// Classifies an OpenVR boolean/scalar input component path into a finger sensor target.
FingerSensorTarget ClassifyFingerSensorPath(const char* comp_name, bool is_scalar);

// Pure helper (unit-tested in native_tests.cpp):
// Applies per-finger capacitive/analog sensor priority on top of out_bones (which already
// contain the optical-spliced or rest skeleton). Fingers with an active sensor smoothly
// blend (~35 ms) to controller-driven curl; untouched fingers keep optical tracking.
void ApplyCapacitiveFingerPriority(
    const vr::VRBoneTransform_t* rest_bones,
    const ControllerFingerSensors& sensors,
    float dt_seconds,
    CapacitiveBlendState& cap_state,
    vr::VRBoneTransform_t* out_bones,
    uint32_t bone_count);

class LighthouseFingerOverlay {
public:
    static LighthouseFingerOverlay& Instance();

    // Installs the IVRDriverInput vtable hook inside vrserver.exe across IVRDriverInput_004..001 (idempotent).
    bool InstallHook(vr::IVRDriverInput* driver_input, vr::IVRDriverContext* driver_ctx = nullptr);
    void UninstallHook();

    // Installs the IVRServerDriverHost hook (TrackedDeviceAdded + PollNextEvent across
    // IVRServerDriverHost_006..004) so synthetic skeletons attach synchronously during
    // activation and external Lighthouse controller haptics obey Haptics Strength (idempotent).
    bool InstallHostHook(vr::IVRServerDriverHost* driver_host, vr::IVRDriverContext* driver_ctx = nullptr);
    void UninstallHostHook();
    void ResetSlots();

    void SetEnabled(bool enabled);
    bool IsEnabled() const;

    // Sets the live haptics strength percent (0..200, 100 = default pass-through) applied to
    // external Lighthouse controller haptic pulses polled inside vrserver.exe.
    void SetExternalHapticsStrengthPercent(int strength_percent);
    int ExternalHapticsStrengthPercent() const;

    // Returns true once an external Lighthouse controller has been discovered for
    // side (0 = left, 1 = right), or for either side.
    bool HasDiscoveredExternalController(int side) const;
    bool HasAnyDiscoveredExternalController() const;

    // Called from driver_pyrolinkvr whenever fresh PLHT optical hand data arrives.
    void UpdateOpticalHand(bool is_right, const vr::VRBoneTransform_t bones[31], uint64_t timestamp_us, bool valid);

    // Called once per RunFrame() in mode 3 to lazily create & update skeletons on discovered
    // Lighthouse controllers that never created their own (e.g., Shiftall GripVR).
    void PushSyntheticSkeletonsIfNeeded();

    // Register PyrolinkVR's own PropertyContainerHandles and haptic component handles
    // so we NEVER intercept or double-scale our own devices.
    void RegisterOwnContainer(vr::PropertyContainerHandle_t container);
    void RegisterOwnHapticHandle(vr::VRInputComponentHandle_t handle);

private:
    LighthouseFingerOverlay() = default;
};

} // namespace pyrolinkvr::bridge
