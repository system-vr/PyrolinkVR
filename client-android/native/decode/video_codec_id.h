// Wire-level video codec identifier shared by host tests, decoders, and Android/Linux clients.
// Kept dependency-free (no Vulkan headers) so host unit tests compile without Vulkan SDK.
#pragma once

#include <cstdint>

namespace pyrolinkvr {

// Wire-level codec identifier matching C# PyrolinkVR.Video.VideoCodecId.
enum class VideoCodecId : uint8_t {
    PyroWave = 0,
    H264 = 1,
    Hevc = 2,
    Av1 = 3,
    HybridHevcPyroWave = 4,
};

inline bool IsHybridCodec(VideoCodecId id) {
    return id == VideoCodecId::HybridHevcPyroWave;
}

// Pure inter-frame codecs (single-stream warped H.264/HEVC/AV1).
// Returns false for HybridHevcPyroWave so PyroWave focus views keep intra-frame / partial-prefix
// behavior; use IsViewInterFrame(id, view_idx) for per-view IDR/CSD/awaiting-IDR logic.
inline bool IsInterFrameCodec(VideoCodecId id) {
    return id == VideoCodecId::H264 || id == VideoCodecId::Hevc || id == VideoCodecId::Av1;
}

inline bool IsViewInterFrame(VideoCodecId id, int view_idx) {
    if (id == VideoCodecId::HybridHevcPyroWave) {
        return view_idx == 0; // View 0 = packed stereo HEVC periph; Views 2,3 = intra PyroWave focus
    }
    return IsInterFrameCodec(id);
}

inline uint32_t ExpectedViewMask(VideoCodecId id, bool foveated, bool single_warped) {
    if (single_warped) return 0x1u;
    if (id == VideoCodecId::HybridHevcPyroWave && foveated) return 0xDu; // Views 0, 2, 3 (View 1 unused)
    return foveated ? 0xFu : 0x1u;
}

} // namespace pyrolinkvr
