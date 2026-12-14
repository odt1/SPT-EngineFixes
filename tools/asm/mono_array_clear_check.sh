#!/usr/bin/env bash
# Verification harness for MonoFastOpsPatches.ArrayClearFast (Wave 5B):
# 1. mono_array_clear.s assembles with 0 relocations to exact 392B cave with 8B-aligned slot.
# 2. MonoFastOpsPatches.cs arrays/constants match live mono-2.0-bdwgc.dll at RVA 0x1168C0 (5B)
#    and assembled bytes, with zero VEX/AVX encodings (pure SSE2).
# 3. CFG-safety audit proves exact 5B boundary [0x1168C0, 0x1168C5), 0 calls and 0 interior
#    jump targets inside [0x1168C0, 0x1168C5), and verifies struct offsets (0x1A, 0x20, 0x90, +0x20).
# 4. Native C + ASM behavioral test exercises:
#    - Sizes 0..1024 across elem sizes 1/2/4/8/12/16/24, aligned (0/8 mod 16) & unaligned (1..7 mod 8)
#      start offsets, sentinel guard bytes before/after cleared range and header, dirty upper 32 bits
#      in edx/r8d, count==0, elem_size==0.
#    - All 9 slow-path fallbacks (a0==NULL, *a0==NULL, vtable==NULL, klass==NULL, rank==0,
#      fields_inited==0, index<0, count<0, elem_size<0), verifying exact 5B replay ([rsp+8]==rbx)
#      and untouched rcx/edx/r8d at resume RVA 0x1168C5.
#    - Full Win64 ABI preservation: rbx/rbp/rsi/rdi/r12..r15, rsp, and xmm6..xmm15.
set -euo pipefail

if [[ -d "/c/msys64/ucrt64/bin" ]]; then
    export PATH="/c/msys64/ucrt64/bin:$PATH"
fi

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/mono_array_clear.s" -o "$TMPDIR_WORK/ac.o"
relocs=$(objdump -r "$TMPDIR_WORK/ac.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: mono_array_clear.s produced relocations"; objdump -r "$TMPDIR_WORK/ac.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/ac.o" "$TMPDIR_WORK/ac.bin"
nm -n "$TMPDIR_WORK/ac.o" > "$TMPDIR_WORK/ac.syms"

"$PY" - "$DIR/../../Client/NativePatches/MonoFastOpsPatches.cs" "$DLL" "$TMPDIR_WORK/ac.bin" "$TMPDIR_WORK/ac.syms" "$TMPDIR_WORK" <<'PY'
import os, re, struct, subprocess, sys

cs_path, dll_path, bin_path, syms_path, tmpdir = sys.argv[1:]
src = open(cs_path, encoding="utf-8").read()

def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name}"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+(?:long|int)\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f"missing const {name}"
    return int(m.group(1), 16)

assert extract_const("ArrayClearRva") == 0x1168C0
assert extract_const("ArrayClearResumeRva") == 0x1168C5

syms = {}
for ln in open(syms_path, encoding="utf-8"):
    p = ln.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

raw = open(bin_path, "rb").read()
cave = raw[syms["array_clear_cave"]:syms["array_clear_cave_end"]]
slot_resume = syms["array_clear_slot_resume"] - syms["array_clear_cave"]
assert len(cave) == 392, f"cave len {len(cave)} != 392"
assert slot_resume == extract_const("ArrayClearResumeSlot") == 0x180
assert slot_resume % 8 == 0

assert extract_array("ArrayClearCave") == cave, "ArrayClearCave mismatch vs assembled mono_array_clear.s"

# Verify pure SSE2 (no AVX/VEX/EVEX instructions) in cave disassembly.
cave_dis = subprocess.check_output(
    ["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", os.path.join(tmpdir, "ac.bin")],
    text=True,
)
for ln in cave_dis.splitlines():
    m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)', ln)
    if m and int(m.group(1), 16) < slot_resume:
        mnem = m.group(2)
        assert not mnem.startswith("v"), f"unexpected AVX/VEX instruction '{mnem}' in SSE2 cave"

d = open(dll_path, "rb").read()
pe = struct.unpack_from("<I", d, 0x3C)[0]
n = struct.unpack_from("<H", d, pe + 6)[0]
osz = struct.unpack_from("<H", d, pe + 20)[0]
opt = pe + 24
secs = [struct.unpack_from("<IIII", d, opt + osz + s * 40 + 8) for s in range(n)]

def read_rva(rva, length):
    for vs, va, rs, rp in secs:
        if va <= rva < va + max(vs, rs):
            off = rva - va + rp
            return d[off:off + length]
    raise AssertionError(f"RVA 0x{rva:X} not found")

orig_cs = extract_array("ArrayClearOriginal")
assert len(orig_cs) == 5
assert read_rva(0x1168C0, 5) == orig_cs == bytes([0x48, 0x89, 0x5C, 0x24, 0x08]), "ArrayClearOriginal mismatch vs mono-2.0-bdwgc.dll"
assert read_rva(0x1168C5, 5) == bytes([0x48, 0x89, 0x6C, 0x24, 0x10]), "resume instruction at 0x1168C5 mismatch"

# Verify exact struct offsets in live ves_icall_System_Array_ClearInternal_raw (0x1168C0..0x1169C1)
assert read_rva(0x116919, 4) == bytes([0x40, 0x38, 0x6F, 0x1A]), "rank offset 0x1A mismatch"
assert read_rva(0x11693F, 4) == bytes([0xF6, 0x47, 0x20, 0x02]), "fields_inited offset 0x20 & 2 mismatch"
assert read_rva(0x11694D, 7) == bytes([0x48, 0x63, 0x8F, 0x90, 0x00, 0x00, 0x00]), "elem_size offset 0x90 mismatch"
assert read_rva(0x116967, 4) == bytes([0x48, 0x8D, 0x4D, 0x20]), "MonoArray header +0x20 mismatch"

# Verify .pdata SizeOfProlog >= 5B stolen span
dd_off = opt + 112 + 3 * 8
pdata_rva, pdata_sz = struct.unpack_from("<II", d, dd_off)
pdata = read_rva(pdata_rva, pdata_sz)
prolog_sz = None
for i in range(0, len(pdata), 12):
    fb, fe, uw = struct.unpack_from("<III", pdata, i)
    if fb <= 0x1168C0 < fe:
        prolog_sz = read_rva(uw + 1, 1)[0]
        assert fb == 0x1168C0 and (fe - fb) == 257, f"unexpected .pdata bounds 0x{fb:X}..0x{fe:X}"
        break
assert prolog_sz is not None and 5 <= prolog_sz, f"stolen 5B exceeds .pdata SizeOfProlog {prolog_sz}"

# CFG audit across entire 257B function (0x1168C0..0x1169C1)
fn_bin = os.path.join(tmpdir, "clear_fn.bin")
open(fn_bin, "wb").write(read_rva(0x1168C0, 257))
dis = subprocess.check_output(
    ["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", "--adjust-vma=0x1168C0", fn_bin],
    text=True,
)
insns = []
for ln in dis.splitlines():
    m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)(?:\s+(.*))?$', ln)
    if m:
        insns.append((int(m.group(1), 16), m.group(2), m.group(3) or ""))
addrs = {a for a, _, _ in insns}
assert 0x1168C0 in addrs and 0x1168C5 in addrs, "stolen boundary 0x1168C5 not on instruction boundary"
for a, mnem, ops in insns:
    if 0x1168C0 <= a < 0x1168C5:
        assert mnem != "call", f"call inside stolen span at {hex(a)}"
    if mnem.startswith("j") or mnem == "call":
        tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
        if tm:
            tgt = int(tm.group(1), 16)
            assert not (0x1168C0 < tgt < 0x1168C5), f"branch {hex(a)} -> interior {hex(tgt)}"

with open(os.path.join(tmpdir, "bytes.h"), "w", encoding="utf-8") as f:
    f.write(f"static const unsigned char ac_cave[{len(cave)}] = {{" + ",".join(f"0x{b:02X}" for b in cave) + "};\n")
    f.write(f"#define AC_SLOT_RESUME 0x{slot_resume:X}\n")

print(f"bytes + cfg-safety OK: ArrayClearOriginal (5B @ 0x1168C0, 0 calls/jumps in span), ArrayClearCave ({len(cave)}B, slot=0x{slot_resume:X}, pure SSE2)")
PY

cat > "$TMPDIR_WORK/harness.S" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl call_ac_checked
    .globl fake_ac_resume

# void call_ac_checked(void *fn /*rcx*/, void *a0 /*rdx*/, uint64_t index_dirty /*r8*/,
#                      uint64_t count_dirty /*r9*/, int *clobbered /*[rsp+0x28]*/)
call_ac_checked:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub  rsp, 0xE8              # 8*8 + 8 + 0xE8 = 0x130 (16B-aligned); [rsp..+0x1F] shadow, [+0x20..+0xBF] xmm6..15, [+0xC0..+0xDF] locals
    mov  r10, qword ptr [rsp + 0xE8 + 0x40 + 0x28]
    mov  qword ptr [rsp + 0xC0], r10
    mov  qword ptr [rsp + 0xC8], rsp

    movdqa xmmword ptr [rsp + 0x20], xmm6
    movdqa xmmword ptr [rsp + 0x30], xmm7
    movdqa xmmword ptr [rsp + 0x40], xmm8
    movdqa xmmword ptr [rsp + 0x50], xmm9
    movdqa xmmword ptr [rsp + 0x60], xmm10
    movdqa xmmword ptr [rsp + 0x70], xmm11
    movdqa xmmword ptr [rsp + 0x80], xmm12
    movdqa xmmword ptr [rsp + 0x90], xmm13
    movdqa xmmword ptr [rsp + 0xA0], xmm14
    movdqa xmmword ptr [rsp + 0xB0], xmm15

    # Load sentinel patterns into xmm6..xmm15
    lea  r11, [rip + .Lxmm_sentinels]
    movdqu xmm6,  xmmword ptr [r11 + 0x00]
    movdqu xmm7,  xmmword ptr [r11 + 0x10]
    movdqu xmm8,  xmmword ptr [r11 + 0x20]
    movdqu xmm9,  xmmword ptr [r11 + 0x30]
    movdqu xmm10, xmmword ptr [r11 + 0x40]
    movdqu xmm11, xmmword ptr [r11 + 0x50]
    movdqu xmm12, xmmword ptr [r11 + 0x60]
    movdqu xmm13, xmmword ptr [r11 + 0x70]
    movdqu xmm14, xmmword ptr [r11 + 0x80]
    movdqu xmm15, xmmword ptr [r11 + 0x90]

    mov  rax, rcx
    mov  rcx, rdx
    mov  rdx, r8
    mov  r8,  r9
    mov  rbx, 0x1111222233334444
    mov  rbp, 0x2222333344445555
    mov  rsi, 0x3333444455556666
    mov  rdi, 0x4444555566667777
    mov  r12, 0x5555666677778888
    mov  r13, 0x6666777788889999
    mov  r14, 0x777788889999AAAA
    mov  r15, 0x88889999AAAABBBB
    # Seed home space [rsp+0x08] with sentinel so slow-path replay of `mov [rsp+0x08], rbx` is observable
    mov  qword ptr [rsp + 0x08], 0
    call rax

    xor  r10d, r10d
    cmp  rsp, qword ptr [rsp + 0xC8]; jne .Lclob
    mov  rcx, 0x1111222233334444; cmp rbx, rcx; jne .Lclob
    mov  rcx, 0x2222333344445555; cmp rbp, rcx; jne .Lclob
    mov  rcx, 0x3333444455556666; cmp rsi, rcx; jne .Lclob
    mov  rcx, 0x4444555566667777; cmp rdi, rcx; jne .Lclob
    mov  rcx, 0x5555666677778888; cmp r12, rcx; jne .Lclob
    mov  rcx, 0x6666777788889999; cmp r13, rcx; jne .Lclob
    mov  rcx, 0x777788889999AAAA; cmp r14, rcx; jne .Lclob
    mov  rcx, 0x88889999AAAABBBB; cmp r15, rcx; jne .Lclob

    # Verify xmm6..xmm15 unchanged
    lea  r11, [rip + .Lxmm_sentinels]
    movdqu xmm0, xmmword ptr [r11 + 0x00]; pcmpeqb xmm0, xmm6;  pmovmskb eax, xmm0; cmp eax, 0xFFFF; jne .Lclob
    movdqu xmm0, xmmword ptr [r11 + 0x10]; pcmpeqb xmm0, xmm7;  pmovmskb eax, xmm0; cmp eax, 0xFFFF; jne .Lclob
    movdqu xmm0, xmmword ptr [r11 + 0x20]; pcmpeqb xmm0, xmm8;  pmovmskb eax, xmm0; cmp eax, 0xFFFF; jne .Lclob
    movdqu xmm0, xmmword ptr [r11 + 0x30]; pcmpeqb xmm0, xmm9;  pmovmskb eax, xmm0; cmp eax, 0xFFFF; jne .Lclob
    movdqu xmm0, xmmword ptr [r11 + 0x40]; pcmpeqb xmm0, xmm10; pmovmskb eax, xmm0; cmp eax, 0xFFFF; jne .Lclob
    movdqu xmm0, xmmword ptr [r11 + 0x50]; pcmpeqb xmm0, xmm11; pmovmskb eax, xmm0; cmp eax, 0xFFFF; jne .Lclob
    movdqu xmm0, xmmword ptr [r11 + 0x60]; pcmpeqb xmm0, xmm12; pmovmskb eax, xmm0; cmp eax, 0xFFFF; jne .Lclob
    movdqu xmm0, xmmword ptr [r11 + 0x70]; pcmpeqb xmm0, xmm13; pmovmskb eax, xmm0; cmp eax, 0xFFFF; jne .Lclob
    movdqu xmm0, xmmword ptr [r11 + 0x80]; pcmpeqb xmm0, xmm14; pmovmskb eax, xmm0; cmp eax, 0xFFFF; jne .Lclob
    movdqu xmm0, xmmword ptr [r11 + 0x90]; pcmpeqb xmm0, xmm15; pmovmskb eax, xmm0; cmp eax, 0xFFFF; jne .Lclob
    jmp  .Ldone
.Lclob:
    mov  r10d, 1
.Ldone:
    mov  r11, qword ptr [rsp + 0xC0]
    mov  dword ptr [r11], r10d

    movdqa xmm6,  xmmword ptr [rsp + 0x20]
    movdqa xmm7,  xmmword ptr [rsp + 0x30]
    movdqa xmm8,  xmmword ptr [rsp + 0x40]
    movdqa xmm9,  xmmword ptr [rsp + 0x50]
    movdqa xmm10, xmmword ptr [rsp + 0x60]
    movdqa xmm11, xmmword ptr [rsp + 0x70]
    movdqa xmm12, xmmword ptr [rsp + 0x80]
    movdqa xmm13, xmmword ptr [rsp + 0x90]
    movdqa xmm14, xmmword ptr [rsp + 0xA0]
    movdqa xmm15, xmmword ptr [rsp + 0xB0]
    add  rsp, 0xE8
    pop  r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

# fake_ac_resume: simulates RVA 0x1168C5 right after stolen `mov [rsp+0x08], rbx`.
# Captures rcx, rdx, r8, [rsp+0x08] (saved rbx), and increments hit counter.
.extern g_slow_cap
fake_ac_resume:
    lea  rax, [rip + g_slow_cap]
    mov  qword ptr [rax + 0x00], rcx
    mov  qword ptr [rax + 0x08], rdx
    mov  qword ptr [rax + 0x10], r8
    mov  r9,  qword ptr [rsp + 0x08]
    mov  qword ptr [rax + 0x18], r9
    inc  qword ptr [rax + 0x20]
    ret

.balign 16
.Lxmm_sentinels:
    .quad 0x0606060606060606, 0xF6F6F6F6F6F6F6F6
    .quad 0x0707070707070707, 0xF7F7F7F7F7F7F7F7
    .quad 0x0808080808080808, 0xF8F8F8F8F8F8F8F8
    .quad 0x0909090909090909, 0xF9F9F9F9F9F9F9F9
    .quad 0x0A0A0A0A0A0A0A0A, 0xFAFAFAFAFAFAFAFA
    .quad 0x0B0B0B0B0B0B0B0B, 0xFBFBFBFBFBFBFBFB
    .quad 0x0C0C0C0C0C0C0C0C, 0xFCFCFCFCFCFCFCFC
    .quad 0x0D0D0D0D0D0D0D0D, 0xFDFDFDFDFDFDFDFD
    .quad 0x0E0E0E0E0E0E0E0E, 0xFEFEFEFEFEFEFEFE
    .quad 0x0F0F0F0F0F0F0F0F, 0xFFFFFFFFFFFFFFFF
EOF

cat > "$TMPDIR_WORK/test_ac.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

extern void call_ac_checked(void *fn, void *a0, uint64_t index_dirty, uint64_t count_dirty, int *clobbered);
extern void fake_ac_resume(void);

uint64_t g_slow_cap[5];

typedef struct {
    uint8_t pad0[0x1A];
    uint8_t rank;
    uint8_t pad1[0x20 - 0x1B];
    uint8_t flags;          /* bit 1 (0x02) = fields_inited */
    uint8_t pad2[0x90 - 0x21];
    int32_t elem_size;
} FakeMonoClass;

typedef struct {
    FakeMonoClass *klass;
} FakeMonoVTable;

static uint8_t pattern_byte(size_t i) {
    uint8_t v = (uint8_t)((i * 37u + 13u) & 0xFFu);
    return v == 0 ? 0xA5 : v;
}

static int verify_clear(
    void *cave,
    uint8_t *backing,
    size_t arr_align_off,
    int32_t elem_size,
    int32_t index,
    int32_t count,
    size_t total_payload)
{
    FakeMonoClass klass;
    memset(&klass, 0, sizeof klass);
    klass.rank = 1;
    klass.flags = 0x02;
    klass.elem_size = elem_size;
    FakeMonoVTable vt = { &klass };

    uint8_t *arr = backing + arr_align_off;
    size_t hdr_guard = 64;
    size_t total_buf = hdr_guard + 0x20 + total_payload + 64;
    uint8_t *buf = arr - hdr_guard;
    for (size_t i = 0; i < total_buf; i++)
        buf[i] = pattern_byte(i);

    /* Write MonoArray header: [0x00]=vtable, [0x08..0x1F]=sentinel metadata */
    *(void **)(arr + 0x00) = &vt;
    uint8_t saved_hdr[0x20];
    memcpy(saved_hdr, arr, 0x20);

    void *handle_slot = arr;
    uint64_t prev_slow = g_slow_cap[4];
    int clob = 0;
    /* Pass dirty upper 32 bits in index and count to verify zero-extension! */
    uint64_t idx_arg = 0xDEAD000000000000ULL | (uint32_t)index;
    uint64_t cnt_arg = 0xBEEF000000000000ULL | (uint32_t)count;
    call_ac_checked(cave, &handle_slot, idx_arg, cnt_arg, &clob);

    if (clob) {
        fprintf(stderr, "FAIL ABI clobber: align=%zu elem=%d idx=%d cnt=%d\n", arr_align_off, elem_size, index, count);
        return 1;
    }
    if (g_slow_cap[4] != prev_slow) {
        fprintf(stderr, "FAIL unexpected slow fallback: align=%zu elem=%d idx=%d cnt=%d\n", arr_align_off, elem_size, index, count);
        return 1;
    }
    if (memcmp(arr, saved_hdr, 0x20) != 0) {
        fprintf(stderr, "FAIL MonoArray header corrupted: elem=%d idx=%d cnt=%d\n", elem_size, index, count);
        return 1;
    }

    size_t start_off = hdr_guard + 0x20 + (size_t)index * (size_t)elem_size;
    size_t byte_len  = (size_t)count * (size_t)elem_size;
    size_t end_off   = start_off + byte_len;

    for (size_t i = 0; i < total_buf; i++) {
        if (i >= hdr_guard && i < hdr_guard + 0x20)
            continue;
        uint8_t want = (i >= start_off && i < end_off) ? 0x00 : pattern_byte(i);
        if (buf[i] != want) {
            fprintf(stderr, "FAIL byte mismatch at buf[%zu] (arr_off=%zu): got 0x%02X want 0x%02X "
                            "(align=%zu elem=%d idx=%d cnt=%d bytes=%zu)\n",
                    i, i - hdr_guard, buf[i], want, arr_align_off, elem_size, index, count, byte_len);
            return 1;
        }
    }
    return 0;
}

static int verify_slow(
    const char *label,
    void *cave,
    void *a0,
    uint64_t idx_arg,
    uint64_t cnt_arg)
{
    uint64_t prev = g_slow_cap[4];
    g_slow_cap[0] = g_slow_cap[1] = g_slow_cap[2] = g_slow_cap[3] = 0;
    int clob = 0;
    call_ac_checked(cave, a0, idx_arg, cnt_arg, &clob);
    if (clob) {
        fprintf(stderr, "FAIL slow [%s]: ABI clobber\n", label);
        return 1;
    }
    if (g_slow_cap[4] != prev + 1) {
        fprintf(stderr, "FAIL slow [%s]: did not reach resume stub\n", label);
        return 1;
    }
    if (g_slow_cap[0] != (uintptr_t)a0 || g_slow_cap[1] != idx_arg || g_slow_cap[2] != cnt_arg) {
        fprintf(stderr, "FAIL slow [%s]: args altered (rcx=%#llx rdx=%#llx r8=%#llx)\n",
                label, (unsigned long long)g_slow_cap[0], (unsigned long long)g_slow_cap[1], (unsigned long long)g_slow_cap[2]);
        return 1;
    }
    if (g_slow_cap[3] != 0x1111222233334444ULL) {
        fprintf(stderr, "FAIL slow [%s]: stolen [rsp+8]=rbx mismatch (%#llx)\n",
                label, (unsigned long long)g_slow_cap[3]);
        return 1;
    }
    return 0;
}

int main(void) {
    uint8_t *exec = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!exec) return 1;
    memcpy(exec, ac_cave, sizeof ac_cave);
    uint64_t resume_addr = (uint64_t)(uintptr_t)&fake_ac_resume;
    memcpy(exec + AC_SLOT_RESUME, &resume_addr, 8);
    DWORD oldp;
    VirtualProtect(exec, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), exec, 4096);

    /* Aligned backing page with 64B guard headroom */
    uint8_t *page = (uint8_t *)VirtualAlloc(NULL, 65536, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!page) return 1;
    uint8_t *backing = page + 128; /* 128 is 16B-aligned */

    /* 1. Exhaustive byte lengths 0..1024 with elem_size=1 at ALL 16 alignment offsets (0..15)! */
    for (int sz = 0; sz <= 1024; sz++) {
        int max_idx = (sz <= 160 || (sz % 63) == 0) ? 16 : 2;
        for (int idx = 0; idx < max_idx; idx++) {
            if (verify_clear(exec, backing, 0, 1, idx, sz, (size_t)(idx + sz + 32)))
                return 1;
        }
    }

    /* 2. Sweep elem sizes 1, 2, 4, 8, 12, 16, 24 with BOTH 16B-aligned (0) and 8B-aligned (8) arr! */
    static const int elems[] = { 1, 2, 4, 8, 12, 16, 24 };
    static const int counts[] = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 15, 16, 17, 31, 32, 33, 43, 64, 127 };
    for (size_t ei = 0; ei < sizeof(elems)/sizeof(elems[0]); ei++) {
        int es = elems[ei];
        for (size_t align = 0; align <= 8; align += 8) {
            for (int idx = 0; idx <= 9; idx++) {
                for (size_t ci = 0; ci < sizeof(counts)/sizeof(counts[0]); ci++) {
                    int cnt = counts[ci];
                    size_t payload = (size_t)(idx + cnt + 8) * (size_t)es;
                    if (verify_clear(exec, backing, align, es, idx, cnt, payload))
                        return 1;
                }
            }
        }
    }

    /* 3. elem_size == 0 -> fast no-op ret (zero slow fallback, zero memory writes) */
    if (verify_clear(exec, backing, 0, 0, 5, 10, 128))
        return 1;

    /* 4. Slow-path fallbacks: all 9 edge conditions */
    FakeMonoClass k_ok;
    memset(&k_ok, 0, sizeof k_ok);
    k_ok.rank = 1; k_ok.flags = 0x02; k_ok.elem_size = 8;
    FakeMonoVTable vt_ok = { &k_ok };
    uint8_t *arr = backing;
    *(void **)(arr + 0x00) = &vt_ok;
    void *h_ok = arr;
    void *h_null = NULL;

    if (verify_slow("a0==NULL", exec, NULL, 0, 4)) return 1;
    if (verify_slow("*a0==NULL", exec, &h_null, 0, 4)) return 1;

    *(void **)(arr + 0x00) = NULL;
    if (verify_slow("vtable==NULL", exec, &h_ok, 0, 4)) return 1;

    FakeMonoVTable vt_null_klass = { NULL };
    *(void **)(arr + 0x00) = &vt_null_klass;
    if (verify_slow("klass==NULL", exec, &h_ok, 0, 4)) return 1;

    *(void **)(arr + 0x00) = &vt_ok;
    k_ok.rank = 0;
    if (verify_slow("rank==0", exec, &h_ok, 0, 4)) return 1;
    k_ok.rank = 1;

    k_ok.flags = 0x00;
    if (verify_slow("fields_inited==0", exec, &h_ok, 0, 4)) return 1;
    k_ok.flags = 0x02;

    if (verify_slow("index<0 (-1)", exec, &h_ok, (uint32_t)-1, 4)) return 1;
    if (verify_slow("index<0 (INT_MIN)", exec, &h_ok, 0x80000000U, 4)) return 1;
    if (verify_slow("count<0 (-1)", exec, &h_ok, 0, (uint32_t)-1)) return 1;
    if (verify_slow("count<0 (INT_MIN)", exec, &h_ok, 0, 0x80000000U)) return 1;

    k_ok.elem_size = -8;
    if (verify_slow("elem_size<0", exec, &h_ok, 0, 4)) return 1;

    VirtualFree(page, 0, MEM_RELEASE);
    VirtualFree(exec, 0, MEM_RELEASE);
    printf("ALL mono_array_clear native execution tests passed (sizes 0..1024, elems 1/2/4/8/12/16/24, aligned+unaligned, sentinels, 11 slow-path cases, GP+XMM6..15 ABI)!\n");
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -Werror -I"$TMPDIR_WORK" "$TMPDIR_WORK/test_ac.c" "$TMPDIR_WORK/harness.S" -o "$TMPDIR_WORK/test_ac.exe"
"$TMPDIR_WORK/test_ac.exe"
