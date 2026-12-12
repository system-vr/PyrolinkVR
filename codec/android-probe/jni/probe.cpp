// PyrolinkVR on-device probe, JNI side.
//
// Answers two questions that cannot be answered anywhere but the headset:
//
//   1. DECODE. How long does the Pyrowave decoder take on the Snapdragon? This is the only
//      measurement still missing from the design, and it decides whether the canvas and
//      transform choices hold. Everything else on the PC side is measured or built.
//
//   2. WIFI. What throughput, loss and jitter does the real Wi-Fi give? Wi-Fi is a stated
//      project priority, and the 500 Mbps wire target has so far only been checked against
//      a simulator.
//
// The app is deliberately a plain Android app with a text view: no OpenXR, no stereo, no
// presentation path. Those belong to the VR client, and mixing them in here would mean
// a failure could be in any of four layers instead of one.

#include <jni.h>
#include <android/log.h>

#include <vulkan/vulkan.h>

#include "pyrowave.h"

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>

#define LOG_TAG "PyrolinkProbe"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, LOG_TAG, __VA_ARGS__)

namespace {

using Clock = std::chrono::high_resolution_clock;

// Collected into a single string and pushed to the UI in one go: a per-log-line TextView
// update would be slower than the measurement on a device.
std::string g_log;

// Path of the Java-side probe.log. When set, emit() appends every line there as well, so
// evidence survives a hard native crash that never gets to return a string to Java. The
// file is opened in append mode per line and closed again: slower, but a crash mid-run
// cannot lose what was already emitted.
std::string g_log_path;

void log_file_append(const char *text)
{
    if (g_log_path.empty()) return;
    if (FILE *f = fopen(g_log_path.c_str(), "a"))
    {
        fputs(text, f);
        fputc('\n', f);
        fclose(f);
    }
}

void emit(const char *format, ...)
{
    char buffer[1024];
    va_list args;
    va_start(args, format);
    std::vsnprintf(buffer, sizeof(buffer), format, args);
    va_end(args);
    g_log += buffer;
    g_log += '\n';
    log_file_append(buffer);
    LOGI("%s", buffer);
}

double ms_since(Clock::time_point start)
{
    return std::chrono::duration<double, std::milli>(Clock::now() - start).count();
}

double percentile(std::vector<double> values, double p)
{
    if (values.empty()) return 0.0;
    std::sort(values.begin(), values.end());
    auto index = (size_t)std::min<double>((double)values.size() - 1, values.size() * p);
    return values[index];
}

// ---- Vulkan plumbing ------------------------------------------------------------
// The codec does not manage image layouts: its header states "Pyrowave will not perform any
// image layout transitions on its own in the GPU buffer paths", so decode targets must be
// in GENERAL before the call. It also refuses multisampled targets.

VkInstance g_instance = VK_NULL_HANDLE;
VkPhysicalDevice g_physical = VK_NULL_HANDLE;
VkDevice g_device = VK_NULL_HANDLE;
VkQueue g_queue = VK_NULL_HANDLE;
VkCommandPool g_pool = VK_NULL_HANDLE;

struct Image
{
    VkImage image = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    uint32_t width = 0, height = 0;
};

uint32_t find_memory_type(uint32_t type_bits, VkMemoryPropertyFlags required)
{
    VkPhysicalDeviceMemoryProperties props = {};
    vkGetPhysicalDeviceMemoryProperties(g_physical, &props);
    for (uint32_t i = 0; i < props.memoryTypeCount; i++)
        if ((type_bits & (1u << i)) && (props.memoryTypes[i].propertyFlags & required) == required)
            return i;
    return UINT32_MAX;
}

Image create_image(uint32_t width, uint32_t height, VkFormat format, VkImageUsageFlags usage)
{
    Image result;
    result.width = width;
    result.height = height;

    VkImageCreateInfo info = { VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO };
    info.imageType = VK_IMAGE_TYPE_2D;
    info.format = format;
    info.extent = { width, height, 1 };
    info.mipLevels = 1;
    info.arrayLayers = 1;
    info.samples = VK_SAMPLE_COUNT_1_BIT;
    info.tiling = VK_IMAGE_TILING_OPTIMAL;
    info.usage = usage;
    info.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    info.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;

    if (vkCreateImage(g_device, &info, nullptr, &result.image) != VK_SUCCESS) return Image{};

    VkMemoryRequirements req = {};
    vkGetImageMemoryRequirements(g_device, result.image, &req);

    uint32_t index = find_memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    if (index == UINT32_MAX) return Image{};

    VkMemoryAllocateInfo alloc = { VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO };
    alloc.allocationSize = req.size;
    alloc.memoryTypeIndex = index;
    if (vkAllocateMemory(g_device, &alloc, nullptr, &result.memory) != VK_SUCCESS) return Image{};

    vkBindImageMemory(g_device, result.image, result.memory, 0);
    return result;
}

// The barrier is guarded so a validation layer would flag it, but it is also functionally
// required: the codec samples/writes without transitioning first.
void transition_to_general(VkImage image)
{
    VkCommandBufferAllocateInfo alloc = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO };
    alloc.commandPool = g_pool;
    alloc.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    alloc.commandBufferCount = 1;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    vkAllocateCommandBuffers(g_device, &alloc, &cmd);

    VkCommandBufferBeginInfo begin = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
    begin.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    vkBeginCommandBuffer(cmd, &begin);

    VkImageMemoryBarrier barrier = { VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER };
    barrier.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    barrier.newLayout = VK_IMAGE_LAYOUT_GENERAL;
    barrier.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    barrier.image = image;
    barrier.subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
    barrier.dstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT |
                            VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                         VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT |
                         VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT |
                         VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                         0, 0, nullptr, 0, nullptr, 1, &barrier);

    vkEndCommandBuffer(cmd);

    VkSubmitInfo submit = { VK_STRUCTURE_TYPE_SUBMIT_INFO };
    submit.commandBufferCount = 1;
    submit.pCommandBuffers = &cmd;
    vkQueueSubmit(g_queue, 1, &submit, VK_NULL_HANDLE);
    vkQueueWaitIdle(g_queue);
    vkFreeCommandBuffers(g_device, g_pool, 1, &cmd);
}

// Copies a single-plane image back to host memory. Used only by the band probe, so it is
// deliberately simple: one blocking submit, one map, no pooling.
bool read_image_to_host(VkImage image, uint32_t width, uint32_t height, uint8_t *out)
{
    const VkDeviceSize bytes = (VkDeviceSize)width * height;
    VkBuffer buffer = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    VkBufferCreateInfo bci = { VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO };
    bci.size = bytes;
    bci.usage = VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    if (vkCreateBuffer(g_device, &bci, nullptr, &buffer) != VK_SUCCESS) return false;

    VkMemoryRequirements req = {};
    vkGetBufferMemoryRequirements(g_device, buffer, &req);
    VkMemoryAllocateInfo alloc = { VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO };
    alloc.allocationSize = req.size;
    alloc.memoryTypeIndex = find_memory_type(req.memoryTypeBits,
        VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    if (alloc.memoryTypeIndex == UINT32_MAX ||
        vkAllocateMemory(g_device, &alloc, nullptr, &memory) != VK_SUCCESS ||
        vkBindBufferMemory(g_device, buffer, memory, 0) != VK_SUCCESS) {
        vkDestroyBuffer(g_device, buffer, nullptr);
        return false;
    }

    VkCommandBufferAllocateInfo cba = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO };
    cba.commandPool = g_pool;
    cba.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    cba.commandBufferCount = 1;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    vkAllocateCommandBuffers(g_device, &cba, &cmd);
    VkCommandBufferBeginInfo begin = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
    begin.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    vkBeginCommandBuffer(cmd, &begin);

    // GENERAL -> TRANSFER_SRC -> back: the codec leaves these planes in GENERAL and the probe
    // restores that, so a failed readback cannot leave the image somewhere the decoder's next
    // dispatch would not expect.
    VkImageMemoryBarrier to_src = { VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER };
    to_src.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
    to_src.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    to_src.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    to_src.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    to_src.image = image;
    to_src.subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
    to_src.srcAccessMask = VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
    to_src.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                         VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &to_src);

    VkBufferImageCopy copy = {};
    copy.imageSubresource = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1 };
    copy.imageExtent = { width, height, 1 };
    vkCmdCopyImageToBuffer(cmd, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, buffer, 1, &copy);

    VkImageMemoryBarrier back = to_src;
    back.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    back.newLayout = VK_IMAGE_LAYOUT_GENERAL;
    back.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    back.dstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT;
    vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
                         VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, 0, 0, nullptr, 0, nullptr, 1, &back);
    vkEndCommandBuffer(cmd);

    VkSubmitInfo submit = { VK_STRUCTURE_TYPE_SUBMIT_INFO };
    submit.commandBufferCount = 1;
    submit.pCommandBuffers = &cmd;
    bool ok = false;
    if (vkQueueSubmit(g_queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS &&
        vkQueueWaitIdle(g_queue) == VK_SUCCESS) {
        void *mapped = nullptr;
        if (vkMapMemory(g_device, memory, 0, bytes, 0, &mapped) == VK_SUCCESS) {
            std::memcpy(out, mapped, (size_t)bytes);
            vkUnmapMemory(g_device, memory);
            ok = true;
        }
    }
    vkFreeCommandBuffers(g_device, g_pool, 1, &cmd);
    vkDestroyBuffer(g_device, buffer, nullptr);
    vkFreeMemory(g_device, memory, nullptr);
    return ok;
}

struct Device
{
    pyrowave_device codec = nullptr;
    bool ok = false;
};

Device open_device()
{
    Device device;
    pyrowave_result result = pyrowave_create_device_by_compat2(
        0, 0, nullptr, nullptr, nullptr, VK_QUEUE_GLOBAL_PRIORITY_MEDIUM_KHR, &device.codec);

    if (result != PYROWAVE_SUCCESS)
    {
        emit("device: FAILED (%d)", (int)result);
        emit("  %s", result == PYROWAVE_ERROR_NO_VULKAN
            ? "no Vulkan device: the driver or loader did not expose one"
            : "the codec could not create a Vulkan context");
        return device;
    }

    pyrowave_device_get_vk_device_handles(device.codec, &g_instance, &g_physical, &g_device);
    if (g_device == VK_NULL_HANDLE) { emit("device: no VkDevice"); return device; }

    VkPhysicalDeviceProperties props = {};
    vkGetPhysicalDeviceProperties(g_physical, &props);
    emit("GPU: %s", props.deviceName);
    emit("  api %u.%u.%u, driver %u", VK_VERSION_MAJOR(props.apiVersion),
         VK_VERSION_MINOR(props.apiVersion), VK_VERSION_PATCH(props.apiVersion), props.driverVersion);

    uint32_t families = 0;
    vkGetPhysicalDeviceQueueFamilyProperties(g_physical, &families, nullptr);
    std::vector<VkQueueFamilyProperties> queue_families(families);
    vkGetPhysicalDeviceQueueFamilyProperties(g_physical, &families, queue_families.data());

    uint32_t family = UINT32_MAX;
    for (uint32_t i = 0; i < families; i++)
        if (queue_families[i].queueFlags & VK_QUEUE_COMPUTE_BIT) { family = i; break; }
    if (family == UINT32_MAX) { emit("device: no compute queue"); return device; }

    vkGetDeviceQueue(g_device, family, 0, &g_queue);

    VkCommandPoolCreateInfo pool = { VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO };
    pool.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
    pool.queueFamilyIndex = family;
    if (vkCreateCommandPool(g_device, &pool, nullptr, &g_pool) != VK_SUCCESS)
    { emit("device: command pool creation failed"); return device; }

    device.ok = true;
    return device;
}

// Noise rather than gradients: a wavelet codec's decode cost tracks how many coefficients
// are non-zero, so smooth content decodes faster and would flatter the result. This matches
// the encoder-side benches, where gradients measured ~25% faster than noise at 4K.
void fill_noise(std::vector<uint8_t> &buffer, uint32_t seed)
{
    uint32_t state = seed;
    for (auto &value : buffer)
    {
        state = state * 1664525u + 1013904223u;
        value = (uint8_t)(state >> 24);
    }
}

// skip: encode this many throwaway frames between the frames the decoder is given, which is
// what a client does when a newer frame supersedes a half-assembled one. The decoder's
// sequence counter is three bits (SequenceCountMask == 0x7) and it IGNORES a packet whose
// sequence differs from the last by more than mask/2 -- returning SUCCESS while discarding
// the frame, so decoded_blocks stays 0 and a complete frame reports "not ready".

int run_decode_probe(int width, int height, int frames, int mbps, int skip, int clear_first, int decode_mode)
{
    width &= ~1;
    height &= ~1;

    emit("=== decode on device ===");
    emit("canvas %dx%d NV12, %d frames, %d Mbps cap, skip %d, clear %d, mode %d",
         width, height, frames, mbps, skip, clear_first, decode_mode);

    Device device = open_device();
    if (!device.ok) return 3;

    const bool use_cdf53 = (decode_mode == 1 || decode_mode == 2);
    const pyrowave_wavelet wavelet = use_cdf53 ? PYROWAVE_WAVELET_CDF53 : PYROWAVE_WAVELET_CDF97;
    const bool fragment = use_cdf53 ? false : pyrowave_decoder_device_prefers_fragment_path(device.codec);
    emit("wavelet %s, fragment path: %s, wavelet profile mode: %d",
         use_cdf53 ? "cdf53" : "cdf97", fragment ? "yes" : "no", decode_mode == 1 ? 1 : 0);

    pyrowave_encoder_create_info enc_info = {};
    enc_info.device = device.codec;
    enc_info.width = width;
    enc_info.height = height;
    enc_info.chroma = PYROWAVE_CHROMA_SUBSAMPLING_420;
    enc_info.wavelet = wavelet;

    pyrowave_encoder encoder = nullptr;
    if (pyrowave_encoder_create(&enc_info, &encoder) != PYROWAVE_SUCCESS)
    { emit("encoder create FAILED"); return 1; }

    const uint32_t budget = (uint32_t)((double)mbps * 1e6 / 8.0 / 90.0);

    std::vector<uint8_t> luma((size_t)width * height);
    std::vector<uint8_t> chroma((size_t)width * height / 2);
    fill_noise(luma, 12345);
    fill_noise(chroma, 6789);

    pyrowave_cpu_buffer cpu = {};
    cpu.data[0] = luma.data();
    cpu.data[1] = chroma.data();
    cpu.row_stride_in_bytes[0] = width;
    cpu.row_stride_in_bytes[1] = width;
    cpu.plane_size_in_bytes[0] = luma.size();
    cpu.plane_size_in_bytes[1] = chroma.size();
    cpu.width = width;
    cpu.height = height;
    cpu.format = PYROWAVE_CPU_BUFFER_FORMAT_NV12;

    // One encode up front, purely to size the packet/bitstream buffers and to run the
    // bitstream sanity parse below. The measured loop re-encodes every iteration: the
    // decoder refuses to decode the same sequence twice (decoded_frame_for_current_sequence),
    // so re-pushing one static frame would make every frame after the first "not ready".
    pyrowave_rate_control rate = { budget };
    if (pyrowave_encoder_encode_cpu_synchronous(encoder, &cpu, &rate) != PYROWAVE_SUCCESS)
    { emit("encode FAILED"); return 1; }

    size_t num_packets = 0;
    pyrowave_encoder_compute_num_packets(encoder, 1400, &num_packets);
    std::vector<pyrowave_packet> packets(num_packets + 16);
    std::vector<uint8_t> bitstream(budget);
    size_t out_packets = 0;
    pyrowave_encoder_packetize(encoder, packets.data(), 1400, &out_packets, bitstream.data(), bitstream.size());

    size_t total = 0;
    for (size_t i = 0; i < out_packets; i++) total += packets[i].size;
    emit("bitstream %zu bytes in %zu packets", total, out_packets);

    // Parse the packetized bitstream exactly as the decoder does, so the log shows what
    // the decoder will see: the sequence header's block count versus the unique blocks
    // actually present. Readiness is decoded_blocks >= total_blocks; if these disagree,
    // the encoder's meta and bitstream are inconsistent on this device.
    {
        uint32_t seq_total_blocks = 0, seq_w = 0, seq_h = 0, seq_chroma = 0;
        bool have_seq = false;
        size_t block_headers = 0, unique_blocks = 0, max_block_index = 0;
        std::vector<uint8_t> seen((size_t)width * height / 64 + 4096, 0);
        for (size_t i = 0; i < out_packets; i++)
        {
            const uint8_t *data = bitstream.data() + packets[i].offset;
            size_t size = packets[i].size;
            while (size >= 8)
            {
                uint16_t w1;
                uint32_t w2;
                memcpy(&w1, data + 2, 2);
                memcpy(&w2, data + 4, 4);
                const bool extended = (w1 >> 15) & 1;
                if (extended)
                {
                    uint32_t w0;
                    memcpy(&w0, data, 4);
                    have_seq = true;
                    seq_w = (w0 & 0x3fff) + 1;
                    seq_h = ((w0 >> 14) & 0x3fff) + 1;
                    seq_total_blocks = w2 & 0xffffff;
                    seq_chroma = (w2 >> 26) & 1;
                    data += 8;
                    size -= 8;
                    continue;
                }
                const uint32_t payload_words = w1 & 0xfff;
                const uint32_t block_index = w2 >> 8;
                const size_t packet_size = (size_t)payload_words * 4;
                if (packet_size > size || packet_size < 8) break;
                block_headers++;
                if (block_index < seen.size() && !seen[block_index])
                {
                    seen[block_index] = 1;
                    unique_blocks++;
                }
                if (block_index > max_block_index) max_block_index = block_index;
                data += packet_size;
                size -= packet_size;
            }
        }
        emit("parsed: seq %ux%u chroma420=%u total_blocks=%u; blocks received %zu unique %zu (max index %zu)",
             seq_w, seq_h, seq_chroma == 0 ? 1 : 0, seq_total_blocks, block_headers, unique_blocks, max_block_index);
        if (!have_seq) emit("WARNING: no sequence header found in packetized bitstream");
        else if (unique_blocks < seq_total_blocks)
            emit("WARNING: fewer unique blocks than the sequence header declares - decoder can never be ready");
    }

    pyrowave_decoder_create_info dec_info = {};
    dec_info.device = device.codec;
    dec_info.width = width;
    dec_info.height = height;
    dec_info.chroma = PYROWAVE_CHROMA_SUBSAMPLING_420;
    dec_info.fragment_path = fragment;
    dec_info.wavelet = wavelet;

    pyrowave_decoder decoder = nullptr;
    if (pyrowave_decoder_create(&dec_info, &decoder) != PYROWAVE_SUCCESS)
    { emit("decoder create FAILED"); return 1; }
    if (decode_mode == 1 && pyrowave_decoder_set_wavelet_profile(decoder, 1) != PYROWAVE_SUCCESS)
    { emit("pyrowave_decoder_set_wavelet_profile(1) FAILED"); return 1; }

    // YUV420p is three single-channel planes. Storage is for the compute path; attachment
    // for the fragment path, which writes colour rather than shader storage.
    const VkImageUsageFlags usage = VK_IMAGE_USAGE_STORAGE_BIT |
        (fragment ? VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT : 0);

    Image p0 = create_image(width, height, VK_FORMAT_R8_UNORM, usage);
    Image p1 = create_image(width / 2, height / 2, VK_FORMAT_R8_UNORM, usage);
    Image p2 = create_image(width / 2, height / 2, VK_FORMAT_R8_UNORM, usage);
    if (p0.image == VK_NULL_HANDLE || p1.image == VK_NULL_HANDLE || p2.image == VK_NULL_HANDLE)
    { emit("decode target allocation FAILED"); return 1; }

    transition_to_general(p0.image);
    transition_to_general(p1.image);
    transition_to_general(p2.image);

    pyrowave_gpu_buffers outputs = {};
    Image *planes[3] = { &p0, &p1, &p2 };
    for (int i = 0; i < 3; i++)
    {
        outputs.planes[i].image = planes[i]->image;
        outputs.planes[i].width = planes[i]->width;
        outputs.planes[i].height = planes[i]->height;
        outputs.planes[i].image_format = VK_FORMAT_R8_UNORM;
        outputs.planes[i].view_format = VK_FORMAT_R8_UNORM;
        outputs.planes[i].aspect = VK_IMAGE_ASPECT_COLOR_BIT;
        outputs.planes[i].swizzle = VK_COMPONENT_SWIZZLE_IDENTITY;
        outputs.planes[i].layout = VK_IMAGE_LAYOUT_GENERAL;
    }

    const int warmup = 10;
    std::vector<double> times;
    times.reserve(frames);

    for (int frame = 0; frame < frames + warmup; frame++)
    {
        // Fresh encode per frame: advances the encoder's sequence counter so the decoder
        // sees a new frame each time. Encode cost is excluded from the decode timing below.
            //
            // Skipping encodes first is how a real client loses frames: the wire frame index
            // jumps, the decoder's 3-bit sequence wraps past the point it will accept, and every
            // packet is dropped inside push_packet without an error.
            int skipped = 0;
            for (; skipped < skip; skipped++)
            {
                if (pyrowave_encoder_encode_cpu_synchronous(encoder, &cpu, &rate) != PYROWAVE_SUCCESS)
                { emit("encode FAILED on skipped frame %d", frame); pyrowave_decoder_destroy(decoder); pyrowave_encoder_destroy(encoder); return 1; }
            }

        if (pyrowave_encoder_encode_cpu_synchronous(encoder, &cpu, &rate) != PYROWAVE_SUCCESS)
        { emit("encode FAILED on frame %d", frame); pyrowave_decoder_destroy(decoder); pyrowave_encoder_destroy(encoder); return 1; }

        size_t frame_packets = 0;
        pyrowave_encoder_compute_num_packets(encoder, 1400, &frame_packets);
        if (frame_packets > packets.size()) packets.resize(frame_packets + 16);
        pyrowave_encoder_packetize(encoder, packets.data(), 1400, &out_packets, bitstream.data(), bitstream.size());

        // This is what the client does before every push: clear() resets last_seq to
                // UINT32_MAX, so the next packet is always accepted as the start of a new sequence and
                // a wire frame that jumped the 3-bit counter is decoded instead of silently discarded.
                if (clear_first) pyrowave_decoder_clear(decoder);

                for (size_t i = 0; i < out_packets; i++)
        {
            pyrowave_result pushed = pyrowave_decoder_push_packet(
                decoder, bitstream.data() + packets[i].offset, packets[i].size);
            if (pushed != PYROWAVE_SUCCESS)
            {
                emit("push_packet FAILED (%d) on frame %d", (int)pushed, frame);
                pyrowave_decoder_destroy(decoder);
                pyrowave_encoder_destroy(encoder);
                return 1;
            }
        }

        if (!pyrowave_decoder_decode_is_ready(decoder, false))
        {
            const bool partial = pyrowave_decoder_decode_is_ready(decoder, true);
            emit("decoder not ready after all packets, frame %d (partial-ready: %s)",
                 frame, partial ? "yes" : "no");
                    if (!partial)
                    {
                        // Not even a partial frame: no packet was counted at all, which is what a
                        // dropped sequence looks like rather than missing data.
                        emit("  DIAGNOSIS: zero blocks accepted -- the decoder discarded the whole frame "
                             "(sequence jump), it was not incomplete");
                    }
            pyrowave_decoder_destroy(decoder);
            pyrowave_encoder_destroy(encoder);
            return 1;
        }

        auto start = Clock::now();
        pyrowave_result decoded = pyrowave_decoder_decode_gpu_buffer(decoder, nullptr, nullptr, &outputs);
        vkQueueWaitIdle(g_queue);
        double elapsed = ms_since(start);

        if (decoded != PYROWAVE_SUCCESS)
        {
            emit("decode FAILED (%d) on frame %d", (int)decoded, frame);
            pyrowave_decoder_destroy(decoder);
            pyrowave_encoder_destroy(encoder);
            return 1;
        }

        if (frame >= warmup) times.push_back(elapsed);
    }

    const double budget_ms = 1000.0 / 90.0;
    double p50 = percentile(times, 0.50);
    double p99 = percentile(times, 0.99);

    emit("");
    emit("decode p50 %.3f ms   p95 %.3f   p99 %.3f   max %.3f  (n=%zu)",
         p50, percentile(times, 0.95), p99, percentile(times, 1.0), times.size());
    emit("at 90 Hz: p50 is %.1f%% and p99 %.1f%% of the %.2f ms frame",
         p50 / budget_ms * 100.0, p99 / budget_ms * 100.0, budget_ms);

    // A verdict, not just numbers: the decision this probe exists to inform.
    if (p99 < budget_ms * 0.50)
        emit("VERDICT: comfortable - decode leaves over half the frame for everything else");
    else if (p99 < budget_ms * 0.75)
        emit("VERDICT: workable - decode fits, but the rest of the frame is tight");
    else
        emit("VERDICT: over budget - needs a smaller canvas, lighter transform, or harder foveation");

    pyrowave_decoder_destroy(decoder);
    pyrowave_encoder_destroy(encoder);
    pyrowave_device_destroy(device.codec);
    return 0;
}

// Benchmarks decoding all 4 Foveated Streaming views (1036x960 x2 + focus x2) together as the live client does.
int run_quad_decode_probe(int frames, int total_mbps, int borrowed_cmd, int focus_w, int focus_h, int prec, int periph_w = 1036, int periph_h = 960)
{
    if (frames <= 0) frames = 60;
    if (total_mbps <= 0) total_mbps = 750;
    if (focus_w <= 0) focus_w = 1728;
    if (focus_h <= 0) focus_h = 1600;
    if (periph_w <= 0) periph_w = 1036;
    if (periph_h <= 0) periph_h = 960;
    focus_w &= ~1;
    focus_h &= ~1;
    periph_w &= ~1;
    periph_h &= ~1;
    if (borrowed_cmd == 6) {
        setenv("PYROWAVE_BATCH_INTERLEAVE", "1", 1);
    } else if (borrowed_cmd == 5) {
        setenv("PYROWAVE_BATCH_INTERLEAVE", "0", 1);
    } else {
        unsetenv("PYROWAVE_BATCH_INTERLEAVE");
    }

    int cdf_mode = (borrowed_cmd == 4) ? 0 : 1;
    int actual_prec = prec;
    if (prec >= 10) {
        cdf_mode = prec / 10;
        actual_prec = prec % 10;
    }
    const bool dual_chroma = (cdf_mode == 2 || cdf_mode == 4);
    const int num_planes = dual_chroma ? 2 : 3;
    emit("=== foveated-streaming decode on device (4 views: %dx%d x2 + %dx%d x2, %d frames, %d Mbps @ 80 Hz, prec=%d, borrowed=%d, cdf_mode=%d) ===",
         periph_w, periph_h, focus_w, focus_h, frames, total_mbps, actual_prec, borrowed_cmd, cdf_mode);

    if (actual_prec >= 0 && actual_prec <= 2) {
        char buf[4];
        snprintf(buf, sizeof(buf), "%d", actual_prec);
        setenv("PYROWAVE_PRECISION", buf, 1);
    } else {
        unsetenv("PYROWAVE_PRECISION");
    }

    Device enc_dev = open_device();
    if (!enc_dev.ok) return 3;

    // Create an app-owned VkDevice + pyrowave_device (8 frame contexts) like client_engine.
    pyrowave_device_create_info pdi{};
    VkApplicationInfo app_info{ VK_STRUCTURE_TYPE_APPLICATION_INFO };
    app_info.apiVersion = VK_API_VERSION_1_3;
    VkPhysicalDeviceVulkan11Features f11{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_1_FEATURES };
    VkPhysicalDeviceVulkan12Features f12{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES };
    VkPhysicalDeviceVulkan13Features f13{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES };
    VkPhysicalDeviceFeatures2 f2{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, &f11 };
    f11.pNext = &f12; f12.pNext = &f13;
    vkGetPhysicalDeviceFeatures2(g_physical, &f2);
    float prio = 1.0f;
    VkDeviceQueueCreateInfo qci_dev{ VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO };
    qci_dev.queueCount = 1; qci_dev.pQueuePriorities = &prio;
    VkInstanceCreateInfo ici_dev{ VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
    ici_dev.pApplicationInfo = &app_info;
    VkDeviceCreateInfo dci_dev{ VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO };
    dci_dev.pNext = &f2; dci_dev.queueCreateInfoCount = 1; dci_dev.pQueueCreateInfos = &qci_dev;
    VkQueue dec_queue = VK_NULL_HANDLE;
    VkDevice dec_vk = VK_NULL_HANDLE;
    vkCreateDevice(g_physical, &dci_dev, nullptr, &dec_vk);
    vkGetDeviceQueue(dec_vk, 0, 0, &dec_queue);
    pyrowave_device_create_queue_info pqi{ dec_queue, 0, 0 };
    pdi.GetInstanceProcAddr = &vkGetInstanceProcAddr;
    pdi.instance = g_instance;
    pdi.physical_device = g_physical;
    pdi.device = dec_vk;
    pdi.instance_create_info = &ici_dev;
    pdi.device_create_info = &dci_dev;
    pdi.queue_info = &pqi;
    pdi.queue_info_count = 1;
    pyrowave_device dec_codec = nullptr;
    if (pyrowave_create_device(&pdi, &dec_codec) != PYROWAVE_SUCCESS) {
        emit("pyrowave_create_device failed"); return 3;
    }

    const int widths[4]  = { periph_w, periph_w, focus_w, focus_w };
    const int heights[4] = { periph_h, periph_h, focus_h, focus_h };
    const double p_px = double(periph_w) * double(periph_h);
    const double f_px = double(focus_w) * double(focus_h);
    const double tot_px = 2.0 * (p_px + f_px);
    const double p_share = tot_px > 0.0 ? (p_px / tot_px) : 0.25;
    const double f_share = tot_px > 0.0 ? (f_px / tot_px) : 0.25;
    const double shares[4] = { p_share, p_share, f_share, f_share };

    VkCommandPool dec_pool = VK_NULL_HANDLE;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    VkFence fence = VK_NULL_HANDLE;
    VkQueryPool query_pool = VK_NULL_HANDLE;
    float ts_period = 0.0f;
    {
        VkPhysicalDeviceProperties props = {};
        vkGetPhysicalDeviceProperties(g_physical, &props);
        ts_period = props.limits.timestampPeriod;
        VkCommandPoolCreateInfo pci{ VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO };
        pci.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
        vkCreateCommandPool(dec_vk, &pci, nullptr, &dec_pool);
        VkCommandBufferAllocateInfo cai{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO };
        cai.commandPool = dec_pool;
        cai.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
        cai.commandBufferCount = 1;
        vkAllocateCommandBuffers(dec_vk, &cai, &cmd);
        VkFenceCreateInfo fci{ VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
        vkCreateFence(dec_vk, &fci, nullptr, &fence);
        VkQueryPoolCreateInfo qci{ VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO };
        qci.queryType = VK_QUERY_TYPE_TIMESTAMP;
        qci.queryCount = 6;
        vkCreateQueryPool(dec_vk, &qci, nullptr, &query_pool);
    }

    pyrowave_encoder encoders[4]{};
    pyrowave_decoder decoders[4]{};
    Image planes[4][3]{};
    pyrowave_gpu_buffers outputs[4]{};
    std::vector<uint8_t> bitstreams[4];
    std::vector<pyrowave_packet> packets(2048);
    uint32_t budgets[4]{};
    const size_t max_luma = (size_t)std::max(2488, std::max(periph_w, focus_w)) *
                            (size_t)std::max(2304, std::max(periph_h, focus_h));
    std::vector<uint8_t> luma_f(max_luma), chroma_f(max_luma / 2);
    fill_noise(luma_f, 12345);
    fill_noise(chroma_f, 6789);

    auto make_dec_img = [&](uint32_t w, uint32_t h, VkFormat fmt) {
        Image res; res.width = w; res.height = h;
        VkImageCreateInfo info{ VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO };
        info.imageType = VK_IMAGE_TYPE_2D; info.format = fmt;
        info.extent = { w, h, 1 }; info.mipLevels = 1; info.arrayLayers = 1;
        info.samples = VK_SAMPLE_COUNT_1_BIT; info.tiling = VK_IMAGE_TILING_OPTIMAL;
        info.usage = VK_IMAGE_USAGE_STORAGE_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
        info.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        vkCreateImage(dec_vk, &info, nullptr, &res.image);
        VkMemoryRequirements mr{}; vkGetImageMemoryRequirements(dec_vk, res.image, &mr);
        VkMemoryAllocateInfo mai{ VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO };
        mai.allocationSize = mr.size;
        mai.memoryTypeIndex = find_memory_type(mr.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
        vkAllocateMemory(dec_vk, &mai, nullptr, &res.memory);
        vkBindImageMemory(dec_vk, res.image, res.memory, 0);
        return res;
    };

    for (int v = 0; v < 4; v++) {
        pyrowave_encoder_create_info ei{};
        ei.device = enc_dev.codec;
        ei.width = widths[v];
        ei.height = heights[v];
        ei.chroma = PYROWAVE_CHROMA_SUBSAMPLING_420;
        ei.wavelet = PYROWAVE_WAVELET_CDF53;
        if (pyrowave_encoder_create(&ei, &encoders[v]) != PYROWAVE_SUCCESS) { emit("enc %d fail", v); return 1; }

        pyrowave_decoder_create_info di{};
        di.device = dec_codec;
        di.width = widths[v];
        di.height = heights[v];
        di.chroma = PYROWAVE_CHROMA_SUBSAMPLING_420;
        di.fragment_path = false;
        di.wavelet = PYROWAVE_WAVELET_CDF53;
        if (pyrowave_decoder_create(&di, &decoders[v]) != PYROWAVE_SUCCESS) { emit("dec %d fail", v); return 1; }
        if (cdf_mode > 0 && pyrowave_decoder_set_wavelet_profile(decoders[v], cdf_mode) != PYROWAVE_SUCCESS) {
            emit("set_wavelet_profile(%d) fail", cdf_mode); return 1;
        }

        budgets[v] = (uint32_t)((double)total_mbps * shares[v] * 1e6 / 8.0 / 80.0);
        bitstreams[v].resize(budgets[v] + 4096);

        const uint32_t pw[3] = { (uint32_t)widths[v], (uint32_t)widths[v] / 2, (uint32_t)widths[v] / 2 };
        const uint32_t ph[3] = { (uint32_t)heights[v], (uint32_t)heights[v] / 2, (uint32_t)heights[v] / 2 };
        for (int i = 0; i < num_planes; i++) {
            const VkFormat fmt = (dual_chroma && i == 1) ? VK_FORMAT_R8G8_UNORM : VK_FORMAT_R8_UNORM;
            planes[v][i] = make_dec_img(pw[i], ph[i], fmt);
            outputs[v].planes[i].image = planes[v][i].image;
            outputs[v].planes[i].width = pw[i];
            outputs[v].planes[i].height = ph[i];
            outputs[v].planes[i].image_format = fmt;
            outputs[v].planes[i].view_format = fmt;
            outputs[v].planes[i].aspect = VK_IMAGE_ASPECT_COLOR_BIT;
            outputs[v].planes[i].swizzle = VK_COMPONENT_SWIZZLE_IDENTITY;
            outputs[v].planes[i].layout = VK_IMAGE_LAYOUT_GENERAL;
        }
    }
    // Transition planes to GENERAL once up front.
    {
        VkCommandBufferBeginInfo bi_init{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
        bi_init.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
        vkBeginCommandBuffer(cmd, &bi_init);
        VkImageMemoryBarrier b[12]{};
        int bi_init_cnt = 0;
        for (int v = 0; v < 4; v++) for (int i = 0; i < num_planes; i++) {
            b[bi_init_cnt].sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
            b[bi_init_cnt].oldLayout = VK_IMAGE_LAYOUT_UNDEFINED; b[bi_init_cnt].newLayout = VK_IMAGE_LAYOUT_GENERAL;
            b[bi_init_cnt].dstAccessMask = VK_ACCESS_SHADER_WRITE_BIT;
            b[bi_init_cnt].srcQueueFamilyIndex = b[bi_init_cnt].dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            b[bi_init_cnt].image = planes[v][i].image;
            b[bi_init_cnt].subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
            bi_init_cnt++;
        }
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, 0, 0, nullptr, 0, nullptr, bi_init_cnt, b);
        vkEndCommandBuffer(cmd);
        VkSubmitInfo si{ VK_STRUCTURE_TYPE_SUBMIT_INFO };
        si.commandBufferCount = 1; si.pCommandBuffers = &cmd;
        vkQueueSubmit(dec_queue, 1, &si, VK_NULL_HANDLE);
        vkQueueWaitIdle(dec_queue);
    }

    const int warmup = 10;
    std::vector<double> wall_times, gpu_times, cpu_rec_times, gpu_view_times[4];
    wall_times.reserve(frames);
    gpu_times.reserve(frames);
    cpu_rec_times.reserve(frames);
    for (int v = 0; v < 4; v++) gpu_view_times[v].reserve(frames);
    for (int f = 0; f < frames + warmup; f++) {
        for (int v = 0; v < 4; v++) {
            pyrowave_cpu_buffer cpu{};
            cpu.data[0] = luma_f.data();
            cpu.data[1] = chroma_f.data();
            cpu.row_stride_in_bytes[0] = widths[v];
            cpu.row_stride_in_bytes[1] = widths[v];
            cpu.plane_size_in_bytes[0] = (size_t)widths[v] * heights[v];
            cpu.plane_size_in_bytes[1] = (size_t)widths[v] * heights[v] / 2;
            cpu.width = widths[v];
            cpu.height = heights[v];
            cpu.format = PYROWAVE_CPU_BUFFER_FORMAT_NV12;
            pyrowave_rate_control rate = { budgets[v] };
            if (pyrowave_encoder_encode_cpu_synchronous(encoders[v], &cpu, &rate) != PYROWAVE_SUCCESS) return 1;
            size_t np = 0, out_p = 0;
            pyrowave_encoder_compute_num_packets(encoders[v], 1400, &np);
            if (np > packets.size()) packets.resize(np + 16);
            pyrowave_encoder_packetize(encoders[v], packets.data(), 1400, &out_p, bitstreams[v].data(), bitstreams[v].size());
            pyrowave_decoder_clear(decoders[v]);
            for (size_t i = 0; i < out_p; i++) {
                if (pyrowave_decoder_push_packet(decoders[v], bitstreams[v].data() + packets[i].offset, packets[i].size) != PYROWAVE_SUCCESS)
                    return 1;
            }
        }

        auto t0 = Clock::now();
        if (borrowed_cmd) {
            vkResetCommandBuffer(cmd, 0);
            VkCommandBufferBeginInfo bi{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
            bi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
            vkBeginCommandBuffer(cmd, &bi);
            vkCmdResetQueryPool(cmd, query_pool, 0, 6);
            vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, query_pool, 0);

            if (borrowed_cmd == 2 || borrowed_cmd == 5 || borrowed_cmd == 6) {
                VkImageMemoryBarrier b[12]{};
                int bi_cnt = 0;
                for (int v = 0; v < 4; v++) for (int i = 0; i < num_planes; i++) {
                    b[bi_cnt].sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
                    b[bi_cnt].oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
                    b[bi_cnt].newLayout = VK_IMAGE_LAYOUT_GENERAL;
                    b[bi_cnt].dstAccessMask = VK_ACCESS_SHADER_WRITE_BIT;
                    b[bi_cnt].srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                    b[bi_cnt].dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                    b[bi_cnt].image = planes[v][i].image;
                    b[bi_cnt].subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
                    bi_cnt++;
                }
                vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                                     0, 0, nullptr, 0, nullptr, bi_cnt, b);
            }

            pyrowave_device_set_command_buffer(dec_codec, cmd);
            if (borrowed_cmd == 5 || borrowed_cmd == 6) {
                const pyrowave_gpu_buffers *ptrs[4] = { &outputs[0], &outputs[1], &outputs[2], &outputs[3] };
                if (pyrowave_decoder_decode_gpu_buffers_batch(decoders, ptrs, 4) != PYROWAVE_SUCCESS) return 1;
                vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, query_pool, 4);
            } else {
                for (int v = 0; v < 4; v++) {
                    if (pyrowave_decoder_decode_gpu_buffer(decoders[v], nullptr, nullptr, &outputs[v]) != PYROWAVE_SUCCESS) return 1;
                    vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, query_pool, 1 + v);
                }
            }
            pyrowave_device_set_command_buffer(dec_codec, VK_NULL_HANDLE);

            if (borrowed_cmd == 2 || borrowed_cmd == 5 || borrowed_cmd == 6) {
                VkImageMemoryBarrier b[12]{};
                int bi_cnt = 0;
                for (int v = 0; v < 4; v++) for (int i = 0; i < num_planes; i++) {
                    b[bi_cnt].sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
                    b[bi_cnt].oldLayout = VK_IMAGE_LAYOUT_GENERAL;
                    b[bi_cnt].newLayout = VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL;
                    b[bi_cnt].srcAccessMask = VK_ACCESS_SHADER_WRITE_BIT;
                    b[bi_cnt].dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
                    b[bi_cnt].srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                    b[bi_cnt].dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
                    b[bi_cnt].image = planes[v][i].image;
                    b[bi_cnt].subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
                    bi_cnt++;
                }
                vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                                     0, 0, nullptr, 0, nullptr, bi_cnt, b);
            }

            vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, query_pool, 5);
            vkEndCommandBuffer(cmd);
            double rec_elapsed = ms_since(t0);
            vkResetFences(dec_vk, 1, &fence);
            VkSubmitInfo si{ VK_STRUCTURE_TYPE_SUBMIT_INFO };
            si.commandBufferCount = 1;
            si.pCommandBuffers = &cmd;
            vkQueueSubmit(dec_queue, 1, &si, fence);
            vkWaitForFences(dec_vk, 1, &fence, VK_TRUE, 1000000000ULL);
            uint64_t ts[6]{};
            vkGetQueryPoolResults(dec_vk, query_pool, 0, 6, sizeof(ts), ts, sizeof(uint64_t), VK_QUERY_RESULT_64_BIT);
            if (f >= warmup) {
                cpu_rec_times.push_back(rec_elapsed);
                if (ts[5] > ts[0]) gpu_times.push_back(double(ts[5] - ts[0]) * double(ts_period) / 1e6);
                if (borrowed_cmd != 5 && borrowed_cmd != 6) {
                    for (int v = 0; v < 4; v++) {
                        if (ts[v + 1] > ts[v]) gpu_view_times[v].push_back(double(ts[v + 1] - ts[v]) * double(ts_period) / 1e6);
                    }
                }
            }
        } else {
            for (int v = 0; v < 4; v++) {
                if (pyrowave_decoder_decode_gpu_buffer(decoders[v], nullptr, nullptr, &outputs[v]) != PYROWAVE_SUCCESS) return 1;
            }
            vkQueueWaitIdle(dec_queue);
        }
        double elapsed = ms_since(t0);
        if (f >= warmup) wall_times.push_back(elapsed);
    }

    emit("quad wall p50 %.3f ms   p95 %.3f   p99 %.3f   max %.3f (n=%zu)",
         percentile(wall_times, 0.50), percentile(wall_times, 0.95),
         percentile(wall_times, 0.99), percentile(wall_times, 1.0), wall_times.size());
    if (!cpu_rec_times.empty()) {
        emit("quad rec  p50 %.3f ms   p95 %.3f", percentile(cpu_rec_times, 0.50), percentile(cpu_rec_times, 0.95));
    }
    if (borrowed_cmd == 3) {
        // Test CDF53 mode 1 with FP16 precision inside borrowed cmd
    }
    if (!gpu_times.empty()) {
        emit("quad gpu  p50 %.3f ms   p95 %.3f   p99 %.3f   max %.3f",
             percentile(gpu_times, 0.50), percentile(gpu_times, 0.95),
             percentile(gpu_times, 0.99), percentile(gpu_times, 1.0));
        if (borrowed_cmd != 5 && borrowed_cmd != 6) {
            for (int v = 0; v < 4; v++) {
                emit("  view %d gpu p50 %.3f ms  p95 %.3f", v,
                     percentile(gpu_view_times[v], 0.50), percentile(gpu_view_times[v], 0.95));
            }
        }
    }
    pyrowave_device_report_performance_stats(dec_codec,
        [](void *, const char *msg) { emit("  codec perf: %s", msg); }, nullptr, true);

    vkDeviceWaitIdle(dec_vk);
    vkDestroyQueryPool(dec_vk, query_pool, nullptr);
    vkDestroyFence(dec_vk, fence, nullptr);
    vkDestroyCommandPool(dec_vk, dec_pool, nullptr);
    for (int v = 0; v < 4; v++) {
        pyrowave_decoder_destroy(decoders[v]);
        pyrowave_encoder_destroy(encoders[v]);
    }
    pyrowave_device_destroy(dec_codec);
    vkDestroyDevice(dec_vk, nullptr);
    pyrowave_device_destroy(enc_dev.codec);
    return 0;
}

// ---- grey-bar regression --------------------------------------------------------------
// The Quest 3 / PFD MR / Galaxy XR fault decodes whole 512-row bands of the picture to the
// neutral mid-grey (Y ~= 128) while detail edges in those bands survive: the Level-4 LL
// contribution is lost, so only the high-frequency bands remain. It shows up only on the
// compute path with payloads read through texel buffers, which is why
// Foveated_streaming_wavelet_profile_no_grey_bars passes on a desktop GPU and proves nothing about the
// device. This probe runs the whole codec locally on the headset: encode a frame whose luma
// is a different flat level in each 512-row band, decode it with the CDF 5/3 wavelet-profile path, and
// compare every band. A dropped LL shows as a band far from its wanted level.
//
// packed_mode: 0 = plain CDF 5/3, 1 = wavelet-profile planar R8, 2 = wavelet-profile R8 luma + dual RG8 chroma.
int run_band_probe(int width, int height, uint32_t mbps, int packed_mode)
{
    width &= ~1;
    height &= ~1;
    if (width < 64 || height < 64) { emit("band probe: canvas too small"); return 1; }

    if (packed_mode >= 10) {
        setenv("PYROWAVE_PRECISION", "0", 1);
        packed_mode -= 10;
        emit("precision override: PYROWAVE_PRECISION=0 (FP16)");
    } else {
        unsetenv("PYROWAVE_PRECISION");
    }

    emit("=== banded decode on device (grey-bar regression) ===");
    emit("canvas %dx%d, 512-row bands, wavelet profile mode %d, %u Mbps", width, height, packed_mode, mbps);

    Device device = open_device();
    if (!device.ok) return 3;

    const int max_bands = 16;
    const int bands = std::min(max_bands, height / 512 + 1);

    // Distinguishable flat levels, wide apart so a partially-correct band cannot be mistaken
    // for a neighbour, with a small ripple so a band is not perfectly flat.
    std::vector<uint8_t> luma((size_t)width * height);
    std::vector<uint8_t> chroma((size_t)width * (height / 2), 128);
    int band_y[max_bands] = {};
    for (int b = 0; b < bands; b++)
        band_y[b] = 32 + (bands > 1 ? (b * 180) / (bands - 1) : 0);
    for (int y = 0; y < height; y++)
    {
        int b = std::min(y / 512, bands - 1);
        for (int x = 0; x < width; x++)
        {
            int v = band_y[b] + ((x & 3) - 2);
            luma[(size_t)y * width + x] = (uint8_t)std::min(255, std::max(0, v));
        }
    }

    const bool cdf97_frag = (packed_mode == 97);
    const pyrowave_wavelet wavelet = cdf97_frag ? PYROWAVE_WAVELET_CDF97 : PYROWAVE_WAVELET_CDF53;

    pyrowave_encoder_create_info enc_info = {};
    enc_info.device = device.codec;
    enc_info.width = width;
    enc_info.height = height;
    enc_info.chroma = PYROWAVE_CHROMA_SUBSAMPLING_420;
    // The decoder is created for CDF 5/3 or CDF 9/7, so the encoder must match.
    enc_info.wavelet = wavelet;
    pyrowave_encoder encoder = nullptr;
    if (pyrowave_encoder_create(&enc_info, &encoder) != PYROWAVE_SUCCESS)
    { emit("encoder create FAILED"); return 1; }

    pyrowave_cpu_buffer cpu = {};
    cpu.data[0] = luma.data();
    cpu.data[1] = chroma.data();
    cpu.row_stride_in_bytes[0] = width;
    cpu.row_stride_in_bytes[1] = width;
    cpu.plane_size_in_bytes[0] = luma.size();
    cpu.plane_size_in_bytes[1] = chroma.size();
    cpu.width = width;
    cpu.height = height;
    cpu.format = PYROWAVE_CPU_BUFFER_FORMAT_NV12;

    const size_t budget = (size_t)((uint64_t)mbps * 1000000ull / 8ull / 60ull);
    pyrowave_rate_control rate = { budget };
    if (pyrowave_encoder_encode_cpu_synchronous(encoder, &cpu, &rate) != PYROWAVE_SUCCESS)
    { emit("encode FAILED"); return 1; }

    size_t num_packets = 0;
    pyrowave_encoder_compute_num_packets(encoder, 1400, &num_packets);
    std::vector<pyrowave_packet> packets(num_packets + 16);
    std::vector<uint8_t> bitstream(budget);
    size_t out_packets = 0;
    pyrowave_encoder_packetize(encoder, packets.data(), 1400, &out_packets,
                               bitstream.data(), bitstream.size());
    emit("bitstream %zu bytes in %zu packets", bitstream.size(), out_packets);

    pyrowave_decoder_create_info dec_info = {};
    dec_info.device = device.codec;
    dec_info.width = width;
    dec_info.height = height;
    dec_info.chroma = PYROWAVE_CHROMA_SUBSAMPLING_420;
    dec_info.wavelet = wavelet;
    dec_info.fragment_path = cdf97_frag;
    pyrowave_decoder decoder = nullptr;
    if (pyrowave_decoder_create(&dec_info, &decoder) != PYROWAVE_SUCCESS)
    { emit("decoder create FAILED"); return 1; }
    if (!cdf97_frag && packed_mode > 0 &&
        pyrowave_decoder_set_wavelet_profile(decoder, packed_mode) != PYROWAVE_SUCCESS)
    { emit("set_wavelet_profile(%d) FAILED (compute path required)", packed_mode); return 1; }
    emit("wavelet %s, wavelet profile mode %d", cdf97_frag ? "cdf97-fragment" : "cdf53-compute", packed_mode);

    pyrowave_decoder_clear(decoder);
    for (size_t i = 0; i < out_packets; i++)
    {
        if (pyrowave_decoder_push_packet(decoder, bitstream.data() + packets[i].offset,
                                         packets[i].size) != PYROWAVE_SUCCESS)
        { emit("push_packet FAILED on packet %zu of %zu", i, out_packets); return 1; }
    }
    if (!pyrowave_decoder_decode_is_ready(decoder, true))
    { emit("decoder not ready"); return 1; }

    const bool dual_chroma = (!cdf97_frag && (packed_mode == 2 || packed_mode == 4));
    const VkImageUsageFlags usage = VK_IMAGE_USAGE_STORAGE_BIT;
    Image p0 = create_image(width, height, VK_FORMAT_R8_UNORM, usage);
    Image p1 = create_image(width / 2, height / 2, dual_chroma ? VK_FORMAT_R8G8_UNORM : VK_FORMAT_R8_UNORM, usage);
    Image p2{};
    if (!dual_chroma) p2 = create_image(width / 2, height / 2, VK_FORMAT_R8_UNORM, usage);
    if (p0.image == VK_NULL_HANDLE || p1.image == VK_NULL_HANDLE || (!dual_chroma && p2.image == VK_NULL_HANDLE))
    { emit("decode target allocation FAILED"); return 1; }
    transition_to_general(p0.image);
    transition_to_general(p1.image);
    if (!dual_chroma) transition_to_general(p2.image);
    // Self-check the readback before trusting it. A readback that silently returned zeros would
    // look exactly like "every band is black", which a broken probe must not be able to imitate.
    // Clear the luma plane to a known value, read it back, and require that value.
    {
        VkCommandBufferAllocateInfo cba = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO };
        cba.commandPool = g_pool;
        cba.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
        cba.commandBufferCount = 1;
        VkCommandBuffer sc = VK_NULL_HANDLE;
        vkAllocateCommandBuffers(g_device, &cba, &sc);
        VkCommandBufferBeginInfo bi = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
        bi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
        vkBeginCommandBuffer(sc, &bi);
        VkClearColorValue probe_val = {};
        probe_val.float32[0] = 200.0f / 255.0f;
        VkImageSubresourceRange range = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
        vkCmdClearColorImage(sc, p0.image, VK_IMAGE_LAYOUT_GENERAL, &probe_val, 1, &range);
        vkEndCommandBuffer(sc);
        VkSubmitInfo ss = { VK_STRUCTURE_TYPE_SUBMIT_INFO };
        ss.commandBufferCount = 1;
        ss.pCommandBuffers = &sc;
        vkQueueSubmit(g_queue, 1, &ss, VK_NULL_HANDLE);
        vkQueueWaitIdle(g_queue);
        vkFreeCommandBuffers(g_device, g_pool, 1, &sc);

        std::vector<uint8_t> check((size_t)width * height);
        if (!read_image_to_host(p0.image, width, height, check.data()))
        { emit("readback self-check FAILED (copy)"); return 1; }
        const int got = check[(size_t)(height / 2) * width + width / 2];
        emit("readback self-check: cleared 200, read %d", got);
        if (got < 190 || got > 210)
        { emit("readback self-check FAILED: readback does not return what was written"); return 1; }
    }

    pyrowave_gpu_buffers outputs = {};
    Image *planes[3] = { &p0, &p1, &p2 };
    for (int i = 0; i < (dual_chroma ? 2 : 3); i++)
    {
        const VkFormat fmt = (dual_chroma && i == 1) ? VK_FORMAT_R8G8_UNORM : VK_FORMAT_R8_UNORM;
        outputs.planes[i].image = planes[i]->image;
        outputs.planes[i].width = planes[i]->width;
        outputs.planes[i].height = planes[i]->height;
        outputs.planes[i].image_format = fmt;
        outputs.planes[i].view_format = fmt;
        outputs.planes[i].aspect = VK_IMAGE_ASPECT_COLOR_BIT;
        outputs.planes[i].swizzle = VK_COMPONENT_SWIZZLE_IDENTITY;
        outputs.planes[i].layout = VK_IMAGE_LAYOUT_GENERAL;
    }
    // Record the decode AND the readback copy into one command buffer and submit once. The
    // codec creates its own VkDevice and its own queue, so without this the decode is
    // submitted on the codec's queue while the copy runs on the probe's: no ordering between
    // them, and the copy can read the plane before the decode has written it. That is exactly
    // what happened first -- every band read back the value the self-check had written.
    // pyrowave_device_set_command_buffer makes the codec record into our buffer instead of
    // submitting, which is the same pattern the client uses.
    VkCommandBufferAllocateInfo dcba = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO };
    dcba.commandPool = g_pool;
    dcba.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    dcba.commandBufferCount = 1;
    VkCommandBuffer dcmd = VK_NULL_HANDLE;
    vkAllocateCommandBuffers(g_device, &dcba, &dcmd);
    VkCommandBufferBeginInfo dbi = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
    dbi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    vkBeginCommandBuffer(dcmd, &dbi);

    pyrowave_device_set_command_buffer(device.codec, dcmd);
    const pyrowave_result decoded =
        pyrowave_decoder_decode_gpu_buffer(decoder, nullptr, nullptr, &outputs);
    pyrowave_device_set_command_buffer(device.codec, VK_NULL_HANDLE);
    if (decoded != PYROWAVE_SUCCESS)
    { emit("decode FAILED (%d)", (int)decoded); return 1; }
    vkEndCommandBuffer(dcmd);
    {
        VkSubmitInfo ds = { VK_STRUCTURE_TYPE_SUBMIT_INFO };
        ds.commandBufferCount = 1;
        ds.pCommandBuffers = &dcmd;
        if (vkQueueSubmit(g_queue, 1, &ds, VK_NULL_HANDLE) != VK_SUCCESS)
        { emit("decode submit FAILED"); return 1; }
        if (vkQueueWaitIdle(g_queue) != VK_SUCCESS)
        { emit("decode wait FAILED"); return 1; }
    }
    vkFreeCommandBuffers(g_device, g_pool, 1, &dcmd);

    std::vector<uint8_t> out((size_t)width * height);
    read_image_to_host(p0.image, width, height, out.data());

    int failures = 0;
    for (int b = 0; b < bands; b++)
    {
        const int y0 = b * 512;
        const int y1 = std::min(height, y0 + 512);
        if (y0 >= height) break;
        long long sum = 0; int n = 0;
        for (int y = y0; y < y1; y += 2)
            for (int x = 0; x < width; x += 4) { sum += out[(size_t)y * width + x]; n++; }
        const int mean = n ? (int)(sum / n) : 0;
        const int delta = std::abs(mean - band_y[b]);
        // A dropped LL lands the band at ~128 regardless of content: far outside this.
        const bool bad = delta > 24;
        if (bad) failures++;
        emit("  band %d  y=%5d..%5d  wanted %3d  got %3d  delta %3d  %s",
             b, y0, y1 - 1, band_y[b], mean, delta, bad ? "GREY/CLIPPED" : "ok");
    }
    emit("BAND PROBE: %s (%d of %d bands wrong)", failures ? "FAIL" : "PASS", failures, bands);
    pyrowave_decoder_destroy(decoder);
    pyrowave_encoder_destroy(encoder);
    pyrowave_device_destroy(device.codec);
    return failures ? 1 : 0;
}

// ---- Wi-Fi -----------------------------------------------------------------------
// No codec involved, so this isolates the network from everything else. The sender is the
// PC tool (`pyrolinkvr-netprobe --send`); packets carry a sequence and timestamp.

int run_network_probe(int port, int seconds)
{
    emit("=== Wi-Fi ===");
    emit("listening on UDP %d for %d s", port, seconds);

    int fd = socket(AF_INET, SOCK_DGRAM, 0);
    if (fd < 0) { emit("socket FAILED"); return 1; }

    int buffer = 8 << 20;
    setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &buffer, sizeof(buffer));

    sockaddr_in address = {};
    address.sin_family = AF_INET;
    address.sin_addr.s_addr = INADDR_ANY;
    address.sin_port = htons((uint16_t)port);
    if (bind(fd, (sockaddr *)&address, sizeof(address)) < 0)
    { emit("bind FAILED on port %d (in use?)", port); close(fd); return 1; }

    timeval timeout = { 0, 200000 };
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));

    std::vector<uint8_t> payload(2048);
        // The sender stamps the offered rate (Mbps x10, little-endian) at offset 4 so the
        // result can show offered vs achieved without the operator remembering --mbps.
        struct __attribute__((packed)) Header { uint32_t seq; uint32_t offered_mbps_x10; };
    Header header = {};
    uint32_t highest = 0, received = 0, reordered = 0;
        uint32_t offered_x10 = 0;
    size_t bytes = 0;

    std::vector<double> gaps;
    double worst = 0.0;

    auto started = Clock::now();
    auto last = Clock::now();

    while (ms_since(started) < seconds * 1000)
    {
        ssize_t length = recv(fd, payload.data(), payload.size(), 0);
        if (length < (ssize_t)sizeof(header)) continue;

        memcpy(&header, payload.data(), sizeof(header));
        received++;
        bytes += (size_t)length;
                if (header.offered_mbps_x10 != 0) offered_x10 = header.offered_mbps_x10;

        if (highest != 0 && header.seq + 1 <= highest) reordered++;
        else
        {
            if (highest != 0)
            {
                double gap = ms_since(last);
                gaps.push_back(gap);
                if (gap > worst) worst = gap;
            }
            highest = header.seq + 1;
        }
        last = Clock::now();
    }

    double elapsed = ms_since(started) / 1000.0;
    if (received == 0)
    {
        emit("nothing arrived - check the PC is sending, the port matches, and the firewall allows UDP %d", port);
        close(fd);
        return 1;
    }

    uint32_t lost = highest > received ? highest - received : 0;
    emit("");
        if (offered_x10 != 0)
            emit("offered %.1f Mbps", offered_x10 / 10.0);
    emit("packets %u in %.1f s", received, elapsed);
    emit("lost %u (%.2f%%), reordered %u", lost, 100.0 * lost / (received + lost), reordered);
    emit("throughput %.1f Mbps (%.1f MB)", bytes * 8.0 / elapsed / 1e6, bytes / 1e6);
    if (!gaps.empty())
        emit("inter-arrival p50 %.2f ms  p99 %.2f  worst %.2f", percentile(gaps, 0.50),
             percentile(gaps, 0.99), worst);

    close(fd);
    return 0;
}

    // ---- Auto Wi-Fi ladder -----------------------------------------------------------
    // A discovery version of the streamer's RateController control law (rate-control.md §1):
    // cut multiplicatively on congestion, climb additively when clean. The PC sends one
    // sustained flood at a high cap (`pyrolinkvr-netprobe --ladder`); this side measures short
    // windows and walks the offered load down to the link's clean capacity, then reports the
    // ceiling. The same measure-decide-react shape is what the final ABR loop runs per frame;
    // here it runs per window to find the starting target automatically.

    struct LadderWindow
    {
        double achieved_mbps;
        double loss_percent;
        double worst_gap_ms;
        uint32_t received;
    };

    // Measures one window of the incoming flood. Loss is derived from the sequence range
    // (highest - lowest + 1 - count), which is robust to the window starting mid-stream.
    static LadderWindow measure_window(int fd, double seconds)
    {
        std::vector<uint8_t> payload(2048);
        struct __attribute__((packed)) Header { uint32_t seq; uint32_t offered_mbps_x10; };
        Header header = {};

        uint32_t count = 0, lowest = UINT32_MAX, highest = 0;
        size_t bytes = 0;
        double worst = 0.0;
        auto started = Clock::now();
        auto last = Clock::now();
        bool have_last = false;

        while (ms_since(started) < seconds * 1000)
        {
            ssize_t length = recv(fd, payload.data(), payload.size(), 0);
            if (length < (ssize_t)sizeof(header)) continue;
            memcpy(&header, payload.data(), sizeof(header));
            count++;
            bytes += (size_t)length;
            if (header.seq < lowest) lowest = header.seq;
            if (header.seq > highest) highest = header.seq;
            if (have_last)
            {
                double gap = ms_since(last);
                if (gap > worst) worst = gap;
            }
            have_last = true;
            last = Clock::now();
        }

        LadderWindow w = {};
        w.received = count;
        double elapsed = ms_since(started) / 1000.0;
        w.achieved_mbps = elapsed > 0 ? bytes * 8.0 / elapsed / 1e6 : 0.0;
        uint32_t expected = count > 0 ? (highest - lowest + 1) : 0;
        uint32_t lost = expected > count ? expected - count : 0;
        w.loss_percent = expected > 0 ? 100.0 * lost / expected : 0.0;
        w.worst_gap_ms = worst;
        return w;
    }

    int run_ladder_probe(int port, int step_seconds, int max_steps)
    {
        emit("=== Wi-Fi auto-ladder ===");
        emit("start pyrolinkvr-netprobe --ladder --send <this-IP> on the PC now");
        emit("measuring %d s windows, up to %d steps", step_seconds, max_steps);

        int fd = socket(AF_INET, SOCK_DGRAM, 0);
        if (fd < 0) { emit("socket FAILED"); return 1; }
        int buffer = 8 << 20;
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &buffer, sizeof(buffer));
        sockaddr_in address = {};
        address.sin_family = AF_INET;
        address.sin_addr.s_addr = INADDR_ANY;
        address.sin_port = htons((uint16_t)port);
        if (bind(fd, (sockaddr *)&address, sizeof(address)) < 0)
        { emit("bind FAILED on port %d (in use?)", port); close(fd); return 1; }
        timeval timeout = { 0, 200000 };
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));

        // Wait for the flood to start: a window with traffic. Give the operator time to launch
        // the sender after tapping the button.
        LadderWindow first = {};
        bool started = false;
        for (int attempt = 0; attempt < 30; attempt++)
        {
            first = measure_window(fd, 1.0);
            if (first.received > 0) { started = true; break; }
        }
        if (!started)
        {
            emit("no traffic - start the PC sender (--ladder) and try again");
            close(fd);
            return 1;
        }

        // Control law mirrors RateController: congestion is loss > 1% or a queueing gap over
        // 20 ms; cuts are multiplicative (0.85), increases additive after a clean hold. The
        // "rate" tracked here is the achieved throughput, which is what the link actually
        // carried, so the ceiling is a measured quantity rather than the sender's cap.
        const double loss_threshold = 1.0;
        const double gap_threshold_ms = 20.0;
        const double decrease_factor = 0.85;
        const double increase_mbps = 25.0;
        const double floor_mbps = 20.0;

        double best_clean = 0.0;
        double rate = first.achieved_mbps;
        int clean_hold = 0;
        emit("");
        emit("step  achieved   loss    worst-gap  decision");

        auto congested = [loss_threshold, gap_threshold_ms](const LadderWindow &w)
        { return w.loss_percent > loss_threshold || w.worst_gap_ms > gap_threshold_ms; };

        // Record the first window.
        if (!congested(first)) { best_clean = first.achieved_mbps; clean_hold = 1; }
        emit("  1   %6.1f   %5.2f%%  %7.1f   %s",
             first.achieved_mbps, first.loss_percent, first.worst_gap_ms,
             congested(first) ? "congested" : "clean");

        int step = 1;
        for (; step < max_steps; step++)
        {
            LadderWindow w = measure_window(fd, step_seconds);
            if (w.received == 0)
            {
                emit("  %d   (sender stopped)", step + 1);
                break;
            }

            const bool bad = congested(w);
            const char *decision;
            if (bad)
            {
                rate = std::max(floor_mbps, rate * decrease_factor);
                clean_hold = 0;
                decision = "cut";
            }
            else
            {
                if (w.achieved_mbps > best_clean) best_clean = w.achieved_mbps;
                clean_hold++;
                if (clean_hold >= 3)
                {
                    rate = std::min(1000.0, rate + increase_mbps);
                    decision = "raise";
                }
                else
                {
                    decision = "hold";
                }
            }
            emit("  %d   %6.1f   %5.2f%%  %7.1f   %s",
                 step + 1, w.achieved_mbps, w.loss_percent, w.worst_gap_ms, decision);

            // Stop once the ceiling is bracketed: a clean best followed by a cut means the
            // link has been pushed past capacity and back, so the best clean rate is the answer.
            if (bad && best_clean > 0.0 && step >= 4)
                break;
        }

        emit("");
        if (best_clean > 0.0)
            emit("CEILING: %.1f Mbps clean (best sustained window without congestion)", best_clean);
        else
            emit("CEILING: not found - every window was congested; the link may be impaired");
        emit("This is the starting target for ABR; the live loop then tracks it per frame.");

        close(fd);
        return best_clean > 0.0 ? 0 : 1;
    }

} // namespace

extern "C" {

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_probe_ProbeActivity_nativeSetLogPath(JNIEnv *env, jobject, jstring path)
{
    if (!path) { g_log_path.clear(); return; }
    const char *utf = env->GetStringUTFChars(path, nullptr);
    if (utf)
    {
        g_log_path = utf;
        env->ReleaseStringUTFChars(path, utf);
    }
    log_file_append("--- native log attached ---");
}

JNIEXPORT jstring JNICALL
Java_com_pyrolinkvr_probe_ProbeActivity_nativeDecode(
    JNIEnv *env, jobject, jint width, jint height, jint frames, jint mbps, jint skip, jint clear_first, jint decode_mode)
{
    g_log.clear();
    int result = run_decode_probe(width, height, frames, mbps, skip, clear_first, decode_mode);
    g_log += result == 0 ? "\nRESULT: PASS" : "\nRESULT: FAIL";
    return env->NewStringUTF(g_log.c_str());
}

JNIEXPORT jstring JNICALL
Java_com_pyrolinkvr_probe_ProbeActivity_nativeQuadDecode(
    JNIEnv *env, jobject, jint frames, jint total_mbps, jint borrowed_cmd, jint focus_w, jint focus_h, jint prec, jint periph_w, jint periph_h)
{
    g_log.clear();
    int result = run_quad_decode_probe(frames, total_mbps, borrowed_cmd, focus_w, focus_h, prec, periph_w, periph_h);
    g_log += result == 0 ? "\nRESULT: PASS" : "\nRESULT: FAIL";
    return env->NewStringUTF(g_log.c_str());
}

JNIEXPORT jstring JNICALL
Java_com_pyrolinkvr_probe_ProbeActivity_nativeBandProbe(
    JNIEnv *env, jobject, jint width, jint height, jint mbps, jint packed_mode)
{
    g_log.clear();
    int result = run_band_probe(width, height, (uint32_t)mbps, packed_mode);
    g_log += result == 0 ? "\nRESULT: PASS" : "\nRESULT: FAIL";
    return env->NewStringUTF(g_log.c_str());
}

JNIEXPORT jstring JNICALL
Java_com_pyrolinkvr_probe_ProbeActivity_nativeNetwork(JNIEnv *env, jobject, jint port, jint seconds)
{
    g_log.clear();
    int result = run_network_probe(port, seconds);
    g_log += result == 0 ? "\nRESULT: PASS" : "\nRESULT: FAIL";
    return env->NewStringUTF(g_log.c_str());
}

JNIEXPORT jstring JNICALL
Java_com_pyrolinkvr_probe_ProbeActivity_nativeLadder(
    JNIEnv *env, jobject, jint port, jint stepSeconds, jint maxSteps)
{
    g_log.clear();
    int result = run_ladder_probe(port, stepSeconds, maxSteps);
    g_log += result == 0 ? "\nRESULT: PASS" : "\nRESULT: FAIL";
    return env->NewStringUTF(g_log.c_str());
}

JNIEXPORT jstring JNICALL
Java_com_pyrolinkvr_probe_ProbeActivity_nativeInfo(JNIEnv *env, jobject)
{
    g_log.clear();

    g_log += "PyrolinkVR probe\n";
    g_log += "pyrowave ";
    g_log += std::to_string(PYROWAVE_API_VERSION_MAJOR) + "." +
             std::to_string(PYROWAVE_API_VERSION_MINOR) + "." +
             std::to_string(PYROWAVE_API_VERSION_PATCH) + "\n";

    // Creating a device here is cheap and is the failure most likely to stop everything
    // else, so it reports once up front rather than only inside the benchmark.
    pyrowave_device device = nullptr;
    pyrowave_result result = pyrowave_create_device_by_compat2(
        0, 0, nullptr, nullptr, nullptr, VK_QUEUE_GLOBAL_PRIORITY_MEDIUM_KHR, &device);
    if (result == PYROWAVE_SUCCESS)
    {
        pyrowave_device_get_vk_device_handles(device, nullptr, &g_physical, nullptr);
        if (g_physical != VK_NULL_HANDLE)
        {
            VkPhysicalDeviceProperties props = {};
            vkGetPhysicalDeviceProperties(g_physical, &props);
            g_log += "device: ";
            g_log += props.deviceName;
            g_log += "\napi ";
            g_log += std::to_string(VK_VERSION_MAJOR(props.apiVersion)) + "." +
                     std::to_string(VK_VERSION_MINOR(props.apiVersion)) + "." +
                     std::to_string(VK_VERSION_PATCH(props.apiVersion)) + "\n";
        }
        pyrowave_device_destroy(device);
    }
    else
    {
        g_log += "device: FAILED (";
        g_log += std::to_string((int)result);
        g_log += ")\n";
    }

    return env->NewStringUTF(g_log.c_str());
}

} // extern "C"
