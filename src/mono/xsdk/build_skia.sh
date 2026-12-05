#!/bin/bash
# Builds SkiaSharp's native halves for the console from mono/skia (the commit SkiaSharp pins in externals/skia):
# libSkiaSharp.a, Skia's raster backend with SkiaSharp's C API, and libHarfBuzzSharp.a, both static, as a title links
# them. No GPU backend: Avalonia draws on the CPU and the frame is shown through vulkan4xenon, whose shader compiler
# (xost) takes a subset of SPIR-V that Ganesh's generated shaders aren't known to fit.
#
#   XSDK=<xsdk checkout> src/mono/xsdk/build_skia.sh <skia source> [out, default ~/build/skia-xsdk]
#
# The source is mono/skia at 7dbfc07dd33181f84e0958afb7ee805c6c769f0b (Skia m119, SkiaSharp 3.119.4's externals/skia),
# with its third_party/externals for freetype, harfbuzz, libpng, zlib, libjpeg-turbo, libwebp and wuffs (DEPS names
# each one's commit). skia-xsdk.patch is applied to it: Skia doesn't support big-endian CPUs, and the patch keeps every
# pixel format's bytes in memory as they are on a little-endian one (BGRA is B, G, R, A at rising addresses), fixing
# the places that read pixels or colours through integers (SkColor values, the raster pipeline's and skcms's packed
# loads and stores, the swizzlers), plus build fixes for a GPU-less, dlopen-less target. Fonts come from game:\fonts\
# (the custom directory font manager) and from streams, which is how Avalonia loads its own.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
xsdk=$(cd "${XSDK:?set XSDK to an xsdk checkout, built}" && pwd)
gcc=${XSDK_GCC:-$HOME/xsdk-gcc}/bin
src=$(cd "${1:?usage: build_skia.sh <skia source> [out]}" && pwd)
out=${2:-$HOME/build/skia-xsdk}

# xsdk's own fixes, applied to the source once.
if [ -f "$here/skia-xsdk.patch" ] && ! git -C "$src" apply --reverse --check "$here/skia-xsdk.patch" 2> /dev/null; then
	git -C "$src" apply "$here/skia-xsdk.patch"
fi

# No AltiVec: at -O3 GCC vectorises integer multiply-adds (vmladduhm and the like), which Xenon's VMX128 is said not
# to have and xenia doesn't implement. Skia's raster pipeline is scalar on PowerPC anyway.
cflags='"-mcpu=cell", "-mno-altivec", "-fno-pic", "-mstrict-align", "-I'"$xsdk"'/include", "-DI_ACKNOWLEDGE_SKIA_DOES_NOT_SUPPORT_BIG_ENDIAN", "-DSK_FONT_FILE_PREFIX=\"/game:/fonts/\""'
mkdir -p "$out"
cat > "$out/args.gn" << EOF
target_os = "linux"
target_cpu = "ppc"
target_cc = "$gcc/powerpc-xsdk-elf-gcc"
target_cxx = "$gcc/powerpc-xsdk-elf-g++"
target_ar = "$gcc/powerpc-xsdk-elf-ar"
target_link = "$gcc/powerpc-xsdk-elf-g++"
is_official_build = true
is_static_skiasharp = true
extra_cflags = [ $cflags ]
skia_enable_gpu = false
skia_enable_ganesh = false
skia_enable_graphite = false
skia_use_gl = false
skia_use_vulkan = false
skia_enable_pdf = false
skia_enable_svg = false
skia_enable_tools = false
skia_use_fontconfig = false
skia_enable_fontmgr_custom_directory = true
skia_enable_fontmgr_custom_empty = false
skia_enable_fontmgr_custom_embedded = false
skia_use_freetype = true
skia_use_system_freetype2 = false
skia_use_harfbuzz = false
skia_use_icu = false
skia_use_expat = false
skia_use_dng_sdk = false
skia_use_piex = false
skia_use_libheif = false
skia_use_libavif = false
skia_use_libjxl_decode = false
skia_use_sfntly = false
skia_use_x11 = false
skia_use_lua = false
skia_use_perfetto = false
skia_use_system_libjpeg_turbo = false
skia_use_system_libpng = false
skia_use_system_libwebp = false
skia_use_system_zlib = false
skia_use_system_harfbuzz = false
EOF
"$src/bin/gn" gen "$out" --root="$src"
ninja -C "$out" SkiaSharp HarfBuzzSharp
echo "skia (xsdk): $out/libSkiaSharp.a $out/libHarfBuzzSharp.a"
