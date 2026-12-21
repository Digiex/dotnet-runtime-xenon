# Building and running the xsdk port

How the runtime, the native libraries and the test titles under `tests/` are built, staged and run, in Xenia and on a
console. CONSOLE.md has what the console runs found.

## What's needed

- **WSL Ubuntu-24.04** (or Linux), with xsdk checked out and built (`make`) at `~/xsdk` and its GCC at `~/xsdk-gcc`
  (xsdk's `tools/toolchain/build.sh`). Use the `adk` branch of
  [jessenic/xsdk](https://github.com/jessenic/xsdk/tree/adk), xenosworks/xsdk's `main` with its open pull requests
  merged (`git clone -b adk https://github.com/jessenic/xsdk.git ~/xsdk`).
- **Git:** use one git on the checkout, Windows git, with `core.fsmonitor` and `core.untrackedCache` set. It answers
  `git status` in about 0.1 s, against about 33 s for WSL's git over `/mnt/c`. Each git rewrites the index with its
  own view of the files, so after using the other one the next `status` is slow again.
- **The repository's own SDK** (`.dotnet\`, from `build.cmd` or `dotnet.cmd`) on Windows, for the managed side.
- **For Avalonia:** SkiaSharp's native halves (Digiex/skia-xenon's `xsdk/build_skia.sh`, below) and vulkan4xenon,
  built with its `make` at `~/build/vulkan4xenon`. Use the `adk` branch of
  [jessenic/vulkan4xenon](https://github.com/jessenic/vulkan4xenon/tree/adk), xenosworks/vulkan4xenon's `main` with
  its open pull requests merged (`git clone -b adk https://github.com/jessenic/vulkan4xenon.git ~/build/vulkan4xenon`).
- **For crypto:** OpenSSL (`build_openssl.sh`).

## The native side, in WSL

| Step | Command | Output |
|---|---|---|
| The runtime | `XSDK=~/xsdk bash src/mono/xsdk/build.sh` | `~/build/dotnet-xenon-mono/` (`libmonosgen-2.0.a`, `System.Native`, `System.IO.Compression.Native` with zlib-ng and Brotli, the crypto shim when OpenSSL is there) |
| The runtime with AOT | `AOT=1 XSDK=~/xsdk bash src/mono/xsdk/build.sh` | `~/build/dotnet-xenon-mono-aot/`: the same, plus Mono's AOT compiler and AOT runtime (CONSOLE.md, "Ahead of time") |
| A title with AOT images | `AOT_ASM='<a.s> <b.s>' OUT=~/build/dotnet-xenon-mono-aot TITLE=host.c XSDK=~/xsdk bash src/mono/xsdk/link_check.sh` | the title, each image assembled and registered |
| Skia and HarfBuzz | `XSDK=~/xsdk ~/build/skia-xenon/xsdk/build_skia.sh` | `~/build/skia-xsdk/` |
| OpenSSL | `bash src/mono/xsdk/build_openssl.sh <openssl source>` | `~/build/openssl-xsdk/` |
| A title | `TITLE=host.c XSDK=~/xsdk bash src/mono/xsdk/link_check.sh` | `~/build/dotnet-xenon-mono/link_check.elf` |
| Its XEX | `python3 ~/xsdk/tools/elf2xex.py link_check.elf <stage>/default.xex` | the XEX |

**Skia** comes from [Digiex/skia-xenon](https://github.com/Digiex/skia-xenon), branch `xenon`: mono/skia at the
commit SkiaSharp 3.119.4 pins (Skia m119), with the console's changes as commits on it. Its `xsdk/build_skia.sh`
builds it, and its `xsdk/README.md` has the build's notes (the VMX pipeline, the threads, the check for VMX128's
missing instructions) and its checks (the blur's divide, the Ganesh probe). Get it with its externals:

```sh
git clone -b xenon https://github.com/Digiex/skia-xenon.git ~/build/skia-xenon
cd ~/build/skia-xenon && python3 tools/git-sync-deps
```

`skia-xenon.commit` here names the skia-xenon commit this runtime was tested with. `build_skia.sh` writes the commit
it built from into its out folder, and `link_check.sh` says so when the two differ. To change Skia, commit to
skia-xenon's `xenon` branch and push it, then move `skia-xenon.commit` in the runtime commit that needs it. The
changes used to be a patch here, `skia-xsdk.patch`; it has been taken out of this branch's history, and each runtime
commit that changed it names its skia-xenon commit.

The landaire/xenon-forge toolchain (LLVM with VMX128 and PPC64 ILP32, built with buck2) is another way to reach Xenon
from C and C++. It's a reference for VMX128's own instructions (`vmulfp128`, 128 registers), which GCC doesn't know.
xsdk stays on GCC.

The scripts' headers describe their options. `link_check.sh` takes these:
- `SKIA=1` links Skia and HarfBuzz (`SKIA_OUT` names another out folder of skia-xenon's `build_skia.sh`);
- `V4X=1` links vulkan4xenon;
- `CRYPTO=1` links OpenSSL and the crypto shim;
- `EXTRA='a.c b.c'` adds a check's native half from `tests/`;
- `NATIVE='<path>/a.c <path>/b.c'` adds a native library's files from anywhere, and `NATIVE_REGISTER='f'` names the
  functions that register its `__Internal` functions, which `host.c` calls once the runtime has started;
- `NATIVE_LIBS='<name>:<archive>[,<archive>...][:<regex>[:<keep file>]]'` links prebuilt static libraries (space
  separated) whose functions the title's assemblies call as `[DllImport("<name>")]`, as `SKIA=1` links Skia: each gets
  a P/Invoke table of the C functions its archives define (`pinvoke_table.sh`), those whose names match the regex (by
  default every name starting with a letter, so no C++ mangled names), less what the keep file (one name a line)
  leaves out, so the link drops the code nothing calls. `host.c` registers each table under its name. A function left
  out fails with `EntryPointNotFoundException`. Checked on the devkit on 2026-12-09 with a two-function library called
  from C#, and a third function the keep file left out.

An Avalonia title is `host.c` with `SKIA=1 V4X=1` and the Xbox 360 ADK's native platform (its `native/`: the GPU's
device and swapchain over vulkan4xenon, frames drawn on the CPU, the controller), as
`NATIVE='<ADK>/native/xenon_display.c <ADK>/native/xenon_display_shaders.c' NATIVE_REGISTER=adk_native_register`.
The ADK's `tools\New-RuntimeProfile.ps1` links it so. The runtime itself knows nothing of the screen: a title draws
through whichever renderer it links (Skia's Ganesh here, a game framework's own Vulkan code just as well), over the
handles that platform hands out. A title with another renderer leaves `SKIA=1` out and links its renderer's archives
with `NATIVE_LIBS`, or its sources with `NATIVE`.

`host.c` needs an xsdk with `xsdk_on_exit` and `xsdk_log_tail` (its `adk` branch from 2026-12-16). Its parts that touch
no console are in `tests/host_job.h`, checked on the PC:
`cc -std=gnu11 -o /tmp/host_job_check src/mono/xsdk/tests/host_job_check.c && /tmp/host_job_check`.

`host.c` is the one host for managed tests. It starts the runtime over the assemblies beside the XEX, then runs the
app that `app.txt` names: the first line is the app's name, and each later line is one of Main's arguments.

The console's drive (FATX) holds names of up to 42 characters, which `System.Runtime.Serialization.Formatters.dll`
and some app names pass. Such a file goes beside the XEX under a short name, and `names.txt` lists it, a line each as
`<short name> <long name>` (for example `System.Runtime.Serialization.Formatt~1.dll System.Runtime.Serialization.Formatters.dll`).
`host.c` hands the runtime that file as `<path>*<long name>` in its trusted platform assemblies. On xsdk the runtime
reads that as the assembly's file under its long name (`monovm.c`), and the image keeps its assembly name. `app.txt`
names the app by its long name. The Xbox 360 Homebrew App Development Kit's build does the renaming.

Built with `V4X=1`, `host.c` shows the app's splash screen from `splash.raw` beside the XEX, as Silverlight's host
shows an app's `SplashScreenImage`. The file holds the width and height (big-endian 32-bit), then each pixel as
`0x00RRGGBB`, row by row, at most 1280x720. The host opens the GPU and puts the image up before the runtime starts.
It stays up until the app's first frame: vulkan4xenon's `vkCreateDevice` keeps a splash that is already up, and the
first present takes it down. The GPU must be open first: until a title takes the GPU, the console's boot animation
keeps flipping its own frames over anything the title shows. Without `splash.raw`, the app shows vulkan4xenon's logo
once it opens the GPU, as before. The ADK's build writes `splash.raw` from the app's `SplashScreenImage.png`.

## The managed side, on Windows

A test app is compiled from `tests/*.cs` against the repository's reference assemblies. It goes into a stage folder
with `System.Private.CoreLib` and the linux-ppc builds of the libraries it uses; each library is built with the
repository's SDK where it's missing. NuGet packages' DLLs, Avalonia's among them, are copied in as they are, from a
PC build of `tests/AvaloniaScene.cs` (Avalonia 12.2.1, headless, Skia, the Simple theme and Inter).

The workspace's `Stage-Managed.ps1` does this. It takes these parameters:
- `-Source`: the C# files;
- `-App`: the app's name;
- `-Defines`: preprocessor symbols;
- `-Arguments`: written to `app.txt`;
- `-Assemblies`: the NuGet DLLs;
- `-References`: the reference assemblies to compile against;
- `-Stage`: the folder.

`Run-Smoke.ps1` relinks a title through `link_check.sh`, packs it into the stage as `default.xex`, runs it in
headless Xenia, and prints `default.log`. With `-NoBuild` it skips the runtime build and only relinks. With `-Gui`
Xenia shows its window, for runs that test rendering. `-SkiaOut` links another Skia build (`SKIA_OUT`).

AvaloniaXenon, the first Avalonia title here (frames drawn on the CPU and shown through `tests/xenon_display.c`), is
gone; the display code is now the ADK's `native/`. Git history has both.

AvaloniaBench, the Avalonia platform it ran on (`XsdkPlatform.cs`, `XsdkGpu.cs`, `GamePad.cs`) and the Silverdash
controls ported for it (`TileGrid.cs`, `Hub.cs`, `Pages.cs`) moved to the Xbox 360 Homebrew App Development Kit
(`tests\AvaloniaBench`, `library\Adk360.Platform`, `library\Adk360.Controls`; its `docs/bench.md`). There it builds as
an app on the kit's platform. CONSOLE.md keeps the runtime's, Skia's and the GPU's findings from the bench; the
ADK's `docs/console-runs.md` has the Silverdash controls' runs. The earlier runs were built from this folder (git
history has the files).

Xenia runs need `--writable_code_segments=true` for the JIT. Treat Xenia's timings and pixels as Xenia's: it doesn't
check alignment, model GPU time or need a real display (CONSOLE.md).

## On a devkit

The devkit takes XEXes re-packed as devkit ones:

```
xextool -r a -m d -o <devkit stage>\default.xex <stage>\default.xex
```

The workspace's `devkit_stage.py` runs a whole stage over XBDM:

```
python devkit_stage.py <console> <devkit stage> <remote name> <local out folder>
```

It does the following:
1. reboots the console, unless it's at the XDK dashboard already (XBDM's `xbeinfo running` names `xshell.xex`);
2. sends every file to `HDD:\DEVKIT\<remote name>\`, so the title is also in the dashboard's XEX/EXE Only list (`HDD:\Apps` is kept for retail runs);
3. reboots again and starts `default.xex` with `magicboot` at once;
4. waits for `default.log` to show the exit;
5. fetches the log and the `out` folder.

The second reboot matters: a title started about a minute after a reboot left a 1080p TV black (CONSOLE.md).

Some limits and tools:
- **Long file names:** FATX names stop at 42 characters, so longer ones are skipped.
- **Kernel stops:** the devkit kernel stops a title where retail goes on ("Invalid handle specified"). The workspace's
  `rip_go.py` resumes it.
- **Screen captures:** `xbcapture.exe /X:<console> f.bmp` saves the front buffer. Run it with `MSYS_NO_PATHCONV=1`
  from Git Bash.

## The tests

| App | What it does | Native half |
|---|---|---|
| `Hello.cs`, the regression and ABI checks | runtime phases | `link_check.c`, `native_*.c` |
| `SkiaScene.cs` | Skia drawing, frames written to `out` | — |
| `GcPromote.cs` | allocation patterns, each run for a few seconds; with the GC log, what each nursery collection promotes (CONSOLE.md) | — |
| `AvaloniaScene.cs` | Avalonia headless, frames written to `out`; also the PC reference | — |
| `Codegen.cs` | kernels of typical managed code, timed with checksums: the backend's code (CONSOLE.md, "The PowerPC backend's code") | — |
| `DivCheck.cs` | division and remainder by constants (the JIT's multiplications) against division by a value it can't see; devkit only (xenia stops on its long `Main`) | — |
| `NativeCalls.cs` | what the runtime's native calls cost: P/Invoke, clocks, memory, threads, files, sockets (CONSOLE.md, "Native calls") | — |
| `Drives.cs` | `DriveInfo`, drive roots, and listings' sizes and times against `FileInfo`'s (CONSOLE.md, "Drives and listings") | — |
