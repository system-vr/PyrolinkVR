// Composite Android & Linux video decoder backend for VideoCodecId::HybridHevcPyroWave.
#include "decode/hybrid_video_decoder.h"

#ifdef __ANDROID__
#include "decode/mediacodec_video_decoder.h"
#elif defined(__linux__)
#include "decode/v4l2_video_decoder.h"
#endif
#include "decode/pyrowave_video_decoder.h"
#include "log.h"

#include <cstdlib>

namespace pyrolinkvr {

HybridVideoDecoderBackend::HybridVideoDecoderBackend()
#ifdef __ANDROID__
    : hevc_periph_(std::make_unique<MediaCodecDecoderBackend>(VideoCodecId::Hevc)),
#elif defined(__linux__)
    : hevc_periph_(std::make_unique<V4l2HevcDecoderBackend>()),
#else
    : hevc_periph_(nullptr),
#endif
      pw_focus_(std::make_unique<PyroWaveDecoderBackend>()) {}

HybridVideoDecoderBackend::~HybridVideoDecoderBackend() = default;

bool HybridVideoDecoderBackend::InitDevice(const VideoDecoderDeviceContext& ctx, std::string& error) {
    // Default to Direct 1-pass AHB -> Eye (ahb_direct.frag) for Hybrid View 0, eliminating
    // ahb_to_yuv.comp (~0.60 ms Adreno GPU) and preserving full 10-bit P010 precision into
    // Layer 0. Set PYROLINKVR_HYBRID_DIRECT_AHB=0 to fall back to ahb_to_yuv.comp.
    VideoDecoderDeviceContext hevc_ctx = ctx;
    const char* direct_env = std::getenv("PYROLINKVR_HYBRID_DIRECT_AHB");
    hevc_ctx.prefer_ahb_to_yuv_copy = (direct_env && direct_env[0] == '0');
    if (!hevc_periph_) {
        error = "no hardware HEVC periphery backend available on this platform";
        return false;
    }
    if (!hevc_periph_->InitDevice(hevc_ctx, error)) {
        return false;
    }
    if (!pw_focus_->InitDevice(ctx, error)) {
        return false;
    }
#ifdef __ANDROID__
    CLOG("hybrid_decoder: initialized (View 0 = HEVC MediaCodec, Views 2..3 = PyroWave Vulkan)");
#else
    CLOG("hybrid_decoder: initialized (View 0 = HEVC V4L2 DMA-BUF, Views 2..3 = PyroWave Vulkan)");
#endif
    return true;
}

bool HybridVideoDecoderBackend::CreateViewDecoder(int view_idx, const VideoDecoderViewConfig& cfg,
                                                  std::string& error) {
    if (view_idx == 0) {
        return hevc_periph_->CreateViewDecoder(0, cfg, error);
    }
    if (view_idx == 1) {
        // View 1 is intentionally unused in Hybrid mode (L+R periphery are packed into View 0).
        return true;
    }
    if (view_idx == 2 || view_idx == 3) {
        return pw_focus_->CreateViewDecoder(view_idx, cfg, error);
    }
    error = "invalid hybrid decoder view index";
    return false;
}

void HybridVideoDecoderBackend::DestroyViewDecoder(int view_idx) {
    if (view_idx == 0 && hevc_periph_) {
        hevc_periph_->DestroyViewDecoder(0);
    } else if ((view_idx == 2 || view_idx == 3) && pw_focus_) {
        pw_focus_->DestroyViewDecoder(view_idx);
    }
}

bool HybridVideoDecoderBackend::HasAnyDecoder() const {
    return (hevc_periph_ && hevc_periph_->HasAnyDecoder()) ||
           (pw_focus_ && pw_focus_->HasAnyDecoder());
}

void HybridVideoDecoderBackend::Shutdown(Presenter& presenter) {
    if (hevc_periph_) hevc_periph_->Shutdown(presenter);
    if (pw_focus_) pw_focus_->Shutdown(presenter);
}

void HybridVideoDecoderBackend::Warmup(Presenter& presenter, int view_count) {
    if (pw_focus_) pw_focus_->Warmup(presenter, view_count);
}

void HybridVideoDecoderBackend::NotifyInterFrameLoss() {
    // Only reset View 0 (HEVC periphery); PyroWave focus recovers intra-frame without stalling.
    if (hevc_periph_) hevc_periph_->NotifyInterFrameLoss();
}

bool HybridVideoDecoderBackend::NeedsViewRecovery() const {
    return hevc_periph_ && hevc_periph_->NeedsViewRecovery();
}

bool HybridVideoDecoderBackend::RecoverFailedViews(std::string& error) {
    return !hevc_periph_ || hevc_periph_->RecoverFailedViews(error);
}

bool HybridVideoDecoderBackend::PushViewBitstream(int view_idx, const uint8_t* data, size_t len,
                                                  const PartialDecodeParams& partial, int& out_err_code) {
    if (view_idx == 0) {
        return hevc_periph_ && hevc_periph_->PushViewBitstream(0, data, len, partial, out_err_code);
    }
    if (view_idx == 1) {
        out_err_code = 0;
        return true;
    }
    if (view_idx == 2 || view_idx == 3) {
        return pw_focus_ && pw_focus_->PushViewBitstream(view_idx, data, len, partial, out_err_code);
    }
    out_err_code = -1;
    return false;
}

bool HybridVideoDecoderBackend::RecordDecodeViews(VkCommandBuffer cmd, Presenter& presenter,
                                                  int plane_slot, int start_view, int view_count,
                                                  bool log_first, int& out_err_code) {
    out_err_code = 0;
    const int end_view = start_view + view_count;
    // Record PyroWave Focus (Views 2..3) Vulkan compute commands BEFORE acquiring HEVC View 0
    // so Qualcomm Venus / Iris finishes retiring View 0's AHB/DMA-BUF fence in parallel with CPU recording.
    const int pw_start = (start_view < 2) ? 2 : start_view;
    const int pw_end = (end_view > 4) ? 4 : end_view;
    if (pw_start < pw_end) {
        if (!pw_focus_ ||
            !pw_focus_->RecordDecodeViews(cmd, presenter, plane_slot, pw_start, pw_end - pw_start, log_first, out_err_code)) {
            return false;
        }
    }
    if (start_view <= 0 && end_view > 0) {
        if (!hevc_periph_ ||
            !hevc_periph_->RecordDecodeViews(cmd, presenter, plane_slot, 0, 1, log_first, out_err_code)) {
            return false;
        }
    }
    return true;
}

} // namespace pyrolinkvr
