// Pure split-decode GPU timing accumulator (header-only for host unit tests).
//
// Separates GPU decode timing into two distinct physical quantities:
//   1. busy_ms:    Non-overlapping union of [ts_start, ts_end] GPU timestamp intervals across
//                  a frame's decode submits. Reflects true GPU decode budget (for ClientGpuGovernor,
//                  DVFS, and GPU headroom gates) and naturally decreases if multi-queue hardware
//                  executes decode submits concurrently.
//   2. latency_ms: Critical-path decode latency added AFTER the frame's final packet/view submit
//                  (tail GPU duration + any queue overhang if earlier pre-decoded submits were still
//                  executing on the GPU when the final submit arrived). Reflects what counts toward
//                  total frame latency on the HUD and phase-lead math without double-counting work
//                  that completed in parallel with Wi-Fi packet arrival.
#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>

namespace pyrolinkvr {

struct DecodeTimingSample {
    uint64_t start_ticks = 0;
    uint64_t end_ticks = 0;
    double submit_ms = 0.0;
    bool is_final = false;
};

struct FrameDecodeTimings {
    double busy_ms = 0.0;
    double latency_ms = 0.0;
};

// Computes non-overlapping GPU busy time (interval union) and critical-path post-arrival decode
// latency from 1..4 timestamped sub-submits belonging to the same frame.
inline FrameDecodeTimings ComputeFrameDecodeTimings(
    const DecodeTimingSample* samples,
    int count,
    double ns_per_tick)
{
    FrameDecodeTimings out{};
    if (!samples || count <= 0 || ns_per_tick <= 0.0 || !std::isfinite(ns_per_tick)) {
        return out;
    }

    struct Interval {
        double start_ms;
        double end_ms;
    };

    const int n = std::min(count, 4);
    uint64_t min_start_ticks = UINT64_MAX;
    double first_submit_ms = 0.0;
    double last_submit_ms = 0.0;
    double tail_ms = 0.0;
    bool have_tail = false;
    int valid = 0;

    for (int i = 0; i < n; ++i) {
        const auto& s = samples[i];
        if (s.end_ticks <= s.start_ticks) continue;
        const double dur_ms = double(s.end_ticks - s.start_ticks) * ns_per_tick / 1e6;
        if (!std::isfinite(dur_ms) || dur_ms <= 0.0 || dur_ms > 200.0) continue;

        if (valid == 0) {
            min_start_ticks = s.start_ticks;
            first_submit_ms = s.submit_ms;
            last_submit_ms = s.submit_ms;
        } else {
            if (s.start_ticks < min_start_ticks) min_start_ticks = s.start_ticks;
            if (s.submit_ms > 0.0 && (first_submit_ms <= 0.0 || s.submit_ms < first_submit_ms)) {
                first_submit_ms = s.submit_ms;
            }
            if (s.submit_ms > last_submit_ms) {
                last_submit_ms = s.submit_ms;
            }
        }
        if (s.is_final || !have_tail) {
            tail_ms = dur_ms;
            have_tail = s.is_final;
        }
        ++valid;
    }

    if (valid == 0) {
        return out;
    }

    Interval ivs[4]{};
    int iv_count = 0;
    for (int i = 0; i < n; ++i) {
        const auto& s = samples[i];
        if (s.end_ticks <= s.start_ticks) continue;
        const double dur_ms = double(s.end_ticks - s.start_ticks) * ns_per_tick / 1e6;
        if (!std::isfinite(dur_ms) || dur_ms <= 0.0 || dur_ms > 200.0) continue;
        const double rel_s = double(s.start_ticks - min_start_ticks) * ns_per_tick / 1e6;
        const double rel_e = double(s.end_ticks - min_start_ticks) * ns_per_tick / 1e6;
        if (rel_s < 0.0 || rel_e > 500.0) continue;
        ivs[iv_count++] = {rel_s, rel_e};
    }

    if (iv_count == 0) {
        return out;
    }

    // Sort up to 4 intervals by start_ms and merge overlaps into non-overlapping GPU busy time.
    for (int i = 1; i < iv_count; ++i) {
        const Interval key = ivs[i];
        int j = i - 1;
        while (j >= 0 && ivs[j].start_ms > key.start_ms) {
            ivs[j + 1] = ivs[j];
            --j;
        }
        ivs[j + 1] = key;
    }

    double busy = 0.0;
    double cur_s = ivs[0].start_ms;
    double cur_e = ivs[0].end_ms;
    for (int i = 1; i < iv_count; ++i) {
        if (ivs[i].start_ms <= cur_e) {
            if (ivs[i].end_ms > cur_e) cur_e = ivs[i].end_ms;
        } else {
            busy += (cur_e - cur_s);
            cur_s = ivs[i].start_ms;
            cur_e = ivs[i].end_ms;
        }
    }
    busy += (cur_e - cur_s);

    // Critical-path added decode latency:
    //   - Single submit: full duration (= busy).
    //   - Overlapped multi-submit: at least the final tail submit's GPU time, plus any GPU overhang
    //     where pre-decoded submits extended past the final submit's arrival (gpu_span - net_overlap),
    //     clamped to [tail_ms, busy].
    double latency = tail_ms;
    if (iv_count == 1) {
        latency = busy;
    } else {
        const double gpu_span_ms = std::max(0.0, cur_e - ivs[0].start_ms);
        const double net_overlap_ms =
            (first_submit_ms > 0.0 && last_submit_ms >= first_submit_ms)
                ? (last_submit_ms - first_submit_ms)
                : 0.0;
        const double overhang_ms = std::max(0.0, gpu_span_ms - net_overlap_ms);
        latency = std::clamp(std::max(tail_ms, overhang_ms), std::min(tail_ms, busy), busy);
    }

    out.busy_ms = busy;
    out.latency_ms = latency;
    return out;
}

class SplitDecodeTimingTracker {
public:
    void Reset() {
        frame_index_ = UINT32_MAX;
        sample_count_ = 0;
        finalized_ = false;
    }

    // Records one completed GPU timestamp interval from FIFO decode-slot retirement.
    // Returns true and writes out_timings whenever a frame completes (or an unfinalized
    // focus-only frame rolls over to a newer frame).
    bool RecordSample(uint32_t frame_index,
                      uint64_t start_ticks,
                      uint64_t end_ticks,
                      double submit_ms,
                      bool is_final,
                      double ns_per_tick,
                      FrameDecodeTimings& out_timings)
    {
        if (end_ticks <= start_ticks || ns_per_tick <= 0.0) {
            return false;
        }

        if (frame_index == UINT32_MAX) {
            const DecodeTimingSample single{start_ticks, end_ticks, submit_ms, true};
            out_timings = ComputeFrameDecodeTimings(&single, 1, ns_per_tick);
            Reset();
            return out_timings.busy_ms > 0.0;
        }

        bool produced = false;
        if (frame_index != frame_index_) {
            if (sample_count_ > 0 && !finalized_) {
                out_timings = ComputeFrameDecodeTimings(samples_, sample_count_, ns_per_tick);
                produced = (out_timings.busy_ms > 0.0);
            }
            frame_index_ = frame_index;
            sample_count_ = 0;
            finalized_ = false;
        }

        if (sample_count_ < 4) {
            samples_[sample_count_++] = DecodeTimingSample{start_ticks, end_ticks, submit_ms, is_final};
        }

        if (is_final) {
            out_timings = ComputeFrameDecodeTimings(samples_, sample_count_, ns_per_tick);
            finalized_ = true;
            sample_count_ = 0;
            return out_timings.busy_ms > 0.0;
        }

        return produced;
    }

private:
    uint32_t frame_index_ = UINT32_MAX;
    DecodeTimingSample samples_[4]{};
    int sample_count_ = 0;
    bool finalized_ = false;
};

// Inter-frame codec (H.264/HEVC/AV1) ready-queue policy: never silently skip queued
// P-frames (which corrupts MediaCodec's reference picture buffer until the next IDR),
// and retain up to 4 frames before declaring overflow and triggering a flush + KEYR.
inline constexpr size_t kInterFrameReadyQueueDepth = 4u;

inline size_t ResolveReadyQueueKeepDepth(bool is_inter_frame, int intra_keep_depth) {
    if (is_inter_frame) return kInterFrameReadyQueueDepth;
    return static_cast<size_t>(std::clamp(intra_keep_depth, 1, 3));
}

inline bool AllowNewestWinsFrameSkip(bool is_inter_frame) {
    return !is_inter_frame;
}

} // namespace pyrolinkvr
