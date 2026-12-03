#!/bin/bash
# Checks UnityShaderPatches.FindPropertyIndex (AVX2 & SSE2):
# 1. find_prop_index.s assembles with 0 relocations.
# 2. UnityShaderPatches.cs 17B entry original matches UnityPlayer.dll at RVA 0x46E10, caves match assembled
#    bytes, and patching strictly uses NativePatchEngine.BytePatch (stop-the-world safe).
# 3. Exhaustive native execution of BOTH AVX2 and SSE2 caves against reference lower_bound across
#    lengths 0..512, guard-page OOB checks, INT32_MIN/INT32_MAX, duplicates (first index), misses,
#    10,000 fuzz queries, and full Win64 ABI + MSVC /LTCG preservation (rbx..r15, rsp, rdx, xmm0,
#    xmm1, and xmm6..xmm15).
# usage: find_prop_check.sh [path to UnityPlayer.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/r.o" "$here/find_prop_index.s"
relocs=$(objdump -r "$t/r.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: find_prop_index.s produced relocations"; objdump -r "$t/r.o"; exit 1; }
objcopy -O binary -j .text "$t/r.o" "$t/asm.bin"
nm "$t/r.o" > "$t/nm.txt"

"$py" - "$here/../../Client/NativePatches/UnityShaderPatches.cs" "$dll" "$t/asm.bin" "$t/nm.txt" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs, dll_path, asm_path, nm_path, out_h = sys.argv[1:]
syms = {}
for line in open(nm_path, encoding='utf-8'):
    p = line.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

raw = open(asm_path, 'rb').read()
avx2 = raw[syms['find_prop_avx2']:syms['find_prop_avx2_end']]
sse2 = raw[syms['find_prop_sse2']:syms['find_prop_sse2_end']]
assert len(avx2) > 0 and len(sse2) > 0

src = open(cs, encoding='utf-8').read()
assert 'NativePatchEngine.BytePatch' in src and 'VirtualProtect' not in src, 'UnityShaderPatches.cs must use NativePatchEngine.BytePatch exclusively'
m_rva = re.search(r'const\s+long\s+FindPropertyIndexRva\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
assert m_rva and int(m_rva.group(1), 16) == 0x46E10, 'FindPropertyIndexRva mismatch'

def extract_arr(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing byte[] {name} in UnityShaderPatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

orig_cs = extract_arr('FindPropertyIndexOriginal')
assert len(orig_cs) == 17, f'expected 17B entry, got {len(orig_cs)}'
assert extract_arr('FindPropertyIndexAvx2') == avx2, 'FindPropertyIndexAvx2 differs from assembled bytes'
assert extract_arr('FindPropertyIndexSse2') == sse2, 'FindPropertyIndexSse2 differs from assembled bytes'

d = open(dll_path, 'rb').read()
e = struct.unpack_from('<I', d, 0x3C)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
at = None
for s in range(n):
    vs, va, rs, rp = struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8)
    if va <= 0x46E10 < va + vs:
        at = 0x46E10 - va + rp
        break
assert at is not None
assert orig_cs == d[at:at + 17], 'FindPropertyIndexOriginal differs from UnityPlayer.dll at 0x46E10'

with open(out_h, 'w', encoding='utf-8') as f:
    f.write(f'static const unsigned char fp_avx2[{len(avx2)}] = {{{",".join(str(b) for b in avx2)}}};\n')
    f.write(f'static const unsigned char fp_sse2[{len(sse2)}] = {{{",".join(str(b) for b in sse2)}}};\n')
print(f'bytes OK: FindPropertyIndex entry (17B) matches DLL at 0x46E10; AVX2 ({len(avx2)}B) + SSE2 ({len(sse2)}B) + safe-patch verified')
EOF

cat > "$t/harness.S" <<'EOF'
.intel_syntax noprefix
.text
# call_fp(void *fn, const void *sheet, int32_t nameId, int32_t type, uint64_t *regs_out) -> int32_t
# regs_out layout (34 qwords = 272 bytes):
#   [0..7]  : rbx, rbp, rsi, rdi, r12, r13, r14, r15
#   [8]     : rsp delta (must be 0)
#   [9]     : rdx after call (must equal sign/zero-ext nameId in edx — LTCG preservation)
#   [10..13]: xmm0 (lo, hi), xmm1 (lo, hi) (LTCG preservation, e.g. UI::Canvas::BatchRequiresClipping)
#   [14..33]: xmm6..xmm15 (lo, hi each, Win64 non-volatile)
.globl call_fp
call_fp:
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    sub rsp, 0xD8
    movdqu [rsp + 0x30], xmm6
    movdqu [rsp + 0x40], xmm7
    movdqu [rsp + 0x50], xmm8
    movdqu [rsp + 0x60], xmm9
    movdqu [rsp + 0x70], xmm10
    movdqu [rsp + 0x80], xmm11
    movdqu [rsp + 0x90], xmm12
    movdqu [rsp + 0xA0], xmm13
    movdqu [rsp + 0xB0], xmm14
    movdqu [rsp + 0xC0], xmm15
    mov rax, rcx
    mov rcx, rdx
    mov edx, r8d
    mov r8d, r9d
    mov r9, [rsp + 0xD8 + 0x40 + 0x28]
    mov [rsp + 0x20], r9
    mov [rsp + 0x28], rsp
    # Poison xmm0, xmm1, xmm6..xmm15 with distinct patterns
    mov r10, 0x0102030405060708
    mov r11, 0x1112131415161718
    mov rbx, 0x0101010101010101
    movq xmm0, r10; movq xmm2, r11; punpcklqdq xmm0, xmm2
    add r10, rbx; add r11, rbx
    movq xmm1, r10; movq xmm2, r11; punpcklqdq xmm1, xmm2
    add r10, rbx; movq xmm6,  r10; punpcklqdq xmm6,  xmm2
    add r10, rbx; movq xmm7,  r10; punpcklqdq xmm7,  xmm2
    add r10, rbx; movq xmm8,  r10; punpcklqdq xmm8,  xmm2
    add r10, rbx; movq xmm9,  r10; punpcklqdq xmm9,  xmm2
    add r10, rbx; movq xmm10, r10; punpcklqdq xmm10, xmm2
    add r10, rbx; movq xmm11, r10; punpcklqdq xmm11, xmm2
    add r10, rbx; movq xmm12, r10; punpcklqdq xmm12, xmm2
    add r10, rbx; movq xmm13, r10; punpcklqdq xmm13, xmm2
    add r10, rbx; movq xmm14, r10; punpcklqdq xmm14, xmm2
    add r10, rbx; movq xmm15, r10; punpcklqdq xmm15, xmm2
    mov rbx, 0x1111222233334444
    mov rbp, 0x2222333344445555
    mov rsi, 0x3333444455556666
    mov rdi, 0x4444555566667777
    mov r12, 0x5555666677778888
    mov r13, 0x6666777788889999
    mov r14, 0x777788889999aaaa
    mov r15, 0x88889999aaaabbbb
    call rax
    mov r10, [rsp + 0x20]
    mov [r10 + 0x00], rbx
    mov [r10 + 0x08], rbp
    mov [r10 + 0x10], rsi
    mov [r10 + 0x18], rdi
    mov [r10 + 0x20], r12
    mov [r10 + 0x28], r13
    mov [r10 + 0x30], r14
    mov [r10 + 0x38], r15
    mov r11, [rsp + 0x28]
    sub r11, rsp
    mov [r10 + 0x40], r11
    mov [r10 + 0x48], rdx
    movdqu [r10 + 0x50], xmm0
    movdqu [r10 + 0x60], xmm1
    movdqu [r10 + 0x70], xmm6
    movdqu [r10 + 0x80], xmm7
    movdqu [r10 + 0x90], xmm8
    movdqu [r10 + 0xA0], xmm9
    movdqu [r10 + 0xB0], xmm10
    movdqu [r10 + 0xC0], xmm11
    movdqu [r10 + 0xD0], xmm12
    movdqu [r10 + 0xE0], xmm13
    movdqu [r10 + 0xF0], xmm14
    movdqu [r10 + 0x100], xmm15
    movdqu xmm6,  [rsp + 0x30]
    movdqu xmm7,  [rsp + 0x40]
    movdqu xmm8,  [rsp + 0x50]
    movdqu xmm9,  [rsp + 0x60]
    movdqu xmm10, [rsp + 0x70]
    movdqu xmm11, [rsp + 0x80]
    movdqu xmm12, [rsp + 0x90]
    movdqu xmm13, [rsp + 0xA0]
    movdqu xmm14, [rsp + 0xB0]
    movdqu xmm15, [rsp + 0xC0]
    add rsp, 0xD8
    pop r15
    pop r14
    pop r13
    pop r12
    pop rdi
    pop rsi
    pop rbp
    pop rbx
    ret
EOF

cat > "$t/run.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <limits.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

extern int32_t call_fp(void *fn, const void *sheet, int32_t nameId, int32_t type, uint64_t *regs_out);

struct FakeSheet {
    uint8_t  pad0[0x10];
    int32_t *names;
    uint8_t  pad1[0x58];
    int64_t  offsets[8];
};
_Static_assert(offsetof(struct FakeSheet, names) == 0x10, "names+0x10");
_Static_assert(offsetof(struct FakeSheet, offsets) == 0x70, "offsets+0x70");

static int32_t ref_find(const struct FakeSheet *s, int32_t key, int32_t type)
{
    int64_t lo = s->offsets[type], hi = s->offsets[type + 1];
    if (lo >= hi) return -1;
    int64_t l = lo, r = hi;
    while (l < r) {
        int64_t mid = l + ((r - l) >> 1);
        if (s->names[mid] < key) l = mid + 1;
        else r = mid;
    }
    if (l < hi && s->names[l] == key) return (int32_t)l;
    return -1;
}

static int check_regs(const char *label, int32_t key, const uint64_t regs[34])
{
    static const uint64_t want_gpr[9] = {
        0x1111222233334444ULL, 0x2222333344445555ULL,
        0x3333444455556666ULL, 0x4444555566667777ULL,
        0x5555666677778888ULL, 0x6666777788889999ULL,
        0x777788889999aaaaULL, 0x88889999aaaabbbbULL, 0ULL
    };
    for (int i = 0; i < 9; i++) {
        if (regs[i] != want_gpr[i]) {
            fprintf(stderr, "FAIL [%s]: gpr[%d]=%#llx want %#llx\n",
                    label, i, (unsigned long long)regs[i], (unsigned long long)want_gpr[i]);
            return 1;
        }
    }
    if (regs[9] != (uint64_t)(uint32_t)key) {
        fprintf(stderr, "FAIL [%s]: rdx=%#llx want %#x\n", label, (unsigned long long)regs[9], (uint32_t)key);
        return 1;
    }
    uint64_t lo = 0x0102030405060708ULL;
    uint64_t hi0 = 0x1112131415161718ULL;
    uint64_t hi1 = hi0 + 0x0101010101010101ULL;
    if (regs[10] != lo || regs[11] != hi0) {
        fprintf(stderr, "FAIL [%s]: xmm0 clobbered (%#llx,%#llx)\n", label, (unsigned long long)regs[10], (unsigned long long)regs[11]);
        return 1;
    }
    lo += 0x0101010101010101ULL;
    if (regs[12] != lo || regs[13] != hi1) {
        fprintf(stderr, "FAIL [%s]: xmm1 clobbered (%#llx,%#llx)\n", label, (unsigned long long)regs[12], (unsigned long long)regs[13]);
        return 1;
    }
    for (int xi = 0; xi < 10; xi++) {
        lo += 0x0101010101010101ULL;
        if (regs[14 + xi * 2] != lo || regs[15 + xi * 2] != hi1) {
            fprintf(stderr, "FAIL [%s]: xmm%d clobbered\n", label, 6 + xi);
            return 1;
        }
    }
    return 0;
}

static uint32_t rng_state = 0x12345678u;
static uint32_t xorshift(void)
{
    uint32_t x = rng_state;
    x ^= x << 13; x ^= x >> 17; x ^= x << 5;
    return rng_state = x;
}

static int cmp_i32(const void *a, const void *b)
{
    int32_t x = *(const int32_t *)a, y = *(const int32_t *)b;
    return (x > y) - (x < y);
}

static int test_variant(const char *name, void *fn)
{
    static const int lengths[] = {
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 15, 16, 17, 23, 24, 25,
        31, 32, 33, 34, 48, 63, 64, 65, 127, 128, 256, 512
    };
    static const int starts[] = { 0, 1, 7, 19 };
    int32_t buf[600];
    uint64_t regs[34];
    struct FakeSheet sheet;
    memset(&sheet, 0, sizeof sheet);
    sheet.names = buf;

    for (size_t li = 0; li < sizeof lengths / sizeof lengths[0]; li++) {
        int len = lengths[li];
        for (size_t si = 0; si < sizeof starts / sizeof starts[0]; si++) {
            int start = starts[si];
            int type = (int)((li + si) % 5);
            for (int k = 0; k < 600; k++) buf[k] = 0x70000000;
            for (int i = 0; i < len; i++) buf[start + i] = -1000 + i * 10;
            sheet.offsets[type] = start;
            sheet.offsets[type + 1] = start + len;

            for (int i = 0; i < len; i++) {
                int32_t key = buf[start + i];
                int32_t want = ref_find(&sheet, key, type);
                int32_t got = call_fp(fn, &sheet, key, type, regs);
                if (got != want || check_regs(name, key, regs)) {
                    fprintf(stderr, "FAIL [%s] len=%d start=%d hit key=%d: got=%d want=%d\n",
                            name, len, start, key, got, want);
                    return 1;
                }
                got = call_fp(fn, &sheet, key - 1, type, regs);
                if (got != -1 || check_regs(name, key - 1, regs)) {
                    fprintf(stderr, "FAIL [%s] len=%d miss key=%d: got=%d\n", name, len, key - 1, got);
                    return 1;
                }
            }
            int32_t extras[] = { INT32_MIN, INT32_MIN + 1, -1001, 0, 99999, 0x70000000, INT32_MAX - 1, INT32_MAX };
            for (size_t ei = 0; ei < sizeof extras / sizeof extras[0]; ei++) {
                int32_t want = ref_find(&sheet, extras[ei], type);
                int32_t got = call_fp(fn, &sheet, extras[ei], type, regs);
                if (got != want || check_regs(name, extras[ei], regs)) {
                    fprintf(stderr, "FAIL [%s] len=%d extra=%d: got=%d want=%d\n",
                            name, len, extras[ei], got, want);
                    return 1;
                }
            }

            if (len > 0) {
                for (int i = 0; i < len; i++) {
                    if (i == 0) buf[start + i] = INT32_MIN;
                    else if (i == len - 1) buf[start + i] = INT32_MAX;
                    else buf[start + i] = (i / 3) * 5 - 20;
                }
                for (int i = 0; i < len; i++) {
                    int32_t key = buf[start + i];
                    int32_t want = ref_find(&sheet, key, type);
                    int32_t got = call_fp(fn, &sheet, key, type, regs);
                    if (got != want || check_regs(name, key, regs)) {
                        fprintf(stderr, "FAIL [%s] len=%d dup key=%d: got=%d want=%d\n",
                                name, len, key, got, want);
                        return 1;
                    }
                }
            }
        }
    }

    uint8_t *two_pages = (uint8_t *)VirtualAlloc(NULL, 8192, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    DWORD oldp;
    VirtualProtect(two_pages + 4096, 4096, PAGE_NOACCESS, &oldp);
    for (int len = 1; len <= 34; len++) {
        int32_t *end_ptr = (int32_t *)(two_pages + 4096);
        int32_t *arr = end_ptr - len;
        for (int i = 0; i < len; i++) arr[i] = i * 3;
        sheet.names = arr;
        sheet.offsets[0] = 0;
        sheet.offsets[1] = len;
        for (int i = 0; i < len; i++) {
            if (call_fp(fn, &sheet, i * 3, 0, regs) != i || check_regs(name, i * 3, regs)) {
                fprintf(stderr, "FAIL [%s] guard-page hit len=%d i=%d\n", name, len, i);
                return 1;
            }
        }
        if (call_fp(fn, &sheet, -1, 0, regs) != -1 || check_regs(name, -1, regs) ||
            call_fp(fn, &sheet, len * 3, 0, regs) != -1 || check_regs(name, len * 3, regs)) {
            fprintf(stderr, "FAIL [%s] guard-page miss len=%d\n", name, len);
            return 1;
        }
    }
    VirtualFree(two_pages, 0, MEM_RELEASE);
    sheet.names = buf;

    sheet.offsets[2] = 10; sheet.offsets[3] = 5;
    if (call_fp(fn, &sheet, 0, 2, regs) != -1 || check_regs(name, 0, regs)) {
        fprintf(stderr, "FAIL [%s] inverted range\n", name);
        return 1;
    }

    for (int iter = 0; iter < 10000; iter++) {
        int start = (int)(xorshift() % 32);
        int len = (int)(xorshift() % 140);
        int type = (int)(xorshift() % 6);
        for (int i = 0; i < len; i++) buf[start + i] = (int32_t)(xorshift() % 60) - 30;
        qsort(buf + start, (size_t)len, sizeof(int32_t), cmp_i32);
        sheet.offsets[type] = start;
        sheet.offsets[type + 1] = start + len;
        int32_t key = (int32_t)(xorshift() % 70) - 35;
        int32_t want = ref_find(&sheet, key, type);
        int32_t got = call_fp(fn, &sheet, key, type, regs);
        if (got != want || check_regs(name, key, regs)) {
            fprintf(stderr, "FAIL [%s] fuzz iter=%d len=%d key=%d: got=%d want=%d\n",
                    name, iter, len, key, got, want);
            return 1;
        }
    }

    printf("OK [%s]: lengths 0..512 + guard-page OOB + duplicates + rdx/xmm0/xmm1/xmm6..15 + 10,000 fuzz passed\n", name);
    return 0;
}

int main(void)
{
    uint8_t *page = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!page) { fprintf(stderr, "FAIL: VirtualAlloc\n"); return 1; }
    memcpy(page + 0x000, fp_avx2, sizeof fp_avx2);
    memcpy(page + 0x200, fp_sse2, sizeof fp_sse2);
    DWORD oldp;
    VirtualProtect(page, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), page, 4096);

    int failed = 0;
    failed |= test_variant("SSE2", page + 0x200);
    if (__builtin_cpu_supports("avx2"))
        failed |= test_variant("AVX2", page + 0x000);
    else
        printf("NOTE: CPU lacks AVX2, skipped live AVX2 execution\n");

    VirtualFree(page, 0, MEM_RELEASE);
    return failed;
}
EOF

gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/harness.S"
"$t/run"
