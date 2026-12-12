#include "tracking_uplink.h"

#include "pyrolinkvr_generated.h"
#include "face_eye_channel.h"

#include <flatbuffers/flatbuffers.h>

#include <cstring>

#ifndef _WIN32
#include "log.h"
#include <sys/socket.h>
#include <cerrno>
#include <cstring>
#endif

namespace pyrolinkvr {

size_t EncodePoseFrame(const HeadSample& sample, uint8_t* out, size_t out_capacity) {
    return EncodePoseFrame(sample, nullptr, nullptr, out, out_capacity);
}

namespace {

// One pose record. Grip and aim share the source's pose id so the PC can pair them.
flatbuffers::Offset<PyrolinkVR::Protocol::Pose> BuildPose(
    flatbuffers::FlatBufferBuilder& builder, PyrolinkVR::Protocol::TrackingSource source,
    const float position[3], const float orientation[4], const float linear[3],
    const float angular[3], int64_t device_time_us, uint64_t pose_id) {
    const PyrolinkVR::Protocol::Vec3f pos(position[0], position[1], position[2]);
    const PyrolinkVR::Protocol::Quatf rot(orientation[0], orientation[1], orientation[2], orientation[3]);
    const PyrolinkVR::Protocol::Vec3f lin(linear[0], linear[1], linear[2]);
    const PyrolinkVR::Protocol::Vec3f ang(angular[0], angular[1], angular[2]);
    // Controllers carry no optics: both FoV groups are zero, and pose_id is the LAST
    // parameter. Passing it in a FoV slot silently sent a huge angle instead of an id.
    return PyrolinkVR::Protocol::CreatePose(builder, source, &pos, &rot, device_time_us,
                                            /*pc_recv_time_us=*/0, &lin, &ang,
                                            0.0f, 0.0f, 0.0f, 0.0f,
                                            0.0f, 0.0f, 0.0f, 0.0f, pose_id);
}

} // namespace

size_t EncodePoseFrame(const HeadSample& sample, const ControllerSample* left,
                       const ControllerSample* right, uint8_t* out, size_t out_capacity,
                       const GazeSample* gaze) {
    // Reuse a thread-local builder and stack-allocated Offset arrays so the 160 Hz tracking
    // uplink path performs zero heap allocations per pose sample in steady state.
    thread_local flatbuffers::FlatBufferBuilder builder(1024);
    builder.Clear();

    // Only the head pose carries the optics, so it is built directly rather than through
    // BuildPose (which zeroes them for controllers).
    const PyrolinkVR::Protocol::Vec3f head_pos(sample.position[0], sample.position[1], sample.position[2]);
    const PyrolinkVR::Protocol::Quatf head_rot(sample.orientation[0], sample.orientation[1],
                                               sample.orientation[2], sample.orientation[3]);
    const PyrolinkVR::Protocol::Vec3f head_lin(sample.linear_velocity[0], sample.linear_velocity[1],
                                               sample.linear_velocity[2]);
    const PyrolinkVR::Protocol::Vec3f head_ang(sample.angular_velocity[0], sample.angular_velocity[1],
                                               sample.angular_velocity[2]);
        const PyrolinkVR::Protocol::Vec3f eye_left(sample.eye_left_pos[0], sample.eye_left_pos[1],
                                                   sample.eye_left_pos[2]);
        const PyrolinkVR::Protocol::Vec3f eye_right(sample.eye_right_pos[0], sample.eye_right_pos[1],
                                                    sample.eye_right_pos[2]);
            const PyrolinkVR::Protocol::Quatf eye_left_rot(sample.eye_left_rot[0], sample.eye_left_rot[1],
                                                       sample.eye_left_rot[2], sample.eye_left_rot[3]);
            const PyrolinkVR::Protocol::Quatf eye_right_rot(sample.eye_right_rot[0], sample.eye_right_rot[1],
                                                        sample.eye_right_rot[2], sample.eye_right_rot[3]);
    const auto head = PyrolinkVR::Protocol::CreatePose(
        builder, PyrolinkVR::Protocol::TrackingSource::Head, &head_pos, &head_rot,
        sample.device_time_us, /*pc_recv_time_us=*/0, &head_lin, &head_ang,
        sample.fov_left, sample.fov_right, sample.fov_up, sample.fov_down,
            sample.fov2_left, sample.fov2_right, sample.fov2_up, sample.fov2_down, sample.pose_id,
            &eye_left, &eye_right, &eye_left_rot, &eye_right_rot, sample.eyes_valid,
        sample.refresh_hz);

    flatbuffers::Offset<PyrolinkVR::Protocol::Pose> poses[6];
    size_t pose_count = 0;
    poses[pose_count++] = head;

    flatbuffers::Offset<PyrolinkVR::Protocol::ControllerState> controllers[2];
    size_t controller_count = 0;
    const ControllerSample* hands[2] = {left, right};
    const PyrolinkVR::Protocol::TrackingSource sources[2] = {
        PyrolinkVR::Protocol::TrackingSource::LeftController,
        PyrolinkVR::Protocol::TrackingSource::RightController,
    };
    for (int i = 0; i < 2; i++) {
        const ControllerSample* hand = hands[i];
        if (hand == nullptr) continue;
        // Both poses are sent even when inactive so the PC keeps a consistent record; the
        // active flag is what tells it not to drive a SteamVR device.
        poses[pose_count++] = BuildPose(builder, sources[i], hand->grip_position, hand->grip_orientation,
                                        hand->linear_velocity, hand->angular_velocity,
                                        sample.device_time_us, sample.pose_id);
        poses[pose_count++] = BuildPose(builder, sources[i], hand->aim_position, hand->aim_orientation,
                                        hand->linear_velocity, hand->angular_velocity,
                                        sample.device_time_us, sample.pose_id);
        controllers[controller_count++] = PyrolinkVR::Protocol::CreateControllerState(
            builder, sources[i], hand->buttons, hand->trigger, hand->grip,
            hand->thumbstick_x, hand->thumbstick_y, hand->active);
    }

    if (gaze != nullptr && gaze->valid) {
        const float zero[3] = {0.0f, 0.0f, 0.0f};
        poses[pose_count++] = BuildPose(builder, PyrolinkVR::Protocol::TrackingSource::Gaze,
                                        gaze->position, gaze->orientation, zero, zero,
                                        sample.device_time_us, sample.pose_id);
    }

    const auto poses_vec = builder.CreateVector(poses, pose_count);
    const auto controllers_vec = builder.CreateVector(controllers, controller_count);
    const auto frame = PyrolinkVR::Protocol::CreatePoseFrame(
        builder, poses_vec, sample.device_time_us, controllers_vec);
    builder.Finish(frame);

    const size_t size = builder.GetSize();
    if (size > out_capacity) return 0;
    std::memcpy(out, builder.GetBufferPointer(), size);
    return size;
}

// The sender is POSIX-only: it runs on the headset. The serialiser above is compiled on the
// host too, so the conformance harness tests the exact bytes the device produces.
#ifndef _WIN32
void TrackingUplink::Init(int sock, const sockaddr_in& peer, const SessionKeys& keys, FramedTcpSocket* tcp) {
    std::lock_guard<std::mutex> lock(peer_mutex_);
    sock_ = sock;
    tcp_ = tcp;
    peer_ = peer;
    keys_ = &keys;
    sequence_ = 0;
    sent_ = 0;
    failed_ = 0;
}

bool TrackingUplink::SendWireDatagram(const uint8_t* datagram, size_t wire_len) {
    if (tcp_ != nullptr) {
        return tcp_->SendDatagram(datagram, wire_len);
    }
    sockaddr_in peer_copy{};
    {
        std::lock_guard<std::mutex> lock(peer_mutex_);
        peer_copy = peer_;
    }
    const ssize_t n = sendto(sock_, datagram, wire_len, MSG_DONTWAIT,
                             (const sockaddr*)&peer_copy, sizeof(peer_copy));
    return n == (ssize_t)wire_len;
}

void TrackingUplink::UpdatePeerAddress(const sockaddr_in& peer) {
    std::lock_guard<std::mutex> lock(peer_mutex_);
    peer_ = peer;
    // DO NOT touch sequence_, keys_, or nonce state here.
}

bool TrackingUplink::Send(const HeadSample& sample, const ControllerSample* left,
                          const ControllerSample* right, const GazeSample* gaze) {
    if ((sock_ < 0 && tcp_ == nullptr) || keys_ == nullptr || !sample.valid) return false;

    // Head + two controllers must still fit one datagram: the uplink is unfragmented and
    // latest-wins, so a sample that needs splitting would be dropped rather than delivered.
    uint8_t payload[1024];
    static_assert(sizeof(payload) <= kMaxPayloadSize,
                  "a tracking sample must fit one datagram payload");
    const size_t payload_len = EncodePoseFrame(sample, left, right, payload, sizeof(payload), gaze);
    if (payload_len == 0) {
        CLOG("tracking: pose frame did not fit in %zu bytes", sizeof(payload));
        failed_++;
        return false;
    }

    DatagramHeader header;
    header.version = kProtocolVersion;
    header.channel = Channel::Tracking;
    header.session_id = kSessionId;
    header.sequence = sequence_++;
    // Tracking is latest-wins and unfragmented: frame_index carries the pose id's low bits
    // so a receiver can order samples without decrypting, and a stale one is dropped.
    header.frame_index = (uint32_t)sample.pose_id;
    header.fragment_index = 0;
    header.fragment_count = 1;
    header.view_index = 0;

    uint8_t datagram[kDatagramHeaderSize + sizeof(payload) + kTagSize];
    header.WriteTo(datagram);
    ProtectDatagram(*keys_, header, payload, payload_len, datagram + kDatagramHeaderSize);
    const size_t wire_len = kDatagramHeaderSize + payload_len + kTagSize;

    // MSG_DONTWAIT: a full socket buffer must never stall the frame loop. Losing a pose is
    // acceptable — the next one arrives in ~11 ms and supersedes it.
        //
        // Record WHY when it fails: the caller's "sent N failed M" counter is the only signal
        // that poses are not reaching the PC, and without errno the cause is invisible. A
        // ENOBUFS/EAGAIN burst means this socket is starved of send buffer, which is a different
        // fault from the PC rejecting them.
    if (!SendWireDatagram(datagram, wire_len)) {
            last_errno_ = errno;
            if (failed_ < 3 || (failed_ % 500) == 0) {
                CLOG("tracking: send failed (%zu bytes): %s (errno %d); %llu failed so far",
                     wire_len, std::strerror(errno), errno, (unsigned long long)failed_);
            }
        failed_++;
        return false;
    }
    sent_++;
    return true;
}

bool TrackingUplink::SendFaceEye(const FaceEyeSample& sample) {
    if ((sock_ < 0 && tcp_ == nullptr) || keys_ == nullptr || !sample.AnyValid()) return false;
    uint8_t payload[kFaceEyeWireSize];
    const size_t payload_len = EncodeFaceEyePacket(sample, payload, sizeof(payload));
    if (payload_len == 0) return false;

    DatagramHeader header;
    header.version = kProtocolVersion;
    header.channel = Channel::Tracking;
    header.session_id = kSessionId;
    header.sequence = sequence_++;
    header.frame_index = (uint32_t)sample.pose_id;
    header.fragment_index = 0;
    header.fragment_count = 1;
    header.view_index = 0;

    uint8_t datagram[kDatagramHeaderSize + sizeof(payload) + kTagSize];
    header.WriteTo(datagram);
    ProtectDatagram(*keys_, header, payload, payload_len, datagram + kDatagramHeaderSize);
    const size_t wire_len = kDatagramHeaderSize + payload_len + kTagSize;

    if (!SendWireDatagram(datagram, wire_len)) {
        failed_++;
        return false;
    }
    sent_++;
    return true;
}

bool TrackingUplink::SendWithFaceEye(const HeadSample& sample, const ControllerSample* left,
                                     const ControllerSample* right, const GazeSample* gaze,
                                     const FaceEyeSample* face_eye) {
    if (!face_eye || !face_eye->AnyValid()) {
        return Send(sample, left, right, gaze);
    }
    if ((sock_ < 0 && tcp_ == nullptr) || keys_ == nullptr || !sample.valid) return false;

    uint8_t pose_buf[900];
    const size_t pose_len = EncodePoseFrame(sample, left, right, pose_buf, sizeof(pose_buf), gaze);
    if (pose_len == 0) {
        return Send(sample, left, right, gaze);
    }

    constexpr size_t kBundleHdr = 6; // 'P','L','T','K' + uint16_t pose_len
    const size_t total_len = kBundleHdr + pose_len + kFaceEyeWireSize;
    if (total_len > kSafePayloadSize) {
        // Fallback to separate packets if the safe MTU payload cap would be exceeded.
        const bool ok = Send(sample, left, right, gaze);
        SendFaceEye(*face_eye);
        return ok;
    }

    uint8_t payload[kSafePayloadSize];
    payload[0] = 'P';
    payload[1] = 'L';
    payload[2] = 'T';
    payload[3] = 'K';
    payload[4] = static_cast<uint8_t>(pose_len & 0xFFu);
    payload[5] = static_cast<uint8_t>((pose_len >> 8) & 0xFFu);
    std::memcpy(payload + kBundleHdr, pose_buf, pose_len);
    EncodeFaceEyePacket(*face_eye, payload + kBundleHdr + pose_len, kFaceEyeWireSize);

    DatagramHeader header;
    header.version = kProtocolVersion;
    header.channel = Channel::Tracking;
    header.session_id = kSessionId;
    header.sequence = sequence_++;
    header.frame_index = (uint32_t)sample.pose_id;
    header.fragment_index = 0;
    header.fragment_count = 1;
    header.view_index = 0;

    uint8_t datagram[kDatagramHeaderSize + kSafePayloadSize + kTagSize];
    header.WriteTo(datagram);
    ProtectDatagram(*keys_, header, payload, total_len, datagram + kDatagramHeaderSize);
    const size_t wire_len = kDatagramHeaderSize + total_len + kTagSize;

    if (!SendWireDatagram(datagram, wire_len)) {
        failed_++;
        return false;
    }
    sent_++;
    return true;
}

bool TrackingUplink::SendHandTracking(const HandTrackingPacket& pkt) {
    if ((sock_ < 0 && tcp_ == nullptr) || keys_ == nullptr) return false;
    static_assert(sizeof(HandTrackingPacket) <= kSafePayloadSize, "HandTrackingPacket must fit kSafePayloadSize");

    DatagramHeader header;
    header.version = kProtocolVersion;
    header.channel = Channel::Tracking;
    header.session_id = kSessionId;
    header.sequence = sequence_++;
    header.frame_index = pkt.sequence;
    header.fragment_index = 0;
    header.fragment_count = 1;
    header.view_index = 0;

    uint8_t datagram[kDatagramHeaderSize + kHandTrackingWireSize + kTagSize];
    header.WriteTo(datagram);
    ProtectDatagram(*keys_, header, reinterpret_cast<const uint8_t*>(&pkt), kHandTrackingWireSize,
                    datagram + kDatagramHeaderSize);
    const size_t wire_len = kDatagramHeaderSize + kHandTrackingWireSize + kTagSize;

    if (!SendWireDatagram(datagram, wire_len)) {
        failed_++;
        return false;
    }
    sent_++;
    return true;
}
#endif // !_WIN32

size_t EncodeFaceEyePacket(const FaceEyeSample& sample, uint8_t* out, size_t out_capacity) {
    if (!out || out_capacity < kFaceEyeWireSize) return 0;
    FaceEyeWirePacket pkt{};
    pkt.magic = kFaceEyeMagic;
    pkt.version = kFaceEyeVersion;
    pkt.flags = 0;
    if (sample.has_gaze) pkt.flags |= kFaceEyeFlagGaze;
    if (sample.has_social_eyes) pkt.flags |= kFaceEyeFlagSocialEyes;
    if (sample.has_face) pkt.flags |= kFaceEyeFlagFace;
    if (sample.has_openness) pkt.flags |= kFaceEyeFlagOpenness;
    pkt.pose_id = sample.pose_id;
    for (int i = 0; i < 4; i++) {
        pkt.gaze_rot[i] = sample.gaze_rot[i];
        pkt.eye_l_rot[i] = sample.eye_l_rot[i];
        pkt.eye_r_rot[i] = sample.eye_r_rot[i];
    }
    pkt.openness_blink[0] = sample.left_open;
    pkt.openness_blink[1] = sample.right_open;
    pkt.openness_blink[2] = sample.left_blink;
    pkt.openness_blink[3] = sample.right_blink;
    for (int i = 0; i < kFaceExpressionCount; i++) {
        pkt.weights[i] = sample.weights[i];
    }
    std::memcpy(out, &pkt, kFaceEyeWireSize);
    return kFaceEyeWireSize;
}

} // namespace pyrolinkvr