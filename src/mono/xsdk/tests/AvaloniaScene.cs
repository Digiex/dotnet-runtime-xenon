// Avalonia 12 on the console with nothing of its own: the stock headless platform, drawing with Skia (CPU) and
// shaping with HarfBuzz, a code-only window (no XAML) of common controls in the Simple theme with the embedded Inter
// font. Captures the rendered frame to <out>/avalonia.raw in tests/SkiaScene.cs's format, for diffing against a PC
// run, and prints how long each stage took. Argument: the out folder.
using System;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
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

    static void Step(string what)
    {
        long now = clock.ElapsedMilliseconds;
        Console.WriteLine($"{what}: {now - last} ms");
        last = now;
    }

    static Control Build()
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
                new CheckBox { Content = "Checked", IsChecked = true },
                new Slider { Minimum = 0, Maximum = 100, Value = 40 },
                new ProgressBar { Minimum = 0, Maximum = 100, Value = 65, Height = 8 },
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

    static void Save(string path, WriteableBitmap frame)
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

    public static int Main(string[] args)
    {
        string outFolder = args.Length > 0 ? args[0] : ".";
        Directory.CreateDirectory(outFolder);
        AppBuilder.Configure<SceneApp>()
            .UseSkia()
            .UseHarfBuzz()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont()
            .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
            .LogToTextWriter(Console.Out, Avalonia.Logging.LogEventLevel.Warning)
            .SetupWithoutStarting();
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.WriteLine($"unhandled: {e.ExceptionObject}");
        Dispatcher.UIThread.UnhandledException += (_, e) => Console.WriteLine($"dispatcher: {e.Exception}");
        Step("setup");

        var window = new Window { Width = 640, Height = 360, Content = Build() };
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

        // A full redraw again, now that the code is compiled and the glyphs are cached.
        const int frames = 5;
        for (int i = 0; i < frames; i++)
        {
            window.InvalidateVisual();
            ((Control)window.Content).InvalidateVisual();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            window.CaptureRenderedFrame();
        }
        Console.WriteLine($"redraw: {(clock.ElapsedMilliseconds - last) / frames} ms each");
        Console.WriteLine("PASS");
        return 0;
    }
}
