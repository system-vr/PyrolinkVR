// Linux V4L2 M2M stateful HEVC hardware decoder backend (Qualcomm iris_driver)
// with zero-copy DMA-BUF -> Vulkan YCbCr import for Steam Frame Hybrid mode.
#include "decode/v4l2_video_decoder.h"

#include "clock.h"
#include "log.h"
#include "presenter.h"

#if defined(__linux__) && !defined(__ANDROID__)
#include <algorithm>
#include <array>
#include <cerrno>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <fcntl.h>
#include <linux/videodev2.h>
#include <poll.h>
#include <sys/eventfd.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <unistd.h>

#ifndef V4L2_PIX_FMT_QC10C
#define V4L2_PIX_FMT_QC10C v4l2_fourcc('Q', '1', '0', 'C')
#endif
#ifndef V4L2_PIX_FMT_P010
#define V4L2_PIX_FMT_P010 v4l2_fourcc('P', '0', '1', '0')
#endif
#ifndef DRM_FORMAT_MOD_LINEAR
#define DRM_FORMAT_MOD_LINEAR 0ULL
#endif
#endif

namespace pyrolinkvr {

#if !defined(__linux__) || defined(__ANDROID__)

V4l2HevcDecoderBackend::V4l2HevcDecoderBackend() = default;
V4l2HevcDecoderBackend::~V4l2HevcDecoderBackend() = default;
bool V4l2HevcDecoderBackend::IsHardwareAvailable() { return false; }
bool V4l2HevcDecoderBackend::InitDevice(const VideoDecoderDeviceContext&, std::string& error) {
    error = "V4L2 HEVC backend is Linux-only";
    return false;
}
bool V4l2HevcDecoderBackend::CreateViewDecoder(int, const VideoDecoderViewConfig&, std::string& error) {
    error = "V4L2 HEVC backend is Linux-only";
    return false;
}
void V4l2HevcDecoderBackend::DestroyViewDecoder(int) {}
bool V4l2HevcDecoderBackend::HasAnyDecoder() const { return false; }
void V4l2HevcDecoderBackend::Shutdown(Presenter&) {}
void V4l2HevcDecoderBackend::Warmup(Presenter&, int) {}
void V4l2HevcDecoderBackend::NotifyInterFrameLoss() {}
bool V4l2HevcDecoderBackend::NeedsViewRecovery() const { return false; }
bool V4l2HevcDecoderBackend::RecoverFailedViews(std::string&) { return true; }
bool V4l2HevcDecoderBackend::PushViewBitstream(int, const uint8_t*, size_t, const PartialDecodeParams&, int& out_err_code) {
    out_err_code = -1;
    return false;
}
bool V4l2HevcDecoderBackend::RecordDecodeViews(VkCommandBuffer, Presenter&, int, int, int, bool, int& out_err_code) {
    out_err_code = -1;
    return false;
}

#else

namespace {

constexpr v4l2_buf_type kOutType = V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE;
constexpr v4l2_buf_type kCapType = V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE;

int RetryIoctl(int fd, unsigned long req, void* arg) {
    int rc = -1;
    do {
        rc = ::ioctl(fd, req, arg);
    } while (rc < 0 && errno == EINTR);
    return rc;
}

v4l2_buffer InitMplaneBuf(v4l2_buf_type type, uint32_t index, std::array<v4l2_plane, VIDEO_MAX_PLANES>& planes) {
    planes.fill({});
    v4l2_buffer b{};
    b.index = index;
    b.type = type;
    b.memory = V4L2_MEMORY_MMAP;
    b.m.planes = planes.data();
    b.length = static_cast<__u32>(planes.size());
    return b;
}

bool SupportsMplaneFormat(int fd, v4l2_buf_type type, uint32_t pixfmt) {
    for (uint32_t i = 0; i < 64; ++i) {
        v4l2_fmtdesc desc{};
        desc.index = i;
        desc.type = type;
        if (RetryIoctl(fd, VIDIOC_ENUM_FMT, &desc) < 0) return false;
        if (desc.pixelformat == pixfmt) return true;
    }
    return false;
}

bool ProbeHevcM2mDevice(int fd, bool& out_is_iris) {
    out_is_iris = false;
    v4l2_capability cap{};
    if (RetryIoctl(fd, VIDIOC_QUERYCAP, &cap) < 0) return false;
    const uint32_t flags = (cap.capabilities & V4L2_CAP_DEVICE_CAPS) ? cap.device_caps : cap.capabilities;
    if ((flags & V4L2_CAP_VIDEO_M2M_MPLANE) == 0 || (flags & V4L2_CAP_STREAMING) == 0) {
        return false;
    }
    if (!SupportsMplaneFormat(fd, kOutType, V4L2_PIX_FMT_HEVC)) {
        return false;
    }
    const char* drv = reinterpret_cast<const char*>(cap.driver);
    out_is_iris = (std::strcmp(drv, "iris_driver") == 0 || std::strstr(drv, "iris") != nullptr);
    return true;
}

std::string FindHevcV4l2DevicePath() {
    std::string fallback_path;
    for (unsigned int idx = 0; idx < 128; ++idx) {
        char path[32];
        std::snprintf(path, sizeof(path), "/dev/video%u", idx);
        const int fd = ::open(path, O_RDWR | O_NONBLOCK | O_CLOEXEC);
        if (fd < 0) continue;
        bool is_iris = false;
        const bool ok = ProbeHevcM2mDevice(fd, is_iris);
        ::close(fd);
        if (!ok) continue;
        if (is_iris) return std::string(path);
        if (fallback_path.empty()) fallback_path = path;
    }
    return fallback_path;
}

bool SupportsLinearP010(int fd) {
    if (!SupportsMplaneFormat(fd, kCapType, V4L2_PIX_FMT_P010)) return false;
    v4l2_format fmt{};
    fmt.type = kCapType;
    if (RetryIoctl(fd, VIDIOC_G_FMT, &fmt) < 0) return false;
    fmt.fmt.pix_mp.pixelformat = V4L2_PIX_FMT_P010;
    return RetryIoctl(fd, VIDIOC_TRY_FMT, &fmt) == 0 &&
           fmt.fmt.pix_mp.pixelformat == V4L2_PIX_FMT_P010 &&
           fmt.fmt.pix_mp.num_planes == 1;
}

VkFormat MapCaptureVkFormat(uint32_t pixfmt) {
    switch (pixfmt) {
        case V4L2_PIX_FMT_P010:
            return VK_FORMAT_G10X6_B10X6R10X6_2PLANE_420_UNORM_3PACK16;
        case V4L2_PIX_FMT_NV12:
            return VK_FORMAT_G8_B8R8_2PLANE_420_UNORM;
        default:
            return VK_FORMAT_UNDEFINED;
    }
}

uint32_t FindCompatibleMemoryType(VkPhysicalDevice phys, uint32_t type_bits) {
    VkPhysicalDeviceMemoryProperties props{};
    vkGetPhysicalDeviceMemoryProperties(phys, &props);
    for (uint32_t i = 0; i < props.memoryTypeCount; ++i) {
        if ((type_bits & (1u << i)) != 0) {
            return i;
        }
    }
    return UINT32_MAX;
}

} // namespace

V4l2HevcDecoderBackend::V4l2HevcDecoderBackend() = default;

V4l2HevcDecoderBackend::~V4l2HevcDecoderBackend() {
    CloseDevice();
}

bool V4l2HevcDecoderBackend::IsHardwareAvailable() {
    return !FindHevcV4l2DevicePath().empty();
}

bool V4l2HevcDecoderBackend::InitDevice(const VideoDecoderDeviceContext& ctx, std::string& error) {
    physical_ = ctx.physical;
    device_ = ctx.device;
    queue_ = ctx.queue;
    queue_family_ = ctx.queue_family;
    presenter_ = ctx.presenter;
    supports_dmabuf_ycbcr_ = ctx.supports_dmabuf_ycbcr;
    supports_foreign_queue_ = ctx.supports_foreign_queue;

    if (device_ == VK_NULL_HANDLE || physical_ == VK_NULL_HANDLE || queue_ == VK_NULL_HANDLE || !presenter_) {
        error = "V4L2 HEVC backend requires valid Vulkan device and Presenter";
        return false;
    }
    if (!supports_dmabuf_ycbcr_ || !supports_foreign_queue_) {
        error = "Vulkan device lacks Linux DMA-BUF / DRM modifier / YCbCr / FOREIGN_EXT support";
        return false;
    }
    fn_get_mem_fd_props_ = reinterpret_cast<PFN_vkGetMemoryFdPropertiesKHR>(
        vkGetDeviceProcAddr(device_, "vkGetMemoryFdPropertiesKHR"));
    if (!fn_get_mem_fd_props_) {
        error = "vkGetMemoryFdPropertiesKHR unavailable";
        return false;
    }
    device_path_ = FindHevcV4l2DevicePath();
    if (device_path_.empty()) {
        error = "No Linux V4L2 M2M HEVC hardware decoder found";
        return false;
    }
    CLOG("v4l2_hevc: initialized backend (device=%s, zero-copy DMA-BUF + YCbCr)", device_path_.c_str());
    return true;
}

bool V4l2HevcDecoderBackend::OpenFreshDevice(std::string& error) {
    if (device_path_.empty()) {
        device_path_ = FindHevcV4l2DevicePath();
    }
    if (device_path_.empty()) {
        error = "V4L2 HEVC device path unavailable";
        return false;
    }
    // Always open a fresh fd for each decoder instance (required by Qualcomm iris_driver).
    const int fd = ::open(device_path_.c_str(), O_RDWR | O_NONBLOCK | O_CLOEXEC);
    if (fd < 0) {
        error = "open(" + device_path_ + ") failed: " + std::strerror(errno);
        return false;
    }
    v4l2_event_subscription sub{};
    sub.type = V4L2_EVENT_SOURCE_CHANGE;
    if (RetryIoctl(fd, VIDIOC_SUBSCRIBE_EVENT, &sub) < 0) {
        error = std::string("VIDIOC_SUBSCRIBE_EVENT(SOURCE_CHANGE) failed: ") + std::strerror(errno);
        ::close(fd);
        return false;
    }
    const int efd = ::eventfd(0, EFD_CLOEXEC | EFD_NONBLOCK);
    if (efd < 0) {
        error = std::string("eventfd failed: ") + std::strerror(errno);
        ::close(fd);
        return false;
    }
    v4l2_fd_ = fd;
    wake_fd_ = efd;
    return true;
}

bool V4l2HevcDecoderBackend::SetupOutputQueue(uint32_t width, uint32_t height, std::string& error) {
    v4l2_format fmt{};
    fmt.type = kOutType;
    fmt.fmt.pix_mp.width = std::max<uint32_t>(64u, width);
    fmt.fmt.pix_mp.height = std::max<uint32_t>(64u, height);
    fmt.fmt.pix_mp.pixelformat = V4L2_PIX_FMT_HEVC;
    fmt.fmt.pix_mp.field = V4L2_FIELD_NONE;
    fmt.fmt.pix_mp.num_planes = 1;
    fmt.fmt.pix_mp.plane_fmt[0].sizeimage = std::max<uint32_t>(width * height, 4u * 1024u * 1024u);

    if (RetryIoctl(v4l2_fd_, VIDIOC_S_FMT, &fmt) < 0 || fmt.fmt.pix_mp.pixelformat != V4L2_PIX_FMT_HEVC) {
        error = std::string("VIDIOC_S_FMT(OUTPUT, HEVC) failed: ") + std::strerror(errno);
        return false;
    }

    v4l2_requestbuffers req{};
    req.count = kOutputBufferCount;
    req.type = kOutType;
    req.memory = V4L2_MEMORY_MMAP;
    if (RetryIoctl(v4l2_fd_, VIDIOC_REQBUFS, &req) < 0 || req.count == 0) {
        error = std::string("VIDIOC_REQBUFS(OUTPUT) failed: ") + std::strerror(errno);
        return false;
    }

    output_buffers_.resize(req.count);
    free_output_indices_.clear();
    free_output_indices_.reserve(req.count);
    for (uint32_t i = 0; i < req.count; ++i) {
        std::array<v4l2_plane, VIDEO_MAX_PLANES> planes{};
        v4l2_buffer buf = InitMplaneBuf(kOutType, i, planes);
        if (RetryIoctl(v4l2_fd_, VIDIOC_QUERYBUF, &buf) < 0) {
            error = std::string("VIDIOC_QUERYBUF(OUTPUT) failed: ") + std::strerror(errno);
            return false;
        }
        void* ptr = ::mmap(nullptr, planes[0].length, PROT_READ | PROT_WRITE, MAP_SHARED, v4l2_fd_, planes[0].m.mem_offset);
        if (ptr == MAP_FAILED) {
            error = std::string("mmap(OUTPUT) failed: ") + std::strerror(errno);
            return false;
        }
        output_buffers_[i].mapped = ptr;
        output_buffers_[i].length = planes[0].length;
        free_output_indices_.push_back(i);
    }

    // HEVC on Qualcomm iris_driver requires streaming OUTPUT only until the first IDR triggers
    // V4L2_EVENT_SOURCE_CHANGE; starting a placeholder CAPTURE queue early stalls sequence init.
    v4l2_buf_type out_t = kOutType;
    if (RetryIoctl(v4l2_fd_, VIDIOC_STREAMON, &out_t) < 0) {
        error = std::string("VIDIOC_STREAMON(OUTPUT) failed: ") + std::strerror(errno);
        return false;
    }
    output_streaming_ = true;
    return true;
}

bool V4l2HevcDecoderBackend::CreateYcbcrSampler() {
    DestroyYcbcrSampler();
    if (capture_vk_fmt_ == VK_FORMAT_UNDEFINED) return false;

    // Query whether the linear DRM format modifier supports linear YCbCr filtering on Turnip.
    bool allow_linear = false;
    VkDrmFormatModifierPropertiesListEXT mod_list{VK_STRUCTURE_TYPE_DRM_FORMAT_MODIFIER_PROPERTIES_LIST_EXT};
    VkFormatProperties2 fp2{VK_STRUCTURE_TYPE_FORMAT_PROPERTIES_2};
    fp2.pNext = &mod_list;
    vkGetPhysicalDeviceFormatProperties2(physical_, capture_vk_fmt_, &fp2);
    if (mod_list.drmFormatModifierCount > 0) {
        std::vector<VkDrmFormatModifierPropertiesEXT> mods(mod_list.drmFormatModifierCount);
        mod_list.pDrmFormatModifierProperties = mods.data();
        vkGetPhysicalDeviceFormatProperties2(physical_, capture_vk_fmt_, &fp2);
        for (const auto& m : mods) {
            if (m.drmFormatModifier == DRM_FORMAT_MOD_LINEAR) {
                allow_linear = (m.drmFormatModifierTilingFeatures &
                                VK_FORMAT_FEATURE_SAMPLED_IMAGE_YCBCR_CONVERSION_LINEAR_FILTER_BIT) != 0;
                break;
            }
        }
    }
    const VkFilter filter = allow_linear ? VK_FILTER_LINEAR : VK_FILTER_NEAREST;

    VkSamplerYcbcrConversionCreateInfo yci{VK_STRUCTURE_TYPE_SAMPLER_YCBCR_CONVERSION_CREATE_INFO};
    yci.format = capture_vk_fmt_;
    yci.ycbcrModel = VK_SAMPLER_YCBCR_MODEL_CONVERSION_YCBCR_709;
    yci.ycbcrRange = VK_SAMPLER_YCBCR_RANGE_ITU_FULL;
    yci.components = {
        VK_COMPONENT_SWIZZLE_IDENTITY,
        VK_COMPONENT_SWIZZLE_IDENTITY,
        VK_COMPONENT_SWIZZLE_IDENTITY,
        VK_COMPONENT_SWIZZLE_IDENTITY,
    };
    yci.xChromaOffset = VK_CHROMA_LOCATION_COSITED_EVEN;
    yci.yChromaOffset = VK_CHROMA_LOCATION_COSITED_EVEN;
    yci.chromaFilter = filter;
    yci.forceExplicitReconstruction = VK_FALSE;

    if (vkCreateSamplerYcbcrConversion(device_, &yci, nullptr, &ycbcr_conversion_) != VK_SUCCESS) {
        CLOG("v4l2_hevc: vkCreateSamplerYcbcrConversion failed (fmt=%d)", (int)capture_vk_fmt_);
        return false;
    }

    VkSamplerYcbcrConversionInfo conv_info{VK_STRUCTURE_TYPE_SAMPLER_YCBCR_CONVERSION_INFO};
    conv_info.conversion = ycbcr_conversion_;

    VkSamplerCreateInfo sci{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
    sci.pNext = &conv_info;
    sci.magFilter = filter;
    sci.minFilter = filter;
    sci.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
    sci.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.maxAnisotropy = 1.0f;
    sci.maxLod = 0.0f;
    if (vkCreateSampler(device_, &sci, nullptr, &ycbcr_sampler_) != VK_SUCCESS) {
        DestroyYcbcrSampler();
        return false;
    }
    format_key_ = (static_cast<uint64_t>(capture_pixfmt_) << 32) |
                  (static_cast<uint64_t>(capture_w_) << 16) |
                  static_cast<uint64_t>(capture_h_);
    return true;
}

void V4l2HevcDecoderBackend::DestroyYcbcrSampler() {
    if (device_ == VK_NULL_HANDLE) return;
    if (ycbcr_sampler_ != VK_NULL_HANDLE) {
        vkDestroySampler(device_, ycbcr_sampler_, nullptr);
        ycbcr_sampler_ = VK_NULL_HANDLE;
    }
    if (ycbcr_conversion_ != VK_NULL_HANDLE) {
        vkDestroySamplerYcbcrConversion(device_, ycbcr_conversion_, nullptr);
        ycbcr_conversion_ = VK_NULL_HANDLE;
    }
    format_key_ = 0;
}

bool V4l2HevcDecoderBackend::ImportCaptureBuffer(uint32_t index, size_t plane_length) {
    v4l2_exportbuffer exp{};
    exp.type = kCapType;
    exp.index = index;
    exp.plane = 0;
    exp.flags = O_CLOEXEC;
    if (RetryIoctl(v4l2_fd_, VIDIOC_EXPBUF, &exp) < 0 || exp.fd < 0) {
        CLOG("v4l2_hevc: VIDIOC_EXPBUF(%u) failed: %s", index, std::strerror(errno));
        return false;
    }
    int dma_fd = exp.fd;

    const VkDeviceSize chroma_offset = static_cast<VkDeviceSize>(capture_stride_) * capture_h_;
    if (chroma_offset == 0 || chroma_offset >= plane_length) {
        CLOG("v4l2_hevc: invalid CAPTURE plane size (%zu) vs stride=%u h=%u",
             plane_length, capture_stride_, capture_h_);
        ::close(dma_fd);
        return false;
    }

    // Per Vulkan spec (VUID-VkImageDrmFormatModifierExplicitCreateInfoEXT-size-02267),
    // each VkSubresourceLayout::size MUST be 0 for explicit DRM modifier imports.
    VkSubresourceLayout plane_layouts[2]{};
    plane_layouts[0].offset = 0;
    plane_layouts[0].size = 0;
    plane_layouts[0].rowPitch = capture_stride_;
    plane_layouts[1].offset = chroma_offset;
    plane_layouts[1].size = 0;
    plane_layouts[1].rowPitch = capture_stride_;

    VkImageDrmFormatModifierExplicitCreateInfoEXT drm_ci{
        VK_STRUCTURE_TYPE_IMAGE_DRM_FORMAT_MODIFIER_EXPLICIT_CREATE_INFO_EXT};
    drm_ci.drmFormatModifier = DRM_FORMAT_MOD_LINEAR;
    drm_ci.drmFormatModifierPlaneCount = 2;
    drm_ci.pPlaneLayouts = plane_layouts;

    VkExternalMemoryImageCreateInfo ext_ci{VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO};
    ext_ci.pNext = &drm_ci;
    ext_ci.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT;

    VkImageCreateInfo ici{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    ici.pNext = &ext_ci;
    ici.imageType = VK_IMAGE_TYPE_2D;
    ici.format = capture_vk_fmt_;
    ici.extent = {capture_w_, capture_h_, 1};
    ici.mipLevels = 1;
    ici.arrayLayers = 1;
    ici.samples = VK_SAMPLE_COUNT_1_BIT;
    ici.tiling = VK_IMAGE_TILING_DRM_FORMAT_MODIFIER_EXT;
    ici.usage = VK_IMAGE_USAGE_SAMPLED_BIT;
    ici.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;

    VkImage img = VK_NULL_HANDLE;
    if (vkCreateImage(device_, &ici, nullptr, &img) != VK_SUCCESS) {
        CLOG("v4l2_hevc: vkCreateImage(DRM_FORMAT_MOD_LINEAR) failed");
        ::close(dma_fd);
        return false;
    }

    VkImageMemoryRequirementsInfo2 mr_info{VK_STRUCTURE_TYPE_IMAGE_MEMORY_REQUIREMENTS_INFO_2};
    mr_info.image = img;
    VkMemoryDedicatedRequirements ded_req{VK_STRUCTURE_TYPE_MEMORY_DEDICATED_REQUIREMENTS};
    VkMemoryRequirements2 mem_req{VK_STRUCTURE_TYPE_MEMORY_REQUIREMENTS_2};
    mem_req.pNext = &ded_req;
    vkGetImageMemoryRequirements2(device_, &mr_info, &mem_req);

    VkMemoryFdPropertiesKHR fd_props{VK_STRUCTURE_TYPE_MEMORY_FD_PROPERTIES_KHR};
    if (fn_get_mem_fd_props_(device_, VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT, dma_fd, &fd_props) != VK_SUCCESS) {
        vkDestroyImage(device_, img, nullptr);
        ::close(dma_fd);
        return false;
    }

    const uint32_t mem_bits = mem_req.memoryRequirements.memoryTypeBits & fd_props.memoryTypeBits;
    const uint32_t mem_idx = FindCompatibleMemoryType(physical_, mem_bits);
    if (mem_idx == UINT32_MAX) {
        CLOG("v4l2_hevc: no compatible memory type for DMA-BUF (bits=0x%x)", mem_bits);
        vkDestroyImage(device_, img, nullptr);
        ::close(dma_fd);
        return false;
    }

    VkMemoryDedicatedAllocateInfo ded_ai{VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO};
    ded_ai.image = img;

    VkImportMemoryFdInfoKHR imp_fd{VK_STRUCTURE_TYPE_IMPORT_MEMORY_FD_INFO_KHR};
    imp_fd.pNext = (ded_req.prefersDedicatedAllocation || ded_req.requiresDedicatedAllocation) ? &ded_ai : nullptr;
    imp_fd.handleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT;
    imp_fd.fd = dma_fd;

    VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    mai.pNext = &imp_fd;
    mai.allocationSize = mem_req.memoryRequirements.size;
    mai.memoryTypeIndex = mem_idx;

    VkDeviceMemory mem = VK_NULL_HANDLE;
    if (vkAllocateMemory(device_, &mai, nullptr, &mem) != VK_SUCCESS) {
        CLOG("v4l2_hevc: vkAllocateMemory(IMPORT_DMA_BUF) failed");
        vkDestroyImage(device_, img, nullptr);
        ::close(dma_fd);
        return false;
    }
    // Ownership of dma_fd transferred to Vulkan on vkAllocateMemory success.

    if (vkBindImageMemory(device_, img, mem, 0) != VK_SUCCESS) {
        vkDestroyImage(device_, img, nullptr);
        vkFreeMemory(device_, mem, nullptr);
        return false;
    }

    VkSamplerYcbcrConversionInfo conv_info{VK_STRUCTURE_TYPE_SAMPLER_YCBCR_CONVERSION_INFO};
    conv_info.conversion = ycbcr_conversion_;

    VkImageViewCreateInfo ivci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
    ivci.pNext = &conv_info;
    ivci.image = img;
    ivci.viewType = VK_IMAGE_VIEW_TYPE_2D;
    ivci.format = capture_vk_fmt_;
    ivci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};

    VkImageView view = VK_NULL_HANDLE;
    if (vkCreateImageView(device_, &ivci, nullptr, &view) != VK_SUCCESS) {
        vkDestroyImage(device_, img, nullptr);
        vkFreeMemory(device_, mem, nullptr);
        return false;
    }

    auto& cb = capture_buffers_[index];
    cb.plane_length = plane_length;
    cb.memory = mem;
    cb.image = img;
    cb.view = view;
    cb.pin_count = 0;
    cb.queued_to_v4l2 = false;
    return true;
}

bool V4l2HevcDecoderBackend::TransitionCaptureBuffersToForeign() {
    if (capture_buffers_.empty()) return true;

    VkCommandPoolCreateInfo cpci{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    cpci.flags = VK_COMMAND_POOL_CREATE_TRANSIENT_BIT;
    cpci.queueFamilyIndex = queue_family_;
    VkCommandPool pool = VK_NULL_HANDLE;
    if (vkCreateCommandPool(device_, &cpci, nullptr, &pool) != VK_SUCCESS) return false;

    VkCommandBufferAllocateInfo cbai{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
    cbai.commandPool = pool;
    cbai.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    cbai.commandBufferCount = 1;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    if (vkAllocateCommandBuffers(device_, &cbai, &cmd) != VK_SUCCESS) {
        vkDestroyCommandPool(device_, pool, nullptr);
        return false;
    }

    VkFenceCreateInfo fci{VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    VkFence fence = VK_NULL_HANDLE;
    if (vkCreateFence(device_, &fci, nullptr, &fence) != VK_SUCCESS) {
        vkDestroyCommandPool(device_, pool, nullptr);
        return false;
    }

    VkCommandBufferBeginInfo bi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    bi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    vkBeginCommandBuffer(cmd, &bi);

    // Step 1: transition UNDEFINED -> GENERAL on queue_family_ first, then Step 2: release
    // GENERAL -> GENERAL to VK_QUEUE_FAMILY_FOREIGN_EXT so Presenter's per-frame acquire
    // (GENERAL -> GENERAL, FOREIGN_EXT -> queue_family_) matches oldLayout/newLayout strictly.
    std::vector<VkImageMemoryBarrier> layout_barriers;
    std::vector<VkImageMemoryBarrier> release_barriers;
    layout_barriers.reserve(capture_buffers_.size());
    release_barriers.reserve(capture_buffers_.size());
    for (const auto& cb : capture_buffers_) {
        VkImageMemoryBarrier lb{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        lb.srcAccessMask = 0;
        lb.dstAccessMask = 0;
        lb.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        lb.newLayout = VK_IMAGE_LAYOUT_GENERAL;
        lb.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        lb.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        lb.image = cb.image;
        lb.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        layout_barriers.push_back(lb);

        VkImageMemoryBarrier rb = lb;
        rb.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
        rb.newLayout = VK_IMAGE_LAYOUT_GENERAL;
        rb.srcQueueFamilyIndex = queue_family_;
        rb.dstQueueFamilyIndex = VK_QUEUE_FAMILY_FOREIGN_EXT;
        release_barriers.push_back(rb);
    }
    vkCmdPipelineBarrier(cmd,
                         VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                         VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
                         0, 0, nullptr, 0, nullptr,
                         static_cast<uint32_t>(layout_barriers.size()), layout_barriers.data());
    vkCmdPipelineBarrier(cmd,
                         VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                         VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
                         0, 0, nullptr, 0, nullptr,
                         static_cast<uint32_t>(release_barriers.size()), release_barriers.data());
    vkEndCommandBuffer(cmd);

    VkSubmitInfo si{VK_STRUCTURE_TYPE_SUBMIT_INFO};
    si.commandBufferCount = 1;
    si.pCommandBuffers = &cmd;
    VkResult qr = VK_SUCCESS;
    {
        presenter_->LockQueue();
        qr = vkQueueSubmit(queue_, 1, &si, fence);
        presenter_->UnlockQueue();
    }
    bool ok = (qr == VK_SUCCESS) && (vkWaitForFences(device_, 1, &fence, VK_TRUE, 2'000'000'000ULL) == VK_SUCCESS);
    vkDestroyFence(device_, fence, nullptr);
    vkDestroyCommandPool(device_, pool, nullptr);
    return ok;
}

bool V4l2HevcDecoderBackend::QueueCaptureBufferLocked(uint32_t index) {
    if (index >= capture_buffers_.size() || v4l2_fd_ < 0) return false;
    auto& cb = capture_buffers_[index];
    if (cb.queued_to_v4l2 || cb.pin_count > 0) return true;

    std::array<v4l2_plane, VIDEO_MAX_PLANES> planes{};
    v4l2_buffer buf = InitMplaneBuf(kCapType, index, planes);
    buf.length = 1;
    planes[0].bytesused = 0;
    planes[0].length = static_cast<__u32>(cb.plane_length);
    if (RetryIoctl(v4l2_fd_, VIDIOC_QBUF, &buf) < 0) {
        CLOG("v4l2_hevc: VIDIOC_QBUF(CAPTURE %u) failed: %s", index, std::strerror(errno));
        return false;
    }
    cb.queued_to_v4l2 = true;
    return true;
}

bool V4l2HevcDecoderBackend::SetupCaptureQueue() {
    v4l2_format fmt{};
    fmt.type = kCapType;
    if (RetryIoctl(v4l2_fd_, VIDIOC_G_FMT, &fmt) < 0) {
        CLOG("v4l2_hevc: VIDIOC_G_FMT(CAPTURE) failed: %s", std::strerror(errno));
        return false;
    }

    const uint32_t cur_fmt = fmt.fmt.pix_mp.pixelformat;
    const bool is_ten_bit = (cur_fmt == V4L2_PIX_FMT_P010 || cur_fmt == V4L2_PIX_FMT_QC10C);
    const uint32_t wanted = (is_ten_bit && SupportsLinearP010(v4l2_fd_)) ? V4L2_PIX_FMT_P010 : V4L2_PIX_FMT_NV12;
    if (cur_fmt != wanted) {
        fmt.fmt.pix_mp.pixelformat = wanted;
        fmt.fmt.pix_mp.plane_fmt[0] = {};
        if (RetryIoctl(v4l2_fd_, VIDIOC_S_FMT, &fmt) < 0 || fmt.fmt.pix_mp.pixelformat != wanted) {
            CLOG("v4l2_hevc: VIDIOC_S_FMT(CAPTURE, 0x%x) failed: %s", wanted, std::strerror(errno));
            return false;
        }
    }

    capture_w_ = fmt.fmt.pix_mp.width;
    capture_h_ = fmt.fmt.pix_mp.height;
    capture_pixfmt_ = fmt.fmt.pix_mp.pixelformat;
    capture_stride_ = fmt.fmt.pix_mp.plane_fmt[0].bytesperline;
    capture_vk_fmt_ = MapCaptureVkFormat(capture_pixfmt_);
    if (capture_vk_fmt_ == VK_FORMAT_UNDEFINED || fmt.fmt.pix_mp.num_planes != 1 || capture_stride_ == 0) {
        CLOG("v4l2_hevc: unsupported CAPTURE geometry (fmt=0x%x planes=%u stride=%u)",
             capture_pixfmt_, fmt.fmt.pix_mp.num_planes, capture_stride_);
        return false;
    }

    active_w_ = (requested_w_ > 0 && requested_w_ <= capture_w_) ? requested_w_ : capture_w_;
    active_h_ = (requested_h_ > 0 && requested_h_ <= capture_h_) ? requested_h_ : capture_h_;
    v4l2_selection sel{};
    sel.type = kCapType;
    sel.target = V4L2_SEL_TGT_COMPOSE;
    if (RetryIoctl(v4l2_fd_, VIDIOC_G_SELECTION, &sel) == 0 &&
        sel.r.width >= 64 && sel.r.height >= 64 &&
        sel.r.width <= capture_w_ && sel.r.height <= capture_h_) {
        active_w_ = sel.r.width;
        active_h_ = sel.r.height;
    }

    if (!CreateYcbcrSampler()) return false;

    uint32_t desired_bufs = kCaptureBufferCount;
    v4l2_control min_ctrl{};
    min_ctrl.id = V4L2_CID_MIN_BUFFERS_FOR_CAPTURE;
    if (RetryIoctl(v4l2_fd_, VIDIOC_G_CTRL, &min_ctrl) == 0 && min_ctrl.value > 0) {
        desired_bufs = std::clamp<uint32_t>(static_cast<uint32_t>(min_ctrl.value) + 4u, 8u, 14u);
    }

    v4l2_requestbuffers req{};
    req.count = desired_bufs;
    req.type = kCapType;
    req.memory = V4L2_MEMORY_MMAP;
    if (RetryIoctl(v4l2_fd_, VIDIOC_REQBUFS, &req) < 0 || req.count == 0) {
        CLOG("v4l2_hevc: VIDIOC_REQBUFS(CAPTURE %u) failed: %s", desired_bufs, std::strerror(errno));
        DestroyYcbcrSampler();
        return false;
    }

    {
        std::lock_guard<std::mutex> lk(capture_mu_);
        capture_buffers_.assign(req.count, CaptureBuffer{});
        ready_capture_index_ = -1;
        ready_capture_pts_us_ = 0;
        recycle_capture_queue_.clear();
        for (int s = 0; s < kMaxPlaneSlots; ++s) pinned_capture_[s] = -1;
        last_presented_slot_ = -1;
    }

    for (uint32_t i = 0; i < req.count; ++i) {
        std::array<v4l2_plane, VIDEO_MAX_PLANES> planes{};
        v4l2_buffer buf = InitMplaneBuf(kCapType, i, planes);
        if (RetryIoctl(v4l2_fd_, VIDIOC_QUERYBUF, &buf) < 0 ||
            !ImportCaptureBuffer(i, planes[0].length)) {
            TeardownCaptureQueue();
            return false;
        }
    }

    if (!TransitionCaptureBuffersToForeign()) {
        TeardownCaptureQueue();
        return false;
    }

    bool queue_ok = true;
    {
        std::lock_guard<std::mutex> lk(capture_mu_);
        for (uint32_t i = 0; i < capture_buffers_.size(); ++i) {
            if (!QueueCaptureBufferLocked(i)) {
                queue_ok = false;
                break;
            }
        }
    }
    if (!queue_ok) {
        TeardownCaptureQueue();
        return false;
    }

    v4l2_buf_type cap_t = kCapType;
    if (RetryIoctl(v4l2_fd_, VIDIOC_STREAMON, &cap_t) < 0) {
        CLOG("v4l2_hevc: VIDIOC_STREAMON(CAPTURE) failed: %s", std::strerror(errno));
        TeardownCaptureQueue();
        return false;
    }
    capture_streaming_ = true;
    CLOG("v4l2_hevc: CAPTURE ready (%ux%u active=%ux%u fmt=%s stride=%u bufs=%zu)",
         capture_w_, capture_h_, active_w_, active_h_,
         capture_pixfmt_ == V4L2_PIX_FMT_P010 ? "P010-10b" : "NV12-8b",
         capture_stride_, capture_buffers_.size());
    return true;
}

void V4l2HevcDecoderBackend::TeardownCaptureQueue() {
    if (capture_streaming_ && v4l2_fd_ >= 0) {
        v4l2_buf_type cap_t = kCapType;
        RetryIoctl(v4l2_fd_, VIDIOC_STREAMOFF, &cap_t);
        capture_streaming_ = false;
    }
    // Destroy Vulkan image views & images before destroying VkSampler / VkSamplerYcbcrConversion.
    {
        std::lock_guard<std::mutex> lk(capture_mu_);
        for (auto& cb : capture_buffers_) {
            if (device_ != VK_NULL_HANDLE) {
                if (cb.view != VK_NULL_HANDLE) vkDestroyImageView(device_, cb.view, nullptr);
                if (cb.image != VK_NULL_HANDLE) vkDestroyImage(device_, cb.image, nullptr);
                if (cb.memory != VK_NULL_HANDLE) vkFreeMemory(device_, cb.memory, nullptr);
            }
        }
        capture_buffers_.clear();
        ready_capture_index_ = -1;
        ready_capture_pts_us_ = 0;
        recycle_capture_queue_.clear();
        for (int s = 0; s < kMaxPlaneSlots; ++s) pinned_capture_[s] = -1;
        last_presented_slot_ = -1;
    }
    DestroyYcbcrSampler();
    capture_vk_fmt_ = VK_FORMAT_UNDEFINED;
    if (v4l2_fd_ >= 0) {
        v4l2_requestbuffers req{};
        req.count = 0;
        req.type = kCapType;
        req.memory = V4L2_MEMORY_MMAP;
        RetryIoctl(v4l2_fd_, VIDIOC_REQBUFS, &req);
    }
}

void V4l2HevcDecoderBackend::TeardownOutputQueue() {
    if (output_streaming_ && v4l2_fd_ >= 0) {
        v4l2_buf_type out_t = kOutType;
        RetryIoctl(v4l2_fd_, VIDIOC_STREAMOFF, &out_t);
        output_streaming_ = false;
    }
    for (auto& ob : output_buffers_) {
        if (ob.mapped && ob.mapped != MAP_FAILED) {
            ::munmap(ob.mapped, ob.length);
        }
    }
    output_buffers_.clear();
    {
        std::lock_guard<std::mutex> lk(input_mu_);
        free_output_indices_.clear();
        pending_inputs_.clear();
        queued_output_count_ = 0;
    }
    if (v4l2_fd_ >= 0) {
        v4l2_requestbuffers req{};
        req.count = 0;
        req.type = kOutType;
        req.memory = V4L2_MEMORY_MMAP;
        RetryIoctl(v4l2_fd_, VIDIOC_REQBUFS, &req);
    }
}

void V4l2HevcDecoderBackend::CloseDevice() {
    stop_worker_.store(true, std::memory_order_release);
    WakeWorker();
    if (worker_.joinable()) {
        worker_.join();
    }
    if (presenter_) {
        presenter_->WaitForDecodePending();
        presenter_->ClearDirectAhbBindings();
    }
    TeardownCaptureQueue();
    TeardownOutputQueue();
    if (wake_fd_ >= 0) {
        ::close(wake_fd_);
        wake_fd_ = -1;
    }
    if (v4l2_fd_ >= 0) {
        ::close(v4l2_fd_);
        v4l2_fd_ = -1;
    }
    stop_worker_.store(false, std::memory_order_release);
    device_error_.store(false, std::memory_order_release);
    capture_reconfigure_pending_ = false;
}

bool V4l2HevcDecoderBackend::CreateViewDecoder(int view_idx, const VideoDecoderViewConfig& cfg, std::string& error) {
    if (view_idx != 0) {
        return true;
    }
    DestroyViewDecoder(0);
    last_cfg_ = cfg;
    requested_w_ = cfg.width;
    requested_h_ = cfg.height;
    target_fps_ = cfg.target_fps > 1.0f ? cfg.target_fps : 90.0f;
    awaiting_idr_ = true;
    awaiting_idr_drops_ = 0;
    frames_decoded_ = 0;
    logged_first_bind_ = false;
    next_pts_us_ = 0;
    expected_pts_us_ = 0;
    {
        std::lock_guard<std::mutex> lk(pts_mu_);
        pts_timing_.Reset();
    }

    if (!OpenFreshDevice(error)) {
        CloseDevice();
        return false;
    }
    if (!SetupOutputQueue(cfg.width, cfg.height, error)) {
        CloseDevice();
        return false;
    }
    stop_worker_.store(false, std::memory_order_release);
    device_error_.store(false, std::memory_order_release);
    worker_ = std::thread(&V4l2HevcDecoderBackend::WorkerLoop, this);
    CLOG("v4l2_hevc: armed view 0 (%s %ux%u, awaiting IDR for SOURCE_CHANGE)",
         device_path_.c_str(), cfg.width, cfg.height);
    return true;
}

void V4l2HevcDecoderBackend::DestroyViewDecoder(int view_idx) {
    if (view_idx != 0) return;
    CloseDevice();
}

bool V4l2HevcDecoderBackend::HasAnyDecoder() const {
    return v4l2_fd_ >= 0;
}

void V4l2HevcDecoderBackend::Shutdown(Presenter& presenter) {
    presenter.DrainDecodeFencesForShutdown();
    CloseDevice();
    recovery_tracker_.Reset();
    last_cfg_ = {};
}

void V4l2HevcDecoderBackend::Warmup(Presenter&, int) {}

void V4l2HevcDecoderBackend::NotifyInterFrameLoss() {
    awaiting_idr_ = true;
    awaiting_idr_drops_ = 0;
}

bool V4l2HevcDecoderBackend::NeedsViewRecovery() const {
    if (last_cfg_.width == 0 || last_cfg_.height == 0) {
        return false;
    }
    if (v4l2_fd_ >= 0 && !device_error_.load(std::memory_order_acquire)) {
        return false;
    }
    return recovery_tracker_.CanBeginRecovery(SteadyNowMs());
}

bool V4l2HevcDecoderBackend::RecoverFailedViews(std::string& error) {
    if (v4l2_fd_ >= 0 && !device_error_.load(std::memory_order_acquire)) {
        return true;
    }
    if (last_cfg_.width == 0 || last_cfg_.height == 0 ||
        !recovery_tracker_.TryBeginRecovery(SteadyNowMs())) {
        error = "V4L2 view 0 recovery throttled or unconfigured";
        return false;
    }
    const VideoDecoderViewConfig saved_cfg = last_cfg_;
    const MediaCodecErrorRecoveryTracker saved_tracker = recovery_tracker_;
    CLOG("v4l2_hevc: view 0 device error — synced V4L2 reopen for clean IDR recovery (%d/%d in 60s)",
         saved_tracker.recoveries_in_window,
         MediaCodecErrorRecoveryTracker::kMaxRecoveriesPerWindow);
    const bool ok = CreateViewDecoder(0, saved_cfg, error);
    recovery_tracker_ = saved_tracker;
    if (!ok) {
        CLOG("v4l2_hevc: view 0 synced recovery reopen failed: %s", error.c_str());
    }
    return ok;
}

void V4l2HevcDecoderBackend::WakeWorker() {
    if (wake_fd_ < 0) return;
    uint64_t v = 1;
    ssize_t rc = -1;
    do {
        rc = ::write(wake_fd_, &v, sizeof(v));
    } while (rc < 0 && errno == EINTR);
}

void V4l2HevcDecoderBackend::RecycleCaptureBuffers() {
    bool do_reconfigure = false;
    {
        std::lock_guard<std::mutex> lk(capture_mu_);
        while (!recycle_capture_queue_.empty()) {
            const uint32_t idx = recycle_capture_queue_.front();
            recycle_capture_queue_.pop_front();
            if (idx < capture_buffers_.size() && capture_buffers_[idx].pin_count == 0) {
                QueueCaptureBufferLocked(idx);
            }
        }
        if (capture_reconfigure_pending_) {
            bool any_pinned = false;
            for (const auto& cb : capture_buffers_) {
                if (cb.pin_count > 0) { any_pinned = true; break; }
            }
            if (!any_pinned) {
                capture_reconfigure_pending_ = false;
                do_reconfigure = true;
            }
        }
    }
    if (do_reconfigure) {
        // Do not destroy VkImageViews / immutable VkSampler from WorkerLoop while Presenter
        // may still hold DirectAhb bindings on the render thread; normal resizes go through
        // DecodeWorker::RequestResizeAndWait() -> CreateViewDecoder(0).
        CLOG("v4l2_hevc: mid-stream SOURCE_CHANGE deferred to synced decoder recreate");
        device_error_.store(true, std::memory_order_release);
        capture_cv_.notify_all();
    }
}

void V4l2HevcDecoderBackend::ReclaimOutputBuffers() {
    bool reclaimed = false;
    while (true) {
        std::array<v4l2_plane, VIDEO_MAX_PLANES> planes{};
        v4l2_buffer buf = InitMplaneBuf(kOutType, 0, planes);
        if (RetryIoctl(v4l2_fd_, VIDIOC_DQBUF, &buf) < 0) {
            if (errno == EAGAIN) break;
            CLOG("v4l2_hevc: VIDIOC_DQBUF(OUTPUT) failed: %s", std::strerror(errno));
            device_error_.store(true, std::memory_order_release);
            break;
        }
        {
            std::lock_guard<std::mutex> lk(input_mu_);
            if (queued_output_count_ > 0) --queued_output_count_;
            free_output_indices_.push_back(buf.index);
            reclaimed = true;
        }
    }
    if (reclaimed) {
        input_cv_.notify_all();
    }
}

void V4l2HevcDecoderBackend::HandleEvents() {
    while (true) {
        v4l2_event ev{};
        if (RetryIoctl(v4l2_fd_, VIDIOC_DQEVENT, &ev) < 0) {
            if (errno == EAGAIN || errno == ENOENT) return;
            CLOG("v4l2_hevc: VIDIOC_DQEVENT failed: %s", std::strerror(errno));
            device_error_.store(true, std::memory_order_release);
            return;
        }
        if (ev.type == V4L2_EVENT_SOURCE_CHANGE &&
            (ev.u.src_change.changes & V4L2_EVENT_SRC_CH_RESOLUTION) != 0) {
            bool had_capture = false;
            {
                std::lock_guard<std::mutex> lk(capture_mu_);
                had_capture = !capture_buffers_.empty();
            }
            if (had_capture) {
                // Presenter already holds DirectAhb pipeline/descriptor references to the active
                // CAPTURE queue; never destroy VkSampler/VkImageView concurrently on WorkerLoop.
                CLOG("v4l2_hevc: unexpected mid-stream SOURCE_CHANGE; requesting synced recreate");
                device_error_.store(true, std::memory_order_release);
                capture_cv_.notify_all();
                return;
            }
            if (!SetupCaptureQueue()) {
                device_error_.store(true, std::memory_order_release);
                capture_cv_.notify_all();
                return;
            }
        }
    }
}

void V4l2HevcDecoderBackend::DrainCapture() {
    while (capture_streaming_) {
        std::array<v4l2_plane, VIDEO_MAX_PLANES> planes{};
        v4l2_buffer buf = InitMplaneBuf(kCapType, 0, planes);
        if (RetryIoctl(v4l2_fd_, VIDIOC_DQBUF, &buf) < 0) {
            if (errno == EAGAIN || errno == EPIPE) return;
            CLOG("v4l2_hevc: VIDIOC_DQBUF(CAPTURE) failed: %s", std::strerror(errno));
            device_error_.store(true, std::memory_order_release);
            capture_cv_.notify_all();
            return;
        }
        const uint32_t idx = buf.index;
        const int64_t pts_us = static_cast<int64_t>(buf.timestamp.tv_sec) * 1'000'000LL +
                               static_cast<int64_t>(buf.timestamp.tv_usec);

        if ((buf.flags & V4L2_BUF_FLAG_ERROR) != 0 || idx >= capture_buffers_.size()) {
            std::lock_guard<std::mutex> lk(capture_mu_);
            if (idx < capture_buffers_.size()) {
                capture_buffers_[idx].queued_to_v4l2 = false;
                QueueCaptureBufferLocked(idx);
            }
            continue;
        }

        if (pts_us > 0 && presenter_) {
            double hw_ms = 0.0;
            bool found = false;
            {
                std::lock_guard<std::mutex> plk(pts_mu_);
                found = pts_timing_.LookupDecodeMs(pts_us, SteadyNowNs(), hw_ms);
            }
            if (found) {
                presenter_->ReportExternalDecodeMs(hw_ms);
            }
        }

        {
            std::lock_guard<std::mutex> lk(capture_mu_);
            capture_buffers_[idx].queued_to_v4l2 = false;
            if (ready_capture_index_ >= 0 && ready_capture_index_ != static_cast<int>(idx)) {
                const uint32_t stale = static_cast<uint32_t>(ready_capture_index_);
                if (stale < capture_buffers_.size() && capture_buffers_[stale].pin_count == 0) {
                    QueueCaptureBufferLocked(stale);
                }
            }
            ready_capture_index_ = static_cast<int>(idx);
            ready_capture_pts_us_ = pts_us;
        }
        capture_cv_.notify_all();
    }
}

void V4l2HevcDecoderBackend::SubmitQueuedInputs() {
    while (true) {
        QueuedInput qi{};
        {
            std::lock_guard<std::mutex> lk(input_mu_);
            if (pending_inputs_.empty()) return;
            qi = pending_inputs_.front();
            pending_inputs_.pop_front();
        }
        if (qi.buf_index >= output_buffers_.size()) continue;

        std::array<v4l2_plane, VIDEO_MAX_PLANES> planes{};
        v4l2_buffer buf = InitMplaneBuf(kOutType, qi.buf_index, planes);
        buf.length = 1;
        planes[0].bytesused = static_cast<__u32>(qi.bytes_used);
        planes[0].length = static_cast<__u32>(output_buffers_[qi.buf_index].length);
        buf.flags = V4L2_BUF_FLAG_TIMESTAMP_COPY;
        buf.timestamp.tv_sec = static_cast<time_t>(qi.pts_us / 1'000'000LL);
        buf.timestamp.tv_usec = static_cast<suseconds_t>(qi.pts_us % 1'000'000LL);
        if (RetryIoctl(v4l2_fd_, VIDIOC_QBUF, &buf) < 0) {
            CLOG("v4l2_hevc: VIDIOC_QBUF(OUTPUT %u) failed: %s", qi.buf_index, std::strerror(errno));
            device_error_.store(true, std::memory_order_release);
            capture_cv_.notify_all();
            return;
        }
        std::lock_guard<std::mutex> lk(input_mu_);
        ++queued_output_count_;
    }
}

void V4l2HevcDecoderBackend::WorkerLoop() {
    while (!stop_worker_.load(std::memory_order_acquire) &&
           !device_error_.load(std::memory_order_acquire)) {
        RecycleCaptureBuffers();
        HandleEvents();
        if (capture_streaming_) DrainCapture();
        ReclaimOutputBuffers();
        SubmitQueuedInputs();
        if (stop_worker_.load(std::memory_order_acquire) ||
            device_error_.load(std::memory_order_acquire)) {
            break;
        }

        short v4l2_events = POLLPRI;
        if (capture_streaming_) v4l2_events |= POLLIN;
        {
            std::lock_guard<std::mutex> lk(input_mu_);
            if (queued_output_count_ > 0) v4l2_events |= POLLOUT;
        }

        pollfd pfds[2]{};
        pfds[0].fd = v4l2_fd_;
        pfds[0].events = v4l2_events;
        pfds[1].fd = wake_fd_;
        pfds[1].events = POLLIN;

        int rc = -1;
        do {
            rc = ::poll(pfds, 2, 250);
        } while (rc < 0 && errno == EINTR);
        if (rc < 0) {
            device_error_.store(true, std::memory_order_release);
            capture_cv_.notify_all();
            break;
        }
        if ((pfds[1].revents & POLLIN) != 0) {
            uint64_t tmp = 0;
            while (::read(wake_fd_, &tmp, sizeof(tmp)) < 0 && errno == EINTR) {}
        }
        if ((pfds[0].revents & (POLLHUP | POLLNVAL | POLLERR)) != 0) {
            CLOG("v4l2_hevc: poll error revents=0x%x", (unsigned)pfds[0].revents);
            device_error_.store(true, std::memory_order_release);
            capture_cv_.notify_all();
            break;
        }
    }
}

bool V4l2HevcDecoderBackend::PushViewBitstream(int view_idx, const uint8_t* data, size_t len,
                                               const PartialDecodeParams& partial, int& out_err_code) {
    (void)partial;
    out_err_code = 0;
    if (view_idx != 0 || !data || len == 0) {
        out_err_code = -1;
        return false;
    }
    if (v4l2_fd_ < 0 || device_error_.load(std::memory_order_acquire)) {
        // Never tear down Vulkan Direct-AHB pipelines/samplers/VkImageViews inline while
        // the OpenXR render thread is active; DecodeWorker will pause the render thread
        // via RequestResizeAndWait() and call RecoverFailedViews().
        out_err_code = -12;
        return false;
    }
    if (awaiting_idr_) {
        if (!IsBitstreamKeyframe(VideoCodecId::Hevc, data, len)) {
            ++awaiting_idr_drops_;
            if (awaiting_idr_drops_ == 15 || (awaiting_idr_drops_ % 60) == 0) {
                CLOG("v4l2: view 0 still awaiting IDR (%d P-frames dropped)", awaiting_idr_drops_);
            }
            out_err_code = -10;
            return false;
        }
        awaiting_idr_ = false;
        awaiting_idr_drops_ = 0;
    }

    uint32_t out_idx = UINT32_MAX;
    {
        const int wait_ms = ComputeMediaCodecInputWaitMs(target_fps_);
        std::unique_lock<std::mutex> lk(input_mu_);
        if (free_output_indices_.empty()) {
            input_cv_.wait_for(lk, std::chrono::milliseconds(wait_ms), [&]() {
                return !free_output_indices_.empty() ||
                       stop_worker_.load(std::memory_order_acquire) ||
                       device_error_.load(std::memory_order_acquire);
            });
        }
        if (free_output_indices_.empty() || device_error_.load(std::memory_order_acquire)) {
            out_err_code = -13;
            return false;
        }
        out_idx = free_output_indices_.back();
        free_output_indices_.pop_back();
    }

    if (out_idx >= output_buffers_.size() || len > output_buffers_[out_idx].length) {
        std::lock_guard<std::mutex> lk(input_mu_);
        free_output_indices_.push_back(out_idx);
        out_err_code = -2;
        return false;
    }

    std::memcpy(output_buffers_[out_idx].mapped, data, len);
    next_pts_us_ += 11111;
    expected_pts_us_ = next_pts_us_;
    {
        std::lock_guard<std::mutex> plk(pts_mu_);
        pts_timing_.RecordPush(expected_pts_us_, SteadyNowNs());
    }
    {
        std::lock_guard<std::mutex> lk(input_mu_);
        pending_inputs_.push_back({out_idx, len, expected_pts_us_});
    }
    WakeWorker();
    return true;
}

void V4l2HevcDecoderBackend::ReleasePinnedSlot(int slot_idx) {
    // Caller holds capture_mu_.
    const int old_idx = pinned_capture_[slot_idx];
    if (old_idx >= 0 && old_idx < static_cast<int>(capture_buffers_.size())) {
        auto& cb = capture_buffers_[old_idx];
        if (cb.pin_count > 0) --cb.pin_count;
        if (cb.pin_count == 0) {
            recycle_capture_queue_.push_back(static_cast<uint32_t>(old_idx));
        }
    }
    pinned_capture_[slot_idx] = -1;
}

bool V4l2HevcDecoderBackend::RecordDecodeViews(VkCommandBuffer /*cmd*/, Presenter& presenter,
                                               int plane_slot, int start_view, int view_count,
                                               bool log_first, int& out_err_code) {
    out_err_code = 0;
    if (start_view != 0 || view_count <= 0 || v4l2_fd_ < 0 ||
        device_error_.load(std::memory_order_acquire)) {
        out_err_code = -2;
        return false;
    }

    const int slot_idx = plane_slot % kMaxPlaneSlots;
    const int wait_ms = ComputeMediaCodecFrameWaitMs(target_fps_, frames_decoded_ == 0);
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(wait_ms);

    int chosen_idx = -1;
    bool reused_fallback = false;
    {
        std::unique_lock<std::mutex> lk(capture_mu_);
        capture_cv_.wait_until(lk, deadline, [&]() {
            if (stop_worker_.load(std::memory_order_acquire) ||
                device_error_.load(std::memory_order_acquire)) {
                return true;
            }
            return ready_capture_index_ >= 0 &&
                   IsAhbTimestampCurrent(ready_capture_pts_us_ * 1000LL, expected_pts_us_);
        });
        if (device_error_.load(std::memory_order_acquire)) {
            out_err_code = -12;
            return false;
        }
        if (ready_capture_index_ >= 0 &&
            ready_capture_index_ < static_cast<int>(capture_buffers_.size())) {
            chosen_idx = ready_capture_index_;
            ready_capture_index_ = -1;
        } else if (last_presented_slot_ >= 0 && pinned_capture_[last_presented_slot_] >= 0) {
            chosen_idx = pinned_capture_[last_presented_slot_];
            reused_fallback = true;
        }
    }

    if (chosen_idx < 0) {
        out_err_code = -21;
        return false;
    }

    // Ensure prior draw & decode targeting slot_idx completed (including Presenter's FOREIGN_EXT
    // release barrier) before recycling the previous CAPTURE buffer back to Iris.
    presenter.WaitForPlaneSlotDecode(slot_idx);
    const uint64_t prior_draw_seq = presenter.LastDrawSeqForSlot(slot_idx);
    if (prior_draw_seq > 0) {
        presenter.WaitForPlaneSlotDraw(prior_draw_seq);
    }

    VkImage chosen_image = VK_NULL_HANDLE;
    VkImageView chosen_view = VK_NULL_HANDLE;
    bool need_wake = false;
    {
        std::lock_guard<std::mutex> lk(capture_mu_);
        if (chosen_idx >= static_cast<int>(capture_buffers_.size())) {
            out_err_code = -25;
            return false;
        }
        if (pinned_capture_[slot_idx] != chosen_idx) {
            ReleasePinnedSlot(slot_idx);
            ++capture_buffers_[chosen_idx].pin_count;
            pinned_capture_[slot_idx] = chosen_idx;
            need_wake = !recycle_capture_queue_.empty();
        }
        chosen_image = capture_buffers_[chosen_idx].image;
        chosen_view = capture_buffers_[chosen_idx].view;
        last_presented_slot_ = slot_idx;
    }
    if (need_wake) WakeWorker();

    if (chosen_image == VK_NULL_HANDLE || chosen_view == VK_NULL_HANDLE ||
        ycbcr_sampler_ == VK_NULL_HANDLE) {
        out_err_code = -26;
        return false;
    }

    if (!presenter.ConfigureDirectAhbPipeline(format_key_, ycbcr_sampler_)) {
        out_err_code = -27;
        return false;
    }
    presenter.BindDirectAhbSlot(slot_idx, chosen_view,
                                active_w_, active_h_, capture_w_, capture_h_,
                                chosen_image, /*use_general_layout=*/true);
    ++frames_decoded_;
    if (log_first || !logged_first_bind_) {
        logged_first_bind_ = true;
        CLOG("v4l2_hevc: first zero-copy DMA-BUF->Eye bind view 0 (active=%ux%u cap=%ux%u fallback=%d dec=%.2fms)",
             active_w_, active_h_, capture_w_, capture_h_, reused_fallback ? 1 : 0,
             presenter.gpu_decode_latency_ms());
    }
    return true;
}

#endif

} // namespace pyrolinkvr
