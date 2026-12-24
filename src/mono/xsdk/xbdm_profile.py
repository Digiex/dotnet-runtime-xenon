"""A sampling profiler for a title running on a devkit, through XBDM (the devkit's debug monitor, port 730).

    python xbdm_profile.py sample HOST samples.json [--seconds 20] [--after 0] [--threads NAME,NAME] [--stacks]
                              [--refresh] [--skip PREFIX,PREFIX]
    python xbdm_profile.py report samples.json --elf title.elf [--map jit.map] [--top 40] [--thread NAME]
                              [--since S] [--until S]

sample: waits --after seconds, then for --seconds takes turns over the title's threads (those named in --threads, or
all): XBDM suspends one, reads its context (Iar, the instruction address, and Lr, the return address) and resumes it.
Each sample is one thread stopped for one round trip, a millisecond or two; a thread waiting in the kernel shows up
in the kernel (addresses from 0x80000000 to 0x82000000). Thread names come from the title's memory, as XBDM's
threadinfo points at them: xsdk's pthread_setname_np and .NET's Thread.Name set them.

--refresh lists the title's threads again each second, for a title's start (whose threads come as it goes, and
which a launch's dropped connection means sampling begins before); each sample then keeps its second since the
sampling began, and report's --since and --until take a window of them. --skip leaves out threads whose names start
with one of the prefixes (XAM, Audio for the system's).

--stacks also walks each sample's stack by its back chain (word 0 of a frame is the caller's frame, and the caller's
frame's word 1 the return address saved there, in the SysV PowerPC frames both GCC and Mono's JIT lay out), from the
thread's r1 through the kernel's frames into the title's, up to --depth frames (24 by default; a layout pass of a
UI goes hundreds deep, and reaching its top costs a round trip a 4 KB of stack); the report then adds each function's
inclusive share: the samples it was anywhere on the stack in.

report: names each address. Code in the title's image from the linked ELF's symbols (powerpc-xsdk-elf-nm, run in
WSL); JIT-compiled code from the map host.c writes with "env:XSDK_JIT_MAP=<path>" in app.txt (fetch it from the
console after the run). Prints, per thread, the functions most samples stopped in, and the callers (by Lr) of the
top few.
"""

import argparse
import bisect
import collections
import json
import re
import socket
import struct
import subprocess
import sys
import time


class Xbdm:
    def __init__(self, host, timeout=10):
        self.sock = socket.create_connection((host, 730), timeout=timeout)
        self.file = self.sock.makefile('rb')
        self.expect(self.line(), '201')

    def line(self):
        data = self.file.readline()
        if not data:
            raise IOError('XBDM closed the connection')
        return data.decode('latin-1').rstrip('\r\n')

    @staticmethod
    def expect(response, *codes):
        if response[:3] not in codes:
            raise IOError('XBDM: ' + response)
        return response

    def command(self, text, *codes):
        self.sock.sendall((text + '\r\n').encode('latin-1'))
        return self.expect(self.line(), *(codes or ('200',)))

    def multiline(self, text):
        self.command(text, '202')
        lines = []
        while True:
            line = self.line()
            if line == '.':
                return lines
            lines.append(line)

    def memory(self, address, length):
        """length bytes at address ('??' for unreadable bytes, as XBDM's getmem gives them, become 0)."""
        hexes = ''.join(self.multiline('getmem addr=0x%x length=0x%x' % (address, length)))
        return bytes(int(hexes[i:i + 2], 16) if hexes[i:i + 2] != '??' else 0 for i in range(0, len(hexes), 2))


def fields(line):
    return dict(re.findall(r'(\w+)=(\S+)', line))


STACK_SCAN = 0x800
DEEP_SCAN = 0x2000


def kernel(address):
    return 0x80000000 <= address < 0x82000000


def interrupted(stack):
    """(Iar, Lr) of the title code a suspended thread stopped in.

    XBDM's getcontext of a suspended thread gives the kernel's side: every thread reads back the dispatcher's wait
    (Iar 0x8009adbc on kernel 17559). Titles run in supervisor mode on one stack, so the state the thread was in
    when the kernel took it (an interrupt, or a kernel call the title made) is saved on that stack, just above r1,
    as [.., Lr, Iar, Cr, Msr]. The Msr has EE, ME, IR and DR set and PR clear (0x9030, with FP 0x2000 and VMX
    0x02000000); the first such frame whose Iar is outside the kernel is the title's. (0, 0) when none is found."""
    words = struct.unpack('>%dI' % (len(stack) // 4), stack)
    for i in range(3, len(words)):
        msr = words[i]
        if msr & 0xfdffdfff == 0x9030 and words[i - 2] and not kernel(words[i - 2]) and words[i - 2] & 3 == 0:
            return words[i - 2], words[i - 3]
    return 0, 0


MAX_FRAMES = 24


def walk(x, r1, stack, depth=MAX_FRAMES):
    """Return addresses of the title code on the stack, innermost first, by the back chain from r1, up to depth of
    them. stack holds the bytes from r1 on; the rest is read from the console a 4 KB block at a time."""
    blocks = {}

    def word(address):
        offset = address - r1
        if 0 <= offset <= len(stack) - 4:
            return struct.unpack('>I', stack[offset:offset + 4])[0]
        block = address & ~0xfff
        if block not in blocks:
            blocks[block] = x.memory(block, 0x1000)
        return struct.unpack('>I', blocks[block][address - block:address - block + 4])[0]
    returns = []
    sp = r1
    for _ in range(depth + 16):  # the kernel's frames come first
        try:
            caller = word(sp)
            if caller <= sp or caller - sp > 0x10000:
                break
            ret = word(caller + 4)
        except (IOError, struct.error):
            break
        if ret >= 0x82000000 and ret & 3 == 0:
            returns.append(ret)
            if len(returns) >= depth:
                break
        sp = caller
    return returns


def threads(x):
    """{thread id: name} for the running title's threads."""
    named = {}
    for tid in (t.strip() for t in x.multiline('threads')):
        info = fields(' '.join(x.multiline('threadinfo thread=%s' % tid)))
        name = ''
        length = int(info.get('namelen', '0'), 16)
        if length:
            try:
                name = x.memory(int(info['nameaddr'], 16), length).split(b'\0')[0].decode('latin-1')
            except (IOError, ValueError):
                pass
        named[tid] = name or 'thread %s' % tid
    return named


def sample(args):
    if args.after:
        time.sleep(args.after)  # before connecting: a title launch drops XBDM's connections
    x = Xbdm(args.host)
    wanted = set(args.threads.split(',')) if args.threads else None
    skip = tuple(args.skip.split(',')) if args.skip else ()

    def pick(named):
        return [t for t, n in named.items() if (wanted is None or n in wanted) and not (skip and n.startswith(skip))]
    named = threads(x)
    targets = pick(named)
    if not targets and not args.refresh:
        sys.exit('no threads named %s among %s' % (args.threads, sorted(named.values())))
    print('sampling %s' % ', '.join('%s (%s)' % (named[t], t) for t in targets))
    samples = []
    start = time.time()
    end = start + args.seconds
    listed = start
    while time.time() < end:
        if args.interval and samples:
            # A sample holds its thread for the round trip: taken back to back they slow a title several times over.
            time.sleep(args.interval)
        if args.refresh and time.time() - listed >= 1:
            # Threads made since: a title's start makes its threads as it goes.
            listed = time.time()
            try:
                named.update(threads(x))
            except IOError as e:
                # The title ended (or XBDM went with it): keep what was sampled.
                print('stopped early: %s' % e)
                break
            targets = pick(named)
        if not targets:
            time.sleep(0.05)
            continue
        at = time.time() - start
        for tid in targets:
            try:
                x.command('suspend thread=%s' % tid)
                try:
                    context = fields(' '.join(x.multiline('getcontext thread=%s control int' % tid)))
                    r1 = int(context['Gpr1'].replace('0q', ''), 16) & 0xffffffff
                    stack = x.memory(r1, STACK_SCAN)
                    iar, lr = interrupted(stack)
                    if not iar:  # a wait in the kernel goes deeper than an interrupt
                        stack += x.memory(r1 + STACK_SCAN, DEEP_SCAN - STACK_SCAN)
                        iar, lr = interrupted(stack)
                    returns = walk(x, r1, stack, args.depth) if args.stacks and iar and not kernel(iar) else []
                finally:
                    x.command('resume thread=%s' % tid)
            except IOError as e:
                if 'XBDM closed' in str(e):
                    print('stopped early: %s' % e)
                    end = 0
                    break
                continue  # the thread ended
            samples.append([named[tid], iar, lr] + ([returns] if args.stacks or args.refresh else []) + ([round(at, 2)] if args.refresh else []))
    per = collections.Counter(s[0] for s in samples)
    print('%d samples in %.0f s: %s' % (len(samples), args.seconds, dict(per)))
    with open(args.out, 'w') as f:
        json.dump({'threads': named, 'samples': samples}, f)


class Symbols:
    def __init__(self, elf, jit_map):
        entries = []
        if elf:
            wsl = elf.replace('\\', '/')
            if re.match(r'^[A-Za-z]:/', wsl):
                wsl = '/mnt/%s/%s' % (wsl[0].lower(), wsl[3:])
            out = subprocess.run(['wsl', '-d', 'Ubuntu-24.04', '--', 'bash', '-lc',
                                  '~/xsdk-gcc/bin/powerpc-xsdk-elf-nm -C -S --defined-only "%s"' % wsl],
                                 capture_output=True, text=True, check=True).stdout
            for line in out.splitlines():
                m = re.match(r'([0-9a-f]+) ([0-9a-f]+) [tTwW] (.*)', line)
                if m:
                    entries.append((int(m.group(1), 16), int(m.group(2), 16), m.group(3)))
        if jit_map:
            for line in open(jit_map, encoding='utf-8', errors='replace'):
                parts = line.rstrip('\n').split(' ', 2)
                if len(parts) == 3:
                    entries.append((int(parts[0], 16), int(parts[1], 16), '[managed] ' + parts[2]))
        # The JIT's code buffers ("[code N]", by MonoProfilerCodeBufferType) hold the methods it names, so a buffer
        # names an address only where no method does.
        self.tables = []
        for wanted in (False, True):
            table = sorted(e for e in entries if e[2].startswith('[managed] [code') == wanted)
            self.tables.append(([e[0] for e in table], [e[0] + e[1] for e in table], [e[2] for e in table]))

    def name(self, address):
        if 0x80000000 <= address < 0x82000000:
            return '[kernel]'
        for starts, ends, names in self.tables:
            i = bisect.bisect_right(starts, address) - 1
            if i >= 0 and address < ends[i]:
                return names[i]
        return '[0x%08x]' % (address & ~0xfff)


def report(args):
    data = json.load(open(args.samples))
    symbols = Symbols(args.elf, args.map)
    by_thread = collections.defaultdict(list)
    stacks = collections.defaultdict(list)
    for sample_ in data['samples']:
        name, iar, lr = sample_[:3]
        # With --refresh each sample has its second since the start: --since and --until take a window of it.
        at = sample_[4] if len(sample_) > 4 else 0
        if (args.since is not None and at < args.since) or (args.until is not None and at >= args.until):
            continue
        by_thread[name].append((iar, lr))
        stacks[name].append([iar] + (sample_[3] if len(sample_) > 3 else []))
    for name, samples in sorted(by_thread.items(), key=lambda kv: -len(kv[1])):
        if args.thread and name != args.thread:
            continue
        counts = collections.Counter(symbols.name(iar) for iar, _ in samples)
        callers = collections.defaultdict(collections.Counter)
        for iar, lr in samples:
            callers[symbols.name(iar)][symbols.name(lr)] += 1
        print('\n== %s: %d samples' % (name, len(samples)))
        for function, n in counts.most_common(args.top):
            print('%6.1f%%  %s' % (100.0 * n / len(samples), function))
        print('  callers (by Lr) of the top 5:')
        for function, _ in counts.most_common(5):
            top = ', '.join('%s %d' % (c, n) for c, n in callers[function].most_common(3))
            print('    %s <- %s' % (function[:60], top))
        walked = [st for st in stacks[name] if len(st) > 1]
        if walked:
            inclusive = collections.Counter()
            for st in walked:
                inclusive.update(set(symbols.name(a) for a in st))
            print('  inclusive (on the stack in %d samples with stacks):' % len(walked))
            for function, n in inclusive.most_common(args.top):
                print('%6.1f%%  %s' % (100.0 * n / len(walked), function))


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    sub = p.add_subparsers(dest='mode', required=True)
    s = sub.add_parser('sample')
    s.add_argument('host')
    s.add_argument('out')
    s.add_argument('--seconds', type=float, default=20)
    s.add_argument('--after', type=float, default=0)
    s.add_argument('--threads')
    s.add_argument('--stacks', action='store_true')
    s.add_argument('--refresh', action='store_true')
    s.add_argument('--depth', type=int, default=MAX_FRAMES)
    s.add_argument('--skip')
    s.add_argument('--interval', type=float, default=0, help='seconds to wait between samples, so the title keeps its speed')
    r = sub.add_parser('report')
    r.add_argument('samples')
    r.add_argument('--elf')
    r.add_argument('--map')
    r.add_argument('--top', type=int, default=40)
    r.add_argument('--thread')
    r.add_argument('--since', type=float)
    r.add_argument('--until', type=float)
    args = p.parse_args()
    sample(args) if args.mode == 'sample' else report(args)


if __name__ == '__main__':
    main()
