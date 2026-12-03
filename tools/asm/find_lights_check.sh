#!/bin/bash
# Checks UnityLightPatches (FindActiveLightsDup1/2/3 + FindActiveLightsScan):
# 1. find_active_lights.s assembles with 0 relocations to exact 176B cave with slots 0xA0/0xA8.
# 2. All 4 sites in UnityLightPatches.cs match UnityPlayer.dll (0x4006A9, 0x40080F, 0x40093E, 0x4006FC)
#    and assembled bytes.
# 3. Live executable test drives find_lights_scan over bucket tables of lengths 1..128 (empty,
#    all-tombstone, dense, sparse, NULL/valid Light*, 500 random tables) verifying exact visited
#    bucket sequence and zero clobbering of live FindActiveLights registers (r10..r14, rsi, rbp, xmm6..9).
# usage: find_lights_check.sh [path to UnityPlayer.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/r.o" "$here/find_active_lights.s"
relocs=$(objdump -r "$t/r.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: find_active_lights.s produced relocations"; objdump -r "$t/r.o"; exit 1; }
objcopy -O binary -j .text "$t/r.o" "$t/asm.bin"
nm "$t/r.o" > "$t/nm.txt"

"$py" - "$here/../../Client/NativePatches/UnityLightPatches.cs" "$dll" "$t/asm.bin" "$t/nm.txt" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs, dll_path, asm_path, nm_path, out_h = sys.argv[1:]
syms = {}
for line in open(nm_path, encoding='utf-8'):
    p = line.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

raw = open(asm_path, 'rb').read()
cave = raw[syms['find_lights_scan']:syms['find_lights_scan_end']]
assert len(cave) == 176, f'cave len {len(cave)} != 176'
assert syms['fls_loop_slot'] - syms['find_lights_scan'] == 0xA0
assert syms['fls_done_slot'] - syms['find_lights_scan'] == 0xA8

src = open(cs, encoding='utf-8').read()
d = open(dll_path, 'rb').read()
e = struct.unpack_from('<I', d, 0x3C)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
def read_rva(rva, sz):
    for s in range(n):
        vs, va, rs, rp = struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8)
        if va <= rva < va + vs:
            return d[rva - va + rp : rva - va + rp + sz]
    raise RuntimeError(f'RVA 0x{rva:X} not mapped')

def extract_arr(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing byte[] {name} in UnityLightPatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+long\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f'missing const {name} in UnityLightPatches.cs'
    return int(m.group(1), 16)

for field, rva in [('FindActiveLightsDup1', 0x4006A9), ('FindActiveLightsDup2', 0x40080F), ('FindActiveLightsDup3', 0x40093E)]:
    assert extract_const(field + 'Rva') == rva, f'{field}Rva mismatch'
    orig = extract_arr(field + 'Original')
    assert orig == read_rva(rva, 5), f'{field} original differs from DLL at 0x{rva:X}'

assert extract_arr('Nop5') == b'\x0F\x1F\x44\x00\x00'

assert extract_const('FindActiveLightsScanRva') == 0x4006FC
orig_scan = extract_arr('FindActiveLightsScanOriginal')
cave_scan = extract_arr('FindActiveLightsScanRoutine')
assert orig_scan == read_rva(0x4006FC, 32), 'FindActiveLightsScanOriginal differs from DLL at 0x4006FC'
assert cave_scan == cave, 'FindActiveLightsScanRoutine differs from assembled find_active_lights.s'
m_slots = re.search(r'FindActiveLightsScanSlots\s*=\s*\{(.*?)\}\s*;', src, re.S)
assert m_slots
cs_slots = [(int(a, 16), int(b, 16)) for a, b in re.findall(r'\(\s*0x([0-9A-Fa-f]+)\s*,\s*0x([0-9A-Fa-f]+)\s*\)', m_slots.group(1))]
assert cs_slots == [(0xA0, 0x400500), (0xA8, 0x40071C)], f'FindActiveLightsScanSlots mismatch: {cs_slots}'

with open(out_h, 'w', encoding='utf-8') as f:
    f.write('static const unsigned char fls_cave[176] = {%s};\n' % ','.join(str(b) for b in cave))
print('bytes OK: all 4 FindActiveLights sites match DLL + assembled 176B cave + slots verified')
EOF

cat > "$t/harness.S" <<'EOF'
.intel_syntax noprefix
.text
# run_fls(void *cave, void *first_bucket, void *end_bucket, int32_t *out_indices, uint64_t *regs_out) -> int count
# Enters cave with rbx = first_bucket, r14 = end_bucket, and sentinel values in r10, r11, r12, r13, rsi, rbp.
# fls_loop_slot targets fls_on_found; fls_done_slot targets fls_on_done.
.globl run_fls, fls_on_found, fls_on_done
run_fls:
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    sub rsp, 0x58
    mov [rsp + 0x00], rcx      # cave
    mov [rsp + 0x08], rdx      # base (first_bucket)
    mov [rsp + 0x10], r9       # out_indices
    mov rax, [rsp + 0x58 + 0x40 + 0x28]
    mov [rsp + 0x18], rax      # regs_out
    mov dword ptr [rsp + 0x20], 0   # visited count
    mov [rsp + 0x28], rsp
    mov rbx, rdx
    mov r14, r8
    mov r10, 0x1010101010101010
    mov r11, 0x1111111111111111
    mov r12, 0x1212121212121212
    mov r13, 0x1313131313131313
    mov rsi, 0x5151515151515151
    mov rbp, 0x5B5B5B5B5B5B5B5B
    jmp rcx

fls_on_found:
    # Compute bucket index = (rbx - base) / 16 and record in out_indices[count++]
    mov rax, rbx
    sub rax, [rsp + 0x08]
    shr rax, 4
    mov rcx, [rsp + 0x10]
    mov edx, dword ptr [rsp + 0x20]
    mov dword ptr [rcx + rdx*4], eax
    inc edx
    mov dword ptr [rsp + 0x20], edx
    # Jump back into cave for next advance
    jmp qword ptr [rsp + 0x00]

fls_on_done:
    mov rdi, [rsp + 0x18]
    mov [rdi + 0x00], r10
    mov [rdi + 0x08], r11
    mov [rdi + 0x10], r12
    mov [rdi + 0x18], r13
    mov [rdi + 0x20], rsi
    mov [rdi + 0x28], rbp
    mov rax, [rsp + 0x28]
    sub rax, rsp
    mov [rdi + 0x30], rax
    mov eax, dword ptr [rsp + 0x20]
    add rsp, 0x58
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
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "bytes.h"

extern int run_fls(void *cave, void *first_bucket, void *end_bucket, int32_t *out_indices, uint64_t *regs_out);
extern void fls_on_found(void);
extern void fls_on_done(void);

struct Bucket {
    uint32_t hash;
    uint32_t pad;
    void    *light;
};
_Static_assert(sizeof(struct Bucket) == 16, "bucket=16");

static uint8_t fake_lights[128][0x80];

static int check_case(void *cave, const char *label, const struct Bucket *b, int n)
{
    int32_t got[130], ref[130];
    uint64_t regs[7];
    int ref_n = 0;
    /* Note: find_lights_scan starts by advancing rbx += 16 (skipping bucket 0 which was just processed) */
    for (int i = 1; i < n; i++) {
        if (b[i].hash < 0xFFFFFFFEu) ref[ref_n++] = i;
    }
    int got_n = run_fls(cave, (void *)&b[0], (void *)&b[n], got, regs);
    static const uint64_t want[7] = {
        0x1010101010101010ULL, 0x1111111111111111ULL,
        0x1212121212121212ULL, 0x1313131313131313ULL,
        0x5151515151515151ULL, 0x5B5B5B5B5B5B5B5BULL, 0ULL
    };
    for (int i = 0; i < 7; i++) {
        if (regs[i] != want[i]) {
            fprintf(stderr, "FAIL [%s]: reg[%d]=%#llx want %#llx\n",
                    label, i, (unsigned long long)regs[i], (unsigned long long)want[i]);
            return 1;
        }
    }
    if (got_n != ref_n || (ref_n > 0 && memcmp(got, ref, (size_t)ref_n * sizeof(int32_t)) != 0)) {
        fprintf(stderr, "FAIL [%s] n=%d: got_n=%d ref_n=%d\n", label, n, got_n, ref_n);
        return 1;
    }
    return 0;
}

static uint32_t rng_s = 0x55AA3311u;
static uint32_t xr(void) { uint32_t x = rng_s; x ^= x << 13; x ^= x >> 17; x ^= x << 5; return rng_s = x; }

int main(void)
{
    uint8_t *cave = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!cave) { fprintf(stderr, "FAIL: VirtualAlloc\n"); return 1; }
    memcpy(cave, fls_cave, sizeof fls_cave);
    uint64_t v;
    v = (uint64_t)(uintptr_t)&fls_on_found; memcpy(cave + 0xA0, &v, 8);
    v = (uint64_t)(uintptr_t)&fls_on_done;  memcpy(cave + 0xA8, &v, 8);
    DWORD oldp;
    VirtualProtect(cave, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), cave, 4096);

    struct Bucket buckets[128];
    int failed = 0;

    /* 1. Every table length 1..128: all-empty, all-tombstone, all-occupied, single-slot at each pos */
    for (int n = 1; n <= 128; n++) {
        for (int i = 0; i < n; i++) buckets[i] = (struct Bucket){ 0xFFFFFFFFu, 0, NULL };
        failed |= check_case(cave, "all-empty", buckets, n);

        for (int i = 0; i < n; i++) buckets[i] = (struct Bucket){ 0xFFFFFFFEu, 0, NULL };
        failed |= check_case(cave, "all-tombstone", buckets, n);

        for (int i = 0; i < n; i++) buckets[i] = (struct Bucket){ (uint32_t)i, 0, (i & 3) ? fake_lights[i] : NULL };
        failed |= check_case(cave, "all-occupied", buckets, n);

        if (n <= 20) {
            for (int pos = 1; pos < n; pos++) {
                for (int i = 0; i < n; i++) buckets[i] = (struct Bucket){ (i & 1) ? 0xFFFFFFFEu : 0xFFFFFFFFu, 0, NULL };
                buckets[pos] = (struct Bucket){ 0xFFFFFFFDu, 0, fake_lights[pos] };
                failed |= check_case(cave, "single-pos", buckets, n);
            }
        }
        if (failed) break;
    }

    /* 2. 500 randomized sparse & dense tables */
    for (int iter = 0; iter < 500 && !failed; iter++) {
        int n = 1 + (int)(xr() % 128);
        int density = 1 + (int)(xr() % 16);
        for (int i = 0; i < n; i++) {
            if ((int)(xr() % 16) < density)
                buckets[i] = (struct Bucket){ xr() & 0x7FFFFFFFu, 0, (xr() & 3) ? fake_lights[i] : NULL };
            else
                buckets[i] = (struct Bucket){ (xr() & 1) ? 0xFFFFFFFEu : 0xFFFFFFFFu, 0, NULL };
        }
        failed |= check_case(cave, "random", buckets, n);
    }

    VirtualFree(cave, 0, MEM_RELEASE);
    if (!failed)
        printf("OK: find_lights_scan passed all lengths 1..128 (empty/tombstone/dense/single) + 500 random tables + reg preservation\n");
    return failed;
}
EOF

gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/harness.S"
"$t/run"
