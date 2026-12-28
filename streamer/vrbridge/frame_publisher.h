#pragma once

#include "frame_channel.h"
#include "vr_log.h"
#include "vr_platform.h"

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <sstream>

namespace pyrolinkvr::bridge {

/// Cross-platform seqlock publisher writing side-by-side BGRA frames (CPU fallback) or
/// zero-copy GPU target slot indices into the PyrolinkVR frame shared memory channel.
class FramePublisher {
public:
    void set_adapter_luid(uint64_t luid, bool valid = true) {
        adapter_luid_ = luid;
        adapter_luid_valid_ = valid;
        uint8_t* base = mapping_.data();
        if (base != nullptr) {
            auto* header = reinterpret_cast<pyrolinkvr::FrameChannelHeader*>(base);
            header->adapter_luid = adapter_luid_;
            header->adapter_luid_valid = adapter_luid_valid_ ? 1u : 0u;
        }
    }

    bool open(uint32_t width, uint32_t height) {
        width_ = width;
        height_ = height;
        stride_ = pyrolinkvr::FrameChannelStride(width);
        const uint64_t bytes = pyrolinkvr::FrameChannelBytes(width, height);
        if (!mapping_.create_or_open(pyrolinkvr::kFrameChannelName, static_cast<size_t>(bytes))) {
            log("create_or_open(frame) failed");
            return false;
        }
        uint8_t* base = mapping_.data();
        auto* header = reinterpret_cast<pyrolinkvr::FrameChannelHeader*>(base);
        std::memset(base, 0, static_cast<size_t>(bytes));
        header->magic = pyrolinkvr::kFrameChannelMagic;
        header->version = pyrolinkvr::kFrameChannelVersion;
        header->width = width;
        header->height = height;
        header->stride = stride_;
        header->frame_index = 0;
        header->sequence = 0;
        header->adapter_luid = adapter_luid_;
        header->adapter_luid_valid = adapter_luid_valid_ ? 1u : 0u;
        if (!ready_event_.is_open()) {
            ready_event_.open(pyrolinkvr::kFrameChannelEventName, /*owner=*/true);
        }
        return true;
    }

    void publish_bgra(const uint8_t* src, uint32_t src_row_pitch,
                      uint64_t frame_index, uint64_t pose_id, uint64_t submit_time_us = 0,
                      uint32_t game_gpu_10us = UINT32_MAX, bool is_duplicate = false,
                      uint32_t active_game_eye_w = 0, uint32_t active_game_eye_h = 0,
                      bool full_rate_presents = false) {
        uint8_t* base = mapping_.data();
        if (base == nullptr || src == nullptr) return;

        auto* header = reinterpret_cast<pyrolinkvr::FrameChannelHeader*>(base);
        uint8_t* pixels = base + pyrolinkvr::kFrameChannelHeaderSize;

        const uint64_t sequence = header->sequence;
        const uint64_t write_seq = (sequence & 1ull) == 0ull ? (sequence + 1ull) : (sequence + 2ull);
        header->sequence = write_seq;
        memory_barrier();

        header->frame_index = frame_index;
        header->pose_id = pose_id;
        header->submit_time_us = submit_time_us;
        header->render_time_us = now_us();
        header->active_game_eye_width = active_game_eye_w;
        header->active_game_eye_height = active_game_eye_h;
        header->adapter_luid = adapter_luid_;
        header->adapter_luid_valid = adapter_luid_valid_ ? 1u : 0u;

        const uint32_t row_bytes = width_ * 4;
        if (src_row_pitch == stride_) {
            std::memcpy(pixels, src, static_cast<size_t>(row_bytes) * height_);
        } else {
            for (uint32_t y = 0; y < height_; ++y) {
                std::memcpy(pixels + static_cast<uint64_t>(y) * stride_,
                            src + static_cast<uint64_t>(y) * src_row_pitch,
                            row_bytes);
            }
        }

        if (frame_index == 1 || frame_index == 100 || frame_index == 1000) {
            const uint32_t centres[2] = {width_ / 4, (width_ * 3) / 4};
            const uint32_t mid_y = height_ / 2;
            std::ostringstream text;
            text << "published frame " << frame_index << " pose " << pose_id << " centre BGRA:";
            for (int eye = 0; eye < 2; ++eye) {
                const uint8_t* p = pixels + static_cast<uint64_t>(mid_y) * stride_ +
                                   static_cast<uint64_t>(centres[eye]) * 4;
                text << " eye" << eye << "(" << int(p[2]) << "," << int(p[1]) << "," << int(p[0]) << ")";
            }
            log(text.str());
        }

        memory_barrier();
        uint32_t flags = is_duplicate ? pyrolinkvr::kFrameFlagDuplicate : 0u;
        if (full_rate_presents) {
            flags |= pyrolinkvr::kFrameFlagFullRatePresents;
        }
        if (game_gpu_10us != UINT32_MAX) {
            const uint32_t clamped = (std::min)(game_gpu_10us, 0xFFFFu);
            flags |= pyrolinkvr::kFrameFlagGameGpuValid | (clamped << pyrolinkvr::kFrameGameGpuShift);
        }
        header->reserved0 = flags;
        header->sequence = write_seq + 1ull;
        ready_event_.signal();
    }

    void publish_zero_copy(uint32_t slot, uint64_t frame_index, uint64_t pose_id,
                           uint64_t submit_time_us = 0, uint64_t fence_value = 0,
                           uint32_t game_gpu_10us = UINT32_MAX, bool is_duplicate = false,
                           uint32_t active_game_eye_w = 0, uint32_t active_game_eye_h = 0,
                           bool full_rate_presents = false) {
        uint8_t* base = mapping_.data();
        if (base == nullptr) return;
        auto* header = reinterpret_cast<pyrolinkvr::FrameChannelHeader*>(base);
        const uint64_t sequence = header->sequence;
        const uint64_t write_seq = (sequence & 1ull) == 0ull ? (sequence + 1ull) : (sequence + 2ull);
        header->sequence = write_seq;
        memory_barrier();

        uint32_t flags = pyrolinkvr::kFrameFlagZeroCopy | (slot & pyrolinkvr::kFrameTargetMask);
        if (is_duplicate) {
            flags |= pyrolinkvr::kFrameFlagDuplicate;
        }
        if (full_rate_presents) {
            flags |= pyrolinkvr::kFrameFlagFullRatePresents;
        }
        if (fence_value != 0) {
            flags |= pyrolinkvr::kFrameFlagFenceSync;
            std::memcpy(base + pyrolinkvr::kFrameChannelHeaderSize, &fence_value, sizeof(fence_value));
        }
        if (game_gpu_10us != UINT32_MAX) {
            const uint32_t clamped = (std::min)(game_gpu_10us, 0xFFFFu);
            flags |= pyrolinkvr::kFrameFlagGameGpuValid | (clamped << pyrolinkvr::kFrameGameGpuShift);
        }
        header->reserved0 = flags;
        header->frame_index = frame_index;
        header->pose_id = pose_id;
        header->submit_time_us = submit_time_us;
        header->render_time_us = now_us();
        header->active_game_eye_width = active_game_eye_w;
        header->active_game_eye_height = active_game_eye_h;
        header->adapter_luid = adapter_luid_;
        header->adapter_luid_valid = adapter_luid_valid_ ? 1u : 0u;

        memory_barrier();
        header->sequence = write_seq + 1ull;
        ready_event_.signal();
    }

    void close() {
        ready_event_.close();
        mapping_.close();
    }

#ifdef _WIN32
    template <typename D3DContext, typename D3DTexture>
    void publish(D3DContext* context, D3DTexture* staging,
                 uint64_t frame_index, uint64_t pose_id, uint64_t submit_time_us = 0,
                 uint32_t game_gpu_10us = UINT32_MAX, bool is_duplicate = false,
                 uint32_t active_game_eye_w = 0, uint32_t active_game_eye_h = 0,
                 bool full_rate_presents = false) {
        if (mapping_.data() == nullptr || context == nullptr || staging == nullptr) return;
        D3D11_MAPPED_SUBRESOURCE mapped = {};
        if (FAILED(context->Map(staging, 0, D3D11_MAP_READ, 0, &mapped))) return;
        publish_bgra(static_cast<const uint8_t*>(mapped.pData), mapped.RowPitch,
                     frame_index, pose_id, submit_time_us, game_gpu_10us, is_duplicate,
                     active_game_eye_w, active_game_eye_h, full_rate_presents);
        context->Unmap(staging, 0);
    }
#endif

private:
    SharedMemoryRegion mapping_;
    NamedWakeEvent ready_event_;
    uint32_t width_ = 0, height_ = 0, stride_ = 0;
    uint64_t adapter_luid_ = 0;
    bool adapter_luid_valid_ = false;
};

} // namespace pyrolinkvr::bridge
