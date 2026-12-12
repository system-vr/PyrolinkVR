// Tracking uplink: head pose (and later controllers) from the headset to the PC.
//
// Why this exists: a VR image is only correct for the pose it was rendered at. The PC
// cannot render the right view unless the headset tells it where the head is, and SteamVR
// cannot extrapolate to the photon time unless it is also given velocity. Without this
// uplink the client is a wireless monitor, not a headset.
//
// Wire format is the protocol schema's PoseFrame on the Tracking channel, sealed with the
// same AEAD as video. Latest-wins: a pose is worthless once a newer one exists, so this
// never queues or retransmits.
#pragma once

#include "hand_tracking_channel.h"
#include "transport.h"

// The serialiser is host-portable so the conformance harness can compile the real encoder
// and check it against the C# receiver. Only the sender needs sockets.
#ifdef _WIN32
// winsock2.h pulls in windows.h, whose min/max macros break std::numeric_limits in the
// FlatBuffers headers.
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <winsock2.h>
#else
#include <netinet/in.h>
#endif

#include <cstdint>
#include <mutex>

namespace pyrolinkvr {

// One tracking sample in the headset's reference space. Angles are OpenXR's XrFovf
// convention (left/down negative), velocities are what the runtime reported.
struct HeadSample {
    float position[3] = {0.0f, 0.0f, 0.0f};
    float orientation[4] = {0.0f, 0.0f, 0.0f, 1.0f};  // x, y, z, w
    float linear_velocity[3] = {0.0f, 0.0f, 0.0f};
    float angular_velocity[3] = {0.0f, 0.0f, 0.0f};
    // Left eye's optics, in radians (OpenXR convention).
    float fov_left = 0.0f;
    float fov_right = 0.0f;
    float fov_up = 0.0f;
    float fov_down = 0.0f;
    // Right eye's optics. Zero means "mirror the left eye".
    float fov2_left = 0.0f;
    float fov2_right = 0.0f;
    float fov2_up = 0.0f;
    float fov2_down = 0.0f;
        // Each eye's own position in the reference space, exactly as XrView.pose reports it.
        // The distance between these IS the headset's stereo baseline, so the PC does not have
        // to assume one. eyes_valid false means the runtime did not give usable view poses.
        float eye_left_pos[3] = {0.0f, 0.0f, 0.0f};
        float eye_right_pos[3] = {0.0f, 0.0f, 0.0f};
        // Each eye's own orientation (x,y,z,w). This headset's displays are canted ~8 degrees
        // relative to each other, so they are NOT the head's orientation.
        float eye_left_rot[4] = {0.0f, 0.0f, 0.0f, 1.0f};
        float eye_right_rot[4] = {0.0f, 0.0f, 0.0f, 1.0f};
        bool eyes_valid = false;
            // The headset's real refresh rate, so SteamVR is paced at the rate the headset runs at.
            float refresh_hz = 0.0f;
    int64_t device_time_us = 0;   // predicted display time this sample was located for
    uint64_t pose_id = 0;
    bool valid = false;
};

// Button bits. Must match the schema's ControllerButton bit_flags: these are wire constants,
// so renumbering would silently swap buttons on the PC.
enum ControllerButton : uint32_t {
    kPrimaryClick = 1u << 0,      // X (left) / A (right)
    kSecondaryClick = 1u << 1,    // Y (left) / B (right)
    kMenuClick = 1u << 2,
    kSystemClick = 1u << 3,
    kThumbstickClick = 1u << 4,
    kThumbstickTouch = 1u << 5,
    kTriggerTouch = 1u << 6,
    kGripTouch = 1u << 7,
    kPrimaryTouch = 1u << 8,
    kSecondaryTouch = 1u << 9,
    kThumbrestTouch = 1u << 10,
    kTriggerClick = 1u << 11,
};

// One controller: grip and aim poses plus everything that is not a pose.
struct ControllerSample {
    float grip_position[3] = {0.0f, 0.0f, 0.0f};
    float grip_orientation[4] = {0.0f, 0.0f, 0.0f, 1.0f};
    float aim_position[3] = {0.0f, 0.0f, 0.0f};
    float aim_orientation[4] = {0.0f, 0.0f, 0.0f, 1.0f};
    float linear_velocity[3] = {0.0f, 0.0f, 0.0f};
    float angular_velocity[3] = {0.0f, 0.0f, 0.0f};
    uint32_t buttons = 0;
    float trigger = 0.0f;
    float grip = 0.0f;
    float thumbstick_x = 0.0f;
    float thumbstick_y = 0.0f;
    // False when the runtime did not report this hand this frame. An inactive controller
    // must not drive a SteamVR device: its last pose would freeze in mid-air.
    bool active = false;
};

struct GazeSample {
    float position[3] = {0.0f, 0.0f, 0.0f};
    float orientation[4] = {0.0f, 0.0f, 0.0f, 1.0f};
    bool valid = false;
};

struct FaceEyeSample {
    static constexpr int kWeightCount = 70;
    uint64_t pose_id = 0;
    bool has_gaze = false;
    bool has_social_eyes = false;
    bool has_face = false;
    bool has_openness = false;
    float gaze_rot[4] = {0.0f, 0.0f, 0.0f, 1.0f};
    float eye_l_rot[4] = {0.0f, 0.0f, 0.0f, 1.0f};
    float eye_r_rot[4] = {0.0f, 0.0f, 0.0f, 1.0f};
    float left_open = 1.0f;
    float right_open = 1.0f;
    float left_blink = 0.0f;
    float right_blink = 0.0f;
    float weights[kWeightCount]{};

    bool AnyValid() const { return has_gaze || has_social_eyes || has_face || has_openness; }
};

// Serialises one 360-byte Face & Eye packet ('PLFE') matching face_eye_channel.h.
size_t EncodeFaceEyePacket(const FaceEyeSample& sample, uint8_t* out, size_t out_capacity);

// Serialises one PoseFrame: the head plus up to two controllers (and optional eye gaze). Exposed for the interop
// test, because the PC must parse exactly these bytes.
// Returns the byte count, or 0 if out is too small.
size_t EncodePoseFrame(const HeadSample& sample, uint8_t* out, size_t out_capacity);
size_t EncodePoseFrame(const HeadSample& sample, const ControllerSample* left,
                       const ControllerSample* right, uint8_t* out, size_t out_capacity,
                       const GazeSample* gaze = nullptr);

// Sends tracking datagrams over the session socket. One instance per session.
class TrackingUplink {
public:
    // sock is the session socket; peer is the streamer's address. Neither is owned here.
    // keys must outlive this object (the engine owns them).
    // When tcp is non-null, datagrams are sent over the framed USB TCP tunnel instead of UDP.
    void Init(int sock, const sockaddr_in& peer, const SessionKeys& keys, FramedTcpSocket* tcp = nullptr);

    // Safely migrates the destination address after AEAD authentication succeeds.
    // MUST NOT reset sequence_ or session keys (prevents AES-GCM nonce reuse).
    void UpdatePeerAddress(const sockaddr_in& peer);

    // Sends one sample. Non-blocking and cheap enough to call every display frame.
    // Returns false only if the send itself failed; the caller need not react, because the
    // next sample supersedes this one. Null controller pointers omit that hand.
    bool Send(const HeadSample& sample, const ControllerSample* left = nullptr,
              const ControllerSample* right = nullptr, const GazeSample* gaze = nullptr);
    bool SendFaceEye(const FaceEyeSample& sample);
    // Coalesces PoseFrame + 360-byte PLFE into a single Channel::Tracking datagram ('PLTK')
    // when face_eye is non-null and valid, halving uplink Wi-Fi TXOPs.
    bool SendWithFaceEye(const HeadSample& sample, const ControllerSample* left,
                         const ControllerSample* right, const GazeSample* gaze,
                         const FaceEyeSample* face_eye);
    bool SendHandTracking(const HandTrackingPacket& pkt);

    uint64_t sent() const { return sent_; }
    uint64_t failed() const { return failed_; }

private:
    bool SendWireDatagram(const uint8_t* datagram, size_t wire_len);

    int sock_ = -1;
    FramedTcpSocket* tcp_ = nullptr;
    std::mutex peer_mutex_;
    sockaddr_in peer_{};
    const SessionKeys* keys_ = nullptr;
    uint32_t sequence_ = 0;
    uint64_t sent_ = 0;
    uint64_t failed_ = 0;
        // errno of the most recent failed send, so the log can name the cause.
        int last_errno_ = 0;
};

} // namespace pyrolinkvr