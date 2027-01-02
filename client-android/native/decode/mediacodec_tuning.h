#pragma once

#include "decode/video_codec_id.h"

#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace pyrolinkvr {

// Safe MediaCodec operating-rate (2x refresh rate, clamped to [120, 288] fps).
// Avoids Qualcomm Codec2 reserving 100% of hardware video decoder throughput for a single
// instance (which happens with huge values like 32767 and rejects concurrent VR view decoders).
// Returns true when an AImageReader timestamp (nanoseconds) matches or is newer than
// the queued MediaCodec input PTS (microseconds), with 0.5 ms rounding tolerance.
// Prevents RecordAhbComputeDecode from grabbing stale frame N-1 in 0.08 ms while frame N
// is still decoding on Qualcomm's Venus DSP (+11.1 ms hidden latency & pose mismatch).
inline bool IsAhbTimestampCurrent(int64_t image_ts_ns, int64_t expected_pts_us) {
    if (expected_pts_us <= 0) return true;
    const int64_t expected_ns = expected_pts_us * 1000LL;
    constexpr int64_t kToleranceNs = 500'000LL;
    return image_ts_ns + kToleranceNs >= expected_ns;
}

// Fixed-size lock-free-friendly ring mapping queued MediaCodec input PTS (microseconds)
// to steady-clock push timestamps (nanoseconds). Allows OnAsyncOutputAvailable to measure
// true hardware decode time passively with zero blocking on DecodeWorker.
struct MediaCodecPtsTimingRing {
    static constexpr size_t kCapacity = 16;
    struct Entry {
        int64_t pts_us = 0;
        int64_t push_ns = 0;
    };
    Entry entries[kCapacity]{};
    size_t next_idx = 0;

    void Reset() {
        for (size_t i = 0; i < kCapacity; ++i) entries[i] = {};
        next_idx = 0;
    }

    void RecordPush(int64_t pts_us, int64_t push_ns) {
        if (pts_us <= 0 || push_ns <= 0) return;
        entries[next_idx % kCapacity] = {pts_us, push_ns};
        next_idx = (next_idx + 1u) % kCapacity;
    }

    bool LookupDecodeMs(int64_t output_pts_us, int64_t done_ns, double& out_decode_ms) const {
        if (output_pts_us <= 0 || done_ns <= 0) return false;
        for (size_t step = 0; step < kCapacity; ++step) {
            const size_t idx = (next_idx + kCapacity - 1u - step) % kCapacity;
            const Entry& e = entries[idx];
            if (e.pts_us <= 0 || e.push_ns <= 0) continue;
            const int64_t diff_us = (output_pts_us >= e.pts_us)
                ? (output_pts_us - e.pts_us)
                : (e.pts_us - output_pts_us);
            if (diff_us <= 500LL) {
                if (done_ns <= e.push_ns) return false;
                const double ms = static_cast<double>(done_ns - e.push_ns) / 1e6;
                if (ms > 0.0 && ms <= 250.0) {
                    out_decode_ms = ms;
                    return true;
                }
                return false;
            }
        }
        return false;
    }
};

// Fixed-size ring mapping queued MediaCodec input PTS (microseconds) to arbitrary
// per-frame metadata (such as SingleWarpParams). Ensures stale/reused AImages always
// render with the exact foveation gaze anchor they were warped with on the PC.
template <typename T>
struct MediaCodecPtsMetaRing {
    static constexpr size_t kCapacity = 16;
    struct Entry {
        int64_t pts_us = 0;
        T value{};
    };
    Entry entries[kCapacity]{};
    size_t next_idx = 0;

    void Reset() {
        for (size_t i = 0; i < kCapacity; ++i) entries[i] = {};
        next_idx = 0;
    }

    void Record(int64_t pts_us, const T& value) {
        if (pts_us <= 0) return;
        entries[next_idx % kCapacity] = {pts_us, value};
        next_idx = (next_idx + 1u) % kCapacity;
    }

    bool Lookup(int64_t output_pts_us, T& out_value) const {
        if (output_pts_us <= 0) return false;
        for (size_t step = 0; step < kCapacity; ++step) {
            const size_t idx = (next_idx + kCapacity - 1u - step) % kCapacity;
            const Entry& e = entries[idx];
            if (e.pts_us <= 0) continue;
            const int64_t diff_us = (output_pts_us >= e.pts_us)
                ? (output_pts_us - e.pts_us)
                : (e.pts_us - output_pts_us);
            if (diff_us <= 500LL) {
                out_value = e.value;
                return true;
            }
        }
        return false;
    }
};

inline int32_t ComputeMediaCodecOperatingRate(float target_fps) {
    if (!std::isfinite(target_fps) || target_fps <= 0.0f) return 180;
    const int32_t doubled = static_cast<int32_t>(std::lround(target_fps * 2.0f));
    return std::clamp(doubled, 120, 288);
}

// Operating-rate fallback candidates for AMediaCodec_configure.
// For a single warped stereo decoder (the only active HW decoder instance), request
// turbo operating rates (1000 -> 480 -> 2x fps) so Qualcomm msm_vidc DVFS keeps the
// Venus VPU at max turbo clocks for 150-250 Mbps CABAC decode instead of downclocking.
inline std::vector<int32_t> BuildMediaCodecOperatingRateCandidates(float target_fps, bool single_view) {
    const int32_t base = ComputeMediaCodecOperatingRate(target_fps);
    std::vector<int32_t> out;
    if (single_view) {
        out.push_back(1000);
        out.push_back(480);
    }
    if (out.empty() || out.back() != base) {
        out.push_back(base);
    }
    return out;
}

// Bitrate hint (bps) passed to AMEDIAFORMAT_KEY_BIT_RATE so Qualcomm Venus DVFS
// provisions high CABAC entropy throughput on single-stream high-bitrate VR links.
inline int32_t ComputeMediaCodecBitrateHintBps(bool single_view) {
    return single_view ? 250'000'000 : 120'000'000;
}

// Bounded wait in RecordAhbComputeDecode for AImageReader to deliver the current
// frame's AImage (matching vd.pts_us). Caps MediaCodec in-flight depth to 1 frame
// so Qualcomm Codec2 firmware (e.g. Play For Dream MR yvr_d3) cannot build a 4-frame
// ~50 ms backlog or present stale frame N-4 stamped with frame N's pose.
inline int ComputeMediaCodecFrameWaitMs(float target_fps, bool is_first_frame) {
    if (is_first_frame) return 60;
    const float fps = (std::isfinite(target_fps) && target_fps >= 30.0f) ? target_fps : 90.0f;
    const int period_ms = static_cast<int>(std::ceil(1000.0f / fps));
    return std::clamp(period_ms + 6, 14, 24);
}

// Wait budget for an async MediaCodec input buffer in PushViewBitstream before
// returning -13. Two frame periods avoids spurious P-frame drops and IDR storms
// when a single complex frame takes slightly longer than 8 ms on the Venus DSP.
inline int ComputeMediaCodecInputWaitMs(float target_fps) {
    const float fps = (std::isfinite(target_fps) && target_fps >= 30.0f) ? target_fps : 90.0f;
    const int two_periods_ms = static_cast<int>(std::ceil(2000.0f / fps));
    return std::clamp(two_periods_ms, 18, 35);
}

struct MediaCodecTuningProfile {
    bool set_low_latency = false;
    bool set_operating_rate = false;
    bool set_qti_low_latency = false;
    bool set_qti_picture_order = false;
    const char* label = "baseline";
};

// 3-tier Qualcomm/Android low-latency configure fallback ladder:
//   Tier 0 (QTI only): low-latency + operating-rate + qti-low-latency (picture-order disabled
//                      so Qualcomm Codec2 enforces strict display-order output without flashes)
//   Tier 1:            low-latency + operating-rate
//   Tier 2:            minimal baseline format (guaranteed compatibility)
inline std::vector<MediaCodecTuningProfile> BuildMediaCodecTuningLadder(bool is_qti) {
    std::vector<MediaCodecTuningProfile> out;
    if (is_qti) {
        out.push_back({true, true, true, false, "qti-low-latency"});
    }
    out.push_back({true, true, false, false, "android-low-latency"});
    out.push_back({false, false, false, false, "baseline"});
    return out;
}

// Fast Annex-B / AV1 OBU keyframe detector so MediaCodec never receives P-frames before an IDR.
inline bool IsBitstreamKeyframe(VideoCodecId codec_id, const uint8_t* data, size_t len) {
    if (!data || len < 4) return false;
    if (codec_id == VideoCodecId::Av1) {
        // Parse AV1 low-overhead OBU headers (type 1 = OBU_SEQUENCE_HEADER) within the leading bytes.
        size_t pos = 0;
        const size_t limit = std::min<size_t>(len, 512);
        while (pos < limit) {
            const uint8_t hdr = data[pos++];
            if ((hdr & 0x80u) != 0u) break; // forbidden bit
            const uint8_t obu_type = (hdr >> 3) & 0x0Fu;
            const bool has_ext = (hdr & 0x04u) != 0u;
            const bool has_size = (hdr & 0x02u) != 0u;
            if (obu_type == 1u) return true; // OBU_SEQUENCE_HEADER
            if (has_ext) {
                if (pos >= limit) break;
                pos++;
            }
            if (!has_size) break;
            uint64_t sz = 0;
            unsigned shift = 0;
            bool ok = false;
            while (pos < limit && shift < 56u) {
                const uint8_t b = data[pos++];
                sz |= static_cast<uint64_t>(b & 0x7Fu) << shift;
                if ((b & 0x80u) == 0u) { ok = true; break; }
                shift += 7u;
            }
            if (!ok || sz > len - pos) break;
            pos += static_cast<size_t>(sz);
        }
        return false;
    }

    const size_t scan = std::min<size_t>(len, 2048);
    for (size_t i = 0; i + 4 < scan; ++i) {
        size_t nal_pos = 0;
        if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) {
            nal_pos = i + 3;
        } else if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1) {
            nal_pos = i + 4;
        } else {
            continue;
        }
        if (nal_pos >= len) break;
        const uint8_t nal = data[nal_pos];
        if (codec_id == VideoCodecId::H264) {
            const uint8_t t = nal & 0x1Fu;
            if (t == 5u || t == 7u || t == 8u) return true;
        } else if (codec_id == VideoCodecId::Hevc) {
            const uint8_t t = (nal >> 1) & 0x3Fu;
            if (t == 19u || t == 20u || t == 21u || t == 32u || t == 33u || t == 34u) return true;
        }
    }
    return false;
}

// Extracts Annex-B codec configuration NAL units from an H.264 or HEVC keyframe so
// AMediaCodec_configure can receive "csd-0" / "csd-1" upfront (eliminates frame-0 stalls on Qualcomm):
//   - H.264: SPS (type 7) -> out_csd0, PPS (type 8) -> out_csd1
//   - HEVC:  VPS (32) + SPS (33) + PPS (34) -> out_csd0
// Returns true if any CSD bytes were extracted.
inline bool ExtractAnnexBCsd(VideoCodecId codec_id,
                             const uint8_t* data,
                             size_t len,
                             std::vector<uint8_t>& out_csd0,
                             std::vector<uint8_t>& out_csd1) {
    out_csd0.clear();
    out_csd1.clear();
    if (!data || len < 5) return false;
    if (codec_id != VideoCodecId::H264 && codec_id != VideoCodecId::Hevc) return false;

    struct NalSpan { size_t start_code_off; size_t hdr_off; size_t end_off; };
    std::vector<NalSpan> nals;
    size_t i = 0;
    const size_t scan_limit = std::min<size_t>(len, 65536);
    while (i + 3 < scan_limit) {
        size_t sc_len = 0;
        if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) {
            sc_len = 3;
        } else if (i + 4 < scan_limit && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1) {
            sc_len = 4;
        }
        if (sc_len > 0) {
            if (!nals.empty()) nals.back().end_off = i;
            nals.push_back({i, i + sc_len, len});
            i += sc_len;
        } else {
            ++i;
        }
    }

    for (const auto& s : nals) {
        if (s.hdr_off >= s.end_off) continue;
        const uint8_t b = data[s.hdr_off];
        if (codec_id == VideoCodecId::H264) {
            const uint8_t t = b & 0x1Fu;
            if (t == 7u) {
                out_csd0.insert(out_csd0.end(), data + s.start_code_off, data + s.end_off);
            } else if (t == 8u) {
                out_csd1.insert(out_csd1.end(), data + s.start_code_off, data + s.end_off);
            } else if (t == 5u || t == 1u) {
                break; // Reached video slice NAL
            }
        } else if (codec_id == VideoCodecId::Hevc) {
            const uint8_t t = (b >> 1) & 0x3Fu;
            if (t == 32u || t == 33u || t == 34u) {
                out_csd0.insert(out_csd0.end(), data + s.start_code_off, data + s.end_off);
            } else if (t <= 21u) {
                break; // Reached video slice NAL
            }
        }
    }
    return !out_csd0.empty();
}

// Computes active-area UV scale inside a potentially padded AHardwareBuffer (e.g. 1080 -> 1088 rows).
inline void ComputeActiveAhbUvScale(uint32_t active_w,
                                    uint32_t active_h,
                                    uint32_t buf_w,
                                    uint32_t buf_h,
                                    float& out_sx,
                                    float& out_sy) {
    const uint32_t eff_bw = std::max(active_w, buf_w);
    const uint32_t eff_bh = std::max(active_h, buf_h);
    out_sx = (eff_bw > 0u) ? std::clamp(static_cast<float>(active_w) / static_cast<float>(eff_bw), 0.01f, 1.0f) : 1.0f;
    out_sy = (eff_bh > 0u) ? std::clamp(static_cast<float>(active_h) / static_cast<float>(eff_bh), 0.01f, 1.0f) : 1.0f;
}

enum class HybridPeriphPushAction : uint8_t {
    PushNormal = 0,
    SkipAlreadyPrePushed = 1,
    ResetAllowIfIdr = 2,
    DropAndResetToIdr = 3,
};

// Enforces strict monotonic View-0 HEVC bitstream ordering across Hybrid early pre-push
// (PushPendingHybridPeriph) and full-frame decode (PushAndRecordDecode) so out-of-order
// or duplicate P-frames can never poison MediaCodec/V4L2's ref=1 DPB.
// Reads the 32-bit monotonic HEVC picture sequence stamped by the PC streamer into bytes 0..3
// (unused off_x/off_y) of Hybrid View 0's 12-byte foveated header (0 for legacy hosts/skips).
inline uint32_t ReadHybridPeriphPicSeq(const uint8_t* view0_header, size_t len) noexcept {
    if (!view0_header || len < 4u) return 0u;
    return static_cast<uint32_t>(view0_header[0]) |
           (static_cast<uint32_t>(view0_header[1]) << 8) |
           (static_cast<uint32_t>(view0_header[2]) << 16) |
           (static_cast<uint32_t>(view0_header[3]) << 24);
}

struct HybridPeriphOrderGuard {
    uint64_t last_pushed_seq = 0;
    uint64_t pre_pushed_seq = 0;
    uint32_t pre_pushed_frame = UINT32_MAX;
    bool using_host_pic_seq = false;

    void Reset() noexcept {
        last_pushed_seq = 0;
        pre_pushed_seq = 0;
        pre_pushed_frame = UINT32_MAX;
        using_host_pic_seq = false;
    }

    // Selects the host-stamped HEVC picture sequence when present (detecting 100%-lost
    // P-frames and cross-frame UDP reordering), falling back to local slot seq_order
    // for older hosts that leave View 0 header bytes 0..3 at zero.
    uint64_t ResolveOrderSeq(uint64_t local_seq_order, uint32_t host_pic_seq) noexcept {
        if (host_pic_seq != 0u) {
            using_host_pic_seq = true;
            return static_cast<uint64_t>(host_pic_seq);
        }
        return local_seq_order;
    }

    bool HasPrePushInFlight() const noexcept {
        return pre_pushed_seq != 0;
    }

    bool CanPrePush(uint64_t seq_order) const noexcept {
        if (seq_order == 0 || pre_pushed_seq != 0) return false;
        return last_pushed_seq == 0 || seq_order == last_pushed_seq + 1u;
    }

    void RecordPrePush(uint64_t seq_order, uint32_t frame_index) noexcept {
        last_pushed_seq = seq_order;
        pre_pushed_seq = seq_order;
        pre_pushed_frame = frame_index;
    }

    void RecordFullPush(uint64_t seq_order) noexcept {
        last_pushed_seq = seq_order;
        pre_pushed_seq = 0;
        pre_pushed_frame = UINT32_MAX;
    }

    // Advances the contiguous monotonic sequence cursor across an honored Hybrid Tier-1
    // skip_all frame (where neither NVENC nor MediaCodec encoded/decoded a new P-frame),
    // without masking any real forward gap or disturbing an in-flight pre-push.
    void AdvanceOverSkippedFrame(uint64_t seq_order) noexcept {
        // Host pic_seq does not increment on skipped frames, so the cursor stays exact.
        if (using_host_pic_seq) return;
        if (pre_pushed_seq == 0 && last_pushed_seq != 0 && seq_order == last_pushed_seq + 1u) {
            last_pushed_seq = seq_order;
        }
    }

    // Evaluates a full-frame View-0 push for (seq_order, frame_index):
    //  - SkipAlreadyPrePushed: matches the in-flight pre-push (consumes it).
    //  - PushNormal: strictly sequential next frame with no dangling pre-push.
    //  - ResetAllowIfIdr: forward sequence gap (seq_order > last_pushed_seq + 1) with no
    //    dangling pre-push; caller resets to awaiting_idr + KEYR and tries pushing (an IDR
    //    is accepted immediately while a P-frame is rejected cleanly with -10).
    //  - DropAndResetToIdr: out-of-order/duplicate (seq_order <= last_pushed_seq) or
    //    mismatched dangling pre-push; caller resets to awaiting_idr + KEYR and drops frame.
    HybridPeriphPushAction EvaluateFullFrame(uint64_t seq_order, uint32_t frame_index) noexcept {
        if (seq_order == 0) {
            return HybridPeriphPushAction::DropAndResetToIdr;
        }
        if (pre_pushed_seq != 0) {
            if (pre_pushed_seq == seq_order && pre_pushed_frame == frame_index) {
                pre_pushed_seq = 0;
                pre_pushed_frame = UINT32_MAX;
                return HybridPeriphPushAction::SkipAlreadyPrePushed;
            }
            return HybridPeriphPushAction::DropAndResetToIdr;
        }
        if (last_pushed_seq == 0 || seq_order == last_pushed_seq + 1u) {
            return HybridPeriphPushAction::PushNormal;
        }
        if (seq_order > last_pushed_seq + 1u) {
            return HybridPeriphPushAction::ResetAllowIfIdr;
        }
        return HybridPeriphPushAction::DropAndResetToIdr;
    }
};

// Bounded rate-limiter for automatic Android AMediaCodec async-error recovery.
// Allows up to kMaxRecoveriesPerWindow full decoder tear-down + IDR re-arm cycles
// per rolling 60 s window with a kCooldownMs minimum gap so a permanently broken
// decoder never spin-loops while transient Qualcomm Venus errors self-heal.
struct MediaCodecErrorRecoveryTracker {
    static constexpr int kMaxRecoveriesPerWindow = 3;
    static constexpr double kWindowMs = 60000.0;
    static constexpr double kCooldownMs = 2000.0;

    double window_start_ms = 0.0;
    double last_recovery_ms = 0.0;
    int recoveries_in_window = 0;

    void Reset() {
        window_start_ms = 0.0;
        last_recovery_ms = 0.0;
        recoveries_in_window = 0;
    }

    bool CanBeginRecovery(double now_ms) const {
        if (now_ms <= 0.0) now_ms = 1.0;
        if (last_recovery_ms > 0.0 && (now_ms - last_recovery_ms) < kCooldownMs) {
            return false;
        }
        if (window_start_ms > 0.0 && (now_ms - window_start_ms) < kWindowMs &&
            recoveries_in_window >= kMaxRecoveriesPerWindow) {
            return false;
        }
        return true;
    }

    bool TryBeginRecovery(double now_ms) {
        if (now_ms <= 0.0) now_ms = 1.0;
        if (last_recovery_ms > 0.0 && (now_ms - last_recovery_ms) < kCooldownMs) {
            return false;
        }
        if (window_start_ms <= 0.0 || (now_ms - window_start_ms) >= kWindowMs) {
            window_start_ms = now_ms;
            recoveries_in_window = 0;
        }
        if (recoveries_in_window >= kMaxRecoveriesPerWindow) {
            return false;
        }
        recoveries_in_window++;
        last_recovery_ms = now_ms;
        return true;
    }
};

} // namespace pyrolinkvr
