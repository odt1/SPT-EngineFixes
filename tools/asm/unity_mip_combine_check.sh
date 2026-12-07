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

"$PY" - "$DIR/../../Client/NativePatches/UnityMipStreamingPatch.cs" "$DLL" "$TMPDIR_WORK/mc.bin" "$TMPDIR_WORK/mc.syms" "$TMPDIR_WORK/bytes.h" <<'PY'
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

print(f"bytes OK: MipCombine (13B @ 0x6696FF, {len(routine)}B trampoline -> 0x669923) matches UnityPlayer.dll & UnityMipStreamingPatch.cs")
PY

cat > "$TMPDIR_WORK/harness.s" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl run_combine_cave_asm
    .globl loop3_stub

# int run_combine_cave_asm(void *cave /*rcx*/, void *results /*rdx*/, void *data /*r8*/)
# Simulates UnityPlayer!TextureStreamingCombineDesiredMipLevels entry at RVA 0x6696FF:
#   rsp % 16 == 0, rbx == 0, r11 == results*, r13 == data*, r14 == sentinel, xmm2 == 0.0f.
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
    sub  rsp, 0x28          # 8 pushes (64B) + ret (8B) + 0x28 (40B) = 112B -> rsp % 16 == 0!
    movdqu [rsp + 0x00], xmm6
    movdqu [rsp + 0x10], xmm7
    mov  rbp, rsp
    xor  ebx, ebx
    mov  r11, rdx
    mov  r13, r8
    mov  r12, rdx           # keep original results* in r12 to verify r11 restoration
    mov  r14, 0x1414141414141414
    mov  r15, 0x1515151515151515
    xorps xmm2, xmm2
    pcmpeqd xmm6, xmm6      # sentinel all-1s in callee-saved xmm6
    movdqa xmm7, xmm6
    jmp  rcx

loop3_stub:
    xor  eax, eax
    cmp  rbp, rsp
    jne  .Lerr_rsp
    test rbx, rbx
    jnz  .Lerr_rbx
    cmp  r11, r12
    jne  .Lerr_r11
    mov  rcx, 0x1414141414141414
    cmp  r14, rcx
    jne  .Lerr_r14
    mov  rcx, 0x1515151515151515
    cmp  r15, rcx
    jne  .Lerr_r15
    # Verify xmm2 == +0.0f (all 128 bits zero)
    movmskps ecx, xmm2
    test ecx, ecx
    jnz  .Lerr_xmm2
    ptest xmm2, xmm2
    jnz  .Lerr_xmm2
    # Verify callee-saved xmm6/xmm7 untouched (all-1s)
    pmovmskb ecx, xmm6
    cmp  ecx, 0xFFFF
    jne  .Lerr_xmm6
    pmovmskb ecx, xmm7
    cmp  ecx, 0xFFFF
    jne  .Lerr_xmm7
    jmp  .Ldone

.Lerr_rsp:  mov eax, -1; jmp .Ldone
.Lerr_rbx:  mov eax, -2; jmp .Ldone
.Lerr_r11:  mov eax, -3; jmp .Ldone
.Lerr_r14:  mov eax, -4; jmp .Ldone
.Lerr_r15:  mov eax, -5; jmp .Ldone
.Lerr_xmm2: mov eax, -6; jmp .Ldone
.Lerr_xmm6: mov eax, -7; jmp .Ldone
.Lerr_xmm7: mov eax, -8; jmp .Ldone

.Ldone:
    movdqu xmm6, [rsp + 0x00]
    movdqu xmm7, [rsp + 0x10]
    add  rsp, 0x28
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

int main(void) {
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

    const struct { uint64_t B; uint64_t T; uint64_t F; } cases[] = {
        {0, 0, 0},
        {0, 100, 100},
        {10, 0, 100},
        {1, 1, 1},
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
        run_case(cave, EngineFixesCombineMipBatchesSse2, "SSE2-aligned", cases[c].B, cases[c].T, cases[c].F, 0, seed);
        run_case(cave, EngineFixesCombineMipBatchesSse2, "SSE2-unaligned", cases[c].B, cases[c].T, cases[c].F, 1, seed + 1u);
        if (__builtin_cpu_supports("avx2")) {
            run_case(cave, EngineFixesCombineMipBatchesAvx2, "AVX2-aligned", cases[c].B, cases[c].T, cases[c].F, 0, seed);
            run_case(cave, EngineFixesCombineMipBatchesAvx2, "AVX2-unaligned", cases[c].B, cases[c].T, cases[c].F, 1, seed + 1u);
        }
    }

    printf("ALL unity_mip_combine native execution tests passed (AVX2=%d + SSE2 + IEEE-754 NaN/+-0.0 + unaligned + trampoline ABI/xmm2)!\n",
           __builtin_cpu_supports("avx2") ? 1 : 0);
    return 0;
}
EOF

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    "$TMPDIR_WORK/test_mc.c" "$DIR/../../Native/mipcombine.c" "$TMPDIR_WORK/harness.s" \
    -o "$TMPDIR_WORK/test_mc.exe"
"$TMPDIR_WORK/test_mc.exe"
