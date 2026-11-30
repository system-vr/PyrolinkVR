// GPU-resident encode bench for the vendored pyrowave codec.
//
// WHY THIS EXISTS: every measurement in the C# bench goes through
// pyrowave_encoder_encode_cpu_synchronous, which allocates a device image and copies
// each plane across PCIe *per frame* before calling the GPU encode. Its cost scales
// with bytes copied (~2.15 ms/MB), so it measures staging, not encoding. This harness
// uploads once and then times only pyrowave_encoder_encode_gpu_synchronous - the GPU
// resident encode path used by the streamer.
//
// WARNING: run on the machine you care about. An iGPU result is a lower bound.
//
// Not part of the vendored tree: codec/vendor is read-only and integrity-checked.

#include <windows.h>

#include <vulkan/vulkan.h>

#include <algorithm>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <vector>

#include "pyrowave.h"

// No Vulkan SDK on this workstation, so the loader is resolved at runtime.
// Only vkCreateInstance / vkGetInstanceProcAddr resolve with a null instance; the rest
// need a real VkInstance, which is why loading happens in two phases.
#define VK_FUNCS(X)                                                                        \
    X(PFN_vkEnumeratePhysicalDevices, vkEnumeratePhysicalDevices)                          \
    X(PFN_vkGetPhysicalDeviceProperties, vkGetPhysicalDeviceProperties)                    \
    X(PFN_vkGetPhysicalDeviceQueueFamilyProperties, vkGetPhysicalDeviceQueueFamilyProperties) \
    X(PFN_vkGetPhysicalDeviceMemoryProperties, vkGetPhysicalDeviceMemoryProperties)        \
    X(PFN_vkGetDeviceQueue, vkGetDeviceQueue)                                              \
    X(PFN_vkCreateCommandPool, vkCreateCommandPool)                                        \
    X(PFN_vkAllocateCommandBuffers, vkAllocateCommandBuffers)                              \
    X(PFN_vkFreeCommandBuffers, vkFreeCommandBuffers)                                      \
    X(PFN_vkBeginCommandBuffer, vkBeginCommandBuffer)                                      \
    X(PFN_vkEndCommandBuffer, vkEndCommandBuffer)                                          \
    X(PFN_vkCmdCopyBufferToImage, vkCmdCopyBufferToImage)                                  \
    X(PFN_vkCmdPipelineBarrier, vkCmdPipelineBarrier)                                      \
    X(PFN_vkQueueSubmit, vkQueueSubmit)                                                    \
    X(PFN_vkQueueWaitIdle, vkQueueWaitIdle)                                                \
    X(PFN_vkCreateImage, vkCreateImage)                                                    \
    X(PFN_vkGetImageMemoryRequirements, vkGetImageMemoryRequirements)                      \
    X(PFN_vkAllocateMemory, vkAllocateMemory)                                              \
    X(PFN_vkBindImageMemory, vkBindImageMemory)                                            \
    X(PFN_vkCreateBuffer, vkCreateBuffer)                                                  \
    X(PFN_vkDestroyBuffer, vkDestroyBuffer)                                                \
    X(PFN_vkGetBufferMemoryRequirements, vkGetBufferMemoryRequirements)                    \
    X(PFN_vkBindBufferMemory, vkBindBufferMemory)                                          \
    X(PFN_vkMapMemory, vkMapMemory)                                                        \
    X(PFN_vkUnmapMemory, vkUnmapMemory)

#define DECLARE_VK(type, name) static type p##name;
VK_FUNCS(DECLARE_VK)
#undef DECLARE_VK

static PFN_vkGetInstanceProcAddr pvkGetInstanceProcAddr;
static PFN_vkCreateInstance pvkCreateInstance;

static VkInstance g_instance = VK_NULL_HANDLE;
static VkPhysicalDevice g_phys = VK_NULL_HANDLE;
static VkDevice g_device = VK_NULL_HANDLE;
static VkQueue g_queue = VK_NULL_HANDLE;
static uint32_t g_queue_family = 0;
static VkCommandPool g_pool = VK_NULL_HANDLE;

static VkInstanceCreateInfo g_instance_create_info{};
static const char *g_instance_extensions[] = {
    "VK_KHR_get_physical_device_properties2",
    "VK_KHR_external_memory_capabilities",
};

static void load_instance_functions(VkInstance instance)
{
#define LOAD(type, name)                                                                    \
    p##name = (type)pvkGetInstanceProcAddr(instance, #name);                                \
    if (!p##name) { std::fprintf(stderr, "missing %s\n", #name); std::exit(3); }
    VK_FUNCS(LOAD)
#undef LOAD
}

static void bootstrap_vulkan()
{
    HMODULE mod = LoadLibraryA("vulkan-1.dll");
    if (!mod) { std::fprintf(stderr, "vulkan-1.dll not found\n"); std::exit(3); }

    pvkGetInstanceProcAddr = (PFN_vkGetInstanceProcAddr)GetProcAddress(mod, "vkGetInstanceProcAddr");
    if (!pvkGetInstanceProcAddr) { std::fprintf(stderr, "no vkGetInstanceProcAddr\n"); std::exit(3); }
    pvkCreateInstance = (PFN_vkCreateInstance)pvkGetInstanceProcAddr(nullptr, "vkCreateInstance");
    if (!pvkCreateInstance) { std::fprintf(stderr, "no vkCreateInstance\n"); std::exit(3); }

    static VkApplicationInfo app{ VK_STRUCTURE_TYPE_APPLICATION_INFO };
    app.apiVersion = VK_API_VERSION_1_3;
    app.pApplicationName = "pyrolinkvr-gpu-bench";

    g_instance_create_info = { VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
    g_instance_create_info.pApplicationInfo = &app;
    g_instance_create_info.enabledExtensionCount = 2;
    g_instance_create_info.ppEnabledExtensionNames = g_instance_extensions;

    VkResult ir = pvkCreateInstance(&g_instance_create_info, nullptr, &g_instance);
    if (ir != VK_SUCCESS) { std::fprintf(stderr, "vkCreateInstance failed (%d)\n", (int)ir); std::exit(3); }

    load_instance_functions(g_instance);

    uint32_t count = 0;
    pvkEnumeratePhysicalDevices(g_instance, &count, nullptr);
    if (count == 0) { std::fprintf(stderr, "No Vulkan device\n"); std::exit(3); }
    std::vector<VkPhysicalDevice> phys(count);
    pvkEnumeratePhysicalDevices(g_instance, &count, phys.data());
    g_phys = phys[0];

    VkPhysicalDeviceProperties props;
    pvkGetPhysicalDeviceProperties(g_phys, &props);
    std::printf("  GPU: %s (api %u.%u.%u)\n", props.deviceName,
                VK_VERSION_MAJOR(props.apiVersion), VK_VERSION_MINOR(props.apiVersion),
                VK_VERSION_PATCH(props.apiVersion));
}

// Take the codec's own VkDevice rather than creating one: a hand-rolled device made
// pyrowave_encoder_create fail even on the CPU-only path, because the codec's context
// needs features (and a PDF2 chain) that the public C API does not expose. by_compat2
// asks the codec to build a device it is guaranteed to accept - the same thing the
// working C# binding does.
static void attach_to_codec_device(pyrowave_device pyDevice)
{
    VkInstance inst = VK_NULL_HANDLE;
    pyrowave_device_get_vk_device_handles(pyDevice, &inst, &g_phys, &g_device);
    if (g_device == VK_NULL_HANDLE) { std::fprintf(stderr, "codec gave no VkDevice\n"); std::exit(1); }

    uint32_t families = 0;
    pvkGetPhysicalDeviceQueueFamilyProperties(g_phys, &families, nullptr);
    std::vector<VkQueueFamilyProperties> qf(families);
    pvkGetPhysicalDeviceQueueFamilyProperties(g_phys, &families, qf.data());
    g_queue_family = UINT32_MAX;
    for (uint32_t i = 0; i < families; i++)
        if (qf[i].queueFlags & VK_QUEUE_COMPUTE_BIT) { g_queue_family = i; break; }
    if (g_queue_family == UINT32_MAX) { std::fprintf(stderr, "No compute queue\n"); std::exit(3); }

    pvkGetDeviceQueue(g_device, g_queue_family, 0, &g_queue);

    VkCommandPoolCreateInfo pci{ VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO };
    pci.queueFamilyIndex = g_queue_family;
    pci.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
    VkResult pr = pvkCreateCommandPool(g_device, &pci, nullptr, &g_pool);
    if (pr != VK_SUCCESS) { std::fprintf(stderr, "vkCreateCommandPool failed (%d)\n", (int)pr); std::exit(1); }
}

// Uploads once, transitions to SHADER_READ_ONLY_OPTIMAL (what the encode path wants),
// and never touches host memory again.
static VkImage create_uploaded_image(VkFormat format, uint32_t width, uint32_t height,
                                     const uint8_t *src)
{
    size_t texelBytes = 1;
    if (format == VK_FORMAT_R8G8_UNORM) texelBytes = 2;
    else if (format == VK_FORMAT_R8G8B8A8_UNORM) texelBytes = 4;
    const size_t bytes = (size_t)width * height * texelBytes;

    VkImageCreateInfo ici{ VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO };
    ici.imageType = VK_IMAGE_TYPE_2D;
    ici.format = format;
    ici.extent = { width, height, 1 };
    ici.mipLevels = 1;
    ici.arrayLayers = 1;
    ici.samples = VK_SAMPLE_COUNT_1_BIT;
    ici.tiling = VK_IMAGE_TILING_OPTIMAL;
    ici.usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
    ici.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;

    VkImage image = VK_NULL_HANDLE;
    VkResult r = pvkCreateImage(g_device, &ici, nullptr, &image);
    if (r != VK_SUCCESS) { std::fprintf(stderr, "vkCreateImage failed (%d)\n", (int)r); std::exit(1); }

    VkMemoryRequirements req;
    pvkGetImageMemoryRequirements(g_device, image, &req);

    VkPhysicalDeviceMemoryProperties mem;
    pvkGetPhysicalDeviceMemoryProperties(g_phys, &mem);

    uint32_t devType = UINT32_MAX;
    for (uint32_t i = 0; i < mem.memoryTypeCount; i++)
        if ((req.memoryTypeBits & (1u << i)) &&
            (mem.memoryTypes[i].propertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT)) { devType = i; break; }
    if (devType == UINT32_MAX) { std::fprintf(stderr, "no device-local memory\n"); std::exit(1); }

    VkMemoryAllocateInfo mai{ VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO };
    mai.allocationSize = req.size;
    mai.memoryTypeIndex = devType;
        VkDeviceMemory imageMem = VK_NULL_HANDLE;
    if (pvkAllocateMemory(g_device, &mai, nullptr, &imageMem) != VK_SUCCESS)
    { std::fprintf(stderr, "image alloc failed\n"); std::exit(1); }
    if (pvkBindImageMemory(g_device, image, imageMem, 0) != VK_SUCCESS)
    { std::fprintf(stderr, "bind image failed\n"); std::exit(1); }

    VkBufferCreateInfo bci{ VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO };
    bci.size = bytes;
    bci.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
    bci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    VkBuffer staging = VK_NULL_HANDLE;
    if (pvkCreateBuffer(g_device, &bci, nullptr, &staging) != VK_SUCCESS)
    { std::fprintf(stderr, "staging buffer failed\n"); std::exit(1); }

    VkMemoryRequirements breq;
    pvkGetBufferMemoryRequirements(g_device, staging, &breq);
    uint32_t hostType = UINT32_MAX;
    for (uint32_t i = 0; i < mem.memoryTypeCount; i++)
        if ((breq.memoryTypeBits & (1u << i)) &&
            (mem.memoryTypes[i].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT)) { hostType = i; break; }
    if (hostType == UINT32_MAX) { std::fprintf(stderr, "no host-visible memory\n"); std::exit(1); }

    VkMemoryAllocateInfo bmai{ VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO };
    bmai.allocationSize = breq.size;
    bmai.memoryTypeIndex = hostType;
    VkDeviceMemory stagingMem = VK_NULL_HANDLE;
    if (pvkAllocateMemory(g_device, &bmai, nullptr, &stagingMem) != VK_SUCCESS)
    { std::fprintf(stderr, "staging alloc failed\n"); std::exit(1); }
    if (pvkBindBufferMemory(g_device, staging, stagingMem, 0) != VK_SUCCESS)
    { std::fprintf(stderr, "bind staging failed\n"); std::exit(1); }

    void *mapped = nullptr;
    if (pvkMapMemory(g_device, stagingMem, 0, bytes, 0, &mapped) != VK_SUCCESS)
    { std::fprintf(stderr, "map failed\n"); std::exit(1); }
    std::memcpy(mapped, src, bytes);
    pvkUnmapMemory(g_device, stagingMem);

    VkCommandBuffer cmd = VK_NULL_HANDLE;
    VkCommandBufferAllocateInfo cbai{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO };
    cbai.commandPool = g_pool;
    cbai.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    cbai.commandBufferCount = 1;
    pvkAllocateCommandBuffers(g_device, &cbai, &cmd);

    VkCommandBufferBeginInfo begin{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
    begin.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    pvkBeginCommandBuffer(cmd, &begin);

    VkImageMemoryBarrier barrier{ VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER };
    barrier.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    barrier.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    barrier.image = image;
    barrier.subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
    barrier.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    pvkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                          0, 0, nullptr, 0, nullptr, 1, &barrier);

    VkBufferImageCopy region{};
    region.imageSubresource = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1 };
    region.imageExtent = { width, height, 1 };
    pvkCmdCopyBufferToImage(cmd, staging, image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);

    VkImageMemoryBarrier toRead = barrier;
    toRead.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    toRead.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    toRead.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    toRead.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
    pvkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                          0, 0, nullptr, 0, nullptr, 1, &toRead);

    pvkEndCommandBuffer(cmd);

    VkSubmitInfo submit{ VK_STRUCTURE_TYPE_SUBMIT_INFO };
    submit.commandBufferCount = 1;
    submit.pCommandBuffers = &cmd;
    pvkQueueSubmit(g_queue, 1, &submit, VK_NULL_HANDLE);
    pvkQueueWaitIdle(g_queue);

    pvkFreeCommandBuffers(g_device, g_pool, 1, &cmd);
    pvkDestroyBuffer(g_device, staging, nullptr);
    return image;
}

static double percentile(std::vector<double> v, double p)
{
    std::sort(v.begin(), v.end());
    return v[(size_t)std::min<double>((double)v.size() - 1, v.size() * p)];
}

int main(int argc, char **argv)
{
    setvbuf(stdout, nullptr, _IONBF, 0);

    int width = 3840, height = 2160, frames = 20, warmup = 3, mbps = 500;
    bool cpuSanity = false;
    // The BGRA path converts and scales on the GPU, so the coded size can differ from the
    // source. Zero means "same as source", which is the no-downscale case.
    bool bgra = false;
    bool pipelined = false;
    bool asyncCompute = false;
    int codedWidth = 0, codedHeight = 0;
    for (int i = 1; i < argc; i++)
    {
        if (!std::strcmp(argv[i], "--width") && i + 1 < argc) width = std::atoi(argv[++i]);
        else if (!std::strcmp(argv[i], "--height") && i + 1 < argc) height = std::atoi(argv[++i]);
        else if (!std::strcmp(argv[i], "--frames") && i + 1 < argc) frames = std::atoi(argv[++i]);
        else if (!std::strcmp(argv[i], "--warmup") && i + 1 < argc) warmup = std::atoi(argv[++i]);
        else if (!std::strcmp(argv[i], "--cap-mbps") && i + 1 < argc) mbps = std::atoi(argv[++i]);
        else if (!std::strcmp(argv[i], "--cpu-sanity")) cpuSanity = true;
        else if (!std::strcmp(argv[i], "--bgra")) bgra = true;
        else if (!std::strcmp(argv[i], "--pipelined")) pipelined = true;
        else if (!std::strcmp(argv[i], "--async-compute")) asyncCompute = true;
        else if (!std::strcmp(argv[i], "--coded-width") && i + 1 < argc) codedWidth = std::atoi(argv[++i]);
        else if (!std::strcmp(argv[i], "--coded-height") && i + 1 < argc) codedHeight = std::atoi(argv[++i]);
        else if (!std::strcmp(argv[i], "--help"))
        {
            std::printf("usage: gpu-encode-bench [--width W] [--height H] [--frames N] "
                        "[--warmup N] [--cap-mbps M] [--cpu-sanity]\n"
                        "       [--bgra] [--coded-width W] [--coded-height H]\n"
                        "\n"
                        "  --bgra measures the path the streamer actually needs: an RGBA source\n"
                        "  converted to YUV and scaled on the GPU in one pass, instead of planes\n"
                        "  that were already converted. --coded-* sets the coded size, so a\n"
                        "  downscale from the source can be measured.\n");
            return 0;
        }
    }

    width &= ~1;
    height &= ~1;
    if (codedWidth <= 0) codedWidth = width;
    if (codedHeight <= 0) codedHeight = height;
    codedWidth &= ~1;
    codedHeight &= ~1;

    std::printf("pyrowave GPU-resident encode bench\n");
    if (bgra)
        std::printf("  source: %dx%d BGRA -> coded %dx%d (GPU convert + scale)\n",
                    width, height, codedWidth, codedHeight);
    else
        std::printf("  canvas: %dx%d NV12 (device-resident, uploaded once)\n", width, height);
    bootstrap_vulkan();

    // 1. Codec device first: it owns the VkDevice we must use.
    std::printf("  creating pyrowave device...\n");
    pyrowave_device pyDevice = nullptr;
    // The queue matters: pyrowave only selects AsyncCompute when the global priority is
    // above MEDIUM (pyrowave_c.cpp: "if (global_priority > MEDIUM) set_queue_type(COMPUTE)").
    // At MEDIUM the encode runs on the graphics queue, which is what upstream's own
    // bench.cpp does NOT do -- it requests CommandBuffer::Type::AsyncCompute explicitly.
    pyrowave_result devRes = pyrowave_create_device_by_compat2(
        0, 0, nullptr, nullptr, nullptr,
        asyncCompute ? VK_QUEUE_GLOBAL_PRIORITY_HIGH_KHR : VK_QUEUE_GLOBAL_PRIORITY_MEDIUM_KHR,
        &pyDevice);
    if (devRes == PYROWAVE_SUCCESS && asyncCompute)
        pyrowave_device_set_queue_type(pyDevice, VK_QUEUE_COMPUTE_BIT);
    if (devRes != PYROWAVE_SUCCESS)
    {
        std::fprintf(stderr, "pyrowave_create_device_by_compat2 failed (%d)\n", (int)devRes);
        return 1;
    }
    attach_to_codec_device(pyDevice);

    // 2. Optional sanity check: the CPU path must work on this same device.
    pyrowave_encoder_create_info encInfo{};
    encInfo.device = pyDevice;
    // The encoder is sized to what is CODED, not to the source: that is what makes the
    // scaled path a downscale rather than a same-size conversion.
    encInfo.width = codedWidth;
    encInfo.height = codedHeight;
    encInfo.chroma = PYROWAVE_CHROMA_SUBSAMPLING_420;

    if (cpuSanity)
    {
        pyrowave_encoder probe = nullptr;
        pyrowave_result pr = pyrowave_encoder_create(&encInfo, &probe);
        std::printf("  cpu-path encoder_create -> %d\n", (int)pr);
        return pr == PYROWAVE_SUCCESS ? 0 : 1;
    }

    pyrowave_encoder encoder = nullptr;
    if (pyrowave_encoder_create(&encInfo, &encoder) != PYROWAVE_SUCCESS)
    { std::fprintf(stderr, "pyrowave_encoder_create failed\n"); return 1; }
    std::printf("  encoder created\n");

    const uint32_t maxBytes = (uint32_t)((double)mbps * 1e6 / 8.0 / 90.0);
    std::printf("  rate control: %d Mbps cap -> %u bytes/frame at 90 Hz\n", mbps, maxBytes);

    // 3. Textured source, uploaded once.
    std::vector<uint8_t> luma((size_t)width * height);
    uint32_t s = 12345;
    for (auto &v : luma) { s = s * 1664525u + 1013904223u; v = (uint8_t)(s >> 24); }
    std::vector<uint8_t> chroma((size_t)width * height / 2);
    for (auto &v : chroma) { s = s * 1664525u + 1013904223u; v = (uint8_t)(s >> 24); }

    std::printf("  uploading %s once...\n", bgra ? "BGRA source" : "planes");
    VkImage lumaImage = VK_NULL_HANDLE, chromaImage = VK_NULL_HANDLE;
    if (!bgra)
    {
        lumaImage = create_uploaded_image(VK_FORMAT_R8_UNORM, width, height, luma.data());
        chromaImage = create_uploaded_image(VK_FORMAT_R8G8_UNORM, width / 2, height / 2, chroma.data());
    }

    pyrowave_gpu_buffers buffers{};
    buffers.planes[0].image = lumaImage;
    buffers.planes[0].width = width;
    buffers.planes[0].height = height;
    buffers.planes[0].image_format = VK_FORMAT_R8_UNORM;
    buffers.planes[0].view_format = VK_FORMAT_R8_UNORM;
    buffers.planes[0].aspect = VK_IMAGE_ASPECT_COLOR_BIT;
    buffers.planes[0].swizzle = VK_COMPONENT_SWIZZLE_IDENTITY;
    buffers.planes[0].layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

    // NV12 without a scaler: planes 1 and 2 are the same R8G8 image, swizzled to pick R
    // and G respectively. That is what the header prescribes.
    for (int p = 1; p <= 2; p++)
    {
        buffers.planes[p].image = chromaImage;
        buffers.planes[p].width = width / 2;
        buffers.planes[p].height = height / 2;
        buffers.planes[p].image_format = VK_FORMAT_R8G8_UNORM;
        buffers.planes[p].view_format = VK_FORMAT_R8G8_UNORM;
        buffers.planes[p].aspect = VK_IMAGE_ASPECT_COLOR_BIT;
        buffers.planes[p].swizzle = p == 1 ? VK_COMPONENT_SWIZZLE_R : VK_COMPONENT_SWIZZLE_G;
        buffers.planes[p].layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    }

    // A BGRA source, which is what the SteamVR driver actually produces. The scaled path
    // samples this directly and does the YUV conversion and the downscale in one pass, so
    // there is no CPU conversion and no second upload.
    VkImage bgraImage = VK_NULL_HANDLE;
    pyrowave_scaled_encode_info scaleInfo{};
    if (bgra)
    {
        std::vector<uint8_t> rgba((size_t)width * height * 4);
        for (size_t k = 0; k < rgba.size(); k++) { s = s * 1664525u + 1013904223u; rgba[k] = (uint8_t)(s >> 24); }
        bgraImage = create_uploaded_image(VK_FORMAT_R8G8B8A8_UNORM, width, height, rgba.data());
        scaleInfo.view.image = bgraImage;
        scaleInfo.view.width = width;
        scaleInfo.view.height = height;
        scaleInfo.view.image_format = VK_FORMAT_R8G8B8A8_UNORM;
        scaleInfo.view.view_format = VK_FORMAT_R8G8B8A8_UNORM;
        scaleInfo.view.aspect = VK_IMAGE_ASPECT_COLOR_BIT;
        scaleInfo.view.swizzle = VK_COMPONENT_SWIZZLE_IDENTITY;
        scaleInfo.view.layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        scaleInfo.input_color_space = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
        scaleInfo.output_color_space = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
        scaleInfo.intermediate_plane_format = VK_FORMAT_R8_UNORM;
        scaleInfo.ycbcr_chroma_midpoint = 0.5f;
        scaleInfo.force_linear_filtering = true;
        scaleInfo.skip_dither = false;
        scaleInfo.crop_rect = nullptr;
    }

    pyrowave_rate_control rc{};
    rc.maximum_bitstream_size = maxBytes;

    std::vector<double> times;
    int encodedBytes = 0;
    // Pipelined mode submits every frame before waiting once, which is how upstream's own
    // bench.cpp measures (10000 submits, one fence at the end, GPU timestamps around the
    // kernel). Waiting per frame instead serialises submission against execution and
    // measures the wrapper's setup plus a full drain, not the encode's throughput.
    const auto pipelineStart = std::chrono::high_resolution_clock::now();
    for (int i = 0; i < frames + warmup; i++)
    {
        auto t0 = std::chrono::high_resolution_clock::now();
        pyrowave_result er = bgra
            ? pyrowave_encoder_encode_gpu_scaled_synchronous(encoder, nullptr, nullptr, &scaleInfo, &rc)
            : pyrowave_encoder_encode_gpu_synchronous(encoder, nullptr, nullptr, &buffers, &rc);
        if (er != PYROWAVE_SUCCESS)
        {
            std::fprintf(stderr, "encode failed (%d) on frame %d\n", (int)er, i);
            return 1;
        }
        if (!pipelined) pvkQueueWaitIdle(g_queue);
        auto t1 = std::chrono::high_resolution_clock::now();

        if (i >= warmup) times.push_back(std::chrono::duration<double, std::milli>(t1 - t0).count());

        if (i == frames + warmup - 1)
        {
            size_t packets = 0;
            pyrowave_encoder_compute_num_packets(encoder, 1400, &packets);
            std::vector<pyrowave_packet> pkt(packets);
            std::vector<uint8_t> bitstream(maxBytes);
            size_t out = 0;
            pyrowave_encoder_packetize(encoder, pkt.data(), 1400, &out, bitstream.data(), bitstream.size());
            for (size_t k = 0; k < out; k++) encodedBytes += (int)pkt[k].size;
        }
    }

    if (pipelined) pvkQueueWaitIdle(g_queue);
    const double pipelineMs = std::chrono::duration<double, std::milli>(
        std::chrono::high_resolution_clock::now() - pipelineStart).count();

    const double p50 = percentile(times, 0.50);
    const double p99 = percentile(times, 0.99);

    if (pipelined)
    {
        // Sustained cost per frame with submission overlapped against execution. This is
        // the number comparable to upstream's bench.cpp, which pipelines 10000 frames.
        const double perFrame = pipelineMs / double(frames + warmup);
        std::printf("\n  GPU-resident encode, PIPELINED (submit all, wait once):\n");
        std::printf("    %.3f ms/frame sustained over %d frames (%.1f fps)\n",
                    perFrame, frames + warmup, 1000.0 / perFrame);
        std::printf("    submit-only p50 %.3f ms   p99 %.3f ms\n", p50, p99);
        std::printf("    encoded %d bytes (cap %u)\n", encodedBytes, maxBytes);
        std::printf("    at 90 Hz: %.1f%% of the 11.11 ms frame budget\n", perFrame / 11.11 * 100.0);
    }
    else
    {
        std::printf("\n  GPU-resident encode (submit + queue idle EVERY frame):\n");
        std::printf("    p50 %.3f ms   p99 %.3f ms   n=%zu\n", p50, p99, times.size());
        std::printf("    encoded %d bytes (cap %u)\n", encodedBytes, maxBytes);
        std::printf("    at 90 Hz: %.1f%% of the 11.11 ms frame budget\n", p50 / 11.11 * 100.0);
        std::printf("    NOTE: serialised. Use --pipelined for sustained throughput.\n");
    }

    pyrowave_encoder_destroy(encoder);
    pyrowave_device_destroy(pyDevice);
    return 0;
}