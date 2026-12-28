#!/bin/bash
# Links tests/link_check.c (or TITLE, another file there) against the runtime src/mono/xsdk/build.sh built, as a title would, and lists the symbols
# nothing defines: what the runtime still needs from xsdk, System.Native or a title.
#
#   XSDK=<xsdk checkout> src/mono/xsdk/link_check.sh
#
# CRYPTO=1 links the crypto shim and OpenSSL too (build.sh's, over OPENSSL), and compiles the title with HOST_CRYPTO.
# EXTRA names more files from tests/, C or assembly, compiled and linked with it (a check's native half).
# NATIVE names a native library's files from anywhere, by path, C or assembly, compiled and linked the same way, with
# their own folders' headers; NATIVE_REGISTER names its functions that register its "__Internal" functions, which
# host.c calls once the runtime has started (natives.c lists them). The Xbox 360 ADK's platform library is one.
# NATIVE_LIBS names prebuilt static libraries, with the name their DllImports use and a P/Invoke table each (below):
# another renderer than Skia, linked the way SKIA=1 links Skia.
# SKIA=1 links SkiaSharp's and HarfBuzzSharp's native halves (Digiex/skia-xenon's xsdk/build_skia.sh's, over
# SKIA_OUT), with P/Invoke tables pinvoke_table.sh writes from them, and compiles the title with HOST_SKIA. It says so
# if they weren't built from the skia-xenon commit in skia-xenon.commit, the one this runtime was tested with.
# SKIA_KEEP and HARFBUZZ_KEEP name files of the entry points the tables keep (pinvoke_table.sh's KEEP): those the
# title's assemblies can call, so that the link drops the native code nothing calls.
# Mono's AOT profiler (build.sh's libmono-profiler-aot.a) is linked when it was built, and the title compiled with
# HOST_AOT_PROFILER.
# JIT_POOL sets the size of host.c's .jit pool (below), and EH_FRAME=keep keeps every library's unwind tables (below).
# V4X=1 links vulkan4xenon (its make's build/libvulkan4xenon.a, over V4X_DIR) and compiles EXTRA and NATIVE with its
# headers.
# JIT_AVOID_84=1 moves the JIT pool past 0x84000000, where Xenia can't run JIT code (below).
set -euo pipefail

root=$(cd "$(dirname "$0")/../../.." && pwd)
xsdk=$(cd "${XSDK:?set XSDK to an xsdk checkout, built}" && pwd)
out=${OUT:-$HOME/build/dotnet-xenon-mono}
gcc=${XSDK_GCC:-$HOME/xsdk-gcc}/bin
openssl=${OPENSSL:-$HOME/build/openssl-xsdk}
crypto_define=()
crypto_libraries=()
if [ -n "${CRYPTO:-}" ]; then
	crypto_define=(-DHOST_CRYPTO)
	crypto_libraries=("$out/libs/System.Security.Cryptography.Native/libSystem.Security.Cryptography.Native.OpenSsl.a"
		"$openssl/lib/libssl.a" "$openssl/lib/libcrypto.a")
fi
skia_out=${SKIA_OUT:-$HOME/build/skia-xsdk}
skia_libraries=()
skia_objects=()
if [ -n "${SKIA:-}" ]; then
	crypto_define+=(-DHOST_SKIA)
	tested=$(cat "$root/src/mono/xsdk/skia-xenon.commit")
	built=$(cat "$skia_out/skia-xenon.commit" 2> /dev/null | tr '\n' ' ' || true)
	if [ "${built% }" != "$tested" ]; then
		echo "link_check: $skia_out was built from skia-xenon ${built:-(unknown)}; this runtime was tested with $tested" >&2
	fi
	skia_libraries=("$skia_out/libSkiaSharp.a" "$skia_out/libskottie.a" "$skia_out/libsksg.a" "$skia_out/libskshaper.a"
		"$skia_out/libskresources.a" "$skia_out/libskia.a" "$skia_out/libskcms.a" "$skia_out/libpng.a"
		"$skia_out/libjpeg.a" "$skia_out/libwebp.a" "$skia_out/libwuffs.a" "$skia_out/libzlib.a"
		"$skia_out/libfreetype2.a" "$skia_out/libHarfBuzzSharp.a")
	KEEP=${SKIA_KEEP:-} bash "$root/src/mono/xsdk/pinvoke_table.sh" skia_lookup 'sk_|gr_|skottie_|sksg_|skresources_' 		"$skia_out/libSkiaSharp.a" "$skia_out/libskia.a" "$skia_out/libskottie.a" "$skia_out/libsksg.a" 		"$skia_out/libskresources.a" > "$out/skia_table.c"
	KEEP=${HARFBUZZ_KEEP:-} bash "$root/src/mono/xsdk/pinvoke_table.sh" harfbuzz_lookup 'hb_' "$skia_out/libHarfBuzzSharp.a" > "$out/harfbuzz_table.c"
	for table in skia_table harfbuzz_table; do
		"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 -c "$out/$table.c" -o "$out/$table.o"
		skia_objects+=("$out/$table.o")
	done
fi

profiler_libraries=()
if [ -f "$out/mono/profiler/libmono-profiler-aot.a" ]; then
	crypto_define+=(-DHOST_AOT_PROFILER)
	profiler_libraries=("$out/mono/profiler/libmono-profiler-aot.a")
fi

v4x=${V4X_DIR:-$HOME/build/vulkan4xenon}
v4x_includes=()
v4x_libraries=()
if [ -n "${V4X:-}" ]; then
	crypto_define+=(-DHOST_V4X)
	v4x_includes=(-I"$v4x/include" -I"$v4x/third_party/vulkan-headers/include")
	v4x_libraries=("$v4x/build/libvulkan4xenon.a")
fi

# JIT_POOL: the bytes of the title's .jit pool host.c lays out, in place of the runtime's 4 MB (HOST_JIT_POOL). 16 MB
# by default, 2 MB when AOT_ASM links AOT images: their code is in the image, and the pool costs launch time and memory
# whether it is used or not.
if [ -n "${JIT_POOL:-}" ]; then jit_pool=$JIT_POOL; elif [ -n "${AOT_ASM:-}" ]; then jit_pool=0x200000; else jit_pool=0x1000000; fi
crypto_define+=(-DHOST_JIT_POOL=$jit_pool)
# NI_LOADERS: the threads host.c loads the .ni.dll images on, on hardware threads 2 and 5 (2 by default, 1 for a
# single loader: CONSOLE.md, "The runtime starts while the images load").
if [ -n "${NI_LOADERS:-}" ]; then crypto_define+=(-DNI_LOADERS=$NI_LOADERS); fi
# NI_LOADER_HW: the hardware thread of the first of them, in place of host.c's.
if [ -n "${NI_LOADER_HW:-}" ]; then crypto_define+=(-DNI_LOADER_HARDWARE_THREAD=$NI_LOADER_HW); fi

# HOST_MODULE=<base, hex>: the host as a module, not a title: laid out at that base, its XEX entry a DllMain that does
# nothing and its start export 1 (tests/host_module.c), for elf2xex --title-dll. tests/stub.c, the title that takes
# its place as default.xex, unpacks it from the bundle after itself and loads it from memory (link_stub.sh).
module_link=()
if [ -n "${HOST_MODULE:-}" ]; then crypto_define+=(-DHOST_IMAGE_BASE=${HOST_MODULE}u); fi
"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 \
	-I"$root/src/native/public" -I"$xsdk/include" "${crypto_define[@]}" \
	-c "$root/src/mono/xsdk/tests/${TITLE:-link_check.c}" -o "$out/link_check.o"
extra_objects=()
if [ -n "${HOST_MODULE:-}" ]; then
	"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 -I"$xsdk/include" \
		-c "$root/src/mono/xsdk/tests/host_module.c" -o "$out/host_module.o"
	extra_objects+=("$out/host_module.o")
	module_link=(-Wl,--defsym=xsdk_dll_base=$HOST_MODULE -Wl,-e,DllMain)
fi
# ALLOC_OWNERS=1: malloc and its kin pass through tests/alloc_owners.c, which counts each block against its callers
# (CONSOLE.md, "Who holds the C heap"). A host for looking, not for shipping: 20 MB and a stack walk a block.
if [ -n "${ALLOC_OWNERS:-}" ]; then EXTRA="${EXTRA:-} alloc_owners.c"; fi
for file in ${EXTRA:-}; do
	"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 -mstrict-align -Wa,-mregnames \
		-I"$root/src/mono/xsdk/tests" -I"$xsdk/include" "${v4x_includes[@]}" -c "$root/src/mono/xsdk/tests/$file" -o "$out/extra_${file%.*}.o"
	extra_objects+=("$out/extra_${file%.*}.o")
done
for file in ${NATIVE:-}; do
	name=$(basename "${file%.*}")
	"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 -mstrict-align -Wa,-mregnames \
		-I"$(dirname "$file")" -I"$xsdk/include" "${v4x_includes[@]}" -c "$file" -o "$out/native_$name.o"
	extra_objects+=("$out/native_$name.o")
done
# NATIVE_LIBS: prebuilt static libraries a title's DllImports call by their own name (a renderer's, a game framework's),
# each '<DllImport name>:<archive>[,<archive>...][:<regex>[:<keep file>]]'. pinvoke_table.sh writes a table of the C
# functions the archives define whose names match the regex (by default those starting with a letter, so no C++
# mangled names), less those the keep file leaves out; natives.c lists each name with its lookup, which host.c
# registers, as it does Skia's.
native_lib_names=()
native_lib_lookups=()
native_libraries=()
index=0
for spec in ${NATIVE_LIBS:-}; do
	IFS=: read -r name archives pattern keep <<< "$spec"
	if [ -z "$name" ] || [ -z "$archives" ]; then
		echo "link_check: NATIVE_LIBS entry '$spec' isn't '<name>:<archive>[,<archive>...][:<regex>[:<keep file>]]'" >&2
		exit 1
	fi
	IFS=, read -r -a files <<< "$archives"
	lookup="native_lib_${index}_lookup"
	KEEP=$keep bash "$root/src/mono/xsdk/pinvoke_table.sh" "$lookup" "${pattern:-[A-Za-z]}" "${files[@]}" > "$out/native_lib_$index.c"
	"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 -c "$out/native_lib_$index.c" -o "$out/native_lib_$index.o"
	extra_objects+=("$out/native_lib_$index.o")
	native_libraries+=("${files[@]}")
	native_lib_names+=("$name")
	native_lib_lookups+=("$lookup")
	index=$((index + 1))
done
{
	for function in ${NATIVE_REGISTER:-}; do echo "int $function(void);"; done
	echo "int (*const xsdk_native_registers[])(void) = {"
	for function in ${NATIVE_REGISTER:-}; do echo "	$function,"; done
	echo "	0};"
	for lookup in "${native_lib_lookups[@]}"; do echo "void *$lookup(const char *name);"; done
	echo "const struct { const char *name; void *(*lookup)(const char *name); } xsdk_native_libraries[] = {"
	for ((i = 0; i < ${#native_lib_names[@]}; i++)); do echo "	{ \"${native_lib_names[i]}\", ${native_lib_lookups[i]} },"; done
	echo "	{ 0, 0 }};"
} > "$out/natives.c"
"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 -c "$out/natives.c" -o "$out/natives.o"
extra_objects+=("$out/natives.o")
# AOT_ASM names AOT images, assembly text from the runtime's --aot=static,asmonly (CONSOLE.md, "Ahead of time"):
# each is assembled and linked, and aot_modules.c lists their info symbols for host.c to register.
aot_objects=()
if [ -n "${AOT_ASM:-}" ]; then
	modules=()
	for file in $AOT_ASM; do
		name=$(basename "${file%.*}")
		# The AOT compiler's code follows the console's calling convention: assembled under -mcall-xsdk, ld knows.
		"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -Wa,-mregnames,-many -c -x assembler "$file" 			-o "$out/aot_$name.o"
		aot_objects+=("$out/aot_$name.o")
		modules+=($(grep -o -m1 'mono_aot_module_[A-Za-z0-9_]*_info' "$file"))
	done
	{
		for module in "${modules[@]}"; do echo "extern void *$module;"; done
		echo "void **const xsdk_aot_modules[] = {"
		for module in "${modules[@]}"; do echo "	(void **)&$module,"; done
		echo "	0};"
	} > "$out/aot_modules.c"
	"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 -c "$out/aot_modules.c" -o "$out/aot_modules.o"
	aot_objects+=("$out/aot_modules.o")
fi
# The unwind tables (.eh_frame) of the libraries no C++ exception goes through are left out: the runtime, OpenSSL and
# the rest are C, and Skia, HarfBuzz and vulkan4xenon throw none and catch none. That's 1.9 MB of Silverdash's image the
# loader maps and hashes for nothing. xsdk's, libstdc++'s, libgcc's and the C library's stay, for a title's own C++
# exceptions. EH_FRAME=keep keeps them all.
# System.IO.Compression.Native, zlib-ng and Brotli (build.sh): only what a title calls is kept (--gc-sections), and
# host.c registers it.
compression_libraries=("$out/libs/System.IO.Compression.Native/libSystem.IO.Compression.Native.a"
	"$out/libs/_deps/fetchzlibng-build/libz.a" "$out/libs/_deps/brotli-build/libbrotlienc.a"
	"$out/libs/_deps/brotli-build/libbrotlidec.a" "$out/libs/_deps/brotli-build/libbrotlicommon.a")
# host.c compiles a job's assemblies itself, in place of the list Mono's driver hands its AOT compiler (host.c,
# __wrap_mono_aot_assemblies).
wrap=()
# host.c's reads and opens pass through its counters (CONSOLE.md, "A start, step by step"): a flag's test unless
# app.txt has env:XSDK_START_TRACE=1.
if [ "${TITLE:-}" = host.c ]; then
	wrap=(-Wl,--wrap=mono_aot_assemblies -Wl,--wrap=read -Wl,--wrap=pread -Wl,--wrap=open -Wl,--wrap=close -Wl,--wrap=stat -Wl,--wrap=opendir)
fi
if [ -n "${ALLOC_OWNERS:-}" ]; then
	for name in malloc calloc realloc memalign aligned_alloc posix_memalign free; do wrap+=(-Wl,--wrap=$name); done
fi
ldscript="$xsdk/src/xsdk.ld"
if [ -n "${HOST_MODULE:-}" ]; then
	# xsdk.ld at the module's base, with the export records xsdk_dll.ld keeps: a module with a C runtime, which
	# xsdk_dll.ld refuses (constructors, emulated TLS).
	grep -q '\. = 0x82000000 + 0x1000;' "$xsdk/src/xsdk.ld" || { echo "link_check: xsdk.ld doesn't set a title's base as HOST_MODULE expects" >&2; exit 1; }
	sed -e 's|\. = 0x82000000 + 0x1000;|. = xsdk_dll_base + 0x1000;|' \
		-e 's|^\t/DISCARD/ : {$|\t.xsdk.exports 0 : {\n\t\tKEEP(*(.xsdk.exports))\n\t}\n\n\t/DISCARD/ : {|' "$xsdk/src/xsdk.ld" > "$out/xsdk_module.ld"
	grep -q xsdk.exports "$out/xsdk_module.ld" || { echo "link_check: xsdk.ld has no /DISCARD/ to put the exports before" >&2; exit 1; }
	ldscript="$out/xsdk_module.ld"
fi
module_script=$ldscript
if [ "${EH_FRAME:-}" != keep ]; then
	ldscript="$out/xsdk.ld"
	discard=""
	for library in libmonosgen-2.0.a 'libmono-component-*.a' libSystem.Native.a libSystem.IO.Compression.Native.a libz.a 'libbrotli*.a' 'libSystem.Security.Cryptography.Native*.a' \
		libcrypto.a libssl.a libskia.a libskottie.a libsksg.a libskresources.a libSkiaSharp.a libHarfBuzzSharp.a \
		libvulkan4xenon.a libmono-profiler-aot.a; do
		discard="$discard *$library:*(.eh_frame)"
	done
	sed "s|^SECTIONS$|SECTIONS\n{\n\t/DISCARD/ : {$discard }\n}\nSECTIONS|" "$module_script" > "$ldscript"
fi
link() {
	"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -static -nostdlib -T "$ldscript" -Wl,--gc-sections -Wl,-Map,"$out/link_check.map" "${wrap[@]}" "${module_link[@]}" \
		"$out/link_check.o" "${extra_objects[@]}" "${aot_objects[@]}" "${skia_objects[@]}" "$@" -o "$out/link_check.elf" \
		-Wl,--start-group "$out/mono/mini/libmonosgen-2.0.a" "$out/libs/System.Native/libSystem.Native.a" "${compression_libraries[@]}" "${profiler_libraries[@]}" "${crypto_libraries[@]}" "${skia_libraries[@]}" "${v4x_libraries[@]}" "${native_libraries[@]}" $(find "$out" -name 'libmono-component-*-static.a') -lstdc++ "$xsdk/build/libxsdk.a" -lc -lm -lgcc \
		-Wl,--end-group 2> "$out/link_check.log"
}
# The JIT pool's first and last address, from the link.
jit_range() {
	"$gcc/powerpc-xsdk-elf-nm" "$out/link_check.elf" | awk '$3 == "xsdk_jit_start" { s = $1 } $3 == "xsdk_jit_end" { e = $1 } END { print s, e }'
}
set +e
link
status=$?
set -e
# Xenia (xenia-edge) faults on JIT code in the 64 KB at 0x84000000: a call there finds no function, though the same
# code runs from any other address of the pool, and a title's own code runs there (an image past 32 MB). Why isn't
# known, nor whether the console does the same. A pool that holds that page is said so; JIT_AVOID_84=1 pads the
# .bss so the pool starts past it, at the cost of the pad's memory (up to the pool's size), for a run in Xenia.
if [ "$status" = 0 ]; then
	read -r jit_start jit_end <<< "$(jit_range)"
	if [ -n "$jit_start" ] && (( 0x$jit_start < 0x84010000 && 0x$jit_end > 0x84000000 )); then
		if [ -n "${JIT_AVOID_84:-}" ]; then
			pad=$(( 0x84010000 - 0x$jit_start ))
			printf 'char xsdk_jit_avoid_pad[%d];\n' "$pad" > "$out/jit_avoid_pad.c"
			"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 -c "$out/jit_avoid_pad.c" -o "$out/jit_avoid_pad.o"
			set +e
			link "$out/jit_avoid_pad.o" -Wl,-u,xsdk_jit_avoid_pad
			status=$?
			set -e
			read -r jit_start jit_end <<< "$(jit_range)"
			echo "link_check: JIT_AVOID_84: $pad bytes of .bss move the JIT pool to 0x$jit_start-0x$jit_end" >&2
		else
			echo "link_check: the JIT pool (0x$jit_start-0x$jit_end) holds 0x84000000, where Xenia can't run JIT code; JIT_AVOID_84=1 moves it past" >&2
		fi
	fi
fi
grep -o "undefined reference to \`[^']*'" "$out/link_check.log" | sort | uniq -c | sort -rn || true
echo "link_check: link exited $status; full log in $out/link_check.log"
