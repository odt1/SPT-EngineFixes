#!/usr/bin/env bash
# Verification harness for Wave 4B (Settings.FastUnityPhysxShapeChange):
#   - Unity.PhysxShapeChange (physx::Sc::ShapeSim::onVolumeOrTransformChange @ RVA 0x147C990, 5B -> 16B cave)
# usage: unity_physx_shape_change_check.sh [path to UnityPlayer.dll]
set -euo pipefail

if [[ -d "/c/msys64/ucrt64/bin" ]]; then
    export PATH="/c/msys64/ucrt64/bin:$PATH"
fi

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_physx_shape_change.s" -o "$TMPDIR_WORK/px.o"
relocs=$(objdump -r "$TMPDIR_WORK/px.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: unity_physx_shape_change.s produced relocations"; objdump -r "$TMPDIR_WORK/px.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/px.o" "$TMPDIR_WORK/px.bin"
nm -n "$TMPDIR_WORK/px.o" > "$TMPDIR_WORK/px.syms"

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    -c "$DIR/../../Native/botkernels.c" -o "$TMPDIR_WORK/botkernels.o"

"$PY" - "$DIR/../../Client/NativePatches/UnityBotKernelPatches.cs" "$DLL" "$TMPDIR_WORK/px.bin" "$TMPDIR_WORK/px.syms" "$TMPDIR_WORK" <<'PY'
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

syms = {}
for ln in open(syms_path, encoding="utf-8"):
    p = ln.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

raw = open(bin_path, "rb").read()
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

exc_rva, exc_sz = struct.unpack_from("<II", d, opt + 112 + 3 * 8)
pdata = read_rva(exc_rva, exc_sz)
def pdata_range(rva):
    for off in range(0, len(pdata), 12):
        b, e, _ = struct.unpack_from("<III", pdata, off)
        if b <= rva < e:
            return b, e
    raise AssertionError(f"no .pdata for 0x{rva:X}")

rva = 0x147C990
assert extract_const("PhysxShapeChangeRva") == rva
orig_cs = extract_array("PhysxShapeChangeOriginal")
rout_cs = extract_array("PhysxShapeChangeRoutine")
assert len(orig_cs) == 5
assert read_rva(rva, 5) == orig_cs, "PhysxShapeChangeOriginal mismatch vs UnityPlayer.dll"
a, b = syms["physx_shape_change_trampoline"], syms["physx_shape_change_end"]
slot_off = syms["shape_change_fn_slot"] - a
assert slot_off % 8 == 0 and extract_const("PhysxShapeChangeFnSlot") == slot_off
asm_bs = raw[a:b]
assert rout_cs == asm_bs, "PhysxShapeChangeRoutine mismatch vs unity_physx_shape_change.s"

fb, fe = pdata_range(rva)
assert fb == rva
fn_bin = os.path.join(tmpdir, "px_fn.bin")
open(fn_bin, "wb").write(read_rva(fb, fe - fb))
fdis = subprocess.check_output(["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", f"--adjust-vma=0x{fb:X}", fn_bin], text=True)
insns = []
for ln in fdis.splitlines():
    m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)(?:\s+(.*))?$', ln)
    if m:
        insns.append((int(m.group(1), 16), m.group(2), m.group(3) or ""))
addrs = {addr for addr, _, _ in insns}
lo, hi = rva, rva + 5
assert lo in addrs and hi in addrs
for addr, mn, ops in insns:
    if lo <= addr < hi:
        assert mn != "call"
    if mn.startswith("j") or mn == "call":
        tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
        if tm:
            tgt = int(tm.group(1), 16)
            assert not (lo < tgt < hi), f"branch {hex(addr)} enters patched entry {hex(tgt)}"

with open(os.path.join(tmpdir, "bytes.h"), "w", encoding="utf-8") as f:
    f.write(f"#define PX_LEN {len(asm_bs)}\n")
    f.write(f"#define PX_SLOT 0x{slot_off:X}\n")
    f.write("static const unsigned char px_cave_bytes[] = {" + ",".join(f"0x{x:02X}" for x in asm_bs) + "};\n")

print("bytes + cfg-safety OK: PhysxShapeChange (5B @ 0x147C990 -> 16B cave)")
PY

cat > "$TMPDIR_WORK/test_px.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

extern void EngineFixesBotKernelsInit(uintptr_t unityBase);
extern void EngineFixesShapeSimOnVolumeOrTransformChange(void *shapeSim, uint8_t isDynamic);

#define RVA_PHYSX_MARK_BOUNDS        0x147C270ULL
#define RVA_PHYSX_NOTIFY_ACTIVATED   0x147C440ULL
#define RVA_PHYSX_ON_SHAPE_SLEEPING  0x1496260ULL
#define RVA_PHYSX_RESET_CACHED_STATE 0x1497D30ULL

typedef struct {
    uint8_t pad_00[0x08];
    void *actorSim;        // +0x08
} FakeShapeSim;

typedef struct {
    uint8_t pad_00[0x0D];
    uint8_t actorType;     // +0x0D (1 or 2 = body)
} FakeActorCore;

typedef struct {
    uint8_t pad_00[0x28];
    void **interactions;   // +0x28
    uint32_t pad_30;       // +0x30
    uint32_t count;        // +0x34
    uint8_t pad_38[0x10];  // +0x38..+0x47
    void *scene;           // +0x48
    FakeActorCore *core;   // +0x50
    uint8_t pad_58[0x64];  // +0x58..+0xBB
    uint32_t sleepId;      // +0xBC (>= 0xFFFFFFFE => sleeping)
} FakeActorSim;

typedef struct {
    uint8_t pad_00[0x08];  // +0x00..+0x07 (Interaction base is at +0x08!)
    uint8_t pad_08[0x1C];  // +0x08..+0x23
    uint8_t interType;     // +0x24 (= inter + 0x1C): 0=Shape, 1=Trigger, 2=Other
    uint8_t flags;         // +0x25 (= inter + 0x1D): bit0=ElementSim, bit5(0x20)=Active
    uint8_t pad_26[2];
    void *elem0;           // +0x28
    void *elem1;           // +0x30
    uint8_t pad_38[0x18];  // +0x38..+0x4F
    uint16_t trigFlags;    // +0x50
    uint8_t pad_52[14];
} FakeElemInteraction;

_Static_assert(offsetof(FakeElemInteraction, interType) == 0x24, "interType");
_Static_assert(offsetof(FakeElemInteraction, flags) == 0x25, "flags");
_Static_assert(offsetof(FakeElemInteraction, elem0) == 0x28, "elem0");
_Static_assert(offsetof(FakeElemInteraction, elem1) == 0x30, "elem1");
_Static_assert(offsetof(FakeElemInteraction, trigFlags) == 0x50, "trigFlags");

static uint8_t *g_fake_unity = NULL;
static int g_reset_calls = 0;
static int g_sleep_calls = 0;
static int g_sleep_last_isbody = -1;
static int g_notify_calls = 0;
static int g_mark_calls = 0;
static uint8_t g_mark_last_dyn = 0xFF;
static void *g_expected_scene = (void *)(uintptr_t)0x5CE4E000ULL;

static void mock_reset(void *elem) { (void)elem; g_reset_calls++; }
static void mock_sleep(void *elem, uint8_t isBody) { (void)elem; g_sleep_calls++; g_sleep_last_isbody = isBody; }
static void mock_notify(void *scene, void *inter)
{
    if (scene != g_expected_scene || inter == NULL) { fprintf(stderr, "FAIL notify args\n"); exit(1); }
    g_notify_calls++;
}
static void mock_mark(void *shape, uint8_t isDyn) { (void)shape; g_mark_calls++; g_mark_last_dyn = isDyn; }

static void write_thunk(uint8_t *base, uint64_t rva, void *target)
{
    uintptr_t page = ((uintptr_t)(base + rva)) & ~(uintptr_t)0xFFFull;
    if (!VirtualAlloc((void *)page, 4096, MEM_COMMIT, PAGE_READWRITE)) exit(1);
    uint8_t *p = base + rva;
    p[0] = 0xFF; p[1] = 0x25; p[2] = 0; p[3] = 0; p[4] = 0; p[5] = 0;
    uint64_t a = (uint64_t)(uintptr_t)target;
    memcpy(p + 6, &a, 8);
    DWORD oldp;
    VirtualProtect((void *)page, 4096, PAGE_EXECUTE_READWRITE, &oldp);
    FlushInstructionCache(GetCurrentProcess(), p, 14);
}

int main(void)
{
    g_fake_unity = (uint8_t *)VirtualAlloc(NULL, 0x1600000, MEM_RESERVE, PAGE_NOACCESS);
    if (!g_fake_unity) return 1;
    write_thunk(g_fake_unity, RVA_PHYSX_MARK_BOUNDS, (void *)&mock_mark);
    write_thunk(g_fake_unity, RVA_PHYSX_NOTIFY_ACTIVATED, (void *)&mock_notify);
    write_thunk(g_fake_unity, RVA_PHYSX_ON_SHAPE_SLEEPING, (void *)&mock_sleep);
    write_thunk(g_fake_unity, RVA_PHYSX_RESET_CACHED_STATE, (void *)&mock_reset);

    EngineFixesBotKernelsInit((uintptr_t)g_fake_unity);

    uint8_t *cave = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    memcpy(cave, px_cave_bytes, PX_LEN);
    uint64_t fnAddr = (uint64_t)(uintptr_t)&EngineFixesShapeSimOnVolumeOrTransformChange;
    memcpy(cave + PX_SLOT, &fnAddr, 8);
    DWORD oldp;
    VirtualProtect(cave, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), cave, PX_LEN);
    typedef void (*ShapeChangeFn)(void *, uint8_t);
    ShapeChangeFn run_sc = (ShapeChangeFn)cave;

    FakeShapeSim shape, otherShape;
    FakeActorCore core;
    FakeActorSim actor;
    memset(&shape, 0, sizeof shape);
    memset(&otherShape, 0, sizeof otherShape);
    memset(&core, 0, sizeof core);
    memset(&actor, 0, sizeof actor);
    shape.actorSim = &actor;
    actor.scene = g_expected_scene;
    actor.core = &core;

    /* Case 1: 0 interactions */
    actor.count = 0;
    actor.interactions = NULL;
    core.actorType = 1;
    actor.sleepId = 0xFFFFFFFFu;
    run_sc(&shape, 1);
    if (g_reset_calls != 0 || g_sleep_calls != 0 || g_notify_calls != 0 || g_mark_calls != 1 || g_mark_last_dyn != 1) {
        fprintf(stderr, "FAIL case 0 interactions\n");
        return 1;
    }

    /* Case 2: 1 interaction (sleeping body, type=0 matching elem1) */
    FakeElemInteraction one;
    memset(&one, 0, sizeof one);
    one.interType = 0;
    one.flags = 1;
    one.elem0 = &otherShape;
    one.elem1 = &shape;
    void *onePtrs[1] = { (uint8_t *)&one + 8 };
    actor.interactions = onePtrs;
    actor.count = 1;
    core.actorType = 2;
    actor.sleepId = 0xFFFFFFFEu; /* sleeping! */
    run_sc(&shape, 0);
    if (g_reset_calls != 1 || g_sleep_calls != 1 || g_sleep_last_isbody != 1 || g_mark_calls != 2 || g_mark_last_dyn != 0) {
        fprintf(stderr, "FAIL case 1 interaction\n");
        return 1;
    }

    /* Case 3: 50 interactions on compound awake dynamic body (tests 5-ahead prefetch + all branches) */
    enum { N = 50 };
    FakeElemInteraction arr[N];
    void *ptrs[N];
    memset(arr, 0, sizeof arr);
    int expReset = 0, expNotify = 0;
    for (int i = 0; i < N; i++) {
        ptrs[i] = (uint8_t *)&arr[i] + 8;
        if (i % 5 == 0) {
            /* bit 0 clear -> skipped by getNext */
            arr[i].flags = 0;
            arr[i].elem0 = &shape;
        } else if (i % 5 == 1) {
            /* different shape -> skipped by getNext */
            arr[i].flags = 1;
            arr[i].elem0 = &otherShape;
            arr[i].elem1 = &otherShape;
        } else if (i % 5 == 2) {
            /* matching ShapeInteraction (type=0) */
            arr[i].flags = 1;
            arr[i].interType = 0;
            arr[i].elem0 = &shape;
            expReset++;
        } else if (i % 5 == 3) {
            /* matching TriggerInteraction (type=1), half already active (0x20), half inactive */
            arr[i].flags = (i & 1) ? 0x21u : 0x01u;
            arr[i].interType = 1;
            arr[i].elem1 = &shape;
            if ((arr[i].flags & 0x20u) == 0u) expNotify++;
        } else {
            /* matching type=2 (ignored) */
            arr[i].flags = 1;
            arr[i].interType = 2;
            arr[i].elem0 = &shape;
        }
    }
    g_reset_calls = g_sleep_calls = g_notify_calls = g_mark_calls = 0;
    actor.interactions = ptrs;
    actor.count = N;
    core.actorType = 1;
    actor.sleepId = 0xFFFFFFFDu; /* awake! -> sleep_calls MUST be 0 */
    run_sc(&shape, 1);
    if (g_reset_calls != expReset || g_sleep_calls != 0 || g_notify_calls != expNotify || g_mark_calls != 1) {
        fprintf(stderr, "FAIL case 50 awake: reset=%d/%d sleep=%d/0 notify=%d/%d mark=%d\n",
                g_reset_calls, expReset, g_sleep_calls, g_notify_calls, expNotify, g_mark_calls);
        return 1;
    }
    for (int i = 0; i < N; i++) {
        if (i % 5 == 3) {
            if ((arr[i].trigFlags & 0x20u) == 0u || (arr[i].flags & 0x20u) == 0u) {
                fprintf(stderr, "FAIL trigger flags not set on i=%d\n", i);
                return 1;
            }
        }
    }

    /* Case 4: Static actor (actorType=0) -> isBody=0, isSleepingOrStatic=1 */
    g_reset_calls = g_sleep_calls = g_notify_calls = 0;
    core.actorType = 0;
    actor.sleepId = 0;
    run_sc(&shape, 0);
    if (g_reset_calls != expReset || g_sleep_calls != expReset || g_sleep_last_isbody != 0 || g_notify_calls != 0) {
        fprintf(stderr, "FAIL static actor: reset=%d sleep=%d isBody=%d notify=%d\n",
                g_reset_calls, g_sleep_calls, g_sleep_last_isbody, g_notify_calls);
        return 1;
    }

    printf("ALL unity_physx_shape_change native execution tests passed (0/1/50 compound interactions, awake/sleeping/static, triggers, 5-ahead prefetch)!\n");
    return 0;
}
EOF

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off -I"$TMPDIR_WORK" \
    "$TMPDIR_WORK/test_px.c" "$TMPDIR_WORK/botkernels.o" -o "$TMPDIR_WORK/test_px.exe"
"$TMPDIR_WORK/test_px.exe"
