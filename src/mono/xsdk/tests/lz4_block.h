// An LZ4 block decoder for host.c, which unpacks the files of a package in one file with it (the Xbox 360 ADK's
// Adk360SingleFile packs them, msbuild/Adk360.Build/Lz4.cs): written from the block format's description and tuned
// for this processor, 416 MB a second on one thread of a devkit where LZ4's own decoder made 176 and zstd 80
// (FormApp's AOT images, 2026-12-28). Included once; lz4_block_decode is the function.
#ifndef LZ4_BLOCK_H
#define LZ4_BLOCK_H

#include <stddef.h>
#include <stdint.h>
#include <string.h>

enum { CACHE_LINE = 128 };

#define LIKELY(x) __builtin_expect(!!(x), 1)
#define UNLIKELY(x) __builtin_expect(!!(x), 0)

#if defined(__ALTIVEC__) && defined(__BIG_ENDIAN__)
#include <altivec.h>
typedef __vector unsigned char v16;

// Unaligned 16-byte load and store, in the Cell's and Xenon's lvlx, lvrx, stvlx and stvrx: the left part up to the
// next 16-byte boundary, and the right part from it. Neither touches a byte outside [p, p + 16).
//
// Written as assembly, not with altivec.h's vec_lvrx and vec_stvrx, because this GCC (15.3) takes those two for a
// load and a store of the 16 bytes AT their address, when they touch the bytes BEFORE it. So after
//     vec_stvlx(v, 0, p); vec_stvrx(v, 16, p); vec_stvlx(w, 0, p + 16); vec_stvrx(w, 16, p + 16);
// it drops the first vec_stvrx as a store the next one overwrites, and the end of the first 16 bytes is never
// written (seen in this decoder's code, and in a four-line function). The "memory" clobber tells it the truth it
// needs: these read and write memory it can't see.
static inline __attribute__((always_inline)) v16 v16_loadu(const uint8_t *p)
{
	v16 left;
	v16 right;
	__asm__("lvlx %0,0,%2\n\tlvrx %1,%2,%3" : "=&v"(left), "=&v"(right) : "b"(p), "r"(16) : "memory");
	return vec_or(left, right);
}

static inline __attribute__((always_inline)) void v16_storeu(uint8_t *p, v16 v)
{
	__asm__("stvlx %0,0,%1\n\tstvrx %0,%1,%2" : : "v"(v), "b"(p), "r"(16) : "memory");
}

// Aligned: p is a multiple of 16.
static inline __attribute__((always_inline)) v16 v16_load(const uint8_t *p)
{
	return vec_ld(0, p);
}

static inline __attribute__((always_inline)) void v16_store(uint8_t *p, v16 v)
{
	vec_st(v, 0, p);
}

// Byte i of the result is byte index[i] & 15 of v.
static inline __attribute__((always_inline)) v16 v16_shuffle(v16 v, v16 index)
{
	return vec_perm(v, v, index);
}

// Zeroes the 128-byte cache line holding p without reading it from memory first. dcbzl is the form with the "long"
// bit set (the 360's dcbz128); zbench measures what it zeroes before any decoder relies on it.
static inline __attribute__((always_inline)) void line_zero(uint8_t *p)
{
	__asm__ volatile("dcbzl 0,%0" : : "r"(p) : "memory");
}

// Asks for the line holding p; never faults.
static inline __attribute__((always_inline)) void line_fetch(const uint8_t *p)
{
	__asm__ volatile("dcbt 0,%0" : : "r"(p));
}

#else

typedef struct {
	uint8_t b[16];
} v16;

static inline __attribute__((unused)) v16 v16_loadu(const uint8_t *p)
{
	v16 v;
	memcpy(v.b, p, 16);
	return v;
}

static inline __attribute__((unused)) void v16_storeu(uint8_t *p, v16 v)
{
	memcpy(p, v.b, 16);
}

#define v16_load v16_loadu
#define v16_store v16_storeu

static inline __attribute__((unused)) v16 v16_shuffle(v16 v, v16 index)
{
	v16 r;
	for (int i = 0; i < 16; i++)
		r.b[i] = v.b[index.b[i] & 15];
	return r;
}

static inline __attribute__((unused)) void line_zero(uint8_t *p)
{
	memset((uint8_t *)((uintptr_t)p & ~(uintptr_t)(CACHE_LINE - 1)), 0, CACHE_LINE);
}

static inline __attribute__((unused)) void line_fetch(const uint8_t *p)
{
	(void)p;
}

#endif

// Eight bytes as one number, the first byte on top: a plain ld on the console.
static inline __attribute__((always_inline)) uint64_t load64be(const uint8_t *p)
{
	uint64_t v;
	memcpy(&v, p, 8);
#if defined(__BYTE_ORDER__) && __BYTE_ORDER__ == __ORDER_LITTLE_ENDIAN__
	v = __builtin_bswap64(v);
#endif
	return v;
}

static inline __attribute__((always_inline)) void store64be(uint8_t *p, uint64_t v)
{
#if defined(__BYTE_ORDER__) && __BYTE_ORDER__ == __ORDER_LITTLE_ENDIAN__
	v = __builtin_bswap64(v);
#endif
	memcpy(p, &v, 8);
}

static inline __attribute__((always_inline)) void copy8(uint8_t *to, const uint8_t *from)
{
	uint64_t v;
	memcpy(&v, from, 8);
	memcpy(to, &v, 8);
}


// For a match `offset` bytes back, offset under 16. repeat: which of the 16 bytes at the match each of the first 16
// output bytes is (i mod offset). turn: which byte of one 16-byte step each byte of the next is ((i + 16) mod offset).
#define ROW(o, s) \
	{ (0 + s) % o, (1 + s) % o, (2 + s) % o, (3 + s) % o, (4 + s) % o, (5 + s) % o, (6 + s) % o, (7 + s) % o, \
	  (8 + s) % o, (9 + s) % o, (10 + s) % o, (11 + s) % o, (12 + s) % o, (13 + s) % o, (14 + s) % o, (15 + s) % o }
#define ROWS(s) \
	{ { 0 }, ROW(1, s), ROW(2, s), ROW(3, s), ROW(4, s), ROW(5, s), ROW(6, s), ROW(7, s), ROW(8, s), ROW(9, s), \
	  ROW(10, s), ROW(11, s), ROW(12, s), ROW(13, s), ROW(14, s), ROW(15, s) }
static const uint8_t lz4_block_repeat[16][16] __attribute__((aligned(16))) = ROWS(0);
static const uint8_t lz4_block_turn[16][16] __attribute__((aligned(16))) = ROWS(16);

#define LZ_NAME lz4_block_decode
#define LZ_FAST 1
#define LZ_VMX 1
#define LZ_DCBT 1
#define LZ_DCBZ 1
// An LZ4 block decoder, written from the block format's description (lz4_Block_format.md: a token of two 4-bit
// lengths, literals, a 2-byte little-endian offset, lengths of 15 going on in further bytes), included once for each
// variant with:
//
//   LZ_NAME   the function's name
//   LZ_FAST   1: the tuned loop below runs while both streams are far from their ends; 0: the plain loop alone
//   LZ_VMX    1: 16-byte copies through one vector register (lvlx/lvrx, stvlx/stvrx); 0: through two 64-bit registers
//   LZ_DCBT   1: asks for the input a few cache lines ahead of where it reads
//   LZ_DCBZ   1: zeroes each whole output cache line ahead of the write position, so the line isn't read from memory
//
// Returns the bytes written, or 0 for data that isn't a block filling at most out_bytes. It never writes past
// out + out_bytes nor reads past in + in_bytes: chunks decoded by other threads lie right after both.
//
// What the tuned loop does for this CPU (in-order, no store-to-load forwarding, mispredicts cost 23 cycles):
//   - the common sequence, under 15 literals and a match under 19 bytes at a distance of 16 or more, takes one
//     predictable path: 16 literal bytes copied whatever the count, then 16 match bytes;
//   - a match closer than 16 bytes repeats a pattern, and a byte loop there loads what it has just stored, which this
//     CPU pays for with a flush each time. The pattern is built in a register and rotated there instead;
//   - positions and limits live in registers; nothing is stored to memory and read back.

#define LZ_IN_MARGIN 32
#define LZ_OUT_MARGIN 64
#define LZ_PREFETCH_AHEAD 384
#define LZ_ZERO_AHEAD 64

#if LZ_VMX
#define LZ_COPY16(to, from) v16_storeu((to), v16_loadu(from))
#else
#define LZ_COPY16(to, from) \
	do { \
		copy8((to), (from)); \
		copy8((to) + 8, (from) + 8); \
	} while (0)
#endif

#if LZ_DCBZ
// Before bytes up to `end` are written: every line that starts before it is zeroed, if it lies wholly in the output.
// Lines are only ever zeroed ahead of everything written so far, and a match reads behind it.
#define LZ_ZERO_TO(end) \
	do { \
		while (UNLIKELY(zero_at < (uintptr_t)(end))) { \
			if (zero_at < zero_end) \
				line_zero((uint8_t *)zero_at); \
			zero_at += CACHE_LINE; \
		} \
	} while (0)
#else
#define LZ_ZERO_TO(end) ((void)0)
#endif

static size_t LZ_NAME(const uint8_t *in, size_t in_bytes, uint8_t *out, size_t out_bytes)
{
	const uint8_t *ip = in;
	const uint8_t *const in_end = in + in_bytes;
	uint8_t *op = out;
	uint8_t *const out_end = out + out_bytes;

#if LZ_FAST
	if (in_bytes >= LZ_IN_MARGIN && out_bytes >= LZ_OUT_MARGIN) {
		const uint8_t *const in_fast = in_end - LZ_IN_MARGIN;
		uint8_t *const out_fast = out_end - LZ_OUT_MARGIN;
#if LZ_DCBZ
		uintptr_t zero_at = ((uintptr_t)out + CACHE_LINE - 1) & ~(uintptr_t)(CACHE_LINE - 1);
		const uintptr_t zero_end = (uintptr_t)out_end & ~(uintptr_t)(CACHE_LINE - 1);
#endif
#if LZ_DCBT
		const uint8_t *fetch_at = ip;
#endif
		while (ip <= in_fast && op <= out_fast) {
			const uint8_t *const sequence_in = ip;
			uint8_t *const sequence_out = op;
#if LZ_DCBT
			if (UNLIKELY(ip >= fetch_at)) {
				line_fetch(ip + LZ_PREFETCH_AHEAD);
				fetch_at = (const uint8_t *)(((uintptr_t)ip | (CACHE_LINE - 1)) + 1);
			}
#endif
			LZ_ZERO_TO(op + LZ_ZERO_AHEAD);
			const unsigned token = *ip++;
			size_t literals = token >> 4;
			if (LIKELY(literals != 15)) {
				LZ_COPY16(op, ip);
			} else {
				unsigned more;
				do {
					if (UNLIKELY(ip > in_fast))
						goto leave_fast;
					more = *ip++;
					literals += more;
				} while (more == 255);
				if (UNLIKELY(ip > in_fast || literals > (size_t)(in_fast - ip) || literals > (size_t)(out_fast - op)))
					goto leave_fast;
				LZ_ZERO_TO(op + literals + LZ_ZERO_AHEAD);
				size_t done = 0;
				do {
					LZ_COPY16(op + done, ip + done);
					done += 16;
				} while (done < literals);
			}
			op += literals;
			ip += literals;
			const size_t offset = (size_t)ip[0] | (size_t)ip[1] << 8;
			ip += 2;
			// An offset of 0, or one that reaches before the output's start.
			if (UNLIKELY(offset - 1 >= (size_t)(op - out)))
				return 0;
			const uint8_t *const match = op - offset;
			size_t length = token & 15;
			if (LIKELY(length != 15)) {
				length += 4;
				if (LIKELY(offset >= 16)) {
					LZ_COPY16(op, match);
					if (UNLIKELY(length > 16))
						LZ_COPY16(op + 16, match + 16);
					op += length;
					continue;
				}
			} else {
				unsigned more;
				do {
					if (UNLIKELY(ip > in_fast))
						goto leave_fast;
					more = *ip++;
					length += more;
				} while (more == 255);
				length += 4;
				if (UNLIKELY(length > (size_t)(out_fast - op)))
					goto leave_fast;
				LZ_ZERO_TO(op + length + LZ_ZERO_AHEAD);
				if (LIKELY(offset >= 16)) {
					size_t done = 0;
					do {
						LZ_COPY16(op + done, match + done);
						done += 16;
					} while (done < length);
					op += length;
					continue;
				}
			}
			// The match overlaps what it writes: its first `offset` bytes repeat. They are in memory already, so
			// the pattern is loaded once, and every further step is made from the last in registers.
			{
#if LZ_VMX
				v16 pattern = v16_shuffle(v16_loadu(match), v16_load(lz4_block_repeat[offset]));
				const v16 turn = v16_load(lz4_block_turn[offset]);
				size_t done = 0;
				for (;;) {
					v16_storeu(op + done, pattern);
					done += 16;
					if (done >= length)
						break;
					pattern = v16_shuffle(pattern, turn);
				}
#else
				if (offset <= 8) {
					// Eight bytes of the pattern in one register, its first byte on top.
					uint64_t pattern = load64be(match);
					if (offset < 8) {
						const unsigned bits = (unsigned)offset * 8;
						pattern &= ~(uint64_t)0 << (64 - bits);
						pattern |= pattern >> bits;
						if (offset < 4) {
							pattern |= pattern >> (bits * 2);
							if (offset == 1)
								pattern |= pattern >> 32;
						}
					}
					// The next eight bytes start `turn` bytes into the pattern, as 8 - turn is a multiple of offset.
					const unsigned turn = (unsigned)(8 % offset) * 8;
					size_t done = 0;
					if (turn == 0) {
						do {
							store64be(op + done, pattern);
							done += 8;
						} while (done < length);
					} else {
						for (;;) {
							store64be(op + done, pattern);
							done += 8;
							if (done >= length)
								break;
							const uint64_t top = pattern << turn;
							pattern = top | top >> (64 - turn);
						}
					}
				} else {
					// Offsets 9 to 15: sixteen bytes of the pattern in two registers.
					uint64_t high = load64be(match);
					uint64_t low = load64be(match + 8);
					const unsigned keep = (unsigned)(offset - 8) * 8;
					low = (low & ~(uint64_t)0 << (64 - keep)) | high >> keep;
					// The next sixteen start 16 - offset bytes in: 8 to 56 bits.
					const unsigned turn = (unsigned)(16 - offset) * 8;
					size_t done = 0;
					for (;;) {
						store64be(op + done, high);
						store64be(op + done + 8, low);
						done += 16;
						if (done >= length)
							break;
						const uint64_t top_high = high << turn | low >> (64 - turn);
						const uint64_t top_low = low << turn;
						high = top_high;
						low = top_low | top_high >> (64 - turn);
					}
				}
#endif
				op += length;
				continue;
			}
		leave_fast:
			// Near an end, or a length too long to copy carelessly: the plain loop takes the sequence from its start.
			ip = sequence_in;
			op = sequence_out;
			break;
		}
	}
#endif

	// The plain loop: every length checked against both ends before a byte moves.
	for (;;) {
		if (ip >= in_end)
			return 0;
		const unsigned token = *ip++;
		size_t literals = token >> 4;
		if (literals == 15) {
			unsigned more;
			do {
				if (ip >= in_end)
					return 0;
				more = *ip++;
				literals += more;
			} while (more == 255);
		}
		if (literals > (size_t)(in_end - ip) || literals > (size_t)(out_end - op))
			return 0;
		if (literals + 8 <= (size_t)(in_end - ip) && literals + 8 <= (size_t)(out_end - op)) {
			for (size_t done = 0; done < literals; done += 8)
				copy8(op + done, ip + done);
		} else
			memcpy(op, ip, literals);
		op += literals;
		ip += literals;
		// The last sequence is literals alone.
		if (ip == in_end)
			return (size_t)(op - out);
		if (in_end - ip < 2)
			return 0;
		const size_t offset = (size_t)ip[0] | (size_t)ip[1] << 8;
		ip += 2;
		if (offset == 0 || offset > (size_t)(op - out))
			return 0;
		size_t length = token & 15;
		if (length == 15) {
			unsigned more;
			do {
				if (ip >= in_end)
					return 0;
				more = *ip++;
				length += more;
			} while (more == 255);
		}
		length += 4;
		if (length > (size_t)(out_end - op))
			return 0;
		const uint8_t *const match = op - offset;
		if (offset >= 8 && length + 8 <= (size_t)(out_end - op)) {
			for (size_t done = 0; done < length; done += 8)
				copy8(op + done, match + done);
		} else {
			for (size_t done = 0; done < length; done++)
				op[done] = match[done];
		}
		op += length;
	}
}

#undef LZ_IN_MARGIN
#undef LZ_OUT_MARGIN
#undef LZ_PREFETCH_AHEAD
#undef LZ_ZERO_AHEAD
#undef LZ_COPY16
#undef LZ_ZERO_TO
#undef LZ_NAME
#undef LZ_FAST
#undef LZ_VMX
#undef LZ_DCBT
#undef LZ_DCBZ

#endif
