// How fast the PowerPC backend's code runs typical managed loops on xsdk: doubles and floats kept across a loop,
// struct math as Avalonia's layout does it, 16-bit loads, division by constants, 64-bit arithmetic, array and list
// walks, virtual and interface calls, a throw through frames that keep doubles in registers. Each line prints the
// time one run of a kernel took (its work is fixed, so lines compare between builds), and a checksum, which must stay
// the same between builds. Main returns 0.
// Run by tests/host.c (Work\mono10\Stage-Managed.ps1 -Source Codegen.cs); arguments: kernel names to run (default
// all), "dump" first to only run each once, for env:XSDK_JIT_DUMP.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

public static class Codegen
{
    struct Rect
    {
        public double X, Y, Width, Height;
        public Rect(double x, double y, double w, double h) { X = x; Y = y; Width = w; Height = h; }
        public double Right => X + Width;
        public double Bottom => Y + Height;

        public Rect Union(Rect r)
        {
            double x = Math.Min(X, r.X), y = Math.Min(Y, r.Y);
            return new Rect(x, y, Math.Max(Right, r.Right) - x, Math.Max(Bottom, r.Bottom) - y);
        }

        public Rect Intersect(Rect r)
        {
            double x = Math.Max(X, r.X), y = Math.Max(Y, r.Y);
            double w = Math.Min(Right, r.Right) - x, h = Math.Min(Bottom, r.Bottom) - y;
            return w < 0 || h < 0 ? default : new Rect(x, y, w, h);
        }
    }

    abstract class Shape { public abstract double Area(); }
    sealed class Square : Shape { public double S; public override double Area() => S * S; }
    sealed class Circle : Shape { public double R; public override double Area() => 3.14159 * R * R; }
    interface ICounter { int Next(int x); }
    sealed class Adder : ICounter { public int Step = 3; public int Next(int x) => x + Step; }

    sealed class Node { public int Value; public Node Next; }

    static readonly short[] shorts = new short[4096];
    static readonly ushort[] ushorts = new ushort[4096];
    static readonly int[] ints = new int[4096];
    static readonly double[] doubles = new double[4096];
    static readonly float[] floats = new float[4096];
    static readonly List<int> list = new List<int>();
    static readonly Shape[] shapes = new Shape[256];
    static Node chain;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double Mandelbrot()
    {
        int count = 0;
        for (int py = 0; py < 48; py++)
            for (int px = 0; px < 64; px++)
            {
                double cr = px / 32.0 - 1.5, ci = py / 24.0 - 1.0, zr = 0, zi = 0;
                int i = 0;
                while (i < 64 && zr * zr + zi * zi < 4)
                {
                    double t = zr * zr - zi * zi + cr;
                    zi = 2 * zr * zi + ci;
                    zr = t;
                    i++;
                }
                count += i;
            }
        return count;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double DoubleSum()
    {
        double sum = 0, sq = 0;
        double[] a = doubles;
        for (int i = 0; i < a.Length; i++)
        {
            double v = a[i];
            sum += v;
            sq += v * v;
        }
        return sum + sq;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double FloatSum()
    {
        float sum = 0, sq = 0;
        float[] a = floats;
        for (int i = 0; i < a.Length; i++)
        {
            float v = a[i];
            sum += v;
            sq += v * v;
        }
        return sum + sq;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double RectMath()
    {
        Rect bounds = default, clip = new Rect(10, 10, 600, 400);
        double area = 0;
        for (int i = 0; i < 1000; i++)
        {
            Rect r = new Rect(i % 37, i % 23, 50 + (i & 15), 20 + (i & 7));
            bounds = bounds.Union(r);
            Rect c = r.Intersect(clip);
            area += c.Width * c.Height;
        }
        return area + bounds.Width + bounds.Height;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double IntToDouble()
    {
        double sum = 0;
        int[] a = ints;
        for (int i = 0; i < a.Length; i++)
            sum += a[i] * 0.5;
        return sum + (int)(sum * 0.25);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double ShortSum()
    {
        int sum = 0;
        short[] a = shorts;
        for (int i = 0; i < a.Length; i++)
            sum += a[i];
        ushort[] b = ushorts;
        for (int i = 0; i < b.Length; i++)
            sum += b[i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double DivideByConstants()
    {
        int sum = 0;
        for (int i = 1; i < 4096; i++)
            sum += i / 10 + i % 7 + (int)((uint)i / 3u) + i / 1000;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double MultiplyByConstants()
    {
        int sum = 0;
        for (int i = 1; i < 4096; i++)
            sum += i * 10 + i * 3 + i * 100;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double LongMath()
    {
        long sum = 0;
        for (int i = 1; i < 2048; i++)
        {
            long v = (long)i * 1000003;
            sum += v ^ (v >> 7);
            sum += v / 13;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double ArrayWalk()
    {
        int sum = 0;
        int[] a = ints;
        for (int i = 0; i < a.Length; i++)
            sum += a[i];
        foreach (int v in a)
            sum ^= v;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double ListWalk()
    {
        int sum = 0;
        for (int i = 0; i < list.Count; i++)
            sum += list[i];
        foreach (int v in list)
            sum ^= v;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double SpanWalk()
    {
        int sum = 0;
        ReadOnlySpan<int> s = ints;
        for (int i = 0; i < s.Length; i++)
            sum += s[i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double Pointers()
    {
        int sum = 0;
        for (Node n = chain; n != null; n = n.Next)
            sum += n.Value;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double VirtualCalls()
    {
        double sum = 0;
        Shape[] a = shapes;
        for (int i = 0; i < a.Length; i++)
            sum += a[i].Area();
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double InterfaceCalls()
    {
        ICounter c = new Adder();
        int x = 0;
        for (int i = 0; i < 1000; i++)
            x = c.Next(x);
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double Branches()
    {
        int a = 0, b = 0;
        int[] v = ints;
        for (int i = 0; i < v.Length; i++)
        {
            int x = v[i];
            if (x > 100) a += x; else b -= x;
            if ((x & 3) == 0) a ^= b;
        }
        return a + b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double StringHash()
    {
        string s = "The quick brown fox jumps over the lazy dog";
        int h = 0;
        for (int r = 0; r < 20; r++)
            for (int i = 0; i < s.Length; i++)
                h = h * 31 + s[i];
        return h;
    }

    // Doubles kept in registers across a call that throws through a frame with doubles of its own: the frames between
    // the throw and the catch must have their f14-f31 restored, or FpUnwind's locals change under it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static double Thrower(double a, int n)
    {
        double x = a, y = a * 2, z = a * 3, w = a * 4;
        for (int i = 0; i < n; i++)
        {
            x += y; y += z; z += w; w += x;
        }
        if (n >= 0)
            throw new InvalidOperationException();
        return x + y + z + w;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double Catcher(double a)
    {
        try
        {
            return Thrower(a, 3);
        }
        catch (InvalidOperationException)
        {
            return 1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double FpUnwind()
    {
        double p = 1.5, q = 2.5, r = 3.5, s = 4.5, total = 0;
        for (int i = 0; i < 4; i++)
        {
            total += Catcher(i);
            p += q; q += r; r += s; s += p;
        }
        return total + p * 1000 + q * 100 + r * 10 + s;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Bump(ref int x) => x++;

    // Integer and double locals in registers at once, so some share a number (r27 and f27), with double copies between
    // them and integer uses right after: the copy propagation that runs after the locals get their registers (when one
    // stays on the stack, as `sink` does here by having its address taken) once took `f27 <- fmove f20` as r27's
    // definition.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static double FpIntBank()
    {
        int sink = 0;
        Bump(ref sink);
        int a0 = 1, a1 = 2, a2 = 3, a3 = 5, a4 = 7, a5 = 11, a6 = 13, a7 = 17, acc = 0;
        double d1 = 1.5, d2 = 2.5, d3 = 3.5, d4 = 4.5, d5 = 5.5, d6 = 6.5, d7 = 7.5, sum = 0;
        for (int i = 0; i < 2000; i++)
        {
            sum += d1 * 0.5 - d2 + d3 * 0.25 - d4 + d5 - d6 * 0.125 + d7;
            a0 += 1; a1 += a0 & 3; a2 ^= a1; a3 += a2 & 7; a4 -= a3 & 1; a5 += a4 & 15; a6 ^= a5 >> 1; a7 += a6 & 31;
            double t = sum * 0.001 + i;
            d1 = t; d2 = t; d3 = t; d4 = t; d5 = t; d6 = t; d7 = t;
            acc += (a0 ^ a1) + a2 * 3 - a3 + (a4 ^ a5) + a6 * 5 - a7;
        }
        return sum + acc + sink;
    }

    static readonly (string Name, Func<double> Run)[] kernels =
    {
        ("Mandelbrot", Mandelbrot), ("DoubleSum", DoubleSum), ("FloatSum", FloatSum), ("RectMath", RectMath),
        ("IntToDouble", IntToDouble), ("ShortSum", ShortSum), ("DivideByConstants", DivideByConstants),
        ("MultiplyByConstants", MultiplyByConstants), ("LongMath", LongMath), ("ArrayWalk", ArrayWalk),
        ("ListWalk", ListWalk), ("SpanWalk", SpanWalk), ("Pointers", Pointers), ("VirtualCalls", VirtualCalls),
        ("InterfaceCalls", InterfaceCalls), ("Branches", Branches), ("StringHash", StringHash), ("FpUnwind", FpUnwind), ("FpIntBank", FpIntBank),
    };

    public static int Main(string[] args)
    {
        var random = new Random(1234);
        for (int i = 0; i < 4096; i++)
        {
            shorts[i] = (short)random.Next(-30000, 30000);
            ushorts[i] = (ushort)random.Next(0, 65535);
            ints[i] = random.Next(-1000, 1000);
            doubles[i] = random.NextDouble();
            floats[i] = (float)random.NextDouble();
        }
        for (int i = 0; i < 4096; i++)
            list.Add(ints[i]);
        for (int i = 0; i < shapes.Length; i++)
            shapes[i] = (i & 1) == 0 ? new Square { S = i } : new Circle { R = i };
        for (int i = 0; i < 1024; i++)
            chain = new Node { Value = i, Next = chain };

        bool dump = args.Length > 0 && args[0] == "dump";
        var only = new HashSet<string>(args);
        foreach (var (name, run) in kernels)
        {
            if (only.Count > (dump ? 1 : 0) && !only.Contains(name))
                continue;
            double check = run();
            if (dump)
                continue;
            long runs = 0, start = Stopwatch.GetTimestamp(), end = start + Stopwatch.Frequency / 2, now;
            do
            {
                for (int i = 0; i < 4; i++)
                    run();
                runs += 4;
            } while ((now = Stopwatch.GetTimestamp()) < end);
            double us = (now - start) * 1e6 / Stopwatch.Frequency / runs;
            Console.WriteLine($"{name,-24}{us,12:F1} us  check {check:R}");
        }
        Console.WriteLine("Codegen done");
        return 0;
    }
}
