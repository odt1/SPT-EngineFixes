#!/usr/bin/env bash
# Verification harness for Wave 4D (Settings.FastUnityAnimatorBehaviours):
#   - Unity.AnimatorFireBehaviours (Animator::FireBehaviours @ RVA 0xB19570, 5B -> 16B cave)
#   - Unity.GetActiveChildCount.{AVX2,SSE2} (mecanim::statemachine::GetActiveChildCount @ RVA 0xB8C350, 7B -> 16B cave)
#   - Full ISA audit on Native/botkernels.c (zero VEX/AVX/SSE4/POPCNT in baseline functions; zero POPCNT/AVX-512 in AVX2)
#   - Standalone C + ASM execution tests through assembled trampolines + 1,000-array SIMD/NaN fuzz!
# usage: unity_animator_behaviours_check.sh [path to UnityPlayer.dll]
set -euo pipefail

if [[ -d "/c/msys64/ucrt64/bin" ]]; then
    export PATH="/c/msys64/ucrt64/bin:$PATH"
fi

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_animator_behaviours.s" -o "$TMPDIR_WORK/ab.o"
relocs=$(objdump -r "$TMPDIR_WORK/ab.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: unity_animator_behaviours.s produced relocations"; objdump -r "$TMPDIR_WORK/ab.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/ab.o" "$TMPDIR_WORK/ab.bin"
nm -n "$TMPDIR_WORK/ab.o" > "$TMPDIR_WORK/ab.syms"

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    -c "$DIR/../../Native/botkernels.c" -o "$TMPDIR_WORK/botkernels.o"
undefs=$(nm -u "$TMPDIR_WORK/botkernels.o" | wc -l)
test "$undefs" -eq 0 || { echo "FAIL: Native/botkernels.c has undefined symbols"; nm -u "$TMPDIR_WORK/botkernels.o"; exit 1; }
objdump -d -M intel "$TMPDIR_WORK/botkernels.o" > "$TMPDIR_WORK/botkernels.dis"

"$PY" - "$DIR/../../Client/NativePatches/UnityBotKernelPatches.cs" "$DLL" "$TMPDIR_WORK/ab.bin" "$TMPDIR_WORK/ab.syms" "$TMPDIR_WORK/botkernels.dis" "$TMPDIR_WORK" <<'PY'
import os, re, struct, subprocess, sys

cs_path, dll_path, bin_path, syms_path, c_dis_path, tmpdir = sys.argv[1:]
src = open(cs_path, encoding="utf-8").read()

def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name}"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+(?:long|int)\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f"missing const {name}"
    return int(m.group(1), 16)

# 1. Full ISA audit on Native/botkernels.c
cur_fn = None
avx_cnt = 0
for ln in open(c_dis_path, encoding="utf-8"):
    fm = re.match(r'^[0-9a-f]+ <([^>]+)>:', ln)
    if fm:
        cur_fn = fm.group(1)
        continue
    m = re.match(r'^\s*([0-9a-f]+):\s+((?:[0-9a-f]{2} )+)\s*(\S+)(?:\s+(.*))?$', ln)
    if not m or cur_fn is None:
        continue
    hb = m.group(2).strip().split()
    mn = m.group(3)
    hj = " ".join(hb)
    is_vex = mn.startswith("v") or hb[0] in ("c4", "c5")
    is_evex = hb[0] == "62"
    is_sse4 = "0f 38" in hj or "0f 3a" in hj
    is_popcnt = mn in ("popcnt", "lzcnt")
    # Note: `f3 0f bc` (tzcnt) is encoded as `rep bsf`, which executes identically as baseline `bsf` on non-zero inputs.
    assert not is_evex, f"EVEX/AVX-512 instruction in {cur_fn}: {mn}"
    assert not is_popcnt, f"POPCNT/LZCNT instruction in {cur_fn}: {mn}"
    assert not is_sse4, f"SSSE3/SSE4 instruction in {cur_fn}: {mn} ({hj})"
    if is_vex:
        assert cur_fn == "EngineFixesGetActiveChildCountAvx2", f"VEX/AVX instruction leaked into baseline function {cur_fn}: {mn}"
        avx_cnt += 1
assert avx_cnt >= 5, f"expected AVX2 instructions in EngineFixesGetActiveChildCountAvx2, saw {avx_cnt}"

# 2. Byte parity & CFG audit for 4D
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
    ("AnimatorFireBehaviours", 0xB19570, 5, "animator_fire_behaviours_trampoline", "animator_fire_behaviours_end", "fire_behaviours_fn_slot", "AnimatorFireBehavioursFnSlot"),
    ("GetActiveChildCount",    0xB8C350, 7, "active_child_count_trampoline",       "active_child_count_end",       "active_child_fn_slot",    "GetActiveChildCountFnSlot"),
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
    assert rout_cs == asm_bs, f"{name}Routine mismatch vs unity_animator_behaviours.s"
    h_lines.append(f"#define {name.upper()}_LEN {len(asm_bs)}")
    h_lines.append(f"#define {name.upper()}_SLOT 0x{slot_off:X}")
    h_lines.append(f"static const unsigned char {sym_s}_bytes[{len(asm_bs)}] = {{" + ",".join(f"0x{x:02X}" for x in asm_bs) + "};")

    fb, fe = pdata_range(rva)
    assert fb == rva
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
    assert lo in addrs and hi in addrs
    for addr, mn, ops in insns:
        if lo <= addr < hi:
            assert mn != "call"
        if mn.startswith("j") or mn == "call":
            tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
            if tm:
                tgt = int(tm.group(1), 16)
                assert not (lo < tgt < hi), f"{name}: branch {hex(addr)} enters patched entry {hex(tgt)}"

open(os.path.join(tmpdir, "bytes.h"), "w", encoding="utf-8").write("\n".join(h_lines) + "\n")
print(f"bytes + cfg-safety + ISA audit OK: AnimatorFireBehaviours (5B @ 0xB19570) & GetActiveChildCount (7B @ 0xB8C350, {avx_cnt} AVX2 insns isolated)")
PY

cat > "$TMPDIR_WORK/test_ab.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cpuid.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

extern void EngineFixesBotKernelsInit(uintptr_t unityBase);
extern uint8_t EngineFixesAnimatorFireBehaviours(void *self, uint32_t msg, void *animJob, int32_t targetLayer);
extern uint32_t EngineFixesGetActiveChildCountSse2(const void *evalCtx, const void *smMem, uint32_t idx, uint8_t isTrans);
extern uint32_t EngineFixesGetActiveChildCountAvx2(const void *evalCtx, const void *smMem, uint32_t idx, uint8_t isTrans);

#define RVA_CORE_VEC_DESTROY        0x0151C30ULL
#define RVA_ID_TO_PTR_LOOKUP        0x01558B0ULL
#define RVA_CORE_VEC_RESIZE_NOCHECK 0x037A1D0ULL
#define RVA_SCRIPTING_WRAPPER_FOR   0x078BD10ULL
#define RVA_FIND_SMB_RANGE          0x0AFBFE0ULL
#define RVA_SMB_FIRE_BEHAVIOUR      0x0B11140ULL
#define RVA_ACP_VALIDATE_LAYER      0x0B52EB0ULL
#define RVA_ACP_GET_STATE_INFO      0x0B547C0ULL
#define RVA_OBJECT_ID_TO_PTR        0x1CF93C8ULL
#define RVA_MONO_WBARRIER_SET_FIELD 0x1CFA8F0ULL

typedef struct {
    void *node;
    uint32_t version;
    uint32_t pad;
} FakeHandle;

typedef struct {
    uint8_t pad[0x20];
    uint32_t version;
    uint32_t pad2;
    void *playable;
} FakeHNode;

typedef struct {
    FakeHandle *data;
    uint32_t memLabel;
    uint32_t pad0;
    int64_t size;
    uint64_t capAndFlag;
} FakeVec;

typedef struct {
    uint32_t hash;
    int32_t layer;
    uint32_t start;
    uint32_t count;
} FakeRangeEntry;

typedef struct {
    uint32_t fullPathHash;
    int32_t layerIndex;
} FakeSmbKey;

typedef struct {
    uint64_t storage[12];
    void *ptrs[12];
    int32_t types[12];
    int32_t count;
    int32_t pad;
} FakeScriptingArgs;

typedef struct {
    int32_t data[9];
} FakeStateInfo;

typedef struct {
    uint32_t hash;
    uint32_t pad0;
    int32_t key;
    uint32_t pad1;
    void *val;
} FakeHtNode;
_Static_assert(sizeof(FakeHtNode) == 0x18, "FakeHtNode");

typedef struct {
    FakeHtNode *nodes;
    uint32_t mask;
} FakeHt;

static uint8_t *g_fake_unity = NULL;
static int g_vec_resize_calls = 0;
static int g_vec_destroy_calls = 0;
static int g_wrapper_calls = 0;
static int g_get_state_info_calls = 0;
static int g_fire_beh_calls = 0;
static int g_find_range_fallback_calls = 0;
static int g_invalidate_after_fire = 0;
static int g_fail_vec_resize = 0;
static uint8_t *g_mutate_anim_obj = NULL;
static uint32_t g_mutate_anim_type = 0u;
static void *g_mutate_next_wrapper = NULL;

typedef struct {
    uint32_t hash;
    int32_t layer;
    uint32_t msg;
} FireLogEntry;
static FireLogEntry g_fire_log[32];
static int g_fire_log_n = 0;

static void *g_fake_wrapper_obj = (void *)(uintptr_t)0xAA55112233440000ULL;
static uint8_t *g_cur_anim_job_flag = NULL;
static uint8_t *g_cur_self = NULL;

static void mock_vec_resize(FakeVec *v, int64_t n)
{
    g_vec_resize_calls++;
    if (g_fail_vec_resize) {
        v->data = NULL;
        v->capAndFlag = 1ULL;
        return;
    }
    v->data = (FakeHandle *)malloc((size_t)n * sizeof(FakeHandle));
    v->capAndFlag = (uint64_t)n << 1; /* owned */
}
static void mock_vec_destroy(FakeVec *v)
{
    g_vec_destroy_calls++;
    if (v->data && (v->capAndFlag & 1) == 0) {
        free(v->data);
        v->data = NULL;
    }
}
static void **mock_scripting_wrapper(void **out, void *obj)
{
    (void)obj;
    g_wrapper_calls++;
    *out = g_fake_wrapper_obj;
    return out;
}
static void mock_wbarrier(void *obj, void *slot, void *val)
{
    (void)obj;
    *(void **)slot = val;
}
static uint8_t *mock_ht_lookup(void *htPtr, const int32_t *idPtr)
{
    FakeHt *ht = (FakeHt *)htPtr;
    int32_t want = *idPtr;
    uint64_t n = ((uint64_t)ht->mask + 8ULL) / 8ULL;
    for (uint64_t i = 0; i < n; i++) {
        if (ht->nodes[i].hash < 0xFFFFFFFEu && ht->nodes[i].key == want) {
            return (uint8_t *)&ht->nodes[i];
        }
    }
    return (uint8_t *)(ht->nodes + n);
}
static void *mock_find_range_fallback(uint64_t *out, const FakeSmbKey *key, const void *desc)
{
    (void)key; (void)desc;
    g_find_range_fallback_calls++;
    *out = 0ULL;
    return out;
}
static uint8_t mock_validate_layer(void *acp, int32_t layer) { (void)acp; (void)layer; return 1u; }
static uint8_t mock_get_state_info(void *acp, int32_t layer, int32_t idx, FakeStateInfo *out)
{
    (void)acp;
    g_get_state_info_calls++;
    /* Encode deterministic fullPathHash = 0x1000 + layer*16 + idx (matches stateConst+0x38 setup!) */
    out->data[0] = 100 + layer;
    out->data[1] = 200 + idx;
    out->data[2] = 0x1000 + layer * 16 + idx;
    return 1u;
}
static uint8_t mock_fire_behaviour(void *player, const FakeSmbKey *key, FakeScriptingArgs *args, uint32_t msg, uint8_t isState)
{
    (void)player;
    g_fire_beh_calls++;
    /* Verify re-entrancy bit 0x80 is SET on Animator+0x194 during callback! */
    if (g_cur_self && ((*(uint32_t *)(g_cur_self + 0x194)) & 0x80u) == 0u) {
        fprintf(stderr, "FAIL reentrancy bit 0x80 not set during FireBehaviour\n");
        exit(1);
    }
    /* Verify exact UnityScriptingArgs ABI! */
    if (isState != 1u || args->count != 3 || args->types[0] != 5 || args->types[1] != 6 || args->types[2] != 1
        || args->ptrs[0] != g_fake_wrapper_obj || args->ptrs[1] == NULL
        || *(int32_t *)args->ptrs[2] != key->layerIndex)
    {
        fprintf(stderr, "FAIL ScriptingArgs ABI mismatch: count=%d types=%d,%d,%d ptr0=%p layer=%d/%d\n",
                args->count, args->types[0], args->types[1], args->types[2],
                args->ptrs[0], *(int32_t *)args->ptrs[2], key->layerIndex);
        exit(1);
    }
    if (g_fire_log_n < 32) {
        g_fire_log[g_fire_log_n].hash = key->fullPathHash;
        g_fire_log[g_fire_log_n].layer = key->layerIndex;
        g_fire_log[g_fire_log_n].msg = msg;
        g_fire_log_n++;
    }
    if (g_invalidate_after_fire && g_cur_anim_job_flag) {
        *g_cur_anim_job_flag = 0u; /* simulate C# destroying Animator mid-callback! */
    }
    if (g_mutate_anim_obj != NULL) {
        *(uint32_t *)(g_mutate_anim_obj + 0x20) = g_mutate_anim_type;
        g_fake_wrapper_obj = g_mutate_next_wrapper;
        g_mutate_anim_obj = NULL;
    }
    return 1u;
}

static uint8_t g_sender_has_beh = 1u;
static void *g_sender_beh_vec = NULL;
static void *g_sender_desc = NULL;
static int g_sender_dead_guard = 0;

static uint8_t sender_is_init(void *s) { (void)s; return 1u; }
static uint8_t sender_has_beh(void *s) { (void)s; return g_sender_has_beh; }
static void *sender_get_beh_vec(void *s)
{
    (void)s;
    if (g_sender_dead_guard && g_cur_anim_job_flag && *g_cur_anim_job_flag == 0u) {
        fprintf(stderr, "FAIL UAF: touched sender->GetBehaviours AFTER Animator was invalidated!\n");
        exit(1);
    }
    return g_sender_beh_vec;
}
static void *sender_get_desc(void *s)
{
    (void)s;
    if (g_sender_dead_guard && g_cur_anim_job_flag && *g_cur_anim_job_flag == 0u) {
        fprintf(stderr, "FAIL UAF: touched sender->GetDesc AFTER Animator was invalidated!\n");
        exit(1);
    }
    return g_sender_desc;
}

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
static void commit_page(uint8_t *base, uint64_t rva)
{
    uintptr_t page = ((uintptr_t)(base + rva)) & ~(uintptr_t)0xFFFull;
    if (!VirtualAlloc((void *)page, 4096, MEM_COMMIT, PAGE_READWRITE)) exit(1);
}
static void *build_cave(const unsigned char *bytes, size_t len, size_t slotOff, void *fnPtr)
{
    uint8_t *c = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    memcpy(c, bytes, len);
    uint64_t a = (uint64_t)(uintptr_t)fnPtr;
    memcpy(c + slotOff, &a, 8);
    DWORD oldp;
    VirtualProtect(c, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), c, len);
    return c;
}

/* Helper to set a Unity OffsetPtr<T> at `slot` pointing to `target` */
static void set_offptr(void *slot, const void *target)
{
    *(int64_t *)slot = (const uint8_t *)target - (const uint8_t *)slot;
}

static int cpu_has_avx2(void)
{
    unsigned int a = 0, b = 0, c = 0, d = 0;
    __cpuid(0, a, b, c, d);
    if (a < 7) return 0;
    __cpuid(1, a, b, c, d);
    if ((c & ((1u << 27) | (1u << 28))) != ((1u << 27) | (1u << 28))) return 0;
    uint32_t lo, hi;
    __asm__ __volatile__(".byte 0x0f, 0x01, 0xd0" : "=a"(lo), "=d"(hi) : "c"(0u));
    if ((lo & 6u) != 6u) return 0;
    __cpuid_count(7, 0, a, b, c, d);
    return (b & (1u << 5)) != 0;
}

static uint32_t scalar_oracle_active_children(const float *weights, uint32_t count)
{
    uint32_t r = 0;
    for (uint32_t i = 0; i < count; i++) {
        float w = weights[i];
        /* Exact ucomiss w, 0.0f; jpe inc; je skip; inc */
        if (!(w == 0.0f)) r++;
    }
    return r;
}

static float u32f(uint32_t u) { float f; memcpy(&f, &u, 4); return f; }

int main(void)
{
    g_fake_unity = (uint8_t *)VirtualAlloc(NULL, 0x1E00000, MEM_RESERVE, PAGE_NOACCESS);
    if (!g_fake_unity) return 1;

    commit_page(g_fake_unity, RVA_OBJECT_ID_TO_PTR);
    commit_page(g_fake_unity, RVA_MONO_WBARRIER_SET_FIELD);
    write_thunk(g_fake_unity, RVA_CORE_VEC_DESTROY, (void *)&mock_vec_destroy);
    write_thunk(g_fake_unity, RVA_ID_TO_PTR_LOOKUP, (void *)&mock_ht_lookup);
    write_thunk(g_fake_unity, RVA_CORE_VEC_RESIZE_NOCHECK, (void *)&mock_vec_resize);
    write_thunk(g_fake_unity, RVA_SCRIPTING_WRAPPER_FOR, (void *)&mock_scripting_wrapper);
    write_thunk(g_fake_unity, RVA_FIND_SMB_RANGE, (void *)&mock_find_range_fallback);
    write_thunk(g_fake_unity, RVA_SMB_FIRE_BEHAVIOUR, (void *)&mock_fire_behaviour);
    write_thunk(g_fake_unity, RVA_ACP_VALIDATE_LAYER, (void *)&mock_validate_layer);
    write_thunk(g_fake_unity, RVA_ACP_GET_STATE_INFO, (void *)&mock_get_state_info);
    *(void **)(g_fake_unity + RVA_MONO_WBARRIER_SET_FIELD) = (void *)&mock_wbarrier;

    EngineFixesBotKernelsInit((uintptr_t)g_fake_unity);

    typedef uint8_t (*FireBehFn)(void *, uint32_t, void *, int32_t);
    typedef uint32_t (*ActiveChildFn)(const void *, const void *, uint32_t, uint8_t);
    FireBehFn run_fire = (FireBehFn)build_cave(
        animator_fire_behaviours_trampoline_bytes, ANIMATORFIREBEHAVIOURS_LEN, ANIMATORFIREBEHAVIOURS_SLOT,
        (void *)&EngineFixesAnimatorFireBehaviours);
    ActiveChildFn run_ac_sse2 = (ActiveChildFn)build_cave(
        active_child_count_trampoline_bytes, GETACTIVECHILDCOUNT_LEN, GETACTIVECHILDCOUNT_SLOT,
        (void *)&EngineFixesGetActiveChildCountSse2);
    ActiveChildFn run_ac_avx2 = (ActiveChildFn)build_cave(
        active_child_count_trampoline_bytes, GETACTIVECHILDCOUNT_LEN, GETACTIVECHILDCOUNT_SLOT,
        (void *)&EngineFixesGetActiveChildCountAvx2);

    /* =====================================================================
     * Part 1: Test Animator::FireBehaviours
     * ===================================================================== */
    static void *senderVtbl[4] = {
        (void *)&sender_is_init,
        (void *)&sender_has_beh,
        (void *)&sender_get_beh_vec,
        (void *)&sender_get_desc,
    };

    /* Build SMB objects:
     *   SMB 101: implements ONLY OnStateEnter (msg=1 -> slot 0x14)
     *   SMB 102: implements OnStateUpdate (msg=2 -> slot 0x15) and OnStateMove (msg=8 -> slot 0x17)
     */
    void *methods101[0x20]; memset(methods101, 0, sizeof methods101); methods101[0x14] = (void *)0x1111;
    void *methods102[0x20]; memset(methods102, 0, sizeof methods102); methods102[0x15] = (void *)0x2222; methods102[0x17] = (void *)0x3333;
    uint8_t smb101[0x120]; memset(smb101, 0, sizeof smb101); *(void **)(smb101 + 0x108) = methods101;
    uint8_t smb102[0x120]; memset(smb102, 0, sizeof smb102); *(void **)(smb102 + 0x108) = methods102;

    FakeHtNode htNodes[4];
    memset(htNodes, 0xFF, sizeof htNodes);
    htNodes[0].hash = 4; htNodes[0].key = 101; htNodes[0].val = smb101;
    htNodes[1].hash = 8; htNodes[1].key = 102; htNodes[1].val = smb102;
    FakeHt ht = { htNodes, 3u * 8u };
    *(void **)(g_fake_unity + RVA_OBJECT_ID_TO_PTR) = &ht;

    int32_t behIds[2] = { 101, 102 };
    struct { int32_t *data; uint64_t cap; uint64_t size; } behVec = { behIds, 2, 2 };
    uint32_t descIndices[3] = { 0, 1, 0 }; /* idx 0 -> smb101 (Enter only), idx 1 -> smb102 (Update+Move) */

    /* Range entries sorted by (unsigned hash, signed layer):
     *   (0x1000, layer 0): start=0, count=1 -> smb101 (Enter ONLY! Update/Move must SKIP!)
     *   (0x1010, layer 1): start=1, count=1 -> smb102 (Update + Move!)
     *   (0x1020, layer 2): start=1, count=1 -> smb102 (Update + Move!)
     *   (0x1023, layer 2): start=1, count=1 -> smb102 (stateInfoIdx=3!)
     */
    FakeRangeEntry ranges[4] = {
        { 0x1000u, 0, 0, 1 },
        { 0x1010u, 1, 1, 1 },
        { 0x1020u, 2, 1, 1 },
        { 0x1023u, 2, 1, 1 },
    };
    uint8_t desc[0x80];
    memset(desc, 0, sizeof desc);
    *(void **)(desc + 0x38) = NULL;
    *(void **)(desc + 0x48) = &ranges[0];
    *(void **)(desc + 0x50) = &ranges[4];
    *(void **)(desc + 0x60) = descIndices;
    g_sender_beh_vec = &behVec;
    g_sender_desc = desc;

    /* Build 3-layer / 3-state-machine ControllerConstant + ControllerMemory with OffsetPtrs!
     * For layer L, stateIdx 0 has fullPathHash = 0x1000 + L*16 + 0, stateIdx 3 has 0x1000 + L*16 + 3. */
    uint8_t ctrlConst[0x400]; memset(ctrlConst, 0, sizeof ctrlConst);
    uint8_t ctrlMem[0x400]; memset(ctrlMem, 0, sizeof ctrlMem);
    uint32_t layerConsts[3] = { 0, 1, 2 }; /* identity initially */
    int64_t layerPtrs[3];
    for (int l = 0; l < 3; l++) set_offptr(&layerPtrs[l], &layerConsts[l]);
    *(uint32_t *)(ctrlConst + 0x00) = 3; /* layerCount */
    set_offptr(ctrlConst + 0x08, layerPtrs);
    *(uint32_t *)(ctrlConst + 0x10) = 3; /* smCount */

    uint8_t smConsts[3][0x80]; memset(smConsts, 0, sizeof smConsts);
    uint8_t stateConsts[3][4][0x60]; memset(stateConsts, 0, sizeof stateConsts);
    int64_t stateOffs[3][4];
    int64_t smConstOffs[3];
    uint8_t smMems[3][0x80]; memset(smMems, 0, sizeof smMems);
    int64_t smMemOffs[3];

    for (int s = 0; s < 3; s++) {
        *(uint32_t *)(smConsts[s] + 0x00) = 4; /* 4 states */
        for (int st = 0; st < 4; st++) {
            *(uint32_t *)(stateConsts[s][st] + 0x38) = (uint32_t)(0x1000 + s * 16 + st);
            set_offptr(&stateOffs[s][st], stateConsts[s][st]);
        }
        set_offptr(smConsts[s] + 0x08, stateOffs[s]);
        set_offptr(&smConstOffs[s], smConsts[s]);

        *(uint32_t *)(smMems[s] + 0x18) = 0; /* stateInfoIdx 0 -> state 0 */
        *(uint32_t *)(smMems[s] + 0x1C) = 1; /* stateInfoIdx 1 -> state 1 */
        *(uint32_t *)(smMems[s] + 0x20) = 2; /* stateInfoIdx 2 -> state 2 */
        *(uint32_t *)(smMems[s] + 0x24) = 3; /* stateInfoIdx 3 -> state 3 */
        *(uint8_t *)(smMems[s] + 0x79) = 1;  /* hasNextState */
        set_offptr(&smMemOffs[s], smMems[s]);
    }
    set_offptr(ctrlConst + 0x18, smConstOffs);
    set_offptr(ctrlMem + 0x08, smMemOffs);
    *(uint32_t *)(ctrlMem + 0x28) = 1; /* active */

    uint32_t smOutBufs[3][8]; memset(smOutBufs, 0, sizeof smOutBufs);
    uint32_t *smOutPtrs[3] = { smOutBufs[0], smOutBufs[1], smOutBufs[2] };
    struct { uint64_t pad; uint32_t **outputs; } smOutputs = { 0, smOutPtrs };

    uint8_t fakeAnimObj[0x40]; memset(fakeAnimObj, 0, sizeof fakeAnimObj);
    *(uint32_t *)(fakeAnimObj + 0x20) = 2u;
    *(void **)(fakeAnimObj + 0x28) = g_fake_wrapper_obj;

    uint8_t acp[0x200]; memset(acp, 0, sizeof acp);
    *(double *)(acp + 0x58) = 0.0;
    *(uint32_t *)(acp + 0x84) = 1u;
    *(void **)(acp + 0x110) = senderVtbl;
    *(void **)(acp + 0x128) = ctrlConst;
    *(void **)(acp + 0x138) = ctrlMem;
    *(void **)(acp + 0x140) = &smOutputs;
    *(void **)(acp + 0x170) = fakeAnimObj; /* player->m_Animator */
    *(void **)(acp + 0x180) = acp + 0x110; /* player->m_Sender */

    FakeHNode acpHn; memset(&acpHn, 0, sizeof acpHn); acpHn.version = 8u; acpHn.playable = acp;
    FakeHandle handles1[1] = { { &acpHn, 8u, 0u } };

    uint8_t animJobFlagBuf[0x40]; memset(animJobFlagBuf, 0, sizeof animJobFlagBuf); animJobFlagBuf[0x39] = 1u;
    uint64_t animJob70Val = 1ULL;
    uint8_t animJob[0x80]; memset(animJob, 0, sizeof animJob);
    *(void **)(animJob + 0x68) = animJobFlagBuf;
    *(void **)(animJob + 0x70) = &animJob70Val;
    g_cur_anim_job_flag = &animJobFlagBuf[0x39];

    uint8_t selfAnim[0x500]; memset(selfAnim, 0, sizeof selfAnim);
    selfAnim[0x491] = 1u;
    *(void **)(selfAnim + 0x498) = handles1;
    *(int64_t *)(selfAnim + 0x4A8) = 1;
    g_cur_self = selfAnim;

    /* Test 1A: Layer 0 has Update (msg=2), but SMB 101 ONLY implements Enter (msg=1)!
     * Must SKIP GetAnimatorStateInfo, ScriptingWrapperFor, AND FireBehaviour, yet STILL clear smOutBufs[0][0]! */
    smOutBufs[0][0] = 2u;
    uint8_t ret = run_fire(selfAnim, 2u, animJob, -1);
    if (ret != 0u || g_get_state_info_calls != 0 || g_wrapper_calls != 0 || g_fire_beh_calls != 0 || smOutBufs[0][0] != 0u) {
        fprintf(stderr, "FAIL 1A skip non-matching SMB: ret=%u info=%d wrap=%d fire=%d rem=0x%X\n",
                ret, g_get_state_info_calls, g_wrapper_calls, g_fire_beh_calls, smOutBufs[0][0]);
        return 1;
    }

    /* Test 1B: Layers 0 (skip), 1 (fires m0=2 -> hash 0x1010), 2 (fires m0=2 -> hash 0x1020 AND m2=2 -> hash 0x1023)!
     * Must fire in exact order (layer 1 m0, layer 2 m0, layer 2 m2), call ScriptingWrapperFor ONCE! */
    smOutBufs[0][0] = 2u; /* skipped */
    smOutBufs[1][0] = 2u; /* fires (0x1010, L1) */
    smOutBufs[2][0] = 2u; /* fires (0x1020, L2) */
    smOutBufs[2][2] = 2u; /* fires (0x1023, L2) */
    g_fire_log_n = 0;
    ret = run_fire(selfAnim, 2u, animJob, -1);
    if (ret != 1u || g_wrapper_calls != 1 || g_fire_beh_calls != 3 || g_get_state_info_calls != 3
        || g_fire_log_n != 3
        || g_fire_log[0].hash != 0x1010u || g_fire_log[0].layer != 1
        || g_fire_log[1].hash != 0x1020u || g_fire_log[1].layer != 2
        || g_fire_log[2].hash != 0x1023u || g_fire_log[2].layer != 2
        || smOutBufs[1][0] != 0u || smOutBufs[2][0] != 0u || smOutBufs[2][2] != 0u
        || (*(uint32_t *)(selfAnim + 0x194) & 0x80u) != 0u
        || g_vec_resize_calls != 0)
    {
        fprintf(stderr, "FAIL 1B multi-layer cached wrapper: ret=%u wrap=%d fire=%d log=%d heap=%d\n",
                ret, g_wrapper_calls, g_fire_beh_calls, g_fire_log_n, g_vec_resize_calls);
        return 1;
    }

    /* Test 1C: targetLayer == 2 fires ONLY layer 2, leaving layer 1 bits untouched! */
    smOutBufs[1][0] = 8u; /* Move on layer 1 (must NOT fire or clear!) */
    smOutBufs[2][0] = 8u; /* Move on layer 2 (MUST fire and clear!) */
    g_fire_beh_calls = g_wrapper_calls = g_fire_log_n = 0;
    ret = run_fire(selfAnim, 8u, animJob, 2);
    if (ret != 1u || g_fire_beh_calls != 1 || g_fire_log[0].layer != 2 || smOutBufs[1][0] != 8u || smOutBufs[2][0] != 0u) {
        fprintf(stderr, "FAIL 1C targetLayer: ret=%u fire=%d sm1=0x%X sm2=0x%X\n", ret, g_fire_beh_calls, smOutBufs[1][0], smOutBufs[2][0]);
        return 1;
    }

    /* Test 1D: Mid-callback Animator destruction (UAF safety proof!) */
    smOutBufs[1][0] = 2u;
    smOutBufs[1][2] = 2u;
    smOutBufs[2][0] = 2u;
    g_invalidate_after_fire = 1;
    g_sender_dead_guard = 1;
    g_fire_beh_calls = 0;
    ret = run_fire(selfAnim, 2u, animJob, -1);
    if (ret != 1u || g_fire_beh_calls != 1 || smOutBufs[1][0] != 0u || smOutBufs[1][2] != 2u || smOutBufs[2][0] != 2u) {
        fprintf(stderr, "FAIL 1D mid-callback destroy: ret=%u fire=%d s10=0x%X s12=0x%X s20=0x%X\n",
                ret, g_fire_beh_calls, smOutBufs[1][0], smOutBufs[1][2], smOutBufs[2][0]);
        return 1;
    }
    g_invalidate_after_fire = 0;
    g_sender_dead_guard = 0;
    animJobFlagBuf[0x39] = 1u;

    /* Test 1E: Heap fallback when controller playables count > 8 (12 entries) */
    FakeHandle handles12[12];
    for (int i = 0; i < 12; i++) handles12[i] = handles1[0];
    *(void **)(selfAnim + 0x498) = handles12;
    *(int64_t *)(selfAnim + 0x4A8) = 12;
    smOutBufs[1][0] = smOutBufs[1][2] = smOutBufs[2][0] = 0u;
    g_vec_resize_calls = g_vec_destroy_calls = 0;
    run_fire(selfAnim, 2u, animJob, -1);
    if (g_vec_resize_calls != 1 || g_vec_destroy_calls != 1) {
        fprintf(stderr, "FAIL 1E heap fallback >8: resize=%d destroy=%d\n", g_vec_resize_calls, g_vec_destroy_calls);
        return 1;
    }

    /* Test 1F: Synced (non-identity) layers: layer 0 & layer 2 BOTH map to smIdx 0, layer 1 -> smIdx 1!
     * Must fire in exact ascending (smIdx, layer) order: (sm 0, L0), (sm 0, L2), (sm 1, L1), and clear once after sm 0! */
    *(void **)(selfAnim + 0x498) = handles1;
    *(int64_t *)(selfAnim + 0x4A8) = 1;
    layerConsts[0] = 0; layerConsts[1] = 1; layerConsts[2] = 0;
    /* Add range entry for (hash 0x1000, layer 2) -> smb102 (Update) and (hash 0x1000, layer 0) -> smb102 (Update) */
    FakeRangeEntry syncedRanges[3] = {
        { 0x1000u, 0, 1, 1 },
        { 0x1000u, 2, 1, 1 },
        { 0x1010u, 1, 1, 1 },
    };
    *(void **)(desc + 0x48) = &syncedRanges[0];
    *(void **)(desc + 0x50) = &syncedRanges[3];
    /* Note: mock_get_state_info encodes hash = 0x1000 + layer*16 + idx; for synced layer 2 we need hash 0x1000 on layer 2 too,
     * so set smConsts[0] state 0 hash = 0x1000 (which matches syncedRanges[0] & [1]!) and verify callback order via layer! */
    smOutBufs[0][0] = 2u;
    smOutBufs[1][0] = 2u;
    smOutBufs[2][0] = 0u;
    g_fire_beh_calls = g_wrapper_calls = g_fire_log_n = 0;
    ret = run_fire(selfAnim, 2u, animJob, -1);
    if (ret != 1u || g_fire_beh_calls != 3 || g_wrapper_calls != 1 || g_fire_log_n != 3
        || g_fire_log[0].layer != 0 || g_fire_log[1].layer != 2 || g_fire_log[2].layer != 1
        || smOutBufs[0][0] != 0u || smOutBufs[1][0] != 0u)
    {
        fprintf(stderr, "FAIL 1F synced layers: ret=%u fire=%d wrap=%d layers=%d,%d,%d rem=%X,%X\n",
                ret, g_fire_beh_calls, g_wrapper_calls,
                g_fire_log_n > 0 ? g_fire_log[0].layer : -1,
                g_fire_log_n > 1 ? g_fire_log[1].layer : -1,
                g_fire_log_n > 2 ? g_fire_log[2].layer : -1,
                smOutBufs[0][0], smOutBufs[1][0]);
        return 1;
    }

    /* Test 1G (P1-2 regression): WrapperCache must fail closed and re-query ScriptingWrapperFor
     * when a prior callback changes animObj+0x20 away from direct mode (2 -> 1 GCHandle or 2 -> 0 disconnected),
     * or when the cached wrapper pointer is NULL! */
    layerConsts[0] = 0; layerConsts[1] = 1; layerConsts[2] = 2;
    *(void **)(desc + 0x48) = &ranges[0];
    *(void **)(desc + 0x50) = &ranges[4];

    void *origWrapper = (void *)(uintptr_t)0xAA55112233440000ULL;
    void *newWrapper  = (void *)(uintptr_t)0xBB66223344550000ULL;

    /* 1G-a: Callback switches animObj+0x20 from 2 -> 1 (GCHandle mode) while leaving +0x28 unchanged */
    g_fake_wrapper_obj = origWrapper;
    *(uint32_t *)(fakeAnimObj + 0x20) = 2u;
    *(void **)(fakeAnimObj + 0x28) = origWrapper;
    g_mutate_anim_obj = fakeAnimObj;
    g_mutate_anim_type = 1u;
    g_mutate_next_wrapper = newWrapper;
    smOutBufs[0][0] = 0u;
    smOutBufs[1][0] = 2u;
    smOutBufs[2][0] = 2u;
    smOutBufs[2][2] = 0u;
    g_fire_beh_calls = g_wrapper_calls = g_fire_log_n = 0;
    ret = run_fire(selfAnim, 2u, animJob, -1);
    if (ret != 1u || g_fire_beh_calls != 2 || g_wrapper_calls != 2) {
        fprintf(stderr, "FAIL 1G-a wrapper mode 2->1 re-query: ret=%u fire=%d wrap=%d\n",
                ret, g_fire_beh_calls, g_wrapper_calls);
        return 1;
    }

    /* 1G-b: Callback disconnects wrapper (animObj+0x20 2 -> 0, wrapper -> NULL); subsequent layers re-query every time */
    g_fake_wrapper_obj = origWrapper;
    *(uint32_t *)(fakeAnimObj + 0x20) = 2u;
    *(void **)(fakeAnimObj + 0x28) = origWrapper;
    g_mutate_anim_obj = fakeAnimObj;
    g_mutate_anim_type = 0u;
    g_mutate_next_wrapper = NULL;
    smOutBufs[1][0] = 2u;
    smOutBufs[2][0] = 2u;
    smOutBufs[2][2] = 2u;
    g_fire_beh_calls = g_wrapper_calls = g_fire_log_n = 0;
    ret = run_fire(selfAnim, 2u, animJob, -1);
    if (ret != 1u || g_fire_beh_calls != 3 || g_wrapper_calls != 3) {
        fprintf(stderr, "FAIL 1G-b wrapper mode 2->0 re-query: ret=%u fire=%d wrap=%d\n",
                ret, g_fire_beh_calls, g_wrapper_calls);
        return 1;
    }

    /* 1G-c: Direct mode (2) with NULL cached wrapper still fails closed and re-queries */
    g_fake_wrapper_obj = NULL;
    *(uint32_t *)(fakeAnimObj + 0x20) = 2u;
    *(void **)(fakeAnimObj + 0x28) = NULL;
    smOutBufs[1][0] = 2u;
    smOutBufs[2][0] = 2u;
    smOutBufs[2][2] = 0u;
    g_fire_beh_calls = g_wrapper_calls = g_fire_log_n = 0;
    ret = run_fire(selfAnim, 2u, animJob, -1);
    if (ret != 1u || g_fire_beh_calls != 2 || g_wrapper_calls != 2) {
        fprintf(stderr, "FAIL 1G-c null wrapper re-query: ret=%u fire=%d wrap=%d\n",
                ret, g_fire_beh_calls, g_wrapper_calls);
        return 1;
    }
    g_fake_wrapper_obj = origWrapper;
    *(uint32_t *)(fakeAnimObj + 0x20) = 2u;
    *(void **)(fakeAnimObj + 0x28) = origWrapper;

    /* Test 1H (P2-1 & P2-3 regressions): NULL smOutputs / smCount==0 guard and NULL heap resize recovery */
    *(void **)(acp + 0x140) = NULL;
    ret = run_fire(selfAnim, 2u, animJob, -1);
    if (ret != 0u || (*(uint32_t *)(selfAnim + 0x194) & 0x80u) != 0u) {
        fprintf(stderr, "FAIL 1H null smOutputs guard: ret=%u flags=0x%X\n", ret, *(uint32_t *)(selfAnim + 0x194));
        return 1;
    }
    *(void **)(acp + 0x140) = &smOutputs;

    *(void **)(selfAnim + 0x498) = handles12;
    *(int64_t *)(selfAnim + 0x4A8) = 12;
    g_fail_vec_resize = 1;
    g_vec_resize_calls = g_vec_destroy_calls = 0;
    ret = run_fire(selfAnim, 2u, animJob, -1);
    if (ret != 0u || g_vec_resize_calls != 1 || g_vec_destroy_calls != 1
        || (*(uint32_t *)(selfAnim + 0x194) & 0x80u) != 0u)
    {
        fprintf(stderr, "FAIL 1H null heap resize recovery: ret=%u resize=%d destroy=%d flags=0x%X\n",
                ret, g_vec_resize_calls, g_vec_destroy_calls, *(uint32_t *)(selfAnim + 0x194));
        return 1;
    }
    g_fail_vec_resize = 0;
    *(void **)(selfAnim + 0x498) = handles1;
    *(int64_t *)(selfAnim + 0x4A8) = 1;

    /* =====================================================================
     * Part 2: Test GetActiveChildCount (SSE2 + AVX2 parity + NaN + 1,000 fuzz)
     * ===================================================================== */
    typedef struct { void *p; float w; int32_t port; } Conn16;
    static Conn16 conns[256];
    uint8_t childConnObj[0x40]; memset(childConnObj, 0, sizeof childConnObj);
    *(void **)(childConnObj + 0x20) = conns;
    uint8_t childPlayable[0x40]; memset(childPlayable, 0, sizeof childPlayable);
    *(void **)(childPlayable + 0x30) = childConnObj;

    Conn16 parentSlots[2];
    memset(parentSlots, 0, sizeof parentSlots);
    parentSlots[0].p = childPlayable; /* used when isTransition == 1 (1^1 = 0) */
    parentSlots[1].p = childPlayable; /* used when isTransition == 0 (0^1 = 1) */
    uint8_t parentConnObj[0x40]; memset(parentConnObj, 0, sizeof parentConnObj);
    *(void **)(parentConnObj + 0x20) = parentSlots;
    uint8_t parentPlayable[0x40]; memset(parentPlayable, 0, sizeof parentPlayable);
    *(void **)(parentPlayable + 0x30) = parentConnObj;
    void *layerArr[4] = { parentPlayable, parentPlayable, parentPlayable, parentPlayable };
    void *layerArrPtr = layerArr;
    uint8_t evalCtx[0x20]; memset(evalCtx, 0, sizeof evalCtx);
    *(void **)(evalCtx + 0x10) = &layerArrPtr;
    uint8_t smMemAc[0x80]; memset(smMemAc, 0, sizeof smMemAc);

    int hasAvx2 = cpu_has_avx2();

    /* Edge case A: isTransition==1 && smMem+0x78!=0 -> returns 1 immediately */
    smMemAc[0x78] = 1u;
    *(uint64_t *)(childConnObj + 0x30) = 0;
    if (run_ac_sse2(evalCtx, smMemAc, 0, 1) != 1u) { fprintf(stderr, "FAIL AC trans early 1 (SSE2)\n"); return 1; }
    if (hasAvx2 && run_ac_avx2(evalCtx, smMemAc, 0, 1) != 1u) { fprintf(stderr, "FAIL AC trans early 1 (AVX2)\n"); return 1; }
    smMemAc[0x78] = 0u;

    /* Edge case B: NULL childPlayable -> returns 0 */
    parentSlots[1].p = NULL;
    if (run_ac_sse2(evalCtx, smMemAc, 0, 0) != 0u) { fprintf(stderr, "FAIL AC null child (SSE2)\n"); return 1; }
    if (hasAvx2 && run_ac_avx2(evalCtx, smMemAc, 0, 0) != 0u) { fprintf(stderr, "FAIL AC null child (AVX2)\n"); return 1; }
    parentSlots[1].p = childPlayable;

    /* Edge case C: Explicit edge float values (+0.0f, -0.0f, NaN, -NaN, sNaN, subnormal, Inf, -Inf) */
    uint32_t specialBits[17] = {
        0x00000000u, /* +0.0f -> 0 */
        0x80000000u, /* -0.0f -> 0 */
        0x7FC00000u, /* +qNaN -> 1 */
        0xFFC00001u, /* -qNaN -> 1 */
        0x7F800001u, /* +sNaN -> 1 */
        0x00000001u, /* +min subnormal -> 1 */
        0x80000001u, /* -min subnormal -> 1 */
        0x3F800000u, /* +1.0f -> 1 */
        0xBF800000u, /* -1.0f -> 1 */
        0x7F800000u, /* +Inf -> 1 */
        0xFF800000u, /* -Inf -> 1 */
        0x00000000u, /* +0.0f -> 0 */
        0x80000000u, /* -0.0f -> 0 */
        0x7FC12345u, /* qNaN -> 1 */
        0x00000000u, /* +0.0f -> 0 */
        0x3E800000u, /* 0.25f -> 1 */
        0x80000000u, /* -0.0f -> 0 */
    };
    float specialW[17];
    for (int i = 0; i < 17; i++) {
        specialW[i] = u32f(specialBits[i]);
        conns[i].w = specialW[i];
    }
    for (uint32_t len = 0; len <= 17; len++) {
        *(uint64_t *)(childConnObj + 0x30) = len;
        uint32_t want = scalar_oracle_active_children(specialW, len);
        uint32_t gotS = run_ac_sse2(evalCtx, smMemAc, 0, 0);
        if (gotS != want) { fprintf(stderr, "FAIL AC special len=%u SSE2=%u want=%u\n", len, gotS, want); return 1; }
        if (hasAvx2) {
            uint32_t gotA = run_ac_avx2(evalCtx, smMemAc, 0, 0);
            if (gotA != want) { fprintf(stderr, "FAIL AC special len=%u AVX2=%u want=%u\n", len, gotA, want); return 1; }
        }
    }

    /* Edge case D: 1,000 randomized fuzz arrays (lengths 0..128) */
    uint32_t rng = 0x12345678u;
    float fuzzW[128];
    for (int t = 0; t < 1000; t++) {
        rng = rng * 1664525u + 1013904223u;
        uint32_t len = rng % 129u;
        for (uint32_t i = 0; i < len; i++) {
            rng = rng * 1664525u + 1013904223u;
            uint32_t kind = rng & 7u;
            uint32_t bits;
            if (kind < 3u) bits = 0x00000000u;
            else if (kind == 3u) bits = 0x80000000u;
            else if (kind == 4u) bits = 0x7FC00000u | (rng & 0x3FFFFFu);
            else bits = rng;
            fuzzW[i] = u32f(bits);
            conns[i].w = fuzzW[i];
        }
        *(uint64_t *)(childConnObj + 0x30) = len;
        uint32_t want = scalar_oracle_active_children(fuzzW, len);
        uint32_t gotS = run_ac_sse2(evalCtx, smMemAc, 2, (uint8_t)(t & 1));
        if (gotS != want) { fprintf(stderr, "FAIL AC fuzz t=%d len=%u SSE2=%u want=%u\n", t, len, gotS, want); return 1; }
        if (hasAvx2) {
            uint32_t gotA = run_ac_avx2(evalCtx, smMemAc, 2, (uint8_t)(t & 1));
            if (gotA != want) { fprintf(stderr, "FAIL AC fuzz t=%d len=%u AVX2=%u want=%u\n", t, len, gotA, want); return 1; }
        }
    }

    printf("ALL unity_animator_behaviours native execution tests passed (FireBehaviours skip/cache/order/targetLayer/UAF/heap>8 + GetActiveChildCount SSE2%s 1,000-array NaN fuzz)!\n",
           hasAvx2 ? "+AVX2" : "");
    return 0;
}
EOF

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off -I"$TMPDIR_WORK" \
    "$TMPDIR_WORK/test_ab.c" "$TMPDIR_WORK/botkernels.o" -o "$TMPDIR_WORK/test_ab.exe"
"$TMPDIR_WORK/test_ab.exe"
