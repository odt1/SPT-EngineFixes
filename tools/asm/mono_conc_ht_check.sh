#!/usr/bin/env bash
# Verification harness for MonoRuntimePatches.FastMonoHashtableLookup (Wave A7):
# 1. mono_conc_ht.s assembles with 0 relocations to exact 29B entry + 312B L1 cave +
#    144B L2 cache cave + 16B read_mono_tls helper, with all 64-bit slots 8B-aligned.
# 2. MonoRuntimePatches.cs arrays and slot offsets match live mono-2.0-bdwgc.dll
#    (0x8AAF0 29B, 0x2943B9 5B, 0x195F10, 0x7A210, 0x75658C, 0x750D30) and assembled bytes.
# 3. CFG-safety audit proves 0 calls and 0 interior jump targets inside [0x8AAF0, 0x8AB0D)
#    and exact 5B call boundary at 0x2943B9..0x2943BE.
# 4. Native C + ASM behavioral test exercises:
#    - read_mono_tls against live gs:[0x58][_tls_index].
#    - Layer 1 (conc_ht_cave): exact hash parity with mono_aligned_addr_hash + mix_hash,
#      first-probe hits, linear-probe collisions, tombstones (-1), wraparound, misses,
#      concurrent table rehash retry, hp[0] zeroed on every exit, and ALL 4 slow-path
#      fallbacks (equal_func!=NULL, custom hash_func, tls_idx<0, hazard_table==NULL)
#      verifying exact stock 29B prologue stack frame & registers at 0x8AB0D!
#    - Layer 2 (ri_cache_cave): MainThread cold miss -> fill -> warm hit (zero lookup call),
#      NULL miss (not cached), direct-mapped eviction, non-MainThread tail-jump, non-root
#      domain tail-jump, dynamic method (+0x20 & 0x200) tail-jump, and main_tls==0 kill-switch.
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/mono_conc_ht.s" -o "$TMPDIR_WORK/mch.o"
relocs=$(objdump -r "$TMPDIR_WORK/mch.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: mono_conc_ht.s produced relocations"; objdump -r "$TMPDIR_WORK/mch.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/mch.o" "$TMPDIR_WORK/mch.bin"
nm -n "$TMPDIR_WORK/mch.o" > "$TMPDIR_WORK/mch.syms"

"$PY" - "$DIR/../../Client/NativePatches/MonoRuntimePatches.cs" "$DLL" "$TMPDIR_WORK/mch.bin" "$TMPDIR_WORK/mch.syms" "$TMPDIR_WORK" <<'PY'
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

assert extract_const("ConcHtRva") == 0x8AAF0
assert extract_const("ConcHtSlowResumeRva") == 0x8AB0D
assert extract_const("AlignedAddrHashRva") == 0x195F10
assert extract_const("MonoTlsIndexRva") == 0x75658C
assert extract_const("MonoHazardTableRva") == 0x750D30
assert extract_const("RuntimeInvokeCallRva") == 0x2943B9

syms = {}
for ln in open(syms_path, encoding="utf-8"):
    p = ln.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

raw = open(bin_path, "rb").read()
entry = raw[syms["conc_ht_entry"]:syms["conc_ht_entry_end"]]
l1    = raw[syms["conc_ht_cave"]:syms["conc_ht_cave_end"]]
l2    = raw[syms["ri_cache_cave"]:syms["ri_cache_cave_end"]]
rtls  = raw[syms["read_mono_tls"]:syms["read_mono_tls_end"]]

assert len(entry) == 29
assert len(l1) == 312
assert len(l2) == 144
assert len(rtls) == 16

entry_slot = syms["conc_ht_entry_cave_slot"] - syms["conc_ht_entry"]
assert entry_slot == extract_const("ConcHtEntryCaveSlot") == 0x08

l1_base = syms["conc_ht_cave"]
l1_slots = (
    syms["conc_ht_slot_aligned_hash"] - l1_base,
    syms["conc_ht_slot_tls_index_ptr"] - l1_base,
    syms["conc_ht_slot_hazard_table_ptr"] - l1_base,
    syms["conc_ht_slot_slow_resume"] - l1_base,
)
assert l1_slots == (0x118, 0x120, 0x128, 0x130) and all(x % 8 == 0 for x in l1_slots)
m_slots = re.search(r'ConcHtCaveSlots\s*=\s*\{(.*?)\}\s*;', src, re.S)
assert m_slots, "missing ConcHtCaveSlots"
cs_l1_slots = tuple(int(x, 16) for x in re.findall(r'\(\s*0x([0-9A-Fa-f]+)\s*,', m_slots.group(1)))
assert cs_l1_slots == l1_slots, f"ConcHtCaveSlots {cs_l1_slots} != {l1_slots}"

l2_base = syms["ri_cache_cave"]
l2_data_slot   = syms["ri_cache_slot_data"] - l2_base
l2_lookup_slot = syms["ri_cache_slot_lookup"] - l2_base
assert l2_data_slot == extract_const("RiCacheDataSlot") == 0x80
assert l2_lookup_slot == extract_const("RiCacheLookupSlot") == 0x88

assert extract_array("ConcHtEntry") == entry
assert extract_array("ConcHtCave") == l1
assert extract_array("RiCacheCave") == l2
assert extract_array("ReadMonoTlsRoutine") == rtls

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

assert read_rva(0x8AAF0, 29) == extract_array("ConcHtOriginal"), "ConcHtOriginal mismatch vs mono-2.0-bdwgc.dll"
assert read_rva(0x8AB0D, 4) == bytes([0x41, 0xFF, 0x56, 0x08]), "0x8AB0D slow resume (call [r14+8]) mismatch"
assert read_rva(0x195F10, 10) == bytes([0xC1, 0xE9, 0x03, 0x69, 0xC1, 0xB1, 0x79, 0x37, 0x9E, 0xC3]), "mono_aligned_addr_hash mismatch"
assert read_rva(0x2943B9, 5) == extract_array("RiCacheCallOriginal") == bytes([0xE8, 0x32, 0x67, 0xDF, 0xFF]), "0x2943B9 call mismatch"

# Verify StoreLoad Fence #1 (`lock or dword ptr [rsp + 0x10], 0` = F0 83 4C 24 10 00) is strictly present
# and the old `[rsp]` return-address fence (F0 83 0C 24 00) is absent from L1 cave!
assert b"\xF0\x83\x4C\x24\x10\x00" in l1, "CRITICAL: StoreLoad Fence #1 ([rsp+0x10]) missing from ConcHtCave!"
assert b"\xF0\x83\x0C\x24\x00" not in l1, "FAIL: old [rsp] StoreLoad fence still present in ConcHtCave!"

# CFG audit on mono_conc_hashtable_lookup (0x8AAF0..0x8AC58)
fn_bin = os.path.join(tmpdir, "lookup.bin")
open(fn_bin, "wb").write(read_rva(0x8AAF0, 360))
dis = subprocess.check_output(["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", "--adjust-vma=0x8AAF0", fn_bin], text=True)
insns = []
for ln in dis.splitlines():
    m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)(?:\s+(.*))?$', ln)
    if m:
        insns.append((int(m.group(1), 16), m.group(2), m.group(3) or ""))
addrs = {a for a, _, _ in insns}
assert 0x8AAF0 in addrs and 0x8AB0D in addrs
for a, mnem, ops in insns:
    if 0x8AAF0 <= a < 0x8AB0D:
        assert mnem != "call", f"call inside [0x8AAF0, 0x8AB0D) at {hex(a)}"
    if mnem.startswith("j") or mnem == "call":
        tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
        if tm:
            tgt = int(tm.group(1), 16)
            assert not (0x8AAF0 < tgt < 0x8AB0D), f"branch {hex(a)} -> interior {hex(tgt)}"

with open(os.path.join(tmpdir, "bytes.h"), "w", encoding="utf-8") as f:
    f.write("static const unsigned char conc_entry_code[29] = {" + ",".join(f"0x{x:02X}" for x in entry) + "};\n")
    f.write("static const unsigned char conc_l1_code[312] = {" + ",".join(f"0x{x:02X}" for x in l1) + "};\n")
    f.write("static const unsigned char ri_l2_code[144] = {" + ",".join(f"0x{x:02X}" for x in l2) + "};\n")
    f.write("static const unsigned char read_tls_code[16] = {" + ",".join(f"0x{x:02X}" for x in rtls) + "};\n")

print("bytes + cfg-safety OK: ConcHtEntry (29B @ 0x8AAF0, 0 calls), ConcHtCave (312B, StoreLoad #1 [rsp+0x10] kept), RiCacheCave (144B @ 0x2943B9), ReadMonoTls (16B)")
PY

cat > "$TMPDIR_WORK/harness.S" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl call_l1_checked
    .globl call_l2_checked
    .globl fake_slow_resume

# void *call_l1_checked(void *fn /*rcx*/, void *ht /*rdx*/, void *key /*r8*/, int *clobbered /*r9*/)
call_l1_checked:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub  rsp, 0x38          # 8*8 + 8 + 0x38 = 128B -> rsp % 16 == 0, 32B shadow space at [rsp..rsp+0x1F]
    mov  qword ptr [rsp + 0x20], r9
    mov  qword ptr [rsp + 0x28], rsp
    mov  rax, rcx
    mov  rcx, rdx
    mov  rdx, r8
    mov  rbx, 0x1111222233334444
    mov  rbp, 0x2222333344445555
    mov  rsi, 0x3333444455556666
    mov  rdi, 0x4444555566667777
    mov  r12, 0x5555666677778888
    mov  r13, 0x6666777788889999
    mov  r14, 0x777788889999AAAA
    mov  r15, 0x88889999AAAABBBB
    call rax
    xor  r10d, r10d
    cmp  rsp, qword ptr [rsp + 0x28]; jne .L1c
    mov  rcx, 0x1111222233334444; cmp rbx, rcx; jne .L1c
    mov  rcx, 0x2222333344445555; cmp rbp, rcx; jne .L1c
    mov  rcx, 0x3333444455556666; cmp rsi, rcx; jne .L1c
    mov  rcx, 0x4444555566667777; cmp rdi, rcx; jne .L1c
    mov  rcx, 0x5555666677778888; cmp r12, rcx; jne .L1c
    mov  rcx, 0x6666777788889999; cmp r13, rcx; jne .L1c
    mov  rcx, 0x777788889999AAAA; cmp r14, rcx; jne .L1c
    mov  rcx, 0x88889999AAAABBBB; cmp r15, rcx; jne .L1c
    jmp  .L1done
.L1c:
    mov  r10d, 1
.L1done:
    mov  r11, qword ptr [rsp + 0x20]
    mov  dword ptr [r11], r10d
    add  rsp, 0x38
    pop  r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

# void *call_l2_checked(void *fn /*rcx*/, void *ht /*rdx*/, void *method /*r8*/,
#                       void *tls_rbx /*r9*/, int *clobbered /*[rsp+0x28]*/)
call_l2_checked:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub  rsp, 0x38
    mov  r10, qword ptr [rsp + 0x38 + 0x40 + 0x28]
    mov  qword ptr [rsp + 0x20], r10
    mov  qword ptr [rsp + 0x28], rsp
    mov  qword ptr [rsp + 0x30], r9
    mov  rax, rcx
    mov  rcx, rdx
    mov  rdx, r8
    mov  rbx, r9
    mov  rbp, 0x2222333344445555
    mov  rsi, 0x3333444455556666
    mov  rdi, 0x4444555566667777
    mov  r12, 0x5555666677778888
    mov  r13, 0x6666777788889999
    mov  r14, 0x777788889999AAAA
    mov  r15, 0x88889999AAAABBBB
    call rax
    xor  r10d, r10d
    cmp  rsp, qword ptr [rsp + 0x28]; jne .L2c
    cmp  rbx, qword ptr [rsp + 0x30]; jne .L2c
    mov  rcx, 0x2222333344445555; cmp rbp, rcx; jne .L2c
    mov  rcx, 0x3333444455556666; cmp rsi, rcx; jne .L2c
    mov  rcx, 0x4444555566667777; cmp rdi, rcx; jne .L2c
    mov  rcx, 0x5555666677778888; cmp r12, rcx; jne .L2c
    mov  rcx, 0x6666777788889999; cmp r13, rcx; jne .L2c
    mov  rcx, 0x777788889999AAAA; cmp r14, rcx; jne .L2c
    mov  rcx, 0x88889999AAAABBBB; cmp r15, rcx; jne .L2c
    jmp  .L2done
.L2c:
    mov  r10d, 1
.L2done:
    mov  r11, qword ptr [rsp + 0x20]
    mov  dword ptr [r11], r10d
    add  rsp, 0x38
    pop  r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

# fake_slow_resume: simulates mono_conc_hashtable_lookup @ 0x8AB0D (exact stock epilog unwind!)
# Records r14 (ht), r13 (key), rcx (key), increments g_slow_hits, returns 0x5100CAFE.
.extern g_slow_capture
fake_slow_resume:
    lea  rax, [rip + g_slow_capture]
    mov  qword ptr [rax + 0x00], r14
    mov  qword ptr [rax + 0x08], r13
    mov  qword ptr [rax + 0x10], rcx
    inc  qword ptr [rax + 0x18]
    # Exact stock epilogue of mono_conc_hashtable_lookup (0x8AC3C..0x8AC57):
    mov  rax, 0x5100CAFE
    mov  rbx, qword ptr [rsp + 0x68]
    add  rsp, 0x20
    pop  r15
    pop  r14
    pop  r13
    pop  r12
    pop  rdi
    pop  rsi
    pop  rbp
    ret
EOF

cat > "$TMPDIR_WORK/test_mch.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

extern void *call_l1_checked(void *fn, void *ht, void *key, int *clobbered);
extern void *call_l2_checked(void *fn, void *ht, void *method, void *tls_rbx, int *clobbered);
extern void fake_slow_resume(void);
extern uint32_t _tls_index;

/* Guarantee this executable's PE .tls block has >= 256 bytes so offset +0x24 is valid RW memory */
static __thread uint8_t g_tls_pad[256];

uint64_t g_slow_capture[4];

typedef struct { void *key; void *val; } Kvp;
typedef struct { int32_t table_size; int32_t pad; Kvp *kvs; } ConcTable;
typedef struct {
    ConcTable *volatile table;
    void *hash_func;
    void *equal_func;
} ConcHt;

typedef struct { void *hp[3]; } HazardSlot;

typedef struct {
    uint8_t pad[0x20];
    uint16_t flags;
    uint8_t pad2[0x1E];
} FakeMethod;

static uint32_t mono_mix_hash(void *key) {
    uint32_t h = ((uint32_t)(uintptr_t)key >> 3) * 0x9E3779B1u;
    int32_t a = (int32_t)(h * 0x349C9u) >> 16;
    uint32_t b = h * 0x1BD200u;
    return (uint32_t)a ^ b;
}

static void insert_key(ConcTable *t, void *key, void *val) {
    uint32_t mask = (uint32_t)(t->table_size - 1);
    uint32_t idx = mono_mix_hash(key) & mask;
    while (t->kvs[idx].key != NULL && t->kvs[idx].key != (void *)(intptr_t)-1)
        idx = (idx + 1) & mask;
    t->kvs[idx].val = val;
    t->kvs[idx].key = key;
}

typedef struct {
    ConcHt *ht;
    ConcTable *t1;
    ConcTable *t2;
    volatile LONG stop;
} RehashArgs;

static DWORD WINAPI rehash_swapper(LPVOID param) {
    RehashArgs *a = (RehashArgs *)param;
    int flip = 0;
    while (!InterlockedCompareExchange(&a->stop, 0, 0)) {
        InterlockedExchangePointer((PVOID volatile *)&a->ht->table, flip ? a->t2 : a->t1);
        flip ^= 1;
    }
    return 0;
}

/* Mock lookup for Layer 2 tests */
static int g_l2_lookup_calls = 0;
static void *g_l2_next_val = NULL;
static void * __attribute__((ms_abi)) fake_l2_lookup(void *ht, void *method) {
    (void)ht; (void)method;
    g_l2_lookup_calls++;
    return g_l2_next_val;
}

int main(void) {
    g_tls_pad[0] = 1; /* keep TLS symbol alive */

    uint8_t *exec = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    uint8_t *ri_data = (uint8_t *)VirtualAlloc(NULL, 36864, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!exec || !ri_data) return 1;

    uint8_t *p_entry = exec + 0x000;
    uint8_t *p_l1    = exec + 0x100;
    uint8_t *p_l2    = exec + 0x300;
    uint8_t *p_rtls  = exec + 0x400;

    memcpy(p_entry, conc_entry_code, sizeof conc_entry_code);
    memcpy(p_l1, conc_l1_code, sizeof conc_l1_code);
    memcpy(p_l2, ri_l2_code, sizeof ri_l2_code);
    memcpy(p_rtls, read_tls_code, sizeof read_tls_code);

    void *fake_aligned_hash = (void *)0x180195F10ULL;
    HazardSlot hazard_arr[8];
    memset(hazard_arr, 0, sizeof hazard_arr);
    HazardSlot *g_hazard_table = hazard_arr;

    uint64_t v;
    v = (uint64_t)(uintptr_t)p_l1;              memcpy(p_entry + 0x08, &v, 8);
    v = (uint64_t)(uintptr_t)fake_aligned_hash; memcpy(p_l1 + 0x118, &v, 8);
    v = (uint64_t)(uintptr_t)&_tls_index;       memcpy(p_l1 + 0x120, &v, 8);
    v = (uint64_t)(uintptr_t)&g_hazard_table;   memcpy(p_l1 + 0x128, &v, 8);
    v = (uint64_t)(uintptr_t)&fake_slow_resume; memcpy(p_l1 + 0x130, &v, 8);

    v = (uint64_t)(uintptr_t)ri_data;           memcpy(p_l2 + 0x80, &v, 8);
    v = (uint64_t)(uintptr_t)&fake_l2_lookup;   memcpy(p_l2 + 0x88, &v, 8);

    DWORD oldp;
    VirtualProtect(exec, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), exec, 4096);

    /* 1. Test read_mono_tls */
    typedef void *(__attribute__((ms_abi)) *ReadTlsFn)(uint32_t *);
    void *tls_block = ((ReadTlsFn)p_rtls)(&_tls_index);
    if (!tls_block) { fprintf(stderr, "FAIL: read_mono_tls returned NULL\n"); return 1; }

    /* Save & set tls+0x24 = hazard slot index 3 */
    int32_t saved_idx = *(int32_t *)((uint8_t *)tls_block + 0x24);
    *(int32_t *)((uint8_t *)tls_block + 0x24) = 3;

    /* 2. Build mock concurrent hashtable (64 slots) with hits, collisions, tombstones, wraparound */
    Kvp kvs[64];
    memset(kvs, 0, sizeof kvs);
    ConcTable tbl = { 64, 0, kvs };
    ConcHt ht = { &tbl, fake_aligned_hash, NULL };

    void *k1 = (void *)0x0000012345678900ULL, *v1 = (void *)0xAAA1ULL;
    void *k2 = (void *)0x0000012345678910ULL, *v2 = (void *)0xAAA2ULL;
    void *k3 = (void *)0x0000012345678920ULL, *v3 = (void *)0xAAA3ULL;
    void *k_miss = (void *)0x00000123456789F0ULL;

    /* Put a tombstone at k1's exact home slot AND wraparound at slot 63! */
    uint32_t h1 = mono_mix_hash(k1) & 63u;
    kvs[h1].key = (void *)(intptr_t)-1;
    kvs[(h1 + 1) & 63u].key = (void *)0xDEADBEEF00ULL;
    kvs[(h1 + 1) & 63u].val = (void *)0x9999ULL;
    insert_key(&tbl, k1, v1);
    insert_key(&tbl, k2, v2);
    insert_key(&tbl, k3, v3);

    /* Force wraparound case: put a key at slot 63 -> slot 0 */
    void *k_wrap = NULL;
    for (uintptr_t p = 0x10000000ULL; p < 0x10010000ULL; p += 16) {
        if ((mono_mix_hash((void *)p) & 63u) == 63u) { k_wrap = (void *)p; break; }
    }
    if (!k_wrap) { fprintf(stderr, "FAIL: could not find wrap key\n"); return 1; }
    kvs[63].key = (void *)(intptr_t)-1;
    void *v_wrap = (void *)0xBEEFULL;
    insert_key(&tbl, k_wrap, v_wrap);

    int clob = 0;
    void *r;
    r = call_l1_checked(p_entry, &ht, k1, &clob);
    if (clob || r != v1 || hazard_arr[3].hp[0] != NULL) { fprintf(stderr, "FAIL L1 k1: r=%p clob=%d hp=%p\n", r, clob, hazard_arr[3].hp[0]); return 1; }
    r = call_l1_checked(p_entry, &ht, k2, &clob);
    if (clob || r != v2 || hazard_arr[3].hp[0] != NULL) { fprintf(stderr, "FAIL L1 k2\n"); return 1; }
    r = call_l1_checked(p_entry, &ht, k3, &clob);
    if (clob || r != v3 || hazard_arr[3].hp[0] != NULL) { fprintf(stderr, "FAIL L1 k3\n"); return 1; }
    r = call_l1_checked(p_entry, &ht, k_wrap, &clob);
    if (clob || r != v_wrap || hazard_arr[3].hp[0] != NULL) { fprintf(stderr, "FAIL L1 wrap\n"); return 1; }
    r = call_l1_checked(p_entry, &ht, k_miss, &clob);
    if (clob || r != NULL || hazard_arr[3].hp[0] != NULL) { fprintf(stderr, "FAIL L1 miss: r=%p\n", r); return 1; }
    if (g_slow_capture[3] != 0) { fprintf(stderr, "FAIL L1 unexpected slow hit\n"); return 1; }

    /* 2b. Concurrent rehash stress test: swaps ht.table between 64-slot and 128-slot tables */
    Kvp kvs2[128];
    memset(kvs2, 0, sizeof kvs2);
    ConcTable tbl2 = { 128, 0, kvs2 };
    insert_key(&tbl2, k1, v1);
    insert_key(&tbl2, k2, v2);
    insert_key(&tbl2, k3, v3);
    insert_key(&tbl2, k_wrap, v_wrap);
    RehashArgs ra = { &ht, &tbl, &tbl2, 0 };
    HANDLE rth = CreateThread(NULL, 0, rehash_swapper, &ra, 0, NULL);
    if (!rth) return 1;
    for (int iter = 0; iter < 50000; iter++) {
        void *rk = (iter & 1) ? k1 : k_miss;
        void *want = (iter & 1) ? v1 : NULL;
        r = call_l1_checked(p_entry, &ht, rk, &clob);
        if (clob || r != want || hazard_arr[3].hp[0] != NULL) {
            InterlockedExchange(&ra.stop, 1);
            WaitForSingleObject(rth, INFINITE);
            CloseHandle(rth);
            fprintf(stderr, "FAIL L1 concurrent rehash iter=%d: r=%p want=%p clob=%d\n", iter, r, want, clob);
            return 1;
        }
    }
    InterlockedExchange(&ra.stop, 1);
    WaitForSingleObject(rth, INFINITE);
    CloseHandle(rth);
    ht.table = &tbl;

    /* 3. Layer 1 slow-path fallbacks: equal_func!=NULL, custom hash_func, tls_idx<0, hazard_table==NULL */
    ht.equal_func = (void *)0x1234ULL;
    r = call_l1_checked(p_entry, &ht, k1, &clob);
    if (clob || r != (void *)0x5100CAFEULL || g_slow_capture[0] != (uintptr_t)&ht || g_slow_capture[1] != (uintptr_t)k1 || g_slow_capture[2] != (uintptr_t)k1 || g_slow_capture[3] != 1) {
        fprintf(stderr, "FAIL L1 slow equal_func\n"); return 1;
    }
    ht.equal_func = NULL;

    ht.hash_func = (void *)0x5678ULL;
    r = call_l1_checked(p_entry, &ht, k2, &clob);
    if (clob || r != (void *)0x5100CAFEULL || g_slow_capture[3] != 2) { fprintf(stderr, "FAIL L1 slow hash_func\n"); return 1; }
    ht.hash_func = fake_aligned_hash;

    *(int32_t *)((uint8_t *)tls_block + 0x24) = -1;
    r = call_l1_checked(p_entry, &ht, k3, &clob);
    if (clob || r != (void *)0x5100CAFEULL || g_slow_capture[3] != 3) { fprintf(stderr, "FAIL L1 slow tls_idx<0\n"); return 1; }
    *(int32_t *)((uint8_t *)tls_block + 0x24) = 3;

    g_hazard_table = NULL;
    r = call_l1_checked(p_entry, &ht, k3, &clob);
    if (clob || r != (void *)0x5100CAFEULL || g_slow_capture[3] != 4) { fprintf(stderr, "FAIL L1 slow hazard_table==NULL\n"); return 1; }
    g_hazard_table = hazard_arr;

    /* Restore TLS slot before moving to Layer 2 */
    *(int32_t *)((uint8_t *)tls_block + 0x24) = saved_idx;

    /* 4. Layer 2 (ri_cache_cave) tests */
    void *main_tls = (void *)0x0000010000004321ULL;
    void *other_tls = (void *)0x0000010000009999ULL;
    void *root_ht = (void *)0x0000020000001111ULL;
    void *other_ht = (void *)0x0000020000002222ULL;
    *(uint64_t *)(ri_data + 0x8000) = (uint64_t)(uintptr_t)main_tls;
    *(uint64_t *)(ri_data + 0x8008) = (uint64_t)(uintptr_t)root_ht;

    FakeMethod m1, m2, m_dyn;
    memset(&m1, 0, sizeof m1);
    memset(&m2, 0, sizeof m2);
    memset(&m_dyn, 0, sizeof m_dyn);
    m_dyn.flags = 0x0200; /* method->dynamic */

    /* 4a. Cold miss on MainThread -> calls lookup (1), populates cache */
    g_l2_lookup_calls = 0; g_l2_next_val = (void *)0x7001ULL;
    r = call_l2_checked(p_l2, root_ht, &m1, main_tls, &clob);
    if (clob || r != (void *)0x7001ULL || g_l2_lookup_calls != 1) { fprintf(stderr, "FAIL L2 cold miss\n"); return 1; }

    /* 4b. Warm hit on MainThread -> returns cached 0x7001 WITHOUT calling lookup */
    g_l2_next_val = (void *)0xDEADULL;
    r = call_l2_checked(p_l2, root_ht, &m1, main_tls, &clob);
    if (clob || r != (void *)0x7001ULL || g_l2_lookup_calls != 1) { fprintf(stderr, "FAIL L2 warm hit: r=%p calls=%d\n", r, g_l2_lookup_calls); return 1; }

    /* 4c. NULL miss (uncompiled method) -> MUST NOT cache NULL */
    g_l2_next_val = NULL;
    r = call_l2_checked(p_l2, root_ht, &m2, main_tls, &clob);
    if (clob || r != NULL || g_l2_lookup_calls != 2) { fprintf(stderr, "FAIL L2 NULL miss\n"); return 1; }
    g_l2_next_val = (void *)0x7002ULL;
    r = call_l2_checked(p_l2, root_ht, &m2, main_tls, &clob);
    if (clob || r != (void *)0x7002ULL || g_l2_lookup_calls != 3) { fprintf(stderr, "FAIL L2 post-NULL fill\n"); return 1; }
    r = call_l2_checked(p_l2, root_ht, &m2, main_tls, &clob);
    if (clob || r != (void *)0x7002ULL || g_l2_lookup_calls != 3) { fprintf(stderr, "FAIL L2 m2 warm hit\n"); return 1; }

    /* 4d. Non-MainThread -> tail-jumps to lookup without reading/polluting cache */
    g_l2_next_val = (void *)0x8001ULL;
    r = call_l2_checked(p_l2, root_ht, &m1, other_tls, &clob);
    if (clob || r != (void *)0x8001ULL || g_l2_lookup_calls != 4) { fprintf(stderr, "FAIL L2 non-main\n"); return 1; }

    /* 4e. Non-root domain -> tail-jumps to lookup */
    g_l2_next_val = (void *)0x8002ULL;
    r = call_l2_checked(p_l2, other_ht, &m1, main_tls, &clob);
    if (clob || r != (void *)0x8002ULL || g_l2_lookup_calls != 5) { fprintf(stderr, "FAIL L2 non-root\n"); return 1; }

    /* 4f. Dynamic method (flags & 0x200) -> NEVER cached */
    g_l2_next_val = (void *)0x8003ULL;
    r = call_l2_checked(p_l2, root_ht, &m_dyn, main_tls, &clob);
    if (clob || r != (void *)0x8003ULL || g_l2_lookup_calls != 6) { fprintf(stderr, "FAIL L2 dynamic 1\n"); return 1; }
    r = call_l2_checked(p_l2, root_ht, &m_dyn, main_tls, &clob);
    if (clob || r != (void *)0x8003ULL || g_l2_lookup_calls != 7) { fprintf(stderr, "FAIL L2 dynamic 2 (was cached!)\n"); return 1; }

    /* 4g. m1 is STILL cached untouched! */
    r = call_l2_checked(p_l2, root_ht, &m1, main_tls, &clob);
    if (clob || r != (void *)0x7001ULL || g_l2_lookup_calls != 7) { fprintf(stderr, "FAIL L2 m1 corrupted\n"); return 1; }

    /* 4g2. Direct-mapped collision eviction: two distinct FakeMethods hashing to same 11-bit slot */
    FakeMethod *pool = (FakeMethod *)calloc(16384, sizeof(FakeMethod));
    if (!pool) return 1;
    uint32_t m1_slot = ((((uint32_t)(uintptr_t)&m1 >> 4) * 0x9E3779B1u) >> 21);
    FakeMethod *m_collide = NULL;
    for (int i = 0; i < 16384; i++) {
        uint32_t s = ((((uint32_t)(uintptr_t)&pool[i] >> 4) * 0x9E3779B1u) >> 21);
        if (s == m1_slot && &pool[i] != &m1) { m_collide = &pool[i]; break; }
    }
    if (!m_collide) { fprintf(stderr, "FAIL L2 could not find colliding slot\n"); return 1; }
    g_l2_next_val = (void *)0x7099ULL;
    r = call_l2_checked(p_l2, root_ht, m_collide, main_tls, &clob);
    if (clob || r != (void *)0x7099ULL || g_l2_lookup_calls != 8) { fprintf(stderr, "FAIL L2 collide miss\n"); return 1; }
    r = call_l2_checked(p_l2, root_ht, m_collide, main_tls, &clob);
    if (clob || r != (void *)0x7099ULL || g_l2_lookup_calls != 8) { fprintf(stderr, "FAIL L2 collide warm hit\n"); return 1; }
    g_l2_next_val = (void *)0x7001ULL;
    r = call_l2_checked(p_l2, root_ht, &m1, main_tls, &clob);
    if (clob || r != (void *)0x7001ULL || g_l2_lookup_calls != 9) { fprintf(stderr, "FAIL L2 evicted m1 refill\n"); return 1; }
    free(pool);

    /* 4h. Disable gate (main_tls = 0) -> bypasses cache immediately */
    *(uint64_t *)(ri_data + 0x8000) = 0;
    g_l2_next_val = (void *)0x9001ULL;
    r = call_l2_checked(p_l2, root_ht, &m1, main_tls, &clob);
    if (clob || r != (void *)0x9001ULL || g_l2_lookup_calls != 10) { fprintf(stderr, "FAIL L2 disable gate\n"); return 1; }

    printf("ALL mono_conc_ht native execution tests passed (read_mono_tls + L1 fast/collisions/tombstones/wrap/50k-rehash/4-slow + L2 cache/eviction/gates)!\n");
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -Werror -I"$TMPDIR_WORK" "$TMPDIR_WORK/test_mch.c" "$TMPDIR_WORK/harness.S" -o "$TMPDIR_WORK/test_mch.exe"
"$TMPDIR_WORK/test_mch.exe"
