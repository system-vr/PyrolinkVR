// PyrolinkVR hand & finger tracking wire + shared-memory channel.
//
// Shared layout across the headset client (C++), PC streamer (C#), SteamVR driver (C++),
// and PC OpenXR API layer (C++):
//   - Wire datagram (Channel::Tracking, unfragmented, 1,176 bytes): starts directly at HandTrackingPacket ('PLHT').
//   - Shared memory ("Local\\PyrolinkVR.HandTracking", POSIX "/PyrolinkVR.HandTracking", 2048 bytes):
//       uint64 sequence (odd while writing), int64 timestamp_qpc, uint32 enabled, uint32 host_mode,
//       followed by HandTrackingPacket.
#pragma once

#include <cstdint>

namespace pyrolinkvr {

constexpr uint32_t kHandTrackingMagic   = 0x54484C50u; // 'PLHT' little-endian
constexpr uint16_t kHandTrackingVersion = 1;
constexpr uint32_t kHandJointCount      = 26;          // XR_HAND_JOINT_COUNT_EXT

constexpr const char* kHandTrackingChannelName = "Local\\PyrolinkVR.HandTracking";
constexpr uint32_t kHandTrackingWireSize = 1176;
constexpr uint32_t kHandTrackingShmSize  = 2048;

enum class HandTrackingMode : uint8_t {
    Off                 = 0,
    ControllerFingers   = 1,
    HandsAndControllers = 2,
};

enum HandDataSourceFlags : uint8_t {
    kHandFlagActive     = 1u << 0,
    kHandFlagOptical    = 1u << 1, // XR_HAND_TRACKING_DATA_SOURCE_UNOBSTRUCTED_EXT
    kHandFlagController = 1u << 2, // XR_HAND_TRACKING_DATA_SOURCE_CONTROLLER_EXT
};

enum HandJointFlags : uint8_t {
    kJointOrientationValid   = 1u << 0,
    kJointPositionValid      = 1u << 1,
    kJointOrientationTracked = 1u << 2,
    kJointPositionTracked    = 1u << 3,
};

#pragma pack(push, 1)
struct PackedHandJoint {
    float   px, py, pz;     // 12 B — position in HMD reference space (meters)
    int16_t qx, qy, qz, qw; //  8 B — unit quaternion * 32767
    uint8_t radius_mm;      //  1 B — joint radius in mm (clamped 0..255)
    uint8_t flags;          //  1 B — HandJointFlags
};                          // 22 B per joint

struct PackedHandState {
    uint8_t         flags;                  // 1 B — HandDataSourceFlags
    uint8_t         reserved[3];            // 3 B
    PackedHandJoint joints[kHandJointCount];// 572 B
};                                          // 576 B per hand

struct HandTrackingPacket {
    uint32_t        magic;        // 'PLHT'
    uint16_t        version;      // 1
    uint8_t         mode;         // HandTrackingMode
    uint8_t         reserved;
    uint64_t        timestamp_ns;
    uint32_t        sequence;
    uint32_t        pad;
    PackedHandState left;         // 576 B
    PackedHandState right;        // 576 B
};                                // Total: 1,176 bytes (fits in 1 UDP datagram)

struct HandTrackingSharedMemory {
    uint64_t           sequence;      // Odd while writer is updating, even when stable
    int64_t            timestamp_qpc; // Stopwatch.GetTimestamp() / QPC / CLOCK_MONOTONIC
    uint32_t           enabled;       // 1 when host mode != Off, 0 when disabled
    uint32_t           host_mode;     // HandTrackingMode requested by host
    HandTrackingPacket packet;
};
#pragma pack(pop)

static_assert(sizeof(PackedHandJoint) == 22, "PackedHandJoint size mismatch");
static_assert(sizeof(PackedHandState) == 576, "PackedHandState size mismatch");
static_assert(sizeof(HandTrackingPacket) == kHandTrackingWireSize, "HandTrackingPacket must be 1176 bytes");
static_assert(sizeof(HandTrackingSharedMemory) <= kHandTrackingShmSize, "HandTrackingSharedMemory must fit in 2048 bytes");

} // namespace pyrolinkvr
