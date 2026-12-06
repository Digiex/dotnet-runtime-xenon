// How fast Avalonia animates on the console: scenes run for <seconds> each, drawn by XsdkPlatform.cs (Avalonia's
// compositor straight into one kept framebuffer) with Skia on the CPU and put on the screen by tests/xenon_display.c. A counter in the top
// right corner, drawn by Avalonia in every frame, shows the frame rate over the last second, the last frame's time and
// where it went; after the scenes, a table of every scene's results shows for <seconds>. The same numbers go to the
// log. A skips to the next scene and BACK ends the run.
//
// XsdkPlatform's render timer runs on a stopwatch, so Avalonia's animations move at their own speed however
// fast frames come; the scenes driven from code here take the time from a stopwatch too.
//
// Built with AvaloniaScene.cs (its SceneApp and Build), XsdkPlatform.cs and AVALONIA_XENON, linked with xenon_display.c
// (Run-Smoke -V4X -Extra xenon_display.c,xenon_display_shaders.c). Arguments: the out folder (a last frame of every
// scene goes there as <scene>.raw) and the seconds a scene runs (default 8).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

public static class AvaloniaBench
{
    const int Width = 1280, Height = 720, TexelBytes = 4;
    // The render thread's hardware thread (env:BENCH_RENDER_HW=n in app.txt; -1 keeps it on the UI thread's, 0).
    static readonly int RenderHardwareThread =
        int.TryParse(Environment.GetEnvironmentVariable("BENCH_RENDER_HW"), out int hw) ? hw : DefaultRenderHardwareThread;
#if BENCH_PC
    const int DefaultRenderHardwareThread = -1;
#else
    const int DefaultRenderHardwareThread = 1;
#endif
    // Whether the next frame's jobs run while the render thread draws; env:BENCH_OVERLAP=0 has the UI thread wait for
    // each render instead (CONSOLE.md compares the two).
    static readonly bool Overlap = Environment.GetEnvironmentVariable("BENCH_OVERLAP") != "0";
    const int OpenedWithDisplay = 0, OpenedWithoutDisplay = 1;
    // xsdk/kernel.h's INPUT_GAMEPAD_* buttons.
    const int Back = 0x0020, A = 0x1000;

#if BENCH_PC
    // On a PC, for comparison: there's no screen or controller, but a capture still reads the frame last presented.
    static IntPtr presentedPixels;
    static int presentedRowBytes;
    static int xenon_display_open(int width, int height) => OpenedWithoutDisplay;
    static int xenon_display_present(IntPtr pixels, int rowBytes, int capture)
    {
        presentedPixels = pixels;
        presentedRowBytes = rowBytes;
        return 0;
    }
    static int xenon_display_capture(byte[] pixels)
    {
        for (int y = 0; y < Height; y++)
            Marshal.Copy(presentedPixels + y * presentedRowBytes, pixels, y * Width * TexelBytes, Width * TexelBytes);
        return Width;
    }
    static void xenon_display_times(uint[] timesUs) => Array.Clear(timesUs);
    static void xenon_display_close() { }
    static int xenon_pad_buttons() => -1;
#else
    [DllImport("__Internal")] static extern int xenon_display_open(int width, int height);
    [DllImport("__Internal")] static extern int xenon_display_present(IntPtr pixels, int rowBytes, int capture);
    [DllImport("__Internal")] static extern int xenon_display_capture(byte[] pixels);
    [DllImport("__Internal")] static extern void xenon_display_times(uint[] timesUs);
    [DllImport("__Internal")] static extern void xenon_display_close();
    [DllImport("__Internal")] static extern int xenon_pad_buttons();
#endif

    sealed class Scene
    {
        public string Name;
        public string What;
        public Func<Control> Build;
        // Called each frame with the scene's seconds so far, for scenes driven from code.
        public Action<double> Update;
        // Avalonia animations the scene starts on its controls, stopped as it ends.
        public Action<Control, CancellationToken> Animate;
        // Called as the scene ends: a line of the scene's own numbers for the log, or null.
        public Func<string> Report;
        // Run only when asked for by name (the third argument).
        public bool Variant;
        // The scene takes the controller's input itself: A doesn't skip it (BACK still ends the run).
        public bool OwnsPad;
    }

    // One scene's frames: whole frame times in milliseconds, and the sums of each part in microseconds.
    sealed class Result
    {
        public string Name;
        public readonly List<double> FrameMs = new();
        public double Seconds;
        public long JobsUs, RenderUs, CopyUs, AcquireUs, GpuUs, PresentUs;
        public int IdleFrames;
        // On the GPU, the passes whose render presented a frame (a frame that changes nothing presents nothing), and
        // their parts' sums: what moving frames cost, without the idle passes between them.
        public readonly List<double> PresentedMs = new();
        public long PresentedJobsUs, PresentedRenderUs, PresentedGpuUs;
        public int Frames => FrameMs.Count;
        public double Fps => Frames / Seconds;
        public double Percentile(double p)
        {
            if (Frames == 0)
                return 0;
            var sorted = FrameMs.OrderBy(x => x).ToList();
            return sorted[Math.Min(Frames - 1, (int)(p * Frames))];
        }
    }

    // Work on another thread while the scenes run, as a dashboard has (env:BENCH_LOAD in app.txt): "alloc" builds and
    // drops a library's worth of strings, lists and dictionaries each round, so the collector runs as the UI draws;
    // "alloc-reuse" does the same work with its dictionary and list kept and cleared; "cpu" computes rows of a Mandelbrot
    // set and allocates nothing; "int" mixes integers in registers, storing nothing.
    // env:BENCH_LOAD_HW picks its hardware thread (default 2, the second core's; the UI thread is on 0 and the render
    // thread on 1).
    static class BackgroundLoad
    {
        public static readonly string Kind = Environment.GetEnvironmentVariable("BENCH_LOAD");
        static readonly int HardwareThread =
            int.TryParse(Environment.GetEnvironmentVariable("BENCH_LOAD_HW"), out int hw) ? hw : 2;
        static long rounds;
        public static long Rounds => Interlocked.Read(ref rounds);

        [DllImport("__Internal")] static extern int xenon_thread_move(int hardwareThread);

        public static void Start()
        {
            if (Kind != "alloc" && Kind != "alloc-reuse" && Kind != "cpu" && Kind != "int")
                return;
            Console.WriteLine($"background load: {Kind} on hardware thread {HardwareThread}");
            new Thread(Run) { IsBackground = true, Name = "background load" }.Start();
        }

        static void Run()
        {
#if !BENCH_PC
            if (HardwareThread >= 0)
                Console.WriteLine($"background load: xenon_thread_move({HardwareThread}) returned {xenon_thread_move(HardwareThread)}");
#endif
            double sink = 0;
            for (int round = 0; ; round++)
            {
                sink += Kind switch
                {
                    "alloc" => Library(round, new Dictionary<string, string>(), new List<string>()),
                    "alloc-reuse" => Library(round, ReusedByKey, ReusedNames),
                    "cpu" => MandelbrotRows(round),
                    _ => IntegerMix(round),
                };
                Interlocked.Increment(ref rounds);
            }
        }

        // "alloc-reuse" keeps one dictionary and list and clears them each round. A new 500-entry dictionary's entries
        // array is over SGen's 8000-byte limit, so it starts in the old generation; dead, it keeps the round's young
        // strings alive through every nursery collection until the next major one (CONSOLE.md).
        static readonly Dictionary<string, string> ReusedByKey = new Dictionary<string, string>();
        static readonly List<string> ReusedNames = new List<string>();

        // A dashboard's library refresh: 500 titles' names and keys, a lookup by key, a sorted list and a joined text.
        static double Library(int round, Dictionary<string, string> byKey, List<string> names)
        {
            byKey.Clear();
            names.Clear();
            for (int i = 0; i < 500; i++)
            {
                string name = $"Title {(i * 7919 + round) % 1000} ({i})";
                names.Add(name);
                byKey[$"{i:X8}"] = name;
            }
            names.Sort(StringComparer.Ordinal);
            int found = 0;
            for (int i = 0; i < 500; i += 3)
                found += byKey.TryGetValue($"{i:X8}", out string value) ? value.Length : 0;
            return found + string.Join(", ", names).Length;
        }

        // Integer work the JIT keeps in registers, with no stores (unlike MandelbrotRows, whose doubles live on the stack).
        static double IntegerMix(int round)
        {
            uint x = (uint)round | 1, sum = 0;
            for (int i = 0; i < 200000; i++)
            {
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                sum += x;
            }
            return sum;
        }

        // 16 rows of a 256-wide Mandelbrot set, 64 iterations at most.
        static double MandelbrotRows(int round)
        {
            int inside = 0;
            for (int y = 0; y < 16; y++)
            {
                double ci = ((round * 16 + y) % 256) / 128.0 - 1;
                for (int x = 0; x < 256; x++)
                {
                    double cr = x / 128.0 - 1.5, zr = 0, zi = 0;
                    int n = 0;
                    while (n < 64 && zr * zr + zi * zi < 4)
                    {
                        double t = zr * zr - zi * zi + cr;
                        zi = 2 * zr * zi + ci;
                        zr = t;
                        n++;
                    }
                    inside += n == 64 ? 1 : 0;
                }
            }
            return inside;
        }
    }

    static Animation Loop(double seconds, AvaloniaProperty property, object from, object to, bool alternate = false) => new Animation
    {
        Duration = TimeSpan.FromSeconds(seconds),
        IterationCount = IterationCount.Infinite,
        PlaybackDirection = alternate ? PlaybackDirection.Alternate : PlaybackDirection.Normal,
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(property, from) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(property, to) } },
        },
    };

    static IBrush Gradient(Color from, Color to) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(from, 0), new GradientStop(to, 1) },
    };

    static Border Card(string title, double width, double height, Color from, Color to) => new Border
    {
        Width = width,
        Height = height,
        CornerRadius = new CornerRadius(12),
        Padding = new Thickness(16),
        Background = Gradient(from, to),
        BoxShadow = BoxShadows.Parse("0 4 12 0 #80000000"),
        Child = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = title, Foreground = Brushes.White, FontSize = 20 },
                new TextBlock { Text = "Rounded, gradient, shadow", Foreground = Brushes.White },
            },
        },
    };

    static Color Hue(double degrees)
    {
        double h = ((degrees % 360) + 360) % 360 / 60, x = 1 - Math.Abs(h % 2 - 1);
        (double r, double g, double b) = h < 1 ? (1.0, x, 0.0) : h < 2 ? (x, 1.0, 0.0) : h < 3 ? (0.0, 1.0, x) : h < 4 ? (0.0, x, 1.0) : h < 5 ? (x, 0.0, 1.0) : (1.0, 0.0, x);
        return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }

    // Silverlight's ExponentialEase: EaseIn is (e^(kt) - 1) / (e^k - 1), EaseOut its mirror. Avalonia's own
    // ExponentialEaseOut is 1 - 2^(-10t), a different curve, so Silverdash's scroll (EaseOut, exponent 5) needs this.
    sealed class ExponentialEaseOut5 : Easing
    {
        const double K = 5;
        static readonly double Scale = Math.Exp(K) - 1;
        public override double Ease(double progress) => 1 - (Math.Exp(K * (1 - progress)) - 1) / Scale;
    }

    // Box fronts for the tiles scene, as Silverdash's ImageService gives them: decoded on a thread of their own (env
    // BENCH_COVERS_HW, default hardware thread 3), kept in a cache of 120 on the UI thread, the least recently asked
    // for dropped. The JPEGs (tests/make_covers.py, staged as game:\covers) are read into memory once; title i shows
    // file i % 24 but is decoded as its own.
    static class Covers
    {
        const int Kept = 120;
        static byte[][] files;
        static readonly Dictionary<int, LinkedListNode<(int Title, Bitmap Art)>> cache = new();
        static readonly LinkedList<(int Title, Bitmap Art)> order = new();
        static readonly Dictionary<int, List<Action<Bitmap>>> waiting = new();
        static readonly Queue<(int Title, int Width)> queue = new();
        static readonly SemaphoreSlim queued = new(0);
        public static int Decoded, Asked, Hits;
        public static long DecodeUs;
        public static Func<Bitmap, bool> InUse = _ => false;
        // Decoded at the tile's width (Bitmap.DecodeToWidth), so that the tile draws it unscaled.
        static int decodeWidth;
        // A scene starts with nothing kept, so that each decodes its own covers. What was kept isn't disposed here:
        // the last scene's tiles are still on the screen as the next scene is built.
        public static void Reset(int width)
        {
            decodeWidth = width;
            cache.Clear();
            order.Clear();
            waiting.Clear();
            Asked = Hits = Decoded = 0;
            DecodeUs = 0;
        }

#if !BENCH_PC
        [DllImport("__Internal")] static extern int xenon_thread_move(int hardwareThread);
#endif

        public static void Start()
        {
            if (files != null)
                return;
            string folder = Environment.GetEnvironmentVariable("BENCH_COVERS") ?? "/game:/covers";
            files = Directory.Exists(folder)
                ? Directory.GetFiles(folder, "*.jpg").OrderBy(f => f, StringComparer.Ordinal).Select(File.ReadAllBytes).ToArray()
                : Array.Empty<byte[]>();
            Console.WriteLine($"covers: {files.Length} from {folder}, {files.Sum(f => f.Length) / 1024} KB");
            if (files.Length > 0)
                new Thread(Decode) { IsBackground = true, Name = "covers" }.Start();
        }

        // On the UI thread: gives the title's cover at once if it's kept, or later, once decoded.
        public static void Ask(int title, Action<Bitmap> done)
        {
            Asked++;
            if (files.Length == 0)
                return;
            if (cache.TryGetValue(title, out var node))
            {
                Hits++;
                order.Remove(node);
                order.AddFirst(node);
                done(node.Value.Art);
                return;
            }
            if (waiting.TryGetValue(title, out var callbacks))
            {
                callbacks.Add(done);
                return;
            }
            waiting[title] = new List<Action<Bitmap>> { done };
            lock (queue)
                queue.Enqueue((title, decodeWidth));
            queued.Release();
        }

        static void Decode()
        {
#if !BENCH_PC
            int hw = int.TryParse(Environment.GetEnvironmentVariable("BENCH_COVERS_HW"), out int h) ? h : 3;
            if (hw >= 0)
                Console.WriteLine($"covers: xenon_thread_move({hw}) returned {xenon_thread_move(hw)}");
#endif
            var watch = new Stopwatch();
            for (;;)
            {
                queued.Wait();
                (int title, int width) item;
                lock (queue)
                    item = queue.Dequeue();
                watch.Restart();
                Bitmap art;
                using (var stream = new MemoryStream(files[item.title % files.Length], false))
                    art = item.width > 0 ? Bitmap.DecodeToWidth(stream, item.width, BitmapInterpolationMode.HighQuality) : new Bitmap(stream);
                Interlocked.Add(ref DecodeUs, watch.Elapsed.Ticks / 10);
                Interlocked.Increment(ref Decoded);
                Dispatcher.UIThread.Post(() => Arrived(item.title, item.width, art));
            }
        }

        static void Arrived(int title, int width, Bitmap art)
        {
            if (width != decodeWidth)
            {
                art.Dispose();
                return;
            }
            cache[title] = order.AddFirst((title, art));
            while (order.Count > Kept)
            {
                var oldest = order.Last;
                order.RemoveLast();
                cache.Remove(oldest.Value.Title);
                if (!InUse(oldest.Value.Art))
                    oldest.Value.Art.Dispose();
            }
            if (waiting.Remove(title, out var callbacks))
                foreach (var done in callbacks)
                    done(art);
        }
    }

    // Silverdash's library shelf (Silverdash360's Controls/TileGrid.cs and Modules/LibraryModule.cs, the cover view):
    // 300 titles in two rows of 176 by 232 tiles, 18 apart, on a Canvas moved by a TranslateTransform. The selection
    // steps a column every 180 ms, as a held D-pad repeats, to the end and back; the shelf scrolls to keep a column past
    // it in view, in 150 ms with Silverlight's exponential ease-out of exponent 5. As in TileGrid, a scroll makes the
    // tiles it shows (new ones, from a template as CoverTileTemplate builds them) and drops those it leaves, and the
    // selected tile grows 6% and shows an accent frame. Silverdash cached the tiles as bitmaps while moving
    // (BitmapCache: 75 ms a frame drawn, 29 ms kept, on Silverlight); Avalonia has no such cache and draws them.
    sealed class Shelf
    {
        const int Titles = 300, Lines = 2;
        const double TileWidth = 176, TileHeight = 232, Spacing = 18, Pad = 24, ViewWidth = 1184, Grow = 1.06;
        const double StepX = TileWidth + Spacing, StepY = TileHeight + Spacing, RepeatSeconds = 0.18;
        static readonly IBrush Panel = new SolidColorBrush(Color.FromRgb(0x24, 0x2A, 0x33));
        static readonly IBrush Accent = new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x10));
        static readonly IBrush SubText = new SolidColorBrush(Color.FromRgb(0xB8, 0xC0, 0xCC));
        static readonly Easing Ease = new ExponentialEaseOut5();

        readonly Canvas surface = new Canvas { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Width = Pad * 2 + (Titles / Lines) * StepX - Spacing, Height = Lines * StepY - Spacing };
        readonly TranslateTransform scroll = new TranslateTransform();
        readonly Dictionary<int, Grid> realized = new();
        CancellationTokenSource moving = new();
        // Parts left out or changed, to see what a frame's time goes to: "small" (covers decoded at the tile's width),
        // "low" and "nearest" (the covers' interpolation), "noart", "nocaption", "notext", "noopacity"; "dimparts" (a
        // dimmed tile's art and caption at 0.75 rather than the tile); "cached" (each tile kept as a bitmap, BitmapCache,
        // as Silverdash does while moving); "whole" (the scroll at whole pixels, set from Update with the same ease,
        // rather than an Avalonia animation).
        readonly HashSet<string> options;
        public Shelf(string options) => this.options = new HashSet<string>(options.Split(',', StringSplitOptions.RemoveEmptyEntries));
        int selected, direction = Lines, steps;
        double offset;
        public int TilesMade, TilesDropped, Scrolls;

        public Control Build()
        {
            Covers.Start();
            Covers.Reset(options.Contains("small") ? (int)TileWidth : 0);
            Covers.InUse = art => realized.Values.Any(tile => ((Image)tile.Children[0]).Source == art);
            surface.RenderTransform = scroll;
            Realize(offset, offset);
            SetSelected(selected, true);
            double height = Lines * StepY - Spacing + 32;
            return new Grid
            {
                Background = new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x1E)),
                Children =
                {
                    new TextBlock { Text = "Games", FontSize = 34, Foreground = Brushes.White, Margin = new Thickness(72, 40, 0, 0) },
                    new Border
                    {
                        Width = ViewWidth,
                        Height = height,
                        Margin = new Thickness(48, 110, 0, 0),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top,
                        Clip = new RectangleGeometry(new Rect(0, 0, ViewWidth, height)),
                        Padding = new Thickness(0, 16, 0, 0),
                        Child = surface,
                    },
                },
            };
        }

        double glideFrom, glideTo, glideStart = double.NegativeInfinity, now;

        public void Update(double t)
        {
            now = t;
            if (options.Contains("whole") && t - glideStart <= 0.15 + RepeatSeconds)
            {
                double p = Math.Min(1, (t - glideStart) / 0.15);
                scroll.X = -Math.Round(glideFrom + (glideTo - glideFrom) * Ease.Ease(p));
            }
            while (steps < (int)(t / RepeatSeconds))
            {
                steps++;
                int next = selected + direction;
                if (next < 0 || next >= Titles)
                {
                    direction = -direction;
                    next = selected + direction;
                }
                SetSelected(selected, false);
                selected = next;
                SetSelected(selected, true);
                ScrollToSelected();
            }
        }

        public void Stop() => moving.Cancel();

        public string Report() => $"tiles made {TilesMade}, dropped {TilesDropped}, {Scrolls} scrolls; covers asked {Covers.Asked}, " +
            $"kept {Covers.Hits}, decoded {Covers.Decoded} ({Covers.DecodeUs / Math.Max(1, Covers.Decoded) / 1000.0:F1} ms each)";

        static Point PositionOf(int index) => new Point(Pad + index / Lines * StepX, index % Lines * StepY);

        // TileGrid.ScrollTo: keeps one column past the selection in view, at whole pixels, and animates there.
        void ScrollToSelected()
        {
            double position = PositionOf(selected).X, total = surface.Width, lead = StepX;
            double target = offset;
            if (position - lead < target)
                target = position - lead;
            else if (position + TileWidth + lead > target + ViewWidth)
                target = position + TileWidth + lead - ViewWidth;
            target = Math.Round(Math.Max(0, Math.Min(target, total - ViewWidth)));
            if (target == offset)
                return;
            double from = offset;
            offset = target;
            Realize(Math.Min(from, target), Math.Max(from, target));
            Scrolls++;
            if (options.Contains("whole"))
            {
                (glideFrom, glideTo, glideStart) = (from, target, now);
                return;
            }
            moving.Cancel();
            moving = new CancellationTokenSource();
            scroll.X = -target;
            var step = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(150),
                Easing = Ease,
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(TranslateTransform.XProperty, -from) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(TranslateTransform.XProperty, -target) } },
                },
            };
            _ = step.RunAsync(surface, moving.Token);
        }

        // TileGrid.Realize: the tiles between the two offsets and a column either side; the rest are dropped.
        void Realize(double fromOffset, double toOffset)
        {
            int lineCount = (Titles + Lines - 1) / Lines;
            int firstLine = Math.Max(0, (int)Math.Floor((fromOffset - Pad - StepX) / StepX));
            int lastLine = Math.Min(lineCount - 1, (int)Math.Ceiling((toOffset - Pad + ViewWidth + StepX) / StepX));
            int first = firstLine * Lines, last = Math.Min(Titles - 1, (lastLine + 1) * Lines - 1);
            foreach (int index in realized.Keys.Where(i => i < first || i > last).ToList())
            {
                surface.Children.Remove(realized[index]);
                realized.Remove(index);
                TilesDropped++;
            }
            for (int index = first; index <= last; index++)
            {
                if (realized.ContainsKey(index))
                    continue;
                Grid tile = CoverTile(index);
                TilesMade++;
                Point at = PositionOf(index);
                Canvas.SetLeft(tile, at.X);
                Canvas.SetTop(tile, at.Y);
                surface.Children.Add(tile);
                realized.Add(index, tile);
                if (index == selected)
                    SetSelected(index, true);
            }
        }

        void SetSelected(int index, bool on)
        {
            if (!realized.TryGetValue(index, out Grid tile))
                return;
            tile.Children[^1].Opacity = on ? 1 : 0;
            var grow = (ScaleTransform)tile.RenderTransform;
            grow.ScaleX = grow.ScaleY = on ? Grow : 1;
            tile.ZIndex = on ? 1 : 0;
        }

        // CoverTileTemplate.Create: the box front over the panel colour, the name and a line under it on a gradient at
        // the bottom, and the selection frame last.
        Grid CoverTile(int index)
        {
            var art = new Image { Stretch = Stretch.UniformToFill, VerticalAlignment = VerticalAlignment.Top };
            if (options.Contains("low"))
                RenderOptions.SetBitmapInterpolationMode(art, BitmapInterpolationMode.LowQuality);
            else if (options.Contains("nearest"))
                RenderOptions.SetBitmapInterpolationMode(art, BitmapInterpolationMode.None);
            if (!options.Contains("noart"))
                Covers.Ask(index, bitmap => art.Source = bitmap);
            var tile = new Grid
            {
                Width = TileWidth,
                Height = TileHeight,
                Background = Panel,
                RenderTransform = new ScaleTransform(),
                RenderTransformOrigin = RelativePoint.Center,
                Opacity = index % 7 == 3 && !options.Contains("noopacity") && !options.Contains("dimparts") ? 0.75 : 1,
                CacheMode = options.Contains("cached") ? new BitmapCache() : null,
                Children =
                {
                    art,
                    new Border
                    {
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Background = new LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                            GradientStops = { new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Color.FromArgb(0xE0, 0, 0, 0), 0.55) },
                        },
                        Child = new StackPanel
                        {
                            Margin = new Thickness(10, 22, 10, 8),
                            Children =
                            {
                                new TextBlock { Text = $"Title {index * 7919 % 1000} ({index})", FontSize = 17, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis },
                                new TextBlock { Text = index % 7 == 3 ? "Not installed" : $"Installed, {index % 9 + 1}.{index % 10} GB", FontSize = 13, Foreground = SubText },
                            },
                        },
                    },
                    new Border { BorderBrush = Accent, BorderThickness = new Thickness(4), Opacity = 0 },
                },
            };
            if (index % 7 == 3 && options.Contains("dimparts"))
                art.Opacity = tile.Children[1].Opacity = 0.75;
            if (options.Contains("nocaption"))
                tile.Children.RemoveAt(1);
            else if (options.Contains("notext"))
                ((StackPanel)((Border)tile.Children[1]).Child).Children.Clear();
            return tile;
        }
    }

    // Silverdash's TileGrid itself (tests/TileGrid.cs, the port), as the library's cover view: 300 titles in two rows,
    // focused, moved by GamePad.cs's routed events. A script stands in for the controller, in a 12-second round: the
    // D-pad held right 4 s (a move each repeat), down and up taps, RT held 2 s (a page each repeat), the left stick held
    // left 3.5 s (moves that speed up), and A. Its "pad" variant takes the console's own controller instead.
    sealed class CoverGrid
    {
        const double TileWidth = 176, TileHeight = 232;

        readonly bool scripted;
        readonly GamePadInput pad = new();
        readonly CoverTiles tiles = new();
        Silverdash.Controls.TileGrid grid;
        TopLevel window;
        int invoked, edges;
        // grid-pad: polls, the ones the controller answered, and its last state.
        int polls, reads;
        GamePadState read;

        public CoverGrid(bool scripted) => this.scripted = scripted;

        public Control Build()
        {
            Covers.Start();
            Covers.Reset(0);
            Covers.InUse = tiles.Shows;
            Silverdash.Controls.TileGrid.TilesMade = 0;
            Silverdash.Controls.TileGrid.TileMakingMs = 0;
            grid = new Silverdash.Controls.TileGrid
            {
                TileWidth = TileWidth,
                TileHeight = TileHeight,
                Spacing = 18,
                Lines = 2,
                Direction = Silverdash.Controls.ScrollDirection.Horizontal,
                LeadTiles = 1,
                PadOutside = 24,
                TileTemplate = tiles,
                Width = 1184,
                Height = 2 * TileHeight + 18,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(72, 126, 0, 0),
            };
            grid.ItemInvoked += (_, _) => invoked++;
            grid.EdgeReached += (_, _) => edges++;
            grid.Items = Enumerable.Range(0, 300).Cast<object>().ToList();
            grid.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                window = TopLevel.GetTopLevel(grid);
                grid.Focus();
            });
            return new Grid
            {
                Background = new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x1E)),
                Children =
                {
                    new TextBlock { Text = "Games", FontSize = 34, Foreground = Brushes.White, Margin = new Thickness(72, 40, 0, 0) },
                    grid,
                },
            };
        }

        // The script's controller at t seconds into the scene.
        static GamePadState Script(double t)
        {
            double r = t % 12;
            var state = new GamePadState();
            if (r < 4)
                state.Buttons = GamePadState.DPadRight;
            else if (r >= 4.3 && r < 4.4)
                state.Buttons = GamePadState.DPadDown;
            else if (r >= 4.6 && r < 4.7)
                state.Buttons = GamePadState.DPadUp;
            else if (r >= 5 && r < 7)
                state.RightTrigger = 255;
            else if (r >= 7.5 && r < 11)
                state.LeftX = -32767;
            else if (r >= 11.5 && r < 11.6)
                state.Buttons = GamePadState.A;
            return state;
        }

        public void Update(double t)
        {
            if (window == null)
                return;
            GamePadState state;
            if (scripted)
                state = Script(t);
            else
            {
                polls++;
                if (!GamePadInput.ReadController(out state))
                    return;
                reads++;
                read = state;
            }
            pad.Update(state, window, Environment.TickCount64);
        }

        public string Report() =>
            $"focused {grid.HasFocus}, at {grid.SelectedIndex}; {grid.Scrolls} scrolls, tiles made {Silverdash.Controls.TileGrid.TilesMade} " +
            $"({Silverdash.Controls.TileGrid.TileMakingMs} ms), {grid.RealizedTiles} on the surface; pad: {pad.ButtonsDown} downs, " +
            $"{pad.Repeats} repeats, {pad.StickMoves} stick, {pad.TriggerMoves} trigger events; {invoked} invoked, {edges} edges; " +
            $"covers asked {Covers.Asked}, kept {Covers.Hits}, decoded {Covers.Decoded}" +
            (scripted ? "" : $"; controller answered {reads} of {polls} polls, last buttons 0x{read.Buttons:X4}, " +
                $"triggers {read.LeftTrigger}/{read.RightTrigger}, sticks {read.LeftX},{read.LeftY} {read.RightX},{read.RightY}");

    }

    // CoverTileTemplate (Silverdash's Controls/Tiles.cs) for the ported TileGrid: a box front from Covers over the panel
    // colour, the name and a line under it on a gradient, and a selection frame. Items are title numbers.
    sealed class CoverTiles : Silverdash.Controls.ITileTemplate
    {
        const double Grow = 1.06;
        static readonly IBrush Panel = new SolidColorBrush(Color.FromRgb(0x24, 0x2A, 0x33));
        static readonly IBrush Accent = new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x10));
        static readonly IBrush SubText = new SolidColorBrush(Color.FromRgb(0xB8, 0xC0, 0xCC));
        readonly HashSet<Image> shown = new();

        // Whether a cover is on a tile on screen (Covers.InUse).
        public bool Shows(Bitmap art) => shown.Any(image => image.Source == art);

        public Control Create(object item)
        {
            int index = (int)item;
            var art = new Image { Stretch = Stretch.UniformToFill, VerticalAlignment = VerticalAlignment.Top };
            art.AttachedToVisualTree += (_, _) => shown.Add(art);
            art.DetachedFromVisualTree += (_, _) => shown.Remove(art);
            Covers.Ask(index, bitmap => art.Source = bitmap);
            return new Grid
            {
                Background = Panel,
                RenderTransform = new ScaleTransform(),
                RenderTransformOrigin = RelativePoint.Center,
                Opacity = index % 7 == 3 ? 0.75 : 1,
                Children =
                {
                    art,
                    new Border
                    {
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Background = new LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                            GradientStops = { new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Color.FromArgb(0xE0, 0, 0, 0), 0.55) },
                        },
                        Child = new StackPanel
                        {
                            Margin = new Thickness(10, 22, 10, 8),
                            Children =
                            {
                                new TextBlock { Text = $"Title {index * 7919 % 1000} ({index})", FontSize = 17, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis },
                                new TextBlock { Text = index % 7 == 3 ? "Not installed" : $"Installed, {index % 9 + 1}.{index % 10} GB", FontSize = 13, Foreground = SubText },
                            },
                        },
                    },
                    new Border { BorderBrush = Accent, BorderThickness = new Thickness(4), Opacity = 0 },
                },
            };
        }

        // CoverTileTemplate.SetSelected: the frame shows and the tile grows; dimmer while the grid hasn't focus.
        public void SetSelected(Control tile, bool selected, bool focused)
        {
            var parts = ((Grid)tile).Children;
            parts[^1].Opacity = selected ? (focused ? 1 : 0.5) : 0;
            var grow = (ScaleTransform)tile.RenderTransform;
            grow.ScaleX = grow.ScaleY = selected && focused ? Grow : 1;
        }
    }

    // A list's rows (Silverdash's settings and file lists): a TileGrid of one column as wide as the grid, each row a
    // line of text on a panel that turns the accent colour when selected.
    sealed class ListRows : Silverdash.Controls.ITileTemplate
    {
        static readonly IBrush Panel = new SolidColorBrush(Color.FromArgb(0xA0, 0x24, 0x2A, 0x33));
        static readonly IBrush Accent = new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x10));
        static readonly IBrush SubText = new SolidColorBrush(Color.FromRgb(0xB8, 0xC0, 0xCC));

        public Control Create(object item) => new Border
        {
            Background = Panel,
            Padding = new Thickness(20, 0),
            Child = new DockPanel
            {
                Children =
                {
                    new TextBlock { Text = $"Option {(int)item % 4 + 1}", FontSize = 18, Foreground = SubText, VerticalAlignment = VerticalAlignment.Center, [DockPanel.DockProperty] = Dock.Right },
                    new TextBlock { Text = $"Setting {(int)item + 1}", FontSize = 22, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };

        public void SetSelected(Control tile, bool selected, bool focused) =>
            ((Border)tile).Background = selected ? (focused ? Accent : SubText) : Panel;
    }

    // Silverdash's hub (tests/Hub.cs, the port) with five sections, each a ported TileGrid: home and apps a row of
    // big tiles, games two rows of 300 covers, media two rows of 60, settings a list of 40 rows. Four wallpapers, one a
    // section as Silverdash's slots give them, made here as 1280x720 bitmaps. A script stands in for the controller in
    // a 16-second round: RB four times, 1.5 s apart from 0.5 s, once the hub has focus (each a slide, a fade and, for a
    // new section, a build); the D-pad held down in settings; LB three times 0.2 s apart (wallpaper fades cut short);
    // the D-pad held right in games; LB to home; two D-pad right taps, 0.5 s apart, then the D-pad held right from
    // home's second-last tile to its end (its repeats there stay in home: the hub's edge cooldown), and a last tap past
    // the end into games.
    sealed class HubScene
    {
        readonly GamePadInput pad = new();
        readonly CoverTiles covers = new();
        readonly ListRows rows = new();
        Silverdash.Pages.Hub hub;

        // Whether a cover is on one of the hub's tiles (Covers.InUse).
        public bool CoversShow(Bitmap art) => covers.Shows(art);
        TopLevel window;

        static unsafe IImage Wallpaper(int index)
        {
            var bitmap = new WriteableBitmap(new PixelSize(1280, 720), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (ILockedFramebuffer frame = bitmap.Lock())
            {
                Color a = Hue(index * 90 + 200), b = Hue(index * 90 + 280);
                double[] across = new double[1280], down = new double[720];
                for (int x = 0; x < 1280; x++)
                    across[x] = Math.Sin(x * 0.011 + index);
                for (int y = 0; y < 720; y++)
                    down[y] = Math.Cos(y * 0.017 - index);
                for (int y = 0; y < 720; y++)
                {
                    uint* row = (uint*)(frame.Address + y * frame.RowBytes);
                    for (int x = 0; x < 1280; x++)
                    {
                        double t = (x + y) / 2000.0, wave = 0.5 + 0.5 * across[x] * down[y];
                        double k = 0.35 + 0.45 * wave;
                        byte r = (byte)((a.R * (1 - t) + b.R * t) * k), g = (byte)((a.G * (1 - t) + b.G * t) * k), bl = (byte)((a.B * (1 - t) + b.B * t) * k);
                        row[x] = 0xFF000000u | (uint)r << 16 | (uint)g << 8 | bl;
                    }
                }
            }
            return bitmap;
        }

        public static Silverdash.Controls.HubSection Section(string id, string header, Func<Silverdash.Controls.TileGrid> grid) => new()
        {
            Id = id,
            Header = header,
            Build = section =>
            {
                section.Grid = grid();
                section.Grid.HorizontalAlignment = HorizontalAlignment.Left;
                section.Grid.VerticalAlignment = VerticalAlignment.Top;
                return section.Grid;
            },
        };

        public Silverdash.Controls.TileGrid CoverRow(int count, int lines, double width, double height) => new()
        {
            TileWidth = width,
            TileHeight = height,
            Spacing = 18,
            Lines = lines,
            LeadTiles = 1,
            PadOutside = 24,
            TileTemplate = covers,
            Width = 1152,
            Height = lines * (height + 18) - 18,
            Items = Enumerable.Range(0, count).Cast<object>().ToList(),
        };

        public Control Build()
        {
            AvaloniaBench.Covers.Start();
            AvaloniaBench.Covers.Reset(0);
            AvaloniaBench.Covers.InUse = covers.Shows;
            Silverdash.Controls.TileGrid.TilesMade = 0;
            Silverdash.Pages.Hub.Reset();
            Silverdash.Controls.Motion.CacheWhileScrolling = true;
            hub = new Silverdash.Pages.Hub(Sections(), MakeWallpapers());
            hub.AttachedToVisualTree += (_, _) => window = TopLevel.GetTopLevel(hub);
            return hub;
        }

        public static List<IImage> MakeWallpapers()
        {
            var watch = Stopwatch.StartNew();
            var wallpapers = Enumerable.Range(0, 4).Select(Wallpaper).ToList();
            Console.WriteLine($"hub: 4 wallpapers made in {watch.ElapsedMilliseconds} ms");
            return wallpapers;
        }

        // The five sections; invoked, when given, is what A on a section's item does (the section's id and the item).
        public List<Silverdash.Controls.HubSection> Sections(Action<string, object> invoked = null)
        {
            var sections = new List<Silverdash.Controls.HubSection>
            {
                Section("home", "home", () => CoverRow(4, 1, 260, 340)),
                Section("games", "games", () => CoverRow(300, 2, 176, 232)),
                Section("apps", "apps", () => CoverRow(20, 1, 220, 300)),
                Section("media", "media", () => CoverRow(60, 2, 176, 232)),
                Section("settings", "settings", () => new Silverdash.Controls.TileGrid
                {
                    TileWidth = 0,
                    TileHeight = 56,
                    Spacing = 6,
                    Lines = 1,
                    Direction = Silverdash.Controls.ScrollDirection.Vertical,
                    LeadTiles = 1,
                    TileTemplate = rows,
                    Width = 760,
                    Height = 490,
                    Items = Enumerable.Range(0, 40).Cast<object>().ToList(),
                }),
            };
            if (invoked != null)
                foreach (var section in sections)
                {
                    var build = section.Build;
                    section.Build = s =>
                    {
                        Control view = build(s);
                        s.Grid.ItemInvoked += (_, e) => invoked(s.Id, e.Item);
                        return view;
                    };
                }
            return sections;
        }

        static bool Tap(double r, double at) => r >= at && r < at + 0.1;

        static GamePadState Script(double t)
        {
            double r = t % 16;
            var state = new GamePadState();
            if (Tap(r, 0.5) || Tap(r, 2) || Tap(r, 3.5) || Tap(r, 5))
                state.Buttons = GamePadState.RightShoulder;
            else if (r >= 6 && r < 8)
                state.Buttons = GamePadState.DPadDown;
            else if (Tap(r, 8.5) || Tap(r, 8.7) || Tap(r, 8.9) || Tap(r, 12.5))
                state.Buttons = GamePadState.LeftShoulder;
            else if (r >= 10 && r < 12)
                state.Buttons = GamePadState.DPadRight;
            else if (Tap(r, 13) || Tap(r, 13.5) || r >= 14 && r < 15 || Tap(r, 15.5))
                state.Buttons = GamePadState.DPadRight;
            return state;
        }

        public void Update(double t)
        {
            if (window == null)
                return;
            // The script's clock starts at the first poll, after the scene's first frame (its JIT and layout).
            start ??= t;
            t -= start.Value;
            GamePadState state = Script(t);
            if (trace && state.Buttons != traced)
            {
                traced = state.Buttons;
                var target = GamePadInput.Target(window) as Control;
                Console.WriteLine($"hub {t:F2}s: buttons 0x{state.Buttons:X4} to {target?.GetType().Name} (attached {target?.IsAttachedToVisualTree()}), section {hub.Current}");
            }
            pad.Update(state, window, Environment.TickCount64);
        }

        // env:BENCH_HUB_TRACE=1: where each change of the script's buttons goes.
        static readonly bool trace = Environment.GetEnvironmentVariable("BENCH_HUB_TRACE") == "1";
        int traced;
        double? start;

        public string Report() =>
            $"section {hub.Current}, focused {(window?.FocusManager?.GetFocusedElement() as Control)?.GetType().Name}; {hub.Shows} shown, " +
            $"{hub.Slides} slides, {hub.Builds} built, {hub.EdgeMoves} by an edge, {hub.EdgesHeld} edge pushes held back; wallpaper fades {hub.Fades} begun, " +
            $"{hub.FadesDone} ended, {hub.FadesCut} cut short; tiles made {Silverdash.Controls.TileGrid.TilesMade}; pad {pad.ButtonsDown} downs, " +
            $"{pad.Repeats} repeats; covers decoded {AvaloniaBench.Covers.Decoded}";
    }

    // Silverdash's pages (tests/Pages.cs, the port): the hub as the first page, and stand-ins for two of its others, in
    // a PageFrame. A on a cover opens a title's page (its box front, name and a list of what can be done with it); A on
    // a settings row opens that group's page, a list whose rows open groups within it. B goes back, to the page made
    // again with its list's row selected again (BackSelection); the hub's sections outlive its pages. A script stands
    // in for the controller in a 20-second round, from the first poll:
    // 1. A on home's first cover; the D-pad held down in the title's list; B;
    // 2. RB to games, two D-pad right taps, A on that cover, a tap down, B;
    // 3. LB twice, to settings round the end; two taps down; A on that row; the D-pad held down; A on that row; B; B;
    // 4. RB, round the end to home.
    sealed class PagesScene
    {
        readonly GamePadInput pad = new();
        readonly HubScene hubParts = new();
        readonly CoverTiles covers = new();
        readonly ListRows rows = new();
        Silverdash.Pages.PageFrame frame;
        TopLevel window;
        double? start;
        // Rows the settings pages came back to (BackSelection), and titles opened.
        readonly List<string> arrivals = new();

        sealed class HubPage : Silverdash.Pages.XboxPage
        {
            public HubPage(IList<Silverdash.Controls.HubSection> sections, IList<IImage> wallpapers) =>
                Content = new Silverdash.Pages.Hub(sections, wallpapers);
        }

        // TitlePage's shape: the box front, the name, and a list of actions.
        sealed class TitlePage : Silverdash.Pages.XboxPage
        {
            readonly Silverdash.Controls.TileGrid actions;
            readonly PagesScene scene;

            public TitlePage(PagesScene scene)
            {
                this.scene = scene;
                actions = new Silverdash.Controls.TileGrid
                {
                    TileWidth = 0,
                    TileHeight = 56,
                    Spacing = 6,
                    Direction = Silverdash.Controls.ScrollDirection.Vertical,
                    TileTemplate = scene.rows,
                    Width = 640,
                    Height = 430,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                };
            }

            protected internal override void OnNavigatedTo(Silverdash.Pages.NavigationArgs e)
            {
                int id = int.Parse(e.Query["id"]);
                scene.arrivals.Add($"title {id}");
                var cover = (Control)scene.covers.Create(id);
                cover.Width = 300;
                cover.Height = 396;
                cover.VerticalAlignment = VerticalAlignment.Top;
                int row = Silverdash.Controls.BackSelection.Arrived(Address);
                actions.Items = Enumerable.Range(0, 12).Cast<object>().ToList();
                Silverdash.Controls.BackSelection.Restore(actions, ref row);
                Content = new Grid
                {
                    Background = new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x1E)),
                    Children =
                    {
                        new StackPanel
                        {
                            Margin = new Thickness(64, 40, 64, 0),
                            Spacing = 24,
                            Children =
                            {
                                new TextBlock { Text = $"Title {id * 7919 % 1000}", FontSize = 40, Foreground = Brushes.White },
                                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 40, Children = { cover, actions } },
                            },
                        },
                    },
                };
                Silverdash.Controls.FocusHelper.Focus(actions);
            }

            protected internal override void OnNavigatedFrom() => Silverdash.Controls.BackSelection.Leaving(Address, actions);
        }

        // SystemSettingsPage's shape: a group's rows, each opening a group within it.
        sealed class SettingsPage : Silverdash.Pages.XboxPage
        {
            readonly Silverdash.Controls.TileGrid list;
            readonly PagesScene scene;

            public SettingsPage(PagesScene scene)
            {
                this.scene = scene;
                list = new Silverdash.Controls.TileGrid
                {
                    TileWidth = 0,
                    TileHeight = 56,
                    Spacing = 6,
                    Direction = Silverdash.Controls.ScrollDirection.Vertical,
                    TileTemplate = scene.rows,
                    Width = 900,
                    Height = 500,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                };
                list.ItemInvoked += (_, e) => Frame.Navigate($"/Pages/SystemSettingsPage.xaml?group={Uri.EscapeDataString(group + "." + e.Item)}");
            }

            string group;

            protected internal override void OnNavigatedTo(Silverdash.Pages.NavigationArgs e)
            {
                group = e.Query["group"];
                int row = Silverdash.Controls.BackSelection.Arrived(Address);
                list.Items = Enumerable.Range(0, 30).Cast<object>().ToList();
                Silverdash.Controls.BackSelection.Restore(list, ref row);
                scene.arrivals.Add($"settings {group}{(e.Back ? $" back at row {list.SelectedIndex}" : "")}");
                Content = new Grid
                {
                    Background = new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x1E)),
                    Children =
                    {
                        new StackPanel
                        {
                            Margin = new Thickness(64, 40, 64, 0),
                            Spacing = 24,
                            Children =
                            {
                                new TextBlock { Text = $"Settings {group}", FontSize = 40, Foreground = Brushes.White },
                                list,
                            },
                        },
                    },
                };
                Silverdash.Controls.FocusHelper.Focus(list);
            }

            protected internal override void OnNavigatedFrom() => Silverdash.Controls.BackSelection.Leaving(Address, list);
        }

        public Control Build()
        {
            AvaloniaBench.Covers.Start();
            AvaloniaBench.Covers.Reset(0);
            AvaloniaBench.Covers.InUse = art => covers.Shows(art) || hubParts.CoversShow(art);
            Silverdash.Pages.Hub.Reset();
            Silverdash.Controls.Motion.CacheWhileScrolling = true;
            var wallpapers = HubScene.MakeWallpapers();
            var sections = hubParts.Sections((id, item) =>
            {
                if (id == "settings")
                    frame.Navigate($"/Pages/SystemSettingsPage.xaml?group={item}");
                else
                    frame.Navigate($"/Pages/TitlePage.xaml?id={item}");
            });
            frame = new Silverdash.Pages.PageFrame();
            frame.Register("/Pages/HubPage.xaml", () => new HubPage(sections, wallpapers));
            frame.Register("/Pages/TitlePage.xaml", () => new TitlePage(this));
            frame.Register("/Pages/SystemSettingsPage.xaml", () => new SettingsPage(this));
            frame.AttachedToVisualTree += (_, _) => window = TopLevel.GetTopLevel(frame);
            frame.Navigate("/Pages/HubPage.xaml");
            return frame;
        }

        static bool Tap(double r, double at) => r >= at && r < at + 0.1;

        static GamePadState Script(double t)
        {
            double r = t % 20;
            var state = new GamePadState();
            if (Tap(r, 0.5) || Tap(r, 6) || Tap(r, 10.5) || Tap(r, 13))
                state.Buttons = GamePadState.A;
            else if (r >= 1.5 && r < 2.5 || Tap(r, 7) || Tap(r, 9.5) || Tap(r, 9.8) || r >= 11.5 && r < 12.5)
                state.Buttons = GamePadState.DPadDown;
            else if (Tap(r, 3) || Tap(r, 7.5) || Tap(r, 14) || Tap(r, 15))
                state.Buttons = GamePadState.B;
            else if (Tap(r, 4) || Tap(r, 16))
                state.Buttons = GamePadState.RightShoulder;
            else if (Tap(r, 5) || Tap(r, 5.4))
                state.Buttons = GamePadState.DPadRight;
            else if (Tap(r, 8.5) || Tap(r, 8.9))
                state.Buttons = GamePadState.LeftShoulder;
            return state;
        }

        public void Update(double t)
        {
            if (window == null)
                return;
            start ??= t;
            pad.Update(Script(t - start.Value), window, Environment.TickCount64);
        }

        public string Report() =>
            $"page {frame.Page?.Address}, focused {(window?.FocusManager?.GetFocusedElement() as Control)?.GetType().Name}; pages made {frame.PagesMade}, " +
            $"{frame.Forwards} afresh, {frame.Backs} back; pad {pad.ButtonsDown} downs, {pad.Repeats} repeats; arrived: {string.Join("; ", arrivals)}";
    }

    static List<Scene> Scenes()
    {
        var scenes = new List<Scene>();

        // The controls of tests/AvaloniaScene.cs standing still: only the counter changes.
        scenes.Add(new Scene { Name = "static", What = "the control scene standing still", Build = AvaloniaScene.Build });

        // Small parts of the screen change: squares turning, each a RotateTransform animated by Avalonia.
        scenes.Add(new Scene
        {
            Name = "spin",
            What = "8 squares turning (Avalonia animations)",
            Build = () =>
            {
                var row = new WrapPanel { Margin = new Thickness(40, 120, 40, 0), ItemWidth = 150, ItemHeight = 150 };
                for (int i = 0; i < 8; i++)
                    row.Children.Add(new Border
                    {
                        Width = 100,
                        Height = 100,
                        CornerRadius = new CornerRadius(16),
                        Background = new SolidColorBrush(Hue(i * 45)),
                        RenderTransform = new RotateTransform(),
                    });
                return row;
            },
            Animate = (root, token) =>
            {
                int i = 0;
                foreach (Control square in ((Panel)root).Children)
                    _ = Loop(1.5 + 0.25 * i++, RotateTransform.AngleProperty, 0d, 360d).RunAsync(square, token);
            },
        });

        // Cards sliding back and forth across the screen, TranslateTransforms animated by Avalonia.
        scenes.Add(new Scene
        {
            Name = "slide",
            What = "5 cards sliding (Avalonia animations)",
            Build = () =>
            {
                var column = new StackPanel { Spacing = 16, Margin = new Thickness(40, 40, 0, 0) };
                for (int i = 0; i < 5; i++)
                    column.Children.Add(new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        RenderTransform = new TranslateTransform(),
                        Child = Card($"Card {i + 1}", 300, 104, Hue(120 + i * 30), Color.FromRgb(0x1E, 0x3A, 0x8A)),
                    });
                return column;
            },
            Animate = (root, token) =>
            {
                int i = 0;
                foreach (Control card in ((Panel)root).Children)
                    _ = Loop(2 + 0.3 * i++, TranslateTransform.XProperty, 0d, 860d, alternate: true).RunAsync(card, token);
            },
        });

        // A large part of the screen blending: a big card's opacity going up and down.
        scenes.Add(new Scene
        {
            Name = "fade",
            What = "an 800x440 card fading (Avalonia animation)",
            Build = () => new Border
            {
                Margin = new Thickness(0, 60, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Child = Card("Fading", 800, 440, Color.FromRgb(0x10, 0x7C, 0x10), Color.FromRgb(0x1E, 0x3A, 0x8A)),
            },
            Animate = (root, token) => _ = Loop(1.5, Visual.OpacityProperty, 0.1, 1.0, alternate: true).RunAsync(root, token),
        });

        // Text moving: a long list scrolling at 240 pixels a second, set from code.
        ScrollViewer scroller = null;
        scenes.Add(new Scene
        {
            Name = "scroll",
            What = "a 300-row list scrolling 240 px/s",
            Build = () =>
            {
                var rows = new StackPanel { Spacing = 2 };
                for (int i = 0; i < 300; i++)
                    rows.Children.Add(new DockPanel
                    {
                        Height = 36,
                        Background = i % 2 == 0 ? Brushes.WhiteSmoke : Brushes.White,
                        Children =
                        {
                            new Border { Width = 24, Height = 24, Margin = new Thickness(8, 0), CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Hue(i * 7)) },
                            new TextBlock { Text = $"Row {i + 1}: The quick brown fox jumps over the lazy dog", VerticalAlignment = VerticalAlignment.Center, FontSize = 16 },
                        },
                    });
                scroller = new ScrollViewer { Content = rows, Margin = new Thickness(40, 20, 420, 20) };
                return scroller;
            },
            Update = t => scroller.Offset = new Vector(0, t * 240 % Math.Max(1, scroller.Extent.Height - scroller.Viewport.Height)),
        });

        // Every pixel changing: the whole window's gradient turning through the hues, set from code.
        LinearGradientBrush wash = null;
        scenes.Add(new Scene
        {
            Name = "full",
            What = "the whole window's gradient changing",
            Build = () =>
            {
                wash = (LinearGradientBrush)Gradient(Hue(0), Hue(120));
                return new Border
                {
                    Background = wash,
                    Child = new TextBlock { Text = "Every pixel, every frame", FontSize = 48, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                };
            },
            Update = t =>
            {
                wash.GradientStops[0].Color = Hue(t * 90);
                wash.GradientStops[1].Color = Hue(t * 90 + 120);
            },
        });

        // Many small things moving: 120 dots on circles, their TranslateTransforms set from code.
        var dots = new List<(TranslateTransform move, double phase, double radius)>();
        scenes.Add(new Scene
        {
            Name = "dots",
            What = "120 dots circling",
            Build = () =>
            {
                dots.Clear();
                var canvas = new Canvas();
                for (int i = 0; i < 120; i++)
                {
                    var move = new TranslateTransform();
                    var dot = new Ellipse { Width = 20, Height = 20, Fill = new SolidColorBrush(Hue(i * 3)), RenderTransform = move };
                    Canvas.SetLeft(dot, 120 + i % 12 * 80);
                    Canvas.SetTop(dot, 80 + i / 12 * 58);
                    canvas.Children.Add(dot);
                    dots.Add((move, i * 0.37, 12 + i % 5 * 4));
                }
                return canvas;
            },
            Update = t =>
            {
                foreach ((TranslateTransform move, double phase, double radius) in dots)
                {
                    move.X = radius * Math.Cos(t * 3 + phase);
                    move.Y = radius * Math.Sin(t * 3 + phase);
                }
            },
        });

        // Silverdash's library shelf scrolling under its own image decoding (Shelf, Covers).
        // Its variants, run only when named "tiles-small,tiles-noart", leave out or change a part (Shelf's options).
        Shelf shelf = null;
        foreach (string variant in new[] { "", "small", "low", "nearest", "noart", "nocaption", "notext", "noopacity", "small,noopacity", "dimparts",
                     "whole", "whole,small", "cached", "cached,whole", "cached,whole,small",
                     "whole,dimparts", "cached,whole,dimparts", "cached,whole,noopacity" })
            scenes.Add(new Scene
            {
                Name = variant == "" ? "tiles" : "tiles-" + variant.Replace(',', '-'),
                What = "a Silverdash shelf of 300 covers stepping a column each 180 ms" + (variant == "" ? "" : $" ({variant})"),
                Variant = variant != "",
                Build = () => (shelf = new Shelf(variant)).Build(),
                Update = t => shelf.Update(t),
                Report = () =>
                {
                    shelf.Stop();
                    return shelf.Report();
                },
            });

        // TileGrid ported, moved by gamepad events (CoverGrid); "grid-pad" is moved by the console's controller, and
        // "grid-nocache" doesn't keep the tiles as bitmaps while they scroll.
        CoverGrid coverGrid = null;
        foreach ((string name, bool scripted, bool cache) in new[] { ("grid", true, true), ("grid-pad", false, true), ("grid-nocache", true, false) })
            scenes.Add(new Scene
            {
                Name = name,
                What = (scripted ? "Silverdash's TileGrid of 300 covers, moved by scripted gamepad events" : "Silverdash's TileGrid of 300 covers, moved by the controller") +
                    (cache ? "" : " (no bitmaps while scrolling)"),
                Variant = name != "grid",
                OwnsPad = !scripted,
                Build = () =>
                {
                    Silverdash.Controls.Motion.CacheWhileScrolling = cache;
                    return (coverGrid = new CoverGrid(scripted)).Build();
                },
                Update = t => coverGrid.Update(t),
                Report = () => coverGrid.Report(),
            });

        // Silverdash's pages and navigation, ported (PagesScene).
        PagesScene pagesScene = null;
        scenes.Add(new Scene
        {
            Name = "pages",
            What = "Silverdash's pages: the hub, a title's page and settings pages, A opening and B going back",
            Build = () => (pagesScene = new PagesScene()).Build(),
            Update = t => pagesScene.Update(t),
            Report = () => pagesScene.Report(),
        });

        // Silverdash's hub, ported (HubScene); "hub-nocache" fades sections in without keeping them as a bitmap.
        HubScene hubScene = null;
        foreach (bool cache in new[] { true, false })
            scenes.Add(new Scene
            {
                Name = cache ? "hub" : "hub-nocache",
                What = "Silverdash's hub: five sections sliding in, wallpapers fading, moved by scripted gamepad events" + (cache ? "" : " (no bitmap cache)"),
                Variant = !cache,
                Build = () =>
                {
                    Silverdash.Pages.Hub.CacheWhileFading = cache;
                    return (hubScene = new HubScene()).Build();
                },
                Update = t => hubScene.Update(t),
                Report = () => hubScene.Report(),
            });
        return scenes;
    }

    static TextBlock Hud(out Border box)
    {
        var text = new TextBlock { Foreground = Brushes.White, FontSize = 16, LineHeight = 22 };
        box = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 16, 16, 0),
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(0xC0, 0, 0, 0)),
            Width = 380,
            Child = text,
        };
        return text;
    }

    static Control Table(List<Result> results)
    {
        var grid = new Grid { Margin = new Thickness(60, 40), HorizontalAlignment = HorizontalAlignment.Left };
        string[] headers = { "Scene", "fps", "Mean ms", "95% ms", "Max ms", "Render ms", "Jobs ms" };
        foreach (string _ in headers)
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        for (int row = 0; row <= results.Count + 1; row++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        void Cell(int row, int column, string text, bool bold = false)
        {
            var block = new TextBlock { Text = text, FontSize = 22, Margin = new Thickness(0, 6, 36, 6), FontWeight = bold ? FontWeight.Bold : FontWeight.Normal };
            Grid.SetRow(block, row);
            Grid.SetColumn(block, column);
            grid.Children.Add(block);
        }
        Cell(0, 0, "Results", true);
        for (int c = 0; c < headers.Length; c++)
            Cell(1, c, headers[c], true);
        for (int i = 0; i < results.Count; i++)
        {
            Result r = results[i];
            int f = Math.Max(1, r.Frames);
            Cell(i + 2, 0, r.Name);
            Cell(i + 2, 1, r.Fps.ToString("F1"));
            Cell(i + 2, 2, r.FrameMs.DefaultIfEmpty(0).Average().ToString("F1"));
            Cell(i + 2, 3, r.Percentile(0.95).ToString("F1"));
            Cell(i + 2, 4, r.FrameMs.DefaultIfEmpty(0).Max().ToString("F1"));
            Cell(i + 2, 5, (r.RenderUs / f / 1000.0).ToString("F1"));
            Cell(i + 2, 6, (r.JobsUs / f / 1000.0).ToString("F1"));
        }
        return grid;
    }

    static void SaveRaw(string path, byte[] pixels)
    {
        using var file = File.Create(path);
        Span<byte> header = stackalloc byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, Width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.Slice(4), Height);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.Slice(8), 6);
        file.Write(header);
        file.Write(pixels, 0, Width * Height * TexelBytes);
    }

    // The building blocks of a frame, each timed alone: the mean of a few runs after one to warm it up, logged.
    static void Probe(string what, int runs, Action action)
    {
        action();
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < runs; i++)
            action();
        Console.WriteLine($"probe {what}: {watch.Elapsed.TotalMilliseconds / runs:F2} ms");
    }

    static unsafe void Probes()
    {
        const int bytes = Width * Height * TexelBytes;
        byte* a = (byte*)NativeMemory.Alloc(bytes), b = (byte*)NativeMemory.Alloc(bytes);
        new Span<byte>(a, bytes).Fill(0x5A);
        new Span<byte>(b, bytes).Clear();
        Probe("Buffer.MemoryCopy of a frame (3.6 MB)", 5, () => Buffer.MemoryCopy(a, b, bytes, bytes));
        Probe("Span.CopyTo of a frame", 5, () => new Span<byte>(a, bytes).CopyTo(new Span<byte>(b, bytes)));
        Probe("Span.Fill of a frame", 5, () => new Span<byte>(b, bytes).Fill(0x33));
        NativeMemory.Free(a);
        NativeMemory.Free(b);
        Probe("a new 1280x720 WriteableBitmap, each 4 KB page touched", 5, () =>
        {
            using var bitmap = new WriteableBitmap(new PixelSize(Width, Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using ILockedFramebuffer buffer = bitmap.Lock();
            byte* p = (byte*)buffer.Address;
            for (int i = 0; i < bytes; i += 4096)
                p[i] = 1;
        });
        Probe("XsdkPlatform.Render with nothing changed", 5, XsdkPlatform.Render);

        var info = new SkiaSharp.SKImageInfo(Width, Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
        using var target = SkiaSharp.SKSurface.Create(info);
        using var source = SkiaSharp.SKSurface.Create(info);
        source.Canvas.Clear(new SkiaSharp.SKColor(0x20, 0x60, 0xA0, 0xFF));
        using SkiaSharp.SKImage image = source.Snapshot();
        SkiaSharp.SKCanvas canvas = target.Canvas;
        Probe("Skia: clear a frame", 5, () => canvas.Clear(SkiaSharp.SKColors.White));
        using var src = new SkiaSharp.SKPaint { BlendMode = SkiaSharp.SKBlendMode.Src };
        Probe("Skia: draw a frame's image, Src", 5, () => canvas.DrawImage(image, 0, 0, src));
        using var over = new SkiaSharp.SKPaint();
        Probe("Skia: draw a frame's image, SrcOver", 5, () => canvas.DrawImage(image, 0, 0, over));
        using var solid = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0x10, 0x7C, 0x10, 0x80) };
        Probe("Skia: a frame's rectangle, half-transparent colour", 5, () => canvas.DrawRect(0, 0, Width, Height, solid));
        using var gradient = new SkiaSharp.SKPaint
        {
            Shader = SkiaSharp.SKShader.CreateLinearGradient(new SkiaSharp.SKPoint(0, 0), new SkiaSharp.SKPoint(Width, Height),
                new[] { SkiaSharp.SKColors.Red, SkiaSharp.SKColors.Green }, SkiaSharp.SKShaderTileMode.Clamp),
        };
        Probe("Skia: a frame's rectangle, linear gradient", 3, () => canvas.DrawRect(0, 0, Width, Height, gradient));
        using var blur = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0, 0, 0, 0x80), MaskFilter = SkiaSharp.SKMaskFilter.CreateBlur(SkiaSharp.SKBlurStyle.Normal, 6) };
        Probe("Skia: an 800x440 rounded rectangle's blurred shadow (sigma 6)", 3, () => canvas.DrawRoundRect(100, 100, 800, 440, 12, 12, blur));
        Probe("Skia: an 800x440 layer at half opacity", 3, () =>
        {
            canvas.SaveLayer(new SkiaSharp.SKRect(100, 100, 900, 540), new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0, 0, 0, 0x80) });
            canvas.DrawRect(100, 100, 800, 440, gradient);
            canvas.Restore();
        });
        // A card's box shadow as Avalonia draws it (DrawingContextImpl.DrawRectangle): an image-filter blur (12 px,
        // sigma 3.96) of the rounded rectangle, under an antialiased clip that leaves out the card itself.
        var card = new SkiaSharp.SKRoundRect(new SkiaSharp.SKRect(100, 100, 900, 540), 12, 12);
        using var shadow = new SkiaSharp.SKPaint
        {
            IsAntialias = true,
            Color = new SkiaSharp.SKColor(0, 0, 0, 0x80),
            ImageFilter = SkiaSharp.SKImageFilter.CreateBlur(3.96f, 3.96f),
        };
        Probe("Skia: an 800x440 card's shadow, as Avalonia draws it", 3, () =>
        {
            canvas.Save();
            canvas.ClipRoundRect(card, SkiaSharp.SKClipOperation.Difference, true);
            canvas.Translate(0, 4);
            canvas.DrawRoundRect(card, shadow);
            canvas.Restore();
        });
        Probe("Skia: the same shadow without the clip", 3, () =>
        {
            canvas.Save();
            canvas.Translate(0, 4);
            canvas.DrawRoundRect(card, shadow);
            canvas.Restore();
        });
        // The same shadow with a mask filter's blur instead of an image filter's: Skia blurs a small nine-patch of the
        // rounded rectangle (and caches it) and blits only what the clip leaves.
        using var maskShadow = new SkiaSharp.SKPaint
        {
            IsAntialias = true,
            Color = new SkiaSharp.SKColor(0, 0, 0, 0x80),
            MaskFilter = SkiaSharp.SKMaskFilter.CreateBlur(SkiaSharp.SKBlurStyle.Normal, 3.96f),
        };
        Probe("Skia: the same shadow as a mask filter's blur, under the clip", 3, () =>
        {
            canvas.Save();
            canvas.ClipRoundRect(card, SkiaSharp.SKClipOperation.Difference, true);
            canvas.Translate(0, 4);
            canvas.DrawRoundRect(card, maskShadow);
            canvas.Restore();
        });
        using var flat = new SkiaSharp.SKPaint { IsAntialias = true, Color = new SkiaSharp.SKColor(0, 0, 0, 0x80) };
        Probe("Skia: its rounded rectangle unblurred, under the clip", 3, () =>
        {
            canvas.Save();
            canvas.ClipRoundRect(card, SkiaSharp.SKClipOperation.Difference, true);
            canvas.Translate(0, 4);
            canvas.DrawRoundRect(card, flat);
            canvas.Restore();
        });
        using var cardFill = new SkiaSharp.SKPaint { IsAntialias = true, Shader = gradient.Shader };
        Probe("Skia: an 800x440 antialiased rounded rectangle, linear gradient", 3, () => canvas.DrawRoundRect(card, cardFill));
        // What the dots scene draws: 120 antialiased 20 px circles, then the same each under its own clip and over a
        // white clear of it, as Avalonia redraws a dot's dirty rectangle.
        using var dot = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0xE0, 0x40, 0x20, 0xFF), IsAntialias = true };
        Probe("Skia: 120 antialiased 20 px circles", 5, () =>
        {
            for (int i = 0; i < 120; i++)
            {
                canvas.DrawOval(new SkiaSharp.SKRect(120.3f + i % 12 * 80, 80.6f + i / 12 * 58, 140.3f + i % 12 * 80, 100.6f + i / 12 * 58), dot);
            }
        });
        // env:BENCH_PROBE_CIRCLES=<seconds> draws the circles that long, for a profiler (xbdm_profile.py) to sample.
        if (double.TryParse(Environment.GetEnvironmentVariable("BENCH_PROBE_CIRCLES"), out double circleSeconds))
        {
            var circleClock = Stopwatch.StartNew();
            int circleRounds = 0;
            while (circleClock.Elapsed.TotalSeconds < circleSeconds)
            {
                for (int i = 0; i < 120; i++)
                    canvas.DrawOval(new SkiaSharp.SKRect(120.3f + i % 12 * 80, 80.6f + i / 12 * 58, 140.3f + i % 12 * 80, 100.6f + i / 12 * 58), dot);
                circleRounds++;
            }
            Console.WriteLine($"probe loop: {circleRounds} rounds of 120 circles, {circleClock.Elapsed.TotalMilliseconds / circleRounds:F2} ms each");
        }
        Probe("Skia: 120 circles, each clipped and over a clear", 5, () =>
        {
            for (int i = 0; i < 120; i++)
            {
                var r = new SkiaSharp.SKRect(120.3f + i % 12 * 80, 80.6f + i / 12 * 58, 140.3f + i % 12 * 80, 100.6f + i / 12 * 58);
                canvas.Save();
                canvas.ClipRect(SkiaSharp.SKRect.Inflate(r, 2, 2));
                canvas.Clear(SkiaSharp.SKColors.White);
                canvas.DrawOval(r, dot);
                canvas.Restore();
            }
        });

        const string text = "12 fps    frame 81.2 ms\njobs 81.2  render 58.9  copy 3.3\nGPU 2.0  present 4.1 ms (means)\n" +
            "1/7 static: 5 s left\nA next scene, BACK quit";
        Probe("TextLayout of the counter's text (5 lines)", 5, () =>
            new Avalonia.Media.TextFormatting.TextLayout(text, new Typeface(FontFamily.Default), 16, Brushes.White).Dispose());
    }

    public static int Main(string[] args)
    {
        string outFolder = args.Length > 0 ? args[0] : ".";
        double seconds = args.Length > 1 ? double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 8;
        // A third argument picks scenes by name ("slide,scroll"), for a longer look at a few (a profile, say).
        string[] only = args.Length > 2 ? args[2].Split(',') : null;
        Directory.CreateDirectory(outFolder);
#if XSDK_GPU
        // Skia draws on the GPU into the swapchain's images (XsdkGpu.cs), and the render presents them itself.
        XsdkGpu gpu = XsdkGpu.Open();
        if (gpu == null)
        {
            Console.WriteLine("FAIL: no GPU");
            return 1;
        }
#else
        const IPlatformGraphics gpu = null;
#endif
        AppBuilder.Configure<SceneApp>()
            .UseSkia()
            .UseHarfBuzz()
            .UseXsdk(Width, Height, gpu)
            .WithInterFont()
            .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
            .LogToTextWriter(Console.Out, Avalonia.Logging.LogEventLevel.Warning)
            .SetupWithoutStarting();
        Dispatcher.UIThread.UnhandledException += (_, e) => Console.WriteLine($"dispatcher: {e.Exception}");

        var stage = new Panel();
        TextBlock hud = Hud(out Border hudBox);
        var window = new Window { Width = Width, Height = Height, Background = Brushes.White, Content = new Panel { Children = { stage, hudBox } } };
        window.Show();
        XsdkWindowImpl screen = XsdkPlatform.Window;
        for (int tick = 0; screen.Frames == 0 && tick < 20; tick++)
        {
            Dispatcher.UIThread.RunJobs();
            XsdkPlatform.Render();
        }
        if (screen.Frames == 0)
        {
            Console.WriteLine("FAIL: no frame");
            return 1;
        }
#if !XSDK_GPU
        int opened = xenon_display_open(Width, Height);
        Console.WriteLine($"xenon_display_open: {opened}");
        if (opened != OpenedWithDisplay && opened != OpenedWithoutDisplay)
        {
            Console.WriteLine("FAIL: no GPU");
            return 1;
        }
#endif

        Probes();
        BackgroundLoad.Start();

        var times = new uint[4];
        // Frames render and present on their own thread (XsdkPlatform.RenderThread), one at a time, while this thread
        // runs the next frame's jobs. Its results, read after End: the render's time and whether the present worked.
        var renderer = new XsdkPlatform.RenderThread(RenderHardwareThread);
        bool inFlight = false, frameOk = true;
        long frameRenderUs = 0;
        // The last frame's jobs, and how long it then waited for the render before and took to Begin its own (which waits
        // for the render to take the UI thread's batch).
        long lastJobsUs = 0, beginUs = 0;
        byte[] captured = new byte[Width * Height * TexelBytes];
        var results = new List<Result>();
        var recent = new Queue<double>();
        var clock = Stopwatch.StartNew();
        int previous = Math.Max(xenon_pad_buttons(), 0);
        bool quit = false;
        List<Scene> scenes = Scenes();
        if (only != null)
            scenes = scenes.Where(s => only.Contains(s.Name)).ToList();
        else
            scenes = scenes.Where(s => !s.Variant).ToList();
        // The scenes, then the table of results as one more screen whose frames aren't counted.
        for (int index = 0; index <= scenes.Count && !quit; index++)
        {
            bool table = index == scenes.Count;
            Scene scene = table ? null : scenes[index];
            var result = new Result { Name = table ? "results" : scene.Name };
            var cancel = new CancellationTokenSource();
            Control root = table ? Table(results) : scene.Build();
            stage.Children.Clear();
            stage.Children.Add(root);
            hudBox.IsVisible = !table;
            scene?.Animate?.Invoke(root, cancel.Token);
            Console.WriteLine(table ? "results screen" : $"scene {scene.Name}: {scene.What}");
            int[] gcs = { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
#if XSDK_GPU
            // A frame that changes nothing presents nothing: what was shown, besides the loop's passes.
            int presentedAtStart = screen.Frames;
            (uint Vblanks, uint Flips, uint Missed) displayAtStart = gpu.PresentStats();
#endif
            long loadRounds = BackgroundLoad.Rounds;
            var sceneClock = Stopwatch.StartNew();
            double last = clock.Elapsed.TotalMilliseconds;
            bool skip = false;
            var part = new Stopwatch();
            // Whether this scene's GPU capture is saved, and the presented count before the render in flight.
            bool capturedScene = false;
            int presentedBefore = 0;
            double hudShown = double.NegativeInfinity;
            while (sceneClock.Elapsed.TotalSeconds < seconds && !skip)
            {
                int buttons = xenon_pad_buttons();
                if (buttons >= 0)
                {
                    int pressed = buttons & ~previous;
                    previous = buttons;
                    quit = (pressed & Back) != 0;
                    skip = quit || (pressed & A) != 0 && scene?.OwnsPad != true;
                }
                part.Restart();
                scene?.Update?.Invoke(sceneClock.Elapsed.TotalSeconds);
                // The counter changes four times a second, as a frame counter does: new text each frame would have the
                // UI thread shape it and the render thread draw it every frame, work no scene asks for.
                if (!table && result.Frames > 0 && clock.Elapsed.TotalMilliseconds - hudShown >= 250)
                {
                    double now = clock.Elapsed.TotalMilliseconds;
                    hudShown = now;
                    while (recent.Count > 0 && now - recent.Peek() > 1000)
                        recent.Dequeue();
                    Result r = result;
                    int f = r.Frames;
                    hud.Text = $"{recent.Count} fps    frame {r.FrameMs[^1]:F1} ms\n" +
                        $"jobs {r.JobsUs / f / 1000.0:F1}  render {r.RenderUs / f / 1000.0:F1}  copy {r.CopyUs / f / 1000.0:F1}\n" +
                        $"GPU {r.GpuUs / f / 1000.0:F1}  present {(r.AcquireUs + r.PresentUs) / f / 1000.0:F1} ms (means)\n" +
                        $"{index + 1}/{scenes.Count} {scene.Name}: {seconds - sceneClock.Elapsed.TotalSeconds:F0} s left\n" +
                        "A next scene, BACK quit";
                }
                Dispatcher.UIThread.RunJobs();
                long jobsUs = part.Elapsed.Ticks / 10;
                // The jobs ran while the render thread drew the last frame; wait for that frame before the next.
                if (inFlight)
                {
                    renderer.End();
                    inFlight = false;
                    if (!frameOk)
                    {
                        quit = true;
                        break;
                    }
                    double end = clock.Elapsed.TotalMilliseconds;
                    // A hitch, by its parts: the UI thread's jobs (layout, the JIT the first time), the render, and
                    // the display's.
                    if (end - last > 500)
                        Console.WriteLine($"  slow frame: {end - last:F0} ms; the frame before's jobs {lastJobsUs / 1000} ms and wait and Begin {beginUs / 1000} ms, jobs {jobsUs / 1000} ms, render {frameRenderUs / 1000} ms, " +
                            $"acquire {times[1] / 1000} ms, GPU {times[2] / 1000} ms, present {times[3] / 1000} ms");
                    if (!table)
                    {
                        result.FrameMs.Add(end - last);
                        result.JobsUs += jobsUs;
                        result.RenderUs += frameRenderUs;
                        if (frameRenderUs < 2000)
                            result.IdleFrames++;
                        result.CopyUs += times[0];
                        result.AcquireUs += times[1];
                        result.GpuUs += times[2];
                        result.PresentUs += times[3];
                        recent.Enqueue(end);
#if XSDK_GPU
                        if (screen.Frames != presentedBefore)
                        {
                            result.PresentedMs.Add(end - last);
                            result.PresentedJobsUs += jobsUs;
                            result.PresentedRenderUs += frameRenderUs;
                            result.PresentedGpuUs += times[2];
                        }
#endif
                    }
                    last = end;
                }
                // Draws what changed into the window's framebuffer on the render thread, which then sends it to the
                // screen as it is, while this thread goes on to the next frame's jobs.
#if XSDK_GPU
                // A frame that changes nothing presents nothing, and so captures nothing: the scene's last 100 ms ask for
                // a capture until one is saved, and change the counter's box a little each frame so that one draws.
                // (InvalidateVisual on the stage doesn't make the compositor draw.)
                bool lastOfScene = !table && !capturedScene && sceneClock.Elapsed.TotalSeconds >= seconds - 0.1;
                if (lastOfScene)
                    hudBox.Opacity = hudBox.Opacity == 1 ? 0.999 : 1;
#else
                bool lastOfScene = !table && sceneClock.Elapsed.TotalSeconds >= seconds;
#endif
                string capture = lastOfScene ? System.IO.Path.Combine(outFolder, scene.Name + ".raw") : null;
#if XSDK_GPU
                // The render presents; its parts' times go where the CPU's display put its own: the acquire, Skia's
                // flush and submit (as "GPU"), and the present. Nothing is copied.
                gpu.CaptureDone = false;
                gpu.AcquireUs = gpu.FlushUs = gpu.PresentUs = 0;
                gpu.CaptureNext = capture != null ? captured : null;
                presentedBefore = screen.Frames;
                renderer.Begin(renderUs =>
                {
                    frameRenderUs = renderUs - gpu.FlushUs - gpu.PresentUs - gpu.AcquireUs;
                    times[0] = 0;
                    times[1] = (uint)gpu.AcquireUs;
                    times[2] = (uint)gpu.FlushUs;
                    times[3] = (uint)gpu.PresentUs;
                    // One frame a vblank, as the CPU's display's present makes it, drawn or not.
                    gpu.WaitForVblank();
                    if (capture != null && gpu.CaptureDone)
                    {
                        SaveRaw(capture, captured);
                        capturedScene = true;
                        Console.WriteLine($"  captured {capture}");
                    }
                });
#else
                renderer.Begin(renderUs =>
                {
                    frameRenderUs = renderUs;
                    int presented = xenon_display_present(screen.Framebuffer, screen.RowBytes, capture != null ? 1 : 0);
                    frameOk = presented == 0;
                    if (!frameOk)
                    {
                        Console.WriteLine($"FAIL: xenon_display_present returned {presented}");
                        return;
                    }
                    xenon_display_times(times);
                    if (capture != null && xenon_display_capture(captured) == Width)
                        SaveRaw(capture, captured);
                });
#endif
                beginUs = part.Elapsed.Ticks / 10 - jobsUs;
                lastJobsUs = jobsUs;
                inFlight = true;
                if (!Overlap)
                    renderer.Finish();
            }
            // The scene's last frame, before the next scene changes the tree.
            if (inFlight)
            {
                renderer.End();
                inFlight = false;
                quit |= !frameOk;
            }
            cancel.Cancel();
            result.Seconds = sceneClock.Elapsed.TotalSeconds;
            if (table)
                break;
            results.Add(result);
            int n = Math.Max(1, result.Frames);
            Console.WriteLine($"  {result.Frames} frames in {result.Seconds:F1} s, {result.Fps:F1} fps; frame mean {result.FrameMs.DefaultIfEmpty(0).Average():F1} ms, " +
                $"95% {result.Percentile(0.95):F1} ms, max {result.FrameMs.DefaultIfEmpty(0).Max():F1} ms; " +
                $"jobs {result.JobsUs / n} us, render {result.RenderUs / n} us, copy {result.CopyUs / n} us, " +
                $"acquire {result.AcquireUs / n} us, GPU {result.GpuUs / n} us, present {result.PresentUs / n} us");
            // Whether the scene slows as it runs: the frame mean in each 10 s, and the collections it made.
            var slices = new List<string>();
            double sliceStart = 0, sliceSum = 0, elapsed = 0;
            int sliceFrames = 0;
            foreach (double ms in result.FrameMs)
            {
                elapsed += ms;
                sliceSum += ms;
                sliceFrames++;
                if (elapsed - sliceStart >= 10000)
                {
                    slices.Add($"{sliceSum / sliceFrames:F1}");
                    sliceStart = elapsed;
                    sliceSum = 0;
                    sliceFrames = 0;
                }
            }
            Console.WriteLine($"  frame mean by 10 s: {string.Join(", ", slices)} ms; {result.IdleFrames} renders under 2 ms; collections " +
                $"{GC.CollectionCount(0) - gcs[0]}/{GC.CollectionCount(1) - gcs[1]}/{GC.CollectionCount(2) - gcs[2]}, " +
                $"heap {GC.GetTotalMemory(false) / 1024 / 1024} MB");
            // Frames a 30 fps screen would show late, and what the background load got done meanwhile.
            int over33 = result.FrameMs.Count(ms => ms > 1000.0 / 30), over50 = result.FrameMs.Count(ms => ms > 50);
            string load = BackgroundLoad.Kind is "alloc" or "alloc-reuse" or "cpu" or "int"
                ? $"; background {BackgroundLoad.Kind} {(BackgroundLoad.Rounds - loadRounds) / result.Seconds:F1} rounds/s"
                : "";
            Console.WriteLine($"  frames over 33.3 ms: {over33}, over 50 ms: {over50}{load}");
#if XSDK_GPU
            (uint Vblanks, uint Flips, uint Missed) displayNow = gpu.PresentStats();
            Console.WriteLine($"  presented {screen.Frames - presentedAtStart} frames ({(screen.Frames - presentedAtStart) / result.Seconds:F1} a second); " +
                $"display: {displayNow.Vblanks - displayAtStart.Vblanks} vblanks, {displayNow.Flips - displayAtStart.Flips} flips, " +
                $"{displayNow.Missed - displayAtStart.Missed} showing the last frame again");
            if (result.PresentedMs.Count > 0)
            {
                List<double> shown = result.PresentedMs.OrderBy(ms => ms).ToList();
                int count = shown.Count;
                Console.WriteLine($"  presenting passes: {count}, mean {shown.Average():F1} ms, 95% {shown[Math.Min(count - 1, (int)(0.95 * count))]:F1} ms, " +
                    $"over 33.3 ms {shown.Count(ms => ms > 1000.0 / 30)}, over 50 ms {shown.Count(ms => ms > 50)}; jobs {result.PresentedJobsUs / count / 1000.0:F1}, " +
                    $"render {result.PresentedRenderUs / count / 1000.0:F1}, GPU {result.PresentedGpuUs / count / 1000.0:F1} ms");
            }
#endif
            if (scene.Report?.Invoke() is string report)
                Console.WriteLine($"  {report}");
            recent.Clear();
        }
#if XSDK_GPU
        (uint compiled, uint read) = gpu.ShaderCounts();
        Console.WriteLine($"shaders: {compiled} compiled by xost, {read} read from the cache");
#endif
        xenon_display_close();
        Console.WriteLine($"PASS {results.Count} scenes");
        return 0;
    }
}
