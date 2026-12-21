// The console's drives through System.IO: their roots, sizes and listings. Main's arguments, or by default the hard
// disk, name the folders whose listings are compared with FileInfo's own answers.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

public static class Drives
{
    static int failures;

    static void Check(string name, Func<string> test)
    {
        string problem;
        try
        {
            problem = test();
        }
        catch (Exception e)
        {
            problem = e.GetType().Name + ": " + e.Message;
        }
        Console.WriteLine("{0} {1}{2}", problem == null ? "PASS" : "FAIL", name, problem == null ? "" : ": " + problem);
        failures += problem == null ? 0 : 1;
    }

    public static int Main(string[] args)
    {
        Check("DriveInfo.GetDrives has the hard disk, each drive a size and a format", () =>
        {
            DriveInfo[] drives = DriveInfo.GetDrives();
            foreach (DriveInfo drive in drives)
            {
                Console.WriteLine("  {0}: {1}, {2}, {3} of {4} bytes free", drive.Name, drive.DriveFormat, drive.DriveType,
                    drive.AvailableFreeSpace, drive.TotalSize);
                if (drive.TotalSize <= 0 || drive.DriveType == DriveType.Unknown || !Directory.Exists(drive.Name))
                    return drive.Name + " has no size or type, or isn't a folder";
            }
            return drives.Any(d => d.Name == "/hdd:/") ? null : "no hard disk";
        });
        Check("a drive that isn't there", () =>
        {
            try
            {
                return "it has " + new DriveInfo("/Device/NoSuchDevice").AvailableFreeSpace + " bytes free";
            }
            catch (DriveNotFoundException)
            {
                return null;
            }
        });
        Check("a file made and grown after the listing", () =>
        {
            string folder = Path.Combine(AppContext.BaseDirectory, "drives-test");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "file.bin");
            File.WriteAllBytes(path, new byte[10]);
            FileInfo listed = new DirectoryInfo(folder).GetFiles().Single();
            File.WriteAllBytes(path, new byte[20]);
            long before = listed.Length;
            listed.Refresh();
            long after = listed.Length;
            Directory.Delete(folder, true);
            return before == 10 && after == 20 && !Directory.Exists(folder) ? null : $"{before} bytes, then {after}";
        });
        foreach (string folder in args.Length > 0 ? args : new[] { "/Device/Harddisk0/Partition1" })
        {
            Check(folder + ": a listing says what FileInfo does", () =>
            {
                Stopwatch watch = Stopwatch.StartNew();
                FileSystemInfo[] entries = new DirectoryInfo(folder).GetFileSystemInfos();
                long bytes = entries.OfType<FileInfo>().Sum(f => f.Length);
                double listed = watch.Elapsed.TotalMilliseconds;
                foreach (FileSystemInfo entry in entries)
                {
                    FileSystemInfo asked = entry is FileInfo ? new FileInfo(entry.FullName) : new DirectoryInfo(entry.FullName);
                    if (!asked.Exists || asked.Attributes != entry.Attributes || asked.LastWriteTimeUtc != entry.LastWriteTimeUtc ||
                        asked.CreationTimeUtc != entry.CreationTimeUtc || asked.LastAccessTimeUtc != entry.LastAccessTimeUtc ||
                        (entry is FileInfo file && file.Length != ((FileInfo)asked).Length))
                        return $"{entry.Name}: {entry.Attributes}, {entry.LastWriteTimeUtc:o}, against {asked.Attributes}, {asked.LastWriteTimeUtc:o}";
                }
                double checkedMs = watch.Elapsed.TotalMilliseconds - listed;
                // Again, warm: the listing with sizes, then each entry asked for on its own.
                watch.Restart();
                long again = new DirectoryInfo(folder).GetFiles().Sum(f => f.Length);
                double warmListed = watch.Elapsed.TotalMilliseconds;
                watch.Restart();
                long oneByOne = Directory.GetFiles(folder).Sum(f => new FileInfo(f).Length);
                double warmAsked = watch.Elapsed.TotalMilliseconds;
                Console.WriteLine("  {0} entries, {1} bytes in {2:f1} ms, checked one by one in {3:f1} ms; warm: {4:f1} ms, one by one {5:f1} ms",
                    entries.Length, bytes, listed, checkedMs, warmListed, warmAsked);
                if (again != bytes || oneByOne != bytes)
                    return $"{bytes} bytes, then {again} and {oneByOne}";
                // The smallest file there opens and reads to its end.
                FileInfo smallest = entries.OfType<FileInfo>().Where(f => f.Length > 0).OrderBy(f => f.Length).FirstOrDefault();
                if (smallest != null)
                {
                    byte[] read = File.ReadAllBytes(smallest.FullName);
                    Console.WriteLine("  read {0}: {1} bytes", smallest.Name, read.Length);
                    if (read.Length != smallest.Length)
                        return $"{smallest.Name}: {read.Length} bytes read of {smallest.Length}";
                }
                return entries.Length > 0 ? null : "nothing in it";
            });
        }
        Console.WriteLine(failures == 0 ? "Drives: all passed" : "Drives: " + failures + " failed");
        return failures;
    }
}
