// Android NDK AMediaCodec ultra-low-latency hardware decoder backend for H.264, HEVC, and AV1.
// Uses zero-copy AImageReader -> AHardwareBuffer -> Vulkan VkSamplerYcbcrConversion + compute
// with async MediaCodec callbacks, Annex-B CSD-0/1 extraction, and 3-tier Qualcomm tuning,
// falling back automatically to byte-buffer UploadYuv420View if AHB import is unavailable.
#pragma once

#include "decode/mediacodec_tuning.h"
#include "decode/video_decoder.h"

#ifdef __ANDROID__
#include <android/hardware_buffer.h>
#include <media/NdkImage.h>
#include <media/NdkImageReader.h>
#include <media/NdkMediaCodec.h>
#include <media/NdkMediaFormat.h>
#endif

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>

namespace pyrolinkvr {

class MediaCodecDecoderBackend final : public IVideoDecoderBackend {
public:
    explicit MediaCodecDecoderBackend(VideoCodecId codec_id);
    ~MediaCodecDecoderBackend() override;

    VideoCodecId codec_id() const override { return codec_id_; }
    VideoCodecCaps caps() const override {
        return VideoCodecCaps{
            /*is_inter_frame=*/true,
            /*supports_partial_prefix=*/false,
            /*uses_external_surfaces=*/use_ahb_surface_,
        };
    }

    bool InitDevice(const VideoDecoderDeviceContext& ctx, std::string& error) override;
    bool CreateViewDecoder(int view_idx, const VideoDecoderViewConfig& cfg, std::string& error) override;
    void DestroyViewDecoder(int view_idx) override;
    bool HasAnyDecoder() const override;
    void Shutdown(Presenter& presenter) override;
    void Warmup(Presenter& presenter, int view_count) override;
    void NotifyInterFrameLoss() override;
    bool NeedsViewRecovery() const override;
    bool RecoverFailedViews(std::string& error) override;
    void SetPendingWarpParams(int view_idx, const SingleWarpParams& params) override;
    bool TryGetSlotWarpParams(int view_idx, int plane_slot, SingleWarpParams& out_params) const override;

    bool PushViewBitstream(int view_idx, const uint8_t* data, size_t len,
                           const PartialDecodeParams& partial, int& out_err_code) override;
    bool RecordDecodeViews(VkCommandBuffer cmd, Presenter& presenter,
                           int plane_slot, int start_view, int view_count,
                           bool log_first, int& out_err_code) override;

private:
    static constexpr int kMaxViews = 4;
    static constexpr int kMaxPlaneSlots = 4;

#ifdef __ANDROID__
    struct ImportedAhb {
        AHardwareBuffer* ahb = nullptr;
        VkImage image = VK_NULL_HANDLE;
        VkDeviceMemory memory = VK_NULL_HANDLE;
        VkImageView view = VK_NULL_HANDLE;
        uint32_t width = 0;
        uint32_t height = 0;
        uint64_t external_format = 0;
        bool layout_inited = false;
    };

    struct ViewDecoder {
        MediaCodecDecoderBackend* owner = nullptr;
        int view_idx = 0;
        AMediaCodec* codec = nullptr;
        AImageReader* reader = nullptr;
        ANativeWindow* window = nullptr;
        bool surface_mode = false;
        bool async_mode = false;
        bool configured = false;
        bool deferred_csd_config = false;
        bool is_qti = false;
        std::string codec_name;

        // Async input/output buffer index queues (populated by AMediaCodec async callbacks).
        std::mutex async_mu;
        std::condition_variable async_cv;
        std::deque<int32_t> avail_inputs;
        struct AsyncOut {
            int32_t index = -1;
            bool render = false;
        };
        std::mutex output_mu;
        std::condition_variable output_cv;
        std::deque<AsyncOut> avail_outputs;
        std::thread output_thread;
        std::atomic<bool> output_thread_stop{false};
        std::atomic<bool> suppress_surface_render{false};
        std::atomic<bool> tearing_down{false};
        std::atomic<bool> has_new_image{false};
        std::atomic<bool> codec_error{false};
        uint64_t frames_decoded = 0;
        int last_presented_slot = -1;

        // Sync byte-buffer fallback state.
        ssize_t pending_out_idx = -1;
        AMediaCodecBufferInfo pending_out_info{};

        // Vulkan zero-copy AHB conversion pipeline & import cache (owned by DecodeWorker thread).
        uint64_t ycbcr_ext_format = 0;
        VkSamplerYcbcrRange ycbcr_range = VK_SAMPLER_YCBCR_RANGE_ITU_FULL;
        std::atomic<int32_t> reported_color_range{0}; // 0=unknown, 1=full, 2=limited
        VkSamplerYcbcrConversion ycbcr_conv = VK_NULL_HANDLE;
        VkSampler ycbcr_sampler = VK_NULL_HANDLE;
        VkDescriptorSetLayout ds_layout = VK_NULL_HANDLE;
        VkPipelineLayout pipe_layout = VK_NULL_HANDLE;
        VkPipeline pipeline = VK_NULL_HANDLE;
        VkDescriptorPool ds_pool = VK_NULL_HANDLE;
        VkDescriptorSet ds_sets[kMaxPlaneSlots]{};
        std::mutex cache_mu;
        std::unordered_map<uint64_t, ImportedAhb> ahb_cache;
        std::deque<uint64_t> retired_cache_keys;
        std::shared_ptr<AImage> pinned_images[kMaxPlaneSlots]{};

        uint32_t width = 0;
        uint32_t height = 0;
        float target_fps = 90.0f;
        int32_t stride = 0;
        int32_t slice_height = 0;
        int32_t color_format = 0;
        int64_t pts_us = 0;
        std::mutex pts_mu;
        MediaCodecPtsTimingRing pts_timing;
        MediaCodecPtsMetaRing<SingleWarpParams> pts_warp_ring;
        SingleWarpParams pending_warp_params{};
        bool has_pending_warp_params = false;
        SingleWarpParams slot_warp_params[kMaxPlaneSlots]{};
        bool slot_has_warp_params[kMaxPlaneSlots]{};
        bool awaiting_idr = true;
        int awaiting_idr_drops = 0;
        int64_t last_bound_ts_ns = 0;
        uint64_t stale_discarded = 0;
        uint64_t stale_fallback_used = 0;
        uint64_t reused_slot_fallbacks = 0;
        uint64_t out_of_order_ts = 0;
        uint64_t pts_warp_misses = 0;
        VideoDecoderViewConfig last_cfg{};
        MediaCodecErrorRecoveryTracker recovery_tracker;
    };

    bool ConfigureAndStartCodec(ViewDecoder& vd, const uint8_t* csd_source, size_t csd_len, std::string& error);
    void OutputThreadLoop(ViewDecoder& vd);
    void StopOutputThread(ViewDecoder& vd);
    bool EnsureAhbPipeline(ViewDecoder& vd, const VkAndroidHardwareBufferFormatPropertiesANDROID& fmt_props);
    ImportedAhb* GetOrImportAhb(ViewDecoder& vd, AHardwareBuffer* ahb,
                                const VkAndroidHardwareBufferPropertiesANDROID& props,
                                const VkAndroidHardwareBufferFormatPropertiesANDROID& fmt_props);
    void DrainRetiredAhbCache(ViewDecoder& vd);
    void DestroyAhbResources(ViewDecoder& vd);
    void DrainAImageReader(ViewDecoder& vd);
    bool RecordAhbComputeDecode(VkCommandBuffer cmd, Presenter& presenter,
                                int plane_slot, ViewDecoder& vd, bool log_first, int& out_err_code);

    static void OnAsyncInputAvailable(AMediaCodec* codec, void* userdata, int32_t index);
    static void OnAsyncOutputAvailable(AMediaCodec* codec, void* userdata, int32_t index, AMediaCodecBufferInfo* info);
    static void OnAsyncFormatChanged(AMediaCodec* codec, void* userdata, AMediaFormat* format);
    static void OnAsyncError(AMediaCodec* codec, void* userdata, media_status_t err, int32_t action_code, const char* detail);
    static void OnImageAvailable(void* context, AImageReader* reader);
    static void OnBufferRemoved(void* context, AImageReader* reader, AHardwareBuffer* buffer);
#else
    struct ViewDecoder {
        uint32_t width = 0;
        uint32_t height = 0;
    };
#endif

    VideoCodecId codec_id_;
    VkPhysicalDevice physical_ = VK_NULL_HANDLE;
    VkDevice device_ = VK_NULL_HANDLE;
    Presenter* presenter_ = nullptr;
    bool use_ahb_surface_ = false;
    uint32_t queue_family_ = 0;
    bool supports_foreign_queue_ = false;
    bool prefer_ahb_to_yuv_copy_ = false;
#ifdef __ANDROID__
    PFN_vkGetAndroidHardwareBufferPropertiesANDROID fn_get_ahb_props_ = nullptr;
    PFN_vkCreateSamplerYcbcrConversion fn_create_ycbcr_ = nullptr;
    PFN_vkDestroySamplerYcbcrConversion fn_destroy_ycbcr_ = nullptr;
    VkShaderModule ahb_comp_module_ = VK_NULL_HANDLE;
#endif
    ViewDecoder views_[kMaxViews]{};
};

} // namespace pyrolinkvr
