#define PYROLINKVR_GLTF_IMPLEMENTATION
#include "direct_mode.h"
#include "vr_log.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <sstream>

namespace pyrolinkvr::bridge {

using namespace vr;

DirectMode::DirectMode(ID3D11Device* device, ID3D11DeviceContext* context, const Config& config,
                       PoseState* pose, FramePublisher* publisher, Blitter* blitter,
                       ID3D11Texture2D** targets, ID3D11RenderTargetView** views,
                       ID3D11Texture2D** staging)
    : device_(device), context_(context), config_(config), pose_(pose),
      publisher_(publisher), blitter_(blitter), targets_(targets), views_(views),
      staging_(staging) {
    if (device_ != nullptr) {
        void_hand_renderer_.init(device_);
    }
}

void DirectMode::ensure_targets(uint32_t eye_width, uint32_t eye_height) {
    if (eye_width < 64 || eye_height < 64) return;
    std::lock_guard<std::mutex> lock(mutex_);
    if (eye_width_ != 0) {
        if (eye_width != rendered_eye_width_ || eye_height != rendered_eye_height_) {
            std::ostringstream text;
            text << "swap texture set changed size to " << eye_width << "x" << eye_height
                 << " after the targets were created from " << rendered_eye_width_ << "x"
                 << rendered_eye_height_
                 << "; keeping the originals so the stream is not broken";
            log(text.str());
        }
        return;
    }

    const float publish_scale =
        (config_.publish_scale >= 0.25f && config_.publish_scale <= 1.0f)
            ? config_.publish_scale : 1.0f;
    uint32_t pub_eye_width = (uint32_t)(eye_width * publish_scale) & ~3u;
    uint32_t pub_eye_height = (uint32_t)(eye_height * publish_scale) & ~1u;

    const uint32_t cap_h = max_eye_height_.load(std::memory_order_relaxed);
    if (cap_h >= 256u && pub_eye_height > cap_h) {
        const double scale = static_cast<double>(cap_h) / static_cast<double>(pub_eye_height);
        pub_eye_height = cap_h & ~15u;
        pub_eye_width = static_cast<uint32_t>(std::lround(pub_eye_width * scale)) & ~15u;
        if (pub_eye_width < 256u) pub_eye_width = 256u;
        if (pub_eye_height < 256u) pub_eye_height = 256u;
        std::ostringstream clamp_msg;
        clamp_msg << "direct_mode: clamping vrcompositor eye " << eye_width << "x" << eye_height
                  << " -> publish " << pub_eye_width << "x" << pub_eye_height
                  << " (canvas " << (pub_eye_width * 2u) << "x" << pub_eye_height
                  << ", cap=" << cap_h << ")";
        log(clamp_msg.str());
    }

    if (pub_eye_width < 64) pub_eye_width = 64;
    if (pub_eye_height < 64) pub_eye_height = 64;

    constexpr uint32_t kMaxPublishedEyeWidth = 6656; // 13312 stereo, well below 16384 D3D11 limit; matches kMaxBaseEyeWidth=5440 @ 150%
    if (pub_eye_width > kMaxPublishedEyeWidth) {
        const double scale = static_cast<double>(kMaxPublishedEyeWidth) / static_cast<double>(pub_eye_width);
        pub_eye_width = kMaxPublishedEyeWidth;
        pub_eye_height = (static_cast<uint32_t>(std::lround(pub_eye_height * scale)) + 1u) & ~1u;
        if (pub_eye_height < 64) pub_eye_height = 64;
    }

    D3D11_TEXTURE2D_DESC desc = {};
    desc.Width = pub_eye_width * 2;
    desc.Height = pub_eye_height;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_DEFAULT;
    desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    // Probe shared ID3D11Fence first: when available, prefer fence-only shared NT handles
    // (SHARED | SHARED_NTHANDLE without KEYEDMUTEX) to avoid per-frame WDDM keyed-mutex
    // stalls between vrserver.exe and external D3D11/NVENC encoders, falling back cleanly
    // to SHARED_NTHANDLE | SHARED_KEYEDMUTEX if a driver rejects fence-only NT handles.
    bool have_fence = false;
    if (SUCCEEDED(device_->QueryInterface(__uuidof(ID3D11Device5), reinterpret_cast<void**>(&d3d_device5_))) &&
        SUCCEEDED(context_->QueryInterface(__uuidof(ID3D11DeviceContext4), reinterpret_cast<void**>(&d3d_context4_))) &&
        SUCCEEDED(d3d_device5_->CreateFence(0, D3D11_FENCE_FLAG_SHARED, __uuidof(ID3D11Fence),
                                            reinterpret_cast<void**>(&d3d_fence_))) &&
        SUCCEEDED(d3d_fence_->CreateSharedHandle(nullptr, GENERIC_ALL, pyrolinkvr::kFrameFenceHandleName, &fence_handle_))) {
        have_fence = true;
    }
    fence_sync_ = have_fence;

    auto try_create_shared_targets = [&](UINT misc_flags) -> bool {
        desc.MiscFlags = misc_flags;
        for (int i = 0; i < kTargets; ++i) {
            HRESULT hr = device_->CreateTexture2D(&desc, nullptr, &targets_[i]);
            if (FAILED(hr)) {
                std::ostringstream err;
                err << "zero-copy CreateTexture2D(flags=0x" << std::hex << misc_flags << ") failed hr=0x" << hr;
                log(err.str());
                for (int j = 0; j <= i; ++j) {
                    if (target_mutexes_[j] != nullptr) { target_mutexes_[j]->Release(); target_mutexes_[j] = nullptr; }
                    if (target_handles_[j] != nullptr) { CloseHandle(target_handles_[j]); target_handles_[j] = nullptr; }
                    if (targets_[j] != nullptr) { targets_[j]->Release(); targets_[j] = nullptr; }
                }
                return false;
            }
            IDXGIResource1* res1 = nullptr;
            hr = targets_[i]->QueryInterface(__uuidof(IDXGIResource1), reinterpret_cast<void**>(&res1));
            if (FAILED(hr) ||
                FAILED(hr = res1->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE,
                                                     pyrolinkvr::kFrameTargetHandleNames[i], &target_handles_[i]))) {
                std::ostringstream err;
                err << "zero-copy CreateSharedHandle(flags=0x" << std::hex << misc_flags << ") failed hr=0x" << hr;
                log(err.str());
                if (res1 != nullptr) res1->Release();
                for (int j = 0; j <= i; ++j) {
                    if (target_mutexes_[j] != nullptr) { target_mutexes_[j]->Release(); target_mutexes_[j] = nullptr; }
                    if (target_handles_[j] != nullptr) { CloseHandle(target_handles_[j]); target_handles_[j] = nullptr; }
                    if (targets_[j] != nullptr) { targets_[j]->Release(); targets_[j] = nullptr; }
                }
                return false;
            }
            res1->Release();
            if ((misc_flags & D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX) != 0) {
                targets_[i]->QueryInterface(__uuidof(IDXGIKeyedMutex), reinterpret_cast<void**>(&target_mutexes_[i]));
            }
        }
        return true;
    };

    bool zero_copy_ok = false;
    if (fence_sync_) {
        zero_copy_ok = try_create_shared_targets(D3D11_RESOURCE_MISC_SHARED | D3D11_RESOURCE_MISC_SHARED_NTHANDLE);
    }
    if (!zero_copy_ok) {
        zero_copy_ok = try_create_shared_targets(D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX);
    }

    if (zero_copy_ok && !fence_sync_) {
        for (int i = 0; i < kTargets; ++i) {
            D3D11_QUERY_DESC qdesc = {};
            qdesc.Query = D3D11_QUERY_EVENT;
            if (FAILED(device_->CreateQuery(&qdesc, &target_queries_[i]))) {
                zero_copy_ok = false;
                break;
            }
        }
    }

    if (!zero_copy_ok) {
        release_zero_copy();
        for (int i = 0; i < kTargets; ++i) {
            if (targets_[i] != nullptr) { targets_[i]->Release(); targets_[i] = nullptr; }
        }
        desc.MiscFlags = 0;
        for (int i = 0; i < kTargets; ++i) {
            if (FAILED(device_->CreateTexture2D(&desc, nullptr, &targets_[i]))) {
                log("CreateTexture2D(target) failed");
                return;
            }
        }
    }
    zero_copy_ = zero_copy_ok;

    for (int i = 0; i < kTargets; ++i) {
        if (FAILED(device_->CreateRenderTargetView(targets_[i], nullptr, &views_[i]))) {
            log("CreateRenderTargetView failed");
            return;
        }
        if (!zero_copy_) {
            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            desc.MiscFlags = 0;
            if (FAILED(device_->CreateTexture2D(&desc, nullptr, &staging_[i]))) {
                log("CreateTexture2D(staging) failed");
                return;
            }
        }
    }

    if (!publisher_->open(pub_eye_width * 2, pub_eye_height)) return;

    eye_width_ = pub_eye_width;
    eye_height_ = pub_eye_height;
    rendered_eye_width_ = eye_width;
    rendered_eye_height_ = eye_height;
    std::ostringstream text;
    text << "targets " << pub_eye_width * 2 << "x" << pub_eye_height << " (each eye "
         << pub_eye_width << "x" << pub_eye_height << ")"
         << (zero_copy_ ? (fence_sync_ ? (target_mutexes_[0] ? " [zero-copy NT handles + D3D11Fence + KeyedMutex]" : " [zero-copy NT handles + D3D11Fence (lock-free)]") : " [zero-copy NT handles + query]") : " [CPU staging]");
    if (pub_eye_width != eye_width || pub_eye_height != eye_height) {
        text << " from rendered " << eye_width * 2 << "x" << eye_height
             << " (publish_scale " << publish_scale << "; the blit downscales)";
    }
    log(text.str());
}

void DirectMode::CreateSwapTextureSet(uint32_t pid, const SwapTextureSetDesc_t* desc,
                                      SwapTextureSet_t* out) {
    D3D11_TEXTURE2D_DESC texture_desc = {};
    const DXGI_FORMAT format = static_cast<DXGI_FORMAT>(desc->nFormat);
    texture_desc.Width = desc->nWidth;
    texture_desc.Height = desc->nHeight;
    texture_desc.MipLevels = 1;
    texture_desc.ArraySize = 1;
    texture_desc.Format = format;
    texture_desc.SampleDesc.Count = desc->nSampleCount == 0 ? 1 : desc->nSampleCount;
    texture_desc.Usage = D3D11_USAGE_DEFAULT;
    texture_desc.BindFlags = (format == DXGI_FORMAT_R32G8X24_TYPELESS || format == DXGI_FORMAT_R32_TYPELESS)
                                 ? D3D11_BIND_DEPTH_STENCIL
                                 : D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
    texture_desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED;

    const bool colour_set =
        format != DXGI_FORMAT_R32G8X24_TYPELESS && format != DXGI_FORMAT_R32_TYPELESS;
    if (colour_set) {
        ensure_targets(desc->nWidth, desc->nHeight);
        if (compositor_pid_ == 0 && pid != 0) {
            compositor_pid_ = pid;
        }
    }

    std::lock_guard<std::mutex> lock(mutex_);
    if (colour_set) {
        if (last_scene_pid_ != 0 && pid != last_scene_pid_ && pose_ != nullptr) {
            pose_->scene_changed.store(true, std::memory_order_relaxed);
        }
        last_scene_pid_ = pid;
    }
    auto* set = new TextureSet();
    set->pid = pid;
    for (int i = 0; i < 3; ++i) {
        if (FAILED(device_->CreateTexture2D(&texture_desc, nullptr, &set->textures[i]))) {
            log("CreateTexture2D failed");
            for (int j = 0; j < i; ++j) {
                sets_.erase(set->handles[j]);
                if (set->textures[j]) set->textures[j]->Release();
            }
            delete set;
            return;
        }
        IDXGIResource* resource = nullptr;
        if (FAILED(set->textures[i]->QueryInterface(__uuidof(IDXGIResource), reinterpret_cast<void**>(&resource))) ||
            FAILED(resource->GetSharedHandle(&set->handles[i]))) {
            log("GetSharedHandle failed");
            if (resource != nullptr) resource->Release();
            for (int j = 0; j < i; ++j) sets_.erase(set->handles[j]);
            for (int j = 0; j <= i; ++j) if (set->textures[j]) set->textures[j]->Release();
            delete set;
            return;
        }
        resource->Release();
        sets_[set->handles[i]] = {set, i};
        out->rSharedTextureHandles[i] = reinterpret_cast<SharedTextureHandle_t>(set->handles[i]);
    }
    std::ostringstream text;
    text << "swap texture set pid=" << pid << " " << desc->nWidth << "x" << desc->nHeight
         << " format=" << desc->nFormat;
    log(text.str());
}

void DirectMode::DestroySwapTextureSet(SharedTextureHandle_t handle) {
    std::lock_guard<std::mutex> lock(mutex_);
    auto found = sets_.find(reinterpret_cast<HANDLE>(handle));
    if (found == sets_.end()) return;
    TextureSet* set = found->second.first;
    for (HANDLE h : set->handles) {
        sets_.erase(h);
        auto oh = opened_handles_.find(h);
        if (oh != opened_handles_.end()) {
            if (blitter_) blitter_->evict_texture(oh->second.texture);
            if (oh->second.texture) oh->second.texture->Release();
            opened_handles_.erase(oh);
        }
    }
    for (ID3D11Texture2D* texture : set->textures) {
        if (texture) {
            if (blitter_) blitter_->evict_texture(texture);
            texture->Release();
        }
    }
    delete set;
}

void DirectMode::DestroyAllSwapTextureSets(uint32_t pid) {
    std::lock_guard<std::mutex> lock(mutex_);
    if (pid != 0 && pid == latched_game_pid_) {
        latched_game_pid_ = 0;
        latched_game_eye_w_ = 0;
        latched_game_eye_h_ = 0;
    }
    if (pid != 0 && pid == compositor_pid_) {
        compositor_pid_ = 0;
    }
    has_prev_pub_ = false;
    prev_pub_layers_ = 0;
    std::vector<TextureSet*> to_destroy;
    for (auto it = sets_.begin(); it != sets_.end();) {
        TextureSet* set = it->second.first;
        if (set->pid != pid) { ++it; continue; }
        if (std::find(to_destroy.begin(), to_destroy.end(), set) == to_destroy.end()) {
            to_destroy.push_back(set);
        }
        it = sets_.erase(it);
    }
    for (TextureSet* set : to_destroy) {
        for (HANDLE h : set->handles) {
            auto oh = opened_handles_.find(h);
            if (oh != opened_handles_.end()) {
                if (blitter_) blitter_->evict_texture(oh->second.texture);
                if (oh->second.texture) oh->second.texture->Release();
                opened_handles_.erase(oh);
            }
        }
        for (ID3D11Texture2D* texture : set->textures) {
            if (texture) {
                if (blitter_) blitter_->evict_texture(texture);
                texture->Release();
            }
        }
        delete set;
    }
}

void DirectMode::GetNextSwapTextureSetIndex(SharedTextureHandle_t[2], uint32_t (*indices)[2]) {
    (*indices)[0] = ((*indices)[0] + 1) % 3;
    (*indices)[1] = ((*indices)[1] + 1) % 3;
}

void DirectMode::SubmitLayer(const SubmitLayerPerEye_t (&per_eye)[2]) {
    std::lock_guard<std::mutex> lock(mutex_);
    if (layers_ < 16) {
        submitted_layers_[layers_][0] = per_eye[0];
        submitted_layers_[layers_][1] = per_eye[1];
    }
    if (layers_ == 0) {
        const HmdQuaternion_t rendered = matrix_rotation(per_eye[0].mHmdPose);
        const double rendered_pos[3] = {
            per_eye[0].mHmdPose.m[0][3],
            per_eye[0].mHmdPose.m[1][3],
            per_eye[0].mHmdPose.m[2][3],
        };
        std::lock_guard<std::mutex> pose_lock(pose_->mutex);
        const uint64_t latest_id = pose_->id.load(std::memory_order_relaxed);
        const uint64_t matched = pose_->best_match(rendered, rendered_pos);
        if (matched != 0) {
            pose_matched_++;
            last_matched_pose_id_ = matched;
            frame_pose_id_ = matched;
        } else {
            if (latest_id != 0) pose_missed_++;
            // If best_match missed (e.g. extreme Frame-Gen mid-pose), prefer last_matched_pose_id_
            // over latest_id when latest_id is >20 ms newer so ATW never jumps forward to 0-lag.
            const uint64_t last_recv = last_matched_pose_id_ != 0 ? pose_->recv_us_for(last_matched_pose_id_) : 0;
            const uint64_t latest_recv = pose_->latest_recv_us.load(std::memory_order_relaxed);
            if (last_matched_pose_id_ != 0 && last_recv > 0 && latest_recv > last_recv + 20000ull) {
                frame_pose_id_ = last_matched_pose_id_;
            } else {
                frame_pose_id_ = latest_id;
            }
        }
        submit_time_us_ = now_us();
        frame_pose_recv_us_ = pose_->recv_us_for(frame_pose_id_);
        if (frame_pose_recv_us_ > 0 && submit_time_us_ >= frame_pose_recv_us_) {
            const uint64_t age_us = submit_time_us_ - frame_pose_recv_us_;
            if (age_us <= 500000) {
                last_pose_to_sub_10us_.store(uint32_t(age_us / 10), std::memory_order_relaxed);
            }
        }
        const uint64_t l_vsync_us = pose_->last_vsync_us.load(std::memory_order_relaxed);
        if (l_vsync_us > 0 && submit_time_us_ >= l_vsync_us) {
            const uint64_t v_us = submit_time_us_ - l_vsync_us;
            if (v_us <= 200000) {
                last_vsync_to_sub_10us_.store(uint32_t(v_us / 10), std::memory_order_relaxed);
            }
        }
        const uint64_t l_recv_us = pose_->latest_recv_us.load(std::memory_order_relaxed);
        if (frame_pose_recv_us_ > 0 && l_recv_us >= frame_pose_recv_us_) {
            const uint64_t lag_us = l_recv_us - frame_pose_recv_us_;
            if (lag_us <= 500000) {
                last_pose_lag_10us_.store(uint32_t(lag_us / 10), std::memory_order_relaxed);
            }
        }
        if (latest_id >= frame_pose_id_) {
            last_pose_lag_ids_.store(uint32_t(latest_id - frame_pose_id_), std::memory_order_relaxed);
        }
        if (!logged_pose_match_) {
            logged_pose_match_ = true;
            std::ostringstream text;
            text << "SubmitLayer: matched pose " << matched << ", latest pose " << pose_->id.load()
                 << ", history " << pose_->history.size()
                 << " (0 means no pose had arrived from the headset yet)";
            log(text.str());
        }
    }
    layers_++;
}

void DirectMode::Present(SharedTextureHandle_t sync_texture) {
    std::lock_guard<std::mutex> lock(mutex_);
    const int layers = std::min(layers_, 16);
    layers_ = 0;
    if (layers == 0 || targets_[0] == nullptr || eye_width_ == 0) return;

    constexpr DWORD kAcquireSyncTimeoutMs = 100;
    ID3D11Texture2D* sync = shared_texture(reinterpret_cast<HANDLE>(sync_texture));
    IDXGIKeyedMutex* keyed = nullptr;
    if (sync != nullptr &&
        SUCCEEDED(sync->QueryInterface(__uuidof(IDXGIKeyedMutex), reinterpret_cast<void**>(&keyed)))) {
        const HRESULT hr_src = keyed->AcquireSync(0, kAcquireSyncTimeoutMs);
        if (hr_src != S_OK) {
            keyed->Release();
            ++acquire_sync_timeout_count_;
            const auto now = std::chrono::steady_clock::now();
            if (now - last_acquire_timeout_log_ >= std::chrono::seconds(2)) {
                last_acquire_timeout_log_ = now;
                char buf[160];
                std::snprintf(buf, sizeof(buf),
                              "DirectMode::Present: sync_texture AcquireSync failed hr=0x%08lx (timeouts=%llu)",
                              static_cast<unsigned long>(hr_src),
                              static_cast<unsigned long long>(acquire_sync_timeout_count_));
                log(buf);
            }
            return;
        }
    }

    if (zero_copy_ && target_mutexes_[target_index_] != nullptr) {
        const HRESULT hr_dst = target_mutexes_[target_index_]->AcquireSync(0, kAcquireSyncTimeoutMs);
        if (hr_dst != S_OK) {
            if (keyed != nullptr) { keyed->ReleaseSync(0); keyed->Release(); }
            ++acquire_sync_timeout_count_;
            const auto now = std::chrono::steady_clock::now();
            if (now - last_acquire_timeout_log_ >= std::chrono::seconds(2)) {
                last_acquire_timeout_log_ = now;
                char buf[160];
                std::snprintf(buf, sizeof(buf),
                              "DirectMode::Present: target_mutex AcquireSync failed hr=0x%08lx (timeouts=%llu)",
                              static_cast<unsigned long>(hr_dst),
                              static_cast<unsigned long long>(acquire_sync_timeout_count_));
                log(buf);
            }
            return;
        }
    }

    const float eye_width = float(eye_width_);
    int drawn = 0;
    EyeReprojParams reproj[2];
    {
        std::lock_guard<std::mutex> pose_lock(pose_->mutex);
        reproj[0] = pose_->reproj[0];
        reproj[1] = pose_->reproj[1];
    }
    if (should_log_layer_state(layers)) {
        log_submitted_layers(layers);
    }
    if (layers >= 2) {
        const uint32_t l1_pid = texture_pid(reinterpret_cast<HANDLE>(submitted_layers_[1][0].hTexture));
        if (l1_pid != 0) {
            compositor_pid_ = l1_pid;
        }
    }
    uint32_t raw_l0_game_w = 0;
    uint32_t raw_l0_game_h = 0;
    const uint32_t l0_pid = (layers > 0)
        ? texture_pid(reinterpret_cast<HANDLE>(submitted_layers_[0][0].hTexture))
        : 0;
    const bool in_steamvr_void = (compositor_pid_ != 0) && (l0_pid == compositor_pid_);
    if (pose_) {
        pose_->in_steamvr_void.store(l0_pid == 0 || in_steamvr_void, std::memory_order_relaxed);
    }

    // Tier-1 deterministic duplicate check evaluated up-front so PC Depth-Assisted Forward Warp
    // can replace the stale blit directly on alternating half-rate slots.
    const int dup_layers = std::min(layers, kMaxSubmittedLayers);
    bool is_dup_candidate = has_prev_pub_ &&
                            dup_layers > 0 &&
                            dup_layers == prev_pub_layers_ &&
                            frame_pose_id_ != 0 &&
                            frame_pose_id_ == prev_pub_pose_id_;
    if (is_dup_candidate) {
        for (int i = 0; i < dup_layers; ++i) {
            const auto& cur_l = submitted_layers_[i][0];
            const auto& cur_r = submitted_layers_[i][1];
            const auto& prev_i = prev_pub_layer_id_[i];
            if (cur_l.hTexture != prev_i.left_handle ||
                cur_r.hTexture != prev_i.right_handle ||
                cur_l.bounds.uMin != prev_i.left_bounds.uMin ||
                cur_l.bounds.uMax != prev_i.left_bounds.uMax ||
                cur_l.bounds.vMin != prev_i.left_bounds.vMin ||
                cur_l.bounds.vMax != prev_i.left_bounds.vMax ||
                cur_r.bounds.uMin != prev_i.right_bounds.uMin ||
                cur_r.bounds.uMax != prev_i.right_bounds.uMax ||
                cur_r.bounds.vMin != prev_i.right_bounds.vMin ||
                cur_r.bounds.vMax != prev_i.right_bounds.vMax) {
                is_dup_candidate = false;
                break;
            }
        }
    }

    for (int layer = 0; layer < layers; ++layer) {
        for (int eye = 0; eye < 2; ++eye) {
            const auto& sub = submitted_layers_[layer][eye];
            ID3D11Texture2D* eye_texture = shared_texture(reinterpret_cast<HANDLE>(sub.hTexture));
            if (eye_texture == nullptr) {
                if (layer == 0 && !logged_missing_eye_) {
                    logged_missing_eye_ = true;
                    log("Present: could not open an eye texture; that half will be black");
                }
                continue;
            }
            if (layer == 0 && eye == 0 && l0_pid != 0 && l0_pid != compositor_pid_) {
                D3D11_TEXTURE2D_DESC l0_desc = {};
                eye_texture->GetDesc(&l0_desc);
                const float u_span = std::clamp(std::fabs(sub.bounds.uMax - sub.bounds.uMin), 0.10f, 1.0f);
                const float v_span = std::clamp(std::fabs(sub.bounds.vMax - sub.bounds.vMin), 0.10f, 1.0f);
                raw_l0_game_w = static_cast<uint32_t>(std::lround(double(l0_desc.Width) * double(u_span)));
                raw_l0_game_h = static_cast<uint32_t>(std::lround(double(l0_desc.Height) * double(v_span)));
            }
            if (layer == 0 &&
                (!logged_bounds_ ||
                 std::fabs(sub.bounds.uMin - last_bounds_[eye].uMin) > 1e-3f ||
                 std::fabs(sub.bounds.uMax - last_bounds_[eye].uMax) > 1e-3f ||
                 std::fabs(sub.bounds.vMin - last_bounds_[eye].vMin) > 1e-3f ||
                 std::fabs(sub.bounds.vMax - last_bounds_[eye].vMax) > 1e-3f)) {
                last_bounds_[eye] = sub.bounds;
                if (eye == 1) logged_bounds_ = true;
                D3D11_TEXTURE2D_DESC desc = {};
                eye_texture->GetDesc(&desc);
                std::ostringstream text;
                text << "Present: eye" << eye << " texture " << desc.Width << "x" << desc.Height
                     << " format " << desc.Format
                     << " bounds u[" << sub.bounds.uMin << "," << sub.bounds.uMax
                     << "] v[" << sub.bounds.vMin << "," << sub.bounds.vMax
                     << "] layers=" << layers
                     << " -> target half " << int(eye_width) << "x" << eye_height_;
                log(text.str());
            }
            vr::VRTextureBounds_t bounds = sub.bounds;
            if (bounds.uMin == 0.0f && bounds.uMax == 0.0f &&
                bounds.vMin == 0.0f && bounds.vMax == 0.0f) {
                bounds = {0.0f, 0.0f, 1.0f, 1.0f};
            } else {
                bounds.uMin = std::clamp(bounds.uMin, 0.0f, 1.0f);
                bounds.uMax = std::clamp(bounds.uMax, 0.0f, 1.0f);
                bounds.vMin = std::clamp(bounds.vMin, 0.0f, 1.0f);
                bounds.vMax = std::clamp(bounds.vMax, 0.0f, 1.0f);
            }
            D3D11_TEXTURE2D_DESC eye_desc{};
            eye_texture->GetDesc(&eye_desc);
            const bool can_fast_copy =
                (layers == 1 && layer == 0 && !reproj[eye].active &&
                 bounds.uMin == 0.0f && bounds.uMax == 1.0f &&
                 bounds.vMin == 0.0f && bounds.vMax == 1.0f &&
                 eye_desc.Width == eye_width_ && eye_desc.Height == eye_height_ &&
                 eye_desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM &&
                 eye_desc.SampleDesc.Count == 1);
            if (can_fast_copy) {
                context_->CopySubresourceRegion(
                    targets_[target_index_], 0, eye == 0 ? 0u : eye_width_, 0u, 0u,
                    eye_texture, 0, nullptr);
            } else {
                blitter_->blit(device_, context_, eye_texture, bounds,
                               views_[target_index_], eye == 0 ? 0.0f : eye_width, 0.0f,
                               eye_width, float(eye_height_),
                               layer > 0, &reproj[eye]);
            }
            if (layer == 0) drawn++;
        }
    }
    bool drew_void_hands = false;
    if (drawn > 0 && in_steamvr_void && pose_ != nullptr &&
        (pose_->bare_hand_active[0].load(std::memory_order_acquire) ||
         pose_->bare_hand_active[1].load(std::memory_order_acquire))) {
        const vr::HmdMatrix34_t void_hmd_pose[2] = {
            submitted_layers_[0][0].mHmdPose,
            submitted_layers_[0][1].mHmdPose,
        };
        drew_void_hands = void_hand_renderer_.render(
            device_, context_, views_[target_index_],
            eye_width_, eye_height_, void_hmd_pose, *pose_, reproj,
            config_.fov_tan, config_.ipd);
        if (drew_void_hands && !logged_void_hands_) {
            logged_void_hands_ = true;
            log("Present: rendered live articulating void hands");
        }
    }
    if (drawn == 0) {
        if (!logged_no_eyes_) { logged_no_eyes_ = true; log("Present: no eye textures drawn"); }
        if (zero_copy_ && target_mutexes_[target_index_] != nullptr) target_mutexes_[target_index_]->ReleaseSync(0);
        if (keyed != nullptr) { keyed->ReleaseSync(0); keyed->Release(); }
        return;
    }

    bool is_dup = !drew_void_hands && is_dup_candidate;

    if (zero_copy_ && target_mutexes_[target_index_] != nullptr) {
        target_mutexes_[target_index_]->ReleaseSync(0);
    }
    if (keyed != nullptr) { keyed->ReleaseSync(0); keyed->Release(); }
    uint64_t fval = 0;
    if (zero_copy_ && fence_sync_ && d3d_context4_ != nullptr && d3d_fence_ != nullptr) {
        fval = ++fence_value_;
        d3d_context4_->Signal(d3d_fence_, fval);
        context_->Flush();
    } else if (zero_copy_ && target_queries_[target_index_] != nullptr) {
        context_->End(target_queries_[target_index_]);
        context_->Flush();
    }

    has_prev_pub_ = (dup_layers > 0);
    prev_pub_layers_ = dup_layers;
    prev_pub_pose_id_ = frame_pose_id_;
    for (int i = 0; i < dup_layers; ++i) {
        prev_pub_layer_id_[i].left_handle = submitted_layers_[i][0].hTexture;
        prev_pub_layer_id_[i].right_handle = submitted_layers_[i][1].hTexture;
        prev_pub_layer_id_[i].left_bounds = submitted_layers_[i][0].bounds;
        prev_pub_layer_id_[i].right_bounds = submitted_layers_[i][1].bounds;
    }

    constexpr uint32_t kMinValidGameEyePx = 256u;
    uint32_t active_game_eye_w = 0;
    uint32_t active_game_eye_h = 0;
    if (l0_pid != 0 && l0_pid != compositor_pid_ &&
        raw_l0_game_w >= kMinValidGameEyePx && raw_l0_game_h >= kMinValidGameEyePx) {
        latched_game_pid_ = l0_pid;
        latched_game_eye_w_ = raw_l0_game_w;
        latched_game_eye_h_ = raw_l0_game_h;
        active_game_eye_w = raw_l0_game_w;
        active_game_eye_h = raw_l0_game_h;
    } else if (latched_game_pid_ != 0 &&
               latched_game_eye_w_ >= kMinValidGameEyePx &&
               latched_game_eye_h_ >= kMinValidGameEyePx) {
        // Hold the running game's latched eye resolution while SteamVR Dashboard/Desktop View,
        // loading fades, or sub-256x256 dummy startup textures temporarily appear on L0.
        active_game_eye_w = latched_game_eye_w_;
        active_game_eye_h = latched_game_eye_h_;
    }

    compositor_presents_.fetch_add(1, std::memory_order_relaxed);
    const uint64_t pub_frame_idx = frames_.fetch_add(1, std::memory_order_relaxed) + 1u;
    if (!opened_handles_.empty() && (pub_frame_idx % 60u) == 0u) {
        prune_stale_opened_handles(pub_frame_idx);
    }

    if (zero_copy_ && fval > 0 && !fallback_busy_.load(std::memory_order_acquire)) {
        const uint64_t pres_us = now_us();
        if (submit_time_us_ > 0 && pres_us >= submit_time_us_) {
            last_sub_to_pres_10us_.store(uint32_t((pres_us - submit_time_us_) / 10), std::memory_order_relaxed);
        }
        const uint32_t game_gpu = game_gpu_10us_.load(std::memory_order_relaxed);
        const bool full_rate = full_rate_presents_.load(std::memory_order_relaxed);
        publisher_->publish_zero_copy(static_cast<uint32_t>(target_index_), pub_frame_idx,
                                      frame_pose_id_, submit_time_us_, fval, game_gpu, is_dup,
                                      active_game_eye_w, active_game_eye_h, full_rate);
        published_++;
        target_index_ = (target_index_ + 1) % kTargets;
        return;
    }

    {
        std::lock_guard<std::mutex> lock(publish_mutex_);
        if (have_pending_) overwritten_++;
        pending_slot_ = target_index_;
        pending_frame_ = pub_frame_idx;
        pending_pose_ = frame_pose_id_;
        pending_submit_us_ = submit_time_us_;
        pending_fence_value_ = fval;
        pending_game_eye_w_ = active_game_eye_w;
        pending_game_eye_h_ = active_game_eye_h;
        pending_is_dup_ = is_dup;
        have_pending_ = true;
        fallback_busy_.store(true, std::memory_order_release);
    }
    publish_cv_.notify_one();
    target_index_ = (target_index_ + 1) % kTargets;
}

void DirectMode::publish_loop() {
    while (publish_running_) {
        int slot = -1;
        uint64_t frame = 0, pose = 0, submit_us = 0, fence_val = 0;
        uint32_t game_eye_w = 0, game_eye_h = 0;
        bool is_dup = false;
        {
            std::unique_lock<std::mutex> lock(publish_mutex_);
            if (!have_pending_) fallback_busy_.store(false, std::memory_order_release);
            publish_cv_.wait(lock, [this] { return have_pending_ || !publish_running_; });
            if (!publish_running_) break;
            slot = pending_slot_;
            frame = pending_frame_;
            pose = pending_pose_;
            submit_us = pending_submit_us_;
            fence_val = pending_fence_value_;
            game_eye_w = pending_game_eye_w_;
            game_eye_h = pending_game_eye_h_;
            is_dup = pending_is_dup_;
            have_pending_ = false;
        }
        if (slot < 0) continue;
        if (zero_copy_) {
            if (fence_val == 0 && target_queries_[slot] != nullptr) {
                int spin = 0;
                while (publish_running_ &&
                       context_->GetData(target_queries_[slot], nullptr, 0, 0) == S_FALSE) {
                    if (++spin < 256) YieldProcessor();
                    else SwitchToThread();
                }
            }
            if (!publish_running_) break;
            const uint32_t game_gpu = game_gpu_10us_.load(std::memory_order_relaxed);
            const bool full_rate = full_rate_presents_.load(std::memory_order_relaxed);
            publisher_->publish_zero_copy(static_cast<uint32_t>(slot), frame, pose, submit_us, fence_val, game_gpu, is_dup,
                                          game_eye_w, game_eye_h, full_rate);
            published_++;
            continue;
        }
        if (staging_[slot] == nullptr) continue;
        context_->CopyResource(staging_[slot], targets_[slot]);
        const uint32_t game_gpu = game_gpu_10us_.load(std::memory_order_relaxed);
        const bool full_rate = full_rate_presents_.load(std::memory_order_relaxed);
        publisher_->publish(context_, staging_[slot], frame, pose, submit_us, game_gpu, is_dup,
                            game_eye_w, game_eye_h, full_rate);
        published_++;
    }
    fallback_busy_.store(false, std::memory_order_release);
}

void DirectMode::start_publish_thread() {
    publish_running_ = true;
    publish_thread_ = std::thread([this] { publish_loop(); });
}

void DirectMode::stop_publish_thread() {
    {
        std::lock_guard<std::mutex> lock(publish_mutex_);
        publish_running_ = false;
    }
    publish_cv_.notify_all();
    if (publish_thread_.joinable()) publish_thread_.join();
    {
        std::lock_guard<std::mutex> lock(mutex_);
        for (auto& kv : opened_handles_) {
            if (blitter_) blitter_->evict_texture(kv.second.texture);
            if (kv.second.texture != nullptr) kv.second.texture->Release();
        }
        opened_handles_.clear();
        std::vector<TextureSet*> remaining;
        for (auto& kv : sets_) {
            TextureSet* set = kv.second.first;
            if (set != nullptr && std::find(remaining.begin(), remaining.end(), set) == remaining.end()) {
                remaining.push_back(set);
            }
        }
        sets_.clear();
        for (TextureSet* set : remaining) {
            for (ID3D11Texture2D* texture : set->textures) {
                if (texture != nullptr) {
                    if (blitter_) blitter_->evict_texture(texture);
                    texture->Release();
                }
            }
            delete set;
        }
        if (probe_staging_ != nullptr) {
            probe_staging_->Release();
            probe_staging_ = nullptr;
            probe_format_ = DXGI_FORMAT_UNKNOWN;
        }
    }
    release_zero_copy();
    void_hand_renderer_.release();
}

void DirectMode::release_zero_copy() {
    zero_copy_ = false;
    fence_sync_ = false;
    fence_value_ = 0;
    if (fence_handle_ != nullptr) { CloseHandle(fence_handle_); fence_handle_ = nullptr; }
    if (d3d_fence_ != nullptr) { d3d_fence_->Release(); d3d_fence_ = nullptr; }
    if (d3d_context4_ != nullptr) { d3d_context4_->Release(); d3d_context4_ = nullptr; }
    if (d3d_device5_ != nullptr) { d3d_device5_->Release(); d3d_device5_ = nullptr; }
    for (int i = 0; i < kTargets; ++i) {
        if (target_queries_[i] != nullptr) { target_queries_[i]->Release(); target_queries_[i] = nullptr; }
        if (target_mutexes_[i] != nullptr) { target_mutexes_[i]->Release(); target_mutexes_[i] = nullptr; }
        if (target_handles_[i] != nullptr) { CloseHandle(target_handles_[i]); target_handles_[i] = nullptr; }
    }
}

void DirectMode::PostPresent(const Throttling_t*) {
    std::function<void()> wait_fn;
    {
        std::lock_guard<std::mutex> lock(post_present_mutex_);
        wait_fn = post_present_wait_;
    }
    if (wait_fn) wait_fn();
}

void DirectMode::GetFrameTiming(DriverDirectMode_FrameTiming* timing) {
    if (timing == nullptr) return;
    timing->m_nNumFramePresents = 1;
    timing->m_nNumMisPresented = 0;
    timing->m_nNumDroppedFrames = 0;
    timing->m_nReprojectionFlags = 0;
}

void DirectMode::prune_stale_opened_handles(uint64_t current_frame) {
    for (auto it = opened_handles_.begin(); it != opened_handles_.end();) {
        if (current_frame > it->second.last_used_frame &&
            (current_frame - it->second.last_used_frame) > kOpenedHandleMaxIdleFrames) {
            if (blitter_) blitter_->evict_texture(it->second.texture);
            if (it->second.texture != nullptr) it->second.texture->Release();
            it = opened_handles_.erase(it);
        } else {
            ++it;
        }
    }
}

ID3D11Texture2D* DirectMode::shared_texture(HANDLE handle) {
    if (handle == nullptr) return nullptr;
    auto found = sets_.find(handle);
    if (found != sets_.end()) return found->second.first->textures[found->second.second];
    const uint64_t cur_frame = frames_.load(std::memory_order_relaxed);
    auto cached = opened_handles_.find(handle);
    if (cached != opened_handles_.end()) {
        cached->second.last_used_frame = cur_frame;
        return cached->second.texture;
    }
    if (opened_handles_.size() >= kMaxOpenedHandles) {
        prune_stale_opened_handles(cur_frame);
        if (opened_handles_.size() >= kMaxOpenedHandles) {
            auto oldest = opened_handles_.begin();
            for (auto it = opened_handles_.begin(); it != opened_handles_.end(); ++it) {
                if (it->second.last_used_frame < oldest->second.last_used_frame) {
                    oldest = it;
                }
            }
            if (oldest != opened_handles_.end()) {
                if (blitter_) blitter_->evict_texture(oldest->second.texture);
                if (oldest->second.texture != nullptr) oldest->second.texture->Release();
                opened_handles_.erase(oldest);
            }
        }
    }
    ID3D11Texture2D* texture = nullptr;
    if (FAILED(device_->OpenSharedResource(handle, __uuidof(ID3D11Texture2D),
                                           reinterpret_cast<void**>(&texture)))) {
        return nullptr;
    }
    opened_handles_[handle] = {texture, cur_frame};
    return texture;
}

uint32_t DirectMode::texture_pid(HANDLE handle) const {
    auto found = sets_.find(handle);
    return found != sets_.end() ? found->second.first->pid : 0;
}

double DirectMode::relative_yaw_deg(const HmdMatrix34_t& a, const HmdMatrix34_t& b) {
    const HmdQuaternion_t qa = normalize_quat(matrix_rotation(a));
    const HmdQuaternion_t qb = normalize_quat(matrix_rotation(b));
    const HmdQuaternion_t qa_inv{qa.w, -qa.x, -qa.y, -qa.z};
    return quat_yaw_deg(quat_mul(qa_inv, qb));
}

bool DirectMode::LayerSig::operator!=(const LayerSig& o) const {
    return w != o.w || h != o.h || fmt != o.fmt || pid != o.pid ||
           std::fabs(u0 - o.u0) > 1e-3f || std::fabs(u1 - o.u1) > 1e-3f ||
           std::fabs(v0 - o.v0) > 1e-3f || std::fabs(v1 - o.v1) > 1e-3f ||
           std::fabs(p00 - o.p00) > 1e-3f || std::fabs(p11 - o.p11) > 1e-3f ||
           std::fabs(p02 - o.p02) > 1e-3f || std::fabs(p12 - o.p12) > 1e-3f;
}

bool DirectMode::should_log_layer_state(int layers) {
    if (layers != last_logged_layers_) return true;
    if (layers == 0) return false;
    for (int l = 0; l < std::min(layers, 4); ++l) {
        for (int e = 0; e < 2; ++e) {
            const auto& sub = submitted_layers_[l][e];
            ID3D11Texture2D* tex = shared_texture(reinterpret_cast<HANDLE>(sub.hTexture));
            LayerSig cur{};
            if (tex != nullptr) {
                D3D11_TEXTURE2D_DESC d = {};
                tex->GetDesc(&d);
                cur.w = d.Width;
                cur.h = d.Height;
                cur.fmt = static_cast<uint32_t>(d.Format);
            }
            cur.pid = texture_pid(reinterpret_cast<HANDLE>(sub.hTexture));
            cur.u0 = sub.bounds.uMin; cur.u1 = sub.bounds.uMax;
            cur.v0 = sub.bounds.vMin; cur.v1 = sub.bounds.vMax;
            cur.p00 = sub.mProjection.m[0][0]; cur.p11 = sub.mProjection.m[1][1];
            cur.p02 = sub.mProjection.m[0][2]; cur.p12 = sub.mProjection.m[1][2];
            if (cur != last_layer_sigs_[l][e]) return true;
        }
        const double dYaw = relative_yaw_deg(submitted_layers_[l][0].mHmdPose,
                                             submitted_layers_[l][1].mHmdPose);
        if (std::fabs(dYaw - last_layer_dyaw_[l]) > 0.25) return true;
        if (l > 0) {
            const double lYaw0 = relative_yaw_deg(submitted_layers_[0][0].mHmdPose,
                                                  submitted_layers_[l][0].mHmdPose);
            const double lYaw1 = relative_yaw_deg(submitted_layers_[0][1].mHmdPose,
                                                  submitted_layers_[l][1].mHmdPose);
            if (std::fabs(lYaw0 - last_layer_l0_dyaw_[l][0]) > 0.25 ||
                std::fabs(lYaw1 - last_layer_l0_dyaw_[l][1]) > 0.25) {
                return true;
            }
        }
    }
    return false;
}

bool DirectMode::sample_center_pixel(ID3D11Texture2D* tex, const VRTextureBounds_t& bounds, uint8_t out[4]) {
    if (tex == nullptr) return false;
    D3D11_TEXTURE2D_DESC d = {};
    tex->GetDesc(&d);
    if (d.SampleDesc.Count != 1 || d.Width == 0 || d.Height == 0) return false;
    switch (d.Format) {
    case DXGI_FORMAT_R8G8B8A8_UNORM:
    case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
    case DXGI_FORMAT_B8G8R8A8_UNORM:
    case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
    case DXGI_FORMAT_B8G8R8X8_UNORM:
    case DXGI_FORMAT_B8G8R8X8_UNORM_SRGB:
        break;
    default:
        return false;
    }
    if (probe_staging_ == nullptr || probe_format_ != d.Format) {
        if (probe_staging_ != nullptr) { probe_staging_->Release(); probe_staging_ = nullptr; }
        D3D11_TEXTURE2D_DESC sd = {};
        sd.Width = 1;
        sd.Height = 1;
        sd.MipLevels = 1;
        sd.ArraySize = 1;
        sd.Format = d.Format;
        sd.SampleDesc.Count = 1;
        sd.Usage = D3D11_USAGE_STAGING;
        sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(device_->CreateTexture2D(&sd, nullptr, &probe_staging_))) return false;
        probe_format_ = d.Format;
    }
    const float cu = 0.5f * (bounds.uMin + bounds.uMax);
    const float cv = 0.5f * (bounds.vMin + bounds.vMax);
    const UINT sx = std::min(d.Width - 1, UINT(std::max(0.0f, cu) * float(d.Width)));
    const UINT sy = std::min(d.Height - 1, UINT(std::max(0.0f, cv) * float(d.Height)));
    D3D11_BOX box{sx, sy, 0, sx + 1, sy + 1, 1};
    context_->CopySubresourceRegion(probe_staging_, 0, 0, 0, 0, tex, 0, &box);
    D3D11_MAPPED_SUBRESOURCE mapped = {};
    if (FAILED(context_->Map(probe_staging_, 0, D3D11_MAP_READ, 0, &mapped))) return false;
    std::memcpy(out, mapped.pData, 4);
    context_->Unmap(probe_staging_, 0);
    return true;
}

void DirectMode::log_submitted_layers(int layers) {
    last_logged_layers_ = layers;
    for (int l = 0; l < std::min(layers, 4); ++l) {
        std::ostringstream text;
        text.setf(std::ios::fixed);
        text.precision(4);
        text << "Present layers=" << layers << " L" << l;
        for (int e = 0; e < 2; ++e) {
            const auto& sub = submitted_layers_[l][e];
            ID3D11Texture2D* tex = shared_texture(reinterpret_cast<HANDLE>(sub.hTexture));
            D3D11_TEXTURE2D_DESC d = {};
            if (tex != nullptr) tex->GetDesc(&d);
            const uint32_t pid = texture_pid(reinterpret_cast<HANDLE>(sub.hTexture));
            last_layer_sigs_[l][e] = {
                d.Width, d.Height, static_cast<uint32_t>(d.Format), pid,
                sub.bounds.uMin, sub.bounds.uMax, sub.bounds.vMin, sub.bounds.vMax,
                sub.mProjection.m[0][0], sub.mProjection.m[1][1],
                sub.mProjection.m[0][2], sub.mProjection.m[1][2]
            };
            uint8_t px[4] = {};
            const bool have_px = (pose_ != nullptr && pose_->debug_log) && sample_center_pixel(tex, sub.bounds, px);
            text << " | e" << e << " " << d.Width << "x" << d.Height
                 << " fmt=" << static_cast<uint32_t>(d.Format) << " pid=" << pid
                 << " u[" << sub.bounds.uMin << "," << sub.bounds.uMax
                 << "] v[" << sub.bounds.vMin << "," << sub.bounds.vMax << "]"
                 << " proj(" << sub.mProjection.m[0][0] << "," << sub.mProjection.m[1][1]
                 << "," << sub.mProjection.m[0][2] << "," << sub.mProjection.m[1][2] << ")"
                 << " pos(" << sub.mHmdPose.m[0][3] << "," << sub.mHmdPose.m[1][3]
                 << "," << sub.mHmdPose.m[2][3] << ")"
                 << " depth=" << (sub.hDepthTexture != 0 ? 1 : 0);
            if (have_px) {
                text << " px=(" << int(px[0]) << "," << int(px[1]) << ","
                     << int(px[2]) << "," << int(px[3]) << ")";
            }
        }
        const double dYaw = relative_yaw_deg(submitted_layers_[l][0].mHmdPose,
                                             submitted_layers_[l][1].mHmdPose);
        last_layer_dyaw_[l] = dYaw;
        const double dx = submitted_layers_[l][1].mHmdPose.m[0][3] -
                          submitted_layers_[l][0].mHmdPose.m[0][3];
        text << " | e1-e0 dYaw=" << dYaw << " dx=" << dx;
        if (l > 0) {
            const double lYaw0 = relative_yaw_deg(submitted_layers_[0][0].mHmdPose,
                                                  submitted_layers_[l][0].mHmdPose);
            const double lYaw1 = relative_yaw_deg(submitted_layers_[0][1].mHmdPose,
                                                  submitted_layers_[l][1].mHmdPose);
            last_layer_l0_dyaw_[l][0] = lYaw0;
            last_layer_l0_dyaw_[l][1] = lYaw1;
            text << " | L" << l << "-L0 dYaw=(" << lYaw0 << "," << lYaw1 << ")";
        }
        log(text.str());
    }
}

} // namespace pyrolinkvr::bridge
