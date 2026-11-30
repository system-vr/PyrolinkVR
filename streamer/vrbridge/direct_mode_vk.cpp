#include "direct_mode_vk.h"
#include "vr_log.h"

#include <poll.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <unistd.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <sstream>
#include <vector>

namespace pyrolinkvr::bridge {

using namespace vr;

namespace {

bool is_depth_vk_format(uint32_t fmt) {
    switch (fmt) {
    case VK_FORMAT_D16_UNORM:
    case VK_FORMAT_X8_D24_UNORM_PACK32:
    case VK_FORMAT_D32_SFLOAT:
    case VK_FORMAT_S8_UINT:
    case VK_FORMAT_D16_UNORM_S8_UINT:
    case VK_FORMAT_D24_UNORM_S8_UINT:
    case VK_FORMAT_D32_SFLOAT_S8_UINT:
        return true;
    default:
        return false;
    }
}

std::string runtime_socket_path() {
    // /dev/shm is shared across SteamLinuxRuntime / Flatpak sandboxes alongside the SHM channel,
    // whereas XDG_RUNTIME_DIR or /tmp may be container-private.
    if (::access("/dev/shm", W_OK | X_OK) == 0) {
        std::ostringstream oss;
        oss << "/dev/shm/pyrolinkvr-vr-targets-" << static_cast<unsigned long>(::geteuid()) << ".sock";
        return oss.str();
    }
    if (const char* xdg = std::getenv("XDG_RUNTIME_DIR"); xdg != nullptr && xdg[0] != '\0') {
        return std::string(xdg) + "/pyrolinkvr-vr-targets.sock";
    }
    std::ostringstream oss;
    oss << "/tmp/pyrolinkvr-vr-targets-" << static_cast<unsigned long>(::geteuid()) << ".sock";
    return oss.str();
}

} // namespace

DirectMode::DirectMode(VkBlitter* blitter, const Config& config, PoseState* pose, FramePublisher* publisher)
    : blitter_(blitter), config_(config), pose_(pose), publisher_(publisher) {}

DirectMode::~DirectMode() {
    stop_publish_thread();
}

void DirectMode::ensure_targets(uint32_t eye_width, uint32_t eye_height) {
    if (eye_width < 64 || eye_height < 64) return;
    std::lock_guard<std::mutex> lock(mutex_);
    if (eye_width_ != 0) {
        if (eye_width != rendered_eye_width_ || eye_height != rendered_eye_height_) {
            std::ostringstream text;
            text << "swap texture set changed size to " << eye_width << "x" << eye_height
                 << " after targets were created from " << rendered_eye_width_ << "x"
                 << rendered_eye_height_ << "; keeping originals";
            log(text.str());
        }
        return;
    }

    const float publish_scale =
        (config_.publish_scale >= 0.25f && config_.publish_scale <= 1.0f)
            ? config_.publish_scale : 1.0f;
    uint32_t pub_eye_width = static_cast<uint32_t>(eye_width * publish_scale) & ~3u;
    uint32_t pub_eye_height = static_cast<uint32_t>(eye_height * publish_scale) & ~1u;
    if (pub_eye_width < 64) pub_eye_width = 64;
    if (pub_eye_height < 64) pub_eye_height = 64;

    const uint32_t full_w = pub_eye_width * 2;
    for (int i = 0; i < kTargets; ++i) {
        if (!blitter_->create_target(full_w, pub_eye_height, targets_[i])) {
            log("VkBlitter::create_target failed");
            for (int j = 0; j < i; ++j) blitter_->destroy_target(targets_[j]);
            return;
        }
    }

    rendered_eye_width_ = eye_width;
    rendered_eye_height_ = eye_height;
    eye_width_ = pub_eye_width;
    eye_height_ = pub_eye_height;

    if (blitter_->supports_external_fd()) {
        start_target_socket();
    }

    if (!publisher_->open(full_w, pub_eye_height)) {
        log("FramePublisher::open failed");
    } else {
        std::ostringstream text;
        text << "frame channel ready: " << full_w << "x" << pub_eye_height
             << " (ext_fd=" << (blitter_->supports_external_fd() ? 1 : 0)
             << " timeline_sem=" << (blitter_->supports_timeline_sem() ? 1 : 0) << ")";
        log(text.str());
    }
}

void DirectMode::CreateSwapTextureSet(uint32_t pid, const SwapTextureSetDesc_t* desc, SwapTextureSet_t* out) {
    if (desc == nullptr || out == nullptr) return;
    std::memset(out, 0, sizeof(*out));
    auto* ipc = vr::VRIPCResourceManager();
    if (ipc == nullptr) {
        log("VRIPCResourceManager unavailable in Linux DirectMode");
        return;
    }

    const bool is_depth = is_depth_vk_format(desc->nFormat);
    const VkFormat fmt = static_cast<VkFormat>(desc->nFormat);
    if (!is_depth) ensure_targets(desc->nWidth, desc->nHeight);

    auto* set = new VkSwapSet();
    set->pid = pid;
    for (int i = 0; i < 3; ++i) {
        if (!ipc->NewSharedVulkanImage(
                desc->nFormat,
                desc->nWidth,
                desc->nHeight,
                /*bRenderable=*/true,
                /*bMappable=*/false,
                /*bComputeAccess=*/false,
                /*unMipLevels=*/1,
                /*unArrayLayerCount=*/1,
                /*unAdditionalVkCreateFlags=*/0,
                is_depth ? 0u : static_cast<uint32_t>(VK_IMAGE_USAGE_SAMPLED_BIT),
                &set->handles[i])) {
            log("NewSharedVulkanImage failed");
            for (int j = 0; j < i; ++j) {
                blitter_->destroy_imported_image(set->images[j]);
                ipc->UnrefResource(set->handles[j]);
            }
            delete set;
            std::memset(out, 0, sizeof(*out));
            return;
        }
        uint64_t ipc_handle = 0;
        int shared_fd = -1;
        if (!is_depth) {
            if (!ipc->RefResource(set->handles[i], &ipc_handle) ||
                !ipc->ReceiveSharedFd(ipc_handle, &shared_fd) ||
                !blitter_->import_external_fd_image(
                    shared_fd, desc->nWidth, desc->nHeight, fmt,
                    desc->nSampleCount == 0 ? 1u : desc->nSampleCount,
                    false, set->images[i])) {
                log("ReceiveSharedFd / import_external_fd_image failed for swap texture");
                for (int j = 0; j <= i; ++j) {
                    blitter_->destroy_imported_image(set->images[j]);
                    if (set->handles[j] != 0) ipc->UnrefResource(set->handles[j]);
                }
                delete set;
                std::memset(out, 0, sizeof(*out));
                return;
            }
        }
        out->rSharedTextureHandles[i] = set->handles[i];
    }

    std::lock_guard<std::mutex> lock(mutex_);
    for (int i = 0; i < 3; ++i) {
        sets_[set->handles[i]] = {set, i};
    }

    std::ostringstream text;
    text << "swap texture set (Vulkan) pid=" << pid << " " << desc->nWidth << "x" << desc->nHeight
         << " vkFormat=" << desc->nFormat;
    log(text.str());
}

void DirectMode::DestroySwapTextureSet(vr::SharedTextureHandle_t handle) {
    std::lock_guard<std::mutex> lock(mutex_);
    auto found = sets_.find(handle);
    if (found == sets_.end()) return;
    blitter_->wait_idle();
    VkSwapSet* set = found->second.first;
    auto* ipc = vr::VRIPCResourceManager();
    for (int i = 0; i < 3; ++i) {
        sets_.erase(set->handles[i]);
        blitter_->destroy_imported_image(set->images[i]);
        if (ipc != nullptr && set->handles[i] != 0) ipc->UnrefResource(set->handles[i]);
    }
    delete set;
}

void DirectMode::DestroyAllSwapTextureSets(uint32_t pid) {
    std::lock_guard<std::mutex> lock(mutex_);
    std::vector<VkSwapSet*> doomed;
    for (auto it = sets_.begin(); it != sets_.end();) {
        VkSwapSet* set = it->second.first;
        if (set->pid != pid) { ++it; continue; }
        if (std::find(doomed.begin(), doomed.end(), set) == doomed.end()) {
            doomed.push_back(set);
        }
        it = sets_.erase(it);
    }
    if (!doomed.empty()) {
        blitter_->wait_idle();
    }
    auto* ipc = vr::VRIPCResourceManager();
    for (VkSwapSet* set : doomed) {
        for (int i = 0; i < 3; ++i) {
            blitter_->destroy_imported_image(set->images[i]);
            if (ipc != nullptr && set->handles[i] != 0) ipc->UnrefResource(set->handles[i]);
        }
        delete set;
    }
}

void DirectMode::GetNextSwapTextureSetIndex(vr::SharedTextureHandle_t[2], uint32_t (*indices)[2]) {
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
        const uint64_t matched = pose_->best_match(rendered, rendered_pos);
        if (matched != 0) pose_matched_++; else if (pose_->id.load() != 0) pose_missed_++;
        frame_pose_id_ = matched != 0 ? matched : pose_->id.load();
        submit_time_us_ = now_us();
        if (!logged_pose_match_) {
            logged_pose_match_ = true;
            std::ostringstream text;
            text << "SubmitLayer: matched pose " << matched << ", latest pose " << pose_->id.load()
                 << ", history " << pose_->history.size();
            log(text.str());
        }
    }
    layers_++;
}

VkImportedImage* DirectMode::shared_texture(vr::SharedTextureHandle_t handle) {
    if (handle == 0) return nullptr;
    auto found = sets_.find(handle);
    if (found != sets_.end()) return &found->second.first->images[found->second.second];
    return nullptr;
}

void DirectMode::Present(vr::SharedTextureHandle_t /*sync_texture*/) {
    std::lock_guard<std::mutex> lock(mutex_);
    const int layers = (std::min)(layers_, 16);
    layers_ = 0;
    if (layers == 0 || targets_[0].image == VK_NULL_HANDLE || eye_width_ == 0) return;

    const float eye_width = float(eye_width_);
    EyeReprojParams reproj[2];
    {
        std::lock_guard<std::mutex> pose_lock(pose_->mutex);
        reproj[0] = pose_->reproj[0];
        reproj[1] = pose_->reproj[1];
    }

    std::vector<VkBlitter::BlitDraw> draws;
    draws.reserve(static_cast<size_t>(layers) * 2);
    int drawn = 0;
    for (int layer = 0; layer < layers; ++layer) {
        for (int eye = 0; eye < 2; ++eye) {
            const auto& sub = submitted_layers_[layer][eye];
            VkImportedImage* eye_img = shared_texture(sub.hTexture);
            if (eye_img == nullptr || eye_img->view == VK_NULL_HANDLE) {
                if (layer == 0 && !logged_missing_eye_) {
                    logged_missing_eye_ = true;
                    log("Present: eye handle missing from swap texture map");
                }
                continue;
            }
            if (layer == 0 &&
                (!logged_bounds_ ||
                 std::fabs(sub.bounds.uMin - last_bounds_[eye].uMin) > 1e-3f ||
                 std::fabs(sub.bounds.uMax - last_bounds_[eye].uMax) > 1e-3f ||
                 std::fabs(sub.bounds.vMin - last_bounds_[eye].vMin) > 1e-3f ||
                 std::fabs(sub.bounds.vMax - last_bounds_[eye].vMax) > 1e-3f)) {
                last_bounds_[eye] = sub.bounds;
                if (eye == 1) logged_bounds_ = true;
                std::ostringstream text;
                text << "Present: eye" << eye << " texture " << eye_img->width << "x" << eye_img->height
                     << " vkFmt=" << eye_img->format << " bounds u[" << sub.bounds.uMin << "," << sub.bounds.uMax
                     << "] v[" << sub.bounds.vMin << "," << sub.bounds.vMax << "] -> target half "
                     << eye_width_ << "x" << eye_height_;
                log(text.str());
            }
            VkBlitter::BlitDraw d;
            d.source = eye_img;
            d.bounds = sub.bounds;
            d.x = (eye == 0) ? 0.0f : eye_width;
            d.y = 0.0f;
            d.w = eye_width;
            d.h = float(eye_height_);
            d.alpha_blend = (layer > 0);
            d.reproj = &reproj[eye];
            draws.push_back(d);
            if (layer == 0) drawn++;
        }
    }

    if (drawn == 0) {
        if (!logged_no_eyes_) { logged_no_eyes_ = true; log("Present: no eye textures drawn"); }
        return;
    }

    const bool use_zero_copy = (zero_copy_clients_.load(std::memory_order_relaxed) > 0) &&
                               (targets_[target_index_].exported_fd >= 0);
    uint64_t fval = 0;
    if (use_zero_copy && blitter_->supports_timeline_sem()) {
        fval = ++fence_value_;
    }

    if (!blitter_->submit_frame_blit(targets_[target_index_], eye_width_ * 2, eye_height_,
                                     draws, !use_zero_copy, fval)) {
        return;
    }

    if (use_zero_copy && fval > 0 && !fallback_busy_.load(std::memory_order_acquire)) {
        const uint32_t game_gpu = game_gpu_10us_.load(std::memory_order_relaxed);
        publisher_->publish_zero_copy(static_cast<uint32_t>(target_index_), ++frames_,
                                      frame_pose_id_, submit_time_us_, fval, game_gpu);
        published_++;
        target_index_ = (target_index_ + 1) % kTargets;
        return;
    }

    {
        std::lock_guard<std::mutex> pub_lock(publish_mutex_);
        if (have_pending_) overwritten_++;
        pending_slot_ = target_index_;
        pending_is_zero_copy_ = use_zero_copy;
        pending_frame_ = ++frames_;
        pending_pose_ = frame_pose_id_;
        pending_submit_us_ = submit_time_us_;
        pending_fence_value_ = fval;
        have_pending_ = true;
        fallback_busy_.store(true, std::memory_order_release);
    }
    publish_cv_.notify_one();
    target_index_ = (target_index_ + 1) % kTargets;
}

void DirectMode::publish_loop() {
    while (publish_running_) {
        int slot = -1;
        bool is_zc = false;
        uint64_t frame = 0, pose = 0, submit_us = 0, fence_val = 0;
        {
            std::unique_lock<std::mutex> lock(publish_mutex_);
            if (!have_pending_) fallback_busy_.store(false, std::memory_order_release);
            publish_cv_.wait(lock, [this] { return have_pending_ || !publish_running_; });
            if (!publish_running_) break;
            slot = pending_slot_;
            is_zc = pending_is_zero_copy_;
            frame = pending_frame_;
            pose = pending_pose_;
            submit_us = pending_submit_us_;
            fence_val = pending_fence_value_;
            have_pending_ = false;
        }
        if (slot < 0) continue;

        const uint32_t game_gpu = game_gpu_10us_.load(std::memory_order_relaxed);
        if (is_zc) {
            if (fence_val == 0) {
                blitter_->wait_target_fence(targets_[slot]);
            }
            if (!publish_running_) break;
            publisher_->publish_zero_copy(static_cast<uint32_t>(slot), frame, pose, submit_us, fence_val, game_gpu);
            published_++;
            continue;
        }

        blitter_->wait_target_fence(targets_[slot]);
        if (!publish_running_) break;
        if (targets_[slot].staging_mapped != nullptr) {
            // Stage out of GPU/WC mapped memory before opening the SHM seqlock so
            // header->sequence never stays odd across a slow PCIe read.
            const size_t copy_bytes = static_cast<size_t>(targets_[slot].stride) * eye_height_;
            if (publish_scratch_.size() != copy_bytes) publish_scratch_.resize(copy_bytes);
            std::memcpy(publish_scratch_.data(), targets_[slot].staging_mapped, copy_bytes);
            publisher_->publish_bgra(
                publish_scratch_.data(),
                targets_[slot].stride,
                frame, pose, submit_us, game_gpu);
            published_++;
        }
    }
    fallback_busy_.store(false, std::memory_order_release);
}

void DirectMode::start_publish_thread() {
    publish_running_ = true;
    publish_thread_ = std::thread([this] { publish_loop(); });
}

void DirectMode::stop_publish_thread() {
    stop_target_socket();
    {
        std::lock_guard<std::mutex> lock(publish_mutex_);
        publish_running_ = false;
    }
    publish_cv_.notify_all();
    if (publish_thread_.joinable()) publish_thread_.join();
    for (auto& kv : opened_handles_) blitter_->destroy_imported_image(kv.second);
    opened_handles_.clear();
    for (int i = 0; i < kTargets; ++i) blitter_->destroy_target(targets_[i]);
}

void DirectMode::GetFrameTiming(vr::DriverDirectMode_FrameTiming* timing) {
    if (timing != nullptr) {
        timing->m_nNumFramePresents = 1;
        timing->m_nReprojectionFlags = 0;
    }
}

void DirectMode::start_target_socket() {
    if (socket_running_.load()) return;
    socket_path_ = runtime_socket_path();
    ::unlink(socket_path_.c_str());

    listen_fd_ = ::socket(AF_UNIX, SOCK_STREAM, 0);
    if (listen_fd_ < 0) return;

    sockaddr_un addr{};
    addr.sun_family = AF_UNIX;
    if (socket_path_.size() >= sizeof(addr.sun_path)) {
        ::close(listen_fd_);
        listen_fd_ = -1;
        return;
    }
    std::strncpy(addr.sun_path, socket_path_.c_str(), sizeof(addr.sun_path) - 1);
    if (::bind(listen_fd_, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) != 0 ||
        ::listen(listen_fd_, 4) != 0) {
        ::close(listen_fd_);
        listen_fd_ = -1;
        ::unlink(socket_path_.c_str());
        return;
    }
    ::chmod(socket_path_.c_str(), 0600);
    socket_running_.store(true);
    socket_thread_ = std::thread([this] { target_socket_loop(); });
    log("vr-targets socket listening: " + socket_path_);
}

void DirectMode::stop_target_socket() {
    socket_running_.store(false);
    if (listen_fd_ >= 0) {
        ::shutdown(listen_fd_, SHUT_RDWR);
        ::close(listen_fd_);
        listen_fd_ = -1;
    }
    if (socket_thread_.joinable()) socket_thread_.join();
    if (!socket_path_.empty()) {
        ::unlink(socket_path_.c_str());
        socket_path_.clear();
    }
}

void DirectMode::target_socket_loop() {
    std::vector<int> active_clients;
    auto drop_client = [&](size_t idx) {
        if (active_clients[idx] >= 0) ::close(active_clients[idx]);
        active_clients.erase(active_clients.begin() + static_cast<ptrdiff_t>(idx));
        zero_copy_clients_.store(static_cast<int>(active_clients.size()), std::memory_order_relaxed);
    };

    while (socket_running_.load()) {
        std::vector<pollfd> pfds;
        pfds.push_back({listen_fd_, POLLIN, 0});
        for (int cfd : active_clients) pfds.push_back({cfd, POLLIN | POLLHUP | POLLERR, 0});

        const int rc = ::poll(pfds.data(), static_cast<nfds_t>(pfds.size()), 100);
        if (rc <= 0) continue;

        for (size_t i = active_clients.size(); i > 0; --i) {
            const short rev = pfds[i].revents;
            if ((rev & (POLLHUP | POLLERR)) != 0) {
                drop_client(i - 1);
            } else if ((rev & POLLIN) != 0) {
                uint8_t byte = 0;
                const ssize_t n = ::recv(active_clients[i - 1], &byte, 1, MSG_DONTWAIT);
                if (n <= 0 || byte == 0) {
                    drop_client(i - 1);
                }
            }
        }

        if ((pfds[0].revents & POLLIN) != 0) {
            const int cfd = ::accept(listen_fd_, nullptr, nullptr);
            if (cfd >= 0) {
                struct TargetHeader {
                    uint32_t magic;
                    uint32_t width;
                    uint32_t height;
                    uint32_t stride;
                    uint32_t format;
                    uint32_t count;
                } hdr{
                    0x54564C50u,
                    eye_width_ * 2,
                    eye_height_,
                    targets_[0].stride,
                    static_cast<uint32_t>(VK_FORMAT_B8G8R8A8_UNORM),
                    static_cast<uint32_t>(blitter_->supports_timeline_sem() ? 4 : 3),
                };
                int send_fds[4] = {
                    targets_[0].exported_fd,
                    targets_[1].exported_fd,
                    targets_[2].exported_fd,
                    blitter_->exported_semaphore_fd(),
                };
                const size_t fd_bytes = static_cast<size_t>(hdr.count) * sizeof(int);
                alignas(cmsghdr) uint8_t ctrl_buf[CMSG_SPACE(sizeof(int) * 4)]{};
                iovec iov{&hdr, sizeof(hdr)};
                msghdr msg{};
                msg.msg_iov = &iov;
                msg.msg_iovlen = 1;
                msg.msg_control = ctrl_buf;
                msg.msg_controllen = CMSG_SPACE(fd_bytes);
                cmsghdr* cmsg = CMSG_FIRSTHDR(&msg);
                cmsg->cmsg_level = SOL_SOCKET;
                cmsg->cmsg_type = SCM_RIGHTS;
                cmsg->cmsg_len = CMSG_LEN(fd_bytes);
                std::memcpy(CMSG_DATA(cmsg), send_fds, fd_bytes);

                if (::sendmsg(cfd, &msg, MSG_NOSIGNAL) == static_cast<ssize_t>(sizeof(hdr))) {
                    pollfd ack_pfd{cfd, POLLIN, 0};
                    uint8_t ack = 0;
                    if (::poll(&ack_pfd, 1, 200) > 0 && ::recv(cfd, &ack, 1, 0) == 1 && ack == 1) {
                        active_clients.push_back(cfd);
                        zero_copy_clients_.store(static_cast<int>(active_clients.size()), std::memory_order_relaxed);
                        log("vr-targets client connected (zero-copy ON)");
                        continue;
                    }
                }
                ::close(cfd);
            }
        }
    }

    for (int cfd : active_clients) ::close(cfd);
    zero_copy_clients_.store(0, std::memory_order_relaxed);
}

} // namespace pyrolinkvr::bridge
