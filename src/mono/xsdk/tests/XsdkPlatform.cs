// An Avalonia platform of xsdk's own, for one full-screen window drawn by Skia on the CPU. It replaces the headless
// platform, which hands every render a new framebuffer: Avalonia's compositor then draws the window into a layer of its
// own and copies the whole layer over the new framebuffer each frame (a 1280x720 SrcOver of 42 ms on the console).
//
// Here the window keeps one framebuffer for its life, and its render target says so (RetainsFrameContents and
// PreviousFrameIsRetained). The compositor then draws straight into it, and only the parts that changed since the last
// frame. The framebuffer is native memory at a fixed address, which the caller presents as it is.
//
// Rendering happens only when the caller asks (XsdkPlatform.Render), on its own thread, so a frame is: run the
// dispatcher's jobs (layout, animation, input), Render, present Framebuffer. Animations take their time from the render
// timer's stopwatch, so they move at their own speed however fast frames come.
//
// Built for Avalonia 12.2.1 against its public interfaces, several of them marked [PrivateApi] or [Unstable].
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using Avalonia.Rendering;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;

public static class XsdkPlatform
{
    // Renders only when Render calls it: no thread, no dispatcher timer.
    sealed class ManualRenderTimer : IRenderTimer
    {
        readonly Stopwatch clock = Stopwatch.StartNew();
        public Action<TimeSpan> Tick { get; set; }
        public bool RunsInBackground => false;
        public void Fire() => Tick?.Invoke(clock.Elapsed);
    }

    sealed class WindowingPlatform : IWindowingPlatform
    {
        public IWindowImpl CreateWindow() => Window ??= new XsdkWindowImpl(width, height);
        public ITopLevelImpl CreateEmbeddableTopLevel() => throw new PlatformNotSupportedException();
        public IWindowImpl CreateEmbeddableWindow() => throw new PlatformNotSupportedException();
        public ITrayIconImpl CreateTrayIcon() => null;
        public void GetWindowsZOrder(ReadOnlySpan<IWindowImpl> windows, Span<long> zOrder) => zOrder.Clear();
    }

    static int width, height;
    static IPlatformGraphics graphics;
    static readonly ManualRenderTimer timer = new();
    internal static Compositor Compositor { get; private set; }

    // The one window: the first one the app creates. Later ones share it.
    public static XsdkWindowImpl Window { get; private set; }

    // gpu: the GPU to draw with (XsdkGpu.cs), or null to draw on the CPU into the window's framebuffer.
    public static AppBuilder UseXsdk(this AppBuilder builder, int screenWidth, int screenHeight, IPlatformGraphics gpu = null)
    {
        width = screenWidth;
        height = screenHeight;
        graphics = gpu;
        return builder.UseStandardRuntimePlatformSubsystem().UseWindowingSubsystem(Initialize, "Xsdk");
    }

    static void Initialize()
    {
        AvaloniaLocator.CurrentMutable
            .Bind<ICursorFactory>().ToConstant(new CursorFactory())
            .Bind<IPlatformSettings>().ToSingleton<DefaultPlatformSettings>()
            .Bind<IPlatformIconLoader>().ToConstant(new IconLoader())
            .Bind<IKeyboardDevice>().ToConstant(new KeyboardDevice())
            .Bind<IRenderLoop>().ToConstant(RenderLoop.FromTimer(timer))
            .Bind<IWindowingPlatform>().ToConstant(new WindowingPlatform())
            .Bind<PlatformHotkeyConfiguration>().ToSingleton<PlatformHotkeyConfiguration>()
            .Bind<KeyGestureFormatInfo>().ToConstant(new KeyGestureFormatInfo(new Dictionary<Key, string>()));
        Compositor = new Compositor(graphics);
    }

    // Renders what changed since the last frame into the window's framebuffer.
    public static void Render() => timer.Fire();

    // Renders on a thread of its own, one frame at a time, as Avalonia's desktop platforms do: Begin starts a render
    // (and then `after`, the present) there and returns, End waits for it. The caller runs the dispatcher's jobs for
    // the next frame meanwhile: layout, animations and the next commit, which the compositor queues for the render
    // after. The server compositor renders under its own lock, so the few synchronous renders Avalonia makes on the
    // UI thread (a window shown or closed) can't overlap one here.
    public sealed class RenderThread
    {
        readonly Thread thread;
        // Events, not SemaphoreSlims: a SemaphoreSlim spins (Thread.Yield, a kernel call) before it blocks.
        readonly AutoResetEvent go = new(false), done = new(false);
        readonly Stopwatch part = new();
        readonly int hardwareThread;
        Action<long> after;
        Exception failure;

        [DllImport("__Internal")] static extern int xenon_thread_move(int hardwareThread);

        // hardwareThread: the hardware thread (0-5) to render on, or -1 to stay on the creator's. The kernel never
        // moves a thread, and a new one starts on its creator's: without a move the render thread takes turns with
        // the UI thread on one hardware thread and the two don't overlap at all.
        public RenderThread(int hardwareThread = -1)
        {
            this.hardwareThread = hardwareThread;
            thread = new Thread(Loop) { IsBackground = true, Name = "Avalonia render" };
            thread.Start();
        }

        // The batch the UI thread committed last, until the render thread takes it (Avalonia keeps it private).
        static readonly System.Reflection.FieldInfo pendingBatch = typeof(Compositor).GetField(
            "_pendingBatch", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        // Starts a render; then after(render microseconds) runs on the render thread. Returns once the render has
        // taken the batch the UI thread committed: Avalonia's MediaContext commits nothing more while a batch waits,
        // and hears it was taken through a job it posts. Without the wait, jobs shorter than the render's start ran
        // before that job came, committed nothing, and every other render had nothing new to draw.
        public void Begin(Action<long> after)
        {
            this.after = after;
            go.Set();
            if (pendingBatch?.GetValue(Compositor) is Avalonia.Rendering.Composition.Transport.CompositionBatch batch)
                batch.Processed.Wait(1000);
        }

        bool finished;

        // Waits for the render Begin started to finish, without End's bookkeeping, for a caller that wants the
        // render done before it goes on (End then returns at once).
        public void Finish()
        {
            if (!finished)
                done.WaitOne();
            finished = true;
        }

        // Waits for the render Begin started (and its after); rethrows what either threw.
        public void End()
        {
            if (!finished)
                done.WaitOne();
            finished = false;
            if (failure is Exception e)
            {
                failure = null;
                throw new InvalidOperationException("render thread failed", e);
            }
        }

        void Loop()
        {
            if (hardwareThread >= 0 && xenon_thread_move(hardwareThread) is int status && status != 0)
                Console.WriteLine($"render thread: xenon_thread_move({hardwareThread}) failed: 0x{status:X8}");
            for (;;)
            {
                go.WaitOne();
                try
                {
                    part.Restart();
                    timer.Fire();
                    after?.Invoke(part.Elapsed.Ticks / 10);
                }
                catch (Exception e)
                {
                    failure = e;
                }
                done.Set();
            }
        }
    }

    sealed class CursorFactory : ICursorFactory
    {
        sealed class Cursor : ICursorImpl
        {
            public void Dispose() { }
        }

        public ICursorImpl GetCursor(StandardCursorType cursorType) => new Cursor();
        public ICursorImpl CreateCursor(Avalonia.Media.Imaging.Bitmap cursor, PixelPoint hotSpot) => new Cursor();
    }

    sealed class IconLoader : IPlatformIconLoader
    {
        sealed class Icon : IWindowIconImpl
        {
            public void Save(System.IO.Stream outputStream) { }
        }

        public IWindowIconImpl LoadIcon(string fileName) => new Icon();
        public IWindowIconImpl LoadIcon(System.IO.Stream stream) => new Icon();
        public IWindowIconImpl LoadIcon(IBitmapImpl bitmap) => new Icon();
    }
}

public sealed class XsdkWindowImpl : IWindowImpl, IFramebufferPlatformSurface
{
    // The framebuffer as Skia sees it on each render. Disposing it ends the render: the frame is complete.
    sealed class Locked : ILockedFramebuffer
    {
        readonly XsdkWindowImpl owner;
        public Locked(XsdkWindowImpl owner) => this.owner = owner;
        public nint Address => owner.Framebuffer;
        public PixelSize Size => owner.PixelSize;
        public int RowBytes => owner.RowBytes;
        public Vector Dpi => new(96, 96);
        public PixelFormat Format => PixelFormat.Bgra8888;
        public AlphaFormat AlphaFormat => AlphaFormat.Premul;
        public void Dispose() => owner.Frames++;
    }

    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly IKeyboardDevice keyboard;
    readonly Screens screens;

    // The TV, as the one screen.
    sealed class Screens : ScreensBase<int, PlatformScreen>
    {
        sealed class Tv : PlatformScreen
        {
            public Tv(PixelSize size) : base(new PlatformHandle(1, "XSDK"))
            {
                Scaling = 1;
                Bounds = WorkingArea = new PixelRect(size);
                IsPrimary = true;
            }
        }

        readonly PixelSize size;
        public Screens(PixelSize size) => this.size = size;
        protected override IReadOnlyList<int> GetAllScreenKeys() => new[] { 1 };
        protected override PlatformScreen CreateScreenFromKey(int key) => new Tv(size);
    }

    // Bgra8888, premultiplied, 128-byte aligned rows (a Xenon cache line).
    public nint Framebuffer { get; }
    public PixelSize PixelSize { get; }
    public int RowBytes { get; }
    // How many renders have completed.
    public int Frames { get; private set; }
    // A render drawn on the GPU completed (XsdkGpu.cs).
    internal void FrameDone() => Frames++;

    internal unsafe XsdkWindowImpl(int width, int height)
    {
        PixelSize = new PixelSize(width, height);
        RowBytes = (width * 4 + 127) & ~127;
        Framebuffer = (nint)NativeMemory.AlignedAlloc((nuint)(RowBytes * height), 128);
        new Span<byte>((void*)Framebuffer, RowBytes * height).Clear();
        ClientSize = new Size(width, height);
        Surfaces = new IPlatformRenderSurface[] { this };
        keyboard = AvaloniaLocator.Current.GetRequiredService<IKeyboardDevice>();
        MouseDevice = new MouseDevice();
        screens = new Screens(PixelSize);
    }

    public IFramebufferRenderTarget CreateFramebufferRenderTarget() => new FuncFramebufferRenderTarget(
        (IRenderTarget.RenderTargetSceneInfo _, out FramebufferLockProperties properties) =>
        {
            // After the first render the buffer holds the last frame, so only what changed is drawn.
            properties = new FramebufferLockProperties(PreviousFrameIsRetained: Frames > 0);
            return new Locked(this);
        },
        retainsFrameContents: true);

    // Input from the title's own controller code, as keys.
    public void KeyPress(Key key) =>
        Input?.Invoke(new RawKeyEventArgs(keyboard, (ulong)clock.ElapsedMilliseconds, InputRoot, RawKeyEventType.KeyDown, key, RawInputModifiers.None, PhysicalKey.None, null));

    public void KeyRelease(Key key) =>
        Input?.Invoke(new RawKeyEventArgs(keyboard, (ulong)clock.ElapsedMilliseconds, InputRoot, RawKeyEventType.KeyUp, key, RawInputModifiers.None, PhysicalKey.None, null));

    // The screen's size is fixed: Resize and the scaling never change it.
    public Size ClientSize { get; }
    public Size? FrameSize => null;
    public double RenderScaling => 1;
    public double DesktopScaling => 1;
    public IPlatformRenderSurface[] Surfaces { get; }
    public Action<RawInputEventArgs> Input { get; set; }
    public Action<ITopLevelImpl.PaintOptions?> Paint { get; set; }
    public Action<Size, WindowResizeReason> Resized { get; set; }
    public Action<double> ScalingChanged { get; set; }
    public Action<WindowTransparencyLevel> TransparencyLevelChanged { get; set; }
    public Compositor Compositor => XsdkPlatform.Compositor;
    public IInputRoot InputRoot { get; private set; }
    public IMouseDevice MouseDevice { get; }
    public Action Closed { get; set; }
    public Action LostFocus { get; set; }
    public WindowTransparencyLevel TransparencyLevel => WindowTransparencyLevel.None;
    public AcrylicPlatformCompensationLevels AcrylicCompensationLevels => new(1, 1, 1);
    public PixelPoint Position => default;
    public Action<PixelPoint> PositionChanged { get; set; }
    public Action Deactivated { get; set; }
    public Action Activated { get; set; }
    public IPlatformHandle Handle { get; } = new PlatformHandle(IntPtr.Zero, "XSDK");
    public Size MaxAutoSizeHint => ClientSize;
    public WindowState WindowState { get; set; } = WindowState.FullScreen;
    public bool WindowStateGetterIsUsable => true;
    public Action<WindowState> WindowStateChanged { get; set; }
    public Func<WindowCloseReason, bool> Closing { get; set; }
    public Action GotInputWhenDisabled { get; set; }
    public bool IsClientAreaExtendedToDecorations => false;
    public Action<bool> ExtendClientAreaToDecorationsChanged { get; set; }
    public bool NeedsManagedDecorations => false;
    public PlatformRequestedDrawnDecoration RequestedDrawnDecorations => default;
    public Thickness ExtendedMargins => default;
    public Thickness OffScreenMargin => default;

    public void SetInputRoot(IInputRoot inputRoot) => InputRoot = inputRoot;
    public Point PointToClient(PixelPoint point) => point.ToPoint(1);
    public PixelPoint PointToScreen(Point point) => PixelPoint.FromPoint(point, 1);
    public void SetCursor(ICursorImpl cursor) { }
    // Popups are drawn in the window's overlay layer.
    public IPopupImpl CreatePopup() => null;
    public void SetTransparencyLevelHint(IReadOnlyList<WindowTransparencyLevel> transparencyLevels) { }
    public void SetFrameThemeVariant(PlatformThemeVariant? themeVariant) { }
    public object TryGetFeature(Type featureType) => featureType == typeof(IScreenImpl) ? screens : null;
    public void Show(bool activate, bool isDialog)
    {
        if (activate)
            Dispatcher.UIThread.Post(() => Activated?.Invoke(), DispatcherPriority.Input);
    }

    public void Hide() { }
    public void Activate() => Dispatcher.UIThread.Post(() => Activated?.Invoke(), DispatcherPriority.Input);
    public void SetTopmost(bool value) { }
    public void Resize(Size clientSize, WindowResizeReason reason) { }
    public void Move(PixelPoint point) { }
    public void SetMinMaxSize(Size minSize, Size maxSize) { }
    public void SetTitle(string title) { }
    public void SetParent(IWindowImpl parent) { }
    public void SetEnabled(bool enable) { }
    public void SetSystemDecorations(bool enabled) { }
    public void SetWindowDecorations(WindowDecorations enabled) { }
    public void SetIcon(IWindowIconImpl icon) { }
    public void ShowTaskbarIcon(bool value) { }
    public void CanResize(bool value) { }
    public void SetCanMinimize(bool value) { }
    public void SetCanMaximize(bool value) { }
    public void BeginMoveDrag(PointerPressedEventArgs e) { }
    public void BeginResizeDrag(WindowEdge edge, PointerPressedEventArgs e) { }
    public void SetExtendClientAreaToDecorationsHint(bool extendIntoClientAreaHint) { }
    public void SetExtendClientAreaTitleBarHeightHint(double titleBarHeight) { }
    public void SetWindowManagerAddShadowHint(bool enabled) { }
    public void TakeFocus() { }
    public void SetHitTestVisible(bool isHitTestVisible) { }

    public unsafe void Dispose()
    {
        Closed?.Invoke();
        NativeMemory.AlignedFree((void*)Framebuffer);
    }
}
