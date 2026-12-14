#!/usr/bin/env bash
# Verification harness for MonoFastOpsPatches.WbarrierRangeCopy (Wave 5B):
# 1. mono_wbarrier_range.s assembles with 0 relocations to exact 328B cave with 5 8B-aligned slots.
# 2. MonoFastOpsPatches.cs arrays/constants match live mono-2.0-bdwgc.dll at RVA 0x26FFF0 (5B),
#    0x26E690 (mono_gc_dirty_range), 0x4E5470 (GC_dirty_inner), and assembled bytes (pure SSE2).
# 3. CFG-safety audit proves exact 5B boundary [0x26FFF0, 0x26FFF5), 0 calls and 0 interior
#    jump targets inside [0x26FFF0, 0x26FFF5).
# 4. Native C + ASM behavioral test exercises:
#    - Every single size 0..64 (all 65 sizes!) non-overlapping, unaligned offsets 0..15, sentinel
#      guard bytes, dirty upper 32 bits in r8, and ALL overlap shifts dest < src, dest > src, dest == src.
#    - size == 0 with dest == NULL, src == NULL (no deref, still dirty-checks dest).
#    - GC_incremental == 0 vs 1, dirty-page bit already set vs clear across all 64 bit positions
#      (asserting GC_dirty_inner called ONLY when clean and GC_incremental != 0, with rcx == dest).
#    - Slow-path fallbacks: size 65, 128, -1, INT32_MIN, and gc_strict_wbarriers == 1 (sizes 0/24/64),
#      verifying exact 5B replay ([rsp+8]==rbx), untouched rcx/rdx/r8, and untouched dest buffer.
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

as --64 "$DIR/mono_wbarrier_range.s" -o "$TMPDIR_WORK/wbr.o"
relocs=$(objdump -r "$TMPDIR_WORK/wbr.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: mono_wbarrier_range.s produced relocations"; objdump -r "$TMPDIR_WORK/wbr.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/wbr.o" "$TMPDIR_WORK/wbr.bin"
nm -n "$TMPDIR_WORK/wbr.o" > "$TMPDIR_WORK/wbr.syms"

"$PY" - "$DIR/../../Client/NativePatches/MonoFastOpsPatches.cs" "$DLL" "$TMPDIR_WORK/wbr.bin" "$TMPDIR_WORK/wbr.syms" "$TMPDIR_WORK" <<'PY'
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

assert extract_const("WbarrierRangeRva") == 0x26FFF0
assert extract_const("WbarrierRangeResumeRva") == 0x26FFF5
assert extract_const("GcStrictWbarriersRva") == 0x75488C
assert extract_const("GcIncrementalRva") == 0x74DCA4
assert extract_const("GcDirtyPagesRva") == 0x7B5680
assert extract_const("GcDirtyInnerRva") == 0x4E5470

syms = {}
for ln in open(syms_path, encoding="utf-8"):
    p = ln.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

raw = open(bin_path, "rb").read()
base_sym = syms["wbarrier_range_cave"]
cave = raw[base_sym:syms["wbarrier_range_cave_end"]]
slots = (
    syms["wbarrier_range_slot_strict"] - base_sym,
    syms["wbarrier_range_slot_gc_inc"] - base_sym,
    syms["wbarrier_range_slot_dirty_pages"] - base_sym,
    syms["wbarrier_range_slot_gc_dirty_inner"] - base_sym,
    syms["wbarrier_range_slot_resume"] - base_sym,
)
assert len(cave) == 328, f"cave len {len(cave)} != 328"
assert slots == (0x120, 0x128, 0x130, 0x138, 0x140) and all(x % 8 == 0 for x in slots)
assert extract_const("WbarrierRangeStrictSlot") == slots[0]
assert extract_const("WbarrierRangeGcIncSlot") == slots[1]
assert extract_const("WbarrierRangeDirtyPagesSlot") == slots[2]
assert extract_const("WbarrierRangeGcDirtyInnerSlot") == slots[3]
assert extract_const("WbarrierRangeResumeSlot") == slots[4]

assert extract_array("WbarrierRangeCave") == cave, "WbarrierRangeCave mismatch vs assembled mono_wbarrier_range.s"

# Verify pure SSE2 (no AVX/VEX/EVEX instructions) in cave code before literal slots.
cave_dis = subprocess.check_output(
    ["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", os.path.join(tmpdir, "wbr.bin")],
    text=True,
)
for ln in cave_dis.splitlines():
    m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)', ln)
    if m and int(m.group(1), 16) < slots[0]:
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

orig_cs = extract_array("WbarrierRangeOriginal")
assert len(orig_cs) == 5
assert read_rva(0x26FFF0, 5) == orig_cs == bytes([0x48, 0x89, 0x5C, 0x24, 0x08]), "WbarrierRangeOriginal mismatch vs mono-2.0-bdwgc.dll"
assert read_rva(0x26FFF5, 5) == bytes([0x57, 0x48, 0x83, 0xEC, 0x20]), "resume instructions at 0x26FFF5 mismatch"

# Verify all 4 target global/function RVAs directly from live mono_gc_dirty_range & GC_dirty_inner!
def check_rel32(rva, opcode, tail, want_rva, label):
    b = read_rva(rva, len(opcode) + tail)
    assert b[:len(opcode)] == opcode, f"{label}: opcode mismatch at 0x{rva:X}"
    disp = struct.unpack_from("<i", b, len(opcode))[0]
    got = rva + len(opcode) + tail + disp
    assert got == want_rva, f"{label}: got RVA 0x{got:X}, want 0x{want_rva:X}"

check_rel32(0x26E69A, b"\x83\x3D", 5, 0x75488C, "gc_strict_wbarriers")
check_rel32(0x26E6EC, b"\x83\x3D", 5, 0x74DCA4, "GC_incremental")
check_rel32(0x26E6FF, b"\xE9",     4, 0x4E5470, "GC_dirty_inner")
check_rel32(0x4E5473, b"\x4C\x8D\x0D", 4, 0x7B5680, "GC_arrays._dirty_pages")

# Verify .pdata SizeOfProlog >= 5B stolen span
dd_off = opt + 112 + 3 * 8
pdata_rva, pdata_sz = struct.unpack_from("<II", d, dd_off)
pdata = read_rva(pdata_rva, pdata_sz)
prolog_sz = None
for i in range(0, len(pdata), 12):
    fb, fe, uw = struct.unpack_from("<III", pdata, i)
    if fb <= 0x26FFF0 < fe:
        prolog_sz = read_rva(uw + 1, 1)[0]
        assert fb == 0x26FFF0 and (fe - fb) == 45, f"unexpected .pdata bounds 0x{fb:X}..0x{fe:X}"
        break
assert prolog_sz is not None and 5 <= prolog_sz, f"stolen 5B exceeds .pdata SizeOfProlog {prolog_sz}"

# CFG audit across entire 45B mono_gc_wbarrier_range_copy (0x26FFF0..0x27001D)
fn_bin = os.path.join(tmpdir, "wb_fn.bin")
open(fn_bin, "wb").write(read_rva(0x26FFF0, 45))
dis = subprocess.check_output(
    ["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", "--adjust-vma=0x26FFF0", fn_bin],
    text=True,
)
insns = []
for ln in dis.splitlines():
    m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)(?:\s+(.*))?$', ln)
    if m:
        insns.append((int(m.group(1), 16), m.group(2), m.group(3) or ""))
addrs = {a for a, _, _ in insns}
assert 0x26FFF0 in addrs and 0x26FFF5 in addrs, "stolen boundary 0x26FFF5 not on instruction boundary"
for a, mnem, ops in insns:
    if 0x26FFF0 <= a < 0x26FFF5:
        assert mnem != "call", f"call inside stolen span at {hex(a)}"
    if mnem.startswith("j") or mnem == "call":
        tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
        if tm:
            tgt = int(tm.group(1), 16)
            assert not (0x26FFF0 < tgt < 0x26FFF5), f"branch {hex(a)} -> interior {hex(tgt)}"

with open(os.path.join(tmpdir, "bytes.h"), "w", encoding="utf-8") as f:
    f.write(f"static const unsigned char wb_cave[{len(cave)}] = {{" + ",".join(f"0x{b:02X}" for b in cave) + "};\n")
    f.write(f"#define WB_SLOT_STRICT      0x{slots[0]:X}\n")
    f.write(f"#define WB_SLOT_GC_INC      0x{slots[1]:X}\n")
    f.write(f"#define WB_SLOT_DIRTY_PAGES 0x{slots[2]:X}\n")
    f.write(f"#define WB_SLOT_DIRTY_INNER 0x{slots[3]:X}\n")
    f.write(f"#define WB_SLOT_RESUME      0x{slots[4]:X}\n")

print(f"bytes + cfg-safety OK: WbarrierRangeOriginal (5B @ 0x26FFF0, 0 calls/jumps in span), WbarrierRangeCave ({len(cave)}B, 5 slots + 4 live RVAs verified, pure SSE2)")
PY

cat > "$TMPDIR_WORK/harness.S" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl call_wb_checked
    .globl fake_wb_resume

# void call_wb_checked(void *fn /*rcx*/, void *dest /*rdx*/, const void *src /*r8*/,
#                      uint64_t size_dirty /*r9*/, int *clobbered /*[rsp+0x28]*/)
call_wb_checked:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub  rsp, 0xE8              # 8*8 + 8 + 0xE8 = 0x130 (16B-aligned)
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

# fake_wb_resume: simulates RVA 0x26FFF5 right after stolen `mov [rsp+0x08], rbx`.
.extern g_slow_cap
fake_wb_resume:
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

cat > "$TMPDIR_WORK/test_wbr.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

extern void call_wb_checked(void *fn, void *dest, const void *src, uint64_t size_dirty, int *clobbered);
extern void fake_wb_resume(void);

uint64_t g_slow_cap[5];
static int g_dirty_calls = 0;
static void *g_dirty_last_arg = NULL;

static void __attribute__((ms_abi)) fake_gc_dirty_inner(void *p) {
    g_dirty_calls++;
    g_dirty_last_arg = p;
}

static uint64_t page_word_idx(const void *p) {
    return (((uintptr_t)p >> 12) & 0x1FFFFFULL) >> 6;
}

static uint64_t page_bit_mask(const void *p) {
    return 1ULL << ((((uintptr_t)p >> 12) & 0x1FFFFFULL) & 63ULL);
}

static int verify_slow(
    const char *label,
    void *cave,
    void *dest,
    const void *src,
    uint64_t size_arg)
{
    uint64_t prev_slow = g_slow_cap[4];
    int prev_dirty = g_dirty_calls;
    g_slow_cap[0] = g_slow_cap[1] = g_slow_cap[2] = g_slow_cap[3] = 0;
    int clob = 0;
    call_wb_checked(cave, dest, src, size_arg, &clob);
    if (clob) { fprintf(stderr, "FAIL slow [%s]: ABI clobber\n", label); return 1; }
    if (g_slow_cap[4] != prev_slow + 1) { fprintf(stderr, "FAIL slow [%s]: did not reach resume\n", label); return 1; }
    if (g_dirty_calls != prev_dirty) { fprintf(stderr, "FAIL slow [%s]: unexpected dirty call\n", label); return 1; }
    if (g_slow_cap[0] != (uintptr_t)dest || g_slow_cap[1] != (uintptr_t)src || g_slow_cap[2] != size_arg) {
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
    uint64_t *bitmap = (uint64_t *)VirtualAlloc(NULL, 32768 * 8, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!exec || !bitmap) return 1;

    int32_t g_strict = 0;
    int32_t g_gc_inc = 1;

    memcpy(exec, wb_cave, sizeof wb_cave);
    uint64_t v;
    v = (uint64_t)(uintptr_t)&g_strict;             memcpy(exec + WB_SLOT_STRICT, &v, 8);
    v = (uint64_t)(uintptr_t)&g_gc_inc;             memcpy(exec + WB_SLOT_GC_INC, &v, 8);
    v = (uint64_t)(uintptr_t)bitmap;                memcpy(exec + WB_SLOT_DIRTY_PAGES, &v, 8);
    v = (uint64_t)(uintptr_t)&fake_gc_dirty_inner;  memcpy(exec + WB_SLOT_DIRTY_INNER, &v, 8);
    v = (uint64_t)(uintptr_t)&fake_wb_resume;       memcpy(exec + WB_SLOT_RESUME, &v, 8);

    DWORD oldp;
    VirtualProtect(exec, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), exec, 4096);

    int clob = 0;

    /* 1. Every single size 0..64 non-overlapping across alignments 0..15, dirty upper r8 bits,
          sentinel guard bytes, GC_incremental=0 and GC_incremental=1 (clean & already-dirty)! */
    uint8_t src_buf[256];
    uint8_t dst_buf[256];
    uint8_t dst_orig[256];
    for (int sz = 0; sz <= 64; sz++) {
        for (int off = 0; off < 16; off++) {
            for (int i = 0; i < 256; i++) {
                src_buf[i] = (uint8_t)(0x10 + ((i * 29 + sz * 7) & 0xEF));
                dst_buf[i] = (uint8_t)(0xA5 ^ (i & 0xFF));
            }
            memcpy(dst_orig, dst_buf, 256);
            uint8_t *dst = dst_buf + 32 + off;
            uint8_t *src = src_buf + 32 + ((off * 3) & 15);
            uint64_t size_arg = 0xCAFE000000000000ULL | (uint32_t)sz;

            /* 1a. GC_incremental == 0 -> never calls GC_dirty_inner */
            g_strict = 0; g_gc_inc = 0;
            bitmap[page_word_idx(dst)] = 0;
            g_dirty_calls = 0; g_dirty_last_arg = NULL;
            call_wb_checked(exec, dst, src, size_arg, &clob);
            if (clob || g_dirty_calls != 0 || g_slow_cap[4] != 0) {
                fprintf(stderr, "FAIL non-overlap incr=0 sz=%d off=%d clob=%d dirty=%d\n", sz, off, clob, g_dirty_calls);
                return 1;
            }
            if (memcmp(dst, src, (size_t)sz) != 0) {
                fprintf(stderr, "FAIL copy mismatch sz=%d off=%d\n", sz, off);
                return 1;
            }
            /* Check sentinel guard bytes before and after [dst, dst+sz) */
            if (memcmp(dst_buf, dst_orig, (size_t)(dst - dst_buf)) != 0 ||
                memcmp(dst + sz, dst_orig + (dst - dst_buf) + sz, (size_t)(256 - (dst - dst_buf) - sz)) != 0) {
                fprintf(stderr, "FAIL sentinel clobbered sz=%d off=%d\n", sz, off);
                return 1;
            }

            /* 1b. GC_incremental == 1, clean bit -> calls GC_dirty_inner ONCE with dst */
            memcpy(dst_buf, dst_orig, 256);
            g_gc_inc = 1;
            bitmap[page_word_idx(dst)] = ~page_bit_mask(dst);
            g_dirty_calls = 0; g_dirty_last_arg = NULL;
            call_wb_checked(exec, dst, src, size_arg, &clob);
            if (clob || g_dirty_calls != 1 || g_dirty_last_arg != dst || memcmp(dst, src, (size_t)sz) != 0) {
                fprintf(stderr, "FAIL clean page sz=%d off=%d calls=%d arg=%p want=%p\n",
                        sz, off, g_dirty_calls, g_dirty_last_arg, (void *)dst);
                return 1;
            }

            /* 1c. GC_incremental == 1, already-dirty bit -> skips GC_dirty_inner */
            memcpy(dst_buf, dst_orig, 256);
            bitmap[page_word_idx(dst)] = page_bit_mask(dst);
            g_dirty_calls = 0; g_dirty_last_arg = NULL;
            call_wb_checked(exec, dst, src, size_arg, &clob);
            if (clob || g_dirty_calls != 0 || memcmp(dst, src, (size_t)sz) != 0) {
                fprintf(stderr, "FAIL dirty page sz=%d off=%d calls=%d\n", sz, off, g_dirty_calls);
                return 1;
            }
        }
    }

    /* 2. Exhaustive OVERLAP test: every size 0..64 and EVERY shift delta in [-sz..+sz]
          covering dest < src, dest == src, and dest > src! */
    uint8_t ov_got[256], ov_ref[256];
    g_strict = 0; g_gc_inc = 1;
    bitmap[page_word_idx(ov_got)] = page_bit_mask(ov_got);
    bitmap[page_word_idx(ov_got + 255)] = page_bit_mask(ov_got + 255);
    for (int sz = 0; sz <= 64; sz++) {
        for (int delta = -sz; delta <= sz; delta++) {
            for (int i = 0; i < 256; i++)
                ov_got[i] = ov_ref[i] = (uint8_t)((i * 41 + sz * 3 + 17) & 0xFF);
            uint8_t *src = ov_got + 96;
            uint8_t *dst = src + delta;
            memmove(ov_ref + 96 + delta, ov_ref + 96, (size_t)sz);
            g_dirty_calls = 0;
            call_wb_checked(exec, dst, src, 0x5555000000000000ULL | (uint32_t)sz, &clob);
            if (clob || memcmp(ov_got, ov_ref, 256) != 0) {
                fprintf(stderr, "FAIL overlap sz=%d delta=%d clob=%d\n", sz, delta, clob);
                return 1;
            }
        }
    }

    /* 3. size == 0 with dest == NULL, src == NULL -> no deref, still dirty-checks page 0 */
    g_strict = 0; g_gc_inc = 1;
    bitmap[0] = ~1ULL;
    g_dirty_calls = 0; g_dirty_last_arg = (void *)1;
    call_wb_checked(exec, NULL, NULL, 0, &clob);
    if (clob || g_dirty_calls != 1 || g_dirty_last_arg != NULL) {
        fprintf(stderr, "FAIL size==0 NULL: clob=%d calls=%d arg=%p\n", clob, g_dirty_calls, g_dirty_last_arg);
        return 1;
    }
    bitmap[0] = 1ULL;
    g_dirty_calls = 0;
    call_wb_checked(exec, NULL, NULL, 0, &clob);
    if (clob || g_dirty_calls != 0) {
        fprintf(stderr, "FAIL size==0 NULL dirty: calls=%d\n", g_dirty_calls);
        return 1;
    }

    /* 4. All 64 bit positions (0..63) across 64 contiguous pages */
    uint8_t *pages = (uint8_t *)VirtualAlloc(NULL, 64 * 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!pages) return 1;
    uint8_t sample[32];
    for (int i = 0; i < 32; i++) sample[i] = (uint8_t)(0x30 + i);
    for (int p = 0; p < 64; p++) {
        uint8_t *dst = pages + p * 4096 + (p * 16);
        uint64_t wi = page_word_idx(dst);
        uint64_t bm = page_bit_mask(dst);
        bitmap[wi] = ~bm;
        g_dirty_calls = 0; g_dirty_last_arg = NULL;
        call_wb_checked(exec, dst, sample, 24, &clob);
        if (clob || g_dirty_calls != 1 || g_dirty_last_arg != dst || memcmp(dst, sample, 24) != 0) {
            fprintf(stderr, "FAIL 64-page bit=%d clean\n", p);
            return 1;
        }
        bitmap[wi] = bm;
        memset(dst, 0xCC, 24);
        g_dirty_calls = 0;
        call_wb_checked(exec, dst, sample, 24, &clob);
        if (clob || g_dirty_calls != 0 || memcmp(dst, sample, 24) != 0) {
            fprintf(stderr, "FAIL 64-page bit=%d dirty\n", p);
            return 1;
        }
    }
    VirtualFree(pages, 0, MEM_RELEASE);

    /* 5. Slow-path fallbacks: size 65, 128, -1, INT32_MIN, and gc_strict_wbarriers == 1 (sizes 0, 24, 64) */
    memset(dst_buf, 0xEE, sizeof dst_buf);
    memset(dst_orig, 0xEE, sizeof dst_orig);
    g_strict = 0; g_gc_inc = 1;
    if (verify_slow("size==65", exec, dst_buf, src_buf, 65)) return 1;
    if (verify_slow("size==128", exec, dst_buf, src_buf, 128)) return 1;
    if (verify_slow("size==-1", exec, dst_buf, src_buf, 0xFFFFFFFFULL)) return 1;
    if (verify_slow("size==INT_MIN", exec, dst_buf, src_buf, 0x80000000ULL)) return 1;

    g_strict = 1;
    if (verify_slow("strict=1 sz=0", exec, dst_buf, src_buf, 0)) return 1;
    if (verify_slow("strict=1 sz=24", exec, dst_buf, src_buf, 24)) return 1;
    if (verify_slow("strict=1 sz=64", exec, dst_buf, src_buf, 64)) return 1;

    /* Confirm cave did NOT touch dst_buf before jumping to slow path */
    if (memcmp(dst_buf, dst_orig, sizeof dst_buf) != 0) {
        fprintf(stderr, "FAIL slow-path mutated dst_buf before resume!\n");
        return 1;
    }

    VirtualFree(bitmap, 0, MEM_RELEASE);
    VirtualFree(exec, 0, MEM_RELEASE);
    printf("ALL mono_wbarrier_range native execution tests passed (all 65 sizes 0..64, all overlap deltas, 64-page bits, NULL/0, 7 slow-path cases, GP+XMM6..15 ABI)!\n");
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -Werror -I"$TMPDIR_WORK" "$TMPDIR_WORK/test_wbr.c" "$TMPDIR_WORK/harness.S" -o "$TMPDIR_WORK/test_wbr.exe"
"$TMPDIR_WORK/test_wbr.exe"
