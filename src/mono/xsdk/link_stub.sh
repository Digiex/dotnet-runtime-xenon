#!/bin/bash
# Links tests/stub.c, the title that stands in for a packed host (Adk360SingleFile): default.xex of 20 KB, which
# unpacks the host (link_check.sh with HOST_MODULE) from the bundle after itself and loads it from memory.
#
#   XSDK=<xsdk checkout, built> src/mono/xsdk/link_stub.sh <out.xex>
#
# Prints the stub's image range: HOST_MODULE is its end or past it.
set -euo pipefail
root=$(cd "$(dirname "$0")/../../.." && pwd)
xsdk=$(cd "${XSDK:?set XSDK to an xsdk checkout, built}" && pwd)
gcc=${XSDK_GCC:-$HOME/xsdk-gcc}/bin/powerpc-xsdk-elf-gcc
xex=${1:?link_stub.sh <out.xex>}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
tests=$root/src/mono/xsdk/tests
"$gcc" -mcpu=cell -mcall-xsdk -fno-pic -O2 -ffreestanding -Wall -Wextra -Werror -I"$xsdk/include" -c "$tests/stub.c" -o "$work/stub.o"
"$gcc" -mcpu=cell -mcall-xsdk -static -nostdlib -T "$tests/stub.ld" -Wl,--defsym=stub_base=0x82000000 -Wl,--gc-sections \
	"$work/stub.o" -o "$work/stub.elf" -Wl,--start-group "$xsdk/build/libxsdk.a" -lc -lgcc -Wl,--end-group
python3 "$xsdk/tools/elf2xex.py" "$work/stub.elf" "$xex" > /dev/null
"${gcc%gcc}nm" "$work/stub.elf" | awk '$3 == "xsdk_jit_end" { printf "stub: image 0x82000000 to 0x%08X\n", int((strtonum("0x" $1) + 65535) / 65536) * 65536 }'
