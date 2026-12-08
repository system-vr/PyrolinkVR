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

    pyrolinkvr::SetLogPath(log_path);
    pyrolinkvr::LogSetStage("linux:startup");
    CLOG("PyrolinkVR native Linux client starting (device='%s', log='%s')",
         pyrolinkvr::linux_platform::ReadDeviceModel().c_str(), log_path.c_str());
    pyrolinkvr::LogFlush();

    std::signal(SIGINT, HandleTerminationSignal);
    std::signal(SIGTERM, HandleTerminationSignal);

    pyrolinkvr::LinuxSettings settings = pyrolinkvr::LoadLinuxSettings(config_dir);
    if (cli_disable_animation) settings.disable_vortex_animation = true;
    if (cli_height > 0) settings.req_height = cli_height;
    if (cli_hz > 0) settings.req_refresh_hz = cli_hz;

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
    cb.on_recenter = [&]() {
        engine.RecenterLobby();
    };
    cb.on_export_log = [&]() {
        pyrolinkvr::LogFlush();
        const std::string dl_path = pyrolinkvr::linux_platform::GetDownloadsDir() + "/pyrolinkvr-client.log";
        const bool copied = CopyFileTo(log_path, dl_path);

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
            uploaded = pyrolinkvr::UploadLogFileToHost(target_host, 40221, log_path);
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
    const std::string app_version = "0.103";
#endif
    pyrolinkvr::LinuxLobbyUi lobby_ui(app_version, initial_host, settings.disable_vortex_animation, std::move(cb));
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
    std::string last_displayed_state;

    while (!g_quit_requested.load(std::memory_order_acquire)) {
        const auto input = engine.GetLobbyInput();
        if (input.in_lobby) {
            const bool entered = !was_in_lobby;
            was_in_lobby = true;
            if (entered) {
                const auto stats = engine.GetStats();
                if (!stats.last_error.empty()) {
                    lobby_ui.SetStatus(stats.last_error, true);
                }
            }
            lobby_ui.SetHosts(discovery.Snapshot());
            lobby_ui.UpdateHover(input.hover_u, input.hover_v);
            if (input.click_seq != last_click_seq) {
                last_click_seq = input.click_seq;
                lobby_ui.HandleClick(input.click_u, input.click_v);
            }
            if (lobby_ui.RenderIfDirty() || entered) {
                engine.UpdateLobbyPixels(lobby_ui.pixels(), lobby_ui.byte_size());
            }
        } else {
            was_in_lobby = false;
            // Surface pairing approval or connection errors even while transitioning out of lobby.
            if ((tick % 10) == 0) {
                const auto stats = engine.GetStats();
                if (stats.state != last_displayed_state) {
                    last_displayed_state = stats.state;
                    if (stats.state.find("pairing") != std::string::npos) {
                        lobby_ui.SetStatus("APPROVE HEADSET PAIRING ON PC (" + stats.state + ")", false);
                        if (lobby_ui.RenderIfDirty()) {
                            engine.UpdateLobbyPixels(lobby_ui.pixels(), lobby_ui.byte_size());
                        }
                    } else if (!stats.last_error.empty()) {
                        lobby_ui.SetStatus("ERROR: " + stats.last_error, true);
                        if (lobby_ui.RenderIfDirty()) {
                            engine.UpdateLobbyPixels(lobby_ui.pixels(), lobby_ui.byte_size());
                        }
                    }
                }
            }
        }

        if ((tick++ % 60) == 0) {
            const auto bat = pyrolinkvr::linux_platform::ReadBattery();
            if (bat.valid) {
                engine.SetBatteryStats(bat.percent, bat.charging, -1, false, -1, false);
            }
            const auto stats = engine.GetStats();
            if (!engine.IsRunning() && tick > 120) {
                if (!stats.last_error.empty()) {
                    CLOG("Linux client exiting: %s", stats.last_error.c_str());
                }
                break;
            }
        }

        std::this_thread::sleep_for(std::chrono::milliseconds(16));
    }

    engine.Stop();
    discovery.Stop();
    pyrolinkvr::LogFlush();
    return 0;
}
