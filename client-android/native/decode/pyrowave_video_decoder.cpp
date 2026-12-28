// PyroWaveDecoderBackend implementation and CreateVideoDecoderBackend factory.
#include "decode/pyrowave_video_decoder.h"
#ifdef __ANDROID__
#include "decode/hybrid_video_decoder.h"
#include "decode/mediacodec_video_decoder.h"
#elif defined(__linux__)
#include "decode/hybrid_video_decoder.h"
#include "decode/v4l2_video_decoder.h"
#endif

#include "log.h"
#include "presenter.h"

#include <cstdlib>

namespace pyrolinkvr {

PyroWaveDecoderBackend::~PyroWaveDecoderBackend() {
    for (int v = 0; v < kMaxViews; ++v) {
        if (decoders_[v]) {
            pyrowave_decoder_destroy(decoders_[v]);
            decoders_[v] = nullptr;
        }
    }
    if (codec_device_) {
        pyrowave_device_destroy(codec_device_);
        codec_device_ = nullptr;
    }
}

bool PyroWaveDecoderBackend::InitDevice(const VideoDecoderDeviceContext& ctx, std::string& error) {
    // Enable FP16 arithmetic across the CDF 5/3 wavelet-profile iDWT and wavelet dequant on Adreno GPUs.
    setenv("PYROWAVE_PRECISION", "0", 1);

    codec_queue_ = {};
    codec_queue_.queue = ctx.queue;
    codec_queue_.familyIndex = ctx.queue_family;
    codec_queue_.index = 0;

    codec_info_ = {};
    codec_info_.GetInstanceProcAddr = &vkGetInstanceProcAddr;
    codec_info_.instance = ctx.instance;
    codec_info_.physical_device = ctx.physical;
    codec_info_.device = ctx.device;
    codec_info_.instance_create_info = ctx.instance_create_info;
    codec_info_.device_create_info = ctx.device_create_info;
    codec_info_.queue_info = &codec_queue_;
    codec_info_.queue_info_count = 1;
    codec_info_.userdata = ctx.presenter;
    codec_info_.queue_lock_callback = [](void* u) { static_cast<Presenter*>(u)->LockQueue(); };
    codec_info_.queue_unlock_callback = [](void* u) { static_cast<Presenter*>(u)->UnlockQueue(); };

    const VkInstanceCreateInfo* ici = ctx.instance_create_info;
    const VkDeviceCreateInfo* dci = ctx.device_create_info;
    CLOG("InitCodec: creating pyrowave device (instApi=0x%x, devExts=%u, queueFamily=%u)",
         (ici && ici->pApplicationInfo) ? ici->pApplicationInfo->apiVersion : 0u,
         dci ? dci->enabledExtensionCount : 0u,
         ctx.queue_family);

    const pyrowave_result r = pyrowave_create_device(&codec_info_, &codec_device_);
    if (r != PYROWAVE_SUCCESS) {
        CLOG("InitCodec: pyrowave_create_device failed (%d) — see [Granite] lines in logcat", (int)r);
        error = "codec device create failed (" + std::to_string((int)r) + ")";
        return false;
    }
    return true;
}

bool PyroWaveDecoderBackend::CreateViewDecoder(int view_idx, const VideoDecoderViewConfig& cfg,
                                               std::string& error) {
    if (view_idx < 0 || view_idx >= kMaxViews || !codec_device_) {
        error = "invalid decoder view index or uninitialized device";
        return false;
    }
    DestroyViewDecoder(view_idx);

    const int profile_mode = (cfg.use_dual_chroma && !cfg.chroma444) ? 4 : 3;
    const int fallback_mode = (cfg.use_dual_chroma && !cfg.chroma444) ? 2 : 1;

    pyrowave_decoder_create_info di{};
    di.device = codec_device_;
    di.width = static_cast<int>(cfg.width);
    di.height = static_cast<int>(cfg.height);
    di.chroma = cfg.chroma444 ? PYROWAVE_CHROMA_SUBSAMPLING_444 : PYROWAVE_CHROMA_SUBSAMPLING_420;
    di.fragment_path = false;
    di.wavelet = cfg.focus_cdf97 ? PYROWAVE_WAVELET_CDF97 : PYROWAVE_WAVELET_CDF53;

    const pyrowave_result r = pyrowave_decoder_create(&di, &decoders_[view_idx]);
    if (r != PYROWAVE_SUCCESS) {
        CLOG("InitCodec: pyrowave_decoder_create(view=%d, %dx%d, 444=%d) failed (%d)",
             view_idx, di.width, di.height, (int)cfg.chroma444, (int)r);
        error = "decoder create failed (" + std::to_string((int)r) + ")";
        return false;
    }
    if (!cfg.focus_cdf97 && pyrowave_decoder_set_wavelet_profile(decoders_[view_idx], profile_mode) != PYROWAVE_SUCCESS) {
        if (pyrowave_decoder_set_wavelet_profile(decoders_[view_idx], fallback_mode) == PYROWAVE_SUCCESS) {
            CLOG("decoder %d: set_wavelet_profile(%d) unavailable, fell back to mode %d",
                 view_idx, profile_mode, fallback_mode);
        } else if (fallback_mode != 1 && pyrowave_decoder_set_wavelet_profile(decoders_[view_idx], 1) == PYROWAVE_SUCCESS) {
            CLOG("decoder %d: fell back to mode 1", view_idx);
        } else {
            error = "decoder set_wavelet_profile(" + std::to_string(profile_mode) + ") failed";
            return false;
        }
    }
    pyrowave_decoder_set_logquant_compact1(decoders_[view_idx], cfg.use_logquant_compact1);
    return true;
}

void PyroWaveDecoderBackend::DestroyViewDecoder(int view_idx) {
    if (view_idx >= 0 && view_idx < kMaxViews && decoders_[view_idx]) {
        pyrowave_decoder_destroy(decoders_[view_idx]);
        decoders_[view_idx] = nullptr;
    }
}

bool PyroWaveDecoderBackend::HasAnyDecoder() const {
    if (codec_device_ != nullptr) return true;
    for (int v = 0; v < kMaxViews; ++v) {
        if (decoders_[v] != nullptr) return true;
    }
    return false;
}

void PyroWaveDecoderBackend::Shutdown(Presenter& presenter) {
    if (!HasAnyDecoder()) return;
    // Ensure any in-flight decode/warmup GPU command buffers finish before destroying
    // Granite decoders and device resources.
    presenter.DrainDecodeFencesForShutdown();
    for (int v = 0; v < kMaxViews; ++v) {
        DestroyViewDecoder(v);
    }
    if (codec_device_) {
        pyrowave_device_destroy(codec_device_);
        codec_device_ = nullptr;
    }
}

void PyroWaveDecoderBackend::Warmup(Presenter& presenter, int view_count) {
    if (!codec_device_ || view_count <= 0 || view_count > kMaxViews) return;
    pyrowave_decoder active_decs[kMaxViews]{};
    pyrowave_gpu_buffers bufs[kMaxViews];
    const pyrowave_gpu_buffers* ptrs[kMaxViews]{};
    size_t active_count = 0;
    for (int v = 0; v < view_count; ++v) {
        if (!decoders_[v]) continue;
        active_decs[active_count] = decoders_[v];
        bufs[active_count] = presenter.slot_buffers(0, v);
        ptrs[active_count] = &bufs[active_count];
        ++active_count;
    }
    if (active_count == 0) return;
    VkCommandBuffer warm_cmd = VK_NULL_HANDLE;
    if (presenter.BeginDecodeRecording(0, warm_cmd, 0)) {
        presenter.RecordBeforeDecode(warm_cmd);
        pyrowave_device_set_command_buffer(codec_device_, warm_cmd);
        const pyrowave_result wr = pyrowave_decoder_warmup(active_decs, ptrs, active_count);
        pyrowave_device_set_command_buffer(codec_device_, VK_NULL_HANDLE);
        presenter.RecordAfterDecode(warm_cmd);
        presenter.SubmitDecodeRecording();
        CLOG("decoder warmup queued (%zu views, res=%d)", active_count, (int)wr);
    }
}

void PyroWaveDecoderBackend::SetOpaqueCoreUv(int view_idx, float u0, float v0, float u1, float v1) {
    if (view_idx >= 0 && view_idx < kMaxViews && decoders_[view_idx]) {
        pyrowave_decoder_set_opaque_core_uv(decoders_[view_idx], u0, v0, u1, v1);
    }
}

bool PyroWaveDecoderBackend::PushViewBitstream(int view_idx, const uint8_t* data, size_t len,
                                               const PartialDecodeParams& partial, int& out_err_code) {
    out_err_code = 0;
    if (view_idx < 0 || view_idx >= kMaxViews || !decoders_[view_idx]) {
        out_err_code = -1;
        return false;
    }
    pyrowave_decoder_clear(decoders_[view_idx]);
    const pyrowave_result pushed = pyrowave_decoder_push_packet(decoders_[view_idx], data, len);
    out_err_code = static_cast<int>(pushed);
    if (pushed != PYROWAVE_SUCCESS) return false;

    const bool is_ready = partial.allow_partial
        ? pyrowave_decoder_decode_is_ready_with_sideband(
              decoders_[view_idx], /*allow_partial_frame=*/true,
              partial.num_pristine_bands, partial.minimum_packet_ratio, nullptr, 0)
        : pyrowave_decoder_decode_is_ready(decoders_[view_idx], /*allow_partial_frame=*/true);
    return is_ready;
}

bool PyroWaveDecoderBackend::RecordDecodeViews(VkCommandBuffer cmd, Presenter& presenter,
                                               int plane_slot, int start_view, int view_count,
                                               bool log_first, int& out_err_code) {
    out_err_code = 0;
    if (!codec_device_ || start_view < 0 || view_count <= 0 || start_view + view_count > kMaxViews) {
        out_err_code = -1;
        return false;
    }
    pyrowave_device_set_command_buffer(codec_device_, cmd);
    pyrowave_result decoded = PYROWAVE_SUCCESS;
    if (view_count > 1) {
        pyrowave_gpu_buffers bufs[kMaxViews];
        const pyrowave_gpu_buffers* ptrs[kMaxViews];
        for (int i = 0; i < view_count; ++i) {
            bufs[i] = presenter.slot_buffers(plane_slot, start_view + i);
            ptrs[i] = &bufs[i];
        }
        if (log_first) CLOG("first frame: decoding %d views (batched)", view_count);
        decoded = pyrowave_decoder_decode_gpu_buffers_batch(&decoders_[start_view], ptrs, static_cast<size_t>(view_count));
    } else {
        if (log_first) CLOG("first frame: decoding view %d", start_view);
        decoded = pyrowave_decoder_decode_gpu_buffer(decoders_[start_view], nullptr, nullptr,
                                                     &presenter.slot_buffers(plane_slot, start_view));
    }
    pyrowave_device_set_command_buffer(codec_device_, VK_NULL_HANDLE);
    out_err_code = static_cast<int>(decoded);
    return decoded == PYROWAVE_SUCCESS;
}

std::unique_ptr<IVideoDecoderBackend> CreateVideoDecoderBackend(VideoCodecId codec_id) {
    switch (codec_id) {
        case VideoCodecId::PyroWave:
            return std::make_unique<PyroWaveDecoderBackend>();
        case VideoCodecId::H264:
        case VideoCodecId::Hevc:
        case VideoCodecId::Av1:
#ifdef __ANDROID__
            return std::make_unique<MediaCodecDecoderBackend>(codec_id);
#else
            CLOG("video_decoder: hardware codec %u backend not yet implemented on this platform", (unsigned)codec_id);
            return nullptr;
#endif
        case VideoCodecId::HybridHevcPyroWave:
#if defined(__ANDROID__) || defined(__linux__)
            return std::make_unique<HybridVideoDecoderBackend>();
#else
            CLOG("video_decoder: hybrid codec backend not yet implemented on this platform");
            return nullptr;
#endif
    }
    return nullptr;
}

} // namespace pyrolinkvr
