// Avalonia 12 on the console with nothing of its own: the stock headless platform, drawing with Skia (CPU) and
// shaping with HarfBuzz, a code-only window (no XAML) of common controls in the Simple theme with the embedded Inter
// font, 1280x720 in BGRA as vulkan4xenon's swapchain is. Writes frames in tests/SkiaScene.cs's format to <out>, for
// diffing against a PC run: avalonia.raw (the first), avalonia_input.raw (after keys moved focus and cleared the check
// box) and avalonia_last.raw (after redraws); and prints how long each stage took. Argument: the out folder.
using System;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Themes.Simple;
using Avalonia.Threading;

public class SceneApp : Application
{
    public override void Initialize() => Styles.Add(new SimpleTheme());
}

public static class AvaloniaScene
{
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static long last;
    internal static readonly CheckBox checkBox = new CheckBox { Content = "Checked", IsChecked = true };
    internal static readonly ProgressBar progress = new ProgressBar { Minimum = 0, Maximum = 100, Value = 65, Height = 8 };

    static void Step(string what)
    {
        long now = clock.ElapsedMilliseconds;
        Console.WriteLine($"{what}: {now - last} ms");
        last = now;
    }

    internal static Control Build()
    {
        var list = new ListBox { Height = 96, SelectedIndex = 1 };
        foreach (string item in new[] { "Dashboard", "Games", "Media", "Settings" })
            list.Items.Add(item);
        var form = new StackPanel
        {
            Spacing = 8,
            Width = 280,
            Children =
            {
                new TextBlock { Text = "Xbox 360 .NET", FontSize = 28, FontWeight = FontWeight.Bold },
                new TextBlock { Text = "Avalonia 12, Skia on the CPU, HarfBuzz shaping: office fi ffl", TextWrapping = TextWrapping.Wrap },
                new Button { Content = "A button" },
                new TextBox { Text = "Some text, selected", SelectionStart = 5, SelectionEnd = 9 },
                checkBox,
                new Slider { Minimum = 0, Maximum = 100, Value = 40 },
                progress,
            },
        };
        var card = new Border
        {
            Width = 260,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.FromRgb(0x10, 0x7C, 0x10), 0), new GradientStop(Color.FromRgb(0x1E, 0x3A, 0x8A), 1) },
            },
            BoxShadow = BoxShadows.Parse("0 4 12 0 #80000000"),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock { Text = "Card", Foreground = Brushes.White, FontSize = 20 },
                    new TextBlock { Text = "Rounded, gradient, shadow — Ångström café", Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap },
                    list,
                },
            },
        };
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 24,
            Margin = new Thickness(24),
            Children = { form, card },
        };
    }

    internal static void Save(string path, WriteableBitmap frame)
    {
        using ILockedFramebuffer buffer = frame.Lock();
        int width = buffer.Size.Width, height = buffer.Size.Height;
        // SKColorType's numbers, as tests/SkiaScene.cs writes them.
        int colorType = buffer.Format == PixelFormat.Bgra8888 ? 6 : buffer.Format == PixelFormat.Rgba8888 ? 4 : -1;
        using var file = File.Create(path);
        Span<byte> header = stackalloc byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.Slice(4), height);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.Slice(8), colorType);
        file.Write(header);
        byte[] row = new byte[width * 4];
        for (int y = 0; y < height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(buffer.Address + y * buffer.RowBytes, row, 0, row.Length);
            file.Write(row);
        }
        Console.WriteLine($"frame {width}x{height} {buffer.Format} -> {path}");
    }

#if !AVALONIA_XENON
    // An app built with AVALONIA_XENON brings its own Main and takes Build and Save from here (AvaloniaXenon.cs did).
    public static int Main(string[] args)
    {
        string outFolder = args.Length > 0 ? args[0] : ".";
        Directory.CreateDirectory(outFolder);
        AppBuilder.Configure<SceneApp>()
            .UseSkia()
            .UseHarfBuzz()
            // The frame vulkan4xenon's swapchain takes: 1280x720 (the window's size), B8G8R8A8.
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false, FrameBufferFormat = PixelFormat.Bgra8888 })
            .WithInterFont()
            .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
            .LogToTextWriter(Console.Out, Avalonia.Logging.LogEventLevel.Warning)
            .SetupWithoutStarting();
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.WriteLine($"unhandled: {e.ExceptionObject}");
        Dispatcher.UIThread.UnhandledException += (_, e) => Console.WriteLine($"dispatcher: {e.Exception}");
        Step("setup");

        var window = new Window { Width = 1280, Height = 720, Background = Brushes.White, Content = Build() };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Step("window shown");

        WriteableBitmap frame = null;
        int ticks = 0;
        while (frame == null && ticks < 20)
        {
            ticks++;
            frame = window.CaptureRenderedFrame();
            Dispatcher.UIThread.RunJobs();
        }
        Step($"first frame ({ticks} ticks)");
        if (frame == null)
        {
            Console.WriteLine("FAIL: no frame");
            return 1;
        }
        Save(Path.Combine(outFolder, "avalonia.raw"), frame);

        // Input reaching the UI and the next frame, as a controller mapped to keys would: Tab to the button, the text
        // box and the check box, then Space to clear it.
        int failures = 0;
        foreach (Key key in new[] { Key.Tab, Key.Tab, Key.Tab, Key.Space })
        {
            PhysicalKey physical = key == Key.Tab ? PhysicalKey.Tab : PhysicalKey.Space;
            window.KeyPress(key, RawInputModifiers.None, physical, key == Key.Space ? " " : null);
            window.KeyRelease(key, RawInputModifiers.None, physical, key == Key.Space ? " " : null);
            Dispatcher.UIThread.RunJobs();
        }
        object focused = window.FocusManager?.GetFocusedElement();
        Console.WriteLine($"after input: focus on {focused?.GetType().Name}, check box {checkBox.IsChecked}");
        if (!ReferenceEquals(focused, checkBox) || checkBox.IsChecked != false)
            failures++;
        Save(Path.Combine(outFolder, "avalonia_input.raw"), window.CaptureRenderedFrame());
        Step("input frame");

        // Redraws, now that the code is compiled and the glyphs cached: the whole window (its background changes),
        // then one control (the progress bar moves), as a UI mostly does.
        const int frames = 5;
        for (int i = 0; i < frames; i++)
        {
            window.Background = i % 2 == 0 ? Brushes.WhiteSmoke : Brushes.White;
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame();
        }
        Step($"{frames} full redraws");
        for (int i = 0; i < frames; i++)
        {
            progress.Value = 10 * (i + 1);
            Dispatcher.UIThread.RunJobs();
            frame = window.CaptureRenderedFrame();
        }
        Step($"{frames} progress bar redraws");
        Save(Path.Combine(outFolder, "avalonia_last.raw"), frame);

        Console.WriteLine(failures == 0 ? "PASS" : $"FAIL: {failures}");
        return failures == 0 ? 0 : 1;
    }
#endif
}
