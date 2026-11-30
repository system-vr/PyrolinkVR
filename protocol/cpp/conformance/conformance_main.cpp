// Conformance harness for the PyrolinkVR wire protocol (schema v0).
//
// Cross-language round-trip: this tool produces FlatBuffers samples that the
// C# test suite verifies, and verifies samples produced by the C# suite. All
// expected constants must stay in lockstep with
// protocol/csharp/PyrolinkVR.Protocol.Tests/ConformanceSamples.cs.
//
// Usage:
//   conformance.exe produce-settings   <file>   write a Settings sample
//   conformance.exe produce-poseframe  <file>   write a PoseFrame sample
//   conformance.exe verify-settings    <file>   verify a Settings sample
//   conformance.exe verify-poseframe   <file>   verify a PoseFrame sample
//   conformance.exe produce-uplink     <file>   write a PoseFrame using the headset
//                                               client's own encoder (tracking uplink)
//
// Exit codes: 0 pass, 1 verify failures, 2 usage/IO error.
#include <cmath>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

#include "flatbuffers/flatbuffers.h"
#include "pyrolinkvr_generated.h"

// The headset client's real uplink encoder. Compiling it here means the C# receiver is
// tested against the exact code that runs on the device, not a re-implementation of it.
#include "tracking/tracking_uplink.h"

namespace {

int failures = 0;

#define CHECK(cond, msg)                                                       \
  do {                                                                         \
    if (cond) {                                                                \
      std::printf("  ok: %s\n", msg);                                          \
    } else {                                                                   \
      std::printf("  FAIL: %s\n", msg);                                        \
      ++failures;                                                              \
    }                                                                          \
  } while (0)

// Lockstep constants (mirror ConformanceSamples.cs).
constexpr uint32_t kProtoVersion = 1;
constexpr int32_t kCanvasW = 3840;      // PFD MR per-eye width
constexpr int32_t kCanvasH = 3552;      // PFD MR per-eye height
constexpr int32_t kRefreshHz = 90;
constexpr uint32_t kBitrateKbps = 1500000;  // 1.5 Gbps ceiling before foveation
constexpr float kFoveaFraction = 0.35f;     // eye-tracked region share
constexpr float kPeripheralFloorBpp = 0.05f;
constexpr float kFoveaCenterX = 0.5f;
constexpr float kFoveaCenterY = 0.5f;
constexpr int32_t kAudioSampleRate = 48000;
constexpr int32_t kAudioChannels = 2;
constexpr int32_t kOpusBitrateKbps = 128;

bool ReadAll(const char* path, std::vector<uint8_t>* out) {
  FILE* f = std::fopen(path, "rb");
  if (!f) return false;
  std::fseek(f, 0, SEEK_END);
  long size = std::ftell(f);
  std::fseek(f, 0, SEEK_SET);
  out->resize(static_cast<size_t>(size));
  size_t got = out->empty() ? 1 : std::fread(out->data(), 1, out->size(), f);
  std::fclose(f);
  return got == out->size();
}

bool WriteAll(const char* path, const std::vector<uint8_t>& data) {
  FILE* f = std::fopen(path, "wb");
  if (!f) return false;
  size_t put = data.empty() ? 1 : std::fwrite(data.data(), 1, data.size(), f);
  std::fclose(f);
  return put == data.size();
}

// Mirror of C# BuildSettingsSample. Fields whose values equal their schema
// defaults are intentionally left at those defaults: they must survive the
// wire via accessor-side default injection in both languages.
std::vector<uint8_t> BuildSettingsSample() {
  flatbuffers::FlatBufferBuilder b(1024);
  auto settings = PyrolinkVR::Protocol::CreateSettings(
      b,
      PyrolinkVR::Protocol::Codec::Pyrowave,
      kCanvasW,
      kCanvasH,
      kRefreshHz,
      kBitrateKbps,
      /*chroma_420=*/true,
      /*foveation_enabled=*/true,
      kFoveaFraction,
      kPeripheralFloorBpp,
      kFoveaCenterX,
      kFoveaCenterY,
      kAudioSampleRate,
      kAudioChannels,
      kOpusBitrateKbps);
  b.Finish(settings);
  const uint8_t* buf = b.GetBufferPointer();
  return std::vector<uint8_t>(buf, buf + b.GetSize());
}

void VerifySettings(const std::vector<uint8_t>& data) {
  flatbuffers::Verifier v(data.data(), data.size());
  CHECK(v.VerifyBuffer<PyrolinkVR::Protocol::Settings>(nullptr),
        "settings buffer passes FlatBuffers verifier");

  const auto* s =
      flatbuffers::GetRoot<PyrolinkVR::Protocol::Settings>(data.data());
  CHECK(s->codec() == PyrolinkVR::Protocol::Codec::Pyrowave,
        "settings.codec == Pyrowave");
  CHECK(s->canvas_w() == kCanvasW, "settings.canvas_w == 3840");
  CHECK(s->canvas_h() == kCanvasH, "settings.canvas_h == 3552");
  CHECK(s->refresh_hz() == kRefreshHz, "settings.refresh_hz == 90");
  CHECK(s->bitrate_kbps() == kBitrateKbps, "settings.bitrate_kbps == 1500000");
  CHECK(s->chroma_420(), "settings.chroma_420 == true");
  CHECK(s->foveation_enabled(), "settings.foveation_enabled == true");
  CHECK(std::fabs(s->fovea_fraction() - kFoveaFraction) < 1e-6f,
        "settings.fovea_fraction == 0.35");
  CHECK(std::fabs(s->peripheral_floor_bpp() - kPeripheralFloorBpp) < 1e-6f,
        "settings.peripheral_floor_bpp == 0.05");
  CHECK(std::fabs(s->fovea_center_x() - kFoveaCenterX) < 1e-6f,
        "settings.fovea_center_x == 0.5");
  CHECK(std::fabs(s->fovea_center_y() - kFoveaCenterY) < 1e-6f,
        "settings.fovea_center_y == 0.5");
  CHECK(s->audio_sample_rate() == kAudioSampleRate,
        "settings.audio_sample_rate == 48000 (schema default)");
  CHECK(s->audio_channels() == kAudioChannels,
        "settings.audio_channels == 2 (schema default)");
  CHECK(s->opus_bitrate_kbps() == kOpusBitrateKbps,
        "settings.opus_bitrate_kbps == 128 (schema default)");
}

// Mirror of C# BuildPoseFrameSample: Head pose + Gaze pose.
std::vector<uint8_t> BuildPoseFrameSample() {
  flatbuffers::FlatBufferBuilder b(1024);
  const PyrolinkVR::Protocol::Vec3f head_pos(1.0f, 2.0f, 3.0f);
  const PyrolinkVR::Protocol::Quatf head_rot(0.0f, 0.0f, 0.0f, 1.0f);
  const PyrolinkVR::Protocol::Vec3f gaze_pos(4.0f, 5.0f, 6.0f);
  const PyrolinkVR::Protocol::Quatf gaze_rot(0.0f, 1.0f, 0.0f, 0.0f);

  std::vector<flatbuffers::Offset<PyrolinkVR::Protocol::Pose>> poses;
  poses.push_back(PyrolinkVR::Protocol::CreatePose(
      b, PyrolinkVR::Protocol::TrackingSource::Head, &head_pos, &head_rot,
      1000, 2000));
  poses.push_back(PyrolinkVR::Protocol::CreatePose(
      b, PyrolinkVR::Protocol::TrackingSource::Gaze, &gaze_pos, &gaze_rot,
      1001, 2001));
  auto poses_vec = b.CreateVector(poses);

  auto frame = PyrolinkVR::Protocol::CreatePoseFrame(b, poses_vec);
  b.Finish(frame);
  const uint8_t* buf = b.GetBufferPointer();
  return std::vector<uint8_t>(buf, buf + b.GetSize());
}

void VerifyPoseFrame(const std::vector<uint8_t>& data) {
  flatbuffers::Verifier v(data.data(), data.size());
  CHECK(v.VerifyBuffer<PyrolinkVR::Protocol::PoseFrame>(nullptr),
        "poseframe buffer passes FlatBuffers verifier");

  const auto* f =
      flatbuffers::GetRoot<PyrolinkVR::Protocol::PoseFrame>(data.data());
  CHECK(f->poses() != nullptr, "poseframe.poses present");
  if (!f->poses()) return;
  CHECK(f->poses()->size() == 2, "poseframe.poses.size == 2");
  if (f->poses()->size() != 2) return;

  const auto* head = f->poses()->Get(0);
  CHECK(head->source() == PyrolinkVR::Protocol::TrackingSource::Head,
        "pose[0].source == Head");
  CHECK(head->pos() != nullptr && head->rot() != nullptr,
        "pose[0] pos/rot present");
  if (head->pos() && head->rot()) {
    CHECK(std::fabs(head->pos()->x() - 1.0f) < 1e-6f &&
              std::fabs(head->pos()->y() - 2.0f) < 1e-6f &&
              std::fabs(head->pos()->z() - 3.0f) < 1e-6f,
          "pose[0].pos == (1, 2, 3)");
    CHECK(std::fabs(head->rot()->x()) < 1e-6f &&
              std::fabs(head->rot()->y()) < 1e-6f &&
              std::fabs(head->rot()->z()) < 1e-6f &&
              std::fabs(head->rot()->w() - 1.0f) < 1e-6f,
          "pose[0].rot == (0, 0, 0, 1)");
  }
  CHECK(head->device_time_us() == 1000, "pose[0].device_time_us == 1000");
  CHECK(head->pc_recv_time_us() == 2000, "pose[0].pc_recv_time_us == 2000");

  const auto* gaze = f->poses()->Get(1);
  CHECK(gaze->source() == PyrolinkVR::Protocol::TrackingSource::Gaze,
        "pose[1].source == Gaze");
  CHECK(gaze->pos() != nullptr && gaze->rot() != nullptr,
        "pose[1] pos/rot present");
  if (gaze->pos() && gaze->rot()) {
    CHECK(std::fabs(gaze->pos()->x() - 4.0f) < 1e-6f &&
              std::fabs(gaze->pos()->y() - 5.0f) < 1e-6f &&
              std::fabs(gaze->pos()->z() - 6.0f) < 1e-6f,
          "pose[1].pos == (4, 5, 6)");
    CHECK(std::fabs(gaze->rot()->x()) < 1e-6f &&
              std::fabs(gaze->rot()->y() - 1.0f) < 1e-6f &&
              std::fabs(gaze->rot()->z()) < 1e-6f &&
              std::fabs(gaze->rot()->w()) < 1e-6f,
          "pose[1].rot == (0, 1, 0, 0)");
  }
  CHECK(gaze->device_time_us() == 1001, "pose[1].device_time_us == 1001");
  CHECK(gaze->pc_recv_time_us() == 2001, "pose[1].pc_recv_time_us == 2001");
}

// Lockstep with TrackingUplinkTests.cs. These are the values the headset sends, so a
// mismatch here is a real wire bug, not a test artefact.
constexpr float kUplinkPos[3] = {0.25f, 1.5f, -0.75f};
constexpr float kUplinkRot[4] = {0.0f, 0.3826834f, 0.0f, 0.9238795f};
constexpr float kUplinkLin[3] = {0.5f, -0.25f, 1.25f};
constexpr float kUplinkAng[3] = {0.1f, 0.2f, -0.3f};
constexpr float kUplinkFov[4] = {-0.875f, 0.875f, 0.8f, -0.8f};
constexpr int64_t kUplinkTimeUs = 123456789;
constexpr uint64_t kUplinkPoseId = 42;

// Uses the client's own encoder, so this verifies the code that runs on the device.
std::vector<uint8_t> BuildUplinkSample() {
  pyrolinkvr::HeadSample s;
  for (int i = 0; i < 3; ++i) {
    s.position[i] = kUplinkPos[i];
    s.linear_velocity[i] = kUplinkLin[i];
    s.angular_velocity[i] = kUplinkAng[i];
  }
  for (int i = 0; i < 4; ++i) s.orientation[i] = kUplinkRot[i];
  s.fov_left = kUplinkFov[0];
  s.fov_right = kUplinkFov[1];
  s.fov_up = kUplinkFov[2];
  s.fov_down = kUplinkFov[3];
  // Asymmetric right eye, as real optics are: the nose side is narrower.
  s.fov2_left = -0.700f;
  s.fov2_right = 0.900f;
  s.fov2_up = 0.800f;
  s.fov2_down = -0.800f;
    // The headset's real per-eye offsets, which the driver turns into the stereo baseline.
    s.eye_left_pos[0] = -0.0322f;
    s.eye_left_pos[1] = 0.0015f;
    s.eye_left_pos[2] = -0.0308f;
    s.eye_right_pos[0] = 0.0301f;
    s.eye_right_pos[1] = 0.0015f;
    s.eye_right_pos[2] = -0.0308f;
    s.eyes_valid = true;
      // Canted displays: each eye's own orientation, which positions alone cannot express.
      s.eye_left_rot[0] = -0.0693f; s.eye_left_rot[1] = -0.0885f;
      s.eye_left_rot[2] = -0.0195f; s.eye_left_rot[3] = 0.9935f;
      s.eye_right_rot[0] = -0.0705f; s.eye_right_rot[1] = -0.1576f;
      s.eye_right_rot[2] = -0.0146f; s.eye_right_rot[3] = 0.9849f;
  s.device_time_us = kUplinkTimeUs;
  s.pose_id = kUplinkPoseId;
  s.valid = true;

  uint8_t buf[1024];
  const size_t n = pyrolinkvr::EncodePoseFrame(s, buf, sizeof(buf));
  return std::vector<uint8_t>(buf, buf + n);
}

// Lockstep with ControllerUplinkTests.cs. Uses the client's real encoder with both hands.
std::vector<uint8_t> BuildControllerSample() {
  pyrolinkvr::HeadSample s;
  s.position[1] = 1.6f;
  s.orientation[3] = 1.0f;
  s.device_time_us = kUplinkTimeUs;
  s.pose_id = kUplinkPoseId;
  s.valid = true;

  pyrolinkvr::ControllerSample left;
  left.grip_position[0] = -0.2f; left.grip_position[1] = 1.2f; left.grip_position[2] = -0.3f;
  left.grip_orientation[3] = 1.0f;
  left.aim_position[0] = -0.21f; left.aim_position[1] = 1.21f; left.aim_position[2] = -0.31f;
  left.aim_orientation[3] = 1.0f;
  left.linear_velocity[0] = 0.4f;
  left.buttons = pyrolinkvr::kPrimaryClick | pyrolinkvr::kThumbstickClick;
  left.trigger = 0.25f;
  left.grip = 0.5f;
  left.thumbstick_x = -0.5f;
  left.thumbstick_y = 0.75f;
  left.active = true;

  pyrolinkvr::ControllerSample right;
  right.grip_position[0] = 0.2f; right.grip_position[1] = 1.2f; right.grip_position[2] = -0.3f;
  right.grip_orientation[3] = 1.0f;
  right.aim_position[0] = 0.21f; right.aim_position[1] = 1.21f; right.aim_position[2] = -0.31f;
  right.aim_orientation[3] = 1.0f;
  right.buttons = pyrolinkvr::kSecondaryClick | pyrolinkvr::kTriggerClick;
  right.trigger = 1.0f;
  right.grip = 0.0f;
  right.thumbstick_x = 0.5f;
  right.thumbstick_y = -0.75f;
  right.active = true;

  uint8_t buf[1024];
  const size_t n = pyrolinkvr::EncodePoseFrame(s, &left, &right, buf, sizeof(buf));
  return std::vector<uint8_t>(buf, buf + n);
}

std::vector<uint8_t> BuildControlHapticSample() {
  flatbuffers::FlatBufferBuilder b(256);
  auto hp = PyrolinkVR::Protocol::CreateHapticPulse(
      b, PyrolinkVR::Protocol::TrackingSource::RightController, 0.05f, 160.0f, 0.75f);
  auto msg = PyrolinkVR::Protocol::CreateControlMessage(
      b, PyrolinkVR::Protocol::ControlPayload::HapticPulse, hp.Union());
  b.Finish(msg);
  const uint8_t* buf = b.GetBufferPointer();
  return std::vector<uint8_t>(buf, buf + b.GetSize());
}

void VerifyControlHaptic(const std::vector<uint8_t>& data) {
  flatbuffers::Verifier v(data.data(), data.size());
  CHECK(v.VerifyBuffer<PyrolinkVR::Protocol::ControlMessage>(nullptr),
        "control haptic buffer passes FlatBuffers verifier");
  const auto* msg = flatbuffers::GetRoot<PyrolinkVR::Protocol::ControlMessage>(data.data());
  CHECK(msg->payload_type() == PyrolinkVR::Protocol::ControlPayload::HapticPulse,
        "payload_type == HapticPulse");
  const auto* hp = msg->payload_as_HapticPulse();
  CHECK(hp != nullptr, "haptic payload present");
  if (!hp) return;
  CHECK(hp->hand() == PyrolinkVR::Protocol::TrackingSource::RightController, "hand == RightController");
  CHECK(std::fabs(hp->duration_s() - 0.05f) < 1e-6f, "duration_s == 0.05");
  CHECK(std::fabs(hp->frequency_hz() - 160.0f) < 1e-4f, "frequency_hz == 160");
  CHECK(std::fabs(hp->amplitude() - 0.75f) < 1e-6f, "amplitude == 0.75");
}

std::vector<uint8_t> BuildControlDeviceSample() {
  flatbuffers::FlatBufferBuilder b(512);
  auto dp = PyrolinkVR::Protocol::CreateDeviceProfileDirect(
      b,
      PyrolinkVR::Protocol::ControllerFamily::Quest3,
      false,
      "Meta",
      "Quest 3",
      "eureka",
      "Oculus",
      "/interaction_profiles/oculus/touch_controller");
  auto msg = PyrolinkVR::Protocol::CreateControlMessage(
      b, PyrolinkVR::Protocol::ControlPayload::DeviceProfile, dp.Union());
  b.Finish(msg);
  const uint8_t* buf = b.GetBufferPointer();
  return std::vector<uint8_t>(buf, buf + b.GetSize());
}

void VerifyControlDevice(const std::vector<uint8_t>& data) {
  flatbuffers::Verifier v(data.data(), data.size());
  CHECK(v.VerifyBuffer<PyrolinkVR::Protocol::ControlMessage>(nullptr),
        "control device buffer passes FlatBuffers verifier");
  const auto* msg = flatbuffers::GetRoot<PyrolinkVR::Protocol::ControlMessage>(data.data());
  CHECK(msg->payload_type() == PyrolinkVR::Protocol::ControlPayload::DeviceProfile,
        "payload_type == DeviceProfile");
  const auto* dp = msg->payload_as_DeviceProfile();
  CHECK(dp != nullptr, "device profile present");
  if (!dp) return;
  CHECK(dp->family() == PyrolinkVR::Protocol::ControllerFamily::Quest3, "family == Quest3");
  CHECK(!dp->prefer_stage_space(), "prefer_stage_space == false");
  CHECK(dp->manufacturer() && dp->manufacturer()->str() == "Meta", "manufacturer == Meta");
  CHECK(dp->model() && dp->model()->str() == "Quest 3", "model == Quest 3");
  CHECK(dp->device() && dp->device()->str() == "eureka", "device == eureka");
}

int Usage() {
  std::printf(
      "usage: conformance <produce-settings|produce-poseframe|produce-uplink|"
      "verify-settings|verify-poseframe> <file>\n");
  return 2;
}

}  // namespace

int main(int argc, char** argv) {
  if (argc != 3) return Usage();
  const std::string mode = argv[1];
  const char* path = argv[2];

  if (mode == "produce-settings") {
    std::vector<uint8_t> data = BuildSettingsSample();
    if (!WriteAll(path, data)) {
      std::printf("FAIL: cannot write %s\n", path);
      return 1;
    }
    std::printf("wrote settings sample: %zu bytes\n", data.size());
    return 0;
  }
  if (mode == "produce-poseframe") {
    std::vector<uint8_t> data = BuildPoseFrameSample();
    if (!WriteAll(path, data)) {
      std::printf("FAIL: cannot write %s\n", path);
      return 1;
    }
    std::printf("wrote poseframe sample: %zu bytes\n", data.size());
    return 0;
  }
  if (mode == "produce-uplink") {
    std::vector<uint8_t> data = BuildUplinkSample();
    if (data.empty()) {
      std::printf("FAIL: client encoder produced no bytes\n");
      return 1;
    }
    if (!WriteAll(path, data)) {
      std::printf("FAIL: cannot write %s\n", path);
      return 1;
    }
    std::printf("wrote uplink pose sample: %zu bytes\n", data.size());
    return 0;
  }
  if (mode == "produce-controllers") {
    std::vector<uint8_t> data = BuildControllerSample();
    if (data.empty()) {
      std::printf("FAIL: client encoder produced no bytes\n");
      return 1;
    }
    if (!WriteAll(path, data)) {
      std::printf("FAIL: cannot write %s\n", path);
      return 1;
    }
    std::printf("wrote controller sample: %zu bytes\n", data.size());
    return 0;
  }
  if (mode == "verify-settings") {
    std::vector<uint8_t> data;
    if (!ReadAll(path, &data)) {
      std::printf("FAIL: cannot read %s\n", path);
      return 1;
    }
    VerifySettings(data);
    std::printf("%s (%d failures)\n", failures == 0 ? "PASS" : "FAIL",
                failures);
    return failures == 0 ? 0 : 1;
  }
  if (mode == "verify-poseframe") {
    std::vector<uint8_t> data;
    if (!ReadAll(path, &data)) {
      std::printf("FAIL: cannot read %s\n", path);
      return 1;
    }
    VerifyPoseFrame(data);
    std::printf("%s (%d failures)\n", failures == 0 ? "PASS" : "FAIL",
                failures);
    return failures == 0 ? 0 : 1;
  }
  if (mode == "produce-haptic") {
    std::vector<uint8_t> data = BuildControlHapticSample();
    if (!WriteAll(path, data)) return 1;
    std::printf("wrote haptic sample: %zu bytes\n", data.size());
    return 0;
  }
  if (mode == "verify-haptic") {
    std::vector<uint8_t> data;
    if (!ReadAll(path, &data)) return 1;
    VerifyControlHaptic(data);
    std::printf("%s (%d failures)\n", failures == 0 ? "PASS" : "FAIL", failures);
    return failures == 0 ? 0 : 1;
  }
  if (mode == "produce-device") {
    std::vector<uint8_t> data = BuildControlDeviceSample();
    if (!WriteAll(path, data)) return 1;
    std::printf("wrote device sample: %zu bytes\n", data.size());
    return 0;
  }
  if (mode == "verify-device") {
    std::vector<uint8_t> data;
    if (!ReadAll(path, &data)) return 1;
    VerifyControlDevice(data);
    std::printf("%s (%d failures)\n", failures == 0 ? "PASS" : "FAIL", failures);
    return failures == 0 ? 0 : 1;
  }
  return Usage();
}