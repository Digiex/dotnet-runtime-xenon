// A .NET 10 host for the console: starts Mono the way dotnet's own hosts do (monovm_initialize with runtime
// properties, then the JIT) and runs an app's Main: game:\<name>.dll, the name the first line of game:\app.txt
// gives (Hello without one). Every .dll beside the title is a trusted platform assembly, as the files of a
// self-contained app are. Linked by src/mono/xsdk/link_check.sh (TITLE=host.c).
#include <dirent.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <mono/jit/jit.h>
#include <mono/jit/mono-private-unstable.h>
#include <mono/metadata/assembly.h>

// The app's folder: xsdk takes / or \ in a path, and / is what eglib and managed Unix code split on.
#define BASE "game:/"

static int ends_with_dll(const char *name)
{
	size_t length = strlen(name);
	return length > 4 && strcasecmp(name + length - 4, ".dll") == 0;
}

// BASE's .dll files, ';'-separated (xsdk's search-path separator, as on Windows).
static char *trusted_platform_assemblies(void)
{
	size_t length = 0, size = 4096;
	char *list = malloc(size);
	DIR *folder = opendir(BASE);
	struct dirent *entry;

	if (!list || !folder) {
		printf("host: can't list %s\n", BASE);
		exit(1);
	}
	list[0] = '\0';
	while ((entry = readdir(folder)) != NULL) {
		size_t needed = strlen(BASE) + strlen(entry->d_name) + 2;
		if (!ends_with_dll(entry->d_name))
			continue;
		if (length + needed >= size) {
			size = (size + needed) * 2;
			list = realloc(list, size);
		}
		length += (size_t)sprintf(list + length, "%s%s%s", length ? ";" : "", BASE, entry->d_name);
	}
	closedir(folder);
	return list;
}

// The app's path: BASE, the name in app.txt, .dll.
static char *app_path(void)
{
	char name[256] = "Hello";
	FILE *file = fopen(BASE "app.txt", "r");
	char *path;

	if (file) {
		if (fgets(name, sizeof name, file))
			name[strcspn(name, "\r\n")] = '\0';
		fclose(file);
	}
	path = malloc(strlen(BASE) + strlen(name) + sizeof ".dll");
	sprintf(path, "%s%s.dll", BASE, name);
	return path;
}

int main(void)
{
	const char *keys[] = {
		"TRUSTED_PLATFORM_ASSEMBLIES",
		"APP_PATHS",
		"APP_CONTEXT_BASE_DIRECTORY",
		"RUNTIME_IDENTIFIER",
		// The console has no ICU.
		"System.Globalization.Invariant",
	};
	const char *values[] = {trusted_platform_assemblies(), BASE, BASE, "linux-ppc", "true"};
	char *argv[] = {app_path(), NULL};
	MonoAssembly *assembly;
	MonoDomain *domain;
	int status;

	printf("host: starting .NET (%s)\n", values[0]);
	fflush(stdout);
	status = monovm_initialize((int)(sizeof keys / sizeof keys[0]), keys, values);
	if (status != 0) {
		printf("host: monovm_initialize failed: 0x%x\n", status);
		return 1;
	}
	domain = mono_jit_init_version("app", "v4.0.30319");
	if (!domain) {
		printf("host: the JIT didn't start\n");
		return 1;
	}
	assembly = mono_assembly_open(argv[0], NULL);
	if (!assembly) {
		printf("host: can't open %s\n", argv[0]);
		return 1;
	}
	status = mono_jit_exec(domain, assembly, 1, argv);
	printf("host: %s returned %d\n", argv[0], status);
	fflush(stdout);
	return status;
}
