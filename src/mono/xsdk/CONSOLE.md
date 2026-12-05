# The xsdk port on the console

What runs of this port on real Xbox 360 hardware have shown, as against Xenia. Xenia is not evidence for what the
console does: it doesn't check alignment, doesn't model GPU time and needs no real display, so each finding here comes
from a console run, with its log.

## AvaloniaXenon on the devkit (2026-12-05)

The devkit is an RGLoader development kit on kernel 17559, reached through XBDM on port 730. Titles built by xsdk's
`elf2xex` are re-packed as devkit XEXes first (`xextool -r a -m d`). The stage folder (`default.xex`, `app.txt` and the
assemblies) goes to `HDD:\XSDK\<name>\` through XBDM's `sendfile` and starts with `magicboot`. FATX names stop at 42
characters, so `System.Runtime.Serialization.Formatters.dll` (43) can't be copied; AvaloniaXenon runs without it.

### Unaligned floats stop the title

The first run stopped about 9 s in, before its first frame. The devkit reported exception 0x80000002
(`STATUS_DATATYPE_MISALIGNMENT`) at an `stfs f1,0(r29)` in JIT code, with r29 0x01714ECA. The store came from
Avalonia's composition `BatchStreamWriter.Write<T>`, which writes floats with `Unsafe.WriteUnaligned` at any byte.

The console raises that exception for `lfs`, `lfd`, `stfs` and `stfd` at an address not aligned to the value's size,
and its kernel doesn't fix them up, while unaligned integer loads and stores run (xsdk's docs/HARDWARE.md, "Floats at
any address, milestone 23"). Xenia does the access, so the same title ran there.

The fix (2b17640d) is in `mono/mini/memory-access.c`. For xsdk the JIT splits R4 and R8 accesses that the IL marks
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
