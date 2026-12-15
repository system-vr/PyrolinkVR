#pragma once

// Single-header glTF 2.0 (.glb) skinned hand mesh loader for DirectMode's SteamVR void hands.
// Define PYROLINKVR_GLTF_IMPLEMENTATION in exactly one translation unit (direct_mode.cpp).

#ifdef PYROLINKVR_GLTF_IMPLEMENTATION
#define CGLTF_IMPLEMENTATION
#define STB_IMAGE_IMPLEMENTATION
#define STBI_NO_STDIO
#define STBI_ONLY_PNG
#define STBI_ONLY_JPEG
#endif

#ifdef _MSC_VER
#pragma warning(push)
#pragma warning(disable: 4996)
#endif
#include "third_party/cgltf.h"
#include "third_party/stb_image.h"
#ifdef _MSC_VER
#pragma warning(pop)
#endif

#include "hand_tracking_channel.h"
#include "pose_state.h"
#include "vr_log.h"

#include <d3d11.h>
#include <algorithm>
#include <array>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

namespace pyrolinkvr::bridge {

struct SkinnedHandVertex {
    float px, py, pz;
    float nx, ny, nz;
    float tx, ty, tz, tw;
    float u, v;
    uint32_t joints[4];
    float weights[4];
};

struct Mat4x4 {
    float m[4][4]; // Row-major: m[row][col]
};

// Maps a glTF skin node name (OpenXR/WebXR or Valve vr_glove naming) to OpenXR joint index (0..25).
inline int match_oxr_joint_index(const char* raw_name) {
    if (!raw_name || !raw_name[0]) return -1;
    std::string s(raw_name);
    for (char& ch : s) ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));

    if (s.find("palm") != std::string::npos) return 0;
    if (s.find("wrist") != std::string::npos) return 1;

    // Valve vr_glove naming: finger_<name>_<0|1|2|meta>_<l|r>
    if (s.find("finger_thumb") != std::string::npos) {
        if (s.find("_0_") != std::string::npos) return 2;
        if (s.find("_1_") != std::string::npos) return 3;
        if (s.find("_2_") != std::string::npos) return 4;
        if (s.find("end") != std::string::npos) return 5;
    }
    auto match_valve_finger = [&](const char* tag, int base_oxr) -> int {
        if (s.find(tag) == std::string::npos) return -1;
        if (s.find("meta") != std::string::npos) return base_oxr + 0;
        if (s.find("_0_") != std::string::npos) return base_oxr + 1;
        if (s.find("_1_") != std::string::npos) return base_oxr + 2;
        if (s.find("_2_") != std::string::npos) return base_oxr + 3;
        if (s.find("end") != std::string::npos) return base_oxr + 4;
        return -1;
    };
    int v = -1;
    if ((v = match_valve_finger("finger_index", 6)) >= 0) return v;
    if ((v = match_valve_finger("finger_middle", 11)) >= 0) return v;
    if ((v = match_valve_finger("finger_ring", 16)) >= 0) return v;
    if ((v = match_valve_finger("finger_pinky", 21)) >= 0) return v;

    // OpenXR / WebXR naming: <finger>-finger-phalanx-<proximal|intermediate|distal|tip>
    auto match_oxr_finger = [&](const char* tag, int base_oxr) -> int {
        if (s.find(tag) == std::string::npos) return -1;
        if (s.find("metacarpal") != std::string::npos) return base_oxr + 0;
        if (s.find("proximal") != std::string::npos) return base_oxr + 1;
        if (s.find("intermediate") != std::string::npos) return base_oxr + 2;
        if (s.find("distal") != std::string::npos) return base_oxr + 3;
        if (s.find("tip") != std::string::npos) return base_oxr + 4;
        return -1;
    };
    if (s.find("thumb") != std::string::npos) {
        if (s.find("metacarpal") != std::string::npos) return 2;
        if (s.find("proximal") != std::string::npos) return 3;
        if (s.find("distal") != std::string::npos) return 4;
        if (s.find("tip") != std::string::npos) return 5;
    }
    if ((v = match_oxr_finger("index", 6)) >= 0) return v;
    if ((v = match_oxr_finger("middle", 11)) >= 0) return v;
    if ((v = match_oxr_finger("ring", 16)) >= 0) return v;
    if ((v = match_oxr_finger("little", 21)) >= 0) return v;
    if ((v = match_oxr_finger("pinky", 21)) >= 0) return v;
    return -1;
}

struct GltfMaterial {
    ID3D11ShaderResourceView* base_color_srv = nullptr;
    ID3D11ShaderResourceView* normal_srv     = nullptr;
    ID3D11ShaderResourceView* orm_srv        = nullptr; // R=AO, G=Roughness, B=Metallic
    ID3D11ShaderResourceView* emissive_srv   = nullptr;
    float base_color_factor[4] = {1.0f, 1.0f, 1.0f, 1.0f};
    float metallic_factor      = 1.0f;
    float roughness_factor     = 1.0f;
    float emissive_factor[3]   = {0.0f, 0.0f, 0.0f};
    float sss_strength         = 0.0f; // >0 for organic skin materials
};

struct GltfSubMesh {
    uint32_t index_offset   = 0;
    uint32_t index_count    = 0;
    uint32_t material_index = 0;
};

class GltfHandMesh {
public:
    static constexpr uint32_t kMaxSkinJoints = 64;

    bool ready() const { return ready_; }
    uint32_t index_count() const { return index_count_; }
    ID3D11Buffer* vb() const { return vb_; }
    ID3D11Buffer* ib() const { return ib_; }
    const std::vector<GltfSubMesh>& submeshes() const { return submeshes_; }
    const GltfMaterial& material(uint32_t idx) const {
        return materials_[idx < materials_.size() ? idx : 0];
    }
    const std::string& loaded_path() const { return loaded_path_; }

    bool load(ID3D11Device* device, const std::string& path, bool is_right) {
        release();
        if (!device || path.empty()) return false;
        is_right_ = is_right;

        cgltf_options options = {};
        cgltf_data* data = nullptr;
        if (cgltf_parse_file(&options, path.c_str(), &data) != cgltf_result_success) {
            return false;
        }
        if (cgltf_load_buffers(&options, data, path.c_str()) != cgltf_result_success) {
            cgltf_free(data);
            return false;
        }

        // Find the first skinned mesh (or first mesh with triangles).
        const cgltf_mesh* mesh = nullptr;
        const cgltf_skin* skin = (data->skins_count > 0) ? &data->skins[0] : nullptr;
        for (cgltf_size i = 0; i < data->nodes_count; ++i) {
            if (data->nodes[i].mesh != nullptr) {
                mesh = data->nodes[i].mesh;
                if (data->nodes[i].skin != nullptr) skin = data->nodes[i].skin;
                break;
            }
        }
        if (!mesh && data->meshes_count > 0) mesh = &data->meshes[0];
        if (!mesh || mesh->primitives_count == 0 || !skin || skin->joints_count == 0) {
            cgltf_free(data);
            return false;
        }

        // Extract skin joints, parent hierarchy, rest local transforms, and inverse bind matrices.
        joint_count_ = static_cast<uint32_t>((std::min<cgltf_size>)(skin->joints_count, kMaxSkinJoints));
        is_valve_rig_ = false;
        for (uint32_t j = 0; j < joint_count_; ++j) {
            const cgltf_node* node = skin->joints[j];
            joint_nodes_[j] = node;
            joint_to_oxr_[j] = match_oxr_joint_index(node->name);
            if (node->name) {
                std::string lower(node->name);
                for (char& c : lower) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
                if (lower.find("wrist_l") != std::string::npos ||
                    lower.find("wrist_r") != std::string::npos ||
                    lower.find("finger_") != std::string::npos) {
                    is_valve_rig_ = true;
                }
            }
            if (skin->inverse_bind_matrices) {
                float col_m[16]{};
                cgltf_accessor_read_float(skin->inverse_bind_matrices, j, col_m, 16);
                ibm_[j] = from_col_major(col_m);
            } else {
                ibm_[j] = identity_mat();
            }
            // Capture node's local rest translation & rotation for hierarchical FK.
            rest_pos_[j] = node->has_translation
                ? Vec3{node->translation[0], node->translation[1], node->translation[2]}
                : Vec3{0.0f, 0.0f, 0.0f};
            rest_rot_[j] = node->has_rotation
                ? q_norm({node->rotation[3], node->rotation[0], node->rotation[1], node->rotation[2]})
                : Quat{1.0f, 0.0f, 0.0f, 0.0f};
        }

        // Resolve parent index within skin->joints and compute topological traversal order.
        for (uint32_t j = 0; j < joint_count_; ++j) {
            parent_joint_[j] = -1;
            const cgltf_node* p = joint_nodes_[j]->parent;
            while (p != nullptr) {
                for (uint32_t k = 0; k < joint_count_; ++k) {
                    if (joint_nodes_[k] == p) {
                        parent_joint_[j] = static_cast<int>(k);
                        break;
                    }
                }
                if (parent_joint_[j] >= 0) break;
                p = p->parent;
            }
        }
        topo_order_.clear();
        std::array<bool, kMaxSkinJoints> visited{};
        auto visit = [&](auto& self, uint32_t j) -> void {
            if (visited[j]) return;
            if (parent_joint_[j] >= 0) self(self, static_cast<uint32_t>(parent_joint_[j]));
            visited[j] = true;
            topo_order_.push_back(j);
        };
        for (uint32_t j = 0; j < joint_count_; ++j) visit(visit, j);

        // Compute bind-pose palm length (wrist -> middle proximal) for uniform runtime scaling.
        bind_palm_len_ = 0.0f;
        {
            std::array<Vec3, kMaxSkinJoints> bp{};
            std::array<Quat, kMaxSkinJoints> br{};
            Vec3 wrist_bp{}, mid_mcp_bp{};
            bool has_wrist_bp = false, has_mid_mcp_bp = false;
            for (uint32_t j : topo_order_) {
                const int p_idx = parent_joint_[j];
                if (p_idx < 0) {
                    bp[j] = rest_pos_[j];
                    br[j] = rest_rot_[j];
                } else {
                    const Vec3 off = q_rot(br[p_idx], rest_pos_[j]);
                    bp[j] = {bp[p_idx].x + off.x, bp[p_idx].y + off.y, bp[p_idx].z + off.z};
                    br[j] = q_norm(q_mul(br[p_idx], rest_rot_[j]));
                }
                if (joint_to_oxr_[j] == 1)  { wrist_bp = bp[j];   has_wrist_bp = true; }
                if (joint_to_oxr_[j] == 12) { mid_mcp_bp = bp[j]; has_mid_mcp_bp = true; }
            }
            if (has_wrist_bp && has_mid_mcp_bp) {
                const float dx = mid_mcp_bp.x - wrist_bp.x;
                const float dy = mid_mcp_bp.y - wrist_bp.y;
                const float dz = mid_mcp_bp.z - wrist_bp.z;
                bind_palm_len_ = std::sqrt(dx * dx + dy * dy + dz * dz);
            }
        }

        // Merge all triangle primitives into a single VB/IB while preserving per-primitive SubMesh ranges.
        std::vector<SkinnedHandVertex> verts;
        std::vector<uint32_t> indices;
        submeshes_.clear();

        for (cgltf_size pi = 0; pi < mesh->primitives_count; ++pi) {
            const cgltf_primitive& prim = mesh->primitives[pi];
            if (prim.type != cgltf_primitive_type_triangles) continue;

            const cgltf_accessor* acc_pos = nullptr;
            const cgltf_accessor* acc_nrm = nullptr;
            const cgltf_accessor* acc_tan = nullptr;
            const cgltf_accessor* acc_uv  = nullptr;
            const cgltf_accessor* acc_jnt = nullptr;
            const cgltf_accessor* acc_wgt = nullptr;
            for (cgltf_size ai = 0; ai < prim.attributes_count; ++ai) {
                const cgltf_attribute& a = prim.attributes[ai];
                if (a.type == cgltf_attribute_type_position) acc_pos = a.data;
                else if (a.type == cgltf_attribute_type_normal) acc_nrm = a.data;
                else if (a.type == cgltf_attribute_type_tangent) acc_tan = a.data;
                else if (a.type == cgltf_attribute_type_texcoord && a.index == 0) acc_uv = a.data;
                else if (a.type == cgltf_attribute_type_joints && a.index == 0) acc_jnt = a.data;
                else if (a.type == cgltf_attribute_type_weights && a.index == 0) acc_wgt = a.data;
            }
            if (!acc_pos || acc_pos->count == 0) continue;

            const uint32_t base_vertex = static_cast<uint32_t>(verts.size());
            const cgltf_size vcount = acc_pos->count;
            verts.resize(base_vertex + vcount);

            for (cgltf_size vi = 0; vi < vcount; ++vi) {
                SkinnedHandVertex& v = verts[base_vertex + vi];
                float p[3] = {0, 0, 0};
                cgltf_accessor_read_float(acc_pos, vi, p, 3);
                v.px = p[0]; v.py = p[1]; v.pz = p[2];

                float n[3] = {0, 1, 0};
                if (acc_nrm) cgltf_accessor_read_float(acc_nrm, vi, n, 3);
                v.nx = n[0]; v.ny = n[1]; v.nz = n[2];

                float t[4] = {1, 0, 0, 1};
                if (acc_tan) {
                    cgltf_accessor_read_float(acc_tan, vi, t, 4);
                } else {
                    // Fallback orthogonal tangent when glTF lacks TANGENT attribute.
                    const float ax = std::fabs(n[0]) < 0.9f ? 1.0f : 0.0f;
                    const float ay = std::fabs(n[0]) < 0.9f ? 0.0f : 1.0f;
                    t[0] = n[1] * 0.0f - n[2] * ay;
                    t[1] = n[2] * ax - n[0] * 0.0f;
                    t[2] = n[0] * ay - n[1] * ax;
                    const float tl = std::sqrt(t[0] * t[0] + t[1] * t[1] + t[2] * t[2]);
                    if (tl > 1e-5f) { t[0] /= tl; t[1] /= tl; t[2] /= tl; }
                    t[3] = 1.0f;
                }
                v.tx = t[0]; v.ty = t[1]; v.tz = t[2]; v.tw = (t[3] < 0.0f) ? -1.0f : 1.0f;

                float uv[2] = {0, 0};
                if (acc_uv) cgltf_accessor_read_float(acc_uv, vi, uv, 2);
                v.u = uv[0]; v.v = uv[1];

                cgltf_uint jidx[4] = {0, 0, 0, 0};
                if (acc_jnt) cgltf_accessor_read_uint(acc_jnt, vi, jidx, 4);
                for (int k = 0; k < 4; ++k) {
                    v.joints[k] = (jidx[k] < joint_count_) ? static_cast<uint32_t>(jidx[k]) : 0u;
                }

                float w[4] = {1, 0, 0, 0};
                if (acc_wgt) cgltf_accessor_read_float(acc_wgt, vi, w, 4);
                const float wsum = w[0] + w[1] + w[2] + w[3];
                if (wsum > 1e-5f) {
                    for (int k = 0; k < 4; ++k) v.weights[k] = w[k] / wsum;
                } else {
                    v.weights[0] = 1.0f; v.weights[1] = v.weights[2] = v.weights[3] = 0.0f;
                }
            }

            GltfSubMesh sub{};
            sub.index_offset = static_cast<uint32_t>(indices.size());
            if (prim.indices) {
                for (cgltf_size ii = 0; ii < prim.indices->count; ++ii) {
                    indices.push_back(base_vertex + static_cast<uint32_t>(cgltf_accessor_read_index(prim.indices, ii)));
                }
            } else {
                for (cgltf_size ii = 0; ii < vcount; ++ii) {
                    indices.push_back(base_vertex + static_cast<uint32_t>(ii));
                }
            }
            sub.index_count = static_cast<uint32_t>(indices.size()) - sub.index_offset;
            sub.material_index = (prim.material && data->materials)
                ? static_cast<uint32_t>(prim.material - data->materials)
                : 0u;
            if (sub.index_count > 0) {
                submeshes_.push_back(sub);
            }
        }

        if (verts.empty() || indices.empty() || submeshes_.empty()) {
            cgltf_free(data);
            return false;
        }

        // Upload VB & IB.
        D3D11_BUFFER_DESC vbd = {};
        vbd.ByteWidth = static_cast<UINT>(verts.size() * sizeof(SkinnedHandVertex));
        vbd.Usage = D3D11_USAGE_IMMUTABLE;
        vbd.BindFlags = D3D11_BIND_VERTEX_BUFFER;
        D3D11_SUBRESOURCE_DATA vinit = {verts.data(), 0, 0};
        if (FAILED(device->CreateBuffer(&vbd, &vinit, &vb_))) {
            cgltf_free(data);
            release();
            return false;
        }

        D3D11_BUFFER_DESC ibd = {};
        ibd.ByteWidth = static_cast<UINT>(indices.size() * sizeof(uint32_t));
        ibd.Usage = D3D11_USAGE_IMMUTABLE;
        ibd.BindFlags = D3D11_BIND_INDEX_BUFFER;
        D3D11_SUBRESOURCE_DATA iinit = {indices.data(), 0, 0};
        if (FAILED(device->CreateBuffer(&ibd, &iinit, &ib_))) {
            cgltf_free(data);
            release();
            return false;
        }
        index_count_ = static_cast<uint32_t>(indices.size());

        // Create shared 1x1 fallback SRVs (white for base_color/ORM/emissive, flat normal for normal).
        // Per glTF 2.0, absent emissiveTexture multiplies emissiveFactor by (1,1,1), while emissiveFactor defaults to (0,0,0).
        const uint8_t white_rgba[4] = {255, 255, 255, 255};
        const uint8_t norm_rgba[4]  = {128, 128, 255, 255};
        ID3D11ShaderResourceView* default_white = create_solid_srv(device, white_rgba);
        ID3D11ShaderResourceView* default_norm  = create_solid_srv(device, norm_rgba);
        if (!default_white || !default_norm) {
            if (default_white) default_white->Release();
            if (default_norm)  default_norm->Release();
            cgltf_free(data);
            release();
            return false;
        }
        owned_srvs_.push_back(default_white);
        owned_srvs_.push_back(default_norm);

        // Decode each embedded glTF image at most once.
        std::vector<ID3D11ShaderResourceView*> image_srvs(data->images_count, nullptr);
        for (cgltf_size ii = 0; ii < data->images_count; ++ii) {
            ID3D11ShaderResourceView* srv = decode_image_srv(device, &data->images[ii]);
            if (srv) {
                image_srvs[ii] = srv;
                owned_srvs_.push_back(srv);
            }
        }
        auto resolve_tex = [&](const cgltf_texture_view& tv, ID3D11ShaderResourceView* fallback) -> ID3D11ShaderResourceView* {
            if (tv.texture && tv.texture->image && data->images) {
                const cgltf_size idx = static_cast<cgltf_size>(tv.texture->image - data->images);
                if (idx < image_srvs.size() && image_srvs[idx] != nullptr) {
                    return image_srvs[idx];
                }
            }
            return fallback;
        };

        // Build all glTF materials (or one default material if the file defines none).
        materials_.clear();
        if (data->materials_count == 0) {
            GltfMaterial def{};
            def.base_color_srv = default_white;
            def.normal_srv     = default_norm;
            def.orm_srv        = default_white;
            def.emissive_srv   = default_white;
            def.metallic_factor  = 0.2f;
            def.roughness_factor = 0.6f;
            materials_.push_back(def);
        } else {
            materials_.resize(data->materials_count);
            for (cgltf_size mi = 0; mi < data->materials_count; ++mi) {
                const cgltf_material& m = data->materials[mi];
                GltfMaterial& dst = materials_[mi];
                dst.base_color_srv = default_white;
                dst.normal_srv     = resolve_tex(m.normal_texture, default_norm);
                dst.orm_srv        = default_white;
                dst.emissive_srv   = resolve_tex(m.emissive_texture, default_white);

                if (m.has_pbr_metallic_roughness) {
                    const auto& pbr = m.pbr_metallic_roughness;
                    for (int k = 0; k < 4; ++k) dst.base_color_factor[k] = pbr.base_color_factor[k];
                    dst.metallic_factor  = pbr.metallic_factor;
                    dst.roughness_factor = pbr.roughness_factor;
                    dst.base_color_srv   = resolve_tex(pbr.base_color_texture, default_white);
                    dst.orm_srv          = resolve_tex(pbr.metallic_roughness_texture, default_white);
                }
                for (int k = 0; k < 3; ++k) dst.emissive_factor[k] = m.emissive_factor[k];

                dst.sss_strength = 0.0f;
                if (m.name && m.name[0]) {
                    std::string lower(m.name);
                    for (char& ch : lower) ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
                    if (lower.find("skin") != std::string::npos) {
                        dst.sss_strength = 0.85f;
                    }
                }
            }
        }

        cgltf_free(data);

        loaded_path_ = path;
        ready_ = true;
        log("void hand glTF loaded (" + std::string(is_right ? "right" : "left") + "): " + path +
            " (verts=" + std::to_string(verts.size()) + " tris=" + std::to_string(index_count_ / 3) +
            " submeshes=" + std::to_string(submeshes_.size()) +
            " mats=" + std::to_string(materials_.size()) +
            " joints=" + std::to_string(joint_count_) + (is_valve_rig_ ? " valve_rig" : " oxr_rig") + ")");
        return true;
    }

    // Evaluates 64-joint GPU skinning palette (World * InverseBindMatrix) from live OpenXR joints.
    void build_bone_palette(const PoseState::VoidHandSnapshot& hand, Mat4x4 out_bones[kMaxSkinJoints]) const {
        for (uint32_t i = 0; i < kMaxSkinJoints; ++i) out_bones[i] = identity_mat();
        if (!ready_ || joint_count_ == 0) return;

        Quat xr_q[pyrolinkvr::kHandJointCount]{};
        Vec3 xr_p[pyrolinkvr::kHandJointCount]{};
        bool xr_ok[pyrolinkvr::kHandJointCount]{};
        for (uint32_t j = 0; j < pyrolinkvr::kHandJointCount; ++j) {
            const auto& pj = hand.joints[j];
            xr_p[j] = {pj.px, pj.py, pj.pz};
            xr_q[j] = unpack_joint_q(pj);
            xr_ok[j] = (pj.flags & pyrolinkvr::kJointPositionValid) != 0 &&
                       (pj.flags & pyrolinkvr::kJointOrientationValid) != 0 &&
                       std::isfinite(pj.px) && std::isfinite(pj.py) && std::isfinite(pj.pz);
        }
        if (!xr_ok[1]) return;

        Mat4x4 world[kMaxSkinJoints]{};
        for (uint32_t i = 0; i < joint_count_; ++i) world[i] = identity_mat();

        if (is_valve_rig_) {
            // Hierarchical Valve vr_glove FK using verified OpenVR wrist & finger bases +
            // preserved rigid palm metacarpals + wrist-relative proximal finger compensation.
            const Quat q_wrist_basis = openvr_wrist_basis(is_right_);
            const Quat q_wrist_basis_inv = q_conj(q_wrist_basis);
            const Quat q_finger_basis = openvr_finger_basis(is_right_);

            for (uint32_t j : topo_order_) {
                const int oxr = joint_to_oxr_[j];
                const int p_idx = parent_joint_[j];
                if (oxr == 1 || p_idx < 0) {
                    const Quat wq = q_norm(q_mul(xr_q[1], q_wrist_basis));
                    world[j] = from_tr(xr_p[1], wq);
                    continue;
                }

                Vec3 lp = rest_pos_[j];
                Quat lq = rest_rot_[j];
                const int p_oxr = joint_to_oxr_[p_idx];

                if (oxr == 2 && xr_ok[2]) {
                    // Thumb metacarpal: OpenVR wrist -> OpenVR finger space.
                    const Quat q_rel = q_mul(q_conj(xr_q[1]), xr_q[2]);
                    lq = q_norm(q_mul(q_mul(q_wrist_basis_inv, q_rel), q_finger_basis));
                } else if (oxr == 6 || oxr == 11 || oxr == 16 || oxr == 21) {
                    // Keep 4 rigid palm metacarpals at rest fan-out for full 7.50 cm palm width.
                } else if ((oxr == 7 || oxr == 12 || oxr == 17 || oxr == 22) && xr_ok[oxr]) {
                    // Wrist-relative proximal compensation (headset-agnostic closed-finger fix).
                    const Quat rel_wrist_q = q_mul(q_conj(xr_q[1]), xr_q[oxr]);
                    const Quat target_in_wrist = q_mul(q_mul(q_wrist_basis_inv, rel_wrist_q), q_finger_basis);
                    lq = q_norm(q_mul(q_conj(rest_rot_[p_idx]), target_in_wrist));
                } else if (oxr >= 0 && p_oxr >= 0 && xr_ok[oxr] && xr_ok[p_oxr]) {
                    const Quat q_rel = q_mul(q_conj(xr_q[p_oxr]), xr_q[oxr]);
                    lq = to_openvr_finger_q(q_rel, is_right_);
                }

                world[j] = mul_mat(world[p_idx], from_tr(lp, lq));
            }
        } else {
            // OpenXR / WebXR rig: socket-locked hierarchical FK with uniform hand scaling.
            // Preserves exact mesh proportions and socket continuity (zero knuckle ledge or
            // thumb separation) while driving all articulating joints from live OpenXR rotations.
            float hand_scale = 1.0f;
            if (bind_palm_len_ > 0.02f && xr_ok[1] && xr_ok[12]) {
                const float dx = xr_p[12].x - xr_p[1].x;
                const float dy = xr_p[12].y - xr_p[1].y;
                const float dz = xr_p[12].z - xr_p[1].z;
                const float live_len = std::sqrt(dx * dx + dy * dy + dz * dz);
                if (live_len > 0.02f) {
                    hand_scale = std::clamp(live_len / bind_palm_len_, 0.78f, 1.30f);
                }
            }

            std::array<Vec3, kMaxSkinJoints> w_pos{};
            std::array<Quat, kMaxSkinJoints> w_rot{};
            for (uint32_t j : topo_order_) {
                const int oxr = joint_to_oxr_[j];
                const int p_idx = parent_joint_[j];
                if (oxr == 1 || p_idx < 0) {
                    w_pos[j] = xr_p[1];
                    w_rot[j] = xr_q[1];
                } else {
                    const Vec3 scaled_local = {
                        rest_pos_[j].x * hand_scale,
                        rest_pos_[j].y * hand_scale,
                        rest_pos_[j].z * hand_scale,
                    };
                    const Vec3 off = q_rot(w_rot[p_idx], scaled_local);
                    w_pos[j] = {w_pos[p_idx].x + off.x, w_pos[p_idx].y + off.y, w_pos[p_idx].z + off.z};

                    const bool is_rigid_palm = (oxr == 0 || oxr == 2 || oxr == 6 || oxr == 11 || oxr == 16 || oxr == 21);
                    if (!is_rigid_palm && oxr >= 0 && xr_ok[oxr]) {
                        w_rot[j] = xr_q[oxr];
                    } else {
                        w_rot[j] = q_norm(q_mul(w_rot[p_idx], rest_rot_[j]));
                    }
                }
                world[j] = from_trs(w_pos[j], w_rot[j], hand_scale);
            }
        }

        for (uint32_t j = 0; j < joint_count_; ++j) {
            out_bones[j] = mul_mat(world[j], ibm_[j]);
        }
    }

    void release() {
        ready_ = false;
        index_count_ = 0;
        joint_count_ = 0;
        bind_palm_len_ = 0.0f;
        loaded_path_.clear();
        submeshes_.clear();
        materials_.clear();
        for (auto* srv : owned_srvs_) {
            if (srv) srv->Release();
        }
        owned_srvs_.clear();
        if (ib_) { ib_->Release(); ib_ = nullptr; }
        if (vb_) { vb_->Release(); vb_ = nullptr; }
    }

private:
    struct Quat { float w, x, y, z; };
    struct Vec3 { float x, y, z; };

    static Quat q_mul(Quat a, Quat b) {
        return {
            a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z,
            a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
            a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
        };
    }
    static Quat q_conj(Quat q) { return {q.w, -q.x, -q.y, -q.z}; }
    static Quat q_norm(Quat q) {
        const float n = std::sqrt(q.w * q.w + q.x * q.x + q.y * q.y + q.z * q.z);
        return n > 1e-6f ? Quat{q.w / n, q.x / n, q.y / n, q.z / n} : Quat{1.0f, 0.0f, 0.0f, 0.0f};
    }
    static Vec3 q_rot(Quat q, Vec3 v) {
        const Quat p{0.0f, v.x, v.y, v.z};
        const Quat r = q_mul(q_mul(q, p), q_conj(q));
        return {r.x, r.y, r.z};
    }
    static Quat unpack_joint_q(const pyrolinkvr::PackedHandJoint& pj) {
        return q_norm({
            static_cast<float>(pj.qw) / 32767.0f,
            static_cast<float>(pj.qx) / 32767.0f,
            static_cast<float>(pj.qy) / 32767.0f,
            static_cast<float>(pj.qz) / 32767.0f,
        });
    }
    static Quat openvr_wrist_basis(bool is_right) {
        constexpr float s = 0.7071067811865475f;
        return is_right ? Quat{0.0f, -s, +s, 0.0f} : Quat{0.0f, +s, +s, 0.0f};
    }
    static Quat openvr_finger_basis(bool is_right) {
        constexpr float s = 0.7071067811865475f;
        return is_right ? Quat{s, 0.0f, -s, 0.0f} : Quat{0.0f, s, 0.0f, -s};
    }
    static Quat to_openvr_finger_q(Quat q_rel, bool is_right) {
        return is_right ? q_norm({q_rel.w, q_rel.z, q_rel.y, -q_rel.x})
                        : q_norm({q_rel.w, -q_rel.z, -q_rel.y, -q_rel.x});
    }

    static Mat4x4 identity_mat() {
        Mat4x4 r{};
        r.m[0][0] = r.m[1][1] = r.m[2][2] = r.m[3][3] = 1.0f;
        return r;
    }
    static Mat4x4 from_col_major(const float col[16]) {
        Mat4x4 r{};
        for (int row = 0; row < 4; ++row)
            for (int c = 0; c < 4; ++c)
                r.m[row][c] = col[c * 4 + row];
        return r;
    }
    static Mat4x4 from_tr(Vec3 t, Quat q) {
        const float xx = q.x * q.x, yy = q.y * q.y, zz = q.z * q.z;
        const float xy = q.x * q.y, xz = q.x * q.z, yz = q.y * q.z;
        const float wx = q.w * q.x, wy = q.w * q.y, wz = q.w * q.z;
        Mat4x4 r{};
        r.m[0][0] = 1.0f - 2.0f * (yy + zz); r.m[0][1] = 2.0f * (xy - wz);        r.m[0][2] = 2.0f * (xz + wy);        r.m[0][3] = t.x;
        r.m[1][0] = 2.0f * (xy + wz);        r.m[1][1] = 1.0f - 2.0f * (xx + zz); r.m[1][2] = 2.0f * (yz - wx);        r.m[1][3] = t.y;
        r.m[2][0] = 2.0f * (xz - wy);        r.m[2][1] = 2.0f * (yz + wx);        r.m[2][2] = 1.0f - 2.0f * (xx + yy); r.m[2][3] = t.z;
        r.m[3][0] = 0.0f;                    r.m[3][1] = 0.0f;                    r.m[3][2] = 0.0f;                    r.m[3][3] = 1.0f;
        return r;
    }
    static Mat4x4 from_trs(Vec3 t, Quat q, float s) {
        Mat4x4 r = from_tr(t, q);
        for (int row = 0; row < 3; ++row)
            for (int col = 0; col < 3; ++col)
                r.m[row][col] *= s;
        return r;
    }
    static Mat4x4 mul_mat(const Mat4x4& a, const Mat4x4& b) {
        Mat4x4 r{};
        for (int row = 0; row < 4; ++row)
            for (int col = 0; col < 4; ++col)
                r.m[row][col] = a.m[row][0] * b.m[0][col] + a.m[row][1] * b.m[1][col] +
                                a.m[row][2] * b.m[2][col] + a.m[row][3] * b.m[3][col];
        return r;
    }

    static ID3D11ShaderResourceView* create_solid_srv(ID3D11Device* device, const uint8_t rgba[4]) {
        D3D11_TEXTURE2D_DESC td = {};
        td.Width = 1;
        td.Height = 1;
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_IMMUTABLE;
        td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA init = {rgba, 4, 0};
        ID3D11Texture2D* tex = nullptr;
        ID3D11ShaderResourceView* srv = nullptr;
        if (SUCCEEDED(device->CreateTexture2D(&td, &init, &tex))) {
            device->CreateShaderResourceView(tex, nullptr, &srv);
            tex->Release();
        }
        return srv;
    }

    static ID3D11ShaderResourceView* decode_image_srv(ID3D11Device* device, const cgltf_image* img) {
        if (!img || !img->buffer_view || !img->buffer_view->buffer || !img->buffer_view->buffer->data) {
            return nullptr;
        }
        const auto* bytes = static_cast<const uint8_t*>(img->buffer_view->buffer->data) + img->buffer_view->offset;
        const int len = static_cast<int>(img->buffer_view->size);
        int w = 0, h = 0, comp = 0;
        stbi_uc* decoded = stbi_load_from_memory(bytes, len, &w, &h, &comp, 4);
        if (!decoded || w <= 0 || h <= 0) {
            if (decoded) stbi_image_free(decoded);
            return nullptr;
        }

        D3D11_TEXTURE2D_DESC td = {};
        td.Width = static_cast<UINT>(w);
        td.Height = static_cast<UINT>(h);
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_IMMUTABLE;
        td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA init = {decoded, static_cast<UINT>(w * 4), 0};

        ID3D11Texture2D* tex = nullptr;
        ID3D11ShaderResourceView* srv = nullptr;
        if (SUCCEEDED(device->CreateTexture2D(&td, &init, &tex))) {
            device->CreateShaderResourceView(tex, nullptr, &srv);
            tex->Release();
        }
        stbi_image_free(decoded);
        return srv;
    }

    bool ready_ = false;
    bool is_right_ = false;
    bool is_valve_rig_ = false;
    float bind_palm_len_ = 0.0f;
    std::string loaded_path_;
    uint32_t index_count_ = 0;
    uint32_t joint_count_ = 0;
    ID3D11Buffer* vb_ = nullptr;
    ID3D11Buffer* ib_ = nullptr;
    std::vector<GltfSubMesh> submeshes_;
    std::vector<GltfMaterial> materials_;
    std::vector<ID3D11ShaderResourceView*> owned_srvs_;

    std::array<const cgltf_node*, kMaxSkinJoints> joint_nodes_{};
    std::array<int, kMaxSkinJoints> joint_to_oxr_{};
    std::array<int, kMaxSkinJoints> parent_joint_{};
    std::array<Mat4x4, kMaxSkinJoints> ibm_{};
    std::array<Vec3, kMaxSkinJoints> rest_pos_{};
    std::array<Quat, kMaxSkinJoints> rest_rot_{};
    std::vector<uint32_t> topo_order_;
};

} // namespace pyrolinkvr::bridge
