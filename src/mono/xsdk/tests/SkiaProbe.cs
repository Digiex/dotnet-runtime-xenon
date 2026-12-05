// Prints the bytes a few SkiaSharp fills leave in a BGRA premul pixel, each path on its own: for finding which of
// Skia's blitters gets big-endian wrong. The colour is #C0306090 (A, R, G, B), so a right pixel is 6C 48 24 C0
// (premultiplied B, G, R, A).
using System;
using SkiaSharp;

public static class SkiaProbe
{
    static void Show(string name, Action<SKBitmap, SKCanvas> fill)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(8, 4, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        fill(bitmap, canvas);
        byte[] bytes = bitmap.Bytes;
        Console.WriteLine("{0,-28} {1:X2} {2:X2} {3:X2} {4:X2}", name, bytes[0], bytes[1], bytes[2], bytes[3]);
    }

    public static int Main()
    {
        var color = new SKColor(0x30, 0x60, 0x90, 0xC0);
        var opaque = new SKColor(0x30, 0x60, 0x90, 0xFF);
        Show("Erase", (bitmap, canvas) => bitmap.Erase(color));
        Show("Clear", (bitmap, canvas) => canvas.Clear(color));
        Show("Clear opaque", (bitmap, canvas) => canvas.Clear(opaque));
        Show("DrawColor Src", (bitmap, canvas) => canvas.DrawColor(color, SKBlendMode.Src));
        Show("DrawRect Src", (bitmap, canvas) =>
        {
            using var paint = new SKPaint { Color = color, BlendMode = SKBlendMode.Src };
            canvas.DrawRect(0, 0, 8, 4, paint);
        });
        Show("DrawRect SrcOver on clear", (bitmap, canvas) =>
        {
            bitmap.Erase(SKColors.Transparent);
            using var paint = new SKPaint { Color = color };
            canvas.DrawRect(0, 0, 8, 4, paint);
        });
        Show("DrawRect opaque", (bitmap, canvas) =>
        {
            using var paint = new SKPaint { Color = opaque };
            canvas.DrawRect(0, 0, 8, 4, paint);
        });
        Show("Shader Src", (bitmap, canvas) =>
        {
            using var shader = SKShader.CreateColor(color);
            using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
            canvas.DrawRect(0, 0, 8, 4, paint);
        });
        Show("GetPixel after Erase", (bitmap, canvas) =>
        {
            bitmap.Erase(color);
            Console.WriteLine("  GetPixel: {0}", bitmap.GetPixel(0, 0));
        });
        return 0;
    }
}
