#!/usr/bin/env bash
# Verification harness for UnityJobWaitPatch TSO fence NOPs (RVA 0x5779D6, 0x578007)
# and lane_guts empty-lane fast path cave (tools/asm/ujob_lane_guts.s @ RVA 0x578460).
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/ujob_lane_guts.s" -o "$TMPDIR_WORK/lg.o"
objcopy -O binary -j .text "$TMPDIR_WORK/lg.o" "$TMPDIR_WORK/lg.bin"
nm -n "$TMPDIR_WORK/lg.o" > "$TMPDIR_WORK/lg.syms"

"$PY" - "$DIR/../../Client/NativePatches/UnityJobWaitPatch.cs" "$DLL" "$TMPDIR_WORK/lg.bin" "$TMPDIR_WORK/lg.syms" "$TMPDIR_WORK/bytes.h" <<'PY'
import re, struct, sys

cs_path, dll_path, bin_path, syms_path, out_h = sys.argv[1:]
src = open(cs_path, encoding="utf-8").read()

def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name}"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+(?:long|int)\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f"missing const {name}"
    return int(m.group(1), 16)

assert extract_const("TryDequeueTsoRva") == 0x5779D6
assert extract_const("LaneTryStealTsoRva") == 0x578007
assert extract_const("LaneGutsRva") == 0x578460
assert extract_const("LaneGutsNonEmptyRva") == 0x578478
assert extract_const("LaneGutsEmptyRva") == 0x578588

d = open(dll_path, "rb").read()
pe = struct.unpack_from("<I", d, 0x3C)[0]
n = struct.unpack_from("<H", d, pe + 6)[0]
osz = struct.unpack_from("<H", d, pe + 20)[0]
opt = pe + 24
sections = []
for s in range(n):
    vs, va, rs, rp = struct.unpack_from("<IIII", d, opt + osz + s * 40 + 8)
    sections.append((va, vs, rp, rs))

def read_rva(rva, length):
    for va, vs, rp, rs in sections:
        if va <= rva < va + max(vs, rs):
            off = rva - va + rp
            return d[off:off + length]
    raise AssertionError(f"RVA 0x{rva:X} not found")

tso_orig = extract_array("TsoFenceOriginal")
assert tso_orig == bytes([0xF0, 0x83, 0x0C, 0x24, 0x00])
assert read_rva(0x5779D6, 5) == tso_orig, "RVA 0x5779D6 mismatch"
assert read_rva(0x578007, 5) == tso_orig, "RVA 0x578007 mismatch"
assert extract_array("TsoFenceNop") == bytes([0x0F, 0x1F, 0x44, 0x00, 0x00])

lg_orig = extract_array("LaneGutsOriginal")
assert len(lg_orig) == 24
assert read_rva(0x578460, 24) == lg_orig, "RVA 0x578460 mismatch"

syms = {}
for line in open(syms_path):
    p = line.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

end_off = syms["lane_guts_end"]
ne_slot = syms["nonempty_slot"]
em_slot = syms["empty_slot"]
assert ne_slot % 8 == 0 and em_slot % 8 == 0
assert ne_slot == extract_const("LaneGutsNonEmptySlot")
assert em_slot == extract_const("LaneGutsEmptySlot")

raw = open(bin_path, "rb").read()
assert all(b == 0x90 for b in raw[end_off:]), "unexpected non-NOP padding"
routine = raw[:end_off]
cs_routine = extract_array("LaneGutsRoutine")
assert cs_routine == routine, (
    f"LaneGutsRoutine mismatch: cs={len(cs_routine)}B asm={len(routine)}B\n"
    f"  cs:  {cs_routine.hex(' ')}\n"
    f"  asm: {routine.hex(' ')}"
)

with open(out_h, "w") as f:
    f.write(f"#define CAVE_LEN {len(routine)}\n")
    f.write(f"#define NONEMPTY_SLOT {ne_slot}\n")
    f.write(f"#define EMPTY_SLOT {em_slot}\n")
    f.write("static const unsigned char CAVE_BYTES[] = {" + ",".join(f"0x{b:02X}" for b in routine) + "};\n")

print(f"bytes OK: TryDequeueTso (5B @ 0x5779D6), LaneTryStealTso (5B @ 0x578007), LaneGutsEmptyFast ({len(routine)}B @ 0x578460)")
PY

cat > "$TMPDIR_WORK/harness.s" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl run_cave_asm
    .globl stub_nonempty
    .globl stub_empty

# int run_cave_asm(void *cave /*rcx*/, void *lane /*rdx*/, uint64_t *out_r9 /*r8*/)
run_cave_asm:
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    mov  rbx, r8
    mov  rdi, rdx
    mov  r12, 0x1212121212121212
    xor  r13, r13
    mov  r14, 0x1414141414141414
    mov  r15, 0x1515151515151515
    mov  rbp, rsp
    jmp  rcx

stub_nonempty:
    mov  eax, 1
    jmp  .Lverify

stub_empty:
    mov  eax, 2

.Lverify:
    cmp  rbp, rsp
    jne  .Lclobber
    mov  rcx, 0x1212121212121212
    cmp  r12, rcx
    jne  .Lclobber
    test r13, r13
    jnz  .Lclobber
    mov  rcx, 0x1414141414141414
    cmp  r14, rcx
    jne  .Lclobber
    mov  rcx, 0x1515151515151515
    cmp  r15, rcx
    jne  .Lclobber
    mov  qword ptr [rbx], r9
    jmp  .Ldone

.Lclobber:
    mov  eax, -1

.Ldone:
    pop  r15
    pop  r14
    pop  r13
    pop  r12
    pop  rdi
    pop  rsi
    pop  rbp
    pop  rbx
    ret
EOF

cat > "$TMPDIR_WORK/test_lg.c" <<'EOF'
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#include "bytes.h"

extern int run_cave_asm(void *cave, void *lane, uint64_t *out_r9);
extern void stub_nonempty(void);
extern void stub_empty(void);

int main(void) {
    unsigned char *cave = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    unsigned char *lane = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!cave || !lane) {
        fprintf(stderr, "VirtualAlloc failed\n");
        return 1;
    }
    memcpy(cave, CAVE_BYTES, CAVE_LEN);
    void *ne_ptr = (void *)&stub_nonempty;
    void *em_ptr = (void *)&stub_empty;
    memcpy(cave + NONEMPTY_SLOT, &ne_ptr, 8);
    memcpy(cave + EMPTY_SLOT, &em_ptr, 8);
    FlushInstructionCache(GetCurrentProcess(), cave, CAVE_LEN);

    uint64_t *p_top = (uint64_t *)(lane + 0xC0);
    uint64_t *p_bot_pub = (uint64_t *)(lane + 0x100);
    uint64_t *p_bot_loc = (uint64_t *)(lane + 0x108);

    // 1. Empty cases on a READ-ONLY page: hardware-proves ZERO writes occur!
    const struct { uint64_t top; uint64_t bot; const char *name; } empty_cases[] = {
        {0, 0, "0/0"},
        {12345, 12345, "equal"},
        {12346, 12345, "top>bot"},
        {0xFFFFFFFFFFFFFFFFULL, 0xFFFFFFFFFFFFFFFFULL, "u64max/u64max"},
        {0, 0xFFFFFFFFFFFFFFFFULL, "wrap_empty"},
        {5000, 5000 + 0x1001, "overflow_cap_ge_0x1000"},
    };
    for (size_t i = 0; i < sizeof(empty_cases) / sizeof(empty_cases[0]); i++) {
        DWORD oldProt = 0;
        VirtualProtect(lane, 4096, PAGE_READWRITE, &oldProt);
        *p_top = empty_cases[i].top;
        *p_bot_pub = empty_cases[i].bot;
        *p_bot_loc = empty_cases[i].bot;
        VirtualProtect(lane, 4096, PAGE_READONLY, &oldProt);

        uint64_t r9 = 0;
        int br = run_cave_asm(cave, lane, &r9);
        if (br != 2) {
            fprintf(stderr, "FAIL empty case %s: expected branch 2, got %d\n", empty_cases[i].name, br);
            return 1;
        }
        if (*p_bot_loc != empty_cases[i].bot || *p_bot_pub != empty_cases[i].bot) {
            fprintf(stderr, "FAIL empty case %s: bottom mutated!\n", empty_cases[i].name);
            return 1;
        }
    }

    // 2. Non-empty cases (including 1-item, max 4096-item, and u64 wrap-around)
    DWORD oldProt = 0;
    VirtualProtect(lane, 4096, PAGE_READWRITE, &oldProt);
    const struct { uint64_t top; uint64_t bot; const char *name; } nonempty_cases[] = {
        {0, 1, "single_0_1"},
        {100, 101, "single_100_101"},
        {100, 200, "many_100"},
        {100, 100 + 0x1000, "full_4096"},
        {0xFFFFFFFFFFFFFFFFULL, 0, "wrap_single"},
        {0xFFFFFFFFFFFFFFF0ULL, 5, "wrap_many"},
    };
    for (size_t i = 0; i < sizeof(nonempty_cases) / sizeof(nonempty_cases[0]); i++) {
        *p_top = nonempty_cases[i].top;
        *p_bot_pub = nonempty_cases[i].bot;
        *p_bot_loc = nonempty_cases[i].bot;

        uint64_t r9 = 0;
        int br = run_cave_asm(cave, lane, &r9);
        uint64_t expected_bot = nonempty_cases[i].bot - 1;
        if (br != 1 || r9 != expected_bot || *p_bot_loc != expected_bot || *p_bot_pub != expected_bot) {
            fprintf(stderr, "FAIL nonempty case %s: br=%d r9=%llu loc=%llu pub=%llu want=%llu\n",
                    nonempty_cases[i].name, br, (unsigned long long)r9,
                    (unsigned long long)*p_bot_loc, (unsigned long long)*p_bot_pub,
                    (unsigned long long)expected_bot);
            return 1;
        }
    }

    printf("ALL ujob_lane_guts native execution tests passed (empty PAGE_READONLY + nonempty + wraparound)!\n");
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -Werror "$TMPDIR_WORK/test_lg.c" "$TMPDIR_WORK/harness.s" -o "$TMPDIR_WORK/test_lg.exe"
"$TMPDIR_WORK/test_lg.exe"
