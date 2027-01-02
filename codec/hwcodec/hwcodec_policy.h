#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <string>
#include <vector>

namespace pyrolinkvr::hwcodec {

// Scores a DXGI adapter for hardware VR video encoding so dual-GPU desktops/laptops
// (e.g. Intel UHD 770 + NVIDIA RTX 3080, or Ryzen iGPU + Radeon/GeForce) automatically
// select the discrete hardware encoder GPU instead of DXGI adapter 0, while rejecting
// software/WARP adapters (e.g. Microsoft Basic Render Driver on GitHub Actions runners).
// Returns < 0 for unsupported software adapters.
inline int ScoreDxgiEncoderAdapter(uint32_t vendor_id,
                                   uint64_t dedicated_video_memory_bytes,
                                   bool is_software) {
    // Reject WARP / Microsoft Basic Render Driver (PCI vendor 0x1414) and software flags.
    if (is_software || vendor_id == 0x1414u || vendor_id == 0u) {
        return -1;
    }
    const uint64_t vram_mb = dedicated_video_memory_bytes / (1024ULL * 1024ULL);
    const int vram_tiebreak = static_cast<int>(std::min<uint64_t>(vram_mb / 64ULL, 500ULL));
    // Discrete NVIDIA (Direct NVENC) > Discrete AMD (Direct AMF) > Discrete Intel Arc >
    // Other discrete GPUs > Integrated GPUs (still selected if it is the only real GPU).
    if (vendor_id == 0x10DEu && vram_mb >= 256ULL) return 4000 + vram_tiebreak;
    if ((vendor_id == 0x1002u || vendor_id == 0x1022u) && vram_mb >= 512ULL) return 3000 + vram_tiebreak;
    if (vendor_id == 0x8086u && vram_mb >= 1024ULL) return 2500 + vram_tiebreak;
    if (vram_mb >= 512ULL) return 2000 + vram_tiebreak;
    return 1000 + vram_tiebreak;
}

// Translates a Win32 named shared-handle path (e.g. L"Local\\PyrolinkVR.Fence" from
// ID3D11Fence::CreateSharedHandle) into candidate NT object-manager paths for
// D3DKMTOpenSyncObjectNtHandleFromName (session BaseNamedObjects first, then global).
inline std::vector<std::wstring> BuildSharedFenceNtPaths(const std::wstring& win32_name,
                                                         uint32_t session_id) {
    std::vector<std::wstring> out;
    if (win32_name.empty()) return out;
    if (win32_name[0] == L'\\') {
        out.push_back(win32_name);
        return out;
    }
    auto ieq_prefix = [](const std::wstring& s, const wchar_t* prefix, size_t plen) -> bool {
        if (s.size() <= plen) return false;
        for (size_t i = 0; i < plen; ++i) {
            wchar_t a = s[i];
            wchar_t b = prefix[i];
            if (a >= L'A' && a <= L'Z') a = static_cast<wchar_t>(a - L'A' + L'a');
            if (b >= L'A' && b <= L'Z') b = static_cast<wchar_t>(b - L'A' + L'a');
            if (a != b) return false;
        }
        return true;
    };
    if (ieq_prefix(win32_name, L"Global\\", 7u)) {
        out.push_back(L"\\BaseNamedObjects\\" + win32_name.substr(7u));
        return out;
    }
    const std::wstring bare = ieq_prefix(win32_name, L"Local\\", 6u)
        ? win32_name.substr(6u)
        : win32_name;
    if (session_id != 0u) {
        out.push_back(L"\\Sessions\\" + std::to_wstring(session_id) + L"\\BaseNamedObjects\\" + bare);
    }
    out.push_back(L"\\BaseNamedObjects\\" + bare);
    return out;
}

// Block granularity for NVENC NV_ENC_QP_MAP_DELTA:
//   H.264 = 16x16 macroblocks, HEVC = 32x32 CTUs (with maxCUSize=32x32), AV1 = 64x64 superblocks.
inline uint32_t QpMapBlockSizeForCodec(int32_t codec_id) {
    if (codec_id == 1) return 16u; // H.264
    if (codec_id == 2) return 32u; // HEVC
    return 64u;                    // AV1
}

// Recommended outer-edge positive QP delta (higher QP = fewer bits in far periphery,
// allowing CBR rate control to spend saved bits sharpening the foveal center).
inline int8_t DefaultMaxPeripheralQpDelta(int32_t codec_id) {
    return (codec_id == 3) ? int8_t(20) : int8_t(6);
}

// Generates a radial smoothstep QP delta map in normalized [0..1] view coordinates.
// Inside inner_radius around (center_u, center_v): delta = 0 (full quality).
// Smoothly ramps to +max_delta by outer_radius = min(0.95, inner_radius + 0.35).
inline void BuildRadialQpDeltaMap(uint32_t width,
                                  uint32_t height,
                                  uint32_t block_size,
                                  float center_u,
                                  float center_v,
                                  float inner_radius,
                                  int8_t max_delta,
                                  std::vector<int8_t>& out_map) {
    out_map.clear();
    if (width == 0 || height == 0 || block_size == 0) return;
    const uint32_t bw = (width + block_size - 1u) / block_size;
    const uint32_t bh = (height + block_size - 1u) / block_size;
    out_map.assign(static_cast<size_t>(bw) * bh, int8_t(0));
    if (max_delta <= 0) return;

    const float cu = std::clamp(center_u, 0.0f, 1.0f);
    const float cv = std::clamp(center_v, 0.0f, 1.0f);
    const float r0 = std::clamp(inner_radius, 0.05f, 0.70f);
    const float r1 = std::min(0.95f, r0 + 0.35f);
    const float inv_span = 1.0f / std::max(r1 - r0, 1e-4f);
    const float inv_w = 1.0f / static_cast<float>(width);
    const float inv_h = 1.0f / static_cast<float>(height);

    for (uint32_t by = 0; by < bh; ++by) {
        const float v = (static_cast<float>(by) + 0.5f) * static_cast<float>(block_size) * inv_h;
        const float dv = v - cv;
        for (uint32_t bx = 0; bx < bw; ++bx) {
            const float u = (static_cast<float>(bx) + 0.5f) * static_cast<float>(block_size) * inv_w;
            const float du = u - cu;
            const float r = std::sqrt(du * du + dv * dv);
            const float t = std::clamp((r - r0) * inv_span, 0.0f, 1.0f);
            const float smooth = t * t * (3.0f - 2.0f * t);
            const int delta = static_cast<int>(std::lround(smooth * static_cast<float>(max_delta)));
            out_map[static_cast<size_t>(by) * bw + bx] =
                static_cast<int8_t>(std::clamp(delta, 0, static_cast<int>(max_delta)));
        }
    }
}

// Horizontal slice count for NVENC H.264/HEVC CABAC parallelization.
// CABAC is strictly serial inside a single slice; splitting 4K high-bitrate VR frames into
// 4 horizontal slices (sliceMode = 3, sliceModeData = 4) cuts per-frame entropy tail latency.
inline uint32_t RecommendedNvEncSliceCount(int32_t codec_id, uint32_t width, uint32_t height) {
    if (codec_id != 1 && codec_id != 2) return 0u; // H.264 & HEVC only (AV1 uses tiles)
    if (width < 1920u || height < 1080u) return 0u;
    return 4u;
}

// NVENC P2 ULL policy: P2 adds ~1-2 ms on single-NVENC GPUs (pushing 4K90 near 11.1 ms),
// so auto-promote focus streams to P2 ULL only on multi-engine GPUs (RTX 4090/5090, engines > 1)
// or when explicitly forced via PYROLINKVR_HWENC_PRESET_P2=1.
inline bool ShouldPreferNvEncPresetP2(bool is_focus, int encoder_engines, bool force_p2_env) {
    if (!is_focus) return false;
    return (encoder_engines > 1) || force_p2_env;
}

// Quality preset gate for Hybrid View 0 (HEVC periphery): keep pure fixed-function P1 1-pass
// by default so Hybrid View 0 stays at ~1.7 ms without contending with the VR game or
// PyroWave Focus Vulkan compute queue; allow explicit P2 1-pass opt-in via
// PYROLINKVR_HWENC_PRESET_P2=1.
inline bool ShouldPreferHybridPeriphQualityPreset(int /*encoder_engines*/, bool force_p2_env) {
    return force_p2_env;
}

// NVENC CBR VBV buffer size in bits:
// - Focus / single-stream: 2x per-frame budget for tight single-stream wire pacing.
// - Hybrid View 0 periphery (is_focus == false): 4x per-frame budget so startup/PLI IDRs
//   and rapid head-turn motion residuals never starve VBV and crush QP into blurry blocks.
inline uint32_t ComputeNvEncVbvBits(uint32_t bps, int32_t fps, bool is_focus = true) {
    const uint64_t f = static_cast<uint64_t>(std::max(1, fps));
    const uint64_t mult = is_focus ? 2ULL : 4ULL;
    return static_cast<uint32_t>(std::clamp<uint64_t>((uint64_t(bps) * mult) / f, 131072ULL, 64'000'000ULL));
}

// Multi-engine split-frame NVENC policy: enable automatic 2/3-strip split encoding on GPUs
// with >1 NVENC engine (e.g. RTX 4090 / 5090) for large HEVC/AV1 surfaces at >= 30 Mbps.
inline bool ShouldUseSplitFrameNvEnc(int32_t codec_id,
                                     int encoder_engines,
                                     uint32_t width,
                                     uint32_t height,
                                     int32_t bitrate_bps) {
    if (codec_id == 1) return false; // H.264 single-engine only
    if (encoder_engines <= 1) return false;
    if (bitrate_bps < 30'000'000) return false;
    return static_cast<uint64_t>(width) * static_cast<uint64_t>(height) >= 2560ULL * 1440ULL;
}

// Computes the headset-side hardware decoder stereo pixel ceiling (scaled by refresh rate).
// headset_family matches PyrolinkVR.Protocol.ControllerFamily (1=Quest1, 2=Quest2, 3=Quest3,
// 4=Quest3S, 5=QuestPro, 6=PlayForDreamMR, 7=Pico3, 8=Pico4, 9=Pico4Ultra, 10=ViveFocus, 11=SteamFrame).
inline uint32_t ComputeHeadsetDecodeStereoPixelCap(int32_t headset_family,
                                                   int32_t codec_id,
                                                   int32_t target_fps) {
    const double fps = static_cast<double>(std::clamp(target_fps, 60, 144));
    const bool pfdm_hi = (headset_family == 6 && (codec_id == 2 || codec_id == 3));
    double base_90 = 8'000'000.0;
    switch (headset_family) {
        case 1: // Quest1
        case 2: // Quest2
        case 7: // Pico3
        case 8: // Pico4
            base_90 = 3'800'000.0;
            break;
        case 5:  // QuestPro
        case 10: // ViveFocus
            base_90 = 4'800'000.0;
            break;
        case 6:  // PlayForDreamMR (XR2+ Gen 2 8K60 VPU + 3840x3552/eye OLED)
            base_90 = pfdm_hi ? 12'000'000.0 : 8'000'000.0;
            break;
        default: // Quest3 / Quest3S / Pico4Ultra / SteamFrame / Generic
            base_90 = 8'000'000.0;
            break;
    }
    const long max_cap = pfdm_hi ? 12'200'000L : 8'000'000L;
    const double scaled = base_90 * (90.0 / fps);
    return static_cast<uint32_t>(std::clamp(std::lround(scaled), 3'600'000L, max_cap));
}

// Maximum hardware stereo width for single-stream warped encoding.
// H.264 stays at 3840 (Level 5.2 / NVENC 4096 ceiling); HEVC/AV1 on PlayForDreamMR
// (XR2+ Gen 2, wide 2.6:1 stereo aspect) unlocks 5632 so 12.0 Mpx uses 5568x2112
// (full ~2112p vertical height) instead of stopping at 4544x1728.
inline uint32_t ComputeSingleStreamWarpedMaxWidth(int32_t codec_id, int32_t headset_family) {
    if (headset_family == 6 && (codec_id == 2 || codec_id == 3)) {
        return 5632u;
    }
    return 3840u;
}

// Automatic hardware single-stream stereo pixel budget from live GPU capabilities
// (NVENC engine count, AV1 generational support, AMF/MFT backend), refresh rate, and headset family.
inline uint32_t ComputeHardwareAutoStereoPixelBudget(int encoder_engines,
                                                     bool supports_av1,
                                                     bool is_nvenc,
                                                     bool is_amf,
                                                     int32_t codec_id,
                                                     int32_t target_fps,
                                                     int32_t headset_family) {
    const double fps = static_cast<double>(std::clamp(target_fps, 60, 144));
    const uint32_t hmd_cap = ComputeHeadsetDecodeStereoPixelCap(headset_family, codec_id, target_fps);
    const bool high_cap = (hmd_cap > 8'000'000u);
    double pc_base_90 = 4'200'000.0;
    if (is_nvenc) {
        if (encoder_engines >= 2) {
            pc_base_90 = high_cap ? 12'000'000.0 : 8'000'000.0; // Multi-NVENC (RTX 4070 Ti / 4080 / 4090 / 5090)
        } else if (supports_av1) {
            pc_base_90 = 6'200'000.0; // Single-NVENC Ada/Blackwell (8th/9th-gen NVENC)
        } else {
            pc_base_90 = 5'200'000.0; // Single-NVENC Turing/Ampere (e.g. RTX 3080)
        }
    } else if (is_amf) {
        pc_base_90 = supports_av1 ? 6'200'000.0 : 5'200'000.0;
    }
    const long pc_max = high_cap ? 12'200'000L : 8'000'000L;
    const double pc_scaled = pc_base_90 * (90.0 / fps);
    const uint32_t pc_cap = static_cast<uint32_t>(std::clamp(std::lround(pc_scaled), 3'600'000L, pc_max));
    return std::min(pc_cap, hmd_cap);
}

// Refines the single-stream stereo pixel budget from a measured warmed-up encode time.
// Aims for <= 55% of the display frame period (6.11 ms @ 90 Hz, 6.88 ms @ 80 Hz, 4.58 ms @ 120 Hz).
inline uint32_t CalibratePixelBudgetFromWarmupMs(uint32_t hmd_cap_px,
                                                 uint32_t probed_px,
                                                 double median_encode_ms,
                                                 int32_t target_fps) {
    const uint32_t ceiling = std::clamp(hmd_cap_px, 3'600'000u, 12'500'000u);
    if (probed_px < 500'000u || !std::isfinite(median_encode_ms) || median_encode_ms <= 0.05) {
        return ceiling;
    }
    const double fps = static_cast<double>(std::clamp(target_fps, 60, 144));
    const double target_ms = std::clamp((1000.0 / fps) * 0.55, 4.5, 7.5);
    if (median_encode_ms <= target_ms) {
        return ceiling;
    }
    const double scaled = static_cast<double>(probed_px) * (target_ms / median_encode_ms);
    const long rounded = std::lround(scaled);
    return static_cast<uint32_t>(std::clamp<long>(rounded, 3'600'000L, static_cast<long>(ceiling)));
}

// Bitrate-gated PC pre-encode luma CAS strength:
// At high bitrates (>= 150 Mbps HEVC/AV1, >= 200 Mbps H.264), gentle contrast-adaptive
// luma sharpening on the clean full-res eye source survives encoding cleanly and lets the
// headset skip its 5-tap post-decode CAS shader (saving ~1 ms of Adreno GPU draw time).
inline float ComputePcPreEncodeCasStrength(bool client_luma_sharpen,
                                           double active_mbps,
                                           int32_t codec_id) {
    if (!client_luma_sharpen) return 0.0f;
    const double threshold_mbps = (codec_id == 1) ? 200.0 : 150.0;
    return (active_mbps >= threshold_mbps) ? 0.18f : 0.0f;
}

// Validates whether an NVENC reference-picture invalidation window [last_good+1 .. latest-1]
// is still completely inside the active DPB since the last IDR frame.
inline bool CanInvalidateRefRange(uint64_t last_good_idx,
                                  uint64_t latest_encoded_idx,
                                  uint64_t last_idr_idx,
                                  uint32_t dpb_frames) {
    if (dpb_frames < 2u || latest_encoded_idx == 0u) return false;
    if (last_good_idx < last_idr_idx) return false;
    if (last_good_idx + 1u >= latest_encoded_idx) return false;
    return (latest_encoded_idx - 1u - last_good_idx) < static_cast<uint64_t>(dpb_frames);
}

// Hybrid Foveated Codec (HEVC Periphery + PyroWave Focus) bitrate split policy:
// View 0 packed stereo HEVC periphery gets 25% of total bitrate clamped to [25, 50] Mbps;
// Views 2 & 3 PyroWave focus tiles get the remaining 75%+ (min 15 Mbps).
inline void SplitHybridBitrateBps(int32_t total_bitrate_bps,
                                  int32_t& out_periph_hevc_bps,
                                  int32_t& out_focus_pyrowave_bps) {
    const int32_t clamped_total = std::clamp(total_bitrate_bps, 40'000'000, 600'000'000);
    const int32_t periph_bps = std::clamp(
        static_cast<int32_t>(std::lround(static_cast<double>(clamped_total) * 0.25)),
        25'000'000, 50'000'000);
    const int32_t focus_bps = std::max(15'000'000, clamped_total - periph_bps);
    out_periph_hevc_bps = periph_bps;
    out_focus_pyrowave_bps = focus_bps;
}

// 64-px CTU-aligned packed side-by-side stereo dimensions for Hybrid View 0 (HEVC periphery).
inline void ComputeHybridPeriphStereoExtent(uint32_t eye_w,
                                            uint32_t eye_h,
                                            uint32_t& out_stereo_w,
                                            uint32_t& out_stereo_h,
                                            uint32_t max_stereo_pixels = 4'200'000u,
                                            uint32_t max_width = 3200u,
                                            uint32_t max_height = 1280u) {
    const double src_w = static_cast<double>(std::max<uint32_t>(64u, eye_w)) * 2.0;
    const double src_h = static_cast<double>(std::max<uint32_t>(64u, eye_h));
    double scale = 1.0;
    if (src_w > static_cast<double>(max_width)) scale = std::min(scale, static_cast<double>(max_width) / src_w);
    if (src_h > static_cast<double>(max_height)) scale = std::min(scale, static_cast<double>(max_height) / src_h);
    const double cur_px = (src_w * scale) * (src_h * scale);
    if (cur_px > static_cast<double>(max_stereo_pixels)) {
        scale *= std::sqrt(static_cast<double>(max_stereo_pixels) / cur_px);
    }
    out_stereo_w = std::max<uint32_t>(128u, static_cast<uint32_t>(std::floor(src_w * scale)) & ~63u);
    out_stereo_h = std::max<uint32_t>(64u, static_cast<uint32_t>(std::floor(src_h * scale)) & ~63u);
}

// Optional periodic IDR interval (in frames) for Hybrid peripheral HEVC (is_focus == false).
// With proactive 10:1/5:1 XOR FEC, HybridPeriphPushGuard, and on-demand KEYR PLI recovery,
// Hybrid View 0 defaults to infinite GOP (returns 0) so forced 10-second intra-only IDRs
// never drain VBV and pulse blurry peripheral macroblocks on clean links.
// override_seconds: <=0 = disabled (default), >0 = opt-in clamped to [2, 120] seconds.
inline uint32_t ComputePeriodicIdrIntervalFrames(bool is_focus,
                                                 int32_t fps,
                                                 int32_t override_seconds = -1) noexcept {
    if (is_focus) return 0u;
    if (override_seconds <= 0) return 0u;
    const int32_t sec = std::clamp(override_seconds, 2, 120);
    const uint32_t clamped_fps = static_cast<uint32_t>(std::clamp(fps, 30, 144));
    return clamped_fps * static_cast<uint32_t>(sec);
}

// Returns true when enough frames have elapsed since last_idr_frame_idx to trigger a periodic IDR.
inline bool ShouldTriggerPeriodicIdr(uint64_t next_frame_idx,
                                     uint64_t last_idr_frame_idx,
                                     uint32_t interval_frames) noexcept {
    if (interval_frames == 0u || next_frame_idx <= last_idr_frame_idx) return false;
    return (next_frame_idx - last_idr_frame_idx) >= static_cast<uint64_t>(interval_frames);
}

} // namespace pyrolinkvr::hwcodec
