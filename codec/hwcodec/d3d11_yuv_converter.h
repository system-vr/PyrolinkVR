#pragma once

#include <d3d11.h>
#include <d3dcompiler.h>
#include <wrl/client.h>

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>

namespace pyrolinkvr::hwcodec {

// 2-pass D3D11 pixel-shader converter:
//   Input:  any BGRA8 / RGBA8 / TYPELESS D3D11 texture (no 4096-px width limit;
//           samples sub-rectangles directly out of wide 7K-13K stereo surfaces).
//   Output: DXGI_FORMAT_NV12 (8-bit) or DXGI_FORMAT_P010 (10-bit) GPU texture via
//           R8_UNORM/R8G8_UNORM or R16_UNORM/R16G16_UNORM render target views.
//   Color:  exact full-range BT.709 (matches PyrolinkVR's client yuv2rgb.frag)
//           with 4-tap box-filtered downscaling when source > destination.
class D3D11YuvShaderConverter {
public:
    bool Init(ID3D11Device* device) {
        if (!device) return false;
        if (ready_) return true;

        static const char* kHlsl = R"(
cbuffer BlitParams : register(b0) {
    float4 uv_rect;    // (u0, v0, u_span, v_span) in normalized source texture coordinates
    float4 tap_offset; // (dx_u, dy_v, clamp_u_min, clamp_u_max)
    float4 clamp_v;    // (clamp_v_min, clamp_v_max, use_4tap, 0)
    float4 extra_v;    // (fovea_y, mask_ham_enable, mask_core_enable, 0)
    float4 mask_rect;  // (core_x0, core_y0, core_x1, core_y1) static fixed-foveated core in [0,1] eye UV
};

Texture2D<float4> src_tex : register(t0);
SamplerState lin_clamp : register(s0);

struct VsOut {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};

VsOut VS_Quad(uint id : SV_VertexID) {
    float2 c = float2((id << 1) & 2, id & 2);
    VsOut o;
    o.pos = float4(c * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    o.uv = c;
    return o;
}

// Branchless IEC sRGB <-> linear helpers so multi-tap peripheral downscaling matches
// PyroWave/Granite's hardware _SRGB linear-light resampling on dark & mid-tone gradients.
float3 SrgbToLinear(float3 c) {
    c = saturate(c);
    float3 lo = c / 12.92;
    float3 hi = pow((c + 0.055) / 1.055, 2.4);
    return lerp(hi, lo, step(c, 0.04045));
}

float3 LinearToSrgb(float3 l) {
    l = saturate(l);
    float3 lo = l * 12.92;
    float3 hi = 1.055 * pow(max(l, 1e-7), 1.0 / 2.4) - 0.055;
    return lerp(hi, lo, step(l, 0.0031308));
}

float3 SampleFilteredRgb(float2 out_uv) {
    float2 base_uv = uv_rect.xy + out_uv * uv_rect.zw;
    float2 lo = float2(tap_offset.z, clamp_v.x);
    float2 hi = float2(tap_offset.w, clamp_v.y);
    if (clamp_v.z > 0.5) {
        float2 d = tap_offset.xy;
        float3 c0 = SrgbToLinear(src_tex.SampleLevel(lin_clamp, clamp(base_uv + float2(-d.x, -d.y), lo, hi), 0.0).rgb);
        float3 c1 = SrgbToLinear(src_tex.SampleLevel(lin_clamp, clamp(base_uv + float2( d.x, -d.y), lo, hi), 0.0).rgb);
        float3 c2 = SrgbToLinear(src_tex.SampleLevel(lin_clamp, clamp(base_uv + float2(-d.x,  d.y), lo, hi), 0.0).rgb);
        float3 c3 = SrgbToLinear(src_tex.SampleLevel(lin_clamp, clamp(base_uv + float2( d.x,  d.y), lo, hi), 0.0).rgb);
        return LinearToSrgb(0.25 * (c0 + c1 + c2 + c3));
    }
    return saturate(src_tex.SampleLevel(lin_clamp, clamp(base_uv, lo, hi), 0.0).rgb);
}

// Full-range BT.709 coefficients (Kr = 0.2126, Kg = 0.7152, Kb = 0.0722)
static const float3 kRowY  = float3( 0.2126,  0.7152,  0.0722);
static const float3 kRowCb = float3(-0.114572106, -0.385427894,  0.500000000);
static const float3 kRowCr = float3( 0.500000000, -0.454152908, -0.045847092);

float PS_Luma(VsOut i) : SV_TARGET {
    float3 rgb = SampleFilteredRgb(i.uv);
    return saturate(dot(rgb, kRowY));
}

float2 PS_Chroma(VsOut i) : SV_TARGET {
    float3 rgb = SampleFilteredRgb(i.uv);
    // Exact 0.5 neutral chroma center: maps to 128 in R8G8_UNORM (NV12) and
    // 32768 = 512<<6 in R16G16_UNORM (P010 10-bit) without 10-bit green/magenta bias.
    float cb = saturate(dot(rgb, kRowCb) + 0.5);
    float cr = saturate(dot(rgb, kRowCr) + 0.5);
    return float2(cb, cr);
}

// Piecewise-linear stereo foveation warp (packed stereo UV -> source side-by-side stereo UV)
// Reuses the 5-float4 cbuffer layout:
//   uv_rect    = (left_ax, left_ay, right_ax, right_ay)
//   tap_offset = (fovea_x, density_x, density_y, pc_cas_strength)
//   clamp_v    = (1.0 / src_stereo_w, 1.0 / src_stereo_h, 1.0 / dst_w, 1.0 / dst_h)
//   extra_v    = (fovea_y, mask_ham_enable, mask_core_enable, 0)
//   mask_rect  = (core_x0, core_y0, core_x1, core_y1) in per-eye [0,1] UV
float InverseWarpAxis(float e, float a, float f, float s) {
    float span = f + (1.0 - f) * s;
    float p = e * span;
    if (p < a * s) return p / s;
    if (p <= a * s + f) return a + (p - a * s);
    return a + f + (p - a * s - f) / s;
}

// Clamped 5-tap GPU Catmull-Rom bicubic filter (with local neighborhood ringing clamp)
// for sharper foveal text and high-contrast edges at zero extra bitrate/decode cost.
float3 SampleCatmullRom5(float2 uv, float2 lo, float2 hi, float2 tx_step) {
    float2 inv_tex = 1.0 / max(tx_step, float2(1e-6, 1e-6));
    float2 sample_pos = uv * inv_tex;
    float2 tc1 = floor(sample_pos - 0.5) + 0.5;
    float2 f = sample_pos - tc1;
    float2 f2 = f * f;
    float2 f3 = f2 * f;
    float2 w0 = f2 - 0.5 * (f3 + f);
    float2 w1 = 1.5 * f3 - 2.5 * f2 + 1.0;
    float2 w3 = 0.5 * (f3 - f2);
    float2 w2 = 1.0 - w0 - w1 - w3;
    float2 w12 = w1 + w2;
    float2 offset12 = w2 / max(w12, float2(1e-4, 1e-4));
    float2 tc0 = clamp((tc1 - 1.0) * tx_step, lo, hi);
    float2 tc3 = clamp((tc1 + 2.0) * tx_step, lo, hi);
    float2 tc12 = clamp((tc1 + offset12) * tx_step, lo, hi);
    float3 s0 = src_tex.SampleLevel(lin_clamp, float2(tc12.x, tc0.y), 0.0).rgb;
    float3 s1 = src_tex.SampleLevel(lin_clamp, float2(tc0.x, tc12.y), 0.0).rgb;
    float3 s2 = src_tex.SampleLevel(lin_clamp, float2(tc12.x, tc12.y), 0.0).rgb;
    float3 s3 = src_tex.SampleLevel(lin_clamp, float2(tc3.x, tc12.y), 0.0).rgb;
    float3 s4 = src_tex.SampleLevel(lin_clamp, float2(tc12.x, tc3.y), 0.0).rgb;
    float cw0 = w12.x * w0.y;
    float cw1 = w0.x * w12.y;
    float cw2 = w12.x * w12.y;
    float cw3 = w3.x * w12.y;
    float cw4 = w12.x * w3.y;
    float w_sum = cw0 + cw1 + cw2 + cw3 + cw4;
    float3 res = (s0 * cw0 + s1 * cw1 + s2 * cw2 + s3 * cw3 + s4 * cw4) / max(w_sum, 1e-4);
    float3 mn = min(s2, min(min(s0, s1), min(s3, s4)));
    float3 mx = max(s2, max(max(s0, s1), max(s3, s4)));
    return saturate(clamp(res, mn, mx));
}

float3 SampleWarpedStereoRgb(float2 out_uv, bool is_chroma) {
    float eye = (out_uv.x < 0.5) ? 0.0 : 1.0;
    float2 a = (eye < 0.5) ? uv_rect.xy : uv_rect.zw;
    float fx = tap_offset.x;
    float fy = (extra_v.x > 0.05) ? extra_v.x : fx;
    float sx = tap_offset.y;
    float sy = tap_offset.z;
    float ex = saturate(out_uv.x * 2.0 - eye);
    float ey = saturate(out_uv.y);
    float ux = InverseWarpAxis(ex, a.x, fx, sx);
    float uy = InverseWarpAxis(ey, a.y, fy, sy);
    float tx = clamp_v.x;
    float ty = clamp_v.y;
    float inv_dw = clamp_v.z;
    float inv_dh = clamp_v.w;
    float lo_x = eye * 0.5 + 0.5 * tx;
    float hi_x = eye * 0.5 + 0.5 - 0.5 * tx;
    float lo_y = 0.5 * ty;
    float hi_y = 1.0 - 0.5 * ty;
    float2 src_uv = float2(clamp((ux + eye) * 0.5, lo_x, hi_x), clamp(uy, lo_y, hi_y));

    float span_x = fx + (1.0 - fx) * sx;
    float span_y = fy + (1.0 - fy) * sy;
    bool unwarped = (sx >= 0.99 && sy >= 0.99);
    bool periph_x = !unwarped && (ux < a.x || ux > a.x + fx);
    bool periph_y = !unwarped && (uy < a.y || uy > a.y + fy);
    // Source-UV step of 1 destination luma pixel at this warped coordinate.
    float step_x = (periph_x ? (span_x / sx) : span_x) * inv_dw;
    float step_y = (periph_y ? (span_y / sy) : span_y) * inv_dh;

    float ox;
    float oy;
    if (unwarped) {
        // Uniform 1:1 unwarped downscale across the entire eye (used by Hybrid View 0 HEVC
        // periphery and Unwarped HW mode). At > 2.2x luma (or > 1.5x chroma) reduction,
        // a 3x3 (9-tap) bilinear box pre-filter eliminates sampling gaps and edge shimmer
        // across 3x-6x downscale ratios while clamping strictly within the active eye half.
        // Static-only DC-preserving low-pass (0 extra taps) strips AC energy in invisible
        // circular HAM corners (all headsets) and static fixed-foveated inner cores (never
        // on eye-tracked headsets, so saccades never disturb inter-frame HEVC references).
        float lowpass_w = 0.0;
        if (extra_v.y > 0.5) {
            float r_ham = length((float2(ex, ey) - float2(0.5, 0.5)) * 2.0);
            lowpass_w = max(lowpass_w, smoothstep(1.03, 1.12, r_ham));
        }
        if (extra_v.z > 0.5) {
            float dx_in = min(ex - mask_rect.x, mask_rect.z - ex);
            float dy_in = min(ey - mask_rect.y, mask_rect.w - ey);
            lowpass_w = max(lowpass_w, smoothstep(0.0, 0.03, min(dx_in, dy_in)));
        }
        float ratio_x = step_x / max(tx, 1e-6);
        float ratio_y = step_y / max(ty, 1e-6);
        float max_ratio = max(ratio_x, ratio_y);
        bool need_box9 = is_chroma ? (max_ratio > 1.5) : (max_ratio > 2.2);
        if (need_box9 || lowpass_w > 0.001) {
            float cell_scale = is_chroma ? (2.0 / 3.0) : (1.0 / 3.0);
            float lp_scale = lerp(cell_scale, 4.0, lowpass_w);
            float dx = max(tx, step_x * lp_scale);
            float dy = max(ty, step_y * lp_scale);
            float2 lo9 = float2(lo_x, lo_y);
            float2 hi9 = float2(hi_x, hi_y);
            float3 acc = float3(0.0, 0.0, 0.0);
            float3 peak_lin = float3(0.0, 0.0, 0.0);
            float3 min_lin = float3(1.0, 1.0, 1.0);
            [unroll] for (int iy = -1; iy <= 1; ++iy) {
                [unroll] for (int ix = -1; ix <= 1; ++ix) {
                    float2 p = clamp(src_uv + float2(float(ix) * dx, float(iy) * dy), lo9, hi9);
                    float3 lin = SrgbToLinear(src_tex.SampleLevel(lin_clamp, p, 0.0).rgb);
                    acc += lin;
                    peak_lin = max(peak_lin, lin);
                    min_lin = min(min_lin, lin);
                }
            }
            float3 mean_lin = acc * (1.0 / 9.0);
            // Piper's-Law dark-void peak preservation (luma pass only, outside static HAM/core lowpass):
            // when thin bright lines/stars sit on a near-black surround (min_lin ~ 0, peak >> mean),
            // blend gently toward sqrt(mean * peak) so perceived brightness matches 1:1 Focus while
            // leaving flat dark surfaces (peak == mean), lit scenes (min_y > 0.008), and sub-pixel
            // bilinear smoothness completely untouched.
            if (!is_chroma && lowpass_w <= 0.001) {
                float min_y = dot(min_lin, kRowY);
                float dark_bg = 1.0 - smoothstep(0.0008, 0.008, min_y);
                if (dark_bg > 0.001) {
                    float3 geo_lin = sqrt(max(mean_lin * peak_lin, float3(0.0, 0.0, 0.0)));
                    mean_lin = lerp(mean_lin, geo_lin, 0.32 * dark_bg);
                }
            }
            return LinearToSrgb(mean_lin);
        }
        bool need_box = (max_ratio > 1.35);
        if (!need_box) {
            return saturate(src_tex.SampleLevel(lin_clamp, src_uv, 0.0).rgb);
        }
        float k = is_chroma ? 0.5 : 0.25;
        ox = max(k * tx, k * step_x);
        oy = max(k * ty, k * step_y);
    } else if (is_chroma) {
        // Inside the 1:1 fovea, 1 hardware bilinear fetch at the 2x2 pixel-cell center
        // averages the 2x2 luma footprint in a single tap (~35% lower warp BW on 7K stereo).
        // Use a wider 4-tap box filter in the compressed periphery to prevent chroma moire.
        if (!periph_x && !periph_y) {
            return saturate(src_tex.SampleLevel(lin_clamp, src_uv, 0.0).rgb);
        }
        ox = max(0.5 * tx, 0.5 * step_x);
        oy = max(0.5 * ty, 0.5 * step_y);
    } else {
        // Luma: 4-tap anti-aliased pre-filter in compressed periphery; gradient-scaled
        // clamped 5-tap Catmull-Rom inside fovea for crisp text without ringing halos.
        ox = periph_x ? max(0.25 * tx / sx, 0.25 * step_x) : 0.0;
        oy = periph_y ? max(0.25 * ty / sy, 0.25 * step_y) : 0.0;
        if (ox == 0.0 && oy == 0.0) {
            float2 cr_step = max(float2(tx, ty), float2(step_x, step_y) * 0.65);
            return SampleCatmullRom5(src_uv, float2(lo_x, lo_y), float2(hi_x, hi_y), cr_step);
        }
    }
    float2 lo = float2(lo_x, lo_y);
    float2 hi = float2(hi_x, hi_y);
    float3 c0 = SrgbToLinear(src_tex.SampleLevel(lin_clamp, clamp(src_uv + float2(-ox, -oy), lo, hi), 0.0).rgb);
    float3 c1 = SrgbToLinear(src_tex.SampleLevel(lin_clamp, clamp(src_uv + float2( ox, -oy), lo, hi), 0.0).rgb);
    float3 c2 = SrgbToLinear(src_tex.SampleLevel(lin_clamp, clamp(src_uv + float2(-ox,  oy), lo, hi), 0.0).rgb);
    float3 c3 = SrgbToLinear(src_tex.SampleLevel(lin_clamp, clamp(src_uv + float2( ox,  oy), lo, hi), 0.0).rgb);
    return LinearToSrgb(0.25 * (c0 + c1 + c2 + c3));
}

float PS_LumaWarp(VsOut i) : SV_TARGET {
    float3 rgb = SampleWarpedStereoRgb(i.uv, false);
    float cy = saturate(dot(rgb, kRowY));
    float cas_k = tap_offset.w;
    if (cas_k <= 0.001) return cy;
    float eye = (i.uv.x < 0.5) ? 0.0 : 1.0;
    float2 a = (eye < 0.5) ? uv_rect.xy : uv_rect.zw;
    float fx = tap_offset.x;
    float fy = (extra_v.x > 0.05) ? extra_v.x : fx;
    float sx = tap_offset.y;
    float sy = tap_offset.z;
    float ex = saturate(i.uv.x * 2.0 - eye);
    float ey = saturate(i.uv.y);
    float ux = InverseWarpAxis(ex, a.x, fx, sx);
    float uy = InverseWarpAxis(ey, a.y, fy, sy);
    bool unwarped = (sx >= 0.99 && sy >= 0.99);
    bool in_fovea = unwarped || (ux >= a.x && ux <= a.x + fx && uy >= a.y && uy <= a.y + fy);
    if (!in_fovea) return cy;
    float tx = clamp_v.x;
    float ty = clamp_v.y;
    float inv_dw = clamp_v.z;
    float inv_dh = clamp_v.w;
    float span_x = fx + (1.0 - fx) * sx;
    float span_y = fy + (1.0 - fy) * sy;
    float step_u = max(tx, span_x * inv_dw);
    float step_v = max(ty, span_y * inv_dh);
    float2 lo = float2(eye * 0.5 + 0.5 * tx, 0.5 * ty);
    float2 hi = float2(eye * 0.5 + 0.5 - 0.5 * tx, 1.0 - 0.5 * ty);
    float2 src_uv = clamp(float2((ux + eye) * 0.5, uy), lo, hi);
    float ny = saturate(dot(src_tex.SampleLevel(lin_clamp, clamp(src_uv + float2(0.0, -step_v), lo, hi), 0.0).rgb, kRowY));
    float sy_v = saturate(dot(src_tex.SampleLevel(lin_clamp, clamp(src_uv + float2(0.0,  step_v), lo, hi), 0.0).rgb, kRowY));
    float ey_v = saturate(dot(src_tex.SampleLevel(lin_clamp, clamp(src_uv + float2( step_u, 0.0), lo, hi), 0.0).rgb, kRowY));
    float wy = saturate(dot(src_tex.SampleLevel(lin_clamp, clamp(src_uv + float2(-step_u, 0.0), lo, hi), 0.0).rgb, kRowY));
    float mn = min(cy, min(min(ny, sy_v), min(ey_v, wy)));
    float mx = max(cy, max(max(ny, sy_v), max(ey_v, wy)));
    // Strict noise deadzone + ringing clamp prevents amplifying sensor/dither grit.
    float edge_gate = smoothstep(0.012, 0.035, mx - mn);
    float ring_amp = saturate(min(mn, 1.0 - mx) / max(mx, 1e-4));
    float k_eff = cas_k * edge_gate * (ring_amp * (1.5 - 0.5 * ring_amp));
    float detail = 4.0 * cy - (ny + sy_v + ey_v + wy);
    return clamp(cy + k_eff * detail, mn, mx);
}

float2 PS_ChromaWarp(VsOut i) : SV_TARGET {
    float3 rgb = SampleWarpedStereoRgb(i.uv, true);
    float cb = saturate(dot(rgb, kRowCb) + 0.5);
    float cr = saturate(dot(rgb, kRowCr) + 0.5);
    return float2(cb, cr);
}
)";

        auto compile = [&](const char* entry, const char* profile, Microsoft::WRL::ComPtr<ID3DBlob>& blob) -> bool {
            Microsoft::WRL::ComPtr<ID3DBlob> err;
            HRESULT hr = D3DCompile(
                kHlsl, std::strlen(kHlsl), "d3d11_yuv_converter.hlsl",
                nullptr, nullptr, entry, profile,
                D3DCOMPILE_OPTIMIZATION_LEVEL3, 0,
                blob.GetAddressOf(), err.GetAddressOf());
            return SUCCEEDED(hr) && blob != nullptr;
        };

        Microsoft::WRL::ComPtr<ID3DBlob> vs_b, py_b, puv_b, pyw_b, puvw_b;
        if (!compile("VS_Quad", "vs_5_0", vs_b) ||
            !compile("PS_Luma", "ps_5_0", py_b) ||
            !compile("PS_Chroma", "ps_5_0", puv_b) ||
            !compile("PS_LumaWarp", "ps_5_0", pyw_b) ||
            !compile("PS_ChromaWarp", "ps_5_0", puvw_b)) {
            Release();
            return false;
        }
        if (FAILED(device->CreateVertexShader(vs_b->GetBufferPointer(), vs_b->GetBufferSize(), nullptr, &vs_)) ||
            FAILED(device->CreatePixelShader(py_b->GetBufferPointer(), py_b->GetBufferSize(), nullptr, &ps_y_)) ||
            FAILED(device->CreatePixelShader(puv_b->GetBufferPointer(), puv_b->GetBufferSize(), nullptr, &ps_uv_)) ||
            FAILED(device->CreatePixelShader(pyw_b->GetBufferPointer(), pyw_b->GetBufferSize(), nullptr, &ps_y_warp_)) ||
            FAILED(device->CreatePixelShader(puvw_b->GetBufferPointer(), puvw_b->GetBufferSize(), nullptr, &ps_uv_warp_))) {
            Release();
            return false;
        }

        D3D11_BUFFER_DESC cbd{};
        cbd.ByteWidth = 80; // 5 x float4
        cbd.Usage = D3D11_USAGE_DYNAMIC;
        cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        cbd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (FAILED(device->CreateBuffer(&cbd, nullptr, &cb_))) { Release(); return false; }

        D3D11_SAMPLER_DESC sd{};
        sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        sd.MaxLOD = D3D11_FLOAT32_MAX;
        if (FAILED(device->CreateSamplerState(&sd, &sampler_))) { Release(); return false; }

        D3D11_RASTERIZER_DESC rd{};
        rd.FillMode = D3D11_FILL_SOLID;
        rd.CullMode = D3D11_CULL_NONE;
        rd.DepthClipEnable = TRUE;
        if (FAILED(device->CreateRasterizerState(&rd, &raster_))) { Release(); return false; }

        ready_ = true;
        return true;
    }

    static DXGI_FORMAT ResolveSrvFormat(DXGI_FORMAT fmt) {
        switch (fmt) {
            case DXGI_FORMAT_B8G8R8A8_TYPELESS:
            case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
                return DXGI_FORMAT_B8G8R8A8_UNORM;
            case DXGI_FORMAT_R8G8B8A8_TYPELESS:
            case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
                return DXGI_FORMAT_R8G8B8A8_UNORM;
            default:
                return fmt;
        }
    }

    static bool CreateYuvRtvs(ID3D11Device* device,
                              ID3D11Texture2D* yuv_tex,
                              bool ten_bit,
                              Microsoft::WRL::ComPtr<ID3D11RenderTargetView>& out_y,
                              Microsoft::WRL::ComPtr<ID3D11RenderTargetView>& out_uv) {
        if (!device || !yuv_tex) return false;
        D3D11_RENDER_TARGET_VIEW_DESC yd{};
        yd.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
        yd.Format = ten_bit ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM;
        if (FAILED(device->CreateRenderTargetView(yuv_tex, &yd, &out_y))) return false;

        D3D11_RENDER_TARGET_VIEW_DESC uvd{};
        uvd.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
        uvd.Format = ten_bit ? DXGI_FORMAT_R16G16_UNORM : DXGI_FORMAT_R8G8_UNORM;
        if (FAILED(device->CreateRenderTargetView(yuv_tex, &uvd, &out_uv))) {
            out_y.Reset();
            return false;
        }
        return true;
    }

    bool ConvertSubrect(ID3D11DeviceContext* ctx,
                        ID3D11ShaderResourceView* src_srv,
                        uint32_t src_tex_w,
                        uint32_t src_tex_h,
                        uint32_t crop_x,
                        uint32_t crop_y,
                        uint32_t crop_w,
                        uint32_t crop_h,
                        ID3D11RenderTargetView* dst_y,
                        ID3D11RenderTargetView* dst_uv,
                        uint32_t dst_w,
                        uint32_t dst_h) {
        if (!ready_ || !ctx || !src_srv || !dst_y || !dst_uv ||
            src_tex_w < 2 || src_tex_h < 2 || crop_w < 2 || crop_h < 2 || dst_w < 2 || dst_h < 2) {
            return false;
        }

        const float inv_sw = 1.0f / static_cast<float>(src_tex_w);
        const float inv_sh = 1.0f / static_cast<float>(src_tex_h);
        const float u0 = static_cast<float>(crop_x) * inv_sw;
        const float v0 = static_cast<float>(crop_y) * inv_sh;
        const float us = static_cast<float>(crop_w) * inv_sw;
        const float vs = static_cast<float>(crop_h) * inv_sh;
        const float clamp_u_min = (static_cast<float>(crop_x) + 0.5f) * inv_sw;
        const float clamp_u_max = (static_cast<float>(crop_x + crop_w) - 0.5f) * inv_sw;
        const float clamp_v_min = (static_cast<float>(crop_y) + 0.5f) * inv_sh;
        const float clamp_v_max = (static_cast<float>(crop_y + crop_h) - 0.5f) * inv_sh;

        auto upload_cb = [&](uint32_t pass_w, uint32_t pass_h) -> bool {
            D3D11_MAPPED_SUBRESOURCE mapped{};
            if (FAILED(ctx->Map(cb_.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) return false;
            const float scale_x = static_cast<float>(crop_w) / static_cast<float>(pass_w);
            const float scale_y = static_cast<float>(crop_h) / static_cast<float>(pass_h);
            const bool use_4tap = (scale_x > 1.35f || scale_y > 1.35f);
            // Quarter-pixel footprint in source UV space yields crisp 4-tap box pre-filtering
            // without blurring 1:1 native Focus crops.
            const float dx_u = use_4tap ? (0.25f * scale_x * inv_sw) : 0.0f;
            const float dy_v = use_4tap ? (0.25f * scale_y * inv_sh) : 0.0f;
            float data[20] = {
                u0, v0, us, vs,
                dx_u, dy_v, clamp_u_min, clamp_u_max,
                clamp_v_min, clamp_v_max, use_4tap ? 1.0f : 0.0f, 0.0f,
                0.0f, 0.0f, 0.0f, 0.0f,
                0.0f, 0.0f, 0.0f, 0.0f
            };
            std::memcpy(mapped.pData, data, sizeof(data));
            ctx->Unmap(cb_.Get(), 0);
            return true;
        };

        // Pass 1: Luma plane (dst_w x dst_h)
        if (!upload_cb(dst_w, dst_h)) return false;
        ID3D11ShaderResourceView* srvs[1] = {src_srv};
        ID3D11SamplerState* samps[1] = {sampler_.Get()};
        ID3D11Buffer* cbs[1] = {cb_.Get()};
        ID3D11RenderTargetView* rtv_y[1] = {dst_y};
        D3D11_VIEWPORT vp_y{0.0f, 0.0f, static_cast<float>(dst_w), static_cast<float>(dst_h), 0.0f, 1.0f};

        ctx->IASetInputLayout(nullptr);
        ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->RSSetState(raster_.Get());
        ctx->OMSetBlendState(nullptr, nullptr, 0xffffffffu);
        ctx->OMSetDepthStencilState(nullptr, 0);
        ctx->VSSetShader(vs_.Get(), nullptr, 0);
        ctx->PSSetShader(ps_y_.Get(), nullptr, 0);
        ctx->PSSetConstantBuffers(0, 1, cbs);
        ctx->PSSetShaderResources(0, 1, srvs);
        ctx->PSSetSamplers(0, 1, samps);
        ctx->RSSetViewports(1, &vp_y);
        ctx->OMSetRenderTargets(1, rtv_y, nullptr);
        ctx->Draw(3, 0);

        // Pass 2: Interleaved Chroma UV plane (dst_w/2 x dst_h/2)
        const uint32_t cw = std::max<uint32_t>(1u, dst_w / 2u);
        const uint32_t ch = std::max<uint32_t>(1u, dst_h / 2u);
        if (!upload_cb(cw, ch)) return false;
        ID3D11RenderTargetView* rtv_uv[1] = {dst_uv};
        D3D11_VIEWPORT vp_uv{0.0f, 0.0f, static_cast<float>(cw), static_cast<float>(ch), 0.0f, 1.0f};
        ctx->PSSetShader(ps_uv_.Get(), nullptr, 0);
        ctx->RSSetViewports(1, &vp_uv);
        ctx->OMSetRenderTargets(1, rtv_uv, nullptr);
        ctx->Draw(3, 0);

        ID3D11RenderTargetView* null_rtv[1] = {nullptr};
        ID3D11ShaderResourceView* null_srv[1] = {nullptr};
        ctx->OMSetRenderTargets(1, null_rtv, nullptr);
        ctx->PSSetShaderResources(0, 1, null_srv);
        return true;
    }

    bool ConvertFoveatedStereoWarp(ID3D11DeviceContext* ctx,
                                   ID3D11ShaderResourceView* src_srv,
                                   uint32_t src_stereo_w,
                                   uint32_t src_stereo_h,
                                   float left_ax, float left_ay,
                                   float right_ax, float right_ay,
                                   float fovea_frac, float density_x, float density_y,
                                   ID3D11RenderTargetView* dst_y,
                                   ID3D11RenderTargetView* dst_uv,
                                   uint32_t dst_w,
                                   uint32_t dst_h,
                                   float pre_encode_cas_strength = 0.0f,
                                   float fovea_frac_y = 0.0f,
                                   bool enable_ham_mask = false,
                                   bool enable_core_mask = false,
                                   float core_x0 = 0.0f,
                                   float core_y0 = 0.0f,
                                   float core_x1 = 0.0f,
                                   float core_y1 = 0.0f) {
        if (!ready_ || !ctx || !src_srv || !dst_y || !dst_uv ||
            src_stereo_w < 4 || src_stereo_h < 2 || dst_w < 4 || dst_h < 2) {
            return false;
        }
        const float fx = std::clamp(fovea_frac, 0.15f, 0.90f);
        const float fy = std::clamp((fovea_frac_y > 0.01f) ? fovea_frac_y : fovea_frac, 0.15f, 0.90f);
        const float sx = std::clamp(density_x, 0.10f, 1.00f);
        const float sy = std::clamp(density_y, 0.10f, 1.00f);
        const float lax = std::clamp(left_ax, 0.0f, 1.0f - fx);
        const float lay = std::clamp(left_ay, 0.0f, 1.0f - fy);
        const float rax = std::clamp(right_ax, 0.0f, 1.0f - fx);
        const float ray = std::clamp(right_ay, 0.0f, 1.0f - fy);

        D3D11_MAPPED_SUBRESOURCE mapped{};
        if (FAILED(ctx->Map(cb_.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) return false;
        const float cas = std::clamp(pre_encode_cas_strength, 0.0f, 0.40f);
        const bool valid_core = enable_core_mask && (core_x1 > core_x0 + 0.04f) && (core_y1 > core_y0 + 0.04f);
        float data[20] = {
            lax, lay, rax, ray,
            fx, sx, sy, cas,
            1.0f / static_cast<float>(src_stereo_w), 1.0f / static_cast<float>(src_stereo_h),
            1.0f / static_cast<float>(dst_w), 1.0f / static_cast<float>(dst_h),
            fy, enable_ham_mask ? 1.0f : 0.0f, valid_core ? 1.0f : 0.0f, 0.0f,
            std::clamp(core_x0, 0.0f, 1.0f), std::clamp(core_y0, 0.0f, 1.0f),
            std::clamp(core_x1, 0.0f, 1.0f), std::clamp(core_y1, 0.0f, 1.0f)
        };
        std::memcpy(mapped.pData, data, sizeof(data));
        ctx->Unmap(cb_.Get(), 0);

        ID3D11ShaderResourceView* srvs[1] = {src_srv};
        ID3D11SamplerState* samps[1] = {sampler_.Get()};
        ID3D11Buffer* cbs[1] = {cb_.Get()};
        ID3D11RenderTargetView* rtv_y[1] = {dst_y};
        D3D11_VIEWPORT vp_y{0.0f, 0.0f, static_cast<float>(dst_w), static_cast<float>(dst_h), 0.0f, 1.0f};

        ctx->IASetInputLayout(nullptr);
        ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->RSSetState(raster_.Get());
        ctx->OMSetBlendState(nullptr, nullptr, 0xffffffffu);
        ctx->OMSetDepthStencilState(nullptr, 0);
        ctx->VSSetShader(vs_.Get(), nullptr, 0);
        ctx->PSSetShader(ps_y_warp_.Get(), nullptr, 0);
        ctx->PSSetConstantBuffers(0, 1, cbs);
        ctx->PSSetShaderResources(0, 1, srvs);
        ctx->PSSetSamplers(0, 1, samps);
        ctx->RSSetViewports(1, &vp_y);
        ctx->OMSetRenderTargets(1, rtv_y, nullptr);
        ctx->Draw(3, 0);

        const uint32_t cw = std::max<uint32_t>(1u, dst_w / 2u);
        const uint32_t ch = std::max<uint32_t>(1u, dst_h / 2u);
        ID3D11RenderTargetView* rtv_uv[1] = {dst_uv};
        D3D11_VIEWPORT vp_uv{0.0f, 0.0f, static_cast<float>(cw), static_cast<float>(ch), 0.0f, 1.0f};
        ctx->PSSetShader(ps_uv_warp_.Get(), nullptr, 0);
        ctx->RSSetViewports(1, &vp_uv);
        ctx->OMSetRenderTargets(1, rtv_uv, nullptr);
        ctx->Draw(3, 0);

        ID3D11RenderTargetView* null_rtv[1] = {nullptr};
        ID3D11ShaderResourceView* null_srv[1] = {nullptr};
        ctx->OMSetRenderTargets(1, null_rtv, nullptr);
        ctx->PSSetShaderResources(0, 1, null_srv);
        return true;
    }

    bool is_ready() const { return ready_; }

    void Release() {
        vs_.Reset();
        ps_y_.Reset();
        ps_uv_.Reset();
        ps_y_warp_.Reset();
        ps_uv_warp_.Reset();
        cb_.Reset();
        sampler_.Reset();
        raster_.Reset();
        ready_ = false;
    }

private:
    bool ready_ = false;
    Microsoft::WRL::ComPtr<ID3D11VertexShader> vs_;
    Microsoft::WRL::ComPtr<ID3D11PixelShader> ps_y_;
    Microsoft::WRL::ComPtr<ID3D11PixelShader> ps_uv_;
    Microsoft::WRL::ComPtr<ID3D11PixelShader> ps_y_warp_;
    Microsoft::WRL::ComPtr<ID3D11PixelShader> ps_uv_warp_;
    Microsoft::WRL::ComPtr<ID3D11Buffer> cb_;
    Microsoft::WRL::ComPtr<ID3D11SamplerState> sampler_;
    Microsoft::WRL::ComPtr<ID3D11RasterizerState> raster_;
};

} // namespace pyrolinkvr::hwcodec
