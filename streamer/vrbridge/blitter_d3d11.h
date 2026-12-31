#pragma once

#include "frame_channel.h"
#include "frame_publisher.h"
#include "vr_log.h"
#include "vr_math.h"

#include <d3d11.h>
#include <d3d11_4.h>
#include <d3dcompiler.h>
#include <dxgi1_2.h>
#include <openvr_driver.h>

#include <cstring>
#include <map>
#include <sstream>

namespace pyrolinkvr::bridge {

// SteamVR renders each eye at its own supersampled size, so the eye images are scaled -- not
// cropped -- into the side-by-side frame. That downscale is free supersampling.
class Blitter {
public:
    bool init(ID3D11Device* device) {
        static const char* kShader = R"(
struct VsOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float2 eye_uv : TEXCOORD1; };
cbuffer Region : register(b0) {
    float2 uv_offset;
    float2 uv_scale;
    float encode_srgb;
    float reproject;
    float alpha_out_border;
    float inpaint_border;
    float4 eye_tan;
    float4 par_tan;
    float4 rot_r0;
    float4 rot_r1;
    float4 rot_r2;
};
VsOut vs(uint id : SV_VertexID) {
    float2 corner = float2((id << 1) & 2, id & 2);
    VsOut o;
    o.pos = float4(corner * float2(2, -2) + float2(-1, 1), 0, 1);
    o.uv = uv_offset + corner * uv_scale;
    o.eye_uv = corner;
    return o;
}
Texture2D source : register(t0);
SamplerState linear_clamp : register(s0);
float4 ps(VsOut i) : SV_TARGET {
    float2 local_uv = i.eye_uv;
    float2 sample_uv = i.uv;
    if (reproject > 0.5) {
        float x_eye = lerp(eye_tan.x, eye_tan.y, i.eye_uv.x);
        float y_eye = lerp(eye_tan.z, eye_tan.w, i.eye_uv.y);
        float3 dir_eye = float3(x_eye, y_eye, -1.0);
        float3 dir_head = float3(dot(rot_r0.xyz, dir_eye),
                                 dot(rot_r1.xyz, dir_eye),
                                 dot(rot_r2.xyz, dir_eye));
        float inv_neg_z = 1.0 / max(-dir_head.z, 1e-4);
        float tx = dir_head.x * inv_neg_z;
        float ty = dir_head.y * inv_neg_z;
        float u_par = (tx - par_tan.x) / (par_tan.y - par_tan.x);
        float v_par = (par_tan.z - ty) / (par_tan.z - par_tan.w);
        if (u_par < 0.0 || u_par > 1.0 || v_par < 0.0 || v_par > 1.0) {
            if (inpaint_border < 0.5) {
                return float4(0.0, 0.0, 0.0, alpha_out_border);
            }
            // Opaque Layer 0: clamp into the valid interior instead of emitting a hard black
            // wedge that headset ATW, inbuilt game FG, or Forward Warp smears into the FOV.
            u_par = clamp(u_par, 0.002, 0.998);
            v_par = clamp(v_par, 0.002, 0.998);
        }
        local_uv = float2(u_par, v_par);
        sample_uv = uv_offset + local_uv * uv_scale;
    }
    float4 c = source.Sample(linear_clamp, sample_uv);
    // Universal outer-rim black-strip inpaint (Layer 0 only): removes 1-5% black disocclusion
    // rims left by inbuilt game frame-gen (DLSS/FSR/VR mods) or Hidden Area Mesh corners.
    // Zero extra taps on the interior 95%+ of pixels and on non-black borders; genuinely pitch-black
    // scenes stay exact 0 because all inward taps also read black.
    if (inpaint_border > 0.5) {
        float edge_d = min(min(local_uv.x, 1.0 - local_uv.x), min(local_uv.y, 1.0 - local_uv.y));
        if (edge_d < 0.045 && max(c.r, max(c.g, c.b)) < 0.004) {
            float2 to_center = float2(0.5, 0.5) - local_uv;
            float2 dir = to_center / max(length(to_center), 1e-4);
            static const float kSteps[6] = { 0.008, 0.016, 0.025, 0.036, 0.048, 0.062 };
            [unroll]
            for (int s = 0; s < 6; ++s) {
                float2 try_local = clamp(local_uv + dir * kSteps[s], float2(0.002, 0.002), float2(0.998, 0.998));
                float3 sc = source.SampleLevel(linear_clamp, uv_offset + try_local * uv_scale, 0.0).rgb;
                if (max(sc.r, max(sc.g, sc.b)) >= 0.006) {
                    c.rgb = sc;
                    break;
                }
            }
        }
    }
    if (encode_srgb > 0.5) {
        float3 x = saturate(c.rgb);
        float3 lo = 12.92 * x;
        float3 hi = 1.055 * pow(max(x, 1e-6), 1.0 / 2.4) - 0.055;
        float3 srgb = lerp(lo, hi, step(0.0031308, x));
        // Triangular-PDF IGN dither (~0.5 LSB) prevents 8-bit dark-sky banding before encoding;
        // gated on x > 0 so pure black stays exact 0.
        float ign1 = frac(52.9829189 * frac(dot(i.pos.xy, float2(0.06711056, 0.00583715))));
        float ign2 = frac(52.9829189 * frac(dot(i.pos.xy + float2(17.0, 9.0), float2(0.06711056, 0.00583715))));
        float dither = (ign1 + ign2 - 1.0) * (1.0 / 255.0);
        c.rgb = saturate(srgb + dither * step(1e-6, x));
    }
    return c;
}
)";
        ID3DBlob* vs_blob = nullptr;
        ID3DBlob* ps_blob = nullptr;
        ID3DBlob* errors = nullptr;
        if (FAILED(D3DCompile(kShader, strlen(kShader), nullptr, nullptr, nullptr, "vs", "vs_4_0", 0, 0,
                              &vs_blob, &errors))) {
            log(std::string("blit VS failed: ") +
                (errors != nullptr ? static_cast<const char*>(errors->GetBufferPointer()) : "?"));
            if (errors != nullptr) errors->Release();
            if (vs_blob != nullptr) vs_blob->Release();
            return false;
        }
        if (errors != nullptr) { errors->Release(); errors = nullptr; }
        if (FAILED(D3DCompile(kShader, strlen(kShader), nullptr, nullptr, nullptr, "ps", "ps_4_0", 0, 0,
                              &ps_blob, &errors))) {
            log(std::string("blit PS failed: ") +
                (errors != nullptr ? static_cast<const char*>(errors->GetBufferPointer()) : "?"));
            if (errors != nullptr) errors->Release();
            if (ps_blob != nullptr) ps_blob->Release();
            vs_blob->Release();
            return false;
        }
        if (errors != nullptr) { errors->Release(); errors = nullptr; }
        const HRESULT hr_vs = device->CreateVertexShader(
            vs_blob->GetBufferPointer(), vs_blob->GetBufferSize(), nullptr, &vs_);
        const HRESULT hr_ps = device->CreatePixelShader(
            ps_blob->GetBufferPointer(), ps_blob->GetBufferSize(), nullptr, &ps_);
        vs_blob->Release();
        ps_blob->Release();
        if (FAILED(hr_vs) || FAILED(hr_ps) || vs_ == nullptr || ps_ == nullptr) {
            return false;
        }

        D3D11_SAMPLER_DESC sampler = {};
        sampler.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        sampler.ComparisonFunc = D3D11_COMPARISON_NEVER;
        sampler.MaxLOD = D3D11_FLOAT32_MAX;
        if (FAILED(device->CreateSamplerState(&sampler, &sampler_))) return false;

        D3D11_BUFFER_DESC constants = {};
        constants.ByteWidth = sizeof(float) * 28;
        constants.Usage = D3D11_USAGE_DYNAMIC;
        constants.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        constants.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (FAILED(device->CreateBuffer(&constants, nullptr, &constants_))) return false;

        D3D11_BLEND_DESC blend = {};
        blend.RenderTarget[0].BlendEnable = TRUE;
        blend.RenderTarget[0].SrcBlend = D3D11_BLEND_ONE;
        blend.RenderTarget[0].DestBlend = D3D11_BLEND_INV_SRC_ALPHA;
        blend.RenderTarget[0].BlendOp = D3D11_BLEND_OP_ADD;
        blend.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ONE;
        blend.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
        blend.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP_ADD;
        blend.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
        return SUCCEEDED(device->CreateBlendState(&blend, &blend_state_));
    }

    void blit(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* source,
              const vr::VRTextureBounds_t& bounds, ID3D11RenderTargetView* target,
              float x, float y, float width, float height, bool alpha_blend = false,
              const EyeReprojParams* reproj = nullptr) {
        bool encode_srgb = false;
        ID3D11ShaderResourceView* view = shader_view(device, source, encode_srgb);
        if (view == nullptr) return;

        D3D11_MAPPED_SUBRESOURCE mapped = {};
        if (SUCCEEDED(context->Map(constants_, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) {
            auto* values = static_cast<float*>(mapped.pData);
            std::memset(values, 0, sizeof(float) * 28);
            values[0] = bounds.uMin;
            values[1] = bounds.vMin;
            values[2] = bounds.uMax - bounds.uMin;
            values[3] = bounds.vMax - bounds.vMin;
            values[4] = encode_srgb ? 1.0f : 0.0f;
            values[7] = alpha_blend ? 0.0f : 1.0f;
            if (reproj != nullptr && reproj->active) {
                values[5] = 1.0f;
                values[6] = alpha_blend ? 0.0f : 1.0f;
                for (int k = 0; k < 4; ++k) {
                    values[8 + k] = reproj->eye_tan[k];
                    values[12 + k] = reproj->par_tan[k];
                }
                for (int k = 0; k < 3; ++k) {
                    values[16 + k] = reproj->rot_r0[k];
                    values[20 + k] = reproj->rot_r1[k];
                    values[24 + k] = reproj->rot_r2[k];
                }
            }
            context->Unmap(constants_, 0);
        }

        D3D11_VIEWPORT viewport = {x, y, width, height, 0.0f, 1.0f};
        context->RSSetViewports(1, &viewport);
        context->OMSetRenderTargets(1, &target, nullptr);
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->IASetInputLayout(nullptr);
        context->VSSetShader(vs_, nullptr, 0);
        context->VSSetConstantBuffers(0, 1, &constants_);
        context->PSSetShader(ps_, nullptr, 0);
        context->PSSetConstantBuffers(0, 1, &constants_);
        context->PSSetSamplers(0, 1, &sampler_);
        context->PSSetShaderResources(0, 1, &view);
        context->OMSetBlendState(alpha_blend ? blend_state_ : nullptr, nullptr, 0xffffffff);
        context->OMSetDepthStencilState(nullptr, 0);
        context->RSSetState(nullptr);
        context->Draw(3, 0);

        ID3D11ShaderResourceView* none = nullptr;
        context->PSSetShaderResources(0, 1, &none);
        ID3D11RenderTargetView* no_target = nullptr;
        context->OMSetRenderTargets(1, &no_target, nullptr);
    }

    void release() {
        for (auto& entry : views_) if (entry.second.view) entry.second.view->Release();
        views_.clear();
        if (vs_) { vs_->Release(); vs_ = nullptr; }
        if (ps_) { ps_->Release(); ps_ = nullptr; }
        if (sampler_) { sampler_->Release(); sampler_ = nullptr; }
        if (constants_) { constants_->Release(); constants_ = nullptr; }
        if (blend_state_) { blend_state_->Release(); blend_state_ = nullptr; }
    }

private:
    struct CachedView {
        ID3D11ShaderResourceView* view = nullptr;
        bool is_linear_in_shader = false;
    };

    static bool format_linearizes_on_sample(DXGI_FORMAT fmt) {
        switch (fmt) {
        case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
        case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
        case DXGI_FORMAT_B8G8R8X8_UNORM_SRGB:
        case DXGI_FORMAT_R16G16B16A16_FLOAT:
        case DXGI_FORMAT_R11G11B10_FLOAT:
            return true;
        default:
            return false;
        }
    }

public:
    void evict_texture(ID3D11Texture2D* texture) {
        if (texture == nullptr) return;
        auto it = views_.find(texture);
        if (it != views_.end()) {
            if (it->second.view != nullptr) it->second.view->Release();
            views_.erase(it);
        }
    }

private:
    ID3D11ShaderResourceView* shader_view(ID3D11Device* device, ID3D11Texture2D* texture, bool& encode_srgb) {
        auto cached = views_.find(texture);
        if (cached != views_.end()) {
            encode_srgb = cached->second.is_linear_in_shader;
            return cached->second.view;
        }

        D3D11_TEXTURE2D_DESC desc = {};
        texture->GetDesc(&desc);
        D3D11_SHADER_RESOURCE_VIEW_DESC view_desc = {};
        view_desc.Format = desc.Format;
        view_desc.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        view_desc.Texture2D.MipLevels = 1;
        ID3D11ShaderResourceView* view = nullptr;
        if (FAILED(device->CreateShaderResourceView(texture, &view_desc, &view))) return nullptr;
        const bool is_linear = format_linearizes_on_sample(desc.Format);
        views_[texture] = {view, is_linear};
        encode_srgb = is_linear;
        return view;
    }

    ID3D11VertexShader* vs_ = nullptr;
    ID3D11PixelShader* ps_ = nullptr;
    ID3D11SamplerState* sampler_ = nullptr;
    ID3D11Buffer* constants_ = nullptr;
    ID3D11BlendState* blend_state_ = nullptr;
    std::map<ID3D11Texture2D*, CachedView> views_;
};

struct TextureSet {
    uint32_t pid = 0;
    ID3D11Texture2D* textures[3] = {};
    HANDLE handles[3] = {};
};

} // namespace pyrolinkvr::bridge
