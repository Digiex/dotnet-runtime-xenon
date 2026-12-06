// Avalonia drawn on the GPU: Skia's Ganesh on vulkan4xenon (CONSOLE.md, "Ganesh on the console"), drawing each frame
// into the swapchain image tests/xenon_display.c acquires (xenon_gpu_*), on the device that presents it. Pass it to
// UseXsdk (XsdkPlatform.cs): the compositor then draws through a GRContext instead of into the window's framebuffer.
//
// Avalonia.Skia makes a GPU context for its compositor only from its own kinds (OpenGL, Metal, its Vulkan platform),
// or from an ISkiaGpu, which is internal. Avalonia's Vulkan platform can't be used: it makes its own instance, device
// and swapchain through a loader, and its context interface has internal members. So this implements ISkiaGpu itself:
// it's compiled against a copy of Avalonia.Skia.dll with ISkiaGpu made public (the workspace's
// Publicize-Assembly.ps1), and runs against the real one, which Mono allows for an assembly that says
// IgnoresAccessChecksTo it.
//
// Frames: the compositor draws into a layer of its own (an offscreen GPU surface: the render target doesn't keep its
// contents, as a swapchain image doesn't), only where things changed, then draws the layer into the image. When the
// session ends, Skia flushes and submits, and the image is presented. vulkan4xenon replays its one queue in order, so
// the present needs no semaphore. Skia's GRContext is used on the render thread alone, under EnsureCurrent's lock.
//
// Built for Avalonia 12.2.1 and SkiaSharp 3.119, with XSDK_GPU defined.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using Avalonia.Rendering;
using Avalonia.Skia;
using SkiaSharp;

[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("Avalonia.Skia")]

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    sealed class IgnoresAccessChecksToAttribute : Attribute
    {
        public IgnoresAccessChecksToAttribute(string assemblyName) => AssemblyName = assemblyName;
        public string AssemblyName { get; }
    }
}

public sealed unsafe class XsdkGpu : ISkiaGpu, IPlatformGraphics
{
    [DllImport("__Internal")] static extern int xenon_gpu_open();
    [DllImport("__Internal")] static extern void xenon_gpu_handles(nint* handles);
    [DllImport("__Internal")] static extern nint xenon_gpu_proc(byte* name, nint instance, nint device);
    [DllImport("__Internal")] static extern int xenon_gpu_acquire(ulong* image);
    [DllImport("__Internal")] static extern int xenon_gpu_present(int index);
    [DllImport("__Internal")] static extern void xenon_gpu_wait_vblank();
    [DllImport("__Internal")] static extern void xenon_gpu_shader_counts(uint* counts);
    [DllImport("__Internal")] static extern void xenon_gpu_present_stats(uint* counts);

    const int OpenedWithDisplay = 0, OpenedWithoutDisplay = 1;
    const uint VkApiVersion10 = 1u << 22;
    const uint VkFormatB8G8R8A8Unorm = 44;
    const uint VkImageTilingOptimal = 0;
    const uint VkImageLayoutUndefined = 0;
    // COLOR_ATTACHMENT, and the transfer bits Skia wants on every image it wraps (check_image_info): the swapchain's
    // images are only drawn into, but a capture copies one out, which vulkan4xenon allows.
    const uint VkImageUsage = 0x10 | 0x1 | 0x2;
    const uint VkQueueFamilyIgnored = ~0u;
    const long ResourceCacheBytes = 64L << 20;

    readonly object gate = new();
    readonly Dictionary<ulong, SKSurface> surfaces = new();

    public GRContext GrContext { get; }
    public bool HasDisplay { get; }
    public int Width { get; }
    public int Height { get; }
    // The last frame's times in microseconds: the acquire, Skia's flush and submit, the present.
    public long AcquireUs { get; set; }
    public long FlushUs { get; set; }
    public long PresentUs { get; set; }
    // Set to read the next frame back (B8G8R8A8 rows, tightly packed) before it's presented; cleared once read.
    public byte[] CaptureNext { get; set; }
    // Whether the last frame was read back into CaptureNext's array.
    public bool CaptureDone { get; set; }

    XsdkGpu(int width, int height, bool hasDisplay)
    {
        Width = width;
        Height = height;
        HasDisplay = hasDisplay;
        nint* handles = stackalloc nint[4];
        xenon_gpu_handles(handles);
        var backend = new GRVkBackendContext
        {
            VkInstance = handles[0],
            VkPhysicalDevice = handles[1],
            VkDevice = handles[2],
            VkQueue = handles[3],
            GraphicsQueueIndex = 0,
            MaxAPIVersion = VkApiVersion10,
            GetProcedureAddress = Proc,
        };
        GrContext = GRContext.CreateVulkan(backend, new GRContextOptions { AvoidStencilBuffers = true })
            ?? throw new InvalidOperationException("GRContext.CreateVulkan failed");
        // Skia's default budget for cached textures and buffers is 256 MB, half the console's memory: covers and layers
        // past this are dropped and uploaded again when drawn.
        GrContext.SetResourceCacheLimit(ResourceCacheBytes);
    }

    static nint Proc(string name, nint instance, nint device)
    {
        int length = name.Length;
        byte* ascii = stackalloc byte[length + 1];
        for (int i = 0; i < length; i++)
            ascii[i] = (byte)name[i];
        ascii[length] = 0;
        return xenon_gpu_proc(ascii, instance, device);
    }

    // Opens the GPU and the display (vulkan4xenon's 1280x720), and makes Skia's context on it; null when there's no
    // GPU. Without a display (Xenia) frames are drawn and never shown.
    public static XsdkGpu Open()
    {
        int opened = xenon_gpu_open();
        Console.WriteLine($"xenon_gpu_open: {opened}");
        if (opened != OpenedWithDisplay && opened != OpenedWithoutDisplay)
            return null;
        return new XsdkGpu(1280, 720, opened == OpenedWithDisplay);
    }

    // Waits for a vblank past the one the last call returned at: called once a frame, frames keep the display's pace,
    // whether or not they drew anything.
    public void WaitForVblank() => xenon_gpu_wait_vblank();

    // Shaders xost compiled since the start, and shaders read back from vulkan4xenon's cache (game:\shaders).
    public (uint Compiled, uint Read) ShaderCounts()
    {
        uint* counts = stackalloc uint[2];
        xenon_gpu_shader_counts(counts);
        return (counts[0], counts[1]);
    }

    // The display's counts since the start (xsdk's): vblanks, frames flipped onto the screen, and vblanks that showed
    // the last frame again.
    public (uint Vblanks, uint Flips, uint Missed) PresentStats()
    {
        uint* counts = stackalloc uint[3];
        xenon_gpu_present_stats(counts);
        return (counts[0], counts[1], counts[2]);
    }

    // IPlatformGraphics: one context, shared by every window (there's one).
    public bool UsesSharedContext => true;
    public IPlatformGraphicsContext CreateContext() => this;
    public IPlatformGraphicsContext GetSharedContext() => this;

    // IPlatformGraphicsContext
    public bool IsLost => false;
    public IDisposable EnsureCurrent()
    {
        System.Threading.Monitor.Enter(gate);
        return new Unlock(gate);
    }

    sealed class Unlock : IDisposable
    {
        object gate;
        public Unlock(object gate) => this.gate = gate;
        public void Dispose()
        {
            if (gate != null)
                System.Threading.Monitor.Exit(gate);
            gate = null;
        }
    }

    public object TryGetFeature(Type featureType) => null;
    // The GPU lives as long as the title.
    public void Dispose() { }

    // ISkiaGpu
    public IPlatformGraphicsContext PlatformGraphicsContext => this;
    public bool IsReadyToCreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces) => true;
    public ISkiaGpuRenderTarget TryCreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
    {
        foreach (IPlatformRenderSurface surface in surfaces)
            if (surface is XsdkWindowImpl window)
                return new RenderTarget(this, window);
        return null;
    }

    public ISkiaSurface TryCreateSurface(PixelSize size, ISkiaGpuRenderSession session) => null;
    public IScopedResource<GRContext> TryGetGrContext() => new Scoped(GrContext, EnsureCurrent());

    sealed class Scoped : IScopedResource<GRContext>
    {
        readonly IDisposable current;
        public Scoped(GRContext value, IDisposable current)
        {
            Value = value;
            this.current = current;
        }

        public GRContext Value { get; }
        public void Dispose() => current.Dispose();
    }

    // The swapchain image as a Skia surface, made once for each image.
    SKSurface Surface(ulong image)
    {
        if (surfaces.TryGetValue(image, out SKSurface surface))
            return surface;
        var info = new GRVkImageInfo
        {
            Image = image,
            ImageTiling = VkImageTilingOptimal,
            ImageLayout = VkImageLayoutUndefined,
            Format = VkFormatB8G8R8A8Unorm,
            ImageUsageFlags = VkImageUsage,
            SampleCount = 1,
            LevelCount = 1,
            CurrentQueueFamily = VkQueueFamilyIgnored,
        };
        using var target = new GRBackendRenderTarget(Width, Height, info);
        surface = SKSurface.Create(GrContext, target, GRSurfaceOrigin.TopLeft, SKColorType.Bgra8888)
            ?? throw new InvalidOperationException("the swapchain image can't be wrapped as an SKSurface");
        surfaces[image] = surface;
        return surface;
    }

    sealed class RenderTarget : ISkiaGpuRenderTarget
    {
        readonly XsdkGpu gpu;
        readonly XsdkWindowImpl window;
        public RenderTarget(XsdkGpu gpu, XsdkWindowImpl window)
        {
            this.gpu = gpu;
            this.window = window;
        }

        public void Dispose() { }

        public ISkiaGpuRenderSession BeginRenderingSession(IRenderTarget.RenderTargetSceneInfo sceneInfo)
        {
            IDisposable current = gpu.EnsureCurrent();
            try
            {
                long start = Stopwatch.GetTimestamp();
                ulong image;
                int index = xenon_gpu_acquire(&image);
                if (index < 0)
                    throw new InvalidOperationException($"xenon_gpu_acquire returned {index}");
                gpu.AcquireUs = (long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                return new Session(gpu, window, gpu.Surface(image), index, current);
            }
            catch
            {
                current.Dispose();
                throw;
            }
        }
    }

    sealed class Session : ISkiaGpuRenderSession
    {
        readonly XsdkGpu gpu;
        readonly XsdkWindowImpl window;
        readonly int index;
        readonly IDisposable current;
        public Session(XsdkGpu gpu, XsdkWindowImpl window, SKSurface surface, int index, IDisposable current)
        {
            this.gpu = gpu;
            this.window = window;
            SkSurface = surface;
            this.index = index;
            this.current = current;
        }

        public GRContext GrContext => gpu.GrContext;
        public SKSurface SkSurface { get; }
        public double ScaleFactor => 1;
        public GRSurfaceOrigin SurfaceOrigin => GRSurfaceOrigin.TopLeft;

        public void Dispose()
        {
            try
            {
                long start = Stopwatch.GetTimestamp();
                SkSurface.Flush(true, false);
                if (gpu.CaptureNext is byte[] pixels)
                {
                    gpu.CaptureNext = null;
                    var info = new SKImageInfo(gpu.Width, gpu.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                    fixed (byte* p = pixels)
                    {
                        if (SkSurface.ReadPixels(info, (nint)p, gpu.Width * 4, 0, 0))
                            gpu.CaptureDone = true;
                    }
                }
                long flushed = Stopwatch.GetTimestamp();
                gpu.FlushUs = (long)Stopwatch.GetElapsedTime(start, flushed).TotalMicroseconds;
                int presented = xenon_gpu_present(index);
                gpu.PresentUs = (long)Stopwatch.GetElapsedTime(flushed).TotalMicroseconds;
                if (presented != 0)
                    throw new InvalidOperationException($"xenon_gpu_present returned {presented}");
                window.FrameDone();
            }
            finally
            {
                current.Dispose();
            }
        }
    }
}
