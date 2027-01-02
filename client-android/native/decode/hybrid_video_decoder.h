// Composite Android & Linux video decoder backend for VideoCodecId::HybridHevcPyroWave:
//   - View 0: packed side-by-side stereo HEVC periphery via hardware HEVC (Android MediaCodec
//             or Linux V4L2 M2M iris_driver + zero-copy DMA-BUF)
//   - View 1: unused / no-op (never opens a second hardware decoder session)
//   - Views 2 & 3: eye-tracked PyroWave wavelet focus tiles via PyroWaveDecoderBackend (Vulkan)
#pragma once

#include "decode/video_decoder.h"

#include <memory>

namespace pyrolinkvr {

class PyroWaveDecoderBackend;

class HybridVideoDecoderBackend final : public IVideoDecoderBackend {
public:
    HybridVideoDecoderBackend();
    ~HybridVideoDecoderBackend() override;

    VideoCodecId codec_id() const override { return VideoCodecId::HybridHevcPyroWave; }
    VideoCodecCaps caps() const override {
        return VideoCodecCaps{
            /*is_inter_frame=*/false,
            /*supports_partial_prefix=*/true,
            /*uses_external_surfaces=*/false,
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
    std::unique_ptr<IVideoDecoderBackend> hevc_periph_;
    std::unique_ptr<PyroWaveDecoderBackend> pw_focus_;
};

} // namespace pyrolinkvr
