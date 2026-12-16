#pragma once

#include <openvr_driver.h>

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <fstream>
#include <sstream>
#include <string>

namespace pyrolinkvr::bridge {

// One controller's latest state, as read from the pose channel.
struct ControllerState {
    vr::HmdQuaternion_t grip_orientation = {1, 0, 0, 0};
    vr::HmdQuaternion_t aim_orientation = {1, 0, 0, 0};
    double grip_position[3] = {};
    double aim_position[3] = {};
    double linear_velocity[3] = {};
    double angular_velocity[3] = {};
    uint32_t buttons = 0;
    float trigger = 0.0f;
    float grip = 0.0f;
    float thumbstick_x = 0.0f;
    float thumbstick_y = 0.0f;
    bool active = false;
};

// Per-eye homography parameters mapping head-parallel SteamVR renders back into native canted eye space.
struct EyeReprojParams {
    bool active = false;
    float eye_tan[4] = {};   // native frustum tangents: L, R, U, D
    float par_tan[4] = {};   // head-parallel frustum tangents: L, R, U, D
    float rot_r0[3] = {1.0f, 0.0f, 0.0f};
    float rot_r1[3] = {0.0f, 1.0f, 0.0f};
    float rot_r2[3] = {0.0f, 0.0f, 1.0f};
};

// The grip-to-device transform declared by a render model's own manifest.
struct GripTransform {
    double origin[3] = {0, 0, 0};
    double pitch_deg = 0.0;
    bool valid = false;
};

/// <summary>Hamilton product a*b, both unit quaternions in (w,x,y,z) order.</summary>
inline vr::HmdQuaternion_t quat_mul(const vr::HmdQuaternion_t& a, const vr::HmdQuaternion_t& b) {
    vr::HmdQuaternion_t r;
    r.w = a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z;
    r.x = a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y;
    r.y = a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x;
    r.z = a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w;
    return r;
}

/// <summary>Rotates v by the unit quaternion q.</summary>
inline void quat_rotate(const vr::HmdQuaternion_t& q, const double v[3], double out[3]) {
    const double tx = 2.0 * (q.y * v[2] - q.z * v[1]);
    const double ty = 2.0 * (q.z * v[0] - q.x * v[2]);
    const double tz = 2.0 * (q.x * v[1] - q.y * v[0]);
    out[0] = v[0] + q.w * tx + (q.y * tz - q.z * ty);
    out[1] = v[1] + q.w * ty + (q.z * tx - q.x * tz);
    out[2] = v[2] + q.w * tz + (q.x * ty - q.y * tx);
}

/// <summary>Canonicalises a quaternion to unit length in the w >= 0 hemisphere.</summary>
inline vr::HmdQuaternion_t normalize_quat(vr::HmdQuaternion_t q) {
    const double n = std::sqrt(q.w * q.w + q.x * q.x + q.y * q.y + q.z * q.z);
    if (n < 1e-6) return {1.0, 0.0, 0.0, 0.0};
    const double s = (q.w < 0.0 ? -1.0 : 1.0) / n;
    return {q.w * s, q.x * s, q.y * s, q.z * s};
}

/// <summary>Builds a 3x4 EyeToHead matrix from a relative eye-to-head quaternion and head-local offset.</summary>
inline vr::HmdMatrix34_t build_eye_to_head(const vr::HmdQuaternion_t& rel_in, const double local_offset[3]) {
    const vr::HmdQuaternion_t rel = normalize_quat(rel_in);
    const double w = rel.w, x = rel.x, y = rel.y, z = rel.z;
    vr::HmdMatrix34_t m{};
    m.m[0][0] = float(1 - 2 * (y * y + z * z));
    m.m[0][1] = float(2 * (x * y - z * w));
    m.m[0][2] = float(2 * (x * z + y * w));
    m.m[0][3] = float(local_offset[0]);
    m.m[1][0] = float(2 * (x * y + z * w));
    m.m[1][1] = float(1 - 2 * (x * x + z * z));
    m.m[1][2] = float(2 * (y * z - x * w));
    m.m[1][3] = float(local_offset[1]);
    m.m[2][0] = float(2 * (x * z - y * w));
    m.m[2][1] = float(2 * (y * z + x * w));
    m.m[2][2] = float(1 - 2 * (x * x + y * y));
    m.m[2][3] = float(local_offset[2]);
    return m;
}

/// <summary>Approximate yaw angle (degrees) of a unit quaternion around +Y for diagnostics.</summary>
inline double quat_yaw_deg(const vr::HmdQuaternion_t& q) {
    const double siny = 2.0 * (q.w * q.y + q.x * q.z);
    const double cosy = 1.0 - 2.0 * (q.y * q.y + q.z * q.z);
    return std::atan2(siny, cosy) * (180.0 / 3.14159265358979323846);
}

inline vr::HmdQuaternion_t matrix_rotation(const vr::HmdMatrix34_t& m) {
    vr::HmdQuaternion_t q;
    const float trace = m.m[0][0] + m.m[1][1] + m.m[2][2];
    if (trace > 0.0f) {
        const float s = std::sqrt(trace + 1.0f) * 2.0f;
        q.w = 0.25f * s;
        q.x = (m.m[2][1] - m.m[1][2]) / s;
        q.y = (m.m[0][2] - m.m[2][0]) / s;
        q.z = (m.m[1][0] - m.m[0][1]) / s;
    } else if (m.m[0][0] > m.m[1][1] && m.m[0][0] > m.m[2][2]) {
        const float s = std::sqrt(1.0f + m.m[0][0] - m.m[1][1] - m.m[2][2]) * 2.0f;
        q.w = (m.m[2][1] - m.m[1][2]) / s;
        q.x = 0.25f * s;
        q.y = (m.m[0][1] + m.m[1][0]) / s;
        q.z = (m.m[0][2] + m.m[2][0]) / s;
    } else if (m.m[1][1] > m.m[2][2]) {
        const float s = std::sqrt(1.0f + m.m[1][1] - m.m[0][0] - m.m[2][2]) * 2.0f;
        q.w = (m.m[0][2] - m.m[2][0]) / s;
        q.x = (m.m[0][1] + m.m[1][0]) / s;
        q.y = 0.25f * s;
        q.z = (m.m[1][2] + m.m[2][1]) / s;
    } else {
        const float s = std::sqrt(1.0f + m.m[2][2] - m.m[0][0] - m.m[1][1]) * 2.0f;
        q.w = (m.m[1][0] - m.m[0][1]) / s;
        q.x = (m.m[0][2] + m.m[2][0]) / s;
        q.y = (m.m[1][2] + m.m[2][1]) / s;
        q.z = 0.25f * s;
    }
    return q;
}

/// <summary>Computes head-parallel bounding tangents and inverse-canting homography parameters.</summary>
inline EyeReprojParams compute_eye_reproj(const float fov[4], const vr::HmdQuaternion_t& rel_in, bool parallel_projections) {
    EyeReprojParams out{};
    const float tanL = std::tan(fov[0]);
    const float tanR = std::tan(fov[1]);
    const float tanU = std::tan(fov[2]);
    const float tanD = std::tan(fov[3]);
    out.eye_tan[0] = tanL; out.eye_tan[1] = tanR; out.eye_tan[2] = tanU; out.eye_tan[3] = tanD;
    out.par_tan[0] = tanL; out.par_tan[1] = tanR; out.par_tan[2] = tanU; out.par_tan[3] = tanD;

    const vr::HmdQuaternion_t rel = normalize_quat(rel_in);
    if (!parallel_projections || (1.0 - std::min(1.0, std::fabs(rel.w))) <= 1e-6) {
        return out;
    }

    const double xs[3] = {tanL, 0.5 * (tanL + tanR), tanR};
    const double ys[3] = {tanU, 0.5 * (tanU + tanD), tanD};
    double min_x = 1e9, max_x = -1e9, min_y = 1e9, max_y = -1e9;
    for (double tx : xs) {
        for (double ty : ys) {
            const double v_eye[3] = {tx, ty, -1.0};
            double v_head[3] = {};
            quat_rotate(rel, v_eye, v_head);
            if (-v_head[2] <= 0.05) return out;
            const double px = v_head[0] / (-v_head[2]);
            const double py = v_head[1] / (-v_head[2]);
            if (px < min_x) min_x = px;
            if (px > max_x) max_x = px;
            if (py < min_y) min_y = py;
            if (py > max_y) max_y = py;
        }
    }
    if (max_x <= min_x || max_y <= min_y) return out;

    const double zero[3] = {0.0, 0.0, 0.0};
    const vr::HmdMatrix34_t r = build_eye_to_head(rel, zero);
    out.active = true;
    out.par_tan[0] = float(min_x);
    out.par_tan[1] = float(max_x);
    out.par_tan[2] = float(max_y);
    out.par_tan[3] = float(min_y);
    for (int k = 0; k < 3; ++k) {
        out.rot_r0[k] = r.m[0][k];
        out.rot_r1[k] = r.m[1][k];
        out.rot_r2[k] = r.m[2][k];
    }
    return out;
}

inline bool json_vec3(const std::string& text, size_t from, const char* key, double out[3]) {
    const size_t k = text.find(key, from);
    if (k == std::string::npos) return false;
    const size_t open = text.find('[', k);
    if (open == std::string::npos) return false;
    const size_t close = text.find(']', open);
    if (close == std::string::npos) return false;
    const std::string body = text.substr(open + 1, close - open - 1);
    size_t pos = 0;
    for (int i = 0; i < 3; ++i) {
        const size_t comma = body.find(',', pos);
        const std::string token = body.substr(pos, comma == std::string::npos ? comma : comma - pos);
        try { out[i] = std::stod(token); } catch (...) { return false; }
        if (comma == std::string::npos) return i == 2;
        pos = comma + 1;
    }
    return true;
}

inline GripTransform parse_grip_transform_json(const std::string& text) {
    GripTransform t;
    const size_t grip = text.find("\"openxr_grip\"");
    if (grip == std::string::npos) return t;
    const size_t end = text.find("\"component_local\"", grip);
    const size_t limit = end == std::string::npos ? text.size() : text.find('}', text.find('}', end) + 1);
    const std::string block = text.substr(grip, limit > grip ? limit - grip : std::string::npos);
    double rot[3] = {};
    if (!json_vec3(block, 0, "\"origin\"", t.origin)) return t;
    if (!json_vec3(block, 0, "\"rotate_xyz\"", rot)) return t;

    double body_rot[3] = {};
    const size_t body = text.find("\"body\"");
    bool flipped = false;
    if (body != std::string::npos && json_vec3(text, body, "\"rotate_xyz\"", body_rot)) {
        const double yaw = std::fmod(std::fabs(body_rot[1]), 360.0);
        flipped = yaw > 90.0 && yaw < 270.0;
    }
    t.pitch_deg = flipped ? -rot[0] : rot[0];
    t.valid = true;
    return t;
}

inline GripTransform load_grip_transform(const std::string& manifest_path) {
    std::ifstream file(manifest_path);
    if (!file) return {};
    const std::string text((std::istreambuf_iterator<char>(file)), std::istreambuf_iterator<char>());
    return parse_grip_transform_json(text);
}

inline void grip_to_device(const ControllerState& s, const GripTransform& t,
                           double pos_out[3], vr::HmdQuaternion_t& rot_out) {
    const vr::HmdQuaternion_t grip{s.grip_orientation.w, s.grip_orientation.x,
                                   s.grip_orientation.y, s.grip_orientation.z};
    if (!t.valid) {
        for (int i = 0; i < 3; ++i) pos_out[i] = s.grip_position[i];
        rot_out = grip;
        return;
    }
    const double half = t.pitch_deg * 3.14159265358979323846 / 360.0;
    const vr::HmdQuaternion_t grip_rot{std::cos(half), std::sin(half), 0.0, 0.0};

    const vr::HmdQuaternion_t inv_rot{grip_rot.w, -grip_rot.x, -grip_rot.y, -grip_rot.z};
    double inv_pos[3];
    quat_rotate(inv_rot, t.origin, inv_pos);
    for (int i = 0; i < 3; ++i) inv_pos[i] = -inv_pos[i];

    double offset[3];
    quat_rotate(grip, inv_pos, offset);
    for (int i = 0; i < 3; ++i) pos_out[i] = s.grip_position[i] + offset[i];
    rot_out = quat_mul(grip, inv_rot);
}

// Rate-limited, anti-windup VSync phase trimmer: aligns initial PC-to-headset phase without
// allowing noisy oscillations or a pinned bias to drag PC VSync continuously below target rate.
// Optional drift compensation learns small persistent PC-vs-headset crystal clock skew so
// steady-state phaseErr settles near 0 without limit-cycle hunting.
struct VsyncPhaseSlew {
    // Allow >1.3x frame period so game launches/pipeline depth shifts can pull all the way to
    // target lead without saturating prematurely, while still halting runaway pinned biases.
    static constexpr double kMaxAccumPeriodFactor = 1.35;
    static constexpr double kMaxStepUs = 45.0;
    static constexpr double kMaxDriftStepUs = 1.5; // +/-120 ppm max steady-state drift trim
    static constexpr double kDriftGain = 0.015;
    static constexpr double kDriftReverseBleed = 0.85;

    double remaining_us = 0.0;
    double accum_slew_us = 0.0;
    double drift_us_per_frame = 0.0;
    bool saturated = false;
    bool enable_drift_comp = false;
    uint32_t last_seq = 0;
    uint32_t deadband_streak = 0;

    void reset() {
        remaining_us = 0.0;
        accum_slew_us = 0.0;
        drift_us_per_frame = 0.0;
        saturated = false;
        last_seq = 0;
        deadband_streak = 0;
    }

    void apply_drift_trim(float phase_err_ms) {
        if (!enable_drift_comp) return;
        // Bleed opposing integral memory rapidly when phase sign flips so transient jitter pulses
        // never drag VSync past target lead into a sawtooth oscillation.
        if ((phase_err_ms > 0.0f && drift_us_per_frame < 0.0) ||
            (phase_err_ms < 0.0f && drift_us_per_frame > 0.0)) {
            drift_us_per_frame *= kDriftReverseBleed;
        }
        const double clamped_err = (std::min)(2.0, (std::max)(-2.0, double(phase_err_ms)));
        drift_us_per_frame += clamped_err * kDriftGain;
        drift_us_per_frame = (std::min)(kMaxDriftStepUs, (std::max)(-kMaxDriftStepUs, drift_us_per_frame));
    }

    void on_feedback(uint32_t phase_seq, float phase_err_ms, double period_us) {
        if (phase_seq == last_seq) return;
        last_seq = phase_seq;
        if (phase_seq == 0 || !std::isfinite(phase_err_ms)) {
            reset();
            return;
        }
        if (std::fabs(phase_err_ms) < 1.0f) {
            remaining_us = 0.0;
            deadband_streak++;
            // Re-center cumulative slew once 3 consecutive windows (~300 ms) sit near lock so
            // historical game-startup phase shifts never pin future corrections against the wall.
            if (deadband_streak >= 3) {
                accum_slew_us = 0.0;
                saturated = false;
            }
            apply_drift_trim(phase_err_ms);
            return;
        }
        deadband_streak = 0;
        if (saturated) {
            if ((phase_err_ms > 0.0f) == (accum_slew_us > 0.0)) {
                remaining_us = 0.0;
                return;
            }
            // Allow steering back toward center without wiping net accum_slew_us history.
            saturated = false;
        }
        (void)period_us;
        const double raw_us = double(phase_err_ms) * 1000.0;
        const double gain = enable_drift_comp ? 0.16 : 0.65;
        remaining_us = (std::min)(9000.0, (std::max)(-9000.0, raw_us)) * gain;
        apply_drift_trim(phase_err_ms);
    }

    double next_step_us(double period_us) {
        const double drift = enable_drift_comp ? drift_us_per_frame : 0.0;
        if (saturated || std::fabs(remaining_us) < 0.5) {
            remaining_us = 0.0;
            return drift;
        }
        const double step_cap = enable_drift_comp ? 10.0 : kMaxStepUs;
        double step = (std::min)(step_cap, (std::max)(-step_cap, remaining_us));
        const double limit_us = (period_us > 0.0 ? period_us : 12500.0) * kMaxAccumPeriodFactor;
        const double room = (step > 0.0) ? (limit_us - accum_slew_us) : (limit_us + accum_slew_us);
        if (room <= 0.5) {
            saturated = true;
            remaining_us = 0.0;
            return drift;
        }
        if (std::fabs(step) > room) {
            step = (step > 0.0) ? room : -room;
            saturated = true;
            remaining_us = 0.0;
        } else {
            remaining_us -= step;
        }
        accum_slew_us += step;
        return step + drift;
    }
};

// Computes pre-vsync pose-push lead (us) from SteamVR's measured RunningStart timing
// (NewPosesReadyMs / CompositorRenderStartMs) so poses latch cleanly before SteamVR samples tracking.
inline double compute_pose_latch_lead_us(double new_poses_ready_ms, double comp_start_ms, double period_us) {
    const double safe_period_us = period_us > 1000.0 ? period_us : 12500.0;
    constexpr double kMinLeadUs = 650.0;
    const double max_lead_us = safe_period_us * 0.45;
    double earliest_ms = 0.0;
    if (std::isfinite(new_poses_ready_ms) && new_poses_ready_ms < -0.05) {
        earliest_ms = new_poses_ready_ms;
    }
    if (std::isfinite(comp_start_ms) && comp_start_ms < -0.05 &&
        (earliest_ms >= 0.0 || comp_start_ms < earliest_ms)) {
        earliest_ms = comp_start_ms;
    }
    if (earliest_ms >= -0.05) {
        return kMinLeadUs;
    }
    const double target_us = (-earliest_ms) * 1000.0 + 400.0;
    return (std::min)(max_lead_us, (std::max)(kMinLeadUs, target_us));
}

struct PoseComponentLocal {
    bool present = false;
    float origin[3] = {0.0f, 0.0f, 0.0f};
    float rotation[4] = {1.0f, 0.0f, 0.0f, 0.0f}; // w, x, y, z
};

struct ControllerPoseManifest {
    PoseComponentLocal grip;
    PoseComponentLocal handgrip;
    PoseComponentLocal openxr_grip;
    PoseComponentLocal openxr_aim;
    PoseComponentLocal openxr_handmodel;
    PoseComponentLocal openxr_pinch;
    PoseComponentLocal openxr_poke;
    PoseComponentLocal tip;

    PoseComponentLocal ResolveAnatomicalAnchor() const {
        if (openxr_handmodel.present) {
            return openxr_handmodel;
        }
        if (openxr_aim.present) {
            PoseComponentLocal anchor = openxr_aim;
            if (openxr_grip.present) {
                anchor.origin[0] = openxr_grip.origin[0];
                anchor.origin[1] = openxr_grip.origin[1];
                anchor.origin[2] = openxr_grip.origin[2];
            }
            return anchor;
        }
        if (openxr_grip.present) {
            return openxr_grip;
        }
        PoseComponentLocal identity;
        identity.present = true;
        return identity;
    }

    const char* ResolveAnatomicalAnchorName() const {
        if (openxr_handmodel.present) return "openxr_handmodel";
        if (openxr_aim.present)       return "openxr_aim";
        if (openxr_grip.present)      return "openxr_grip";
        return "identity";
    }
};

// SteamVR render-model rotate_xyz (degrees) -> Quat (w,x,y,z): Rz(z) * Ry(y) * Rx(x)
inline void SteamVrRotateXyzDegToQuat(float rx_deg, float ry_deg, float rz_deg, float out_q[4]) {
    constexpr float kDegToRad = 3.14159265358979323846f / 180.0f;
    const float hx = 0.5f * rx_deg * kDegToRad;
    const float hy = 0.5f * ry_deg * kDegToRad;
    const float hz = 0.5f * rz_deg * kDegToRad;
    const float cx = std::cos(hx), sx = std::sin(hx);
    const float cy = std::cos(hy), sy = std::sin(hy);
    const float cz = std::cos(hz), sz = std::sin(hz);
    // Rz(z) * Ry(y) * Rx(x)
    const float w = cz * cy * cx + sz * sy * sx;
    const float x = cz * cy * sx - sz * sy * cx;
    const float y = cz * sy * cx + sz * cy * sx;
    const float z = sz * cy * cx - cz * sy * sx;
    const float n = std::sqrt(w * w + x * x + y * y + z * z);
    if (n > 1e-6f) {
        out_q[0] = w / n; out_q[1] = x / n; out_q[2] = y / n; out_q[3] = z / n;
    } else {
        out_q[0] = 1.0f; out_q[1] = 0.0f; out_q[2] = 0.0f; out_q[3] = 0.0f;
    }
}

inline bool ParseJsonVec3(const std::string& block, const char* key, float out[3]) {
    const std::string needle = std::string("\"") + key + "\"";
    size_t pos = block.find(needle);
    if (pos == std::string::npos) return false;
    pos = block.find('[', pos + needle.size());
    if (pos == std::string::npos) return false;
    const size_t end = block.find(']', pos);
    if (end == std::string::npos) return false;
    std::string inner = block.substr(pos + 1, end - pos - 1);
    for (char& c : inner) {
        if (c == ',') c = ' ';
    }
    std::istringstream iss(inner);
    return static_cast<bool>(iss >> out[0] >> out[1] >> out[2]);
}

inline bool ExtractJsonObjectBlock(const std::string& json, const char* comp_name, std::string& out_block) {
    const std::string needle = std::string("\"") + comp_name + "\"";
    const size_t pos = json.find(needle);
    if (pos == std::string::npos) return false;
    const size_t brace = json.find('{', pos + needle.size());
    if (brace == std::string::npos) return false;
    int depth = 0;
    for (size_t i = brace; i < json.size(); ++i) {
        if (json[i] == '{') ++depth;
        else if (json[i] == '}') {
            if (--depth == 0) {
                out_block = json.substr(brace, i - brace + 1);
                return true;
            }
        }
    }
    return false;
}

inline bool ParseControllerPoseManifestJson(const std::string& json, ControllerPoseManifest& out) {
    out = ControllerPoseManifest{};
    std::string components_block;
    if (!ExtractJsonObjectBlock(json, "components", components_block)) return false;

    auto parse_comp = [&](const char* name, PoseComponentLocal& dst) {
        std::string comp_block;
        if (!ExtractJsonObjectBlock(components_block, name, comp_block)) return;
        std::string local_block;
        if (!ExtractJsonObjectBlock(comp_block, "component_local", local_block)) return;
        float orig[3] = {0.0f, 0.0f, 0.0f};
        float rot[3]  = {0.0f, 0.0f, 0.0f};
        const bool has_orig = ParseJsonVec3(local_block, "origin", orig);
        const bool has_rot  = ParseJsonVec3(local_block, "rotate_xyz", rot);
        if (has_orig || has_rot) {
            dst.present = true;
            dst.origin[0] = orig[0]; dst.origin[1] = orig[1]; dst.origin[2] = orig[2];
            SteamVrRotateXyzDegToQuat(rot[0], rot[1], rot[2], dst.rotation);
        }
    };

    parse_comp("grip",             out.grip);
    parse_comp("handgrip",         out.handgrip);
    parse_comp("openxr_grip",      out.openxr_grip);
    parse_comp("openxr_aim",       out.openxr_aim);
    parse_comp("openxr_handmodel", out.openxr_handmodel);
    parse_comp("openxr_pinch",     out.openxr_pinch);
    parse_comp("openxr_poke",      out.openxr_poke);
    parse_comp("tip",              out.tip);

    return out.openxr_handmodel.present || out.openxr_aim.present ||
           out.openxr_grip.present || out.handgrip.present || out.grip.present;
}

inline bool LoadControllerPoseManifestFile(const std::string& path, ControllerPoseManifest& out) {
    std::ifstream ifs(path);
    if (!ifs.is_open()) return false;
    std::ostringstream oss;
    oss << ifs.rdbuf();
    return ParseControllerPoseManifestJson(oss.str(), out);
}

} // namespace pyrolinkvr::bridge
