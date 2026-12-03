#!/bin/bash
# Checks UnityLightPatches.PerObjectLights:
# 1. per_obj_lights.s assembles with 0 relocations to exact 352B cave with slots 0x148/0x150/0x158.
# 2. UnityLightPatches.cs original (14B at RVA 0x40EDF2) matches UnityPlayer.dll and cave matches assembled bytes.
# 3. Live executable test runs the cave inside an exact replica of ComputeNeedsPerObjectLights's
#    stack frame across all mode/flag/0xE4/0xE8/PPtr/material combinations, comparing bitset output
#    against a C reference and asserting PPtr::operator* is called <= 1 time (0 when 0x38000 never hits).
# usage: per_obj_lights_check.sh [path to UnityPlayer.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/r.o" "$here/per_obj_lights.s"
relocs=$(objdump -r "$t/r.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: per_obj_lights.s produced relocations"; objdump -r "$t/r.o"; exit 1; }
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
cave = raw[syms['per_obj_lights']:syms['per_obj_lights_end']]
assert len(cave) == 352, f'cave len {len(cave)} != 352'
assert syms['pol_global_slot'] - syms['per_obj_lights'] == 0x148
assert syms['pol_pptr_slot']   - syms['per_obj_lights'] == 0x150
assert syms['pol_exit_slot']   - syms['per_obj_lights'] == 0x158

src = open(cs, encoding='utf-8').read()
m_rva = re.search(r'const\s+long\s+PerObjectLightsRva\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
assert m_rva and int(m_rva.group(1), 16) == 0x40EDF2, 'PerObjectLightsRva mismatch in UnityLightPatches.cs'

def extract_arr(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing byte[] {name} in UnityLightPatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

orig_cs = extract_arr('PerObjectLightsOriginal')
cave_cs = extract_arr('PerObjectLightsRoutine')
assert cave_cs == cave, 'PerObjectLightsRoutine in UnityLightPatches.cs differs from assembled per_obj_lights.s'

m_slots = re.search(r'PerObjectLightsSlots\s*=\s*\{(.*?)\}\s*;', src, re.S)
assert m_slots, 'missing PerObjectLightsSlots in UnityLightPatches.cs'
cs_slots = [(int(a, 16), int(b, 16)) for a, b in re.findall(r'\(\s*0x([0-9A-Fa-f]+)\s*,\s*0x([0-9A-Fa-f]+)\s*\)', m_slots.group(1))]
assert cs_slots == [(0x148, 0x1C917F0), (0x150, 0x153410), (0x158, 0x40EEEF)], f'PerObjectLightsSlots mismatch: {cs_slots}'

d = open(dll_path, 'rb').read()
e = struct.unpack_from('<I', d, 0x3C)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
at = None
for s in range(n):
    vs, va, rs, rp = struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8)
    if va <= 0x40EDF2 < va + vs:
        at = 0x40EDF2 - va + rp
        break
assert at is not None
assert orig_cs == d[at:at + 14], 'PerObjectLightsLoop original differs from UnityPlayer.dll at 0x40EDF2'

with open(out_h, 'w', encoding='utf-8') as f:
    f.write('static const unsigned char pol_cave[352] = {%s};\n' % ','.join(str(b) for b in cave))
print('bytes OK: PerObjectLightsLoop original matches DLL at 0x40EDF2 (14B), cave (352B) + slots verified')
EOF

cat > "$t/harness.S" <<'EOF'
.intel_syntax noprefix
.text
# run_pol(void *cave, void **r13_ptr, uint64_t count, void *bitset, int32_t mode, uint8_t flag)
# Matches ComputeNeedsPerObjectLights stack layout at RVA 0x40EDF2:
#   [rsp+0x20]=r12, [rsp+0x28]=rdi, [rsp+0x50]=rbx, [rsp+0x58]=rbp, [rsp+0x60]=mode, [rsp+0x68]=rsi, [rsp+0x70]=flag
#   shadow space [rsp+0x00..0x1F], 16-byte aligned rsp at entry to cave, exits via pol_exit_epilog.
.globl run_pol, pol_exit_epilog
run_pol:
    push r13
    push r14
    push r15
    sub rsp, 0x30
    # Caller's shadow/stack slots after 3 pushes (24B) + sub 0x30 (48B) + ret (8B) = 0x50:
    # Actually allocate our own clean 0x80 frame on top, saving callee-saved regs at the exact offsets
    # expected by UnityPlayer!ComputeNeedsPerObjectLights+0x15F (0x40EEEF), while reading args 5/6 first.
    mov eax, dword ptr [rsp + 0x30 + 0x18 + 0x28]    # 5th arg: mode
    movzx r10d, byte ptr [rsp + 0x30 + 0x18 + 0x30]  # 6th arg: flag
    sub rsp, 0x80
    mov [rsp + 0x60], eax
    mov [rsp + 0x70], r10b
    mov [rsp + 0x68], rsi
    mov [rsp + 0x50], rbx
    mov [rsp + 0x58], rbp
    mov [rsp + 0x28], rdi
    mov [rsp + 0x20], r12
    mov r13, rdx
    mov r14, r8
    mov r15, r9
    xor esi, esi
    mov edx, 0xFFFE
    jmp rcx
pol_exit_epilog:
    mov r12, [rsp + 0x20]
    mov rdi, [rsp + 0x28]
    mov rbp, [rsp + 0x58]
    mov rbx, [rsp + 0x50]
    mov rsi, [rsp + 0x68]
    add rsp, 0x80
    add rsp, 0x30
    pop r15
    pop r14
    pop r13
    ret
EOF

cat > "$t/run.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

extern void run_pol(void *cave, void **r13_ptr, uint64_t count, void *bitset, int32_t mode, uint8_t flag);
extern void pol_exit_epilog(void);

struct FakeShader {
    uint8_t pad0[0x50];
    int32_t deferredSubshader;
    uint8_t pad1[0x08];
    int32_t renderQueue;
};
_Static_assert(offsetof(struct FakeShader, deferredSubshader) == 0x50, "shader+0x50");
_Static_assert(offsetof(struct FakeShader, renderQueue) == 0x5C, "shader+0x5C");

struct FakeSharedMat {
    uint8_t pad0[0x38];
    struct FakeShader *shader;
};
_Static_assert(offsetof(struct FakeSharedMat, shader) == 0x38, "shared+0x38");

struct FakeMaterial {
    uint8_t pad0[0x10];
    struct FakeSharedMat *shared;
};
_Static_assert(offsetof(struct FakeMaterial, shared) == 0x10, "mat+0x10");

struct FakeMatEntry {
    struct FakeMaterial *mat;
    int32_t customRenderQueue;
    int32_t pad;
};
_Static_assert(sizeof(struct FakeMatEntry) == 0x10, "matentry=0x10");

struct FakeRenderer {
    uint8_t  pad0[0xE4];
    uint16_t lmIndex;       /* +0xE4 */
    uint16_t padE6;
    uint32_t flags;         /* +0xE8 */
    uint8_t  padEC[0x10];
    int32_t  matCount;      /* +0xFC */
    uint8_t  pad100[0x58];
    struct FakeMatEntry *mats; /* +0x158 */
    uint8_t  pad160[0x38];
};
_Static_assert(sizeof(struct FakeRenderer) == 0x198, "renderer=0x198");
_Static_assert(offsetof(struct FakeRenderer, lmIndex) == 0xE4, "r+0xE4");
_Static_assert(offsetof(struct FakeRenderer, flags) == 0xE8, "r+0xE8");
_Static_assert(offsetof(struct FakeRenderer, matCount) == 0xFC, "r+0xFC");
_Static_assert(offsetof(struct FakeRenderer, mats) == 0x158, "r+0x158");

struct FakeBitset {
    uint64_t size;
    uint32_t *words;
};

struct FakePptrObj {
    uint8_t pad[0xC0];
    int32_t val;
};
_Static_assert(offsetof(struct FakePptrObj, val) == 0xC0, "pptr+0xC0");

struct FakeGlobalHolder {
    uint8_t pad[0x38];
    int32_t pptrId;
};

static struct FakeGlobalHolder g_holder;
static struct FakeGlobalHolder *g_global_ptr = &g_holder;
static struct FakePptrObj g_pptr_obj;
static struct FakePptrObj *g_pptr_ret = &g_pptr_obj;
static int g_pptr_calls = 0;

static void * __attribute__((ms_abi)) fake_pptr_deref(void *pptr)
{
    g_pptr_calls++;
    if (pptr != (void *)&g_holder.pptrId) {
        fprintf(stderr, "FAIL: PPtr::operator* got wrong ptr %p want %p\n", pptr, (void *)&g_holder.pptrId);
        exit(1);
    }
    return g_pptr_ret;
}

static void ref_compute(const struct FakeRenderer *rs, size_t count, uint32_t *words,
                        int32_t mode, uint8_t flag, const struct FakePptrObj *pobj)
{
    int32_t pv = pobj ? pobj->val : 0;
    for (size_t i = 0; i < count; i++) {
        const struct FakeRenderer *r = &rs[i];
        int set = 0;
        if (mode <= 4 && ((r->lmIndex & 0xFFFEu) != 0xFFFEu)) set = 1;
        else if (flag && ((r->lmIndex & 0xFFFEu) != 0xFFFEu)) set = 1;
        else if ((r->flags & 0x38000u) && pv > 0) set = 1;
        else {
            for (int m = 0; m < r->matCount; m++) {
                int32_t q = r->mats[m].customRenderQueue;
                struct FakeShader *sh = r->mats[m].mat->shared->shader;
                if (q < 0) q = sh->renderQueue;
                if (q > 2500 || sh->deferredSubshader == -1) { set = 1; break; }
            }
        }
        if (set) words[i >> 5] |=  (1u << (i & 31));
        else     words[i >> 5] &= ~(1u << (i & 31));
    }
}

static uint32_t rng_s = 0xCAFE1234u;
static uint32_t xr(void) { uint32_t x = rng_s; x ^= x << 13; x ^= x >> 17; x ^= x << 5; return rng_s = x; }

int main(void)
{
    uint8_t *cave = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!cave) { fprintf(stderr, "FAIL: VirtualAlloc\n"); return 1; }
    memcpy(cave, pol_cave, sizeof pol_cave);
    uint64_t v;
    v = (uint64_t)(uintptr_t)&g_global_ptr;    memcpy(cave + 0x148, &v, 8);
    v = (uint64_t)(uintptr_t)&fake_pptr_deref; memcpy(cave + 0x150, &v, 8);
    v = (uint64_t)(uintptr_t)&pol_exit_epilog; memcpy(cave + 0x158, &v, 8);
    DWORD oldp;
    VirtualProtect(cave, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), cave, 4096);

    static struct FakeShader shaders[6] = {
        { .deferredSubshader = 0,  .renderQueue = 2000 },
        { .deferredSubshader = 1,  .renderQueue = 2500 },
        { .deferredSubshader = 1,  .renderQueue = 2501 },
        { .deferredSubshader = -1, .renderQueue = 2000 },
        { .deferredSubshader = -1, .renderQueue = 3000 },
        { .deferredSubshader = 2,  .renderQueue = 1000 },
    };
    struct FakeSharedMat shareds[6];
    struct FakeMaterial mats[6];
    for (int i = 0; i < 6; i++) {
        shareds[i].shader = &shaders[i];
        mats[i].shared = &shareds[i];
    }

    struct FakeRenderer renderers[129];
    struct FakeMatEntry matpool[129 * 4];
    uint32_t got_words[8], ref_words[8];

    static const int counts[] = { 1, 2, 31, 32, 33, 63, 64, 65, 129 };
    static const int modes[] = { 0, 4, 5, 10 };
    static const int pvals[] = { -999, -5, 0, 1, 42 }; /* plus NULL pptr */

    for (size_t ci = 0; ci < sizeof counts / sizeof counts[0]; ci++) {
        int count = counts[ci];
        for (size_t mi = 0; mi < sizeof modes / sizeof modes[0]; mi++) {
            for (int flag = 0; flag <= 1; flag++) {
                for (int pi = -1; pi < (int)(sizeof pvals / sizeof pvals[0]); pi++) {
                    if (pi < 0) g_pptr_ret = NULL;
                    else { g_pptr_obj.val = pvals[pi]; g_pptr_ret = &g_pptr_obj; }

                    for (int no_38000 = 0; no_38000 <= 1; no_38000++) {
                        int any_38000_reached = 0;
                        memset(renderers, 0, sizeof renderers);
                        for (int i = 0; i < count; i++) {
                            uint32_t r = xr();
                            renderers[i].lmIndex = (r & 3) ? 0xFFFEu : ((r & 4) ? 0xFFFFu : (uint16_t)(r & 0xFFFFu));
                            renderers[i].flags = no_38000 ? 0u : ((r & 16) ? 0x10000u : ((r & 32) ? 0x28000u : 0u));
                            int mc = (int)(xr() % 5);
                            renderers[i].matCount = mc;
                            renderers[i].mats = &matpool[i * 4];
                            for (int m = 0; m < mc; m++) {
                                matpool[i * 4 + m].mat = &mats[xr() % 6];
                                int qr = (int)(xr() % 5);
                                matpool[i * 4 + m].customRenderQueue =
                                    qr == 0 ? -1 : qr == 1 ? 0 : qr == 2 ? 2500 : qr == 3 ? 2501 : -42;
                            }
                            int e4_hits = ((modes[mi] <= 4 || flag) && ((renderers[i].lmIndex & 0xFFFEu) != 0xFFFEu));
                            if (!e4_hits && (renderers[i].flags & 0x38000u)) any_38000_reached = 1;
                        }

                        /* Test early customRenderQueue > 2500 short-circuit with NULL Material* on one entry */
                        if (count >= 4 && !no_38000) {
                            renderers[count - 1].lmIndex = 0xFFFFu;
                            renderers[count - 1].flags = 0;
                            renderers[count - 1].matCount = 1;
                            renderers[count - 1].mats = &matpool[(count - 1) * 4];
                            matpool[(count - 1) * 4].mat = &mats[0]; /* safe for ref */
                            matpool[(count - 1) * 4].customRenderQueue = 2600;
                        }

                        memset(got_words, 0xAA, sizeof got_words);
                        memset(ref_words, 0xAA, sizeof ref_words);
                        ref_compute(renderers, (size_t)count, ref_words, modes[mi], (uint8_t)flag, g_pptr_ret);

                        /* For cave, confirm customRenderQueue > 2500 doesn't even touch Material*! */
                        if (count >= 4 && !no_38000) matpool[(count - 1) * 4].mat = NULL;

                        struct FakeBitset bs = { (uint64_t)count, got_words };
                        void *base_ptr = renderers;
                        g_pptr_calls = 0;
                        run_pol(cave, &base_ptr, (uint64_t)count, &bs, modes[mi], (uint8_t)flag);

                        int nwords = (count + 31) / 32;
                        for (int w = 0; w < nwords; w++) {
                            if (got_words[w] != ref_words[w]) {
                                fprintf(stderr, "FAIL count=%d mode=%d flag=%d pi=%d word=%d: got=%08x want=%08x\n",
                                        count, modes[mi], flag, pi, w, got_words[w], ref_words[w]);
                                VirtualFree(cave, 0, MEM_RELEASE);
                                return 1;
                            }
                        }
                        if (no_38000 && g_pptr_calls != 0) {
                            fprintf(stderr, "FAIL: expected 0 PPtr calls when 0x38000 absent, got %d\n", g_pptr_calls);
                            return 1;
                        }
                        if (!no_38000 && g_pptr_calls != any_38000_reached) {
                            fprintf(stderr, "FAIL: expected %d PPtr calls, got %d\n", any_38000_reached, g_pptr_calls);
                            return 1;
                        }
                    }
                }
            }
        }
    }

    VirtualFree(cave, 0, MEM_RELEASE);
    printf("OK: per_obj_lights passed all counts (1..129), modes, flags, PPtr hoist (0 or 1 call), and customRenderQueue short-circuit\n");
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/harness.S"
"$t/run"
