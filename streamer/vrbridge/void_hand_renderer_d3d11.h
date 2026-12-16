#pragma once

#include "gltf_hand_mesh.h"
#include "hand_tracking_channel.h"
#include "pose_state.h"
#include "vr_config.h"
#include "vr_log.h"
#include "vr_math.h"
#include "vr_platform.h"

#include <d3d11.h>
#include <d3dcompiler.h>
#include <openvr_driver.h>

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

namespace pyrolinkvr::bridge {

// Renders live 90 Hz stereoscopic 3D articulating Cyberpunk asymmetric hands directly into
// DirectMode's stereo render target when SteamVR's vrcompositor void/dashboard layer is active:
//   - Left hand  (side 0): Organic human hand with warm skin shading, subtle fingernails,
//                          and a brushed-titanium wrist cuff with cyan LED bar.
//   - Right hand (side 1): Cyberpunk robotic prosthetic with faceted gunmetal phalanx armor,
//                          brushed gold mechanical hinges & knuckle bridge, carbon palm chassis,
//                          wrist piston struts, and amber/cyan emissive accents.
struct VoidHandColorPreset {
    float albedo_tint[3];
    float metallic;
    float roughness;
    float sss_strength;
    float cyber_accent[4];
};

inline const VoidHandColorPreset& GetVoidHandColorPreset(uint32_t color_id) {
    static constexpr VoidHandColorPreset kPresets[9] = {
        { {0.72f, 0.74f, 0.78f}, 0.05f, 0.74f, 0.00f, {0.25f, 0.85f, 1.00f, 0.06f} }, // 0: ClassicWhite
        { {0.07f, 0.08f, 0.10f}, 0.32f, 0.48f, 0.00f, {0.15f, 0.85f, 1.00f, 0.18f} }, // 1: StealthCarbon (default)
        { {0.06f, 0.36f, 0.50f}, 0.45f, 0.36f, 0.00f, {0.10f, 0.90f, 1.00f, 0.28f} }, // 2: CyberpunkCyan
        { {0.56f, 0.32f, 0.07f}, 0.75f, 0.32f, 0.00f, {1.00f, 0.68f, 0.16f, 0.16f} }, // 3: AmberGold
        { {0.42f, 0.05f, 0.06f}, 0.30f, 0.42f, 0.00f, {1.00f, 0.28f, 0.15f, 0.16f} }, // 4: Crimson
        { {0.05f, 0.34f, 0.16f}, 0.28f, 0.44f, 0.00f, {0.22f, 0.95f, 0.52f, 0.16f} }, // 5: Emerald
        { {0.58f, 0.35f, 0.25f}, 0.00f, 0.68f, 0.70f, {1.00f, 0.80f, 0.65f, 0.04f} }, // 6: LightSkin
        { {0.32f, 0.17f, 0.10f}, 0.00f, 0.65f, 0.70f, {0.95f, 0.70f, 0.52f, 0.04f} }, // 7: MediumSkin
        { {0.12f, 0.06f, 0.04f}, 0.00f, 0.62f, 0.70f, {0.85f, 0.58f, 0.42f, 0.04f} }, // 8: DeepSkin
    };
    return kPresets[(color_id < 9u) ? color_id : 1u];
}

class VoidHandRenderer {
public:
    bool init(ID3D11Device* device) {
        if (device == nullptr) return false;
        static const char* kHandShader = R"(
cbuffer HandCamera : register(b0) {
    row_major float4x4 view_proj;
    float4 eye_pos_world;
};
struct VsIn {
    float3 pos    : POSITION;
    float3 normal : NORMAL;
    float3 albedo : COLOR0;
    float4 mat    : TEXCOORD0; // x=metallic, y=roughness, z=emissive, w=emissive_hue
};
struct VsOut {
    float4 pos       : SV_POSITION;
    float3 world_pos : TEXCOORD0;
    float3 world_nrm : TEXCOORD1;
    float3 albedo    : TEXCOORD2;
    float4 mat       : TEXCOORD3;
};
VsOut vs(VsIn i) {
    VsOut o;
    o.pos       = mul(view_proj, float4(i.pos, 1.0));
    o.world_pos = i.pos;
    o.world_nrm = i.normal;
    o.albedo    = i.albedo;
    o.mat       = i.mat;
    return o;
}
float4 ps_color(VsOut i) : SV_TARGET {
    float3 N = normalize(i.world_nrm);
    float3 V = normalize(eye_pos_world.xyz - i.world_pos);
    // Flip normal for double-sided faces so palm/armor never turns black.
    if (dot(N, V) < 0.0) N = -N;

    float metallic  = saturate(i.mat.x);
    float roughness = clamp(i.mat.y, 0.12, 0.95);
    float emissive  = saturate(i.mat.z);
    float hue       = saturate(i.mat.w);

    // Two studio lights: cool overhead key + warm side fill.
    float3 L1 = normalize(float3(0.35, 0.85, 0.40));
    float3 L2 = normalize(float3(-0.60, 0.20, -0.55));
    float3 C1 = float3(1.05, 1.08, 1.12);
    float3 C2 = float3(0.42, 0.48, 0.56);

    // Soft wrap diffuse for organic skin; crisp Lambert for metal.
    float wrap = (1.0 - metallic) * 0.35;
    float ndl1 = saturate((dot(N, L1) + wrap) / (1.0 + wrap));
    float ndl2 = saturate((dot(N, L2) + wrap) / (1.0 + wrap));

    float3 H1 = normalize(L1 + V);
    float3 H2 = normalize(L2 + V);
    float spec_pow = lerp(96.0, 8.0, roughness * roughness);
    float spec1 = pow(saturate(dot(N, H1)), spec_pow) * (0.25 + 0.75 * (1.0 - roughness));
    float spec2 = pow(saturate(dot(N, H2)), spec_pow) * (0.20 + 0.60 * (1.0 - roughness));

    // Procedural dark-grid studio environment reflection for brushed gold & gunmetal.
    float3 R = reflect(-V, N);
    float env_sky = saturate(R.y * 0.5 + 0.5);
    float3 env_col = lerp(float3(0.05, 0.08, 0.12), float3(0.38, 0.52, 0.68), env_sky * env_sky);

    float3 F0 = lerp(float3(0.04, 0.04, 0.04), i.albedo, metallic);
    float ndotv = saturate(dot(N, V));
    float fresnel = pow(1.0 - ndotv, 4.0);
    float3 F = F0 + (1.0 - F0) * fresnel;

    float3 kd = (1.0 - metallic) * i.albedo;
    float3 diffuse = kd * (ndl1 * C1 + ndl2 * C2 + float3(0.16, 0.18, 0.21));
    float3 specular = F * (spec1 * C1 + spec2 * C2) + F * env_col * (1.0 - roughness * 0.65);

    float3 em_col = lerp(float3(0.20, 0.90, 1.00), float3(1.00, 0.45, 0.10), hue);
    float3 final_col = diffuse + specular + em_col * (emissive * 1.45);
    return float4(saturate(final_col), 1.0);
}
)";
        ID3DBlob* vs_blob = nullptr;
        ID3DBlob* ps_color_blob = nullptr;
        ID3DBlob* errors = nullptr;
        if (FAILED(D3DCompile(kHandShader, strlen(kHandShader), nullptr, nullptr, nullptr,
                              "vs", "vs_4_0", 0, 0, &vs_blob, &errors)) ||
            FAILED(D3DCompile(kHandShader, strlen(kHandShader), nullptr, nullptr, nullptr,
                              "ps_color", "ps_4_0", 0, 0, &ps_color_blob, &errors))) {
            log(std::string("void hand shader failed: ") +
                (errors != nullptr ? static_cast<const char*>(errors->GetBufferPointer()) : "?"));
            if (vs_blob) vs_blob->Release();
            if (ps_color_blob) ps_color_blob->Release();
            if (errors) errors->Release();
            return false;
        }
        if (errors) errors->Release();

        const HRESULT hr_vs = device->CreateVertexShader(
            vs_blob->GetBufferPointer(), vs_blob->GetBufferSize(), nullptr, &vs_);
        const HRESULT hr_psc = device->CreatePixelShader(
            ps_color_blob->GetBufferPointer(), ps_color_blob->GetBufferSize(), nullptr, &ps_color_);

        const D3D11_INPUT_ELEMENT_DESC layout_desc[] = {
            {"POSITION", 0, DXGI_FORMAT_R32G32B32_FLOAT,    0, 0,  D3D11_INPUT_PER_VERTEX_DATA, 0},
            {"NORMAL",   0, DXGI_FORMAT_R32G32B32_FLOAT,    0, 12, D3D11_INPUT_PER_VERTEX_DATA, 0},
            {"COLOR",    0, DXGI_FORMAT_R32G32B32_FLOAT,    0, 24, D3D11_INPUT_PER_VERTEX_DATA, 0},
            {"TEXCOORD", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, 36, D3D11_INPUT_PER_VERTEX_DATA, 0},
        };
        const HRESULT hr_il = device->CreateInputLayout(
            layout_desc, 4, vs_blob->GetBufferPointer(), vs_blob->GetBufferSize(), &input_layout_);

        vs_blob->Release();
        ps_color_blob->Release();
        if (FAILED(hr_vs) || FAILED(hr_psc) || FAILED(hr_il)) {
            release();
            return false;
        }

        D3D11_BUFFER_DESC cb_desc = {};
        cb_desc.ByteWidth = sizeof(CameraConstants);
        cb_desc.Usage = D3D11_USAGE_DYNAMIC;
        cb_desc.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        cb_desc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (FAILED(device->CreateBuffer(&cb_desc, nullptr, &cb_))) {
            release();
            return false;
        }

        D3D11_BUFFER_DESC vb_desc = {};
        vb_desc.ByteWidth = kMaxVertices * sizeof(Vertex);
        vb_desc.Usage = D3D11_USAGE_DYNAMIC;
        vb_desc.BindFlags = D3D11_BIND_VERTEX_BUFFER;
        vb_desc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (FAILED(device->CreateBuffer(&vb_desc, nullptr, &vb_))) {
            release();
            return false;
        }

        D3D11_RASTERIZER_DESC rs = {};
        rs.FillMode = D3D11_FILL_SOLID;
        rs.CullMode = D3D11_CULL_NONE;
        rs.DepthClipEnable = TRUE;
        if (FAILED(device->CreateRasterizerState(&rs, &raster_state_))) {
            release();
            return false;
        }

        D3D11_DEPTH_STENCIL_DESC ds_write = {};
        ds_write.DepthEnable = TRUE;
        ds_write.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ALL;
        ds_write.DepthFunc = D3D11_COMPARISON_LESS;
        if (FAILED(device->CreateDepthStencilState(&ds_write, &ds_write_))) {
            release();
            return false;
        }

        D3D11_BLEND_DESC blend_opaque = {};
        blend_opaque.RenderTarget[0].BlendEnable = FALSE;
        blend_opaque.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
        if (FAILED(device->CreateBlendState(&blend_opaque, &blend_opaque_))) {
            release();
            return false;
        }

        verts_.reserve(kMaxVertices);
        init_skinned_pipeline(device);
        load_glb_assets(device);
        ready_ = true;
        return true;
    }

    bool render(ID3D11Device* device,
                ID3D11DeviceContext* context,
                ID3D11RenderTargetView* target,
                uint32_t eye_width,
                uint32_t eye_height,
                const vr::HmdMatrix34_t hmd_pose[2],
                const PoseState& pose_state,
                const EyeReprojParams reproj[2],
                float fallback_fov_tan,
                double fallback_ipd) {
        if (!ready_ || device == nullptr || context == nullptr || target == nullptr ||
            eye_width == 0 || eye_height == 0) {
            return false;
        }

        PoseState::VoidHandSnapshot hands[2]{};
        {
            std::lock_guard<std::mutex> lock(const_cast<std::mutex&>(pose_state.void_hand_mutex));
            hands[0] = pose_state.void_hands[0];
            hands[1] = pose_state.void_hands[1];
        }
        if (!hands[0].active && !hands[1].active) {
            return false;
        }

        const bool use_glb[2] = {
            hands[0].active && skinned_ready_ && glb_hands_[0].ready(),
            hands[1].active && skinned_ready_ && glb_hands_[1].ready(),
        };
        const bool any_glb = use_glb[0] || use_glb[1];

        verts_.clear();
        if (hands[0].active && !use_glb[0]) append_human_left_hand(hands[0]);
        if (hands[1].active && !use_glb[1]) append_cybernetic_right_hand(hands[1]);
        const bool any_proc = !verts_.empty();
        if (!any_glb && !any_proc) {
            return false;
        }

        if (!ensure_depth_buffer(device, eye_width * 2, eye_height)) {
            return false;
        }

        uint32_t vert_count = 0;
        if (any_proc) {
            D3D11_MAPPED_SUBRESOURCE vb_map = {};
            if (FAILED(context->Map(vb_, 0, D3D11_MAP_WRITE_DISCARD, 0, &vb_map))) {
                return false;
            }
            vert_count = (std::min)(static_cast<uint32_t>(verts_.size()), kMaxVertices);
            std::memcpy(vb_map.pData, verts_.data(), vert_count * sizeof(Vertex));
            context->Unmap(vb_, 0);
        }

        context->ClearDepthStencilView(dsv_, D3D11_CLEAR_DEPTH, 1.0f, 0);

        // Snapshot live eye optics and head orientation under pose mutex.
        float fov_l[4]{}, fov_r[4]{};
        bool have_fov = false;
        float eye_offset[2][3]{};
        vr::HmdQuaternion_t eye_rot[2]{{1, 0, 0, 0}, {1, 0, 0, 0}};
        vr::HmdQuaternion_t head_rot{1, 0, 0, 0};
        bool have_eyes = false;
        {
            std::lock_guard<std::mutex> lock(const_cast<std::mutex&>(pose_state.mutex));
            have_fov = pose_state.have_fov;
            have_eyes = pose_state.have_eyes;
            head_rot = pose_state.orientation;
            std::memcpy(fov_l, pose_state.fov, sizeof(fov_l));
            std::memcpy(fov_r, pose_state.fov2, sizeof(fov_r));
            for (int k = 0; k < 3; ++k) {
                eye_offset[0][k] = pose_state.eye_left[k];
                eye_offset[1][k] = pose_state.eye_right[k];
            }
            eye_rot[0] = pose_state.eye_left_rot;
            eye_rot[1] = pose_state.eye_right_rot;
        }
        // Convert world-space eye_left/eye_right and eye_rot into head-local EyeToHead
        // transforms (matching driver_pyrolinkvr.cpp) so both parallel and canted headsets
        // align automatically with zero hardcoded IPD/FOV.
        const vr::HmdQuaternion_t head_inv = {head_rot.w, -head_rot.x, -head_rot.y, -head_rot.z};

        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->RSSetState(raster_state_);
        context->OMSetRenderTargets(1, &target, dsv_);
        context->OMSetDepthStencilState(ds_write_, 0);
        context->OMSetBlendState(blend_opaque_, nullptr, 0xffffffff);

        // Precompute GPU skinning bone palettes once per frame for active glTF hands.
        Mat4x4 bone_palettes[2][GltfHandMesh::kMaxSkinJoints]{};
        for (int s = 0; s < 2; ++s) {
            if (use_glb[s]) {
                glb_hands_[s].build_bone_palette(hands[s], bone_palettes[s]);
            }
        }

        for (int eye = 0; eye < 2; ++eye) {
            float tan_l = -fallback_fov_tan * (float(eye_width) / float(eye_height));
            float tan_r = +fallback_fov_tan * (float(eye_width) / float(eye_height));
            float tan_u = +fallback_fov_tan;
            float tan_d = -fallback_fov_tan;
            if (reproj[eye].active) {
                tan_l = reproj[eye].eye_tan[0];
                tan_r = reproj[eye].eye_tan[1];
                tan_u = reproj[eye].eye_tan[2];
                tan_d = reproj[eye].eye_tan[3];
            } else if (have_fov) {
                const float* f = (eye == 1 && fov_r[1] != 0.0f) ? fov_r : fov_l;
                tan_l = std::tan(f[0]);
                tan_r = std::tan(f[1]);
                tan_u = std::tan(f[2]);
                tan_d = std::tan(f[3]);
            }

            double local_eye[3] = {eye == 0 ? -fallback_ipd * 0.5 : +fallback_ipd * 0.5, 0.0, 0.0};
            vr::HmdQuaternion_t rel_q{1, 0, 0, 0};
            if (have_eyes) {
                const double half_sep[3] = {
                    (eye == 0 ? -0.5 : +0.5) * (double(eye_offset[1][0]) - double(eye_offset[0][0])),
                    (eye == 0 ? -0.5 : +0.5) * (double(eye_offset[1][1]) - double(eye_offset[0][1])),
                    (eye == 0 ? -0.5 : +0.5) * (double(eye_offset[1][2]) - double(eye_offset[0][2])),
                };
                quat_rotate(head_inv, half_sep, local_eye);
                rel_q = normalize_quat(quat_mul(head_inv, eye_rot[eye]));
            }
            const vr::HmdMatrix34_t e2h = build_eye_to_head(rel_q, local_eye);

            const vr::HmdMatrix34_t eye_world = mul_34(hmd_pose[eye], e2h);
            float vp_mat[16]{};
            build_view_proj(eye_world, tan_l, tan_r, tan_u, tan_d, 0.03f, 20.0f, vp_mat);

            D3D11_VIEWPORT vp = {
                eye == 0 ? 0.0f : float(eye_width),
                0.0f,
                float(eye_width),
                float(eye_height),
                0.0f,
                1.0f,
            };
            context->RSSetViewports(1, &vp);

            // 1. Draw GPU-skinned glTF PBR hands when loaded.
            if (any_glb) {
                const UINT sk_stride = sizeof(SkinnedHandVertex);
                const UINT sk_offset = 0;
                context->IASetInputLayout(skinned_il_);
                context->VSSetShader(vs_skinned_, nullptr, 0);
                context->PSSetShader(ps_pbr_, nullptr, 0);
                context->PSSetSamplers(0, 1, &sampler_);
                ID3D11Buffer* vs_cbs[2] = {skinned_cb_, bone_cb_};
                context->VSSetConstantBuffers(0, 2, vs_cbs);
                ID3D11Buffer* ps_cbs[3] = {skinned_cb_, nullptr, mat_cb_};
                context->PSSetConstantBuffers(0, 3, ps_cbs);

                for (int s = 0; s < 2; ++s) {
                    if (!use_glb[s]) continue;
                    SkinnedCameraConstants scc{};
                    std::memcpy(scc.view_proj, vp_mat, sizeof(vp_mat));
                    scc.eye_pos_world[0] = eye_world.m[0][3];
                    scc.eye_pos_world[1] = eye_world.m[1][3];
                    scc.eye_pos_world[2] = eye_world.m[2][3];
                    scc.eye_pos_world[3] = 1.0f;
                    const uint32_t color_id = pose_state.void_hand_color.load(std::memory_order_relaxed);
                    const VoidHandColorPreset& preset = GetVoidHandColorPreset(color_id);
                    if (glb_is_custom_[s]) {
                        scc.material_tint[0] = 1.0f; scc.material_tint[1] = 1.0f;
                        scc.material_tint[2] = 1.0f; scc.material_tint[3] = 0.0f;
                    } else {
                        scc.material_tint[0] = preset.albedo_tint[0];
                        scc.material_tint[1] = preset.albedo_tint[1];
                        scc.material_tint[2] = preset.albedo_tint[2];
                        scc.material_tint[3] = preset.sss_strength;
                    }
                    scc.cyber_accent[0] = preset.cyber_accent[0];
                    scc.cyber_accent[1] = preset.cyber_accent[1];
                    scc.cyber_accent[2] = preset.cyber_accent[2];
                    scc.cyber_accent[3] = (std::max)(preset.cyber_accent[3], hands[s].pinch);

                    D3D11_MAPPED_SUBRESOURCE cb_map = {};
                    if (SUCCEEDED(context->Map(skinned_cb_, 0, D3D11_MAP_WRITE_DISCARD, 0, &cb_map))) {
                        std::memcpy(cb_map.pData, &scc, sizeof(scc));
                        context->Unmap(skinned_cb_, 0);
                    }
                    D3D11_MAPPED_SUBRESOURCE bm_map = {};
                    if (SUCCEEDED(context->Map(bone_cb_, 0, D3D11_MAP_WRITE_DISCARD, 0, &bm_map))) {
                        std::memcpy(bm_map.pData, bone_palettes[s], sizeof(bone_palettes[s]));
                        context->Unmap(bone_cb_, 0);
                    }

                    ID3D11Buffer* gvb = glb_hands_[s].vb();
                    context->IASetVertexBuffers(0, 1, &gvb, &sk_stride, &sk_offset);
                    context->IASetIndexBuffer(glb_hands_[s].ib(), DXGI_FORMAT_R32_UINT, 0);

                    for (const auto& sub : glb_hands_[s].submeshes()) {
                        const auto& mat = glb_hands_[s].material(sub.material_index);

                        MaterialConstants mc{};
                        for (int k = 0; k < 4; ++k) mc.base_color_factor[k] = mat.base_color_factor[k];
                        if (!glb_is_custom_[s]) {
                            mc.pbr_factors[0] = preset.metallic;
                            mc.pbr_factors[1] = preset.roughness;
                            mc.pbr_factors[2] = preset.sss_strength;
                        } else {
                            mc.pbr_factors[0] = mat.metallic_factor;
                            mc.pbr_factors[1] = mat.roughness_factor;
                            mc.pbr_factors[2] = (std::max)(mat.sss_strength, scc.material_tint[3]);
                        }
                        mc.pbr_factors[3] = hands[s].pinch;
                        mc.emissive_factor[0] = mat.emissive_factor[0];
                        mc.emissive_factor[1] = mat.emissive_factor[1];
                        mc.emissive_factor[2] = mat.emissive_factor[2];
                        mc.emissive_factor[3] = 1.0f;

                        D3D11_MAPPED_SUBRESOURCE mat_map = {};
                        if (SUCCEEDED(context->Map(mat_cb_, 0, D3D11_MAP_WRITE_DISCARD, 0, &mat_map))) {
                            std::memcpy(mat_map.pData, &mc, sizeof(mc));
                            context->Unmap(mat_cb_, 0);
                        }

                        ID3D11ShaderResourceView* srvs[4] = {
                            mat.base_color_srv,
                            mat.normal_srv,
                            mat.orm_srv,
                            mat.emissive_srv,
                        };
                        context->PSSetShaderResources(0, 4, srvs);
                        context->DrawIndexed(sub.index_count, sub.index_offset, 0);
                    }
                }
                ID3D11ShaderResourceView* null_srvs[4] = {};
                context->PSSetShaderResources(0, 4, null_srvs);
            }

            // 2. Draw procedural Cyberpunk fallback for any hand without a loaded .glb.
            if (any_proc) {
                const UINT stride = sizeof(Vertex);
                const UINT offset = 0;
                context->IASetInputLayout(input_layout_);
                context->IASetVertexBuffers(0, 1, &vb_, &stride, &offset);
                context->VSSetShader(vs_, nullptr, 0);
                context->PSSetShader(ps_color_, nullptr, 0);
                context->VSSetConstantBuffers(0, 1, &cb_);
                context->PSSetConstantBuffers(0, 1, &cb_);

                CameraConstants cc{};
                std::memcpy(cc.view_proj, vp_mat, sizeof(vp_mat));
                cc.eye_pos_world[0] = eye_world.m[0][3];
                cc.eye_pos_world[1] = eye_world.m[1][3];
                cc.eye_pos_world[2] = eye_world.m[2][3];
                cc.eye_pos_world[3] = 1.0f;

                D3D11_MAPPED_SUBRESOURCE cb_map = {};
                if (SUCCEEDED(context->Map(cb_, 0, D3D11_MAP_WRITE_DISCARD, 0, &cb_map))) {
                    std::memcpy(cb_map.pData, &cc, sizeof(cc));
                    context->Unmap(cb_, 0);
                }
                context->Draw(vert_count, 0);
            }
        }

        // Restore clean pipeline state.
        ID3D11RenderTargetView* no_rtv = nullptr;
        context->OMSetRenderTargets(1, &no_rtv, nullptr);
        context->OMSetDepthStencilState(nullptr, 0);
        context->OMSetBlendState(nullptr, nullptr, 0xffffffff);
        context->RSSetState(nullptr);
        return true;
    }

    void release() {
        ready_ = false;
        skinned_ready_ = false;
        glb_hands_[0].release();
        glb_hands_[1].release();
        if (sampler_)     { sampler_->Release();     sampler_ = nullptr; }
        if (mat_cb_)      { mat_cb_->Release();      mat_cb_ = nullptr; }
        if (bone_cb_)     { bone_cb_->Release();     bone_cb_ = nullptr; }
        if (skinned_cb_)  { skinned_cb_->Release();  skinned_cb_ = nullptr; }
        if (skinned_il_)  { skinned_il_->Release();  skinned_il_ = nullptr; }
        if (ps_pbr_)      { ps_pbr_->Release();      ps_pbr_ = nullptr; }
        if (vs_skinned_)  { vs_skinned_->Release();  vs_skinned_ = nullptr; }
        if (dsv_) { dsv_->Release(); dsv_ = nullptr; }
        if (depth_tex_) { depth_tex_->Release(); depth_tex_ = nullptr; }
        if (blend_opaque_) { blend_opaque_->Release(); blend_opaque_ = nullptr; }
        if (ds_write_) { ds_write_->Release(); ds_write_ = nullptr; }
        if (raster_state_) { raster_state_->Release(); raster_state_ = nullptr; }
        if (vb_) { vb_->Release(); vb_ = nullptr; }
        if (cb_) { cb_->Release(); cb_ = nullptr; }
        if (input_layout_) { input_layout_->Release(); input_layout_ = nullptr; }
        if (ps_color_) { ps_color_->Release(); ps_color_ = nullptr; }
        if (vs_) { vs_->Release(); vs_ = nullptr; }
        depth_w_ = depth_h_ = 0;
    }

private:
    struct Vertex {
        float px, py, pz;
        float nx, ny, nz;
        float r, g, b;
        float metallic;
        float roughness;
        float emissive;
        float emissive_hue;
    };

    struct CameraConstants {
        float view_proj[16];
        float eye_pos_world[4];
    };

    struct SkinnedCameraConstants {
        float view_proj[16];
        float eye_pos_world[4];
        float material_tint[4];
        float cyber_accent[4];
    };

    struct MaterialConstants {
        float base_color_factor[4]; // rgb + alpha
        float pbr_factors[4];       // x=metallic, y=roughness, z=sss_strength, w=pinch_glow
        float emissive_factor[4];   // rgb + unused
    };

    void init_skinned_pipeline(ID3D11Device* device) {
        static const char* kSkinnedShader = R"(
cbuffer HandCamera : register(b0) {
    row_major float4x4 view_proj;
    float4 eye_pos_world;
    float4 material_tint;   // rgb = fallback tint multiplier, w = fallback sss_strength
    float4 cyber_accent;    // rgb = fallback emissive accent, w = pinch_glow
};
cbuffer BonePalette : register(b1) {
    row_major float4x4 bones[64];
};
cbuffer MaterialParams : register(b2) {
    float4 base_color_factor; // rgb + alpha
    float4 pbr_factors;       // x = metallic, y = roughness, z = sss_strength, w = pinch_glow
    float4 emissive_factor;   // rgb + unused
};
Texture2D tex_base_color : register(t0);
Texture2D tex_normal     : register(t1);
Texture2D tex_orm        : register(t2);
Texture2D tex_emissive   : register(t3);
SamplerState samp_linear : register(s0);

struct VsSkinnedIn {
    float3 pos     : POSITION;
    float3 normal  : NORMAL;
    float4 tangent : TANGENT;
    float2 uv      : TEXCOORD0;
    uint4  joints  : BLENDINDICES;
    float4 weights : BLENDWEIGHT;
};
struct VsSkinnedOut {
    float4 pos       : SV_POSITION;
    float3 world_pos : TEXCOORD0;
    float3 world_nrm : TEXCOORD1;
    float4 world_tan : TEXCOORD2;
    float2 uv        : TEXCOORD3;
};
VsSkinnedOut vs_skinned(VsSkinnedIn i) {
    float4x4 skin =
        bones[i.joints.x] * i.weights.x +
        bones[i.joints.y] * i.weights.y +
        bones[i.joints.z] * i.weights.z +
        bones[i.joints.w] * i.weights.w;
    float4 wp = mul(skin, float4(i.pos, 1.0));
    float3 wn = normalize(mul((float3x3)skin, i.normal));
    float3 wt = normalize(mul((float3x3)skin, i.tangent.xyz));
    VsSkinnedOut o;
    o.pos       = mul(view_proj, wp);
    o.world_pos = wp.xyz;
    o.world_nrm = wn;
    o.world_tan = float4(wt, i.tangent.w);
    o.uv        = i.uv;
    return o;
}
float4 ps_pbr(VsSkinnedOut i) : SV_TARGET {
    float4 base_tex = tex_base_color.Sample(samp_linear, i.uv);
    float3 albedo   = pow(saturate(base_tex.rgb), 2.2) * base_color_factor.rgb * material_tint.rgb;
    float3 orm      = tex_orm.Sample(samp_linear, i.uv).rgb;
    float ao        = orm.r;
    float roughness = clamp(orm.g * pbr_factors.y, 0.08, 0.96);
    float metallic  = saturate(orm.b * pbr_factors.x);

    float3 N = normalize(i.world_nrm);
    float3 t_ortho = i.world_tan.xyz - N * dot(i.world_tan.xyz, N);
    float t_len = length(t_ortho);
    if (t_len > 1e-4) {
        float3 T = t_ortho / t_len;
        float3 B = cross(N, T) * i.world_tan.w;
        float3 n_map = tex_normal.Sample(samp_linear, i.uv).xyz * 2.0 - 1.0;
        N = normalize(T * n_map.x + B * n_map.y + N * n_map.z);
    }

    float3 V = normalize(eye_pos_world.xyz - i.world_pos);
    if (dot(N, V) < 0.0) N = -N;
    float ndotv = saturate(dot(N, V)) + 1e-4;

    // 3-point studio lighting: warm-neutral overhead key, cool cyan void fill, warm rim
    float3 L1 = normalize(float3(0.32, 0.88, 0.35));
    float3 L2 = normalize(float3(-0.68, 0.18, -0.52));
    float3 L3 = normalize(float3(0.15, -0.45, -0.88));
    float3 C1 = float3(0.85, 0.82, 0.79);
    float3 C2 = float3(0.20, 0.36, 0.52);
    float3 C3 = float3(0.32, 0.27, 0.22);

    float sss = saturate(pbr_factors.z);
    float wrap = sss * 0.42;
    float ndl1 = saturate((dot(N, L1) + wrap) / (1.0 + wrap));
    float ndl2 = saturate((dot(N, L2) + wrap) / (1.0 + wrap));
    float ndl3 = saturate((dot(N, L3) + wrap) / (1.0 + wrap));
    float3 sss_tint = lerp(float3(1.0, 1.0, 1.0), float3(1.06, 0.72, 0.62), sss * (1.0 - saturate(dot(N, L1))));

    // Cook-Torrance GGX + Smith-GGX visibility
    float a  = roughness * roughness;
    float a2 = a * a;
    float3 F0 = lerp(float3(0.04, 0.04, 0.04), albedo, metallic);

    float3 H1 = normalize(L1 + V);
    float ndoth1 = saturate(dot(N, H1));
    float denom1 = ndoth1 * ndoth1 * (a2 - 1.0) + 1.0;
    float D1 = a2 / (3.14159265 * denom1 * denom1);
    float k  = (roughness + 1.0) * (roughness + 1.0) * 0.125;
    float G1 = (ndotv / (ndotv * (1.0 - k) + k)) * (ndl1 / (ndl1 * (1.0 - k) + k));
    float3 F1 = F0 + (1.0 - F0) * pow(1.0 - saturate(dot(H1, V)), 5.0);
    float3 spec1 = (D1 * G1 * F1) / (4.0 * ndotv * max(ndl1, 0.05) + 0.001);

    // High-contrast studio softbox + SteamVR cyan grid reflection for brushed gold & gunmetal
    float3 R = reflect(-V, N);
    float sky_band   = smoothstep(0.15, 0.85, R.y);
    float strip_glow = pow(saturate(dot(R, normalize(float3(0.2, 0.92, 0.34)))), 14.0) * (1.0 - roughness * 0.75);
    float floor_grid = smoothstep(-0.85, -0.15, -R.y) * 0.25;
    float3 env_col = lerp(float3(0.04, 0.07, 0.11), float3(0.46, 0.64, 0.82), sky_band)
                   + float3(0.85, 0.90, 0.96) * strip_glow
                   + float3(0.10, 0.38, 0.55) * floor_grid;
    float3 F_env = F0 + (1.0 - F0) * pow(1.0 - ndotv, 4.0);

    float3 kd = (1.0 - metallic) * albedo;
    float3 color = (kd * sss_tint * (ndl1 * C1 + ndl2 * C2 + ndl3 * C3 + float3(0.16, 0.19, 0.23) * ao)
                 + spec1 * C1 * ndl1
                 + F_env * env_col * (1.0 - roughness * 0.68) * ao);

    // Emissive cyan/amber LEDs from embedded emissiveTexture
    float3 em_tex = pow(saturate(tex_emissive.Sample(samp_linear, i.uv).rgb), 2.2);
    float pinch_boost = 2.4 + saturate(pbr_factors.w) * 1.4;
    color += em_tex * emissive_factor.rgb * pinch_boost;

    color = (color * (2.51 * color + 0.03)) / (color * (2.43 * color + 0.59) + 0.14);
    color = pow(saturate(color), 1.0 / 2.2);
    return float4(color, 1.0);
}
)";
        ID3DBlob* vs_b = nullptr;
        ID3DBlob* ps_b = nullptr;
        ID3DBlob* err = nullptr;
        if (FAILED(D3DCompile(kSkinnedShader, strlen(kSkinnedShader), nullptr, nullptr, nullptr,
                              "vs_skinned", "vs_4_0", 0, 0, &vs_b, &err)) ||
            FAILED(D3DCompile(kSkinnedShader, strlen(kSkinnedShader), nullptr, nullptr, nullptr,
                              "ps_pbr", "ps_4_0", 0, 0, &ps_b, &err))) {
            log(std::string("void hand skinned shader failed: ") +
                (err ? static_cast<const char*>(err->GetBufferPointer()) : "?"));
            if (vs_b) vs_b->Release();
            if (ps_b) ps_b->Release();
            if (err) err->Release();
            return;
        }
        if (err) err->Release();

        const HRESULT hr_vs = device->CreateVertexShader(vs_b->GetBufferPointer(), vs_b->GetBufferSize(), nullptr, &vs_skinned_);
        const HRESULT hr_ps = device->CreatePixelShader(ps_b->GetBufferPointer(), ps_b->GetBufferSize(), nullptr, &ps_pbr_);
        const D3D11_INPUT_ELEMENT_DESC il_desc[] = {
            {"POSITION",     0, DXGI_FORMAT_R32G32B32_FLOAT,    0, 0,  D3D11_INPUT_PER_VERTEX_DATA, 0},
            {"NORMAL",       0, DXGI_FORMAT_R32G32B32_FLOAT,    0, 12, D3D11_INPUT_PER_VERTEX_DATA, 0},
            {"TANGENT",      0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, 24, D3D11_INPUT_PER_VERTEX_DATA, 0},
            {"TEXCOORD",     0, DXGI_FORMAT_R32G32_FLOAT,       0, 40, D3D11_INPUT_PER_VERTEX_DATA, 0},
            {"BLENDINDICES", 0, DXGI_FORMAT_R32G32B32A32_UINT,  0, 48, D3D11_INPUT_PER_VERTEX_DATA, 0},
            {"BLENDWEIGHT",  0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, 64, D3D11_INPUT_PER_VERTEX_DATA, 0},
        };
        const HRESULT hr_il = device->CreateInputLayout(il_desc, 6, vs_b->GetBufferPointer(), vs_b->GetBufferSize(), &skinned_il_);
        vs_b->Release();
        ps_b->Release();

        D3D11_BUFFER_DESC scb = {};
        scb.ByteWidth = sizeof(SkinnedCameraConstants);
        scb.Usage = D3D11_USAGE_DYNAMIC;
        scb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        scb.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        const HRESULT hr_scb = device->CreateBuffer(&scb, nullptr, &skinned_cb_);

        D3D11_BUFFER_DESC bcb = {};
        bcb.ByteWidth = sizeof(Mat4x4) * GltfHandMesh::kMaxSkinJoints;
        bcb.Usage = D3D11_USAGE_DYNAMIC;
        bcb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        bcb.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        const HRESULT hr_bcb = device->CreateBuffer(&bcb, nullptr, &bone_cb_);

        D3D11_BUFFER_DESC mcb = {};
        mcb.ByteWidth = sizeof(MaterialConstants);
        mcb.Usage = D3D11_USAGE_DYNAMIC;
        mcb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        mcb.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        const HRESULT hr_mcb = device->CreateBuffer(&mcb, nullptr, &mat_cb_);

        D3D11_SAMPLER_DESC sd = {};
        sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        sd.AddressU = D3D11_TEXTURE_ADDRESS_WRAP;
        sd.AddressV = D3D11_TEXTURE_ADDRESS_WRAP;
        sd.AddressW = D3D11_TEXTURE_ADDRESS_WRAP;
        sd.MaxLOD = D3D11_FLOAT32_MAX;
        const HRESULT hr_smp = device->CreateSamplerState(&sd, &sampler_);

        skinned_ready_ = SUCCEEDED(hr_vs) && SUCCEEDED(hr_ps) && SUCCEEDED(hr_il) &&
                         SUCCEEDED(hr_scb) && SUCCEEDED(hr_bcb) && SUCCEEDED(hr_mcb) && SUCCEEDED(hr_smp);
    }

    void load_glb_assets(ID3D11Device* device) {
        if (!skinned_ready_) return;

        // Locate SteamVR's built-in vr_glove rendermodels directory.
        std::string steamvr_glove_dir;
        char rm_buf[1024] = {};
        if (vr::VRResources() &&
            vr::VRResources()->GetResourceFullPath("vr_glove", "rendermodels", rm_buf, sizeof(rm_buf)) != 0 &&
            rm_buf[0] != '\0') {
            steamvr_glove_dir = rm_buf;
        }
        if (steamvr_glove_dir.empty()) {
            const char* local_app = std::getenv("LOCALAPPDATA");
            if (local_app && local_app[0] != '\0') {
                const std::string vrpaths = join_path(join_path(local_app, "openvr"), "openvrpaths.vrpath");
                FILE* f = std::fopen(vrpaths.c_str(), "rb");
                if (f) {
                    std::string content;
                    char buf[4096];
                    size_t n = 0;
                    while ((n = std::fread(buf, 1, sizeof(buf), f)) > 0) content.append(buf, n);
                    std::fclose(f);
                    const auto pos = content.find("\"runtime\"");
                    const auto brk = (pos != std::string::npos) ? content.find('[', pos) : std::string::npos;
                    const auto q1 = (brk != std::string::npos) ? content.find('"', brk) : std::string::npos;
                    const auto q2 = (q1 != std::string::npos) ? content.find('"', q1 + 1) : std::string::npos;
                    if (q1 != std::string::npos && q2 != std::string::npos && q2 > q1 + 1) {
                        std::string raw = content.substr(q1 + 1, q2 - q1 - 1);
                        std::string clean;
                        clean.reserve(raw.size());
                        for (size_t i = 0; i < raw.size(); ++i) {
                            if (raw[i] == '\\' && i + 1 < raw.size() && raw[i + 1] == '\\') {
                                clean.push_back('\\');
                                ++i;
                            } else {
                                clean.push_back(raw[i]);
                            }
                        }
                        steamvr_glove_dir = join_path(join_path(join_path(clean, "resources"), "rendermodels"), "vr_glove");
                    }
                }
            }
        }
        if (steamvr_glove_dir.empty()) {
            steamvr_glove_dir = "C:\\Program Files (x86)\\Steam\\steamapps\\common\\SteamVR\\resources\\rendermodels\\vr_glove";
        }

        for (int s = 0; s < 2; ++s) {
            const bool is_right = (s == 1);
            const char* slim_name = is_right ? "vr_glove_right_model_slim.glb" : "vr_glove_left_model_slim.glb";
            const char* full_name = is_right ? "vr_glove_right_model.glb"      : "vr_glove_left_model.glb";
            glb_is_custom_[s] = false;

            if (!glb_hands_[s].load(device, join_path(steamvr_glove_dir, slim_name), is_right)) {
                glb_hands_[s].load(device, join_path(steamvr_glove_dir, full_name), is_right);
            }
        }
    }

    struct Mat {
        float r, g, b;
        float metallic;
        float roughness;
        float emissive;
        float hue;
    };

    struct Vec3 { float x, y, z; };

    static constexpr uint32_t kMaxVertices = 16384;

    static constexpr Mat kSkin     {0.76f, 0.57f, 0.47f, 0.00f, 0.65f, 0.0f, 0.0f};
    static constexpr Mat kNail     {0.85f, 0.73f, 0.69f, 0.00f, 0.24f, 0.0f, 0.0f};
    static constexpr Mat kTitanium {0.16f, 0.18f, 0.22f, 0.88f, 0.26f, 0.0f, 0.0f};
    static constexpr Mat kGunmetal {0.18f, 0.20f, 0.24f, 0.90f, 0.28f, 0.0f, 0.0f};
    static constexpr Mat kGold     {0.78f, 0.62f, 0.34f, 0.92f, 0.22f, 0.0f, 0.0f};
    static constexpr Mat kCarbon   {0.09f, 0.10f, 0.12f, 0.35f, 0.58f, 0.0f, 0.0f};
    static constexpr Mat kLedCyan  {0.25f, 0.92f, 1.00f, 0.10f, 0.20f, 1.0f, 0.0f};
    static constexpr Mat kLedAmber {1.00f, 0.48f, 0.12f, 0.10f, 0.20f, 1.0f, 1.0f};

    static Mat with_pinch(Mat m, float pinch) {
        if (pinch > 0.01f) {
            m.emissive = (std::max)(m.emissive, pinch * 0.85f);
            m.hue = 0.0f;
        }
        return m;
    }

    static Vec3 v_sub(Vec3 a, Vec3 b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
    static Vec3 v_add(Vec3 a, Vec3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
    static Vec3 v_mul(Vec3 a, float s) { return {a.x * s, a.y * s, a.z * s}; }
    static Vec3 v_lerp(Vec3 a, Vec3 b, float t) { return v_add(a, v_mul(v_sub(b, a), t)); }
    static float v_dot(Vec3 a, Vec3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
    static Vec3 v_cross(Vec3 a, Vec3 b) {
        return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x};
    }
    static Vec3 v_norm(Vec3 v) {
        const float len = std::sqrt(v_dot(v, v));
        return len > 1e-6f ? v_mul(v, 1.0f / len) : Vec3{0.0f, 1.0f, 0.0f};
    }

    static vr::HmdMatrix34_t mul_34(const vr::HmdMatrix34_t& a, const vr::HmdMatrix34_t& b) {
        vr::HmdMatrix34_t r{};
        for (int row = 0; row < 3; ++row) {
            for (int col = 0; col < 3; ++col) {
                r.m[row][col] = a.m[row][0] * b.m[0][col] +
                                a.m[row][1] * b.m[1][col] +
                                a.m[row][2] * b.m[2][col];
            }
            r.m[row][3] = a.m[row][0] * b.m[0][3] +
                          a.m[row][1] * b.m[1][3] +
                          a.m[row][2] * b.m[2][3] +
                          a.m[row][3];
        }
        return r;
    }

    static void build_view_proj(const vr::HmdMatrix34_t& eye_world,
                                float tan_l, float tan_r, float tan_u, float tan_d,
                                float near_z, float far_z, float out_m[16]) {
        float v[4][4] = {};
        for (int r = 0; r < 3; ++r) {
            for (int c = 0; c < 3; ++c) {
                v[r][c] = eye_world.m[c][r];
            }
            v[r][3] = -(v[r][0] * eye_world.m[0][3] +
                        v[r][1] * eye_world.m[1][3] +
                        v[r][2] * eye_world.m[2][3]);
        }
        v[3][3] = 1.0f;

        const float inv_w = 1.0f / (std::max)(tan_r - tan_l, 1e-4f);
        const float inv_h = 1.0f / (std::max)(tan_u - tan_d, 1e-4f);
        const float inv_z = 1.0f / (std::max)(far_z - near_z, 1e-4f);

        float p[4][4] = {};
        p[0][0] = 2.0f * inv_w;
        p[0][2] = (tan_r + tan_l) * inv_w;
        p[1][1] = 2.0f * inv_h;
        p[1][2] = (tan_u + tan_d) * inv_h;
        p[2][2] = -far_z * inv_z;
        p[2][3] = -(far_z * near_z) * inv_z;
        p[3][2] = -1.0f;

        float vp[4][4] = {};
        for (int r = 0; r < 4; ++r) {
            for (int c = 0; c < 4; ++c) {
                vp[r][c] = p[r][0] * v[0][c] + p[r][1] * v[1][c] +
                           p[r][2] * v[2][c] + p[r][3] * v[3][c];
            }
        }
        // Store row-major P * V directly for HLSL `row_major float4x4 view_proj` + `mul(view_proj, pos)`.
        for (int r = 0; r < 4; ++r) {
            for (int c = 0; c < 4; ++c) {
                out_m[r * 4 + c] = vp[r][c];
            }
        }
    }

    static bool joint_valid(const pyrolinkvr::PackedHandJoint& j) {
        return (j.flags & pyrolinkvr::kJointPositionValid) != 0 &&
               std::isfinite(j.px) && std::isfinite(j.py) && std::isfinite(j.pz);
    }

    static float joint_radius(const pyrolinkvr::PackedHandJoint& j, float fallback) {
        if (j.radius_mm > 0) {
            return std::clamp(float(j.radius_mm) * 0.001f, 0.0055f, 0.018f);
        }
        return fallback;
    }

    void push_tri(Vec3 a, Vec3 na, Mat ma, Vec3 b, Vec3 nb, Mat mb, Vec3 c, Vec3 nc, Mat mc) {
        if (verts_.size() + 3 > kMaxVertices) return;
        verts_.push_back({a.x, a.y, a.z, na.x, na.y, na.z, ma.r, ma.g, ma.b, ma.metallic, ma.roughness, ma.emissive, ma.hue});
        verts_.push_back({b.x, b.y, b.z, nb.x, nb.y, nb.z, mb.r, mb.g, mb.b, mb.metallic, mb.roughness, mb.emissive, mb.hue});
        verts_.push_back({c.x, c.y, c.z, nc.x, nc.y, nc.z, mc.r, mc.g, mc.b, mc.metallic, mc.roughness, mc.emissive, mc.hue});
    }

    void append_capsule_styled(Vec3 a, float ra, Mat ma, Vec3 b, float rb, Mat mb, int segs, bool faceted = false) {
        const Vec3 axis = v_sub(b, a);
        const float len = std::sqrt(v_dot(axis, axis));
        if (len < 1e-4f || len > 0.25f) return;
        const Vec3 dir = v_mul(axis, 1.0f / len);
        const Vec3 up = (std::fabs(dir.y) < 0.9f) ? Vec3{0.0f, 1.0f, 0.0f} : Vec3{1.0f, 0.0f, 0.0f};
        const Vec3 t1 = v_norm(v_cross(up, dir));
        const Vec3 t2 = v_cross(dir, t1);

        const int clamped_segs = std::clamp(segs, 4, 16);
        constexpr float kTwoPi = 6.28318530718f;
        Vec3 ring_a[16], ring_b[16], nrm[16];
        for (int i = 0; i < clamped_segs; ++i) {
            const float ang = kTwoPi * float(i) / float(clamped_segs);
            const float ca = std::cos(ang);
            const float sa = std::sin(ang);
            nrm[i] = v_add(v_mul(t1, ca), v_mul(t2, sa));
            ring_a[i] = v_add(a, v_mul(nrm[i], ra));
            ring_b[i] = v_add(b, v_mul(nrm[i], rb));
        }
        for (int i = 0; i < clamped_segs; ++i) {
            const int j = (i + 1) % clamped_segs;
            if (faceted) {
                const Vec3 fn = v_norm(v_add(nrm[i], nrm[j]));
                push_tri(ring_a[i], fn, ma, ring_b[i], fn, mb, ring_b[j], fn, mb);
                push_tri(ring_a[i], fn, ma, ring_b[j], fn, mb, ring_a[j], fn, ma);
            } else {
                push_tri(ring_a[i], nrm[i], ma, ring_b[i], nrm[i], mb, ring_b[j], nrm[j], mb);
                push_tri(ring_a[i], nrm[i], ma, ring_b[j], nrm[j], mb, ring_a[j], nrm[j], ma);
            }
        }
    }

    void append_joint_cap_styled(Vec3 center, float r, Mat mat) {
        const Vec3 dirs[6] = {
            { 1, 0, 0}, {-1, 0, 0},
            { 0, 1, 0}, { 0,-1, 0},
            { 0, 0, 1}, { 0, 0,-1},
        };
        static constexpr int kFaces[8][3] = {
            {0, 2, 4}, {4, 2, 1}, {1, 2, 5}, {5, 2, 0},
            {4, 3, 0}, {1, 3, 4}, {5, 3, 1}, {0, 3, 5},
        };
        for (const auto& f : kFaces) {
            const Vec3 d0 = dirs[f[0]], d1 = dirs[f[1]], d2 = dirs[f[2]];
            push_tri(v_add(center, v_mul(d0, r)), d0, mat,
                     v_add(center, v_mul(d1, r)), d1, mat,
                     v_add(center, v_mul(d2, r)), d2, mat);
        }
    }

    void append_box_bar(Vec3 center, Vec3 axis_x, Vec3 axis_y, Vec3 axis_z,
                        float hx, float hy, float hz, Mat mat) {
        const Vec3 dx = v_mul(axis_x, hx);
        const Vec3 dy = v_mul(axis_y, hy);
        const Vec3 dz = v_mul(axis_z, hz);
        auto corner = [&](float sx, float sy, float sz) {
            return v_add(center, v_add(v_mul(dx, sx), v_add(v_mul(dy, sy), v_mul(dz, sz))));
        };
        const Vec3 p000 = corner(-1, -1, -1), p100 = corner(1, -1, -1);
        const Vec3 p010 = corner(-1,  1, -1), p110 = corner(1,  1, -1);
        const Vec3 p001 = corner(-1, -1,  1), p101 = corner(1, -1,  1);
        const Vec3 p011 = corner(-1,  1,  1), p111 = corner(1,  1,  1);
        auto quad = [&](Vec3 a, Vec3 b, Vec3 c, Vec3 d, Vec3 n) {
            push_tri(a, n, mat, b, n, mat, c, n, mat);
            push_tri(a, n, mat, c, n, mat, d, n, mat);
        };
        quad(p010, p110, p111, p011, axis_y);
        quad(p001, p101, p100, p000, v_mul(axis_y, -1.0f));
        quad(p100, p110, p111, p101, axis_x);
        quad(p001, p011, p010, p000, v_mul(axis_x, -1.0f));
        quad(p001, p101, p111, p011, axis_z);
        quad(p100, p000, p010, p110, v_mul(axis_z, -1.0f));
    }

    // Computes an orthonormal palm frame: forward (wrist->middle), dorsal normal, lateral axis.
    static bool compute_palm_frame(const PoseState::VoidHandSnapshot& hand, bool is_right,
                                   Vec3& out_fwd, Vec3& out_dorsal, Vec3& out_lat) {
        if (!joint_valid(hand.joints[1]) || !joint_valid(hand.joints[7]) ||
            !joint_valid(hand.joints[12]) || !joint_valid(hand.joints[22])) {
            return false;
        }
        const Vec3 w  = {hand.joints[1].px,  hand.joints[1].py,  hand.joints[1].pz};
        const Vec3 ix = {hand.joints[7].px,  hand.joints[7].py,  hand.joints[7].pz};
        const Vec3 md = {hand.joints[12].px, hand.joints[12].py, hand.joints[12].pz};
        const Vec3 pk = {hand.joints[22].px, hand.joints[22].py, hand.joints[22].pz};
        out_fwd = v_norm(v_sub(md, w));
        const Vec3 across = v_norm(v_sub(ix, pk));
        // Left hand: across (pinky->index) x fwd points dorsally; Right hand: fwd x across points dorsally.
        out_dorsal = is_right ? v_norm(v_cross(out_fwd, across)) : v_norm(v_cross(across, out_fwd));
        out_lat = v_norm(v_cross(out_dorsal, out_fwd));
        return true;
    }

    // Left hand (side 0): Organic human hand with warm skin shading, subtle fingernails,
    // and a brushed-titanium wrist cuff with glowing cyan LED accent.
    void append_human_left_hand(const PoseState::VoidHandSnapshot& hand) {
        static constexpr int kSegments[][2] = {
            {1, 2}, {2, 3}, {3, 4}, {4, 5},
            {1, 6}, {6, 7}, {7, 8}, {8, 9}, {9, 10},
            {1, 11}, {11, 12}, {12, 13}, {13, 14}, {14, 15},
            {1, 16}, {16, 17}, {17, 18}, {18, 19}, {19, 20},
            {1, 21}, {21, 22}, {22, 23}, {23, 24}, {24, 25},
            {2, 7}, {7, 12}, {12, 17}, {17, 22},
        };
        auto pos_of = [&](int idx) -> Vec3 {
            return {hand.joints[idx].px, hand.joints[idx].py, hand.joints[idx].pz};
        };
        auto pinch_of = [&](int idx) -> float {
            if (idx == 5 || idx == 10) return hand.pinch;
            if (idx == 4 || idx == 9) return hand.pinch * 0.45f;
            return 0.0f;
        };

        for (const auto& seg : kSegments) {
            const int a = seg[0], b = seg[1];
            if (!joint_valid(hand.joints[a]) || !joint_valid(hand.joints[b])) continue;
            const float ra = joint_radius(hand.joints[a], 0.0095f) * 0.95f;
            const float rb = joint_radius(hand.joints[b], 0.0085f) * 0.95f;
            append_capsule_styled(pos_of(a), ra, with_pinch(kSkin, pinch_of(a)),
                                  pos_of(b), rb, with_pinch(kSkin, pinch_of(b)),
                                  /*segs=*/12, /*faceted=*/false);
        }

        for (int j = 1; j < static_cast<int>(pyrolinkvr::kHandJointCount); ++j) {
            if (!joint_valid(hand.joints[j])) continue;
            const float r = joint_radius(hand.joints[j], 0.009f) * 0.96f;
            append_joint_cap_styled(pos_of(j), r, with_pinch(kSkin, pinch_of(j)));
        }

        Vec3 fwd{}, dorsal{}, lat{};
        const bool have_frame = compute_palm_frame(hand, /*is_right=*/false, fwd, dorsal, lat);

        // Sculpted human palm web (9 mm thick).
        static constexpr int kPalmTris[][3] = {
            {1, 2, 7}, {1, 7, 12}, {1, 12, 17}, {1, 17, 22},
            {2, 3, 7},
        };
        for (const auto& t : kPalmTris) {
            if (!joint_valid(hand.joints[t[0]]) ||
                !joint_valid(hand.joints[t[1]]) ||
                !joint_valid(hand.joints[t[2]])) {
                continue;
            }
            const Vec3 p0 = pos_of(t[0]), p1 = pos_of(t[1]), p2 = pos_of(t[2]);
            Vec3 n = v_norm(v_cross(v_sub(p1, p0), v_sub(p2, p0)));
            if (have_frame && v_dot(n, dorsal) < 0.0f) n = v_mul(n, -1.0f);
            const Vec3 off = v_mul(n, 0.009f);
            const Vec3 neg_n = v_mul(n, -1.0f);
            push_tri(v_add(p0, off), n, kSkin, v_add(p1, off), n, kSkin, v_add(p2, off), n, kSkin);
            push_tri(v_sub(p0, off), neg_n, kSkin, v_sub(p2, off), neg_n, kSkin, v_sub(p1, off), neg_n, kSkin);
        }

        if (have_frame && joint_valid(hand.joints[1])) {
            // Subtle glossy fingernail plates on the 5 distal tips.
            static constexpr int kDistalPairs[5][2] = {{4, 5}, {9, 10}, {14, 15}, {19, 20}, {24, 25}};
            for (const auto& dp : kDistalPairs) {
                if (!joint_valid(hand.joints[dp[0]]) || !joint_valid(hand.joints[dp[1]])) continue;
                const Vec3 p_dist = pos_of(dp[0]);
                const Vec3 p_tip = pos_of(dp[1]);
                const Vec3 fdir = v_norm(v_sub(p_tip, p_dist));
                const Vec3 flat = v_norm(v_cross(dorsal, fdir));
                const Vec3 fnrm = v_norm(v_cross(fdir, flat));
                const float r = joint_radius(hand.joints[dp[1]], 0.007f);
                const Vec3 nail_center = v_add(v_lerp(p_dist, p_tip, 0.58f), v_mul(fnrm, r * 0.90f));
                append_box_bar(nail_center, flat, fnrm, fdir, r * 0.52f, 0.0012f, r * 0.58f, kNail);
            }

            // Short 5.5 cm forearm wrist stub + brushed-titanium wrist cuff + cyan LED bar.
            const Vec3 w = pos_of(1);
            const Vec3 forearm_end = v_sub(w, v_mul(fwd, 0.055f));
            append_capsule_styled(w, 0.025f, kSkin, forearm_end, 0.028f, kSkin, 12, false);

            const Vec3 cuff_a = v_sub(w, v_mul(fwd, 0.012f));
            const Vec3 cuff_b = v_sub(w, v_mul(fwd, 0.028f));
            append_capsule_styled(cuff_a, 0.0295f, kTitanium, cuff_b, 0.0305f, kTitanium, 12, true);

            // Glowing cyan LED strip on the dorsal wrist cuff.
            const Vec3 led_center = v_add(v_lerp(cuff_a, cuff_b, 0.5f), v_mul(dorsal, 0.031f));
            append_box_bar(led_center, lat, dorsal, fwd, 0.014f, 0.0022f, 0.0032f, kLedCyan);
        }
    }

    // Right hand (side 1): Cyberpunk robotic prosthetic with dark gunmetal beveled phalanx
    // armor plates, brushed gold mechanical hinges & dorsal knuckle bridge, carbon palm chassis,
    // wrist piston struts, and amber/cyan emissive status strips.
    void append_cybernetic_right_hand(const PoseState::VoidHandSnapshot& hand) {
        static constexpr int kPhalanges[][2] = {
            {1, 2}, {2, 3}, {3, 4}, {4, 5},
            {6, 7}, {7, 8}, {8, 9}, {9, 10},
            {11, 12}, {12, 13}, {13, 14}, {14, 15},
            {16, 17}, {17, 18}, {18, 19}, {19, 20},
            {21, 22}, {22, 23}, {23, 24}, {24, 25},
        };
        auto pos_of = [&](int idx) -> Vec3 {
            return {hand.joints[idx].px, hand.joints[idx].py, hand.joints[idx].pz};
        };
        auto pinch_of = [&](int idx) -> float {
            if (idx == 5 || idx == 10) return hand.pinch;
            if (idx == 4 || idx == 9) return hand.pinch * 0.45f;
            return 0.0f;
        };

        // Faceted 6-sided dark gunmetal armor shells inset slightly from each joint so
        // the brushed gold mechanical hinges show cleanly between segments.
        for (const auto& seg : kPhalanges) {
            const int a = seg[0], b = seg[1];
            if (!joint_valid(hand.joints[a]) || !joint_valid(hand.joints[b])) continue;
            const Vec3 pa = pos_of(a), pb = pos_of(b);
            const Vec3 ia = v_lerp(pa, pb, 0.14f);
            const Vec3 ib = v_lerp(pa, pb, 0.86f);
            const float ra = joint_radius(hand.joints[a], 0.0095f) * 0.94f;
            const float rb = joint_radius(hand.joints[b], 0.0085f) * 0.88f;
            append_capsule_styled(ia, ra, with_pinch(kGunmetal, pinch_of(a)),
                                  ib, rb, with_pinch(kGunmetal, pinch_of(b)),
                                  /*segs=*/6, /*faceted=*/true);
        }

        // Brushed gold mechanical hinge joints on all articulating joints + gunmetal fingertips.
        static constexpr int kGoldJoints[] = {2, 3, 4, 7, 8, 9, 12, 13, 14, 17, 18, 19, 22, 23, 24};
        for (int j : kGoldJoints) {
            if (!joint_valid(hand.joints[j])) continue;
            const float r = joint_radius(hand.joints[j], 0.009f) * 0.98f;
            append_joint_cap_styled(pos_of(j), r, kGold);
        }
        static constexpr int kTips[] = {5, 10, 15, 20, 25};
        for (int j : kTips) {
            if (!joint_valid(hand.joints[j])) continue;
            const float r = joint_radius(hand.joints[j], 0.0075f) * 0.92f;
            append_joint_cap_styled(pos_of(j), r, with_pinch(kGunmetal, pinch_of(j)));
        }

        // Sculpted brushed-gold dorsal knuckle armor bridge across 7-12-17-22.
        static constexpr int kKnuckleBridge[][2] = {{2, 7}, {7, 12}, {12, 17}, {17, 22}};
        for (const auto& kb : kKnuckleBridge) {
            if (!joint_valid(hand.joints[kb[0]]) || !joint_valid(hand.joints[kb[1]])) continue;
            append_capsule_styled(pos_of(kb[0]), 0.0085f, kGold, pos_of(kb[1]), 0.0085f, kGold, 6, true);
        }

        Vec3 fwd{}, dorsal{}, lat{};
        const bool have_frame = compute_palm_frame(hand, /*is_right=*/true, fwd, dorsal, lat);

        // Carbon-dark palm chassis + dorsal gunmetal armor plate.
        static constexpr int kPalmTris[][3] = {
            {1, 2, 7}, {1, 7, 12}, {1, 12, 17}, {1, 17, 22},
            {2, 3, 7},
        };
        for (const auto& t : kPalmTris) {
            if (!joint_valid(hand.joints[t[0]]) ||
                !joint_valid(hand.joints[t[1]]) ||
                !joint_valid(hand.joints[t[2]])) {
                continue;
            }
            const Vec3 p0 = pos_of(t[0]), p1 = pos_of(t[1]), p2 = pos_of(t[2]);
            Vec3 n = v_norm(v_cross(v_sub(p1, p0), v_sub(p2, p0)));
            if (have_frame && v_dot(n, dorsal) < 0.0f) n = v_mul(n, -1.0f);
            const Vec3 off_dorsal = v_mul(n, 0.010f);
            const Vec3 off_palmar = v_mul(n, 0.0085f);
            const Vec3 neg_n = v_mul(n, -1.0f);
            push_tri(v_add(p0, off_dorsal), n, kGunmetal, v_add(p1, off_dorsal), n, kGunmetal, v_add(p2, off_dorsal), n, kGunmetal);
            push_tri(v_sub(p0, off_palmar), neg_n, kCarbon, v_sub(p2, off_palmar), neg_n, kCarbon, v_sub(p1, off_palmar), neg_n, kCarbon);
        }

        if (have_frame && joint_valid(hand.joints[1]) && joint_valid(hand.joints[12])) {
            const Vec3 w = pos_of(1);
            const Vec3 md = pos_of(12);
            const Vec3 palm_center = v_lerp(w, md, 0.52f);

            // Dorsal amber LED bar near knuckles + cyan LED bar near wrist.
            const Vec3 amber_pos = v_add(v_lerp(w, md, 0.72f), v_mul(dorsal, 0.0135f));
            append_box_bar(amber_pos, lat, dorsal, fwd, 0.016f, 0.0020f, 0.0028f, kLedAmber);

            const Vec3 cyan_pos = v_add(v_lerp(w, md, 0.28f), v_mul(dorsal, 0.0135f));
            append_box_bar(cyan_pos, lat, dorsal, fwd, 0.012f, 0.0020f, 0.0025f, kLedCyan);

            // Mechanical carbon wrist housing + 2 parallel 6 cm titanium/gold wrist piston struts.
            const Vec3 cuff_a = v_sub(w, v_mul(fwd, 0.006f));
            const Vec3 cuff_b = v_sub(w, v_mul(fwd, 0.026f));
            append_capsule_styled(cuff_a, 0.026f, kCarbon, cuff_b, 0.027f, kCarbon, 6, true);

            for (float side_sign : {-1.0f, +1.0f}) {
                const Vec3 lat_off = v_mul(lat, side_sign * 0.015f);
                const Vec3 p_start = v_add(v_sub(w, v_mul(fwd, 0.008f)), lat_off);
                const Vec3 p_mid   = v_add(v_sub(w, v_mul(fwd, 0.032f)), lat_off);
                const Vec3 p_end   = v_add(v_sub(w, v_mul(fwd, 0.062f)), lat_off);
                append_capsule_styled(p_start, 0.0072f, kGold, p_mid, 0.0068f, kGold, 8, true);
                append_capsule_styled(p_mid, 0.0052f, kTitanium, p_end, 0.0052f, kTitanium, 8, true);
            }
            (void)palm_center;
        }
    }

    bool ensure_depth_buffer(ID3D11Device* device, uint32_t w, uint32_t h) {
        if (dsv_ != nullptr && depth_w_ == w && depth_h_ == h) return true;
        if (dsv_) { dsv_->Release(); dsv_ = nullptr; }
        if (depth_tex_) { depth_tex_->Release(); depth_tex_ = nullptr; }
        depth_w_ = depth_h_ = 0;

        D3D11_TEXTURE2D_DESC desc = {};
        desc.Width = w;
        desc.Height = h;
        desc.MipLevels = 1;
        desc.ArraySize = 1;
        desc.Format = DXGI_FORMAT_D24_UNORM_S8_UINT;
        desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = D3D11_BIND_DEPTH_STENCIL;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &depth_tex_))) return false;
        if (FAILED(device->CreateDepthStencilView(depth_tex_, nullptr, &dsv_))) {
            depth_tex_->Release();
            depth_tex_ = nullptr;
            return false;
        }
        depth_w_ = w;
        depth_h_ = h;
        return true;
    }

    ID3D11VertexShader* vs_ = nullptr;
    ID3D11PixelShader* ps_color_ = nullptr;
    ID3D11InputLayout* input_layout_ = nullptr;
    ID3D11Buffer* cb_ = nullptr;
    ID3D11Buffer* vb_ = nullptr;
    ID3D11RasterizerState* raster_state_ = nullptr;
    ID3D11DepthStencilState* ds_write_ = nullptr;
    ID3D11BlendState* blend_opaque_ = nullptr;
    ID3D11Texture2D* depth_tex_ = nullptr;
    ID3D11DepthStencilView* dsv_ = nullptr;
    ID3D11VertexShader* vs_skinned_ = nullptr;
    ID3D11PixelShader* ps_pbr_ = nullptr;
    ID3D11InputLayout* skinned_il_ = nullptr;
    ID3D11Buffer* skinned_cb_ = nullptr;
    ID3D11Buffer* bone_cb_ = nullptr;
    ID3D11Buffer* mat_cb_ = nullptr;
    ID3D11SamplerState* sampler_ = nullptr;
    bool skinned_ready_ = false;
    bool glb_is_custom_[2] = {false, false};
    GltfHandMesh glb_hands_[2]{};
    uint32_t depth_w_ = 0;
    uint32_t depth_h_ = 0;
    bool ready_ = false;
    std::vector<Vertex> verts_;
};

} // namespace pyrolinkvr::bridge
