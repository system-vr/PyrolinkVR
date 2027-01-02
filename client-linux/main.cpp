#include "client_engine.h"
#include "lan_discovery.h"
#include "linux_lobby_ui.h"
#include "linux_settings.h"
#include "log.h"
#include "net/log_uploader.h"
#include "platform_linux.h"

#include <atomic>
#include <chrono>
#include <csignal>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <thread>

namespace {

std::atomic<bool> g_quit_requested{false};

void HandleTerminationSignal(int) {
    g_quit_requested.store(true, std::memory_order_release);
}

bool CopyFileTo(const std::string& src_path, const std::string& dst_path) {
    std::ifstream in(src_path, std::ios::binary);
    if (!in.is_open()) return false;
    std::ofstream out(dst_path, std::ios::binary | std::ios::trunc);
    if (!out.is_open()) return false;
    out << in.rdbuf();
    return out.good();
}

// Appends up to max_bytes from the tail of src_path into out with a clear section banner.
bool AppendLogTail(std::ofstream& out,
                   const std::filesystem::path& src_path,
                   const char* section_title,
                   std::uintmax_t max_bytes) {
    std::error_code ec;
    if (!std::filesystem::exists(src_path, ec) || !std::filesystem::is_regular_file(src_path, ec)) {
        return false;
    }
    const std::uintmax_t file_size = std::filesystem::file_size(src_path, ec);
    if (ec || file_size == 0) {
        return false;
    }

    std::ifstream in(src_path, std::ios::binary);
    if (!in) {
        return false;
    }

    const bool truncated = file_size > max_bytes;
    if (truncated) {
        in.seekg(static_cast<std::streamoff>(file_size - max_bytes), std::ios::beg);
    }

    out << "\n===== " << section_title
        << (truncated ? " (tail)" : "")
        << " (" << src_path.filename().string() << ") =====\n";

    char buf[8192];
    while (in) {
        in.read(buf, sizeof(buf));
        const std::streamsize n = in.gcount();
        if (n > 0) {
            out.write(buf, n);
        }
    }
    out << "\n";
    return true;
}

// Copies a sibling log file into downloads_dir if it exists and is non-empty.
void CopyOptionalLogToDownloads(const std::filesystem::path& src_path,
                                const std::filesystem::path& downloads_dir,
                                const char* dest_name) {
    std::error_code ec;
    if (!std::filesystem::exists(src_path, ec) || std::filesystem::file_size(src_path, ec) == 0) {
        return;
    }
    std::filesystem::copy_file(
        src_path,
        downloads_dir / dest_name,
        std::filesystem::copy_options::overwrite_existing,
        ec);
}

// Builds a combined temporary log file containing previous/console logs + current client.log
// for one-click UDP upload to the PC streamer.
std::string BuildCombinedUploadLog(const std::string& current_log_path) {
    const std::filesystem::path current_path(current_log_path);
    const std::filesystem::path log_dir = current_path.parent_path();
    const std::filesystem::path bundle_path = log_dir / "client.export-bundle.tmp.log";

    std::ofstream out(bundle_path, std::ios::binary | std::ios::trunc);
    if (!out) {
        return current_log_path;
    }

    // Stay strictly within UploadLogFileToHost's 48 KB tail cap (~46 KB payload + banners)
    // so previous-session crash/console logs at the top of the bundle are never truncated.
    AppendLogTail(out, log_dir / "client.previous.log",  "PREVIOUS SESSION CLIENT LOG",  20 * 1024);
    AppendLogTail(out, log_dir / "console.previous.log", "PREVIOUS SESSION CONSOLE LOG",  6 * 1024);
    AppendLogTail(out, log_dir / "console.log",          "CURRENT SESSION CONSOLE LOG",   6 * 1024);
    AppendLogTail(out, current_path,                     "CURRENT SESSION CLIENT LOG",   14 * 1024);

    out.flush();
    out.close();
    return bundle_path.string();
}

} // namespace

int main(int argc, char** argv) {
    std::string cli_host_ip;
    bool cli_disable_animation = false;
    int cli_height = 0;
    int cli_hz = 0;

    for (int i = 1; i < argc; ++i) {
        if (std::strcmp(argv[i], "--host") == 0 && i + 1 < argc) {
            cli_host_ip = argv[++i];
        } else if (std::strcmp(argv[i], "--no-animation") == 0) {
            cli_disable_animation = true;
        } else if (std::strcmp(argv[i], "--height") == 0 && i + 1 < argc) {
            try { cli_height = std::stoi(argv[++i]); } catch (...) {}
        } else if (std::strcmp(argv[i], "--hz") == 0 && i + 1 < argc) {
            try { cli_hz = std::stoi(argv[++i]); } catch (...) {}
        }
    }

    const std::string data_dir = pyrolinkvr::linux_platform::GetDataDir();
    const std::string config_dir = pyrolinkvr::linux_platform::GetConfigDir();
    const std::string log_path = data_dir + "/client.log";
    const std::string identity_path = config_dir + "/identity.ed25519";

    // Rotate existing client.log -> client.previous.log so relaunching after a crash
    // or disconnect never overwrites the previous session's diagnostic log.
    {
        std::string prev_log_path = log_path;
        const size_t dot = prev_log_path.rfind(".log");
        if (dot != std::string::npos && dot + 4 == prev_log_path.size()) {
            prev_log_path.replace(dot, 4, ".previous.log");
        } else {
            prev_log_path += ".previous";
        }
        std::error_code ec;
        if (std::filesystem::exists(log_path, ec)) {
            std::filesystem::rename(log_path, prev_log_path, ec);
        }
    }

    pyrolinkvr::SetLogPath(log_path);
    pyrolinkvr::LogSetStage("linux:startup");
    CLOG("PyrolinkVR native Linux client starting (device='%s', log='%s')",
         pyrolinkvr::linux_platform::ReadDeviceModel().c_str(), log_path.c_str());
    pyrolinkvr::LogFlush();

    std::signal(SIGINT, HandleTerminationSignal);
    std::signal(SIGTERM, HandleTerminationSignal);
    // Prevent stray SIGPIPE from closed PipeWire/OpenXR/IPC pipes killing the process.
    std::signal(SIGPIPE, SIG_IGN);

    pyrolinkvr::LinuxSettings settings = pyrolinkvr::LoadLinuxSettings(config_dir);
    if (cli_disable_animation) settings.disable_vortex_animation = true;
    if (cli_height > 0) settings.req_height = cli_height;
    if (cli_hz > 0) settings.req_refresh_hz = cli_hz;
    // Migrate prior top presets (5120 / 5280) to the HL:Alyx-safe 25.2 MP top preset (5024); leave custom values untouched.
    if (cli_height <= 0 && !settings.resolution_is_custom && (settings.req_height == 5120 || settings.req_height == 5280)) {
        settings.req_height = 5024;
    }
    // A saved custom resolution wins over the preset height unless --height was given.
    if (cli_height <= 0 && settings.resolution_is_custom) {
        settings.req_height = pyrolinkvr::ClampCustomResolutionHeight(settings.custom_resolution_height);
    }

    pyrolinkvr::UnlockSteamFrameRefreshRate(
        settings.req_refresh_hz > 0 ? static_cast<float>(settings.req_refresh_hz) : 144.0f,
        /*force_update=*/false);
    pyrolinkvr::SteamOsScanGuard scan_guard;

    const bool auto_connect = !cli_host_ip.empty();
    const std::string initial_host = auto_connect ? cli_host_ip : settings.last_host_ip;

    pyrolinkvr::LanDiscovery discovery;
    discovery.Start(40210, initial_host);

    pyrolinkvr::ClientEngine engine;
    engine.SetIdentityKeyPath(identity_path);
    engine.SetTurnOffAnimation(settings.disable_vortex_animation);
    engine.SetFloorTargetCm(settings.floor_cm);

    std::string active_host = initial_host;
    pyrolinkvr::LinuxLobbyUi* ui_ptr = nullptr;

    pyrolinkvr::LinuxLobbyUi::Callbacks cb{};
    cb.on_connect = [&](const std::string& host_ip) {
        active_host = host_ip;
        settings.last_host_ip = host_ip;
        pyrolinkvr::SaveLinuxSettings(config_dir, settings);
        discovery.SetSavedHostIp(host_ip);
        if (ui_ptr) {
            ui_ptr->SetLastHostIp(host_ip);
            ui_ptr->SetStatus("CONNECTING TO " + host_ip + "...", false);
            if (ui_ptr->RenderIfDirty()) {
                engine.UpdateLobbyPixels(ui_ptr->pixels(), ui_ptr->byte_size());
            }
        }
        engine.ConnectFromLobby(host_ip, 40221, settings.req_height, settings.req_refresh_hz, settings.floor_cm);
    };
    cb.on_toggle_animation = [&](bool off) {
        settings.disable_vortex_animation = off;
        pyrolinkvr::SaveLinuxSettings(config_dir, settings);
        engine.SetTurnOffAnimation(off);
    };
    cb.on_change_resolution = [&](int req_h, bool is_custom, int custom_h) {
        settings.resolution_is_custom = is_custom;
        settings.custom_resolution_height = pyrolinkvr::ClampCustomResolutionHeight(custom_h);
        settings.req_height = is_custom ? settings.custom_resolution_height : req_h;
        pyrolinkvr::SaveLinuxSettings(config_dir, settings);
    };
    cb.on_change_refresh_hz = [&](int hz) {
        settings.req_refresh_hz = hz;
        pyrolinkvr::SaveLinuxSettings(config_dir, settings);
        pyrolinkvr::UnlockSteamFrameRefreshRate(
            hz > 0 ? static_cast<float>(hz) : 144.0f,
            /*force_update=*/true);
        if (ui_ptr && hz > 0) {
            ui_ptr->SetStatus(
                "Requested " + std::to_string(hz) + " Hz - if SteamOS stays at 72 Hz, set " +
                std::to_string(hz) + " Hz in SteamOS Quick Settings",
                false);
        }
    };
    cb.on_change_floor_cm = [&](int cm) {
        settings.floor_cm = cm;
        pyrolinkvr::SaveLinuxSettings(config_dir, settings);
        engine.SetFloorTargetCm(cm);
    };
    cb.on_start_speed_test = [&](const std::string& host_ip) {
        active_host = host_ip;
        engine.StartSpeedTest(host_ip, 40221);
    };
    cb.on_stop_speed_test = [&]() {
        engine.StopSpeedTest(true);
    };
    cb.on_cancel_pairing = [&]() {
        engine.CancelPendingConnect();
    };
    cb.on_recenter = [&]() {
        engine.RecenterLobby();
    };
    cb.on_export_log = [&]() {
        pyrolinkvr::LogFlush();
        const std::filesystem::path downloads_dir(pyrolinkvr::linux_platform::GetDownloadsDir());
        const std::string dl_path = (downloads_dir / "pyrolinkvr-client.log").string();
        const bool copied = CopyFileTo(log_path, dl_path);

        const std::filesystem::path log_dir = std::filesystem::path(log_path).parent_path();
        CopyOptionalLogToDownloads(log_dir / "client.previous.log",  downloads_dir, "pyrolinkvr-client.previous.log");
        CopyOptionalLogToDownloads(log_dir / "console.log",          downloads_dir, "pyrolinkvr-console.log");
        CopyOptionalLogToDownloads(log_dir / "console.previous.log", downloads_dir, "pyrolinkvr-console.previous.log");

        std::string target_host = active_host;
        if (target_host.empty()) {
            const auto hosts = discovery.Snapshot();
            if (!hosts.empty()) {
                target_host = hosts.front().ip;
            }
        }

        bool uploaded = false;
        if (!target_host.empty()) {
            if (ui_ptr) {
                ui_ptr->SetStatus("UPLOADING LOG TO " + target_host + "...", false);
                if (ui_ptr->RenderIfDirty()) {
                    engine.UpdateLobbyPixels(ui_ptr->pixels(), ui_ptr->byte_size());
                }
            }
            const std::string upload_path = BuildCombinedUploadLog(log_path);
            uploaded = pyrolinkvr::UploadLogFileToHost(target_host, 40221, upload_path);
            if (upload_path != log_path) {
                std::error_code ec;
                std::filesystem::remove(upload_path, ec);
            }
        }
        if (ui_ptr) {
            if (uploaded) {
                ui_ptr->SetStatus("LOG UPLOADED TO PC (" + target_host + ") AND SAVED TO DOWNLOADS", false);
            } else if (copied) {
                ui_ptr->SetStatus("LOG SAVED TO " + dl_path, false);
            } else {
                ui_ptr->SetStatus("LOG EXPORT FAILED", true);
            }
        }
    };
    cb.on_quit = [&]() {
        g_quit_requested.store(true, std::memory_order_release);
    };

#if defined(PYROLINKVR_VER_MAJOR) && defined(PYROLINKVR_VER_MINOR)
    const std::string app_version =
        std::to_string(PYROLINKVR_VER_MAJOR) + "." + std::to_string(PYROLINKVR_VER_MINOR);
#else
#error "PYROLINKVR_VER_MAJOR and PYROLINKVR_VER_MINOR must be defined by CMake"
#endif
    pyrolinkvr::LinuxLobbyUi lobby_ui(app_version, initial_host, settings.disable_vortex_animation, std::move(cb));
    lobby_ui.SetResolution(settings.req_height, settings.resolution_is_custom, settings.custom_resolution_height);
    lobby_ui.SetRefreshHz(settings.req_refresh_hz);
    lobby_ui.SetFloorCm(settings.floor_cm);
    ui_ptr = &lobby_ui;

    engine.StartLobby(initial_host, 40221, nullptr, nullptr,
                      settings.req_height, settings.req_refresh_hz, auto_connect);

    // Upload an initial rendered lobby frame immediately so even --host auto-connect
    // has a valid status panel ready before the first poll tick.
    lobby_ui.SetHosts(discovery.Snapshot());
    if (lobby_ui.RenderIfDirty()) {
        engine.UpdateLobbyPixels(lobby_ui.pixels(), lobby_ui.byte_size());
    }

    uint32_t last_click_seq = 0;
    uint32_t tick = 0;
    bool was_in_lobby = false;
    bool scan_guard_attempted = false;
    bool unlocked_post_xr = false;
    bool discovery_running = true;
    auto last_telemetry_at = std::chrono::steady_clock::now() - std::chrono::seconds(2);
    std::string last_displayed_state;
    auto last_state_poll_at = std::chrono::steady_clock::now();
    while (!g_quit_requested.load(std::memory_order_acquire)) {
        if (!unlocked_post_xr && engine.IsXrSessionReady()) {
            unlocked_post_xr = true;
            pyrolinkvr::UnlockSteamFrameRefreshRate(
                settings.req_refresh_hz > 0 ? static_cast<float>(settings.req_refresh_hz) : 144.0f,
                /*force_update=*/false);
        }
        const auto input = engine.GetLobbyInput();
        if (input.in_lobby) {
            scan_guard_attempted = false;
            if (scan_guard.IsActive()) {
                scan_guard.Release();
            }
            if (!discovery_running) {
                discovery.Start(40210, active_host.empty() ? initial_host : active_host);
                discovery_running = true;
            }
            const bool entered = !was_in_lobby;
            was_in_lobby = true;
            if (entered) {
                // Returning from a connect attempt (pairing timeout/rejection/cancel): drop any stale
                // pairing view so the lobby is usable again and a retry re-enters pairing cleanly.
                lobby_ui.SetPairingHost("");
                last_displayed_state.clear();
                const auto stats = engine.GetStats();
                lobby_ui.SetVersionWarning(engine.GetVersionMismatchWarning());
                if (!stats.last_error.empty()) {
                    lobby_ui.SetStatus(stats.last_error, true);
                }
            }
            lobby_ui.SetEyeAspect(engine.GetEyeAspect());
            lobby_ui.SetAutoResolutionHeight(engine.GetAutoResolutionHeight());
            lobby_ui.SetAutoRefreshHz(engine.GetAutoRefreshHz());
            lobby_ui.SetSupportedRefreshRates(engine.GetSupportedRefreshRates());
            lobby_ui.SetLiveEyeHeight(engine.GetLiveEyeHeightMeters());
            lobby_ui.SetHosts(discovery.Snapshot());
            const auto st_stats = engine.GetSpeedTestStats();
            if (st_stats.ui_active || lobby_ui.view_mode() == pyrolinkvr::LinuxLobbyUi::ViewMode::SpeedTest) {
                lobby_ui.SetSpeedTestStats(st_stats, active_host);
            }
            lobby_ui.UpdateHover(input.hover_u, input.hover_v);
            if (input.click_seq != last_click_seq) {
                last_click_seq = input.click_seq;
                lobby_ui.HandleClick(input.click_u, input.click_v);
            }
            if (lobby_ui.RenderIfDirty() || entered) {
                engine.UpdateLobbyPixels(lobby_ui.pixels(), lobby_ui.byte_size());
            }
        } else {
            if (!scan_guard.IsActive() && !scan_guard_attempted) {
                scan_guard_attempted = true;
                scan_guard.Acquire(active_host.empty() ? initial_host : active_host);
            }
            if (discovery_running) {
                discovery.Stop();
                discovery_running = false;
            }
            was_in_lobby = false;
            // Surface pairing approval or connection errors even while transitioning out of lobby.
            // Polled every ~50 ms so the pairing prompt appears promptly, and the laser hover/click
            // is forwarded while the pairing dialog is up so its CANCEL button works.
            const auto poll_now = std::chrono::steady_clock::now();
            if (poll_now - last_state_poll_at >= std::chrono::milliseconds(50)) {
                last_state_poll_at = poll_now;
                const auto stats = engine.GetStats();
                if (stats.state != last_displayed_state) {
                    last_displayed_state = stats.state;
                    if (stats.state.find("pairing") != std::string::npos) {
                        lobby_ui.SetPairingHost(active_host);
                        if (lobby_ui.RenderIfDirty()) {
                            engine.UpdateLobbyPixels(lobby_ui.pixels(), lobby_ui.byte_size());
                        }
                    } else {
                        lobby_ui.SetPairingHost("");
                        if (!stats.last_error.empty()) {
                            lobby_ui.SetStatus("ERROR: " + stats.last_error, true);
                        }
                        if (lobby_ui.RenderIfDirty()) {
                            engine.UpdateLobbyPixels(lobby_ui.pixels(), lobby_ui.byte_size());
                        }
                    }
                }
            }
            if (lobby_ui.view_mode() == pyrolinkvr::LinuxLobbyUi::ViewMode::Pairing) {
                lobby_ui.UpdateHover(input.hover_u, input.hover_v);
                if (input.click_seq != last_click_seq) {
                    last_click_seq = input.click_seq;
                    lobby_ui.HandleClick(input.click_u, input.click_v);
                }
                if (lobby_ui.RenderIfDirty()) {
                    engine.UpdateLobbyPixels(lobby_ui.pixels(), lobby_ui.byte_size());
                }
            } else {
                last_click_seq = input.click_seq;
            }
        }

        const auto now_tp = std::chrono::steady_clock::now();
        tick++;
        if (now_tp - last_telemetry_at >= std::chrono::milliseconds(1000)) {
            last_telemetry_at = now_tp;
            const auto bat = pyrolinkvr::linux_platform::ReadBattery();
            const auto cbat = pyrolinkvr::linux_platform::ReadControllerBatteries();
            if (bat.valid || cbat.left.valid || cbat.right.valid) {
                engine.SetBatteryStats(
                    bat.valid ? bat.percent : -1, bat.charging,
                    cbat.left.valid ? cbat.left.percent : -1, cbat.left.charging,
                    cbat.right.valid ? cbat.right.percent : -1, cbat.right.charging);
            }
            const auto wifi = pyrolinkvr::linux_platform::ReadWifiStats(
                active_host.empty() ? initial_host : active_host);
            if (wifi.valid) {
                engine.SetWifiStatsV2(wifi.freq_mhz, wifi.link_mbps, wifi.rssi_dbm, wifi.rx_mbps, wifi.tx_mbps);
            }
            const auto stats = engine.GetStats();
            if (!engine.IsRunning() && tick > 4) {
                if (!stats.last_error.empty()) {
                    CLOG("Linux client exiting: %s", stats.last_error.c_str());
                }
                break;
            }
        }

        const bool fast_poll = input.in_lobby ||
            lobby_ui.view_mode() == pyrolinkvr::LinuxLobbyUi::ViewMode::Pairing;
        std::this_thread::sleep_for(std::chrono::milliseconds(fast_poll ? 16 : 50));
    }

    engine.Stop();
    discovery.Stop();
    pyrolinkvr::LogFlush();
    return 0;
}
