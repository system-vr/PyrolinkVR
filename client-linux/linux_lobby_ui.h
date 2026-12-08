#pragma once

#include "lan_discovery.h"
#include "vortex_renderer.h"

#include <cstdint>
#include <functional>
#include <string>
#include <vector>

namespace pyrolinkvr {

/// Self-contained software RGBA8 (1280x800) VR lobby UI for the native Linux client.
/// Feeds VortexRenderer / LobbyPresenter directly via ClientEngine::UpdateLobbyPixels.
class LinuxLobbyUi {
public:
    static constexpr uint32_t kWidth = VortexRenderer::kPanelWidth;
    static constexpr uint32_t kHeight = VortexRenderer::kPanelHeight;

    struct Callbacks {
        std::function<void(const std::string& host_ip)> on_connect;
        std::function<void(bool disable_animation)> on_toggle_animation;
        std::function<void()> on_recenter;
        std::function<void()> on_export_log;
        std::function<void()> on_quit;
    };

    LinuxLobbyUi(std::string version, std::string last_host_ip, bool disable_animation, Callbacks cb);

    void SetHosts(const std::vector<DiscoveredHost>& hosts);
    void SetStatus(const std::string& text, bool is_error = false);
    void SetLastHostIp(const std::string& ip);
    void UpdateHover(float u, float v);
    void HandleClick(float u, float v);

    /// Renders the RGBA8 framebuffer if dirty. Returns true when pixels changed.
    bool RenderIfDirty();
    const uint8_t* pixels() const { return pixels_.data(); }
    size_t byte_size() const { return pixels_.size(); }

private:
    struct ButtonRect {
        int x = 0;
        int y = 0;
        int w = 0;
        int h = 0;
        std::string label;
        std::function<void()> on_click;
        bool primary = false;
    };

    void RebuildLayout();
    void FillRect(int x, int y, int w, int h, uint32_t rgba);
    void StrokeRect(int x, int y, int w, int h, int thickness, uint32_t rgba);
    void DrawText(int x, int y, const std::string& text, int scale, uint32_t rgba);

    std::string version_;
    std::string last_host_ip_;
    bool disable_animation_ = false;
    Callbacks cb_;

    std::vector<DiscoveredHost> hosts_;
    std::string status_ = "SYSTEM READY // Point controller and pull Trigger to connect";
    bool status_is_error_ = false;
    int hover_x_ = -1;
    int hover_y_ = -1;
    bool dirty_ = true;

    std::vector<ButtonRect> buttons_;
    std::vector<uint8_t> pixels_;
};

} // namespace pyrolinkvr
