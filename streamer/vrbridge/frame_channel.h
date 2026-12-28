// PyrolinkVR VR frame channel — the hand-off between the SteamVR driver and the streamer.
//
// Why shared memory: the driver is a native DLL inside SteamVR's compositor process, and the
// streamer is a separate .NET process that owns the codec, the wire format and the session
// keys. Putting the encoder in the driver would duplicate all of that and stall the
// compositor for a whole frame interval. So the driver composites both eyes into one
// side-by-side BGRA surface and publishes it here; the streamer picks it up and encodes.
//
// Latest-wins, single slot. A VR frame is worthless once a newer one exists, so this never
// queues: the driver overwrites, the reader takes the newest. That is the same rule the
// tracking uplink and the video transport already follow.
//
// Layout (all little-endian, 64-byte aligned header so the pixels start on a cache line):
//
//   offset  size  field
//   0       4     magic 'PLVK'
//   4       4     version (1)
//   8       4     width  (full side-by-side canvas)
//   12      4     height
//   16      4     stride (bytes per row; may exceed width*4)
//   20      4     reserved0 (bit 31: zero-copy, bit 30: fence-sync, bit 29: game GPU valid, bits 8..23: game GPU 10us, bits 0..7: eye layout)
//   24      8     frame_index (monotonic; 0 = never written)
//   32      8     pose_id (which head pose this frame was rendered for; 0 = unknown)
//   40      8     render_time_us (driver clock, for latency accounting)
//   48      8     sequence (odd while a write is in progress, even when stable)
//   56      8     submit_time_us (when SteamVR submitted the eyes; same clock as render_time_us)
//   64      4     active_game_eye_width (L0 game layer submitted eye width; 0 = unknown / compositor-only)
//   68      4     active_game_eye_height (L0 game layer submitted eye height; 0 = unknown / compositor-only)
//   72      8     adapter_luid (Win32 DXGI LUID of GPU owning zero-copy targets; 0 on Linux)
//   80      4     adapter_luid_valid (1 when adapter_luid is valid, 0 otherwise)
//   84      44    reserved_v2 (zeroed for future extensions)
//   128     ...   BGRA pixels, stride * height bytes (or 8-byte fence value in zero-copy mode)
//
// The sequence counter is a seqlock: the writer makes it odd before touching pixels and even
// after. A reader that sees an odd value, or an even value that changed across its copy, was
// racing a write and must retry. This avoids a cross-process mutex, which would let a crashed
// or suspended compositor block the streamer indefinitely.
#pragma once

#include <cstdint>

namespace pyrolinkvr {

constexpr uint32_t kFrameChannelMagic = 0x4B564C50;  // 'PLVK' little-endian
constexpr uint32_t kFrameChannelVersion = 2;
constexpr uint32_t kFrameChannelHeaderSize = 128;

// Named objects. Local\ keeps them per-session, so two users on one machine do not collide.
constexpr const char* kFrameChannelName = "Local\\PyrolinkVR.Frame";
// Signalled by the driver whenever a new frame finishes publishing, so the streamer wakes up
// within microseconds instead of polling on a fixed timer.
constexpr const char* kFrameChannelEventName = "Local\\PyrolinkVR.FrameReady";
// Zero-copy D3D11->Vulkan shared target NT handles (one per ring slot in DirectMode).
constexpr uint32_t kFrameFlagZeroCopy = 0x80000000u;
constexpr uint32_t kFrameFlagFenceSync = 0x40000000u;
constexpr uint32_t kFrameFlagGameGpuValid = 0x20000000u;
constexpr uint32_t kFrameFlagDuplicate = 0x10000000u;
constexpr uint32_t kFrameFlagFullRatePresents = 0x08000000u;
constexpr uint32_t kFrameGameGpuShift = 8;
constexpr uint32_t kFrameGameGpuMask = 0x00FFFF00u;
constexpr uint32_t kFrameTargetMask = 0x000000FFu;
constexpr const wchar_t* kFrameTargetHandleNames[3] = {
    L"Local\\PyrolinkVR.Target0",
    L"Local\\PyrolinkVR.Target1",
    L"Local\\PyrolinkVR.Target2",
};
constexpr const wchar_t* kFrameFenceHandleName = L"Local\\PyrolinkVR.Fence";

struct FrameChannelHeader {
    uint32_t magic;
    uint32_t version;
    uint32_t width;
    uint32_t height;
    uint32_t stride;
    uint32_t reserved0;
    uint64_t frame_index;
    uint64_t pose_id;
    uint64_t render_time_us;
    uint64_t sequence;
        // When SteamVR handed the finished eyes to the driver (SubmitLayer), on the same clock as
        // render_time_us. The gap between the two is the driver's own queueing, and the gap from
        // here to the streamer's pickup is the hand-off cost. Without it "the PC is slow" cannot be
        // attributed to the game, the driver or the encoder.
        uint64_t submit_time_us;
    uint32_t active_game_eye_width;
    uint32_t active_game_eye_height;
    uint64_t adapter_luid;
    uint32_t adapter_luid_valid;
    uint8_t reserved_v2[44];
};

// Scores a DXGI adapter for SteamVR DirectMode ownership so dual-GPU PCs (e.g. Intel UHD 770 +
// NVIDIA RTX 3080) keep the driver, SteamVR compositor, hwcodec, and PyroWave on the same discrete GPU.
inline int ScoreDxgiVrAdapter(uint32_t vendor_id, uint64_t dedicated_vram_bytes, bool is_software) {
    if (is_software || vendor_id == 0x1414u || vendor_id == 0u) return -1;
    const uint64_t vram_mb = dedicated_vram_bytes / (1024ull * 1024ull);
    const int tiebreak = static_cast<int>(vram_mb / 64ull > 500ull ? 500ull : vram_mb / 64ull);
    if (vendor_id == 0x10DEu && vram_mb >= 256ull) return 4000 + tiebreak;
    if ((vendor_id == 0x1002u || vendor_id == 0x1022u) && vram_mb >= 512ull) return 3000 + tiebreak;
    if (vendor_id == 0x8086u && vram_mb >= 1024ull) return 2500 + tiebreak;
    if (vram_mb >= 512ull) return 2000 + tiebreak;
    return 1000 + tiebreak;
}

static_assert(sizeof(FrameChannelHeader) == kFrameChannelHeaderSize,
              "the header is a wire contract with the C# reader; its size must not drift");

// Total mapping size for a canvas. Stride is padded to 64 bytes so each row is cache-aligned.
inline uint64_t FrameChannelBytes(uint32_t width, uint32_t height) {
    const uint64_t stride = ((uint64_t)width * 4 + 63) & ~(uint64_t)63;
    return kFrameChannelHeaderSize + stride * height;
}

inline uint32_t FrameChannelStride(uint32_t width) {
    return (uint32_t)(((uint64_t)width * 4 + 63) & ~(uint64_t)63);
}

} // namespace pyrolinkvr