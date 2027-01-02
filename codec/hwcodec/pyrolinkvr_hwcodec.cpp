#define PYROLINKVR_HWCODEC_EXPORTS
#define NOMINMAX
#define WIN32_LEAN_AND_MEAN

#include "pyrolinkvr_hwcodec.h"
#include "amf_backend.h"
#include "d3d11_yuv_converter.h"
#include "foveation_warp_math.h"
#include "hwcodec_policy.h"
#include "third_party/nvEncodeAPI.h"

#include <windows.h>
#include <d3d11.h>
#include <d3d11_1.h>
#include <d3d11_4.h>
#include <dxgi1_2.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <codecapi.h>
#include <strmif.h>
#include <wrl/client.h>

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

using Microsoft::WRL::ComPtr;

// MFVideoFormat_AV1 may not be defined in older Windows SDK headers.
#ifndef MFVideoFormat_AV1
// {31305641-0000-0010-8000-00AA00389B71}  ('AV01')
static const GUID kMfVideoFormatAv1 = {
    0x31305641, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71}
};
#else
static const GUID kMfVideoFormatAv1 = MFVideoFormat_AV1;
#endif

namespace {

void WriteErr(char* buf, int32_t cap, const std::string& msg) {
    if (!buf || cap <= 0) return;
    const size_t n = std::min(msg.size(), static_cast<size_t>(cap - 1));
    std::memcpy(buf, msg.data(), n);
    buf[n] = '\0';
}

GUID CodecIdToMfSubtype(int32_t codec_id) {
    switch (codec_id) {
        case HW_CODEC_H264: return MFVideoFormat_H264;
        case HW_CODEC_HEVC: return MFVideoFormat_HEVC;
        case HW_CODEC_AV1:  return kMfVideoFormatAv1;
        default:            return GUID_NULL;
    }
}

GUID CodecIdToNvEncGuid(int32_t codec_id) {
    switch (codec_id) {
        case HW_CODEC_H264: return NV_ENC_CODEC_H264_GUID;
        case HW_CODEC_HEVC: return NV_ENC_CODEC_HEVC_GUID;
        case HW_CODEC_AV1:  return NV_ENC_CODEC_AV1_GUID;
        default:            return GUID_NULL;
    }
}

using PFN_NvEncodeAPICreateInstance = NVENCSTATUS(NVENCAPI*)(NV_ENCODE_API_FUNCTION_LIST*);
using PFN_NvEncodeAPIGetMaxSupportedVersion = NVENCSTATUS(NVENCAPI*)(uint32_t*);
using PFN_MFTEnum2 = HRESULT(WINAPI*)(
    GUID guidCategory,
    UINT32 Flags,
    const MFT_REGISTER_TYPE_INFO* pInputType,
    const MFT_REGISTER_TYPE_INFO* pOutputType,
    IMFAttributes* pAttributes,
    IMFActivate*** pppMFTActivate,
    UINT32* pnumMFTActivate);
// MFT_ENUM_ADAPTER_LUID {1D39518C-E220-4DA8-A07F-BA172552D6B1}
static const GUID kMftEnumAdapterLuid = {
    0x1D39518C, 0xE220, 0x4DA8, {0xA0, 0x7F, 0xBA, 0x17, 0x25, 0x52, 0xD6, 0xB1}
};

// WDK/NT ABI structs for gdi32!D3DKMTOpenSyncObjectNtHandleFromName so D3D11 can open
// named cross-process ID3D11Fence handles (ID3D11Device1::OpenSharedResourceByName only
// accepts ID3D11Resource textures/buffers and always fails for ID3D11Fence).
struct NtUnicodeString {
    USHORT Length;
    USHORT MaximumLength;
    PWSTR Buffer;
};
struct NtObjectAttributes {
    ULONG Length;
    HANDLE RootDirectory;
    NtUnicodeString* ObjectName;
    ULONG Attributes;
    PVOID SecurityDescriptor;
    PVOID SecurityQualityOfService;
};
struct D3dKmtOpenSyncObjectNtHandleFromName {
    DWORD dwDesiredAccess;
    NtObjectAttributes* pObjAttrib;
    HANDLE hNtHandle;
};
using PFN_D3DKMTOpenSyncObjectNtHandleFromName = LONG(WINAPI*)(D3dKmtOpenSyncObjectNtHandleFromName*);
static_assert(sizeof(D3dKmtOpenSyncObjectNtHandleFromName) == (sizeof(void*) == 8 ? 24 : 12));
constexpr DWORD kD3dddiSyncObjectWait      = 0x1u;
constexpr DWORD kD3dddiSyncObjectSignal    = 0x2u;
constexpr DWORD kD3dddiSyncObjectAllAccess = STANDARD_RIGHTS_REQUIRED | SYNCHRONIZE | kD3dddiSyncObjectWait | kD3dddiSyncObjectSignal;
constexpr ULONG kNtObjCaseInsensitive      = 0x00000040u;
constexpr LONG  kNtStatusObjectNameNotFound = static_cast<LONG>(0xC0000034L);

void SetCodecApiBool(ICodecAPI* api, const GUID& prop, bool value) {
    if (!api) return;
    VARIANT v;
    VariantInit(&v);
    v.vt = VT_BOOL;
    v.boolVal = value ? VARIANT_TRUE : VARIANT_FALSE;
    api->SetValue(&prop, &v);
}

void SetCodecApiUi4(ICodecAPI* api, const GUID& prop, uint32_t value) {
    if (!api) return;
    VARIANT v;
    VariantInit(&v);
    v.vt = VT_UI4;
    v.ulVal = value;
    api->SetValue(&prop, &v);
}

struct CachedSharedTex {
    ComPtr<ID3D11Texture2D> tex;
    ComPtr<ID3D11ShaderResourceView> srv;
    ComPtr<IDXGIKeyedMutex> km;
    uint32_t w = 0;
    uint32_t h = 0;
};

} // namespace

struct HwEncoderDevice {
    bool com_inited = false;
    bool mf_started = false;
    ComPtr<ID3D11Device> d3d;
    ComPtr<ID3D11Device5> d3d5;
    ComPtr<ID3D11DeviceContext> ctx;
    ComPtr<ID3D11DeviceContext4> ctx4;
    ComPtr<ID3D11VideoDevice> video_dev;
    ComPtr<ID3D11VideoContext> video_ctx;
    pyrolinkvr::hwcodec::D3D11YuvShaderConverter yuv_shader;
    ComPtr<IMFDXGIDeviceManager> dxgi_mgr;
    UINT reset_token = 0;
    std::string adapter_name;
    UINT adapter_vendor_id = 0;
    UINT adapter_device_id = 0;
    LUID adapter_luid{};
    std::mutex d3d_mutex;

    // Direct NVENC API (loaded dynamically from System32\nvEncodeAPI64.dll on NVIDIA GPUs).
    HMODULE nvenc_dll = nullptr;
    NV_ENCODE_API_FUNCTION_LIST nvenc_fn{};
    bool nvenc_ok = false;

    // Direct AMD AMF API (loaded dynamically from amfrt64.dll on Radeon GPUs when built with AMF SDK).
    pyrolinkvr::hwcodec::AmfDevice amf_dev;
    bool amf_ok = false;

    std::unordered_map<std::wstring, CachedSharedTex> shared_cache;
    ComPtr<ID3D11Fence> fence;
    std::wstring fence_name;
    std::string fence_diag;
    uint64_t last_fence_retry_ms = 0;
    HANDLE fence_wait_event = nullptr;
    ComPtr<ID3D11Fence> warp_fence;
    HANDLE warp_fence_event = nullptr;
    uint64_t warp_fence_seq = 0;
    HANDLE power_request = INVALID_HANDLE_VALUE;
};

struct HwEncoderInstance {
    HwEncoderDevice* dev = nullptr;
    int32_t codec_id = HW_CODEC_H264;
    int32_t width = 0;
    int32_t height = 0;
    int32_t fps = 90;
    int32_t mft_fps = 60;
    int32_t bitrate_bps = 50'000'000;
    bool is_focus = true;
    bool ten_bit = false;
    bool can_invalidate_refs = false;
    bool qp_map_enabled = false;
    uint32_t qp_block_size = 32u;
    uint32_t dpb_frames = 1u;
    uint64_t last_idr_frame_idx = 0;
    uint32_t periodic_idr_interval_frames = 0u;
    std::vector<int8_t> qp_delta_map;
    uint64_t last_reconfig_ms = 0;
    std::string backend_info;
    bool is_async = false;
    bool streaming_started = false;
    int pending_need_input = 0;
    std::atomic<bool> force_keyframe{true};
    std::atomic<float> pre_encode_cas_strength{0.0f};
    std::atomic<bool> hybrid_mask_ham{false};
    std::atomic<bool> hybrid_mask_core{false};
    std::atomic<float> hybrid_core_x0{0.0f};
    std::atomic<float> hybrid_core_y0{0.0f};
    std::atomic<float> hybrid_core_x1{0.0f};
    std::atomic<float> hybrid_core_y1{0.0f};
    int64_t frame_index = 0;

    ComPtr<IMFTransform> mft;
    ComPtr<IMFMediaEventGenerator> ev_gen;
    ComPtr<ICodecAPI> codec_api;

    static constexpr int kHwSlots = 2;

    // Direct NVENC per-view session (used on NVIDIA GPUs for ~1.5-2.5ms encode & exact CBR).
    bool use_nvenc = false;
    bool nvenc_async_mode = false;
    void* nvenc_session = nullptr;
    NV_ENC_INITIALIZE_PARAMS nvenc_init_params{};
    NV_ENC_CONFIG nvenc_config{};
    NV_ENC_REGISTERED_PTR nvenc_reg = nullptr;
    NV_ENC_OUTPUT_PTR nvenc_bitstream = nullptr;
    NV_ENC_REGISTERED_PTR nvenc_reg_slots[kHwSlots]{};
    NV_ENC_OUTPUT_PTR nvenc_bitstream_slots[kHwSlots]{};
    NV_ENC_INPUT_PTR nvenc_mapped_slots[kHwSlots]{};
    HANDLE nvenc_event_slots[kHwSlots]{};
    bool nvenc_slot_in_flight[kHwSlots]{};
    int64_t nvenc_slot_submit_qpc[kHwSlots]{};
    uint64_t warp_slot_fence_val[kHwSlots]{};

    // Direct AMD AMF per-view session (bypasses async Media Foundation MFT on Radeon GPUs).
    bool use_amf = false;
    pyrolinkvr::hwcodec::AmfEncoderSession amf_enc;

    // GPU BGRA -> NV12 color-converter + crop/scaler (2-slot ping-pong for decoupled async encode)
    ComPtr<ID3D11VideoProcessorEnumerator> vp_enum;
    ComPtr<ID3D11VideoProcessor> vp;
    ComPtr<ID3D11Texture2D> nv12_tex;
    ComPtr<ID3D11RenderTargetView> yuv_rtv_y;
    ComPtr<ID3D11RenderTargetView> yuv_rtv_uv;
    ComPtr<ID3D11Texture2D> nv12_tex_slots[kHwSlots];
    ComPtr<ID3D11RenderTargetView> yuv_rtv_y_slots[kHwSlots];
    ComPtr<ID3D11RenderTargetView> yuv_rtv_uv_slots[kHwSlots];
    ComPtr<ID3D11VideoProcessorOutputView> vp_out;
    uint32_t vp_src_w = 0;
    uint32_t vp_src_h = 0;

    // CPU BGRA upload texture (fallback path)
    ComPtr<ID3D11Texture2D> cpu_bgra_tex;
    ComPtr<ID3D11ShaderResourceView> cpu_bgra_srv;
    ComPtr<ID3D11VideoProcessorInputView> cpu_vp_in;
    uint32_t cpu_w = 0;
    uint32_t cpu_h = 0;

    ComPtr<IMFSample> output_sample;
    ComPtr<IMFMediaBuffer> output_buf;
    DWORD out_buf_size = 0;
    bool mft_provides_samples = false;

    std::mutex encode_mutex;
};

static bool EnsureVideoProcessor(HwEncoderInstance* enc, uint32_t src_w, uint32_t src_h) {
    if (enc->vp && enc->vp_src_w == src_w && enc->vp_src_h == src_h) return true;
    enc->vp.Reset();
    enc->vp_enum.Reset();
    enc->vp_out.Reset();

    D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
    desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    desc.InputWidth = src_w;
    desc.InputHeight = src_h;
    desc.OutputWidth = static_cast<UINT>(enc->width);
    desc.OutputHeight = static_cast<UINT>(enc->height);
    desc.InputFrameRate = {static_cast<UINT>(enc->fps), 1};
    desc.OutputFrameRate = {static_cast<UINT>(enc->fps), 1};

    // Prefer PLAYBACK_NORMAL for low-latency 4-view VR conversion on single-NVENC GPUs
    // (avoids OPTIMAL_QUALITY shader stalls while keeping full-range BT.709 via VideoContext1).
    const D3D11_VIDEO_USAGE usages[3] = {
        D3D11_VIDEO_USAGE_PLAYBACK_NORMAL,
        D3D11_VIDEO_USAGE_OPTIMAL_SPEED,
        D3D11_VIDEO_USAGE_OPTIMAL_QUALITY,
    };
    HRESULT hr = E_FAIL;
    for (D3D11_VIDEO_USAGE u : usages) {
        desc.Usage = u;
        enc->vp_enum.Reset();
        enc->vp.Reset();
        hr = enc->dev->video_dev->CreateVideoProcessorEnumerator(&desc, &enc->vp_enum);
        if (SUCCEEDED(hr)) {
            hr = enc->dev->video_dev->CreateVideoProcessor(enc->vp_enum.Get(), 0, &enc->vp);
            if (SUCCEEDED(hr)) break;
        }
    }
    if (FAILED(hr) || !enc->vp || !enc->vp_enum) return false;

    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
    ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    ovd.Texture2D.MipSlice = 0;
    hr = enc->dev->video_dev->CreateVideoProcessorOutputView(
        enc->nv12_tex.Get(), enc->vp_enum.Get(), &ovd, &enc->vp_out);
    if (FAILED(hr)) return false;

    // Disable driver auto-processing/sharpening filters that add artificial noise before encode.
    enc->dev->video_ctx->VideoProcessorSetStreamAutoProcessingMode(enc->vp.Get(), 0, FALSE);

    // Explicit DXGI 1.1+ full-range BT.709 color space via ID3D11VideoContext1 so drivers never
    // silently clamp NV12 output to studio 16..235 (which washes out darks in yuv2rgb.frag).
    ComPtr<ID3D11VideoContext1> video_ctx1;
    if (SUCCEEDED(enc->dev->video_ctx.As(&video_ctx1)) && video_ctx1) {
        video_ctx1->VideoProcessorSetStreamColorSpace1(
            enc->vp.Get(), 0, DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
        video_ctx1->VideoProcessorSetOutputColorSpace1(
            enc->vp.Get(), DXGI_COLOR_SPACE_YCBCR_FULL_G22_LEFT_P709);
    } else {
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE in_cs{};
        in_cs.Usage = 0;
        in_cs.RGB_Range = 0; // Full 0..255 sRGB
        in_cs.YCbCr_Matrix = 1; // BT.709
        in_cs.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255;
        enc->dev->video_ctx->VideoProcessorSetStreamColorSpace(enc->vp.Get(), 0, &in_cs);

        D3D11_VIDEO_PROCESSOR_COLOR_SPACE out_cs{};
        out_cs.Usage = 0;
        out_cs.RGB_Range = 0;
        out_cs.YCbCr_Matrix = 1; // BT.709
        out_cs.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255;
        enc->dev->video_ctx->VideoProcessorSetOutputColorSpace(enc->vp.Get(), &out_cs);
    }

    enc->vp_src_w = src_w;
    enc->vp_src_h = src_h;
    return true;
}

static uint32_t ComputeNvEncVbvBits(uint32_t bps, int32_t fps, bool is_focus = true) {
    return pyrolinkvr::hwcodec::ComputeNvEncVbvBits(bps, fps, is_focus);
}

static bool ShouldReconfigureBitrate(int32_t current_bps,
                                     int32_t target_bps,
                                     uint64_t now_ms,
                                     uint64_t last_reconfig_ms) {
    if (target_bps <= 0) return false;
    const int32_t clamped = std::clamp(target_bps, 2'000'000, 1'000'000'000);
    const int32_t delta = std::abs(clamped - current_bps);
    if (delta == 0) return false;
    const int64_t ref_bps = std::max<int64_t>(current_bps, 1'000'000);
    const uint64_t elapsed_ms = (now_ms >= last_reconfig_ms) ? (now_ms - last_reconfig_ms) : 0ULL;
    // Fast-path large ABR drops (>= 25% change) after 80 ms cooldown.
    if (int64_t(delta) * 100LL >= ref_bps * 25LL && elapsed_ms >= 80ULL) {
        return true;
    }
    // Steady-state bitrate adjustments: require >= 10% relative delta (>= 1.5 Mbps) + 250 ms cooldown
    // so nvEncReconfigureEncoder never stalls the pipeline or resets VBV on per-frame jitter.
    if (delta >= 1'500'000 && int64_t(delta) * 100LL >= ref_bps * 10LL && elapsed_ms >= 250ULL) {
        return true;
    }
    return false;
}

static int32_t RunNvEncEncode(
    HwEncoderInstance* enc,
    int32_t target_bitrate_bps,
    uint8_t* out_buf,
    int32_t out_cap,
    int32_t* out_is_keyframe) {
    if (out_is_keyframe) *out_is_keyframe = 0;
    if (!enc || !enc->dev || !enc->nvenc_session || !enc->nvenc_reg || !enc->nvenc_bitstream || !out_buf || out_cap <= 0)
        return -1;
    auto& fn = enc->dev->nvenc_fn;

    const uint64_t now_ms = GetTickCount64();
    if (ShouldReconfigureBitrate(enc->bitrate_bps, target_bitrate_bps, now_ms, enc->last_reconfig_ms)) {
        enc->bitrate_bps = std::clamp(target_bitrate_bps, 2'000'000, 1'000'000'000);
        enc->last_reconfig_ms = now_ms;
        const uint32_t bps = static_cast<uint32_t>(enc->bitrate_bps);
        const uint32_t vbv = ComputeNvEncVbvBits(bps, enc->fps, enc->is_focus);
        enc->nvenc_config.rcParams.averageBitRate = bps;
        enc->nvenc_config.rcParams.maxBitRate = bps;
        enc->nvenc_config.rcParams.vbvBufferSize = vbv;
        enc->nvenc_config.rcParams.vbvInitialDelay = vbv / 2u;
        NV_ENC_RECONFIGURE_PARAMS rp{};
        rp.version = NV_ENC_RECONFIGURE_PARAMS_VER;
        rp.reInitEncodeParams = enc->nvenc_init_params;
        rp.reInitEncodeParams.encodeConfig = &enc->nvenc_config;
        fn.nvEncReconfigureEncoder(enc->nvenc_session, &rp);
    }

    NV_ENC_MAP_INPUT_RESOURCE map_res{};
    map_res.version = NV_ENC_MAP_INPUT_RESOURCE_VER;
    map_res.registeredResource = enc->nvenc_reg;
    if (fn.nvEncMapInputResource(enc->nvenc_session, &map_res) != NV_ENC_SUCCESS) {
        return -30;
    }

    const uint64_t next_idx = static_cast<uint64_t>(std::max<int64_t>(0, enc->frame_index));
    const bool periodic_idr = pyrolinkvr::hwcodec::ShouldTriggerPeriodicIdr(
        next_idx, enc->last_idr_frame_idx, enc->periodic_idr_interval_frames);
    const bool want_idr = enc->force_keyframe.exchange(false, std::memory_order_acq_rel) ||
                          (enc->frame_index == 0) || periodic_idr;
    NV_ENC_PIC_PARAMS pic{};
    pic.version = NV_ENC_PIC_PARAMS_VER;
    pic.inputWidth = static_cast<uint32_t>(enc->width);
    pic.inputHeight = static_cast<uint32_t>(enc->height);
    pic.inputPitch = static_cast<uint32_t>(enc->width);
    pic.inputBuffer = map_res.mappedResource;
    pic.outputBitstream = enc->nvenc_bitstream;
    pic.bufferFmt = map_res.mappedBufferFmt;
    pic.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
    pic.frameIdx = static_cast<uint32_t>(enc->frame_index++);
    pic.inputTimeStamp = static_cast<uint64_t>(pic.frameIdx);
    pic.inputDuration = 1;
    if (enc->nvenc_async_mode && enc->nvenc_event_slots[0]) {
        ResetEvent(enc->nvenc_event_slots[0]);
        pic.completionEvent = enc->nvenc_event_slots[0];
    }
    if (want_idr) {
        pic.encodePicFlags = NV_ENC_PIC_FLAG_FORCEIDR | NV_ENC_PIC_FLAG_OUTPUT_SPSPPS;
        enc->last_idr_frame_idx = static_cast<uint64_t>(pic.frameIdx);
    }
    if (enc->qp_map_enabled && !enc->qp_delta_map.empty()) {
        pic.qpDeltaMap = enc->qp_delta_map.data();
        pic.qpDeltaMapSize = static_cast<uint32_t>(enc->qp_delta_map.size());
    }

    NVENCSTATUS st = fn.nvEncEncodePicture(enc->nvenc_session, &pic);
    if (st != NV_ENC_SUCCESS) {
        fn.nvEncUnmapInputResource(enc->nvenc_session, map_res.mappedResource);
        return (st == NV_ENC_ERR_NEED_MORE_INPUT) ? 0 : -31;
    }
    if (enc->nvenc_async_mode && enc->nvenc_event_slots[0]) {
        WaitForSingleObject(enc->nvenc_event_slots[0], 200);
    }

    NV_ENC_LOCK_BITSTREAM lb{};
    lb.version = NV_ENC_LOCK_BITSTREAM_VER;
    lb.outputBitstream = enc->nvenc_bitstream;
    if (fn.nvEncLockBitstream(enc->nvenc_session, &lb) != NV_ENC_SUCCESS) {
        fn.nvEncUnmapInputResource(enc->nvenc_session, map_res.mappedResource);
        return -32;
    }

    int32_t copied = 0;
    if (lb.pictureType == NV_ENC_PIC_TYPE_IDR || lb.pictureType == NV_ENC_PIC_TYPE_I) {
        if (out_is_keyframe) *out_is_keyframe = 1;
    }
    if (lb.bitstreamSizeInBytes > 0) {
        if (static_cast<int32_t>(lb.bitstreamSizeInBytes) <= out_cap) {
            std::memcpy(out_buf, lb.bitstreamBufferPtr, lb.bitstreamSizeInBytes);
            copied = static_cast<int32_t>(lb.bitstreamSizeInBytes);
        } else {
            copied = -7;
        }
    }

    fn.nvEncUnlockBitstream(enc->nvenc_session, enc->nvenc_bitstream);
    fn.nvEncUnmapInputResource(enc->nvenc_session, map_res.mappedResource);
    return copied;
}

static int32_t RunAmfEncode(
    HwEncoderInstance* enc,
    int32_t target_bitrate_bps,
    uint8_t* out_buf,
    int32_t out_cap,
    int32_t* out_is_keyframe) {
    if (out_is_keyframe) *out_is_keyframe = 0;
    if (!enc || !enc->use_amf || !enc->amf_enc.is_ready() || !enc->nv12_tex || !out_buf || out_cap <= 0)
        return -1;
    const uint64_t now_ms = GetTickCount64();
    if (ShouldReconfigureBitrate(enc->bitrate_bps, target_bitrate_bps, now_ms, enc->last_reconfig_ms)) {
        enc->bitrate_bps = std::clamp(target_bitrate_bps, 2'000'000, 1'000'000'000);
        enc->last_reconfig_ms = now_ms;
        enc->amf_enc.UpdateBitrate(enc->bitrate_bps);
    }
    const uint64_t next_idx = static_cast<uint64_t>(std::max<int64_t>(0, enc->frame_index));
    const bool periodic_idr = pyrolinkvr::hwcodec::ShouldTriggerPeriodicIdr(
        next_idx, enc->last_idr_frame_idx, enc->periodic_idr_interval_frames);
    const bool want_idr = enc->force_keyframe.exchange(false, std::memory_order_acq_rel) ||
                          (enc->frame_index == 0) || periodic_idr;
    if (want_idr) {
        enc->last_idr_frame_idx = next_idx;
    }
    enc->frame_index++;
    return enc->amf_enc.EncodeTexture(enc->nv12_tex.Get(), want_idr, out_buf, out_cap, out_is_keyframe);
}

static int32_t RunMftEncode(
    HwEncoderInstance* enc,
    int32_t target_bitrate_bps,
    uint8_t* out_buf,
    int32_t out_cap,
    int32_t* out_is_keyframe) {
    if (enc && enc->use_nvenc) {
        return RunNvEncEncode(enc, target_bitrate_bps, out_buf, out_cap, out_is_keyframe);
    }
    if (enc && enc->use_amf) {
        return RunAmfEncode(enc, target_bitrate_bps, out_buf, out_cap, out_is_keyframe);
    }
    if (out_is_keyframe) *out_is_keyframe = 0;
    if (!enc || !enc->mft || !enc->nv12_tex || !out_buf || out_cap <= 0) return -1;

    const uint64_t now_ms = GetTickCount64();
    if (ShouldReconfigureBitrate(enc->bitrate_bps, target_bitrate_bps, now_ms, enc->last_reconfig_ms)) {
        enc->bitrate_bps = std::clamp(target_bitrate_bps, 2'000'000, 1'000'000'000);
        enc->last_reconfig_ms = now_ms;
        const int64_t scaled_bps = std::clamp<int64_t>(
            (int64_t(target_bitrate_bps) * enc->mft_fps) / std::max(1, enc->fps),
            1'000'000LL, 1'000'000'000LL);
        SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncCommonMeanBitRate, static_cast<uint32_t>(scaled_bps));
        SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncCommonMaxBitRate,
                       static_cast<uint32_t>(std::min<int64_t>(scaled_bps * 115 / 100, 1'500'000'000LL)));
    }

    const uint64_t next_idx = static_cast<uint64_t>(std::max<int64_t>(0, enc->frame_index));
    const bool periodic_idr = pyrolinkvr::hwcodec::ShouldTriggerPeriodicIdr(
        next_idx, enc->last_idr_frame_idx, enc->periodic_idr_interval_frames);
    const bool want_idr = enc->force_keyframe.exchange(false, std::memory_order_acq_rel) ||
                          (enc->frame_index == 0) || periodic_idr;
    if (want_idr) {
        SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncVideoForceKeyFrame, 1);
        enc->last_idr_frame_idx = next_idx;
    }

    ComPtr<IMFMediaBuffer> in_buf;
    HRESULT hr = MFCreateDXGISurfaceBuffer(
        __uuidof(ID3D11Texture2D), enc->nv12_tex.Get(), 0, FALSE, &in_buf);
    if (FAILED(hr)) return -2;

    ComPtr<IMF2DBuffer> buf2d;
    if (SUCCEEDED(in_buf.As(&buf2d))) {
        DWORD len = 0;
        if (SUCCEEDED(buf2d->GetContiguousLength(&len))) {
            in_buf->SetCurrentLength(len);
        }
    }

    ComPtr<IMFSample> in_sample;
    hr = MFCreateSample(&in_sample);
    if (FAILED(hr)) return -3;
    in_sample->AddBuffer(in_buf.Get());

    const int64_t dur_100ns = 10'000'000LL / std::max(1, enc->mft_fps);
    const int64_t pts_100ns = enc->frame_index * dur_100ns;
    enc->frame_index++;
    in_sample->SetSampleTime(pts_100ns);
    in_sample->SetSampleDuration(dur_100ns);

    if (!enc->streaming_started) {
        enc->mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        enc->mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        enc->streaming_started = true;
    }

    if (enc->is_async && enc->ev_gen) {
        // Feed sample on METransformNeedInput (or immediately if a prior NeedInput was queued),
        // then wait up to 40 ms using MF_EVENT_FLAG_NO_WAIT so a stalled MFT can never hang the streamer.
        bool fed = false;
        if (enc->pending_need_input > 0) {
            hr = enc->mft->ProcessInput(0, in_sample.Get(), 0);
            if (FAILED(hr)) return -5;
            enc->pending_need_input--;
            fed = true;
        }
        // Allow generous initial-frame warmup (250 ms) for Intel QSV / HW MFT pipeline bring-up
        // and 60 ms steady state. Poll with Sleep(1) and bound by wall time + actual event count
        // (a 120-iter Sleep(0) loop spun out in ~0.12 ms on idle CPUs and falsely returned -8).
        const ULONGLONG wait_budget_ms = (enc->frame_index <= 3) ? 250ULL : 60ULL;
        const ULONGLONG deadline_ms = GetTickCount64() + wait_budget_ms;
        int handled_events = 0;
        while (handled_events < 256) {
            ComPtr<IMFMediaEvent> ev;
            hr = enc->ev_gen->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
            if (hr == MF_E_NO_EVENTS_AVAILABLE) {
                if (GetTickCount64() >= deadline_ms) return fed ? 0 : -9;
                Sleep(1);
                continue;
            }
            if (FAILED(hr) || !ev) return -4;
            ++handled_events;
            MediaEventType mt = MEUnknown;
            ev->GetType(&mt);
            if (mt == METransformNeedInput) {
                if (!fed) {
                    hr = enc->mft->ProcessInput(0, in_sample.Get(), 0);
                    if (FAILED(hr)) return -5;
                    fed = true;
                } else {
                    enc->pending_need_input++;
                    return 0; // MFT is priming pipeline; needs one more input before emitting output.
                }
            } else if (mt == METransformHaveOutput) {
                MFT_OUTPUT_DATA_BUFFER odb{};
                odb.dwStreamID = 0;
                if (!enc->mft_provides_samples) {
                    enc->output_buf->SetCurrentLength(0);
                    odb.pSample = enc->output_sample.Get();
                }
                DWORD status = 0;
                hr = enc->mft->ProcessOutput(0, 1, &odb, &status);
                if (odb.pEvents) odb.pEvents->Release();
                if (FAILED(hr)) return -6;

                IMFSample* out_s = odb.pSample;
                int32_t copied = 0;
                if (out_s) {
                    UINT32 clean = 0;
                    if (SUCCEEDED(out_s->GetUINT32(MFSampleExtension_CleanPoint, &clean)) && clean != 0) {
                        if (out_is_keyframe) *out_is_keyframe = 1;
                    }
                    ComPtr<IMFMediaBuffer> contig;
                    if (SUCCEEDED(out_s->ConvertToContiguousBuffer(&contig))) {
                        BYTE* ptr = nullptr;
                        DWORD cur_len = 0;
                        if (SUCCEEDED(contig->Lock(&ptr, nullptr, &cur_len))) {
                            if (static_cast<int32_t>(cur_len) <= out_cap) {
                                std::memcpy(out_buf, ptr, cur_len);
                                copied = static_cast<int32_t>(cur_len);
                            } else {
                                copied = -7;
                            }
                            contig->Unlock();
                        }
                    }
                    if (enc->mft_provides_samples) {
                        out_s->Release();
                    }
                }
                if (fed) return copied;
            }
        }
        return -8;
    } else {
        hr = enc->mft->ProcessInput(0, in_sample.Get(), 0);
        if (FAILED(hr)) return -5;

        MFT_OUTPUT_DATA_BUFFER odb{};
        odb.dwStreamID = 0;
        if (!enc->mft_provides_samples) {
            enc->output_buf->SetCurrentLength(0);
            odb.pSample = enc->output_sample.Get();
        }
        DWORD status = 0;
        hr = enc->mft->ProcessOutput(0, 1, &odb, &status);
        if (odb.pEvents) odb.pEvents->Release();
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return 0;
        if (FAILED(hr)) return -6;

        IMFSample* out_s = odb.pSample;
        int32_t copied = 0;
        if (out_s) {
            UINT32 clean = 0;
            if (SUCCEEDED(out_s->GetUINT32(MFSampleExtension_CleanPoint, &clean)) && clean != 0) {
                if (out_is_keyframe) *out_is_keyframe = 1;
            }
            ComPtr<IMFMediaBuffer> contig;
            if (SUCCEEDED(out_s->ConvertToContiguousBuffer(&contig))) {
                BYTE* ptr = nullptr;
                DWORD cur_len = 0;
                if (SUCCEEDED(contig->Lock(&ptr, nullptr, &cur_len))) {
                    if (static_cast<int32_t>(cur_len) <= out_cap) {
                        std::memcpy(out_buf, ptr, cur_len);
                        copied = static_cast<int32_t>(cur_len);
                    } else {
                        copied = -7;
                    }
                    contig->Unlock();
                }
            }
            if (enc->mft_provides_samples) {
                out_s->Release();
            }
        }
        return copied;
    }
}

HWCODEC_API HwEncoderDevice* hwenc_create_device(char* err_buf, int32_t err_cap) {
    return hwenc_create_device_for_luid(nullptr, err_buf, err_cap);
}

HWCODEC_API HwEncoderDevice* hwenc_create_device_for_luid(const uint8_t* target_luid_8b, char* err_buf, int32_t err_cap) {
    auto* dev = new HwEncoderDevice();
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (SUCCEEDED(hr)) dev->com_inited = true;

    hr = MFStartup(MF_VERSION, MFSTARTUP_LITE);
    if (FAILED(hr)) {
        WriteErr(err_buf, err_cap, "MFStartup failed");
        hwenc_destroy_device(dev);
        return nullptr;
    }
    dev->mf_started = true;

    UINT flags = D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    const D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
    D3D_FEATURE_LEVEL obtained{};

    // Enumerate DXGI hardware adapters and prefer discrete NVIDIA/AMD/Arc GPUs over iGPUs
    // (e.g. Intel UHD 770 + RTX 3080), while skipping software/WARP adapters (GitHub Actions).
    // Optional PYROLINKVR_HWENC_ADAPTER=<index|substring> lets developers force a specific GPU.
    char adapter_env[128]{};
    const DWORD adapter_env_len = GetEnvironmentVariableA("PYROLINKVR_HWENC_ADAPTER", adapter_env, sizeof(adapter_env));
    std::string adapter_filter = (adapter_env_len > 0 && adapter_env_len < sizeof(adapter_env)) ? std::string(adapter_env) : std::string();
    auto to_lower_ascii = [](std::string s) {
        for (char& c : s) {
            if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
        }
        return s;
    };
    const std::string filter_lower = to_lower_ascii(adapter_filter);
    int forced_index = -1;
    if (!filter_lower.empty()) {
        bool all_digits = true;
        for (char c : filter_lower) {
            if (c < '0' || c > '9') { all_digits = false; break; }
        }
        if (all_digits) forced_index = std::atoi(filter_lower.c_str());
    }

    struct AdapterCandidate {
        ComPtr<IDXGIAdapter1> adapter;
        int score = -1;
        UINT index = 0;
    };
    std::vector<AdapterCandidate> candidates;
    ComPtr<IDXGIFactory1> dxgi_factory;
    if (SUCCEEDED(CreateDXGIFactory1(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(dxgi_factory.GetAddressOf()))) && dxgi_factory) {
        for (UINT idx = 0;; ++idx) {
            ComPtr<IDXGIAdapter1> cand;
            if (dxgi_factory->EnumAdapters1(idx, &cand) == DXGI_ERROR_NOT_FOUND) break;
            if (!cand) continue;
            DXGI_ADAPTER_DESC1 desc1{};
            if (FAILED(cand->GetDesc1(&desc1))) continue;
            const bool is_sw = (desc1.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0u;
            int score = pyrolinkvr::hwcodec::ScoreDxgiEncoderAdapter(
                desc1.VendorId, static_cast<uint64_t>(desc1.DedicatedVideoMemory), is_sw);
            if (score < 0) continue;
            if (target_luid_8b != nullptr && filter_lower.empty() &&
                std::memcmp(&desc1.AdapterLuid, target_luid_8b, 8) == 0) {
                score += 20000;
            }
            if (!filter_lower.empty()) {
                if (forced_index >= 0) {
                    if (static_cast<int>(idx) == forced_index) score += 10000;
                } else {
                    char utf8[256]{};
                    WideCharToMultiByte(CP_UTF8, 0, desc1.Description, -1, utf8, sizeof(utf8), nullptr, nullptr);
                    if (to_lower_ascii(utf8).find(filter_lower) != std::string::npos) score += 10000;
                }
            }
            candidates.push_back({cand, score, idx});
        }
    }
    std::sort(candidates.begin(), candidates.end(), [](const AdapterCandidate& a, const AdapterCandidate& b) {
        return (a.score != b.score) ? (a.score > b.score) : (a.index < b.index);
    });

    hr = E_FAIL;
    for (const auto& c : candidates) {
        dev->d3d.Reset();
        dev->ctx.Reset();
        hr = D3D11CreateDevice(
            c.adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, flags,
            levels, 2, D3D11_SDK_VERSION,
            &dev->d3d, &obtained, &dev->ctx);
        if (SUCCEEDED(hr) && dev->d3d && dev->ctx) break;
    }
    if (FAILED(hr) || !dev->d3d || !dev->ctx) {
        WriteErr(err_buf, err_cap, candidates.empty()
            ? "No hardware DXGI GPU adapter available"
            : "D3D11CreateDevice(VIDEO_SUPPORT) failed on all hardware adapters");
        hwenc_destroy_device(dev);
        return nullptr;
    }

    ComPtr<ID3D10Multithread> mt;
    if (SUCCEEDED(dev->d3d.As(&mt))) {
        mt->SetMultithreadProtected(TRUE);
    }

    dev->d3d.As(&dev->d3d5);
    dev->ctx.As(&dev->ctx4);
    dev->fence_wait_event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    dev->warp_fence_event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (dev->d3d5) {
        dev->d3d5->CreateFence(0, D3D11_FENCE_FLAG_NONE, __uuidof(ID3D11Fence),
                               reinterpret_cast<void**>(dev->warp_fence.GetAddressOf()));
    }
    dev->yuv_shader.Init(dev->d3d.Get());

    if (FAILED(dev->d3d.As(&dev->video_dev)) || FAILED(dev->ctx.As(&dev->video_ctx))) {
        WriteErr(err_buf, err_cap, "ID3D11VideoDevice/Context unavailable");
        hwenc_destroy_device(dev);
        return nullptr;
    }

    hr = MFCreateDXGIDeviceManager(&dev->reset_token, &dev->dxgi_mgr);
    if (FAILED(hr) || FAILED(dev->dxgi_mgr->ResetDevice(dev->d3d.Get(), dev->reset_token))) {
        WriteErr(err_buf, err_cap, "MFCreateDXGIDeviceManager failed");
        hwenc_destroy_device(dev);
        return nullptr;
    }

    ComPtr<IDXGIDevice> dxgi_dev;
    if (SUCCEEDED(dev->d3d.As(&dxgi_dev))) {
        // Prioritize warp + NVENC GPU work over background game frames on WDDM and
        // cap DXGI frame latency to 1 so WDDM never queues stale warp frames.
        dxgi_dev->SetGPUThreadPriority(7);
        ComPtr<IDXGIDevice1> dxgi_dev1;
        if (SUCCEEDED(dxgi_dev.As(&dxgi_dev1))) {
            dxgi_dev1->SetMaximumFrameLatency(1);
        }
        ComPtr<IDXGIAdapter> adapter;
        if (SUCCEEDED(dxgi_dev->GetAdapter(&adapter))) {
            DXGI_ADAPTER_DESC desc{};
            if (SUCCEEDED(adapter->GetDesc(&desc))) {
                char utf8[256]{};
                WideCharToMultiByte(CP_UTF8, 0, desc.Description, -1, utf8, sizeof(utf8), nullptr, nullptr);
                dev->adapter_name = utf8;
                dev->adapter_vendor_id = desc.VendorId;
                dev->adapter_device_id = desc.DeviceId;
                dev->adapter_luid = desc.AdapterLuid;
            }
        }
    }

    // Load Direct NVENC API on NVIDIA GPUs (vendor 0x10DE) for lowest latency and exact CBR.
    if (dev->adapter_vendor_id == 0x10DE) {
        dev->nvenc_dll = LoadLibraryW(L"nvEncodeAPI64.dll");
        if (dev->nvenc_dll) {
            auto create_inst = reinterpret_cast<PFN_NvEncodeAPICreateInstance>(
                GetProcAddress(dev->nvenc_dll, "NvEncodeAPICreateInstance"));
            if (create_inst) {
                dev->nvenc_fn = {};
                dev->nvenc_fn.version = NV_ENCODE_API_FUNCTION_LIST_VER;
                if (create_inst(&dev->nvenc_fn) == NV_ENC_SUCCESS &&
                    dev->nvenc_fn.nvEncOpenEncodeSessionEx != nullptr) {
                    dev->nvenc_ok = true;
                }
            }
            if (!dev->nvenc_ok) {
                FreeLibrary(dev->nvenc_dll);
                dev->nvenc_dll = nullptr;
            }
        }
    }

    // Load Direct AMD AMF runtime on Radeon GPUs (vendor 0x1002) when AMF SDK headers are compiled in.
    if (pyrolinkvr::hwcodec::IsAmdPciVendor(dev->adapter_vendor_id)) {
        dev->amf_ok = dev->amf_dev.Init(dev->d3d.Get());
    }
    // Keep Windows out of idle execution throttling while hardware VR encoding is active.
    REASON_CONTEXT rc{};
    rc.Version = POWER_REQUEST_CONTEXT_VERSION;
    rc.Flags = POWER_REQUEST_CONTEXT_SIMPLE_STRING;
    rc.Reason.SimpleReasonString = const_cast<wchar_t*>(L"PyrolinkVR hardware VR video streaming");
    dev->power_request = PowerCreateRequest(&rc);
    if (dev->power_request != INVALID_HANDLE_VALUE && dev->power_request != nullptr) {
        PowerSetRequest(dev->power_request, PowerRequestExecutionRequired);
    }
    return dev;
}

HWCODEC_API void hwenc_destroy_device(HwEncoderDevice* dev) {
    if (!dev) return;
    dev->amf_dev.Shutdown();
    dev->amf_ok = false;
    dev->yuv_shader.Release();
    dev->shared_cache.clear();
    dev->fence.Reset();
    dev->fence_name.clear();
    dev->fence_diag.clear();
    dev->warp_fence.Reset();
    if (dev->fence_wait_event) {
        CloseHandle(dev->fence_wait_event);
        dev->fence_wait_event = nullptr;
    }
    if (dev->warp_fence_event) {
        CloseHandle(dev->warp_fence_event);
        dev->warp_fence_event = nullptr;
    }
    if (dev->power_request != INVALID_HANDLE_VALUE && dev->power_request != nullptr) {
        PowerClearRequest(dev->power_request, PowerRequestExecutionRequired);
        CloseHandle(dev->power_request);
        dev->power_request = INVALID_HANDLE_VALUE;
    }
    dev->dxgi_mgr.Reset();
    dev->video_ctx.Reset();
    dev->video_dev.Reset();
    dev->ctx4.Reset();
    dev->ctx.Reset();
    dev->d3d5.Reset();
    dev->d3d.Reset();
    if (dev->nvenc_dll) {
        FreeLibrary(dev->nvenc_dll);
        dev->nvenc_dll = nullptr;
        dev->nvenc_ok = false;
    }
    if (dev->mf_started) MFShutdown();
    if (dev->com_inited) CoUninitialize();
    delete dev;
}

HWCODEC_API int32_t hwenc_get_adapter_name(HwEncoderDevice* dev, char* out_buf, int32_t out_cap) {
    if (!dev || !out_buf || out_cap <= 0) return 0;
    const size_t n = std::min(dev->adapter_name.size(), static_cast<size_t>(out_cap - 1));
    std::memcpy(out_buf, dev->adapter_name.data(), n);
    out_buf[n] = '\0';
    return static_cast<int32_t>(n);
}

HWCODEC_API int32_t hwenc_get_adapter_luid(HwEncoderDevice* dev, uint8_t* out_luid_8b) {
    if (!dev || !out_luid_8b) return 0;
    if (dev->adapter_luid.LowPart == 0 && dev->adapter_luid.HighPart == 0) return 0;
    std::memcpy(out_luid_8b, &dev->adapter_luid, 8);
    return 1;
}

HWCODEC_API int32_t hwenc_is_nvenc(HwEncoderDevice* dev) {
    return (dev && dev->nvenc_ok) ? 1 : 0;
}

HWCODEC_API int32_t hwenc_is_amf(HwEncoderDevice* dev) {
    return (dev && dev->amf_ok) ? 1 : 0;
}

HWCODEC_API int32_t hwenc_get_fence_diag(HwEncoderDevice* dev, char* out_buf, int32_t out_cap) {
    if (!dev || !out_buf || out_cap <= 0) return 0;
    std::lock_guard<std::mutex> dlk(dev->d3d_mutex);
    const size_t n = std::min(dev->fence_diag.size(), static_cast<size_t>(out_cap - 1));
    if (n > 0) std::memcpy(out_buf, dev->fence_diag.data(), n);
    out_buf[n] = '\0';
    return static_cast<int32_t>(n);
}

HWCODEC_API void hwenc_invalidate_shared_cache(HwEncoderDevice* dev) {
    if (!dev) return;
    std::lock_guard<std::mutex> dlk(dev->d3d_mutex);
    dev->shared_cache.clear();
    dev->fence.Reset();
    dev->fence_name.clear();
    dev->last_fence_retry_ms = 0;
}

HWCODEC_API int32_t hwenc_supports_codec(HwEncoderDevice* dev, int32_t codec_id) {
    if (!dev) return 0;
    if (dev->nvenc_ok) {
        const GUID want = CodecIdToNvEncGuid(codec_id);
        if (want == GUID_NULL) return 0;
        NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS sp{};
        sp.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
        sp.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
        sp.device = dev->d3d.Get();
        sp.apiVersion = NVENCAPI_VERSION;
        void* sess = nullptr;
        if (dev->nvenc_fn.nvEncOpenEncodeSessionEx(&sp, &sess) == NV_ENC_SUCCESS && sess) {
            uint32_t gcount = 0;
            bool found = false;
            if (dev->nvenc_fn.nvEncGetEncodeGUIDCount(sess, &gcount) == NV_ENC_SUCCESS && gcount > 0) {
                std::vector<GUID> guids(gcount);
                uint32_t filled = 0;
                if (dev->nvenc_fn.nvEncGetEncodeGUIDs(sess, guids.data(), gcount, &filled) == NV_ENC_SUCCESS) {
                    for (uint32_t i = 0; i < filled; ++i) {
                        if (guids[i] == want) { found = true; break; }
                    }
                }
            }
            dev->nvenc_fn.nvEncDestroyEncoder(sess);
            return found ? 1 : 0;
        }
    }
    if (dev->amf_ok && dev->amf_dev.SupportsCodec(codec_id)) {
        return 1;
    }
    const GUID subtype = CodecIdToMfSubtype(codec_id);
    if (subtype == GUID_NULL) return 0;

    // Verify that a hardware MFT on this D3D11 adapter can both negotiate NV12 -> target
    // codec AND produce real encoded bytes (prevents false positives such as AV1 stub MFTs
    // on Intel UHD 770 / pre-Ada GPUs or software VMs that activate but fail ProcessInput).
    char err_dummy[128]{};
    HwEncoderInstance* probe = hwenc_create_encoder(dev, codec_id, 256, 256, 60, 8'000'000, 1, 0, err_dummy, sizeof(err_dummy));
    if (!probe) return 0;
    std::vector<uint8_t> probe_bgra(256u * 256u * 4u, 128u);
    std::vector<uint8_t> probe_out(262'144u);
    int32_t encoded_bytes = 0;
    int32_t is_kf = 0;
    for (int f = 0; f < 6 && encoded_bytes == 0; ++f) {
        encoded_bytes = hwenc_encode_bgra(
            probe, probe_bgra.data(), 256, 256, 256 * 4,
            0, 0, 256, 256, 8'000'000,
            probe_out.data(), static_cast<int32_t>(probe_out.size()), &is_kf);
    }
    hwenc_destroy_encoder(probe);
    return (encoded_bytes > 0) ? 1 : 0;
}

HWCODEC_API int32_t hwenc_supports_10bit(HwEncoderDevice* dev, int32_t codec_id) {
    if (!dev || codec_id == HW_CODEC_H264 || !dev->yuv_shader.is_ready()) return 0;
    if (dev->amf_ok) {
        return dev->amf_dev.Supports10Bit(codec_id) ? 1 : 0;
    }
    if (!dev->nvenc_ok) return 0;
    const GUID want = CodecIdToNvEncGuid(codec_id);
    if (want == GUID_NULL) return 0;
    NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS sp{};
    sp.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
    sp.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
    sp.device = dev->d3d.Get();
    sp.apiVersion = NVENCAPI_VERSION;
    void* sess = nullptr;
    if (dev->nvenc_fn.nvEncOpenEncodeSessionEx(&sp, &sess) != NV_ENC_SUCCESS || !sess) return 0;
    NV_ENC_CAPS_PARAM cp{};
    cp.version = NV_ENC_CAPS_PARAM_VER;
    cp.capsToQuery = NV_ENC_CAPS_SUPPORT_10BIT_ENCODE;
    int supported = 0;
    if (dev->nvenc_fn.nvEncGetEncodeCaps) {
        dev->nvenc_fn.nvEncGetEncodeCaps(sess, want, &cp, &supported);
    }
    dev->nvenc_fn.nvEncDestroyEncoder(sess);
    return supported > 0 ? 1 : 0;
}

HWCODEC_API uint32_t hwenc_get_device_id(HwEncoderDevice* dev) {
    return dev ? static_cast<uint32_t>(dev->adapter_device_id) : 0u;
}

HWCODEC_API int32_t hwenc_get_encoder_engines(HwEncoderDevice* dev, int32_t codec_id) {
    if (!dev) return 1;
    if (!dev->nvenc_ok) return 1;
    const GUID want = CodecIdToNvEncGuid(codec_id);
    if (want == GUID_NULL) return 1;
    NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS sp{};
    sp.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
    sp.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
    sp.device = dev->d3d.Get();
    sp.apiVersion = NVENCAPI_VERSION;
    void* sess = nullptr;
    if (dev->nvenc_fn.nvEncOpenEncodeSessionEx(&sp, &sess) != NV_ENC_SUCCESS || !sess) return 1;
    NV_ENC_CAPS_PARAM cp{};
    cp.version = NV_ENC_CAPS_PARAM_VER;
    cp.capsToQuery = NV_ENC_CAPS_NUM_ENCODER_ENGINES;
    int engines = 1;
    if (dev->nvenc_fn.nvEncGetEncodeCaps) {
        int val = 0;
        if (dev->nvenc_fn.nvEncGetEncodeCaps(sess, want, &cp, &val) == NV_ENC_SUCCESS && val > 0) {
            engines = val;
        }
    }
    dev->nvenc_fn.nvEncDestroyEncoder(sess);
    return engines;
}

static int QueryNvEncCap(NV_ENCODE_API_FUNCTION_LIST& fn,
                         void* session,
                         const GUID& encode_guid,
                         NV_ENC_CAPS cap) {
    if (!fn.nvEncGetEncodeCaps || !session) return 0;
    NV_ENC_CAPS_PARAM cp{};
    cp.version = NV_ENC_CAPS_PARAM_VER;
    cp.capsToQuery = cap;
    int val = 0;
    if (fn.nvEncGetEncodeCaps(session, encode_guid, &cp, &val) != NV_ENC_SUCCESS) {
        return 0;
    }
    return val;
}

static GUID ProfileGuidForCodec(int32_t codec_id, bool ten_bit) {
    switch (codec_id) {
        case HW_CODEC_H264: return NV_ENC_H264_PROFILE_HIGH_GUID;
        case HW_CODEC_HEVC: return ten_bit ? NV_ENC_HEVC_PROFILE_MAIN10_GUID : NV_ENC_HEVC_PROFILE_MAIN_GUID;
        case HW_CODEC_AV1:  return NV_ENC_AV1_PROFILE_MAIN_GUID;
        default:            return NV_ENC_CODEC_PROFILE_AUTOSELECT_GUID;
    }
}

static bool InitNvEncEncoder(HwEncoderInstance* enc, char* err_buf, int32_t err_cap) {
    if (!enc || !enc->dev || !enc->dev->nvenc_ok || !enc->nv12_tex) return false;
    auto& fn = enc->dev->nvenc_fn;
    const GUID encode_guid = CodecIdToNvEncGuid(enc->codec_id);
    if (encode_guid == GUID_NULL) return false;

    auto cleanup_nvenc = [&]() {
        if (enc->nvenc_session) {
            for (int s = 0; s < HwEncoderInstance::kHwSlots; ++s) {
                if (enc->nvenc_mapped_slots[s]) {
                    fn.nvEncUnmapInputResource(enc->nvenc_session, enc->nvenc_mapped_slots[s]);
                    enc->nvenc_mapped_slots[s] = nullptr;
                }
                if (enc->nvenc_event_slots[s]) {
                    if (fn.nvEncUnregisterAsyncEvent) {
                        NV_ENC_EVENT_PARAMS ep{};
                        ep.version = NV_ENC_EVENT_PARAMS_VER;
                        ep.completionEvent = enc->nvenc_event_slots[s];
                        fn.nvEncUnregisterAsyncEvent(enc->nvenc_session, &ep);
                    }
                    CloseHandle(enc->nvenc_event_slots[s]);
                    enc->nvenc_event_slots[s] = nullptr;
                }
                if (enc->nvenc_bitstream_slots[s]) {
                    fn.nvEncDestroyBitstreamBuffer(enc->nvenc_session, enc->nvenc_bitstream_slots[s]);
                    enc->nvenc_bitstream_slots[s] = nullptr;
                }
                if (enc->nvenc_reg_slots[s]) {
                    fn.nvEncUnregisterResource(enc->nvenc_session, enc->nvenc_reg_slots[s]);
                    enc->nvenc_reg_slots[s] = nullptr;
                }
                enc->nvenc_slot_in_flight[s] = false;
            }
            enc->nvenc_bitstream = nullptr;
            enc->nvenc_reg = nullptr;
            fn.nvEncDestroyEncoder(enc->nvenc_session);
            enc->nvenc_session = nullptr;
        }
        enc->use_nvenc = false;
        enc->nvenc_async_mode = false;
        enc->can_invalidate_refs = false;
        enc->qp_map_enabled = false;
    };

    auto env_flag_enabled = [](const char* name) -> bool {
        char val[16]{};
        const DWORD n = GetEnvironmentVariableA(name, val, sizeof(val));
        return n > 0 && val[0] == '1';
    };
    auto env_flag_disabled = [](const char* name) -> bool {
        char val[16]{};
        const DWORD n = GetEnvironmentVariableA(name, val, sizeof(val));
        return n > 0 && val[0] == '0';
    };
    const bool opt_in_qpmap = env_flag_enabled("PYROLINKVR_HWENC_QPMAP");
    const bool opt_in_rpi = env_flag_enabled("PYROLINKVR_HWENC_RPI");
    const bool opt_in_p2 = env_flag_enabled("PYROLINKVR_HWENC_PRESET_P2");
    const bool opt_in_ir = env_flag_enabled("PYROLINKVR_HWENC_IR");
    const bool allow_slices_default = !env_flag_disabled("PYROLINKVR_HWENC_SLICES");
    const bool allow_split_default = !env_flag_disabled("PYROLINKVR_HWENC_SPLIT");
    uint32_t default_refs = 1u;
    {
        char ref_val[16]{};
        if (GetEnvironmentVariableA("PYROLINKVR_HWENC_REFS", ref_val, sizeof(ref_val)) > 0) {
            const int parsed_refs = std::atoi(ref_val);
            if (parsed_refs >= 1 && parsed_refs <= 4) default_refs = static_cast<uint32_t>(parsed_refs);
        }
    }
    const uint32_t default_aq = env_flag_disabled("PYROLINKVR_HWENC_AQ") ? 0u : 2u;

    struct PresetCandidate {
        GUID preset;
        NV_ENC_TUNING_INFO tuning;
        NV_ENC_MULTI_PASS multi_pass;
        bool allow_intra_refresh;
        bool allow_non_ref_p;
        bool allow_qp_map;
        bool allow_split;
        bool allow_slices;
        bool require_multi_engine_or_opt_in;
        uint32_t max_refs;
        uint32_t aq_strength;
        const char* label;
    };
    // Clean Qualcomm-safe ULL 1-pass defaults: 4 horizontal slices (parallelizes NVENC &
    // Qualcomm Venus CABAC on 5568x2112@200 Mbps; disable via PYROLINKVR_HWENC_SLICES=0),
    // single-ref DPB, zero QPMap upload, zero NonRefP, Spatial AQ=2, and multi-engine
    // split-frame NVENC on 2/3-engine GPUs (disable via PYROLINKVR_HWENC_SPLIT=0).
    // Multi-ref/QPMap/RPI remain opt-in via PYROLINKVR_HWENC_REFS=2 / QPMAP=1 / RPI=1.
    std::vector<PresetCandidate> active_candidates;
    if (enc->is_focus) {
        if (opt_in_ir) {
            active_candidates.push_back({NV_ENC_PRESET_P2_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, true,  false, opt_in_qpmap, allow_split_default, allow_slices_default, true,  default_refs, default_aq, "P2 ULL 1pass"});
            active_candidates.push_back({NV_ENC_PRESET_P1_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, true,  false, opt_in_qpmap, allow_split_default, allow_slices_default, false, default_refs, default_aq, "P1 ULL 1pass"});
        }
        active_candidates.push_back({NV_ENC_PRESET_P2_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, false, false, opt_in_qpmap, allow_split_default, allow_slices_default, true,  default_refs, default_aq, "P2 ULL 1pass"});
        active_candidates.push_back({NV_ENC_PRESET_P2_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, false, false, opt_in_qpmap, allow_split_default, allow_slices_default, true,  default_refs, 0u,         "P2 ULL 1pass"});
        active_candidates.push_back({NV_ENC_PRESET_P1_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, false, false, opt_in_qpmap, allow_split_default, allow_slices_default, false, default_refs, default_aq, "P1 ULL 1pass"});
        active_candidates.push_back({NV_ENC_PRESET_P1_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, false, false, false,        allow_split_default, false,                false, default_refs, 0u,         "P1 ULL 1pass"});
        active_candidates.push_back({NV_ENC_PRESET_P1_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, false, false, false,        false,               false,                false, default_refs, 0u,         "P1 ULL 1pass"});
        active_candidates.push_back({NV_ENC_PRESET_P1_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, false, false, false,        false,               false,                false, 1u,           0u,         "P1 ULL 1pass"});
    } else {
        // Peripheral NVENC candidates (used by Hybrid View 0 packed stereo periphery):
        // Default to pure fixed-function P1 ULL 1-pass + multi-engine split-frame with
        // AQ=0 (zero CUDA SM pre-pass, zero 2-pass overhead) so heavy VR titles and
        // PyroWave Focus never suffer GPU SM contention, while retaining 4x VBV,
        // lowDelayKeyFrameScale=4, and infinite GOP for blur-free peripheral stability.
        // P2 ULL 1-pass (AQ=0) remains available via PYROLINKVR_HWENC_PRESET_P2=1.
        if (opt_in_ir) {
            active_candidates.push_back({NV_ENC_PRESET_P2_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, true,  false, opt_in_qpmap, allow_split_default, false, true,  1u, 0u, "P2 ULL 1pass"});
            active_candidates.push_back({NV_ENC_PRESET_P1_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, true,  false, opt_in_qpmap, allow_split_default, false, false, 1u, 0u, "P1 ULL 1pass"});
        }
        active_candidates.push_back({NV_ENC_PRESET_P2_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, false, false, opt_in_qpmap, allow_split_default, false, true,  1u, 0u, "P2 ULL 1pass"});
        active_candidates.push_back({NV_ENC_PRESET_P1_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, false, false, opt_in_qpmap, allow_split_default, false, false, 1u, 0u, "P1 ULL 1pass"});
        active_candidates.push_back({NV_ENC_PRESET_P1_GUID, NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY, NV_ENC_MULTI_PASS_DISABLED, false, false, false,        false,               false, false, 1u, 0u, "P1 ULL 1pass"});
    }
    const PresetCandidate* cands = active_candidates.data();
    const size_t cand_count = active_candidates.size();

    char last_nv_err[192]{};
    bool inited = false;
    std::string chosen_info;

    for (size_t ci = 0; ci < cand_count; ++ci) {
        const auto& cand = cands[ci];
        cleanup_nvenc();

        NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS sp{};
        sp.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
        sp.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
        sp.device = enc->dev->d3d.Get();
        sp.apiVersion = NVENCAPI_VERSION;
        NVENCSTATUS st = fn.nvEncOpenEncodeSessionEx(&sp, &enc->nvenc_session);
        if (st != NV_ENC_SUCCESS || !enc->nvenc_session) {
            std::snprintf(last_nv_err, sizeof(last_nv_err),
                          "nvEncOpenEncodeSessionEx failed (status=%d)", static_cast<int>(st));
            break;
        }

        const int engines = QueryNvEncCap(fn, enc->nvenc_session, encode_guid, NV_ENC_CAPS_NUM_ENCODER_ENGINES);
        if (cand.require_multi_engine_or_opt_in &&
            !(enc->is_focus
                ? pyrolinkvr::hwcodec::ShouldPreferNvEncPresetP2(true, engines, opt_in_p2)
                : pyrolinkvr::hwcodec::ShouldPreferHybridPeriphQualityPreset(engines, opt_in_p2))) {
            continue;
        }

        NV_ENC_PRESET_CONFIG preset_cfg{};
        preset_cfg.version = NV_ENC_PRESET_CONFIG_VER;
        preset_cfg.presetCfg.version = NV_ENC_CONFIG_VER;
        st = fn.nvEncGetEncodePresetConfigEx(
            enc->nvenc_session, encode_guid, cand.preset, cand.tuning, &preset_cfg);
        if (st != NV_ENC_SUCCESS) {
            std::snprintf(last_nv_err, sizeof(last_nv_err),
                          "nvEncGetEncodePresetConfigEx(%s) failed (status=%d)", cand.label, static_cast<int>(st));
            continue;
        }

        const bool multi_ref_ok = (cand.max_refs > 1u) &&
            (QueryNvEncCap(fn, enc->nvenc_session, encode_guid, NV_ENC_CAPS_SUPPORT_MULTIPLE_REF_FRAMES) > 0);
        const bool rpi_ok = opt_in_rpi && (enc->codec_id != HW_CODEC_H264) &&
            (fn.nvEncInvalidateRefFrames != nullptr) &&
            (QueryNvEncCap(fn, enc->nvenc_session, encode_guid, NV_ENC_CAPS_SUPPORT_REF_PIC_INVALIDATION) > 0);
        constexpr uint32_t kRpiDpbFrames = 8u;
        const uint32_t dpb_refs = rpi_ok ? kRpiDpbFrames : (multi_ref_ok ? cand.max_refs : 1u);
        const uint32_t slice_cnt = cand.allow_slices
            ? pyrolinkvr::hwcodec::RecommendedNvEncSliceCount(
                  enc->codec_id, static_cast<uint32_t>(enc->width), static_cast<uint32_t>(enc->height))
            : 0u;

        const bool intra_refresh_ok = cand.allow_intra_refresh &&
            (QueryNvEncCap(fn, enc->nvenc_session, encode_guid, NV_ENC_CAPS_SUPPORT_INTRA_REFRESH) > 0);
        const bool single_slice_ir_ok = intra_refresh_ok &&
            (QueryNvEncCap(fn, enc->nvenc_session, encode_guid, NV_ENC_CAPS_SINGLE_SLICE_INTRA_REFRESH) > 0);
        const uint32_t ir_period = static_cast<uint32_t>(std::max(60, enc->fps * 2));
        const uint32_t ir_cnt = static_cast<uint32_t>(std::clamp(enc->fps / 3, 15, 30));
        const bool use_split = cand.allow_split && pyrolinkvr::hwcodec::ShouldUseSplitFrameNvEnc(
            enc->codec_id, engines, static_cast<uint32_t>(enc->width), static_cast<uint32_t>(enc->height), enc->bitrate_bps);

        enc->nvenc_config = preset_cfg.presetCfg;
        enc->nvenc_config.version = NV_ENC_CONFIG_VER;
        enc->nvenc_config.profileGUID = ProfileGuidForCodec(enc->codec_id, enc->ten_bit);
        enc->nvenc_config.gopLength = NVENC_INFINITE_GOPLENGTH;
        enc->nvenc_config.frameIntervalP = 1; // IPPP, zero B-frames

        const uint32_t bps = static_cast<uint32_t>(enc->bitrate_bps);
        const uint32_t vbv = ComputeNvEncVbvBits(bps, enc->fps, enc->is_focus);
        enc->nvenc_config.rcParams.rateControlMode = NV_ENC_PARAMS_RC_CBR;
        enc->nvenc_config.rcParams.averageBitRate = bps;
        enc->nvenc_config.rcParams.maxBitRate = bps;
        enc->nvenc_config.rcParams.vbvBufferSize = vbv;
        enc->nvenc_config.rcParams.vbvInitialDelay = vbv / 2u;
        // When foveated QPMap is active, skip Spatial AQ's extra GPU/CUDA pre-pass so NVENC
        // starts immediately after the D3D11 warp shader without stalling on the graphics queue.
        const bool use_spatial_aq = (!cand.allow_qp_map) && (cand.aq_strength > 0u);
        enc->nvenc_config.rcParams.enableAQ = use_spatial_aq ? 1 : 0;
        enc->nvenc_config.rcParams.aqStrength = use_spatial_aq ? cand.aq_strength : 0u;
        enc->nvenc_config.rcParams.enableTemporalAQ = 0;
        enc->nvenc_config.rcParams.enableLookahead = 0;
        enc->nvenc_config.rcParams.lookaheadDepth = 0;
        enc->nvenc_config.rcParams.zeroReorderDelay = 1;
        enc->nvenc_config.rcParams.enableNonRefP = cand.allow_non_ref_p ? 1 : 0;
        enc->nvenc_config.rcParams.lowDelayKeyFrameScale = enc->is_focus ? 2 : 4;
        enc->nvenc_config.rcParams.multiPass = cand.multi_pass;
        enc->nvenc_config.rcParams.qpMapMode = cand.allow_qp_map ? NV_ENC_QP_MAP_DELTA : NV_ENC_QP_MAP_DISABLED;

        const NV_ENC_BIT_DEPTH nv_depth = enc->ten_bit ? NV_ENC_BIT_DEPTH_10 : NV_ENC_BIT_DEPTH_8;
        if (enc->codec_id == HW_CODEC_H264) {
            auto& c = enc->nvenc_config.encodeCodecConfig.h264Config;
            c.idrPeriod = NVENC_INFINITE_GOPLENGTH;
            c.repeatSPSPPS = 1;
            c.maxNumRefFrames = dpb_refs;
            c.entropyCodingMode = NV_ENC_H264_ENTROPY_CODING_MODE_CABAC;
            if (slice_cnt > 1u) {
                c.sliceMode = 3u; // number of horizontal slices per picture
                c.sliceModeData = slice_cnt;
            }
            if (intra_refresh_ok) {
                c.enableIntraRefresh = 1;
                c.intraRefreshPeriod = ir_period;
                c.intraRefreshCnt = ir_cnt;
                if (single_slice_ir_ok) c.singleSliceIntraRefresh = 1;
            }
            c.h264VUIParameters.videoSignalTypePresentFlag = 1;
            c.h264VUIParameters.videoFormat = NV_ENC_VUI_VIDEO_FORMAT_UNSPECIFIED;
            c.h264VUIParameters.videoFullRangeFlag = 1;
            c.h264VUIParameters.colourDescriptionPresentFlag = 1;
            c.h264VUIParameters.colourPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
            c.h264VUIParameters.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
            c.h264VUIParameters.colourMatrix = NV_ENC_VUI_MATRIX_COEFFS_BT709;
            // Explicitly signal 0 reorder frames / minimal DPB buffering in SPS VUI so
            // Qualcomm Codec2 decoders (e.g. Play For Dream MR) output frames immediately.
            c.h264VUIParameters.bitstreamRestrictionFlag = 1;
        } else if (enc->codec_id == HW_CODEC_HEVC) {
            auto& c = enc->nvenc_config.encodeCodecConfig.hevcConfig;
            c.idrPeriod = NVENC_INFINITE_GOPLENGTH;
            c.repeatSPSPPS = 1;
            c.inputBitDepth = nv_depth;
            c.outputBitDepth = nv_depth;
            c.maxNumRefFramesInDPB = dpb_refs;
            if (rpi_ok) c.numRefL0 = NV_ENC_NUM_REF_FRAMES_1;
            // Only force 32x32 CTUs when QPMap is explicitly opted in; otherwise leave default.
            if (cand.allow_qp_map) c.maxCUSize = NV_ENC_HEVC_CUSIZE_32x32;
            if (slice_cnt > 1u) {
                c.sliceMode = 3u; // number of horizontal slices per picture
                c.sliceModeData = slice_cnt;
            }
            if (intra_refresh_ok) {
                c.enableIntraRefresh = 1;
                c.intraRefreshPeriod = ir_period;
                c.intraRefreshCnt = ir_cnt;
                if (single_slice_ir_ok) c.singleSliceIntraRefresh = 1;
            }
            c.hevcVUIParameters.videoSignalTypePresentFlag = 1;
            c.hevcVUIParameters.videoFormat = NV_ENC_VUI_VIDEO_FORMAT_UNSPECIFIED;
            c.hevcVUIParameters.videoFullRangeFlag = 1;
            c.hevcVUIParameters.colourDescriptionPresentFlag = 1;
            c.hevcVUIParameters.colourPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
            c.hevcVUIParameters.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
            c.hevcVUIParameters.colourMatrix = NV_ENC_VUI_MATRIX_COEFFS_BT709;
            c.hevcVUIParameters.bitstreamRestrictionFlag = 1;
        } else if (enc->codec_id == HW_CODEC_AV1) {
            auto& c = enc->nvenc_config.encodeCodecConfig.av1Config;
            c.idrPeriod = NVENC_INFINITE_GOPLENGTH;
            c.repeatSeqHdr = 1;
            c.inputBitDepth = nv_depth;
            c.outputBitDepth = nv_depth;
            c.chromaFormatIDC = 1;
            c.maxNumRefFramesInDPB = dpb_refs;
            if (rpi_ok) c.numFwdRefs = NV_ENC_NUM_REF_FRAMES_1;
            if (intra_refresh_ok) {
                c.enableIntraRefresh = 1;
                c.intraRefreshPeriod = ir_period;
                c.intraRefreshCnt = ir_cnt;
            }
            c.colorPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
            c.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
            c.matrixCoefficients = NV_ENC_VUI_MATRIX_COEFFS_BT709;
            c.colorRange = 1;
        }

        enc->nvenc_init_params = {};
        enc->nvenc_init_params.version = NV_ENC_INITIALIZE_PARAMS_VER;
        enc->nvenc_init_params.encodeGUID = encode_guid;
        enc->nvenc_init_params.presetGUID = cand.preset;
        enc->nvenc_init_params.tuningInfo = cand.tuning;
        enc->nvenc_init_params.encodeWidth = static_cast<uint32_t>(enc->width);
        enc->nvenc_init_params.encodeHeight = static_cast<uint32_t>(enc->height);
        enc->nvenc_init_params.darWidth = static_cast<uint32_t>(enc->width);
        enc->nvenc_init_params.darHeight = static_cast<uint32_t>(enc->height);
        enc->nvenc_init_params.frameRateNum = static_cast<uint32_t>(enc->fps);
        enc->nvenc_init_params.frameRateDen = 1;
        const bool async_ok = (fn.nvEncRegisterAsyncEvent != nullptr) &&
            (fn.nvEncUnregisterAsyncEvent != nullptr) &&
            (QueryNvEncCap(fn, enc->nvenc_session, encode_guid, NV_ENC_CAPS_ASYNC_ENCODE_SUPPORT) > 0);
        enc->nvenc_init_params.enablePTD = 1;
        enc->nvenc_init_params.enableEncodeAsync = async_ok ? 1u : 0u;
        enc->nvenc_init_params.splitEncodeMode = use_split ? NV_ENC_SPLIT_AUTO_FORCED_MODE : NV_ENC_SPLIT_DISABLE_MODE;
        enc->nvenc_init_params.encodeConfig = &enc->nvenc_config;

        st = fn.nvEncInitializeEncoder(enc->nvenc_session, &enc->nvenc_init_params);
        if (st != NV_ENC_SUCCESS && async_ok) {
            enc->nvenc_init_params.enableEncodeAsync = 0u;
            st = fn.nvEncInitializeEncoder(enc->nvenc_session, &enc->nvenc_init_params);
        }
        if (st == NV_ENC_SUCCESS) {
            enc->nvenc_async_mode = (enc->nvenc_init_params.enableEncodeAsync != 0u);
            enc->can_invalidate_refs = rpi_ok;
            enc->dpb_frames = dpb_refs;
            enc->qp_map_enabled = cand.allow_qp_map;
            enc->qp_block_size = pyrolinkvr::hwcodec::QpMapBlockSizeForCodec(enc->codec_id);
            char slice_tag[20]{};
            if (slice_cnt > 1u) std::snprintf(slice_tag, sizeof(slice_tag), " slices=%u", slice_cnt);
            char aq_tag[16]{};
            if (use_spatial_aq) std::snprintf(aq_tag, sizeof(aq_tag), " AQ=%u", cand.aq_strength);
            char idr_tag[20]{};
            if (enc->periodic_idr_interval_frames > 0u) {
                const uint32_t idr_sec = (enc->periodic_idr_interval_frames + static_cast<uint32_t>(enc->fps) / 2u) /
                                         static_cast<uint32_t>(std::max(1, enc->fps));
                std::snprintf(idr_tag, sizeof(idr_tag), " idr=%us", idr_sec);
            }
            char info_buf[192];
            std::snprintf(info_buf, sizeof(info_buf), "NVENC %s%s %s%s ref=%u%s%s%s%s%s%s",
                          cand.label,
                          enc->nvenc_async_mode ? " async" : "",
                          enc->ten_bit ? "10b" : "8b",
                          slice_tag,
                          dpb_refs,
                          rpi_ok ? " RPI" : "",
                          intra_refresh_ok ? " IR" : "",
                          use_split ? " split" : "",
                          aq_tag,
                          cand.allow_qp_map ? " QPMap" : "",
                          idr_tag);
            chosen_info = info_buf;
            inited = true;
            break;
        }
        std::snprintf(last_nv_err, sizeof(last_nv_err),
                      "nvEncInitializeEncoder(%s w=%d h=%d fps=%d 10b=%d) failed (status=%d)",
                      cand.label, enc->width, enc->height, enc->fps, enc->ten_bit ? 1 : 0, static_cast<int>(st));
    }

    if (!inited) {
        WriteErr(err_buf, err_cap, last_nv_err[0] ? last_nv_err : "NVENC init failed");
        cleanup_nvenc();
        return false;
    }

    for (int s = 0; s < HwEncoderInstance::kHwSlots; ++s) {
        if (!enc->nv12_tex_slots[s]) continue;
        NV_ENC_REGISTER_RESOURCE rr{};
        rr.version = NV_ENC_REGISTER_RESOURCE_VER;
        rr.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
        rr.width = static_cast<uint32_t>(enc->width);
        rr.height = static_cast<uint32_t>(enc->height);
        rr.pitch = 0;
        rr.subResourceIndex = 0;
        rr.resourceToRegister = enc->nv12_tex_slots[s].Get();
        rr.bufferFormat = enc->ten_bit ? NV_ENC_BUFFER_FORMAT_YUV420_10BIT : NV_ENC_BUFFER_FORMAT_NV12;
        rr.bufferUsage = NV_ENC_INPUT_IMAGE;
        NVENCSTATUS st = fn.nvEncRegisterResource(enc->nvenc_session, &rr);
        if (st != NV_ENC_SUCCESS || !rr.registeredResource) {
            char msg[160];
            std::snprintf(msg, sizeof(msg), "nvEncRegisterResource(slot=%d) failed (status=%d)", s, static_cast<int>(st));
            WriteErr(err_buf, err_cap, msg);
            cleanup_nvenc();
            return false;
        }
        enc->nvenc_reg_slots[s] = rr.registeredResource;

        NV_ENC_CREATE_BITSTREAM_BUFFER cbb{};
        cbb.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
        st = fn.nvEncCreateBitstreamBuffer(enc->nvenc_session, &cbb);
        if (st != NV_ENC_SUCCESS || !cbb.bitstreamBuffer) {
            char msg[160];
            std::snprintf(msg, sizeof(msg), "nvEncCreateBitstreamBuffer(slot=%d) failed (status=%d)", s, static_cast<int>(st));
            WriteErr(err_buf, err_cap, msg);
            cleanup_nvenc();
            return false;
        }
        enc->nvenc_bitstream_slots[s] = cbb.bitstreamBuffer;

        if (enc->nvenc_async_mode) {
            HANDLE ev = CreateEventW(nullptr, FALSE, FALSE, nullptr);
            NV_ENC_EVENT_PARAMS ep{};
            ep.version = NV_ENC_EVENT_PARAMS_VER;
            ep.completionEvent = ev;
            if (!ev || fn.nvEncRegisterAsyncEvent(enc->nvenc_session, &ep) != NV_ENC_SUCCESS) {
                if (ev) CloseHandle(ev);
                WriteErr(err_buf, err_cap, "nvEncRegisterAsyncEvent failed");
                cleanup_nvenc();
                return false;
            }
            enc->nvenc_event_slots[s] = ev;
        }
    }
    enc->nvenc_reg = enc->nvenc_reg_slots[0];
    enc->nvenc_bitstream = enc->nvenc_bitstream_slots[0];
    enc->last_reconfig_ms = GetTickCount64();
    enc->backend_info = std::move(chosen_info);
    enc->use_nvenc = true;
    return true;
}

HWCODEC_API HwEncoderInstance* hwenc_create_encoder(
    HwEncoderDevice* dev,
    int32_t codec_id,
    int32_t width,
    int32_t height,
    int32_t fps,
    int32_t initial_bitrate_bps,
    int32_t is_focus,
    int32_t ten_bit,
    char* err_buf,
    int32_t err_cap) {
    if (!dev || width < 16 || height < 16) {
        WriteErr(err_buf, err_cap, "invalid device or dimensions");
        return nullptr;
    }
    const GUID subtype = CodecIdToMfSubtype(codec_id);
    if (subtype == GUID_NULL) {
        WriteErr(err_buf, err_cap, "unsupported codec_id");
        return nullptr;
    }

    auto* enc = new HwEncoderInstance();
    enc->dev = dev;
    enc->codec_id = codec_id;
    enc->width = std::max(64, width & ~7);
    enc->height = std::max(64, height & ~7);
    enc->fps = std::clamp(fps, 30, 240);
    enc->bitrate_bps = std::clamp(initial_bitrate_bps, 2'000'000, 1'000'000'000);
    enc->is_focus = (is_focus != 0);
    enc->ten_bit = (ten_bit != 0) && (hwenc_supports_10bit(dev, codec_id) != 0);
    {
        int32_t periph_idr_override_sec = -1;
        char idr_val[16]{};
        if (GetEnvironmentVariableA("PYROLINKVR_HWENC_PERIPH_IDR_SEC", idr_val, sizeof(idr_val)) > 0) {
            char* end_ptr = nullptr;
            const long parsed = std::strtol(idr_val, &end_ptr, 10);
            if (end_ptr != idr_val) {
                periph_idr_override_sec = static_cast<int32_t>(std::clamp<long>(parsed, 0L, 120L));
            }
        }
        enc->periodic_idr_interval_frames = pyrolinkvr::hwcodec::ComputePeriodicIdrIntervalFrames(
            enc->is_focus, enc->fps, periph_idr_override_sec);
    }

    // Allocate GPU NV12 (8-bit) or P010 (10-bit) surfaces + HLSL RTVs for NVENC / AMF / MFT.
    auto alloc_yuv_surfaces = [&](bool use_ten_bit) -> bool {
        for (int s = 0; s < HwEncoderInstance::kHwSlots; ++s) {
            enc->nv12_tex_slots[s].Reset();
            enc->yuv_rtv_y_slots[s].Reset();
            enc->yuv_rtv_uv_slots[s].Reset();
        }
        enc->nv12_tex.Reset();
        enc->yuv_rtv_y.Reset();
        enc->yuv_rtv_uv.Reset();
        D3D11_TEXTURE2D_DESC nv12_desc{};
        nv12_desc.Width = static_cast<UINT>(enc->width);
        nv12_desc.Height = static_cast<UINT>(enc->height);
        nv12_desc.MipLevels = 1;
        nv12_desc.ArraySize = 1;
        nv12_desc.Format = use_ten_bit ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12;
        nv12_desc.SampleDesc.Count = 1;
        nv12_desc.Usage = D3D11_USAGE_DEFAULT;
        nv12_desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        if (FAILED(dev->d3d->CreateTexture2D(&nv12_desc, nullptr, &enc->nv12_tex_slots[0]))) {
            return false;
        }
        if (FAILED(dev->d3d->CreateTexture2D(&nv12_desc, nullptr, &enc->nv12_tex_slots[1]))) {
            enc->nv12_tex_slots[1] = enc->nv12_tex_slots[0];
        }
        enc->nv12_tex = enc->nv12_tex_slots[0];
        if (dev->yuv_shader.is_ready()) {
            for (int s = 0; s < HwEncoderInstance::kHwSlots; ++s) {
                if (enc->nv12_tex_slots[s] &&
                    !pyrolinkvr::hwcodec::D3D11YuvShaderConverter::CreateYuvRtvs(
                        dev->d3d.Get(), enc->nv12_tex_slots[s].Get(), use_ten_bit,
                        enc->yuv_rtv_y_slots[s], enc->yuv_rtv_uv_slots[s])) {
                    return false;
                }
            }
            enc->yuv_rtv_y = enc->yuv_rtv_y_slots[0];
            enc->yuv_rtv_uv = enc->yuv_rtv_uv_slots[0];
        }
        enc->ten_bit = use_ten_bit;
        return true;
    };

    if (!alloc_yuv_surfaces(enc->ten_bit)) {
        if (!enc->ten_bit || !alloc_yuv_surfaces(false)) {
            WriteErr(err_buf, err_cap, "CreateTexture2D/RTV(NV12/P010) failed");
            delete enc;
            return nullptr;
        }
    }

    // Prefer Direct NVENC on NVIDIA GPUs; if 10-bit init fails, downgrade cleanly to 8-bit NV12.
    if (dev->nvenc_ok) {
        char nv_err[256]{};
        if (InitNvEncEncoder(enc, nv_err, sizeof(nv_err))) {
            return enc;
        }
        if (enc->ten_bit && alloc_yuv_surfaces(false) && InitNvEncEncoder(enc, nv_err, sizeof(nv_err))) {
            return enc;
        }
        // If Direct NVENC fails (e.g. codec unsupported on this GPU architecture), fall through
        // to MFT only if an MFT exists; otherwise surface the NVENC error.
        WriteErr(err_buf, err_cap, nv_err);
    }

    // Prefer Direct AMD AMF on Radeon GPUs (zero-copy D3D11 NV12/P010, 10b->8b + ULL->LL fallback).
    if (dev->amf_ok) {
        auto try_amf_init = [&](std::string& amf_info, std::string& amf_err) -> bool {
            pyrolinkvr::hwcodec::AmfInitParams ap{};
            ap.codec_id = enc->codec_id;
            ap.width = enc->width;
            ap.height = enc->height;
            ap.fps = enc->fps;
            ap.bitrate_bps = enc->bitrate_bps;
            ap.is_focus = enc->is_focus;
            ap.ten_bit = enc->ten_bit;
            return enc->amf_enc.Init(&dev->amf_dev, ap, amf_info, amf_err);
        };
        std::string amf_info;
        std::string amf_err;
        if (try_amf_init(amf_info, amf_err) ||
            (enc->ten_bit && alloc_yuv_surfaces(false) && try_amf_init(amf_info, amf_err))) {
            enc->use_amf = true;
            enc->backend_info = std::move(amf_info);
            if (enc->periodic_idr_interval_frames > 0u) {
                const uint32_t idr_sec = (enc->periodic_idr_interval_frames + static_cast<uint32_t>(enc->fps) / 2u) /
                                         static_cast<uint32_t>(std::max(1, enc->fps));
                enc->backend_info += " idr=" + std::to_string(idr_sec) + "s";
            }
            enc->last_reconfig_ms = GetTickCount64();
            return enc;
        }
        WriteErr(err_buf, err_cap, amf_err);
    }

    // Hardware MFT fallback negotiates 8-bit MFVideoFormat_NV12; if a 10-bit P010 surface
    // was allocated for NVENC/AMF, downgrade it to DXGI_FORMAT_NV12 before binding to MFT.
    if (enc->ten_bit && !alloc_yuv_surfaces(false)) {
        WriteErr(err_buf, err_cap, "CreateTexture2D/RTV(NV12 fallback) failed");
        delete enc;
        return nullptr;
    }

    MFT_REGISTER_TYPE_INFO out_info{MFMediaType_Video, subtype};
    IMFActivate** activates = nullptr;
    UINT32 count = 0;
    HRESULT hr = E_FAIL;
    // Prefer MFTEnum2 scoped to dev->adapter_luid so mixed-GPU PCs (e.g. Intel UHD + RTX)
    // only activate hardware MFTs belonging to the selected D3D11 adapter.
    if (HMODULE mfplat = GetModuleHandleW(L"mfplat.dll")) {
        auto fn_enum2 = reinterpret_cast<PFN_MFTEnum2>(GetProcAddress(mfplat, "MFTEnum2"));
        if (fn_enum2 && (dev->adapter_luid.LowPart != 0 || dev->adapter_luid.HighPart != 0)) {
            ComPtr<IMFAttributes> enum_attrs;
            if (SUCCEEDED(MFCreateAttributes(&enum_attrs, 1)) && enum_attrs) {
                UINT64 luid_val = 0;
                static_assert(sizeof(luid_val) == sizeof(dev->adapter_luid));
                std::memcpy(&luid_val, &dev->adapter_luid, sizeof(luid_val));
                enum_attrs->SetUINT64(kMftEnumAdapterLuid, luid_val);
                hr = fn_enum2(
                    MFT_CATEGORY_VIDEO_ENCODER,
                    MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
                    nullptr, &out_info, enum_attrs.Get(), &activates, &count);
                if (FAILED(hr) || count == 0) {
                    if (activates) {
                        for (UINT32 i = 0; i < count; ++i) activates[i]->Release();
                        CoTaskMemFree(activates);
                        activates = nullptr;
                    }
                    count = 0;
                }
            }
        }
    }
    if (count == 0) {
        hr = MFTEnumEx(
            MFT_CATEGORY_VIDEO_ENCODER,
            MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            nullptr, &out_info, &activates, &count);
    }
    if (FAILED(hr) || count == 0) {
        if (!dev->nvenc_ok) {
            WriteErr(err_buf, err_cap, "no hardware Media Foundation encoder MFT found for requested codec");
        }
        delete enc;
        return nullptr;
    }

    // Choose a level-safe MFT media-type frame rate so high-res VR extents (e.g. 2608x2008@90 or 4K)
    // never trip vendor MFT pixel-rate caps on SetOutputType. CBR bitrate and sample durations are
    // scaled by (mft_fps / fps) so bytes-per-frame stays exact at any real VR refresh rate.
    const int64_t px = int64_t(enc->width) * int64_t(enc->height);
    if (px * enc->fps <= 320'000'000LL) {
        enc->mft_fps = enc->fps;
    } else if (px * 60LL <= 340'000'000LL) {
        enc->mft_fps = 60;
    } else {
        enc->mft_fps = 30;
    }

    auto try_configure_mft = [&](IMFTransform* mft, HRESULT& out_hr, const char*& out_stage) -> bool {
        enc->mft = mft;
        enc->is_async = false;
        enc->ev_gen.Reset();
        enc->codec_api.Reset();

        // 1. Unlock async hardware MFT if supported.
        ComPtr<IMFAttributes> attrs;
        if (SUCCEEDED(enc->mft->GetAttributes(&attrs))) {
            UINT32 async_val = 0;
            if (SUCCEEDED(attrs->GetUINT32(MF_TRANSFORM_ASYNC, &async_val)) && async_val != 0) {
                attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE);
                enc->is_async = true;
                enc->mft.As(&enc->ev_gen);
            }
            attrs->SetUINT32(MF_LOW_LATENCY, TRUE);
        }

        // 2. Bind D3D11 device manager so MFT encodes directly from VRAM NV12 textures.
        enc->mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(dev->dxgi_mgr.Get()));

        // 3. Output media type (H.264 / HEVC / AV1).
        // Try with explicit high level first, then without explicit profile/level so every vendor MFT
        // (NVIDIA NVENC, AMD AMF, Intel QSV) accepts high-res VR extents like 2610x2010@90.
        auto make_out_type = [&](bool with_profile, UINT32 level, UINT32 type_fps) -> ComPtr<IMFMediaType> {
            ComPtr<IMFMediaType> t;
            MFCreateMediaType(&t);
            t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            t->SetGUID(MF_MT_SUBTYPE, subtype);
            const int64_t init_scaled_bps = std::clamp<int64_t>(
                (int64_t(enc->bitrate_bps) * enc->mft_fps) / std::max(1, enc->fps),
                1'000'000LL, 1'000'000'000LL);
            t->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(init_scaled_bps));
            t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            t->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_0_255);
            t->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
            MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(enc->width), static_cast<UINT32>(enc->height));
            MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, type_fps, 1);
            MFSetAttributeRatio(t.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
            if (with_profile) {
                if (codec_id == HW_CODEC_H264) {
                    t->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High);
                } else if (codec_id == HW_CODEC_HEVC) {
                    t->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH265VProfile_Main_420_8);
                }
            }
            if (level != 0) {
                t->SetUINT32(MF_MT_MPEG2_LEVEL, level);
            }
            return t;
        };

        HRESULT shr = E_FAIL;
        UINT32 negotiated_fps = static_cast<UINT32>(enc->mft_fps);
        const UINT32 try_fps = negotiated_fps;
        if (codec_id == HW_CODEC_H264) {
            const UINT32 levels[] = {52, 60, 0};
            for (UINT32 lvl : levels) {
                auto t = make_out_type(true, lvl, try_fps);
                shr = enc->mft->SetOutputType(0, t.Get(), 0);
                if (SUCCEEDED(shr)) break;
            }
            if (FAILED(shr)) {
                auto t = make_out_type(false, 0, try_fps);
                shr = enc->mft->SetOutputType(0, t.Get(), 0);
            }
        } else if (codec_id == HW_CODEC_HEVC) {
            const UINT32 levels[] = {156 /*5.2*/, 180 /*6.0*/, 0};
            for (UINT32 lvl : levels) {
                auto t = make_out_type(true, lvl, try_fps);
                shr = enc->mft->SetOutputType(0, t.Get(), 0);
                if (SUCCEEDED(shr)) break;
            }
            if (FAILED(shr)) {
                auto t = make_out_type(false, 0, try_fps);
                shr = enc->mft->SetOutputType(0, t.Get(), 0);
            }
        } else {
            auto t = make_out_type(false, 0, try_fps);
            shr = enc->mft->SetOutputType(0, t.Get(), 0);
        }
        if (FAILED(shr)) {
            out_hr = shr;
            out_stage = "MFT SetOutputType";
            return false;
        }

        // 4. Input media type (NV12).
        ComPtr<IMFMediaType> in_type;
        MFCreateMediaType(&in_type);
        in_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        in_type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
        in_type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        in_type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_0_255);
        in_type->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
        MFSetAttributeSize(in_type.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(enc->width), static_cast<UINT32>(enc->height));
        MFSetAttributeRatio(in_type.Get(), MF_MT_FRAME_RATE, negotiated_fps, 1);
        MFSetAttributeRatio(in_type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        shr = enc->mft->SetInputType(0, in_type.Get(), 0);
        if (FAILED(shr)) {
            out_hr = shr;
            out_stage = "MFT SetInputType(NV12)";
            return false;
        }

        // 5. Configure low-latency hardware encoding parameters via ICodecAPI after types are negotiated.
        if (SUCCEEDED(enc->mft.As(&enc->codec_api))) {
            SetCodecApiBool(enc->codec_api.Get(), CODECAPI_AVLowLatencyMode, true);
            SetCodecApiBool(enc->codec_api.Get(), CODECAPI_AVEncCommonLowLatency, true);
            SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncMPVDefaultBPictureCount, 0);
            SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_CBR);
            const int64_t init_scaled_bps = std::clamp<int64_t>(
                (int64_t(enc->bitrate_bps) * enc->mft_fps) / std::max(1, enc->fps),
                1'000'000LL, 1'000'000'000LL);
            SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncCommonMeanBitRate, static_cast<uint32_t>(init_scaled_bps));
            SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncCommonMaxBitRate,
                           static_cast<uint32_t>(std::min<int64_t>(init_scaled_bps * 115 / 100, 1'500'000'000LL)));
            SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncCommonBufferSize,
                           static_cast<uint32_t>(std::max<int64_t>(init_scaled_bps / std::max(1, enc->mft_fps), 65536LL)));
            // Balanced quality/speed (50) avoids ultra-fast P1 blockiness in AV1/HEVC while
            // staying well under frame budget on RTX/RDNA/Arc hardware encoders.
            SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncCommonQualityVsSpeed, 50);
            SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncMPVGOPSize, static_cast<uint32_t>(enc->fps * 4));
            if (codec_id == HW_CODEC_H264) {
                SetCodecApiBool(enc->codec_api.Get(), CODECAPI_AVEncH264CABACEnable, true);
            }
        }
        return true;
    };

    HRESULT last_hr = E_FAIL;
    const char* last_stage = "ActivateObject(IMFTransform)";
    bool had_activated_error = false;
    bool configured = false;
    for (UINT32 i = 0; i < count; ++i) {
        ComPtr<IMFTransform> candidate;
        HRESULT ahr = activates[i]->ActivateObject(__uuidof(IMFTransform), reinterpret_cast<void**>(candidate.GetAddressOf()));
        if (FAILED(ahr) || !candidate) {
            if (!had_activated_error) {
                last_hr = ahr;
                last_stage = "ActivateObject(IMFTransform)";
            }
            continue;
        }
        HRESULT cfg_hr = E_FAIL;
        const char* cfg_stage = "configure";
        if (try_configure_mft(candidate.Get(), cfg_hr, cfg_stage)) {
            configured = true;
            break;
        }
        last_hr = cfg_hr;
        last_stage = cfg_stage;
        had_activated_error = true;
        enc->mft.Reset();
        enc->ev_gen.Reset();
        enc->codec_api.Reset();
    }
    for (UINT32 i = 0; i < count; ++i) activates[i]->Release();
    CoTaskMemFree(activates);
    if (!configured || !enc->mft) {
        char msg[256];
        std::snprintf(msg, sizeof(msg), "%s failed (w=%d h=%d fps=%d count=%u, hr=0x%08X)",
                      last_stage, enc->width, enc->height, enc->fps,
                      static_cast<unsigned>(count), static_cast<unsigned>(last_hr));
        WriteErr(err_buf, err_cap, msg);
        delete enc;
        return nullptr;
    }

    MFT_OUTPUT_STREAM_INFO osi{};
    if (SUCCEEDED(enc->mft->GetOutputStreamInfo(0, &osi))) {
        enc->mft_provides_samples =
            (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
        enc->out_buf_size = std::max<DWORD>(osi.cbSize, static_cast<DWORD>(enc->width * enc->height * 2));
    } else {
        enc->out_buf_size = static_cast<DWORD>(enc->width * enc->height * 2);
    }

    if (!enc->mft_provides_samples) {
        MFCreateSample(&enc->output_sample);
        MFCreateMemoryBuffer(enc->out_buf_size, &enc->output_buf);
        enc->output_sample->AddBuffer(enc->output_buf.Get());
    }

    enc->last_reconfig_ms = GetTickCount64();
    enc->backend_info = enc->is_async ? "MFT HW (async fallback)" : "MFT HW (sync fallback)";
    if (enc->periodic_idr_interval_frames > 0u) {
        const uint32_t idr_sec = (enc->periodic_idr_interval_frames + static_cast<uint32_t>(enc->fps) / 2u) /
                                 static_cast<uint32_t>(std::max(1, enc->fps));
        enc->backend_info += " idr=" + std::to_string(idr_sec) + "s";
    }
    return enc;
}

HWCODEC_API void hwenc_destroy_encoder(HwEncoderInstance* enc) {
    if (!enc) return;
    if (enc->use_nvenc && enc->dev && enc->dev->nvenc_ok && enc->nvenc_session) {
        auto& fn = enc->dev->nvenc_fn;
        for (int s = 0; s < HwEncoderInstance::kHwSlots; ++s) {
            if (enc->nvenc_slot_in_flight[s] && enc->nvenc_event_slots[s]) {
                WaitForSingleObject(enc->nvenc_event_slots[s], 100);
                enc->nvenc_slot_in_flight[s] = false;
            }
            if (enc->nvenc_mapped_slots[s]) {
                fn.nvEncUnmapInputResource(enc->nvenc_session, enc->nvenc_mapped_slots[s]);
                enc->nvenc_mapped_slots[s] = nullptr;
            }
            if (enc->nvenc_event_slots[s]) {
                if (fn.nvEncUnregisterAsyncEvent) {
                    NV_ENC_EVENT_PARAMS ep{};
                    ep.version = NV_ENC_EVENT_PARAMS_VER;
                    ep.completionEvent = enc->nvenc_event_slots[s];
                    fn.nvEncUnregisterAsyncEvent(enc->nvenc_session, &ep);
                }
                CloseHandle(enc->nvenc_event_slots[s]);
                enc->nvenc_event_slots[s] = nullptr;
            }
            if (enc->nvenc_bitstream_slots[s]) {
                fn.nvEncDestroyBitstreamBuffer(enc->nvenc_session, enc->nvenc_bitstream_slots[s]);
                enc->nvenc_bitstream_slots[s] = nullptr;
            }
            if (enc->nvenc_reg_slots[s]) {
                fn.nvEncUnregisterResource(enc->nvenc_session, enc->nvenc_reg_slots[s]);
                enc->nvenc_reg_slots[s] = nullptr;
            }
        }
        enc->nvenc_bitstream = nullptr;
        enc->nvenc_reg = nullptr;
        fn.nvEncDestroyEncoder(enc->nvenc_session);
        enc->nvenc_session = nullptr;
        enc->use_nvenc = false;
        enc->nvenc_async_mode = false;
    }
    if (enc->use_amf) {
        enc->amf_enc.Shutdown();
        enc->use_amf = false;
    }
    if (enc->mft && enc->streaming_started) {
        enc->mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        enc->mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
    }
    delete enc;
}

HWCODEC_API void hwenc_request_keyframe(HwEncoderInstance* enc) {
    if (enc) enc->force_keyframe.store(true, std::memory_order_release);
}

HWCODEC_API int32_t hwenc_invalidate_ref_frames(HwEncoderInstance* enc, uint64_t last_good_frame_idx) {
    if (!enc || !enc->dev || !enc->use_nvenc || !enc->can_invalidate_refs || !enc->nvenc_session) return 0;
    std::lock_guard<std::mutex> lk(enc->encode_mutex);
    const uint64_t latest = static_cast<uint64_t>(std::max<int64_t>(0, enc->frame_index));
    if (!pyrolinkvr::hwcodec::CanInvalidateRefRange(last_good_frame_idx, latest, enc->last_idr_frame_idx, enc->dpb_frames)) {
        return 0;
    }
    auto& fn = enc->dev->nvenc_fn;
    for (uint64_t t = last_good_frame_idx + 1u; t < latest; ++t) {
        if (fn.nvEncInvalidateRefFrames(enc->nvenc_session, t) != NV_ENC_SUCCESS) {
            return 0;
        }
    }
    return 1;
}

HWCODEC_API void hwenc_set_foveated_qp_map(
    HwEncoderInstance* enc,
    float center_u,
    float center_v,
    float inner_radius,
    int32_t max_delta) {
    if (!enc) return;
    std::lock_guard<std::mutex> lk(enc->encode_mutex);
    if (!enc->qp_map_enabled) {
        enc->qp_delta_map.clear();
        return;
    }
    const int8_t delta = (max_delta < 0)
        ? pyrolinkvr::hwcodec::DefaultMaxPeripheralQpDelta(enc->codec_id)
        : static_cast<int8_t>(std::clamp(max_delta, 0, 51));
    pyrolinkvr::hwcodec::BuildRadialQpDeltaMap(
        static_cast<uint32_t>(enc->width), static_cast<uint32_t>(enc->height),
        enc->qp_block_size, center_u, center_v, inner_radius, delta, enc->qp_delta_map);
}

HWCODEC_API void hwenc_set_stereo_warped_qp_map(
    HwEncoderInstance* enc,
    float left_ax,
    float left_ay,
    float right_ax,
    float right_ay,
    float fovea_frac_x,
    float fovea_frac_y,
    float density_x,
    float density_y,
    int32_t max_delta) {
    if (!enc) return;
    std::lock_guard<std::mutex> lk(enc->encode_mutex);
    if (!enc->qp_map_enabled) {
        enc->qp_delta_map.clear();
        return;
    }
    pyrolinkvr::SingleWarpParams wp{};
    wp.left_ax = left_ax;
    wp.left_ay = left_ay;
    wp.right_ax = right_ax;
    wp.right_ay = right_ay;
    wp.fovea_frac = fovea_frac_x;
    wp.fovea_frac_y = fovea_frac_y;
    wp.density_x = density_x;
    wp.density_y = density_y;
    const int8_t delta = (max_delta < 0)
        ? pyrolinkvr::hwcodec::DefaultMaxPeripheralQpDelta(enc->codec_id)
        : static_cast<int8_t>(std::clamp(max_delta, 0, 51));
    pyrolinkvr::BuildStereoWarpedQpDeltaMap(
        static_cast<uint32_t>(enc->width), static_cast<uint32_t>(enc->height),
        enc->qp_block_size, wp, delta, enc->qp_delta_map);
}

HWCODEC_API void hwenc_set_bitrate(HwEncoderInstance* enc, int32_t bitrate_bps) {
    if (!enc || bitrate_bps <= 0) return;
    std::lock_guard<std::mutex> lk(enc->encode_mutex);
    enc->bitrate_bps = std::clamp(bitrate_bps, 2'000'000, 1'000'000'000);
    enc->last_reconfig_ms = GetTickCount64();
    if (enc->use_nvenc && enc->dev && enc->dev->nvenc_ok && enc->nvenc_session) {
        const uint32_t bps = static_cast<uint32_t>(enc->bitrate_bps);
        const uint32_t vbv = ComputeNvEncVbvBits(bps, enc->fps, enc->is_focus);
        enc->nvenc_config.rcParams.averageBitRate = bps;
        enc->nvenc_config.rcParams.maxBitRate = bps;
        enc->nvenc_config.rcParams.vbvBufferSize = vbv;
        enc->nvenc_config.rcParams.vbvInitialDelay = vbv / 2u;
        NV_ENC_RECONFIGURE_PARAMS rp{};
        rp.version = NV_ENC_RECONFIGURE_PARAMS_VER;
        rp.reInitEncodeParams = enc->nvenc_init_params;
        rp.reInitEncodeParams.encodeConfig = &enc->nvenc_config;
        enc->dev->nvenc_fn.nvEncReconfigureEncoder(enc->nvenc_session, &rp);
        return;
    }
    if (enc->use_amf && enc->amf_enc.is_ready()) {
        enc->amf_enc.UpdateBitrate(enc->bitrate_bps);
        return;
    }
    const int64_t scaled_bps = std::clamp<int64_t>(
        (int64_t(enc->bitrate_bps) * enc->mft_fps) / std::max(1, enc->fps),
        1'000'000LL, 1'000'000'000LL);
    SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncCommonMeanBitRate, static_cast<uint32_t>(scaled_bps));
    SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncCommonMaxBitRate,
                   static_cast<uint32_t>(std::min<int64_t>(scaled_bps * 115 / 100, 1'500'000'000LL)));
    SetCodecApiUi4(enc->codec_api.Get(), CODECAPI_AVEncCommonBufferSize,
                   static_cast<uint32_t>(std::max<int64_t>((scaled_bps * 2LL) / std::max(1, enc->mft_fps), 131072LL)));
}

HWCODEC_API void hwenc_set_pre_encode_sharpen(HwEncoderInstance* enc, float strength) {
    if (!enc) return;
    const float clamped = std::isfinite(strength) ? std::clamp(strength, 0.0f, 0.40f) : 0.0f;
    enc->pre_encode_cas_strength.store(clamped, std::memory_order_relaxed);
}

HWCODEC_API void hwenc_set_hybrid_periph_mask(
    HwEncoderInstance* enc,
    int32_t enable_ham,
    int32_t enable_core,
    float core_x0,
    float core_y0,
    float core_x1,
    float core_y1) {
    if (!enc) return;
    const bool valid_rect = enable_core != 0 &&
                            std::isfinite(core_x0) && std::isfinite(core_y0) &&
                            std::isfinite(core_x1) && std::isfinite(core_y1) &&
                            (core_x1 > core_x0 + 0.04f) && (core_y1 > core_y0 + 0.04f);
    enc->hybrid_core_x0.store(valid_rect ? std::clamp(core_x0, 0.0f, 1.0f) : 0.0f, std::memory_order_relaxed);
    enc->hybrid_core_y0.store(valid_rect ? std::clamp(core_y0, 0.0f, 1.0f) : 0.0f, std::memory_order_relaxed);
    enc->hybrid_core_x1.store(valid_rect ? std::clamp(core_x1, 0.0f, 1.0f) : 0.0f, std::memory_order_relaxed);
    enc->hybrid_core_y1.store(valid_rect ? std::clamp(core_y1, 0.0f, 1.0f) : 0.0f, std::memory_order_relaxed);
    enc->hybrid_mask_core.store(valid_rect, std::memory_order_release);
    enc->hybrid_mask_ham.store(enable_ham != 0, std::memory_order_release);
}

HWCODEC_API int32_t hwenc_get_encoder_info(HwEncoderInstance* enc, char* out_buf, int32_t out_cap) {
    if (!enc || !out_buf || out_cap <= 0) return 0;
    const size_t n = std::min(enc->backend_info.size(), static_cast<size_t>(out_cap - 1));
    std::memcpy(out_buf, enc->backend_info.data(), n);
    out_buf[n] = '\0';
    return static_cast<int32_t>(n);
}

HWCODEC_API int32_t hwenc_is_async(HwEncoderInstance* enc) {
    return (enc && enc->use_nvenc && enc->nvenc_async_mode) ? 1 : 0;
}

static bool EnsureSharedTexSrv(HwEncoderDevice* dev, CachedSharedTex& st) {
    if (st.srv) return true;
    if (!dev || !st.tex) return false;
    D3D11_TEXTURE2D_DESC td{};
    st.tex->GetDesc(&td);
    D3D11_SHADER_RESOURCE_VIEW_DESC sd{};
    sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
    sd.Texture2D.MipLevels = 1;
    sd.Format = pyrolinkvr::hwcodec::D3D11YuvShaderConverter::ResolveSrvFormat(td.Format);
    return SUCCEEDED(dev->d3d->CreateShaderResourceView(st.tex.Get(), &sd, &st.srv)) && st.srv != nullptr;
}

static bool EnsureSharedFenceLocked(HwEncoderDevice* dev, const wchar_t* fence_handle_name) {
    if (!dev || !fence_handle_name || fence_handle_name[0] == L'\0' || !dev->d3d5 || !dev->ctx4) {
        return false;
    }
    if (dev->fence && dev->fence_name == fence_handle_name) {
        if (dev->fence->GetCompletedValue() != UINT64_MAX) {
            return true;
        }
        dev->fence.Reset();
    }
    const uint64_t now_ms = GetTickCount64();
    if (dev->fence_name == fence_handle_name && dev->last_fence_retry_ms != 0 &&
        (now_ms - dev->last_fence_retry_ms) < 500ULL) {
        return false;
    }
    dev->last_fence_retry_ms = now_ms;
    dev->fence.Reset();
    dev->fence_name = fence_handle_name;

    auto wide_to_utf8 = [](const std::wstring& w) -> std::string {
        if (w.empty()) return {};
        char buf[384]{};
        const int n = WideCharToMultiByte(
            CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()), buf, sizeof(buf) - 1, nullptr, nullptr);
        return (n > 0) ? std::string(buf, static_cast<size_t>(n)) : std::string();
    };

    HMODULE gdi32 = GetModuleHandleW(L"gdi32.dll");
    if (!gdi32) gdi32 = LoadLibraryW(L"gdi32.dll");
    auto fn_open_sync = gdi32
        ? reinterpret_cast<PFN_D3DKMTOpenSyncObjectNtHandleFromName>(
              GetProcAddress(gdi32, "D3DKMTOpenSyncObjectNtHandleFromName"))
        : nullptr;
    if (!fn_open_sync) {
        dev->fence_diag = "failed: gdi32!D3DKMTOpenSyncObjectNtHandleFromName unavailable";
        return false;
    }

    DWORD session_id = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &session_id);
    const auto nt_paths = pyrolinkvr::hwcodec::BuildSharedFenceNtPaths(
        std::wstring(fence_handle_name), static_cast<uint32_t>(session_id));
    const DWORD access_candidates[] = {
        kD3dddiSyncObjectAllAccess,
        SYNCHRONIZE | kD3dddiSyncObjectWait,
        GENERIC_ALL,
    };

    LONG last_status = -1;
    HRESULT last_hr = S_OK;
    std::wstring last_path = nt_paths.empty() ? std::wstring(fence_handle_name) : nt_paths.front();
    for (const auto& nt_path : nt_paths) {
        if (nt_path.empty() || nt_path.size() * sizeof(wchar_t) >= 0xFFFEu) continue;
        std::wstring path_buf = nt_path;
        NtUnicodeString ustr{};
        ustr.Length = static_cast<USHORT>(path_buf.size() * sizeof(wchar_t));
        ustr.MaximumLength = static_cast<USHORT>((path_buf.size() + 1u) * sizeof(wchar_t));
        ustr.Buffer = path_buf.data();

        for (DWORD access : access_candidates) {
            for (int ci_pass = 0; ci_pass < 2; ++ci_pass) {
                NtObjectAttributes oa{};
                oa.Length = sizeof(NtObjectAttributes);
                oa.RootDirectory = nullptr;
                oa.ObjectName = &ustr;
                oa.Attributes = (ci_pass == 0) ? 0u : kNtObjCaseInsensitive;
                oa.SecurityDescriptor = nullptr;
                oa.SecurityQualityOfService = nullptr;

                D3dKmtOpenSyncObjectNtHandleFromName req{};
                req.dwDesiredAccess = access;
                req.pObjAttrib = &oa;
                req.hNtHandle = nullptr;

                last_path = nt_path;
                const LONG st = fn_open_sync(&req);
                last_status = st;
                if (st == 0 && req.hNtHandle != nullptr) {
                    ComPtr<ID3D11Fence> opened;
                    const HRESULT hr = dev->d3d5->OpenSharedFence(
                        req.hNtHandle, __uuidof(ID3D11Fence),
                        reinterpret_cast<void**>(opened.GetAddressOf()));
                    CloseHandle(req.hNtHandle);
                    last_hr = hr;
                    if (SUCCEEDED(hr) && opened) {
                        dev->fence = std::move(opened);
                        const uint64_t cur_val = dev->fence->GetCompletedValue();
                        char diag[384]{};
                        std::snprintf(
                            diag, sizeof(diag),
                            "ok via D3DKMT+OpenSharedFence (path=%s access=0x%06X completed=%llu)",
                            wide_to_utf8(nt_path).c_str(),
                            static_cast<unsigned>(access),
                            static_cast<unsigned long long>(cur_val));
                        dev->fence_diag = diag;
                        return true;
                    }
                }
                if (st != kNtStatusObjectNameNotFound) break;
            }
        }
    }
    char diag[384]{};
    std::snprintf(
        diag, sizeof(diag),
        "FAILED via D3DKMT+OpenSharedFence (path=%s session=%u ntstatus=0x%08X hr=0x%08X)",
        wide_to_utf8(last_path).c_str(),
        static_cast<unsigned>(session_id),
        static_cast<unsigned>(last_status),
        static_cast<unsigned>(last_hr));
    dev->fence_diag = diag;
    return false;
}

HWCODEC_API int32_t hwenc_prepare_d3d11_shared_batch(
    HwEncoderDevice* dev,
    const wchar_t* shared_handle_name,
    const wchar_t* fence_handle_name,
    uint64_t fence_value,
    const HwBatchViewPrep* views,
    int32_t view_count) {
    if (!dev || !shared_handle_name || !views || view_count <= 0 || view_count > 8) return -1;
    std::lock_guard<std::mutex> dlk(dev->d3d_mutex);

    std::wstring key(shared_handle_name);
    auto it = dev->shared_cache.find(key);
    if (it == dev->shared_cache.end()) {
        ComPtr<ID3D11Device1> d3d1;
        if (FAILED(dev->d3d.As(&d3d1))) return -10;
        CachedSharedTex entry{};
        HRESULT hr = d3d1->OpenSharedResourceByName(
            shared_handle_name, DXGI_SHARED_RESOURCE_READ,
            __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(entry.tex.GetAddressOf()));
        if (FAILED(hr) || !entry.tex) return -11;
        entry.tex.As(&entry.km);
        D3D11_TEXTURE2D_DESC td{};
        entry.tex->GetDesc(&td);
        entry.w = td.Width;
        entry.h = td.Height;
        it = dev->shared_cache.emplace(std::move(key), std::move(entry)).first;
    }
    CachedSharedTex& st = it->second;

    // Single GPU fence wait for all views in this frame.
    if (fence_handle_name && fence_value != 0 && EnsureSharedFenceLocked(dev, fence_handle_name)) {
        dev->ctx4->Wait(dev->fence.Get(), fence_value);
    }

    // Fast path: direct 2-pass HLSL BGRA -> NV12/P010 shader directly from the shared stereo SRV!
    // Eliminates 4 intermediate BGRA textures, 4 CopySubresourceRegion copies, and all 4096-px VP limits.
    bool all_shader_ready = dev->yuv_shader.is_ready() && EnsureSharedTexSrv(dev, st);
    for (int32_t i = 0; i < view_count && all_shader_ready; ++i) {
        HwEncoderInstance* enc = views[i].enc;
        if (!enc || enc->dev != dev || !enc->yuv_rtv_y || !enc->yuv_rtv_uv) {
            all_shader_ready = false;
        }
    }

    const bool locked_km = (st.km && SUCCEEDED(st.km->AcquireSync(0, 50)));
    if (all_shader_ready) {
        for (int32_t i = 0; i < view_count; ++i) {
            HwEncoderInstance* enc = views[i].enc;
            const int32_t rw = std::clamp((views[i].src_w > 0) ? views[i].src_w : static_cast<int32_t>(st.w), 2, static_cast<int32_t>(st.w));
            const int32_t rh = std::clamp((views[i].src_h > 0) ? views[i].src_h : static_cast<int32_t>(st.h), 2, static_cast<int32_t>(st.h));
            const uint32_t cx = static_cast<uint32_t>(std::clamp(views[i].src_x, 0, static_cast<int32_t>(st.w) - rw));
            const uint32_t cy = static_cast<uint32_t>(std::clamp(views[i].src_y, 0, static_cast<int32_t>(st.h) - rh));
            if (!dev->yuv_shader.ConvertSubrect(
                    dev->ctx.Get(), st.srv.Get(), st.w, st.h,
                    cx, cy, static_cast<uint32_t>(rw), static_cast<uint32_t>(rh),
                    enc->yuv_rtv_y.Get(), enc->yuv_rtv_uv.Get(),
                    static_cast<uint32_t>(enc->width), static_cast<uint32_t>(enc->height))) {
                if (locked_km) st.km->ReleaseSync(0);
                dev->shared_cache.erase(it);
                return -14;
            }
        }
        if (locked_km) st.km->ReleaseSync(0);
        dev->ctx->Flush();
        return 0;
    }

    // Legacy fallback if shader RTVs are unavailable: VideoProcessor path.
    struct ClampedRect { UINT cw; UINT ch; };
    ClampedRect rects[8]{};
    for (int32_t i = 0; i < view_count; ++i) {
        HwEncoderInstance* enc = views[i].enc;
        if (!enc || enc->dev != dev) {
            if (locked_km) st.km->ReleaseSync(0);
            return -1;
        }
        const int32_t rw = std::clamp((views[i].src_w > 0) ? views[i].src_w : static_cast<int32_t>(st.w), 2, static_cast<int32_t>(st.w));
        const int32_t rh = std::clamp((views[i].src_h > 0) ? views[i].src_h : static_cast<int32_t>(st.h), 2, static_cast<int32_t>(st.h));
        const UINT cx = static_cast<UINT>(std::clamp(views[i].src_x, 0, static_cast<int32_t>(st.w) - rw));
        const UINT cy = static_cast<UINT>(std::clamp(views[i].src_y, 0, static_cast<int32_t>(st.h) - rh));
        const UINT cw = static_cast<UINT>(rw);
        const UINT ch = static_cast<UINT>(rh);
        rects[i] = {cw, ch};

        if (!enc->cpu_bgra_tex || enc->cpu_w != cw || enc->cpu_h != ch) {
            enc->cpu_bgra_tex.Reset();
            enc->cpu_bgra_srv.Reset();
            enc->cpu_vp_in.Reset();
            D3D11_TEXTURE2D_DESC td{};
            td.Width = cw;
            td.Height = ch;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            if (FAILED(dev->d3d->CreateTexture2D(&td, nullptr, &enc->cpu_bgra_tex))) {
                if (locked_km) st.km->ReleaseSync(0);
                return -15;
            }
            enc->cpu_w = cw;
            enc->cpu_h = ch;
        }

        D3D11_BOX src_box{cx, cy, 0, cx + cw, cy + ch, 1};
        dev->ctx->CopySubresourceRegion(
            enc->cpu_bgra_tex.Get(), 0, 0, 0, 0,
            st.tex.Get(), 0, &src_box);
    }
    if (locked_km) st.km->ReleaseSync(0);

    for (int32_t i = 0; i < view_count; ++i) {
        HwEncoderInstance* enc = views[i].enc;
        const UINT cw = rects[i].cw;
        const UINT ch = rects[i].ch;
        if (!EnsureVideoProcessor(enc, cw, ch)) return -12;
        if (!enc->cpu_vp_in) {
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
            ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            ivd.Texture2D.MipSlice = 0;
            if (FAILED(dev->video_dev->CreateVideoProcessorInputView(
                    enc->cpu_bgra_tex.Get(), enc->vp_enum.Get(), &ivd, &enc->cpu_vp_in))) {
                return -13;
            }
        }
        RECT src_rect{0, 0, static_cast<LONG>(cw), static_cast<LONG>(ch)};
        RECT dst_rect{0, 0, enc->width, enc->height};
        dev->video_ctx->VideoProcessorSetStreamSourceRect(enc->vp.Get(), 0, TRUE, &src_rect);
        dev->video_ctx->VideoProcessorSetStreamDestRect(enc->vp.Get(), 0, TRUE, &dst_rect);

        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = enc->cpu_vp_in.Get();
        if (FAILED(dev->video_ctx->VideoProcessorBlt(enc->vp.Get(), enc->vp_out.Get(), 0, 1, &stream))) {
            return -14;
        }
    }
    dev->ctx->Flush();
    return 0;
}

HWCODEC_API int32_t hwenc_encode_prepared(
    HwEncoderInstance* enc,
    int32_t target_bitrate_bps,
    uint8_t* out_buf,
    int32_t out_cap,
    int32_t* out_is_keyframe) {
    if (!enc || !enc->dev || !out_buf || out_cap <= 0) return -1;
    std::lock_guard<std::mutex> elk(enc->encode_mutex);
    return RunMftEncode(enc, target_bitrate_bps, out_buf, out_cap, out_is_keyframe);
}

HWCODEC_API int32_t hwenc_encode_d3d11_shared(
    HwEncoderInstance* enc,
    const wchar_t* shared_handle_name,
    const wchar_t* fence_handle_name,
    uint64_t fence_value,
    int32_t src_x,
    int32_t src_y,
    int32_t src_w,
    int32_t src_h,
    int32_t target_bitrate_bps,
    uint8_t* out_buf,
    int32_t out_cap,
    int32_t* out_is_keyframe) {
    if (!enc || !enc->dev || !shared_handle_name || !out_buf || out_cap <= 0) return -1;
    std::lock_guard<std::mutex> elk(enc->encode_mutex);

    {
        std::lock_guard<std::mutex> dlk(enc->dev->d3d_mutex);
        std::wstring key(shared_handle_name);
        auto it = enc->dev->shared_cache.find(key);
        if (it == enc->dev->shared_cache.end()) {
            ComPtr<ID3D11Device1> d3d1;
            if (FAILED(enc->dev->d3d.As(&d3d1))) return -10;
            CachedSharedTex entry{};
            HRESULT hr = d3d1->OpenSharedResourceByName(
                shared_handle_name, DXGI_SHARED_RESOURCE_READ,
                __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(entry.tex.GetAddressOf()));
            if (FAILED(hr) || !entry.tex) return -11;
            entry.tex.As(&entry.km);
            D3D11_TEXTURE2D_DESC td{};
            entry.tex->GetDesc(&td);
            entry.w = td.Width;
            entry.h = td.Height;
            it = enc->dev->shared_cache.emplace(std::move(key), std::move(entry)).first;
        }
        CachedSharedTex& st = it->second;

        // Wait on shared D3D11 fence if provided (zero-copy GPU sync with SteamVR compositor).
        if (fence_handle_name && fence_value != 0 && EnsureSharedFenceLocked(enc->dev, fence_handle_name)) {
            enc->dev->ctx4->Wait(enc->dev->fence.Get(), fence_value);
        }

        const bool locked_km = (st.km && SUCCEEDED(st.km->AcquireSync(0, 50)));
        const int32_t rw = std::clamp((src_w > 0) ? src_w : static_cast<int32_t>(st.w), 2, static_cast<int32_t>(st.w));
        const int32_t rh = std::clamp((src_h > 0) ? src_h : static_cast<int32_t>(st.h), 2, static_cast<int32_t>(st.h));
        const UINT cx = static_cast<UINT>(std::clamp(src_x, 0, static_cast<int32_t>(st.w) - rw));
        const UINT cy = static_cast<UINT>(std::clamp(src_y, 0, static_cast<int32_t>(st.h) - rh));
        const UINT cw = static_cast<UINT>(rw);
        const UINT ch = static_cast<UINT>(rh);

        // Copy only this view's sub-rectangle [cx, cy, cw, ch] into a per-encoder BGRA texture
        // via GPU CopySubresourceRegion. This guarantees (1) each encoder's VideoProcessorInputView
        // matches its own vp_enum, and (2) wide side-by-side stereo surfaces (e.g. 7120x3844) never
        // exceed the D3D11 VideoProcessor's 4096-px input width limit.
        if (!enc->cpu_bgra_tex || enc->cpu_w != cw || enc->cpu_h != ch) {
            enc->cpu_bgra_tex.Reset();
            enc->cpu_vp_in.Reset();
            D3D11_TEXTURE2D_DESC td{};
            td.Width = cw;
            td.Height = ch;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            if (FAILED(enc->dev->d3d->CreateTexture2D(&td, nullptr, &enc->cpu_bgra_tex))) {
                if (locked_km) st.km->ReleaseSync(0);
                return -15;
            }
            enc->cpu_w = cw;
            enc->cpu_h = ch;
        }

        D3D11_BOX src_box{cx, cy, 0, cx + cw, cy + ch, 1};
        enc->dev->ctx->CopySubresourceRegion(
            enc->cpu_bgra_tex.Get(), 0, 0, 0, 0,
            st.tex.Get(), 0, &src_box);
        if (locked_km) st.km->ReleaseSync(0);

        if (!EnsureVideoProcessor(enc, cw, ch)) return -12;
        if (!enc->cpu_vp_in) {
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
            ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            ivd.Texture2D.MipSlice = 0;
            if (FAILED(enc->dev->video_dev->CreateVideoProcessorInputView(
                    enc->cpu_bgra_tex.Get(), enc->vp_enum.Get(), &ivd, &enc->cpu_vp_in))) {
                return -13;
            }
        }

        RECT src_rect{0, 0, static_cast<LONG>(cw), static_cast<LONG>(ch)};
        RECT dst_rect{0, 0, enc->width, enc->height};
        enc->dev->video_ctx->VideoProcessorSetStreamSourceRect(enc->vp.Get(), 0, TRUE, &src_rect);
        enc->dev->video_ctx->VideoProcessorSetStreamDestRect(enc->vp.Get(), 0, TRUE, &dst_rect);

        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = enc->cpu_vp_in.Get();
        HRESULT hr = enc->dev->video_ctx->VideoProcessorBlt(
            enc->vp.Get(), enc->vp_out.Get(), 0, 1, &stream);
        if (FAILED(hr)) return -14;
        enc->dev->ctx->Flush();
    }

    return RunMftEncode(enc, target_bitrate_bps, out_buf, out_cap, out_is_keyframe);
}

HWCODEC_API int32_t hwenc_encode_bgra(
    HwEncoderInstance* enc,
    const uint8_t* bgra,
    int32_t bgra_width,
    int32_t bgra_height,
    int32_t bgra_stride,
    int32_t src_x,
    int32_t src_y,
    int32_t src_w,
    int32_t src_h,
    int32_t target_bitrate_bps,
    uint8_t* out_buf,
    int32_t out_cap,
    int32_t* out_is_keyframe) {
    if (!enc || !enc->dev || !bgra || bgra_width < 2 || bgra_height < 2 || !out_buf || out_cap <= 0) return -1;
    std::lock_guard<std::mutex> elk(enc->encode_mutex);

    {
        std::lock_guard<std::mutex> dlk(enc->dev->d3d_mutex);
        const uint32_t w = static_cast<uint32_t>(bgra_width);
        const uint32_t h = static_cast<uint32_t>(bgra_height);
        if (!enc->cpu_bgra_tex || enc->cpu_w != w || enc->cpu_h != h) {
            enc->cpu_bgra_tex.Reset();
            enc->cpu_bgra_srv.Reset();
            enc->cpu_vp_in.Reset();
            D3D11_TEXTURE2D_DESC td{};
            td.Width = w;
            td.Height = h;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            if (FAILED(enc->dev->d3d->CreateTexture2D(&td, nullptr, &enc->cpu_bgra_tex))) return -20;
            enc->cpu_w = w;
            enc->cpu_h = h;
        }
        enc->dev->ctx->UpdateSubresource(
            enc->cpu_bgra_tex.Get(), 0, nullptr, bgra, static_cast<UINT>(bgra_stride), 0);

        const int32_t rw = std::clamp((src_w > 0) ? src_w : bgra_width, 2, bgra_width);
        const int32_t rh = std::clamp((src_h > 0) ? src_h : bgra_height, 2, bgra_height);
        const uint32_t cx = static_cast<uint32_t>(std::clamp(src_x, 0, bgra_width - rw));
        const uint32_t cy = static_cast<uint32_t>(std::clamp(src_y, 0, bgra_height - rh));
        if (enc->dev->yuv_shader.is_ready() && enc->yuv_rtv_y && enc->yuv_rtv_uv) {
            if (!enc->cpu_bgra_srv) {
                D3D11_SHADER_RESOURCE_VIEW_DESC sd{};
                sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
                sd.Texture2D.MipLevels = 1;
                sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                enc->dev->d3d->CreateShaderResourceView(enc->cpu_bgra_tex.Get(), &sd, &enc->cpu_bgra_srv);
            }
            if (enc->cpu_bgra_srv &&
                enc->dev->yuv_shader.ConvertSubrect(
                    enc->dev->ctx.Get(), enc->cpu_bgra_srv.Get(), w, h,
                    cx, cy, static_cast<uint32_t>(rw), static_cast<uint32_t>(rh),
                    enc->yuv_rtv_y.Get(), enc->yuv_rtv_uv.Get(),
                    static_cast<uint32_t>(enc->width), static_cast<uint32_t>(enc->height))) {
                enc->dev->ctx->Flush();
                goto bgra_convert_done;
            }
        }

        if (!EnsureVideoProcessor(enc, w, h)) return -21;
        if (!enc->cpu_vp_in) {
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
            ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            ivd.Texture2D.MipSlice = 0;
            if (FAILED(enc->dev->video_dev->CreateVideoProcessorInputView(
                    enc->cpu_bgra_tex.Get(), enc->vp_enum.Get(), &ivd, &enc->cpu_vp_in))) {
                return -22;
            }
        }

        RECT src_rect{static_cast<LONG>(cx), static_cast<LONG>(cy), static_cast<LONG>(cx + rw), static_cast<LONG>(cy + rh)};
        RECT dst_rect{0, 0, enc->width, enc->height};
        enc->dev->video_ctx->VideoProcessorSetStreamSourceRect(enc->vp.Get(), 0, TRUE, &src_rect);
        enc->dev->video_ctx->VideoProcessorSetStreamDestRect(enc->vp.Get(), 0, TRUE, &dst_rect);

        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = enc->cpu_vp_in.Get();
        if (FAILED(enc->dev->video_ctx->VideoProcessorBlt(
                enc->vp.Get(), enc->vp_out.Get(), 0, 1, &stream))) {
            return -23;
        }
        enc->dev->ctx->Flush();
    }
bgra_convert_done:

    return RunMftEncode(enc, target_bitrate_bps, out_buf, out_cap, out_is_keyframe);
}

HWCODEC_API int32_t hwenc_prepare_d3d11_foveated_stereo_slot(
    HwEncoderInstance* enc,
    int32_t slot,
    const wchar_t* shared_handle_name,
    const wchar_t* fence_handle_name,
    uint64_t fence_value,
    float left_ax,
    float left_ay,
    float right_ax,
    float right_ay,
    float fovea_frac_x,
    float fovea_frac_y,
    float density_x,
    float density_y) {
    const int s = (slot & 1);
    if (!enc || !enc->dev || !shared_handle_name || !enc->yuv_rtv_y_slots[s] || !enc->yuv_rtv_uv_slots[s]) return -1;
    HwEncoderDevice* dev = enc->dev;
    if (!dev->yuv_shader.is_ready()) return -12;
    std::lock_guard<std::mutex> dlk(dev->d3d_mutex);

    std::wstring key(shared_handle_name);
    auto it = dev->shared_cache.find(key);
    if (it == dev->shared_cache.end()) {
        ComPtr<ID3D11Device1> d3d1;
        if (FAILED(dev->d3d.As(&d3d1))) return -10;
        CachedSharedTex entry{};
        HRESULT hr = d3d1->OpenSharedResourceByName(
            shared_handle_name, DXGI_SHARED_RESOURCE_READ,
            __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(entry.tex.GetAddressOf()));
        if (FAILED(hr) || !entry.tex) return -11;
        entry.tex.As(&entry.km);
        D3D11_TEXTURE2D_DESC td{};
        entry.tex->GetDesc(&td);
        entry.w = td.Width;
        entry.h = td.Height;
        it = dev->shared_cache.emplace(std::move(key), std::move(entry)).first;
    }
    CachedSharedTex& st = it->second;
    if (!EnsureSharedTexSrv(dev, st)) {
        dev->shared_cache.erase(it);
        return -13;
    }

    if (fence_handle_name && fence_value != 0 && EnsureSharedFenceLocked(dev, fence_handle_name)) {
        dev->ctx4->Wait(dev->fence.Get(), fence_value);
    }

    const bool locked_km = (st.km && SUCCEEDED(st.km->AcquireSync(0, 50)));
    const bool ok = dev->yuv_shader.ConvertFoveatedStereoWarp(
        dev->ctx.Get(), st.srv.Get(), st.w, st.h,
        left_ax, left_ay, right_ax, right_ay, fovea_frac_x, density_x, density_y,
        enc->yuv_rtv_y_slots[s].Get(), enc->yuv_rtv_uv_slots[s].Get(),
        static_cast<uint32_t>(enc->width), static_cast<uint32_t>(enc->height),
        enc->pre_encode_cas_strength.load(std::memory_order_relaxed),
        fovea_frac_y,
        enc->hybrid_mask_ham.load(std::memory_order_acquire),
        enc->hybrid_mask_core.load(std::memory_order_acquire),
        enc->hybrid_core_x0.load(std::memory_order_relaxed),
        enc->hybrid_core_y0.load(std::memory_order_relaxed),
        enc->hybrid_core_x1.load(std::memory_order_relaxed),
        enc->hybrid_core_y1.load(std::memory_order_relaxed));
    if (locked_km) st.km->ReleaseSync(0);
    if (!ok) {
        dev->shared_cache.erase(it);
        return -14;
    }
    if (dev->warp_fence && dev->ctx4) {
        const uint64_t wval = ++dev->warp_fence_seq;
        dev->ctx4->Signal(dev->warp_fence.Get(), wval);
        enc->warp_slot_fence_val[s] = wval;
    } else {
        enc->warp_slot_fence_val[s] = 0;
    }
    dev->ctx->Flush();
    return 0;
}

HWCODEC_API int32_t hwenc_prepare_d3d11_foveated_stereo(
    HwEncoderInstance* enc,
    const wchar_t* shared_handle_name,
    const wchar_t* fence_handle_name,
    uint64_t fence_value,
    float left_ax,
    float left_ay,
    float right_ax,
    float right_ay,
    float fovea_frac_x,
    float fovea_frac_y,
    float density_x,
    float density_y) {
    return hwenc_prepare_d3d11_foveated_stereo_slot(
        enc, 0, shared_handle_name, fence_handle_name, fence_value,
        left_ax, left_ay, right_ax, right_ay, fovea_frac_x, fovea_frac_y, density_x, density_y);
}

HWCODEC_API int32_t hwenc_submit_prepared_async(
    HwEncoderInstance* enc,
    int32_t slot,
    int32_t target_bitrate_bps) {
    if (!enc || !enc->dev) return -1;
    const int s = (slot & 1);
    if (!enc->use_nvenc || !enc->nvenc_async_mode || !enc->nvenc_session ||
        !enc->nvenc_reg_slots[s] || !enc->nvenc_bitstream_slots[s] || !enc->nvenc_event_slots[s]) {
        return 0; // Non-async backend (AMF/MFT/sync NVENC): finish worker runs sync encode.
    }
    std::lock_guard<std::mutex> elk(enc->encode_mutex);
    auto& fn = enc->dev->nvenc_fn;
    const int other = s ^ 1;
    const uint64_t now_ms = GetTickCount64();
    if (!enc->nvenc_slot_in_flight[other] &&
        ShouldReconfigureBitrate(enc->bitrate_bps, target_bitrate_bps, now_ms, enc->last_reconfig_ms)) {
        enc->bitrate_bps = std::clamp(target_bitrate_bps, 2'000'000, 1'000'000'000);
        enc->last_reconfig_ms = now_ms;
        const uint32_t bps = static_cast<uint32_t>(enc->bitrate_bps);
        const uint32_t vbv = ComputeNvEncVbvBits(bps, enc->fps, enc->is_focus);
        enc->nvenc_config.rcParams.averageBitRate = bps;
        enc->nvenc_config.rcParams.maxBitRate = bps;
        enc->nvenc_config.rcParams.vbvBufferSize = vbv;
        enc->nvenc_config.rcParams.vbvInitialDelay = vbv / 2u;
        NV_ENC_RECONFIGURE_PARAMS rp{};
        rp.version = NV_ENC_RECONFIGURE_PARAMS_VER;
        rp.reInitEncodeParams = enc->nvenc_init_params;
        rp.reInitEncodeParams.encodeConfig = &enc->nvenc_config;
        fn.nvEncReconfigureEncoder(enc->nvenc_session, &rp);
    }
    // D3D11 + NVENC on the same ID3D11Device automatically orders nvEncEncodePicture behind
    // the flushed ctx4->Wait(shared_fence) + HLSL warp draw on nv12_tex_slots[s] on the GPU,
    // avoiding a CPU stall and keeping warp_fence_event exclusive to hwenc_finish_async.
    if (enc->nvenc_mapped_slots[s]) {
        fn.nvEncUnmapInputResource(enc->nvenc_session, enc->nvenc_mapped_slots[s]);
        enc->nvenc_mapped_slots[s] = nullptr;
    }
    NV_ENC_MAP_INPUT_RESOURCE map_res{};
    map_res.version = NV_ENC_MAP_INPUT_RESOURCE_VER;
    map_res.registeredResource = enc->nvenc_reg_slots[s];
    if (fn.nvEncMapInputResource(enc->nvenc_session, &map_res) != NV_ENC_SUCCESS) {
        return -30;
    }
    enc->nvenc_mapped_slots[s] = map_res.mappedResource;

    const uint64_t next_idx = static_cast<uint64_t>(std::max<int64_t>(0, enc->frame_index));
    const bool periodic_idr = pyrolinkvr::hwcodec::ShouldTriggerPeriodicIdr(
        next_idx, enc->last_idr_frame_idx, enc->periodic_idr_interval_frames);
    const bool want_idr = enc->force_keyframe.exchange(false, std::memory_order_acq_rel) ||
                          (enc->frame_index == 0) || periodic_idr;
    ResetEvent(enc->nvenc_event_slots[s]);
    NV_ENC_PIC_PARAMS pic{};
    pic.version = NV_ENC_PIC_PARAMS_VER;
    pic.inputWidth = static_cast<uint32_t>(enc->width);
    pic.inputHeight = static_cast<uint32_t>(enc->height);
    pic.inputPitch = static_cast<uint32_t>(enc->width);
    pic.inputBuffer = map_res.mappedResource;
    pic.outputBitstream = enc->nvenc_bitstream_slots[s];
    pic.bufferFmt = map_res.mappedBufferFmt;
    pic.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
    pic.frameIdx = static_cast<uint32_t>(enc->frame_index++);
    pic.inputTimeStamp = static_cast<uint64_t>(pic.frameIdx);
    pic.inputDuration = 1;
    pic.completionEvent = enc->nvenc_event_slots[s];
    if (want_idr) {
        pic.encodePicFlags = NV_ENC_PIC_FLAG_FORCEIDR | NV_ENC_PIC_FLAG_OUTPUT_SPSPPS;
        enc->last_idr_frame_idx = static_cast<uint64_t>(pic.frameIdx);
    }
    if (enc->qp_map_enabled && !enc->qp_delta_map.empty()) {
        pic.qpDeltaMap = enc->qp_delta_map.data();
        pic.qpDeltaMapSize = static_cast<uint32_t>(enc->qp_delta_map.size());
    }

    LARGE_INTEGER qpc{};
    QueryPerformanceCounter(&qpc);
    NVENCSTATUS st = fn.nvEncEncodePicture(enc->nvenc_session, &pic);
    if (st != NV_ENC_SUCCESS) {
        fn.nvEncUnmapInputResource(enc->nvenc_session, enc->nvenc_mapped_slots[s]);
        enc->nvenc_mapped_slots[s] = nullptr;
        enc->nvenc_slot_in_flight[s] = false;
        return (st == NV_ENC_ERR_NEED_MORE_INPUT) ? 0 : -31;
    }
    enc->nvenc_slot_submit_qpc[s] = qpc.QuadPart;
    enc->nvenc_slot_in_flight[s] = true;
    return 1;
}

HWCODEC_API int32_t hwenc_finish_async(
    HwEncoderInstance* enc,
    int32_t slot,
    int32_t target_bitrate_bps,
    const wchar_t* fence_handle_name,
    uint64_t fence_value,
    uint8_t* out_buf,
    int32_t out_cap,
    int32_t* out_is_keyframe,
    double* out_fence_wait_ms,
    double* out_warp_ms,
    double* out_encode_ms) {
    if (out_is_keyframe) *out_is_keyframe = 0;
    if (out_fence_wait_ms) *out_fence_wait_ms = 0.0;
    if (out_warp_ms) *out_warp_ms = 0.0;
    if (out_encode_ms) *out_encode_ms = 0.0;
    if (!enc || !enc->dev || !out_buf || out_cap <= 0) return -1;
    const int s = (slot & 1);
    LARGE_INTEGER freq{}, t_start{}, t_after_fence{}, t_after_warp{}, t_done{};
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&t_start);
    t_after_fence = t_start;
    t_after_warp = t_start;

    // 1. Wait concurrently on the shared SteamVR/game D3D11Fence (0 added GPU latency).
    if (fence_handle_name && fence_value != 0 && enc->dev->fence_wait_event) {
        ComPtr<ID3D11Fence> fence_ref;
        {
            std::lock_guard<std::mutex> dlk(enc->dev->d3d_mutex);
            if (enc->dev->fence && enc->dev->fence_name == fence_handle_name) {
                fence_ref = enc->dev->fence;
            }
        }
        if (fence_ref && fence_ref->GetCompletedValue() < fence_value) {
            ResetEvent(enc->dev->fence_wait_event);
            if (SUCCEEDED(fence_ref->SetEventOnCompletion(fence_value, enc->dev->fence_wait_event))) {
                WaitForSingleObject(enc->dev->fence_wait_event, 50);
            }
        }
        QueryPerformanceCounter(&t_after_fence);
        if (out_fence_wait_ms && freq.QuadPart > 0) {
            *out_fence_wait_ms = std::max(0.0, double(t_after_fence.QuadPart - t_start.QuadPart) * 1000.0 / double(freq.QuadPart));
        }
    }

    // 2. Wait concurrently on our local D3D11 warp_fence (0 added GPU latency; NVENC is
    //    already waiting on this exact NV12 surface) to isolate real D3D11 warp GPU ms
    //    from pure NVENC silicon encode ms.
    t_after_warp = t_after_fence;
    const uint64_t wval = enc->warp_slot_fence_val[s];
    if (wval != 0 && enc->dev->warp_fence && enc->dev->warp_fence_event) {
        if (enc->dev->warp_fence->GetCompletedValue() < wval) {
            ResetEvent(enc->dev->warp_fence_event);
            if (SUCCEEDED(enc->dev->warp_fence->SetEventOnCompletion(wval, enc->dev->warp_fence_event))) {
                WaitForSingleObject(enc->dev->warp_fence_event, 50);
            }
        }
        QueryPerformanceCounter(&t_after_warp);
        if (out_warp_ms && freq.QuadPart > 0) {
            *out_warp_ms = std::max(0.0, double(t_after_warp.QuadPart - t_after_fence.QuadPart) * 1000.0 / double(freq.QuadPart));
        }
    }

    if (!enc->use_nvenc || !enc->nvenc_async_mode || !enc->nvenc_slot_in_flight[s]) {
        // Non-async backend (AMF/MFT/sync NVENC): encode on this background worker thread.
        std::lock_guard<std::mutex> elk(enc->encode_mutex);
        auto prev_tex = enc->nv12_tex;
        void* prev_reg = enc->nvenc_reg;
        if (enc->nv12_tex_slots[s]) enc->nv12_tex = enc->nv12_tex_slots[s];
        if (enc->nvenc_reg_slots[s]) enc->nvenc_reg = enc->nvenc_reg_slots[s];
        const int32_t n = RunMftEncode(enc, target_bitrate_bps, out_buf, out_cap, out_is_keyframe);
        enc->nv12_tex = prev_tex;
        enc->nvenc_reg = prev_reg;
        QueryPerformanceCounter(&t_done);
        if (out_encode_ms && freq.QuadPart > 0) {
            *out_encode_ms = std::max(0.0, double(t_done.QuadPart - t_after_warp.QuadPart) * 1000.0 / double(freq.QuadPart));
        }
        return n;
    }

    // Wait for NVENC completion event WITHOUT holding encode_mutex so capture thread can
    // prepare/submit the opposite slot concurrently.
    const DWORD wr = WaitForSingleObject(enc->nvenc_event_slots[s], 100);
    int32_t copied = -32;
    {
        std::lock_guard<std::mutex> elk(enc->encode_mutex);
        auto& fn = enc->dev->nvenc_fn;
        if (wr == WAIT_OBJECT_0) {
            NV_ENC_LOCK_BITSTREAM lb{};
            lb.version = NV_ENC_LOCK_BITSTREAM_VER;
            lb.outputBitstream = enc->nvenc_bitstream_slots[s];
            if (fn.nvEncLockBitstream(enc->nvenc_session, &lb) == NV_ENC_SUCCESS) {
                if (lb.pictureType == NV_ENC_PIC_TYPE_IDR || lb.pictureType == NV_ENC_PIC_TYPE_I) {
                    if (out_is_keyframe) *out_is_keyframe = 1;
                }
                if (lb.bitstreamSizeInBytes > 0) {
                    if (static_cast<int32_t>(lb.bitstreamSizeInBytes) <= out_cap) {
                        std::memcpy(out_buf, lb.bitstreamBufferPtr, lb.bitstreamSizeInBytes);
                        copied = static_cast<int32_t>(lb.bitstreamSizeInBytes);
                    } else {
                        copied = -7;
                    }
                } else {
                    copied = 0;
                }
                fn.nvEncUnlockBitstream(enc->nvenc_session, enc->nvenc_bitstream_slots[s]);
            }
        }
        if (enc->nvenc_mapped_slots[s]) {
            fn.nvEncUnmapInputResource(enc->nvenc_session, enc->nvenc_mapped_slots[s]);
            enc->nvenc_mapped_slots[s] = nullptr;
        }
        enc->nvenc_slot_in_flight[s] = false;
    }
    QueryPerformanceCounter(&t_done);
    if (out_encode_ms && freq.QuadPart > 0) {
        const int64_t enc_origin = std::max(t_after_warp.QuadPart, enc->nvenc_slot_submit_qpc[s]);
        *out_encode_ms = std::max(0.0, double(t_done.QuadPart - enc_origin) * 1000.0 / double(freq.QuadPart));
    }
    return copied;
}

HWCODEC_API int32_t hwenc_encode_bgra_foveated_stereo(
    HwEncoderInstance* enc,
    const uint8_t* bgra,
    int32_t bgra_width,
    int32_t bgra_height,
    int32_t bgra_stride,
    float left_ax,
    float left_ay,
    float right_ax,
    float right_ay,
    float fovea_frac_x,
    float fovea_frac_y,
    float density_x,
    float density_y,
    int32_t target_bitrate_bps,
    uint8_t* out_buf,
    int32_t out_cap,
    int32_t* out_is_keyframe) {
    if (!enc || !enc->dev || !bgra || bgra_width < 4 || bgra_height < 2 || !out_buf || out_cap <= 0) return -1;
    if (!enc->dev->yuv_shader.is_ready() || !enc->yuv_rtv_y || !enc->yuv_rtv_uv) return -12;
    std::lock_guard<std::mutex> elk(enc->encode_mutex);
    {
        std::lock_guard<std::mutex> dlk(enc->dev->d3d_mutex);
        const uint32_t w = static_cast<uint32_t>(bgra_width);
        const uint32_t h = static_cast<uint32_t>(bgra_height);
        if (!enc->cpu_bgra_tex || enc->cpu_w != w || enc->cpu_h != h) {
            enc->cpu_bgra_tex.Reset();
            enc->cpu_bgra_srv.Reset();
            enc->cpu_vp_in.Reset();
            D3D11_TEXTURE2D_DESC td{};
            td.Width = w;
            td.Height = h;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            if (FAILED(enc->dev->d3d->CreateTexture2D(&td, nullptr, &enc->cpu_bgra_tex))) return -20;
            enc->cpu_w = w;
            enc->cpu_h = h;
        }
        if (!enc->cpu_bgra_srv) {
            D3D11_SHADER_RESOURCE_VIEW_DESC sd{};
            sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
            sd.Texture2D.MipLevels = 1;
            sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            if (FAILED(enc->dev->d3d->CreateShaderResourceView(enc->cpu_bgra_tex.Get(), &sd, &enc->cpu_bgra_srv))) return -21;
        }
        enc->dev->ctx->UpdateSubresource(enc->cpu_bgra_tex.Get(), 0, nullptr, bgra, static_cast<UINT>(bgra_stride), 0);
        if (!enc->dev->yuv_shader.ConvertFoveatedStereoWarp(
                enc->dev->ctx.Get(), enc->cpu_bgra_srv.Get(), w, h,
                left_ax, left_ay, right_ax, right_ay, fovea_frac_x, density_x, density_y,
                enc->yuv_rtv_y.Get(), enc->yuv_rtv_uv.Get(),
                static_cast<uint32_t>(enc->width), static_cast<uint32_t>(enc->height),
                enc->pre_encode_cas_strength.load(std::memory_order_relaxed),
                fovea_frac_y,
                enc->hybrid_mask_ham.load(std::memory_order_acquire),
                enc->hybrid_mask_core.load(std::memory_order_acquire),
                enc->hybrid_core_x0.load(std::memory_order_relaxed),
                enc->hybrid_core_y0.load(std::memory_order_relaxed),
                enc->hybrid_core_x1.load(std::memory_order_relaxed),
                enc->hybrid_core_y1.load(std::memory_order_relaxed))) {
            return -22;
        }
        enc->dev->ctx->Flush();
    }
    return RunMftEncode(enc, target_bitrate_bps, out_buf, out_cap, out_is_keyframe);
}

HWCODEC_API int32_t hwenc_benchmark_warmup(
    HwEncoderInstance* enc,
    int32_t src_stereo_w,
    int32_t src_stereo_h,
    int32_t target_bitrate_bps,
    int32_t timed_frames,
    double* out_median_ms) {
    if (out_median_ms) *out_median_ms = 0.0;
    if (!enc || !enc->dev || !enc->dev->yuv_shader.is_ready() ||
        !enc->yuv_rtv_y_slots[0] || !enc->yuv_rtv_uv_slots[0]) {
        return -1;
    }
    const int32_t bps = std::clamp(target_bitrate_bps > 0 ? target_bitrate_bps : enc->bitrate_bps, 2'000'000, 1'000'000'000);
    const int32_t n_timed = std::clamp(timed_frames, 0, 8);
    // Run 4 untimed warmup frames first so an idle GPU boosts from P8/P5 to full P0 clocks
    // before measuring (1 untimed frame read ~7.5 ms cold on an RTX 5090 that runs ~3.2 ms warm).
    constexpr int32_t kWarmupFrames = 4;
    const int32_t total_runs = kWarmupFrames + n_timed;

    // Exercise real VR stereo source dimensions (e.g. 7120x3848) by tiling a 512x512 textured
    // BGRA tile on GPU via CopySubresourceRegion (<1 MB CPU RAM, true 7K VRAM warp bandwidth).
    const uint32_t src_w = (src_stereo_w >= 512) ? (static_cast<uint32_t>(std::clamp(src_stereo_w, 512, 8192)) & ~1u) : 1024u;
    const uint32_t src_h = (src_stereo_h >= 256) ? (static_cast<uint32_t>(std::clamp(src_stereo_h, 256, 4320)) & ~1u) : 512u;
    constexpr uint32_t kTile = 512u;
    const uint32_t tile_w = std::min(kTile, src_w);
    const uint32_t tile_h = std::min(kTile, src_h);
    std::vector<uint8_t> pattern(static_cast<size_t>(tile_w) * tile_h * 4u);
    for (uint32_t y = 0; y < tile_h; ++y) {
        uint8_t* row = pattern.data() + static_cast<size_t>(y) * tile_w * 4u;
        for (uint32_t x = 0; x < tile_w; ++x) {
            const uint32_t h = ((x * 73856093u) ^ (y * 19349663u)) & 0x3Fu;
            const uint32_t checker = (((x >> 4) ^ (y >> 4)) & 1u) ? 48u : 0u;
            row[x * 4u + 0u] = static_cast<uint8_t>((x * 255u / tile_w + h) & 0xFFu);
            row[x * 4u + 1u] = static_cast<uint8_t>((y * 255u / tile_h + checker) & 0xFFu);
            row[x * 4u + 2u] = static_cast<uint8_t>((((x + y) >> 2) + h + checker) & 0xFFu);
            row[x * 4u + 3u] = 255u;
        }
    }

    ComPtr<ID3D11Texture2D> tile_tex;
    ComPtr<ID3D11Texture2D> src_tex;
    ComPtr<ID3D11ShaderResourceView> src_srv;
    {
        std::lock_guard<std::mutex> dlk(enc->dev->d3d_mutex);
        D3D11_TEXTURE2D_DESC ttd{};
        ttd.Width = tile_w;
        ttd.Height = tile_h;
        ttd.MipLevels = 1;
        ttd.ArraySize = 1;
        ttd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        ttd.SampleDesc.Count = 1;
        ttd.Usage = D3D11_USAGE_IMMUTABLE;
        ttd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA init{};
        init.pSysMem = pattern.data();
        init.SysMemPitch = tile_w * 4u;
        if (FAILED(enc->dev->d3d->CreateTexture2D(&ttd, &init, &tile_tex))) return -20;

        if (src_w == tile_w && src_h == tile_h) {
            src_tex = tile_tex;
        } else {
            D3D11_TEXTURE2D_DESC td{};
            td.Width = src_w;
            td.Height = src_h;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            if (FAILED(enc->dev->d3d->CreateTexture2D(&td, nullptr, &src_tex))) return -20;
            for (uint32_t dy = 0; dy < src_h; dy += tile_h) {
                const uint32_t copy_h = std::min(tile_h, src_h - dy);
                for (uint32_t dx = 0; dx < src_w; dx += tile_w) {
                    const uint32_t copy_w = std::min(tile_w, src_w - dx);
                    D3D11_BOX box{0u, 0u, 0u, copy_w, copy_h, 1u};
                    enc->dev->ctx->CopySubresourceRegion(src_tex.Get(), 0u, dx, dy, 0u, tile_tex.Get(), 0u, &box);
                }
            }
        }
        D3D11_SHADER_RESOURCE_VIEW_DESC sd{};
        sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        sd.Texture2D.MipLevels = 1;
        sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        if (FAILED(enc->dev->d3d->CreateShaderResourceView(src_tex.Get(), &sd, &src_srv))) return -21;
    }

    std::vector<uint8_t> scratch(4u * 1024u * 1024u);
    std::vector<double> samples;
    samples.reserve(static_cast<size_t>(n_timed));
    LARGE_INTEGER freq{};
    QueryPerformanceFrequency(&freq);

    for (int32_t iter = 0; iter < total_runs; ++iter) {
        // Slightly shift anchor per frame so P-frames encode real motion vectors.
        const float shift = static_cast<float>(iter & 3) * 0.008f;
        LARGE_INTEGER t0{}, t1{};
        QueryPerformanceCounter(&t0);
        {
            std::lock_guard<std::mutex> dlk(enc->dev->d3d_mutex);
            if (!enc->dev->yuv_shader.ConvertFoveatedStereoWarp(
                    enc->dev->ctx.Get(), src_srv.Get(), src_w, src_h,
                    0.29f + shift, 0.29f, 0.29f + shift, 0.29f, 0.42f, 0.20f, 0.20f,
                    enc->yuv_rtv_y_slots[0].Get(), enc->yuv_rtv_uv_slots[0].Get(),
                    static_cast<uint32_t>(enc->width), static_cast<uint32_t>(enc->height),
                    enc->pre_encode_cas_strength.load(std::memory_order_relaxed))) {
                return -22;
            }
            enc->warp_slot_fence_val[0] = 0;
            enc->dev->ctx->Flush();
        }
        int32_t kf = 0;
        int32_t bytes = 0;
        if (enc->use_nvenc && enc->nvenc_async_mode) {
            const int32_t sub = hwenc_submit_prepared_async(enc, 0, bps);
            if (sub < 0) return sub;
            bytes = hwenc_finish_async(
                enc, 0, bps, nullptr, 0,
                scratch.data(), static_cast<int32_t>(scratch.size()),
                &kf, nullptr, nullptr, nullptr);
        } else {
            std::lock_guard<std::mutex> elk(enc->encode_mutex);
            enc->nv12_tex = enc->nv12_tex_slots[0];
            bytes = RunMftEncode(enc, bps, scratch.data(), static_cast<int32_t>(scratch.size()), &kf);
        }
        QueryPerformanceCounter(&t1);
        if (bytes < 0) return bytes;
        if (iter >= kWarmupFrames && freq.QuadPart > 0) {
            const double ms = std::max(0.0, double(t1.QuadPart - t0.QuadPart) * 1000.0 / double(freq.QuadPart));
            samples.push_back(ms);
        }
    }

    // Ensure the first real VR frame after warmup/calibration is a clean IDR + SPS/PPS.
    enc->force_keyframe.store(true, std::memory_order_release);
    if (out_median_ms && !samples.empty()) {
        std::sort(samples.begin(), samples.end());
        // Use lower-quartile timing so a single OS/driver scheduler blip cannot slash resolution.
        *out_median_ms = samples[samples.size() / 4u];
    }
    return 0;
}
