// What makes the host a module that tests/stub.c loads (link_check.sh, HOST_MODULE): its XEX entry, which the kernel
// calls under its loader lock as the module loads and for each thread that starts and ends, does nothing; the C
// runtime's startup, which runs constructors, main and exit, is export 1, which the stub calls on the title's main
// thread once XexLoadImageFromMemory has returned.
#include <stdint.h>

#include "xsdk/export.h"

void xsdk_start(void);

int DllMain(void *module, uint32_t reason, void *reserved)
{
	(void)module;
	(void)reason;
	(void)reserved;
	return 1;
}

__attribute__((noreturn)) void host_start(void)
{
	xsdk_start();
	for (;;)
		;
}
XSDK_EXPORT(1, host_start);
