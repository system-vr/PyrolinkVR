// PyrolinkVR client engine implementation. See client_engine.h for the design.
#include "client_engine.h"
#include "clock.h"
#if defined(__linux__) && !defined(__ANDROID__)
#include "decode/v4l2_video_decoder.h"
#endif
#include "log.h"
#include "pyrolinkvr_generated.h"

#include <flatbuffers/flatbuffers.h>
#ifdef __ANDROID__
#include <android/log.h>
#include <jni.h>
#endif
#include <arpa/inet.h>
#ifndef _WIN32
#include <ifaddrs.h>
#endif
#include <netdb.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <unistd.h>
#include <fcntl.h>
#include <poll.h>
#include <sys/eventfd.h>
#include <sodium.h>
#include <sys/resource.h>

#include <algorithm>
#include <chrono>
#include <cerrno>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>

#define LOG_TAG "PyrolinkClient"
#ifdef __ANDROID__
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, LOG_TAG, __VA_ARGS__)
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, __VA_ARGS__)
#else
#define LOGI(...) CLOG(__VA_ARGS__)
#define LOGE(...) CLOG(__VA_ARGS__)
#endif

namespace pyrolinkvr {
namespace {

double NowMs() { return SteadyNowMs(); }
int64_t NowNs() { return SteadyNowNs(); }

bool IsEthernetInterfaceName(const char* name) {
    if (!name || name[0] == '\0') return false;
    return std::strncmp(name, "eth", 3) == 0 ||
           std::strncmp(name, "en", 2) == 0 ||
           std::strncmp(name, "usb", 3) == 0 ||
           std::strncmp(name, "rndis", 5) == 0 ||
           std::strncmp(name, "ncm", 3) == 0;
}

// Queries the kernel routing table (sends zero packets) to find which local interface
// reaches host_ip, handling dual-homed headsets where Wi-Fi stays active alongside USB Ethernet.
bool ProbeRouteIsEthernet(const std::string& host_ip, int port, std::string& out_iface, bool& out_has_route) {
    out_iface.clear();
    out_has_route = false;
#ifdef _WIN32
    (void)host_ip; (void)port;
    return false;
#else
    sockaddr_in dst{};
    dst.sin_family = AF_INET;
    dst.sin_port = htons(static_cast<uint16_t>(port > 0 ? port : kDefaultHandshakePort));
    if (inet_pton(AF_INET, host_ip.c_str(), &dst.sin_addr) != 1) return false;

    int probe = socket(AF_INET, SOCK_DGRAM, 0);
    if (probe < 0) return false;
    sockaddr_in local{};
    socklen_t local_len = sizeof(local);
    const bool ok = (connect(probe, reinterpret_cast<const sockaddr*>(&dst), sizeof(dst)) == 0) &&
                    (getsockname(probe, reinterpret_cast<sockaddr*>(&local), &local_len) == 0);
    close(probe);
    if (!ok || local.sin_family != AF_INET) return false;
    out_has_route = true;

    ifaddrs* ifas = nullptr;
    if (getifaddrs(&ifas) != 0 || !ifas) return false;
    bool is_eth = false;
    for (ifaddrs* it = ifas; it != nullptr; it = it->ifa_next) {
        if (!it->ifa_name || !it->ifa_addr || it->ifa_addr->sa_family != AF_INET) continue;
        const auto* a = reinterpret_cast<const sockaddr_in*>(it->ifa_addr);
        if (a->sin_addr.s_addr == local.sin_addr.s_addr) {
            out_iface = it->ifa_name;
            is_eth = IsEthernetInterfaceName(it->ifa_name);
            break;
        }
    }
    freeifaddrs(ifas);
    return is_eth;
#endif
}

// Client log transfer. Must match StreamerScheduling.LogChunkHeaderSize and
// StreamerScheduling.MaxLogChunkBytes on the streamer side.
constexpr size_t kLogChunkHeaderSize = 14;
constexpr size_t kLogChunkBytes = 1200;

// Upper bound on chunks sent per frame. A 512 KB log is ~437 chunks, so at 90 Hz this
// drains in well under a second while still pacing the socket at ~1 datagram per ms.
constexpr int kLogChunksPerService = 16;

#ifdef __ANDROID__
bool SetAndroidThreadPriorityViaJni(void* vm_ptr, int priority) {
    if (!vm_ptr) return false;
    auto* vm = static_cast<JavaVM*>(vm_ptr);
    JNIEnv* env = nullptr;
    bool attached = false;
    jint env_res = vm->GetEnv(reinterpret_cast<void**>(&env), JNI_VERSION_1_6);
    if (env_res == JNI_EDETACHED) {
        if (vm->AttachCurrentThread(&env, nullptr) != JNI_OK || !env) {
            return false;
        }
        attached = true;
    } else if (env_res != JNI_OK || !env) {
        return false;
    }
    bool ok = false;
    jclass proc_cls = env->FindClass("android/os/Process");
    if (proc_cls) {
        jmethodID set_prio = env->GetStaticMethodID(proc_cls, "setThreadPriority", "(I)V");
        if (set_prio) {
            env->CallStaticVoidMethod(proc_cls, set_prio, static_cast<jint>(priority));
            if (env->ExceptionCheck()) {
                env->ExceptionClear();
            } else {
                ok = true;
            }
        }
        env->DeleteLocalRef(proc_cls);
    } else if (env->ExceptionCheck()) {
        env->ExceptionClear();
    }
    if (attached) {
        vm->DetachCurrentThread();
    }
    return ok;
}
#endif

} // namespace

void ClientEngine::SetWifiStatsV2(int freq_mhz, int link_mbps, int rssi_dbm, int rx_mbps, int tx_mbps) {
    if (freq_mhz > 0) wifi_freq_mhz_.store(freq_mhz, std::memory_order_relaxed);
    if (link_mbps > 0) wifi_link_mbps_.store(link_mbps, std::memory_order_relaxed);
    if (WifiTelemetryTracker::IsValidRssi(rssi_dbm)) {
        wifi_rssi_dbm_.store(rssi_dbm, std::memory_order_relaxed);
    }
    const WifiEvents ev = wifi_telemetry_.RecordSample(
        NowMs(), freq_mhz, link_mbps, rssi_dbm, rx_mbps, tx_mbps);
    if (ev.fade) {
        CLOG("  wifi event: fade  rssi %d -> %d dBm over %.1f s",
             ev.fade_prev_rssi, ev.fade_new_rssi, ev.fade_dt_s);
    }
    if (ev.roam) {
        CLOG("  wifi event: roam  freq %d -> %d MHz",
             ev.roam_prev_freq, ev.roam_new_freq);
    }
    if (ev.rate_drop) {
        if (WifiTelemetryTracker::IsValidRssi(ev.rate_rssi)) {
            CLOG("  wifi event: rate  link %d -> %d Mb/s (rssi %d)",
                 ev.rate_prev_mbps, ev.rate_new_mbps, ev.rate_rssi);
        } else {
            CLOG("  wifi event: rate  link %d -> %d Mb/s (rssi n/a)",
                 ev.rate_prev_mbps, ev.rate_new_mbps);
        }
    }
}

void ClientEngine::Start(const std::string& host_ip, int port, void* application_vm,
                         void* application_activity, int req_height, int req_refresh_hz) {
    StartLobby(host_ip, port, application_vm, application_activity, req_height, req_refresh_hz, true);
}

void ClientEngine::StartLobby(const std::string& host_ip, int port, void* application_vm,
                              void* application_activity, int req_height, int req_refresh_hz,
                              bool auto_connect) {
    if (session_active_.load()) return;
    application_vm_ = application_vm;
    application_activity_ = application_activity;
    req_height_ = req_height;
    req_refresh_hz_ = req_refresh_hz;
    stop_requested_.store(false);
    lobby_.InitSession(host_ip, port, req_height, req_refresh_hz, floor_target_cm_, !auto_connect);
    CLOG("StartLobby: host=%s port=%d reqHeight=%d reqHz=%d autoConnect=%d",
         host_ip.c_str(), port, req_height_, req_refresh_hz_, (int)auto_connect);
    {
        std::lock_guard<std::mutex> lk(stats_mutex_);
        stats_ = ClientStats{};
        stats_.state = auto_connect ? "connecting" : "lobby";
    }
    {
        std::lock_guard<std::mutex> slk(status_file_mutex_);
        status_host_ = host_ip;
    }
    status_first_frame_published_.store(false, std::memory_order_release);
    status_transport_kind_.store(0, std::memory_order_relaxed);
    WriteStatusFile(auto_connect ? "connecting" : "lobby", false);
    rt_frames_decoded_ = 0;
    rt_frames_presented_ = 0;
    rt_frames_dropped_ = 0;
    rt_frames_repeated_ = 0;
    rt_decode_ms_ = 0.0;
    rt_fps_ = 0.0;
    rt_present_fps_ = 0.0;
    rt_repeat_percent_ = 0.0;
    rt_repeat_link_percent_ = 0.0;
    rt_repeat_pc_percent_ = 0.0;
    rt_repeat_load_percent_ = 0.0;
    window_repeated_link_ = 0;
    window_repeated_pc_ = 0;
    window_repeated_load_ = 0;
    if (thread_.joinable()) thread_.join();
    session_active_.store(true);
    thread_ = std::thread([this, host_ip, port, auto_connect] {
        EngineMainLoop(host_ip, port, auto_connect);
        session_active_.store(false);
    });
}

void ClientEngine::ConnectFromLobby(const std::string& host_ip, int port,
                                    int req_height, int req_refresh_hz, int floor_target_cm) {
    StopSpeedTest(true);
    CLOG("ConnectFromLobby: host=%s port=%d reqHeight=%d reqHz=%d floorCm=%d",
         host_ip.c_str(), port, req_height, req_refresh_hz, floor_target_cm);
    lobby_.QueueConnect(host_ip, port, req_height, req_refresh_hz, floor_target_cm);
    {
        std::lock_guard<std::mutex> lk(stats_mutex_);
        stats_.last_error.clear();
        stats_.state = "connecting";
    }
    {
        std::lock_guard<std::mutex> slk(status_file_mutex_);
        status_host_ = host_ip;
    }
    status_first_frame_published_.store(false, std::memory_order_release);
    WriteStatusFile("connecting", false);
}

void ClientEngine::RecenterLobby() {
    lobby_.RequestRecenter();
}

void ClientEngine::UpdateLobbyPixels(const uint8_t* rgba, size_t byte_len) {
    vortex_.UpdatePanelPixels(rgba, byte_len);
}

ClientEngine::LobbyInputState ClientEngine::GetLobbyInput() const {
    return lobby_.GetInput();
}

void ClientEngine::StartSpeedTest(const std::string& host_ip, int port, int duration_ms, int max_mbps) {
    SetState("speedtest");
    speed_test_.Start(host_ip, port, duration_ms, max_mbps, stop_requested_);
}

void ClientEngine::StopSpeedTest(bool exit_ui_mode) {
    const bool exited_from_active = speed_test_.Stop(exit_ui_mode);
    bool restored_lobby = false;
    if (exited_from_active && !stop_requested_.load()) {
        std::lock_guard<std::mutex> slk(stats_mutex_);
        if (stats_.state == "speedtest") {
            stats_.state = "lobby";
            restored_lobby = true;
        }
    }
    if (restored_lobby) {
        WriteStatusFile("lobby", false);
    }
}

ClientEngine::SpeedTestStats ClientEngine::GetSpeedTestStats() const {
    return speed_test_.GetStats();
}

void ClientEngine::WriteStatusFile(const std::string& raw_state, bool first_frame_presented,
                                   const std::string& error_text) {
    uint64_t frames_presented = 0;
    std::string fallback_error;
    {
        std::lock_guard<std::mutex> lk(stats_mutex_);
        frames_presented = stats_.frames_presented;
        fallback_error = stats_.last_error;
    }
    std::string path;
    std::string host;
    {
        std::lock_guard<std::mutex> lk(status_file_mutex_);
        if (status_file_path_.empty()) return;
        path = status_file_path_;
        host = status_host_;
    }
    ClientStatusSnapshot snap{};
    snap.state = raw_state;
    snap.first_frame_presented = first_frame_presented;
    snap.host = host;
    switch (status_transport_kind_.load(std::memory_order_relaxed)) {
        case 2: snap.transport = "usb"; break;
        case 3: snap.transport = "ethernet"; break;
        case 1: snap.transport = "wifi"; break;
        default: break;
    }
    snap.frames_presented = frames_presented;
    snap.error = !error_text.empty() ? error_text : (raw_state == "error" ? fallback_error : std::string());
    std::lock_guard<std::mutex> wlk(status_file_mutex_);
    if (WriteClientStatusFileAtomic(path, snap)) {
        last_status_write_ms_.store(NowMs(), std::memory_order_relaxed);
    }
}

void ClientEngine::SetState(const std::string& state) {
    {
        std::lock_guard<std::mutex> lk(stats_mutex_);
        stats_.state = state;
    }
    const bool first_frame = (state == "streaming") &&
                             status_first_frame_published_.load(std::memory_order_acquire);
    if (state != "streaming") {
        status_first_frame_published_.store(false, std::memory_order_release);
    }
    WriteStatusFile(state, first_frame);
}

void ClientEngine::SetError(const std::string& error) {
    CLOG("error: %s", error.c_str());
    {
        std::lock_guard<std::mutex> lk(stats_mutex_);
        stats_.state = "error";
        stats_.last_error = error;
    }
    status_first_frame_published_.store(false, std::memory_order_release);
    WriteStatusFile("error", false, error);
}

void ClientEngine::ReportSessionFailure(const std::string& reason) {
    if (suppress_connect_failure_report_ && !stop_requested_.load() && !xr_.session_lost()) {
        CLOG("codec switch: transient connect failure (will retry): %s", reason.c_str());
        return;
    }
    if (session_return_to_lobby_ && !stop_requested_.load() && !xr_.session_lost()) {
        CLOG("session ending, returning to lobby: %s", reason.c_str());
        {
            std::lock_guard<std::mutex> lk(stats_mutex_);
            stats_.state = "returning";
            stats_.last_error = reason;
        }
        status_first_frame_published_.store(false, std::memory_order_release);
        WriteStatusFile("returning", false, reason);
        return;
    }
    SetError(reason);
}

void ClientEngine::CleanupStreamSessionResources() {
    std::lock_guard<std::mutex> lk(lifecycle_mutex_);
    running_.store(false);
    ready_cv_.notify_all();
    presenter_.AbortDrawWaits();
    decode_worker_.Stop();
    if (rx_thread_.joinable()) rx_thread_.join();
    // Notify the PC streamer immediately on client-initiated disconnect (e.g. disconnect
    // intent, app exit, or XR session loss) before tearing down transport & crypto state
    // so the host returns to standby immediately instead of waiting 10 s for silence.
    if ((stop_requested_.load() || cancel_connect_requested_.load(std::memory_order_acquire) ||
         xr_.session_lost()) &&
        !clean_bye_received_.load() &&
        !reconnect_requested_.load(std::memory_order_acquire)) {
        SendClientBye();
    }
    vortex_sfx_active_.store(false, std::memory_order_release);
    presenter_.SetWhiteFade(0.0f);
    presenter_.Shutdown();
    mic_.Stop();
    audio_.Stop();
    ShutdownCodec();
    ClosePartialFd();
    if (sock_ >= 0) { close(sock_); sock_ = -1; }
    usb_tcp_.Close();
    usb_ctrl_tcp_.Close();
    use_usb_tcp_ = false;
    is_wired_ethernet_ = false;
    eth_tcp_timed_out_ = false;
    status_transport_kind_.store(0, std::memory_order_relaxed);
    status_first_frame_published_.store(false, std::memory_order_release);
    keys_.ClearCryptoStates();
}

void ClientEngine::WakePartialFd() {
    std::lock_guard<std::mutex> lk(partial_wake_mu_);
    if (partial_wake_fd_ >= 0) {
        const uint64_t one = 1;
        (void)write(partial_wake_fd_, &one, sizeof(one));
    }
}

void ClientEngine::ClosePartialFd() {
    std::lock_guard<std::mutex> lk(partial_wake_mu_);
    if (partial_wake_fd_ >= 0) {
        close(partial_wake_fd_);
        partial_wake_fd_ = -1;
    }
}

void ClientEngine::Stop() {
    CLOG("Stop requested");
    stop_requested_.store(true);
    StopSpeedTest(true);
    running_.store(false);
    WakePartialFd();
    ready_cv_.notify_all();
    presenter_.AbortDrawWaits();
    // Wake DecodeWorker without joining here: thread_ owns rx_thread_ and decode_worker_
    // while running, so joining thread_ first prevents concurrent std::thread::join() races.
    decode_worker_.RequestStop();
    if (thread_.joinable()) thread_.join();
    CleanupStreamSessionResources();
    xr_session_ready_.store(false, std::memory_order_release);
    vortex_.Shutdown();
    xr_.Shutdown();
    session_active_.store(false);
    std::string prev_state;
    std::string prev_error;
    {
        std::lock_guard<std::mutex> lk(stats_mutex_);
        prev_state = stats_.state;
        prev_error = stats_.last_error;
        stats_.state = "idle";
    }
    status_first_frame_published_.store(false, std::memory_order_release);
    std::string stop_state;
    std::string stop_error;
    ResolveClientStopStatus(prev_state, prev_error, stop_state, stop_error);
    WriteStatusFile(stop_state, false, stop_error);
}

ClientStats ClientEngine::GetStats() const {
    std::lock_guard<std::mutex> lk(stats_mutex_);
    return stats_;
}

void ClientEngine::ResetStreamSessionState() {
    use_ycocg_ = false;
    use_focus_ycocg_ = false;
    chroma444_.store(false, std::memory_order_relaxed);
    focus_cdf97_.store(false, std::memory_order_relaxed);
    active_codec_id_ = VideoCodecId::PyroWave;
    pending_codec_id_.store(0, std::memory_order_release);
    codec_switch_pending_.store(false, std::memory_order_release);
    active_codec_is_inter_frame_.store(false, std::memory_order_relaxed);
    active_codec_is_hybrid_.store(false, std::memory_order_relaxed);
    inter_frame_loss_pending_.store(false, std::memory_order_release);
    last_codec_seq_ = 0;
    decode_frame_is_single_warped_ = false;
    single_warped_active_ = false;
    single_warped_w_ = 0;
    single_warped_h_ = 0;
    hybrid_periph_active_ = false;
    hybrid_periph_w_ = 0;
    hybrid_periph_h_ = 0;
    PublishFoveatedGeometry(0, 0, 0, 0);
    for (auto& s : slots_) {
        s.frame_index = UINT32_MAX;
        s.seq_order = 0;
        s.first_pkt_ms = 0.0;
        s.first_focus_pkt_ms = 0.0;
        s.first_periph_pkt_ms = 0.0;
        s.last_pkt_ms = 0.0;
        s.focus_ready_ms = 0.0;
        s.max_pkt_gap_ms = 0.0;
        s.fec_repairs = 0;
        s.completed = false;
        s.staged.frame_index = UINT32_MAX;
        s.staged.ready_ms = 0.0;
        for (int k = 0; k < 4; k++) {
            s.staged.view_bytes[k] = 0;
            s.view_copied[k] = false;
            s.views[k].Reset(UINT32_MAX, 0);
        }
    }
    next_slot_seq_ = 0;
    retired_frames_ = {};
    decoded_frame_ = UINT32_MAX;
    {
        std::lock_guard<std::mutex> lk(ready_mutex_);
        ready_queue_.clear();
        ready_pool_.clear();
        pending_focus_.valid = false;
        pending_periph0_.valid = false;
        pending_periph0_.seq_order = 0;
    }
    hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
    decode_frame_seq_order_ = 0;
    hybrid_periph_guard_.Reset();
    for (int v = 0; v < 4; ++v) {
        decode_views_[v].reset();
        decode_view_bytes_[v] = 0;
    }
    for (int f = 0; f < 2; ++f) {
        focus_decode_views_[f].reset();
        focus_decode_view_bytes_[f] = 0;
    }
    periph0_decode_view_.reset();
    periph0_decode_view_bytes_ = 0;
    decode_view_is_partial_ = false;
    for (int s = 0; s < Presenter::kPlaneSlots; ++s) {
        slot_warp_params_[s] = {};
    }
    have_decoded_frame_ = false;
    rt_frames_presented_ = 0;
    rt_frames_dropped_ = 0;
    rt_frames_repeated_ = 0;
    {
        std::lock_guard<std::mutex> lk(stats_mutex_);
        stats_.frames_presented = 0;
        stats_.frames_dropped = 0;
        stats_.frames_repeated = 0;
    }
    status_first_frame_published_.store(false, std::memory_order_release);
    last_status_write_ms_.store(0.0, std::memory_order_relaxed);
    last_video_ms_.store(0.0);
    last_frame_complete_ms_.store(0.0);
    stream_started_ms_.store(0.0);
    rx_last_any_ms_.store(0.0);
    rx_datagrams_.store(0);
    rx_rejected_.store(0);
    rx_completed_skips_.store(0);
    rx_retired_skips_.store(0);
    rx_audio_pkts_.store(0);
    rx_ctrl_pkts_.store(0);
    rx_last_frame_idx_.store(0);
    video_peer_known_.store(false);
    next_pose_id_ = 1;
    for (auto& slot : pose_ring_) slot.pose_id = 0;
    pose_history_count_ = 0;
    oldest_pose_id_ = 0;
    newest_pose_id_ = 0;
    displayed_pose_id_ = 0;
    has_last_matched_pose_ = false;
    unfocused_dim_factor_ = 1.0f;
    last_dim_update_ns_ = 0;
    logged_pose_match_ = false;
    pose_matches_ = 0;
    pose_fallbacks_ = 0;
    last_sent_pose_id_ = 0;
    space_generation_ = 0;
    hud_.ResetSession();
    prev_both_sticks_ = false;
    feedback_.ResetSession();
    fec_repairs_total_.store(0);
    last_wake_ms_ = 0.0;
    last_wake_ns_ = 0;
    display_deadline_ms_.store(0.0, std::memory_order_relaxed);
    decode_cost_ema_ms_.store(3.5, std::memory_order_relaxed);
    natural_wake_slack_ms_ = 0.0;
    last_decode_lead_ms_ = 0.0;
    last_spare_raw_ms_ = 0.0;
    last_grace_cap_ms_ = 0.0;
    mid_pose_wake_ms_ = 0.0;
    sub_poses_sent_ = 0;
    predecoded_hits_ = 0;
    inline_decode_hits_ = 0;
    for (auto& b : arr_hist_) b = 0;
    near_miss_repeats_ = 0;
    last_repeat_wake_ms_ = -1.0;
    lead_sum_ms_ = 0.0;
    lead_count_ = 0;
    hud_lead_ema_ms_ = -1.0;
    hud_rx_span_ema_ms_ = 0.0;
    slack_sum_ms_ = 0.0;
    slack_min_ms_ = 1e9;
    slack_max_ms_ = 0.0;
    slack_rem_sum_ms_ = 0.0;
    slack_count_ = 0;
    prev_wake_ms_ = 0.0;
    last_wait_period_ms_ = 0.0;
    pose_rtt_min_ms_ = 1e9;
    lead_min_ms_ = 1e9;
    lead_max_ms_ = -1e9;
    repeat_decoding_ = 0;
    repeat_no_frame_ = 0;
    repeat_link_ = 0;
    repeat_pc_ = 0;
    repeat_load_ = 0;
    last_repeat_cause_ = RepeatCause::Link;
    wifi_telemetry_.Reset();
    host_lag_.Reset();
    for (auto& b : wifi_gap_hist_) b.store(0, std::memory_order_relaxed);
    wifi_window_start_ms_ = NowMs();
    repeat_in_flight_age_sum_ms_ = 0.0;
    repeat_in_flight_age_max_ms_ = 0.0;
    wait_period_min_ms_ = 1e9;
    wait_period_max_ms_ = 0.0;
    wait_ms_max_ = 0.0;
    present_ms_max_ = 0.0;
    comp_gov_tier_ = compositor_filter_ ? (compositor_quality_ ? 0 : 1) : 2;
    comp_gov_hot_windows_ = 0;
    comp_gov_cool_windows_ = 0;
    defer_vortex_shutdown_ = false;
    vortex_frame_counter_ = 0;
    gpu_decode_max_ms_ = 0.0;
    gpu_decode_sum_ms_ = 0.0;
    gpu_draw_max_ms_ = 0.0;
    gpu_draw_sum_ms_ = 0.0;
    gpu_stat_count_ = 0;
    decode_wall_sum_ms_ = 0.0;
    decode_wall_max_ms_ = 0.0;
    rx_span_sum_ms_ = 0.0;
    rx_span_max_ms_ = 0.0;
    rx_focus_sum_ms_ = 0.0;
    rx_focus_max_ms_ = 0.0;
    rx_pkt_gap_max_ms_ = 0.0;
    last_diag_log_ms_ = 0.0;
    last_trace_log_ms_ = 0.0;
    dec_q_sum_ms_ = 0.0;
    dec_q_max_ms_ = 0.0;
    stage_count_ = 0;
    pred_sum_ms_ = 0.0;
    pred_max_ms_ = 0.0;
    pred_count_ = 0;
    predecoded_focus_hits_ = 0;
    pending_focus_.valid = false;
    pending_focus_.frame_index = UINT32_MAX;
    pending_periph0_.valid = false;
    pending_periph0_.frame_index = UINT32_MAX;
    pending_periph0_.seq_order = 0;
    hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
    decode_frame_seq_order_ = 0;
    hybrid_periph_guard_.Reset();
    fec_repairs_reported_ = 0;
    evicted_incomplete_reported_ = 0;
    evict_focus_reported_ = 0;
    evict_periph_reported_ = 0;
    evict_expired_reported_ = 0;
    skipped_newer_reported_ = 0;
    skipped_gap_reported_ = 0;
    mailbox_overwritten_reported_ = 0;
    last_log_seq_ = 0;
    last_log_request_seq_ = 0;
    pending_log_seq_.store(0, std::memory_order_release);
    pending_log_next_chunk_.store(0, std::memory_order_relaxed);
    pending_log_chunk_count_.store(0, std::memory_order_relaxed);
    pending_log_next_send_ms_.store(0.0, std::memory_order_relaxed);
    last_log_activity_ms_.store(0.0, std::memory_order_relaxed);
    {
        std::lock_guard<std::mutex> lk(pending_log_mutex_);
        pending_log_text_.clear();
    }
    debug_log_.store(false, std::memory_order_relaxed);
    {
        std::lock_guard<std::mutex> lk(exit_mutex_);
        exit_error_.clear();
    }
    smoothed_rtt_ms_ = 45.0;
    jitter_ctrl_.Reset();
    ready_keep_depth_.store(1, std::memory_order_relaxed);
    frames_superseded_.store(0);
    evict_missing_focus_.store(0);
    evict_missing_periph_.store(0);
    evict_expired_.store(0);
    frames_skipped_newer_.store(0);
    frames_skipped_gap_.store(0);
    skip_frames_honored_.store(0);
    skip_frames_honored_reported_ = 0;
    consecutive_skip_frames_ = 0;
    control_replay_window_.Reset();
    {
        std::lock_guard<std::mutex> lock(remote_config_mutex_);
        has_pending_remote_sharpness_ = false;
        pending_remote_sharpness_ = {};
        has_pending_reproj_config_ = false;
        pending_reproj_config_ = {};
        has_pending_hand_tracking_mode_ = true;
        pending_hand_tracking_mode_ = HandTrackingMode::Off;
    }
    reproj_active_ = false;
    reproj_backend_ = ReprojectionBackend::Auto;
    reproj_repeat_streak_ = 0;
    reproj_prev_periph_slot_ = -1;
    reproj_logged_active_ = false;
    current_repeat_run_ = 0;
    max_repeat_run_ = 0;
    pose_rtt_sum_ms_ = 0.0;
    pose_rtt_max_ms_ = 0.0;
    pose_rtt_count_ = 0;
    last_ping_ms_ = 0.0;
    ping_seq_ = 0;
    ping_rtt_ms_.store(0.0, std::memory_order_relaxed);
    ping_min_rtt_ms_.store(0.0, std::memory_order_relaxed);
    device_profile_sent_ = false;
    battery_sent_count_ = 0;
    last_battery_send_ms_ = 0.0;
    last_sent_hmd_pct_ = 255;
    last_sent_hmd_chg_ = false;
    last_sent_left_pct_ = 255;
    last_sent_left_chg_ = false;
    last_sent_right_pct_ = 255;
    last_sent_right_chg_ = false;
    {
        std::lock_guard<std::mutex> hlk(haptic_mutex_);
        pending_haptics_[0] = {};
        pending_haptics_[1] = {};
    }
}

void ClientEngine::EngineMainLoop(const std::string& initial_host, int initial_port, bool auto_connect) {
    std::string error;
    if (!xr_.CreateInstanceAndSystem(application_vm_, application_activity_, error)) {
        lobby_.ExitLobby();
        SetError("XrInstance: " + error);
        return;
    }
    CLOG("XrInstance + system ok");
    if (!xr_.CreateVulkanDevice(error)) {
        lobby_.ExitLobby();
        SetError("XrVulkanDevice: " + error);
        xr_.Shutdown();
        return;
    }
    CLOG("XrVulkanDevice ok");
    if (!xr_.InitSession(error)) {
        lobby_.ExitLobby();
        SetError("XrSession: " + error);
        xr_.Shutdown();
        return;
    }
    CLOG("XrSession init ok");
    xr_session_ready_.store(true, std::memory_order_release);
    if (req_refresh_hz_ > 0) {
        xr_.RequestRefreshRate(float(req_refresh_hz_));
    }

    {
        std::string vortex_err;
        vortex_.SetQueueMutex(&presenter_.queue_mutex());
        xr_.SetQueueMutex(&presenter_.queue_mutex());
        if (!vortex_.Init(xr_.vk_physical(), xr_.vk_device(), xr_.queue_family(),
                          xr_.queue(), (VkFormat)xr_.swapchain_format(),
                          xr_.has_foveation_fdm(), vortex_err)) {
            CLOG("vortex: bridge renderer disabled (%s)", vortex_err.c_str());
        }
    }

    lobby_.ResetBackdropClock();
    bool first_auto = auto_connect;

    while (!stop_requested_.load()) {
        bool do_connect = false;
        std::string host = initial_host;
        int port = initial_port;
        if (first_auto) {
            first_auto = false;
            do_connect = true;
            connect_from_lobby_ = false;
        } else {
            LobbyPresenter::ConnectRequest req{};
            if (lobby_.TryConsumePendingConnect(req)) {
                do_connect = true;
                connect_from_lobby_ = true;
                host = req.host;
                port = req.port;
                req_height_ = req.height;
                req_refresh_hz_ = req.hz;
                floor_target_cm_ = req.floor_cm;
            }
        }

        if (do_connect) {
            // Hand control of hand-tracking mode over to the PC streamer's HNDP packet.
            xr_.SetHandTrackingMode(HandTrackingMode::Off);
            xr_.set_floor_target_cm(floor_target_cm_);
            bool xr_lost = false;
            bool codec_switch_reconnect = false;
            int codec_switch_retries_left = 0;
            constexpr int kMaxAutoReconnects = 2;
            constexpr int kCodecSwitchMaxRetries = 12;
            for (int attempt = 0; attempt <= kMaxAutoReconnects; ++attempt) {
                if (attempt > 0 || codec_switch_reconnect) {
                    if (!vortex_.is_ready()) {
                        std::string vortex_err;
                        if (vortex_.Init(xr_.vk_physical(), xr_.vk_device(), xr_.queue_family(),
                                         xr_.queue(), (VkFormat)xr_.swapchain_format(),
                                         xr_.has_foveation_fdm(), vortex_err)) {
                            vortex_yaw_inited_ = false;
                        }
                    }
                    if (codec_switch_reconnect) {
                        SetState("switching codec...");
                        const int delay_ms = (codec_switch_retries_left == kCodecSwitchMaxRetries) ? 120 : 200;
                        CLOG("codec switch: clean session reconnect starting (delay=%dms, retries_left=%d)",
                             delay_ms, codec_switch_retries_left);
                        codec_switch_reconnect = false;
                        std::this_thread::sleep_for(std::chrono::milliseconds(delay_ms));
                    } else {
                        char rmsg[96];
                        std::snprintf(rmsg, sizeof(rmsg), "reconnecting (%d/%d)...", attempt, kMaxAutoReconnects);
                        SetState(rmsg);
                        CLOG("stream interrupted; %s", rmsg);
                    }
                }
                bool was_streaming = false;
                const bool can_retry_after = (attempt < kMaxAutoReconnects) || (codec_switch_retries_left > 0);
                suppress_connect_failure_report_ = (codec_switch_retries_left > 0);
                RunConnectSession(host, port, !auto_connect, xr_lost, was_streaming,
                                  /*suppress_disconnect_report=*/can_retry_after);
                suppress_connect_failure_report_ = false;
                CleanupStreamSessionResources();
                xr_.EndFrame(false);
                if (was_streaming) {
                    codec_switch_retries_left = 0;
                }
                if (stop_requested_.load() || xr_lost || xr_.session_lost() ||
                    cancel_connect_requested_.load(std::memory_order_acquire)) {
                    break;
                }
                if (reconnect_requested_.exchange(false, std::memory_order_acq_rel)) {
                    // Host requested an intentional clean reconnect (e.g. codec switch):
                    // reset retry budget so unlimited codec switches never bounce to lobby,
                    // and tolerate transient USB TCP EOF while the host re-binds port 40221.
                    codec_switch_reconnect = true;
                    codec_switch_retries_left = kCodecSwitchMaxRetries;
                    attempt = -1;
                    continue;
                }
                if (!was_streaming && !clean_bye_received_.load() && codec_switch_retries_left > 0) {
                    --codec_switch_retries_left;
                    codec_switch_reconnect = true;
                    attempt = -1;
                    CLOG("codec switch: host handshake port not ready yet; retrying (%d left)",
                         codec_switch_retries_left);
                    continue;
                }
                // Only auto-reconnect when an active stream dropped unexpectedly; never reconnect
                // after an intentional BYE (e.g. user selected "Exit VR" in SteamVR) or if the
                // initial handshake itself timed out.
                if (!was_streaming || clean_bye_received_.load()) {
                    break;
                }
            }
            if (stop_requested_.load() || xr_lost || xr_.session_lost() || auto_connect) {
                break;
            }
            if (!vortex_.is_ready()) {
                std::string vortex_err;
                if (!vortex_.Init(xr_.vk_physical(), xr_.vk_device(), xr_.queue_family(),
                                  xr_.queue(), (VkFormat)xr_.swapchain_format(),
                                  xr_.has_foveation_fdm(), vortex_err)) {
                    CLOG("vortex: bridge renderer re-init failed (%s)", vortex_err.c_str());
                    SetError("vortex re-init failed: " + vortex_err);
                    break;
                }
                CLOG("vortex: re-initialized for in-VR lobby return");
            }
            vortex_yaw_inited_ = false;
            // Return cleanly inside VR back to the setup panel with the disconnect reason visible.
            lobby_.EnterLobby();
            SetState("lobby");
            continue;
        }

        // Enable optical bare-hand tracking locally in the VR lobby so users can point & pinch
        // to connect without picking up controllers.
        if (xr_.hand_tracking_mode() == HandTrackingMode::Off) {
            xr_.SetHandTrackingMode(HandTrackingMode::HandsAndControllers);
        }

        const bool speed_test_mode = speed_test_.ui_active();
        const double speed_test_start = speed_test_.vortex_start_ms();
        auto render_vortex = [this](float white_fade, bool lobby_backdrop,
                                    const VortexRenderer::OverlayQuad* e0, uint32_t c0,
                                    const VortexRenderer::OverlayQuad* e1, uint32_t c1,
                                    double custom_start, float custom_intensity,
                                    const LobbyPresenter::QuadLayerInfo* quad_layer) {
            return RenderVortexFrame(white_fade, lobby_backdrop, e0, c0, e1, c1,
                                     custom_start, custom_intensity, quad_layer);
        };
        xr_.UpdateAdaptivePerformance(false, 0.0, 0.0, false, static_cast<uint64_t>(NowMs()));
        if (!lobby_.RenderFrame(xr_, vortex_.is_ready(), speed_test_mode, speed_test_start, render_vortex)) {
            if (xr_.session_lost()) break;
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
    }

    StopSpeedTest(true);
    lobby_.ExitLobby();
    xr_session_ready_.store(false, std::memory_order_release);
    vortex_.Shutdown();
    xr_.Shutdown();
    audio_.Stop();
    if (!stop_requested_.load() && GetStats().state != "error") {
        SetState("idle");
    }
}

bool ClientEngine::SendSessionDatagram(const uint8_t* data, size_t len) {
    if (use_usb_tcp_) {
        return usb_ctrl_tcp_.IsOpen()
            ? usb_ctrl_tcp_.SendDatagram(data, len)
            : usb_tcp_.SendDatagram(data, len);
    }
    if (sock_ < 0) return false;
    return sendto(sock_, data, len, 0, (const sockaddr*)&peer_, sizeof(peer_)) >= 0;
}

bool ClientEngine::OpenSessionSocket(const std::string& host_ip, int port) {
    (void)sodium_init();
    if (crypto_aead_aes256gcm_is_available() == 0) {
        CLOG("crypto: FATAL — libsodium aes256gcm_hw=0; cannot decrypt video stream. Aborting connect.");
        ReportSessionFailure(FormatNoVideoTimeoutError(false, 0, 0, 0));
        return false;
    }
    {
        std::lock_guard<std::mutex> lk(partial_wake_mu_);
        if (partial_wake_fd_ < 0) {
            partial_wake_fd_ = eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC);
        }
    }
    is_wired_ethernet_ = false;
    eth_tcp_timed_out_ = false;
    if (host_ip == "127.0.0.1") {
        use_usb_tcp_ = true;
        if (!usb_tcp_.Connect(host_ip.c_str(), static_cast<uint16_t>(port), 1500)) {
            use_usb_tcp_ = false;
            ReportSessionFailure("USB connect failed (check USB 3 cable, USB debugging & PC Streamer)");
            return false;
        }
        if (usb_ctrl_tcp_.Connect(host_ip.c_str(), static_cast<uint16_t>(port + 1), 300)) {
            CLOG("transport: USB control channel connected to 127.0.0.1:%d", port + 1);
        }
        CLOG("transport: connected over Direct USB 3 framed TCP to 127.0.0.1:%d", port);
    } else {
        use_usb_tcp_ = false;
        std::string route_iface;
        bool has_route = false;
        const bool route_eth = ProbeRouteIsEthernet(host_ip, port, route_iface, has_route);
        const bool hint_eth = ethernet_hint_.load(std::memory_order_relaxed);
        // Trust the kernel egress interface when resolved; only consult the Kotlin hint when
        // a valid IP route exists (has_route) yet getifaddrs could not name the interface.
        // Never fall back to a stale hint_eth while the Ethernet cable is unplugged (has_route=0).
        const bool wired_eth = route_eth || (has_route && route_iface.empty() && hint_eth);
        is_wired_ethernet_ = wired_eth;
        if (wired_eth) {
            const double tcp_t0 = NowMs();
            if (usb_tcp_.Connect(host_ip.c_str(), static_cast<uint16_t>(port), 400)) {
                use_usb_tcp_ = true;
                if (usb_ctrl_tcp_.Connect(host_ip.c_str(), static_cast<uint16_t>(port + 1), 200)) {
                    CLOG("transport: Ethernet control channel connected to %s:%d", host_ip.c_str(), port + 1);
                }
                CLOG("transport: connected over Ethernet framed TCP to %s:%d (iface=%s, hint=%d)",
                     host_ip.c_str(), port, route_iface.empty() ? "unknown" : route_iface.c_str(), (int)hint_eth);
            } else {
                eth_tcp_timed_out_ = (NowMs() - tcp_t0) >= 200.0;
                CLOG("transport: Ethernet framed TCP %s:%d unavailable (iface=%s, hint=%d, timed_out=%d); falling back to Wired UDP",
                     host_ip.c_str(), port, route_iface.empty() ? "unknown" : route_iface.c_str(),
                     (int)hint_eth, (int)eth_tcp_timed_out_);
            }
        }
    }
    if (!use_usb_tcp_) {
        // --- handshake socket (also receives video) ---
        sock_ = socket(AF_INET, SOCK_DGRAM, 0);
        if (sock_ < 0) { ReportSessionFailure("socket() failed"); return false; }
        int rcvbuf = 32 << 20;
        setsockopt(sock_, SOL_SOCKET, SO_RCVBUF, &rcvbuf, sizeof(rcvbuf));
#ifdef IP_MTU_DISCOVER
        int pmtu = IP_PMTUDISC_DO;
        setsockopt(sock_, IPPROTO_IP, IP_MTU_DISCOVER, &pmtu, sizeof(pmtu));
#endif
#ifdef SO_TIMESTAMPNS
        int ts_on = 1;
        setsockopt(sock_, SOL_SOCKET, SO_TIMESTAMPNS, &ts_on, sizeof(ts_on));
#endif
        int ip_tos = 0xB8;
        setsockopt(sock_, IPPROTO_IP, IP_TOS, &ip_tos, sizeof(ip_tos));
        int so_prio = 6;
        setsockopt(sock_, SOL_SOCKET, SO_PRIORITY, &so_prio, sizeof(so_prio));
        int sndbuf = 1 << 20;
        setsockopt(sock_, SOL_SOCKET, SO_SNDBUF, &sndbuf, sizeof(sndbuf));

        sockaddr_in local{};
        local.sin_family = AF_INET;
        local.sin_addr.s_addr = INADDR_ANY;
        local.sin_port = 0;
        if (bind(sock_, (sockaddr*)&local, sizeof(local)) < 0) {
            ReportSessionFailure("bind() failed"); return false;
        }
        if (is_wired_ethernet_) {
            CLOG("transport: using Wired UDP fallback to %s:%d", host_ip.c_str(), port);
        }
    }

    vortex_start_ms_ = NowMs();
    vortex_yaw_inited_ = false;
    vortex_yaw_inv_[0] = vortex_yaw_inv_[1] = vortex_yaw_inv_[2] = 0.0f;
    vortex_yaw_inv_[3] = 1.0f;
    vortex_audio_.Reset();
    transition_phase_ = TransitionPhase::Connecting;
    transition_phase_start_ms_ = vortex_start_ms_;
    last_vortex_audio_ms_ = 0.0;
    vortex_sfx_active_.store(!turn_off_animation_.load(std::memory_order_relaxed), std::memory_order_release);
    status_transport_kind_.store(use_usb_tcp_ ? 2 : (is_wired_ethernet_ ? 3 : 1), std::memory_order_relaxed);
    SetState("connecting");
    PumpVortexAudio();
    return true;
}

bool ClientEngine::ProbeAndHandshake(const std::string& host_ip, int port, bool& out_xr_lost) {
    auto capture_optics = [&]() -> HandshakeOptics {
        HandshakeOptics opt{};
        if (!xr_.have_pose || std::fabs(xr_.eye_fov[0].angleRight) <= 0.01f) return opt;
        opt.fov0[0] = xr_.eye_fov[0].angleLeft;
        opt.fov0[1] = xr_.eye_fov[0].angleRight;
        opt.fov0[2] = xr_.eye_fov[0].angleUp;
        opt.fov0[3] = xr_.eye_fov[0].angleDown;
        opt.fov1[0] = xr_.eye_fov[1].angleLeft;
        opt.fov1[1] = xr_.eye_fov[1].angleRight;
        opt.fov1[2] = xr_.eye_fov[1].angleUp;
        opt.fov1[3] = xr_.eye_fov[1].angleDown;
        auto norm_q = [](const XrQuaternionf& q) -> XrQuaternionf {
            const float n = std::sqrt(q.w * q.w + q.x * q.x + q.y * q.y + q.z * q.z);
            return (n > 1e-6f) ? XrQuaternionf{q.x / n, q.y / n, q.z / n, q.w / n}
                               : XrQuaternionf{0.0f, 0.0f, 0.0f, 1.0f};
        };
        const XrQuaternionf head = norm_q(xr_.head_pose.orientation);
        const XrQuaternionf head_inv{-head.x, -head.y, -head.z, head.w};
        for (int e = 0; e < 2; ++e) {
            const XrQuaternionf eye_q = norm_q(xr_.eye_view(e).orientation);
            const XrQuaternionf rel = norm_q({
                head_inv.w * eye_q.x + head_inv.x * eye_q.w + head_inv.y * eye_q.z - head_inv.z * eye_q.y,
                head_inv.w * eye_q.y - head_inv.x * eye_q.z + head_inv.y * eye_q.w + head_inv.z * eye_q.x,
                head_inv.w * eye_q.z + head_inv.x * eye_q.y - head_inv.y * eye_q.x + head_inv.z * eye_q.w,
                head_inv.w * eye_q.w - head_inv.x * eye_q.x - head_inv.y * eye_q.y - head_inv.z * eye_q.z,
            });
            float* dst = (e == 0) ? opt.rel_rot0 : opt.rel_rot1;
            dst[0] = rel.w; dst[1] = rel.x; dst[2] = rel.y; dst[3] = rel.z;
        }
        if (xr_.eyes_positioned) {
            const XrVector3f p0 = xr_.eye_position[0];
            const XrVector3f p1 = xr_.eye_position[1];
            const float dx = p1.x - p0.x, dy = p1.y - p0.y, dz = p1.z - p0.z;
            const float sep = std::sqrt(dx * dx + dy * dy + dz * dz);
            if (sep >= 0.005f && sep <= 0.2f) opt.ipd_meters = sep;
        }
        const float raw_hz = xr_.refresh_hz();
        const float fallback_hz = (req_refresh_hz_ >= 60 && req_refresh_hz_ <= 240)
            ? float(req_refresh_hz_)
            : 72.0f;
        if (std::isfinite(raw_hz) && raw_hz >= 50.0f && raw_hz <= 240.0f) {
            opt.refresh_hz = raw_hz;
        } else {
            const float raw_period_hz = xr_.predicted_display_period > 0
                ? (1e9f / float(xr_.predicted_display_period))
                : 0.0f;
            static bool logged_bad_hz = false;
            if (!logged_bad_hz && raw_period_hz > 0.0f) {
                logged_bad_hz = true;
                CLOG("hello optics: runtime reported invalid refresh rate %.2f Hz; clamping to %.1f Hz",
                     raw_period_hz, fallback_hz);
            }
            opt.refresh_hz = fallback_hz;
        }
        opt.valid = true;
        return opt;
    };

    // Briefly pump OpenXR frames so session transitions to FOCUSED, applies any requested
    // refresh rate, and populates eye_fov + eye_views before the initial ClientHello.
    HandshakeOptics optics{};
    bool pairing_pending = false;
    uint32_t vortex_ok = 0, vortex_no_render = 0, vortex_fail = 0, vortex_not_ready = 0;
    auto pump_vortex_step = [&](bool sleep_if_not_ready) -> bool {
        PumpVortexAudio();
        if (pairing_pending) {
            // Awaiting PC pairing approval: render the status panel with live laser pointers so the
            // in-VR CANCEL button is clickable. RenderFrame keeps `in_lobby` false (handshake in flight).
            auto render_pairing = [this](float white_fade, bool lobby_backdrop,
                                         const VortexRenderer::OverlayQuad* e0, uint32_t c0,
                                         const VortexRenderer::OverlayQuad* e1, uint32_t c1,
                                         double custom_start, float custom_intensity,
                                         const LobbyPresenter::QuadLayerInfo* quad_layer) {
                return RenderVortexFrame(white_fade, lobby_backdrop, e0, c0, e1, c1,
                                         custom_start, custom_intensity, quad_layer);
            };
            if (lobby_.RenderFrame(xr_, vortex_.is_ready(), /*speed_test_mode=*/false, 0.0,
                                   render_pairing, /*pairing_mode=*/true)) {
                vortex_ok++;
                return true;
            }
            vortex_not_ready++;
            if (sleep_if_not_ready) {
                std::this_thread::sleep_for(std::chrono::milliseconds(10));
            }
            return false;
        }
        bool should_render = false;
        if (xr_.WaitForFrame(should_render)) {
            if (!should_render) {
                vortex_no_render++;
                xr_.EndFrame(false);
            } else if (!vortex_.is_ready()) {
                vortex_fail++;
                xr_.EndFrame(false);
            } else {
                bool ok = RenderVortexFrame();
                if (!ok) {
                    vortex_fail++;
                    xr_.EndFrame(false);
                } else {
                    vortex_ok++;
                }
            }
            return true;
        }
        vortex_not_ready++;
        if (sleep_if_not_ready) {
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        }
        return false;
    };

    const double probe_deadline = NowMs() + 1800.0;
    double first_pose_ms = 0.0;
    while (NowMs() < probe_deadline && !stop_requested_.load()) {
        if (pump_vortex_step(true)) {
            optics = capture_optics();
            if (optics.valid) {
                if (first_pose_ms <= 0.0) first_pose_ms = NowMs();
                const bool hz_ready = req_refresh_hz_ <= 0 ||
                    (xr_.refresh_hz() > 1.0f && std::fabs(xr_.refresh_hz() - float(req_refresh_hz_)) < 2.0f);
                // Give Horizon OS / OpenXR up to 600 ms to settle a panel clock switch (e.g. 90 -> 120 Hz)
                // before capturing ClientHello optics; Auto mode (req_refresh_hz_ <= 0) exits immediately.
                if (xr_.eyes_positioned && (hz_ready || NowMs() - first_pose_ms >= 600.0)) break;
                if (NowMs() - first_pose_ms >= 700.0) break;
            }
        }
    }
    if (stop_requested_.load()) { out_xr_lost = xr_.session_lost(); return false; }
    if (cancel_connect_requested_.load(std::memory_order_acquire)) {
        CLOG("handshake: connect cancelled by user");
        return false;
    }
    CLOG("hello optics: valid=%d ipd=%.4f hz=%.1f fovL=(%.3f,%.3f,%.3f,%.3f) rotL=(%.4f,%.4f,%.4f,%.4f)",
         (int)optics.valid, optics.ipd_meters, optics.refresh_hz,
         optics.fov0[0], optics.fov0[1], optics.fov0[2], optics.fov0[3],
         optics.rel_rot0[0], optics.rel_rot0[1], optics.rel_rot0[2], optics.rel_rot0[3]);
    {
        float stage_y = 0.0f;
        const bool have_stage_y = xr_.ProbeStageHeightMeters(stage_y);
        const float raw_y = xr_.have_pose ? xr_.head_pose.position.y : 0.0f;
        const float floor_off = xr_.floor_height_offset();
        CLOG("floor: stream start space=%s target_cm=%d raw_y=%.3f offset=%+.3f eff_y=%.3f stage_y=%s%.3f space_gen=%llu",
             xr_.reference_space_name(), xr_.floor_target_cm(),
             raw_y, floor_off, raw_y + floor_off,
             have_stage_y ? "" : "n/a:", stage_y,
             (unsigned long long)xr_.space_generation());
    }

    sockaddr_in host{};
    host.sin_family = AF_INET;
    host.sin_port = htons((uint16_t)port);
    inet_pton(AF_INET, host_ip.c_str(), &host.sin_addr);
    peer_ = host;

    auto family_to_wire = [](const std::string& fam) -> uint8_t {
        using CF = PyrolinkVR::Protocol::ControllerFamily;
        if (fam == "Quest1") return uint8_t(CF::Quest1);
        if (fam == "Quest2") return uint8_t(CF::Quest2);
        if (fam == "Quest3") return uint8_t(CF::Quest3);
        if (fam == "Quest3S") return uint8_t(CF::Quest3S);
        if (fam == "QuestPro") return uint8_t(CF::QuestPro);
        if (fam == "PlayForDreamMR") return uint8_t(CF::PlayForDreamMR);
        if (fam == "PicoNeo3") return uint8_t(CF::Pico3);
        if (fam == "Pico4") return uint8_t(CF::Pico4);
        if (fam == "Pico4Ultra") return uint8_t(CF::Pico4Ultra);
        if (fam == "ViveFocus") return uint8_t(CF::ViveFocus);
        if (fam == "SteamFrame") return uint8_t(CF::SteamFrame);
        return uint8_t(CF::Generic);
    };

    auto build_device_profile = [&]() -> HandshakeDeviceProfile {
        xr_.RefreshActiveInteractionProfile();
        const auto& tr = xr_.device_traits();
        HandshakeDeviceProfile p{};
        p.family = family_to_wire(tr.controller_family);
        p.prefer_stage_space = tr.prefer_stage_space;
        p.is_wired_ethernet = is_wired_ethernet_;
#ifdef __ANDROID__
        p.supports_hybrid_hevc = true;
#elif defined(__linux__)
        p.supports_hybrid_hevc = xr_.supports_dmabuf_ycbcr() && V4l2HevcDecoderBackend::IsHardwareAvailable();
#else
        p.supports_hybrid_hevc = false;
#endif
        auto copy_str = [](char* dst, size_t n, const std::string& src) {
            std::memset(dst, 0, n);
            if (!src.empty() && n > 1) {
                const size_t k = std::min(n - 1, src.size());
                std::memcpy(dst, src.data(), k);
            }
        };
        copy_str(p.manufacturer, sizeof(p.manufacturer), tr.manufacturer);
        copy_str(p.model, sizeof(p.model), tr.model);
        copy_str(p.device, sizeof(p.device), tr.device);
        copy_str(p.runtime_name, sizeof(p.runtime_name), tr.runtime_name);
        copy_str(p.interaction_profile, sizeof(p.interaction_profile), tr.active_interaction_profile);
        return p;
    };

    own_keys_ = GenerateKeyPair();
    // Pad the first 3 ClientHello attempts to 1472 B UDP payload (1500 B Ethernet MTU) so the host
    // can auto-enable 1436 B video payloads on standard LANs, falling back to unpadded hello if a
    // tunnel/VPN drops 1500 B packets.
    constexpr size_t kMtuProbeUdpPayload = 1472;
    constexpr size_t kRawHelloBufSize = kHandshakeSize + kHandshakeOpticsExtra + kHandshakeDeviceExtra;
    uint8_t hello[kMtuProbeUdpPayload]{};
    size_t hello_len = kHandshakeSize;
    HandshakeDeviceProfile dev_profile = build_device_profile();
    auto rebuild_hello = [&]() {
        std::memset(hello, 0, sizeof(hello));
        dev_profile = build_device_profile();
        uint32_t panel_h = xr_.device_traits().swapchain_floor_h;
        if (panel_h == 0) panel_h = xr_.device_traits().native_panel_eye_width;
        if (panel_h == 0 && xr_.eye_count() > 0) panel_h = xr_.eye_height(0);
        const int auto_h = ComputeAutoResolutionHeight(xr_.device_traits().native_panel_eye_width, panel_h);
        if (auto_h > 0) auto_res_height_.store(auto_h, std::memory_order_relaxed);
        const int effective_req_height = (req_height_ > 0) ? req_height_ : auto_h;
        if (optics.valid) {
            WriteHandshakeWithOpticsAndDevice(
                hello, own_keys_.public_key.data(), req_refresh_hz_, effective_req_height, optics, dev_profile);
            hello_len = kRawHelloBufSize;
        } else {
            WriteHandshakeWithDevice(
                hello, own_keys_.public_key.data(), req_refresh_hz_, effective_req_height, dev_profile);
            hello_len = kHandshakeSize + kHandshakeDeviceExtra;
        }
        if (has_identity_keypair_ && hello_len + kHandshakeIdn1Extra <= sizeof(hello)) {
            std::vector<uint8_t> idn1;
            idn1.reserve(kHandshakeIdn1Extra);
            AppendIdn1Trailer(idn1, own_keys_.public_key.data(), identity_ed25519_pk_, identity_ed25519_sk_);
            std::memcpy(hello + hello_len, idn1.data(), idn1.size());
            hello_len += idn1.size();
        }
        const uint32_t max_rect_w = xr_.focus_max_width();
        const uint32_t max_rect_h = xr_.focus_max_height();
        if (max_rect_w > 0 && max_rect_h > 0 && hello_len + kHandshakeMaxRectExtra <= sizeof(hello)) {
            const uint32_t magic = kClientMaxRectMagic;
            std::memcpy(hello + hello_len + 0, &magic, 4);
            std::memcpy(hello + hello_len + 4, &max_rect_w, 4);
            std::memcpy(hello + hello_len + 8, &max_rect_h, 4);
            hello_len += kHandshakeMaxRectExtra;
        }
    };
    rebuild_hello();
    CLOG("hello device: family=%s mf=%s model=%s dev=%s rt=%s interaction=%s",
         xr_.device_traits().controller_family.c_str(),
         dev_profile.manufacturer, dev_profile.model, dev_profile.device,
         dev_profile.runtime_name, dev_profile.interaction_profile);

    uint8_t peer_public[kKeySize];
    bool got_reply = false;
    double deadline = NowMs() + 60000.0;
    double last_send_ms = 0.0;
    double last_eth_tcp_probe_ms = is_wired_ethernet_ ? NowMs() : 0.0;
    int hello_attempts = 0;
    bool tcp_closed = false;
    bool mtu_probe_ok = false;
    bool mtu_probe_emsgsize = false;
    size_t last_sent_hello_len = 0;
    while (NowMs() < deadline && !got_reply && !tcp_closed &&
           !stop_requested_.load() && !cancel_connect_requested_.load(std::memory_order_acquire)) {
        PumpVortexAudio();
        const double now = NowMs();
        if (now - last_send_ms >= 250.0) {
            // Re-probe Ethernet egress during handshake retries so a USB-C Ethernet adapter that
            // finishes link-up / DHCP after OpenSessionSocket() upgrades cleanly to Framed TCP
            // (or Wired UDP if TCP is firewalled) before any Wi-Fi UDP ClientHello reaches the PC.
            if (!use_usb_tcp_ && !pairing_pending && host_ip != "127.0.0.1") {
                std::string route_iface;
                bool has_route = false;
                const bool route_eth = ProbeRouteIsEthernet(host_ip, port, route_iface, has_route);
                const bool hint_eth = ethernet_hint_.load(std::memory_order_relaxed);
                const bool wired_eth = route_eth || (has_route && route_iface.empty() && hint_eth);
                if (wired_eth != is_wired_ethernet_) {
                    is_wired_ethernet_ = wired_eth;
                    rebuild_hello();
                    if (wired_eth) {
                        eth_tcp_timed_out_ = false;
                        last_eth_tcp_probe_ms = 0.0;
                        CLOG("transport: Ethernet route active during handshake (iface=%s, hint=%d)",
                             route_iface.empty() ? "unknown" : route_iface.c_str(), (int)hint_eth);
                    }
                }
                if (is_wired_ethernet_ && !eth_tcp_timed_out_ &&
                    (last_eth_tcp_probe_ms == 0.0 || (now - last_eth_tcp_probe_ms) >= 1500.0)) {
                    const double tcp_t0 = NowMs();
                    last_eth_tcp_probe_ms = tcp_t0;
                    if (usb_tcp_.Connect(host_ip.c_str(), static_cast<uint16_t>(port), 300)) {
                        use_usb_tcp_ = true;
                        if (usb_ctrl_tcp_.Connect(host_ip.c_str(), static_cast<uint16_t>(port + 1), 150)) {
                            CLOG("transport: Ethernet control channel connected to %s:%d", host_ip.c_str(), port + 1);
                        }
                        if (sock_ >= 0) {
                            close(sock_);
                            sock_ = -1;
                        }
                        CLOG("transport: upgraded handshake to Ethernet framed TCP to %s:%d (iface=%s, hint=%d)",
                             host_ip.c_str(), port, route_iface.empty() ? "unknown" : route_iface.c_str(), (int)hint_eth);
                    } else if ((NowMs() - tcp_t0) >= 200.0) {
                        eth_tcp_timed_out_ = true;
                        CLOG("transport: Ethernet framed TCP %s:%d timed out during handshake (iface=%s); staying on Wired UDP",
                             host_ip.c_str(), port, route_iface.empty() ? "unknown" : route_iface.c_str());
                    }
                }
            }
            if (use_usb_tcp_) {
                if (!usb_tcp_.SendDatagram(hello, hello_len)) {
                    tcp_closed = true;
                    break;
                }
            } else {
                // Tiered MTU probe: once a 1472 B probe has received any reply (e.g. PairingPending),
                // keep sending 1472 B on every retry so post-pairing approval always negotiates the
                // full 1472 B MTU instead of landing on an unpadded alternating attempt.
                static constexpr size_t kProbeSizes[4] = { kMtuProbeUdpPayload, kMtuProbeUdpPayload, 1436, 1436 };
                size_t send_len;
                if (mtu_probe_emsgsize) {
                    send_len = hello_len;
                } else if (mtu_probe_ok) {
                    send_len = kMtuProbeUdpPayload;
                } else {
                    send_len = (hello_attempts < 4)
                        ? kProbeSizes[hello_attempts]
                        : ((hello_attempts % 2 == 0) ? kMtuProbeUdpPayload : hello_len);
                }
                const ssize_t sr = sendto(sock_, hello, send_len, 0, (sockaddr*)&host, sizeof(host));
                if (sr < 0 && errno == EMSGSIZE && send_len > hello_len) {
                    mtu_probe_emsgsize = true;
                    send_len = hello_len;
                    sendto(sock_, hello, send_len, 0, (sockaddr*)&host, sizeof(host));
                }
                last_sent_hello_len = send_len;
            }
            hello_attempts++;
            last_send_ms = now;
        }
        // Keep pumping OpenXR frames non-blockingly while waiting (e.g. while PC restarts SteamVR)
        // so the headset display stays responsive and we can upgrade optics if they just arrived.
        if (pump_vortex_step(true)) {
            if (!optics.valid || (!xr_.eyes_positioned && optics.ipd_meters <= 0.0f)) {
                const HandshakeOptics updated = capture_optics();
                if (updated.valid && (!optics.valid || updated.ipd_meters > 0.0f)) {
                    optics = updated;
                    rebuild_hello();
                }
            }
        }
        uint8_t buf[256];
        for (;;) {
            ssize_t n = 0;
            if (use_usb_tcp_) {
                const int r = usb_tcp_.RecvDatagram(buf, sizeof(buf), 0);
                if (r < 0) { tcp_closed = true; break; }
                if (r == 0) break;
                n = r;
            } else {
                sockaddr_in from{};
                socklen_t fromlen = sizeof(from);
                n = recvfrom(sock_, buf, sizeof(buf), MSG_DONTWAIT, (sockaddr*)&from, &fromlen);
                if (n <= 0) break;
            }
            uint8_t role;
            int w, h;
            uint8_t layout = kLayoutMono;
            uint8_t fx = 35, fy = 35, pp = 30, fm = 100;
            bool c444 = false;
            uint8_t extra_flags = 0;
            std::string streamer_ver_raw;
            uint8_t host_codec_raw = 0;
            if (ReadHandshake(buf, (size_t)n, role, peer_public, w, h, layout,
                              &fx, &fy, &pp, &fm, &c444, &extra_flags, &streamer_ver_raw, &host_codec_raw)) {
                if (role == kRolePairingPending) {
                    if (last_sent_hello_len >= kMtuProbeUdpPayload) {
                        mtu_probe_ok = true;
                    }
                    if (!pairing_pending) {
                        pairing_pending = true;
                        lobby_.RequestRecenter();
                        SetState("awaiting pairing approval on PC");
                        CLOG("handshake: PC is waiting for pairing approval");
                    }
                    // Give the user plenty of time to accept the pairing prompt on the PC screen.
                    deadline = std::max(deadline, NowMs() + 60000.0);
                    continue;
                }
                if (role == kRoleHostReply) {
                    pairing_pending = false;
                    SetState("connecting");
                    canvas_width_ = w;
                    canvas_height_ = h;
                    layout_ = layout;
                    focus_x_pct_ = fx;
                    focus_y_pct_ = fy;
                    periph_pct_ = pp;
                    focus_mult_pct_ = fm;
                    const VideoCodecId negotiated_codec = (host_codec_raw <= static_cast<uint8_t>(VideoCodecId::HybridHevcPyroWave))
                        ? static_cast<VideoCodecId>(host_codec_raw)
                        : VideoCodecId::PyroWave;
                    const bool negotiated_inter = IsInterFrameCodec(negotiated_codec);
                    const bool negotiated_hybrid = IsHybridCodec(negotiated_codec);
                    active_codec_id_ = negotiated_codec;
                    active_codec_is_inter_frame_.store(negotiated_inter, std::memory_order_relaxed);
                    active_codec_is_hybrid_.store(negotiated_hybrid, std::memory_order_relaxed);
                    chroma444_ = negotiated_inter ? false : c444;
                    const bool host_ycocg = (extra_flags & kHostFlagYCoCg) != 0;
                    use_ycocg_ = (negotiated_inter || negotiated_hybrid) ? false : host_ycocg;
                    use_focus_ycocg_ = negotiated_inter ? false : host_ycocg;
                    use_logquant_compact1_ = negotiated_inter ? false : ((extra_flags & kHostFlagLogQuantCompact1) != 0);
                    // Bit 4 (0x10) marks extended sharpness bits present; legacy hosts default to compositor filter on.
                    if ((extra_flags & 0x10u) != 0) {
                        compositor_filter_ = (extra_flags & 0x04u) != 0;
                        client_luma_sharpen_ = (extra_flags & 0x08u) != 0;
                    } else {
                        compositor_filter_ = true;
                        client_luma_sharpen_ = true;
                    }
                    // Bit 6 (0x40) marks jitter-buffer mode bit present (bit 5 = 0x20: smooth); legacy hosts default to smooth.
                    // Over lossless Direct USB TCP or wired Ethernet (TCP / Wired UDP), force zero jitter buffer.
                    smooth_jitter_buffer_ = (use_usb_tcp_ || is_wired_ethernet_)
                        ? false
                        : ((extra_flags & 0x40u) != 0 ? ((extra_flags & 0x20u) != 0) : true);
                    low_latency_mode_.store(!smooth_jitter_buffer_, std::memory_order_relaxed);
                    jitter_ctrl_.SetSmoothMode(smooth_jitter_buffer_);
                    jitter_ctrl_.SetWarmupFrames(std::max<uint64_t>(32, uint64_t(2.5 * std::max(60.0f, xr_.refresh_hz()))));
                    if (use_usb_tcp_) {
                        peer_ = host;
                        video_peer_known_.store(true);
                    }
                    last_sharp_seq_ = 0;
                    {
#ifdef PYROLINKVR_VERSION
                        const std::string client_ver = NormalizeVersionString(PYROLINKVR_VERSION);
#else
                        const std::string client_ver = NormalizeVersionString(
                            PYROLINKVR_STR(PYROLINKVR_VER_MAJOR) "." PYROLINKVR_STR(PYROLINKVR_VER_MINOR));
#endif
                        const std::string streamer_ver = NormalizeVersionString(streamer_ver_raw);
                        std::string warn_msg;
                        if (!client_ver.empty() && !streamer_ver.empty() && client_ver != streamer_ver) {
                            warn_msg = "Version mismatch: Client " + client_ver +
                                       " vs Streamer " + streamer_ver +
                                       " - Aligning versions is recommended";
                            CLOG("WARNING: %s (continuing session)", warn_msg.c_str());
                        }
                        std::lock_guard<std::mutex> vlk(version_warn_mu_);
                        version_mismatch_warning_ = std::move(warn_msg);
                    }
                    got_reply = true;
                    break;
                }
            }
        }
    }
    if (stop_requested_.load()) { out_xr_lost = xr_.session_lost(); return false; }
    if (cancel_connect_requested_.load(std::memory_order_acquire)) {
        CLOG("handshake: connect cancelled by user");
        return false;
    }
    if (!got_reply) {
        ReportSessionFailure("no handshake reply from " + host_ip + " (firewall? streamer running --host?)");
        return false;
    }
    // The codec requires even extents for 4:2:0.
    canvas_width_ &= ~1;
    canvas_height_ &= ~1;
    CLOG("handshake ok, canvas %dx%d, layout %s, codec=%u", canvas_width_, canvas_height_,
         layout_ == kLayoutFoveated ? "foveated streaming stereo"
         : (layout_ == kLayoutSideBySide ? "side-by-side stereo" : "mono (both eyes same image)"),
         (unsigned)active_codec_id_);

    if (!DeriveKeys(own_keys_.private_key.data(), peer_public, own_keys_.public_key.data(),
                    kSessionId, /*role_is_client=*/true, keys_)) {
        ReportSessionFailure("key derivation failed"); return false;
    }
    // Zero the private key as soon as the session keys exist.
    sodium_memzero(own_keys_.private_key.data(), own_keys_.private_key.size());
    CLOG("vortex: handshake frames ok=%u no_render=%u fail=%u not_ready=%u",
         vortex_ok, vortex_no_render, vortex_fail, vortex_not_ready);
    return true;
}

bool ClientEngine::InitStreamingPipeline() {
    auto pump_once = [&]() {
        PumpVortexAudio();
        bool should_render = false;
        if (xr_.WaitForFrame(should_render)) {
            if (!should_render || !vortex_.is_ready() || !RenderVortexFrame()) {
                xr_.EndFrame(false);
            }
        }
    };

    pump_once();
    ComputeInitialFoveatedExtents();

    const bool fragment = false;
    const Presenter::Layout pres_layout =
        layout_ == kLayoutFoveated ? Presenter::Layout::Foveated
        : (layout_ == kLayoutSideBySide ? Presenter::Layout::SideBySide : Presenter::Layout::Mono);
    presenter_.set_layout(pres_layout);
    presenter_.set_chroma444(chroma444_);
    focus_cdf97_.store(false, std::memory_order_relaxed);
    presenter_.set_focus_cdf97(false);
    presenter_.set_color_spaces(use_ycocg_, use_focus_ycocg_);
    const float init_hz = xr_.refresh_hz();
    last_presenter_hz_ = (init_hz >= 50.0f && init_hz <= 240.0f) ? init_hz : 0.0f;
    presenter_.set_frame_period_ms(1000.0f / std::max(30.0f, init_hz));
    presenter_.SetLumaSharpen(client_luma_sharpen_);
    compositor_quality_ = true;
    comp_gov_tier_ = compositor_filter_ ? 0 : 2;
    comp_gov_hot_windows_ = 0;
    comp_gov_cool_windows_ = 0;
    xr_.SetCompositionLayerFilter(compositor_filter_, /*quality=*/true);
    CLOG("sharpness: compositor_filter=%s client_luma_sharpen=%s color=%s bitstream=%s",
         compositor_filter_ ? "on" : "off",
         client_luma_sharpen_ ? "on" : "off",
         (use_ycocg_ == use_focus_ycocg_) ? (use_ycocg_ ? "YCoCg" : "BT.709") : "BT.709+FocusYCoCg",
         use_logquant_compact1_ ? "LogQuant+Compact1" : "standard");
    presenter_.set_foveation_fdm(xr_.has_foveation_fdm());
    presenter_.set_direct_fdm(xr_.has_nonsub_fdm());
    presenter_.set_optical_flow_enabled(xr_.IsSpaceWarpSupported() || xr_.device_traits().controller_family != "SteamFrame");
    const bool init_hybrid = (layout_ == kLayoutFoveated && active_codec_id_ == VideoCodecId::HybridHevcPyroWave);
    presenter_.set_initial_hybrid_periph(init_hybrid);
    if (layout_ == kLayoutFoveated) {
        if (init_hybrid) {
            // Mirror PC FoveatedGeometry.ComputeHybridPeriphStereoExtent so View 0 is created at
            // the exact packed-stereo HEVC extent upfront (zero Frame-1 MediaCodec destroy/recreate).
            const double p_scale = std::clamp(double(periph_pct_) / 100.0, 0.10, 1.00);
            const double fps = std::clamp(double(init_hz > 1.0f ? init_hz : 90.0f), 60.0, 240.0);
            const std::string& fam = xr_.device_traits().controller_family;
            double base90 = 8'500'000.0;
            uint32_t min_px = 5'800'000u, max_px = 9'500'000u, max_w = 4864u, max_h = 2176u;
            if (fam == "Quest1" || fam == "Quest2" || fam == "Pico3" || fam == "Pico4") {
                base90 = 4'800'000.0; min_px = 3'600'000u; max_px = 5'800'000u; max_w = 3840u; max_h = 1600u;
            } else if (fam == "QuestPro" || fam == "ViveFocus") {
                base90 = 5'800'000.0; min_px = 4'200'000u; max_px = 6'800'000u; max_w = 4096u; max_h = 1792u;
            } else if (fam == "PlayForDreamMR") {
                base90 = 9'600'000.0; min_px = 6'500'000u; max_px = 11'000'000u; max_w = 5120u; max_h = 2176u;
            }
            const uint32_t stereo_px = static_cast<uint32_t>(std::clamp(std::llround(base90 * (90.0 / fps)),
                                                                        (long long)min_px, (long long)max_px));
            const double safe_eye_w = double(std::max(64, (canvas_width_ / 2) & ~1));
            const double safe_eye_h = double(std::max(64, canvas_height_ & ~1));
            const double raw_w = safe_eye_w * p_scale * 2.0;
            const double raw_h = safe_eye_h * p_scale;
            const uint32_t ceil_w = std::max<uint32_t>(640u, max_w & ~63u);
            const uint32_t ceil_h = std::max<uint32_t>(256u, max_h & ~63u);
            double fit = 1.0;
            if (raw_w > double(ceil_w)) fit = std::min(fit, double(ceil_w) / raw_w);
            if (raw_h > double(ceil_h)) fit = std::min(fit, double(ceil_h) / raw_h);
            const double scaled_px = raw_w * fit * raw_h * fit;
            if (scaled_px > double(stereo_px)) fit *= std::sqrt(double(stereo_px) / scaled_px);
            uint32_t sw = static_cast<uint32_t>(std::clamp(std::llround(raw_w * fit / 64.0) * 64LL, 640LL, (long long)ceil_w));
            uint32_t sh = static_cast<uint32_t>(std::clamp(std::llround(raw_h * fit / 64.0) * 64LL, 256LL, (long long)ceil_h));
            while (uint64_t(sw) * uint64_t(sh) > uint64_t(stereo_px) && sw > 640u && sh > 256u) {
                if (sw >= sh * 2u) sw -= 64u;
                else sh -= 64u;
            }
            periph_w_ = sw;
            periph_h_ = sh;
        }
        presenter_.set_foveated_extents(periph_w_, periph_h_, focus_w_, focus_h_);
    }
    // Run Presenter::Init, InitCodec, and WarmupDecoders asynchronously on the DecodeWorker
    // thread while the OpenXR render thread keeps pumping the transition vortex at full
    // refresh rate (eliminating the ~650 ms render-thread freeze during lobby -> stream).
    // All VkQueue submissions in Presenter::Init and WarmupDecoders share presenter_.queue_mutex()
    // with VortexRenderer::EndAndSubmit(), so concurrent GPU work is Vulkan-spec-safe.
    LogSetStage("InitStreamingPipeline:AsyncWorkerInit");
    CLOG("stage: async Presenter::Init + InitCodec + Warmup (on DecodeWorker, foveation_fdm=%d direct_fdm=%d)",
         (int)xr_.has_foveation_fdm(), (int)xr_.has_nonsub_fdm());
    LogFlush();
    std::string init_error;
    std::string init_stage = "InitCodec";
    double pres_ms = 0.0;
    double codec_ms = 0.0;
    double warm_ms = 0.0;
    const VkInstance vk_inst = xr_.vk_instance();
    const VkPhysicalDevice vk_phys = xr_.vk_physical();
    const VkDevice vk_dev = xr_.vk_device();
    const uint32_t vk_qf = xr_.queue_family();
    const VkQueue vk_q = xr_.queue();
    const VkFormat swap_fmt = (VkFormat)xr_.swapchain_format();
    const uint32_t cw = (uint32_t)canvas_width_;
    const uint32_t ch = (uint32_t)canvas_height_;
    DecodeWorker::HostOps worker_ops = BuildDecodeWorkerOps();
    worker_ops.on_start = [this, &init_error, &init_stage, &pres_ms, &codec_ms, &warm_ms,
                           vk_inst, vk_phys, vk_dev, vk_qf, vk_q, swap_fmt, cw, ch, fragment]() -> bool {
        const double t_pres0 = NowMs();
        if (!presenter_.Init(vk_inst, vk_phys, vk_dev, vk_qf, vk_q,
                             swap_fmt, cw, ch, fragment, init_error)) {
            init_stage = "Presenter";
            return false;
        }
        pres_ms = NowMs() - t_pres0;
        CLOG("Presenter init ok (%s, %.0fms on DecodeWorker)",
             layout_ == kLayoutFoveated ? "foveated" : (layout_ == kLayoutSideBySide ? "stereo" : "mono"),
             pres_ms);
        LogFlush();

        const double t_codec0 = NowMs();
        if (!InitCodec(init_error)) {
            init_stage = "InitCodec";
            return false;
        }
        codec_ms = NowMs() - t_codec0;
        CLOG("InitCodec ok (on DecodeWorker)");
        LogFlush();

        LogSetStage("InitStreamingPipeline:DecoderWarmup");
        CLOG("stage: pyrowave_decoder_warmup");
        LogFlush();
        const double t_warm0 = NowMs();
        WarmupDecoders();
        warm_ms = NowMs() - t_warm0;
        return true;
    };
    worker_ops.on_stop = [this]() {
        ShutdownCodec();
    };
    // Presenter::Init resets active_decode_slot_ to 0, so initial_target_slot = 1.
    std::future<bool> start_future = decode_worker_.StartAsync(
        presenter_, std::move(worker_ops), /*initial_target_slot=*/1, /*start_enabled=*/false);
    uint32_t init_vortex_frames = 0;
    while (start_future.wait_for(std::chrono::milliseconds(0)) != std::future_status::ready) {
        if (stop_requested_.load() || cancel_connect_requested_.load(std::memory_order_acquire) || xr_.session_lost()) {
            decode_worker_.Stop();
            presenter_.Shutdown();
            return false;
        }
        PumpVortexAudio();
        bool should_render = false;
        if (xr_.WaitForFrame(should_render)) {
            if (!should_render || !vortex_.is_ready() || !RenderVortexFrame()) {
                xr_.EndFrame(false);
            } else {
                init_vortex_frames++;
            }
        } else {
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
    }
    if (!decode_worker_.FinishStart(start_future)) {
        ReportSessionFailure(init_stage + ": " + init_error);
        return false;
    }
    CLOG("vortex: post-handshake codec=%.0fms pres=%.0fms warm=%.0fms (pumped %u vortex frames)",
         codec_ms, pres_ms, warm_ms, init_vortex_frames);

    feedback_.SetUsbTransport(use_usb_tcp_ || is_wired_ethernet_);
    tracking_.Init(sock_, peer_, keys_, use_usb_tcp_ ? (usb_ctrl_tcp_.IsOpen() ? &usb_ctrl_tcp_ : &usb_tcp_) : nullptr);
    CLOG("tracking uplink ready");
    LogSetStage("InitStreamingPipeline:Complete");
    LogFlush();
    return true;
}

bool ClientEngine::RunConnectSession(const std::string& host_ip, int port, bool return_to_lobby,
                                     bool& out_xr_lost, bool& out_was_streaming, bool suppress_disconnect_report) {
    out_xr_lost = false;
    out_was_streaming = false;
    clean_bye_received_.store(false);
    client_bye_sent_.store(false, std::memory_order_release);
    reconnect_requested_.store(false, std::memory_order_release);
    cancel_connect_requested_.store(false, std::memory_order_release);
    last_log_activity_ms_.store(0.0, std::memory_order_relaxed);
    // Everything logged from here on belongs to this session, so the streamer can be sent
    // just this session's lines instead of the whole accumulated history.
    MarkSessionStart();
    {
        const std::vector<int> supported = xr_.supported_refresh_rates();
        const std::vector<int>& drm_rates = xr_.device_traits().drm_refresh_rates;
        auto join_rates = [](const std::vector<int>& v) {
            std::string s;
            for (size_t i = 0; i < v.size(); ++i) {
                if (i > 0) s += ",";
                s += std::to_string(v[i]);
            }
            return s;
        };
        if (drm_rates.empty()) {
            CLOG("session refresh: req=%d Hz, live=%.1f Hz, enumerated=%d, supported=[%s]",
                 req_refresh_hz_, xr_.refresh_hz(), xr_.refresh_rates_enumerated() ? 1 : 0,
                 join_rates(supported).c_str());
        } else {
            CLOG("session refresh: req=%d Hz, live=%.1f Hz, enumerated=%d, supported=[%s], drm=[%s]",
                 req_refresh_hz_, xr_.refresh_hz(), xr_.refresh_rates_enumerated() ? 1 : 0,
                 join_rates(supported).c_str(), join_rates(drm_rates).c_str());
        }
        if (req_refresh_hz_ > 0) {
            xr_.RequestRefreshRate(float(req_refresh_hz_));
        }
    }
    {
        std::lock_guard<std::mutex> slk(status_file_mutex_);
        status_host_ = host_ip;
    }
    session_return_to_lobby_ = return_to_lobby;
    ResetStreamSessionState();

    if (!OpenSessionSocket(host_ip, port)) { session_return_to_lobby_ = false; return false; }
    if (!ProbeAndHandshake(host_ip, port, out_xr_lost)) { session_return_to_lobby_ = false; return false; }
    if (!InitStreamingPipeline()) { session_return_to_lobby_ = false; return false; }

    {
        const std::string ver_warn = GetVersionMismatchWarning();
        if (!ver_warn.empty()) {
            hud_.ShowWarningBanner(ver_warn, /*duration_sec=*/10.0, presenter_);
        }
    }

    out_was_streaming = true;
    suppress_connect_failure_report_ = false;
    running_.store(true);
    SetState("streaming");
    CLOG("streaming");
    LogSetStage("RunConnectSession:AudioCapturerStart");
    CLOG("stage: AudioCapturer::Start");
    LogFlush();
    mic_has_prev_ = false;
    mic_prev_focused_ = xr_.session_focused();
    mic_last_start_attempt_ms_ = SteadyNowMs();
    mic_start_retries_ = 0;
    mic_tx_seq_ = 1;
    mic_frame_index_ = 0;
    mic_packets_sent_ = 0;
    mic_watchdog_window_start_ns_ = 0;
    mic_watchdog_window_pkts_ = 0;
    if (!mic_.Start()) {
        CLOG("audio mic: AudioCapturer::Start failed; will retry on focus regain or cooldown");
    }
    LogSetStage("StreamOnce:Running");
    LogFlush();

    if (rx_thread_.joinable()) rx_thread_.join();
    // Enable DecodeWorker immediately so Frame 1 (and any initial CDF 9/7 or resolution resize)
    // completes asynchronously in the background while the vortex animates smoothly, before
    // FlashIn even starts.
    decode_worker_.SetDecodeEnabled(true);
    rx_thread_ = std::thread([this] { ReceiveLoop(); });
    stream_started_ms_.store(NowMs(), std::memory_order_relaxed);

    while (!stop_requested_.load() && running_.load()) {
        if (!StreamOnce()) break;
    }
    running_.store(false);
    ready_cv_.notify_all();
    presenter_.AbortDrawWaits();
    decode_worker_.Stop();
    if (rx_thread_.joinable()) rx_thread_.join();
    CLOG("streaming loop exited");

    out_xr_lost = xr_.session_lost();
    std::string err;
    {
        std::lock_guard<std::mutex> lk(exit_mutex_);
        err = exit_error_;
        exit_error_.clear();
    }
    if (!reconnect_requested_.load(std::memory_order_acquire) &&
        (!suppress_disconnect_report || clean_bye_received_.load() || stop_requested_.load() || out_xr_lost)) {
        if (!err.empty()) {
            ReportSessionFailure(err);
        } else if (!stop_requested_.load() && !out_xr_lost) {
            ReportSessionFailure("disconnected: session ended");
        }
    }
    session_return_to_lobby_ = false;
    return true;
}

void ClientEngine::ComputeInitialFoveatedExtents() {
    if (layout_ != kLayoutFoveated) return;
    const uint32_t eye_w = (uint32_t)(canvas_width_ / 2) & ~1u;
    const uint32_t eye_h = (uint32_t)canvas_height_ & ~1u;
    const double periph_scale = std::clamp(double(periph_pct_) / 100.0, 0.10, 1.00);
    const double focus_x = std::clamp(double(focus_x_pct_) / 100.0, 0.10, 0.90);
    const double focus_y = std::clamp(double(focus_y_pct_) / 100.0, 0.10, 0.90);
    const double focus_mult = std::clamp(double(focus_mult_pct_) / 100.0, 0.25, 2.00);
    periph_w_ = std::max(2u, ((uint32_t)std::lround(eye_w * periph_scale)) & ~1u);
    periph_h_ = std::max(2u, ((uint32_t)std::lround(eye_h * periph_scale)) & ~1u);
    focus_w_ = std::max(2u, ((uint32_t)std::lround(eye_w * focus_x * focus_mult)) & ~1u);
    focus_h_ = std::max(2u, ((uint32_t)std::lround(eye_h * focus_y * focus_mult)) & ~1u);
    PublishFoveatedGeometry(static_cast<uint16_t>(focus_w_),
                            static_cast<uint16_t>(focus_h_),
                            static_cast<uint16_t>(periph_w_),
                            static_cast<uint16_t>(periph_h_));
}

DecodeWorker::HostOps ClientEngine::BuildDecodeWorkerOps() {
    const int required_views = (layout_ == kLayoutFoveated) ? 4 : 1;
    DecodeWorker::HostOps worker_ops{};
    worker_ops.register_thread = [this](uint32_t tid) { xr_.RegisterWorkerThread(tid); };
    worker_ops.pick_ready_frame = [this, required_views](double wait_ms, uint32_t skip_focus_frame,
                                                         uint32_t& out_frame, DecodeWorker::ReadyMeta& out_meta,
                                                         bool& out_skipped) {
        return PickReadyFrame(wait_ms, required_views, skip_focus_frame,
                              out_frame, out_meta, out_skipped);
    };
    worker_ops.pick_pending_focus = [this, required_views](uint32_t& out_frame, double& out_focus_ready) {
        if (active_codec_is_inter_frame_.load(std::memory_order_relaxed)) return false;
        return (layout_ == kLayoutFoveated && required_views == 4)
            ? PickPendingFocus(out_frame, out_focus_ready)
            : false;
    };
    worker_ops.pick_pending_periph0 = [this, required_views](uint32_t expected_frame) {
        if (active_codec_is_inter_frame_.load(std::memory_order_relaxed) ||
            active_codec_is_hybrid_.load(std::memory_order_relaxed)) return false;
        if (layout_ != kLayoutFoveated || required_views != 4) return false;
        // Only split Stage-1b (periph0) into a separate Vulkan submit when peripheral decode itself
        // is heavy (> 1.6 MP per eye and tail decode > 18% of frame period); lighter peripheral
        // views (e.g. Quest 3 746x806) batch much cheaper with periph1 in 1 submit.
        if ((uint64_t)periph_w_ * (uint64_t)periph_h_ <= 1280ull * 1280ull) return false;
        const double period_ms = 1000.0 / std::max(30.0, double(xr_.refresh_hz()));
        const double gpu_dec = presenter_.gpu_decode_latency_ms();
        if (gpu_dec > 0.0 && gpu_dec <= period_ms * 0.18) return false;
        return PickPendingPeriph0(expected_frame);
    };
    worker_ops.push_pending_hybrid_periph = [this](uint32_t& out_frame) {
        return PushPendingHybridPeriph(out_frame);
    };
    worker_ops.needs_foveated_resize = [this, required_views](uint16_t& pw, uint16_t& ph,
                                                              uint16_t& fw, uint16_t& fh,
                                                              bool& focus_444, bool& focus_cdf97,
                                                              bool& ycocg, bool& focus_ycocg) {
        return NeedsFoveatedResize(required_views, pw, ph, fw, fh, focus_444, focus_cdf97, ycocg, focus_ycocg);
    };
    worker_ops.resize_foveated_views = [this](uint16_t pw, uint16_t ph, uint16_t fw, uint16_t fh,
                                              bool focus_444, bool focus_cdf97, bool ycocg, bool focus_ycocg) {
        if (codec_switch_pending_.load(std::memory_order_acquire)) {
            ApplyPendingCodecSwitchOnCodecThread();
            // Stale pw/ph/ycocg came from the previous codec; ApplyPendingCodecSwitchOnCodecThread
            // already initialized the target codec's decoders and presenter views, and bumped
            // codec_switch_generation_ so DecodeWorker discards the pre-switch frame.
            return true;
        }
        if (decoder_backend_ && decoder_backend_->NeedsViewRecovery()) {
            std::string rec_err;
            const bool recovered = decoder_backend_->RecoverFailedViews(rec_err);
            hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
            hybrid_periph_guard_.Reset();
            if (!recovered) {
                CLOG("decoder: synced view recovery failed: %s", rec_err.c_str());
                return false;
            }
            SendKeyframeRequest(0);
        }
        std::string resize_err;
        if (decode_frame_is_single_warped_) {
            if (pw >= 64 && ph >= 64) {
                // Tear down views 1..3 so only 1 hardware MediaCodec instance runs.
                if (decoder_backend_) {
                    for (int v = 1; v < 4; ++v) decoder_backend_->DestroyViewDecoder(v);
                }
                if (!presenter_.ConfigureSingleWarpedView(pw, ph)) {
                    CLOG("single-warped: presenter configure %ux%u failed", pw, ph);
                    return false;
                }
                if (!single_warped_active_ || single_warped_w_ != pw || single_warped_h_ != ph) {
                    if (!CreateFoveatedDecoder(0, pw, ph, resize_err)) {
                        CLOG("single-warped: decoder create %ux%u failed: %s", pw, ph, resize_err.c_str());
                        return false;
                    }
                    single_warped_active_ = true;
                    single_warped_w_ = pw;
                    single_warped_h_ = ph;
                }
            }
            if (ycocg != presenter_.ycocg() || ycocg != presenter_.focus_ycocg()) {
                if (!presenter_.SetYCoCgLive(ycocg, ycocg)) return false;
                use_ycocg_ = ycocg;
                use_focus_ycocg_ = ycocg;
            }
            return true;
        }
        if (single_warped_active_ || presenter_.single_warped_stereo()) {
            single_warped_active_ = false;
            single_warped_w_ = 0;
            single_warped_h_ = 0;
            if (!presenter_.DisableSingleWarpedView()) return false;
            for (int v = 0; v < 4; ++v) {
                if (active_codec_id_ == VideoCodecId::HybridHevcPyroWave && v == 1) continue;
                const uint32_t vw = (v < 2) ? periph_w_ : focus_w_;
                const uint32_t vh = (v < 2) ? periph_h_ : focus_h_;
                if (!CreateFoveatedDecoder(v, vw, vh, resize_err)) return false;
            }
        }
        if (active_codec_id_ == VideoCodecId::HybridHevcPyroWave) {
            if (pw >= 64 && ph >= 64 &&
                (!hybrid_periph_active_ || !presenter_.hybrid_periph_stereo() ||
                 pw != hybrid_periph_w_ || ph != hybrid_periph_h_)) {
                if (!presenter_.ConfigureHybridPeriphStereoView(pw, ph)) {
                    CLOG("hybrid: presenter configure stereo periph %ux%u failed", pw, ph);
                    return false;
                }
                if (!CreateFoveatedDecoder(0, pw, ph, resize_err)) {
                    CLOG("hybrid: HEVC periph decoder create %ux%u failed: %s", pw, ph, resize_err.c_str());
                    return false;
                }
                hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
                hybrid_periph_guard_.Reset();
                hybrid_periph_active_ = true;
                hybrid_periph_w_ = pw;
                hybrid_periph_h_ = ph;
                periph_w_ = pw;
                periph_h_ = ph;
                PublishFoveatedGeometry(static_cast<uint16_t>(focus_w_),
                                        static_cast<uint16_t>(focus_h_),
                                        static_cast<uint16_t>(periph_w_),
                                        static_cast<uint16_t>(periph_h_));
            }
        } else {
            if (hybrid_periph_active_ || presenter_.hybrid_periph_stereo()) {
                hybrid_periph_active_ = false;
                hybrid_periph_w_ = 0;
                hybrid_periph_h_ = 0;
                if (!presenter_.DisableHybridPeriphStereoView()) return false;
            }
            if (pw > 0 && ph > 0 && (pw != periph_w_ || ph != periph_h_)) {
                if (!ResizeFoveatedPair(0, pw, ph, resize_err)) {
                    CLOG("foveated periph resize to %ux%u failed: %s", pw, ph, resize_err.c_str());
                    return false;
                }
                jitter_ctrl_.SetWarmupFrames(std::max<uint64_t>(16, uint64_t(1.0 * std::max(60.0f, xr_.refresh_hz()))));
            }
        }
        const bool cur_444 = chroma444_.load(std::memory_order_relaxed);
        const bool cur_cdf97 = focus_cdf97_.load(std::memory_order_relaxed);
        const bool focus_chroma_changed = (focus_444 != cur_444);
        const bool focus_wavelet_changed = (focus_cdf97 != cur_cdf97);
        if (fw > 0 && fh > 0 && (fw != focus_w_ || fh != focus_h_ || focus_chroma_changed || focus_wavelet_changed)) {
            if (focus_chroma_changed) {
                chroma444_.store(focus_444, std::memory_order_relaxed);
                presenter_.set_chroma444(focus_444);
            }
            if (focus_wavelet_changed) {
                focus_cdf97_.store(focus_cdf97, std::memory_order_relaxed);
                presenter_.set_focus_cdf97(focus_cdf97);
            }
            if (!ResizeFoveatedPair(2, fw, fh, resize_err, /*force_recreate=*/focus_chroma_changed || focus_wavelet_changed)) {
                if (focus_chroma_changed) {
                    chroma444_.store(cur_444, std::memory_order_relaxed);
                    presenter_.set_chroma444(cur_444);
                }
                if (focus_wavelet_changed) {
                    focus_cdf97_.store(cur_cdf97, std::memory_order_relaxed);
                    presenter_.set_focus_cdf97(cur_cdf97);
                }
                CLOG("foveated focus resize to %ux%u (%s, %s) failed: %s",
                     fw, fh, focus_444 ? "4:4:4" : "4:2:0", focus_cdf97 ? "CDF9/7" : "CDF5/3", resize_err.c_str());
                return false;
            }
        }
        if (ycocg != presenter_.ycocg() || focus_ycocg != presenter_.focus_ycocg()) {
            if (!presenter_.SetYCoCgLive(ycocg, focus_ycocg)) {
                return false;
            }
            use_ycocg_ = ycocg;
            use_focus_ycocg_ = focus_ycocg;
        }
        PublishFoveatedGeometry(static_cast<uint16_t>(focus_w_),
                                static_cast<uint16_t>(focus_h_),
                                static_cast<uint16_t>(periph_w_),
                                static_cast<uint16_t>(periph_h_));
        return true;
    };
    worker_ops.push_and_record_decode = [this, required_views](uint32_t frame_index, VkCommandBuffer cmd,
                                                               int plane_slot, int start_view, int view_count,
                                                               double& out_push, double& out_rec,
                                                               bool& out_has_focus, float out_focus[2][4]) {
        return PushAndRecordDecode(frame_index, cmd, plane_slot, required_views, start_view, view_count,
                                   out_push, out_rec, out_has_focus, out_focus);
    };
    worker_ops.record_frame_arrival = [this](uint32_t frame_index, uint64_t& out_pose_id) {
        RecordFrameArrivalTiming(frame_index, out_pose_id);
    };
    worker_ops.on_decode_failed = [this](uint32_t frame_index) {
        decoded_frame_ = frame_index;
        hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
        hybrid_periph_guard_.Reset();
        const bool has_inter = active_codec_is_inter_frame_.load(std::memory_order_relaxed) ||
                               active_codec_is_hybrid_.load(std::memory_order_relaxed);
        if (has_inter) {
            if (decoder_backend_) {
                decoder_backend_->NotifyInterFrameLoss();
            }
            SendKeyframeRequest(frame_index);
        }
    };
    worker_ops.is_inter_frame = [this]() {
        return active_codec_is_inter_frame_.load(std::memory_order_relaxed) ||
               active_codec_is_hybrid_.load(std::memory_order_relaxed);
    };
    worker_ops.codec_generation = [this]() {
        return codec_switch_generation_.load(std::memory_order_acquire);
    };
    return worker_ops;
}

void ClientEngine::AssertCodecThread(const char* caller) const {
    if (codec_thread_id_ != std::thread::id{} &&
        std::this_thread::get_id() != codec_thread_id_) {
        CLOG("ERROR: %s called off owning DecodeWorker thread!", caller);
    }
}

void ClientEngine::WarmupDecoders() {
    AssertCodecThread("WarmupDecoders");
    if (!decoder_backend_) return;
    const int warm_views = (layout_ == kLayoutFoveated) ? 4 : 1;
    decoder_backend_->Warmup(presenter_, warm_views);
}

void ClientEngine::ShutdownCodec() {
    if (!decoder_backend_ || !decoder_backend_->HasAnyDecoder()) {
        decoder_backend_.reset();
        codec_thread_id_ = {};
        return;
    }
    AssertCodecThread("ShutdownCodec");
    decoder_backend_->Shutdown(presenter_);
    decoder_backend_.reset();
    codec_thread_id_ = {};
}

bool ClientEngine::InitCodec(std::string& error) {
    codec_thread_id_ = std::this_thread::get_id();
    decoder_backend_ = CreateVideoDecoderBackend(active_codec_id_);
    if (!decoder_backend_) {
        error = "unsupported video codec backend (" + std::to_string((int)active_codec_id_) + ")";
        return false;
    }

    VideoDecoderDeviceContext ctx{};
    ctx.instance = xr_.vk_instance();
    ctx.physical = xr_.vk_physical();
    ctx.device = xr_.vk_device();
    ctx.instance_create_info = xr_.vk_instance_create_info();
    ctx.device_create_info = xr_.vk_device_create_info();
    ctx.queue = xr_.queue();
    ctx.queue_family = xr_.queue_family();
    ctx.presenter = &presenter_;
    ctx.supports_ahb_ycbcr = xr_.supports_ahb_ycbcr();
    ctx.supports_dmabuf_ycbcr = xr_.supports_dmabuf_ycbcr();
    ctx.supports_foreign_queue = xr_.supports_foreign_queue();
    // On YVR / Play For Dream MR, copy MediaCodec's live AHB once via ahb_to_yuv.comp
    // (with paired FOREIGN_EXT acquire/release) into clean Vulkan planes so Adreno never
    // hits live UBWC cache/recycling flashes across Layer 0 + Layer 1 Focus.
    ctx.prefer_ahb_to_yuv_copy = xr_.device_traits().is_yvr_runtime;
    if (!decoder_backend_->InitDevice(ctx, error)) {
        decoder_backend_.reset();
        return false;
    }

    const bool fragment = false;
    use_dual_chroma_ = !fragment && Presenter::DeviceSupportsDualChroma(xr_.vk_physical());
    CLOG("codec device ok (codec=%u), fragment path: %s, wavelet profile: %s",
         (unsigned)active_codec_id_, fragment ? "yes" : "no",
         use_dual_chroma_ ? "mode 4 (band-packed + dual RG8)" : "mode 3 (band-packed)");

    if (layout_ == kLayoutFoveated && decoder_backend_->caps().is_inter_frame) {
        // Direct 1-view warped stereo init from handshake: avoids arming 4 unused MediaCodec
        // views and eliminates the Frame-1 resize/teardown churn.
        uint32_t sw = 0, sh = 0;
        const bool yvr_hi = (active_codec_id_ != VideoCodecId::H264 && xr_.device_traits().is_yvr_runtime);
        const uint32_t init_max_px = yvr_hi ? 12'200'000u : 8'000'000u;
        const uint32_t init_max_w = yvr_hi ? 5632u : 3840u;
        ComputeSingleStreamWarpedStereoExtent(
            static_cast<uint32_t>(std::max(2, (canvas_width_ / 2) & ~1)),
            static_cast<uint32_t>(std::max(2, canvas_height_ & ~1)),
            sw, sh, init_max_px, init_max_w, 2160u);
        CLOG("single-warped decoder init: %ux%u (codec=%u, 1 view)", sw, sh, (unsigned)active_codec_id_);
        LogSetStage("InitCodec:SingleWarped");
        LogFlush();
        if (!presenter_.ConfigureSingleWarpedView(sw, sh)) {
            error = "presenter ConfigureSingleWarpedView failed";
            return false;
        }
        if (!CreateFoveatedDecoder(0, sw, sh, error)) return false;
        decode_frame_is_single_warped_ = true;
        single_warped_active_ = true;
        single_warped_w_ = sw;
        single_warped_h_ = sh;
    } else if (layout_ == kLayoutFoveated && active_codec_id_ == VideoCodecId::HybridHevcPyroWave) {
        // Direct Hybrid init from handshake or live switch: mirror PC ComputeHybridPeriphStereoExtent
        // so View 0 arms at the exact packed-stereo HEVC extent upfront (zero Frame-1 churn).
        if (focus_w_ == 0 || focus_h_ == 0) {
            ComputeInitialFoveatedExtents();
        }
        const double p_scale = std::clamp(double(periph_pct_) / 100.0, 0.10, 1.00);
        const float cur_hz = xr_.refresh_hz();
        const double fps = std::clamp(double(cur_hz > 1.0f ? cur_hz : 90.0f), 60.0, 240.0);
        const std::string& fam = xr_.device_traits().controller_family;
        double base90 = 8'500'000.0;
        uint32_t min_px = 5'800'000u, max_px = 9'500'000u, max_w = 4864u, max_h = 2176u;
        if (fam == "Quest1" || fam == "Quest2" || fam == "Pico3" || fam == "Pico4") {
            base90 = 4'800'000.0; min_px = 3'600'000u; max_px = 5'800'000u; max_w = 3840u; max_h = 1600u;
        } else if (fam == "QuestPro" || fam == "ViveFocus") {
            base90 = 5'800'000.0; min_px = 4'200'000u; max_px = 6'800'000u; max_w = 4096u; max_h = 1792u;
        } else if (fam == "PlayForDreamMR") {
            base90 = 9'600'000.0; min_px = 6'500'000u; max_px = 11'000'000u; max_w = 5120u; max_h = 2176u;
        }
        const uint32_t stereo_px = static_cast<uint32_t>(std::clamp(std::llround(base90 * (90.0 / fps)),
                                                                    (long long)min_px, (long long)max_px));
        const double safe_eye_w = double(std::max(64, (canvas_width_ / 2) & ~1));
        const double safe_eye_h = double(std::max(64, canvas_height_ & ~1));
        const double raw_w = safe_eye_w * p_scale * 2.0;
        const double raw_h = safe_eye_h * p_scale;
        const uint32_t ceil_w = std::max<uint32_t>(640u, max_w & ~63u);
        const uint32_t ceil_h = std::max<uint32_t>(256u, max_h & ~63u);
        double fit = 1.0;
        if (raw_w > double(ceil_w)) fit = std::min(fit, double(ceil_w) / raw_w);
        if (raw_h > double(ceil_h)) fit = std::min(fit, double(ceil_h) / raw_h);
        const double scaled_px = raw_w * fit * raw_h * fit;
        if (scaled_px > double(stereo_px)) fit *= std::sqrt(double(stereo_px) / scaled_px);
        uint32_t sw = static_cast<uint32_t>(std::clamp(std::llround(raw_w * fit / 64.0) * 64LL, 640LL, (long long)ceil_w));
        uint32_t sh = static_cast<uint32_t>(std::clamp(std::llround(raw_h * fit / 64.0) * 64LL, 256LL, (long long)ceil_h));
        while (uint64_t(sw) * uint64_t(sh) > uint64_t(stereo_px) && sw > 640u && sh > 256u) {
            if (sw >= sh * 2u) sw -= 64u;
            else sh -= 64u;
        }
        CLOG("hybrid decoder init: periph %ux%u HEVC (View 0) + focus %ux%u (x2) PyroWave (Views 2,3)",
             sw, sh, focus_w_, focus_h_);
        LogSetStage("InitCodec:Hybrid");
        LogFlush();
        if (!presenter_.ConfigureHybridPeriphStereoView(sw, sh)) {
            error = "presenter ConfigureHybridPeriphStereoView failed";
            return false;
        }
        if (!CreateFoveatedDecoder(0, sw, sh, error)) return false;
        if (!CreateFoveatedDecoder(2, focus_w_, focus_h_, error)) return false;
        if (!CreateFoveatedDecoder(3, focus_w_, focus_h_, error)) return false;
        hybrid_periph_active_ = true;
        hybrid_periph_w_ = sw;
        hybrid_periph_h_ = sh;
        periph_w_ = sw;
        periph_h_ = sh;
        PublishFoveatedGeometry(static_cast<uint16_t>(focus_w_),
                                static_cast<uint16_t>(focus_h_),
                                static_cast<uint16_t>(periph_w_),
                                static_cast<uint16_t>(periph_h_));
    } else if (layout_ == kLayoutFoveated) {
        if (periph_w_ == 0 || periph_h_ == 0 || focus_w_ == 0 || focus_h_ == 0) {
            ComputeInitialFoveatedExtents();
        }
        const double periph_scale = std::clamp(double(periph_pct_) / 100.0, 0.10, 1.00);
        const double focus_x = std::clamp(double(focus_x_pct_) / 100.0, 0.10, 0.90);
        const double focus_y = std::clamp(double(focus_y_pct_) / 100.0, 0.10, 0.90);
        const double focus_mult = std::clamp(double(focus_mult_pct_) / 100.0, 0.25, 2.00);
        CLOG("foveated decoders: periph %ux%u (%.0f%%) + focus %ux%u (%.0f%%x%.0f%% @ %.2fx)",
             periph_w_, periph_h_, periph_scale * 100.0, focus_w_, focus_h_,
             focus_x * 100.0, focus_y * 100.0, focus_mult);
        LogSetStage("InitCodec:CreateFoveatedDecoder");
        LogFlush();
        for (int v = 0; v < 4; v++) {
            const uint32_t vw = (v < 2) ? periph_w_ : focus_w_;
            const uint32_t vh = (v < 2) ? periph_h_ : focus_h_;
            if (!CreateFoveatedDecoder(v, vw, vh, error)) return false;
        }
    } else {
        VideoDecoderViewConfig cfg{};
        cfg.width = static_cast<uint32_t>(canvas_width_);
        cfg.height = static_cast<uint32_t>(canvas_height_);
        cfg.chroma444 = chroma444_.load(std::memory_order_relaxed);
        cfg.focus_cdf97 = false;
        cfg.use_dual_chroma = use_dual_chroma_;
        cfg.use_logquant_compact1 = use_logquant_compact1_;
        cfg.target_fps = xr_.refresh_hz() > 20.0f ? xr_.refresh_hz() : 90.0f;
        if (!decoder_backend_->CreateViewDecoder(0, cfg, error)) return false;
        bitstream_.reserve((size_t)canvas_width_ * canvas_height_ * 3);
        EnsureWritableViewBuf(decode_views_[0]).reserve((size_t)canvas_width_ * canvas_height_ * 3);
    }
    return true;
}

bool ClientEngine::CreateFoveatedDecoder(int v, uint32_t w, uint32_t h, std::string& error) {
    AssertCodecThread("CreateFoveatedDecoder");
    if (!decoder_backend_) {
        error = "decoder backend not initialized";
        return false;
    }
    VideoDecoderViewConfig cfg{};
    cfg.width = w;
    cfg.height = h;
    cfg.chroma444 = chroma444_.load(std::memory_order_relaxed) && v >= 2;
    cfg.focus_cdf97 = focus_cdf97_.load(std::memory_order_relaxed) && v >= 2;
    cfg.use_dual_chroma = use_dual_chroma_;
    cfg.use_logquant_compact1 = use_logquant_compact1_;
    cfg.target_fps = xr_.refresh_hz() > 20.0f ? xr_.refresh_hz() : 90.0f;
    if (!decoder_backend_->CreateViewDecoder(v, cfg, error)) return false;
    EnsureWritableViewBuf(decode_views_[v]).reserve((size_t)w * h * 3);
    return true;
}

bool ClientEngine::ResizeFoveatedPair(int start_view, uint32_t new_w, uint32_t new_h, std::string& error,
                                      bool force_recreate) {
    AssertCodecThread("ResizeFoveatedPair");
    if (start_view != 0 && start_view != 2) {
        error = "invalid foveated view pair start index";
        return false;
    }
    uint32_t& cur_w = (start_view == 0) ? periph_w_ : focus_w_;
    uint32_t& cur_h = (start_view == 0) ? periph_h_ : focus_h_;
    const char* kind = (start_view == 0) ? "periph" : "focus";
    if (!force_recreate && new_w == cur_w && new_h == cur_h) return true;
    if (!presenter_.ResizeFoveatedViews(start_view, new_w, new_h, force_recreate)) {
        error = std::string("presenter ") + kind + " resize failed";
        return false;
    }
    for (int v = start_view; v < start_view + 2; v++) {
        if (!CreateFoveatedDecoder(v, new_w, new_h, error)) return false;
    }
    cur_w = new_w;
    cur_h = new_h;
    CLOG("foveated: resized %s decoders+planes -> %ux%u%s%s", kind, cur_w, cur_h,
         start_view == 2 ? (chroma444_.load(std::memory_order_relaxed) ? " (4:4:4" : " (4:2:0") : "",
         start_view == 2 ? (focus_cdf97_.load(std::memory_order_relaxed) ? ", CDF9/7)" : ", CDF5/3)") : "");
    return true;
}

void ClientEngine::RetireIncompleteAssemblerSlot(AssemblerSlot& slot, int required_views, bool expired) {
    if (slot.frame_index == UINT32_MAX || slot.completed) return;
    retired_frames_.Add(slot.frame_index);
    bool was_incomplete = false;
    uint16_t max_run = 0;
    const bool is_hybrid = active_codec_is_hybrid_.load(std::memory_order_relaxed) && required_views == 4;
    for (int k = 0; k < required_views; k++) {
        if (is_hybrid && k == 1) continue;
        if (!slot.views[k].IsComplete()) {
            was_incomplete = true;
            max_run = std::max(max_run, slot.views[k].MaxMissingRun());
        }
    }
    if (was_incomplete) {
        frames_superseded_++;
        if (expired) {
            evict_expired_.fetch_add(1, std::memory_order_relaxed);
        }
        if (required_views == 4) {
            if (!slot.view_copied[2] && !slot.views[2].IsComplete() ||
                !slot.view_copied[3] && !slot.views[3].IsComplete()) {
                evict_missing_focus_.fetch_add(1, std::memory_order_relaxed);
            }
            if ((!slot.view_copied[0] && !slot.views[0].IsComplete()) ||
                (!is_hybrid && !slot.view_copied[1] && !slot.views[1].IsComplete())) {
                evict_missing_periph_.fetch_add(1, std::memory_order_relaxed);
            }
        }
        feedback_.RecordBurstLossRun(max_run);
        if (active_codec_is_inter_frame_.load(std::memory_order_relaxed) || is_hybrid) {
            // Retiring ANY incomplete Hybrid slot discards its View 0 HEVC P-frame before
            // MediaCodec decodes it (even if View 0 itself arrived while Focus dropped a
            // packet), invalidating the HEVC DPB; request an immediate IDR on View 0.
            MarkInterFrameLossFromAnyThread(slot.frame_index);
        }
    }
    {
        std::lock_guard<std::mutex> rlk(ready_mutex_);
        if (pending_periph0_.valid && pending_periph0_.frame_index == slot.frame_index) {
            pending_periph0_.valid = false;
            pending_periph0_.frame_index = UINT32_MAX;
            pending_periph0_.seq_order = 0;
            pending_periph0_.view.reset();
            pending_periph0_.view_bytes = 0;
        }
        if (pending_focus_.valid && pending_focus_.frame_index == slot.frame_index) {
            pending_focus_.valid = false;
            pending_focus_.frame_index = UINT32_MAX;
        }
    }
    slot.frame_index = UINT32_MAX;
    slot.completed = false;
    slot.focus_staged = false;
    slot.periph0_staged = false;
    slot.is_single_warped = false;
}

void ClientEngine::RequestPartialFrameFlush() {
    partial_flush_requested_.store(true, std::memory_order_release);
    WakePartialFd();
}

bool ClientEngine::TryFlushPartialFrameLocked(int required_views) {
    if (layout_ != kLayoutFoveated || required_views != 4) return false;
    if (active_codec_is_inter_frame_.load(std::memory_order_relaxed) ||
        active_codec_is_hybrid_.load(std::memory_order_relaxed)) return false;
    const uint32_t cur_decoded = decoded_frame_.load(std::memory_order_relaxed);
    {
        // Snapshot the newest in-flight frame so repeat diagnostics can show exactly why a
        // partial flush did or did not rescue it (focus completeness, periph contiguous prefix).
        int newest = -1;
        uint64_t newest_seq = 0;
        for (int s = 0; s < kAssemblerSlots; ++s) {
            const auto& sl = slots_[s];
            if (sl.frame_index == UINT32_MAX || sl.completed || sl.frame_index == cur_decoded) continue;
            if (newest < 0 || sl.seq_order > newest_seq) { newest = s; newest_seq = sl.seq_order; }
        }
        uint64_t packed = 0;
        if (newest >= 0) {
            const auto& sl = slots_[newest];
            auto pct = [](uint32_t part, uint32_t total) -> uint64_t {
                return total == 0 ? 0u : uint64_t(std::min<uint32_t>(100u, (part * 100u) / total));
            };
            auto view_pct = [&](int v, bool prefix) -> uint64_t {
                if (sl.view_copied[v] || sl.views[v].IsComplete()) return 100u;
                const uint32_t total = sl.views[v].FragmentCount();
                return pct(prefix ? sl.views[v].ContiguousPrefixCount() : sl.views[v].received_count(), total);
            };
            packed = 1u | (view_pct(2, false) << 8) | (view_pct(3, false) << 16) |
                     (view_pct(0, true) << 24) | (view_pct(1, true) << 32);
        }
        inflight_diag_.store(packed, std::memory_order_relaxed);
    }
    // Lossless 48 KB Framed TCP delivers chunks strictly in order with zero packet loss:
    // keep inflight_diag_ fresh for repeat diagnostics, but never partially flush or retire
    // an in-flight TCP frame whose final chunk is still arriving.
    if (use_usb_tcp_) return false;
    int best_idx = -1;
    uint64_t best_seq = 0;
    bool best_focus_only = false;
    const bool allow_partial_focus = low_latency_mode_.load(std::memory_order_relaxed);
    // Never split Layer 1 (focus, pose N) over a stale Layer 0 (periphery, pose N-1):
    // presenting two different poses across the two projection layers visibly misaligns
    // the focus square from the periphery during head movement.
    const bool can_focus_only = false;
    auto focus_prefix_usable = [&](const FrameAssembler& fa) -> bool {
        if (!allow_partial_focus) return false;
        const uint16_t total = fa.FragmentCount();
        const uint16_t prefix = fa.ContiguousPrefixCount();
        const uint16_t min_prefix = std::max<uint16_t>(2, uint16_t((uint32_t(total) * 35u + 99u) / 100u));
        return total >= 2 && prefix >= min_prefix &&
               fa.ContiguousPrefixBytes() > size_t(kFoveatedViewHeaderSize + 16);
    };
    for (int s = 0; s < kAssemblerSlots; ++s) {
        const auto& sl = slots_[s];
        if (sl.frame_index == UINT32_MAX || sl.completed || sl.frame_index == cur_decoded) continue;
        // Focus L+R must be complete (Smooth), or carry a gap-free >= 35% coarse prefix (Low-Lat).
        const bool foc2 = sl.view_copied[2] || sl.views[2].IsComplete() || focus_prefix_usable(sl.views[2]);
        const bool foc3 = sl.view_copied[3] || sl.views[3].IsComplete() || focus_prefix_usable(sl.views[3]);
        if (!foc2 || !foc3) continue;
        // Each peripheral view must be complete OR carry a gap-free >= 35% prefix so partial
        // decodes stay visually coherent and never flash severely truncated peripheral blocks.
        bool periph_ok = true;
        bool any_partial = (!sl.view_copied[2] && !sl.views[2].IsComplete()) ||
                           (!sl.view_copied[3] && !sl.views[3].IsComplete());
        for (int v = 0; v < 2; ++v) {
            if (sl.view_copied[v] || sl.views[v].IsComplete()) continue;
            const uint16_t total = sl.views[v].FragmentCount();
            const uint16_t prefix = sl.views[v].ContiguousPrefixCount();
            // Require >= 75% contiguous prefix so bottom-row coarse LL4/level-3 32x32 blocks
            // are present before attempting a partial peripheral decode; otherwise let the
            // presenter cleanly repeat the last complete frame for 1 vsync.
            const uint16_t min_prefix = std::max<uint16_t>(2, uint16_t((uint32_t(total) * 75u + 99u) / 100u));
            if (total < 2 || prefix < min_prefix ||
                sl.views[v].ContiguousPrefixBytes() <= size_t(kFoveatedViewHeaderSize + 16)) {
                periph_ok = false;
                break;
            }
            any_partial = true;
        }
        const bool focus_only_candidate = (!periph_ok && can_focus_only);
        if ((!periph_ok || !any_partial) && !focus_only_candidate) continue;
        // Prefer a slot with partial periphery over a focus-only slot, or the newest slot of the same kind.
        if (best_idx < 0 ||
            (!focus_only_candidate && best_focus_only) ||
            (focus_only_candidate == best_focus_only && sl.seq_order > best_seq)) {
            best_idx = s;
            best_seq = sl.seq_order;
            best_focus_only = focus_only_candidate;
        }
    }
    if (best_idx < 0) return false;

    AssemblerSlot& slot = slots_[best_idx];
    auto read_u16 = [](const uint8_t* p) -> uint16_t { return uint16_t(p[0] | (p[1] << 8)); };

    // Extract complete views and trimmed contiguous prefixes for partial views
    // (or Focus L+R only when presenting fresh Focus over the previous frame's Periphery).
    const int start_extract = best_focus_only ? 2 : 0;
    if (best_focus_only) {
        slot.staged.view_bytes[0] = 0;
        slot.staged.view_bytes[1] = 0;
    }
    const bool cur_444 = chroma444_.load(std::memory_order_relaxed);
    const auto fov_geom = LoadFoveatedGeometry();
    for (int k = start_extract; k < required_views; ++k) {
        if (slot.view_copied[k]) continue;
        if (slot.views[k].IsComplete()) {
            size_t taken_bytes = 0;
            auto& dst_vec = EnsureWritableViewBuf(slot.staged.views[k]);
            if (slot.views[k].TakeContiguous(dst_vec, taken_bytes)) {
                slot.staged.view_bytes[k] = taken_bytes;
            } else {
                const size_t n = slot.views[k].ReceivedBytes();
                dst_vec.resize(n);
                slot.views[k].CopyTo(dst_vec.data());
                slot.staged.view_bytes[k] = n;
            }
            slot.view_copied[k] = true;
        } else {
            const size_t raw_bytes = slot.views[k].ContiguousPrefixBytes();
            if (raw_bytes <= size_t(kFoveatedViewHeaderSize + 16)) return false;
            auto& dst_vec = EnsureWritableViewBuf(slot.staged.views[k]);
            dst_vec.resize(raw_bytes);
            size_t copied = 0;
            if (!slot.views[k].CopyContiguousPrefix(dst_vec.data(), copied) ||
                copied <= size_t(kFoveatedViewHeaderSize + 16)) {
                return false;
            }
            // Never partial-flush across a resolution, chroma, or color-space change.
            const uint16_t raw_vw = read_u16(dst_vec.data() + 8);
            const uint16_t vw = raw_vw & kCodedWidthMask;
            const uint16_t raw_vh = read_u16(dst_vec.data() + 10);
            const uint16_t vh = raw_vh & kCodedHeightMask;
            const bool expected_view_ycocg = (k >= 2) ? presenter_.focus_ycocg() : presenter_.ycocg();
            if ((raw_vw & kCodedWidthColorFlagPresent) != 0 &&
                (((raw_vw & kCodedWidthYCoCgFlag) != 0) != expected_view_ycocg)) {
                return false;
            }
            if (k < 2) {
                if (vw != fov_geom.periph_w || vh != fov_geom.periph_h) return false;
            } else {
                const bool v444 = (raw_vh & kCodedHeightChroma444Flag) != 0;
                const bool vcdf97 = (raw_vh & kCodedHeightCdf97Flag) != 0;
                if (vw != fov_geom.focus_w || vh != fov_geom.focus_h || v444 != cur_444 || vcdf97 != focus_cdf97_.load(std::memory_order_relaxed)) return false;
            }
            const size_t trimmed = TrimPyrowaveBitstreamToCompleteBlocks(
                dst_vec.data() + kFoveatedViewHeaderSize,
                copied - size_t(kFoveatedViewHeaderSize));
            if (trimmed < 16) return false;
            slot.staged.view_bytes[k] = size_t(kFoveatedViewHeaderSize) + trimmed;
            slot.view_copied[k] = true;
        }
    }

    slot.completed = true;
    slot.focus_staged = false;
    slot.periph0_staged = false;
    retired_frames_.Add(slot.frame_index);

    ReadyFrame rf = std::move(slot.staged);
    rf.frame_index = slot.frame_index;
    rf.ready_ms = NowMs();
    rf.is_partial = true;
    rf.focus_only = best_focus_only;
    rf.rx_span_ms = (slot.first_pkt_ms > 0.0 && rf.ready_ms >= slot.first_pkt_ms)
        ? (rf.ready_ms - slot.first_pkt_ms) : 0.0;
    rf.rx_focus_ms = (slot.focus_ready_ms > 0.0 && slot.first_pkt_ms > 0.0 && slot.focus_ready_ms >= slot.first_pkt_ms)
        ? (slot.focus_ready_ms - slot.first_pkt_ms) : rf.rx_span_ms;
    rf.pkt_gap_max_ms = slot.max_pkt_gap_ms;
    rf.fec_repairs = slot.fec_repairs;
    size_t sum_bytes = 0;
    for (int k = 0; k < required_views; ++k) sum_bytes += rf.view_bytes[k];
    rf.frame_kb = uint32_t((sum_bytes + 512) / 1024);
    for (int k = 0; k < required_views; ++k) {
        slot.staged.view_bytes[k] = 0;
        slot.view_copied[k] = false;
    }
    {
        std::lock_guard<std::mutex> lk(ready_mutex_);
        if (!ready_pool_.empty()) {
            slot.staged = std::move(ready_pool_.front());
            ready_pool_.pop_front();
            for (int k = 0; k < required_views; ++k) slot.staged.view_bytes[k] = 0;
        }
        TrimReadyQueueLocked(1);
        ready_queue_.push_back(std::move(rf));
        if (pending_focus_.valid && pending_focus_.frame_index == rf.frame_index) {
            pending_focus_.valid = false;
        }
        if (pending_periph0_.valid && pending_periph0_.frame_index == rf.frame_index) {
            pending_periph0_.valid = false;
        }
    }
    partial_decodes_.fetch_add(1, std::memory_order_relaxed);
    if (best_focus_only) {
        focus_only_decodes_.fetch_add(1, std::memory_order_relaxed);
    }
    ready_cv_.notify_one();
    decode_worker_.NotifyReadyFrame();
    return true;
}

void ClientEngine::ReceiveLoop() {
#ifdef PYROLINK_NATIVE_LINUX
    struct sched_param sp{};
    sp.sched_priority = 1;
    if (pthread_setschedparam(pthread_self(), SCHED_RR, &sp) == 0) {
        CLOG("rx: elevated to SCHED_RR priority 1");
    } else if (setpriority(PRIO_PROCESS, 0, -16) != 0 && setpriority(PRIO_PROCESS, 0, -10) != 0) {
        CLOG("rx: SCHED_RR and setpriority(-16/-10) unavailable (%s); continuing at normal priority",
             std::strerror(errno));
    }
#elif defined(__ANDROID__)
    // 1. Prefer OpenXR XR_KHR_android_thread_settings realtime elevation.
    bool rx_elevated = xr_.RegisterRealtimeThread((uint32_t)gettid());
    // 2. Also elevate via Android Process.setThreadPriority(THREAD_PRIORITY_VIDEO = -10)
    //    instead of THREAD_PRIORITY_URGENT_AUDIO (-19) so high-bitrate RX decryption does
    //    not starve Android camera/SLAM/binder threads when the native OS menu opens.
    if (SetAndroidThreadPriorityViaJni(application_vm_, -10)) {
        CLOG("rx: elevated via android.os.Process.setThreadPriority(-10)");
        rx_elevated = true;
    }
    if (!rx_elevated) {
        xr_.RegisterWorkerThread((uint32_t)gettid());
        if (setpriority(PRIO_PROCESS, 0, -10) != 0 && setpriority(PRIO_PROCESS, 0, -4) != 0) {
            CLOG("rx: fallback setpriority(-10/-4) failed: %s (%d)", std::strerror(errno), errno);
        }
    }
#else
    if (setpriority(PRIO_PROCESS, 0, -16) != 0 && setpriority(PRIO_PROCESS, 0, -10) != 0) {
        CLOG("rx: setpriority(-16/-10) failed: %s (%d)", std::strerror(errno), errno);
    }
#endif
    CLOG("crypto: libsodium aes256gcm_hw=%d", crypto_aead_aes256gcm_is_available());
    const int required_views = (layout_ == kLayoutFoveated) ? 4 : 1;
    constexpr int kRxBatch = 64;
    const size_t kDatagramBufSize = use_usb_tcp_
        ? kMaxFramedTcpDatagramSize
        : (kDatagramHeaderSize + kMaxPayloadSize + kTagSize);
    std::vector<uint8_t> rx_slab((size_t)kRxBatch * kDatagramBufSize);
    // Reusable plaintext fallback buffer sized for 48 KB Direct USB TCP super-frames
    // (replaces the 1436-byte stack_plaintext array that overflowed on frame 1).
    std::vector<uint8_t> fallback_plaintext(kDatagramBufSize);
    sockaddr_in rx_addrs[kRxBatch]{};
    iovec rx_iov[kRxBatch]{};
    mmsghdr rx_msgs[kRxBatch]{};
#ifdef SCM_TIMESTAMPNS
    constexpr size_t kRxCtlSpace = CMSG_SPACE(sizeof(timespec));
    alignas(cmsghdr) uint8_t rx_ctl[kRxBatch][kRxCtlSpace]{};
#endif
    for (int b = 0; b < kRxBatch; b++) {
        rx_iov[b].iov_base = rx_slab.data() + (size_t)b * kDatagramBufSize;
        rx_iov[b].iov_len = kDatagramBufSize;
        rx_msgs[b].msg_hdr.msg_name = &rx_addrs[b];
        rx_msgs[b].msg_hdr.msg_namelen = sizeof(sockaddr_in);
        rx_msgs[b].msg_hdr.msg_iov = &rx_iov[b];
        rx_msgs[b].msg_hdr.msg_iovlen = 1;
#ifdef SCM_TIMESTAMPNS
        rx_msgs[b].msg_hdr.msg_control = rx_ctl[b];
        rx_msgs[b].msg_hdr.msg_controllen = kRxCtlSpace;
#endif
    }

    while (!stop_requested_.load() && running_.load()) {
        pollfd pfds[3]{};
        nfds_t nfds = 0;
        int video_pfd = -1;
        int ctrl_pfd = -1;
        int wake_pfd = -1;
        if (use_usb_tcp_) {
            if (usb_tcp_.IsOpen()) {
                video_pfd = static_cast<int>(nfds);
                pfds[nfds++] = {usb_tcp_.NativeFd(), POLLIN, 0};
            }
            if (usb_ctrl_tcp_.IsOpen()) {
                ctrl_pfd = static_cast<int>(nfds);
                pfds[nfds++] = {usb_ctrl_tcp_.NativeFd(), POLLIN, 0};
            }
        } else {
            video_pfd = static_cast<int>(nfds);
            pfds[nfds++] = {sock_, POLLIN, 0};
        }
        if (partial_wake_fd_ >= 0) {
            wake_pfd = static_cast<int>(nfds);
            pfds[nfds++] = {partial_wake_fd_, POLLIN, 0};
        }
        const bool has_complete_buffered =
            use_usb_tcp_ && (usb_tcp_.HasCompleteFrame() || usb_ctrl_tcp_.HasCompleteFrame());
        const int poll_timeout_ms = has_complete_buffered ? 0 : 20;
        const int pr = (nfds > 0) ? poll(pfds, nfds, poll_timeout_ms) : 0;
        if (pr <= 0 && !has_complete_buffered) continue;

        if (wake_pfd >= 0 && (pfds[wake_pfd].revents & POLLIN) != 0) {
            uint64_t val = 0;
            while (read(partial_wake_fd_, &val, sizeof(val)) > 0) {}
        }

        const bool video_ready =
            (video_pfd >= 0 && (pfds[video_pfd].revents & (POLLIN | POLLHUP | POLLERR)) != 0) ||
            (use_usb_tcp_ && usb_tcp_.HasCompleteFrame());
        const bool ctrl_ready =
            use_usb_tcp_ && usb_ctrl_tcp_.IsOpen() &&
            ((ctrl_pfd >= 0 && (pfds[ctrl_pfd].revents & (POLLIN | POLLHUP | POLLERR)) != 0) ||
             usb_ctrl_tcp_.HasCompleteFrame());

        if (video_ready || ctrl_ready) {
        for (int drained = 0; drained < 2048; ) {
            if (stop_requested_.load() || !running_.load()) return;

            int got = 0;
            if (use_usb_tcp_) {
                static constexpr int kTcpRxBatch = 8;
                const int max_batch = kTcpRxBatch;
                if (usb_ctrl_tcp_.IsOpen()) {
                    for (int b = 0; b < max_batch && got < max_batch; b++) {
                        const int r = usb_ctrl_tcp_.RecvDatagram(
                            rx_slab.data() + (size_t)got * kDatagramBufSize, kDatagramBufSize, 0);
                        if (r < 0) {
                            CLOG("usb ctrl tcp: control channel closed; falling back to video port");
                            usb_ctrl_tcp_.Close();
                            break;
                        }
                        if (r == 0) break;
                        rx_msgs[got].msg_len = (unsigned int)r;
                        rx_addrs[got] = peer_;
                        got++;
                    }
                }
                for (int b = 0; b < max_batch && got < max_batch; b++) {
                    const int r = usb_tcp_.RecvDatagram(
                        rx_slab.data() + (size_t)got * kDatagramBufSize, kDatagramBufSize, 0);
                    if (r < 0) {
                        if (got > 0) {
                            // Process already-read control messages (e.g. RCON/BYE) in this batch
                            // before exiting on video TCP EOF.
                            break;
                        }
                        CLOG("%s tcp: connection closed by peer; exiting session",
                             is_wired_ethernet_ ? "ethernet" : "usb");
                        {
                            std::lock_guard<std::mutex> lk(exit_mutex_);
                            if (exit_error_.empty()) {
                                exit_error_ = is_wired_ethernet_
                                    ? "disconnected: Ethernet TCP connection closed"
                                    : "disconnected: USB connection closed";
                            }
                        }
                        running_.store(false);
                        return;
                    }
                    if (r == 0) break;
                    rx_msgs[got].msg_len = (unsigned int)r;
                    rx_addrs[got] = peer_;
                    got++;
                }
            } else {
                for (int b = 0; b < kRxBatch; b++) {
                    rx_msgs[b].msg_hdr.msg_namelen = sizeof(sockaddr_in);
#ifdef SCM_TIMESTAMPNS
                    rx_msgs[b].msg_hdr.msg_control = rx_ctl[b];
                    rx_msgs[b].msg_hdr.msg_controllen = kRxCtlSpace;
#endif
                }
                got = recvmmsg(sock_, rx_msgs, kRxBatch, MSG_DONTWAIT, nullptr);
            }
            if (got <= 0) break;
            drained += got;
            const double batch_now_ms = NowMs();
            rx_last_any_ms_.store(batch_now_ms, std::memory_order_relaxed);
#ifdef SCM_TIMESTAMPNS
            timespec batch_u_ts{};
            clock_gettime(CLOCK_REALTIME, &batch_u_ts);
            const int64_t batch_u_rt_ns = int64_t(batch_u_ts.tv_sec) * 1000000000LL + int64_t(batch_u_ts.tv_nsec);
#endif

            for (int m = 0; m < got; m++) {
                if (stop_requested_.load() || !running_.load()) return;
                const ssize_t n = (ssize_t)rx_msgs[m].msg_len;
                if (n <= 0) continue;
                int64_t pkt_k_rt_ns = 0;
                bool pkt_has_k = false;
#ifdef SCM_TIMESTAMPNS
                if (!use_usb_tcp_) {
                    for (cmsghdr* c = CMSG_FIRSTHDR(&rx_msgs[m].msg_hdr); c != nullptr;
                         c = CMSG_NXTHDR(&rx_msgs[m].msg_hdr, c)) {
                        if (c->cmsg_level == SOL_SOCKET && c->cmsg_type == SCM_TIMESTAMPNS &&
                            c->cmsg_len >= CMSG_LEN(sizeof(timespec))) {
                            timespec kts{};
                            memcpy(&kts, CMSG_DATA(c), sizeof(kts));
                            pkt_k_rt_ns = int64_t(kts.tv_sec) * 1000000000LL + int64_t(kts.tv_nsec);
                            pkt_has_k = true;
                            break;
                        }
                    }
                    host_lag_.Record(pkt_has_k, pkt_has_k ? (batch_u_rt_ns - pkt_k_rt_ns) : 0);
                }
#endif
                const uint8_t* buffer = rx_slab.data() + (size_t)m * kDatagramBufSize;
                const sockaddr_in& from = rx_addrs[m];
                // Learn or migrate the streamer UDP video endpoint on ANY authenticated datagram
                // (Control, Ping, Audio, or Video) so poses start immediately even when SteamVR
                // is in standby and only Control packets (LOGL/SHRP) arrive after reconnect.
                auto adopt_udp_peer = [&]() {
                    if (use_usb_tcp_) return;
                    if (video_peer_known_.load() &&
                        from.sin_port == peer_.sin_port &&
                        from.sin_addr.s_addr == peer_.sin_addr.s_addr) {
                        return;
                    }
                    std::lock_guard<std::mutex> lk(ready_mutex_);
                    const bool first_peer = !video_peer_known_.load();
                    peer_ = from;
                    if (first_peer) {
                        feedback_.SetUsbTransport(use_usb_tcp_ || is_wired_ethernet_);
                        tracking_.Init(sock_, peer_, keys_, nullptr);
                        video_peer_known_.store(true);
                    } else {
                        tracking_.UpdatePeerAddress(peer_);
                    }
                    char addr[INET_ADDRSTRLEN] = {};
                    inet_ntop(AF_INET, &from.sin_addr, addr, sizeof(addr));
                    CLOG("tracking: streamer video endpoint %s:%u (%s)",
                         addr, (unsigned)ntohs(from.sin_port),
                         first_peer ? "poses go here, not the handshake port" : "migrated authenticated peer");
                };

            DatagramHeader header;
            if (!DatagramHeader::TryRead(buffer, (size_t)n, header)) { rx_rejected_++; continue; }
            if (header.channel == Channel::Control) {
                rx_ctrl_pkts_.fetch_add(1, std::memory_order_relaxed);
                const size_t payload_len = (size_t)n - kDatagramHeaderSize;
                uint8_t plaintext[kMaxPayloadSize + 16];
                size_t plaintext_len = 0;
                uint32_t ctrl_epoch = 0;
                if (payload_len >= kTagSize && (payload_len - kTagSize) <= sizeof(plaintext) &&
                    OpenDatagramRawAadWithEpoch(keys_, buffer, header, buffer + kDatagramHeaderSize, payload_len,
                                                plaintext, plaintext_len, &ctrl_epoch)) {
                    if (!control_replay_window_.TryAccept(ctrl_epoch, header.sequence)) {
                        rx_rejected_++;
                        continue;
                    }
                    adopt_udp_peer();
                    if (plaintext_len >= 4 && memcmp(plaintext, "RCON", 4) == 0) {
                        CLOG("received RCON from streamer; exiting session for clean reconnect");
                        reconnect_requested_.store(true, std::memory_order_release);
                        clean_bye_received_.store(false);
                        running_.store(false);
                        ready_cv_.notify_all();
                        return;
                    }
                    if (plaintext_len >= 3 && memcmp(plaintext, "BYE", 3) == 0) {
                        CLOG("received BYE from streamer; exiting session");
                        clean_bye_received_.store(true);
                        {
                            std::lock_guard<std::mutex> lk(exit_mutex_);
                            exit_error_ = "disconnected: SteamVR / streamer closed";
                        }
                        running_.store(false);
                        return;
                    }
                    if (plaintext_len >= 6 && memcmp(plaintext, "HUDO", 4) == 0) {
                        hud_.OnRemoteHudPacket(plaintext, plaintext_len, presenter_);
                    } else if (plaintext_len >= 6 && memcmp(plaintext, "LOGL", 4) == 0) {
                        ApplyRemoteLogLevel(plaintext[4] != 0, plaintext[5]);
                    } else if (plaintext_len >= 6 && memcmp(plaintext, "SHRP", 4) == 0) {
                        EnqueueRemoteSharpnessOptions(plaintext[4], plaintext[5]);
                    } else if (plaintext_len >= 6 && memcmp(plaintext, "REPR", 4) == 0) {
                        PendingReprojectionConfig cfg{};
                        cfg.active = (plaintext[4] != 0);
                        cfg.backend = (plaintext[5] <= 3) ? static_cast<ReprojectionBackend>(plaintext[5]) : ReprojectionBackend::Auto;
                        {
                            std::lock_guard<std::mutex> lk(remote_config_mutex_);
                            pending_reproj_config_ = cfg;
                            has_pending_reproj_config_ = true;
                        }
                    } else if (plaintext_len >= 6 && memcmp(plaintext, "HNDP", 4) == 0) {
                        const HandTrackingMode mode = (plaintext[4] <= 3)
                            ? static_cast<HandTrackingMode>(plaintext[4])
                            : HandTrackingMode::Off;
                        {
                            std::lock_guard<std::mutex> lk(remote_config_mutex_);
                            pending_hand_tracking_mode_ = mode;
                            has_pending_hand_tracking_mode_ = true;
                        }
                    } else if (plaintext_len >= 8 && memcmp(plaintext, "CODC", 4) == 0) {
                        const uint8_t req_codec = plaintext[4];
                        const uint16_t seq = static_cast<uint16_t>(plaintext[6]) |
                                             (static_cast<uint16_t>(plaintext[7]) << 8);
                        if (seq != 0 && seq != last_codec_seq_ && req_codec <= static_cast<uint8_t>(VideoCodecId::HybridHevcPyroWave)) {
                            last_codec_seq_ = seq;
                            if (req_codec == static_cast<uint8_t>(active_codec_id_)) {
                                // Already running this codec (negotiated via handshake 'COD1').
                                continue;
                            }
                            const VideoCodecId req_id = static_cast<VideoCodecId>(req_codec);
                            pending_codec_id_.store(req_codec, std::memory_order_release);
                            active_codec_is_inter_frame_.store(IsInterFrameCodec(req_id), std::memory_order_relaxed);
                            active_codec_is_hybrid_.store(IsHybridCodec(req_id), std::memory_order_relaxed);
                            codec_switch_pending_.store(true, std::memory_order_release);
                            ready_cv_.notify_all();
                            decode_worker_.NotifyReadyFrame();
                            CLOG("codec: received live switch command -> codec=%u (seq=%u)",
                                 (unsigned)req_codec, (unsigned)seq);
                        }
                    } else if (plaintext_len >= 8 && memcmp(plaintext, "LOGR", 4) == 0) {
                        HandleLogRequest(plaintext, plaintext_len);
                    } else if (plaintext_len >= 8 && memcmp(plaintext, "CLAK", 4) == 0) {
                        HandleLogAck(plaintext, plaintext_len);
                    } else if (plaintext_len >= 72 && memcmp(plaintext, "STAT", 4) == 0) {
                        hud_.OnRemoteStatPacket(plaintext, plaintext_len, presenter_);
                        ApplyRemoteLogLevel((plaintext[18] & (1u << 4)) != 0, plaintext[23]);
                    } else if (plaintext_len > 4 && memcmp(plaintext, "PLCM", 4) == 0) {
                        const uint8_t* fb = plaintext + 4;
                        const size_t fb_len = plaintext_len - 4;
                        flatbuffers::Verifier v(fb, fb_len);
                        if (v.VerifyBuffer<PyrolinkVR::Protocol::ControlMessage>(nullptr)) {
                            const auto* msg = flatbuffers::GetRoot<PyrolinkVR::Protocol::ControlMessage>(fb);
                            if (msg && msg->payload_type() == PyrolinkVR::Protocol::ControlPayload::HapticPulse) {
                                if (const auto* hp = msg->payload_as_HapticPulse()) {
                                    const int hand =
                                        (hp->hand() == PyrolinkVR::Protocol::TrackingSource::RightController) ? 1 :
                                        (hp->hand() == PyrolinkVR::Protocol::TrackingSource::LeftController ? 0 : -1);
                                    if (hand >= 0) {
                                        std::lock_guard<std::mutex> hlk(haptic_mutex_);
                                        pending_haptics_[hand] = {
                                            true, hp->duration_s(), hp->frequency_hz(), hp->amplitude()
                                        };
                                    }
                                }
                            }
                        }
                    }
                }
                continue;
            }
            if (header.channel == Channel::Ping) {
                const size_t payload_len = (size_t)n - kDatagramHeaderSize;
                uint8_t plaintext[64 + 16];
                size_t plaintext_len = 0;
                if (payload_len <= sizeof(plaintext) &&
                    OpenDatagramRawAadWithEpoch(keys_, buffer, header, buffer + kDatagramHeaderSize, payload_len,
                                                plaintext, plaintext_len) &&
                    plaintext_len >= 8) {
                    adopt_udp_peer();
                    uint64_t sent_us = 0;
                    std::memcpy(&sent_us, plaintext, 8);
                    const uint64_t now_us = (uint64_t)std::chrono::duration_cast<std::chrono::microseconds>(
                        std::chrono::steady_clock::now().time_since_epoch()).count();
                    if (now_us >= sent_us) {
                        const double rtt = double(now_us - sent_us) * 0.001;
                        if (rtt >= 0.0 && rtt < 500.0) {
                            const double prev = ping_rtt_ms_.load(std::memory_order_relaxed);
                            const double ema = (prev <= 0.0) ? rtt : (prev * 0.75 + rtt * 0.25);
                            ping_rtt_ms_.store(ema, std::memory_order_relaxed);
                            // W2: Avoid seeding ping floor during lobby->stream startup burst (first 2 s),
                            // snap down immediately on any lower sample, and creep upward gently only when
                            // samples sit persistently above the floor so unloaded path RTT stays honest.
                            const double started_ms = stream_started_ms_.load(std::memory_order_relaxed);
                            if (started_ms > 0.0 && (NowMs() - started_ms) >= 2000.0) {
                                const double cur_min = ping_min_rtt_ms_.load(std::memory_order_relaxed);
                                const double next_min = (cur_min <= 0.0 || rtt < cur_min)
                                    ? rtt
                                    : (rtt > cur_min + 0.5
                                        ? (cur_min + std::min(0.015, (rtt - cur_min) * 0.005))
                                        : cur_min);
                                ping_min_rtt_ms_.store(next_min, std::memory_order_relaxed);
                            }
                        }
                    }
                }
                continue;
            }
            if (header.channel == Channel::Audio) {
                rx_audio_pkts_.fetch_add(1, std::memory_order_relaxed);
                const size_t payload_len = (size_t)n - kDatagramHeaderSize;
                uint8_t plaintext[kMaxPayloadSize];
                size_t plaintext_len = 0;
                if (payload_len >= kTagSize && (payload_len - kTagSize) <= sizeof(plaintext) &&
                    OpenDatagramRawAadWithEpoch(keys_, buffer, header, buffer + kDatagramHeaderSize, payload_len,
                                                plaintext, plaintext_len) &&
                    plaintext_len > 8) {
                    adopt_udp_peer();
                    const uint32_t sample_rate =
                        uint32_t(plaintext[0]) | (uint32_t(plaintext[1]) << 8) |
                        (uint32_t(plaintext[2]) << 16) | (uint32_t(plaintext[3]) << 24);
                    const int channels = int(uint16_t(plaintext[4]) | (uint16_t(plaintext[5]) << 8));
                    if (channels > 0 && !vortex_sfx_active_.load(std::memory_order_acquire)) {
                        const size_t frame_bytes = (size_t)channels * sizeof(int16_t);
                        const size_t frame_count = (plaintext_len - 8) / frame_bytes;
                        audio_.PushPcm(reinterpret_cast<const int16_t*>(plaintext + 8),
                                       frame_count, (int)sample_rate, channels);
                    }
                } else {
                    rx_rejected_++;
                }
                continue;
            }
            if (header.channel != Channel::Video) continue;

            const size_t payload_len = (size_t)n - kDatagramHeaderSize;
            const bool pkt_single_warped = (header.view_index == kViewIndexSingleWarpedStereo);
            const int v = pkt_single_warped ? 0 : ((layout_ == kLayoutFoveated) ? (header.view_index & 3) : 0);
            const bool is_parity = (header.flags & kFlagParity) != 0;
            const uint16_t view_fec_group = (header.flags & kFlagFecBurst) != 0
                ? FrameAssembler::kBurstFecGroupSize
                : FrameAssembler::kFecGroupSize;
            int slot_idx = -1;
            for (int s = 0; s < kAssemblerSlots; s++) {
                if (slots_[s].frame_index == header.frame_index) {
                    slot_idx = s;
                    break;
                }
            }
            if (slot_idx >= 0 && (slots_[slot_idx].completed || slots_[slot_idx].view_copied[v])) {
                rx_completed_skips_.fetch_add(1, std::memory_order_relaxed);
                continue;
            }
            if (slot_idx < 0 && retired_frames_.Contains(header.frame_index)) {
                rx_retired_skips_.fetch_add(1, std::memory_order_relaxed);
                continue;
            }
            {
                const uint32_t cur_dec = decoded_frame_.load(std::memory_order_relaxed);
                const uint32_t hdr_id = header.frame_index & 0x00FFFFFFu;
                const uint32_t dec_id = cur_dec & 0x00FFFFFFu;
                const int32_t delta = int32_t((hdr_id - dec_id) << 8) >> 8;
                if (cur_dec == UINT32_MAX || (delta >= -64 && delta <= 64)) {
                    rx_last_frame_idx_.store(header.frame_index, std::memory_order_relaxed);
                }
            }

            size_t plaintext_len = 0;
            uint8_t* direct_dst = nullptr;
            if (slot_idx >= 0 && slots_[slot_idx].views[v].fragment_count() > 0 && payload_len >= kTagSize) {
                direct_dst = slots_[slot_idx].views[v].PrepareDirectSlot(
                    is_parity, header.fragment_index, payload_len - kTagSize);
            }
            const uint32_t prev_rx_epoch = keys_.recv_epoch_;
            if (!OpenDatagramRawAadWithEpoch(keys_, buffer, header, buffer + kDatagramHeaderSize, payload_len,
                                             direct_dst ? direct_dst : fallback_plaintext.data(), plaintext_len)) {
                rx_rejected_++;
                continue;
            }
            if (keys_.recv_epoch_ != prev_rx_epoch) {
                CLOG("crypto: rotated receive key epoch %u -> %u", prev_rx_epoch, keys_.recv_epoch_);
            }
            adopt_udp_peer();
            rx_datagrams_++;
            const double pkt_now_ms = batch_now_ms;
            last_video_ms_.store(pkt_now_ms);
            const double rx_period_ms = xr_.refresh_hz() > 0.0f ? (1000.0 / double(xr_.refresh_hz())) : 12.5;
            for (int s = 0; s < kAssemblerSlots; s++) {
                if (slots_[s].frame_index != UINT32_MAX && !slots_[s].completed &&
                    IsAssemblerSlotExpired(slots_[s].first_pkt_ms, pkt_now_ms, rx_period_ms)) {
                    const bool is_target = (s == slot_idx);
                    RetireIncompleteAssemblerSlot(slots_[s], required_views, /*expired=*/true);
                    if (is_target) {
                        slot_idx = -1;
                    }
                }
            }
            if (slot_idx < 0 && retired_frames_.Contains(header.frame_index)) {
                rx_retired_skips_.fetch_add(1, std::memory_order_relaxed);
                continue;
            }

            if (slot_idx < 0) {
                // Pick any completed/empty slot first, else evict the oldest incomplete slot.
                int best = 0;
                for (int s = 0; s < kAssemblerSlots; s++) {
                    if (slots_[s].frame_index == UINT32_MAX || slots_[s].completed) {
                        best = s;
                        break;
                    }
                    if (slots_[s].seq_order < slots_[best].seq_order) {
                        best = s;
                    }
                }
                if (slots_[best].frame_index != UINT32_MAX && !slots_[best].completed) {
                    RetireIncompleteAssemblerSlot(slots_[best], required_views, /*expired=*/false);
                }
                for (int k = 0; k < required_views; k++) {
                    slots_[best].views[k].Reset(
                        header.frame_index,
                        (k == v) ? header.fragment_count : 0,
                        (k == v) ? view_fec_group : FrameAssembler::kFecGroupSize,
                        use_usb_tcp_ ? kMaxFramedTcpPayloadSize : (size_t)kMaxPayloadSize);
                    slots_[best].view_copied[k] = false;
                    slots_[best].staged.view_bytes[k] = 0;
                }
                slots_[best].frame_index = header.frame_index;
                slots_[best].seq_order = ++next_slot_seq_;
                slots_[best].first_pkt_ms = pkt_now_ms;
                slots_[best].first_focus_pkt_ms = (layout_ == kLayoutFoveated && v >= 2) ? pkt_now_ms : 0.0;
                slots_[best].first_periph_pkt_ms = (layout_ == kLayoutFoveated && v < 2) ? pkt_now_ms : 0.0;
                slots_[best].last_pkt_ms = pkt_now_ms;
                slots_[best].last_pkt_k_ns = pkt_has_k ? pkt_k_rt_ns : 0;
                slots_[best].focus_ready_ms = 0.0;
                slots_[best].max_pkt_gap_ms = 0.0;
                slots_[best].fec_repairs = 0;
                slots_[best].completed = false;
                slots_[best].focus_staged = false;
                slots_[best].periph0_staged = false;
                slots_[best].is_single_warped = pkt_single_warped;
                slot_idx = best;
            } else {
                if (layout_ == kLayoutFoveated) {
                    if (v >= 2 && slots_[slot_idx].first_focus_pkt_ms <= 0.0) {
                        slots_[slot_idx].first_focus_pkt_ms = pkt_now_ms;
                    } else if (v < 2 && slots_[slot_idx].first_periph_pkt_ms <= 0.0) {
                        slots_[slot_idx].first_periph_pkt_ms = pkt_now_ms;
                    }
                }
                double pkt_gap = -1.0;
                if (pkt_has_k && slots_[slot_idx].last_pkt_k_ns > 0 && pkt_k_rt_ns > slots_[slot_idx].last_pkt_k_ns) {
                    pkt_gap = double(pkt_k_rt_ns - slots_[slot_idx].last_pkt_k_ns) * 1e-6;
                } else if (slots_[slot_idx].last_pkt_ms > 0.0 && pkt_now_ms > slots_[slot_idx].last_pkt_ms) {
                    pkt_gap = pkt_now_ms - slots_[slot_idx].last_pkt_ms;
                }
                if (pkt_gap > 0.0) {
                    if (pkt_gap > slots_[slot_idx].max_pkt_gap_ms) {
                        slots_[slot_idx].max_pkt_gap_ms = pkt_gap;
                    }
                    const double p_ms = wifi_period_ms_.load(std::memory_order_relaxed);
                    if (pkt_gap >= 4.0) wifi_gap_hist_[0].fetch_add(1, std::memory_order_relaxed);
                    if (pkt_gap >= p_ms * 0.58) wifi_gap_hist_[1].fetch_add(1, std::memory_order_relaxed);
                    if (pkt_gap >= p_ms * 0.72) wifi_gap_hist_[2].fetch_add(1, std::memory_order_relaxed);
                    if (pkt_gap >= p_ms) wifi_gap_hist_[3].fetch_add(1, std::memory_order_relaxed);
                }
                slots_[slot_idx].last_pkt_ms = pkt_now_ms;
                if (pkt_has_k) slots_[slot_idx].last_pkt_k_ns = pkt_k_rt_ns;
                if (slots_[slot_idx].views[v].fragment_count() == 0) {
                    slots_[slot_idx].views[v].Reset(
                        header.frame_index, header.fragment_count, view_fec_group,
                        use_usb_tcp_ ? kMaxFramedTcpPayloadSize : (size_t)kMaxPayloadSize);
                    slots_[slot_idx].view_copied[v] = false;
                    slots_[slot_idx].staged.view_bytes[v] = 0;
                }
            }

            AssemblerSlot& slot = slots_[slot_idx];
            const int slot_req_views = slot.is_single_warped ? 1 : required_views;
            const bool slot_hybrid = (!slot.is_single_warped && layout_ == kLayoutFoveated && required_views == 4 &&
                                      active_codec_is_hybrid_.load(std::memory_order_relaxed));
            bool all_complete_before = true;
            for (int k = 0; k < slot_req_views; k++) {
                if (slot_hybrid && k == 1) continue;
                if (!slot.view_copied[k] && !slot.views[k].IsComplete()) { all_complete_before = false; break; }
            }
            const uint32_t repairs_before = slot.views[v].fec_repairs();
            if (direct_dst) {
                if (is_parity) slot.views[v].CommitDirectParity(header.fragment_index, plaintext_len);
                else slot.views[v].CommitDirectData(header.fragment_index, plaintext_len);
            } else {
                if (is_parity) slot.views[v].AddParity(header.fragment_index, fallback_plaintext.data(), plaintext_len);
                else slot.views[v].Add(header.fragment_index, fallback_plaintext.data(), plaintext_len);
            }
            const uint32_t repairs_after = slot.views[v].fec_repairs();
            if (repairs_after > repairs_before) {
                const uint32_t delta = repairs_after - repairs_before;
                slot.fec_repairs += delta;
                fec_repairs_total_ += delta;
            }
            auto extract_view = [&](int view_idx) {
                auto& dst_vec = EnsureWritableViewBuf(slot.staged.views[view_idx]);
                if (!slot.views[view_idx].TakeContiguous(dst_vec, slot.staged.view_bytes[view_idx])) {
                    const size_t total = slot.views[view_idx].ReceivedBytes();
                    dst_vec.resize(total);
                    slot.views[view_idx].CopyTo(dst_vec.data());
                    slot.staged.view_bytes[view_idx] = total;
                }
                slot.view_copied[view_idx] = true;
            };
            if (!slot.view_copied[v] && slot.views[v].IsComplete()) {
                extract_view(v);
            }
            bool all_complete_after = true;
            for (int k = 0; k < slot_req_views; k++) {
                if (slot_hybrid && k == 1) continue;
                if (!slot.view_copied[k] && !slot.views[k].IsComplete()) { all_complete_after = false; break; }
            }
            // Overlapped foveated transit -> decode: stage completed focus views [2,3] immediately
            // while peripheral views [0,1] are still arriving over Wi-Fi.
            if (!all_complete_after && !slot.is_single_warped && layout_ == kLayoutFoveated && required_views == 4 &&
                !slot.focus_staged && slot.view_copied[2] && slot.view_copied[3] &&
                slot.staged.view_bytes[2] >= (size_t)kFoveatedViewHeaderSize &&
                slot.staged.view_bytes[3] >= (size_t)kFoveatedViewHeaderSize) {
                auto read_u16 = [](const uint8_t* p) -> uint16_t { return uint16_t(p[0] | (p[1] << 8)); };
                const uint16_t raw_fw2 = read_u16(slot.staged.views[2]->data() + 8);
                const uint16_t raw_fh2 = read_u16(slot.staged.views[2]->data() + 10);
                const uint16_t raw_fw3 = read_u16(slot.staged.views[3]->data() + 8);
                const uint16_t raw_fh3 = read_u16(slot.staged.views[3]->data() + 10);
                const uint16_t fw2 = raw_fw2 & kCodedWidthMask;
                const uint16_t fw3 = raw_fw3 & kCodedWidthMask;
                const uint16_t fh2 = raw_fh2 & kCodedHeightMask;
                const uint16_t fh3 = raw_fh3 & kCodedHeightMask;
                const bool f444_2 = (raw_fh2 & kCodedHeightChroma444Flag) != 0;
                const bool f444_3 = (raw_fh3 & kCodedHeightChroma444Flag) != 0;
                const bool fcdf97_2 = (raw_fh2 & kCodedHeightCdf97Flag) != 0;
                const bool fcdf97_3 = (raw_fh3 & kCodedHeightCdf97Flag) != 0;
                const bool fskip_2 = (raw_fh2 & kCodedHeightSkipFlag) != 0;
                const bool fskip_3 = (raw_fh3 & kCodedHeightSkipFlag) != 0;
                const bool cur_focus_ycocg = presenter_.focus_ycocg();
                const bool color_ok_2 = (raw_fw2 & kCodedWidthColorFlagPresent) == 0 ||
                                        (((raw_fw2 & kCodedWidthYCoCgFlag) != 0) == cur_focus_ycocg);
                const bool color_ok_3 = (raw_fw3 & kCodedWidthColorFlagPresent) == 0 ||
                                        (((raw_fw3 & kCodedWidthYCoCgFlag) != 0) == cur_focus_ycocg);
                const bool cur_444 = chroma444_.load(std::memory_order_relaxed);
                const bool cur_cdf97 = focus_cdf97_.load(std::memory_order_relaxed);
                const auto fov_geom = LoadFoveatedGeometry();
                if (!fskip_2 && !fskip_3 && color_ok_2 && color_ok_3 &&
                    fw2 == fov_geom.focus_w && fh2 == fov_geom.focus_h &&
                    fw3 == fov_geom.focus_w && fh3 == fov_geom.focus_h &&
                    f444_2 == cur_444 && f444_3 == cur_444 &&
                    fcdf97_2 == cur_cdf97 && fcdf97_3 == cur_cdf97) {
                    slot.focus_staged = true;
                    const double now_focus_ms = NowMs();
                    slot.focus_ready_ms = now_focus_ms;
                    {
                        std::lock_guard<std::mutex> lk(ready_mutex_);
                        pending_focus_.frame_index = slot.frame_index;
                        pending_focus_.focus_ready_ms = now_focus_ms;
                        for (int f = 0; f < 2; ++f) {
                            // Zero-copy ref-counted handoff: avoids ~1 MB memcpy on RX thread.
                            pending_focus_.views[f] = slot.staged.views[2 + f];
                            pending_focus_.view_bytes[f] = slot.staged.view_bytes[2 + f];
                        }
                        pending_focus_.valid = true;
                    }
                    ready_cv_.notify_one();
                    decode_worker_.NotifyReadyFrame();
                }
            }
            // Overlapped Stage 1b: stage View 0 immediately on arrival — either Hybrid packed
            // stereo HEVC (sent first so Qualcomm Venus decodes concurrently with Focus Wi-Fi
            // transit) or pure-PyroWave periph L after Focus has staged.
            const bool can_stage_hybrid_p0 = slot_hybrid && !codec_switch_pending_.load(std::memory_order_acquire);
            if (!all_complete_after && layout_ == kLayoutFoveated && required_views == 4 &&
                (can_stage_hybrid_p0 || (slot.focus_staged && !slot.view_copied[1])) &&
                !slot.periph0_staged && slot.view_copied[0] &&
                slot.staged.view_bytes[0] >= (size_t)kFoveatedViewHeaderSize) {
                bool hybrid_oldest_slot = true;
                if (can_stage_hybrid_p0) {
                    // Never pre-push a newer Hybrid View 0 HEVC P-frame ahead of an older
                    // still-assembling frame, which would scramble MediaCodec's ref=1 DPB.
                    for (int s = 0; s < kAssemblerSlots; ++s) {
                        if (s == slot_idx) continue;
                        if (slots_[s].frame_index != UINT32_MAX && !slots_[s].completed &&
                            slots_[s].seq_order < slot.seq_order) {
                            hybrid_oldest_slot = false;
                            break;
                        }
                    }
                }
                auto read_u16 = [](const uint8_t* p) -> uint16_t { return uint16_t(p[0] | (p[1] << 8)); };
                const uint16_t raw_pw0 = read_u16(slot.staged.views[0]->data() + 8);
                const uint16_t pw0 = raw_pw0 & kCodedWidthMask;
                const uint16_t raw_ph0 = read_u16(slot.staged.views[0]->data() + 10);
                const uint16_t ph0 = raw_ph0 & kCodedHeightMask;
                const bool pskip0 = (raw_ph0 & kCodedHeightSkipFlag) != 0;
                const bool pcolor_ok = (raw_pw0 & kCodedWidthColorFlagPresent) == 0 ||
                                       (((raw_pw0 & kCodedWidthYCoCgFlag) != 0) == presenter_.ycocg());
                const auto fov_geom = LoadFoveatedGeometry();
                if (hybrid_oldest_slot && !pskip0 && pcolor_ok && pw0 == fov_geom.periph_w && ph0 == fov_geom.periph_h) {
                    bool staged_ok = false;
                    {
                        std::lock_guard<std::mutex> lk(ready_mutex_);
                        const bool can_write_p0 = !can_stage_hybrid_p0 ||
                            (ready_queue_.empty() &&
                             (!pending_periph0_.valid || slot.seq_order < pending_periph0_.seq_order));
                        if (can_write_p0) {
                            pending_periph0_.frame_index = slot.frame_index;
                            pending_periph0_.seq_order = slot.seq_order;
                            // Zero-copy ref-counted handoff: avoids full peripheral memcpy on RX thread.
                            pending_periph0_.view = slot.staged.views[0];
                            pending_periph0_.view_bytes = slot.staged.view_bytes[0];
                            pending_periph0_.valid = true;
                            staged_ok = true;
                        }
                    }
                    if (staged_ok) {
                        slot.periph0_staged = true;
                        ready_cv_.notify_one();
                        decode_worker_.NotifyReadyFrame();
                    }
                }
            }
            if (!all_complete_before && all_complete_after) {
                slot.completed = true;
                slot.focus_staged = false;
                slot.periph0_staged = false;
                retired_frames_.Add(slot.frame_index);
                for (int k = 0; k < slot_req_views; k++) {
                    if (slot_hybrid && k == 1) continue;
                    if (!slot.view_copied[k]) {
                        extract_view(k);
                    }
                }
                ReadyFrame rf = std::move(slot.staged);
                rf.frame_index = slot.frame_index;
                rf.seq_order = slot.seq_order;
                rf.ready_ms = NowMs();
                rf.is_partial = false;
                rf.focus_only = false;
                rf.single_warped = slot.is_single_warped;
                bool all_skip = (!rf.single_warped && layout_ == kLayoutFoveated && required_views == 4);
                if (all_skip) {
                    auto read_u16 = [](const uint8_t* p) -> uint16_t { return uint16_t(p[0] | (p[1] << 8)); };
                    for (int k = 0; k < required_views; k++) {
                        if (slot_hybrid && k == 1) continue;
                        if (rf.view_bytes[k] != size_t(kFoveatedViewHeaderSize) ||
                            !rf.views[k] ||
                            (read_u16(rf.views[k]->data() + 10) & kCodedHeightSkipFlag) == 0) {
                            all_skip = false;
                            break;
                        }
                    }
                }
                rf.skip_all = all_skip;
                if (rf.skip_all) {
                    ++consecutive_skip_frames_;
                    if (consecutive_skip_frames_ > kMaxConsecutiveClientSkips) {
                        if (consecutive_skip_frames_ == kMaxConsecutiveClientSkips + 1) {
                            CLOG("skip-storm guard: %u consecutive skip_all frames exceeded cap (%u); "
                                 "ignoring further skips until a full frame arrives",
                                 consecutive_skip_frames_, kMaxConsecutiveClientSkips);
                        }
                        for (int k = 0; k < required_views; k++) {
                            slot.staged.view_bytes[k] = 0;
                            slot.view_copied[k] = false;
                        }
                        continue;
                    }
                } else {
                    consecutive_skip_frames_ = 0;
                }
                last_frame_complete_ms_.store(rf.ready_ms, std::memory_order_relaxed);
                if (layout_ == kLayoutFoveated && slot.focus_ready_ms > 0.0 &&
                    slot.first_focus_pkt_ms > 0.0 && slot.first_periph_pkt_ms > 0.0 &&
                    rf.ready_ms >= slot.first_periph_pkt_ms &&
                    slot.focus_ready_ms >= slot.first_focus_pkt_ms) {
                    // Interval union of focus TX burst and peripheral TX burst avoids counting
                    // PC peripheral GPU encode idle gap between focus finish and periph start.
                    const double a1 = slot.first_focus_pkt_ms;
                    const double b1 = slot.focus_ready_ms;
                    const double a2 = slot.first_periph_pkt_ms;
                    const double b2 = rf.ready_ms;
                    rf.rx_span_ms = (a2 > b1 || a1 > b2)
                        ? ((b1 - a1) + (b2 - a2))
                        : (std::max(b1, b2) - std::min(a1, a2));
                } else {
                    rf.rx_span_ms = (slot.first_pkt_ms > 0.0 && rf.ready_ms >= slot.first_pkt_ms)
                        ? (rf.ready_ms - slot.first_pkt_ms) : 0.0;
                }
                rf.rx_focus_ms = (slot.focus_ready_ms > 0.0 && slot.first_pkt_ms > 0.0 && slot.focus_ready_ms >= slot.first_pkt_ms)
                    ? (slot.focus_ready_ms - slot.first_pkt_ms) : rf.rx_span_ms;
                rf.pkt_gap_max_ms = slot.max_pkt_gap_ms;
                rf.fec_repairs = slot.fec_repairs;
                size_t sum_bytes = 0;
                for (int k = 0; k < slot_req_views; k++) sum_bytes += rf.view_bytes[k];
                rf.frame_kb = uint32_t((sum_bytes + 512) / 1024);
                for (int k = 0; k < required_views; k++) {
                    slot.staged.view_bytes[k] = 0;
                    slot.view_copied[k] = false;
                }
                {
                    std::lock_guard<std::mutex> lk(ready_mutex_);
                    if (!ready_pool_.empty()) {
                        slot.staged = std::move(ready_pool_.front());
                        ready_pool_.pop_front();
                        for (int k = 0; k < required_views; k++) slot.staged.view_bytes[k] = 0;
                    }
                    // For intra-frame PyroWave keep FIFO depth=2 (1 queued + 1 incoming); for inter-frame
                    // H.264/HEVC/AV1 keep up to 4 queued P-frames so normal jitter never silently drops
                    // reference frames, and trigger flush + KEYR if the queue genuinely overflows.
                    const bool has_inter = active_codec_is_inter_frame_.load(std::memory_order_relaxed) ||
                                           active_codec_is_hybrid_.load(std::memory_order_relaxed);
                    const size_t rx_keep = ResolveReadyQueueKeepDepth(has_inter, 1);
                    const bool rx_evicted = TrimReadyQueueLocked(rx_keep);
                    const uint32_t pushed_frame = rf.frame_index;
                    ready_queue_.push_back(std::move(rf));
                    if (rx_evicted && has_inter) {
                        MarkInterFrameLossFromAnyThread(pushed_frame);
                    }
                    if (pending_focus_.valid && pending_focus_.frame_index == rf.frame_index) {
                        pending_focus_.valid = false;
                    }
                    if (pending_periph0_.valid && pending_periph0_.frame_index == rf.frame_index) {
                        pending_periph0_.valid = false;
                    }
                }
                ready_cv_.notify_one();
                decode_worker_.NotifyReadyFrame();
            }
            }
        }
        }
        if (partial_flush_requested_.exchange(false, std::memory_order_acq_rel)) {
            TryFlushPartialFrameLocked(required_views);
        }
    }
}

bool ClientEngine::HasReadyFrame() {
    {
        std::lock_guard<std::mutex> lk(ready_mutex_);
        if (!ready_queue_.empty()) return true;
    }
    return decode_worker_.HasDecodedFrame();
}

bool ClientEngine::TrimReadyQueueLocked(size_t max_keep) {
    bool evicted_any = false;
    while (ready_queue_.size() > max_keep) {
        ReadyFrame older = std::move(ready_queue_.front());
        ready_queue_.pop_front();
        if (ready_pool_.size() < 4) ready_pool_.push_back(std::move(older));
        frames_skipped_newer_++;
        evicted_any = true;
    }
    return evicted_any;
}

bool ClientEngine::PickReadyFrame(double wait_ms, int required_views, uint32_t skip_focus_frame_index,
                                  uint32_t& out_frame_index, DecodeWorker::ReadyMeta& out_meta,
                                  bool& out_had_skipped) {
    out_frame_index = UINT32_MAX;
    out_meta = {};
    out_had_skipped = false;

    std::unique_lock<std::mutex> lk(ready_mutex_);
    auto drop_already_decoded = [&]() {
        while (!ready_queue_.empty() && ready_queue_.front().frame_index == decoded_frame_) {
            ReadyFrame stale = std::move(ready_queue_.front());
            ready_queue_.pop_front();
            if (ready_pool_.size() < 4) ready_pool_.push_back(std::move(stale));
        }
    };
    auto have_desired = [&]() {
        drop_already_decoded();
        return !ready_queue_.empty();
    };
    auto have_focus_work = [&]() {
        const bool hybrid_early_p0 =
            active_codec_is_hybrid_.load(std::memory_order_relaxed) &&
            hybrid_pre_pushed_frame_.load(std::memory_order_acquire) == UINT32_MAX &&
            pending_periph0_.valid &&
            pending_periph0_.frame_index != decoded_frame_;
        return hybrid_early_p0 ||
               (pending_focus_.valid &&
                pending_focus_.frame_index != decoded_frame_ &&
                pending_focus_.frame_index != skip_focus_frame_index) ||
               (pending_periph0_.valid &&
                pending_periph0_.frame_index == skip_focus_frame_index &&
                pending_periph0_.frame_index != decoded_frame_);
    };

    if (wait_ms > 0.1 && !have_desired() && !have_focus_work()) {
        const auto wait_us = (int64_t)(wait_ms * 1000.0);
        ready_cv_.wait_for(lk, std::chrono::microseconds(wait_us), [&] {
            return have_desired() || have_focus_work() ||
                   codec_switch_pending_.load(std::memory_order_acquire) ||
                   stop_requested_.load() || !running_.load();
        });
    }
    drop_already_decoded();
    const bool has_inter = active_codec_is_inter_frame_.load(std::memory_order_relaxed) ||
                           active_codec_is_hybrid_.load(std::memory_order_relaxed);
    const size_t max_keep = ResolveReadyQueueKeepDepth(
        has_inter, ready_keep_depth_.load(std::memory_order_relaxed));
    if (TrimReadyQueueLocked(max_keep)) {
        out_had_skipped = true;
        if (has_inter) {
            MarkInterFrameLossFromAnyThread(ready_queue_.empty() ? 0u : ready_queue_.front().frame_index);
        }
    }
    if (ready_queue_.empty()) return false;

    // Deadline-aware pick: for intra-frame codecs only, skip older queued frames when enough
    // headroom remains; inter-frame P-frames (including Hybrid View 0 HEVC) must be decoded
    // in order to avoid reference drift.
    if (AllowNewestWinsFrameSkip(has_inter) && ready_queue_.size() > 1) {
        const double now_ms = NowMs();
        const double deadline_ms = display_deadline_ms_.load(std::memory_order_relaxed);
        const double projected_cost_ms = decode_cost_ema_ms_.load(std::memory_order_relaxed);
        if (ready_queue_.back().skip_all ||
            ShouldPreferNewestReadyFrame(now_ms, deadline_ms, projected_cost_ms)) {
            if (TrimReadyQueueLocked(1)) {
                out_had_skipped = true;
            }
        }
    }

    ReadyFrame front = std::move(ready_queue_.front());
    ready_queue_.pop_front();
    out_frame_index = front.frame_index;
    decode_frame_seq_order_ = front.seq_order;
    out_meta.ready_ms = front.ready_ms;
    out_meta.rx_span_ms = front.rx_span_ms;
    out_meta.rx_focus_ms = front.rx_focus_ms;
    out_meta.pkt_gap_max_ms = front.pkt_gap_max_ms;
    out_meta.fec_repairs = front.fec_repairs;
    out_meta.frame_kb = front.frame_kb;
    out_meta.focus_only = front.focus_only;
    out_meta.skip_all = front.skip_all;
    out_meta.single_warped = front.single_warped;
    decode_frame_is_single_warped_ = front.single_warped;
    decode_view_is_partial_ = front.is_partial;
    if (front.skip_all) {
        if (active_codec_is_hybrid_.load(std::memory_order_relaxed)) {
            hybrid_periph_guard_.AdvanceOverSkippedFrame(front.seq_order);
        }
        skip_frames_honored_.fetch_add(1, std::memory_order_relaxed);
        if (ready_pool_.size() < 4) ready_pool_.push_back(std::move(front));
        return true;
    }
    if (front.focus_only && required_views == 4) {
        focus_decode_is_partial_ = front.is_partial;
        for (int f = 0; f < 2; ++f) {
            focus_decode_views_[f].swap(front.views[2 + f]);
            focus_decode_view_bytes_[f] = front.view_bytes[2 + f];
        }
    }
    const int copy_views = front.single_warped ? 1 : required_views;
    for (int v = 0; v < copy_views; v++) {
        decode_views_[v].swap(front.views[v]);
        decode_view_bytes_[v] = front.view_bytes[v];
    }
    if (ready_pool_.size() < 4) ready_pool_.push_back(std::move(front));
    return true;
}

bool ClientEngine::PickPendingFocus(uint32_t& out_frame_index, double& out_focus_ready_ms) {
    out_frame_index = UINT32_MAX;
    out_focus_ready_ms = 0.0;
    std::lock_guard<std::mutex> lk(ready_mutex_);
    if (!pending_focus_.valid || pending_focus_.frame_index == decoded_frame_) {
        return false;
    }
    // Guard Stage-1 overlapped Focus pre-decode against any pending extent, chroma, wavelet,
    // or YCoCg color-space change so NeedsFoveatedResize() always reconfigures pipelines first.
    if (pending_focus_.view_bytes[0] < (size_t)kFoveatedViewHeaderSize ||
        pending_focus_.view_bytes[1] < (size_t)kFoveatedViewHeaderSize) {
        pending_focus_.valid = false;
        return false;
    }
    auto read_u16 = [](const uint8_t* p) -> uint16_t { return uint16_t(p[0] | (p[1] << 8)); };
    const bool cur_444 = chroma444_.load(std::memory_order_relaxed);
    const bool cur_cdf97 = focus_cdf97_.load(std::memory_order_relaxed);
    const bool cur_focus_ycocg = presenter_.focus_ycocg();
    for (int f = 0; f < 2; ++f) {
        if (!pending_focus_.views[f]) {
            pending_focus_.valid = false;
            return false;
        }
        const uint16_t raw_cw = read_u16(pending_focus_.views[f]->data() + 8);
        const uint16_t raw_ch = read_u16(pending_focus_.views[f]->data() + 10);
        const uint16_t cw = raw_cw & kCodedWidthMask;
        const uint16_t ch = raw_ch & kCodedHeightMask;
        const bool want_444 = (raw_ch & kCodedHeightChroma444Flag) != 0;
        const bool want_cdf97 = (raw_ch & kCodedHeightCdf97Flag) != 0;
        const bool want_skip = (raw_ch & kCodedHeightSkipFlag) != 0;
        const bool color_mismatch = (raw_cw & kCodedWidthColorFlagPresent) != 0 &&
                                    (((raw_cw & kCodedWidthYCoCgFlag) != 0) != cur_focus_ycocg);
        if (want_skip || cw != focus_w_ || ch != focus_h_ ||
            want_444 != cur_444 || want_cdf97 != cur_cdf97 || color_mismatch) {
            pending_focus_.valid = false;
            return false;
        }
    }
    out_frame_index = pending_focus_.frame_index;
    out_focus_ready_ms = pending_focus_.focus_ready_ms;
    focus_decode_is_partial_ = false;
    for (int f = 0; f < 2; ++f) {
        focus_decode_views_[f].swap(pending_focus_.views[f]);
        pending_focus_.views[f].reset();
        focus_decode_view_bytes_[f] = pending_focus_.view_bytes[f];
        pending_focus_.view_bytes[f] = 0;
    }
    pending_focus_.valid = false;
    return true;
}

bool ClientEngine::PickPendingPeriph0(uint32_t expected_frame_index) {
    std::lock_guard<std::mutex> lk(ready_mutex_);
    if (!pending_periph0_.valid || pending_periph0_.frame_index != expected_frame_index ||
        pending_periph0_.frame_index == decoded_frame_ || !pending_periph0_.view) {
        return false;
    }
    periph0_decode_view_.swap(pending_periph0_.view);
    pending_periph0_.view.reset();
    periph0_decode_view_bytes_ = pending_periph0_.view_bytes;
    pending_periph0_.view_bytes = 0;
    pending_periph0_.valid = false;
    return true;
}

bool ClientEngine::PushPendingHybridPeriph(uint32_t& out_frame_index) {
    AssertCodecThread("PushPendingHybridPeriph");
    out_frame_index = UINT32_MAX;
    if (active_codec_id_ != VideoCodecId::HybridHevcPyroWave || !decoder_backend_ ||
        !hybrid_periph_active_ || codec_switch_pending_.load(std::memory_order_acquire)) {
        return false;
    }
    // Keep at most 1 early-pushed View 0 in flight (matching MediaCodec's single expected PTS)
    // and never push ahead of an older complete frame still waiting in ready_queue_.
    if (hybrid_periph_guard_.HasPrePushInFlight() ||
        hybrid_pre_pushed_frame_.load(std::memory_order_acquire) != UINT32_MAX) {
        return false;
    }
    uint32_t fidx = UINT32_MAX;
    uint64_t fseq = 0;
    SharedViewBuf view_buf;
    size_t view_bytes = 0;
    {
        std::lock_guard<std::mutex> lk(ready_mutex_);
        if (!ready_queue_.empty() || !pending_periph0_.valid || !pending_periph0_.view ||
            pending_periph0_.frame_index == decoded_frame_) {
            return false;
        }
        fidx = pending_periph0_.frame_index;
        fseq = pending_periph0_.seq_order;
        view_buf = pending_periph0_.view;
        view_bytes = pending_periph0_.view_bytes;
        pending_periph0_.view.reset();
        pending_periph0_.view_bytes = 0;
        pending_periph0_.seq_order = 0;
        pending_periph0_.valid = false;
    }
    if (view_bytes <= (size_t)kFoveatedViewHeaderSize || view_buf->size() < view_bytes) {
        return false;
    }
    const uint8_t* raw = view_buf->data();
    const uint16_t pw0 = uint16_t(raw[8] | (raw[9] << 8)) & kCodedWidthMask;
    const uint16_t ph0 = uint16_t(raw[10] | (raw[11] << 8)) & kCodedHeightMask;
    if (pw0 != hybrid_periph_w_ || ph0 != hybrid_periph_h_) {
        // Dimensions changed; let NeedsFoveatedResize() reconfigure MediaCodec on full frame.
        return false;
    }
    if (inter_frame_loss_pending_.exchange(false, std::memory_order_acq_rel)) {
        hybrid_periph_guard_.Reset();
        hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
        decoder_backend_->NotifyInterFrameLoss();
        SendKeyframeRequest(fidx);
    }
    const uint32_t pic_seq = ReadHybridPeriphPicSeq(raw, view_bytes);
    const uint64_t eff_seq = hybrid_periph_guard_.ResolveOrderSeq(fseq, pic_seq);
    if (!hybrid_periph_guard_.CanPrePush(eff_seq)) {
        // Defer non-sequential View 0 to full-frame PushAndRecordDecode so it can never
        // overtake an older in-flight frame or inject out-of-order P-frames into MediaCodec.
        return false;
    }
    PartialDecodeParams partial_params{};
    int push_err = 0;
    if (!decoder_backend_->PushViewBitstream(0, raw + kFoveatedViewHeaderSize,
                                             view_bytes - kFoveatedViewHeaderSize,
                                             partial_params, push_err)) {
        if (push_err == -10) {
            SendKeyframeRequest(fidx);
        } else {
            // Non--10 failure (e.g. -13 MediaCodec input timeout) dropped an inter-frame
            // P-frame; flush to awaiting_idr + KEYR so DPB never drifts silently.
            hybrid_periph_guard_.Reset();
            hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
            decoder_backend_->NotifyInterFrameLoss();
            SendKeyframeRequest(fidx);
        }
        return false;
    }
    hybrid_periph_guard_.RecordPrePush(eff_seq, fidx);
    hybrid_pre_pushed_frame_.store(fidx, std::memory_order_release);
    out_frame_index = fidx;
    return true;
}

bool ClientEngine::NeedsFoveatedResize(int required_views, uint16_t& out_pw, uint16_t& out_ph,
                                       uint16_t& out_fw, uint16_t& out_fh, bool& out_focus_444, bool& out_focus_cdf97,
                                       bool& out_ycocg, bool& out_focus_ycocg) const {
    out_pw = 0; out_ph = 0; out_fw = 0; out_fh = 0;
    const bool cur_444 = chroma444_.load(std::memory_order_relaxed);
    const bool cur_cdf97 = focus_cdf97_.load(std::memory_order_relaxed);
    const bool cur_ycocg = presenter_.ycocg();
    const bool cur_focus_ycocg = presenter_.focus_ycocg();
    out_focus_444 = cur_444;
    out_focus_cdf97 = cur_cdf97;
    out_ycocg = cur_ycocg;
    out_focus_ycocg = cur_focus_ycocg;
    const bool codec_pending = codec_switch_pending_.load(std::memory_order_acquire);
    const bool view_recovery = decoder_backend_ && decoder_backend_->NeedsViewRecovery();
    if (decode_frame_is_single_warped_) {
        bool need = codec_pending || view_recovery || !single_warped_active_ || !presenter_.single_warped_stereo();
        if (decode_views_[0] && decode_view_bytes_[0] >= kSingleWarpHeaderSize) {
            uint16_t sw = 0, sh = 0;
            bool has_c = false, want_yc = false;
            SingleWarpParams wp{};
            if (ParseSingleStreamWarpHeader(decode_views_[0]->data(), decode_view_bytes_[0], sw, sh, has_c, want_yc, wp)) {
                out_pw = sw;
                out_ph = sh;
                if (sw != single_warped_w_ || sh != single_warped_h_) need = true;
                if (has_c && (want_yc != cur_ycocg || want_yc != cur_focus_ycocg)) { out_ycocg = want_yc; out_focus_ycocg = want_yc; need = true; }
            }
        }
        return need;
    }
    if (single_warped_active_ || presenter_.single_warped_stereo()) return true;
    const bool is_hybrid = (active_codec_id_ == VideoCodecId::HybridHevcPyroWave);
    if (!is_hybrid && (hybrid_periph_active_ || presenter_.hybrid_periph_stereo())) return true;
    if (layout_ != kLayoutFoveated || required_views != 4) return codec_pending || view_recovery;
    auto read_u16 = [](const uint8_t* p) -> uint16_t { return uint16_t(p[0] | (p[1] << 8)); };
    bool need = codec_pending || view_recovery;
    if (is_hybrid) {
        if (cur_ycocg) {
            out_ycocg = false;
            need = true;
        }
        if (decode_views_[0] && decode_view_bytes_[0] >= (size_t)kFoveatedViewHeaderSize) {
            const uint16_t cw0 = read_u16(decode_views_[0]->data() + 8) & kCodedWidthMask;
            const uint16_t ch0 = read_u16(decode_views_[0]->data() + 10) & kCodedHeightMask;
            if (cw0 >= 64 && ch0 >= 64 &&
                (!hybrid_periph_active_ || !presenter_.hybrid_periph_stereo() ||
                 cw0 != hybrid_periph_w_ || ch0 != hybrid_periph_h_)) {
                out_pw = cw0;
                out_ph = ch0;
                need = true;
            }
        }
    }
    for (int start_v : {0, 2}) {
        if (is_hybrid && start_v == 0) continue;
        if (decode_view_bytes_[start_v] < (size_t)kFoveatedViewHeaderSize ||
            decode_view_bytes_[start_v + 1] < (size_t)kFoveatedViewHeaderSize ||
            !decode_views_[start_v] || !decode_views_[start_v + 1]) {
            continue;
        }
        const uint16_t raw_cw0 = read_u16(decode_views_[start_v]->data() + 8);
        const uint16_t raw_ch0 = read_u16(decode_views_[start_v]->data() + 10);
        const uint16_t raw_cw1 = read_u16(decode_views_[start_v + 1]->data() + 8);
        const uint16_t raw_ch1 = read_u16(decode_views_[start_v + 1]->data() + 10);
        const uint16_t cw0 = raw_cw0 & kCodedWidthMask;
        const uint16_t cw1 = raw_cw1 & kCodedWidthMask;
        const uint16_t ch0 = raw_ch0 & kCodedHeightMask;
        const uint16_t ch1 = raw_ch1 & kCodedHeightMask;
        if ((raw_cw0 & kCodedWidthColorFlagPresent) != 0 && (raw_cw1 & kCodedWidthColorFlagPresent) != 0) {
            const bool want_ycocg0 = (raw_cw0 & kCodedWidthYCoCgFlag) != 0;
            const bool want_ycocg1 = (raw_cw1 & kCodedWidthYCoCgFlag) != 0;
            if (want_ycocg0 == want_ycocg1) {
                if (start_v == 2) {
                    if (want_ycocg0 != cur_focus_ycocg) {
                        out_focus_ycocg = want_ycocg0;
                        need = true;
                    }
                } else if (want_ycocg0 != cur_ycocg) {
                    out_ycocg = want_ycocg0;
                    need = true;
                }
            }
        }
        const uint32_t cur_w = (start_v == 0) ? periph_w_ : focus_w_;
        const uint32_t cur_h = (start_v == 0) ? periph_h_ : focus_h_;
        if (start_v == 0) {
            if (cw0 >= 2 && ch0 >= 2 && cw0 == cw1 && ch0 == ch1 && (cw0 != cur_w || ch0 != cur_h)) {
                out_pw = cw0; out_ph = ch0;
                need = true;
            }
        } else {
            const bool want_444_0 = (raw_ch0 & kCodedHeightChroma444Flag) != 0;
            const bool want_444_1 = (raw_ch1 & kCodedHeightChroma444Flag) != 0;
            const bool want_cdf97_0 = (raw_ch0 & kCodedHeightCdf97Flag) != 0;
            const bool want_cdf97_1 = (raw_ch1 & kCodedHeightCdf97Flag) != 0;
            if (cw0 >= 2 && ch0 >= 2 && cw0 == cw1 && ch0 == ch1 &&
                want_444_0 == want_444_1 && want_cdf97_0 == want_cdf97_1 &&
                (cw0 != cur_w || ch0 != cur_h || want_444_0 != cur_444 || want_cdf97_0 != cur_cdf97)) {
                out_fw = cw0; out_fh = ch0; out_focus_444 = want_444_0; out_focus_cdf97 = want_cdf97_0;
                need = true;
            }
        }
    }
    return need;
}

bool ClientEngine::PushAndRecordDecode(uint32_t frame_index, VkCommandBuffer cmd, int plane_slot,
                                       int required_views, int start_view, int view_count,
                                       double& out_push_ms, double& out_rec_ms,
                                       bool& out_has_focus, float out_focus[2][4]) {
    AssertCodecThread("PushAndRecordDecode");
    out_has_focus = false;
    const int sv = std::max(0, start_view);
    const int ev = (view_count < 0) ? required_views : std::min(required_views, sv + view_count);
    const int n_views = ev - sv;
    if (n_views <= 0) return false;
    const bool use_focus_staging = (!decode_frame_is_single_warped_ && layout_ == kLayoutFoveated && sv == 2 && n_views == 2);
    const bool use_periph0_staging = (!decode_frame_is_single_warped_ && layout_ == kLayoutFoveated && sv == 0 && n_views == 1);

    const bool is_hybrid = (active_codec_id_ == VideoCodecId::HybridHevcPyroWave);
    last_push_failed_view_ = -1;
    if (inter_frame_loss_pending_.exchange(false, std::memory_order_acq_rel) &&
        (active_codec_is_inter_frame_.load(std::memory_order_relaxed) || is_hybrid)) {
        hybrid_periph_guard_.Reset();
        hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
        if (decoder_backend_) {
            decoder_backend_->NotifyInterFrameLoss();
        }
        SendKeyframeRequest(frame_index);
    }

    bool hybrid_view0_already_pushed = false;
    bool hybrid_record_full_push = false;
    uint64_t hybrid_eff_seq = decode_frame_seq_order_;
    if (is_hybrid && sv == 0) {
        uint32_t pic_seq = 0u;
        if (!use_focus_staging) {
            const SharedViewBuf& p0_buf = use_periph0_staging ? periph0_decode_view_ : decode_views_[0];
            const size_t p0_bytes = use_periph0_staging ? periph0_decode_view_bytes_ : decode_view_bytes_[0];
            if (p0_buf && p0_bytes >= (size_t)kFoveatedViewHeaderSize) {
                pic_seq = ReadHybridPeriphPicSeq(p0_buf->data(), p0_bytes);
            }
        }
        hybrid_eff_seq = hybrid_periph_guard_.ResolveOrderSeq(decode_frame_seq_order_, pic_seq);
        const uint64_t prev_seq = hybrid_periph_guard_.last_pushed_seq;
        const uint64_t prev_pre = hybrid_periph_guard_.pre_pushed_seq;
        const HybridPeriphPushAction action =
            hybrid_periph_guard_.EvaluateFullFrame(hybrid_eff_seq, frame_index);
        if (action == HybridPeriphPushAction::SkipAlreadyPrePushed) {
            hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
            hybrid_view0_already_pushed = true;
        } else if (action == HybridPeriphPushAction::PushNormal) {
            hybrid_record_full_push = true;
        } else if (action == HybridPeriphPushAction::ResetAllowIfIdr) {
            CLOG("hybrid: view 0 sequence gap (seq=%llu last=%llu pic=%u frame=%u); resetting to IDR",
                 (unsigned long long)hybrid_eff_seq, (unsigned long long)prev_seq, pic_seq, frame_index);
            hybrid_periph_guard_.Reset();
            hybrid_eff_seq = hybrid_periph_guard_.ResolveOrderSeq(decode_frame_seq_order_, pic_seq);
            hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
            if (decoder_backend_) {
                decoder_backend_->NotifyInterFrameLoss();
            }
            SendKeyframeRequest(frame_index);
            hybrid_record_full_push = true;
        } else {
            CLOG("hybrid: view 0 out-of-order/duplicate blocked (seq=%llu last=%llu pre=%llu pic=%u frame=%u); requesting IDR",
                 (unsigned long long)hybrid_eff_seq, (unsigned long long)prev_seq,
                 (unsigned long long)prev_pre, pic_seq, frame_index);
            hybrid_periph_guard_.Reset();
            hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
            if (decoder_backend_) {
                decoder_backend_->NotifyInterFrameLoss();
            }
            SendKeyframeRequest(frame_index);
            return false;
        }
    }
    const double push_start = NowMs();
    for (int v = sv; v < ev; v++) {
        if (is_hybrid && v == 1) continue;
        if (v == 0 && hybrid_view0_already_pushed) continue;
        const SharedViewBuf& vbuf = use_focus_staging
            ? focus_decode_views_[v - 2]
            : (use_periph0_staging ? periph0_decode_view_ : decode_views_[v]);
        size_t len = use_focus_staging
            ? focus_decode_view_bytes_[v - 2]
            : (use_periph0_staging ? periph0_decode_view_bytes_ : decode_view_bytes_[v]);
        if (!vbuf || vbuf->size() < len) return false;
        const uint8_t* ptr = vbuf->data();
        if (decode_frame_is_single_warped_) {
            uint16_t sw = 0, sh = 0;
            bool has_c = false, want_yc = false;
            SingleWarpParams wp{};
            if (!ParseSingleStreamWarpHeader(ptr, len, sw, sh, has_c, want_yc, wp)) return false;
            slot_warp_params_[plane_slot % Presenter::kPlaneSlots] = wp;
            if (decoder_backend_) decoder_backend_->SetPendingWarpParams(0, wp);
            ptr += kSingleWarpHeaderSize;
            len -= kSingleWarpHeaderSize;
        } else if (layout_ == kLayoutFoveated) {
            if (len < (size_t)kFoveatedViewHeaderSize) return false;
            const uint16_t off_x = uint16_t(ptr[0] | (ptr[1] << 8));
            const uint16_t off_y = uint16_t(ptr[2] | (ptr[3] << 8));
            const uint16_t vw = uint16_t(ptr[4] | (ptr[5] << 8));
            const uint16_t vh = uint16_t(ptr[6] | (ptr[7] << 8));
            if (v >= 2 && canvas_width_ > 0 && canvas_height_ > 0) {
                const float eye_w = float(canvas_width_ / 2);
                const float eye_h = float(canvas_height_);
                const int eye_idx = v - 2;
                out_focus[eye_idx][0] = float(off_x) / eye_w;
                out_focus[eye_idx][1] = float(off_y) / eye_h;
                out_focus[eye_idx][2] = float(vw) / eye_w;
                out_focus[eye_idx][3] = float(vh) / eye_h;
                out_has_focus = true;
                if (last_focus_rects_frame_ != frame_index) {
                    if (last_focus_rects_frame_ != UINT32_MAX) {
                        std::memcpy(prev_focus_rects_, last_focus_rects_, sizeof(prev_focus_rects_));
                        has_prev_focus_rects_ = true;
                    }
                    last_focus_rects_frame_ = frame_index;
                }
                for (int c = 0; c < 4; ++c) last_focus_rects_[eye_idx][c] = out_focus[eye_idx][c];
            }
            ptr += kFoveatedViewHeaderSize;
            len -= kFoveatedViewHeaderSize;
        }
        if (!decode_frame_is_single_warped_ && layout_ == kLayoutFoveated && v < 2 && canvas_width_ > 0 && canvas_height_ > 0 &&
            periph_w_ > 0 && periph_h_ > 0 && !decode_view_is_partial_ && !focus_decode_is_partial_) {
            // Skip final-level peripheral iDWT workgroups strictly inside the opaque Focus core
            // when the focus rect is valid and stationary (prevents stale pixels if a saccade
            // is followed by a focus-only frame).
            float rect[4]{};
            bool have_rect = (last_focus_rects_frame_ == frame_index);
            if (have_rect) {
                for (int c = 0; c < 4; ++c) rect[c] = last_focus_rects_[v][c];
            } else if (!use_focus_staging && !use_periph0_staging &&
                       decode_views_[2 + v] &&
                       decode_view_bytes_[2 + v] >= (size_t)kFoveatedViewHeaderSize) {
                const uint8_t* fp = decode_views_[2 + v]->data();
                const float eye_w = float(canvas_width_ / 2);
                const float eye_h = float(canvas_height_);
                rect[0] = float(uint16_t(fp[0] | (fp[1] << 8))) / eye_w;
                rect[1] = float(uint16_t(fp[2] | (fp[3] << 8))) / eye_h;
                rect[2] = float(uint16_t(fp[4] | (fp[5] << 8))) / eye_w;
                rect[3] = float(uint16_t(fp[6] | (fp[7] << 8))) / eye_h;
                have_rect = true;
            }
            // can_focus_only is false, so stale periphery is never paired with a moved focus rect;
            // keep opaque_core_uv active even during live eye-tracking saccades.
            if (have_rect && rect[2] > 0.12f && rect[3] > 0.12f) {
                const float periph_texel_u = 1.0f / std::max(float(periph_w_) * rect[2], 1.0f);
                const float periph_texel_v = 1.0f / std::max(float(periph_h_) * rect[3], 1.0f);
                const float wg_pad_u = 32.0f / float(periph_w_);
                const float wg_pad_v = 32.0f / float(periph_h_);
                // Inset strictly inside the inscribed square (margin >= 0.31) of Layer 1's
                // elliptical alpha==1.0 core (r <= 0.55) so skipped IDWT workgroups never
                // leave stale previous-frame pixels visible in the corners or radial feather ring.
                const float inset_u = rect[2] * std::max(0.31f, 4.0f * periph_texel_u) + wg_pad_u;
                const float inset_v = rect[3] * std::max(0.31f, 4.0f * periph_texel_v) + wg_pad_v;
                const float core_u0 = rect[0] + inset_u;
                const float core_u1 = rect[0] + rect[2] - inset_u;
                const float core_v0 = rect[1] + inset_v;
                const float core_v1 = rect[1] + rect[3] - inset_v;
                if (core_u1 > core_u0 && core_v1 > core_v0) {
                    decoder_backend_->SetOpaqueCoreUv(v, core_u0, core_v0, core_u1, core_v1);
                } else {
                    decoder_backend_->SetOpaqueCoreUv(v, 0.0f, 0.0f, 0.0f, 0.0f);
                }
            } else {
                decoder_backend_->SetOpaqueCoreUv(v, 0.0f, 0.0f, 0.0f, 0.0f);
            }
        } else {
            decoder_backend_->SetOpaqueCoreUv(v, 0.0f, 0.0f, 0.0f, 0.0f);
        }
        const bool partial_periph = (decode_view_is_partial_ && !use_focus_staging && !use_periph0_staging &&
                                     layout_ == kLayoutFoveated && v < 2);
        const bool partial_focus = (layout_ == kLayoutFoveated && v >= 2 &&
                                    (use_focus_staging ? focus_decode_is_partial_ : decode_view_is_partial_));
        const PartialDecodeReadyPolicy partial_policy = GetPartialDecodeReadyPolicy(/*is_periph=*/partial_periph);
        PartialDecodeParams partial_params{};
        partial_params.allow_partial = partial_periph || partial_focus;
        partial_params.num_pristine_bands = partial_policy.num_pristine_bands;
        partial_params.minimum_packet_ratio = partial_policy.minimum_packet_ratio;
        int push_err = 0;
        if (!decoder_backend_ || !decoder_backend_->PushViewBitstream(v, ptr, len, partial_params, push_err)) {
            last_push_failed_view_ = v;
            if (push_err == -10 && (active_codec_is_inter_frame_.load(std::memory_order_relaxed) || (is_hybrid && v == 0))) {
                // Waiting for clean IDR / CSD-0/1 after startup, switch, or loss: re-request IDR (rate-limited).
                SendKeyframeRequest(frame_index);
            }
            CLOG("view %d push/ready failed (%d, partial=%d/%d) for frame %u (%zu bytes)",
                 v, push_err, partial_periph ? 1 : 0, partial_focus ? 1 : 0, frame_index, len);
            return false;
        }
        if (v == 0 && hybrid_record_full_push) {
            hybrid_periph_guard_.RecordFullPush(hybrid_eff_seq);
        }
    }
    out_push_ms = NowMs() - push_start;

    const double decode_start = NowMs();
    static thread_local bool logged_first_worker_decode = false;
    const bool log_first = !logged_first_worker_decode;
    if (log_first) CLOG("first frame: starting decode (%d views)", n_views);
    presenter_.WriteDecodeStart(cmd, sv, n_views);
    presenter_.RecordBeforeDecode(cmd, sv, n_views);

    int decode_err = 0;
    const bool decoded_ok = decoder_backend_ &&
        decoder_backend_->RecordDecodeViews(cmd, presenter_, plane_slot, sv, n_views, log_first, decode_err);
    if (log_first) {
        CLOG("first frame: decode submitted (res=%d)", decode_err);
        logged_first_worker_decode = true;
    }
    if (!decoded_ok) {
        CLOG("decode_gpu_buffer failed (%d); dropping frame %u", decode_err, frame_index);
        return false;
    }
    if (decode_frame_is_single_warped_ && decoder_backend_) {
        SingleWarpParams bound_wp{};
        if (decoder_backend_->TryGetSlotWarpParams(0, plane_slot, bound_wp)) {
            slot_warp_params_[plane_slot % Presenter::kPlaneSlots] = bound_wp;
        }
    }
    presenter_.RecordAfterDecode(cmd, sv, n_views);
    presenter_.WriteDecodeEnd(cmd);
    out_rec_ms = NowMs() - decode_start;
    if (is_hybrid && sv == 0) {
        // Feed true post-arrival decode wait (excluding Wi-Fi overlap after early View 0 push).
        presenter_.ReportHybridPostArrivalDecodeMs(out_push_ms + out_rec_ms);
    }
    return true;
}

void ClientEngine::ApplyRemoteLogLevel(bool debug, uint8_t seq) {
    if (seq == 0 || seq == last_log_seq_) return;
    last_log_seq_ = seq;
    if (debug_log_.exchange(debug, std::memory_order_relaxed) != debug) {
        CLOG("log level: %s (streamer)", debug ? "Debug" : "Info");
    }
}

void ClientEngine::HandleLogRequest(const uint8_t* payload, size_t len) {
    if (len < 8) return;
    last_log_activity_ms_.store(NowMs(), std::memory_order_relaxed);
    const uint8_t seq = payload[4];
    if (seq == 0 || seq == last_log_request_seq_) return;
    last_log_request_seq_ = seq;

    uint16_t max_kb = 0;
    std::memcpy(&max_kb, payload + 6, 2);
    const size_t max_bytes = (size_t)max_kb * 1024u;

    std::string text = ReadLogSinceSessionStart(max_bytes);
    if (text.empty()) {
        CLOG("log request %u: nothing to send (no log file attached)", (unsigned)seq);
        return;
    }

    const size_t chunk_count = (text.size() + kLogChunkBytes - 1) / kLogChunkBytes;
    if (chunk_count == 0 || chunk_count > 0xFFFFu) {
        CLOG("log request %u: %zu bytes does not fit in a chunk sequence", (unsigned)seq, text.size());
        return;
    }

    const size_t total_bytes = text.size();
    {
        std::lock_guard<std::mutex> lk(pending_log_mutex_);
        pending_log_text_ = std::move(text);
    }
    pending_log_total_.store((uint32_t)total_bytes, std::memory_order_relaxed);
    pending_log_chunk_count_.store((uint16_t)chunk_count, std::memory_order_relaxed);
    pending_log_next_chunk_.store(0, std::memory_order_relaxed);
    pending_log_attempt_.store(0, std::memory_order_relaxed);
    pending_log_next_send_ms_.store(0.0, std::memory_order_relaxed);
    last_log_activity_ms_.store(NowMs(), std::memory_order_relaxed);
    pending_log_seq_.store(seq, std::memory_order_release);

    CLOG("log request %u: sending %zu bytes in %zu chunks", (unsigned)seq,
         total_bytes, chunk_count);
}

void ClientEngine::HandleLogAck(const uint8_t* payload, size_t len) {
    if (len < 8) return;
    const uint8_t seq = payload[4];
    if (seq == 0 || seq != pending_log_seq_.load(std::memory_order_acquire)) return;

    uint16_t next = 0;
    std::memcpy(&next, payload + 6, 2);
    const uint16_t count = pending_log_chunk_count_.load(std::memory_order_relaxed);
    if (next >= count) return;

    // The streamer only asks for an index it is missing, so rewind to it. A duplicate ack
    // for an index already sent is harmless: the streamer drops the repeat.
    pending_log_next_chunk_.store(next, std::memory_order_relaxed);
    pending_log_attempt_.store(payload[5], std::memory_order_relaxed);
    pending_log_next_send_ms_.store(0.0, std::memory_order_relaxed);
    last_log_activity_ms_.store(NowMs(), std::memory_order_relaxed);
}

void ClientEngine::ServicePendingLogRequest() {
    const uint8_t seq = pending_log_seq_.load(std::memory_order_acquire);
    if (seq == 0) return;

    const uint16_t count = pending_log_chunk_count_.load(std::memory_order_relaxed);
    const uint32_t total = pending_log_total_.load(std::memory_order_relaxed);

    // Credit-based 1 chunk/ms pacing: a display frame arriving ~12.5 ms after the last one
    // drains the ~12 chunks that are now due (capped at kLogChunksPerService) rather than
    // sending only 1 chunk per display frame.
    const double now = NowMs();
    double due = pending_log_next_send_ms_.load(std::memory_order_relaxed);
    if (due <= 0.0 || (now - due) > double(kLogChunksPerService)) {
        due = now;
    }
    bool sent_any = false;
    for (int sent = 0; sent < kLogChunksPerService; ++sent) {
        const uint16_t index = pending_log_next_chunk_.load(std::memory_order_relaxed);
        if (index >= count) {
            pending_log_seq_.store(0, std::memory_order_release);
            last_log_activity_ms_.store(now, std::memory_order_relaxed);
            std::lock_guard<std::mutex> lk(pending_log_mutex_);
            pending_log_text_.clear();
            return;
        }
        if (now < due) break;
        due += 1.0;

        SendLogChunk(seq, index, count, total);
        pending_log_next_chunk_.store((uint16_t)(index + 1), std::memory_order_relaxed);
        sent_any = true;
    }
    pending_log_next_send_ms_.store(due, std::memory_order_relaxed);
    if (sent_any) {
        last_log_activity_ms_.store(now, std::memory_order_relaxed);
    }
}

void ClientEngine::SendLogChunk(uint8_t request_seq, uint16_t index, uint16_t count, uint32_t total) {
    if (!HasSessionTransport() || !video_peer_known_.load()) return;

    size_t offset = 0;
    size_t length = 0;
    {
        std::lock_guard<std::mutex> lk(pending_log_mutex_);
        offset = (size_t)index * kLogChunkBytes;
        if (offset >= pending_log_text_.size()) return;
        length = std::min((size_t)kLogChunkBytes, pending_log_text_.size() - offset);
    }

    uint8_t plain[kLogChunkHeaderSize + kLogChunkBytes];
    std::memcpy(plain, "CLOG", 4);
    plain[4] = request_seq;
    plain[5] = 0;
    std::memcpy(plain + 6, &index, 2);
    std::memcpy(plain + 8, &count, 2);
    std::memcpy(plain + 10, &total, 4);
    {
        std::lock_guard<std::mutex> lk(pending_log_mutex_);
        std::memcpy(plain + kLogChunkHeaderSize, pending_log_text_.data() + offset, length);
    }

    SendControlPayload(plain, kLogChunkHeaderSize + length);
}

void ClientEngine::MarkInterFrameLossFromAnyThread(uint32_t frame_index) {
    inter_frame_loss_pending_.store(true, std::memory_order_release);
    SendKeyframeRequest(frame_index);
}

void ClientEngine::SendKeyframeRequest(uint32_t frame_index) {
    const double now_ms = NowMs();
    const double prev_ms = last_keyr_sent_ms_.load(std::memory_order_relaxed);
    if (now_ms - prev_ms < 150.0) return;
    last_keyr_sent_ms_.store(now_ms, std::memory_order_relaxed);
    uint8_t payload[8]{};
    payload[0] = 'K';
    payload[1] = 'E';
    payload[2] = 'Y';
    payload[3] = 'R';
    payload[4] = static_cast<uint8_t>(frame_index & 0xFFu);
    payload[5] = static_cast<uint8_t>((frame_index >> 8) & 0xFFu);
    payload[6] = static_cast<uint8_t>((frame_index >> 16) & 0xFFu);
    payload[7] = static_cast<uint8_t>((frame_index >> 24) & 0xFFu);
    // Send 2 redundant KEYR packets over UDP so a single uplink drop during a Wi-Fi burst
    // cannot stall HEVC DPB recovery for 150 ms.
    const int count = use_usb_tcp_ ? 1 : 2;
    for (int i = 0; i < count; ++i) {
        SendControlPayload(payload, sizeof(payload));
    }
}

bool ClientEngine::ApplyPendingCodecSwitchOnCodecThread() {
    AssertCodecThread("ApplyPendingCodecSwitchOnCodecThread");
    if (!codec_switch_pending_.exchange(false, std::memory_order_acq_rel)) return true;
    const VideoCodecId target = static_cast<VideoCodecId>(pending_codec_id_.load(std::memory_order_acquire));
    if (target == active_codec_id_ && decoder_backend_ && decoder_backend_->HasAnyDecoder()) {
        return true;
    }
    auto next_backend = CreateVideoDecoderBackend(target);
    if (!next_backend) {
        CLOG("codec: backend for codec=%u unavailable on this device; keeping codec=%u",
             (unsigned)target, (unsigned)active_codec_id_);
        active_codec_is_inter_frame_.store(
            decoder_backend_ ? decoder_backend_->caps().is_inter_frame : false,
            std::memory_order_relaxed);
        return false;
    }
    const VideoCodecId prev_codec = active_codec_id_;
    const bool target_is_inter = next_backend->caps().is_inter_frame;
    // Do NOT clear chroma444_ / focus_cdf97_ on Presenter when switching to inter-frame
    // single-warped codecs: single-warped only uses View 0, and mutating those booleans
    // without recreating Views 2 & 3 planes/pipelines would desync Presenter state if the
    // user later switches back to 4:2:0 PyroWave/Hybrid.
    ShutdownCodec();
    if (!target_is_inter) {
        decode_frame_is_single_warped_ = false;
        if (presenter_.single_warped_stereo()) {
            // Restore true per-eye peripheral extents BEFORE disabling single-warped stereo view
            // (e.g. Hybrid -> HEVC -> PyroWave) so 4-view PyroWave planes size cleanly on first try.
            if (layout_ == kLayoutFoveated && !IsHybridCodec(target)) {
                ComputeInitialFoveatedExtents();
                presenter_.set_foveated_extents(periph_w_, periph_h_, focus_w_, focus_h_);
            }
            presenter_.DisableSingleWarpedView();
        }
        single_warped_active_ = false;
        single_warped_w_ = 0;
        single_warped_h_ = 0;
    }
    if (!IsHybridCodec(target) && (hybrid_periph_active_ || presenter_.hybrid_periph_stereo())) {
        // Restore true per-eye peripheral extents BEFORE disabling Hybrid stereo view so
        // DisableHybridPeriphStereoView() and InitCodec() don't allocate double-width stereo planes.
        if (layout_ == kLayoutFoveated) {
            ComputeInitialFoveatedExtents();
            presenter_.set_foveated_extents(periph_w_, periph_h_, focus_w_, focus_h_);
        }
        presenter_.DisableHybridPeriphStereoView();
        hybrid_periph_active_ = false;
        hybrid_periph_w_ = 0;
        hybrid_periph_h_ = 0;
    }
    decoder_backend_ = std::move(next_backend);
    active_codec_id_ = target;
    std::string init_err;
    if (!InitCodec(init_err)) {
        CLOG("codec: InitCodec for codec=%u failed (%s); reverting to codec=%u",
             (unsigned)target, init_err.c_str(), (unsigned)prev_codec);
        ShutdownCodec();
        decoder_backend_ = CreateVideoDecoderBackend(prev_codec);
        active_codec_id_ = prev_codec;
        std::string revert_err;
        InitCodec(revert_err);
        active_codec_is_inter_frame_.store(
            decoder_backend_ ? decoder_backend_->caps().is_inter_frame : false,
            std::memory_order_relaxed);
        active_codec_is_hybrid_.store(IsHybridCodec(prev_codec), std::memory_order_relaxed);
        return false;
    }
    const bool is_inter = decoder_backend_->caps().is_inter_frame;
    const bool is_hybrid = IsHybridCodec(target);
    // Flush any queued pre-switch frames assembled under the previous codec.
    {
        std::lock_guard<std::mutex> rlk(ready_mutex_);
        ready_queue_.clear();
        pending_focus_.valid = false;
        pending_periph0_.valid = false;
        pending_periph0_.seq_order = 0;
    }
    hybrid_pre_pushed_frame_.store(UINT32_MAX, std::memory_order_release);
    decode_frame_seq_order_ = 0;
    hybrid_periph_guard_.Reset();
    codec_switch_generation_.fetch_add(1, std::memory_order_acq_rel);
    inter_frame_loss_pending_.store(false, std::memory_order_release);
    active_codec_is_inter_frame_.store(is_inter, std::memory_order_relaxed);
    active_codec_is_hybrid_.store(is_hybrid, std::memory_order_relaxed);
    if (is_inter) {
        if (presenter_.ycocg() || presenter_.focus_ycocg()) {
            presenter_.SetYCoCgLive(false, false);
            use_ycocg_ = false;
            use_focus_ycocg_ = false;
        }
        last_keyr_sent_ms_.store(0.0, std::memory_order_relaxed);
        SendKeyframeRequest(0);
    } else if (is_hybrid) {
        if (presenter_.ycocg()) {
            presenter_.SetYCoCgLive(false, presenter_.focus_ycocg());
            use_ycocg_ = false;
        }
        last_keyr_sent_ms_.store(0.0, std::memory_order_relaxed);
        SendKeyframeRequest(0);
    }
    CLOG("codec: switched live decoder backend -> codec=%u (inter_frame=%d)",
         (unsigned)target, is_inter ? 1 : 0);
    return true;
}

void ClientEngine::SendControlPayload(const uint8_t* payload, size_t len) {
    if (!HasSessionTransport() || !video_peer_known_.load()) return;
    if (len > kMaxPayloadSize) return;

    DatagramHeader hdr{};
    hdr.version = kProtocolVersion;
    hdr.channel = Channel::Control;
    hdr.flags = 0;
    hdr.session_id = kSessionId;
    hdr.sequence = control_tx_seq_++;
    hdr.frame_index = hdr.sequence;

    std::vector<uint8_t> dgram(kDatagramHeaderSize + len + kTagSize);
    ProtectDatagramWithEpoch(keys_, hdr, payload, len, dgram.data());
    SendSessionDatagram(dgram.data(), dgram.size());
}

void ClientEngine::SendClientBye() {
    if (!HasSessionTransport() || !video_peer_known_.load()) return;
    if (client_bye_sent_.exchange(true, std::memory_order_acq_rel)) return;
    static constexpr uint8_t kBye[3] = {'B', 'Y', 'E'};
    const int count = use_usb_tcp_ ? 1 : 3;
    for (int i = 0; i < count; ++i) {
        SendControlPayload(kBye, sizeof(kBye));
        if (i + 1 < count) {
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
    }
    CLOG("sent BYE to streamer (%d pkt%s)", count, count == 1 ? "" : "s");
}

void ClientEngine::EnqueueRemoteSharpnessOptions(uint8_t flags, uint8_t seq) {
    std::lock_guard<std::mutex> lk(remote_config_mutex_);
    pending_remote_sharpness_ = {flags, seq};
    has_pending_remote_sharpness_ = true;
}

void ClientEngine::DrainPendingRemoteConfigOnRenderThread() {
    PendingRemoteSharpness update{};
    bool has_sharp = false;
    PendingReprojectionConfig reproj_update{};
    bool has_reproj = false;
    HandTrackingMode hand_mode_update = HandTrackingMode::Off;
    bool has_hand_mode = false;
    {
        std::lock_guard<std::mutex> lk(remote_config_mutex_);
        if (has_pending_remote_sharpness_) {
            update = pending_remote_sharpness_;
            has_pending_remote_sharpness_ = false;
            has_sharp = true;
        }
        if (has_pending_reproj_config_) {
            reproj_update = pending_reproj_config_;
            has_pending_reproj_config_ = false;
            has_reproj = true;
        }
        if (has_pending_hand_tracking_mode_) {
            hand_mode_update = pending_hand_tracking_mode_;
            has_pending_hand_tracking_mode_ = false;
            has_hand_mode = true;
        }
    }
    if (has_sharp) {
        ApplyRemoteSharpnessOptions(update.flags, update.seq);
    }
    if (has_reproj) {
        reproj_active_ = reproj_update.active;
        reproj_backend_ = reproj_update.backend;
        CLOG("remote REPR: active=%d backend=%u", reproj_active_ ? 1 : 0, (unsigned)reproj_backend_);
    }
    if (has_hand_mode) {
        xr_.SetHandTrackingMode(hand_mode_update);
    }
}

void ClientEngine::ApplyRemoteSharpnessOptions(uint8_t flags, uint8_t seq) {    if (seq == 0 || seq == last_sharp_seq_) return;
    last_sharp_seq_ = seq;
    const bool comp = (flags & 0x01u) != 0;
    const bool luma = (flags & 0x02u) != 0;
    const bool quality = (flags & 0x04u) != 0;
    if ((flags & 0x10u) != 0) {
        const bool smooth = (use_usb_tcp_ || is_wired_ethernet_) ? false : ((flags & 0x08u) != 0);
        if (smooth != smooth_jitter_buffer_) {
            smooth_jitter_buffer_ = smooth;
            low_latency_mode_.store(!smooth, std::memory_order_relaxed);
            jitter_ctrl_.SetSmoothMode(smooth);
            const bool forced_rel = jitter_ctrl_.ConsumeJustDisabled();
            ready_keep_depth_.store(jitter_ctrl_.target_extra_depth + 1, std::memory_order_relaxed);
            decode_worker_.SetTargetQueueDepth(jitter_ctrl_.target_extra_depth + 1, /*prime_if_expanded=*/false);
            CLOG("jitter-buf (live): mode=%s (depth=%d%s)",
                 smooth ? "smooth" : "low-latency", jitter_ctrl_.target_extra_depth,
                 forced_rel ? ", forced release" : "");
        }
    }
    compositor_filter_ = comp;
    compositor_quality_ = quality;
    comp_gov_tier_ = comp ? (quality ? 0 : 1) : 2;
    comp_gov_hot_windows_ = 0;
    comp_gov_cool_windows_ = 0;
    client_luma_sharpen_ = luma;
    xr_.SetCompositionLayerFilter(comp, quality);
    presenter_.SetLumaSharpen(luma);
    CLOG("sharpness (live): compositor_filter=%s(%s) client_luma_sharpen=%s jitter_buf=%s",
         comp ? "on" : "off", quality ? "quality" : "normal", luma ? "on" : "off",
         smooth_jitter_buffer_ ? "smooth" : "low-latency");
}

void ClientEngine::RecordFrameArrivalTiming(uint32_t frame_index, uint64_t& out_pose_id) {
    const uint64_t unpacked_pose =
        (frame_index & 0x80000000u) != 0 ? 0ULL : uint64_t(frame_index & 0x00FFFFFFu);
    const uint64_t prev_pose =
        (decoded_frame_ == UINT32_MAX || (decoded_frame_ & 0x80000000u) != 0)
            ? 0ULL : uint64_t(decoded_frame_ & 0x00FFFFFFu);
    // 5x-rate tracking poses (wakeup + four sub-period samples) advance pose_id by 5 per display period.
    if (prev_pose != 0 && unpacked_pose > prev_pose + 6) {
        frames_skipped_gap_.fetch_add((unpacked_pose - prev_pose - 5) / 5, std::memory_order_relaxed);
    }
    out_pose_id = unpacked_pose;
    decoded_frame_ = frame_index;
}

void ClientEngine::SendPoseSnapshot(const XrPosef& head_pose, const XrPosef eye_views[2],
                                    const XrFovf eye_fov[2], const XrVector3f& linear_velocity,
                                    const XrVector3f& angular_velocity, bool have_velocity,
                                    bool eyes_positioned, XrTime display_time,
                                    bool have_gaze, const XrPosef& gaze_pose,
                                    bool send_face_eye) {
    // Latency-matched forward prediction relative to display_time (already at wake + S), stripping
    // any temporary +k*period OpenXR compositor buffer inflation so ATW never overshoots.
    const double frame_ms = xr_.refresh_hz() > 0.0f ? (1000.0 / double(xr_.refresh_hz())) : 12.5;
    const double s_cur = xr_.wake_slack_ms();
    const double excess_slack_ms = (natural_wake_slack_ms_ > 0.0 && s_cur >= natural_wake_slack_ms_ + frame_ms * 0.72)
        ? (std::floor(((s_cur - natural_wake_slack_ms_) / frame_ms) + 0.28) * frame_ms)
        : 0.0;
    const double lead_margin_ms = std::clamp(frame_ms * 0.55, 4.5, 9.0);
    // Do not extrapolate head rotation across multi-frame Frame-Gen render queues (35-65 ms).
    // Bound prediction by true network + codec latency plus any active adaptive jitter-buffer
    // depth (buf=1 adds +1 frame_ms, 0 ms when buf=0 on wired/clean Wi-Fi), capped at 33.0 ms
    // so rotational ATW stays crisp on fast turns without exposing black edges or overshooting.
    const double ping_min = ping_min_rtt_ms_.load(std::memory_order_relaxed);
    const double jitter_buf_ms = double(jitter_ctrl_.target_extra_depth) * frame_ms;
    const double transport_budget_ms =
        (ping_min > 0.5 && ping_min < 100.0)
            ? (ping_min + frame_ms * 1.25 + jitter_buf_ms)
            : (25.0 + jitter_buf_ms);
    const double max_pred_ms = std::clamp(transport_budget_ms, 12.0, 33.0);
    const double pred_ms = std::clamp(smoothed_rtt_ms_ - excess_slack_ms - lead_margin_ms, 0.0, max_pred_ms);
    pred_sum_ms_ += pred_ms;
    if (pred_ms > pred_max_ms_) pred_max_ms_ = pred_ms;
    pred_count_++;
    const float pred_s = have_velocity ? float(pred_ms * 0.001) : 0.0f;
    XrQuaternionf dq{0.0f, 0.0f, 0.0f, 1.0f};
    bool apply_pred = false;
    if (pred_s > 0.0005f) {
        const float wx = angular_velocity.x;
        const float wy = angular_velocity.y;
        const float wz = angular_velocity.z;
        const float wmag = std::sqrt(wx * wx + wy * wy + wz * wz);
        if (wmag > 0.02f) {
            // Soft-saturate angular prediction at 0.28 rad (~16 deg) so rapid boxing head reversals
            // (300-600 deg/s) don't overshoot and snap back on sudden deceleration.
            const float raw_angle = wmag * pred_s;
            const float angle = 0.28f * std::tanh(raw_angle / 0.28f);
            const float half = 0.5f * angle;
            const float s = std::sin(half) / wmag;
            dq = {wx * s, wy * s, wz * s, std::cos(half)};
            apply_pred = true;
        }
    }
    auto qmul_l = [](const XrQuaternionf& a, const XrQuaternionf& b) -> XrQuaternionf {
        return {
            a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
            a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
            a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z,
        };
    };
    auto qrot_v = [](const XrQuaternionf& q, const XrVector3f& v) -> XrVector3f {
        const float tx = 2.0f * (q.y * v.z - q.z * v.y);
        const float ty = 2.0f * (q.z * v.x - q.x * v.z);
        const float tz = 2.0f * (q.x * v.y - q.y * v.x);
        return {
            v.x + q.w * tx + (q.y * tz - q.z * ty),
            v.y + q.w * ty + (q.z * tx - q.x * tz),
            v.z + q.w * tz + (q.x * ty - q.y * tx),
        };
    };

    const float lin_pred_s = have_velocity ? std::min(pred_s * 0.65f, 0.032f) : 0.0f;
    XrVector3f head_dp{0.0f, 0.0f, 0.0f};
    if (lin_pred_s > 0.0005f) {
        head_dp = {
            linear_velocity.x * lin_pred_s,
            linear_velocity.y * lin_pred_s,
            linear_velocity.z * lin_pred_s,
        };
        const float dmag = std::sqrt(head_dp.x * head_dp.x + head_dp.y * head_dp.y + head_dp.z * head_dp.z);
        if (dmag > 0.06f) {
            const float clamp_s = 0.06f / dmag;
            head_dp.x *= clamp_s;
            head_dp.y *= clamp_s;
            head_dp.z *= clamp_s;
        }
    }

    const XrPosef head_pred = {
        apply_pred ? qmul_l(dq, head_pose.orientation) : head_pose.orientation,
        {
            head_pose.position.x + head_dp.x,
            head_pose.position.y + head_dp.y,
            head_pose.position.z + head_dp.z,
        }
    };
    XrPosef eyes_pred[2] = {eye_views[0], eye_views[1]};
    if (apply_pred) {
        for (int e = 0; e < 2; e++) {
            eyes_pred[e].orientation = qmul_l(dq, eyes_pred[e].orientation);
            if (eyes_positioned) {
                const XrVector3f rel{
                    eyes_pred[e].position.x - head_pose.position.x,
                    eyes_pred[e].position.y - head_pose.position.y,
                    eyes_pred[e].position.z - head_pose.position.z,
                };
                const XrVector3f rot_rel = qrot_v(dq, rel);
                eyes_pred[e].position = {
                    head_pred.position.x + rot_rel.x,
                    head_pred.position.y + rot_rel.y,
                    head_pred.position.z + rot_rel.z,
                };
            }
        }
    } else if (lin_pred_s > 0.0005f) {
        for (int e = 0; e < 2; e++) {
            eyes_pred[e].position.x += head_dp.x;
            eyes_pred[e].position.y += head_dp.y;
            eyes_pred[e].position.z += head_dp.z;
        }
    }

    const float floor_off = xr_.floor_height_offset();
    HeadSample sample;
    sample.position[0] = head_pred.position.x;
    sample.position[1] = head_pred.position.y + floor_off;
    sample.position[2] = head_pred.position.z;
    sample.orientation[0] = head_pred.orientation.x;
    sample.orientation[1] = head_pred.orientation.y;
    sample.orientation[2] = head_pred.orientation.z;
    sample.orientation[3] = head_pred.orientation.w;
    sample.linear_velocity[0] = linear_velocity.x;
    sample.linear_velocity[1] = linear_velocity.y;
    sample.linear_velocity[2] = linear_velocity.z;
    sample.angular_velocity[0] = angular_velocity.x;
    sample.angular_velocity[1] = angular_velocity.y;
    sample.angular_velocity[2] = angular_velocity.z;
    sample.fov_left = eye_fov[0].angleLeft;
    sample.fov_right = eye_fov[0].angleRight;
    sample.fov_up = eye_fov[0].angleUp;
    sample.fov_down = eye_fov[0].angleDown;
    sample.fov2_left = eye_fov[1].angleLeft;
    sample.fov2_right = eye_fov[1].angleRight;
    sample.fov2_up = eye_fov[1].angleUp;
    sample.fov2_down = eye_fov[1].angleDown;
    sample.eye_left_pos[0] = eyes_pred[0].position.x;
    sample.eye_left_pos[1] = eyes_pred[0].position.y + floor_off;
    sample.eye_left_pos[2] = eyes_pred[0].position.z;
    sample.eye_right_pos[0] = eyes_pred[1].position.x;
    sample.eye_right_pos[1] = eyes_pred[1].position.y + floor_off;
    sample.eye_right_pos[2] = eyes_pred[1].position.z;
    sample.eye_left_rot[0] = eyes_pred[0].orientation.x;
    sample.eye_left_rot[1] = eyes_pred[0].orientation.y;
    sample.eye_left_rot[2] = eyes_pred[0].orientation.z;
    sample.eye_left_rot[3] = eyes_pred[0].orientation.w;
    sample.eye_right_rot[0] = eyes_pred[1].orientation.x;
    sample.eye_right_rot[1] = eyes_pred[1].orientation.y;
    sample.eye_right_rot[2] = eyes_pred[1].orientation.z;
    sample.eye_right_rot[3] = eyes_pred[1].orientation.w;
    sample.eyes_valid = eyes_positioned;
    sample.refresh_hz = xr_.refresh_hz();
    sample.device_time_us = display_time / 1000;
    sample.pose_id = next_pose_id_++;
    last_sent_pose_id_ = sample.pose_id;
    sample.valid = true;

    RenderedPose& asked = pose_ring_[sample.pose_id % kPoseRingSize];
    asked.pose_id = sample.pose_id;
    asked.sent_ms = NowMs();
    for (int e = 0; e < 2; e++) {
        asked.views[e] = eyes_pred[e];
        asked.fov[e] = eye_fov[e];
    }
    if (pose_history_count_ < kPoseRingSize) pose_history_count_++;
    newest_pose_id_ = sample.pose_id;
    oldest_pose_id_ = (newest_pose_id_ >= kPoseRingSize) ? (newest_pose_id_ - kPoseRingSize + 1) :
                      (oldest_pose_id_ == 0 ? sample.pose_id : oldest_pose_id_);

    // SteamVR already extrapolates DriverPose_t controllers by ~1.8-2.0 display periods using
    // linear/angular velocity; only pre-extrapolate the remaining non-SteamVR latency here.
    const double steamvr_pred_ms = frame_ms * 1.80;
    const float ctrl_pred_s = have_velocity
        ? float(std::clamp((pred_ms - steamvr_pred_ms) * 0.001, 0.0, 0.020))
        : 0.0f;
    auto predict_ctrl_quat = [&](const float q_arr[4], const float w_arr[3], float out[4]) {
        if (ctrl_pred_s > 0.0005f) {
            const float wx = w_arr[0], wy = w_arr[1], wz = w_arr[2];
            const float wmag = std::sqrt(wx * wx + wy * wy + wz * wz);
            if (wmag > 0.02f) {
                const float angle = std::min(0.35f, wmag * ctrl_pred_s);
                const float half = 0.5f * angle;
                const float s = std::sin(half) / wmag;
                const XrQuaternionf cdq{wx * s, wy * s, wz * s, std::cos(half)};
                const XrQuaternionf cq{q_arr[0], q_arr[1], q_arr[2], q_arr[3]};
                const XrQuaternionf res = qmul_l(cdq, cq);
                out[0] = res.x; out[1] = res.y; out[2] = res.z; out[3] = res.w;
                return;
            }
        }
        for (int i = 0; i < 4; i++) out[i] = q_arr[i];
    };

    ControllerSample hands[2];
    for (int h = 0; h < 2; h++) {
        const auto& src = xr_.hand(h);
        auto& dst = hands[h];
        float cdp[3]{0.0f, 0.0f, 0.0f};
        if (src.active && ctrl_pred_s > 0.0005f) {
            for (int i = 0; i < 3; i++) cdp[i] = src.linear_velocity[i] * ctrl_pred_s;
            const float cmag = std::sqrt(cdp[0] * cdp[0] + cdp[1] * cdp[1] + cdp[2] * cdp[2]);
            if (cmag > 0.06f) {
                const float cs = 0.06f / cmag;
                for (int i = 0; i < 3; i++) cdp[i] *= cs;
            }
        }
        for (int i = 0; i < 3; i++) {
            dst.grip_position[i] = src.grip_position[i] + cdp[i];
            dst.aim_position[i] = src.aim_position[i] + cdp[i];
            dst.linear_velocity[i] = src.linear_velocity[i];
            dst.angular_velocity[i] = src.angular_velocity[i];
        }
        if (src.active) {
            predict_ctrl_quat(src.grip_orientation, src.angular_velocity, dst.grip_orientation);
            predict_ctrl_quat(src.aim_orientation, src.angular_velocity, dst.aim_orientation);
        } else {
            for (int i = 0; i < 4; i++) {
                dst.grip_orientation[i] = src.grip_orientation[i];
                dst.aim_orientation[i] = src.aim_orientation[i];
            }
        }
        dst.buttons = src.buttons;
        dst.trigger = src.trigger;
        dst.grip = src.squeeze;
        dst.thumbstick_x = src.thumbstick_x;
        dst.thumbstick_y = src.thumbstick_y;
        dst.active = src.active;
    }
    const bool both_sticks =
        xr_.hand(0).active && (xr_.hand(0).buttons & kThumbstickClick) != 0 &&
        xr_.hand(1).active && (xr_.hand(1).buttons & kThumbstickClick) != 0;
    if (both_sticks && !prev_both_sticks_) {
        hud_.ToggleLocal(presenter_);
    }
    prev_both_sticks_ = both_sticks;
    {
        uint8_t huds_pkt[6];
        if (hud_.PollOutgoingHudStatePacket(static_cast<uint64_t>(NowMs()), huds_pkt)) {
            DatagramHeader hdr{};
            hdr.version = kProtocolVersion;
            hdr.channel = Channel::Control;
            hdr.flags = 0;
            hdr.session_id = kSessionId;
            hdr.sequence = control_tx_seq_++;
            hdr.frame_index = hdr.sequence;
            uint8_t dgram[kDatagramHeaderSize + sizeof(huds_pkt) + kTagSize];
            ProtectDatagramWithEpoch(keys_, hdr, huds_pkt, sizeof(huds_pkt), dgram);
            SendSessionDatagram(dgram, sizeof(dgram));
        }
    }

    GazeSample gaze;
    if (have_gaze) {
        gaze.position[0] = gaze_pose.position.x;
        gaze.position[1] = gaze_pose.position.y;
        gaze.position[2] = gaze_pose.position.z;
        gaze.orientation[0] = gaze_pose.orientation.x;
        gaze.orientation[1] = gaze_pose.orientation.y;
        gaze.orientation[2] = gaze_pose.orientation.z;
        gaze.orientation[3] = gaze_pose.orientation.w;
        gaze.valid = true;
    }
    // Coalesce PoseFrame + 360-byte PLFE into a single Channel::Tracking datagram once per display
    // period (BeginFrame) to halve uplink Wi-Fi TXOPs; mid-pose eye gaze travels in PoseFrame alone.
    if (send_face_eye && xr_.face_eye().AnyValid()) {
        FaceEyeSample fe = xr_.face_eye();
        fe.pose_id = sample.pose_id;
        tracking_.SendWithFaceEye(sample, &hands[0], &hands[1], have_gaze ? &gaze : nullptr, &fe);
    } else {
        tracking_.Send(sample, &hands[0], &hands[1], have_gaze ? &gaze : nullptr);
    }
    if (send_face_eye && xr_.has_hand_tracking_packet()) {
        tracking_.SendHandTracking(xr_.hand_tracking_packet());
    }

    if (!logged_tracking_) {
        logged_tracking_ = true;
        const float dx = sample.eye_right_pos[0] - sample.eye_left_pos[0];
        const float dy = sample.eye_right_pos[1] - sample.eye_left_pos[1];
        const float dz = sample.eye_right_pos[2] - sample.eye_left_pos[2];
        const float baseline = std::sqrt(dx * dx + dy * dy + dz * dz);
        CLOG("tracking: first pose sent (id=%llu, velocity=%s, fov L%.3f R%.3f U%.3f D%.3f)",
             (unsigned long long)sample.pose_id, have_velocity ? "valid" : "ZERO",
             sample.fov_left, sample.fov_right, sample.fov_up, sample.fov_down);
        CLOG("tracking: eyes %s, L(%.4f,%.4f,%.4f) R(%.4f,%.4f,%.4f) baseline %.4f m",
             sample.eyes_valid ? "positioned" : "NOT positioned (PC keeps its nominal IPD)",
             sample.eye_left_pos[0], sample.eye_left_pos[1], sample.eye_left_pos[2],
             sample.eye_right_pos[0], sample.eye_right_pos[1], sample.eye_right_pos[2],
             baseline);
    }
}

void ClientEngine::FlushPendingHaptics() {
    PendingHaptic local[2]{};
    {
        std::lock_guard<std::mutex> hlk(haptic_mutex_);
        for (int h = 0; h < 2; ++h) {
            if (pending_haptics_[h].pending) {
                local[h] = pending_haptics_[h];
                pending_haptics_[h].pending = false;
            }
        }
    }
    for (int h = 0; h < 2; ++h) {
        if (local[h].pending) {
            xr_.ApplyHaptic(h, local[h].duration_s, local[h].frequency_hz, local[h].amplitude);
        }
    }
}

void ClientEngine::FlushMicAudio() {
    if (!HasSessionTransport() || !video_peer_known_.load()) return;

    const bool focused = xr_.session_focused();
    const bool focus_regained = focused && !mic_prev_focused_;
    mic_prev_focused_ = focused;
    if (!focused) {
        mic_watchdog_window_start_ns_ = 0;
        mic_watchdog_window_pkts_ = 0;
    }

    if (focus_regained) {
        // Always reset retry budget on focus regain (e.g. after dismissing an Android
        // RECORD_AUDIO permission dialog or returning from OS audio settings).
        mic_start_retries_ = 0;
        mic_last_start_attempt_ms_ = SteadyNowMs();
        if (mic_.is_running()) {
            CLOG("audio mic: OpenXR focus regained; restarting AAudio input stream");
            mic_.Stop();
        } else {
            CLOG("audio mic: OpenXR focus regained; retrying AAudio input stream start");
        }
        mic_has_prev_ = false;
        mic_watchdog_window_start_ns_ = 0;
        mic_watchdog_window_pkts_ = 0;
        if (!mic_.Start()) {
            CLOG("audio mic: failed to start AAudio input stream after focus regain");
            return;
        }
    }

    if (mic_.ConsumeRestartRequest()) {
        CLOG("audio mic: restarting disconnected AAudio input stream");
        mic_.Stop();
        mic_has_prev_ = false;
        mic_last_start_attempt_ms_ = SteadyNowMs();
        if (!mic_.Start()) {
            CLOG("audio mic: failed to restart AAudio input stream");
            return;
        }
    }
    if (!mic_.is_running()) {
        constexpr int kMaxMicAutoRetries = 5;
        constexpr double kMicRetryCooldownMs = 3000.0;
        const double now_ms = SteadyNowMs();
        if (focused && mic_start_retries_ < kMaxMicAutoRetries &&
            (mic_last_start_attempt_ms_ <= 0.0 || (now_ms - mic_last_start_attempt_ms_) >= kMicRetryCooldownMs)) {
            mic_last_start_attempt_ms_ = now_ms;
            mic_start_retries_++;
            if (mic_.Start()) {
                CLOG("audio mic: AAudio input started on retry %d/%d", mic_start_retries_, kMaxMicAutoRetries);
                mic_start_retries_ = 0;
            }
        }
        if (!mic_.is_running()) return;
    }

    auto send_chunk = [&](uint32_t chunk_seq, uint16_t flags, const int16_t* samples, size_t n) {
        const size_t plain_len = 8 + n * sizeof(int16_t);
        uint8_t plain[8 + AudioCapturer::kChunkFrames * sizeof(int16_t)];
        const uint32_t sr = mic_.ActualSampleRate();
        const uint16_t ch = AudioCapturer::kChannels;
        plain[0] = uint8_t(sr);
        plain[1] = uint8_t(sr >> 8);
        plain[2] = uint8_t(sr >> 16);
        plain[3] = uint8_t(sr >> 24);
        plain[4] = uint8_t(ch);
        plain[5] = uint8_t(ch >> 8);
        plain[6] = uint8_t(flags);
        plain[7] = uint8_t(flags >> 8);
        std::memcpy(plain + 8, samples, n * sizeof(int16_t));

        DatagramHeader hdr{};
        hdr.version = kProtocolVersion;
        hdr.channel = Channel::Audio;
        hdr.flags = 0;
        hdr.session_id = kSessionId;
        // Every transmitted datagram must use a strictly unique sequence for AEAD nonce + replay protection.
        hdr.sequence = mic_tx_seq_++;
        hdr.frame_index = chunk_seq;
        uint8_t dgram[kDatagramHeaderSize + sizeof(plain) + kTagSize];
        ProtectDatagramWithEpoch(keys_, hdr, plain, plain_len, dgram);
        SendSessionDatagram(dgram, kDatagramHeaderSize + plain_len + kTagSize);
    };

    int16_t pcm[AudioCapturer::kChunkFrames];
    for (int iter = 0; iter < 4; ++iter) {
        if (!mic_.PopExactChunk(pcm, AudioCapturer::kChunkFrames)) {
            break;
        }
        const uint32_t chunk_seq = mic_frame_index_++;
        send_chunk(chunk_seq, kAudioFlagPcm16, pcm, AudioCapturer::kChunkFrames);
        ++mic_packets_sent_;

        // Send a redundant copy of the previous 10 ms block to recover isolated UDP drops.
        if (mic_has_prev_) {
            send_chunk(mic_prev_frame_index_, kAudioFlagPcm16 | kAudioFlagRedundant,
                       mic_prev_pcm_, AudioCapturer::kChunkFrames);
        }

        std::memcpy(mic_prev_pcm_, pcm, sizeof(pcm));
        mic_prev_frame_index_ = chunk_seq;
        mic_has_prev_ = true;

        if ((mic_packets_sent_ % 500) == 0) {
            CLOG("mic tx=%llu ovf=%llu sr=%u",
                 static_cast<unsigned long long>(mic_packets_sent_),
                 static_cast<unsigned long long>(mic_.OverflowCount()),
                 mic_.ActualSampleRate());
        }
    }

    const int64_t now_ns = NowNs();
    if (mic_watchdog_window_start_ns_ == 0) {
        mic_watchdog_window_start_ns_ = now_ns;
        mic_watchdog_window_pkts_ = mic_packets_sent_;
    } else if (now_ns - mic_watchdog_window_start_ns_ >= 2'000'000'000LL) {
        const uint64_t delta_pkts = mic_packets_sent_ - mic_watchdog_window_pkts_;
        const double elapsed_s = static_cast<double>(now_ns - mic_watchdog_window_start_ns_) * 1e-9;
        const double pkt_rate = static_cast<double>(delta_pkts) / elapsed_s;
        mic_watchdog_window_start_ns_ = now_ns;
        mic_watchdog_window_pkts_ = mic_packets_sent_;
        if (focused && pkt_rate < 80.0) {
            CLOG("audio mic: capture cadence degraded (%.1f pkt/s < 80.0 pkt/s); restarting AAudio input",
                 pkt_rate);
            mic_.Stop();
            mic_has_prev_ = false;
            mic_watchdog_window_start_ns_ = 0;
            mic_watchdog_window_pkts_ = 0;
            if (!mic_.Start()) {
                CLOG("audio mic: failed to restart AAudio input after cadence drop");
            }
        }
    }
}

void ClientEngine::SendDeviceProfileControl() {
    if (!HasSessionTransport() || !video_peer_known_.load() || device_profile_sent_) return;
    xr_.RefreshActiveInteractionProfile();
    const auto& tr = xr_.device_traits();
    auto map_family = [](const std::string& fam) {
        using CF = PyrolinkVR::Protocol::ControllerFamily;
        if (fam == "Quest1") return CF::Quest1;
        if (fam == "Quest2") return CF::Quest2;
        if (fam == "Quest3") return CF::Quest3;
        if (fam == "Quest3S") return CF::Quest3S;
        if (fam == "QuestPro") return CF::QuestPro;
        if (fam == "PlayForDreamMR") return CF::PlayForDreamMR;
        if (fam == "PicoNeo3") return CF::Pico3;
        if (fam == "Pico4") return CF::Pico4;
        if (fam == "Pico4Ultra") return CF::Pico4Ultra;
        if (fam == "ViveFocus") return CF::ViveFocus;
        if (fam == "SteamFrame") return CF::SteamFrame;
        return CF::Generic;
    };
    flatbuffers::FlatBufferBuilder b(512);
    auto dp = PyrolinkVR::Protocol::CreateDeviceProfileDirect(
        b,
        map_family(tr.controller_family),
        tr.prefer_stage_space,
        tr.manufacturer.c_str(),
        tr.model.c_str(),
        tr.device.c_str(),
        tr.runtime_name.c_str(),
        tr.active_interaction_profile.c_str());
    auto msg = PyrolinkVR::Protocol::CreateControlMessage(
        b, PyrolinkVR::Protocol::ControlPayload::DeviceProfile, dp.Union());
    b.Finish(msg);
    const size_t fb_size = b.GetSize();
    if (4 + fb_size > kMaxPayloadSize) return;

    std::vector<uint8_t> plain(4 + fb_size);
    std::memcpy(plain.data(), "PLCM", 4);
    std::memcpy(plain.data() + 4, b.GetBufferPointer(), fb_size);

    DatagramHeader hdr{};
    hdr.version = kProtocolVersion;
    hdr.channel = Channel::Control;
    hdr.flags = 0;
    hdr.session_id = kSessionId;
    hdr.sequence = control_tx_seq_++;
    hdr.frame_index = hdr.sequence;
    std::vector<uint8_t> dgram(kDatagramHeaderSize + plain.size() + kTagSize);
    ProtectDatagramWithEpoch(keys_, hdr, plain.data(), plain.size(), dgram.data());
    SendSessionDatagram(dgram.data(), dgram.size());
    device_profile_sent_ = true;
}

void ClientEngine::MaybeSendBatteryStatusControl() {
    if (!HasSessionTransport() || !video_peer_known_.load()) return;
    const uint8_t hmd_pct = battery_hmd_pct_.load(std::memory_order_relaxed);
    const bool hmd_chg = battery_hmd_chg_.load(std::memory_order_relaxed);
    const uint8_t left_pct = battery_left_pct_.load(std::memory_order_relaxed);
    const bool left_chg = battery_left_chg_.load(std::memory_order_relaxed);
    const uint8_t right_pct = battery_right_pct_.load(std::memory_order_relaxed);
    const bool right_chg = battery_right_chg_.load(std::memory_order_relaxed);

    if (hmd_pct == 255 && left_pct == 255 && right_pct == 255) return;

    const double now_ms = NowMs();
    auto pct_changed = [](uint8_t a, uint8_t b) {
        if (a == 255 || b == 255) return a != b;
        return std::abs(int(a) - int(b)) >= 2;
    };
    const bool changed = pct_changed(hmd_pct, last_sent_hmd_pct_) || (hmd_chg != last_sent_hmd_chg_) ||
                         pct_changed(left_pct, last_sent_left_pct_) || (left_chg != last_sent_left_chg_) ||
                         pct_changed(right_pct, last_sent_right_pct_) || (right_chg != last_sent_right_chg_);
    // Send immediately after handshake, retry at +2 s and +5 s in case of startup burst loss,
    // then send on >=2% or charging edge, plus a 15 s steady-state heartbeat.
    const bool initial_or_retry = (battery_sent_count_ == 0) ||
                                  (battery_sent_count_ == 1 && (now_ms - last_battery_send_ms_) >= 2000.0) ||
                                  (battery_sent_count_ == 2 && (now_ms - last_battery_send_ms_) >= 3000.0);
    const bool heartbeat = (now_ms - last_battery_send_ms_) >= 15000.0;
    if (!initial_or_retry && !changed && !heartbeat) return;

    flatbuffers::FlatBufferBuilder b(128);
    auto bs = PyrolinkVR::Protocol::CreateBatteryStatus(
        b, hmd_pct, hmd_chg, left_pct, left_chg, right_pct, right_chg);
    auto msg = PyrolinkVR::Protocol::CreateControlMessage(
        b, PyrolinkVR::Protocol::ControlPayload::BatteryStatus, bs.Union());
    b.Finish(msg);
    const size_t fb_size = b.GetSize();
    if (4 + fb_size > kMaxPayloadSize) return;

    std::vector<uint8_t> plain(4 + fb_size);
    std::memcpy(plain.data(), "PLCM", 4);
    std::memcpy(plain.data() + 4, b.GetBufferPointer(), fb_size);

    DatagramHeader hdr{};
    hdr.version = kProtocolVersion;
    hdr.channel = Channel::Control;
    hdr.flags = 0;
    hdr.session_id = kSessionId;
    hdr.sequence = control_tx_seq_++;
    hdr.frame_index = hdr.sequence;
    std::vector<uint8_t> dgram(kDatagramHeaderSize + plain.size() + kTagSize);
    ProtectDatagramWithEpoch(keys_, hdr, plain.data(), plain.size(), dgram.data());
    SendSessionDatagram(dgram.data(), dgram.size());

    if (battery_sent_count_ == 0 || changed) {
        CLOG("battery: sent hmd=%u%%(chg=%d) L=%u%% R=%u%%",
             (unsigned)hmd_pct, hmd_chg ? 1 : 0, (unsigned)left_pct, (unsigned)right_pct);
    }
    battery_sent_count_++;
    last_battery_send_ms_ = now_ms;
    last_sent_hmd_pct_ = hmd_pct;
    last_sent_hmd_chg_ = hmd_chg;
    last_sent_left_pct_ = left_pct;
    last_sent_left_chg_ = left_chg;
    last_sent_right_pct_ = right_pct;
    last_sent_right_chg_ = right_chg;
}

void ClientEngine::MaybeSendMidPose() {
    if (!video_peer_known_.load() || last_wake_ms_ <= 0.0) return;
    if (mid_pose_wake_ms_ != last_wake_ms_) {
        mid_pose_wake_ms_ = last_wake_ms_;
        sub_poses_sent_ = 0;
    }
    if (sub_poses_sent_ >= 4) return;
    sub_poses_sent_++;
    const int64_t elapsed_ns = std::max<int64_t>(0, NowNs() - last_wake_ns_);
    XrSessionManager::TrackedPoseSnapshot snap{};
    if (xr_.SamplePoseAtElapsedNs(elapsed_ns, snap) && snap.have_pose) {
        if (snap.have_gaze && xr_.have_gaze) {
            static uint32_t mid_gaze_total = 0;
            static uint32_t mid_gaze_changed = 0;
            static bool mid_gaze_logged = false;
            if (!mid_gaze_logged) {
                mid_gaze_total++;
                const float dq =
                    std::abs(snap.gaze_pose.orientation.x - xr_.gaze_pose.orientation.x) +
                    std::abs(snap.gaze_pose.orientation.y - xr_.gaze_pose.orientation.y) +
                    std::abs(snap.gaze_pose.orientation.z - xr_.gaze_pose.orientation.z) +
                    std::abs(snap.gaze_pose.orientation.w - xr_.gaze_pose.orientation.w);
                if (dq > 1e-5f) mid_gaze_changed++;
                if (mid_gaze_total >= 120) {
                    mid_gaze_logged = true;
                    CLOG("eye tracking: mid-pose fresh gaze %u/%u changed vs BeginFrame",
                         mid_gaze_changed, mid_gaze_total);
                }
            }
        }
        // Never resend stale BeginFrame gaze under the mid-pose timestamp; only send fresh gaze.
        SendPoseSnapshot(snap.head_pose, snap.eye_views, snap.eye_fov,
                         snap.linear_velocity, snap.angular_velocity,
                         snap.have_velocity, snap.eyes_positioned, snap.display_time,
                         snap.have_gaze, snap.gaze_pose, /*send_face_eye=*/false);
    }
}

void ClientEngine::PumpVortexAudio(bool force_step) {
    if (turn_off_animation_.load(std::memory_order_relaxed)) return;
    if (!vortex_sfx_active_.load(std::memory_order_relaxed)) return;
    VortexAudioSynth::Phase synth_phase = VortexAudioSynth::Phase::Done;
    switch (transition_phase_) {
        case TransitionPhase::Connecting: synth_phase = VortexAudioSynth::Phase::Connecting; break;
        case TransitionPhase::FlashIn:    synth_phase = VortexAudioSynth::Phase::FlashIn; break;
        case TransitionPhase::FlashOut:   synth_phase = VortexAudioSynth::Phase::FlashOut; break;
        case TransitionPhase::Streaming:  return;
    }
    const double now = NowMs();
    double dt_ms = 0.0;
    if (last_vortex_audio_ms_ <= 0.0) {
        dt_ms = 42.0;
        last_vortex_audio_ms_ = now;
    } else {
        const double elapsed = now - last_vortex_audio_ms_;
        if (!force_step && elapsed < 16.0) return;
        dt_ms = force_step ? std::clamp(elapsed, 12.0, 48.0) : std::min(48.0, elapsed);
        last_vortex_audio_ms_ = now;
    }
    vortex_audio_.GenerateStep(synth_phase, dt_ms, [&](const int16_t* pcm, size_t frames) {
        audio_.PushPcm(pcm, frames, AudioPlayer::kDefaultSampleRate, AudioPlayer::kDefaultChannels);
    });
}

// Compute head-parallel bounding aspect ratio so canted displays (e.g. PFD MR +/-4 deg)
// report the exact same aspect ratio (~1.30165) as SteamVR's parallel_proj=1 target.
// Projects the 4 frustum corner rays through the relative eye-to-head rotation onto the
// head-parallel plane (z = -1), identical to vr_math.h::compute_eye_reproj.
static float ComputeParallelEyeAspect(const XrFovf& fov, const XrQuaternionf& eye_to_head_rot) {
    const float l = std::tan(fov.angleLeft);
    const float r = std::tan(fov.angleRight);
    const float u = std::tan(fov.angleUp);
    const float d = std::tan(fov.angleDown);
    const float raw_h = u - d;
    if (raw_h <= 0.001f) return 1.0f;

    // Rotate the 4 frustum corner rays (x, y, -1) by eye_to_head_rot.
    const float qx = eye_to_head_rot.x, qy = eye_to_head_rot.y;
    const float qz = eye_to_head_rot.z, qw = eye_to_head_rot.w;
    const float r00 = 1.0f - 2.0f * (qy * qy + qz * qz);
    const float r01 = 2.0f * (qx * qy - qz * qw);
    const float r02 = 2.0f * (qx * qz + qy * qw);
    const float r10 = 2.0f * (qx * qy + qz * qw);
    const float r11 = 1.0f - 2.0f * (qx * qx + qz * qz);
    const float r12 = 2.0f * (qy * qz - qx * qw);
    const float r20 = 2.0f * (qx * qz - qy * qw);
    const float r21 = 2.0f * (qy * qz + qx * qw);
    const float r22 = 1.0f - 2.0f * (qx * qx + qy * qy);

    const float corners[4][2] = {{l, u}, {r, u}, {l, d}, {r, d}};
    float min_x = 1e9f, max_x = -1e9f, min_y = 1e9f, max_y = -1e9f;
    for (int i = 0; i < 4; ++i) {
        const float vx = corners[i][0], vy = corners[i][1], vz = -1.0f;
        const float hx = r00 * vx + r01 * vy + r02 * vz;
        const float hy = r10 * vx + r11 * vy + r12 * vz;
        const float hz = r20 * vx + r21 * vy + r22 * vz;
        if (hz >= -1e-4f) return (r - l) / raw_h;
        const float tx = hx / (-hz);
        const float ty = hy / (-hz);
        if (tx < min_x) min_x = tx;
        if (tx > max_x) max_x = tx;
        if (ty < min_y) min_y = ty;
        if (ty > max_y) max_y = ty;
    }
    const float span_y = max_y - min_y;
    return (span_y > 0.001f) ? ((max_x - min_x) / span_y) : ((r - l) / raw_h);
}

bool ClientEngine::RenderVortexFrame(float white_fade, bool lobby_backdrop,
                                     const VortexRenderer::OverlayQuad* eye0_overlays, uint32_t eye0_count,
                                     const VortexRenderer::OverlayQuad* eye1_overlays, uint32_t eye1_count,
                                     double custom_start_ms, float custom_intensity,
                                     const LobbyPresenter::QuadLayerInfo* quad_layer) {
    static_assert(XrSessionManager::kLobbyQuadWidth == VortexRenderer::kPanelWidth &&
                  XrSessionManager::kLobbyQuadHeight == VortexRenderer::kPanelHeight,
                  "OpenXR lobby quad swapchain must match VortexRenderer panel dimensions");
    if (!vortex_.is_ready() || xr_.eye_count() == 0) return false;
    if (xr_.have_pose) {
        // Head-parallel bounding aspect so canted displays (e.g. PFD MR +/-4 deg) report the
        // same aspect SteamVR renders at with parallel_proj=1 instead of the raw canted span.
        XrQuaternionf rel_eye0_rot{0.0f, 0.0f, 0.0f, 1.0f};
        {
            auto norm_q = [](const XrQuaternionf& q) -> XrQuaternionf {
                const float n = std::sqrt(q.w * q.w + q.x * q.x + q.y * q.y + q.z * q.z);
                return (n > 1e-6f) ? XrQuaternionf{q.x / n, q.y / n, q.z / n, q.w / n}
                                   : XrQuaternionf{0.0f, 0.0f, 0.0f, 1.0f};
            };
            const XrQuaternionf head = norm_q(xr_.head_pose.orientation);
            const XrQuaternionf head_inv{-head.x, -head.y, -head.z, head.w};
            const XrQuaternionf eye_q = norm_q(xr_.eye_view(0).orientation);
            rel_eye0_rot = norm_q({
                head_inv.w * eye_q.x + head_inv.x * eye_q.w + head_inv.y * eye_q.z - head_inv.z * eye_q.y,
                head_inv.w * eye_q.y - head_inv.x * eye_q.z + head_inv.y * eye_q.w + head_inv.z * eye_q.x,
                head_inv.w * eye_q.z + head_inv.x * eye_q.y - head_inv.y * eye_q.x + head_inv.z * eye_q.w,
                head_inv.w * eye_q.w - head_inv.x * eye_q.x - head_inv.y * eye_q.y - head_inv.z * eye_q.z,
            });
        }
        const float asp = ComputeParallelEyeAspect(xr_.eye_fov[0], rel_eye0_rot);
        if (std::isfinite(asp) && asp >= 0.5f && asp <= 2.5f) {
            eye_aspect_.store(asp, std::memory_order_relaxed);
        }
        const float auto_eye_h = xr_.PreviewAutoEyeHeightMeters();
        if (auto_eye_h > 0.05f) {
            live_eye_height_m_.store(auto_eye_h, std::memory_order_relaxed);
        }
    }
    if (auto_res_height_.load(std::memory_order_relaxed) == 0) {
        uint32_t panel_h = xr_.device_traits().swapchain_floor_h;
        if (panel_h == 0) panel_h = xr_.device_traits().native_panel_eye_width;
        if (panel_h == 0 && xr_.eye_count() > 0) panel_h = xr_.eye_height(0);
        const int auto_h = ComputeAutoResolutionHeight(xr_.device_traits().native_panel_eye_width, panel_h);
        if (auto_h > 0) auto_res_height_.store(auto_h, std::memory_order_relaxed);
    }
    {
        const float live_hz = xr_.refresh_hz();
        int rounded_hz = auto_refresh_hz_.load(std::memory_order_relaxed);
        if (std::isfinite(live_hz) && live_hz >= 50.0f && live_hz <= 240.0f) {
            rounded_hz = static_cast<int>(std::lround(live_hz));
            auto_refresh_hz_.store(rounded_hz, std::memory_order_relaxed);
        }
        const auto& drm_rates = xr_.device_traits().drm_refresh_rates;
        if (xr_.refresh_rates_enumerated() || !drm_rates.empty()) {
            const bool is_steam_frame = (xr_.device_traits().controller_family == "SteamFrame");
            const std::vector<int> choices = BuildLobbyRefreshRateOptions(
                is_steam_frame, xr_.supported_refresh_rates(), rounded_hz, drm_rates);
            std::lock_guard<std::mutex> lk(supported_refresh_rates_mu_);
            if (choices != supported_refresh_rates_) {
                supported_refresh_rates_ = choices;
            }
        }
    }
    const bool direct_staging_quad =
        quad_layer && quad_layer->valid && xr_.supports_lobby_quad() &&
        xr_.lobby_quad_has_transfer_dst() &&
        xr_.swapchain_format() == VK_FORMAT_R8G8B8A8_SRGB &&
        xr_.lobby_quad_width() == VortexRenderer::kPanelWidth &&
        xr_.lobby_quad_height() == VortexRenderer::kPanelHeight;
    if (!vortex_.BeginFrame(direct_staging_quad)) return false;

    auto qmul = [](const float a[4], const float b[4], float out[4]) {
        out[0] = a[3] * b[0] + a[0] * b[3] + a[1] * b[2] - a[2] * b[1];
        out[1] = a[3] * b[1] - a[0] * b[2] + a[1] * b[3] + a[2] * b[0];
        out[2] = a[3] * b[2] + a[0] * b[1] - a[1] * b[0] + a[2] * b[3];
        out[3] = a[3] * b[3] - a[0] * b[0] - a[1] * b[1] - a[2] * b[2];
    };
    auto qrot = [](const float q[4], const float v[3], float out[3]) {
        const float tx = 2.0f * (q[1] * v[2] - q[2] * v[1]);
        const float ty = 2.0f * (q[2] * v[0] - q[0] * v[2]);
        const float tz = 2.0f * (q[0] * v[1] - q[1] * v[0]);
        out[0] = v[0] + q[3] * tx + (q[1] * tz - q[2] * ty);
        out[1] = v[1] + q[3] * ty + (q[2] * tx - q[0] * tz);
        out[2] = v[2] + q[3] * tz + (q[0] * ty - q[1] * tx);
    };

    if (!vortex_yaw_inited_ && xr_.have_pose) {
        const float hq[4] = {
            xr_.head_pose.orientation.x, xr_.head_pose.orientation.y,
            xr_.head_pose.orientation.z, xr_.head_pose.orientation.w
        };
        const float fwd[3] = {0.0f, 0.0f, -1.0f};
        float wf[3]{};
        qrot(hq, fwd, wf);
        const float xz = std::sqrt(wf[0] * wf[0] + wf[2] * wf[2]);
        if (xz > 1e-4f) {
            const float yaw = std::atan2(-wf[0], -wf[2]);
            const float half = -0.5f * yaw;
            vortex_yaw_inv_[0] = 0.0f;
            vortex_yaw_inv_[1] = std::sin(half);
            vortex_yaw_inv_[2] = 0.0f;
            vortex_yaw_inv_[3] = std::cos(half);
            vortex_yaw_inited_ = true;
        }
    }

    const double start_ms = custom_start_ms >= 0.0 ? custom_start_ms : vortex_start_ms_;
    const float time_sec = lobby_backdrop
        ? (float)((NowMs() - start_ms) * 0.00035)
        : (float)((NowMs() - start_ms) * 0.001);
    const float intensity = lobby_backdrop
        ? 0.28f
        : (custom_intensity >= 0.0f ? custom_intensity : std::clamp(time_sec / 0.35f, 0.0f, 1.0f));

    for (uint32_t eye = 0; eye < xr_.eye_count(); eye++) {
        uint32_t image_index = 0;
        if (!xr_.AcquireEye(eye, image_index)) {
            vortex_.Cancel();
            return false;
        }
        const XrFovf& f = xr_.eye_fov[eye];
        const float tan_l = tanf(f.angleLeft);
        const float tan_r = tanf(f.angleRight);
        const float tan_u = tanf(f.angleUp);
        const float tan_d = tanf(f.angleDown);
        const float span_x = (tan_r - tan_l) > 0.01f ? (tan_r - tan_l) : 1.0f;
        const float span_y = (tan_u - tan_d) > 0.01f ? (tan_u - tan_d) : 1.0f;

        const float rc_eye[3] = {0.5f * (tan_r + tan_l), 0.5f * (tan_u + tan_d), -1.0f};
        const float rx_eye[3] = {0.5f * span_x, 0.0f, 0.0f};
        const float ry_eye[3] = {0.0f, -0.5f * span_y, 0.0f};

        float q_eye[4] = {0.0f, 0.0f, 0.0f, 1.0f};
        float ep_local[3] = {eye == 0 ? -0.032f : 0.032f, 0.0f, 0.0f};
        if (xr_.have_pose) {
            const XrPosef& ep = xr_.eye_view(eye);
            const float qe[4] = {ep.orientation.x, ep.orientation.y, ep.orientation.z, ep.orientation.w};
            qmul(vortex_yaw_inv_, qe, q_eye);
            const float dp[3] = {
                ep.position.x - xr_.head_pose.position.x,
                ep.position.y - xr_.head_pose.position.y,
                ep.position.z - xr_.head_pose.position.z,
            };
            qrot(vortex_yaw_inv_, dp, ep_local);
        }

        VortexRenderer::PushConstants pc{};
        qrot(q_eye, rc_eye, pc.basis_c);
        qrot(q_eye, rx_eye, pc.basis_rx);
        qrot(q_eye, ry_eye, pc.basis_ry);
        pc.basis_c[3] = time_sec;
        pc.basis_rx[3] = intensity;
        pc.eye_offset[0] = ep_local[0];
        pc.eye_offset[1] = ep_local[1];
        pc.eye_offset[2] = ep_local[2];
        pc.eye_offset[3] = std::clamp(white_fade, 0.0f, 1.0f);

        const VortexRenderer::OverlayQuad* ov = (eye == 0) ? eye0_overlays : eye1_overlays;
        const uint32_t ov_count = (eye == 0) ? eye0_count : eye1_count;
        const bool black_void = turn_off_animation_.load(std::memory_order_relaxed);
        const uint32_t max_off_dim = lobby_backdrop
            ? VortexRenderer::kLobbyMaxOffscreenDim
            : VortexRenderer::kMaxOffscreenDim;
        if (!vortex_.RecordEye(eye, xr_.eye_image(eye, image_index),
                               xr_.eye_width(eye), xr_.eye_height(eye),
                               xr_.eye_foveation_image(eye, image_index), pc, ov, ov_count, black_void, max_off_dim)) {
            vortex_.Cancel();
            return false;
        }
    }

    if (quad_layer && quad_layer->valid && xr_.supports_lobby_quad()) {
        bool quad_ready = xr_.lobby_quad_has_image();
        if (vortex_.has_panel_uploaded() && (vortex_.panel_quad_dirty() || !quad_ready)) {
            uint32_t lq_idx = 0;
            if (xr_.AcquireLobbyQuad(lq_idx)) {
                quad_ready = vortex_.RecordQuadPanel(
                    xr_.lobby_quad_image(lq_idx),
                    xr_.lobby_quad_width(), xr_.lobby_quad_height(),
                    xr_.lobby_quad_has_transfer_dst());
            }
        }
        if (quad_ready) {
            xr_.SetLobbyQuadLayer(quad_layer->position, quad_layer->orientation,
                                  quad_layer->width, quad_layer->height);
            if (xr_.supports_lobby_reticle()) {
                bool reticle_ready[2] = {
                    xr_.reticle_quad_has_image(0u),
                    xr_.reticle_quad_has_image(1u)
                };
                for (uint32_t h = 0; h < 2u; ++h) {
                    if (!quad_layer->reticles[h].valid) continue;
                    const uint32_t sidx = quad_layer->reticles[h].down ? 1u : 0u;
                    if (!reticle_ready[sidx] && vortex_.has_panel_uploaded()) {
                        uint32_t rq_idx = 0;
                        if (xr_.AcquireLobbyReticleQuad(sidx, rq_idx)) {
                            reticle_ready[sidx] = vortex_.RecordReticleQuad(
                                xr_.reticle_quad_image(sidx, rq_idx),
                                xr_.reticle_quad_width(), xr_.reticle_quad_height(),
                                sidx == 1u);
                        }
                    }
                    if (reticle_ready[sidx]) {
                        xr_.AddLobbyReticleQuadLayer(sidx, quad_layer->reticles[h].position,
                                                     quad_layer->orientation,
                                                     quad_layer->reticles[h].size);
                    }
                }
            }
        }
    }

    if (!vortex_.EndAndSubmit()) return false;
    xr_.EndFrame(true);
    vortex_frame_counter_++;
    if (vortex_frame_counter_ == 1 || vortex_frame_counter_ % 20 == 0) {
        CLOG("slack-trace (vortex %u): S=%.2f ms (lobby=%d)",
             vortex_frame_counter_, xr_.wake_slack_ms(), lobby_backdrop ? 1 : 0);
    }
    return true;
}

HudRuntimeInputs ClientEngine::BuildHudInputs() const {
    HudRuntimeInputs in{};
    in.first_frame_ms = first_frame_ms_;
    in.window_decoded = window_decoded_;
    in.window_presented = window_presented_;
    in.rt_fps = rt_fps_;
    in.rt_present_fps = rt_present_fps_;
    in.rt_repeat_percent = rt_repeat_percent_;
    in.rt_repeat_link_percent = rt_repeat_link_percent_;
    in.rt_repeat_pc_percent = rt_repeat_pc_percent_;
    in.rt_repeat_load_percent = rt_repeat_load_percent_;
    in.rt_frames_dropped = rt_frames_dropped_;
    in.rt_decode_ms = rt_decode_ms_;
    in.post_submit_decode_ms = active_codec_is_hybrid_.load(std::memory_order_relaxed)
        ? presenter_.gpu_decode_busy_ms()
        : -1.0;
    in.xr_refresh_hz = xr_.refresh_hz();
    in.have_gaze = xr_.have_gaze;
    in.layout_foveated = (layout_ == kLayoutFoveated);
    in.chroma444 = chroma444_;
    in.wifi_freq_mhz = wifi_freq_mhz_.load(std::memory_order_relaxed);
    in.wifi_link_mbps = wifi_link_mbps_.load(std::memory_order_relaxed);
    in.wifi_rssi_dbm = wifi_rssi_dbm_.load(std::memory_order_relaxed);
    in.transport_mode = is_wired_ethernet_
        ? HudTransportMode::Ethernet
        : (use_usb_tcp_ ? HudTransportMode::Usb : HudTransportMode::Wifi);
    in.ping_rtt_ms = ping_rtt_ms_.load(std::memory_order_relaxed);
    in.ping_min_rtt_ms = ping_min_rtt_ms_.load(std::memory_order_relaxed);
    in.pose_rtt_mean_ms = pose_rtt_count_ > 0
        ? (pose_rtt_sum_ms_ / double(pose_rtt_count_))
        : (have_decoded_frame_ ? smoothed_rtt_ms_ : 0.0);
    in.lead_mean_ms = lead_count_ > 0 ? (lead_sum_ms_ / double(lead_count_)) : hud_lead_ema_ms_;
    in.rx_span_mean_ms = stage_count_ > 0 ? (rx_span_sum_ms_ / double(stage_count_)) : hud_rx_span_ema_ms_;
    in.reproj_active = reproj_active_;
    return in;
}

void ClientEngine::RunPreDecodeWindow(int required_views) {
    (void)required_views;
    // Decode runs continuously on DecodeWorker; use the idle pre-wait interval for 5x-rate
    // (~400 Hz @ 80 Hz) tracking pose sampling, periodic HUD rasterization, and rare foveated
    // resize barriers so PC VSync always latches a <1.25 ms fresh pose regardless of phase offset.
    decode_worker_.ServicePendingResize(presenter_, stop_requested_);
    if (!have_decoded_frame_ || last_wake_ms_ <= 0.0 || !xr_.IsRunning() || xr_.session_lost() ||
        !running_.load() || stop_requested_.load()) {
        return;
    }

    const double interval_ms = xr_.refresh_hz() > 0.0f ? (1000.0 / double(xr_.refresh_hz())) : 12.5;
    const bool hud_due = hud_.IsDue(NowMs());
    const double pre_cutoff = last_wake_ms_ + std::max(2.0, interval_ms - (hud_due ? 2.2 : 1.6));
    auto sleep_until = [&](double target_ms) {
        const double bounded = std::min(target_ms, pre_cutoff);
        while (NowMs() < bounded && !stop_requested_.load() && running_.load()) {
            if (decode_worker_.has_resize_pending()) {
                decode_worker_.ServicePendingResize(presenter_, stop_requested_);
                return;
            }
            const double remain = bounded - NowMs();
            if (remain <= 0.15) break;
            const int sleep_us = int(std::min(remain, 1.2) * 1000.0);
            if (sleep_us > 100) {
                std::this_thread::sleep_for(std::chrono::microseconds(sleep_us));
            }
        }
    };

    constexpr double kMidFracs[4] = {0.20, 0.40, 0.60, 0.80};
    for (int i = 0; i < 4; ++i) {
        sleep_until(last_wake_ms_ + interval_ms * kMidFracs[i]);
        const double now_m = NowMs();
        if (xr_.session_focused() &&
            now_m >= last_wake_ms_ + interval_ms * (kMidFracs[i] - 0.04) && now_m <= pre_cutoff + 0.3) {
            MaybeSendMidPose();
        }
        if (i == 1 && hud_.IsActive(now_m)) {
            hud_.RefreshIfDue(NowMs(), BuildHudInputs(), presenter_);
        }
    }
    decode_worker_.ServicePendingResize(presenter_, stop_requested_);
}

void ClientEngine::SendSessionPingsAndFeedback() {
    if (!xr_.have_pose || !video_peer_known_.load()) return;

    const XrPosef eye_views[2] = {xr_.eye_view(0), xr_.eye_view(1)};
    SendPoseSnapshot(xr_.head_pose, eye_views, xr_.eye_fov,
                     xr_.linear_velocity, xr_.angular_velocity,
                     xr_.have_velocity, xr_.eyes_positioned, xr_.predicted_display_time,
                     xr_.have_gaze, xr_.gaze_pose);

    // Send 10 Hz link feedback on Channel::Feedback so PC ABR & Adaptive FEC react within one RTT.
    const double fb_now = NowMs();
    const double nom_period_ms = 1000.0 / std::max(30.0, double(xr_.refresh_hz()));
    const bool in_unfocused_or_refocus_grace =
        !xr_.session_focused() || (NowNs() < refocus_wait_grace_until_ns_);
    const double measured_period_ms =
        (last_wait_period_ms_ > 0.0 && last_wait_period_ms_ < nom_period_ms * 4.0)
            ? last_wait_period_ms_
            : nom_period_ms;
    const float wait_ratio = (!in_unfocused_or_refocus_grace && measured_period_ms > 0.0 && nom_period_ms > 0.0)
        ? float(std::clamp(measured_period_ms / nom_period_ms, 0.5, 4.0))
        : 1.0f;
    feedback_.MaybeSend(fb_now, sock_, peer_, keys_, xr_.refresh_hz(),
                        (uint32_t)last_sent_pose_id_,
                        frames_superseded_.load(), rt_frames_dropped_, fec_repairs_total_.load(),
                        float(presenter_.gpu_decode_busy_ms()),
                        float(ping_min_rtt_ms_.load(std::memory_order_relaxed)),
                        use_usb_tcp_ ? (usb_ctrl_tcp_.IsOpen() ? &usb_ctrl_tcp_ : &usb_tcp_) : nullptr,
                        float(presenter_.gpu_draw_ms()),
                        wait_ratio);

    // W3: Send 2 Hz lightweight Ping probe preferably inside the post-frame idle window (within 2.5 ms
    // of a frame completing) so probes measure unloaded path RTT instead of AP burst serialization,
    // with a 750 ms fallback deadline when the stream is idle or paused.
    const double since_ping_ms = (last_ping_ms_ > 0.0) ? (fb_now - last_ping_ms_) : 1e9;
    const double last_fc_ms = last_frame_complete_ms_.load(std::memory_order_relaxed);
    const bool in_idle_window = (last_fc_ms > 0.0 && fb_now >= last_fc_ms && (fb_now - last_fc_ms) <= 2.5);
    if (last_ping_ms_ <= 0.0 || (since_ping_ms >= 500.0 && (in_idle_window || since_ping_ms >= 750.0))) {
        if (HasSessionTransport()) {
            last_ping_ms_ = fb_now;
            const uint64_t now_us = (uint64_t)std::chrono::duration_cast<std::chrono::microseconds>(
                std::chrono::steady_clock::now().time_since_epoch()).count();
            uint8_t ping_plain[8];
            std::memcpy(ping_plain, &now_us, 8);
            DatagramHeader ph;
            ph.version = kProtocolVersion;
            ph.channel = Channel::Ping;
            ph.flags = 0;
            ph.session_id = kSessionId;
            ph.sequence = ping_seq_++;
            ph.frame_index = 0;
            ph.fragment_index = 0;
            ph.fragment_count = 1;
            ph.view_index = 0;
            uint8_t ping_dgram[kDatagramHeaderSize + sizeof(ping_plain) + kTagSize];
            ProtectDatagramWithEpoch(keys_, ph, ping_plain, sizeof(ping_plain), ping_dgram);
            SendSessionDatagram(ping_dgram, sizeof(ping_dgram));
        }
    }
}

bool ClientEngine::TryAcquireOrDecodeFrame(int required_views, bool& out_new_frame, uint32_t& out_frame_index,
                                           double& out_picked_ready_ms, bool& out_had_skipped,
                                           double& out_push_ms, double& out_prep_ms, double& out_decode_ms,
                                           VkCommandBuffer& out_cmd) {
    out_new_frame = false;
    out_frame_index = 0;
    out_picked_ready_ms = 0.0;
    out_had_skipped = false;
    out_push_ms = 0.0;
    out_prep_ms = 0.0;
    out_decode_ms = 0.0;
    out_cmd = VK_NULL_HANDLE;

    const uint64_t worker_failed = decode_worker_.ConsumeFailedCount();
    if (worker_failed > 0) {
        rt_frames_dropped_ += worker_failed;
        std::lock_guard<std::mutex> lk(stats_mutex_);
        stats_.frames_dropped = rt_frames_dropped_;
    }

    const double min_vortex_ms = turn_off_animation_.load(std::memory_order_relaxed)
        ? 0.0
        : (connect_from_lobby_ ? 1400.0 : 3800.0);
    constexpr double kFlashInMs = 260.0;
    if (transition_phase_ == TransitionPhase::Connecting) {
        // Wait until DecodeWorker has finished decoding Frame 1 (including any initial CDF 9/7
        // or resolution resize) so the 260 ms white flash runs stutter-free and reveals a ready frame.
        if (decode_worker_.HasDecodedFrame() && (NowMs() - vortex_start_ms_) >= min_vortex_ms) {
            if (turn_off_animation_.load(std::memory_order_relaxed)) {
                transition_phase_ = TransitionPhase::Streaming;
                transition_phase_start_ms_ = NowMs();
                natural_wake_slack_ms_ = 0.0;
                presenter_.SetWhiteFade(0.0f);
                stream_started_ms_.store(NowMs(), std::memory_order_relaxed);
                vortex_sfx_active_.store(false, std::memory_order_release);
                CLOG("transition: first stream frame decoded -> black void direct reveal");
            } else {
                transition_phase_ = TransitionPhase::FlashIn;
                transition_phase_start_ms_ = NowMs();
                PumpVortexAudio(true);
                CLOG("transition: first stream frame decoded -> braindance white flash");
            }
        }
        if (transition_phase_ == TransitionPhase::Connecting) {
            if (!vortex_.is_ready() || !RenderVortexFrame(0.0f)) {
                xr_.EndFrame(false);
            }
            return false;
        }
    }
    if (transition_phase_ == TransitionPhase::FlashIn) {
        const double elapsed = NowMs() - transition_phase_start_ms_;
        if (elapsed < kFlashInMs) {
            const float u = std::clamp(float(elapsed / kFlashInMs), 0.0f, 1.0f);
            const float fade = u * u * (3.0f - 2.0f * u);
            PumpVortexAudio();
            if (!vortex_.is_ready() || !RenderVortexFrame(fade)) {
                xr_.EndFrame(false);
            }
            return false;
        }
    }

    DecodeWorker::DecodedFrame df{};
    bool repeat_in_flight = false;
    double repeat_in_flight_age_ms = 0.0;
    bool consume_waited = false;
    const double last_vid = last_video_ms_.load();
    const double wait_period_ms = xr_.refresh_hz() > 0.0f ? (1000.0 / double(xr_.refresh_hz())) : 12.5;
    // Total GPU busy time feeds DVFS perf tiers so clocks stay boosted when decode+draw is heavy.
    const double dvfs_gpu_ms = (presenter_.gpu_decode_busy_ms() > 0.0 || presenter_.gpu_draw_ms() > 0.0)
        ? (presenter_.gpu_decode_busy_ms() * 0.75 + presenter_.gpu_draw_ms())
        : wait_period_ms * 0.30;
    // Post-wake grace budget only needs to reserve remaining post-arrival tail GPU decode + draw.
    // Direct 1-pass AHB->Eye decodes off-GPU on the video DSP (0 Vulkan decode cost).
    const double post_dec_ms = (!active_codec_is_hybrid_.load(std::memory_order_relaxed) &&
                                (presenter_.direct_ahb_active() || active_codec_is_inter_frame_.load(std::memory_order_relaxed)))
        ? presenter_.gpu_decode_busy_ms()
        : presenter_.gpu_decode_latency_ms();
    const double post_gpu_ms = (post_dec_ms > 0.0 || presenter_.gpu_draw_ms() > 0.0)
        ? (post_dec_ms * 0.75 + presenter_.gpu_draw_ms())
        : wait_period_ms * 0.30;
    const bool client_gpu_overload_repeat =
        (current_repeat_run_ > 0 &&
         last_repeat_cause_ == RepeatCause::Load &&
         !reproj_active_);
    xr_.UpdateAdaptivePerformance(
        /*is_streaming=*/true, dvfs_gpu_ms, wait_period_ms,
        client_gpu_overload_repeat, static_cast<uint64_t>(NowMs()));
    const double s_cur = xr_.wake_slack_ms();
    const double s_ref = (natural_wake_slack_ms_ > 0.0)
        ? ((s_cur > 0.0) ? std::min(s_cur, natural_wake_slack_ms_) : natural_wake_slack_ms_)
        : s_cur;
    const uint32_t rx_last = rx_last_frame_idx_.load(std::memory_order_relaxed);
    const bool has_ready_queued = HasReadyFrame();
    const double vid_age_ms = (last_vid > 0.0) ? std::max(0.0, NowMs() - last_vid) : -1.0;
    const bool wait_eligible = IsPostWakeGraceEligible(
        has_ready_queued, vid_age_ms, wait_period_ms,
        decoded_frame_ == UINT32_MAX || rx_last != decoded_frame_, current_repeat_run_,
        /*prev_lead_nonneg=*/last_decode_lead_ms_ >= 0.0,
        /*extra_buffer_frames=*/jitter_ctrl_.target_extra_depth);
    double spare_ms = 0.0;
    double spare_raw_ms = 0.0;
    const double grace_wait_ms = ComputePostWakeGraceMs(
        wait_period_ms, s_ref, post_gpu_ms, wait_eligible, &spare_ms, &spare_raw_ms);
    last_spare_raw_ms_ = spare_raw_ms;
    last_grace_cap_ms_ = spare_ms;
    const double slack_headroom = std::clamp(wait_period_ms * 0.08, 0.6, 1.1);
    double picked_decode_wall_ms = 0.0;
    double picked_decode_done_ms = 0.0;
    double picked_rx_span_ms = 0.0;
    double picked_pkt_gap_max_ms = 0.0;
    bool picked_skip_all = false;
    bool planned_hold = false;
    // In half-rate motion reprojection mode (e.g. 40 FPS @ 80 Hz or 45 FPS @ 90 Hz),
    // every alternate vsync immediately following a new stream frame (reproj_repeat_streak_ == 0)
    // is an intentional repeat vsync. Holding cleanly on that vsync locks a steady 2:1 cadence
    // and prevents grace-waiting or RequestPartialFrameFlush() from ripping the next frame out
    // of the assembler mid-flight (which caused peripheral flashing, split-pose misalignment,
    // and 1/3-vsync beat judder).
    const bool is_reproj_hold_vsync = (reproj_active_ && have_decoded_frame_ && reproj_repeat_streak_ == 0);
    const bool decode_paused_hold = decode_worker_.IsPaused() && have_decoded_frame_;
    const bool allow_partial_deadline = ShouldAllowPartialDeadlineFlush(
        layout_ == kLayoutFoveated, have_decoded_frame_, reproj_active_, use_usb_tcp_);
    const double partial_budget_ms = (allow_partial_deadline && grace_wait_ms > 2.2)
        ? std::clamp(spare_ms * 0.25, 1.2, wait_period_ms * 0.20)
        : 0.0;
    const double primary_grace_ms = std::max(0.0, grace_wait_ms - partial_budget_ms);
    bool consumed = false;
    if (is_reproj_hold_vsync || decode_paused_hold) {
        planned_hold = true;
    } else {
        consumed = decode_worker_.TryConsume(df, presenter_, primary_grace_ms,
                                             &repeat_in_flight, &repeat_in_flight_age_ms,
                                             /*allow_near_miss_wait=*/wait_eligible, &consume_waited,
                                             slack_headroom, wait_period_ms, &planned_hold);
    }
    if (!consumed && allow_partial_deadline && !planned_hold && !repeat_in_flight) {
        const double fallback_wait_ms = (partial_budget_ms > 0.0)
            ? partial_budget_ms
            : std::min(1.6, std::max(1.0, spare_ms));
        RequestPartialFrameFlush();
        bool partial_waited = false;
        consumed = decode_worker_.TryConsume(df, presenter_, fallback_wait_ms,
                                             &repeat_in_flight, &repeat_in_flight_age_ms,
                                             /*allow_near_miss_wait=*/true, &partial_waited,
                                             slack_headroom, wait_period_ms, &planned_hold);
        if (partial_waited) consume_waited = true;
    } else if (!consumed && use_usb_tcp_ && layout_ == kLayoutFoveated && have_decoded_frame_ &&
               !planned_hold && !repeat_in_flight) {
        // Refresh inflight_diag_ asynchronously for [diag repeat] without blocking or
        // retiring the assembling Framed TCP frame (TryFlushPartialFrameLocked returns false).
        RequestPartialFrameFlush();
    }
    if (consumed) {
        natural_wake_slack_ms_ = UpdateNaturalWakeSlackMs(
            natural_wake_slack_ms_, s_cur, wait_period_ms, consume_waited);
        out_new_frame = true;
        predecoded_hits_++;
        if (consume_waited) grace_wait_hits_++;
        if (df.predecoded_focus) predecoded_focus_hits_++;
        picked_decode_wall_ms = df.decode_wall_ms;
        picked_decode_done_ms = df.decode_done_ms;
        picked_rx_span_ms = df.rx_span_ms;
        picked_pkt_gap_max_ms = df.pkt_gap_max_ms;
        picked_skip_all = df.skip_all;
        if (!df.skip_all) {
            hud_rx_span_ema_ms_ = (hud_rx_span_ema_ms_ <= 0.0)
                ? df.rx_span_ms
                : (hud_rx_span_ema_ms_ * 0.90 + df.rx_span_ms * 0.10);
            decode_wall_sum_ms_ += df.decode_wall_ms;
            if (df.decode_wall_ms > decode_wall_max_ms_) decode_wall_max_ms_ = df.decode_wall_ms;
            rx_span_sum_ms_ += df.rx_span_ms;
            if (df.rx_span_ms > rx_span_max_ms_) rx_span_max_ms_ = df.rx_span_ms;
            rx_focus_sum_ms_ += df.rx_focus_ms;
            if (df.rx_focus_ms > rx_focus_max_ms_) rx_focus_max_ms_ = df.rx_focus_ms;
            if (df.pkt_gap_max_ms > rx_pkt_gap_max_ms_) rx_pkt_gap_max_ms_ = df.pkt_gap_max_ms;
            dec_q_sum_ms_ += df.dec_q_ms;
            if (df.dec_q_ms > dec_q_max_ms_) dec_q_max_ms_ = df.dec_q_ms;
            stage_count_++;
        }
        if (df.rx_span_ms > 14.0 && debug_log_.load(std::memory_order_relaxed)) {
            const double dnow = NowMs();
            if (dnow - last_diag_log_ms_ >= 1000.0) {
                last_diag_log_ms_ = dnow;
                CLOG("[diag slow-rx] frame=%u pose=%llu rx_foc=%.2f rx_tot=%.2f pkt_gap=%.2fms fec=%u size=%uKB pre_foc=%d dec_q=%.2fms",
                     df.frame_index, (unsigned long long)df.pose_id,
                     df.rx_focus_ms, df.rx_span_ms, df.pkt_gap_max_ms,
                     df.fec_repairs, df.frame_kb, df.predecoded_focus ? 1 : 0, df.dec_q_ms);
            }
        }
        out_frame_index = df.frame_index;
        displayed_pose_id_ = df.pose_id;
        if (!df.focus_only) {
            periph_pose_id_ = df.pose_id;
            consec_focus_only_.store(0, std::memory_order_relaxed);
        } else {
            consec_focus_only_.fetch_add(1, std::memory_order_relaxed);
        }
        out_picked_ready_ms = df.ready_ms;
        out_push_ms = df.push_ms;
        out_prep_ms = df.prep_ms;
        out_decode_ms = df.rec_ms;
        out_had_skipped = df.had_skipped;
        rt_frames_decoded_++;
        rt_decode_ms_ = df.rec_ms;
        {
            std::lock_guard<std::mutex> lk(stats_mutex_);
            stats_.frames_decoded = rt_frames_decoded_;
            stats_.decode_ms = rt_decode_ms_;
        }
        if (df.single_warped) {
            presenter_.SetActiveWarpParams(slot_warp_params_[df.plane_slot % Presenter::kPlaneSlots]);
        }
        presenter_.SetActiveFrame(df.plane_slot, df.has_focus_rects ? df.focus_rects : nullptr, df.focus_only);
        const double begin_start = NowMs();
        out_cmd = presenter_.Begin(/*preserve_decode_timing=*/true);
        out_prep_ms += (NowMs() - begin_start);
        if (out_cmd == VK_NULL_HANDLE) { xr_.EndFrame(false); return false; }
        presenter_.WriteDrawStart(out_cmd);
        current_repeat_run_ = 0;
        reproj_repeat_streak_ = 0;
        {
            const ReprojectionBackend resolved = ResolveEffectiveReprojectionBackend(xr_.IsSpaceWarpSupported());
            if (reproj_active_ && !reproj_logged_active_) {
                reproj_logged_active_ = true;
                const char* res_str = (resolved == ReprojectionBackend::OpenXrSpaceWarp) ? "openxr_space_warp"
                    : ((resolved == ReprojectionBackend::OpticalFlow) ? "optical_flow" : "half_rate_lock");
                CLOG("motion reprojection active: requested=%u resolved=%s (xr_fb_space_warp=%d)",
                     (unsigned)reproj_backend_, res_str, xr_.IsSpaceWarpSupported() ? 1 : 0);
            } else if (!reproj_active_) {
                reproj_logged_active_ = false;
            }
            presenter_.SetReprojectionWarpFactor(0.0f);
            const XrPosef identity_pose{{0.0f, 0.0f, 0.0f, 1.0f}, {0.0f, 0.0f, 0.0f}};
            if (reproj_active_ && resolved == ReprojectionBackend::OpenXrSpaceWarp) {
                bool sw_ready = true;
                for (uint32_t e = 0; e < 2; ++e) {
                    VkImage mv_img = VK_NULL_HANDLE, depth_img = VK_NULL_HANDLE;
                    VkImageView mv_view = VK_NULL_HANDLE;
                    if (!xr_.AcquireSpaceWarpImages(e, mv_img, mv_view, depth_img)) {
                        sw_ready = false;
                        break;
                    }
                    // Clear depth swapchain image to 1.0 (far plane) and transition to depth attachment optimal.
                    VkImageMemoryBarrier d_to_clr{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
                    d_to_clr.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
                    d_to_clr.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
                    d_to_clr.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                    d_to_clr.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                    d_to_clr.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                    d_to_clr.image = depth_img;
                    d_to_clr.subresourceRange = {VK_IMAGE_ASPECT_DEPTH_BIT, 0, 1, 0, 1};
                    vkCmdPipelineBarrier(out_cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                                         0, 0, nullptr, 0, nullptr, 1, &d_to_clr);
                    VkClearDepthStencilValue d_val{1.0f, 0};
                    vkCmdClearDepthStencilImage(out_cmd, depth_img, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                                &d_val, 1, &d_to_clr.subresourceRange);
                    VkImageMemoryBarrier d_to_att{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
                    d_to_att.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
                    d_to_att.dstAccessMask = VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_SHADER_READ_BIT;
                    d_to_att.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                    d_to_att.newLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
                    d_to_att.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                    d_to_att.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                    d_to_att.image = depth_img;
                    d_to_att.subresourceRange = {VK_IMAGE_ASPECT_DEPTH_BIT, 0, 1, 0, 1};
                    vkCmdPipelineBarrier(out_cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
                                         VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                                         0, 0, nullptr, 0, nullptr, 1, &d_to_att);

                    if (reproj_prev_periph_slot_ >= 0 && reproj_prev_periph_slot_ != df.plane_slot) {
                        presenter_.DispatchOpticalFlow(
                            out_cmd, (int)e, reproj_prev_periph_slot_, df.plane_slot,
                            mv_view, xr_.space_warp_mv_width(), xr_.space_warp_mv_height(), mv_img);
                    } else {
                        VkImageMemoryBarrier c_to_clr{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
                        c_to_clr.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
                        c_to_clr.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
                        c_to_clr.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                        c_to_clr.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                        c_to_clr.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                        c_to_clr.image = mv_img;
                        c_to_clr.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
                        vkCmdPipelineBarrier(out_cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                                             0, 0, nullptr, 0, nullptr, 1, &c_to_clr);
                        VkClearColorValue zero_mv{{0.0f, 0.0f, 0.0f, 1.0f}};
                        vkCmdClearColorImage(out_cmd, mv_img, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                             &zero_mv, 1, &c_to_clr.subresourceRange);
                        VkImageMemoryBarrier c_to_att{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
                        c_to_att.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
                        c_to_att.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT | VK_ACCESS_SHADER_READ_BIT;
                        c_to_att.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                        c_to_att.newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
                        c_to_att.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                        c_to_att.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                        c_to_att.image = mv_img;
                        c_to_att.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
                        vkCmdPipelineBarrier(out_cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
                                             VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                                             0, 0, nullptr, 0, nullptr, 1, &c_to_att);
                    }
                }
                xr_.SetRuntimeSpaceWarpState(sw_ready, identity_pose);
            } else {
                if (reproj_active_ && resolved == ReprojectionBackend::OpticalFlow &&
                    reproj_prev_periph_slot_ >= 0 && reproj_prev_periph_slot_ != df.plane_slot) {
                    for (int e = 0; e < 2; ++e) {
                        presenter_.DispatchOpticalFlow(
                            out_cmd, e, reproj_prev_periph_slot_, df.plane_slot,
                            presenter_.InternalMvView(e, df.plane_slot), presenter_.mv_width(), presenter_.mv_height());
                    }
                }
                xr_.SetRuntimeSpaceWarpState(false, identity_pose);
            }
            reproj_prev_periph_slot_ = df.plane_slot;
        }
    } else {
        if (!have_decoded_frame_) {
            static bool logged_waiting_frame = false;
            if (!logged_waiting_frame) {
                logged_waiting_frame = true;
                CLOG("StreamOnce: waiting for first complete frame (datagrams=%llu)",
                     (unsigned long long)rx_datagrams_.load());
            }
            const float hold_fade = (transition_phase_ == TransitionPhase::FlashIn) ? 1.0f : 0.0f;
            if (!vortex_.is_ready() || !RenderVortexFrame(hold_fade)) {
                xr_.EndFrame(false);
            }
            return false;
        }
        reproj_repeat_streak_++;
        const bool is_expected_reproj_repeat = (reproj_active_ && reproj_repeat_streak_ == 1);
        const bool suppress_repeat_penalty = planned_hold || is_expected_reproj_repeat;
        const bool stream_silent = (vid_age_ms > 150.0);
        const uint64_t ifd_now = inflight_diag_.load(std::memory_order_relaxed);
        const double effective_vid_age_ms = (reproj_active_ && vid_age_ms > wait_period_ms)
            ? (vid_age_ms - wait_period_ms)
            : vid_age_ms;
        const RepeatCause rep_cause = ClassifyRepeatCause(
            repeat_in_flight, (ifd_now & 1u) != 0, effective_vid_age_ms, wait_period_ms, current_repeat_run_);
        last_repeat_cause_ = rep_cause;
        if (!suppress_repeat_penalty) {
            if (rep_cause == RepeatCause::Link) repeat_link_++;
            else if (rep_cause == RepeatCause::Pc) repeat_pc_++;
            else repeat_load_++;
        }
        if (!stream_silent && !is_expected_reproj_repeat) {
            rt_frames_repeated_++;
        }
        natural_wake_slack_ms_ = UpdateNaturalWakeSlackMs(
            natural_wake_slack_ms_, s_cur, wait_period_ms, consume_waited);
        if (!suppress_repeat_penalty && !stream_silent) {
            if (repeat_in_flight) {
                repeat_decoding_++;
                repeat_in_flight_age_sum_ms_ += repeat_in_flight_age_ms;
                if (repeat_in_flight_age_ms > repeat_in_flight_age_max_ms_)
                    repeat_in_flight_age_max_ms_ = repeat_in_flight_age_ms;
            } else {
                repeat_no_frame_++;
            }
            // Only engage buf=1 on link-scale repeat bursts (vid_age <= 2.5 * period), never on
            // multi-frame PC pauses, level loads, or session wind-down silence.
            if (!use_usb_tcp_ && vid_age_ms >= 0.0 && vid_age_ms <= wait_period_ms * 2.5) {
                jitter_ctrl_.OnBurstRepeat(wait_period_ms);
            }
            {
                const bool j_en = jitter_ctrl_.ConsumeJustEnabled();
                if (j_en) {
                    CLOG("jitter-buf: enabled extra depth (0 -> 1) after repeat burst");
                }
                ready_keep_depth_.store(jitter_ctrl_.target_extra_depth + 1, std::memory_order_relaxed);
                decode_worker_.SetTargetQueueDepth(jitter_ctrl_.target_extra_depth + 1, j_en);
            }
            if (debug_log_.load(std::memory_order_relaxed)) {
                const double dnow = NowMs();
                if (dnow - last_diag_log_ms_ >= 1000.0) {
                    last_diag_log_ms_ = dnow;
                    const double last_vid_ts = last_vid > 0.0 ? last_vid : last_video_ms_.load();
                    const double pkt_age_ms = last_vid_ts > 0.0 ? (dnow - last_vid_ts) : -1.0;
                    const double wake_age_ms = last_wake_ms_ > 0.0 ? (dnow - last_wake_ms_) : -1.0;
                    const char* cause_str = (rep_cause == RepeatCause::Link) ? "link"
                        : ((rep_cause == RepeatCause::Pc) ? "pc" : "load");
                    CLOG("[diag repeat] kind=%s cause=%s in_flight=%.2fms wake_age=%.2fms last_pkt_age=%.2fms rx_last=%u dec_last=%u grace=%.2fms spare=%.2fms spare_raw=%.2fms lead=%.2fms elig=%d | newest_frame: %s focL=%llu%% focR=%llu%% perL_prefix=%llu%% perR_prefix=%llu%%",
                         repeat_in_flight ? "in_flight" : "no_frame", cause_str,
                         repeat_in_flight_age_ms, wake_age_ms, pkt_age_ms,
                         rx_last_frame_idx_.load(std::memory_order_relaxed), decoded_frame_.load(std::memory_order_relaxed),
                         grace_wait_ms, spare_ms, spare_raw_ms, last_decode_lead_ms_, wait_eligible ? 1 : 0,
                         (ifd_now & 1u) ? "assembling" : "none(supply gap)",
                         (unsigned long long)((ifd_now >> 8) & 0xFF), (unsigned long long)((ifd_now >> 16) & 0xFF),
                         (unsigned long long)((ifd_now >> 24) & 0xFF), (unsigned long long)((ifd_now >> 32) & 0xFF));
                }
            }
            last_repeat_wake_ms_ = last_wake_ms_;
            feedback_.RecordRepeat(repeat_in_flight, rep_cause == RepeatCause::Link);
        }
        {
            std::lock_guard<std::mutex> lk(stats_mutex_);
            stats_.frames_repeated = rt_frames_repeated_;
        }
        current_repeat_run_++;
        if (current_repeat_run_ > max_repeat_run_) max_repeat_run_ = current_repeat_run_;
        if (presenter_.single_warped_stereo()) {
            // Re-lock active warp & Layer-1 focus region to the repeated plane slot so
            // Layer 0 and Layer 1 stay aligned and never flicker on repeat frames.
            presenter_.SetActiveWarpParams(slot_warp_params_[presenter_.active_decode_slot() % Presenter::kPlaneSlots]);
        }
        const double prep_start = NowMs();
        out_cmd = presenter_.Begin(/*preserve_decode_timing=*/false);
        out_prep_ms = NowMs() - prep_start;
        if (out_cmd == VK_NULL_HANDLE) { xr_.EndFrame(false); return false; }
        presenter_.WriteDrawStart(out_cmd);
        {
            const ReprojectionBackend resolved = ResolveEffectiveReprojectionBackend(xr_.IsSpaceWarpSupported());
            // Cap optical-flow warp at 0.5x on the first repeat to avoid over-extrapolating
            // noisy vectors on multi-frame stalls.
            const float warp = (is_expected_reproj_repeat && resolved == ReprojectionBackend::OpticalFlow)
                ? 0.5f
                : 0.0f;
            presenter_.SetReprojectionWarpFactor(warp);
            const XrPosef identity_pose{{0.0f, 0.0f, 0.0f, 1.0f}, {0.0f, 0.0f, 0.0f}};
            // On repeated frames, do not chain unacquired SpaceWarp swapchains; the runtime
            // reuses the motion vectors submitted on the real half-rate frame.
            xr_.SetRuntimeSpaceWarpState(false, identity_pose);
        }
    }

    if (out_new_frame && !picked_skip_all) {
        const double period_ms = xr_.refresh_hz() > 0.0f ? (1000.0 / double(xr_.refresh_hz())) : 12.5;
        const double anchor_ms = UnwrapDisplayWakeAnchorMs(
            display_deadline_ms_.load(std::memory_order_relaxed), s_cur, natural_wake_slack_ms_, period_ms, last_wake_ms_);
        const double done_ts = picked_decode_done_ms > 0.0 ? picked_decode_done_ms : out_picked_ready_ms;
        const bool has_lead = (done_ts > 0.0 && anchor_ms > 0.0);
        double rep_delta = -1.0;
        if (has_lead && last_repeat_wake_ms_ > 0.0) {
            rep_delta = done_ts - last_repeat_wake_ms_;
            if (rep_delta >= 0.0 && rep_delta <= 3.0) near_miss_repeats_++;
            last_repeat_wake_ms_ = -1.0;
        }
        const bool pre_wake_ready = (!consume_waited && rep_delta < 0.0);
        const double signed_lead_ms = has_lead
            ? UnwrapFrameLeadMs(anchor_ms - done_ts, period_ms, rep_delta, pre_wake_ready)
            : 0.0;
        if (has_lead) {
            const double off = -signed_lead_ms;
            if (off <= -5.0) arr_hist_[0]++;
            else if (off <= -1.8) arr_hist_[1]++;
            else if (off <= 0.0) arr_hist_[2]++;
            else if (off <= 1.0) arr_hist_[3]++;
            else arr_hist_[4]++;
        }
        double delivery_rtt = 0.0;
        bool has_rtt = false;
        if (displayed_pose_id_ != 0) {
            const RenderedPose& rp = pose_ring_[displayed_pose_id_ % kPoseRingSize];
            if (rp.pose_id == displayed_pose_id_ && rp.sent_ms > 0.0) {
                const double rtt = NowMs() - rp.sent_ms;
                pose_rtt_sum_ms_ += rtt;
                if (rtt < pose_rtt_min_ms_) pose_rtt_min_ms_ = rtt;
                if (rtt > pose_rtt_max_ms_) pose_rtt_max_ms_ = rtt;
                pose_rtt_count_++;
                // Feed ABR the arrival RTT (excluding local client display-wait lead) so VSync
                // alignment shifts are never misread as Wi-Fi queue congestion.
                delivery_rtt = (out_picked_ready_ms > rp.sent_ms) ? (out_picked_ready_ms - rp.sent_ms) : rtt;
                has_rtt = true;
                smoothed_rtt_ms_ = smoothed_rtt_ms_ * 0.90 + std::clamp(rtt, 15.0, 140.0) * 0.10;
            }
        }
        // signed_lead_ms already measures DecodeWorker GPU-submit completion relative to the
        // crystal-locked wakeup anchor; add only any GPU duration exceeding safe compositor slack.
        (void)picked_decode_wall_ms;
        const double gpu_dec_for_spill = active_codec_is_hybrid_.load(std::memory_order_relaxed)
            ? presenter_.gpu_decode_busy_ms()
            : presenter_.gpu_decode_latency_ms();
        const double gpu_total_ms = gpu_dec_for_spill + presenter_.gpu_draw_ms();
        const double wake_slack_ref_ms = (natural_wake_slack_ms_ > 0.0) ? natural_wake_slack_ms_ : xr_.wake_slack_ms();
        const double compositor_pad_ms = std::max(2.0, period_ms * 0.25);
        const double gpu_spill_ms = (wake_slack_ref_ms > 0.0 && gpu_total_ms > 0.0)
            ? std::max(0.0, gpu_total_ms + compositor_pad_ms - wake_slack_ref_ms)
            : 0.0;
        last_decode_lead_ms_ = has_lead ? signed_lead_ms : 0.0;
        jitter_ctrl_.OnNewFrame(picked_pkt_gap_max_ms, period_ms, last_decode_lead_ms_,
                                active_codec_is_inter_frame_.load(std::memory_order_relaxed) ||
                                active_codec_is_hybrid_.load(std::memory_order_relaxed));
        audio_.NotifyPacketGapMs(picked_pkt_gap_max_ms);
        const bool j_en = jitter_ctrl_.ConsumeJustEnabled();
        const bool j_dis = jitter_ctrl_.ConsumeJustDisabled();
        if (j_en) {
            CLOG("jitter-buf: enabled extra depth (0 -> 1, gap=%.2f ms, lead=%.2f ms)",
                 picked_pkt_gap_max_ms, has_lead ? signed_lead_ms : 0.0);
        } else if (j_dis) {
            CLOG("jitter-buf: released extra depth (1 -> 0, %s)",
                 jitter_ctrl_.last_release_was_probe ? "probe" : "clean link");
        }
        ready_keep_depth_.store(jitter_ctrl_.target_extra_depth + 1, std::memory_order_relaxed);
        decode_worker_.SetTargetQueueDepth(jitter_ctrl_.target_extra_depth + 1, j_en);
        feedback_.RecordNewFrame(signed_lead_ms, has_lead, delivery_rtt, has_rtt, out_had_skipped,
                                 gpu_spill_ms, period_ms, spare_ms,
                                 picked_rx_span_ms, picked_pkt_gap_max_ms,
                                 jitter_ctrl_.target_extra_depth,
                                 jitter_ctrl_.target_extra_depth > 0 && decode_worker_.is_single_queue_buffered());
        if (has_lead) {
            lead_sum_ms_ += signed_lead_ms;
            if (signed_lead_ms < lead_min_ms_) lead_min_ms_ = signed_lead_ms;
            if (signed_lead_ms > lead_max_ms_) lead_max_ms_ = signed_lead_ms;
            lead_count_++;
            hud_lead_ema_ms_ = (hud_lead_ema_ms_ < -500.0 || hud_lead_ema_ms_ == -1.0)
                ? signed_lead_ms
                : (hud_lead_ema_ms_ * 0.90 + signed_lead_ms * 0.10);
        }
        if (debug_log_.load(std::memory_order_relaxed)) {
            const bool trace_anchor = (rt_frames_decoded_ == 1 || rt_frames_decoded_ % 360 == 0);
            const bool trace_anomaly = (picked_rx_span_ms > period_ms * 1.2 ||
                                        picked_pkt_gap_max_ms >= period_ms * 0.65 ||
                                        picked_decode_wall_ms > 4.0 ||
                                        (has_lead && signed_lead_ms < 0.0));
            const double tnow = NowMs();
            if (trace_anchor || (trace_anomaly && (tnow - last_trace_log_ms_) >= 250.0)) {
                last_trace_log_ms_ = tnow;
                CLOG("[diag cl-trace] wire=%u pose=%llu rx=%.2f gap=%.2f decW=%.2f gpu=%.2f/%.2f busy=%.2f lead=%.2f rtt=%.1f buf=%d",
                     out_frame_index, (unsigned long long)displayed_pose_id_,
                     picked_rx_span_ms, picked_pkt_gap_max_ms, picked_decode_wall_ms,
                     presenter_.gpu_decode_latency_ms(), presenter_.gpu_draw_ms(), presenter_.gpu_decode_busy_ms(),
                     has_lead ? signed_lead_ms : 0.0, delivery_rtt, jitter_ctrl_.target_extra_depth);
            }
        }
    }

    const double hud_now_ms = NowMs();
    if (hud_.IsActive(hud_now_ms)) {
        // Pre-wakeup handles periodic 250 ms rasterization; fall back here when toggled,
        // when a timed warning banner starts/expires, or before the first pre-wakeup window.
        if (hud_.IsDue(hud_now_ms)) {
            hud_.RefreshIfDue(hud_now_ms, BuildHudInputs(), presenter_);
        }
        presenter_.RecordHudUpload(out_cmd);
    }
    return true;
}

void ClientEngine::ApplyEyeOpticsAndTransition() {
    if (xr_.have_pose) {
        const XrQuaternionf qh = xr_.head_pose.orientation;
        const XrVector3f ph = xr_.head_pose.position;
        const XrQuaternionf inv_qh = {-qh.x, -qh.y, -qh.z, qh.w};
        auto qmul = [](const XrQuaternionf& a, const XrQuaternionf& b) -> XrQuaternionf {
            return {
                a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
                a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
                a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
                a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z,
            };
        };
        auto qrot = [](const XrQuaternionf& q, const XrVector3f& v, float out[3]) {
            const float tx = 2.0f * (q.y * v.z - q.z * v.y);
            const float ty = 2.0f * (q.z * v.x - q.x * v.z);
            const float tz = 2.0f * (q.x * v.y - q.y * v.x);
            out[0] = v.x + q.w * tx + (q.y * tz - q.z * ty);
            out[1] = v.y + q.w * ty + (q.z * tx - q.x * tz);
            out[2] = v.z + q.w * tz + (q.x * ty - q.y * tx);
        };
        for (uint32_t eye = 0; eye < xr_.eye_count() && eye < 2; eye++) {
            const XrPosef ep = xr_.eye_view(eye);
            XrQuaternionf qe = ep.orientation;
            if (qh.x * qe.x + qh.y * qe.y + qh.z * qe.z + qh.w * qe.w < 0.0f) {
                qe.x = -qe.x; qe.y = -qe.y; qe.z = -qe.z; qe.w = -qe.w;
            }
            const XrQuaternionf rel = qmul(inv_qh, qe);
            const XrVector3f dp{ep.position.x - ph.x, ep.position.y - ph.y, ep.position.z - ph.z};
            Presenter::EyeOptics opt;
            opt.rel_quat[0] = rel.x;
            opt.rel_quat[1] = rel.y;
            opt.rel_quat[2] = rel.z;
            opt.rel_quat[3] = rel.w;
            qrot(inv_qh, dp, opt.head_offset);
            opt.fov[0] = xr_.eye_fov[eye].angleLeft;
            opt.fov[1] = xr_.eye_fov[eye].angleRight;
            opt.fov[2] = xr_.eye_fov[eye].angleUp;
            opt.fov[3] = xr_.eye_fov[eye].angleDown;
            presenter_.SetEyeOptics(eye, opt);
        }
    }

    if (transition_phase_ == TransitionPhase::FlashIn) {
        transition_phase_ = TransitionPhase::FlashOut;
        transition_phase_start_ms_ = NowMs();
        // Reset pre-stream vortex slack baseline so live streaming measures its own OpenXR slack.
        natural_wake_slack_ms_ = 0.0;
        presenter_.SetWhiteFade(1.0f);
        PumpVortexAudio(true);
        CLOG("transition: white flash peak -> revealing VR stream");
    } else if (transition_phase_ == TransitionPhase::FlashOut) {
        const double elapsed = NowMs() - transition_phase_start_ms_;
        if (elapsed >= 640.0) {
            presenter_.SetWhiteFade(0.0f);
            transition_phase_ = TransitionPhase::Streaming;
            stream_started_ms_.store(NowMs(), std::memory_order_relaxed);
            vortex_sfx_active_.store(false, std::memory_order_release);
            CLOG("transition: live VR stream revealed");
        } else {
            const float u = std::clamp(float(elapsed / 640.0), 0.0f, 1.0f);
            const float fade = std::pow(1.0f - u, 1.6f);
            presenter_.SetWhiteFade(fade);
            PumpVortexAudio();
        }
    }

    if (vortex_.is_ready() && transition_phase_ == TransitionPhase::Streaming) {
        // Defer vortex GPU wait + teardown until after FlashOut completes (~640 ms after the
        // last vortex submission) so all vortex GPU fences are already long idle and teardown
        // never hitches the stream reveal.
        defer_vortex_shutdown_ = true;
    }
}

bool ClientEngine::SubmitAndPresentFrame(VkCommandBuffer cmd, bool new_frame,
                                         double& out_acquire_ms, double& out_rec_eye_ms,
                                         double& out_submit_ms, double& out_endframe_ms) {
    uint32_t eye0_index = 0;
    out_acquire_ms = 0.0;
    out_rec_eye_ms = 0.0;
    out_submit_ms = 0.0;
    out_endframe_ms = 0.0;
    uint32_t sw_focus_w = 0, sw_focus_h = 0;
    const bool use_sw_two_layer = (layout_ == kLayoutFoveated && presenter_.single_warped_stereo() &&
                                   xr_.supports_focus_layer() && presenter_.SingleWarpedFocusExtent(sw_focus_w, sw_focus_h) &&
                                   presenter_.focus_region(0)[2] > 0.01f && presenter_.focus_region(0)[3] > 0.01f);
    const bool use_pw_two_layer = (layout_ == kLayoutFoveated && !presenter_.single_warped_stereo() && xr_.supports_focus_layer() &&
                                   presenter_.focus_w() >= 2 && presenter_.focus_h() >= 2 &&
                                   presenter_.focus_region(0)[2] > 0.01f && presenter_.focus_region(0)[3] > 0.01f);
    const bool use_two_layer = use_pw_two_layer || use_sw_two_layer;
    const uint32_t desired_focus_w = use_sw_two_layer ? sw_focus_w : presenter_.focus_w();
    const uint32_t desired_focus_h = use_sw_two_layer ? sw_focus_h : presenter_.focus_h();
    if (use_two_layer) {
        const uint32_t target_fw = std::min((desired_focus_w + 1u) & ~1u, xr_.focus_max_width());
        const uint32_t target_fh = std::min((desired_focus_h + 1u) & ~1u, xr_.focus_max_height());
        if (target_fw > xr_.focus_eye_width(0) || target_fh > xr_.focus_eye_height(0)) {
            presenter_.WaitForPending();
            presenter_.ClearFocusFramebuffers();
            xr_.EnsureFocusSwapchainSize(target_fw, target_fh);
        }
    }
    const bool active_two_layer = use_two_layer && xr_.supports_focus_layer();
    const uint32_t proj_layers = active_two_layer ? 2u : 1u;
    const bool use_hud_quad = presenter_.hud_visible() &&
                              xr_.supports_hud_layer() &&
                              (proj_layers < xr_.max_layer_count());
    presenter_.SetHudQuadMode(use_hud_quad);
    for (uint32_t eye = 0; eye < xr_.eye_count(); eye++) {
        uint32_t image_index = 0;
        const double acq_start = NowMs();
        if (!xr_.AcquireEye(eye, image_index)) {
            presenter_.Cancel();
            xr_.EndFrame(false);
            return false;
        }
        out_acquire_ms += NowMs() - acq_start;
        if (eye == 0) eye0_index = image_index;
        // Dynamic Layer 0 viewport sizing when 2-layer foveation is active and FDM is unavailable:
        // size Layer 0's active imageRect to 1.00x the peripheral stream resolution (clamped to
        // swapchain extent) to eliminate wasted peripheral oversampling fill rate (~25% less draw).
        uint32_t l0_w = xr_.eye_width(eye);
        uint32_t l0_h = xr_.eye_height(eye);
        uint32_t ref_periph_w = 0, ref_periph_h = 0;
        if (use_sw_two_layer) {
            presenter_.SingleWarpedPeriphExtent(ref_periph_w, ref_periph_h);
        } else {
            const auto fov_geom = LoadFoveatedGeometry();
            // Hybrid View 0 packs Left+Right periphery side-by-side; halve width for per-eye Layer 0.
            ref_periph_w = presenter_.hybrid_periph_stereo() ? (fov_geom.periph_w / 2u) : fov_geom.periph_w;
            ref_periph_h = fov_geom.periph_h;
        }
        if (active_two_layer && !xr_.has_foveation_fdm() && ref_periph_w > 0 && ref_periph_h > 0) {
            constexpr float kPeriphOversample = 1.00f;
            l0_w = std::min(xr_.eye_width(eye),
                std::max<uint32_t>(64u, (uint32_t(float(ref_periph_w) * kPeriphOversample) + 1u) & ~1u));
            l0_h = std::min(xr_.eye_height(eye),
                std::max<uint32_t>(64u, (uint32_t(float(ref_periph_h) * kPeriphOversample) + 1u) & ~1u));
        }
        xr_.SetEyeLayerExtent(eye, l0_w, l0_h);
        const double rec_start = NowMs();
        if (!presenter_.RecordEye(cmd, xr_.eye_image(eye, image_index),
                                  xr_.eye_width(eye), xr_.eye_height(eye), eye,
                                  xr_.eye_foveation_image(eye, image_index),
                                  /*periph_only=*/active_two_layer, l0_w, l0_h)) {
            CLOG("RecordEye failed for eye %u; skipping frame", eye);
            presenter_.Cancel();
            xr_.EndFrame(false);
            return false;
        }
        out_rec_eye_ms += NowMs() - rec_start;
        if (active_two_layer) {
            uint32_t focus_index = 0;
            const double facq_start = NowMs();
            if (xr_.AcquireFocusEye(eye, focus_index)) {
                out_acquire_ms += NowMs() - facq_start;
                const uint32_t fw = std::min(desired_focus_w, xr_.focus_eye_width(eye));
                const uint32_t fh = std::min(desired_focus_h, xr_.focus_eye_height(eye));
                const double frec_start = NowMs();
                if (presenter_.RecordFocusEye(cmd, xr_.focus_eye_image(eye, focus_index),
                                              xr_.focus_eye_width(eye), xr_.focus_eye_height(eye),
                                              fw, fh, eye)) {
                    xr_.SetFocusLayerFrame(eye, fw, fh, presenter_.focus_region(eye));
                }
                out_rec_eye_ms += NowMs() - frec_start;
            }
        }
    }
    if (use_hud_quad) {
        bool hud_ready = xr_.hud_quad_has_image();
        if (presenter_.hud_quad_dirty() || !hud_ready) {
            uint32_t hud_idx = 0;
            if (xr_.AcquireHudQuad(hud_idx)) {
                hud_ready = presenter_.RecordHudQuad(
                    cmd, xr_.hud_quad_image(hud_idx),
                    xr_.hud_quad_width(), xr_.hud_quad_height());
            }
        }
        xr_.SetHudLayerActive(hud_ready);
    } else {
        xr_.SetHudLayerActive(false);
    }
    presenter_.WriteDrawEnd(cmd);
    if (rt_frames_decoded_ == 1) CLOG("first frame: submitting cmd");
    const double submit_start = NowMs();
    if (!presenter_.SubmitAndWait()) { xr_.EndFrame(false); return false; }
    out_submit_ms = NowMs() - submit_start;
    if (rt_frames_decoded_ == 1) CLOG("first frame: submitted, calling xrEndFrame");
    if (new_frame) have_decoded_frame_ = true;

    // Diagnostic plane readback disabled in steady state: WaitForPending + 4x vkQueueWaitIdle
    // copying ~13 MB of Y planes caused periodic multi-ms hitches every 300 frames.

    if (new_frame && (rt_frames_decoded_ == 30 || rt_frames_decoded_ == 200)) {
        uint8_t rgba[4] = {0, 0, 0, 0};
        // A readback needs the draw finished, unlike the layer submission.
        if (presenter_.WaitForPending() &&
            presenter_.ProbeEye(xr_.eye_image(0, eye0_index), xr_.eye_width(0), xr_.eye_height(0), rgba)) {
            CLOG("probe eye0 centre after decoded frame %llu: R=%u G=%u B=%u A=%u",
                 (unsigned long long)rt_frames_decoded_, rgba[0], rgba[1], rgba[2], rgba[3]);
        }
    }

    // A recenter moves the tracking space: every pose we recorded is now in the old space,
    // and presenting a frame at one of them would place the view a metre off. Drop them and
    // let the next frames rebuild the history in the new space.
    if (xr_.space_generation() != space_generation_) {
        space_generation_ = xr_.space_generation();
        for (auto& slot : pose_ring_) slot.pose_id = 0;
        pose_history_count_ = 0;
        oldest_pose_id_ = 0;
        newest_pose_id_ = 0;
        displayed_pose_id_ = 0;
        has_last_matched_pose_ = false;
        periph_pose_id_ = 0;
        consec_focus_only_.store(0, std::memory_order_relaxed);
        CLOG("tracking space moved; pose history cleared (%llu)",
             (unsigned long long)space_generation_);
    }

    // Present this image at the pose it was rendered for. SteamVR sampled that pose when it
    // started the frame; by now the head has moved, and submitting the live pose would apply
    // that motion a second time on top of the motion already baked into the image. The runtime
    // reprojects from the rendered pose to the display time itself.
    if (displayed_pose_id_ != 0) {
        const RenderedPose* matched_pose = nullptr;
        const RenderedPose& found = pose_ring_[displayed_pose_id_ % kPoseRingSize];
        if (found.pose_id == displayed_pose_id_) {
            last_matched_pose_ = found;
            has_last_matched_pose_ = true;
            matched_pose = &last_matched_pose_;
        } else if (has_last_matched_pose_ && last_matched_pose_.pose_id == displayed_pose_id_) {
            // Pose was evicted from the 256-slot ring while paused or stalled;
            // keep submitting the cached pose so OpenXR ATW stays world-locked.
            matched_pose = &last_matched_pose_;
        }
        if (matched_pose != nullptr) {
            pose_matches_++;
            xr_.SetLayerPose(matched_pose->views, matched_pose->fov);
            if (periph_pose_id_ != 0 && periph_pose_id_ != displayed_pose_id_) {
                const RenderedPose& pfound = pose_ring_[periph_pose_id_ % kPoseRingSize];
                if (pfound.pose_id == periph_pose_id_) {
                    xr_.SetPeriphLayerPose(pfound.views, pfound.fov);
                }
            }
            if (!logged_pose_match_) {
                logged_pose_match_ = true;
                CLOG("present: frame pose %llu matched (history %zu); layer submitted at the "
                     "rendered pose, runtime reprojects the rest",
                     (unsigned long long)displayed_pose_id_, pose_history_count_);
                // The actual per-eye poses handed to the runtime. If these are symmetric
                // about the head and the image still will not fuse, the fault is downstream
                // of the layer; if they are not, it is here. Logged once, not per frame.
                const auto& v = matched_pose->views;
                CLOG("present: layer eye0 pos(%.4f,%.4f,%.4f) eye1 pos(%.4f,%.4f,%.4f)",
                     v[0].position.x, v[0].position.y, v[0].position.z,
                     v[1].position.x, v[1].position.y, v[1].position.z);
                CLOG("present: layer eye0 rot(%.4f,%.4f,%.4f,%.4f) eye1 rot(%.4f,%.4f,%.4f,%.4f)",
                     v[0].orientation.x, v[0].orientation.y, v[0].orientation.z, v[0].orientation.w,
                     v[1].orientation.x, v[1].orientation.y, v[1].orientation.z, v[1].orientation.w);
                CLOG("present: head sent to PC pos(%.4f,%.4f,%.4f) rot(%.4f,%.4f,%.4f,%.4f)",
                     xr_.head_pose.position.x, xr_.head_pose.position.y, xr_.head_pose.position.z,
                     xr_.head_pose.orientation.x, xr_.head_pose.orientation.y,
                     xr_.head_pose.orientation.z, xr_.head_pose.orientation.w);
            }
        } else {
            pose_fallbacks_++;
            if (!logged_pose_match_) {
                logged_pose_match_ = true;
                CLOG("present: frame pose %llu NOT in history (%zu entries); falling back to the "
                     "live pose -- expect doubled head motion",
                     (unsigned long long)displayed_pose_id_, pose_history_count_);
            }
        }
    }

    // The layers must be submitted only after the GPU work that filled them has completed.
    const double endframe_start = NowMs();
    if (!xr_.EndFrame(true)) {
        endframe_failures_++;
        if (endframe_failures_ == 1 || endframe_failures_ % 100 == 0)
            CLOG("xrEndFrame failed (%llu total this session)", (unsigned long long)endframe_failures_);
        return false;
    }
    out_endframe_ms = NowMs() - endframe_start;
    if (!logged_layer_) {
        logged_layer_ = true;
        CLOG("presenting layer: %ux%u eye image %p, layerCount=1 (first successful endFrame)",
             xr_.eye_width(0), xr_.eye_height(0), (void*)xr_.eye_image(0, 0));
    }
    if (have_decoded_frame_ && !status_first_frame_published_.load(std::memory_order_relaxed)) {
        status_first_frame_published_.store(true, std::memory_order_release);
        {
            std::lock_guard<std::mutex> lk(stats_mutex_);
            if (stats_.frames_presented == 0) stats_.frames_presented = 1;
        }
        WriteStatusFile("streaming", true);
    }
    return true;
}

void ClientEngine::RecordFrameStatsAndLog(bool new_frame, bool should_render, double frame_start,
                                          double decode_ms, double push_ms, double prep_ms,
                                          double acquire_ms, double rec_eye_ms,
                                          double submit_ms, double endframe_ms) {
    rt_frames_presented_++;
    const double total_ms = NowMs() - frame_start;
    const double present_ms = total_ms;
    const double s_ms = xr_.wake_slack_ms();
    if (should_render && s_ms >= 0.0 && last_wake_ms_ > 0.0) {
        const double post_wake_cpu_ms = NowMs() - last_wake_ms_;
        slack_sum_ms_ += s_ms;
        if (s_ms < slack_min_ms_) slack_min_ms_ = s_ms;
        if (s_ms > slack_max_ms_) slack_max_ms_ = s_ms;
        slack_rem_sum_ms_ += (s_ms - post_wake_cpu_ms);
        slack_count_++;
    }

    // Two rates, and conflating them hid a stalled stream: "stream fps" is how fast NEW
    // frames arrive from the PC, "present fps" is the display-rate loop. A static desktop
    // legitimately shows a low stream fps and a full present fps.
    // A rolling window, not a cumulative average: a long idle period must not permanently
    // drag the reported rate down once the desktop starts moving again.
    const double now = NowMs();
    if (first_frame_ms_ < 0.0) first_frame_ms_ = now;
    // Only count a NEW frame here. This used to increment unconditionally, which made
    // "stream fps" a copy of the display rate: it read a healthy 80 fps while half the
    // frames were repeats, and hid the fact that the PC was not keeping up.
    if (new_frame) window_decoded_++;
    window_presented_++;
    if (!new_frame) {
        window_repeated_++;
        if (last_repeat_cause_ == RepeatCause::Link) window_repeated_link_++;
        else if (last_repeat_cause_ == RepeatCause::Pc) window_repeated_pc_++;
        else window_repeated_load_++;
    }
    const double interval_ms = xr_.refresh_hz() > 0.0f ? 1000.0 / double(xr_.refresh_hz()) : 0.0;
    if (interval_ms > 1.0) wifi_period_ms_.store(interval_ms, std::memory_order_relaxed);
    const double wait_ms = xr_.wait_ms();
    if (wait_ms > wait_ms_max_) wait_ms_max_ = wait_ms;
    if (present_ms > present_ms_max_) present_ms_max_ = present_ms;
    const double cur_gpu_dec = presenter_.gpu_decode_latency_ms();
    const double cur_gpu_draw = presenter_.gpu_draw_ms();
    if (cur_gpu_dec > gpu_decode_max_ms_) gpu_decode_max_ms_ = cur_gpu_dec;
    if (cur_gpu_draw > gpu_draw_max_ms_) gpu_draw_max_ms_ = cur_gpu_draw;
    if (cur_gpu_dec > 0.0 || cur_gpu_draw > 0.0) {
        gpu_decode_sum_ms_ += cur_gpu_dec;
        gpu_draw_sum_ms_ += cur_gpu_draw;
        gpu_stat_count_++;
        const double sample_cost = std::clamp(cur_gpu_dec + cur_gpu_draw, 1.0, 10.0);
        const double prev_ema = decode_cost_ema_ms_.load(std::memory_order_relaxed);
        decode_cost_ema_ms_.store(prev_ema * 0.85 + sample_cost * 0.15, std::memory_order_relaxed);
    }
    const double window_ms = now - first_frame_ms_;
    if (window_ms >= 2000.0) {
        rt_fps_ = (double)window_decoded_ * 1000.0 / window_ms;
        rt_present_fps_ = (double)window_presented_ * 1000.0 / window_ms;
        // The reprojection rate: how often a display period had no new frame from the PC.
        // This is the number that says whether the stream is keeping up, and it is far more
        // useful than a raw repeat count, which grows forever and cannot be compared.
        rt_repeat_percent_ = window_presented_ > 0
            ? 100.0 * double(window_repeated_) / double(window_presented_) : 0.0;
        rt_repeat_link_percent_ = window_presented_ > 0
            ? 100.0 * double(window_repeated_link_) / double(window_presented_) : 0.0;
        rt_repeat_pc_percent_ = window_presented_ > 0
            ? 100.0 * double(window_repeated_pc_) / double(window_presented_) : 0.0;
        rt_repeat_load_percent_ = window_presented_ > 0
            ? 100.0 * double(window_repeated_load_) / double(window_presented_) : 0.0;
        first_frame_ms_ = now;
        window_decoded_ = 0;
        window_presented_ = 0;
        window_repeated_ = 0;
        window_repeated_link_ = 0;
        window_repeated_pc_ = 0;
        window_repeated_load_ = 0;
    }

    const uint64_t datagrams = rx_datagrams_.load();
    const uint64_t rejected = rx_rejected_.load();
    const uint64_t tracking_sent = tracking_.sent();
    const uint64_t tracking_failed = tracking_.failed();
    {
        std::lock_guard<std::mutex> lk(stats_mutex_);
        stats_.frames_presented = rt_frames_presented_;
        stats_.present_ms = present_ms;
        stats_.frame_cost_ms = total_ms;
        stats_.interval_ms = interval_ms;
        stats_.wait_ms = wait_ms;
        stats_.fps = rt_fps_;
        stats_.present_fps = rt_present_fps_;
        stats_.repeat_percent = rt_repeat_percent_;
        stats_.datagrams = datagrams;
        stats_.rejected = rejected;
        stats_.tracking_sent = tracking_sent;
        stats_.tracking_failed = tracking_failed;
    }

    if (ShouldEmitStatusHeartbeat(
            status_first_frame_published_.load(std::memory_order_relaxed),
            status_heartbeat_interval_ms_.load(std::memory_order_relaxed),
            now,
            last_status_write_ms_.load(std::memory_order_relaxed))) {
        WriteStatusFile("streaming", true);
    }

    if (rt_frames_presented_ <= 10 || rt_frames_presented_ % 180 == 0) {
        CLOG("present %llu: decode %.1f ms cost %.1f ms | stream %.1f fps, present %.1f fps | "
             "repeated %llu (%.0f%%) | wait %.1f ms shouldRender=%d views=0x%x | tracking %llu sent %llu failed",
             (unsigned long long)rt_frames_presented_, decode_ms, total_ms,
             rt_fps_, rt_present_fps_, (unsigned long long)rt_frames_repeated_,
             rt_repeat_percent_,
             wait_ms, should_render ? 1 : 0, (unsigned)xr_.view_state_flags(),
             (unsigned long long)tracking_sent, (unsigned long long)tracking_failed);
        // Stage breakdown for this side, with the display period as the budget. "stream" is
        // how fast new frames arrive; if it is below the display rate the shortfall is upstream
        // (PC or network), and the PC's own stage line says which. "reproj" is the share of
        // display periods that had to reuse the previous frame.
        // gpu_decode/gpu_draw are the real GPU cost of each stage, from timestamp queries.
        // The wall-clock "decode" only covers recording the commands, so it reads near zero
        // even when the decode is the bottleneck; these two are the numbers to trust.
        CLOG("  stages: decode %.1f  present %.1f  wait %.1f ms | period %.1f ms (%.0f Hz) | "
             "stream %.1f / display %.1f fps | reproj %.0f%% (link %.0f%% pc %.0f%% load %.0f%%)",
             decode_ms, present_ms, wait_ms, interval_ms,
             double(xr_.refresh_hz()), rt_fps_, rt_present_fps_, rt_repeat_percent_,
             rt_repeat_link_percent_, rt_repeat_pc_percent_, rt_repeat_load_percent_);
        CLOG("  cpu: push %.2f  prep %.2f  rec_dec %.2f  acq %.2f  rec_eye %.2f  sub %.2f  end %.2f ms",
             push_ms, prep_ms, decode_ms, acquire_ms, rec_eye_ms, submit_ms, endframe_ms);
        CLOG("  gpu: decode %.2f  draw %.2f ms (busy %.2f ms) | new frames %llu, repeats %llu, dropped %llu | dgram %llu rej %llu audio %llu(ur %llu,buf %dms)",
             presenter_.gpu_decode_latency_ms(), presenter_.gpu_draw_ms(), presenter_.gpu_decode_busy_ms(),
             (unsigned long long)rt_frames_decoded_,
             (unsigned long long)rt_frames_repeated_,
             (unsigned long long)rt_frames_dropped_,
             (unsigned long long)datagrams,
             (unsigned long long)rejected,
             (unsigned long long)rx_audio_pkts_.load(std::memory_order_relaxed),
             (unsigned long long)audio_.underruns(),
             audio_.adaptive_target_ms());
        // Pose round-trip. This is the only line that shows whether presented frames are
        // shown at the pose they were rendered for or at the live pose, which is the
        // difference between correct reprojection and doubled head motion. The one-shot
        // log in the present path reports the first frame, which is exactly the frame that
        // can never have a pose yet, so it always says "falling back" and says nothing.
        CLOG("  pose: matched %llu, fell back %llu (of %llu presented) | history %zu, last id %llu",
             (unsigned long long)pose_matches_, (unsigned long long)pose_fallbacks_,
             (unsigned long long)pose_matches_ + (unsigned long long)pose_fallbacks_,
             pose_history_count_, (unsigned long long)displayed_pose_id_);
        // The two id sequences, side by side. Until these agree numerically the lookup cannot
        // hit, and "0 matched" is a design fault rather than a timing miss -- which is the
        // distinction that took measuring instead of reasoning to settle.
        CLOG("  pose ids: sent %llu | wire %llu | history range %llu..%llu",
             (unsigned long long)last_sent_pose_id_, (unsigned long long)displayed_pose_id_,
             (unsigned long long)oldest_pose_id_,
             (unsigned long long)newest_pose_id_);
        const double rtt_mean = pose_rtt_count_ > 0 ? pose_rtt_sum_ms_ / double(pose_rtt_count_) : 0.0;
        const double lead_mean = lead_count_ > 0 ? lead_sum_ms_ / double(lead_count_) : 0.0;
        CLOG("  cadence: rtt mean %.1f max %.1f ms | lead %.1f/%.1f ms | predec %llu | newer-skipped %llu | gap-skipped %llu | superseded %llu | max repeat streak %u",
             rtt_mean, pose_rtt_max_ms_, lead_mean, feedback_.target_lead_ms(), (unsigned long long)predecoded_hits_,
             (unsigned long long)frames_skipped_newer_.load(),
             (unsigned long long)frames_skipped_gap_.load(std::memory_order_relaxed),
             (unsigned long long)frames_superseded_.load(), max_repeat_run_);
        const double s_mean = slack_count_ > 0 ? slack_sum_ms_ / double(slack_count_) : -1.0;
        const double s_min = slack_count_ > 0 ? slack_min_ms_ : -1.0;
        const double s_max = slack_count_ > 0 ? slack_max_ms_ : -1.0;
        const double s_rem = slack_count_ > 0 ? slack_rem_sum_ms_ / double(slack_count_) : -1.0;
        CLOG("  timing: slack S=%.2f/%.2f/%.2f ms (rem %.2f) | inline %llu | arr(<-5/-1.8/0/+1/>+1)=%llu/%llu/%llu/%llu/%llu | near-miss-rep %llu",
             s_min, s_mean, s_max, s_rem,
             (unsigned long long)inline_decode_hits_,
             (unsigned long long)arr_hist_[0], (unsigned long long)arr_hist_[1],
             (unsigned long long)arr_hist_[2], (unsigned long long)arr_hist_[3],
             (unsigned long long)arr_hist_[4], (unsigned long long)near_miss_repeats_);
        const uint64_t evicted_now = frames_superseded_.load();
        const uint64_t evict_foc_now = evict_missing_focus_.load(std::memory_order_relaxed);
        const uint64_t evict_per_now = evict_missing_periph_.load(std::memory_order_relaxed);
        const uint64_t evict_exp_now = evict_expired_.load(std::memory_order_relaxed);
        const uint64_t newer_now = frames_skipped_newer_.load();
        const uint64_t fec_now = fec_repairs_total_.load(std::memory_order_relaxed);
        const uint64_t gap_now = frames_skipped_gap_.load(std::memory_order_relaxed);
        const uint64_t mbox_ovr_now = decode_worker_.mailbox_overwritten();
        const uint64_t part_now = partial_decodes_.load(std::memory_order_relaxed);
        const uint64_t foc_only_now = focus_only_decodes_.load(std::memory_order_relaxed);
        const uint64_t skip_hon_now = skip_frames_honored_.load(std::memory_order_relaxed);
        if (debug_log_.load(std::memory_order_relaxed)) {
            const double wp_min = wait_period_min_ms_ < 1e8 ? wait_period_min_ms_ : 0.0;
            const double r_min = pose_rtt_min_ms_ < 1e8 ? pose_rtt_min_ms_ : 0.0;
            const double l_min = lead_count_ > 0 ? lead_min_ms_ : 0.0;
            const double l_max = lead_count_ > 0 ? lead_max_ms_ : 0.0;
            const double pred_mean = pred_count_ > 0 ? pred_sum_ms_ / double(pred_count_) : 0.0;
            const double rx_span_mean = stage_count_ > 0 ? rx_span_sum_ms_ / double(stage_count_) : 0.0;
            const double rx_focus_mean = stage_count_ > 0 ? rx_focus_sum_ms_ / double(stage_count_) : 0.0;
            const double dec_q_mean = stage_count_ > 0 ? dec_q_sum_ms_ / double(stage_count_) : 0.0;
            const double dec_wall_mean = stage_count_ > 0 ? decode_wall_sum_ms_ / double(stage_count_) : 0.0;
            const double gpu_dec_mean = gpu_stat_count_ > 0 ? gpu_decode_sum_ms_ / double(gpu_stat_count_) : 0.0;
            const double gpu_draw_mean = gpu_stat_count_ > 0 ? gpu_draw_sum_ms_ / double(gpu_stat_count_) : 0.0;
            const double rep_age_mean = repeat_decoding_ > 0
                ? repeat_in_flight_age_sum_ms_ / double(repeat_decoding_) : 0.0;
            const double gpu_dec_eff = gpu_dec_mean > 0.0 ? gpu_dec_mean : cur_gpu_dec;
            const double spill_dec_eff = active_codec_is_hybrid_.load(std::memory_order_relaxed)
                ? presenter_.gpu_decode_busy_ms()
                : gpu_dec_eff;
            const double decode_spill = (lead_count_ > 0) ? std::max(0.0, spill_dec_eff - lead_mean) : 0.0;
            const double hud_lat_est = rtt_mean > 0.0 ? (rtt_mean + decode_spill) : 0.0;
            CLOG("  debug xr/dec: wait_period %.2f/%.2f ms wait_max %.2f present_max %.2f | rx_foc %.2f/%.2f rx_span %.2f/%.2f pkt_gap_max %.2f dec_q %.2f/%.2f dec_wall %.2f/%.2f gpu_dec %.2f/%.2f gpu_draw %.2f/%.2f ms | rtt %.1f/%.1f/%.1f hud %.1f ping %.1f pred %.1f/%.1f | lead %.1f/%.1f/%.1f (tgt %.1f) phase_err %.2f/%.2f",
                 wp_min, wait_period_max_ms_, wait_ms_max_, present_ms_max_,
                 rx_focus_mean, rx_focus_max_ms_, rx_span_mean, rx_span_max_ms_, rx_pkt_gap_max_ms_,
                 dec_q_mean, dec_q_max_ms_,
                 dec_wall_mean, decode_wall_max_ms_,
                 gpu_dec_mean, gpu_decode_max_ms_, gpu_draw_mean, gpu_draw_max_ms_,
                 r_min, rtt_mean, pose_rtt_max_ms_, hud_lat_est, ping_rtt_ms_.load(std::memory_order_relaxed),
                 pred_mean, pred_max_ms_, l_min, lead_mean, l_max, feedback_.target_lead_ms(),
                 feedback_.last_raw_phase_err_ms(), feedback_.last_adj_phase_err_ms());
            CLOG("  debug repeats/drops: rep_dec=%llu (in_flight %.2f/%.2f ms) rep_nofrm=%llu cause(link=%llu pc=%llu load=%llu) grace_hits=%llu pre_focus=%llu part=%llu(foc=%llu) skip=%llu mbox_ovr=%llu buf=%d | win evicted_inc=%llu(foc=%llu,per=%llu,exp=%llu) newer=%llu fec_rep=%llu gap=%llu",
                 (unsigned long long)repeat_decoding_, rep_age_mean, repeat_in_flight_age_max_ms_,
                 (unsigned long long)repeat_no_frame_,
                 (unsigned long long)repeat_link_,
                 (unsigned long long)repeat_pc_,
                 (unsigned long long)repeat_load_,
                 (unsigned long long)grace_wait_hits_,
                 (unsigned long long)predecoded_focus_hits_,
                 (unsigned long long)(part_now - partial_decodes_reported_),
                 (unsigned long long)(foc_only_now - focus_only_decodes_reported_),
                 (unsigned long long)(skip_hon_now - skip_frames_honored_reported_),
                 (unsigned long long)(mbox_ovr_now - mailbox_overwritten_reported_),
                 jitter_ctrl_.target_extra_depth,
                 (unsigned long long)(evicted_now - evicted_incomplete_reported_),
                 (unsigned long long)(evict_foc_now - evict_focus_reported_),
                 (unsigned long long)(evict_per_now - evict_periph_reported_),
                 (unsigned long long)(evict_exp_now - evict_expired_reported_),
                 (unsigned long long)(newer_now - skipped_newer_reported_),
                 (unsigned long long)(fec_now - fec_repairs_reported_),
                 (unsigned long long)(gap_now - skipped_gap_reported_));
        }
        if (rt_frames_presented_ % 180 == 0) {
            const double p_ms = interval_ms > 1.0 ? interval_ms : 12.5;
            const WifiWindowSummary ws = wifi_telemetry_.ConsumeWindowSummary(wifi_window_start_ms_);
            const HostLagSummary hl = host_lag_.ConsumeWindow();
            wifi_window_start_ms_ = now;
            const uint64_t g4 = wifi_gap_hist_[0].exchange(0, std::memory_order_relaxed);
            const uint64_t gw = wifi_gap_hist_[1].exchange(0, std::memory_order_relaxed);
            const uint64_t gs = wifi_gap_hist_[2].exchange(0, std::memory_order_relaxed);
            const uint64_t gp = wifi_gap_hist_[3].exchange(0, std::memory_order_relaxed);
            const double kts_pct = hl.total_pkts > 0 ? (100.0 * double(hl.kts_pkts) / double(hl.total_pkts)) : 0.0;
            char rssi_buf[48];
            if (WifiTelemetryTracker::IsValidRssi(ws.rssi_last)) {
                snprintf(rssi_buf, sizeof(rssi_buf), "%d (min %d max %d) dBm",
                         ws.rssi_last, ws.rssi_min, ws.rssi_max);
            } else {
                snprintf(rssi_buf, sizeof(rssi_buf), "n/a");
            }
            char rx_buf[16], tx_buf[16];
            if (ws.rx_mbps > 0) snprintf(rx_buf, sizeof(rx_buf), "%d", ws.rx_mbps);
            else snprintf(rx_buf, sizeof(rx_buf), "n/a");
            if (ws.tx_mbps > 0) snprintf(tx_buf, sizeof(tx_buf), "%d", ws.tx_mbps);
            else snprintf(tx_buf, sizeof(tx_buf), "n/a");
            CLOG("  debug wifi: rssi %s | freq %d MHz (%s) link %d rx %s tx %s Mb/s | samples %d | gaps: >=4ms %llu, wide(>=%.2f) %llu, severe(>=%.2f) %llu, >=p %llu | fade %u roam %u rate_drop %u | host_lag p50/p95/max %.2f/%.2f/%.2f ms (>2ms %llu, kts %.0f%%)",
                 rssi_buf, ws.freq_mhz, WifiTelemetryTracker::BandLabel(ws.freq_mhz),
                 ws.link_mbps, rx_buf, tx_buf, ws.samples,
                 (unsigned long long)g4, p_ms * 0.58, (unsigned long long)gw,
                 p_ms * 0.72, (unsigned long long)gs, (unsigned long long)gp,
                 ws.fade_events, ws.roam_events, ws.rate_drop_events,
                 double(hl.p50_us) * 0.001, double(hl.p95_us) * 0.001, double(hl.max_us) * 0.001,
                 (unsigned long long)hl.gt2ms_pkts, kts_pct);
        }
        evicted_incomplete_reported_ = evicted_now;
        evict_focus_reported_ = evict_foc_now;
        evict_periph_reported_ = evict_per_now;
        evict_expired_reported_ = evict_exp_now;
        skipped_newer_reported_ = newer_now;
        fec_repairs_reported_ = fec_now;
        skipped_gap_reported_ = gap_now;
        mailbox_overwritten_reported_ = mbox_ovr_now;
        partial_decodes_reported_ = part_now;
        focus_only_decodes_reported_ = foc_only_now;
        skip_frames_honored_reported_ = skip_hon_now;
        pose_rtt_sum_ms_ = 0.0;
        pose_rtt_min_ms_ = 1e9;
        pose_rtt_max_ms_ = 0.0;
        pose_rtt_count_ = 0;
        lead_sum_ms_ = 0.0;
        lead_min_ms_ = 1e9;
        lead_max_ms_ = -1e9;
        lead_count_ = 0;
        predecoded_hits_ = 0;
        inline_decode_hits_ = 0;
        repeat_decoding_ = 0;
        repeat_no_frame_ = 0;
        repeat_link_ = 0;
        repeat_pc_ = 0;
        repeat_load_ = 0;
        repeat_in_flight_age_sum_ms_ = 0.0;
        repeat_in_flight_age_max_ms_ = 0.0;
        wait_period_min_ms_ = 1e9;
        wait_period_max_ms_ = 0.0;
        wait_ms_max_ = 0.0;
        present_ms_max_ = 0.0;
        gpu_decode_max_ms_ = 0.0;
        gpu_decode_sum_ms_ = 0.0;
        gpu_draw_max_ms_ = 0.0;
        gpu_draw_sum_ms_ = 0.0;
        gpu_stat_count_ = 0;
        decode_wall_sum_ms_ = 0.0;
        decode_wall_max_ms_ = 0.0;
        rx_span_sum_ms_ = 0.0;
        rx_span_max_ms_ = 0.0;
        rx_focus_sum_ms_ = 0.0;
        rx_focus_max_ms_ = 0.0;
        rx_pkt_gap_max_ms_ = 0.0;
        dec_q_sum_ms_ = 0.0;
        dec_q_max_ms_ = 0.0;
        stage_count_ = 0;
        pred_sum_ms_ = 0.0;
        pred_max_ms_ = 0.0;
        pred_count_ = 0;
        for (auto& b : arr_hist_) b = 0;
        near_miss_repeats_ = 0;
        grace_wait_hits_ = 0;
        predecoded_focus_hits_ = 0;
        slack_sum_ms_ = 0.0;
        slack_min_ms_ = 1e9;
        slack_max_ms_ = 0.0;
        slack_rem_sum_ms_ = 0.0;
        slack_count_ = 0;
        max_repeat_run_ = 0;
    }

    if (rt_frames_presented_ <= 30) {
        CLOG("slack-trace (stream %llu): S=%.2f ms cost=%.2f ms gpu_dec=%.2f gpu_draw=%.2f spare_raw=%.2f grace_cap=%.2f",
             (unsigned long long)rt_frames_presented_, s_ms, total_ms, cur_gpu_dec, cur_gpu_draw,
             last_spare_raw_ms_, last_grace_cap_ms_);
    }

    if (defer_vortex_shutdown_) {
        defer_vortex_shutdown_ = false;
        if (vortex_.is_ready()) {
            vortex_.WaitIdle();
            vortex_.Shutdown(/*device_wide_idle=*/false);
            CLOG("vortex: deferred shutdown complete after present %llu",
                 (unsigned long long)rt_frames_presented_);
        }
    }

    // Client-side focus-layer compositor filter auto-governor: protects against sustained Adreno
    // compositor overload (e.g. high refresh rates or thermal throttling) by stepping the Layer-1
    // focus filter down quality -> normal -> off, and restoring once GPU headroom recovers.
    if (compositor_filter_ && rt_frames_presented_ >= 360 && rt_frames_presented_ % 180 == 0) {
        const int min_tier = compositor_quality_ ? 0 : 1;
        // Gate on actual Adreno GPU decode busy time (not off-GPU MediaCodec Venus DSP latency)
        // so hardware H.264/HEVC/AV1 streams never falsely disable Quest 3 sharpness.
        const double comp_gpu_dec = presenter_.gpu_decode_busy_ms();
        const bool is_hot = (comp_gpu_dec > 6.0 || (comp_gpu_dec > 4.5 && rt_repeat_percent_ > 5.0));
        const bool is_cool = (comp_gpu_dec < 2.5 && rt_repeat_percent_ <= 1.0);
        if (is_hot) {
            comp_gov_hot_windows_++;
            comp_gov_cool_windows_ = 0;
            if (comp_gov_hot_windows_ >= 2 && comp_gov_tier_ < 2) {
                comp_gov_tier_++;
                comp_gov_hot_windows_ = 0;
                xr_.SetCompositionLayerFilter(comp_gov_tier_ < 2, comp_gov_tier_ == 0);
                CLOG("compositor: auto-governor stepped down focus filter to %s (gpu_busy=%.2f ms, reproj=%.1f%%)",
                     comp_gov_tier_ == 1 ? "normal" : "off", comp_gpu_dec, rt_repeat_percent_);
            }
        } else if (is_cool) {
            comp_gov_cool_windows_++;
            comp_gov_hot_windows_ = 0;
            if (comp_gov_cool_windows_ >= 8 && comp_gov_tier_ > min_tier) {
                comp_gov_tier_--;
                comp_gov_cool_windows_ = 0;
                xr_.SetCompositionLayerFilter(comp_gov_tier_ < 2, comp_gov_tier_ == 0);
                CLOG("compositor: auto-governor restored focus filter to %s (gpu_busy=%.2f ms, reproj=%.1f%%)",
                     comp_gov_tier_ == 0 ? "quality" : "normal", comp_gpu_dec, rt_repeat_percent_);
            }
        } else {
            comp_gov_hot_windows_ = 0;
            comp_gov_cool_windows_ = 0;
        }
    }
}

bool ClientEngine::StreamOnce() {
    DrainPendingRemoteConfigOnRenderThread();
    const int required_views = (layout_ == kLayoutFoveated) ? 4 : 1;

    RunPreDecodeWindow(required_views);

    // --- one OpenXR frame, every display period ---
    const double frame_start = NowMs();
    bool should_render = false;
    if (!xr_.WaitForFrame(should_render)) {
        // Pause timing while the OpenXR session is stopped/idle so resuming later starts cleanly.
        last_wake_ms_ = 0.0;
        prev_wake_ms_ = 0.0;
    last_wait_period_ms_ = 0.0;
        last_wake_ns_ = 0;
        display_deadline_ms_.store(0.0, std::memory_order_relaxed);
        if (xr_.session_lost()) return false;
        // The session is not running yet. Without a pause this would spin the CPU
        // while waiting for the runtime to advance the session state.
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
        return true;
    }
    const double wait_wake_ms = NowMs();
    if (prev_wake_ms_ > 0.0) {
        const double wp = wait_wake_ms - prev_wake_ms_;
        if (wp > 0.0 && wp < 250.0) last_wait_period_ms_ = wp;
        if (wp < wait_period_min_ms_) wait_period_min_ms_ = wp;
        if (wp > wait_period_max_ms_) wait_period_max_ms_ = wp;
    }
    prev_wake_ms_ = wait_wake_ms;
    last_wake_ms_ = wait_wake_ms;
    last_wake_ns_ = NowNs();
    display_deadline_ms_.store(xr_.predicted_display_steady_ms(), std::memory_order_relaxed);
    if (natural_wake_slack_ms_ <= 0.0 && xr_.wake_slack_ms() > 0.0 &&
        (transition_phase_ == TransitionPhase::FlashOut || transition_phase_ == TransitionPhase::Streaming)) {
        natural_wake_slack_ms_ = xr_.wake_slack_ms();
    }
    if (transition_phase_ != TransitionPhase::Streaming) {
        PumpVortexAudio();
    }
    {
        const float live_hz = xr_.refresh_hz();
        if (std::isfinite(live_hz) && live_hz >= 50.0f && live_hz <= 240.0f &&
            (last_presenter_hz_ <= 0.0f || std::fabs(live_hz - last_presenter_hz_) > 1.5f)) {
            last_presenter_hz_ = live_hz;
            presenter_.set_frame_period_ms(1000.0f / live_hz);
            CLOG("xr: live refresh rate changed -> %.1f Hz (presenter period=%.2f ms)",
                 live_hz, 1000.0 / static_cast<double>(live_hz));
        }
    }
    FlushPendingHaptics();
    // Defer non-critical control/mic/log/ping bookkeeping until after xrEndFrame so it runs
    // in the idle window before the next xrWaitFrame instead of eating compositor deadline headroom.
    auto run_post_present_bookkeeping = [this]() {
        if (video_peer_known_.load()) {
            SendDeviceProfileControl();
            MaybeSendBatteryStatusControl();
            FlushMicAudio();
            // Served from the frame thread rather than the receive thread so the send never
            // blocks the path that has to stay responsive to incoming video.
            ServicePendingLogRequest();
        }
        SendSessionPingsAndFeedback();
    };

    constexpr float kUnfocusedDimTarget = 0.18f;
    constexpr float kDimRampSeconds = 0.15f;
    const int64_t dim_now_ns = NowNs();
    const float dim_dt_sec = (last_dim_update_ns_ > 0)
        ? std::clamp(static_cast<float>(dim_now_ns - last_dim_update_ns_) * 1e-9f, 0.0f, 0.1f)
        : 0.0f;
    last_dim_update_ns_ = dim_now_ns;
    const float target_dim = xr_.session_focused() ? 1.0f : kUnfocusedDimTarget;
    if (unfocused_dim_factor_ != target_dim) {
        const float max_step = (kDimRampSeconds > 0.0f) ? (dim_dt_sec / kDimRampSeconds) : 1.0f;
        if (unfocused_dim_factor_ < target_dim) {
            unfocused_dim_factor_ = std::min(target_dim, unfocused_dim_factor_ + max_step);
        } else {
            unfocused_dim_factor_ = std::max(target_dim, unfocused_dim_factor_ - max_step);
        }
    }
    presenter_.SetDimFactor(unfocused_dim_factor_);

    constexpr int64_t kRefocusWaitGraceNs = 2'000'000'000LL;
    if (!xr_.session_focused()) {
        refocus_wait_grace_until_ns_ = NowNs() + kRefocusWaitGraceNs;
    }

    const bool pause_decode = !xr_.session_focused() || !should_render;
    if (decode_worker_.IsPaused() != pause_decode) {
        decode_worker_.SetPaused(pause_decode);
        CLOG("DecodeWorker %s (focused=%d shouldRender=%d)",
             pause_decode ? "paused" : "resumed",
             xr_.session_focused() ? 1 : 0,
             should_render ? 1 : 0);
    }

    if (!should_render) {
        static bool logged_no_render = false;
        if (!logged_no_render) { logged_no_render = true; CLOG("StreamOnce: should_render=false"); }
        // End the frame so the runtime keeps advancing the session, but do NOT consume the
        // assembled frame: on a static desktop it may be the only one available, and marking
        // it decoded here would leave nothing to present once rendering resumes.
        xr_.EndFrame(false);
        run_post_present_bookkeeping();
        return true;
    }

    if (!running_.load()) {
        xr_.EndFrame(false);
        return false;
    }
    const double last_vid = last_video_ms_.load();
    const double now_to = NowMs();
    const double last_log_ms = last_log_activity_ms_.load(std::memory_order_relaxed);
    const bool log_transfer_recent =
        pending_log_seq_.load(std::memory_order_acquire) != 0 ||
        (last_log_ms > 0.0 && (now_to - last_log_ms) < 2500.0);
    const double last_any = rx_last_any_ms_.load(std::memory_order_relaxed);
    const double any_ago_ms = last_any > 0.0 ? (now_to - last_any) : -1.0;
    // If audio/control packets are still arriving (< 2 s ago), the PC link is alive
    // (e.g. heavy map load or external frame limiter stall); tolerate up to 20 s of
    // video silence instead of kicking the headset into a reconnect loop at 4 s.
    const bool link_alive = (any_ago_ms >= 0.0 && any_ago_ms < 2000.0);
    const double video_timeout_ms = link_alive ? 20000.0 : 4000.0;
    if (last_vid > 0.0 && (now_to - last_vid) > video_timeout_ms && !log_transfer_recent) {
        CLOG("video stream timed out (>%.0f s); exiting session (vid_dgram=%llu rej=%llu audio=%llu ctrl=%llu comp_skip=%llu ret_skip=%llu last_wire=%u any_ago=%.0fms)",
             video_timeout_ms / 1000.0,
             (unsigned long long)rx_datagrams_.load(),
             (unsigned long long)rx_rejected_.load(),
             (unsigned long long)rx_audio_pkts_.load(std::memory_order_relaxed),
             (unsigned long long)rx_ctrl_pkts_.load(std::memory_order_relaxed),
             (unsigned long long)rx_completed_skips_.load(std::memory_order_relaxed),
             (unsigned long long)rx_retired_skips_.load(std::memory_order_relaxed),
             (unsigned)rx_last_frame_idx_.load(std::memory_order_relaxed),
             any_ago_ms);
        {
            std::lock_guard<std::mutex> lk(exit_mutex_);
            exit_error_ = "disconnected: stream ended";
        }
        xr_.EndFrame(false);
        return false;
    }
    const double stream_start_ms = stream_started_ms_.load(std::memory_order_relaxed);
    if (last_vid <= 0.0 && !have_decoded_frame_ && stream_start_ms > 0.0 &&
        (now_to - stream_start_ms) > 10000.0 && !log_transfer_recent) {
        const bool aes_hw = (crypto_aead_aes256gcm_is_available() != 0);
        const uint64_t vid_dgrams = rx_datagrams_.load();
        const uint64_t rejected = rx_rejected_.load();
        const uint64_t audio_pkts = rx_audio_pkts_.load(std::memory_order_relaxed);
        const uint64_t ctrl_pkts = rx_ctrl_pkts_.load(std::memory_order_relaxed);
        CLOG("stream: no video timeout — aes256gcm_hw=%d vid_dgram=%llu rej=%llu ctrl=%llu audio=%llu peer_known=%d",
             aes_hw ? 1 : 0,
             (unsigned long long)vid_dgrams,
             (unsigned long long)rejected,
             (unsigned long long)ctrl_pkts,
             (unsigned long long)audio_pkts,
             video_peer_known_.load() ? 1 : 0);
        {
            std::lock_guard<std::mutex> lk(exit_mutex_);
            exit_error_ = FormatNoVideoTimeoutError(aes_hw, rejected, vid_dgrams, ctrl_pkts);
        }
        xr_.EndFrame(false);
        return false;
    }

    // --- consume pre-decoded frame or decode a freshly completed one ---
    bool new_frame = false;
    uint32_t frame_index = 0;
    double picked_ready_ms = 0.0;
    bool had_skipped = false;
    double push_ms = 0.0;
    double prep_ms = 0.0;
    double decode_ms = 0.0;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    if (!TryAcquireOrDecodeFrame(required_views, new_frame, frame_index, picked_ready_ms, had_skipped,
                                 push_ms, prep_ms, decode_ms, cmd)) {
        run_post_present_bookkeeping();
        return true;
    }

    ApplyEyeOpticsAndTransition();

    double acquire_ms = 0.0, rec_eye_ms = 0.0, submit_ms = 0.0, endframe_ms = 0.0;
    if (!SubmitAndPresentFrame(cmd, new_frame, acquire_ms, rec_eye_ms, submit_ms, endframe_ms)) {
        run_post_present_bookkeeping();
        return true;
    }

    run_post_present_bookkeeping();
    RecordFrameStatsAndLog(new_frame, should_render, frame_start, decode_ms, push_ms, prep_ms,
                           acquire_ms, rec_eye_ms, submit_ms, endframe_ms);
    return true;
}

} // namespace pyrolinkvr