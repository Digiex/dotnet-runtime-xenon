// For the native halves of the checks host.c runs (native_abi*.c, native_gc.c, from mono-xenon's xsdk/tests): the
// runtime's registry of "__Internal" functions (mono/utils/mono-xsdk.h, which titles can't include), and the hook
// host.c calls before the app's Main to register them.
#pragma once

int mono_xsdk_pinvoke_register(const char *module, const char *name, void *address);
int mono_test_register(void);
