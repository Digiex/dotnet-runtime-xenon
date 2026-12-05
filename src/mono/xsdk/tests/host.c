// A .NET 10 host for the console: starts Mono the way dotnet's own hosts do (monovm_initialize with runtime
// properties, then the JIT) and runs an app's Main: game:\<name>.dll, the name the first line of game:\app.txt
// gives (Hello without one), with the lines after it as arguments. Every .dll beside the title is a trusted platform assembly, as the files of a
// self-contained app are. Linked by src/mono/xsdk/link_check.sh (TITLE=host.c).
#include <dirent.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>

#include <mono/jit/jit.h>
#include <mono/jit/mono-private-unstable.h>
#include <mono/metadata/assembly.h>

// The app's folder, game:, as managed code on Unix takes paths: rooted at '/' (System.Native's pal_xsdk.h). xsdk
// opens it as it is.
#define BASE "/game:/"

#ifdef HOST_CRYPTO
// The crypto shim over OpenSSL, linked in (link_check.sh with CRYPTO=1): its ResolveDllImport table, and the runtime's
// hook for a library's DllImports (mono/utils/mono-xsdk.h).
const void *CryptoResolveDllImport(const char *name);
int mono_xsdk_pinvoke_register_library(const char *module, void *(*resolve)(const char *name));

static void *crypto_lookup(const char *name)
{
	return (void *)CryptoResolveDllImport(name);
}
#endif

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

#define MAX_ARGUMENTS 64

// The app's command line, from app.txt: its first line names the app (BASE<name>.dll, the path being argv[0]), and
// each line after it is an argument.
static int app_arguments(char **argv)
{
	char line[512] = "Hello";
	FILE *file = fopen(BASE "app.txt", "r");
	int argc = 0;

	if (file && fgets(line, sizeof line, file))
		line[strcspn(line, "\r\n")] = '\0';
	argv[argc] = malloc(strlen(BASE) + strlen(line) + sizeof ".dll");
	sprintf(argv[argc++], "%s%s.dll", BASE, line);
	while (file && argc < MAX_ARGUMENTS && fgets(line, sizeof line, file)) {
		line[strcspn(line, "\r\n")] = '\0';
		if (line[0])
			argv[argc++] = strdup(line);
	}
	if (file)
		fclose(file);
	argv[argc] = NULL;
	return argc;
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
	char *argv[MAX_ARGUMENTS + 1];
	int argc = app_arguments(argv);
	MonoAssembly *assembly;
	MonoDomain *domain;
	int status;

#ifdef HOST_CRYPTO
	mono_xsdk_pinvoke_register_library("libSystem.Security.Cryptography.Native.OpenSsl", crypto_lookup);
#endif
	// Path.GetTempPath's folder: /tmp isn't a drive here.
	mkdir(BASE "tmp", 0777);
	setenv("TMPDIR", BASE "tmp/", 0);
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
	status = mono_jit_exec(domain, assembly, argc, argv);
	printf("host: %s returned %d\n", argv[0], status);
	fflush(stdout);
	return status;
}
