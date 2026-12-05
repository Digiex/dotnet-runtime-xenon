// Runs src/mono/mono/mini/generics.cs built with __MOBILE__ (which leaves out the tests needing its IL helper
// assembly, and its Main): Work\mono10\Run-Regressions.ps1 compiles the two together.
public static class GenericsMain
{
    public static int Main(string[] args) => TestDriver.RunTests(typeof(GenericsTests), args);
}
