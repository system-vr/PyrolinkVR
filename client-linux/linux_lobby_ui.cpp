#include "linux_lobby_ui.h"

#include <algorithm>
#include <cctype>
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
constexpr uint32_t kPrimaryColor = 0xE65C1AFFu;
constexpr uint32_t kPrimaryHoverColor = 0xFF7733FFu;
constexpr uint32_t kTextColor = 0xF0F4FFFFu;
constexpr uint32_t kMutedTextColor = 0xA0B2D6FFu;
constexpr uint32_t kErrorTextColor = 0xFF6B6BFFu;
constexpr uint32_t kAccentTextColor = 0xFF9955FFu;

} // namespace

LinuxLobbyUi::LinuxLobbyUi(std::string version, std::string last_host_ip, bool disable_animation, Callbacks cb)
    : version_(std::move(version)),
      last_host_ip_(std::move(last_host_ip)),
      disable_animation_(disable_animation),
      cb_(std::move(cb)),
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
    RebuildLayout();
    dirty_ = true;
}

void LinuxLobbyUi::SetStatus(const std::string& text, bool is_error) {
    if (status_ == text && status_is_error_ == is_error) return;
    status_ = text;
    status_is_error_ = is_error;
    dirty_ = true;
}

void LinuxLobbyUi::SetLastHostIp(const std::string& ip) {
    if (last_host_ip_ == ip) return;
    last_host_ip_ = ip;
    RebuildLayout();
    dirty_ = true;
}

void LinuxLobbyUi::UpdateHover(float u, float v) {
    const int nx = (u >= 0.0f && u <= 1.0f) ? static_cast<int>(u * kWidth) : -1;
    const int ny = (v >= 0.0f && v <= 1.0f) ? static_cast<int>(v * kHeight) : -1;
    if (nx != hover_x_ || ny != hover_y_) {
        hover_x_ = nx;
        hover_y_ = ny;
        dirty_ = true;
    }
}

void LinuxLobbyUi::HandleClick(float u, float v) {
    if (u < 0.0f || u > 1.0f || v < 0.0f || v > 1.0f) return;
    const int cx = static_cast<int>(u * kWidth);
    const int cy = static_cast<int>(v * kHeight);
    for (const auto& b : buttons_) {
        if (cx >= b.x && cx <= b.x + b.w && cy >= b.y && cy <= b.y + b.h) {
            // Copy callback before invoking: handlers such as ANIMATION call
            // RebuildLayout(), which clears buttons_ and would destroy b.on_click mid-call.
            auto cb = b.on_click;
            if (cb) cb();
            return;
        }
    }
}

void LinuxLobbyUi::RebuildLayout() {
    buttons_.clear();

    // Check up front whether last_host_ip_ is already among the first 4 discovered hosts.
    // Reserve row 3 for RECONNECT LAST PC when it is not, so buttons never exceed 4 rows
    // (max bottom y = 190 + 3*86 + 72 = 520, cleanly above the status banner at y = 574).
    bool already_listed = false;
    if (!last_host_ip_.empty()) {
        const size_t check_count = std::min<size_t>(hosts_.size(), 4);
        for (size_t i = 0; i < check_count; ++i) {
            if (hosts_[i].ip == last_host_ip_) {
                already_listed = true;
                break;
            }
        }
    }

    const bool show_reconnect_row = !last_host_ip_.empty() && !already_listed;
    const size_t max_rows = std::min<size_t>(hosts_.size(), show_reconnect_row ? 3u : 4u);
    for (size_t i = 0; i < max_rows; ++i) {
        const std::string ip = hosts_[i].ip;
        const std::string title = hosts_[i].name.empty() ? ip : (hosts_[i].name + " (" + ip + ")");
        buttons_.push_back({
            72,
            190 + static_cast<int>(i) * 86,
            1136,
            72,
            "CONNECT: " + title,
            [this, ip]() {
                if (cb_.on_connect) cb_.on_connect(ip);
            },
            true
        });
    }

    if (show_reconnect_row) {
        const std::string ip = last_host_ip_;
        buttons_.push_back({
            72,
            190 + static_cast<int>(max_rows) * 86,
            1136,
            72,
            "RECONNECT LAST PC: " + ip,
            [this, ip]() {
                if (cb_.on_connect) cb_.on_connect(ip);
            },
            true
        });
    }

    // Bottom action bar
    const int bar_y = 668;
    buttons_.push_back({
        72, bar_y, 330, 72,
        std::string("ANIMATION: ") + (disable_animation_ ? "OFF" : "ON"),
        [this]() {
            disable_animation_ = !disable_animation_;
            RebuildLayout();
            dirty_ = true;
            if (cb_.on_toggle_animation) cb_.on_toggle_animation(disable_animation_);
        },
        false
    });
    buttons_.push_back({
        422, bar_y, 240, 72,
        "RECENTER",
        [this]() { if (cb_.on_recenter) cb_.on_recenter(); },
        false
    });
    buttons_.push_back({
        682, bar_y, 280, 72,
        "EXPORT LOG",
        [this]() { if (cb_.on_export_log) cb_.on_export_log(); },
        false
    });
    buttons_.push_back({
        982, bar_y, 226, 72,
        "QUIT",
        [this]() { if (cb_.on_quit) cb_.on_quit(); },
        false
    });
}

void LinuxLobbyUi::FillRect(int x, int y, int w, int h, uint32_t rgba) {
    const int x0 = std::max(0, x);
    const int y0 = std::max(0, y);
    const int x1 = std::min<int>(kWidth, x + w);
    const int y1 = std::min<int>(kHeight, y + h);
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
        if (cx > static_cast<int>(kWidth) - 40) break;
    }
}

bool LinuxLobbyUi::RenderIfDirty() {
    if (!dirty_) return false;
    dirty_ = false;

    // Background + outer frame
    FillRect(0, 0, kWidth, kHeight, kBgColor);
    StrokeRect(16, 16, kWidth - 32, kHeight - 32, 3, kBorderColor);

    // Header
    DrawText(72, 54, "PYROLINKVR  //  STEAM FRAME NATIVE", 4, kAccentTextColor);
    DrawText(72, 102, "VERSION " + version_ + "   (LINUX ARM64)", 2, kMutedTextColor);
    FillRect(72, 136, kWidth - 144, 2, kBorderColor);

    // Section title
    if (hosts_.empty() && last_host_ip_.empty()) {
        FillRect(72, 190, 1136, 140, kCardColor);
        StrokeRect(72, 190, 1136, 140, 2, kBorderColor);
        DrawText(104, 232, "SCANNING LAN FOR PYROLINKVR PC STREAMER...", 3, kTextColor);
        DrawText(104, 276, "START PYROLINKVR ON YOUR WINDOWS PC ON THE SAME NETWORK", 2, kMutedTextColor);
    } else {
        DrawText(72, 156, "AVAILABLE PCS:", 2, kMutedTextColor);
    }

    // Buttons
    for (const auto& b : buttons_) {
        const bool hovered =
            (hover_x_ >= b.x && hover_x_ <= b.x + b.w && hover_y_ >= b.y && hover_y_ <= b.y + b.h);
        const uint32_t fill = b.primary
            ? (hovered ? kPrimaryHoverColor : kPrimaryColor)
            : (hovered ? kBtnHoverColor : kBtnColor);
        FillRect(b.x, b.y, b.w, b.h, fill);
        StrokeRect(b.x, b.y, b.w, b.h, hovered ? 3 : 2, hovered ? kTextColor : kBorderColor);
        DrawText(b.x + 24, b.y + 24, b.label, 3, kTextColor);
    }

    // Status banner
    FillRect(72, 574, 1136, 68, kCardColor);
    StrokeRect(72, 574, 1136, 68, 2, status_is_error_ ? kErrorTextColor : kBorderColor);
    DrawText(96, 598, status_, 2, status_is_error_ ? kErrorTextColor : kTextColor);

    // Hover cursor dot
    if (hover_x_ >= 0 && hover_y_ >= 0) {
        FillRect(hover_x_ - 6, hover_y_ - 6, 12, 12, kTextColor);
    }
    return true;
}

} // namespace pyrolinkvr
