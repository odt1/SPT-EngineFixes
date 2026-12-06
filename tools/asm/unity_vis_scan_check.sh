#!/usr/bin/env bash
# Clean-room verification harness for unity_vis_scan.s (SSE2 + AVX2).
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_vis_scan.s" -o "$TMPDIR_WORK/unity_vis_scan.o"

"$PY" - "$DIR/../../Client/NativePatches/UnityLoopPatches.cs" "$DLL" "$TMPDIR_WORK" <<'PY'
import os, re, struct, subprocess, sys

cs_path, dll_path, work = sys.argv[1:]
obj = os.path.join(work, "unity_vis_scan.o")
bin_path = os.path.join(work, "unity_vis_scan.bin")
nm = subprocess.check_output(["nm", "-n", obj], text=True)
syms = {}
for line in nm.splitlines():
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

subprocess.check_call(["objcopy", "-O", "binary", "-j", ".text", obj, bin_path])
data = open(bin_path, "rb").read()

src = open(cs_path, encoding="utf-8").read()
def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name} in UnityLoopPatches.cs"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+(?:long|int)\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f"missing const {name} in UnityLoopPatches.cs"
    return int(m.group(1), 16)

assert extract_const("VisibilityScanRva") == 0x3EE942
assert extract_const("VisibilityScanExitRva") == 0x3EE981

d = open(dll_path, "rb").read()
e = struct.unpack_from("<I", d, 0x3C)[0]
n = struct.unpack_from("<H", d, e + 6)[0]
osz = struct.unpack_from("<H", d, e + 20)[0]
opt = e + 24
at = None
for s in range(n):
    vs, va, rs, rp = struct.unpack_from("<IIII", d, opt + osz + s * 40 + 8)
    if va <= 0x3EE942 < va + vs:
        at = 0x3EE942 - va + rp
        break
assert at is not None
orig_cs = extract_array("VisibilityScanOriginal")
assert orig_cs == d[at:at + 14], "VisibilityScanOriginal differs from UnityPlayer.dll at 0x3EE942"

for sym_name, cs_arr, cs_slot in [
    ("ef_vis_scan_sse2", "VisibilityScanSse2", "VisibilityScanSse2ExitSlot"),
    ("ef_vis_scan_avx2", "VisibilityScanAvx2", "VisibilityScanAvx2ExitSlot"),
]:
    s = syms[sym_name]
    e = syms[sym_name + "_end"]
    slot = syms[sym_name + "_exit_slot"] - s
    chunk = data[s:e]
    assert extract_array(cs_arr) == chunk, f"{cs_arr} differs from assembled {sym_name}"
    assert extract_const(cs_slot) == slot, f"{cs_slot} mismatch"
    print(f"SYMBOL {sym_name}: len={len(chunk)} exit_slot_off=0x{slot:x} (matches UnityLoopPatches.cs)")
print("bytes OK: VisibilityScanOriginal (14B @ 0x3EE942) matches UnityPlayer.dll & UnityLoopPatches.cs")
PY

cat > "$TMPDIR_WORK/_tramp_vis.s" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl run_vis_cave_tramp
    .globl ef_test_vis_ret
# void run_vis_cave_tramp(void *cave_rcx, void *scene_rdx, uint64_t count_r8)
run_vis_cave_tramp:
    push    rbx
    push    rdi
    push    rsi
    push    r13
    push    r14
    push    r15
    sub     rsp, 0x28
    mov     rax, rcx
    mov     rbx, rdx
    mov     r15, r8
    xor     r13d, r13d
    xor     edi, edi
    xor     esi, esi
    jmp     rax
ef_test_vis_ret:
    add     rsp, 0x28
    pop     r15
    pop     r14
    pop     r13
    pop     rsi
    pop     rdi
    pop     rbx
    ret
EOF
as --64 "$TMPDIR_WORK/_tramp_vis.s" -o "$TMPDIR_WORK/_tramp_vis.o"

cat > "$TMPDIR_WORK/_test_vis_scan.c" <<'EOF'
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>

extern unsigned char ef_vis_scan_sse2[];
extern unsigned char ef_vis_scan_sse2_exit_slot[];
extern unsigned char ef_vis_scan_sse2_end[];

extern unsigned char ef_vis_scan_avx2[];
extern unsigned char ef_vis_scan_avx2_exit_slot[];
extern unsigned char ef_vis_scan_avx2_end[];

extern void run_vis_cave_tramp(void *cave, void *scene, uint64_t count);
extern void ef_test_vis_ret(void);

typedef struct {
    void *vtbl;
    uint8_t pad[0x30];
    int id;
    int called;
} FakeRenderer;

typedef struct {
    void *nodePtr;
    uint64_t pad1;
    uint64_t pad2;
} FakeNodeSlot;

typedef struct {
    uint8_t pad0[0x88];
    FakeNodeSlot *nodes;
    uint8_t pad1[0x38];
    uint8_t *flags;
} FakeRendererScene;

_Static_assert(offsetof(FakeRendererScene, nodes) == 0x88, "nodes offset");
_Static_assert(offsetof(FakeRendererScene, flags) == 0xC8, "flags offset");
_Static_assert(sizeof(FakeNodeSlot) == 0x18, "node stride");

static FakeRendererScene *g_scene = NULL;
static uint8_t *g_alt_flags = NULL;
static int g_realloc_on_id = -1;
static int g_mutate_on_id = -1;
static int g_mutate_clear_id1 = -1;
static int g_mutate_clear_id2 = -1;
static int g_mutate_set_id1 = -1;
static int g_mutate_set_id2 = -1;
static int g_call_order[512];
static int g_call_count = 0;

static void __attribute__((noinline)) fake_notify_visible(void *self) {
    FakeRenderer *r = (FakeRenderer *)self;
    r->called++;
    if (g_call_count < 512)
        g_call_order[g_call_count++] = r->id;
    // Simulate reallocation of [rbx + 0xC8] inside virtual callback
    if (r->id == g_realloc_on_id && g_alt_flags != NULL) {
        g_scene->flags = g_alt_flags;
    }
    // Simulate re-entrant mutation of later lanes inside the same 16B/32B chunk
    if (r->id == g_mutate_on_id) {
        if (g_mutate_clear_id1 >= 0) g_scene->flags[g_mutate_clear_id1] = 5;
        if (g_mutate_clear_id2 >= 0) g_scene->flags[g_mutate_clear_id2] = 0;
        if (g_mutate_set_id1 >= 0)   g_scene->flags[g_mutate_set_id1] = 1;
        if (g_mutate_set_id2 >= 0)   g_scene->flags[g_mutate_set_id2] = 1;
    }
}

static void *g_vtbl[64];

static int test_variant(const char *name, const unsigned char *code, size_t len, size_t exit_off) {
    unsigned char *mem = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!mem) return 1;
    memcpy(mem, code, len);
    uint64_t ret_addr = (uint64_t)(uintptr_t)&ef_test_vis_ret;
    memcpy(mem + exit_off, &ret_addr, 8);

    const int sizes[] = {1, 2, 7, 15, 16, 17, 31, 32, 33, 63, 64, 65, 137};
    for (size_t si = 0; si < sizeof(sizes) / sizeof(sizes[0]); si++) {
        int n = sizes[si];
        FakeRenderer *rends = (FakeRenderer *)calloc((size_t)n, sizeof(FakeRenderer));
        FakeNodeSlot *nodes = (FakeNodeSlot *)calloc((size_t)n, sizeof(FakeNodeSlot));
        uint8_t *flags1 = (uint8_t *)calloc((size_t)n + 64, 1);
        uint8_t *flags2 = (uint8_t *)calloc((size_t)n + 64, 1);

        int expected_ids[512];
        int expected_n = 0;
        for (int i = 0; i < n; i++) {
            rends[i].vtbl = g_vtbl;
            rends[i].id = i;
            nodes[i].nodePtr = (uint8_t *)&rends[i] + 0x38;
            uint8_t v = (uint8_t)((i * 7 + (int)si) % 11 == 0 ? 1 : ((i % 5) == 0 ? 3 : ((i % 4) == 0 ? 5 : 0)));
            if (i == n - 1 && (si % 2 == 0)) v = 1;
            flags1[i] = v;
            flags2[i] = v;
            if (v == 1) expected_ids[expected_n++] = i;
        }

        FakeRendererScene scene;
        memset(&scene, 0, sizeof(scene));
        scene.nodes = nodes;
        scene.flags = flags1;
        g_scene = &scene;
        g_alt_flags = flags2;
        g_realloc_on_id = (expected_n > 0) ? expected_ids[0] : -1;
        g_mutate_on_id = -1;
        g_mutate_clear_id1 = g_mutate_clear_id2 = g_mutate_set_id1 = g_mutate_set_id2 = -1;
        g_call_count = 0;

        run_vis_cave_tramp(mem, &scene, (uint64_t)n);

        if (g_call_count != expected_n) {
            fprintf(stderr, "FAIL %s n=%d: call_count=%d expected=%d\n", name, n, g_call_count, expected_n);
            return 1;
        }
        for (int k = 0; k < expected_n; k++) {
            if (g_call_order[k] != expected_ids[k]) {
                fprintf(stderr, "FAIL %s n=%d: order[%d]=%d expected=%d\n", name, n, k, g_call_order[k], expected_ids[k]);
                return 1;
            }
            if (rends[expected_ids[k]].called != 1) {
                fprintf(stderr, "FAIL %s n=%d: called[%d]=%d\n", name, n, expected_ids[k], rends[expected_ids[k]].called);
                return 1;
            }
            if (scene.flags[expected_ids[k]] != 5) {
                fprintf(stderr, "FAIL %s n=%d: flag[%d]=%u expected=5\n", name, n, expected_ids[k], scene.flags[expected_ids[k]]);
                return 1;
            }
        }
        for (int i = 0; i < n; i++) {
            int was1 = 0;
            for (int k = 0; k < expected_n; k++) if (expected_ids[k] == i) was1 = 1;
            if (!was1 && rends[i].called != 0) {
                fprintf(stderr, "FAIL %s n=%d: spurious call at %d\n", name, n, i);
                return 1;
            }
        }

        free(rends);
        free(nodes);
        free(flags1);
        free(flags2);
    }

    // Re-entrant callback mutation test (with and without simultaneous flags reallocation):
    // Inside a single 16B & 32B chunk [0..31], lanes 2, 11, 25 start as 1; lanes 14, 29 start as 0.
    // Callback on lane 2 sets lane 11 -> 5, lane 25 -> 0, lane 14 -> 1, lane 29 -> 1.
    // Lanes 11 and 25 MUST NOT fire; lanes 14 and 29 MUST fire; exact order: [2, 14, 29, 40].
    for (int with_realloc = 0; with_realloc <= 1; with_realloc++) {
        enum { N = 69 };
        FakeRenderer *rends = (FakeRenderer *)calloc(N, sizeof(FakeRenderer));
        FakeNodeSlot *nodes = (FakeNodeSlot *)calloc(N, sizeof(FakeNodeSlot));
        uint8_t *flags1 = (uint8_t *)calloc(N + 64, 1);
        uint8_t *flags2 = (uint8_t *)calloc(N + 64, 1);
        for (int i = 0; i < N; i++) {
            rends[i].vtbl = g_vtbl;
            rends[i].id = i;
            nodes[i].nodePtr = (uint8_t *)&rends[i] + 0x38;
        }
        flags1[2] = flags2[2] = 1;
        flags1[11] = flags2[11] = 1;
        flags1[25] = flags2[25] = 1;
        flags1[40] = flags2[40] = 1;
        flags1[67] = flags2[67] = 1; // tail lane

        FakeRendererScene scene;
        memset(&scene, 0, sizeof(scene));
        scene.nodes = nodes;
        scene.flags = flags1;
        g_scene = &scene;
        g_alt_flags = flags2;
        g_realloc_on_id = with_realloc ? 2 : -1;
        g_mutate_on_id = 2;
        g_mutate_clear_id1 = 11;
        g_mutate_clear_id2 = 25;
        g_mutate_set_id1 = 14;
        g_mutate_set_id2 = 29;
        g_call_count = 0;

        run_vis_cave_tramp(mem, &scene, N);

        const int want_order[] = { 2, 14, 29, 40, 67 };
        const int want_n = (int)(sizeof(want_order) / sizeof(want_order[0]));
        if (g_call_count != want_n) {
            fprintf(stderr, "FAIL %s reentrant(realloc=%d): call_count=%d expected=%d\n",
                    name, with_realloc, g_call_count, want_n);
            return 1;
        }
        for (int k = 0; k < want_n; k++) {
            if (g_call_order[k] != want_order[k]) {
                fprintf(stderr, "FAIL %s reentrant(realloc=%d): order[%d]=%d expected=%d\n",
                        name, with_realloc, k, g_call_order[k], want_order[k]);
                return 1;
            }
        }
        if (rends[11].called != 0 || rends[25].called != 0) {
            fprintf(stderr, "FAIL %s reentrant(realloc=%d): mutated lanes fired! called[11]=%d called[25]=%d\n",
                    name, with_realloc, rends[11].called, rends[25].called);
            return 1;
        }
        if (scene.flags[2] != 5 || scene.flags[11] != 5 || scene.flags[25] != 0 ||
            scene.flags[14] != 5 || scene.flags[29] != 5 || scene.flags[40] != 5 || scene.flags[67] != 5) {
            fprintf(stderr, "FAIL %s reentrant(realloc=%d): bad final flags [%u,%u,%u,%u,%u,%u,%u]\n",
                    name, with_realloc, scene.flags[2], scene.flags[11], scene.flags[25],
                    scene.flags[14], scene.flags[29], scene.flags[40], scene.flags[67]);
            return 1;
        }

        free(rends);
        free(nodes);
        free(flags1);
        free(flags2);
    }

    VirtualFree(mem, 0, MEM_RELEASE);
    printf("PASS %s (%zu bytes, realloc-safe + reentrant same-chunk mutation safe, all %zu sizes)\n",
           name, len, sizeof(sizes) / sizeof(sizes[0]));
    return 0;
}

int main(void) {
    g_vtbl[0xD8 / 8] = (void *)&fake_notify_visible;
    int rc = 0;
    rc |= test_variant("ef_vis_scan_sse2", ef_vis_scan_sse2,
                       (size_t)(ef_vis_scan_sse2_end - ef_vis_scan_sse2),
                       (size_t)(ef_vis_scan_sse2_exit_slot - ef_vis_scan_sse2));
    rc |= test_variant("ef_vis_scan_avx2", ef_vis_scan_avx2,
                       (size_t)(ef_vis_scan_avx2_end - ef_vis_scan_avx2),
                       (size_t)(ef_vis_scan_avx2_exit_slot - ef_vis_scan_avx2));
    return rc;
}
EOF

gcc -O2 "$TMPDIR_WORK/_test_vis_scan.c" "$TMPDIR_WORK/_tramp_vis.o" "$TMPDIR_WORK/unity_vis_scan.o" -o "$TMPDIR_WORK/_test_vis_scan.exe"
"$TMPDIR_WORK/_test_vis_scan.exe"
