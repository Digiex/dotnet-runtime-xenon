# .NET 10 on the Xbox 360 (xsdk)

This branch, `xenon`, is dotnet/runtime's `release/10.0` with .NET 10's Mono ported to the Xbox 360: Xenon's
PowerPC cores running titles in 32-bit mode, built with [xsdk](https://github.com/xenosworks/xsdk)'s toolchain and
linked into a title's XEX. It runs .NET apps on the console with the JIT or compiled ahead of time, with the
framework's libraries, sockets, TLS over OpenSSL, and SkiaSharp and Avalonia.

## Based on mono-xenon

The Mono changes start from [xenosworks/mono-xenon](https://github.com/xenosworks/mono-xenon), Mono 6.13 on xsdk.
The first commit here ports its work to .NET 10's Mono:
- **The PowerPC JIT for xsdk** (mono-xenon's `ba28764e`): titles in 32-bit mode on 64-bit registers, and xsdk's
  calling convention.
- **Mono on xsdk's POSIX layer** (from mono-xenon's `3eb6a742`): `mono-xsdk.c`, `mono-threads-xsdk.c`, `mini-xsdk.c`
  and the changes to the files .NET 10 still has.
- **The checks' native halves** (`tests/native_abi*.c`, `tests/native_gc.c`, `tests/Native.cs`'s reporting) come from
  mono-xenon's `xsdk/tests`.

Everything after that commit (System.Native, the host, AOT, the JIT's later changes, the libraries) was written here.

## The pieces

- **This repository:** the runtime, System.Native, the crypto shim, and `tests/host.c`, the host that starts .NET in
  a title.
- **[Digiex/skia-xenon](https://github.com/Digiex/skia-xenon):** Skia for the console, for SkiaSharp and Avalonia.
  `skia-xenon.commit` names the commit this runtime was tested with.
- **[xsdk](https://github.com/xenosworks/xsdk)** and **[vulkan4xenon](https://github.com/xenosworks/vulkan4xenon):**
  the toolchain, the kernel's calls, the GPU and its Vulkan driver. Build from the `adk` branches of
  [jessenic/xsdk](https://github.com/jessenic/xsdk/tree/adk) and
  [jessenic/vulkan4xenon](https://github.com/jessenic/vulkan4xenon/tree/adk): each is upstream's `main` with its open
  pull requests merged, which the runtime needs until they land there (BUILDING.md).
- **The Xbox 360 ADK:** builds and packages apps, with the native platform (the screen, the GPU and the controller)
  and the Avalonia platform and controls apps run on.

## P/Invoke

A title has no `dlopen`: `mono-xsdk.c` resolves each `DllImport` itself.
- **`__Internal` and the libraries linked into the title** (System.Native, the crypto shim, SkiaSharp's and
  HarfBuzzSharp's halves) come from tables the host registers (`mono_xsdk_pinvoke_register`,
  `mono_xsdk_pinvoke_register_library`).
- **The console's modules, by ordinal, as Silverlight titles had them:** `[DllImport("xam.xex", EntryPoint = "#714")]`
  is XAM's export 714, `[DllImport("xboxkrnl.exe", EntryPoint = "#405")]` the kernel's. A module whose name ends in
  `.xex`, `.exe` or `.dll` is looked up with `XexGetModuleHandle`, and the export with `XexGetProcedureAddress`.
- **A DLL beside the title** (an xsdk-built `.dll`, such as Https360's) is loaded the first time a `DllImport` names
  it, with `XexLoadImage("GAME:\<name>", 9)` as Silverlight's runtime loaded one, and stays loaded; a path given as
  `/dev:/dir/name` is loaded from there. Its base address must be free in a title's process: the console has
  0x8A000000, 0x8C000000 and 0x8E000000 taken.
- **A module that isn't there, or won't load, and an ordinal nothing exports** throw `DllNotFoundException` and
  `EntryPointNotFoundException`. Entry points are `#<ordinal>`, decimal or `0x` hex, and nothing else: Mono asks for
  `#714W` first for a Unicode import, which misses.

On the devkit (2026-12-06, the JIT): xboxkrnl's `#405` and XAM's calls answered, a missing module and a missing
ordinal threw, and `https360.dll` loaded from the package and returned its version from `#1`. `unrar360.dll`, built
at 0x8C000000, was refused with `C0000018` (conflicting addresses) and threw. AOT hasn't run it.

[BUILDING.md](BUILDING.md) says how to build and run it, in Xenia and on a console. [CONSOLE.md](CONSOLE.md) has
what the console runs found.
