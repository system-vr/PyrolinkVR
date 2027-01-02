#define NOMINMAX
#include "client_status.h"
#include "device_traits.h"
#include "linux_settings.h"
#include "log.h"
#include "phase_math.h"
#include "tracking/tracking_uplink.h"
#include "wifi_telemetry.h"
#include "transport.h"
#include "hud/hud_controller.h"
#include "xr_perf_policy.h"
#include "decode/decode_timing.h"
#include "decode/mediacodec_tuning.h"
#include "speedtest/speed_test_scoring.h"
#include "xr_refresh_policy.h"
#include "platform_linux.h"
#include "openvr_hand_skeleton_ref.h"
#include "lighthouse_finger_overlay.h"
#include "hmd_device.h"
#include "../../codec/hwcodec/amf_policy.h"
#include "../../codec/hwcodec/foveation_warp_math.h"
#include "../../codec/hwcodec/hwcodec_policy.h"
#include <sodium.h>
#include "vr_config.h"
#include "vr_math.h"

#include <cassert>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <iostream>
#include <limits>
#include <string>
#include <thread>
#include <vector>

#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#pragma comment(lib, "ws2_32.lib")
#else
#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <unistd.h>
#endif

using namespace pyrolinkvr;
using namespace pyrolinkvr::bridge;

namespace {

int g_passed = 0;

#define CHECK(cond)                                                                                \
    do {                                                                                           \
        if (!(cond)) {                                                                             \
            std::cerr << "FAIL [" << __FILE__ << ":" << __LINE__ << "]: " << #cond << "\n";        \
            std::exit(1);                                                                          \
        }                                                                                          \
    } while (0)

#define CHECK_NEAR(a, b, eps) CHECK(std::fabs(double(a) - double(b)) <= double(eps))

void test_device_traits() {
    auto quest3 = DetectDeviceTraits("Oculus", "Quest 3", "eureka", "", "Oculus OpenXR", "Meta Quest 3");
    CHECK(quest3.controller_family == "Quest3");
    CHECK(!quest3.is_yvr_runtime);
    CHECK(quest3.allow_fdm_foveation);
    CHECK(!quest3.bind_simple_controller);
    CHECK(quest3.swapchain_floor_w == 2560 && quest3.swapchain_floor_h == 2688);
    CHECK(!quest3.interaction_profiles.empty() &&
          quest3.interaction_profiles[0] == "/interaction_profiles/oculus/touch_controller");

    auto pfd = DetectDeviceTraits("Play For Dream", "PFDM MR", "pfdm", "", "YVR XR Runtime", "YVR System");
    CHECK(pfd.controller_family == "PlayForDreamMR");
    CHECK(pfd.is_yvr_runtime);
    CHECK(!pfd.allow_fdm_foveation);
    CHECK(pfd.swapchain_floor_w == 3840 && pfd.swapchain_floor_h == 3552);
    CHECK(pfd.interaction_profiles[0] == "/interaction_profiles/yvr/touch_controller");

    auto pico4 = DetectDeviceTraits("Pico", "PICO 4", "pico4", "PICO 4 Ultra", "PicoXR", "PICO");
    CHECK(pico4.controller_family == "Pico4Ultra");
    CHECK(pico4.prefer_stage_space);
    CHECK(pico4.interaction_profiles[0] == "/interaction_profiles/bytedance/pico4_controller");

    auto vive = DetectDeviceTraits("HTC", "VIVE Focus Vision", "focus", "", "VIVE", "VIVE");
    CHECK(vive.controller_family == "ViveFocus");
    CHECK(vive.interaction_profiles[0] == "/interaction_profiles/htc/vive_focus3_controller");

    auto lepton = DetectDeviceTraits("Valve", "Lepton", "lepton", "", "Valve Lepton", "Steam Frame");
    CHECK(lepton.controller_family == "SteamFrame");
    CHECK(!lepton.is_yvr_runtime);
    CHECK(!lepton.allow_fdm_foveation);
    CHECK(!lepton.allow_space_warp);
    CHECK(lepton.interaction_profiles[0] == "/interaction_profiles/oculus/touch_controller");
    g_passed++;
}

void test_controller_selection_isolates_headsets() {
    // Even when PFD MR driver IS installed on the PC (has_pfd_driver = true), Quest 3 MUST select
    // Meta Quest Touch Plus models and NEVER pick pfd_mr_controller!
    const DeviceProfileHint quest_hint = parse_device_profile_hint(
        "manufacturer=Meta\nmodel=Quest 3\ndevice=eureka\nruntime=Oculus\ninteraction=/interaction_profiles/oculus/touch_controller\nfamily=Quest3\n");
    const auto q_specs = select_device_specs(quest_hint, /*has_pfd_driver=*/true);
    CHECK(q_specs.family == ControllerFamily::Quest3);
    CHECK(q_specs.hmd_model_number == "Meta Quest 3");
    CHECK(!q_specs.allow_pfd_driver_model);
    CHECK(q_specs.left_render_candidates[0] == "oculus_quest_plus_controller_left");

    // Only Play For Dream MR uses vrlink_pfd_mr render models (when available), with Touch Plus fallback.
    const DeviceProfileHint pfd_hint = parse_device_profile_hint(
        "manufacturer=Play For Dream\nmodel=PFDM MR\nfamily=PlayForDreamMR\n");
    const auto p_specs = select_device_specs(pfd_hint, /*has_pfd_driver=*/true);
    CHECK(p_specs.family == ControllerFamily::PlayForDreamMR);
    CHECK(p_specs.allow_pfd_driver_model);
    CHECK(p_specs.left_render_candidates[0] == "{vrlink_pfd_mr}/rendermodels/pfd_mr_controller_left");

    const auto p_fallback = select_device_specs(pfd_hint, /*has_pfd_driver=*/false);
    CHECK(!p_fallback.allow_pfd_driver_model);
    CHECK(p_fallback.left_render_candidates[0] == "oculus_quest_plus_controller_left");
    g_passed++;
}

void test_vr_math_and_grip_manifest() {
    // Canting +-2 deg half-angle (~4 deg eye cant): verify compute_eye_reproj enables active homography.
    const float fov[4] = {-1.117f, 0.908f, 1.012f, -1.012f};
    const double s2 = std::sin(2.0 * 3.14159265358979323846 / 180.0);
    const double c2 = std::cos(2.0 * 3.14159265358979323846 / 180.0);
    const auto canted = compute_eye_reproj(fov, {c2, 0.0, s2, 0.0}, true);
    CHECK(canted.active);
    CHECK(canted.par_tan[1] != canted.eye_tan[1]);

    const auto straight = compute_eye_reproj(fov, {1.0, 0.0, 0.0, 0.0}, true);
    CHECK(!straight.active);

    // Quest Touch Plus manifest: body [0,0,0], openxr_grip rotate_xyz [20.6, 0, 0] -> positive pitch
    const std::string quest_json = R"({
        "components": {
            "body": { "component_local": { "origin": [0,0,0], "rotate_xyz": [0.0, 0.0, 0.0] } },
            "openxr_grip": { "component_local": { "origin": [0.007, -0.0018, 0.1019], "rotate_xyz": [20.6, 0.0, 0.0] } }
        }
    })";
    const auto qt = parse_grip_transform_json(quest_json);
    CHECK(qt.valid);
    CHECK_NEAR(qt.pitch_deg, 20.6, 1e-4);
    CHECK_NEAR(qt.origin[2], 0.1019, 1e-4);

    // PFD MR manifest: body yaw 180 -> flipped = true -> pitch negated!
    const std::string pfd_json = R"({
        "components": {
            "body": { "component_local": { "origin": [0,0,0], "rotate_xyz": [-0.4, -180.0, 0.0] } },
            "openxr_grip": { "component_local": { "origin": [0.0, -0.01, 0.08], "rotate_xyz": [-20.0, 0.0, 0.0] } }
        }
    })";
    const auto pt = parse_grip_transform_json(pfd_json);
    CHECK(pt.valid);
    CHECK_NEAR(pt.pitch_deg, 20.0, 1e-4);

    ControllerState cs;
    cs.grip_position[0] = 0.2;
    cs.grip_position[1] = 1.1;
    cs.grip_position[2] = -0.3;
    double dev_pos[3]{};
    vr::HmdQuaternion_t dev_rot{};
    grip_to_device(cs, qt, dev_pos, dev_rot);
    CHECK(dev_pos[2] < -0.3); // device origin sits forward (-Z) of grip origin (+Z)
    g_passed++;
}

void test_transport_handshake_and_fec() {
    std::array<uint8_t, kKeySize> pub{};
    for (int i = 0; i < kKeySize; ++i) pub[i] = uint8_t(i + 3);
    HandshakeOptics opt;
    opt.fov0[0] = -1.0f; opt.fov0[1] = 0.8f; opt.fov0[2] = 0.9f; opt.fov0[3] = -0.9f;
    opt.fov1[0] = -0.8f; opt.fov1[1] = 1.0f; opt.fov1[2] = 0.9f; opt.fov1[3] = -0.9f;
    opt.ipd_meters = 0.064f;
    opt.refresh_hz = 90.0f;
    opt.valid = true;

    uint8_t pkt[kHandshakeSize + kHandshakeOpticsExtra]{};
    WriteHandshakeWithOptics(pkt, pub.data(), 90, 2688, opt);
    CHECK(pkt[0] == kHandshakeMagic && pkt[1] == kHandshakeVersion && pkt[2] == kRoleClientHello);
    uint32_t ext_magic = 0;
    std::memcpy(&ext_magic, pkt + kHandshakeSize, 4);
    CHECK(ext_magic == kClientOpticsMagic);

    HandshakeDeviceProfile dp{};
    dp.family = 3; // Quest3
    dp.prefer_stage_space = false;
    std::snprintf(dp.manufacturer, sizeof(dp.manufacturer), "Meta");
    std::snprintf(dp.model, sizeof(dp.model), "Quest 3");
    std::snprintf(dp.device, sizeof(dp.device), "eureka");
    std::snprintf(dp.runtime_name, sizeof(dp.runtime_name), "Oculus");
    std::snprintf(dp.interaction_profile, sizeof(dp.interaction_profile), "/interaction_profiles/oculus/touch_controller");
    uint8_t pkt_dev[kHandshakeSize + kHandshakeOpticsExtra + kHandshakeDeviceExtra]{};
    WriteHandshakeWithOpticsAndDevice(pkt_dev, pub.data(), 90, 2688, opt, dp);
    uint32_t dev_magic = 0;
    std::memcpy(&dev_magic, pkt_dev + kHandshakeSize + kHandshakeOpticsExtra, 4);
    CHECK(dev_magic == kClientDeviceMagic);
    CHECK(pkt_dev[kHandshakeSize + kHandshakeOpticsExtra + 4] == 3);

    // Test FrameAssembler + single-packet XOR FEC repair
    FrameAssembler asm_obj;
    asm_obj.Reset(42, 4);
    const std::vector<std::vector<uint8_t>> frags = {
        std::vector<uint8_t>(100, 0x11),
        std::vector<uint8_t>(100, 0x22),
        std::vector<uint8_t>(100, 0x33),
        std::vector<uint8_t>(80, 0x44),
    };
    asm_obj.Add(0, frags[0].data(), frags[0].size());
    asm_obj.Add(1, frags[1].data(), frags[1].size());
    // Skip frag 2! Supply frag 3 + XOR parity over 0..3
    asm_obj.Add(3, frags[3].data(), frags[3].size());
    CHECK(!asm_obj.IsComplete());

    uint8_t parity[2 + 100]{};
    const uint16_t xor_len = uint16_t(100 ^ 100 ^ 100 ^ 80);
    parity[0] = uint8_t(xor_len & 0xFF);
    parity[1] = uint8_t(xor_len >> 8);
    for (int f = 0; f < 4; ++f) {
        for (size_t b = 0; b < frags[f].size(); ++b) parity[2 + b] ^= frags[f][b];
    }
    asm_obj.AddParity(0, parity, sizeof(parity));
    CHECK(asm_obj.IsComplete());
    CHECK(asm_obj.fec_repairs() == 1);

    std::vector<uint8_t> out(asm_obj.ReceivedBytes());
    CHECK(asm_obj.CopyTo(out.data()));
    CHECK(out.size() == 380);
    CHECK(std::memcmp(out.data() + 200, frags[2].data(), frags[2].size()) == 0);

    // Test TakeContiguous O(1) swap when non-last fragments share uniform stride
    {
        FrameAssembler contig_asm;
        contig_asm.Reset(77, 4);
        contig_asm.Add(0, frags[0].data(), frags[0].size());
        contig_asm.Add(1, frags[1].data(), frags[1].size());
        contig_asm.Add(2, frags[2].data(), frags[2].size());
        contig_asm.Add(3, frags[3].data(), frags[3].size());
        CHECK(contig_asm.IsComplete());
        std::vector<uint8_t> slab;
        size_t slab_bytes = 0;
        CHECK(contig_asm.TakeContiguous(slab, slab_bytes));
        CHECK(slab_bytes == 380);
        CHECK(std::memcmp(slab.data(), frags[0].data(), 100) == 0);
        CHECK(std::memcmp(slab.data() + 200, frags[2].data(), 100) == 0);
        CHECK(std::memcmp(slab.data() + 300, frags[3].data(), 80) == 0);

        // Non-uniform mid-frame length breaks contiguity safely and falls back to CopyTo.
        FrameAssembler non_contig_asm;
        non_contig_asm.Reset(78, 3);
        non_contig_asm.Add(0, frags[0].data(), 100);
        non_contig_asm.Add(1, frags[1].data(), 60);
        non_contig_asm.Add(2, frags[3].data(), 80);
        CHECK(non_contig_asm.IsComplete());
        CHECK(!non_contig_asm.TakeContiguous(slab, slab_bytes));
        std::vector<uint8_t> fallback(non_contig_asm.ReceivedBytes());
        CHECK(non_contig_asm.CopyTo(fallback.data()));
        CHECK(fallback.size() == 240);
        CHECK(std::memcmp(fallback.data() + 100, frags[1].data(), 60) == 0);
        // Multi-view foveated extraction: extracting view 0 early via TakeContiguous
        // clears views[0].IsComplete(), so combined completion must track view_copied[].
        FrameAssembler multi_views[4];
        bool view_copied[4]{};
        std::vector<uint8_t> staged_views[4];
        size_t staged_bytes[4]{};
        for (int k = 0; k < 4; ++k) multi_views[k].Reset(88, 2);
        auto check_all = [&](bool before) {
            bool all = true;
            for (int k = 0; k < 4; ++k) {
                if (!view_copied[k] && !multi_views[k].IsComplete()) { all = false; break; }
            }
            return before ? all : all;
        };
        for (int k = 0; k < 4; ++k) {
            CHECK(!check_all(true));
            multi_views[k].Add(0, frags[0].data(), 100);
            multi_views[k].Add(1, frags[3].data(), 80);
            CHECK(multi_views[k].IsComplete());
            CHECK(multi_views[k].TakeContiguous(staged_views[k], staged_bytes[k]));
            view_copied[k] = true;
            CHECK(check_all(false) == (k == 3));
        }
        CHECK(staged_bytes[3] == 180);
    }

    // Test FrameAssembler with kBurstFecGroupSize (5): consecutive loss of 4 & 5 splits cleanly
    // across group 0 (0..4) and group 1 (5..9), recovering both.
    FrameAssembler burst_asm;
    burst_asm.Reset(99, 10, FrameAssembler::kBurstFecGroupSize);
    CHECK(burst_asm.fec_group_size() == FrameAssembler::kBurstFecGroupSize);
    std::vector<std::vector<uint8_t>> bfrags(10, std::vector<uint8_t>(64));
    for (int f = 0; f < 10; ++f) {
        for (size_t b = 0; b < 64; ++b) bfrags[f][b] = uint8_t(f * 17 + b);
        if (f != 4 && f != 5) burst_asm.Add(uint16_t(f), bfrags[f].data(), bfrags[f].size());
    }
    for (int g = 0; g < 2; ++g) {
        uint8_t bpar[2 + 64]{};
        const uint16_t xlen = 64; // odd count = 64^64^64^64^64 = 64
        bpar[0] = uint8_t(xlen & 0xFF);
        bpar[1] = uint8_t(xlen >> 8);
        for (int f = g * 5; f < (g + 1) * 5; ++f) {
            for (size_t b = 0; b < 64; ++b) bpar[2 + b] ^= bfrags[f][b];
        }
        burst_asm.AddParity(uint16_t(g), bpar, sizeof(bpar));
    }
    CHECK(burst_asm.IsComplete());
    CHECK(burst_asm.fec_repairs() == 2);
    CHECK(burst_asm.MaxMissingRun() == 0);

    // Unrepaired burst run measurement: drop fragments 2, 3, 4 -> MaxMissingRun() == 3.
    FrameAssembler run_asm;
    run_asm.Reset(100, 10);
    for (int f = 0; f < 10; ++f) {
        if (f < 2 || f > 4) run_asm.Add(uint16_t(f), bfrags[f].data(), bfrags[f].size());
    }
    CHECK(!run_asm.IsComplete());
    CHECK(run_asm.MaxMissingRun() == 3);
    g_passed++;
}

void test_vsync_phase_slew() {
    constexpr double kPeriodUs = 12500.0; // 80 Hz

    // Sub-deadband phase error produces zero step.
    VsyncPhaseSlew slew;
    slew.on_feedback(1, 0.55f, kPeriodUs);
    CHECK_NEAR(slew.next_step_us(kPeriodUs), 0.0, 1e-6);

    // Normal convergence: +3.0 ms error trims gently (<= kMaxStepUs/frame), then sustained
    // deadband (3 windows ~300 ms) clears the net slew accumulator.
    slew.on_feedback(2, 3.0f, kPeriodUs);
    double total_shift = 0.0;
    for (int i = 0; i < 60; ++i) {
        const double step = slew.next_step_us(kPeriodUs);
        CHECK(step >= 0.0 && step <= VsyncPhaseSlew::kMaxStepUs);
        total_shift += step;
    }
    CHECK_NEAR(total_shift, 1950.0, 1.0); // 3000 * 0.65
    for (uint32_t d = 0; d < 2; ++d) {
        slew.on_feedback(3 + d, 0.2f, kPeriodUs);
        CHECK_NEAR(slew.accum_slew_us, 1950.0, 1.0);
    }
    slew.on_feedback(10, 0.2f, kPeriodUs);
    CHECK(!slew.saturated);
    CHECK_NEAR(slew.accum_slew_us, 0.0, 1e-6);

    // Full-period convergence (> 0.65 * period): shifting 10.0 ms across multiple feedback
    // intervals must complete without premature saturation.
    VsyncPhaseSlew full_span;
    double full_span_shift = 0.0;
    for (uint32_t fb = 0; fb < 60 && full_span_shift < 10000.0; ++fb) {
        full_span.on_feedback(1 + fb, 4.0f, kPeriodUs);
        for (int f = 0; f < 8 && full_span_shift < 10000.0; ++f) {
            full_span_shift += full_span.next_step_us(kPeriodUs);
        }
    }
    CHECK(!full_span.saturated);
    CHECK(full_span_shift >= 10000.0);

    // Pinned positive bias (+4.0 ms every 100 ms): anti-windup caps cumulative slew at
    // kMaxAccumPeriodFactor * period and stops at 0 us instead of running below 80 Hz indefinitely.
    double pinned_total = 0.0;
    for (uint32_t fb = 0; fb < 80; ++fb) {
        slew.on_feedback(20 + fb, 4.0f, kPeriodUs);
        for (int f = 0; f < 8; ++f) {
            const double step = slew.next_step_us(kPeriodUs);
            CHECK(step >= 0.0 && step <= VsyncPhaseSlew::kMaxStepUs);
            pinned_total += step;
        }
    }
    CHECK(slew.saturated);
    CHECK_NEAR(pinned_total, kPeriodUs * VsyncPhaseSlew::kMaxAccumPeriodFactor, 1.0);
    CHECK_NEAR(slew.next_step_us(kPeriodUs), 0.0, 1e-6);

    // Brief deadband or sign-flip blips must NOT reset net accum_slew_us to unlock endless windup.
    slew.on_feedback(110, 0.2f, kPeriodUs);
    CHECK(slew.saturated);
    slew.on_feedback(111, -2.0f, kPeriodUs);
    CHECK(!slew.saturated);
    const double back_step = slew.next_step_us(kPeriodUs);
    CHECK(back_step < 0.0);
    slew.on_feedback(112, 4.0f, kPeriodUs);
    const double rebound = slew.next_step_us(kPeriodUs);
    CHECK(slew.accum_slew_us <= kPeriodUs * VsyncPhaseSlew::kMaxAccumPeriodFactor + 1e-6);
    CHECK_NEAR(back_step + rebound, 0.0, 1e-6);

    // Clock-drift compensation mode: persistent crystal error learns drift slowly without
    // saturating on 1-2 s transient pulses, and sign reversal bleeds stale opposing drift rapidly.
    VsyncPhaseSlew drift_slew;
    drift_slew.enable_drift_comp = true;
    drift_slew.on_feedback(1, 0.6f, kPeriodUs);
    drift_slew.on_feedback(2, 0.6f, kPeriodUs);
    CHECK(drift_slew.drift_us_per_frame > 0.0);
    CHECK(drift_slew.next_step_us(kPeriodUs) > 0.0);
    for (uint32_t fb = 3; fb <= 20; ++fb) {
        drift_slew.on_feedback(fb, 2.0f, kPeriodUs);
    }
    CHECK(drift_slew.drift_us_per_frame < 0.70);
    const double peak_drift = drift_slew.drift_us_per_frame;
    for (uint32_t fb = 21; fb <= 25; ++fb) {
        drift_slew.on_feedback(fb, -0.5f, kPeriodUs);
    }
    CHECK(drift_slew.drift_us_per_frame < peak_drift * 0.5);
    drift_slew.reset();
    CHECK_NEAR(drift_slew.drift_us_per_frame, 0.0, 1e-6);

    // Dynamic pre-vsync pose latch lead adapts across SteamVR RunningStart timings & refresh rates.
    CHECK_NEAR(compute_pose_latch_lead_us(0.0, 0.0, 12500.0), 650.0, 1e-6);
    CHECK_NEAR(compute_pose_latch_lead_us(-2.72, -2.67, 12500.0), 3120.0, 1e-6);
    CHECK_NEAR(compute_pose_latch_lead_us(-1.50, -3.10, 12500.0), 3500.0, 1e-6);
    CHECK_NEAR(compute_pose_latch_lead_us(-5.00, -4.50, 8333.3), 8333.3 * 0.45, 1.0); // Clamped at 120 Hz
    g_passed++;
}

void test_circular_phase_and_slack_unwrap() {
    constexpr double kPeriodMs = 12.5; // 80 Hz

    // 1. UpdateNaturalWakeSlackMs tracks down to true baseline (19.2 ms) and ignores +12.5 ms jumps.
    double nat = 0.0;
    nat = UpdateNaturalWakeSlackMs(nat, 19.2, kPeriodMs, false);
    CHECK_NEAR(nat, 19.2, 1e-6);
    for (int i = 0; i < 20; ++i) {
        nat = UpdateNaturalWakeSlackMs(nat, 31.7, kPeriodMs, false); // +1 period compositor inflation
    }
    CHECK_NEAR(nat, 19.2, 1e-6);
    nat = UpdateNaturalWakeSlackMs(nat, 18.7, kPeriodMs, false);
    CHECK(nat < 19.2 && nat > 19.0);
    // Recover upward cleanly from sub-period dips (< 0.72*period) while still ignoring +1 period (+12.5 ms) jumps.
    double recovered = 14.8;
    for (int i = 0; i < 60; ++i) {
        recovered = UpdateNaturalWakeSlackMs(recovered, 21.0, kPeriodMs, false); // +6.2 ms (< 9.0 ms)
    }
    CHECK(recovered > 19.5 && recovered <= 21.0);
    // UnwrapDisplayWakeAnchorMs also treats +6.2 ms sub-period shift as 0 extra periods (no -12.5 ms step).
    CHECK_NEAR(UnwrapDisplayWakeAnchorMs(121.0, 21.0, 14.8, kPeriodMs, 100.0), 121.0 - 14.8, 1e-6);

    // 2. UnwrapDisplayWakeAnchorMs stays crystal-locked across OS wakeup jitter AND +1/+2 period jumps.
    const double anchor_nom = UnwrapDisplayWakeAnchorMs(119.2, 19.2, 19.2, kPeriodMs, 100.0);
    CHECK_NEAR(anchor_nom, 100.0, 1e-6);
    // OS woke xrWaitFrame 1.7 ms late at 101.7 ms (deadline unchanged at 119.2 -> s_cur = 17.5 ms):
    const double anchor_late_wake = UnwrapDisplayWakeAnchorMs(119.2, 17.5, 19.2, kPeriodMs, 101.7);
    CHECK_NEAR(anchor_late_wake, 100.0, 1e-6);
    // OpenXR bumped predictedDisplayTime by +1 period (+12.5 ms -> deadline 131.7, s_cur 31.7):
    const double anchor_plus1 = UnwrapDisplayWakeAnchorMs(131.7, 31.7, 19.2, kPeriodMs, 100.0);
    CHECK_NEAR(anchor_plus1, 100.0, 1e-6);
    // OpenXR bumped predictedDisplayTime by +2 periods (+25.0 ms -> deadline 144.2, s_cur 44.2):
    const double anchor_plus2 = UnwrapDisplayWakeAnchorMs(144.2, 44.2, 19.2, kPeriodMs, 100.0);
    CHECK_NEAR(anchor_plus2, 100.0, 1e-6);

    // 3. UnwrapFrameLeadMs keeps healthy early completions (+7..+9 ms) positive instead of folding
    // to fake late values at +6.25 ms, while still recovering negative error on post-repeat misses.
    CHECK_NEAR(UnwrapFrameLeadMs(7.0, kPeriodMs), 7.0, 1e-6);
    CHECK_NEAR(UnwrapFrameLeadMs(9.0, kPeriodMs), 9.0, 1e-6);
    CHECK_NEAR(UnwrapFrameLeadMs(-2.0, kPeriodMs), -2.0, 1e-6);
    CHECK_NEAR(UnwrapFrameLeadMs(112.5 - 102.0, kPeriodMs), -2.0, 1e-6);
    CHECK_NEAR(UnwrapFrameLeadMs(112.5 - 102.0, kPeriodMs, 2.0), -2.0, 1e-6);
    CHECK_NEAR(UnwrapFrameLeadMs(112.5 - 104.5, kPeriodMs, 4.5), -4.5, 1e-6);
    // Healthy frame N+1 arriving 6 ms after missed wakeup N (+6.5 ms early for N+1) stays positive.
    CHECK_NEAR(UnwrapFrameLeadMs(6.5, kPeriodMs, 6.0), 6.5, 1e-6);
    // Pre-wake ready completions at +9.5..+11.5 ms stay positive (not misread as -3.0..-1.0 ms late).
    CHECK_NEAR(UnwrapFrameLeadMs(10.0, kPeriodMs, -1.0, /*pre_wake_ready=*/true), 10.0, 1e-6);
    CHECK_NEAR(UnwrapFrameLeadMs(22.0, kPeriodMs, -1.0, /*pre_wake_ready=*/true), 9.5, 1e-6);
    // Genuine post-wake completion stays negative even if pre_wake_ready is false.
    CHECK_NEAR(UnwrapFrameLeadMs(-2.0, kPeriodMs, -1.0, /*pre_wake_ready=*/false), -2.0, 1e-6);

    const double post_repeat_lead = UnwrapFrameLeadMs(112.5 - 102.0, kPeriodMs, 2.0);
    CHECK_NEAR(post_repeat_lead, -2.0, 1e-6);
    const double phase_err = FoldPeriodSignedMs(post_repeat_lead - 3.0, kPeriodMs);
    CHECK_NEAR(phase_err, -5.0, 1e-6); // Advances PC VSync earlier instead of slowing down!

    // 4. Circular mean, std, & median handle antipodal wrap-around; circular median ignores outliers.
    const double wrap_samples[4] = {6.0, -6.0, 6.1, -6.1};
    double c_mean = 0.0, c_std = 0.0;
    ComputeCircularMeanAndStdMs(wrap_samples, 4, kPeriodMs, c_mean, c_std);
    CHECK(std::fabs(c_mean) > 6.0);
    CHECK_NEAR(c_std, 0.20, 0.05);
    const double c_med_wrap = ComputeCircularMedianMs(wrap_samples, 4, kPeriodMs);
    CHECK(std::fabs(c_med_wrap) > 6.0);
    const double outlier_samples[7] = {3.0, 3.1, 2.9, 3.0, 3.05, 2.95, -4.5};
    CHECK_NEAR(ComputeCircularMedianMs(outlier_samples, 7, kPeriodMs), 3.0, 0.15);

    // Wall-clock expiry for incomplete assembler slots scales dynamically with frame period.
    CHECK(!IsAssemblerSlotExpired(100.0, 125.0, 12.5));
    CHECK(IsAssemblerSlotExpired(100.0, 138.0, 12.5));
    CHECK(!IsAssemblerSlotExpired(100.0, 124.0, 8.33));
    CHECK(IsAssemblerSlotExpired(100.0, 126.0, 8.33));

    // 5. Dynamic target lead & post-wake grace scale across low/high jitter, buffered depth, and tight/loose runtimes.
    CHECK(ComputeTargetLeadMs(12.5, 0.9, 0.3) < 2.2);
    CHECK_NEAR(ComputeTargetLeadMs(12.5, 0.9, 1.5), 3.22, 1e-6);
    CHECK(ComputeTargetLeadMs(12.5, 0.9, 1.5) <= 12.5 * 0.36 + 1e-6);
    const double buffered_lead = ComputeTargetLeadMs(12.5, 0.9, 2.0, /*extra_buffer_frames=*/1, false);
    CHECK(buffered_lead >= 1.5 && buffered_lead <= 3.0);
    CHECK(buffered_lead < ComputeTargetLeadMs(12.5, 0.9, 2.0, /*extra_buffer_frames=*/0, false) - 0.5);
    const double recovering_lead = ComputeTargetLeadMs(12.5, 0.9, 2.0, /*extra_buffer_frames=*/1, true);
    CHECK(recovering_lead > buffered_lead && recovering_lead <= 12.5 * 0.34);
    const double burst_buffered_lead = ComputeTargetLeadMs(
        12.5, 0.9, 2.0, /*extra_buffer_frames=*/1, false, /*rf_burst_cushion_ms=*/2.0);
    CHECK(burst_buffered_lead > buffered_lead + 1.0 && burst_buffered_lead <= 12.5 * 0.40 + 1e-6);
    CHECK(ComputeTargetLeadMs(8.33, 0.8, 1.2, 1, false, 1.5) <= 8.33 * 0.40 + 1e-6);
    CHECK(ComputeTargetLeadMs(8.33, 0.8, 1.2, 1, false) <= 8.33 * 0.24 + 1e-6); // Scales cleanly at 120 Hz
    // R1: Low-Lat (buf=0) keeps clean links <= 0.36 * period, relaxes up to 0.56 * period during RF bursts.
    const double clean_ll = ComputeTargetLeadMs(12.5, 3.0, 2.0, 0, false, 0.0);
    const double burst_ll = ComputeTargetLeadMs(12.5, 3.0, 2.0, 0, false, 3.5);
    CHECK(clean_ll <= 12.5 * 0.36 + 1e-6);
    CHECK(burst_ll > clean_ll + 1.5 && burst_ll <= 12.5 * 0.56 + 1e-6);
    double loose_spare = 0.0;
    double loose_spare_raw = 0.0;
    const double loose_grace = ComputePostWakeGraceMs(12.5, 20.7, 6.3, true, &loose_spare, &loose_spare_raw);
    CHECK_NEAR(loose_grace, 6.275, 1e-6);
    CHECK_NEAR(loose_spare, 6.275, 1e-6);
    CHECK_NEAR(loose_spare_raw, 6.275, 1e-6);
    // High-slack runtime widens up to hard_cap = 0.68 * period (8.5 ms @ 80 Hz); low-slack device unchanged.
    double hi_spare = 0.0, hi_raw = 0.0;
    CHECK_NEAR(ComputePostWakeGraceMs(12.5, 26.5, 5.0, true, &hi_spare, &hi_raw), 8.5, 1e-6);
    CHECK(hi_raw > 13.0);
    CHECK_NEAR(ComputePostWakeGraceMs(12.5, 18.0, 6.3, true, nullptr), 3.575, 1e-6);
    CHECK_NEAR(ComputePostWakeGraceMs(12.5, 0.0, 5.0, true, nullptr), 3.0, 1e-6);
    const double tight_grace = ComputePostWakeGraceMs(11.11, 13.5, 4.5, true, nullptr);
    CHECK(tight_grace > 1.5 && tight_grace < 2.0);
    CHECK_NEAR(ComputePostWakeGraceMs(12.5, 20.7, 6.3, false, nullptr), 0.4, 1e-6);
    // Transient RF stall (13.15 ms vid age on wake 0) stays grace-eligible; paused/shutdown/half-rate repeats do not.
    CHECK(IsPostWakeGraceEligible(false, 13.15, 12.5, false, 0));
    CHECK(!IsPostWakeGraceEligible(false, 13.15, 12.5, false, 1));
    CHECK(!IsPostWakeGraceEligible(false, 145.0, 12.5, false, 0));
    CHECK(IsPostWakeGraceEligible(false, 6.5, 12.5, true, 2));
    CHECK(IsPostWakeGraceEligible(true, 100.0, 12.5, false, 3));
    // Lead-widened eligibility (1.70 * period) rescues 16-21 ms stalls only when previous frame had lead >= 0.
    CHECK(IsPostWakeGraceEligible(false, 21.0, 12.5, false, 0, /*prev_lead_nonneg=*/true));
    CHECK(!IsPostWakeGraceEligible(false, 21.0, 12.5, false, 0, /*prev_lead_nonneg=*/false));
    CHECK(!IsPostWakeGraceEligible(false, 25.0, 12.5, false, 0, /*prev_lead_nonneg=*/true));

    // 6. AdaptiveJitterController:
    //    (a) Default smooth_mode=true steps 0->1 on wide Wi-Fi packet gaps and releases after ~30 s clean.
    AdaptiveJitterController smooth_jitter;
    CHECK(smooth_jitter.smooth_mode);
    for (int i = 0; i < 200; ++i) {
        smooth_jitter.OnNewFrame(2.5, kPeriodMs, 5.0);
        CHECK(smooth_jitter.target_extra_depth == 0);
    }
    smooth_jitter.OnNewFrame(8.5, kPeriodMs, 3.0);
    CHECK(smooth_jitter.target_extra_depth == 0);
    smooth_jitter.OnNewFrame(10.0, kPeriodMs, 1.0);
    CHECK(smooth_jitter.target_extra_depth == 1);
    CHECK(smooth_jitter.ConsumeJustEnabled());
    for (int i = 0; i < 700; ++i) {
        // Isolated mild Wi-Fi micro-gap every 150 frames must leaky-decay instead of trapping Smooth mode.
        const double gap = (i == 150 || i == 300) ? 7.5 : 2.5;
        smooth_jitter.OnNewFrame(gap, kPeriodMs, 5.0);
    }
    CHECK(smooth_jitter.target_extra_depth == 0);
    CHECK(smooth_jitter.ConsumeJustDisabled());
    // Smooth-mode post-release cooldown ignores transition misses AND freezes jitter_score
    // so negative-lead transition frames never snap buf=0 back to buf=1 once cooldown expires.
    smooth_jitter.OnBurstRepeat(kPeriodMs);
    smooth_jitter.OnBurstRepeat(kPeriodMs);
    for (int i = 0; i < 6; ++i) {
        smooth_jitter.OnNewFrame(2.0, kPeriodMs, -2.5);
    }
    for (int i = 0; i < 230; ++i) {
        smooth_jitter.OnNewFrame(1.5, kPeriodMs, 4.0);
    }
    CHECK(smooth_jitter.target_extra_depth == 0);

    //    (a2) Warmup frames ignore cold-start stalls so connect/resize never latches buf=1.
    AdaptiveJitterController warmup_jitter;
    warmup_jitter.SetWarmupFrames(20);
    for (int i = 0; i < 20; ++i) {
        warmup_jitter.OnNewFrame(11.0, kPeriodMs, -2.0);
        warmup_jitter.OnBurstRepeat(kPeriodMs);
        CHECK(warmup_jitter.target_extra_depth == 0);
    }

    //    (a3) Repeat-free probe release drops buf=1 -> buf=0 after ~15 s even with frequent
    //         non-repeating Wi-Fi packet gaps that keep clean_frames near zero.
    AdaptiveJitterController smooth_probe;
    smooth_probe.OnNewFrame(10.0, kPeriodMs, 1.0);
    smooth_probe.OnNewFrame(10.0, kPeriodMs, 1.0);
    CHECK(smooth_probe.target_extra_depth == 1);
    CHECK(smooth_probe.ConsumeJustEnabled());
    for (int i = 0; i < 1250; ++i) {
        const double gap = (i % 5 == 0) ? 9.5 : 2.5;
        smooth_probe.OnNewFrame(gap, kPeriodMs, 3.0);
    }
    CHECK(smooth_probe.target_extra_depth == 0);
    CHECK(smooth_probe.ConsumeJustDisabled());
    CHECK(smooth_probe.last_release_was_probe);

    //    (a4) Smooth mode must not false-latch buf=1 on harmless post-wake grace catches
    //         (lead in (-0.15*period, 0) on a clean gap-free 90 Hz link), while genuinely
    //         deep negative lead (< -0.15*period) or negative lead + RF gap still latches.
    AdaptiveJitterController q3_smooth;
    const double kPeriod90Ms = 1000.0 / 90.0;
    for (int i = 0; i < 40; ++i) {
        q3_smooth.OnNewFrame(0.8, kPeriod90Ms, -0.8);
        CHECK(q3_smooth.target_extra_depth == 0);
    }
    for (int i = 0; i < 4; ++i) {
        q3_smooth.OnNewFrame(0.8, kPeriod90Ms, -2.2);
    }
    CHECK(q3_smooth.target_extra_depth == 1);
    AdaptiveJitterController q3_gap_tight;
    for (int i = 0; i < 4; ++i) {
        q3_gap_tight.OnNewFrame(5.5, kPeriod90Ms, -0.5);
    }
    CHECK(q3_gap_tight.target_extra_depth == 1);

    //    (a5) Hardware inter-frame decoders (sync MediaCodec ~9 ms) routinely complete
    //         at lead -2.5 ms on a clean 6 GHz link (gap < 1 ms) with 0 repeats;
    //         must NOT false-latch buf=1 (+12.5 ms latency), while genuine RF gaps still latch.
    AdaptiveJitterController hw_smooth;
    for (int i = 0; i < 40; ++i) {
        hw_smooth.OnNewFrame(0.7, kPeriodMs, -2.5, /*is_inter_frame=*/true);
        CHECK(hw_smooth.target_extra_depth == 0);
    }
    for (int i = 0; i < 4; ++i) {
        hw_smooth.OnNewFrame(6.0, kPeriodMs, -1.0, /*is_inter_frame=*/true);
    }
    CHECK(hw_smooth.target_extra_depth == 1);

    //    (b) Ultra-Low Latency mode (smooth_mode=false) ignores benign packet gaps and grace_wait
    //        catches, steps 0->1 only on sustained repeat bursts (>= 4), and releases after ~12 s
    //        with a 2 s post-release cooldown.
    AdaptiveJitterController jitter;
    jitter.SetSmoothMode(false);
    for (int i = 0; i < 200; ++i) {
        jitter.OnNewFrame(8.5, kPeriodMs, 3.0);
        CHECK(jitter.target_extra_depth == 0);
    }
    // Grace-caught frames (negative lead, zero repeats) must not trip buf=1.
    for (int i = 0; i < 10; ++i) {
        jitter.OnNewFrame(2.0, kPeriodMs, -1.2);
        CHECK(jitter.target_extra_depth == 0);
    }
    // Isolated repeats below burst threshold stay at 0; 3rd clustered repeat trips 0->1.
    jitter.OnBurstRepeat(kPeriodMs);
    jitter.OnBurstRepeat(kPeriodMs);
    CHECK(jitter.target_extra_depth == 0);
    jitter.OnBurstRepeat(kPeriodMs);
    CHECK(jitter.target_extra_depth == 1);
    CHECK(jitter.ConsumeJustEnabled());
    CHECK(!jitter.ConsumeJustEnabled());
    for (int i = 0; i < 320; ++i) {
        jitter.OnNewFrame(2.5, kPeriodMs, 5.0);
    }
    CHECK(jitter.target_extra_depth == 0);
    CHECK(jitter.ConsumeJustDisabled());
    // Post-release cooldown ignores transient phase-settle repeats right after 1->0.
    jitter.OnBurstRepeat(kPeriodMs);
    jitter.OnBurstRepeat(kPeriodMs);
    jitter.OnBurstRepeat(kPeriodMs);
    jitter.OnBurstRepeat(kPeriodMs);
    CHECK(jitter.target_extra_depth == 0);

    // Isolated repeats spaced >1 s apart (score decays ~3.2/s) never accumulate to the trigger.
    AdaptiveJitterController spaced;
    spaced.SetSmoothMode(false);
    for (int r = 0; r < 6; ++r) {
        spaced.OnBurstRepeat(kPeriodMs);
        for (int i = 0; i < 100; ++i) spaced.OnNewFrame(2.0, kPeriodMs, 4.0);
    }
    CHECK(spaced.target_extra_depth == 0);

    // R2 release gate (B2): wide gap (>= 0.58 * period) during the last ~3 s holds buf=1 until gap-free.
    AdaptiveJitterController rel;
    rel.SetSmoothMode(false);
    rel.OnBurstRepeat(kPeriodMs);
    rel.OnBurstRepeat(kPeriodMs);
    rel.OnBurstRepeat(kPeriodMs);
    CHECK(rel.target_extra_depth == 1);
    for (int i = 0; i < 300; ++i) rel.OnNewFrame(2.0, kPeriodMs, 4.0);
    rel.OnNewFrame(9.0, kPeriodMs, 4.0); // wide gap right before 4 s mark resets gap_free_frames
    for (int i = 0; i < 150; ++i) rel.OnNewFrame(2.0, kPeriodMs, 4.0);
    CHECK(rel.target_extra_depth == 1); // still held because < 240 gap-free frames since wide gap
    for (int i = 0; i < 120; ++i) rel.OnNewFrame(2.0, kPeriodMs, 4.0);
    CHECK(rel.target_extra_depth == 0); // released once ~3 s gap-free
    CHECK(!rel.last_release_was_probe);

    // L1/B2 probe-release: continuous periodic wide gaps (never 3 s gap-free) still probe-release after ~12 s.
    AdaptiveJitterController probe;
    probe.SetSmoothMode(false);
    probe.OnBurstRepeat(kPeriodMs);
    probe.OnBurstRepeat(kPeriodMs);
    probe.OnBurstRepeat(kPeriodMs);
    CHECK(probe.target_extra_depth == 1);
    for (int i = 0; i < 959; ++i) {
        probe.OnNewFrame((i % 160 == 0) ? 9.0 : 2.0, kPeriodMs, 4.0); // wide gap every 2 s
    }
    CHECK(probe.target_extra_depth == 1);
    probe.OnNewFrame(2.0, kPeriodMs, 4.0); // 960th frame (12 s @ 80 Hz) triggers probe-release
    CHECK(probe.target_extra_depth == 0);
    CHECK(probe.last_release_was_probe);

    // 7. Adaptive feedback cadence: 100 ms steady, 50 ms moderate drift, 33 ms on repeat/burst/large excursion.
    CHECK_NEAR(ComputeFeedbackIntervalMs(0, 0, 0.4, kPeriodMs), 100.0, 1e-6);
    CHECK_NEAR(ComputeFeedbackIntervalMs(0, 0, 2.0, kPeriodMs), 50.0, 1e-6);
    CHECK_NEAR(ComputeFeedbackIntervalMs(0, 0, 3.5, kPeriodMs), 33.0, 1e-6);
    CHECK_NEAR(ComputeFeedbackIntervalMs(1, 0, 0.2, kPeriodMs), 33.0, 1e-6);
    CHECK_NEAR(ComputeFeedbackIntervalMs(0, 2, 0.2, kPeriodMs), 33.0, 1e-6);

    // 8. Deadline-aware frame selection: pick newest when now + clamped_cost <= deadline;
    // fall back to oldest FIFO when tight or deadline is invalid/stale.
    CHECK(ShouldPreferNewestReadyFrame(100.0, 110.0, 3.5));      // ample slack (103.5 <= 110.0)
    CHECK(ShouldPreferNewestReadyFrame(100.0, 103.5, 3.5));      // exact boundary
    CHECK(!ShouldPreferNewestReadyFrame(100.0, 103.0, 3.5));     // too tight (103.5 > 103.0)
    CHECK(!ShouldPreferNewestReadyFrame(100.0, 0.0, 3.5));       // invalid deadline
    CHECK(!ShouldPreferNewestReadyFrame(100.0, 99.0, 3.5));      // stale deadline in past
    CHECK(ShouldPreferNewestReadyFrame(100.0, 104.0, 0.0));      // fallback 3.5 ms cost (103.5 <= 104.0)
    CHECK(!ShouldPreferNewestReadyFrame(100.0, 103.0, 0.0));     // fallback 3.5 ms cost (103.5 > 103.0)
    CHECK(ShouldPreferNewestReadyFrame(100.0, 110.0, 25.0));     // clamped to 10.0 ms max (110.0 <= 110.0)
    g_passed++;
}

void test_partial_prefix_and_pyrowave_trim() {
    // 1. FrameAssembler contiguous prefix stops at first gap even when later fragments arrived.
    FrameAssembler fa;
    fa.Reset(42, 5);
    std::vector<uint8_t> f0(100, 0x11);
    std::vector<uint8_t> f1(100, 0x22);
    std::vector<uint8_t> f2(100, 0x33);
    std::vector<uint8_t> f4(50, 0x55);
    fa.Add(0, f0.data(), f0.size());
    fa.Add(1, f1.data(), f1.size());
    fa.Add(2, f2.data(), f2.size());
    fa.Add(4, f4.data(), f4.size()); // fragment 3 missing
    CHECK(!fa.IsComplete());
    CHECK(fa.FragmentCount() == 5);
    CHECK(fa.ContiguousPrefixCount() == 3);
    CHECK(fa.ContiguousPrefixBytes() == 300);
    std::vector<uint8_t> out(300, 0);
    size_t out_bytes = 0;
    CHECK(fa.CopyContiguousPrefix(out.data(), out_bytes));
    CHECK(out_bytes == 300);
    CHECK(out[0] == 0x11 && out[100] == 0x22 && out[200] == 0x33);

    // 2. TrimPyrowaveBitstreamToCompleteBlocks handles extended 8B sequence header + complete blocks + truncated tail.
    std::vector<uint8_t> bs;
    auto push_hdr = [&](uint16_t payload_words, bool extended) {
        const size_t base = bs.size();
        bs.resize(base + 8, 0);
        const uint16_t w1 = uint16_t((payload_words & 0x0FFFu) | (extended ? 0x8000u : 0u));
        bs[base + 2] = uint8_t(w1 & 0xFFu);
        bs[base + 3] = uint8_t((w1 >> 8) & 0xFFu);
    };
    push_hdr(0, true); // 8B sequence header (total = 8)
    push_hdr(4, false); bs.resize(bs.size() + 8, 0xAA);  // 4 words = 16B block (total = 24)
    push_hdr(6, false); bs.resize(bs.size() + 16, 0xBB); // 6 words = 24B block (total = 48)
    CHECK(TrimPyrowaveBitstreamToCompleteBlocks(bs.data(), bs.size()) == 48);
    // Append a 10-word (40B) block truncated to only 20B -> must trim back to 48B.
    push_hdr(10, false); bs.resize(bs.size() + 12, 0xCC); // 20B of a 40B block (total = 68)
    CHECK(TrimPyrowaveBitstreamToCompleteBlocks(bs.data(), bs.size()) == 48);

    // Partial deadline flushing stays enabled for lossy foveated UDP, but is disabled for
    // lossless 48 KB Framed TCP (Direct USB 3 / Ethernet) and half-rate reprojection.
    CHECK(ShouldAllowPartialDeadlineFlush(/*is_foveated=*/true, /*have_decoded=*/true, /*reproj=*/false, /*framed_tcp=*/false));
    CHECK(!ShouldAllowPartialDeadlineFlush(/*is_foveated=*/true, /*have_decoded=*/true, /*reproj=*/false, /*framed_tcp=*/true));
    CHECK(!ShouldAllowPartialDeadlineFlush(/*is_foveated=*/true, /*have_decoded=*/true, /*reproj=*/true, /*framed_tcp=*/false));
    CHECK(!ShouldAllowPartialDeadlineFlush(/*is_foveated=*/false, /*have_decoded=*/true, /*reproj=*/false, /*framed_tcp=*/false));
    CHECK(!ShouldAllowPartialDeadlineFlush(/*is_foveated=*/true, /*have_decoded=*/false, /*reproj=*/false, /*framed_tcp=*/false));

    // Wi-Fi UDP partial_periph rescue must not require pristine bands without a sideband mask
    // (zero-energy blocks are omitted by the encoder) and must align its block-count ratio
    // (0.35f) with TryFlushPartialFrameLocked's 75% contiguous byte prefix.
    const PartialDecodeReadyPolicy periph_pol = GetPartialDecodeReadyPolicy(/*is_periph=*/true);
    CHECK(periph_pol.num_pristine_bands == 0);
    CHECK_NEAR(periph_pol.minimum_packet_ratio, 0.35f, 1e-6);
    const PartialDecodeReadyPolicy focus_pol = GetPartialDecodeReadyPolicy(/*is_periph=*/false);
    CHECK(focus_pol.num_pristine_bands == 0);
    CHECK_NEAR(focus_pol.minimum_packet_ratio, 0.05f, 1e-6);
    g_passed++;
}

void test_repeat_cause_b3_and_buffered_grace() {
    // #5: Buffered (buf >= 1) permits grace on wake 1 (repeat_run == 1) when packets were active
    // within 1.28 * period, while buf == 0 stays strict and repeat_run >= 2 is rejected.
    CHECK(!IsPostWakeGraceEligible(false, 10.0, 12.5, false, /*repeat_run=*/1, false, /*extra_buf=*/0));
    CHECK(IsPostWakeGraceEligible(false, 10.0, 12.5, false, /*repeat_run=*/1, false, /*extra_buf=*/1));
    CHECK(!IsPostWakeGraceEligible(false, 17.0, 12.5, false, /*repeat_run=*/1, false, /*extra_buf=*/1));
    CHECK(!IsPostWakeGraceEligible(false, 10.0, 12.5, false, /*repeat_run=*/2, false, /*extra_buf=*/1));

    // #3: ClassifyRepeatCause separates Link, Pc, and Load across refresh rates.
    CHECK(ClassifyRepeatCause(/*in_flight=*/true, false, 15.0, 12.5, 0) == RepeatCause::Link);
    CHECK(ClassifyRepeatCause(false, /*assembling=*/true, 18.0, 12.5, 1) == RepeatCause::Link);
    CHECK(ClassifyRepeatCause(false, false, 15.0, 12.5, 0) == RepeatCause::Link);
    CHECK(ClassifyRepeatCause(false, false, 25.0, 12.5, 1) == RepeatCause::Pc);
    CHECK(ClassifyRepeatCause(false, false, 40.0, 12.5, 4) == RepeatCause::Load);
    CHECK(ClassifyRepeatCause(false, false, 180.0, 12.5, 0) == RepeatCause::Load);
    // 120 Hz (8.33 ms period): 15 ms silence with no assembling frame is > 1.6 * period -> Pc.
    CHECK(ClassifyRepeatCause(false, false, 15.0, 8.333, 1) == RepeatCause::Pc);
    CHECK(ClassifyRepeatCause(false, false, 10.0, 8.333, 0) == RepeatCause::Link);

    // #1 (B3): 0.25 * period cushion lifts Low-Lat target lead above the clean 0.36 * period ceiling.
    const double clean_lead = ComputeTargetLeadMs(12.5, 3.0, 1.5, /*extra_buf=*/0, false, 0.0);
    const double b3_lead = ComputeTargetLeadMs(12.5, 3.0, 1.5, /*extra_buf=*/0, false, 12.5 * 0.25);
    CHECK(clean_lead <= 12.5 * 0.36 + 1e-6);
    CHECK(b3_lead > clean_lead + 1.5);
    CHECK(b3_lead <= 12.5 * 0.56 + 1e-6);
    g_passed++;
}

// --- client log slicing -------------------------------------------------------------
// ReadLogSinceSessionStart is what the streamer receives when it asks for the headset's
// log, so the three properties that matter are: only this session's lines, capped from
// the end, and never starting mid-line.

std::string g_log_test_path;

std::string Hex(const uint8_t* data, size_t len) {
    static const char* digits = "0123456789abcdef";
    std::string out;
    out.reserve(len * 2);
    for (size_t i = 0; i < len; ++i) {
        out.push_back(digits[data[i] >> 4]);
        out.push_back(digits[data[i] & 0x0F]);
    }
    return out;
}

void WriteLogFile(const std::string& text) {
    FILE* f = fopen(g_log_test_path.c_str(), "wb");
    CHECK(f != nullptr);
    if (!text.empty()) CHECK(fwrite(text.data(), 1, text.size(), f) == text.size());
    fclose(f);
}

void AppendLogFile(const std::string& text) {
    FILE* f = fopen(g_log_test_path.c_str(), "ab");
    CHECK(f != nullptr);
    if (!text.empty()) CHECK(fwrite(text.data(), 1, text.size(), f) == text.size());
    fclose(f);
}

void test_client_log_slicing() {
    char dir[1024];
    CHECK(GetTempPathA(sizeof(dir), dir) != 0);
    g_log_test_path = std::string(dir) + "pyrolinkvr_log_test.txt";

    // No path attached: nothing to read, and no crash.
    pyrolinkvr::SetLogPath("");
    CHECK(pyrolinkvr::ReadLogSinceSessionStart(0).empty());

    // A previous session's history, then a mark, then this session's lines.
    WriteLogFile("old session line 1\nold session line 2\n");
    pyrolinkvr::SetLogPath(g_log_test_path);
    pyrolinkvr::MarkSessionStart();
    AppendLogFile("new line 1\nnew line 2\n");

    const std::string all = pyrolinkvr::ReadLogSinceSessionStart(0);
    CHECK(all == "new line 1\nnew line 2\n");

    // A cap larger than the session text changes nothing.
    CHECK(pyrolinkvr::ReadLogSinceSessionStart(4096) == all);

    // A cap smaller than the session text keeps the tail and drops the partial first line.
    const std::string capped = pyrolinkvr::ReadLogSinceSessionStart(14);
    CHECK(capped.size() <= 14);
    CHECK(capped == "new line 2\n");

    // Marking again with no new writes yields nothing rather than replaying the session.
    pyrolinkvr::MarkSessionStart();
    CHECK(pyrolinkvr::ReadLogSinceSessionStart(0).empty());

    // A mark past the end of the file (the log was rotated underneath us) falls back to
    // the whole file instead of returning garbage.
    AppendLogFile("after rotation\n");
    pyrolinkvr::MarkSessionStart();
    WriteLogFile("rotated\n");
    CHECK(pyrolinkvr::ReadLogSinceSessionStart(0) == "rotated\n");

    pyrolinkvr::SetLogPath("");
    remove(g_log_test_path.c_str());
    g_passed++;
}

// The streamer builds these payloads in C# (StreamerScheduling) and the client builds them
// here. Both sides are pinned to the same bytes so a field-order or endianness slip on
// either side fails a test instead of producing a garbled bundle on a real headset.
void test_log_control_wire_bytes() {
    uint8_t request[8];
    std::memcpy(request, "LOGR", 4);
    request[4] = 0x2A;
    request[5] = 0;
    const uint16_t max_kb = 512;
    std::memcpy(request + 6, &max_kb, 2);
    CHECK(Hex(request, sizeof(request)) == "4c4f47522a000002");

    uint8_t chunk[14];
    std::memcpy(chunk, "CLOG", 4);
    chunk[4] = 0x2A;
    chunk[5] = 0;
    const uint16_t index = 3;
    const uint16_t count = 9;
    const uint32_t total = 0x0000ABCD;
    std::memcpy(chunk + 6, &index, 2);
    std::memcpy(chunk + 8, &count, 2);
    std::memcpy(chunk + 10, &total, 4);
    CHECK(Hex(chunk, sizeof(chunk)) == "434c4f472a0003000900cdab0000");

    uint8_t ack[8];
    std::memcpy(ack, "CLAK", 4);
    ack[4] = 0x2A;
    ack[5] = 2;
    const uint16_t next = 4;
    std::memcpy(ack + 6, &next, 2);
    CHECK(Hex(ack, sizeof(ack)) == "434c414b2a020400");

    g_passed++;
}

void test_wifi_telemetry_ring_and_events() {
    WifiTelemetryTracker t;

    // Band classification
    CHECK(std::strcmp(WifiTelemetryTracker::BandLabel(6155), "6G") == 0);
    CHECK(std::strcmp(WifiTelemetryTracker::BandLabel(5180), "5G") == 0);
    CHECK(std::strcmp(WifiTelemetryTracker::BandLabel(2437), "2.4G") == 0);

    // Invalid RSSI (-127) must be dropped without poisoning RSSI state or firing events.
    auto ev0 = t.RecordSample(1000.0, 5180, 1200, -127, -1, -1);
    CHECK(!ev0.fade && !ev0.roam && !ev0.rate_drop);
    auto s0 = t.ConsumeWindowSummary(0.0);
    CHECK(s0.samples == 0);
    CHECK(!WifiTelemetryTracker::IsValidRssi(s0.rssi_last));
    CHECK(s0.freq_mhz == 5180 && s0.link_mbps == 1200);

    // Valid baseline sample
    auto ev1 = t.RecordSample(2000.0, 5180, 1200, -50, 1150, 1100);
    CHECK(!ev1.fade && !ev1.roam && !ev1.rate_drop);

    // Drop of 6 dB to -56 is still above -60 dBm -> no fade event.
    auto ev2 = t.RecordSample(2500.0, 5180, 1200, -56, 1150, 1100);
    CHECK(!ev2.fade);

    // Drop of 8 dB to -64 dBm (<= -60 dBm) -> fade event fires!
    auto ev3 = t.RecordSample(3000.0, 5180, 1200, -64, 1150, 1100);
    CHECK(ev3.fade && ev3.fade_prev_rssi == -56 && ev3.fade_new_rssi == -64);
    CHECK_NEAR(ev3.fade_dt_s, 0.5, 1e-6);

    // Another big drop within 5 s cooldown -> suppressed.
    auto ev4 = t.RecordSample(4000.0, 5180, 1200, -72, 1150, 1100);
    CHECK(!ev4.fade);

    // Roam (freq change) + >=25% rate drop (1200 -> 866)
    auto ev5 = t.RecordSample(4500.0, 5260, 866, -70, 800, 750);
    CHECK(ev5.roam && ev5.roam_prev_freq == 5180 && ev5.roam_new_freq == 5260);
    CHECK(ev5.rate_drop && ev5.rate_prev_mbps == 1200 && ev5.rate_new_mbps == 866);
    CHECK(ev5.rate_rssi == -70);

    // Window summary reflects samples since 2000 ms and resets event counts on consume.
    auto s1 = t.ConsumeWindowSummary(2000.0);
    CHECK(s1.samples == 5);
    CHECK(s1.rssi_last == -70 && s1.rssi_min == -72 && s1.rssi_max == -50);
    CHECK(s1.freq_mhz == 5260 && s1.link_mbps == 866 && s1.rx_mbps == 800 && s1.tx_mbps == 750);
    CHECK(s1.fade_events == 1 && s1.roam_events == 1 && s1.rate_drop_events == 1);

    auto s2 = t.ConsumeWindowSummary(5000.0);
    CHECK(s2.samples == 0 && s2.fade_events == 0 && s2.roam_events == 0 && s2.rate_drop_events == 0);
    CHECK(s2.rssi_last == -70 && s2.rssi_min == -70 && s2.rssi_max == -70);

    // Cooldown expiry (> 5 s after 3000 ms) allows a fresh fade event.
    t.RecordSample(8100.0, 5260, 866, -54, 800, 750);
    auto ev6 = t.RecordSample(8600.0, 5260, 866, -63, 800, 750);
    CHECK(ev6.fade);

    // HostLagTracker (SO_TIMESTAMPNS host-lag percentiles, >2 ms counter, anomalies, reset).
    HostLagTracker hl;
    for (int i = 0; i < 18; ++i) hl.Record(true, 200000LL);   // 200 us -> edge 250
    hl.Record(true, 3500000LL);                               // 3500 us -> edge 4000 (>2ms)
    hl.Record(true, -5000LL);                                 // negative -> anomaly
    hl.Record(false, 0LL);                                    // missing kts
    auto hs = hl.ConsumeWindow();
    CHECK(hs.total_pkts == 21);
    CHECK(hs.kts_pkts == 19);
    CHECK(hs.gt2ms_pkts == 1);
    CHECK(hs.anomalies == 1);
    CHECK(hs.p50_us == 250);
    CHECK(hs.p95_us == 250 || hs.p95_us == 4000);
    CHECK(hs.max_us == 3500);
    auto hs_empty = hl.ConsumeWindow();
    CHECK(hs_empty.total_pkts == 0 && hs_empty.kts_pkts == 0 && hs_empty.max_us == 0);

    g_passed++;
}

void test_replay_window() {
    pyrolinkvr::ReplayWindow rw;
    CHECK(!rw.IsReplay(0));
    rw.Commit(0);
    CHECK(rw.IsReplay(0));

    CHECK(!rw.IsReplay(10));
    rw.Commit(10);
    CHECK(!rw.IsReplay(5));
    rw.Commit(5);
    CHECK(rw.IsReplay(5));

    CHECK(!rw.IsReplay(70));
    rw.Commit(70);
    CHECK(rw.IsReplay(0)); // delta >= 64 -> stale
    rw.Reset();
    CHECK(!rw.IsReplay(0));
    g_passed++;
}

} // namespace

static void test_idn1_keypair_and_trailer() {
    uint8_t pk[32]{}, sk[64]{};
    const std::string tmp_path = "test_identity_tmp.ed25519";
    assert(pyrolinkvr::LoadOrCreateIdentityKeypair(tmp_path, pk, sk));
    uint8_t pk2[32]{}, sk2[64]{};
    assert(pyrolinkvr::LoadOrCreateIdentityKeypair(tmp_path, pk2, sk2));
    assert(std::memcmp(pk, pk2, 32) == 0);
    std::remove(tmp_path.c_str());

    uint8_t eph_pk[32]{};
    for (int i = 0; i < 32; ++i) eph_pk[i] = static_cast<uint8_t>(i + 1);
    std::vector<uint8_t> buf;
    pyrolinkvr::AppendIdn1Trailer(buf, eph_pk, pk, sk);
    assert(buf.size() == static_cast<size_t>(pyrolinkvr::kHandshakeIdn1Extra));
    assert(buf[0] == 'I' && buf[1] == 'D' && buf[2] == 'N' && buf[3] == '1');
    assert(std::memcmp(buf.data() + 4, pk, 32) == 0);
    ++g_passed;
}

static void test_framed_tcp_socket_loopback() {
#ifdef _WIN32
    WSADATA wsa{};
    CHECK(WSAStartup(MAKEWORD(2, 2), &wsa) == 0);
    SOCKET listen_fd = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    CHECK(listen_fd != INVALID_SOCKET);
    auto close_raw = [](SOCKET s) { ::closesocket(s); };
#else
    int listen_fd = ::socket(AF_INET, SOCK_STREAM, 0);
    CHECK(listen_fd >= 0);
    auto close_raw = [](int s) { ::close(s); };
#endif
    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port = 0;
    CHECK(::bind(listen_fd, reinterpret_cast<const sockaddr*>(&addr), sizeof(addr)) == 0);
    CHECK(::listen(listen_fd, 1) == 0);

    sockaddr_in bound{};
#ifdef _WIN32
    int bound_len = sizeof(bound);
#else
    socklen_t bound_len = sizeof(bound);
#endif
    CHECK(::getsockname(listen_fd, reinterpret_cast<sockaddr*>(&bound), &bound_len) == 0);
    const int port = ntohs(bound.sin_port);
    CHECK(port > 0);

    // Server thread: accept, echo 3 framed datagrams back, then close cleanly.
    std::thread srv([&]() {
        auto acc = ::accept(listen_fd, nullptr, nullptr);
#ifdef _WIN32
        if (acc == INVALID_SOCKET) return;
#else
        if (acc < 0) return;
#endif
        auto read_exact = [&](uint8_t* dst, size_t n) -> bool {
            size_t off = 0;
            while (off < n) {
                auto r = ::recv(acc, reinterpret_cast<char*>(dst + off), static_cast<int>(n - off), 0);
                if (r <= 0) return false;
                off += static_cast<size_t>(r);
            }
            return true;
        };
        auto write_all = [&](const uint8_t* src, size_t n) -> bool {
            size_t off = 0;
            while (off < n) {
                auto r = ::send(acc, reinterpret_cast<const char*>(src + off), static_cast<int>(n - off), 0);
                if (r <= 0) return false;
                off += static_cast<size_t>(r);
            }
            return true;
        };
        std::vector<uint8_t> buf(2048);
        for (int i = 0; i < 3; ++i) {
            uint8_t hdr[2]{};
            if (!read_exact(hdr, 2)) break;
            size_t len = static_cast<size_t>(hdr[0]) | (static_cast<size_t>(hdr[1]) << 8);
            if (!read_exact(buf.data(), len)) break;
            if (!write_all(hdr, 2) || !write_all(buf.data(), len)) break;
        }
        close_raw(acc);
    });

    pyrolinkvr::FramedTcpSocket client;
    CHECK(client.Connect("127.0.0.1", static_cast<uint16_t>(port), 2000));
    CHECK(client.IsOpen());

    const size_t sizes[3] = {12, 512, 1436};
    std::vector<uint8_t> rx(2048);
    for (int i = 0; i < 3; ++i) {
        std::vector<uint8_t> tx(sizes[i]);
        for (size_t j = 0; j < tx.size(); ++j) tx[j] = static_cast<uint8_t>((i * 37 + j) & 0xFF);
        CHECK(client.SendDatagram(tx.data(), tx.size()));
        const int n = client.RecvDatagram(rx.data(), rx.size(), 2000);
        CHECK(n == static_cast<int>(tx.size()));
        CHECK(std::memcmp(tx.data(), rx.data(), tx.size()) == 0);
    }

    // Peer closes after 3 echoed datagrams -> RecvDatagram must return -1.
    const int eof_r = client.RecvDatagram(rx.data(), rx.size(), 2000);
    CHECK(eof_r == -1);
    CHECK(!client.IsOpen());

    srv.join();
    close_raw(listen_fd);
#ifdef _WIN32
    WSACleanup();
#endif
    ++g_passed;
}

static void test_gaze_sanitization_and_steam_frame_traits() {
    // 1. Identity quaternion (looking straight ahead along -Z) -> valid and unit.
    float x = 0.0f, y = 0.0f, z = 0.0f, w = 1.0f;
    CHECK(SanitizeGazeQuaternion(x, y, z, w));
    CHECK_NEAR(x, 0.0f, 1e-6f);
    CHECK_NEAR(w, 1.0f, 1e-6f);

    // 2. Unnormalized valid small gaze yaw (~20 deg) -> normalized and accepted.
    x = 0.0f; y = 0.347296f; z = 0.0f; w = 1.969616f; // 2x scaled unit quat
    CHECK(SanitizeGazeQuaternion(x, y, z, w));
    CHECK_NEAR(x * x + y * y + z * z + w * w, 1.0f, 1e-5f);

    // 3. Zero / degenerate quaternion -> rejected.
    x = 0.0f; y = 0.0f; z = 0.0f; w = 0.0f;
    CHECK(!SanitizeGazeQuaternion(x, y, z, w));

    // 4. NaN quaternion -> rejected.
    x = std::numeric_limits<float>::quiet_NaN(); y = 0.0f; z = 0.0f; w = 1.0f;
    CHECK(!SanitizeGazeQuaternion(x, y, z, w));

    // 5. 90-deg sideways quaternion (fz == 0 >= -0.1) -> rejected.
    x = 0.0f; y = 0.70710678f; z = 0.0f; w = 0.70710678f;
    CHECK(!SanitizeGazeQuaternion(x, y, z, w));

    // 6. 180-deg flipped quaternion (looking backward along +Z) -> rejected.
    x = 0.0f; y = 1.0f; z = 0.0f; w = 0.0f;
    CHECK(!SanitizeGazeQuaternion(x, y, z, w));

    // 7. DeviceTraits: SteamFrame disables dual-projection focus layer; Quest 3 and PFDM MR keep it enabled.
    const DeviceTraits sf = DetectDeviceTraits("Valve", "Steam Frame", "lepton", "", "SteamVR", "Steam Frame");
    CHECK(sf.controller_family == "SteamFrame");
    CHECK(!sf.allow_focus_layer);
    CHECK(sf.prefer_ext_eye_gaze);

    const DeviceTraits q3 = DetectDeviceTraits("Meta", "Quest 3", "eureka", "", "Meta", "Meta Quest 3");
    CHECK(q3.allow_focus_layer);

    const DeviceTraits pfdm = DetectDeviceTraits("Play For Dream", "PFDM MR", "yvr_d3", "", "YVR XR Runtime", "YVR YVR3");
    CHECK(pfdm.allow_focus_layer);

    // 8. SteamVR/OpenXR : cv system name matches SteamFrame even without manufacturer/model strings.
    const DeviceTraits sf_cv = DetectDeviceTraits("", "", "", "", "SteamVR/OpenXR", "SteamVR/OpenXR : cv");
    CHECK(sf_cv.controller_family == "SteamFrame");
    CHECK(!sf_cv.allow_focus_layer);
    CHECK(sf_cv.prefer_ext_eye_gaze);
    CHECK(sf_cv.prefer_valve_frame_controller);
    CHECK(sf_cv.swapchain_floor_w == 2160 && sf_cv.swapchain_floor_h == 2160);

    // 9. IsSteamFrameModelString handles Valve/Deckard and shipping SM8650 4slam 2et device-tree strings.
    CHECK(IsSteamFrameModelString("Valve Deckard"));
    CHECK(IsSteamFrameModelString("Steam Frame"));
    CHECK(IsSteamFrameModelString("SM8650 MP rev1 4slam 2et"));
    CHECK(IsSteamFrameModelString(std::string("SM8650 MP rev1 4slam 2et\0ignored", 32)));
    CHECK(!IsSteamFrameModelString("SM8650 QRD"));
    CHECK(!IsSteamFrameModelString("Meta Quest 3"));
    CHECK(!IsSteamFrameModelString(""));

    const DeviceTraits sf_dt = DetectDeviceTraits("", "SM8650 MP rev1 4slam 2et", "", "", "", "");
    CHECK(sf_dt.controller_family == "SteamFrame");
    CHECK(!sf_dt.allow_focus_layer);
    CHECK(sf_dt.prefer_ext_eye_gaze);
    CHECK(sf_dt.prefer_valve_frame_controller);

    // 10. Capacitive touch bits are distinct from click bits.
    CHECK((kPrimaryTouch & kPrimaryClick) == 0);
    CHECK((kSecondaryTouch & kSecondaryClick) == 0);
    CHECK(kPrimaryTouch != kSecondaryTouch);

    ++g_passed;
}

static void test_linux_settings_atomic_roundtrip() {
    const std::filesystem::path tmp_dir = std::filesystem::temp_directory_path() / "pyrolinkvr_test_linux_settings";
    std::error_code ec;
    std::filesystem::remove_all(tmp_dir, ec);
    std::filesystem::create_directories(tmp_dir, ec);
    CHECK(!ec);

    LinuxSettings s1{};
    s1.last_host_ip = "192.168.1.42";
    s1.disable_vortex_animation = true;
    s1.req_height = 2160;
    s1.req_refresh_hz = 120;
    s1.floor_cm = 175;
    CHECK(SaveLinuxSettings(tmp_dir.string(), s1));
    CHECK(std::filesystem::exists(tmp_dir / "settings.ini"));
    CHECK(!std::filesystem::exists(tmp_dir / "settings.ini.tmp"));

    const LinuxSettings loaded1 = LoadLinuxSettings(tmp_dir.string());
    CHECK(loaded1.last_host_ip == "192.168.1.42");
    CHECK(loaded1.disable_vortex_animation == true);
    CHECK(loaded1.req_height == 2160);
    CHECK(loaded1.req_refresh_hz == 120);
    CHECK(loaded1.floor_cm == 175);

    // Atomic overwrite with new values including custom resolution fields
    LinuxSettings s2 = s1;
    s2.last_host_ip = "10.0.0.5";
    s2.resolution_is_custom = true;
    s2.custom_resolution_height = 5824;
    s2.req_height = 5824;
    s2.req_refresh_hz = 144;
    s2.floor_cm = 0;
    CHECK(SaveLinuxSettings(tmp_dir.string(), s2));
    CHECK(!std::filesystem::exists(tmp_dir / "settings.ini.tmp"));

    const LinuxSettings loaded2 = LoadLinuxSettings(tmp_dir.string());
    CHECK(loaded2.last_host_ip == "10.0.0.5");
    CHECK(loaded2.resolution_is_custom == true);
    CHECK(loaded2.custom_resolution_height == 5824);
    CHECK(loaded2.req_height == 5824);
    CHECK(loaded2.req_refresh_hz == 144);
    CHECK(loaded2.floor_cm == 0);
    CHECK(ClampCustomResolutionHeight(1000) == 1440);
    CHECK(ClampCustomResolutionHeight(6400) == 5888);

    std::filesystem::remove_all(tmp_dir, ec);
    ++g_passed;
}

void test_valve_hand_skeleton_reference() {
    auto verify_hand = [](const std::array<vr::VRBoneTransform_t, 31>& ref, bool is_right) {
        for (int i = 0; i < 31; ++i) {
            const auto& b = ref[i];
            for (int k = 0; k < 4; ++k) CHECK(std::isfinite(b.position.v[k]));
            CHECK_NEAR(b.position.v[3], 1.0f, 1e-6f);
            CHECK(std::isfinite(b.orientation.w) && std::isfinite(b.orientation.x) &&
                  std::isfinite(b.orientation.y) && std::isfinite(b.orientation.z));
            const float norm2 = b.orientation.w * b.orientation.w + b.orientation.x * b.orientation.x +
                                b.orientation.y * b.orientation.y + b.orientation.z * b.orientation.z;
            CHECK_NEAR(norm2, 1.0f, 1e-4f);
        }
        // Valve OpenVR convention: Left hand phalanges extend along +X, Right hand along -X,
        // and both hands curl inward with positive +Z flexion.
        const float expected_sign = is_right ? -1.0f : 1.0f;
        for (int idx : {3, 4, 5, 7, 8, 9, 10, 12, 13, 14, 15, 17, 18, 19, 20, 22, 23, 24, 25}) {
            CHECK(ref[idx].position.v[0] * expected_sign > 0.01f);
        }
        for (int idx : {3, 4, 7, 8, 9, 12, 13, 14, 17, 18, 19, 22, 23, 24}) {
            CHECK(ref[idx].orientation.z > 0.0f && ref[idx].orientation.w > 0.0f);
        }
        // Aux bones 26..30 must sit at finite positive Z distal reach (~8..16 cm) with symmetric X.
        for (int f = 0; f < 5; ++f) {
            CHECK(ref[26 + f].position.v[2] > 0.05f && ref[26 + f].position.v[2] < 0.25f);
        }
    };
    verify_hand(kValveHandRestLeft, false);
    verify_hand(kValveHandRestRight, true);
    // Left and right aux positions must mirror across X.
    for (int f = 0; f < 5; ++f) {
        CHECK_NEAR(kValveHandRestLeft[26 + f].position.v[0], -kValveHandRestRight[26 + f].position.v[0], 1e-4f);
        CHECK_NEAR(kValveHandRestLeft[26 + f].position.v[1],  kValveHandRestRight[26 + f].position.v[1], 1e-4f);
        CHECK_NEAR(kValveHandRestLeft[26 + f].position.v[2],  kValveHandRestRight[26 + f].position.v[2], 1e-4f);
    }
    ++g_passed;
}

void test_version_normalization_and_ver1_handshake() {
    CHECK(NormalizeVersionString("0.106") == "0.106");
    CHECK(NormalizeVersionString("v0.106") == "0.106");
    CHECK(NormalizeVersionString("V0.106") == "0.106");
    CHECK(NormalizeVersionString("  0.106+abc123 \r\n") == "0.106");
    CHECK(NormalizeVersionString("v0.107+dirty") == "0.107");
    CHECK(NormalizeVersionString("0.106") != NormalizeVersionString("0.107"));
    CHECK(NormalizeVersionString("   ").empty());

    // Verify HostReply with optional 'VER1' trailer round-trips cleanly.
    uint8_t pk[kKeySize]{};
    for (int i = 0; i < kKeySize; ++i) pk[i] = static_cast<uint8_t>(i + 1);
    std::vector<uint8_t> reply(kHandshakeSize + kHandshakeFoveatedExtra, 0);
    WriteHandshake(reply.data(), kRoleHostReply, pk, 2880, 1440, kLayoutFoveated);
    reply[kHandshakeSize + 0] = 35;
    reply[kHandshakeSize + 1] = 35;
    reply[kHandshakeSize + 2] = 30;
    reply[kHandshakeSize + 3] = 100;
    reply[kHandshakeSize + 4] = 0x5Du;
    // Append 'VER1' + len(5) + "0.107"
    const size_t base = reply.size();
    reply.resize(base + 5 + 5);
    reply[base + 0] = 'V';
    reply[base + 1] = 'E';
    reply[base + 2] = 'R';
    reply[base + 3] = '1';
    reply[base + 4] = 5;
    std::memcpy(reply.data() + base + 5, "0.107", 5);

    uint8_t role = 0, layout = 0, fx = 0, fy = 0, pp = 0, fm = 0, flags = 0;
    uint8_t out_pk[kKeySize]{};
    int w = 0, h = 0;
    bool c444 = false;
    std::string streamer_ver;
    CHECK(ReadHandshake(reply.data(), reply.size(), role, out_pk, w, h, layout,
                        &fx, &fy, &pp, &fm, &c444, &flags, &streamer_ver));
    CHECK(role == kRoleHostReply);
    CHECK(w == 2880 && h == 1440 && layout == kLayoutFoveated);
    CHECK(fx == 35 && fy == 35 && pp == 30 && fm == 100 && c444);
    CHECK(streamer_ver == "0.107");

    // Legacy HostReply without 'VER1' trailer still parses cleanly with empty version and codec=0.
    uint8_t codec_id = 99;
    CHECK(ReadHandshake(reply.data(), base, role, out_pk, w, h, layout,
                        &fx, &fy, &pp, &fm, &c444, &flags, &streamer_ver, &codec_id));
    CHECK(streamer_ver.empty());
    CHECK(codec_id == 0);

    // HostReply with both 'VER1' and 'COD1' (HEVC=2) trailers parses cleanly.
    std::vector<uint8_t> reply_cod = reply;
    const size_t cod_off = reply_cod.size();
    reply_cod.resize(cod_off + kHostCodecTrailerSize);
    reply_cod[cod_off + 0] = 'C';
    reply_cod[cod_off + 1] = 'O';
    reply_cod[cod_off + 2] = 'D';
    reply_cod[cod_off + 3] = '1';
    reply_cod[cod_off + 4] = 2;
    codec_id = 0;
    CHECK(ReadHandshake(reply_cod.data(), reply_cod.size(), role, out_pk, w, h, layout,
                        &fx, &fy, &pp, &fm, &c444, &flags, &streamer_ver, &codec_id));
    CHECK(streamer_ver == "0.107");
    CHECK(codec_id == 2);

    // HostReply with 'COD1' only (no 'VER1') also parses cleanly.
    std::vector<uint8_t> reply_cod_only(reply.begin(), reply.begin() + (ptrdiff_t)base);
    reply_cod_only.insert(reply_cod_only.end(), {'C', 'O', 'D', '1', 1});
    codec_id = 0;
    CHECK(ReadHandshake(reply_cod_only.data(), reply_cod_only.size(), role, out_pk, w, h, layout,
                        &fx, &fy, &pp, &fm, &c444, &flags, &streamer_ver, &codec_id));
    CHECK(streamer_ver.empty());
    CHECK(codec_id == 1);

    // ClientHello with DEV1 advertises kClientCapHostVersion.
    HandshakeDeviceProfile dev{};
    std::vector<uint8_t> hello(kHandshakeSize + kHandshakeDeviceExtra, 0);
    WriteHandshakeWithDevice(hello.data(), pk, 90, 2000, dev);
    CHECK((hello[kHandshakeSize + 6] & kClientCapHostVersion) != 0);
    CHECK((hello[kHandshakeSize + 6] & kClientCapHeaderYCoCg) != 0);
    CHECK((hello[kHandshakeSize + 6] & kClientCapLogQuantCompact1) != 0);
    CHECK((hello[kHandshakeSize + 6] & kClientCapWiredEthernet) == 0);
    CHECK((hello[kHandshakeSize + 7] & kClientCap2HybridFocusYCoCg) != 0);
    CHECK((hello[kHandshakeSize + 7] & kClientCap2HybridSkipFrames) != 0);

    dev.is_wired_ethernet = true;
    WriteHandshakeWithDevice(hello.data(), pk, 90, 2000, dev);
    CHECK((hello[kHandshakeSize + 6] & kClientCapWiredEthernet) != 0);

    ++g_passed;
}

static void test_steam_frame_crypto_and_refresh_policy() {
    // 1. Guarantees libsodium AES-256-GCM is available.
    CHECK(sodium_init() >= 0);
    CHECK(crypto_aead_aes256gcm_is_available() == 1);

    // 2. Guarantees crypto/decryption failures never show a misleading "check PC firewall" message.
    const auto e1 = pyrolinkvr::FormatNoVideoTimeoutError(false, 0, 0, 0);
    CHECK(e1.find("AES-256-GCM") != std::string::npos);
    CHECK(e1.find("firewall") == std::string::npos);

    const auto e2 = pyrolinkvr::FormatNoVideoTimeoutError(true, 155175, 0, 26);
    CHECK(e2.find("decryption") != std::string::npos);
    CHECK(e2.find("not a firewall") != std::string::npos);

    const auto e3 = pyrolinkvr::FormatNoVideoTimeoutError(true, 0, 0, 0);
    CHECK(e3.find("firewall") != std::string::npos);

    // 3. Guarantees Steam Frame never downgrades 144/120/90 Hz down to 72 Hz.
    const auto d1 = pyrolinkvr::DecideDisplayRefreshRateRequest(true, {72.0f}, 144.0f, 144.0f);
    CHECK(!d1.should_call_xr);

    const auto d2 = pyrolinkvr::DecideDisplayRefreshRateRequest(true, {72.0f}, 72.0f, 72.0f);
    CHECK(d2.should_call_xr && std::fabs(d2.target_hz - 72.0f) < 0.1f);

    const auto d3 = pyrolinkvr::DecideDisplayRefreshRateRequest(false, {72.0f, 90.0f, 120.0f}, 144.0f, 90.0f);
    CHECK(d3.should_call_xr && std::fabs(d3.target_hz - 120.0f) < 0.1f);

    // 3b. Dynamic OpenXR refresh-rate normalization & lobby choice policy (PFD MR, 207 Hz, Steam Frame).
    const auto norm_pfd = pyrolinkvr::NormalizeSupportedRefreshRates({90.0f, 72.0f, 80.0f, 80.04f, 0.0f, 300.0f});
    CHECK(norm_pfd == std::vector<int>({72, 80, 90}));
    const auto lobby_pfd = pyrolinkvr::BuildLobbyRefreshRateOptions(false, norm_pfd, 80);
    CHECK(lobby_pfd == std::vector<int>({72, 80, 90})); // 120 Hz hidden on PFD MR
    const auto norm_hi = pyrolinkvr::NormalizeSupportedRefreshRates({72.0f, 90.0f, 120.0f, 144.0f, 180.0f, 200.0f, 207.0f});
    CHECK(norm_hi == std::vector<int>({72, 90, 120, 144, 180, 200, 207}));
    const auto lobby_hi = pyrolinkvr::BuildLobbyRefreshRateOptions(false, norm_hi, 207);
    CHECK(lobby_hi == std::vector<int>({72, 90, 120, 144, 180, 200, 207}));
    const auto lobby_sf = pyrolinkvr::BuildLobbyRefreshRateOptions(true, {72}, 144);
    CHECK(lobby_sf == std::vector<int>({72, 90, 120, 144})); // Steam Frame [72]-only quirk falls back safely
    const auto lobby_sf_72 = pyrolinkvr::BuildLobbyRefreshRateOptions(true, {72}, 72);
    CHECK(lobby_sf_72 == std::vector<int>({72, 90, 120, 144})); // Starting at 72 Hz must not hide 90/120/144
    const auto lobby_sf_drm = pyrolinkvr::BuildLobbyRefreshRateOptions(true, {72}, 72, {72, 80, 90, 120, 144, 180});
    CHECK(lobby_sf_drm == std::vector<int>({72, 80, 90, 120, 144, 180})); // DRM modes override [72] stub
    const auto lobby_sf_xr = pyrolinkvr::BuildLobbyRefreshRateOptions(true, {72, 90, 120}, 90, {72, 90, 120, 144});
    CHECK(lobby_sf_xr == std::vector<int>({72, 90, 120})); // Real multi-rate OpenXR enumeration takes priority
    const auto lobby_empty = pyrolinkvr::BuildLobbyRefreshRateOptions(false, {}, 207);
    CHECK(lobby_empty == std::vector<int>({72, 80, 90, 120, 207}));
    // Steam Frame /sys/class/drm/*/modes dual-eye "2*" parser extracts eye width and sorted Hz.
    {
        uint32_t drm_w = 0;
        std::vector<int> drm_hz;
        const std::string sample_modes =
            "1920x1080_60\n"
            "2*2160x2160_144\n"
            "2*2160x2160_120\n"
            "2*2160x2160_90\n"
            "2*2160x2160_72\n"
            "2*2160x2160@180\r\n"
            "2*2160x2160_72\n"
            "2*2160x2160_300\n"
            "2*2160x2160_24\n";
        pyrolinkvr::ParseSteamFrameDrmModes(sample_modes, drm_w, drm_hz);
        CHECK(drm_w == 2160u);
        CHECK(drm_hz == std::vector<int>({72, 90, 120, 144, 180}));
    }
    // SteamVR driver client_request.txt parser accepts 120, 207, and 240 Hz (and rejects >240).
    {
        pyrolinkvr::bridge::Config cfg{};
        pyrolinkvr::bridge::apply_client_request(cfg, 3292, 120, 4032);
        CHECK(cfg.fps == 120 && cfg.height == 3292 && cfg.requested_height == 4032u);
        pyrolinkvr::bridge::apply_client_request(cfg, 3292, 207, 4032);
        CHECK(cfg.fps == 207);
        pyrolinkvr::bridge::apply_client_request(cfg, 3292, 240, 4032);
        CHECK(cfg.fps == 240);
        pyrolinkvr::bridge::apply_client_request(cfg, 3292, 300, 4032);
        CHECK(cfg.fps == 240); // Out-of-range req_hz leaves previous valid fps untouched
    }
    // Steam Frame / Deckard model & device fallback when controller_family is empty.
    {
        pyrolinkvr::bridge::DeviceProfileHint sf_mdl{};
        sf_mdl.model = "Steam Frame";
        CHECK(pyrolinkvr::bridge::select_device_specs(sf_mdl, false).family == pyrolinkvr::bridge::ControllerFamily::SteamFrame);
        pyrolinkvr::bridge::DeviceProfileHint sf_dev{};
        sf_dev.device = "deckard";
        CHECK(pyrolinkvr::bridge::select_device_specs(sf_dev, false).family == pyrolinkvr::bridge::ControllerFamily::SteamFrame);
    }
    // Linux Wi-Fi 6E/7 unsigned SIOCGIWRATE (>2147 Mbps) & system-battery supply filter.
    {
        CHECK(pyrolinkvr::linux_platform::DecodeWirelessLinkRateMbps(0) == 0);
        CHECK(pyrolinkvr::linux_platform::DecodeWirelessLinkRateMbps(1201000000) == 1201);
        CHECK(pyrolinkvr::linux_platform::DecodeWirelessLinkRateMbps(static_cast<int32_t>(2402000000u)) == 2402);
        CHECK(pyrolinkvr::linux_platform::DecodeWirelessLinkRateMbps(static_cast<int32_t>(2882000000u)) == 2882);
        CHECK(pyrolinkvr::linux_platform::IsSystemBatterySupply("BAT0", "System"));
        CHECK(pyrolinkvr::linux_platform::IsSystemBatterySupply("qcom-battmgr-bat", ""));
        CHECK(!pyrolinkvr::linux_platform::IsSystemBatterySupply("hid-00:11-battery", "Device"));
        CHECK(!pyrolinkvr::linux_platform::IsSystemBatterySupply("frame_controller_left", ""));
        CHECK(!pyrolinkvr::linux_platform::IsSystemBatterySupply("bt_right_bat", ""));
    }

    // 4. Verify Steam Frame FOV micro-jitter damping.
    const pyrolinkvr::FovAngles base{-0.85f, 0.85f, 0.80f, -0.80f};
    const pyrolinkvr::FovAngles jitter{-0.8508f, 0.8509f, 0.7992f, -0.8005f};
    const pyrolinkvr::FovAngles real_ipd_change{-0.87f, 0.83f, 0.80f, -0.80f};
    const auto s1 = pyrolinkvr::StabilizeSteamFrameFov(base, true, jitter);
    CHECK(s1.left == base.left && s1.right == base.right);
    const auto s2 = pyrolinkvr::StabilizeSteamFrameFov(base, true, real_ipd_change);
    CHECK(s2.left == real_ipd_change.left && s2.right == real_ipd_change.right);

    // 5. Verify FormatNoVideoTimeoutError is 100% pure ASCII.
    for (const auto& s : {
        pyrolinkvr::FormatNoVideoTimeoutError(false, 0, 0, 0),
        pyrolinkvr::FormatNoVideoTimeoutError(true, 100, 0, 10),
        pyrolinkvr::FormatNoVideoTimeoutError(true, 0, 0, 10),
        pyrolinkvr::FormatNoVideoTimeoutError(true, 0, 0, 0),
    }) {
        for (unsigned char c : s) {
            CHECK(c >= 32 && c <= 126);
        }
    }

    // 6. Verify ResolveVrCmdFromRuntimeJson handles relative library_path.
    const std::string rt_json = R"({"runtime":{"library_path":"./bin/linuxarm64/libsteamxr.so"}})";
    const auto vrcmd_path = pyrolinkvr::ResolveVrCmdFromRuntimeJson("/opt/steamvr/steamxr_linuxarm64.json", rt_json);
    CHECK(vrcmd_path.find("/opt/steamvr/bin/linuxarm64/vrcmd") != std::string::npos);

    ++g_passed;
}

void test_aes_precomputed_state_and_huds_wire() {
    // 1. Verify SessionKeys precomputed state buffers are 16-byte aligned and clear cleanly.
    SessionKeys sk{};
    CHECK((reinterpret_cast<uintptr_t>(sk.send_state_.data()) % 16) == 0);
    CHECK((reinterpret_cast<uintptr_t>(sk.recv_state_.data()) % 16) == 0);
    sk.send_state_[0] = 0xAA;
    sk.recv_state_[0] = 0xBB;
    sk.send_state_ready_ = true;
    sk.recv_state_ready_ = true;
    sk.ClearCryptoStates();
    CHECK(!sk.send_state_ready_);
    CHECK(!sk.recv_state_ready_);
    CHECK(sk.send_state_[0] == 0);
    CHECK(sk.recv_state_[0] == 0);

    // 2. Verify HUDS 6-byte wire format via production HudController::EncodeHudStatePacket.
    uint8_t pkt_on[6]{};
    HudController::EncodeHudStatePacket(true, 7, pkt_on);
    CHECK(pkt_on[0] == 0x48 && pkt_on[1] == 0x55 && pkt_on[2] == 0x44 && pkt_on[3] == 0x53);
    CHECK(pkt_on[4] == 1 && pkt_on[5] == 7);

    // 3. Verify production UpdateAdaptivePerfTier state machine transitions.
    PerfLevelState ps{};
    CHECK(UpdateAdaptivePerfTier(ps, false, 0.0, 12.5, false, 1000) == PerfTier::LobbyLow);
    CHECK(UpdateAdaptivePerfTier(ps, true, 3.0, 12.5, false, 1100) == PerfTier::StreamNormal);
    CHECK(UpdateAdaptivePerfTier(ps, true, 8.0, 12.5, false, 1200) == PerfTier::StreamBoost);
    CHECK(UpdateAdaptivePerfTier(ps, true, 2.5, 12.5, false, 3000) == PerfTier::StreamBoost);
    CHECK(UpdateAdaptivePerfTier(ps, true, 2.5, 12.5, false, 6300) == PerfTier::StreamNormal);
    CHECK(UpdateAdaptivePerfTier(ps, true, 2.0, 12.5, true, 6400) == PerfTier::StreamBoost);
    CHECK(UpdateAdaptivePerfTier(ps, false, 0.0, 12.5, false, 6500) == PerfTier::LobbyLow);

    ++g_passed;
}

static void test_key_epoch_rotation_and_replay_window() {
    using namespace pyrolinkvr;

    // 1. EpochReplayWindow accepts clean epoch transitions, delayed epoch E-1 tails,
    //    and rejects replays in both current and previous epochs as well as ancient epochs.
    EpochReplayWindow rw;
    CHECK(rw.TryAccept(0, 1));
    CHECK(rw.TryAccept(0, 2));
    CHECK(!rw.TryAccept(0, 2));      // duplicate in epoch 0
    CHECK(rw.TryAccept(1, 1));       // advance to epoch 1 (seq resets to 1)
    CHECK(rw.curr_epoch() == 1);
    CHECK(rw.TryAccept(0, 3));       // delayed tail packet from epoch 0 still accepted
    CHECK(!rw.TryAccept(0, 3));      // replay of delayed tail rejected
    CHECK(!rw.TryAccept(0, 1));      // already-seen epoch 0 seq rejected
    CHECK(rw.TryAccept(2, 1));       // advance to epoch 2
    CHECK(rw.curr_epoch() == 2);
    CHECK(!rw.TryAccept(0, 4));      // epoch E-2 rejected
    CHECK(!rw.TryAccept(4, 1));      // skipped epoch E+2 rejected

    // 2. ProtectDatagramWithEpoch rotates send_epoch_, resets per-channel sequences,
    //    and toggles kFlagKeyEpoch on wire header bytes.
    SessionKeys sk{};
    sk.rotation_threshold_ = 3;
    sk.InitEpochState();
    CHECK(sk.send_epoch_ == 0);
    CHECK(sk.recv_next_.valid && sk.recv_next_.epoch == 1);

    uint8_t payload[8] = {1, 2, 3, 4, 5, 6, 7, 8};
    uint8_t wire[kDatagramHeaderSize + sizeof(payload) + kTagSize]{};
    for (uint32_t expected_seq = 1; expected_seq <= 3; ++expected_seq) {
        DatagramHeader h{};
        h.version = kProtocolVersion;
        h.channel = Channel::Video;
        h.session_id = kSessionId;
        ProtectDatagramWithEpoch(sk, h, payload, sizeof(payload), wire);
        CHECK(sk.send_epoch_ == 0);
        CHECK(h.sequence == expected_seq);
        CHECK((h.flags & kFlagKeyEpoch) == 0);
        DatagramHeader parsed{};
        CHECK(DatagramHeader::TryRead(wire, sizeof(wire), parsed));
        CHECK(parsed.sequence == expected_seq && (parsed.flags & kFlagKeyEpoch) == 0);
    }

    // 4th packet crosses threshold 3 -> epoch 1, sequence resets to 1, kFlagKeyEpoch set.
    {
        DatagramHeader h{};
        h.version = kProtocolVersion;
        h.channel = Channel::Video;
        h.session_id = kSessionId;
        ProtectDatagramWithEpoch(sk, h, payload, sizeof(payload), wire);
        CHECK(sk.send_epoch_ == 1);
        CHECK(h.sequence == 1);
        CHECK((h.flags & kFlagKeyEpoch) != 0);
        DatagramHeader parsed{};
        CHECK(DatagramHeader::TryRead(wire, sizeof(wire), parsed));
        CHECK(parsed.sequence == 1 && (parsed.flags & kFlagKeyEpoch) != 0);
    }

    // ClearCryptoStates wipes epoch keys and resets epochs.
    sk.ClearCryptoStates();
    CHECK(sk.send_epoch_ == 0 && sk.recv_epoch_ == 0);
    CHECK(!sk.recv_next_.valid && !sk.recv_prev_.valid);

    ++g_passed;
}

static void test_framed_tcp_partial_chunk_nonblocking() {
#ifdef _WIN32
    WSADATA wsa{};
    CHECK(WSAStartup(MAKEWORD(2, 2), &wsa) == 0);
    SOCKET listen_fd = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    CHECK(listen_fd != INVALID_SOCKET);
    auto close_raw = [](SOCKET s) { ::closesocket(s); };
    auto send_raw = [](SOCKET s, const uint8_t* p, int n) { return ::send(s, reinterpret_cast<const char*>(p), n, 0); };
#else
    int listen_fd = ::socket(AF_INET, SOCK_STREAM, 0);
    CHECK(listen_fd >= 0);
    auto close_raw = [](int s) { ::close(s); };
    auto send_raw = [](int s, const uint8_t* p, int n) { return static_cast<int>(::send(s, p, n, 0)); };
#endif
    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port = 0;
    CHECK(::bind(listen_fd, reinterpret_cast<const sockaddr*>(&addr), sizeof(addr)) == 0);
    CHECK(::listen(listen_fd, 1) == 0);

    sockaddr_in bound{};
#ifdef _WIN32
    int blen = sizeof(bound);
#else
    socklen_t blen = sizeof(bound);
#endif
    CHECK(::getsockname(listen_fd, reinterpret_cast<sockaddr*>(&bound), &blen) == 0);
    const uint16_t port = ntohs(bound.sin_port);

    FramedTcpSocket client;
    CHECK(client.Connect("127.0.0.1", port, 2000));
    auto server_fd = ::accept(listen_fd, nullptr, nullptr);
    close_raw(listen_fd);

    const uint8_t payload[6] = {0x11, 0x22, 0x33, 0x44, 0x55, 0x66};
    const uint8_t framed[8] = {6, 0, payload[0], payload[1], payload[2], payload[3], payload[4], payload[5]};
    uint8_t out[64]{};

    // 1. Only first byte of 2-byte length header -> must return 0 immediately (non-blocking).
    CHECK(send_raw(server_fd, framed, 1) == 1);
    CHECK(client.RecvDatagram(out, sizeof(out), 0) == 0);

    // 2. Second header byte + first half of payload -> must return 0 immediately,
    //    HasBufferedData() == true, and HasCompleteFrame() == false (no busy-spin).
    CHECK(send_raw(server_fd, framed + 1, 4) == 4);
    CHECK(client.RecvDatagram(out, sizeof(out), 0) == 0);
    CHECK(client.HasBufferedData());
    CHECK(!client.HasCompleteFrame());

    // 3. Remaining payload bytes -> must return exact length and bytes.
    CHECK(send_raw(server_fd, framed + 5, 3) == 3);
    int got = 0;
    for (int i = 0; i < 50 && got == 0; ++i) {
        got = client.RecvDatagram(out, sizeof(out), 0);
        if (got == 0) std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    CHECK(got == 6);
    CHECK(std::memcmp(out, payload, 6) == 0);
    CHECK(!client.HasBufferedData());
    CHECK(!client.HasCompleteFrame());

    // 4. Two framed packets written back-to-back -> HasCompleteFrame() stays true after first read.
    const uint8_t pair[16] = {
        6, 0, payload[0], payload[1], payload[2], payload[3], payload[4], payload[5],
        6, 0, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF,
    };
    CHECK(send_raw(server_fd, pair, 16) == 16);
    got = 0;
    for (int i = 0; i < 50 && got == 0; ++i) {
        got = client.RecvDatagram(out, sizeof(out), 0);
        if (got == 0) std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    CHECK(got == 6);
    CHECK(client.HasBufferedData());
    CHECK(client.HasCompleteFrame());
    got = client.RecvDatagram(out, sizeof(out), 0);
    CHECK(got == 6);
    CHECK(out[0] == 0xAA && out[5] == 0xFF);
    CHECK(!client.HasBufferedData());
    CHECK(!client.HasCompleteFrame());

    client.Close();
    close_raw(server_fd);
#ifdef _WIN32
    WSACleanup();
#endif
    ++g_passed;
}

static void test_framed_tcp_48kb_roundtrip() {
#ifdef _WIN32
    WSADATA wsa{};
    CHECK(WSAStartup(MAKEWORD(2, 2), &wsa) == 0);
    SOCKET listen_fd = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    CHECK(listen_fd != INVALID_SOCKET);
    auto close_raw = [](SOCKET s) { ::closesocket(s); };
    auto send_raw = [](SOCKET s, const uint8_t* p, int n) { return ::send(s, reinterpret_cast<const char*>(p), n, 0); };
#else
    int listen_fd = ::socket(AF_INET, SOCK_STREAM, 0);
    CHECK(listen_fd >= 0);
    auto close_raw = [](int s) { ::close(s); };
    auto send_raw = [](int s, const uint8_t* p, int n) { return static_cast<int>(::send(s, p, n, 0)); };
#endif
    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port = 0;
    CHECK(::bind(listen_fd, reinterpret_cast<const sockaddr*>(&addr), sizeof(addr)) == 0);
    CHECK(::listen(listen_fd, 1) == 0);
    sockaddr_in bound{};
#ifdef _WIN32
    int blen = sizeof(bound);
#else
    socklen_t blen = sizeof(bound);
#endif
    CHECK(::getsockname(listen_fd, reinterpret_cast<sockaddr*>(&bound), &blen) == 0);
    const uint16_t port = ntohs(bound.sin_port);

    FramedTcpSocket client;
    CHECK(client.Connect("127.0.0.1", port, 2000));
    auto server_fd = ::accept(listen_fd, nullptr, nullptr);
    close_raw(listen_fd);

    const size_t kLen = kMaxFramedTcpPayloadSize; // 49,152 B (48 KB)
    std::vector<uint8_t> frame(2 + kLen);
    frame[0] = static_cast<uint8_t>(kLen & 0xFF);
    frame[1] = static_cast<uint8_t>((kLen >> 8) & 0xFF);
    for (size_t i = 0; i < kLen; ++i) frame[2 + i] = static_cast<uint8_t>((i * 37 + 13) & 0xFF);

    size_t sent = 0;
    while (sent < frame.size()) {
        int n = send_raw(server_fd, frame.data() + sent, static_cast<int>(frame.size() - sent));
        CHECK(n > 0);
        sent += static_cast<size_t>(n);
    }

    std::vector<uint8_t> out(kMaxFramedTcpDatagramSize);
    int got = client.RecvDatagram(out.data(), out.size(), 2000);
    CHECK(got == static_cast<int>(kLen));
    CHECK(std::memcmp(out.data(), frame.data() + 2, kLen) == 0);

    client.Close();
    close_raw(server_fd);
#ifdef _WIN32
    WSACleanup();
#endif
    ++g_passed;
}

static void test_receive_loop_48kb_plaintext_buffer_roundtrip() {
    std::vector<uint8_t> pt(kMaxFramedTcpPayloadSize);
    for (size_t i = 0; i < pt.size(); ++i) pt[i] = static_cast<uint8_t>((i * 29 + 7) & 0xFF);
    std::vector<uint8_t> fallback_buf(kMaxFramedTcpDatagramSize);
    CHECK(fallback_buf.size() >= pt.size() + kTagSize);
    // Verify fallback buffer comfortably holds a full 48 KB decrypted fragment without truncation.
    std::memcpy(fallback_buf.data(), pt.data(), pt.size());
    CHECK(std::memcmp(fallback_buf.data(), pt.data(), pt.size()) == 0);
    ++g_passed;
}

void test_lighthouse_finger_splice_and_occlusion_blend() {
    vr::VRBoneTransform_t native_bones[31]{};
    vr::VRBoneTransform_t optical_bones[31]{};
    vr::VRBoneTransform_t out_bones[31]{};

    for (int i = 0; i < 31; ++i) {
        native_bones[i].position = {0.1f * float(i), 0.2f, 0.3f, 1.0f};
        native_bones[i].orientation = {1.0f, 0.0f, 0.0f, 0.0f};
        optical_bones[i].position = {0.5f, -0.4f, 0.05f * float(i), 1.0f};
        // 90-degree rotation around Z
        optical_bones[i].orientation = {0.70710678f, 0.0f, 0.0f, 0.70710678f};
    }

    FingerBlendState state{};
    for (int tick = 0; tick < 8; ++tick) {
        SpliceAndBlendFingerBones(native_bones, optical_bones, 31, true, 0.05f, state, out_bones);
        // Root/wrist bones[0..1] must stay bit-identical to native controller skeleton.
        CHECK(std::memcmp(&out_bones[0], &native_bones[0], sizeof(vr::VRBoneTransform_t)) == 0);
        CHECK(std::memcmp(&out_bones[1], &native_bones[1], sizeof(vr::VRBoneTransform_t)) == 0);
    }
    CHECK(state.alpha > 0.95f);
    auto is_finger_joint = [](int idx) {
        return (idx >= 2 && idx <= 4) || (idx >= 7 && idx <= 9) ||
               (idx >= 12 && idx <= 14) || (idx >= 17 && idx <= 19) ||
               (idx >= 22 && idx <= 24);
    };
    for (int i = 2; i < 26; ++i) {
        CHECK(std::isfinite(out_bones[i].orientation.w));
        CHECK(std::isfinite(out_bones[i].orientation.x));
        CHECK(std::isfinite(out_bones[i].orientation.y));
        CHECK(std::isfinite(out_bones[i].orientation.z));
        // All bone positions[0..25] must remain locked to native_bones (no palm/finger squashing).
        CHECK(std::memcmp(&out_bones[i].position, &native_bones[i].position, sizeof(vr::HmdVector4_t)) == 0);
        if (is_finger_joint(i)) {
            CHECK_NEAR(out_bones[i].orientation.w, optical_bones[i].orientation.w, 0.02);
            CHECK_NEAR(out_bones[i].orientation.z, optical_bones[i].orientation.z, 0.02);
        } else {
            // Rigid palm metacarpals (6, 11, 16, 21) and leaf tip ends (5, 10, 15, 20, 25) stay locked.
            CHECK(std::memcmp(&out_bones[i], &native_bones[i], sizeof(vr::VRBoneTransform_t)) == 0);
        }
    }

    // Lose optical tracking -> smoothly blend back to native skeleton with no NaNs.
    for (int tick = 0; tick < 8; ++tick) {
        SpliceAndBlendFingerBones(native_bones, optical_bones, 31, false, 0.05f, state, out_bones);
        CHECK(std::memcmp(&out_bones[0], &native_bones[0], sizeof(vr::VRBoneTransform_t)) == 0);
        CHECK(std::memcmp(&out_bones[1], &native_bones[1], sizeof(vr::VRBoneTransform_t)) == 0);
    }
    CHECK(state.alpha < 0.05f);
    for (int i = 2; i < 26; ++i) {
        CHECK(std::isfinite(out_bones[i].orientation.w));
        CHECK_NEAR(out_bones[i].orientation.w, native_bones[i].orientation.w, 0.02);
        CHECK_NEAR(out_bones[i].orientation.z, native_bones[i].orientation.z, 0.02);
    }
    ++g_passed;
}

void test_lighthouse_synthetic_neutral_skeleton_splice() {
    vr::VRBoneTransform_t native_bones[31]{};
    vr::VRBoneTransform_t optical_bones[31]{};
    vr::VRBoneTransform_t out_bones[31]{};

    BuildNeutralControllerSkeleton(false, native_bones);
    CHECK_NEAR(native_bones[0].orientation.w, 1.0, 1e-5);
    // Wrist (bone 1) is rotated 180 deg around Y (0, 0, 1, 0) to align fingers forward along -Z.
    CHECK_NEAR(native_bones[1].orientation.w, 0.0, 1e-5);
    CHECK_NEAR(native_bones[1].orientation.y, 1.0, 1e-5);
    for (int c = 0; c < 3; ++c) {
        CHECK(std::isfinite(native_bones[0].position.v[c]));
        CHECK(std::isfinite(native_bones[1].position.v[c]));
    }

    for (int i = 0; i < 31; ++i) {
        optical_bones[i].position = {0.25f, -0.15f, 0.02f * float(i), 1.0f};
        optical_bones[i].orientation = {0.70710678f, 0.70710678f, 0.0f, 0.0f};
    }
    // Deliberately put drifted camera-space values in optical aux tips[26..30] to verify FK ignores them.
    for (int i = 26; i < 31; ++i) {
        optical_bones[i].position = {9.0f, -9.0f, 9.0f, 1.0f};
    }

    FingerBlendState state{};
    for (int tick = 0; tick < 8; ++tick) {
        SpliceAndBlendFingerBones(native_bones, optical_bones, 31, true, 0.05f, state, out_bones);
        CHECK(std::memcmp(&out_bones[0], &native_bones[0], sizeof(vr::VRBoneTransform_t)) == 0);
        CHECK(std::memcmp(&out_bones[1], &native_bones[1], sizeof(vr::VRBoneTransform_t)) == 0);
    }
    CHECK(state.alpha > 0.95f);
    auto is_finger_joint = [](int idx) {
        return (idx >= 2 && idx <= 4) || (idx >= 7 && idx <= 9) ||
               (idx >= 12 && idx <= 14) || (idx >= 17 && idx <= 19) ||
               (idx >= 22 && idx <= 24);
    };
    for (int i = 2; i < 26; ++i) {
        CHECK(std::memcmp(&out_bones[i].position, &native_bones[i].position, sizeof(vr::HmdVector4_t)) == 0);
        if (is_finger_joint(i)) {
            const auto& a = out_bones[i].orientation;
            const auto& b = optical_bones[i].orientation;
            const float dot = a.w * b.w + a.x * b.x + a.y * b.y + a.z * b.z;
            CHECK(std::fabs(dot) > 0.999f);
        } else {
            CHECK(std::memcmp(&out_bones[i], &native_bones[i], sizeof(vr::VRBoneTransform_t)) == 0);
        }
    }
    // Aux tip bones[26..30] must be FK-recomputed in controller space, never pulled toward (9, -9, 9).
    for (int i = 26; i < 31; ++i) {
        for (int c = 0; c < 3; ++c) {
            CHECK(std::isfinite(out_bones[i].position.v[c]));
            CHECK(std::fabs(out_bones[i].position.v[c]) < 1.0f);
        }
    }
    ++g_passed;
}

void test_lighthouse_external_controller_identity_filter() {
    // PyrolinkVR's own controllers and hand trackers must ALWAYS be rejected
    CHECK(!IsExternalControllerIdentity("pyrolinkvr", "PLVR-CTRL-L"));
    CHECK(!IsExternalControllerIdentity("pyrolinkvr", "PLVR-CTRL-R"));
    CHECK(!IsExternalControllerIdentity("pyrolinkvr", "PLVR-HAND-L"));
    CHECK(!IsExternalControllerIdentity("", "PLVR-CTRL-R"));
    CHECK(!IsExternalControllerIdentity("pyrolinkvr", ""));

    // External Lighthouse controllers (Shiftall GripVR, Index, Vive, etc.) must be accepted
    CHECK(IsExternalControllerIdentity("lighthouse", "LHR-8A315218"));
    CHECK(IsExternalControllerIdentity("lighthouse", "LHR-84775E07"));
    CHECK(IsExternalControllerIdentity("lighthouse", ""));
    ++g_passed;
}

void test_lighthouse_host_hook_idempotency_and_identity() {
    CHECK(IsExternalControllerIdentity(nullptr, "LHR-8A315218"));
    CHECK(!IsExternalControllerIdentity(nullptr, "PLVR-CTRL-R"));
    CHECK(!LighthouseFingerOverlay::Instance().InstallHook(nullptr, nullptr));
    CHECK(!LighthouseFingerOverlay::Instance().InstallHostHook(nullptr));
    LighthouseFingerOverlay::Instance().UninstallHostHook();
    CHECK(ClassifyFingerSensorPath("/input/joystick/touch", false) == FingerSensorTarget::ThumbTouch);
    CHECK(ClassifyFingerSensorPath("/input/joystick/click", false) == FingerSensorTarget::ThumbClick);
    CHECK(ClassifyFingerSensorPath("/input/finger/index", true) == FingerSensorTarget::IndexValue);
    CHECK(ClassifyFingerSensorPath("/input/grip/pull", true) == FingerSensorTarget::GripValue);
    ++g_passed;
}

void test_lighthouse_optical_splay_damping_and_curl_gain() {
    vr::VRBoneTransform_t bones[31]{};
    BuildNeutralControllerSkeleton(false, bones);
    // Give index proximal (bone 7) a wide 40 deg Y-splay + 30 deg Z-curl.
    const float half_y = 0.5f * 0.6981317f; // 40 deg
    const float half_z = 0.5f * 0.5235988f; // 30 deg
    const vr::HmdQuaternionf_t qy{std::cos(half_y), 0.0f, std::sin(half_y), 0.0f};
    const vr::HmdQuaternionf_t qz{std::cos(half_z), 0.0f, 0.0f, std::sin(half_z)};
    bones[7].orientation = {
        qy.w * qz.w - qy.x * qz.x - qy.y * qz.y - qy.z * qz.z,
        qy.w * qz.x + qy.x * qz.w + qy.y * qz.z - qy.z * qz.y,
        qy.w * qz.y - qy.x * qz.z + qy.y * qz.w + qy.z * qz.x,
        qy.w * qz.z + qy.x * qz.y - qy.y * qz.x + qy.z * qz.w,
    };
    const float orig_y = std::fabs(bones[7].orientation.y);
    const float orig_z = bones[7].orientation.z;

    RefineOpticalFingerPose(bones);
    // Y splay must be significantly dampened while +Z flexion curl is boosted.
    CHECK(std::fabs(bones[7].orientation.y) < orig_y * 0.5f);
    CHECK(bones[7].orientation.z > orig_z);

    // Regression: wrist-parented bones[2] (finger_thumb_0) carries a large hand-asymmetric
    // basis rotation (+140.7 deg Z on Left vs -37.2 deg Z on Right) and MUST remain untouched
    // on both hands while distal thumb joints (3..4) receive symmetric mild flexion gain.
    vr::VRBoneTransform_t left_bones[31]{};
    vr::VRBoneTransform_t right_bones[31]{};
    BuildNeutralControllerSkeleton(false, left_bones);
    BuildNeutralControllerSkeleton(true, right_bones);
    const vr::HmdQuaternionf_t orig_thumb0_l = left_bones[2].orientation;
    const vr::HmdQuaternionf_t orig_thumb0_r = right_bones[2].orientation;
    RefineOpticalFingerPose(left_bones);
    RefineOpticalFingerPose(right_bones);
    CHECK_NEAR(left_bones[2].orientation.w, orig_thumb0_l.w, 1e-6f);
    CHECK_NEAR(left_bones[2].orientation.x, orig_thumb0_l.x, 1e-6f);
    CHECK_NEAR(left_bones[2].orientation.y, orig_thumb0_l.y, 1e-6f);
    CHECK_NEAR(left_bones[2].orientation.z, orig_thumb0_l.z, 1e-6f);
    CHECK_NEAR(right_bones[2].orientation.w, orig_thumb0_r.w, 1e-6f);
    CHECK_NEAR(right_bones[2].orientation.x, orig_thumb0_r.x, 1e-6f);
    CHECK_NEAR(right_bones[2].orientation.y, orig_thumb0_r.y, 1e-6f);
    CHECK_NEAR(right_bones[2].orientation.z, orig_thumb0_r.z, 1e-6f);
    // Distal thumb joints (3..4) share identical near-identity rest frames and must refine identically.
    for (int b = 3; b <= 4; ++b) {
        CHECK_NEAR(left_bones[b].orientation.w, right_bones[b].orientation.w, 1e-5f);
        CHECK_NEAR(left_bones[b].orientation.z, right_bones[b].orientation.z, 1e-5f);
        CHECK(left_bones[b].orientation.z > kValveHandRestLeft[b].orientation.z);
    }
    ++g_passed;
}

void test_lighthouse_capacitive_priority_and_optical_fallback() {
    CHECK(ClassifyFingerSensorPath("/input/thumbstick/touch", false) == FingerSensorTarget::ThumbTouch);
    CHECK(ClassifyFingerSensorPath("/input/a/click", false) == FingerSensorTarget::ThumbClick);
    CHECK(ClassifyFingerSensorPath("/input/trigger/touch", false) == FingerSensorTarget::IndexTouch);
    CHECK(ClassifyFingerSensorPath("/input/trigger/value", true) == FingerSensorTarget::IndexValue);
    CHECK(ClassifyFingerSensorPath("/input/grip/value", true) == FingerSensorTarget::GripValue);
    CHECK(ClassifyFingerSensorPath("/input/finger/pinky", true) == FingerSensorTarget::PinkyValue);
    CHECK(ClassifyFingerSensorPath("/input/trigger/value", false) == FingerSensorTarget::None);

    vr::VRBoneTransform_t rest_bones[31]{};
    vr::VRBoneTransform_t optical_bones[31]{};
    vr::VRBoneTransform_t out_bones[31]{};
    BuildNeutralControllerSkeleton(false, rest_bones);
    for (int i = 0; i < 31; ++i) {
        optical_bones[i] = rest_bones[i];
        // Optical hand has all fingers straight/neutral except a distinct X rotation.
        optical_bones[i].orientation = {0.9238795f, 0.3826834f, 0.0f, 0.0f};
    }

    FingerBlendState opt_state{};
    CapacitiveBlendState cap_state{};
    ControllerFingerSensors sensors{};
    sensors.index_touch = true;
    sensors.index_value = 0.90f;

    for (int tick = 0; tick < 8; ++tick) {
        SpliceAndBlendFingerBones(rest_bones, optical_bones, 31, true, 0.05f, opt_state, out_bones);
        ApplyCapacitiveFingerPriority(rest_bones, sensors, 0.05f, cap_state, out_bones, 31);
    }
    CHECK(cap_state.finger_alpha[1] > 0.95f);
    CHECK(cap_state.finger_alpha[0] < 0.05f);
    CHECK(cap_state.finger_alpha[2] < 0.05f);
    // Untouched middle finger (bone 12) keeps optical rotation.
    {
        const auto& a = out_bones[12].orientation;
        const auto& b = optical_bones[12].orientation;
        const float dot = a.w * b.w + a.x * b.x + a.y * b.y + a.z * b.z;
        CHECK(std::fabs(dot) > 0.995f);
    }
    // Touched/pulled index finger (bone 7) overrides optical with capacitive curl.
    {
        const auto& a = out_bones[7].orientation;
        const auto& b = optical_bones[7].orientation;
        const float dot = a.w * b.w + a.x * b.x + a.y * b.y + a.z * b.z;
        CHECK(std::fabs(dot) < 0.95f);
    }

    // Release index sensor -> smoothly falls back to optical tracking.
    sensors.index_touch = false;
    sensors.index_value = 0.0f;
    for (int tick = 0; tick < 8; ++tick) {
        SpliceAndBlendFingerBones(rest_bones, optical_bones, 31, true, 0.05f, opt_state, out_bones);
        ApplyCapacitiveFingerPriority(rest_bones, sensors, 0.05f, cap_state, out_bones, 31);
    }
    CHECK(cap_state.finger_alpha[1] < 0.05f);
    {
        const auto& a = out_bones[7].orientation;
        const auto& b = optical_bones[7].orientation;
        const float dot = a.w * b.w + a.x * b.x + a.y * b.y + a.z * b.z;
        CHECK(std::fabs(dot) > 0.995f);
    }
    ++g_passed;
}

void test_lighthouse_reset_slots_clears_stale_handles() {
    auto& overlay = LighthouseFingerOverlay::Instance();
    overlay.ResetSlots();
    overlay.SetEnabled(false);
    CHECK(!overlay.HasDiscoveredExternalController(0));
    CHECK(!overlay.HasDiscoveredExternalController(1));
    CHECK(!overlay.HasAnyDiscoveredExternalController());
    CHECK(!overlay.HasDiscoveredExternalController(-1));
    CHECK(!overlay.HasDiscoveredExternalController(2));
    // Calling ResetSlots() multiple times must be idempotent and safe when no hooks are installed.
    overlay.ResetSlots();
    ++g_passed;
}

void test_lighthouse_external_haptics_scaling() {
    // 1. Pure scaling helper checks (attenuation, boost clamp, 0% suppression, invalid inputs).
    float amp = -1.0f;
    CHECK(!ScaleExternalHapticAmplitude(0.8f, 0, amp) && amp == 0.0f);
    CHECK(!ScaleExternalHapticAmplitude(0.0f, 100, amp) && amp == 0.0f);
    CHECK(!ScaleExternalHapticAmplitude(-0.2f, 100, amp) && amp == 0.0f);
    CHECK(ScaleExternalHapticAmplitude(0.8f, 50, amp) && std::fabs(amp - 0.4f) < 1e-5f);
    CHECK(ScaleExternalHapticAmplitude(0.4f, 200, amp) && std::fabs(amp - 0.8f) < 1e-5f);
    CHECK(ScaleExternalHapticAmplitude(0.8f, 200, amp) && std::fabs(amp - 1.0f) < 1e-5f);
    CHECK(ScaleExternalHapticAmplitude(0.8f, 500, amp) && std::fabs(amp - 1.0f) < 1e-5f);

    // 2. End-to-end IVRServerDriverHost::PollNextEvent vtable hook test.
    struct MockDriverHost final : public vr::IVRServerDriverHost {
        std::vector<vr::VREvent_t> queue;
        size_t head = 0;
        bool TrackedDeviceAdded(const char*, vr::ETrackedDeviceClass, vr::ITrackedDeviceServerDriver*) override { return true; }
        void TrackedDevicePoseUpdated(uint32_t, const vr::DriverPose_t&, uint32_t) override {}
        void VsyncEvent(double) override {}
        void VendorSpecificEvent(uint32_t, vr::EVREventType, const vr::VREvent_Data_t&, double) override {}
        bool IsExiting() override { return false; }
        bool PollNextEvent(vr::VREvent_t* ev, uint32_t cb) override {
            if (head >= queue.size() || ev == nullptr || cb < sizeof(vr::VREvent_t)) return false;
            *ev = queue[head++];
            return true;
        }
        void GetRawTrackedDevicePoses(float, vr::TrackedDevicePose_t*, uint32_t) override {}
        void RequestRestart(const char*, const char*, const char*, const char*) override {}
        uint32_t GetFrameTimings(vr::Compositor_FrameTiming*, uint32_t) override { return 0; }
        void SetDisplayEyeToHead(uint32_t, const vr::HmdMatrix34_t&, const vr::HmdMatrix34_t&) override {}
        void SetDisplayProjectionRaw(uint32_t, const vr::HmdRect2_t&, const vr::HmdRect2_t&) override {}
        void SetRecommendedRenderTargetSize(uint32_t, uint32_t, uint32_t) override {}
    };

    auto make_haptic = [](uint64_t container, uint64_t comp, float a) {
        vr::VREvent_t e{};
        e.eventType = vr::VREvent_Input_HapticVibration;
        vr::VREvent_HapticVibration_t hv{};
        hv.containerHandle = container;
        hv.componentHandle = comp;
        hv.fDurationSeconds = 0.05f;
        hv.fFrequency = 160.0f;
        hv.fAmplitude = a;
        std::memcpy(&e.data.hapticVibration, &hv, sizeof(hv));
        return e;
    };
    auto read_haptic_amp = [](const vr::VREvent_t& e) {
        vr::VREvent_HapticVibration_t hv{};
        std::memcpy(&hv, &e.data.hapticVibration, sizeof(hv));
        return hv.fAmplitude;
    };

    MockDriverHost host;
    auto& overlay = LighthouseFingerOverlay::Instance();
    overlay.ResetSlots();
    CHECK(overlay.InstallHostHook(&host));
    overlay.RegisterOwnContainer(1001ULL);
    overlay.RegisterOwnHapticHandle(2001ULL);

    // 50% strength: external GripVR haptic scaled 0.8 -> 0.4; PyrolinkVR own haptic untouched at 0.8.
    overlay.SetExternalHapticsStrengthPercent(50);
    CHECK(overlay.ExternalHapticsStrengthPercent() == 50);
    host.queue = {
        make_haptic(9001ULL, 9901ULL, 0.8f),
        make_haptic(1001ULL, 2001ULL, 0.8f),
    };
    vr::IVRServerDriverHost* host_iface = &host;
    vr::VREvent_t out{};
    CHECK(host_iface->PollNextEvent(&out, sizeof(out)));
    CHECK(out.eventType == vr::VREvent_Input_HapticVibration);
    CHECK(std::fabs(read_haptic_amp(out) - 0.4f) < 1e-5f);
    CHECK(host_iface->PollNextEvent(&out, sizeof(out)));
    CHECK(std::fabs(read_haptic_amp(out) - 0.8f) < 1e-5f);
    CHECK(!host_iface->PollNextEvent(&out, sizeof(out)));

    // 0% strength: external haptic suppressed, subsequent non-haptic event still delivered.
    overlay.SetExternalHapticsStrengthPercent(0);
    vr::VREvent_t non_haptic{};
    non_haptic.eventType = vr::VREvent_ButtonPress;
    host.head = 0;
    host.queue = {
        make_haptic(9001ULL, 9901ULL, 0.9f),
        non_haptic,
    };
    CHECK(host_iface->PollNextEvent(&out, sizeof(out)));
    CHECK(out.eventType == vr::VREvent_ButtonPress);
    CHECK(!host_iface->PollNextEvent(&out, sizeof(out)));

    // 200% strength: external haptic boosted & clamped to 1.0.
    overlay.SetExternalHapticsStrengthPercent(200);
    host.head = 0;
    host.queue = { make_haptic(9001ULL, 9901ULL, 0.35f), make_haptic(9001ULL, 9901ULL, 0.80f) };
    CHECK(host_iface->PollNextEvent(&out, sizeof(out)));
    CHECK(std::fabs(read_haptic_amp(out) - 0.70f) < 1e-5f);
    CHECK(host_iface->PollNextEvent(&out, sizeof(out)));
    CHECK(std::fabs(read_haptic_amp(out) - 1.00f) < 1e-5f);

    overlay.UninstallHostHook();
    CHECK(overlay.ExternalHapticsStrengthPercent() == 100);
    ++g_passed;
}

void test_compute_safe_eye_target_wide_fov_and_standard() {
    // 1. Stock near-square PFD MR (aspect ~1.00755) preserves full height & aspect
    auto stock = pyrolinkvr::ComputeSafeEyeTarget(4180, 1.00755);
    CHECK(stock.height == 4180);
    CHECK(stock.width == 4212);

    // 2. Wide-FOV 5024 preset (4102 base @ SteamVR 150%, aspect 1.30165) preserves full
    //    vertical height (4102) and full wide width (5340 < kMaxBaseEyeWidth 5440,
    //    keeping vrcompositor's 1.5x linear swapchain at 8010 < 8192 px/eye).
    auto wide_5024 = pyrolinkvr::ComputeSafeEyeTarget(4102, 1.30165);
    CHECK(wide_5024.height == 4102);
    CHECK(wide_5024.width == 5340);
    CHECK(wide_5024.width < pyrolinkvr::kMaxBaseEyeWidth);
    CHECK(static_cast<double>(wide_5024.width) * 1.5 < 8192.0);

    // 3. Extreme wide-FOV Custom target must clamp width cleanly to kMaxBaseEyeWidth (5440)
    //    and scale height proportionally so vrcompositor 1.5x stays <= 8160 (< 8192 D3D11 limit).
    auto wide_max = pyrolinkvr::ComputeSafeEyeTarget(5888, 1.42815);
    CHECK(wide_max.width == pyrolinkvr::kMaxBaseEyeWidth);
    CHECK(wide_max.height == 3810);
    CHECK((wide_max.width % 2) == 0 && (wide_max.height % 2) == 0);
    ++g_passed;
}

static void test_split_decode_timing_union_and_critical_path() {
    using pyrolinkvr::DecodeTimingSample;
    using pyrolinkvr::FrameDecodeTimings;
    using pyrolinkvr::SplitDecodeTimingTracker;
    constexpr double kNsPerTick = 1000.0; // 1 tick = 1 us -> 1000 ticks = 1.0 ms

    // 1. Normal overlapped foveated frame (Focus [0..2.4ms] @ sub=0, PeriphL [2.4..3.6ms] @ sub=2.0,
    //    PeriphR [4.2..5.4ms] @ sub=4.2): busy = 4.8ms, critical-path latency = 1.2ms (tail only).
    {
        SplitDecodeTimingTracker tr;
        FrameDecodeTimings out{};
        CHECK(!tr.RecordSample(100,    0, 2400, 100.0, false, kNsPerTick, out));
        CHECK(!tr.RecordSample(100, 2400, 3600, 102.0, false, kNsPerTick, out));
        CHECK( tr.RecordSample(100, 4200, 5400, 104.2, true,  kNsPerTick, out));
        CHECK(std::fabs(out.busy_ms - 4.8) < 1e-6);
        CHECK(std::fabs(out.latency_ms - 1.2) < 1e-6);
    }

    // 2. Overloaded wide CDF 9/7 frame (Focus [0..9.0ms] @ sub=0, PeriphL [9.0..10.1ms] @ sub=2.0,
    //    PeriphR [10.1..11.2ms] @ sub=4.0): busy = 11.2ms, critical-path latency = 7.2ms (overhang + tail).
    {
        SplitDecodeTimingTracker tr;
        FrameDecodeTimings out{};
        CHECK(!tr.RecordSample(101,     0,  9000, 200.0, false, kNsPerTick, out));
        CHECK(!tr.RecordSample(101,  9000, 10100, 202.0, false, kNsPerTick, out));
        CHECK( tr.RecordSample(101, 10100, 11200, 204.0, true,  kNsPerTick, out));
        CHECK(std::fabs(out.busy_ms - 11.2) < 1e-6);
        CHECK(std::fabs(out.latency_ms - 7.2) < 1e-6);
    }

    // 3. Multi-queue concurrent hardware: Focus [0..3.0ms] and PeriphL [1.0..2.5ms] overlap on GPU;
    //    interval union busy_ms is 3.0 + 1.0 = 4.0ms (not naive sum 5.5ms!), latency_ms = 1.0ms.
    {
        SplitDecodeTimingTracker tr;
        FrameDecodeTimings out{};
        CHECK(!tr.RecordSample(102,    0, 3000, 300.0, false, kNsPerTick, out));
        CHECK(!tr.RecordSample(102, 1000, 2500, 301.0, false, kNsPerTick, out));
        CHECK( tr.RecordSample(102, 4000, 5000, 304.0, true,  kNsPerTick, out));
        CHECK(std::fabs(out.busy_ms - 4.0) < 1e-6);
        CHECK(std::fabs(out.latency_ms - 1.0) < 1e-6);
    }

    // 4. Focus-only fast path (Stage 1a only, then next frame arrives): publishes cleanly on rollover.
    {
        SplitDecodeTimingTracker tr;
        FrameDecodeTimings out{};
        CHECK(!tr.RecordSample(103, 0, 2100, 400.0, false, kNsPerTick, out));
        CHECK( tr.RecordSample(104, 5000, 7000, 412.5, false, kNsPerTick, out));
        CHECK(std::fabs(out.busy_ms - 2.1) < 1e-6);
        CHECK(std::fabs(out.latency_ms - 2.1) < 1e-6);
    }

    // 5. Standalone non-overlapped single submit: busy == latency == duration.
    {
        SplitDecodeTimingTracker tr;
        FrameDecodeTimings out{};
        CHECK(tr.RecordSample(UINT32_MAX, 1000, 4300, 500.0, true, kNsPerTick, out));
        CHECK(std::fabs(out.busy_ms - 3.3) < 1e-6);
        CHECK(std::fabs(out.latency_ms - 3.3) < 1e-6);
    }

    // 6. Inter-frame ready-queue & newest-wins policy: never silently skip queued P-frames.
    CHECK(pyrolinkvr::ResolveReadyQueueKeepDepth(/*is_inter_frame=*/true, 1) == pyrolinkvr::kInterFrameReadyQueueDepth);
    CHECK(pyrolinkvr::ResolveReadyQueueKeepDepth(/*is_inter_frame=*/false, 1) == 1u);
    CHECK(pyrolinkvr::ResolveReadyQueueKeepDepth(/*is_inter_frame=*/false, 2) == 2u);
    CHECK(!pyrolinkvr::AllowNewestWinsFrameSkip(/*is_inter_frame=*/true));
    CHECK(pyrolinkvr::AllowNewestWinsFrameSkip(/*is_inter_frame=*/false));
    ++g_passed;
}

static void test_speed_test_settled_per_tier_scoring() {
    using pyrolinkvr::SpeedTestTierScorer;

    // 1. Clean settled tiers promote peak_clean_mbps; a tier with a lucky 220 ms burst
    //    followed by heavy loss MUST NOT inflate peak_clean_mbps.
    {
        SpeedTestTierScorer scorer;
        uint32_t seq = 0;
        double t_ms = 0.0;

        // Tier 1: 500 Mbps for 1500 ms with 0% loss (~1400 B packets, ~44.64 pkts/ms).
        // Use clean 2 ms cadence with 125,000 B/step = 500 Mbps exact.
        for (int i = 0; i < 750; ++i) {
            scorer.OnPacket(seq++, 5000u, 125000u, t_ms);
            t_ms += 2.0;
        }
        // Tier 2: 1000 Mbps for 1500 ms.
        // First 600 ms (including 350 ms after settle) has 0% loss at 1000 Mbps,
        // then the remaining 900 ms drops 10% of packets (~6% overall settled loss).
        for (int i = 0; i < 750; ++i) {
            const bool drop = (i >= 300) && ((i % 10) == 0);
            if (!drop) {
                scorer.OnPacket(seq, 10000u, 250000u, t_ms);
            }
            seq++;
            t_ms += 2.0;
        }
        scorer.Finalize(t_ms, seq, /*has_end_seq=*/true);

        CHECK(scorer.peak_clean_mbps() >= 490.0f && scorer.peak_clean_mbps() <= 525.0f);
    }

    // 2. Tail drops at the end of the final tier are detected via SPDE total_sent_seq.
    {
        SpeedTestTierScorer scorer;
        uint32_t seq = 0;
        double t_ms = 0.0;
        // Tier 1 (300 Mbps, 1500 ms, clean)
        for (int i = 0; i < 750; ++i) {
            scorer.OnPacket(seq++, 3000u, 75000u, t_ms);
            t_ms += 2.0;
        }
        // Tier 2 (750 Mbps): clean until t=+1000 ms, then 100% dropped for final 500 ms.
        for (int i = 0; i < 750; ++i) {
            if (i < 500) {
                scorer.OnPacket(seq, 7500u, 187500u, t_ms);
            }
            seq++;
            t_ms += 2.0;
        }
        scorer.Finalize(t_ms, seq, /*has_end_seq=*/true);
        CHECK(scorer.peak_clean_mbps() >= 290.0f && scorer.peak_clean_mbps() <= 315.0f);
    }

    // 3. Burst-drain overshoot above offered rate is capped at 1.05x offered_mbps,
    //    and late stragglers from a previous tier do not reset the active tier.
    {
        SpeedTestTierScorer scorer;
        uint32_t seq = 0;
        double t_ms = 0.0;
        // Tier 1 (500 Mbps) arriving 2x faster than offered (1000 Mbps burst drain)
        for (int i = 0; i < 500; ++i) {
            scorer.OnPacket(seq++, 5000u, 250000u, t_ms);
            t_ms += 2.0;
        }
        // Tier 2 (1000 Mbps) starts, with one late straggler from tier 1 mid-tier.
        for (int i = 0; i < 750; ++i) {
            if (i == 200) {
                scorer.OnPacket(499u, 5000u, 1400u, t_ms);
            }
            scorer.OnPacket(seq++, 10000u, 250000u, t_ms);
            t_ms += 2.0;
        }
        scorer.Finalize(t_ms, seq, /*has_end_seq=*/true);
        // Tier 1 capped at 525 Mbps, Tier 2 clean at ~1000 Mbps (<= 1050 Mbps).
        CHECK(scorer.peak_clean_mbps() >= 990.0f && scorer.peak_clean_mbps() <= 1050.0f);
    }

    // 4. Verify single-tier overshoot cap directly.
    {
        SpeedTestTierScorer scorer;
        uint32_t seq = 0;
        double t_ms = 0.0;
        for (int i = 0; i < 600; ++i) {
            scorer.OnPacket(seq++, 5000u, 250000u, t_ms); // 1000 Mbps delivered for 500 Mbps offered
            t_ms += 2.0;
        }
        scorer.Finalize(t_ms, seq, /*has_end_seq=*/true);
        CHECK(scorer.peak_clean_mbps() <= 525.01f && scorer.peak_clean_mbps() >= 524.9f);
    }

    // 5. Verify 32-bit sequence wraparound across UINT32_MAX -> 0 scores accurately and detects tail drops.
    {
        SpeedTestTierScorer scorer;
        uint32_t seq = UINT32_MAX - 100u;
        double t_ms = 0.0;
        for (int i = 0; i < 400; ++i) {
            scorer.OnPacket(seq++, 4000u, 100000u, t_ms); // ~400 Mbps clean across wrap
            t_ms += 2.0;
        }
        scorer.Finalize(t_ms, seq, /*has_end_seq=*/true);
        CHECK(scorer.peak_clean_mbps() >= 390.0f && scorer.peak_clean_mbps() <= 420.0f);
    }

    // 6. Verify Smooth-mode AdaptiveJitterController in buf=1 probes back down 1->0 after 15 s
    //    even when occasional benign -0.25 ms micro-gaps occur (0 repeats).
    {
        AdaptiveJitterController jc;
        jc.SetSmoothMode(true);
        jc.OnBurstRepeat(12.5);
        jc.OnBurstRepeat(12.5);
        CHECK(jc.target_extra_depth == 1);
        (void)jc.ConsumeJustEnabled();
        for (int i = 0; i < 1250; ++i) {
            // Every 200 frames (~2.5 s), inject a benign 8 ms Wi-Fi gap with -0.25 ms lead (0 repeats).
            if (i > 0 && (i % 200) == 0) {
                jc.OnNewFrame(8.0, 12.5, -0.25);
            } else {
                jc.OnNewFrame(2.0, 12.5, 4.5);
            }
        }
        CHECK(jc.target_extra_depth == 0);
        CHECK(jc.ConsumeJustDisabled());
    }

    ++g_passed;
}

static void test_amf_encoder_policy_and_fallback_ladder() {
    using namespace pyrolinkvr::hwcodec;

    // 1. Vendor ID and 10-bit codec eligibility
    CHECK(IsAmdPciVendor(0x1002u));
    CHECK(!IsAmdPciVendor(0x10DEu));
    CHECK(!SupportsAmf10BitCodec(1)); // H.264 stays 8-bit
    CHECK(SupportsAmf10BitCodec(2));  // HEVC 10-bit
    CHECK(SupportsAmf10BitCodec(3));  // AV1 10-bit

    // 1b. NVENC horizontal slicing & multi-engine P2 ULL policy
    CHECK(RecommendedNvEncSliceCount(1, 3840u, 2064u) == 4u);
    CHECK(RecommendedNvEncSliceCount(2, 3840u, 2064u) == 4u);
    CHECK(RecommendedNvEncSliceCount(3, 3840u, 2064u) == 0u);
    CHECK(RecommendedNvEncSliceCount(2, 1280u, 720u) == 0u);
    CHECK(!ShouldPreferNvEncPresetP2(true, 1, false));
    CHECK(ShouldPreferNvEncPresetP2(true, 2, false));
    CHECK(ShouldPreferNvEncPresetP2(true, 1, true));
    CHECK(!ShouldPreferNvEncPresetP2(false, 2, true));
    CHECK(!ShouldPreferHybridPeriphQualityPreset(1, false));
    CHECK(!ShouldPreferHybridPeriphQualityPreset(2, false));
    CHECK(ShouldPreferHybridPeriphQualityPreset(1, true));
    CHECK(ShouldPreferHybridPeriphQualityPreset(2, true));
    // Hybrid View 0 periphery gets 4x frame VBV (vs 2x on focus/single-stream) to absorb IDRs & turns.
    CHECK(ComputeNvEncVbvBits(80'000'000u, 80, /*is_focus=*/true) == 2'000'000u);
    CHECK(ComputeNvEncVbvBits(80'000'000u, 80, /*is_focus=*/false) == 4'000'000u);

    // 1c. Automatic GPU + headset + refresh-rate stereo pixel budget & warmup calibration
    CHECK(ComputeHardwareAutoStereoPixelBudget(2, true, true, false, 2, 90, 3) == 8'000'000u);  // Multi-NVENC + Quest 3
    CHECK(ComputeHardwareAutoStereoPixelBudget(1, true, true, false, 2, 90, 3) == 6'200'000u);  // Ada single-NVENC + Quest 3
    CHECK(ComputeHardwareAutoStereoPixelBudget(1, false, true, false, 2, 90, 3) == 5'200'000u); // Ampere single-NVENC (RTX 3080) + Quest 3
    CHECK(ComputeHardwareAutoStereoPixelBudget(2, true, true, false, 2, 90, 2) == 3'800'000u);  // Quest 2 decoder cap overrides RTX 5090
    CHECK(ComputeHardwareAutoStereoPixelBudget(2, true, true, false, 2, 120, 3) == 6'000'000u); // 120 Hz scales 8 Mpx -> 6 Mpx
    CHECK(CalibratePixelBudgetFromWarmupMs(8'000'000u, 7'864'320u, 3.2, 90) == 8'000'000u);     // Fast GPU stays at ceiling
    const uint32_t rtx3080_cal = CalibratePixelBudgetFromWarmupMs(8'000'000u, 7'864'320u, 7.8, 90);
    CHECK(rtx3080_cal >= 6'000'000u && rtx3080_cal <= 6'300'000u);
    CHECK(CalibratePixelBudgetFromWarmupMs(12'000'000u, 11'759'616u, 5.8, 90) == 12'000'000u);

    // 1d. Mixed-GPU DXGI adapter ranking & CI software-adapter rejection
    const uint64_t kGb = 1024ULL * 1024ULL * 1024ULL;
    const int score_uhd770 = ScoreDxgiEncoderAdapter(0x8086u, 128ULL * 1024ULL * 1024ULL, false);
    const int score_rtx3080 = ScoreDxgiEncoderAdapter(0x10DEu, 10ULL * kGb, false);
    const int score_rx7900 = ScoreDxgiEncoderAdapter(0x1002u, 20ULL * kGb, false);
    const int score_arc770 = ScoreDxgiEncoderAdapter(0x8086u, 16ULL * kGb, false);
    CHECK(score_rtx3080 > score_rx7900 && score_rx7900 > score_arc770 && score_arc770 > score_uhd770);
    CHECK(score_uhd770 > 0); // Intel-only machines still work via QSV MFT
    CHECK(ScoreDxgiEncoderAdapter(0x1414u, 0ULL, false) < 0); // Microsoft Basic Render Driver
    CHECK(ScoreDxgiEncoderAdapter(0x10DEu, 10ULL * kGb, true) < 0); // Software flag rejected

    // 1e. Shared ID3D11Fence Win32 -> NT object-manager path translation for D3DKMT
    const auto local_s1 = BuildSharedFenceNtPaths(L"Local\\PyrolinkVR.Fence", 1u);
    CHECK(local_s1.size() == 2u);
    CHECK(local_s1[0] == L"\\Sessions\\1\\BaseNamedObjects\\PyrolinkVR.Fence");
    CHECK(local_s1[1] == L"\\BaseNamedObjects\\PyrolinkVR.Fence");
    const auto local_s0 = BuildSharedFenceNtPaths(L"Local\\PyrolinkVR.Fence", 0u);
    CHECK(local_s0.size() == 1u && local_s0[0] == L"\\BaseNamedObjects\\PyrolinkVR.Fence");
    const auto global_s1 = BuildSharedFenceNtPaths(L"Global\\PyrolinkVR.Fence", 1u);
    CHECK(global_s1.size() == 1u && global_s1[0] == L"\\BaseNamedObjects\\PyrolinkVR.Fence");
    const auto rooted = BuildSharedFenceNtPaths(L"\\Sessions\\2\\BaseNamedObjects\\Custom", 1u);
    CHECK(rooted.size() == 1u && rooted[0] == L"\\Sessions\\2\\BaseNamedObjects\\Custom");

    // 2. Pre-RDNA fallback ladder always tries UltraLowLatency first, then LowLatency
    const auto ladder = BuildAmfUsageFallbackOrder();
    CHECK(ladder[0] == AmfLatencyTier::UltraLowLatency);
    CHECK(ladder[1] == AmfLatencyTier::LowLatency);

    // 3. Per-view preset selection keeps peripheral fast and focus balanced within budget
    CHECK(SelectAmfPresetTier(false, 960, 1040, 90) == AmfPresetTier::Speed);
    CHECK(SelectAmfPresetTier(true, 1280, 1280, 90) == AmfPresetTier::Balanced);
    CHECK(SelectAmfPresetTier(true, 1600, 1730, 90) == AmfPresetTier::Speed);

    // 4. 2x per-frame VBV calculation and safe bounds
    CHECK(ComputeAmfVbvBits(40'000'000, 80) == 1'000'000LL);
    CHECK(ComputeAmfVbvBits(2'000'000, 144) == 131072LL);
    CHECK(FormatAmfBackendInfo(AmfLatencyTier::UltraLowLatency, AmfPresetTier::Balanced, true, true) ==
          "AMF ULL Bal 10b AQ 2xVBV");
    CHECK(FormatAmfBackendInfo(AmfLatencyTier::LowLatency, AmfPresetTier::Speed, false, false) ==
          "AMF LL Spd 8b 2xVBV");

    // 5. AMF slice/tile-row count & 2-frame max AU budget
    CHECK(RecommendedAmfSliceCount(1, 1920u, 1080u) == 4u);
    CHECK(RecommendedAmfSliceCount(2, 3840u, 2064u) == 4u);
    CHECK(RecommendedAmfSliceCount(3, 3840u, 2064u) == 4u);
    CHECK(RecommendedAmfSliceCount(2, 640u, 360u) == 1u);
    CHECK(ComputeAmfMaxAuBits(180'000'000, 90) == 4'000'000LL);
    CHECK(FormatAmfBackendInfo(AmfLatencyTier::UltraLowLatency, AmfPresetTier::Balanced, true, true, 4u, true) ==
          "AMF ULL Bal 10b AQ slices=4 maxAU 2xVBV");
    ++g_passed;
}

static void test_mediacodec_csd_extraction_and_qualcomm_tuning() {
    using namespace pyrolinkvr;

    // 1. Safe operating rate (2x fps clamped to [120, 288] so Qualcomm never over-reserves)
    CHECK(ComputeMediaCodecOperatingRate(72.0f) == 144);
    CHECK(ComputeMediaCodecOperatingRate(90.0f) == 180);
    CHECK(ComputeMediaCodecOperatingRate(120.0f) == 240);
    CHECK(ComputeMediaCodecOperatingRate(0.0f) == 180);
    CHECK(ComputeMediaCodecOperatingRate(240.0f) == 288);
    const auto turbo_ops = BuildMediaCodecOperatingRateCandidates(80.0f, /*single_view=*/true);
    CHECK(turbo_ops.size() == 3u && turbo_ops[0] == 1000 && turbo_ops[1] == 480 && turbo_ops[2] == 160);
    const auto multi_ops = BuildMediaCodecOperatingRateCandidates(80.0f, /*single_view=*/false);
    CHECK(multi_ops.size() == 1u && multi_ops[0] == 160);
    CHECK(ComputeMediaCodecBitrateHintBps(true) == 250'000'000);

    // 2. 3-tier Qualcomm low-latency tuning ladder vs 2-tier non-QTI ladder
    const auto qti_ladder = BuildMediaCodecTuningLadder(true);
    CHECK(qti_ladder.size() == 3u);
    CHECK(qti_ladder[0].set_qti_low_latency && !qti_ladder[0].set_qti_picture_order);
    CHECK(!qti_ladder[1].set_qti_low_latency && qti_ladder[1].set_low_latency);
    CHECK(!qti_ladder[2].set_low_latency);
    CHECK(BuildMediaCodecTuningLadder(false).size() == 2u);

    // 3. H.264 Annex-B SPS(7) -> csd-0 and PPS(8) -> csd-1 extraction (stops before IDR slice 5)
    const uint8_t h264_idr[] = {
        0x00, 0x00, 0x00, 0x01, 0x67, 0x64, 0x00, 0x33, // SPS (type 7)
        0x00, 0x00, 0x00, 0x01, 0x68, 0xEE, 0x3C, 0x80, // PPS (type 8)
        0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x01, // IDR (type 5)
    };
    std::vector<uint8_t> csd0, csd1;
    CHECK(IsBitstreamKeyframe(VideoCodecId::H264, h264_idr, sizeof(h264_idr)));
    CHECK(ExtractAnnexBCsd(VideoCodecId::H264, h264_idr, sizeof(h264_idr), csd0, csd1));
    CHECK(csd0.size() == 8u && csd0[4] == 0x67);
    CHECK(csd1.size() == 8u && csd1[4] == 0x68);

    // 4. HEVC Annex-B VPS(32)+SPS(33)+PPS(34) -> csd-0 extraction
    const uint8_t hevc_idr[] = {
        0x00, 0x00, 0x00, 0x01, 0x40, 0x01, 0xAA,       // VPS (type 32: 0x40 >> 1 = 32)
        0x00, 0x00, 0x00, 0x01, 0x42, 0x01, 0xBB,       // SPS (type 33: 0x42 >> 1 = 33)
        0x00, 0x00, 0x01,       0x44, 0x01, 0xCC,       // PPS (type 34: 0x44 >> 1 = 34)
        0x00, 0x00, 0x00, 0x01, 0x26, 0x01, 0xDD,       // IDR_W_RADL (type 19)
    };
    CHECK(IsBitstreamKeyframe(VideoCodecId::Hevc, hevc_idr, sizeof(hevc_idr)));
    CHECK(ExtractAnnexBCsd(VideoCodecId::Hevc, hevc_idr, sizeof(hevc_idr), csd0, csd1));
    CHECK(csd0.size() == 20u && csd1.empty());

    // 5. AV1 OBU_TEMPORAL_DELIMITER (type 2, size 0) followed by OBU_SEQUENCE_HEADER (type 1)
    const uint8_t av1_key[] = {0x12, 0x00, 0x0A, 0x04, 0x00, 0x00, 0x00, 0x00};
    const uint8_t av1_inter[] = {0x12, 0x00, 0x32, 0x02, 0x10, 0x20}; // OBU_FRAME (type 6) only
    CHECK(IsBitstreamKeyframe(VideoCodecId::Av1, av1_key, sizeof(av1_key)));
    CHECK(!IsBitstreamKeyframe(VideoCodecId::Av1, av1_inter, sizeof(av1_inter)));

    // 6. MediaCodec AImage timestamp sync + passive PTS timing ring
    CHECK(!IsAhbTimestampCurrent(11'111'000LL, 22'222LL)); // N-1 stale frame
    CHECK(IsAhbTimestampCurrent(22'222'000LL, 22'222LL));  // exact current frame
    CHECK(IsAhbTimestampCurrent(22'000'000LL, 22'222LL));  // within 0.5 ms rounding tolerance
    CHECK(IsAhbTimestampCurrent(33'333'000LL, 22'222LL));  // newer frame
    MediaCodecPtsTimingRing ring{};
    ring.RecordPush(11'111LL, 100'000'000LL);
    ring.RecordPush(22'222LL, 111'111'000LL);
    ring.RecordPush(33'333LL, 122'222'000LL);
    double dec_ms = 0.0;
    CHECK(ring.LookupDecodeMs(22'222LL, 116'611'000LL, dec_ms));
    CHECK(std::fabs(dec_ms - 5.5) < 0.01);
    CHECK(!ring.LookupDecodeMs(99'999LL, 130'000'000LL, dec_ms));
    CHECK(ComputeMediaCodecFrameWaitMs(80.0f, true) == 60);
    CHECK(ComputeMediaCodecFrameWaitMs(80.0f, false) == 19);
    CHECK(ComputeMediaCodecFrameWaitMs(90.0f, false) == 18);
    CHECK(ComputeMediaCodecInputWaitMs(80.0f) == 25);
    CHECK(ComputeMediaCodecInputWaitMs(90.0f) == 23);
    MediaCodecPtsMetaRing<int> meta_ring{};
    meta_ring.Record(11'111LL, 101);
    meta_ring.Record(22'222LL, 202);
    int matched_val = 0;
    CHECK(meta_ring.Lookup(11'111LL, matched_val) && matched_val == 101);
    CHECK(meta_ring.Lookup(22'300LL, matched_val) && matched_val == 202);
    CHECK(!meta_ring.Lookup(99'999LL, matched_val));

    // 6. Active AHB UV scale maps active height inside padded decoder buffers (e.g. 1080 in 1088)
    float sx = 0.0f, sy = 0.0f;
    ComputeActiveAhbUvScale(1920, 1080, 1920, 1088, sx, sy);
    CHECK(std::fabs(sx - 1.0f) < 1e-5f);
    CHECK(std::fabs(sy - (1080.0f / 1088.0f)) < 1e-5f);
    ++g_passed;
}

static void test_single_stream_foveation_warp_roundtrip_and_qpmap() {
    using namespace pyrolinkvr;

    // 1. Exact analytical forward <-> inverse round-trip across [0, 1] for symmetric & off-center gaze
    const float anchors[] = {0.0f, 0.15f, 0.275f, 0.42f, 0.55f};
    for (float a : anchors) {
        const float f = 0.45f;
        const float s = 0.30f;
        for (int i = 0; i <= 100; ++i) {
            const float u = static_cast<float>(i) * 0.01f;
            const float e = ForwardFoveationWarpAxis(u, a, f, s);
            const float u_back = InverseFoveationWarpAxis(e, a, f, s);
            CHECK(std::fabs(u_back - u) < 1e-5f);
            const float e_back = ForwardFoveationWarpAxis(u_back, a, f, s);
            CHECK(std::fabs(e_back - e) < 1e-5f);
        }
        const float f_lo = ForwardFoveationWarpAxis(a + 0.05f, a, f, s);
        const float f_hi = ForwardFoveationWarpAxis(a + 0.15f, a, f, s);
        CHECK((f_hi - f_lo) > 0.15f);
    }

    // 2. Hardware-safe 4K warped stereo extents for Quest 3 (3560x3848/eye) & Play For Dream MR (6312x5840/eye)
    uint32_t sw = 0, sh = 0;
    ComputeSingleStreamWarpedStereoExtent(3560, 3848, sw, sh);
    CHECK((sw % 64u) == 0u && (sh % 64u) == 0u);
    CHECK(sw == 3840u && sh == 2048u);
    CHECK(static_cast<uint64_t>(sw) * sh <= 8'000'000ULL);
    // Verify true ~1:1 linear pixel density inside Quest 3's 0.42 fovea (s=0.20)
    const float q3_span = 0.42f + (1.0f - 0.42f) * 0.20f;
    const float q3_fovea_px = (static_cast<float>(sw) * 0.5f) * (0.42f / q3_span);
    const float q3_native_fovea_px = 3560.0f * 0.42f;
    CHECK(q3_fovea_px >= q3_native_fovea_px * 0.98f);

    ComputeSingleStreamWarpedStereoExtent(6312, 5840, sw, sh);
    CHECK((sw % 64u) == 0u && (sh % 64u) == 0u);
    CHECK(sw <= 3840u && sh <= 2160u);
    CHECK(static_cast<uint64_t>(sw) * sh <= 8'000'000ULL);

    // 3. 20-byte SingleStreamWarpHeader binary pack/unpack round-trip
    SingleWarpParams wp{0.22f, 0.31f, 0.29f, 0.26f, 0.45f, 0.30f, 0.32f, /*pc_cas_applied=*/true};
    uint8_t hdr[kSingleWarpHeaderSize]{};
    WriteSingleStreamWarpHeader(hdr, 3216u, 1736u, /*ycocg=*/false, wp);
    uint16_t rw = 0, rh = 0;
    bool has_c = false, yc = true;
    SingleWarpParams out_wp{};
    CHECK(ParseSingleStreamWarpHeader(hdr, sizeof(hdr), rw, rh, has_c, yc, out_wp));
    CHECK(rw == 3216u && rh == 1736u && has_c && !yc && out_wp.pc_cas_applied);
    CHECK(pyrolinkvr::hwcodec::ComputePcPreEncodeCasStrength(true, 180.0, 2) > 0.1f);
    CHECK(pyrolinkvr::hwcodec::ComputePcPreEncodeCasStrength(true, 120.0, 2) == 0.0f);
    CHECK(pyrolinkvr::hwcodec::ComputePcPreEncodeCasStrength(true, 180.0, 1) == 0.0f);
    CHECK(pyrolinkvr::hwcodec::ComputePcPreEncodeCasStrength(true, 220.0, 1) > 0.1f);
    CHECK(pyrolinkvr::hwcodec::ComputePcPreEncodeCasStrength(false, 250.0, 2) == 0.0f);
    CHECK(std::fabs(out_wp.left_ax - wp.left_ax) < 1e-4f);
    CHECK(std::fabs(out_wp.right_ay - wp.right_ay) < 1e-4f);
    CHECK(std::fabs(out_wp.fovea_frac - wp.fovea_frac) < 1e-4f);
    CHECK(std::fabs(out_wp.effective_fovea_y() - wp.fovea_frac) < 1e-4f);

    // 3b. Rectangular fovea (fovea_x != fovea_y) packs into 20B header via bit 14 flag
    SingleWarpParams rect_wp{0.20f, 0.32f, 0.25f, 0.30f, 0.55f, 0.25f, 0.25f, true, 0.30f};
    uint8_t rect_hdr[kSingleWarpHeaderSize]{};
    WriteSingleStreamWarpHeader(rect_hdr, 3200u, 1728u, /*ycocg=*/false, rect_wp);
    SingleWarpParams out_rect{};
    CHECK(ParseSingleStreamWarpHeader(rect_hdr, sizeof(rect_hdr), rw, rh, has_c, yc, out_rect));
    CHECK(rw == 3200u && rh == 1728u && out_rect.pc_cas_applied);
    CHECK(std::fabs(out_rect.effective_fovea_x() - 0.55f) < 0.005f);
    CHECK(std::fabs(out_rect.effective_fovea_y() - 0.30f) < 0.005f);

    // 4. Dual-eye stereo warped QP delta map: 0 in both fovea centers, >= +4 in far corners
    std::vector<int8_t> qmap;
    BuildStereoWarpedQpDeltaMap(3200u, 1728u, 32u, wp, int8_t(6), qmap);
    const size_t bw = 100u, bh = 54u;
    CHECK(qmap.size() == bw * bh);
    CHECK(qmap[(bh / 2u) * bw + 25u] == 0);
    CHECK(qmap[(bh / 2u) * bw + 75u] == 0);
    CHECK(qmap[0] >= 4);
    CHECK(qmap[(bh - 1u) * bw + (bw - 1u)] >= 4);

    // 5. Unwarped (density = 1.0) collapses forward & inverse warp to exact identity u -> u
    for (int i = 0; i <= 20; ++i) {
        const float u = static_cast<float>(i) * 0.05f;
        CHECK(std::fabs(ForwardFoveationWarpAxis(u, 0.25f, 0.50f, 1.00f) - u) < 1e-5f);
        CHECK(std::fabs(InverseFoveationWarpAxis(u, 0.25f, 0.50f, 1.00f) - u) < 1e-5f);
    }

    // 6. Hybrid peripheral periodic IDR policy (infinite GOP by default; explicit env override still honored)
    CHECK(pyrolinkvr::hwcodec::ComputePeriodicIdrIntervalFrames(/*is_focus=*/true, 80, -1) == 0u);
    CHECK(pyrolinkvr::hwcodec::ComputePeriodicIdrIntervalFrames(/*is_focus=*/true, 90, 5) == 0u);
    CHECK(pyrolinkvr::hwcodec::ComputePeriodicIdrIntervalFrames(/*is_focus=*/false, 80, -1) == 0u);
    CHECK(pyrolinkvr::hwcodec::ComputePeriodicIdrIntervalFrames(/*is_focus=*/false, 90, -1) == 0u);
    CHECK(pyrolinkvr::hwcodec::ComputePeriodicIdrIntervalFrames(/*is_focus=*/false, 80, 0) == 0u);
    CHECK(pyrolinkvr::hwcodec::ComputePeriodicIdrIntervalFrames(/*is_focus=*/false, 80, 1) == 160u);
    CHECK(pyrolinkvr::hwcodec::ComputePeriodicIdrIntervalFrames(/*is_focus=*/false, 80, 10) == 800u);
    CHECK(pyrolinkvr::hwcodec::ComputePeriodicIdrIntervalFrames(/*is_focus=*/false, 80, 300) == 9600u);
    CHECK(pyrolinkvr::hwcodec::ComputePeriodicIdrIntervalFrames(/*is_focus=*/false, 207, 10) == 2070u);
    CHECK(pyrolinkvr::hwcodec::ComputePeriodicIdrIntervalFrames(/*is_focus=*/false, 240, 10) == 2400u);
    CHECK(!pyrolinkvr::hwcodec::ShouldTriggerPeriodicIdr(799u, 0u, 800u));
    CHECK(pyrolinkvr::hwcodec::ShouldTriggerPeriodicIdr(800u, 0u, 800u));
    CHECK(!pyrolinkvr::hwcodec::ShouldTriggerPeriodicIdr(850u, 500u, 800u));
    CHECK(pyrolinkvr::hwcodec::ShouldTriggerPeriodicIdr(1300u, 500u, 800u));
    CHECK(!pyrolinkvr::hwcodec::ShouldTriggerPeriodicIdr(9999u, 0u, 0u));
    ++g_passed;
}

static void test_hmd_standby_flag_and_wake_policy() {
    using namespace pyrolinkvr::bridge;
    Config cfg{};
    PoseState pose{};
    std::atomic<bool> in_standby{false};
    Hmd hmd(cfg, &pose, DeviceSpecs{});
    hmd.set_standby_flag(&in_standby);

    // Disconnected headset: standby is NOT blocked, EnterStandby records standby state.
    pose.hmd_connected.store(false, std::memory_order_release);
    CHECK(!hmd.is_standby_blocked());
    hmd.EnterStandby();
    CHECK(in_standby.load(std::memory_order_acquire));

    // Connected headset: standby IS blocked, EnterStandby auto-clears standby flag.
    pose.hmd_connected.store(true, std::memory_order_release);
    CHECK(hmd.is_standby_blocked());
    hmd.EnterStandby();
    CHECK(!in_standby.load(std::memory_order_acquire));
    ++g_passed;
}

static void test_yvr_seated_floor_calibration_policy() {
    using namespace pyrolinkvr;
    // Seated DCS/sim pilot (1.00-1.24 m) must NOT be lifted up to 1.65 m.
    CHECK(ComputeYvrAutoFloorOffset(1.12f, /*has_stage_y=*/true, 1.12f) == 0.0f);
    CHECK(ComputeYvrAutoFloorOffset(1.12f, /*has_stage_y=*/false, 0.0f) == 0.0f);
    CHECK(ComputeYvrAutoFloorOffset(0.95f, /*has_stage_y=*/false, 0.0f) == 0.0f);
    // STAGE and LOCAL_FLOOR agreeing at 0.91 m trusts calibrated floor.
    CHECK(ComputeYvrAutoFloorOffset(0.91f, /*has_stage_y=*/true, 0.92f) == 0.0f);
    // Legacy YVR ~0.82 m floor quirk still gets lifted to 1.65 m.
    CHECK(std::fabs(ComputeYvrAutoFloorOffset(0.82f, /*has_stage_y=*/false, 0.0f) - 0.83f) < 1e-4f);
    // High unsettled wake (2.40 m) applies negative offset.
    CHECK(std::fabs(ComputeYvrAutoFloorOffset(2.40f, /*has_stage_y=*/false, 0.0f) - (-0.75f)) < 1e-4f);
    // Stale positive offset clears once seated or standing eye height (>= 0.95 m) is seen.
    CHECK(ShouldClearYvrFloorOffset(1.08f, +0.55f, true, 0.82f));
    CHECK(!ShouldClearYvrFloorOffset(0.82f, +0.83f, true, 0.82f));
    // Stale negative offset clears on silent settle step down to seated (1.12 m) or standing (1.65 m).
    CHECK(ShouldClearYvrFloorOffset(1.12f, -0.75f, true, 2.40f));
    CHECK(ShouldClearYvrFloorOffset(1.65f, -0.75f, true, 2.40f));
    CHECK(!ShouldClearYvrFloorOffset(2.35f, -0.75f, true, 2.40f));
    ++g_passed;
}

int main() {
    test_device_traits();
    test_controller_selection_isolates_headsets();
    test_vr_math_and_grip_manifest();
    test_transport_handshake_and_fec();
    test_vsync_phase_slew();
    test_circular_phase_and_slack_unwrap();
    test_partial_prefix_and_pyrowave_trim();
    test_repeat_cause_b3_and_buffered_grace();
    test_client_log_slicing();
    test_log_control_wire_bytes();
    test_wifi_telemetry_ring_and_events();
    test_replay_window();
    test_idn1_keypair_and_trailer();
    test_framed_tcp_socket_loopback();
    test_gaze_sanitization_and_steam_frame_traits();
    test_linux_settings_atomic_roundtrip();
    test_valve_hand_skeleton_reference();
    test_version_normalization_and_ver1_handshake();
    test_steam_frame_crypto_and_refresh_policy();
    test_aes_precomputed_state_and_huds_wire();
    test_key_epoch_rotation_and_replay_window();
    test_framed_tcp_partial_chunk_nonblocking();
    test_framed_tcp_48kb_roundtrip();
    test_receive_loop_48kb_plaintext_buffer_roundtrip();
    test_lighthouse_finger_splice_and_occlusion_blend();
    test_lighthouse_synthetic_neutral_skeleton_splice();
    test_lighthouse_external_controller_identity_filter();
    test_lighthouse_host_hook_idempotency_and_identity();
    test_lighthouse_optical_splay_damping_and_curl_gain();
    test_lighthouse_capacitive_priority_and_optical_fallback();
    test_lighthouse_reset_slots_clears_stale_handles();
    test_lighthouse_external_haptics_scaling();
    test_compute_safe_eye_target_wide_fov_and_standard();
    test_split_decode_timing_union_and_critical_path();
    test_speed_test_settled_per_tier_scoring();
    test_amf_encoder_policy_and_fallback_ladder();
    test_mediacodec_csd_extraction_and_qualcomm_tuning();
    test_single_stream_foveation_warp_roundtrip_and_qpmap();
    test_hmd_standby_flag_and_wake_policy();
    test_yvr_seated_floor_calibration_policy();
    // Hybrid Foveated Codec (HEVC Periphery + PyroWave Focus) policy & view-mask checks
    {
        CHECK(pyrolinkvr::IsHybridCodec(pyrolinkvr::VideoCodecId::HybridHevcPyroWave));
        CHECK(!pyrolinkvr::IsInterFrameCodec(pyrolinkvr::VideoCodecId::HybridHevcPyroWave));
        CHECK(pyrolinkvr::IsViewInterFrame(pyrolinkvr::VideoCodecId::HybridHevcPyroWave, 0));
        CHECK(!pyrolinkvr::IsViewInterFrame(pyrolinkvr::VideoCodecId::HybridHevcPyroWave, 2));
        CHECK(!pyrolinkvr::IsViewInterFrame(pyrolinkvr::VideoCodecId::HybridHevcPyroWave, 3));
        CHECK(pyrolinkvr::ExpectedViewMask(pyrolinkvr::VideoCodecId::HybridHevcPyroWave, true, false) == 0xDu);
        CHECK(pyrolinkvr::ExpectedViewMask(pyrolinkvr::VideoCodecId::PyroWave, true, false) == 0xFu);
        CHECK(pyrolinkvr::ExpectedViewMask(pyrolinkvr::VideoCodecId::Hevc, true, true) == 0x1u);

        int32_t pbps = 0, fbps = 0;
        pyrolinkvr::hwcodec::SplitHybridBitrateBps(180'000'000, pbps, fbps);
        CHECK(pbps == 45'000'000 && fbps == 135'000'000);
        pyrolinkvr::hwcodec::SplitHybridBitrateBps(400'000'000, pbps, fbps);
        CHECK(pbps == 50'000'000 && fbps == 350'000'000);

        uint32_t sw = 0, sh = 0;
        pyrolinkvr::hwcodec::ComputeHybridPeriphStereoExtent(6528u, 5024u, sw, sh);
        CHECK((sw % 64u) == 0u && (sh % 64u) == 0u);
        CHECK(sw <= 3200u && sh <= 1280u && uint64_t(sw) * sh <= 4'200'000ULL);
        ++g_passed;
    }
    // Hybrid View-0 strict monotonic pre-push & out-of-order / duplicate guard
    {
        pyrolinkvr::HybridPeriphOrderGuard g{};
        // Normal sequential pre-push -> skip full push -> next frame normal push.
        CHECK(g.CanPrePush(1));
        g.RecordPrePush(1, 100);
        CHECK(g.HasPrePushInFlight());
        // Cannot pre-push frame 2 while frame 1 pre-push is still in flight.
        CHECK(!g.CanPrePush(2));
        CHECK(g.EvaluateFullFrame(1, 100) == pyrolinkvr::HybridPeriphPushAction::SkipAlreadyPrePushed);
        CHECK(!g.HasPrePushInFlight());
        CHECK(g.last_pushed_seq == 1);
        // Cannot pre-push frame 3 skipping frame 2.
        CHECK(!g.CanPrePush(3));
        CHECK(g.CanPrePush(2));
        // Normal full-frame push of frame 2 (without pre-push).
        CHECK(g.EvaluateFullFrame(2, 101) == pyrolinkvr::HybridPeriphPushAction::PushNormal);
        g.RecordFullPush(2);
        // Duplicate or older out-of-order frame is strictly blocked (DropAndResetToIdr).
        CHECK(g.EvaluateFullFrame(2, 101) == pyrolinkvr::HybridPeriphPushAction::DropAndResetToIdr);
        CHECK(g.EvaluateFullFrame(1, 100) == pyrolinkvr::HybridPeriphPushAction::DropAndResetToIdr);
        // Forward sequence gap (frame 4 after frame 2) triggers ResetAllowIfIdr.
        CHECK(g.EvaluateFullFrame(4, 103) == pyrolinkvr::HybridPeriphPushAction::ResetAllowIfIdr);
        g.Reset();
        CHECK(g.EvaluateFullFrame(4, 103) == pyrolinkvr::HybridPeriphPushAction::PushNormal);
        g.RecordFullPush(4);
        // Mismatched dangling pre-push (frame 5 pre-pushed, frame 6 arrives instead) blocks push.
        CHECK(g.CanPrePush(5));
        g.RecordPrePush(5, 104);
        CHECK(g.EvaluateFullFrame(6, 105) == pyrolinkvr::HybridPeriphPushAction::DropAndResetToIdr);
        CHECK(g.EvaluateFullFrame(5, 999) == pyrolinkvr::HybridPeriphPushAction::DropAndResetToIdr);
        g.Reset();
        CHECK(!g.HasPrePushInFlight() && g.last_pushed_seq == 0);
        // Tier-1 Hybrid skip_all frame advances contiguous seq without falsely tripping gap IDR.
        g.AdvanceOverSkippedFrame(1); // Idle guard (last_pushed_seq == 0) must not advance.
        CHECK(g.last_pushed_seq == 0);
        g.RecordFullPush(10);
        g.AdvanceOverSkippedFrame(11); // Contiguous skip advances cursor 10 -> 11.
        CHECK(g.last_pushed_seq == 11);
        CHECK(g.CanPrePush(12));
        CHECK(g.EvaluateFullFrame(12, 200) == pyrolinkvr::HybridPeriphPushAction::PushNormal);
        g.AdvanceOverSkippedFrame(14); // Non-contiguous skip after lost frames must NOT mask gap.
        CHECK(g.last_pushed_seq == 11);
        CHECK(g.EvaluateFullFrame(15, 203) == pyrolinkvr::HybridPeriphPushAction::ResetAllowIfIdr);
        g.Reset();
        // Host-stamped 32-bit pic_seq catches 100%-lost P-frames and UDP reordering even when local seq is contiguous.
        const uint8_t hdr_seq[12] = {0x34, 0x12, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0};
        CHECK(pyrolinkvr::ReadHybridPeriphPicSeq(hdr_seq, sizeof(hdr_seq)) == 0x1234u);
        CHECK(pyrolinkvr::ReadHybridPeriphPicSeq(hdr_seq, 2u) == 0u);
        const uint64_t ps1 = g.ResolveOrderSeq(/*local=*/1, /*host_pic_seq=*/50);
        CHECK(ps1 == 50u && g.using_host_pic_seq);
        CHECK(g.EvaluateFullFrame(ps1, 500) == pyrolinkvr::HybridPeriphPushAction::PushNormal);
        g.RecordFullPush(ps1);
        // Skip frames must not advance cursor when host pic_seq mode is active.
        g.AdvanceOverSkippedFrame(51);
        CHECK(g.last_pushed_seq == 50u);
        // Frame 51 dropped 100% in flight -> Frame 52 arrives with local seq=2, host pic_seq=52 -> caught as gap!
        const uint64_t ps3 = g.ResolveOrderSeq(/*local=*/2, /*host_pic_seq=*/52);
        CHECK(g.EvaluateFullFrame(ps3, 502) == pyrolinkvr::HybridPeriphPushAction::ResetAllowIfIdr);
        // Out-of-order Wi-Fi packet (host pic_seq=49 after 50) -> blocked as DropAndResetToIdr!
        const uint64_t ps_old = g.ResolveOrderSeq(/*local=*/3, /*host_pic_seq=*/49);
        CHECK(g.EvaluateFullFrame(ps_old, 499) == pyrolinkvr::HybridPeriphPushAction::DropAndResetToIdr);
        g.Reset();
        CHECK(!g.using_host_pic_seq);
        ++g_passed;
    }
    // MediaCodec async error recovery rate-limiter & per-headset chaperone universe ID
    {
        pyrolinkvr::MediaCodecErrorRecoveryTracker rt{};
        CHECK(rt.CanBeginRecovery(1000.0));
        CHECK(rt.recoveries_in_window == 0); // CanBeginRecovery must not mutate state
        CHECK(rt.TryBeginRecovery(1000.0));
        // Cooldown blocks immediate back-to-back retry (< 2000 ms).
        CHECK(!rt.CanBeginRecovery(1500.0));
        CHECK(!rt.TryBeginRecovery(1500.0));
        CHECK(rt.CanBeginRecovery(3500.0));
        CHECK(rt.TryBeginRecovery(3500.0));
        CHECK(rt.TryBeginRecovery(6000.0));
        // 4th attempt inside 60 s window is rejected.
        CHECK(!rt.CanBeginRecovery(10000.0));
        CHECK(!rt.TryBeginRecovery(10000.0));
        // After 60 s rolling window expires, recovery budget resets.
        CHECK(rt.CanBeginRecovery(62000.0));
        CHECK(rt.TryBeginRecovery(62000.0));
        rt.Reset();
        CHECK(rt.recoveries_in_window == 0);

        using pyrolinkvr::bridge::ComputeHeadsetUniverseId;
        using pyrolinkvr::bridge::default_chaperone_json;
        using pyrolinkvr::bridge::kUniverseId;
        CHECK(ComputeHeadsetUniverseId("") == kUniverseId);
        CHECK(ComputeHeadsetUniverseId("PyrolinkVR HMD") == kUniverseId);
        const uint64_t u_q3 = ComputeHeadsetUniverseId("Meta Quest 3");
        const uint64_t u_pfd = ComputeHeadsetUniverseId("Play For Dream MR");
        const uint64_t u_qp = ComputeHeadsetUniverseId("Meta Quest Pro");
        CHECK(u_q3 != kUniverseId && u_pfd != kUniverseId && u_qp != kUniverseId);
        CHECK(u_q3 != u_pfd && u_q3 != u_qp && u_pfd != u_qp);
        CHECK(ComputeHeadsetUniverseId("Meta Quest 3") == u_q3);
        CHECK(default_chaperone_json(u_q3).find(std::to_string(u_q3)) != std::string::npos);
        ++g_passed;
    }
    // Headset status.json formatting, state normalization, JSON escaping, and atomic write
    {
        CHECK(pyrolinkvr::NormalizeClientStatusState("") == "idle");
        CHECK(pyrolinkvr::NormalizeClientStatusState("awaiting pairing approval on PC") == "awaiting_pairing");
        CHECK(pyrolinkvr::NormalizeClientStatusState("switching codec...") == "switching_codec");
        CHECK(pyrolinkvr::NormalizeClientStatusState("reconnecting (1/3)...") == "reconnecting");
        CHECK(pyrolinkvr::NormalizeClientStatusState("streaming") == "streaming");

        const auto tmp_dir = std::filesystem::temp_directory_path();
        const auto status_path = (tmp_dir / ("pyrolinkvr_status_test_" + std::to_string(pyrolinkvr::CurrentProcessId()) + ".json")).string();
        const auto tmp_path = status_path + ".tmp";

        pyrolinkvr::ClientStatusSnapshot s1{};
        s1.pid = 4242;
        s1.state = "awaiting pairing approval on PC";
        s1.first_frame_presented = false;
        s1.host = "192.168.1.50";
        s1.transport = "wifi";
        s1.frames_presented = 0;
        s1.error = "quote \"test\"\\line\nend";
        s1.updated_ms = 1767297000123LL;
        CHECK(pyrolinkvr::WriteClientStatusFileAtomic(status_path, s1));
        CHECK(!std::filesystem::exists(tmp_path));
        {
            std::ifstream in(status_path, std::ios::binary);
            const std::string body((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
            CHECK(body.find("\"schema\": 1") != std::string::npos);
            CHECK(body.find("\"pid\": 4242") != std::string::npos);
            CHECK(body.find("\"state\": \"awaiting_pairing\"") != std::string::npos);
            CHECK(body.find("\"first_frame_presented\": false") != std::string::npos);
            CHECK(body.find("\"transport\": \"wifi\"") != std::string::npos);
            CHECK(body.find("quote \\\"test\\\"\\\\line\\nend") != std::string::npos);
        }

        // Overwrite atomically when first video frame is presented
        s1.state = "streaming";
        s1.first_frame_presented = true;
        s1.frames_presented = 1;
        s1.error.clear();
        CHECK(pyrolinkvr::WriteClientStatusFileAtomic(status_path, s1));
        CHECK(!std::filesystem::exists(tmp_path));
        {
            std::ifstream in(status_path, std::ios::binary);
            const std::string body((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
            CHECK(body.find("\"state\": \"streaming\"") != std::string::npos);
            CHECK(body.find("\"first_frame_presented\": true") != std::string::npos);
            CHECK(body.find("\"frames_presented\": 1") != std::string::npos);
        }
        std::error_code ec;
        std::filesystem::remove(status_path, ec);

        CHECK(pyrolinkvr::ClampStatusHeartbeatIntervalMs(0) == 0);
        CHECK(pyrolinkvr::ClampStatusHeartbeatIntervalMs(-500) == 0);
        CHECK(pyrolinkvr::ClampStatusHeartbeatIntervalMs(250) == 1000);
        CHECK(pyrolinkvr::ClampStatusHeartbeatIntervalMs(5000) == 5000);
        CHECK(pyrolinkvr::ClampStatusHeartbeatIntervalMs(120000) == 60000);
        CHECK(!pyrolinkvr::ShouldEmitStatusHeartbeat(false, 5000, 10000.0, 0.0));
        CHECK(!pyrolinkvr::ShouldEmitStatusHeartbeat(true, 0, 10000.0, 0.0));
        CHECK(!pyrolinkvr::ShouldEmitStatusHeartbeat(true, 5000, 14999.0, 10000.0));
        CHECK(pyrolinkvr::ShouldEmitStatusHeartbeat(true, 5000, 15000.0, 10000.0));
        std::string stop_st, stop_err;
        pyrolinkvr::ResolveClientStopStatus("error", "no reply from host", stop_st, stop_err);
        CHECK(stop_st == "error" && stop_err == "no reply from host");
        pyrolinkvr::ResolveClientStopStatus("error", "", stop_st, stop_err);
        CHECK(stop_st == "stopped" && stop_err.empty());
        pyrolinkvr::ResolveClientStopStatus("streaming", "old warning", stop_st, stop_err);
        CHECK(stop_st == "stopped" && stop_err.empty());
        ++g_passed;
    }
    std::cout << "native_tests: " << g_passed << " suites PASSED\n";
    return 0;
}
