// PyrolinkVR pose channel — the streamer's tracking uplink handed to the SteamVR driver.
//
// Direction is the reverse of the frame channel: the streamer receives the headset's poses
// over UDP and writes the newest one here; the driver reads it and feeds SteamVR, which
// extrapolates to the photon time using the velocities.
//
// Same seqlock discipline as the frame channel, and for the same reason: a cross-process
// mutex would let a crashed or suspended process block the other indefinitely. Latest-wins —
// a pose is worthless once a newer one exists.
//
// Layout (little-endian, 64-byte header):
//
//   offset  size  field
//   0       4     magic 'PLVP'
//   4       4     version (1)
//   8       8     pose_id (monotonic; 0 = never written)
//   16      8     device_time_us (headset clock)
//   24      4     position x, y, z (3 floats, metres)
//   36      4     orientation x, y, z, w (4 floats)
//   52      4     reserved / flags (bit 0: fov valid, bit 1: velocity valid)
//   56      8     sequence (odd while writing)
//   64      12    linear velocity x, y, z (m/s)
//   76      12    angular velocity x, y, z (rad/s)
//   88      16    fov left, right, up, down (tangent-space angles, OpenXR convention)
//   104     16    right eye's fov left, right, up, down (version 3; zero = mirror the left)
//   120     8     reserved
//   128     end of the head record; the controller records follow
//
// A version-4 eye record is appended AFTER the two controller records rather than widening
// the head record, so every offset that already existed is unchanged and a version-3 reader
// still reads the head and controllers correctly. Growing the head record in place would
// have shifted the controller records and silently corrupted older readers.
//   128     end
#pragma once

#include <cstdint>

namespace pyrolinkvr {

constexpr uint32_t kPoseChannelMagic = 0x50564C50;  // 'PLVP' little-endian
// Version 2 appended two controller records after the head record.
// Version 3 uses the head record's reserved tail for the right eye's optics.
// Version 4 appends an eye record after the controller records: the headset's real per-eye
// positions, which replace assuming an IPD. Existing offsets never move, so an older reader
// still reads everything it knows about.
// Version 5 uses the eye record's reserved tail for each eye's orientation, because the
// displays are canted and positions alone lose that.
// Version 6 adds the headset's real refresh rate, so SteamVR is paced at the rate the headset
// actually runs at rather than a configured guess.
// Version 7 appends a 32-byte driver->streamer haptic record (left + right pulses) after the
// eye record without moving any earlier offset.
// Version 8 appends a 32-byte streamer->driver status record (headset + controller battery)
// after the haptic record without moving any earlier offset.
constexpr uint32_t kPoseChannelVersion = 8;
constexpr uint32_t kPoseChannelSize = 128 + 2 * 128 + 64 + 32 + 32;

constexpr const char* kPoseChannelName = "Local\\PyrolinkVR.Pose";
// Signalled by the streamer whenever a new pose is written, so the driver's pose thread can
// forward it to SteamVR immediately instead of polling every 5-15 ms.
constexpr const char* kPoseChannelEventName = "Local\\PyrolinkVR.PoseReady";

constexpr uint32_t kPoseFlagFovValid = 1u << 0;
constexpr uint32_t kPoseFlagVelocityValid = 1u << 1;
constexpr uint32_t kPoseFlagDebugLog = 1u << 2;
constexpr uint32_t kPoseFlagDisconnected = 1u << 3;

// Field offsets, shared with the C# writer so neither side hand-counts bytes.
constexpr uint32_t kPoseOffsetId = 8;
constexpr uint32_t kPoseOffsetDeviceTimeUs = 16;
constexpr uint32_t kPoseOffsetPosition = 24;
constexpr uint32_t kPoseOffsetOrientation = 36;
constexpr uint32_t kPoseOffsetFlags = 52;
constexpr uint32_t kPoseOffsetSequence = 56;
constexpr uint32_t kPoseOffsetLinearVelocity = 64;
constexpr uint32_t kPoseOffsetAngularVelocity = 76;
constexpr uint32_t kPoseOffsetFov = 88;
// Right eye's optics, appended in version 3. All zero means "mirror the left eye".
constexpr uint32_t kPoseOffsetFov2 = 104;
// Client arrival phase error relative to xrWaitFrame target lead (reserved 8-byte head tail).
constexpr uint32_t kPoseOffsetPhaseErrMs = 120;
constexpr uint32_t kPoseOffsetPhaseSeq = 124;

// --- Controller records (version 2) ---
//
// Two fixed 128-byte records follow the head record: left then right. Fixed slots rather
// than a count, so the driver can read either hand without parsing a header, and a hand
// that is absent is simply marked inactive.
//
//   +0   8   pose_id (0 = never written)
//   +8   4   flags (bit 0 active, bit 1 aim valid)
//   +12  4   buttons (ControllerButton bitmask)
//   +16  12  grip position xyz
//   +28  16  grip orientation xyzw
//   +44  12  aim position xyz
//   +56  16  aim orientation xyzw
//   +72  12  linear velocity xyz
//   +84  12  angular velocity xyz
//   +96  4   trigger
//   +100 4   grip (squeeze)
//   +104 4   thumbstick x
//   +108 4   thumbstick y
//   +112 16  reserved
constexpr uint32_t kControllerRecordSize = 128;
constexpr uint32_t kControllerLeftOffset = 128;
constexpr uint32_t kControllerRightOffset = 128 + kControllerRecordSize;

constexpr uint32_t kCtrlOffsetId = 0;
constexpr uint32_t kCtrlOffsetFlags = 8;
constexpr uint32_t kCtrlOffsetButtons = 12;
constexpr uint32_t kCtrlOffsetGripPos = 16;
constexpr uint32_t kCtrlOffsetGripRot = 28;
constexpr uint32_t kCtrlOffsetAimPos = 44;
constexpr uint32_t kCtrlOffsetAimRot = 56;
constexpr uint32_t kCtrlOffsetLinear = 72;
constexpr uint32_t kCtrlOffsetAngular = 84;
constexpr uint32_t kCtrlOffsetTrigger = 96;
constexpr uint32_t kCtrlOffsetGrip = 100;
constexpr uint32_t kCtrlOffsetStickX = 104;
constexpr uint32_t kCtrlOffsetStickY = 108;

constexpr uint32_t kCtrlFlagActive = 1u << 0;
constexpr uint32_t kCtrlFlagAimValid = 1u << 1;

// --- Eye record (version 4) ---
//
// Appended after the controller records:
//
//   +0   4   flags (bit 0: valid -- the headset positioned both eyes)
//   +4   12  left eye position xyz, metres, relative to the head pose
//   +16  12  right eye position xyz
//   +28  16  left eye orientation xyzw (version 5; identity = same as the head)
//   +44  16  right eye orientation xyzw
//   +60  4   reserved
//   +64  end
//
// These are offsets from the head, in the same space as the head pose, exactly as OpenXR
// reports them in XrView.pose. The distance between them is the real stereo baseline, so the
// driver can set the eye separation from measurement instead of from a nominal IPD.
//
// The orientations matter as much as the positions: this headset's displays are physically
// canted (measured 8 degrees of relative yaw), so rendering both views parallel to the head
// produces images that cannot be fused. Version 4 sent positions only and lost the canting.
constexpr uint32_t kEyeRecordOffset = 128 + 2 * kControllerRecordSize;
constexpr uint32_t kEyeRecordSize = 64;

constexpr uint32_t kEyeOffsetFlags = 0;
constexpr uint32_t kEyeOffsetLeft = 4;
constexpr uint32_t kEyeOffsetRight = 16;
constexpr uint32_t kEyeOffsetLeftRot = 28;
constexpr uint32_t kEyeOffsetRightRot = 44;
// The headset's real refresh rate (version 6), in the eye record's reserved tail.
constexpr uint32_t kEyeOffsetRefreshHz = 60;

constexpr uint32_t kEyeFlagValid = 1u << 0;

// --- Haptic record (version 7, driver -> streamer) ---
//
// Two 16-byte slots follow the eye record (left=0 at +0, right=1 at +16):
//   +0  4   sequence (monotonic non-zero pulse id)
//   +4  4   duration_seconds (float)
//   +8  4   frequency_hz (float)
//   +12 4   amplitude (float 0..1)
constexpr uint32_t kHapticRecordOffset = kEyeRecordOffset + kEyeRecordSize;
constexpr uint32_t kHapticSlotSize = 16;
constexpr uint32_t kHapticRecordSize = 2 * kHapticSlotSize;
constexpr uint32_t kHapticOffsetSeq = 0;
constexpr uint32_t kHapticOffsetDuration = 4;
constexpr uint32_t kHapticOffsetFrequency = 8;
constexpr uint32_t kHapticOffsetAmplitude = 12;

// --- Status record (version 8, streamer -> driver) ---
//
// Appended after the haptic record (written inside the head seqlock by VrPosePublisher):
//   +0   4   flags (bit 0: hmd valid, bit 1: hmd charging,
//                   bit 2: left valid, bit 3: left charging,
//                   bit 4: right valid, bit 5: right charging,
//                   bit 6: haptics strength valid)
//   +4   1   headset percent (0..100, 0xFF = unknown)
//   +5   1   left controller percent (0..100, 0xFF = unknown)
//   +6   1   right controller percent (0..100, 0xFF = unknown)
//   +7   1   haptics strength percent (0..200, 100 = default)
//   +8   8   battery_id (monotonic, 0 = never written)
//   +16  16  reserved (pad to 32 bytes)
constexpr uint32_t kStatusRecordOffset = kHapticRecordOffset + kHapticRecordSize;
constexpr uint32_t kStatusRecordSize = 32;
constexpr uint32_t kStatusOffsetFlags = 0;
constexpr uint32_t kStatusOffsetHmdPct = 4;
constexpr uint32_t kStatusOffsetLeftPct = 5;
constexpr uint32_t kStatusOffsetRightPct = 6;
constexpr uint32_t kStatusOffsetHapticsPct = 7;
constexpr uint32_t kStatusOffsetBatteryId = 8;

constexpr uint32_t kStatusFlagHmdValid = 1u << 0;
constexpr uint32_t kStatusFlagHmdCharging = 1u << 1;
constexpr uint32_t kStatusFlagLeftValid = 1u << 2;
constexpr uint32_t kStatusFlagLeftCharging = 1u << 3;
constexpr uint32_t kStatusFlagRightValid = 1u << 4;
constexpr uint32_t kStatusFlagRightCharging = 1u << 5;
constexpr uint32_t kStatusFlagHapticsValid = 1u << 6;

// Button bits; must match the schema's ControllerButton and the client's enum.
constexpr uint32_t kBtnPrimaryClick = 1u << 0;
constexpr uint32_t kBtnSecondaryClick = 1u << 1;
constexpr uint32_t kBtnMenuClick = 1u << 2;
constexpr uint32_t kBtnSystemClick = 1u << 3;
constexpr uint32_t kBtnThumbstickClick = 1u << 4;
constexpr uint32_t kBtnThumbstickTouch = 1u << 5;
constexpr uint32_t kBtnTriggerTouch = 1u << 6;
constexpr uint32_t kBtnGripTouch = 1u << 7;
constexpr uint32_t kBtnPrimaryTouch = 1u << 8;
constexpr uint32_t kBtnSecondaryTouch = 1u << 9;
constexpr uint32_t kBtnThumbrestTouch = 1u << 10;
constexpr uint32_t kBtnTriggerClick = 1u << 11;

} // namespace pyrolinkvr