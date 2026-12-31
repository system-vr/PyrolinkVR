#include "vortex_renderer.h"
#include "log.h"

#include <algorithm>
#include <cstring>

namespace pyrolinkvr {
namespace {

#include "shaders/spv_data.inc"

VkShaderModule MakeShaderModule(VkDevice device, const uint32_t* code, size_t size) {
    VkShaderModuleCreateInfo ci{VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO};
    ci.codeSize = size;
    ci.pCode = code;
    VkShaderModule mod = VK_NULL_HANDLE;
    if (vkCreateShaderModule(device, &ci, nullptr, &mod) != VK_SUCCESS) return VK_NULL_HANDLE;
    return mod;
}

uint32_t FindMemoryType(VkPhysicalDevice phys, uint32_t type_bits, VkMemoryPropertyFlags props) {
    VkPhysicalDeviceMemoryProperties mp{};
    vkGetPhysicalDeviceMemoryProperties(phys, &mp);
    for (uint32_t i = 0; i < mp.memoryTypeCount; i++) {
        if ((type_bits & (1u << i)) && (mp.memoryTypes[i].propertyFlags & props) == props) {
            return i;
        }
    }
    return UINT32_MAX;
}

} // namespace

bool VortexRenderer::Init(VkPhysicalDevice physical, VkDevice device, uint32_t queue_family,
                          VkQueue queue, VkFormat swapchain_format, bool use_foveation_fdm,
                          std::string& error) {
    Shutdown();
    physical_ = physical;
    device_ = device;
    queue_family_ = queue_family;
    queue_ = queue;
    format_ = swapchain_format;
    use_foveation_fdm_ = use_foveation_fdm;
    logged_offscreen_w_ = 0;
    logged_offscreen_h_ = 0;

    if (!CreateRenderPasses(error)) { Shutdown(); return false; }
    if (!CreatePipelines(error)) { Shutdown(); return false; }
    if (!CreatePanelResources(error)) { Shutdown(); return false; }

    VkCommandPoolCreateInfo pci{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    pci.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
    pci.queueFamilyIndex = queue_family_;
    if (vkCreateCommandPool(device_, &pci, nullptr, &cmd_pool_) != VK_SUCCESS) {
        error = "vortex: vkCreateCommandPool failed";
        Shutdown();
        return false;
    }

    VkCommandBufferAllocateInfo cbi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
    cbi.commandPool = cmd_pool_;
    cbi.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    cbi.commandBufferCount = kSlots;
    if (vkAllocateCommandBuffers(device_, &cbi, cmd_buffers_) != VK_SUCCESS) {
        error = "vortex: vkAllocateCommandBuffers failed";
        Shutdown();
        return false;
    }

    VkFenceCreateInfo fci{VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
    for (int i = 0; i < kSlots; i++) {
        if (vkCreateFence(device_, &fci, nullptr, &fences_[i]) != VK_SUCCESS) {
            error = "vortex: vkCreateFence failed";
            Shutdown();
            return false;
        }
    }

    ready_ = true;
    CLOG("vortex: 3D bridge renderer ready (fmt=%d, max_dim=%u, panel=%ux%u mips=%u)",
         (int)format_, (unsigned)kMaxOffscreenDim,
         (unsigned)kPanelWidth, (unsigned)kPanelHeight, (unsigned)panel_mip_levels_);
    return true;
}

void VortexRenderer::WaitIdle() {
    if (device_ == VK_NULL_HANDLE) return;
    for (int i = 0; i < kSlots; i++) {
        if (in_flight_[i] && fences_[i] != VK_NULL_HANDLE) {
            vkWaitForFences(device_, 1, &fences_[i], VK_TRUE, 1000000000ULL);
            vkResetFences(device_, 1, &fences_[i]);
            in_flight_[i] = false;
        }
    }
}

void VortexRenderer::DestroyOffscreenTarget(OffscreenTarget& t) {
    if (t.framebuffer != VK_NULL_HANDLE) { vkDestroyFramebuffer(device_, t.framebuffer, nullptr); t.framebuffer = VK_NULL_HANDLE; }
    if (t.view != VK_NULL_HANDLE) { vkDestroyImageView(device_, t.view, nullptr); t.view = VK_NULL_HANDLE; }
    if (t.image != VK_NULL_HANDLE) { vkDestroyImage(device_, t.image, nullptr); t.image = VK_NULL_HANDLE; }
    if (t.memory != VK_NULL_HANDLE) { vkFreeMemory(device_, t.memory, nullptr); t.memory = VK_NULL_HANDLE; }
    t.width = 0;
    t.height = 0;
}

void VortexRenderer::Shutdown(bool device_wide_idle) {
    if (device_ == VK_NULL_HANDLE) return;
    ready_ = false;
    recording_ = false;
    if (device_wide_idle) vkDeviceWaitIdle(device_);
    slot_ = 0;
    logged_offscreen_w_ = 0;
    logged_offscreen_h_ = 0;
    {
        std::lock_guard<std::mutex> lk(panel_mutex_);
        if (!panel_cpu_.empty()) {
            panel_dirty_ = true;
            panel_quad_dirty_ = true;
        }
    }
    for (auto& kv : targets_) {
        if (kv.second.framebuffer != VK_NULL_HANDLE) vkDestroyFramebuffer(device_, kv.second.framebuffer, nullptr);
        if (kv.second.fdm_view != VK_NULL_HANDLE) vkDestroyImageView(device_, kv.second.fdm_view, nullptr);
        if (kv.second.view != VK_NULL_HANDLE) vkDestroyImageView(device_, kv.second.view, nullptr);
    }
    targets_.clear();
    for (auto& kv : quad_targets_) {
        if (kv.second.framebuffer != VK_NULL_HANDLE) vkDestroyFramebuffer(device_, kv.second.framebuffer, nullptr);
        if (kv.second.view != VK_NULL_HANDLE) vkDestroyImageView(device_, kv.second.view, nullptr);
    }
    quad_targets_.clear();
    for (int s = 0; s < kSlots; s++) {
        for (int e = 0; e < 2; e++) {
            DestroyOffscreenTarget(offscreen_[s][e]);
            offscreen_[s][e].descriptor_set = VK_NULL_HANDLE;
        }
    }
    for (int i = 0; i < kSlots; i++) {
        if (fences_[i] != VK_NULL_HANDLE) { vkDestroyFence(device_, fences_[i], nullptr); fences_[i] = VK_NULL_HANDLE; }
        in_flight_[i] = false;
        cmd_buffers_[i] = VK_NULL_HANDLE;
    }
    if (cmd_pool_ != VK_NULL_HANDLE) { vkDestroyCommandPool(device_, cmd_pool_, nullptr); cmd_pool_ = VK_NULL_HANDLE; }
    if (panel_staging_ != VK_NULL_HANDLE) { vkDestroyBuffer(device_, panel_staging_, nullptr); panel_staging_ = VK_NULL_HANDLE; }
    if (panel_staging_mem_ != VK_NULL_HANDLE) { vkFreeMemory(device_, panel_staging_mem_, nullptr); panel_staging_mem_ = VK_NULL_HANDLE; }
    panel_staging_mapped_ = nullptr;
    if (panel_sampler_ != VK_NULL_HANDLE) { vkDestroySampler(device_, panel_sampler_, nullptr); panel_sampler_ = VK_NULL_HANDLE; }
    if (panel_view_ != VK_NULL_HANDLE) { vkDestroyImageView(device_, panel_view_, nullptr); panel_view_ = VK_NULL_HANDLE; }
    if (panel_image_ != VK_NULL_HANDLE) { vkDestroyImage(device_, panel_image_, nullptr); panel_image_ = VK_NULL_HANDLE; }
    if (panel_memory_ != VK_NULL_HANDLE) { vkFreeMemory(device_, panel_memory_, nullptr); panel_memory_ = VK_NULL_HANDLE; }
    panel_descriptor_set_ = VK_NULL_HANDLE;
    panel_layout_ = VK_IMAGE_LAYOUT_UNDEFINED;
    panel_mip_levels_ = 1;
    panel_uploaded_ = false;
    panel_staging_valid_ = false;
    panel_image_stale_ = false;
    if (quad_ui_pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, quad_ui_pipeline_, nullptr); quad_ui_pipeline_ = VK_NULL_HANDLE; }
    if (ui_pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, ui_pipeline_, nullptr); ui_pipeline_ = VK_NULL_HANDLE; }
    if (ui_pipeline_layout_ != VK_NULL_HANDLE) { vkDestroyPipelineLayout(device_, ui_pipeline_layout_, nullptr); ui_pipeline_layout_ = VK_NULL_HANDLE; }
    if (quad_copy_pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, quad_copy_pipeline_, nullptr); quad_copy_pipeline_ = VK_NULL_HANDLE; }
    if (copy_pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, copy_pipeline_, nullptr); copy_pipeline_ = VK_NULL_HANDLE; }
    if (copy_pipeline_layout_ != VK_NULL_HANDLE) { vkDestroyPipelineLayout(device_, copy_pipeline_layout_, nullptr); copy_pipeline_layout_ = VK_NULL_HANDLE; }
    if (descriptor_pool_ != VK_NULL_HANDLE) { vkDestroyDescriptorPool(device_, descriptor_pool_, nullptr); descriptor_pool_ = VK_NULL_HANDLE; }
    if (descriptor_layout_ != VK_NULL_HANDLE) { vkDestroyDescriptorSetLayout(device_, descriptor_layout_, nullptr); descriptor_layout_ = VK_NULL_HANDLE; }
    if (sampler_ != VK_NULL_HANDLE) { vkDestroySampler(device_, sampler_, nullptr); sampler_ = VK_NULL_HANDLE; }
    if (pipeline_ != VK_NULL_HANDLE) { vkDestroyPipeline(device_, pipeline_, nullptr); pipeline_ = VK_NULL_HANDLE; }
    if (pipeline_layout_ != VK_NULL_HANDLE) { vkDestroyPipelineLayout(device_, pipeline_layout_, nullptr); pipeline_layout_ = VK_NULL_HANDLE; }
    if (quad_render_pass_ != VK_NULL_HANDLE) { vkDestroyRenderPass(device_, quad_render_pass_, nullptr); quad_render_pass_ = VK_NULL_HANDLE; }
    if (render_pass_ != VK_NULL_HANDLE) { vkDestroyRenderPass(device_, render_pass_, nullptr); render_pass_ = VK_NULL_HANDLE; }
    if (offscreen_render_pass_ != VK_NULL_HANDLE) { vkDestroyRenderPass(device_, offscreen_render_pass_, nullptr); offscreen_render_pass_ = VK_NULL_HANDLE; }
    device_ = VK_NULL_HANDLE;
    physical_ = VK_NULL_HANDLE;
    queue_ = VK_NULL_HANDLE;
}

bool VortexRenderer::CreateRenderPasses(std::string& error) {
    // 1) Low-resolution offscreen render pass for the procedural tunnel shader -> SHADER_READ_ONLY_OPTIMAL.
    VkAttachmentDescription off_att{};
    off_att.format = format_;
    off_att.samples = VK_SAMPLE_COUNT_1_BIT;
    off_att.loadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    off_att.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    off_att.stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    off_att.stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    off_att.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    off_att.finalLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

    VkAttachmentReference off_ref{0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkSubpassDescription off_sub{};
    off_sub.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS;
    off_sub.colorAttachmentCount = 1;
    off_sub.pColorAttachments = &off_ref;

    VkSubpassDependency off_deps[2]{};
    off_deps[0].srcSubpass = VK_SUBPASS_EXTERNAL;
    off_deps[0].dstSubpass = 0;
    off_deps[0].srcStageMask = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT;
    off_deps[0].srcAccessMask = VK_ACCESS_SHADER_READ_BIT;
    off_deps[0].dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    off_deps[0].dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;

    off_deps[1].srcSubpass = 0;
    off_deps[1].dstSubpass = VK_SUBPASS_EXTERNAL;
    off_deps[1].srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    off_deps[1].srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
    off_deps[1].dstStageMask = VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT;
    off_deps[1].dstAccessMask = VK_ACCESS_SHADER_READ_BIT;

    VkRenderPassCreateInfo off_rci{VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO};
    off_rci.attachmentCount = 1;
    off_rci.pAttachments = &off_att;
    off_rci.subpassCount = 1;
    off_rci.pSubpasses = &off_sub;
    off_rci.dependencyCount = 2;
    off_rci.pDependencies = off_deps;
    if (vkCreateRenderPass(device_, &off_rci, nullptr, &offscreen_render_pass_) != VK_SUCCESS) {
        error = "vortex: offscreen vkCreateRenderPass failed";
        return false;
    }

    // 2) Full-resolution swapchain render pass (with optional OpenXR FDM) for fast bilinear copy onto eye_image.
    VkAttachmentDescription atts[2]{};
    atts[0].format = format_;
    atts[0].samples = VK_SAMPLE_COUNT_1_BIT;
    atts[0].loadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    atts[0].storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    atts[0].stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    atts[0].stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    atts[0].initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    atts[0].finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;

    atts[1].format = VK_FORMAT_R8G8_UNORM;
    atts[1].samples = VK_SAMPLE_COUNT_1_BIT;
    atts[1].loadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    atts[1].storeOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    atts[1].stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    atts[1].stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    atts[1].initialLayout = VK_IMAGE_LAYOUT_FRAGMENT_DENSITY_MAP_OPTIMAL_EXT;
    atts[1].finalLayout = VK_IMAGE_LAYOUT_FRAGMENT_DENSITY_MAP_OPTIMAL_EXT;

    VkAttachmentReference ref{0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkSubpassDescription subpass{};
    subpass.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS;
    subpass.colorAttachmentCount = 1;
    subpass.pColorAttachments = &ref;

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

    VkRenderPassCreateInfo rci{VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO};
    rci.pNext = use_foveation_fdm_ ? &fdm_info : nullptr;
    rci.attachmentCount = use_foveation_fdm_ ? 2u : 1u;
    rci.pAttachments = atts;
    rci.subpassCount = 1;
    rci.pSubpasses = &subpass;
    rci.dependencyCount = 1;
    rci.pDependencies = &dep;
    if (vkCreateRenderPass(device_, &rci, nullptr, &render_pass_) != VK_SUCCESS) {
        error = "vortex: vkCreateRenderPass failed";
        return false;
    }

    // 3) Dedicated non-FDM render pass for OpenXR XrCompositionLayerQuad swapchain images.
    VkAttachmentDescription qatt{};
    qatt.format = format_;
    qatt.samples = VK_SAMPLE_COUNT_1_BIT;
    qatt.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR;
    qatt.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    qatt.stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    qatt.stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    qatt.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    qatt.finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
    VkRenderPassCreateInfo qrci{VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO};
    qrci.attachmentCount = 1u;
    qrci.pAttachments = &qatt;
    qrci.subpassCount = 1u;
    qrci.pSubpasses = &subpass;
    qrci.dependencyCount = 1u;
    qrci.pDependencies = &dep;
    if (vkCreateRenderPass(device_, &qrci, nullptr, &quad_render_pass_) != VK_SUCCESS) {
        error = "vortex: quad vkCreateRenderPass failed";
        return false;
    }
    return true;
}

bool VortexRenderer::CreatePipelines(std::string& error) {
    // --- Vortex procedural tunnel pipeline (renders into offscreen_render_pass_) ---
    VkPushConstantRange pr{};
    pr.stageFlags = VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT;
    pr.offset = 0;
    pr.size = sizeof(PushConstants);

    VkPipelineLayoutCreateInfo plci{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    plci.pushConstantRangeCount = 1;
    plci.pPushConstantRanges = &pr;
    if (vkCreatePipelineLayout(device_, &plci, nullptr, &pipeline_layout_) != VK_SUCCESS) {
        error = "vortex: vkCreatePipelineLayout failed";
        return false;
    }

    VkShaderModule vert = MakeShaderModule(device_, kVortexVertSpv, kVortexVertSpvSize);
    VkShaderModule frag = MakeShaderModule(device_, kVortexFragSpv, kVortexFragSpvSize);
    if (vert == VK_NULL_HANDLE || frag == VK_NULL_HANDLE) {
        if (vert != VK_NULL_HANDLE) vkDestroyShaderModule(device_, vert, nullptr);
        if (frag != VK_NULL_HANDLE) vkDestroyShaderModule(device_, frag, nullptr);
        error = "vortex: shader module create failed";
        return false;
    }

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
    blend.blendEnable = VK_FALSE;
    VkPipelineColorBlendStateCreateInfo cbci{VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO};
    cbci.attachmentCount = 1;
    cbci.pAttachments = &blend;

    const VkDynamicState dynamic[] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR};
    VkPipelineDynamicStateCreateInfo dsci{VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO};
    dsci.dynamicStateCount = 2;
    dsci.pDynamicStates = dynamic;

    VkPipelineShaderStageCreateInfo stages[2]{};
    stages[0].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    stages[0].stage = VK_SHADER_STAGE_VERTEX_BIT;
    stages[0].module = vert;
    stages[0].pName = "main";
    stages[1].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    stages[1].stage = VK_SHADER_STAGE_FRAGMENT_BIT;
    stages[1].module = frag;
    stages[1].pName = "main";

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
    gpci.renderPass = offscreen_render_pass_;
    gpci.subpass = 0;

    VkResult res = vkCreateGraphicsPipelines(device_, VK_NULL_HANDLE, 1, &gpci, nullptr, &pipeline_);
    vkDestroyShaderModule(device_, vert, nullptr);
    vkDestroyShaderModule(device_, frag, nullptr);
    if (res != VK_SUCCESS) {
        error = "vortex: vkCreateGraphicsPipelines failed (" + std::to_string((int)res) + ")";
        return false;
    }

    // --- Fast bilinear upscale copy pipeline (renders into eye swapchain render_pass_) ---
    VkSamplerCreateInfo sci{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
    sci.magFilter = VK_FILTER_LINEAR;
    sci.minFilter = VK_FILTER_LINEAR;
    sci.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST;
    sci.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    sci.maxLod = 0.0f;
    if (vkCreateSampler(device_, &sci, nullptr, &sampler_) != VK_SUCCESS) {
        error = "vortex: vkCreateSampler failed";
        return false;
    }

    VkDescriptorSetLayoutBinding binding{};
    binding.binding = 0;
    binding.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    binding.descriptorCount = 1;
    binding.stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT;
    VkDescriptorSetLayoutCreateInfo dlci{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
    dlci.bindingCount = 1;
    dlci.pBindings = &binding;
    if (vkCreateDescriptorSetLayout(device_, &dlci, nullptr, &descriptor_layout_) != VK_SUCCESS) {
        error = "vortex: vkCreateDescriptorSetLayout failed";
        return false;
    }

    constexpr uint32_t kTotalSets = kSlots * 2 + 1;
    VkDescriptorPoolSize pool_size{VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, kTotalSets};
    VkDescriptorPoolCreateInfo dpci{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};
    dpci.maxSets = kTotalSets;
    dpci.poolSizeCount = 1;
    dpci.pPoolSizes = &pool_size;
    if (vkCreateDescriptorPool(device_, &dpci, nullptr, &descriptor_pool_) != VK_SUCCESS) {
        error = "vortex: vkCreateDescriptorPool failed";
        return false;
    }

    VkDescriptorSetLayout set_layouts[kTotalSets] = {
        descriptor_layout_, descriptor_layout_, descriptor_layout_, descriptor_layout_, descriptor_layout_
    };
    VkDescriptorSet alloc_sets[kTotalSets]{};
    VkDescriptorSetAllocateInfo dsai{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
    dsai.descriptorPool = descriptor_pool_;
    dsai.descriptorSetCount = kTotalSets;
    dsai.pSetLayouts = set_layouts;
    if (vkAllocateDescriptorSets(device_, &dsai, alloc_sets) != VK_SUCCESS) {
        error = "vortex: vkAllocateDescriptorSets failed";
        return false;
    }
    for (int s = 0; s < kSlots; s++) {
        for (int e = 0; e < 2; e++) {
            offscreen_[s][e].descriptor_set = alloc_sets[s * 2 + e];
        }
    }
    panel_descriptor_set_ = alloc_sets[kSlots * 2];

    VkPipelineLayoutCreateInfo cplci{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    cplci.setLayoutCount = 1;
    cplci.pSetLayouts = &descriptor_layout_;
    if (vkCreatePipelineLayout(device_, &cplci, nullptr, &copy_pipeline_layout_) != VK_SUCCESS) {
        error = "vortex: copy vkCreatePipelineLayout failed";
        return false;
    }

    VkShaderModule copy_vert = MakeShaderModule(device_, kVortexCopyVertSpv, kVortexCopyVertSpvSize);
    VkShaderModule copy_frag = MakeShaderModule(device_, kVortexCopyFragSpv, kVortexCopyFragSpvSize);
    if (copy_vert == VK_NULL_HANDLE || copy_frag == VK_NULL_HANDLE) {
        if (copy_vert != VK_NULL_HANDLE) vkDestroyShaderModule(device_, copy_vert, nullptr);
        if (copy_frag != VK_NULL_HANDLE) vkDestroyShaderModule(device_, copy_frag, nullptr);
        error = "vortex: copy shader module create failed";
        return false;
    }

    stages[0].module = copy_vert;
    stages[1].module = copy_frag;
    gpci.layout = copy_pipeline_layout_;
    gpci.renderPass = render_pass_;
    res = vkCreateGraphicsPipelines(device_, VK_NULL_HANDLE, 1, &gpci, nullptr, &copy_pipeline_);
    if (res == VK_SUCCESS && quad_render_pass_ != VK_NULL_HANDLE) {
        gpci.renderPass = quad_render_pass_;
        res = vkCreateGraphicsPipelines(device_, VK_NULL_HANDLE, 1, &gpci, nullptr, &quad_copy_pipeline_);
    }
    vkDestroyShaderModule(device_, copy_vert, nullptr);
    vkDestroyShaderModule(device_, copy_frag, nullptr);
    if (res != VK_SUCCESS) {
        error = "vortex: copy vkCreateGraphicsPipelines failed (" + std::to_string((int)res) + ")";
        return false;
    }

    // --- Alpha-blended 3D VR setup panel & laser beam pipeline (renders into eye swapchain render_pass_) ---
    VkPushConstantRange ui_pr{};
    ui_pr.stageFlags = VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT;
    ui_pr.offset = 0;
    ui_pr.size = sizeof(OverlayQuad);
    VkPipelineLayoutCreateInfo uplci{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    uplci.setLayoutCount = 1;
    uplci.pSetLayouts = &descriptor_layout_;
    uplci.pushConstantRangeCount = 1;
    uplci.pPushConstantRanges = &ui_pr;
    if (vkCreatePipelineLayout(device_, &uplci, nullptr, &ui_pipeline_layout_) != VK_SUCCESS) {
        error = "vortex: ui vkCreatePipelineLayout failed";
        return false;
    }

    VkShaderModule ui_vert = MakeShaderModule(device_, kLobbyQuadVertSpv, kLobbyQuadVertSpvSize);
    VkShaderModule ui_frag = MakeShaderModule(device_, kLobbyQuadFragSpv, kLobbyQuadFragSpvSize);
    if (ui_vert == VK_NULL_HANDLE || ui_frag == VK_NULL_HANDLE) {
        if (ui_vert != VK_NULL_HANDLE) vkDestroyShaderModule(device_, ui_vert, nullptr);
        if (ui_frag != VK_NULL_HANDLE) vkDestroyShaderModule(device_, ui_frag, nullptr);
        error = "vortex: ui shader module create failed";
        return false;
    }

    VkPipelineColorBlendAttachmentState ui_blend{};
    ui_blend.colorWriteMask = VK_COLOR_COMPONENT_R_BIT | VK_COLOR_COMPONENT_G_BIT |
                              VK_COLOR_COMPONENT_B_BIT | VK_COLOR_COMPONENT_A_BIT;
    ui_blend.blendEnable = VK_TRUE;
    ui_blend.srcColorBlendFactor = VK_BLEND_FACTOR_ONE;
    ui_blend.dstColorBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
    ui_blend.colorBlendOp = VK_BLEND_OP_ADD;
    ui_blend.srcAlphaBlendFactor = VK_BLEND_FACTOR_ONE;
    ui_blend.dstAlphaBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
    ui_blend.alphaBlendOp = VK_BLEND_OP_ADD;
    VkPipelineColorBlendStateCreateInfo ui_cbci{VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO};
    ui_cbci.attachmentCount = 1;
    ui_cbci.pAttachments = &ui_blend;

    stages[0].module = ui_vert;
    stages[1].module = ui_frag;
    gpci.pColorBlendState = &ui_cbci;
    gpci.layout = ui_pipeline_layout_;
    gpci.renderPass = render_pass_;
    res = vkCreateGraphicsPipelines(device_, VK_NULL_HANDLE, 1, &gpci, nullptr, &ui_pipeline_);
    if (res == VK_SUCCESS && quad_render_pass_ != VK_NULL_HANDLE) {
        gpci.pColorBlendState = &cbci; // direct write into cleared transparent quad swapchain
        gpci.renderPass = quad_render_pass_;
        res = vkCreateGraphicsPipelines(device_, VK_NULL_HANDLE, 1, &gpci, nullptr, &quad_ui_pipeline_);
    }
    vkDestroyShaderModule(device_, ui_vert, nullptr);
    vkDestroyShaderModule(device_, ui_frag, nullptr);
    if (res != VK_SUCCESS) {
        error = "vortex: ui vkCreateGraphicsPipelines failed (" + std::to_string((int)res) + ")";
        return false;
    }
    return true;
}

bool VortexRenderer::CreatePanelResources(std::string& error) {
    constexpr VkDeviceSize kBytes = VkDeviceSize(kPanelWidth) * VkDeviceSize(kPanelHeight) * 4;
    VkFormatProperties fp{};
    vkGetPhysicalDeviceFormatProperties(physical_, VK_FORMAT_R8G8B8A8_SRGB, &fp);
    const bool can_blit_mips =
        (fp.optimalTilingFeatures & VK_FORMAT_FEATURE_BLIT_SRC_BIT) != 0 &&
        (fp.optimalTilingFeatures & VK_FORMAT_FEATURE_BLIT_DST_BIT) != 0 &&
        (fp.optimalTilingFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT) != 0;
    uint32_t mip_levels = 1;
    if (can_blit_mips) {
        uint32_t dim = std::max(kPanelWidth, kPanelHeight);
        while (dim > 1u) {
            dim >>= 1u;
            ++mip_levels;
        }
    }
    panel_mip_levels_ = mip_levels;

    VkImageCreateInfo ici{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    ici.imageType = VK_IMAGE_TYPE_2D;
    ici.format = VK_FORMAT_R8G8B8A8_SRGB;
    ici.extent = {kPanelWidth, kPanelHeight, 1};
    ici.mipLevels = panel_mip_levels_;
    ici.arrayLayers = 1;
    ici.samples = VK_SAMPLE_COUNT_1_BIT;
    ici.tiling = VK_IMAGE_TILING_OPTIMAL;
    ici.usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT |
                VK_IMAGE_USAGE_SAMPLED_BIT;
    ici.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    if (vkCreateImage(device_, &ici, nullptr, &panel_image_) != VK_SUCCESS) {
        error = "vortex: panel vkCreateImage failed";
        return false;
    }
    VkMemoryRequirements mr{};
    vkGetImageMemoryRequirements(device_, panel_image_, &mr);
    const uint32_t dev_mem = FindMemoryType(physical_, mr.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    if (dev_mem == UINT32_MAX) {
        error = "vortex: panel no device-local memory";
        return false;
    }
    VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    mai.allocationSize = mr.size;
    mai.memoryTypeIndex = dev_mem;
    if (vkAllocateMemory(device_, &mai, nullptr, &panel_memory_) != VK_SUCCESS ||
        vkBindImageMemory(device_, panel_image_, panel_memory_, 0) != VK_SUCCESS) {
        error = "vortex: panel alloc/bind failed";
        return false;
    }

    VkImageViewCreateInfo vci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
    vci.image = panel_image_;
    vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vci.format = VK_FORMAT_R8G8B8A8_SRGB;
    vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, panel_mip_levels_, 0, 1};
    if (vkCreateImageView(device_, &vci, nullptr, &panel_view_) != VK_SUCCESS) {
        error = "vortex: panel vkCreateImageView failed";
        return false;
    }

    // Dedicated trilinear mipmapped sampler for the 2x supersampled floating UI panel.
    VkPhysicalDeviceProperties dev_props{};
    vkGetPhysicalDeviceProperties(physical_, &dev_props);
    VkSamplerCreateInfo psci{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};
    psci.magFilter = VK_FILTER_LINEAR;
    psci.minFilter = VK_FILTER_LINEAR;
    psci.mipmapMode = (panel_mip_levels_ > 1u)
        ? VK_SAMPLER_MIPMAP_MODE_LINEAR
        : VK_SAMPLER_MIPMAP_MODE_NEAREST;
    psci.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    psci.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    psci.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
    psci.minLod = 0.0f;
    psci.maxLod = (panel_mip_levels_ > 1u) ? static_cast<float>(panel_mip_levels_ - 1u) : 0.0f;
    psci.mipLodBias = (panel_mip_levels_ > 1u && dev_props.limits.maxSamplerLodBias >= 0.5f) ? -0.25f : 0.0f;
    if (vkCreateSampler(device_, &psci, nullptr, &panel_sampler_) != VK_SUCCESS) {
        error = "vortex: panel vkCreateSampler failed";
        return false;
    }

    VkBufferCreateInfo bci{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    bci.size = kBytes;
    bci.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
    bci.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    if (vkCreateBuffer(device_, &bci, nullptr, &panel_staging_) != VK_SUCCESS) {
        error = "vortex: panel staging vkCreateBuffer failed";
        return false;
    }
    VkMemoryRequirements bmr{};
    vkGetBufferMemoryRequirements(device_, panel_staging_, &bmr);
    const uint32_t host_mem = FindMemoryType(
        physical_, bmr.memoryTypeBits,
        VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    if (host_mem == UINT32_MAX) {
        error = "vortex: panel staging no host memory";
        return false;
    }
    VkMemoryAllocateInfo bmai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    bmai.allocationSize = bmr.size;
    bmai.memoryTypeIndex = host_mem;
    if (vkAllocateMemory(device_, &bmai, nullptr, &panel_staging_mem_) != VK_SUCCESS ||
        vkBindBufferMemory(device_, panel_staging_, panel_staging_mem_, 0) != VK_SUCCESS ||
        vkMapMemory(device_, panel_staging_mem_, 0, kBytes, 0, &panel_staging_mapped_) != VK_SUCCESS) {
        error = "vortex: panel staging alloc/map failed";
        return false;
    }

    VkDescriptorImageInfo di{};
    di.sampler = panel_sampler_;
    di.imageView = panel_view_;
    di.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    VkWriteDescriptorSet write{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
    write.dstSet = panel_descriptor_set_;
    write.dstBinding = 0;
    write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    write.pImageInfo = &di;
    vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);
    panel_layout_ = VK_IMAGE_LAYOUT_UNDEFINED;
    panel_uploaded_ = false;
    panel_staging_valid_ = false;
    panel_image_stale_ = false;
    panel_quad_dirty_ = true;
    return true;
}

void VortexRenderer::UpdatePanelPixels(const uint8_t* rgba, size_t byte_len) {
    constexpr size_t kExpected = size_t(kPanelWidth) * size_t(kPanelHeight) * 4;
    if (!rgba || byte_len < kExpected) return;
    std::lock_guard<std::mutex> lk(panel_mutex_);
    panel_cpu_.resize(kExpected);
    std::memcpy(panel_cpu_.data(), rgba, kExpected);
    panel_dirty_ = true;
}

bool VortexRenderer::EnsureOffscreenTarget(int slot, uint32_t eye, uint32_t eye_w, uint32_t eye_h, uint32_t max_dim_cap) {
    const uint32_t e = eye & 1u;
    const uint32_t cap = (max_dim_cap >= 64u) ? std::min(max_dim_cap, kMaxOffscreenDim) : kMaxOffscreenDim;
    uint32_t off_w = eye_w;
    uint32_t off_h = eye_h;
    const uint32_t max_dim = std::max(off_w, off_h);
    if (max_dim > cap && max_dim > 0) {
        off_w = std::max(64u, (off_w * cap + max_dim / 2u) / max_dim);
        off_h = std::max(64u, (off_h * cap + max_dim / 2u) / max_dim);
    }
    off_w = (off_w + 1u) & ~1u;
    off_h = (off_h + 1u) & ~1u;

    OffscreenTarget& t = offscreen_[slot][e];
    if (t.framebuffer != VK_NULL_HANDLE && t.width == off_w && t.height == off_h) {
        return true;
    }
    DestroyOffscreenTarget(t);

    VkImageCreateInfo ici{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    ici.imageType = VK_IMAGE_TYPE_2D;
    ici.format = format_;
    ici.extent = {off_w, off_h, 1};
    ici.mipLevels = 1;
    ici.arrayLayers = 1;
    ici.samples = VK_SAMPLE_COUNT_1_BIT;
    ici.tiling = VK_IMAGE_TILING_OPTIMAL;
    ici.usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
    ici.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    ici.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    if (vkCreateImage(device_, &ici, nullptr, &t.image) != VK_SUCCESS) {
        CLOG("vortex: offscreen vkCreateImage failed (%ux%u)", off_w, off_h);
        return false;
    }

    VkMemoryRequirements mr{};
    vkGetImageMemoryRequirements(device_, t.image, &mr);
    const uint32_t mem_type = FindMemoryType(physical_, mr.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    if (mem_type == UINT32_MAX) {
        CLOG("vortex: offscreen no device-local memory");
        DestroyOffscreenTarget(t);
        return false;
    }
    VkMemoryAllocateInfo mai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    mai.allocationSize = mr.size;
    mai.memoryTypeIndex = mem_type;
    if (vkAllocateMemory(device_, &mai, nullptr, &t.memory) != VK_SUCCESS ||
        vkBindImageMemory(device_, t.image, t.memory, 0) != VK_SUCCESS) {
        CLOG("vortex: offscreen alloc/bind failed");
        DestroyOffscreenTarget(t);
        return false;
    }

    VkImageViewCreateInfo vci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
    vci.image = t.image;
    vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vci.format = format_;
    vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    if (vkCreateImageView(device_, &vci, nullptr, &t.view) != VK_SUCCESS) {
        DestroyOffscreenTarget(t);
        return false;
    }

    VkFramebufferCreateInfo fci{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO};
    fci.renderPass = offscreen_render_pass_;
    fci.attachmentCount = 1;
    fci.pAttachments = &t.view;
    fci.width = off_w;
    fci.height = off_h;
    fci.layers = 1;
    if (vkCreateFramebuffer(device_, &fci, nullptr, &t.framebuffer) != VK_SUCCESS) {
        DestroyOffscreenTarget(t);
        return false;
    }

    t.width = off_w;
    t.height = off_h;

    VkDescriptorImageInfo di{};
    di.sampler = sampler_;
    di.imageView = t.view;
    di.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    VkWriteDescriptorSet write{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};
    write.dstSet = t.descriptor_set;
    write.dstBinding = 0;
    write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    write.pImageInfo = &di;
    vkUpdateDescriptorSets(device_, 1, &write, 0, nullptr);

    if (logged_offscreen_w_ != off_w || logged_offscreen_h_ != off_h) {
        logged_offscreen_w_ = off_w;
        logged_offscreen_h_ = off_h;
        CLOG("vortex: offscreen tunnel target %ux%u -> eye swapchain %ux%u (cap=%u)",
             off_w, off_h, eye_w, eye_h, cap);
    }
    return true;
}

bool VortexRenderer::BeginFrame(bool defer_panel_image_upload) {
    if (!ready_ || recording_) return false;
    bool stage_new_pixels = false;
    {
        std::lock_guard<std::mutex> lk(panel_mutex_);
        stage_new_pixels = panel_dirty_ && panel_staging_mapped_ != nullptr && !panel_cpu_.empty();
    }
    const bool need_image_upload = !defer_panel_image_upload &&
                                   (stage_new_pixels || (panel_image_stale_ && panel_staging_valid_));
    if (stage_new_pixels || need_image_upload) {
        WaitIdle();
    } else if (in_flight_[slot_]) {
        if (vkWaitForFences(device_, 1, &fences_[slot_], VK_TRUE, 1000000000ULL) != VK_SUCCESS) {
            return false;
        }
        vkResetFences(device_, 1, &fences_[slot_]);
        in_flight_[slot_] = false;
    }
    VkCommandBuffer cmd = cmd_buffers_[slot_];
    if (vkResetCommandBuffer(cmd, 0) != VK_SUCCESS) return false;
    VkCommandBufferBeginInfo bi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    bi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    if (vkBeginCommandBuffer(cmd, &bi) != VK_SUCCESS) return false;
    if (stage_new_pixels) {
        std::lock_guard<std::mutex> lk(panel_mutex_);
        if (panel_dirty_ && panel_staging_mapped_ &&
            panel_cpu_.size() >= size_t(kPanelWidth) * size_t(kPanelHeight) * 4) {
            std::memcpy(panel_staging_mapped_, panel_cpu_.data(),
                        size_t(kPanelWidth) * size_t(kPanelHeight) * 4);
            panel_dirty_ = false;
            panel_staging_valid_ = true;
            panel_quad_dirty_ = true;
            panel_image_stale_ = true;
        }
    }
    if (!defer_panel_image_upload && panel_image_stale_ && panel_staging_valid_) {
        VkImageMemoryBarrier to_dst{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        to_dst.oldLayout = panel_layout_;
        to_dst.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        to_dst.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_dst.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_dst.image = panel_image_;
        to_dst.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, panel_mip_levels_, 0, 1};
        to_dst.srcAccessMask = (panel_layout_ == VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL)
            ? VK_ACCESS_SHADER_READ_BIT : 0;
        to_dst.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        const VkPipelineStageFlags src_stage = (panel_layout_ == VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL)
            ? VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT : VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT;
        vkCmdPipelineBarrier(cmd, src_stage, VK_PIPELINE_STAGE_TRANSFER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &to_dst);

        VkBufferImageCopy reg{};
        reg.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
        reg.imageExtent = {kPanelWidth, kPanelHeight, 1};
        vkCmdCopyBufferToImage(cmd, panel_staging_, panel_image_,
                               VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &reg);

        int32_t mip_w = static_cast<int32_t>(kPanelWidth);
        int32_t mip_h = static_cast<int32_t>(kPanelHeight);
        for (uint32_t i = 1; i < panel_mip_levels_; ++i) {
            VkImageMemoryBarrier to_src{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
            to_src.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            to_src.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            to_src.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            to_src.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            to_src.image = panel_image_;
            to_src.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, i - 1u, 1u, 0, 1};
            to_src.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            to_src.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                                 0, 0, nullptr, 0, nullptr, 1, &to_src);

            const int32_t next_w = std::max<int32_t>(1, mip_w / 2);
            const int32_t next_h = std::max<int32_t>(1, mip_h / 2);
            VkImageBlit blit{};
            blit.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, i - 1u, 0, 1};
            blit.srcOffsets[0] = {0, 0, 0};
            blit.srcOffsets[1] = {mip_w, mip_h, 1};
            blit.dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, i, 0, 1};
            blit.dstOffsets[0] = {0, 0, 0};
            blit.dstOffsets[1] = {next_w, next_h, 1};
            vkCmdBlitImage(cmd,
                           panel_image_, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                           panel_image_, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                           1, &blit, VK_FILTER_LINEAR);

            VkImageMemoryBarrier prev_to_read{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
            prev_to_read.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            prev_to_read.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            prev_to_read.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            prev_to_read.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
            prev_to_read.image = panel_image_;
            prev_to_read.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, i - 1u, 1u, 0, 1};
            prev_to_read.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
            prev_to_read.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
            vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                                 0, 0, nullptr, 0, nullptr, 1, &prev_to_read);

            mip_w = next_w;
            mip_h = next_h;
        }

        VkImageMemoryBarrier to_read{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        to_read.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        to_read.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        to_read.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_read.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_read.image = panel_image_;
        to_read.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, panel_mip_levels_ - 1u, 1u, 0, 1};
        to_read.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        to_read.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &to_read);

        panel_layout_ = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        panel_uploaded_ = true;
        panel_image_stale_ = false;
    } else if (defer_panel_image_upload && panel_layout_ == VK_IMAGE_LAYOUT_UNDEFINED) {
        // Keep panel_image_ in SHADER_READ_ONLY_OPTIMAL so panel_descriptor_set_ stays
        // validation-clean when ui_pipeline_ draws laser rays and reticle quads.
        VkImageMemoryBarrier to_read{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        to_read.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        to_read.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        to_read.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_read.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_read.image = panel_image_;
        to_read.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, panel_mip_levels_, 0, 1};
        to_read.srcAccessMask = 0;
        to_read.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &to_read);
        panel_layout_ = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    }
    recording_ = true;
    return true;
}

bool VortexRenderer::RecordEye(uint32_t eye, VkImage eye_image, uint32_t width, uint32_t height,
                               VkImage fdm_image, const PushConstants& push,
                               const OverlayQuad* overlays, uint32_t overlay_count,
                               bool black_void, uint32_t max_offscreen_dim) {
    if (!recording_ || eye_image == VK_NULL_HANDLE) return false;
    if (!black_void && !EnsureOffscreenTarget(slot_, eye, width, height, max_offscreen_dim)) return false;

    VkFramebuffer fb = VK_NULL_HANDLE;
    auto it = targets_.find(eye_image);
    if (it == targets_.end()) {
        VkImageViewCreateInfo vci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        vci.image = eye_image;
        vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vci.format = format_;
        vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        VkImageView view = VK_NULL_HANDLE;
        if (vkCreateImageView(device_, &vci, nullptr, &view) != VK_SUCCESS) return false;

        VkImageView fdm_view = VK_NULL_HANDLE;
        if (use_foveation_fdm_) {
            if (fdm_image == VK_NULL_HANDLE) {
                vkDestroyImageView(device_, view, nullptr);
                return false;
            }
            VkImageViewCreateInfo fvci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
            fvci.image = fdm_image;
            fvci.viewType = VK_IMAGE_VIEW_TYPE_2D;
            fvci.format = VK_FORMAT_R8G8_UNORM;
            fvci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            if (vkCreateImageView(device_, &fvci, nullptr, &fdm_view) != VK_SUCCESS) {
                vkDestroyImageView(device_, view, nullptr);
                return false;
            }
        }
        const VkImageView atts[2] = {view, fdm_view};
        VkFramebufferCreateInfo fci{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO};
        fci.renderPass = render_pass_;
        fci.attachmentCount = use_foveation_fdm_ ? 2u : 1u;
        fci.pAttachments = atts;
        fci.width = width;
        fci.height = height;
        fci.layers = 1;
        if (vkCreateFramebuffer(device_, &fci, nullptr, &fb) != VK_SUCCESS) {
            if (fdm_view != VK_NULL_HANDLE) vkDestroyImageView(device_, fdm_view, nullptr);
            vkDestroyImageView(device_, view, nullptr);
            return false;
        }
        targets_[eye_image] = {view, fdm_view, fb};
    } else {
        fb = it->second.framebuffer;
    }

    VkCommandBuffer cmd = cmd_buffers_[slot_];
    const OffscreenTarget& off = offscreen_[slot_][eye & 1u];

    // Pass 1: Render heavy procedural cyber-vortex into capped low-res offscreen texture.
    if (!black_void) {
        VkRenderPassBeginInfo off_rbi{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO};
        off_rbi.renderPass = offscreen_render_pass_;
        off_rbi.framebuffer = off.framebuffer;
        off_rbi.renderArea = {{0, 0}, {off.width, off.height}};
        vkCmdBeginRenderPass(cmd, &off_rbi, VK_SUBPASS_CONTENTS_INLINE);

        VkViewport off_vp{0.0f, 0.0f, (float)off.width, (float)off.height, 0.0f, 1.0f};
        VkRect2D off_sc{{0, 0}, {off.width, off.height}};
        vkCmdSetViewport(cmd, 0, 1, &off_vp);
        vkCmdSetScissor(cmd, 0, 1, &off_sc);
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_);
        vkCmdPushConstants(cmd, pipeline_layout_,
                           VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                           0, sizeof(push), &push);
        vkCmdDraw(cmd, 3, 1, 0, 0);
        vkCmdEndRenderPass(cmd);
    }

    // Pass 2: Bilinearly upscale onto full OpenXR eye swapchain image (or clear to black void).
    VkRenderPassBeginInfo rbi{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO};
    rbi.renderPass = render_pass_;
    rbi.framebuffer = fb;
    rbi.renderArea = {{0, 0}, {width, height}};
    vkCmdBeginRenderPass(cmd, &rbi, VK_SUBPASS_CONTENTS_INLINE);

    VkViewport vp{0.0f, 0.0f, (float)width, (float)height, 0.0f, 1.0f};
    VkRect2D sc{{0, 0}, {width, height}};
    vkCmdSetViewport(cmd, 0, 1, &vp);
    vkCmdSetScissor(cmd, 0, 1, &sc);
    if (black_void) {
        VkClearAttachment clr{};
        clr.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
        clr.colorAttachment = 0;
        clr.clearValue.color = {{0.0f, 0.0f, 0.0f, 1.0f}};
        VkClearRect rect{{{0, 0}, {width, height}}, 0, 1};
        vkCmdClearAttachments(cmd, 1, &clr, 1, &rect);
    } else {
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, copy_pipeline_);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, copy_pipeline_layout_,
                                0, 1, &off.descriptor_set, 0, nullptr);
        vkCmdDraw(cmd, 3, 1, 0, 0);
    }

    if (overlays && overlay_count > 0 && ui_pipeline_ != VK_NULL_HANDLE && has_panel_uploaded()) {
        vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, ui_pipeline_);
        vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, ui_pipeline_layout_,
                                0, 1, &panel_descriptor_set_, 0, nullptr);
        for (uint32_t i = 0; i < overlay_count; i++) {
            if (overlays[i].style[0] < 0.5f && !panel_uploaded_) continue;
            vkCmdPushConstants(cmd, ui_pipeline_layout_,
                               VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                               0, sizeof(OverlayQuad), &overlays[i]);
            vkCmdDraw(cmd, 6, 1, 0, 0);
        }
    }
    vkCmdEndRenderPass(cmd);
    return true;
}

bool VortexRenderer::RecordQuadPanel(VkImage quad_image, uint32_t width, uint32_t height, bool use_transfer_dst) {
    if (!recording_ || !has_panel_uploaded() || quad_image == VK_NULL_HANDLE || width < 2 || height < 2) {
        return false;
    }
    VkCommandBuffer cmd = cmd_buffers_[slot_];

    // Direct 1-hop DMA from host-coherent panel_staging_ straight into the OpenXR quad image
    // (bypasses panel_image_ copy and 11-level mipmap blits on RGBA8_SRGB TRANSFER_DST runtimes).
    if (use_transfer_dst && format_ == VK_FORMAT_R8G8B8A8_SRGB &&
        width == kPanelWidth && height == kPanelHeight &&
        panel_staging_valid_ && panel_staging_ != VK_NULL_HANDLE) {
        VkImageMemoryBarrier to_dst{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        to_dst.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        to_dst.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        to_dst.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_dst.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_dst.image = quad_image;
        to_dst.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        to_dst.srcAccessMask = 0;
        to_dst.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        vkCmdPipelineBarrier(cmd,
                             VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                             VK_PIPELINE_STAGE_TRANSFER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &to_dst);

        VkBufferImageCopy reg{};
        reg.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
        reg.imageExtent = {kPanelWidth, kPanelHeight, 1};
        vkCmdCopyBufferToImage(cmd, panel_staging_, quad_image,
                               VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &reg);

        VkImageMemoryBarrier to_att{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
        to_att.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        to_att.newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        to_att.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_att.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        to_att.image = quad_image;
        to_att.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        to_att.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        to_att.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
        vkCmdPipelineBarrier(cmd,
                             VK_PIPELINE_STAGE_TRANSFER_BIT,
                             VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &to_att);
        panel_quad_dirty_ = false;
        return true;
    }

    if (!panel_uploaded_ || quad_render_pass_ == VK_NULL_HANDLE || quad_copy_pipeline_ == VK_NULL_HANDLE) {
        return false;
    }
    VkFramebuffer fb = VK_NULL_HANDLE;
    auto it = quad_targets_.find(quad_image);
    if (it == quad_targets_.end()) {
        VkImageViewCreateInfo vci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        vci.image = quad_image;
        vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vci.format = format_;
        vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        VkImageView view = VK_NULL_HANDLE;
        if (vkCreateImageView(device_, &vci, nullptr, &view) != VK_SUCCESS) return false;
        VkFramebufferCreateInfo fci{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO};
        fci.renderPass = quad_render_pass_;
        fci.attachmentCount = 1u;
        fci.pAttachments = &view;
        fci.width = width;
        fci.height = height;
        fci.layers = 1u;
        if (vkCreateFramebuffer(device_, &fci, nullptr, &fb) != VK_SUCCESS) {
            vkDestroyImageView(device_, view, nullptr);
            return false;
        }
        quad_targets_[quad_image] = {view, VK_NULL_HANDLE, fb};
    } else {
        fb = it->second.framebuffer;
    }

    VkClearValue clr{};
    VkRenderPassBeginInfo rbi{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO};
    rbi.renderPass = quad_render_pass_;
    rbi.framebuffer = fb;
    rbi.renderArea = {{0, 0}, {width, height}};
    rbi.clearValueCount = 1u;
    rbi.pClearValues = &clr;
    vkCmdBeginRenderPass(cmd, &rbi, VK_SUBPASS_CONTENTS_INLINE);
    VkViewport vp{0.0f, 0.0f, (float)width, (float)height, 0.0f, 1.0f};
    VkRect2D sc{{0, 0}, {width, height}};
    vkCmdSetViewport(cmd, 0, 1, &vp);
    vkCmdSetScissor(cmd, 0, 1, &sc);
    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, quad_copy_pipeline_);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, copy_pipeline_layout_,
                            0, 1, &panel_descriptor_set_, 0, nullptr);
    vkCmdDraw(cmd, 3, 1, 0, 0);
    vkCmdEndRenderPass(cmd);
    panel_quad_dirty_ = false;
    return true;
}

bool VortexRenderer::RecordReticleQuad(VkImage quad_image, uint32_t width, uint32_t height, bool pressed) {
    if (!recording_ || !has_panel_uploaded() || quad_image == VK_NULL_HANDLE ||
        quad_render_pass_ == VK_NULL_HANDLE || quad_ui_pipeline_ == VK_NULL_HANDLE ||
        width < 2 || height < 2) {
        return false;
    }
    VkFramebuffer fb = VK_NULL_HANDLE;
    auto it = quad_targets_.find(quad_image);
    if (it == quad_targets_.end()) {
        VkImageViewCreateInfo vci{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        vci.image = quad_image;
        vci.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vci.format = format_;
        vci.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        VkImageView view = VK_NULL_HANDLE;
        if (vkCreateImageView(device_, &vci, nullptr, &view) != VK_SUCCESS) return false;
        VkFramebufferCreateInfo fci{VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO};
        fci.renderPass = quad_render_pass_;
        fci.attachmentCount = 1u;
        fci.pAttachments = &view;
        fci.width = width;
        fci.height = height;
        fci.layers = 1u;
        if (vkCreateFramebuffer(device_, &fci, nullptr, &fb) != VK_SUCCESS) {
            vkDestroyImageView(device_, view, nullptr);
            return false;
        }
        quad_targets_[quad_image] = {view, VK_NULL_HANDLE, fb};
    } else {
        fb = it->second.framebuffer;
    }

    VkCommandBuffer cmd = cmd_buffers_[slot_];
    VkClearValue clr{};
    VkRenderPassBeginInfo rbi{VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO};
    rbi.renderPass = quad_render_pass_;
    rbi.framebuffer = fb;
    rbi.renderArea = {{0, 0}, {width, height}};
    rbi.clearValueCount = 1u;
    rbi.pClearValues = &clr;
    vkCmdBeginRenderPass(cmd, &rbi, VK_SUBPASS_CONTENTS_INLINE);
    VkViewport vp{0.0f, 0.0f, (float)width, (float)height, 0.0f, 1.0f};
    VkRect2D sc{{0, 0}, {width, height}};
    vkCmdSetViewport(cmd, 0, 1, &vp);
    vkCmdSetScissor(cmd, 0, 1, &sc);
    vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, quad_ui_pipeline_);
    vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, ui_pipeline_layout_,
                            0, 1, &panel_descriptor_set_, 0, nullptr);
    OverlayQuad rq{};
    rq.c00[0] = -1.0f; rq.c00[1] = -1.0f; rq.c00[3] = 1.0f;
    rq.c10[0] =  1.0f; rq.c10[1] = -1.0f; rq.c10[3] = 1.0f;
    rq.c01[0] = -1.0f; rq.c01[1] =  1.0f; rq.c01[3] = 1.0f;
    rq.c11[0] =  1.0f; rq.c11[1] =  1.0f; rq.c11[3] = 1.0f;
    if (pressed) {
        rq.color[0] = 0.95f; rq.color[1] = 0.45f; rq.color[2] = 1.0f; rq.color[3] = 1.0f;
    } else {
        rq.color[0] = 0.15f; rq.color[1] = 0.95f; rq.color[2] = 1.0f; rq.color[3] = 0.95f;
    }
    rq.style[0] = 2.0f;
    vkCmdPushConstants(cmd, ui_pipeline_layout_,
                       VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT,
                       0, sizeof(OverlayQuad), &rq);
    vkCmdDraw(cmd, 6, 1, 0, 0);
    vkCmdEndRenderPass(cmd);
    return true;
}

bool VortexRenderer::EndAndSubmit() {
    if (!recording_) return false;
    recording_ = false;
    VkCommandBuffer cmd = cmd_buffers_[slot_];
    if (vkEndCommandBuffer(cmd) != VK_SUCCESS) return false;
    VkSubmitInfo si{VK_STRUCTURE_TYPE_SUBMIT_INFO};
    si.commandBufferCount = 1;
    si.pCommandBuffers = &cmd;
    if (queue_mutex_) {
        std::lock_guard<std::mutex> qlk(*queue_mutex_);
        if (vkQueueSubmit(queue_, 1, &si, fences_[slot_]) != VK_SUCCESS) return false;
    } else {
        if (vkQueueSubmit(queue_, 1, &si, fences_[slot_]) != VK_SUCCESS) return false;
    }
    in_flight_[slot_] = true;
    slot_ = (slot_ + 1) % kSlots;
    return true;
}

void VortexRenderer::Cancel() {
    if (!recording_) return;
    vkEndCommandBuffer(cmd_buffers_[slot_]);
    recording_ = false;
}

} // namespace pyrolinkvr
