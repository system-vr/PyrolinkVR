// PyrolinkVR SteamVR driver: orchestrates HMD, controllers, direct mode, vsync pacing,
// pose channel ingest, and haptic feedback events.
#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <dxgi.h>
#include <algorithm>
#include <vector>
#include "blitter_d3d11.h"
#include "direct_mode.h"
#else
#include <cerrno>
#include <fcntl.h>
#include <sys/file.h>
#include <unistd.h>
#include "blitter_vk.h"
#include "direct_mode_vk.h"
#endif
#include "controller_device.h"
#include "frame_channel.h"
#include "frame_publisher.h"
#include "hand_tracker_device.h"
#include "hmd_device.h"
#include "lighthouse_finger_overlay.h"
#include "pose_channel.h"
#include "pose_state.h"
#include "vr_config.h"
#include "vr_log.h"
#include "vr_math.h"
#include "vr_platform.h"

#include <atomic>
#include <chrono>
#include <cmath>
#include <cstring>
#include <sstream>
#include <thread>

using namespace vr;
using namespace pyrolinkvr::bridge;

namespace {

bool is_driver_session_active() {
    if (const char* force = std::getenv("PYROLINKVR_FORCE_DRIVER_ACTIVE")) {
        if (force[0] == '1' || force[0] == 't' || force[0] == 'T') {
            return true;
        }
    }
#ifdef _WIN32
    HANDLE h = OpenEventW(SYNCHRONIZE, FALSE, L"Local\\PyrolinkVR.DriverActive");
    if (!h) {
        return false;
    }
    const DWORD wait_res = WaitForSingleObject(h, 0);
    CloseHandle(h);
    return wait_res == WAIT_OBJECT_0;
#else
    std::string path;
    if (const char* xdg = std::getenv("XDG_RUNTIME_DIR"); xdg && xdg[0] != '\0') {
        path = std::string(xdg) + "/pyrolinkvr_driver_active.lock";
    } else {
        path = "/dev/shm/pyrolinkvr_driver_active.lock";
    }
    const int fd = ::open(path.c_str(), O_RDWR);
    if (fd < 0) {
        return false;
    }
    bool active = false;
    if (::flock(fd, LOCK_EX | LOCK_NB) != 0) {
        active = (errno == EWOULDBLOCK || errno == EAGAIN);
    } else {
        ::flock(fd, LOCK_UN);
    }
    ::close(fd);
    return active;
#endif
}

const char* const kInterfaceVersions[] = {
    IServerTrackedDeviceProvider_Version,
    IVRDisplayComponent_Version,
    IVRDriverDirectModeComponent_Version,
    nullptr,
};

class Provider : public IServerTrackedDeviceProvider {
public:
    EVRInitError Init(IVRDriverContext* context) override {
        VR_INIT_SERVER_DRIVER_CONTEXT(context);
        if (!is_driver_session_active()) {
            log("Streamer VR session lock not active; deferring HMD registration");
            return VRInitError_Init_HmdNotFound;
        }
        config_ = load_config(join_path(module_directory(), "pyrolinkvr.cfg"));
        const DeviceProfileHint profile_hint = load_device_profile_hint();
        const auto driver_roots = discover_openvr_driver_roots();
        DeviceSpecs specs = select_device_specs(profile_hint, pfd_driver_available());
        resolve_device_icons(specs, driver_roots, /*has_vr_resources=*/true, &vr_resources_probe_icon);

#ifdef _WIN32
        const D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
        HRESULT create_hr = E_FAIL;
        {
            // Prefer discrete GPU over iGPU (e.g. RTX 3080 over Intel UHD 770) so vrbridge,
            // SteamVR compositor, hwcodec, and PyroWave all share one adapter for zero-copy.
            char adapter_env[128]{};
            const DWORD env_len = GetEnvironmentVariableA("PYROLINKVR_HWENC_ADAPTER", adapter_env, sizeof(adapter_env));
            std::string filter_lower = (env_len > 0 && env_len < sizeof(adapter_env)) ? std::string(adapter_env) : std::string();
            for (char& c : filter_lower) { if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a'); }
            int forced_idx = -1;
            if (!filter_lower.empty()) {
                bool all_digits = true;
                for (char c : filter_lower) { if (c < '0' || c > '9') { all_digits = false; break; } }
                if (all_digits) forced_idx = std::atoi(filter_lower.c_str());
            }
            struct AdapterCand { IDXGIAdapter1* adapter; int score; UINT idx; };
            std::vector<AdapterCand> cands;
            IDXGIFactory1* factory = nullptr;
            if (SUCCEEDED(CreateDXGIFactory1(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(&factory))) && factory != nullptr) {
                for (UINT idx = 0;; ++idx) {
                    IDXGIAdapter1* cand = nullptr;
                    if (factory->EnumAdapters1(idx, &cand) == DXGI_ERROR_NOT_FOUND) break;
                    if (!cand) continue;
                    DXGI_ADAPTER_DESC1 desc1{};
                    if (FAILED(cand->GetDesc1(&desc1))) { cand->Release(); continue; }
                    const bool is_sw = (desc1.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0u;
                    int score = pyrolinkvr::ScoreDxgiVrAdapter(
                        desc1.VendorId, static_cast<uint64_t>(desc1.DedicatedVideoMemory), is_sw);
                    if (score < 0) { cand->Release(); continue; }
                    if (!filter_lower.empty()) {
                        if (forced_idx >= 0) {
                            if (static_cast<int>(idx) == forced_idx) score += 10000;
                        } else {
                            char utf8[256]{};
                            WideCharToMultiByte(CP_UTF8, 0, desc1.Description, -1, utf8, sizeof(utf8), nullptr, nullptr);
                            std::string name_l(utf8);
                            for (char& c : name_l) { if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a'); }
                            if (name_l.find(filter_lower) != std::string::npos) score += 10000;
                        }
                    }
                    cands.push_back({cand, score, idx});
                }
                factory->Release();
            }
            std::sort(cands.begin(), cands.end(), [](const AdapterCand& a, const AdapterCand& b) {
                return (a.score != b.score) ? (a.score > b.score) : (a.idx < b.idx);
            });
            for (const auto& c : cands) {
                create_hr = D3D11CreateDevice(c.adapter, D3D_DRIVER_TYPE_UNKNOWN, nullptr, 0, levels, 2,
                                              D3D11_SDK_VERSION, &device_, nullptr, &context_);
                if (SUCCEEDED(create_hr) && device_ != nullptr && context_ != nullptr) break;
            }
            for (const auto& c : cands) c.adapter->Release();
        }
        if (FAILED(create_hr) || device_ == nullptr || context_ == nullptr) {
            create_hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, levels, 2,
                                          D3D11_SDK_VERSION, &device_, nullptr, &context_);
        }
        if (FAILED(create_hr) || device_ == nullptr || context_ == nullptr) {
            log("D3D11CreateDevice failed");
            return VRInitError_Init_HmdNotFound;
        }
        uint64_t adapter_luid_u64 = 0;
        {
            IDXGIDevice* dxgi_dev = nullptr;
            if (SUCCEEDED(device_->QueryInterface(__uuidof(IDXGIDevice), reinterpret_cast<void**>(&dxgi_dev))) &&
                dxgi_dev != nullptr) {
                const HRESULT prio_hr = dxgi_dev->SetGPUThreadPriority(7);
                char buf[384];
                std::snprintf(buf, sizeof(buf),
                              "DirectMode: IDXGIDevice::SetGPUThreadPriority(7) -> hr=0x%08lx",
                              static_cast<unsigned long>(prio_hr));
                log(buf);
                IDXGIAdapter* adapter = nullptr;
                if (SUCCEEDED(dxgi_dev->GetAdapter(&adapter)) && adapter != nullptr) {
                    DXGI_ADAPTER_DESC desc{};
                    if (SUCCEEDED(adapter->GetDesc(&desc))) {
                        std::memcpy(&adapter_luid_u64, &desc.AdapterLuid, sizeof(adapter_luid_u64));
                        publisher_.set_adapter_luid(adapter_luid_u64, true);
                        char utf8[256]{};
                        WideCharToMultiByte(CP_UTF8, 0, desc.Description, -1, utf8, sizeof(utf8), nullptr, nullptr);
                        std::snprintf(buf, sizeof(buf),
                                      "DirectMode: D3D11 adapter '%s' (vendor=0x%04x, vram=%llu MB, LUID=0x%016llx)",
                                      utf8, desc.VendorId,
                                      static_cast<unsigned long long>(desc.DedicatedVideoMemory / (1024ull * 1024ull)),
                                      static_cast<unsigned long long>(adapter_luid_u64));
                        log(buf);
                    }
                    adapter->Release();
                }
                dxgi_dev->Release();
            }
        }
        if (!blitter_.init(device_)) {
            blitter_.release();
            if (context_) { context_->Release(); context_ = nullptr; }
            if (device_)  { device_->Release();  device_ = nullptr; }
            return VRInitError_Init_HmdNotFound;
        }

        {
            ID3D11Multithread* mt = nullptr;
            if (SUCCEEDED(context_->QueryInterface(__uuidof(ID3D11Multithread),
                                                   reinterpret_cast<void**>(&mt))) && mt != nullptr) {
                mt->SetMultithreadProtected(TRUE);
                mt->Release();
            } else {
                log("ID3D11Multithread unavailable; the readback may race the compositor");
            }
        }
#else
        if (!blitter_.init()) {
            log("VkBlitter init failed");
            return VRInitError_Init_HmdNotFound;
        }
#endif

        if (!open_pose_channel()) {
            log("pose channel unavailable; the headset will not drive the view");
        }

        hmd_ = new Hmd(config_, &pose_, specs);
#ifdef _WIN32
        if (adapter_luid_u64 != 0) {
            hmd_->set_graphics_adapter_luid(adapter_luid_u64);
        }
        direct_mode_ = new DirectMode(device_, context_, config_, &pose_, &publisher_, &blitter_,
                                      targets_, views_, staging_);
#else
        direct_mode_ = new DirectMode(&blitter_, config_, &pose_, &publisher_);
#endif
        hmd_->set_direct_mode(direct_mode_);
        {
            uint32_t max_eye_h = 0;
            float fov_pad_pct = 0.0f;
            if (VRSettings()) {
                EVRSettingsError err = VRSettingsError_None;
                const int32_t v = VRSettings()->GetInt32("driver_pyrolinkvr", "maxEyeHeight", &err);
                if (err == VRSettingsError_None && v > 0) max_eye_h = static_cast<uint32_t>(v);
                err = VRSettingsError_None;
                const float p = VRSettings()->GetFloat("driver_pyrolinkvr", "fovPaddingPct", &err);
                if (err == VRSettingsError_None && p > 0.0f) fov_pad_pct = p;
            }
            if (const char* env_h = std::getenv("PYROLINKVR_MAX_EYE_HEIGHT"); env_h && env_h[0] != '\0') {
                const int v = std::atoi(env_h);
                if (v > 0) max_eye_h = static_cast<uint32_t>(v);
            }
            if (const char* env_p = std::getenv("PYROLINKVR_FOV_PADDING_PCT"); env_p && env_p[0] != '\0') {
                const float p = static_cast<float>(std::atof(env_p));
                if (p > 0.0f) fov_pad_pct = p;
            }
            // Only auto-clamp when the client requested an explicit target height (reqHeight > 0).
            // In Auto mode (requested_height == 0), leave cap at 0 (unclamped) so we never clamp to 1920p.
            if (max_eye_h == 0 && config_.requested_height >= 256u) {
                max_eye_h = config_.requested_height;
            }
            if (max_eye_h >= 256u) {
                direct_mode_->set_max_eye_height(max_eye_h);
            }
            if (fov_pad_pct > 0.0f) {
                hmd_->set_fov_padding_pct(fov_pad_pct);
                log("FOV over-render padding enabled: +" + std::to_string(fov_pad_pct) + "%");
            }
        }
        hmd_->set_standby_flag(&in_standby_);
        if (!VRServerDriverHost()->TrackedDeviceAdded("PLVR-0001", TrackedDeviceClass_HMD, hmd_)) {
            log("HMD device PLVR-0001 was rejected by SteamVR (e.g. another HMD/forcedDriver is active); "
                "aborting controller and hand-tracker registration");
            delete direct_mode_;
            direct_mode_ = nullptr;
            delete hmd_;
            hmd_ = nullptr;
            close_pose_channel();
            blitter_.release();
#ifdef _WIN32
            if (context_) { context_->Release(); context_ = nullptr; }
            if (device_)  { device_->Release();  device_ = nullptr; }
#endif
            return VRInitError_Init_HmdNotFound;
        }
        direct_mode_->start_publish_thread();
        hmd_->push_cached_eye_to_head();

        for (int i = 0; i < 2; i++) {
            controllers_[i] = new Controller(i == 1, &pose_, specs);
            VRServerDriverHost()->TrackedDeviceAdded(i == 1 ? "PLVR-CTRL-R" : "PLVR-CTRL-L",
                                                     TrackedDeviceClass_Controller, controllers_[i]);
        }

        // Register separate low-priority (-1) optical hand trackers ONLY in Hands + Controllers
        // (Auto) mode. In Lighthouse + Camera Fingers mode (3), suppress PLVR-HAND-L/R entirely
        // and hook IVRDriverInput inside vrserver.exe to splice optical fingers onto Lighthouse
        // controllers without bare-hand takeover churn.
        // Always install the IVRServerDriverHost hook so external Lighthouse controllers
        // obey the live Haptics Strength setting across all hand-tracking modes; camera
        // finger skeleton interception remains gated on hand_mode == 3.
        LighthouseFingerOverlay::Instance().InstallHostHook(VRServerDriverHost(), VRDriverContext());

        const int hand_mode = load_hand_tracking_mode_config();
        hand_mode_ = hand_mode;
        if (hand_mode == 2) {
            for (int i = 0; i < 2; i++) {
                hand_trackers_[i] = new HandTrackerDevice(i == 1, &pose_, specs);
                VRServerDriverHost()->TrackedDeviceAdded(i == 1 ? "PLVR-HAND-R" : "PLVR-HAND-L",
                                                         TrackedDeviceClass_Controller, hand_trackers_[i]);
            }
        } else if (hand_mode == 3) {
            // Keep PLVR-CTRL-L/R active until external Lighthouse controllers are actually
            // discovered so headset controllers still work when Lighthouse is powered off.
            LighthouseFingerOverlay::Instance().InstallHook(VRDriverInput(), VRDriverContext());
            LighthouseFingerOverlay::Instance().SetEnabled(true);
        }

        running_ = true;
#ifdef _WIN32
        init_pacer_timer();
        direct_mode_->set_post_present_wait([this] { pace_post_present(); });
#else
        vsync_thread_ = std::thread([this] { vsync_loop(); });
#endif
        pose_thread_ = std::thread([this] { pose_loop(); });
        log("driver ready (profile='" + specs.hmd_model_number + "' mfg='" + specs.hmd_manufacturer +
            "' icons: hmd=" + std::to_string(specs.hmd_icons.count()) +
            " L=" + std::to_string(specs.ctrl_left_icons.count()) +
            " R=" + std::to_string(specs.ctrl_right_icons.count()) +
            " roots=" + std::to_string(driver_roots.size()) +
            " hand_mode=" + std::to_string(hand_mode) + ")");
        return VRInitError_None;
    }

    void Cleanup() override {
        running_ = false;
        LighthouseFingerOverlay::Instance().UninstallHostHook();
        LighthouseFingerOverlay::Instance().UninstallHook();
        LighthouseFingerOverlay::Instance().ResetSlots();
        lfo_hand_view_ = nullptr;
        lfo_hand_shm_.close();
        pose_.arrived.notify_all();
    #ifdef _WIN32
        if (direct_mode_ != nullptr) {
            direct_mode_->set_post_present_wait({});
        }
#endif
        {
            // Ensure any in-flight PostPresent() wait has exited before tearing down direct_mode_/timer.
            std::lock_guard<std::mutex> pacer_lock(pacer_mutex_);
            close_pacer_timer();
        }
        if (vsync_thread_.joinable()) vsync_thread_.join();
        if (pose_thread_.joinable()) pose_thread_.join();
        if (direct_mode_ != nullptr) direct_mode_->stop_publish_thread();
        publisher_.close();
        close_pose_channel();
        blitter_.release();
#ifdef _WIN32
        for (int i = 0; i < DirectMode::kTargets; ++i) {
            if (views_[i]) { views_[i]->Release(); views_[i] = nullptr; }
            if (targets_[i]) { targets_[i]->Release(); targets_[i] = nullptr; }
            if (staging_[i]) { staging_[i]->Release(); staging_[i] = nullptr; }
        }
        if (context_) { context_->Release(); context_ = nullptr; }
        if (device_) { device_->Release(); device_ = nullptr; }
#endif
        for (int i = 0; i < 2; i++) { delete hand_trackers_[i]; hand_trackers_[i] = nullptr; }
        for (int i = 0; i < 2; i++) { delete controllers_[i]; controllers_[i] = nullptr; }
        delete direct_mode_; direct_mode_ = nullptr;
        delete hmd_; hmd_ = nullptr;
        VR_CLEANUP_SERVER_DRIVER_CONTEXT();
    }

    const char* const* GetInterfaceVersions() override { return k_InterfaceVersions; }

    void RunFrame() override {
        if (direct_mode_ != nullptr) {
            vr::Compositor_FrameTiming ft{};
            ft.m_nSize = sizeof(ft);
            if (vr::VRServerDriverHost()->GetFrameTimings(&ft, 1) > 0) {
                const float app_gpu_ms = ft.m_flPreSubmitGpuMs + ft.m_flPostSubmitGpuMs;
                const float gpu_ms = app_gpu_ms > 0.0f ? app_gpu_ms : ft.m_flCompositorRenderGpuMs;
                direct_mode_->set_game_gpu_ms(gpu_ms);
                const bool full_rate_presents =
                    (ft.m_nNumFramePresents <= 1u) &&
                    (ft.m_nNumMisPresented == 0u) &&
                    (ft.m_nNumDroppedFrames == 0u);
                direct_mode_->set_full_rate_presents(full_rate_presents);
                {
                    std::lock_guard<std::mutex> lock(ft_mutex_);
                    last_ft_ = ft;
                    have_ft_ = true;
                }
                if (!logged_frame_timings_ && (ft.m_flPreSubmitGpuMs > 0.0f || ft.m_flCompositorRenderGpuMs > 0.0f)) {
                    logged_frame_timings_ = true;
                    std::ostringstream text;
                    text.setf(std::ios::fixed);
                    text.precision(2);
                    text << "frame timings sample: preSubmit=" << ft.m_flPreSubmitGpuMs
                         << "ms postSubmit=" << ft.m_flPostSubmitGpuMs
                         << "ms compGpu=" << ft.m_flCompositorRenderGpuMs
                         << "ms totalGpu=" << ft.m_flTotalRenderGpuMs
                         << "ms idleCpu=" << ft.m_flCompositorIdleCpuMs << "ms";
                    log(text.str());
                }
            }
        }
        if (hand_mode_ == 3) {
            LighthouseFingerOverlay::Instance().PushSyntheticSkeletonsIfNeeded();
        }
        for (int hand = 0; hand < 2; ++hand) {
            if (controllers_[hand] != nullptr) {
                const bool suppress =
                    (hand_mode_ == 3) &&
                    LighthouseFingerOverlay::Instance().HasDiscoveredExternalController(hand);
                controllers_[hand]->SetLighthouseSuppressed(suppress);
                controllers_[hand]->FlushPendingSkeleton();
            }
            if (hand_trackers_[hand] != nullptr) {
                hand_trackers_[hand]->FlushPendingSkeleton();
            }
        }
        VREvent_t ev{};
        while (VRServerDriverHost()->PollNextEvent(&ev, sizeof(ev))) {
            if (ev.eventType != VREvent_Input_HapticVibration) continue;
            const auto& hv = ev.data.hapticVibration;
            for (int hand = 0; hand < 2; ++hand) {
                if (controllers_[hand] != nullptr &&
                    hv.componentHandle == controllers_[hand]->haptic_handle()) {
                    write_haptic_pulse(hand, hv.fDurationSeconds, hv.fFrequency, hv.fAmplitude);
                    break;
                }
            }
        }
    }

    bool ShouldBlockStandbyMode() override {
        return pose_.hmd_connected.load(std::memory_order_relaxed);
    }
    void EnterStandby() override { in_standby_.store(true); log("SteamVR asked for standby"); }
    void LeaveStandby() override { in_standby_.store(false); log("SteamVR left standby"); }

private:
    bool open_pose_channel() {
        if (!pose_event_.is_open()) {
            pose_event_.open(pyrolinkvr::kPoseChannelEventName, /*owner=*/true);
        }
        if (!pose_mapping_.create_or_open(pyrolinkvr::kPoseChannelName, pyrolinkvr::kPoseChannelSize)) {
            return false;
        }
        pose_base_ = pose_mapping_.data();
        std::memset(pose_base_, 0, pyrolinkvr::kPoseChannelSize);
        *reinterpret_cast<uint32_t*>(pose_base_ + 0) = pyrolinkvr::kPoseChannelMagic;
        *reinterpret_cast<uint32_t*>(pose_base_ + 4) = pyrolinkvr::kPoseChannelVersion;
        return true;
    }

    void write_haptic_pulse(int hand, float duration_s, float frequency_hz, float amplitude) {
        if (pose_base_ == nullptr || (hand != 0 && hand != 1)) return;
        const uint32_t offset = pyrolinkvr::kHapticRecordOffset + uint32_t(hand) * pyrolinkvr::kHapticSlotSize;
        std::memcpy(pose_base_ + offset + pyrolinkvr::kHapticOffsetDuration, &duration_s, sizeof(duration_s));
        std::memcpy(pose_base_ + offset + pyrolinkvr::kHapticOffsetFrequency, &frequency_hz, sizeof(frequency_hz));
        std::memcpy(pose_base_ + offset + pyrolinkvr::kHapticOffsetAmplitude, &amplitude, sizeof(amplitude));
        memory_barrier();
        const uint32_t next_seq = ++haptic_seq_[hand];
        std::memcpy(pose_base_ + offset + pyrolinkvr::kHapticOffsetSeq, &next_seq, sizeof(next_seq));
    }

    void close_pose_channel() {
        pose_event_.close();
        pose_mapping_.close();
        pose_base_ = nullptr;
    }

    bool read_pose(uint64_t* id_out) {
        if (pose_base_ == nullptr) return false;
        const uint64_t before = *reinterpret_cast<const volatile uint64_t*>(
            pose_base_ + pyrolinkvr::kPoseOffsetSequence);
        if ((before & 1) != 0) return false;

        const uint32_t pre_flags = *reinterpret_cast<const volatile uint32_t*>(
            pose_base_ + pyrolinkvr::kPoseOffsetFlags);
        const uint64_t id = *reinterpret_cast<const volatile uint64_t*>(
            pose_base_ + pyrolinkvr::kPoseOffsetId);
        const bool is_disconnect = (pre_flags & pyrolinkvr::kPoseFlagDisconnected) != 0;
        if (!is_disconnect && (id == 0 || id == last_pose_read_)) return false;
        if (is_disconnect && before == last_seq_read_) return false;

        float position[3], orientation[4], linear[3], angular[3], fov[4], fov2[4];
        std::memcpy(position, pose_base_ + pyrolinkvr::kPoseOffsetPosition, sizeof(position));
        std::memcpy(orientation, pose_base_ + pyrolinkvr::kPoseOffsetOrientation, sizeof(orientation));
        std::memcpy(linear, pose_base_ + pyrolinkvr::kPoseOffsetLinearVelocity, sizeof(linear));
        std::memcpy(angular, pose_base_ + pyrolinkvr::kPoseOffsetAngularVelocity, sizeof(angular));
        std::memcpy(fov, pose_base_ + pyrolinkvr::kPoseOffsetFov, sizeof(fov));
        std::memcpy(fov2, pose_base_ + pyrolinkvr::kPoseOffsetFov2, sizeof(fov2));
        const uint32_t flags = *reinterpret_cast<const volatile uint32_t*>(
            pose_base_ + pyrolinkvr::kPoseOffsetFlags);

        ControllerState hands[2];
        for (int i = 0; i < 2; i++) {
            const uint32_t base = i == 0 ? pyrolinkvr::kControllerLeftOffset
                                         : pyrolinkvr::kControllerRightOffset;
            ControllerState& c = hands[i];
            const uint32_t cflags = *reinterpret_cast<const volatile uint32_t*>(
                pose_base_ + base + pyrolinkvr::kCtrlOffsetFlags);
            c.active = (cflags & pyrolinkvr::kCtrlFlagActive) != 0;
            c.buttons = *reinterpret_cast<const volatile uint32_t*>(
                pose_base_ + base + pyrolinkvr::kCtrlOffsetButtons);
            float gp[3], gr[4], ap[3], ar[4], lv[3], av[3];
            std::memcpy(gp, pose_base_ + base + pyrolinkvr::kCtrlOffsetGripPos, sizeof(gp));
            std::memcpy(gr, pose_base_ + base + pyrolinkvr::kCtrlOffsetGripRot, sizeof(gr));
            std::memcpy(ap, pose_base_ + base + pyrolinkvr::kCtrlOffsetAimPos, sizeof(ap));
            std::memcpy(ar, pose_base_ + base + pyrolinkvr::kCtrlOffsetAimRot, sizeof(ar));
            std::memcpy(lv, pose_base_ + base + pyrolinkvr::kCtrlOffsetLinear, sizeof(lv));
            std::memcpy(av, pose_base_ + base + pyrolinkvr::kCtrlOffsetAngular, sizeof(av));
            c.grip_orientation = {gr[3], gr[0], gr[1], gr[2]};
            c.aim_orientation = {ar[3], ar[0], ar[1], ar[2]};
            for (int k = 0; k < 3; ++k) {
                c.grip_position[k] = gp[k];
                c.aim_position[k] = ap[k];
                c.linear_velocity[k] = lv[k];
                c.angular_velocity[k] = av[k];
            }
            c.trigger = *reinterpret_cast<const volatile float*>(
                pose_base_ + base + pyrolinkvr::kCtrlOffsetTrigger);
            c.grip = *reinterpret_cast<const volatile float*>(
                pose_base_ + base + pyrolinkvr::kCtrlOffsetGrip);
            c.thumbstick_x = *reinterpret_cast<const volatile float*>(
                pose_base_ + base + pyrolinkvr::kCtrlOffsetStickX);
            c.thumbstick_y = *reinterpret_cast<const volatile float*>(
                pose_base_ + base + pyrolinkvr::kCtrlOffsetStickY);
        }

        float eye_left[3] = {}, eye_right[3] = {};
        const uint32_t eye_flags = *reinterpret_cast<const volatile uint32_t*>(
            pose_base_ + pyrolinkvr::kEyeRecordOffset + pyrolinkvr::kEyeOffsetFlags);
        std::memcpy(eye_left, pose_base_ + pyrolinkvr::kEyeRecordOffset + pyrolinkvr::kEyeOffsetLeft, sizeof(eye_left));
        std::memcpy(eye_right, pose_base_ + pyrolinkvr::kEyeRecordOffset + pyrolinkvr::kEyeOffsetRight, sizeof(eye_right));
        float eye_left_rot[4] = {}, eye_right_rot[4] = {};
        std::memcpy(eye_left_rot, pose_base_ + pyrolinkvr::kEyeRecordOffset + pyrolinkvr::kEyeOffsetLeftRot, sizeof(eye_left_rot));
        std::memcpy(eye_right_rot, pose_base_ + pyrolinkvr::kEyeRecordOffset + pyrolinkvr::kEyeOffsetRightRot, sizeof(eye_right_rot));
        const float refresh_hz = *reinterpret_cast<const volatile float*>(
            pose_base_ + pyrolinkvr::kEyeRecordOffset + pyrolinkvr::kEyeOffsetRefreshHz);
        float phase_err_ms = 0.0f;
        std::memcpy(&phase_err_ms, pose_base_ + pyrolinkvr::kPoseOffsetPhaseErrMs, sizeof(phase_err_ms));
        const uint32_t phase_seq = *reinterpret_cast<const volatile uint32_t*>(
            pose_base_ + pyrolinkvr::kPoseOffsetPhaseSeq);

        uint32_t status_flags = 0;
        uint8_t status_hmd_pct = 255;
        uint8_t status_left_pct = 255;
        uint8_t status_right_pct = 255;
        uint8_t status_haptics_pct = 100;
        uint64_t status_battery_id = 0;
        const uint32_t mapped_version = *reinterpret_cast<const volatile uint32_t*>(pose_base_ + 4);
        if (mapped_version >= 8) {
            const uint8_t* sb = pose_base_ + pyrolinkvr::kStatusRecordOffset;
            status_flags = *reinterpret_cast<const volatile uint32_t*>(sb + pyrolinkvr::kStatusOffsetFlags);
            status_hmd_pct = *reinterpret_cast<const volatile uint8_t*>(sb + pyrolinkvr::kStatusOffsetHmdPct);
            status_left_pct = *reinterpret_cast<const volatile uint8_t*>(sb + pyrolinkvr::kStatusOffsetLeftPct);
            status_right_pct = *reinterpret_cast<const volatile uint8_t*>(sb + pyrolinkvr::kStatusOffsetRightPct);
            status_haptics_pct = *reinterpret_cast<const volatile uint8_t*>(sb + pyrolinkvr::kStatusOffsetHapticsPct);
            std::memcpy(&status_battery_id, sb + pyrolinkvr::kStatusOffsetBatteryId, sizeof(status_battery_id));
        }

        const uint64_t after = *reinterpret_cast<const volatile uint64_t*>(
            pose_base_ + pyrolinkvr::kPoseOffsetSequence);
        if (after != before) return false;

        latest_head_flags_ = flags;
        last_seq_read_ = before;
        latest_status_flags_ = status_flags;
        latest_status_hmd_pct_ = status_hmd_pct;
        latest_status_left_pct_ = status_left_pct;
        latest_status_right_pct_ = status_right_pct;
        latest_status_haptics_pct_ = status_haptics_pct;
        latest_status_battery_id_ = status_battery_id;
        latest_ctrl_active_[0] = hands[0].active;
        latest_ctrl_active_[1] = hands[1].active;

        {
            std::lock_guard<std::mutex> lock(pose_.mutex);
            pose_.phase_err_ms = phase_err_ms;
            pose_.phase_seq = phase_seq;
            pose_.debug_log = (flags & pyrolinkvr::kPoseFlagDebugLog) != 0;
            for (int i = 0; i < 3; ++i) {
                pose_.position[i] = position[i];
                pose_.linear_velocity[i] = (flags & pyrolinkvr::kPoseFlagVelocityValid) ? linear[i] : 0.0;
                pose_.angular_velocity[i] = (flags & pyrolinkvr::kPoseFlagVelocityValid) ? angular[i] : 0.0;
            }
            pose_.orientation = {orientation[3], orientation[0], orientation[1], orientation[2]};
            if (flags & pyrolinkvr::kPoseFlagFovValid) {
                for (int i = 0; i < 4; ++i) {
                    pose_.fov[i] = fov[i];
                    pose_.fov2[i] = fov2[i];
                }
                pose_.have_fov = true;
            }
            const uint64_t rx_us = now_us();
            pose_.latest_recv_us.store(rx_us, std::memory_order_relaxed);
            pose_.remember(id, pose_.orientation, pose_.position, rx_us);
            pose_.left = hands[0];
            pose_.right = hands[1];
            if ((eye_flags & pyrolinkvr::kEyeFlagValid) != 0) {
                for (int i = 0; i < 3; ++i) {
                    pose_.eye_left[i] = eye_left[i];
                    pose_.eye_right[i] = eye_right[i];
                }
                const double ln = std::sqrt(eye_left_rot[0] * eye_left_rot[0] + eye_left_rot[1] * eye_left_rot[1]
                                          + eye_left_rot[2] * eye_left_rot[2] + eye_left_rot[3] * eye_left_rot[3]);
                const double rn = std::sqrt(eye_right_rot[0] * eye_right_rot[0] + eye_right_rot[1] * eye_right_rot[1]
                                          + eye_right_rot[2] * eye_right_rot[2] + eye_right_rot[3] * eye_right_rot[3]);
                pose_.eye_left_rot = ln > 0.5 ? HmdQuaternion_t{eye_left_rot[3], eye_left_rot[0],
                                                                eye_left_rot[1], eye_left_rot[2]}
                                              : HmdQuaternion_t{1, 0, 0, 0};
                pose_.eye_right_rot = rn > 0.5 ? HmdQuaternion_t{eye_right_rot[3], eye_right_rot[0],
                                                                 eye_right_rot[1], eye_right_rot[2]}
                                               : HmdQuaternion_t{1, 0, 0, 0};
                pose_.have_eyes = true;
            }
            if (refresh_hz > 20.0f && refresh_hz <= 241.0f) pose_.refresh_hz = refresh_hz;
        }

        pose_.id.store(id);
        last_pose_read_ = id;
        *id_out = id;
        pose_.arrived.notify_all();
        if (id == 1 || id % 500 == 0) {
            std::ostringstream text;
            text << "pose " << id << " height " << position[1] << " m (as reported by the headset)"
                 << " pos(" << position[0] << "," << position[1] << "," << position[2] << ")";
            log(text.str());
        }
        return true;
    }

    void poll_lighthouse_optical_hands() {
        auto register_own = [&](uint32_t obj_id) {
            if (obj_id != k_unTrackedDeviceIndexInvalid) {
                LighthouseFingerOverlay::Instance().RegisterOwnContainer(
                    VRProperties()->TrackedDeviceToPropertyContainer(obj_id));
            }
        };
        if (!lfo_own_containers_registered_) {
            bool all_ready = (hmd_ != nullptr && hmd_->object_id() != k_unTrackedDeviceIndexInvalid);
            if (hmd_ != nullptr) register_own(hmd_->object_id());
            for (int i = 0; i < 2; ++i) {
                if (controllers_[i] != nullptr) {
                    if (controllers_[i]->object_id() == k_unTrackedDeviceIndexInvalid) all_ready = false;
                    else register_own(controllers_[i]->object_id());
                }
                if (hand_trackers_[i] != nullptr) {
                    if (hand_trackers_[i]->object_id() == k_unTrackedDeviceIndexInvalid) all_ready = false;
                    else register_own(hand_trackers_[i]->object_id());
                }
            }
            lfo_own_containers_registered_ = all_ready;
        }

        if (hand_mode_ != 3) {
            for (int i = 0; i < 2; ++i) {
                if (controllers_[i] != nullptr) controllers_[i]->SetLighthouseSuppressed(false);
            }
            LighthouseFingerOverlay::Instance().SetEnabled(false);
            return;
        }
        for (int i = 0; i < 2; ++i) {
            if (controllers_[i] != nullptr) {
                controllers_[i]->SetLighthouseSuppressed(
                    LighthouseFingerOverlay::Instance().HasDiscoveredExternalController(i));
            }
        }
        LighthouseFingerOverlay::Instance().SetEnabled(true);

        if (!lfo_hand_view_) {
            const uint64_t ms = now_us() / 1000ULL;
            if (ms - lfo_last_open_ms_ < 500) return;
            lfo_last_open_ms_ = ms;
            if (!lfo_hand_shm_.open_read_only(pyrolinkvr::kHandTrackingChannelName, pyrolinkvr::kHandTrackingShmSize))
                return;
            lfo_hand_view_ = reinterpret_cast<const pyrolinkvr::HandTrackingSharedMemory*>(lfo_hand_shm_.data());
            if (!lfo_hand_view_) {
                lfo_hand_shm_.close();
                return;
            }
        }

        const uint64_t s1 = lfo_hand_view_->sequence;
        if (s1 == 0 || (s1 & 1u) != 0 || s1 == lfo_cached_seq_) return;
        memory_barrier();
        const uint32_t enabled = lfo_hand_view_->enabled;
        const uint32_t mode = lfo_hand_view_->host_mode;
        const pyrolinkvr::HandTrackingPacket pkt = lfo_hand_view_->packet;
        memory_barrier();
        if (lfo_hand_view_->sequence != s1) return;
        lfo_cached_seq_ = s1;

        if (enabled == 0 || mode != 3 ||
            pkt.magic != pyrolinkvr::kHandTrackingMagic ||
            pkt.version != pyrolinkvr::kHandTrackingVersion) {
            LighthouseFingerOverlay::Instance().UpdateOpticalHand(false, nullptr, 0, false);
            LighthouseFingerOverlay::Instance().UpdateOpticalHand(true, nullptr, 0, false);
            return;
        }

        const uint64_t sample_us = static_cast<uint64_t>(
            std::chrono::duration_cast<std::chrono::microseconds>(
                std::chrono::steady_clock::now().time_since_epoch()).count());
        const bool left_optical = (pkt.left.flags & pyrolinkvr::kHandFlagActive) != 0 &&
                                  (pkt.left.flags & pyrolinkvr::kHandFlagOptical) != 0;
        const bool right_optical = (pkt.right.flags & pyrolinkvr::kHandFlagActive) != 0 &&
                                   (pkt.right.flags & pyrolinkvr::kHandFlagOptical) != 0;

        if (left_optical) {
            vr::VRBoneTransform_t bones[31]{};
            ConvertPlhtToValveSkeleton(pkt.left, false, bones);
            LighthouseFingerOverlay::Instance().UpdateOpticalHand(false, bones, sample_us, true);
        } else {
            LighthouseFingerOverlay::Instance().UpdateOpticalHand(false, nullptr, 0, false);
        }

        if (right_optical) {
            vr::VRBoneTransform_t bones[31]{};
            ConvertPlhtToValveSkeleton(pkt.right, true, bones);
            LighthouseFingerOverlay::Instance().UpdateOpticalHand(true, bones, sample_us, true);
        } else {
            LighthouseFingerOverlay::Instance().UpdateOpticalHand(true, nullptr, 0, false);
        }
    }

    void push_poses_to_steamvr() {
        std::lock_guard<std::mutex> push_lock(push_poses_mutex_);
        poll_lighthouse_optical_hands();
        if (hmd_ != nullptr && hmd_->object_id() != k_unTrackedDeviceIndexInvalid) {
            VRServerDriverHost()->TrackedDevicePoseUpdated(hmd_->object_id(), hmd_->GetPose(),
                                                           sizeof(DriverPose_t));
        }
        // Update hand trackers first so pose_.bare_hand_active[] is fresh before controllers_
        // decide whether to yield hand assignment on this tick.
        for (int i = 0; i < 2; i++) {
            if (hand_trackers_[i] == nullptr) continue;
            const uint32_t hid = hand_trackers_[i]->object_id();
            if (hid == k_unTrackedDeviceIndexInvalid) continue;
            VRServerDriverHost()->TrackedDevicePoseUpdated(hid, hand_trackers_[i]->GetPose(),
                                                           sizeof(DriverPose_t));
            hand_trackers_[i]->UpdateInput();
        }
        for (int i = 0; i < 2; i++) {
            if (controllers_[i] == nullptr) continue;
            const uint32_t cid = controllers_[i]->object_id();
            if (cid == k_unTrackedDeviceIndexInvalid) continue;
            VRServerDriverHost()->TrackedDevicePoseUpdated(cid, controllers_[i]->GetPose(),
                                                           sizeof(DriverPose_t));
            controllers_[i]->UpdateInput();
        }
    }


    void init_pacer_timer() {
#ifdef _WIN32
#ifndef CREATE_WAITABLE_TIMER_HIGH_RESOLUTION
#define CREATE_WAITABLE_TIMER_HIGH_RESOLUTION 0x00000002
#endif
        if (pacer_timer_ == nullptr) {
            pacer_timer_ = CreateWaitableTimerExW(
                nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        }
#endif
    }

    void close_pacer_timer() {
#ifdef _WIN32
        if (pacer_timer_ != nullptr) {
            CloseHandle(pacer_timer_);
            pacer_timer_ = nullptr;
        }
#endif
    }

    bool wait_until_deadline(std::chrono::steady_clock::time_point next,
                             std::chrono::steady_clock::time_point latch_at) {
        bool pre_vsync_pose_pushed = false;
        for (;;) {
            if (!running_) return false;
            const auto now = std::chrono::steady_clock::now();
            if (now >= next) break;
            if (!pre_vsync_pose_pushed && now >= latch_at) {
                // Latch the newest headset/controller pose right before releasing the VSync
                // boundary so SteamVR's NewPosesReady samples minimal-age tracking.
                push_poses_to_steamvr();
                pre_vsync_pose_pushed = true;
            }
            const auto wait_target = pre_vsync_pose_pushed ? next : latch_at;
            const auto remaining = std::chrono::duration_cast<std::chrono::microseconds>(wait_target - now);
            if (remaining.count() <= 0) {
                cpu_yield();
                continue;
            }
#ifdef _WIN32
            if (pacer_timer_ != nullptr && remaining.count() > 1400) {
                LARGE_INTEGER due{};
                due.QuadPart = -static_cast<LONGLONG>(remaining.count() - 800) * 10LL;
                if (SetWaitableTimer(pacer_timer_, &due, 0, nullptr, nullptr, FALSE)) {
                    WaitForSingleObject(pacer_timer_, 10);
                } else {
                    std::this_thread::sleep_for(std::chrono::milliseconds(1));
                }
            } else if (pacer_timer_ == nullptr && remaining.count() > 2500) {
                std::this_thread::sleep_for(std::chrono::milliseconds(1));
            } else {
                cpu_yield();
            }
#else
            if (remaining.count() > 1400) {
                std::this_thread::sleep_for(std::chrono::microseconds(remaining.count() - 700));
            } else {
                cpu_yield();
            }
#endif
        }
        if (!pre_vsync_pose_pushed) {
            push_poses_to_steamvr();
        }
        return true;
    }

    void step_pacer_feedback(std::chrono::steady_clock::time_point next,
                             bool& reset_clock_on_rate_change) {
        const auto woken_at = std::chrono::steady_clock::now();
        const double wake_late_us = std::chrono::duration<double, std::micro>(woken_at - next).count();
        pacer_wake_late_us_stats_.add(wake_late_us > 0.0 ? wake_late_us : 0.0);

        bool debug_log = false;
        float dbg_phase_err_ms = 0.0f;
        uint32_t dbg_phase_seq = 0;
        {
            std::lock_guard<std::mutex> lock(pose_.mutex);
            if (pose_.refresh_hz > 20.0f && std::fabs(pose_.refresh_hz - pacer_hz_) > 0.5f) {
                pacer_hz_ = pose_.refresh_hz;
                pacer_interval_ = std::chrono::nanoseconds(int64_t(std::llround(1000000000.0 / double(pacer_hz_))));
                reset_clock_on_rate_change = true;
                rate_changed_ = true;
                pacer_phase_slew_.reset();
            }
            if (pose_.scene_changed.exchange(false, std::memory_order_relaxed)) {
                pacer_phase_slew_.reset();
            }
            const double period_us = double(pacer_interval_.count()) / 1000.0;
            pacer_phase_slew_.on_feedback(pose_.phase_seq, pose_.phase_err_ms, period_us);
            debug_log = pose_.debug_log;
            dbg_phase_err_ms = pose_.phase_err_ms;
            dbg_phase_seq = pose_.phase_seq;
        }
        {
            std::lock_guard<std::mutex> ft_lock(ft_mutex_);
            if (have_ft_) {
                const double period_us = double(pacer_interval_.count()) / 1000.0;
                const double target_latch_us = compute_pose_latch_lead_us(
                    last_ft_.m_flNewPosesReadyMs, last_ft_.m_flCompositorRenderStartMs, period_us);
                pacer_latch_lead_us_ = pacer_latch_lead_us_ * 0.90 + target_latch_us * 0.10;
            }
        }
        if (rate_changed_) {
            rate_changed_ = false;
            if (hmd_ != nullptr) hmd_->set_refresh_rate(pacer_hz_);
            std::ostringstream text;
            text << "pacing at the headset's rate: " << pacer_hz_ << " Hz";
            log(text.str());
        }
        pacer_debug_log_ = debug_log;
        pacer_dbg_phase_err_ms_ = dbg_phase_err_ms;
        pacer_dbg_phase_seq_ = dbg_phase_seq;
    }

    void maybe_log_cadence(double phase_step_us) {
        const auto now = std::chrono::steady_clock::now();
        if (now - pacer_last_report_ < std::chrono::seconds(5)) return;

        const double secs = std::chrono::duration<double>(now - pacer_last_report_).count();
        const uint64_t comp_presents = direct_mode_ ? direct_mode_->compositor_presents() : 0;
        const uint64_t published = direct_mode_ ? direct_mode_->published() : 0;
        const uint64_t overwritten = direct_mode_ ? direct_mode_->overwritten() : 0;
        const uint64_t matched = direct_mode_ ? direct_mode_->pose_matched() : 0;
        const uint64_t missed = direct_mode_ ? direct_mode_->pose_missed() : 0;
        if (pacer_vsync_stats_.count > 0) {
            std::ostringstream text;
            text.setf(std::ios::fixed);
            text.precision(2);
            text << "cadence: vsync " << double(pacer_vsync_stats_.count) / secs << "/s target "
                 << pacer_hz_ << " Hz | interval mean " << pacer_vsync_stats_.mean() << " sd "
                 << pacer_vsync_stats_.stddev() << " min " << pacer_vsync_stats_.min << " max "
                 << pacer_vsync_stats_.max << " ms | woken by pose " << pacer_woken_by_pose_
                 << " deadline " << pacer_woken_by_deadline_ << " | presents "
                 << double(comp_presents - pacer_last_frames_) / secs << "/s published "
                 << double(published - pacer_last_published_) / secs << "/s overwritten "
                 << (overwritten - pacer_last_overwritten_);
            text << " | pose matched " << matched << " missed " << missed;
            if (pacer_debug_log_) {
                text << " | debug slew err=" << pacer_dbg_phase_err_ms_ << "ms step=" << phase_step_us
                     << "us rem=" << pacer_phase_slew_.remaining_us << "us acc=" << pacer_phase_slew_.accum_slew_us
                     << "us sat=" << (pacer_phase_slew_.saturated ? 1 : 0) << " seq=" << pacer_dbg_phase_seq_
                     << " wake_late=" << pacer_wake_late_us_stats_.mean() << "/"
                     << pacer_wake_late_us_stats_.max << "us latch=" << (pacer_latch_lead_us_ / 1000.0)
                     << "ms vsync_call_max=" << pacer_vsync_call_max_ms_ << "ms";
                vr::Compositor_FrameTiming ft_snap{};
                bool has_ft = false;
                {
                    std::lock_guard<std::mutex> ft_lock(ft_mutex_);
                    if (have_ft_) { ft_snap = last_ft_; has_ft = true; }
                }
                if (direct_mode_ != nullptr) {
#ifdef _WIN32
                    text << " | pose->sub=" << direct_mode_->pose_to_submit_ms()
                         << "ms pose_lag=" << direct_mode_->pose_lag_ms()
                         << "ms(" << direct_mode_->pose_lag_ids() << "ids)"
                         << " vsync->sub=" << direct_mode_->vsync_to_submit_ms()
                         << "ms sub->pres=" << direct_mode_->submit_to_present_ms() << "ms";
#endif
                }
                if (has_ft) {
                    text << " | ft pre=" << ft_snap.m_flPreSubmitGpuMs
                         << " post=" << ft_snap.m_flPostSubmitGpuMs
                         << " comp=" << ft_snap.m_flCompositorRenderGpuMs
                         << " tot=" << ft_snap.m_flTotalRenderGpuMs
                         << " idle=" << ft_snap.m_flCompositorIdleCpuMs
                         << " wg=" << ft_snap.m_flWaitGetPosesCalledMs
                         << " prdy=" << ft_snap.m_flNewPosesReadyMs
                         << " ready=" << ft_snap.m_flNewFrameReadyMs
                         << " cstart=" << ft_snap.m_flCompositorRenderStartMs
                         << " cint=" << ft_snap.m_flClientFrameIntervalMs
                         << " sub_ms=" << ft_snap.m_flSubmitFrameMs
                         << " pres=" << ft_snap.m_nNumFramePresents
                         << " mis=" << ft_snap.m_nNumMisPresented
                         << " drop=" << ft_snap.m_nNumDroppedFrames
                         << " flags=0x" << std::hex << ft_snap.m_nReprojectionFlags << std::dec;
                }
            }
            log(text.str());
        }
        pacer_vsync_stats_.reset();
        pacer_wake_late_us_stats_.reset();
        pacer_vsync_call_max_ms_ = 0.0;
        pacer_woken_by_pose_ = pacer_woken_by_deadline_ = 0;
        pacer_last_frames_ = comp_presents;
        pacer_last_published_ = published;
        pacer_last_overwritten_ = overwritten;
        pacer_last_report_ = now;
    }

    void pace_post_present() {
        std::lock_guard<std::mutex> pacer_lock(pacer_mutex_);
        if (!running_) return;
        const auto enter_now = std::chrono::steady_clock::now();
        if (!pacer_initialized_) {
            pacer_hz_ = hmd_ ? hmd_->effective_initial_hz() : float(config_.fps);
            pacer_interval_ = std::chrono::nanoseconds(int64_t(std::llround(1000000000.0 / double(pacer_hz_))));
            pacer_next_ = enter_now + pacer_interval_;
            pacer_last_report_ = enter_now;
            pacer_phase_slew_.enable_drift_comp = true;
            pacer_phase_slew_.reset();
            pacer_initialized_ = true;
        }
        if (enter_now >= pacer_next_) {
            const auto behind_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(enter_now - pacer_next_).count();
            const int64_t step_ns = pacer_interval_.count();
            if (step_ns > 0) {
                pacer_next_ += pacer_interval_ * ((behind_ns / step_ns) + 1);
            } else {
                pacer_next_ = enter_now;
            }
        }
        const auto latch_at = pacer_next_ - std::chrono::microseconds(int64_t(std::llround(pacer_latch_lead_us_)));
        if (!wait_until_deadline(pacer_next_, latch_at)) return;
        pacer_woken_by_deadline_++;

        bool reset_clock = false;
        step_pacer_feedback(pacer_next_, reset_clock);
        if (reset_clock) {
            pacer_next_ = std::chrono::steady_clock::now();
        }
        const auto fired = std::chrono::steady_clock::now();
        pose_.last_vsync_us.store(now_us(), std::memory_order_relaxed);
        if (pacer_last_vsync_.time_since_epoch().count() != 0) {
            pacer_vsync_stats_.add(std::chrono::duration<double, std::milli>(fired - pacer_last_vsync_).count());
        }
        pacer_last_vsync_ = fired;

        const double period_us = double(pacer_interval_.count()) / 1000.0;
        const double phase_step_us = pacer_phase_slew_.next_step_us(period_us);
        maybe_log_cadence(phase_step_us);
        pacer_next_ += pacer_interval_ + std::chrono::microseconds(int64_t(std::llround(phase_step_us)));
        if (pacer_next_ < std::chrono::steady_clock::now()) {
            pacer_next_ = std::chrono::steady_clock::now() + pacer_interval_;
        }
    }

    void vsync_loop() {
        pacer_hz_ = hmd_ ? hmd_->effective_initial_hz() : float(config_.fps);
        pacer_interval_ = std::chrono::nanoseconds(int64_t(std::llround(1000000000.0 / double(pacer_hz_))));
        pacer_next_ = std::chrono::steady_clock::now() + pacer_interval_;
        pacer_last_report_ = std::chrono::steady_clock::now();
        pacer_phase_slew_.enable_drift_comp = true;
        pacer_phase_slew_.reset();
        init_pacer_timer();
        while (running_) {
            const auto latch_at = pacer_next_ - std::chrono::microseconds(int64_t(std::llround(pacer_latch_lead_us_)));
            if (!wait_until_deadline(pacer_next_, latch_at)) break;
            pacer_woken_by_deadline_++;

            bool reset_clock = false;
            step_pacer_feedback(pacer_next_, reset_clock);
            if (reset_clock) {
                pacer_next_ = std::chrono::steady_clock::now();
            }
            if (hmd_ != nullptr && hmd_->object_id() != k_unTrackedDeviceIndexInvalid) {
                const auto before_vsync = std::chrono::steady_clock::now();
                pose_.last_vsync_us.store(now_us(), std::memory_order_relaxed);
                VRServerDriverHost()->VsyncEvent(0.0);
                const auto fired = std::chrono::steady_clock::now();
                const double call_ms = std::chrono::duration<double, std::milli>(fired - before_vsync).count();
                if (call_ms > pacer_vsync_call_max_ms_) pacer_vsync_call_max_ms_ = call_ms;
                if (pacer_last_vsync_.time_since_epoch().count() != 0) {
                    pacer_vsync_stats_.add(std::chrono::duration<double, std::milli>(fired - pacer_last_vsync_).count());
                }
                pacer_last_vsync_ = fired;
            }
            const double period_us = double(pacer_interval_.count()) / 1000.0;
            const double phase_step_us = pacer_phase_slew_.next_step_us(period_us);
            maybe_log_cadence(phase_step_us);
            pacer_next_ += pacer_interval_ + std::chrono::microseconds(int64_t(std::llround(phase_step_us)));
            if (pacer_next_ < std::chrono::steady_clock::now()) {
                pacer_next_ = std::chrono::steady_clock::now() + pacer_interval_;
            }
        }
        close_pacer_timer();
    }

    void publish_display() {
        if (hmd_ == nullptr || hmd_->object_id() == k_unTrackedDeviceIndexInvalid) return;
        HmdRect2_t eyes[2];
        HmdMatrix34_t eye_to_head[2];
        HmdQuaternion_t rel_rot[2] = {{1, 0, 0, 0}, {1, 0, 0, 0}};
        bool have_eyes = false;
        uint32_t target_w = 0, target_h = 0;
        {
            std::lock_guard<std::mutex> lock(pose_.mutex);
            if (!pose_.have_fov) return;
            hmd_->apply_eye_separation();
            have_eyes = pose_.have_eyes;
            for (int eye = 0; eye < 2; ++eye) {
                const float* fov = (eye == 1 && pose_.fov2[1] != 0.0f) ? pose_.fov2 : pose_.fov;
                eyes[eye].vTopLeft.v[0] = std::tan(fov[0]);
                eyes[eye].vBottomRight.v[0] = std::tan(fov[1]);
                eyes[eye].vTopLeft.v[1] = std::tan(fov[3]);
                eyes[eye].vBottomRight.v[1] = std::tan(fov[2]);
            }
            const HmdQuaternion_t head = pose_.orientation;
            const HmdQuaternion_t head_inv{head.w, -head.x, -head.y, -head.z};
            const HmdQuaternion_t eye_rot[2] = {pose_.eye_left_rot, pose_.eye_right_rot};
            const HmdQuaternion_t identity{1.0, 0.0, 0.0, 0.0};
            const float ipd = float(hmd_->effective_ipd());
            for (int eye = 0; eye < 2; ++eye) {
                rel_rot[eye] = have_eyes
                    ? normalize_quat(quat_mul(head_inv, eye_rot[eye]))
                    : HmdQuaternion_t{1, 0, 0, 0};
                const float* fov = (eye == 1 && pose_.fov2[1] != 0.0f) ? pose_.fov2 : pose_.fov;
                pose_.reproj[eye] = compute_eye_reproj(fov, rel_rot[eye], config_.parallel_projections);
                eyes[eye].vTopLeft.v[0] = pose_.reproj[eye].par_tan[0];
                eyes[eye].vBottomRight.v[0] = pose_.reproj[eye].par_tan[1];
                eyes[eye].vTopLeft.v[1] = pose_.reproj[eye].par_tan[3];
                eyes[eye].vBottomRight.v[1] = pose_.reproj[eye].par_tan[2];
                double off[3];
                if (have_eyes) {
                    const float* el = pose_.eye_left;
                    const float* er = pose_.eye_right;
                    const double sign = eye == 0 ? -0.5 : 0.5;
                    for (int i = 0; i < 3; ++i) off[i] = sign * (double(er[i]) - double(el[i]));
                } else {
                    off[0] = eye == 0 ? -ipd * 0.5 : ipd * 0.5;
                    off[1] = off[2] = 0.0;
                }
                double local[3];
                quat_rotate(head_inv, off, local);
                eye_to_head[eye] = build_eye_to_head(pose_.reproj[eye].active ? identity : rel_rot[eye], local);
            }
            const float span_x = eyes[0].vBottomRight.v[0] - eyes[0].vTopLeft.v[0];
            const float span_y = eyes[0].vBottomRight.v[1] - eyes[0].vTopLeft.v[1];
            const float aspect = span_y > 0.001f ? span_x / span_y : 1.0f;
            const pyrolinkvr::EyeTargetSize safe =
                pyrolinkvr::ComputeSafeEyeTarget(uint32_t(config_.height), double(aspect));
            target_w = safe.width;
            target_h = safe.height;
            if (target_w < 64) target_w = 64;
            if (target_h < 64) target_h = 64;

            std::ostringstream text;
            text << "display push: target " << target_w << "x" << target_h << " aspect " << aspect
                 << " ipd " << ipd
                 << " yaw(" << quat_yaw_deg(rel_rot[0]) << ", " << quat_yaw_deg(rel_rot[1]) << ") deg"
                 << " parallel_proj=" << (pose_.reproj[0].active ? 1 : 0);
            log(text.str());
        }
        VRServerDriverHost()->SetRecommendedRenderTargetSize(hmd_->object_id(), target_w, target_h);
        VRServerDriverHost()->SetDisplayProjectionRaw(hmd_->object_id(), eyes[0], eyes[1]);
        VRServerDriverHost()->SetDisplayEyeToHead(hmd_->object_id(), eye_to_head[0], eye_to_head[1]);
        {
            std::lock_guard<std::mutex> lock(pose_.mutex);
            hmd_->remember_optics(pose_.fov, pose_.fov2, pose_.fov2[1] != 0.0f,
                                  hmd_->measured_separation(), have_eyes ? rel_rot : nullptr);
        }
    }

    void pose_loop() {
        uint64_t id = 0;
        uint64_t prev_session_pose_id = 0;
        bool projection_published = false;
        bool sent_initial_pose = false;
        auto last_pose_rx = std::chrono::steady_clock::now();
        auto last_proximity_keepalive = last_pose_rx;
        while (running_) {
            const bool got = read_pose(&id);
            const auto now = std::chrono::steady_clock::now();
            if (got) {
                if ((latest_head_flags_ & pyrolinkvr::kPoseFlagDisconnected) != 0) {
                    pose_.hmd_connected.store(false, std::memory_order_release);
                    {
                        std::lock_guard<std::mutex> lock(pose_.mutex);
                        pose_.left.active = false;
                        pose_.right.active = false;
                    }
                    if (hmd_ != nullptr) hmd_->set_worn(false);
                    LighthouseFingerOverlay::Instance().SetExternalHapticsStrengthPercent(100);
                    push_poses_to_steamvr();
                    sent_initial_pose = true;
                    continue;
                }
                last_pose_rx = now;
                pose_.hmd_connected.store(true, std::memory_order_release);
                const bool restarted = (prev_session_pose_id != 0 && id < prev_session_pose_id) ||
                                       (id == 1 && prev_session_pose_id != 1);
                prev_session_pose_id = id;
                if (restarted || in_standby_.load(std::memory_order_acquire)) {
                    projection_published = false;
                    in_standby_.store(false, std::memory_order_release);
                    if (hmd_ != nullptr) {
                        hmd_->wake_from_standby();
                        hmd_->clear_battery();
                    }
                    last_proximity_keepalive = now;
                    for (int i = 0; i < 2; ++i) {
                        if (controllers_[i] != nullptr) controllers_[i]->clear_battery();
                    }
                    last_battery_id_ = 0;
                }
                if ((latest_status_flags_ & pyrolinkvr::kStatusFlagHapticsValid) != 0) {
                    LighthouseFingerOverlay::Instance().SetExternalHapticsStrengthPercent(latest_status_haptics_pct_);
                }
                if (latest_status_battery_id_ != 0 && latest_status_battery_id_ != last_battery_id_) {
                    last_battery_id_ = latest_status_battery_id_;
                    last_battery_time_ = std::chrono::steady_clock::now();
                    if (hmd_ != nullptr) {
                        if ((latest_status_flags_ & pyrolinkvr::kStatusFlagHmdValid) != 0) {
                            hmd_->set_battery(latest_status_hmd_pct_,
                                              (latest_status_flags_ & pyrolinkvr::kStatusFlagHmdCharging) != 0);
                        } else {
                            hmd_->clear_battery();
                        }
                    }
                    const uint32_t valid_bits[2] = {pyrolinkvr::kStatusFlagLeftValid, pyrolinkvr::kStatusFlagRightValid};
                    const uint32_t chg_bits[2] = {pyrolinkvr::kStatusFlagLeftCharging, pyrolinkvr::kStatusFlagRightCharging};
                    const uint8_t pcts[2] = {latest_status_left_pct_, latest_status_right_pct_};
                    for (int i = 0; i < 2; ++i) {
                        if (controllers_[i] == nullptr) continue;
                        if (latest_ctrl_active_[i] && (latest_status_flags_ & valid_bits[i]) != 0) {
                            controllers_[i]->set_battery(pcts[i], (latest_status_flags_ & chg_bits[i]) != 0);
                        } else {
                            controllers_[i]->clear_battery();
                        }
                    }
                }
                for (int i = 0; i < 2; ++i) {
                    if (controllers_[i] != nullptr && !latest_ctrl_active_[i]) {
                        controllers_[i]->clear_battery();
                    }
                }
                if (hmd_ != nullptr && (now - last_proximity_keepalive) >= std::chrono::seconds(5)) {
                    last_proximity_keepalive = now;
                    hmd_->set_worn(true);
                }
            }
            if (last_battery_id_ != 0) {
                const auto age = std::chrono::steady_clock::now() - last_battery_time_;
                if (age > std::chrono::seconds(45)) {
                    if (hmd_ != nullptr) hmd_->clear_battery();
                    for (int i = 0; i < 2; ++i) {
                        if (controllers_[i] != nullptr) controllers_[i]->clear_battery();
                    }
                    last_battery_id_ = 0;
                }
            }
            bool publish = false;
            if (got && !projection_published) {
                std::lock_guard<std::mutex> lock(pose_.mutex);
                publish = pose_.have_fov;
            }
            if (publish) {
                publish_display();
                projection_published = true;
            }
            if (pose_.hmd_connected.load(std::memory_order_relaxed) &&
                (now - last_pose_rx) > std::chrono::milliseconds(1500)) {
                pose_.hmd_connected.store(false, std::memory_order_release);
                {
                    std::lock_guard<std::mutex> lock(pose_.mutex);
                    pose_.left.active = false;
                    pose_.right.active = false;
                }
                if (hmd_ != nullptr) hmd_->set_worn(false);
                LighthouseFingerOverlay::Instance().SetExternalHapticsStrengthPercent(100);
                push_poses_to_steamvr();
                sent_initial_pose = true;
            }
            if (got || !sent_initial_pose) {
                push_poses_to_steamvr();
                sent_initial_pose = true;
            }
            if (pose_event_.is_open()) {
                pose_event_.wait_ms(2);
            } else {
                std::this_thread::sleep_for(std::chrono::milliseconds(1));
            }
        }
    }

    uint32_t latest_head_flags_ = 0;
    uint64_t last_seq_read_ = 0;
    Config config_;
#ifdef _WIN32
    ID3D11Device* device_ = nullptr;
    ID3D11DeviceContext* context_ = nullptr;
    ID3D11Texture2D* targets_[DirectMode::kTargets] = {};
    ID3D11RenderTargetView* views_[DirectMode::kTargets] = {};
    ID3D11Texture2D* staging_[DirectMode::kTargets] = {};
    Blitter blitter_;
#else
    VkBlitter blitter_;
#endif
    FramePublisher publisher_;
    PoseState pose_;
    Hmd* hmd_ = nullptr;
    DirectMode* direct_mode_ = nullptr;
    Controller* controllers_[2] = {nullptr, nullptr};
    HandTrackerDevice* hand_trackers_[2] = {nullptr, nullptr};
    int hand_mode_ = 0;
    bool lfo_own_containers_registered_ = false;
    SharedMemoryRegion lfo_hand_shm_;
    const pyrolinkvr::HandTrackingSharedMemory* lfo_hand_view_ = nullptr;
    uint64_t lfo_last_open_ms_ = 0;
    uint64_t lfo_cached_seq_ = 0;
    SharedMemoryRegion pose_mapping_;
    NamedWakeEvent pose_event_;
    uint8_t* pose_base_ = nullptr;
    uint64_t last_pose_read_ = 0;
    uint32_t haptic_seq_[2] = {0, 0};
    uint32_t latest_status_flags_ = 0;
    uint8_t latest_status_hmd_pct_ = 255;
    uint8_t latest_status_left_pct_ = 255;
    uint8_t latest_status_right_pct_ = 255;
    uint8_t latest_status_haptics_pct_ = 100;
    uint64_t latest_status_battery_id_ = 0;
    bool latest_ctrl_active_[2] = {false, false};
    uint64_t last_battery_id_ = 0;
    std::chrono::steady_clock::time_point last_battery_time_{};
    bool rate_changed_ = false;
    bool logged_frame_timings_ = false;
    std::mutex ft_mutex_;
    vr::Compositor_FrameTiming last_ft_{};
    bool have_ft_ = false;
    std::mutex push_poses_mutex_;
    std::atomic<bool> running_{false};
    std::atomic<bool> in_standby_{false};
    std::mutex pacer_mutex_;
#ifdef _WIN32
    HANDLE pacer_timer_ = nullptr;
#endif
    bool pacer_initialized_ = false;
    float pacer_hz_ = 80.0f;
    std::chrono::nanoseconds pacer_interval_{};
    std::chrono::steady_clock::time_point pacer_next_{};
    std::chrono::steady_clock::time_point pacer_last_vsync_{};
    std::chrono::steady_clock::time_point pacer_last_report_{};
    IntervalStats pacer_vsync_stats_;
    IntervalStats pacer_wake_late_us_stats_;
    double pacer_vsync_call_max_ms_ = 0.0;
    double pacer_latch_lead_us_ = 650.0;
    uint64_t pacer_woken_by_pose_ = 0;
    uint64_t pacer_woken_by_deadline_ = 0;
    uint64_t pacer_last_frames_ = 0;
    uint64_t pacer_last_published_ = 0;
    uint64_t pacer_last_overwritten_ = 0;
    VsyncPhaseSlew pacer_phase_slew_;
    bool pacer_debug_log_ = false;
    float pacer_dbg_phase_err_ms_ = 0.0f;
    uint32_t pacer_dbg_phase_seq_ = 0;
    std::thread pose_thread_;
    std::thread vsync_thread_;
};

Provider g_provider;

} // namespace

#ifdef _WIN32
#define PYROLINKVR_EXPORT extern "C" __declspec(dllexport)
#else
#define PYROLINKVR_EXPORT extern "C" __attribute__((visibility("default")))
#endif

PYROLINKVR_EXPORT void* HmdDriverFactory(const char* interface_name, int* return_code) {
    if (std::strcmp(interface_name, IServerTrackedDeviceProvider_Version) == 0) return &g_provider;
    if (return_code != nullptr) *return_code = VRInitError_Init_InterfaceNotFound;
    return nullptr;
}
