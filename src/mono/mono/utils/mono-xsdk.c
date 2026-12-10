/**
 * \file
 * Services Mono needs on xsdk that the console's libraries don't give: P/Invoke into the title's own functions, as
 * there's no dlopen; file "maps" read into memory, as there's no mmap; and executable memory for the JIT from the
 * title's .jit pool (xsdk:docs/GUIDE.md), Mono's 4 MB and whatever the title adds for the code it runs.
 *
 * Licensed under the MIT license. See LICENSE file in the project root for full license information.
 */

#include <config.h>

#ifdef HOST_XSDK

#include <errno.h>
#include <ifaddrs.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/utsname.h>
#include <unistd.h>

#include <glib.h>
#include <xsdk/jit.h>
#include <xsdk/kernel.h>

#include "mono-xsdk.h"

enum {
	/* mono-mmap.h's MONO_MMAP_WRITE, _EXEC, _SHARED and _FIXED, which a copy into memory can't honour. */
	UNMAPPABLE_FLAGS = (1 << 1) | (1 << 2) | (1 << 5) | (1 << 7),
	READ_CHUNK_BYTES = 1024 * 1024,
	JIT_ALIGNMENT = 16,
};

static pthread_mutex_t registry_lock = PTHREAD_MUTEX_INITIALIZER;
/* "module!name" to the function's address, and each module registered. */
static GHashTable *functions;
static GHashTable *modules;

/*
 * Whole native libraries a title links, each by its DllImport name's start and its own resolver (a ResolveDllImport
 * table, as System.Native's): the crypto shim and OpenSSL, say, which only titles that use them carry.
 */
#define MAX_LIBRARIES 8
static struct {
	char *module;
	void *(*resolve) (const char *name);
} libraries [MAX_LIBRARIES];
static int library_count;

/*
 * Mono's own 4 MB of the title's .jit pool are in mono-xsdk-jit-pool.c, which this symbol brings into the link unless
 * the title defines it and lays out the whole pool itself.
 */
extern const int mono_xsdk_jit_pool_owner;

static pthread_mutex_t jit_lock = PTHREAD_MUTEX_INITIALIZER;
static unsigned char *jit_pool;
static size_t jit_pool_bytes;
static size_t jit_used;

/* What Mono's class libraries P/Invoke in "libc" that xsdk has: System's Platform.CheckOS, and its network interfaces,
 * which a socket asks for; and what libraries written for Linux do: Avalonia's UnmanagedBlob maps its pixel buffers
 * with mmap (anonymous and private, the only maps xsdk's mmap makes, with Linux's flag values). */
static const struct {
	const char *name;
	void *address;
} libc_functions [] = {
	{ "freeifaddrs", (void *)freeifaddrs },
	{ "getifaddrs", (void *)getifaddrs },
	{ "mmap", (void *)mmap },
	{ "munmap", (void *)munmap },
	{ "uname", (void *)uname },
};

static const char *
module_base (const char *module)
{
	const char *base = module;

	for (const char *c = module; *c; c++) {
		if (*c == '/' || *c == '\\')
			base = c + 1;
	}
	return base;
}

/* System.Native, or the library Mono's dllmap names for it (data/config.in), on any path: built into this library. */
static gboolean
is_system_native (const char *module)
{
	const char *base = module_base (module);

	return g_str_has_prefix (base, "System.Native") || g_str_has_prefix (base, "libSystem.Native") ||
		g_str_has_prefix (base, "libmono-native");
}

enum {
	/* xboxkrnl.exe's XexLoadImage, which xsdk doesn't import (Silverdash360's AppCommands.cs calls it so). */
	XEX_LOAD_IMAGE_ORDINAL = 409,
	/* A DLL (8) into the title's process (1): the console refuses 8 alone from a title (xsdk-built DLLs' notes). */
	XEX_LOAD_DLL_FLAGS = 9,
	XEX_PATH_BYTES = 260,
};

typedef NTSTATUS (*XexLoadImageFunction) (const char *path, uint32_t flags, uint32_t minimum_version, HANDLE *module);

static pthread_mutex_t xex_lock = PTHREAD_MUTEX_INITIALIZER;

/*
 * The kernel's path for a module to load: "GAME:\<name>" for a bare name, as Silverlight's runtime loaded a DllImport's
 * module; a path the title gives as /dev:/dir/name, the form .NET's paths take here (pal_xsdk.c), as dev:\dir\name.
 */
static gboolean
xex_path (const char *module, char *path, size_t path_bytes)
{
	const char *at = module [0] == '/' ? module + 1 : module;
	int written;

	if (strchr (at, ':'))
		written = snprintf (path, path_bytes, "%s", at);
	else
		written = snprintf (path, path_bytes, "GAME:\\%s", module_base (module));
	if (written < 0 || (size_t)written >= path_bytes)
		return FALSE;
	for (char *c = path; *c; c++) {
		if (*c == '/')
			*c = '\\';
	}
	return TRUE;
}

/*
 * A module of the console's, its exports taken by ordinal as Silverlight's runtime let titles take them:
 * [DllImport("xam.xex", EntryPoint = "#714")] is XAM's export 714 (XamShowMessageBoxUI), the address an import of the
 * .xex would bind (XexGetProcedureAddress). One already loaded (xam.xex, xboxkrnl.exe) is used as it is; another, a
 * DLL beside the title such as unrar360.dll, is loaded the first time it's asked for and stays loaded. Only names
 * ending in ".xex", ".exe" or ".dll" ask the kernel, so Mono's probes for other libraries don't. A module that isn't
 * there, or that the console won't load (its base address taken: STATUS_CONFLICTING_ADDRESSES), is no module, and the
 * P/Invoke throws DllNotFoundException rather than calling through nothing.
 */
static HANDLE
xex_module (const char *module)
{
	const char *base = module_base (module);
	size_t length = strlen (base);
	HANDLE handle = 0;
	HANDLE kernel = 0;
	void *load = NULL;
	char path [XEX_PATH_BYTES];
	NTSTATUS status;

	if (length < 5 || (g_ascii_strcasecmp (base + length - 4, ".xex") != 0 &&
	    g_ascii_strcasecmp (base + length - 4, ".exe") != 0 && g_ascii_strcasecmp (base + length - 4, ".dll") != 0))
		return 0;
	pthread_mutex_lock (&xex_lock);
	if (XexGetModuleHandle (base, &handle) != 0 || !handle) {
		handle = 0;
		if (xex_path (module, path, sizeof (path)) && XexGetModuleHandle ("xboxkrnl.exe", &kernel) == 0 &&
		    NT_SUCCESS (XexGetProcedureAddress (kernel, XEX_LOAD_IMAGE_ORDINAL, &load)) && load) {
			status = ((XexLoadImageFunction)load) (path, XEX_LOAD_DLL_FLAGS, 0, &handle);
			if (!NT_SUCCESS (status))
				handle = 0;
		}
	}
	pthread_mutex_unlock (&xex_lock);
	return handle;
}

/*
 * "#<ordinal>", decimal or 0x hex, and nothing after it: Mono asks for "#714W" before "#714" for a Unicode import, and
 * that must miss rather than take export 714 for a name it doesn't have.
 */
static void *
xex_lookup (const char *module, const char *name)
{
	char *end;
	unsigned long ordinal;
	HANDLE handle;
	void *address = NULL;

	if (name [0] != '#' || name [1] < '0' || name [1] > '9')
		return NULL;
	errno = 0;
	ordinal = strtoul (name + 1, &end, 0);
	if (*end != '\0' || errno != 0 || ordinal == 0 || ordinal > 0xFFFF)
		return NULL;
	handle = xex_module (module);
	if (!handle || !NT_SUCCESS (XexGetProcedureAddress (handle, (uint32_t)ordinal, &address)))
		return NULL;
	return address;
}

/* The C library, by its DllImport name or the one Mono's dllmap gives it (data/config.in): the title's own. */
static gboolean
is_libc (const char *module)
{
	const char *base = module_base (module);

	return strcmp (base, "libc") == 0 || g_str_has_prefix (base, "libc.so");
}

static void *
libc_lookup (const char *name)
{
	for (size_t i = 0; i < G_N_ELEMENTS (libc_functions); i++) {
		if (strcmp (libc_functions [i].name, name) == 0)
			return libc_functions [i].address;
	}
	return NULL;
}

static char *
function_key (const char *module, const char *name)
{
	return g_strconcat (module, "!", name, (const char *)NULL);
}

int
mono_xsdk_pinvoke_register (const char *module, const char *name, void *address)
{
	if (!module || !name || !address) {
		errno = EINVAL;
		return -1;
	}
	pthread_mutex_lock (&registry_lock);
	if (!functions) {
		functions = g_hash_table_new_full (g_str_hash, g_str_equal, g_free, NULL);
		modules = g_hash_table_new_full (g_str_hash, g_str_equal, g_free, NULL);
	}
	g_hash_table_insert (functions, function_key (module, name), address);
	g_hash_table_insert (modules, g_strdup (module), GINT_TO_POINTER (1));
	pthread_mutex_unlock (&registry_lock);
	return 0;
}

int
mono_xsdk_pinvoke_register_library (const char *module, void *(*resolve) (const char *name))
{
	int result = 0;

	if (!module || !resolve) {
		errno = EINVAL;
		return -1;
	}
	pthread_mutex_lock (&registry_lock);
	if (library_count == MAX_LIBRARIES) {
		errno = ENOMEM;
		result = -1;
	} else {
		libraries [library_count].module = g_strdup (module);
		libraries [library_count].resolve = resolve;
		library_count++;
	}
	pthread_mutex_unlock (&registry_lock);
	return result;
}

/* The resolver of the registered library MODULE names, on any path, or NULL. */
static void *(*library_resolver (const char *module)) (const char *name)
{
	const char *base = module_base (module);
	void *(*resolve) (const char *name) = NULL;

	pthread_mutex_lock (&registry_lock);
	for (int i = 0; i < library_count && !resolve; i++) {
		if (g_str_has_prefix (base, libraries [i].module))
			resolve = libraries [i].resolve;
	}
	pthread_mutex_unlock (&registry_lock);
	return resolve;
}

int
mono_xsdk_pinvoke_has_module (const char *module)
{
	int found;

	if (!module)
		return 0;
	if (strcmp (module, "__Internal") == 0 || is_system_native (module) || is_libc (module) ||
	    library_resolver (module))
		return 1;
	pthread_mutex_lock (&registry_lock);
	found = modules && g_hash_table_lookup (modules, module) != NULL;
	pthread_mutex_unlock (&registry_lock);
	return found || xex_module (module) != 0;
}

void *
mono_xsdk_pinvoke_lookup (const char *module, const char *name)
{
	char *key;
	void *address = NULL;
	void *(*resolve) (const char *name);

	if (!module || !name)
		return NULL;
	if (is_system_native (module))
		return mono_xsdk_native_lookup (name);
	if (is_libc (module))
		return libc_lookup (name);
	resolve = library_resolver (module);
	if (resolve)
		return resolve (name);
	key = function_key (module, name);
	pthread_mutex_lock (&registry_lock);
	if (functions)
		address = g_hash_table_lookup (functions, key);
	pthread_mutex_unlock (&registry_lock);
	g_free (key);
	return address ? address : xex_lookup (module, name);
}

void *
mono_xsdk_file_map (size_t length, int flags, int fd, uint64_t offset, void **ret_handle)
{
	uint8_t *buffer;
	size_t done = 0;

	if (!ret_handle) {
		errno = EINVAL;
		return NULL;
	}
	if ((flags & UNMAPPABLE_FLAGS) || offset > INT32_MAX) {
		errno = ENOTSUP;
		return NULL;
	}
	buffer = (uint8_t *)malloc (length ? length : 1);
	if (!buffer)
		return NULL;
	while (done < length) {
		size_t chunk = MIN (length - done, READ_CHUNK_BYTES);
		ssize_t bytes = pread (fd, buffer + done, chunk, (off_t)(offset + done));

		if (bytes < 0 && errno == EINTR)
			continue;
		if (bytes <= 0) {
			if (bytes == 0)
				errno = EIO;
			free (buffer);
			return NULL;
		}
		done += (size_t)bytes;
	}
	*ret_handle = NULL;
	return buffer;
}

int
mono_xsdk_file_unmap (void *addr, void *handle)
{
	free (addr);
	return 0;
}

char *
mono_xsdk_short_file_name (const char *name)
{
	const char *extension = strrchr (name, '.');
	size_t extension_length = extension ? strlen (extension) : 0;
	size_t kept;
	/* FNV-1a, 32 bits, over the name in lower case, as FATX matches names without case. */
	guint32 hash = 2166136261u;

	for (const char *c = name; *c; c++)
		hash = (hash ^ (guint8)g_ascii_tolower (*c)) * 16777619u;
	/* An extension too long to keep is part of the name. */
	if (extension_length > MONO_XSDK_FILE_NAME_MAX - 10) {
		extension = NULL;
		extension_length = 0;
	}
	kept = MONO_XSDK_FILE_NAME_MAX - extension_length - 9;
	return g_strdup_printf ("%.*s~%08x%s", (int)kept, name, hash, extension ? extension : "");
}

/*
 * What a title may define to own its pool (src/mono/xsdk/tests/host.c): where the pool is, for a pool that runs past
 * the .jit sections the linker laid out (pages added to the image after the link), and what happens when it's full,
 * before the JIT is told there's no room, which it can't recover from. Weak: a title that defines neither has the
 * linked pool, and the warning below.
 */
extern void mono_xsdk_title_jit_pool (void **base, size_t *bytes) __attribute__ ((weak));
extern void mono_xsdk_title_jit_pool_full (size_t pool_bytes, size_t used, size_t wanted) __attribute__ ((weak));

void *
mono_xsdk_jit_alloc (size_t size)
{
	unsigned char *result = NULL;
	size_t aligned;

	if (size > SIZE_MAX - (JIT_ALIGNMENT - 1))
		return NULL;
	aligned = MAX ((size + JIT_ALIGNMENT - 1) & ~(size_t)(JIT_ALIGNMENT - 1), JIT_ALIGNMENT);
	pthread_mutex_lock (&jit_lock);
	if (!jit_pool) {
		void *base;

		if (mono_xsdk_title_jit_pool)
			mono_xsdk_title_jit_pool (&base, &jit_pool_bytes);
		else
			xsdk_jit_pool (&base, &jit_pool_bytes);
		jit_pool = (unsigned char *)base;
		(void)*(volatile const int *)&mono_xsdk_jit_pool_owner;
	}
	if (aligned <= jit_pool_bytes - jit_used) {
		result = jit_pool + jit_used;
		jit_used += aligned;
	}
	pthread_mutex_unlock (&jit_lock);
	if (!result && mono_xsdk_title_jit_pool_full)
		mono_xsdk_title_jit_pool_full (jit_pool_bytes, mono_xsdk_jit_used (), size);
	if (!result)
		g_warning ("xsdk: the title's .jit pool of %u bytes has no room for %u more; add a .jit section to it (docs/README-xsdk.md)",
			(unsigned)jit_pool_bytes, (unsigned)size);
	return result;
}

size_t
mono_xsdk_jit_used (void)
{
	size_t used;

	pthread_mutex_lock (&jit_lock);
	used = jit_used;
	pthread_mutex_unlock (&jit_lock);
	return used;
}

/*
 * Whether the range, of the title's image, is code the title can write: the AOT runtime turns resolved PLT entries into
 * direct branches there (aot-runtime.c, mono_aot_patch_plt_entry ()). elf2xex marks .text Code, as it does .jit, the
 * pool written code runs from: the kernel reports those pages execute-read (0x20), and writes to them stick (xsdk's
 * docs/GUIDE.md and HARDWARE.md, milestone 55). Pages of other kinds are refused.
 */
int
mono_xsdk_code_writable (void *start, size_t size)
{
	const uintptr_t page = 65536;
	uintptr_t base = (uintptr_t)start & ~(page - 1);
	uintptr_t end = ((uintptr_t)start + size + page - 1) & ~(page - 1);
	uint32_t first, last;

	if (!size)
		return 0;
	first = MmQueryAddressProtect ((uint32_t)base) & 0xFF;
	last = MmQueryAddressProtect ((uint32_t)(end - page)) & 0xFF;
	return (first == 0x20 || first == 0x40) && (last == 0x20 || last == 0x40);
}

void
mono_xsdk_instruction_sync (void)
{
	__asm__ volatile ("isync" : : : "memory");
}

/*
 * System.Native's table (src/native/libs/System.Native/entrypoints.c), which .NET 10 builds apart from the runtime: a
 * title links libSystem.Native.a beside libmonosgen-2.0.a (src/mono/xsdk/build.sh builds both).
 */
extern const void *SystemResolveDllImport (const char *name);

void *
mono_xsdk_native_lookup (const char *name)
{
	return (void *)SystemResolveDllImport (name);
}

#endif
