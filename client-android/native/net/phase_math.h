// Period-modular circular phase math and OpenXR display-slack unwrapping helpers.
// Shared between the Android OpenXR client and host native unit tests.
#pragma once

#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>

namespace pyrolinkvr {

// Updates the learned non-inflated OpenXR wake-to-display slack baseline (S = predictedDisplayTime - wake).
// Tracks downward rapidly when the runtime sheds extra compositor queue frames, and ignores discrete
// +k*period compositor buffer jumps (e.g. YVR 19.3 ms -> 31.8 ms) so the baseline never drifts up by +1 frame.
inline double UpdateNaturalWakeSlackMs(double current_natural_ms, double s_cur_ms,
                                       double period_ms, bool waited_post_wake) {
    if (s_cur_ms <= 0.0 || !std::isfinite(s_cur_ms)) {
        return current_natural_ms;
    }
    const double safe_period = period_ms > 0.0 ? period_ms : 12.5;
    if (current_natural_ms <= 0.0) {
        return s_cur_ms;
    }
    if (s_cur_ms < current_natural_ms) {
        // Drop rapidly when the runtime sheds a full queued frame (>= ~0.72*period), while
        // filtering transient sub-period OS late-wake dips so baseline stays representative.
        const double drop_alpha = ((current_natural_ms - s_cur_ms) >= safe_period * 0.72) ? 0.20 : 0.12;
        return current_natural_ms * (1.0 - drop_alpha) + s_cur_ms * drop_alpha;
    }
    const double diff = s_cur_ms - current_natural_ms;
    if (!waited_post_wake && diff < safe_period * 0.72) {
        const double rise_alpha = (diff > 1.5) ? 0.03 : 0.004;
        return current_natural_ms * (1.0 - rise_alpha) + s_cur_ms * rise_alpha;
    }
    return current_natural_ms;
}

// Computes the crystal-locked nominal OpenXR wakeup anchor from predictedDisplayTime while stripping
// integer-period (+k * period_ms) compositor queue jumps. Immune to both OS thread wakeup jitter and
// dynamic OpenXR compositor buffer inflation.
inline double UnwrapDisplayWakeAnchorMs(double display_deadline_ms, double s_cur_ms,
                                        double natural_wake_slack_ms, double period_ms,
                                        double fallback_wake_ms) {
    if (display_deadline_ms <= 0.0 || s_cur_ms <= 0.0 ||
        natural_wake_slack_ms <= 0.0 || period_ms <= 0.0) {
        return fallback_wake_ms;
    }
    double extra_periods = 0.0;
    const double excess = s_cur_ms - natural_wake_slack_ms;
    if (excess >= period_ms * 0.72) {
        extra_periods = std::floor((excess / period_ms) + 0.28);
    }
    const double unwrapped_deadline = display_deadline_ms - extra_periods * period_ms;
    return unwrapped_deadline - natural_wake_slack_ms;
}

// Folds a time delta onto a single display period [-period_ms/2, +period_ms/2) so a frame that
// narrowly missed wakeup N and was latched on wakeup N+1 reads as slightly late rather than ~1 period early.
inline double FoldPeriodSignedMs(double delta_ms, double period_ms) {
    if (period_ms <= 0.0 || !std::isfinite(delta_ms)) {
        return 0.0;
    }
    double wrapped = std::fmod(delta_ms, period_ms);
    if (wrapped >= 0.5 * period_ms) {
        wrapped -= period_ms;
    } else if (wrapped < -0.5 * period_ms) {
        wrapped += period_ms;
    }
    return wrapped;
}

// Unwraps a wakeup-minus-completion lead (anchor_ms - done_ms) onto [-0.25*period, +0.75*period)
// so healthy early completions up to 0.75*period before wakeup stay positive instead of folding
// to negative at +0.5*period, while post-repeat frames arriving just after missed wakeup N read
// accurately negative. When pre_wake_ready is true (TryConsume found the frame already decoded
// before xrWaitFrame returned), early leads in [0.75*period, period) are preserved in [0, period)
// rather than folded negative into [-0.25*period, 0) as fake late arrivals.
inline double UnwrapFrameLeadMs(double raw_lead_ms, double period_ms,
                                 double post_repeat_delta_ms = -1.0, bool pre_wake_ready = false) {
    if (period_ms <= 0.0 || !std::isfinite(raw_lead_ms)) {
        return 0.0;
    }
    if (post_repeat_delta_ms >= 0.0 && std::isfinite(post_repeat_delta_ms) &&
        post_repeat_delta_ms <= period_ms * 0.40) {
        return -post_repeat_delta_ms;
    }
    const double center = period_ms * 0.25;
    double unwrapped = center + FoldPeriodSignedMs(raw_lead_ms - center, period_ms);
    if (pre_wake_ready && unwrapped < 0.0 && raw_lead_ms > period_ms * 0.25) {
        unwrapped += period_ms;
    }
    return unwrapped;
}

// Computes adaptive pre-wakeup arrival lead target from period, smoothed decode time, circular
// phase spread, and any active transient RF-burst cushion. In buffered mode
// (extra_buffer_frames > 0), queue_[0] already holds a full frame period of cushion, so target
// lead stays tight on clean links and only expands temporarily during sub-period RF retry bursts.
inline double ComputeTargetLeadMs(double period_ms, double smoothed_decode_ms, double roll_std_ms,
                                  int extra_buffer_frames = 0, bool recovering_single_queue = false,
                                  double rf_burst_cushion_ms = 0.0, bool wired_lossless = false) {
    const double safe_period = period_ms > 0.0 ? period_ms : 12.5;
    if (extra_buffer_frames > 0) {
        const double burst_bump = std::clamp(rf_burst_cushion_ms, 0.0, safe_period * 0.16);
        const double base_cushion = std::clamp(safe_period * 0.10, 0.9, 1.5) +
                                    std::clamp(smoothed_decode_ms * 0.5, 0.0, safe_period * 0.10);
        const double recovery_bump = recovering_single_queue
            ? std::clamp(safe_period * 0.08, 0.6, 1.2)
            : 0.0;
        const double min_lead = std::clamp(safe_period * 0.12, 1.0, 1.8);
        const double max_lead = std::min(safe_period * 0.40, safe_period * 0.24 + recovery_bump + burst_bump);
        return std::clamp(
            base_cushion + 0.35 * std::max(0.0, roll_std_ms) + recovery_bump + burst_bump,
            min_lead,
            std::max(min_lead, max_lead));
    }
    if (wired_lossless) {
        // Deterministic USB 3 / Ethernet link with overlapped Stage 1 focus pre-decode:
        // tighten pre-wakeup arrival lead directly into lower glass-to-glass latency.
        const double base_cushion = std::clamp(safe_period * 0.08, 0.7, 1.1) +
                                    std::clamp(smoothed_decode_ms * 0.45, 0.0, safe_period * 0.15);
        const double jitter_term = std::min(1.2, 1.1 * std::max(0.0, roll_std_ms));
        const double min_lead = std::clamp(safe_period * 0.14, 1.5, 1.8);
        return std::clamp(base_cushion + jitter_term, min_lead, safe_period * 0.35);
    }
    // In Ultra-Low Latency (buf=0), overlapped Stage 1 (Focus) + Stage 1b (Periph L) pre-decode
    // hides ~45% of GPU decode behind Wi-Fi arrival, so keep clean Wi-Fi links tightly clamped
    // at 0.36 * period (~4.5 ms @ 80 Hz) while allowing measured RF-burst cushion (up to 0.30 *
    // period) to relax the ceiling up to 0.56 * period without jumping to buf=1 (+12.5 ms).
    const double burst_bump = std::clamp(rf_burst_cushion_ms, 0.0, safe_period * 0.30);
    const double base_cushion = std::clamp(safe_period * 0.09, 0.7, 1.2) +
                                std::clamp(smoothed_decode_ms * 0.55, 0.0, safe_period * 0.18);
    const double jitter_term = std::min(1.6, 1.25 * std::max(0.0, roll_std_ms));
    const double max_lead = (burst_bump > 0.0) ? (safe_period * 0.56) : (safe_period * 0.36);
    return std::clamp(
        base_cushion + jitter_term + burst_bump,
        std::max(1.2, safe_period * 0.11),
        max_lead);
}

// Permits post-wake compositor-slack wait either when packets of a newer frame arrived recently,
// or on wake 0 of a transient RF pause (current_repeat_run == 0, last packet within 1.28 * period,
// widened to 1.70 * period when the previous frame completed with non-negative decode lead),
// or on wake 1 while buffered (extra_buffer_frames > 0, last packet within 1.28 * period),
// without stalling repeatedly during PC pauses or half-rate rendering.
inline bool IsPostWakeGraceEligible(bool has_ready_queued, double vid_age_ms, double wait_period_ms,
                                    bool rx_differs_from_decoded, uint64_t current_repeat_run,
                                    bool prev_lead_nonneg = false, int extra_buffer_frames = 0) {
    if (has_ready_queued) return true;
    if (vid_age_ms < 0.0 || !std::isfinite(vid_age_ms)) return false;
    const double safe_period = wait_period_ms > 0.0 ? wait_period_ms : 12.5;
    if (rx_differs_from_decoded && vid_age_ms <= safe_period * 0.72) return true;
    if (current_repeat_run == 0 && prev_lead_nonneg && vid_age_ms <= safe_period * 1.70) return true;
    if (current_repeat_run == 0 && vid_age_ms <= safe_period * 1.28) return true;
    return extra_buffer_frames > 0 && current_repeat_run <= 1 && vid_age_ms <= safe_period * 1.28;
}

// Categorizes a display-period repeat frame by primary cause so telemetry, HUD, and RF-burst
// reactions distinguish link/decode late arrivals from PC supply stalls and level-load pauses.
enum class RepeatCause : uint8_t {
    Link = 0, // RF/Wi-Fi jitter or decode still in-flight
    Pc   = 1, // PC game/encode supply gap (no newer frame assembling, moderate packet silence)
    Load = 2, // Level load / pause / session wind-down (long silence or sustained multi-frame stall)
};

inline RepeatCause ClassifyRepeatCause(bool repeat_in_flight, bool newest_assembling,
                                       double vid_age_ms, double period_ms,
                                       uint64_t current_repeat_run) {
    const double safe_period = period_ms > 0.0 ? period_ms : 12.5;
    if (vid_age_ms > 150.0 ||
        (!repeat_in_flight && !newest_assembling && current_repeat_run >= 4 && vid_age_ms > safe_period * 2.5)) {
        return RepeatCause::Load;
    }
    if (repeat_in_flight || newest_assembling) {
        return RepeatCause::Link;
    }
    if (vid_age_ms >= 0.0 && vid_age_ms <= safe_period * 1.6) {
        return RepeatCause::Link;
    }
    return RepeatCause::Pc;
}

// Dynamically bounds post-wake frame wait inside remaining OpenXR compositor slack so late
// Wi-Fi bursts are absorbed without exceeding the compositor buffer guard (+1 period jump).
// Scales up to 0.68 * period (<= 9.0 ms) on high-slack runtimes while preserving the legacy
// 0.42 * period (<= 5.5 ms) floor on low-slack devices.
inline double ComputePostWakeGraceMs(double wait_period_ms, double s_ref_ms, double post_gpu_ms,
                                     bool wait_eligible, double* out_spare_ms = nullptr,
                                     double* out_spare_raw_ms = nullptr) {
    const double safe_period = wait_period_ms > 0.0 ? wait_period_ms : 12.5;
    const double compositor_guard_ms = std::max(4.0, safe_period * 0.65);
    const double hard_cap = std::clamp(safe_period * 0.68, 1.4, 9.0);
    const double legacy_cap = std::clamp(safe_period * 0.42, 1.4, 5.5);
    const double spare_raw_ms = (s_ref_ms > 0.0)
        ? (s_ref_ms - post_gpu_ms - compositor_guard_ms)
        : (safe_period * 0.24);
    const double max_grace = std::clamp(spare_raw_ms, 0.8,
                                        std::max(legacy_cap, std::min(spare_raw_ms, hard_cap)));
    const double spare_ms = std::clamp(spare_raw_ms, 0.8, max_grace);
    if (out_spare_ms) *out_spare_ms = spare_ms;
    if (out_spare_raw_ms) *out_spare_raw_ms = spare_raw_ms;
    return wait_eligible ? std::clamp(spare_ms, 0.8, max_grace) : 0.4;
}

// Partial peripheral frame flushing rescues lossy Wi-Fi UDP bursts where a trailing packet
// was lost on the air. Over lossless in-order 48 KB Framed TCP (Direct USB 3 / Ethernet),
// ripping a 4-8 chunk view out early permanently retires the frame before the final chunk
// arrives (<1 ms later) and fails partial_periph's 75% block-ratio check (coarse early
// blocks take more bytes per block than trailing fine blocks). Give Framed TCP the full
// post-wake grace window to finish the intact frame instead.
inline bool ShouldAllowPartialDeadlineFlush(bool is_foveated, bool have_decoded_frame,
                                            bool reproj_active, bool use_framed_tcp) {
    return is_foveated && have_decoded_frame && !reproj_active && !use_framed_tcp;
}

struct PartialDecodeReadyPolicy {
    int num_pristine_bands = 0;
    float minimum_packet_ratio = 0.05f;
};

// Readiness thresholds for PyroWave partial-frame rescues (called without an active_block_mask).
// Because the encoder omits zero-energy 32x32 blocks in flat/neutral-chroma regions, passing
// num_pristine_bands > 0 without a sideband mask false-fails almost every partial view. And
// because early coarse wavelet blocks consume more bytes per block than trailing fine blocks,
// a contiguous >= 75% peripheral fragment prefix typically holds ~45-60% of total_blocks,
// so partial_periph uses minimum_packet_ratio = 0.35f instead of 0.75f.
inline PartialDecodeReadyPolicy GetPartialDecodeReadyPolicy(bool is_periph) {
    return is_periph
        ? PartialDecodeReadyPolicy{/*num_pristine_bands=*/0, /*minimum_packet_ratio=*/0.35f}
        : PartialDecodeReadyPolicy{/*num_pristine_bands=*/0, /*minimum_packet_ratio=*/0.05f};
}

// Computes the circular mean in [-period_ms/2, +period_ms/2] and circular standard deviation (ms)
// of phase samples on the period circle, avoiding antipodal wrap cancellation.
inline void ComputeCircularMeanAndStdMs(const double* samples, size_t count, double period_ms,
                                        double& out_mean_ms, double& out_std_ms) {
    out_mean_ms = 0.0;
    out_std_ms = 0.0;
    if (samples == nullptr || count == 0 || period_ms <= 0.0) {
        return;
    }
    constexpr double kTwoPi = 6.28318530717958647692;
    const double rad_per_ms = kTwoPi / period_ms;
    double sin_sum = 0.0;
    double cos_sum = 0.0;
    for (size_t i = 0; i < count; ++i) {
        const double angle = samples[i] * rad_per_ms;
        sin_sum += std::sin(angle);
        cos_sum += std::cos(angle);
    }
    const double mean_ms = std::atan2(sin_sum, cos_sum) / rad_per_ms;
    out_mean_ms = mean_ms;

    double var_sum = 0.0;
    for (size_t i = 0; i < count; ++i) {
        const double diff = FoldPeriodSignedMs(samples[i] - mean_ms, period_ms);
        var_sum += diff * diff;
    }
    out_std_ms = std::sqrt(var_sum / double(count));
}

// Computes the circular median in [-period_ms/2, +period_ms/2) by unfolding samples around
// the circular mean so isolated Wi-Fi outliers do not pull phase error while still handling
// +/-period/2 wrap-around seamlessly.
inline double ComputeCircularMedianMs(const double* samples, size_t count, double period_ms) {
    if (samples == nullptr || count == 0 || period_ms <= 0.0) {
        return 0.0;
    }
    double ref_ms = 0.0, std_unused = 0.0;
    ComputeCircularMeanAndStdMs(samples, count, period_ms, ref_ms, std_unused);
    constexpr size_t kMaxStackSamples = 64;
    const size_t n = std::min(count, kMaxStackSamples);
    double offsets[kMaxStackSamples];
    for (size_t i = 0; i < n; ++i) {
        offsets[i] = FoldPeriodSignedMs(samples[i] - ref_ms, period_ms);
    }
    std::sort(offsets, offsets + n);
    const double median_off = (n % 2 == 1)
        ? offsets[n / 2]
        : 0.5 * (offsets[n / 2 - 1] + offsets[n / 2]);
    return FoldPeriodSignedMs(ref_ms + median_off, period_ms);
}

// Expires incomplete network-assembly slots once older than 3 display periods so stalled
// partial bursts cannot linger in slots_[] and collide during link recovery.
inline bool IsAssemblerSlotExpired(double first_pkt_ms, double now_ms, double period_ms) {
    if (first_pkt_ms <= 0.0 || !std::isfinite(first_pkt_ms) || !std::isfinite(now_ms)) return false;
    const double safe_period = period_ms > 0.0 ? period_ms : 12.5;
    return (now_ms - first_pkt_ms) > (safe_period * 3.0);
}

// Self-calibrating 0->1 extra frame jitter-buffer controller with two user-selectable modes:
// - smooth_mode == true (default): smoothness-first; steps 0->1 on sub-period Wi-Fi RF packet
//   gaps (>= 0.58 * period) or repeat bursts to hold ~0% reprojection on Wi-Fi, while still
//   staying at 0 on clean Ethernet/jitter-free links and releasing after ~30 s of clean delivery.
// - smooth_mode == false (Ultra-Low Latency): stays at 0 across benign Wi-Fi gaps and grace_wait
//   catches for minimum latency (-11 to -12.5 ms), only engaging 1 during sustained repeat bursts
//   (>= 4 repeats in ~1 s) and releasing after ~12 s with a 2 s post-release cooldown.
struct AdaptiveJitterController {
    bool smooth_mode = true;
    int target_extra_depth = 0;
    double jitter_score = 0.0;
    uint64_t clean_frames = 0;
    uint64_t repeat_free_frames = 0;
    uint64_t gap_free_frames = 0;
    uint64_t release_cooldown_frames = 0;
    uint64_t warmup_frames_remaining = 0;
    bool just_enabled = false;
    bool just_disabled = false;
    bool last_release_was_probe = false;
    int probe_fail_streak = 0;
    uint64_t frames_since_probe_release = 0;
    bool probe_release_pending_verify = false;

    uint64_t ProbeReleaseIntervalFrames(uint64_t base_15s_frames) const {
        if (probe_fail_streak <= 0) return base_15s_frames;       // 15 s
        if (probe_fail_streak == 1) return base_15s_frames * 3;   // 45 s
        return base_15s_frames * 8;                                // 120 s
    }

    void Reset() {
        target_extra_depth = 0;
        jitter_score = 0.0;
        clean_frames = 0;
        repeat_free_frames = 0;
        gap_free_frames = 0;
        release_cooldown_frames = 0;
        warmup_frames_remaining = 0;
        just_enabled = false;
        just_disabled = false;
        last_release_was_probe = false;
        probe_fail_streak = 0;
        frames_since_probe_release = 0;
        probe_release_pending_verify = false;
    }

    void SetWarmupFrames(uint64_t frames) {
        warmup_frames_remaining = std::max(warmup_frames_remaining, frames);
    }

    void SetSmoothMode(bool smooth) {
        if (smooth_mode == smooth) return;
        smooth_mode = smooth;
        jitter_score = 0.0;
        clean_frames = 0;
        gap_free_frames = 0;
        release_cooldown_frames = 0;
        if (!smooth && target_extra_depth > 0) {
            target_extra_depth = 0;
            just_disabled = true;
        }
    }

    void OnNewFrame(double pkt_gap_max_ms, double period_ms, double decode_lead_ms, bool is_inter_frame = false) {
        const double safe_period = period_ms > 0.0 ? period_ms : 12.5;
        if (warmup_frames_remaining > 0) {
            warmup_frames_remaining--;
            return;
        }
        if (release_cooldown_frames > 0) {
            release_cooldown_frames--;
            if (release_cooldown_frames == 0) {
                // Start clean after the post-release transition settles so stale
                // negative-lead transition frames never re-latch buf=1 on clean frames.
                jitter_score = 0.0;
                clean_frames = 0;
                repeat_free_frames = 0;
            }
            return;
        }

        if (smooth_mode) {
            const bool wide_gap = pkt_gap_max_ms >= safe_period * 0.58;
            const bool severe_gap = pkt_gap_max_ms >= safe_period * 0.72;
            const bool mild_gap = pkt_gap_max_ms >= safe_period * 0.45;
            // Treat harmless post-wake grace catches on a gap-free link as normal decode headroom.
            // Hardware inter-frame decoders (MediaCodec H.264/HEVC/AV1) wait synchronously ~8-10 ms
            // inside DecodeWorker, so clean frames routinely finish 2-3 ms past the wake anchor with
            // zero repeats; require deeper lead depletion (-0.45*period) or an RF gap before latching buf=1.
            const double tight_lead_thresh = is_inter_frame ? (-safe_period * 0.45) : (-safe_period * 0.15);
            const bool tight_lead = (decode_lead_ms < tight_lead_thresh) ||
                                    (decode_lead_ms < 0.0 && mild_gap);
            if (severe_gap) {
                jitter_score = std::min(4.0, jitter_score + 1.5);
                if (target_extra_depth == 1) {
                    // In buf=1, an isolated micro-gap absorbed with 0 repeats should decay
                    // clean_frames rather than wiping it, preventing permanent buf=1 lock-in.
                    clean_frames = (clean_frames > 16) ? (clean_frames - 16) : 0;
                } else {
                    clean_frames = 0;
                }
            } else if (wide_gap) {
                jitter_score = std::min(4.0, jitter_score + 1.0);
                // Leaky decay on non-repeating Wi-Fi micro-gaps so isolated spikes
                // cannot permanently trap the session at +1 frame latency.
                clean_frames = (clean_frames > 4) ? (clean_frames - 4) : 0;
            } else if (tight_lead) {
                jitter_score = std::min(4.0, jitter_score + 0.5);
                clean_frames = 0;
            } else if (mild_gap) {
                jitter_score = std::max(0.0, jitter_score - 0.02);
                clean_frames = (clean_frames > 4) ? (clean_frames - 4) : 0;
            } else {
                jitter_score = std::max(0.0, jitter_score - 0.03);
                const double clean_lead_thresh = is_inter_frame ? 0.0 : (safe_period * 0.15);
                if (decode_lead_ms >= clean_lead_thresh) {
                    clean_frames++;
                } else {
                    clean_frames = (clean_frames > 2) ? (clean_frames - 2) : 0;
                }
            }

            // In buf=1, harmless sub-millisecond negative leads (-0.25 ms) absorbed by the extra
            // frame with zero repeats must not wipe repeat_free_frames; only reset on actual
            // repeats (OnBurstRepeat) or deep queue depletion (< -0.35 * period).
            if (target_extra_depth == 1) {
                if (decode_lead_ms < -safe_period * 0.35) {
                    repeat_free_frames = 0;
                } else {
                    repeat_free_frames++;
                }
            } else if (tight_lead) {
                repeat_free_frames = 0;
            } else if (decode_lead_ms >= safe_period * 0.05) {
                repeat_free_frames++;
            }

            const uint64_t base_probe_release_frames = uint64_t(std::clamp(15.0 / (safe_period * 0.001), 720.0, 2200.0));
            if (target_extra_depth == 0 && probe_release_pending_verify) {
                ++frames_since_probe_release;
                const uint64_t verify_frames = (base_probe_release_frames * 2) / 3; // ~10 s
                if (frames_since_probe_release >= verify_frames) {
                    probe_fail_streak = 0;
                    probe_release_pending_verify = false;
                    frames_since_probe_release = 0;
                }
            }

            if (target_extra_depth == 0 && release_cooldown_frames == 0 && jitter_score >= 2.0) {
                target_extra_depth = 1;
                just_enabled = true;
                clean_frames = 0;
                repeat_free_frames = 0;
                if (probe_release_pending_verify) {
                    if (probe_fail_streak < 2) {
                        ++probe_fail_streak;
                    }
                    probe_release_pending_verify = false;
                    frames_since_probe_release = 0;
                }
            } else if (target_extra_depth == 1) {
                // Release Smooth mode after ~8 s of gap-free frames with healthy decode lead,
                // or after 15 s / 45 s / 120 s (exponential backoff on failed probes) of repeat-free
                // frames with positive lead so isolated Wi-Fi gaps cannot trap buf=1 or thrash.
                const uint64_t release_frames = uint64_t(std::clamp(8.0 / (safe_period * 0.001), 400.0, 1200.0));
                const uint64_t probe_release_frames = ProbeReleaseIntervalFrames(base_probe_release_frames);
                if (clean_frames >= release_frames || repeat_free_frames >= probe_release_frames) {
                    const bool was_probe = (clean_frames < release_frames);
                    target_extra_depth = 0;
                    jitter_score = 0.0;
                    clean_frames = 0;
                    repeat_free_frames = 0;
                    last_release_was_probe = was_probe;
                    if (was_probe) {
                        probe_release_pending_verify = true;
                        frames_since_probe_release = 0;
                    } else {
                        probe_fail_streak = 0;
                        probe_release_pending_verify = false;
                        frames_since_probe_release = 0;
                    }
                    // Enforce a 2.5 s post-release cooldown on BOTH clean-link and probe releases
                    // so a single transition miss while phase lock settles never thrashes 1 -> 0 -> 1.
                    release_cooldown_frames = uint64_t(std::clamp(2.5 / (safe_period * 0.001), 60.0, 300.0));
                    just_disabled = true;
                }
            }
            return;
        }

        // Ultra-Low Latency mode: frame was presented on time (pre-wake or caught by grace_wait).
        jitter_score = std::max(0.0, jitter_score - 0.04);
        clean_frames++;
        if (pkt_gap_max_ms >= safe_period * 0.58) {
            gap_free_frames = 0;
        } else {
            gap_free_frames++;
        }

        if (target_extra_depth == 1) {
            // B2: Shortened Low-Lat release (~4 s clean + ~3 s gap-free, or ~12 s probe) cuts
            // buffered duty by ~3x after isolated micro-stalls while Smooth stays at 30 s.
            const uint64_t release_frames = uint64_t(std::clamp(4.0 / (safe_period * 0.001), 240.0, 480.0));
            const uint64_t min_gap_free = uint64_t(std::clamp(3.0 / (safe_period * 0.001), 180.0, 360.0));
            const uint64_t probe_frames = uint64_t(std::clamp(12.0 / (safe_period * 0.001), 720.0, 1440.0));
            const bool clean_release = (clean_frames >= release_frames && gap_free_frames >= min_gap_free && jitter_score <= 0.1);
            const bool probe_release = (!clean_release && clean_frames >= probe_frames && jitter_score <= 0.1);
            if (clean_release || probe_release) {
                target_extra_depth = 0;
                jitter_score = 0.0;
                clean_frames = 0;
                gap_free_frames = 0;
                last_release_was_probe = probe_release;
                const double cd_sec = probe_release ? 1.0 : 2.0;
                release_cooldown_frames = uint64_t(std::clamp(cd_sec / (safe_period * 0.001), 60.0, 240.0));
                just_disabled = true;
            }
        }
    }

    void OnBurstRepeat(double period_ms) {
        const double safe_period = period_ms > 0.0 ? period_ms : 12.5;
        (void)safe_period;
        if (warmup_frames_remaining > 0 || release_cooldown_frames > 0) {
            return;
        }
        if (smooth_mode) {
            jitter_score = std::min(4.0, jitter_score + 1.5);
            clean_frames = 0;
            repeat_free_frames = 0;
            if (target_extra_depth == 0 && jitter_score >= 2.0) {
                target_extra_depth = 1;
                just_enabled = true;
                if (probe_release_pending_verify) {
                    if (probe_fail_streak < 2) {
                        ++probe_fail_streak;
                    }
                    probe_release_pending_verify = false;
                    frames_since_probe_release = 0;
                }
            }
            return;
        }
        jitter_score = std::min(6.0, jitter_score + 1.0);
        clean_frames = 0;
        // Score decays ~3.2/s (0.04/frame @ 80 Hz), so 3 repeats must cluster within ~1 s: real
        // PC supply hitches engage depth-1 one repeat sooner while isolated misses never do.
        if (target_extra_depth == 0 && jitter_score >= 3.0) {
            target_extra_depth = 1;
            just_enabled = true;
        }
    }

    bool ConsumeJustEnabled() {
        const bool was = just_enabled;
        just_enabled = false;
        return was;
    }

    bool ConsumeJustDisabled() {
        const bool was = just_disabled;
        just_disabled = false;
        return was;
    }
};

// Selects adaptive feedback send interval: steady links stay at 100 ms (10 Hz), moderate phase
// drift tightens to 50 ms (20 Hz), and repeats / burst losses / large phase excursions fire
// at 33 ms (30 Hz) so PC ABR and phase steering react ~3x faster without tripping multi-tick ABR filters.
inline double ComputeFeedbackIntervalMs(uint64_t repeat_count, uint16_t max_burst_loss,
                                        double latest_abs_phase_err_ms, double period_ms) {
    const double safe_period = period_ms > 0.0 ? period_ms : 12.5;
    if (repeat_count > 0 || max_burst_loss >= 2 || latest_abs_phase_err_ms >= safe_period * 0.25) {
        return 33.0;
    }
    if (latest_abs_phase_err_ms >= safe_period * 0.12) {
        return 50.0;
    }
    return 100.0;
}

// Returns true when a newer complete frame in ready_queue_ can start decoding now and still
// finish before display_deadline_ms, avoiding a full-frame latency penalty during buf=1 recovery.
inline bool ShouldPreferNewestReadyFrame(double now_ms, double deadline_ms, double projected_decode_ms) {
    if (deadline_ms <= 0.0 || !std::isfinite(now_ms) || !std::isfinite(deadline_ms)) {
        return false;
    }
    const double cost_ms = (projected_decode_ms > 0.0 && std::isfinite(projected_decode_ms))
        ? std::clamp(projected_decode_ms, 1.0, 10.0)
        : 3.5;
    return (now_ms + cost_ms) <= deadline_ms;
}

// Validates and normalizes an OpenXR eye-gaze quaternion in view space (forward = -Z).
// Rejects NaN/Inf, degenerate/corrupt norms, and rays pointing sideways or behind the viewer
// (rotated -Z component >= -0.1, i.e. > ~84 deg off-axis).
inline bool SanitizeGazeQuaternion(float& x, float& y, float& z, float& w) {
    if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z) || !std::isfinite(w)) {
        return false;
    }
    const float norm2 = x * x + y * y + z * z + w * w;
    if (!std::isfinite(norm2) || norm2 < 1e-6f || norm2 > 16.0f) {
        return false;
    }
    const float inv_norm = 1.0f / std::sqrt(norm2);
    x *= inv_norm;
    y *= inv_norm;
    z *= inv_norm;
    w *= inv_norm;

    // Rotating local forward (0, 0, -1) by unit quaternion (x, y, z, w) yields:
    //   fz = -(1 - 2*(x*x + y*y)) = 2*(x*x + y*y) - 1.
    const float fz = 2.0f * (x * x + y * y) - 1.0f;
    return fz < -0.1f;
}

} // namespace pyrolinkvr
