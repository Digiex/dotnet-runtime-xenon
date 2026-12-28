// A .NET 10 host for the console: starts Mono the way dotnet's own hosts do (monovm_initialize with runtime
// properties, then the JIT) and runs an app's Main: game:\<name>.dll, the name the first line of game:\app.txt
// gives (Hello without one), with the lines after it as arguments. Every .dll beside the title is a trusted platform assembly, as the files of a
// self-contained app are; names.txt maps the ones renamed to fit the drive's 42 characters back to their names.
// Linked by src/mono/xsdk/link_check.sh (TITLE=host.c).
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <malloc.h>
#include <string.h>
#include <strings.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

#include <mono/jit/jit.h>
#include <mono/jit/mono-private-unstable.h>
#include <mono/metadata/appdomain.h>
#include <mono/metadata/assembly.h>
#include <mono/metadata/debug-helpers.h>
#include <mono/metadata/image.h>
#include <mono/metadata/profiler.h>
#include <mono/metadata/threads.h>
#include <xsdk/gpu.h>
#include <xsdk/jit.h>
#include <xsdk/kernel.h>
#include <xsdk/log.h>
#include <xsdk/net.h>
#include <xsdk/present.h>
#include <xsdk/terminate.h>
#include <xsdk/thread.h>
#include <xsdk/xam.h>
#include "host_font.h"
#include "host_job.h"
#ifdef HOST_V4X
#include <xsdk/splash.h>
#endif

// The title's sockets (xsdk/net.h). XAM's own are 32 stream sockets and 8 datagram, for everything the title does:
// HttpClient's pooled connections, a listener and each connection it takes, a player's, a debug channel's. A socket
// closed is held a while yet, so an app that serves or relays HTTP ran out (WSAENOBUFS, "No buffer space available"
// from Socket's constructor). XAM takes up to 232 of each (xsdk:docs/HARDWARE.md, milestone 56).
//
// The receive buffer, XAM's 16 KB by default, is the TCP window: a download can't go faster than it per round trip,
// so from a host 25 ms away 16 KB held HttpClient to 0.75 MB/s. 63 KB is the most XNetStartup takes; a socket can ask
// for up to 255 KB more with SO_RCVBUF. The send buffer stays XAM's.
#ifndef HOST_STREAM_SOCKETS
#define HOST_STREAM_SOCKETS 128
#endif
#ifndef HOST_DATAGRAM_SOCKETS
#define HOST_DATAGRAM_SOCKETS 32
#endif
#ifndef HOST_RECEIVE_KB
#define HOST_RECEIVE_KB 63
#endif
const XsdkNetworkLimits xsdk_network_limits = {
	.stream_sockets = HOST_STREAM_SOCKETS,
	.datagram_sockets = HOST_DATAGRAM_SOCKETS,
	.receive_kb = HOST_RECEIVE_KB,
};

// How much of the .jit pool the JIT has taken (mono/utils/mono-xsdk.h), printed at the end of a run.
size_t mono_xsdk_jit_used(void);

// The app's folder, game:, as managed code on Unix takes paths: rooted at '/' (System.Native's pal_xsdk.h). xsdk
// opens it as it is.
#define BASE "/game:/"

// The title's .jit pool (mono-xsdk.c; xsdk:docs/GUIDE.md), all of it laid out here: HOST_JIT_POOL bytes, from
// link_check.sh's JIT_POOL, in place of the runtime's own 4 MB (mono-xsdk-jit-pool.c, which defining
// mono_xsdk_jit_pool_owner leaves out of the link). 16 MB by default: `mono --regression` compiles every test again
// under each of 22 optimisation sets, and Mono's code is never freed. A title of AOT images takes less: the pool is
// part of the image, zeros the XEX doesn't store but the loader still maps, and 12 MB of it cost 0.3 s of launch and
// as much memory.
#ifndef HOST_JIT_POOL
#define HOST_JIT_POOL 0x1000000
#endif
#define HOST_STRING_(x) #x
#define HOST_STRING(x) HOST_STRING_(x)
const int mono_xsdk_jit_pool_owner = 1;
__asm__(".section .jit.host,\"awx\",@nobits\n"
	".balign 0x10000\n"
	".skip " HOST_STRING(HOST_JIT_POOL) "\n"
	".previous\n");

// The pool runs to the image's end, which can be past the link's: .jit is the image's last section (xsdk.ld), and a
// pool's size can be set after the link by adding pages of code there, as the Xbox 360 ADK's adk360 does for
// Adk360AotJitPool, with the image's size in its PE headers. So the pool ends where the image does: its base, where
// the loader maps the PE headers, plus their SizeOfImage. The linked pool if the headers don't read as expected.
// HOST_IMAGE_BASE is the link's (link_check.sh, HOST_MODULE): a host that a stub loads as a module isn't at a title's base.
#ifndef HOST_IMAGE_BASE
#define HOST_IMAGE_BASE 0x82000000u
#endif
#define HOST_IMAGE_LIMIT 0x90000000u

static uint32_t read_le32(const volatile uint8_t *at)
{
	return (uint32_t)at[0] | (uint32_t)at[1] << 8 | (uint32_t)at[2] << 16 | (uint32_t)at[3] << 24;
}

void mono_xsdk_title_jit_pool(void **base, size_t *bytes)
{
	xsdk_jit_pool(base, bytes);
	const volatile uint8_t *image = (const volatile uint8_t *)HOST_IMAGE_BASE;
	if (image[0] != 'M' || image[1] != 'Z')
		return;
	const uint32_t nt = read_le32(image + 0x3C);
	if (nt > 0x400 || image[nt] != 'P' || image[nt + 1] != 'E' || image[nt + 2] || image[nt + 3])
		return;
	const uint32_t end = HOST_IMAGE_BASE + read_le32(image + nt + 0x50);
	const uint32_t linked_end = (uint32_t)(uintptr_t)*base + (uint32_t)*bytes;
	if (end > linked_end && end <= HOST_IMAGE_LIMIT)
		*bytes = end - (uint32_t)(uintptr_t)*base;
}

// How the app ended, where it wasn't by returning from Main or exiting with 0: game:\last-exit.txt, which the app's next
// start reads and deletes (Xbox360ADK's CrashReport) to say so. Its first line is "status=<decimal>", its second "reason=<one line>", and the
// rest is for whoever looks into it: the signal, the JIT pool, and the end of the log, with the exception or assertion
// that Mono printed. Any other end that runs this process's _exit writes it (xsdk_on_exit): an unhandled exception on any
// thread, an exit with another status, an assertion or abort, a full JIT pool. Xbox Home's end and a fault the console
// stops the title for don't come here, and a compile run doesn't write it. Main's own status isn't recorded: an app that
// got to return it has had its say. Nor is a file the app wrote in this run written over, as it knows its exception better.
//
// It runs on whichever thread ends the title, which may hold newlib's and the runtime's locks: so raw kernel calls and
// static buffers alone.
#define LAST_EXIT_PATH "game:\\last-exit.txt"
#define LAST_EXIT_REASON_BYTES 400
#define LAST_EXIT_TAIL_BYTES 4096
// Set where the host itself ends the app and knows why.
static char end_reason[LAST_EXIT_REASON_BYTES];
// Set once Main has returned.
static volatile int main_returned;
// When the file there at the start, one nobody has read, was written; 0 without one.
static uint64_t last_exit_written;

static const char last_exit_path[] = LAST_EXIT_PATH;
static const ANSI_STRING last_exit_name = {
	.length = sizeof last_exit_path - 1,
	.maximum_length = sizeof last_exit_path,
	.pointer = last_exit_path,
};
static const OBJECT_ATTRIBUTES last_exit_attributes = {.root_directory = OB_DOS_DEVICES, .name = &last_exit_name};

static uint64_t last_exit_time(void)
{
	FILE_NETWORK_OPEN_INFORMATION information;
	return NT_SUCCESS(NtQueryFullAttributesFile(&last_exit_attributes, &information)) ? (uint64_t)information.last_write_time : 0;
}

static void write_last_exit(int status, int signal)
{
	static char tail[LAST_EXIT_TAIL_BYTES], reason[LAST_EXIT_REASON_BYTES], text[LAST_EXIT_TAIL_BYTES + 1024];
	if (signal == 0 && !end_reason[0] && (main_returned || status == 0))
		return;
	const uint64_t written = last_exit_time();
	if (written && written != last_exit_written)
		return;
	(void)xsdk_log_tail(tail, sizeof tail);
	if (end_reason[0])
		snprintf(reason, sizeof reason, "%s", end_reason);
	else
		host_exit_reason(tail, status, signal, reason, sizeof reason);
	void *pool;
	size_t pool_bytes;
	mono_xsdk_title_jit_pool(&pool, &pool_bytes);
	const int length = snprintf(text, sizeof text,
		"status=%d\nreason=%s\nJIT pool: %u KB used of %u KB\nThe end of the log:\n%s", status, reason,
		(unsigned)(mono_xsdk_jit_used() >> 10), (unsigned)(pool_bytes >> 10), tail);
	IO_STATUS_BLOCK io;
	HANDLE file;
	if (length <= 0 || !NT_SUCCESS(NtCreateFile(&file, GENERIC_WRITE | SYNCHRONIZE, &last_exit_attributes, &io, NULL,
			FILE_ATTRIBUTE_NORMAL, 0, FILE_OVERWRITE_IF, FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE)))
		return;
	const uint32_t bytes = (uint32_t)((size_t)length < sizeof text ? (size_t)length : sizeof text - 1);
	(void)NtWriteFile(file, 0, NULL, NULL, &io, text, bytes, NULL);
	(void)NtClose(file);
}

// A full pool, before the JIT is told there's no room, which it can't come back from (an assertion in mini.c, and
// abort). The app ends here instead, saying how to give it room: the log says it in full, and XAM's notification says
// to look there. The notification is queued and the app ends at once: XAM shows it once the title has ended (it draws
// notifications into the frames a title swaps, which an app whose screen doesn't change doesn't). Ends through _exit,
// as abort would, with no atexit handlers: this thread is in the JIT and holds the runtime's locks. Another thread
// whose pool runs out meanwhile waits for the end.
#define HOST_EXIT_JIT_POOL_FULL 3
#define HOST_NOTIFY_TYPE 14
#define HOST_NOTIFY_ANY_USER 0xFF
#define HOST_NOTIFY_HIGH_PRIORITY 2

void mono_xsdk_title_jit_pool_full(size_t pool_bytes, size_t used, size_t wanted)
{
	static int ending;
	if (__atomic_exchange_n(&ending, 1, __ATOMIC_ACQ_REL)) {
		for (;;)
			(void)xsdk_thread_sleep(1000);
	}
	printf("host: the JIT's pool is full: %u KB of %u KB used, %u bytes more wanted, so the app ends here.\n",
		(unsigned)(used >> 10), (unsigned)(pool_bytes >> 10), (unsigned)wanted);
	printf("host: give it room: build with a larger pool (-p:Adk360AotJitPool=0x1000000 for 16 MB), or compile more of "
		"its assemblies ahead of time (aot-assemblies.txt beside the project), the ones whose code runs through the "
		"JIT (Xbox 360 ADK, docs/aot.md).\n");
	fflush(stdout);
	static const char text[] = "Out of JIT memory: the app has ended. Its default.log says how to fix it.";
	uint16_t wide[sizeof text];
	for (size_t i = 0; i < sizeof text; i++)
		wide[i] = (uint16_t)text[i];
	XNotifyQueueUI(HOST_NOTIFY_TYPE, HOST_NOTIFY_ANY_USER, HOST_NOTIFY_HIGH_PRIORITY, wide, NULL);
	snprintf(end_reason, sizeof end_reason, "the JIT's pool is full: %u KB of %u KB used, %u bytes more wanted",
		(unsigned)(used >> 10), (unsigned)(pool_bytes >> 10), (unsigned)wanted);
	printf("exit: the JIT's pool is full\n");
	fflush(stdout);
	_exit(HOST_EXIT_JIT_POOL_FULL);
}

// System.IO.Compression.Native, zlib-ng and Brotli, linked in (build.sh, link_check.sh): its ResolveDllImport table,
// for Deflate, GZip, Zip and Brotli.
const void *CompressionResolveDllImport(const char *name);

static void *compression_lookup(const char *name)
{
	return (void *)CompressionResolveDllImport(name);
}

#ifdef HOST_CRYPTO
// The crypto shim over OpenSSL, linked in (link_check.sh with CRYPTO=1): its ResolveDllImport table.
const void *CryptoResolveDllImport(const char *name);

static void *crypto_lookup(const char *name)
{
	return (void *)CryptoResolveDllImport(name);
}
#endif

// The runtime's hook for a library's DllImports (mono/utils/mono-xsdk.h).
int mono_xsdk_pinvoke_register_library(const char *module, void *(*resolve)(const char *name));
// Prebuilt static libraries linked in (link_check.sh's NATIVE_LIBS), each with the name its DllImports use and the
// lookup over its table; natives.c lists them, and a name of 0 ends the list.
extern const struct {
	const char *name;
	void *(*lookup)(const char *name);
} xsdk_native_libraries[] __attribute__((weak));
#ifdef HOST_SKIA
// SkiaSharp's and HarfBuzzSharp's native halves, linked in (link_check.sh with SKIA=1): the tables pinvoke_table.sh
// writes from their archives.
void *skia_lookup(const char *name);
void *harfbuzz_lookup(const char *name);
#endif

static int ends_with_dll(const char *name)
{
	size_t length = strlen(name);
	return length > 4 && strcasecmp(name + length - 4, ".dll") == 0;
}

// A package in one file (the Xbox 360 ADK's Adk360SingleFile): the assemblies, the AOT images and the lists that name
// them follow the XEX in default.xex, which the console's loader reads by its headers' sizes and no further. The file
// ends with 32 bytes: BUNDLE_MAGIC, then the index's offset, its bytes and the number of files, big-endian; the
// index is text, a line each, "<offset> <bytes there> <the file's bytes> <name>". A file that takes fewer bytes there
// than it has is one LZ4 block, unpacked as it's read (lz4_block.h): a third of the images' bytes to read, and the
// console is still given plain images, which it loads sooner than compressed ones. The bundle's file goes before
// one of its name beside default.xex, which a build copied over an older one's files leaves there; what isn't in the
// bundle is read from its file: the app's own assemblies, an image compiled on the console, the lists.
#include "lz4_block.h"
#define BUNDLE_MAGIC "ADK360 BUNDLE 2\n"
struct bundle_entry {
	char *name;
	// Where it is, the bytes it takes there, and its own.
	uint32_t offset, packed, bytes;
	// Beside default.xex too: this one is used.
	int loose;
	// Read whole for the runtime (mono_xsdk_bundle_assembly), once.
	void *data;
};
static struct bundle_entry *bundle;
static int bundle_count, bundle_file = -1;
static pthread_mutex_t bundle_lock = PTHREAD_MUTEX_INITIALIZER;

static void open_bundle(void)
{
	struct stat info;
	struct {
		char magic[16];
		uint32_t offset, bytes, count, reserved;
	} footer;
	const int file = open(BASE "default.xex", O_RDONLY);
	if (file < 0)
		return;
	char *index = NULL;
	if (fstat(file, &info) != 0 || info.st_size < (off_t)sizeof footer ||
		pread(file, &footer, sizeof footer, info.st_size - (off_t)sizeof footer) != (ssize_t)sizeof footer ||
		memcmp(footer.magic, BUNDLE_MAGIC, sizeof footer.magic) != 0) {
		close(file);
		return;
	}
	if (footer.count == 0 || footer.count > 4096 || footer.bytes > (1u << 20) ||
		(uint64_t)footer.offset + footer.bytes > (uint64_t)info.st_size || !(index = malloc(footer.bytes + 1)) ||
		!(bundle = calloc(footer.count, sizeof *bundle)) ||
		pread(file, index, footer.bytes, (off_t)footer.offset) != (ssize_t)footer.bytes) {
		printf("host: default.xex's bundle can't be read\n");
		close(file);
		return;
	}
	index[footer.bytes] = 0;
	char *rest = index;
	for (char *line; (line = strtok_r(rest, "\r\n", &rest)) && bundle_count < (int)footer.count;) {
		char *end;
		const unsigned long offset = strtoul(line, &end, 10);
		const unsigned long packed = strtoul(end, &end, 10);
		const unsigned long bytes = strtoul(end, &end, 10);
		if (*end != ' ' || !end[1] || (uint64_t)offset + packed > (uint64_t)info.st_size || packed > bytes)
			continue;
		bundle[bundle_count++] = (struct bundle_entry){
			.name = end + 1, .offset = (uint32_t)offset, .packed = (uint32_t)packed, .bytes = (uint32_t)bytes};
	}
	bundle_file = file;
	int loose = 0;
	DIR *folder = opendir(BASE);
	for (struct dirent *entry; folder && (entry = readdir(folder));)
		for (int i = 0; i < bundle_count; i++)
			if (strcasecmp(bundle[i].name, entry->d_name) == 0)
				loose += bundle[i].loose = 1;
	if (folder)
		closedir(folder);
	printf("host: %d files in default.xex's bundle, %d of them beside it too (the bundle's are used)\n", bundle_count, loose);
}

// The bundle's file of that name, or NULL.
static struct bundle_entry *bundle_find(const char *name)
{
	for (int i = 0; i < bundle_count; i++)
		if (strcasecmp(bundle[i].name, name) == 0)
			return &bundle[i];
	return NULL;
}

// Its bytes into buffer, which has room for them. pread: the image reader's thread and the main one both read here.
static unsigned long long bundle_unpack_ticks;
static long long host_ticks(void);

static int bundle_read(const struct bundle_entry *entry, void *buffer)
{
	// A packed one is read into memory of its own, given back at once (xsdk's heap keeps what it's given).
	void *to = buffer;
	if (entry->packed < entry->bytes &&
		(to = mmap(NULL, entry->packed, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0)) == MAP_FAILED)
		return 0;
	size_t got = 0;
	for (ssize_t part; got < entry->packed &&
		(part = pread(bundle_file, (char *)to + got, entry->packed - got, (off_t)entry->offset + (off_t)got)) > 0;)
		got += (size_t)part;
	int ok = got == entry->packed;
	if (to != buffer) {
		const long long started = host_ticks();
		ok = ok && lz4_block_decode(to, entry->packed, buffer, entry->bytes) == entry->bytes;
		(void)__sync_fetch_and_add(&bundle_unpack_ticks, (unsigned long long)(host_ticks() - started));
		munmap(to, entry->packed);
	}
	return ok;
}

// A text file of the package whole, from beside default.xex or from the bundle, with a zero after it; or NULL.
static char *read_text(const char *name)
{
	char path[160];
	char *text = NULL;
	snprintf(path, sizeof path, BASE "%s", name);
	FILE *file = fopen(path, "r");
	if (file) {
		size_t size = 4096, length = 0;
		text = malloc(size);
		for (size_t got; text && (got = fread(text + length, 1, size - length - 1, file)) > 0;) {
			length += got;
			if (length + 1 >= size)
				text = realloc(text, size *= 2);
		}
		fclose(file);
		if (text)
			text[length] = 0;
		return text;
	}
	const struct bundle_entry *entry = bundle_find(name);
	if (entry && (text = malloc(entry->bytes + 1))) {
		if (!bundle_read(entry, text)) {
			free(text);
			return NULL;
		}
		text[entry->bytes] = 0;
	}
	return text;
}

// The runtime's, as it opens an assembly (assembly.c's open_from_bundle_internal): the bundle's file of that name,
// read now and kept, as the runtime keeps a file it reads. 0 for one that isn't in the bundle: the runtime opens its
// path then.
int mono_xsdk_bundle_assembly(const char *name, const uint8_t **data, uint32_t *bytes)
{
	struct bundle_entry *entry = bundle_find(name);
	if (!entry)
		return 0;
	pthread_mutex_lock(&bundle_lock);
	if (!entry->data) {
		void *read = malloc(entry->bytes);
		if (read && !bundle_read(entry, read)) {
			free(read);
			read = NULL;
		}
		entry->data = read;
	}
	pthread_mutex_unlock(&bundle_lock);
	if (!entry->data)
		return 0;
	*data = entry->data;
	*bytes = entry->bytes;
	return 1;
}

// The files renamed to fit the console's drive, whose names stop at 42 characters: game:\names.txt, a line each,
// "<short name> <long name>" (a build such as the ADK's writes it). Loaded once.
#define MAX_NAMES 64
static char *short_names[MAX_NAMES], *long_names[MAX_NAMES];
static int name_count = -1;

static void load_names(void)
{
	if (name_count >= 0)
		return;
	name_count = 0;
	// Kept: the names point into it.
	char *rest = read_text("names.txt");
	for (char *line; name_count < MAX_NAMES && (line = strtok_r(rest, "\r\n", &rest));) {
		char *space = strchr(line, ' ');
		if (!space || !space[1])
			continue;
		*space = '\0';
		short_names[name_count] = line;
		long_names[name_count] = space + 1;
		name_count++;
	}
}

// The long name of a renamed file, or NULL.
static const char *long_name(const char *short_name)
{
	load_names();
	for (int i = 0; i < name_count; i++)
		if (strcasecmp(short_names[i], short_name) == 0)
			return long_names[i];
	return NULL;
}

// The name a file has on the drive: its short name if it was renamed, else the name itself.
static const char *file_name(const char *name)
{
	load_names();
	for (int i = 0; i < name_count; i++)
		if (strcasecmp(long_names[i], name) == 0)
			return short_names[i];
	return name;
}

// BASE's .dll files, ';'-separated (xsdk's search-path separator, as on Windows). A renamed one is
// "<path>*<long name>", which the runtime takes as that assembly's file (monovm.c).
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
		const char *alias = long_name(entry->d_name);
		size_t needed = strlen(BASE) + strlen(entry->d_name) + (alias ? strlen(alias) + 1 : 0) + 2;
		// One the bundle has too is listed below, once.
		if (!ends_with_dll(entry->d_name) || bundle_find(entry->d_name))
			continue;
		if (length + needed >= size) {
			size = (size + needed) * 2;
			list = realloc(list, size);
		}
		length += (size_t)sprintf(list + length, "%s%s%s%s%s", length ? ";" : "", BASE, entry->d_name, alias ? "*" : "",
			alias ? alias : "");
	}
	closedir(folder);
	// The bundle's, by the paths they would have beside default.xex: the runtime asks for each by its file's name
	// (mono_xsdk_bundle_assembly).
	for (int i = 0; i < bundle_count; i++) {
		const char *name = bundle[i].name, *alias = long_name(name);
		const size_t name_length = strlen(name);
		size_t needed = strlen(BASE) + name_length + (alias ? strlen(alias) + 1 : 0) + 2;
		if (!ends_with_dll(name) || (name_length > 7 && strcasecmp(name + name_length - 7, ".ni.dll") == 0))
			continue;
		if (length + needed >= size) {
			size = (size + needed) * 2;
			list = realloc(list, size);
		}
		length += (size_t)sprintf(list + length, "%s%s%s%s%s", length ? ";" : "", BASE, name, alias ? "*" : "", alias ? alias : "");
	}
	return list;
}

#define MAX_ARGUMENTS 64

// BASE<name>.dll (or the short name it was renamed to), newly allocated.
static char *app_path(const char *name)
{
	char *file = malloc(strlen(name) + sizeof ".dll"), *path;
	sprintf(file, "%s.dll", name);
	path = malloc(strlen(BASE) + strlen(file_name(file)) + 1);
	sprintf(path, "%s%s", BASE, file_name(file));
	free(file);
	return path;
}

// The app's command line, from app.txt: its first line names the app (BASE<name>.dll, the path being argv[0]), and
// each line after it is an argument. A line "env:NAME=VALUE" sets an environment variable instead. A first line
// "--regression" runs Mono's regression driver, as `mono --regression` does, over the assemblies the lines after it
// name: every test_ method under every optimisation set (*regression is set). Any other first line starting "--"
// goes to Mono's driver the same way: "--aot=full,asmonly,outfile=/game:/out/X.s" then X's path compiles X ahead of
// time to assembly text, which the PC assembles and links into the title (CONSOLE.md, "Ahead of time").
static int app_arguments(const char *list, char **argv, int *regression)
{
	char line[512] = "Hello";
	FILE *file = fopen(list, "r");
	int argc = 0;

	if (file && fgets(line, sizeof line, file))
		line[strcspn(line, "\r\n")] = '\0';
	*regression = strncmp(line, "--", 2) == 0;
	if (*regression) {
		argv[argc++] = "mono";
		argv[argc++] = strdup(line);
	} else {
		argv[argc++] = app_path(line);
	}
	while (file && argc < MAX_ARGUMENTS && fgets(line, sizeof line, file)) {
		line[strcspn(line, "\r\n")] = '\0';
		if (strncmp(line, "env:", 4) == 0)
			putenv(strdup(line + 4));
		else if (*regression && (strncmp(line, "message:", 8) == 0 || strcmp(line, "continued") == 0))
			continue; // a compile job's, for the host (host_job.h)
		else if (line[0])
			// More driver options ("--verbose") pass as they are; the driver's other arguments are files here.
			argv[argc++] = *regression && strncmp(line, "--", 2) != 0 ? app_path(line) : strdup(line);
	}
	if (file)
		fclose(file);
	argv[argc] = NULL;
	return argc;
}

// A map of JIT-compiled code, for a sampling profiler on the PC (CONSOLE.md, "Profiling on the devkit"): with
// "env:XSDK_JIT_MAP=<path>" in app.txt, each method the JIT compiles, and each trampoline or other code buffer, is a
// line "<start> <size> <name>" (hex start and size, as Linux perf's /tmp/perf-PID.map), written as it is compiled.
static FILE *jit_map;
// With "env:XSDK_JIT_DUMP=<text>" as well, <path>.code holds the code, in hex, of the methods whose names hold the
// text: a line "<start> <name>", then a line of bytes.
static FILE *jit_dump;
static const char *jit_dump_filter;

// The runtime raises jit_done again each time a call reaches an icall or P/Invoke through its trampoline (the
// method's code is its wrapper's): one line per start address is enough. An open-addressed set of starts, guarded by
// a spin lock (several threads compile).
enum { JIT_MAP_SLOTS = 1 << 16 };
static unsigned long jit_map_seen[JIT_MAP_SLOTS];
static volatile int jit_map_lock;

static int jit_map_first(unsigned long start)
{
	unsigned i = (unsigned)(start >> 2) * 2654435761u >> 16;
	int first = 1;
	while (__sync_lock_test_and_set(&jit_map_lock, 1))
		;
	for (unsigned n = 0; n < JIT_MAP_SLOTS; n++, i = (i + 1) & (JIT_MAP_SLOTS - 1)) {
		if (jit_map_seen[i] == start) {
			first = 0;
			break;
		}
		if (!jit_map_seen[i]) {
			jit_map_seen[i] = start;
			break;
		}
	}
	__sync_lock_release(&jit_map_lock);
	return first;
}

// Whether name holds one of XSDK_JIT_DUMP's texts, which | separates.
static int jit_dump_wanted(const char *name)
{
	for (const char *text = jit_dump_filter; *text;) {
		const char *end = strchr(text, '|');
		size_t length = end ? (size_t)(end - text) : strlen(text);
		for (const char *at = name; length && *at; at++) {
			if (!strncmp(at, text, length))
				return 1;
		}
		if (!end)
			break;
		text = end + 1;
	}
	return 0;
}

static void jit_map_method(MonoProfiler *prof, MonoMethod *method, MonoJitInfo *jinfo)
{
	(void)prof;
	if (!jit_map_first((unsigned long)mono_jit_info_get_code_start(jinfo)))
		return;
	char *name = mono_method_full_name(method, 1);
	const unsigned char *code = mono_jit_info_get_code_start(jinfo);
	const unsigned size = (unsigned)mono_jit_info_get_code_size(jinfo);
	fprintf(jit_map, "%lx %x %s\n", (unsigned long)code, size, name ? name : "?");
	// The code itself, as hex, of the methods whose names hold XSDK_JIT_DUMP's text, to disassemble on the PC.
	if (jit_dump && name && jit_dump_wanted(name)) {
		fprintf(jit_dump, "%lx %s\n", (unsigned long)code, name);
		for (unsigned i = 0; i < size; i++)
			fprintf(jit_dump, "%02x", code[i]);
		fputc('\n', jit_dump);
		fflush(jit_dump);
	}
	free(name);
}

static void jit_map_buffer(MonoProfiler *prof, const mono_byte *buffer, uint64_t size, MonoProfilerCodeBufferType type,
	const void *data)
{
	(void)prof;
	// For specific trampolines data is the method's name; for the rest, the kind is all there is.
	fprintf(jit_map, "%lx %x [%s %d]\n", (unsigned long)buffer, (unsigned)size,
		type == MONO_PROFILER_CODE_BUFFER_SPECIFIC_TRAMPOLINE && data ? (const char *)data : "code", (int)type);
}

static void jit_map_start(void)
{
	const char *path = getenv("XSDK_JIT_MAP");
	if (!path || !(jit_map = fopen(path, "w"))) {
		return;
	}
	jit_dump_filter = getenv("XSDK_JIT_DUMP");
	if (jit_dump_filter) {
		char dump_path[512];
		snprintf(dump_path, sizeof dump_path, "%s.code", path);
		jit_dump = fopen(dump_path, "w");
	}
	MonoProfilerHandle handle = mono_profiler_create(NULL);
	mono_profiler_set_jit_done_callback(handle, jit_map_method);
	mono_profiler_set_jit_code_buffer_callback(handle, jit_map_buffer);
	printf("host: JIT map in %s\n", path);
}

#ifdef HOST_AOT_PROFILER
// Mono's AOT profiler, linked in (link_check.sh, when build.sh built it): with "env:XSDK_AOT_PROFILE=<options>" in
// app.txt, its options as --profile=aot: takes them ("output=/game:/app.aotprofile,duration=60": the methods run in
// the first 60 s), it records the methods the title runs, compiled or loaded from an AOT image, for the AOT
// compiler's profile= (CONSOLE.md, "Startup").
void mono_profiler_init_aot(const char *desc);
#endif

// MONO_API, declared in mini-runtime.h, which only the runtime itself includes.
int mono_main(int argc, char *argv[]);

// The checks' reporting (Native.cs, from mono-xenon): PASS or FAIL a line, counted for the summary after Main.
int mono_xsdk_pinvoke_register(const char *module, const char *name, void *address);
static unsigned passed_count, failed_count;

static void test_check(const char *name, int passed)
{
	printf("%s %s\n", passed ? "PASS" : "FAIL", name);
	fflush(stdout);
	passed_count += passed != 0;
	failed_count += passed == 0;
}

static void test_log(const char *message)
{
	printf("     %s\n", message ? message : "(null)");
	fflush(stdout);
}

// The native libraries linked into the title (link_check.sh's NATIVE, such as the Xbox 360 ADK's platform): each
// NATIVE_REGISTER function registers its library's "__Internal" functions, and natives.c lists them.
extern int (*const xsdk_native_registers[])(void) __attribute__((weak));

static int register_natives(void)
{
	for (int i = 0; xsdk_native_registers && xsdk_native_registers[i]; i++) {
		if (xsdk_native_registers[i]() != 0)
			return -1;
	}
	return 0;
}

// A title linked with native checks (link_check.sh's EXTRA) registers their functions here.
__attribute__((weak)) int mono_test_register(void)
{
	return 0;
}

static unsigned long read_r2(void)
{
	unsigned long value;
	__asm__ volatile("mr %0, 2" : "=r"(value));
	return value;
}

static unsigned long read_r13(void)
{
	unsigned long value;
	__asm__ volatile("mr %0, 13" : "=r"(value));
	return value;
}

// The AOT images linked into the title (link_check.sh's AOT_ASM writes the list), registered before the runtime
// starts, so their assemblies run precompiled code instead of the JIT's.
extern void **const xsdk_aot_modules[] __attribute__((weak));
// A runtime built without AOT (build.sh without AOT=1) has no mono_aot_register_module; it's only called with images.
#pragma weak mono_aot_register_module

static unsigned long long host_ms(void);

// A start, step by step (CONSOLE.md has the name): with "env:XSDK_START_TRACE=1" in app.txt the host prints more of its
// own steps (each image's load, the splash, the runtime's start), and the runtime counts what the JIT, the AOT
// methods' patches, file reads and opens cost, on the main thread and on the others, for the app to print with its
// own marks (xsdk_host_start_counters). The reads and opens pass through the wrappers below in every host
// (link_check.sh's --wrap), which is a flag's test when the trace is off.
extern int mono_xsdk_start_counting __attribute__((weak));
extern void mono_xsdk_start_count(int kind, long long ticks, long long bytes) __attribute__((weak));
extern void mono_xsdk_start_counting_begin(int runtime_started) __attribute__((weak));
extern int mono_xsdk_start_counters(long long *values, int count) __attribute__((weak));
#define START_READ 2
#define START_OPEN 3
static int start_trace;
// Steps before app.txt is read, which says whether to print them: name and time, printed at .NET's start.
static struct {
	const char *what;
	unsigned long long at;
} early_marks[12];
static int early_mark_count;

static void early_mark(const char *what)
{
	if (early_mark_count < (int)(sizeof early_marks / sizeof early_marks[0])) {
		early_marks[early_mark_count].what = what;
		early_marks[early_mark_count++].at = host_ms();
	}
}

static long long host_ticks(void)
{
	struct timespec time;
	clock_gettime(CLOCK_MONOTONIC, &time);
	return (long long)time.tv_sec * 10000000 + time.tv_nsec / 100;
}

#define START_COUNTING (&mono_xsdk_start_counting && mono_xsdk_start_counting)

// The traced start's files: each open, stat and directory listing with its path, when, how long it took and on which
// thread, and what was then read through it. host_start_counters writes them to start-files.txt beside default.xex
// when asked to (a count below zero), which stops the list.
#define START_FILES 8192
#define START_DESCRIPTORS 1024
static struct start_file {
	char path[84];
	uint32_t at_ms;
	uint32_t open_us;
	uint32_t read_us;
	uint32_t read_bytes;
	uint16_t reads;
	char kind;
	char main_thread;
} *start_files;
static int start_file_count;
static int16_t start_descriptor_file[START_DESCRIPTORS];
static pthread_t start_main_thread;

static void start_file_opened(char kind, const char *path, long long started, int file)
{
	if (!start_files)
		return;
	const int index = __sync_fetch_and_add(&start_file_count, 1);
	if (index >= START_FILES)
		return;
	struct start_file *entry = &start_files[index];
	const size_t length = strlen(path);
	// A long path's end says more than its start.
	snprintf(entry->path, sizeof entry->path, "%s", length < sizeof entry->path ? path : path + length - (sizeof entry->path - 1));
	entry->at_ms = (uint32_t)(started / 10000);
	entry->open_us = (uint32_t)((host_ticks() - started) / 10);
	entry->kind = kind;
	entry->main_thread = pthread_equal(pthread_self(), start_main_thread) != 0;
	if (file >= 0 && file < START_DESCRIPTORS)
		start_descriptor_file[file] = (int16_t)(index + 1);
}

static void start_file_read(int file, long long ticks, ssize_t bytes)
{
	if (!start_files || file < 0 || file >= START_DESCRIPTORS || !start_descriptor_file[file])
		return;
	struct start_file *entry = &start_files[start_descriptor_file[file] - 1];
	entry->read_us += (uint32_t)(ticks / 10);
	entry->read_bytes += bytes > 0 ? (uint32_t)bytes : 0;
	entry->reads++;
}

static void start_files_write(void)
{
	struct start_file *files = start_files;
	if (!files)
		return;
	start_files = NULL;
	FILE *out = fopen(BASE "start-files.txt", "w");
	if (!out)
		return;
	const int count = start_file_count < START_FILES ? start_file_count : START_FILES;
	fprintf(out, "# at ms, thread (m the main one), kind (o open, s stat, d directory), open us, reads, bytes read, read us, path\n");
	for (int i = 0; i < count; i++)
		fprintf(out, "%u %c %c %u %u %u %u %s\n", (unsigned)files[i].at_ms, files[i].main_thread ? 'm' : '-', files[i].kind,
			(unsigned)files[i].open_us, (unsigned)files[i].reads, (unsigned)files[i].read_bytes, (unsigned)files[i].read_us,
			files[i].path);
	fclose(out);
	printf("host: %d files of the start listed in start-files.txt%s\n", count, start_file_count > START_FILES ? " (more were opened)" : "");
}

#pragma weak __real_read
#pragma weak __real_pread
#pragma weak __real_open
#pragma weak __real_stat
#pragma weak __real_opendir
ssize_t __real_read(int file, void *buffer, size_t bytes);
ssize_t __real_pread(int file, void *buffer, size_t bytes, off_t offset);
int __real_open(const char *path, int flags, ...);
int __real_stat(const char *path, struct stat *status);
DIR *__real_opendir(const char *path);

// The reads before app.txt says whether the start is traced (the splash's picture, app.txt): how many, and their
// bytes. Two atomic additions a read, in every start: the image loaders and the splash's reader run by then.
static unsigned early_reads, early_read_bytes;

ssize_t __wrap_read(int file, void *buffer, size_t bytes)
{
	if (!START_COUNTING) {
		const ssize_t got = __real_read(file, buffer, bytes);
		(void)__sync_fetch_and_add(&early_reads, 1);
		(void)__sync_fetch_and_add(&early_read_bytes, got > 0 ? (unsigned)got : 0);
		return got;
	}
	const long long start = host_ticks();
	const ssize_t got = __real_read(file, buffer, bytes);
	const long long took = host_ticks() - start;
	mono_xsdk_start_count(START_READ, took, got > 0 ? got : 0);
	start_file_read(file, took, got);
	return got;
}

ssize_t __wrap_pread(int file, void *buffer, size_t bytes, off_t offset)
{
	if (!START_COUNTING)
		return __real_pread(file, buffer, bytes, offset);
	const long long start = host_ticks();
	const ssize_t got = __real_pread(file, buffer, bytes, offset);
	const long long took = host_ticks() - start;
	mono_xsdk_start_count(START_READ, took, got > 0 ? got : 0);
	start_file_read(file, took, got);
	return got;
}

int __wrap_open(const char *path, int flags, ...)
{
	// The mode matters only with O_CREAT; passed on as given either way.
	va_list arguments;
	va_start(arguments, flags);
	const int mode = va_arg(arguments, int);
	va_end(arguments);
	if (!START_COUNTING)
		return __real_open(path, flags, mode);
	const long long start = host_ticks();
	const int file = __real_open(path, flags, mode);
	mono_xsdk_start_count(START_OPEN, host_ticks() - start, 0);
	start_file_opened('o', path, start, file);
	return file;
}

// A closed descriptor's number goes to the next file opened, traced or not: its reads are no longer the old file's.
#pragma weak __real_close
int __real_close(int file);

int __wrap_close(int file)
{
	if (start_files && file >= 0 && file < START_DESCRIPTORS)
		start_descriptor_file[file] = 0;
	return __real_close(file);
}

int __wrap_stat(const char *path, struct stat *status)
{
	if (!START_COUNTING)
		return __real_stat(path, status);
	const long long start = host_ticks();
	const int result = __real_stat(path, status);
	mono_xsdk_start_count(START_OPEN, host_ticks() - start, 0);
	start_file_opened('s', path, start, -1);
	return result;
}

DIR *__wrap_opendir(const char *path)
{
	if (!START_COUNTING)
		return __real_opendir(path);
	const long long start = host_ticks();
	DIR *directory = __real_opendir(path);
	mono_xsdk_start_count(START_OPEN, host_ticks() - start, 0);
	start_file_opened('d', path, start, -1);
	return directory;
}

// One AOT image in a title DLL at a base of its own (Xbox360ADK's Adk360.Build nidll writes them) whose ordinal 1 is
// its image's info symbol, what xsdk_aot_modules lists for linked images: loaded and registered, so its assembly's code
// comes from it once the assembly loads, even with the runtime already running (mono_aot_register_module takes its
// lock then). 0, or the status that kept it out; its assembly then runs through the JIT.
static int load_ni_dll(const char *path)
{
	if (!mono_aot_register_module)
		return (int)STATUS_NOT_SUPPORTED;
	HANDLE module;
	void *info;
	NTSTATUS status = XexLoadImage(path, XEX_LOAD_IMAGE_TITLE | XEX_LOAD_IMAGE_DLL, 0, &module);
	if (NT_SUCCESS(status))
		status = XexGetProcedureAddress(module, 1, &info);
	if (!NT_SUCCESS(status))
		return (int)status;
	mono_aot_register_module((void **)*(void **)info);
	return 0;
}

// The app's images that didn't load: ni.txt's names, a line each, for the app to say so (Adk360.NativeImages'
// MissingAppImages).
static char missing_images[2048];

static void add_missing_image(const char *file)
{
	const size_t used = strlen(missing_images);
	if (used + strlen(file) + 2 <= sizeof missing_images)
		snprintf(missing_images + used, sizeof missing_images - used, "%s\n", file);
}

// AOT images in DLLs beside the title instead, as Silverlight's runtime had a .ni.dll beside each assembly: game:\ni.txt
// lists them, a line each, "<file> <base> <end>" (only the file is read here). A host with images linked in never looks.
//
// They load on threads of their own while main puts the splash up and starts .NET: the console checks every page of an
// image as it loads it, 0.6 s for Silverdash's 22, which main used to wait out before it started the runtime. The
// runtime now asks for each assembly's image as the assembly loads (mono_xsdk_aot_image_wait, from load_aot_module),
// and waits for that one alone: CoreLib's goes first, then whichever a waiting assembly wants, then the list's order.
#define NI_IMAGES 128
// Two: Silverdash's 23 images were in after 691 ms where one thread took 730-767 ms, and its splash was released
// 0.06 s sooner over eight starts of each, taken in turn (2026-12-24). link_check.sh's NI_LOADERS sets another count.
// Where the kernel has XexLoadImageFromMemory the second thread reads the files and the first loads them (below).
#ifndef NI_LOADERS
#define NI_LOADERS 2
#endif
// Where they run. Hardware thread 0 is main's and 1 shares its core; 4 is the resolve-ahead thread's, which runs
// while the images still load; 3 is where xsdk's splash fades in over the first half second (src/splash.c), and 2
// is the app's render thread's, which has nothing to do until the app's first frame, long after the images are in.
// So 2 and 5: with the first on 3, as it was, Silverdash's splash was released 0.02-0.04 s later (2026-12-24).
// link_check.sh's NI_LOADER_HW sets another for the first.
#ifndef NI_LOADER_HARDWARE_THREAD
#define NI_LOADER_HARDWARE_THREAD 2
#endif
#define NI_SECOND_HARDWARE_THREAD 5
enum { NI_PENDING, NI_READING, NI_READ, NI_LOADING, NI_DONE };
#define NI_NAME_BYTES 128
static struct {
	char file[NI_NAME_BYTES];
	// The assembly's name: the file's without ".ni.dll".
	char assembly[NI_NAME_BYTES];
	int state;
	int status;
	// An assembly is waiting for it: 2 on the main thread, 1 on another.
	int wanted;
	unsigned ms;
	// Its file, read ahead of its load (ni_reader), or null.
	void *data;
	size_t bytes;
} ni_images[NI_IMAGES];
static int ni_count, ni_loaded, ni_loaders_left;
static unsigned long long ni_started, ni_main_waited_ms, ni_others_waited_ms;
static pthread_t ni_main_thread;
// The app's own assembly, once app.txt has named it: its image goes right after CoreLib's.
static char ni_app_assembly[NI_NAME_BYTES];
static pthread_mutex_t ni_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t ni_changed = PTHREAD_COND_INITIALIZER;
static pthread_t ni_loader[NI_LOADERS];
static int ni_loader_started;

static void read_ni_list(void)
{
	char *text = read_text("ni.txt"), *rest = text;
	for (char *line; (line = strtok_r(rest, "\r\n", &rest));) {
		line[strcspn(line, " ")] = 0;
		if (!line[0])
			continue;
		// Said, and counted among the missing ones (host_ni_missing): the assembly runs through the JIT.
		if (strlen(line) >= sizeof ni_images[0].file || ni_count >= NI_IMAGES) {
			printf("host: %s not loaded: %s\n", line, ni_count >= NI_IMAGES ? "too many images in ni.txt" : "too long a name");
			add_missing_image(line);
			continue;
		}
		strcpy(ni_images[ni_count].file, line);
		strcpy(ni_images[ni_count].assembly, line);
		// The drive's names don't tell upper from lower case, and neither do these.
		const size_t length = strlen(line);
		if (length > 7 && strcasecmp(line + length - 7, ".ni.dll") == 0)
			ni_images[ni_count].assembly[length - 7] = 0;
		ni_count++;
	}
	free(text);
}

// The next image to load, with the lock held: one the main thread waits for, CoreLib's, the app's own, one another
// thread waits for (the resolve-ahead thread goes down its list), then the first not yet taken.
static int next_ni_image(int state)
{
	int next = -1, best = -1;
	for (int i = 0; i < ni_count; i++) {
		if (ni_images[i].state != state)
			continue;
		int rank = ni_images[i].wanted == 2 ? 5 : strcasecmp(ni_images[i].assembly, "System.Private.CoreLib") == 0 ? 4 :
			strcasecmp(ni_images[i].assembly, ni_app_assembly) == 0 ? 3 : ni_images[i].wanted ? 2 : 1;
		if (rank > best) {
			best = rank;
			next = i;
		}
	}
	return next;
}

// The images' files read ahead of their loads. The kernel loads one image at a time (its loader's lock is held from
// the file's open to the entry point's return), and for each it waits on every read before it checks the pages: with
// two threads in XexLoadImage the drive is idle while pages are checked and the processor while it reads. So one
// thread reads the next images' files whole while the other gives the kernel the ones already read
// (XexLoadImageFromMemory, which is XexLoadImage with a copy for each read and no file to open). One file waits read
// while another loads, no more: the files are in memory of their own (mmap), given back as each is loaded, so a start
// holds two of them at most. An image the main thread waits for that isn't read yet
// is loaded from its file, not after the ones that are.
//
// A file game:\ni-file.txt (anything in it) keeps to XexLoadImage on both threads, as before; so does a kernel that
// has no XexLoadImageFromMemory, and an image it won't take from memory is loaded from its file.
#define XBOXKRNL_XEX_LOAD_IMAGE_FROM_MEMORY 0x19A
typedef NTSTATUS (*xex_load_image_from_memory)(const void *image, uint32_t bytes, const char *name, uint32_t flags,
	uint32_t min_version, HANDLE *module);
static xex_load_image_from_memory ni_from_memory;
static int ni_reading, ni_read_waiting, ni_from_memory_count;
static unsigned long long ni_read_ms, ni_memory_load_ms, ni_file_load_ms;

static void find_ni_from_memory(void)
{
	HANDLE kernel;
	void *entry = NULL;
	FILE *files = fopen(BASE "ni-file.txt", "r");
	if (files) {
		fclose(files);
		return;
	}
	if (NI_LOADERS < 2 || XexGetModuleHandle("xboxkrnl.exe", &kernel) != 0 ||
		!NT_SUCCESS(XexGetProcedureAddress(kernel, XBOXKRNL_XEX_LOAD_IMAGE_FROM_MEMORY, &entry)))
		return;
	ni_from_memory = (xex_load_image_from_memory)entry;
}

// An image's file whole, from beside default.xex or from the bundle, in memory of its own (munmap); or MAP_FAILED.
// An image's file can be packed (the Xbox 360 ADK's Adk360AotCompress=lz4): NI_PACKED_MAGIC, the image's bytes
// big-endian, then one LZ4 block. A third of the bytes to read, and unpacked here in a small part of the time the
// kernel takes over a compressed XEX, which it unpacks itself with its loader lock held.
#define NI_PACKED_MAGIC "ADK360Z1"
#define NI_PACKED_HEADER 12
// What the kit's build looks for in a host before it packs an image for it.
__attribute__((used)) static const char ni_packed_reader[] = "ADK360 HOST READS ADK360Z1";

// Whether an image's file beside default.xex is a packed one, which only this host can read.
static int ni_file_packed(const char *name)
{
	char path[NI_NAME_BYTES + 8], head[8];
	snprintf(path, sizeof path, BASE "%s", name);
	const int file = open(path, O_RDONLY);
	const int packed = file >= 0 && read(file, head, sizeof head) == (ssize_t)sizeof head && memcmp(head, NI_PACKED_MAGIC, sizeof head) == 0;
	if (file >= 0)
		close(file);
	return packed;
}

// A packed file's bytes unpacked into memory of their own, the file's given back; MAP_FAILED if they don't unpack.
static void *unpack_ni_file(void *data, size_t *bytes)
{
	const uint8_t *head = data;
	const size_t raw = (size_t)head[8] << 24 | (size_t)head[9] << 16 | (size_t)head[10] << 8 | head[11];
	void *image = raw ? mmap(NULL, raw, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0) : MAP_FAILED;
	if (image != MAP_FAILED) {
		const long long started = host_ticks();
		const int ok = lz4_block_decode(head + NI_PACKED_HEADER, *bytes - NI_PACKED_HEADER, image, raw) == raw;
		(void)__sync_fetch_and_add(&bundle_unpack_ticks, (unsigned long long)(host_ticks() - started));
		if (!ok) {
			munmap(image, raw);
			image = MAP_FAILED;
		}
	}
	munmap(data, *bytes);
	*bytes = raw;
	return image;
}

static void *read_ni_file(const char *name, size_t *bytes)
{
	char path[NI_NAME_BYTES + 8];
	void *data = MAP_FAILED;
	const struct bundle_entry *entry = bundle_find(name);
	if (entry) {
		if (entry->bytes > 0 &&
			(data = mmap(NULL, entry->bytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0)) != MAP_FAILED &&
			!bundle_read(entry, data)) {
			munmap(data, entry->bytes);
			data = MAP_FAILED;
		}
		*bytes = entry->bytes;
		if (data != MAP_FAILED && *bytes > NI_PACKED_HEADER && memcmp(data, NI_PACKED_MAGIC, 8) == 0)
			data = unpack_ni_file(data, bytes);
		return data;
	}
	snprintf(path, sizeof path, BASE "%s", name);
	struct stat info;
	const int file = open(path, O_RDONLY);
	if (file >= 0 && fstat(file, &info) == 0 && info.st_size > 0 &&
		(data = mmap(NULL, (size_t)info.st_size, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0)) != MAP_FAILED) {
		*bytes = (size_t)info.st_size;
		size_t got = 0;
		for (ssize_t part; got < *bytes && (part = read(file, (char *)data + got, *bytes - got)) > 0;)
			got += (size_t)part;
		if (got != *bytes) {
			munmap(data, *bytes);
			data = MAP_FAILED;
		} else if (*bytes > NI_PACKED_HEADER && memcmp(data, NI_PACKED_MAGIC, 8) == 0)
			data = unpack_ni_file(data, bytes);
	}
	if (file >= 0)
		close(file);
	return data;
}

// The reader's thread: each image's file into memory, in the order the loader will want them.
static void read_ni_files(void)
{
	pthread_mutex_lock(&ni_lock);
	for (int i; (i = next_ni_image(NI_PENDING)) >= 0;) {
		if (ni_read_waiting) {
			pthread_cond_wait(&ni_changed, &ni_lock);
			continue;
		}
		ni_images[i].state = NI_READING;
		pthread_mutex_unlock(&ni_lock);
		const unsigned long long read_started = host_ms();
		size_t bytes = 0;
		void *data = read_ni_file(ni_images[i].file, &bytes);
		pthread_mutex_lock(&ni_lock);
		ni_read_ms += host_ms() - read_started;
		// Taken meanwhile by the loader, from its file, for the main thread.
		if (ni_images[i].state != NI_READING) {
			if (data != MAP_FAILED)
				munmap(data, bytes);
			continue;
		}
		ni_images[i].data = data == MAP_FAILED ? NULL : data;
		ni_images[i].bytes = data == MAP_FAILED ? 0 : bytes;
		ni_read_waiting++;
		ni_images[i].state = NI_READ;
		pthread_cond_broadcast(&ni_changed);
	}
	ni_reading = 0;
	pthread_cond_broadcast(&ni_changed);
	pthread_mutex_unlock(&ni_lock);
}

// Loaded and registered from its file's bytes; 0, or the status that kept it out.
static int load_ni_memory(const char *file, const void *data, size_t bytes)
{
	HANDLE module = 0;
	void *info;
	NTSTATUS status = ni_from_memory(data, (uint32_t)bytes, file, XEX_LOAD_IMAGE_TITLE | XEX_LOAD_IMAGE_DLL, 0, &module);
	if (NT_SUCCESS(status) && !module)
		status = STATUS_NOT_SUPPORTED;
	if (NT_SUCCESS(status))
		status = XexGetProcedureAddress(module, 1, &info);
	if (!NT_SUCCESS(status))
		return (int)status;
	mono_aot_register_module((void **)*(void **)info);
	return 0;
}

static void load_ni_dlls(void)
{
	char path[NI_NAME_BYTES + 8];
	pthread_mutex_lock(&ni_lock);
	for (;;) {
		int i = next_ni_image(ni_reading ? NI_READ : NI_PENDING);
		// One the main thread waits for, with none such read: from its file now, though the reader may be at it.
		if (ni_reading && (i < 0 || ni_images[i].wanted != 2)) {
			int wanted = next_ni_image(NI_PENDING);
			if (wanted < 0 || ni_images[wanted].wanted != 2)
				wanted = next_ni_image(NI_READING);
			if (wanted >= 0 && ni_images[wanted].wanted == 2)
				i = wanted;
		}
		if (i < 0 && ni_reading) {
			pthread_cond_wait(&ni_changed, &ni_lock);
			continue;
		}
		// The reader is done: what it left read, then none.
		if (i < 0 && (i = next_ni_image(NI_READ)) < 0 && (i = next_ni_image(NI_PENDING)) < 0)
			break;
		void *data = ni_images[i].state == NI_READ ? ni_images[i].data : NULL;
		size_t bytes = ni_images[i].bytes;
		if (ni_images[i].state == NI_READ)
			ni_read_waiting--;
		ni_images[i].data = NULL;
		ni_images[i].state = NI_LOADING;
		// The reader's turn again.
		pthread_cond_broadcast(&ni_changed);
		pthread_mutex_unlock(&ni_lock);
		snprintf(path, sizeof path, "game:\\%s", ni_images[i].file);
		const unsigned long long image_started = host_ms();
		// One in the bundle has no file to load from, and a packed file isn't one the kernel reads: read here, where
		// the reader hasn't.
		if (!data && ni_from_memory && (bundle_find(ni_images[i].file) || ni_file_packed(ni_images[i].file)) &&
			(data = read_ni_file(ni_images[i].file, &bytes)) == MAP_FAILED)
			data = NULL;
		int status = data ? load_ni_memory(ni_images[i].file, data, bytes) : -1;
		const int from_memory = status == 0;
		if (status)
			status = load_ni_dll(path);
		if (data)
			munmap(data, bytes);
		pthread_mutex_lock(&ni_lock);
		ni_from_memory_count += from_memory;
		*(from_memory ? &ni_memory_load_ms : &ni_file_load_ms) += host_ms() - image_started;
		ni_images[i].ms = (unsigned)(host_ms() - image_started);
		ni_images[i].status = status;
		ni_images[i].state = NI_DONE;
		if (status) {
			printf("host: %s not loaded: 0x%08X\n", ni_images[i].file, (unsigned)status);
			add_missing_image(ni_images[i].file);
		} else
			ni_loaded++;
		pthread_cond_broadcast(&ni_changed);
	}
	if (--ni_loaders_left <= 0) {
		printf("host: %d AOT images from ni.txt's DLLs, loaded in %llu ms; the main thread waited %llu ms for those it "
			   "wanted sooner, others %llu ms; %d read ahead in %llu ms and loaded from memory in %llu ms, the rest from their files in "
			   "%llu ms\n",
			ni_loaded, host_ms() - ni_started, ni_main_waited_ms, ni_others_waited_ms, ni_from_memory_count, ni_read_ms,
			ni_memory_load_ms, ni_file_load_ms);
		if (bundle_unpack_ticks)
			printf("host: %llu ms of that unpacking what is packed (images, a bundle's assemblies)\n", bundle_unpack_ticks / 10000);
		if (start_trace) {
			printf("host: images, ms each, at %llu ms:", host_ms());
			for (int i = 0; i < ni_count; i++)
				printf(" %s %u%s", ni_images[i].file, ni_images[i].ms, i + 1 < ni_count ? "," : "\n");
		}
		pthread_cond_broadcast(&ni_changed);
	}
	pthread_mutex_unlock(&ni_lock);
}

// The runtime's, as an assembly loads (aot-runtime.c's load_aot_module): back once the assembly's image is registered,
// at once for an assembly with none.
void mono_xsdk_aot_image_wait(const char *assembly)
{
	if (!ni_loader_started)
		return;
	for (int i = 0; i < ni_count; i++) {
		// As the runtime matches them: a name's case may differ between ni.txt and the assembly.
		if (strcasecmp(ni_images[i].assembly, assembly) != 0)
			continue;
		pthread_mutex_lock(&ni_lock);
		if (ni_images[i].state != NI_DONE) {
			const unsigned long long started = host_ms();
			const int on_main = pthread_equal(pthread_self(), ni_main_thread);
			if (ni_images[i].wanted < 1 + on_main) {
				ni_images[i].wanted = 1 + on_main;
				// A loader waiting for the reader takes it from its file.
				pthread_cond_broadcast(&ni_changed);
			}
			while (ni_images[i].state != NI_DONE)
				pthread_cond_wait(&ni_changed, &ni_lock);
			const unsigned long long waited = host_ms() - started;
			*(on_main ? &ni_main_waited_ms : &ni_others_waited_ms) += waited;
			if (start_trace)
				printf("host: %s waited %llu ms for its image on %s\n", assembly, waited, on_main ? "the main thread" : "another thread");
		}
		pthread_mutex_unlock(&ni_lock);
		return;
	}
}

static void *ni_loader_thread(void *number)
{
	(void)xsdk_thread_move(number ? NI_SECOND_HARDWARE_THREAD : NI_LOADER_HARDWARE_THREAD);
	// With the kernel's load from memory, the second thread reads the files and the first loads them.
	pthread_mutex_lock(&ni_lock);
	const int reads = number && ni_reading;
	pthread_mutex_unlock(&ni_lock);
	if (reads) {
		read_ni_files();
		pthread_mutex_lock(&ni_lock);
		if (--ni_loaders_left <= 0)
			pthread_cond_broadcast(&ni_changed);
		pthread_mutex_unlock(&ni_lock);
	} else
		load_ni_dlls();
	return NULL;
}

static void start_ni_loader(void)
{
	if (xsdk_aot_modules || !mono_aot_register_module)
		return;
	read_ni_list();
	find_ni_from_memory();
	ni_reading = ni_from_memory != NULL;
	ni_main_thread = pthread_self();
	ni_started = host_ms();
	pthread_mutex_lock(&ni_lock);
	for (int i = 0; i < NI_LOADERS; i++) {
		if (pthread_create(&ni_loader[i], NULL, ni_loader_thread, (void *)(intptr_t)i) == 0) {
			ni_loader_started++;
			ni_loaders_left++;
		}
	}
	// No thread to read them: the loader takes them from their files.
	if (ni_loader_started < 2)
		ni_reading = 0;
	pthread_mutex_unlock(&ni_lock);
}

// Every image loaded and registered: for a caller that needs them all, or here where no thread started.
static void finish_ni_loader(void)
{
	if (!ni_loader_started) {
		if (!ni_count)
			read_ni_list();
		ni_started = host_ms();
		ni_loaders_left = 1;
		load_ni_dlls();
		return;
	}
	pthread_mutex_lock(&ni_lock);
	while (ni_loaders_left > 0)
		pthread_cond_wait(&ni_changed, &ni_lock);
	pthread_mutex_unlock(&ni_lock);
}

// The images' methods resolved ahead of their first calls, on a core of their own while main starts the app: what a
// method's code reaches through its image's table (classes, vtables, strings, trampolines) is otherwise found at its
// first call, on main, which was most of a start (Silverdash's first frame: 3.5 s after main without, 3.0 s with).
// Static constructors and P/Invoke lookups stay with the calls (mono_aot_resolve_ahead in the runtime's
// aot-runtime.c). game:\ahead.txt names the assemblies, a line each, in the order to go through them; without one
// nothing is resolved ahead. It's for images made from a profile, whose methods are the ones the app runs: every
// method of a whole assembly's image would bring in classes the app never uses. Xbox360ADK's build writes it for
// those, the app's own assembly first and CoreLib last: the thread and main wait on each other's locks, and main has
// gone through most of CoreLib itself by the time the thread would. "env:XSDK_AOT_AHEAD=0" in app.txt leaves the
// thread out. One thread: two or three were slower.
#define AHEAD_HARDWARE_THREAD 4
#define AHEAD_STACK_BYTES (1024 * 1024)
#define AHEAD_MAX_ASSEMBLIES 128
#define AHEAD_NAME_BYTES 96
#pragma weak mono_aot_resolve_ahead
int mono_aot_resolve_ahead(MonoAssembly *assembly, volatile int *stop);
// The lookups that waited for an assembly's image while another thread's load of the assembly was still at it.
#pragma weak mono_xsdk_aot_hook_waits
int mono_xsdk_aot_hook_waits(int *milliseconds);
#pragma weak mono_xsdk_aot_image_pending
int mono_xsdk_aot_image_pending(MonoAssembly *assembly);
static pthread_t ahead_thread;
static int ahead_started;
static volatile int ahead_stop;
static char ahead_names[AHEAD_MAX_ASSEMBLIES][AHEAD_NAME_BYTES];
static int ahead_count;

static void *ahead_main(void *unused)
{
	(void)unused;
	(void)xsdk_thread_move(AHEAD_HARDWARE_THREAD);
	const unsigned long long began = host_ms();
	MonoThread *thread = mono_thread_attach(mono_get_root_domain());
	int methods = 0;
	// An assembly the main thread is loading right now (the app's own, at the start: its image and those of what it
	// references, a quarter second) is not waited for while there are others to do: it's taken up as soon as it is
	// there, before the next of the list, or waited for once the list is through.
	static MonoAssembly *later[AHEAD_MAX_ASSEMBLIES];
	static const char *later_names[AHEAD_MAX_ASSEMBLIES];
	int later_count = 0;
	for (int next = 0; (next < ahead_count || later_count) && !ahead_stop;) {
		MonoAssembly *assembly = NULL;
		const char *assembly_name = NULL;
		for (int i = 0; i < later_count; i++) {
			if (next < ahead_count && mono_xsdk_aot_image_pending(later[i]))
				continue;
			assembly = later[i];
			assembly_name = later_names[i];
			later_count--;
			memmove(&later[i], &later[i + 1], (size_t)(later_count - i) * sizeof later[0]);
			memmove(&later_names[i], &later_names[i + 1], (size_t)(later_count - i) * sizeof later_names[0]);
			break;
		}
		if (!assembly) {
			MonoImageOpenStatus status;
			assembly_name = ahead_names[next++];
			MonoAssemblyName *name = mono_assembly_name_new(assembly_name);
			if (!name)
				continue;
			assembly = mono_assembly_load(name, NULL, &status);
			mono_assembly_name_free(name);
			if (!assembly)
				continue;
			if (mono_xsdk_aot_image_pending && mono_xsdk_aot_image_pending(assembly)) {
				later[later_count] = assembly;
				later_names[later_count++] = assembly_name;
				continue;
			}
		}
		const int resolved = mono_aot_resolve_ahead(assembly, &ahead_stop);
		methods += resolved;
		if (start_trace)
			printf("host: ahead: %d of %s at %llu ms\n", resolved, assembly_name, host_ms());
	}
	mono_thread_detach(thread);
	printf("host: %d methods of the images resolved ahead in %llu ms\n", methods, host_ms() - began);
	if (mono_xsdk_aot_hook_waits) {
		int waited_ms = 0;
		const int waits = mono_xsdk_aot_hook_waits(&waited_ms);
		if (waits)
			printf("host: %d lookups waited %d ms in all for an image another thread was loading\n", waits, waited_ms);
	}
	return NULL;
}

static void start_resolve_ahead(void)
{
	char line[128];
	pthread_attr_t attributes;
	const char *setting = getenv("XSDK_AOT_AHEAD");
	// Only beside an app's start: a compile run or a job (no loader thread) has Mono's compiler working instead.
	if (!ni_loader_started || !mono_aot_resolve_ahead || (setting && atoi(setting) == 0))
		return;
	FILE *list = fopen(BASE "ahead.txt", "r");
	if (!list)
		return;
	while (ahead_count < AHEAD_MAX_ASSEMBLIES && fgets(line, sizeof line, list)) {
		line[strcspn(line, " \r\n")] = 0;
		if (line[0] && strlen(line) < AHEAD_NAME_BYTES)
			strcpy(ahead_names[ahead_count++], line);
	}
	fclose(list);
	if (!ahead_count)
		return;
	pthread_attr_init(&attributes);
	pthread_attr_setstacksize(&attributes, AHEAD_STACK_BYTES);
	ahead_started = pthread_create(&ahead_thread, &attributes, ahead_main, NULL) == 0;
	pthread_attr_destroy(&attributes);
}

// env:XSDK_GC_LOG=1: the collections of the run (the last 256), listed as the app returns: what asked for each,
// its generation (0 the nursery, 1 everything, 2 a concurrent one finished), how long it stopped the title, and the
// heap and its large objects after it.
extern int mono_gc_collection_history(int index, const char **reason, int *generation, int *microseconds, int *heap_kb,
									  int *los_kb, long long *when_100ns) __attribute__((weak));
extern const char *mono_gc_collection_history_large(int index) __attribute__((weak));
extern const char *mono_mem_account_bytes(int type, size_t *bytes) __attribute__((weak));

extern size_t mono_xsdk_trace_alloc_size __attribute__((weak));
extern char *mono_xsdk_trace_alloc_describe(int index, int *count) __attribute__((weak));

static void print_collections(void)
{
	int stack_count;
	char *stack;
	for (int i = 0; mono_xsdk_trace_alloc_describe && (stack = mono_xsdk_trace_alloc_describe(i, &stack_count)); i++)
		printf("host: %d arrays from %s\n", stack_count, stack);
	const char *reason;
	int generation, microseconds, heap_kb, los_kb;
	long long when, first = 0;
	if (!getenv("XSDK_GC_LOG") || !mono_gc_collection_history)
		return;
	// What the runtime holds from the system, by use, and the C heap.
	size_t bytes;
	const char *use;
	for (int i = 0; mono_mem_account_bytes && (use = mono_mem_account_bytes(i, &bytes)); i++) {
		if (bytes)
			printf("host: memory: %u KB for the runtime's %s\n", (unsigned)(bytes >> 10), use);
	}
	struct mallinfo heap = mallinfo();
	printf("host: memory: C heap %u KB, %u KB of it free, and %u KB in %u blocks mapped apart\n", (unsigned)heap.arena >> 10,
		   (unsigned)heap.fordblks >> 10, (unsigned)heap.hblkhd >> 10, (unsigned)heap.hblks);
	for (int i = 0; mono_gc_collection_history(i, &reason, &generation, &microseconds, &heap_kb, &los_kb, &when); i++) {
		if (i == 0)
			first = when;
		long long of_day = when / 10000 % 86400000;
		printf("host: collection %d at +%lld ms (%02d:%02d:%02d.%03d): generation %d, %s, %d.%d ms, heap %d KB, large "
			   "objects %d KB\n",
			   i, (when - first) / 10000, (int)(of_day / 3600000), (int)(of_day / 60000 % 60), (int)(of_day / 1000 % 60),
			   (int)(of_day % 1000), generation, reason ? reason : "?", microseconds / 1000, microseconds % 1000 / 100,
			   heap_kb, los_kb);
		if (mono_gc_collection_history_large && mono_gc_collection_history_large(i)[0])
			printf("host: collection %d's large objects: %s\n", i, mono_gc_collection_history_large(i));
	}
}

static void finish_resolve_ahead(void)
{
	ahead_stop = 1;
	if (ahead_started)
		pthread_join(ahead_thread, NULL);
	ahead_started = 0;
}

// The app's own .ni.dll images, for the assemblies it gets after it was built (plugins), compiled on the console by the
// title itself: Xbox360ADK's Adk360.NativeImages writes game:\aot\job.txt and starts the title again, which then runs the
// job in place of the app. The file goes first, so a job that crashes isn't run again; what it prints goes to aot\job.log
// and aot\job.err, not default.log; and however it ends, the compiler's own exit(1) included, the title starts again.
//
// A job is an app.txt for Mono's AOT compiler: "--aot=<options>", then the assemblies, "env:" lines, and "message:<text>"
// for the screen. With no outfile= of its own, the host compiles its assemblies one after another in this one run, each to
// aot\<name>.s (compile_assemblies); aot\job.txt meanwhile holds those still to come, so one whose compile ends the title
// costs a start and only its own image.
#define JOB_FILE BASE "aot/job.txt"
#define JOB_TAKEN BASE "aot/job.run"
static struct host_job job;
// Whether the job is one of assemblies for compile_assemblies.
static int job_compiles;

static int take_job(void)
{
	// xsdk logs a rename that fails, as it would every start without a job: stat says so quietly.
	struct stat info;
	if (stat(JOB_FILE, &info) != 0 || rename(JOB_FILE, JOB_TAKEN) != 0)
		return 0;
	if (xsdk_launch_at_exit("game:\\default.xex", NULL, 0) != 0) {
		// Without a way back, no job: it would end on the dashboard.
		printf("host: aot\\job.txt left out: no launch back (errno %d)\n", errno);
		remove(JOB_TAKEN);
		return 0;
	}
	FILE *file = fopen(JOB_TAKEN, "r");
	if (file) {
		job_compiles = host_read_job(&job, file);
		fclose(file);
	}
	printf("host: running aot\\job.txt, its output in aot\\job.log\n");
	fflush(stdout);
	const char *const mode = job.continued ? "a" : "w";
	freopen(BASE "aot/job.log", mode, stdout);
	freopen(BASE "aot/job.err", mode, stderr);
	setvbuf(stdout, NULL, _IONBF, 0);
	return 1;
}

// The job's assemblies from next on, for the next start should this run not live to compile them.
static void keep_rest_of_job(int next)
{
	remove(JOB_FILE);
	if (next >= job.assembly_count)
		return;
	FILE *file = fopen(JOB_FILE, "w");
	if (!file)
		return;
	const int status = host_write_rest(&job, next, file);
	if (fclose(file) != 0 || status != 0)
		remove(JOB_FILE);
}

// Mono's AOT compiler over a list of assemblies, which its driver calls (mini/aot-compiler.h). It writes them all to one
// outfile= and stops at the first that fails, and the driver stops at the first it can't open; so link_check.sh has the
// driver call the function below instead (ld's --wrap), which compiles a job's assemblies each on its own. The driver
// itself can run only once. Anything but such a job passes through.
#pragma weak __real_mono_aot_assemblies
int __real_mono_aot_assemblies(MonoAssembly **assemblies, int count, uint32_t optimizations, void *runtime_arguments,
	const char *options);

static int compile_assembly(const char *name, const char *options, uint32_t optimizations, void *runtime_arguments)
{
	MonoImageOpenStatus opened = MONO_IMAGE_OK;
	char *path = app_path(name);
	MonoAssembly *assembly = mono_assembly_open(path, &opened);
	if (!assembly) {
		printf("host: can't open %s (%d)\n", path, (int)opened);
		free(path);
		return -1;
	}
	// One of the app's own assemblies under another file's name.
	const char *file = mono_image_get_filename(mono_assembly_get_image(assembly));
	if (file && strcasecmp(file, path) != 0) {
		printf("host: %s is already loaded from %s\n", path, file);
		free(path);
		return -1;
	}
	free(path);
	// Under a name of its own until it's whole: the app takes an aot\<name>.s as one that is.
	static const char written[] = BASE "aot/job.s";
	char full[HOST_JOB_TEXT + sizeof written + 16], output[HOST_JOB_TEXT + 16];
	snprintf(full, sizeof full, "%s,outfile=%s", options, written);
	snprintf(output, sizeof output, BASE "aot/%s.s", name);
	remove(written);
	int status = __real_mono_aot_assemblies(&assembly, 1, optimizations, runtime_arguments, full);
	if (status == 0) {
		FILE *text = fopen(written, "r");
		if (!text || !host_whole_assembly(text)) {
			printf("host: %s's output is cut off: is the drive full?\n", name);
			status = -1;
		}
		if (text)
			fclose(text);
	}
	if (status == 0) {
		remove(output);
		status = rename(written, output);
	}
	if (status != 0)
		remove(written);
	return status;
}

int __wrap_mono_aot_assemblies(MonoAssembly **assemblies, int count, uint32_t optimizations, void *runtime_arguments,
	const char *options)
{
	if (!job_compiles)
		return __real_mono_aot_assemblies(assemblies, count, optimizations, runtime_arguments, options);
	for (int i = 0; i < job.assembly_count; i++) {
		const unsigned long long started = host_ms();
		keep_rest_of_job(i + 1);
		printf("host: compiling %s (%d of %d)\n", job.assemblies[i], i + 1, job.assembly_count);
		const int status = compile_assembly(job.assemblies[i], options, optimizations, runtime_arguments);
		printf("host: %s %s in %llu ms\n", job.assemblies[i], status == 0 ? "compiled" : "not compiled", host_ms() - started);
	}
	return 0;
}

// "__Internal" functions for the app's half of that (Adk360.NativeImages): start the title again, now, which then runs
// a job the app wrote; and load one .ni.dll, at a path such as game:\aot\X.ni.dll, before its assembly loads.
static int host_restart(void)
{
	return xsdk_launch("game:\\default.xex", NULL, 0);
}

static int host_ni_load(const char *path)
{
	return load_ni_dll(path);
}

// What the title's memory is in, in bytes, for an app's own diagnostics: the C heap's size (what malloc has taken from
// the system through sbrk), what of it is in use and what is free inside it, then the collector's heap and what of it
// is in use, then the C heap's blocks of 256 KB and more, which xsdk's malloc maps one by one outside that heap.
// Returns how many values there are; fills as many as fit.
extern int64_t mono_gc_get_heap_size(void);
extern int64_t mono_gc_get_used_size(void);

// mono_gc_get_used_size takes the collector's lock, and a thread inside a P/Invoke, as this one is, may not wait for a
// runtime lock: when the lock was held (a collection, another thread's allocation), the runtime ended the app with
// "Cannot transition thread ... with DO_BLOCKING". So the thread is back in the runtime's own state for the two calls.
extern void *mono_threads_enter_gc_unsafe_region(void **stackdata);
extern void mono_threads_exit_gc_unsafe_region(void *cookie, void **stackdata);

static int host_memory(long long *values, int count)
{
	struct mallinfo heap = mallinfo();
	void *stack_mark = NULL;
	void *cookie = mono_threads_enter_gc_unsafe_region(&stack_mark);
	long long heap_size = mono_gc_get_heap_size(), used_size = mono_gc_get_used_size();
	mono_threads_exit_gc_unsafe_region(cookie, &stack_mark);
	long long all[] = {(unsigned)heap.arena, (unsigned)heap.uordblks, (unsigned)heap.fordblks, heap_size,
					   used_size,	(unsigned)heap.hblkhd};
	int total = (int)(sizeof all / sizeof all[0]);
	for (int i = 0; i < total && i < count; i++)
		values[i] = all[i];
	return total;
}

// A host linked with ALLOC_OWNERS=1 writes who holds the C heap to game:/alloc-owners.txt (alloc_owners.c); returns
// how many owners, or -1 from any other host.
extern int xsdk_alloc_owners_write(const char *path) __attribute__((weak));
extern void mono_xsdk_trace_loads(void) __attribute__((weak));

// The start's counters for the app's marks (XboxApp.Mark prints them when XSDK_START_TRACE is set): the runtime's
// thirty (mono_xsdk_start_counters: main thread then the others; the JIT, AOT methods' patches, reads, opens and
// stats, assemblies loaded; each a count, 100 ns ticks and bytes), then the collections so far, their microseconds,
// the JIT pool's bytes used, and the hardware thread the caller is on. Returns how many values there are, 0 with the trace off. Takes no runtime lock.
static int host_start_counters(long long *values, int count)
{
	if (!start_trace)
		return 0;
	if (count < 0) {
		start_files_write();
		return 0;
	}
	long long all[34] = {0};
	mono_xsdk_start_counters(all, 30);
	if (mono_gc_collection_history) {
		const char *reason;
		int generation, microseconds, heap_kb, los_kb;
		long long when;
		for (int i = 0; mono_gc_collection_history(i, &reason, &generation, &microseconds, &heap_kb, &los_kb, &when); i++) {
			all[30]++;
			all[31] += microseconds;
		}
	}
	all[32] = (long long)mono_xsdk_jit_used();
	all[33] = xsdk_thread_hardware_thread();
	for (int i = 0; i < 34 && i < count; i++)
		values[i] = all[i];
	return 34;
}

static int host_alloc_owners(void)
{
	return xsdk_alloc_owners_write ? xsdk_alloc_owners_write("/game:/alloc-owners.txt") : -1;
}

// The large objects allocated since the last reset, a line a class, the most bytes first: what only a collection of
// everything frees. The runtime counts them from the first call on (or from the start with env:XSDK_GC_LOG=1), so a
// first call with reset begins a count. Returns the bytes written, or -1 from a runtime without the count.
extern size_t mono_xsdk_los_totals_describe(char *text, size_t text_size, int reset) __attribute__((weak));
extern void mono_xsdk_los_track(void) __attribute__((weak));

static int host_large_objects(char *buffer, int buffer_bytes, int reset)
{
	if (!mono_xsdk_los_totals_describe || !buffer || buffer_bytes <= 0)
		return -1;
	// It takes the collector's lock, as host_memory's calls do.
	void *stack_mark = NULL;
	void *cookie = mono_threads_enter_gc_unsafe_region(&stack_mark);
	const int written = (int)mono_xsdk_los_totals_describe(buffer, (size_t)buffer_bytes, reset);
	mono_threads_exit_gc_unsafe_region(cookie, &stack_mark);
	return written;
}

// The files of ni.txt that didn't load, a line each, into buffer; returns the bytes the whole list takes with its zero,
// or -1 from a runtime built without AOT, which has no images and no compiler.
static int host_ni_missing(char *buffer, int buffer_bytes)
{
	if (!mono_aot_register_module)
		return -1;
	// Asked for in a settings page, long after; all the same, the answer is of every image.
	if (ni_loader_started)
		finish_ni_loader();
	if (buffer && buffer_bytes > 0)
		snprintf(buffer, (size_t)buffer_bytes, "%s", missing_images);
	return (int)strlen(missing_images) + 1;
}

// A picture the app left, splash.raw beside the title or a compile job's aot\compile.raw (8 bytes, the width and height,
// big-endian; then each pixel, 0x00RRGGBB, row by row, at most 1280x720), or NULL; size gets its width and height.
#define SCREEN_WIDTH 1280
#define SCREEN_HEIGHT 720

static uint32_t *read_picture(const char *path, uint32_t size[2])
{
	uint32_t *pixels = NULL;
	FILE *file = fopen(path, "rb");

	size[0] = size[1] = 0;
	if (!file)
		return NULL;
	// Unbuffered: the pixels then come in one read. Through the C library's 1 KB buffer a 1280x720 picture was 3600
	// reads, 450 ms of a start on the main thread.
	setvbuf(file, NULL, _IONBF, 0);
	if (fread(size, sizeof(uint32_t) * 2, 1, file) != 1 || size[0] == 0 || size[1] == 0 || size[0] > SCREEN_WIDTH ||
		size[1] > SCREEN_HEIGHT) {
		printf("host: %s: not an image\n", path);
		size[0] = size[1] = 0;
	} else {
		pixels = malloc((size_t)size[0] * size[1] * 4);
		if (!pixels || fread(pixels, 4, (size_t)size[0] * size[1], file) != (size_t)size[0] * size[1]) {
			printf("host: %s: can't read its %ux%u pixels\n", path, (unsigned)size[0], (unsigned)size[1]);
			free(pixels);
			pixels = NULL;
			size[0] = size[1] = 0;
		}
	}
	fclose(file);
	return pixels;
}

#ifdef HOST_V4X
// The app's splash screen, as Silverlight's host shows its SplashScreenImage: splash.raw, put up as the title starts
// and kept until the app's first frame (xsdk's splash: vulkan4xenon's vkCreateDevice keeps one that's up, and
// present's first frame takes it down). An app without one shows vulkan4xenon's logo once it opens the GPU, as before.
static void show_splash(void)
{
	uint32_t size[2];
	uint32_t *pixels = read_picture(BASE "splash.raw", size);
	NTSTATUS status;

	early_mark("splash.raw read");
	if (!pixels)
		return;
	// The console's boot animation keeps flipping its own frames until the GPU is taken, so a splash shown before
	// stays behind it: the GPU opens first. vulkan4xenon's open is then a second one, and the exit closes both.
	status = xsdk_gpu_open();
	if (!NT_SUCCESS(status)) {
		printf("host: splash: the GPU didn't open: 0x%08X\n", (unsigned)status);
		free(pixels);
		return;
	}
	early_mark("GPU opened for the splash");
	xsdk_splash_set_image(pixels, size[0], size[1]);
	status = xsdk_splash_begin();
	xsdk_splash_set_image(NULL, 0, 0);
	free(pixels);
	printf("host: splash %ux%u: 0x%08X\n", (unsigned)size[0], (unsigned)size[1], (unsigned)status);
}
#endif

// A compile run's screen (Mono's AOT compiler, run from the PC by Xbox360ADK's adk360 aot, or a compile job,
// take_job), which never draws a frame of its own: the app's splash.raw centred on black, or black alone, and
// "Compiling, please wait" below the middle on a dark, half-transparent box (so it reads over a light image), its dots
// counting up to three and back every half second, in X11's 10x20 font at twice its size (host_font.h). Drawn by the
// CPU into xsdk_present's front buffers on a thread of its own, and presented through the kernel's swap every frame,
// as xsdk's splash does, so XAM's notifications ("Player1 signed in") show over it and go again. The compiler doesn't
// use the GPU, and any title build has this (no V4X).
//
// The font is ASCII's, and the text English unless the job has its own (message:). An app in any other script draws the
// message itself, as aot\compile.raw, in splash.raw's format: it goes where the text would, on a box of its own size, as
// it is, with no dots; one that fills the screen replaces it all.
#define MESSAGE_SCALE 2
#define COMPILE_PICTURE BASE "aot/compile.raw"
#define COMPILE_DOTS 3
#define DOT_MS 500
#define FRAME_MS 33
#define COMPILE_BUFFERS 2
#define BOX_PADDING 16
#define MESSAGE_TOP (SCREEN_HEIGHT * 3 / 4)
// The rows the dots change: the box's.
#define BAND_TOP (MESSAGE_TOP - BOX_PADDING)
#define BAND_ROWS (HOST_FONT_HEIGHT * MESSAGE_SCALE + MESSAGE_SCALE + 2 * BOX_PADDING)

// xsdk's (src/tiled.c), in no installed header: where a pixel of the front buffer's tiled layout is.
uint32_t xsdk_tiled_2d(uint32_t x, uint32_t y, uint32_t pitch_texels, uint32_t bytes_per_texel_log2);

static struct {
	// The whole screen without the message, until both front buffers have it; then the box's rows alone, and those
	// rows with the message and each count of dots.
	uint32_t *screen;
	uint32_t *band;
	uint32_t *drawn;
	const char *message;
	// The app's picture stands in for the text.
	int picture;
	volatile int stop;
	pthread_t thread;
} compile_screen;

static int message_width(void)
{
	// The whole message with its dots, so it doesn't move as they count.
	return (int)(strlen(compile_screen.message) + COMPILE_DOTS) * HOST_FONT_WIDTH * MESSAGE_SCALE;
}

// rows is SCREEN_WIDTH wide, its first row the screen's row top.
static void draw_message(uint32_t *rows, int top, int count, const char *message)
{
	const int left = (SCREEN_WIDTH - message_width()) / 2;
	for (int pass = 0; pass < 2; pass++) {
		// A shadow first, a pixel down and right, then the white.
		const int offset = pass == 0 ? MESSAGE_SCALE : 0;
		const uint32_t colour = pass == 0 ? 0x00000000 : 0x00FFFFFF;
		for (int i = 0; message[i]; i++) {
			const unsigned char c = (unsigned char)message[i];
			if (c < HOST_FONT_FIRST || c > HOST_FONT_LAST)
				continue;
			const uint16_t *glyph = host_font_rows[c - HOST_FONT_FIRST];
			for (int row = 0; row < HOST_FONT_HEIGHT * MESSAGE_SCALE; row++) {
				const int y = MESSAGE_TOP + row + offset - top;
				for (int column = 0; column < HOST_FONT_WIDTH * MESSAGE_SCALE; column++) {
					const int x = left + (i * HOST_FONT_WIDTH * MESSAGE_SCALE) + column + offset;
					if (x >= 0 && x < SCREEN_WIDTH && y >= 0 && y < count &&
						(glyph[row / MESSAGE_SCALE] & (0x8000 >> (column / MESSAGE_SCALE))))
						rows[y * SCREEN_WIDTH + x] = colour;
				}
			}
		}
	}
}

// The box: the screen under it at a third of its brightness, as much of it as is on the screen.
static void draw_box(uint32_t *screen, int left, int top, int width, int height)
{
	for (int y = top < 0 ? 0 : top; y < top + height && y < SCREEN_HEIGHT; y++)
		for (int x = left < 0 ? 0 : left; x < left + width && x < SCREEN_WIDTH; x++) {
			const uint32_t pixel = screen[y * SCREEN_WIDTH + x];
			screen[y * SCREEN_WIDTH + x] = ((pixel >> 16 & 0xFF) / 3) << 16 | ((pixel >> 8 & 0xFF) / 3) << 8 | (pixel & 0xFF) / 3;
		}
}

// Rows top to top + count into a front buffer: each pixel's bytes B, G, R, A, as resolves write them.
static void put_rows(volatile uint32_t *buffer, const uint32_t *rows, int top, int count)
{
	for (int y = 0; y < count; y++)
		for (int x = 0; x < SCREEN_WIDTH; x++)
			buffer[xsdk_tiled_2d((uint32_t)x, (uint32_t)(top + y), SCREEN_WIDTH, 2) >> 2] =
				__builtin_bswap32(0xFF000000u | rows[y * SCREEN_WIDTH + x]);
	__asm__ volatile("sync" ::: "memory");
}

static void *present_compile_screen(void *unused)
{
	(void)unused;
	const struct timespec frame = {.tv_sec = 0, .tv_nsec = FRAME_MS * 1000000L};
	const unsigned long long started = host_ms();
	// What each front buffer shows: nothing yet (-2), the screen without the message (-1), or a count of dots.
	int shown[COMPILE_BUFFERS] = {-2, -2};
	uint32_t addresses[COMPILE_BUFFERS];
	for (int i = 0; i < COMPILE_BUFFERS; i++)
		addresses[i] = xsdk_present_buffer_address((uint32_t)i);
	while (!compile_screen.stop) {
		uint32_t address;
		if (!NT_SUCCESS(xsdk_present_begin(&address, 1000)))
			continue;
		const int index = address == addresses[1] ? 1 : 0;
		volatile uint32_t *const pixels = xsdk_present_pixels(address);
		const int dots = (int)((host_ms() - started) / DOT_MS % (COMPILE_DOTS + 1));
		if (shown[index] == -2) {
			put_rows(pixels, compile_screen.screen, 0, SCREEN_HEIGHT);
			shown[index] = -1;
			if (shown[1 - index] != -2) {
				free(compile_screen.screen);
				compile_screen.screen = NULL;
			}
		}
		if (!compile_screen.picture && shown[index] != dots) {
			char message[HOST_MESSAGE_MAX + COMPILE_DOTS + 1];
			snprintf(message, sizeof message, "%s%.*s", compile_screen.message, dots, "...");
			memcpy(compile_screen.drawn, compile_screen.band, (size_t)SCREEN_WIDTH * BAND_ROWS * 4);
			draw_message(compile_screen.drawn, BAND_TOP, BAND_ROWS, message);
			put_rows(pixels, compile_screen.drawn, BAND_TOP, BAND_ROWS);
			shown[index] = dots;
		}
		xsdk_present_end();
		nanosleep(&frame, NULL);
	}
	return NULL;
}

// At exit, before xsdk's _exit closes the display under the thread.
static void stop_compile_screen(void)
{
	compile_screen.stop = 1;
	pthread_join(compile_screen.thread, NULL);
}

// A picture, size[0] wide, onto the screen at left and top.
static void draw_picture(uint32_t *screen, const uint32_t *pixels, const uint32_t size[2], int left, int top)
{
	for (uint32_t y = 0; y < size[1]; y++)
		memcpy(screen + (size_t)(top + (int)y) * SCREEN_WIDTH + left, pixels + (size_t)y * size[0], (size_t)size[0] * 4);
}

static void show_compile_screen(int is_job)
{
	uint32_t size[2], width = 0, height = 0;
	uint32_t *pixels = read_picture(BASE "splash.raw", size);
	NTSTATUS status;

	compile_screen.screen = calloc((size_t)SCREEN_WIDTH * SCREEN_HEIGHT, 4);
	compile_screen.band = malloc((size_t)SCREEN_WIDTH * BAND_ROWS * 4);
	compile_screen.drawn = malloc((size_t)SCREEN_WIDTH * BAND_ROWS * 4);
	if (!compile_screen.screen || !compile_screen.band || !compile_screen.drawn) {
		free(pixels);
		return;
	}
	draw_picture(compile_screen.screen, pixels, size, (SCREEN_WIDTH - (int)size[0]) / 2, (SCREEN_HEIGHT - (int)size[1]) / 2);
	free(pixels);
	compile_screen.message = is_job && job.message[0] ? job.message : HOST_DEFAULT_MESSAGE;
	pixels = is_job ? read_picture(COMPILE_PICTURE, size) : NULL;
	compile_screen.picture = pixels != NULL;
	if (pixels) {
		int left, top;
		host_place((int)size[0], (int)size[1], SCREEN_WIDTH, SCREEN_HEIGHT,
			MESSAGE_TOP + HOST_FONT_HEIGHT * MESSAGE_SCALE / 2, &left, &top);
		draw_box(compile_screen.screen, left - BOX_PADDING, top - BOX_PADDING, (int)size[0] + 2 * BOX_PADDING,
			(int)size[1] + 2 * BOX_PADDING);
		draw_picture(compile_screen.screen, pixels, size, left, top);
		free(pixels);
	} else {
		const int width = message_width() + 4 * BOX_PADDING;
		draw_box(compile_screen.screen, (SCREEN_WIDTH - width) / 2, BAND_TOP, width, BAND_ROWS);
	}
	memcpy(compile_screen.band, compile_screen.screen + (size_t)BAND_TOP * SCREEN_WIDTH,
		(size_t)SCREEN_WIDTH * BAND_ROWS * 4);
	// The GPU first, as for the splash: the console's boot animation flips its frames until it's taken.
	status = xsdk_gpu_open();
	if (NT_SUCCESS(status))
		status = xsdk_present_open(XSDK_DISPLAY_720P, COMPILE_BUFFERS, 1, &width, &height);
	if (NT_SUCCESS(status) && (width != SCREEN_WIDTH || height != SCREEN_HEIGHT))
		status = STATUS_NOT_SUPPORTED;
	if (NT_SUCCESS(status) && pthread_create(&compile_screen.thread, NULL, present_compile_screen, NULL) == 0)
		atexit(stop_compile_screen);
	printf("host: compile screen: 0x%08X\n", (unsigned)status);
}

// Whether app.txt runs Mono's AOT compiler ("--aot=..." on its first line), as adk360 aot's runs do.
static int app_compiles(void)
{
	char line[8] = "";
	FILE *file = fopen(BASE "app.txt", "r");
	if (!file)
		return 0;
	if (!fgets(line, sizeof line, file))
		line[0] = 0;
	fclose(file);
	return strncmp(line, "--aot", 5) == 0;
}

// Milliseconds on the monotonic clock, the one .NET's Environment.TickCount64 reads: the host's startup marks and a
// title's own can be put on one line (CONSOLE.md, "Startup").
static unsigned long long host_ms(void)
{
	struct timespec time;
	clock_gettime(CLOCK_MONOTONIC, &time);
	return (unsigned long long)time.tv_sec * 1000u + (unsigned long long)time.tv_nsec / 1000000u;
}

// A compile job's message stays up at least this long, however the run ends: a small assembly compiles in a fraction
// of a second, and the message would only flash.
#define MESSAGE_MS 2000
static unsigned long long message_shown;

static void hold_message(void)
{
	const unsigned long long shown = host_ms() - message_shown;
	if (shown < MESSAGE_MS) {
		const unsigned long long left = MESSAGE_MS - shown;
		const struct timespec wait = {.tv_sec = (time_t)(left / 1000), .tv_nsec = (long)(left % 1000) * 1000000};
		nanosleep(&wait, NULL);
	}
}

// The runtime's (metadata/threads.c), in no installed header.
void mono_threads_set_default_stacksize(uint32_t stacksize);

// Threads the runtime starts without a size of their own (the thread pool's, a new Thread()) get this much stack,
// not Mono's 1 MB: the console has no paging, so each stack is that much memory held for the thread's life.
// Silverdash's threads used at most 55 KB after a tour of every page (the Main thread, the XEX's own, 336 KB).
// app.txt's "env:XSDK_THREAD_STACK=<bytes>" sets another size.
#define HOST_THREAD_STACK (512 * 1024)

int main(void)
{
	const unsigned long long started = host_ms();
	const int is_job = take_job();
	if (is_job || app_compiles()) {
		// A job compiles against the app's assemblies, CoreLib first, which a package in one file has in its bundle.
		if (is_job)
			open_bundle();
		show_compile_screen(is_job);
		// A job's message stays up a while (hold_message); a compile from the PC ends when the PC says.
		if (is_job) {
			message_shown = host_ms();
			atexit(hold_message);
		}
	}
	else {
		open_bundle();
		start_ni_loader();
#ifdef HOST_V4X
		early_mark("image loader started");
		show_splash();
#endif
		early_mark("splash shown");
	}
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
	int regression;
	int argc = app_arguments(is_job ? JOB_TAKEN : BASE "app.txt", argv, &regression);
	if (is_job)
		remove(JOB_TAKEN);
	if (job_compiles) {
		// The driver opens what it's given, so it gets CoreLib, which is there; __wrap_mono_aot_assemblies opens the rest.
		argv[2] = app_path("System.Private.CoreLib");
		argv[argc = 3] = NULL;
	}
	if (ni_loader_started && argc > 0) {
		// "/game:/Silverdash360.dll": its image is the next the main thread asks for after CoreLib's.
		const char *file = strrchr(argv[0], '/') ? strrchr(argv[0], '/') + 1 : argv[0];
		const size_t length = strlen(file) > 4 ? strlen(file) - 4 : 0;
		pthread_mutex_lock(&ni_lock);
		if (length && length < sizeof ni_app_assembly)
			memcpy(ni_app_assembly, file, length);
		pthread_mutex_unlock(&ni_lock);
	}
	early_mark("app.txt read");
	start_trace = getenv("XSDK_START_TRACE") != NULL && &mono_xsdk_start_counting_begin;
	// The collection log lists each collection's large objects: counted only when it is asked for.
	if (getenv("XSDK_GC_LOG") && mono_xsdk_los_track)
		mono_xsdk_los_track();
	if (start_trace) {
		start_main_thread = pthread_self();
		start_files = calloc(START_FILES, sizeof *start_files);
		mono_xsdk_start_counting_begin(0);
	}
	if (!regression) {
		last_exit_written = last_exit_time();
		xsdk_on_exit(write_last_exit);
	}
	MonoAssembly *assembly;
	MonoDomain *domain;
	int status;

	mono_xsdk_pinvoke_register_library("libSystem.IO.Compression.Native", compression_lookup);
#ifdef HOST_CRYPTO
	mono_xsdk_pinvoke_register_library("libSystem.Security.Cryptography.Native.OpenSsl", crypto_lookup);
#endif
#ifdef HOST_SKIA
	mono_xsdk_pinvoke_register_library("libSkiaSharp", skia_lookup);
	mono_xsdk_pinvoke_register_library("libHarfBuzzSharp", harfbuzz_lookup);
#endif
	for (int i = 0; xsdk_native_libraries && xsdk_native_libraries[i].name; i++) {
		if (mono_xsdk_pinvoke_register_library(xsdk_native_libraries[i].name, xsdk_native_libraries[i].lookup) != 0)
			fprintf(stderr, "host: can't register %s's P/Invoke table\n", xsdk_native_libraries[i].name);
	}
	// app.txt's env:XSDK_STDOUT_UNBUFFERED=1: every line reaches default.log at once, for a title that hangs.
	if (getenv("XSDK_STDOUT_UNBUFFERED"))
		setvbuf(stdout, NULL, _IONBF, 0);
	for (int i = 0; xsdk_aot_modules && xsdk_aot_modules[i]; i++)
		mono_aot_register_module((void **)*xsdk_aot_modules[i]); // each module's _info symbol points at its info
	if (xsdk_aot_modules)
		printf("host: AOT images linked in\n");
	else if (mono_aot_register_module && !is_job && !ni_loader_started)
		finish_ni_loader();
	if (start_trace) {
		for (int i = 0; i < early_mark_count; i++)
			printf("host: %s at %llu ms\n", early_marks[i].what, early_marks[i].at);
		printf("host: %u reads of %u bytes before the trace began\n", early_reads, early_read_bytes);
	}
	// Path.GetTempPath's folder: /tmp isn't a drive here.
	mkdir(BASE "tmp", 0777);
	setenv("TMPDIR", BASE "tmp/", 0);
	const char *thread_stack = getenv("XSDK_THREAD_STACK");
	mono_threads_set_default_stacksize(thread_stack ? (uint32_t)strtoul(thread_stack, NULL, 0) : HOST_THREAD_STACK);
	printf("host: main at %llu ms; starting .NET at %llu ms (%s)\n", started, host_ms(), values[0]);
	fflush(stdout);
	status = monovm_initialize((int)(sizeof keys / sizeof keys[0]), keys, values);
	if (status != 0) {
		printf("host: monovm_initialize failed: 0x%x\n", status);
		return 1;
	}
	if (mono_xsdk_pinvoke_register("__Internal", "mono_test_check", (void *)test_check) != 0 ||
		mono_xsdk_pinvoke_register("__Internal", "mono_test_log", (void *)test_log) != 0 ||
		mono_xsdk_pinvoke_register("__Internal", "xsdk_host_restart", (void *)host_restart) != 0 ||
		mono_xsdk_pinvoke_register("__Internal", "xsdk_host_ni_load", (void *)host_ni_load) != 0 ||
		mono_xsdk_pinvoke_register("__Internal", "xsdk_host_ni_missing", (void *)host_ni_missing) != 0 ||
		mono_xsdk_pinvoke_register("__Internal", "xsdk_host_memory", (void *)host_memory) != 0 ||
		mono_xsdk_pinvoke_register("__Internal", "xsdk_host_alloc_owners", (void *)host_alloc_owners) != 0 ||
		mono_xsdk_pinvoke_register("__Internal", "xsdk_host_start_counters", (void *)host_start_counters) != 0 ||
		mono_xsdk_pinvoke_register("__Internal", "xsdk_host_large_objects", (void *)host_large_objects) != 0 ||
		register_natives() != 0 || mono_test_register() != 0) {
		printf("host: registering native functions failed\n");
		return 1;
	}
	if (regression) {
		status = mono_main(argc, argv);
		printf("host: mono %s returned %d\n", argv[1], status);
		fflush(stdout);
		return status;
	}
	printf("host: .NET initialized at %llu ms\n", host_ms());
	jit_map_start();
#ifdef HOST_AOT_PROFILER
	const char *aot_profile = getenv("XSDK_AOT_PROFILE");
	if (aot_profile) {
		char desc[512];
		snprintf(desc, sizeof desc, "aot:%s", aot_profile);
		mono_profiler_init_aot(desc);
		printf("host: AOT profiler on (%s)\n", aot_profile);
	}
#endif
	domain = mono_jit_init_version("app", "v4.0.30319");
	if (!domain) {
		printf("host: the JIT didn't start\n");
		return 1;
	}
	if (start_trace) {
		mono_xsdk_start_counting_begin(1);
		printf("host: runtime started at %llu ms\n", host_ms());
	}
	// env:XSDK_LOAD_TRACE=1: each assembly's load from here on, with the managed calls it came from.
	if (mono_xsdk_trace_loads && getenv("XSDK_LOAD_TRACE"))
		mono_xsdk_trace_loads();
	if (&mono_xsdk_trace_alloc_size && getenv("XSDK_ALLOC_TRACE"))
		mono_xsdk_trace_alloc_size = (size_t)atoi(getenv("XSDK_ALLOC_TRACE"));
	start_resolve_ahead();
	assembly = mono_assembly_open(argv[0], NULL);
	if (!assembly) {
		printf("host: can't open %s\n", argv[0]);
		return 1;
	}
	const unsigned long r2 = read_r2(), r13 = read_r13();
	printf("host: %s opened at %llu ms\n", argv[0], host_ms());
	fflush(stdout);
	status = mono_jit_exec(domain, assembly, argc, argv);
	main_returned = 1;
	finish_resolve_ahead();
	print_collections();
	if (passed_count || failed_count) {
		// r2 is the small-data pointer xsdk keeps for C, and r13 the kernel's processor block: managed code and the
		// runtime's trampolines must leave both alone.
		test_check("r2 and r13 preserved", read_r2() == r2 && read_r13() == r13);
		printf("host: %u passed, %u failed\n", passed_count, failed_count);
		if (failed_count && status == 0)
			status = 1;
	}
	printf("host: %s returned %d\n", argv[0], status);
	if (jit_map)
		fclose(jit_map);
	void *pool;
	size_t pool_bytes;
	mono_xsdk_title_jit_pool(&pool, &pool_bytes);
	printf("host: JIT pool %u KB used of %u KB\n", (unsigned)(mono_xsdk_jit_used() >> 10), (unsigned)(pool_bytes >> 10));
	fflush(stdout);
	return status;
}
