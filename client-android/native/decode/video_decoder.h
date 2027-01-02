// Codec-agnostic GPU video decoder backend interface for Android and Linux native clients.
// PyroWave implements this via PyroWaveDecoderBackend; future H.264, HEVC, and AV1 hardware
// backends (Android AMediaCodec + AHardwareBuffer/VkImage, Linux Vulkan Video / VA-API)
// drop in behind this same interface without coupling ClientEngine to any specific codec API.
#pragma once

#include "../../../codec/hwcodec/foveation_warp_math.h"
#include "decode/video_codec_id.h"
#include <vulkan/vulkan.h>

#include <cstddef>
#include <cstdint>
#include <memory>
#include <string>

namespace pyrolinkvr {

class Presenter;

struct VideoCodecCaps {
    bool is_inter_frame = false;
    bool supports_partial_prefix = false;
    bool uses_external_surfaces = false;
};

struct VideoDecoderDeviceContext {
    VkInstance instance = VK_NULL_HANDLE;
    VkPhysicalDevice physical = VK_NULL_HANDLE;
    VkDevice device = VK_NULL_HANDLE;
    const VkInstanceCreateInfo* instance_create_info = nullptr;
    const VkDeviceCreateInfo* device_create_info = nullptr;
    VkQueue queue = VK_NULL_HANDLE;
    uint32_t queue_family = 0;
    Presenter* presenter = nullptr;
    bool supports_ahb_ycbcr = false;
    bool supports_dmabuf_ycbcr = false;
    bool supports_foreign_queue = false;
    bool prefer_ahb_to_yuv_copy = false;
};

struct VideoDecoderViewConfig {
    uint32_t width = 0;
    uint32_t height = 0;
    bool chroma444 = false;
    bool focus_cdf97 = false;
    bool use_dual_chroma = false;
    bool use_logquant_compact1 = false;
    float target_fps = 90.0f;
};

struct PartialDecodeParams {
    bool allow_partial = false;
    int num_pristine_bands = 0;
    float minimum_packet_ratio = 1.0f;
};

class IVideoDecoderBackend {
public:
    virtual ~IVideoDecoderBackend() = default;

    virtual VideoCodecId codec_id() const = 0;
    virtual VideoCodecCaps caps() const = 0;

    // Device & per-view lifecycle (all called exclusively on the owning DecodeWorker thread).
    virtual bool InitDevice(const VideoDecoderDeviceContext& ctx, std::string& error) = 0;
    virtual bool CreateViewDecoder(int view_idx, const VideoDecoderViewConfig& cfg, std::string& error) = 0;
    virtual void DestroyViewDecoder(int view_idx) = 0;
    virtual bool HasAnyDecoder() const = 0;
    virtual void Shutdown(Presenter& presenter) = 0;

    // Optional shader/pipeline warmup on neutral planes.
    virtual void Warmup(Presenter& presenter, int view_count) = 0;

    // Optional per-view opaque focus-core skip hint (no-op for hardware inter-frame codecs).
    virtual void SetOpaqueCoreUv(int view_idx, float u0, float v0, float u1, float v1) {
        (void)view_idx; (void)u0; (void)v0; (void)u1; (void)v1;
    }

    // Signals inter-frame loss / decode failure so hardware decoders flush stale references
    // and gate on the next IDR keyframe instead of decoding corrupted P-frames.
    virtual void NotifyInterFrameLoss() {}

    // Returns true when an underlying hardware decoder view hit an async error or
    // mid-stream SOURCE_CHANGE and requires a render-thread-synced recreate via
    // RecoverFailedViews() (never tear down Direct-AHB Vulkan resources inline inside
    // PushViewBitstream while the OpenXR render thread is active).
    virtual bool NeedsViewRecovery() const { return false; }
    virtual bool RecoverFailedViews(std::string& error) {
        (void)error;
        return true;
    }

    // Associates incoming single-stream warp parameters with the next queued bitstream
    // frame and retrieves the exact warp parameters matching the AImage bound to plane_slot.
    virtual void SetPendingWarpParams(int view_idx, const SingleWarpParams& params) {
        (void)view_idx; (void)params;
    }
    virtual bool TryGetSlotWarpParams(int view_idx, int plane_slot, SingleWarpParams& out_params) const {
        (void)view_idx; (void)plane_slot; (void)out_params;
        return false;
    }

    // Pushes one view's bitstream payload and checks decode readiness.
    virtual bool PushViewBitstream(int view_idx, const uint8_t* data, size_t len,
                                   const PartialDecodeParams& partial, int& out_err_code) = 0;

    // Records GPU decode commands for [start_view .. start_view + view_count) into cmd.
    virtual bool RecordDecodeViews(VkCommandBuffer cmd, Presenter& presenter,
                                   int plane_slot, int start_view, int view_count,
                                   bool log_first, int& out_err_code) = 0;
};

// Factory for creating a decoder backend for a negotiated VideoCodecId.
// Returns nullptr if the requested codec backend is not yet implemented on this platform.
std::unique_ptr<IVideoDecoderBackend> CreateVideoDecoderBackend(VideoCodecId codec_id);

} // namespace pyrolinkvr
