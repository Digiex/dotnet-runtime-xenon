// default.xex of a package whose host is packed (the Xbox 360 ADK's Adk360SingleFile): the small title the console's
// loader starts, which unpacks the real host from the bundle that follows it in its own file and runs it.
//
//   game:\default.xex = <this XEX> <bundle: "host.xex", the app's assemblies and images> <index> <footer>
//
// The console's loader reads all of a title's XEX before it runs any of it, and 20 MB of host is most of what a
// slow drive has to give before the first frame. Here the loader reads 20 KB, and the host comes as an LZ4 block of
// half its size, unpacked at 400 MB a second.
//
// It reads the bundle's footer and index (host.c, "A package in one file"), finds the entry HOST_NAME, reads and
// LZ4-decodes it (lz4_block.h, the host's decoder), gives the XEX's bytes to the kernel's XexLoadImageFromMemory, as
// the host gives it the AOT images, frees both buffers, and calls the module's export 1 on this thread, the title's
// main one: the host's C runtime startup (host_module.c), which doesn't return. The host is linked as a module at a
// base past this image's end (link_check.sh, HOST_MODULE).
//
// Freestanding: no C library and no xsdk_start. Its imports are the kernel's (and XAM's, to end the title where it
// can't go on); memcpy and memset come from libxsdk.a's and newlib's own objects, which need nothing else. Where it
// fails it says why in game:\stub.log and to the debugger, since xsdk's log starts with the host.
#include <stddef.h>
#include <stdint.h>

#include "xsdk/kernel.h"

#include "lz4_block.h"

#define HOST_NAME "host.xex"
#define BUNDLE_MAGIC "ADK360 BUNDLE 2\n"
#define XBOXKRNL_XEX_LOAD_IMAGE_FROM_MEMORY 0x19A
#define HOST_START_ORDINAL 1

typedef NTSTATUS (*xex_load_image_from_memory)(const void *image, uint32_t bytes, const char *name, uint32_t flags,
	uint32_t min_version, HANDLE *module);

static const char self_path[] = "game:\\default.xex";
static const ANSI_STRING self_name = {.length = sizeof self_path - 1, .maximum_length = sizeof self_path, .pointer = self_path};
static const OBJECT_ATTRIBUTES self_attributes = {.root_directory = OB_DOS_DEVICES, .name = &self_name};
static const char log_path[] = "game:\\stub.log";
static const ANSI_STRING log_name = {.length = sizeof log_path - 1, .maximum_length = sizeof log_path, .pointer = log_path};
static const OBJECT_ATTRIBUTES log_attributes = {.root_directory = OB_DOS_DEVICES, .name = &log_name};

static char log_text[2048];
static uint32_t log_bytes;

static void say(const char *text)
{
	while (*text && log_bytes < sizeof log_text - 1)
		log_text[log_bytes++] = *text++;
	log_text[log_bytes] = 0;
}

static void say_hex(uint32_t value)
{
	char digits[11] = "0x";
	for (int i = 0; i < 8; i++)
		digits[2 + i] = "0123456789ABCDEF"[value >> (28 - 4 * i) & 15];
	digits[10] = 0;
	say(digits);
}

static void write_log(void)
{
	IO_STATUS_BLOCK io;
	HANDLE file;
	(void)DbgPrint("%s", log_text);
	if (!NT_SUCCESS(NtCreateFile(&file, GENERIC_WRITE | SYNCHRONIZE, &log_attributes, &io, NULL, FILE_ATTRIBUTE_NORMAL, 0,
			FILE_OVERWRITE_IF, FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE)))
		return;
	(void)NtWriteFile(file, 0, NULL, NULL, &io, log_text, log_bytes, NULL);
	(void)NtClose(file);
}

static void fail(const char *what, uint32_t status)
{
	say("stub: FAILED: ");
	say(what);
	say(" ");
	say_hex(status);
	say("\n");
	write_log();
	XamLoaderTerminateTitle();
	for (;;)
		;
}

static void *allocate(uint32_t bytes)
{
	void *base = NULL;
	const NTSTATUS status = NtAllocateVirtualMemory(&base, &bytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE, 0);
	if (!NT_SUCCESS(status))
		fail("NtAllocateVirtualMemory", (uint32_t)status);
	return base;
}

static void release(void *base)
{
	uint32_t bytes = 0;
	const NTSTATUS status = NtFreeVirtualMemory(&base, &bytes, MEM_RELEASE, 0);
	if (!NT_SUCCESS(status))
		fail("NtFreeVirtualMemory", (uint32_t)status);
}

static void read_at(HANDLE file, void *buffer, uint32_t bytes, uint32_t offset)
{
	IO_STATUS_BLOCK io = {0};
	uint32_t got = 0;
	while (got < bytes) {
		const uint64_t at = (uint64_t)offset + got;
		const NTSTATUS status = NtReadFile(file, 0, NULL, NULL, &io, (char *)buffer + got, bytes - got, &at);
		if (!NT_SUCCESS(status) || io.information == 0)
			fail("NtReadFile", (uint32_t)status);
		got += io.information;
	}
}

static uint32_t be32(const uint8_t *at)
{
	return (uint32_t)at[0] << 24 | (uint32_t)at[1] << 16 | (uint32_t)at[2] << 8 | at[3];
}

// A decimal number at *text, which moves past it and the space after it.
static uint32_t number(const char **text)
{
	uint32_t value = 0;
	while (**text >= '0' && **text <= '9')
		value = value * 10 + (uint32_t)(*(*text)++ - '0');
	if (**text == ' ')
		(*text)++;
	return value;
}

// The index's line for HOST_NAME: "<offset> <bytes there> <raw bytes> <name>".
static int find_host(const char *index, uint32_t *offset, uint32_t *packed, uint32_t *bytes)
{
	for (const char *line = index; *line;) {
		const char *at = line;
		*offset = number(&at);
		*packed = number(&at);
		*bytes = number(&at);
		const char *name = HOST_NAME;
		while (*name && *at == *name)
			at++, name++;
		if (!*name && (*at == '\n' || *at == '\r' || !*at))
			return 1;
		while (*line && *line != '\n')
			line++;
		if (*line)
			line++;
	}
	return 0;
}

void stub_start(void)
{
	IO_STATUS_BLOCK io;
	HANDLE file, kernel, module = 0;
	FILE_NETWORK_OPEN_INFORMATION information;
	NTSTATUS status = NtQueryFullAttributesFile(&self_attributes, &information);
	if (!NT_SUCCESS(status))
		fail("NtQueryFullAttributesFile(game:\\default.xex)", (uint32_t)status);
	const uint32_t file_bytes = (uint32_t)information.end_of_file;
	status = NtCreateFile(&file, GENERIC_READ | SYNCHRONIZE, &self_attributes, &io, NULL, FILE_ATTRIBUTE_NORMAL,
		FILE_SHARE_READ, FILE_OPEN, FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE);
	if (!NT_SUCCESS(status))
		fail("NtCreateFile(game:\\default.xex)", (uint32_t)status);

	uint8_t footer[32];
	if (file_bytes < sizeof footer)
		fail("default.xex has no bundle", file_bytes);
	read_at(file, footer, sizeof footer, file_bytes - sizeof footer);
	for (int i = 0; i < 16; i++)
		if (footer[i] != (uint8_t)BUNDLE_MAGIC[i])
			fail("default.xex has no bundle", file_bytes);
	const uint32_t index_at = be32(footer + 16), index_bytes = be32(footer + 20);
	if (index_bytes > (1u << 20) || (uint64_t)index_at + index_bytes > file_bytes)
		fail("the bundle's index", index_at);
	char *index = allocate(index_bytes + 1);
	read_at(file, index, index_bytes, index_at);
	index[index_bytes] = 0;
	uint32_t offset, packed, bytes;
	if (!find_host(index, &offset, &packed, &bytes))
		fail("no " HOST_NAME " in the bundle", 0);
	release(index);
	if (packed > bytes || (uint64_t)offset + packed > file_bytes)
		fail("the bundle's entry for " HOST_NAME, offset);

	// The XEX's bytes, and the block they unpack from unless the entry is stored.
	uint8_t *xex = allocate(bytes);
	uint8_t *block = packed < bytes ? allocate(packed) : xex;
	read_at(file, block, packed, offset);
	(void)NtClose(file);
	if (block != xex) {
		const size_t unpacked = lz4_block_decode(block, packed, xex, bytes);
		if (unpacked != bytes)
			fail("lz4_block_decode", (uint32_t)unpacked);
		release(block);
	}

	void *entry = NULL;
	if (XexGetModuleHandle("xboxkrnl.exe", &kernel) != 0)
		fail("XexGetModuleHandle(xboxkrnl.exe)", 0);
	status = XexGetProcedureAddress(kernel, XBOXKRNL_XEX_LOAD_IMAGE_FROM_MEMORY, &entry);
	if (!NT_SUCCESS(status) || !entry)
		fail("the kernel has no XexLoadImageFromMemory", (uint32_t)status);
	status = ((xex_load_image_from_memory)entry)(xex, bytes, HOST_NAME, XEX_LOAD_IMAGE_TITLE | XEX_LOAD_IMAGE_DLL, 0, &module);
	if (!NT_SUCCESS(status) || !module)
		fail("XexLoadImageFromMemory(" HOST_NAME ")", (uint32_t)status);
	release(xex);
	void *start = NULL;
	status = XexGetProcedureAddress(module, HOST_START_ORDINAL, &start);
	if (!NT_SUCCESS(status) || !start)
		fail("XexGetProcedureAddress(" HOST_NAME ", 1)", (uint32_t)status);

	// A call, not a jump: Xenia runs a tail call's target as its caller (xsdk.ld).
	((void (*)(void))start)();
	fail("the host returned", 0);
}
