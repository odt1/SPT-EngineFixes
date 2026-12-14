#!/usr/bin/env bash
# Verification harness for Wave 4C (Settings.FastUnityStackAllocator):
#   - 7 zero-cave inline patches + 2 tiny caves in StackAllocator<0> / TLSAllocator<0>
#   - Proves exact byte parity with UnityPlayer.dll & UnityBotKernelPatches.cs
#   - Proves ZERO call instructions inside any patched span and ALL call return addresses untouched
#   - Executes ALL 6 assembled x86-64 machine-code routines directly in RX memory with full ABI & edge-case tests
# usage: unity_stack_alloc_check.sh [path to UnityPlayer.dll]
set -euo pipefail

if [[ -d "/c/msys64/ucrt64/bin" ]]; then
    export PATH="/c/msys64/ucrt64/bin:$PATH"
fi

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_stack_alloc.s" -o "$TMPDIR_WORK/sa.o"
relocs=$(objdump -r "$TMPDIR_WORK/sa.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: unity_stack_alloc.s produced relocations"; objdump -r "$TMPDIR_WORK/sa.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/sa.o" "$TMPDIR_WORK/sa.bin"
nm -n "$TMPDIR_WORK/sa.o" > "$TMPDIR_WORK/sa.syms"

"$PY" - "$DIR/../../Client/NativePatches/UnityBotKernelPatches.cs" "$DLL" "$TMPDIR_WORK/sa.bin" "$TMPDIR_WORK/sa.syms" "$TMPDIR_WORK" <<'PY'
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

# Verify all 9 patch sites against UnityPlayer.dll and UnityBotKernelPatches.cs
inline_sites = [
    ("StackAllocGetPtrSize",      0x36128A, 9,  "StackAllocGetPtrSizeOriginal",       "StackGetPtrSizeInlineReplacement",      "stack_alloc_getptrsize_inline"),
    ("StackAllocNoLock",          0x3612AB, 76, "StackAllocNoLockOriginal",           "StackAllocNoLockReplacement",           "stack_alloc_nolock_inline"),
    ("StackTryDeallocLifoNoLock", 0x3615C2, 34, "StackTryDeallocLifoNoLockOriginal",  "StackTryDeallocLifoNoLockReplacement",  "stack_trydealloc_lifo_nolock_inline"),
    ("StackTryDeallocOooNoLock",  0x361643, 25, "StackTryDeallocOooNoLockOriginal",   "StackTryDeallocOooNoLockReplacement",   "stack_trydealloc_ooo_nolock_inline"),
    ("TlsTryDeallocGetPtrSize",   0x361DF6, 9,  "TlsTryDeallocGetPtrSizeOriginal",    "StackGetPtrSizeInlineReplacement",      "stack_alloc_getptrsize_inline"),
    ("TlsTryDeallocLifoNoLock",   0x361E17, 34, "StackTryDeallocLifoNoLockOriginal",  "StackTryDeallocLifoNoLockReplacement",  "stack_trydealloc_lifo_nolock_inline"),
    ("TlsTryDeallocOooNoLock",    0x361E98, 25, "StackTryDeallocOooNoLockOriginal",   "StackTryDeallocOooNoLockReplacement",   "stack_trydealloc_ooo_nolock_inline"),
]
cave_sites = [
    ("StackTryDeallocGetPtrSize", 0x3615A4, 6,  "StackTryDeallocGetPtrSizeOriginal",  "StackTryDeallocGetPtrSizeRoutine",      "stack_trydealloc_getptrsize_cave"),
    ("StackGetOverheadSize",      0x3616C0, 5,  "StackGetOverheadSizeOriginal",       "StackGetOverheadSizeRoutine",           "stack_get_overhead_cave"),
]

assert extract_const("StackTryDeallocGetPtrSizeBackRva") == 0x3615AD
td_slot = syms["trydealloc_back_slot"] - syms["stack_trydealloc_getptrsize_cave"]
assert td_slot % 8 == 0 and extract_const("StackTryDeallocGetPtrSizeBackSlot") == td_slot

# Verify untouched calls & return addresses in live UnityPlayer.dll
assert read_rva(0x361293, 3) == bytes([0xFF, 0x50, 0x30]), "0x361293 call [rax+0x30] mismatch"
assert read_rva(0x3615AA, 3) == bytes([0xFF, 0x50, 0x30]), "0x3615AA call [rax+0x30] mismatch"
assert read_rva(0x361DFF, 3) == bytes([0xFF, 0x50, 0x30]), "0x361DFF call [rax+0x30] mismatch"
assert read_rva(0x3616B0, 7) == bytes([0x8B, 0x42, 0xF8, 0x48, 0xD1, 0xE8, 0xC3]), "StackAllocator<0>::GetPtrSize mismatch"

all_spans = []
for name, rva, ln, orig_name, repl_name, sym in inline_sites + cave_sites:
    assert extract_const(f"{name}Rva") == rva
    orig_cs = extract_array(orig_name)
    repl_cs = extract_array(repl_name)
    assert len(orig_cs) == ln
    assert read_rva(rva, ln) == orig_cs, f"{name} original mismatch vs UnityPlayer.dll at 0x{rva:X}"
    a, b = syms[sym], syms[sym + "_end"]
    asm_bs = raw[a:b]
    assert repl_cs == asm_bs, f"{name} replacement mismatch vs unity_stack_alloc.s"
    all_spans.append((name, rva, ln))

# Full CFG safety audit across all 4 functions
fn_cache = {}
for name, rva, ln in all_spans:
    fb, fe = pdata_range(rva)
    if fb not in fn_cache:
        fn_bin = os.path.join(tmpdir, f"fn_{fb:X}.bin")
        open(fn_bin, "wb").write(read_rva(fb, fe - fb))
        fdis = subprocess.check_output(["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", f"--adjust-vma=0x{fb:X}", fn_bin], text=True)
        insns = []
        for ln_txt in fdis.splitlines():
            m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)(?:\s+(.*))?$', ln_txt)
            if m:
                insns.append((int(m.group(1), 16), m.group(2), m.group(3) or ""))
        fn_cache[fb] = insns
    insns = fn_cache[fb]
    addrs = {addr for addr, _, _ in insns}
    lo, hi = rva, rva + ln
    assert lo in addrs and hi in addrs, f"{name}: boundary [{hex(lo)}, {hex(hi)}) not on instruction"
    for addr, mn, ops in insns:
        if lo <= addr < hi:
            assert mn != "call", f"{name}: call inside patched span at {hex(addr)}"
        if mn.startswith("j") or mn == "call":
            tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
            if tm:
                tgt = int(tm.group(1), 16)
                if not (lo <= addr < hi):
                    assert not (lo < tgt < hi), f"{name}: external branch {hex(addr)} enters interior at {hex(tgt)}"
                else:
                    assert lo <= tgt <= hi, f"{name}: internal branch {hex(addr)} escapes span to {hex(tgt)}"

# Verify ZERO LOCK prefixes (0xF0) exist in any replacement bytes!
h_lines = [f"#define TRYDEALLOC_BACK_SLOT 0x{td_slot:X}"]
for sym in [
    "stack_alloc_getptrsize_inline",
    "stack_alloc_nolock_inline",
    "stack_trydealloc_getptrsize_cave",
    "stack_trydealloc_lifo_nolock_inline",
    "stack_trydealloc_ooo_nolock_inline",
    "stack_get_overhead_cave",
]:
    a, b = syms[sym], syms[sym + "_end"]
    bs = raw[a:b]
    snip_bin = os.path.join(tmpdir, f"{sym}.bin")
    open(snip_bin, "wb").write(bs)
    sdis = subprocess.check_output(["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", snip_bin], text=True)
    assert "lock " not in sdis, f"FAIL: LOCK prefix found in {sym}!"
    h_lines.append(f"static const unsigned char {sym}_bytes[{len(bs)}] = {{" + ",".join(f"0x{x:02X}" for x in bs) + "};")

open(os.path.join(tmpdir, "bytes.h"), "w", encoding="utf-8").write("\n".join(h_lines) + "\n")
print("bytes + cfg-safety + zero-LOCK OK: all 9 StackAllocator/TLSAllocator sites verified across 4 functions")
PY

cat > "$TMPDIR_WORK/harness.S" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl run_alloc_nolock
    .globl run_lifo_nolock
    .globl run_ooo_nolock
    .globl run_getptrsize_rsi

# int run_alloc_nolock(void *code /*rcx*/, void *alloc /*rdx*/, uint64_t size /*r8*/, uint64_t overhead /*r9*/)
run_alloc_nolock:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub  rsp, 0x28
    mov  rax, rcx
    mov  rbx, rdx
    mov  rbp, r8
    mov  rcx, r9
    mov  rsi, 0x5151515151515151
    mov  rdi, 0x7171717171717171
    mov  r12, 0x1212121212121212
    mov  r13, 0x1313131313131313
    mov  r14, 0x1414141414141414
    mov  r15, 0x1515151515151515
    call rax
    xor  eax, eax
    mov  rcx, 0x5151515151515151; cmp rsi, rcx; jne .Lan_clob
    mov  rcx, 0x7171717171717171; cmp rdi, rcx; jne .Lan_clob
    mov  rcx, 0x1212121212121212; cmp r12, rcx; jne .Lan_clob
    mov  rcx, 0x1313131313131313; cmp r13, rcx; jne .Lan_clob
    mov  rcx, 0x1414141414141414; cmp r14, rcx; jne .Lan_clob
    mov  rcx, 0x1515151515151515; cmp r15, rcx; jne .Lan_clob
    jmp  .Lan_ok
.Lan_clob:
    mov  eax, -1
.Lan_ok:
    add  rsp, 0x28
    pop  r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

# int run_lifo_nolock(void *code /*rcx*/, void *alloc /*rdx*/, void *ptr /*r8*/, uint64_t overhead /*r9*/)
run_lifo_nolock:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub  rsp, 0x28
    mov  rax, rcx
    mov  rbx, rdx
    mov  rdi, r8
    mov  rcx, r9
    mov  rbp, 0x1010101010101010
    mov  rsi, 0x5151515151515151
    mov  r12, 0x1212121212121212
    call rax
    xor  eax, eax
    mov  rcx, 0x1010101010101010; cmp rbp, rcx; jne .Lln_clob
    mov  rcx, 0x5151515151515151; cmp rsi, rcx; jne .Lln_clob
    mov  rcx, 0x1212121212121212; cmp r12, rcx; jne .Lln_clob
    jmp  .Lln_ok
.Lln_clob:
    mov  eax, -1
.Lln_ok:
    add  rsp, 0x28
    pop  r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

# int run_ooo_nolock(void *code /*rcx*/, void *alloc /*rdx*/, uint64_t negSize /*r8*/, uint64_t overhead /*r9*/)
run_ooo_nolock:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub  rsp, 0x28
    mov  r10, rcx
    mov  rbx, rdx
    mov  rcx, r8
    mov  rax, r9
    mov  rbp, 0x1010101010101010
    mov  rsi, 0x5151515151515151
    mov  rdi, 0x7171717171717171
    call r10
    xor  eax, eax
    mov  rcx, 0x1010101010101010; cmp rbp, rcx; jne .Lon_clob
    mov  rcx, 0x5151515151515151; cmp rsi, rcx; jne .Lon_clob
    mov  rcx, 0x7171717171717171; cmp rdi, rcx; jne .Lon_clob
    jmp  .Lon_ok
.Lon_clob:
    mov  eax, -1
.Lon_ok:
    add  rsp, 0x28
    pop  r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

# uint64_t run_getptrsize_rsi(void *code /*rcx*/, void *prevPtr /*rdx*/)
run_getptrsize_rsi:
    push rsi
    mov  rsi, rdx
    call rcx
    pop  rsi
    ret
EOF

cat > "$TMPDIR_WORK/test_sa.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "bytes.h"

extern int run_alloc_nolock(void *code, void *alloc, uint64_t size, uint64_t overhead);
extern int run_lifo_nolock(void *code, void *alloc, void *ptr, uint64_t overhead);
extern int run_ooo_nolock(void *code, void *alloc, uint64_t negSize, uint64_t overhead);
extern uint64_t run_getptrsize_rsi(void *code, void *prevPtr);

static uint8_t *alloc_rx_page(void)
{
    uint8_t *p = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!p) return NULL;
    memset(p, 0xCC, 4096);
    return p;
}

static void seal_rx(uint8_t *p)
{
    DWORD oldp;
    VirtualProtect(p, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), p, 4096);
}

int main(void)
{
    /* 1. Test stack_alloc_getptrsize_inline (9B jumping over 3B 0xCC poison to +0x0C: ret) */
    uint8_t *p_gp = alloc_rx_page();
    memcpy(p_gp, stack_alloc_getptrsize_inline_bytes, sizeof stack_alloc_getptrsize_inline_bytes);
    /* Bytes 9..11 stay 0xCC (untouched call site!); byte 12 is ret (0xC3) */
    p_gp[12] = 0xC3;
    seal_rx(p_gp);

    uint8_t fakeBlk[64];
    uint8_t *prevPtr = fakeBlk + 32;
    uint32_t hdrs[4] = { 0x00000080u, 0x00000081u, 0xFFFFFFFEu, 0x00000001u };
    for (int i = 0; i < 4; i++) {
        *(uint32_t *)(prevPtr - 8) = hdrs[i];
        uint64_t got = run_getptrsize_rsi(p_gp, prevPtr);
        uint64_t want = (uint64_t)hdrs[i] >> 1;
        if (got != want) {
            fprintf(stderr, "FAIL getptrsize_inline hdr=0x%X got=0x%llX want=0x%llX\n",
                    hdrs[i], (unsigned long long)got, (unsigned long long)want);
            return 1;
        }
    }

    /* 2. Test stack_trydealloc_getptrsize_cave (24B cave jumping to ret stub via trydealloc_back_slot) */
    uint8_t *p_td = alloc_rx_page();
    memcpy(p_td, stack_trydealloc_getptrsize_cave_bytes, sizeof stack_trydealloc_getptrsize_cave_bytes);
    p_td[0x40] = 0xC3; /* ret stub */
    uint64_t retAddr = (uint64_t)(uintptr_t)(p_td + 0x40);
    memcpy(p_td + TRYDEALLOC_BACK_SLOT, &retAddr, 8);
    seal_rx(p_td);
    *(uint32_t *)(prevPtr - 8) = 0x12345679u;
    if (run_getptrsize_rsi(p_td, prevPtr) != (0x12345679ULL >> 1)) {
        fprintf(stderr, "FAIL trydealloc_getptrsize_cave\n");
        return 1;
    }

    /* 3. Test stack_alloc_nolock_inline (76B + ret): including >2^63 unsigned peak comparison! */
    uint8_t *p_an = alloc_rx_page();
    memcpy(p_an, stack_alloc_nolock_inline_bytes, sizeof stack_alloc_nolock_inline_bytes);
    p_an[sizeof stack_alloc_nolock_inline_bytes] = 0xC3;
    seal_rx(p_an);

    uint8_t allocObj[0x140];
    memset(allocObj, 0, sizeof allocObj);
    *(uint64_t *)(allocObj + 0x50) = 1000;  /* totalAllocated */
    *(uint64_t *)(allocObj + 0x60) = 2000;  /* peak */
    *(uint64_t *)(allocObj + 0x68) = 128;   /* overhead */
    *(uint64_t *)(allocObj + 0x70) = 1200;  /* framePeak */
    *(uint32_t *)(allocObj + 0x4C) = 5;     /* numAllocs */

    /* Step A: new=1500 (< peak 2000, > framePeak 1200) */
    if (run_alloc_nolock(p_an, allocObj, 500, 32) != 0) { fprintf(stderr, "FAIL alloc_nolock ABI A\n"); return 1; }
    if (*(uint64_t *)(allocObj + 0x50) != 1500 || *(uint64_t *)(allocObj + 0x60) != 2000
        || *(uint64_t *)(allocObj + 0x68) != 160 || *(uint64_t *)(allocObj + 0x70) != 1500
        || *(uint32_t *)(allocObj + 0x4C) != 6) {
        fprintf(stderr, "FAIL alloc_nolock step A\n");
        return 1;
    }

    /* Step B: new=2500 (> peak 2000 and > framePeak 1500) */
    if (run_alloc_nolock(p_an, allocObj, 1000, 16) != 0) { fprintf(stderr, "FAIL alloc_nolock ABI B\n"); return 1; }
    if (*(uint64_t *)(allocObj + 0x50) != 2500 || *(uint64_t *)(allocObj + 0x60) != 2500
        || *(uint64_t *)(allocObj + 0x68) != 176 || *(uint64_t *)(allocObj + 0x70) != 2500
        || *(uint32_t *)(allocObj + 0x4C) != 7) {
        fprintf(stderr, "FAIL alloc_nolock step B\n");
        return 1;
    }

    /* Step C: high-bit unsigned comparison (> 0x8000000000000000 must beat 2500!) */
    *(uint64_t *)(allocObj + 0x50) = 0x8000000000000000ULL;
    if (run_alloc_nolock(p_an, allocObj, 16, 16) != 0) { fprintf(stderr, "FAIL alloc_nolock ABI C\n"); return 1; }
    if (*(uint64_t *)(allocObj + 0x60) != 0x8000000000000010ULL
        || *(uint64_t *)(allocObj + 0x70) != 0x8000000000000010ULL) {
        fprintf(stderr, "FAIL alloc_nolock unsigned peak comparison!\n");
        return 1;
    }

    /* 4. Test stack_trydealloc_lifo_nolock_inline (34B + ret) */
    uint8_t *p_lifo = alloc_rx_page();
    memcpy(p_lifo, stack_trydealloc_lifo_nolock_inline_bytes, sizeof stack_trydealloc_lifo_nolock_inline_bytes);
    p_lifo[sizeof stack_trydealloc_lifo_nolock_inline_bytes] = 0xC3;
    seal_rx(p_lifo);

    *(uint64_t *)(allocObj + 0x50) = 2500;
    *(uint64_t *)(allocObj + 0x68) = 176;
    *(uint32_t *)(allocObj + 0x4C) = 7;
    *(uint32_t *)(prevPtr - 8) = (1000u << 1);
    if (run_lifo_nolock(p_lifo, allocObj, prevPtr, 16) != 0) { fprintf(stderr, "FAIL lifo_nolock ABI\n"); return 1; }
    if (*(uint64_t *)(allocObj + 0x50) != 1500 || *(uint64_t *)(allocObj + 0x68) != 160
        || *(uint32_t *)(allocObj + 0x4C) != 6) {
        fprintf(stderr, "FAIL lifo_nolock values\n");
        return 1;
    }

    /* 5. Test stack_trydealloc_ooo_nolock_inline (25B + ret) */
    uint8_t *p_ooo = alloc_rx_page();
    memcpy(p_ooo, stack_trydealloc_ooo_nolock_inline_bytes, sizeof stack_trydealloc_ooo_nolock_inline_bytes);
    p_ooo[sizeof stack_trydealloc_ooo_nolock_inline_bytes] = 0xC3;
    seal_rx(p_ooo);

    if (run_ooo_nolock(p_ooo, allocObj, (uint64_t)(-(int64_t)500), 32) != 0) { fprintf(stderr, "FAIL ooo_nolock ABI\n"); return 1; }
    if (*(uint64_t *)(allocObj + 0x50) != 1000 || *(uint64_t *)(allocObj + 0x68) != 128
        || *(uint32_t *)(allocObj + 0x4C) != 5) {
        fprintf(stderr, "FAIL ooo_nolock values\n");
        return 1;
    }

    /* 6. Test stack_get_overhead_cave (leaf function!) */
    uint8_t *p_ov = alloc_rx_page();
    memcpy(p_ov, stack_get_overhead_cave_bytes, sizeof stack_get_overhead_cave_bytes);
    seal_rx(p_ov);
    typedef uint64_t (*GetOverheadFn)(void *, void *);
    GetOverheadFn fnOv = (GetOverheadFn)p_ov;

    uint8_t arena[256];
    *(void **)(allocObj + 0x108) = arena;
    /* Block 0 at arena + 32 (prev == NULL) -> overhead = 32 */
    uint8_t *b0 = arena + 32;
    *(void **)(b0 - 0x10) = NULL;
    *(uint32_t *)(b0 - 8) = (64u << 1) | 1u; /* size=64, bit0=freed */
    if (fnOv(allocObj, b0) != 32) { fprintf(stderr, "FAIL GetOverhead first block\n"); return 1; }
    /* Block 1 at arena + 128 (prev == b0, prevSize == 64) -> overhead = (128 - 32 - 64) = 32 */
    uint8_t *b1 = arena + 128;
    *(void **)(b1 - 0x10) = b0;
    if (fnOv(allocObj, b1) != 32) { fprintf(stderr, "FAIL GetOverhead second block\n"); return 1; }

    printf("ALL unity_stack_alloc native execution tests passed (all 6 assembled routines + 9 sites + unsigned peak + LIFO/OOO + GetOverheadSize)!\n");
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -Werror -I"$TMPDIR_WORK" "$TMPDIR_WORK/test_sa.c" "$TMPDIR_WORK/harness.S" -o "$TMPDIR_WORK/test_sa.exe"
"$TMPDIR_WORK/test_sa.exe"
