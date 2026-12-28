# The xsdk port on the console

What runs of this port on real Xbox 360 hardware have shown, as against Xenia. Xenia is not evidence for what the
console does: it doesn't check alignment, doesn't model GPU time and needs no real display, so each finding here comes
from a console run, with its log.

Some files named below have moved since (2026-12-06): `build_skia.sh`, `skia-gpu/` and `tests/blur_divcheck.c` to
Digiex/skia-xenon's `xsdk/` (`skia-gpu/` as `xsdk/gpu-probe/`), and `tests/xenon_display.c` with its shaders to the
Xbox 360 ADK's `native/`. The runs are told with the paths of the time.

## AvaloniaXenon on the devkit (2026-12-05)

The devkit is an RGLoader development kit on kernel 17559, reached through XBDM on port 730. Titles built by xsdk's
`elf2xex` are re-packed as devkit XEXes first (`xextool -r a -m d`). The stage folder (`default.xex`, `app.txt` and the
assemblies) goes to `HDD:\DEVKIT\<name>\` (the dashboard's XEX/EXE Only list; `HDD:\Apps` is for retail runs) through XBDM's `sendfile` and starts with `magicboot`. FATX names stop at 42
characters, so `System.Runtime.Serialization.Formatters.dll` (43) can't be copied; AvaloniaXenon runs without it.

### Unaligned floats stop the title

The first run stopped about 9 s in, before its first frame. The devkit reported exception 0x80000002
(`STATUS_DATATYPE_MISALIGNMENT`) at an `stfs f1,0(r29)` in JIT code, with r29 0x01714ECA. The store came from
Avalonia's composition `BatchStreamWriter.Write<T>`, which writes floats with `Unsafe.WriteUnaligned` at any byte.

The console raises that exception for `lfs`, `lfd`, `stfs` and `stfd` at an address not aligned to the value's size,
and its kernel doesn't fix them up, while unaligned integer loads and stores run (xsdk's docs/HARDWARE.md, "Floats at
any address, milestone 23"). Xenia does the access, so the same title ran there.

The fix (b642a5f0d) is in `mono/mini/memory-access.c`. For xsdk the JIT splits R4 and R8 accesses that the IL marks
unaligned into byte copies: the `unaligned.` prefix, `Unsafe.ReadUnaligned` and `Unsafe.WriteUnaligned`. Unaligned
integer accesses stay single loads and stores. One case is still left: a float at an odd offset in a `Pack=1` struct,
read with `ldfld`, carries no unaligned flag and still goes through the FPU.

### After the fix

Every check passes on the devkit:
- the swapchain image read back before it's presented holds the frame Avalonia drew (0 bytes differ);
- down, down, down and A move the focus to the check box and clear it;
- the title exits with status 0.

Its first frame (`rendered.raw` and `presented.raw`) is byte for byte the one Xenia gives. The last frame differs from
Xenia's in 3216 bytes, because it's a live frame: the progress bar has moved.

The live loop presented 172 frames in 15 s, 11.4 to 11.5 fps. One frame breaks down as follows:

| Stage | Time |
|---|---|
| Avalonia and Skia drawing on the CPU | about 81 ms |
| Copying the rows in | 3.4 ms |
| The GPU's quad | 2 ms |
| Acquire and present | under 0.1 ms |

The first frame came 9.6 s after launch. In all, 5.6 MB of the 16 MB JIT pool was used.

### Output modes

- **720p output:** 1280x720 is shown 1:1, and the UI showed on the TV.
- **1080p output:** the 1280x720 front buffer is scaled to 1920x1080 by xsdk's display code, and the UI showed on the
  TV, as long as the title was launched as described in the next section.

### The black TV at 1080p came from the launch

At 1080p output the TV stayed black from the end of the boot animation on. Not even vulkan4xenon's boot logo showed,
though the title ran and passed every check. xbcapture showed the live UI in the 1920x1080 front buffer. The runner
had rebooted the console, spent about a minute uploading the stage, then started the title.

The same XEX showed the logo and then the UI at 1080p when started:
- within seconds of a reboot, as the single-file runner does;
- from the dashboard straight after another title had exited;
- after a second reboot that followed the upload, which is what the runner does now.

Several other things were checked and aren't the cause:
- **The display controller's registers.** They were dumped (0x6000-0x61FC and 0x6400-0x65FC) after the 120th present
  in a black run and in a run that showed, and the surface, LUT and scaler registers read the same in both:
  - the surface was the front buffer, 1280 pitch by 720 lines;
  - `DC_LUTA_CONTROL` was 0, and the LUT entries read back rose linearly;
  - the scaler was on with the built-in 2-tap filter, at scale 0x00AAAAA0 each way.
- **Opening the display before .NET starts**, so the logo shows within a second of launch, didn't help; neither did
  waiting 3 s after that before starting .NET.
- **Capping every colour channel at 0xEF** didn't help, so a mostly white frame isn't the cause.
- **The image size isn't the cause either.** vulkan4xenon_test padded to a 0x1F90000-byte image, larger than
  AvaloniaXenon's 0x1F60000, showed at 1080p.

Why a title started about a minute after a reboot leaves the 1080p output dark isn't known. The 720p runs started the
same way showed.

### xbcapture

The XDK's `xbcapture.exe /X:<console> file.bmp` saves the front buffer at the output's size. Two things to know:
- From Git Bash, run it with `MSYS_NO_PATHCONV=1`; otherwise `/X:` is rewritten as a path and the capture fails.
- **At 1080p** its images showed the title's frame scaled to 1920x1080, the live UI included, even while the TV was
  black. So a capture shows what the display reads from memory, not what reaches the screen.
- **At 720p** its image came out enlarged and banded, while the frame read back on the console was whole and the TV
  showed it right. So treat its 720p captures as the tool's own artefact.

## AvaloniaBench on the devkit, 1080p output (2026-12-05)

The first run had 8 s per scene and took each frame with `CaptureRenderedFrame`. The 1280x720 frames were scaled to 1920x1080, and the times are the console's. Means
are per frame; render is `CaptureRenderedFrame`, which is Skia drawing plus the frame's copy out; jobs is
`Dispatcher.UIThread.RunJobs`.

| Scene | Frames | fps | Mean ms | 95% ms | Jobs ms | Render ms | Copy in ms | GPU ms |
|---|---|---|---|---|---|---|---|---|
| static | 49 | 5.9 | 170 | 213 | 140 | 19 | 3.4 | 1.8 |
| spin (Avalonia animations) | 3 | 0.3 | 2860 | 2988 | 50 | 2716 | 3.6 | 1.8 |
| slide (Avalonia animations) | 1 | 0.1 | 11862 | — | 81 | 11509 | 3.6 | 1.4 |
| fade (Avalonia animation) | 1 | 0.0 | 23695 | — | 403 | 23028 | 3.6 | 2.1 |
| scroll | 44 | 5.3 | 189 | 184 | 137 | 41 | 3.4 | 1.8 |
| full | 11 | 1.3 | 781 | 1025 | 723 | 29 | 3.4 | 2.1 |
| dots | 48 | 5.8 | 174 | 185 | 130 | 32 | 3.4 | 1.9 |

Every scene drew, and the run ended with exit 0.

- **The scenes that Avalonia's `Animation` drives take seconds a frame, nearly all in render.** The same kinds of
  change set from code are far cheaper. For example, `dots` moves 120 TranslateTransforms from code and renders in
  32 ms. Xenia shows the same pattern (spin 1.6 s of render a frame, full 18 ms), so the cause is in the work done,
  not the console. What that work is isn't known yet.
- **Jobs is the bigger part of every other scene**: 130-140 ms where only the counter's text or a few transforms
  change, and 723 ms in `full`. AvaloniaXenon's live loop did all of a frame in 81 ms. Whether jobs renders a frame
  of its own (the headless render timer firing inside `RunJobs`) as well as `CaptureRenderedFrame` isn't checked.
- **The GPU side stays small**: the copy in is 3.4 ms, the GPU 1.8-2.1 ms, and present a few ms.

### Why the animated scenes were slow: CaptureRenderedFrame renders up to 20 times

Avalonia.Headless 12.2.1's `CaptureRenderedFrame` doesn't take one frame. It runs `RunJobsAndRender` before and again
after taking the frame, and each of those repeats `Dispatcher.UIThread.RunJobs()` and a forced render tick up to 10
times while jobs are left (`HeadlessWindowExtensions.RunJobsOnImpl`, read with ilspycmd). A running Avalonia animation
always leaves jobs, so each frame was up to 20 renders. Each render also locks a new 1280x720 framebuffer
(`HeadlessWindowImpl.Lock`). On top of that, the headless render timer (60 Hz by default) rendered inside
`RunJobs` too.

AvaloniaBench now does one frame as three steps:
1. `Dispatcher.UIThread.RunJobs()` (jobs);
2. `AvaloniaHeadlessPlatform.ForceRenderTimerTick()` (render);
3. `GetLastRenderedFrame()`, which is the frame's copy out (grab).

It also sets the headless platform's `Fps` to 1, so the timer renders at most once a second.

On a PC (the same code with the display stubbed), spin went from 29.6 to 2.1 ms a frame and fade from 107 to 4.9 ms.
The second devkit run, again at 1080p with 8 s per scene, gave these results:

| Scene | Frames | fps | Mean ms | 95% ms | Jobs ms | Render ms | Grab ms | Copy in ms | GPU ms |
|---|---|---|---|---|---|---|---|---|---|
| static | 49 | 5.8 | 171 | 212 | 81 | 59 | 19 | 3.3 | 2.0 |
| spin | 71 | 8.4 | 118 | 174 | 15 | 74 | 20 | 3.3 | 2.1 |
| slide | 20 | 2.3 | 434 | 895 | 98 | 294 | 23 | 3.3 | 1.9 |
| fade | 10 | 1.1 | 930 | 1448 | 294 | 579 | 26 | 3.3 | 1.6 |
| scroll | 48 | 5.7 | 175 | 192 | 40 | 88 | 37 | 3.4 | 1.9 |
| full | 11 | 1.3 | 777 | 988 | 260 | 456 | 32 | 3.4 | 1.8 |
| dots | 48 | 5.8 | 173 | 183 | 32 | 98 | 32 | 3.3 | 1.8 |

The animated scenes improved a lot: spin went from 0.3 to 8.4 fps, slide from 0.1 to 2.3, and fade from 0.0 to 1.1.
The other scenes stay where they were.

What's left is the CPU's own drawing and copying. These aren't analysed yet:
- **Render** is 59-98 ms even where little changes. The scenes with large blended or blurred areas (`fade`, `full`,
  `slide`) take 300-580 ms.
- **Grab** is 19-37 ms. That's the 3.6 MB frame copied into a new bitmap, about 100-190 MB/s.
- **Jobs** is 81 ms in `static`, where only the counter's text changes. The counter's text is laid out and shaped
  again each frame.

AvaloniaXenon's live loop still uses `CaptureRenderedFrame`, so its 11.4 fps doesn't compare with these numbers.

### Where a frame's time goes: probes (2026-12-05)

AvaloniaBench times a frame's building blocks once before its scenes, each as the mean of a few runs after one warm-up.
Every probe works on a full 1280x720 BGRA frame (3.6 MB) unless it says otherwise. The PC column is the same build with
the display stubbed.

| Probe | PC ms | Devkit ms |
|---|---|---|
| `Buffer.MemoryCopy` | 0.12 | 10.5 (3.6 after the fix below) |
| `Span.CopyTo` | 0.13 | 10.2 (3.2 after the fix) |
| `Span.Fill` | 0.14 | 12.1 |
| A new 1280x720 `WriteableBitmap`, each 4 KB page touched | 0.96 | 6.3 |
| `GetLastRenderedFrame` (a copy of the frame) | 1.1 | 19.4 (13.7 after the fix) |
| Skia: clear | 0.04 | 5.1 |
| Skia: draw an image, Src | 0.08 | 3.9 |
| Skia: draw an image, SrcOver | 0.31 | 42 |
| Skia: a half-transparent rectangle | 0.19 | 103-106 |
| Skia: a linear gradient rectangle | 1.8 | 625 |
| Skia: an 800x440 rounded rectangle's blurred shadow | 0.11 | 44 |
| Skia: an 800x440 layer at half opacity | 1.0 | 254 |
| `TextLayout` of the counter's 5 lines | 0.28 | 3.7 |

What the probes show:
- **Managed copies were slow.** Over 2048 bytes `Buffer.Memmove` calls `RuntimeImports.Memmove`, which was
  `mono_gc_memmove_atomic`. With both pointers aligned, that copies 4-byte words through volatile pointers: about
  350 MB/s. On xsdk the icall now calls `memmove` (newlib's), as CoreCLR's does. References don't go this way; they
  move through `BulkMoveWithWriteBarrier`.
- **Skia's blending is the big cost.** `SkRasterPipeline_opts.h` takes its scalar backend because the build is GCC,
  not clang, and has no SSE or NEON; `build_skia.sh` also passes `-mno-altivec`. The scalar backend runs every pixel
  through each stage one at a time in float. It also leaves out the lowp (16-bit) pipeline, which Skia uses for most
  8888 blending when it has SIMD. A plain copy (Src) is near memcpy speed. Anything that blends or shades costs
  40-680 ns a pixel.
- **Text layout isn't the counter's cost.** It takes 3.7 ms.

The headless platform adds two more costs:
- Each render locks a new framebuffer (`HeadlessWindowImpl.Lock`), so nothing is kept between frames. Avalonia's
  compositor then draws its retained layer over the whole new framebuffer, a SrcOver of a full frame (42 ms by the
  probe).
- With `Fps` at 1, the render timer still renders once a second inside `RunJobs`. In the slow scenes that's a
  second render in nearly every frame.

AvaloniaBench now presents straight from the framebuffer the headless window rendered into. That framebuffer is
`HeadlessWindowImpl._lastRenderedFrame`, read once through reflection, so the frame isn't copied out first.

The third devkit run was at 1080p with 8 s per scene, with the memmove change and no copy out:

| Scene | fps (2nd run) | fps (3rd run) | Mean ms | Jobs ms | Render ms | Copy in ms | GPU ms |
|---|---|---|---|---|---|---|---|
| static | 5.8 | 7.9 | 126 | 55 | 61 | 3.4 | 2.1 |
| spin | 8.4 | 10.0 | 100 | 15 | 76 | 3.4 | 2.2 |
| slide | 2.3 | 2.6 | 388 | 74 | 296 | 3.4 | 1.9 |
| fade | 1.1 | 1.1 | 942 | 326 | 582 | 3.5 | 1.8 |
| scroll | 5.7 | 7.0 | 143 | 34 | 99 | 3.5 | 1.8 |
| full | 1.3 | 1.3 | 747 | 251 | 469 | 3.5 | 1.6 |
| dots | 5.8 | 7.1 | 141 | 28 | 103 | 3.5 | 1.8 |

What's left would be cut by these two changes:
1. **An Avalonia platform of xsdk's own**, in place of the headless one. Its framebuffer would be kept from frame to
   frame (no layer drawn over a new one, no new allocation each render, no render timer). It could also be the
   staging buffer the GPU copies from.
2. **A SIMD backend for Skia's raster pipeline.** The Xenon has VMX, and that backend would bring the lowp pipeline
   with it.

### XsdkPlatform: one kept framebuffer (2026-12-05)

AvaloniaBench now runs on `XsdkPlatform.cs` (now the ADK's `library/Adk360.Platform`). That's an Avalonia platform of xsdk's own, whose
window keeps one framebuffer and says so to the compositor. The compositor then draws straight into it, and only
where something changed. There's no layer, no full-frame SrcOver, no new framebuffer each render and no render timer
inside `RunJobs`. The framebuffer goes to `xenon_display_present` as it is.

The fourth devkit run was at 1080p with 8 s per scene, with the same runtime as the third:

| Scene | fps (3rd run) | fps (4th run) | Mean ms | 95% ms | Jobs ms | Render ms | Copy in ms | GPU ms |
|---|---|---|---|---|---|---|---|---|
| static | 7.9 | 36.2 | 28 | 20 | 14 | 7.6 | 3.3 | 1.8 |
| spin | 10.0 | 39.1 | 26 | 28 | 5.6 | 14 | 3.2 | 1.7 |
| slide | 2.6 | 4.0 | 249 | 251 | 6.1 | 230 | 3.0 | 1.8 |
| fade | 1.1 | 1.8 | 543 | 795 | 5.6 | 516 | 3.0 | 1.9 |
| scroll | 7.0 | 18.5 | 54 | 52 | 13 | 35 | 3.0 | 1.8 |
| full | 1.3 | 1.5 | 671 | 906 | 7.0 | 639 | 3.0 | 1.7 |
| dots | 7.1 | 16.2 | 62 | 63 | 14 | 41 | 3.0 | 1.9 |

On the TV the animations were visibly smoother. The frames fetched from the console are right, with no trails left
behind moving parts. Render with nothing changed takes 0.03 ms.

What changed:
- **Small changes became cheap.** In `static` only the counter changes, and render fell from 61 to 7.6 ms. `spin`
  redraws 8 squares in 14 ms (was 76).
- **Jobs fell to 6-14 ms** (was 15-326). The headless render timer had been rendering inside `RunJobs`.
- **Large blended areas are still slow.** `slide`, `fade` and `full` redraw big areas with gradients, shadows or
  opacity, and Skia's scalar raster pipeline takes 230-640 ms for them. `full`'s whole-frame gradient alone is about
  the 623 ms the gradient probe takes.

`static.raw` wasn't written on the console (the other six were). The fifth run (below) wrote all seven.

The next big step is the second change from the list above: **a VMX backend for Skia's raster pipeline**, with lowp.
The copy in (3 ms) could also go, if the framebuffer were the buffer the GPU reads.

### Skia's raster pipeline on VMX (2026-12-05)

skia-xenon now gives `SkRasterPipeline_opts.h` a VMX backend (`JUMPER_IS_VMX`), chosen when GCC builds with
AltiVec on. `build_skia.sh` builds Skia with `-maltivec -fno-tree-vectorize -fno-tree-slp-vectorize` (BUILDING.md).
It's highp only: four float lanes, the eight colour channels in v2-v9. The backend:
- **Types:** GCC's generic vectors, through AltiVec's intrinsics (`vec_madd`, `vec_sel`, `vec_re`, `vec_rsqrte`,
  `vec_floor`, `vec_perm`). Upstream Skia's GCC spellings fill the gaps: splats (`F_`, `I32_`, `U32_`) and
  float-operand overloads.
- **Integer multiplies:** VMX128 has none. The integer multiplies (the gather index, SkSL's `mul_n_ints`, the mirror
  tile's bias) go lane by lane. So does skcms's `clut` index, which also emits dropped instructions under
  `-maltivec`.
- **SkVx stays scalar** (`SKNX_NO_SIMD`). SkVx is Skia's small-vector type, used in geometry, the legacy blitters and
  blurs. As VMX vectors, every value moving between them and scalar code goes through memory, a load-hit-store stall.
  That made antialiased shapes about twice as slow (below). With AltiVec off it was scalar anyway. The raster pipeline
  doesn't use SkVx.
- **Division:** AltiVec has no vector divide, and GCC splits one into four `fdivs` through memory, a load-hit-store
  each way. `div_` is the reciprocal estimate refined twice, then the quotient corrected once. A zero or infinite
  divisor goes the IEEE way.
- **Splats:** by brace list, not `x - F()`. VMX flushes denormals to zero, and SkSL keeps integer uniforms as floats'
  bits, which are denormals for small integers.
- **Unaligned loads and stores:** `lvlx` and `lvrx`, `stvlx` and `stvrx`. The big-endian byte swap of 8888 and 1616
  pixels is one `vperm`.
- **Tail calls:** every stage tail-calls the next through `[[gnu::musttail]]`. Under `-mcall-xsdk`, GCC's heuristic
  never tail-calls by itself: it counts the ABI's 64-byte register parameter area against the call. So every stage
  pushed a frame and called the next. The scalar build gets this too.

`build_skia.sh` fails the build if any library holds an instruction VMX128 dropped.

**Pixels on the devkit:** SkiaScene's 18 scenes with the VMX build against the scalar build (same patch,
`SKIA_SIMD=scalar`). 17 are byte for byte the same. `frame` differs by 1 in one channel of one pixel. Xenia's frames
are the same as the devkit's.

**SkiaScene's 1280x720 frame** takes 270 ms on the devkit, against 999 ms scalar.

AvaloniaBench on the devkit, 1080p, 8 s per scene, the same runtime throughout. Three builds:
- **scalar:** `SKIA_SIMD=scalar`;
- **VMX, SkVx on:** the first VMX build, SkVx as AltiVec vectors;
- **VMX:** as committed, SkVx scalar.

| Scene | fps scalar | fps VMX, SkVx on | fps VMX | Mean ms | Render ms |
|---|---|---|---|---|---|
| static | 35.2 | 35.9 | 38.4 | 26 | 5.1 |
| spin | 40.0 | 41.4 | 44.3 | 23 | 11 |
| slide | 4.2 | 5.4 | 12.1 | 83 | 72 |
| fade | 1.9 | 2.9 | 6.6 | 152 | 136 |
| scroll | 18.4 | 18.1 | 19.6 | 51 | 32 |
| full | 1.6 | 8.2 | 8.3 | 120 | 106 |
| dots | 16.2 | 14.1 | 17.6 | 57 | 36 |

| Probe | scalar ms | VMX, SkVx on, ms | VMX ms |
|---|---|---|---|
| Skia: draw an image, SrcOver | 42 | 42 | 42 |
| Skia: a half-transparent rectangle | 107 | 72 | 42 |
| Skia: a linear gradient rectangle | 575 | 78 | 79 |
| Skia: an 800x440 rounded rectangle's blurred shadow | 43 | 41 | 20 |
| Skia: an 800x440 layer at half opacity | 234 | 45 | 45 |
| Skia: 120 antialiased 20 px circles | 11.9 | 21.3 | 9.2 |
| Skia: the same, each clipped and over a clear | 14.4 | 23.0 | 11.6 |

What the runs show:
- **Shading got much faster.** The gradient is 7.3 times faster, and the layer at half opacity 5.2 times. `full` went
  from 1.6 to 8.3 fps, `slide` from 4.2 to 12.1, `fade` from 1.9 to 6.6.
- **SkVx as VMX vectors made shapes slower.** With it, the circles took 21.3 ms, nearly twice the scalar build's 11.9,
  and `dots` fell to 14.1 fps. Each circle's setup moves small vectors between vector and scalar registers, and each
  move goes through memory.
- **SrcOver of an image didn't move** (42 ms). It takes Skia's legacy `SkBlitRow` path, not the pipeline.

#### Splats from memory

A stage's context values (matrix entries, gradient colours, scales) were splatted the slow way. GCC loads one into a
float register, stores it to the stack and loads it back into a vector register (`lfs`, `stfs`, `lvewx`). That load
is a load-hit-store: on Xenon it waits tens of cycles for the store. `matrix_2x3` had six of these for every 4
pixels.

`F_`, `I32_`, `U32_` and the float-operand overloads now take references. Once inlined, a reference is the context's
own memory, so the value goes straight to a vector register: `lvlx` puts the word at its address in lane 0, and
`vspltw` copies it across. The `vspltw` is inline assembly: GCC turns `vec_splat` into a lane extract and a duplicate,
both through the stack. `matrix_2x3` is now six `lvlx`/`vspltw` pairs and four `vmaddfp`, with no frame. Loads of
vectors from the stack across the pipeline fell from 1436 to 1191; most of the rest are gathers.

The devkit run (bench8), with frames from SkiaScene still matching the scalar build within 1:

| | before | after |
|---|---|---|
| Skia: a linear gradient rectangle | 79 ms | 42 ms |
| Skia: an 800x440 layer at half opacity | 45 ms | 30 ms |
| SkiaScene's 1280x720 frame | 270 ms | 228 ms |
| `full` | 8.3 fps | 13.2 fps |
| `slide` | 12.1 fps | 13.0 fps |
| `fade` | 6.6 fps | 7.6 fps |
| `static`, `spin`, `scroll`, `dots` | 38.4, 44.3, 19.6, 17.6 fps | the same |

`dots` and `scroll` didn't move because most of their render time isn't Skia's pixels. `dots` renders in 36 ms, but
its 120 circles take 11.5 ms in Skia, clips and clears included. The rest is Avalonia's own work, managed code, on
top of 13 ms of jobs.

#### Blits in bands across the hardware threads (2026-12-06)

Skia drew on one of Xenon's six hardware threads. Large blits are now split into bands of rows across all six
(`src/core/SkParallelRows.h` and the pool at the end of `SkRasterPipelineBlitter.cpp`, both in skia-xenon):

- **The pool.** The first large blit starts a worker on each hardware thread but the caller's, each waiting on its own
  semaphore. A band is at least 16384 pixels and 4 rows, so a hand-off (a kernel semaphore each way) is never most
  of its time. The caller first handed each worker one band and waited for every worker. It now hands out chunks
  from a counter and waits only for the chunks (UI under background load, below).
  The pool serves one blit at a time: a blit that finds it busy (another thread's) runs inline.
- **What runs in bands:**
  - the pipeline blitter's rectangles (`blitRect`, its memset fills too) and A8 masks (blurred shapes);
  - the legacy sprite blitters (an image drawn at a whole-pixel offset: SrcOver through `SkBlitRow`, and plain copies);
  - the legacy solid colour blitter's rectangles (`SkARGB32_Blitter::blitRect`, opaque and translucent);
  - the image filter blur's two passes (bands of rows, then of columns).
- **Which pipelines may run in bands.** `SkRasterPipeline::isThreadSafe()` is false when any stage writes its context:
  SkSL's ops, the samplers' scratch (bilinear, bicubic, mipmaps), decal tiles, `store_src`/`store_dst`, callbacks and
  the stack rewind. Those blits, and those with a clip shader, still run on one thread.

The image filter blur (Avalonia draws box shadows with one) also got two changes of its own:

- **A VMX inner loop** for its Gauss pass: a pixel's four channel sums in one VMX register, not four scalars through
  the stack. VMX128 has no integer multiply, so the divide by the window's cube is a float multiply by skvx's own
  2^32-scaled factor. An exhaustive check over every numerator a pass can produce (`tests/blur_divcheck.c`) gives
  ScaledDividerU32's quotients exactly for windows 7 to 19 (sigma up to about 10), so only those take it.
- **Clearing only the padding.** The X pass writes every row it covers; clearing the whole result first was 4 ms of
  a 1128x656 blur.

The devkit runs (bench9 for the first blitters, bench15 for all of it), frames from SkiaScene still matching the
scalar build within 1:

| | one thread (bench8) | bands (bench15) |
|---|---|---|
| Skia: clear a frame | 5.1 ms | 1.5 ms |
| Skia: a frame's image, SrcOver | 42 ms | 12.2 ms |
| Skia: a frame's rectangle, half-transparent colour | 41.6 ms | 11.9 ms |
| Skia: a frame's rectangle, linear gradient | 42 ms | 10.5 ms |
| Skia: an 800x440 rounded rectangle's blurred shadow (mask filter, sigma 6) | 19.6 ms | 11.6 ms |
| Skia: an 800x440 layer at half opacity | 30 ms | 9.2 ms |
| SkiaScene's 1280x720 frame | 228 ms | 85 ms |
| `static`, `spin` | 38.4, 44.2 fps | 39.0, 49.2 fps |
| `slide`, `fade` | 13.0, 7.6 fps | 17.5, 18.1 fps |
| `scroll`, `full`, `dots` | 19.6, 13.2, 17.6 fps | 24.0, 32.3, 19.9 fps |

What the bands don't fix:

- **The image filter blur scales badly.** Its X pass over 1128x656 takes 19.8 ms on one thread and 13.9 ms on six;
  the VMX loop took the card's X pass from 11.5 to 7.7 ms and left the Y pass (a column at a time, a new cache line
  every pixel) at 11.5 ms. Running groups of lines in lockstep (8 rows, or strips of 32 columns) was slower still.
  Each pixel's four-byte store goes through the write-through L1 to the L2 that all six threads share.
- **Avalonia's box shadow is an image filter.** `DrawingContextImpl.DrawRectangle` draws the card's rounded rectangle
  with an `SKImageFilter.CreateBlur` paint under a clip that leaves out the card. Skia then allocates a layer, draws
  the rectangle into it, blurs all of it and draws it back: 30.5 ms for an 800x440 card. The same shadow through a
  mask filter's blur (a small nine-patch, cached, blitted only where the clip allows) takes 4.1 ms.

#### Shadows through a mask filter (2026-12-06)

The patch now draws a solid rectangle, rounded rectangle or oval whose paint has nothing but a plain blur image filter
(no input, no crop, the same sigma both ways, fill, SrcOver, no shader, colour filter, mask filter or path effect,
under a matrix that only scales evenly and translates) with a mask filter's blur of the same sigma instead. That is
every Avalonia box shadow. Both are Gaussians of the shape's coverage coloured by the paint; Skia approximates them
differently, so the pixels move a little. SkiaScene's `blur` scene (sigma 4) moved by at most 2 levels, 48 of 19200
pixels by more than 1, and its 1280x720 `frame` (sigma 8) by at most 1. The scalar build does the same, and the two
still match. `SKIA_SHADOW_MASK_BLUR=0` (build_skia.sh) turns it off.

| | image filter (bench15) | mask filter (bench16) |
|---|---|---|
| Skia: an 800x440 card's shadow, as Avalonia draws it | 30.5 ms | 4.1 ms |
| SkiaScene's 1280x720 frame | 85 ms | 48.5 ms |
| `slide` | 17.5 fps | 27.1 fps |
| `fade` | 18.1 fps | 34.8 fps |

#### A render thread (2026-12-06)

The bench drew each frame on its one thread: the dispatcher's jobs (layout, animations, the commit), then the render,
then the present. Avalonia's desktop platforms render on a thread of their own, and `XsdkPlatform.RenderThread` now
does the same: the bench starts a frame's render and present there and runs the next frame's jobs meanwhile, one frame
in flight. The server compositor renders under its own lock, so a synchronous render on the UI thread (a window shown
or closed) can't overlap one there; the render timer still says it doesn't run in the background, so Avalonia makes
those synchronous renders itself rather than waiting for the render thread.

The devkit run (bench17). The two threads turned out to share one hardware thread (below):

| | one thread (bench16) | render thread (bench17) |
|---|---|---|
| `static`, `spin` | 39.0, 49.3 fps | 37.6, 50.3 fps |
| `slide`, `fade` | 27.1, 34.8 fps | 27.4, 34.8 fps |
| `scroll`, `full` | 24.1, 32.0 fps | 26.5, 32.2 fps |
| `dots` | 20.0 fps | 30.7 fps |

`slide` and `fade` render longer than their jobs take, so they gain nothing. `slide` renders in 24.7 ms, then 3 ms
of copy and 2 ms of GPU. `scroll` renders in 21.4 ms and its jobs take 11.1, yet its frames take 36.5 ms: the two
threads slow each other down.

#### The render thread on a hardware thread of its own (2026-12-06)

The two threads in bench17 didn't overlap at all. The kernel never moves a thread to another hardware thread, and a
new thread starts on its creator's, so the render thread shared hardware thread 0 with the UI thread and the two took
turns: XBDM's `threadinfo` gave both `proc=0`, and slide's frame (35.4 ms) was its jobs plus its render and present
(5.1 + 25.3 + 3.0 + 1.8 ms). `RenderThread` now takes a hardware thread and moves itself there when it starts
(`xenon_thread_move`, xsdk's `xsdk_thread_move`); the bench uses hardware thread 1 (`env:BENCH_RENDER_HW=n` in
`app.txt` picks another, -1 none). Skia's band pool is made by the first thread that blits in bands, the render
thread, and puts its five workers on the other hardware threads: 0 and 2 to 5.

The devkit run (hw1), each scene 30 s:

| | render thread on 0 (bench17) | on 1 (hw1) |
|---|---|---|
| `slide` | 27.4 fps | 31.7 fps; frame mean 31.1 ms |
| `scroll` | 26.5 fps | 28.8 fps; 95% 34.0 ms, one 2.0 s frame at the start |

The jobs take longer, 8.4 rather than 5.1 ms in `slide`: the UI thread now shares its core with the render thread,
and hardware thread 0 with a band worker.

The whole bench on hardware thread 1 (bench19), then with the present below (bench20), each scene 30 s:

| | bench17 | bench19 | bench20 |
|---|---|---|---|
| `static`, `spin` | 37.6, 50.3 | 53.9, 59.1 | 54.0, 59.3 fps |
| `slide`, `fade` | 27.4, 34.8 | 32.0, 36.6 | 32.5, 39.3 fps |
| `scroll`, `full` | 26.5, 32.2 | 30.0, 29.2 | 32.4, 31.9 fps |
| `dots` | 30.7 | 26.1 | 26.2 fps |

`full` and `dots` render longer with the render thread beside the UI thread on core 0 than they did alone on
hardware thread 0. The render thread on hardware thread 2 (beside a band worker) measured the same within a frame.

#### The present: the copy in bands, the GPU not waited for (2026-12-06)

`xenon_display_present` copied the frame into the staging buffer on one thread (3 ms; one thread's memcpy runs at
about 1 GB/s) and then waited for the GPU's upload and draw (1.9 ms). The copy now runs in bands on Skia's band pool
(`SkXsdkParallelRows`, declared weak so titles without Skia copy on one thread): 1.5 ms. And the frame isn't waited
for: the next present waits for it before its copy overwrites the staging buffer (a capture or close waits at once),
so the GPU's work overlaps the next frame's render. xsdk's present queues a frame and shows it once the GPU has
finished it, so the present needs no wait. The GPU column is now the submit and that wait: 0.1 ms. The renders took
3 to 4 ms longer, though, likely the GPU's upload taking memory bandwidth from them.

#### Empty frames, and a render that waits for nothing (2026-12-06)

The HUD's text changed every frame, so the UI thread shaped it and the render thread drew it every frame. Showing it
four times a second, as frame counters do, made every scene look much faster (`slide` 57 fps), which it wasn't: half
the renders drew nothing, as the bench now counts (renders under 2 ms). Avalonia's `MediaContext` commits nothing
while a batch it committed waits for the render thread, and hears the render took it through a job the render posts
to the UI thread. Jobs shorter than the render's start ran before that job came, committed nothing, and the next
render had nothing new to draw; long jobs (the HUD's) had hidden it. `RenderThread.Begin` now returns only once the
render has taken the batch (the compositor's private `_pendingBatch`, its `Processed` task). The numbers above from
runs with short jobs are inflated the same way, the render-on-0 runs too.

With every frame drawn (each scene 15 s, render thread on hardware thread 1):

| | jobs overlap the render | the UI thread waits for each render |
|---|---|---|
| `static`, `spin` | | 49.1, 59.6 fps |
| `slide`, `fade` | 33.5 fps | 35.1, 45.2 fps |
| `scroll`, `full` | 33.7, 33.9 fps | 35.6, 34.0 fps |
| `dots` | 25.8 fps | 24.4 fps |

The renders run 1 to 7 ms longer while the UI thread works beside them, which eats most of what the overlap saves.
`dots` renders in 29 ms: 120 small ellipses, half of it Avalonia's managed composition (matrices, bounds).

#### Structs zeroed inline (2026-12-06)

The render thread's profile in `dots` had 4% in `String.memset`: Mono's JIT zeroes a struct (`initobj`) with inline
stores only up to 8 pointers, 32 bytes on ppc32, and calls the managed memset past that, so every Avalonia `Matrix`
(nine doubles, 72 bytes) went through a call. On PowerPC the limit is now 128 bytes (`mini_emit_initobj` in
method-to-ir.c); the JIT regression tests pass in Xenia. Each scene 15 s:

| | jobs overlap the render | the UI thread waits for each render |
|---|---|---|
| `static`, `spin` | 48.2, 58.5 fps | 49.2, 59.5 fps |
| `slide`, `fade` | 35.4, 45.5 fps | 35.3, 44.9 fps |
| `scroll`, `full` | 37.3, 34.1 fps | 36.5, 34.2 fps |
| `dots` | 26.3 fps | 24.4 fps |

Overlapping is as fast or faster in each scene now, and it's how Avalonia renders, so it is the bench's default again
(`env:BENCH_OVERLAP=0` waits).

#### Struct arguments read in place (2026-12-06)

Half the render thread's time in `dots` is managed composition code: `Matrix`, `LtrbRect` and `MatrixUtils`. The
JIT's code for `Matrix.op_Multiply` (from `XSDK_JIT_DUMP`) copied each 72-byte `Matrix` argument word by word into
its own frame before reading it, though the caller had already made a copy to pass by address. Now (mini-ppc.c,
xsdk only) a managed method keeps the incoming address in a slot of its own (`OP_VTARG_ADDR`, as arm64 does) and
reads the struct there; native-ABI methods keep the old copy. Struct copies between the JIT's own variables, for a
struct without references that is 8-byte aligned (doubles), go through FP registers 8 bytes at a time
(`mini_emit_memcpy_doubles` in memory-access.c), half the loads and stores, each a likely load-hit-store.

Only between the JIT's variables: the first version also copied through pointers, and the devkit stopped with an
alignment exception (0x80000002) on an `lfd` from an odd address, where `lwz` would just have run. Xenia doesn't
raise that, so it passed there. The JIT regression tests pass; on the devkit (bench24), each scene 15 s:

| | bench22 | bench24 |
|---|---|---|
| `static`, `spin` | 48.3, 59.6 fps | 48.3, 58.6 fps |
| `slide`, `fade` | 40.1, 51.5 fps | 40.5, 51.3 fps |
| `scroll`, `full` | 38.5, 33.9 fps | 39.9, 33.7 fps |
| `dots` | 29.3 fps (render 31.4 ms) | 29.8 fps (render 31.0 ms) |

#### A longer inline limit (2026-12-06)

Mono's JIT inlines methods of up to 20 IL bytes. Avalonia's struct math is mostly a little longer (`Matrix`'s
constructor stores nine doubles, about 70 bytes), and on Xenon each call costs a frame, stores that are read back at
once, and struct copies. `env:MONO_INLINELIMIT` changes the limit; on the devkit, `dots` then `slide`, 20 s each:

| limit | `slide` | `dots` |
|---|---|---|
| 20 | 39.8 fps | 29.8 fps (jobs 11.7 ms, render 31.0 ms) |
| 100 | 39.6 fps | 34.5 fps (jobs 16.9 ms, render 26.9 ms) |

100 is now xsdk's default (`INLINE_LENGTH_LIMIT` in method-to-ir.c); `MONO_INLINELIMIT` still overrides it. The
JIT regression tests pass. The UI thread's jobs in `dots` took longer, 16.9 ms against 11.7 as a mean over the
whole 20 s, so not just compiling; not yet explained (a profile of the Main thread at both limits would tell). The
frame is still the render's, but the UI thread's time matters once there's background load. 60 and 200 weren't measured: the devkit dropped off the network first.

#### Mask blits without byte vectors (2026-12-06)

Skia drew 120 antialiased 20 px circles in 9.5 ms. A profile of just that (`env:BENCH_PROBE_CIRCLES=<seconds>` draws
them in a loop for `xbdm_profile.py`) put 24% in `skvx::approx_scale<16>`, called from `blit_mask_d32_a8_opaque`,
which blends a colour through a shape's A8 coverage: about 75 ns a pixel. VMX128 has no integer vector multiply, so
skvx's 16-lane byte multiplies go lane by lane through memory. The patch's `blit_mask_d32_a8_{general,opaque,black}`
for xsdk multiply two channels at once in a 32-bit register instead, with the same results
(`approx_scale(x, y) = x*(y+1) >> 8`, checked over every input, and no scene of the Skia test differs on the
devkit from the scalar build). 120 circles: 5.5 ms; SkiaScene's frame 48.5 to 37.2 ms.

The bench (bench22, each scene 15 s, jobs overlapping the render):

| | before (inline `initobj`) | after |
|---|---|---|
| `static`, `spin` | 48.2, 58.5 fps | 48.3, 59.6 fps |
| `slide`, `fade` | 35.4, 45.5 fps | 40.1, 51.5 fps |
| `scroll`, `full` | 37.3, 34.1 fps | 38.5, 33.9 fps |
| `dots` | 26.3 fps | 29.3 fps |

What's left in a `dots` frame (31 ms of render): sorting each circle's edges (10% of the circles' time), the
supersampled mask (`MaskSuperBlitter`), and Avalonia's managed composition of 120 visuals.

#### Profiling on the devkit (2026-12-06)

`xbdm_profile.py` samples a running title through XBDM: it suspends each thread in turn, reads where it stopped and
resumes it, then names the addresses from the linked ELF and from a map of the JIT's code.

```
python xbdm_profile.py sample 192.168.11.237 samples.json --after 40 --seconds 30
python xbdm_profile.py report samples.json --elf link_check.elf --map out\jit.map
```

- **Where a thread stopped.** XBDM's `getcontext` of a suspended thread gives the kernel's side (every thread reads
  back the dispatcher's wait, Iar 0x8009adbc on 17559). Titles run in supervisor mode on one stack, so the state the
  kernel took the thread from is saved just above r1 as `[.., Lr, Iar, Cr, Msr]`, with an Msr of 0x9030 (plus 0x2000
  with FP, 0x02000000 with VMX). The profiler reads 2 KB from r1 and takes the first such frame whose Iar isn't the
  kernel's; a thread waiting deeper than that shows as `[0x00000000]`. About 15 samples a second for each thread.
- **The JIT's code.** `host.c` writes each method the JIT compiles, and each code buffer it makes, as
  `start size name` lines to the file `env:XSDK_JIT_MAP=<path>` in `app.txt` names; fetch it with the out folder.
- **The JIT's machine code.** With `env:XSDK_JIT_DUMP=<text>|<text>` too, each method whose name contains one of
  the texts is also written to `<map>.code`, a `start name` line followed by its bytes in hex; disassemble them with
  `powerpc-xsdk-elf-objdump -D -b binary -m powerpc -EB --adjust-vma=<start>`.
- **Thread names.** XBDM shows the kernel's thread names; xsdk's threads have none, so the report gives thread ids.
  `threadinfo`'s `proc` is the hardware thread a thread is on.
- **`app.txt`'s third argument** to AvaloniaBench picks the scenes, comma-separated (`slide,scroll`).

The first profile of `slide` (render thread still on 0): the render thread spent its time in Skia's raster stages
(`seed_shader`, `store_8888`, `rect_memset32`, the A8 mask blits) and 10% in the frame's copy (`memcpy`); the UI
thread 14% in managed code and the rest waiting for the render thread, spinning in `Thread.Yield`.

Still to do:
- **`dots` past 30 fps**: 34.5 with the longer inline limit; the full set of scenes with it still to run.
- **A lowp pipeline for VMX.** Its 16-bit multiplies would need an emulation, for example through float.
- **The frame's copy in.**

## Ahead of time (2026-12-06)

Mono's AOT compiler is part of the runtime, so the runtime compiles on its own target, as XboxNGen's zapper does on
the Xbox side: no cross compiler and no offsets tool. With the runtime built `AOT=1`, a first `app.txt` line
`--aot=static,asmonly,outfile=/game:/out/<name>.s` and then the assembly's name go to Mono's driver (`mono_main`,
as `--regression` does); out of it comes PowerPC assembly text. `link_check.sh`'s `AOT_ASM` assembles each file
under `-mcall-xsdk` (the ELF flag ld checks), links it, and writes `aot_modules.c`, the list of the images'
`mono_aot_module_<name>_info` symbols, which `host.c` hands to `mono_aot_register_module` before the runtime starts.
`Run-Smoke.ps1 -Aot` uses the AOT build, and `-AotAsm <files>` links images.

What it took (aot-compiler.c, aot-runtime.c):
- **Byte order.** The compiler wrote its tables' 32- and 16-bit numbers little-endian ("FIXME: Big-endian") and the
  runtime reads them with plain loads; on a big-endian host they're now in its own order. Right for a compiler that
  runs where its code will (this one); a little-endian cross compiler for PowerPC would still be wrong.
- **The method table.** It is a table of `bl <method>`, which the runtime had no decoder for on PowerPC
  (`get_call_table_entry`).

In Xenia: `basic.dll` (Mono's `basic.cs` regression tests) compiles in 4 s, 166 of 166 methods, 294 KB of assembly
text; linked in, its 134 tests pass, and with `MONO_LOG_MASK=aot` 135 of its methods come from the image and none
from the JIT.

### System.Private.CoreLib

`Aot-Compile.ps1 -Stage <stage> -Assemblies System.Private.CoreLib` (workspace script, one xenia run) gives 116 MB of
assembly text: 37187 of CoreLib's 37736 methods compile; the rest (mostly generic code AOT can't share) stay with the
JIT. Linked in with `basic.dll`'s image, the 134 tests pass and the JIT compiles 192 KB of code instead of 320 KB.
What CoreLib needed beyond `basic.dll`:
- **`OP_R4CONST`** in AOT code, a float in the code stream after a branch, as `OP_R8CONST` (the JIT never emits it);
  `mono_patch_info_hash` knows the R4/R8 patches.
- **Large frames.** The struct-by-address prolog store takes offsets beyond 16 bits.
- **Tables in `.rodata`.** In `.text`, xenia's analysis decoded the tables as code and crashed.
- **r12, not r11, as the PLT's and trampolines' scratch.** r11 is `MONO_ARCH_RGCTX_REG` and `MONO_ARCH_IMT_REG`: the
  static rgctx trampoline loaded its target through r11, so the method got its own address as its rgctx
  (`EqualityComparer<T>.CreateComparer` crashed).
- **`RuntimeHelpers.CreateSpan`.** AOT code would point at the field's RVA data, which is little-endian; for elements
  wider than a byte it calls the managed helper, which byte-swaps (`HashHelpers.GetPrime`'s 3 had read as
  `0x03000000` and asked for 800 MB). A faster way would swap the data into the image.
- **`decode_uint_with_len`** reads the byte order `encode_int` writes. The extra-method table's keys had decoded as
  garbage, and a runtime-invoke wrapper lookup returned another method's code: a hang as `AppContext.Setup` was called.

### AvaloniaBench ahead of time

AvaloniaBench, Avalonia.Base, Avalonia.Controls, Avalonia.Skia, SkiaSharp, System.Linq, System.Collections and
CoreLib AOT, linked into the bench title: its 7 scenes pass in Xenia, and the JIT pool falls from 5944 KB (all JIT)
to 2624 KB. Most of what was left (2681 of 2975 methods not in an image) was generic code over value types
(`AvaloniaProperty<double>`, `ArrayPool<char>`), which plain AOT leaves to the JIT.

`--aot=hybrid` compiles those instances. On PowerPC it now does so without gsharedvt and partial sharing, which the
backend can't do (an `OP_LDADDR` assert). As it is, hybrid also adds every method of every generic class it meets,
each image its own copy: 980 MB of assembly text for those seven assemblies. With `MONO_XSDK_AOT_INSTANCES=calls` it
adds only the instances compiled code calls, `MONO_XSDK_AOT_INSTANCE_DEPTH` calls deep (3 used): Avalonia.Base's
image is 72 MB of text instead of 55 MB plain or 372 MB full hybrid. Compile with
`Aot-Compile.ps1 -Options hybrid -Env MONO_XSDK_AOT_INSTANCES=calls,MONO_XSDK_AOT_INSTANCE_DEPTH=3`. CoreLib was compiled
plain for these numbers (its hybrid image came later, "Against Silverlight and XboxNGen").

With those images the JIT pool is 1792 KB and 1453 methods miss the images. The method table had been a column of
`bl <method>`, which reaches 32 MB and no longer did; it is a table of pointers now on xsdk (the title is linked
statically). Xenia's timings of AOT against JIT code mean little (it translates the two differently); the devkit
decides.

The first devkit run after this work (bench25, JIT, 8 s per scene) used the workspace's `avalonia-bench` stage,
whose AvaloniaBench.dll predates the render thread on its own hardware thread. So the UI thread's jobs and the render
ran one after the other: 28.8 / 57.3 / 33.4 / 44.2 / 33.3 / 36.8 / 25.7 fps (`static` to `dots`), with jobs about
5 ms a frame even in `static`. Its render times match bench24's or beat them (`full` 19.6 ms against 27.5, `dots`
22.7 against 31.0). The runs to compare with bench24 use `avalonia-hw2`'s AvaloniaBench.dll, and the AOT image of
AvaloniaBench is compiled from that same DLL (an image only loads for the assembly it was compiled from). After
bench25 the title exited normally (`exit: status 0`). Some time after that, back at the dashboard, the devkit
dropped off the network, as it had earlier in the day.

Then with the newer bench, 15 s per scene, JIT (bench26) against AOT (bench27; the images above, CoreLib hybrid):

| | JIT | AOT |
|---|---|---|
| `static` | 43.2 fps, worst frame 3950 ms | 52.9 fps, worst 1547 ms |
| `spin` | 58.5 fps | 58.6 fps |
| `slide` | 40.9 fps (jobs 2.5, render 22.1 ms) | 39.7 fps (jobs 3.0, render 22.8 ms) |
| `fade` | 51.7 fps | 50.2 fps |
| `scroll` | 42.7 fps, worst 782 ms | 39.7 fps, worst 1122 ms |
| `full` | 34.6 fps | 33.7 fps |
| `dots` | 34.6 fps (jobs 16.9, render 26.9 ms) | 31.0 fps (jobs 21.5, render 29.3 ms) |

Every scene runs at 30 fps or more either way, all 7 pass. Watching it, the only stutters were between scenes. AOT
shortens the start (the `static` scene's first frame) but its steady frames are a little slower than the JIT's; the
causes are in "Against Silverlight and XboxNGen" below (`CreateSpan`, then the code itself: AOT StringBuild
still 403 ms against the JIT's 337). bench27 predates the CreateSpan fix.

bench29 is AOT again with every change below (all 8 images rebuilt, `aot-images-final`), against JIT bench28 of the
same runtime:

| | JIT (bench28) | AOT (bench29) |
|---|---|---|
| `static` | 43.2 fps, worst 3966 ms | 52.9 fps, worst 1538 ms |
| `spin` | 58.4 fps | 58.7 fps |
| `slide` | 41.3 fps (jobs 2.4, render 21.9 ms) | 40.0 fps (jobs 2.8, render 22.7 ms) |
| `fade` | 51.9 fps | 50.0 fps |
| `scroll` | 42.8 fps | 40.8 fps |
| `full` | 34.7 fps | 33.8 fps |
| `dots` | 34.3 fps (jobs 16.7, render 26.7 ms) | 32.0 fps (jobs 20.1, render 28.7 ms) |

AOT gained 1 fps on `scroll` and `dots` over bench27 but is still a little behind the JIT once running: its managed
work ("jobs") takes about 20% longer in `dots`, as NGenTiming's ListIterate does (calls between methods, below).

Debugging a hang like that one: `env:XSDK_STDOUT_UNBUFFERED=1` in `app.txt` (nothing lost in `default.log`), a first
line `--verbose` (each method the JIT compiles), `env:MONO_LASTAOT=<n>` (only the first n AOT methods are used), and
xenia-edge's `--log_level=3 --log_lr_at_instruction=0x<address>,...` (logs lr and r3-r8 each time a guest
instruction runs, also in JIT code; the address needs its `0x`).

### Images in .ni.dll files, and compiled by the title itself (2026-12-09)

A host linked with no images (link_check.sh with `AOT_ASM=''`) loads them from title DLLs beside it, as
Silverlight's runtime had a `.ni.dll` beside each assembly: `game:\ni.txt` lists them, `<file> <base> <end>` a line,
each with its image's info symbol at ordinal 1 (Xbox360ADK's `Adk360.Build nidll` writes them from the compiler's
assembly text, with no assembler or linker). The same host compiles: a `game:\aot\job.txt`, in `app.txt`'s format,
runs in place of the app (the file goes first, so a crash doesn't repeat it; output to `aot\job.log` and
`aot\job.err`), and xsdk's `xsdk_launch_at_exit` starts the title again as the app however the run ends, the
compiler's own `exit(1)` included. Two `"__Internal"` functions serve the app's half (Xbox360ADK's
`Adk360.NativeImages`): `xsdk_host_restart`, and `xsdk_host_ni_load`, which loads and registers one `.ni.dll` while
the runtime runs (`mono_aot_register_module` takes its lock then), before its assembly loads. On a devkit and on a
retail console a plugin compiled this way (24 methods in about 0.12 s) ran from its image (Xbox360ADK docs/aot.md,
"Compiling on the console").

**Several assemblies in one run (2026-12-16; linked, not yet run on a console).** A job whose options name no
`outfile=` compiles each assembly it lists, one after another, to `aot\<name>.s`:

```
--aot=static,asmonly,hybrid
First.Plugin
Second.Plugin
env:MONO_XSDK_AOT_INSTANCES=calls
message:Compiling two plugins
```

Mono's driver runs once in a process, writes everything it's given to one `outfile=`, and stops at the first assembly
it can't open or compile. So `link_check.sh` links `host.c` with `--wrap=mono_aot_assemblies`, and the host's function in
its place calls the compiler once per assembly; the runtime's own code is as it was. One that can't be opened or
compiled is said so in `job.log` and left out. The compiler can also end the title (an assertion, its own `exit(1)`), so
before each assembly `job.txt` is written again with those after it: the next start goes on with them, adding to the same
`job.log`. Each output is written as `aot\job.s` and renamed once it's whole, which is when its last line is `mem_end:`
(the compiler doesn't check its writes, so a full drive cuts it short).

**The screen meanwhile.** `message:` is its text, at most 58 characters of printable ASCII, all the host's font has;
a longer one is cut, and one with other characters is left out for "Compiling, please wait". For any other script the
app draws the picture itself, as `game:\aot\compile.raw` in `splash.raw`'s format: the width and the height, 32 bits
each, big-endian, at most 1280x720, then each pixel as 0x00RRGGBB, big-endian, row by row. It goes where the text would,
on a darkened box 16 pixels wider all round, without the counting dots; one of 1280x720 is the whole screen.

`xsdk_host_ni_missing(buffer, bytes)`, a third `"__Internal"` function, gives the files of `ni.txt` that didn't load at
the start, a line each.

**Loaded on a thread (2026-12-23).** The console checks every page of an image as it loads it: Silverdash's 20
images, 13.4 MB, took 475-485 ms of `main`, after the splash. The host now starts a thread for them before the splash,
on hardware thread 4, and `main` waits for it before it starts .NET. The thread takes 560-575 ms, and `main` gets to
".NET initialized" 620 ms after it began instead of 720; launch to Silverdash's hub drawn went from 5.52 to 5.36 s on
the devkit at 1080p (4 launches each, interleaved, the same DLLs).

The two don't run at full speed side by side: with the images loading, the splash is up 610 ms after `main` instead
of 230. A second version went further and was dropped. It started the thread after the splash, registered CoreLib's
image and started .NET at once, and registered each other image from an assembly preload hook as its assembly came
(waiting for it if need be; `mono_assembly_open`'s own assembly from `main`). .NET then started 350 ms after `main`,
but its own start took 530 ms beside the loading instead of 250, and the first frame came 24 ms sooner (4218 against
4242 ms from `main`, 4 launches each): not worth a hook and 150 lines. Which hardware thread loads matters little: with
that version, 1 and 5 were about 60 ms ahead of 4 to the first frame and 2 was 200 behind (2 launches each).

**Resolved ahead (2026-12-23).** A method of an image reaches classes, vtables, strings and trampolines through its
image's table, and each slot is filled when the method that uses it is first called (`init_method`). On Silverdash's
start that was most of `main`'s time: sampled over XBDM, over half of it was in the runtime's metadata code, not in
managed code. The host now has a thread do it first, on hardware thread 4, while `main` starts the app:
`mono_aot_resolve_ahead` (aot-runtime.c) goes through an image's methods that aren't loaded yet and resolves their
patches, and the method's own load then finds the slots filled. It leaves to the load what must happen at the call:
the class's static constructor, static field addresses (whose resolving runs one), P/Invoke lookups and `ldtoken`s.
`game:\ahead.txt` names the assemblies in order, a line each; without the file nothing is resolved ahead, nor in a
compile run or a job or a host with its images linked in (only where the images' loader thread ran), and
`env:XSDK_AOT_AHEAD=0` in app.txt turns it off. It's for images made from a profile, whose methods are the ones the
app runs: HubApp's whole-assembly images hold 80 000 methods, and resolving them all would load classes the app
never uses. Xbox360ADK's build writes the file for profile builds.

Silverdash on the devkit, `main` to the first frame presented, no debug server, launches in turn (640x480 output):

| | first frame |
|---|---|
| before | 3.49, 3.58, 3.66 s |
| the thread, CoreLib first then ni.txt's order | 3.21, 3.23 s |
| the thread, the app's assembly first and CoreLib last | 3.12, 3.13 s |
| the same with xsdk's locks trying before they wait (xsdk f4c45a7) | 2.98, 2.99, 2.98 s |
| xsdk's locks alone, no thread | 3.38, 3.39 s |

The thread resolves 14 100 methods in 1.2-1.7 s. It and `main` share the runtime's locks and `malloc`'s, so `main`
is slower while it runs (`XboxApp.Run` to the hub made: 1.05 s before, 1.02 s after, with the thread working beside
it and much already resolved) and faster after (the hub made to the first frame: 1.31-1.46 s before, 0.71-0.72 s
after). That
is why the order matters, and why the locks do: a lock that went straight to the kernel's wait cost the thread and
`main` two thread switches each time they met. Two or three threads sharing the images were slower than one (3.31-
3.42 s without the lock change, 2.90-2.99 s with it against 2.93-2.95 s for one).

### How the app ended: last-exit.txt (2026-12-16; linked, not yet run on a console)

When the app ends other than by returning from Main or exiting with 0, `host.c` writes `game:\last-exit.txt` before it
does, for the app's next start to read and delete (Xbox360ADK's `XboxApp` does, and shows it):

```
status=3
reason=the JIT's pool is full: 8190 KB of 8192 KB used, 4096 bytes more wanted
JIT pool: 8190 KB used of 8192 KB
The end of the log:
...
```

The first two lines are the format; the rest is for a person. A file the app wrote itself in that run is left as it is
(`XboxApp` writes one for an unhandled exception, with where it was thrown). The reason is the host's own where it ended the app, else
the last unhandled exception or Mono assertion in the last 4 KB of the log, else the signal or the status. It's written
from xsdk's `xsdk_on_exit`, on whichever thread ends the title, with kernel calls and static buffers alone, as that thread
may hold the runtime's and the C library's locks. Xbox Home's end, a fault that stops the title in the console's own crash
screen, and the power switch leave no record; nor do compile runs. The log of the run that ended so is
`default.log.last` once the title has started again (xsdk).


## Against Silverlight and XboxNGen (2026-12-06)

`tests/NGenTiming.cs` runs XboxNGen's NGenBench timing loops (XboxNGen `test\NGenBench\Timing.cs`, compiled in
unchanged: StringBuilder, Dictionary, List<T>, an object field loop, Mandelbrot, Math calls) with NGenBench's
arguments and checksums, each twice (the first with the JIT's compiling). Stage it with
`Stage-Managed.ps1 -Source NGenTiming.cs,<XboxNGen>\test\NGenBench\Timing.cs -App NGenTiming`.

In Xenia only so far (devkit unreachable), in ms; XboxNGen's numbers are its `Bench-Timing.ps1` "ours"
configuration (its JIT's images of mscorlib, the platform and NGenBench) from 2026-11-04:

| loop | XboxNGen | Mono JIT | Mono AOT, plain CoreLib | Mono AOT, hybrid CoreLib |
|---|---|---|---|---|
| StringBuild | 136 | 6919 | 1080 | 176 |
| DictionaryLookups | 313 | 1721 | 56 | 57 |
| ListIterate | 240 | 387 | 236 | 235 |
| FieldObjects | 231 | 211 | 215 | 204 |
| Mandelbrot | 289 | 128 | 141 | 139 |
| MathCalls | 177 | 8459 | 399 | 408 |

(AOT: CoreLib and NGenTiming images, NGenTiming's `hybrid` with `MONO_XSDK_AOT_INSTANCES=calls`; warm runs.)
Xenia runs code the JIT wrote (the title's writable `.jit` section) far slower than code in the image, so the JIT
column says little about the console; AOT against XboxNGen is code in an image on both sides. `tests/NGenProbe.cs`
times the slow loops' pieces. What's left behind XboxNGen:
- **StringBuild**: `Append(int)` formats through CoreLib's generic number code (`Number.*<char>`), which CoreLib's
  plain image leaves to the JIT; the hybrid image holds it (1080 -> 176 ms). Hybrid CoreLib needed the explicit SIMD
  instances left out (`VectorMath.SinCosSingle<Vector<float>,...>` trips `mini-codegen.c`'s `i == sel`; that code is
  dead here, `Vector.IsHardwareAccelerated` being false): 40005 methods, 132 MB of assembly text.
- **MathCalls**: `Math.Round` isn't an intrinsic on PowerPC without `PPC_ISA_2X` (xsdk sets no hardware caps), and
  `Math.Sin` calls C.

The PowerPC backend emitted `fsqrt.` and `fabs.` for `Math.Sqrt`/`Math.Abs`: `ppc_fsqrtd` is the record form (it
sets CR1), not "sqrt double". Now the plain forms; no difference in Xenia, the console to tell.

### On the devkit (2026-12-06)

NGenTiming on the devkit, warm runs in ms, against XboxNGen's NGenBench on the same devkit (Silverlight with its "ours"
images of mscorlib, the platform and NGenBench: `Run-SilverlightPackage.ps1` in the workspace converts every module
with `xextool -r a -m d`, as Plex360's build does, uploads the package to `HDD:\Apps\<name>` and collects its debug
output; NGenBench's summary line carries the timings). Xenia's XboxNGen numbers above can't stand beside these: Xenia
runs its images far faster than the console does (Fib(24) 1 ms there, 4 ms on the devkit).

| loop | XboxNGen | Mono JIT, first | Mono AOT, first | Mono JIT, now | Mono AOT, now |
|---|---|---|---|---|---|
| StringBuild | 701 | 337 | 798 | 336 | 384 |
| DictionaryLookups | 1587 | 243 | 238 | 244 | 239 |
| ListIterate | 2288 | 484 | 629 | 478 | 565 |
| FieldObjects | 2118 | 894 | 933 | 885 | 938 |
| Mandelbrot | 2743 | 1061 | 1147 | 1060 | 1146 |
| MathCalls | 993 | 2011 | 2019 | 976 | 978 |

("First" is the runtime as committed above; "now" has the changes below, the AOT column with CoreLib and NGenTiming
images compiled by that runtime, `aot-images-final` in the workspace.) Mono is ahead of Silverlight on XboxNGen's
images in all six loops, JIT and AOT: five 2 to 7 times, MathCalls just (976 and 978 against 993 ms). Direct Math
icalls took AOT MathCalls 1759 -> 1188 ms, branch-free `sin` (below; xsdk PR xenosworks/xsdk#7) 1188 -> 978 and
JIT 1210 -> 976.

The RGH console with the retail kernel (2.0.17559.0) runs the same titles unchanged, JIT included (no `xextool`
conversion; uploaded over Silverdash360's FTP and started with its debug server's `app.launch`), and times them as
the devkit does: JIT 333, 242, 477, 887, 1058 and 976 ms, AOT 383, 238, 579, 931, 1141 and 975.

`app.txt` lines `<loop> <seconds>` after `NGenTiming` repeat one loop for that long, for `xbdm_profile.py`
(`Profile-DevkitStage.ps1` in the workspace runs a stage and samples it once it has started). What the profiles
showed:
- **AOT StringBuild** spent half its time in `RuntimeHelpers.CreateSpan`'s runtime call: AOT code had called
  `mono_get_span_data_from_field` on every use of a constant table wider than a byte (number formatting's, on each
  `int` it formats), for the byte swap. Now the RVA patch carries the element size in its token's top nibble
  (`MONO_RVA_TOKEN_SWIZZLE_SHIFT`, mini.h) and resolves once, to `mono_field_get_rva`'s swapped copy, the pointer the
  JIT embeds. 798 -> 403 ms.
- **MathCalls** spent 69% in newlib's `fabs`, called from `sin`'s argument reduction (`__ieee754_rem_pio2`): newlib
  moves a double's bits through the stack, a floating-point store an integer load reads straight back, a
  load-hit-store across the units that stalls Xenon for hundreds of cycles. xsdk's `src/math.c` now has `fabs`,
  `fabsf`, `floor`, `ceil` and `trunc` that stay in floating-point registers (libxsdk.a comes before `-lm`, so libm's
  own calls get them too). Less than hoped (2011 -> 1857 ms): the rest of `sin` moves bits the same way.
- **Mandelbrot** (14.5 million iterations, about 230 cycles each): the JIT keeps every double local on the stack.
  Each iteration stores `zr` and `zi` and loads them back a few instructions later (load-hit-store again), and
  converts `int` to `double` through memory. Mono's global register allocator only takes integer variables
  (`mono_arch_get_global_int_regs`); no backend allocates FP ones but LLVM.
- **Each AOT method's prolog** found its GOT with `bl $+4; mflr r30`, and each AOT floating-point constant likewise:
  a `bl` pushes a return address on the branch unit's stack that no `blr` pops, so returns after it mispredict.
  `bcl 20,31,$+4` (`ppc_get_pc_into_lr`) is the form processors don't push for: AOT ListIterate 626 -> 565 ms,
  StringBuild 403 -> 384, the rest the same.
- **AOT against JIT** is still behind in ListIterate (565 against 478 ms) and StringBuild (384 against 337), with
  the same machine code for ListIterate itself (`XSDK_JIT_DUMP` against the image's bytes): the difference is in
  what it calls. Both test the same register for null twice in a row before most field loads (explicit null checks
  from inlined `List<T>` members).
- **Math icalls** went through a wrapper that builds a full LMF (on PowerPC all 18 callee-saved GPRs and all 18
  callee-saved FPRs stored) and finds the thread's LMF through TLS (`pthread_getspecific`, `KeTlsGetValue`): a
  `Math.Floor` cost 250 ns. On xsdk, icalls flagged `MONO_ICALL_FLAGS_NO_EXCEPTION` (Math's and MathF's, nothing
  else) are called directly now (`direct_icalls_enabled`, method-to-ir.c), the wrapper's native call inlined:
  `Math.Floor` 105 ns. They are leaves that don't throw or call back into the runtime.
- **sin and cos** of xsdk's `src/math.c` replace newlib's: fdlibm's kernels, the reduction by pi/2 in floating point
  alone (the quadrant by rounding through 1.5 * 2^52, Cody-Waite steps), within 1 ulp of glibc's over 21 million
  arguments. With the direct icalls, `Math.Sin` 440 -> 245 ns and MathCalls 1857 -> 1210 ms. Computing both
  kernels and picking branch-free was slower (1828 against 1742 ms before the direct icalls): on Xenon it's the
  dependent floating-point chain that costs, not the branches. Then a profile of AOT MathCalls put 82% in `sin`
  itself, its samples on the branches after each `fcmpu`: on Xenon a branch on a floating-point compare waits for
  the chain before it. xsdk's `tests/probe_sin.c` times variants on the console over MathCalls' arguments: `sin`
  now takes one compare for the range (folded by `fsel`), all three Cody-Waite steps (the second's rounding error
  carried), both kernels, and picks the quadrant's by `fsel`: 204 -> 150 ns a call (an empty call 26, `fsqrt` 57),
  still within 1 ulp of glibc. Picking by `fsel` is what the earlier branch-free try (by exact products) lacked.
- **The first probe** a title times right after boot runs slow (`NGenProbe`'s first, whichever it is, about 10x):
  the console is still busy after the reboot the runner does before each launch.

`NGenProbe` on the devkit (JIT, 200k iterations each): a loop of `s += Math.Sqrt(d)` 13 ms, of `s += d * d` 9 ms,
`Math.Sin` 88 ms, `Math.Round` 96 ms, `int.ToString` 189 ms, `StringBuilder.Append(int)` 176 ms.

## UI under background load (2026-12-06)

A dashboard draws while other work runs (Silverdash's network, its catalogue, image decoding). `env:BENCH_LOAD` in
AvaloniaBench's `app.txt` starts a thread doing such work while the scenes run, and `env:BENCH_LOAD_HW` picks its
hardware thread (default 2; the UI thread is on 0, the render thread on 1):
- `alloc` builds a 500-title catalogue each round (strings, a dictionary, a sort, lookups, a join): garbage, as a
  dashboard's model makes.
- `cpu` computes Mandelbrot rows in doubles, which Mono's JIT keeps on the stack.
- `int` mixes an integer in registers.

Each scene's summary then carries the load's rounds a second, and every run counts the frames over 33.3 and 50 ms.
All of it is on the RGH console (retail kernel 2.0.17559.0), JIT, 15 s a scene, fps:

| scene | no load | alloc, hw 2 | cpu, hw 2 | cpu, hw 4 | int, hw 4 |
|---|---|---|---|---|---|
| slide | 41.3 | 31.9 | 34.8 | 34.0 | 34.4 |
| full | 34.7 | 25.3 | 26.3 | 25.3 | 25.2 |
| dots | 34.4 | 27.9 | 30.0 | 30.2 | 29.6 |

**Why any load cost the same.** The integer load in registers took as much as the allocating one (full 34.7 ->
25 fps, render 26.6 -> 35.8 ms), on hardware thread 2 or 4 alike, so it wasn't the GC, memory or the L2. It was
Skia's band pool (above): it has a worker on every hardware thread but the caller's, a large blit gave each worker
one band and waited for all of them, and the kernel gives two threads of one priority on a hardware thread turns of
up to 20 ms (xsdk's GUIDE.md). Whichever worker shared the load's hardware thread held up every large blit.

**What didn't work: raising the workers.** At +2 they would preempt the load at once, but the bench's full-window
gradient took 63.5 ms to render even with no load at all (14.6 fps), dots 34.6 and slide 28.1 ms. Probably a raised
worker spinning on a lock (Skia has spinlocks) beside the thread holding it on its own hardware thread; not looked
into further.

**The pool now** (skia-xenon, `SkXsdkParallelRows`):
- A blit is cut into chunks, two per thread taking part (`env:XSDK_BAND_CHUNKS=n` sets the number, for trying).
  Each thread runs its own chunks.
- The caller then waits for the rest, but only as long as its own chunks took (at least 0.25 ms). After that it
  takes any chunks still unclaimed itself.
- It waits for the chunks, not the workers. A worker the kernel hasn't run yet finds nothing left when it does run.
- The chunk count and the claimed chunks share one 32-bit word. A worker waking after its job can't then claim a
  chunk of the next job before that job is written. A worker that finds no job at all (count 0) returns: one that
  didn't divided by the zero count (PowerPC doesn't trap), claimed a chunk of no job and ran the finished blit's
  callback with its dead context. It crashed the RGH console under load; the devkit's XBDM gave the address
  (`run_chunks`, `state` read back as 0x100).
- A worker is posted only when it has no wake-up pending, so its semaphore can't pile up posts.

Stealing right away, the first version (9b3d4152d), cost the bench about 3 fps with no load (dots 34.5 -> 31.6,
copy 1.5 -> 2.7 ms), even at one chunk per thread. It took chunks from workers that were only waking up. With
stealing off, or delayed as now, the no-load numbers match the old pool's (old pool rebuilt and rerun the same day:
slide 41.5, full 34.8, dots 34.5 fps; this pool: slide 40.1, full 34.3, dots 34.4, copy about 1.5 ms).

Under the register-only load on hardware thread 4, fps (stealing at once on the RGH console; delayed on the devkit):

| scene | old pool | stealing at once | delayed stealing |
|---|---|---|---|
| slide | 34.4 | 37.4 | 36.7 |
| full | 25.2 | 30.5 | 28.1 |
| dots | 29.6 | 31.0 | 31.5 |

**Under the allocating load** (stealing at once, hardware thread 2): slide 31.9 -> 34.0, full 25.3 -> 29.6, dots
27.9 -> 28.4 fps. In full most of the remaining loss is CPU share, as with the register-only load. Slide and dots
lose more to the GC.

SkiaScene's 18 frames with this pool are byte for byte the same as before it (devkit, 37.1 ms a frame).

#### The GC under the allocating load (2026-12-06)

`env:MONO_LOG_LEVEL=debug` and `env:MONO_LOG_MASK=gc` in `app.txt` log every collection with its pause. On the
devkit, slide with the allocating load on hardware thread 2:
- **The majors are already concurrent** (marksweep-conc is the default). Each stops the world for 5 to 9 ms.
- **The nursery collections are the cost.** There are about 37 a scene (4 MB nursery), each stopping the world for
  about 20 ms. With no load there are 0 to 8 a scene, 5 ms each, promoting 60 KB.
- **Each promotes about 1.65 MB, 40% of the nursery.** A load round allocates about 110 KB and keeps none of it, so
  about 15 rounds' worth is reachable when the collection runs. That isn't explained yet. The pause is mostly that
  copy, about 10 ms a MB on Xenon.

`MONO_GC_PARAMS` tried, slide (and dots), fps, then frames over 50 ms:

| setting | collections | pause each | promoted each | slide | dots |
|---|---|---|---|---|---|
| default (4 MB nursery) | 37 | 20 ms | 1.65 MB | 33.9, 17 | 29.2, 19 |
| `nursery-size=16m` | 9 | 71 ms | 6.75 MB | 33.8, 12 | 29.7, 13 |
| `nursery-size=1m` | 137 | 6 ms | 0.4 MB | 33.1, 5 | 27.7, 11 |
| `minor=split` | 55 | 13 ms | 18 KB | 32.6, 21 | |
| `major=marksweep` | 31 | 20 ms | 1.67 MB | 33.8, 10 | |

Promotion grows with the nursery: about 4 MB/s survives at every size, so a different size only trades how often the
pauses come against how long they last. `minor=split` (objects age in the nursery before promotion) promotes almost
nothing, so the survivors die within a second collection, but copying them inside the nursery costs about as much.
No setting is a clear win; the defaults stay.

**What survives: young strings held by dead large arrays.** `tests/GcPromote.cs` runs allocation patterns that keep
nothing between rounds, each for a few seconds with the GC log on (devkit, means per nursery collection):

| pattern | pause | promoted | a round allocates |
|---|---|---|---|
| small objects, short strings, a list of 1000 strings | 0.4 to 0.9 ms | 0 to 50 KB | 23 to 46 KB |
| the bench's catalogue round | 16.2 ms | 1686 KB | 118 KB |
| a new `Dictionary<int, string>` of 500 young strings | 17.3 ms | 1113 KB | 55 KB |
| the same in two dictionaries of 300 | 1.1 ms | 47 KB | 61 KB |
| one dictionary of 500, kept and cleared each round | 0.6 ms | 6 KB | 23 KB |
| an array of 500 structs holding young strings | 0.9 ms | 15 KB | 27 KB |

A 500-entry dictionary's entries array (673 entries of 16 bytes, 10.7 KB) is over SGen's 8000-byte limit for small
objects, so it's allocated in the large object space, the old generation. Each young string stored in it marks a
card. When the round drops the dictionary, the array is dead, but only a major collection can tell. Until then
every nursery collection scans its marked cards and keeps its strings, so they are promoted. That's every round's
strings since the last major collection, about 15 rounds' worth each time. It's how SGen works everywhere, not
something of this port; Xenon just copies slowly (about 10 ms a MB).

So background work that builds big collections should build them once and clear them, or keep each one's array
under 8000 bytes. A `List<T>` of references stays under up to 1024 items; it doubles to 2048 (8 KB) after that. A
`Dictionary` of two references stays under up to 331 entries; it grows to 673 (10.7 KB) after that.

`env:BENCH_LOAD=alloc-reuse` is the catalogue round with one dictionary and one list kept and cleared (devkit,
hardware thread 2, fps, then frames over 50 ms):

| scene | `alloc` | `alloc-reuse` |
|---|---|---|
| slide | 33.5, 11 | 35.6, 3 |
| full | 28.0, 28 | 29.0, 12 |
| dots | 29.0, 26 | 30.4, 4 |

The load also did 10% more rounds (96 against 86 a second in slide), with 26 nursery collections and 1 major
against 36 and 5.

## Silverdash's shelf: the `tiles` scene (2026-12-06)

The `tiles` scene, Silverdash's cover shelf built as its TileGrid builds it, and its variants (tiles kept as
bitmaps, scrolled at whole pixels) are in the Xbox 360 ADK's `docs/console-runs.md`, with AvaloniaBench. On the
CPU it ran at 9.8 fps as Silverdash draws it and 24.2 fps with each tile a `BitmapCache` and whole-pixel scrolling.

## The GPU (2026-12-06)

The GPU only puts the finished frame on the screen: one textured quad, about 1.2 ms. Two ways for it to do more:

1. **Composite cached layers on the GPU,** as Silverlight did on the console: a `BitmapCache` layer becomes a texture
   when it changes, and moving, fading or scaling it is a quad. It removes the blit and clear above (a ceiling of about
   23 to 28 ms a frame for `cached-whole`), but nothing drawn fresh: gradients, image filtering and text stay on the CPU.
2. **Skia's own GPU backend (Ganesh) on Vulkan,** through vulkan4xenon (which the display already uses): everything
   Avalonia draws would be drawn by Xenos. vulkan4xenon is a Vulkan 1.0 subset whose shaders go through xost's
   compiler (SPIR-V to Xenos microcode, on the console at the first use): no bitwise operations, no `switch`, no helper
   functions with control flow in them, loops of at most 255 passes, no compute; only 8-bit RGBA and BGRA are colour
   attachments (so no R8 atlases rendered to).

### Skia's GPU shaders under xost

`skia-gpu/` holds a probe. `build_skia_host.sh` builds the same Skia tree for the PC (gcc, Ganesh on Vulkan) and
`run_probe.sh` builds `probe.cpp` against it and runs it on Mesa's lavapipe at Vulkan 1.0 with no device features or
extensions. It draws what the bench's scenes draw (rectangles, rounded rectangles, circles, linear and radial
gradients, images bilinear, nearest, faded and mipmapped, text small and large, an opacity layer, a blurred shadow, a
rounded clip, a path, strokes) and writes every SPIR-V module Skia makes, through a `vkCreateShaderModule` handed to
Skia's `fGetProc`. `xost_check.py` then compiles each with xost's PC build, as vulkan4xenon would.

Of the 50 modules, 17 compiled at first: every vertex shader was refused. SkSL appends
`sk_Position = float4(sk_Position.xy * sk_RTAdjust.xz + sk_Position.ww * sk_RTAdjust.yw, 0, sk_Position.w)` to each
vertex shader's main, which reads `gl_Position` back after storing it, and xost kept only the last store. xsdk's
branch `xost-position-readback` has a load read the store before it in the same block (its test runs Skia's shader on
xost's simulator and checks the exported position); with it 38 of 50 compiled. The rest, and how each went:
- the text vertex shaders (2): their glyph coordinates are `ushort2` converted to float (`OpConvertUToF`). The
  patch (`SK_VK_XENOS_CAPS`, which `__XSDK__` implies) has `GrVkCaps` say integers aren't supported, so Skia declares
  them `float2`, and has `GrVkPipeline` fetch such an attribute as `R16G16_USCALED`, which vulkan4xenon reads.
- the path (2): Ganesh's tessellating path renderer. `GrContextOptions::fDisableTessellationPathRenderer` turns it
  off (the console's context must set it too); paths are then triangulated or drawn as CPU masks.
- the Gaussian blur (Avalonia's box shadows; 4): a loop to a constant `kMaxLoopLimit`, which xost lowers only to a
  uniform bound, and `float2 clampedCoord; clampedCoord.x = ...;`, a local stored in parts before any whole value.
  The patch writes the blur kernel's taps out (`BlurUtils.cpp`, the loop's count is known when the SkSL is made), and
  xsdk's xost now starts such a local vector as zeros (`xsc_unroll.c`, `zero_vector`).
- the rounded-rectangle blur (1): `sk_FragCoord` is built as `float4(x, flipped y, gl_FragCoord.zw)`, and xost has
  no depth for `zw`. The patch builds it from four scalars with z 0 and w 1 (`SkSLSPIRVCodeGenerator.cpp`); Ganesh
  reads only xy, but for the coverage of quads drawn in perspective, which then takes w as 1.

Skia's questions about the device are now answered by vulkan4xenon's own code built for the PC (`build_v4x_host.sh`,
its properties, limits, features, formats and image formats, `v4x_shims.c`), and the probe logs every create call
vulkan4xenon would refuse (vertex formats, render pass attachments, image formats and sizes, descriptor types, push
constants over 128 bytes, buffer views, compare and anisotropic samplers). What it refused: every render target asks
for input-attachment usage, and Skia makes a descriptor set layout of input attachments; vulkan4xenon has none. The
patch leaves both out (`GrVkGpu.cpp`, `GrVkImage.cpp`, `GrVkCaps.cpp`, `GrVkResourceProvider.cpp`), and Skia then
reads a destination it blends with by copying it (an overlay blend made one `vkCmdCopyImage`).

With all of it, **all 46 modules compile and nothing is refused** (skia-xenon, xsdk's `xost-position-readback`
branch). The probe also dumps the SkSL of each pipeline (`sksl_NNN.txt`, through Skia's persistent cache) to see
what a refused module was. `build_skia.sh` builds Ganesh on Vulkan for the console with `SKIA_GPU=vulkan`.

The probe also checks what vulkan4xenon checks when commands are recorded (its SUPPORT.md): a render area smaller than
the framebuffer (one 8-bit RGBA or BGRA attachment at one sample), blits (on the GPU between 8888 images, else whole
levels on the CPU), copies of part of a level, resolves; and counts each step's passes, draws, pipeline binds and
uploads. Nothing was refused, no image was multisampled, and of the 136 functions Skia asks for, vulkan4xenon has all
but `vkEnumerateInstanceVersion` (Vulkan 1.1; Skia takes 1.0 without it). Each step is drawn on a raster surface too
and the pixels compared: the GPU's match but at the edges of large glyphs and of circles, a quarter of a pixel apart
(analytic coverage against the CPU's masks). A frame like the tiles scene's (14 tiles, each a cover, a gradient and
two lines of text in an opacity layer) took 15 render passes (a layer each, then the frame, which Skia orders after
them), 56 draws, 56 pipeline binds and one 78 KB glyph upload, and matched the CPU's to within 11 of 255.

### Ganesh on the console

`skia-gpu/build_probe_xsdk.sh` builds the same probe for the console, against Skia built with `SKIA_GPU=vulkan` (which
needs SkiaSharp's C API kept off the GL backend it doesn't have: skia-xenon's `SK_ONLY_GL`) and vulkan4xenon, with
xsdk's `xost-position-readback` branch, into a stage folder (default.xex, fonts\DejaVuSans.ttf, out\). On the
devkit it draws each step on vulkan4xenon and on Skia's raster backend and compares them, then times the tiles-like
frame (`dk-gpuprobe4`, 2026-12-06):

- Everything drew and nothing was refused. The first run drew no circle and no rounded rectangle, and radial
  gradients at their end colour: xost took a vec2's `length` (and `distance`, `normalize`) with a dp4 of the whole
  register, so Skia's `length(circleEdge.xy)` added the radius in z. xsdk's `xsc_lower.c` now takes a vec2's with
  dp2add adding zero, as `dot` does (`test_length_vec2.py`, Skia's circle shader on the simulator). With it every
  step matches the CPU's pixels, but at the edges of large glyphs and circles, as on the PC.
- A probe's own bitmap written as `SkColor` integers came out with its bytes reversed, on the GPU and in the CPU's
  mipmaps alike: skia-xenon keeps BGRA's bytes B, G, R, A in memory, and an integer `0xAARRGGBB` stores A, R, G, B on
  the console. Pixels have to be written as bytes (codecs do), or with Skia's own packing.
- Making the 54 shader modules took 2.1 s, nearly all of it xost compiling the two unrolled 1D blurs (0.9 s each);
  the others took 0.2 to 5 ms, and the overlay blend's 70 ms. Pipelines took under a millisecond. A title wants them
  made before they're needed, or kept (vulkan4xenon has a shader cache).
- **The tiles frame: 4.5 ms of the CPU** (2.3 ms recording, 2.1 ms flushing), and 6.1 ms a frame waiting for the GPU
  each time; without its 14 opacity layers 2.6 and 4.1 ms. Drawn by Skia's raster backend on one hardware thread, the
  same frame took 86 ms (69 without the layers). That is well inside the 23 to 28 ms the GPU had to beat to be
  worth it (BitmapCache layers composited on the GPU, the other way, could only remove the blit and the clear).

- **On the display** (`dk-gpuprobe6`): Skia draws on the device that presents (made with `VK_KHR_display` and
  `VK_KHR_swapchain`, as `xenon_display.c` makes it), wrapping each swapchain image with
  `SkSurfaces::WrapBackendRenderTarget`. Skia refuses an image without the transfer usage bits (`check_image_info`),
  which vulkan4xenon's swapchain images don't have; they are only drawn into, so the probe claims them in the
  `GrVkImageInfo`. Frames as Avalonia's compositor makes them (the scrolling shelf redrawn into a kept layer, inside
  its dirty rectangle, no clear, then the layer drawn into the acquired image, flushed for present, presented, FIFO):
  **60 fps, held**, with 2.4 ms recording, 2.2 ms flushing, under 0.1 ms composing and presenting, and 12 ms a frame
  waiting in `vkAcquireNextImageKHR` for the display. Whole frames are the same. The layer read back afterwards is
  right.

So Ganesh on vulkan4xenon is the way to draw on the GPU.

### Avalonia on the GPU

AvaloniaBench built with `XSDK_GPU` (BUILDING.md) draws through Ganesh on the console. Its parts:

- **SkiaSharp.** `build_skia.sh` with `SKIA_GPU=vulkan` builds SkiaSharp's and HarfBuzzSharp's native halves with
  Ganesh on Vulkan (`~/build/skia-xsdk-vk`). `GRContext.CreateVulkan` works as it is, with two changes in skia-xenon:
  - With VMA off, Skia makes no memory allocator, and SkiaSharp hands it none: `GrVkGpu::Make` falls back to one of
    skia-xenon's (`XenosMemoryAllocator`, a `VkDeviceMemory` for each image and buffer).
  - SkiaSharp's options can't turn off the tessellation path renderer, whose shaders xost can't take: the console's
    Vulkan contexts are made without it (`gr_context.cpp`).
- **The device.** `tests/xenon_display.c`'s `xenon_gpu_open` makes the instance, device and swapchain as
  `xenon_display_open` does, without the quad, and hands Skia the handles and vulkan4xenon's functions
  (`xenon_gpu_handles`, `xenon_gpu_proc`). `xenon_gpu_acquire` and `xenon_gpu_present` take no semaphores:
  vulkan4xenon replays its one queue in order.
- **Avalonia.** `XsdkGpu.cs` (now the ADK's `library/Adk360.Platform`) is the GPU `UseXsdk` takes. Avalonia.Skia makes a GPU context only from its own
  kinds or from an `ISkiaGpu`, which is internal; its Vulkan platform makes its own instance and swapchain through a
  loader, and its context interface has internal members. So `XsdkGpu` implements `ISkiaGpu` itself: it's compiled
  against a copy of Avalonia.Skia.dll with that interface public, and runs against the real one, which Mono allows
  for an assembly that says `IgnoresAccessChecksTo("Avalonia.Skia")` (mono/metadata/assembly.c). The render target
  doesn't keep its contents, so the compositor draws what changed into a GPU layer of its own and the layer into the
  swapchain image. Each image's `SKSurface` is made once; Avalonia never disposes it. Skia wants the transfer bits on
  every image it wraps, which the swapchain's don't have; they're claimed in the `GRVkImageInfo`. A capture reads the
  image back before it's presented.
- **Shaders.** `xenon_gpu_open` keeps xost's shaders in `game:\shaders` (`v4x_set_shader_cache`): the first run
  compiles them (Skia's two blurs about a second between them), later ones read them back. A title can ship that folder.
- **Pacing.** A frame that changes nothing draws nothing. So the bench waits for a vblank once a frame
  (`xenon_gpu_wait_vblank`, from xsdk's vblank count), past the one it last waited for. Otherwise empty frames run
  unthrottled. A present alone doesn't pace frames, as it returns at once while a swapchain image is free.
- **Not yet run:** `xenon_gpu_open` without a display (Xenia), which draws into a texture and presents nothing.

Skia's resource cache is held to 64 MB (`SetResourceCacheLimit`): its default, 256 MB, is half the console's memory.
The bench prints, for each scene on the GPU, the frames presented and xsdk's flips beside its loop's passes, as a
frame that changes nothing presents nothing.

Results on the devkit, the same build with and without `XSDK_GPU`, the shader cache warm. The CPU column is from
`dk-benchcpu1` (8 s a scene) and `dk-benchcpu2` (tiles, 15 s). The GPU column is from `dk-benchgpu7` (15 s a scene),
with the frames presented a second beside it. Both tiles runs have the covers (`game:\covers`):

| Scene | CPU fps | GPU fps (presented) | Render, CPU / GPU (ms a frame) |
|---|---|---|---|
| spin | 57.2 | 58.1 (58.1) | 6.7 / 2.5 |
| slide | 41.6 | 58.7 (58.7) | 21.3 / 5.1 |
| fade | 51.3 | 58.8 (57.9) | 17.1 / 2.3 |
| scroll | 39.9 | 55.5 (55.6) | 20.2 / 8.0 |
| full | 33.4 | 58.5 (58.6) | 27.0 / 1.8 |
| dots | 34.5 | 43.7 (43.7) | 26.9 / 14.6 |
| **tiles, as Silverdash draws it** | **9.6** | **46.3 (44.2)** | 94.4 / 9.0 |

Silverlight on the console drew the tiles at 75 ms a frame, and 29 ms with `BitmapCache` (TileGrid's comment; the ADK's `docs/console-runs.md`).
On the GPU the shelf takes 9 ms to render and 4.6 ms of Skia's flush and submit, which includes each new tile's cover
upload. Its frames' 95th percentile is 41 ms: a step that makes a column of tiles also decodes and uploads their
covers.

The render is now a few milliseconds where it was most of the frame. There's no copy into the display's texture any
more (1.3 to 1.6 ms on the CPU path). Most scenes reach the display's rate. What's left:
- **dots:** the UI thread's jobs take 18 ms a frame (120 animations), and the render 14.6 ms. Whether that render is
  drawing or the compositor's own work hasn't been profiled.
- **First frames:** a scene's first frame is its first layout and the JIT. That's 3.8 s for the static scene's
  controls and 0.7 s for the scroll scene's 300 rows. They're the same on both paths (`dk-benchcpu1`: 3.7 s), so AOT
  is what removes them, not the GPU.

GPU and CPU captures of the same scenes match, but for the animations' phase and the HUD. The two runs before the warm
ones (`dk-benchgpu2`) had xost make 37 shaders, and one fragment shader of the spin scene's turning squares was refused
for GLSL.std.450's `fma`. xsdk's `xsc_lower_glsl.c` now takes it as one multiply-add (`test_fma.py`).

### The ported Silverdash controls (2026-12-06)

Silverdash's TileGrid, hub and page frame, ported to Avalonia, are the Xbox 360 ADK's (`library/Adk360.Controls`).
Their runs on the devkit (`grid`, `hub`, `pages`, and bitmaps on the GPU) are in the ADK's `docs/console-runs.md`.
Silverdash360's own `AVALONIA.md` (branch `avalonia-port`) says what its UI needs and the order of the work.

## BitCast on 32-bit (2026-12-06)

A profile of Avalonia's render thread on the devkit showed `BitConverter.DoubleToInt64Bits` and `Int64BitsToDouble`,
and `Math.Round` (through `CopySign`), as loops of single-byte stores and loads. They are `Unsafe.BitCast`, which
`mini/intrinsics.c` turns into a register move, or for structs into a load from the value's address. For 8-byte
primitives on a 32-bit target it gave up (`return NULL`), and the managed body ran instead: `ReadUnaligned`, which on
PowerPC, a target without unaligned loads in Mono, copies byte by byte. The fix keeps the intrinsic on 32-bit and
loads the 8 bytes from the local that holds the value. That local is aligned, so the load needs no
`MONO_INST_UNALIGNED`. The regressions basic, basic-float, basic-long, basic-math and arrays pass in xenia with it.

## The safepoint flag's cache line (2026-12-07)

Every JIT-compiled method's safepoint loads `mono_polling_required`. In the linked host it shared Xenon's 128-byte
cache line with `coop_do_blocking_count` and the other coop counters, which every thread writes on each GC-safe
transition (each P/Invoke). A profile of Avalonia's render thread had most of `RenderDataReader.Peek`'s samples on
that load, so `mono-threads-coop.c` now aligns the flag, and the counters, to lines of their own on xsdk. The render
thread's time did not measurably change (Silverdash's scroll, the devkit, before and after): the samples there were
the method's own work, not the miss. It stays, as the cheaper layout.

## Inlining by cost (2026-12-07)

Past the IL size limit (100 bytes on xsdk), Mono inlines a call only if the callee's cost, counted while it is
compiled into the caller, stays under 60: each branch costs 10 and calls add more, so a span's `Slice` and
`MemoryMarshal.Read`, with their range checks' throws, put Avalonia's `RenderDataReader.Peek` over it. On xsdk the
limit is `MONO_INLINE_COST_LIMIT` (60 unless set; `env:MONO_INLINE_COST_LIMIT=150` in app.txt). 150 against 60 on
Silverdash's held scroll on the devkit: the same frame rate within noise (games 39.5/42.0 against 37.7/41.4 fps,
apps 23.1/25.5 against 23.2/24.9), so the default stays.

## AOT calls as direct branches (2026-12-08)

Without LLVM, a call from AOT code to another method goes `bl` to the callee's PLT entry, which loads the target from
its GOT slot and jumps there with `mtctr`/`bctr`: four instructions and an indirect branch per call, slow on Xenon's
in-order cores. Mono makes direct calls only to callees with no GOT slots, so in Avalonia.Base none of its 33,456
calls was direct.

On xsdk a PLT entry now starts with a `nop`. When the runtime resolves the entry (`mono_aot_patch_plt_entry`), it
writes the GOT slot as before and turns the `nop` into `b target` when the target is within a branch's ±32 MB, then
flushes the line. Later calls are two direct branches. A target out of reach puts the `nop` back, and the entry goes
through the GOT slot. The rest of the entry is unchanged, so the runtime still reads the GOT offset and the info word
from it (`tramp-ppc.c`).

Writing there works because elf2xex marks the image's `.text` Code, the same as xsdk's `.jit` pool that the JIT
writes into. The kernel reports those pages execute-read (`0x20`), and writes to them stick (xsdk's GUIDE.md).
`MmSetAddressProtect` doesn't change them. Each module logs whether its PLT takes the branches (`MONO_LOG_MASK=aot`).
`env:MONO_XSDK_PLT_BRANCHES=0` in app.txt turns the branches off.

Silverdash on the devkit, both in one session (on / off):

| | on | off |
|---|---|---|
| Games shelf, warm, average frame | 13.7 ms | 14.8 ms |
| Apps shelf, warm, average frame | 17.3 ms | 18.3 ms |
| Launch to hub | 5.11–5.14 s | 5.12–5.21 s |

The images must be compiled again for the new entry: `New-RuntimeProfile.ps1 -Aot` empties the ADK's image cache.

## The GC-safe transition's register copy (2026-12-08)

Each P/Invoke enters a GC-safe region, and `copy_stack_data_internal` copies the stack from there down. It does so
after `__builtin_unwind_init`, which on xsdk stores r14-r31 and also f14-f31 and v14-v31, so the copy grew by a
700-byte frame. In a profile of Avalonia's text layout (`ui.textbench` looped, the main thread sampled with
`xbdm_profile.py`), this function was the second most common leaf, at 4.3%. On xsdk it now stores only the general
registers, the only ones that can hold a reference. Silverdash on the devkit afterwards: text layout 0.778 ms a line
against 0.788, the warm games scroll 13.4 ms a frame against 13.7, apps 17.1 against 17.3, and the hub 0.03 s sooner.
That's small, but it's on every P/Invoke, and the render thread makes thousands of them a frame into Skia.

## The host's JIT pool (2026-12-08)

`tests/host.c` added 12 MB to the title's `.jit` pool, beside the runtime's 4 MB (`mono --regression` needs it). The
pool is part of the image: zeros the XEX doesn't store, but the loader maps them all the same. Silverdash's AOT build
used 1.1 MB of the 16 MB. With the 12 MB left out, from the launch to the hub's first frame on the devkit took
4.81-4.86 s against 5.07-5.12 s, measured in the same session; the debug server was up 0.3 s sooner, so the time
goes to the load. The title also has 12 MB more memory. A tour of seven pages took the JIT to 1216 KB of the 4 MB.
The runtime's own 4 MB went the same way: they're in `mono/utils/mono-xsdk-jit-pool.c` now, an archive member
`mono-xsdk.c` brings in through `mono_xsdk_jit_pool_owner`, and a title that defines that symbol keeps it out of the
link and lays out the whole pool itself. host.c does: `link_check.sh`'s `JIT_POOL` is its size (`HOST_JIT_POOL`),
16 MB by default, as before, and 2 MB when `AOT_ASM` links AOT images. A title of its own that doesn't define the
symbol keeps the runtime's 4 MB. Silverdash with 2 MB: 4.77-4.81 s to the hub against 4.81-4.86 s with 4 MB, 1152 KB
of it used at the hub. An AOT title whose JIT outgrows 2 MB gets Mono's warning that the pool "has no room", and
sets `JIT_POOL` (the Xbox 360 ADK's `Build-XboxApp.ps1 -JitPool`).

## typeof (T) == typeof (X) folded in AOT code (2026-12-08)

Silverdash's largest managed functions were `Guid.TryParseExactD<char>` (150 KB), `TryParseExactN<char>` (148 KB),
`KnownHeaders.GetCandidate<char>` and `<byte>` (122 KB each), `IPv6AddressHelper.Parse<char>` (70 KB). Their code
compared two GOT entries, `typeof (TChar) == typeof (char)` left to run time, and so kept every type's branch: 512
boxing allocations in one function, Decimal and Half calls in a parser of chars. `intrinsics.c` folds such a
comparison when both sides are ldtoken constants (`get_class_from_ldtoken_ins`), but it knew only `OP_AOTCONST`, and
a backend with a GOT variable, PowerPC's, makes them `OP_GOT_ENTRY` (`NEW_AOTCONST_TOKEN_GOT_VAR`): on PowerPC no
such comparison ever folded in AOT code. It also resolved the token in the compiled method's generic context, not the
token's own (an inlined generic method's). It now takes `OP_GOT_ENTRY`, resolves in the token's context, takes the
JIT's `OP_PCONST` RuntimeType too, and two closed types that aren't type parameters compare by identity. Those five
functions are now 22, 22, 15, 15 and 13 KB; CoreLib's assembly text 37.9 MB from 43.5, Silverdash's XEX 37.4 MB from
39.8, and the launch to the hub 4.63-4.65 s from 4.73-4.74. The warm scroll is the same (games 13.6 ms a frame,
apps 17.4).

## Unwind tables left out (2026-12-08)

xsdk's linker script keeps every object's `.eh_frame` for libgcc's unwinder (xsdk's start.c registers it), and the
libraries' made 2 MB of Silverdash's image: Skia 782 KB, OpenSSL's libcrypto 521 KB, the runtime 396 KB. None of
them needs it: the runtime and OpenSSL are C, Skia, HarfBuzz and vulkan4xenon throw no C++ exception and catch none,
and the runtime walks native frames by the back chain. `link_check.sh` now writes a copy of xsdk.ld with a
`/DISCARD/` of those archives' `.eh_frame` (xsdk's, libstdc++'s, libgcc's and the C library's stay, for a title's own
exceptions; `EH_FRAME=keep` keeps them all). Silverdash: `.eh_frame` 142 KB, the XEX 39.8 MB from 41.7, and the
launch to the hub 4.73-4.74 s from 4.78-4.81 (same session); a tour of its pages ran as before.

## A canonical generic inst keeps its hash (2026-12-08)

A profile of Silverdash's start had `mono_metadata_generic_inst_hash` as its busiest named function, with
`mono_generic_class_equal` and `mono_metadata_generic_inst_equal` next to it. Most calls came through
`mono_metadata_generic_context_hash`, from the caches of inflated methods and generic classes. The hash goes through
each type argument, and a generic one's own arguments in turn. A canonical inst (one with an `id`, made once and
never changed) now keeps its hash in `MonoGenericInst.hash`, set when it's made canonical; candidates (id 0) are
hashed in full as before. Main to the first frame went from 2.99-3.00 to 2.97 s, three runs each, interleaved.

**Measuring by swapping XEXs.** The app's own assembly changes with each build (Silverdash puts the build time in
it), and an AOT image made for another build of an assembly isn't used, so its code is JIT'd. A/B runs have to swap
the package's assemblies with the XEX. The JIT pool's use (`host: JIT pool ... used`) shows it: 1152 KB with
Silverdash's matching images, 1792 KB without.

## GOT loads in two instructions (2026-12-08)

AOT code reaches its constants (classes, vtables, strings, static fields' addresses, the safepoint flag) through the
GOT, whose address each method keeps in a register. A load from it was three instructions, `lis r0,0` /
`ori r0,r0,<offset>` / `lwzx rD,r30,r0`, because the slot's offset is only known when the AOT compiler writes the
code out. Silverdash's image had about 69,000 of them. `OP_GOT_ENTRY` is now `addis rD,base,0` /
`lwz rD,0(rD)`, and `arch_emit_got_access` puts the offset's `@ha` and `@l` into them. It tells this form from
the others (every other patched sequence starts with `lis`, an `addis` from r0) by the `addis`'s base. The
destination is a register the allocator gave, never r0, which `lwz` can't use as a base.

Silverdash's XEX went from 29.27 to 29.00 MB. The kit's tile bench (`ui.tilebench 150` on games, four runs
alternated) made a tile in 4.75-4.81 ms against 4.81-5.16 before. Hub drawn 4.37-4.38 s either way, and the
functional tests (15) passed.

## The runtime's threads spread over the hardware threads (2026-12-08)

A thread starts on its creator's hardware thread and stays there unless placed (xsdk's docs/GUIDE.md, "Threads").
XBDM's `threadinfo` (its `proc=`) showed Silverdash with eleven threads on hardware thread 0 and only its render
thread, which Adk360 places, elsewhere: the thread pool, the finalizer, the debug server and the cover decoder took
turns with the UI thread. `mono_thread_platform_create_thread` now places each thread it starts on the next of 4, 5,
1 and 3 (`xsdk_place_new_thread` in `mono-threads-posix.c`): core 2 first, then the main thread's core, then that of
hardware thread 2, which is left to a title's render thread. `XSDK_THREAD_SPREAD=0` in the environment keeps them
on the creator's.

With it and Adk360's render thread on 2 rather than 1 (Silverdash on the kit, two runs each, alternated), the
title's threads ran on all six hardware threads. Text laid out while the games shelf scrolled into new tiles took
128-133 ms for 152 layouts against 300-331 before, and the `text.layout` bench 27 ms for 50 against 33-40. The
shelf's frames went from 33.4 to 31.2-31.6 ms on average, held by more than the UI thread. The regressions and the
functional tests (15) passed.

## A comparison's bool branched on directly (2026-12-08)

An inlined method that returns a comparison, like `SpanHelpers.NonPackedIndexOfValueType`'s
`TNegator.NegateIfNeeded (a == b)`, left IR that made a 0 or 1 and then compared it with 0 to branch:
`cmpw` / `li r3,0` / `bne` / `li r3,1` / `cmplwi r3,0` / `bne`. `fold_bool_branches` in `mini.c` turns
`compare; int_cXX r; icompare_imm r,0; int_beq/int_bne_un` into `compare; int_bXX` when `r` is a local vreg, so
that compare is its only use. It runs after `spill_global_vars` and the local passes after it: before them, the
bool is still copied through the inlined method's return variable. It unlinks the two instructions, and moves an
`il_seq_point` between them above the compare, because the backend reads the instruction after a compare (to
choose `cmpw` or `cmplw`, and in the lowering pass to drop a compare that no branch reads).

In Silverdash's image the pattern went from 1,462 places to 254, and the XEX from 28.82 to 28.78 MB. On the kit
`framework.indexof` (nine runs a build, two rounds alternated) had medians of 10.14 and 10.18 ms against 12.46 and
12.16 before; `json.write` was about the same. The regressions, a probe of the loop and the functional tests (15)
passed.

## Logs of runs that stop early (2026-12-08)

An xsdk title rewrites `default.log` in place: it doesn't truncate it. A run that crashed early, before writing as
much as the last one, left the end of the earlier run's output under its own first lines, results and `exit:
status` included. XboxNGen's `Run-Xenia.ps1` now deletes the stage's `default.log` before it starts xenia; before
that change, a run's results are only as good as its log's first lines.

## The GOT's address in two instructions (2026-12-08)

A method that uses the GOT loaded its address in its prologue with `bcl` / `mflr` / `lis` / `ori` / `add`, a
position-independent sequence. The image is loaded at a fixed address on the console, so on xsdk
`mono_arch_emit_load_got_addr` now emits `lis r30,0` / `addi r30,r30,0`, and `arch_emit_got_offset` writes them
out as `lis 30,got@ha` / `addi 30,30,got@l`. The linker fills in the address.

Silverdash's XEX went from 29.00 to 28.82 MB. Functional tests (15) passed. `framework.indexof` (nine runs a
build, alternated twice) had medians of 12.06 and 12.48 ms against 13.22 and 12.90 before; an earlier pair went
the other way, so it is within the noise. The tile bench didn't change.

## 64-bit arithmetic helpers called without a wrapper (2026-12-08)

On 32-bit PowerPC, Mono emulates 64-bit multiply, divide and remainder, and conversions between `long` and
floating point, by calls to C helpers in `jit-icalls.c`. Each call went through a managed-to-native wrapper,
which checks for a pending exception afterwards. `__icall_wrapper___emul_lrem` and `__emul_fconv_to_i8` together
took about 1% of Silverdash's Main thread while it scrolled. On xsdk the helpers are now registered without a
wrapper (`XSDK_EMUL_NO_WRAPPER` in `mini-runtime.c`):
- multiply and the conversions can't fail;
- the divisions get their checks in IR first (`mono_decompose_opcode`): divide by zero, and `MinValue / -1` for
  the signed ones, like the 64-bit targets. The helper's own checks are then never reached.

The checks first went in after the division: the instruction being decomposed is already in the bblock, so a
long division by zero reached the helper, which then built the exception without a wrapper around it and stopped
the process (`mono_exception_from_token`'s assertion). A stale log hid that at first (see "Logs of runs that stop
early" below). The division is now emitted again after its checks, as the 64-bit targets do, and the regressions
all pass, including `exceptions`, which tests both cases. The games row scrolled at 15-16.5 ms a
frame either way: the saving is too small to see there.

## Threads' stacks: 512 KB (2026-12-08)

The console has no paging: a thread's stack is memory held for as long as the thread lives. Mono gives a thread
started without a size of its own (the thread pool's, a `new Thread()`, the runtime's own) 1 MB, and Silverdash had
12 to 25 of them: XBDM's `memory` put the title's stacks at 14.9 MB. The devkit's kernel fills a new stack with
`6b617453`, so the deepest a thread has gone is the first word above its limit that isn't the fill. After a tour of
every page and a scroll of both shelves, the Main thread (its 1 MB is the XEX's) had used 336 KB, the busiest other
thread 55 KB, the rest 5 to 15 KB. The test host now sets Mono's default (`mono_threads_set_default_stacksize`) to
512 KB, and app.txt's `env:XSDK_THREAD_STACK=<bytes>` sets another. Silverdash's stacks went to 6.9 MB, 8 MB more
for the rest, and scrolling and the tour ran as before.

## Wrappers and instances in profile-only images (2026-12-08)

Silverdash's JIT map shows what its AOT images still leave to the JIT at the start: about 120 wrappers (a
runtime-invoke wrapper per signature and image, `object:runtime_invoke_void` twenty times over; icall, alloc,
stelemref, castclass and delegate-invoke wrappers) and some generic instances (`ConcurrentDictionary`'s, of
System.Collections.Concurrent, which isn't compiled). `profile_only` drops every wrapper the profile doesn't list,
and a profile lists only methods with tokens, so none get in; hybrid mode doesn't add the full-AOT wrappers at all.
Compiling them all into hybrid images (`add_full_aot_wrappers` and the profile filter both letting them through) took
the XEX from 41.7 to 53.5 MB (CoreLib's assembly text from 43.5 to 74.8 MB), and the launch to the hub from 4.8 s to
5.8-6.0 s. Compiling eight more assemblies (Concurrent, Sockets, Security, Cryptography, ...) instead took the JIT's
use from 1152 to 448 KB and the XEX to 44.0 MB, and the hub came 0.03 s later. The JIT's share of the start is
cheaper than loading the code for it, so both are left out. A cheaper way would be a profile that lists the wrappers
a run used.

The other way round works. `profile_only` kept every inflated method, listed in the profile or not.
`MONO_XSDK_AOT_PROFILE_INSTANCES=listed` compiles only the instances the profile lists (and small methods), and the
ADK's `Aot-XboxApp.ps1` sets it for profile-only builds. Silverdash's XEX went from 37.4 to 29.3 MB: CoreLib's
assembly text from 37.9 to 16.4 MB, Avalonia.Base's from 27.3 to 19.3 MB. The JIT's use stayed at 1152 KB, main to the
first frame at 2.94-2.97 s, and the launch to the hub went from 4.62-4.64 to 4.35-4.40 s, the smaller image's load.
Those are three runs each, interleaved, with the console's output off. Scrolling was no slower, and a tour of the
pages took the JIT to 1216 KB of its 2 MB. (A first measure had it slower. That run swapped the XEX alone, so
Silverdash's own image didn't match its assembly and its code went through the JIT: "Measuring by swapping XEXs".)

## Profiling with call stacks (2026-12-07)

`xbdm_profile.py sample ... --stacks` walks each sample's stack by its back chain, through the kernel's frames into
the title's, and `report` then prints each function's inclusive share. Silverdash's render thread with it: 40% of
its samples were in `xenon_gpu_acquire` (`vkAcquireNextImageKHR`, `xsdk_present_begin`), waiting for the last frame
to flip, which led to the ADK's third swapchain image (its docs/console-runs.md, "Three swapchain images").

## Startup (2026-12-07)

The test host prints where its start went, in milliseconds on the monotonic clock: `host: main at <ms> ms; starting
.NET at <ms> ms`, `host: .NET initialized at`, and `host: <assembly> opened at`, just before `mono_jit_exec`. It's the
clock `Environment.TickCount64` reads, so a title's own marks line up with them (the ADK's `XboxApp.Mark` writes
`startup: <what> at <ms> ms`).

Silverdash's Avalonia port on the devkit, from the launch to its first frame on screen:

| build | first frame |
|---|---|
| JIT only | 18.4 s |
| AOT, every method of twenty assemblies (a 99 MB XEX) | about 8 s |
| AOT from a profile (43 MB) | 5.1–5.3 s (6.3–6.5 s before xsdk's splash faded in on its own thread, the app's lighter theme and System.Console compiled ahead of time) |
| Silverlight's NGen build, its hub page up | 4.5 s |

With the JIT, `main` to the first frame is 17 s, almost all of it compiling: Avalonia's setup 4.6 s, the first
`Window.Show` 4.2 s. The ADK's docs/console-runs.md, "Startup", has each step.

### Ahead of time, from a profile

Mono's AOT logging (`env:MONO_LOG_LEVEL=debug`, `env:MONO_LOG_MASK=aot`) showed what images without a profile left to
the JIT: 1156 methods against 7848 found. They were mostly:
- instances over value types that compiled code reaches through a virtual call (`SharedArrayPool<char>.Rent`);
- P/Invoke and icall wrappers.

**The profiler.** `build.sh` now builds Mono's AOT profiler (`libmono-profiler-aot.a`). `link_check.sh` links it when
it's there, and `host.c` starts it when app.txt sets `env:XSDK_AOT_PROFILE=<options>`. The options are those of
`--profile=aot:`, such as `output=/game:/app.aotprofile,duration=150`.

The profiler writes the whole profile when its duration runs out, but then crashes in `prof_shutdown` (from its
`helper_thread`), freeing a block the heap doesn't know (seen as `free(0x78140)`, 2026-12-07). The crashed thread
still holds the heap's lock, so the app freezes at its next allocation. The profile file is complete by then; reboot
the console and fetch it. Only a recording run is affected; not fixed yet.

**The compiler** takes the profile with `--aot=...,profile=<file>[,profile-only]`. Three changes:
- **Big-endian targets.** `profread_int` read the profile's ints in the host's order, but the profiler writes them
  little-endian, so on PowerPC the compiler refused the file ("wrong version 0x 100"). It now converts from
  little-endian.
- **Wrappers in hybrid mode.** On xsdk, `--aot=hybrid` compiles P/Invoke and icall wrappers as full AOT does
  (`add_managed_to_native_wrappers`). Of the methods the JIT still compiled at Silverdash's start, 346 of 482 were
  those wrappers.
- **What's left.** With the profile and the wrappers, about 160 methods still go through the JIT, mostly
  runtime-invoke wrappers.
- **Small methods (`MONO_XSDK_AOT_PROFILE_SMALL`, off by default).** A later JIT map of Silverdash's start had 370
  methods compiled, many of them one-line getters and setters (`Visual.get_VisualParent`, `SKImageInfo.set_Width`):
  the run that recorded the profile had them inlined, so it never entered them, and calls through delegates,
  interfaces or reflection then reach them uncompiled. With `MONO_XSDK_AOT_PROFILE_SMALL=<bytes>` a profile-only
  compile also keeps every method whose IL is that size or smaller. At 16 bytes Silverdash's XEX grew by 8 MB and its
  start was no faster (`main` to the first frame 3.25 s either way): the load of the larger XEX ate what the JIT saved.
  It's there for apps where that comes out the other way.

**The link.** `link_check.sh` links with `--gc-sections`.

**The profiler script.** `xbdm_profile.py sample` has `--refresh`:
- it lists threads again each second, which a title's start needs;
- it stamps each sample with its time, which `report --since/--until` select by;
- `--skip XAM,Audio` leaves out the system's threads.

## JIT code at 0x84000000 in Xenia (2026-12-08)

The Xbox 360 ADK's media host links FFmpeg's libraries (`FFMPEG=1`, Digiex/FFmpeg-xenon's `xsdk/build_ffmpeg.sh`), 7.6
MB more code, so its JIT pool starts at 0x83D30000 and holds 0x84000000. In xenia-edge the app crashed once its JIT
code reached that address: a call from 0x83FFCAE8 to 0x84000000, `Code fetch fault at 84000000`, no function found.
With the image padded so that the pool started at 0x84000000 itself, the first JIT code there faulted the same way;
padded so that it started at 0x84030000 or past, the app ran, 3.6 MB of JIT code above 0x84000000 among it. A
title's own code runs at that address (Silverdash's image is past 32 MB). So JIT code in the 64 KB from 0x84000000
doesn't run in Xenia; why isn't known, nor whether the console does the same. `link_check.sh` now says so when a
pool holds that address, and `JIT_AVOID_84=1` pads the `.bss` so that the pool starts past it, for a run in Xenia:
2.9 MB for the media host. A pool that ends below 0x84000000 isn't touched.

The ADK has since moved FFmpeg out of the host into a title DLL that the runtime loads by ordinal (`adkmedia.dll`,
its `native/media`), so its host no longer has FFmpeg linked in. Its plain host's pool, 0x83350000-0x84350000, still
holds the address, but JIT code reaches it only after 12.8 MB of the pool: VideoApp's run used 3.6 MB. `link_check.sh`'s
`FFMPEG=1` has since been removed: the DLL pins its own FFmpeg-xenon commit (the ADK's `native/media/ffmpeg-xenon.commit`).

## Skia's upload staging (2026-12-08)

Ganesh stages each texture upload in a buffer that its memory allocator (skia-xenon's `XenosMemoryAllocator`, VMA
being off) put in vulkan4xenon's write-combined memory. vulkan4xenon draws an upload from there on the GPU only for
an 8888 image, from a 4 KB aligned offset with rows of a multiple of 64 texels; every other upload its CPU copies at
replay, reading write-combined memory at about 21 MB/s. The Xbox 360 ADK's VideoApp, drawing its video as three
Gray8 planes, spent 24 ms a present in those copies on the devkit, all of it from write-combined memory.

skia-xenon e3b2d14 stages the uploads vulkan4xenon copies on the CPU in its cached memory, and the ones it draws in
write-combined memory, 4 KB aligned (skia-xenon's `xsdk/README.md`, "Uploads", has the rules). On the devkit, one host
with `env:SKIA_XENOS_STAGING=wc` for the old staging, Skia built with the GCC before the no-lha one:
- VideoApp's planes: Skia's flush 42.8 and 41.6 ms a frame -> 4.2 and 3.5 ms, 18 of 18 checks each run.
- Its clip as a BGRA bitmap (854 texels a row, never drawn): 59 ms -> 3.6 ms. A 1280x720 BGRA clip, drawn: 5.1 ms ->
  3.8 ms; staged in cached memory it took 8.5 ms, so 8888 uploads the GPU draws stay where they are.
- AvaloniaBench: no scene slower; grid 44.4 -> 49.5 fps, tiles 53.3 -> 55.6, pages 53.6 -> 54.4, hub 55.9 -> 56.6. The
  static scene's last frame is the same to the byte.

skia-xenon f5d9afa fixes a heap overrun e3b2d14 exposed. Ganesh's staging buffer manager rounds a slice's offset up to
its alignment and tests the fit with `size - offset`, which wraps when the rounded offset is past the buffer's end, so
the slice was written past the buffer. Before e3b2d14 every staging buffer was GPU memory, with no heap's headers
after it to break; a cached one is a `memalign` block, and the slice wrote over the newlib heap: Silverdash's Blades shell crashed in `_free_r`
(and once in `sgen_hash_table_lookup`) on its first blade turn, an 832577-byte slice at offset 874908 of an
874905-byte buffer. f5d9afa tests the offset first; in Xenia the shell then turned 12 blades a run, 3 runs.

skia-xenon 91d88ce (2026-12-09) needs vulkan4xenon 4d01550 and xsdk d0c3b2f: it stages R8 uploads, and uploads whose
rows aren't xsdk's linear pitch, in write-combined memory with padded rows for vulkan4xenon to draw, which an older
vulkan4xenon would copy on the CPU from there instead, slowly. It also recycles the cached staging buffers (by a scratch
key of their own) rather than making them every frame, and vulkan4xenon 4d01550 uploads part of each row without
reading the rows back from write-combined memory (311 KB a frame in AvaloniaBench's scrolling list). On the devkit,
Skia's flush a frame: VideoApp's Gray8 planes 3.3-4.4 ms -> 0.9-1.0 ms, its 854-wide BGRA clip 3.7 -> 0.9 ms, a
1280x720 BGRA clip 3.1 -> 2.0 ms; AvaloniaBench within a frame or two in every scene, none slower.

skia-xenon 0cddc7a (2026-12-09) makes two of SkVx's scalar paths cheaper on Xenon: loads and stores from a typed
pointer move whole lanes rather than bytes (`-mstrict-align`), and min, max and pin compare lane by lane rather than
selecting by bit masks through memory. A profile of AvaloniaBench on the devkit found Skia's own CPU time a small,
spread-out share of its frames: the render thread is mostly managed code, so there was no Skia hot loop to vectorise.
Skia's render time a frame dropped 1-2% in the heaviest scenes; frame rates didn't change.

## AvaloniaBench's managed time (2026-12-09)

A devkit profile of AvaloniaBench with stacks and the JIT map (`env:XSDK_JIT_MAP`), sampled from scene to scene. In
the slowest of its drawing scenes the time is Avalonia's managed code, not Skia's:
- **scroll** (52 fps; jobs 10.6 ms, render 8.3 ms a frame): 63% of the main thread is the arrange pass. The list is a
  `StackPanel` in a `ScrollViewer`, so every scrolled frame arranges all 300 rows again; `IsVisible`'s property
  lookups alone are 22%, and TextBlock text layout of the rows coming into view 13%. The render thread is mostly the
  compositor's tree walk (transforms, clips, the visual tree); its Skia draw calls are a small share.
- **dots** (43 fps; jobs 18.9 ms, render 14.3 ms): 57% of the main thread is the scene's per-frame callback setting
  120 TranslateTransforms' X and Y, and about 45% is Avalonia's property system raising and notifying those changes.

So a virtualizing panel (or not re-arranging rows whose rectangles don't change) and fewer property changes a frame
would move these scenes; Skia's own CPU time there is small (skia-xenon's `xsdk/README.md`, "SkVx on xsdk"). A thread
waiting in the kernel can show a stale saved Iar in the profile: `_vfprintf_r` samples on the main thread line up with
its waits for the render thread, not with printing.

## Compression: zlib-ng and Brotli (2026-12-10)

`System.IO.Compression.Native` is built for the console now (`build.sh`, the `System.IO.Compression.Native-Static`
target): zlib-ng 2.2.5 and Brotli, static, which `link_check.sh` links and `tests/host.c` registers as
`libSystem.IO.Compression.Native`. Without it `ZipArchive`, `DeflateStream`, `GZipStream` and `BrotliStream` threw
`ZLibException` ("The underlying compression routine could not be loaded correctly"). zlib-ng is built with
`WITH_OPTIM=OFF`, in plain C: its configure found AltiVec, which would have compiled its VMX code paths, and Xenon's
VMX128 doesn't run all of VMX. The libraries hold no vector instructions but GCC's own `vxor`/`stvx` for zeroing, as
the rest of the runtime built for `-mcpu=cell` does.

On the devkit, with the JIT and with AOT images: a Zip entry, GZip and Brotli round trips of 10,000 bytes (45 and 13
bytes packed), GZip and Brotli streams made by .NET on a PC unpacked to the same text, and the console's GZip unpacked
on the PC by Python's `gzip`.

Under AOT the compression assemblies, run through the JIT, took the 2 MB pool of an app that was already at 1920 KB
past its end, and the console hung instead of the app ending: once a kernel assertion (`ntassert`), once the GPU
(`VdBlockUntilGUIIdle` timeouts after the title's shutdown), with no `default.log` either time. With
`System.IO.Compression` and `System.IO.Compression.Brotli` compiled ahead of time it ran through, the pool at 1920 KB.

## A full JIT pool, and a pool sized after the link (2026-12-10)

`mono_xsdk_jit_alloc` (mono-xsdk.c) takes two weak hooks a title may define:

- **`mono_xsdk_title_jit_pool(void **base, size_t *bytes)`**, where its pool is, in place of xsdk's `.jit` sections.
  `tests/host.c` takes its pool to run to the image's end, the image base plus the PE headers' `SizeOfImage`, since
  `.jit` is the image's last section (xsdk.ld). So pages added to the XEX's image after the link make the pool larger,
  with no link: the Xbox 360 ADK's `adk360 aot` does so for each app (8 MB by default, its `Adk360AotJitPool`), adding
  the pages' descriptors, the image size in the security info and the PE headers, the last section's size, and the
  digests. Its patch of a 2 MB host to 8 MB differs from a host linked with 8 MB only in the one word of code that
  loads `xsdk_jit_end` (and the digests over that page and before it), and adding nothing gives the file back byte
  for byte. On the devkit and in xenia, JIT code ran from the added pages: 8192 KB of the pool used.
- **`mono_xsdk_title_jit_pool_full(pool_bytes, used, wanted)`**, called before the JIT is told there's no room, which
  it can't recover from (an assertion in `mini.c`, then abort). `host.c`'s logs the sizes and the two ways to give
  the app room, queues XAM's notification (type 14) to read `default.log`, and ends through `_exit` with status 3
  at once: XAM shows the notification after the title's end. Another thread whose pool runs out meanwhile waits.

Before this, an AOT app whose pool filled after its first frame hung the console: the abort's `_exit` closed the GPU
from the aborting thread while the render thread was writing to the ring (xsdk's docs/HARDWARE.md, "An exit on another
thread while the GPU's thread draws", fixed in xsdk `adk` 32a782e). On the devkit an app that compiled expressions in a
loop until the pool ran out ended with status 3 on its UI thread and on a worker thread, with a 2 MB pool (about
1,000 lambdas) and an 8 MB one (123,500), with a display too (no GPU timeouts, the shell back each time). The handler
waited 6 s for the notification at first, but it didn't show in the app's frames: xbcapture's captures through the
6 s showed the app's last frame alone, as XAM draws a notification into frames the title swaps and the test app's
screen didn't change. A queued notification shows once the title has ended, so the handler no longer waits.

The 8 MB pool launched an app about 0.15 s later than 2 MB on the devkit (`main at` 19.53-19.60 s against
19.40-19.45 s, three runs each), as the 12 MB more of a JIT host's 16 MB cost 0.3 s.

## The local time zone (2026-12-11)

`TimeZoneInfo.Local`, and so `DateTime.Now`, was always UTC on the console. The Unix code takes the local zone from
`TZ` or `/etc/localtime`; the console has no tzdata, and the `TZ` xsdk sets at start-up for newlib is a POSIX rule
(`<FLST>-2:00<FLDT>-3:00,M3.5.0/3:00:00,M10.5.0/4:00:00` for Helsinki), which the Unix code took for a file under
`/usr/share/zoneinfo` and, finding none, gave UTC. On `TARGET_POWERPC`, CoreLib now makes the local zone from what
xsdk's `TZ` is made from, XAM's `GetTimeZoneInformation`, read through `SystemNative_XsdkGetTimeZone` (`pal_xsdk.c`,
listed in `entrypoints.c`: statically linked, Mono resolves System.Native there, and an unresolved P/Invoke ends an
AOT app at once), as `TimeZoneInfo.Win32.cs` makes it, with xsdk's offsets (`TimeZoneInfo.Xsdk.cs`).

On the devkit, through Silverdash's `time` debug command: with Helsinki set in its settings, `DateTime.Now` was UTC
and the zone `UTC` before; after, the zone is `FLST`/`FLDT`, +2:00 in January and +3:00 in July, and `DateTime.Now`
is the local time Silverdash works out from the console's settings itself. With daylight saving turned off in
settings, `GetTimeZoneInformation` answers without it at once (July +2:00), so after `TimeZoneInfo.ClearCachedData()`
the runtime follows a change without a restart; newlib's `TZ` is read only at start-up.

## Sockets: how many, and their buffers (2026-12-11)

**How many.** XAM gives a title 32 stream sockets and 8 datagram sockets unless `XNetStartup` asks for more (xsdk's
docs/HARDWARE.md, milestone 56). That's for everything at once: HttpClient's pooled connections, a listener and each
connection it takes, a player's, a debug channel's. A closed socket stays held for a while. Silverdash, relaying an
HLS stream to its player through a local server, ran out in a few seconds: `Socket`'s constructor threw
`SocketException (105): No buffer space available` (WSAENOBUFS), for every new socket in the app, minutes later too.
The host now asks for 128 stream and 32 datagram sockets (`tests/host.c`, `xsdk_network_limits`; `-DHOST_STREAM_SOCKETS`
and `-DHOST_DATAGRAM_SOCKETS` change them). XAM takes up to 232 of each. On the devkit, `tests/Sockets.cs`'s "more
sockets than XAM's 32" opened 100 stream and 24 datagram sockets at once.

**Their buffers.** The receive buffer is the TCP window, and a download can't go faster than one window per round
trip. XAM's default is 16 KB; `XNetStartup` takes up to 63 KB, and `SO_RCVBUF` on one socket up to 255 KB (261,120
bytes). The host now asks for 63 KB (`-DHOST_RECEIVE_KB`); send buffers stay XAM's. On the devkit, 10 MB over plain
HTTP from a server 15 ms away (`Sockets.cs` with the URL as its argument; the PC got the file at 35 MB/s):

| Receive buffer | Bare socket, blocking 64 KB reads | The same, `ReceiveAsync` | HttpClient (`ReadAsStringAsync`) |
|---|---|---|---|
| 16 KB, XAM's | 1.15-1.18 MB/s | | |
| 63 KB, the host's | 4.23-4.34 MB/s | 3.03 MB/s | 2.8-2.9 MB/s |
| 255 KB, `SO_RCVBUF` | 10.3-10.4 MB/s, the 100 Mbit/s link | 10.25 MB/s | |

A 1 KB file took the same 0.03-0.04 s with every buffer, blocking or async.

So for a far host the window is what limits a download: an app that reads a big file from a far host should ask
for 255 KB on that socket. Not on a connection whose data the app passes on to another socket, though. Silverdash's
relay, which fetches HLS segments and sends them on to the player over loopback, stalled with 255 KB on its
connections: a segment went through for a second, then the relay's send to the player failed after 21 s (10060, XAM
giving up on data never acknowledged; nothing set a send timeout) and the picture froze. The player was waiting for
data the whole time, its socket empty (`FIONREAD` 0). Mux's test stream froze each of three times with 255 KB and
played each of three times with the title's 63 KB. XAM keeps every segment a title hasn't read yet in one pool of
about 270 KB for all the title's sockets, loopback ones too, and drops what finds no room (xsdk's docs/HARDWARE.md,
"XAM's network memory", has xsdk's probe of it): the upstream data the relay hadn't read filled it, so the loopback
segments to the player were dropped, retransmits too, while the relay, stuck in its send, never read upstream to free
it. A loopback transfer alone never stalled: 32 MB, blocking or polled, with 63 or
255 KB, readers fast or pausing, at 4-20 MB/s. With 255 KB on the player's own side of the loopback connection instead,
the player never opened the stream, likely the same stall (the ADK's `native/media/adk_media.c` leaves loopback URLs
at the title's buffer). No memory was seen taken up
front for the larger buffers: the title's committed memory (XBDM `walkmem`) at Silverdash's home was 162 MB with
63 KB buffers and 168 MB with 16 KB, within the GC's own swing.

**Loopback and listening.** XAM won't bind 127.0.0.1 (`EADDRNOTAVAIL`), but a listener on 0.0.0.0 takes connections
to 127.0.0.1, so `Sockets.cs` now listens on 0.0.0.0 and connects to 127.0.0.1; before, every check but name lookup
failed on the console, having passed only in Xenia. Still failing there: `Dns.GetHostAddresses("localhost")`
(SocketException 11003, no such host). XAM also keeps a shorter accept queue than the 64 asked for: 40 connections at
once failed, some with an errno System.Native doesn't name (0xFFFDFFFE), and 20 took 17 s, as if connects past the
queue were tried again. The check now makes 20.

### Past 255 KB on one socket (2026-12-12)

`SO_RCVBUF` asked for 256 KB, 512 KB, 1 MB or 16 MB reads 261120. XAM keeps the most a socket may ask for as one byte
of KB per caller, beside the default buffers, so 255 KB is as far as its settings go. It applies it twice: when the
option is set and again when a connection with window scaling opens. Its socket holds the size in 24 bits and derives
the window scale from it, so the TCP side would take up to 16 MB. Without window scaling it cuts the buffer to 63 KB,
as the 16-bit window field needs.

Both places multiply that byte by 1024. Written to multiply by 4096 with the debugger (in RAM, on the devkit's XAM, after
a reboot and before the title opens a socket: a reboot loads XAM afresh, `magicboot` keeps it), `SO_RCVBUF` read
1044480 and downloads from a server 170 ms away (4 MB to 16 MB of a file, `Sockets.cs`'s far URLs) went:

| Receive buffer | One socket | Timed out |
|---|---|---|
| 255 KB | 1.13-1.41 MB/s | 0 of 8 |
| 1020 KB | 2.66, 3.43, 4.10, 4.11 MB/s | 2 of 6 (3 of 12 with a server 99 ms away) |

A larger window goes past the cap and about triples a far download, but some connections stalled until the 30 s
receive timeout, so it isn't something to ship. A server 99 ms away stayed at 0.6-2 MB/s a connection whatever the
window. A socket with 1020 KB that wasn't read for 8 s still got its 4 MB whole, and XBDM and another socket kept
working meanwhile.

What does go faster without touching XAM is several connections at once, each with 255 KB, each reading a range of the
file (`Range:`):

| Server | 1 socket | 2 | 4 | 8 |
|---|---|---|---|---|
| 99 ms away | 0.58 MB/s | 1.08 | 1.97 | 3.19 |
| 170 ms away | 0.93-1.01 MB/s | 0.75-1.66 | 1.40-2.44 | 1.90 |

Eight at once later failed with connection timeouts in two runs out of three.

### Several sockets whose readers fall behind (2026-12-12)

Those parallel downloads read as fast as they could. With readers that pause after each read, as one writing to a slow
disk would, large buffers on several sockets break: XAM's pool for data received and not read fills, segments and
the acknowledgements meant for them are dropped, and the connections are reset (`Connection reset by peer`; which
side sent the reset wasn't captured). Silverdash's `net.download` (a 64 MB file from a server on the LAN, 20 ms after
each read unless said, for up to a minute):

| Downloads | Receive buffer each | Result |
|---|---|---|
| 8 | 63 KB, the host's | all kept their readers' pace to the end of the minute; none stalled |
| 4 | 128 KB | all finished; with 60 ms pauses two of four starved, 0.04 MB/s against 1 MB/s |
| 8 | 128 KB | all reset within 20 s, 1.4 MB read each |
| 4 | 255 KB | all reset within 19 s, 0.3 MB read each |
| 4 | one 128 or 255 KB, three 63 KB | none stalled or reset; all kept their readers' pace |
| 4 | 255 KB, no pauses | all finished, 11.3 MB/s together, the link |

So a larger buffer is for one socket at a time, read steadily; everything else keeps the host's 63 KB. The parallel
range downloads above are safe only while each reader keeps up.

### The event port's wake (2026-12-12)

With 63 KB, one HttpClient download from the LAN read 3.2 MB/s (twice), where XAM's `recv` called in a loop read
11.3, the link; with 255 KB both read 11.3. The event port polled in 5 ms slices, and a socket watched again after
`EAGAIN` waited for the slice under way to end before its next poll took it in, while at 63 KB a window drains in
about 5.6 ms. Each port now has a datagram socket on 0.0.0.0 that every poll includes; watching a socket again sends
it a byte on 127.0.0.1 while the port's thread is polling, which ends the poll at once (`pal_networking_xsdk.c`,
"Waking"). Slices remain for a port whose wake socket can't be made or doesn't hear itself, which System.Native
reports on stderr once. Silverdash's `net.download` and `net.get`, a 64 MB file from the LAN, 63 KB buffers:

| Reads | Before | With the wake |
|---|---|---|
| One HttpClient download | 3.24, 3.19 MB/s | 9.48, 10.9, 6.71 MB/s |
| Four HttpClient downloads, no pauses | 9.36 MB/s together | 11.3 together, 2.83 to 2.85 each |
| Eight HttpClient downloads, 20 ms after each read | kept their readers' pace (0.83 MB/s each) for the minute | the same; longest wait 37 ms |
| One blocking `Socket.Receive` loop | 6.19 (one run) | 11.25, 11.27, 11.31 |
| Two blocking `Socket.Receive` loops | | 5.72 and 5.66 |
| The same over XAM's `recv` called directly | 11.3 one (the FTP receive) | 11.23 one; 5.67 and 5.67 two |

A blocking `Socket` (connected with `Connect`, never used asynchronously) never reaches the event port: its
`Receive` is XAM's `recv` on a blocking handle, so the wake can't have changed it. The one 6.19 run (on the build
before, right after the file was written on the PC) wasn't reproduced. Blocking .NET sockets read as fast as XAM's
`recv` called directly, one or two at a time (reads of 64 KB into a managed array). Silverdash now uses only .NET's
sockets: its media server sent a 64 MB drive file to the PC over a blocking `Socket` at 11.04 MB/s, the link, and
its FTP receive reads 11.3 one upload, 5.65 and 5.66 two.
One HttpClient download varies from run to run, 6.7 to 10.9 MB/s in three; why wasn't looked into.

`tests/Sockets.cs` with the wake: all nine checks pass in Xenia; on the devkit all but name lookup (`localhost`,
failing as before), with "many connections at once" taking 17 s as before (XAM's accept queue, above). Neither run
printed the fallback line, so the wake socket heard itself in both. Slices still apply where a poll can't include it:
past one set's sockets (`PollGroupSockets`) and after a refused set.

## An assembly's name from its file (2026-12-11)

`AssemblyName.GetAssemblyName(path)` threw `IOException: Not supported` on the console for every file. In .NET 10 it
calls System.Reflection.Metadata's `MetadataReader.GetAssemblyName`, which maps the file with `MemoryMappedFile`, and
`PEReader` on a `FileStream` maps any block over 16 KB the same way. Both reach `mmap` with a file, and xsdk's `mmap`
maps anonymous memory only, refusing a file with `ENOTSUP`. Both now fall back to reading when mapping fails with an
`IOException` (`MetadataReader.netstandard.cs`, `StreamMemoryBlockProvider.cs`); a file that can't be read still
throws. `tests/Libraries.cs` checks `GetAssemblyName` on System.Linq.dll (over 16 KB), which passes on the devkit, and
Silverdash's plugins load through it. Other `MemoryMappedFile` users still fail on the console.

## Native calls (2026-12-12)

`tests/NativeCalls.cs` times what the runtime's calls into native code cost: P/Invoke itself, the clocks,
randomness, memory, threads' waits and wakes, files and directories, and sockets over loopback. Each line is one
call's time, averaged over about 200 ms. With the arguments `pinvoke <seconds>` or `files <seconds>` it only loops
P/Invokes or directory listings, for `xbdm_profile.py` to sample. The devkit, JIT host, before and after the changes
below (the whole table is in the run's `default.log`):

| | before | after |
|---|---|---|
| a P/Invoke (`SystemNative_GetPid`) | 1439 ns | 747 ns |
| the same, `[SuppressGCTransition]` | 192 ns | 153 ns |
| `NativeMemory.Alloc` and `Free`, 64 B | 3588 ns | 2106 ns |
| `Guid.NewGuid` | 2129 ns | 1413 ns |
| `Environment.CurrentManagedThreadId` | 181 ns | 109 ns |
| `Socket.Poll(0)` | 7417 ns | 6318 ns |
| `RandomAccess.Read`, 1 byte | 16.0 us | 14.1 us |
| `Directory.GetFiles`, 100 files | 1.75 ms | 1.57 ms |
| `Array.Copy`, 64 KB of bytes | 46.2 us | 13.7 us |
| `Span<byte>.Fill`, 64 KB | 214.5 us | 12.1 us |

Silverdash on the devkit (AOT), the same session: the warm shelves' `ui.scroll 40` each way 20.2 against 19.6 ms a
frame (games) and 19.6 against 19.2 (apps); `ui.textbench` 0.561 against 0.525 ms a layout, 0.722 against 0.667 a
label. Mono's regression files (xenia), `tests/Abi.cs` and `tests/Gc.cs` (xenia and the devkit) and `tests/Sockets.cs`
pass as before.

### The P/Invoke transition

Every P/Invoke without `[SuppressGCTransition]` enters a GC-safe region and leaves it, 1.25 us of the 1.44 on the
devkit. A profile of a loop of them had three parts of about the same size, each now cut:
- **The thread state's atomics.** Each transition loaded the state with `mono_atomic_load_i32`, a fetch-and-add of 0
  behind a `hwsync`, then changed it with GCC's `__sync` CAS, another `hwsync`. The load is now an acquire load and
  the CAS acquire-release (`lwsync`, `lwarx`/`stwcx.`, `isync`; `mono-threads-state-machine.c`). All the state's
  writers change it by CAS, so coherence orders them. Do-blocking and done-blocking first try a CAS from the usual
  state, without the load: that load waited on the L2 each time, the line having left the L1 after the CAS of the
  transition before.
- **Thread-local storage.** Mono reads its TLS keys (the thread's info, its LMF, its domain) through
  `pthread_getspecific`, and errno through newlib's `__getreent`. xsdk's called the kernel's `KeTlsGetValue` through
  its import. The kernel (2.0.17559) reads the PCR's first word, at r13, and the word `key + 1` below it. xsdk now does
  the same inline (`pthread_getspecific`, and `__getreent` without a frame in its usual case), and so does Mono's
  `mono_native_tls_get_value` on xsdk (`mono-tls.h`): the small functions that read a key need no call, and so no
  frame. On Xenon, a return address saved and loaded again a few instructions later is a load from a store still on
  its way to the cache, which stalls (a load-hit-store). Xenia keeps a thread's slots the same way. The errno saved and
  restored around the exit is looked up once (`MONO_DEFINE_LAST_ERROR_RESTORE_POINT`, `mono-threads.h`).
- **The stack copy.** The entry copies the stack from the wrapper's frame down, with r14-r31, for the GC to scan
  (`copy_stack_data_internal`). The registers went onto the stack with `std` and were read back by `memcpy` a word at
  a time, each word a load-hit-store. They now go straight into the copy, and the frames are copied 64 bits at a time,
  four loads before their stores.

What's left, about 0.6 us over a call without the transition, still has the two `lwarx`/`stwcx.` pairs and the copy of a few hundred bytes of stack.

### Memory: Array.Copy, Span.Fill and initblk

`Array.Copy` between arrays without references copied with `mono_gc_memmove_atomic`, a volatile loop of 4-byte words
that keeps references whole; on xsdk it now uses `memmove`, as `Buffer.Memmove` already did (`icall.c`).
`Span<byte>.Fill` stored a byte at a time: its vectorized path needs `Vector.IsHardwareAccelerated`, which Mono on
PowerPC doesn't have. Without vectors, a byte fill of 32 or more now goes through `Unsafe.InitBlockUnaligned`
(`SpanHelpers.T.cs`). Mono compiles an `initblk` of unknown or large size into a call to `String.memset`, a managed
loop of word stores, about 42 cycles a store on the console. From 32 bytes it now calls the C library's `memset`
through a new icall, `Buffer.MemsetInternal` (`String.Mono.cs`). The zeroed `stackalloc` in .NET's directory
enumeration comes there: a profile of `Directory.GetFiles` had `String.memset` in 14% of its samples.

### What the native side doesn't decide

- **Files.** `File.Exists` is 43 us, `new FileInfo(path).Length` 47 us, almost all `NtQueryFullAttributesFile` in the
  kernel. A directory listing spends about half its time in the kernel too. Asking for 4 KB of entries a query
  instead of room for one full-length name changed nothing, so it isn't the number of queries.
- **Writes.** 4 KB `FileStream` writes to a new file run at 21 MB/s, about 185 us a write, against 70 MB/s for 1 MB
  writes; P/Invoke is a microsecond of that.
- **Searching.** `Span<byte>.IndexOf` over 64 KB is 270 us, `string.IndexOf(char)` 17 ns a character: CoreLib's
  search without `Vector128` acceleration, which Mono's PowerPC backend doesn't provide.
- **Threads.** A wake from another thread costs 5.3 us with `SemaphoreSlim` and 30 us with `AutoResetEvent`, a
  thread pool round trip 16-19 us. Runs with two or more threads varied by up to half between runs of the same build.
- **Loopback sockets.** XAM's loopback costs about 25 us a send or a receive. An async round trip over loopback, 0.3
  to 0.6 ms, varied the most between runs.

## The PowerPC backend's code (2026-12-12)

`tests/Codegen.cs` times kernels of typical managed code: double and float loops, struct math as Avalonia's layout
does it, 16-bit loads, division by constants, 64-bit arithmetic, array, list and span walks, virtual and interface
calls, and a throw through frames that keep doubles in registers. Each prints a checksum, which must not change
between builds. With `dump` as its first argument it runs each kernel once, for `env:XSDK_JIT_DUMP=Codegen:` (the
JIT's code, CONSOLE.md "The JIT's machine code"). The devkit, JIT host, the runtime before and after the changes
below (same session, every checksum the same):

| kernel | before | after |
|---|---|---|
| Mandelbrot | 6975 us | 4515 us |
| DoubleSum | 186.8 us | 46.1 us |
| FloatSum | 225.1 us | 44.5 us |
| RectMath | 1399 us | 827 us |
| IntToDouble | 206.3 us | 122.9 us |
| ShortSum | 115.6 us | 93.6 us |
| DivideByConstants | 552.6 us | 145.1 us |
| VirtualCalls | 17.5 us | 11.7 us |
| ArrayWalk | 96.3 us | 90.8 us |
| FpUnwind | 152 us | 162 us |
| FpIntBank | 268.5 us | 157.2 us |

The other kernels (multiplication by constants, 64-bit arithmetic, list, span and pointer walks, interface calls,
branches) were within 2% (StringHash 8%). Silverdash's dashboard (AOT, devkit, three runs against one before) scrolls
its shelves as before, 19.5-20.0 and 18.8-19.6 ms a frame (games, apps) from 19.6 and 19.2: its frames wait on the
render thread. Its UI thread took 4.96-5.11 ms a frame in games (from 5.34) and 4.45-4.63 in apps (from 4.60); its
text layout bench, 0.53-0.56 ms a layout from 0.53, is within its spread from run to run.

### Floating-point locals in registers

Mono's global register allocator took integer variables only (`mono_arch_get_global_int_regs`). Every double or
float local was stored at each definition and loaded at each use, and on Xenon a load soon after its store stalls
(load-hit-store): Mandelbrot's loop stored `zr` and `zi` each iteration and loaded each twice. On xsdk, locals of type
`double`, and `float` when floats stay single (`MONO_OPT_FLOAT32`, the default), now take f14-f31 through the same
linear scan (`mono_arch_get_allocatable_fp_vars`, `MONO_ARCH_HAVE_GLOBAL_FP_REGS`). Arguments and methods with an LMF
keep the old way. The prolog saves the registers used below the GPRs' save area, the epilog and tail calls restore
them, and the unwind info records them (the unwinder's numbers 33-50, `MONO_PPC_UNWIND_FREG`), so an exception
thrown through a frame restores the f14-f31 it saved: `FpUnwind` checks that.

Three things then put an `fmr` in front of most uses, and an `fmr` has a floating-point op's latency on Xenon, in
the chain: local copy propagation skipped float moves (an x87 and amd64 concern), reverse copy propagation (`sum +=
v` into one `fadd`) skipped them too, and the local allocator gave every float op dest == sreg1, x86's two-operand
form (`MONO_ARCH_FP_OP_IS_THREE_ADDRESS`, mini-codegen.c). Each is now off for xsdk. Copy propagation also skipped a
copy of a variable just defined (`v = a [i]; s += v * v`), to leave it to reverse copy propagation, which never folds
a move into a variable.

Local copy and constant propagation runs again after `mono_spill_global_vars` when a local stayed on the stack (its
address taken, say) and always in an AOT compile. Locals given registers are hard registers in the IR by then, and the
pass's table of definitions (`defs []`) is indexed by register number alone: f27 and r27 share a slot. With FP locals
in f14-f31 and float moves propagated, `f27 <- fmove f20` was taken as the definition of r27 for an integer use after
it, which then read another register. Silverdash's dashboard crashed with it on the devkit, an ARGB colour stored over
JIT code (an illegal instruction after a call); turning the float move propagation off avoided it. The pass now skips a
hard register's definition from the other bank. `Codegen.cs`'s `FpIntBank` has integer and double locals sharing
numbers, double copies followed by integer uses, and a local whose address is taken: without the check its checksum is
wrong (54696694.55 for -16822309.45). The regression tests never had that combination.

`DivCheck.cs` compares the quotients and remainders below with division by a value the JIT can't see: 95 signed
divisors (9 of them negative) and the 86 positive ones unsigned too, 2036 dividends each. It runs on the devkit; xenia
stops on its long `Main` ("Overflowed stackpoints"). `FpUnwind` throws through JIT frames that save f28-f31 while its
caller keeps doubles in f27-f31; an exception through AOT-compiled frames that save FPRs is not tested on its own
(Silverdash's AOT images run with them).

### Smaller ones

- **Division by a constant** went through `OP_BIGMUL`, whose 64-bit product's halves were stored and loaded back
  (a load-hit-store), with a `mullw` for the unused low word, and `x % c` stayed a `divw` (about 40 cycles) with
  overflow checks. The quotient is now `mulhw`/`mulhwu` and shifts (`OP_PPC_MULHW`), and `x % c` is `x - (x / c) *
  c` on it.
- **`lha`** is microcoded on Xenon (about 20 cycles); 16-bit signed loads are `lhz` and `extsh`.
- **`int` to `double`** built the double from two word stores and a constant, then `fsub`; Xenon has `fcfid`
  (`PPC_ISA_64` set on xsdk), and the integer goes out in one doubleword store.
- **A null check repeated** right after the same one (inlined members each checking one reference) is dropped by
  the peephole pass.

### What's left

- **Loop-invariant floating-point constants** are loaded from memory at each use (`lis`, `ori`, `lfd`); Mono's JIT
  has no loop-invariant code motion.
- **Structs** of doubles (Avalonia's `Rect`, `Point`, `Size`) stay in memory: only LLVM splits them into scalars.
  RectMath's remaining time is mostly their copies.
- **A safepoint poll** on each loop's back edge loads a global flag (five instructions).
- **64-bit arithmetic** is done in register pairs as on any 32-bit PowerPC, though Xenon's registers are 64 bits
  wide.

## Drives and listings (2026-12-21)

On a PC, .NET opens a drive's root, gives `DriveInfo` its free space and file system, and lists a folder's files with
their sizes and times. On the console it did none of these, so Silverdash used the kernel's file calls instead:
- **A drive's root** such as `/Device/Harddisk0/Partition1` didn't open: the kernel opens a drive's root as a folder
  only with a closing backslash. xsdk now adds it (its docs/HARDWARE.md, "Drive roots and listings").
- **`DriveInfo`** came from the WASI build's `pal_mount_wasi.c`, which has no drives. `pal_mount_xsdk.c` lists the
  xsdk drives `/hdd:/`, `/usb0:/` to `/usb2:/`, `/mu0:/`, `/mu1:/` and `/dvd:/` that answer `statvfs`, with
  `xsdk_file_system_name`'s name in lower case. `GetDriveType` takes `fatx` (the hard disk and the system cache) as
  Fixed and `fatw` (a FAT32 USB drive) as Removable. A disc's and a memory unit's names aren't known yet: none was in.
- **A listing** asked `stat` again for each entry's size and times, where the Windows build uses what the listing
  gives. Under `TARGET_XSDK` `SystemNative_ReadDir` fills `DirectoryEntry.Status` from `xsdk_readdir_stat`, and
  `FileSystemEntry` starts its `FileStatus` from it, as on Windows. FATX's listings give the time a file was written
  for the time it was read, so `LastAccessTime` asks `stat`.

`tests/Drives.cs` on the devkit, a USB stick in, no disc or memory unit:

| Check | Result |
|---|---|
| `DriveInfo.GetDrives` | `/hdd:/` fatx, Fixed, 1.34 of 1.99 TB free; `/usb0:/` fatw, Removable, 2.75 of 7.96 GB free |
| a drive that isn't there | `DriveNotFoundException` |
| a listed file, grown, then `Refresh` | the listing's 10 bytes, then 20 |
| the hard disk's root, 25 entries | 29.0 ms with sizes, the first time; `FileInfo` one by one agrees on everything |
| the same, warm | 3.7 ms with sizes from the listing; 21.4 ms with a `FileInfo` for each file |
| `/Device/Mass0`, 4 entries; `/System??/SysCache0:`, 5 | agree; the smallest file of each reads whole |
| `/Device/Harddisk0/SystemAuxPartition`, 1 folder | agrees |

## Collections listed, and who fills the large object space (2026-12-23)

Three aids in `host.c`, off unless asked for, that found why Silverdash's first scroll of a shelf ran at 29 ms a frame
instead of 19 (Silverdash's AVALONIA.md, "A third round"):

- **`env:XSDK_GC_LOG=1`** in app.txt lists the run's collections (the last 256) as the app returns from `Main`, from a
  history the collector keeps (`mono_gc_collection_history`, sgen-gc.c): when, the generation (0 the nursery, 1
  everything, 2 a concurrent collection being finished), what asked for it, how long the title was stopped, and the
  heap and its large objects after it. A collection of everything also names the large objects allocated since the
  one before, by class and size, the most bytes first (`sgen_los_describe_recent`, sgen-los.c). It then lists what
  the runtime holds from the system by use (`mono_mem_account_bytes`) and the C heap.

  ```
  host: collection 14 at +5855 ms (19:22:31.206): generation 1, LOS overflow, 36.1 ms, heap 44554 KB, large objects 16008 KB
  host: collection 14's large objects: 265 x Byte[] of 65552, 8 x Byte[] of 16400, 2 x Int32[] of 16400
  host: memory: 8192 KB for the runtime's SGen card table
  host: memory: C heap 25888 KB, 88 KB of it free, and 20456 KB in 20 blocks mapped apart
  ```

- **`env:XSDK_ALLOC_TRACE=<bytes>`** counts, by the six managed frames above it, every array allocated with that
  size (the object's, as the list above gives it: 65552 for a `byte[65536]`), and lists the stacks with the
  collections (`mono_xsdk_trace_alloc_size`, sgen-mono.c). The first three frames are the allocator's wrappers.

  ```
  host: 1154 arrays from ... System.GC:AllocateUninitializedArray<byte> (int,bool) < System.IO.Strategies.BufferedFileStreamStrategy:<EnsureBufferAllocated>g__AllocateBuffer|69_0 () < ...
  ```

- **`xsdk_host_memory`** (`[DllImport("__Internal")] static extern int xsdk_host_memory(long[] values, int count)`)
  gives an app the C heap's size, bytes in use and bytes free, the collector's heap and its bytes in use, and the
  bytes of the C heap's blocks of 256 KB and more, which xsdk's `malloc` maps apart.

What they showed. An object of 8 000 bytes or more is a large object: it is never moved, and it is only freed by a
collection of everything. Such a collection starts when the large objects allocated since the last one pass an
allowance (a third of the heap, at least four nurseries: 16 MB), and stops the title twice, to start and to finish,
15-40 ms each time on Silverdash's 35-45 MB heap. A `FileStream` opened with a 64 KB buffer allocates that buffer
anew for each file, so code that opens a file for each of many small reads fills the allowance fast: 280 buffers,
18 MB, every 0.4 s of that scroll. Buffers borrowed from `ArrayPool<byte>.Shared` and given back don't.

What the title's memory was in, with Silverdash at its hub (of 87 MB the kernel counts as the title's virtual pages):
the C heap 26 MB, with next to nothing free in it, and 20 MB more in 20 blocks mapped apart; the collector's heap
28 MB (nursery 4, large objects 7, the rest 17); and the collector's card table, 8 MB: a byte for each 512 bytes of
the whole 4 GB of addresses, all of it committed, since the console has no pages that appear when touched. A table
for only the addresses a title can have data at would be a little over half that; not done, since compiled code
marks cards for any address it stores a reference to, a stack's and a static's too, and a wrong guess is a crash.

Tried and left out: `GC.AddMemoryPressure`'s budget of 4 MB raised to 64 MB (the collections weren't its), and a
nursery of 1 or 2 MB (its collections stop the title 7-10 or 12-20 ms instead of 20-35, but come 4 or 2 times as
often and promote more: the first scroll was slower, 24 ms a frame against 19).

## Who holds the C heap (2026-12-24)

The C heap was sized in the round before (25 MB and 20 MB more in large blocks, with Silverdash at its hub) but not
attributed. Three more aids, all off unless asked for:

- **A host linked with `ALLOC_OWNERS=1`** (`link_check.sh`; `tests/alloc_owners.c`) has `malloc`, `calloc`,
  `realloc`, `memalign`, `aligned_alloc`, `posix_memalign` and `free` pass through a counter (`-Wl,--wrap`), which
  charges each block to the calls it was asked from, eight return addresses up the stack's back chain.
  `xsdk_host_alloc_owners` (`[DllImport("__Internal")] static extern int xsdk_host_alloc_owners()`) writes them to
  `game:\alloc-owners.txt`, a line an owner: live bytes, live blocks, the most it held, and the blocks and KB it ever
  asked for. `alloc_owners.py OWNERS link_check.map [nm -n output]` names them and sums them by library; `--churn`
  sorts by the bytes ever asked for instead. It costs 20 MB and a stack walk a block (a start is 1.5 s slower), so no
  other host has it, and `xsdk_host_alloc_owners` returns -1 there. Blocks the C library asks for itself (a `FILE`'s
  buffer) aren't counted.
- **`xsdk_host_large_objects(byte[] text, int size, int reset)`** gives the large objects allocated since the last
  reset, a line a class with its count and bytes: what to look at between two points of a session (before and after a
  scroll) rather than at a collection.
- **`env:XSDK_LOAD_TRACE=1`** prints each assembly's load with the managed calls it came from ("no managed code" for
  the host's own loads and the resolve-ahead thread's).

What they showed, Silverdash at its hub (44.1 MB live in 91 500 blocks):

| | live |
|---|---|
| the assemblies' files, read whole (`mono_xsdk_file_map`): 53 of them | 21.9 MB |
| the runtime's data about classes and methods (mempools, hash tables, vtables) | 18.8 MB |
| of which interface offsets and bitmaps (`mono_class_setup_interface_offsets_internal`) | 3.8 MB |
| of which generic instances made | 1.9 MB |
| of which the AOT images' tables (`load_aot_module`, `find_aot_method_in_amodule`) | 2.7 MB |
| Skia | 2.6 MB |
| vulkan4xenon | 0.6 MB |
| everything else (xsdk, HarfBuzz, System.Native, the host) | 0.1 MB |

After a tour of the app's pages Skia holds 14.6 MB and the runtime 43.3 MB, of 59.8 MB.

So the 20 MB "in large blocks" is the assemblies: a file can't be mapped on the console, so an assembly is read into
a block of its size and stays there, CoreLib's 4.9 MB first. Nothing in a package is trimmed (an app's plug-ins may
call anything), so the files are their full size.

**Tried: assemblies loaded at their first use, and left out.** An AOT image's load loads every assembly the image
refers to (`load_aot_module`), only to compare its MVID with the one the image was compiled against, and Silverdash's
image refers to SharpCompress (2.5 MB), System.Private.Xml (3.1 MB), System.Security.Cryptography (1.0 MB) and others
it doesn't use at its hub. Mono has an option that skips this (`--aot-lazy-assembly-load`); with it, a check of the
MVID read from the file's headers (five short reads) in place of the load, and the resolve-ahead thread kept from
loading through `load_image`, the hub had 50-51 assemblies loaded instead of 53, no more memory free, and a start
0.1 s slower. The same assemblies load anyway: a class's fields and a method's signature name their types by type
reference, and resolving one loads its assembly, on the app's thread as it sets a class up and on the resolve-ahead
thread as it decodes a method's patches. Refusing those loads on the thread would leave classes marked as failed for
good. Taken out again; what remains to try is trimming the IL the images make unreachable, which no tool does for a
profile-only image.

The churn, over a start and a tour of the pages (`--churn`): Skia's draw operations, about 580 MB of `operator new`
asked for and freed frame by frame (`drawGlyphRunList`, `OpsTask::addDrawOp`, `TextureOp::Make`, 35 MB the largest
single owner); `mono_metadata_type_dup_with_cmods`, 176 MB a kilobyte at a time as generic types are inflated; and
the mempools a method's patches are decoded into as it is initialised, 50 MB in 6 500 blocks. None of it holds
memory, and none was changed.

The map and the `nm` listing given to `alloc_owners.py` must be those of the very link that made the host: one from
another link of the same sources names the owners wrongly without saying so.

**The JIT pool** of an ADK app is 8 MB of its image. Silverdash uses 0.6-0.7 MB of it by its hub, 1.0-1.3 MB after a
tour of its pages, and 1.5-1.9 MB after the tour and its six test suites (61 runs' `JIT pool` lines). No plug-in was installed in any
of them. A 4 MB pool would free 4 MB and leave 2.1 MB over the most ever used. Silverdash compiles a plug-in's image
on the console at its first use, so a plug-in's code comes out of the pool only when that leaves no image, and how
much one takes then wasn't measured; a full pool ends the app, so it was left at 8.

**A host function that takes a runtime lock** must not do it as the P/Invoke it is. `xsdk_host_memory` (the round
before) calls `mono_gc_get_used_size`, which takes the collector's lock; a thread inside a P/Invoke is in the
runtime's blocking state, and waiting for a runtime lock from there is a transition the runtime refuses: the app
ended with `mono_coop_mutex_lock Cannot transition thread ... from STARTING with DO_BLOCKING` (the state's name is
printed wrong; it is BLOCKING) and status 134, whenever the lock happened to be held, which a collection or another
thread's allocation does. One long session's exit record shows it, another ended the same way without one being kept (of four that
round), and it comes at once with the call in a loop from two connections while a third scrolls. The function now enters the runtime's own state around the two calls
(`mono_threads_enter_gc_unsafe_region`), and 800 such calls beside scrolls and collections end with status 0.

## A start, step by step (2026-12-24)

`env:XSDK_START_TRACE=1` in `app.txt` makes a start account for itself. Off, it is a flag's test at each place
below and two additions a file read: Silverdash's first frame came 3.05–3.08 s after `main` with it built in and
off, against 3.02–3.05 s for the build before in another session, so within 30 ms, and not compared within one
session. On, it costs about 70 ms of a 4 s start, most of it the lines written. The runtime is built without the
interpreter (`build.sh`, `DISABLE_INTERPRETER`), so the JIT is all a start has besides the images.

- **The host's steps** (`tests/host.c`), each with the tick it ended at: the image loader started, `splash.raw` read,
  the GPU opened for the splash, the splash shown, `app.txt` read, the wait for the images begun, each image's load
  in milliseconds, how many reads the host made before the trace began, the runtime started. They are printed at
  .NET's start, as `app.txt`, which carries the switch, is read after the first of them.
- **Counters** (`mono_xsdk_start_count` in `metadata/sgen-mono.c`), kept for the main thread and for all the others:
  methods through the JIT (`mini.c`), compiled methods' first calls with their patches resolved (`init_method_ext` in
  `aot-runtime.c`), file reads, and opens, stats and directory listings (the host wraps xsdk's `read`, `pread`,
  `open`, `stat` and `opendir`: `link_check.sh`'s `--wrap`), assemblies loaded. Each is a count, 100 ns ticks and
  bytes. `xsdk_host_start_counters(long[] values, int count)` gives the thirty, then the collections so far and their
  microseconds, the JIT pool's bytes in use and the caller's hardware thread; Xbox360ADK's `XboxApp.Mark` puts them
  on every `startup:` line of a traced start. The times are inclusive: a first call's time holds the class loading it
  sets off and any file that reads, so the columns don't add up to the start. Reads and opens are leaf times.
- **The JIT's methods by name**, the first 400, with each one's microseconds and bytes (`start: jit ...`): what the
  images lack.
- **The files**: every open, stat and listing with its path, tick, duration and thread, and the reads made through
  it. `xsdk_host_start_counters(null, -1)` writes them to `start-files.txt` beside `default.xex` and ends the list
  (8 192 entries; the kit calls it when its splash has faded).

Two things about the host's own part came out of it, on Silverdash (22 images, 13.9 MB):

- **`splash.raw` was 3 607 reads.** `fread` through the C library's 1 KB buffer, 450 ms for 3.7 MB, where a whole
  assembly of 4.9 MB is five reads and 36 ms. The stream is unbuffered now and the pixels one read: 40 ms, and the
  splash is on screen 0.16 s after `main` instead of 0.59 s. Small reads are dear here, 0.03–0.12 ms each: read
  whole files.
- **The images are what `main` waits for.** With the splash quick, the main thread is idle for 0.44 s of the 0.59 s
  the 22 `XexLoadImage` calls take on their thread (7 ms for a small image, 118 ms for a 3.4 MB one). The runtime
  could start in that time, CoreLib's image first: done since, each assembly waiting for its own image (the next
  section).

`xbdm_profile.py sample` has `--interval` now: taken back to back, samples hold the thread for most of the time and
a start took four times as long; at 12 ms apart it's a quarter slower, which a profile can live with.

## The runtime starts while the images load (2026-12-24)

The second point above is done. `main` no longer waits for the images: the loader thread starts, the splash goes up,
and .NET starts at once. An assembly waits for its own image, and only for that.

- **The wait.** `load_aot_module` (`mini/aot-runtime.c`) calls the host's `mono_xsdk_aot_image_wait(name)` (a weak
  symbol: a host without it has every image in before the runtime starts, as before) ahead of its look in
  `static_aot_modules`. The host (`tests/host.c`) returns once that assembly's image is loaded or has failed, or at
  once for an assembly `ni.txt` doesn't list. An image that fails leaves its assembly to the JIT, as it always did,
  and `xsdk_host_ni_missing` waits for the loader to finish before it answers.
- **The order.** Two loader threads, on hardware threads 2 and 5 (3 and 5 at first: "After a review" below), each pick the next image by who waits: the image the main
  thread is waiting for, then CoreLib's, then the app's own assembly's (the first line of `app.txt`), then one
  another thread waits for, then `ni.txt`'s order.
- **The table's lock.** An image's `DllMain` registers it (`mono_aot_register_module`) while the runtime looks
  assemblies up, so the hash table has a spin lock of its own now; it was written only before the runtime started.
- **What it gave**, Silverdash on the devkit, 1080p, untraced, `main` to the splash released, with one loader
  thread: 3.78–3.88 s (six starts) to 3.68–3.80 s (four), about 0.1 s. Traced, the main thread waited 153 ms for images where it had waited
  437 ms, and "Main entered" came at 825 ms instead of 921 ms.
- **Why not more.** The main thread still needs nearly every image before `Main`: an image's load resolves the
  assemblies it references, and each of those waits for its own image. The 22 loads took 756 ms beside a running
  runtime against 590 ms alone, as both read the drive and the runtime's start takes CPU the loader's page hashing
  wants.
- **Two loader threads rather than one**: the kernel does load two images at once, if not twice as fast. The 23
  images of the day's last build were in after 691 ms against 730–767 ms, the main thread waited 104 ms against
  198–224 ms, and the splash was released at 3.24–3.33 s against 3.25–3.43 s, eight starts of each taken in turn in
  two folders (means 3.30 s and 3.35 s). A first try, one start before the loader had its order, had shown
  nothing. `NI_LOADERS=1` to `link_check.sh` links a host with one.
- **One thread reads, the other loads** (2026-12-28). The kernel's loader holds one lock from an image's open to
  its entry point's return, and waits on each read before it checks the pages, so two threads in `XexLoadImage`
  never overlap a read with a check. The second thread now reads each file whole (into `mmap` memory, given back
  after the load, two files held at most) and the first gives it to `XexLoadImageFromMemory` (ordinal 0x19A, found
  with `XexGetProcedureAddress`, not imported). An image the main thread waits for is loaded from its file at once.
  FormApp's 12 images (43.7 MB) on the devkit, three starts each: from the SSD in 1.48 s against 1.51 s (files read
  in 0.6 s, loads 1.2 s; the main thread waited 0.81–0.83 s against 0.95–0.97 s; first frame 5.25–5.27 s against
  5.28–5.29 s after `main`), from a USB drive in 3.94–4.13 s against 4.60–4.64 s (first frame 9.1–9.6 s against
  9.4–9.9 s). LZX-compressed (11.3 MB): SSD 2.15 s (loads 2.0 s), USB 2.87–3.10 s. In xenia the reads are the slow
  part (1.6 s for the 12 against 0.17 s loaded from files). A file `game:\ni-file.txt` keeps to `XexLoadImage` on
  both threads. On the same console's retail firmware (VideoApp's 12 images, started from Silverdash, three starts
  each): every image read ahead and loaded from memory, from the SSD in 1.44–1.63 s against 1.67–1.69 s, from the USB
  drive in 3.75–3.88 s against 4.53–4.54 s.
- **The resolve-ahead thread held back** until every image was in, so that the drive was the loader's: 0.1 s slower
  (3.60–3.70 s against 3.51–3.55 s in the same session). It starts with the runtime, as before.

A traced start prints who waited: `<assembly> waited N ms for its image on the main thread`, and a total for the
main thread and for the others.

### After a review (2026-12-24)

A review of the loader found these, fixed the same day:

- **The registration's lock.** `mono_aot_register_module` looked at `aot_modules` once to take the AOT lock and again
  to release it, and `mono_aot_init` sets it in between when a loader thread registers an image as the runtime
  starts: an unlock of a mutex never locked. It looks once now.
- **An assembly found before its image.** An assembly is in the list of loaded ones before its load hooks run, and
  the AOT hook now waits for the image. A second thread that asked for the same assembly meanwhile (the
  resolve-ahead thread loads the same ones as `main`) got it with no AOT module: its methods would go to the JIT for
  good, and `mono_aot_resolve_ahead` returned 0 for it. `metadata/assembly.c` lists the images whose AOT hook is
  still running, from before the assembly is published until `load_aot_module` returns (the module set and checked
  against the assemblies it was compiled with), and `mono_aot_get_method` and `mono_aot_resolve_ahead` wait for
  that, in GC safe mode, ten seconds at most. A generic instance waits for the images of its type arguments'
  assemblies too, where the compiler may have put it. The resolve-ahead thread doesn't wait while it has others to
  do: an assembly `main` is still loading (the app's own, a quarter second with all it references) is taken up when
  it is there.
  How often it happened: in the builds of the morning 6 starts of 40 resolved 10 850–11 230 methods ahead instead of
  12 150, which reads as one assembly passed by (SkiaSharp's 1 157 methods fit the difference; the untraced logs
  don't name it). The build measured before these fixes did not show it in 25 starts, and none of its 12 traced
  starts had a method of an assembly with an image compiled by the JIT because of it, so the 44 of 44 starts that
  resolved 12 000–12 190 afterwards (12 traced, each assembly's count within a hundred of the same in every one)
  don't prove the fix by themselves. What shows the wait at work: before the resolve-ahead thread learned to take
  other assemblies first, it met the app's assembly in every start while `main` was still in its load hook, waited
  250–285 ms there (eight starts) and then resolved the assembly in full; no wait ran into its ten seconds. The
  race was not forced in a test. Other readers of an image's module (the cached class data, a method looked up by
  token) don't wait: they find no module and take their slow path, as before. A traced start prints `ahead: N of <assembly>` for
  each, and how many lookups waited for another thread's image.
- **The image wait and collections.** The wait in `load_aot_module` was a condition variable's in GC unsafe mode, so
  a collection asked for meanwhile waited for the image too (long from a slow drive). The thread is in GC safe mode
  for the wait. The AOT lock isn't held there; the loader lock can be, which the collector doesn't take. None of
  the fifteen places that hold the AOT lock allocates managed memory: hash tables and bit sets of the C heap, a
  page's protection, counters.
- **Hardware threads.** The first loader ran on hardware thread 3, where xsdk's splash fades in over the first half
  second. It runs on 2 now, the app's render thread's, which is idle until the app's first frame: the images were in
  after 628–653 ms against 651–684 ms, the main thread waited 108–122 ms for its own against 134–171 ms, and the
  splash was released at 3.32–3.39 s against 3.34–3.37 s (means 3.33 s and 3.37 s; sixteen and eight starts, taken
  in turn). `NI_LOADER_HW` to `link_check.sh` sets another.
- **Names in `ni.txt`.** A name of 72 characters or more was passed over without a word: names may have 127 now, a
  longer one is said in the log and counted missing (`xsdk_host_ni_missing`), and names are compared without regard
  to case, as the drive does.
- **Diagnostics.** The large objects' counts (`sgen-los.c`) are kept only once a host asks: with `env:XSDK_GC_LOG=1`
  from the start, and from the first call of `xsdk_host_large_objects` on (so a first call with reset begins a
  count); that call takes the collector's lock now. The start trace's tick and byte counters are 64 bits (two
  halves with a carry: the target has no 64-bit atomic add), where 32 bits wrapped after 214 s. The count of reads
  before `app.txt` is atomic, and a closed file's descriptor no longer credits the next file's reads to it
  (`--wrap=close`).

Silverdash's start with all of it, on the devkit as before, `main` to the splash released: 3.31–3.50 s before
(mean 3.40 s, eight starts) and 3.30–3.39 s after (mean 3.32 s, eight). The two were not taken in turn with each
other but in two batches an hour apart, each in turn with the same third build, which read 3.32–3.38 s in the first
and 3.31–3.39 s in the second. Both builds
are of Silverdash's tree of the afternoon, which starts about 0.1 s later than the morning's 3.22–3.38 s. The
package built last, its images compiled again by a compiler host of this runtime: 3.28–3.29 s (four starts).

### What is in a 20.7 MB `default.xex`

The kernel loads the XEX at about 25 MB/s, a SHA-1 over every 64 KB page of it, where a plain read of the same drive
gives 90 MB/s: 793–796 ms for Silverdash's host in every run, before `main`. A megabyte less is about 39 ms; a host
of 18.63 MB loaded in 736 ms.

| | MB |
|---|---|
| code (`.text`) | 18.06 |
| read-only data | 2.41 |
| unwind tables | 0.15 |
| data | 0.03 |

The JIT's pool (2 MB at the least, 8 by default) and the 1.1 MB of zeroed data aren't in the file. By library, code
and constants together: Skia 9.0 MB (its GPU backend 3.0, FreeType 0.65, WebP 0.47, JPEG 0.3, PNG 0.2) and Skottie
0.5, OpenSSL 3.3 (`libcrypto` 2.86, `libssl` 0.47), the runtime 3.1, HarfBuzz 2.1, brotli 0.93 (the encoder 0.76),
libstdc++ 0.8, xsdk 0.55, the C library 0.26, vulkan4xenon 0.12, zlib 0.1. There is no ICU and no managed code or
resource in it.

What can go without a new mechanism is what the app can't call: linked for Silverdash alone (348 of Skia's entry
points, 35 of HarfBuzz's; `SKIA_KEEP`, `HARFBUZZ_KEEP`), the host is 18.63 MB. OpenSSL is the next largest piece no
start uses; it would have to become a title DLL of its own, loaded at the first TLS connection. Not done.

### Runtime-invoke wrappers shared, profile instances placed

- `mono_marshal_get_runtime_invoke` keyed the wrappers for a signature over `object` alone (a static constructor's, a
  finalizer's, `void (this)`) by the method's image, so each assembly's first static constructor compiled its own
  copy of `runtime_invoke_void`: 36 wrappers and 21 ms in a start of Silverdash. They are CoreLib's now
  (`metadata/marshal.c`, under `HOST_XSDK`): 10 wrappers, 6–9 ms.
- **A profile's generic instances that named an assembly not loaded were dropped**: each assembly is compiled in a
  run of its own, with only its references loaded, so `ConcurrentDictionary<IntPtr, SKObject>`, recorded in the
  profile, was in nobody's image and went through the JIT at every start. `resolve_profile_data`
  (`mini/aot-compiler.c`) loads the assembly a profile names when it is beside the one being compiled, and
  `add_single_profile_method` gives an instance that can't be shared to one image only: that of the assembly, among
  those the instance names (the generic type's and its type arguments'), which references all the others. Only
  that image may name them: an image is left unused, its whole assembly to the JIT, once an assembly it names is
  another build, and the kit keeps an image for as long as its assembly and what that references stay the same.
  (The first version gave the instance to its first type argument's image, and `Avalonia.Base`'s image named
  `Avalonia.Controls` and `SkiaSharp`, which it doesn't reference: right in that build, stale without a word after
  the next change to either.) Where no assembly references the rest, the instance stays the JIT's. Silverdash's
  start, up to its splash's release (all threads, a traced start, which compiles some methods of its own): 231
  methods and 298 ms through the JIT before, 133 and 137 ms with this, the shared wrapper and the profile recorded
  again; the images together are 13.9 MB as before.
