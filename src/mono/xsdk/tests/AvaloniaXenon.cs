// Avalonia on the screen: tests/AvaloniaScene.cs's window, drawn by the stock headless platform with Skia on the CPU,
// each frame handed to tests/xenon_display.c, which puts it on the screen through vulkan4xenon; controller 0 drives
// the UI through keys. Built with AvaloniaScene.cs and AVALONIA_XENON (whose Build and Save it takes), linked with
// xenon_display.c (Run-Smoke -V4X -Extra xenon_display.c,xenon_display_shaders.c).
//
// It checks that the frame comes back from the GPU as Avalonia drew it (the image presented, or the texture without
// a display, as in Xenia), saving rendered.raw and presented.raw in <out>; that the controller's buttons, mapped to
// keys, reach the UI, from buttons it makes up; then, for <seconds>, it shows the UI live, a progress bar moving each
// frame, the controller driving it, until then or BACK, and prints what the frames took. Arguments: the out folder,
// and the seconds (default 0).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

public static class AvaloniaXenon
{
    const int Width = 1280, Height = 720, TexelBytes = 4;
    // xenon_display_open's answers.
    const int OpenedWithDisplay = 0, OpenedWithoutDisplay = 1;

    [DllImport("__Internal")] static extern int xenon_display_open(int width, int height);
    [DllImport("__Internal")] static extern int xenon_display_present(IntPtr pixels, int rowBytes, int capture);
    [DllImport("__Internal")] static extern int xenon_display_capture(byte[] pixels);
    [DllImport("__Internal")] static extern void xenon_display_times(uint[] timesUs);
    [DllImport("__Internal")] static extern void xenon_display_close();
    [DllImport("__Internal")] static extern int xenon_pad_buttons();

    // xsdk/kernel.h's INPUT_GAMEPAD_* buttons.
    const int DpadUp = 0x0001, DpadDown = 0x0002, DpadLeft = 0x0004, DpadRight = 0x0008, Back = 0x0020, A = 0x1000,
        B = 0x2000;

    static int failures;

    static void Check(string what, bool passed)
    {
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {what}");
        if (!passed)
            failures++;
    }

    // The keys a controller's buttons give when they go down: up and down move focus back and forth as Shift+Tab and
    // Tab, left and right are the arrows (a slider's steps), A is Space (a button's or a check box's press) and B is
    // Escape.
    internal static List<(Key key, RawInputModifiers modifiers)> KeysFor(int previous, int now)
    {
        int pressed = now & ~previous;
        var keys = new List<(Key, RawInputModifiers)>();
        if ((pressed & DpadDown) != 0) keys.Add((Key.Tab, RawInputModifiers.None));
        if ((pressed & DpadUp) != 0) keys.Add((Key.Tab, RawInputModifiers.Shift));
        if ((pressed & DpadLeft) != 0) keys.Add((Key.Left, RawInputModifiers.None));
        if ((pressed & DpadRight) != 0) keys.Add((Key.Right, RawInputModifiers.None));
        if ((pressed & A) != 0) keys.Add((Key.Space, RawInputModifiers.None));
        if ((pressed & B) != 0) keys.Add((Key.Escape, RawInputModifiers.None));
        return keys;
    }

    static PhysicalKey PhysicalFor(Key key) => key switch
    {
        Key.Tab => PhysicalKey.Tab,
        Key.Left => PhysicalKey.ArrowLeft,
        Key.Right => PhysicalKey.ArrowRight,
        Key.Space => PhysicalKey.Space,
        Key.Escape => PhysicalKey.Escape,
        _ => PhysicalKey.None,
    };

    static void Press(Window window, int previous, int now)
    {
        foreach ((Key key, RawInputModifiers modifiers) in KeysFor(previous, now))
        {
            string text = key == Key.Space ? " " : null;
            window.KeyPress(key, modifiers, PhysicalFor(key), text);
            window.KeyRelease(key, modifiers, PhysicalFor(key), text);
        }
        Dispatcher.UIThread.RunJobs();
    }

    static void SaveRaw(string path, int width, int height, byte[] pixels)
    {
        using var file = File.Create(path);
        Span<byte> header = stackalloc byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.Slice(4), height);
        // SKColorType's BGRA_8888, as tests/SkiaScene.cs writes it.
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.Slice(8), 6);
        file.Write(header);
        file.Write(pixels, 0, width * height * TexelBytes);
        Console.WriteLine($"frame {width}x{height} -> {path}");
    }

    // Presents a frame Avalonia drew, read back first with capture (xenon_display_capture); the times of the copy in,
    // the acquire, the GPU's work and the present.
    static bool Present(WriteableBitmap frame, uint[] times, bool capture = false)
    {
        using ILockedFramebuffer buffer = frame.Lock();
        int result = xenon_display_present(buffer.Address, buffer.RowBytes, capture ? 1 : 0);
        if (result != 0)
            Console.WriteLine($"xenon_display_present returned {result}");
        xenon_display_times(times);
        return result == 0;
    }

    // How many of the frame's bytes the read-back differs in; the frame's own bytes into drawn.
    static int Differences(WriteableBitmap frame, byte[] captured, byte[] drawn)
    {
        using ILockedFramebuffer buffer = frame.Lock();
        int differences = 0, row = Width * TexelBytes;
        for (int y = 0; y < Height; y++)
        {
            Marshal.Copy(buffer.Address + y * buffer.RowBytes, drawn, y * row, row);
            for (int x = 0; x < row; x++)
                differences += drawn[y * row + x] != captured[y * row + x] ? 1 : 0;
        }
        return differences;
    }

    public static int Main(string[] args)
    {
        string outFolder = args.Length > 0 ? args[0] : ".";
        int seconds = args.Length > 1 ? int.Parse(args[1]) : 0;
        Directory.CreateDirectory(outFolder);
        var clock = Stopwatch.StartNew();
        AppBuilder.Configure<SceneApp>()
            .UseSkia()
            .UseHarfBuzz()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false, FrameBufferFormat = PixelFormat.Bgra8888 })
            .WithInterFont()
            .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
            .LogToTextWriter(Console.Out, Avalonia.Logging.LogEventLevel.Warning)
            .SetupWithoutStarting();
        Dispatcher.UIThread.UnhandledException += (_, e) => Console.WriteLine($"dispatcher: {e.Exception}");

        var window = new Window { Width = Width, Height = Height, Background = Brushes.White, Content = AvaloniaScene.Build() };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        WriteableBitmap frame = null;
        for (int tick = 0; frame == null && tick < 20; tick++)
        {
            frame = window.CaptureRenderedFrame();
            Dispatcher.UIThread.RunJobs();
        }
        Console.WriteLine($"first frame: {clock.ElapsedMilliseconds} ms");
        if (frame == null)
        {
            Console.WriteLine("FAIL: no frame");
            return 1;
        }

        int opened = xenon_display_open(Width, Height);
        Console.WriteLine($"xenon_display_open: {opened} ({(opened == OpenedWithDisplay ? "the display" : opened == OpenedWithoutDisplay ? "no display, the texture alone" : "failed")})");
        if (opened != OpenedWithDisplay && opened != OpenedWithoutDisplay)
        {
            Console.WriteLine("FAIL: no GPU");
            return 1;
        }
        string shown = opened == OpenedWithDisplay ? "the image presented" : "the texture";

        // The frame through the GPU and back: the screen shows what Avalonia drew, texel for texel.
        var times = new uint[4];
        byte[] captured = new byte[Width * Height * TexelBytes], drawn = new byte[captured.Length];
        Check("a frame presented", Present(frame, times, capture: true));
        int width = xenon_display_capture(captured);
        Check($"{shown} read back", width == Width);
        int differences = Differences(frame, captured, drawn);
        Check($"{shown} holds the frame Avalonia drew ({differences} bytes differ)", width == Width && differences == 0);
        SaveRaw(Path.Combine(outFolder, "rendered.raw"), Width, Height, drawn);
        SaveRaw(Path.Combine(outFolder, "presented.raw"), Width, Height, captured);

        // The controller's buttons as keys, from buttons made up here: down three times to the check box, A to clear it.
        int previous = 0;
        foreach (int buttons in new[] { DpadDown, 0, DpadDown, 0, DpadDown, 0, A, 0 })
        {
            Press(window, previous, buttons);
            previous = buttons;
        }
        object focused = window.FocusManager?.GetFocusedElement();
        Check($"down, down, down and A focus the check box and clear it (focus on {focused?.GetType().Name}, check box {AvaloniaScene.checkBox.IsChecked})",
            ReferenceEquals(focused, AvaloniaScene.checkBox) && AvaloniaScene.checkBox.IsChecked == false);
        frame.Dispose();
        frame = window.CaptureRenderedFrame();
        Check("the frame after them presented", frame != null && Present(frame, times));

        // Live: a frame each pass, the progress bar moving, the controller driving the UI, until the seconds are up or
        // BACK; what each frame took, its drawing and each part of its presenting.
        int frames = 0, connected = xenon_pad_buttons();
        Console.WriteLine($"controller 0: {(connected < 0 ? "not connected" : "connected")}");
        long drawUs = 0;
        var presentUs = new ulong[4];
        var live = Stopwatch.StartNew();
        var draw = new Stopwatch();
        previous = Math.Max(connected, 0);
        while (live.Elapsed.TotalSeconds < seconds)
        {
            int buttons = xenon_pad_buttons();
            if (buttons >= 0)
            {
                if ((buttons & ~previous & Back) != 0)
                    break;
                Press(window, previous, buttons);
                previous = buttons;
            }
            AvaloniaScene.progress.Value = frames % 101;
            draw.Restart();
            Dispatcher.UIThread.RunJobs();
            // Each capture is a new bitmap in memory of its own (Avalonia's UnmanagedBlob, mmap'd), which the GC
            // doesn't count: disposed as soon as it's presented, or the frames use up the console's memory.
            frame?.Dispose();
            frame = window.CaptureRenderedFrame();
            drawUs += draw.Elapsed.Ticks / 10;
            if (frame == null || !Present(frame, times))
            {
                Check("a live frame presented", false);
                break;
            }
            for (int i = 0; i < times.Length; i++)
                presentUs[i] += times[i];
            frames++;
            if (frames % 60 == 0)
                Console.WriteLine($"{frames} frames: {frames / live.Elapsed.TotalSeconds:F1} fps");
        }
        if (frames > 0)
        {
            Console.WriteLine($"live: {frames} frames in {live.ElapsedMilliseconds} ms, {frames / live.Elapsed.TotalSeconds:F1} fps; " +
                $"a frame's drawing {drawUs / frames} us, copy in {presentUs[0] / (ulong)frames} us, acquire {presentUs[1] / (ulong)frames} us, " +
                $"GPU {presentUs[2] / (ulong)frames} us, present {presentUs[3] / (ulong)frames} us");
            if (Present(frame, times, capture: true) && xenon_display_capture(captured) == Width)
                SaveRaw(Path.Combine(outFolder, "presented_last.raw"), Width, Height, captured);
        }
        frame?.Dispose();
        xenon_display_close();
        Console.WriteLine(failures == 0 ? "PASS" : $"FAIL: {failures}");
        return failures == 0 ? 0 : 1;
    }
}
