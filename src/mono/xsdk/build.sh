#!/bin/bash
# Builds .NET 10's Mono runtime for the Xbox 360 through xsdk: libmonosgen-2.0.a, a static library a title links.
# Needs xsdk, built (make in its checkout), and its GCC (tools/toolchain/build.sh there); runs on Linux or in WSL.
#
#   XSDK=<xsdk checkout> src/mono/xsdk/build.sh
#
# OUT names the build folder (default: ~/build/dotnet-xenon-mono, outside a Windows checkout, for speed), JOBS
# ninja's parallelism and CONFIG the build type (Release by default). AOT=1 builds Mono's AOT compiler and AOT
# runtime in too (default folder ~/build/dotnet-xenon-mono-aot): the runtime then compiles assemblies to assembly
# text on the console side (--aot=asmonly), as XboxNGen does, and runs AOT images a title links in.
# OPENSSL names an OpenSSL built for the console (build_openssl.sh's output, default ~/build/openssl-xsdk); where
# there is one, the crypto shim, System.Security.Cryptography.Native, is built over it too.
set -euo pipefail

root=$(cd "$(dirname "$0")/../../.." && pwd)
xsdk=$(cd "${XSDK:?set XSDK to an xsdk checkout, built}" && pwd)
aot=${AOT:-0}
out=${OUT:-$HOME/build/dotnet-xenon-mono$([ "$aot" = 1 ] && echo -aot || true)}
jobs=${JOBS:-$(nproc)}
config=${CONFIG:-Release}
openssl=${OPENSSL:-$HOME/build/openssl-xsdk}
# eng/native finds ar, nm, objdump and the rest as <target>-<tool> on PATH.
export PATH="${XSDK_GCC:-$HOME/xsdk-gcc}/bin:$PATH"

disable_aot=$([ "$aot" = 1 ] && echo 0 || echo 1)
# The interpreter has no PowerPC support, AOT is optional (AOT=1), and zlib-ng (embedded PDBs, the log
# profiler's compression) and EventPipe aren't wanted on the console yet.
cmake -S "$root/src/mono" -B "$out" -G Ninja \
	-DCMAKE_TOOLCHAIN_FILE="$xsdk/cmake/xsdk.cmake" \
	-DCMAKE_BUILD_TYPE="$config" \
	-DCMAKE_C_COMPILER_TARGET=powerpc-xsdk-elf \
	-DCMAKE_C_FLAGS="-mcpu=cell -fno-pic -mcall-xsdk -mstrict-align" \
	-DCMAKE_CXX_FLAGS="-mcpu=cell -fno-pic -mcall-xsdk -mstrict-align" \
	-DGC_SUSPEND=coop \
	-DDISABLE_INTERPRETER=1 \
	-DDISABLE_AOT="$disable_aot" \
	-DDISABLE_EMBEDDED_PDB=1 \
	-DDISABLE_LOG_PROFILER_GZ=1 \
	-DDISABLE_EVENTPIPE=1 \
	-DENABLE_PERFTRACING=0 \
	-DSTATIC_COMPONENTS=1 \
	-DDISABLE_EXECUTABLES=1 \
	-DDISABLE_SHARED_LIBS=1
# The components a static runtime links: the IL marshaller, which P/Invoke needs, and stubs for the debugger, hot
# reload and diagnostics (EventPipe), which the console doesn't have yet.
components=(mono-component-marshal-ilgen-static mono-component-debugger-stub-static
	mono-component-hot_reload-stub-static mono-component-diagnostics_tracing-stub-static)
# Mono's AOT profiler, which a title links to record the methods it runs for the AOT compiler's profile= (CONSOLE.md,
# "Startup").
cmake --build "$out" -j"$jobs" --target monosgen-static "${components[@]}" mono-profiler-aot-static

# System.Native, the C half of the class libraries (files, sockets, time, threads), static: the runtime finds its
# entry points through mono_xsdk_native_lookup (src/native/libs/System.Native/pal_xsdk.c). And
# System.IO.Compression.Native, zlib-ng and Brotli for Deflate, GZip, Zip and Brotli, which a host registers
# (tests/host.c): zlib-ng in plain C (WITH_OPTIM=OFF), with none of its POWER vector code, which Xenon's VMX can't
# run in full.
libs_options=()
libs_targets=(System.Native-Static System.IO.Compression.Native-Static)
if [ -f "$openssl/lib/libcrypto.a" ]; then
	libs_options=(-DOPENSSL_INCLUDE_DIR="$openssl/include" -DOPENSSL_CRYPTO_LIBRARY="$openssl/lib/libcrypto.a"
		-DOPENSSL_SSL_LIBRARY="$openssl/lib/libssl.a")
	libs_targets+=(System.Security.Cryptography.Native.OpenSsl-Static)
fi
cmake -S "$root/src/native/libs" -B "$out/libs" -G Ninja \
	-DCMAKE_TOOLCHAIN_FILE="$xsdk/cmake/xsdk.cmake" \
	-DCMAKE_BUILD_TYPE="$config" \
	-DCMAKE_C_COMPILER_TARGET=powerpc-xsdk-elf \
	-DCMAKE_C_FLAGS="-mcpu=cell -fno-pic -mcall-xsdk -mstrict-align" \
	-DCLR_CMAKE_TARGET_ARCH=ppc \
	-DHAVE_CLOCK_REALTIME_EXITCODE=0 \
	-DSTATIC_LIBS_ONLY=1 \
	-DWITH_OPTIM=OFF \
	"${libs_options[@]}"
cmake --build "$out/libs" -j"$jobs" --target "${libs_targets[@]}"
echo "System.Native (xsdk): $(find "$out/libs" -name 'libSystem.Native.a' | head -1)"
echo "compression (xsdk): $(find "$out/libs" -name 'libSystem.IO.Compression.Native.a' | head -1)"
if [ ${#libs_options[@]} -gt 0 ]; then
	echo "crypto (xsdk): $(find "$out/libs" -name 'libSystem.Security.Cryptography.Native.OpenSsl.a' | head -1) over $openssl"
fi
echo "mono (xsdk): $(find "$out" -name 'libmonosgen-2.0.a' | head -1) and $(find "$out" -name 'libmono-component-*-static.a' | wc -l) component libraries"
