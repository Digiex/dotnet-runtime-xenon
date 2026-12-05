// Draws a set of SkiaSharp scenes and writes each one's raw pixels (<name>.raw: width, height and color type as three
// big-endian ints, then the rows) to an output folder, so the console's big-endian Skia can be diffed against stock
// SkiaSharp on a PC, which runs this same file. Arguments: the input folder (DejaVuSans.ttf; input.png and input.jpg,
// which the PC run writes when they're missing) and the output folder. Then times a 1280x720 frame.
using System;
using System.Diagnostics;
using System.IO;
using SkiaSharp;

public static class SkiaScene
{
    const int Width = 160, Height = 120;
    static string input = "", output = "";

    static void Save(string name, SKBitmap bitmap)
    {
        using var file = File.Create(Path.Combine(output, name + ".raw"));
        Span<byte> header = stackalloc byte[12];
        int[] values = { bitmap.Width, bitmap.Height, (int)bitmap.ColorType };
        for (int i = 0; i < 3; i++)
        {
            header[i * 4] = (byte)(values[i] >> 24);
            header[i * 4 + 1] = (byte)(values[i] >> 16);
            header[i * 4 + 2] = (byte)(values[i] >> 8);
            header[i * 4 + 3] = (byte)values[i];
        }
        file.Write(header);
        int rowBytes = bitmap.Width * bitmap.BytesPerPixel;
        byte[] pixels = bitmap.Bytes;
        for (int y = 0; y < bitmap.Height; y++)
            file.Write(pixels, y * bitmap.RowBytes, rowBytes);
        Console.WriteLine("scene {0}: {1}x{2} {3}", name, bitmap.Width, bitmap.Height, bitmap.ColorType);
    }

    static SKBitmap Draw(Action<SKCanvas> draw, SKColorType type = SKColorType.Bgra8888, SKAlphaType alpha = SKAlphaType.Premul)
    {
        var bitmap = new SKBitmap(new SKImageInfo(Width, Height, type, alpha));
        using var canvas = new SKCanvas(bitmap);
        // Four different channel values, not opaque.
        canvas.Clear(new SKColor(0x20, 0x40, 0x60, 0xC0));
        draw(canvas);
        return bitmap;
    }

    static void Gradient(SKCanvas canvas)
    {
        using var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(Width, Height),
            new[] { new SKColor(0xFF, 0x10, 0x80, 0xFF), new SKColor(0x10, 0xE0, 0x40, 0x80) }, SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = shader };
        canvas.DrawRect(10, 10, Width - 20, Height - 20, paint);
    }

    public static int Main(string[] args)
    {
        input = args.Length > 0 ? args[0] : ".";
        output = args.Length > 1 ? args[1] : "out";
        Directory.CreateDirectory(output);
        Console.WriteLine("SkiaSharp native {0}, platform color type {1}", SkiaSharpVersion.Native,
            SKImageInfo.PlatformColorType);

        Save("alpha_rect", Draw(canvas =>
        {
            using var paint = new SKPaint { Color = new SKColor(0xE0, 0x30, 0x90, 0x70) };
            canvas.DrawRect(20, 15, 100, 70, paint);
            paint.Color = new SKColor(0x10, 0xC0, 0xF0, 0xFF);
            canvas.DrawRect(60, 50, 80, 60, paint);
        }));
        Save("aa_path", Draw(canvas =>
        {
            using var path = new SKPath();
            path.MoveTo(10, 100);
            path.CubicTo(40, -20, 120, 160, 150, 20);
            path.LineTo(140, 110);
            path.Close();
            using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(0xF0, 0xA0, 0x30, 0xD0) };
            canvas.DrawPath(path, paint);
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = 3.5f;
            paint.Color = new SKColor(0x30, 0x20, 0xF0, 0xA0);
            canvas.DrawCircle(80, 60, 45, paint);
        }));
        Save("gradient", Draw(Gradient));
        var gradient = Draw(Gradient);

        string png = Path.Combine(input, "input.png"), jpg = Path.Combine(input, "input.jpg");
        if (!File.Exists(png))
        {
            using var image = SKImage.FromBitmap(gradient);
            File.WriteAllBytes(png, image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
            File.WriteAllBytes(jpg, image.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray());
        }
        Save("png_decode", SKBitmap.Decode(png));
        Save("jpeg_decode", SKBitmap.Decode(jpg));
        using (var pngData = SKImage.FromBitmap(gradient).Encode(SKEncodedImageFormat.Png, 100))
            Save("png_roundtrip", SKBitmap.Decode(pngData));

        Save("scaled_bitmap", Draw(canvas =>
        {
            using var image = SKImage.FromBitmap(gradient);
            using var paint = new SKPaint();
            canvas.DrawImage(image, new SKRect(10, 10, 60, 40), new SKRect(5, 5, 155, 115),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), paint);
        }));
        using var typeface = SKTypeface.FromFile(Path.Combine(input, "DejaVuSans.ttf"));
        Save("text", Draw(canvas =>
        {
            using var font = new SKFont(typeface, 18) { Edging = SKFontEdging.Antialias };
            using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(0xF8, 0xF0, 0x20, 0xF0) };
            canvas.DrawText("Xbox 360 .NET", 8, 30, font, paint);
            font.Size = 11;
            paint.Color = new SKColor(0xFF, 0xFF, 0xFF, 0xFF);
            canvas.DrawText("The quick brown fox jumps", 4, 60, font, paint);
            canvas.DrawText("over the lazy dog 0123456789", 4, 80, font, paint);
        }));
        Save("blur", Draw(canvas =>
        {
            using var filter = SKImageFilter.CreateBlur(4, 4);
            using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(0x90, 0xF0, 0x50, 0xE0), ImageFilter = filter };
            canvas.DrawRoundRect(30, 25, 100, 70, 12, 12, paint);
        }));

        // Conversions between byte orders and alpha types.
        foreach (var (type, alpha) in new[] { (SKColorType.Rgba8888, SKAlphaType.Premul), (SKColorType.Rgba8888, SKAlphaType.Unpremul),
            (SKColorType.Bgra8888, SKAlphaType.Unpremul), (SKColorType.Gray8, SKAlphaType.Opaque), (SKColorType.Alpha8, SKAlphaType.Premul),
            (SKColorType.Rgb565, SKAlphaType.Opaque), (SKColorType.RgbaF16, SKAlphaType.Premul) })
        {
            var converted = new SKBitmap(new SKImageInfo(Width, Height, type, alpha));
            gradient.PeekPixels().ReadPixels(converted.PeekPixels());
            Save($"convert_{type}_{alpha}", converted);
        }
        // And back: an RGBA unpremul source drawn onto BGRA.
        var rgba = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        gradient.PeekPixels().ReadPixels(rgba.PeekPixels());
        Save("draw_rgba_unpremul", Draw(canvas => canvas.DrawBitmap(rgba, 7, 9)));
        Console.WriteLine("pixel (80,60) of the gradient: {0}", gradient.GetPixel(80, 60));

        // A 1280x720 frame: gradient, a page of text and a blurred panel.
        using var frame = new SKBitmap(new SKImageInfo(1280, 720, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var frameCanvas = new SKCanvas(frame);
        using var frameShader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(1280, 720),
            new[] { new SKColor(0x10, 0x30, 0x60), new SKColor(0x60, 0x10, 0x40) }, SKShaderTileMode.Clamp);
        using var background = new SKPaint { Shader = frameShader };
        using var panel = new SKPaint { IsAntialias = true, Color = new SKColor(0xFF, 0xFF, 0xFF, 0x40),
            ImageFilter = SKImageFilter.CreateBlur(8, 8) };
        using var frameFont = new SKFont(typeface, 16);
        using var textPaint = new SKPaint { IsAntialias = true, Color = SKColors.White };
        var timer = Stopwatch.StartNew();
        const int frames = 5;
        for (int i = 0; i < frames; i++)
        {
            frameCanvas.DrawRect(0, 0, 1280, 720, background);
            frameCanvas.DrawRoundRect(100, 80, 1080, 560, 24, 24, panel);
            for (int line = 0; line < 30; line++)
                frameCanvas.DrawText($"Line {line}: the quick brown fox jumps over the lazy dog", 130, 110 + line * 18, frameFont, textPaint);
        }
        Console.WriteLine("frame 1280x720: {0:F1} ms each", timer.Elapsed.TotalMilliseconds / frames);
        Save("frame", frame);
        return 0;
    }
}
