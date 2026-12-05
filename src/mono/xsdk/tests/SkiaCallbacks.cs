// Native code calling back into managed code through SkiaSharp and HarfBuzzSharp, the way Avalonia loads and shapes
// text: an SKTypeface read from a managed Stream (Skia calls back to read and seek it), and a HarfBuzz face whose
// tables come from a managed callback, as blobs over unmanaged memory freed by a release callback. Prints what it
// gets, for diffing against a PC run; the shaping lines don't depend on the platform's rasteriser and should match
// exactly. Argument: the folder DejaVuSans.ttf is in.
using System;
using System.IO;
using System.Runtime.InteropServices;
using HarfBuzzSharp;
using SkiaSharp;

public static class SkiaCallbacks
{
    static int released;

    public static int Main(string[] args)
    {
        string folder = args.Length > 0 ? args[0] : ".";
        byte[] fontBytes = File.ReadAllBytes(Path.Combine(folder, "DejaVuSans.ttf"));

        // Skia reads the font through the managed stream's callbacks.
        using var typeface = SKTypeface.FromStream(new MemoryStream(fontBytes));
        if (typeface == null)
        {
            Console.WriteLine("FAIL: SKTypeface.FromStream returned null");
            return 1;
        }
        Console.WriteLine($"typeface {typeface.FamilyName}, {typeface.GlyphCount} glyphs, {typeface.UnitsPerEm} units/em");
        Console.WriteLine($"tables {string.Join(" ", Array.ConvertAll(typeface.GetTableTags(), t => ((Tag)t).ToString()))}");
        ushort[] glyphs = typeface.GetGlyphs("Xbox 360");
        Console.WriteLine($"glyphs of \"Xbox 360\": {string.Join(" ", glyphs)}");

        // HarfBuzz asks for each table it needs through the callback; the blobs free their copies when it lets go.
        int failures = 0;
        using (var face = new Face((f, tag) =>
        {
            int size = typeface.GetTableSize(tag);
            if (size == 0)
                return null;
            IntPtr data = Marshal.AllocHGlobal(size);
            if (!typeface.TryGetTableData(tag, 0, size, data))
            {
                Marshal.FreeHGlobal(data);
                return null;
            }
            return new Blob(data, size, MemoryMode.ReadOnly, () =>
            {
                Marshal.FreeHGlobal(data);
                released++;
            });
        }))
        {
            face.UnitsPerEm = typeface.UnitsPerEm;
            using var font = new HarfBuzzSharp.Font(face);
            font.SetFunctionsOpenType();
            foreach (string text in new[] { "Xbox 360 .NET", "office fi ffl", "AVATAR Wavy", "Ångström — café" })
            {
                using var buffer = new HarfBuzzSharp.Buffer();
                buffer.AddUtf16(text);
                buffer.GuessSegmentProperties();
                font.Shape(buffer);
                GlyphInfo[] infos = buffer.GlyphInfos;
                GlyphPosition[] positions = buffer.GlyphPositions;
                var line = new System.Text.StringBuilder($"shape \"{text}\":");
                for (int i = 0; i < infos.Length; i++)
                    line.Append($" {infos[i].Codepoint}@{infos[i].Cluster}+{positions[i].XAdvance}");
                Console.WriteLine(line);
                if (infos.Length == 0)
                    failures++;
            }
        }
        // Blob release callbacks run when HarfBuzz drops the face's cached tables.
        Console.WriteLine($"blobs released: {(released > 0 ? "yes" : "no")}");
        if (released == 0)
            failures++;

        // A managed font drawn: the stream-loaded typeface works for rasterising too.
        using var bitmap = new SKBitmap(new SKImageInfo(64, 32, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        using (var skFont = new SKFont(typeface, 20))
        using (var paint = new SKPaint { Color = SKColors.White })
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawText("Ag", 4, 24, skFont, paint);
        }
        long lit = 0;
        foreach (byte b in bitmap.Bytes)
            lit += b > 128 ? 1 : 0;
        Console.WriteLine($"drawn: {(lit > 100 ? "yes" : "no")}");
        if (lit <= 100)
            failures++;

        Console.WriteLine(failures == 0 ? "PASS" : $"FAIL: {failures}");
        return failures == 0 ? 0 : 1;
    }
}
