// Pieces of NGenTiming's slow loops (StringBuild, MathCalls, DictionaryLookups), timed apart to find what's slow.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

static class NGenProbe
{
    static void Time(string name, Func<double> body)
    {
        body();
        Stopwatch watch = Stopwatch.StartNew();
        double result = body();
        Console.WriteLine($"probe {name}: {watch.Elapsed.TotalMilliseconds:F1} ms ({result})");
    }

    static int Main()
    {
        const int n = 200000;
        // The parts of a loop like MathCalls: integer work only, a double sum, int-to-double, fsqrt.
        Time("int sum x200k", () => { int s = 0; for (int i = 1; i <= n; i++) s += i ^ (s >> 3); return s; });
        Time("double += 1.5 x200k", () => { double s = 0, d = 1.5; for (int i = 1; i <= n; i++) s += d; return s; });
        Time("double += (double)i x200k", () => { double s = 0; for (int i = 1; i <= n; i++) s += i; return s; });
        Time("double d += 1, s += Math.Sqrt(d) x200k", () => { double s = 0, d = 0; for (int i = 1; i <= n; i++) { d += 1; s += Math.Sqrt(d); } return s; });
        Time("double d += 1, s += d * d x200k", () => { double s = 0, d = 0; for (int i = 1; i <= n; i++) { d += 1; s += d * d; } return s; });
        // Math.Sin's cost apart: the icall's own (Math.Floor, cheap in C), sin without argument reduction, with it.
        Time("Math.Floor(d) x200k", () => { double s = 0, d = 0.25; for (int i = 1; i <= n; i++) { d += 1e-6; s += Math.Floor(d); } return s; });
        Time("Math.Sin(d < pi/4) x200k", () => { double s = 0, d = 0.25; for (int i = 1; i <= n; i++) { d += 1e-6; s += Math.Sin(d); } return s; });
        Time("Math.Sin(d ~ 100) x200k", () => { double s = 0, d = 100; for (int i = 1; i <= n; i++) { d += 1e-3; s += Math.Sin(d); } return s; });
        Time("Math.Sqrt x200k",() => { double s = 0; for (int i = 1; i <= n; i++) s += Math.Sqrt(i); return s; });
        Time("Math.Sin x200k", () => { double s = 0; for (int i = 1; i <= n; i++) s += Math.Sin(i * 0.001); return s; });
        Time("Math.Round x200k", () => { double s = 0; for (int i = 1; i <= n; i++) s += Math.Round(i * 0.3); return s; });
        Time("int.ToString x200k", () => { int s = 0; for (int i = 0; i < n; i++) s += i.ToString().Length; return s; });
        Time("sb.Append(string) x200k", () => { var sb = new StringBuilder(); for (int i = 0; i < n; i++) { sb.Append("item"); if (sb.Length > 4000) sb.Length = 0; } return sb.Length; });
        Time("sb.Append(int) x200k", () => { var sb = new StringBuilder(); for (int i = 0; i < n; i++) { sb.Append(i); if (sb.Length > 4000) sb.Length = 0; } return sb.Length; });
        Time("sb.Append(char) x200k", () => { var sb = new StringBuilder(); for (int i = 0; i < n; i++) { sb.Append(','); if (sb.Length > 4000) sb.Length = 0; } return sb.Length; });
        Time("sb.ToString 4000 x200", () => { var sb = new StringBuilder(new string('x', 4000)); int s = 0; for (int i = 0; i < 200; i++) s += sb.ToString().Length; return s; });
        var numbers = new Dictionary<int, int>();
        for (int i = 0; i < 10000; i++) numbers[i * 7] = i;
        Time("Dictionary<int,int>.TryGetValue x200k", () => { int s = 0; for (int k = 0; k < n; k++) if (numbers.TryGetValue(k, out int v)) s += v; return s; });
        var names = new Dictionary<string, int>();
        string[] keys = new string[500];
        for (int i = 0; i < keys.Length; i++) { keys[i] = "key" + i; names[keys[i]] = i; }
        Time("Dictionary<string,int>[] x20k", () => { int s = 0; for (int r = 0; r < 40; r++) for (int i = 0; i < keys.Length; i++) s += names[keys[i]]; return s; });
        Time("string.GetHashCode x20k", () => { int s = 0; for (int r = 0; r < 40; r++) for (int i = 0; i < keys.Length; i++) s ^= keys[i].GetHashCode(); return s; });
        return 0;
    }
}
