// In-VR floating setup lobby presenter (panel placement, controller laser raycast, overlays).
#pragma once

#include "vortex_renderer.h"

#include <atomic>
#include <cstdint>
#include <functional>
#include <mutex>
#include <string>

namespace pyrolinkvr {

class XrSessionManager;

// Manages in-VR lobby state, pending connect parameters queued from the Android/Java UI,
// panel recentering, dual-hand controller laser raycasting, and overlay quad generation.
class LobbyPresenter {
public:
    struct InputState {
        float hover_u = -1.0f;
        float hover_v = -1.0f;
        uint32_t click_seq = 0;
        float click_u = -1.0f;
        float click_v = -1.0f;
        uint32_t recenter_seq = 0;
        int32_t active_hands = 0;
        bool in_lobby = false;
    };

    struct ConnectRequest {
        std::string host;
        int port = 40221;
        int height = 0;
        int hz = 0;
        int floor_cm = 0;
    };

    struct QuadLayerInfo {
        bool valid = false;
        float position[3]{};
        float orientation[4]{0.0f, 0.0f, 0.0f, 1.0f};
        float width = 0.0f;
        float height = 0.0f;
        struct Reticle {
            bool valid = false;
            bool down = false;
            float position[3]{};
            float size = 0.044f;
        };
        Reticle reticles[2]{};
    };

    using RenderVortexFn = std::function<bool(
        float white_fade, bool lobby_backdrop,
        const VortexRenderer::OverlayQuad* eye0_overlays, uint32_t eye0_count,
        const VortexRenderer::OverlayQuad* eye1_overlays, uint32_t eye1_count,
        double custom_start_ms, float custom_intensity,
        const QuadLayerInfo* quad_layer)>;

    void InitSession(const std::string& host_ip, int port, int req_height,
                     int req_refresh_hz, int floor_target_cm, bool in_lobby);

    void QueueConnect(const std::string& host_ip, int port, int req_height,
                      int req_refresh_hz, int floor_target_cm);

    bool TryConsumePendingConnect(ConnectRequest& out_req);
    void EnterLobby();
    void ExitLobby();
    void RequestRecenter();
    void ResetBackdropClock();

    InputState GetInput() const;
    double backdrop_start_ms() const { return backdrop_start_ms_; }

    // Waits one OpenXR frame, updates laser input, and renders lobby panel + pointers onto Vortex.
    // Returns false if OpenXR failed WaitForFrame (caller should check session_lost).
    // `pairing_mode` keeps the laser pointer and hover/click input live (so a CANCEL button works
    // while awaiting PC pairing approval) without reporting `in_lobby`, because the connect
    // handshake is still in flight.
    bool RenderFrame(XrSessionManager& xr, bool vortex_ready,
                     bool speed_test_mode, double speed_test_start_ms,
                     const RenderVortexFn& render_vortex,
                     bool pairing_mode = false);

    // Projects the lobby/status panel quad in front of the headset for non-interactive status
    // banners (e.g. awaiting PC pairing approval during handshake). Returns false if pose is unavailable.
    bool BuildStatusPanelQuads(const XrSessionManager& xr, VortexRenderer::OverlayQuad out_quads[2]);
    bool BuildStatusPanelQuadLayer(const XrSessionManager& xr, QuadLayerInfo& out_quad);

private:
    struct PointerRay {
        bool valid = false;
        bool hits_panel = false;
        float origin[3]{};
        float dir[3]{};
        float hit[3]{};
        float u = -1.0f;
        float v = -1.0f;
        bool down = false;
    };

    void UpdatePanelAnchor(const XrSessionManager& xr);
    int SampleControllerRays(XrSessionManager& xr, const float p00[3], PointerRay rays[2]);

    mutable std::mutex mutex_;
    InputState input_{};
    bool connect_pending_ = false;
    std::string connect_host_;
    int connect_port_ = 40221;
    int connect_height_ = 0;
    int connect_hz_ = 0;
    int connect_floor_cm_ = 0;
    bool panel_inited_ = false;
    std::atomic<bool> recenter_requested_{false};
    float panel_center_[3]{};
    float panel_right_[3]{1.0f, 0.0f, 0.0f};
    float panel_down_[3]{0.0f, -1.0f, 0.0f};
    float panel_normal_[3]{0.0f, 0.0f, 1.0f};
    float panel_orientation_[4]{0.0f, 0.0f, 0.0f, 1.0f};
    bool prev_trigger_[2]{false, false};
    bool prev_recenter_[2]{false, false};
    int preferred_hand_ = 1;
    double backdrop_start_ms_ = 0.0;
};

} // namespace pyrolinkvr
