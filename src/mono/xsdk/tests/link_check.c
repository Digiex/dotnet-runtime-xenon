// Links a title against libmonosgen-2.0.a to list what the runtime still needs from xsdk or System.Native; built by
// src/mono/xsdk/link_check.sh. Run, it starts the runtime from game:\ and says how far it got: with no
// System.Private.CoreLib beside it yet, Mono stops when it looks for one.
#include <stdio.h>

#include <mono/jit/jit.h>
#include <mono/metadata/assembly.h>

int main(void)
{
	printf("link_check: starting the runtime\n");
	fflush(stdout);
	mono_set_dirs("game:\\", "game:\\");
	mono_set_assemblies_path("game:\\");
	MonoDomain *domain = mono_jit_init_version("LinkCheck", "v4.0.30319");
	printf("link_check: mono_jit_init_version returned %p\n", (void *)domain);
	return domain ? 0 : 1;
}
