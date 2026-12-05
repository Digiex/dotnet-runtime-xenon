#!/bin/bash
# Links tests/link_check.c (or TITLE, another file there) against the runtime src/mono/xsdk/build.sh built, as a title would, and lists the symbols
# nothing defines: what the runtime still needs from xsdk, System.Native or a title.
#
#   XSDK=<xsdk checkout> src/mono/xsdk/link_check.sh
set -euo pipefail

root=$(cd "$(dirname "$0")/../../.." && pwd)
xsdk=$(cd "${XSDK:?set XSDK to an xsdk checkout, built}" && pwd)
out=${OUT:-$HOME/build/dotnet-xenon-mono}
gcc=${XSDK_GCC:-$HOME/xsdk-gcc}/bin

"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 \
	-I"$root/src/native/public" -I"$xsdk/include" \
	-c "$root/src/mono/xsdk/tests/${TITLE:-link_check.c}" -o "$out/link_check.o"
set +e
"$gcc/powerpc-xsdk-elf-gcc" -mcpu=cell -mcall-xsdk -static -nostdlib -T "$xsdk/src/xsdk.ld" \
	"$out/link_check.o" -o "$out/link_check.elf" \
	-Wl,--start-group "$out/mono/mini/libmonosgen-2.0.a" "$out/libs/System.Native/libSystem.Native.a" $(find "$out" -name 'libmono-component-*-static.a') -lstdc++ "$xsdk/build/libxsdk.a" -lc -lm -lgcc \
	-Wl,--end-group 2> "$out/link_check.log"
status=$?
set -e
grep -o "undefined reference to \`[^']*'" "$out/link_check.log" | sort | uniq -c | sort -rn || true
echo "link_check: link exited $status; full log in $out/link_check.log"
