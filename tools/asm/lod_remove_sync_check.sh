#!/bin/bash
# Checks UnityLodLoopV2Patch's RemoveLODGroup bitset-sync cave:
# 1. lod_remove_sync.s assembles with 0 relocations to an exact routine delimited by
#    lod_remove_sync_end, with all trailing COFF padding bytes == 0x90.
# 2. RemoveOriginal (5B) matches UnityPlayer.dll at RVA 0x4FD7A0; RemoveRoutine,
#    RemoveBackSlot, RemoveCellSlot, RVAs, and consistent line endings in
#    UnityLodLoopV2Patch.cs match byte-for-byte.
# 3. Disassembly ISA audit: pure baseline x86-64 (zero AVX/SSE4/BMI/VEX instructions).
# 4. CFG safety audit on UnityPlayer.dll!LODGroupManager::RemoveLODGroup (0x4FD550..0x4FD7CE):
#    exact instruction boundaries [0x4FD7A0, 0x4FD7A5), 0 interior jump targets.
# 5. Native x64 execution harness tests every swap-remove scenario:
#    - forced lastSlot -> unforced removedSlot (bit moves & lastSlot clears)
#    - unforced lastSlot -> forced removedSlot (removedSlot clears & lastSlot stays 0)
#    - forced lastSlot -> forced removedSlot (removedSlot stays 1 & lastSlot clears)
#    - unforced lastSlot -> unforced removedSlot (no-op, neighbors intact)
#    - removedSlot == lastSlot (bit clears cleanly)
#    - lastSlot >= bitCapacity while removedSlot < bitCapacity (removedSlot clears, no OOB)
#    - both >= bitCapacity (no OOB)
#    - bitCapacity == 0 / bitsPtr == NULL / ctrl == NULL (safe no-op)
#    - Wave A1 multi-manager guard: secondary LODGroupManager (rdi != *globalMgrSlot),
#      globalMgrSlot == NULL, and *globalMgrSlot == NULL must leave bitset 100% untouched
#    - adjacent bits within the same byte & neighboring bytes untouched
#    - byte/word/chunk boundaries (0, 1, 7, 8, 31, 32, 63, 64, 255, 256, cap-1, cap)
#    - full callee-saved GPR + xmm6..xmm15 + rsp + [rsp+0x70] rbx reload verification.
# usage: lod_remove_sync_check.sh [path to UnityPlayer.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/rs.o" "$here/lod_remove_sync.s"
relocs=$(objdump -r "$t/rs.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: lod_remove_sync.s produced relocations"; objdump -r "$t/rs.o"; exit 1; }
objcopy -O binary -j .text "$t/rs.o" "$t/rs.bin"
nm "$t/rs.o" > "$t/rs.nm"
objdump -d -M intel "$t/rs.o" > "$t/rs.dis"

"$py" - "$here/../../Client/NativePatches/UnityLodLoopV2Patch.cs" "$dll" "$t/rs.bin" "$t/rs.nm" "$t/rs.dis" "$t/fn.bin" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs_path, dll_path, bin_path, nm_path, dis_path, fn_out, out_h = sys.argv[1:]

syms = {}
for line in open(nm_path, encoding='utf-8'):
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

start = syms['lod_remove_sync']
end = syms['lod_remove_sync_end']
back_slot = syms['lod_remove_sync_back_slot'] - start
cell_slot = syms['lod_remove_sync_cell_slot'] - start
global_mgr_slot = syms['lod_remove_sync_global_mgr_slot'] - start
assert start == 0, f'unexpected start {start}'
assert back_slot % 8 == 0 and cell_slot % 8 == 0 and global_mgr_slot % 8 == 0

raw = open(bin_path, 'rb').read()
assert len(raw) >= end
assert all(b == 0x90 for b in raw[end:]), f'non-NOP trailing COFF padding: {raw[end:].hex(" ")}'
asm = raw[start:end]

# Baseline x86-64 ISA audit
insns = []
for ln in open(dis_path, encoding='utf-8'):
    m = re.match(r'^\s*([0-9a-f]+):\s+((?:[0-9a-f]{2} )+)\s*(\S+)(?:\s+(.*))?$', ln)
    if m:
        addr = int(m.group(1), 16)
        if addr < back_slot:
            insns.append((addr, m.group(2).strip().split(), m.group(3), (m.group(4) or '').strip()))

assert len(insns) >= 20
for a, hb, mn, ops in insns:
    assert not mn.startswith('v'), f'VEX/AVX mnemonic at {hex(a)}: {mn} {ops}'
    assert hb[0] not in ('c4', 'c5', '62'), f'VEX/EVEX prefix at {hex(a)}: {hb}'
    hj = ' '.join(hb)
    assert '0f 38' not in hj and '0f 3a' not in hj, f'non-baseline opcode at {hex(a)}: {hj}'

cs_raw = open(cs_path, 'rb').read()
crlf_cnt = cs_raw.count(b'\r\n')
bare_lf = cs_raw.count(b'\n') - crlf_cnt
assert (crlf_cnt == 0 and bare_lf > 0) or (crlf_cnt > 0 and bare_lf == 0), 'UnityLodLoopV2Patch.cs has mixed line endings'
src = cs_raw.decode('utf-8')

def parse_const(name):
    m = re.search(rf'const\s+(?:long|int)\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f'missing const {name} in UnityLodLoopV2Patch.cs'
    return int(m.group(1), 16)

assert parse_const('GlobalMgrRva')        == 0x1CF96A0
assert parse_const('RemoveTargetRva')     == 0x4FD7A0
assert parse_const('RemoveBackRva')       == 0x4FD7A5
assert parse_const('RemoveBackSlot')      == back_slot
assert parse_const('RemoveCellSlot')      == cell_slot
assert parse_const('RemoveGlobalMgrSlot') == global_mgr_slot

def parse_byte_array(name):
    m = re.search(rf'{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing {name} in UnityLodLoopV2Patch.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

orig_cs = parse_byte_array('RemoveOriginal')
routine_cs = parse_byte_array('RemoveRoutine')
assert len(orig_cs) == 5, f'expected 5B RemoveOriginal, got {len(orig_cs)}'
assert routine_cs == asm, f'RemoveRoutine mismatch (cs={len(routine_cs)}B, asm={len(asm)}B)'

# Verify DLL bytes at RVA 0x4FD7A0 and dump RemoveLODGroup (0x4FD550..0x4FD7CE) for CFG audit
d = open(dll_path, 'rb').read()
e = struct.unpack_from('<I', d, 0x3C)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
secs = [struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8) for s in range(n)]

def read_rva(rva, ln):
    for vs, va, rs, rp in secs:
        if va <= rva < va + vs:
            off = rva - va + rp
            return d[off:off+ln]
    raise RuntimeError(f'RVA {hex(rva)} not found')

dll_orig = read_rva(0x4FD7A0, 5)
assert orig_cs == dll_orig, f'RemoveOriginal mismatch vs DLL:\n  cs:  {orig_cs.hex(" ")}\n  dll: {dll_orig.hex(" ")}'
open(fn_out, 'wb').write(read_rva(0x4FD550, 0x4FD7CE - 0x4FD550))

with open(out_h, 'w', encoding='utf-8') as f:
    f.write(f'static const unsigned char remove_routine[{len(asm)}] = {{{",".join(str(b) for b in asm)}}};\n')
    f.write(f'#define REMOVE_BACK_SLOT 0x{back_slot:X}\n')
    f.write(f'#define REMOVE_CELL_SLOT 0x{cell_slot:X}\n')
    f.write(f'#define REMOVE_GLOBAL_MGR_SLOT 0x{global_mgr_slot:X}\n')

print(f'bytes OK: RemoveOriginal (5B @ 0x4FD7A0) matches DLL; RemoveRoutine ({len(asm)}B, {len(insns)} baseline insns) matches lod_remove_sync.s & UnityLodLoopV2Patch.cs')
EOF

objdump -D -b binary -m i386:x86-64 -M intel --adjust-vma=0x4FD550 "$t/fn.bin" > "$t/fn.dis"
"$py" - "$t/fn.dis" <<'EOF'
import re, sys

insns = []
for ln in open(sys.argv[1], encoding='utf-8'):
    m = re.match(r'^\s*([0-9a-f]+):\s+([0-9a-f ]+?)\t(\S+)(?:\s+(.*))?$', ln)
    if m:
        insns.append((int(m.group(1), 16), m.group(3), m.group(4) or ''))

addrs = {a for a, _, _ in insns}
lo, hi = 0x4FD7A0, 0x4FD7A5
assert lo in addrs and hi in addrs, f'non-instruction boundary [{hex(lo)}, {hex(hi)})'

for a, mnem, ops in insns:
    if mnem.startswith('j') or mnem == 'call':
        tm = re.search(r'0x([0-9a-f]+)', ops)
        if tm:
            tgt = int(tm.group(1), 16)
            assert not (lo < tgt < hi), f'branch from {hex(a)} targets strictly inside ({hex(lo)}, {hex(hi)}) at {hex(tgt)}'

print('cfg-safety OK [RemoveLODGroup]: exact boundaries [0x4FD7A0, 0x4FD7A5), 0 interior jumps')
EOF

cat > "$t/harness.S" <<'EOF'
.intel_syntax noprefix
.text

# void run_remove_sync(void *cave, void *mgr, uint64_t removedSlot, uint64_t saved_rbx_val, uint64_t *regs_out)
# Win64 ABI: rcx=cave, rdx=mgr, r8=removedSlot, r9=saved_rbx_val, [rsp+0x28]=regs_out
# Simulates UnityPlayer!RemoveLODGroup frame at 0x4FD7A0:
#   rdi = mgr, r15 = removedSlot, [rsp+0x70] = saved_rbx_val
.globl run_remove_sync, remove_sync_back
run_remove_sync:
    mov rax, [rsp + 0x28]       # regs_out
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    # 8 pushes (64B) + ret (8B) => rsp % 16 == 8; sub 0x168 => rsp % 16 == 0
    sub rsp, 0x168
    movdqu [rsp + 0x0a0], xmm6;  movdqu [rsp + 0x0b0], xmm7
    movdqu [rsp + 0x0c0], xmm8;  movdqu [rsp + 0x0d0], xmm9
    movdqu [rsp + 0x0e0], xmm10; movdqu [rsp + 0x0f0], xmm11
    movdqu [rsp + 0x100], xmm12; movdqu [rsp + 0x110], xmm13
    movdqu [rsp + 0x120], xmm14; movdqu [rsp + 0x130], xmm15
    mov [rsp + 0x140], rax      # regs_out
    mov [rsp + 0x148], rsp      # expected rsp
    mov [rsp + 0x070], r9       # Unity's saved rbx slot at [rsp+0x70]

    # Seed callee-saved GPRs and xmm6..xmm15 with distinct sentinels
    mov rdi, rdx                # mgr
    mov r15, r8                 # removedSlot
    mov rbx, 0x1111222233334444 # must be overwritten with [rsp+0x70]
    mov rbp, 0x2222333344445555
    mov rsi, 0x3333444455556666
    mov r12, 0x4444555566667777
    mov r13, 0x5555666677778888
    mov r14, 0x6666777788889999

    mov r10, 0x0A0B0C0D0E0F1011
    mov r11, 0x2122232425262728
    movq xmm2, r11
    movq xmm6,  r10; punpcklqdq xmm6,  xmm2; inc r10
    movq xmm7,  r10; punpcklqdq xmm7,  xmm2; inc r10
    movq xmm8,  r10; punpcklqdq xmm8,  xmm2; inc r10
    movq xmm9,  r10; punpcklqdq xmm9,  xmm2; inc r10
    movq xmm10, r10; punpcklqdq xmm10, xmm2; inc r10
    movq xmm11, r10; punpcklqdq xmm11, xmm2; inc r10
    movq xmm12, r10; punpcklqdq xmm12, xmm2; inc r10
    movq xmm13, r10; punpcklqdq xmm13, xmm2; inc r10
    movq xmm14, r10; punpcklqdq xmm14, xmm2; inc r10
    movq xmm15, r10; punpcklqdq xmm15, xmm2

    # Poison volatile regs
    mov rax, rcx                # cave
    mov rcx, 0xBAD0C0DE00000001
    mov rdx, 0xBAD0C0DE00000002
    mov r8,  0xBAD0C0DE00000008
    mov r9,  0xBAD0C0DE00000009
    mov r10, 0xBAD0C0DE0000000A
    mov r11, 0xBAD0C0DE0000000B

    jmp rax

remove_sync_back:
    mov r10, [rsp + 0x140]      # regs_out
    mov [r10 + 0x00], rbx
    mov [r10 + 0x08], rbp
    mov [r10 + 0x10], rsi
    mov [r10 + 0x18], rdi
    mov [r10 + 0x20], r12
    mov [r10 + 0x28], r13
    mov [r10 + 0x30], r14
    mov [r10 + 0x38], r15
    mov r11, [rsp + 0x148]
    sub r11, rsp
    mov [r10 + 0x40], r11
    movdqu [r10 + 0x48], xmm6;  movdqu [r10 + 0x58], xmm7
    movdqu [r10 + 0x68], xmm8;  movdqu [r10 + 0x78], xmm9
    movdqu [r10 + 0x88], xmm10; movdqu [r10 + 0x98], xmm11
    movdqu [r10 + 0xA8], xmm12; movdqu [r10 + 0xB8], xmm13
    movdqu [r10 + 0xC8], xmm14; movdqu [r10 + 0xD8], xmm15

    movdqu xmm6,  [rsp + 0x0a0]; movdqu xmm7,  [rsp + 0x0b0]
    movdqu xmm8,  [rsp + 0x0c0]; movdqu xmm9,  [rsp + 0x0d0]
    movdqu xmm10, [rsp + 0x0e0]; movdqu xmm11, [rsp + 0x0f0]
    movdqu xmm12, [rsp + 0x100]; movdqu xmm13, [rsp + 0x110]
    movdqu xmm14, [rsp + 0x120]; movdqu xmm15, [rsp + 0x130]
    add rsp, 0x168
    pop r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret
EOF

cat > "$t/run.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

struct FakeLodManager {
    uint8_t pad[0x18];
    uint64_t count; /* +0x18 (post-decrement == lastSlot) */
};

struct BitsetControl {
    uint32_t passCounter;
    uint32_t bitCapacity;
    uint8_t *bitsPtr;
};

extern void run_remove_sync(void *cave, void *mgr, uint64_t removedSlot, uint64_t saved_rbx_val, uint64_t *regs_out);
extern char remove_sync_back[];

static void *alloc_cave(struct BitsetControl *ctrl, void **global_mgr_slot)
{
    uint8_t *mem = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!mem) { fprintf(stderr, "VirtualAlloc failed\n"); exit(1); }
    memcpy(mem, remove_routine, sizeof(remove_routine));
    *(uint64_t *)(mem + REMOVE_BACK_SLOT) = (uint64_t)(uintptr_t)remove_sync_back;
    *(uint64_t *)(mem + REMOVE_CELL_SLOT) = (uint64_t)(uintptr_t)ctrl;
    *(uint64_t *)(mem + REMOVE_GLOBAL_MGR_SLOT) = (uint64_t)(uintptr_t)global_mgr_slot;
    DWORD oldp;
    VirtualProtect(mem, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), mem, 4096);
    return mem;
}

static int get_bit(const uint8_t *b, uint64_t idx) { return (b[idx >> 3] >> (idx & 7)) & 1; }
static void set_bit(uint8_t *b, uint64_t idx) { b[idx >> 3] |= (uint8_t)(1u << (idx & 7)); }
static void clear_bit(uint8_t *b, uint64_t idx) { b[idx >> 3] &= (uint8_t)~(1u << (idx & 7)); }

static void verify_regs(const char *tag, const uint64_t regs[29], void *mgr, uint64_t removed, uint64_t want_rbx)
{
    if (regs[0] != want_rbx) { fprintf(stderr, "FAIL [%s]: rbx=%#llx want %#llx\n", tag, (unsigned long long)regs[0], (unsigned long long)want_rbx); exit(1); }
    if (regs[1] != 0x2222333344445555ULL) { fprintf(stderr, "FAIL [%s]: rbp clobbered\n", tag); exit(1); }
    if (regs[2] != 0x3333444455556666ULL) { fprintf(stderr, "FAIL [%s]: rsi clobbered\n", tag); exit(1); }
    if (regs[3] != (uint64_t)(uintptr_t)mgr) { fprintf(stderr, "FAIL [%s]: rdi clobbered\n", tag); exit(1); }
    if (regs[4] != 0x4444555566667777ULL) { fprintf(stderr, "FAIL [%s]: r12 clobbered\n", tag); exit(1); }
    if (regs[5] != 0x5555666677778888ULL) { fprintf(stderr, "FAIL [%s]: r13 clobbered\n", tag); exit(1); }
    if (regs[6] != 0x6666777788889999ULL) { fprintf(stderr, "FAIL [%s]: r14 clobbered\n", tag); exit(1); }
    if (regs[7] != removed) { fprintf(stderr, "FAIL [%s]: r15 clobbered\n", tag); exit(1); }
    if (regs[8] != 0) { fprintf(stderr, "FAIL [%s]: rsp delta=%lld\n", tag, (long long)regs[8]); exit(1); }
    uint64_t lo = 0x0A0B0C0D0E0F1011ULL;
    const uint64_t hi = 0x2122232425262728ULL;
    for (int i = 0; i < 10; i++) {
        if (regs[9 + i * 2] != lo || regs[10 + i * 2] != hi) {
            fprintf(stderr, "FAIL [%s]: xmm%d clobbered\n", tag, 6 + i);
            exit(1);
        }
        lo++;
    }
}

static void run_case(const char *tag, uint32_t cap, uint64_t removed, uint64_t last_slot, uint32_t seed)
{
    size_t byte_len = cap ? (cap >> 3) : 64;
    uint8_t *got = (uint8_t *)calloc(1, byte_len + 16);
    uint8_t *want = (uint8_t *)calloc(1, byte_len + 16);
    uint32_t s = seed;
    for (size_t i = 0; i < byte_len; i++) {
        s = s * 1664525u + 1013904223u;
        got[i] = want[i] = (uint8_t)(s >> 24);
    }
    /* Guard bytes after bitset must never be touched */
    memset(got + byte_len, 0xA5, 16);
    memset(want + byte_len, 0xA5, 16);

    /* Oracle */
    if (cap > 0) {
        int src = 0;
        if (last_slot < cap) {
            src = get_bit(want, last_slot);
            clear_bit(want, last_slot);
        }
        if (removed < last_slot && removed < cap) {
            if (src) set_bit(want, removed);
            else clear_bit(want, removed);
        }
    }

    struct FakeLodManager mgr;
    memset(&mgr, 0, sizeof(mgr));
    mgr.count = last_slot;
    void *global_mgr = &mgr;

    struct BitsetControl ctrl = { 42, cap, cap ? got : NULL };
    void *cave = alloc_cave(&ctrl, &global_mgr);

    uint64_t regs[29];
    uint64_t want_rbx = 0xCAFEBABE12345678ULL ^ seed;
    run_remove_sync(cave, &mgr, removed, want_rbx, regs);
    verify_regs(tag, regs, &mgr, removed, want_rbx);

    if (memcmp(got, want, byte_len + 16) != 0) {
        fprintf(stderr, "FAIL [%s]: bitset mismatch (cap=%u removed=%llu last=%llu)\n",
                tag, cap, (unsigned long long)removed, (unsigned long long)last_slot);
        exit(1);
    }

    VirtualFree(cave, 0, MEM_RELEASE);
    free(got);
    free(want);
}

int main(void)
{
    /* Exhaustive 4 combinations of (removedBit, lastBit) across bit offsets 0..7 and bytes */
    const uint64_t pairs[][2] = {
        {1, 2}, {1, 7}, {1, 8}, {7, 8}, {7, 15}, {8, 9}, {15, 16},
        {31, 32}, {32, 63}, {63, 64}, {127, 255}, {1, 255}, {0, 255},
        {5, 5}, {255, 255}, {0, 0},       /* removed == lastSlot */
        {5, 256}, {255, 300}, {1, 5000},  /* lastSlot >= cap, removed < cap */
        {256, 300}, {300, 300},           /* both >= cap */
        {50, 10},                         /* defensive removed > lastSlot */
    };
    for (size_t i = 0; i < sizeof(pairs)/sizeof(pairs[0]); i++) {
        for (uint32_t seed = 1; seed <= 16; seed++) {
            char tag[64];
            snprintf(tag, sizeof(tag), "pair_%zu_s%u", i, seed);
            run_case(tag, 256, pairs[i][0], pairs[i][1], seed * 9973u + (uint32_t)i);
        }
    }

    /* cap == 0 */
    run_case("cap_zero", 0, 5, 10, 123);

    /* ctrl == NULL, bitsPtr == NULL, and Wave A1 multi-manager guard tests */
    {
        struct FakeLodManager mgr = { {0}, 10 };
        struct FakeLodManager secondary_mgr = { {0}, 10 };
        void *global_mgr = &mgr;
        void *null_global_mgr = NULL;
        uint64_t regs[29];
        void *cave_null = alloc_cave(NULL, &global_mgr);
        run_remove_sync(cave_null, &mgr, 5, 0xABCDULL, regs);
        verify_regs("ctrl_null", regs, &mgr, 5, 0xABCDULL);
        VirtualFree(cave_null, 0, MEM_RELEASE);

        struct BitsetControl ctrl_nb = { 1, 256, NULL };
        void *cave_nb = alloc_cave(&ctrl_nb, &global_mgr);
        run_remove_sync(cave_nb, &mgr, 5, 0xDCBAULL, regs);
        verify_regs("bits_null", regs, &mgr, 5, 0xDCBAULL);
        VirtualFree(cave_nb, 0, MEM_RELEASE);

        /* Secondary LODGroupManager (Terrain trees): MUST NOT touch global bitset! */
        uint8_t bits_before[32], bits_test[32];
        for (int i = 0; i < 32; i++) bits_before[i] = bits_test[i] = (uint8_t)(0x5Au ^ (i * 17));
        struct BitsetControl ctrl_sec = { 7, 256, bits_test };
        void *cave_sec = alloc_cave(&ctrl_sec, &global_mgr);
        run_remove_sync(cave_sec, &secondary_mgr, 5, 0x1122334455667788ULL, regs);
        verify_regs("secondary_mgr", regs, &secondary_mgr, 5, 0x1122334455667788ULL);
        if (memcmp(bits_test, bits_before, sizeof(bits_test)) != 0) {
            fprintf(stderr, "FAIL [secondary_mgr]: bitset mutated by non-global LODGroupManager!\n");
            exit(1);
        }
        VirtualFree(cave_sec, 0, MEM_RELEASE);

        /* *globalMgrSlot == NULL: MUST NOT touch bitset! */
        void *cave_null_gm = alloc_cave(&ctrl_sec, &null_global_mgr);
        run_remove_sync(cave_null_gm, &mgr, 5, 0x2233445566778899ULL, regs);
        verify_regs("global_mgr_ptr_null", regs, &mgr, 5, 0x2233445566778899ULL);
        if (memcmp(bits_test, bits_before, sizeof(bits_test)) != 0) {
            fprintf(stderr, "FAIL [global_mgr_ptr_null]: bitset mutated when *globalMgrSlot == NULL!\n");
            exit(1);
        }
        VirtualFree(cave_null_gm, 0, MEM_RELEASE);

        /* globalMgrSlot == NULL: MUST NOT crash or touch bitset! */
        void *cave_null_slot = alloc_cave(&ctrl_sec, NULL);
        run_remove_sync(cave_null_slot, &mgr, 5, 0x33445566778899AAULL, regs);
        verify_regs("global_mgr_slot_null", regs, &mgr, 5, 0x33445566778899AAULL);
        if (memcmp(bits_test, bits_before, sizeof(bits_test)) != 0) {
            fprintf(stderr, "FAIL [global_mgr_slot_null]: bitset mutated when globalMgrSlot == NULL!\n");
            exit(1);
        }
        VirtualFree(cave_null_slot, 0, MEM_RELEASE);
    }

    /* Randomized 5000-step swap-remove fuzz test against ground-truth array */
    {
        const uint32_t cap = 4096;
        uint8_t bits[cap >> 3];
        uint8_t truth[cap + 64];
        memset(bits, 0, sizeof(bits));
        memset(truth, 0, sizeof(truth));
        struct FakeLodManager mgr;
        memset(&mgr, 0, sizeof(mgr));
        void *global_mgr = &mgr;
        struct BitsetControl ctrl = { 0, cap, bits };
        void *cave = alloc_cave(&ctrl, &global_mgr);
        uint64_t count = cap + 32; /* starts above cap to test shrinking across cap boundary! */
        uint32_t rng = 0x13579BDFu;
        for (uint64_t i = 1; i < cap; i++) {
            rng = rng * 1664525u + 1013904223u;
            if ((rng >> 30) == 0) {
                set_bit(bits, i);
                truth[i] = 1;
            }
        }
        uint64_t regs[29];
        while (count > 1) {
            rng = rng * 1664525u + 1013904223u;
            uint64_t rem = 1 + (rng % (count - 1));
            uint64_t last = count - 1;
            /* Oracle swap-remove */
            truth[rem] = truth[last];
            truth[last] = 0;
            count--;
            mgr.count = count;
            run_remove_sync(cave, &mgr, rem, 0x99887766ULL, regs);
            verify_regs("fuzz", regs, &mgr, rem, 0x99887766ULL);
        }
        for (uint32_t i = 0; i < cap; i++) {
            if (get_bit(bits, i) != truth[i]) {
                fprintf(stderr, "FAIL [fuzz_end]: slot %u got %d want %d\n", i, get_bit(bits, i), truth[i]);
                exit(1);
            }
        }
        VirtualFree(cave, 0, MEM_RELEASE);
    }

    printf("harness OK: lod_remove_sync passed all boundary, null/cap, A1 multi-manager guard, register, and 4127-step swap-remove fuzz tests\n");
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -o "$t/run.exe" "$t/run.c" "$t/harness.S"
"$t/run.exe"
