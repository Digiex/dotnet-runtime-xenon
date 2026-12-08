/**
 * \file
 * Mono's own 4 MB of the title's .jit pool (mono-xsdk.c, xsdk:docs/GUIDE.md): the linker lays every .jit section side
 * by side as the one pool (xsdk:src/xsdk.ld), so a title that runs more code adds a section of its own.
 *
 * It's a file of its own so that a title can lay the whole pool out itself: one that defines mono_xsdk_jit_pool_owner
 * leaves this archive member out of the link, and its 4 MB with it. The pool is part of the image, zeros the XEX
 * doesn't store but the loader maps and hashes all the same, so a title of AOT images, which needs little of it, loads
 * sooner with a smaller one (src/mono/xsdk/tests/host.c).
 *
 * Licensed under the MIT license. See LICENSE file in the project root for full license information.
 */

#include <config.h>

#ifdef HOST_XSDK

__asm__ (".section .jit.mono,\"awx\",@nobits\n"
	"\t.balign 0x10000\n"
	"\t.skip 0x400000\n"
	"\t.previous\n");

/* What mono-xsdk.c refers to, so that this file is linked unless the title defines it. */
const int mono_xsdk_jit_pool_owner = 0;

#endif
