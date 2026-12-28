#pragma once

#include <algorithm>
#include <array>
#include <cstdint>
#include <cstdio>
#include <string>

namespace pyrolinkvr::hwcodec {

inline constexpr uint32_t kPciVendorAmd = 0x1002u;

inline bool IsAmdPciVendor(uint32_t vendor_id) {
    return vendor_id == kPciVendorAmd;
}

enum class AmfLatencyTier : uint8_t {
    UltraLowLatency = 0,
    LowLatency = 1,
};

enum class AmfPresetTier : uint8_t {
    Speed = 0,
    Balanced = 1,
};

// Pre-RDNA Radeon drivers (e.g. Polaris/Vega) can reject ULTRA_LOW_LATENCY on Init();
// always attempt UltraLowLatency first for modern RDNA GPUs and fall back to LowLatency.
inline std::array<AmfLatencyTier, 2> BuildAmfUsageFallbackOrder() {
    return {AmfLatencyTier::UltraLowLatency, AmfLatencyTier::LowLatency};
}

// Peripheral views always use Speed for minimal 4-view latency; Focus views use Balanced
// when pixel rate fits comfortably inside single-engine real-time headroom, else Speed.
inline AmfPresetTier SelectAmfPresetTier(bool is_focus, uint32_t width, uint32_t height, int32_t fps) {
    if (!is_focus) return AmfPresetTier::Speed;
    const uint64_t px_per_sec =
        static_cast<uint64_t>(width) * static_cast<uint64_t>(height) * static_cast<uint64_t>(std::max(1, fps));
    return (px_per_sec <= 165'000'000ULL) ? AmfPresetTier::Balanced : AmfPresetTier::Speed;
}

// 2x per-frame VBV buffer absorbs IDR keyframes and rapid head turns without crushing QP.
inline int64_t ComputeAmfVbvBits(int32_t bitrate_bps, int32_t fps) {
    const int64_t bps = std::clamp<int64_t>(bitrate_bps, 2'000'000LL, 1'000'000'000LL);
    const int64_t f = std::max<int64_t>(1LL, fps);
    return std::clamp<int64_t>((bps * 2LL) / f, 131072LL, 64'000'000LL);
}

// Horizontal slice/tile-row count for AMF >=1080p streams (parallelizes entropy coding
// and bounds per-slice latency; smaller views stay single-slice).
inline uint32_t RecommendedAmfSliceCount(int32_t codec_id, uint32_t width, uint32_t height) {
    if (codec_id < 1 || codec_id > 3) return 1u;
    if (width < 1920u || height < 1080u) return 1u;
    return 4u;
}

// 2-frame access-unit size cap prevents one complex frame from monopolizing the VBV buffer.
inline int64_t ComputeAmfMaxAuBits(int32_t bitrate_bps, int32_t fps) {
    return ComputeAmfVbvBits(bitrate_bps, fps);
}

// H.264 stays 8-bit; HEVC and AV1 can negotiate 10-bit P010 when supported by the GPU.
inline bool SupportsAmf10BitCodec(int32_t codec_id) {
    return codec_id == 2 || codec_id == 3;
}

inline std::string FormatAmfBackendInfo(AmfLatencyTier latency,
                                        AmfPresetTier preset,
                                        bool ten_bit,
                                        bool aq_enabled,
                                        uint32_t slice_count = 1u,
                                        bool max_au_set = false) {
    char slice_tag[20]{};
    if (slice_count > 1u) {
        std::snprintf(slice_tag, sizeof(slice_tag), " slices=%u", slice_count);
    }
    char buf[128];
    std::snprintf(buf, sizeof(buf), "AMF %s %s %s%s%s%s 2xVBV",
                  latency == AmfLatencyTier::UltraLowLatency ? "ULL" : "LL",
                  preset == AmfPresetTier::Balanced ? "Bal" : "Spd",
                  ten_bit ? "10b" : "8b",
                  aq_enabled ? " AQ" : "",
                  slice_tag,
                  max_au_set ? " maxAU" : "");
    return std::string(buf);
}

} // namespace pyrolinkvr::hwcodec
