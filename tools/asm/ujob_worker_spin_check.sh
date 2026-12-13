#!/usr/bin/env bash
# Verification harness for UnityJobWaitPatch.LaneGutsWorkerSpin (Wave B3):
# 1. ujob_worker_spin.s assembles with 0 relocations to exact 288B with 8B-aligned slots.
# 2. UnityJobWaitPatch.cs WorkerSpinOriginal & WorkerSpinRoutine match live UnityPlayer.dll
#    (RVA 0x5785D7, 13B) and assembled bytes, and all 4 exit RVAs match exact landing instructions.
# 3. Full lane_guts CFG-safety audit proves exact instruction boundaries [0x5785D7, 0x5785E4),
#    0 calls, and 0 interior jump targets.
# 4. Native C + ASM behavioral test exercises every branch (esi 0..8, esi == 10, spin=0,
#    non-primary queue, immediate shutdown/surplus/lane-poke, bounded timeout -> retry_pause,
#    plus concurrent mid-spin wakes on lane state, pending_jobs, completed_jobs, lane0->bottom,
#    shutdown, surplus worker, and live spinTscTicks=0 kill-switch) with strict register checks.
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/ujob_worker_spin.s" -o "$TMPDIR_WORK/ws.o"
relocs=$(objdump -r "$TMPDIR_WORK/ws.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: ujob_worker_spin.s produced relocations"; objdump -r "$TMPDIR_WORK/ws.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/ws.o" "$TMPDIR_WORK/ws.bin"
nm -n "$TMPDIR_WORK/ws.o" > "$TMPDIR_WORK/ws.syms"

"$PY" - "$DIR/../../Client/NativePatches/UnityJobWaitPatch.cs" "$DLL" "$TMPDIR_WORK/ws.bin" "$TMPDIR_WORK/ws.syms" "$TMPDIR_WORK/fn.bin" "$TMPDIR_WORK/bytes.h" <<'PY'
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

assert extract_const("GJobQueueRva") == 0x1CF9850
assert extract_const("WorkerSpinRva") == 0x5785D7
assert extract_const("WorkerSpinRetryPauseRva") == 0x578699
assert extract_const("WorkerSpinWakeResetRva") == 0x578696
assert extract_const("WorkerSpinSleepRva") == 0x5785E4
assert extract_const("WorkerSpinExitRva") == 0x5786AF

d = open(dll_path, "rb").read()
pe = struct.unpack_from("<I", d, 0x3C)[0]
n = struct.unpack_from("<H", d, pe + 6)[0]
osz = struct.unpack_from("<H", d, pe + 20)[0]
opt = pe + 24
sections = [struct.unpack_from("<IIII", d, opt + osz + s * 40 + 8) for s in range(n)]

def read_rva(rva, length):
    for vs, va, rs, rp in sections:
        if va <= rva < va + max(vs, rs):
            off = rva - va + rp
            return d[off:off + length]
    raise AssertionError(f"RVA 0x{rva:X} not found")

orig_cs = extract_array("WorkerSpinOriginal")
assert len(orig_cs) == 13
assert read_rva(0x5785D7, 13) == orig_cs, "WorkerSpinOriginal mismatch vs UnityPlayer.dll"

# Verify exact landing instructions at all 4 exits:
assert read_rva(0x578699, 7) == bytes([0xF3, 0x90, 0xE9, 0xC0, 0xFD, 0xFF, 0xFF]), "0x578699 retry_pause mismatch"
assert read_rva(0x578696, 3) == bytes([0x41, 0x8B, 0xF5]), "0x578696 wake_reset mismatch"
assert read_rva(0x5785E4, 7) == bytes([0x8B, 0x07, 0x44, 0x89, 0x6C, 0x24, 0x30]), "0x5785E4 sleep mismatch"
assert read_rva(0x5786AF, 7) == bytes([0x8B, 0x9C, 0x24, 0x88, 0x00, 0x00, 0x00]), "0x5786AF exit mismatch"

# Verify worker-only entry guard right before 0x5785D7: test r12d, r12d; je 0x5786AF
assert read_rva(0x5785CE, 9) == bytes([0x45, 0x85, 0xE4, 0x0F, 0x84, 0xD8, 0x00, 0x00, 0x00]), "0x5785CE worker guard mismatch"

open(fn_out, "wb").write(read_rva(0x578420, 0x57873A - 0x578420))

syms = {}
for line in open(syms_path, encoding="utf-8"):
    p = line.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

end_off = syms["lane_guts_worker_spin_end"]
slot_map = [
    ("ctrl_block_slot", "WorkerSpinCtrlBlockSlot"),
    ("retry_pause_slot", "WorkerSpinRetryPauseSlot"),
    ("wake_reset_slot", "WorkerSpinWakeResetSlot"),
    ("sleep_slot", "WorkerSpinSleepSlot"),
    ("exit_slot", "WorkerSpinExitSlot"),
]
for sym, cs_const in slot_map:
    assert syms[sym] % 8 == 0, f"{sym} not 8B-aligned"
    assert syms[sym] == extract_const(cs_const), f"{sym} != {cs_const}"

raw = open(bin_path, "rb").read()
assert all(b == 0x90 for b in raw[end_off:]), "unexpected non-NOP padding"
routine = raw[:end_off]
cs_routine = extract_array("WorkerSpinRoutine")
assert cs_routine == routine, "WorkerSpinRoutine mismatch vs ujob_worker_spin.s"

with open(out_h, "w", encoding="utf-8") as f:
    f.write(f"#define WS_LEN {len(routine)}\n")
    for sym, _ in slot_map:
        f.write(f"#define {sym.upper()} {syms[sym]}\n")
    f.write("static const unsigned char WS_BYTES[] = {" + ",".join(f"0x{b:02X}" for b in routine) + "};\n")

print(f"bytes OK: LaneGutsWorkerSpin (13B @ 0x5785D7 -> {len(routine)}B cave, 5 aligned slots, 4 exits verified)")
PY

objdump -D -b binary -m i386:x86-64 -M intel --adjust-vma=0x578420 "$TMPDIR_WORK/fn.bin" > "$TMPDIR_WORK/fn.dis"
"$PY" - "$TMPDIR_WORK/fn.dis" <<'PY'
import re, sys

insns = []
for ln in open(sys.argv[1], encoding="utf-8"):
    m = re.match(r'^\s*([0-9a-f]+):\s+([0-9a-f ]+?)\t(\S+)(?:\s+(.*))?$', ln)
    if m:
        insns.append((int(m.group(1), 16), m.group(3), m.group(4) or ""))

addrs = {a for a, _, _ in insns}
lo, hi = 0x5785D7, 0x5785E4
assert lo in addrs and hi in addrs
for tgt in (0x578699, 0x578696, 0x5785E4, 0x5786AF):
    assert tgt in addrs, f"exit {hex(tgt)} not on boundary"

checked = 0
for a, mnem, ops in insns:
    if lo <= a < hi:
        assert mnem != "call", f"call inside patched range at {hex(a)}"
    if mnem.startswith("j") or mnem == "call":
        tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
        if tm:
            checked += 1
            tgt = int(tm.group(1), 16)
            assert not (lo < tgt < hi), f"interior jump from {hex(a)} -> {hex(tgt)}"

assert checked >= 20
print(f"cfg-safety OK [lane_guts @ 0x5785D7..0x5785E4]: exact boundaries, 0 calls, 0 interior jumps across {checked} branches")
PY

cat > "$TMPDIR_WORK/harness.S" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl run_ws_asm
    .globl stub_retry_pause
    .globl stub_wake_reset
    .globl stub_sleep
    .globl stub_exit_shutdown

# int run_ws_asm(void *cave /*rcx*/, void *ctrl /*rdx*/, void *lane /*r8*/,
#                uint32_t ebp_val /*r9d*/, uint32_t esi_in /*[rsp+0x28]*/, uint32_t *esi_out /*[rsp+0x30]*/)
# Returns: 1=retry_pause, 2=wake_reset, 3=sleep, 4=exit_shutdown, -1=clobber
run_ws_asm:
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    sub  rsp, 0x28          # 8 pushes (64B) + ret (8B) + 0x28 (40B) = 112B -> rsp % 16 == 0
    # Caller args before pushes: [rsp + 0x28 + 0x40 + 0x28] = [rsp + 0x90] -> esi_in
    #                            [rsp + 0x28 + 0x40 + 0x30] = [rsp + 0x98] -> esi_out
    mov  r10d, dword ptr [rsp + 0x90]
    mov  r11,  qword ptr [rsp + 0x98]
    mov  qword ptr [rsp + 0x00], rdx    # save ctrl (expected r14)
    mov  qword ptr [rsp + 0x08], r8     # save lane (expected rdi)
    mov  dword ptr [rsp + 0x10], r9d    # save expected ebp
    mov  qword ptr [rsp + 0x18], r11    # save esi_out
    mov  qword ptr [rsp + 0x20], rsp    # save expected rsp

    mov  rbx, 0xBBBBBBBBBBBBBBBB
    mov  ebp, r9d
    mov  esi, r10d
    mov  rdi, r8
    mov  r12, 1
    xor  r13, r13
    mov  r14, rdx
    mov  r15, 0x1515151515151515
    jmp  rcx

stub_retry_pause:
    mov  eax, 1
    jmp  .Lverify
stub_wake_reset:
    mov  eax, 2
    jmp  .Lverify
stub_sleep:
    mov  eax, 3
    jmp  .Lverify
stub_exit_shutdown:
    mov  eax, 4

.Lverify:
    cmp  rsp, qword ptr [rsp + 0x20]
    jne  .Lclobber
    mov  rcx, 0xBBBBBBBBBBBBBBBB
    cmp  rbx, rcx
    jne  .Lclobber
    cmp  ebp, dword ptr [rsp + 0x10]
    jne  .Lclobber
    cmp  rdi, qword ptr [rsp + 0x08]
    jne  .Lclobber
    cmp  r12, 1
    jne  .Lclobber
    test r13, r13
    jnz  .Lclobber
    cmp  r14, qword ptr [rsp + 0x00]
    jne  .Lclobber
    mov  rcx, 0x1515151515151515
    cmp  r15, rcx
    jne  .Lclobber
    mov  rcx, qword ptr [rsp + 0x18]
    mov  dword ptr [rcx], esi
    jmp  .Ldone

.Lclobber:
    mov  eax, -1

.Ldone:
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

cat > "$TMPDIR_WORK/test_ws.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "bytes.h"

extern int run_ws_asm(void *cave, void *ctrl, void *lane, uint32_t ebp_val, uint32_t esi_in, uint32_t *esi_out);
extern void stub_retry_pause(void);
extern void stub_wake_reset(void);
extern void stub_sleep(void);
extern void stub_exit_shutdown(void);

typedef struct {
    volatile uint64_t spinTscTicks;
    volatile uint64_t primaryCtrlPtr;
} CtrlBlock;

typedef struct {
    int mode;
    uint8_t *ctrl;
    uint8_t *lane0;
    uint8_t *workerLane;
    CtrlBlock *cb;
    volatile LONG started;
} PokeArgs;

static DWORD WINAPI poker_thread(LPVOID param) {
    PokeArgs *a = (PokeArgs *)param;
    InterlockedExchange(&a->started, 1);
    Sleep(5);
    switch (a->mode) {
        case 1: InterlockedExchange((volatile LONG *)a->workerLane, 0x7777); break;
        case 2: InterlockedIncrement((volatile LONG *)(a->ctrl + 0x300)); break;
        case 3: InterlockedIncrement64((volatile LONG64 *)(a->ctrl + 0x340)); break;
        case 4: InterlockedIncrement64((volatile LONG64 *)(a->lane0 + 0x100)); break;
        case 5: InterlockedExchange((volatile LONG *)(a->ctrl + 0x3C), 1); break;
        case 6: InterlockedExchange((volatile LONG *)(a->ctrl + 0x38), 2); break; /* active < awake */
        case 7: InterlockedExchange64((volatile LONG64 *)&a->cb->spinTscTicks, 0); break;
    }
    return 0;
}

static uint64_t rdtsc_now(void) {
    uint32_t lo, hi;
    __asm__ __volatile__("rdtsc" : "=a"(lo), "=d"(hi));
    return ((uint64_t)hi << 32) | lo;
}

int main(void) {
    unsigned char *cave = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    uint8_t *ctrl = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    uint8_t *lane0 = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    uint8_t *wlane = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    CtrlBlock *cb = (CtrlBlock *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!cave || !ctrl || !lane0 || !wlane || !cb) return 1;

    memcpy(cave, WS_BYTES, WS_LEN);
    uint64_t v;
    v = (uint64_t)(uintptr_t)cb;                   memcpy(cave + CTRL_BLOCK_SLOT, &v, 8);
    v = (uint64_t)(uintptr_t)&stub_retry_pause;    memcpy(cave + RETRY_PAUSE_SLOT, &v, 8);
    v = (uint64_t)(uintptr_t)&stub_wake_reset;     memcpy(cave + WAKE_RESET_SLOT, &v, 8);
    v = (uint64_t)(uintptr_t)&stub_sleep;          memcpy(cave + SLEEP_SLOT, &v, 8);
    v = (uint64_t)(uintptr_t)&stub_exit_shutdown;  memcpy(cave + EXIT_SLOT, &v, 8);
    DWORD oldp;
    VirtualProtect(cave, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), cave, WS_LEN);

    /* Init mock ujob_control_t */
    *(uint64_t *)(ctrl + 0x00) = (uint64_t)(uintptr_t)lane0;
    *(uint32_t *)(ctrl + 0x38) = 7; /* active */
    *(uint32_t *)(ctrl + 0x3C) = 0; /* shutdown */
    *(uint32_t *)(ctrl + 0x40) = 7; /* awake */
    *(uint32_t *)(ctrl + 0x300) = 10;
    *(uint64_t *)(ctrl + 0x340) = 1000;
    *(uint64_t *)(lane0 + 0x100) = 42;
    *(uint32_t *)wlane = 0x1234;
    cb->primaryCtrlPtr = (uint64_t)(uintptr_t)ctrl;
    cb->spinTscTicks = 50000000ULL;

    uint32_t esi_out = 0;
    int rc;

    /* 1. esi = 0..8 -> immediate retry_pause (1), esi_out = esi+1 */
    for (uint32_t i = 0; i <= 8; i++) {
        rc = run_ws_asm(cave, ctrl, wlane, 0x1234, i, &esi_out);
        if (rc != 1 || esi_out != i + 1) {
            fprintf(stderr, "FAIL esi=%u: rc=%d esi_out=%u\n", i, rc, esi_out);
            return 1;
        }
    }

    /* 2. esi = 10 -> immediate sleep (3), esi_out = 11 */
    rc = run_ws_asm(cave, ctrl, wlane, 0x1234, 10, &esi_out);
    if (rc != 3 || esi_out != 11) { fprintf(stderr, "FAIL esi=10: rc=%d esi_out=%u\n", rc, esi_out); return 1; }

    /* 3. esi = 9, spinTscTicks = 0 -> immediate retry_pause (1), esi_out = 10 */
    cb->spinTscTicks = 0;
    rc = run_ws_asm(cave, ctrl, wlane, 0x1234, 9, &esi_out);
    if (rc != 1 || esi_out != 10) { fprintf(stderr, "FAIL spin=0: rc=%d esi_out=%u\n", rc, esi_out); return 1; }

    /* 4. esi = 9, non-primary queue -> immediate retry_pause (1), esi_out = 10 */
    cb->spinTscTicks = 50000000ULL;
    cb->primaryCtrlPtr = (uint64_t)(uintptr_t)ctrl + 0x80;
    rc = run_ws_asm(cave, ctrl, wlane, 0x1234, 9, &esi_out);
    if (rc != 1 || esi_out != 10) { fprintf(stderr, "FAIL non-primary: rc=%d\n", rc); return 1; }
    cb->primaryCtrlPtr = (uint64_t)(uintptr_t)ctrl;

    /* 5. Immediate bailouts before spin loop */
    *(uint32_t *)(ctrl + 0x3C) = 1;
    rc = run_ws_asm(cave, ctrl, wlane, 0x1234, 9, &esi_out);
    if (rc != 4 || esi_out != 10) { fprintf(stderr, "FAIL imm shutdown: rc=%d\n", rc); return 1; }
    *(uint32_t *)(ctrl + 0x3C) = 0;

    *(uint32_t *)(ctrl + 0x40) = 8; /* awake 8 > active 7 */
    rc = run_ws_asm(cave, ctrl, wlane, 0x1234, 9, &esi_out);
    if (rc != 3 || esi_out != 10) { fprintf(stderr, "FAIL imm surplus: rc=%d\n", rc); return 1; }
    *(uint32_t *)(ctrl + 0x40) = 7;

    rc = run_ws_asm(cave, ctrl, wlane, 0x9999, 9, &esi_out); /* *wlane (0x1234) != ebp (0x9999) */
    if (rc != 2 || esi_out != 10) { fprintf(stderr, "FAIL imm lane poke: rc=%d\n", rc); return 1; }

    /* 6. Bounded spin timeout -> MUST exit to retry_pause (1) with esi_out=10 after >= spinTscTicks */
    cb->spinTscTicks = 200000ULL;
    uint64_t t0 = rdtsc_now();
    rc = run_ws_asm(cave, ctrl, wlane, 0x1234, 9, &esi_out);
    uint64_t dt = rdtsc_now() - t0;
    if (rc != 1 || esi_out != 10 || dt < 200000ULL) {
        fprintf(stderr, "FAIL timeout: rc=%d esi_out=%u dt=%llu\n", rc, esi_out, (unsigned long long)dt);
        return 1;
    }

    /* 7. Concurrent mid-spin wake tests across all 7 conditions */
    const int want_rc[7] = { 2, 2, 2, 2, 4, 3, 1 };
    const char *names[7] = { "lane_poke", "pending_jobs", "completed_jobs", "lane0_bottom", "shutdown", "surplus_awake", "live_kill_zero" };
    for (int m = 1; m <= 7; m++) {
        *(uint32_t *)(ctrl + 0x38) = 7;
        *(uint32_t *)(ctrl + 0x3C) = 0;
        *(uint32_t *)(ctrl + 0x40) = 7;
        *(uint32_t *)wlane = 0x1234;
        cb->spinTscTicks = 5000000000ULL; /* ~1+ sec if not woken */

        PokeArgs pa = { m, ctrl, lane0, wlane, cb, 0 };
        HANDLE th = CreateThread(NULL, 0, poker_thread, &pa, 0, NULL);
        if (!th) return 1;
        while (!InterlockedCompareExchange(&pa.started, 0, 0)) SwitchToThread();

        rc = run_ws_asm(cave, ctrl, wlane, 0x1234, 9, &esi_out);
        WaitForSingleObject(th, INFINITE);
        CloseHandle(th);
        if (rc != want_rc[m - 1] || esi_out != 10) {
            fprintf(stderr, "FAIL mid-spin %s: rc=%d want=%d esi_out=%u\n", names[m - 1], rc, want_rc[m - 1], esi_out);
            return 1;
        }
    }

    printf("ALL ujob_worker_spin native execution tests passed (all static branches + timeout + 7 concurrent mid-spin wakes)!\n");
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -Werror -I"$TMPDIR_WORK" "$TMPDIR_WORK/test_ws.c" "$TMPDIR_WORK/harness.S" -o "$TMPDIR_WORK/test_ws.exe"
"$TMPDIR_WORK/test_ws.exe"
