// The first managed program on the console: tests/host.c runs it from game:\Hello.dll.
using System;
using System.Runtime.InteropServices;

public static class Hello
{
    public static int Main()
    {
        Console.WriteLine("Hello from .NET {0} on {1} ({2})", Environment.Version, RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture);
        Console.WriteLine("BitConverter.IsLittleEndian = {0}, IntPtr.Size = {1}", BitConverter.IsLittleEndian, IntPtr.Size);
        return 42;
    }
}
