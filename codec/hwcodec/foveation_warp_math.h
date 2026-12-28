#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <vector>

namespace pyrolinkvr {

inline constexpr uint8_t  kViewIndexSingleWarpedStereo = 4u;
inline constexpr uint16_t kSingleWarpHeaderMagic       = 0x5746u; // 'F', 'W'
inline constexpr size_t   kSingleWarpHeaderSize          = 20u;
inline constexpr uint16_t kSingleWarpHeightPcCasFlag     = 0x8000u;
inline constexpr uint16_t kSingleWarpHeightRectFoveaFlag = 0x4000u;

struct SingleWarpParams {
    float left_ax = 0.29f;
    float left_ay = 0.29f;
    float right_ax = 0.29f;
    float right_ay = 0.29f;
    float fovea_frac = 0.42f;   // horizontal fovea fraction
    float density_x = 0.20f;
    float density_y = 0.20f;
    bool pc_cas_applied = false;
    float fovea_frac_y = 0.0f;  // vertical fovea fraction (<= 0 falls back to fovea_frac)

    float effective_fovea_x() const { return std::clamp(fovea_frac, 0.15f, 0.90f); }
    float effective_fovea_y() const {
        return std::clamp((fovea_frac_y > 0.01f) ? fovea_frac_y : fovea_frac, 0.15f, 0.90f);
    }
};

// Piecewise-linear foveation forward warp (full eye UV u in [0,1] -> packed eye UV e in [0,1]).
// Used in the headset defoveation fragment shader (yuv2rgb.frag) to sample the warped stereo image.
inline float ForwardFoveationWarpAxis(float u, float a, float f, float s) {
    const float fc = std::clamp(f, 0.15f, 0.90f);
    const float sc = std::clamp(s, 0.10f, 1.00f);
    const float ac = std::clamp(a, 0.0f, 1.0f - fc);
    const float uc = std::clamp(u, 0.0f, 1.0f);
    const float span = fc + (1.0f - fc) * sc;
    float p = 0.0f;
    if (uc < ac) {
        p = uc * sc;
    } else if (uc <= ac + fc) {
        p = ac * sc + (uc - ac);
    } else {
        p = ac * sc + fc + (uc - ac - fc) * sc;
    }
    return std::clamp(p / span, 0.0f, 1.0f);
}

// Exact analytical inverse of ForwardFoveationWarpAxis (packed eye UV e in [0,1] -> full eye UV u in [0,1]).
// Used in the PC D3D11 HLSL warp shader to compress both eyes into one NV12/P010 stereo frame.
inline float InverseFoveationWarpAxis(float e, float a, float f, float s) {
    const float fc = std::clamp(f, 0.15f, 0.90f);
    const float sc = std::clamp(s, 0.10f, 1.00f);
    const float ac = std::clamp(a, 0.0f, 1.0f - fc);
    const float ec = std::clamp(e, 0.0f, 1.0f);
    const float span = fc + (1.0f - fc) * sc;
    const float p = ec * span;
    if (p < ac * sc) {
        return std::clamp(p / sc, 0.0f, 1.0f);
    }
    if (p <= ac * sc + fc) {
        return std::clamp(ac + (p - ac * sc), 0.0f, 1.0f);
    }
    return std::clamp(ac + fc + (p - ac * sc - fc) / sc, 0.0f, 1.0f);
}

// Computes hardware-safe side-by-side stereo coded dimensions aligned to 64-pixel
// HEVC CTU / AV1 superblock boundaries (width % 64 == 0, height % 64 == 0).
// Eliminates partial-CTU encode overhead and Qualcomm MediaCodec AHB row padding (e.g. 2064->2080).
inline void ComputeSingleStreamWarpedStereoExtent(uint32_t eye_w,
                                                  uint32_t eye_h,
                                                  uint32_t& out_stereo_w,
                                                  uint32_t& out_stereo_h,
                                                  uint32_t max_stereo_pixels = 8'000'000u,
                                                  uint32_t max_width = 3840u,
                                                  uint32_t max_height = 2160u) {
    const double src_w = static_cast<double>(std::max<uint32_t>(64u, eye_w)) * 2.0;
    const double src_h = static_cast<double>(std::max<uint32_t>(64u, eye_h));
    double scale = 1.0;
    if (src_w > static_cast<double>(max_width)) {
        scale = std::min(scale, static_cast<double>(max_width) / src_w);
    }
    if (src_h > static_cast<double>(max_height)) {
        scale = std::min(scale, static_cast<double>(max_height) / src_h);
    }
    const double cur_px = (src_w * scale) * (src_h * scale);
    if (cur_px > static_cast<double>(max_stereo_pixels)) {
        scale *= std::sqrt(static_cast<double>(max_stereo_pixels) / cur_px);
    }
    uint32_t sw = static_cast<uint32_t>(std::floor(src_w * scale)) & ~63u;
    uint32_t sh = static_cast<uint32_t>(std::floor(src_h * scale)) & ~63u;
    out_stereo_w = std::max<uint32_t>(128u, sw);
    out_stereo_h = std::max<uint32_t>(64u, sh);
}

// Parses the 20-byte SingleStreamWarpHeader from a view-4 payload.
inline bool ParseSingleStreamWarpHeader(const uint8_t* data,
                                        size_t len,
                                        uint16_t& out_width,
                                        uint16_t& out_height,
                                        bool& out_color_flag_present,
                                        bool& out_ycocg,
                                        SingleWarpParams& out_params) {
    if (!data || len < kSingleWarpHeaderSize) return false;
    auto rd16 = [](const uint8_t* p) -> uint16_t {
        return static_cast<uint16_t>(p[0] | (static_cast<uint16_t>(p[1]) << 8));
    };
    if (rd16(data + 0) != kSingleWarpHeaderMagic) return false;
    const uint16_t raw_w = rd16(data + 2);
    const uint16_t raw_h = rd16(data + 4);
    out_color_flag_present = (raw_w & 0x8000u) != 0u;
    out_ycocg = (raw_w & 0x4000u) != 0u;
    out_width = static_cast<uint16_t>(raw_w & 0x3FFFu);
    out_height = static_cast<uint16_t>(raw_h & 0x3FFFu);
    out_params.pc_cas_applied = (raw_h & kSingleWarpHeightPcCasFlag) != 0u;
    if (out_width < 64u || out_height < 64u) return false;
    constexpr float kInvU16 = 1.0f / 65535.0f;
    out_params.left_ax    = std::clamp(static_cast<float>(rd16(data + 6))  * kInvU16, 0.0f, 0.85f);
    out_params.left_ay    = std::clamp(static_cast<float>(rd16(data + 8))  * kInvU16, 0.0f, 0.85f);
    out_params.right_ax   = std::clamp(static_cast<float>(rd16(data + 10)) * kInvU16, 0.0f, 0.85f);
    out_params.right_ay   = std::clamp(static_cast<float>(rd16(data + 12)) * kInvU16, 0.0f, 0.85f);
    if ((raw_h & kSingleWarpHeightRectFoveaFlag) != 0u) {
        constexpr float kInvU8 = 1.0f / 255.0f;
        out_params.fovea_frac   = std::clamp(static_cast<float>(data[14]) * kInvU8, 0.15f, 0.90f);
        out_params.fovea_frac_y = std::clamp(static_cast<float>(data[15]) * kInvU8, 0.15f, 0.90f);
    } else {
        const float f = std::clamp(static_cast<float>(rd16(data + 14)) * kInvU16, 0.15f, 0.90f);
        out_params.fovea_frac   = f;
        out_params.fovea_frac_y = f;
    }
    out_params.density_x  = std::clamp(static_cast<float>(rd16(data + 16)) * kInvU16, 0.10f, 1.00f);
    out_params.density_y  = std::clamp(static_cast<float>(rd16(data + 18)) * kInvU16, 0.10f, 1.00f);
    return true;
}

// Writes the 20-byte SingleStreamWarpHeader into dst (must have >= 20 bytes).
inline void WriteSingleStreamWarpHeader(uint8_t* dst,
                                        uint16_t coded_width,
                                        uint16_t coded_height,
                                        bool ycocg,
                                        const SingleWarpParams& params) {
    auto wr16 = [](uint8_t* p, uint16_t v) {
        p[0] = static_cast<uint8_t>(v & 0xFFu);
        p[1] = static_cast<uint8_t>((v >> 8) & 0xFFu);
    };
    auto f2u16 = [](float v) -> uint16_t {
        return static_cast<uint16_t>(std::lround(std::clamp(v, 0.0f, 1.0f) * 65535.0f));
    };
    uint16_t enc_w = static_cast<uint16_t>((coded_width & 0x3FFFu) | 0x8000u | (ycocg ? 0x4000u : 0u));
    wr16(dst + 0, kSingleWarpHeaderMagic);
    wr16(dst + 2, enc_w);
    const float fx = params.effective_fovea_x();
    const float fy = params.effective_fovea_y();
    const bool rect_fovea = (std::fabs(fx - fy) >= 0.002f);
    const uint16_t enc_h = static_cast<uint16_t>((coded_height & 0x3FFFu) |
        (params.pc_cas_applied ? kSingleWarpHeightPcCasFlag : 0u) |
        (rect_fovea ? kSingleWarpHeightRectFoveaFlag : 0u));
    wr16(dst + 4, enc_h);
    wr16(dst + 6, f2u16(params.left_ax));
    wr16(dst + 8, f2u16(params.left_ay));
    wr16(dst + 10, f2u16(params.right_ax));
    wr16(dst + 12, f2u16(params.right_ay));
    if (rect_fovea) {
        dst[14] = static_cast<uint8_t>(std::clamp<long>(std::lround(fx * 255.0f), 0L, 255L));
        dst[15] = static_cast<uint8_t>(std::clamp<long>(std::lround(fy * 255.0f), 0L, 255L));
    } else {
        wr16(dst + 14, f2u16(fx));
    }
    wr16(dst + 16, f2u16(params.density_x));
    wr16(dst + 18, f2u16(params.density_y));
}

// Builds a dual-eye stereo NV_ENC_QP_MAP_DELTA directly in packed warped coordinates:
//   - Inside each eye's fovea [a, a + F]: QP delta == 0 (full CBR quality).
//   - Outside the fovea: smoothstep ramp up to +max_delta toward the outer edge of each eye.
inline void BuildStereoWarpedQpDeltaMap(uint32_t stereo_width,
                                        uint32_t stereo_height,
                                        uint32_t block_size,
                                        const SingleWarpParams& p,
                                        int8_t max_delta,
                                        std::vector<int8_t>& out_map) {
    out_map.clear();
    if (stereo_width < 2u || stereo_height < 2u || block_size == 0u) return;
    const uint32_t bw = (stereo_width + block_size - 1u) / block_size;
    const uint32_t bh = (stereo_height + block_size - 1u) / block_size;
    out_map.assign(static_cast<size_t>(bw) * bh, int8_t(0));
    if (max_delta <= 0) return;

    const float inv_w = 1.0f / static_cast<float>(stereo_width);
    const float inv_h = 1.0f / static_cast<float>(stereo_height);
    const float fx = p.effective_fovea_x();
    const float fy = p.effective_fovea_y();
    const float half_fx = 0.5f * fx;
    const float half_fy = 0.5f * fy;

    for (uint32_t by = 0; by < bh; ++by) {
        const float ev = std::clamp((static_cast<float>(by) + 0.5f) * static_cast<float>(block_size) * inv_h, 0.0f, 1.0f);
        for (uint32_t bx = 0; bx < bw; ++bx) {
            const float u_stereo = (static_cast<float>(bx) + 0.5f) * static_cast<float>(block_size) * inv_w;
            const bool right_eye = (u_stereo >= 0.5f);
            const float eu = std::clamp(right_eye ? ((u_stereo - 0.5f) * 2.0f) : (u_stereo * 2.0f), 0.0f, 1.0f);
            const float ax = right_eye ? p.right_ax : p.left_ax;
            const float ay = right_eye ? p.right_ay : p.left_ay;

            const float ux = InverseFoveationWarpAxis(eu, ax, fx, p.density_x);
            const float uy = InverseFoveationWarpAxis(ev, ay, fy, p.density_y);
            const float cx = ax + half_fx;
            const float cy = ay + half_fy;
            const float dx = std::max(0.0f, std::fabs(ux - cx) - half_fx);
            const float dy = std::max(0.0f, std::fabs(uy - cy) - half_fy);
            const float dist = std::sqrt(dx * dx + dy * dy);
            const float t = std::clamp(dist / 0.35f, 0.0f, 1.0f);
            const float smooth = t * t * (3.0f - 2.0f * t);
            const int delta = static_cast<int>(std::lround(smooth * static_cast<float>(max_delta)));
            out_map[static_cast<size_t>(by) * bw + bx] =
                static_cast<int8_t>(std::clamp(delta, 0, static_cast<int>(max_delta)));
        }
    }
}

} // namespace pyrolinkvr
