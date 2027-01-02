#pragma once

#include "amf_policy.h"

#include <cstdint>
#include <cstring>
#include <string>

#if defined(_WIN32) && defined(PYROLINKVR_HAVE_AMF_SDK)
#include <windows.h>
#include <d3d11.h>

#include <core/Factory.h>
#include <core/Context.h>
#include <core/Surface.h>
#include <core/Buffer.h>
#include <components/Component.h>
#include <components/ColorSpace.h>
#include <components/VideoEncoderVCE.h>
#include <components/VideoEncoderHEVC.h>
#include <components/VideoEncoderAV1.h>
#endif

namespace pyrolinkvr::hwcodec {

struct AmfInitParams {
    int32_t codec_id = 1; // 1=H264, 2=HEVC, 3=AV1
    int32_t width = 0;
    int32_t height = 0;
    int32_t fps = 90;
    int32_t bitrate_bps = 50'000'000;
    bool is_focus = true;
    bool ten_bit = false;
};

#if defined(_WIN32) && defined(PYROLINKVR_HAVE_AMF_SDK)

class AmfDevice {
public:
    ~AmfDevice() { Shutdown(); }

    bool Init(ID3D11Device* d3d_device) {
        if (!d3d_device) return false;
        if (ready_) return true;

        module_ = LoadLibraryW(AMF_DLL_NAME);
        if (!module_) return false;

        auto init_fn = reinterpret_cast<AMFInit_Fn>(GetProcAddress(module_, AMF_INIT_FUNCTION_NAME));
        if (!init_fn) {
            Shutdown();
            return false;
        }
        if (init_fn(AMF_FULL_VERSION, &factory_) != AMF_OK || !factory_) {
            Shutdown();
            return false;
        }
        if (factory_->CreateContext(&context_) != AMF_OK || !context_) {
            Shutdown();
            return false;
        }
        if (context_->InitDX11(d3d_device) != AMF_OK) {
            Shutdown();
            return false;
        }
        ready_ = true;
        return true;
    }

    void Shutdown() {
        ready_ = false;
        if (context_) {
            context_->Terminate();
            context_ = nullptr;
        }
        factory_ = nullptr;
        if (module_) {
            FreeLibrary(module_);
            module_ = nullptr;
        }
    }

    bool is_ready() const { return ready_; }
    amf::AMFFactory* factory() const { return factory_; }
    amf::AMFContext* context() { return context_.GetPtr(); }

    static const wchar_t* ComponentNameForCodec(int32_t codec_id) {
        switch (codec_id) {
            case 1: return AMFVideoEncoderVCE_AVC;
            case 2: return AMFVideoEncoder_HEVC;
            case 3: return AMFVideoEncoder_AV1;
            default: return nullptr;
        }
    }

    bool SupportsCodec(int32_t codec_id) {
        if (!ready_ || !factory_ || !context_) return false;
        const wchar_t* comp_id = ComponentNameForCodec(codec_id);
        if (!comp_id) return false;
        amf::AMFComponentPtr comp;
        if (factory_->CreateComponent(context_, comp_id, &comp) != AMF_OK || !comp) {
            return false;
        }
        // Verify hardware encoder initialization (CreateComponent alone can succeed on
        // pre-RDNA3 GPUs for AV1 before failing at Init).
        const AMF_RESULT ir = comp->Init(amf::AMF_SURFACE_NV12, 256, 256);
        comp->Terminate();
        return ir == AMF_OK;
    }

    bool Supports10Bit(int32_t codec_id) {
        if (!ready_ || !factory_ || !context_ || !SupportsAmf10BitCodec(codec_id)) return false;
        const wchar_t* comp_id = ComponentNameForCodec(codec_id);
        if (!comp_id) return false;
        amf::AMFComponentPtr comp;
        if (factory_->CreateComponent(context_, comp_id, &comp) != AMF_OK || !comp) {
            return false;
        }
        if (codec_id == 2) {
            comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_PROFILE, AMF_VIDEO_ENCODER_HEVC_PROFILE_MAIN_10);
            comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_COLOR_BIT_DEPTH, AMF_COLOR_BIT_DEPTH_10);
        } else if (codec_id == 3) {
            comp->SetProperty(AMF_VIDEO_ENCODER_AV1_COLOR_BIT_DEPTH, AMF_COLOR_BIT_DEPTH_10);
        }
        const AMF_RESULT ir = comp->Init(amf::AMF_SURFACE_P010, 256, 256);
        comp->Terminate();
        return ir == AMF_OK;
    }

private:
    HMODULE module_ = nullptr;
    amf::AMFFactory* factory_ = nullptr;
    amf::AMFContextPtr context_;
    bool ready_ = false;
};

class AmfEncoderSession {
public:
    ~AmfEncoderSession() { Shutdown(); }

    bool Init(AmfDevice* dev, const AmfInitParams& params, std::string& out_info, std::string& out_err) {
        Shutdown();
        if (!dev || !dev->is_ready()) {
            out_err = "AMF device not initialized";
            return false;
        }
        const wchar_t* comp_id = AmfDevice::ComponentNameForCodec(params.codec_id);
        if (!comp_id) {
            out_err = "unsupported AMF codec";
            return false;
        }

        const auto tiers = BuildAmfUsageFallbackOrder();
        const AmfPresetTier preset = SelectAmfPresetTier(
            params.is_focus, static_cast<uint32_t>(params.width), static_cast<uint32_t>(params.height), params.fps);
        const amf::AMF_SURFACE_FORMAT surf_fmt = params.ten_bit ? amf::AMF_SURFACE_P010 : amf::AMF_SURFACE_NV12;
        const int64_t bps = std::clamp<int64_t>(params.bitrate_bps, 2'000'000LL, 1'000'000'000LL);
        const int64_t vbv = ComputeAmfVbvBits(params.bitrate_bps, params.fps);
        const int64_t max_au = ComputeAmfMaxAuBits(params.bitrate_bps, params.fps);
        const uint32_t req_slices = RecommendedAmfSliceCount(
            params.codec_id, static_cast<uint32_t>(params.width), static_cast<uint32_t>(params.height));
        const AMFSize frame_size = AMFConstructSize(params.width, params.height);
        const AMFRate frame_rate = AMFConstructRate(static_cast<amf_uint32>(std::max(1, params.fps)), 1u);

        AMF_RESULT last_res = AMF_FAIL;
        for (AmfLatencyTier tier : tiers) {
            amf::AMFComponentPtr comp;
            last_res = dev->factory()->CreateComponent(dev->context(), comp_id, &comp);
            if (last_res != AMF_OK || !comp) {
                continue;
            }

            const bool is_ull = (tier == AmfLatencyTier::UltraLowLatency);
            bool aq_ok = false;
            bool preenc_ok = false;
            uint32_t active_slices = 1u;
            bool max_au_ok = false;

            if (params.codec_id == 1) {
                comp->SetProperty(AMF_VIDEO_ENCODER_USAGE,
                                  is_ull ? AMF_VIDEO_ENCODER_USAGE_ULTRA_LOW_LATENCY
                                         : AMF_VIDEO_ENCODER_USAGE_LOW_LATENCY);
                comp->SetProperty(AMF_VIDEO_ENCODER_PROFILE, AMF_VIDEO_ENCODER_PROFILE_HIGH);
                comp->SetProperty(AMF_VIDEO_ENCODER_FRAMESIZE, frame_size);
                comp->SetProperty(AMF_VIDEO_ENCODER_FRAMERATE, frame_rate);
                comp->SetProperty(AMF_VIDEO_ENCODER_B_PIC_PATTERN, static_cast<amf_int64>(0));
                comp->SetProperty(AMF_VIDEO_ENCODER_IDR_PERIOD, static_cast<amf_int64>(0));
                comp->SetProperty(AMF_VIDEO_ENCODER_LOWLATENCY_MODE, true);
                comp->SetProperty(AMF_VIDEO_ENCODER_RATE_CONTROL_METHOD, AMF_VIDEO_ENCODER_RATE_CONTROL_METHOD_CBR);
                comp->SetProperty(AMF_VIDEO_ENCODER_TARGET_BITRATE, bps);
                comp->SetProperty(AMF_VIDEO_ENCODER_PEAK_BITRATE, bps);
                comp->SetProperty(AMF_VIDEO_ENCODER_VBV_BUFFER_SIZE, vbv);
#ifdef AMF_VIDEO_ENCODER_MAX_AU_SIZE
                max_au_ok = (comp->SetProperty(AMF_VIDEO_ENCODER_MAX_AU_SIZE, static_cast<amf_int64>(max_au)) == AMF_OK);
#endif
#ifdef AMF_VIDEO_ENCODER_SLICES_PER_FRAME
                if (req_slices > 1u &&
                    comp->SetProperty(AMF_VIDEO_ENCODER_SLICES_PER_FRAME, static_cast<amf_int64>(req_slices)) == AMF_OK) {
                    active_slices = req_slices;
                }
#endif
                comp->SetProperty(AMF_VIDEO_ENCODER_FILLER_DATA_ENABLE, false);
                comp->SetProperty(AMF_VIDEO_ENCODER_ENFORCE_HRD, true);
                comp->SetProperty(AMF_VIDEO_ENCODER_QUERY_TIMEOUT, static_cast<amf_int64>(40));
                comp->SetProperty(AMF_VIDEO_ENCODER_QUALITY_PRESET,
                                  preset == AmfPresetTier::Balanced ? AMF_VIDEO_ENCODER_QUALITY_PRESET_BALANCED
                                                                    : AMF_VIDEO_ENCODER_QUALITY_PRESET_SPEED);
                aq_ok = (comp->SetProperty(AMF_VIDEO_ENCODER_ENABLE_VBAQ, true) == AMF_OK);
#ifdef AMF_VIDEO_ENCODER_PREENCODE_ENABLE
                if (params.is_focus) {
                    preenc_ok = (comp->SetProperty(AMF_VIDEO_ENCODER_PREENCODE_ENABLE,
                                                   static_cast<amf_int64>(AMF_VIDEO_ENCODER_PREENCODE_ENABLED)) == AMF_OK);
                }
#endif
                comp->SetProperty(AMF_VIDEO_ENCODER_FULL_RANGE_COLOR, true);
#ifdef AMF_VIDEO_ENCODER_INPUT_COLOR_PROFILE
                comp->SetProperty(AMF_VIDEO_ENCODER_INPUT_COLOR_PROFILE, AMF_VIDEO_CONVERTER_COLOR_PROFILE_FULL_709);
#endif
#ifdef AMF_VIDEO_ENCODER_OUTPUT_COLOR_PROFILE
                comp->SetProperty(AMF_VIDEO_ENCODER_OUTPUT_COLOR_PROFILE, AMF_VIDEO_CONVERTER_COLOR_PROFILE_FULL_709);
#endif
                comp->SetProperty(AMF_VIDEO_ENCODER_OUTPUT_COLOR_PRIMARIES, AMF_COLOR_PRIMARIES_BT709);
                comp->SetProperty(AMF_VIDEO_ENCODER_OUTPUT_TRANSFER_CHARACTERISTIC, AMF_COLOR_TRANSFER_CHARACTERISTIC_BT709);
            } else if (params.codec_id == 2) {
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_USAGE,
                                  is_ull ? AMF_VIDEO_ENCODER_HEVC_USAGE_ULTRA_LOW_LATENCY
                                         : AMF_VIDEO_ENCODER_HEVC_USAGE_LOW_LATENCY);
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_PROFILE,
                                  params.ten_bit ? AMF_VIDEO_ENCODER_HEVC_PROFILE_MAIN_10
                                                 : AMF_VIDEO_ENCODER_HEVC_PROFILE_MAIN);
                if (params.ten_bit) {
                    comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_COLOR_BIT_DEPTH, AMF_COLOR_BIT_DEPTH_10);
                }
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_FRAMESIZE, frame_size);
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_FRAMERATE, frame_rate);
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_GOP_SIZE, static_cast<amf_int64>(0));
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_LOWLATENCY_MODE, true);
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_HEADER_INSERTION_MODE, AMF_VIDEO_ENCODER_HEVC_HEADER_INSERTION_MODE_IDR_ALIGNED);
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_RATE_CONTROL_METHOD, AMF_VIDEO_ENCODER_HEVC_RATE_CONTROL_METHOD_CBR);
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_TARGET_BITRATE, bps);
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_PEAK_BITRATE, bps);
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_VBV_BUFFER_SIZE, vbv);
#ifdef AMF_VIDEO_ENCODER_HEVC_MAX_AU_SIZE
                max_au_ok = (comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_MAX_AU_SIZE, static_cast<amf_int64>(max_au)) == AMF_OK);
#endif
#ifdef AMF_VIDEO_ENCODER_HEVC_SLICES_PER_FRAME
                if (req_slices > 1u &&
                    comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_SLICES_PER_FRAME, static_cast<amf_int64>(req_slices)) == AMF_OK) {
                    active_slices = req_slices;
                }
#endif
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_FILLER_DATA_ENABLE, false);
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_ENFORCE_HRD, true);
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_QUERY_TIMEOUT, static_cast<amf_int64>(40));
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_QUALITY_PRESET,
                                  preset == AmfPresetTier::Balanced ? AMF_VIDEO_ENCODER_HEVC_QUALITY_PRESET_BALANCED
                                                                    : AMF_VIDEO_ENCODER_HEVC_QUALITY_PRESET_SPEED);
                aq_ok = (comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_ENABLE_VBAQ, true) == AMF_OK);
#ifdef AMF_VIDEO_ENCODER_HEVC_PREENCODE_ENABLE
                if (params.is_focus) {
                    preenc_ok = (comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_PREENCODE_ENABLE, true) == AMF_OK);
                }
#endif
#ifdef AMF_VIDEO_ENCODER_HEVC_NOMINAL_RANGE
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_NOMINAL_RANGE, AMF_VIDEO_ENCODER_HEVC_NOMINAL_RANGE_FULL);
#endif
#ifdef AMF_VIDEO_ENCODER_HEVC_INPUT_COLOR_PROFILE
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_INPUT_COLOR_PROFILE, AMF_VIDEO_CONVERTER_COLOR_PROFILE_FULL_709);
#endif
#ifdef AMF_VIDEO_ENCODER_HEVC_OUTPUT_COLOR_PROFILE
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_OUTPUT_COLOR_PROFILE, AMF_VIDEO_CONVERTER_COLOR_PROFILE_FULL_709);
#endif
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_OUTPUT_COLOR_PRIMARIES, AMF_COLOR_PRIMARIES_BT709);
                comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_OUTPUT_TRANSFER_CHARACTERISTIC, AMF_COLOR_TRANSFER_CHARACTERISTIC_BT709);
            } else if (params.codec_id == 3) {
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_USAGE,
                                  is_ull ? AMF_VIDEO_ENCODER_AV1_USAGE_ULTRA_LOW_LATENCY
                                         : AMF_VIDEO_ENCODER_AV1_USAGE_LOW_LATENCY);
                if (params.ten_bit) {
                    comp->SetProperty(AMF_VIDEO_ENCODER_AV1_COLOR_BIT_DEPTH, AMF_COLOR_BIT_DEPTH_10);
                }
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_FRAMESIZE, frame_size);
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_FRAMERATE, frame_rate);
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_ALIGNMENT_MODE, AMF_VIDEO_ENCODER_AV1_ALIGNMENT_MODE_NO_RESTRICTIONS);
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_GOP_SIZE, static_cast<amf_int64>(0));
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_HEADER_INSERTION_MODE, AMF_VIDEO_ENCODER_AV1_HEADER_INSERTION_MODE_KEY_FRAME_ALIGNED);
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_ENCODING_LATENCY_MODE, AMF_VIDEO_ENCODER_AV1_ENCODING_LATENCY_MODE_LOWEST_LATENCY);
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_RATE_CONTROL_METHOD, AMF_VIDEO_ENCODER_AV1_RATE_CONTROL_METHOD_CBR);
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_TARGET_BITRATE, bps);
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_PEAK_BITRATE, bps);
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_VBV_BUFFER_SIZE, vbv);
#if defined(AMF_VIDEO_ENCODER_AV1_TILES_PER_FRAME)
                if (req_slices > 1u &&
                    comp->SetProperty(AMF_VIDEO_ENCODER_AV1_TILES_PER_FRAME, static_cast<amf_int64>(req_slices)) == AMF_OK) {
                    active_slices = req_slices;
                }
#elif defined(AMF_VIDEO_ENCODER_AV1_NUM_TILES_PER_FRAME)
                if (req_slices > 1u &&
                    comp->SetProperty(AMF_VIDEO_ENCODER_AV1_NUM_TILES_PER_FRAME, static_cast<amf_int64>(req_slices)) == AMF_OK) {
                    active_slices = req_slices;
                }
#endif
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_FILLER_DATA, false);
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_ENFORCE_HRD, true);
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_QUERY_TIMEOUT, static_cast<amf_int64>(40));
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_QUALITY_PRESET,
                                  preset == AmfPresetTier::Balanced ? AMF_VIDEO_ENCODER_AV1_QUALITY_PRESET_BALANCED
                                                                    : AMF_VIDEO_ENCODER_AV1_QUALITY_PRESET_SPEED);
                aq_ok = (comp->SetProperty(AMF_VIDEO_ENCODER_AV1_AQ_MODE,
                                           static_cast<amf_int64>(AMF_VIDEO_ENCODER_AV1_AQ_MODE_CAQ)) == AMF_OK);
#ifdef AMF_VIDEO_ENCODER_AV1_RATE_CONTROL_PREENCODE
                if (params.is_focus) {
                    preenc_ok = (comp->SetProperty(AMF_VIDEO_ENCODER_AV1_RATE_CONTROL_PREENCODE, true) == AMF_OK);
                }
#endif
#ifdef AMF_VIDEO_ENCODER_AV1_OUTPUT_COLOR_PRIMARIES
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_OUTPUT_COLOR_PRIMARIES, AMF_COLOR_PRIMARIES_BT709);
#endif
#ifdef AMF_VIDEO_ENCODER_AV1_OUTPUT_TRANSFER_CHARACTERISTIC
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_OUTPUT_TRANSFER_CHARACTERISTIC, AMF_COLOR_TRANSFER_CHARACTERISTIC_BT709);
#endif
#ifdef AMF_VIDEO_ENCODER_AV1_OUTPUT_COLOR_PROFILE
                comp->SetProperty(AMF_VIDEO_ENCODER_AV1_OUTPUT_COLOR_PROFILE, AMF_VIDEO_CONVERTER_COLOR_PROFILE_FULL_709);
#endif
            }

            last_res = comp->Init(surf_fmt, params.width, params.height);
            if (last_res != AMF_OK && preenc_ok) {
                preenc_ok = false;
                if (params.codec_id == 1) {
#ifdef AMF_VIDEO_ENCODER_PREENCODE_ENABLE
                    comp->SetProperty(AMF_VIDEO_ENCODER_PREENCODE_ENABLE,
                                      static_cast<amf_int64>(AMF_VIDEO_ENCODER_PREENCODE_DISABLED));
#endif
                } else if (params.codec_id == 2) {
#ifdef AMF_VIDEO_ENCODER_HEVC_PREENCODE_ENABLE
                    comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_PREENCODE_ENABLE, false);
#endif
                } else if (params.codec_id == 3) {
#ifdef AMF_VIDEO_ENCODER_AV1_RATE_CONTROL_PREENCODE
                    comp->SetProperty(AMF_VIDEO_ENCODER_AV1_RATE_CONTROL_PREENCODE, false);
#endif
                }
                last_res = comp->Init(surf_fmt, params.width, params.height);
            }
            if (last_res != AMF_OK && active_slices > 1u) {
                active_slices = 1u;
                if (params.codec_id == 1) {
#ifdef AMF_VIDEO_ENCODER_SLICES_PER_FRAME
                    comp->SetProperty(AMF_VIDEO_ENCODER_SLICES_PER_FRAME, static_cast<amf_int64>(1));
#endif
                } else if (params.codec_id == 2) {
#ifdef AMF_VIDEO_ENCODER_HEVC_SLICES_PER_FRAME
                    comp->SetProperty(AMF_VIDEO_ENCODER_HEVC_SLICES_PER_FRAME, static_cast<amf_int64>(1));
#endif
                } else if (params.codec_id == 3) {
#if defined(AMF_VIDEO_ENCODER_AV1_TILES_PER_FRAME)
                    comp->SetProperty(AMF_VIDEO_ENCODER_AV1_TILES_PER_FRAME, static_cast<amf_int64>(1));
#elif defined(AMF_VIDEO_ENCODER_AV1_NUM_TILES_PER_FRAME)
                    comp->SetProperty(AMF_VIDEO_ENCODER_AV1_NUM_TILES_PER_FRAME, static_cast<amf_int64>(1));
#endif
                }
                last_res = comp->Init(surf_fmt, params.width, params.height);
            }
            if (last_res == AMF_OK) {
                dev_ = dev;
                encoder_ = comp;
                codec_id_ = params.codec_id;
                fps_ = std::max(1, params.fps);
                ten_bit_ = params.ten_bit;
                out_info = FormatAmfBackendInfo(tier, preset, params.ten_bit, aq_ok, active_slices, max_au_ok);
                if (preenc_ok) out_info += " PreEnc";
                return true;
            }
            comp->Terminate();
        }

        char msg[128];
        std::snprintf(msg, sizeof(msg), "AMF encoder Init failed (codec=%d res=%d)", params.codec_id, static_cast<int>(last_res));
        out_err = msg;
        return false;
    }

    void UpdateBitrate(int32_t bitrate_bps) {
        if (!encoder_) return;
        const int64_t bps = std::clamp<int64_t>(bitrate_bps, 2'000'000LL, 1'000'000'000LL);
        const int64_t vbv = ComputeAmfVbvBits(bitrate_bps, fps_);
        const int64_t max_au = ComputeAmfMaxAuBits(bitrate_bps, fps_);
        if (codec_id_ == 1) {
            encoder_->SetProperty(AMF_VIDEO_ENCODER_TARGET_BITRATE, bps);
            encoder_->SetProperty(AMF_VIDEO_ENCODER_PEAK_BITRATE, bps);
            encoder_->SetProperty(AMF_VIDEO_ENCODER_VBV_BUFFER_SIZE, vbv);
#ifdef AMF_VIDEO_ENCODER_MAX_AU_SIZE
            encoder_->SetProperty(AMF_VIDEO_ENCODER_MAX_AU_SIZE, static_cast<amf_int64>(max_au));
#endif
        } else if (codec_id_ == 2) {
            encoder_->SetProperty(AMF_VIDEO_ENCODER_HEVC_TARGET_BITRATE, bps);
            encoder_->SetProperty(AMF_VIDEO_ENCODER_HEVC_PEAK_BITRATE, bps);
            encoder_->SetProperty(AMF_VIDEO_ENCODER_HEVC_VBV_BUFFER_SIZE, vbv);
#ifdef AMF_VIDEO_ENCODER_HEVC_MAX_AU_SIZE
            encoder_->SetProperty(AMF_VIDEO_ENCODER_HEVC_MAX_AU_SIZE, static_cast<amf_int64>(max_au));
#endif
        } else if (codec_id_ == 3) {
            encoder_->SetProperty(AMF_VIDEO_ENCODER_AV1_TARGET_BITRATE, bps);
            encoder_->SetProperty(AMF_VIDEO_ENCODER_AV1_PEAK_BITRATE, bps);
            encoder_->SetProperty(AMF_VIDEO_ENCODER_AV1_VBV_BUFFER_SIZE, vbv);
        }
    }

    int32_t EncodeTexture(ID3D11Texture2D* yuv_tex,
                          bool want_idr,
                          uint8_t* out_buf,
                          int32_t out_cap,
                          int32_t* out_is_keyframe) {
        if (out_is_keyframe) *out_is_keyframe = 0;
        if (!dev_ || !dev_->is_ready() || !encoder_ || !yuv_tex || !out_buf || out_cap <= 0) return -1;

        amf::AMFSurfacePtr surface;
        if (dev_->context()->CreateSurfaceFromDX11Native(yuv_tex, &surface, nullptr) != AMF_OK || !surface) {
            return -40;
        }
        if (want_idr) {
            if (codec_id_ == 1) {
                surface->SetProperty(AMF_VIDEO_ENCODER_FORCE_PICTURE_TYPE, AMF_VIDEO_ENCODER_PICTURE_TYPE_IDR);
                surface->SetProperty(AMF_VIDEO_ENCODER_INSERT_SPS, true);
                surface->SetProperty(AMF_VIDEO_ENCODER_INSERT_PPS, true);
            } else if (codec_id_ == 2) {
                surface->SetProperty(AMF_VIDEO_ENCODER_HEVC_FORCE_PICTURE_TYPE, AMF_VIDEO_ENCODER_HEVC_PICTURE_TYPE_IDR);
                surface->SetProperty(AMF_VIDEO_ENCODER_HEVC_INSERT_HEADER, true);
            } else if (codec_id_ == 3) {
                surface->SetProperty(AMF_VIDEO_ENCODER_AV1_FORCE_FRAME_TYPE, AMF_VIDEO_ENCODER_AV1_FORCE_FRAME_TYPE_KEY);
                surface->SetProperty(AMF_VIDEO_ENCODER_AV1_FORCE_INSERT_SEQUENCE_HEADER, true);
            }
        }

        // Handle AMF_INPUT_FULL (e.g. after a previous QueryOutput deadline miss left a
        // finished bitstream packet queued inside AMF) by draining stale outputs and retrying.
        AMF_RESULT res = AMF_INPUT_FULL;
        const ULONGLONG submit_deadline = GetTickCount64() + 25ULL;
        for (int attempt = 0; attempt < 8; ++attempt) {
            res = encoder_->SubmitInput(surface);
            if (res == AMF_OK || res == AMF_NEED_MORE_INPUT) break;
            if (res != AMF_INPUT_FULL) return -41;
            for (int drain = 0; drain < 4; ++drain) {
                amf::AMFDataPtr stale;
                const AMF_RESULT qres = encoder_->QueryOutput(&stale);
                if (qres != AMF_OK || !stale) break;
            }
            if (GetTickCount64() >= submit_deadline) break;
            Sleep(0);
        }
        if (res != AMF_OK && res != AMF_NEED_MORE_INPUT) {
            return -41;
        }

        const ULONGLONG deadline = GetTickCount64() + 50ULL;
        for (;;) {
            amf::AMFDataPtr data;
            res = encoder_->QueryOutput(&data);
            if (res == AMF_OK && data) {
                amf::AMFBufferPtr buf(data);
                if (!buf) return -42;
                const size_t sz = buf->GetSize();
                const void* src = buf->GetNative();
                if (!src || sz == 0) return 0;
                if (static_cast<int32_t>(sz) > out_cap) return -7;
                std::memcpy(out_buf, src, sz);

                if (out_is_keyframe) {
                    amf_int64 dtype = 0;
                    if (codec_id_ == 1 && buf->GetProperty(AMF_VIDEO_ENCODER_OUTPUT_DATA_TYPE, &dtype) == AMF_OK) {
                        *out_is_keyframe = (dtype == AMF_VIDEO_ENCODER_OUTPUT_DATA_TYPE_IDR) ? 1 : 0;
                    } else if (codec_id_ == 2 && buf->GetProperty(AMF_VIDEO_ENCODER_HEVC_OUTPUT_DATA_TYPE, &dtype) == AMF_OK) {
                        *out_is_keyframe = (dtype == AMF_VIDEO_ENCODER_HEVC_OUTPUT_DATA_TYPE_IDR) ? 1 : 0;
                    } else if (codec_id_ == 3 && buf->GetProperty(AMF_VIDEO_ENCODER_AV1_OUTPUT_FRAME_TYPE, &dtype) == AMF_OK) {
                        *out_is_keyframe = (dtype == AMF_VIDEO_ENCODER_AV1_OUTPUT_FRAME_TYPE_KEY) ? 1 : 0;
                    }
                }
                return static_cast<int32_t>(sz);
            }
            if (res != AMF_REPEAT && res != AMF_OK) {
                return -43;
            }
            if (GetTickCount64() >= deadline) {
                return 0;
            }
            Sleep(0);
        }
    }

    void Shutdown() {
        if (encoder_) {
            encoder_->Drain();
            encoder_->Terminate();
            encoder_ = nullptr;
        }
        dev_ = nullptr;
    }

    bool is_ready() const { return encoder_ != nullptr; }

private:
    AmfDevice* dev_ = nullptr;
    amf::AMFComponentPtr encoder_;
    int32_t codec_id_ = 1;
    int32_t fps_ = 90;
    bool ten_bit_ = false;
};

#else

// No-op stub compiled when AMD AMF SDK headers are not present on the build machine.
// Radeon GPUs fall through cleanly to the Windows Hardware MFT path until built with -FetchAmf.
class AmfDevice {
public:
    bool Init(void*) { return false; }
    void Shutdown() {}
    bool is_ready() const { return false; }
    bool SupportsCodec(int32_t) const { return false; }
    bool Supports10Bit(int32_t) const { return false; }
};

class AmfEncoderSession {
public:
    bool Init(AmfDevice*, const AmfInitParams&, std::string&, std::string& out_err) {
        out_err = "AMF SDK headers not enabled at build time";
        return false;
    }
    void UpdateBitrate(int32_t) {}
    int32_t EncodeTexture(void*, bool, uint8_t*, int32_t, int32_t*) { return -1; }
    void Shutdown() {}
    bool is_ready() const { return false; }
};

#endif

} // namespace pyrolinkvr::hwcodec
