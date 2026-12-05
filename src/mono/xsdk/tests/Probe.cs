// Small checks of what the runtime does on the console, a step at a time, each with a time limit, for questions the
// bigger tests raise.
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

public static class Probe
{
    static void Step(string name, Func<bool> step)
    {
        Console.WriteLine("... {0}", name);
        var watch = Stopwatch.StartNew();
        bool done;
        try
        {
            done = step();
        }
        catch (Exception e)
        {
            Console.WriteLine("    threw {0}", e);
            return;
        }
        Console.WriteLine("    {0} after {1} ms", done ? "done" : "TIMED OUT", watch.ElapsedMilliseconds);
    }

    public static int Main()
    {
        Step("ManualResetEvent.WaitOne(100) times out", () => !new ManualResetEvent(false).WaitOne(100));
        Step("Monitor.Wait(100) times out", () =>
        {
            object gate = new object();
            lock (gate)
                return !Monitor.Wait(gate, 100);
        });
        Step("Task.Run", () => Task.Run(() => 1).Wait(5000));
        Step("Task.WaitAll of 20", () => Task.WaitAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => i)).ToArray(), 5000));
        Step("Timer fires", () =>
        {
            using var fired = new ManualResetEventSlim();
            using var timer = new Timer(_ => fired.Set(), null, 20, Timeout.Infinite);
            return fired.Wait(5000);
        });
        Step("Task.Delay(20)", () => Task.Delay(20).Wait(5000));
        Step("async with await Task.Yield", () => Yielding().Wait(5000));
        Step("Parallel.For", () => Task.Run(() => Parallel.For(0, 50, i => { })).Wait(5000));
        return 0;
    }

    static async Task Yielding()
    {
        await Task.Yield();
    }
}
