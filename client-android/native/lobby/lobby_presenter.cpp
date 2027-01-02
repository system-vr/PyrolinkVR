#include "lobby_presenter.h"
#include "clock.h"
#include "openxr/xr_session.h"

#include <algorithm>
#include <cmath>
#include <vector>

namespace pyrolinkvr {
namespace {

constexpr float kPanelW = 1.92f;
constexpr float kPanelH = 1.20f;

void QRot(const float q[4], const float v[3], float out[3]) {
    const float tx = 2.0f * (q[1] * v[2] - q[2] * v[1]);
    const float ty = 2.0f * (q[2] * v[0] - q[0] * v[2]);
    const float tz = 2.0f * (q[0] * v[1] - q[1] * v[0]);
    out[0] = v[0] + q[3] * tx + (q[1] * tz - q[2] * ty);
    out[1] = v[1] + q[3] * ty + (q[2] * tx - q[0] * tz);
    out[2] = v[2] + q[3] * tz + (q[0] * ty - q[1] * tx);
}

float Dot3(const float a[3], const float b[3]) {
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
}

void Cross3(const float a[3], const float b[3], float out[3]) {
    out[0] = a[1] * b[2] - a[2] * b[1];
    out[1] = a[2] * b[0] - a[0] * b[2];
    out[2] = a[0] * b[1] - a[1] * b[0];
}

void ProjectPoint(const float pw[3], const XrPosef& ep, const XrFovf& f, float out[4]) {
    const float dp[3] = {pw[0] - ep.position.x, pw[1] - ep.position.y, pw[2] - ep.position.z};
    const float q_inv[4] = {-ep.orientation.x, -ep.orientation.y, -ep.orientation.z, ep.orientation.w};
    float v[3]{};
    QRot(q_inv, dp, v);
    const float tan_l = tanf(f.angleLeft);
    const float tan_r = tanf(f.angleRight);
    const float tan_u = tanf(f.angleUp);
    const float tan_d = tanf(f.angleDown);
    const float span_x = (tan_r - tan_l) > 0.01f ? (tan_r - tan_l) : 1.0f;
    const float span_y = (tan_u - tan_d) > 0.01f ? (tan_u - tan_d) : 1.0f;
    out[0] = (2.0f * v[0] + (tan_r + tan_l) * v[2]) / span_x;
    out[1] = (-2.0f * v[1] - (tan_u + tan_d) * v[2]) / span_y;
    out[2] = 0.0f;
    out[3] = -v[2];
}

} // namespace

void LobbyPresenter::InitSession(const std::string& host_ip, int port, int req_height,
                                 int req_refresh_hz, int floor_target_cm, bool in_lobby) {
    {
        std::lock_guard<std::mutex> lk(mutex_);
        connect_pending_ = false;
        connect_host_ = host_ip;
        connect_port_ = port;
        connect_height_ = req_height;
        connect_hz_ = req_refresh_hz;
        connect_floor_cm_ = floor_target_cm;
        panel_inited_ = false;
        input_ = InputState{};
        input_.in_lobby = in_lobby;
    }
    prev_trigger_[0] = prev_trigger_[1] = false;
    prev_recenter_[0] = prev_recenter_[1] = false;
}

void LobbyPresenter::QueueConnect(const std::string& host_ip, int port, int req_height,
                                  int req_refresh_hz, int floor_target_cm) {
    std::lock_guard<std::mutex> lk(mutex_);
    connect_host_ = host_ip;
    connect_port_ = port;
    connect_height_ = req_height;
    connect_hz_ = req_refresh_hz;
    connect_floor_cm_ = floor_target_cm;
    connect_pending_ = true;
    input_.in_lobby = false;
}

bool LobbyPresenter::TryConsumePendingConnect(ConnectRequest& out_req) {
    std::lock_guard<std::mutex> lk(mutex_);
    if (!connect_pending_) return false;
    connect_pending_ = false;
    out_req.host = connect_host_;
    out_req.port = connect_port_;
    out_req.height = connect_height_;
    out_req.hz = connect_hz_;
    out_req.floor_cm = connect_floor_cm_;
    input_.in_lobby = false;
    return true;
}

void LobbyPresenter::EnterLobby() {
    {
        std::lock_guard<std::mutex> lk(mutex_);
        input_.in_lobby = true;
        panel_inited_ = false;
    }
    prev_trigger_[0] = prev_trigger_[1] = false;
    prev_recenter_[0] = prev_recenter_[1] = false;
}

void LobbyPresenter::ExitLobby() {
    std::lock_guard<std::mutex> lk(mutex_);
    input_.in_lobby = false;
}

void LobbyPresenter::RequestRecenter() {
    recenter_requested_.store(true, std::memory_order_release);
}

void LobbyPresenter::ResetBackdropClock() {
    backdrop_start_ms_ = SteadyNowMs();
}

LobbyPresenter::InputState LobbyPresenter::GetInput() const {
    std::lock_guard<std::mutex> lk(mutex_);
    return input_;
}

void LobbyPresenter::UpdatePanelAnchor(const XrSessionManager& xr) {
    const bool want_recenter = recenter_requested_.exchange(false, std::memory_order_acq_rel);
    if ((!panel_inited_ || want_recenter) && xr.have_pose) {
        const float hq[4] = {
            xr.head_pose.orientation.x, xr.head_pose.orientation.y,
            xr.head_pose.orientation.z, xr.head_pose.orientation.w
        };
        const float z_neg[3] = {0.0f, 0.0f, -1.0f};
        float wf[3]{};
        QRot(hq, z_neg, wf);
        const float xz = std::sqrt(wf[0] * wf[0] + wf[2] * wf[2]);
        const float fx = xz > 1e-4f ? (wf[0] / xz) : 0.0f;
        const float fz = xz > 1e-4f ? (wf[2] / xz) : -1.0f;
        panel_center_[0] = xr.head_pose.position.x + fx * 2.15f;
        panel_center_[1] = xr.head_pose.position.y - 0.04f;
        panel_center_[2] = xr.head_pose.position.z + fz * 2.15f;
        panel_right_[0] = -fz;
        panel_right_[1] = 0.0f;
        panel_right_[2] = fx;
        panel_down_[0] = 0.0f;
        panel_down_[1] = -1.0f;
        panel_down_[2] = 0.0f;
        panel_normal_[0] = -fx;
        panel_normal_[1] = 0.0f;
        panel_normal_[2] = -fz;
        // OpenXR quad local +X = panel_right_ (-fz,0,fx), +Y = (0,1,0), +Z = panel_normal_ (-fx,0,-fz).
        const float yaw = std::atan2(-fx, -fz);
        panel_orientation_[0] = 0.0f;
        panel_orientation_[1] = std::sin(0.5f * yaw);
        panel_orientation_[2] = 0.0f;
        panel_orientation_[3] = std::cos(0.5f * yaw);
        panel_inited_ = true;
    }
}

int LobbyPresenter::SampleControllerRays(XrSessionManager& xr, const float p00[3], PointerRay rays[2]) {
    const float floor_off = xr.floor_height_offset();
    int active_hands = 0;
    for (int h = 0; h < 2; h++) {
        const auto& hs = xr.hand(h);
        const bool ctrl_touched = hs.active && (hs.buttons != 0 || hs.trigger > 0.05f || hs.squeeze > 0.05f);

        bool use_bare_hand = false;
        const PackedHandState* opt_hand = nullptr;
        if (!ctrl_touched && xr.has_hand_tracking_packet()) {
            const auto& pkt = xr.hand_tracking_packet();
            const auto& ph = (h == 1) ? pkt.right : pkt.left;
            const bool is_active = (ph.flags & kHandFlagActive) != 0;
            const bool is_optical = (ph.flags & kHandFlagOptical) != 0;
            const bool is_ctrl_src = (ph.flags & kHandFlagController) != 0;
            if (is_active && !is_ctrl_src && (is_optical || !hs.active) &&
                (ph.joints[1].flags & kJointPositionValid) != 0 &&
                (ph.joints[7].flags & kJointPositionValid) != 0) {
                use_bare_hand = true;
                opt_hand = &ph;
            }
        }

        if (!hs.active && !use_bare_hand) {
            prev_trigger_[h] = false;
            prev_recenter_[h] = false;
            continue;
        }
        active_hands++;
        rays[h].valid = true;

        bool pinch_down = false;
        if (use_bare_hand && opt_hand != nullptr) {
            const auto& aim = xr.GetHandAimState(h);
            if (aim.valid) {
                // aim.aim_pose is already in raw reference_space_ (no floor_height_offset applied).
                rays[h].origin[0] = aim.aim_pose.position.x;
                rays[h].origin[1] = aim.aim_pose.position.y;
                rays[h].origin[2] = aim.aim_pose.position.z;
                const float q_aim[4] = {
                    aim.aim_pose.orientation.x,
                    aim.aim_pose.orientation.y,
                    aim.aim_pose.orientation.z,
                    aim.aim_pose.orientation.w
                };
                const float z_neg[3] = {0.0f, 0.0f, -1.0f};
                QRot(q_aim, z_neg, rays[h].dir);
                pinch_down = aim.index_pinching || (aim.pinch_strength_index >= 0.85f);
            } else {
                // Fallback for runtimes without XR_FB_hand_tracking_aim:
                // origin at index proximal knuckle (joint 7), direction along wrist (joint 1) -> index proximal (joint 7).
                const auto& wrist = opt_hand->joints[1];
                const auto& idx_prox = opt_hand->joints[7];
                rays[h].origin[0] = idx_prox.px;
                rays[h].origin[1] = idx_prox.py - floor_off;
                rays[h].origin[2] = idx_prox.pz;
                const float dx = idx_prox.px - wrist.px;
                const float dy = idx_prox.py - wrist.py;
                const float dz = idx_prox.pz - wrist.pz;
                const float len = std::sqrt(dx * dx + dy * dy + dz * dz);
                if (len > 1e-4f) {
                    rays[h].dir[0] = dx / len;
                    rays[h].dir[1] = dy / len;
                    rays[h].dir[2] = dz / len;
                } else {
                    rays[h].dir[0] = 0.0f; rays[h].dir[1] = 0.0f; rays[h].dir[2] = -1.0f;
                }
                // Pinch click with hysteresis: engage at < 2.5 cm, release at > 3.8 cm.
                if ((opt_hand->joints[5].flags & kJointPositionValid) != 0 &&
                    (opt_hand->joints[10].flags & kJointPositionValid) != 0) {
                    const float px = opt_hand->joints[5].px - opt_hand->joints[10].px;
                    const float py = opt_hand->joints[5].py - opt_hand->joints[10].py;
                    const float pz = opt_hand->joints[5].pz - opt_hand->joints[10].pz;
                    const float dist = std::sqrt(px * px + py * py + pz * pz);
                    pinch_down = prev_trigger_[h] ? (dist < 0.038f) : (dist < 0.025f);
                }
            }
        } else {
            rays[h].origin[0] = hs.aim_position[0];
            rays[h].origin[1] = hs.aim_position[1] - floor_off;
            rays[h].origin[2] = hs.aim_position[2];
            const float z_neg[3] = {0.0f, 0.0f, -1.0f};
            QRot(hs.aim_orientation, z_neg, rays[h].dir);
        }

        if (panel_inited_) {
            const float denom = Dot3(rays[h].dir, panel_normal_);
            if (denom < -0.04f) {
                const float diff[3] = {
                    panel_center_[0] - rays[h].origin[0],
                    panel_center_[1] - rays[h].origin[1],
                    panel_center_[2] - rays[h].origin[2],
                };
                const float t = Dot3(diff, panel_normal_) / denom;
                if (t > 0.08f && t < 8.0f) {
                    for (int i = 0; i < 3; i++) rays[h].hit[i] = rays[h].origin[i] + rays[h].dir[i] * t;
                    const float rel[3] = {
                        rays[h].hit[0] - p00[0], rays[h].hit[1] - p00[1], rays[h].hit[2] - p00[2]
                    };
                    rays[h].u = Dot3(rel, panel_right_) / kPanelW;
                    rays[h].v = Dot3(rel, panel_down_) / kPanelH;
                    rays[h].hits_panel = (rays[h].u >= 0.0f && rays[h].u <= 1.0f &&
                                          rays[h].v >= 0.0f && rays[h].v <= 1.0f);
                }
            }
        }
        rays[h].down = use_bare_hand
            ? pinch_down
            : ((hs.trigger > 0.60f) || ((hs.buttons & (0x01u | 0x02u)) != 0));
        if (rays[h].hits_panel && rays[h].down && !prev_trigger_[h]) {
            preferred_hand_ = h;
            {
                std::lock_guard<std::mutex> lk(mutex_);
                input_.click_seq++;
                input_.click_u = rays[h].u;
                input_.click_v = rays[h].v;
            }
            if (!use_bare_hand) {
                xr.ApplyHaptic(h, 0.025f, 180.0f, 0.45f);
            }
        }
        prev_trigger_[h] = rays[h].down;

        const bool recenter_btn = !use_bare_hand && ((hs.buttons & (0x04u | 0x20u)) != 0); // B/Y or thumbstick click
        if (recenter_btn && !prev_recenter_[h]) {
            recenter_requested_.store(true, std::memory_order_release);
            std::lock_guard<std::mutex> lk(mutex_);
            input_.recenter_seq++;
        }
        prev_recenter_[h] = recenter_btn;
    }
    return active_hands;
}

bool LobbyPresenter::RenderFrame(XrSessionManager& xr, bool vortex_ready,
                                 bool speed_test_mode, double speed_test_start_ms,
                                 const RenderVortexFn& render_vortex,
                                 bool pairing_mode) {
    bool should_render = false;
    if (!xr.WaitForFrame(should_render)) return false;
    if (!should_render || !vortex_ready) {
        xr.EndFrame(false);
        return true;
    }

    UpdatePanelAnchor(xr);

    float p00[3]{}, p10[3]{}, p01[3]{}, p11[3]{};
    for (int i = 0; i < 3; i++) {
        p00[i] = panel_center_[i] - panel_right_[i] * (0.5f * kPanelW) - panel_down_[i] * (0.5f * kPanelH);
        p10[i] = p00[i] + panel_right_[i] * kPanelW;
        p01[i] = p00[i] + panel_down_[i] * kPanelH;
        p11[i] = p10[i] + panel_down_[i] * kPanelH;
    }

    PointerRay rays[2];
    const int active_hands = SampleControllerRays(xr, p00, rays);

    float hover_u = -1.0f, hover_v = -1.0f;
    if (rays[preferred_hand_].hits_panel) {
        hover_u = rays[preferred_hand_].u;
        hover_v = rays[preferred_hand_].v;
    } else if (rays[1 - preferred_hand_].hits_panel) {
        hover_u = rays[1 - preferred_hand_].u;
        hover_v = rays[1 - preferred_hand_].v;
    }
    {
        std::lock_guard<std::mutex> lk(mutex_);
        if (!pairing_mode) input_.in_lobby = true;
        input_.active_hands = active_hands;
        input_.hover_u = hover_u;
        input_.hover_v = hover_v;
    }

    // Build per-eye perspective clip quads (panel + active laser rays + reticle dots).
    std::vector<VortexRenderer::OverlayQuad> eye_quads[2];
    const float hq[4] = {
        xr.head_pose.orientation.x, xr.head_pose.orientation.y,
        xr.head_pose.orientation.z, xr.head_pose.orientation.w
    };
    float head_fwd[3] = {0.0f, 0.0f, -1.0f};
    if (xr.have_pose) {
        const float z_neg[3] = {0.0f, 0.0f, -1.0f};
        QRot(hq, z_neg, head_fwd);
    }

    // Use native OpenXR XrCompositionLayerQuad for panel + reticles when supported so the
    // compositor samples the 2560x1600 UI directly at native resolution; fall back cleanly
    // to in-eye projection quads if either quad layer or reticle layer is unsupported.
    const bool use_native_quad = panel_inited_ && xr.have_pose &&
                                 xr.supports_lobby_quad() && xr.supports_lobby_reticle();
    QuadLayerInfo quad_info{};
    if (use_native_quad) {
        quad_info.valid = true;
        for (int i = 0; i < 3; i++) quad_info.position[i] = panel_center_[i];
        for (int i = 0; i < 4; i++) quad_info.orientation[i] = panel_orientation_[i];
        quad_info.width = kPanelW;
        quad_info.height = kPanelH;
        constexpr float kDot = 0.022f;
        for (int h = 0; h < 2; h++) {
            if (rays[h].valid && rays[h].hits_panel) {
                quad_info.reticles[h].valid = true;
                quad_info.reticles[h].down = rays[h].down;
                quad_info.reticles[h].size = kDot * 2.0f;
                for (int i = 0; i < 3; i++) {
                    quad_info.reticles[h].position[i] = rays[h].hit[i] + panel_normal_[i] * 0.012f;
                }
            }
        }
    }

    if (panel_inited_ && xr.have_pose) {
        for (uint32_t eye = 0; eye < xr.eye_count() && eye < 2; eye++) {
            const XrPosef ep = xr.eye_view((int)eye);
            const XrFovf fov = xr.eye_fov[eye];

            if (!use_native_quad) {
                VortexRenderer::OverlayQuad panel_q{};
                ProjectPoint(p00, ep, fov, panel_q.c00);
                ProjectPoint(p10, ep, fov, panel_q.c10);
                ProjectPoint(p01, ep, fov, panel_q.c01);
                ProjectPoint(p11, ep, fov, panel_q.c11);
                panel_q.color[0] = panel_q.color[1] = panel_q.color[2] = panel_q.color[3] = 1.0f;
                panel_q.style[0] = 0.0f;
                eye_quads[eye].push_back(panel_q);
            }

            for (int h = 0; h < 2; h++) {
                if (!rays[h].valid) continue;
                float a[3] = {rays[h].origin[0], rays[h].origin[1], rays[h].origin[2]};
                float b[3]{};
                if (rays[h].hits_panel) {
                    for (int i = 0; i < 3; i++) b[i] = rays[h].hit[i] + panel_normal_[i] * 0.008f;
                } else {
                    for (int i = 0; i < 3; i++) b[i] = a[i] + rays[h].dir[i] * 2.2f;
                }
                const float fa = (a[0] - xr.head_pose.position.x) * head_fwd[0] +
                                 (a[1] - xr.head_pose.position.y) * head_fwd[1] +
                                 (a[2] - xr.head_pose.position.z) * head_fwd[2];
                const float fb = (b[0] - xr.head_pose.position.x) * head_fwd[0] +
                                 (b[1] - xr.head_pose.position.y) * head_fwd[1] +
                                 (b[2] - xr.head_pose.position.z) * head_fwd[2];
                if (fb > 0.14f) {
                    if (fa < 0.14f && (fb - fa) > 1e-4f) {
                        const float s = (0.14f - fa) / (fb - fa);
                        for (int i = 0; i < 3; i++) a[i] += (b[i] - a[i]) * s;
                    }
                    const float dir_ab[3] = {b[0] - a[0], b[1] - a[1], b[2] - a[2]};
                    float side[3]{};
                    Cross3(dir_ab, head_fwd, side);
                    const float sl = std::sqrt(Dot3(side, side));
                    if (sl > 1e-4f) {
                        for (int i = 0; i < 3; i++) side[i] /= sl;
                    } else {
                        side[0] = 1.0f; side[1] = side[2] = 0.0f;
                    }
                    float b00[3]{}, b10[3]{}, b01[3]{}, b11[3]{};
                    constexpr float kW0 = 0.0055f, kW1 = 0.0030f;
                    for (int i = 0; i < 3; i++) {
                        b00[i] = a[i] - side[i] * kW0;
                        b10[i] = a[i] + side[i] * kW0;
                        b01[i] = b[i] - side[i] * kW1;
                        b11[i] = b[i] + side[i] * kW1;
                    }
                    VortexRenderer::OverlayQuad beam{};
                    ProjectPoint(b00, ep, fov, beam.c00);
                    ProjectPoint(b10, ep, fov, beam.c10);
                    ProjectPoint(b01, ep, fov, beam.c01);
                    ProjectPoint(b11, ep, fov, beam.c11);
                    if (rays[h].down) {
                        beam.color[0] = 0.92f; beam.color[1] = 0.35f; beam.color[2] = 1.0f; beam.color[3] = 0.95f;
                    } else {
                        beam.color[0] = 0.10f; beam.color[1] = 0.88f; beam.color[2] = 1.0f; beam.color[3] = 0.82f;
                    }
                    beam.style[0] = 1.0f;
                    eye_quads[eye].push_back(beam);
                }

                if (!use_native_quad && rays[h].hits_panel) {
                    constexpr float kDot = 0.022f;
                    float rc[3]{}, r00[3]{}, r10[3]{}, r01[3]{}, r11[3]{};
                    for (int i = 0; i < 3; i++) {
                        rc[i] = rays[h].hit[i] + panel_normal_[i] * 0.012f;
                        r00[i] = rc[i] - panel_right_[i] * kDot - panel_down_[i] * kDot;
                        r10[i] = rc[i] + panel_right_[i] * kDot - panel_down_[i] * kDot;
                        r01[i] = rc[i] - panel_right_[i] * kDot + panel_down_[i] * kDot;
                        r11[i] = rc[i] + panel_right_[i] * kDot + panel_down_[i] * kDot;
                    }
                    VortexRenderer::OverlayQuad ret{};
                    ProjectPoint(r00, ep, fov, ret.c00);
                    ProjectPoint(r10, ep, fov, ret.c10);
                    ProjectPoint(r01, ep, fov, ret.c01);
                    ProjectPoint(r11, ep, fov, ret.c11);
                    if (rays[h].down) {
                        ret.color[0] = 0.95f; ret.color[1] = 0.45f; ret.color[2] = 1.0f; ret.color[3] = 1.0f;
                    } else {
                        ret.color[0] = 0.15f; ret.color[1] = 0.95f; ret.color[2] = 1.0f; ret.color[3] = 0.95f;
                    }
                    ret.style[0] = 2.0f;
                    eye_quads[eye].push_back(ret);
                }
            }
        }
    }

    const double custom_start = speed_test_mode ? speed_test_start_ms : backdrop_start_ms_;
    const float custom_intensity = speed_test_mode
        ? std::clamp(0.45f + float(std::max(0.0, SteadyNowMs() - custom_start) / 600.0) * 0.45f, 0.45f, 0.90f)
        : -1.0f;
    if (!render_vortex(0.0f, !speed_test_mode,
                       eye_quads[0].empty() ? nullptr : eye_quads[0].data(), (uint32_t)eye_quads[0].size(),
                       eye_quads[1].empty() ? nullptr : eye_quads[1].data(), (uint32_t)eye_quads[1].size(),
                       custom_start, custom_intensity,
                       use_native_quad ? &quad_info : nullptr)) {
        xr.EndFrame(false);
    }
    return true;
}

bool LobbyPresenter::BuildStatusPanelQuads(const XrSessionManager& xr, VortexRenderer::OverlayQuad out_quads[2]) {
    UpdatePanelAnchor(xr);
    if (!panel_inited_ || !xr.have_pose || xr.eye_count() == 0) return false;

    float p00[3]{}, p10[3]{}, p01[3]{}, p11[3]{};
    const float hw = kPanelW * 0.5f;
    const float hh = kPanelH * 0.5f;
    for (int i = 0; i < 3; i++) {
        p00[i] = panel_center_[i] - panel_right_[i] * hw - panel_down_[i] * hh;
        p10[i] = panel_center_[i] + panel_right_[i] * hw - panel_down_[i] * hh;
        p01[i] = panel_center_[i] - panel_right_[i] * hw + panel_down_[i] * hh;
        p11[i] = panel_center_[i] + panel_right_[i] * hw + panel_down_[i] * hh;
    }
    for (uint32_t eye = 0; eye < xr.eye_count() && eye < 2; eye++) {
        const XrPosef ep = xr.eye_view((int)eye);
        const XrFovf fov = xr.eye_fov[eye];
        VortexRenderer::OverlayQuad panel_q{};
        ProjectPoint(p00, ep, fov, panel_q.c00);
        ProjectPoint(p10, ep, fov, panel_q.c10);
        ProjectPoint(p01, ep, fov, panel_q.c01);
        ProjectPoint(p11, ep, fov, panel_q.c11);
        panel_q.color[0] = panel_q.color[1] = panel_q.color[2] = panel_q.color[3] = 1.0f;
        panel_q.style[0] = 0.0f;
        out_quads[eye] = panel_q;
    }
    return true;
}

bool LobbyPresenter::BuildStatusPanelQuadLayer(const XrSessionManager& xr, QuadLayerInfo& out_quad) {
    out_quad = QuadLayerInfo{};
    UpdatePanelAnchor(xr);
    if (!panel_inited_ || !xr.have_pose || !xr.supports_lobby_quad()) return false;
    out_quad.valid = true;
    for (int i = 0; i < 3; i++) out_quad.position[i] = panel_center_[i];
    for (int i = 0; i < 4; i++) out_quad.orientation[i] = panel_orientation_[i];
    out_quad.width = kPanelW;
    out_quad.height = kPanelH;
    return true;
}

} // namespace pyrolinkvr
