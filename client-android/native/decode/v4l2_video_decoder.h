// Linux V4L2 M2M stateful HEVC hardware decoder backend (Qualcomm iris_driver)
// with zero-copy DMA-BUF -> Vulkan YCbCr import for Steam Frame Hybrid mode.
#pragma once

#include "decode/mediacodec_tuning.h"
#include "decode/video_decoder.h"

#if defined(__linux__) && !defined(__ANDROID__)
#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <vector>
#endif

namespace pyrolinkvr {

class V4l2HevcDecoderBackend final : public IVideoDecoderBackend {
public:
    V4l2HevcDecoderBackend();
    ~V4l2HevcDecoderBackend() override;

    // Lightweight static probe: returns true when a V4L2 M2M HEVC hardware decoder
    // (such as Steam Frame's Qualcomm iris_driver) is accessible on /dev/video*.
    static bool IsHardwareAvailable();

    VideoCodecId codec_id() const override { return VideoCodecId::Hevc; }
    VideoCodecCaps caps() const override {
        return VideoCodecCaps{
            /*is_inter_frame=*/true,
            /*supports_partial_prefix=*/false,
            /*uses_external_surfaces=*/true,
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

    bool PushViewBitstream(int view_idx, const uint8_t* data, size_t len,
                           const PartialDecodeParams& partial, int& out_err_code) override;
    bool RecordDecodeViews(VkCommandBuffer cmd, Presenter& presenter,
                           int plane_slot, int start_view, int view_count,
                           bool log_first, int& out_err_code) override;

private:
#if defined(__linux__) && !defined(__ANDROID__)
    static constexpr int kMaxPlaneSlots = 4;
    static constexpr uint32_t kOutputBufferCount = 8;
    static constexpr uint32_t kCaptureBufferCount = 10;

    struct OutputBuffer {
        void* mapped = nullptr;
        size_t length = 0;
    };

    struct CaptureBuffer {
        size_t plane_length = 0;
        VkDeviceMemory memory = VK_NULL_HANDLE;
        VkImage image = VK_NULL_HANDLE;
        VkImageView view = VK_NULL_HANDLE;
        int pin_count = 0;
        bool queued_to_v4l2 = false;
    };

    struct QueuedInput {
        uint32_t buf_index = 0;
        size_t bytes_used = 0;
        int64_t pts_us = 0;
    };

    bool OpenFreshDevice(std::string& error);
    bool SetupOutputQueue(uint32_t width, uint32_t height, std::string& error);
    bool SetupCaptureQueue();
    void TeardownCaptureQueue();
    void TeardownOutputQueue();
    void CloseDevice();
    bool CreateYcbcrSampler();
    void DestroyYcbcrSampler();
    bool ImportCaptureBuffer(uint32_t index, size_t plane_length);
    bool TransitionCaptureBuffersToForeign();
    bool QueueCaptureBufferLocked(uint32_t index);
    void RecycleCaptureBuffers();
    void ReclaimOutputBuffers();
    void HandleEvents();
    void DrainCapture();
    void SubmitQueuedInputs();
    void WorkerLoop();
    void WakeWorker();
    void ReleasePinnedSlot(int slot_idx);

    VkPhysicalDevice physical_ = VK_NULL_HANDLE;
    VkDevice device_ = VK_NULL_HANDLE;
    VkQueue queue_ = VK_NULL_HANDLE;
    uint32_t queue_family_ = 0;
    Presenter* presenter_ = nullptr;
    bool supports_dmabuf_ycbcr_ = false;
    bool supports_foreign_queue_ = false;
    PFN_vkGetMemoryFdPropertiesKHR fn_get_mem_fd_props_ = nullptr;

    int v4l2_fd_ = -1;
    int wake_fd_ = -1;
    std::string device_path_;
    bool output_streaming_ = false;
    bool capture_streaming_ = false;
    bool capture_reconfigure_pending_ = false;

    uint32_t requested_w_ = 0;
    uint32_t requested_h_ = 0;
    float target_fps_ = 90.0f;
    uint32_t capture_w_ = 0;
    uint32_t capture_h_ = 0;
    uint32_t active_w_ = 0;
    uint32_t active_h_ = 0;
    uint32_t capture_stride_ = 0;
    uint32_t capture_pixfmt_ = 0;
    VkFormat capture_vk_fmt_ = VK_FORMAT_UNDEFINED;
    uint64_t format_key_ = 0;

    VkSamplerYcbcrConversion ycbcr_conversion_ = VK_NULL_HANDLE;
    VkSampler ycbcr_sampler_ = VK_NULL_HANDLE;

    std::vector<OutputBuffer> output_buffers_;
    std::vector<CaptureBuffer> capture_buffers_;

    std::mutex input_mu_;
    std::condition_variable input_cv_;
    std::vector<uint32_t> free_output_indices_;
    std::deque<QueuedInput> pending_inputs_;
    uint32_t queued_output_count_ = 0;

    std::mutex capture_mu_;
    std::condition_variable capture_cv_;
    int ready_capture_index_ = -1;
    int64_t ready_capture_pts_us_ = 0;
    std::deque<uint32_t> recycle_capture_queue_;
    int pinned_capture_[kMaxPlaneSlots]{-1, -1, -1, -1};
    int last_presented_slot_ = -1;

    std::mutex pts_mu_;
    MediaCodecPtsTimingRing pts_timing_;
    int64_t next_pts_us_ = 0;
    int64_t expected_pts_us_ = 0;
    bool awaiting_idr_ = true;
    int awaiting_idr_drops_ = 0;
    uint64_t frames_decoded_ = 0;
    bool logged_first_bind_ = false;

    std::atomic<bool> stop_worker_{false};
    std::atomic<bool> device_error_{false};
    std::thread worker_;
    VideoDecoderViewConfig last_cfg_{};
    MediaCodecErrorRecoveryTracker recovery_tracker_;
#endif
};

} // namespace pyrolinkvr
