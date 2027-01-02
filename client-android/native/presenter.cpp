// GPU present path implementation. See presenter.h for the design rationale.
#include "presenter.h"
#include "clock.h"
#include "log.h"

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <vector>

namespace pyrolinkvr {
namespace {

#include "shaders/spv_data.inc"

constexpr const char* kTag = "Presenter";

uint32_t FindMemoryType(VkPhysicalDevice phys, uint32_t type_bits, VkMemoryPropertyFlags props) {
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(phys, &mp);
    for (uint32_t i = 0; i < mp.memoryTypeCount; i++) {
        if ((type_bits & (1u << i)) && (mp.memoryTypes[i].propertyFlags & props) == props) return i;
    }
    return UINT32_MAX;
}

VkImageLayout DecodeLayout(bool fragment_path) {
    // The pyrowave_image_view contract: the fragment path writes colour, so the planes must
    // be in COLOR_ATTACHMENT_OPTIMAL while decoding; the compute path writes storage and
    // uses GENERAL. Pyrowave does no transitions of its own on the GPU buffer path.
    return fragment_path ? VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL : VK_IMAGE_LAYOUT_GENERAL;
}

VkShaderModule MakeShaderModule(VkDevice device, const uint32_t* code, size_t size_bytes) {
    VkShaderModuleCreateInfo ci{VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO};
    // spv_data.inc defines k*SpvSize = sizeof(k*Spv), which is already in bytes.
    ci.codeSize = size_bytes;
    ci.pCode = code;
    VkShaderModule module = VK_NULL_HANDLE;
    if (vkCreateShaderModule(device, &ci, nullptr, &module) != VK_SUCCESS) return VK_NULL_HANDLE;
    return module;
}

} // namespace

bool Presenter::DeviceSupportsDualChroma(VkPhysicalDevice physical) {
    if (physical == VK_NULL_HANDLE) return false;
    VkFormatProperties fp{};
    vkGetPhysicalDeviceFormatProperties(physical, VK_FORMAT_R8G8_UNORM, &fp);
    constexpr VkFormatFeatureFlags required =
        VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT |
        VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT |
        VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT;
    return (fp.optimalTilingFeatures & required) == required;
}

bool Presenter::Init(VkInstance instance, VkPhysicalDevice physical, VkDevice device,
                     uint32_t queue_family, VkQueue queue, VkFormat swapchain_format,
                     uint32_t canvas_width, uint32_t canvas_height, bool fragment_path,
                     std::string& error) {
    physical_ = physical;
    device_ = device;
    queue_family_ = queue_family;
    queue_ = queue;
    format_ = swapchain_format;
    canvas_width_ = canvas_width;
    canvas_height_ = canvas_height;
    fragment_path_ = fragment_path;
    dual_chroma_supported_ = !fragment_path_ && DeviceSupportsDualChroma(physical_);
    for (int s = 0; s < kPlaneSlots; ++s) plane_layout_[s] = VK_IMAGE_LAYOUT_UNDEFINED;
    active_decode_slot_ = 0;
    active_periph_slot_ = 0;
    recording_plane_slot_ = 0;
    recording_periph_slot_ = 0;
    outer_clear_frames_[0] = outer_clear_frames_[1] = 4u;
    last_render_w_[0] = last_render_w_[1] = 0u;
    last_render_h_[0] = last_render_h_[1] = 0u;
    mv_layout_inited_ = false;
    for (int i = 0; i < kFlightSlots; i++) slot_sampled_[i] = -1;
    if (direct_fdm_ && (foveation_fdm_ || layout_ != Layout::Foveated)) {
        direct_fdm_ = false;
    }
    LogSetStage("PresenterInit:CreatePlanes");
    LogFlush();
    if (!CreatePlanes(error)) return false;
    if (direct_fdm_) {
        std::string fdm_err;
        if (!CreateDirectFdm(fdm_err)) {
            CLOG("presenter: direct FDM disabled (%s)", fdm_err.c_str());
            direct_fdm_ = false;
        }
    }
    CLOG("presenter: canvas %ux%u, render fmt %d, %s path, dual_rg8=%s, fdm=%s, direct_fdm=%s, optflow=%s",
         canvas_width_, canvas_height_, (int)format_, fragment_path_ ? "fragment" : "compute",
         dual_chroma_supported_ ? "yes" : "no", foveation_fdm_ ? "yes" : "no",
         direct_fdm_ ? "yes" : "no", optical_flow_enabled_ ? "yes" : "no");
    LogSetStage("PresenterInit:PipelineCache");
    LogFlush();
    VkPipelineCacheCreateInfo pcci{VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO};
    if (vkCreatePipelineCache(device_, &pcci, nullptr, &pipeline_cache_) != VK_SUCCESS) {
        pipeline_cache_ = VK_NULL_HANDLE;
    }
    LogSetStage("PresenterInit:CreateRenderPass");
    LogFlush();
    if (!CreateRenderPass(error)) return false;
    LogSetStage("PresenterInit:CreatePipeline");
    LogFlush();
    if (!CreatePipeline(error)) return false;
    LogSetStage("PresenterInit:CreateHud");
    LogFlush();
    if (!CreateHud(error)) { CLOG("presenter: HUD init skipped (%s)", error.c_str()); error.clear(); }
    LogSetStage("PresenterInit:CmdPools");
    LogFlush();

    VkCommandPoolCreateInfo pci{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    pci.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
    pci.queueFamilyIndex = queue_family_;
    if (vkCreateCommandPool(device_, &pci, nullptr, &cmd_pool_) != VK_SUCCESS) {
        error = "presenter: vkCreateCommandPool failed"; return false;
    }
    // Clear freshly allocated decode planes to neutral black (Y=0.0, chroma=0.5) so
    // an unwritten YCoCg/YCbCr plane never flashes solid blue (Co=0, Cg=0 -> B=1.0).
    ClearDecodePlanesNeutral(0, view_count_);
    VkCommandBufferAllocateInfo cbi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
    cbi.commandPool = cmd_pool_;
    cbi.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    cbi.commandBufferCount = kFlightSlots;
    if (vkAllocateCommandBuffers(device_, &cbi, cmd_buffers_) != VK_SUCCESS) {
        error = "presenter: vkAllocateCommandBuffers failed"; return false;
    }
    cmd_ = cmd_buffers_[0];

    VkFenceCreateInfo fci{VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    for (auto& f : fences_) {
        if (vkCreateFence(device_, &fci, nullptr, &f) != VK_SUCCESS) {
            error = "presenter: vkCreateFence failed"; return false;
        }
    }
    fence_ = fences_[0];

    if (vkCreateCommandPool(device_, &pci, nullptr, &decode_cmd_pool_) != VK_SUCCESS) {
        error = "presenter: decode vkCreateCommandPool failed"; return false;
    }
    VkCommandBufferAllocateInfo dcbi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
    dcbi.commandPool = decode_cmd_pool_;
    dcbi.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    dcbi.commandBufferCount = kDecodeSlots;
    if (vkAllocateCommandBuffers(device_, &dcbi, decode_cmds_) != VK_SUCCESS) {
        error = "presenter: decode vkAllocateCommandBuffers failed"; return false;
    }
    for (int i = 0; i < kDecodeSlots; ++i) {
        if (vkCreateFence(device_, &fci, nullptr, &decode_fences_[i]) != VK_SUCCESS) {
            error = "presenter: decode vkCreateFence failed"; return false;
        }
        decode_fence_in_flight_[i] = false;
        decode_slot_timed_[i] = false;
        decode_slot_frame_[i] = UINT32_MAX;
        decode_slot_final_[i] = true;
        decode_slot_submit_ms_[i] = 0.0;
    }
    decode_timing_tracker_.Reset();
    decode_slot_ = 0;
    decode_recording_ = false;
    decode_recording_plane_slot_ = 0;

    wait_semaphores_fn_ = reinterpret_cast<PFN_vkWaitSemaphores>(
        vkGetDeviceProcAddr(device_, "vkWaitSemaphores"));
    if (!wait_semaphores_fn_) {
        // Vulkan 1.1 devices (e.g., Quest Pro Adreno 650) expose timeline semaphore wait via KHR.
        wait_semaphores_fn_ = reinterpret_cast<PFN_vkWaitSemaphores>(
            vkGetDeviceProcAddr(device_, "vkWaitSemaphoresKHR"));
    }
    if (wait_semaphores_fn_) {
        VkSemaphoreTypeCreateInfo tci{VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO};
        tci.semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE;
        tci.initialValue = 0;
        VkSemaphoreCreateInfo sci_sem{VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO};
        sci_sem.pNext = &tci;
        if (vkCreateSemaphore(device_, &sci_sem, nullptr, &draw_timeline_sem_) != VK_SUCCESS) {
            draw_timeline_sem_ = VK_NULL_HANDLE;
        }
    }
    CLOG("presenter: decode worker sync=%s",
         draw_timeline_sem_ != VK_NULL_HANDLE ? "timeline_semaphore" : "fence_cv_fallback");
    {
        std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
        draw_wait_abort_ = false;
        next_draw_seq_ = 1;
        completed_draw_seq_ = 0;
        for (int i = 0; i < kFlightSlots; ++i) ring_slot_seq_[i] = 0;
        for (int i = 0; i < kPlaneSlots; ++i) slot_last_draw_seq_[i] = 0;
    }
    for (int i = 0; i < kPlaneSlots; ++i) plane_last_decode_slot_[i] = -1;
    gpu_decode_latency_ms_.store(0.0, std::memory_order_relaxed);
    gpu_decode_busy_ms_.store(0.0, std::memory_order_relaxed);
    external_decode_ema_ms_.store(0.0, std::memory_order_relaxed);
    hybrid_post_decode_ema_ms_.store(0.0, std::memory_order_relaxed);
    decode_timing_tracker_.Reset();
    gpu_draw_ms_ = 0.0;

    // GPU timestamps, so decode and draw are attributed to the stage that used the GPU
    // rather than to whichever stage happened to block on the fence. Optional: a device
    // without a valid timestamp period simply reports zero and the wall-clock numbers stand.
    VkPhysicalDeviceProperties dev_props{};
    vkGetPhysicalDeviceProperties(physical_, &dev_props);
    uint32_t prop_count = 0;
    vkGetPhysicalDeviceQueueFamilyProperties(physical_, &prop_count, nullptr);
    std::vector<VkQueueFamilyProperties> props(prop_count);
    if (prop_count > 0) {
        vkGetPhysicalDeviceQueueFamilyProperties(physical_, &prop_count, props.data());
    }
    if (queue_family_ < prop_count) {
        timestamp_period_ = dev_props.limits.timestampPeriod;
        if (timestamp_period_ > 0.0f &&
            (props[queue_family_].timestampValidBits >= 32)) {
            VkQueryPoolCreateInfo qci{VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO};
            qci.queryType = VK_QUERY_TYPE_TIMESTAMP;
            qci.queryCount = 3 * kFlightSlots;
            if (vkCreateQueryPool(device_, &qci, nullptr, &query_pool_) == VK_SUCCESS) {
                VkQueryPoolCreateInfo dqci{VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO};
                dqci.queryType = VK_QUERY_TYPE_TIMESTAMP;
                dqci.queryCount = 2 * kDecodeSlots;
                if (vkCreateQueryPool(device_, &dqci, nullptr, &decode_query_pool_) != VK_SUCCESS) {
                    decode_query_pool_ = VK_NULL_HANDLE;
                }
                timestamps_ok_ = true;
                CLOG("presenter: GPU timestamps on (period %.1f ns)", timestamp_period_);
            }
        }
    }
    if (!timestamps_ok_) CLOG("presenter: GPU timestamps unavailable; GPU stages will read 0");
    return true;
}

void Presenter::WriteDecodeStart(VkCommandBuffer cmd, int start_view, int view_count) {
    (void)start_view;
    (void)view_count;
    if (IsDecodeCmd(cmd)) {
        if (!decode_recording_timed_) return;
        decode_slot_timed_[decode_slot_] = true;
        if (timestamps_ok_ && decode_query_pool_ != VK_NULL_HANDLE) {
            // Use COMPUTE_SHADER_BIT so any GPU-side timeline semaphore wait on draw_timeline_sem_
            // completes before the start timestamp is captured (prevents draw wait inflating gpu_decode_busy_ms).
            vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, decode_query_pool_, decode_slot_ * 2);
        }
        return;
    }
    slot_decoded_[current_] = true;
    timing_decode_ = true;
    if (!timestamps_ok_) return;
    vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, query_pool_, current_ * 3);
}

void Presenter::WriteDecodeEnd(VkCommandBuffer cmd) {
    if (IsDecodeCmd(cmd)) {
        if (!decode_recording_timed_) return;
        if (timestamps_ok_ && decode_query_pool_ != VK_NULL_HANDLE) {
            vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, decode_query_pool_, decode_slot_ * 2 + 1);
        }
        return;
    }
    if (!timestamps_ok_) return;
    vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, query_pool_, current_ * 3 + 1);
}

void Presenter::WriteDrawStart(VkCommandBuffer cmd) {
    if (!timestamps_ok_ || slot_decoded_[current_]) return;
    vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, query_pool_, current_ * 3 + 1);
}

void Presenter::WriteDrawEnd(VkCommandBuffer cmd) {
    slot_drew_[current_] = true;
    if (!timestamps_ok_) return;
    vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, query_pool_, current_ * 3 + 2);
}

void Presenter::ReadTimestamps(int slot) {
    if (!timestamps_ok_) return;
    // The fence for `slot` has already signalled, so never use VK_QUERY_RESULT_WAIT_BIT.
    if (!slot_decoded_[slot]) {
        if (!slot_drew_[slot]) return;
        uint64_t draw_ts[2] = {0, 0};
        if (vkGetQueryPoolResults(device_, query_pool_, slot * 3 + 1, 2, sizeof(draw_ts), draw_ts,
                                  sizeof(uint64_t), VK_QUERY_RESULT_64_BIT) == VK_SUCCESS &&
            draw_ts[1] > draw_ts[0]) {
            gpu_draw_ms_ = double(draw_ts[1] - draw_ts[0]) * double(timestamp_period_) / 1e6;
        }
        return;
    }
    uint64_t ts[3] = {0, 0, 0};
    const uint32_t query_count = slot_drew_[slot] ? 3u : 2u;
    const VkResult r = vkGetQueryPoolResults(
        device_, query_pool_, slot * 3, query_count, sizeof(uint64_t) * query_count, ts, sizeof(uint64_t),
        VK_QUERY_RESULT_64_BIT);
    if (r != VK_SUCCESS) {
        if (!logged_query_fail_) {
            logged_query_fail_ = true;
            CLOG("presenter: vkGetQueryPoolResults failed (%d); GPU stage timings unavailable", (int)r);
        }
        return;
    }
    const double ns_per_tick = double(timestamp_period_);
    const double inline_dec_ms = (ts[1] > ts[0]) ? (double(ts[1] - ts[0]) * ns_per_tick / 1e6) : 0.0;
    gpu_decode_latency_ms_.store(inline_dec_ms, std::memory_order_relaxed);
    gpu_decode_busy_ms_.store(inline_dec_ms, std::memory_order_relaxed);
    if (slot_drew_[slot] && ts[2] > ts[1]) gpu_draw_ms_ = double(ts[2] - ts[1]) * ns_per_tick / 1e6;
}

void Presenter::ReportExternalDecodeMs(double decode_ms) {
    if (!std::isfinite(decode_ms) || decode_ms <= 0.0) return;
    const double clamped = std::clamp(decode_ms, 0.05, 50.0);
    const double prev = external_decode_ema_ms_.load(std::memory_order_relaxed);
    const double next = (prev > 0.0) ? (prev * 0.75 + clamped * 0.25) : clamped;
    external_decode_ema_ms_.store(next, std::memory_order_relaxed);
    // In Hybrid mode View 0 HEVC is early-pushed while Focus packets arrive over Wi-Fi;
    // keep gpu_decode_latency_ms_ driven by true post-arrival decode latency once sampled.
    if (!hybrid_periph_stereo_ ||
        hybrid_post_decode_ema_ms_.load(std::memory_order_relaxed) <= 0.0) {
        gpu_decode_latency_ms_.store(next, std::memory_order_relaxed);
    }
}

void Presenter::ReportHybridPostArrivalDecodeMs(double post_arrival_ms) {
    if (!std::isfinite(post_arrival_ms) || post_arrival_ms <= 0.0) return;
    const double clamped = std::clamp(post_arrival_ms, 0.05, 50.0);
    const double prev = hybrid_post_decode_ema_ms_.load(std::memory_order_relaxed);
    const double next = (prev > 0.0) ? (prev * 0.75 + clamped * 0.25) : clamped;
    hybrid_post_decode_ema_ms_.store(next, std::memory_order_relaxed);
    const double busy = gpu_decode_busy_ms_.load(std::memory_order_relaxed);
    gpu_decode_latency_ms_.store(std::max(next, busy), std::memory_order_relaxed);
}

void Presenter::ReadDecodeTimestamps(int dslot) {
    if (!timestamps_ok_ || dslot < 0 || dslot >= kDecodeSlots || !decode_slot_timed_[dslot] ||
        decode_query_pool_ == VK_NULL_HANDLE) {
        return;
    }
    // Pure single-warped Direct 1-pass AHB->Eye records only a pipeline barrier in the decode
    // command buffer; in Hybrid mode Views 2 & 3 still run PyroWave Focus compute on Adreno,
    // so keep measuring gpu_decode_busy_ms_ whenever !single_warped_stereo_.
    if (single_warped_stereo_ && direct_ahb_active()) {
        gpu_decode_busy_ms_.store(0.0, std::memory_order_relaxed);
        return;
    }
    uint64_t ts[2] = {0, 0};
    const VkResult r = vkGetQueryPoolResults(
        device_, decode_query_pool_, dslot * 2, 2, sizeof(ts), ts, sizeof(uint64_t), VK_QUERY_RESULT_64_BIT);
    if (r == VK_SUCCESS && ts[1] > ts[0]) {
        FrameDecodeTimings timings{};
        if (decode_timing_tracker_.RecordSample(
                decode_slot_frame_[dslot], ts[0], ts[1], decode_slot_submit_ms_[dslot],
                decode_slot_final_[dslot], double(timestamp_period_), timings)) {
            gpu_decode_busy_ms_.store(timings.busy_ms, std::memory_order_relaxed);
            // In Hybrid mode report critical-path post-arrival decode latency:
            // max(post-arrival MediaCodec wait EMA, Adreno PyroWave Focus GPU busy).
            // In pure single-warped HW mode preserve total VPU decode time from ReportExternalDecodeMs().
            const double hybrid_post = hybrid_periph_stereo_
                ? hybrid_post_decode_ema_ms_.load(std::memory_order_relaxed)
                : 0.0;
            if (hybrid_post > 0.0) {
                gpu_decode_latency_ms_.store(std::max(hybrid_post, timings.busy_ms), std::memory_order_relaxed);
            } else if (external_decode_ema_ms_.load(std::memory_order_relaxed) <= 0.0) {
                gpu_decode_latency_ms_.store(timings.latency_ms, std::memory_order_relaxed);
            }
        }
    }
}

bool Presenter::CreatePlanes(std::string& error) {
    view_count_ = (layout_ == Layout::Foveated) ? 4 : 1;
    const VkImageUsageFlags usage = VK_IMAGE_USAGE_SAMPLED_BIT |
        VK_IMAGE_USAGE_TRANSFER_DST_BIT |
        (fragment_path_ ? VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT : VK_IMAGE_USAGE_STORAGE_BIT);

    VkSamplerCreateInfo sci{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
    sci.magFilter = VK_FILTER_LINEAR;
    sci.minFilter = VK_FILTER_LINEAR;
    sci.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
    sci.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.maxLod = 0.0f;
    if (vkCreateSampler(device_, &sci, nullptr, &sampler_) != VK_SUCCESS) {
        error = "presenter: vkCreateSampler failed"; return false;
    }

    for (int v = 0; v < view_count_; v++) {
        uint32_t vw = canvas_width_;
        uint32_t vh = canvas_height_;
        if (layout_ == Layout::Foveated) {
            if (init_hybrid_periph_ && v == 1) {
                // Hybrid mode never uses View 1 (View 0 carries packed stereo HEVC); keep a tiny
                // placeholder so descriptor bindings stay valid without wasting ~18 MB of VRAM.
                vw = 64u;
                vh = 64u;
            } else {
                vw = (v < 2) ? periph_w_ : focus_w_;
                vh = (v < 2) ? periph_h_ : focus_h_;
            }
        }
        for (int s = 0; s < kPlaneSlots; s++) {
            if (!CreateViewPlanes(s, v, vw, vh, usage, error)) return false;
        }
        const bool view_444 = chroma444_ && (layout_ != Layout::Foveated || v >= 2);
        const bool view_cdf97 = focus_cdf97_ && layout_ == Layout::Foveated && v >= 2;
        const bool dual = dual_chroma_supported_ && !fragment_path_ && !view_444 && !view_cdf97;
        const uint32_t cw = view_444 ? vw : (vw / 2);
        const uint32_t ch = view_444 ? vh : (vh / 2);
        CLOG("presenter: view %d planes %ux%u + %s (%ux%u x%d slots), decode layout %d",
             v, vw, vh, dual ? "RG8 dual" : "2xR8", cw, ch,
             kPlaneSlots, (int)DecodeLayout(fragment_path_));
    }
    if (layout_ == Layout::Foveated && init_hybrid_periph_) {
        hybrid_periph_stereo_ = true;
        hybrid_periph_w_ = periph_w_;
        hybrid_periph_h_ = periph_h_;
    }
    return true;
}

bool Presenter::CreateViewPlanes(int s, int v, uint32_t vw, uint32_t vh, VkImageUsageFlags usage, std::string& error) {
    const bool view_444 = chroma444_ && (layout_ != Layout::Foveated || v >= 2);
    const bool view_cdf97 = focus_cdf97_ && layout_ == Layout::Foveated && v >= 2;
    const bool dual = dual_chroma_supported_ && !fragment_path_ && !view_444 && !view_cdf97;
    const uint32_t cw = view_444 ? vw : (vw / 2);
    const uint32_t ch = view_444 ? vh : (vh / 2);
    const uint32_t widths[3] = {vw, cw, cw};
    const uint32_t heights[3] = {vh, ch, ch};

    for (int i = 0; i < 3; i++) {
        Plane& p = view_planes_[s][v][i];
        if (dual && i == 2) {
            p = {};
            view_buffers_[s][v].planes[i] = {};
            continue;
        }
        const VkFormat plane_fmt = (dual && i == 1) ? VK_FORMAT_R8G8_UNORM : VK_FORMAT_R8_UNORM;
        p.width = widths[i];
        p.height = heights[i];

        VkImageCreateInfo ici{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
        ici.imageType = VK_IMAGE_TYPE_2D;
        ici.format = plane_fmt;
        ici.extent = {p.width, p.height, 1};
        ici.mipLevels = 1;
        ici.arrayLayers = 1;
        ici.samples = VK_SAMPLE_COUNT_1_BIT;
        ici.tiling = VK_IMAGE_TILING_OPTIMAL;
        ici.usage = usage;
        ici.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        if (vkCreateImage(device_, &ici, nullptr, &p.image) != VK_SUCCESS) {
            error = "presenter: vkCreateImage failed for slot " + std::to_string(s) +
                    " view " + std::to_string(v) + " plane " + std::to_string(i);
            return false;
        }

        VkMemoryRequirements mr;
        vkGetImageMemoryRequirements(device_, p.image, &mr);
        const uint32_t type = FindMemoryType(physical_, mr.memoryTypeBits,
                                             VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        if (type == UINT32_MAX) { error = "presenter: no device-local memory for planes"; return false; }

        VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
        mai.allocationSize = mr.size;
        mai.memoryTypeIndex = type;
        if (vkAllocateMemory(device_, &mai, nullptr, &p.memory) != VK_SUCCESS) {
            error = "presenter: vkAllocateMemory failed for slot " + std::to_string(s) +
                    " view " + std::to_string(v) + " plane " + std::to_string(i);
            return false;
        }
        vkBindImageMemory(device_, p.image, p.memory, 0);

        VkImageViewCreateInfo vci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        vci.image = p.image;
        vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vci.format = plane_fmt;
        vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        if (vkCreateImageView(device_, &vci, nullptr, &p.view) != VK_SUCCESS) {
            error = "presenter: vkCreateImageView failed for slot " + std::to_string(s) +
                    " view " + std::to_string(v) + " plane " + std::to_string(i);
            return false;
        }

        view_buffers_[s][v].planes[i].image = p.image;
        view_buffers_[s][v].planes[i].width = p.width;
        view_buffers_[s][v].planes[i].height = p.height;
        view_buffers_[s][v].planes[i].image_format = plane_fmt;
        view_buffers_[s][v].planes[i].view_format = plane_fmt;
        view_buffers_[s][v].planes[i].mip_level = 0;
        view_buffers_[s][v].planes[i].layer = 0;
        view_buffers_[s][v].planes[i].aspect = VK_IMAGE_ASPECT_COLOR_BIT;
        view_buffers_[s][v].planes[i].swizzle = VK_COMPONENT_SWIZZLE_IDENTITY;
        view_buffers_[s][v].planes[i].layout = DecodeLayout(fragment_path_);
    }
    return true;
}

void Presenter::DestroyViewPlanes(int s, int v) {
    DestroyYuvStaging(s, v);
    for (int i = 0; i < 3; i++) {
        Plane& p = view_planes_[s][v][i];
        if (p.view != VK_NULL_HANDLE) { vkDestroyImageView(device_, p.view, nullptr); p.view = VK_NULL_HANDLE; }
        if (p.image != VK_NULL_HANDLE) { vkDestroyImage(device_, p.image, nullptr); p.image = VK_NULL_HANDLE; }
        if (p.memory != VK_NULL_HANDLE) { vkFreeMemory(device_, p.memory, nullptr); p.memory = VK_NULL_HANDLE; }
        p.width = 0;
        p.height = 0;
    }
    view_buffers_[s][v] = {};
}

void Presenter::ClearDecodePlanesNeutral(int start_view, int view_count) {
    if (device_ == VK_NULL_HANDLE || queue_ == VK_NULL_HANDLE || cmd_pool_ == VK_NULL_HANDLE) return;
    const int begin_v = std::max(0, start_view);
    const int end_v = std::min(view_count_, begin_v + std::max(0, view_count));
    if (begin_v >= end_v) return;

    VkCommandBufferAllocateInfo ai{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
    ai.commandPool = cmd_pool_;
    ai.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    ai.commandBufferCount = 1;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    if (vkAllocateCommandBuffers(device_, &ai, &cmd) != VK_SUCCESS) {
        CLOG("presenter: ClearDecodePlanesNeutral alloc failed");
        return;
    }

    VkCommandBufferBeginInfo bi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    bi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    if (vkBeginCommandBuffer(cmd, &bi) != VK_SUCCESS) {
        vkFreeCommandBuffers(device_, cmd_pool_, 1, &cmd);
        return;
    }

    std::vector<VkImageMemoryBarrier> to_dst;
    std::vector<VkImageMemoryBarrier> to_read;
    to_dst.reserve(size_t(kPlaneSlots) * size_t(end_v - begin_v) * 3);
    to_read.reserve(size_t(kPlaneSlots) * size_t(end_v - begin_v) * 3);
    const VkImageSubresourceRange range{VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};

    for (int s = 0; s < kPlaneSlots; ++s) {
        for (int v = begin_v; v < end_v; ++v) {
            for (int i = 0; i < 3; ++i) {
                VkImage img = view_planes_[s][v][i].image;
                if (img == VK_NULL_HANDLE) continue;
                VkImageMemoryBarrier b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
                b.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
                b.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                b.srcAccessMask = 0;
                b.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
                b.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                b.image = img;
                b.subresourceRange = range;
                to_dst.push_back(b);

                VkImageMemoryBarrier r{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
                r.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                r.newLayout = VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL;
                r.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
                r.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
                r.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                r.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                r.image = img;
                r.subresourceRange = range;
                to_read.push_back(r);
            }
        }
    }

    if (!to_dst.empty()) {
        vkCmdPipelineBarrier(cmd,
                             VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                             VK_PIPELINE_STAGE_TRANSFER_BIT,
                             0, 0, nullptr, 0, nullptr,
                             static_cast<uint32_t>(to_dst.size()), to_dst.data());

        VkClearColorValue luma_black{};
        luma_black.float32[0] = 0.0f;
        luma_black.float32[1] = 0.0f;
        luma_black.float32[2] = 0.0f;
        luma_black.float32[3] = 0.0f;

        VkClearColorValue chroma_neutral{};
        chroma_neutral.float32[0] = 0.5f;
        chroma_neutral.float32[1] = 0.5f;
        chroma_neutral.float32[2] = 0.0f;
        chroma_neutral.float32[3] = 0.0f;

        for (int s = 0; s < kPlaneSlots; ++s) {
            for (int v = begin_v; v < end_v; ++v) {
                for (int i = 0; i < 3; ++i) {
                    VkImage img = view_planes_[s][v][i].image;
                    if (img == VK_NULL_HANDLE) continue;
                    const VkClearColorValue& val = (i == 0) ? luma_black : chroma_neutral;
                    vkCmdClearColorImage(cmd, img, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &val, 1, &range);
                }
            }
        }

        vkCmdPipelineBarrier(cmd,
                             VK_PIPELINE_STAGE_TRANSFER_BIT,
                             VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                             0, 0, nullptr, 0, nullptr,
                             static_cast<uint32_t>(to_read.size()), to_read.data());
    }

    if (vkEndCommandBuffer(cmd) == VK_SUCCESS) {
        VkSubmitInfo si{VK_STRUCTURE_TYPE_SUBMIT_INFO};
        si.commandBufferCount = 1;
        si.pCommandBuffers = &cmd;
        std::lock_guard<std::mutex> qlk(queue_mutex_);
        if (vkQueueSubmit(queue_, 1, &si, VK_NULL_HANDLE) == VK_SUCCESS) {
            vkQueueWaitIdle(queue_);
            for (int s = 0; s < kPlaneSlots; ++s) {
                plane_layout_[s] = VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL;
            }
        }
    }
    vkFreeCommandBuffers(device_, cmd_pool_, 1, &cmd);
}

bool Presenter::ResizeFoveatedViews(int start_view, uint32_t width, uint32_t height, bool force_recreate) {
    if (layout_ != Layout::Foveated || (start_view != 0 && start_view != 2) || width < 2 || height < 2) {
        return false;
    }
    uint32_t& cur_w = (start_view == 0) ? periph_w_ : focus_w_;
    uint32_t& cur_h = (start_view == 0) ? periph_h_ : focus_h_;
    const bool need_pipeline_rebuild = (start_view == 2) && (view_uses_dual_chroma(2) != pipeline_focus_dual_chroma_);
    if (!force_recreate && !need_pipeline_rebuild && width == cur_w && height == cur_h) return true;
    const char* kind = (start_view == 0) ? "periph" : "focus";

    WaitForDecodePending();
    if (queue_ != VK_NULL_HANDLE) {
        std::lock_guard<std::mutex> qlk(queue_mutex_);
        vkQueueWaitIdle(queue_);
    }

    const VkImageUsageFlags usage = VK_IMAGE_USAGE_SAMPLED_BIT |
        VK_IMAGE_USAGE_TRANSFER_DST_BIT |
        (fragment_path_ ? VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT : VK_IMAGE_USAGE_STORAGE_BIT);
    cur_w = width;
    cur_h = height;
    std::string err;
    for (int v = start_view; v < start_view + 2; v++) {
        for (int s = 0; s < kPlaneSlots; s++) {
            DestroyViewPlanes(s, v);
            if (!CreateViewPlanes(s, v, cur_w, cur_h, usage, err)) {
                CLOG("presenter: ResizeFoveatedViews(%s %ux%u) failed: %s", kind, width, height, err.c_str());
                return false;
            }
        }
    }
    ClearDecodePlanesNeutral(start_view, 2);
    for (int s = 0; s < kPlaneSlots; s++) {
        for (int eye = 0; eye < 2; eye++) {
            UpdateEyeDescriptors(s, eye);
        }
    }
    if (need_pipeline_rebuild) {
        if (!RebuildGraphicsPipelines(err)) {
            CLOG("presenter: RebuildGraphicsPipelines(%s %ux%u) failed: %s", kind, width, height, err.c_str());
            return false;
        }
    }
    {
        std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
        for (int s = 0; s < kPlaneSlots; s++) slot_last_draw_seq_[s] = 0;
    }
    for (int s = 0; s < kPlaneSlots; ++s) plane_last_decode_slot_[s] = -1;
    decode_timing_tracker_.Reset();
    CLOG("presenter: resized %s views to %ux%u (x%d slots%s%s)", kind, cur_w, cur_h, kPlaneSlots,
         start_view == 2 ? (chroma444_ ? ", 4:4:4" : ", 4:2:0") : "",
         start_view == 2 ? (focus_cdf97_ ? ", CDF9/7" : ", CDF5/3") : "");
    return true;
}

bool Presenter::ConfigureSingleWarpedView(uint32_t stereo_width, uint32_t stereo_height) {
    if (stereo_width < 64 || stereo_height < 64) return false;
    if (single_warped_stereo_ && single_warped_w_ == stereo_width && single_warped_h_ == stereo_height) {
        return true;
    }
    WaitForDecodePending();
    if (queue_ != VK_NULL_HANDLE) {
        std::lock_guard<std::mutex> qlk(queue_mutex_);
        vkQueueWaitIdle(queue_);
    }
    const VkImageUsageFlags usage = VK_IMAGE_USAGE_SAMPLED_BIT |
        VK_IMAGE_USAGE_TRANSFER_DST_BIT |
        (fragment_path_ ? VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT : VK_IMAGE_USAGE_STORAGE_BIT);
    std::string err;
    for (int s = 0; s < kPlaneSlots; ++s) {
        DestroyViewPlanes(s, 0);
        if (!CreateViewPlanes(s, 0, stereo_width, stereo_height, usage, err)) {
            CLOG("presenter: ConfigureSingleWarpedView(%ux%u) failed: %s", stereo_width, stereo_height, err.c_str());
            return false;
        }
    }
    single_warped_stereo_ = true;
    single_warped_w_ = stereo_width;
    single_warped_h_ = stereo_height;
    ClearDecodePlanesNeutral(0, 1);
    for (int s = 0; s < kPlaneSlots; ++s) {
        for (int eye = 0; eye < 2; ++eye) {
            UpdateEyeDescriptors(s, eye);
        }
    }
    {
        std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
        for (int s = 0; s < kPlaneSlots; ++s) slot_last_draw_seq_[s] = 0;
    }
    for (int s = 0; s < kPlaneSlots; ++s) plane_last_decode_slot_[s] = -1;
    decode_timing_tracker_.Reset();
    CLOG("presenter: configured single-stream warped stereo view 0 -> %ux%u", stereo_width, stereo_height);
    return true;
}

bool Presenter::DisableSingleWarpedView() {
    ClearDirectAhbBindings();
    if (!single_warped_stereo_) return true;
    single_warped_stereo_ = false;
    single_warped_w_ = 0;
    single_warped_h_ = 0;
    if (layout_ == Layout::Foveated && periph_w_ >= 2 && periph_h_ >= 2) {
        return ResizeFoveatedViews(0, periph_w_, periph_h_, /*force_recreate=*/true);
    }
    return true;
}

bool Presenter::ConfigureHybridPeriphStereoView(uint32_t stereo_width, uint32_t stereo_height) {
    if (stereo_width < 64 || stereo_height < 64) return false;
    if (hybrid_periph_stereo_ && hybrid_periph_w_ == stereo_width && hybrid_periph_h_ == stereo_height) {
        return true;
    }
    WaitForDecodePending();
    if (queue_ != VK_NULL_HANDLE) {
        std::lock_guard<std::mutex> qlk(queue_mutex_);
        vkQueueWaitIdle(queue_);
    }
    ClearDirectAhbBindings();
    const VkImageUsageFlags usage = VK_IMAGE_USAGE_SAMPLED_BIT |
        VK_IMAGE_USAGE_TRANSFER_DST_BIT |
        (fragment_path_ ? VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT : VK_IMAGE_USAGE_STORAGE_BIT);
    std::string err;
    for (int s = 0; s < kPlaneSlots; ++s) {
        DestroyViewPlanes(s, 0);
        if (!CreateViewPlanes(s, 0, stereo_width, stereo_height, usage, err)) {
            CLOG("presenter: ConfigureHybridPeriphStereoView(%ux%u) failed: %s", stereo_width, stereo_height, err.c_str());
            return false;
        }
    }
    hybrid_periph_stereo_ = true;
    hybrid_periph_w_ = stereo_width;
    hybrid_periph_h_ = stereo_height;
    periph_w_ = stereo_width;
    periph_h_ = stereo_height;
    ClearDecodePlanesNeutral(0, 1);
    for (int s = 0; s < kPlaneSlots; ++s) {
        for (int eye = 0; eye < 2; ++eye) {
            UpdateEyeDescriptors(s, eye);
        }
    }
    {
        std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
        for (int s = 0; s < kPlaneSlots; ++s) slot_last_draw_seq_[s] = 0;
    }
    for (int s = 0; s < kPlaneSlots; ++s) plane_last_decode_slot_[s] = -1;
    decode_timing_tracker_.Reset();
    CLOG("presenter: configured hybrid packed stereo periphery view 0 -> %ux%u", stereo_width, stereo_height);
    return true;
}

bool Presenter::DisableHybridPeriphStereoView() {
    ClearDirectAhbBindings();
    if (!hybrid_periph_stereo_) return true;
    hybrid_periph_stereo_ = false;
    hybrid_periph_w_ = 0;
    hybrid_periph_h_ = 0;
    if (layout_ == Layout::Foveated && periph_w_ >= 2 && periph_h_ >= 2) {
        return ResizeFoveatedViews(0, periph_w_, periph_h_, /*force_recreate=*/true);
    }
    return true;
}

void Presenter::ClearDirectAhbBindings() {
    for (int s = 0; s < kPlaneSlots; ++s) {
        direct_ahb_slots_[s] = {};
        direct_ahb_ds_[s][0] = VK_NULL_HANDLE;
        direct_ahb_ds_[s][1] = VK_NULL_HANDLE;
    }
    if (device_ == VK_NULL_HANDLE) {
        direct_ahb_ext_format_ = 0;
        direct_ahb_sampler_ = VK_NULL_HANDLE;
        return;
    }
    const bool had_res = (direct_ahb_pipeline_ != VK_NULL_HANDLE ||
                          direct_ahb_focus_pipeline_ != VK_NULL_HANDLE ||
                          direct_ahb_ds_pool_ != VK_NULL_HANDLE ||
                          direct_ahb_pipe_layout_ != VK_NULL_HANDLE ||
                          direct_ahb_ds_layout_ != VK_NULL_HANDLE);
    if (had_res) {
        WaitForDecodePending();
        if (queue_ != VK_NULL_HANDLE) {
            std::lock_guard<std::mutex> qlk(queue_mutex_);
            vkQueueWaitIdle(queue_);
        }
    }
    if (direct_ahb_focus_pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, direct_ahb_focus_pipeline_, nullptr); direct_ahb_focus_pipeline_ = VK_NULL_HANDLE; }
    if (direct_ahb_pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, direct_ahb_pipeline_, nullptr); direct_ahb_pipeline_ = VK_NULL_HANDLE; }
    if (direct_ahb_pipe_layout_ != VK_NULL_HANDLE) { vkDestroyPipelineLayout(device_, direct_ahb_pipe_layout_, nullptr); direct_ahb_pipe_layout_ = VK_NULL_HANDLE; }
    if (direct_ahb_ds_pool_ != VK_NULL_HANDLE) { vkDestroyDescriptorPool(device_, direct_ahb_ds_pool_, nullptr); direct_ahb_ds_pool_ = VK_NULL_HANDLE; }
    if (direct_ahb_ds_layout_ != VK_NULL_HANDLE) { vkDestroyDescriptorSetLayout(device_, direct_ahb_ds_layout_, nullptr); direct_ahb_ds_layout_ = VK_NULL_HANDLE; }
    direct_ahb_ext_format_ = 0;
    direct_ahb_sampler_ = VK_NULL_HANDLE;
    external_decode_ema_ms_.store(0.0, std::memory_order_relaxed);
    hybrid_post_decode_ema_ms_.store(0.0, std::memory_order_relaxed);
}

bool Presenter::ConfigureDirectAhbPipeline(uint64_t external_format, VkSampler immutable_ycbcr_sampler) {
    if (device_ == VK_NULL_HANDLE || render_pass_ == VK_NULL_HANDLE ||
        external_format == 0 || immutable_ycbcr_sampler == VK_NULL_HANDLE) {
        return false;
    }
    if (direct_ahb_pipeline_ != VK_NULL_HANDLE &&
        direct_ahb_ext_format_ == external_format &&
        direct_ahb_sampler_ == immutable_ycbcr_sampler) {
        return true;
    }
    ClearDirectAhbBindings();

    VkDescriptorSetLayoutBinding bindings[2]{};
    bindings[0].binding = 0;
    bindings[0].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    bindings[0].descriptorCount = 1;
    bindings[0].stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT;
    bindings[0].pImmutableSamplers = &immutable_ycbcr_sampler;

    bindings[1].binding = 1;
    bindings[1].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    bindings[1].descriptorCount = 1;
    bindings[1].stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT;

    VkDescriptorSetLayoutCreateInfo dlci{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
    dlci.bindingCount = 2;
    dlci.pBindings = bindings;
    if (vkCreateDescriptorSetLayout(device_, &dlci, nullptr, &direct_ahb_ds_layout_) != VK_SUCCESS) {
        ClearDirectAhbBindings();
        return false;
    }

    VkPushConstantRange push_range{};
    push_range.stageFlags = VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT;
    push_range.offset = 0;
    push_range.size = sizeof(float) * 29;

    VkPipelineLayoutCreateInfo plci{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    plci.setLayoutCount = 1;
    plci.pSetLayouts = &direct_ahb_ds_layout_;
    plci.pushConstantRangeCount = 1;
    plci.pPushConstantRanges = &push_range;
    if (vkCreatePipelineLayout(device_, &plci, nullptr, &direct_ahb_pipe_layout_) != VK_SUCCESS) {
        ClearDirectAhbBindings();
        return false;
    }

    VkShaderModule vert = MakeShaderModule(device_, kQuadVertSpv, kQuadVertSpvSize);
    VkShaderModule frag = MakeShaderModule(device_, kAhbDirectFragSpv, kAhbDirectFragSpvSize);
    if (vert == VK_NULL_HANDLE || frag == VK_NULL_HANDLE) {
        if (vert != VK_NULL_HANDLE) vkDestroyShaderModule(device_, vert, nullptr);
        if (frag != VK_NULL_HANDLE) vkDestroyShaderModule(device_, frag, nullptr);
        ClearDirectAhbBindings();
        return false;
    }

    VkPipelineShaderStageCreateInfo stages[2]{};
    stages[0].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    stages[0].stage = VK_SHADER_STAGE_VERTEX_BIT;
    stages[0].module = vert;
    stages[0].pName = "main";
    stages[1].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    stages[1].stage = VK_SHADER_STAGE_FRAGMENT_BIT;
    stages[1].module = frag;
    stages[1].pName = "main";

    VkPipelineVertexInputStateCreateInfo visci{VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo iasci{VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO};
    iasci.topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    VkPipelineViewportStateCreateInfo vsci{VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO};
    vsci.viewportCount = 1;
    vsci.scissorCount = 1;
    VkPipelineRasterizationStateCreateInfo rsci{VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO};
    rsci.polygonMode = VK_POLYGON_MODE_FILL;
    rsci.cullMode = VK_CULL_MODE_NONE;
    rsci.frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE;
    rsci.lineWidth = 1.0f;
    VkPipelineMultisampleStateCreateInfo msci{VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO};
    msci.rasterizationSamples = VK_SAMPLE_COUNT_1_BIT;
    VkPipelineColorBlendAttachmentState blend{};
    blend.colorWriteMask = VK_COLOR_COMPONENT_R_BIT | VK_COLOR_COMPONENT_G_BIT |
                           VK_COLOR_COMPONENT_B_BIT | VK_COLOR_COMPONENT_A_BIT;
    VkPipelineColorBlendStateCreateInfo cbci{VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO};
    cbci.attachmentCount = 1;
    cbci.pAttachments = &blend;
    const VkDynamicState dynamic[] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR};
    VkPipelineDynamicStateCreateInfo dsci{VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO};
    dsci.dynamicStateCount = 2;
    dsci.pDynamicStates = dynamic;

    VkGraphicsPipelineCreateInfo gpci{VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO};
    gpci.stageCount = 2;
    gpci.pStages = stages;
    gpci.pVertexInputState = &visci;
    gpci.pInputAssemblyState = &iasci;
    gpci.pViewportState = &vsci;
    gpci.pRasterizationState = &rsci;
    gpci.pMultisampleState = &msci;
    gpci.pColorBlendState = &cbci;
    gpci.pDynamicState = &dsci;
    gpci.layout = direct_ahb_pipe_layout_;
    gpci.renderPass = render_pass_;
    gpci.subpass = 0;

    const VkResult pr = vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &direct_ahb_pipeline_);
    if (pr == VK_SUCCESS && focus_render_pass_ != VK_NULL_HANDLE) {
        gpci.renderPass = focus_render_pass_;
        if (vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &direct_ahb_focus_pipeline_) != VK_SUCCESS) {
            direct_ahb_focus_pipeline_ = VK_NULL_HANDLE;
        }
    }
    vkDestroyShaderModule(device_, vert, nullptr);
    vkDestroyShaderModule(device_, frag, nullptr);
    if (pr != VK_SUCCESS) {
        ClearDirectAhbBindings();
        return false;
    }

    VkDescriptorPoolSize pool_size{VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 4u * kPlaneSlots};
    VkDescriptorPoolCreateInfo dpci{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};
    dpci.maxSets = 2u * kPlaneSlots;
    dpci.poolSizeCount = 1;
    dpci.pPoolSizes = &pool_size;
    if (vkCreateDescriptorPool(device_, &dpci, nullptr, &direct_ahb_ds_pool_) != VK_SUCCESS) {
        ClearDirectAhbBindings();
        return false;
    }

    VkDescriptorSetLayout layouts[2 * kPlaneSlots];
    for (int i = 0; i < 2 * kPlaneSlots; ++i) layouts[i] = direct_ahb_ds_layout_;
    VkDescriptorSet flat_sets[2 * kPlaneSlots]{};
    VkDescriptorSetAllocateInfo dsai{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
    dsai.descriptorPool = direct_ahb_ds_pool_;
    dsai.descriptorSetCount = 2 * kPlaneSlots;
    dsai.pSetLayouts = layouts;
    if (vkAllocateDescriptorSets(device_, &dsai, flat_sets) != VK_SUCCESS) {
        ClearDirectAhbBindings();
        return false;
    }
    for (int s = 0; s < kPlaneSlots; ++s) {
        direct_ahb_ds_[s][0] = flat_sets[s * 2 + 0];
        direct_ahb_ds_[s][1] = flat_sets[s * 2 + 1];
        direct_ahb_slots_[s] = {};
    }
    direct_ahb_ext_format_ = external_format;
    direct_ahb_sampler_ = immutable_ycbcr_sampler;
    CLOG("presenter: direct 1-pass YCbCr->Eye graphics pipeline ready (ext_fmt=%llu, focus_layer=%d)",
         (unsigned long long)external_format, direct_ahb_focus_pipeline_ != VK_NULL_HANDLE ? 1 : 0);
    return true;
}

bool Presenter::SingleWarpedFocusExtent(uint32_t& out_w, uint32_t& out_h) const {
    out_w = 0;
    out_h = 0;
    if (!single_warped_stereo_) return false;
    const float sx = std::clamp(active_warp_params_.density_x, 0.10f, 1.0f);
    const float sy = std::clamp(active_warp_params_.density_y, 0.10f, 1.0f);
    // Skip Layer-1 focus split in Unwarped mode (1:1 density has no extra center resolution).
    if (sx >= 0.95f && sy >= 0.95f) return false;
    const DirectAhbSlotInfo& slot = direct_ahb_slots_[active_decode_slot_ % kPlaneSlots];
    const bool use_direct = (direct_ahb_focus_pipeline_ != VK_NULL_HANDLE && slot.bound && slot.active_w >= 64u && slot.active_h >= 64u);
    const bool use_planes = (!use_direct && pipeline_single_warped_focus_ != VK_NULL_HANDLE && single_warped_w_ >= 64u && single_warped_h_ >= 64u);
    if (!use_direct && !use_planes) return false;
    const uint32_t active_w = use_direct ? slot.active_w : single_warped_w_;
    const uint32_t active_h = use_direct ? slot.active_h : single_warped_h_;
    const float fx = active_warp_params_.effective_fovea_x();
    const float fy = active_warp_params_.effective_fovea_y();
    const float span_x = fx + (1.0f - fx) * sx;
    const float span_y = fy + (1.0f - fy) * sy;
    const float eye_coded_w = float(active_w) * 0.5f;
    const float eye_coded_h = float(active_h);
    const uint32_t fw = std::max<uint32_t>(64u, (uint32_t(std::lround(eye_coded_w * (fx / span_x))) + 1u) & ~1u);
    const uint32_t fh = std::max<uint32_t>(64u, (uint32_t(std::lround(eye_coded_h * (fy / span_y))) + 1u) & ~1u);
    out_w = fw;
    out_h = fh;
    return true;
}

bool Presenter::SingleWarpedPeriphExtent(uint32_t& out_w, uint32_t& out_h) const {
    out_w = 0;
    out_h = 0;
    if (!single_warped_stereo_) return false;
    const DirectAhbSlotInfo& slot = direct_ahb_slots_[active_decode_slot_ % kPlaneSlots];
    const uint32_t active_w = (slot.bound && slot.active_w >= 64u) ? slot.active_w : single_warped_w_;
    const uint32_t active_h = (slot.bound && slot.active_h >= 64u) ? slot.active_h : single_warped_h_;
    if (active_w < 64u || active_h < 64u) return false;
    const float sx = std::clamp(active_warp_params_.density_x, 0.10f, 1.0f);
    const float sy = std::clamp(active_warp_params_.density_y, 0.10f, 1.0f);
    const float fx = active_warp_params_.effective_fovea_x();
    const float fy = active_warp_params_.effective_fovea_y();
    const float span_x = fx + (1.0f - fx) * sx;
    const float span_y = fy + (1.0f - fy) * sy;
    const float eye_coded_w = float(active_w) * 0.5f;
    const float eye_coded_h = float(active_h);
    // Full-FOV equivalent pixel resolution at the active peripheral warp density.
    const uint32_t pw = std::max<uint32_t>(512u, (uint32_t(std::lround(eye_coded_w * (sx / span_x))) + 1u) & ~1u);
    const uint32_t ph = std::max<uint32_t>(512u, (uint32_t(std::lround(eye_coded_h * (sy / span_y))) + 1u) & ~1u);
    out_w = pw;
    out_h = ph;
    return true;
}

void Presenter::BindDirectAhbSlot(int plane_slot, VkImageView ahb_view,
                                  uint32_t active_w, uint32_t active_h,
                                  uint32_t ahb_w, uint32_t ahb_h,
                                  VkImage foreign_image,
                                  bool use_general_layout) {
    if (device_ == VK_NULL_HANDLE || direct_ahb_pipeline_ == VK_NULL_HANDLE ||
        ahb_view == VK_NULL_HANDLE || active_w < 2 || active_h < 2) {
        return;
    }
    const int s = plane_slot % kPlaneSlots;
    for (int eye = 0; eye < 2; ++eye) {
        if (direct_ahb_ds_[s][eye] == VK_NULL_HANDLE) continue;
        VkDescriptorImageInfo infos[2]{};
        infos[0].sampler = VK_NULL_HANDLE; // immutable Ycbcr sampler in layout
        infos[0].imageView = ahb_view;
        infos[0].imageLayout = use_general_layout
            ? VK_IMAGE_LAYOUT_GENERAL
            : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

        VkImageView mv_iv = mv_view_[s & 1][eye & 1];
        infos[1].sampler = sampler_;
        infos[1].imageView = (mv_iv != VK_NULL_HANDLE) ? mv_iv : view_planes_[s][0][0].view;
        infos[1].imageLayout = (mv_iv != VK_NULL_HANDLE) ? VK_IMAGE_LAYOUT_GENERAL : VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL;

        VkWriteDescriptorSet writes[2]{};
        writes[0].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
        writes[0].dstSet = direct_ahb_ds_[s][eye];
        writes[0].dstBinding = 0;
        writes[0].descriptorCount = 1;
        writes[0].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
        writes[0].pImageInfo = &infos[0];

        writes[1].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
        writes[1].dstSet = direct_ahb_ds_[s][eye];
        writes[1].dstBinding = 1;
        writes[1].descriptorCount = 1;
        writes[1].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
        writes[1].pImageInfo = &infos[1];
        vkUpdateDescriptorSets(device_, 2, writes, 0, nullptr);
    }
    direct_ahb_slots_[s].bound = true;
    direct_ahb_slots_[s].active_w = active_w;
    direct_ahb_slots_[s].active_h = active_h;
    direct_ahb_slots_[s].ahb_w = std::max(active_w, ahb_w);
    direct_ahb_slots_[s].ahb_h = std::max(active_h, ahb_h);
    direct_ahb_slots_[s].image = foreign_image;
    direct_ahb_slots_[s].foreign_transfer = (foreign_image != VK_NULL_HANDLE);
}

bool Presenter::SetYCoCgLive(bool periph_ycocg, bool focus_ycocg) {
    if (ycocg_.load(std::memory_order_acquire) == periph_ycocg &&
        focus_ycocg_.load(std::memory_order_acquire) == focus_ycocg) {
        return true;
    }
    if (device_ == VK_NULL_HANDLE) {
        ycocg_.store(periph_ycocg, std::memory_order_release);
        focus_ycocg_.store(focus_ycocg, std::memory_order_release);
        return true;
    }
    WaitForDecodePending();
    if (queue_ != VK_NULL_HANDLE) {
        std::lock_guard<std::mutex> qlk(queue_mutex_);
        vkQueueWaitIdle(queue_);
    }
    const bool prev_p = ycocg_.load(std::memory_order_acquire);
    const bool prev_f = focus_ycocg_.load(std::memory_order_acquire);
    ycocg_.store(periph_ycocg, std::memory_order_release);
    focus_ycocg_.store(focus_ycocg, std::memory_order_release);
    std::string err;
    if (!RebuildGraphicsPipelines(err)) {
        ycocg_.store(prev_p, std::memory_order_release);
        focus_ycocg_.store(prev_f, std::memory_order_release);
        CLOG("presenter: SetYCoCgLive(periph=%s, focus=%s) rebuild failed: %s",
             periph_ycocg ? "YCoCg" : "BT.709", focus_ycocg ? "YCoCg" : "BT.709", err.c_str());
        return false;
    }
    CLOG("presenter: switched color space -> periph=%s focus=%s (self-healed from frame header)",
         periph_ycocg ? "YCoCg" : "BT.709", focus_ycocg ? "YCoCg" : "BT.709");
    return true;
}

bool Presenter::CreateDirectFdm(std::string& error) {
    const VkDeviceSize slot_bytes = VkDeviceSize(kDirectFdmSize) * kDirectFdmSize * 2;
    const VkDeviceSize staging_bytes = slot_bytes * kFlightSlots;
    for (int i = 0; i < 2; i++) {
        VkImageCreateInfo ici{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
        ici.imageType = VK_IMAGE_TYPE_2D;
        ici.format = VK_FORMAT_R8G8_UNORM;
        ici.extent = {kDirectFdmSize, kDirectFdmSize, 1};
        ici.mipLevels = 1;
        ici.arrayLayers = 1;
        ici.samples = VK_SAMPLE_COUNT_1_BIT;
        ici.tiling = VK_IMAGE_TILING_OPTIMAL;
        ici.usage = VK_IMAGE_USAGE_FRAGMENT_DENSITY_MAP_BIT_EXT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
        ici.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        if (vkCreateImage(device_, &ici, nullptr, &direct_fdm_images_[i]) != VK_SUCCESS) {
            error = "direct FDM vkCreateImage failed"; return false;
        }
        VkMemoryRequirements mr{};
        vkGetImageMemoryRequirements(device_, direct_fdm_images_[i], &mr);
        const uint32_t mtype = FindMemoryType(physical_, mr.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        if (mtype == UINT32_MAX) { error = "direct FDM no device memory"; return false; }
        VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
        mai.allocationSize = mr.size;
        mai.memoryTypeIndex = mtype;
        if (vkAllocateMemory(device_, &mai, nullptr, &direct_fdm_memories_[i]) != VK_SUCCESS ||
            vkBindImageMemory(device_, direct_fdm_images_[i], direct_fdm_memories_[i], 0) != VK_SUCCESS) {
            error = "direct FDM image alloc/bind failed"; return false;
        }

        VkBufferCreateInfo bci{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
        bci.size = staging_bytes;
        bci.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
        bci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        if (vkCreateBuffer(device_, &bci, nullptr, &direct_fdm_staging_[i]) != VK_SUCCESS) {
            error = "direct FDM staging vkCreateBuffer failed"; return false;
        }
        VkMemoryRequirements bmr{};
        vkGetBufferMemoryRequirements(device_, direct_fdm_staging_[i], &bmr);
        const uint32_t btype = FindMemoryType(physical_, bmr.memoryTypeBits,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
        if (btype == UINT32_MAX) { error = "direct FDM no host staging memory"; return false; }
        VkMemoryAllocateInfo bmai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
        bmai.allocationSize = bmr.size;
        bmai.memoryTypeIndex = btype;
        void* mapped = nullptr;
        if (vkAllocateMemory(device_, &bmai, nullptr, &direct_fdm_staging_mem_[i]) != VK_SUCCESS ||
            vkBindBufferMemory(device_, direct_fdm_staging_[i], direct_fdm_staging_mem_[i], 0) != VK_SUCCESS ||
            vkMapMemory(device_, direct_fdm_staging_mem_[i], 0, staging_bytes, 0, &mapped) != VK_SUCCESS) {
            error = "direct FDM staging alloc/map failed"; return false;
        }
        direct_fdm_staging_mapped_[i] = static_cast<uint8_t*>(mapped);
        direct_fdm_dirty_[i] = true;
        direct_fdm_inited_[i] = false;
    }
    return true;
}

void Presenter::UpdateDirectFdmIfNeeded(VkCommandBuffer cmd, uint32_t eye, bool all_half_density) {
    const uint32_t e = eye & 1u;
    const float* f = focus_regions_[e];
    if (!direct_fdm_dirty_[e] && direct_fdm_last_half_only_[e] == all_half_density) {
        if (all_half_density) return;
        bool moved = false;
        for (int k = 0; k < 4; k++) {
            if (std::fabs(f[k] - direct_fdm_last_focus_[e][k]) > 0.02f) {
                moved = true;
                break;
            }
        }
        if (!moved) return;
    }
    direct_fdm_dirty_[e] = false;
    direct_fdm_last_half_only_[e] = all_half_density;
    for (int k = 0; k < 4; k++) direct_fdm_last_focus_[e][k] = f[k];

    // Keep full 1x1 shading inside focus box + generous 6% safety border; drop strictly outer
    // peripheral tiles (whose decoded source is only 40-53% native density) to 2x2 shading.
    // When Layer 1 handles focus at native 1:1, the entire peripheral layer can shade at 2x2.
    const float x0 = f[0] - 0.06f;
    const float y0 = f[1] - 0.06f;
    const float x1 = f[0] + f[2] + 0.06f;
    const float y1 = f[1] + f[3] + 0.06f;
    const size_t slot_bytes = (size_t)kDirectFdmSize * kDirectFdmSize * 2;
    const size_t slot_offset = (size_t)(current_ % kFlightSlots) * slot_bytes;
    uint8_t* dst = direct_fdm_staging_mapped_[e] + slot_offset;
    if (all_half_density) {
        std::memset(dst, 128, (size_t)kDirectFdmSize * kDirectFdmSize * 2);
    } else {
        for (uint32_t y = 0; y < kDirectFdmSize; y++) {
            const float v = (float(y) + 0.5f) / float(kDirectFdmSize);
            const bool in_y = (v >= y0 && v <= y1);
            for (uint32_t x = 0; x < kDirectFdmSize; x++) {
                const float u = (float(x) + 0.5f) / float(kDirectFdmSize);
                const uint8_t d = (in_y && u >= x0 && u <= x1) ? 255u : 128u;
                const size_t idx = (size_t(y) * kDirectFdmSize + x) * 2;
                dst[idx + 0] = d;
                dst[idx + 1] = d;
            }
        }
    }

    VkImageMemoryBarrier to_dst{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
    to_dst.oldLayout = direct_fdm_inited_[e] ? VK_IMAGE_LAYOUT_FRAGMENT_DENSITY_MAP_OPTIMAL_EXT : VK_IMAGE_LAYOUT_UNDEFINED;
    to_dst.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    to_dst.srcAccessMask = direct_fdm_inited_[e] ? VK_ACCESS_FRAGMENT_DENSITY_MAP_READ_BIT_EXT : 0;
    to_dst.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    to_dst.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    to_dst.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    to_dst.image = direct_fdm_images_[e];
    to_dst.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    vkCmdPipelineBarrier(cmd,
                         direct_fdm_inited_[e] ? VK_PIPELINE_STAGE_FRAGMENT_DENSITY_PROCESS_BIT_EXT : VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                         VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &to_dst);

    VkBufferImageCopy region{};
    region.bufferOffset = slot_offset;
    region.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
    region.imageExtent = {kDirectFdmSize, kDirectFdmSize, 1};
    vkCmdCopyBufferToImage(cmd, direct_fdm_staging_[e], direct_fdm_images_[e],
                           VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);

    VkImageMemoryBarrier to_fdm{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
    to_fdm.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    to_fdm.newLayout = VK_IMAGE_LAYOUT_FRAGMENT_DENSITY_MAP_OPTIMAL_EXT;
    to_fdm.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    to_fdm.dstAccessMask = VK_ACCESS_FRAGMENT_DENSITY_MAP_READ_BIT_EXT;
    to_fdm.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    to_fdm.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    to_fdm.image = direct_fdm_images_[e];
    to_fdm.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
                         VK_PIPELINE_STAGE_FRAGMENT_DENSITY_PROCESS_BIT_EXT,
                         0, 0, nullptr, 0, nullptr, 1, &to_fdm);
    direct_fdm_inited_[e] = true;
}

bool Presenter::CreateRenderPass(std::string& error) {
    // COLOR_ATTACHMENT_OPTIMAL as the initial layout: the eye image is transitioned there
    // by RecordEye before the render pass begins, so the pass itself declares no implicit
    // transition. Final layout stays COLOR_ATTACHMENT_OPTIMAL because that is what the
    // OpenXR runtime requires the image to be in at xrEndFrame.
    VkAttachmentDescription attachments[2]{};
    attachments[0].format = format_;
    attachments[0].samples = VK_SAMPLE_COUNT_1_BIT;
    attachments[0].loadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    attachments[0].storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    attachments[0].stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    attachments[0].stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    attachments[0].initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    attachments[0].finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;

    attachments[1].format = VK_FORMAT_R8G8_UNORM;
    attachments[1].samples = VK_SAMPLE_COUNT_1_BIT;
    attachments[1].loadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    attachments[1].storeOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    attachments[1].stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    attachments[1].stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    attachments[1].initialLayout = VK_IMAGE_LAYOUT_FRAGMENT_DENSITY_MAP_OPTIMAL_EXT;
    attachments[1].finalLayout = VK_IMAGE_LAYOUT_FRAGMENT_DENSITY_MAP_OPTIMAL_EXT;

    VkAttachmentReference color_ref{0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkSubpassDescription subpass{};
    subpass.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS;
    subpass.colorAttachmentCount = 1;
    subpass.pColorAttachments = &color_ref;

    // The runtime may still be reading a previous swapchain image we overwrote; make the
    // external dependency explicit so the image is not written while the compositor reads.
    VkSubpassDependency dep{};
    dep.srcSubpass = VK_SUBPASS_EXTERNAL;
    dep.dstSubpass = 0;
    dep.srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    dep.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
    dep.dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    dep.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;

    VkRenderPassFragmentDensityMapCreateInfoEXT fdm_info{
        VK_STRUCTURE_TYPE_RENDER_PASS_FRAGMENT_DENSITY_MAP_CREATE_INFO_EXT};
    fdm_info.fragmentDensityMapAttachment = {1, VK_IMAGE_LAYOUT_FRAGMENT_DENSITY_MAP_OPTIMAL_EXT};

    const bool use_fdm = foveation_fdm_ || direct_fdm_;
    VkRenderPassCreateInfo rci{VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO};
    rci.pNext = use_fdm ? &fdm_info : nullptr;
    rci.attachmentCount = use_fdm ? 2u : 1u;
    rci.pAttachments = attachments;
    rci.subpassCount = 1;
    rci.pSubpasses = &subpass;
    rci.dependencyCount = 1;
    rci.pDependencies = &dep;
    if (vkCreateRenderPass(device_, &rci, nullptr, &render_pass_) != VK_SUCCESS) {
        error = "presenter: vkCreateRenderPass failed"; return false;
    }
    // Lightweight single-attachment render pass (no FDM) for the dedicated OpenXR focus layer.
    VkRenderPassCreateInfo frci{VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO};
    frci.attachmentCount = 1u;
    frci.pAttachments = attachments;
    frci.subpassCount = 1;
    frci.pSubpasses = &subpass;
    frci.dependencyCount = 1;
    frci.pDependencies = &dep;
    if (vkCreateRenderPass(device_, &frci, nullptr, &focus_render_pass_) != VK_SUCCESS) {
        focus_render_pass_ = VK_NULL_HANDLE;
    }
    // Dedicated clear-to-transparent render pass for the OpenXR Layer-2 HUD quad swapchain.
    VkAttachmentDescription hud_att = attachments[0];
    hud_att.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR;
    VkRenderPassCreateInfo hrci{VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO};
    hrci.attachmentCount = 1u;
    hrci.pAttachments = &hud_att;
    hrci.subpassCount = 1;
    hrci.pSubpasses = &subpass;
    hrci.dependencyCount = 1;
    hrci.pDependencies = &dep;
    if (vkCreateRenderPass(device_, &hrci, nullptr, &hud_quad_render_pass_) != VK_SUCCESS) {
        hud_quad_render_pass_ = VK_NULL_HANDLE;
    }
    return true;
}

bool Presenter::CreatePipeline(std::string& error) {
    if (optical_flow_enabled_) {
        LogSetStage("PresenterInit:CreateOpticalFlow");
        LogFlush();
        CreateOpticalFlowResources();
    }

    LogSetStage("PresenterInit:EyeDescriptors");
    LogFlush();
    VkDescriptorSetLayoutBinding bindings[7]{};
    for (uint32_t i = 0; i < 7; i++) {
        bindings[i].binding = i;
        bindings[i].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
        bindings[i].descriptorCount = 1;
        bindings[i].stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT;
    }
    VkDescriptorSetLayoutCreateInfo dlci{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
    dlci.bindingCount = 7;
    dlci.pBindings = bindings;
    if (vkCreateDescriptorSetLayout(device_, &dlci, nullptr, &descriptor_layout_) != VK_SUCCESS) {
        error = "presenter: vkCreateDescriptorSetLayout failed"; return false;
    }

    VkDescriptorPoolSize pool_size{VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 14 * kPlaneSlots};
    VkDescriptorPoolCreateInfo dpci{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};
    dpci.maxSets = 2 * kPlaneSlots;
    dpci.poolSizeCount = 1;
    dpci.pPoolSizes = &pool_size;
    if (vkCreateDescriptorPool(device_, &dpci, nullptr, &descriptor_pool_) != VK_SUCCESS) {
        error = "presenter: vkCreateDescriptorPool failed"; return false;
    }
    VkDescriptorSetLayout layouts[2 * kPlaneSlots];
    for (int i = 0; i < 2 * kPlaneSlots; i++) layouts[i] = descriptor_layout_;
    VkDescriptorSet flat_sets[2 * kPlaneSlots]{};
    VkDescriptorSetAllocateInfo dsai{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
    dsai.descriptorPool = descriptor_pool_;
    dsai.descriptorSetCount = 2 * kPlaneSlots;
    dsai.pSetLayouts = layouts;
    if (vkAllocateDescriptorSets(device_, &dsai, flat_sets) != VK_SUCCESS) {
        error = "presenter: vkAllocateDescriptorSets failed"; return false;
    }

    for (int s = 0; s < kPlaneSlots; s++) {
        for (int eye = 0; eye < 2; eye++) {
            eye_descriptor_sets_[s][eye] = flat_sets[s * 2 + eye];
            UpdateEyeDescriptors(s, eye);
        }
    }

    VkPushConstantRange push_range{};
    push_range.stageFlags = VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT;
    push_range.offset = 0;
    push_range.size = sizeof(float) * 29;

    VkPipelineLayoutCreateInfo plci{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    plci.setLayoutCount = 1;
    plci.pSetLayouts = &descriptor_layout_;
    plci.pushConstantRangeCount = 1;
    plci.pPushConstantRanges = &push_range;
    if (vkCreatePipelineLayout(device_, &plci, nullptr, &pipeline_layout_) != VK_SUCCESS) {
        error = "presenter: vkCreatePipelineLayout failed"; return false;
    }

    return RebuildGraphicsPipelines(error);
}

bool Presenter::RebuildGraphicsPipelines(std::string& error) {
    if (pipeline_single_warped_focus_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_single_warped_focus_, nullptr); pipeline_single_warped_focus_ = VK_NULL_HANDLE; }
    if (pipeline_single_warped_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_single_warped_, nullptr); pipeline_single_warped_ = VK_NULL_HANDLE; }
    if (pipeline_focus_overlay_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_focus_overlay_, nullptr); pipeline_focus_overlay_ = VK_NULL_HANDLE; }
    if (pipeline_focus_layer_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_focus_layer_, nullptr); pipeline_focus_layer_ = VK_NULL_HANDLE; }
    if (pipeline_focus_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_focus_, nullptr); pipeline_focus_ = VK_NULL_HANDLE; }
    if (pipeline_periph_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_periph_, nullptr); pipeline_periph_ = VK_NULL_HANDLE; }
    if (pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_, nullptr); pipeline_ = VK_NULL_HANDLE; }

    VkShaderModule vert = MakeShaderModule(device_, kQuadVertSpv, kQuadVertSpvSize);
    VkShaderModule frag = MakeShaderModule(device_, kYuv2RgbFragSpv, kYuv2RgbFragSpvSize);
    if (vert == VK_NULL_HANDLE || frag == VK_NULL_HANDLE) {
        error = "presenter: shader module creation failed"; return false;
    }

    const int periph_view = 0;
    const int focus_view = (layout_ == Layout::Foveated) ? 2 : 0;
    const bool focus_dual = view_uses_dual_chroma(focus_view);
    const VkBool32 periph_ycocg_spec = ycocg_.load(std::memory_order_acquire) ? VK_TRUE : VK_FALSE;
    const VkBool32 focus_ycocg_spec = focus_ycocg_.load(std::memory_order_acquire) ? VK_TRUE : VK_FALSE;
    VkBool32 spec_vals[7] = {
        view_uses_dual_chroma(periph_view) ? VK_TRUE : VK_FALSE,
        focus_dual ? VK_TRUE : VK_FALSE,
        (layout_ == Layout::Mono) ? VK_TRUE : VK_FALSE,
        (layout_ == Layout::Foveated) ? VK_TRUE : VK_FALSE,
        0, // kPassMode: 0 = full/blend, 1 = periph only, 2 = focus only, 3 = dedicated focus layer
        periph_ycocg_spec,
        VK_FALSE, // kIsSingleWarped
    };
    const VkSpecializationMapEntry spec_entries[7] = {
        {0, 0 * sizeof(VkBool32), sizeof(VkBool32)},
        {1, 1 * sizeof(VkBool32), sizeof(VkBool32)},
        {2, 2 * sizeof(VkBool32), sizeof(VkBool32)},
        {3, 3 * sizeof(VkBool32), sizeof(VkBool32)},
        {4, 4 * sizeof(VkBool32), sizeof(VkBool32)},
        {5, 5 * sizeof(VkBool32), sizeof(VkBool32)},
        {6, 6 * sizeof(VkBool32), sizeof(VkBool32)},
    };
    VkSpecializationInfo spec_info{};
    spec_info.mapEntryCount = 7;
    spec_info.pMapEntries = spec_entries;
    spec_info.dataSize = sizeof(spec_vals);
    spec_info.pData = spec_vals;

    VkPipelineShaderStageCreateInfo stages[2]{};
    stages[0].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    stages[0].stage = VK_SHADER_STAGE_VERTEX_BIT;
    stages[0].module = vert;
    stages[0].pName = "main";
    stages[1].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    stages[1].stage = VK_SHADER_STAGE_FRAGMENT_BIT;
    stages[1].module = frag;
    stages[1].pName = "main";
    stages[1].pSpecializationInfo = &spec_info;

    VkPipelineVertexInputStateCreateInfo visci{VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo iasci{VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO};
    iasci.topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;

    VkPipelineViewportStateCreateInfo vsci{VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO};
    vsci.viewportCount = 1;
    vsci.scissorCount = 1;

    VkPipelineRasterizationStateCreateInfo rsci{VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO};
    rsci.polygonMode = VK_POLYGON_MODE_FILL;
    // The triangle's winding flips with the projection; no culling is simplest and the
    // shader is the only thing that can produce a face.
    rsci.cullMode = VK_CULL_MODE_NONE;
    rsci.frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE;
    rsci.lineWidth = 1.0f;

    VkPipelineMultisampleStateCreateInfo msci{VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO};
    msci.rasterizationSamples = VK_SAMPLE_COUNT_1_BIT;

    VkPipelineColorBlendAttachmentState blend{};
    blend.colorWriteMask = VK_COLOR_COMPONENT_R_BIT | VK_COLOR_COMPONENT_G_BIT |
                           VK_COLOR_COMPONENT_B_BIT | VK_COLOR_COMPONENT_A_BIT;
    blend.blendEnable = VK_FALSE;
    VkPipelineColorBlendStateCreateInfo cbci{VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO};
    cbci.attachmentCount = 1;
    cbci.pAttachments = &blend;

    const VkDynamicState dynamic[] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR};
    VkPipelineDynamicStateCreateInfo dsci{VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO};
    dsci.dynamicStateCount = 2;
    dsci.pDynamicStates = dynamic;

    VkGraphicsPipelineCreateInfo gpci{VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO};
    gpci.stageCount = 2;
    gpci.pStages = stages;
    gpci.pVertexInputState = &visci;
    gpci.pInputAssemblyState = &iasci;
    gpci.pViewportState = &vsci;
    gpci.pRasterizationState = &rsci;
    gpci.pMultisampleState = &msci;
    gpci.pColorBlendState = &cbci;
    gpci.pDynamicState = &dsci;
    gpci.layout = pipeline_layout_;
    gpci.renderPass = render_pass_;
    gpci.subpass = 0;

    LogSetStage("PresenterInit:GraphicsPipeline:base");
    LogFlush();
    const VkResult pr = vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &pipeline_);
    if (pr == VK_SUCCESS && layout_ == Layout::Foveated) {
        LogSetStage("PresenterInit:GraphicsPipeline:periph");
        LogFlush();
        spec_vals[4] = 1;
        if (vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &pipeline_periph_) != VK_SUCCESS) {
            pipeline_periph_ = VK_NULL_HANDLE;
        }
        LogSetStage("PresenterInit:GraphicsPipeline:focus");
        LogFlush();
        spec_vals[4] = 2;
        spec_vals[5] = focus_ycocg_spec;
        if (vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &pipeline_focus_) != VK_SUCCESS) {
            pipeline_focus_ = VK_NULL_HANDLE;
        }
        if (focus_render_pass_ != VK_NULL_HANDLE) {
            LogSetStage("PresenterInit:GraphicsPipeline:focus_layer");
            LogFlush();
            spec_vals[4] = 3;
            spec_vals[5] = focus_ycocg_spec;
            gpci.renderPass = focus_render_pass_;
            if (vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &pipeline_focus_layer_) != VK_SUCCESS) {
                pipeline_focus_layer_ = VK_NULL_HANDLE;
            }
            gpci.renderPass = render_pass_;
        }
        {
            // Straight-alpha PyroWave focus overlay onto Layer 0 (render_pass_) for
            // single-layer Hybrid compositing (matches unpremultiplied kPassMode == 3 output).
            LogSetStage("PresenterInit:GraphicsPipeline:focus_overlay");
            LogFlush();
            spec_vals[4] = 3;
            spec_vals[5] = focus_ycocg_spec;
            VkPipelineColorBlendAttachmentState overlay_blend{};
            overlay_blend.colorWriteMask = VK_COLOR_COMPONENT_R_BIT |
                                           VK_COLOR_COMPONENT_G_BIT |
                                           VK_COLOR_COMPONENT_B_BIT;
            overlay_blend.blendEnable = VK_TRUE;
            overlay_blend.srcColorBlendFactor = VK_BLEND_FACTOR_SRC_ALPHA;
            overlay_blend.dstColorBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
            overlay_blend.colorBlendOp = VK_BLEND_OP_ADD;
            overlay_blend.srcAlphaBlendFactor = VK_BLEND_FACTOR_ZERO;
            overlay_blend.dstAlphaBlendFactor = VK_BLEND_FACTOR_ONE;
            overlay_blend.alphaBlendOp = VK_BLEND_OP_ADD;
            VkPipelineColorBlendStateCreateInfo overlay_cbci{VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO};
            overlay_cbci.attachmentCount = 1;
            overlay_cbci.pAttachments = &overlay_blend;
            gpci.pColorBlendState = &overlay_cbci;
            gpci.renderPass = render_pass_;
            if (vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &pipeline_focus_overlay_) != VK_SUCCESS) {
                pipeline_focus_overlay_ = VK_NULL_HANDLE;
            }
            gpci.pColorBlendState = &cbci;
        }
        spec_vals[4] = 0;
        spec_vals[5] = periph_ycocg_spec;
        spec_vals[6] = VK_TRUE;
        if (vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &pipeline_single_warped_) != VK_SUCCESS) {
            pipeline_single_warped_ = VK_NULL_HANDLE;
        }
        if (focus_render_pass_ != VK_NULL_HANDLE) {
            spec_vals[4] = 3;
            gpci.renderPass = focus_render_pass_;
            if (vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &pipeline_single_warped_focus_) != VK_SUCCESS) {
                pipeline_single_warped_focus_ = VK_NULL_HANDLE;
            }
            gpci.renderPass = render_pass_;
        }
        spec_vals[4] = 0;
        spec_vals[6] = VK_FALSE;
    }
    vkDestroyShaderModule(device_, vert, nullptr);
    vkDestroyShaderModule(device_, frag, nullptr);
    if (pr != VK_SUCCESS) {
        error = "presenter: vkCreateGraphicsPipelines failed (" + std::to_string((int)pr) + ")";
        return false;
    }
    pipeline_focus_dual_chroma_ = focus_dual;
    CLOG("presenter: pipeline ready (split=%d focus_dual=%d focus_overlay=%d)",
         (pipeline_periph_ && pipeline_focus_) ? 1 : 0, focus_dual ? 1 : 0,
         pipeline_focus_overlay_ != VK_NULL_HANDLE ? 1 : 0);
    return true;
}

void Presenter::RecordBeforeDecode(VkCommandBuffer cmd, int start_view, int view_count) {
    const int s = IsDecodeCmd(cmd) ? decode_recording_plane_slot_ : recording_plane_slot_;
    const int end_view = (view_count < 0) ? view_count_ : std::min(view_count_, start_view + view_count);
    const VkImageLayout target = DecodeLayout(fragment_path_);
    const VkPipelineStageFlags dst_stage = fragment_path_ ?
        VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT : VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT;
    const VkAccessFlags dst_access = fragment_path_ ?
        VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT : VK_ACCESS_SHADER_WRITE_BIT;
    const bool has_contents = plane_layout_[s] != VK_IMAGE_LAYOUT_UNDEFINED;
    const VkPipelineStageFlags src_stage = !has_contents ? VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT :
        (VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT |
         (fragment_path_ ? VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT
                         : VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT));

    VkImageMemoryBarrier barriers[12]{};
    uint32_t count = 0;
    for (int v = std::max(0, start_view); v < end_view; v++) {
        for (int i = 0; i < 3; i++) {
            if (view_planes_[s][v][i].image == VK_NULL_HANDLE) continue;
            VkImageMemoryBarrier& b = barriers[count++];
            b.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
            b.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
            b.newLayout = target;
            b.srcAccessMask = 0;
            b.dstAccessMask = dst_access;
            b.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            b.image = view_planes_[s][v][i].image;
            b.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        }
    }
    if (count > 0) {
        vkCmdPipelineBarrier(cmd, src_stage, dst_stage, 0,
                             0, nullptr, 0, nullptr, count, barriers);
    }
}

void Presenter::RecordAfterDecode(VkCommandBuffer cmd, int start_view, int view_count) {
    const int s = IsDecodeCmd(cmd) ? decode_recording_plane_slot_ : recording_plane_slot_;
    const int end_view = (view_count < 0) ? view_count_ : std::min(view_count_, start_view + view_count);
    const VkImageLayout source = DecodeLayout(fragment_path_);
    const VkPipelineStageFlags src_stage = fragment_path_ ?
        VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT : VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT;
    const VkAccessFlags src_access = fragment_path_ ?
        VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT : VK_ACCESS_SHADER_WRITE_BIT;

    VkImageMemoryBarrier barriers[12]{};
    uint32_t count = 0;
    for (int v = std::max(0, start_view); v < end_view; v++) {
        for (int i = 0; i < 3; i++) {
            if (view_planes_[s][v][i].image == VK_NULL_HANDLE) continue;
            VkImageMemoryBarrier& b = barriers[count++];
            b.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
            b.oldLayout = source;
            b.newLayout = VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL;
            b.srcAccessMask = src_access;
            b.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
            b.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            b.image = view_planes_[s][v][i].image;
            b.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        }
    }
    if (count > 0) {
        vkCmdPipelineBarrier(cmd, src_stage, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0,
                             0, nullptr, 0, nullptr, count, barriers);
    }
}

bool Presenter::EnsureYuvStaging(int plane_slot, int view, VkDeviceSize needed_bytes) {
    if (plane_slot < 0 || plane_slot >= kPlaneSlots || view < 0 || view >= 4) return false;
    if (yuv_staging_[plane_slot][view] != VK_NULL_HANDLE &&
        yuv_staging_size_[plane_slot][view] >= needed_bytes) {
        return true;
    }
    DestroyYuvStaging(plane_slot, view);
    VkBufferCreateInfo bci{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    bci.size = needed_bytes;
    bci.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
    bci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    if (vkCreateBuffer(device_, &bci, nullptr, &yuv_staging_[plane_slot][view]) != VK_SUCCESS)
        return false;
    VkMemoryRequirements mr{};
    vkGetBufferMemoryRequirements(device_, yuv_staging_[plane_slot][view], &mr);
    const uint32_t mtype = FindMemoryType(
        physical_, mr.memoryTypeBits,
        VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    if (mtype == UINT32_MAX) {
        DestroyYuvStaging(plane_slot, view);
        return false;
    }
    VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    mai.allocationSize = mr.size;
    mai.memoryTypeIndex = mtype;
    if (vkAllocateMemory(device_, &mai, nullptr, &yuv_staging_mem_[plane_slot][view]) != VK_SUCCESS) {
        DestroyYuvStaging(plane_slot, view);
        return false;
    }
    if (vkBindBufferMemory(device_, yuv_staging_[plane_slot][view], yuv_staging_mem_[plane_slot][view], 0) != VK_SUCCESS ||
        vkMapMemory(device_, yuv_staging_mem_[plane_slot][view], 0, needed_bytes, 0, &yuv_staging_mapped_[plane_slot][view]) != VK_SUCCESS) {
        DestroyYuvStaging(plane_slot, view);
        return false;
    }
    yuv_staging_size_[plane_slot][view] = needed_bytes;
    return true;
}

void Presenter::DestroyYuvStaging(int plane_slot, int view) {
    if (plane_slot < 0 || plane_slot >= kPlaneSlots || view < 0 || view >= 4) return;
    if (yuv_staging_mapped_[plane_slot][view] && yuv_staging_mem_[plane_slot][view] != VK_NULL_HANDLE) {
        vkUnmapMemory(device_, yuv_staging_mem_[plane_slot][view]);
        yuv_staging_mapped_[plane_slot][view] = nullptr;
    }
    if (yuv_staging_[plane_slot][view] != VK_NULL_HANDLE) {
        vkDestroyBuffer(device_, yuv_staging_[plane_slot][view], nullptr);
        yuv_staging_[plane_slot][view] = VK_NULL_HANDLE;
    }
    if (yuv_staging_mem_[plane_slot][view] != VK_NULL_HANDLE) {
        vkFreeMemory(device_, yuv_staging_mem_[plane_slot][view], nullptr);
        yuv_staging_mem_[plane_slot][view] = VK_NULL_HANDLE;
    }
    yuv_staging_size_[plane_slot][view] = 0;
}

bool Presenter::UploadYuv420View(VkCommandBuffer cmd, int plane_slot, int view,
                                 const uint8_t* y_ptr, int y_stride,
                                 const uint8_t* uv_ptr, int uv_stride,
                                 const uint8_t* v_ptr, int v_stride,
                                 bool is_semi_planar, uint32_t src_w, uint32_t src_h) {
    if (plane_slot < 0 || plane_slot >= kPlaneSlots || view < 0 || view >= view_count_) return false;
    if (!y_ptr || !uv_ptr) return false;
    const Plane& py = view_planes_[plane_slot][view][0];
    const Plane& pu = view_planes_[plane_slot][view][1];
    const Plane& pv = view_planes_[plane_slot][view][2];
    if (py.image == VK_NULL_HANDLE || pu.image == VK_NULL_HANDLE) return false;

    const bool dual_dst = (pv.image == VK_NULL_HANDLE);
    const uint32_t copy_w = std::min(py.width, src_w);
    const uint32_t copy_h = std::min(py.height, src_h);
    const uint32_t copy_cw = std::min(pu.width, (copy_w + 1) / 2);
    const uint32_t copy_ch = std::min(pu.height, (copy_h + 1) / 2);

    const VkDeviceSize y_bytes = static_cast<VkDeviceSize>(py.width) * py.height;
    const VkDeviceSize uv_offset = (y_bytes + 15u) & ~VkDeviceSize(15u);
    const VkDeviceSize u_plane_bytes = static_cast<VkDeviceSize>(pu.width) * pu.height;
    const VkDeviceSize v_offset = (uv_offset + (dual_dst ? u_plane_bytes * 2u : u_plane_bytes) + 15u) & ~VkDeviceSize(15u);
    const VkDeviceSize total_bytes = dual_dst ? (uv_offset + u_plane_bytes * 2u) : (v_offset + u_plane_bytes);
    if (!EnsureYuvStaging(plane_slot, view, total_bytes)) return false;

    uint8_t* dst_base = static_cast<uint8_t*>(yuv_staging_mapped_[plane_slot][view]);
    // Copy Y plane (fast single bulk memcpy when tightly packed)
    if (y_stride == static_cast<int>(py.width) && copy_w == py.width) {
        std::memcpy(dst_base, y_ptr, static_cast<size_t>(copy_h) * py.width);
    } else {
        for (uint32_t r = 0; r < copy_h; ++r) {
            std::memcpy(dst_base + static_cast<size_t>(r) * py.width,
                        y_ptr + static_cast<size_t>(r) * y_stride, copy_w);
        }
    }
    if (dual_dst) {
        uint8_t* dst_uv = dst_base + uv_offset;
        if (is_semi_planar) {
            if (uv_stride == static_cast<int>(pu.width * 2u) && copy_cw == pu.width) {
                std::memcpy(dst_uv, uv_ptr, static_cast<size_t>(copy_ch) * pu.width * 2u);
            } else {
                for (uint32_t r = 0; r < copy_ch; ++r) {
                    std::memcpy(dst_uv + static_cast<size_t>(r) * pu.width * 2u,
                                uv_ptr + static_cast<size_t>(r) * uv_stride, copy_cw * 2u);
                }
            }
        } else if (v_ptr) {
            for (uint32_t r = 0; r < copy_ch; ++r) {
                const uint8_t* su = uv_ptr + static_cast<size_t>(r) * uv_stride;
                const uint8_t* sv = v_ptr + static_cast<size_t>(r) * v_stride;
                uint8_t* duv = dst_uv + static_cast<size_t>(r) * pu.width * 2u;
                for (uint32_t c = 0; c < copy_cw; ++c) {
                    duv[c * 2u] = su[c];
                    duv[c * 2u + 1u] = sv[c];
                }
            }
        }
    } else {
        uint8_t* dst_u = dst_base + uv_offset;
        uint8_t* dst_v = dst_base + v_offset;
        if (is_semi_planar) {
            for (uint32_t r = 0; r < copy_ch; ++r) {
                const uint8_t* suv = uv_ptr + static_cast<size_t>(r) * uv_stride;
                uint8_t* du = dst_u + static_cast<size_t>(r) * pu.width;
                uint8_t* dv = dst_v + static_cast<size_t>(r) * pv.width;
                for (uint32_t c = 0; c < copy_cw; ++c) {
                    du[c] = suv[c * 2u];
                    dv[c] = suv[c * 2u + 1u];
                }
            }
        } else if (v_ptr) {
            for (uint32_t r = 0; r < copy_ch; ++r) {
                std::memcpy(dst_u + static_cast<size_t>(r) * pu.width,
                            uv_ptr + static_cast<size_t>(r) * uv_stride, copy_cw);
                std::memcpy(dst_v + static_cast<size_t>(r) * pv.width,
                            v_ptr + static_cast<size_t>(r) * v_stride, copy_cw);
            }
        }
    }

    const VkImageLayout dec_layout = DecodeLayout(fragment_path_);
    VkImageMemoryBarrier pre[3]{};
    uint32_t bcount = 0;
    for (int i = 0; i < 3; ++i) {
        if (view_planes_[plane_slot][view][i].image == VK_NULL_HANDLE) continue;
        VkImageMemoryBarrier& b = pre[bcount++];
        b.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
        b.oldLayout = dec_layout;
        b.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        b.srcAccessMask = 0;
        b.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        b.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        b.image = view_planes_[plane_slot][view][i].image;
        b.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    }
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                         0, 0, nullptr, 0, nullptr, bcount, pre);

    VkBufferImageCopy reg_y{};
    reg_y.bufferOffset = 0;
    reg_y.bufferRowLength = py.width;
    reg_y.bufferImageHeight = py.height;
    reg_y.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
    reg_y.imageExtent = {copy_w, copy_h, 1};
    vkCmdCopyBufferToImage(cmd, yuv_staging_[plane_slot][view], py.image,
                           VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &reg_y);

    VkBufferImageCopy reg_u{};
    reg_u.bufferOffset = uv_offset;
    reg_u.bufferRowLength = pu.width;
    reg_u.bufferImageHeight = pu.height;
    reg_u.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
    reg_u.imageExtent = {copy_cw, copy_ch, 1};
    vkCmdCopyBufferToImage(cmd, yuv_staging_[plane_slot][view], pu.image,
                           VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &reg_u);

    if (!dual_dst) {
        VkBufferImageCopy reg_v{};
        reg_v.bufferOffset = v_offset;
        reg_v.bufferRowLength = pv.width;
        reg_v.bufferImageHeight = pv.height;
        reg_v.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
        reg_v.imageExtent = {copy_cw, copy_ch, 1};
        vkCmdCopyBufferToImage(cmd, yuv_staging_[plane_slot][view], pv.image,
                               VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &reg_v);
    }

    VkImageMemoryBarrier post[3]{};
    for (uint32_t i = 0; i < bcount; ++i) {
        post[i] = pre[i];
        post[i].oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        post[i].newLayout = dec_layout;
        post[i].srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        post[i].dstAccessMask = VK_ACCESS_SHADER_WRITE_BIT;
    }
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                         0, 0, nullptr, 0, nullptr, bcount, post);
    return true;
}

bool Presenter::RecordEye(VkCommandBuffer cmd, VkImage eye_image, uint32_t width, uint32_t height,
                          uint32_t eye, VkImage fdm_image, bool periph_only,
                          uint32_t viewport_w, uint32_t viewport_h) {
    const uint32_t render_w = (viewport_w >= 2 && viewport_w <= width) ? viewport_w : width;
    const uint32_t render_h = (viewport_h >= 2 && viewport_h <= height) ? viewport_h : height;
    // 8-pixel guard band past (render_w, render_h) so OpenXR compositor bilinear/distortion
    // filtering never samples leftover FlashIn white pixels or stale pre-resize pixels
    // sitting outside subImage.imageRect on the right/bottom edges.
    constexpr uint32_t kEdgeGuardPx = 8u;
    const uint32_t pad_w = std::min(width, render_w + kEdgeGuardPx);
    const uint32_t pad_h = std::min(height, render_h + kEdgeGuardPx);

    const uint32_t eye_idx = eye & 1u;
    if ((last_render_w_[eye_idx] > 0 && render_w < last_render_w_[eye_idx]) ||
        (last_render_h_[eye_idx] > 0 && render_h < last_render_h_[eye_idx])) {
        outer_clear_frames_[eye_idx] = 4u;
    }
    last_render_w_[eye_idx] = render_w;
    last_render_h_[eye_idx] = render_h;

    const bool do_outer_clear = (outer_clear_frames_[eye_idx] > 0) && (pad_w < width || pad_h < height);
    if (outer_clear_frames_[eye_idx] > 0) {
        --outer_clear_frames_[eye_idx];
    }

    // The render pass handles UNDEFINED -> COLOR_ATTACHMENT_OPTIMAL (loadOp = DONT_CARE) and
    // leaves the eye image in COLOR_ATTACHMENT_OPTIMAL as required at xrEndFrame.
    VkRenderPassBeginInfo rbi{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO};
    rbi.renderPass = render_pass_;
    rbi.renderArea = {{0, 0}, do_outer_clear ? VkExtent2D{width, height} : VkExtent2D{pad_w, pad_h}};
    rbi.clearValueCount = 0;
    rbi.pClearValues = nullptr;

        // A framebuffer targets a specific (swapchain image) view, so they are cached per
        // VkImage and created on first use. The runtime's images are stable for the session.
    auto it = eye_framebuffers_.find(eye_image);
    VkFramebuffer fb = VK_NULL_HANDLE;
    if (it == eye_framebuffers_.end()) {
        VkImageViewCreateInfo vci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        vci.image = eye_image;
        vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vci.format = format_;
        vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        VkImageView view = VK_NULL_HANDLE;
        if (vkCreateImageView(device_, &vci, nullptr, &view) != VK_SUCCESS) {
            CLOG("presenter: eye image view failed");
                        return false;
        }
        VkImageView fdm_view = VK_NULL_HANDLE;
        const bool use_fdm = foveation_fdm_ || direct_fdm_;
        const VkImage effective_fdm = foveation_fdm_ ? fdm_image : (direct_fdm_ ? direct_fdm_images_[eye & 1] : VK_NULL_HANDLE);
        if (use_fdm) {
            if (effective_fdm == VK_NULL_HANDLE) {
                CLOG("presenter: foveation FDM active but fdm_image is null");
                vkDestroyImageView(device_, view, nullptr);
                return false;
            }
            VkImageViewCreateInfo fvci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
            fvci.image = effective_fdm;
            fvci.viewType = VK_IMAGE_VIEW_TYPE_2D;
            fvci.format = VK_FORMAT_R8G8_UNORM;
            fvci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            if (vkCreateImageView(device_, &fvci, nullptr, &fdm_view) != VK_SUCCESS) {
                CLOG("presenter: eye fdm image view failed");
                vkDestroyImageView(device_, view, nullptr);
                return false;
            }
        }
        const VkImageView fb_attachments[2] = {view, fdm_view};
        VkFramebufferCreateInfo fci{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO};
        fci.renderPass = render_pass_;
        fci.attachmentCount = use_fdm ? 2u : 1u;
        fci.pAttachments = fb_attachments;
        fci.width = width;
        fci.height = height;
        fci.layers = 1;
        if (vkCreateFramebuffer(device_, &fci, nullptr, &fb) != VK_SUCCESS) {
            CLOG("presenter: eye framebuffer failed");
            if (fdm_view != VK_NULL_HANDLE) vkDestroyImageView(device_, fdm_view, nullptr);
            vkDestroyImageView(device_, view, nullptr);
                        return false;
        }
        eye_framebuffers_[eye_image] = {view, fdm_view, fb};
    } else {
        fb = it->second.framebuffer;
    }
    if (direct_fdm_ && !foveation_fdm_) {
        UpdateDirectFdmIfNeeded(cmd, eye, /*all_half_density=*/periph_only);
    }
    rbi.framebuffer = fb;

    // Acquire foreign DMA-BUF ownership once per draw command buffer (before Eye 0's
    // render pass); SubmitAndWait() emits the paired release back to FOREIGN_EXT after Eye 1.
    const int pre_eye_slot = (periph_only || hybrid_periph_stereo_) ? recording_periph_slot_ : recording_plane_slot_;
    const DirectAhbSlotInfo& pre_ahb = direct_ahb_slots_[pre_eye_slot % kPlaneSlots];
    if ((single_warped_stereo_ || hybrid_periph_stereo_) &&
        direct_ahb_pipeline_ != VK_NULL_HANDLE && pre_ahb.bound &&
        pre_ahb.foreign_transfer && pre_ahb.image != VK_NULL_HANDLE &&
        recording_foreign_image_ != pre_ahb.image) {
#ifdef VK_QUEUE_FAMILY_FOREIGN_EXT
        VkImageMemoryBarrier acq{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        acq.srcAccessMask = 0;
        acq.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
        acq.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
        acq.newLayout = VK_IMAGE_LAYOUT_GENERAL;
        acq.srcQueueFamilyIndex = VK_QUEUE_FAMILY_FOREIGN_EXT;
        acq.dstQueueFamilyIndex = queue_family_;
        acq.image = pre_ahb.image;
        acq.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdPipelineBarrier(cmd,
                             VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                             VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &acq);
        recording_foreign_image_ = pre_ahb.image;
#endif
    }

    vkCmdBeginRenderPass(cmd, &rbi, VK_SUBPASS_CONTENTS_INLINE);
    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_);
    const int eye_slot = (periph_only || hybrid_periph_stereo_) ? recording_periph_slot_ : recording_plane_slot_;
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_layout_, 0, 1,
                            &eye_descriptor_sets_[eye_slot][eye & 1], 0, nullptr);

    float uv_offset_x = 0.0f;
    float uv_scale_x = 1.0f;
    uint32_t region_width = canvas_width_;
    if (layout_ == Layout::SideBySide) {
        uv_scale_x = 0.5f;
        uv_offset_x = (eye == 0) ? 0.0f : 0.5f;
        region_width = canvas_width_ / 2;
    }
    const float* focus = focus_regions_[eye & 1];
    const EyeOptics& opt = eye_optics_[eye & 1];
    auto rotate_vec = [](const float q[4], const float v[3], float out[3]) {
        const float tx = 2.0f * (q[1] * v[2] - q[2] * v[1]);
        const float ty = 2.0f * (q[2] * v[0] - q[0] * v[2]);
        const float tz = 2.0f * (q[0] * v[1] - q[1] * v[0]);
        out[0] = v[0] + q[3] * tx + (q[1] * tz - q[2] * ty);
        out[1] = v[1] + q[3] * ty + (q[2] * tx - q[0] * tz);
        out[2] = v[2] + q[3] * tz + (q[0] * ty - q[1] * tx);
    };
    const float tan_l = tanf(opt.fov[0]);
    const float tan_r = tanf(opt.fov[1]);
    const float tan_u = tanf(opt.fov[2]);
    const float tan_d = tanf(opt.fov[3]);
    const float span_x = (tan_r - tan_l) > 0.01f ? (tan_r - tan_l) : 1.0f;
    const float span_y = (tan_u - tan_d) > 0.01f ? (tan_u - tan_d) : 1.0f;

    float aspect = (canvas_height_ > 0) ? float(canvas_width_) / float(canvas_height_) : (16.0f / 9.0f);
    if (aspect < 0.5f) aspect = 0.5f;
    if (aspect > 3.5f) aspect = 3.5f;
    float mono_h = 2.1f;
    float mono_w = mono_h * aspect;
    if (mono_w > 3.8f) {
        mono_w = 3.8f;
        mono_h = mono_w / aspect;
    }

    struct RegionPush {
        float periph_offset[2];
        float periph_scale[2];
        float focus_offset[2];
        float focus_scale[2];
        float basis_c[4];
        float basis_rx[4];
        float basis_ry[4];
        float mono_eye_dist[4];
        float mono_inv_half[4];
        float dim_factor;
    } region{};
    const DirectAhbSlotInfo& ahb_slot = direct_ahb_slots_[eye_slot % kPlaneSlots];
    const bool direct_ahb_ready = (direct_ahb_pipeline_ != VK_NULL_HANDLE &&
                                   ahb_slot.bound &&
                                   direct_ahb_ds_[eye_slot % kPlaneSlots][eye & 1] != VK_NULL_HANDLE);
    const bool use_single_warped_direct_ahb = single_warped_stereo_ && direct_ahb_ready;
    const bool use_hybrid_direct_ahb = hybrid_periph_stereo_ && direct_ahb_ready;
    const bool use_direct_ahb = use_single_warped_direct_ahb || use_hybrid_direct_ahb;
    const bool use_single_warped = use_single_warped_direct_ahb || (single_warped_stereo_ && pipeline_single_warped_ != VK_NULL_HANDLE);
    float ahb_uv_sx = 1.0f;
    float ahb_uv_sy = 1.0f;
    if (use_direct_ahb && ahb_slot.ahb_w > 0 && ahb_slot.ahb_h > 0) {
        ahb_uv_sx = std::min(1.0f, float(ahb_slot.active_w) / float(ahb_slot.ahb_w));
        ahb_uv_sy = std::min(1.0f, float(ahb_slot.active_h) / float(ahb_slot.ahb_h));
    }
    const bool stereo_periph_packed = use_single_warped || hybrid_periph_stereo_;
    region.periph_offset[0] = stereo_periph_packed ? ((eye == 0) ? 0.0f : (0.5f * ahb_uv_sx)) : uv_offset_x;
    region.periph_offset[1] = 0.0f;
    region.periph_scale[0] = stereo_periph_packed ? (0.5f * ahb_uv_sx) : uv_scale_x;
    region.periph_scale[1] = use_direct_ahb ? ahb_uv_sy : 1.0f;
    if (use_single_warped) {
        region.focus_offset[0] = (eye == 0) ? active_warp_params_.left_ax : active_warp_params_.right_ax;
        region.focus_offset[1] = (eye == 0) ? active_warp_params_.left_ay : active_warp_params_.right_ay;
        region.focus_scale[0]  = active_warp_params_.density_x;
        region.focus_scale[1]  = active_warp_params_.density_y;
    } else if (use_hybrid_direct_ahb) {
        // Hybrid View 0 is unwarped packed side-by-side stereo: pass exact 1:1 identity warp.
        region.focus_offset[0] = 0.0f;
        region.focus_offset[1] = 0.0f;
        region.focus_scale[0]  = 1.0f;
        region.focus_scale[1]  = 1.0f;
    } else {
        region.focus_offset[0] = (layout_ == Layout::Foveated) ? focus[0] : 0.0f;
        region.focus_offset[1] = (layout_ == Layout::Foveated) ? focus[1] : 0.0f;
        region.focus_scale[0] = (layout_ == Layout::Foveated) ? focus[2] : 0.0f;
        region.focus_scale[1] = (layout_ == Layout::Foveated) ? focus[3] : 0.0f;
    }
    const float rc_eye[3] = {0.5f * (tan_r + tan_l), 0.5f * (tan_u + tan_d), -1.0f};
    const float rx_eye[3] = {0.5f * span_x, 0.0f, 0.0f};
    const float ry_eye[3] = {0.0f, -0.5f * span_y, 0.0f};
    rotate_vec(opt.rel_quat, rc_eye, region.basis_c);
    rotate_vec(opt.rel_quat, rx_eye, region.basis_rx);
    rotate_vec(opt.rel_quat, ry_eye, region.basis_ry);
    if (use_direct_ahb && ahb_slot.ahb_w > 0 && ahb_slot.ahb_h > 0) {
        region.mono_eye_dist[0] = 1.0f / float(ahb_slot.ahb_w);
        region.mono_eye_dist[1] = 1.0f / float(ahb_slot.ahb_h);
        region.mono_eye_dist[2] = (float(ahb_slot.active_w) - 0.5f) / float(ahb_slot.ahb_w);
        region.mono_eye_dist[3] = (float(ahb_slot.active_h) - 0.5f) / float(ahb_slot.ahb_h);
    } else {
        region.mono_eye_dist[0] = opt.head_offset[0];
        region.mono_eye_dist[1] = opt.head_offset[1];
        region.mono_eye_dist[2] = opt.head_offset[2];
        region.mono_eye_dist[3] = (layout_ == Layout::Mono) ? 3.0f : 0.0f;
    }
    const float k_base = luma_sharpen_.load(std::memory_order_relaxed) ? 0.22f : 0.0f;
    float k_periph = k_base;
    if (layout_ == Layout::Foveated && canvas_width_ > 0 && periph_w_ > 0) {
        const float eye_periph_w = hybrid_periph_stereo_ ? (float(periph_w_) * 0.5f) : float(periph_w_);
        const float p_scale = eye_periph_w / float(std::max<uint32_t>(1u, canvas_width_ / 2u));
        const float t = std::clamp((p_scale - 0.35f) / 0.35f, 0.0f, 1.0f);
        k_periph = k_base * t;
    }
    // Dynamic GPU-headroom peripheral CAS gate: back off peripheral sharpening smoothly when
    // total GPU load (decode + draw) exceeds 45% of the frame period, and snap tiny values to 0
    // so the fragment shader takes the 1-tap fast path instead of 5 texture fetches.
    if (k_periph > 0.0f) {
        const float gpu_util = float(gpu_decode_busy_ms() + gpu_draw_ms_) / std::max(frame_period_ms_, 1.0f);
        const float cas_budget_scale = std::clamp((0.60f - gpu_util) / 0.15f, 0.0f, 1.0f);
        k_periph *= cas_budget_scale;
        if (k_periph < 0.04f) {
            k_periph = 0.0f;
        }
    }
    if (hybrid_periph_stereo_ && periph_only) {
        // Keep Layer 0 HEVC periphery clean and noise-free while Layer 1 PyroWave Focus carries all sharpening.
        k_periph = 0.0f;
    }
    region.basis_c[3] = k_periph;
    region.basis_rx[3] = (mv_view_[recording_plane_slot_ & 1][eye & 1] != VK_NULL_HANDLE) ? reproj_warp_factor_ : 0.0f;
    region.basis_ry[3] = use_single_warped ? active_warp_params_.effective_fovea_x() : (use_hybrid_direct_ahb ? 0.5f : 0.0f);
    region.mono_inv_half[0] = use_single_warped ? active_warp_params_.effective_fovea_x() : (use_hybrid_direct_ahb ? 0.5f : (1.0f / mono_w));
    region.mono_inv_half[1] = use_single_warped ? active_warp_params_.effective_fovea_y() : (use_hybrid_direct_ahb ? 0.5f : (1.0f / mono_h));
    region.mono_inv_half[2] = std::clamp(white_fade_, 0.0f, 1.0f);
    region.mono_inv_half[3] = (use_hybrid_direct_ahb || (use_single_warped && active_warp_params_.pc_cas_applied)) ? 0.0f : k_base;
    region.dim_factor = dim_factor_;

    // Expand VkViewport to (pad_w, pad_h) so Vulkan's NDC clip volume does not clip the
    // 8-pixel guard band before rasterization, and compensate push-constant UVs so every
    // pixel inside [0, render_w) x [0, render_h) samples the exact same texel while the
    // guard band evaluates UV > 1.0 and clamps to 0.999 in yuv2rgb.frag.
    if (layout_ != Layout::Mono && !use_single_warped && !use_hybrid_direct_ahb && (pad_w != render_w || pad_h != render_h)) {
        const float sx = static_cast<float>(pad_w) / static_cast<float>(render_w);
        const float sy = static_cast<float>(pad_h) / static_cast<float>(render_h);
        region.periph_scale[0] *= sx;
        region.periph_scale[1] *= sy;
        region.focus_offset[0] /= sx;
        region.focus_offset[1] /= sy;
        region.focus_scale[0]  /= sx;
        region.focus_scale[1]  /= sy;
    } else if (use_single_warped || use_hybrid_direct_ahb) {
        // Pass exact guard-band UV scale in basis_c.xy (unused outside Mono) so
        // [0, render_w) x [0, render_h) maps to exact [0, 1] x [0, 1] on Layer 0,
        // aligning Layer 0 with OpenXR Layer 1 Focus to 0.0 pixels.
        region.basis_c[0] = (render_w > 0) ? (static_cast<float>(pad_w) / static_cast<float>(render_w)) : 1.0f;
        region.basis_c[1] = (render_h > 0) ? (static_cast<float>(pad_h) / static_cast<float>(render_h)) : 1.0f;
    }

    // Fill the WHOLE eye (plus the clamped 8-pixel guard band when rendering a sub-rect).
    VkViewport viewport{0.0f, 0.0f, (float)pad_w, (float)pad_h, 0.0f, 1.0f};
    vkCmdSetViewport(cmd, 0, 1, &viewport);
    (void)region_width;

    if (use_direct_ahb) {
        region.basis_c[3] = 0.0f; // Layer 0 full/peripheral eye pass
        if (periph_only) {
            // Layer 1 renders the sharp fovea; keep Layer 0 1-tap and still draw continuously
            // across the full eye (render_pass_ uses LOAD_OP_DONT_CARE, so skipping the fovea
            // interior leaves stale swapchain tiles that flash during eye-tracked saccades).
            region.mono_inv_half[3] = 0.0f;
        }
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, direct_ahb_pipeline_);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, direct_ahb_pipe_layout_, 0, 1,
                                &direct_ahb_ds_[eye_slot % kPlaneSlots][eye & 1], 0, nullptr);
        vkCmdPushConstants(cmd, direct_ahb_pipe_layout_,
                           VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                           0, sizeof(region), &region);

        // Single-layer Hybrid compositing (e.g. Steam Frame or single-layer fallback): split into
        // 3 non-overlapping zones so the opaque inner Focus core is shaded once without blending
        // (2-layer periph_only still draws continuous full-eye for LOAD_OP_DONT_CARE safety).
        const bool single_layer_hybrid = (use_hybrid_direct_ahb && !periph_only && layout_ == Layout::Foveated &&
                                          pipeline_focus_overlay_ != VK_NULL_HANDLE &&
                                          focus[2] > 0.01f && focus[3] > 0.01f && render_w >= 2 && render_h >= 2);
        bool used_three_zone = false;
        if (single_layer_hybrid) {
            const float fx_px = focus[0] * float(render_w);
            const float fy_px = focus[1] * float(render_h);
            const float fw_px = focus[2] * float(render_w);
            const float fh_px = focus[3] * float(render_h);
            const int32_t W = static_cast<int32_t>(render_w);
            const int32_t H = static_cast<int32_t>(render_h);
            const int32_t PW = static_cast<int32_t>(pad_w);
            const int32_t PH = static_cast<int32_t>(pad_h);
            const int32_t sx0 = std::clamp(static_cast<int32_t>(std::floor(fx_px)), 0, W);
            const int32_t sy0 = std::clamp(static_cast<int32_t>(std::floor(fy_px)), 0, H);
            const int32_t sx1 = std::clamp(static_cast<int32_t>(std::ceil(fx_px + fw_px)), sx0, W);
            const int32_t sy1 = std::clamp(static_cast<int32_t>(std::ceil(fy_px + fh_px)), sy0, H);

            auto draw_sc = [&](int32_t x, int32_t y, int32_t w, int32_t h) {
                if (w <= 0 || h <= 0) return;
                VkRect2D sc{{x, y}, {static_cast<uint32_t>(w), static_cast<uint32_t>(h)}};
                vkCmdSetScissor(cmd, 0, 1, &sc);
                vkCmdDraw(cmd, 3, 1, 0, 0);
            };

            if (sx1 > sx0 && sy1 > sy0) {
                // Inset strictly inside the elliptical alpha==1.0 core (r <= 0.55 => inscribed square
                // |u - 0.5| <= 0.55 / (2*sqrt(2)) = 0.1944 => margin >= 0.31) so no semi-transparent pixel is skipped.
                const float eye_pw = std::max(1.0f, float(periph_w_) * 0.5f);
                const float eye_ph = std::max(1.0f, float(periph_h_));
                const float margin_u = std::max(0.31f, 3.0f / std::max(eye_pw * focus[2], 1.0f));
                const float margin_v = std::max(0.31f, 3.0f / std::max(eye_ph * focus[3], 1.0f));
                const int32_t cx0 = std::clamp(static_cast<int32_t>(std::ceil(fx_px + margin_u * fw_px)), sx0, sx1);
                const int32_t cy0 = std::clamp(static_cast<int32_t>(std::ceil(fy_px + margin_v * fh_px)), sy0, sy1);
                const int32_t cx1 = std::clamp(static_cast<int32_t>(std::floor(fx_px + (1.0f - margin_u) * fw_px)), cx0, sx1);
                const int32_t cy1 = std::clamp(static_cast<int32_t>(std::floor(fy_px + (1.0f - margin_v) * fh_px)), cy0, sy1);

                if (pipeline_focus_ != VK_NULL_HANDLE && cx1 > cx0 && cy1 > cy0) {
                    used_three_zone = true;
                    // Zone 1: Periphery AHB outside opaque Focus core (still covers the 4 thin feather strips).
                    draw_sc(0, 0, PW, cy0);
                    draw_sc(0, cy1, PW, PH - cy1);
                    draw_sc(0, cy0, cx0, cy1 - cy0);
                    draw_sc(cx1, cy0, PW - cx1, cy1 - cy0);

                    VkViewport focus_vp{fx_px, fy_px, fw_px, fh_px, 0.0f, 1.0f};
                    vkCmdSetViewport(cmd, 0, 1, &focus_vp);
                    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_layout_, 0, 1,
                                            &eye_descriptor_sets_[recording_plane_slot_][eye & 1], 0, nullptr);

                    // Zone 2: Opaque inner Focus core (kPassMode == 2, blend disabled, exact 1:1 UV in focus_vp).
                    RegionPush opaque_focus_reg{};
                    opaque_focus_reg.periph_scale[0] = 1.0f;
                    opaque_focus_reg.periph_scale[1] = 1.0f;
                    opaque_focus_reg.focus_offset[0] = 0.0f;
                    opaque_focus_reg.focus_offset[1] = 0.0f;
                    opaque_focus_reg.focus_scale[0]  = 1.0f;
                    opaque_focus_reg.focus_scale[1]  = 1.0f;
                    opaque_focus_reg.basis_rx[3]     = 0.0f; // Never pixel-warp high-res focus
                    opaque_focus_reg.mono_inv_half[2] = std::clamp(white_fade_, 0.0f, 1.0f);
                    opaque_focus_reg.mono_inv_half[3] = k_base;
                    opaque_focus_reg.dim_factor       = dim_factor_;
                    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_focus_);
                    vkCmdPushConstants(cmd, pipeline_layout_,
                                       VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                                       0, sizeof(opaque_focus_reg), &opaque_focus_reg);
                    draw_sc(cx0, cy0, cx1 - cx0, cy1 - cy0);

                    // Zone 3: Alpha-blended feather border strictly on the 4 thin edge strips.
                    RegionPush focus_reg{};
                    focus_reg.periph_scale[0] = 1.0f;
                    focus_reg.periph_scale[1] = 1.0f;
                    focus_reg.focus_offset[0] = focus[0];
                    focus_reg.focus_offset[1] = focus[1];
                    focus_reg.focus_scale[0]  = focus[2];
                    focus_reg.focus_scale[1]  = focus[3];
                    focus_reg.basis_rx[3]     = (mv_view_[recording_plane_slot_ & 1][eye & 1] != VK_NULL_HANDLE) ? reproj_warp_factor_ : 0.0f;
                    focus_reg.mono_inv_half[2] = std::clamp(white_fade_, 0.0f, 1.0f);
                    focus_reg.mono_inv_half[3] = k_base;
                    focus_reg.dim_factor       = dim_factor_;
                    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_focus_overlay_);
                    vkCmdPushConstants(cmd, pipeline_layout_,
                                       VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                                       0, sizeof(focus_reg), &focus_reg);
                    draw_sc(sx0, sy0, sx1 - sx0, cy0 - sy0);
                    draw_sc(sx0, cy1, sx1 - sx0, sy1 - cy1);
                    draw_sc(sx0, cy0, cx0 - sx0, cy1 - cy0);
                    draw_sc(cx1, cy0, sx1 - cx1, cy1 - cy0);
                }
            }
        }
        if (!used_three_zone) {
            VkRect2D scissor{{0, 0}, {pad_w, pad_h}};
            vkCmdSetScissor(cmd, 0, 1, &scissor);
            vkCmdDraw(cmd, 3, 1, 0, 0);
            if (single_layer_hybrid) {
                const float fx_px = focus[0] * float(render_w);
                const float fy_px = focus[1] * float(render_h);
                const float fw_px = focus[2] * float(render_w);
                const float fh_px = focus[3] * float(render_h);
                const int32_t sx0 = std::clamp(static_cast<int32_t>(std::floor(fx_px)), 0, static_cast<int32_t>(render_w));
                const int32_t sy0 = std::clamp(static_cast<int32_t>(std::floor(fy_px)), 0, static_cast<int32_t>(render_h));
                const int32_t sx1 = std::clamp(static_cast<int32_t>(std::ceil(fx_px + fw_px)), sx0, static_cast<int32_t>(render_w));
                const int32_t sy1 = std::clamp(static_cast<int32_t>(std::ceil(fy_px + fh_px)), sy0, static_cast<int32_t>(render_h));
                if (sx1 > sx0 && sy1 > sy0) {
                    RegionPush focus_reg{};
                    focus_reg.periph_scale[0] = 1.0f;
                    focus_reg.periph_scale[1] = 1.0f;
                    focus_reg.focus_offset[0] = focus[0];
                    focus_reg.focus_offset[1] = focus[1];
                    focus_reg.focus_scale[0]  = focus[2];
                    focus_reg.focus_scale[1]  = focus[3];
                    focus_reg.basis_rx[3]     = (mv_view_[recording_plane_slot_ & 1][eye & 1] != VK_NULL_HANDLE) ? reproj_warp_factor_ : 0.0f;
                    focus_reg.mono_inv_half[2] = std::clamp(white_fade_, 0.0f, 1.0f);
                    focus_reg.mono_inv_half[3] = k_base;
                    focus_reg.dim_factor       = dim_factor_;
                    VkViewport focus_vp{fx_px, fy_px, fw_px, fh_px, 0.0f, 1.0f};
                    VkRect2D focus_sc{{sx0, sy0}, {static_cast<uint32_t>(sx1 - sx0), static_cast<uint32_t>(sy1 - sy0)}};
                    vkCmdSetViewport(cmd, 0, 1, &focus_vp);
                    vkCmdSetScissor(cmd, 0, 1, &focus_sc);
                    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_focus_overlay_);
                    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_layout_, 0, 1,
                                            &eye_descriptor_sets_[recording_plane_slot_][eye & 1], 0, nullptr);
                    vkCmdPushConstants(cmd, pipeline_layout_,
                                       VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                                       0, sizeof(focus_reg), &focus_reg);
                    vkCmdDraw(cmd, 3, 1, 0, 0);
                }
            }
        }
    } else if (use_single_warped) {
        if (periph_only) {
            // Layer 1 renders the sharp fovea; keep Layer 0 1-tap.
            region.mono_inv_half[3] = 0.0f;
        }
        vkCmdPushConstants(cmd, pipeline_layout_,
                           VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                           0, sizeof(region), &region);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_single_warped_);
        VkRect2D scissor{{0, 0}, {pad_w, pad_h}};
        vkCmdSetScissor(cmd, 0, 1, &scissor);
        vkCmdDraw(cmd, 3, 1, 0, 0);
    } else {
        vkCmdPushConstants(cmd, pipeline_layout_,
                           VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                           0, sizeof(region), &region);
        if (periph_only && layout_ == Layout::Foveated && pipeline_periph_ != VK_NULL_HANDLE) {
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_periph_);
        const int32_t W = (int32_t)render_w;
        const int32_t H = (int32_t)render_h;
        const int32_t PW = (int32_t)pad_w;
        const int32_t PH = (int32_t)pad_h;
        // Never leave a LOAD_OP_DONT_CARE scissor hole inside Layer 0 when falling back to
        // in-eye HUD blending (without Layer 2), or the HUD blends over stale swapchain tiles.
        const bool in_eye_hud = hud_visible_.load(std::memory_order_relaxed) && !hud_quad_mode_;
        if (!in_eye_hud && focus[2] > 0.12f && focus[3] > 0.12f && periph_w_ > 0 && periph_h_ > 0) {
            // Scissor out only the inscribed square strictly inside Layer 1's elliptical alpha==1.0 core
            // (r <= 0.55 => margin >= 0.31) so Layer 0 remains continuous beneath the entire radial feather.
            const float eye_pw = hybrid_periph_stereo_ ? (float(periph_w_) * 0.5f) : float(periph_w_);
            const float margin_u = std::max(0.31f, 3.0f / std::max(eye_pw * focus[2], 1.0f));
            const float margin_v = std::max(0.31f, 3.0f / std::max(float(periph_h_) * focus[3], 1.0f));
            const int32_t cx0 = std::clamp((int32_t)std::ceil((focus[0] + margin_u * focus[2]) * float(W)), 0, W);
            const int32_t cy0 = std::clamp((int32_t)std::ceil((focus[1] + margin_v * focus[3]) * float(H)), 0, H);
            const int32_t cx1 = std::clamp((int32_t)std::floor((focus[0] + (1.0f - margin_u) * focus[2]) * float(W)), cx0, W);
            const int32_t cy1 = std::clamp((int32_t)std::floor((focus[1] + (1.0f - margin_v) * focus[3]) * float(H)), cy0, H);
            if (cx1 > cx0 && cy1 > cy0) {
                auto draw_sc = [&](int32_t x, int32_t y, int32_t w, int32_t h) {
                    if (w <= 0 || h <= 0) return;
                    VkRect2D sc{{x, y}, {(uint32_t)w, (uint32_t)h}};
                    vkCmdSetScissor(cmd, 0, 1, &sc);
                    vkCmdDraw(cmd, 3, 1, 0, 0);
                };
                draw_sc(0, 0, PW, cy0);
                draw_sc(0, cy1, PW, PH - cy1);
                draw_sc(0, cy0, cx0, cy1 - cy0);
                draw_sc(cx1, cy0, PW - cx1, cy1 - cy0);
            } else {
                VkRect2D scissor{{0, 0}, {pad_w, pad_h}};
                vkCmdSetScissor(cmd, 0, 1, &scissor);
                vkCmdDraw(cmd, 3, 1, 0, 0);
            }
        } else {
            VkRect2D scissor{{0, 0}, {pad_w, pad_h}};
            vkCmdSetScissor(cmd, 0, 1, &scissor);
            vkCmdDraw(cmd, 3, 1, 0, 0);
        }
    } else if (layout_ == Layout::Foveated && focus[2] > 0.0f && focus[3] > 0.0f &&
        pipeline_periph_ != VK_NULL_HANDLE && pipeline_focus_ != VK_NULL_HANDLE) {
        const int32_t W = (int32_t)render_w;
        const int32_t H = (int32_t)render_h;
        const int32_t PW = (int32_t)pad_w;
        const int32_t PH = (int32_t)pad_h;
        const int32_t px0 = std::clamp((int32_t)std::floor(focus[0] * float(W)), 0, W);
        const int32_t py0 = std::clamp((int32_t)std::floor(focus[1] * float(H)), 0, H);
        const int32_t px1 = std::clamp((int32_t)std::ceil((focus[0] + focus[2]) * float(W)), px0, W);
        const int32_t py1 = std::clamp((int32_t)std::ceil((focus[1] + focus[3]) * float(H)), py0, H);

        const int32_t cx0 = std::clamp((int32_t)std::ceil((focus[0] + 0.31f * focus[2]) * float(W)), px0, px1);
        const int32_t cy0 = std::clamp((int32_t)std::ceil((focus[1] + 0.31f * focus[3]) * float(H)), py0, py1);
        const int32_t cx1 = std::clamp((int32_t)std::floor((focus[0] + 0.69f * focus[2]) * float(W)), cx0, px1);
        const int32_t cy1 = std::clamp((int32_t)std::floor((focus[1] + 0.69f * focus[3]) * float(H)), cy0, py1);

        auto draw_scissor = [&](int32_t x, int32_t y, int32_t w, int32_t h) {
            if (w <= 0 || h <= 0) return;
            VkRect2D sc{{x, y}, {(uint32_t)w, (uint32_t)h}};
            vkCmdSetScissor(cmd, 0, 1, &sc);
            vkCmdDraw(cmd, 3, 1, 0, 0);
        };

        const bool split_color_space = (focus_ycocg_.load(std::memory_order_acquire) != ycocg_.load(std::memory_order_acquire)) &&
                                       (pipeline_focus_overlay_ != VK_NULL_HANDLE);
        if (split_color_space) {
            // Mixed periph BT.709 + focus YCoCg-R (non-AHB Hybrid fallback): draw periphery across
            // outer + feather strips, opaque focus in core, and alpha-blended focus_overlay on strips.
            const float fx_px = focus[0] * float(render_w);
            const float fy_px = focus[1] * float(render_h);
            const float fw_px = focus[2] * float(render_w);
            const float fh_px = focus[3] * float(render_h);
            const float eye_pw = std::max(1.0f, hybrid_periph_stereo_ ? (float(periph_w_) * 0.5f) : float(periph_w_));
            const float margin_u = std::max(0.31f, 3.0f / std::max(eye_pw * focus[2], 1.0f));
            const float margin_v = std::max(0.31f, 3.0f / std::max(std::max(1.0f, float(periph_h_)) * focus[3], 1.0f));
            const int32_t fcx0 = std::clamp(static_cast<int32_t>(std::ceil(fx_px + margin_u * fw_px)), px0, px1);
            const int32_t fcy0 = std::clamp(static_cast<int32_t>(std::ceil(fy_px + margin_v * fh_px)), py0, py1);
            const int32_t fcx1 = std::clamp(static_cast<int32_t>(std::floor(fx_px + (1.0f - margin_u) * fw_px)), fcx0, px1);
            const int32_t fcy1 = std::clamp(static_cast<int32_t>(std::floor(fy_px + (1.0f - margin_v) * fh_px)), fcy0, py1);
            vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_periph_);
            if (fcx1 > fcx0 && fcy1 > fcy0) {
                draw_scissor(0, 0, PW, fcy0);
                draw_scissor(0, fcy1, PW, PH - fcy1);
                draw_scissor(0, fcy0, fcx0, fcy1 - fcy0);
                draw_scissor(fcx1, fcy0, PW - fcx1, fcy1 - fcy0);
                RegionPush opaque_focus_reg = region;
                opaque_focus_reg.basis_rx[3] = 0.0f;
                vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_focus_);
                vkCmdPushConstants(cmd, pipeline_layout_,
                                   VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                                   0, sizeof(opaque_focus_reg), &opaque_focus_reg);
                draw_scissor(fcx0, fcy0, fcx1 - fcx0, fcy1 - fcy0);
            } else {
                draw_scissor(0, 0, PW, PH);
            }
            RegionPush focus_reg{};
            focus_reg.periph_scale[0] = 1.0f;
            focus_reg.periph_scale[1] = 1.0f;
            focus_reg.focus_offset[0] = focus[0];
            focus_reg.focus_offset[1] = focus[1];
            focus_reg.focus_scale[0]  = focus[2];
            focus_reg.focus_scale[1]  = focus[3];
            focus_reg.basis_rx[3]     = (mv_view_[recording_plane_slot_ & 1][eye & 1] != VK_NULL_HANDLE) ? reproj_warp_factor_ : 0.0f;
            focus_reg.mono_inv_half[2] = std::clamp(white_fade_, 0.0f, 1.0f);
            focus_reg.mono_inv_half[3] = k_base;
            focus_reg.dim_factor       = dim_factor_;
            VkViewport focus_vp{fx_px, fy_px, fw_px, fh_px, 0.0f, 1.0f};
            vkCmdSetViewport(cmd, 0, 1, &focus_vp);
            vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_focus_overlay_);
            vkCmdPushConstants(cmd, pipeline_layout_,
                               VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                               0, sizeof(focus_reg), &focus_reg);
            if (fcx1 > fcx0 && fcy1 > fcy0) {
                draw_scissor(px0, py0, px1 - px0, fcy0 - py0);
                draw_scissor(px0, fcy1, px1 - px0, py1 - fcy1);
                draw_scissor(px0, fcy0, fcx0 - px0, fcy1 - fcy0);
                draw_scissor(fcx1, fcy0, px1 - fcx1, fcy1 - fcy0);
            } else {
                draw_scissor(px0, py0, px1 - px0, py1 - py0);
            }
        } else {
            vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_periph_);
            draw_scissor(0, 0, PW, py0);
            draw_scissor(0, py1, PW, PH - py1);
            draw_scissor(0, py0, px0, py1 - py0);
            draw_scissor(px1, py0, PW - px1, py1 - py0);

            if (cx1 > cx0 && cy1 > cy0) {
                vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_focus_);
                draw_scissor(cx0, cy0, cx1 - cx0, cy1 - cy0);

                vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_);
                draw_scissor(px0, py0, px1 - px0, cy0 - py0);
                draw_scissor(px0, cy1, px1 - px0, py1 - cy1);
                draw_scissor(px0, cy0, cx0 - px0, cy1 - cy0);
                draw_scissor(cx1, cy0, px1 - cx1, cy1 - cy0);
            } else {
                vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_);
                draw_scissor(px0, py0, px1 - px0, py1 - py0);
            }
        }
        } else {
            VkRect2D scissor{{0, 0}, {pad_w, pad_h}};
            vkCmdSetScissor(cmd, 0, 1, &scissor);
            vkCmdDraw(cmd, 3, 1, 0, 0);
        }
    }
    if (do_outer_clear) {
        VkClearAttachment clear_att{};
        clear_att.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
        clear_att.colorAttachment = 0;
        clear_att.clearValue.color.float32[0] = 0.0f;
        clear_att.clearValue.color.float32[1] = 0.0f;
        clear_att.clearValue.color.float32[2] = 0.0f;
        clear_att.clearValue.color.float32[3] = 1.0f;

        VkClearRect clear_rects[2]{};
        uint32_t clear_count = 0;
        if (pad_w < width) {
            clear_rects[clear_count].rect = {{static_cast<int32_t>(pad_w), 0}, {width - pad_w, height}};
            clear_rects[clear_count].baseArrayLayer = 0;
            clear_rects[clear_count].layerCount = 1;
            ++clear_count;
        }
        if (pad_h < height) {
            clear_rects[clear_count].rect = {{0, static_cast<int32_t>(pad_h)}, {pad_w, height - pad_h}};
            clear_rects[clear_count].baseArrayLayer = 0;
            clear_rects[clear_count].layerCount = 1;
            ++clear_count;
        }
        if (clear_count > 0) {
            vkCmdClearAttachments(cmd, 1, &clear_att, clear_count, clear_rects);
        }
    }
    if (!hud_quad_mode_ && hud_visible_.load(std::memory_order_relaxed) && hud_pipeline_ != VK_NULL_HANDLE) {
        VkViewport hud_vp{0.0f, 0.0f, (float)render_w, (float)render_h, 0.0f, 1.0f};
        vkCmdSetViewport(cmd, 0, 1, &hud_vp);
        VkRect2D full_scissor{{0, 0}, {render_w, render_h}};
        vkCmdSetScissor(cmd, 0, 1, &full_scissor);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, hud_pipeline_);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, hud_pipeline_layout_, 0, 1,
                                &hud_descriptor_set_, 0, nullptr);
        // Place the HUD as a 1.56m x 0.65m (2.4:1, matching 768x320) planar panel in head space
        // at 2.5m depth, pitched slightly below eye line, and project through this eye's true
        // canting and FoV so angled displays (e.g. Play For Dream MR) fuse cleanly without strain.
        const float q_inv[4] = {-opt.rel_quat[0], -opt.rel_quat[1], -opt.rel_quat[2], opt.rel_quat[3]};
        const float p00_head[3] = {-0.78f - opt.head_offset[0], -0.36f - opt.head_offset[1], -2.5f - opt.head_offset[2]};
        const float pu_head[3]  = { 1.56f,  0.0f,   0.0f};
        const float pv_head[3]  = { 0.0f,  -0.65f,  0.0f};
        float p00_eye[3], pu_eye[3], pv_eye[3];
        rotate_vec(q_inv, p00_head, p00_eye);
        rotate_vec(q_inv, pu_head, pu_eye);
        rotate_vec(q_inv, pv_head, pv_eye);
        auto to_clip = [&](const float v[3], float out[4]) {
            out[0] = (2.0f * v[0] + (tan_r + tan_l) * v[2]) / span_x;
            out[1] = (-2.0f * v[1] - (tan_u + tan_d) * v[2]) / span_y;
            out[2] = 0.0f;
            out[3] = -v[2];
        };
        float hud_push[12];
        to_clip(p00_eye, hud_push + 0);
        to_clip(pu_eye,  hud_push + 4);
        to_clip(pv_eye,  hud_push + 8);
        vkCmdPushConstants(cmd, hud_pipeline_layout_, VK_SHADER_STAGE_VERTEX_BIT, 0, sizeof(hud_push), hud_push);
        vkCmdDraw(cmd, 6, 1, 0, 0);
    }
    vkCmdEndRenderPass(cmd);
    return true;
}

void Presenter::ClearFocusFramebuffers() {
    if (device_ == VK_NULL_HANDLE) {
        focus_framebuffers_.clear();
        return;
    }
    for (auto& entry : focus_framebuffers_) {
        if (entry.second.framebuffer != VK_NULL_HANDLE) vkDestroyFramebuffer(device_, entry.second.framebuffer, nullptr);
        if (entry.second.view != VK_NULL_HANDLE) vkDestroyImageView(device_, entry.second.view, nullptr);
    }
    focus_framebuffers_.clear();
}

bool Presenter::RecordFocusEye(VkCommandBuffer cmd, VkImage focus_image,
                               uint32_t swapchain_w, uint32_t swapchain_h,
                               uint32_t rect_w, uint32_t rect_h, uint32_t eye) {
    const int ahb_slot_idx = recording_plane_slot_ % kPlaneSlots;
    const DirectAhbSlotInfo& ahb_slot = direct_ahb_slots_[ahb_slot_idx];
    const bool use_direct_ahb_focus = (single_warped_stereo_ && direct_ahb_focus_pipeline_ != VK_NULL_HANDLE &&
                                       ahb_slot.bound && direct_ahb_ds_[ahb_slot_idx][eye & 1] != VK_NULL_HANDLE);
    const bool use_plane_sw_focus = (single_warped_stereo_ && !use_direct_ahb_focus &&
                                     pipeline_single_warped_focus_ != VK_NULL_HANDLE);
    if (focus_render_pass_ == VK_NULL_HANDLE ||
        (!use_direct_ahb_focus && !use_plane_sw_focus && pipeline_focus_layer_ == VK_NULL_HANDLE) ||
        focus_image == VK_NULL_HANDLE || rect_w < 2 || rect_h < 2) {
        return false;
    }
    const uint32_t rw = std::min(rect_w, swapchain_w);
    const uint32_t rh = std::min(rect_h, swapchain_h);
    // 8-pixel transparent guard band past (rw, rh) cleared via vkCmdClearAttachments so
    // compositor bilinear filtering never samples stale focus pixels on focus shrinks.
    constexpr uint32_t kEdgeGuardPx = 8u;
    const uint32_t pad_rw = std::min(swapchain_w, rw + kEdgeGuardPx);
    const uint32_t pad_rh = std::min(swapchain_h, rh + kEdgeGuardPx);

    auto it = focus_framebuffers_.find(focus_image);
    VkFramebuffer fb = VK_NULL_HANDLE;
    if (it == focus_framebuffers_.end()) {
        VkImageViewCreateInfo vci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        vci.image = focus_image;
        vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vci.format = format_;
        vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        VkImageView view = VK_NULL_HANDLE;
        if (vkCreateImageView(device_, &vci, nullptr, &view) != VK_SUCCESS) {
            CLOG("presenter: focus eye image view failed");
            return false;
        }
        VkFramebufferCreateInfo fci{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO};
        fci.renderPass = focus_render_pass_;
        fci.attachmentCount = 1u;
        fci.pAttachments = &view;
        fci.width = swapchain_w;
        fci.height = swapchain_h;
        fci.layers = 1;
        if (vkCreateFramebuffer(device_, &fci, nullptr, &fb) != VK_SUCCESS) {
            CLOG("presenter: focus eye framebuffer failed");
            vkDestroyImageView(device_, view, nullptr);
            return false;
        }
        focus_framebuffers_[focus_image] = {view, VK_NULL_HANDLE, fb};
    } else {
        fb = it->second.framebuffer;
    }

    VkRenderPassBeginInfo rbi{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO};
    rbi.renderPass = focus_render_pass_;
    rbi.framebuffer = fb;
    rbi.renderArea = {{0, 0}, {pad_rw, pad_rh}};
    vkCmdBeginRenderPass(cmd, &rbi, VK_SUBPASS_CONTENTS_INLINE);

    struct RegionPush {
        float periph_offset[2];
        float periph_scale[2];
        float focus_offset[2];
        float focus_scale[2];
        float basis_c[4];
        float basis_rx[4];
        float basis_ry[4];
        float mono_eye_dist[4];
        float mono_inv_half[4];
        float dim_factor;
    } region{};
    if (use_direct_ahb_focus) {
        const float ahb_uv_sx = (ahb_slot.ahb_w > 0u) ? std::min(1.0f, float(ahb_slot.active_w) / float(ahb_slot.ahb_w)) : 1.0f;
        const float ahb_uv_sy = (ahb_slot.ahb_h > 0u) ? std::min(1.0f, float(ahb_slot.active_h) / float(ahb_slot.ahb_h)) : 1.0f;
        const float fx = active_warp_params_.effective_fovea_x();
        const float fy = active_warp_params_.effective_fovea_y();
        const float sx = std::clamp(active_warp_params_.density_x, 0.10f, 1.0f);
        const float sy = std::clamp(active_warp_params_.density_y, 0.10f, 1.0f);
        const float ax = std::clamp((eye == 0u) ? active_warp_params_.left_ax : active_warp_params_.right_ax, 0.0f, 1.0f - fx);
        const float ay = std::clamp((eye == 0u) ? active_warp_params_.left_ay : active_warp_params_.right_ay, 0.0f, 1.0f - fy);
        const float span_x = fx + (1.0f - fx) * sx;
        const float span_y = fy + (1.0f - fy) * sy;
        const float ex0 = (ax * sx) / span_x;
        const float ey0 = (ay * sy) / span_y;
        const float ex_span = fx / span_x;
        const float ey_span = fy / span_y;
        const float eye_base_u = (eye == 0u) ? 0.0f : (0.5f * ahb_uv_sx);
        const float eye_scale_u = 0.5f * ahb_uv_sx;
        region.periph_offset[0] = eye_base_u + ex0 * eye_scale_u;
        region.periph_offset[1] = ey0 * ahb_uv_sy;
        region.periph_scale[0] = ex_span * eye_scale_u;
        region.periph_scale[1] = ey_span * ahb_uv_sy;
        region.basis_c[3] = 1.0f; // OpenXR Layer-1 Focus pass in ahb_direct.frag
        region.basis_rx[3] = 0.0f;
        region.basis_ry[3] = fx;
        region.mono_inv_half[0] = fx;
        region.mono_inv_half[1] = fy;
        region.mono_eye_dist[0] = (ahb_slot.ahb_w > 0u) ? (1.0f / float(ahb_slot.ahb_w)) : 0.0f;
        region.mono_eye_dist[1] = (ahb_slot.ahb_h > 0u) ? (1.0f / float(ahb_slot.ahb_h)) : 0.0f;
        region.mono_eye_dist[2] = (ahb_slot.ahb_w > 0u) ? ((float(ahb_slot.active_w) - 0.5f) / float(ahb_slot.ahb_w)) : 1.0f;
        region.mono_eye_dist[3] = (ahb_slot.ahb_h > 0u) ? ((float(ahb_slot.active_h) - 0.5f) / float(ahb_slot.ahb_h)) : 1.0f;
        region.mono_inv_half[2] = std::clamp(white_fade_, 0.0f, 1.0f);
        region.mono_inv_half[3] = (!active_warp_params_.pc_cas_applied && luma_sharpen_.load(std::memory_order_relaxed)) ? 0.22f : 0.0f;
        region.dim_factor = dim_factor_;
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, direct_ahb_focus_pipeline_);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, direct_ahb_pipe_layout_, 0, 1,
                                &direct_ahb_ds_[ahb_slot_idx][eye & 1], 0, nullptr);
        vkCmdPushConstants(cmd, direct_ahb_pipe_layout_,
                           VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                           0, sizeof(region), &region);
    } else if (use_plane_sw_focus) {
        const float fx = active_warp_params_.effective_fovea_x();
        const float fy = active_warp_params_.effective_fovea_y();
        const float sx = std::clamp(active_warp_params_.density_x, 0.10f, 1.0f);
        const float sy = std::clamp(active_warp_params_.density_y, 0.10f, 1.0f);
        const float ax = std::clamp((eye == 0u) ? active_warp_params_.left_ax : active_warp_params_.right_ax, 0.0f, 1.0f - fx);
        const float ay = std::clamp((eye == 0u) ? active_warp_params_.left_ay : active_warp_params_.right_ay, 0.0f, 1.0f - fy);
        const float span_x = fx + (1.0f - fx) * sx;
        const float span_y = fy + (1.0f - fy) * sy;
        const float ex0 = (ax * sx) / span_x;
        const float ey0 = (ay * sy) / span_y;
        const float ex_span = fx / span_x;
        const float ey_span = fy / span_y;
        const float eye_base_u = (eye == 0u) ? 0.0f : 0.5f;
        region.periph_offset[0] = eye_base_u + ex0 * 0.5f;
        region.periph_offset[1] = ey0;
        region.periph_scale[0] = ex_span * 0.5f;
        region.periph_scale[1] = ey_span;
        region.mono_inv_half[2] = std::clamp(white_fade_, 0.0f, 1.0f);
        region.mono_inv_half[3] = (!active_warp_params_.pc_cas_applied && luma_sharpen_.load(std::memory_order_relaxed)) ? 0.22f : 0.0f;
        region.dim_factor = dim_factor_;
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_single_warped_focus_);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_layout_, 0, 1,
                                &eye_descriptor_sets_[recording_plane_slot_][eye & 1], 0, nullptr);
        vkCmdPushConstants(cmd, pipeline_layout_,
                           VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                           0, sizeof(region), &region);
    } else {
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_focus_layer_);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_layout_, 0, 1,
                                &eye_descriptor_sets_[recording_plane_slot_][eye & 1], 0, nullptr);
        region.periph_scale[0] = 1.0f;
        region.periph_scale[1] = 1.0f;
        region.focus_offset[0] = focus_regions_[eye & 1][0];
        region.focus_offset[1] = focus_regions_[eye & 1][1];
        region.focus_scale[0] = focus_regions_[eye & 1][2];
        region.focus_scale[1] = focus_regions_[eye & 1][3];
        region.mono_inv_half[2] = std::clamp(white_fade_, 0.0f, 1.0f);
        region.mono_inv_half[3] = luma_sharpen_.load(std::memory_order_relaxed) ? 0.22f : 0.0f;
        region.basis_rx[3] = (mv_view_[recording_plane_slot_ & 1][eye & 1] != VK_NULL_HANDLE) ? reproj_warp_factor_ : 0.0f;
        region.dim_factor = dim_factor_;
        vkCmdPushConstants(cmd, pipeline_layout_,
                           VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                           0, sizeof(region), &region);
    }

    VkViewport viewport{0.0f, 0.0f, (float)rw, (float)rh, 0.0f, 1.0f};
    VkRect2D scissor{{0, 0}, {rw, rh}};
    vkCmdSetViewport(cmd, 0, 1, &viewport);
    vkCmdSetScissor(cmd, 0, 1, &scissor);
    vkCmdDraw(cmd, 3, 1, 0, 0);

    if (pad_rw > rw || pad_rh > rh) {
        VkClearAttachment clear_att{};
        clear_att.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
        clear_att.colorAttachment = 0;
        clear_att.clearValue.color.float32[0] = 0.0f;
        clear_att.clearValue.color.float32[1] = 0.0f;
        clear_att.clearValue.color.float32[2] = 0.0f;
        clear_att.clearValue.color.float32[3] = 0.0f; // Transparent alpha

        VkClearRect clear_rects[2]{};
        uint32_t clear_count = 0;
        if (pad_rw > rw) {
            clear_rects[clear_count].rect = {{static_cast<int32_t>(rw), 0}, {pad_rw - rw, pad_rh}};
            clear_rects[clear_count].baseArrayLayer = 0;
            clear_rects[clear_count].layerCount = 1;
            ++clear_count;
        }
        if (pad_rh > rh) {
            clear_rects[clear_count].rect = {{0, static_cast<int32_t>(rh)}, {rw, pad_rh - rh}};
            clear_rects[clear_count].baseArrayLayer = 0;
            clear_rects[clear_count].layerCount = 1;
            ++clear_count;
        }
        if (clear_count > 0) {
            vkCmdClearAttachments(cmd, 1, &clear_att, clear_count, clear_rects);
        }
    }

    // Also project HUD onto the focus layer using its exact sub-FOV so the HUD stays sharp
    // and is never occluded when the user looks directly at it.
    if (!hud_quad_mode_ && hud_visible_.load(std::memory_order_relaxed) && focus_hud_pipeline_ != VK_NULL_HANDLE) {
        VkRect2D hud_scissor{{0, 0}, {rw, rh}};
        vkCmdSetScissor(cmd, 0, 1, &hud_scissor);
        const float* focus = focus_regions_[eye & 1];
        const EyeOptics& opt = eye_optics_[eye & 1];
        const float tl = tanf(opt.fov[0]);
        const float tr = tanf(opt.fov[1]);
        const float tu = tanf(opt.fov[2]);
        const float td = tanf(opt.fov[3]);
        const float ftl = tl + focus[0] * (tr - tl);
        const float ftr = tl + (focus[0] + focus[2]) * (tr - tl);
        const float ftu = tu - focus[1] * (tu - td);
        const float ftd = tu - (focus[1] + focus[3]) * (tu - td);
        const float fspan_x = (ftr - ftl) > 0.005f ? (ftr - ftl) : 1.0f;
        const float fspan_y = (ftu - ftd) > 0.005f ? (ftu - ftd) : 1.0f;
        auto rotate_vec = [](const float q[4], const float v[3], float out[3]) {
            const float tx = 2.0f * (q[1] * v[2] - q[2] * v[1]);
            const float ty = 2.0f * (q[2] * v[0] - q[0] * v[2]);
            const float tz = 2.0f * (q[0] * v[1] - q[1] * v[0]);
            out[0] = v[0] + q[3] * tx + (q[1] * tz - q[2] * ty);
            out[1] = v[1] + q[3] * ty + (q[2] * tx - q[0] * tz);
            out[2] = v[2] + q[3] * tz + (q[0] * ty - q[1] * tx);
        };
        const float q_inv[4] = {-opt.rel_quat[0], -opt.rel_quat[1], -opt.rel_quat[2], opt.rel_quat[3]};
        const float p00_head[3] = {-0.78f - opt.head_offset[0], -0.36f - opt.head_offset[1], -2.5f - opt.head_offset[2]};
        const float pu_head[3]  = { 1.56f,  0.0f,   0.0f};
        const float pv_head[3]  = { 0.0f,  -0.65f,  0.0f};
        float p00_eye[3], pu_eye[3], pv_eye[3];
        rotate_vec(q_inv, p00_head, p00_eye);
        rotate_vec(q_inv, pu_head, pu_eye);
        rotate_vec(q_inv, pv_head, pv_eye);
        auto to_clip = [&](const float v[3], float out[4]) {
            out[0] = (2.0f * v[0] + (ftr + ftl) * v[2]) / fspan_x;
            out[1] = (-2.0f * v[1] - (ftu + ftd) * v[2]) / fspan_y;
            out[2] = 0.0f;
            out[3] = -v[2];
        };
        float hud_push[12];
        to_clip(p00_eye, hud_push + 0);
        to_clip(pu_eye,  hud_push + 4);
        to_clip(pv_eye,  hud_push + 8);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, focus_hud_pipeline_);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, hud_pipeline_layout_, 0, 1,
                                &hud_descriptor_set_, 0, nullptr);
        vkCmdPushConstants(cmd, hud_pipeline_layout_, VK_SHADER_STAGE_VERTEX_BIT, 0, sizeof(hud_push), hud_push);
        vkCmdDraw(cmd, 6, 1, 0, 0);
    }

    vkCmdEndRenderPass(cmd);
    return true;
}

bool Presenter::RecordHudQuad(VkCommandBuffer cmd, VkImage hud_swapchain_image,
                              uint32_t width, uint32_t height) {
    if (hud_quad_render_pass_ == VK_NULL_HANDLE || hud_quad_pipeline_ == VK_NULL_HANDLE ||
        !hud_image_inited_ || hud_swapchain_image == VK_NULL_HANDLE || width < 2 || height < 2) {
        return false;
    }
    auto it = hud_quad_framebuffers_.find(hud_swapchain_image);
    VkFramebuffer fb = VK_NULL_HANDLE;
    if (it == hud_quad_framebuffers_.end()) {
        VkImageViewCreateInfo vci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        vci.image = hud_swapchain_image;
        vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vci.format = format_;
        vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        VkImageView view = VK_NULL_HANDLE;
        if (vkCreateImageView(device_, &vci, nullptr, &view) != VK_SUCCESS) {
            CLOG("presenter: hud quad image view failed");
            return false;
        }
        VkFramebufferCreateInfo fci{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO};
        fci.renderPass = hud_quad_render_pass_;
        fci.attachmentCount = 1u;
        fci.pAttachments = &view;
        fci.width = width;
        fci.height = height;
        fci.layers = 1;
        if (vkCreateFramebuffer(device_, &fci, nullptr, &fb) != VK_SUCCESS) {
            CLOG("presenter: hud quad framebuffer failed");
            vkDestroyImageView(device_, view, nullptr);
            return false;
        }
        hud_quad_framebuffers_[hud_swapchain_image] = {view, VK_NULL_HANDLE, fb};
    } else {
        fb = it->second.framebuffer;
    }

    VkClearValue clear_val{};
    clear_val.color.float32[0] = 0.0f;
    clear_val.color.float32[1] = 0.0f;
    clear_val.color.float32[2] = 0.0f;
    clear_val.color.float32[3] = 0.0f;
    VkRenderPassBeginInfo rbi{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO};
    rbi.renderPass = hud_quad_render_pass_;
    rbi.framebuffer = fb;
    rbi.renderArea = {{0, 0}, {width, height}};
    rbi.clearValueCount = 1u;
    rbi.pClearValues = &clear_val;
    vkCmdBeginRenderPass(cmd, &rbi, VK_SUBPASS_CONTENTS_INLINE);
    VkViewport vp{0.0f, 0.0f, (float)width, (float)height, 0.0f, 1.0f};
    VkRect2D sc{{0, 0}, {width, height}};
    vkCmdSetViewport(cmd, 0, 1, &vp);
    vkCmdSetScissor(cmd, 0, 1, &sc);
    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, hud_quad_pipeline_);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, hud_pipeline_layout_, 0, 1,
                            &hud_descriptor_set_, 0, nullptr);
    const float hud_push[12] = {
        -1.0f, -1.0f, 0.0f, 1.0f,
         2.0f,  0.0f, 0.0f, 0.0f,
         0.0f,  2.0f, 0.0f, 0.0f,
    };
    vkCmdPushConstants(cmd, hud_pipeline_layout_, VK_SHADER_STAGE_VERTEX_BIT, 0, sizeof(hud_push), hud_push);
    vkCmdDraw(cmd, 6, 1, 0, 0);
    vkCmdEndRenderPass(cmd);
    hud_quad_dirty_ = false;
    return true;
}

bool Presenter::AcquireCommandSlot() {
    if (flight_count_ >= kFlightSlots && !WaitForOldest()) return false;
    if (flight_count_ > 0) {
        const int next = (current_ + 1) % kFlightSlots;
        while (in_flight_[next]) {
            if (!WaitForOldest()) return false;
        }
        current_ = next;
        cmd_ = cmd_buffers_[next];
        fence_ = fences_[next];
    }
    return true;
}

VkCommandBuffer Presenter::Begin(bool preserve_decode_timing) {
    if (recording_) return cmd_;
    if (!AcquireCommandSlot()) return VK_NULL_HANDLE;
    recording_plane_slot_ = active_decode_slot_;
    recording_periph_slot_ = active_periph_slot_;
    VkCommandBufferBeginInfo bi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    bi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    if (vkBeginCommandBuffer(cmd_, &bi) != VK_SUCCESS) return VK_NULL_HANDLE;
    recording_ = true;
    recording_foreign_image_ = VK_NULL_HANDLE;
    timing_decode_ = false;
    slot_decoded_[current_] = false;
    slot_drew_[current_] = false;
    slot_preserve_decode_[current_] = preserve_decode_timing;
    if (timestamps_ok_) vkCmdResetQueryPool(cmd_, query_pool_, current_ * 3, 3);
    if (!mv_layout_inited_) {
        VkImageMemoryBarrier mv_barriers[4]{};
        uint32_t mv_count = 0;
        for (int p = 0; p < 2; ++p) {
            for (int e = 0; e < 2; ++e) {
                if (mv_image_[p][e] == VK_NULL_HANDLE) continue;
                auto& b = mv_barriers[mv_count++];
                b.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
                b.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
                b.newLayout = VK_IMAGE_LAYOUT_GENERAL;
                b.srcAccessMask = 0;
                b.dstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT;
                b.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                b.image = mv_image_[p][e];
                b.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            }
        }
        if (mv_count > 0) {
            vkCmdPipelineBarrier(cmd_, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                                 VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                                 0, 0, nullptr, 0, nullptr, mv_count, mv_barriers);
        }
        mv_layout_inited_ = true;
    }
    return cmd_;
}

VkCommandBuffer Presenter::PrepareDecode() {
    const int target_plane_slot = 1 - active_decode_slot_;
    auto plane_still_sampled = [&]() {
        for (int i = 0; i < kFlightSlots; ++i) {
            if (in_flight_[i] && slot_sampled_[i] == target_plane_slot) return true;
        }
        return false;
    };
    while (plane_still_sampled()) {
        if (!WaitForOldest()) return VK_NULL_HANDLE;
    }
    if (recording_) {
        recording_plane_slot_ = target_plane_slot;
        return cmd_;
    }
    if (!AcquireCommandSlot()) return VK_NULL_HANDLE;
    recording_plane_slot_ = target_plane_slot;
    VkCommandBufferBeginInfo bi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    bi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    if (vkBeginCommandBuffer(cmd_, &bi) != VK_SUCCESS) return VK_NULL_HANDLE;
    recording_ = true;
    timing_decode_ = false;
    slot_decoded_[current_] = false;
    slot_drew_[current_] = false;
    slot_preserve_decode_[current_] = false;
    if (timestamps_ok_) vkCmdResetQueryPool(cmd_, query_pool_, current_ * 3, 3);
    if (!mv_layout_inited_) {
        VkImageMemoryBarrier mv_barriers[4]{};
        uint32_t mv_count = 0;
        for (int p = 0; p < 2; ++p) {
            for (int e = 0; e < 2; ++e) {
                if (mv_image_[p][e] == VK_NULL_HANDLE) continue;
                auto& b = mv_barriers[mv_count++];
                b.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
                b.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
                b.newLayout = VK_IMAGE_LAYOUT_GENERAL;
                b.srcAccessMask = 0;
                b.dstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT;
                b.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                b.image = mv_image_[p][e];
                b.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            }
        }
        if (mv_count > 0) {
            vkCmdPipelineBarrier(cmd_, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                                 VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                                 0, 0, nullptr, 0, nullptr, mv_count, mv_barriers);
        }
        mv_layout_inited_ = true;
    }
    return cmd_;
}

bool Presenter::ProbeEye(VkImage eye_image, uint32_t width, uint32_t height, uint8_t out_rgba[4]) {
    // Copy one pixel out of the rendered image. Everything here is throwaway state created
    // and destroyed per call because this is a diagnostic, not a frame-path operation.
    VkBufferCreateInfo bci{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    bci.size = 16;  // a rounded-up pixel
    bci.usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    bci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    VkBuffer buffer = VK_NULL_HANDLE;
    if (vkCreateBuffer(device_, &bci, nullptr, &buffer) != VK_SUCCESS) return false;

    VkMemoryRequirements mr;
    vkGetBufferMemoryRequirements(device_, buffer, &mr);
    const uint32_t type = FindMemoryType(physical_, mr.memoryTypeBits,
        VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    if (type == UINT32_MAX) { vkDestroyBuffer(device_, buffer, nullptr); return false; }
    VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    mai.allocationSize = mr.size;
    mai.memoryTypeIndex = type;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    if (vkAllocateMemory(device_, &mai, nullptr, &memory) != VK_SUCCESS) {
        vkDestroyBuffer(device_, buffer, nullptr); return false;
    }
    vkBindBufferMemory(device_, buffer, memory, 0);

    VkCommandPoolCreateInfo pci{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    pci.queueFamilyIndex = queue_family_;
    VkCommandPool pool = VK_NULL_HANDLE;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    bool ok = false;
    if (vkCreateCommandPool(device_, &pci, nullptr, &pool) == VK_SUCCESS) {
        VkCommandBufferAllocateInfo cbi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
        cbi.commandPool = pool;
        cbi.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
        cbi.commandBufferCount = 1;
        if (vkAllocateCommandBuffers(device_, &cbi, &cmd) == VK_SUCCESS) {
            VkCommandBufferBeginInfo bi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
            bi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
            vkBeginCommandBuffer(cmd, &bi);

            // COLOR_ATTACHMENT_OPTIMAL -> TRANSFER_SRC -> back, so the image is left exactly
            // as the runtime expects it at xrEndFrame.
            const VkImageSubresourceRange range{VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            VkImageMemoryBarrier to_src{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
            to_src.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
            to_src.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            to_src.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            to_src.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            to_src.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            to_src.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            to_src.image = eye_image;
            to_src.subresourceRange = range;
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                                 VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &to_src);

            VkBufferImageCopy copy{};
            copy.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
            copy.imageOffset = {(int32_t)(width / 2), (int32_t)(height / 2), 0};
            copy.imageExtent = {1, 1, 1};
            vkCmdCopyImageToBuffer(cmd, eye_image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                   buffer, 1, &copy);

            VkImageMemoryBarrier back{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
            back.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            back.newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
            back.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            back.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            back.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            back.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            back.image = eye_image;
            back.subresourceRange = range;
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
                                 VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                                 0, nullptr, 0, nullptr, 1, &back);

            if (vkEndCommandBuffer(cmd) == VK_SUCCESS) {
                VkSubmitInfo si{VK_STRUCTURE_TYPE_SUBMIT_INFO};
                si.commandBufferCount = 1;
                si.pCommandBuffers = &cmd;
                bool submitted_ok = false;
                {
                    std::lock_guard<std::mutex> qlk(queue_mutex_);
                    submitted_ok = (vkQueueSubmit(queue_, 1, &si, VK_NULL_HANDLE) == VK_SUCCESS &&
                                    vkQueueWaitIdle(queue_) == VK_SUCCESS);
                }
                if (submitted_ok) {
                    void* mapped = nullptr;
                    if (vkMapMemory(device_, memory, 0, 16, 0, &mapped) == VK_SUCCESS) {
                        memcpy(out_rgba, mapped, 4);
                        vkUnmapMemory(device_, memory);
                        ok = true;
                    }
                }
            }
        }
        vkDestroyCommandPool(device_, pool, nullptr);
    }
    vkDestroyBuffer(device_, buffer, nullptr);
    vkFreeMemory(device_, memory, nullptr);
    return ok;
}

void Presenter::Cancel() {
    if (!recording_) return;
    recording_ = false;
    // Nothing recorded here executed, so the planes are still in whatever layout the last
    // successful submit left them: plane_layout_ needs no adjustment. Discard the recording
    // so the next Begin() starts clean.
    recording_foreign_image_ = VK_NULL_HANDLE;
    vkEndCommandBuffer(cmd_);
    vkResetCommandBuffer(cmd_, 0);
}

bool Presenter::SubmitDecodeOnly() {
    if (!recording_) return false;
    recording_ = false;
    recording_foreign_image_ = VK_NULL_HANDLE;
    if (vkEndCommandBuffer(cmd_) != VK_SUCCESS) { CLOG("presenter: vkEndCommandBuffer failed"); return false; }

    VkSubmitInfo si{VK_STRUCTURE_TYPE_SUBMIT_INFO};
    si.commandBufferCount = 1;
    si.pCommandBuffers = &cmd_;
    {
        std::lock_guard<std::mutex> qlk(queue_mutex_);
        if (vkQueueSubmit(queue_, 1, &si, fence_) != VK_SUCCESS) {
            CLOG("presenter: vkQueueSubmit (decode) failed"); return false;
        }
    }
    in_flight_[current_] = true;
    slot_sampled_[current_] = -1;
    if (slot_decoded_[current_]) {
        active_decode_slot_ = recording_plane_slot_;
        plane_layout_[recording_plane_slot_] = VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL;
    }
    if (flight_count_ == 0) oldest_ = current_;
    if (flight_count_ < kFlightSlots) flight_count_++;
    return true;
}

bool Presenter::SubmitAndWait() {
    if (!recording_) return false;
    recording_ = false;
    if (recording_foreign_image_ != VK_NULL_HANDLE) {
#ifdef VK_QUEUE_FAMILY_FOREIGN_EXT
        VkImageMemoryBarrier rel{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        rel.srcAccessMask = VK_ACCESS_SHADER_READ_BIT;
        rel.dstAccessMask = 0;
        rel.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
        rel.newLayout = VK_IMAGE_LAYOUT_GENERAL;
        rel.srcQueueFamilyIndex = queue_family_;
        rel.dstQueueFamilyIndex = VK_QUEUE_FAMILY_FOREIGN_EXT;
        rel.image = recording_foreign_image_;
        rel.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdPipelineBarrier(cmd_,
                             VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                             VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &rel);
#endif
        recording_foreign_image_ = VK_NULL_HANDLE;
    }
    if (vkEndCommandBuffer(cmd_) != VK_SUCCESS) { CLOG("presenter: vkEndCommandBuffer failed"); return false; }

    const uint64_t seq = next_draw_seq_;
    VkTimelineSemaphoreSubmitInfo tsi{VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO};
    VkSubmitInfo si{VK_STRUCTURE_TYPE_SUBMIT_INFO};
    si.commandBufferCount = 1;
    si.pCommandBuffers = &cmd_;
    if (draw_timeline_sem_ != VK_NULL_HANDLE) {
        tsi.signalSemaphoreValueCount = 1;
        tsi.pSignalSemaphoreValues = &seq;
        si.pNext = &tsi;
        si.signalSemaphoreCount = 1;
        si.pSignalSemaphores = &draw_timeline_sem_;
    }
    {
        std::lock_guard<std::mutex> qlk(queue_mutex_);
        const VkResult qr = vkQueueSubmit(queue_, 1, &si, fence_);
        if (qr != VK_SUCCESS) {
            if (qr == VK_ERROR_DEVICE_LOST) gpu_lost_.store(true, std::memory_order_release);
            CLOG("presenter: vkQueueSubmit failed (%d, slot=%d seq=%llu inflight=%d fc=%d)",
                 (int)qr, current_, (unsigned long long)seq, (int)in_flight_[current_], flight_count_);
            return false;
        }
    }
    next_draw_seq_ = seq + 1;
    // Submit only; the fence is waited on by WaitForOldest before reusing the command slot,
    // and draw_timeline_sem_ lets the decode worker wait for plane reuse off the render ring.
    in_flight_[current_] = true;
    slot_sampled_[current_] = recording_plane_slot_;
    ring_slot_seq_[current_] = seq;
    {
        std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
        if (seq > slot_last_draw_seq_[recording_plane_slot_]) {
            slot_last_draw_seq_[recording_plane_slot_] = seq;
        }
        if (recording_periph_slot_ != recording_plane_slot_ &&
            seq > slot_last_draw_seq_[recording_periph_slot_]) {
            slot_last_draw_seq_[recording_periph_slot_] = seq;
        }
    }
    if (slot_decoded_[current_]) {
        active_decode_slot_ = recording_plane_slot_;
        active_periph_slot_ = recording_plane_slot_;
        plane_layout_[recording_plane_slot_] = VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL;
    }
    if (flight_count_ == 0) oldest_ = current_;
    if (flight_count_ < kFlightSlots) flight_count_++;
    return true;
}

uint64_t Presenter::LastDrawSeqForSlot(int plane_slot) const {
    if (plane_slot < 0 || plane_slot >= kPlaneSlots) return 0;
    std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
    return slot_last_draw_seq_[plane_slot];
}

void Presenter::AbortDrawWaits() {
    {
        std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
        draw_wait_abort_ = true;
    }
    draw_sync_cv_.notify_all();
}

bool Presenter::WaitForPlaneSlotDraw(uint64_t wait_seq) {
    if (wait_seq == 0) return true;
    if (gpu_lost_.load(std::memory_order_acquire)) return false;
    auto abort_requested = [this]() {
        std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
        return draw_wait_abort_;
    };
    if (abort_requested()) return false;
    if (draw_timeline_sem_ != VK_NULL_HANDLE && wait_semaphores_fn_) {
        VkSemaphoreWaitInfo swi{VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO};
        swi.semaphoreCount = 1;
        swi.pSemaphores = &draw_timeline_sem_;
        swi.pValues = &wait_seq;
        VkResult wr = VK_TIMEOUT;
        for (int i = 0; i < 5; ++i) {
            if (abort_requested()) return false;
            wr = wait_semaphores_fn_(device_, &swi, 200000000ULL);
            if (wr != VK_TIMEOUT) break;
        }
        if (wr != VK_SUCCESS) {
            if (wr == VK_ERROR_DEVICE_LOST) gpu_lost_.store(true, std::memory_order_release);
            if (!abort_requested()) {
                CLOG("presenter: vkWaitSemaphores failed (res=%d, seq=%llu)",
                     (int)wr, (unsigned long long)wait_seq);
            }
            return false;
        }
        return true;
    }
    std::unique_lock<std::mutex> dlk(draw_sync_mutex_);
    draw_sync_cv_.wait(dlk, [&] {
        return draw_wait_abort_ || completed_draw_seq_ >= wait_seq;
    });
    return !draw_wait_abort_;
}

bool Presenter::WaitForDecodeSlot(int dslot) {
    if (dslot < 0 || dslot >= kDecodeSlots) return false;
    if (!decode_fence_in_flight_[dslot] || decode_fences_[dslot] == VK_NULL_HANDLE) return true;
    if (gpu_lost_.load(std::memory_order_acquire)) return false;
    auto abort_requested = [this]() {
        std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
        return draw_wait_abort_;
    };
    VkResult wr = VK_TIMEOUT;
    for (int i = 0; i < 5; ++i) {
        if (abort_requested()) return false;
        wr = vkWaitForFences(device_, 1, &decode_fences_[dslot], VK_TRUE, 200000000ULL);
        if (wr != VK_TIMEOUT) break;
    }
    if (wr != VK_SUCCESS) {
        if (wr == VK_ERROR_DEVICE_LOST) gpu_lost_.store(true, std::memory_order_release);
        uint64_t comp_seq = 0;
        {
            std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
            comp_seq = completed_draw_seq_;
        }
        if (!abort_requested()) {
            CLOG("presenter: decode vkWaitForFences failed (res=%d, dslot=%d dec_slot=%d next_seq=%llu comp_seq=%llu fc=%d)",
                 (int)wr, dslot, decode_recording_plane_slot_,
                 (unsigned long long)next_draw_seq_, (unsigned long long)comp_seq, flight_count_);
        }
        if (wr != VK_TIMEOUT) {
            decode_fence_in_flight_[dslot] = false;
        }
        return false;
    }
    vkResetFences(device_, 1, &decode_fences_[dslot]);
    ReadDecodeTimestamps(dslot);
    decode_fence_in_flight_[dslot] = false;
    return true;
}

bool Presenter::WaitForPlaneSlotDecode(int plane_slot) {
    if (plane_slot < 0 || plane_slot >= kPlaneSlots) return true;
    const int dslot = plane_last_decode_slot_[plane_slot];
    if (dslot < 0 || dslot >= kDecodeSlots) return true;
    const bool ok = WaitForDecodeSlot(dslot);
    if (ok && plane_last_decode_slot_[plane_slot] == dslot) {
        plane_last_decode_slot_[plane_slot] = -1;
    }
    return ok;
}

bool Presenter::WaitForDecodePending() {
    for (int i = 0; i < kDecodeSlots; ++i) {
        if (!WaitForDecodeSlot(i)) return false;
    }
    for (int s = 0; s < kPlaneSlots; ++s) plane_last_decode_slot_[s] = -1;
    return true;
}

void Presenter::DrainDecodeFencesForShutdown() {
    if (device_ == VK_NULL_HANDLE || gpu_lost_.load(std::memory_order_acquire)) return;
    for (int i = 0; i < kDecodeSlots; ++i) {
        if (decode_fence_in_flight_[i] && decode_fences_[i] != VK_NULL_HANDLE) {
            if (vkWaitForFences(device_, 1, &decode_fences_[i], VK_TRUE, 500000000ULL) == VK_SUCCESS) {
                vkResetFences(device_, 1, &decode_fences_[i]);
                decode_fence_in_flight_[i] = false;
            } else {
                break;
            }
        }
    }
}

bool Presenter::BeginDecodeRecording(int target_plane_slot, VkCommandBuffer& out_cmd, uint64_t wait_draw_seq,
                                     bool timed, uint32_t frame_index, bool is_final_submit) {
    out_cmd = VK_NULL_HANDLE;
    if (decode_recording_) { CLOG("presenter: BeginDecodeRecording already recording"); return false; }
    if (target_plane_slot < 0 || target_plane_slot >= kPlaneSlots) return false;
    if (!WaitForDecodeSlot(decode_slot_)) return false;
    uint64_t gpu_wait_seq = 0;
    if (wait_draw_seq > 0) {
        if (draw_timeline_sem_ != VK_NULL_HANDLE) {
            // Defer synchronization to the GPU via VkTimelineSemaphoreSubmitInfo in SubmitDecodeRecording()
            // so CPU packet pushing + command buffer recording overlaps with the prior draw on Adreno.
            gpu_wait_seq = wait_draw_seq;
        } else if (!WaitForPlaneSlotDraw(wait_draw_seq)) {
            return false;
        }
    }
    VkCommandBuffer cmd = decode_cmds_[decode_slot_];
    const VkResult rr = vkResetCommandBuffer(cmd, 0);
    if (rr != VK_SUCCESS) { CLOG("presenter: decode vkResetCommandBuffer failed (%d)", (int)rr); return false; }
    VkCommandBufferBeginInfo bi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    bi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    const VkResult br = vkBeginCommandBuffer(cmd, &bi);
    if (br != VK_SUCCESS) { CLOG("presenter: decode vkBeginCommandBuffer failed (%d)", (int)br); return false; }
    decode_recording_timed_ = timed;
    decode_recording_wait_seq_ = gpu_wait_seq;
    if (timed && timestamps_ok_ && decode_query_pool_ != VK_NULL_HANDLE) {
        vkCmdResetQueryPool(cmd, decode_query_pool_, decode_slot_ * 2, 2);
    }
    decode_recording_ = true;
    decode_recording_plane_slot_ = target_plane_slot;
    decode_slot_timed_[decode_slot_] = false;
    decode_slot_frame_[decode_slot_] = frame_index;
    decode_slot_final_[decode_slot_] = is_final_submit;
    decode_slot_submit_ms_[decode_slot_] = 0.0;
    out_cmd = cmd;
    return true;
}

void Presenter::CancelDecodeRecording() {
    if (!decode_recording_) return;
    decode_recording_ = false;
    decode_recording_wait_seq_ = 0;
    VkCommandBuffer cmd = decode_cmds_[decode_slot_];
    vkEndCommandBuffer(cmd);
    vkResetCommandBuffer(cmd, 0);
}

bool Presenter::SubmitDecodeRecording() {
    if (!decode_recording_) return false;
    decode_recording_ = false;
    const uint64_t wait_seq = decode_recording_wait_seq_;
    decode_recording_wait_seq_ = 0;
    if (!decode_recording_timed_) decode_slot_timed_[decode_slot_] = false;
    VkCommandBuffer cmd = decode_cmds_[decode_slot_];
    const VkResult er = vkEndCommandBuffer(cmd);
    if (er != VK_SUCCESS) {
        CLOG("presenter: decode vkEndCommandBuffer failed (%d)", (int)er);
        return false;
    }
    decode_slot_submit_ms_[decode_slot_] = SteadyNowMs();
    VkSubmitInfo si{VK_STRUCTURE_TYPE_SUBMIT_INFO};
    si.commandBufferCount = 1;
    si.pCommandBuffers = &cmd;
    VkTimelineSemaphoreSubmitInfo tsi{VK_STRUCTURE_TYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO};
    // Wait at ALL_COMMANDS_BIT so PyroWave's initial TOP_OF_PIPE->GENERAL image layout transition
    // (and Adreno UBWC metadata transitions) cannot race the prior draw's fragment reads.
    VkPipelineStageFlags wait_stage = VK_PIPELINE_STAGE_ALL_COMMANDS_BIT;
    if (wait_seq > 0 && draw_timeline_sem_ != VK_NULL_HANDLE) {
        tsi.waitSemaphoreValueCount = 1;
        tsi.pWaitSemaphoreValues = &wait_seq;
        si.pNext = &tsi;
        si.waitSemaphoreCount = 1;
        si.pWaitSemaphores = &draw_timeline_sem_;
        si.pWaitDstStageMask = &wait_stage;
    }
    {
        std::lock_guard<std::mutex> qlk(queue_mutex_);
        const VkResult qr = vkQueueSubmit(queue_, 1, &si, decode_fences_[decode_slot_]);
        if (qr != VK_SUCCESS) {
            CLOG("presenter: decode vkQueueSubmit failed (%d)", (int)qr);
            return false;
        }
    }
    decode_fence_in_flight_[decode_slot_] = true;
    if (decode_recording_plane_slot_ >= 0 && decode_recording_plane_slot_ < kPlaneSlots) {
        plane_last_decode_slot_[decode_recording_plane_slot_] = decode_slot_;
    }
    plane_layout_[decode_recording_plane_slot_] = VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL;
    decode_slot_ = (decode_slot_ + 1) % kDecodeSlots;
    return true;
}

bool Presenter::WaitForPending() {
    // Wait for every outstanding submit: only used before diagnostic readback.
    while (flight_count_ > 0) {
        if (!WaitForOldest()) return false;
    }
    return true;
}

bool Presenter::WaitForOldest() {
    if (flight_count_ == 0) return true;
    // Find the oldest outstanding slot rather than assuming it is the non-current one: after a
    // wait the single outstanding submit can be either slot, and guessing wrong waits on a
    // fence that was never submitted.
    int slot = -1;
    for (int i = 0; i < kFlightSlots; ++i) {
        const int candidate = (oldest_ + i) % kFlightSlots;
        if (in_flight_[candidate]) { slot = candidate; break; }
    }
    if (slot < 0) { flight_count_ = 0; return true; }
    if (gpu_lost_.load(std::memory_order_acquire)) return false;
    const VkResult wr = vkWaitForFences(device_, 1, &fences_[slot], VK_TRUE, 1000000000ULL);
    if (wr != VK_SUCCESS) {
        CLOG("presenter: vkWaitForFences failed (res=%d, slot=%d)", (int)wr, slot);
        // Preserve in-flight flags on VK_TIMEOUT so active command buffers and unreset fences
        // are never reused prematurely; only fatal device errors abandon the slots.
        if (wr != VK_TIMEOUT) {
            gpu_lost_.store(true, std::memory_order_release);
            AbortDrawWaits();
            for (int i = 0; i < kFlightSlots; ++i) in_flight_[i] = false;
            flight_count_ = 0;
            hud_upload_slot_ = -1;
        }
        return false;
    }
    vkResetFences(device_, 1, &fences_[slot]);
    // The fence is signalled, so this slot's queries are complete and readable.
    ReadTimestamps(slot);
    if (ring_slot_seq_[slot] > 0) {
        {
            std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
            if (ring_slot_seq_[slot] > completed_draw_seq_) {
                completed_draw_seq_ = ring_slot_seq_[slot];
            }
        }
        ring_slot_seq_[slot] = 0;
        draw_sync_cv_.notify_all();
    }
    in_flight_[slot] = false;
    slot_sampled_[slot] = -1;
    if (hud_upload_slot_ == slot) hud_upload_slot_ = -1;
    flight_count_--;
    oldest_ = (slot + 1) % kFlightSlots;
    return true;
}

void Presenter::WaitForHudStagingIdle() {
    if (hud_upload_slot_ < 0 || !in_flight_[hud_upload_slot_]) {
        hud_upload_slot_ = -1;
        return;
    }
    while (hud_upload_slot_ >= 0 && in_flight_[hud_upload_slot_]) {
        if (!WaitForOldest()) {
            hud_upload_slot_ = -1;
            break;
        }
    }
}

void Presenter::UpdateEyeDescriptors(int s, int eye) {
    if (eye_descriptor_sets_[s][eye] == VK_NULL_HANDLE) return;
    const int periph_view = (layout_ == Layout::Foveated && !single_warped_stereo_ && !hybrid_periph_stereo_) ? eye : 0;
    const int focus_view = (layout_ == Layout::Foveated) ? (2 + eye) : 0;
    VkDescriptorImageInfo infos[7]{};
    VkWriteDescriptorSet writes[7]{};
    for (uint32_t i = 0; i < 6; i++) {
        const int v = (i < 3) ? periph_view : focus_view;
        const uint32_t pi = i % 3;
        VkImageView iv = view_planes_[s][v][pi].view;
        if (iv == VK_NULL_HANDLE && pi == 2) iv = view_planes_[s][v][1].view;
        infos[i].sampler = sampler_;
        infos[i].imageView = iv;
        infos[i].imageLayout = VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL;
        writes[i].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
        writes[i].dstSet = eye_descriptor_sets_[s][eye];
        writes[i].dstBinding = i;
        writes[i].descriptorCount = 1;
        writes[i].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
        writes[i].pImageInfo = &infos[i];
    }
    VkImageView mv_iv = mv_view_[s & 1][eye & 1];
    infos[6].sampler = sampler_;
    infos[6].imageView = (mv_iv != VK_NULL_HANDLE) ? mv_iv : view_planes_[s][periph_view][0].view;
    infos[6].imageLayout = (mv_iv != VK_NULL_HANDLE) ? VK_IMAGE_LAYOUT_GENERAL : VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL;
    writes[6].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    writes[6].dstSet = eye_descriptor_sets_[s][eye];
    writes[6].dstBinding = 6;
    writes[6].descriptorCount = 1;
    writes[6].descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    writes[6].pImageInfo = &infos[6];
    vkUpdateDescriptorSets(device_, 7, writes, 0, nullptr);
}

void Presenter::CreateOpticalFlowResources() {
    if (device_ == VK_NULL_HANDLE || optical_flow_pipeline_ != VK_NULL_HANDLE) return;

    // Allocate double-buffered 256x256 RGBA16F motion-vector textures per eye so
    // frame N+1's optical flow never overwrites the MV texture sampled by frame N's repeat render.
    mv_width_ = 256;
    mv_height_ = 256;
    for (int p = 0; p < 2; ++p) {
        for (int e = 0; e < 2; ++e) {
            VkImageCreateInfo ici{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
            ici.imageType = VK_IMAGE_TYPE_2D;
            ici.format = VK_FORMAT_R16G16B16A16_SFLOAT;
            ici.extent = {mv_width_, mv_height_, 1};
            ici.mipLevels = 1;
            ici.arrayLayers = 1;
            ici.samples = VK_SAMPLE_COUNT_1_BIT;
            ici.tiling = VK_IMAGE_TILING_OPTIMAL;
            ici.usage = VK_IMAGE_USAGE_STORAGE_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
            ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
            if (vkCreateImage(device_, &ici, nullptr, &mv_image_[p][e]) != VK_SUCCESS) {
                DestroyOpticalFlowResources();
                return;
            }
            VkMemoryRequirements req{};
            vkGetImageMemoryRequirements(device_, mv_image_[p][e], &req);
            VkPhysicalDeviceMemoryProperties mem_props{};
            vkGetPhysicalDeviceMemoryProperties(physical_, &mem_props);
            uint32_t mem_idx = UINT32_MAX;
            for (uint32_t i = 0; i < mem_props.memoryTypeCount; ++i) {
                if ((req.memoryTypeBits & (1u << i)) &&
                    (mem_props.memoryTypes[i].propertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT)) {
                    mem_idx = i;
                    break;
                }
            }
            if (mem_idx == UINT32_MAX) {
                DestroyOpticalFlowResources();
                return;
            }
            VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
            mai.allocationSize = req.size;
            mai.memoryTypeIndex = mem_idx;
            if (vkAllocateMemory(device_, &mai, nullptr, &mv_memory_[p][e]) != VK_SUCCESS ||
                vkBindImageMemory(device_, mv_image_[p][e], mv_memory_[p][e], 0) != VK_SUCCESS) {
                DestroyOpticalFlowResources();
                return;
            }
            VkImageViewCreateInfo ivci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
            ivci.image = mv_image_[p][e];
            ivci.viewType = VK_IMAGE_VIEW_TYPE_2D;
            ivci.format = VK_FORMAT_R16G16B16A16_SFLOAT;
            ivci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            if (vkCreateImageView(device_, &ivci, nullptr, &mv_view_[p][e]) != VK_SUCCESS) {
                DestroyOpticalFlowResources();
                return;
            }
        }
    }

    VkDescriptorSetLayoutBinding bindings[3]{};
    bindings[0] = {0, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr};
    bindings[1] = {1, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr};
    bindings[2] = {2, VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 1, VK_SHADER_STAGE_COMPUTE_BIT, nullptr};
    VkDescriptorSetLayoutCreateInfo dlci{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
    dlci.bindingCount = 3;
    dlci.pBindings = bindings;
    if (vkCreateDescriptorSetLayout(device_, &dlci, nullptr, &optical_flow_ds_layout_) != VK_SUCCESS) {
        DestroyOpticalFlowResources();
        return;
    }

    VkDescriptorPoolSize pool_sizes[2] = {
        {VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 4 * kOpticalFlowRing},
        {VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 2 * kOpticalFlowRing},
    };
    VkDescriptorPoolCreateInfo dpci{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};
    dpci.maxSets = 2 * kOpticalFlowRing;
    dpci.poolSizeCount = 2;
    dpci.pPoolSizes = pool_sizes;
    if (vkCreateDescriptorPool(device_, &dpci, nullptr, &optical_flow_ds_pool_) != VK_SUCCESS) {
        DestroyOpticalFlowResources();
        return;
    }
    VkDescriptorSetLayout dsl[2 * kOpticalFlowRing];
    for (int i = 0; i < 2 * kOpticalFlowRing; ++i) dsl[i] = optical_flow_ds_layout_;
    VkDescriptorSet flat_of_sets[2 * kOpticalFlowRing]{};
    VkDescriptorSetAllocateInfo dsai{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
    dsai.descriptorPool = optical_flow_ds_pool_;
    dsai.descriptorSetCount = 2 * kOpticalFlowRing;
    dsai.pSetLayouts = dsl;
    if (vkAllocateDescriptorSets(device_, &dsai, flat_of_sets) != VK_SUCCESS) {
        DestroyOpticalFlowResources();
        return;
    }
    for (int f = 0; f < kOpticalFlowRing; ++f) {
        optical_flow_ds_[f][0] = flat_of_sets[f * 2 + 0];
        optical_flow_ds_[f][1] = flat_of_sets[f * 2 + 1];
    }

    VkPushConstantRange pcr{};
    pcr.stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;
    pcr.offset = 0;
    pcr.size = sizeof(float) * 6;
    VkPipelineLayoutCreateInfo plci{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    plci.setLayoutCount = 1;
    plci.pSetLayouts = &optical_flow_ds_layout_;
    plci.pushConstantRangeCount = 1;
    plci.pPushConstantRanges = &pcr;
    if (vkCreatePipelineLayout(device_, &plci, nullptr, &optical_flow_layout_) != VK_SUCCESS) {
        DestroyOpticalFlowResources();
        return;
    }

    VkShaderModule comp = MakeShaderModule(device_, kOpticalFlowCompSpv, kOpticalFlowCompSpvSize);
    if (comp == VK_NULL_HANDLE) {
        DestroyOpticalFlowResources();
        return;
    }
    VkComputePipelineCreateInfo cpci{VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO};
    cpci.stage.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    cpci.stage.stage = VK_SHADER_STAGE_COMPUTE_BIT;
    cpci.stage.module = comp;
    cpci.stage.pName = "main";
    cpci.layout = optical_flow_layout_;
    const VkResult r = vkCreateComputePipelines(device_, pipeline_cache_, 1, &cpci, nullptr, &optical_flow_pipeline_);
    vkDestroyShaderModule(device_, comp, nullptr);
    if (r != VK_SUCCESS) {
        DestroyOpticalFlowResources();
    }
}

void Presenter::DestroyOpticalFlowResources() {
    if (device_ == VK_NULL_HANDLE) return;
    if (optical_flow_pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, optical_flow_pipeline_, nullptr); optical_flow_pipeline_ = VK_NULL_HANDLE; }
    if (optical_flow_layout_ != VK_NULL_HANDLE) { vkDestroyPipelineLayout(device_, optical_flow_layout_, nullptr); optical_flow_layout_ = VK_NULL_HANDLE; }
    if (optical_flow_ds_pool_ != VK_NULL_HANDLE) { vkDestroyDescriptorPool(device_, optical_flow_ds_pool_, nullptr); optical_flow_ds_pool_ = VK_NULL_HANDLE; }
    if (optical_flow_ds_layout_ != VK_NULL_HANDLE) { vkDestroyDescriptorSetLayout(device_, optical_flow_ds_layout_, nullptr); optical_flow_ds_layout_ = VK_NULL_HANDLE; }
    for (int f = 0; f < kOpticalFlowRing; ++f) {
        optical_flow_ds_[f][0] = optical_flow_ds_[f][1] = VK_NULL_HANDLE;
    }
    optical_flow_ring_idx_ = 0;
    for (int p = 0; p < 2; ++p) {
        for (int e = 0; e < 2; ++e) {
            if (mv_view_[p][e] != VK_NULL_HANDLE) { vkDestroyImageView(device_, mv_view_[p][e], nullptr); mv_view_[p][e] = VK_NULL_HANDLE; }
            if (mv_image_[p][e] != VK_NULL_HANDLE) { vkDestroyImage(device_, mv_image_[p][e], nullptr); mv_image_[p][e] = VK_NULL_HANDLE; }
            if (mv_memory_[p][e] != VK_NULL_HANDLE) { vkFreeMemory(device_, mv_memory_[p][e], nullptr); mv_memory_[p][e] = VK_NULL_HANDLE; }
        }
    }
    mv_width_ = 0;
    mv_height_ = 0;
    mv_layout_inited_ = false;
}

void Presenter::DispatchOpticalFlow(VkCommandBuffer cmd, int eye, int prev_slot, int curr_slot,
                                    VkImageView dst_mv_view, uint32_t dst_w, uint32_t dst_h,
                                    VkImage dst_mv_img) {
    const int e = eye & 1;
    if (optical_flow_pipeline_ == VK_NULL_HANDLE || dst_mv_view == VK_NULL_HANDLE || dst_w == 0 || dst_h == 0) return;
    if (prev_slot < 0 || prev_slot >= kPlaneSlots || curr_slot < 0 || curr_slot >= kPlaneSlots) return;
    const int periph_view = (layout_ == Layout::Foveated) ? e : 0;
    VkImageView prev_y = view_planes_[prev_slot][periph_view][0].view;
    VkImageView curr_y = view_planes_[curr_slot][periph_view][0].view;
    if (prev_y == VK_NULL_HANDLE || curr_y == VK_NULL_HANDLE) return;

    if (e == 0) {
        optical_flow_ring_idx_ = (optical_flow_ring_idx_ + 1) % kOpticalFlowRing;
    }
    VkDescriptorSet ds = optical_flow_ds_[optical_flow_ring_idx_][e];
    if (ds == VK_NULL_HANDLE) return;

    VkDescriptorImageInfo infos[3]{};
    infos[0] = {sampler_, prev_y, VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL};
    infos[1] = {sampler_, curr_y, VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL};
    infos[2] = {VK_NULL_HANDLE, dst_mv_view, VK_IMAGE_LAYOUT_GENERAL};
    VkWriteDescriptorSet writes[3]{};
    writes[0] = {VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, nullptr, ds, 0, 0, 1, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, &infos[0], nullptr, nullptr};
    writes[1] = {VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, nullptr, ds, 1, 0, 1, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, &infos[1], nullptr, nullptr};
    writes[2] = {VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, nullptr, ds, 2, 0, 1, VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, &infos[2], nullptr, nullptr};
    vkUpdateDescriptorSets(device_, 3, writes, 0, nullptr);

    const int mv_p = curr_slot & 1;
    const bool is_internal = (dst_mv_view == mv_view_[mv_p][e]);
    VkImage target_img = is_internal ? mv_image_[mv_p][e] : dst_mv_img;
    if (target_img != VK_NULL_HANDLE) {
        VkImageMemoryBarrier to_gen{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        to_gen.srcAccessMask = is_internal ? VK_ACCESS_SHADER_READ_BIT : 0;
        to_gen.dstAccessMask = VK_ACCESS_SHADER_WRITE_BIT;
        to_gen.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        to_gen.newLayout = VK_IMAGE_LAYOUT_GENERAL;
        to_gen.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_gen.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_gen.image = target_img;
        to_gen.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdPipelineBarrier(cmd,
                             is_internal ? VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT : VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                             VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &to_gen);
    }

    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, optical_flow_pipeline_);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, optical_flow_layout_, 0, 1, &ds, 0, nullptr);

    const float pc[6] = {
        1.0f / static_cast<float>(dst_w),
        1.0f / static_cast<float>(dst_h),
        1.0f / static_cast<float>(std::max<uint32_t>(1u, periph_w_ > 0 ? periph_w_ : canvas_width_)),
        1.0f / static_cast<float>(std::max<uint32_t>(1u, periph_h_ > 0 ? periph_h_ : canvas_height_)),
        4.0f,
        0.030f,
    };
    vkCmdPushConstants(cmd, optical_flow_layout_, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(pc), pc);
    vkCmdDispatch(cmd, (dst_w + 7) / 8, (dst_h + 7) / 8, 1);

    if (!is_internal && target_img != VK_NULL_HANDLE) {
        VkImageMemoryBarrier to_color{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        to_color.srcAccessMask = VK_ACCESS_SHADER_WRITE_BIT;
        to_color.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT | VK_ACCESS_SHADER_READ_BIT;
        to_color.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
        to_color.newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        to_color.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_color.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_color.image = target_img;
        to_color.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                             VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &to_color);
    } else {
        VkMemoryBarrier barrier{VK_STRUCTURE_TYPE_MEMORY_BARRIER};
        barrier.srcAccessMask = VK_ACCESS_SHADER_WRITE_BIT;
        barrier.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                             0, 1, &barrier, 0, nullptr, 0, nullptr);
    }
}

void Presenter::Shutdown() {
    if (device_ == VK_NULL_HANDLE) return;
    AbortDrawWaits();
    // Drain bounded fences instead of blocking indefinitely in vkDeviceWaitIdle if a GPU hang
    // wedged the queue, preventing OS destroy-timeout process kills during app exit.
    bool drained = !gpu_lost_.load(std::memory_order_acquire);
    for (int i = 0; i < kDecodeSlots && drained; ++i) {
        if (decode_fence_in_flight_[i] && decode_fences_[i] != VK_NULL_HANDLE) {
            if (vkWaitForFences(device_, 1, &decode_fences_[i], VK_TRUE, 500000000ULL) == VK_SUCCESS) {
                vkResetFences(device_, 1, &decode_fences_[i]);
                decode_fence_in_flight_[i] = false;
            } else {
                drained = false;
            }
        }
    }
    if (drained) {
        for (int i = 0; i < kFlightSlots; ++i) {
            if (!in_flight_[i] || fences_[i] == VK_NULL_HANDLE) continue;
            if (vkWaitForFences(device_, 1, &fences_[i], VK_TRUE, 500000000ULL) == VK_SUCCESS) {
                vkResetFences(device_, 1, &fences_[i]);
                in_flight_[i] = false;
            } else {
                drained = false;
                break;
            }
        }
    }
    if (drained) {
        vkDeviceWaitIdle(device_);
    } else {
        CLOG("presenter: Shutdown skipping vkDeviceWaitIdle (GPU busy/wedged)");
    }
    gpu_lost_.store(false, std::memory_order_relaxed);
    for (auto& entry : eye_framebuffers_) {
        if (entry.second.framebuffer != VK_NULL_HANDLE) vkDestroyFramebuffer(device_, entry.second.framebuffer, nullptr);
        if (entry.second.fdm_view != VK_NULL_HANDLE) vkDestroyImageView(device_, entry.second.fdm_view, nullptr);
        if (entry.second.view != VK_NULL_HANDLE) vkDestroyImageView(device_, entry.second.view, nullptr);
    }
    eye_framebuffers_.clear();
    ClearFocusFramebuffers();
    for (auto& entry : hud_quad_framebuffers_) {
        if (entry.second.framebuffer != VK_NULL_HANDLE) vkDestroyFramebuffer(device_, entry.second.framebuffer, nullptr);
        if (entry.second.view != VK_NULL_HANDLE) vkDestroyImageView(device_, entry.second.view, nullptr);
    }
    hud_quad_framebuffers_.clear();
    for (auto f : fences_) {
        if (f != VK_NULL_HANDLE) vkDestroyFence(device_, f, nullptr);
    }
    fence_ = VK_NULL_HANDLE;
    for (int i = 0; i < kFlightSlots; i++) {
        fences_[i] = VK_NULL_HANDLE;
        cmd_buffers_[i] = VK_NULL_HANDLE;
        slot_sampled_[i] = -1;
        ring_slot_seq_[i] = 0;
        in_flight_[i] = false;
        slot_decoded_[i] = false;
        slot_drew_[i] = false;
        slot_preserve_decode_[i] = false;
    }
    if (cmd_pool_ != VK_NULL_HANDLE) { vkDestroyCommandPool(device_, cmd_pool_, nullptr); cmd_pool_ = VK_NULL_HANDLE; }
    cmd_ = VK_NULL_HANDLE;
    for (int i = 0; i < kDecodeSlots; ++i) {
        if (decode_fences_[i] != VK_NULL_HANDLE) { vkDestroyFence(device_, decode_fences_[i], nullptr); decode_fences_[i] = VK_NULL_HANDLE; }
        decode_fence_in_flight_[i] = false;
        decode_slot_timed_[i] = false;
        decode_slot_frame_[i] = UINT32_MAX;
        decode_slot_final_[i] = true;
        decode_slot_submit_ms_[i] = 0.0;
        decode_cmds_[i] = VK_NULL_HANDLE;
    }
    decode_slot_ = 0;
    decode_recording_ = false;
    decode_recording_plane_slot_ = 0;
    if (decode_cmd_pool_ != VK_NULL_HANDLE) { vkDestroyCommandPool(device_, decode_cmd_pool_, nullptr); decode_cmd_pool_ = VK_NULL_HANDLE; }
    if (draw_timeline_sem_ != VK_NULL_HANDLE) { vkDestroySemaphore(device_, draw_timeline_sem_, nullptr); draw_timeline_sem_ = VK_NULL_HANDLE; }
    wait_semaphores_fn_ = nullptr;
    {
        std::lock_guard<std::mutex> dlk(draw_sync_mutex_);
        draw_wait_abort_ = false;
        next_draw_seq_ = 1;
        completed_draw_seq_ = 0;
        for (int i = 0; i < kPlaneSlots; ++i) slot_last_draw_seq_[i] = 0;
    }
    for (int i = 0; i < kPlaneSlots; ++i) plane_last_decode_slot_[i] = -1;
    if (decode_query_pool_ != VK_NULL_HANDLE) { vkDestroyQueryPool(device_, decode_query_pool_, nullptr); decode_query_pool_ = VK_NULL_HANDLE; }
    if (query_pool_ != VK_NULL_HANDLE) { vkDestroyQueryPool(device_, query_pool_, nullptr); query_pool_ = VK_NULL_HANDLE; }
    timestamps_ok_ = false;
    logged_query_fail_ = false;
    decode_timing_tracker_.Reset();
    gpu_decode_latency_ms_.store(0.0, std::memory_order_relaxed);
    gpu_decode_busy_ms_.store(0.0, std::memory_order_relaxed);
    external_decode_ema_ms_.store(0.0, std::memory_order_relaxed);
    hybrid_post_decode_ema_ms_.store(0.0, std::memory_order_relaxed);
    ClearDirectAhbBindings();
    DestroyOpticalFlowResources();
    if (pipeline_single_warped_focus_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_single_warped_focus_, nullptr); pipeline_single_warped_focus_ = VK_NULL_HANDLE; }
    if (pipeline_single_warped_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_single_warped_, nullptr); pipeline_single_warped_ = VK_NULL_HANDLE; }
    if (pipeline_focus_overlay_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_focus_overlay_, nullptr); pipeline_focus_overlay_ = VK_NULL_HANDLE; }
    if (pipeline_focus_layer_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_focus_layer_, nullptr); pipeline_focus_layer_ = VK_NULL_HANDLE; }
    if (pipeline_focus_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_focus_, nullptr); pipeline_focus_ = VK_NULL_HANDLE; }
    if (pipeline_periph_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_periph_, nullptr); pipeline_periph_ = VK_NULL_HANDLE; }
    if (pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_, nullptr); pipeline_ = VK_NULL_HANDLE; }
    for (int i = 0; i < 2; i++) {
        if (direct_fdm_staging_mapped_[i]) { vkUnmapMemory(device_, direct_fdm_staging_mem_[i]); direct_fdm_staging_mapped_[i] = nullptr; }
        if (direct_fdm_staging_[i] != VK_NULL_HANDLE) { vkDestroyBuffer(device_, direct_fdm_staging_[i], nullptr); direct_fdm_staging_[i] = VK_NULL_HANDLE; }
        if (direct_fdm_staging_mem_[i] != VK_NULL_HANDLE) { vkFreeMemory(device_, direct_fdm_staging_mem_[i], nullptr); direct_fdm_staging_mem_[i] = VK_NULL_HANDLE; }
        if (direct_fdm_images_[i] != VK_NULL_HANDLE) { vkDestroyImage(device_, direct_fdm_images_[i], nullptr); direct_fdm_images_[i] = VK_NULL_HANDLE; }
        if (direct_fdm_memories_[i] != VK_NULL_HANDLE) { vkFreeMemory(device_, direct_fdm_memories_[i], nullptr); direct_fdm_memories_[i] = VK_NULL_HANDLE; }
        direct_fdm_dirty_[i] = false;
        direct_fdm_inited_[i] = false;
    }
    direct_fdm_ = false;
    if (pipeline_layout_ != VK_NULL_HANDLE) { vkDestroyPipelineLayout(device_, pipeline_layout_, nullptr); pipeline_layout_ = VK_NULL_HANDLE; }
    if (descriptor_pool_ != VK_NULL_HANDLE) { vkDestroyDescriptorPool(device_, descriptor_pool_, nullptr); descriptor_pool_ = VK_NULL_HANDLE; }
    if (descriptor_layout_ != VK_NULL_HANDLE) { vkDestroyDescriptorSetLayout(device_, descriptor_layout_, nullptr); descriptor_layout_ = VK_NULL_HANDLE; }
    if (sampler_ != VK_NULL_HANDLE) { vkDestroySampler(device_, sampler_, nullptr); sampler_ = VK_NULL_HANDLE; }
    if (hud_quad_render_pass_ != VK_NULL_HANDLE) { vkDestroyRenderPass(device_, hud_quad_render_pass_, nullptr); hud_quad_render_pass_ = VK_NULL_HANDLE; }
    if (focus_render_pass_ != VK_NULL_HANDLE) { vkDestroyRenderPass(device_, focus_render_pass_, nullptr); focus_render_pass_ = VK_NULL_HANDLE; }
    if (render_pass_ != VK_NULL_HANDLE) { vkDestroyRenderPass(device_, render_pass_, nullptr); render_pass_ = VK_NULL_HANDLE; }
    for (int s = 0; s < kPlaneSlots; s++) {
        eye_descriptor_sets_[s][0] = eye_descriptor_sets_[s][1] = VK_NULL_HANDLE;
        plane_layout_[s] = VK_IMAGE_LAYOUT_UNDEFINED;
        for (int v = 0; v < 4; v++) {
            DestroyViewPlanes(s, v);
        }
    }
    recording_ = false;
    current_ = 0;
    flight_count_ = 0;
    oldest_ = 0;
    active_decode_slot_ = 0;
    active_periph_slot_ = 0;
    recording_plane_slot_ = 0;
    recording_periph_slot_ = 0;
    init_hybrid_periph_ = false;
    hybrid_periph_stereo_ = false;
    hybrid_periph_w_ = 0;
    hybrid_periph_h_ = 0;
    single_warped_stereo_ = false;
    single_warped_w_ = 0;
    single_warped_h_ = 0;
    if (hud_quad_pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, hud_quad_pipeline_, nullptr); hud_quad_pipeline_ = VK_NULL_HANDLE; }
    if (focus_hud_pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, focus_hud_pipeline_, nullptr); focus_hud_pipeline_ = VK_NULL_HANDLE; }
    if (hud_pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, hud_pipeline_, nullptr); hud_pipeline_ = VK_NULL_HANDLE; }
    if (pipeline_cache_ != VK_NULL_HANDLE) { vkDestroyPipelineCache(device_, pipeline_cache_, nullptr); pipeline_cache_ = VK_NULL_HANDLE; }
    if (hud_pipeline_layout_ != VK_NULL_HANDLE) { vkDestroyPipelineLayout(device_, hud_pipeline_layout_, nullptr); hud_pipeline_layout_ = VK_NULL_HANDLE; }
    if (hud_descriptor_pool_ != VK_NULL_HANDLE) { vkDestroyDescriptorPool(device_, hud_descriptor_pool_, nullptr); hud_descriptor_pool_ = VK_NULL_HANDLE; }
    if (hud_descriptor_layout_ != VK_NULL_HANDLE) { vkDestroyDescriptorSetLayout(device_, hud_descriptor_layout_, nullptr); hud_descriptor_layout_ = VK_NULL_HANDLE; }
    hud_descriptor_set_ = VK_NULL_HANDLE;
    if (hud_view_ != VK_NULL_HANDLE) { vkDestroyImageView(device_, hud_view_, nullptr); hud_view_ = VK_NULL_HANDLE; }
    if (hud_image_ != VK_NULL_HANDLE) { vkDestroyImage(device_, hud_image_, nullptr); hud_image_ = VK_NULL_HANDLE; }
    if (hud_memory_ != VK_NULL_HANDLE) { vkFreeMemory(device_, hud_memory_, nullptr); hud_memory_ = VK_NULL_HANDLE; }
    if (hud_staging_mapped_) { vkUnmapMemory(device_, hud_staging_memory_); hud_staging_mapped_ = nullptr; }
    if (hud_staging_ != VK_NULL_HANDLE) { vkDestroyBuffer(device_, hud_staging_, nullptr); hud_staging_ = VK_NULL_HANDLE; }
    if (hud_staging_memory_ != VK_NULL_HANDLE) { vkFreeMemory(device_, hud_staging_memory_, nullptr); hud_staging_memory_ = VK_NULL_HANDLE; }
    hud_visible_.store(false, std::memory_order_relaxed);
    hud_upload_pending_ = false;
    hud_image_inited_ = false;
    hud_quad_mode_ = false;
    hud_quad_dirty_ = false;
    hud_upload_slot_ = -1;
    dual_chroma_supported_ = false;
    foveation_fdm_ = false;
    chroma444_ = false;
    focus_cdf97_ = false;
    ycocg_.store(false, std::memory_order_release);
    focus_ycocg_.store(false, std::memory_order_release);
    pipeline_focus_dual_chroma_ = false;
    device_ = VK_NULL_HANDLE;
}

namespace {
// 5x7 font (5 columns, 7 rows; bit 0 = top row, bit 6 = bottom row).
static void GetGlyph5x7(char c, uint8_t out[5]) {
    static const struct { char ch; uint8_t col[5]; } kFont[] = {
        {' ', {0x00,0x00,0x00,0x00,0x00}}, {'0', {0x3E,0x51,0x49,0x45,0x3E}},
        {'1', {0x00,0x42,0x7F,0x40,0x00}}, {'2', {0x42,0x61,0x51,0x49,0x46}},
        {'3', {0x21,0x41,0x45,0x4B,0x31}}, {'4', {0x18,0x14,0x12,0x7F,0x10}},
        {'5', {0x27,0x45,0x45,0x45,0x39}}, {'6', {0x3C,0x4A,0x49,0x49,0x30}},
        {'7', {0x01,0x71,0x09,0x05,0x03}}, {'8', {0x36,0x49,0x49,0x49,0x36}},
        {'9', {0x06,0x49,0x49,0x29,0x1E}},
        {'A', {0x7E,0x11,0x11,0x11,0x7E}}, {'B', {0x7F,0x49,0x49,0x49,0x36}},
        {'C', {0x3E,0x41,0x41,0x41,0x22}}, {'D', {0x7F,0x41,0x41,0x22,0x1C}},
        {'E', {0x7F,0x49,0x49,0x49,0x41}}, {'F', {0x7F,0x09,0x09,0x09,0x01}},
        {'G', {0x3E,0x41,0x49,0x49,0x7A}}, {'H', {0x7F,0x08,0x08,0x08,0x7F}},
        {'I', {0x00,0x41,0x7F,0x41,0x00}}, {'J', {0x20,0x40,0x41,0x3F,0x01}},
        {'K', {0x7F,0x08,0x14,0x22,0x41}}, {'L', {0x7F,0x40,0x40,0x40,0x40}},
        {'M', {0x7F,0x02,0x0C,0x02,0x7F}}, {'N', {0x7F,0x04,0x08,0x10,0x7F}},
        {'O', {0x3E,0x41,0x41,0x41,0x3E}}, {'P', {0x7F,0x09,0x09,0x09,0x06}},
        {'Q', {0x3E,0x41,0x51,0x21,0x5E}}, {'R', {0x7F,0x09,0x19,0x29,0x46}},
        {'S', {0x46,0x49,0x49,0x49,0x31}}, {'T', {0x01,0x01,0x7F,0x01,0x01}},
        {'U', {0x3F,0x40,0x40,0x40,0x3F}}, {'V', {0x1F,0x20,0x40,0x20,0x1F}},
        {'W', {0x3F,0x40,0x38,0x40,0x3F}}, {'X', {0x63,0x14,0x08,0x14,0x63}},
        {'Y', {0x07,0x08,0x70,0x08,0x07}}, {'Z', {0x61,0x51,0x49,0x45,0x43}},
        {'a', {0x20,0x54,0x54,0x54,0x78}}, {'b', {0x7F,0x48,0x44,0x44,0x38}},
        {'c', {0x38,0x44,0x44,0x44,0x20}}, {'d', {0x38,0x44,0x44,0x48,0x7F}},
        {'e', {0x38,0x54,0x54,0x54,0x18}}, {'f', {0x08,0x7E,0x09,0x01,0x02}},
        {'g', {0x08,0x54,0x54,0x54,0x3C}}, {'h', {0x7F,0x08,0x04,0x04,0x78}},
        {'i', {0x00,0x44,0x7D,0x40,0x00}}, {'j', {0x20,0x40,0x44,0x3D,0x00}},
        {'k', {0x7F,0x10,0x28,0x44,0x00}}, {'l', {0x00,0x41,0x7F,0x40,0x00}},
        {'m', {0x7C,0x04,0x18,0x04,0x78}}, {'n', {0x7C,0x08,0x04,0x04,0x78}},
        {'o', {0x38,0x44,0x44,0x44,0x38}}, {'p', {0x7C,0x14,0x14,0x14,0x08}},
        {'q', {0x08,0x14,0x14,0x18,0x7C}}, {'r', {0x7C,0x08,0x04,0x04,0x08}},
        {'s', {0x48,0x54,0x54,0x54,0x20}}, {'t', {0x04,0x3F,0x44,0x40,0x20}},
        {'u', {0x3C,0x40,0x40,0x20,0x7C}}, {'v', {0x1C,0x20,0x40,0x20,0x1C}},
        {'w', {0x3C,0x40,0x30,0x40,0x3C}}, {'x', {0x44,0x28,0x10,0x28,0x44}},
        {'y', {0x0C,0x50,0x50,0x50,0x3C}}, {'z', {0x44,0x64,0x54,0x4C,0x44}},
        {':', {0x00,0x36,0x36,0x00,0x00}}, {'.', {0x00,0x60,0x60,0x00,0x00}},
        {'/', {0x20,0x10,0x08,0x04,0x02}}, {'%', {0x23,0x13,0x08,0x64,0x62}},
        {'-', {0x08,0x08,0x08,0x08,0x08}}, {'+', {0x08,0x08,0x3E,0x08,0x08}},
        {'|', {0x00,0x00,0x7F,0x00,0x00}}, {'(', {0x00,0x1C,0x22,0x41,0x00}},
        {')', {0x00,0x41,0x22,0x1C,0x00}}, {'_', {0x40,0x40,0x40,0x40,0x40}},
    };
    for (const auto& g : kFont) {
        if (g.ch == c) { std::memcpy(out, g.col, 5); return; }
    }
    std::memset(out, 0, 5);
}
} // namespace

bool Presenter::CreateHud(std::string& error) {
    VkImageCreateInfo ici{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    ici.imageType = VK_IMAGE_TYPE_2D;
    ici.format = VK_FORMAT_R8G8B8A8_UNORM;
    ici.extent = {kHudWidth, kHudHeight, 1};
    ici.mipLevels = 1;
    ici.arrayLayers = 1;
    ici.samples = VK_SAMPLE_COUNT_1_BIT;
    ici.tiling = VK_IMAGE_TILING_OPTIMAL;
    ici.usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
    ici.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    if (vkCreateImage(device_, &ici, nullptr, &hud_image_) != VK_SUCCESS) {
        error = "hud vkCreateImage failed"; return false;
    }
    VkMemoryRequirements mr{};
    vkGetImageMemoryRequirements(device_, hud_image_, &mr);
    const uint32_t mem_type = FindMemoryType(physical_, mr.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    if (mem_type == UINT32_MAX) { error = "hud no device memory"; return false; }
    VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    mai.allocationSize = mr.size;
    mai.memoryTypeIndex = mem_type;
    if (vkAllocateMemory(device_, &mai, nullptr, &hud_memory_) != VK_SUCCESS) {
        error = "hud vkAllocateMemory failed"; return false;
    }
    vkBindImageMemory(device_, hud_image_, hud_memory_, 0);

    VkImageViewCreateInfo vci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
    vci.image = hud_image_;
    vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vci.format = VK_FORMAT_R8G8B8A8_UNORM;
    vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    if (vkCreateImageView(device_, &vci, nullptr, &hud_view_) != VK_SUCCESS) {
        error = "hud vkCreateImageView failed"; return false;
    }

    VkBufferCreateInfo bci{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    bci.size = size_t(kHudWidth) * kHudHeight * 4;
    bci.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
    bci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    if (vkCreateBuffer(device_, &bci, nullptr, &hud_staging_) != VK_SUCCESS) {
        error = "hud vkCreateBuffer failed"; return false;
    }
    VkMemoryRequirements bmr{};
    vkGetBufferMemoryRequirements(device_, hud_staging_, &bmr);
    const uint32_t btype = FindMemoryType(physical_, bmr.memoryTypeBits,
        VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    if (btype == UINT32_MAX) { error = "hud no host memory"; return false; }
    VkMemoryAllocateInfo bmai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    bmai.allocationSize = bmr.size;
    bmai.memoryTypeIndex = btype;
    if (vkAllocateMemory(device_, &bmai, nullptr, &hud_staging_memory_) != VK_SUCCESS) {
        error = "hud staging alloc failed"; return false;
    }
    vkBindBufferMemory(device_, hud_staging_, hud_staging_memory_, 0);
    if (vkMapMemory(device_, hud_staging_memory_, 0, bci.size, 0, &hud_staging_mapped_) != VK_SUCCESS) {
        error = "hud vkMapMemory failed"; return false;
    }

    VkDescriptorSetLayoutBinding binding{};
    binding.binding = 0;
    binding.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    binding.descriptorCount = 1;
    binding.stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT;
    VkDescriptorSetLayoutCreateInfo dlci{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
    dlci.bindingCount = 1;
    dlci.pBindings = &binding;
    if (vkCreateDescriptorSetLayout(device_, &dlci, nullptr, &hud_descriptor_layout_) != VK_SUCCESS) {
        error = "hud descriptor layout failed"; return false;
    }
    VkDescriptorPoolSize dps{VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1};
    VkDescriptorPoolCreateInfo dpci{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};
    dpci.maxSets = 1;
    dpci.poolSizeCount = 1;
    dpci.pPoolSizes = &dps;
    if (vkCreateDescriptorPool(device_, &dpci, nullptr, &hud_descriptor_pool_) != VK_SUCCESS) {
        error = "hud descriptor pool failed"; return false;
    }
    VkDescriptorSetAllocateInfo dsai{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
    dsai.descriptorPool = hud_descriptor_pool_;
    dsai.descriptorSetCount = 1;
    dsai.pSetLayouts = &hud_descriptor_layout_;
    if (vkAllocateDescriptorSets(device_, &dsai, &hud_descriptor_set_) != VK_SUCCESS) {
        error = "hud allocate descriptor failed"; return false;
    }
    VkDescriptorImageInfo dii{sampler_, hud_view_, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
    VkWriteDescriptorSet wds{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
    wds.dstSet = hud_descriptor_set_;
    wds.dstBinding = 0;
    wds.descriptorCount = 1;
    wds.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    wds.pImageInfo = &dii;
    vkUpdateDescriptorSets(device_, 1, &wds, 0, nullptr);

    VkPushConstantRange hud_push{VK_SHADER_STAGE_VERTEX_BIT, 0, sizeof(float) * 12};
    VkPipelineLayoutCreateInfo plci{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    plci.setLayoutCount = 1;
    plci.pSetLayouts = &hud_descriptor_layout_;
    plci.pushConstantRangeCount = 1;
    plci.pPushConstantRanges = &hud_push;
    if (vkCreatePipelineLayout(device_, &plci, nullptr, &hud_pipeline_layout_) != VK_SUCCESS) {
        error = "hud pipeline layout failed"; return false;
    }

    VkShaderModule vert = MakeShaderModule(device_, kHudVertSpv, kHudVertSpvSize);
    VkShaderModule frag = MakeShaderModule(device_, kHudFragSpv, kHudFragSpvSize);
    if (vert == VK_NULL_HANDLE || frag == VK_NULL_HANDLE) {
        if (vert != VK_NULL_HANDLE) vkDestroyShaderModule(device_, vert, nullptr);
        if (frag != VK_NULL_HANDLE) vkDestroyShaderModule(device_, frag, nullptr);
        error = "hud shader module failed"; return false;
    }

    VkPipelineShaderStageCreateInfo stages[2]{};
    stages[0].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    stages[0].stage = VK_SHADER_STAGE_VERTEX_BIT;
    stages[0].module = vert;
    stages[0].pName = "main";
    stages[1].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    stages[1].stage = VK_SHADER_STAGE_FRAGMENT_BIT;
    stages[1].module = frag;
    stages[1].pName = "main";

    VkPipelineVertexInputStateCreateInfo visci{VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo iasci{VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO};
    iasci.topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    VkPipelineViewportStateCreateInfo vsci{VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO};
    vsci.viewportCount = 1;
    vsci.scissorCount = 1;
    VkPipelineRasterizationStateCreateInfo rsci{VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO};
    rsci.polygonMode = VK_POLYGON_MODE_FILL;
    rsci.cullMode = VK_CULL_MODE_NONE;
    rsci.lineWidth = 1.0f;
    VkPipelineMultisampleStateCreateInfo msci{VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO};
    msci.rasterizationSamples = VK_SAMPLE_COUNT_1_BIT;
    VkPipelineColorBlendAttachmentState blend{};
    // Preserve destination alpha on both Layer 0 and Layer 1 (focus_hud_pipeline_) so
    // transparent HUD pixels never punch a hole through Layer 1 into Layer 0's scissored interior.
    blend.colorWriteMask = VK_COLOR_COMPONENT_R_BIT |
                           VK_COLOR_COMPONENT_G_BIT |
                           VK_COLOR_COMPONENT_B_BIT;
    blend.blendEnable = VK_TRUE;
    blend.srcColorBlendFactor = VK_BLEND_FACTOR_SRC_ALPHA;
    blend.dstColorBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
    blend.colorBlendOp = VK_BLEND_OP_ADD;
    blend.srcAlphaBlendFactor = VK_BLEND_FACTOR_ZERO;
    blend.dstAlphaBlendFactor = VK_BLEND_FACTOR_ONE;
    blend.alphaBlendOp = VK_BLEND_OP_ADD;
    VkPipelineColorBlendStateCreateInfo cbci{VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO};
    cbci.attachmentCount = 1;
    cbci.pAttachments = &blend;
    const VkDynamicState dyn[] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR};
    VkPipelineDynamicStateCreateInfo dsci{VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO};
    dsci.dynamicStateCount = 2;
    dsci.pDynamicStates = dyn;

    VkGraphicsPipelineCreateInfo gpci{VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO};
    gpci.stageCount = 2;
    gpci.pStages = stages;
    gpci.pVertexInputState = &visci;
    gpci.pInputAssemblyState = &iasci;
    gpci.pViewportState = &vsci;
    gpci.pRasterizationState = &rsci;
    gpci.pMultisampleState = &msci;
    gpci.pColorBlendState = &cbci;
    gpci.pDynamicState = &dsci;
    gpci.layout = hud_pipeline_layout_;
    gpci.renderPass = render_pass_;
    const VkResult pr = vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &hud_pipeline_);
    if (pr == VK_SUCCESS && focus_render_pass_ != VK_NULL_HANDLE) {
        gpci.renderPass = focus_render_pass_;
        if (vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &focus_hud_pipeline_) != VK_SUCCESS) {
            focus_hud_pipeline_ = VK_NULL_HANDLE;
        }
    }
    if (pr == VK_SUCCESS && hud_quad_render_pass_ != VK_NULL_HANDLE) {
        // Direct RGBA overwrite onto cleared transparent Layer-2 quad swapchain.
        VkPipelineColorBlendAttachmentState quad_blend{};
        quad_blend.colorWriteMask = VK_COLOR_COMPONENT_R_BIT | VK_COLOR_COMPONENT_G_BIT |
                                    VK_COLOR_COMPONENT_B_BIT | VK_COLOR_COMPONENT_A_BIT;
        quad_blend.blendEnable = VK_FALSE;
        VkPipelineColorBlendStateCreateInfo quad_cbci{VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO};
        quad_cbci.attachmentCount = 1;
        quad_cbci.pAttachments = &quad_blend;
        gpci.pColorBlendState = &quad_cbci;
        gpci.renderPass = hud_quad_render_pass_;
        if (vkCreateGraphicsPipelines(device_, pipeline_cache_, 1, &gpci, nullptr, &hud_quad_pipeline_) != VK_SUCCESS) {
            hud_quad_pipeline_ = VK_NULL_HANDLE;
        }
    }
    vkDestroyShaderModule(device_, vert, nullptr);
    vkDestroyShaderModule(device_, frag, nullptr);
    if (pr != VK_SUCCESS) { error = "hud pipeline create failed"; return false; }

    UpdateHudText("PYROLINKVR HUD");
    return true;
}

void Presenter::UpdateHudText(const char* text) {
    if (!hud_staging_mapped_ || !text) return;
    WaitForHudStagingIdle();
    auto* px = static_cast<uint32_t*>(hud_staging_mapped_);
    // ABGR (0xAABBGGRR): deep cyber navy card + glowing cyan ink
    const uint32_t bg = 0xE6140C07;
    const uint32_t border = 0xFFFFE500;
    const uint32_t fg = 0xFFFAF6F0;
    for (uint32_t i = 0; i < kHudWidth * kHudHeight; i++) px[i] = bg;
    for (uint32_t x = 0; x < kHudWidth; x++) {
        px[x] = border;
        px[(kHudHeight - 1) * kHudWidth + x] = border;
    }

    uint32_t x = 18, y = 18;
    const uint32_t scale = 2;
    const uint32_t adv = 5 * scale + 1;
    for (const char* p = text; *p; p++) {
        if (*p == '\n') { x = 18; y += 9 * scale; continue; }
        if (x + 5 * scale > kHudWidth) continue;
        if (y + 7 * scale > kHudHeight) break;
        uint8_t cols[5]{};
        GetGlyph5x7(*p, cols);
        for (uint32_t c = 0; c < 5; c++) {
            for (uint32_t r = 0; r < 7; r++) {
                if ((cols[c] & (1u << r)) == 0) continue;
                for (uint32_t sy = 0; sy < scale; sy++) {
                    for (uint32_t sx = 0; sx < scale; sx++) {
                        px[(y + r * scale + sy) * kHudWidth + (x + c * scale + sx)] = fg;
                    }
                }
            }
        }
        x += adv;
    }
    hud_upload_pending_ = true;
}

void Presenter::UpdateHudWarningBanner(const char* text) {
    if (!hud_staging_mapped_ || !text) return;
    WaitForHudStagingIdle();
    auto* px = static_cast<uint32_t*>(hud_staging_mapped_);
    // Transparent canvas everywhere except the compact top amber toast card so we never
    // obscure the user's VR view during the 10-second non-blocking version mismatch notice.
    std::memset(px, 0, size_t(kHudWidth) * kHudHeight * sizeof(uint32_t));

    // ABGR (0xAABBGGRR): dark amber card (#2A1B05) + amber border (#F59E0B) + warm ink (#FDE68A)
    constexpr uint32_t kBannerBg     = 0xEB051B2A;
    constexpr uint32_t kBannerBorder = 0xFF0B9EF5;
    constexpr uint32_t kAmberTitle   = 0xFF24BFFB; // #FBBF24
    constexpr uint32_t kAmberText    = 0xFF8AE6FD; // #FDE68A

    constexpr uint32_t kBx = 12;
    constexpr uint32_t kBy = 12;
    constexpr uint32_t kBw = kHudWidth - 24;
    constexpr uint32_t kBh = 112;

    for (uint32_t y = kBy; y < kBy + kBh && y < kHudHeight; ++y) {
        for (uint32_t x = kBx; x < kBx + kBw && x < kHudWidth; ++x) {
            const bool on_border = (x < kBx + 2 || x >= kBx + kBw - 2 ||
                                    y < kBy + 2 || y >= kBy + kBh - 2);
            px[y * kHudWidth + x] = on_border ? kBannerBorder : kBannerBg;
        }
    }

    auto draw_str = [&](uint32_t sx, uint32_t sy, const char* s, uint32_t col, uint32_t scale) {
        const uint32_t adv = 5 * scale + scale;
        uint32_t cx = sx;
        for (const char* p = s; *p; ++p) {
            if (cx + 5 * scale > kBx + kBw - 14) break;
            if (sy + 7 * scale > kBy + kBh - 8) break;
            uint8_t cols[5]{};
            GetGlyph5x7(*p, cols);
            for (uint32_t c = 0; c < 5; ++c) {
                for (uint32_t r = 0; r < 7; ++r) {
                    if ((cols[c] & (1u << r)) == 0) continue;
                    for (uint32_t dy = 0; dy < scale; ++dy) {
                        for (uint32_t dx = 0; dx < scale; ++dx) {
                            px[(sy + r * scale + dy) * kHudWidth + (cx + c * scale + dx)] = col;
                        }
                    }
                }
            }
            cx += adv;
        }
    };

    draw_str(kBx + 18, kBy + 16, "! VERSION MISMATCH", kAmberTitle, 2);

    // Split across up to 2 lines at " - " if present so the full message fits comfortably.
    const char* sep = std::strstr(text, " - ");
    if (sep && sep != text) {
        char line1[160]{};
        const size_t n1 = std::min<size_t>(sizeof(line1) - 1, static_cast<size_t>(sep - text));
        std::memcpy(line1, text, n1);
        line1[n1] = '\0';
        draw_str(kBx + 18, kBy + 48, line1, kAmberText, 2);
        draw_str(kBx + 18, kBy + 76, sep + 3, kAmberText, 2);
    } else {
        draw_str(kBx + 18, kBy + 52, text, kAmberText, 2);
    }
    hud_upload_pending_ = true;
}

void Presenter::UpdateHud(const HudStats& s) {
    if (!hud_staging_mapped_) return;

    // Always append latest latency sample into the 60-sample zero-alloc sparkline ring
    // before throttling redraws so transient spikes are never missed.
    const float lat_sample = static_cast<float>(std::clamp(s.latency_ms, 0.0, 200.0));
    hud_sparkline_[hud_sparkline_head_] = lat_sample;
    hud_sparkline_head_ = (hud_sparkline_head_ + 1) % kHudSparklineSamples;
    if (hud_sparkline_count_ < kHudSparklineSamples) {
        ++hud_sparkline_count_;
    }

    // Throttle bitmap rasterization & Vulkan upload to 10 Hz (100 ms) so the HUD has
    // negligible CPU/GPU overhead while profiling.
    constexpr double kHudRedrawIntervalMs = 100.0;
    const double now_ms = SteadyNowMs();
    if (last_hud_upload_ms_ > 0.0 && (now_ms - last_hud_upload_ms_) < kHudRedrawIntervalMs) {
        return;
    }
    last_hud_upload_ms_ = now_ms;

    WaitForHudStagingIdle();
    auto* px = static_cast<uint32_t*>(hud_staging_mapped_);

    // ABGR (0xAABBGGRR) matching VK_FORMAT_R8G8B8A8_UNORM on little-endian ARM64/x86_64.
    // Official PyrolinkVR palette tokens (matching App.axaml, MainWindow.axaml, VrLobbyUi.kt).
    constexpr uint32_t kOuterBgTop    = 0xDC190D07; // #070D19 @ 86% alpha
    constexpr uint32_t kOuterBgBot    = 0xE2110805; // #050811 @ 89% alpha
    constexpr uint32_t kHeaderBg      = 0xE82E1A0D; // #0D1A2E @ 91% alpha
    constexpr uint32_t kCardBg        = 0xE229170D; // #0D1729 @ 89% alpha
    constexpr uint32_t kInsetBg       = 0xEC221308; // #081322 @ 93% alpha
    constexpr uint32_t kCyanBright    = 0xFFFFE500; // #00E5FF
    constexpr uint32_t kCyanText      = 0xFFEED322; // #22D3EE
    constexpr uint32_t kCyanBorderDim = 0xFF90740E; // #0E7490
    constexpr uint32_t kMagentaAccent = 0xFFEF46D9; // #D946EF
    constexpr uint32_t kMagentaText   = 0xFFF979E8; // #E879F9
    constexpr uint32_t kPurpleBorder  = 0xFFA8216B; // #6B21A8
    constexpr uint32_t kMagChipBg     = 0xFF42163A;
    constexpr uint32_t kCyanChipBg    = 0xFF3E2A0B;
    constexpr uint32_t kOffChipBg     = 0xFF20140A;
    constexpr uint32_t kTextPrimary   = 0xFFFAF6F0; // #F0F6FA
    constexpr uint32_t kTextMuted     = 0xFFC0A27E; // #7EA2C0
    constexpr uint32_t kGood          = 0xFF9EE62E; // #2EE69E
    constexpr uint32_t kAmberWarn     = 0xFF24BFFB; // #FBBF24
    constexpr uint32_t kRoseAlert     = 0xFF5E3FF4; // #F43F5E
    constexpr uint32_t kOffSeg        = 0xFF342214;
    constexpr uint32_t kDropShadow    = 0xD00D0602; // #02060D @ 82% alpha

    const int W = (int)kHudWidth;
    const int H = (int)kHudHeight;
    std::memset(px, 0, size_t(W) * size_t(H) * sizeof(uint32_t));

    auto fill_rect = [&](int x, int y, int w, int h, uint32_t col) {
        const int x0 = std::max(0, x);
        const int y0 = std::max(0, y);
        const int x1 = std::min(W, x + w);
        const int y1 = std::min(H, y + h);
        for (int yy = y0; yy < y1; yy++) {
            uint32_t* row = px + (uint32_t)yy * kHudWidth + (uint32_t)x0;
            for (int xx = x0; xx < x1; xx++) {
                *row++ = col;
            }
        }
    };

    auto draw_outline_rect = [&](int x, int y, int w, int h, uint32_t col) {
        fill_rect(x, y, w, 1, col);
        fill_rect(x, y + h - 1, w, 1, col);
        fill_rect(x, y, 1, h, col);
        fill_rect(x + w - 1, y, 1, h, col);
    };

    // Chamfered cyberpunk panel (cut on top-left and bottom-right corners) with optional vertical gradient.
    auto draw_chamfer_panel = [&](int x0, int y0, int pw, int ph, int cut,
                                  uint32_t fill_top, uint32_t fill_bot,
                                  uint32_t border, int border_px) {
        const int x1 = x0 + pw - 1;
        const int y1 = y0 + ph - 1;
        for (int y = y0; y <= y1; y++) {
            if (y < 0 || y >= H) continue;
            const int dy_top = y - y0;
            const int dy_bot = y1 - y;
            const int left_cut  = (dy_top < cut) ? (cut - dy_top) : 0;
            const int right_cut = (dy_bot < cut) ? (cut - dy_bot) : 0;
            const int rx0 = std::max(0, x0 + left_cut);
            const int rx1 = std::min(W - 1, x1 - right_cut);
            const uint32_t fill_row = (dy_top * 2 < ph) ? fill_top : fill_bot;
            for (int x = rx0; x <= rx1; x++) {
                const bool is_edge =
                    (dy_top < border_px) || (dy_bot < border_px) ||
                    (x - (x0 + left_cut) < border_px) || ((x1 - right_cut) - x < border_px);
                px[(uint32_t)y * kHudWidth + (uint32_t)x] = is_edge ? border : fill_row;
            }
        }
    };

    auto draw_text_raw = [&](int x, int y, const char* text, uint32_t col, int scale) {
        if (!text) return;
        const int adv = 5 * scale + 1;
        for (const char* p = text; *p; p++) {
            if (x + 5 * scale > W) break;
            uint8_t cols[5]{};
            GetGlyph5x7(*p, cols);
            for (int c = 0; c < 5; c++) {
                for (int r = 0; r < 7; r++) {
                    if ((cols[c] & (1u << r)) == 0) continue;
                    fill_rect(x + c * scale, y + r * scale, scale, scale, col);
                }
            }
            x += adv;
        }
    };

    // High-contrast shadowed typography for crisp VR legibility over bright or dark scenes.
    auto draw_text_scaled = [&](int x, int y, const char* text, uint32_t col, int scale) {
        if (!text) return;
        if (scale >= 2) {
            draw_text_raw(x + 1, y + 1, text, kDropShadow, scale);
        }
        draw_text_raw(x, y, text, col, scale);
    };

    auto draw_right = [&](int right_x, int y, const char* text, uint32_t col, int scale = 2) {
        if (!text) return;
        const int adv = 5 * scale + 1;
        const int len = (int)std::strlen(text);
        const int tw = len > 0 ? (len * adv - 1) : 0;
        draw_text_scaled(right_x - tw, y, text, col, scale);
    };

    auto pick_ms_color = [&](double v, double warn_ms, double bad_ms) -> uint32_t {
        if (v > bad_ms) return kRoseAlert;
        if (v > warn_ms) return kAmberWarn;
        return kGood;
    };

    // Unified latency thresholds shared by the LATENCY card and the sparkline chart.
    constexpr float kLatencyWarnMs  = 40.0f;
    constexpr float kLatencyAlertMs = 55.0f;
    auto latency_color = [&](float ms) -> uint32_t {
        if (ms > kLatencyAlertMs) return kRoseAlert;
        if (ms > kLatencyWarnMs)  return kAmberWarn;
        return kCyanText;
    };

    auto draw_chip = [&](int x, int y, int w, int h, const char* label, bool on, uint32_t active_col) {
        uint32_t bg = kOffChipBg;
        if (on) bg = (active_col == kMagentaAccent) ? kMagChipBg : kCyanChipBg;
        fill_rect(x, y, w, h, bg);
        draw_outline_rect(x, y, w, h, on ? active_col : kCyanBorderDim);
        const int len = (int)std::strlen(label);
        const int tw = len * 6 - 1;
        draw_text_raw(x + (w - tw) / 2, y + (h - 7) / 2, label, on ? active_col : kTextMuted, 1);
    };

    // 1. Outer chamfered cyberpunk frame (760x312 inset by 4 px) + signature magenta corner bars
    draw_chamfer_panel(4, 4, W - 8, H - 8, 16, kOuterBgTop, kOuterBgBot, kCyanBright, 2);
    fill_rect(24, 4, 72, 3, kMagentaAccent);
    fill_rect(W - 96, H - 7, 72, 3, kMagentaAccent);

    // 2. Header strip (y = 14..52)
    draw_chamfer_panel(16, 14, W - 32, 38, 8, kHeaderBg, kHeaderBg, kCyanBorderDim, 1);
    draw_text_scaled(28, 25, "PYROLINKVR // HUD", kCyanText, 2);
    draw_chip(222, 24, 40, 18, "LIVE", true, kMagentaAccent);

    char wifi_hdr[48];
    if (s.transport_mode == 1) {
        snprintf(wifi_hdr, sizeof(wifi_hdr), "LINK: USB");
    } else if (s.transport_mode == 2) {
        snprintf(wifi_hdr, sizeof(wifi_hdr), "LINK: ETH");
    } else {
        const char* band_str = "Wi-Fi";
        if (s.wifi_freq_mhz >= 5925) band_str = "6G";
        else if (s.wifi_freq_mhz >= 4900) band_str = "5G";
        else if (s.wifi_freq_mhz >= 2400) band_str = "2.4G";
        const bool rssi_ok = (s.wifi_rssi_dbm != -127 && s.wifi_rssi_dbm >= -120 && s.wifi_rssi_dbm <= 0);
        if (s.wifi_link_mbps > 0 && rssi_ok) {
            snprintf(wifi_hdr, sizeof(wifi_hdr), "%s %ddBm %dM", band_str, s.wifi_rssi_dbm, s.wifi_link_mbps);
        } else if (s.wifi_link_mbps > 0) {
            snprintf(wifi_hdr, sizeof(wifi_hdr), "%s %d Mbps", band_str, s.wifi_link_mbps);
        } else if (rssi_ok) {
            snprintf(wifi_hdr, sizeof(wifi_hdr), "%s %ddBm", band_str, s.wifi_rssi_dbm);
        } else {
            snprintf(wifi_hdr, sizeof(wifi_hdr), "%s --", band_str);
        }
    }
    draw_text_scaled(276, 26, wifi_hdr, kTextPrimary, 2);

    draw_chip(560, 24, 38, 18, "FS",  s.foveated_streaming, kCyanText);
    draw_chip(603, 24, 44, 18, "EYE", s.eye_tracking, kGood);
    draw_chip(652, 24, 42, 18, "444", s.chroma_444, kMagentaAccent);
    draw_chip(699, 24, 42, 18, "ABR", s.has_pc_stats && s.motion_abr, kCyanText);

    char val[64];
    char sub[64];

    // 3. Primary Metrics Row: 4 chamfered mini-cards (y = 62..162, h = 100, w = 175, gap = 12)
    const int tgt_fps = s.target_fps > 0 ? s.target_fps : 90;
    const double target_hz = double(tgt_fps);
    const double fps_val = s.present_fps > 0.0 ? s.present_fps : s.stream_fps;
    const uint32_t fps_col =
        (fps_val < target_hz * 0.85) ? kRoseAlert :
        (fps_val < target_hz * 0.96) ? kAmberWarn :
                                       kCyanText;

    // Card 1: FRAME RATE (x = 16, w = 175, cyan border)
    draw_chamfer_panel(16, 62, 175, 100, 10, kCardBg, kCardBg, kCyanBorderDim, 2);
    draw_text_raw(28, 74, "FRAME RATE", kTextMuted, 1);
    snprintf(val, sizeof(val), "%5.1f FPS", fps_val);
    draw_text_scaled(28, 96, val, fps_col, 3);
    snprintf(sub, sizeof(sub), "TGT %3dHz  REP %2.0f%%", tgt_fps, s.repeat_percent);
    draw_text_raw(28, 142, sub, s.repeat_percent > 5.0 ? kAmberWarn : kTextMuted, 1);

    // Card 2: BITRATE (x = 203, w = 175, purple border)
    draw_chamfer_panel(203, 62, 175, 100, 10, kCardBg, kCardBg, kPurpleBorder, 2);
    draw_text_raw(215, 74, "BITRATE", kTextMuted, 1);
    if (s.has_pc_stats && s.bitrate_mbps > 0.0) snprintf(val, sizeof(val), "%4.0f Mbps", s.bitrate_mbps);
    else snprintf(val, sizeof(val), "  -- Mbps");
    draw_text_scaled(215, 96, val, kMagentaText, 3);
    if (s.has_pc_stats && s.motion_abr) {
        snprintf(sub, sizeof(sub), "M-ABR %3d%%  %s", s.motion_pct, s.chroma_444 ? "4:4:4" : "4:2:0");
    } else {
        snprintf(sub, sizeof(sub), "M-ABR OFF   %s", s.chroma_444 ? "4:4:4" : "4:2:0");
    }
    draw_text_raw(215, 142, sub, kTextMuted, 1);

    // Card 3: LATENCY (x = 390, w = 175, cyan border)
    draw_chamfer_panel(390, 62, 175, 100, 10, kCardBg, kCardBg, kCyanBorderDim, 2);
    draw_text_raw(402, 74, "LATENCY", kTextMuted, 1);
    const uint32_t lat_col = (s.latency_ms > 0.0) ? latency_color(static_cast<float>(s.latency_ms)) : kTextPrimary;
    if (s.latency_ms > 0.0) snprintf(val, sizeof(val), "%5.1f ms", s.latency_ms);
    else snprintf(val, sizeof(val), "   -- ms");
    draw_text_scaled(402, 96, val, lat_col, 3);
    snprintf(sub, sizeof(sub), "E%4.1f N%4.1f D%4.1f", s.encoding_ms, s.networking_ms, s.decoding_ms);
    draw_text_raw(402, 142, sub, kTextMuted, 1);

    // Card 4: QUALITY (x = 577, w = 175, severity-tinted border matching Streamer UI)
    const bool has_focus_db = s.has_pc_stats && s.focus_psnr_db > 0.0;
    const bool has_periph_db = s.has_pc_stats && s.periph_psnr_db > 0.0;
    int qual_sev = -1;
    uint32_t focus_db_col = kTextMuted;
    if (has_focus_db) {
        if (s.focus_psnr_db < 42.0)      { focus_db_col = kRoseAlert; qual_sev = std::max(qual_sev, 3); }
        else if (s.focus_psnr_db < 47.0) { focus_db_col = kAmberWarn; qual_sev = std::max(qual_sev, 2); }
        else if (s.focus_psnr_db >= 52.0){ focus_db_col = kGood;      qual_sev = std::max(qual_sev, 0); }
        else                             { focus_db_col = kCyanText;  qual_sev = std::max(qual_sev, 1); }
    }
    uint32_t periph_db_col = kTextMuted;
    if (has_periph_db) {
        if (s.periph_psnr_db < 36.0)      { periph_db_col = kRoseAlert; qual_sev = std::max(qual_sev, 3); }
        else if (s.periph_psnr_db < 40.0) { periph_db_col = kAmberWarn; qual_sev = std::max(qual_sev, 2); }
        else if (s.periph_psnr_db >= 44.0){ periph_db_col = kGood;      qual_sev = std::max(qual_sev, 0); }
        else                              { periph_db_col = kCyanText;  qual_sev = std::max(qual_sev, 1); }
    }
    const uint32_t qual_border = (qual_sev == 3) ? kRoseAlert
        : (qual_sev == 2) ? kAmberWarn
        : (qual_sev == 0) ? kGood
        : kCyanBorderDim;
    draw_chamfer_panel(577, 62, 175, 100, 10, kCardBg, kCardBg, qual_border, 2);
    draw_text_raw(589, 74, "QUALITY", kTextMuted, 1);
    if (has_focus_db) snprintf(val, sizeof(val), "F %4.1f dB", s.focus_psnr_db);
    else snprintf(val, sizeof(val), "F   -- dB");
    draw_text_scaled(589, 92, val, focus_db_col, 2);
    if (has_periph_db) snprintf(val, sizeof(val), "P %4.1f dB", s.periph_psnr_db);
    else snprintf(val, sizeof(val), "P   -- dB");
    draw_text_scaled(589, 116, val, periph_db_col, 2);
    draw_text_raw(589, 142, "FOCUS / PERIPH PSNR", kTextMuted, 1);

    // 4. Bottom Row (y = 174..304, h = 130): Left Breakdown Card + Right 60-Sample Sparkline
    draw_chamfer_panel(16, 174, 360, 130, 10, kCardBg, kCardBg, kPurpleBorder, 2);
    draw_text_raw(30, 183, "PIPELINE BREAKDOWN", kCyanText, 1);

    auto draw_mini_stage = [&](int row_y, const char* name, double ms, bool valid,
                               double max_ms, double warn_ms, double bad_ms, uint32_t bar_col) {
        draw_text_raw(30, row_y + 1, name, kTextMuted, 1);
        const int bx = 76;
        const int bw = 200;
        fill_rect(bx, row_y, bw, 8, kOffSeg);
        if (valid && ms > 0.0) {
            const int fill_w = std::clamp((int)std::lround(ms / max_ms * bw), 2, bw);
            const uint32_t sc = (ms > bad_ms) ? kRoseAlert : ((ms > warn_ms) ? kAmberWarn : bar_col);
            fill_rect(bx, row_y, fill_w, 8, sc);
        }
        if (valid) snprintf(val, sizeof(val), "%5.1fms", ms);
        else snprintf(val, sizeof(val), "     --");
        draw_right(362, row_y + 1, val, valid ? pick_ms_color(ms, warn_ms, bad_ms) : kTextMuted, 1);
    };

    const double frame_period_ms = (target_hz > 0.0) ? (1000.0 / target_hz) : 11.11;
    const double stages_sum_ms = s.game_ms + s.encoding_ms + s.networking_ms + s.decoding_ms;
    const double wait_ms = std::max(0.0, s.latency_ms - stages_sum_ms);
    const bool wait_valid = s.latency_ms > 0.0 && s.has_pc_stats;

    draw_mini_stage(195, "GAME", s.game_ms,       s.has_pc_stats,        16.0, 8.0, 14.0, kGood);
    draw_mini_stage(209, "ENC",  s.encoding_ms,   s.has_pc_stats,        12.0, 6.0, 11.0, kCyanText);
    draw_mini_stage(223, "NET",  s.networking_ms, s.networking_ms > 0.0, 12.0, 5.0, 10.0, kMagentaAccent);
    draw_mini_stage(237, "DEC",  s.decoding_ms,   true,                  10.0, 5.0,  9.0, kCyanText);
    draw_mini_stage(251, "WAIT", wait_ms,         wait_valid,
                    std::max(16.0, frame_period_ms * 2.0),
                    frame_period_ms * 1.5, frame_period_ms * 2.2, kTextMuted);

    // Motion Reprojection & Drops summary line
    const char* reproj_str = "OFF";
    uint32_t reproj_col = kTextMuted;
    if (!s.has_pc_stats && !s.reproj_active) {
        reproj_str = "--";
    } else if (s.reproj_mode == 2) {
        reproj_str = "ON";
        reproj_col = kMagentaText;
    } else if (s.reproj_mode == 1) {
        reproj_str = s.reproj_active ? "AUTO:ON" : "AUTO:OFF";
        reproj_col = s.reproj_active ? kAmberWarn : kCyanText;
    } else if (s.reproj_active) {
        reproj_str = "ON";
        reproj_col = kMagentaText;
    }
    snprintf(val, sizeof(val), "MOTION REPROJ: %s", reproj_str);
    draw_text_raw(30, 270, val, reproj_col, 1);
    snprintf(val, sizeof(val), "DROPS: %llu", (unsigned long long)s.frames_dropped);
    draw_right(362, 270, val, s.frames_dropped > 0 ? kRoseAlert : kGood, 1);

    // GPU & Version footer
    const char* gpu_short = s.gpu_name;
    if (std::strncmp(gpu_short, "NVIDIA GeForce ", 15) == 0) gpu_short += 15;
    else if (std::strncmp(gpu_short, "NVIDIA ", 7) == 0) gpu_short += 7;
    else if (std::strncmp(gpu_short, "AMD Radeon ", 11) == 0) gpu_short += 11;
    char footer[64];
    if (gpu_short[0] != '\0') snprintf(footer, sizeof(footer), "%.20s  |  %s", gpu_short, s.version);
    else snprintf(footer, sizeof(footer), "PyrolinkVR %s", s.version);
    draw_text_raw(30, 286, footer, kTextMuted, 1);

    // Right 60-sample Latency Sparkline (x = 390, y = 174, w = 362, h = 130)
    constexpr int kSx = 390;
    constexpr int kSy = 174;
    constexpr int kSw = 362;
    constexpr int kSh = 130;
    draw_chamfer_panel(kSx, kSy, kSw, kSh, 10, kInsetBg, kInsetBg, kCyanBorderDim, 2);
    draw_text_raw(kSx + 14, kSy + 11, "LATENCY HISTORY", kCyanText, 1);

    // Compute P95 / MAX over active ring and auto-scale Y-axis ceiling (min 40 ms, rounded to 10 ms).
    float sample_max = 0.0f;
    float sorted[kHudSparklineSamples];
    size_t sample_count = 0;
    if (hud_sparkline_count_ > 0) {
        const size_t start_idx = (hud_sparkline_head_ + kHudSparklineSamples - hud_sparkline_count_) % kHudSparklineSamples;
        for (size_t i = 0; i < hud_sparkline_count_; ++i) {
            const float v = hud_sparkline_[(start_idx + i) % kHudSparklineSamples];
            if (v > 0.0f) {
                sorted[sample_count++] = v;
                if (v > sample_max) sample_max = v;
            }
        }
    }
    float sample_p95 = 0.0f;
    if (sample_count > 0) {
        std::sort(sorted, sorted + sample_count);
        const size_t idx = std::min(sample_count - 1, static_cast<size_t>(sample_count * 0.95f));
        sample_p95 = sorted[idx];
    }

    const float target_ceil = std::max(40.0f, std::ceil(sample_max / 10.0f) * 10.0f);
    if (target_ceil > hud_sparkline_ceil_ms_) {
        hud_sparkline_ceil_ms_ = target_ceil; // Snap up immediately so spikes never clip
    } else {
        hud_sparkline_ceil_ms_ += (target_ceil - hud_sparkline_ceil_ms_) * 0.08f;
    }
    const float chart_max_ms = std::max(40.0f, hud_sparkline_ceil_ms_);

    snprintf(val, sizeof(val), "P95 %4.1f  MAX %4.1f", sample_p95, sample_max);
    draw_right(kSx + kSw - 14, kSy + 11, val, kTextMuted, 1);

    const int gx = kSx + 12;
    const int gy = kSy + 26;
    const int gw = kSw - 52; // Leave room on right edge for Y-axis ceiling/floor labels
    const int gh = kSh - 38;

    // Right-edge Y-axis ceiling and floor labels
    snprintf(val, sizeof(val), "%3.0fms", chart_max_ms);
    draw_right(kSx + kSw - 10, gy, val, kTextMuted, 1);
    draw_right(kSx + kSw - 10, gy + gh - 7, "0ms", kTextMuted, 1);

    if (hud_sparkline_count_ > 0) {
        const int bar_step = std::max(2, gw / (int)kHudSparklineSamples);
        const int bar_w = std::max(1, bar_step - 1);
        const size_t start_idx = (hud_sparkline_head_ + kHudSparklineSamples - hud_sparkline_count_) % kHudSparklineSamples;
        for (size_t i = 0; i < hud_sparkline_count_; ++i) {
            const float sample = hud_sparkline_[(start_idx + i) % kHudSparklineSamples];
            const float norm = std::clamp(sample / chart_max_ms, 0.0f, 1.0f);
            const int bar_h = std::max(2, static_cast<int>(norm * gh));
            const int bx = gx + static_cast<int>(i) * bar_step;
            const int by = gy + gh - bar_h;
            fill_rect(bx, by, bar_w, bar_h, latency_color(sample));
        }
    }

    if (s.warning_banner[0] != '\0') {
        // Compact amber warning strip along the bottom edge of the full telemetry HUD.
        constexpr int kWy = int(kHudHeight) - 34;
        fill_rect(12, kWy, int(kHudWidth) - 24, 24, 0xEB051B2A);
        draw_outline_rect(12, kWy, int(kHudWidth) - 24, 24, 0xFF0B9EF5);
        draw_text_raw(22, kWy + 8, s.warning_banner, 0xFF8AE6FD, 1);
    }

    hud_upload_pending_ = true;
}

void Presenter::RecordHudUpload(VkCommandBuffer cmd) {
    if (!hud_visible_.load(std::memory_order_relaxed) || !hud_upload_pending_ || hud_image_ == VK_NULL_HANDLE) return;
    hud_upload_pending_ = false;
    hud_image_inited_ = true;
    hud_quad_dirty_ = true;
    hud_upload_slot_ = current_;
    VkImageMemoryBarrier to_dst{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
    to_dst.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    to_dst.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    to_dst.srcAccessMask = 0;
    to_dst.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    to_dst.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    to_dst.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    to_dst.image = hud_image_;
    to_dst.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                         0, 0, nullptr, 0, nullptr, 1, &to_dst);

    VkBufferImageCopy region{};
    region.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
    region.imageExtent = {kHudWidth, kHudHeight, 1};
    vkCmdCopyBufferToImage(cmd, hud_staging_, hud_image_, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);

    VkImageMemoryBarrier to_read{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
    to_read.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    to_read.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    to_read.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    to_read.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
    to_read.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    to_read.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    to_read.image = hud_image_;
    to_read.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                         0, 0, nullptr, 0, nullptr, 1, &to_read);
}

    } // namespace pyrolinkvr
