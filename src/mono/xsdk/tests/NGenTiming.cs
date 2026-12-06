// XboxNGen's NGenBench timing loops (XboxNGen test\NGenBench\Timing.cs, compiled in unchanged) on .NET 10's Mono, to
// set against Silverlight on XboxNGen's images (CONSOLE.md, "Against Silverlight and XboxNGen"). The same calls and
// checksums as NGenBench's MainPage.RunTimings, logged the same way: "NGenBench: time <name> <ms> ms". Each loop runs
// twice: the first run includes the JIT compiling it (none under AOT, as none on XboxNGen's images), the second is
// warm.
using System;
using System.Diagnostics;
using NGenBench;

static class NGenTiming
{
    static int failures;

    static void Time(string name, Func<int> loop, int expected)
    {
        for (int run = 0; run < 2; run++)
        {
            Stopwatch watch = Stopwatch.StartNew();
            int result = loop();
            double ms = watch.Elapsed.TotalMilliseconds;
            Console.WriteLine($"NGenBench: time {name} {ms:F1} ms{(run == 0 ? " (first)" : "")}");
            if (result != expected)
            {
                Console.WriteLine($"NGenBench: FAIL {name}: {result}, expected {expected}");
                failures++;
            }
        }
    }

    static int Main(string[] args)
    {
        // "<loop> <seconds>" (app.txt lines after the name): runs that one loop over and over, for a profiler.
        if (args.Length == 2)
        {
            Func<int> body = args[0] switch
            {
                "StringBuild" => () => Timing.StringBuild(300000),
                "DictionaryLookups" => () => Timing.DictionaryLookups(20),
                "ListIterate" => () => Timing.ListIterate(80),
                "FieldObjects" => () => Timing.FieldObjects(8000),
                "Mandelbrot" => () => Timing.Mandelbrot(640, 480),
                _ => () => Timing.MathCalls(4000000),
            };
            Stopwatch total = Stopwatch.StartNew();
            int runs = 0;
            while (total.Elapsed.TotalSeconds < double.Parse(args[1]))
            {
                body();
                runs++;
            }
            Console.WriteLine($"NGenBench: {args[0]} {runs} runs, {total.Elapsed.TotalMilliseconds / runs:F1} ms each");
            return 0;
        }
        Time("StringBuild", () => Timing.StringBuild(300000), 3188890);
        Time("DictionaryLookups", () => Timing.DictionaryLookups(20), 335861660);
        Time("ListIterate", () => Timing.ListIterate(80), 1558554624);
        Time("FieldObjects", () => Timing.FieldObjects(8000), 226160);
        Time("Mandelbrot", () => Timing.Mandelbrot(640, 480), 14481762);
        Time("MathCalls", () => Timing.MathCalls(4000000), 1333334016);
        Console.WriteLine(failures == 0 ? "NGenBench: timings PASS" : $"NGenBench: timings {failures} FAILED");
        return failures;
    }
}
