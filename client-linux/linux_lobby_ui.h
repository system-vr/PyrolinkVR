#pragma once

#include "lan_discovery.h"
#include "speedtest/speed_test_worker.h"
#include "vortex_renderer.h"

#include <cstdint>
#include <functional>
#include <string>
#include <utility>
#include <vector>

namespace pyrolinkvr {

/// Self-contained software RGBA8 (2560x1600, 2x scaled from 1280x800 logical layout) VR lobby UI.
/// Feeds VortexRenderer / LobbyPresenter directly via ClientEngine::UpdateLobbyPixels.
class LinuxLobbyUi {
public:
    static constexpr uint32_t kWidth = VortexRenderer::kPanelWidth;
    static constexpr uint32_t kHeight = VortexRenderer::kPanelHeight;
    static constexpr int kLogicalWidth = 1280;
    static constexpr int kLogicalHeight = 800;
    static constexpr int kUiScale = static_cast<int>(kWidth / kLogicalWidth);
    static_assert(kUiScale >= 1 &&
                  kWidth == static_cast<uint32_t>(kLogicalWidth * kUiScale) &&
                  kHeight == static_cast<uint32_t>(kLogicalHeight * kUiScale),
                  "VortexRenderer panel dimensions must be an integer multiple of 1280x800");

    static constexpr int kCustomResMin = 1440;
    static constexpr int kCustomResMax = 5888;
    static constexpr int kCustomResDefault = 3200;
    static constexpr double kMaxEyeWidthAt150 = 6656.0;

    enum class ViewMode {
        Main,
        ManualIp,
        Resolution,
        SpeedTest,
        Pairing,
    };

    struct Callbacks {
        std::function<void(const std::string& host_ip)> on_connect;
        std::function<void(bool disable_animation)> on_toggle_animation;
        std::function<void(int req_height, bool is_custom, int custom_height)> on_change_resolution;
        std::function<void(int req_refresh_hz)> on_change_refresh_hz;
        std::function<void(int floor_cm)> on_change_floor_cm;
        std::function<void(const std::string& host_ip)> on_start_speed_test;
        std::function<void()> on_stop_speed_test;
        std::function<void()> on_cancel_pairing;
        std::function<void()> on_recenter;
        std::function<void()> on_export_log;
        std::function<void()> on_quit;
    };

    LinuxLobbyUi(std::string version, std::string last_host_ip, bool disable_animation, Callbacks cb);

    void SetHosts(const std::vector<DiscoveredHost>& hosts);
    void SetStatus(const std::string& text, bool is_error = false);
    void SetVersionWarning(const std::string& warning);
    void SetLastHostIp(const std::string& ip);
    void SetResolution(int req_height, bool is_custom, int custom_height);
    void SetEyeAspect(float aspect);
    void SetAutoResolutionHeight(int height);
    void SetAutoRefreshHz(int hz);
    void SetSupportedRefreshRates(const std::vector<int>& rates);
    void SetRefreshHz(int hz);
    void SetFloorCm(int cm);
    void SetLiveEyeHeight(float meters);
    void SetPairingHost(const std::string& host_or_empty);
    void SetSpeedTestStats(const SpeedTestWorker::Stats& stats, const std::string& target_host);
    void UpdateHover(float u, float v);
    void HandleClick(float u, float v);

    ViewMode view_mode() const { return view_mode_; }
    const std::string& ip_draft() const { return ip_draft_; }

    /// Renders the RGBA8 framebuffer if dirty. Returns true when pixels changed.
    bool RenderIfDirty();
    const uint8_t* pixels() const { return pixels_.data(); }
    size_t byte_size() const { return pixels_.size(); }

    int EffectiveMaxResHeight() const;
    int ClampCustomDraft(int height) const;
    std::pair<int, int> ComputeEyeDimensions(int target_height) const;
    std::string FormatPresetMpLabel(int target_height) const;

    static bool IsValidIpv4(const std::string& ip);

private:
    struct ButtonRect {
        int x = 0;
        int y = 0;
        int w = 0;
        int h = 0;
        std::string label;
        std::function<void()> on_click;
        bool primary = false;
        int text_scale = 3;
        bool enabled = true;
    };

    int HitTestButton(int x, int y) const;
    void RebuildLayout();
    std::string FormatResButtonLabel() const;
    void RestoreCursorFromBase();
    void StampCursor(int x, int y);
    void FillRect(int x, int y, int w, int h, uint32_t rgba);
    void StrokeRect(int x, int y, int w, int h, int thickness, uint32_t rgba);
    void DrawText(int x, int y, const std::string& text, int scale, uint32_t rgba);

    std::string version_;
    std::string last_host_ip_;
    bool disable_animation_ = false;
    int req_height_ = 0;
    bool is_custom_res_ = false;
    int custom_res_height_ = kCustomResDefault;
    float eye_aspect_ = 1.0f;
    int auto_res_height_ = 0;
    bool res_draft_is_custom_ = false;
    int res_draft_height_ = 0;
    int res_draft_custom_height_ = kCustomResDefault;
    int req_refresh_hz_ = 0;
    int auto_refresh_hz_ = 0;
    std::vector<int> refresh_choices_ = {0, 72, 90, 120, 144};
    int floor_cm_ = 0;
    float live_eye_height_m_ = 0.0f;
    double last_live_eye_height_ms_ = 0.0;
    Callbacks cb_;

    ViewMode view_mode_ = ViewMode::Main;
    std::string ip_draft_;
    std::string pairing_host_;
    std::string speed_test_host_;
    SpeedTestWorker::Stats speed_test_stats_{};

    std::vector<DiscoveredHost> hosts_;
    std::string status_ = "SYSTEM READY // Point controller and pull Trigger to connect";
    bool status_is_error_ = false;
    std::string version_warning_;
    int hover_x_ = -1;
    int hover_y_ = -1;
    int hovered_btn_ = -1;
    int drawn_cursor_x_ = -1;
    int drawn_cursor_y_ = -1;
    bool layout_dirty_ = true;
    bool cursor_dirty_ = false;

    std::vector<ButtonRect> buttons_;
    std::vector<uint8_t> base_pixels_;
    std::vector<uint8_t> pixels_;
};

} // namespace pyrolinkvr
