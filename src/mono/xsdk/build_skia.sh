#!/bin/bash
# Builds SkiaSharp's native halves for the console from Digiex/skia-xenon (mono/skia, as SkiaSharp pins it, ported):
# libSkiaSharp.a, Skia's raster backend with SkiaSharp's C API, and libHarfBuzzSharp.a, both static, as a title links
# them. No GPU backend by default: Avalonia draws on the CPU and the frame is shown through vulkan4xenon. With
# SKIA_GPU=vulkan (below) Ganesh draws on vulkan4xenon, its shaders through xost (CONSOLE.md, "Avalonia on the GPU").
#
#   XSDK=<xsdk checkout> src/mono/xsdk/build_skia.sh <skia source> [out, default ~/build/skia-xsdk]
#
# The source is Digiex/skia-xenon's xenon branch, at $skia_pin or later: mono/skia at
# 7dbfc07dd33181f84e0958afb7ee805c6c769f0b (Skia m119, SkiaSharp 3.119.4's externals/skia) with xsdk's changes as
# commits on it, and its third_party/externals for freetype, harfbuzz, libpng, zlib, libjpeg-turbo, libwebp and wuffs
# (tools/git-sync-deps fetches them; DEPS names each one's commit):
#
#   git clone -b xenon https://github.com/Digiex/skia-xenon.git ~/build/skia-xenon
#   cd ~/build/skia-xenon && python3 tools/git-sync-deps
#
# Skia doesn't support big-endian CPUs, and the branch keeps every pixel format's bytes in memory as they are on a
# little-endian one (BGRA is B, G, R, A at rising addresses), fixing the places that read pixels or colours
# through integers (SkColor values, the raster pipeline's and skcms's packed loads and stores, the swizzlers), plus
# build fixes for a GPU-less, dlopen-less target, a VMX backend for the
# raster pipeline, and Ganesh's Vulkan backend kept to what vulkan4xenon and xost take (CONSOLE.md). Fonts come from
# game:\fonts\ (the custom directory font manager) and from streams, which is how Avalonia loads its own.
set -euo pipefail

xsdk=$(cd "${XSDK:?set XSDK to an xsdk checkout, built}" && pwd)
gcc=${XSDK_GCC:-$HOME/xsdk-gcc}/bin
src=$(cd "${1:?usage: build_skia.sh <skia source> [out]}" && pwd)
out=${2:-$HOME/build/skia-xsdk}

# The skia-xenon commit this runtime was built and tested with. The source must have it.
skia_pin=08e1961ebc572dc5651652ba90408b41e5927889
if ! git -C "$src" merge-base --is-ancestor "$skia_pin" HEAD 2> /dev/null; then
	echo "build_skia.sh: $src isn't Digiex/skia-xenon's xenon branch at $skia_pin or later" >&2
	exit 1
fi
if [ ! -d "$src/third_party/externals/freetype" ]; then
	echo "build_skia.sh: $src has no third_party/externals; run python3 tools/git-sync-deps there" >&2
	exit 1
fi

# AltiVec, for the raster pipeline's VMX backend (skia-xenon's JUMPER_IS_VMX, in SkRasterPipeline_opts.h), but no
# auto-vectorising: VMX128 dropped AltiVec's integer vector multiplies and sums (vmule*, vmulo*, vmladduhm, vmsum*,
# vmhadd*, vsum*), which GCC's vectoriser reaches for, and the backend writes its vectors by hand. The whole build has
# AltiVec on, not only that file: -mno-altivec passes vectors by reference, another ABI, and GCC won't mix the two.
# SKNX_NO_SIMD keeps SkVx (Skia's small vectors, in geometry, blitters and blurs) scalar, as it was with AltiVec off:
# as VMX vectors, each value moving between them and scalar code goes through memory (a load-hit-store stall), and
# that made antialiased shapes about twice as slow. The raster pipeline doesn't use SkVx.
# SKIA_SIMD=scalar builds the scalar pipeline instead, AltiVec off (to compare the two).
case ${SKIA_SIMD:-vmx} in
	vmx) simd='"-maltivec", "-fno-tree-vectorize", "-fno-tree-slp-vectorize", "-DSKNX_NO_SIMD"' ;;
	scalar) simd='"-mno-altivec"' ;;
	*) echo "SKIA_SIMD is vmx or scalar" >&2; exit 1 ;;
esac
# skia-xenon draws a solid shape with only a blur image filter (Avalonia's box shadows) as a mask filter's blur, the
# same sigma, for speed (CONSOLE.md); SKIA_SHADOW_MASK_BLUR=0 keeps Skia's image filter.
if [ "${SKIA_SHADOW_MASK_BLUR:-1}" = 0 ]; then
	simd="$simd"', "-DSK_XSDK_NO_SHADOW_MASK_BLUR"'
fi
# SKIA_GPU=vulkan builds Ganesh on Vulkan too (vulkan4xenon; CONSOLE.md, "The GPU"): SkiaSharp's GRContext.CreateVulkan,
# and libskia.a for the GPU probe (skia-gpu/). Name another out folder for it, such as ~/build/skia-xsdk-vk.
gpu='skia_enable_gpu = false
skia_enable_ganesh = false
skia_use_vulkan = false'
targets="SkiaSharp HarfBuzzSharp"
case ${SKIA_GPU:-none} in
	none) ;;
	vulkan)
		gpu='skia_enable_gpu = true
skia_enable_ganesh = true
skia_use_vulkan = true
skia_use_vma = false'
		simd="$simd"', "-DSK_VK_XENOS_CAPS"'
		targets="skia SkiaSharp HarfBuzzSharp" ;;
	*) echo "SKIA_GPU is none or vulkan" >&2; exit 1 ;;
esac
cflags='"-mcpu=cell", '"$simd"', "-fno-pic", "-mstrict-align", "-I'"$xsdk"'/include", "-DI_ACKNOWLEDGE_SKIA_DOES_NOT_SUPPORT_BIG_ENDIAN", "-DSK_FONT_FILE_PREFIX=\"/game:/fonts/\""'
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
$gpu
skia_enable_graphite = false
skia_use_gl = false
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
ninja -C "$out" $targets

# The gate: an instruction VMX128 dropped would be an illegal instruction on the console, and GCC emits them for any
# multiply of integer vectors. Every library is checked (the pipeline is in libskia.a, skcms has vectors of its own).
dropped=$("$gcc/powerpc-xsdk-elf-objdump" -d --no-show-raw-insn "$out"/*.a |
	awk -F'\t' '/^[0-9a-f]+ <.*>:$/ {f=$0} NF>=2 {split($2,a," "); if (a[1] ~ /^(vmule|vmulo|vmladduhm|vmsum|vmhadd|vmhradd|vsum)/) print a[1], f}')
if [ -n "$dropped" ]; then
	echo "build_skia.sh: instructions Xenon's VMX128 doesn't have:" >&2
	sort <<< "$dropped" | uniq -c | head -20 >&2
	exit 1
fi
echo "skia (xsdk): $(for t in $targets; do printf "%s " "$out/lib$t.a"; done)"
