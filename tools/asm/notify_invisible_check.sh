#!/bin/bash
# Checks UnityLoopPatches.NotifyInvisible: its NotifyInvisibleOriginal 20 bytes match UnityPlayer.dll at
# RVA 0x5CCAE0, both SSE2 (AVX2=0) and AVX2 (AVX2=1) variants assemble cleanly from
# notify_invisible.s matching UnityLoopPatches.cs, and both match Unity's scalar loop natively across sizes, all 256 byte
# values at every alignment 0..31, read-only all-zero pages, guard pages, callback mutations,
# callback order/pointers, and non-volatile register preservation.
# Works on Windows MSYS2 UCRT64 and Linux x86-64; needs as, objcopy, objdump, nm, gcc, python3/python.
# usage: notify_invisible_check.sh [path to UnityPlayer.dll, default $SPT_PATH/UnityPlayer.dll]
set -e
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 --defsym AVX2=0 -o "$t/sse2.o" "$here/notify_invisible.s"
objcopy -O binary -j .text "$t/sse2.o" "$t/sse2.bin"
nm "$t/sse2.o" > "$t/sse2.syms"

as --64 --defsym AVX2=1 -o "$t/avx2.o" "$here/notify_invisible.s"
objcopy -O binary -j .text "$t/avx2.o" "$t/avx2.bin"
nm "$t/avx2.o" > "$t/avx2.syms"
objdump -d -M intel "$t/avx2.o" > "$t/avx2.dis"

"$py" - "$here/../../Client/NativePatches/UnityLoopPatches.cs" "$dll" "$t/sse2.bin" "$t/sse2.syms" "$t/avx2.bin" "$t/avx2.syms" "$t/avx2.dis" "$t/bytes.h" <<'EOF'
import re, struct, sys
cs_path, dll, sse2_bin, sse2_syms, avx2_bin, avx2_syms, avx2_dis, out_h = sys.argv[1:]

src = open(cs_path, encoding='utf-8').read()
def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing byte[] {name} in UnityLoopPatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+(?:long|int)\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f'missing const {name} in UnityLoopPatches.cs'
    return int(m.group(1), 16)

assert extract_const('NotifyInvisibleRva') == 0x5CCAE0
assert extract_const('NotifyInvisibleBackRva') == 0x5CCB26
expected_original = extract_array('NotifyInvisibleOriginal')
assert len(expected_original) == 20

d = open(dll, 'rb').read()
e = struct.unpack_from('<I', d, 0x3c)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
at = None
for s in range(n):
    vs, va, rs, rp = struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8)
    if va <= 0x5CCAE0 < va + vs:
        at = 0x5CCAE0 - va + rp
        break
assert at is not None, 'RVA 0x5CCAE0 not found in PE sections'
actual_original = d[at:at + len(expected_original)]
assert actual_original == expected_original, (
    f'Original bytes at 0x5CCAE0 differ from DLL:\n'
    f'  got:  {actual_original.hex(" ")}\n'
    f'  want: {expected_original.hex(" ")}'
)

def load_variant(bin_path, syms_path, label):
    syms = {}
    for line in open(syms_path):
        parts = line.split()
        if len(parts) == 3:
            syms[parts[2]] = int(parts[0], 16)
    end_off = syms['cave_end']
    back_slot = syms['back_slot']
    assert back_slot % 8 == 0, f'{label}: back_slot {back_slot:#x} not 8-byte aligned'
    assert back_slot + 8 == end_off, f'{label}: back_slot+8 != cave_end'
    raw = open(bin_path, 'rb').read()
    assert len(raw) >= end_off, f'{label}: binary truncated'
    assert all(b == 0x90 for b in raw[end_off:]), f'{label}: unexpected trailing COFF bytes'
    return raw[:end_off], back_slot

sse2_bytes, sse2_slot = load_variant(sse2_bin, sse2_syms, 'SSE2')
avx2_bytes, avx2_slot = load_variant(avx2_bin, avx2_syms, 'AVX2')
assert extract_array('NotifyInvisibleSse2') == sse2_bytes, 'NotifyInvisibleSse2 mismatch in UnityLoopPatches.cs'
assert extract_array('NotifyInvisibleAvx2') == avx2_bytes, 'NotifyInvisibleAvx2 mismatch in UnityLoopPatches.cs'
assert extract_const('NotifyInvisibleSse2BackSlot') == sse2_slot, 'NotifyInvisibleSse2BackSlot mismatch'
assert extract_const('NotifyInvisibleAvx2BackSlot') == avx2_slot, 'NotifyInvisibleAvx2BackSlot mismatch'

vzero_count = open(avx2_dis).read().count('vzeroupper')
assert vzero_count == 2, f'AVX2 expected 2 vzeroupper exits (block32 + tail_vzero), found {vzero_count}'

def fmt_cs(b):
    return ',\n'.join('    ' + ', '.join(f'0x{x:02X}' for x in b[i:i + 16]) for i in range(0, len(b), 16))

print(f'bytes: Original matches UnityPlayer.dll at 0x5CCAE0 ({len(expected_original)}), '
      f'SSE2 ({len(sse2_bytes)}, back_slot=0x{sse2_slot:X}), '
      f'AVX2 ({len(avx2_bytes)}, back_slot=0x{avx2_slot:X}, vzeroupper={vzero_count})')
print('Original (20 bytes):')
print(fmt_cs(expected_original))
print(f'SSE2 ({len(sse2_bytes)} bytes, back_slot = 0x{sse2_slot:X} -> RVA 0x5CCB26):')
print(fmt_cs(sse2_bytes))
print(f'AVX2 ({len(avx2_bytes)} bytes, back_slot = 0x{avx2_slot:X} -> RVA 0x5CCB26):')
print(fmt_cs(avx2_bytes))

with open(out_h, 'w') as f:
    f.write(f'#define BACK_SLOT_SSE2 0x{sse2_slot:X}\n')
    f.write(f'#define BACK_SLOT_AVX2 0x{avx2_slot:X}\n')
    f.write('static const unsigned char routine_sse2[] = {%s};\n' % ','.join(map(str, sse2_bytes)))
    f.write('static const unsigned char routine_avx2[] = {%s};\n' % ','.join(map(str, avx2_bytes)))
EOF

cat > "$t/enter.S" <<'EOF'
.intel_syntax noprefix
.text
# run_notify(void *routine, void *scene, int64_t count, struct RegState *out)
# Enters the routine with Unity's exact loop state at RVA 0x5CCAE0:
#   rbx = scene, rdi = 0, r15 = count, r13 = 0, r14 = 0, rsi = garbage,
#   16-byte-aligned rsp with 32-byte Win64 shadow space at [rsp+0..0x1f].
# Seeds rbp, r12, and xmm6..xmm15 with distinct sentinels and records post-loop
# rbx, rbp, r12, r13, r15, rsp delta, and xmm6..xmm15 into *out at notify_back.
.globl run_notify, notify_back
run_notify:
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    sub rsp, 0xd8
#ifdef _WIN32
    mov rax, rcx
    mov rbx, rdx
    mov r15, r8
    mov [rsp+0x20], r9
#else
    mov rax, rdi
    mov rbx, rsi
    mov r15, rdx
    mov [rsp+0x20], rcx
#endif
    mov [rsp+0x28], rsp
    movaps [rsp+0x30], xmm6
    movaps [rsp+0x40], xmm7
    movaps [rsp+0x50], xmm8
    movaps [rsp+0x60], xmm9
    movaps [rsp+0x70], xmm10
    movaps [rsp+0x80], xmm11
    movaps [rsp+0x90], xmm12
    movaps [rsp+0xa0], xmm13
    movaps [rsp+0xb0], xmm14
    movaps [rsp+0xc0], xmm15
    lea r10, [rip+xmm_sentinels]
    movaps xmm6,  [r10+0x00]
    movaps xmm7,  [r10+0x10]
    movaps xmm8,  [r10+0x20]
    movaps xmm9,  [r10+0x30]
    movaps xmm10, [r10+0x40]
    movaps xmm11, [r10+0x50]
    movaps xmm12, [r10+0x60]
    movaps xmm13, [r10+0x70]
    movaps xmm14, [r10+0x80]
    movaps xmm15, [r10+0x90]
    mov rbp, 0x1122334455667788
    mov r12, 0x2233445566778899
    xor r13d, r13d
    xor edi, edi
    xor r14d, r14d
    mov rsi, 0xdeadbeefcafebabe
    jmp rax
notify_back:
    mov r10, [rsp+0x20]
    mov [r10+0x00], rbx
    mov [r10+0x08], rbp
    mov [r10+0x10], r12
    mov [r10+0x18], r13
    mov [r10+0x20], r15
    mov r11, [rsp+0x28]
    sub r11, rsp
    mov [r10+0x28], r11
    movups [r10+0x30], xmm6
    movups [r10+0x40], xmm7
    movups [r10+0x50], xmm8
    movups [r10+0x60], xmm9
    movups [r10+0x70], xmm10
    movups [r10+0x80], xmm11
    movups [r10+0x90], xmm12
    movups [r10+0xa0], xmm13
    movups [r10+0xb0], xmm14
    movups [r10+0xc0], xmm15
    movaps xmm6,  [rsp+0x30]
    movaps xmm7,  [rsp+0x40]
    movaps xmm8,  [rsp+0x50]
    movaps xmm9,  [rsp+0x60]
    movaps xmm10, [rsp+0x70]
    movaps xmm11, [rsp+0x80]
    movaps xmm12, [rsp+0x90]
    movaps xmm13, [rsp+0xa0]
    movaps xmm14, [rsp+0xb0]
    movaps xmm15, [rsp+0xc0]
    add rsp, 0xd8
    pop r15
    pop r14
    pop r13
    pop r12
    pop rdi
    pop rsi
    pop rbp
    pop rbx
    ret

.data
.balign 16
.globl xmm_sentinels
xmm_sentinels:
    .quad 0x0606060606060606, 0x6060606060606060
    .quad 0x0707070707070707, 0x7070707070707070
    .quad 0x0808080808080808, 0x8080808080808080
    .quad 0x0909090909090909, 0x9090909090909090
    .quad 0x0a0a0a0a0a0a0a0a, 0xa0a0a0a0a0a0a0a0
    .quad 0x0b0b0b0b0b0b0b0b, 0xb0b0b0b0b0b0b0b0
    .quad 0x0c0c0c0c0c0c0c0c, 0xc0c0c0c0c0c0c0c0
    .quad 0x0d0d0d0d0d0d0d0d, 0xd0d0d0d0d0d0d0d0
    .quad 0x0e0e0e0e0e0e0e0e, 0xe0e0e0e0e0e0e0e0
    .quad 0x0f0f0f0f0f0f0f0f, 0xf0f0f0f0f0f0f0f0
EOF

cat > "$t/run.c" <<'EOF'
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
static void *alloc_pages(size_t n, int exec)
{
    return VirtualAlloc(NULL, n, MEM_COMMIT | MEM_RESERVE,
                        exec ? PAGE_EXECUTE_READWRITE : PAGE_READWRITE);
}
static void protect_rx(void *p, size_t n)
{
    DWORD old;
    VirtualProtect(p, n, PAGE_EXECUTE_READ, &old);
    FlushInstructionCache(GetCurrentProcess(), p, n);
}
static void protect_ro(void *p, size_t n)
{
    DWORD old;
    VirtualProtect(p, n, PAGE_READONLY, &old);
}
static void protect_none(void *p, size_t n)
{
    DWORD old;
    VirtualProtect(p, n, PAGE_NOACCESS, &old);
}
static void free_pages(void *p, size_t n)
{
    (void)n;
    VirtualFree(p, 0, MEM_RELEASE);
}
#else
#include <sys/mman.h>
static void *alloc_pages(size_t n, int exec)
{
    return mmap(0, n, PROT_READ | PROT_WRITE | (exec ? PROT_EXEC : 0),
                MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
}
static void protect_rx(void *p, size_t n) { mprotect(p, n, PROT_READ | PROT_EXEC); }
static void protect_ro(void *p, size_t n) { mprotect(p, n, PROT_READ); }
static void protect_none(void *p, size_t n) { mprotect(p, n, PROT_NONE); }
static void free_pages(void *p, size_t n) { munmap(p, n); }
#endif

struct RegState {
    uint64_t rbx, rbp, r12, r13, r15, rsp_delta;
    uint64_t xmm[20]; // xmm6..xmm15 (10 x 16 bytes)
};
_Static_assert(offsetof(struct RegState, xmm) == 0x30, "RegState.xmm at +0x30");

extern void run_notify(void *routine, void *scene, int64_t count, struct RegState *out);
extern void notify_back(void);
extern const uint64_t xmm_sentinels[20];

struct FakeRenderer {
    void **vtable;
    int64_t index;
    uint8_t pad[0x38 - 16];
    uint8_t node_anchor;
};
struct FakeNode {
    void *ptr;
    uint64_t pad1, pad2;
};
struct FakeScene {
    uint8_t pad1[0x88];
    struct FakeNode *nodes;
    uint8_t pad2[0xC8 - 0x90];
    uint8_t *vis;
};

_Static_assert(offsetof(struct FakeRenderer, node_anchor) == 0x38, "node_anchor+0x38");
_Static_assert(sizeof(struct FakeNode) == 0x18, "FakeNode stride 0x18");
_Static_assert(offsetof(struct FakeScene, nodes) == 0x88, "scene+0x88");
_Static_assert(offsetof(struct FakeScene, vis) == 0xC8, "scene+0xC8");

#define MAX_N 9000
static struct FakeRenderer g_renderers[MAX_N];
static struct FakeNode g_nodes[MAX_N];
static void *g_vtable[0x100 / sizeof(void *)];

enum MutMode {
    MUT_NONE = 0,
    MUT_SET_BIT0 = 1,
    MUT_MIXED = 2,
    MUT_REALLOC_VIS = 3,
};

struct CallLog {
    struct FakeRenderer *ptrs[MAX_N];
    int64_t count;
};

static struct FakeScene *g_active_scene;
static int64_t g_active_n;
static enum MutMode g_mut_mode;
static uint8_t *g_alt_vis;
static struct CallLog g_got_log, g_ref_log;
static struct CallLog *g_cur_log;

static void apply_mutation(struct FakeRenderer *self)
{
    int64_t i = self->index;
    uint8_t *vis = g_active_scene->vis;
    if (g_mut_mode == MUT_SET_BIT0)
    {
        vis[i] = 0x01; // re-read must turn this into 0x02
    }
    else if (g_mut_mode == MUT_MIXED)
    {
        switch (i % 6)
        {
            case 0: vis[i] = 0x01; break; // -> 0x02
            case 1: vis[i] = 0x05; break; // -> 0x02
            case 2: vis[i] = 0x04; break; // -> 0x00
            case 3: vis[i] = 0x00; break; // -> 0x00
            case 4:
                vis[i] = 0x03; // -> 0x02
                if (i + 1 < g_active_n) vis[i + 1] = 0x02; // trigger next in block
                if (i + 32 < g_active_n) vis[i + 32] = 0x02; // trigger later block
                break;
            case 5:
                vis[i] = 0x00; // -> 0x00
                if (i + 1 < g_active_n && vis[i + 1] == 0x02) vis[i + 1] = 0x00; // suppress next
                break;
        }
    }
    else if (g_mut_mode == MUT_REALLOC_VIS)
    {
        // Copy vis into alternate buffer, mutate current byte to 0x01, poison old buffer,
        // and redirect scene->vis so we verify rsi reload after the virtual call.
        memcpy(g_alt_vis, vis, (size_t)g_active_n);
        g_alt_vis[i] = 0x01;
        memset(vis, 0xCC, (size_t)g_active_n);
        g_active_scene->vis = g_alt_vis;
        g_alt_vis = vis;
    }
}

__attribute__((ms_abi)) static void on_became_invisible(struct FakeRenderer *self)
{
    if (g_cur_log->count < MAX_N)
        g_cur_log->ptrs[g_cur_log->count] = self;
    g_cur_log->count++;
    apply_mutation(self);
}

static void ref_notify(struct FakeScene *scene, int64_t n)
{
    for (int64_t i = 0; i < n; i++)
    {
        uint8_t *vis = scene->vis;
        if (vis[i] == 2)
        {
            uint8_t *node = (uint8_t *)scene->nodes[i].ptr;
            struct FakeRenderer *r = node ? (struct FakeRenderer *)(node - 0x38) : NULL;
            on_became_invisible(r);
            vis = scene->vis;
        }
        uint8_t b = vis[i];
        vis[i] = (uint8_t)((b & 1u) << 1);
    }
}

static int check_regs(const char *tag, const struct RegState *st, void *scene, int64_t count)
{
    int bad = 0;
    if (st->rbx != (uint64_t)(uintptr_t)scene) { printf("FAIL [%s]: rbx clobbered\n", tag); bad = 1; }
    if (st->rbp != 0x1122334455667788ULL) { printf("FAIL [%s]: rbp clobbered (%#llx)\n", tag, (unsigned long long)st->rbp); bad = 1; }
    if (st->r12 != 0x2233445566778899ULL) { printf("FAIL [%s]: r12 clobbered (%#llx)\n", tag, (unsigned long long)st->r12); bad = 1; }
    if (st->r13 != 0ULL) { printf("FAIL [%s]: r13 clobbered (%#llx)\n", tag, (unsigned long long)st->r13); bad = 1; }
    if (st->r15 != (uint64_t)count) { printf("FAIL [%s]: r15 clobbered (%llu vs %lld)\n", tag, (unsigned long long)st->r15, (long long)count); bad = 1; }
    if (st->rsp_delta != 0ULL) { printf("FAIL [%s]: rsp delta %lld\n", tag, (long long)st->rsp_delta); bad = 1; }
    for (int i = 0; i < 20; i++)
    {
        if (st->xmm[i] != xmm_sentinels[i])
        {
            printf("FAIL [%s]: xmm%d[%d] clobbered (%#llx vs %#llx)\n",
                   tag, 6 + i / 2, i % 2, (unsigned long long)st->xmm[i], (unsigned long long)xmm_sentinels[i]);
            bad = 1;
            break;
        }
    }
    return bad;
}

static int compare_run(const char *tag, void *code, const uint8_t *input, int64_t n, enum MutMode mut)
{
    static uint8_t buf_got[MAX_N], buf_ref[MAX_N], alt_got[MAX_N], alt_ref[MAX_N];
    memcpy(buf_got, input, (size_t)n);
    memcpy(buf_ref, input, (size_t)n);

    struct FakeScene s_ref = { .nodes = g_nodes, .vis = buf_ref };
    g_active_scene = &s_ref;
    g_active_n = n;
    g_mut_mode = mut;
    g_alt_vis = alt_ref;
    g_ref_log.count = 0;
    g_cur_log = &g_ref_log;
    ref_notify(&s_ref, n);

    struct FakeScene s_got = { .nodes = g_nodes, .vis = buf_got };
    g_active_scene = &s_got;
    g_active_n = n;
    g_mut_mode = mut;
    g_alt_vis = alt_got;
    g_got_log.count = 0;
    g_cur_log = &g_got_log;
    struct RegState regs = {0};
    run_notify(code, &s_got, n, &regs);

    int failed = check_regs(tag, &regs, &s_got, n);
    if (memcmp(s_got.vis, s_ref.vis, (size_t)n) != 0)
    {
        for (int64_t i = 0; i < n; i++)
        {
            if (s_got.vis[i] != s_ref.vis[i])
            {
                printf("FAIL [%s]: vis[%lld] got=%#x want=%#x (in=%#x, n=%lld)\n",
                       tag, (long long)i, s_got.vis[i], s_ref.vis[i], input[i], (long long)n);
                break;
            }
        }
        failed = 1;
    }
    if (g_got_log.count != g_ref_log.count)
    {
        printf("FAIL [%s]: callback count got=%lld want=%lld\n",
               tag, (long long)g_got_log.count, (long long)g_ref_log.count);
        failed = 1;
    }
    else
    {
        for (int64_t i = 0; i < g_ref_log.count; i++)
        {
            if (g_got_log.ptrs[i] != g_ref_log.ptrs[i])
            {
                printf("FAIL [%s]: callback[%lld] ptr got=%p want=%p\n",
                       tag, (long long)i, (void *)g_got_log.ptrs[i], (void *)g_ref_log.ptrs[i]);
                failed = 1;
                break;
            }
        }
    }
    return failed;
}

static uint32_t xorshift(uint32_t *s)
{
    uint32_t x = *s;
    x ^= x << 13; x ^= x >> 17; x ^= x << 5;
    return *s = x;
}

static int run_suite(const char *name, const unsigned char *routine, size_t len, size_t back_slot)
{
    uint8_t *code = (uint8_t *)alloc_pages(4096, 1);
    if (!code) { printf("FAIL [%s]: alloc_pages(code)\n", name); return 1; }
    memcpy(code, routine, len);
    *(void **)(code + back_slot) = (void *)notify_back;
    protect_rx(code, 4096);

    int failed = 0;
    static const int64_t sizes[] = { 0, 1, 2, 15, 16, 17, 31, 32, 33, 63, 64, 65, 513 };
    const size_t nsizes = sizeof sizes / sizeof sizes[0];
    static uint8_t in[MAX_N];
    uint32_t rng = 0x12345678u;

    // 1. Size sweep across all-zero, all-1, all-2, sparse-2, dense-random
    for (size_t si = 0; si < nsizes; si++)
    {
        int64_t n = sizes[si];
        char tag[96];

        memset(in, 0x00, (size_t)n);
        snprintf(tag, sizeof tag, "%s/zero/n=%lld", name, (long long)n);
        failed |= compare_run(tag, code, in, n, MUT_NONE);

        memset(in, 0x01, (size_t)n);
        snprintf(tag, sizeof tag, "%s/ones/n=%lld", name, (long long)n);
        failed |= compare_run(tag, code, in, n, MUT_NONE);

        memset(in, 0x02, (size_t)n);
        snprintf(tag, sizeof tag, "%s/twos/n=%lld", name, (long long)n);
        failed |= compare_run(tag, code, in, n, MUT_NONE);

        for (int64_t i = 0; i < n; i++)
        {
            uint32_t r = xorshift(&rng);
            in[i] = (r & 31) == 0 ? 2 : (r & 7) == 0 ? 1 : 0;
        }
        snprintf(tag, sizeof tag, "%s/sparse/n=%lld", name, (long long)n);
        failed |= compare_run(tag, code, in, n, MUT_NONE);

        for (int64_t i = 0; i < n; i++) in[i] = (uint8_t)(xorshift(&rng) & 0xFF);
        snprintf(tag, sizeof tag, "%s/rand256/n=%lld", name, (long long)n);
        failed |= compare_run(tag, code, in, n, MUT_NONE);
    }

    // 2. All 256 byte values 0x00..0xFF at every alignment offset 0..31 (with and without 0x02)
    for (int off = 0; off < 32; off++)
    {
        int64_t n = off + 256 + (31 - off);
        char tag[96];

        memset(in, 0x00, (size_t)n);
        for (int v = 0; v < 256; v++) in[off + v] = (uint8_t)v;
        snprintf(tag, sizeof tag, "%s/all256/off=%d", name, off);
        failed |= compare_run(tag, code, in, n, MUT_NONE);

        // Replace 0x02 with 0x04 so every non-2 byte hits the pure SIMD vectorized transform!
        in[off + 2] = 0x04;
        snprintf(tag, sizeof tag, "%s/simd255/off=%d", name, off);
        failed |= compare_run(tag, code, in, n, MUT_NONE);
    }

    // 3. Isolated single 0x02 at every lane 0..31 surrounded by 0x00, 0x01, and 0xFF
    static const uint8_t fills[3] = { 0x00, 0x01, 0xFF };
    for (int f = 0; f < 3; f++)
    {
        for (int lane = 0; lane < 32; lane++)
        {
            char tag[96];
            memset(in, fills[f], 64);
            in[lane] = 0x02;
            snprintf(tag, sizeof tag, "%s/lane=%d/fill=%#x", name, lane, fills[f]);
            failed |= compare_run(tag, code, in, 64, MUT_NONE);
        }
    }

    // 4. Callback mutations (bit-0 re-read, forward trigger/suppress, scene->vis reload)
    for (size_t si = 0; si < nsizes; si++)
    {
        int64_t n = sizes[si];
        char tag[96];
        for (int64_t i = 0; i < n; i++)
            in[i] = (i % 7 == 0 || i == n - 1) ? 0x02 : (uint8_t)(i & 5);

        snprintf(tag, sizeof tag, "%s/mut_bit0/n=%lld", name, (long long)n);
        failed |= compare_run(tag, code, in, n, MUT_SET_BIT0);

        snprintf(tag, sizeof tag, "%s/mut_mixed/n=%lld", name, (long long)n);
        failed |= compare_run(tag, code, in, n, MUT_MIXED);

        snprintf(tag, sizeof tag, "%s/mut_realloc/n=%lld", name, (long long)n);
        failed |= compare_run(tag, code, in, n, MUT_REALLOC_VIS);
    }

    // 5. Hardware-enforced zero-write check: pure 4096-byte READONLY all-zero page,
    //    AND 3-page layout (RW | 4096-byte READONLY zeros | RW + 17-byte tail = 8209 bytes).
    {
        uint8_t *ro = (uint8_t *)alloc_pages(4096, 0);
        if (!ro) { printf("FAIL [%s]: alloc ro\n", name); failed = 1; }
        else
        {
            memset(ro, 0, 4096);
            protect_ro(ro, 4096);
            struct FakeScene sc = { .nodes = g_nodes, .vis = ro };
            g_active_scene = &sc; g_active_n = 4096; g_mut_mode = MUT_NONE;
            g_got_log.count = 0; g_cur_log = &g_got_log;
            struct RegState regs = {0};
            run_notify(code, &sc, 4096, &regs);
            failed |= check_regs("ro_pure_4096", &regs, &sc, 4096);
            if (g_got_log.count != 0)
            {
                printf("FAIL [%s/ro_pure_4096]: callbacks=%lld want 0\n", name, (long long)g_got_log.count);
                failed = 1;
            }
            free_pages(ro, 4096);
        }

        uint8_t *pages3 = (uint8_t *)alloc_pages(3 * 4096, 0);
        if (!pages3) { printf("FAIL [%s]: alloc pages3\n", name); failed = 1; }
        else
        {
            int64_t total = 8192 + 17;
            memset(pages3, 0, 3 * 4096);
            pages3[0] = 0x01; pages3[31] = 0x02; pages3[4095] = 0x01;
            // page 1 (4096..8191) stays all-zero and is marked READONLY!
            pages3[8192] = 0x02; pages3[8193] = 0x01; pages3[total - 1] = 0x02;
            protect_ro(pages3 + 4096, 4096);

            struct FakeScene sc = { .nodes = g_nodes, .vis = pages3 };
            g_active_scene = &sc; g_active_n = total; g_mut_mode = MUT_NONE;
            g_got_log.count = 0; g_cur_log = &g_got_log;
            struct RegState regs = {0};
            run_notify(code, &sc, total, &regs);
            failed |= check_regs("ro_mid_page", &regs, &sc, total);
            if (pages3[0] != 2 || pages3[31] != 0 || pages3[4095] != 2 ||
                pages3[8192] != 0 || pages3[8193] != 2 || pages3[total - 1] != 0 ||
                g_got_log.count != 3 ||
                g_got_log.ptrs[0] != &g_renderers[31] ||
                g_got_log.ptrs[1] != &g_renderers[8192] ||
                g_got_log.ptrs[2] != &g_renderers[total - 1])
            {
                printf("FAIL [%s/ro_mid_page]: mismatch (callbacks=%lld)\n", name, (long long)g_got_log.count);
                failed = 1;
            }
            free_pages(pages3, 3 * 4096);
        }
    }

    // 6. Hardware-enforced guard-page OOB check: vis ends right before PAGE_NOACCESS / PROT_NONE
    {
        uint8_t *pages2 = (uint8_t *)alloc_pages(2 * 4096, 0);
        if (!pages2) { printf("FAIL [%s]: alloc pages2\n", name); failed = 1; }
        else
        {
            protect_none(pages2 + 4096, 4096);
            for (size_t si = 0; si < nsizes; si++)
            {
                int64_t n = sizes[si];
                if (n > 4096) continue;
                uint8_t *vis = pages2 + 4096 - n;
                for (int64_t i = 0; i < n; i++) vis[i] = (uint8_t)((i % 5) == 0 ? 2 : (i & 3));
                struct FakeScene sc = { .nodes = g_nodes, .vis = vis };
                g_active_scene = &sc; g_active_n = n; g_mut_mode = MUT_NONE;
                g_got_log.count = 0; g_cur_log = &g_got_log;
                struct RegState regs = {0};
                run_notify(code, &sc, n, &regs);
                char tag[96];
                snprintf(tag, sizeof tag, "%s/guard/n=%lld", name, (long long)n);
                failed |= check_regs(tag, &regs, &sc, n);
            }
            free_pages(pages2, 2 * 4096);
        }
    }

    free_pages(code, 4096);
    if (!failed) printf("OK [%s]: all tests passed\n", name);
    return failed;
}

int main(void)
{
    g_vtable[0xE0 / sizeof(void *)] = (void *)on_became_invisible;
    for (int64_t i = 0; i < MAX_N; i++)
    {
        g_renderers[i].vtable = g_vtable;
        g_renderers[i].index = i;
        g_nodes[i].ptr = &g_renderers[i].node_anchor;
    }

    int failed = 0;
    failed |= run_suite("SSE2", routine_sse2, sizeof routine_sse2, BACK_SLOT_SSE2);

    if (__builtin_cpu_supports("avx2"))
    {
        failed |= run_suite("AVX2", routine_avx2, sizeof routine_avx2, BACK_SLOT_AVX2);
    }
    else
    {
        printf("SKIP [AVX2]: CPU does not support AVX2\n");
    }

    return failed;
}
EOF

gcc -O1 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/enter.S"
"$t/run"
