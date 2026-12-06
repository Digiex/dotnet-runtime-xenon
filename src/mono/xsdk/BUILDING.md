# Building and running the xsdk port

How the runtime, the native libraries and the test titles under `tests/` are built, staged and run, in Xenia and on a
console. CONSOLE.md has what the console runs found.

## What's needed

- **WSL Ubuntu-24.04** (or Linux), with xsdk checked out and built (`make`) at `~/xsdk` and its GCC at `~/xsdk-gcc`
  (xsdk's `tools/toolchain/build.sh`).
- **Git:** use one git on the checkout, Windows git, with `core.fsmonitor` and `core.untrackedCache` set. It answers
  `git status` in about 0.1 s, against about 33 s for WSL's git over `/mnt/c`. Each git rewrites the index with its
  own view of the files, so after using the other one the next `status` is slow again.
- **The repository's own SDK** (`.dotnet\`, from `build.cmd` or `dotnet.cmd`) on Windows, for the managed side.
- **For Avalonia:** SkiaSharp's native halves (`build_skia.sh`) and vulkan4xenon, built with its `make` at
  `~/build/vulkan4xenon`.
- **For crypto:** OpenSSL (`build_openssl.sh`).

## The native side, in WSL

| Step | Command | Output |
|---|---|---|
| The runtime | `XSDK=~/xsdk bash src/mono/xsdk/build.sh` | `~/build/dotnet-xenon-mono/` (`libmonosgen-2.0.a`, `System.Native`, the crypto shim when OpenSSL is there) |
| The runtime with AOT | `AOT=1 XSDK=~/xsdk bash src/mono/xsdk/build.sh` | `~/build/dotnet-xenon-mono-aot/`: the same, plus Mono's AOT compiler and AOT runtime (CONSOLE.md, "Ahead of time") |
| A title with AOT images | `AOT_ASM='<a.s> <b.s>' OUT=~/build/dotnet-xenon-mono-aot TITLE=host.c XSDK=~/xsdk bash src/mono/xsdk/link_check.sh` | the title, each image assembled and registered |
| Skia and HarfBuzz | `XSDK=~/xsdk bash src/mono/xsdk/build_skia.sh <mono/skia source>` | `~/build/skia-xsdk/` |
| OpenSSL | `bash src/mono/xsdk/build_openssl.sh <openssl source>` | `~/build/openssl-xsdk/` |
| A title | `TITLE=host.c XSDK=~/xsdk bash src/mono/xsdk/link_check.sh` | `~/build/dotnet-xenon-mono/link_check.elf` |
| Its XEX | `python3 ~/xsdk/tools/elf2xex.py link_check.elf <stage>/default.xex` | the XEX |

`build_skia.sh` builds Skia's raster pipeline with its VMX backend:
- **Flags:** Skia is compiled with `-maltivec -fno-tree-vectorize -fno-tree-slp-vectorize`, every file, since GCC
  won't mix `-maltivec` and `-mno-altivec` objects' vector ABIs. `-DSKNX_NO_SIMD` keeps SkVx scalar: as VMX vectors
  it made shapes slower (CONSOLE.md).
- **The scalar pipeline:** `SKIA_SIMD=scalar` builds it instead, with `-mno-altivec`. That's for comparisons. Name
  another out folder as the second argument (`... build_skia.sh <source> ~/build/skia-xsdk-scalar`): the default is
  the VMX build's folder, which it would overwrite.
- **Shadows:** the patch draws a solid shape whose paint has only a blur image filter (Avalonia's box shadows) with a
  mask filter's blur of the same sigma, for speed (CONSOLE.md). `SKIA_SHADOW_MASK_BLUR=0` builds without that.
- **The gate:** after building, the script checks every library for instructions Xenon's VMX128 dropped (`vmule*`,
  `vmulo*`, `vmladduhm`, `vmsum*`, `vmhadd*`, `vsum*`), and fails if it finds one. GCC emits them for any integer
  vector multiply, so code that multiplies integer vectors must do it lane by lane.
- **Threads:** under `__XSDK__`, large blits run in bands on all six hardware threads (`src/core/SkParallelRows.h`,
  the pool at the end of `SkRasterPipelineBlitter.cpp`; CONSOLE.md). `env:XSDK_BAND_CHUNKS=n` in `app.txt` sets the
  chunks per thread (default 2). A pipeline joins in only when
  `SkRasterPipeline::isThreadSafe()` says none of its stages writes its context; a new stage that does must be added
  to its list.
- **Changing the patch:** edit the patched mono/skia tree and regenerate the patch with `git diff`. New files need
  `git add -N` first (`src/core/SkParallelRows.h` is one), or `git diff` leaves them out.
- **The blur's float divide:** `tests/blur_divcheck.c` (any C compiler on the PC) checks the VMX blur loop's float
  divide against Skia's integer one for every window; the loop's window range comes from it.

The landaire/xenon-forge toolchain (LLVM with VMX128 and PPC64 ILP32, built with buck2) is another way to reach Xenon
from C and C++. It's a reference for VMX128's own instructions (`vmulfp128`, 128 registers), which GCC doesn't know.
xsdk stays on GCC.

The scripts' headers describe their options. `link_check.sh` takes these:
- `SKIA=1` links Skia and HarfBuzz (`SKIA_OUT` names another `build_skia.sh` out folder);
- `V4X=1` links vulkan4xenon;
- `CRYPTO=1` links OpenSSL and the crypto shim;
- `EXTRA='a.c b.c'` adds a check's native half from `tests/`.

An Avalonia title is `host.c` with `SKIA=1 V4X=1 EXTRA='xenon_display.c xenon_display_shaders.c'`.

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

AvaloniaXenon, for example:

```powershell
$dlls = Get-ChildItem .\avalonia-pc\bin\Release\net10.0 -Filter *.dll | ? Name -ne 'AvaloniaScene.dll' | % FullName
.\Stage-Managed.ps1 -Source AvaloniaScene.cs,AvaloniaXenon.cs -App AvaloniaXenon -Defines AVALONIA_XENON -Stage $stage `
    -Arguments '/game:/out','15' -Assemblies $dlls -References System.Runtime,System.Console,System.Runtime.InteropServices,`
System.Collections,System.Threading.Thread,System.ObjectModel,System.ComponentModel,System.ComponentModel.Primitives,System.Memory
.\Run-Smoke.ps1 -Title host.c -NoBuild -Skia -V4X -Extra xenon_display.c,xenon_display_shaders.c -Stage $stage -Seconds 560 -IdleSeconds 240 -Gui
```

AvaloniaBench is built the same way, with these changes:
- `-Source AvaloniaScene.cs,AvaloniaBench.cs,XsdkPlatform.cs,GamePad.cs,TileGrid.cs,Hub.cs,Pages.cs -App AvaloniaBench`;
- `System.Linq` and `System.Threading` added to `-References`;
- the arguments are the out folder and the seconds each scene runs.

Drawn on the GPU (CONSOLE.md, "Avalonia on the GPU"), AvaloniaBench is built with these changes too:
- `XsdkGpu.cs` added to `-Source`, and `XSDK_GPU` to `-Defines`;
- `-CompileReferences <copy of Avalonia.Skia.dll>`, made by the workspace's `Publicize-Assembly.ps1`
  (`-Types Avalonia.Skia.ISkiaGpu`): `Stage-Managed.ps1` compiles against it, and stages the real one;
- linked against `SKIA_GPU=vulkan build_skia.sh <source> ~/build/skia-xsdk-vk` (`-SkiaOut ~/build/skia-xsdk-vk`),
  with xsdk's xost fixes in `libxsdk.a` (branch `xost-position-readback`).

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
2. sends every file to `HDD:\XSDK\<remote name>\`;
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
| `AvaloniaXenon.cs` | Avalonia on the screen through vulkan4xenon, read back before presenting, controller input, a live loop | `xenon_display.c` |
| `AvaloniaBench.cs` | animation scenes with an on-screen counter, then a results table, on `XsdkPlatform.cs` | `xenon_display.c` |
| `XsdkPlatform.cs` | an Avalonia platform of xsdk's own (below), used by AvaloniaBench | — |
| `GamePad.cs` | the Xbox Silverlight runtime's gamepad events as Avalonia routed events, from a polled controller | `xenon_display.c` (`xenon_pad_state`) |
| `TileGrid.cs` | Silverdash360's TileGrid ported to Avalonia (SILVERDASH.md), used by AvaloniaBench's `grid` scene | — |
| `Hub.cs` | Silverdash360's hub ported to Avalonia: sections sliding in, wallpapers fading; AvaloniaBench's `hub` scene | — |
| `Pages.cs` | Silverdash360's pages and navigation ported to Avalonia: a frame with a back stack, B, page transitions; AvaloniaBench's `pages` scene | — |

AvaloniaBench runs eleven scenes, each for the given seconds:
1. `static`: AvaloniaScene's controls standing still;
2. `spin`: 8 squares turning;
3. `slide`: 5 cards sliding;
4. `fade`: an 800x440 card fading;
5. `scroll`: a 300-row list scrolling;
6. `full`: the whole window's gradient changing;
7. `dots`: 120 dots circling;
8. `tiles`: Silverdash's shelf of 300 covers stepping a column every 180 ms (CONSOLE.md);
9. `grid`: Silverdash's TileGrid, ported, moved by scripted gamepad events;
10. `hub`: Silverdash's hub, ported: sections sliding in and wallpapers fading, moved by scripted gamepad events;
11. `pages`: Silverdash's pages, ported: the hub, a title's page and settings pages, A opening and B going back.

A third argument names the scenes to run, comma-separated, variants included (`tiles-cached`, `grid-pad`,
`grid-nocache`, `hub-nocache` and the rest; AvaloniaBench.cs lists them). `env:BENCH_HUB_TRACE=1` logs where each change of the hub
script's buttons went: the element that took it and the section shown.

`spin`, `slide` and `fade` move by Avalonia animations, and the other changes are driven from code. The counter in the
top right is drawn by Avalonia in every frame. It shows the frame rate over the last second, the last frame's time and
the means of each part:
- jobs: `Dispatcher.UIThread.RunJobs`, which is layout, animation and input;
- render: one `XsdkPlatform.Render()`, which is Skia drawing what changed into the window's framebuffer;
- copy: the framebuffer's rows into the staging buffer;
- GPU;
- acquire and present.

The log has the same numbers per scene, plus the 95th percentile and the longest frame. Each scene's last frame is
written to `out/<scene>.raw`.

A skips to the next scene and BACK ends the run.

Before the scenes, AvaloniaBench logs its probes, each a frame's building block timed alone:
- copies and fills of a frame;
- a new framebuffer;
- Skia's clear, image draws, a half-transparent rectangle, a gradient, a blurred shadow and a layer at half opacity;
- 120 antialiased circles, as the `dots` scene draws them, alone and each under a clip;
- the counter's text layout.

`BENCH_PC` builds the same code for a PC, with the display calls stubbed, for comparison; a capture there reads the
framebuffer last presented, so the PC run writes `out/<scene>.raw` too. The workspace's
`avalonia-bench-pc\AvaloniaBench.csproj` compiles `AvaloniaScene.cs`, `AvaloniaBench.cs`, `XsdkPlatform.cs`, `GamePad.cs`, `TileGrid.cs`, `Hub.cs` and `Pages.cs` with
`AVALONIA_XENON` and `BENCH_PC`, and `AllowUnsafeBlocks`, against Avalonia's `lib\` assemblies (next section). Run it as
`dotnet AvaloniaBench.dll <out> <seconds>`.

## XsdkPlatform

`XsdkPlatform.cs` is an Avalonia 12.2.1 platform for one full-screen window, in place of Avalonia.Headless. An app
sets it up with `AppBuilder.Configure<App>().UseSkia().UseXsdk(width, height)`; the first window it shows is
`XsdkPlatform.Window`. A frame is three calls on the app's own thread:
1. `Dispatcher.UIThread.RunJobs()`: layout, animations, input;
2. `XsdkPlatform.Render()`: the compositor draws into `Window.Framebuffer`;
3. present `Window.Framebuffer` with `Window.RowBytes` (`xenon_display_present`).

The window keeps one framebuffer for its life: native memory, BGRA premultiplied, rows aligned to 128 bytes. Its
render target says it keeps the last frame (`RetainsFrameContents`, `PreviousFrameIsRetained`), so Avalonia's
compositor draws straight into it, and only where something changed. The headless platform hands each render a new
framebuffer, so the compositor there keeps a layer of its own and blends all of it over the new framebuffer each
frame. The render timer fires only from `Render`; animations take their time from its stopwatch. Controller input goes
in as keys through `Window.KeyPress` and `KeyRelease`. Popups are drawn in the window's overlay layer.

Avalonia's reference assemblies (`ref\` in its NuGet packages) lock `ITopLevelImpl`, `IWindowImpl` and
`IPlatformRenderSurface` against implementations outside Avalonia: each has an internal member no C# can name, and some
of their members are internal there. Its runtime assemblies (`lib\`) have neither, so the platform compiles against
those. `Stage-Managed.ps1` does that already, since it compiles against the DLLs it stages. The PC project swaps
`ref\` for `lib\` in a target of its own (`CompileAgainstAvaloniaLib`). This ties the platform to Avalonia's internals,
so check it on each Avalonia update.
