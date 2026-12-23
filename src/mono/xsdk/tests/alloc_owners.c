// Who holds the C heap: a host linked with ALLOC_OWNERS=1 (link_check.sh) has malloc and its kin pass through here,
// and each block is counted against the calls it was asked from, eight return addresses up. xsdk_alloc_owners_write
// lists the owners, the most live bytes first, for alloc_owners.py to name from the host's link map. It costs 20 MB
// and a stack walk for each block, so no host has it unless asked for.
//
// Blocks the C library asks for itself (a FILE's buffer, strdup) don't pass through, and are not counted.
#include <malloc.h>
#include <reent.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

void *__real_malloc(size_t size);
void *__real_calloc(size_t count, size_t size);
void *__real_realloc(void *block, size_t size);
void *__real_memalign(size_t alignment, size_t size);
void *__real_aligned_alloc(size_t alignment, size_t size);
int __real_posix_memalign(void **block, size_t alignment, size_t size);
void __real_free(void *block);
// malloc's own lock, which one thread may take again: what is counted here is what malloc just did.
void __malloc_lock(struct _reent *reent);
void __malloc_unlock(struct _reent *reent);

enum {
	FRAMES = 8,
	OWNERS = 1 << 17,
	BLOCKS = 1 << 20,
	// A frame's caller is above it and near: anything else isn't a frame.
	FRAME_MAX_BYTES = 1 << 20,
};

struct owner {
	uint32_t frames[FRAMES];
	uint32_t live_bytes;
	uint32_t live_blocks;
	// Every block ever asked for from here, and their bytes in KB.
	uint32_t blocks;
	uint32_t kilobytes;
	uint32_t peak_bytes;
};

struct block {
	uint32_t address;
	uint32_t size;
	uint32_t owner;
};

// The last owner is everyone's once the table is full.
static struct owner owners[OWNERS + 1];
static struct block blocks[BLOCKS];
static uint32_t block_count;
static uint32_t uncounted_blocks;

static int is_code(uint32_t address)
{
	// The title's image and its DLLs' (docs: the address space), which the JIT's pool is part of.
	return address >= 0x82000000u && address < 0x90000000u;
}

// The return addresses above the caller's, from the stack's back chain: 0(r1) is the caller's frame, and a function
// saves its return address at 4 of its caller's frame.
static __attribute__((noinline)) void walk(uint32_t *frames)
{
	uint32_t frame = (uint32_t)(uintptr_t)__builtin_frame_address(0);
	int count = 0;
	// This function's frame and the wrapper's are skipped.
	for (int depth = 0; depth < FRAMES + 2; depth++) {
		uint32_t next = *(uint32_t *)(uintptr_t)frame;
		if (next <= frame || next - frame > FRAME_MAX_BYTES || (next & 7) != 0)
			break;
		uint32_t address = *(uint32_t *)(uintptr_t)(next + 4);
		if (!is_code(address))
			break;
		if (depth >= 1 && count < FRAMES)
			frames[count++] = address;
		frame = next;
	}
	while (count < FRAMES)
		frames[count++] = 0;
}

static uint32_t find_owner(const uint32_t *frames)
{
	uint32_t hash = 2166136261u;
	for (int i = 0; i < FRAMES; i++)
		hash = (hash ^ frames[i]) * 16777619u;
	for (uint32_t probe = 0; probe < 512; probe++) {
		struct owner *owner = &owners[(hash + probe) & (OWNERS - 1)];
		if (!owner->frames[0] && !owner->blocks) {
			memcpy(owner->frames, frames, sizeof owner->frames);
			return (hash + probe) & (OWNERS - 1);
		}
		if (!memcmp(owner->frames, frames, sizeof owner->frames))
			return (hash + probe) & (OWNERS - 1);
	}
	return OWNERS;
}

static uint32_t slot_of(uint32_t address)
{
	return ((address >> 3) * 2654435761u) >> 12;
}

static void add(void *block, size_t size, const uint32_t *frames)
{
	if (!block)
		return;
	__malloc_lock(_REENT);
	if (block_count >= BLOCKS - BLOCKS / 8) {
		uncounted_blocks++;
	} else {
		uint32_t index = find_owner(frames);
		struct owner *owner = &owners[index];
		owner->live_bytes += (uint32_t)size;
		owner->live_blocks++;
		owner->blocks++;
		owner->kilobytes += (uint32_t)(size + 1023) >> 10;
		if (owner->live_bytes > owner->peak_bytes)
			owner->peak_bytes = owner->live_bytes;
		uint32_t slot = slot_of((uint32_t)(uintptr_t)block);
		while (blocks[slot].address)
			slot = (slot + 1) & (BLOCKS - 1);
		blocks[slot] = (struct block){(uint32_t)(uintptr_t)block, (uint32_t)size, index};
		block_count++;
	}
	__malloc_unlock(_REENT);
}

static void remove_block(void *block)
{
	if (!block)
		return;
	__malloc_lock(_REENT);
	uint32_t slot = slot_of((uint32_t)(uintptr_t)block);
	while (blocks[slot].address && blocks[slot].address != (uint32_t)(uintptr_t)block)
		slot = (slot + 1) & (BLOCKS - 1);
	if (blocks[slot].address) {
		struct owner *owner = &owners[blocks[slot].owner];
		owner->live_bytes -= blocks[slot].size;
		owner->live_blocks--;
		block_count--;
		// The entries after it move up, so that a search never meets a gap before what it looks for.
		uint32_t gap = slot;
		for (uint32_t next = (slot + 1) & (BLOCKS - 1); blocks[next].address; next = (next + 1) & (BLOCKS - 1)) {
			uint32_t home = slot_of(blocks[next].address);
			if (((next - home) & (BLOCKS - 1)) >= ((next - gap) & (BLOCKS - 1))) {
				blocks[gap] = blocks[next];
				gap = next;
			}
		}
		blocks[gap].address = 0;
	}
	__malloc_unlock(_REENT);
}

void *__wrap_malloc(size_t size)
{
	uint32_t frames[FRAMES];
	void *block = __real_malloc(size);
	walk(frames);
	add(block, size, frames);
	return block;
}

void *__wrap_calloc(size_t count, size_t size)
{
	uint32_t frames[FRAMES];
	void *block = __real_calloc(count, size);
	walk(frames);
	add(block, count * size, frames);
	return block;
}

void *__wrap_realloc(void *old, size_t size)
{
	uint32_t frames[FRAMES];
	// Taken out first: once freed, its address may be another thread's new block.
	remove_block(old);
	void *block = __real_realloc(old, size);
	walk(frames);
	if (block)
		add(block, size, frames);
	else if (size)
		add(old, malloc_usable_size(old), frames);
	return block;
}

void *__wrap_memalign(size_t alignment, size_t size)
{
	uint32_t frames[FRAMES];
	void *block = __real_memalign(alignment, size);
	walk(frames);
	add(block, size, frames);
	return block;
}

void *__wrap_aligned_alloc(size_t alignment, size_t size)
{
	uint32_t frames[FRAMES];
	void *block = __real_aligned_alloc(alignment, size);
	walk(frames);
	add(block, size, frames);
	return block;
}

int __wrap_posix_memalign(void **block, size_t alignment, size_t size)
{
	uint32_t frames[FRAMES];
	int result = __real_posix_memalign(block, alignment, size);
	walk(frames);
	if (!result)
		add(*block, size, frames);
	return result;
}

void __wrap_free(void *block)
{
	remove_block(block);
	__real_free(block);
}

static int by_live_bytes(const void *a, const void *b)
{
	const struct owner *left = a, *right = b;
	return left->live_bytes < right->live_bytes ? 1 : left->live_bytes > right->live_bytes ? -1 : 0;
}

// Writes the owners to path, a line each: live bytes, live blocks, the most bytes it held, blocks and KB ever asked
// for, and the return addresses, the nearest first. Returns how many owners, or -1.
int xsdk_alloc_owners_write(const char *path)
{
	struct owner *copy = __real_malloc(sizeof owners);
	if (!copy)
		return -1;
	__malloc_lock(_REENT);
	memcpy(copy, owners, sizeof owners);
	uint32_t counted = block_count, uncounted = uncounted_blocks;
	__malloc_unlock(_REENT);
	qsort(copy, OWNERS + 1, sizeof copy[0], by_live_bytes);
	FILE *file = fopen(path, "w");
	int count = 0;
	if (file) {
		fprintf(file, "# %u blocks counted, %u not (the table was full)\n", (unsigned)counted, (unsigned)uncounted);
		fprintf(file, "# live bytes, live blocks, peak bytes, blocks ever, KB ever, return addresses\n");
		for (int i = 0; i <= OWNERS; i++) {
			const struct owner *owner = &copy[i];
			if (!owner->blocks)
				continue;
			fprintf(file, "%u %u %u %u %u", (unsigned)owner->live_bytes, (unsigned)owner->live_blocks,
				(unsigned)owner->peak_bytes, (unsigned)owner->blocks, (unsigned)owner->kilobytes);
			for (int frame = 0; frame < FRAMES && owner->frames[frame]; frame++)
				fprintf(file, " %08x", (unsigned)owner->frames[frame]);
			fprintf(file, "\n");
			count++;
		}
		fclose(file);
	}
	__real_free(copy);
	return file ? count : -1;
}
