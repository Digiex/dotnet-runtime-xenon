// What the runtime's calls into native code cost on xsdk: P/Invoke itself, the clocks, randomness, files and
// directories, threads' waits and wakes, sockets over loopback, and memory. Each line prints the time one call took,
// averaged over a run of about 200 ms, so that a call costing far more than its work stands out. Main returns 0
// unless a step throws. Run by tests/host.c (Work\mono10\Stage-Managed.ps1 -Source NativeCalls.cs); an argument,
// a folder, is where the file steps write (by default the app's own).
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

public static class NativeCalls
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetPid")]
    static extern int GetPid();

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetPid")]
    [SuppressGCTransition]
    static extern int GetPidNoTransition();

    static int sink;

    // Runs step in batches until about 200 ms have gone, and prints the time a call took.
    static void Time(string name, int batch, Action step)
    {
        try
        {
            step();
            long start = Stopwatch.GetTimestamp(), calls = 0, end = start + Stopwatch.Frequency / 5;
            long now;
            do
            {
                for (int i = 0; i < batch; i++)
                    step();
                calls += batch;
                now = Stopwatch.GetTimestamp();
            } while (now < end);
            double ns = (now - start) * 1e9 / Stopwatch.Frequency / calls;
            Console.WriteLine("{0,-44} {1,12:F0} ns  ({2} calls)", name, ns, calls);
        }
        catch (Exception e)
        {
            Console.WriteLine("{0,-44} failed: {1}", name, e.GetType().Name + ": " + e.Message);
        }
    }

    static void Rate(string name, long bytes, Action run)
    {
        try
        {
            var watch = Stopwatch.StartNew();
            run();
            double s = watch.Elapsed.TotalSeconds;
            Console.WriteLine("{0,-44} {1,12:F1} MB/s ({2:F0} ms)", name, bytes / 1048576.0 / s, s * 1000);
        }
        catch (Exception e)
        {
            Console.WriteLine("{0,-44} failed: {1}", name, e.GetType().Name + ": " + e.Message);
        }
    }

    public static int Main(string[] args)
    {
        // "pinvoke <seconds>": only P/Invokes, for a profiler to sample (xbdm_profile.py).
        if (args.Length == 2 && args[0] == "pinvoke")
        {
            long until = Environment.TickCount64 + int.Parse(args[1]) * 1000L;
            while (Environment.TickCount64 < until)
                for (int i = 0; i < 10000; i++)
                    sink += GetPid();
            return 0;
        }
        // "files <seconds>": only directory listings and stats, for a profiler.
        if (args.Length == 2 && args[0] == "files")
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "nativecalls-files");
            Directory.CreateDirectory(dir);
            for (int i = 0; i < 100; i++)
                File.WriteAllBytes(Path.Combine(dir, "f" + i + ".dat"), new byte[16]);
            long until = Environment.TickCount64 + int.Parse(args[1]) * 1000L;
            while (Environment.TickCount64 < until)
            {
                sink += Directory.GetFiles(dir).Length;
                sink += File.Exists(Path.Combine(dir, "f7.dat")) ? 1 : 0;
            }
            return 0;
        }
        string folder = Path.Combine(args.Length > 0 ? args[0] : AppContext.BaseDirectory, "nativecalls");
        Directory.CreateDirectory(folder);
        Console.WriteLine("NativeCalls: {0} processors, Stopwatch {1} Hz, files in {2}", Environment.ProcessorCount,
                          Stopwatch.Frequency, folder);

        Console.WriteLine("-- interop and clocks");
        Time("empty loop (one step)", 1000, () => sink++);
        Time("P/Invoke SystemNative_GetPid", 1000, () => sink += GetPid());
        Time("  the same, SuppressGCTransition", 1000, () => sink += GetPidNoTransition());
        Time("Stopwatch.GetTimestamp", 1000, () => sink += (int)Stopwatch.GetTimestamp());
        Time("Environment.TickCount64", 1000, () => sink += (int)Environment.TickCount64);
        Time("Environment.TickCount", 1000, () => sink += Environment.TickCount);
        Time("DateTime.UtcNow", 1000, () => sink += DateTime.UtcNow.Millisecond);
        Time("DateTime.Now", 1000, () => sink += DateTime.Now.Millisecond);
        Time("Environment.ProcessorCount", 1000, () => sink += Environment.ProcessorCount);
        Time("Environment.CurrentManagedThreadId", 1000, () => sink += Environment.CurrentManagedThreadId);

        Console.WriteLine("-- randomness");
        byte[] sixteen = new byte[16];
        Time("Guid.NewGuid", 100, () => sink += Guid.NewGuid().GetHashCode());
        Time("RandomNumberGenerator.Fill(16)", 100, () => RandomNumberGenerator.Fill(sixteen));
        Time("new Random()", 100, () => sink += new Random().Next());
        Time("Random.Shared.Next", 1000, () => sink += Random.Shared.Next());

        Console.WriteLine("-- memory");
        byte[] from = new byte[65536], to = new byte[65536];
        Time("Buffer.BlockCopy 64 KB", 10, () => Buffer.BlockCopy(from, 0, to, 0, from.Length));
        Time("Array.Copy 64 KB", 10, () => Array.Copy(from, to, from.Length));
        Time("Span.CopyTo 64 KB", 10, () => from.AsSpan().CopyTo(to));
        Time("Span.CopyTo 256 B", 1000, () => from.AsSpan(0, 256).CopyTo(to));
        Time("Span.CopyTo 31 B, unaligned", 1000, () => from.AsSpan(3, 31).CopyTo(to.AsSpan(1)));
        Time("Array.Clear 64 KB", 10, () => Array.Clear(to));
        Time("Span.Fill 64 KB", 10, () => to.AsSpan().Fill(7));
        Time("Span.SequenceEqual 64 KB", 10, () => sink += from.AsSpan().SequenceEqual(from) ? 1 : 0);
        Time("Span.IndexOf byte, 64 KB", 10, () => sink += from.AsSpan().IndexOf((byte)1));
        string text = new string('a', 1000) + "b";
        Time("string.IndexOf char, 1000", 100, () => sink += text.IndexOf('b'));
        Time("string.IndexOf ordinal, 1000", 100, () => sink += text.IndexOf("ab", StringComparison.Ordinal));
        Time("string.Equals ordinal ignore case, 1000", 100,
             () => sink += string.Equals(text, text.ToUpperInvariant(), StringComparison.OrdinalIgnoreCase) ? 1 : 0);
        Time("NativeMemory.Alloc+Free 64 B", 1000, () => { unsafe { NativeMemory.Free(NativeMemory.Alloc(64)); } });
        Time("NativeMemory.Alloc+Free 64 KB", 100, () => { unsafe { NativeMemory.Free(NativeMemory.Alloc(65536)); } });
        Time("Marshal.AllocHGlobal+Free 64 B", 1000, () => Marshal.FreeHGlobal(Marshal.AllocHGlobal(64)));
        Time("new byte[64]", 1000, () => sink += new byte[64].Length);
        Time("new byte[64 KB]", 10, () => sink += new byte[65536].Length);
        Time("new byte[1 MB] (large object)", 1, () => sink += new byte[1 << 20].Length);

        Console.WriteLine("-- threads");
        object gate = new object();
        Time("lock, uncontended", 1000, () => { lock (gate) sink++; });
        Time("Interlocked.Increment", 1000, () => Interlocked.Increment(ref sink));
        Time("Interlocked.CompareExchange", 1000, () => Interlocked.CompareExchange(ref sink, 1, 0));
        Time("Thread.Yield", 100, () => Thread.Yield());
        Time("Thread.Sleep(0)", 100, () => Thread.Sleep(0));
        Time("Thread.Sleep(1)", 1, () => Thread.Sleep(1));
        Time("Thread.SpinWait(20)", 1000, () => Thread.SpinWait(20));
        Time("ManualResetEventSlim Set+Reset+Wait", 1000, () => { var e = mres; e.Set(); e.Wait(); e.Reset(); });
        Time("AutoResetEvent Set+WaitOne (same thread)", 100, () => { are.Set(); are.WaitOne(); });
        PingPong();
        Time("Task.Run(...).Wait()", 10, () => Task.Run(() => sink++).Wait());
        Time("await Task.Yield (via thread pool)", 10, () => YieldOnce().Wait());
        Time("new Thread+Start+Join", 1, () => { var t = new Thread(() => sink++); t.Start(); t.Join(); });
        Time("Timer due in 0 ms, waited", 1, () =>
        {
            using var done = new ManualResetEventSlim();
            using var timer = new Timer(_ => done.Set(), null, 0, Timeout.Infinite);
            done.Wait();
        });
        Time("Task.Delay(1).Wait()", 1, () => Task.Delay(1).Wait());

        Console.WriteLine("-- files");
        Files(folder);

        Console.WriteLine("-- sockets (loopback)");
        Sockets();

        Console.WriteLine("NativeCalls done");
        return 0;
    }

    static readonly ManualResetEventSlim mres = new ManualResetEventSlim();
    static readonly AutoResetEvent are = new AutoResetEvent(false);

    static async Task YieldOnce() => await Task.Yield();

    // A wake from another thread and back: what a hand-off between threads costs.
    static void PingPong()
    {
        foreach (bool slim in new[] { true, false })
        {
            var ping = new SemaphoreSlim(0);
            var pong = new SemaphoreSlim(0);
            var pingA = new AutoResetEvent(false);
            var pongA = new AutoResetEvent(false);
            bool stop = false;
            var other = new Thread(() =>
            {
                while (true)
                {
                    if (slim) ping.Wait(); else pingA.WaitOne();
                    if (Volatile.Read(ref stop)) break;
                    if (slim) pong.Release(); else pongA.Set();
                }
            });
            other.Start();
            Time(slim ? "SemaphoreSlim ping-pong, two threads" : "AutoResetEvent ping-pong, two threads", 10, () =>
            {
                if (slim) { ping.Release(); pong.Wait(); } else { pingA.Set(); pongA.WaitOne(); }
            });
            Volatile.Write(ref stop, true);
            if (slim) ping.Release(); else pingA.Set();
            other.Join();
        }
    }

    static void Files(string folder)
    {
        string small = Path.Combine(folder, "small.bin");
        string missing = Path.Combine(folder, "missing.bin");
        string big = Path.Combine(folder, "big.bin");
        File.WriteAllBytes(small, new byte[4096]);
        Time("File.Exists (there)", 10, () => sink += File.Exists(small) ? 1 : 0);
        Time("File.Exists (missing)", 10, () => sink += File.Exists(missing) ? 1 : 0);
        Time("Directory.Exists", 10, () => sink += Directory.Exists(folder) ? 1 : 0);
        Time("new FileInfo().Length", 10, () => sink += (int)new FileInfo(small).Length);
        Time("File.GetLastWriteTimeUtc", 10, () => sink += File.GetLastWriteTimeUtc(small).Second);
        Time("File.ReadAllBytes 4 KB", 10, () => sink += File.ReadAllBytes(small).Length);
        Time("File.OpenRead+Dispose", 10, () => File.OpenRead(small).Dispose());
        Time("File.WriteAllBytes 4 KB", 10, () => File.WriteAllBytes(small, from4k));
        using (var s = File.OpenRead(small))
        {
            byte[] one = new byte[1];
            Time("FileStream.Read 1 B (buffered), seek 0", 1000, () => { s.Position = 0; sink += s.Read(one, 0, 1); });
            Time("RandomAccess.Read 1 B", 100, () => sink += RandomAccess.Read(s.SafeFileHandle, one, 0));
        }
        string many = Path.Combine(folder, "many");
        Directory.CreateDirectory(many);
        for (int i = 0; i < 100; i++)
            File.WriteAllBytes(Path.Combine(many, "f" + i + ".dat"), from4k);
        Time("Directory.GetFiles, 100 files", 1, () => sink += Directory.GetFiles(many).Length);
        Time("DirectoryInfo.GetFiles+Length, 100", 1, () =>
        {
            foreach (var f in new DirectoryInfo(many).GetFiles())
                sink += (int)f.Length;
        });
        Time("Directory.EnumerateFiles, 100", 1, () =>
        {
            foreach (var f in Directory.EnumerateFiles(many))
                sink++;
        });

        const int size = 32 << 20;
        byte[] block = new byte[1 << 20];
        new Random(1).NextBytes(block);
        Rate("FileStream write 32 MB, 1 MB writes", size, () =>
        {
            using var s = new FileStream(big, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
            for (int done = 0; done < size; done += block.Length)
                s.Write(block, 0, block.Length);
        });
        Rate("FileStream write 32 MB, 4 KB writes", size, () =>
        {
            using var s = new FileStream(big, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
            for (int done = 0; done < size; done += 4096)
                s.Write(block, done % block.Length, 4096);
        });
        Rate("FileStream read 32 MB, 1 MB reads", size, () =>
        {
            using var s = File.OpenRead(big);
            while (s.Read(block, 0, block.Length) > 0) { }
        });
        Rate("FileStream read 32 MB, 4 KB reads", size, () =>
        {
            using var s = File.OpenRead(big);
            while (s.Read(block, 0, 4096) > 0) { }
        });
        Rate("FileStream read 32 MB, 64 KB async", size, () =>
        {
            using var s = new FileStream(big, FileMode.Open, FileAccess.Read, FileShare.Read, 1, true);
            while (s.ReadAsync(block, 0, 65536).GetAwaiter().GetResult() > 0) { }
        });
        Rate("File.ReadAllBytes 32 MB", size, () => sink += File.ReadAllBytes(big).Length);
        Rate("File.Copy 32 MB", size, () => File.Copy(big, big + ".copy", true));
        Time("File.Delete+Create", 1, () => { File.Delete(small); File.WriteAllBytes(small, from4k); });
        try
        {
            Directory.Delete(folder, true);
        }
        catch (IOException e)
        {
            Console.WriteLine("cleaning up: " + e.Message);
        }
    }

    static readonly byte[] from4k = new byte[4096];

    static void Sockets()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Any, 0));
        listener.Listen(4);
        int port = ((IPEndPoint)listener.LocalEndPoint).Port;
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.NoDelay = true;
        client.Connect(new IPEndPoint(IPAddress.Loopback, port));
        using var server = listener.Accept();
        server.NoDelay = true;
        byte[] one = new byte[1], got = new byte[1];
        Time("TCP 1 B send+receive, blocking, one thread", 10, () => { client.Send(one); server.Receive(got); });
        var echo = new Thread(() =>
        {
            try
            {
                while (server.Receive(got) > 0)
                    server.Send(got);
            }
            catch (SocketException) { }
        });
        echo.Start();
        byte[] back = new byte[1];
        Time("TCP 1 B round trip, blocking echo thread", 10, () => { client.Send(one); client.Receive(back); });
        Time("Socket.Poll(0) read, nothing there", 100, () => sink += client.Poll(0, SelectMode.SelectRead) ? 1 : 0);
        Time("Socket.Available", 100, () => sink += client.Available);
        client.Shutdown(SocketShutdown.Send);
        echo.Join();

        using var a = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        a.Connect(new IPEndPoint(IPAddress.Loopback, port));
        using var b = listener.Accept();
        var ns = new NetworkStream(b);
        var echoAsync = Task.Run(async () =>
        {
            byte[] buf = new byte[1];
            while (await ns.ReadAsync(buf, 0, 1) > 0)
                await ns.WriteAsync(buf, 0, 1);
        });
        var nsA = new NetworkStream(a);
        Time("TCP 1 B round trip, async both ends", 10, () =>
        {
            nsA.WriteAsync(one, 0, 1).GetAwaiter().GetResult();
            nsA.ReadAsync(back, 0, 1).GetAwaiter().GetResult();
        });
        a.Shutdown(SocketShutdown.Send);
        echoAsync.Wait(5000);

        using var u1 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var u2 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        u2.Bind(new IPEndPoint(IPAddress.Any, 0));
        var to = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)u2.LocalEndPoint).Port);
        byte[] dgram = new byte[64], into = new byte[64];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        Time("UDP 64 B SendTo+ReceiveFrom, one thread", 10, () => { u1.SendTo(dgram, to); u2.ReceiveFrom(into, ref from); });
        Time("new Socket+Dispose (TCP)", 10, () => new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp).Dispose());

        using var bulkA = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        bulkA.Connect(new IPEndPoint(IPAddress.Loopback, port));
        using var bulkB = listener.Accept();
        const int total = 16 << 20;
        var sender = new Thread(() =>
        {
            byte[] chunk = new byte[65536];
            for (int done = 0; done < total; done += chunk.Length)
                bulkA.Send(chunk);
            bulkA.Shutdown(SocketShutdown.Send);
        });
        Rate("TCP 16 MB over loopback, 64 KB, blocking", total, () =>
        {
            sender.Start();
            byte[] chunk = new byte[65536];
            while (bulkB.Receive(chunk) > 0) { }
            sender.Join();
        });
    }
}
