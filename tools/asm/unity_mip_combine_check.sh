#!/usr/bin/env bash
# Verification harness for UnityMipStreamingPatch::Unity.MipCombine
# (tools/asm/unity_mip_combine.s @ RVA 0x6696FF + Native/mipcombine.c).
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_mip_combine.s" -o "$TMPDIR_WORK/mc.o"
objcopy -O binary -j .text "$TMPDIR_WORK/mc.o" "$TMPDIR_WORK/mc.bin"
nm -n "$TMPDIR_WORK/mc.o" > "$TMPDIR_WORK/mc.syms"

"$PY" - "$DIR/../../Client/NativePatches/UnityMipStreamingPatch.cs" "$DLL" "$TMPDIR_WORK/mc.bin" "$TMPDIR_WORK/mc.syms" "$TMPDIR_WORK/fn.bin" "$TMPDIR_WORK/bytes.h" <<'PY'
import re, struct, sys

cs_path, dll_path, bin_path, syms_path, fn_out, out_h = sys.argv[1:]
src = open(cs_path, encoding="utf-8").read()

def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name}"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+(?:long|int)\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f"missing const {name}"
    return int(m.group(1), 16)

assert extract_const("CombineRva") == 0x6696FF
assert extract_const("CombineLoop3Rva") == 0x669923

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

orig = extract_array("CombineOriginal")
assert len(orig) == 13
assert read_rva(0x6696FF, 13) == orig, "RVA 0x6696FF mismatch against UnityPlayer.dll"

# Verify Loop 3 landing instructions at 0x669923:
#   0x669923: mov r12, qword ptr [rsp+0x48]  (4C 8B 64 24 48)
#   0x669928: mov rsi, qword ptr [rsp+0x40]  (48 8B 74 24 40)
loop3_landing = bytes([0x4C, 0x8B, 0x64, 0x24, 0x48, 0x48, 0x8B, 0x74, 0x24, 0x40])
assert read_rva(0x669923, len(loop3_landing)) == loop3_landing, "RVA 0x669923 Loop 3 landing mismatch"

# Dump full TextureStreamingCombineDesiredMipLevels (0x669600..0x6699E1) for CFG audit
open(fn_out, "wb").write(read_rva(0x669600, 0x6699E1 - 0x669600))

syms = {}
for line in open(syms_path):
    p = line.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

end_off = syms["mip_combine_end"]
fn_slot = syms["fn_slot"]
loop3_slot = syms["loop3_slot"]
assert fn_slot % 8 == 0 and loop3_slot % 8 == 0
assert fn_slot == extract_const("CombineFnSlot")
assert loop3_slot == extract_const("CombineLoop3Slot")

raw = open(bin_path, "rb").read()
assert all(b == 0x90 for b in raw[end_off:]), "unexpected non-NOP padding"
routine = raw[:end_off]
cs_routine = extract_array("CombineRoutine")
assert cs_routine == routine, (
    f"CombineRoutine mismatch: cs={len(cs_routine)}B asm={len(routine)}B\n"
    f"  cs:  {cs_routine.hex(' ')}\n"
    f"  asm: {routine.hex(' ')}"
)

with open(out_h, "w") as f:
    f.write(f"#define CAVE_LEN {len(routine)}\n")
    f.write(f"#define FN_SLOT {fn_slot}\n")
    f.write(f"#define LOOP3_SLOT {loop3_slot}\n")
    f.write("static const unsigned char CAVE_BYTES[] = {" + ",".join(f"0x{b:02X}" for b in routine) + "};\n")

print(f"bytes OK: MipCombine (13B @ 0x6696FF, {len(routine)}B trampoline -> 0x669923 landing) matches UnityPlayer.dll & UnityMipStreamingPatch.cs")
PY

objdump -D -b binary -m i386:x86-64 -M intel --adjust-vma=0x669600 "$TMPDIR_WORK/fn.bin" > "$TMPDIR_WORK/fn.dis"
"$PY" - "$TMPDIR_WORK/fn.dis" <<'PY'
import re, sys

insns = []
for ln in open(sys.argv[1], encoding="utf-8"):
    m = re.match(r'^\s*([0-9a-f]+):\s+([0-9a-f ]+?)\t(\S+)(?:\s+(.*))?$', ln)
    if m:
        insns.append((int(m.group(1), 16), m.group(3), m.group(4) or ""))

addrs = {a for a, _, _ in insns}
patch_lo, patch_hi, loop3 = 0x6696FF, 0x66970C, 0x669923
assert patch_lo in addrs and patch_hi in addrs and loop3 in addrs, (
    f"non-instruction boundary: patch_lo={hex(patch_lo)}({patch_lo in addrs}) "
    f"patch_hi={hex(patch_hi)}({patch_hi in addrs}) loop3={hex(loop3)}({loop3 in addrs})"
)

entry_jumps = []
checked = 0
for a, mnem, ops in insns:
    if mnem.startswith("j") or mnem == "call":
        tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
        if tm:
            checked += 1
            tgt = int(tm.group(1), 16)
            assert not (patch_lo < tgt < patch_hi), (
                f"branch from {hex(a)} enters overwritten patch interior ({hex(patch_lo)}, {hex(patch_hi)}) at {hex(tgt)}"
            )
            if a < patch_lo or a >= loop3:
                assert not (patch_lo < tgt < loop3), (
                    f"external branch from {hex(a)} enters bypassed Loop 2 ({hex(patch_lo)}, {hex(loop3)}) at {hex(tgt)}"
                )
            if tgt == patch_lo:
                entry_jumps.append(hex(a))

assert checked >= 20, f"expected >=20 direct branches in TextureStreamingCombineDesiredMipLevels, saw {checked}"
assert len(entry_jumps) >= 1, f"expected >=1 entry jump to 0x6696FF, saw {entry_jumps}"
print(f"cfg-safety OK [TextureStreamingCombineDesiredMipLevels]: exact boundaries [0x6696FF, 0x66970C) -> 0x669923, 0 external jumps into (0x6696FF, 0x669923) across {checked} branches, entry jumps from {entry_jumps}")
PY

cat > "$TMPDIR_WORK/harness.s" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl run_combine_cave_asm
    .globl loop3_stub

# int run_combine_cave_asm(void *cave /*rcx*/, void *results /*rdx*/, void *data /*r8*/)
# Simulates UnityPlayer!TextureStreamingCombineDesiredMipLevels entry at RVA 0x6696FF:
#   rsp % 16 == 0, rbx == 0, r11 == results*, r13 == data*, r12/r14/r15/rsi/rdi sentinels,
#   saved stack slots [rsp+0x40]/[rsp+0x48] seeded, xmm2 == 0.0f, xmm6..xmm15 seeded (pure SSE2).
# Returns 0 on full ABI/register/stack/xmm2 preservation, negative error code otherwise.
run_combine_cave_asm:
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    sub  rsp, 0x108         # 8 pushes (64B) + ret (8B) + 0x108 (264B) = 336B -> rsp % 16 == 0!
    movdqu [rsp + 0x60], xmm6
    movdqu [rsp + 0x70], xmm7
    movdqu [rsp + 0x80], xmm8
    movdqu [rsp + 0x90], xmm9
    movdqu [rsp + 0xA0], xmm10
    movdqu [rsp + 0xB0], xmm11
    movdqu [rsp + 0xC0], xmm12
    movdqu [rsp + 0xD0], xmm13
    movdqu [rsp + 0xE0], xmm14
    movdqu [rsp + 0xF0], xmm15
    # Seed Unity's saved rsi ([rsp+0x40]) and saved r12 ([rsp+0x48]) stack slots + expected r11/r13
    mov  rax, 0x4040404040404040
    mov  qword ptr [rsp + 0x40], rax
    mov  rax, 0x4848484848484848
    mov  qword ptr [rsp + 0x48], rax
    mov  qword ptr [rsp + 0x50], rdx
    mov  qword ptr [rsp + 0x58], r8
    mov  rbp, rsp
    xor  ebx, ebx
    mov  r11, rdx
    mov  r13, r8
    mov  rsi, 0x5151515151515151
    mov  rdi, 0xD1D1D1D1D1D1D1D1
    mov  r12, 0x1212121212121212
    mov  r14, 0x1414141414141414
    mov  r15, 0x1515151515151515
    xorps xmm2, xmm2
    lea  r9, [rip + mc_xmm_sentinels]
    movdqu xmm6,  [r9 + 0x00]
    movdqu xmm7,  [r9 + 0x10]
    movdqu xmm8,  [r9 + 0x20]
    movdqu xmm9,  [r9 + 0x30]
    movdqu xmm10, [r9 + 0x40]
    movdqu xmm11, [r9 + 0x50]
    movdqu xmm12, [r9 + 0x60]
    movdqu xmm13, [r9 + 0x70]
    movdqu xmm14, [r9 + 0x80]
    movdqu xmm15, [r9 + 0x90]
    jmp  rcx

loop3_stub:
    xor  eax, eax
    cmp  rbp, rsp
    jne  .Lerr_rsp
    test rbx, rbx
    jnz  .Lerr_rbx
    cmp  r11, qword ptr [rsp + 0x50]
    jne  .Lerr_r11
    cmp  r13, qword ptr [rsp + 0x58]
    jne  .Lerr_r13
    mov  rcx, 0x1212121212121212
    cmp  r12, rcx
    jne  .Lerr_r12
    mov  rcx, 0x1414141414141414
    cmp  r14, rcx
    jne  .Lerr_r14
    mov  rcx, 0x1515151515151515
    cmp  r15, rcx
    jne  .Lerr_r15
    mov  rcx, 0x5151515151515151
    cmp  rsi, rcx
    jne  .Lerr_rsi
    mov  rcx, 0xD1D1D1D1D1D1D1D1
    cmp  rdi, rcx
    jne  .Lerr_rdi
    mov  rcx, 0x4040404040404040
    cmp  qword ptr [rsp + 0x40], rcx
    jne  .Lerr_slot40
    mov  rcx, 0x4848484848484848
    cmp  qword ptr [rsp + 0x48], rcx
    jne  .Lerr_slot48
    # Verify xmm2 == +0.0f (all 128 bits zero) using pure SSE2 (no SSE4.1 ptest)
    pxor     xmm0, xmm0
    pcmpeqb  xmm0, xmm2
    pmovmskb ecx, xmm0
    cmp      ecx, 0xFFFF
    jne      .Lerr_xmm2
    # Verify callee-saved xmm6..xmm15 untouched using pure SSE2
    lea      r9, [rip + mc_xmm_sentinels]
    movdqa   xmm0, xmm6;  movdqu xmm1, [r9 + 0x00]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm6
    movdqa   xmm0, xmm7;  movdqu xmm1, [r9 + 0x10]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm7
    movdqa   xmm0, xmm8;  movdqu xmm1, [r9 + 0x20]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm8
    movdqa   xmm0, xmm9;  movdqu xmm1, [r9 + 0x30]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm9
    movdqa   xmm0, xmm10; movdqu xmm1, [r9 + 0x40]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm10
    movdqa   xmm0, xmm11; movdqu xmm1, [r9 + 0x50]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm11
    movdqa   xmm0, xmm12; movdqu xmm1, [r9 + 0x60]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm12
    movdqa   xmm0, xmm13; movdqu xmm1, [r9 + 0x70]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm13
    movdqa   xmm0, xmm14; movdqu xmm1, [r9 + 0x80]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm14
    movdqa   xmm0, xmm15; movdqu xmm1, [r9 + 0x90]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm15
    jmp  .Ldone

.Lerr_rsp:    mov eax, -1;  jmp .Ldone
.Lerr_rbx:    mov eax, -2;  jmp .Ldone
.Lerr_r11:    mov eax, -3;  jmp .Ldone
.Lerr_r13:    mov eax, -4;  jmp .Ldone
.Lerr_r12:    mov eax, -5;  jmp .Ldone
.Lerr_r14:    mov eax, -6;  jmp .Ldone
.Lerr_r15:    mov eax, -7;  jmp .Ldone
.Lerr_rsi:    mov eax, -8;  jmp .Ldone
.Lerr_rdi:    mov eax, -9;  jmp .Ldone
.Lerr_slot40: mov eax, -10; jmp .Ldone
.Lerr_slot48: mov eax, -11; jmp .Ldone
.Lerr_xmm2:   mov eax, -12; jmp .Ldone
.Lerr_xmm6:   mov eax, -13; jmp .Ldone
.Lerr_xmm7:   mov eax, -14; jmp .Ldone
.Lerr_xmm8:   mov eax, -15; jmp .Ldone
.Lerr_xmm9:   mov eax, -16; jmp .Ldone
.Lerr_xmm10:  mov eax, -17; jmp .Ldone
.Lerr_xmm11:  mov eax, -18; jmp .Ldone
.Lerr_xmm12:  mov eax, -19; jmp .Ldone
.Lerr_xmm13:  mov eax, -20; jmp .Ldone
.Lerr_xmm14:  mov eax, -21; jmp .Ldone
.Lerr_xmm15:  mov eax, -22; jmp .Ldone

.Ldone:
    movdqu xmm6,  [rsp + 0x60]
    movdqu xmm7,  [rsp + 0x70]
    movdqu xmm8,  [rsp + 0x80]
    movdqu xmm9,  [rsp + 0x90]
    movdqu xmm10, [rsp + 0xA0]
    movdqu xmm11, [rsp + 0xB0]
    movdqu xmm12, [rsp + 0xC0]
    movdqu xmm13, [rsp + 0xD0]
    movdqu xmm14, [rsp + 0xE0]
    movdqu xmm15, [rsp + 0xF0]
    add  rsp, 0x108
    pop  r15
    pop  r14
    pop  r13
    pop  r12
    pop  rdi
    pop  rsi
    pop  rbp
    pop  rbx
    ret

    .data
    .balign 16
mc_xmm_sentinels:
    .quad 0x0606060606060606, 0x6060606060606060
    .quad 0x0707070707070707, 0x7070707070707070
    .quad 0x0808080808080808, 0x8080808080808080
    .quad 0x0909090909090909, 0x9090909090909090
    .quad 0x0A0A0A0A0A0A0A0A, 0xA0A0A0A0A0A0A0A0
    .quad 0x0B0B0B0B0B0B0B0B, 0xB0B0B0B0B0B0B0B0
    .quad 0x0C0C0C0C0C0C0C0C, 0xC0C0C0C0C0C0C0C0
    .quad 0x0D0D0D0D0D0D0D0D, 0xD0D0D0D0D0D0D0D0
    .quad 0x0E0E0E0E0E0E0E0E, 0xE0E0E0E0E0E0E0E0
    .quad 0x0F0F0F0F0F0F0F0F, 0xF0F0F0F0F0F0F0F0
EOF

cat > "$TMPDIR_WORK/test_mc.c" <<'EOF'
#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#include "bytes.h"

extern int run_combine_cave_asm(void *cave, void *results, void *data);
extern void loop3_stub(void);

extern void EngineFixesCombineMipBatchesAvx2(const void *resultsPtr, uint64_t batchCount, uint64_t texCount);
extern void EngineFixesCombineMipBatchesSse2(const void *resultsPtr, uint64_t batchCount, uint64_t texCount);

typedef struct {
    float distSq;
    uint8_t mip;
    uint8_t pad[3];
} BatchEntry;

typedef struct {
    const BatchEntry *data;
    uint64_t reserved;
    uint64_t size;
    uint64_t capacity;
} BatchVec;

typedef struct {
    float distSq;
    uint8_t calculatedMip;
    uint8_t desiredMip;
    uint8_t targetMip;
    uint8_t pad;
    uint32_t sortKey;
} FinalMipEntry;

typedef struct {
    uint8_t pad0[0x10];
    BatchVec *batches;     // +0x10
    uint64_t pad1;         // +0x18
    uint64_t batchCount;   // +0x20
    uint8_t pad2[0x28];
    FinalMipEntry *finalMip; // +0x50
    uint64_t pad3;           // +0x58
    uint64_t finalCount;     // +0x60
} FakeResults;

typedef struct {
    uint8_t pad0[0x18];
    uint64_t texCount;     // +0x18
} FakeData;

static uint32_t f2u(float f) {
    uint32_t u;
    memcpy(&u, &f, 4);
    return u;
}

static float u2f(uint32_t u) {
    float f;
    memcpy(&f, &u, 4);
    return f;
}

static uint32_t xorshift32(uint32_t *s) {
    uint32_t x = *s;
    x ^= x << 13;
    x ^= x >> 17;
    x ^= x << 5;
    *s = x;
    return x;
}

// Reference oracle matching vanilla UnityPlayer!TextureStreamingCombineDesiredMipLevels Loop 2
// (0x6698CA: comiss(acc, batch); cmova(batch) + unsigned byte min on calculatedMip).
static void ref_combine(const FakeResults *res, uint64_t texCount) {
    uint64_t total = (texCount < res->finalCount) ? texCount : res->finalCount;
    for (uint64_t b = 0; b < res->batchCount; b++) {
        const BatchEntry *src = res->batches[b].data;
        uint64_t n = res->batches[b].size;
        if (!src) continue;
        if (n > total) n = total;
        for (uint64_t i = 0; i < n; i++) {
            float acc = res->finalMip[i].distSq;
            float val = src[i].distSq;
            // Exact comiss(acc, val); cmova: true iff !(isnan(acc)||isnan(val)) && acc > val
            if (acc > val) {
                res->finalMip[i].distSq = val;
            }
            if (src[i].mip < res->finalMip[i].calculatedMip) {
                res->finalMip[i].calculatedMip = src[i].mip;
            }
        }
    }
}

// Mock kernel that deliberately poisons xmm2 with non-zero bits to prove trampoline clears it.
static void mock_poison_xmm2(const void *r, uint64_t b, uint64_t t) {
    (void)r; (void)b; (void)t;
    __asm__ __volatile__ ("pcmpeqd %%xmm2, %%xmm2" ::: "xmm2");
}

static void run_case(
    unsigned char *cave,
    void (*fn)(const void *, uint64_t, uint64_t),
    const char *label,
    uint64_t batchCount,
    uint64_t texCount,
    uint64_t finalCount,
    int unalignedBatches,
    uint32_t seed)
{
    void *fn_ptr = (void *)fn;
    memcpy(cave + FN_SLOT, &fn_ptr, 8);
    FlushInstructionCache(GetCurrentProcess(), cave, CAVE_LEN);

    size_t allocFinal = (size_t)(finalCount > 0 ? finalCount : 1);
    FinalMipEntry *fRef = (FinalMipEntry *)calloc(allocFinal, sizeof(FinalMipEntry));
    FinalMipEntry *fTest = (FinalMipEntry *)calloc(allocFinal, sizeof(FinalMipEntry));
    BatchVec *batches = (BatchVec *)calloc((size_t)(batchCount > 0 ? batchCount : 1), sizeof(BatchVec));
    void **rawAllocs = (void **)calloc((size_t)(batchCount > 0 ? batchCount : 1), sizeof(void *));

    for (uint64_t i = 0; i < finalCount; i++) {
        uint32_t r = xorshift32(&seed);
        float d;
        if (i == 0) d = u2f(0x00000000u);      // +0.0
        else if (i == 1) d = u2f(0x80000000u); // -0.0
        else if (i == 2) d = u2f(0x7FC00001u); // qNaN payload 1
        else if (i == 3) d = 10.0f;
        else if (i == 4) d = INFINITY;
        else d = (float)(r % 100000u) * 0.25f;

        fRef[i].distSq = d;
        fRef[i].calculatedMip = (uint8_t)(r & 0xFFu);
        fRef[i].desiredMip = (uint8_t)((r >> 8) & 0xFFu);
        fRef[i].targetMip = (uint8_t)((r >> 16) & 0xFFu);
        fRef[i].pad = (uint8_t)(0xA5u ^ (i & 0xFFu));
        fRef[i].sortKey = 0xDEADBEEFu ^ (uint32_t)i;
    }
    memcpy(fTest, fRef, allocFinal * sizeof(FinalMipEntry));

    for (uint64_t b = 0; b < batchCount; b++) {
        uint64_t bSize = texCount;
        if (b == 1 && texCount > 5) bSize = 0;
        else if (b == 2 && texCount > 520) bSize = 515;
        else if (b == 3 && texCount > 10) bSize = 3;
        else if (b == 4) bSize = texCount + 17;

        // Allocate with +1 entry so we can offset by +8 bytes (deliberately non-32B-aligned)
        BatchEntry *buf = (BatchEntry *)malloc((size_t)(bSize + 2) * sizeof(BatchEntry));
        rawAllocs[b] = buf;
        BatchEntry *arr = unalignedBatches ? (buf + 1) : buf;
        for (uint64_t i = 0; i < bSize; i++) {
            uint32_t r = xorshift32(&seed);
            float d;
            if (b == 0 && i == 0) d = u2f(0x80000000u);      // -0.0 vs +0.0 -> must keep +0.0!
            else if (b == 0 && i == 1) d = u2f(0x00000000u); // +0.0 vs -0.0 -> must keep -0.0!
            else if (b == 0 && i == 2) d = 1.0f;             // 1.0 vs qNaN -> must keep qNaN!
            else if (b == 0 && i == 3) d = u2f(0x7FC00002u); // qNaN vs 10.0 -> must keep 10.0!
            else if (b == 0 && i == 4) d = -INFINITY;        // -Inf < +Inf -> updates to -Inf
            else d = (float)(r % 100000u) * 0.25f;

            arr[i].distSq = d;
            arr[i].mip = (uint8_t)((r >> 4) & 0xFFu);
            arr[i].pad[0] = (uint8_t)(r >> 12);
            arr[i].pad[1] = (uint8_t)(r >> 20);
            arr[i].pad[2] = (uint8_t)(r >> 24);
        }
        batches[b].data = (b == 5 && batchCount > 6) ? NULL : arr;
        batches[b].size = bSize;
    }

    FakeResults resRef;
    memset(&resRef, 0, sizeof(resRef));
    resRef.batches = batches;
    resRef.batchCount = batchCount;
    resRef.finalMip = fRef;
    resRef.finalCount = finalCount;

    FakeResults resTest = resRef;
    resTest.finalMip = fTest;

    FakeData data;
    memset(&data, 0, sizeof(data));
    data.texCount = texCount;

    ref_combine(&resRef, texCount);
    int rc = run_combine_cave_asm(cave, &resTest, &data);
    if (rc != 0) {
        fprintf(stderr, "FAIL %s (B=%llu T=%llu F=%llu): trampoline ABI/register check failed rc=%d\n",
                label, (unsigned long long)batchCount, (unsigned long long)texCount, (unsigned long long)finalCount, rc);
        exit(1);
    }

    for (uint64_t i = 0; i < finalCount; i++) {
        if (f2u(fTest[i].distSq) != f2u(fRef[i].distSq)
            || fTest[i].calculatedMip != fRef[i].calculatedMip
            || fTest[i].desiredMip != fRef[i].desiredMip
            || fTest[i].targetMip != fRef[i].targetMip
            || fTest[i].pad != fRef[i].pad
            || fTest[i].sortKey != fRef[i].sortKey)
        {
            fprintf(stderr, "FAIL %s (B=%llu T=%llu F=%llu) at i=%llu:\n"
                            "  distSq: got=0x%08X want=0x%08X\n"
                            "  calc:   got=%u want=%u\n"
                            "  untouched: got=(%u,%u,0x%02X,0x%08X) want=(%u,%u,0x%02X,0x%08X)\n",
                    label, (unsigned long long)batchCount, (unsigned long long)texCount, (unsigned long long)finalCount,
                    (unsigned long long)i,
                    f2u(fTest[i].distSq), f2u(fRef[i].distSq),
                    fTest[i].calculatedMip, fRef[i].calculatedMip,
                    fTest[i].desiredMip, fTest[i].targetMip, fTest[i].pad, fTest[i].sortKey,
                    fRef[i].desiredMip, fRef[i].targetMip, fRef[i].pad, fRef[i].sortKey);
            exit(1);
        }
    }

    for (uint64_t b = 0; b < batchCount; b++) free(rawAllocs[b]);
    free(rawAllocs);
    free(batches);
    free(fRef);
    free(fTest);
}

typedef void (*CombineFn)(const void *, uint64_t, uint64_t);

static void run_null_guard_tests(unsigned char *cave, CombineFn fn, const char *label)
{
    void *fn_ptr = NULL;
    memcpy(&fn_ptr, &fn, sizeof(fn_ptr));
    memcpy(cave + FN_SLOT, &fn_ptr, 8);
    FlushInstructionCache(GetCurrentProcess(), cave, CAVE_LEN);

    BatchEntry bEntry = { 1.0f, 1u, { 0, 0, 0 } };
    BatchVec bVec = { &bEntry, 0, 1, 1 };
    FinalMipEntry initEntry = { 42.0f, 7u, 8u, 9u, 0x5Au, 0xCAFEBABEu };
    FinalMipEntry fEntry;
    FakeData data;
    memset(&data, 0, sizeof(data));
    data.texCount = 16;

    // Direct NULL resultsPtr guard
    fn(NULL, 5, 16);

    // 1. batches == NULL with B > 0 && T > 0
    {
        fEntry = initEntry;
        FakeResults r;
        memset(&r, 0, sizeof(r));
        r.batches = NULL;
        r.batchCount = 5;
        r.finalMip = &fEntry;
        r.finalCount = 16;
        int rc = run_combine_cave_asm(cave, &r, &data);
        if (rc != 0 || memcmp(&fEntry, &initEntry, sizeof(fEntry)) != 0) {
            fprintf(stderr, "FAIL %s guard(batches==NULL): rc=%d\n", label, rc);
            exit(1);
        }
    }

    // 2. finalMip == NULL with B > 0 && T > 0
    {
        FakeResults r;
        memset(&r, 0, sizeof(r));
        r.batches = &bVec;
        r.batchCount = 5;
        r.finalMip = NULL;
        r.finalCount = 16;
        int rc = run_combine_cave_asm(cave, &r, &data);
        if (rc != 0) {
            fprintf(stderr, "FAIL %s guard(finalMip==NULL): rc=%d\n", label, rc);
            exit(1);
        }
    }

    // 3. finalCount == 0 with B > 0 && T > 0
    {
        fEntry = initEntry;
        FakeResults r;
        memset(&r, 0, sizeof(r));
        r.batches = &bVec;
        r.batchCount = 5;
        r.finalMip = &fEntry;
        r.finalCount = 0;
        int rc = run_combine_cave_asm(cave, &r, &data);
        if (rc != 0 || memcmp(&fEntry, &initEntry, sizeof(fEntry)) != 0) {
            fprintf(stderr, "FAIL %s guard(finalCount==0): rc=%d\n", label, rc);
            exit(1);
        }
    }
}

static void run_scalar_ieee_tail_tests(unsigned char *cave, CombineFn fn, const char *label)
{
    void *fn_ptr = NULL;
    memcpy(&fn_ptr, &fn, sizeof(fn_ptr));
    memcpy(cave + FN_SLOT, &fn_ptr, 8);
    FlushInstructionCache(GetCurrentProcess(), cave, CAVE_LEN);

    const struct {
        const char *name;
        uint32_t accBits;
        uint32_t batchBits;
        uint8_t accMip;
        uint8_t batchMip;
    } pairs[] = {
        { "+0.0_vs_-0.0",     0x00000000u, 0x80000000u, 5u, 3u },
        { "-0.0_vs_+0.0",     0x80000000u, 0x00000000u, 3u, 5u },
        { "qNaN_vs_1.0",      0x7FC00001u, 0x3F800000u, 6u, 2u },
        { "10.0_vs_qNaN",     0x41200000u, 0x7FC00002u, 2u, 6u },
        { "qNaN1_vs_qNaN2",   0x7FC00001u, 0x7FC00002u, 4u, 4u },
        { "+Inf_vs_-Inf",     0x7F800000u, 0xFF800000u, 9u, 1u },
        { "-Inf_vs_+Inf",     0xFF800000u, 0x7F800000u, 1u, 9u },
        { "5.0_vs_2.0",       0x40A00000u, 0x40000000u, 8u, 4u },
    };
    const uint64_t lengths[] = { 1, 2, 3, 5 };

    for (size_t li = 0; li < sizeof(lengths) / sizeof(lengths[0]); li++) {
        uint64_t T = lengths[li];
        uint64_t tailIdx = T - 1;
        for (size_t pi = 0; pi < sizeof(pairs) / sizeof(pairs[0]); pi++) {
            FinalMipEntry fRef[8], fTest[8];
            BatchEntry bArr[8];
            for (uint64_t i = 0; i < T; i++) {
                fRef[i].distSq = (i == tailIdx) ? u2f(pairs[pi].accBits) : (100.0f + (float)i);
                fRef[i].calculatedMip = (i == tailIdx) ? pairs[pi].accMip : 10u;
                fRef[i].desiredMip = (uint8_t)(0x20u + i);
                fRef[i].targetMip = (uint8_t)(0x30u + i);
                fRef[i].pad = (uint8_t)(0xA0u + i);
                fRef[i].sortKey = 0x13572468u ^ (uint32_t)i;

                bArr[i].distSq = (i == tailIdx) ? u2f(pairs[pi].batchBits) : (50.0f + (float)i);
                bArr[i].mip = (i == tailIdx) ? pairs[pi].batchMip : 5u;
                bArr[i].pad[0] = 0x11; bArr[i].pad[1] = 0x22; bArr[i].pad[2] = 0x33;
            }
            memcpy(fTest, fRef, (size_t)T * sizeof(FinalMipEntry));

            BatchVec bv = { bArr, 0, T, T };
            FakeResults resRef;
            memset(&resRef, 0, sizeof(resRef));
            resRef.batches = &bv;
            resRef.batchCount = 1;
            resRef.finalMip = fRef;
            resRef.finalCount = T;

            FakeResults resTest = resRef;
            resTest.finalMip = fTest;

            FakeData data;
            memset(&data, 0, sizeof(data));
            data.texCount = T;

            ref_combine(&resRef, T);
            int rc = run_combine_cave_asm(cave, &resTest, &data);
            if (rc != 0) {
                fprintf(stderr, "FAIL %s scalar_tail(%s, T=%llu): rc=%d\n",
                        label, pairs[pi].name, (unsigned long long)T, rc);
                exit(1);
            }
            for (uint64_t i = 0; i < T; i++) {
                if (f2u(fTest[i].distSq) != f2u(fRef[i].distSq)
                    || fTest[i].calculatedMip != fRef[i].calculatedMip
                    || fTest[i].desiredMip != fRef[i].desiredMip
                    || fTest[i].targetMip != fRef[i].targetMip
                    || fTest[i].pad != fRef[i].pad
                    || fTest[i].sortKey != fRef[i].sortKey)
                {
                    fprintf(stderr, "FAIL %s scalar_tail(%s, T=%llu) at i=%llu: distSq got=0x%08X want=0x%08X mip got=%u want=%u\n",
                            label, pairs[pi].name, (unsigned long long)T, (unsigned long long)i,
                            f2u(fTest[i].distSq), f2u(fRef[i].distSq),
                            fTest[i].calculatedMip, fRef[i].calculatedMip);
                    exit(1);
                }
            }
        }
    }
}

static void run_full_suite(
    unsigned char *cave,
    CombineFn sse2Fn,
    CombineFn avx2Fn,
    const char *tag)
{
    int hasAvx2 = __builtin_cpu_supports("avx2");
    char lbl[96];

    snprintf(lbl, sizeof(lbl), "%s-SSE2", tag);
    run_null_guard_tests(cave, sse2Fn, lbl);
    run_scalar_ieee_tail_tests(cave, sse2Fn, lbl);
    if (hasAvx2) {
        snprintf(lbl, sizeof(lbl), "%s-AVX2", tag);
        run_null_guard_tests(cave, avx2Fn, lbl);
        run_scalar_ieee_tail_tests(cave, avx2Fn, lbl);
    }

    const struct { uint64_t B; uint64_t T; uint64_t F; } cases[] = {
        {0, 0, 0},
        {0, 100, 100},
        {10, 0, 100},
        {1, 1, 1},
        {1, 2, 2},
        {2, 3, 3},
        {3, 4, 4},
        {4, 7, 7},
        {5, 8, 8},
        {7, 511, 511},
        {9, 512, 512},
        {11, 513, 513},
        {17, 1027, 1027},
        {151, 2053, 2053},
        {13, 600, 300}, // finalCount < texCount safety clamp
    };

    for (size_t c = 0; c < sizeof(cases) / sizeof(cases[0]); c++) {
        uint32_t seed = 0xC0B10001u + (uint32_t)c * 97u;
        snprintf(lbl, sizeof(lbl), "%s-SSE2-aligned", tag);
        run_case(cave, sse2Fn, lbl, cases[c].B, cases[c].T, cases[c].F, 0, seed);
        snprintf(lbl, sizeof(lbl), "%s-SSE2-unaligned", tag);
        run_case(cave, sse2Fn, lbl, cases[c].B, cases[c].T, cases[c].F, 1, seed + 1u);
        if (hasAvx2) {
            snprintf(lbl, sizeof(lbl), "%s-AVX2-aligned", tag);
            run_case(cave, avx2Fn, lbl, cases[c].B, cases[c].T, cases[c].F, 0, seed);
            snprintf(lbl, sizeof(lbl), "%s-AVX2-unaligned", tag);
            run_case(cave, avx2Fn, lbl, cases[c].B, cases[c].T, cases[c].F, 1, seed + 1u);
        }
    }
}

int main(int argc, char **argv) {
    if (argc < 2 || !argv[1][0]) {
        fprintf(stderr, "FAIL: expected path to Native/EngineFixesNative.dll as argv[1]\n");
        return 1;
    }

    unsigned char *cave = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!cave) {
        fprintf(stderr, "VirtualAlloc failed\n");
        return 1;
    }
    memcpy(cave, CAVE_BYTES, CAVE_LEN);
    void *l3 = (void *)&loop3_stub;
    memcpy(cave + LOOP3_SLOT, &l3, 8);

    // 1. Prove trampoline restores xmm2 == 0.0f even when callee poisons xmm2
    {
        void *poison = (void *)&mock_poison_xmm2;
        memcpy(cave + FN_SLOT, &poison, 8);
        FlushInstructionCache(GetCurrentProcess(), cave, CAVE_LEN);
        FakeResults r; memset(&r, 0, sizeof(r)); r.batchCount = 1;
        FakeData d; memset(&d, 0, sizeof(d)); d.texCount = 1;
        int rc = run_combine_cave_asm(cave, &r, &d);
        if (rc != 0) {
            fprintf(stderr, "FAIL xmm2 poison check rc=%d\n", rc);
            return 1;
        }
    }

    // 2. Run full suite against freshly compiled Native/mipcombine.c
    run_full_suite(cave, EngineFixesCombineMipBatchesSse2, EngineFixesCombineMipBatchesAvx2, "src");

    // 3. Dynamically load checked-in Native/EngineFixesNative.dll and run full suite against its exports
    HMODULE hDll = LoadLibraryA(argv[1]);
    if (!hDll) {
        fprintf(stderr, "FAIL: LoadLibraryA('%s') failed (Win32 error %lu)\n", argv[1], (unsigned long)GetLastError());
        return 1;
    }
    FARPROC pSse2 = GetProcAddress(hDll, "EngineFixesCombineMipBatchesSse2");
    FARPROC pAvx2 = GetProcAddress(hDll, "EngineFixesCombineMipBatchesAvx2");
    if (!pSse2 || !pAvx2) {
        fprintf(stderr, "FAIL: missing exports in '%s' (Sse2=%p Avx2=%p)\n", argv[1], (void *)pSse2, (void *)pAvx2);
        FreeLibrary(hDll);
        return 1;
    }
    CombineFn dllSse2 = NULL;
    CombineFn dllAvx2 = NULL;
    memcpy(&dllSse2, &pSse2, sizeof(dllSse2));
    memcpy(&dllAvx2, &pAvx2, sizeof(dllAvx2));
    run_full_suite(cave, dllSse2, dllAvx2, "dll");
    FreeLibrary(hDll);

    printf("ALL unity_mip_combine native execution tests passed (src + shipped DLL, AVX2=%d + SSE2 + null guards + scalar/vector IEEE-754 NaN/+-0.0 + unaligned + full ABI/xmm6-15/stack slots)!\n",
           __builtin_cpu_supports("avx2") ? 1 : 0);
    return 0;
}
EOF

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    "$TMPDIR_WORK/test_mc.c" "$DIR/../../Native/mipcombine.c" "$TMPDIR_WORK/harness.s" \
    -o "$TMPDIR_WORK/test_mc.exe"

if command -v cygpath >/dev/null 2>&1; then
    NATIVE_DLL_WIN="$(cygpath -w "$DIR/../../Native/EngineFixesNative.dll")"
else
    NATIVE_DLL_WIN="$DIR/../../Native/EngineFixesNative.dll"
fi
"$TMPDIR_WORK/test_mc.exe" "$NATIVE_DLL_WIN"
