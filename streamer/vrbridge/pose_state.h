#pragma once

#include "hand_tracking_channel.h"
#include "vr_math.h"

#include <atomic>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <map>
#include <mutex>
#include <string>

namespace pyrolinkvr::bridge {

constexpr uint64_t kUniverseId = 47310;

// Derives a deterministic per-headset SteamVR tracking universe ID from the HMD model
// name so floor/chaperone offsets saved for one headset never bleed onto another headset.
inline uint64_t ComputeHeadsetUniverseId(const std::string& hmd_model_number) {
    if (hmd_model_number.empty() || hmd_model_number == "PyrolinkVR HMD") {
        return kUniverseId;
    }
    uint32_t h = 2166136261u; // FNV-1a 32-bit
    for (unsigned char c : hmd_model_number) {
        h ^= c;
        h *= 16777619u;
    }
    return kUniverseId + static_cast<uint64_t>((h % 65535u) + 1u);
}

struct PoseState {
    ControllerState left;
    ControllerState right;
    std::atomic<uint64_t> id{0};
    std::mutex mutex;
    std::condition_variable arrived;
    vr::HmdQuaternion_t orientation = {1, 0, 0, 0};
    double position[3] = {0, 1.6, 0};
    double linear_velocity[3] = {};
    double angular_velocity[3] = {};
    float fov[4] = {};
    float fov2[4] = {};
    bool have_fov = false;
    float eye_left[3] = {};
    float eye_right[3] = {};
    vr::HmdQuaternion_t eye_left_rot{1, 0, 0, 0};
    vr::HmdQuaternion_t eye_right_rot{1, 0, 0, 0};
    bool have_eyes = false;
    EyeReprojParams reproj[2] = {};
    float refresh_hz = 0.0f;
    float phase_err_ms = 0.0f;
    uint32_t phase_seq = 0;
    bool debug_log = false;
    std::atomic<bool> in_steamvr_void{true};
    std::atomic<uint32_t> void_hand_color{1}; // Default: StealthCarbon
    std::atomic<bool> scene_changed{false};
    std::atomic<uint64_t> last_vsync_us{0};
    std::atomic<uint64_t> latest_recv_us{0};
    // Set by HandTrackerDevice when optical bare-hand tracking has taken over a side (0=L, 1=R).
    std::atomic<bool> bare_hand_active[2]{{false}, {false}};
    std::atomic<bool> hmd_connected{false};

    // Live 26-joint world-space hand snapshots published by HandTrackerDevice for the
    // DirectMode SteamVR void hand renderer (0 = left, 1 = right).
    struct VoidHandSnapshot {
        bool active = false;
        float pinch = 0.0f;
        pyrolinkvr::PackedHandJoint joints[pyrolinkvr::kHandJointCount]{};
    };
    std::mutex void_hand_mutex;
    VoidHandSnapshot void_hands[2]{};

    struct PoseEntry {
        vr::HmdQuaternion_t rot{1, 0, 0, 0};
        double pos[3] = {0, 0, 0};
        uint64_t recv_us = 0;
    };
    std::map<uint64_t, PoseEntry> history;

    void remember(uint64_t pose_id, const vr::HmdQuaternion_t& rotation, const double p[3], uint64_t recv_us = 0) {
        if (!history.empty() && pose_id < history.rbegin()->first) {
            history.clear();
        }
        PoseEntry e;
        e.rot = rotation;
        for (int i = 0; i < 3; ++i) e.pos[i] = p[i];
        e.recv_us = recv_us;
        history[pose_id] = e;
        while (history.size() > 512) history.erase(history.begin());
    }

    uint64_t recv_us_for(uint64_t pose_id) const {
        auto it = history.find(pose_id);
        return it != history.end() ? it->second.recv_us : 0;
    }

    uint64_t best_match(const vr::HmdQuaternion_t& rotation, const double p[3]) const {
        uint64_t best = 0;
        double best_distance = 1e9;
        for (auto it = history.rbegin(); it != history.rend(); ++it) {
            const vr::HmdQuaternion_t& q = it->second.rot;
            const double d_pos = std::abs(q.w - rotation.w) + std::abs(q.x - rotation.x) +
                                 std::abs(q.y - rotation.y) + std::abs(q.z - rotation.z);
            const double d_neg = std::abs(q.w + rotation.w) + std::abs(q.x + rotation.x) +
                                 std::abs(q.y + rotation.y) + std::abs(q.z + rotation.z);
            const double q_dist = std::min(d_pos, d_neg);
            const double p_dist = 0.25 * (std::abs(it->second.pos[0] - p[0]) +
                                          std::abs(it->second.pos[1] - p[1]) +
                                          std::abs(it->second.pos[2] - p[2]));
            const double distance = q_dist + p_dist;
            if (distance < best_distance) {
                best_distance = distance;
                best = it->first;
                if (best_distance < 1e-4) break;
            }
        }
        if (best_distance < 0.05 && best != 0) return best;

        // Frame Generation (e.g. DLSS-FG / Cyberpunk VR / OFXR-Bridge) synthesizes intermediate
        // poses halfway between two real frames. Check adjacent segments in history and accept
        // the closer endpoint within a widened 0.18 tolerance before falling back to latest_id.
        if (history.size() >= 2) {
            auto prev = history.rbegin();
            auto cur = std::next(prev);
            for (; cur != history.rend(); ++prev, ++cur) {
                const auto& a = prev->second;
                const auto& b = cur->second;
                // Align b's quaternion hemisphere to a.
                const double dot_ab = a.rot.w * b.rot.w + a.rot.x * b.rot.x +
                                      a.rot.y * b.rot.y + a.rot.z * b.rot.z;
                const double sgn = dot_ab < 0.0 ? -1.0 : 1.0;
                const vr::HmdQuaternion_t mid_q{
                    0.5 * (a.rot.w + sgn * b.rot.w),
                    0.5 * (a.rot.x + sgn * b.rot.x),
                    0.5 * (a.rot.y + sgn * b.rot.y),
                    0.5 * (a.rot.z + sgn * b.rot.z),
                };
                const double mn = std::sqrt(mid_q.w * mid_q.w + mid_q.x * mid_q.x +
                                            mid_q.y * mid_q.y + mid_q.z * mid_q.z);
                if (mn > 1e-6) {
                    const vr::HmdQuaternion_t nq{mid_q.w / mn, mid_q.x / mn, mid_q.y / mn, mid_q.z / mn};
                    const double d_pos = std::abs(nq.w - rotation.w) + std::abs(nq.x - rotation.x) +
                                         std::abs(nq.y - rotation.y) + std::abs(nq.z - rotation.z);
                    const double d_neg = std::abs(nq.w + rotation.w) + std::abs(nq.x + rotation.x) +
                                         std::abs(nq.y + rotation.y) + std::abs(nq.z + rotation.z);
                    const double q_dist = std::min(d_pos, d_neg);
                    const double p_dist = 0.25 * (
                        std::abs(0.5 * (a.pos[0] + b.pos[0]) - p[0]) +
                        std::abs(0.5 * (a.pos[1] + b.pos[1]) - p[1]) +
                        std::abs(0.5 * (a.pos[2] + b.pos[2]) - p[2]));
                    const double distance = q_dist + p_dist;
                    if (distance < best_distance) {
                        best_distance = distance;
                        best = prev->first;
                    }
                }
            }
        }
        return (best_distance <= 0.18 && best != 0) ? best : 0;
    }
};

} // namespace pyrolinkvr::bridge
