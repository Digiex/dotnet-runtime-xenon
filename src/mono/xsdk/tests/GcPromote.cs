// Nursery promotion probe: runs allocation patterns whose objects all die young, each for a few seconds, so that the
// GC log (env:MONO_LOG_LEVEL=debug, env:MONO_LOG_MASK=gc in app.txt) shows how much each minor collection promotes.
// Every pattern keeps nothing between rounds; a minor collection should promote little more than one round.
// Arguments: seconds per pattern (default 4), then pattern names (default all).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

static class GcPromote
{
    static double sink;

    // AvaloniaBench's alloc load: 500 titles' strings, a dictionary, a sort, lookups and a join.
    static double Library(int round)
    {
        var byKey = new Dictionary<string, string>();
        var names = new List<string>();
        for (int i = 0; i < 500; i++)
        {
            string name = $"Title {(i * 7919 + round) % 1000} ({i})";
            names.Add(name);
            byKey[$"{i:X8}"] = name;
        }
        names.Sort(StringComparer.Ordinal);
        int found = 0;
        for (int i = 0; i < 500; i += 3)
            found += byKey.TryGetValue($"{i:X8}", out string value) ? value.Length : 0;
        return found + string.Join(", ", names).Length;
    }

    // Short strings only, none kept.
    static double Strings(int round)
    {
        int n = 0;
        for (int i = 0; i < 1000; i++)
            n += (round + i).ToString().Length;
        return n;
    }

    // Small objects, none kept.
    static double Objects(int round)
    {
        int n = 0;
        for (int i = 0; i < 2000; i++)
            n += new object[2] { null, null }.Length;
        return n;
    }

    // A list of 1000 strings kept for the round: the list's array is written after it may have been promoted.
    static double ListOfStrings(int round)
    {
        var list = new List<string>();
        for (int i = 0; i < 1000; i++)
            list.Add(new string('x', 8));
        return list.Count;
    }

    // The same with the list's array allocated at its full size first.
    static double PresizedList(int round)
    {
        var list = new List<string>(1000);
        for (int i = 0; i < 1000; i++)
            list.Add(new string('x', 8));
        return list.Count;
    }

    // The library pattern's parts, one at a time.
    static double Formatted(int round)
    {
        int n = 0;
        for (int i = 0; i < 500; i++)
            n += $"Title {(i * 7919 + round) % 1000} ({i})".Length + $"{i:X8}".Length;
        return n;
    }

    static double Concatenated(int round)
    {
        int n = 0;
        for (int i = 0; i < 500; i++)
            n += ("Title " + ((i * 7919 + round) % 1000).ToString() + " (" + i.ToString() + ")").Length;
        return n;
    }

    static readonly string[] Keys = BuildKeys();
    static string[] BuildKeys()
    {
        var keys = new string[500];
        for (int i = 0; i < 500; i++)
            keys[i] = "K" + i.ToString();
        return keys;
    }

    static double DictionaryOnly(int round)
    {
        var byKey = new Dictionary<string, string>();
        for (int i = 0; i < 500; i++)
            byKey[Keys[i]] = Keys[(i + round) % 500];
        return byKey.Count;
    }

    static double SortOnly(int round)
    {
        var names = new List<string>(Keys);
        names.Sort(StringComparer.Ordinal);
        return names.Count;
    }

    static double JoinOnly(int round) => string.Join(", ", Keys).Length;

    // A dictionary of young strings, keys and values both made in the round.
    static double DictionaryFresh(int round)
    {
        var byKey = new Dictionary<string, string>();
        for (int i = 0; i < 500; i++)
            byKey["K" + i.ToString()] = "V" + (i + round).ToString();
        return byKey.Count;
    }

    // Young strings as values only.
    static double DictionaryIntKeys(int round)
    {
        var byKey = new Dictionary<int, string>();
        for (int i = 0; i < 500; i++)
            byKey[i] = "V" + (i + round).ToString();
        return byKey.Count;
    }

    // 300 entries: the entries array (331 of 16 bytes) stays under SGen's 8000-byte limit, in the nursery.
    static double DictionarySmall(int round)
    {
        int n = 0;
        for (int part = 0; part < 2; part++)
        {
            var byKey = new Dictionary<int, string>();
            for (int i = 0; i < 300; i++)
                byKey[i] = "V" + (i + round).ToString();
            n += byKey.Count;
        }
        return n;
    }

    // One dictionary kept and cleared each round: its arrays stay in the large object space, holding only this round's.
    static readonly Dictionary<int, string> Reused = new Dictionary<int, string>();
    static double DictionaryReused(int round)
    {
        Reused.Clear();
        for (int i = 0; i < 500; i++)
            Reused[i] = "V" + (i + round).ToString();
        return Reused.Count;
    }

    struct Entry
    {
        public int Hash;
        public string Value;
    }

    // An array of structs holding young strings, as a dictionary's entries are.
    static double StructArray(int round)
    {
        var entries = new Entry[500];
        for (int i = 0; i < 500; i++)
            entries[i] = new Entry { Hash = i, Value = "V" + (i + round).ToString() };
        return entries.Length;
    }

    static readonly (string Name, Func<int, double> Body)[] Patterns =
    {
        ("objects", Objects), ("strings", Strings), ("list", ListOfStrings), ("presized", PresizedList),
        ("library", Library), ("formatted", Formatted), ("concat", Concatenated), ("dictionary", DictionaryOnly),
        ("sort", SortOnly), ("join", JoinOnly), ("dictfresh", DictionaryFresh), ("dictint", DictionaryIntKeys),
        ("structs", StructArray), ("dictsmall", DictionarySmall), ("dictreuse", DictionaryReused),
    };

    static void Run(string name, Func<int, double> body, double seconds)
    {
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1);
        long bytes = GC.GetTotalAllocatedBytes();
        var watch = Stopwatch.StartNew();
        int rounds = 0;
        Console.WriteLine($"pattern {name}: start");
        while (watch.Elapsed.TotalSeconds < seconds)
            sink += body(rounds++);
        double perRound = (GC.GetTotalAllocatedBytes() - bytes) / (double)Math.Max(rounds, 1);
        Console.WriteLine($"pattern {name}: {rounds} rounds in {watch.Elapsed.TotalSeconds:F1} s, {perRound / 1024:F1} KB a round, " +
            $"collections {GC.CollectionCount(0) - gen0}/{GC.CollectionCount(1) - gen1}");
    }

    static int Main(string[] args)
    {
        double seconds = args.Length > 0 && double.TryParse(args[0], out double s) ? s : 4;
        var wanted = new HashSet<string>(args.Length > 1 ? args[1..] : Array.Empty<string>());
        bool onThread = Environment.GetEnvironmentVariable("GC_PROMOTE_THREAD") == "1";
        foreach (var (name, body) in Patterns)
        {
            if (wanted.Count > 0 && !wanted.Contains(name))
                continue;
            if (onThread)
            {
                var thread = new Thread(() => Run(name, body, seconds));
                thread.Start();
                thread.Join();
            }
            else
            {
                Run(name, body, seconds);
            }
        }
        Console.WriteLine($"PASS {sink > 0}");
        return 0;
    }
}
