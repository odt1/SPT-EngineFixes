#!/usr/bin/env bash
# Verification harness for Wave 4A (Settings.FastUnityPlayableTraversal):
#   - Unity.PlayableTraverse (PreOrderPlayableTraverser::Traverse @ RVA 0x768160, 5B -> 16B cave)
#   - Unity.PreProcessAnimation (AnimationPlayable::PreProcessAnimation @ RVA 0xB46C20, 5B -> 16B cave)
# usage: unity_playable_traverse_check.sh [path to UnityPlayer.dll]
set -euo pipefail

if [[ -d "/c/msys64/ucrt64/bin" ]]; then
    export PATH="/c/msys64/ucrt64/bin:$PATH"
fi

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_playable_traverse.s" -o "$TMPDIR_WORK/pt.o"
relocs=$(objdump -r "$TMPDIR_WORK/pt.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: unity_playable_traverse.s produced relocations"; objdump -r "$TMPDIR_WORK/pt.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/pt.o" "$TMPDIR_WORK/pt.bin"
nm -n "$TMPDIR_WORK/pt.o" > "$TMPDIR_WORK/pt.syms"

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    -c "$DIR/../../Native/botkernels.c" -o "$TMPDIR_WORK/botkernels.o"
undefs=$(nm -u "$TMPDIR_WORK/botkernels.o" | wc -l)
test "$undefs" -eq 0 || { echo "FAIL: Native/botkernels.c has undefined external symbols:"; nm -u "$TMPDIR_WORK/botkernels.o"; exit 1; }

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    -shared -Wl,--kill-at -static-libgcc \
    -o "$TMPDIR_WORK/botkernels_test.dll" "$DIR/../../Native/botkernels.c"
if objdump -p "$TMPDIR_WORK/botkernels_test.dll" | grep -qi 'msvcrt\.dll'; then
    echo "FAIL: botkernels.c unexpectedly links msvcrt.dll!" >&2
    exit 1
fi

"$PY" - "$DIR/../../Client/NativePatches/UnityBotKernelPatches.cs" "$DLL" "$TMPDIR_WORK/pt.bin" "$TMPDIR_WORK/pt.syms" "$TMPDIR_WORK" <<'PY'
import os, re, struct, subprocess, sys

cs_path, dll_path, bin_path, syms_path, tmpdir = sys.argv[1:]
cs_raw = open(cs_path, "rb").read()
crlf = cs_raw.count(b"\r\n")
bare_lf = cs_raw.count(b"\n") - crlf
assert (crlf == 0 and bare_lf > 0) or (crlf > 0 and bare_lf == 0), f"mixed line endings (CRLF={crlf}, LF={bare_lf})"
src = cs_raw.decode("utf-8")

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

specs = [
    ("PlayableTraverse",    0x768160, 5, "playable_traverse_trampoline", "playable_traverse_end", "traverse_fn_slot",   "PlayableTraverseFnSlot"),
    ("PreProcessAnimation", 0xB46C20, 5, "preprocess_anim_trampoline",   "preprocess_anim_end",   "preprocess_fn_slot", "PreProcessAnimationFnSlot"),
]

h_lines = []
for name, rva, orig_len, sym_s, sym_e, slot_sym, cs_slot_const in specs:
    assert extract_const(f"{name}Rva") == rva
    orig_cs = extract_array(f"{name}Original")
    rout_cs = extract_array(f"{name}Routine")
    assert len(orig_cs) == orig_len
    assert read_rva(rva, orig_len) == orig_cs, f"{name}Original mismatch vs UnityPlayer.dll at 0x{rva:X}"
    a, b = syms[sym_s], syms[sym_e]
    slot_off = syms[slot_sym] - a
    assert slot_off % 8 == 0 and extract_const(cs_slot_const) == slot_off
    asm_bs = raw[a:b]
    assert rout_cs == asm_bs, f"{name}Routine mismatch vs unity_playable_traverse.s"
    h_lines.append(f"#define {name.upper()}_LEN {len(asm_bs)}")
    h_lines.append(f"#define {name.upper()}_SLOT 0x{slot_off:X}")
    h_lines.append(f"static const unsigned char {sym_s}_bytes[{len(asm_bs)}] = {{" + ",".join(f"0x{x:02X}" for x in asm_bs) + "};")

    # Full function CFG safety audit
    fb, fe = pdata_range(rva)
    assert fb == rva, f"{name}: patch must be at function start {hex(fb)}"
    fn_bin = os.path.join(tmpdir, f"{name}.bin")
    open(fn_bin, "wb").write(read_rva(fb, fe - fb))
    fdis = subprocess.check_output(["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", f"--adjust-vma=0x{fb:X}", fn_bin], text=True)
    insns = []
    for ln in fdis.splitlines():
        m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)(?:\s+(.*))?$', ln)
        if m:
            insns.append((int(m.group(1), 16), m.group(2), m.group(3) or ""))
    addrs = {addr for addr, _, _ in insns}
    lo, hi = rva, rva + orig_len
    assert lo in addrs and hi in addrs, f"{name}: boundary [{hex(lo)}, {hex(hi)}) not on instruction"
    for addr, mn, ops in insns:
        if lo <= addr < hi:
            assert mn != "call", f"{name}: call inside patched entry at {hex(addr)}"
        if mn.startswith("j") or mn == "call":
            tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
            if tm:
                tgt = int(tm.group(1), 16)
                assert not (lo < tgt < hi), f"{name}: branch from {hex(addr)} enters patched entry at {hex(tgt)}"

# Verify key helper RVAs in UnityPlayer.dll
assert read_rva(0x51E20, 3) == bytes([0xC2, 0x00, 0x00]), "0x51E20 no-op stub mismatch"

open(os.path.join(tmpdir, "bytes.h"), "w", encoding="utf-8").write("\n".join(h_lines) + "\n")
print("bytes + cfg-safety OK: PlayableTraverse (5B @ 0x768160 -> 16B cave) & PreProcessAnimation (5B @ 0xB46C20 -> 16B cave)")
PY

cat > "$TMPDIR_WORK/test_pt.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <math.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

extern void EngineFixesBotKernelsInit(uintptr_t unityBase);
extern void EngineFixesPlayableTraverse(void *traverser, void *info);
extern void EngineFixesPreProcessAnimation(void *self, void *animData, const void *animNodeState);

#define RVA_NOOP_STUB                   0x0051E20ULL
#define RVA_ATOMIC_STACK_POP            0x06B6700ULL
#define RVA_PLAYABLE_ON_ADVANCE_TIME    0x0765B90ULL
#define RVA_PLAYABLE_PREPARE_DATA       0x07667D0ULL
#define RVA_PLAYABLE_PROCESS_PLAY_STATE 0x0766DC0ULL
#define RVA_PREPARE_FRAME_VISITOR       0x0767420ULL
#define RVA_DIRECTOR_CREATE_NODE        0x076C320ULL
#define RVA_ANIM_PLAYABLE_PREPROCESS    0x0B46C20ULL
#define RVA_ANIM_CLIP_ON_ADVANCE_TIME   0x0B4A470ULL
#define RVA_FMOD                        0x1833970ULL
#define RVA_ANIM_CLIP_PLAYABLE_VFTABLE  0x1A071B0ULL
#define RVA_DIRECTOR_MANAGER_PTR        0x1C0A180ULL

typedef struct {
    uint64_t frameId;                  // +0x00
    double deltaTime;                  // +0x08
    uint8_t pad_10[0x0C];              // +0x10..+0x1B
    float baseSpeed;                   // +0x1C
    uint8_t pad_20[0x08];              // +0x20..+0x27
    float effectiveWeight;             // +0x28
    float weight;                      // +0x2C
    double effectiveParentDelay;       // +0x30
    float effectiveParentSpeed;        // +0x38
    uint32_t effectiveParentPlayState; // +0x3C
    float effectiveSpeed;              // +0x40
    uint32_t effectivePlayState;       // +0x44
    uint32_t evaluationType;           // +0x48
    uint32_t earlyOutFlag;             // +0x4C
} FakeFrameData;

typedef struct {
    FakeFrameData *frameData;          // +0x00
    void *playable;                    // +0x08
    void *parent;                      // +0x10
    int32_t outputPort;                // +0x18
    uint32_t pad_1C;                   // +0x1C
    uint64_t pad_20;                   // +0x20
    double deltaTime;                  // +0x28
    float weight;                      // +0x30
    uint8_t timeIsDirty;               // +0x34
    uint8_t pad_35[3];                 // +0x35..+0x37
} FakeVisitorInfo;

typedef struct {
    void *playable;
    float weight;
    int32_t outputPort;
} FakeConn;

typedef struct {
    uint8_t pad_00[0x20];
    FakeConn *inputs;                  // +0x20
    uint64_t pad_28;                   // +0x28
    uint64_t inputCount;               // +0x30
} FakeConnections;

typedef struct {
    uint8_t pad_00[0x20];
    uint32_t version;                  // +0x20
    uint32_t pad_24;                   // +0x24
    void *playable;                    // +0x28
} FakeHandleNode;

typedef struct {
    void **vtable;                     // +0x00
    uint8_t pad_08[0x10];              // +0x08..+0x17
    int32_t m_Type;                    // +0x18
    uint32_t pad_1C;                   // +0x1C
    uint64_t pad_20;                   // +0x20
    FakeHandleNode *handleNode;        // +0x28
    FakeConnections *connections;      // +0x30
    uint32_t flags;                    // +0x38
    uint32_t pad_3C;                   // +0x3C
    uint32_t wrapMode;                 // +0x40
    uint32_t pad_44;                   // +0x44
    uint64_t pad_48;                   // +0x48
    uint64_t lastVisitFrameId;         // +0x50
    double delay;                      // +0x58
    double time;                       // +0x60
    double prevTime;                   // +0x68
    double duration;                   // +0x70
    double speed;                      // +0x78
    float leadTime;                    // +0x80
    uint32_t playState;                // +0x84
    int8_t prevPlayState;              // +0x88
    int8_t prevEffPlayState;           // +0x89
    uint8_t pad_8A[0x1E];              // +0x8A..+0xA7
    int16_t scriptEntry;               // +0xA8
    uint8_t timeSetManually;           // +0xAA
    uint8_t pad_AB[0x55];              // +0xAB..+0xFF
    uint8_t preProcessedFlag;          // +0x100
    uint8_t pad_101[0x77];             // +0x101..+0x177
    double clipLastTime;               // +0x178
} FakePlayable;

_Static_assert(offsetof(FakePlayable, handleNode) == 0x28, "handleNode");
_Static_assert(offsetof(FakePlayable, connections) == 0x30, "connections");
_Static_assert(offsetof(FakePlayable, flags) == 0x38, "flags");
_Static_assert(offsetof(FakePlayable, wrapMode) == 0x40, "wrapMode");
_Static_assert(offsetof(FakePlayable, lastVisitFrameId) == 0x50, "lastVisitFrameId");
_Static_assert(offsetof(FakePlayable, delay) == 0x58, "delay");
_Static_assert(offsetof(FakePlayable, time) == 0x60, "time");
_Static_assert(offsetof(FakePlayable, prevTime) == 0x68, "prevTime");
_Static_assert(offsetof(FakePlayable, duration) == 0x70, "duration");
_Static_assert(offsetof(FakePlayable, speed) == 0x78, "speed");
_Static_assert(offsetof(FakePlayable, playState) == 0x84, "playState");
_Static_assert(offsetof(FakePlayable, prevPlayState) == 0x88, "prevPlayState");
_Static_assert(offsetof(FakePlayable, prevEffPlayState) == 0x89, "prevEffPlayState");
_Static_assert(offsetof(FakePlayable, scriptEntry) == 0xA8, "scriptEntry");
_Static_assert(offsetof(FakePlayable, timeSetManually) == 0xAA, "timeSetManually");
_Static_assert(offsetof(FakePlayable, preProcessedFlag) == 0x100, "preProcessedFlag");
_Static_assert(offsetof(FakePlayable, clipLastTime) == 0x178, "clipLastTime");

typedef struct {
    uint8_t (*visitor)(FakeVisitorInfo *);
    uint8_t allSimple;
    uint8_t pad[7];
} FakeTraverser;

static uint8_t *g_fake_unity = NULL;
static uint8_t g_fake_dir_mgr[0x500];
static FakeHandleNode g_created_node;
static int g_pop_calls = 0;
static int g_create_calls = 0;
static int g_proc_state_calls = 0;
static int g_vanilla_visitor_calls = 0;
static int g_custom_visitor_calls = 0;
static int g_custom_prep_calls = 0;
static int g_override_preproc_calls = 0;
static int g_fmod_calls = 0;

static void *mock_pop(void *stack) { (void)stack; g_pop_calls++; return NULL; }
static void *mock_create_node(void) { g_create_calls++; memset(&g_created_node, 0, sizeof g_created_node); g_created_node.version = 10; return &g_created_node; }
static double mock_fmod(double a, double b) { g_fmod_calls++; return fmod(a, b); }
static void mock_proc_play_state(void *p, void *info)
{
    FakePlayable *fp = (FakePlayable *)p;
    FakeVisitorInfo *vi = (FakeVisitorInfo *)info;
    g_proc_state_calls++;
    fp->prevPlayState = (int8_t)vi->frameData->effectivePlayState;
    fp->prevEffPlayState = (int8_t)vi->frameData->effectivePlayState;
}
static uint8_t mock_vanilla_visitor(FakeVisitorInfo *info)
{
    g_vanilla_visitor_calls++;
    FakePlayable *fp = (FakePlayable *)info->playable;
    if (fp->lastVisitFrameId == info->frameData->frameId) return 0;
    if (fp->delay > 0.0) {
        fp->delay -= (double)info->frameData->effectiveParentSpeed * info->deltaTime;
        if (fp->delay < 0.0) fp->delay = 0.0;
    }
    fp->lastVisitFrameId = info->frameData->frameId;
    return 1;
}
static uint8_t mock_custom_visitor(FakeVisitorInfo *info)
{
    g_custom_visitor_calls++;
    FakePlayable *fp = (FakePlayable *)info->playable;
    fp->lastVisitFrameId = info->frameData->frameId;
    return 1;
}
static void mock_custom_prepare_frame(void *p, void *info)
{
    (void)p; (void)info;
    g_custom_prep_calls++;
}
static void mock_override_preproc(void *self, void *ad, const void *ns)
{
    (void)ad; (void)ns;
    FakePlayable *fp = (FakePlayable *)self;
    fp->preProcessedFlag = 0x55;
    g_override_preproc_calls++;
}

static void commit_page(uint8_t *base, uint64_t rva)
{
    uintptr_t page = ((uintptr_t)(base + rva)) & ~(uintptr_t)0xFFFull;
    if (!VirtualAlloc((void *)page, 4096, MEM_COMMIT, PAGE_READWRITE)) { fprintf(stderr, "commit failed\n"); exit(1); }
}
static void write_thunk(uint8_t *base, uint64_t rva, void *target)
{
    commit_page(base, rva);
    uint8_t *p = base + rva;
    p[0] = 0xFF; p[1] = 0x25; p[2] = 0; p[3] = 0; p[4] = 0; p[5] = 0;
    uint64_t a = (uint64_t)(uintptr_t)target;
    memcpy(p + 6, &a, 8);
    DWORD oldp;
    VirtualProtect((void *)(((uintptr_t)p) & ~(uintptr_t)0xFFFull), 4096, PAGE_EXECUTE_READWRITE, &oldp);
    FlushInstructionCache(GetCurrentProcess(), p, 14);
}

static void *build_cave(const unsigned char *bytes, size_t len, size_t slotOff, void *fnPtr)
{
    uint8_t *c = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!c) exit(1);
    memcpy(c, bytes, len);
    uint64_t a = (uint64_t)(uintptr_t)fnPtr;
    memcpy(c + slotOff, &a, 8);
    DWORD oldp;
    VirtualProtect(c, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), c, len);
    return c;
}

static void init_playable(FakePlayable *p, void **vtbl, FakeHandleNode *hn, FakeConnections *conn)
{
    memset(p, 0, sizeof *p);
    p->vtable = vtbl;
    p->handleNode = hn;
    p->connections = conn;
    p->flags = 1u; /* simple */
    p->wrapMode = 0u;
    p->duration = 2.0;
    p->speed = 1.0;
    p->playState = 1u;
    p->prevPlayState = 1;
    p->prevEffPlayState = 1;
    p->preProcessedFlag = 1u;
    if (hn) {
        hn->version = 4u; /* even = alive */
        hn->playable = p;
    }
}

int main(void)
{
    g_fake_unity = (uint8_t *)VirtualAlloc(NULL, 0x1E00000, MEM_RESERVE, PAGE_NOACCESS);
    if (!g_fake_unity) return 1;

    commit_page(g_fake_unity, RVA_ANIM_CLIP_PLAYABLE_VFTABLE);
    commit_page(g_fake_unity, RVA_DIRECTOR_MANAGER_PTR);
    write_thunk(g_fake_unity, RVA_ATOMIC_STACK_POP, (void *)&mock_pop);
    write_thunk(g_fake_unity, RVA_DIRECTOR_CREATE_NODE, (void *)&mock_create_node);
    write_thunk(g_fake_unity, RVA_PLAYABLE_PROCESS_PLAY_STATE, (void *)&mock_proc_play_state);
    write_thunk(g_fake_unity, RVA_PREPARE_FRAME_VISITOR, (void *)&mock_vanilla_visitor);
    write_thunk(g_fake_unity, RVA_FMOD, (void *)&mock_fmod);

    *(void **)(g_fake_unity + RVA_DIRECTOR_MANAGER_PTR) = g_fake_dir_mgr;
    *(void **)(g_fake_dir_mgr + 0x478) = (void *)(uintptr_t)0x1234;

    void **clipVtbl = (void **)(g_fake_unity + RVA_ANIM_CLIP_PLAYABLE_VFTABLE);
    clipVtbl[0x18 / 8] = g_fake_unity + RVA_NOOP_STUB;
    clipVtbl[0x50 / 8] = g_fake_unity + RVA_NOOP_STUB;
    clipVtbl[0x60 / 8] = g_fake_unity + RVA_ANIM_CLIP_ON_ADVANCE_TIME;
    clipVtbl[0x90 / 8] = g_fake_unity + RVA_ANIM_PLAYABLE_PREPROCESS;

    void *mixerVtbl[24];
    memset(mixerVtbl, 0, sizeof mixerVtbl);
    mixerVtbl[0x18 / 8] = g_fake_unity + RVA_NOOP_STUB;
    mixerVtbl[0x50 / 8] = g_fake_unity + RVA_NOOP_STUB;
    mixerVtbl[0x60 / 8] = g_fake_unity + RVA_PLAYABLE_ON_ADVANCE_TIME;
    mixerVtbl[0x90 / 8] = g_fake_unity + RVA_ANIM_PLAYABLE_PREPROCESS;

    void *ctrlVtbl[24];
    memcpy(ctrlVtbl, mixerVtbl, sizeof ctrlVtbl);
    ctrlVtbl[0x18 / 8] = (void *)&mock_custom_prepare_frame;
    ctrlVtbl[0x90 / 8] = (void *)&mock_override_preproc;

    EngineFixesBotKernelsInit((uintptr_t)g_fake_unity);

    typedef void (*TraverseFn)(void *, void *);
    typedef void (*PreProcFn)(void *, void *, const void *);
    TraverseFn run_traverse = (TraverseFn)build_cave(
        playable_traverse_trampoline_bytes, PLAYABLETRAVERSE_LEN, PLAYABLETRAVERSE_SLOT, (void *)&EngineFixesPlayableTraverse);
    PreProcFn run_preproc = (PreProcFn)build_cave(
        preprocess_anim_trampoline_bytes, PREPROCESSANIMATION_LEN, PREPROCESSANIMATION_SLOT, (void *)&EngineFixesPreProcessAnimation);

    /* Test 1: Null root safety */
    FakeTraverser tr;
    tr.visitor = (uint8_t (*)(FakeVisitorInfo *))(g_fake_unity + RVA_PREPARE_FRAME_VISITOR);
    tr.allSimple = 1;
    FakeFrameData fd;
    memset(&fd, 0, sizeof fd);
    fd.frameId = 100;
    fd.baseSpeed = 1.0f;
    fd.effectivePlayState = 1u;
    FakeVisitorInfo vi;
    memset(&vi, 0, sizeof vi);
    vi.frameData = &fd;
    vi.deltaTime = 0.5;
    vi.weight = 1.0f;
    run_traverse(&tr, &vi); /* playable == NULL -> safe no-op */

    /* Test 2: Root mixer with 11 children covering ALL edge cases! */
    FakeConnections emptyConn;
    memset(&emptyConn, 0, sizeof emptyConn);

    /* Read-only HandleNode page to PROVE HNode+0x28 is NOT dirtied when already == child! */
    FakeHandleNode *roNode = (FakeHandleNode *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    FakePlayable clips[11];
    FakeHandleNode hnodes[11];
    for (int i = 0; i < 11; i++) {
        init_playable(&clips[i], clipVtbl, &hnodes[i], &emptyConn);
    }

    /* Child 0: WrapMode=0 (Clamp), time=0.25, dt=0.5, speed=2.0 -> newTime=1.25 (<2.0), RO HandleNode! */
    clips[0].handleNode = roNode;
    roNode->version = 4;
    roNode->playable = &clips[0];
    DWORD oldp;
    VirtualProtect(roNode, 4096, PAGE_READONLY, &oldp);
    clips[0].time = 0.25;
    clips[0].speed = 2.0;
    clips[0].wrapMode = 0u;

    /* Child 1: WrapMode=0 (Clamp reaching duration): time=1.8, dt=0.5 -> clamped 2.0, sets bit 0x400! */
    clips[1].time = 1.8;
    clips[1].duration = 2.0;
    clips[1].wrapMode = 0u;

    /* Child 2: WrapMode=1 (Loop via fmod): time=1.75, duration=2.0, dt=0.5 -> fmod(2.25, 2.0)=0.25, sets bit 0x200! */
    clips[2].time = 1.75;
    clips[2].duration = 2.0;
    clips[2].wrapMode = 1u;

    /* Child 3: WrapMode=1 (Loop tiny duration 1e-9 <= 1e-6): time=0.5, dt=0.5 -> resets to 0.0, sets bit 0x200! */
    clips[3].time = 0.5;
    clips[3].duration = 1e-9;
    clips[3].wrapMode = 1u;

    /* Child 4: WrapMode=2 (Hold/Done): prevTime=2.0 == duration=2.0 -> clamped 2.0, sets bit 0x40! */
    clips[4].time = 2.0;
    clips[4].duration = 2.0;
    clips[4].wrapMode = 2u;

    /* Child 5: m_TimeIsDirty (flag bit 2 = 0x4): skips time advance, clears bit 2 and bit 7! */
    clips[5].time = 0.75;
    clips[5].clipLastTime = 99.0;
    clips[5].flags = 1u | 0x04u | 0x80u;

    /* Child 6: m_TimeChanged (flag bit 8 = 0x100): must set vi.timeIsDirty = 1 and clear bit 8! */
    clips[6].time = 0.5;
    clips[6].flags = 1u | 0x100u;

    /* Child 7: m_Delay = 1.5 (> 0.0): must delegate to vanilla PrepareFrameVisitor! */
    clips[7].delay = 1.5;

    /* Child 8: m_HandleNode == NULL & m_PrevPlayState == 0: allocates node + calls ProcessPlayState! */
    clips[8].handleNode = NULL;
    clips[8].prevPlayState = 0;

    /* Child 9: Non-leaf AnimatorControllerPlayable with custom PrepareFrame (+0x18) + child 10! */
    FakeConn subConns[2];
    subConns[0].playable = NULL; subConns[0].weight = 0.0f; subConns[0].outputPort = 0;
    subConns[1].playable = &clips[10]; subConns[1].weight = 0.5f; subConns[1].outputPort = 0;
    FakeConnections ctrlConn;
    memset(&ctrlConn, 0, sizeof ctrlConn);
    ctrlConn.inputs = subConns;
    ctrlConn.inputCount = 2;
    clips[9].vtable = ctrlVtbl;
    clips[9].connections = &ctrlConn;
    clips[10].time = 0.1;

    /* Root mixer connects NULL + children 0..9 + duplicate child 0 (DAG already visited!) */
    FakeConn rootConns[12];
    rootConns[0].playable = NULL; rootConns[0].weight = 0.0f; rootConns[0].outputPort = 0;
    for (int i = 0; i < 10; i++) {
        rootConns[i + 1].playable = &clips[i];
        rootConns[i + 1].weight = 1.0f;
        rootConns[i + 1].outputPort = i;
    }
    rootConns[11].playable = &clips[0]; /* duplicate DAG visit: must NOT advance time twice! */
    rootConns[11].weight = 1.0f;
    rootConns[11].outputPort = 0;

    FakeConnections rootConn;
    memset(&rootConn, 0, sizeof rootConn);
    rootConn.inputs = rootConns;
    rootConn.inputCount = 12;

    FakePlayable root;
    FakeHandleNode rootHn;
    init_playable(&root, mixerVtbl, &rootHn, &rootConn);

    vi.playable = &root;
    vi.parent = NULL;
    vi.timeIsDirty = 0;
    run_traverse(&tr, &vi);

    /* Verify every single child's exact state! */
    if (clips[0].time != 1.25 || clips[0].prevTime != 0.25 || clips[0].clipLastTime != 0.25
        || clips[0].lastVisitFrameId != 100 || (clips[0].flags & 0x80u) == 0u) {
        fprintf(stderr, "FAIL clip0: time=%g prev=%g last=%g fid=%llu flags=0x%X\n",
                clips[0].time, clips[0].prevTime, clips[0].clipLastTime,
                (unsigned long long)clips[0].lastVisitFrameId, clips[0].flags);
        return 1;
    }
    if (clips[1].time != 2.0 || (clips[1].flags & 0x400u) == 0u) {
        fprintf(stderr, "FAIL clip1 clamp: time=%g flags=0x%X\n", clips[1].time, clips[1].flags);
        return 1;
    }
    if (fabs(clips[2].time - 0.25) > 1e-12 || (clips[2].flags & 0x200u) == 0u || g_fmod_calls != 1) {
        fprintf(stderr, "FAIL clip2 loop: time=%g flags=0x%X fmod=%d\n", clips[2].time, clips[2].flags, g_fmod_calls);
        return 1;
    }
    if (clips[3].time != 0.0 || (clips[3].flags & 0x200u) == 0u || g_fmod_calls != 1) {
        fprintf(stderr, "FAIL clip3 tiny dur loop: time=%g flags=0x%X\n", clips[3].time, clips[3].flags);
        return 1;
    }
    if (clips[4].time != 2.0 || (clips[4].flags & 0x40u) == 0u) {
        fprintf(stderr, "FAIL clip4 wrap2 done: time=%g flags=0x%X\n", clips[4].time, clips[4].flags);
        return 1;
    }
    if (clips[5].time != 0.75 || clips[5].clipLastTime != 99.0 || (clips[5].flags & 0x84u) != 0u) {
        fprintf(stderr, "FAIL clip5 dirty: time=%g last=%g flags=0x%X\n", clips[5].time, clips[5].clipLastTime, clips[5].flags);
        return 1;
    }
    if (vi.timeIsDirty != 1u || (clips[6].flags & 0x100u) != 0u) {
        fprintf(stderr, "FAIL clip6 timeChanged: dirty=%u flags=0x%X\n", vi.timeIsDirty, clips[6].flags);
        return 1;
    }
    if (g_vanilla_visitor_calls != 1 || clips[7].delay != 1.0) {
        fprintf(stderr, "FAIL clip7 delay: vanillaCalls=%d delay=%g\n", g_vanilla_visitor_calls, clips[7].delay);
        return 1;
    }
    if (g_pop_calls != 1 || g_create_calls != 1 || clips[8].handleNode != &g_created_node
        || g_created_node.playable != &clips[8] || g_proc_state_calls != 1) {
        fprintf(stderr, "FAIL clip8 alloc+procState: pop=%d create=%d proc=%d\n",
                g_pop_calls, g_create_calls, g_proc_state_calls);
        return 1;
    }
    if (g_custom_prep_calls != 1 || fabs(clips[10].time - 0.6) > 1e-12) {
        fprintf(stderr, "FAIL clip9/10 nested: prep=%d c10.time=%g\n", g_custom_prep_calls, clips[10].time);
        return 1;
    }

    /* Test 2B (P1-1 regression): WrapMode=2 (Hold) sticky m_TimeDone (bit 6 = 0x40) must NOT be cleared
     * when bit 6 is already set and fabs(prevTime - duration) > 1e-30 (both leaf fast path & direct visitor)! */
    FakePlayable stickyHold, stickyRoot;
    FakeHandleNode stickyHn, stickyRootHn;
    init_playable(&stickyHold, clipVtbl, &stickyHn, &emptyConn);
    stickyHold.wrapMode = 2u;
    stickyHold.time = 0.5;
    stickyHold.duration = 2.0;
    stickyHold.flags = 1u | 0x40u; /* bit 6 m_TimeDone already set */

    FakeConn stickyConns[1] = { { &stickyHold, 1.0f, 0 } };
    FakeConnections stickyRootConn;
    memset(&stickyRootConn, 0, sizeof stickyRootConn);
    stickyRootConn.inputs = stickyConns;
    stickyRootConn.inputCount = 1;
    init_playable(&stickyRoot, mixerVtbl, &stickyRootHn, &stickyRootConn);

    fd.frameId = 1001;
    fd.effectivePlayState = 1u;
    vi.playable = &stickyRoot;
    vi.parent = NULL;
    vi.deltaTime = 0.5;
    run_traverse(&tr, &vi);
    if (stickyHold.time != 1.0 || stickyHold.prevTime != 0.5 || stickyHold.lastVisitFrameId != 1001
        || (stickyHold.flags & 0x40u) == 0u)
    {
        fprintf(stderr, "FAIL wrap2 sticky m_TimeDone (leaf fast path): time=%g prev=%g fid=%llu flags=0x%X\n",
                stickyHold.time, stickyHold.prevTime, (unsigned long long)stickyHold.lastVisitFrameId, stickyHold.flags);
        return 1;
    }

    fd.frameId = 1002;
    fd.effectivePlayState = 1u;
    vi.playable = &stickyHold;
    vi.parent = NULL;
    vi.deltaTime = 0.5;
    run_traverse(&tr, &vi);
    if (stickyHold.time != 1.5 || stickyHold.prevTime != 1.0 || stickyHold.lastVisitFrameId != 1002
        || (stickyHold.flags & 0x40u) == 0u)
    {
        fprintf(stderr, "FAIL wrap2 sticky m_TimeDone (direct visitor): time=%g prev=%g fid=%llu flags=0x%X\n",
                stickyHold.time, stickyHold.prevTime, (unsigned long long)stickyHold.lastVisitFrameId, stickyHold.flags);
        return 1;
    }

    /* Test 3: Custom visitor + earlyOutFlag with m_ScriptingMethodTableEntry != 0 */
    FakePlayable sp;
    FakeHandleNode spHn;
    init_playable(&sp, clipVtbl, &spHn, &emptyConn);
    sp.scriptEntry = 7;
    fd.frameId = 101;
    fd.earlyOutFlag = 1u;
    tr.visitor = &mock_custom_visitor;
    vi.playable = &sp;
    vi.parent = NULL;
    run_traverse(&tr, &vi);
    if (tr.allSimple != 0u || g_custom_visitor_calls != 0) {
        fprintf(stderr, "FAIL earlyOut: allSimple=%u customCalls=%d\n", tr.allSimple, g_custom_visitor_calls);
        return 1;
    }
    fd.earlyOutFlag = 0u;
    run_traverse(&tr, &vi);
    if (g_custom_visitor_calls != 1 || sp.lastVisitFrameId != 101) {
        fprintf(stderr, "FAIL custom visitor: calls=%d fid=%llu\n", g_custom_visitor_calls, (unsigned long long)sp.lastVisitFrameId);
        return 1;
    }

    /* Test 4: EngineFixesPreProcessAnimation (null slots, non-anim bridge NextByType, leaves, override) */
    FakePlayable bridge, leafBehindBridge, leafDirect, subMixer, leafInSub, overrideNode;
    FakeHandleNode hnDummy[6];
    FakeConn bridgeConns[1] = { { &leafBehindBridge, 1.0f, 0 } };
    FakeConnections bridgeConn; memset(&bridgeConn, 0, sizeof bridgeConn); bridgeConn.inputs = bridgeConns; bridgeConn.inputCount = 1;
    FakeConn subMConns[1] = { { &leafInSub, 1.0f, 0 } };
    FakeConnections subMConn; memset(&subMConn, 0, sizeof subMConn); subMConn.inputs = subMConns; subMConn.inputCount = 1;

    init_playable(&bridge, mixerVtbl, &hnDummy[0], &bridgeConn); bridge.m_Type = 3; /* non-animation bridge! */
    init_playable(&leafBehindBridge, clipVtbl, &hnDummy[1], &emptyConn);
    init_playable(&leafDirect, clipVtbl, &hnDummy[2], &emptyConn);
    init_playable(&subMixer, mixerVtbl, &hnDummy[3], &subMConn);
    init_playable(&leafInSub, clipVtbl, &hnDummy[4], &emptyConn);
    init_playable(&overrideNode, ctrlVtbl, &hnDummy[5], &emptyConn);

    FakeConn ppConns[6] = {
        { NULL, 0.0f, 0 },
        { &leafDirect, 1.0f, 0 },
        { &bridge, 1.0f, 0 },
        { NULL, 0.0f, 0 },
        { &subMixer, 1.0f, 0 },
        { &overrideNode, 1.0f, 0 },
    };
    FakeConnections ppConn; memset(&ppConn, 0, sizeof ppConn); ppConn.inputs = ppConns; ppConn.inputCount = 6;
    FakePlayable ppRoot;
    FakeHandleNode ppRootHn;
    init_playable(&ppRoot, mixerVtbl, &ppRootHn, &ppConn);

    run_preproc(&ppRoot, (void *)0x1111, (const void *)0x2222);
    if (ppRoot.preProcessedFlag != 0 || leafDirect.preProcessedFlag != 0
        || bridge.preProcessedFlag != 1 || leafBehindBridge.preProcessedFlag != 0
        || subMixer.preProcessedFlag != 0 || leafInSub.preProcessedFlag != 0
        || overrideNode.preProcessedFlag != 0x55 || g_override_preproc_calls != 1)
    {
        fprintf(stderr, "FAIL PreProcessAnimation flags: root=%u direct=%u bridge=%u behind=%u sub=%u inSub=%u ovr=0x%X calls=%d\n",
                ppRoot.preProcessedFlag, leafDirect.preProcessedFlag, bridge.preProcessedFlag,
                leafBehindBridge.preProcessedFlag, subMixer.preProcessedFlag, leafInSub.preProcessedFlag,
                overrideNode.preProcessedFlag, g_override_preproc_calls);
        return 1;
    }

    printf("ALL unity_playable_traverse native execution tests passed (11-child DAG + RO HandleNode + WrapMode 0/1/2 + dirty/delay/script + PreProcessAnimation)!\n");
    return 0;
}
EOF

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off -I"$TMPDIR_WORK" \
    "$TMPDIR_WORK/test_pt.c" "$TMPDIR_WORK/botkernels.o" -o "$TMPDIR_WORK/test_pt.exe" -lm
"$TMPDIR_WORK/test_pt.exe"
