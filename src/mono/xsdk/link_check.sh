#!/bin/bash
# Links tests/link_check.c (or TITLE, another file there) against the runtime src/mono/xsdk/build.sh built, as a title would, and lists the symbols
# nothing defines: what the runtime still needs from xsdk, System.Native or a title.
#
#   XSDK=<xsdk checkout> src/mono/xsdk/link_check.sh
#
# CRYPTO=1 links the crypto shim and OpenSSL too (build.sh's, over OPENSSL), and compiles the title with HOST_CRYPTO.
# EXTRA names more files from tests/, C or assembly, compiled and linked with it (a check's native half).
# SKIA=1 links SkiaSharp's and HarfBuzzSharp's native halves (build_skia.sh's, over SKIA_OUT), with P/Invoke tables
# pinvoke_table.sh writes from them, and compiles the title with HOST_SKIA.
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
	skia_libraries=("$skia_out/libSkiaSharp.a" "$skia_out/libskottie.a" "$skia_out/libsksg.a" "$skia_out/libskshaper.a"
		"$skia_out/libskresources.a" "$skia_out/libskia.a" "$skia_out/libskcms.a" "$skia_out/libpng.a"
		"$skia_out/libjpeg.a" "$skia_out/libwebp.a" "$skia_out/libwuffs.a" "$skia_out/libzlib.a"
		"$skia_out/libfreetype2.a" "$skia_out/libHarfBuzzSharp.a")
	bash "$root/src/mono/xsdk/pinvoke_table.sh" skia_lookup 'sk_|gr_|skottie_|sksg_|skresources_' 		"$skia_out/libSkiaSharp.a" "$skia_out/libskia.a" "$skia_out/libskottie.a" "$skia_out/libsksg.a" 		"$skia_out/libskresources.a" > "$out/skia_table.c"
	bash "$root/src/mono/xsdk/pinvoke_table.sh" harfbuzz_lookup 'hb_' "$skia_out/libHarfBuzzSharp.a" > "$out/harfbuzz_table.c"
	for table in skia_table harfbuzz_table; do
		"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 -c "$out/$table.c" -o "$out/$table.o"
		skia_objects+=("$out/$table.o")
	done
fi

"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 \
	-I"$root/src/native/public" -I"$xsdk/include" "${crypto_define[@]}" \
	-c "$root/src/mono/xsdk/tests/${TITLE:-link_check.c}" -o "$out/link_check.o"
extra_objects=()
for file in ${EXTRA:-}; do
	"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 -mstrict-align -Wa,-mregnames \
		-I"$root/src/mono/xsdk/tests" -I"$xsdk/include" -c "$root/src/mono/xsdk/tests/$file" -o "$out/extra_${file%.*}.o"
	extra_objects+=("$out/extra_${file%.*}.o")
done
set +e
"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -static -nostdlib -T "$xsdk/src/xsdk.ld" \
	"$out/link_check.o" "${extra_objects[@]}" "${skia_objects[@]}" -o "$out/link_check.elf" \
	-Wl,--start-group "$out/mono/mini/libmonosgen-2.0.a" "$out/libs/System.Native/libSystem.Native.a" "${crypto_libraries[@]}" "${skia_libraries[@]}" $(find "$out" -name 'libmono-component-*-static.a') -lstdc++ "$xsdk/build/libxsdk.a" -lc -lm -lgcc \
	-Wl,--end-group 2> "$out/link_check.log"
status=$?
set -e
grep -o "undefined reference to \`[^']*'" "$out/link_check.log" | sort | uniq -c | sort -rn || true
echo "link_check: link exited $status; full log in $out/link_check.log"
