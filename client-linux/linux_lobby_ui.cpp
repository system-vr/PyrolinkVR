#include "linux_lobby_ui.h"
#include "clock.h"

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstdio>
#include <cstring>

namespace pyrolinkvr {

namespace {

// Minimal 5x7 uppercase + digit + punctuation bitmap font (7 rows, 5 LSB bits per row).
struct Glyph {
    char ch;
    uint8_t rows[7];
};

constexpr Glyph kGlyphs[] = {
    {' ', {0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00}},
    {'A', {0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11}},
    {'B', {0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E}},
    {'C', {0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E}},
    {'D', {0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C}},
    {'E', {0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F}},
    {'F', {0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10}},
    {'G', {0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F}},
    {'H', {0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11}},
    {'I', {0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E}},
    {'J', {0x07, 0x02, 0x02, 0x02, 0x12, 0x12, 0x0C}},
    {'K', {0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11}},
    {'L', {0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F}},
    {'M', {0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11}},
    {'N', {0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11}},
    {'O', {0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E}},
    {'P', {0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10}},
    {'Q', {0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D}},
    {'R', {0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11}},
    {'S', {0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E}},
    {'T', {0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04}},
    {'U', {0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E}},
    {'V', {0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04}},
    {'W', {0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11}},
    {'X', {0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11}},
    {'Y', {0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04}},
    {'Z', {0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F}},
    {'0', {0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E}},
    {'1', {0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E}},
    {'2', {0x0E, 0x11, 0x01, 0x06, 0x08, 0x10, 0x1F}},
    {'3', {0x1E, 0x01, 0x01, 0x0E, 0x01, 0x01, 0x1E}},
    {'4', {0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02}},
    {'5', {0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E}},
    {'6', {0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E}},
    {'7', {0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08}},
    {'8', {0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E}},
    {'9', {0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C}},
    {'.', {0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C}},
    {':', {0x00, 0x0C, 0x0C, 0x00, 0x0C, 0x0C, 0x00}},
    {'-', {0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00}},
    {'_', {0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1F}},
    {'/', {0x01, 0x01, 0x02, 0x04, 0x08, 0x10, 0x10}},
    {'(', {0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02}},
    {')', {0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08}},
    {'!', {0x04, 0x04, 0x04, 0x04, 0x04, 0x00, 0x04}},
    {'?', {0x0E, 0x11, 0x01, 0x06, 0x04, 0x00, 0x04}},
    {',', {0x00, 0x00, 0x00, 0x00, 0x04, 0x04, 0x08}},
    {'=', {0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00}},
    {'+', {0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00}},
    {'%', {0x19, 0x19, 0x02, 0x04, 0x08, 0x13, 0x13}},
    {'\'', {0x04, 0x04, 0x08, 0x00, 0x00, 0x00, 0x00}},
};

const uint8_t* LookupGlyph(char c) {
    const char up = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
    for (const auto& g : kGlyphs) {
        if (g.ch == up) return g.rows;
    }
    return kGlyphs[0].rows;
}

constexpr uint32_t kBgColor = 0x101422F0u;
constexpr uint32_t kCardColor = 0x1A2136FFu;
constexpr uint32_t kBorderColor = 0x334466FFu;
constexpr uint32_t kBtnColor = 0x24304DFFu;
constexpr uint32_t kBtnHoverColor = 0x354975FFu;
constexpr uint32_t kBtnDisabledColor = 0x141A2AFFu;
constexpr uint32_t kBtnDisabledBorderColor = 0x243044FFu;
constexpr uint32_t kBtnDisabledTextColor = 0x526280FFu;
constexpr uint32_t kPrimaryColor = 0xE65C1AFFu;
constexpr uint32_t kPrimaryHoverColor = 0xFF7733FFu;
constexpr uint32_t kTextColor = 0xF0F4FFFFu;
constexpr uint32_t kMutedTextColor = 0xA0B2D6FFu;
constexpr uint32_t kErrorTextColor = 0xFF6B6BFFu;
constexpr uint32_t kWarnBgColor = 0x2A1B05FFu;
constexpr uint32_t kWarnBorderColor = 0xF59E0BFFu;
constexpr uint32_t kWarnTextColor = 0xFDE68AFFu;
constexpr uint32_t kAccentTextColor = 0xFF9955FFu;
constexpr uint32_t kProgressTrackColor = 0x0D1220FFu;
constexpr uint32_t kProgressFillColor = 0x10B981FFu;

int NextRefreshHz(const std::vector<int>& choices, int current) {
    if (choices.empty()) return 0;
    for (size_t i = 0; i < choices.size(); ++i) {
        if (choices[i] == current) {
            return choices[(i + 1) % choices.size()];
        }
    }
    return choices.size() > 1 ? choices[1] : choices[0];
}

} // namespace

bool LinuxLobbyUi::IsValidIpv4(const std::string& ip) {
    if (ip.empty() || ip.size() > 15) return false;
    int parts = 0;
    size_t i = 0;
    while (i < ip.size()) {
        if (parts >= 4) return false;
        int val = 0;
        int digits = 0;
        while (i < ip.size() && ip[i] != '.') {
            if (ip[i] < '0' || ip[i] > '9') return false;
            val = val * 10 + (ip[i] - '0');
            if (++digits > 3 || val > 255) return false;
            ++i;
        }
        if (digits == 0) return false;
        ++parts;
        if (i < ip.size()) {
            if (ip[i] != '.') return false;
            ++i;
            if (i == ip.size()) return false; // trailing dot
        }
    }
    return parts == 4;
}

LinuxLobbyUi::LinuxLobbyUi(std::string version, std::string last_host_ip, bool disable_animation, Callbacks cb)
    : version_(std::move(version)),
      last_host_ip_(std::move(last_host_ip)),
      disable_animation_(disable_animation),
      cb_(std::move(cb)),
      base_pixels_(static_cast<size_t>(kWidth) * kHeight * 4, 0),
      pixels_(static_cast<size_t>(kWidth) * kHeight * 4, 0) {
    RebuildLayout();
}

void LinuxLobbyUi::SetHosts(const std::vector<DiscoveredHost>& hosts) {
    bool changed = (hosts.size() != hosts_.size());
    if (!changed) {
        for (size_t i = 0; i < hosts.size(); ++i) {
            if (hosts[i].ip != hosts_[i].ip || hosts[i].name != hosts_[i].name) {
                changed = true;
                break;
            }
        }
    }
    if (!changed) return;
    hosts_ = hosts;
    if (view_mode_ == ViewMode::Main) {
        RebuildLayout();
        layout_dirty_ = true;
    }
}

void LinuxLobbyUi::SetStatus(const std::string& text, bool is_error) {
    if (status_ == text && status_is_error_ == is_error) return;
    status_ = text;
    status_is_error_ = is_error;
    layout_dirty_ = true;
}

void LinuxLobbyUi::SetLastHostIp(const std::string& ip) {
    if (last_host_ip_ == ip) return;
    last_host_ip_ = ip;
    if (view_mode_ == ViewMode::Main) {
        RebuildLayout();
        layout_dirty_ = true;
    }
}

int LinuxLobbyUi::EffectiveMaxResHeight() const {
    const double asp = std::clamp(static_cast<double>(eye_aspect_), 0.5, 2.5);
    const double max_h = kMaxEyeWidthAt150 / asp;
    const int floored = static_cast<int>(std::floor(max_h / 32.0)) * 32;
    return std::clamp(floored, kCustomResMin, kCustomResMax);
}

int LinuxLobbyUi::ClampCustomDraft(int height) const {
    const int clamped = std::clamp(height, kCustomResMin, kCustomResMax);
    const int aligned = ((clamped + 16) / 32) * 32;
    return std::clamp(aligned, kCustomResMin, EffectiveMaxResHeight());
}

std::pair<int, int> LinuxLobbyUi::ComputeEyeDimensions(int target_height) const {
    if (target_height <= 0) return {0, 0};
    const double asp = std::clamp(static_cast<double>(eye_aspect_), 0.5, 2.5);
    double h = static_cast<double>(target_height);
    double w = h * asp;
    if (w > kMaxEyeWidthAt150) {
        const double s = kMaxEyeWidthAt150 / w;
        w = kMaxEyeWidthAt150;
        h *= s;
    }
    const int iw = (static_cast<int>(std::lround(w)) + 1) & ~1;
    const int ih = (static_cast<int>(std::lround(h)) + 1) & ~1;
    return {iw, ih};
}

std::string LinuxLobbyUi::FormatPresetMpLabel(int target_height) const {
    const auto [w, h] = ComputeEyeDimensions(target_height);
    const int mp = std::max(1, static_cast<int>(std::lround((static_cast<double>(w) * static_cast<double>(h)) / 1e6)));
    char buf[24];
    std::snprintf(buf, sizeof(buf), "%d MP", mp);
    return buf;
}

std::string LinuxLobbyUi::FormatResButtonLabel() const {
    if (is_custom_res_) {
        const auto [w, h] = ComputeEyeDimensions(custom_res_height_);
        const double mp = (static_cast<double>(w) * static_cast<double>(h)) / 1e6;
        char buf[32];
        std::snprintf(buf, sizeof(buf), "RES: %.1f MP", mp);
        return buf;
    }
    switch (req_height_) {
        case 0: {
            if (auto_res_height_ > 0) {
                const auto [w, h] = ComputeEyeDimensions(auto_res_height_);
                const double mp = (static_cast<double>(w) * static_cast<double>(h)) / 1e6;
                char buf[32];
                std::snprintf(buf, sizeof(buf), "RES: AUTO %.1f MP", mp);
                return buf;
            }
            return "RES: AUTO";
        }
        case 2160:
        case 2880:
        case 3600:
        case 5024:
            return "RES: " + FormatPresetMpLabel(req_height_);
        default: {
            const auto [w, h] = ComputeEyeDimensions(req_height_);
            const double mp = (static_cast<double>(w) * static_cast<double>(h)) / 1e6;
            char buf[32];
            std::snprintf(buf, sizeof(buf), "RES: %.1f MP", mp);
            return buf;
        }
    }
}

void LinuxLobbyUi::SetResolution(int req_height, bool is_custom, int custom_height) {
    const int clamped_custom = ClampCustomDraft(custom_height);
    const int eff_height = is_custom ? clamped_custom : req_height;
    if (req_height_ == eff_height && is_custom_res_ == is_custom && custom_res_height_ == clamped_custom) {
        return;
    }
    req_height_ = eff_height;
    is_custom_res_ = is_custom;
    custom_res_height_ = clamped_custom;
    if (view_mode_ == ViewMode::Main || view_mode_ == ViewMode::Resolution) {
        RebuildLayout();
        layout_dirty_ = true;
    }
}

void LinuxLobbyUi::SetEyeAspect(float aspect) {
    if (!std::isfinite(aspect) || aspect < 0.5f || aspect > 2.5f) return;
    if (std::fabs(aspect - eye_aspect_) <= 0.01f) return;
    eye_aspect_ = aspect;
    if (res_draft_is_custom_) {
        res_draft_custom_height_ = ClampCustomDraft(res_draft_custom_height_);
        res_draft_height_ = res_draft_custom_height_;
    }
    if (view_mode_ == ViewMode::Main || view_mode_ == ViewMode::Resolution) {
        RebuildLayout();
        layout_dirty_ = true;
    }
}

void LinuxLobbyUi::SetAutoResolutionHeight(int height) {
    if (height <= 0 || height == auto_res_height_) return;
    auto_res_height_ = height;
    if (view_mode_ == ViewMode::Main || view_mode_ == ViewMode::Resolution) {
        RebuildLayout();
        layout_dirty_ = true;
    }
}

void LinuxLobbyUi::SetAutoRefreshHz(int hz) {
    if (hz < 50 || hz > 240 || auto_refresh_hz_ == hz) return;
    auto_refresh_hz_ = hz;
    if (view_mode_ == ViewMode::Main && req_refresh_hz_ <= 0) {
        RebuildLayout();
        layout_dirty_ = true;
    }
}

void LinuxLobbyUi::SetSupportedRefreshRates(const std::vector<int>& rates) {
    if (rates.empty()) return;
    std::vector<int> next;
    next.reserve(rates.size() + 1);
    next.push_back(0);
    for (int hz : rates) {
        if (hz >= 50 && hz <= 240) next.push_back(hz);
    }
    if (next.size() <= 1) return;
    std::sort(next.begin() + 1, next.end());
    next.erase(std::unique(next.begin() + 1, next.end()), next.end());
    if (next == refresh_choices_) return;
    refresh_choices_ = std::move(next);
    if (req_refresh_hz_ > 0 &&
        std::find(refresh_choices_.begin(), refresh_choices_.end(), req_refresh_hz_) == refresh_choices_.end()) {
        req_refresh_hz_ = 0;
        if (cb_.on_change_refresh_hz) cb_.on_change_refresh_hz(req_refresh_hz_);
        if (view_mode_ == ViewMode::Main) {
            RebuildLayout();
            layout_dirty_ = true;
        }
    }
}

void LinuxLobbyUi::SetRefreshHz(int hz) {
    if (req_refresh_hz_ == hz) return;
    req_refresh_hz_ = hz;
    if (view_mode_ == ViewMode::Main) {
        RebuildLayout();
        layout_dirty_ = true;
    }
}

void LinuxLobbyUi::SetFloorCm(int cm) {
    const int clamped = std::clamp(cm, 0, 220);
    if (floor_cm_ == clamped) return;
    floor_cm_ = clamped;
    if (view_mode_ == ViewMode::Main) {
        RebuildLayout();
        layout_dirty_ = true;
    }
}

void LinuxLobbyUi::SetLiveEyeHeight(float meters) {
    if (!std::isfinite(meters) || meters <= 0.05f || meters >= 4.0f) return;
    const double now_ms = SteadyNowMs();
    const bool first_sample = (live_eye_height_m_ <= 0.05f);
    if (!first_sample) {
        if (std::fabs(meters - live_eye_height_m_) < 0.02f) return;
        if ((now_ms - last_live_eye_height_ms_) < 250.0) return;
    }
    live_eye_height_m_ = meters;
    last_live_eye_height_ms_ = now_ms;
    if (view_mode_ == ViewMode::Main && floor_cm_ <= 0) {
        RebuildLayout();
        layout_dirty_ = true;
    }
}

void LinuxLobbyUi::SetPairingHost(const std::string& host_or_empty) {
    if (host_or_empty.empty()) {
        if (view_mode_ == ViewMode::Pairing) {
            pairing_host_.clear();
            view_mode_ = ViewMode::Main;
            RebuildLayout();
            layout_dirty_ = true;
        }
        return;
    }
    if (view_mode_ == ViewMode::Pairing && pairing_host_ == host_or_empty) return;
    pairing_host_ = host_or_empty;
    view_mode_ = ViewMode::Pairing;
    RebuildLayout();
    layout_dirty_ = true;
}

void LinuxLobbyUi::SetSpeedTestStats(const SpeedTestWorker::Stats& stats, const std::string& target_host) {
    const ViewMode prev_mode = view_mode_;
    const SpeedTestWorker::Stats prev = speed_test_stats_;
    const std::string next_host = !target_host.empty() ? target_host : speed_test_host_;
    const bool mode_changed =
        (stats.ui_active && prev_mode != ViewMode::SpeedTest) ||
        (!stats.ui_active && prev_mode == ViewMode::SpeedTest);
    const bool buttons_changed =
        (prev.completed != stats.completed) ||
        (prev.error.empty() != stats.error.empty()) ||
        (next_host != speed_test_host_);
    const bool content_changed =
        mode_changed || buttons_changed ||
        (prev.ui_active != stats.ui_active) ||
        (prev.running != stats.running) ||
        (prev.error != stats.error) ||
        (std::lround(prev.progress * 1000.0f) != std::lround(stats.progress * 1000.0f)) ||
        (std::lround(prev.current_mbps) != std::lround(stats.current_mbps)) ||
        (std::lround(prev.peak_clean_mbps) != std::lround(stats.peak_clean_mbps)) ||
        (std::lround(prev.loss_pct * 10.0f) != std::lround(stats.loss_pct * 10.0f)) ||
        (std::lround(prev.jitter_ms * 10.0f) != std::lround(stats.jitter_ms * 10.0f));
    if (!content_changed) {
        return;
    }
    speed_test_stats_ = stats;
    speed_test_host_ = next_host;
    if (stats.ui_active && view_mode_ != ViewMode::SpeedTest) {
        view_mode_ = ViewMode::SpeedTest;
        RebuildLayout();
    } else if (!stats.ui_active && view_mode_ == ViewMode::SpeedTest) {
        view_mode_ = ViewMode::Main;
        RebuildLayout();
    } else if (view_mode_ == ViewMode::SpeedTest && buttons_changed) {
        RebuildLayout();
    }
    layout_dirty_ = true;
}

int LinuxLobbyUi::HitTestButton(int x, int y) const {
    if (x < 0 || y < 0) return -1;
    for (size_t i = 0; i < buttons_.size(); ++i) {
        const auto& b = buttons_[i];
        if (!b.enabled) continue;
        if (x >= b.x && x <= b.x + b.w && y >= b.y && y <= b.y + b.h) {
            return static_cast<int>(i);
        }
    }
    return -1;
}

void LinuxLobbyUi::UpdateHover(float u, float v) {
    const int nx = (u >= 0.0f && u <= 1.0f) ? static_cast<int>(u * kLogicalWidth) : -1;
    const int ny = (v >= 0.0f && v <= 1.0f) ? static_cast<int>(v * kLogicalHeight) : -1;
    const int new_btn = HitTestButton(nx, ny);

    if (new_btn != hovered_btn_) {
        hovered_btn_ = new_btn;
        hover_x_ = nx;
        hover_y_ = ny;
        layout_dirty_ = true;
        return;
    }

    const bool visibility_changed = ((nx >= 0) != (drawn_cursor_x_ >= 0));
    const int dx = std::abs(nx - drawn_cursor_x_);
    const int dy = std::abs(ny - drawn_cursor_y_);
    if (visibility_changed || (nx >= 0 && (dx >= 4 || dy >= 4))) {
        hover_x_ = nx;
        hover_y_ = ny;
        cursor_dirty_ = true;
    }
}

void LinuxLobbyUi::HandleClick(float u, float v) {
    if (u < 0.0f || u > 1.0f || v < 0.0f || v > 1.0f) return;
    const int cx = static_cast<int>(u * kLogicalWidth);
    const int cy = static_cast<int>(v * kLogicalHeight);
    for (const auto& b : buttons_) {
        if (!b.enabled) continue;
        if (cx >= b.x && cx <= b.x + b.w && cy >= b.y && cy <= b.y + b.h) {
            auto cb = b.on_click;
            if (cb) cb();
            return;
        }
    }
}

void LinuxLobbyUi::RebuildLayout() {
    buttons_.clear();
    hovered_btn_ = -1;

    if (view_mode_ == ViewMode::ManualIp) {
        const char* rows[4][3] = {
            {"1", "2", "3"},
            {"4", "5", "6"},
            {"7", "8", "9"},
            {".", "0", "DEL"},
        };
        for (int r = 0; r < 4; ++r) {
            for (int c = 0; c < 3; ++c) {
                const std::string key = rows[r][c];
                buttons_.push_back({
                    72 + c * 244,
                    272 + r * 72,
                    224,
                    60,
                    key,
                    [this, key]() {
                        if (key == "DEL") {
                            if (!ip_draft_.empty()) ip_draft_.pop_back();
                        } else if (ip_draft_.size() < 15) {
                            ip_draft_ += key;
                        }
                        layout_dirty_ = true;
                    },
                    false,
                    3
                });
            }
        }
        buttons_.push_back({
            820, 272, 388, 72, "CLEAR",
            [this]() {
                ip_draft_.clear();
                layout_dirty_ = true;
            },
            false, 3
        });
        buttons_.push_back({
            820, 364, 388, 72, "BACK",
            [this]() {
                view_mode_ = ViewMode::Main;
                RebuildLayout();
                layout_dirty_ = true;
            },
            false, 3
        });
        buttons_.push_back({
            820, 456, 388, 92, "CONNECT",
            [this]() {
                if (!IsValidIpv4(ip_draft_)) {
                    SetStatus("INVALID IPV4 ADDRESS", true);
                    return;
                }
                const std::string target = ip_draft_;
                view_mode_ = ViewMode::Main;
                RebuildLayout();
                layout_dirty_ = true;
                if (cb_.on_connect) cb_.on_connect(target);
            },
            true, 3
        });
        return;
    }

    if (view_mode_ == ViewMode::Resolution) {
        constexpr int kPresetHeights[5] = {0, 2160, 2880, 3600, 5024};
        for (int i = 0; i < 5; ++i) {
            const int h_val = kPresetHeights[i];
            const std::string label = (h_val == 0) ? "AUTO" : FormatPresetMpLabel(h_val);
            const bool selected = (!res_draft_is_custom_ && res_draft_height_ == h_val);
            buttons_.push_back({
                72 + i * 230, 336, 214, 64, label,
                [this, h_val]() {
                    res_draft_is_custom_ = false;
                    res_draft_height_ = h_val;
                    if (h_val > 0) {
                        res_draft_custom_height_ = ClampCustomDraft(h_val);
                    }
                    RebuildLayout();
                    layout_dirty_ = true;
                },
                selected, 3, true
            });
        }

        const int active_custom = res_draft_is_custom_
            ? ClampCustomDraft(res_draft_custom_height_)
            : ClampCustomDraft(res_draft_height_ > 0 ? res_draft_height_ : kCustomResDefault);
        const bool at_min = res_draft_is_custom_ && (active_custom <= kCustomResMin);
        const bool at_max = res_draft_is_custom_ && (active_custom >= EffectiveMaxResHeight());
        constexpr int kDeltas[4] = {-320, -64, 64, 320};
        constexpr const char* kDeltaLabels[4] = {"-320", "-64", "+64", "+320"};
        for (int i = 0; i < 4; ++i) {
            const int delta = kDeltas[i];
            const bool enabled = !((delta < 0 && at_min) || (delta > 0 && at_max));
            buttons_.push_back({
                72 + i * 288, 444, 272, 64, kDeltaLabels[i],
                [this, delta]() {
                    const int base = res_draft_is_custom_
                        ? res_draft_custom_height_
                        : (res_draft_height_ > 0 ? res_draft_height_ : kCustomResDefault);
                    res_draft_is_custom_ = true;
                    res_draft_custom_height_ = ClampCustomDraft(base + delta);
                    res_draft_height_ = res_draft_custom_height_;
                    RebuildLayout();
                    layout_dirty_ = true;
                },
                false, 3, enabled
            });
        }

        buttons_.push_back({
            72, 540, 368, 68, "RESET",
            [this]() {
                res_draft_is_custom_ = true;
                res_draft_custom_height_ = ClampCustomDraft(kCustomResDefault);
                res_draft_height_ = res_draft_custom_height_;
                RebuildLayout();
                layout_dirty_ = true;
            },
            false, 3, true
        });
        buttons_.push_back({
            456, 540, 368, 68, "CANCEL",
            [this]() {
                view_mode_ = ViewMode::Main;
                RebuildLayout();
                layout_dirty_ = true;
            },
            false, 3, true
        });
        buttons_.push_back({
            840, 540, 368, 68, "APPLY",
            [this]() {
                is_custom_res_ = res_draft_is_custom_;
                custom_res_height_ = ClampCustomDraft(res_draft_custom_height_);
                req_height_ = is_custom_res_ ? custom_res_height_ : res_draft_height_;
                view_mode_ = ViewMode::Main;
                RebuildLayout();
                layout_dirty_ = true;
                if (cb_.on_change_resolution) {
                    cb_.on_change_resolution(req_height_, is_custom_res_, custom_res_height_);
                }
            },
            true, 3, true
        });
        return;
    }

    if (view_mode_ == ViewMode::SpeedTest) {
        buttons_.push_back({
            72, 668, 360, 72,
            speed_test_stats_.completed ? "BACK" : "STOP / BACK",
            [this]() {
                view_mode_ = ViewMode::Main;
                RebuildLayout();
                layout_dirty_ = true;
                if (cb_.on_stop_speed_test) cb_.on_stop_speed_test();
            },
            false, 3
        });
        if (speed_test_stats_.completed || !speed_test_stats_.error.empty()) {
            const std::string host = speed_test_host_;
            buttons_.push_back({
                460, 668, 360, 72, "RE-RUN",
                [this, host]() {
                    if (cb_.on_start_speed_test && !host.empty()) cb_.on_start_speed_test(host);
                },
                true, 3
            });
        }
        return;
    }

    if (view_mode_ == ViewMode::Pairing) {
        buttons_.push_back({
            490, 440, 300, 64, "CANCEL",
            [this]() {
                pairing_host_.clear();
                view_mode_ = ViewMode::Main;
                RebuildLayout();
                layout_dirty_ = true;
                if (cb_.on_cancel_pairing) cb_.on_cancel_pairing();
            },
            false, 3
        });
        return;
    }

    // ViewMode::Main
    bool already_listed = false;
    if (!last_host_ip_.empty()) {
        const size_t check_count = std::min<size_t>(hosts_.size(), 3);
        for (size_t i = 0; i < check_count; ++i) {
            if (hosts_[i].ip == last_host_ip_) {
                already_listed = true;
                break;
            }
        }
    }

    const bool show_reconnect_row = !last_host_ip_.empty() && !already_listed;
    const size_t max_rows = std::min<size_t>(hosts_.size(), show_reconnect_row ? 2u : 3u);
    for (size_t i = 0; i < max_rows; ++i) {
        const std::string ip = hosts_[i].ip;
        const std::string title = hosts_[i].name.empty() ? ip : (hosts_[i].name + " (" + ip + ")");
        buttons_.push_back({
            72,
            180 + static_cast<int>(i) * 80,
            1136,
            68,
            "CONNECT: " + title,
            [this, ip]() {
                if (cb_.on_connect) cb_.on_connect(ip);
            },
            true,
            3
        });
    }

    if (show_reconnect_row) {
        const std::string ip = last_host_ip_;
        buttons_.push_back({
            72,
            180 + static_cast<int>(max_rows) * 80,
            1136,
            68,
            "RECONNECT LAST PC: " + ip,
            [this, ip]() {
                if (cb_.on_connect) cb_.on_connect(ip);
            },
            true,
            3
        });
    }

    // Settings row (y = 502, h = 58, spanning x = 72..1208)
    const int set_y = 502;
    buttons_.push_back({
        72, set_y, 164, 58, "MANUAL IP",
        [this]() {
            ip_draft_ = last_host_ip_;
            view_mode_ = ViewMode::ManualIp;
            RebuildLayout();
            layout_dirty_ = true;
        },
        false, 2
    });
    buttons_.push_back({
        248, set_y, 204, 58, FormatResButtonLabel(),
        [this]() {
            res_draft_is_custom_ = is_custom_res_;
            res_draft_height_ = req_height_;
            res_draft_custom_height_ = ClampCustomDraft(
                is_custom_res_ ? custom_res_height_
                               : (req_height_ > 0 ? req_height_ : kCustomResDefault));
            view_mode_ = ViewMode::Resolution;
            RebuildLayout();
            layout_dirty_ = true;
        },
        false, 2
    });
    const std::string hz_label = (req_refresh_hz_ <= 0)
        ? ((auto_refresh_hz_ >= 50 && auto_refresh_hz_ <= 240)
            ? ("AUTO " + std::to_string(auto_refresh_hz_) + "HZ")
            : "HZ: AUTO")
        : ("HZ: " + std::to_string(req_refresh_hz_));
    buttons_.push_back({
        464, set_y, 156, 58, hz_label,
        [this]() {
            req_refresh_hz_ = NextRefreshHz(refresh_choices_, req_refresh_hz_);
            RebuildLayout();
            layout_dirty_ = true;
            if (cb_.on_change_refresh_hz) cb_.on_change_refresh_hz(req_refresh_hz_);
        },
        false, 2
    });
    std::string floor_label;
    if (floor_cm_ <= 0) {
        if (live_eye_height_m_ > 0.05f) {
            char fbuf[32];
            std::snprintf(fbuf, sizeof(fbuf), "FLOOR AUTO %.2fM", live_eye_height_m_);
            floor_label = fbuf;
        } else {
            floor_label = "FLOOR: AUTO";
        }
    } else {
        floor_label = "FLOOR: " + std::to_string(floor_cm_) + " CM";
    }
    buttons_.push_back({
        632, set_y, 224, 58, floor_label,
        [this]() {
            floor_cm_ = 0;
            RebuildLayout();
            layout_dirty_ = true;
            if (cb_.on_change_floor_cm) cb_.on_change_floor_cm(floor_cm_);
        },
        false, 2
    });
    buttons_.push_back({
        866, set_y, 58, 58, "-",
        [this]() {
            floor_cm_ = std::max(0, floor_cm_ - 5);
            RebuildLayout();
            layout_dirty_ = true;
            if (cb_.on_change_floor_cm) cb_.on_change_floor_cm(floor_cm_);
        },
        false, 3
    });
    buttons_.push_back({
        934, set_y, 58, 58, "+",
        [this]() {
            floor_cm_ = std::min(220, floor_cm_ + 5);
            RebuildLayout();
            layout_dirty_ = true;
            if (cb_.on_change_floor_cm) cb_.on_change_floor_cm(floor_cm_);
        },
        false, 3
    });
    buttons_.push_back({
        1006, set_y, 202, 58, "SPEED TEST",
        [this]() {
            std::string target = last_host_ip_;
            if (target.empty() && !hosts_.empty()) target = hosts_.front().ip;
            if (target.empty()) {
                SetStatus("ENTER OR DISCOVER A PC HOST FIRST", true);
                return;
            }
            speed_test_host_ = target;
            speed_test_stats_ = SpeedTestWorker::Stats{};
            speed_test_stats_.ui_active = true;
            speed_test_stats_.running = true;
            view_mode_ = ViewMode::SpeedTest;
            RebuildLayout();
            layout_dirty_ = true;
            if (cb_.on_start_speed_test) cb_.on_start_speed_test(target);
        },
        false, 2
    });

    // Bottom action bar (y = 668, h = 72)
    const int bar_y = 668;
    buttons_.push_back({
        72, bar_y, 330, 72,
        std::string("ANIMATION: ") + (disable_animation_ ? "OFF" : "ON"),
        [this]() {
            disable_animation_ = !disable_animation_;
            RebuildLayout();
            layout_dirty_ = true;
            if (cb_.on_toggle_animation) cb_.on_toggle_animation(disable_animation_);
        },
        false, 3
    });
    buttons_.push_back({
        422, bar_y, 240, 72, "RECENTER",
        [this]() { if (cb_.on_recenter) cb_.on_recenter(); },
        false, 3
    });
    buttons_.push_back({
        682, bar_y, 280, 72, "EXPORT LOG",
        [this]() { if (cb_.on_export_log) cb_.on_export_log(); },
        false, 3
    });
    buttons_.push_back({
        982, bar_y, 226, 72, "QUIT",
        [this]() { if (cb_.on_quit) cb_.on_quit(); },
        false, 3
    });
}

void LinuxLobbyUi::FillRect(int x, int y, int w, int h, uint32_t rgba) {
    const int x0 = std::max(0, x * kUiScale);
    const int y0 = std::max(0, y * kUiScale);
    const int x1 = std::min<int>(kWidth, (x + w) * kUiScale);
    const int y1 = std::min<int>(kHeight, (y + h) * kUiScale);
    const uint8_t r = static_cast<uint8_t>((rgba >> 24) & 0xFF);
    const uint8_t g = static_cast<uint8_t>((rgba >> 16) & 0xFF);
    const uint8_t b = static_cast<uint8_t>((rgba >> 8) & 0xFF);
    const uint8_t a = static_cast<uint8_t>(rgba & 0xFF);
    for (int py = y0; py < y1; ++py) {
        uint8_t* row = pixels_.data() + (static_cast<size_t>(py) * kWidth + x0) * 4;
        for (int px = x0; px < x1; ++px) {
            row[0] = r;
            row[1] = g;
            row[2] = b;
            row[3] = a;
            row += 4;
        }
    }
}

void LinuxLobbyUi::StrokeRect(int x, int y, int w, int h, int t, uint32_t rgba) {
    FillRect(x, y, w, t, rgba);
    FillRect(x, y + h - t, w, t, rgba);
    FillRect(x, y, t, h, rgba);
    FillRect(x + w - t, y, t, h, rgba);
}

void LinuxLobbyUi::DrawText(int x, int y, const std::string& text, int scale, uint32_t rgba) {
    int cx = x;
    for (char c : text) {
        const uint8_t* rows = LookupGlyph(c);
        for (int r = 0; r < 7; ++r) {
            for (int col = 0; col < 5; ++col) {
                if (rows[r] & (1u << (4 - col))) {
                    FillRect(cx + col * scale, y + r * scale, scale, scale, rgba);
                }
            }
        }
        cx += 6 * scale;
        if (cx > kLogicalWidth - 40) break;
    }
}

void LinuxLobbyUi::RestoreCursorFromBase() {
    if (drawn_cursor_x_ < 0 || drawn_cursor_y_ < 0) return;
    const int x0 = std::max(0, (drawn_cursor_x_ - 6) * kUiScale);
    const int y0 = std::max(0, (drawn_cursor_y_ - 6) * kUiScale);
    const int x1 = std::min<int>(kWidth, (drawn_cursor_x_ + 6) * kUiScale);
    const int y1 = std::min<int>(kHeight, (drawn_cursor_y_ + 6) * kUiScale);
    if (x1 <= x0 || y1 <= y0) return;
    const size_t span_bytes = static_cast<size_t>(x1 - x0) * 4;
    for (int py = y0; py < y1; ++py) {
        const size_t off = (static_cast<size_t>(py) * kWidth + x0) * 4;
        std::memcpy(pixels_.data() + off, base_pixels_.data() + off, span_bytes);
    }
}

void LinuxLobbyUi::StampCursor(int x, int y) {
    if (x >= 0 && y >= 0) {
        FillRect(x - 6, y - 6, 12, 12, kTextColor);
        drawn_cursor_x_ = x;
        drawn_cursor_y_ = y;
    } else {
        drawn_cursor_x_ = -1;
        drawn_cursor_y_ = -1;
    }
}

void LinuxLobbyUi::SetVersionWarning(const std::string& warning) {
    if (version_warning_ == warning) return;
    version_warning_ = warning;
    layout_dirty_ = true;
}

bool LinuxLobbyUi::RenderIfDirty() {
    if (!layout_dirty_ && !cursor_dirty_) return false;

    if (layout_dirty_) {
        layout_dirty_ = false;
        cursor_dirty_ = false;

        // Background + outer frame
        FillRect(0, 0, kLogicalWidth, kLogicalHeight, kBgColor);
        StrokeRect(16, 16, kLogicalWidth - 32, kLogicalHeight - 32, 3, kBorderColor);

        // Header
        DrawText(72, 54, "PYROLINKVR  //  STEAM FRAME NATIVE", 4, kAccentTextColor);
        DrawText(72, 102, "VERSION " + version_ + "   (LINUX ARM64)", 2, kMutedTextColor);
        FillRect(72, 136, kLogicalWidth - 144, 2, kBorderColor);

        if (view_mode_ == ViewMode::Main) {
            if (hosts_.empty() && last_host_ip_.empty()) {
                FillRect(72, 180, 1136, 140, kCardColor);
                StrokeRect(72, 180, 1136, 140, 2, kBorderColor);
                DrawText(104, 222, "SCANNING LAN FOR PYROLINKVR PC STREAMER...", 3, kTextColor);
                DrawText(104, 266, "START PYROLINKVR ON YOUR WINDOWS PC OR USE MANUAL IP BELOW", 2, kMutedTextColor);
            } else {
                DrawText(72, 152, "AVAILABLE PCS:", 2, kMutedTextColor);
            }
        } else if (view_mode_ == ViewMode::ManualIp) {
            DrawText(72, 152, "MANUAL PC IPV4 ADDRESS:", 2, kMutedTextColor);
            FillRect(72, 180, 1136, 72, kCardColor);
            StrokeRect(72, 180, 1136, 72, 2, kAccentTextColor);
            DrawText(104, 202, ip_draft_ + "_", 4, kTextColor);
        } else if (view_mode_ == ViewMode::Resolution) {
            DrawText(72, 152, "RENDER RESOLUTION (PER-EYE PIXEL BUDGET):", 2, kMutedTextColor);
            FillRect(72, 176, 1136, 136, kCardColor);
            StrokeRect(72, 176, 1136, 136, 2, kAccentTextColor);

            const int eff_sq = res_draft_is_custom_ ? ClampCustomDraft(res_draft_custom_height_) : res_draft_height_;
            if (eff_sq <= 0) {
                if (auto_res_height_ > 0) {
                    const auto [w, h] = ComputeEyeDimensions(auto_res_height_);
                    const double mp = (static_cast<double>(w) * static_cast<double>(h)) / 1e6;
                    char line1[96];
                    std::snprintf(line1, sizeof(line1), "%d X %d / EYE", w, h);
                    DrawText(104, 196, line1, 4, kTextColor);
                    char line2[128];
                    std::snprintf(line2, sizeof(line2), "%.1f MP PER EYE (AUTO - 150%% PANEL)", mp);
                    DrawText(104, 244, line2, 2, kMutedTextColor);
                } else {
                    DrawText(104, 206, "AUTO (150% PANEL)", 4, kTextColor);
                    DrawText(104, 256, "150% LINEAR PANEL RESOLUTION (CAPPED AT 25.2 MP)", 2, kMutedTextColor);
                }
            } else {
                const auto [w, h] = ComputeEyeDimensions(eff_sq);
                const double mp = (static_cast<double>(w) * static_cast<double>(h)) / 1e6;
                char line1[96];
                std::snprintf(line1, sizeof(line1), "%d X %d / EYE", w, h);
                DrawText(104, 196, line1, 4, kTextColor);

                char line2[128];
                std::snprintf(line2, sizeof(line2), "%.1f MP PER EYE (%s)",
                              mp, res_draft_is_custom_ ? "CUSTOM" : "PRESET");
                DrawText(104, 244, line2, 2, kMutedTextColor);

                if (mp > 25.5) {
                    DrawText(104, 276, "HIGH VRAM - SOME GAMES MAY STRUGGLE OR FAIL TO LAUNCH", 2, kWarnTextColor);
                }
            }
            DrawText(72, 416, "CUSTOM FINE-TUNING:", 2, kMutedTextColor);
        } else if (view_mode_ == ViewMode::SpeedTest) {
            FillRect(72, 180, 1136, 360, kCardColor);
            StrokeRect(72, 180, 1136, 360, 2, kBorderColor);
            DrawText(104, 208, "DOWNLOAD SPEED TEST  //  " + speed_test_host_, 3, kAccentTextColor);

            char line1[128];
            std::snprintf(line1, sizeof(line1), "CURRENT: %.0f MBPS    PEAK CLEAN: %.0f MBPS",
                          speed_test_stats_.current_mbps, speed_test_stats_.peak_clean_mbps);
            DrawText(104, 272, line1, 3, kTextColor);

            char line2[128];
            std::snprintf(line2, sizeof(line2), "LOSS: %.2f%%    JITTER: %.2f MS",
                          speed_test_stats_.loss_pct, speed_test_stats_.jitter_ms);
            DrawText(104, 330, line2, 3, kMutedTextColor);

            if (!speed_test_stats_.error.empty()) {
                DrawText(104, 384, "ERROR: " + speed_test_stats_.error, 2, kErrorTextColor);
            } else {
                DrawText(104, 384,
                         speed_test_stats_.completed ? "COMPLETE" : "MEASURING LINK THROUGHPUT...",
                         2, kMutedTextColor);
            }

            // Progress bar
            FillRect(104, 430, 1072, 28, kProgressTrackColor);
            StrokeRect(104, 430, 1072, 28, 2, kBorderColor);
            const float prog = std::clamp(speed_test_stats_.progress, 0.0f, 1.0f);
            const int fill_w = static_cast<int>(std::lround(prog * 1068.0f));
            if (fill_w > 0) {
                FillRect(106, 432, fill_w, 24, kProgressFillColor);
            }
        } else if (view_mode_ == ViewMode::Pairing) {
            FillRect(160, 210, 960, 320, kCardColor);
            StrokeRect(160, 210, 960, 320, 3, kAccentTextColor);
            DrawText(220, 252, "ACCEPT PAIRING ON YOUR PC", 4, kAccentTextColor);
            DrawText(220, 316, "HOST: " + pairing_host_, 3, kTextColor);
            DrawText(220, 368, "CLICK APPROVE IN THE PYROLINKVR WINDOW ON YOUR PC", 2, kMutedTextColor);
        }

        // Buttons
        for (size_t i = 0; i < buttons_.size(); ++i) {
            const auto& b = buttons_[i];
            const bool hovered = b.enabled && (static_cast<int>(i) == hovered_btn_);
            const uint32_t fill = !b.enabled
                ? kBtnDisabledColor
                : (b.primary ? (hovered ? kPrimaryHoverColor : kPrimaryColor)
                             : (hovered ? kBtnHoverColor : kBtnColor));
            const uint32_t border = !b.enabled
                ? kBtnDisabledBorderColor
                : (hovered ? kTextColor : kBorderColor);
            const uint32_t fg = !b.enabled ? kBtnDisabledTextColor : kTextColor;
            FillRect(b.x, b.y, b.w, b.h, fill);
            StrokeRect(b.x, b.y, b.w, b.h, hovered ? 3 : 2, border);
            const int text_y = b.y + std::max(8, (b.h - 7 * b.text_scale) / 2);
            DrawText(b.x + 20, text_y, b.label, b.text_scale, fg);
        }

        // Status banner (Main and ManualIp); amber non-blocking version mismatch warning when no error is active
        if (view_mode_ == ViewMode::Main || view_mode_ == ViewMode::ManualIp) {
            const bool show_warn = !status_is_error_ && !version_warning_.empty();
            const uint32_t bg = show_warn ? kWarnBgColor : kCardColor;
            const uint32_t border = status_is_error_ ? kErrorTextColor : (show_warn ? kWarnBorderColor : kBorderColor);
            const uint32_t fg = status_is_error_ ? kErrorTextColor : (show_warn ? kWarnTextColor : kTextColor);
            const std::string& line = show_warn ? ("! " + version_warning_) : status_;
            FillRect(72, 574, 1136, 68, bg);
            StrokeRect(72, 574, 1136, 68, 2, border);
            constexpr size_t kMaxCharsPerLine = 84;
            if (line.size() <= kMaxCharsPerLine) {
                DrawText(96, 598, line, 2, fg);
            } else {
                size_t split = line.rfind(' ', kMaxCharsPerLine);
                if (split == std::string::npos || split < 32) {
                    split = kMaxCharsPerLine;
                }
                const std::string line1 = line.substr(0, split);
                size_t start2 = split;
                while (start2 < line.size() && line[start2] == ' ') ++start2;
                std::string line2 = line.substr(start2);
                if (line2.size() > kMaxCharsPerLine) {
                    line2.resize(kMaxCharsPerLine - 3);
                    line2 += "...";
                }
                DrawText(96, 588, line1, 2, fg);
                DrawText(96, 612, line2, 2, fg);
            }
        }

        // Snapshot cursor-free base framebuffer before stamping the cursor dot
        std::memcpy(base_pixels_.data(), pixels_.data(), pixels_.size());
        StampCursor(hover_x_, hover_y_);
        return true;
    }

    // Fast path: only the cursor moved without changing hovered button
    cursor_dirty_ = false;
    RestoreCursorFromBase();
    StampCursor(hover_x_, hover_y_);
    return true;
}

} // namespace pyrolinkvr
