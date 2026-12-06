// Draws what AvaloniaBench's scenes draw through Skia's Ganesh on Vulkan (lavapipe), at Vulkan 1.0 with no device
// features or extensions, as vulkan4xenon offers, and writes every SPIR-V module Skia makes to <out>/NNN.spv, so that
// xost can be tried on each. Usage: probe <out folder>.
#include <dlfcn.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <vector>

#include "include/core/SkBitmap.h"
#include "include/core/SkBlurTypes.h"
#include "include/core/SkCanvas.h"
#include "include/core/SkColorSpace.h"
#include "include/core/SkFont.h"
#include "include/core/SkFontMgr.h"
#include "include/core/SkImage.h"
#include "include/core/SkMaskFilter.h"
#include "include/core/SkPath.h"
#include "include/core/SkPictureRecorder.h"
#include "include/core/SkRRect.h"
#include "include/core/SkSurface.h"
#include "include/core/SkTypeface.h"
#include "include/effects/SkGradientShader.h"
#include "include/gpu/GrDirectContext.h"
#include "include/gpu/ganesh/SkImageGanesh.h"
#include "include/gpu/ganesh/SkSurfaceGanesh.h"
#include "include/gpu/vk/GrVkBackendContext.h"
#include "include/gpu/vk/VulkanExtensions.h"
#include "include/gpu/vk/VulkanMemoryAllocator.h"
#include "include/ports/SkFontMgr_directory.h"

static PFN_vkGetInstanceProcAddr gGetInstanceProc;
static PFN_vkCreateShaderModule gRealCreateShaderModule;
static std::string gOut;
static int gModules;

static VkResult VKAPI_CALL DumpShaderModule(VkDevice device, const VkShaderModuleCreateInfo* info,
                                            const VkAllocationCallbacks* alloc, VkShaderModule* module) {
    char name[512];
    snprintf(name, sizeof name, "%s/%03d.spv", gOut.c_str(), gModules++);
    if (FILE* f = fopen(name, "wb")) {
        fwrite(info->pCode, 1, info->codeSize, f);
        fclose(f);
    }
    return gRealCreateShaderModule(device, info, alloc, module);
}

// One VkDeviceMemory an allocation, as vulkan4xenon would be given.
class SimpleAllocator : public skgpu::VulkanMemoryAllocator {
public:
    SimpleAllocator(VkPhysicalDevice phys, VkDevice device, PFN_vkGetDeviceProcAddr gdpa,
                    PFN_vkGetPhysicalDeviceMemoryProperties gpmp)
            : fDevice(device) {
        gpmp(phys, &fProps);
#define LOAD(n) n = (PFN_##n)gdpa(device, #n)
        LOAD(vkAllocateMemory); LOAD(vkFreeMemory); LOAD(vkMapMemory); LOAD(vkUnmapMemory);
        LOAD(vkGetImageMemoryRequirements); LOAD(vkGetBufferMemoryRequirements);
        LOAD(vkBindImageMemory); LOAD(vkBindBufferMemory);
#undef LOAD
    }
    VkResult allocateImageMemory(VkImage image, uint32_t, skgpu::VulkanBackendMemory* memory) override {
        VkMemoryRequirements req;
        vkGetImageMemoryRequirements(fDevice, image, &req);
        VkResult r = allocate(req, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, memory);
        if (r == VK_SUCCESS) r = vkBindImageMemory(fDevice, image, fAllocs[*memory].memory, 0);
        return r;
    }
    VkResult allocateBufferMemory(VkBuffer buffer, BufferUsage usage, uint32_t,
                                  skgpu::VulkanBackendMemory* memory) override {
        VkMemoryRequirements req;
        vkGetBufferMemoryRequirements(fDevice, buffer, &req);
        VkMemoryPropertyFlags want = usage == BufferUsage::kGpuOnly
                ? VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT
                : VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
        VkResult r = allocate(req, want, memory);
        if (r == VK_SUCCESS) r = vkBindBufferMemory(fDevice, buffer, fAllocs[*memory].memory, 0);
        return r;
    }
    void getAllocInfo(const skgpu::VulkanBackendMemory& memory, skgpu::VulkanAlloc* alloc) const override {
        const Alloc& a = fAllocs.at(memory);
        alloc->fMemory = a.memory;
        alloc->fOffset = 0;
        alloc->fSize = a.size;
        alloc->fFlags = a.mappable ? skgpu::VulkanAlloc::kMappable_Flag : 0;
        alloc->fBackendMemory = memory;
    }
    VkResult mapMemory(const skgpu::VulkanBackendMemory& memory, void** data) override {
        return vkMapMemory(fDevice, fAllocs[memory].memory, 0, VK_WHOLE_SIZE, 0, data);
    }
    void unmapMemory(const skgpu::VulkanBackendMemory& memory) override {
        vkUnmapMemory(fDevice, fAllocs[memory].memory);
    }
    void freeMemory(const skgpu::VulkanBackendMemory& memory) override {
        vkFreeMemory(fDevice, fAllocs[memory].memory, nullptr);
        fAllocs.erase(memory);
    }
    std::pair<uint64_t, uint64_t> totalAllocatedAndUsedMemory() const override { return {0, 0}; }

private:
    struct Alloc { VkDeviceMemory memory; VkDeviceSize size; bool mappable; };
    VkResult allocate(const VkMemoryRequirements& req, VkMemoryPropertyFlags want,
                      skgpu::VulkanBackendMemory* memory) {
        for (int pass = 0; pass < 2; pass++) {
            for (uint32_t i = 0; i < fProps.memoryTypeCount; i++) {
                VkMemoryPropertyFlags flags = fProps.memoryTypes[i].propertyFlags;
                if (!(req.memoryTypeBits & (1u << i)) || (pass == 0 && (flags & want) != want)) continue;
                VkMemoryAllocateInfo info = {VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, nullptr, req.size, i};
                VkDeviceMemory m;
                if (VkResult r = vkAllocateMemory(fDevice, &info, nullptr, &m); r != VK_SUCCESS) return r;
                *memory = ++fNext;
                fAllocs[*memory] = {m, req.size, (flags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0};
                return VK_SUCCESS;
            }
        }
        return VK_ERROR_OUT_OF_DEVICE_MEMORY;
    }
    VkDevice fDevice;
    VkPhysicalDeviceMemoryProperties fProps;
    std::map<skgpu::VulkanBackendMemory, Alloc> fAllocs;
    skgpu::VulkanBackendMemory fNext = 0;
    PFN_vkAllocateMemory vkAllocateMemory; PFN_vkFreeMemory vkFreeMemory; PFN_vkMapMemory vkMapMemory;
    PFN_vkUnmapMemory vkUnmapMemory; PFN_vkGetImageMemoryRequirements vkGetImageMemoryRequirements;
    PFN_vkGetBufferMemoryRequirements vkGetBufferMemoryRequirements; PFN_vkBindImageMemory vkBindImageMemory;
    PFN_vkBindBufferMemory vkBindBufferMemory;
};

static sk_sp<SkImage> Cover(int w, int h) {
    SkBitmap bitmap;
    bitmap.allocN32Pixels(w, h);
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            *bitmap.getAddr32(x, y) = SkColorSetARGB(255, x * 255 / w, y * 255 / h, (x ^ y) & 255);
    bitmap.setImmutable();
    return bitmap.asImage();
}

// The kinds of draw the scenes make, each on its own so that a refused shader can be told by its number.
static void Scene(SkCanvas* c, sk_sp<SkTypeface> face, GrDirectContext* ctx, int step) {
    SkPaint p;
    p.setAntiAlias(true);
    SkFont font(face, 17);
    sk_sp<SkImage> cover = Cover(219, 300);
    sk_sp<SkImage> gpuCover = SkImages::TextureFromImage(ctx, cover);
    SkPoint pts[2] = {{0, 0}, {176, 232}};
    SkColor colors[2] = {SK_ColorRED, SK_ColorBLUE};
    SkColor fade[2] = {0x00000000, 0xE0000000};
    switch (step) {
    case 0: c->clear(SK_ColorWHITE); break;
    case 1: p.setColor(SK_ColorGREEN); p.setAntiAlias(false); c->drawRect({10, 10, 300, 200}, p); break;
    case 2: p.setColor(SK_ColorBLUE); c->drawRRect(SkRRect::MakeRectXY({10, 10, 300, 200}, 12, 12), p); break;
    case 3: p.setColor(SK_ColorMAGENTA); c->drawCircle(100, 100, 10, p); break;
    case 4: p.setShader(SkGradientShader::MakeLinear(pts, colors, nullptr, 2, SkTileMode::kClamp));
            c->drawRect({0, 0, 176, 232}, p); break;
    case 5: p.setShader(SkGradientShader::MakeLinear(pts, fade, nullptr, 2, SkTileMode::kClamp));
            c->drawRRect(SkRRect::MakeRectXY({0, 0, 800, 440}, 12, 12), p); break;
    case 6: p.setShader(SkGradientShader::MakeRadial({100, 100}, 80, colors, nullptr, 2, SkTileMode::kClamp));
            c->drawRect({0, 0, 200, 200}, p); break;
    case 7: c->drawImageRect(gpuCover, {10.3f, 10, 186.3f, 251}, SkSamplingOptions(SkFilterMode::kLinear), &p); break;
    case 8: c->drawImageRect(gpuCover, {10, 10, 186, 251}, SkSamplingOptions(SkFilterMode::kNearest), nullptr); break;
    case 9: p.setAlphaf(0.75f); c->drawImage(gpuCover, 20.5f, 20, SkSamplingOptions(SkFilterMode::kLinear), &p); break;
    case 10: c->drawImageRect(gpuCover, {10, 10, 186, 251},
                              SkSamplingOptions(SkFilterMode::kLinear, SkMipmapMode::kLinear), nullptr); break;
    case 11: p.setColor(SK_ColorBLACK); c->drawString("Title 246 (34)", 20, 40, font, p); break;
    case 12: { SkFont big(face, 48); big.setSubpixel(true); big.setEdging(SkFont::Edging::kSubpixelAntiAlias);
               p.setColor(SK_ColorWHITE); c->drawString("Every pixel, every frame", 20, 300, big, p); break; }
    case 13: { SkFont huge(face, 300); p.setColor(SK_ColorBLACK); c->drawString("Ag", 20, 600, huge, p); break; }
    case 14: { SkPaint layer; layer.setAlphaf(0.75f); c->saveLayer(SkRect{0, 0, 176, 232}, &layer);
               p.setColor(SK_ColorRED); c->drawRect({0, 0, 176, 232}, p); c->restore(); break; }
    case 15: p.setMaskFilter(SkMaskFilter::MakeBlur(kNormal_SkBlurStyle, 6)); p.setColor(0x80000000);
             c->drawRRect(SkRRect::MakeRectXY({40, 40, 840, 480}, 12, 12), p); break;
    case 16: { c->save(); c->clipRRect(SkRRect::MakeRectXY({10, 10, 200, 200}, 16, 16), true);
               p.setColor(SK_ColorCYAN); c->drawRect({0, 0, 300, 300}, p); c->restore(); break; }
    case 17: { SkPath star; for (int i = 0; i < 5; i++) { float a = i * 4 * 3.14159f / 5;
               SkPoint pt = {200 + 100 * sinf(a), 200 - 100 * cosf(a)}; i ? star.lineTo(pt) : star.moveTo(pt); }
               star.close(); p.setColor(SK_ColorYELLOW); c->drawPath(star, p); break; }
    case 18: p.setStyle(SkPaint::kStroke_Style); p.setStrokeWidth(4); p.setColor(SK_ColorDKGRAY);
             c->drawRRect(SkRRect::MakeRectXY({10, 10, 186, 242}, 0, 0), p); break;
    case 19: { SkPath curve; curve.moveTo(10, 10); curve.cubicTo(200, 0, 0, 300, 300, 300);
               p.setStyle(SkPaint::kStroke_Style); p.setStrokeWidth(3); c->drawPath(curve, p); break; }
    case 20: c->save(); c->translate(100.4f, 0); c->scale(1.06f, 1.06f);
             c->drawImage(gpuCover, 0, 0, SkSamplingOptions(SkFilterMode::kLinear)); c->restore(); break;
    case 21: p.setBlendMode(SkBlendMode::kSrc); p.setColor(0x80FF0000); c->drawRect({0, 0, 100, 100}, p); break;
    case 22: { SkPaint a; a.setColor(0xFF00FF00); a.setAntiAlias(true);
               for (int i = 0; i < 120; i++) c->drawCircle(120 + i % 12 * 80, 80 + i / 12 * 58, 10, a); break; }
    }
}

int main(int argc, char** argv) {
    gOut = argc > 1 ? argv[1] : "spv";
    void* lib = dlopen("libvulkan.so.1", RTLD_NOW);
    if (!lib) { puts("no libvulkan"); return 1; }
    gGetInstanceProc = (PFN_vkGetInstanceProcAddr)dlsym(lib, "vkGetInstanceProcAddr");
    auto createInstance = (PFN_vkCreateInstance)gGetInstanceProc(nullptr, "vkCreateInstance");
    VkApplicationInfo app = {VK_STRUCTURE_TYPE_APPLICATION_INFO, nullptr, "probe", 0, "probe", 0, VK_API_VERSION_1_0};
    VkInstanceCreateInfo ici = {VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, nullptr, 0, &app, 0, nullptr, 0, nullptr};
    VkInstance instance;
    if (createInstance(&ici, nullptr, &instance) != VK_SUCCESS) { puts("no instance"); return 1; }
#define IPROC(n) auto n = (PFN_##n)gGetInstanceProc(instance, #n)
    IPROC(vkEnumeratePhysicalDevices); IPROC(vkCreateDevice); IPROC(vkGetDeviceProcAddr);
    IPROC(vkGetPhysicalDeviceQueueFamilyProperties); IPROC(vkGetPhysicalDeviceMemoryProperties);
    IPROC(vkGetPhysicalDeviceProperties);
    uint32_t count = 1;
    VkPhysicalDevice phys;
    vkEnumeratePhysicalDevices(instance, &count, &phys);
    VkPhysicalDeviceProperties props;
    vkGetPhysicalDeviceProperties(phys, &props);
    printf("device: %s\n", props.deviceName);
    float priority = 1;
    VkDeviceQueueCreateInfo qci = {VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, nullptr, 0, 0, 1, &priority};
    VkPhysicalDeviceFeatures features = {};
    VkDeviceCreateInfo dci = {VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, nullptr, 0, 1, &qci, 0, nullptr, 0, nullptr, &features};
    VkDevice device;
    if (vkCreateDevice(phys, &dci, nullptr, &device) != VK_SUCCESS) { puts("no device"); return 1; }
    gRealCreateShaderModule = (PFN_vkCreateShaderModule)vkGetDeviceProcAddr(device, "vkCreateShaderModule");
    auto getDeviceQueue = (PFN_vkGetDeviceQueue)vkGetDeviceProcAddr(device, "vkGetDeviceQueue");
    VkQueue queue;
    getDeviceQueue(device, 0, 0, &queue);

    skgpu::VulkanExtensions extensions;
    GrVkBackendContext backend;
    backend.fInstance = instance;
    backend.fPhysicalDevice = phys;
    backend.fDevice = device;
    backend.fQueue = queue;
    backend.fGraphicsQueueIndex = 0;
    backend.fMaxAPIVersion = VK_API_VERSION_1_0;
    backend.fVkExtensions = &extensions;
    backend.fDeviceFeatures = &features;
    backend.fMemoryAllocator = sk_make_sp<SimpleAllocator>(phys, device, vkGetDeviceProcAddr,
                                                           vkGetPhysicalDeviceMemoryProperties);
    backend.fGetProc = [&](const char* name, VkInstance inst, VkDevice dev) -> PFN_vkVoidFunction {
        if (!strcmp(name, "vkCreateShaderModule")) return (PFN_vkVoidFunction)DumpShaderModule;
        if (dev != VK_NULL_HANDLE) return vkGetDeviceProcAddr(dev, name);
        return gGetInstanceProc(inst, name);
    };
    sk_sp<GrDirectContext> ctx = GrDirectContext::MakeVulkan(backend);
    if (!ctx) { puts("no Skia context"); return 1; }
    sk_sp<SkFontMgr> fonts = SkFontMgr_New_Custom_Directory("/usr/share/fonts/truetype/dejavu/");
    sk_sp<SkTypeface> face = fonts->legacyMakeTypeface("DejaVu Sans", SkFontStyle());
    sk_sp<SkSurface> surface = SkSurfaces::RenderTarget(ctx.get(), skgpu::Budgeted::kNo,
                                                        SkImageInfo::MakeN32Premul(1280, 720));
    if (!surface) { puts("no surface"); return 1; }
    for (int step = 0; step <= 22; step++) {
        int before = gModules;
        Scene(surface->getCanvas(), face, ctx.get(), step);
        ctx->flushAndSubmit(surface.get(), GrSyncCpu::kYes);
        printf("step %d: modules %d..%d\n", step, before, gModules - 1);
    }
    printf("%d modules\n", gModules);
    return 0;
}
