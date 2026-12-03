#!/usr/bin/env bash
# Clean-room verification harness for unity_nav_skip.s (NavVelocity + NavCrowd).
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$DIR"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"

as --64 unity_nav_skip.s -o unity_nav_skip.o

"$PY" - "$DIR/../../Client/NativePatches/UnityLoopPatches.cs" "$DLL" <<'PY'
import re, struct, subprocess, sys

cs_path, dll_path = sys.argv[1:]
obj = "unity_nav_skip.o"
nm = subprocess.check_output(["nm", "-n", obj], text=True)
syms = {}
for line in nm.splitlines():
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

subprocess.check_call(["objcopy", "-O", "binary", "-j", ".text", obj, "unity_nav_skip.bin"])
data = open("unity_nav_skip.bin", "rb").read()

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

assert extract_const("NavVelocityRva") == 0xA47831
assert extract_const("NavVelocityPhysPtrRva") == 0x1CF97E8
assert extract_const("NavVelocityContinueRva") == 0xA4783D
assert extract_const("NavVelocitySkipRva") == 0xA47862
assert extract_array("NavVelocityOriginal") == read_rva(0xA47831, 12)

assert extract_const("NavCrowdRva") == 0xA4791A
assert extract_const("NavCrowdContinueRva") == 0xA4792A
assert extract_const("NavCrowdSkipRva") == 0xA47E1D
assert extract_array("NavCrowdOriginal") == read_rva(0xA4791A, 16)

nv_s, nv_e = syms["ef_nav_velocity"], syms["ef_nav_velocity_end"]
nc_s, nc_e = syms["ef_nav_crowd"], syms["ef_nav_crowd_end"]
assert extract_array("NavVelocityRoutine") == data[nv_s:nv_e]
assert extract_array("NavCrowdRoutine") == data[nc_s:nc_e]
assert extract_slots("NavVelocitySlots") == [
    (syms["ef_nav_velocity_phys_ptr_slot"] - nv_s, "NavVelocityPhysPtrRva"),
    (syms["ef_nav_velocity_continue_slot"] - nv_s, "NavVelocityContinueRva"),
    (syms["ef_nav_velocity_skip_slot"] - nv_s, "NavVelocitySkipRva"),
]
assert extract_slots("NavCrowdSlots") == [
    (syms["ef_nav_crowd_continue_slot"] - nc_s, "NavCrowdContinueRva"),
    (syms["ef_nav_crowd_skip_slot"] - nc_s, "NavCrowdSkipRva"),
]
print(f"bytes OK: NavVelocity (12B @ 0xA47831, cave {nv_e-nv_s}B) + NavCrowd (16B @ 0xA4791A, cave {nc_e-nc_s}B) match UnityPlayer.dll & UnityLoopPatches.cs")
PY

cat > _tramp_nav.s <<'EOF'
    .intel_syntax noprefix
    .text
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
as --64 _tramp_nav.s -o _tramp_nav.o

cat > _test_nav_skip.c <<'EOF'
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>

extern unsigned char ef_nav_velocity[];
extern unsigned char ef_nav_velocity_phys_ptr_slot[];
extern unsigned char ef_nav_velocity_continue_slot[];
extern unsigned char ef_nav_velocity_skip_slot[];
extern unsigned char ef_nav_velocity_end[];

extern unsigned char ef_nav_crowd[];
extern unsigned char ef_nav_crowd_continue_slot[];
extern unsigned char ef_nav_crowd_skip_slot[];
extern unsigned char ef_nav_crowd_end[];

extern int run_nav_vel_tramp(void *cave, void *mgr, void *sentinel_rbx, void **out_rcx);
extern int run_nav_crowd_tramp(void *cave, void *mgr, void *entry, void **out_rbx);
extern void ef_nv_cont_lbl(void);
extern void ef_nv_skip_lbl(void);
extern void ef_nc_cont_lbl(void);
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
    uint8_t pad0[0x90];
    FakeCrowd *crowd;
} FakeNavMgr;

typedef struct {
    uint64_t obstaclePtr;
    int32_t carveId;
    int32_t pad;
    uint64_t crowdHandle;
} FakeEntry;

_Static_assert(offsetof(FakeCrowd, maxAgents) == 0x80, "maxAgents");
_Static_assert(offsetof(FakeCrowd, agents) == 0xA0, "agents");
_Static_assert(offsetof(FakeNavMgr, crowd) == 0x90, "crowd");
_Static_assert(offsetof(FakeEntry, crowdHandle) == 0x10, "crowdHandle");

int main(void) {
    void *fakePhysGlobal = (void *)0x12345678ULL;
    void *sentinelRbx = (void *)0xCAFEBABEULL;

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
    uint64_t p_ncs = (uint64_t)(uintptr_t)&ef_nc_skip_lbl;
    memcpy(nc_mem + (ef_nav_crowd_continue_slot - ef_nav_crowd), &p_ncc, 8);
    memcpy(nc_mem + (ef_nav_crowd_skip_slot - ef_nav_crowd), &p_ncs, 8);

    FakeNavMgr mgr;
    FakeCrowd crowd;
    FakeAgent agents[4];
    FakeEntry entry;
    memset(&mgr, 0, sizeof(mgr));
    memset(&crowd, 0, sizeof(crowd));
    memset(agents, 0, sizeof(agents));
    memset(&entry, 0, sizeof(entry));

    void *rcx = NULL;
    void *crbx = NULL;

    // 1. crowd == NULL -> both skip
    if (run_nav_vel_tramp(nv_mem, &mgr, sentinelRbx, &rcx) != 0) return 1;
    if (run_nav_crowd_tramp(nc_mem, &mgr, &entry, &crbx) != 0 || crbx != NULL) return 2;

    // 2. crowd != NULL, 0 agents active -> both skip
    mgr.crowd = &crowd;
    crowd.maxAgents = 4;
    crowd.agents = agents;
    if (run_nav_vel_tramp(nv_mem, &mgr, sentinelRbx, &rcx) != 0) return 3;
    if (run_nav_crowd_tramp(nc_mem, &mgr, &entry, &crbx) != 0 || crbx != &crowd) return 4;

    // 3. 0 agents active, BUT obstacle holds live crowdHandle -> NavCrowd MUST continue for cleanup!
    entry.crowdHandle = 0x999;
    if (run_nav_crowd_tramp(nc_mem, &mgr, &entry, &crbx) != 1 || crbx != &crowd) return 5;
    entry.crowdHandle = 0;

    // 4. Last agent slot (index 3) active -> both continue, nav_vel loads fakePhysGlobal in rcx
    agents[3].bytes[0x2BA] = 1;
    if (run_nav_vel_tramp(nv_mem, &mgr, sentinelRbx, &rcx) != 1 || rcx != fakePhysGlobal) return 6;
    if (run_nav_crowd_tramp(nc_mem, &mgr, &entry, &crbx) != 1 || crbx != &crowd) return 7;

    // 5. Agent active, but fakePhysGlobal == NULL -> nav_vel skips cleanly
    fakePhysGlobal = NULL;
    if (run_nav_vel_tramp(nv_mem, &mgr, sentinelRbx, &rcx) != 0) return 8;

    VirtualFree(nv_mem, 0, MEM_RELEASE);
    VirtualFree(nc_mem, 0, MEM_RELEASE);
    printf("PASS ef_nav_velocity (%zu B) + ef_nav_crowd (%zu B) [all 5 scenarios]\n", nv_len, nc_len);
    return 0;
}
EOF

gcc -O2 _test_nav_skip.c _tramp_nav.o unity_nav_skip.o -o _test_nav_skip.exe
./_test_nav_skip.exe
rm -f _test_nav_skip.c _tramp_nav.s _tramp_nav.o _test_nav_skip.exe unity_nav_skip.o unity_nav_skip.bin
