// PyrolinkVR face & eye tracking wire + shared-memory channel.
//
// Shared layout across the Android client (C++), PC streamer (C#), and PC OpenXR API layer (C++):
//   - Wire datagram (Channel::Tracking, unfragmented, 360 bytes): starts directly at FaceEyeWirePacket.
//   - Windows shared memory ("Local\\PyrolinkVR.FaceEye", 512 bytes):
//       uint64 sequence (odd while writing), int64 timestamp_qpc, followed by FaceEyeWirePacket.
#pragma once

#include <cstdint>

namespace pyrolinkvr {

constexpr uint32_t kFaceEyeMagic = 0x45464C50u; // 'PLFE' little-endian
constexpr uint16_t kFaceEyeVersion = 1;
constexpr int kFaceExpressionCount = 70; // Matches XrFaceExpression2FB count

constexpr uint16_t kFaceEyeFlagGaze       = 1u << 0; // combined gaze_rot valid (VIEW space)
constexpr uint16_t kFaceEyeFlagSocialEyes = 1u << 1; // per-eye eye_l_rot & eye_r_rot valid (VIEW space)
constexpr uint16_t kFaceEyeFlagFace       = 1u << 2; // weights[0..69] valid
constexpr uint16_t kFaceEyeFlagOpenness   = 1u << 3; // openness_blink valid

constexpr const char* kFaceEyeChannelName = "Local\\PyrolinkVR.FaceEye";
constexpr uint32_t kFaceEyeWireSize = 360;
constexpr uint32_t kFaceEyeShmSize = 512;

#pragma pack(push, 1)
struct FaceEyeWirePacket {
    uint32_t magic;
    uint16_t version;
    uint16_t flags;
    uint64_t pose_id;
    float gaze_rot[4];       // xyzw in VIEW space
    float eye_l_rot[4];      // xyzw in VIEW space
    float eye_r_rot[4];      // xyzw in VIEW space
    float openness_blink[4]; // left_open, right_open, left_blink, right_blink (0..1)
    float weights[kFaceExpressionCount];
};

struct FaceEyeSharedMemory {
    uint64_t sequence;
    int64_t timestamp_qpc;
    FaceEyeWirePacket packet;
};
#pragma pack(pop)

static_assert(sizeof(FaceEyeWirePacket) == kFaceEyeWireSize, "FaceEyeWirePacket must be 360 bytes");
static_assert(sizeof(FaceEyeSharedMemory) <= kFaceEyeShmSize, "FaceEyeSharedMemory must fit in 512 bytes");

} // namespace pyrolinkvr
