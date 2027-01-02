#pragma once

#ifdef _WIN32
#include "direct_mode.h"
#else
#include "direct_mode_vk.h"
#endif
#include "pose_state.h"
#include "vr_config.h"
#include "vr_log.h"
#include "vr_math.h"

#include <cmath>
#include <cstring>
#include <fstream>
#include <sstream>
#include <string>

namespace pyrolinkvr {

struct EyeTargetSize {
    uint32_t width;
    uint32_t height;
};

// True safe base per-eye width cap so vrcompositor's 1.5x swapchain (5440 * 1.5 = 8160 px)
// stays safely below D3D11's hard 8192 px/eye (16384 stereo) ceiling, allowing up to ~34 MP/eye
// at SteamVR 150% without global wide-FOV area shrinking.
constexpr uint32_t kMaxBaseEyeWidth = 5440;

inline uint32_t AlignEven(uint32_t v) {
    return (v + 1u) & ~1u;
}

// Computes per-eye render target from a configured vertical height and FOV tangent aspect
// (w = H * aspect, h = H), then enforces the kMaxBaseEyeWidth D3D11 guardrail proportionally.
inline EyeTargetSize ComputeSafeEyeTarget(
    uint32_t configured_height,
    double aspect,
    uint32_t max_eye_width = kMaxBaseEyeWidth) {
    if (configured_height < 256) configured_height = 256;
    if (!std::isfinite(aspect) || aspect < 0.5) aspect = 1.0;
    if (aspect > 2.5) aspect = 2.5;

    double target_h = static_cast<double>(configured_height);
    double target_w = target_h * aspect;

    if (target_w > static_cast<double>(max_eye_width)) {
        const double scale = static_cast<double>(max_eye_width) / target_w;
        target_w = static_cast<double>(max_eye_width);
        target_h *= scale;
    }

    return {
        AlignEven(static_cast<uint32_t>(std::lround(target_w))),
        AlignEven(static_cast<uint32_t>(std::lround(target_h)))
    };
}

} // namespace pyrolinkvr

namespace pyrolinkvr::bridge {

inline std::string default_chaperone_json(uint64_t universe_id = kUniverseId) {
    return R"({"jsonid":"chaperone_info","version":5,"time":"2026-11-13T00:00:00.000Z","universes":[{)"
           R"("collision_bounds":[[[1,0,1],[1,2,1],[-1,2,1],[-1,0,1]],[[-1,0,1],[-1,2,1],[-1,2,-1],[-1,0,-1]],)"
           R"([[-1,0,-1],[-1,2,-1],[1,2,-1],[1,0,-1]],[[1,0,-1],[1,2,-1],[1,2,1],[1,0,1]]],)"
           R"("play_area":[2,2],"seated":{"translation":[0,0,0],"yaw":0},"standing":{"translation":[0,0,0],"yaw":0},)"
           R"("setup_standing2":{"translation":[0,0,0],"yaw":0},"universeID":)" +
           std::to_string(universe_id) + "}]}";
}

class Hmd final : public vr::ITrackedDeviceServerDriver, public vr::IVRDisplayComponent {
public:
    Hmd(const Config& config, PoseState* pose, const DeviceSpecs& specs)
        : config_(config), pose_(pose), specs_(specs) {
        load_cached_optics();
    }

    static std::string cache_path() {
        return appdata_pyro_path("optics.cache");
    }

    void load_cached_optics() {
        std::ifstream file(cache_path());
        if (!file) return;
        for (int i = 0; i < 4; ++i) {
            if (!(file >> cached_fov_[i])) return;
            if (!(file >> cached_fov2_[i])) return;
        }
        int flag = 0;
        if (!(file >> flag)) return;
        cached_fov2_valid_ = flag != 0;
        if (!(file >> cached_ipd_)) cached_ipd_ = 0.0;
        if (!(file >> cached_refresh_hz_)) cached_refresh_hz_ = 0.0f;
        vr::HmdQuaternion_t rl{}, rr{};
        if ((file >> rl.w >> rl.x >> rl.y >> rl.z >> rr.w >> rr.x >> rr.y >> rr.z)) {
            const double ln = rl.w * rl.w + rl.x * rl.x + rl.y * rl.y + rl.z * rl.z;
            const double rn = rr.w * rr.w + rr.x * rr.x + rr.y * rr.y + rr.z * rr.z;
            if (ln > 0.25 && rn > 0.25) {
                cached_eye_rel_rot_[0] = normalize_quat(rl);
                cached_eye_rel_rot_[1] = normalize_quat(rr);
                cached_eye_rot_valid_ = true;
            }
        }
        cached_fov_valid_ = std::fabs(cached_fov_[1]) > 0.01f;
        if (cached_fov_valid_) {
            const float* fov1 = cached_fov2_valid_ ? cached_fov2_ : cached_fov_;
            const vr::HmdQuaternion_t id{1.0, 0.0, 0.0, 0.0};
            std::lock_guard<std::mutex> lock(pose_->mutex);
            pose_->reproj[0] = compute_eye_reproj(cached_fov_, cached_eye_rot_valid_ ? cached_eye_rel_rot_[0] : id, config_.parallel_projections);
            pose_->reproj[1] = compute_eye_reproj(fov1, cached_eye_rot_valid_ ? cached_eye_rel_rot_[1] : id, config_.parallel_projections);
            const float span_x = pose_->reproj[0].par_tan[1] - pose_->reproj[0].par_tan[0];
            const float span_y = pose_->reproj[0].par_tan[2] - pose_->reproj[0].par_tan[3];
            if (span_y > 0.001f) cached_aspect_ = span_x / span_y;
        }
        if (cached_fov_valid_ && cached_aspect_ > 0.0f) {
            std::ostringstream text;
            text << "cached optics loaded: aspect " << cached_aspect_
                 << " yaw(" << quat_yaw_deg(cached_eye_rel_rot_[0]) << ", "
                 << quat_yaw_deg(cached_eye_rel_rot_[1]) << ") deg"
                 << " parallel_proj=" << (pose_->reproj[0].active ? 1 : 0)
                 << " (recorded in a previous session with this headset)";
            log(text.str());
        } else {
            cached_fov_valid_ = false;
        }
        std::ifstream req(appdata_pyro_path("client_request.txt"));
        int req_h = 0, req_hz = 0;
        if (req >> req_h >> req_hz) {
            if (req_h >= 480 && req_h <= 6144) {
                config_.height = req_h;
                config_.width = req_h * 2;
            }
            if (req_hz >= 24 && req_hz <= 240) {
                cached_refresh_hz_ = float(req_hz);
            }
        }
    }

    bool write_optics_cache() const {
        std::ofstream file(cache_path(), std::ios::trunc);
        if (!file) return false;
        for (int i = 0; i < 4; ++i) file << cached_fov_[i] << " " << cached_fov2_[i] << " ";
        file << (cached_fov2_valid_ ? 1 : 0) << " " << cached_ipd_ << " " << cached_refresh_hz_
             << " " << cached_eye_rel_rot_[0].w << " " << cached_eye_rel_rot_[0].x
             << " " << cached_eye_rel_rot_[0].y << " " << cached_eye_rel_rot_[0].z
             << " " << cached_eye_rel_rot_[1].w << " " << cached_eye_rel_rot_[1].x
             << " " << cached_eye_rel_rot_[1].y << " " << cached_eye_rel_rot_[1].z << "\n";
        return true;
    }

    void remember_optics(const float fov[4], const float fov2[4], bool fov2_valid,
                         double measured_ipd = 0.0, const vr::HmdQuaternion_t* eye_rel_rot = nullptr) {
        bool changed = !cached_fov_valid_;
        if (measured_ipd > 0.005 && std::fabs(measured_ipd - cached_ipd_) > 1e-5) changed = true;
        if (measured_ipd > 0.005) cached_ipd_ = measured_ipd;
        for (int i = 0; i < 4; ++i) {
            if (std::fabs(fov[i] - cached_fov_[i]) > 1e-4f) changed = true;
            cached_fov_[i] = fov[i];
            cached_fov2_[i] = fov2[i];
        }
        if (fov2_valid != cached_fov2_valid_) changed = true;
        cached_fov2_valid_ = fov2_valid;
        cached_fov_valid_ = std::fabs(fov[1]) > 0.01f;
        if (eye_rel_rot != nullptr) {
            for (int e = 0; e < 2; ++e) {
                const vr::HmdQuaternion_t n = normalize_quat(eye_rel_rot[e]);
                if (!cached_eye_rot_valid_ ||
                    std::fabs(n.w - cached_eye_rel_rot_[e].w) > 1e-4 ||
                    std::fabs(n.x - cached_eye_rel_rot_[e].x) > 1e-4 ||
                    std::fabs(n.y - cached_eye_rel_rot_[e].y) > 1e-4 ||
                    std::fabs(n.z - cached_eye_rel_rot_[e].z) > 1e-4) {
                    changed = true;
                }
                cached_eye_rel_rot_[e] = n;
            }
            cached_eye_rot_valid_ = true;
        }
        const float span_x = std::tan(cached_fov_[1]) - std::tan(cached_fov_[0]);
        const float span_y = std::tan(cached_fov_[2]) - std::tan(cached_fov_[3]);
        if (span_y > 0.001f) cached_aspect_ = span_x / span_y;
        if (!changed) return;

        if (!write_optics_cache()) {
            log("could not write the optics cache; the next startup will use the fallback");
            return;
        }
        std::ostringstream text;
        text << "optics cached for next startup: aspect " << cached_aspect_
             << " ipd " << cached_ipd_
             << " yaw(" << quat_yaw_deg(cached_eye_rel_rot_[0]) << ", "
             << quat_yaw_deg(cached_eye_rel_rot_[1]) << ") deg";
        log(text.str());
    }

    vr::EVRInitError Activate(uint32_t object_id) override {
        object_id_ = object_id;
        const vr::PropertyContainerHandle_t container = vr::VRProperties()->TrackedDeviceToPropertyContainer(object_id);
        vr::VRProperties()->SetStringProperty(container, vr::Prop_ModelNumber_String, specs_.hmd_model_number.c_str());
        vr::VRProperties()->SetStringProperty(container, vr::Prop_SerialNumber_String, "PLVR-0001");
        vr::VRProperties()->SetStringProperty(container, vr::Prop_TrackingSystemName_String, specs_.tracking_system.c_str());
        vr::VRProperties()->SetStringProperty(container, vr::Prop_ManufacturerName_String, specs_.hmd_manufacturer.c_str());
        vr::VRProperties()->SetStringProperty(container, vr::Prop_RenderModelName_String, "generic_hmd");
        vr::VRProperties()->SetFloatProperty(container, vr::Prop_UserIpdMeters_Float,
                                             float(cached_ipd_ > 0.005 ? cached_ipd_ : config_.ipd));
        vr::VRProperties()->SetFloatProperty(container, vr::Prop_DisplayFrequency_Float, effective_initial_hz());
        vr::VRProperties()->SetFloatProperty(container, vr::Prop_SecondsFromVsyncToPhotons_Float, 0.0f);
        vr::VRProperties()->SetFloatProperty(container, vr::Prop_UserHeadToEyeDepthMeters_Float, 0.0f);
        const uint64_t universe_id = ComputeHeadsetUniverseId(specs_.hmd_model_number);
        vr::VRProperties()->SetUint64Property(container, vr::Prop_CurrentUniverseId_Uint64, universe_id);
        if (graphics_adapter_luid_ != 0) {
            vr::VRProperties()->SetUint64Property(container, vr::Prop_GraphicsAdapterLuid_Uint64, graphics_adapter_luid_);
        }
        vr::VRProperties()->SetStringProperty(container, vr::Prop_DriverProvidedChaperoneJson_String,
                                          default_chaperone_json(universe_id).c_str());
        vr::VRProperties()->SetBoolProperty(container, vr::Prop_DriverProvidedChaperoneVisibility_Bool, false);
        vr::VRProperties()->SetBoolProperty(container, vr::Prop_IsOnDesktop_Bool, false);
        vr::VRProperties()->SetBoolProperty(container, vr::Prop_DisplayDebugMode_Bool, false);
        vr::VRProperties()->SetBoolProperty(container, vr::Prop_HasDriverDirectModeComponent_Bool, true);
#ifdef _WIN32
        // Let SteamVR drive RunningStart timing directly and pace frames inside DirectMode::PostPresent().
        vr::VRProperties()->SetBoolProperty(container, vr::Prop_DriverDirectModeSendsVsyncEvents_Bool, false);
#else
        vr::VRProperties()->SetBoolProperty(container, vr::Prop_DriverDirectModeSendsVsyncEvents_Bool, true);
#endif
        vr::VRProperties()->SetBoolProperty(container, vr::Prop_ContainsProximitySensor_Bool, true);
        // Prevent SteamVR from putting device 0 into standby when the user holds their head
        // still (e.g. inspecting image quality); rely strictly on headset connection/proximity.
        vr::VRProperties()->SetBoolProperty(container, vr::Prop_IgnoreMotionForStandby_Bool, true);
        vr::VRProperties()->SetBoolProperty(container, vr::Prop_DeviceProvidesBatteryStatus_Bool, false);
        if (!specs_.hmd_icons.empty()) {
            apply_icon_set_properties(container, specs_.hmd_icons, /*is_controller=*/false, /*is_right=*/false);
            log("HMD icons applied (" + std::to_string(specs_.hmd_icons.count()) + " states, ready='" +
                specs_.hmd_icons.ready + "')");
        }
        vr::VRDriverInput()->CreateBooleanComponent(container, "/proximity", &proximity_);
        set_worn(true);
        push_cached_eye_to_head();
        log("HMD activated (" + specs_.hmd_model_number + " / " + specs_.hmd_manufacturer + ")");
        return vr::VRInitError_None;
    }

    void push_cached_eye_to_head() {
        if (object_id_ == vr::k_unTrackedDeviceIndexInvalid || !cached_eye_rot_valid_) return;
        const double half_ipd = 0.5 * effective_ipd();
        const double off_l[3] = {-half_ipd, 0.0, 0.0};
        const double off_r[3] = {+half_ipd, 0.0, 0.0};
        const vr::HmdQuaternion_t id{1.0, 0.0, 0.0, 0.0};
        const vr::HmdMatrix34_t eth_l = build_eye_to_head(config_.parallel_projections ? id : cached_eye_rel_rot_[0], off_l);
        const vr::HmdMatrix34_t eth_r = build_eye_to_head(config_.parallel_projections ? id : cached_eye_rel_rot_[1], off_r);
        vr::VRServerDriverHost()->SetDisplayEyeToHead(object_id_, eth_l, eth_r);
        std::ostringstream eth_log;
        eth_log << "EyeToHead initialised from cache: ipd=" << (2.0 * half_ipd)
                << " yaw=(" << (config_.parallel_projections ? 0.0 : quat_yaw_deg(cached_eye_rel_rot_[0])) << ", "
                << (config_.parallel_projections ? 0.0 : quat_yaw_deg(cached_eye_rel_rot_[1])) << ") deg"
                << (config_.parallel_projections ? " [parallel_proj]" : "");
        log(eth_log.str());
    }

    void Deactivate() override { object_id_ = vr::k_unTrackedDeviceIndexInvalid; }
    void EnterStandby() override {
        if (in_standby_ != nullptr) {
            in_standby_->store(true, std::memory_order_release);
        }
        log("HMD EnterStandby called by SteamVR");
        if (is_standby_blocked()) {
            // Headset is actively connected and streaming poses: immediately re-assert
            // proximity worn so vrcompositor does not pause frame publishing.
            wake_from_standby();
            if (in_standby_ != nullptr) {
                in_standby_->store(false, std::memory_order_release);
            }
            log("HMD auto-woke from standby while headset connected");
        }
    }
    void DebugRequest(const char*, char* response, uint32_t size) override {
        if (size > 0) response[0] = 0;
    }
    void* GetComponent(const char* name) override {
        if (std::strcmp(name, vr::IVRDisplayComponent_Version) == 0) return static_cast<vr::IVRDisplayComponent*>(this);
        if (std::strcmp(name, vr::IVRDriverDirectModeComponent_Version) == 0) return direct_mode_;
        return nullptr;
    }

    vr::DriverPose_t GetPose() override {
        vr::DriverPose_t pose = {};
        pose.qWorldFromDriverRotation.w = 1;
        pose.qDriverFromHeadRotation.w = 1;
        if (!pose_->hmd_connected.load(std::memory_order_acquire)) {
            pose.deviceIsConnected = false;
            pose.poseIsValid = false;
            pose.result = vr::TrackingResult_Uninitialized;
            pose.qRotation.w = 1;
            return pose;
        }
        pose.poseIsValid = true;
        pose.result = vr::TrackingResult_Running_OK;
        pose.deviceIsConnected = true;
        {
            std::lock_guard<std::mutex> lock(pose_->mutex);
            pose.qRotation = pose_->orientation;
            for (int i = 0; i < 3; ++i) {
                pose.vecPosition[i] = pose_->position[i];
                pose.vecVelocity[i] = 0.0;
                pose.vecAngularVelocity[i] = 0.0;
            }
        }
        return pose;
    }

    void GetWindowBounds(int32_t* x, int32_t* y, uint32_t* width, uint32_t* height) override {
        *x = 0; *y = 0;
        *width = uint32_t(config_.width);
        *height = uint32_t(config_.height);
    }
    bool IsDisplayOnDesktop() override { return false; }
    bool IsDisplayRealDisplay() override { return false; }

    float fallback_aspect() const {
        if (config_.eye_aspect > 0.0f) return config_.eye_aspect;
        if (config_.height > 0 && config_.width > 0)
            return float(config_.width) * 0.5f / float(config_.height);
        return 1.0f;
    }

    void per_eye_target(uint32_t* width, uint32_t* height) const {
        float aspect = fallback_aspect();
        {
            std::lock_guard<std::mutex> lock(pose_->mutex);
            if (pose_->reproj[0].active) {
                const float span_x = pose_->reproj[0].par_tan[1] - pose_->reproj[0].par_tan[0];
                const float span_y = pose_->reproj[0].par_tan[2] - pose_->reproj[0].par_tan[3];
                if (span_y > 0.001f) aspect = span_x / span_y;
            } else if (pose_->have_fov) {
                const float span_x = std::tan(pose_->fov[1]) - std::tan(pose_->fov[0]);
                const float span_y = std::tan(pose_->fov[2]) - std::tan(pose_->fov[3]);
                if (span_y > 0.001f) aspect = span_x / span_y;
            } else if (cached_aspect_ > 0.0f) {
                aspect = cached_aspect_;
            }
        }
        const pyrolinkvr::EyeTargetSize safe =
            pyrolinkvr::ComputeSafeEyeTarget(uint32_t(config_.height), double(aspect));
        uint32_t w = safe.width;
        uint32_t h = safe.height;
        if (w < 64) w = 64;
        if (h < 64) h = 64;
        const float scale = config_.render_scale > 0.1f ? config_.render_scale : 1.0f;
        if (scale < 0.999f || scale > 1.001f) {
            w = uint32_t(float(w) * scale) & ~1u;
            if (w < 64) w = 64;
            *height = uint32_t(float(h) * scale) & ~1u;
            if (*height < 64) *height = 64;
            *width = w;
            return;
        }
        *width = w;
        *height = h;
    }

    void GetRecommendedRenderTargetSize(uint32_t* width, uint32_t* height) override {
        per_eye_target(width, height);
        if (!logged_target_size_) {
            logged_target_size_ = true;
            std::ostringstream text;
            text << "render target per eye " << *width << "x" << *height
                 << (pose_->have_fov ? " (live optics)"
                                     : (cached_aspect_ > 0.0f ? " (cached optics)"
                                                              : " (FALLBACK - no cache yet)"));
            log(text.str());
        }
    }

    void GetEyeOutputViewport(vr::EVREye eye, uint32_t* x, uint32_t* y, uint32_t* width,
                              uint32_t* height) override {
        uint32_t w = 0, h = 0;
        per_eye_target(&w, &h);
        *x = eye == vr::Eye_Left ? 0 : w;
        *y = 0;
        *width = w;
        *height = h;
    }

    void set_fov_padding_pct(float pct) {
        pct = std::clamp(pct, 0.0f, 15.0f);
        fov_padding_scale_.store(1.0f + (pct * 0.01f), std::memory_order_relaxed);
    }

    void GetProjectionRaw(vr::EVREye eye, float* left, float* right, float* top, float* bottom) override {
        float l = 0.0f, r = 0.0f, t = 0.0f, b = 0.0f;
        {
            std::lock_guard<std::mutex> lock(pose_->mutex);
            const int e = eye == vr::Eye_Right ? 1 : 0;
            if (pose_->reproj[e].active) {
                l = pose_->reproj[e].par_tan[0];
                r = pose_->reproj[e].par_tan[1];
                t = pose_->reproj[e].par_tan[3];
                b = pose_->reproj[e].par_tan[2];
            } else if (pose_->have_fov) {
                const float* fov = (eye == vr::Eye_Right && pose_->fov2[1] != 0.0f) ? pose_->fov2 : pose_->fov;
                l = std::tan(fov[0]);
                r = std::tan(fov[1]);
                t = std::tan(fov[3]);
                b = std::tan(fov[2]);
            } else if (cached_fov_valid_) {
                const float* fov = (eye == vr::Eye_Right && cached_fov2_valid_) ? cached_fov2_ : cached_fov_;
                l = std::tan(fov[0]);
                r = std::tan(fov[1]);
                t = std::tan(fov[3]);
                b = std::tan(fov[2]);
            } else {
                l = -config_.fov_tan * fallback_aspect();
                r = config_.fov_tan * fallback_aspect();
                t = -config_.fov_tan;
                b = config_.fov_tan;
            }
        }
        const float pad = fov_padding_scale_.load(std::memory_order_relaxed);
        *left = l * pad;
        *right = r * pad;
        *top = t * pad;
        *bottom = b * pad;
    }

    vr::DistortionCoordinates_t ComputeDistortion(vr::EVREye, float u, float v) override {
        vr::DistortionCoordinates_t coordinates = {};
        coordinates.rfRed[0] = coordinates.rfGreen[0] = coordinates.rfBlue[0] = u;
        coordinates.rfRed[1] = coordinates.rfGreen[1] = coordinates.rfBlue[1] = v;
        return coordinates;
    }

    bool ComputeInverseDistortion(vr::HmdVector2_t* result, vr::EVREye, uint32_t, float u, float v) override {
        if (result == nullptr) return false;
        result->v[0] = u;
        result->v[1] = v;
        return true;
    }

    void set_worn(bool worn) {
        if (proximity_ != vr::k_ulInvalidInputComponentHandle) {
            vr::VRDriverInput()->UpdateBooleanComponent(proximity_, worn, 0.0);
        }
    }

    void wake_from_standby() {
        set_worn(false);
        set_worn(true);
    }

    void set_standby_flag(std::atomic<bool>* flag) { in_standby_ = flag; }
    bool is_standby_blocked() const {
        return pose_ != nullptr && pose_->hmd_connected.load(std::memory_order_acquire);
    }

    void set_direct_mode(DirectMode* direct_mode) { direct_mode_ = direct_mode; }
    void set_graphics_adapter_luid(uint64_t luid) { graphics_adapter_luid_ = luid; }
    uint32_t object_id() const { return object_id_; }

    double effective_ipd() const {
        if (applied_ipd_ > 0.005) return applied_ipd_;
        if (cached_ipd_ > 0.005) return cached_ipd_;
        return config_.ipd;
    }

    void set_battery(uint8_t percent, bool charging) {
        if (object_id_ == vr::k_unTrackedDeviceIndexInvalid) return;
        if (percent > 100) {
            clear_battery();
            return;
        }
        const bool first_valid = !battery_enabled_;
        const bool pct_changed = first_valid || (percent != last_battery_pct_);
        const bool chg_changed = first_valid || (charging != last_battery_charging_);
        if (!pct_changed && !chg_changed) return;

        const vr::PropertyContainerHandle_t c = vr::VRProperties()->TrackedDeviceToPropertyContainer(object_id_);
        auto fire = [&](vr::ETrackedDeviceProperty prop) {
            vr::VREvent_Data_t data{};
            data.property.container = c;
            data.property.prop = prop;
            vr::VRServerDriverHost()->VendorSpecificEvent(object_id_, vr::VREvent_PropertyChanged, data, 0.0);
        };
        if (first_valid) {
            vr::VRProperties()->SetBoolProperty(c, vr::Prop_DeviceProvidesBatteryStatus_Bool, true);
            battery_enabled_ = true;
            fire(vr::Prop_DeviceProvidesBatteryStatus_Bool);
        }
        if (pct_changed) {
            vr::VRProperties()->SetFloatProperty(c, vr::Prop_DeviceBatteryPercentage_Float, float(percent) / 100.0f);
            last_battery_pct_ = percent;
            fire(vr::Prop_DeviceBatteryPercentage_Float);
        }
        if (chg_changed) {
            vr::VRProperties()->SetBoolProperty(c, vr::Prop_DeviceIsCharging_Bool, charging);
            last_battery_charging_ = charging;
            fire(vr::Prop_DeviceIsCharging_Bool);
        }
        if (first_valid) {
            log("HMD battery status active (" + std::to_string(percent) + "%" +
                (charging ? ", charging" : "") + ")");
        }
    }

    void clear_battery() {
        if (object_id_ == vr::k_unTrackedDeviceIndexInvalid || !battery_enabled_) return;
        const vr::PropertyContainerHandle_t c = vr::VRProperties()->TrackedDeviceToPropertyContainer(object_id_);
        vr::VRProperties()->EraseProperty(c, vr::Prop_DeviceBatteryPercentage_Float);
        vr::VRProperties()->SetBoolProperty(c, vr::Prop_DeviceProvidesBatteryStatus_Bool, false);
        vr::VREvent_Data_t data{};
        data.property.container = c;
        data.property.prop = vr::Prop_DeviceProvidesBatteryStatus_Bool;
        vr::VRServerDriverHost()->VendorSpecificEvent(object_id_, vr::VREvent_PropertyChanged, data, 0.0);
        battery_enabled_ = false;
        last_battery_pct_ = 255;
        last_battery_charging_ = false;
    }

    void set_refresh_rate(float hz) {
        if (object_id_ == vr::k_unTrackedDeviceIndexInvalid || hz < 20.0f) return;
        const vr::PropertyContainerHandle_t c = vr::VRProperties()->TrackedDeviceToPropertyContainer(object_id_);
        vr::VRProperties()->SetFloatProperty(c, vr::Prop_DisplayFrequency_Float, hz);
        vr::VREvent_Data_t data{};
        data.property.container = c;
        data.property.prop = vr::Prop_DisplayFrequency_Float;
        vr::VRServerDriverHost()->VendorSpecificEvent(object_id_, vr::VREvent_PropertyChanged, data, 0.0);
        if (std::fabs(hz - cached_refresh_hz_) > 0.5f) {
            cached_refresh_hz_ = hz;
            write_optics_cache();
        }
    }

    float effective_initial_hz() const {
        return (cached_refresh_hz_ > 20.0f) ? cached_refresh_hz_ : float(config_.fps);
    }

    double measured_separation() const {
        const PoseState& pose = *pose_;
        if (!pose.have_eyes) return 0.0;
        const double dx = double(pose.eye_right[0]) - double(pose.eye_left[0]);
        const double dy = double(pose.eye_right[1]) - double(pose.eye_left[1]);
        const double dz = double(pose.eye_right[2]) - double(pose.eye_left[2]);
        const double separation = std::sqrt(dx * dx + dy * dy + dz * dz);
        if (separation < 0.005 || separation > 0.2) return 0.0;
        return separation;
    }

    void apply_eye_separation() {
        const double separation = measured_separation();
        if (separation == 0.0) return;
        if (std::fabs(separation - applied_ipd_) < 1e-5) return;
        applied_ipd_ = separation;
        const vr::PropertyContainerHandle_t c = vr::VRProperties()->TrackedDeviceToPropertyContainer(object_id_);
        vr::VRProperties()->SetFloatProperty(c, vr::Prop_UserIpdMeters_Float, float(separation));
        std::ostringstream text;
        text << "eye separation " << separation << " m from the headset's own view offsets"
             << " (this session started at "
             << (cached_ipd_ > 0.005 ? cached_ipd_ : config_.ipd) << " m)";
        log(text.str());
    }

private:
    Config config_;
    PoseState* pose_;
    DeviceSpecs specs_;
    DirectMode* direct_mode_ = nullptr;
    uint64_t graphics_adapter_luid_ = 0;
    uint32_t object_id_ = vr::k_unTrackedDeviceIndexInvalid;
    vr::VRInputComponentHandle_t proximity_ = vr::k_ulInvalidInputComponentHandle;
    std::atomic<bool>* in_standby_ = nullptr;
    bool logged_target_size_ = false;
    double applied_ipd_ = 0.0;

    float cached_fov_[4] = {};
    float cached_fov2_[4] = {};
    float cached_aspect_ = 0.0f;
    bool cached_fov_valid_ = false;
    bool cached_fov2_valid_ = false;
    double cached_ipd_ = 0.0;
    std::atomic<float> fov_padding_scale_{1.0f};
    float cached_refresh_hz_ = 0.0f;
    vr::HmdQuaternion_t cached_eye_rel_rot_[2] = {{1, 0, 0, 0}, {1, 0, 0, 0}};
    bool cached_eye_rot_valid_ = false;
    bool battery_enabled_ = false;
    uint8_t last_battery_pct_ = 255;
    bool last_battery_charging_ = false;
};

} // namespace pyrolinkvr::bridge
