#!/usr/bin/env python3
"""alloc_owners.py OWNERS MAP [SYMBOLS] [--top N] [--churn]: names who holds the C heap.

OWNERS is game:\\alloc-owners.txt, written by a host linked with ALLOC_OWNERS=1 (tests/alloc_owners.c); MAP is that
link's link_check.map, which says what library each address is from; SYMBOLS, the output of `nm -n` on its ELF, names
the functions. Prints the live bytes by library, then the owners with the most (or, with --churn, those that asked for
the most bytes over the run). An owner's library is that of its first caller that isn't an allocator's wrapper.
"""
import argparse, bisect, collections, re

WRAPPERS = re.compile(r'monoeg_|^g_|mono_mempool|sk_malloc|sk_realloc|sk_calloc|^_Zn[wa]|operator new|SkContainerAllocator|'
                      r'sk_allocate|^hb_malloc|^hb_calloc|^hb_realloc|^ft_alloc|^ft_realloc|^FT_|^ft_mem|CRYPTO_|OPENSSL_|^zng_|^z_|'
                      r'SystemNative_Malloc|SystemNative_Calloc|SystemNative_Realloc|SystemNative_AlignedAlloc|^__wrap_|^xsdk_malloc|strdup|'
                      r'SkArenaAlloc|SkData|SkTDStorage|skia_private.*TArray|^_ZN2sk|std::|^_ZNSt|^_ZNKSt|__gnu_cxx|vkAllocate|v4x_alloc')


def read_map(path):
    spans = []
    row = re.compile(r'\s0x0*(8[0-9a-f]{7})\s+0x([0-9a-f]+)\s+(\S.*)$')
    for line in open(path, errors='replace'):
        m = row.search(line)
        if not m or '(' not in m.group(3) and not m.group(3).endswith('.o'):
            continue
        size = int(m.group(2), 16)
        if size:
            library = re.sub(r'\(.*', '', m.group(3).replace('\\', '/').split('/')[-1])
            spans.append((int(m.group(1), 16), size, library))
    spans.sort()
    return spans


def read_symbols(path):
    symbols = []
    for line in open(path, errors='replace'):
        parts = line.split(None, 2)
        if len(parts) == 3 and parts[1] in 'tTwW':
            symbols.append((int(parts[0], 16), parts[2].strip()))
    symbols.sort()
    return symbols


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('owners'); p.add_argument('map'); p.add_argument('symbols', nargs='?')
    p.add_argument('--top', type=int, default=40); p.add_argument('--churn', action='store_true')
    p.add_argument('--frames', type=int, default=6)
    a = p.parse_args()
    spans = read_map(a.map)
    starts = [s[0] for s in spans]
    symbols = read_symbols(a.symbols) if a.symbols else []
    names = [s[0] for s in symbols]

    def library(address):
        i = bisect.bisect_right(starts, address) - 1
        if i >= 0 and address < spans[i][0] + spans[i][1]:
            return spans[i][2]
        return 'compiled .NET code' if address >= 0x82000000 else '?'

    def name(address):
        i = bisect.bisect_right(names, address) - 1
        if i >= 0 and address - symbols[i][0] < 0x8000 and library(address) != 'compiled .NET code':
            return symbols[i][1]
        return '%08x' % address

    owners = []
    for line in open(a.owners):
        if line.startswith('#'):
            print(line.rstrip()); continue
        f = line.split()
        owners.append((int(f[0]), int(f[1]), int(f[2]), int(f[3]), int(f[4]), [int(x, 16) for x in f[5:]]))
    by_library = collections.Counter(); blocks_by_library = collections.Counter(); churn = collections.Counter()
    described = []
    for live, blocks, peak, ever, kb, frames in owners:
        named = [(name(x), library(x)) for x in frames]
        owner = next((l for n, l in named if not WRAPPERS.search(n) and l not in ('libc.a', 'libg.a', 'libstdc++.a', 'libsupc++.a')),
                     named[0][1] if named else '?')
        by_library[owner] += live; blocks_by_library[owner] += blocks; churn[owner] += kb
        described.append((kb if a.churn else live, live, blocks, peak, ever, kb, owner, named))
    total = sum(by_library.values())
    print('%.1f MB live in %d blocks, from %d owners' % (total / 1e6, sum(blocks_by_library.values()), len(owners)))
    print('\nlive MB   blocks  MB ever  library')
    for l, b in by_library.most_common():
        print('%7.2f %8d %8.1f  %s' % (b / 1e6, blocks_by_library[l], churn[l] / 1024, l))
    print('\nlive MB   blocks  peak MB  blocks ever  MB ever  owner')
    for key, live, blocks, peak, ever, kb, owner, named in sorted(described, key=lambda d: -d[0])[:a.top]:
        print('%7.2f %8d %8.2f %12d %8.1f  %s: %s' % (live / 1e6, blocks, peak / 1e6, ever, kb / 1024, owner,
                                                    ' < '.join(n for n, l in named[:a.frames])))


if __name__ == '__main__':
    main()
