#define NOMINMAX
#include "device_traits.h"
#include "phase_math.h"
#include "transport.h"
#include "vr_config.h"
#include "vr_math.h"

#include <cassert>
#include <cmath>
#include <cstring>
#include <iostream>
#include <vector>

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
    CHECK(ComputeTargetLeadMs(12.5, 0.9, 0.3) < 2.7);
    CHECK_NEAR(ComputeTargetLeadMs(12.5, 0.9, 1.5), 3.95, 1e-6);
    CHECK(ComputeTargetLeadMs(12.5, 0.9, 1.5) <= 12.5 * 0.46 + 1e-6);
    const double buffered_lead = ComputeTargetLeadMs(12.5, 0.9, 2.0, /*extra_buffer_frames=*/1, false);
    CHECK(buffered_lead >= 1.5 && buffered_lead <= 3.0);
    CHECK(buffered_lead < ComputeTargetLeadMs(12.5, 0.9, 2.0, /*extra_buffer_frames=*/0, false) - 1.0);
    const double recovering_lead = ComputeTargetLeadMs(12.5, 0.9, 2.0, /*extra_buffer_frames=*/1, true);
    CHECK(recovering_lead > buffered_lead && recovering_lead <= 12.5 * 0.34);
    const double burst_buffered_lead = ComputeTargetLeadMs(
        12.5, 0.9, 2.0, /*extra_buffer_frames=*/1, false, /*rf_burst_cushion_ms=*/2.0);
    CHECK(burst_buffered_lead > buffered_lead + 1.0 && burst_buffered_lead <= 12.5 * 0.40 + 1e-6);
    CHECK(ComputeTargetLeadMs(8.33, 0.8, 1.2, 1, false, 1.5) <= 8.33 * 0.40 + 1e-6);
    CHECK(ComputeTargetLeadMs(8.33, 0.8, 1.2, 1, false) <= 8.33 * 0.24 + 1e-6); // Scales cleanly at 120 Hz
    double loose_spare = 0.0;
    const double loose_grace = ComputePostWakeGraceMs(12.5, 20.7, 6.3, true, &loose_spare);
    CHECK_NEAR(loose_grace, 5.25, 1e-6);
    CHECK_NEAR(loose_spare, 5.25, 1e-6);
    const double tight_grace = ComputePostWakeGraceMs(11.11, 13.5, 4.5, true, nullptr);
    CHECK(tight_grace > 1.5 && tight_grace < 2.0);
    CHECK_NEAR(ComputePostWakeGraceMs(12.5, 20.7, 6.3, false, nullptr), 0.4, 1e-6);
    // Transient RF stall (13.15 ms vid age on wake 0) stays grace-eligible; paused/shutdown/half-rate repeats do not.
    CHECK(IsPostWakeGraceEligible(false, 13.15, 12.5, false, 0));
    CHECK(!IsPostWakeGraceEligible(false, 13.15, 12.5, false, 1));
    CHECK(!IsPostWakeGraceEligible(false, 145.0, 12.5, false, 0));
    CHECK(IsPostWakeGraceEligible(false, 6.5, 12.5, true, 2));
    CHECK(IsPostWakeGraceEligible(true, 100.0, 12.5, false, 3));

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
    for (int i = 0; i < 2500; ++i) {
        smooth_jitter.OnNewFrame(2.5, kPeriodMs, 5.0);
    }
    CHECK(smooth_jitter.target_extra_depth == 0);
    CHECK(smooth_jitter.ConsumeJustDisabled());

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
    // Isolated repeats below burst threshold stay at 0; 4th repeat in a burst trips 0->1.
    jitter.OnBurstRepeat(kPeriodMs);
    jitter.OnBurstRepeat(kPeriodMs);
    jitter.OnBurstRepeat(kPeriodMs);
    CHECK(jitter.target_extra_depth == 0);
    jitter.OnBurstRepeat(kPeriodMs);
    CHECK(jitter.target_extra_depth == 1);
    CHECK(jitter.ConsumeJustEnabled());
    CHECK(!jitter.ConsumeJustEnabled());
    for (int i = 0; i < 960; ++i) {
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
    g_passed++;
}

} // namespace

int main() {
    test_device_traits();
    test_controller_selection_isolates_headsets();
    test_vr_math_and_grip_manifest();
    test_transport_handshake_and_fec();
    test_vsync_phase_slew();
    test_circular_phase_and_slack_unwrap();
    std::cout << "native_tests: " << g_passed << " suites PASSED\n";
    return 0;
}
