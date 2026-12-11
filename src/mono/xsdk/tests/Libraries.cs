// The class libraries a console title leans on, through System.Native on xsdk: files and folders, threads and locks,
// the thread pool, Task and async, timers, clocks and the GC's finalizers. Each check prints PASS or FAIL and why;
// Main returns how many failed. Run by tests/host.c (Work\mono10\Stage-Managed.ps1 -Source Libraries.cs).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public static class Libraries
{
    static int failed;

    static void Check(string name, Func<string> test)
    {
        string problem;
        var watch = Stopwatch.StartNew();
        try
        {
            problem = test();
        }
        catch (Exception e)
        {
            problem = e.GetType().Name + ": " + e.Message + "\n" + e.StackTrace;
        }
        if (problem == null)
        {
            Console.WriteLine("PASS {0} ({1} ms)", name, watch.ElapsedMilliseconds);
        }
        else
        {
            failed++;
            Console.WriteLine("FAIL {0}: {1}", name, problem);
        }
    }

    static string Expect<T>(T actual, T expected, string what) =>
        EqualityComparer<T>.Default.Equals(actual, expected) ? null : $"{what}: {actual}, expected {expected}";

    class Finalized
    {
        public static int Count;
        ~Finalized() => Interlocked.Increment(ref Count);
    }

    static async Task<int> AddLater(int a, int b)
    {
        await Task.Delay(20);
        await Task.Yield();
        return a + b;
    }

    public static int Main()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "libraries-test");
        Console.WriteLine("Base directory {0}, temp {1}, {2} processors, {3}", AppContext.BaseDirectory, Path.GetTempPath(),
            Environment.ProcessorCount, Environment.OSVersion);

        Check("clocks", () =>
        {
            var watch = Stopwatch.StartNew();
            Thread.Sleep(50);
            long elapsed = watch.ElapsedMilliseconds;
            if (elapsed < 45 || elapsed > 1000)
                return $"Sleep(50) took {elapsed} ms by Stopwatch";
            DateTime now = DateTime.UtcNow;
            if (now.Year < 2000)
                return $"UtcNow is {now:O}";
            Console.WriteLine("     UtcNow {0:O}, Now {1:O}, Stopwatch {2} Hz", now, DateTime.Now, Stopwatch.Frequency);
            return null;
        });

        Check("files", () =>
        {
            if (Directory.Exists(folder))
                DeleteFolder(folder);
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "text.txt");
            File.WriteAllText(path, "line one\nline two\n");
            File.AppendAllText(path, "line three\n");
            string[] lines = File.ReadAllLines(path);
            if (lines.Length != 3 || lines[2] != "line three")
                return "read back: " + string.Join("|", lines);
            using (var stream = new FileStream(Path.Combine(folder, "data.bin"), FileMode.Create, FileAccess.ReadWrite))
            {
                var bytes = Enumerable.Range(0, 100_000).Select(i => (byte)i).ToArray();
                stream.Write(bytes, 0, bytes.Length);
                stream.Position = 50_000;
                if (stream.ReadByte() != 50_000 % 256)
                    return "seek and read";
                if (stream.Length != 100_000)
                    return "length " + stream.Length;
            }
            var info = new FileInfo(path);
            if (info.Length != "line one\nline two\nline three\n".Length)
                return "FileInfo.Length " + info.Length;
            File.Move(path, Path.Combine(folder, "moved.txt"));
            string names = string.Join(",", Directory.GetFiles(folder).Select(Path.GetFileName).OrderBy(n => n));
            if (names != "data.bin,moved.txt")
                return "listing: " + names;
            Directory.CreateDirectory(Path.Combine(folder, "sub", "deeper"));
            if (Directory.GetDirectories(folder, "*", SearchOption.AllDirectories).Length != 2)
                return "recursive listing";
            string temp = Path.GetTempFileName();
            File.WriteAllText(temp, "scratch");
            File.Delete(temp);
            if (File.Exists(temp))
                return "temp file " + temp + " is still there";
            DeleteFolder(folder);
            return Directory.Exists(folder) ? "the folder is still there" : null;
        });

        Check("threads and locks", () =>
        {
            int counter = 0;
            object gate = new object();
            var threads = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
            {
                for (int i = 0; i < 10_000; i++)
                {
                    lock (gate)
                        counter++;
                }
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            return Expect(counter, 40_000, "counter");
        });

        Check("events and Monitor.Wait", () =>
        {
            var ready = new ManualResetEventSlim();
            var done = new AutoResetEvent(false);
            int value = 0;
            var thread = new Thread(() =>
            {
                ready.Wait();
                value = 7;
                done.Set();
            });
            thread.Start();
            ready.Set();
            if (!done.WaitOne(5000))
                return "AutoResetEvent never set";
            thread.Join();
            return Expect(value, 7, "value");
        });

        Check("thread pool", () =>
        {
            var countdown = new CountdownEvent(100);
            var seen = new ConcurrentDictionary<int, bool>();
            for (int i = 0; i < 100; i++)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    seen[Environment.CurrentManagedThreadId] = true;
                    countdown.Signal();
                });
            }
            if (!countdown.Wait(10_000))
                return $"{countdown.CurrentCount} work items never ran";
            Console.WriteLine("     ran on {0} pool threads", seen.Count);
            return null;
        });

        Check("Task and async", () =>
        {
            var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(() => i * i)).ToArray();
            Task.WaitAll(tasks);
            int sum = tasks.Sum(t => t.Result);
            if (sum != Enumerable.Range(0, 20).Sum(i => i * i))
                return "Task.Run results " + sum;
            int added = AddLater(2, 3).GetAwaiter().GetResult();
            if (added != 5)
                return "async result " + added;
            var parallel = new ConcurrentBag<int>();
            Parallel.For(0, 50, i => parallel.Add(i));
            return Expect(parallel.Count, 50, "Parallel.For");
        });

        Check("timers", () =>
        {
            int ticks = 0;
            using var fired = new CountdownEvent(3);
            using var timer = new Timer(_ =>
            {
                if (Interlocked.Increment(ref ticks) <= 3)
                    fired.Signal();
            }, null, 10, 20);
            if (!fired.Wait(5000))
                return $"{ticks} ticks in 5 s";
            var delay = Stopwatch.StartNew();
            Task.Delay(100).Wait();
            return delay.ElapsedMilliseconds < 90 ? $"Task.Delay(100) took {delay.ElapsedMilliseconds} ms" : null;
        });

        Check("GC and finalizers", () =>
        {
            MakeGarbage();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (Finalized.Count < 900)
                return $"{Finalized.Count} of 1000 finalized";
            // Made elsewhere: Mono scans stacks conservatively, so a reference left in this frame could keep it alive.
            var weak = DeadWeakReference();
            GC.Collect();
            return weak.IsAlive ? "a dead object's weak reference is alive" : null;
        });

        Check("strings and formatting", () =>
        {
            var builder = new StringBuilder();
            builder.AppendFormat("{0:N2}|{1:X8}|{2}|{3:yyyy-MM-dd}", 1234567.891, 0xBEEF, 3.5e-7, new DateTime(2026, 12, 5));
            string text = builder.ToString();
            if (text != "1,234,567.89|0000BEEF|3.5E-07|2026-12-05")
                return text;
            if (double.Parse("2.5") != 2.5 || int.Parse("-42") != -42)
                return "parsing";
            byte[] utf8 = Encoding.UTF8.GetBytes("Xbox 360 ✓");
            return Expect(Encoding.UTF8.GetString(utf8), "Xbox 360 ✓", "UTF-8 round trip");
        });

        Check("environment", () =>
        {
            Environment.SetEnvironmentVariable("XENON_TEST", "yes");
            if (Environment.GetEnvironmentVariable("XENON_TEST") != "yes")
                return "environment variable";
            Console.WriteLine("     machine {0}, user {1}, home {2}, tick count {3}", Environment.MachineName,
                Environment.UserName, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.TickCount64);
            return Expect(Environment.UserName, "xbox", "UserName");
        });

        Check("an assembly's name from its file", () =>
        {
            // System.Reflection.Metadata maps a file over 16 KB to read it, which xsdk's mmap refuses (ENOTSUP); it
            // reads the file instead. System.Linq.dll, staged with the app, is well over 16 KB.
            string path = Path.Combine(AppContext.BaseDirectory, "System.Linq.dll");
            if (!File.Exists(path) || new FileInfo(path).Length <= 16 * 1024)
                return "no System.Linq.dll over 16 KB beside the app";
            return Expect(System.Reflection.AssemblyName.GetAssemblyName(path).Name, "System.Linq", "name");
        });

        Console.WriteLine("Libraries: {0} failed", failed);
        return failed;
    }

    // Xenia lists a folder by each child's place in a list that a delete shortens, so a recursive delete, which deletes
    // as it lists, skips the entry after each one it deletes (a FATX folder keeps a deleted entry's place). A second
    // pass gets what the first missed.
    static void DeleteFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, true);
        }
        catch (IOException e) when (Directory.Exists(folder))
        {
            Console.WriteLine("     known Xenia issue, deleting again: {0}", e.Message);
            Directory.Delete(folder, true);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static WeakReference DeadWeakReference() => new WeakReference(new object());

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void MakeGarbage()
    {
        for (int i = 0; i < 1000; i++)
            new Finalized();
    }
}
