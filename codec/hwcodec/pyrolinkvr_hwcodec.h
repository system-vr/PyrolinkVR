#pragma once

#include <cstdint>

#ifdef _WIN32
#  ifdef PYROLINKVR_HWCODEC_EXPORTS
#    define HWCODEC_API extern "C" __declspec(dllexport)
#  else
#    define HWCODEC_API extern "C" __declspec(dllimport)
#  endif
#else
#  define HWCODEC_API extern "C"
#endif

// Matches PyrolinkVR.Video.VideoCodecId:
//   1 = H.264, 2 = HEVC, 3 = AV1
enum HwCodecId : int32_t {
    HW_CODEC_H264 = 1,
    HW_CODEC_HEVC = 2,
    HW_CODEC_AV1  = 3,
};

struct HwEncoderDevice;
struct HwEncoderInstance;

HWCODEC_API HwEncoderDevice* hwenc_create_device(char* err_buf, int32_t err_cap);
HWCODEC_API HwEncoderDevice* hwenc_create_device_for_luid(const uint8_t* target_luid_8b, char* err_buf, int32_t err_cap);
HWCODEC_API void hwenc_destroy_device(HwEncoderDevice* dev);
HWCODEC_API int32_t hwenc_get_adapter_name(HwEncoderDevice* dev, char* out_buf, int32_t out_cap);
HWCODEC_API int32_t hwenc_get_adapter_luid(HwEncoderDevice* dev, uint8_t* out_luid_8b);
HWCODEC_API int32_t hwenc_is_nvenc(HwEncoderDevice* dev);
HWCODEC_API int32_t hwenc_is_amf(HwEncoderDevice* dev);
HWCODEC_API int32_t hwenc_supports_codec(HwEncoderDevice* dev, int32_t codec_id);
HWCODEC_API int32_t hwenc_supports_10bit(HwEncoderDevice* dev, int32_t codec_id);
HWCODEC_API uint32_t hwenc_get_device_id(HwEncoderDevice* dev);
HWCODEC_API int32_t hwenc_get_encoder_engines(HwEncoderDevice* dev, int32_t codec_id);
HWCODEC_API int32_t hwenc_get_fence_diag(HwEncoderDevice* dev, char* out_buf, int32_t out_cap);
HWCODEC_API void hwenc_invalidate_shared_cache(HwEncoderDevice* dev);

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
    int32_t err_cap);

HWCODEC_API void hwenc_destroy_encoder(HwEncoderInstance* enc);
HWCODEC_API void hwenc_request_keyframe(HwEncoderInstance* enc);
HWCODEC_API int32_t hwenc_invalidate_ref_frames(HwEncoderInstance* enc, uint64_t last_good_frame_idx);
HWCODEC_API void hwenc_set_foveated_qp_map(
    HwEncoderInstance* enc,
    float center_u,
    float center_v,
    float inner_radius,
    int32_t max_delta);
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
    int32_t max_delta);
HWCODEC_API void hwenc_set_bitrate(HwEncoderInstance* enc, int32_t bitrate_bps);
HWCODEC_API void hwenc_set_pre_encode_sharpen(HwEncoderInstance* enc, float strength);
HWCODEC_API void hwenc_set_hybrid_periph_mask(
    HwEncoderInstance* enc,
    int32_t enable_ham,
    int32_t enable_core,
    float core_x0,
    float core_y0,
    float core_x1,
    float core_y1);
HWCODEC_API int32_t hwenc_get_encoder_info(HwEncoderInstance* enc, char* out_buf, int32_t out_cap);
HWCODEC_API int32_t hwenc_is_async(HwEncoderInstance* enc);

struct HwBatchViewPrep {
    HwEncoderInstance* enc;
    int32_t src_x;
    int32_t src_y;
    int32_t src_w;
    int32_t src_h;
};

// Prepares N foveated views from the shared D3D11 stereo texture under a SINGLE d3d_mutex lock,
// SINGLE D3D11Fence wait, SINGLE IDXGIKeyedMutex Acquire/Release, and SINGLE ctx->Flush().
// Returns 0 on success, or < 0 on error.
HWCODEC_API int32_t hwenc_prepare_d3d11_shared_batch(
    HwEncoderDevice* dev,
    const wchar_t* shared_handle_name,
    const wchar_t* fence_handle_name,
    uint64_t fence_value,
    const HwBatchViewPrep* views,
    int32_t view_count);

// Encodes an already-prepared GPU NV12 surface (after hwenc_prepare_d3d11_shared_batch)
// without contending on dev->d3d_mutex. Safe to run concurrently across all 4 view encoders.
HWCODEC_API int32_t hwenc_encode_prepared(
    HwEncoderInstance* enc,
    int32_t target_bitrate_bps,
    uint8_t* out_buf,
    int32_t out_cap,
    int32_t* out_is_keyframe);

// Zero-copy D3D11 shared texture encode (SteamVR VrZeroCopy path).
// Opens/caches the shared BGRA texture by NT handle name, blits [src_x, src_y, src_w, src_h]
// into an NV12 GPU surface via ID3D11VideoProcessor, and encodes with the hardware MFT.
// Returns encoded byte count (>= 0) on success, or < 0 on error.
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
    int32_t* out_is_keyframe);

// CPU BGRA fallback encode (desktop mirror / non-zero-copy path).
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
    int32_t* out_is_keyframe);

// Single-stream foveation-warped stereo preparation (zero-copy D3D11 shared texture -> 1 NV12/P010 surface).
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
    float density_y);

// 2-slot decoupled async single-stream foveation-warped stereo pipeline:
//   1) hwenc_prepare_d3d11_foveated_stereo_slot() runs D3D11 warp into slot (0 or 1).
//   2) hwenc_submit_prepared_async() kicks async NVENC without blocking on capture thread.
//   3) hwenc_finish_async() waits on shared D3D11 fence + NVENC completion event on a
//      dedicated finish worker thread and reports true post-fence encode time.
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
    float density_y);

HWCODEC_API int32_t hwenc_submit_prepared_async(
    HwEncoderInstance* enc,
    int32_t slot,
    int32_t target_bitrate_bps);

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
    double* out_encode_ms);

// Single-stream foveation-warped stereo encode from CPU BGRA stereo frame.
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
    int32_t* out_is_keyframe);

// Runs 1 untimed IDR warmup frame + timed_frames (0..8) textured stereo warp+encode frames
// from a real-sized (src_stereo_w x src_stereo_h, <=0 defaults to 1024x512) GPU texture,
// stores the median warp+encode ms in out_median_ms, and re-arms IDR.
// Returns 0 on success, or < 0 on error.
HWCODEC_API int32_t hwenc_benchmark_warmup(
    HwEncoderInstance* enc,
    int32_t src_stereo_w,
    int32_t src_stereo_h,
    int32_t target_bitrate_bps,
    int32_t timed_frames,
    double* out_median_ms);
