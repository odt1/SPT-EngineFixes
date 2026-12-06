#!/usr/bin/env bash
# Clean-room verification harness for unity_nav_skip.s (NavObsLoop + NavVelocity + NavCrowd).
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_nav_skip.s" -o "$TMPDIR_WORK/unity_nav_skip.o"

"$PY" - "$DIR/../../Client/NativePatches/UnityLoopPatches.cs" "$DLL" "$TMPDIR_WORK" <<'PY'
import os, re, struct, subprocess, sys

cs_path, dll_path, work = sys.argv[1:]
obj = os.path.join(work, "unity_nav_skip.o")
bin_path = os.path.join(work, "unity_nav_skip.bin")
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

def extract_slots(name):
    m = re.search(rf'{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing {name} in UnityLoopPatches.cs"
    return [(int(a, 16), b) for a, b in re.findall(r'\(\s*0x([0-9A-Fa-f]+)\s*,\s*(\w+)\s*\)', m.group(1))]

d = open(dll_path, "rb").read()
e = struct.unpack_from("<I", d, 0x3C)[0]
n = struct.unpack_from("<H", d, e + 6)[0]
osz = struct.unpack_from("<H", d, e + 20)[0]
opt = e + 24
secs = [struct.unpack_from("<IIII", d, opt + osz + s * 40 + 8) for s in range(n)]
def read_rva(rva, ln):
    for vs, va, rs, rp in secs:
        if va <= rva < va + vs:
            off = rva - va + rp
            return d[off:off+ln]
    raise RuntimeError(f"RVA {hex(rva)} not mapped")

assert extract_const("NavObsLoopRva") == 0xA47740
assert extract_const("NavObsSnapRva") == 0xA47751
assert extract_const("NavObsBodyRva") == 0xA4775F
assert extract_const("NavObsRemoveCrowdRva") == 0xA47945
assert extract_const("NavObsDoneRva") == 0xA47E35
assert extract_array("NavObsLoopOriginal") == read_rva(0xA47740, 17)

assert extract_const("NavVelocityRva") == 0xA47831
assert extract_const("NavVelocityPhysPtrRva") == 0x1CF97E8
assert extract_const("NavVelocityContinueRva") == 0xA4783D
assert extract_const("NavVelocitySkipRva") == 0xA47862
assert extract_array("NavVelocityOriginal") == read_rva(0xA47831, 12)

assert extract_const("NavCrowdRva") == 0xA4791A
assert extract_const("NavCrowdContinueRva") == 0xA4792A
assert extract_const("NavCrowdRemoveRva") == 0xA47945
assert extract_const("NavCrowdSkipRva") == 0xA47E1D
assert extract_array("NavCrowdOriginal") == read_rva(0xA4791A, 16)

no_s, no_e = syms["ef_nav_obs_loop"], syms["ef_nav_obs_loop_end"]
nv_s, nv_e = syms["ef_nav_velocity"], syms["ef_nav_velocity_end"]
nc_s, nc_e = syms["ef_nav_crowd"], syms["ef_nav_crowd_end"]
assert extract_array("NavObsLoopRoutine") == data[no_s:no_e]
assert extract_array("NavVelocityRoutine") == data[nv_s:nv_e]
assert extract_array("NavCrowdRoutine") == data[nc_s:nc_e]

assert extract_slots("NavObsLoopSlots") == [
    (syms["ef_nav_obs_snap_slot"] - no_s, "NavObsSnapRva"),
    (syms["ef_nav_obs_body_slot"] - no_s, "NavObsBodyRva"),
    (syms["ef_nav_obs_remove_crowd_slot"] - no_s, "NavObsRemoveCrowdRva"),
    (syms["ef_nav_obs_done_slot"] - no_s, "NavObsDoneRva"),
]
assert extract_slots("NavVelocitySlots") == [
    (syms["ef_nav_velocity_phys_ptr_slot"] - nv_s, "NavVelocityPhysPtrRva"),
    (syms["ef_nav_velocity_continue_slot"] - nv_s, "NavVelocityContinueRva"),
    (syms["ef_nav_velocity_skip_slot"] - nv_s, "NavVelocitySkipRva"),
]
assert extract_slots("NavCrowdSlots") == [
    (syms["ef_nav_crowd_continue_slot"] - nc_s, "NavCrowdContinueRva"),
    (syms["ef_nav_crowd_remove_slot"] - nc_s, "NavCrowdRemoveRva"),
    (syms["ef_nav_crowd_skip_slot"] - nc_s, "NavCrowdSkipRva"),
]
print(f"bytes OK: NavObsLoop (17B @ 0xA47740, cave {no_e-no_s}B) + NavVelocity (12B @ 0xA47831, cave {nv_e-nv_s}B) + NavCrowd (16B @ 0xA4791A, cave {nc_e-nc_s}B) match UnityPlayer.dll & UnityLoopPatches.cs")
PY

cat > "$TMPDIR_WORK/_tramp_nav.s" <<'EOF'
    .intel_syntax noprefix
    .text

    .globl run_nav_obs_tramp
    .globl ef_no_snap_lbl
    .globl ef_no_body_lbl
    .globl ef_no_remove_lbl
    .globl ef_no_done_lbl
# struct ObsOut { uint64_t rbx, rsi, rdi, r15, saved_r15; int exit_code; }
# int run_nav_obs_tramp(void *cave_rcx, void *mgr_rdx, uint64_t start_idx_r8, void *out_r9)
# Uses stack frame [rbp+0xA0] to emulate UnityPlayer's saved r15 slot; verifies r12/r14 sentinels.
run_nav_obs_tramp:
    push    rbp
    push    rbx
    push    rdi
    push    rsi
    push    r12
    push    r13
    push    r14
    push    r15
    sub     rsp, 0x100
    mov     rbp, rsp            # [rbp + 0xA0] is inside our 0x100-byte local area!
    mov     qword ptr [rbp + 0x00], r9      # save out ptr
    mov     qword ptr [rbp + 0xA0], r8      # initial saved r15
    mov     rax, rcx            # cave
    mov     r13, rdx            # NavMeshManager*
    mov     r15, r8             # index i
    imul    rdi, r8, 0x18       # byte offset i * 24
    xor     r12d, r12d          # r12 == 0 invariant
    mov     r14, 0x1122334455667788
    jmp     rax

ef_no_snap_lbl:
    mov     eax, 1
    jmp     .Lno_finish
ef_no_body_lbl:
    mov     eax, 2
    jmp     .Lno_finish
ef_no_remove_lbl:
    mov     eax, 3
    jmp     .Lno_finish
ef_no_done_lbl:
    mov     eax, 4
.Lno_finish:
    mov     rcx, qword ptr [rbp + 0x00]     # out ptr
    mov     qword ptr [rcx + 0x00], rbx
    mov     qword ptr [rcx + 0x08], rsi
    mov     qword ptr [rcx + 0x10], rdi
    mov     qword ptr [rcx + 0x18], r15
    mov     rdx, qword ptr [rbp + 0xA0]
    mov     qword ptr [rcx + 0x20], rdx
    test    r12, r12
    jnz     .Lno_bad_reg
    mov     rdx, 0x1122334455667788
    cmp     r14, rdx
    jne     .Lno_bad_reg
    mov     dword ptr [rcx + 0x28], eax
    jmp     .Lno_ret
.Lno_bad_reg:
    mov     eax, -99
    mov     dword ptr [rcx + 0x28], eax
.Lno_ret:
    add     rsp, 0x100
    pop     r15
    pop     r14
    pop     r13
    pop     r12
    pop     rsi
    pop     rdi
    pop     rbx
    pop     rbp
    ret

    .globl run_nav_vel_tramp
    .globl ef_nv_cont_lbl
    .globl ef_nv_skip_lbl
# int run_nav_vel_tramp(void *cave_rcx, void *mgr_rdx, void *sentinel_rbx_r8, void **out_rcx_r9)
run_nav_vel_tramp:
    push    rbx
    push    r13
    push    r14
    push    r15
    mov     rax, rcx
    mov     r13, rdx
    mov     rbx, r8
    mov     r14, r8         # save sentinel
    mov     r15, r9         # save out_rcx ptr
    jmp     rax
ef_nv_cont_lbl:
    mov     qword ptr [r15], rcx
    cmp     rbx, r14
    jne     .Lnv_bad_rbx
    mov     eax, 1
    jmp     .Lnv_ret
ef_nv_skip_lbl:
    mov     qword ptr [r15], rcx
    cmp     rbx, r14
    jne     .Lnv_bad_rbx
    xor     eax, eax
    jmp     .Lnv_ret
.Lnv_bad_rbx:
    mov     eax, -99
.Lnv_ret:
    pop     r15
    pop     r14
    pop     r13
    pop     rbx
    ret

    .globl run_nav_crowd_tramp
    .globl ef_nc_cont_lbl
    .globl ef_nc_remove_lbl
    .globl ef_nc_skip_lbl
# int run_nav_crowd_tramp(void *cave_rcx, void *mgr_rdx, void *entry_r8, void **out_rbx_r9)
run_nav_crowd_tramp:
    push    rbx
    push    rdi
    push    rsi
    push    r13
    push    r15
    mov     rax, rcx
    mov     r13, rdx
    mov     rdi, r8
    xor     esi, esi
    mov     r15, r9
    jmp     rax
ef_nc_cont_lbl:
    mov     qword ptr [r15], rbx
    mov     eax, 1
    jmp     .Lnc_ret
ef_nc_remove_lbl:
    mov     qword ptr [r15], rbx
    mov     eax, 2
    jmp     .Lnc_ret
ef_nc_skip_lbl:
    mov     qword ptr [r15], rbx
    xor     eax, eax
.Lnc_ret:
    pop     r15
    pop     r13
    pop     rsi
    pop     rdi
    pop     rbx
    ret
EOF
as --64 "$TMPDIR_WORK/_tramp_nav.s" -o "$TMPDIR_WORK/_tramp_nav.o"

cat > "$TMPDIR_WORK/_test_nav_skip.c" <<'EOF'
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>

extern unsigned char ef_nav_obs_loop[];
extern unsigned char ef_nav_obs_snap_slot[];
extern unsigned char ef_nav_obs_body_slot[];
extern unsigned char ef_nav_obs_remove_crowd_slot[];
extern unsigned char ef_nav_obs_done_slot[];
extern unsigned char ef_nav_obs_loop_end[];

extern unsigned char ef_nav_velocity[];
extern unsigned char ef_nav_velocity_phys_ptr_slot[];
extern unsigned char ef_nav_velocity_continue_slot[];
extern unsigned char ef_nav_velocity_skip_slot[];
extern unsigned char ef_nav_velocity_end[];

extern unsigned char ef_nav_crowd[];
extern unsigned char ef_nav_crowd_continue_slot[];
extern unsigned char ef_nav_crowd_remove_slot[];
extern unsigned char ef_nav_crowd_skip_slot[];
extern unsigned char ef_nav_crowd_end[];

typedef struct {
    uint64_t rbx;
    uint64_t rsi;
    uint64_t rdi;
    uint64_t r15;
    uint64_t saved_r15;
    int32_t exit_code;
} ObsOut;

extern int run_nav_obs_tramp(void *cave, void *mgr, uint64_t start_idx, ObsOut *out);
extern int run_nav_vel_tramp(void *cave, void *mgr, void *sentinel_rbx, void **out_rcx);
extern int run_nav_crowd_tramp(void *cave, void *mgr, void *entry, void **out_rbx);

extern void ef_no_snap_lbl(void);
extern void ef_no_body_lbl(void);
extern void ef_no_remove_lbl(void);
extern void ef_no_done_lbl(void);
extern void ef_nv_cont_lbl(void);
extern void ef_nv_skip_lbl(void);
extern void ef_nc_cont_lbl(void);
extern void ef_nc_remove_lbl(void);
extern void ef_nc_skip_lbl(void);

typedef struct {
    uint8_t bytes[0x2C0];
} FakeAgent;

typedef struct {
    uint8_t pad0[0x80];
    int32_t maxAgents;
    uint8_t pad1[0x1C];
    FakeAgent *agents;
} FakeCrowd;

typedef struct {
    uint8_t pad0[0xA4];
    int32_t dirtyFlags;
    int32_t carvingState;
    uint8_t pad1[0x14];
} FakeObstacle;

typedef struct {
    FakeObstacle *obstaclePtr;
    int32_t carveId;
    int32_t pad;
    uint64_t crowdHandle;
} FakeEntry;

typedef struct {
    uint8_t pad0[0x40];
    FakeEntry *obstaclesData;
    uint64_t pad1;
    uint64_t obstaclesSize;
    uint8_t pad2[0x38];
    FakeCrowd *crowd;
} FakeNavMgr;

_Static_assert(offsetof(FakeCrowd, maxAgents) == 0x80, "maxAgents");
_Static_assert(offsetof(FakeCrowd, agents) == 0xA0, "agents");
_Static_assert(offsetof(FakeObstacle, dirtyFlags) == 0xA4, "dirtyFlags");
_Static_assert(offsetof(FakeObstacle, carvingState) == 0xA8, "carvingState");
_Static_assert(offsetof(FakeEntry, crowdHandle) == 0x10, "crowdHandle");
_Static_assert(sizeof(FakeEntry) == 0x18, "FakeEntry size");
_Static_assert(offsetof(FakeNavMgr, obstaclesData) == 0x40, "obstaclesData");
_Static_assert(offsetof(FakeNavMgr, obstaclesSize) == 0x50, "obstaclesSize");
_Static_assert(offsetof(FakeNavMgr, crowd) == 0x90, "crowd");

int main(void) {
    void *fakePhysGlobal = (void *)0x12345678ULL;
    void *sentinelRbx = (void *)0xCAFEBABEULL;

    size_t no_len = (size_t)(ef_nav_obs_loop_end - ef_nav_obs_loop);
    unsigned char *no_mem = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    memcpy(no_mem, ef_nav_obs_loop, no_len);
    uint64_t p_nos = (uint64_t)(uintptr_t)&ef_no_snap_lbl;
    uint64_t p_nob = (uint64_t)(uintptr_t)&ef_no_body_lbl;
    uint64_t p_nor = (uint64_t)(uintptr_t)&ef_no_remove_lbl;
    uint64_t p_nod = (uint64_t)(uintptr_t)&ef_no_done_lbl;
    memcpy(no_mem + (ef_nav_obs_snap_slot - ef_nav_obs_loop), &p_nos, 8);
    memcpy(no_mem + (ef_nav_obs_body_slot - ef_nav_obs_loop), &p_nob, 8);
    memcpy(no_mem + (ef_nav_obs_remove_crowd_slot - ef_nav_obs_loop), &p_nor, 8);
    memcpy(no_mem + (ef_nav_obs_done_slot - ef_nav_obs_loop), &p_nod, 8);

    size_t nv_len = (size_t)(ef_nav_velocity_end - ef_nav_velocity);
    unsigned char *nv_mem = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    memcpy(nv_mem, ef_nav_velocity, nv_len);
    uint64_t p_phys = (uint64_t)(uintptr_t)&fakePhysGlobal;
    uint64_t p_nvc  = (uint64_t)(uintptr_t)&ef_nv_cont_lbl;
    uint64_t p_nvs  = (uint64_t)(uintptr_t)&ef_nv_skip_lbl;
    memcpy(nv_mem + (ef_nav_velocity_phys_ptr_slot - ef_nav_velocity), &p_phys, 8);
    memcpy(nv_mem + (ef_nav_velocity_continue_slot - ef_nav_velocity), &p_nvc, 8);
    memcpy(nv_mem + (ef_nav_velocity_skip_slot - ef_nav_velocity), &p_nvs, 8);

    size_t nc_len = (size_t)(ef_nav_crowd_end - ef_nav_crowd);
    unsigned char *nc_mem = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    memcpy(nc_mem, ef_nav_crowd, nc_len);
    uint64_t p_ncc = (uint64_t)(uintptr_t)&ef_nc_cont_lbl;
    uint64_t p_ncr = (uint64_t)(uintptr_t)&ef_nc_remove_lbl;
    uint64_t p_ncs = (uint64_t)(uintptr_t)&ef_nc_skip_lbl;
    memcpy(nc_mem + (ef_nav_crowd_continue_slot - ef_nav_crowd), &p_ncc, 8);
    memcpy(nc_mem + (ef_nav_crowd_remove_slot - ef_nav_crowd), &p_ncr, 8);
    memcpy(nc_mem + (ef_nav_crowd_skip_slot - ef_nav_crowd), &p_ncs, 8);

    FakeNavMgr mgr;
    FakeCrowd crowd;
    FakeAgent agents[4];
    FakeEntry entry;
    FakeObstacle obs[20];
    FakeEntry entries[20];
    memset(&mgr, 0, sizeof(mgr));
    memset(&crowd, 0, sizeof(crowd));
    memset(agents, 0, sizeof(agents));
    memset(&entry, 0, sizeof(entry));
    memset(obs, 0, sizeof(obs));
    memset(entries, 0, sizeof(entries));
    for (int i = 0; i < 20; i++) {
        entries[i].obstaclePtr = &obs[i];
        entries[i].carveId = -1;
    }

    void *rcx = NULL;
    void *crbx = NULL;
    ObsOut out;

    // --- NavVelocity & NavCrowd tests ---
    // 1. crowd == NULL -> both skip
    if (run_nav_vel_tramp(nv_mem, &mgr, sentinelRbx, &rcx) != 0) return 1;
    if (run_nav_crowd_tramp(nc_mem, &mgr, &entry, &crbx) != 0 || crbx != NULL) return 2;

    // 2. crowd != NULL, 0 agents active -> both skip
    mgr.crowd = &crowd;
    crowd.maxAgents = 4;
    crowd.agents = agents;
    if (run_nav_vel_tramp(nv_mem, &mgr, sentinelRbx, &rcx) != 0) return 3;
    if (run_nav_crowd_tramp(nc_mem, &mgr, &entry, &crbx) != 0 || crbx != &crowd) return 4;

    // 3. 0 agents active, stale crowdHandle -> NavCrowd MUST jump to Remove (exit 2), NOT Continue (1)!
    entry.crowdHandle = 0x999;
    if (run_nav_crowd_tramp(nc_mem, &mgr, &entry, &crbx) != 2 || crbx != &crowd) return 5;
    entry.crowdHandle = 0;

    // 4. Last agent slot (index 3) active -> both continue (1), nav_vel loads fakePhysGlobal in rcx
    agents[3].bytes[0x2BA] = 1;
    if (run_nav_vel_tramp(nv_mem, &mgr, sentinelRbx, &rcx) != 1 || rcx != fakePhysGlobal) return 6;
    if (run_nav_crowd_tramp(nc_mem, &mgr, &entry, &crbx) != 1 || crbx != &crowd) return 7;

    // 5. Agent active, but fakePhysGlobal == NULL -> nav_vel skips cleanly
    fakePhysGlobal = NULL;
    if (run_nav_vel_tramp(nv_mem, &mgr, sentinelRbx, &rcx) != 0) return 8;
    agents[3].bytes[0x2BA] = 0;

    // --- NavObsLoop tests ---
    mgr.obstaclesData = entries;
    mgr.obstaclesSize = 20;

    // 6. All 20 obstacles clean, 0 active agents -> skips entire array in one shot (exercises prefetch i+8)
    memset(&out, 0, sizeof(out));
    if (run_nav_obs_tramp(no_mem, &mgr, 0, &out) != 4 || out.r15 != 20 || out.saved_r15 != 20) return 10;

    // 7. Small count (< 8, e.g. 3 obstacles) -> no OOB prefetch, skips all 3 cleanly
    mgr.obstaclesSize = 3;
    if (run_nav_obs_tramp(no_mem, &mgr, 0, &out) != 4 || out.r15 != 3 || out.saved_r15 != 3) return 11;

    // 8. Empty count (0 obstacles) -> exits done cleanly
    mgr.obstaclesSize = 0;
    if (run_nav_obs_tramp(no_mem, &mgr, 0, &out) != 4 || out.r15 != 0) return 12;

    // 9. Mixed array of 20 obstacles:
    //    - index 4: dirtyFlags = 8 (SnapshotTransform -> snap = 1)
    //    - index 9: dirtyFlags = 7 (Transform moved -> body = 2)
    //    - index 13: carvingState = 1 (Moving countdown -> body = 2)
    //    - index 17: stale crowdHandle = 0x42 (stale -> remove = 3 with rbx == &crowd)
    //    - rest clean -> finish at 20 (done = 4)
    mgr.obstaclesSize = 20;
    obs[4].dirtyFlags = 8;
    obs[9].dirtyFlags = 7;
    obs[13].carvingState = 1;
    entries[17].crowdHandle = 0x42;

    if (run_nav_obs_tramp(no_mem, &mgr, 0, &out) != 1 || out.r15 != 4 || out.saved_r15 != 4 || out.rdi != 4 * 0x18 || out.rbx != (uint64_t)(uintptr_t)&obs[4] || out.rsi != (uint64_t)(uintptr_t)entries) return 13;
    if (run_nav_obs_tramp(no_mem, &mgr, 5, &out) != 2 || out.r15 != 9 || out.saved_r15 != 9 || out.rdi != 9 * 0x18 || out.rbx != (uint64_t)(uintptr_t)&obs[9]) return 14;
    if (run_nav_obs_tramp(no_mem, &mgr, 10, &out) != 2 || out.r15 != 13 || out.saved_r15 != 13 || out.rdi != 13 * 0x18 || out.rbx != (uint64_t)(uintptr_t)&obs[13]) return 15;
    if (run_nav_obs_tramp(no_mem, &mgr, 14, &out) != 3 || out.r15 != 17 || out.saved_r15 != 17 || out.rdi != 17 * 0x18 || out.rbx != (uint64_t)(uintptr_t)&crowd) return 16;
    if (run_nav_obs_tramp(no_mem, &mgr, 18, &out) != 4 || out.r15 != 20 || out.saved_r15 != 20) return 17;

    // 10. Stale crowdHandle when crowd == NULL -> skips safely instead of jumping to Remove with rbx == NULL
    obs[4].dirtyFlags = 0;
    obs[9].dirtyFlags = 0;
    obs[13].carvingState = 0;
    mgr.crowd = NULL;
    if (run_nav_obs_tramp(no_mem, &mgr, 0, &out) != 4 || out.r15 != 20) return 18;
    mgr.crowd = &crowd;
    entries[17].crowdHandle = 0;

    // 11. Active agent present -> vanilla path immediately at index 0 (body = 2 for clean obs[0], snap = 1 for bit 3)
    agents[0].bytes[0x2BA] = 1;
    if (run_nav_obs_tramp(no_mem, &mgr, 0, &out) != 2 || out.r15 != 0 || out.rbx != (uint64_t)(uintptr_t)&obs[0]) return 19;
    obs[0].dirtyFlags = 0x0F;
    if (run_nav_obs_tramp(no_mem, &mgr, 0, &out) != 1 || out.r15 != 0 || out.rbx != (uint64_t)(uintptr_t)&obs[0]) return 20;

    VirtualFree(no_mem, 0, MEM_RELEASE);
    VirtualFree(nv_mem, 0, MEM_RELEASE);
    VirtualFree(nc_mem, 0, MEM_RELEASE);
    printf("PASS ef_nav_obs_loop (%zu B) + ef_nav_velocity (%zu B) + ef_nav_crowd (%zu B) [all 11 scenarios]\n", no_len, nv_len, nc_len);
    return 0;
}
EOF

gcc -O2 "$TMPDIR_WORK/_test_nav_skip.c" "$TMPDIR_WORK/_tramp_nav.o" "$TMPDIR_WORK/unity_nav_skip.o" -o "$TMPDIR_WORK/_test_nav_skip.exe"
"$TMPDIR_WORK/_test_nav_skip.exe"
