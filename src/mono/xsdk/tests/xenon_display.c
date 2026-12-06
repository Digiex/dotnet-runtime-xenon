// The screen and the controller for a managed UI, through vulkan4xenon (github.com/xenosworks/vulkan4xenon): the app
// draws each frame on the CPU, as Avalonia's Skia does, and hands its rows here; they go into a staging buffer, the GPU
// copies that into a sampled texture and draws it over a swapchain image with one quad, and the image is presented.
// vulkan4xenon refuses copies and blits into swapchain images (its docs/SUPPORT.md, "Display and swapchain"), so the
// quad is the way in; the calls follow its test_texture and test harness, which the console has run.
//
// Without a display, as in Xenia, the swapchain can't be made (vulkan4xenon's docs/SUPPORT.md): the frames still go
// into the texture, and xenon_display_capture reads the texture back instead of the image presented.
//
// The functions, P/Invoked as "__Internal" (registered by mono_test_register, which host.c calls), take and return
// ints and pointers alone. Linked by link_check.sh with V4X=1, which builds this with vulkan4xenon's headers.
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <time.h>

#include <vulkan/vulkan.h>

#include "vulkan4xenon.h"
#include "xenon_display_shaders.h"
#include "xsdk/kernel.h"
#include "xsdk/present.h"
#include "xsdk/thread.h"

int mono_xsdk_pinvoke_register(const char *module, const char *name, void *address);

enum {
	// vulkan4xenon's one display mode.
	SCREEN_WIDTH = 1280,
	SCREEN_HEIGHT = 720,
	MAX_IMAGES = 4,
	SWAPCHAIN_IMAGES = 2,
	TEXEL_BYTES = 4,
	QUAD_VERTICES = 6,
	VERTEX_FLOATS = 6,
	UV_OFFSET_BYTES = 16,
	FENCE_TIMEOUT_NS = 1000000000,
	ACQUIRE_TIMEOUT_NS = 1000000000,
	// xenon_display_open's answers past the errors.
	OPENED_WITH_DISPLAY = 0,
	OPENED_WITHOUT_DISPLAY = 1,
};

// The two triangles over the whole screen: clip space, then texture coordinates, the texture's top row at the top.
static const float quad[QUAD_VERTICES][VERTEX_FLOATS] = {
	{ -1.0f, -1.0f, 0.0f, 1.0f, 0.0f, 0.0f },
	{ 1.0f, -1.0f, 0.0f, 1.0f, 1.0f, 0.0f },
	{ -1.0f, 1.0f, 0.0f, 1.0f, 0.0f, 1.0f },
	{ 1.0f, -1.0f, 0.0f, 1.0f, 1.0f, 0.0f },
	{ 1.0f, 1.0f, 0.0f, 1.0f, 1.0f, 1.0f },
	{ -1.0f, 1.0f, 0.0f, 1.0f, 0.0f, 1.0f },
};

static const char *const instance_extensions[] = { VK_KHR_SURFACE_EXTENSION_NAME, VK_KHR_DISPLAY_EXTENSION_NAME };
static const char *const device_extensions[] = { VK_KHR_SWAPCHAIN_EXTENSION_NAME };

static struct {
	bool open;
	// Opened by xenon_gpu_open: Skia draws into the swapchain's images itself, and none of the quad's objects are made.
	bool gpu;
	// The vblank count xenon_gpu_wait_vblank last returned at.
	uint32_t last_vblank;
	uint32_t width;
	uint32_t height;
	VkInstance instance;
	VkPhysicalDevice physical_device;
	VkDevice device;
	VkQueue queue;
	VkCommandPool pool;
	VkFence fence;
	// A frame submitted and not yet waited for: present waits for it before the next frame's copy, so the GPU's
	// upload and draw overlap the title's next frame.
	bool pending;
	// The frame: rows tightly packed in memory of type 0, write-combined, which the GPU copies into the texture
	// itself (vulkan4xenon's docs/SUPPORT.md, Commands); then the texture, B8G8R8A8 as Avalonia's frames are.
	VkBuffer staging;
	VkDeviceMemory staging_memory;
	uint8_t *staging_bytes;
	VkImage texture;
	VkDeviceMemory texture_memory;
	VkImageView texture_view;
	// Read-backs, into the CPU's cached memory (type 1), which only copies use.
	VkBuffer readback;
	VkDeviceMemory readback_memory;
	uint8_t *readback_bytes;
	VkSampler sampler;
	VkDescriptorSetLayout set_layout;
	VkPipelineLayout layout;
	VkDescriptorPool descriptor_pool;
	VkDescriptorSet set;
	VkBuffer vertices;
	VkDeviceMemory vertex_memory;
	// The display, when there is one.
	VkSurfaceKHR surface;
	VkSwapchainKHR swapchain;
	uint32_t image_count;
	VkImage images[MAX_IMAGES];
	VkImageView views[MAX_IMAGES];
	VkRenderPass render_pass;
	VkFramebuffer framebuffers[MAX_IMAGES];
	VkPipeline pipeline;
	// Recorded once: the upload alone, and the upload and the quad over each swapchain image.
	VkCommandBuffer upload;
	VkCommandBuffer frames[MAX_IMAGES];
	// What the read-back buffer holds, for xenon_display_capture: 0 wide for nothing.
	uint32_t captured_width;
	uint32_t captured_height;
	// The last frame's times, in microseconds: the rows copied in, the acquire, the GPU (the submit, and the wait for
	// the frame before), and the present.
	uint32_t times_us[4];
} display;

static bool ok(const char *call, VkResult result)
{
	if (result != VK_SUCCESS)
		printf("xenon_display: %s returned %d\n", call, (int)result);
	return result == VK_SUCCESS;
}

static uint64_t now_us(void)
{
	struct timespec time;
	clock_gettime(CLOCK_MONOTONIC, &time);
	return (uint64_t)time.tv_sec * 1000000u + (uint64_t)time.tv_nsec / 1000u;
}

static VkResult create_device(void)
{
	const VkApplicationInfo app = {
		.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO,
		.pApplicationName = ".NET on the Xbox 360",
		.apiVersion = VK_API_VERSION_1_0,
	};
	const VkInstanceCreateInfo instance_info = {
		.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO,
		.pApplicationInfo = &app,
		.enabledExtensionCount = sizeof instance_extensions / sizeof instance_extensions[0],
		.ppEnabledExtensionNames = instance_extensions,
	};
	VkResult result = vkCreateInstance(&instance_info, NULL, &display.instance);
	if (!ok("vkCreateInstance", result))
		return result;
	uint32_t count = 1;
	result = vkEnumeratePhysicalDevices(display.instance, &count, &display.physical_device);
	if (!ok("vkEnumeratePhysicalDevices", result))
		return result;
	const float priority = 1.0f;
	const VkDeviceQueueCreateInfo queue_info = {
		.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
		.queueFamilyIndex = 0,
		.queueCount = 1,
		.pQueuePriorities = &priority,
	};
	const VkDeviceCreateInfo device_info = {
		.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
		.queueCreateInfoCount = 1,
		.pQueueCreateInfos = &queue_info,
		.enabledExtensionCount = sizeof device_extensions / sizeof device_extensions[0],
		.ppEnabledExtensionNames = device_extensions,
	};
	result = vkCreateDevice(display.physical_device, &device_info, NULL, &display.device);
	if (!ok("vkCreateDevice", result))
		return result;
	vkGetDeviceQueue(display.device, 0, 0, &display.queue);
	const VkCommandPoolCreateInfo pool_info = { .sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO };
	result = vkCreateCommandPool(display.device, &pool_info, NULL, &display.pool);
	if (!ok("vkCreateCommandPool", result))
		return result;
	const VkFenceCreateInfo fence_info = { .sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
	return vkCreateFence(display.device, &fence_info, NULL, &display.fence);
}

// A buffer bound to memory of the type given, mapped for good.
static VkResult create_buffer(VkBufferUsageFlags usage, uint32_t size_bytes, uint32_t memory_type, VkBuffer *buffer,
	VkDeviceMemory *memory, uint8_t **mapped)
{
	const VkBufferCreateInfo buffer_info = {
		.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
		.size = size_bytes,
		.usage = usage,
	};
	VkResult result = vkCreateBuffer(display.device, &buffer_info, NULL, buffer);
	if (result != VK_SUCCESS)
		return result;
	VkMemoryRequirements requirements;
	vkGetBufferMemoryRequirements(display.device, *buffer, &requirements);
	if (!(requirements.memoryTypeBits & 1u << memory_type))
		return VK_ERROR_FEATURE_NOT_PRESENT;
	const VkMemoryAllocateInfo allocate_info = {
		.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
		.allocationSize = requirements.size,
		.memoryTypeIndex = memory_type,
	};
	result = vkAllocateMemory(display.device, &allocate_info, NULL, memory);
	if (result == VK_SUCCESS)
		result = vkBindBufferMemory(display.device, *buffer, *memory, 0);
	if (result == VK_SUCCESS)
		result = vkMapMemory(display.device, *memory, 0, VK_WHOLE_SIZE, 0, (void **)mapped);
	return result;
}

static VkResult create_texture(void)
{
	const VkImageCreateInfo info = {
		.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
		.imageType = VK_IMAGE_TYPE_2D,
		.format = VK_FORMAT_B8G8R8A8_UNORM,
		.extent = { display.width, display.height, 1 },
		.mipLevels = 1,
		.arrayLayers = 1,
		.samples = VK_SAMPLE_COUNT_1_BIT,
		.tiling = VK_IMAGE_TILING_OPTIMAL,
		// A colour attachment too: without a display, xenon_gpu_open hands Skia the texture to draw into.
		.usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT |
			VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT,
		.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED,
	};
	VkResult result = vkCreateImage(display.device, &info, NULL, &display.texture);
	if (result != VK_SUCCESS)
		return result;
	VkMemoryRequirements requirements;
	vkGetImageMemoryRequirements(display.device, display.texture, &requirements);
	const VkMemoryAllocateInfo allocate_info = {
		.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
		.allocationSize = requirements.size,
	};
	result = vkAllocateMemory(display.device, &allocate_info, NULL, &display.texture_memory);
	if (result == VK_SUCCESS)
		result = vkBindImageMemory(display.device, display.texture, display.texture_memory, 0);
	const VkImageViewCreateInfo view_info = {
		.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
		.image = display.texture,
		.viewType = VK_IMAGE_VIEW_TYPE_2D,
		.format = VK_FORMAT_B8G8R8A8_UNORM,
		.subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 },
	};
	if (result == VK_SUCCESS)
		result = vkCreateImageView(display.device, &view_info, NULL, &display.texture_view);
	return result;
}

// The sampler, nearest unless the texture is scaled to the screen, and the one descriptor set that binds the texture.
static VkResult create_descriptors(void)
{
	const VkFilter filter =
		display.width == SCREEN_WIDTH && display.height == SCREEN_HEIGHT ? VK_FILTER_NEAREST : VK_FILTER_LINEAR;
	const VkSamplerCreateInfo sampler_info = {
		.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
		.magFilter = filter,
		.minFilter = filter,
		.mipmapMode = VK_SAMPLER_MIPMAP_MODE_NEAREST,
		.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
		.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
		.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
	};
	VkResult result = vkCreateSampler(display.device, &sampler_info, NULL, &display.sampler);
	const VkDescriptorSetLayoutBinding binding = {
		.binding = 0,
		.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
		.descriptorCount = 1,
		.stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT,
	};
	const VkDescriptorSetLayoutCreateInfo set_info = {
		.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
		.bindingCount = 1,
		.pBindings = &binding,
	};
	if (result == VK_SUCCESS)
		result = vkCreateDescriptorSetLayout(display.device, &set_info, NULL, &display.set_layout);
	const VkPipelineLayoutCreateInfo layout_info = {
		.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,
		.setLayoutCount = 1,
		.pSetLayouts = &display.set_layout,
	};
	if (result == VK_SUCCESS)
		result = vkCreatePipelineLayout(display.device, &layout_info, NULL, &display.layout);
	const VkDescriptorPoolSize size = { VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1 };
	const VkDescriptorPoolCreateInfo pool_info = {
		.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
		.maxSets = 1,
		.poolSizeCount = 1,
		.pPoolSizes = &size,
	};
	if (result == VK_SUCCESS)
		result = vkCreateDescriptorPool(display.device, &pool_info, NULL, &display.descriptor_pool);
	const VkDescriptorSetAllocateInfo allocate_info = {
		.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
		.descriptorPool = display.descriptor_pool,
		.descriptorSetCount = 1,
		.pSetLayouts = &display.set_layout,
	};
	if (result == VK_SUCCESS)
		result = vkAllocateDescriptorSets(display.device, &allocate_info, &display.set);
	if (result != VK_SUCCESS)
		return result;
	const VkDescriptorImageInfo image = { display.sampler, display.texture_view,
		VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL };
	const VkWriteDescriptorSet write = {
		.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
		.dstSet = display.set,
		.dstBinding = 0,
		.descriptorCount = 1,
		.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
		.pImageInfo = &image,
	};
	vkUpdateDescriptorSets(display.device, 1, &write, 0, NULL);
	return VK_SUCCESS;
}

// The display's one mode on plane 0, as an app finds it through VK_KHR_display, and a swapchain on it.
static VkResult create_swapchain(void)
{
	uint32_t count = 1;
	VkDisplayPropertiesKHR properties;
	VkResult result = vkGetPhysicalDeviceDisplayPropertiesKHR(display.physical_device, &count, &properties);
	if (!ok("vkGetPhysicalDeviceDisplayPropertiesKHR", result))
		return result;
	count = 1;
	VkDisplayModePropertiesKHR mode;
	result = vkGetDisplayModePropertiesKHR(display.physical_device, properties.display, &count, &mode);
	if (!ok("vkGetDisplayModePropertiesKHR", result))
		return result;
	printf("xenon_display: %s, %ux%u at %u mHz\n", properties.displayName,
		(unsigned)mode.parameters.visibleRegion.width, (unsigned)mode.parameters.visibleRegion.height,
		(unsigned)mode.parameters.refreshRate);
	const VkDisplaySurfaceCreateInfoKHR surface_info = {
		.sType = VK_STRUCTURE_TYPE_DISPLAY_SURFACE_CREATE_INFO_KHR,
		.displayMode = mode.displayMode,
		.planeIndex = 0,
		.transform = VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR,
		.alphaMode = VK_DISPLAY_PLANE_ALPHA_OPAQUE_BIT_KHR,
		.imageExtent = mode.parameters.visibleRegion,
	};
	result = vkCreateDisplayPlaneSurfaceKHR(display.instance, &surface_info, NULL, &display.surface);
	if (!ok("vkCreateDisplayPlaneSurfaceKHR", result))
		return result;
	const VkSwapchainCreateInfoKHR swapchain_info = {
		.sType = VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR,
		.surface = display.surface,
		.minImageCount = SWAPCHAIN_IMAGES,
		.imageFormat = VK_FORMAT_B8G8R8A8_UNORM,
		.imageColorSpace = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR,
		.imageExtent = { SCREEN_WIDTH, SCREEN_HEIGHT },
		.imageArrayLayers = 1,
		.imageUsage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT,
		.preTransform = VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR,
		.compositeAlpha = VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR,
		.presentMode = VK_PRESENT_MODE_FIFO_KHR,
		.clipped = VK_TRUE,
	};
	result = vkCreateSwapchainKHR(display.device, &swapchain_info, NULL, &display.swapchain);
	if (!ok("vkCreateSwapchainKHR", result)) {
		display.swapchain = VK_NULL_HANDLE;
		return result;
	}
	display.image_count = MAX_IMAGES;
	result = vkGetSwapchainImagesKHR(display.device, display.swapchain, &display.image_count, display.images);
	for (uint32_t i = 0; i < display.image_count && result == VK_SUCCESS; i++) {
		const VkImageViewCreateInfo view_info = {
			.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
			.image = display.images[i],
			.viewType = VK_IMAGE_VIEW_TYPE_2D,
			.format = VK_FORMAT_B8G8R8A8_UNORM,
			.subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 },
		};
		result = vkCreateImageView(display.device, &view_info, NULL, &display.views[i]);
	}
	return result;
}

// One subpass over a swapchain image, cleared as vulkan4xenon's harness clears it, though the quad covers it; and the
// pipeline. Made with or without a display, so Xenia makes them too; the framebuffers need the swapchain.
static VkResult create_pipeline(void)
{
	const VkAttachmentDescription attachment = {
		.format = VK_FORMAT_B8G8R8A8_UNORM,
		.samples = VK_SAMPLE_COUNT_1_BIT,
		.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
		.storeOp = VK_ATTACHMENT_STORE_OP_STORE,
		.stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
		.stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
		.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED,
		.finalLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR,
	};
	const VkAttachmentReference reference = { 0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL };
	const VkSubpassDescription subpass = {
		.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
		.colorAttachmentCount = 1,
		.pColorAttachments = &reference,
	};
	const VkRenderPassCreateInfo pass_info = {
		.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
		.attachmentCount = 1,
		.pAttachments = &attachment,
		.subpassCount = 1,
		.pSubpasses = &subpass,
	};
	VkResult result = vkCreateRenderPass(display.device, &pass_info, NULL, &display.render_pass);
	if (!ok("vkCreateRenderPass", result))
		return result;
	VkShaderModule modules[2] = { VK_NULL_HANDLE, VK_NULL_HANDLE };
	const VkShaderModuleCreateInfo vertex_info = {
		.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
		.codeSize = TEXTURE_VERT_SPIRV_BYTES,
		.pCode = texture_vert_spirv,
	};
	const VkShaderModuleCreateInfo fragment_info = {
		.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
		.codeSize = TEXTURE_FRAG_SPIRV_BYTES,
		.pCode = texture_frag_spirv,
	};
	result = vkCreateShaderModule(display.device, &vertex_info, NULL, &modules[0]);
	if (ok("vertex shader module", result))
		result = vkCreateShaderModule(display.device, &fragment_info, NULL, &modules[1]);
	if (!ok("fragment shader module", result))
		goto done;
	const VkVertexInputBindingDescription binding = { 0, VERTEX_FLOATS * 4, VK_VERTEX_INPUT_RATE_VERTEX };
	const VkVertexInputAttributeDescription attributes[] = {
		{ .location = 0, .binding = 0, .format = VK_FORMAT_R32G32B32A32_SFLOAT, .offset = 0 },
		{ .location = 1, .binding = 0, .format = VK_FORMAT_R32G32_SFLOAT, .offset = UV_OFFSET_BYTES },
	};
	const VkPipelineVertexInputStateCreateInfo input = {
		.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO,
		.vertexBindingDescriptionCount = 1,
		.pVertexBindingDescriptions = &binding,
		.vertexAttributeDescriptionCount = 2,
		.pVertexAttributeDescriptions = attributes,
	};
	const VkPipelineInputAssemblyStateCreateInfo assembly = {
		.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
		.topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST,
	};
	const VkViewport viewport = { 0.0f, 0.0f, SCREEN_WIDTH, SCREEN_HEIGHT, 0.0f, 1.0f };
	const VkRect2D scissor = { { 0, 0 }, { SCREEN_WIDTH, SCREEN_HEIGHT } };
	const VkPipelineViewportStateCreateInfo viewport_state = {
		.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
		.viewportCount = 1,
		.pViewports = &viewport,
		.scissorCount = 1,
		.pScissors = &scissor,
	};
	const VkPipelineRasterizationStateCreateInfo raster = {
		.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
		.polygonMode = VK_POLYGON_MODE_FILL,
		.cullMode = VK_CULL_MODE_NONE,
		.frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE,
		.lineWidth = 1.0f,
	};
	const VkPipelineMultisampleStateCreateInfo multisample = {
		.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
		.rasterizationSamples = VK_SAMPLE_COUNT_1_BIT,
	};
	const VkPipelineColorBlendAttachmentState opaque = {
		.colorWriteMask =
			VK_COLOR_COMPONENT_R_BIT | VK_COLOR_COMPONENT_G_BIT | VK_COLOR_COMPONENT_B_BIT | VK_COLOR_COMPONENT_A_BIT,
	};
	const VkPipelineColorBlendStateCreateInfo blend = {
		.sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO,
		.attachmentCount = 1,
		.pAttachments = &opaque,
	};
	const VkPipelineShaderStageCreateInfo stages[] = {
		{ .sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
			.stage = VK_SHADER_STAGE_VERTEX_BIT,
			.module = modules[0],
			.pName = "main" },
		{ .sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
			.stage = VK_SHADER_STAGE_FRAGMENT_BIT,
			.module = modules[1],
			.pName = "main" },
	};
	const VkGraphicsPipelineCreateInfo info = {
		.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
		.stageCount = 2,
		.pStages = stages,
		.pVertexInputState = &input,
		.pInputAssemblyState = &assembly,
		.pViewportState = &viewport_state,
		.pRasterizationState = &raster,
		.pMultisampleState = &multisample,
		.pColorBlendState = &blend,
		.layout = display.layout,
		.renderPass = display.render_pass,
	};
	result = vkCreateGraphicsPipelines(display.device, VK_NULL_HANDLE, 1, &info, NULL, &display.pipeline);
done:
	vkDestroyShaderModule(display.device, modules[0], NULL);
	vkDestroyShaderModule(display.device, modules[1], NULL);
	return result;
}

static VkResult create_framebuffers(void)
{
	VkResult result = VK_SUCCESS;
	for (uint32_t i = 0; i < display.image_count && result == VK_SUCCESS; i++) {
		const VkFramebufferCreateInfo framebuffer_info = {
			.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
			.renderPass = display.render_pass,
			.attachmentCount = 1,
			.pAttachments = &display.views[i],
			.width = SCREEN_WIDTH,
			.height = SCREEN_HEIGHT,
			.layers = 1,
		};
		result = vkCreateFramebuffer(display.device, &framebuffer_info, NULL, &display.framebuffers[i]);
	}
	return result;
}

static void transition(VkCommandBuffer commands, VkImage image, VkImageLayout from, VkImageLayout to)
{
	const VkImageMemoryBarrier barrier = {
		.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
		.srcAccessMask = from == VK_IMAGE_LAYOUT_UNDEFINED ? 0 : VK_ACCESS_TRANSFER_WRITE_BIT,
		.dstAccessMask =
			to == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL ? VK_ACCESS_TRANSFER_WRITE_BIT : VK_ACCESS_SHADER_READ_BIT,
		.oldLayout = from,
		.newLayout = to,
		.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
		.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
		.image = image,
		.subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 },
	};
	vkCmdPipelineBarrier(commands, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, 0, 0, NULL, 0,
		NULL, 1, &barrier);
}

static VkResult begin(VkCommandBuffer *commands)
{
	const VkCommandBufferAllocateInfo allocate_info = {
		.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
		.commandPool = display.pool,
		.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
		.commandBufferCount = 1,
	};
	VkResult result = vkAllocateCommandBuffers(display.device, &allocate_info, commands);
	const VkCommandBufferBeginInfo begin_info = { .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
	if (result == VK_SUCCESS)
		result = vkBeginCommandBuffer(*commands, &begin_info);
	return result;
}

// The staging buffer's rows into the texture, which is left to be sampled; the first time, from no layout.
static void record_upload(VkCommandBuffer commands, VkImageLayout from)
{
	const VkBufferImageCopy region = {
		.imageSubresource = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1 },
		.imageExtent = { display.width, display.height, 1 },
	};
	transition(commands, display.texture, from, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
	vkCmdCopyBufferToImage(commands, display.staging, display.texture, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
	transition(commands, display.texture, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
}

static VkResult record_frames(void)
{
	VkResult result = begin(&display.upload);
	if (result != VK_SUCCESS)
		return result;
	record_upload(display.upload, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
	result = vkEndCommandBuffer(display.upload);
	for (uint32_t i = 0; i < display.image_count && result == VK_SUCCESS; i++) {
		VkCommandBuffer commands = VK_NULL_HANDLE;
		result = begin(&commands);
		if (result != VK_SUCCESS)
			break;
		display.frames[i] = commands;
		record_upload(commands, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
		const VkClearValue black = { .color = { .float32 = { 0.0f, 0.0f, 0.0f, 1.0f } } };
		const VkRenderPassBeginInfo pass = {
			.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
			.renderPass = display.render_pass,
			.framebuffer = display.framebuffers[i],
			.renderArea = { { 0, 0 }, { SCREEN_WIDTH, SCREEN_HEIGHT } },
			.clearValueCount = 1,
			.pClearValues = &black,
		};
		const VkDeviceSize offset = 0;
		vkCmdBeginRenderPass(commands, &pass, VK_SUBPASS_CONTENTS_INLINE);
		vkCmdBindPipeline(commands, VK_PIPELINE_BIND_POINT_GRAPHICS, display.pipeline);
		vkCmdBindVertexBuffers(commands, 0, 1, &display.vertices, &offset);
		vkCmdBindDescriptorSets(commands, VK_PIPELINE_BIND_POINT_GRAPHICS, display.layout, 0, 1, &display.set, 0, NULL);
		vkCmdDraw(commands, QUAD_VERTICES, 1, 0, 0);
		vkCmdEndRenderPass(commands);
		result = vkEndCommandBuffer(commands);
	}
	return result;
}

// Waits for the frame present submitted last, if it hasn't yet.
static VkResult wait_pending(void)
{
	if (!display.pending)
		return VK_SUCCESS;
	display.pending = false;
	VkResult result = vkWaitForFences(display.device, 1, &display.fence, VK_TRUE, FENCE_TIMEOUT_NS);
	(void)vkResetFences(display.device, 1, &display.fence);
	return result;
}

static VkResult submit(VkCommandBuffer commands)
{
	const VkSubmitInfo submit = {
		.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
		.commandBufferCount = 1,
		.pCommandBuffers = &commands,
	};
	VkResult result = vkQueueSubmit(display.queue, 1, &submit, display.fence);
	display.pending = result == VK_SUCCESS;
	return result;
}

static VkResult submit_and_wait(VkCommandBuffer commands)
{
	VkResult result = wait_pending();
	if (result != VK_SUCCESS)
		return result;
	result = submit(commands);
	if (result == VK_SUCCESS)
		result = wait_pending();
	return result;
}

// One submission of commands recorded by record, then freed.
static VkResult run_once(void (*record)(VkCommandBuffer commands, void *context), void *context)
{
	VkCommandBuffer commands = VK_NULL_HANDLE;
	VkResult result = begin(&commands);
	if (result != VK_SUCCESS)
		return result;
	record(commands, context);
	result = vkEndCommandBuffer(commands);
	if (result == VK_SUCCESS)
		result = submit_and_wait(commands);
	vkFreeCommandBuffers(display.device, display.pool, 1, &commands);
	return result;
}

static void record_first_upload(VkCommandBuffer commands, void *context)
{
	(void)context;
	record_upload(commands, VK_IMAGE_LAYOUT_UNDEFINED);
}

// The texture, or swapchain image *context when it isn't NULL, read back into the read-back buffer.
static void record_readback(VkCommandBuffer commands, void *context)
{
	const VkImage *const swapchain_image = context;
	const VkBufferImageCopy region = {
		.imageSubresource = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1 },
		.imageExtent = { swapchain_image ? SCREEN_WIDTH : display.width, swapchain_image ? SCREEN_HEIGHT : display.height,
			1 },
	};
	const VkImage image = swapchain_image ? *swapchain_image : display.texture;
	const VkImageLayout layout =
		swapchain_image ? VK_IMAGE_LAYOUT_PRESENT_SRC_KHR : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
	VkImageMemoryBarrier barrier = {
		.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
		.srcAccessMask = VK_ACCESS_MEMORY_WRITE_BIT,
		.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
		.oldLayout = layout,
		.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
		.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
		.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
		.image = image,
		.subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 },
	};
	vkCmdPipelineBarrier(commands, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0,
		NULL, 1, &barrier);
	vkCmdCopyImageToBuffer(commands, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, display.readback, 1, &region);
	barrier.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
	barrier.dstAccessMask = VK_ACCESS_MEMORY_READ_BIT;
	barrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
	barrier.newLayout = layout;
	vkCmdPipelineBarrier(commands, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, 0, 0, NULL, 0,
		NULL, 1, &barrier);
}

// Skia's band pool (skia-xsdk.patch's SkXsdkParallelRows), when the title links Skia: fn(ctx, y, h) over bands of
// rows on the hardware threads at once. Weak, for titles without Skia.
extern void sk_xsdk_parallel_rows(int y, int h, int w, void (*fn)(void *ctx, int y, int h), void *ctx)
	__asm__("_Z18SkXsdkParallelRowsiiiPFvPviiES_") __attribute__((weak));

struct copy_job {
	const uint8_t *pixels;
	uint32_t row_bytes;
};

static void copy_band(void *context, int y, int h)
{
	const struct copy_job *const job = context;
	const uint32_t packed = display.width * TEXEL_BYTES;
	if (job->row_bytes == packed) {
		memcpy(display.staging_bytes + (size_t)y * packed, job->pixels + (size_t)y * packed, (size_t)packed * h);
		return;
	}
	for (int row = y; row < y + h; row++)
		memcpy(display.staging_bytes + (size_t)row * packed, job->pixels + (size_t)row * job->row_bytes, packed);
}

// The frame into the staging buffer. One thread's memcpy runs at about 1 GB/s (4 ms a 1280x720 frame), so with
// Skia linked the rows go in bands across the hardware threads.
static void copy_rows(const uint8_t *pixels, int row_bytes)
{
	struct copy_job job = { pixels, (uint32_t)row_bytes };
	if (sk_xsdk_parallel_rows)
		sk_xsdk_parallel_rows(0, (int)display.height, (int)display.width, copy_band, &job);
	else
		copy_band(&job, 0, (int)display.height);
}

void xenon_display_close(void);

// Opens the GPU for frames of width by height texels, B8G8R8A8 rows, scaled to the screen if they aren't its size,
// and the display if there is one: OPENED_WITH_DISPLAY, OPENED_WITHOUT_DISPLAY (as in Xenia), or a VkResult below 0.
int xenon_display_open(int width, int height)
{
	if (display.open)
		return display.swapchain ? OPENED_WITH_DISPLAY : OPENED_WITHOUT_DISPLAY;
	if (width <= 0 || height <= 0 || width > 4096 || height > 4096)
		return VK_ERROR_INITIALIZATION_FAILED;
	display.width = (uint32_t)width;
	display.height = (uint32_t)height;
	const uint32_t frame_bytes = display.width * display.height * TEXEL_BYTES;
	// Each step runs if the one before succeeded, which ok names when it didn't.
	VkResult result = create_device();
	if (ok("device", result))
		result = create_buffer(
			VK_BUFFER_USAGE_TRANSFER_SRC_BIT, frame_bytes, 0, &display.staging, &display.staging_memory,
			&display.staging_bytes);
	// The read-back holds a screen or a frame, whichever is bigger.
	const uint32_t screen_bytes = SCREEN_WIDTH * SCREEN_HEIGHT * TEXEL_BYTES;
	if (ok("staging buffer", result))
		result = create_buffer(VK_BUFFER_USAGE_TRANSFER_DST_BIT, frame_bytes > screen_bytes ? frame_bytes : screen_bytes,
			1, &display.readback, &display.readback_memory, &display.readback_bytes);
	uint8_t *vertex_bytes = NULL;
	if (ok("read-back buffer", result))
		result = create_buffer(VK_BUFFER_USAGE_VERTEX_BUFFER_BIT, sizeof quad, 0, &display.vertices,
			&display.vertex_memory, &vertex_bytes);
	if (ok("vertex buffer", result))
		memcpy(vertex_bytes, quad, sizeof quad);
	if (result == VK_SUCCESS)
		result = create_texture();
	if (ok("texture", result))
		result = create_descriptors();
	if (ok("descriptors", result)) {
		memset(display.staging_bytes, 0, frame_bytes);
		result = run_once(record_first_upload, NULL);
	}
	if (!ok("first upload", result)) {
		xenon_display_close();
		return result;
	}
	display.open = true;
	if (!ok("pipeline", create_pipeline())) {
		xenon_display_close();
		return VK_ERROR_INITIALIZATION_FAILED;
	}
	// Both shaders should come from the bundle, compiled offline, none compiled here.
	const V4xShaderCounts shaders = v4x_shader_counts();
	printf("xenon_display: pipeline made; shaders compiled here %u, read from the cache %u\n",
		(unsigned)shaders.compiled, (unsigned)shaders.read);
	// The display, when there is one; without it, frames still go into the texture.
	if (create_swapchain() != VK_SUCCESS) {
		printf("xenon_display: no display; frames go into the texture alone\n");
		display.image_count = 0;
	} else if (!ok("framebuffers", create_framebuffers())) {
		xenon_display_close();
		return VK_ERROR_INITIALIZATION_FAILED;
	}
	if (!ok("recording", record_frames())) {
		xenon_display_close();
		return VK_ERROR_INITIALIZATION_FAILED;
	}
	return display.swapchain ? OPENED_WITH_DISPLAY : OPENED_WITHOUT_DISPLAY;
}

// Shows a frame: its rows, row_bytes apart, go into the texture, and the quad over the next swapchain image, which
// is presented; 0, or a VkResult below 0. With capture set, what the frame put on the swapchain image is read back
// before it's presented, as vulkan4xenon's harness reads its images (or, without a display, the texture), for
// xenon_display_capture; slow, as it reads the GPU's write-combined memory.
int xenon_display_present(const void *pixels, int row_bytes, int capture)
{
	if (!display.open || !pixels || row_bytes < (int)(display.width * TEXEL_BYTES))
		return VK_ERROR_INITIALIZATION_FAILED;
	// The last frame's upload reads the staging buffer: wait for it before the copy overwrites it.
	uint64_t waiting = now_us();
	VkResult waited = wait_pending();
	if (!ok("last frame", waited))
		return waited;
	uint64_t start = now_us();
	copy_rows(pixels, row_bytes);
	uint64_t copied = now_us();
	uint32_t index = 0;
	VkResult result = VK_SUCCESS;
	if (display.swapchain)
		result = vkAcquireNextImageKHR(
			display.device, display.swapchain, ACQUIRE_TIMEOUT_NS, VK_NULL_HANDLE, VK_NULL_HANDLE, &index);
	if (!ok("vkAcquireNextImageKHR", result))
		return result;
	uint64_t acquired = now_us();
	// Not waited for here: the next present (or a capture, or close) waits for it.
	result = submit(display.swapchain ? display.frames[index] : display.upload);
	if (!ok("frame submit", result))
		return result;
	uint64_t drawn = now_us();
	if (capture) {
		result = wait_pending();
		if (!ok("frame", result))
			return result;
		display.captured_width = 0;
		result = run_once(record_readback, display.swapchain ? &display.images[index] : NULL);
		if (!ok("read-back", result))
			return result;
		display.captured_width = display.swapchain ? SCREEN_WIDTH : display.width;
		display.captured_height = display.swapchain ? SCREEN_HEIGHT : display.height;
	}
	if (display.swapchain) {
		const VkPresentInfoKHR present = {
			.sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR,
			.swapchainCount = 1,
			.pSwapchains = &display.swapchain,
			.pImageIndices = &index,
		};
		result = vkQueuePresentKHR(display.queue, &present);
		if (!ok("vkQueuePresentKHR", result))
			return result;
	}
	uint64_t presented = now_us();
	display.times_us[0] = (uint32_t)(copied - start);
	display.times_us[1] = (uint32_t)(acquired - copied);
	display.times_us[2] = (uint32_t)(drawn - acquired + start - waiting);
	display.times_us[3] = (uint32_t)(presented - drawn);
	return VK_SUCCESS;
}

// What the last present with capture set read back: the swapchain image it presented, 1280x720, or, without a
// display, the texture. Into pixels, B8G8R8A8 rows tightly packed; how many texels a row, or a VkResult below 0.
int xenon_display_capture(void *pixels)
{
	if (!display.open || !pixels || !display.captured_width)
		return VK_ERROR_INITIALIZATION_FAILED;
	memcpy(pixels, display.readback_bytes, (size_t)display.captured_width * display.captured_height * TEXEL_BYTES);
	return (int)display.captured_width;
}

// The last frame's times in microseconds: the rows copied in, the acquire, the GPU's work, the present.
void xenon_display_times(uint32_t *times_us)
{
	if (times_us)
		memcpy(times_us, display.times_us, sizeof display.times_us);
}

// Frames drawn on the GPU, by Skia's Ganesh on this device (CONSOLE.md, "Ganesh on the console"), instead of rows
// uploaded: xenon_gpu_open makes the device and the swapchain alone, the title makes Skia's GRContext over
// xenon_gpu_handles and xenon_gpu_proc, and each frame Skia draws into the image xenon_gpu_acquire names, which
// xenon_gpu_present presents. vulkan4xenon replays its one queue in order, so no semaphore is needed between Skia's
// submits and the present. Without a display (Xenia) Skia draws into the texture instead, and nothing is presented.
// OPENED_WITH_DISPLAY, OPENED_WITHOUT_DISPLAY, or a VkResult below 0.
int xenon_gpu_open(void)
{
	if (display.gpu)
		return display.swapchain ? OPENED_WITH_DISPLAY : OPENED_WITHOUT_DISPLAY;
	if (display.open)
		return VK_ERROR_INITIALIZATION_FAILED;
	display.width = SCREEN_WIDTH;
	display.height = SCREEN_HEIGHT;
	// Skia's shaders, compiled by xost the first time (a second or so for its blurs), are kept beside the title and
	// read back on later runs.
	v4x_set_shader_cache("/game:/shaders");
	VkResult result = create_device();
	if (!ok("device", result)) {
		xenon_display_close();
		return result;
	}
	if (create_swapchain() != VK_SUCCESS) {
		printf("xenon_gpu: no display; frames are drawn into a texture alone\n");
		display.image_count = 0;
		result = create_texture();
		if (!ok("texture", result)) {
			xenon_display_close();
			return result;
		}
	}
	display.open = display.gpu = true;
	return display.swapchain ? OPENED_WITH_DISPLAY : OPENED_WITHOUT_DISPLAY;
}

// The instance, physical device, device and queue (queue family 0), for Skia's GRVkBackendContext.
void xenon_gpu_handles(void **handles)
{
	handles[0] = display.instance;
	handles[1] = display.physical_device;
	handles[2] = display.device;
	handles[3] = display.queue;
}

// Skia's GetProcedureAddress: vulkan4xenon's functions by name.
void *xenon_gpu_proc(const char *name, void *instance, void *device)
{
	PFN_vkVoidFunction function = NULL;
	if (device)
		function = vkGetDeviceProcAddr((VkDevice)device, name);
	if (!function)
		function = vkGetInstanceProcAddr(instance ? (VkInstance)instance : display.instance, name);
	return (void *)function;
}

// The next image to draw a frame into, into *image (a VkImage); its index, for xenon_gpu_present, or a VkResult
// below 0. With FIFO it waits here for the display when frames come faster than it shows them.
int xenon_gpu_acquire(uint64_t *image)
{
	if (!display.gpu)
		return VK_ERROR_INITIALIZATION_FAILED;
	uint64_t start = now_us();
	uint32_t index = 0;
	if (display.swapchain) {
		VkResult result = vkAcquireNextImageKHR(
			display.device, display.swapchain, ACQUIRE_TIMEOUT_NS, VK_NULL_HANDLE, VK_NULL_HANDLE, &index);
		if (!ok("vkAcquireNextImageKHR", result))
			return result;
		*image = (uint64_t)display.images[index];
	} else {
		*image = (uint64_t)display.texture;
	}
	display.times_us[1] = (uint32_t)(now_us() - start);
	return (int)index;
}

// Presents the image xenon_gpu_acquire named, once Skia has submitted its frame; 0, or a VkResult below 0.
int xenon_gpu_present(int index)
{
	if (!display.gpu)
		return VK_ERROR_INITIALIZATION_FAILED;
	if (!display.swapchain)
		return VK_SUCCESS;
	uint64_t start = now_us();
	const uint32_t image = (uint32_t)index;
	const VkPresentInfoKHR present = {
		.sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR,
		.swapchainCount = 1,
		.pSwapchains = &display.swapchain,
		.pImageIndices = &image,
	};
	VkResult result = vkQueuePresentKHR(display.queue, &present);
	display.times_us[3] = (uint32_t)(now_us() - start);
	return ok("vkQueuePresentKHR", result) ? VK_SUCCESS : result;
}

// xsdk's display counts since the title started: vblanks, frames flipped onto the screen, and vblanks that showed the
// last frame again because none was ready.
void xenon_gpu_present_stats(uint32_t *counts)
{
	XsdkPresentStats stats = { 0 };
	if (display.swapchain)
		xsdk_present_stats(&stats);
	counts[0] = stats.vblanks;
	counts[1] = stats.flips;
	counts[2] = stats.missed;
}

// How many shaders vulkan4xenon has compiled, and read back from its cache, since the title started.
void xenon_gpu_shader_counts(uint32_t *counts)
{
	const V4xShaderCounts shaders = v4x_shader_counts();
	counts[0] = shaders.compiled;
	counts[1] = shaders.read;
}

// Waits for a vblank past the one the last call returned at (xsdk counts them; vulkan4xenon's swapchain is
// xsdk_present's), at once if one has passed since: called once a frame, frames keep the display's pace whether or not
// they present anything (a present returns at once while a swapchain image is free). At once without a display.
void xenon_gpu_wait_vblank(void)
{
	if (!display.swapchain)
		return;
	XsdkPresentStats stats;
	xsdk_present_stats(&stats);
	const uint64_t begun = now_us();
	while (stats.vblanks == display.last_vblank && now_us() - begun < 50000) {
		const struct timespec interval = { 0, 500000 };
		nanosleep(&interval, NULL);
		xsdk_present_stats(&stats);
	}
	display.last_vblank = stats.vblanks;
}

void xenon_display_close(void)
{	if (!display.device)
		return;
	(void)wait_pending();
	(void)vkDeviceWaitIdle(display.device);
	const VkDevice device = display.device;
	vkDestroyPipeline(device, display.pipeline, NULL);
	for (uint32_t i = 0; i < display.image_count; i++) {
		vkDestroyFramebuffer(device, display.framebuffers[i], NULL);
		vkDestroyImageView(device, display.views[i], NULL);
	}
	vkDestroyRenderPass(device, display.render_pass, NULL);
	if (display.swapchain)
		vkDestroySwapchainKHR(device, display.swapchain, NULL);
	vkDestroyDescriptorPool(device, display.descriptor_pool, NULL);
	vkDestroyPipelineLayout(device, display.layout, NULL);
	vkDestroyDescriptorSetLayout(device, display.set_layout, NULL);
	vkDestroySampler(device, display.sampler, NULL);
	vkDestroyImageView(device, display.texture_view, NULL);
	vkDestroyImage(device, display.texture, NULL);
	vkFreeMemory(device, display.texture_memory, NULL);
	vkDestroyBuffer(device, display.vertices, NULL);
	vkFreeMemory(device, display.vertex_memory, NULL);
	vkDestroyBuffer(device, display.readback, NULL);
	vkFreeMemory(device, display.readback_memory, NULL);
	vkDestroyBuffer(device, display.staging, NULL);
	vkFreeMemory(device, display.staging_memory, NULL);
	vkDestroyFence(device, display.fence, NULL);
	vkDestroyCommandPool(device, display.pool, NULL);
	vkDestroyDevice(device, NULL);
	if (display.surface)
		vkDestroySurfaceKHR(display.instance, display.surface, NULL);
	vkDestroyInstance(display.instance, NULL);
	memset(&display, 0, sizeof display);
}

// Controller 0's buttons (xsdk/kernel.h's INPUT_GAMEPAD_*), or -1 when it isn't connected.
int xenon_pad_buttons(void)
{
	INPUT_STATE state;
	if (XamInputGetState(0, 0, &state) != ERROR_SUCCESS)
		return -1;
	return state.gamepad.buttons;
}

// Controller 0's whole state, for the Xbox 360 ADK's gamepad events: out[0] the buttons, out[1] and out[2] the left and
// right triggers (0-255), out[3..6] the left stick's x and y and the right stick's x and y (-32768-32767, y up). 0 when
// it's read, -1 when the controller isn't connected.
int xenon_pad_state(int32_t *out)
{
	INPUT_STATE state;
	if (XamInputGetState(0, 0, &state) != ERROR_SUCCESS)
		return -1;
	out[0] = state.gamepad.buttons;
	out[1] = state.gamepad.left_trigger;
	out[2] = state.gamepad.right_trigger;
	out[3] = state.gamepad.thumb_lx;
	out[4] = state.gamepad.thumb_ly;
	out[5] = state.gamepad.thumb_rx;
	out[6] = state.gamepad.thumb_ry;
	return 0;
}

// Moves the calling thread to the given hardware thread (0-5); the kernel doesn't move threads by itself, and a
// thread starts on its creator's. 0 when it moved, else the NTSTATUS.
int xenon_thread_move(int hardware_thread)
{
	return (int)xsdk_thread_move((uint32_t)hardware_thread);
}

int mono_test_register(void)
{
	static const struct {
		const char *name;
		void *address;
	} functions[] = {
		{ "xenon_display_open", (void *)xenon_display_open },
		{ "xenon_display_present", (void *)xenon_display_present },
		{ "xenon_display_capture", (void *)xenon_display_capture },
		{ "xenon_display_times", (void *)xenon_display_times },
		{ "xenon_display_close", (void *)xenon_display_close },
		{ "xenon_gpu_open", (void *)xenon_gpu_open },
		{ "xenon_gpu_handles", (void *)xenon_gpu_handles },
		{ "xenon_gpu_proc", (void *)xenon_gpu_proc },
		{ "xenon_gpu_acquire", (void *)xenon_gpu_acquire },
		{ "xenon_gpu_present", (void *)xenon_gpu_present },
		{ "xenon_gpu_wait_vblank", (void *)xenon_gpu_wait_vblank },
		{ "xenon_gpu_shader_counts", (void *)xenon_gpu_shader_counts },
		{ "xenon_gpu_present_stats", (void *)xenon_gpu_present_stats },
		{ "xenon_pad_buttons", (void *)xenon_pad_buttons },
		{ "xenon_pad_state", (void *)xenon_pad_state },
		{ "xenon_thread_move", (void *)xenon_thread_move },
	};
	for (size_t i = 0; i < sizeof functions / sizeof functions[0]; i++) {
		if (mono_xsdk_pinvoke_register("__Internal", functions[i].name, functions[i].address) != 0)
			return -1;
	}
	return 0;
}
