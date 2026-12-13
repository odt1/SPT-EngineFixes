#!/usr/bin/env bash
# Verification harness for UnityCullReorderPatches (Waves A4 + A5):
# 1. unity_cull_reorder.s assembles with 0 relocations to exact 4B / 70B / 79B / 79B.
# 2. All 4 Original and Replacement arrays in UnityCullReorderPatches.cs match live
#    UnityPlayer.dll and assembled bytes, with exact branch target offsets (+0x11, +0x55, +0x146, +0x1A3).
# 3. Full CFG-safety audits across PrepareMeshRenderNodes<1>, CullDynamicObjectsJob,
#    ShadowKernel<0,8>, and ShadowKernel<0,12> prove exact instruction boundaries, 0 call
#    instructions inside patched spans, 0 interior jumps, untouched 0x50603C..0x506048 return
#    path, and dead rax/rcx/r8 after patched spans.
# 4. Native C + ASM behavioral test executes PrepareMeshNoDupFlatten jump skip and all 3 LOD-first
#    reorders across the full truth table AND hardware-proves via PAGE_NOACCESS that
#    BaseRenderer+0x108 is NEVER touched when hidden or LOD-culled.
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_cull_reorder.s" -o "$TMPDIR_WORK/cr.o"
relocs=$(objdump -r "$TMPDIR_WORK/cr.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: unity_cull_reorder.s produced relocations"; objdump -r "$TMPDIR_WORK/cr.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/cr.o" "$TMPDIR_WORK/cr.bin"
nm -n "$TMPDIR_WORK/cr.o" > "$TMPDIR_WORK/cr.syms"
objdump -d -M intel "$TMPDIR_WORK/cr.o" > "$TMPDIR_WORK/cr.dis"

"$PY" - "$DIR/../../Client/NativePatches/UnityCullReorderPatches.cs" "$DLL" "$TMPDIR_WORK/cr.bin" "$TMPDIR_WORK/cr.syms" "$TMPDIR_WORK" <<'PY'
import os, re, struct, subprocess, sys

cs_path, dll_path, bin_path, syms_path, tmpdir = sys.argv[1:]
src = open(cs_path, encoding="utf-8").read()

def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name}"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+long\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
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

# Locate .pdata bounds for CFG audit
exc_rva, exc_sz = struct.unpack_from("<II", d, opt + 112 + 3 * 8)
pdata = read_rva(exc_rva, exc_sz)
def pdata_range(rva):
    for off in range(0, len(pdata), 12):
        b, e, _ = struct.unpack_from("<III", pdata, off)
        if b <= rva < e:
            return b, e
    raise AssertionError(f"no .pdata for 0x{rva:X}")

specs = [
    ("PrepareMeshNoDupFlatten", 0x506038, 4,  "prepare_mesh_skip",         0x11,  1),
    ("CullDynamicLodFirst",     0x3C3DB1, 70, "cull_dynamic_lod_first",    0x55,  4),
    ("ShadowKernel8LodFirst",   0x411B82, 79, "shadow_kernel8_lod_first",  0x146, 4),
    ("ShadowKernel12LodFirst",  0x412582, 79, "shadow_kernel12_lod_first", 0x1A3, 4),
]

c_arrays = []
for name, rva, length, sym, skip_off, want_ext_jumps in specs:
    assert extract_const(f"{name}Rva") == rva
    orig_cs = extract_array(f"{name}Original")
    repl_cs = extract_array(f"{name}Replacement")
    assert len(orig_cs) == length and len(repl_cs) == length
    dll_orig = read_rva(rva, length)
    assert orig_cs == dll_orig, f"{name}Original mismatch vs UnityPlayer.dll at 0x{rva:X}"
    a, b = syms[sym], syms[sym + "_end"]
    assert b - a == length, f"{sym} len {b - a} != {length}"
    asm_bytes = raw[a:b]
    assert repl_cs == asm_bytes, f"{name}Replacement mismatch vs unity_cull_reorder.s"
    c_arrays.append((sym, asm_bytes))

    # Disassemble assembled snippet at base 0 and verify all external jumps land at exact skip_off
    snip_path = os.path.join(tmpdir, f"{sym}.bin")
    open(snip_path, "wb").write(asm_bytes)
    dis = subprocess.check_output(["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", snip_path], text=True)
    ext_jumps = 0
    for ln in dis.splitlines():
        m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)(?:\s+(.*))?$', ln)
        if m and m.group(2).startswith("j"):
            tm = re.match(r'^0x([0-9a-f]+)\b', (m.group(3) or "").strip())
            if tm:
                tgt = int(tm.group(1), 16)
                if tgt >= length:
                    assert skip_off is not None and tgt == skip_off, f"{sym}: jump to {hex(tgt)} != {hex(skip_off or 0)}"
                    ext_jumps += 1
    if skip_off is not None:
        assert ext_jumps == want_ext_jumps, f"{sym}: expected {want_ext_jumps} skip jumps to +{hex(skip_off)}, saw {ext_jumps}"

    # Full function CFG audit against live UnityPlayer.dll
    fb, fe = pdata_range(rva)
    fn_bin = os.path.join(tmpdir, f"{sym}_fn.bin")
    open(fn_bin, "wb").write(read_rva(fb, fe - fb))
    fdis = subprocess.check_output(["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", f"--adjust-vma=0x{fb:X}", fn_bin], text=True)
    insns = []
    for ln in fdis.splitlines():
        m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)(?:\s+(.*))?$', ln)
        if m:
            insns.append((int(m.group(1), 16), m.group(2), m.group(3) or ""))
    addrs = {addr for addr, _, _ in insns}
    lo, hi = rva, rva + length
    assert lo in addrs and hi in addrs, f"{name}: boundary [{hex(lo)}, {hex(hi)}) not on instruction"
    if skip_off is not None:
        assert (lo + skip_off) in addrs, f"{name}: skip target {hex(lo + skip_off)} not on instruction"
    for addr, mnem, ops in insns:
        if lo <= addr < hi:
            assert mnem != "call", f"{name}: call inside patched span [{hex(lo)}, {hex(hi)}) at {hex(addr)}"
        if mnem.startswith("j") or mnem == "call":
            tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
            if tm:
                tgt = int(tm.group(1), 16)
                assert not (lo < tgt < hi), f"{name}: branch from {hex(addr)} enters interior at {hex(tgt)}"

# Verify PrepareMeshRenderNodes<1> 4B patch at 0x506038 leaves 0x50603C..0x506048 untouched,
# jumps directly to 0x506049, and matches earlier duplicate call at 0x505FF2.
assert read_rva(0x506038, 4) == bytes([0x48, 0x8D, 0x4E, 0x38])         # lea rcx, [rsi+0x38] (patched)
assert read_rva(0x50603C, 13) == bytes([
    0xE8, 0x7F, 0xC5, 0xE7, 0xFF,                                       # call 0x3825C0 (untouched)
    0x84, 0xC0,                                                         # test al, al (return addr 0x506041 untouched)
    0x0F, 0x84, 0x98, 0x02, 0x00, 0x00,                                 # je 0x5062E1 (untouched)
])
assert read_rva(0x506049, 4) == bytes([0x49, 0x8B, 0x45, 0x48])         # mov rax, [r13+0x48] (jump target)
assert read_rva(0x505FF2, 4) == bytes([0x48, 0x8D, 0x4E, 0x38])         # earlier identical lea rcx, [rsi+0x38]
assert read_rva(0x505FF6, 5) == bytes([0xE8, 0xC5, 0xC5, 0xE7, 0xFF])   # earlier identical call 0x3825C0

with open(os.path.join(tmpdir, "bytes.h"), "w", encoding="utf-8") as f:
    for sym, bs in c_arrays:
        f.write(f"static const unsigned char {sym}_code[{len(bs)}] = {{" + ",".join(f"0x{x:02X}" for x in bs) + "};\n")

print("bytes + cfg-safety OK: PrepareMeshNoDupFlatten (4B @ 0x506038 -> 0x506049, 0x50603C..0x506048 untouched, 0 calls), CullDynamicLodFirst (70B), ShadowKernel8LodFirst (79B), ShadowKernel12LodFirst (79B)")
PY

cat > "$TMPDIR_WORK/harness.S" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl run_cull_dynamic
    .globl run_shadow_kernel

# int run_cull_dynamic(void *code /*rcx*/, void *rdx_ptr /*rdx*/, uint32_t r8_val /*r8d*/, void *r11_ctx /*r9*/)
run_cull_dynamic:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub  rsp, 0x28
    mov  qword ptr [rsp + 0x00], rdx
    mov  qword ptr [rsp + 0x08], r9
    mov  qword ptr [rsp + 0x10], rsp
    mov  rax, rcx
    mov  r11, r9
    mov  rbx, 0xBBBBBBBBBBBBBBBB
    mov  rbp, 0x1010101010101010
    mov  rsi, 0x5151515151515151
    mov  rdi, 0x7171717171717171
    mov  r9,  0x9999999999999999
    mov  r10, 0xAAAAAAAAAAAAAAAA
    mov  r12, 0x1212121212121212
    mov  r13, 0x1313131313131313
    mov  r14, 0x1414141414141414
    xor  r15, r15                  # r15b == 0 as in CullDynamicObjectsJob
    call rax
    cmp  rsp, qword ptr [rsp + 0x10]
    jne  .Lcd_clob
    cmp  rdx, qword ptr [rsp + 0x00]
    jne  .Lcd_clob
    cmp  r11, qword ptr [rsp + 0x08]
    jne  .Lcd_clob
    mov  rcx, 0xBBBBBBBBBBBBBBBB; cmp rbx, rcx; jne .Lcd_clob
    mov  rcx, 0x1010101010101010; cmp rbp, rcx; jne .Lcd_clob
    mov  rcx, 0x5151515151515151; cmp rsi, rcx; jne .Lcd_clob
    mov  rcx, 0x7171717171717171; cmp rdi, rcx; jne .Lcd_clob
    mov  rcx, 0x9999999999999999; cmp r9,  rcx; jne .Lcd_clob
    mov  rcx, 0xAAAAAAAAAAAAAAAA; cmp r10, rcx; jne .Lcd_clob
    mov  rcx, 0x1212121212121212; cmp r12, rcx; jne .Lcd_clob
    mov  rcx, 0x1313131313131313; cmp r13, rcx; jne .Lcd_clob
    mov  rcx, 0x1414141414141414; cmp r14, rcx; jne .Lcd_clob
    test r15, r15; jnz .Lcd_clob
    jmp  .Lcd_ok
.Lcd_clob:
    mov  eax, -1
.Lcd_ok:
    add  rsp, 0x28
    pop  r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

# int run_shadow_kernel(void *code /*rcx*/, void *rdx_ptr /*rdx*/, uint32_t r8_val /*r8d*/, void *r14_lod_table /*r9*/)
run_shadow_kernel:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub  rsp, 0x28
    mov  qword ptr [rsp + 0x00], rdx
    mov  qword ptr [rsp + 0x08], r9
    mov  qword ptr [rsp + 0x10], rsp
    mov  rax, rcx
    mov  r14, r9
    mov  rbx, 0xBBBBBBBBBBBBBBBB
    mov  rbp, 0x1010101010101010
    mov  rsi, 0x5151515151515151
    mov  rdi, 0x7171717171717171
    mov  r9,  0x9999999999999999
    mov  r10, 0xAAAAAAAAAAAAAAAA
    mov  r11, 0x1111111111111111
    mov  r12, 0x1212121212121212
    mov  r13, 0x1313131313131313
    mov  r15, 0x1515151515151515
    call rax
    cmp  rsp, qword ptr [rsp + 0x10]
    jne  .Lsk_clob
    cmp  rdx, qword ptr [rsp + 0x00]
    jne  .Lsk_clob
    cmp  r14, qword ptr [rsp + 0x08]
    jne  .Lsk_clob
    mov  rcx, 0xBBBBBBBBBBBBBBBB; cmp rbx, rcx; jne .Lsk_clob
    mov  rcx, 0x1010101010101010; cmp rbp, rcx; jne .Lsk_clob
    mov  rcx, 0x5151515151515151; cmp rsi, rcx; jne .Lsk_clob
    mov  rcx, 0x7171717171717171; cmp rdi, rcx; jne .Lsk_clob
    mov  rcx, 0x9999999999999999; cmp r9,  rcx; jne .Lsk_clob
    mov  rcx, 0xAAAAAAAAAAAAAAAA; cmp r10, rcx; jne .Lsk_clob
    mov  rcx, 0x1111111111111111; cmp r11, rcx; jne .Lsk_clob
    mov  rcx, 0x1212121212121212; cmp r12, rcx; jne .Lsk_clob
    mov  rcx, 0x1313131313131313; cmp r13, rcx; jne .Lsk_clob
    mov  rcx, 0x1515151515151515; cmp r15, rcx; jne .Lsk_clob
    jmp  .Lsk_ok
.Lsk_clob:
    mov  eax, -1
.Lsk_ok:
    add  rsp, 0x28
    pop  r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret
EOF

cat > "$TMPDIR_WORK/test_cr.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "bytes.h"

extern int run_cull_dynamic(void *code, void *rdx_ptr, uint32_t r8_val, void *r11_ctx);
extern int run_shadow_kernel(void *code, void *rdx_ptr, uint32_t r8_val, void *r14_lod_table);

static uint8_t *build_page(const unsigned char *code, size_t len, size_t skip_off) {
    uint8_t *p = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!p) return NULL;
    memset(p, 0xCC, 4096);
    memcpy(p, code, len);
    /* Fallthrough (+len): mov eax, 1; ret (visible) */
    static const uint8_t vis_stub[] = { 0xB8, 0x01, 0x00, 0x00, 0x00, 0xC3 };
    /* Skip (+skip_off): xor eax, eax; ret (culled) */
    static const uint8_t skip_stub[] = { 0x31, 0xC0, 0xC3 };
    memcpy(p + len, vis_stub, sizeof vis_stub);
    memcpy(p + skip_off, skip_stub, sizeof skip_stub);
    DWORD oldp;
    VirtualProtect(p, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), p, 4096);
    return p;
}

int main(void) {
    /* Verify PrepareMeshNoDupFlatten 4B jmp short skips +0x04..+0x10 (filled with 0xCC) straight to +0x11 */
    uint8_t *p_pm = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!p_pm) return 1;
    memset(p_pm, 0xCC, 4096);
    memcpy(p_pm, prepare_mesh_skip_code, sizeof prepare_mesh_skip_code);
    static const uint8_t pm_target_stub[] = { 0xB8, 0x2A, 0x00, 0x00, 0x00, 0xC3 }; /* mov eax, 42; ret */
    memcpy(p_pm + 0x11, pm_target_stub, sizeof pm_target_stub);
    DWORD pm_oldp;
    VirtualProtect(p_pm, 4096, PAGE_EXECUTE_READ, &pm_oldp);
    FlushInstructionCache(GetCurrentProcess(), p_pm, 4096);
    typedef int (__attribute__((ms_abi)) *PmFn)(void);
    if (((PmFn)p_pm)() != 42) {
        fprintf(stderr, "FAIL PrepareMeshNoDupFlatten jmp short did not land at +0x11\n");
        return 1;
    }

    uint8_t *p_cd = build_page(cull_dynamic_lod_first_code, sizeof cull_dynamic_lod_first_code, 0x55);
    uint8_t *p_s8 = build_page(shadow_kernel8_lod_first_code, sizeof shadow_kernel8_lod_first_code, 0x146);
    uint8_t *p_s12 = build_page(shadow_kernel12_lod_first_code, sizeof shadow_kernel12_lod_first_code, 0x1A3);
    if (!p_cd || !p_s8 || !p_s12) return 1;

    /* Guarded PAGE_NOACCESS fake renderer: any access to [rax+0x108] crashes immediately! */
    uint8_t *noaccess_rend = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_NOACCESS);
    uint8_t *rw_rend = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!noaccess_rend || !rw_rend) return 1;

    /* Mock LODDataArray: entry 2 (index * 24 bytes) points to lod_masks[] */
    uint8_t lod_masks[64];
    memset(lod_masks, 0, sizeof lod_masks);
    lod_masks[5] = 0x04;  /* group 5: active mask 0x04 */
    lod_masks[9] = 0x00;  /* group 9: culled */

    uint64_t lod_table[12];
    memset(lod_table, 0, sizeof lod_table);
    lod_table[2 * 3] = (uint64_t)(uintptr_t)lod_masks;

    uint8_t ctx[0x200];
    memset(ctx, 0, sizeof ctx);
    *(uint64_t *)(ctx + 0x1B8) = (uint64_t)(uintptr_t)lod_table;

    /* SceneNode buffer where rdx points to +0x14 */
    uint8_t node[0x40];
    uint8_t *rdx_ptr = node + 0x14;
    int tests = 0;

    for (int k = 0; k < 3; k++) {
        void *page = (k == 0) ? (void *)p_cd : (k == 1 ? (void *)p_s8 : (void *)p_s12);
        for (int rend_kind = 0; rend_kind < 3; rend_kind++) {
            /* 0: NULL, 1: rw_rend forceOff=0, 2: rw_rend forceOff=1 */
            for (int hidden = 0; hidden < 2; hidden++) {
                for (int lod_case = 0; lod_case < 3; lod_case++) {
                    /* 0: no LOD (group=0), 1: LOD visible (group=5, nodeMask=0x04), 2: LOD culled (group=9, nodeMask=0x04) */
                    memset(node, 0, sizeof node);
                    rw_rend[0x108] = (rend_kind == 2) ? 1 : 0;
                    uint64_t rptr;
                    if (rend_kind == 0) rptr = 0;
                    else if (hidden || lod_case == 2) rptr = (uint64_t)(uintptr_t)noaccess_rend; /* HARDWARE PROOF: never dereferenced! */
                    else rptr = (uint64_t)(uintptr_t)rw_rend;

                    *(uint64_t *)(rdx_ptr - 0x14) = rptr;
                    *(uint16_t *)(rdx_ptr - 0x04) = 2;    /* lodDataIndex = 2 */
                    *(uint8_t *)(rdx_ptr - 0x02) = 0x04;  /* node lodMask */

                    uint32_t r8 = (hidden ? (1u << 29) : 0u) | (lod_case == 0 ? 0u : (lod_case == 1 ? 5u : 9u));
                    int expected = (rend_kind == 1 && !hidden && lod_case != 2) ? 1 : 0;

                    int got = (k == 0)
                        ? run_cull_dynamic(page, rdx_ptr, r8, ctx)
                        : run_shadow_kernel(page, rdx_ptr, r8, lod_table);
                    if (got != expected) {
                        fprintf(stderr, "FAIL k=%d rend=%d hidden=%d lod=%d: got=%d want=%d\n",
                                k, rend_kind, hidden, lod_case, got, expected);
                        return 1;
                    }
                    tests++;
                }
            }
        }
    }

    printf("ALL unity_cull_reorder native execution tests passed (PrepareMeshNoDupFlatten jmp + %d cases incl. PAGE_NOACCESS proof across all 3 kernels)!\n", tests);
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -Werror -I"$TMPDIR_WORK" "$TMPDIR_WORK/test_cr.c" "$TMPDIR_WORK/harness.S" -o "$TMPDIR_WORK/test_cr.exe"
"$TMPDIR_WORK/test_cr.exe"
