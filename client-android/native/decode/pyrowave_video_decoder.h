// PyroWave GPU compute decoder backend implementing IVideoDecoderBackend.
#pragma once

#include "decode/video_decoder.h"
#include "pyrowave.h"

namespace pyrolinkvr {

class PyroWaveDecoderBackend final : public IVideoDecoderBackend {
public:
    PyroWaveDecoderBackend() = default;
    ~PyroWaveDecoderBackend() override;

    PyroWaveDecoderBackend(const PyroWaveDecoderBackend&) = delete;
    PyroWaveDecoderBackend& operator=(const PyroWaveDecoderBackend&) = delete;

    VideoCodecId codec_id() const override { return VideoCodecId::PyroWave; }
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
    void SetOpaqueCoreUv(int view_idx, float u0, float v0, float u1, float v1) override;
    bool PushViewBitstream(int view_idx, const uint8_t* data, size_t len,
                           const PartialDecodeParams& partial, int& out_err_code) override;
    bool RecordDecodeViews(VkCommandBuffer cmd, Presenter& presenter,
                           int plane_slot, int start_view, int view_count,
                           bool log_first, int& out_err_code) override;

private:
    static constexpr int kMaxViews = 4;

    pyrowave_device_create_queue_info codec_queue_{};
    pyrowave_device_create_info codec_info_{};
    pyrowave_device codec_device_ = nullptr;
    pyrowave_decoder decoders_[kMaxViews]{};
};

} // namespace pyrolinkvr
