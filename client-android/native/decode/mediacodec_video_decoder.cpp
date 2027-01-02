// Android NDK AMediaCodec ultra-low-latency hardware decoder backend (H.264 / HEVC / AV1).
#include "decode/mediacodec_video_decoder.h"
#include "decode/mediacodec_tuning.h"

#include "clock.h"
#include "log.h"
#include "presenter.h"

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <vector>

#ifdef __ANDROID__
#include <cerrno>
#include <dlfcn.h>
#include <poll.h>
#include <unistd.h>
#endif

namespace pyrolinkvr {

namespace {

#ifdef __ANDROID__
#include "shaders/spv_data.inc"

using PFN_AHardwareBuffer_getId = int (*)(const AHardwareBuffer*, uint64_t*);

uint64_t GetAhbCacheKey(AHardwareBuffer* ahb) {
    static auto fn = reinterpret_cast<PFN_AHardwareBuffer_getId>(
        dlsym(RTLD_DEFAULT, "AHardwareBuffer_getId"));
    if (fn && ahb) {
        uint64_t id = 0;
        if (fn(ahb, &id) == 0 && id != 0) return id;
    }
    return reinterpret_cast<uintptr_t>(ahb);
}

uint32_t FindFirstMemoryTypeBit(uint32_t mask) {
    for (uint32_t i = 0; i < 32u; ++i) {
        if ((mask & (1u << i)) != 0u) return i;
    }
    return UINT32_MAX;
}

void WaitAndCloseSyncFence(int& fence_fd, int timeout_ms) {
    if (fence_fd < 0) return;
    struct pollfd pfd{};
    pfd.fd = fence_fd;
    pfd.events = POLLIN;
    int rc = 0;
    do {
        rc = poll(&pfd, 1, timeout_ms);
    } while (rc < 0 && errno == EINTR);
    close(fence_fd);
    fence_fd = -1;
}

void DeleteAImageWithFence(AImage*& img, int& fence_fd) {
    if (img) {
        if (fence_fd >= 0) {
            // Transfer fence ownership to AImageReader so BufferQueue waits for Venus
            // writes before recycling this buffer back to MediaCodec.
            AImage_deleteAsync(img, fence_fd);
            fence_fd = -1;
        } else {
            AImage_delete(img);
        }
        img = nullptr;
    } else if (fence_fd >= 0) {
        close(fence_fd);
        fence_fd = -1;
    }
}
#endif

const char* MimeForCodec(VideoCodecId id) {
    switch (id) {
        case VideoCodecId::H264: return "video/avc";
        case VideoCodecId::Hevc: return "video/hevc";
        case VideoCodecId::Av1:  return "video/av01";
        default:                 return nullptr;
    }
}

#ifdef __ANDROID__
const char* QtiLowLatencyDecoderName(VideoCodecId id) {
    switch (id) {
        case VideoCodecId::H264: return "c2.qti.avc.decoder.low_latency";
        case VideoCodecId::Hevc: return "c2.qti.hevc.decoder.low_latency";
        case VideoCodecId::Av1:  return "c2.qti.av1.decoder.low_latency";
        default:                 return nullptr;
    }
}

constexpr int32_t kColorFormatYuv420Planar     = 19;
constexpr int32_t kColorFormatYuv420SemiPlanar = 21;
constexpr int32_t kColorFormatYuv420Flexible   = 0x7F420888;
#endif

} // namespace

MediaCodecDecoderBackend::MediaCodecDecoderBackend(VideoCodecId codec_id)
    : codec_id_(codec_id) {}

MediaCodecDecoderBackend::~MediaCodecDecoderBackend() {
    for (int v = 0; v < kMaxViews; ++v) {
        DestroyViewDecoder(v);
    }
#ifdef __ANDROID__
    if (ahb_comp_module_ != VK_NULL_HANDLE && device_ != VK_NULL_HANDLE) {
        vkDestroyShaderModule(device_, ahb_comp_module_, nullptr);
        ahb_comp_module_ = VK_NULL_HANDLE;
    }
#endif
}

bool MediaCodecDecoderBackend::InitDevice(const VideoDecoderDeviceContext& ctx, std::string& error) {
    const char* mime = MimeForCodec(codec_id_);
    if (!mime) {
        error = "unsupported codec id for MediaCodec";
        return false;
    }
#ifndef __ANDROID__
    (void)ctx;
    error = "AMediaCodec backend is only available on Android";
    return false;
#else
    physical_ = ctx.physical;
    device_ = ctx.device;
    presenter_ = ctx.presenter;
    queue_family_ = ctx.queue_family;
    supports_foreign_queue_ = ctx.supports_foreign_queue;
    prefer_ahb_to_yuv_copy_ = ctx.prefer_ahb_to_yuv_copy;
    use_ahb_surface_ = false;

    if (device_ != VK_NULL_HANDLE && ctx.supports_ahb_ycbcr &&
        Presenter::DeviceSupportsDualChroma(physical_)) {
        fn_get_ahb_props_ = reinterpret_cast<PFN_vkGetAndroidHardwareBufferPropertiesANDROID>(
            vkGetDeviceProcAddr(device_, "vkGetAndroidHardwareBufferPropertiesANDROID"));
        fn_create_ycbcr_ = reinterpret_cast<PFN_vkCreateSamplerYcbcrConversion>(
            vkGetDeviceProcAddr(device_, "vkCreateSamplerYcbcrConversion"));
        if (!fn_create_ycbcr_) {
            fn_create_ycbcr_ = reinterpret_cast<PFN_vkCreateSamplerYcbcrConversion>(
                vkGetDeviceProcAddr(device_, "vkCreateSamplerYcbcrConversionKHR"));
        }
        fn_destroy_ycbcr_ = reinterpret_cast<PFN_vkDestroySamplerYcbcrConversion>(
            vkGetDeviceProcAddr(device_, "vkDestroySamplerYcbcrConversion"));
        if (!fn_destroy_ycbcr_) {
            fn_destroy_ycbcr_ = reinterpret_cast<PFN_vkDestroySamplerYcbcrConversion>(
                vkGetDeviceProcAddr(device_, "vkDestroySamplerYcbcrConversionKHR"));
        }

        if (fn_get_ahb_props_ && fn_create_ycbcr_ && fn_destroy_ycbcr_) {
            VkShaderModuleCreateInfo smci{};
            smci.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
            smci.codeSize = kAhbToYuvCompSpvSize;
            smci.pCode = kAhbToYuvCompSpv;
            if (vkCreateShaderModule(device_, &smci, nullptr, &ahb_comp_module_) == VK_SUCCESS) {
                use_ahb_surface_ = true;
            }
        }
    }

    CLOG("mediacodec: initialized backend for %s (path=%s)",
         mime, use_ahb_surface_ ? "zero-copy AHB+Ycbcr" : "byte-buffer fallback");
    return true;
#endif
}

#ifdef __ANDROID__
void MediaCodecDecoderBackend::OnAsyncInputAvailable(AMediaCodec*, void* userdata, int32_t index) {
    auto* vd = static_cast<ViewDecoder*>(userdata);
    if (!vd || index < 0 || vd->tearing_down.load(std::memory_order_acquire)) return;
    {
        std::lock_guard<std::mutex> lk(vd->async_mu);
        vd->avail_inputs.push_back(index);
    }
    vd->async_cv.notify_all();
}

void MediaCodecDecoderBackend::OnAsyncOutputAvailable(AMediaCodec* codec, void* userdata,
                                                      int32_t index, AMediaCodecBufferInfo* info) {
    auto* vd = static_cast<ViewDecoder*>(userdata);
    if (!vd || !codec || index < 0 || vd->tearing_down.load(std::memory_order_acquire)) return;
    // Never call AMediaCodec_releaseOutputBuffer re-entrantly inside onAsyncOutputAvailable:
    // libmediandk holds its internal codec lock during this callback, so re-entering deadlocks.
    // Queue the output index for output_thread to release immediately outside the callback.
    const bool is_eos = info && ((info->flags & AMEDIACODEC_BUFFER_FLAG_END_OF_STREAM) != 0);
    const bool render = vd->surface_mode && !is_eos;
    // Passively measure true hardware MediaCodec decode time (input queue -> output ready)
    // without blocking DecodeWorker or stalling the pipelined AImageReader path.
    if (info && !is_eos && info->presentationTimeUs > 0 && vd->owner && vd->owner->presenter_) {
        const int64_t done_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
            std::chrono::steady_clock::now().time_since_epoch()).count();
        double hw_dec_ms = 0.0;
        bool found = false;
        {
            std::lock_guard<std::mutex> plk(vd->pts_mu);
            found = vd->pts_timing.LookupDecodeMs(info->presentationTimeUs, done_ns, hw_dec_ms);
        }
        if (found) {
            vd->owner->presenter_->ReportExternalDecodeMs(hw_dec_ms);
        }
    }
    {
        std::lock_guard<std::mutex> lk(vd->output_mu);
        vd->avail_outputs.push_back({index, render});
    }
    vd->output_cv.notify_one();
}

void MediaCodecDecoderBackend::OnAsyncFormatChanged(AMediaCodec*, void* userdata, AMediaFormat* format) {
    auto* vd = static_cast<ViewDecoder*>(userdata);
    if (!vd || !format || vd->tearing_down.load(std::memory_order_acquire)) return;
    int32_t s = 0, sh = 0, cf = 0, cr = 0;
    if (AMediaFormat_getInt32(format, AMEDIAFORMAT_KEY_STRIDE, &s) && s > 0) vd->stride = s;
    if (AMediaFormat_getInt32(format, "slice-height", &sh) && sh > 0) vd->slice_height = sh;
    if (AMediaFormat_getInt32(format, AMEDIAFORMAT_KEY_COLOR_FORMAT, &cf)) vd->color_format = cf;
    if (AMediaFormat_getInt32(format, "color-range", &cr) && (cr == 1 || cr == 2)) {
        vd->reported_color_range.store(cr, std::memory_order_release);
    }
    const char* fmt_str = AMediaFormat_toString(format);
    CLOG("mediacodec: view %d async format stride=%d slice_h=%d fmt=0x%x range=%d (%s)",
         vd->view_idx, vd->stride, vd->slice_height, vd->color_format,
         vd->reported_color_range.load(std::memory_order_relaxed), fmt_str ? fmt_str : "");
}

void MediaCodecDecoderBackend::OnAsyncError(AMediaCodec*, void* userdata, media_status_t err,
                                            int32_t action_code, const char* detail) {
    auto* vd = static_cast<ViewDecoder*>(userdata);
    if (!vd || vd->tearing_down.load(std::memory_order_acquire)) return;
    {
        std::lock_guard<std::mutex> lk(vd->async_mu);
        vd->codec_error.store(true, std::memory_order_release);
    }
    {
        std::lock_guard<std::mutex> olk(vd->output_mu);
    }
    vd->async_cv.notify_all();
    vd->output_cv.notify_all();
    CLOG("mediacodec: view %d async error=%d action=%d (%s)",
         vd->view_idx, static_cast<int>(err), action_code, detail ? detail : "");
}

void MediaCodecDecoderBackend::OnImageAvailable(void* context, AImageReader*) {
    auto* vd = static_cast<ViewDecoder*>(context);
    if (!vd || vd->tearing_down.load(std::memory_order_acquire)) return;
    {
        std::lock_guard<std::mutex> lk(vd->async_mu);
        vd->has_new_image.store(true, std::memory_order_release);
    }
    vd->async_cv.notify_all();
}

void MediaCodecDecoderBackend::OnBufferRemoved(void* context, AImageReader*, AHardwareBuffer* buffer) {
    auto* vd = static_cast<ViewDecoder*>(context);
    if (!vd || !buffer || vd->tearing_down.load(std::memory_order_acquire)) return;
    const uint64_t key = GetAhbCacheKey(buffer);
    std::lock_guard<std::mutex> lk(vd->cache_mu);
    vd->retired_cache_keys.push_back(key);
}

void MediaCodecDecoderBackend::OutputThreadLoop(ViewDecoder& vd) {
    while (!vd.output_thread_stop.load(std::memory_order_acquire)) {
        std::vector<ViewDecoder::AsyncOut> batch;
        {
            std::unique_lock<std::mutex> lk(vd.output_mu);
            vd.output_cv.wait(lk, [&]() {
                return vd.output_thread_stop.load(std::memory_order_acquire) ||
                       !vd.avail_outputs.empty() ||
                       vd.codec_error.load(std::memory_order_acquire);
            });
            if (vd.output_thread_stop.load(std::memory_order_acquire) ||
                vd.codec_error.load(std::memory_order_acquire)) {
                break;
            }
            while (!vd.avail_outputs.empty()) {
                batch.push_back(vd.avail_outputs.front());
                vd.avail_outputs.pop_front();
            }
        }
        // Release older queued outputs without rendering so AImageReader always receives
        // the freshest decoded frame without stalling the hardware pipeline.
        for (size_t i = 0; i < batch.size(); ++i) {
            if (vd.output_thread_stop.load(std::memory_order_acquire)) break;
            const bool is_last = (i + 1 == batch.size());
            const bool do_render = is_last && batch[i].render &&
                                   !vd.suppress_surface_render.load(std::memory_order_acquire);
            AMediaCodec_releaseOutputBuffer(
                vd.codec, static_cast<size_t>(batch[i].index), do_render);
        }
    }
}

void MediaCodecDecoderBackend::StopOutputThread(ViewDecoder& vd) {
    {
        std::lock_guard<std::mutex> lk(vd.output_mu);
        vd.output_thread_stop.store(true, std::memory_order_release);
    }
    vd.output_cv.notify_all();
    if (vd.output_thread.joinable()) {
        vd.output_thread.join();
    }
    vd.output_thread_stop.store(false, std::memory_order_release);
}

bool MediaCodecDecoderBackend::ConfigureAndStartCodec(ViewDecoder& vd,
                                                      const uint8_t* csd_source,
                                                      size_t csd_len,
                                                      std::string& error) {
    StopOutputThread(vd);
    const char* mime = MimeForCodec(codec_id_);
    if (!mime) {
        error = "invalid codec mime";
        return false;
    }

    std::vector<uint8_t> csd0, csd1;
    if (csd_source && csd_len > 0) {
        ExtractAnnexBCsd(codec_id_, csd_source, csd_len, csd0, csd1);
    }

    // Hybrid View 0 is also the sole active hardware MediaCodec instance on the headset;
    // enable turbo operating rate (1000 -> 480) so Qualcomm Venus stays at peak clock.
    const bool single_view = (vd.view_idx == 0) && presenter_ &&
                             (presenter_->single_warped_stereo() || presenter_->hybrid_periph_stereo());
    const auto op_rate_candidates = BuildMediaCodecOperatingRateCandidates(vd.target_fps, single_view);
    const int32_t bitrate_hint_bps = ComputeMediaCodecBitrateHintBps(single_view);
    const int32_t frame_rate = std::clamp(static_cast<int32_t>(vd.target_fps + 0.5f), 30, 240);
    const auto ladder = BuildMediaCodecTuningLadder(vd.is_qti);

    media_status_t st = AMEDIA_ERROR_UNKNOWN;
    const char* chosen_tier = "baseline";
    int32_t chosen_op_rate = op_rate_candidates.back();
    for (const auto& tier : ladder) {
        const size_t op_attempts = tier.set_operating_rate ? op_rate_candidates.size() : 1u;
        for (size_t oi = 0; oi < op_attempts; ++oi) {
            const int32_t attempt_op_rate = tier.set_operating_rate ? op_rate_candidates[oi] : 0;
            // Recreate fresh AMediaCodec handle per configure attempt so a failed vendor key
            // or turbo operating-rate never leaves the codec instance in an error state.
            if (vd.codec) {
                AMediaCodec_delete(vd.codec);
                vd.codec = nullptr;
            }
            const char* qti_ll_name = QtiLowLatencyDecoderName(codec_id_);
            if (qti_ll_name) {
                vd.codec = AMediaCodec_createCodecByName(qti_ll_name);
            }
            if (!vd.codec) {
                vd.codec = AMediaCodec_createDecoderByType(mime);
            }
            if (!vd.codec) {
                error = std::string("AMediaCodec_createDecoderByType(") + mime + ") failed";
                return false;
            }
            char* cname = nullptr;
            if (AMediaCodec_getName(vd.codec, &cname) == AMEDIA_OK && cname) {
                vd.codec_name = cname;
                vd.is_qti = (vd.codec_name.find("qti") != std::string::npos ||
                             vd.codec_name.find("qcom") != std::string::npos);
                AMediaCodec_releaseName(vd.codec, cname);
            }

            if (vd.surface_mode) {
                AMediaCodecOnAsyncNotifyCallback cb{};
                cb.onAsyncInputAvailable = &OnAsyncInputAvailable;
                cb.onAsyncOutputAvailable = &OnAsyncOutputAvailable;
                cb.onAsyncFormatChanged = &OnAsyncFormatChanged;
                cb.onAsyncError = &OnAsyncError;
                vd.async_mode = (AMediaCodec_setAsyncNotifyCallback(vd.codec, cb, &vd) == AMEDIA_OK);
            } else {
                vd.async_mode = false;
            }

            AMediaFormat* fmt = AMediaFormat_new();
            AMediaFormat_setString(fmt, AMEDIAFORMAT_KEY_MIME, mime);
            const int32_t aligned_w = static_cast<int32_t>((vd.width + 15u) & ~15u);
            const int32_t aligned_h = static_cast<int32_t>((vd.height + 15u) & ~15u);
            AMediaFormat_setInt32(fmt, AMEDIAFORMAT_KEY_WIDTH, static_cast<int32_t>(vd.width));
            AMediaFormat_setInt32(fmt, AMEDIAFORMAT_KEY_HEIGHT, static_cast<int32_t>(vd.height));
            AMediaFormat_setInt32(fmt, AMEDIAFORMAT_KEY_MAX_WIDTH, aligned_w);
            AMediaFormat_setInt32(fmt, AMEDIAFORMAT_KEY_MAX_HEIGHT, aligned_h);
            AMediaFormat_setInt32(fmt, AMEDIAFORMAT_KEY_MAX_INPUT_SIZE,
                                  static_cast<int32_t>(std::min<uint64_t>(uint64_t(vd.width) * vd.height * 2ULL, 8ULL << 20)));
            // Hint full-range BT.709 (Android COLOR_RANGE_FULL=1, COLOR_STANDARD_BT709=1)
            // matching NVENC/AMF/MFT VUI so MediaCodec does not default to narrow-range.
            AMediaFormat_setInt32(fmt, "color-range", 1);
            AMediaFormat_setInt32(fmt, "color-standard", 1);
            if (!vd.surface_mode) {
                AMediaFormat_setInt32(fmt, AMEDIAFORMAT_KEY_COLOR_FORMAT,
                                      tier.set_low_latency ? kColorFormatYuv420Flexible : kColorFormatYuv420SemiPlanar);
            }
            if (tier.set_low_latency) {
                AMediaFormat_setInt32(fmt, "low-latency", 1);
                AMediaFormat_setInt32(fmt, "priority", 0);
            }
            if (tier.set_operating_rate) {
                AMediaFormat_setInt32(fmt, "frame-rate", frame_rate);
                AMediaFormat_setInt32(fmt, "operating-rate", attempt_op_rate);
                AMediaFormat_setInt32(fmt, AMEDIAFORMAT_KEY_BIT_RATE, bitrate_hint_bps);
            }
            if (tier.set_qti_low_latency && vd.is_qti) {
                AMediaFormat_setInt32(fmt, "vendor.qti-ext-dec-low-latency.enable", 1);
            }
            if (tier.set_qti_picture_order && vd.is_qti) {
                AMediaFormat_setInt32(fmt, "vendor.qti-ext-dec-picture-order.enable", 1);
            }
            if (!csd0.empty()) {
                AMediaFormat_setBuffer(fmt, "csd-0", csd0.data(), csd0.size());
            }
            if (!csd1.empty()) {
                AMediaFormat_setBuffer(fmt, "csd-1", csd1.data(), csd1.size());
            }

            st = AMediaCodec_configure(vd.codec, fmt, vd.surface_mode ? vd.window : nullptr, nullptr, 0);
            AMediaFormat_delete(fmt);
            if (st == AMEDIA_OK) {
                chosen_tier = tier.label;
                chosen_op_rate = attempt_op_rate;
                break;
            }
        }
        if (st == AMEDIA_OK) break;
    }

    if (st != AMEDIA_OK || !vd.codec) {
        if (vd.codec) {
            AMediaCodec_delete(vd.codec);
            vd.codec = nullptr;
        }
        error = "AMediaCodec_configure failed (" + std::to_string(static_cast<int>(st)) + ")";
        CLOG("mediacodec: view %d %s", vd.view_idx, error.c_str());
        return false;
    }

    {
        std::lock_guard<std::mutex> lk(vd.async_mu);
        vd.avail_inputs.clear();
        vd.has_new_image.store(false, std::memory_order_release);
        vd.codec_error.store(false, std::memory_order_release);
    }
    {
        std::lock_guard<std::mutex> olk(vd.output_mu);
        vd.avail_outputs.clear();
        vd.output_thread_stop.store(false, std::memory_order_release);
        vd.suppress_surface_render.store(false, std::memory_order_release);
        vd.tearing_down.store(false, std::memory_order_release);
    }
    {
        std::lock_guard<std::mutex> plk(vd.pts_mu);
        vd.pts_timing.Reset();
        vd.pts_warp_ring.Reset();
    }
    for (int s = 0; s < kMaxPlaneSlots; ++s) {
        vd.slot_has_warp_params[s] = false;
    }
    st = AMediaCodec_start(vd.codec);
    if (st != AMEDIA_OK) {
        AMediaCodec_delete(vd.codec);
        vd.codec = nullptr;
        error = "AMediaCodec_start failed (" + std::to_string(static_cast<int>(st)) + ")";
        CLOG("mediacodec: view %d %s", vd.view_idx, error.c_str());
        return false;
    }

    if (vd.surface_mode && vd.async_mode) {
        vd.output_thread = std::thread([this, &vd]() { OutputThreadLoop(vd); });
    }

    vd.configured = true;
    vd.frames_decoded = 0;
    vd.last_presented_slot = -1;
    vd.last_bound_ts_ns = 0;
    vd.stale_discarded = 0;
    vd.stale_fallback_used = 0;
    vd.reused_slot_fallbacks = 0;
    vd.out_of_order_ts = 0;
    vd.pts_warp_misses = 0;
    CLOG("mediacodec: started view %d (%s %ux%u op_rate=%d tier=%s path=%s csd=%zu/%zu)",
         vd.view_idx, vd.codec_name.empty() ? mime : vd.codec_name.c_str(),
         vd.width, vd.height, chosen_op_rate, chosen_tier,
         vd.surface_mode ? (vd.async_mode ? "AHB-async" : "AHB-sync") : "bytebuf",
         csd0.size(), csd1.size());
    return true;
}

bool MediaCodecDecoderBackend::EnsureAhbPipeline(
    ViewDecoder& vd,
    const VkAndroidHardwareBufferFormatPropertiesANDROID& fmt_props) {
    // PyrolinkVR's PC D3D11YuvShaderConverter and VideoProcessor always output full-range
    // BT.709 (0..255 / 0..1023). Always sample with ITU_FULL (matching v4l2_video_decoder.cpp)
    // because AMD/Intel MFT encoders frequently omit VUI video_full_range_flag=1, causing
    // MediaCodec to report COLOR_RANGE_LIMITED (2); switching to ITU_NARROW would crush
    // Layer 0 darks (sRGB 1..16) to 0.0 while Layer 1 PyroWave stays full-range, making the
    // eye-tracked Focus rectangle visibly glow in dark scenes on micro-OLED headsets.
    const int32_t rep_range = vd.reported_color_range.load(std::memory_order_acquire);
    const VkSamplerYcbcrRange desired_range = VK_SAMPLER_YCBCR_RANGE_ITU_FULL;
    if (vd.pipeline != VK_NULL_HANDLE && vd.ycbcr_ext_format == fmt_props.externalFormat &&
        vd.ycbcr_range == desired_range) {
        return true;
    }
    if (device_ == VK_NULL_HANDLE || ahb_comp_module_ == VK_NULL_HANDLE || !fn_create_ycbcr_) {
        return false;
    }
    if (presenter_) {
        presenter_->WaitForDecodePending();
    }
    DestroyAhbResources(vd);

    VkExternalFormatANDROID ext_fmt{};
    ext_fmt.sType = VK_STRUCTURE_TYPE_EXTERNAL_FORMAT_ANDROID;
    ext_fmt.externalFormat = fmt_props.externalFormat;

    VkSamplerYcbcrConversionCreateInfo ycci{};
    ycci.sType = VK_STRUCTURE_TYPE_SAMPLER_YCBCR_CONVERSION_CREATE_INFO;
    ycci.pNext = &ext_fmt;
    ycci.format = VK_FORMAT_UNDEFINED;
    ycci.ycbcrModel = VK_SAMPLER_YCBCR_MODEL_CONVERSION_YCBCR_709;
    ycci.ycbcrRange = desired_range;
    ycci.components = fmt_props.samplerYcbcrConversionComponents;
    ycci.xChromaOffset = fmt_props.suggestedXChromaOffset;
    ycci.yChromaOffset = fmt_props.suggestedYChromaOffset;
    const bool linear_ok =
        (fmt_props.formatFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_YCBCR_CONVERSION_LINEAR_FILTER_BIT) != 0u;
    ycci.chromaFilter = linear_ok ? VK_FILTER_LINEAR : VK_FILTER_NEAREST;
    ycci.forceExplicitReconstruction = VK_FALSE;
    if (fn_create_ycbcr_(device_, &ycci, nullptr, &vd.ycbcr_conv) != VK_SUCCESS) {
        DestroyAhbResources(vd);
        return false;
    }

    VkSamplerYcbcrConversionInfo yci{};
    yci.sType = VK_STRUCTURE_TYPE_SAMPLER_YCBCR_CONVERSION_INFO;
    yci.conversion = vd.ycbcr_conv;

    VkSamplerCreateInfo sci{};
    sci.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO;
    sci.pNext = &yci;
    sci.magFilter = linear_ok ? VK_FILTER_LINEAR : VK_FILTER_NEAREST;
    sci.minFilter = linear_ok ? VK_FILTER_LINEAR : VK_FILTER_NEAREST;
    sci.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
    sci.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.minLod = 0.0f;
    sci.maxLod = 0.0f;
    if (vkCreateSampler(device_, &sci, nullptr, &vd.ycbcr_sampler) != VK_SUCCESS) {
        DestroyAhbResources(vd);
        return false;
    }

    VkDescriptorSetLayoutBinding bindings[3]{};
    bindings[0].binding = 0;
    bindings[0].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    bindings[0].descriptorCount = 1;
    bindings[0].stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;
    bindings[0].pImmutableSamplers = &vd.ycbcr_sampler;

    bindings[1].binding = 1;
    bindings[1].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
    bindings[1].descriptorCount = 1;
    bindings[1].stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;

    bindings[2].binding = 2;
    bindings[2].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
    bindings[2].descriptorCount = 1;
    bindings[2].stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;

    VkDescriptorSetLayoutCreateInfo dlci{};
    dlci.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO;
    dlci.bindingCount = 3;
    dlci.pBindings = bindings;
    if (vkCreateDescriptorSetLayout(device_, &dlci, nullptr, &vd.ds_layout) != VK_SUCCESS) {
        DestroyAhbResources(vd);
        return false;
    }

    VkPushConstantRange pcr{};
    pcr.stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;
    pcr.offset = 0;
    pcr.size = sizeof(float) * 8; // uv_scale(2), inv_dst(2), dst_size(2), clamp_max(2)

    VkPipelineLayoutCreateInfo plci{};
    plci.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO;
    plci.setLayoutCount = 1;
    plci.pSetLayouts = &vd.ds_layout;
    plci.pushConstantRangeCount = 1;
    plci.pPushConstantRanges = &pcr;
    if (vkCreatePipelineLayout(device_, &plci, nullptr, &vd.pipe_layout) != VK_SUCCESS) {
        DestroyAhbResources(vd);
        return false;
    }

    VkComputePipelineCreateInfo cpci{};
    cpci.sType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO;
    cpci.stage.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    cpci.stage.stage = VK_SHADER_STAGE_COMPUTE_BIT;
    cpci.stage.module = ahb_comp_module_;
    cpci.stage.pName = "main";
    cpci.layout = vd.pipe_layout;
    if (vkCreateComputePipelines(device_, VK_NULL_HANDLE, 1, &cpci, nullptr, &vd.pipeline) != VK_SUCCESS) {
        DestroyAhbResources(vd);
        return false;
    }

    VkDescriptorPoolSize sizes[2]{
        {VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, kMaxPlaneSlots},
        {VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, kMaxPlaneSlots * 2},
    };
    VkDescriptorPoolCreateInfo dpci{};
    dpci.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO;
    dpci.maxSets = kMaxPlaneSlots;
    dpci.poolSizeCount = 2;
    dpci.pPoolSizes = sizes;
    if (vkCreateDescriptorPool(device_, &dpci, nullptr, &vd.ds_pool) != VK_SUCCESS) {
        DestroyAhbResources(vd);
        return false;
    }

    VkDescriptorSetLayout layouts[kMaxPlaneSlots];
    for (int s = 0; s < kMaxPlaneSlots; ++s) layouts[s] = vd.ds_layout;
    VkDescriptorSetAllocateInfo dsai{};
    dsai.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO;
    dsai.descriptorPool = vd.ds_pool;
    dsai.descriptorSetCount = kMaxPlaneSlots;
    dsai.pSetLayouts = layouts;
    if (vkAllocateDescriptorSets(device_, &dsai, vd.ds_sets) != VK_SUCCESS) {
        DestroyAhbResources(vd);
        return false;
    }

    vd.ycbcr_ext_format = fmt_props.externalFormat;
    vd.ycbcr_range = desired_range;
    CLOG("mediacodec: view %d zero-copy AHB Ycbcr pipeline ready (extFmt=0x%llx linear=%d model=%d range=%d repRange=%d)",
         vd.view_idx, static_cast<unsigned long long>(fmt_props.externalFormat),
         linear_ok ? 1 : 0, static_cast<int>(ycci.ycbcrModel), static_cast<int>(ycci.ycbcrRange), rep_range);
    return true;
}

void MediaCodecDecoderBackend::DrainRetiredAhbCache(ViewDecoder& vd) {
    std::vector<uint64_t> to_erase;
    {
        std::lock_guard<std::mutex> lk(vd.cache_mu);
        while (!vd.retired_cache_keys.empty()) {
            to_erase.push_back(vd.retired_cache_keys.front());
            vd.retired_cache_keys.pop_front();
        }
    }
    if (to_erase.empty()) return;
    if (presenter_) presenter_->WaitForDecodePending();
    for (uint64_t key : to_erase) {
        auto it = vd.ahb_cache.find(key);
        if (it == vd.ahb_cache.end()) continue;
        ImportedAhb& entry = it->second;
        if (entry.view != VK_NULL_HANDLE) vkDestroyImageView(device_, entry.view, nullptr);
        if (entry.image != VK_NULL_HANDLE) vkDestroyImage(device_, entry.image, nullptr);
        if (entry.memory != VK_NULL_HANDLE) vkFreeMemory(device_, entry.memory, nullptr);
        if (entry.ahb) AHardwareBuffer_release(entry.ahb);
        vd.ahb_cache.erase(it);
    }
}

MediaCodecDecoderBackend::ImportedAhb* MediaCodecDecoderBackend::GetOrImportAhb(
    ViewDecoder& vd,
    AHardwareBuffer* ahb,
    const VkAndroidHardwareBufferPropertiesANDROID& props,
    const VkAndroidHardwareBufferFormatPropertiesANDROID& fmt_props) {
    DrainRetiredAhbCache(vd);
    const uint64_t key = GetAhbCacheKey(ahb);
    auto it = vd.ahb_cache.find(key);
    if (it != vd.ahb_cache.end() && it->second.external_format == fmt_props.externalFormat) {
        return &it->second;
    }
    if (it != vd.ahb_cache.end()) {
        if (presenter_) presenter_->WaitForDecodePending();
        ImportedAhb& old = it->second;
        if (old.view != VK_NULL_HANDLE) vkDestroyImageView(device_, old.view, nullptr);
        if (old.image != VK_NULL_HANDLE) vkDestroyImage(device_, old.image, nullptr);
        if (old.memory != VK_NULL_HANDLE) vkFreeMemory(device_, old.memory, nullptr);
        if (old.ahb) AHardwareBuffer_release(old.ahb);
        vd.ahb_cache.erase(it);
    }

    AHardwareBuffer_Desc desc{};
    AHardwareBuffer_describe(ahb, &desc);
    const uint32_t mem_type = FindFirstMemoryTypeBit(props.memoryTypeBits);
    if (mem_type == UINT32_MAX || desc.width == 0 || desc.height == 0) return nullptr;

    VkExternalFormatANDROID ext_fmt{};
    ext_fmt.sType = VK_STRUCTURE_TYPE_EXTERNAL_FORMAT_ANDROID;
    ext_fmt.externalFormat = fmt_props.externalFormat;

    VkExternalMemoryImageCreateInfo emici{};
    emici.sType = VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO;
    emici.pNext = &ext_fmt;
    emici.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_ANDROID_HARDWARE_BUFFER_BIT_ANDROID;

    VkImageCreateInfo ici{};
    ici.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO;
    ici.pNext = &emici;
    ici.imageType = VK_IMAGE_TYPE_2D;
    ici.format = VK_FORMAT_UNDEFINED;
    ici.extent = {desc.width, desc.height, 1};
    ici.mipLevels = 1;
    ici.arrayLayers = 1;
    ici.samples = VK_SAMPLE_COUNT_1_BIT;
    ici.tiling = VK_IMAGE_TILING_OPTIMAL;
    ici.usage = VK_IMAGE_USAGE_SAMPLED_BIT;
    ici.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;

    ImportedAhb entry{};
    entry.width = desc.width;
    entry.height = desc.height;
    entry.external_format = fmt_props.externalFormat;

    if (vkCreateImage(device_, &ici, nullptr, &entry.image) != VK_SUCCESS) {
        return nullptr;
    }

    VkImportAndroidHardwareBufferInfoANDROID imp{};
    imp.sType = VK_STRUCTURE_TYPE_IMPORT_ANDROID_HARDWARE_BUFFER_INFO_ANDROID;
    imp.buffer = ahb;

    VkMemoryDedicatedAllocateInfo ded{};
    ded.sType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO;
    ded.pNext = &imp;
    ded.image = entry.image;

    VkMemoryAllocateInfo mai{};
    mai.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO;
    mai.pNext = &ded;
    mai.allocationSize = props.allocationSize;
    mai.memoryTypeIndex = mem_type;

    if (vkAllocateMemory(device_, &mai, nullptr, &entry.memory) != VK_SUCCESS ||
        vkBindImageMemory(device_, entry.image, entry.memory, 0) != VK_SUCCESS) {
        if (entry.memory != VK_NULL_HANDLE) vkFreeMemory(device_, entry.memory, nullptr);
        vkDestroyImage(device_, entry.image, nullptr);
        return nullptr;
    }

    VkSamplerYcbcrConversionInfo yci{};
    yci.sType = VK_STRUCTURE_TYPE_SAMPLER_YCBCR_CONVERSION_INFO;
    yci.conversion = vd.ycbcr_conv;

    VkImageViewCreateInfo vci{};
    vci.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
    vci.pNext = &yci;
    vci.image = entry.image;
    vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vci.format = VK_FORMAT_UNDEFINED;
    vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};

    if (vkCreateImageView(device_, &vci, nullptr, &entry.view) != VK_SUCCESS) {
        vkFreeMemory(device_, entry.memory, nullptr);
        vkDestroyImage(device_, entry.image, nullptr);
        return nullptr;
    }

    AHardwareBuffer_acquire(ahb);
    entry.ahb = ahb;
    auto inserted = vd.ahb_cache.emplace(key, entry);
    return &inserted.first->second;
}

void MediaCodecDecoderBackend::DestroyAhbResources(ViewDecoder& vd) {
    if (presenter_) {
        // Detach any direct AHB->Eye descriptor/pipeline references BEFORE destroying
        // vd.ycbcr_sampler, vd.ycbcr_conv, and imported VkImageViews.
        presenter_->ClearDirectAhbBindings();
    }
    if (device_ == VK_NULL_HANDLE) return;
    for (int s = 0; s < kMaxPlaneSlots; ++s) {
        vd.pinned_images[s].reset();
    }
    vd.last_presented_slot = -1;
    for (auto& kv : vd.ahb_cache) {
        ImportedAhb& entry = kv.second;
        if (entry.view != VK_NULL_HANDLE) vkDestroyImageView(device_, entry.view, nullptr);
        if (entry.image != VK_NULL_HANDLE) vkDestroyImage(device_, entry.image, nullptr);
        if (entry.memory != VK_NULL_HANDLE) vkFreeMemory(device_, entry.memory, nullptr);
        if (entry.ahb) AHardwareBuffer_release(entry.ahb);
    }
    vd.ahb_cache.clear();
    {
        std::lock_guard<std::mutex> lk(vd.cache_mu);
        vd.retired_cache_keys.clear();
    }
    if (vd.ds_pool != VK_NULL_HANDLE) { vkDestroyDescriptorPool(device_, vd.ds_pool, nullptr); vd.ds_pool = VK_NULL_HANDLE; }
    for (int s = 0; s < kMaxPlaneSlots; ++s) vd.ds_sets[s] = VK_NULL_HANDLE;
    if (vd.pipeline != VK_NULL_HANDLE) { vkDestroyPipeline(device_, vd.pipeline, nullptr); vd.pipeline = VK_NULL_HANDLE; }
    if (vd.pipe_layout != VK_NULL_HANDLE) { vkDestroyPipelineLayout(device_, vd.pipe_layout, nullptr); vd.pipe_layout = VK_NULL_HANDLE; }
    if (vd.ds_layout != VK_NULL_HANDLE) { vkDestroyDescriptorSetLayout(device_, vd.ds_layout, nullptr); vd.ds_layout = VK_NULL_HANDLE; }
    if (vd.ycbcr_sampler != VK_NULL_HANDLE) { vkDestroySampler(device_, vd.ycbcr_sampler, nullptr); vd.ycbcr_sampler = VK_NULL_HANDLE; }
    if (vd.ycbcr_conv != VK_NULL_HANDLE && fn_destroy_ycbcr_) {
        fn_destroy_ycbcr_(device_, vd.ycbcr_conv, nullptr);
        vd.ycbcr_conv = VK_NULL_HANDLE;
    }
    vd.ycbcr_ext_format = 0;
    vd.ycbcr_range = VK_SAMPLER_YCBCR_RANGE_ITU_FULL;
}

void MediaCodecDecoderBackend::DrainAImageReader(ViewDecoder& vd) {
    if (!vd.reader) return;
    AImage* img = nullptr;
    while (AImageReader_acquireNextImage(vd.reader, &img) == AMEDIA_OK && img) {
        AImage_delete(img);
        img = nullptr;
    }
    vd.has_new_image.store(false, std::memory_order_release);
}
#endif

bool MediaCodecDecoderBackend::CreateViewDecoder(int view_idx, const VideoDecoderViewConfig& cfg,
                                                 std::string& error) {
#ifndef __ANDROID__
    (void)view_idx; (void)cfg;
    error = "AMediaCodec backend is only available on Android";
    return false;
#else
    if (view_idx < 0 || view_idx >= kMaxViews) {
        error = "invalid MediaCodec view index";
        return false;
    }
    DestroyViewDecoder(view_idx);

    const char* mime = MimeForCodec(codec_id_);
    if (!mime) {
        error = "invalid codec mime";
        return false;
    }

    ViewDecoder& vd = views_[view_idx];
    vd.owner = this;
    vd.view_idx = view_idx;
    vd.last_cfg = cfg;
    vd.width = cfg.width;
    vd.height = cfg.height;
    vd.target_fps = (cfg.target_fps >= 30.0f && cfg.target_fps <= 240.0f) ? cfg.target_fps : 90.0f;
    vd.stride = static_cast<int32_t>(cfg.width);
    vd.slice_height = static_cast<int32_t>(cfg.height);
    vd.color_format = kColorFormatYuv420SemiPlanar;
    vd.pts_us = 0;
    {
        std::lock_guard<std::mutex> plk(vd.pts_mu);
        vd.pts_timing.Reset();
        vd.pts_warp_ring.Reset();
    }
    vd.has_pending_warp_params = false;
    for (int s = 0; s < kMaxPlaneSlots; ++s) {
        vd.slot_has_warp_params[s] = false;
    }
    vd.awaiting_idr = true;
    vd.awaiting_idr_drops = 0;
    vd.configured = false;
    vd.surface_mode = false;
    vd.is_qti = true; // probed accurately inside ConfigureAndStartCodec
    vd.frames_decoded = 0;
    vd.last_presented_slot = -1;
    vd.tearing_down.store(false, std::memory_order_release);
    vd.suppress_surface_render.store(false, std::memory_order_release);

    if (use_ahb_surface_) {
        const media_status_t r_st = AImageReader_newWithUsage(
            static_cast<int32_t>(cfg.width),
            static_cast<int32_t>(cfg.height),
            AIMAGE_FORMAT_PRIVATE,
            AHARDWAREBUFFER_USAGE_GPU_SAMPLED_IMAGE,
            /*maxImages=*/12,
            &vd.reader);
        if (r_st == AMEDIA_OK && vd.reader) {
            AImageReader_ImageListener il{&vd, &OnImageAvailable};
            AImageReader_setImageListener(vd.reader, &il);
            AImageReader_BufferRemovedListener bl{&vd, &OnBufferRemoved};
            AImageReader_setBufferRemovedListener(vd.reader, &bl);
            if (AImageReader_getWindow(vd.reader, &vd.window) == AMEDIA_OK && vd.window) {
                vd.surface_mode = true;
            } else {
                AImageReader_delete(vd.reader);
                vd.reader = nullptr;
                vd.window = nullptr;
            }
        }
    }

    // Defer AMediaCodec_configure until the first keyframe arrives so H.264/HEVC get
    // upfront csd-0/csd-1 and single-stream warped mode never opens 4 unused HW instances.
    vd.deferred_csd_config = true;
    if (!vd.deferred_csd_config) {
        if (!ConfigureAndStartCodec(vd, nullptr, 0, error)) {
            DestroyViewDecoder(view_idx);
            return false;
        }
    } else {
        CLOG("mediacodec: armed view %d (%s %ux%u, deferred CSD-0/1 on first IDR, path=%s)",
             view_idx, mime, cfg.width, cfg.height, vd.surface_mode ? "zero-copy AHB" : "bytebuf");
    }
    return true;
#endif
}

void MediaCodecDecoderBackend::DestroyViewDecoder(int view_idx) {
#ifdef __ANDROID__
    if (view_idx < 0 || view_idx >= kMaxViews) return;
    ViewDecoder& vd = views_[view_idx];
    const bool had_active = (vd.codec != nullptr || vd.reader != nullptr || vd.output_thread.joinable());
    // 1. Silence async callbacks and stop new surface renders immediately.
    vd.tearing_down.store(true, std::memory_order_release);
    vd.suppress_surface_render.store(true, std::memory_order_release);
    {
        std::lock_guard<std::mutex> olk(vd.output_mu);
        vd.output_thread_stop.store(true, std::memory_order_release);
    }
    vd.output_cv.notify_all();

    // 2. Drain GPU decode fences FIRST so pinned AImages can be released safely.
    if (presenter_) {
        presenter_->WaitForDecodePending();
    }

    // 3. Release all pinned AImages and drain AImageReader BEFORE joining output_thread!
    //    If output_thread is blocked inside AMediaCodec_releaseOutputBuffer(..., render=true)
    //    waiting for a free BufferQueue slot, freeing pinned/queued images breaks the ABBA
    //    deadlock immediately so output_thread.join() always returns.
    if (vd.reader) {
        AImageReader_setImageListener(vd.reader, nullptr);
        AImageReader_setBufferRemovedListener(vd.reader, nullptr);
    }
    for (int s = 0; s < kMaxPlaneSlots; ++s) {
        vd.pinned_images[s].reset();
    }
    if (vd.reader) {
        DrainAImageReader(vd);
    }

    // 4. Now join output_thread before touching AMediaCodec_stop / AMediaCodec_delete.
    StopOutputThread(vd);
    if (vd.reader) {
        DrainAImageReader(vd);
    }

    if (vd.codec) {
        if (!vd.async_mode && vd.pending_out_idx >= 0) {
            AMediaCodec_releaseOutputBuffer(vd.codec, static_cast<size_t>(vd.pending_out_idx), false);
            vd.pending_out_idx = -1;
        }
        AMediaCodec_stop(vd.codec);
        AMediaCodec_delete(vd.codec);
        vd.codec = nullptr;
    }
    DestroyAhbResources(vd);
    if (vd.reader) {
        DrainAImageReader(vd);
        AImageReader_delete(vd.reader);
        vd.reader = nullptr;
        vd.window = nullptr;
    }
    if (had_active) {
        CLOG("mediacodec: destroyed view %d cleanly", view_idx);
    }
    {
        std::lock_guard<std::mutex> lk(vd.async_mu);
        vd.avail_inputs.clear();
        vd.has_new_image.store(false, std::memory_order_release);
        vd.codec_error.store(false, std::memory_order_release);
    }
    {
        std::lock_guard<std::mutex> olk(vd.output_mu);
        vd.avail_outputs.clear();
    }
    vd.configured = false;
    vd.surface_mode = false;
    vd.async_mode = false;
    vd.deferred_csd_config = false;
    vd.frames_decoded = 0;
    vd.last_presented_slot = -1;
#else
    (void)view_idx;
#endif
}

bool MediaCodecDecoderBackend::HasAnyDecoder() const {
#ifdef __ANDROID__
    for (int v = 0; v < kMaxViews; ++v) {
        if (views_[v].codec != nullptr || views_[v].deferred_csd_config) return true;
    }
#endif
    return false;
}

void MediaCodecDecoderBackend::Shutdown(Presenter& presenter) {
    if (!HasAnyDecoder()) return;
    presenter.DrainDecodeFencesForShutdown();
    for (int v = 0; v < kMaxViews; ++v) {
        DestroyViewDecoder(v);
    }
}

void MediaCodecDecoderBackend::Warmup(Presenter& presenter, int view_count) {
    (void)presenter;
    (void)view_count;
}

void MediaCodecDecoderBackend::NotifyInterFrameLoss() {
#ifdef __ANDROID__
    for (int v = 0; v < kMaxViews; ++v) {
        ViewDecoder& vd = views_[v];
        if (!vd.codec || !vd.configured) continue;
        if (vd.awaiting_idr) continue;
        if (vd.async_mode) {
            // Avoid AMediaCodec_flush + AMediaCodec_start in async surface mode: on Qualcomm C2
            // (c2.qti.*.decoder.low_latency) flushing while OnAsyncOutputAvailable is in flight
            // deadlocks libmediandk. Setting awaiting_idr drops P-frames cleanly until the next IDR.
            vd.awaiting_idr = true;
            vd.awaiting_idr_drops = 0;
            continue;
        }
        if (vd.pending_out_idx >= 0) {
            AMediaCodec_releaseOutputBuffer(vd.codec, static_cast<size_t>(vd.pending_out_idx), false);
            vd.pending_out_idx = -1;
        }
        AMediaCodec_flush(vd.codec);
        {
            std::lock_guard<std::mutex> lk(vd.async_mu);
            vd.avail_inputs.clear();
            vd.has_new_image.store(false, std::memory_order_release);
        }
        if (vd.surface_mode) {
            DrainAImageReader(vd);
        }
        vd.awaiting_idr = true;
        vd.awaiting_idr_drops = 0;
    }
#endif
}

void MediaCodecDecoderBackend::SetPendingWarpParams(int view_idx, const SingleWarpParams& params) {
#ifndef __ANDROID__
    (void)view_idx; (void)params;
#else
    if (view_idx < 0 || view_idx >= kMaxViews) return;
    ViewDecoder& vd = views_[view_idx];
    std::lock_guard<std::mutex> plk(vd.pts_mu);
    vd.pending_warp_params = params;
    vd.has_pending_warp_params = true;
#endif
}

bool MediaCodecDecoderBackend::TryGetSlotWarpParams(int view_idx, int plane_slot, SingleWarpParams& out_params) const {
#ifndef __ANDROID__
    (void)view_idx; (void)plane_slot; (void)out_params;
    return false;
#else
    if (view_idx < 0 || view_idx >= kMaxViews || plane_slot < 0) return false;
    const ViewDecoder& vd = views_[view_idx];
    const int s = plane_slot % kMaxPlaneSlots;
    if (!vd.slot_has_warp_params[s]) return false;
    out_params = vd.slot_warp_params[s];
    return true;
#endif
}

bool MediaCodecDecoderBackend::NeedsViewRecovery() const {
#ifdef __ANDROID__
    const double now_ms = SteadyNowMs();
    for (int v = 0; v < kMaxViews; ++v) {
        const ViewDecoder& vd = views_[v];
        if (!vd.configured && !vd.deferred_csd_config) continue;
        if (vd.last_cfg.width == 0 || vd.last_cfg.height == 0) continue;
        if ((vd.codec_error.load(std::memory_order_acquire) || (vd.configured && !vd.codec)) &&
            vd.recovery_tracker.CanBeginRecovery(now_ms)) {
            return true;
        }
    }
#endif
    return false;
}

bool MediaCodecDecoderBackend::RecoverFailedViews(std::string& error) {
#ifdef __ANDROID__
    const double now_ms = SteadyNowMs();
    bool all_ok = true;
    for (int v = 0; v < kMaxViews; ++v) {
        ViewDecoder& vd = views_[v];
        if (!vd.configured && !vd.deferred_csd_config) continue;
        if (!(vd.codec_error.load(std::memory_order_acquire) || (vd.configured && !vd.codec))) continue;
        if (vd.last_cfg.width == 0 || vd.last_cfg.height == 0 ||
            !vd.recovery_tracker.TryBeginRecovery(now_ms)) {
            if (error.empty()) error = "mediacodec recovery throttled or unconfigured";
            all_ok = false;
            continue;
        }
        const VideoDecoderViewConfig saved_cfg = vd.last_cfg;
        const MediaCodecErrorRecoveryTracker saved_tracker = vd.recovery_tracker;
        CLOG("mediacodec: view %d async codec error — synced decoder reset for clean IDR recovery (%d/%d in 60s)",
             v, saved_tracker.recoveries_in_window,
             MediaCodecErrorRecoveryTracker::kMaxRecoveriesPerWindow);
        std::string rec_err;
        const bool ok = CreateViewDecoder(v, saved_cfg, rec_err);
        vd.recovery_tracker = saved_tracker;
        if (!ok) {
            CLOG("mediacodec: view %d synced recovery re-arm failed: %s", v, rec_err.c_str());
            if (error.empty()) error = rec_err;
            all_ok = false;
        }
    }
    return all_ok;
#else
    (void)error;
    return true;
#endif
}

bool MediaCodecDecoderBackend::PushViewBitstream(int view_idx, const uint8_t* data, size_t len,
                                                 const PartialDecodeParams& partial, int& out_err_code) {
    (void)partial;
    out_err_code = 0;
#ifndef __ANDROID__
    (void)view_idx; (void)data; (void)len;
    out_err_code = -1;
    return false;
#else
    if (view_idx < 0 || view_idx >= kMaxViews || !data || len == 0) {
        out_err_code = -1;
        return false;
    }
    ViewDecoder& vd = views_[view_idx];
    if (!vd.configured && !vd.deferred_csd_config) {
        out_err_code = -1;
        return false;
    }

    if (vd.codec_error.load(std::memory_order_acquire) || (vd.configured && !vd.codec)) {
        // Never tear down Vulkan Direct-AHB pipelines/samplers/VkImageViews inline while
        // the OpenXR render thread is active; DecodeWorker will pause the render thread
        // via RequestResizeAndWait() and call RecoverFailedViews().
        out_err_code = -12;
        return false;
    }

    if (vd.awaiting_idr || !vd.configured) {
        if (!IsBitstreamKeyframe(codec_id_, data, len)) {
            ++vd.awaiting_idr_drops;
            if (vd.configured && (vd.awaiting_idr_drops == 15 || (vd.awaiting_idr_drops % 60) == 0)) {
                CLOG("mediacodec: view %d still awaiting IDR (%d P-frames dropped)",
                     vd.view_idx, vd.awaiting_idr_drops);
            }
            out_err_code = -10; // never feed P-frames into an un-reset DPB; wait for clean IDR
            return false;
        }
        if (!vd.configured) {
            std::string cfg_err;
            if (!ConfigureAndStartCodec(vd, data, len, cfg_err)) {
                out_err_code = -11;
                return false;
            }
        }
        vd.awaiting_idr = false;
        vd.awaiting_idr_drops = 0;
    }

    if (!vd.codec || vd.codec_error.load(std::memory_order_acquire)) {
        out_err_code = -12;
        return false;
    }

    ssize_t in_idx = -1;
    if (vd.async_mode) {
        const int input_wait_ms = ComputeMediaCodecInputWaitMs(vd.target_fps);
        std::unique_lock<std::mutex> lk(vd.async_mu);
        if (vd.avail_inputs.empty()) {
            vd.async_cv.wait_for(lk, std::chrono::milliseconds(input_wait_ms), [&]() {
                return !vd.avail_inputs.empty() || vd.codec_error.load(std::memory_order_acquire);
            });
        }
        if (vd.avail_inputs.empty()) {
            out_err_code = -13;
            return false;
        }
        in_idx = vd.avail_inputs.front();
        vd.avail_inputs.pop_front();
    } else {
        if (vd.pending_out_idx >= 0) {
            AMediaCodec_releaseOutputBuffer(vd.codec, static_cast<size_t>(vd.pending_out_idx), false);
            vd.pending_out_idx = -1;
        }
        in_idx = AMediaCodec_dequeueInputBuffer(vd.codec, 6000 /* 6 ms */);
        if (in_idx < 0) {
            AMediaCodecBufferInfo drain_info{};
            const ssize_t drain_idx = AMediaCodec_dequeueOutputBuffer(vd.codec, &drain_info, 0);
            if (drain_idx >= 0) {
                AMediaCodec_releaseOutputBuffer(vd.codec, static_cast<size_t>(drain_idx), false);
            }
            in_idx = AMediaCodec_dequeueInputBuffer(vd.codec, 6000);
            if (in_idx < 0) {
                out_err_code = static_cast<int>(in_idx);
                return false;
            }
        }
    }

    size_t in_cap = 0;
    uint8_t* in_buf = AMediaCodec_getInputBuffer(vd.codec, static_cast<size_t>(in_idx), &in_cap);
    if (!in_buf || in_cap < len) {
        AMediaCodec_queueInputBuffer(vd.codec, static_cast<size_t>(in_idx), 0, 0, vd.pts_us, 0);
        out_err_code = -2;
        return false;
    }

    std::memcpy(in_buf, data, len);
    vd.pts_us += 11111;
    const int64_t push_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
    const media_status_t qst = AMediaCodec_queueInputBuffer(
        vd.codec, static_cast<size_t>(in_idx), 0, len, vd.pts_us, 0);
    if (qst != AMEDIA_OK) {
        out_err_code = static_cast<int>(qst);
        return false;
    }
    {
        std::lock_guard<std::mutex> plk(vd.pts_mu);
        vd.pts_timing.RecordPush(vd.pts_us, push_ns);
        if (vd.has_pending_warp_params) {
            vd.pts_warp_ring.Record(vd.pts_us, vd.pending_warp_params);
        }
    }
    return true;
#endif
}

#ifdef __ANDROID__
bool MediaCodecDecoderBackend::RecordAhbComputeDecode(VkCommandBuffer cmd,
                                                      Presenter& presenter,
                                                      int plane_slot,
                                                      ViewDecoder& vd,
                                                      bool log_first,
                                                      int& out_err_code) {
    if (!vd.reader || !fn_get_ahb_props_) {
        out_err_code = -20;
        return false;
    }
    if (vd.codec_error.load(std::memory_order_acquire)) {
        out_err_code = -12;
        return false;
    }

    // PTS-synchronized AImageReader acquisition: wait up to ~1 frame period for the
    // decoded AImage matching vd.pts_us so Qualcomm Codec2 firmware (e.g. Play For Dream MR)
    // stays at 1-frame in-flight depth instead of building a 4-frame (~50 ms) backlog that
    // presents stale frames with new poses and exhausts MediaCodec input buffers (-13).
    AImage* img = nullptr;
    int img_fence_fd = -1;
    AImage* stale_img = nullptr;
    int stale_fence_fd = -1;
    auto try_acquire_current = [&]() -> bool {
        AImage* cand = nullptr;
        int cand_fence = -1;
        if (AImageReader_acquireLatestImageAsync(vd.reader, &cand, &cand_fence) != AMEDIA_OK || !cand) {
            if (cand_fence >= 0) close(cand_fence);
            return false;
        }
        int64_t img_ts_ns = 0;
        const bool has_ts = (AImage_getTimestamp(cand, &img_ts_ns) == AMEDIA_OK);
        if (!has_ts || IsAhbTimestampCurrent(img_ts_ns, vd.pts_us)) {
            img = cand;
            img_fence_fd = cand_fence;
            DeleteAImageWithFence(stale_img, stale_fence_fd);
            return true;
        }
        if (stale_img) {
            ++vd.stale_discarded;
        }
        DeleteAImageWithFence(stale_img, stale_fence_fd);
        stale_img = cand;
        stale_fence_fd = cand_fence;
        ++vd.stale_discarded;
        if (vd.stale_discarded <= 5u || (vd.stale_discarded % 50u) == 0u) {
            CLOG("mediacodec: view %d stale AHB ts=%lldus < expected=%lldus (stale_cnt=%llu)",
                 vd.view_idx, static_cast<long long>(img_ts_ns / 1000LL),
                 static_cast<long long>(vd.pts_us), static_cast<unsigned long long>(vd.stale_discarded));
        }
        return false;
    };

    if (try_acquire_current()) {
        vd.has_new_image.store(false, std::memory_order_release);
    } else {
        const int wait_ms = ComputeMediaCodecFrameWaitMs(vd.target_fps, vd.frames_decoded == 0);
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(wait_ms);

        if (!vd.async_mode && vd.codec) {
            AMediaCodecBufferInfo info{};
            while (!img && std::chrono::steady_clock::now() < deadline) {
                const ssize_t out_idx = AMediaCodec_dequeueOutputBuffer(vd.codec, &info, 1000);
                if (out_idx >= 0) {
                    const bool is_eos = (info.flags & AMEDIACODEC_BUFFER_FLAG_END_OF_STREAM) != 0;
                    if (!is_eos && info.presentationTimeUs > 0) {
                        const int64_t done_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
                            std::chrono::steady_clock::now().time_since_epoch()).count();
                        double hw_dec_ms = 0.0;
                        bool found = false;
                        {
                            std::lock_guard<std::mutex> plk(vd.pts_mu);
                            found = vd.pts_timing.LookupDecodeMs(info.presentationTimeUs, done_ns, hw_dec_ms);
                        }
                        if (found) presenter.ReportExternalDecodeMs(hw_dec_ms);
                    }
                    AMediaCodec_releaseOutputBuffer(vd.codec, static_cast<size_t>(out_idx), !is_eos);
                    if (try_acquire_current()) break;
                } else if (out_idx == AMEDIACODEC_INFO_TRY_AGAIN_LATER ||
                           out_idx == AMEDIACODEC_INFO_OUTPUT_FORMAT_CHANGED ||
                           out_idx == AMEDIACODEC_INFO_OUTPUT_BUFFERS_CHANGED) {
                    if (try_acquire_current()) break;
                } else {
                    break;
                }
            }
        } else {
            std::unique_lock<std::mutex> lk(vd.async_mu);
            while (!img) {
                if (vd.codec_error.load(std::memory_order_acquire)) break;
                if (!vd.has_new_image.exchange(false, std::memory_order_acq_rel)) {
                    if (vd.async_cv.wait_until(lk, deadline, [&]() {
                            return vd.has_new_image.load(std::memory_order_acquire) ||
                                   vd.codec_error.load(std::memory_order_acquire);
                        })) {
                        if (vd.codec_error.load(std::memory_order_acquire)) break;
                        vd.has_new_image.store(false, std::memory_order_release);
                    } else {
                        break;
                    }
                }
                lk.unlock();
                const bool got_current = try_acquire_current();
                lk.lock();
                if (got_current) break;
            }
        }
    }
    if (!img && stale_img) {
        img = stale_img;
        img_fence_fd = stale_fence_fd;
        stale_img = nullptr;
        stale_fence_fd = -1;
        ++vd.stale_fallback_used;
        if (vd.stale_fallback_used <= 10u || (vd.stale_fallback_used % 25u) == 0u) {
            int64_t fb_ts_ns = 0;
            AImage_getTimestamp(img, &fb_ts_ns);
            CLOG("mediacodec: view %d STALE fallback ts=%lldus expected=%lldus (count=%llu)",
                 vd.view_idx, static_cast<long long>(fb_ts_ns / 1000LL),
                 static_cast<long long>(vd.pts_us), static_cast<unsigned long long>(vd.stale_fallback_used));
        }
    } else {
        DeleteAImageWithFence(stale_img, stale_fence_fd);
    }
    if (img_fence_fd >= 0) {
        // Ensure MediaCodec/Venus hardware writes to the AHB have fully retired before Vulkan reads it.
        WaitAndCloseSyncFence(img_fence_fd, 16);
    }

    const int slot_idx = plane_slot % kMaxPlaneSlots;
    const bool owns_new_img = (img != nullptr);
    int reused_from_slot = -1;
    if (!img) {
        // Still decoding in the hardware pipeline after the brief steady-state wait:
        // reuse the most recent pinned AImage so DecodeWorker never blocks >11 ms or
        // triggers spurious on_decode_failed -> NotifyInterFrameLoss() IDR resets.
        if (vd.last_presented_slot >= 0 && vd.last_presented_slot < kMaxPlaneSlots &&
            vd.pinned_images[vd.last_presented_slot]) {
            reused_from_slot = vd.last_presented_slot;
            img = vd.pinned_images[reused_from_slot].get();
        } else {
            for (int s = 0; s < kMaxPlaneSlots; ++s) {
                if (vd.pinned_images[s]) {
                    reused_from_slot = s;
                    img = vd.pinned_images[s].get();
                    break;
                }
            }
        }
        if (!img) {
            out_err_code = -21;
            return false;
        }
        ++vd.reused_slot_fallbacks;
        if (vd.reused_slot_fallbacks <= 10u || (vd.reused_slot_fallbacks % 25u) == 0u) {
            CLOG("mediacodec: view %d REUSED pinned slot=%d->%d expected=%lldus (count=%llu)",
                 vd.view_idx, reused_from_slot, slot_idx,
                 static_cast<long long>(vd.pts_us), static_cast<unsigned long long>(vd.reused_slot_fallbacks));
        }
    }

    AHardwareBuffer* ahb = nullptr;
    if (AImage_getHardwareBuffer(img, &ahb) != AMEDIA_OK || !ahb) {
        if (owns_new_img) AImage_delete(img);
        out_err_code = -22;
        return false;
    }

    VkAndroidHardwareBufferFormatPropertiesANDROID fmt_props{};
    fmt_props.sType = VK_STRUCTURE_TYPE_ANDROID_HARDWARE_BUFFER_FORMAT_PROPERTIES_ANDROID;
    VkAndroidHardwareBufferPropertiesANDROID ahb_props{};
    ahb_props.sType = VK_STRUCTURE_TYPE_ANDROID_HARDWARE_BUFFER_PROPERTIES_ANDROID;
    ahb_props.pNext = &fmt_props;
    if (fn_get_ahb_props_(device_, ahb, &ahb_props) != VK_SUCCESS || fmt_props.externalFormat == 0) {
        if (owns_new_img) AImage_delete(img);
        out_err_code = -23;
        return false;
    }

    if (!EnsureAhbPipeline(vd, fmt_props)) {
        if (owns_new_img) AImage_delete(img);
        out_err_code = -24;
        return false;
    }

    ImportedAhb* imported = GetOrImportAhb(vd, ahb, ahb_props, fmt_props);
    if (!imported || imported->view == VK_NULL_HANDLE) {
        if (owns_new_img) AImage_delete(img);
        out_err_code = -25;
        return false;
    }

    const Presenter::ViewStorageTargets dst = presenter.GetViewStorageTargets(plane_slot, vd.view_idx);
    if (!dst.dual_chroma || dst.y_view == VK_NULL_HANDLE || dst.u_view == VK_NULL_HANDLE ||
        dst.width < 2 || dst.height < 2) {
        if (owns_new_img) AImage_delete(img);
        out_err_code = -26;
        return false;
    }

    // Wait for BOTH any in-flight eye draw AND any prior in-flight decode command buffer
    // targeting slot_idx (e.g. a mailbox-overwritten ahb_to_yuv.comp dispatch that was never
    // drawn) before releasing its pinned AImage or updating vd.ds_sets[slot_idx].
    presenter.WaitForPlaneSlotDecode(slot_idx);
    const uint64_t prior_draw_seq = presenter.LastDrawSeqForSlot(slot_idx);
    if (prior_draw_seq > 0) {
        presenter.WaitForPlaneSlotDraw(prior_draw_seq);
    }

    // Pin this AImage for plane_slot until the same slot is reused on a future frame
    // (after Presenter's GPU fence guarantees this command buffer finished reading the AHB).
    if (owns_new_img) {
        vd.pinned_images[slot_idx] = std::shared_ptr<AImage>(
            img, [](AImage* p) { if (p) AImage_delete(p); });
        vd.last_presented_slot = slot_idx;
        vd.frames_decoded++;
        int64_t bound_ts_ns = 0;
        const bool have_bound_ts = (AImage_getTimestamp(img, &bound_ts_ns) == AMEDIA_OK && bound_ts_ns > 0);
        if (have_bound_ts) {
            if (vd.last_bound_ts_ns > 0 && bound_ts_ns <= vd.last_bound_ts_ns) {
                ++vd.out_of_order_ts;
                if (vd.out_of_order_ts <= 10u || (vd.out_of_order_ts % 25u) == 0u) {
                    CLOG("mediacodec: view %d OUT-OF-ORDER AHB ts=%lldus <= prev=%lldus (count=%llu)",
                         vd.view_idx, static_cast<long long>(bound_ts_ns / 1000LL),
                         static_cast<long long>(vd.last_bound_ts_ns / 1000LL),
                         static_cast<unsigned long long>(vd.out_of_order_ts));
                }
            }
            vd.last_bound_ts_ns = bound_ts_ns;
        }
        SingleWarpParams matched_wp{};
        bool matched = false;
        bool ring_missed = false;
        {
            std::lock_guard<std::mutex> plk(vd.pts_mu);
            if (have_bound_ts) {
                matched = vd.pts_warp_ring.Lookup(bound_ts_ns / 1000LL, matched_wp);
            }
            if (!matched && vd.has_pending_warp_params) {
                ring_missed = have_bound_ts;
                matched_wp = vd.pending_warp_params;
                matched = true;
            }
        }
        if (ring_missed) {
            ++vd.pts_warp_misses;
            if (vd.pts_warp_misses <= 10u || (vd.pts_warp_misses % 25u) == 0u) {
                CLOG("mediacodec: view %d PTS warp-ring miss ts=%lldus expected=%lldus (count=%llu)",
                     vd.view_idx, static_cast<long long>(bound_ts_ns / 1000LL),
                     static_cast<long long>(vd.pts_us), static_cast<unsigned long long>(vd.pts_warp_misses));
            }
        }
        if (matched) {
            vd.slot_warp_params[slot_idx] = matched_wp;
            vd.slot_has_warp_params[slot_idx] = true;
        }
    } else if (reused_from_slot >= 0 && reused_from_slot != slot_idx) {
        // Share ownership of the pinned AImage across both slots instead of stealing it from
        // reused_from_slot, so an active repeat frame on reused_from_slot can never race AImage_delete.
        vd.pinned_images[slot_idx] = vd.pinned_images[reused_from_slot];
        vd.slot_warp_params[slot_idx] = vd.slot_warp_params[reused_from_slot];
        vd.slot_has_warp_params[slot_idx] = vd.slot_has_warp_params[reused_from_slot];
        vd.last_presented_slot = slot_idx;
    }

    // Direct 1-pass AHB->Eye fast path for single-stream warped stereo and Hybrid View 0:
    // skip ahb_to_yuv.comp entirely so hardware NV12/P010 samples straight into Layer 0.
    if (!prefer_ahb_to_yuv_copy_ &&
        (presenter.single_warped_stereo() || presenter.hybrid_periph_stereo()) &&
        presenter.ConfigureDirectAhbPipeline(fmt_props.externalFormat, vd.ycbcr_sampler)) {
        if (owns_new_img || !imported->layout_inited) {
            VkImageMemoryBarrier direct_barrier{};
            direct_barrier.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
            // Acquire newly-delivered MediaCodec AHB via VK_QUEUE_FAMILY_FOREIGN_EXT from
            // VK_IMAGE_LAYOUT_GENERAL; skip on reused fallback AHBs already owned by Vulkan.
            direct_barrier.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
            direct_barrier.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            direct_barrier.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
            direct_barrier.image = imported->image;
            direct_barrier.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
#ifdef VK_QUEUE_FAMILY_FOREIGN_EXT
            if (supports_foreign_queue_) {
                direct_barrier.srcAccessMask = 0;
                direct_barrier.srcQueueFamilyIndex = VK_QUEUE_FAMILY_FOREIGN_EXT;
                direct_barrier.dstQueueFamilyIndex = queue_family_;
                vkCmdPipelineBarrier(cmd,
                                     VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                                     VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                                     0, 0, nullptr, 0, nullptr, 1, &direct_barrier);
            } else
#endif
            {
                direct_barrier.srcAccessMask = VK_ACCESS_MEMORY_WRITE_BIT;
                direct_barrier.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                direct_barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                vkCmdPipelineBarrier(cmd,
                                     VK_PIPELINE_STAGE_ALL_COMMANDS_BIT,
                                     VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                                     0, 0, nullptr, 0, nullptr, 1, &direct_barrier);
            }
            imported->layout_inited = true;
        }
        presenter.BindDirectAhbSlot(slot_idx, imported->view,
                                    vd.width, vd.height, imported->width, imported->height);
        if (log_first) {
            CLOG("mediacodec: first DIRECT 1-pass AHB->Eye bind view %d (active=%ux%u ahb=%ux%u dec=%.2fms; bypassed ahb_to_yuv.comp)",
                 vd.view_idx, vd.width, vd.height, imported->width, imported->height,
                 presenter.gpu_decode_latency_ms());
        }
        return true;
    }

    VkDescriptorImageInfo img_src{};
    img_src.imageView = imported->view;
    img_src.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

    VkDescriptorImageInfo img_y{};
    img_y.imageView = dst.y_view;
    img_y.imageLayout = VK_IMAGE_LAYOUT_GENERAL;

    VkDescriptorImageInfo img_uv{};
    img_uv.imageView = dst.u_view;
    img_uv.imageLayout = VK_IMAGE_LAYOUT_GENERAL;

    VkWriteDescriptorSet writes[3]{};
    writes[0].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    writes[0].dstSet = vd.ds_sets[slot_idx];
    writes[0].dstBinding = 0;
    writes[0].descriptorCount = 1;
    writes[0].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    writes[0].pImageInfo = &img_src;

    writes[1].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    writes[1].dstSet = vd.ds_sets[slot_idx];
    writes[1].dstBinding = 1;
    writes[1].descriptorCount = 1;
    writes[1].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
    writes[1].pImageInfo = &img_y;

    writes[2].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    writes[2].dstSet = vd.ds_sets[slot_idx];
    writes[2].dstBinding = 2;
    writes[2].descriptorCount = 1;
    writes[2].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
    writes[2].pImageInfo = &img_uv;

    vkUpdateDescriptorSets(device_, 3, writes, 0, nullptr);

    VkImageMemoryBarrier barrier{};
    barrier.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
    barrier.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
    barrier.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    barrier.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
    barrier.image = imported->image;
    barrier.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
#ifdef VK_QUEUE_FAMILY_FOREIGN_EXT
    if (supports_foreign_queue_) {
        barrier.srcAccessMask = 0;
        barrier.srcQueueFamilyIndex = VK_QUEUE_FAMILY_FOREIGN_EXT;
        barrier.dstQueueFamilyIndex = queue_family_;
        vkCmdPipelineBarrier(cmd,
                             VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                             VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &barrier);
    } else
#endif
    {
        barrier.srcAccessMask = VK_ACCESS_MEMORY_WRITE_BIT;
        barrier.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        vkCmdPipelineBarrier(cmd,
                             VK_PIPELINE_STAGE_ALL_COMMANDS_BIT,
                             VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &barrier);
    }
    imported->layout_inited = true;

    struct AhbPush {
        float uv_scale[2];
        float inv_dst[2];
        uint32_t dst_size[2];
        float clamp_max[2];
    } pc{};
    ComputeActiveAhbUvScale(vd.width, vd.height, imported->width, imported->height,
                            pc.uv_scale[0], pc.uv_scale[1]);
    pc.inv_dst[0] = 1.0f / static_cast<float>(dst.width);
    pc.inv_dst[1] = 1.0f / static_cast<float>(dst.height);
    pc.dst_size[0] = dst.width;
    pc.dst_size[1] = dst.height;
    const uint32_t eff_bw = std::max(vd.width, imported->width);
    const uint32_t eff_bh = std::max(vd.height, imported->height);
    pc.clamp_max[0] = (static_cast<float>(vd.width) - 0.5f) / static_cast<float>(std::max(1u, eff_bw));
    pc.clamp_max[1] = (static_cast<float>(vd.height) - 0.5f) / static_cast<float>(std::max(1u, eff_bh));

    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, vd.pipeline);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, vd.pipe_layout,
                            0, 1, &vd.ds_sets[slot_idx], 0, nullptr);
    vkCmdPushConstants(cmd, vd.pipe_layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(pc), &pc);

    const uint32_t blocks_x = (dst.width + 1u) / 2u;
    const uint32_t blocks_y = (dst.height + 1u) / 2u;
    vkCmdDispatch(cmd, (blocks_x + 7u) / 8u, (blocks_y + 7u) / 8u, 1u);

    // Pair the VK_QUEUE_FAMILY_FOREIGN_EXT acquire with a matching release barrier back to
    // FOREIGN_EXT / GENERAL inside the same decode command buffer so Venus/Adreno never
    // recycles a live UBWC AHB without a release ownership transfer.
#ifdef VK_QUEUE_FAMILY_FOREIGN_EXT
    if (supports_foreign_queue_) {
        VkImageMemoryBarrier rel_barrier{};
        rel_barrier.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
        rel_barrier.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        rel_barrier.newLayout = VK_IMAGE_LAYOUT_GENERAL;
        rel_barrier.srcAccessMask = VK_ACCESS_SHADER_READ_BIT;
        rel_barrier.dstAccessMask = 0;
        rel_barrier.srcQueueFamilyIndex = queue_family_;
        rel_barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_FOREIGN_EXT;
        rel_barrier.image = imported->image;
        rel_barrier.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdPipelineBarrier(cmd,
                             VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                             VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &rel_barrier);
    }
#endif

    if (log_first) {
        CLOG("mediacodec: first zero-copy AHB decode view %d (active=%ux%u ahb=%ux%u dst=%ux%u)",
             vd.view_idx, vd.width, vd.height, imported->width, imported->height, dst.width, dst.height);
    }
    return true;
}
#endif

bool MediaCodecDecoderBackend::RecordDecodeViews(VkCommandBuffer cmd, Presenter& presenter,
                                                 int plane_slot, int start_view, int view_count,
                                                 bool log_first, int& out_err_code) {
    out_err_code = 0;
#ifndef __ANDROID__
    (void)cmd; (void)presenter; (void)plane_slot; (void)start_view; (void)view_count; (void)log_first;
    out_err_code = -1;
    return false;
#else
    if (start_view < 0 || view_count <= 0 || start_view + view_count > kMaxViews) {
        out_err_code = -1;
        return false;
    }
    for (int i = 0; i < view_count; ++i) {
        const int v = start_view + i;
        ViewDecoder& vd = views_[v];
        if (!vd.codec || !vd.configured) {
            out_err_code = -2;
            return false;
        }
        if (vd.surface_mode) {
            if (!RecordAhbComputeDecode(cmd, presenter, plane_slot, vd, log_first, out_err_code)) {
                return false;
            }
            continue;
        }

        // Byte-buffer fallback path (when device lacks VK_ANDROID_external_memory_android_hardware_buffer).
        if (vd.pending_out_idx < 0) {
            AMediaCodecBufferInfo info{};
            for (int attempt = 0; attempt < 20; ++attempt) {
                const ssize_t out_idx = AMediaCodec_dequeueOutputBuffer(vd.codec, &info, 1500);
                if (out_idx >= 0) {
                    vd.pending_out_idx = out_idx;
                    vd.pending_out_info = info;
                    for (int drain = 0; drain < 4; ++drain) {
                        AMediaCodecBufferInfo newer_info{};
                        const ssize_t newer_idx = AMediaCodec_dequeueOutputBuffer(vd.codec, &newer_info, 0);
                        if (newer_idx >= 0) {
                            AMediaCodec_releaseOutputBuffer(vd.codec, static_cast<size_t>(vd.pending_out_idx), false);
                            vd.pending_out_idx = newer_idx;
                            vd.pending_out_info = newer_info;
                        } else {
                            break;
                        }
                    }
                    break;
                }
                if (out_idx == AMEDIACODEC_INFO_OUTPUT_FORMAT_CHANGED) {
                    AMediaFormat* out_fmt = AMediaCodec_getOutputFormat(vd.codec);
                    if (out_fmt) {
                        int32_t s = 0, sh = 0, cf = 0, cr = 0;
                        if (AMediaFormat_getInt32(out_fmt, AMEDIAFORMAT_KEY_STRIDE, &s) && s > 0) vd.stride = s;
                        if (AMediaFormat_getInt32(out_fmt, "slice-height", &sh) && sh > 0) vd.slice_height = sh;
                        if (AMediaFormat_getInt32(out_fmt, AMEDIAFORMAT_KEY_COLOR_FORMAT, &cf)) vd.color_format = cf;
                        if (AMediaFormat_getInt32(out_fmt, "color-range", &cr) && (cr == 1 || cr == 2)) {
                            vd.reported_color_range.store(cr, std::memory_order_release);
                        }
                        AMediaFormat_delete(out_fmt);
                    }
                    continue;
                }
                if (out_idx == AMEDIACODEC_INFO_OUTPUT_BUFFERS_CHANGED ||
                    out_idx == AMEDIACODEC_INFO_TRY_AGAIN_LATER) {
                    continue;
                }
                out_err_code = static_cast<int>(out_idx);
                return false;
            }
        }
        if (vd.pending_out_idx < 0) {
            out_err_code = -2;
            return false;
        }
        size_t out_size = 0;
        uint8_t* out_ptr = AMediaCodec_getOutputBuffer(vd.codec, static_cast<size_t>(vd.pending_out_idx), &out_size);
        bool ok = false;
        if (out_ptr && out_size > 0) {
            const uint8_t* base = out_ptr + vd.pending_out_info.offset;
            const int stride = std::max<int>(vd.stride, static_cast<int>(vd.width));
            const int slice_h = std::max<int>(vd.slice_height, static_cast<int>(vd.height));
            const bool is_planar = (vd.color_format == kColorFormatYuv420Planar);
            const uint8_t* y_ptr = base;
            const uint8_t* uv_ptr = base + static_cast<size_t>(stride) * slice_h;
            const uint8_t* v_ptr = is_planar
                ? (uv_ptr + static_cast<size_t>(stride / 2) * (slice_h / 2))
                : nullptr;
            const int uv_stride = is_planar ? (stride / 2) : stride;
            const int v_stride = stride / 2;
            ok = presenter.UploadYuv420View(
                cmd, plane_slot, v,
                y_ptr, stride, uv_ptr, uv_stride, v_ptr, v_stride,
                !is_planar, vd.width, vd.height);
        }
        AMediaCodec_releaseOutputBuffer(vd.codec, static_cast<size_t>(vd.pending_out_idx), false);
        vd.pending_out_idx = -1;
        if (!ok) {
            out_err_code = -3;
            return false;
        }
    }
    return true;
#endif
}

} // namespace pyrolinkvr
