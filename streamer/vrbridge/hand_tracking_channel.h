// PyrolinkVR hand & finger tracking wire + shared-memory channel.
//
// Shared layout across the headset client (C++), PC streamer (C#), SteamVR driver (C++),
// and PC OpenXR API layer (C++):
//   - Wire datagram (Channel::Tracking, unfragmented, 1,176 bytes): starts directly at HandTrackingPacket ('PLHT').
//   - Shared memory ("Local\\PyrolinkVR.HandTracking", POSIX "/PyrolinkVR.HandTracking", 2048 bytes):
//       uint64 sequence (odd while writing), int64 timestamp_qpc, uint32 enabled, uint32 host_mode,
//       followed by HandTrackingPacket.
#pragma once

#include <cstddef>
#include <cstdint>

namespace pyrolinkvr {

constexpr uint32_t kHandTrackingMagic   = 0x54484C50u; // 'PLHT' little-endian
constexpr uint16_t kHandTrackingVersion = 1;
constexpr uint32_t kHandJointCount      = 26;          // XR_HAND_JOINT_COUNT_EXT

constexpr const char* kHandTrackingChannelName = "Local\\PyrolinkVR.HandTracking";
constexpr uint32_t kHandTrackingWireSize = 1224;
constexpr uint32_t kHandTrackingShmSize  = 2048;

constexpr uint8_t kHandAimFlagValid         = 1u << 0; // XR_HAND_TRACKING_AIM_VALID_BIT_FB
constexpr uint8_t kHandAimFlagIndexPinching = 1u << 1; // XR_HAND_TRACKING_AIM_INDEX_PINCHING_BIT_FB
constexpr uint8_t kHandAimFlagSupported     = 1u << 2; // Runtime supports XR_FB_hand_tracking_aim

enum class HandTrackingMode : uint8_t {
    Off                     = 0,
    ControllerFingers       = 1,
    HandsAndControllers     = 2,
    LighthouseCameraFingers = 3,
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
    // Optional XR_FB_hand_tracking_aim payload (24 bytes):
    float           aim_px;                 // 4 B
    float           aim_py;                 // 4 B
    float           aim_pz;                 // 4 B
    int16_t         aim_qx;                 // 2 B
    int16_t         aim_qy;                 // 2 B
    int16_t         aim_qz;                 // 2 B
    int16_t         aim_qw;                 // 2 B
    uint8_t         aim_flags;              // 1 B
    uint8_t         aim_pinch_index;        // 1 B
    uint16_t        aim_reserved;           // 2 B
};                                          // 600 B per hand

struct HandTrackingPacket {
    uint32_t        magic;        // 'PLHT'
    uint16_t        version;      // 1
    uint8_t         mode;         // HandTrackingMode
    uint8_t         reserved;
    uint64_t        timestamp_ns;
    uint32_t        sequence;
    uint32_t        pad;
    PackedHandState left;         // 600 B
    PackedHandState right;        // 600 B
};                                // Total: 1,224 bytes (fits in 1 UDP datagram)

enum class VoidHandColor : uint32_t {
    ClassicWhite  = 0,
    StealthCarbon = 1,
    CyberpunkCyan = 2,
    AmberGold     = 3,
    Crimson       = 4,
    Emerald       = 5,
    LightSkin     = 6,
    MediumSkin    = 7,
    DeepSkin      = 8,
    Count         = 9,
};

struct HandTrackingSharedMemory {
    uint64_t           sequence;      // Odd while writer is updating, even when stable
    int64_t            timestamp_qpc; // Stopwatch.GetTimestamp() / QPC / CLOCK_MONOTONIC
    uint32_t           enabled;       // 1 when host mode != Off, 0 when disabled
    uint32_t           host_mode;     // HandTrackingMode requested by host
    HandTrackingPacket packet;
    uint32_t           void_hand_color; // offset 1248 (VoidHandColor enum value)
};
#pragma pack(pop)

static_assert(sizeof(PackedHandJoint) == 22, "PackedHandJoint size mismatch");
static_assert(sizeof(PackedHandState) == 600, "PackedHandState size mismatch");
static_assert(sizeof(HandTrackingPacket) == kHandTrackingWireSize, "HandTrackingPacket must be 1224 bytes");
static_assert(offsetof(HandTrackingSharedMemory, void_hand_color) == 1248, "void_hand_color must sit at byte offset 1248");
static_assert(sizeof(HandTrackingSharedMemory) <= kHandTrackingShmSize, "HandTrackingSharedMemory must fit in 2048 bytes");

} // namespace pyrolinkvr
