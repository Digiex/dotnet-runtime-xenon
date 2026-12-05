#!/bin/bash
# Builds OpenSSL's libcrypto.a and libssl.a for the console (xsdk) from a release source folder, for
# System.Security.Cryptography.Native: build_openssl.sh <openssl source> [<output>, default
# ~/build/openssl-xsdk]. The target is openssl-xsdk.conf's. It's built static and without assembly (OpenSSL's
# PowerPC assembly doesn't target xsdk). It also leaves out loadable modules, engines and OpenSSL's own sockets:
# SslStream feeds TLS through memory BIOs. Entropy comes from xsdk's getentropy, which XeCryptRandom backs.
set -euo pipefail
here=$(dirname "$(realpath "$0")")
src=$(realpath "$1")
out=${2:-$HOME/build/openssl-xsdk}
XSDK=${XSDK:-$HOME/xsdk}
TOOLCHAIN=${XSDK_TOOLCHAIN:-$HOME/xsdk-gcc}
prefix=$TOOLCHAIN/bin/powerpc-xsdk-elf-
mkdir -p "$out/build"
cd "$out/build"
if [ ! -f Makefile ] || [ "$here/openssl-xsdk.conf" -nt Makefile ] || [ "$0" -nt Makefile ]; then
	CC=${prefix}gcc AR=${prefix}ar RANLIB=${prefix}ranlib \
	perl "$src/Configure" --config="$here/openssl-xsdk.conf" xsdk-ppc32 \
		--prefix="$out" --openssldir=/game:/ssl --libdir=lib \
		no-asm no-shared no-dso no-module no-engine no-afalgeng no-async no-sock no-secure-memory \
		no-tests no-apps no-docs no-ui-console no-uplink \
		-I"$XSDK/include"
fi
make -j"$(nproc)" build_libs
make install_dev > /dev/null
echo "OpenSSL (xsdk): $out/lib/libcrypto.a $out/lib/libssl.a"
