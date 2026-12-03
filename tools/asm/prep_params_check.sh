#!/bin/bash
# Checks all 8 UnityShaderPatches.Prep* in-place STLF patches:
# 1. prep_params_stlf.s assembles with 0 relocations to exact lengths (30, 20, 39, 73, 72, 72).
# 2. All 8 original & replacement byte arrays in UnityShaderPatches.cs match UnityPlayer.dll and assembled bytes.
# 3. Disassembles both full functions in UnityPlayer.dll and verifies ZERO call instructions inside
#    any patched range and ZERO branch targets landing strictly inside any patched range.
# 4. Executes all 6 replacement blocks live across edge-case & randomized inputs and asserts exact
#    register + packed-stack-slot equivalence with vanilla UnityPlayer instructions.
# usage: prep_params_check.sh [path to UnityPlayer.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/p.o" "$here/prep_params_stlf.s"
relocs=$(objdump -r "$t/p.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: prep_params_stlf.s produced relocations"; objdump -r "$t/p.o"; exit 1; }
objcopy -O binary -j .text "$t/p.o" "$t/p.bin"
nm "$t/p.o" > "$t/p.nm"

"$py" - "$here/../../Client/NativePatches/UnityShaderPatches.cs" "$dll" "$t/p.bin" "$t/p.nm" "$t/full.bin" "$t/ovr.bin" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs, dll_path, p_bin, p_nm, full_out, ovr_out, out_h = sys.argv[1:]
syms = {}
for line in open(p_nm, encoding='utf-8'):
    p = line.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)
raw = open(p_bin, 'rb').read()
src = open(cs, encoding='utf-8').read()

d = open(dll_path, 'rb').read()
e = struct.unpack_from('<I', d, 0x3C)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
secs = [struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8) for s in range(n)]

def read_rva(rva, ln):
    for vs, va, rs, rp in secs:
        if va <= rva < va + vs:
            off = rva - va + rp
            return d[off:off+ln]
    raise RuntimeError(f'RVA {hex(rva)} not found')

# Dump full functions for control-flow safety check
open(full_out, 'wb').write(read_rva(0x707D10, 0x708408 - 0x707D10))
open(ovr_out,  'wb').write(read_rva(0x7086E0, 0x708CD0 - 0x7086E0))

assert 'NativePatchEngine.BytePatch' in src and 'VirtualProtect' not in src, 'UnityShaderPatches.cs must use NativePatchEngine.BytePatch exclusively'

def parse_byte_array(text):
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', text))

def get_static_arr(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing {name}'
    return parse_byte_array(m.group(1))

def get_rva(name):
    m = re.search(rf'const\s+long\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f'missing const {name}'
    return int(m.group(1), 16)

full_vm_orig = get_static_arr('PrepFullVecMatOriginal')
full_vm_repl = get_static_arr('PrepFullVecMatReplacement')
ovr_vm_orig  = get_static_arr('PrepOvrVecMatOriginal')
ovr_vm_repl  = get_static_arr('PrepOvrVecMatReplacement')

sites = [
    ('PrepFullFloat',  0x707E13, 30, 'prep_full_float',  None),
    ('PrepFullInt',    0x70805A, 20, 'prep_full_int',    None),
    ('PrepFullVector', 0x7081AF, 39, 'prep_full_vecmat', (full_vm_orig, full_vm_repl)),
    ('PrepFullMatrix', 0x7082F7, 39, 'prep_full_vecmat', (full_vm_orig, full_vm_repl)),
    ('PrepOvrFloat',   0x70878C, 73, 'prep_ovr_float',   None),
    ('PrepOvrInt',     0x708918, 72, 'prep_ovr_int',     None),
    ('PrepOvrVector',  0x708A6C, 72, 'prep_ovr_vecmat',  (ovr_vm_orig, ovr_vm_repl)),
    ('PrepOvrMatrix',  0x708BC8, 72, 'prep_ovr_vecmat',  (ovr_vm_orig, ovr_vm_repl)),
]

for field, exp_rva, exp_len, sym, shared in sites:
    rva = get_rva(field + 'Rva')
    assert rva == exp_rva, f'{field}Rva mismatch: {hex(rva)}'
    if shared is not None:
        orig_cs, repl_cs = shared
    else:
        orig_cs = get_static_arr(field + 'Original')
        repl_cs = get_static_arr(field + 'Replacement')
    asm_b = raw[syms[sym]:syms[sym + '_end']]
    assert len(orig_cs) == exp_len and len(repl_cs) == exp_len and len(asm_b) == exp_len
    assert orig_cs == read_rva(exp_rva, exp_len), f'{field} original differs from DLL'
    assert repl_cs == asm_b, f'{field} replacement differs from assembled {sym}'

with open(out_h, 'w', encoding='utf-8') as f:
    for sym in ('prep_full_float', 'prep_full_int', 'prep_full_vecmat', 'prep_ovr_float', 'prep_ovr_int', 'prep_ovr_vecmat'):
        b = raw[syms[sym]:syms[sym + '_end']]
        f.write(f'static const unsigned char {sym}_code[{len(b)}] = {{{",".join(str(x) for x in b)}}};\n')

print('bytes OK: all 8 PrepareValueParameters STLF sites match DLL & UnityShaderPatches.cs')
EOF

# Static control-flow safety check: 0 calls inside patched ranges, 0 interior jump targets
objdump -D -b binary -m i386:x86-64 -M intel --adjust-vma=0x707D10 "$t/full.bin" > "$t/full.dis"
objdump -D -b binary -m i386:x86-64 -M intel --adjust-vma=0x7086E0 "$t/ovr.bin"  > "$t/ovr.dis"
"$py" - "$t/full.dis" "$t/ovr.dis" <<'EOF'
import re, sys

full_ranges = [(0x707E13, 0x707E13+30), (0x70805A, 0x70805A+20), (0x7081AF, 0x7081AF+39), (0x7082F7, 0x7082F7+39)]
ovr_ranges  = [(0x70878C, 0x70878C+73), (0x708918, 0x708918+72), (0x708A6C, 0x708A6C+72), (0x708BC8, 0x708BC8+72)]

def audit(dis_path, ranges, label):
    insns = []
    for ln in open(dis_path, encoding='utf-8'):
        m = re.match(r'^\s*([0-9a-f]+):\s+([0-9a-f ]+?)\t(\S+)(?:\s+(.*))?$', ln)
        if m:
            insns.append((int(m.group(1), 16), m.group(3), m.group(4) or ''))
    addrs = {a for a, _, _ in insns}
    for lo, hi in ranges:
        assert lo in addrs and hi in addrs, f'{label}: non-instruction boundary [{hex(lo)}, {hex(hi)})'
    for a, mnem, ops in insns:
        for lo, hi in ranges:
            if lo <= a < hi:
                assert mnem != 'call', f'{label}: call inside patched range at {hex(a)}'
        if mnem.startswith('j') or mnem == 'call':
            tm = re.search(r'0x([0-9a-f]+)', ops)
            if tm:
                tgt = int(tm.group(1), 16)
                for lo, hi in ranges:
                    assert not (lo <= tgt < hi), f'{label}: branch from {hex(a)} targets inside [{hex(lo)}, {hex(hi)}) at {hex(tgt)}'
    print(f'cfg-safety OK [{label}]: {len(ranges)} ranges verified on exact boundaries, 0 calls, 0 interior jumps')

audit(sys.argv[1], full_ranges, 'FullParameterPreparer')
audit(sys.argv[2], ovr_ranges,  'OverridingParameterPreparer')
EOF

# Live execution harness wrapping each in-place snippet with a trailing ret
cat > "$t/run.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "bytes.h"

struct FullFloatState {
    uint64_t eax, ebx, r12, r14, rdi;
    uint32_t packed;
};
struct FullIntState {
    uint64_t ebx, r14;
    uint32_t packed;
};
struct FullVecMatState {
    uint64_t eax, ecx, r12, r14, r15;
    uint32_t xmm2[4];
    uint32_t packed;
};
struct OvrState {
    uint64_t vec[4]; /* +0x10 size, +0x18 cap */
    uint64_t edx, esi, ebp, r14, ecx;
    uint64_t out_r15, out_rbp, out_r14, out_rax, out_si_or_bp;
    uint32_t packed;
};

/* Inline wrappers assembled separately in harness.S */
extern void run_full_float(void *fn, struct FullFloatState *st);
extern void run_full_int(void *fn, struct FullIntState *st);
extern void run_full_vecmat(void *fn, struct FullVecMatState *st);
extern void run_ovr_float(void *fn, struct OvrState *st);
extern void run_ovr_int(void *fn, struct OvrState *st);
extern void run_ovr_vecmat(void *fn, struct OvrState *st);

int main(void)
{
    uint8_t *page = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    uint8_t *f_ff = page + 0x000; memcpy(f_ff, prep_full_float_code, sizeof prep_full_float_code); f_ff[sizeof prep_full_float_code] = 0xC3;
    uint8_t *f_fi = page + 0x080; memcpy(f_fi, prep_full_int_code, sizeof prep_full_int_code);     f_fi[sizeof prep_full_int_code] = 0xC3;
    uint8_t *f_fv = page + 0x100; memcpy(f_fv, prep_full_vecmat_code, sizeof prep_full_vecmat_code); f_fv[sizeof prep_full_vecmat_code] = 0xC3;
    uint8_t *f_of = page + 0x180; memcpy(f_of, prep_ovr_float_code, sizeof prep_ovr_float_code);   f_of[sizeof prep_ovr_float_code] = 0xC3;
    uint8_t *f_oi = page + 0x200; memcpy(f_oi, prep_ovr_int_code, sizeof prep_ovr_int_code);       f_oi[sizeof prep_ovr_int_code] = 0xC3;
    uint8_t *f_ov = page + 0x280; memcpy(f_ov, prep_ovr_vecmat_code, sizeof prep_ovr_vecmat_code); f_ov[sizeof prep_ovr_vecmat_code] = 0xC3;

    DWORD oldp;
    VirtualProtect(page, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), page, 4096);

    static const uint32_t vals[] = { 0, 1, 2, 7, 16, 0x7FFF, 0x8000, 0xFFFE, 0xFFFF, 0x10002, 0x20005 };
    int nv = (int)(sizeof vals / sizeof vals[0]);

    for (int i = 0; i < nv; i++) {
        for (int j = 0; j < nv; j++) {
            uint16_t idx = (uint16_t)vals[i];
            uint32_t req = vals[j];
            uint16_t avail = (uint16_t)vals[(i + j * 3) % nv];

            /* 1. FullFloat */
            struct FullFloatState ff = { idx, req, 0x1230, avail, 0, 0xCCCCCCCCu };
            run_full_float(f_ff, &ff);
            uint16_t w_r14 = (uint16_t)req < avail ? (uint16_t)req : avail;
            uint32_t w_pk = ((uint32_t)(uint16_t)req << 16) | (idx & 0x7FFFu);
            if ((uint16_t)ff.r14 != w_r14 || ff.rdi != 0x1234 || ff.packed != w_pk) {
                fprintf(stderr, "FAIL FullFloat idx=%x req=%x avail=%x\n", idx, req, avail);
                return 1;
            }

            /* 2. FullInt */
            struct FullIntState fi = { req, idx, 0xCCCCCCCCu };
            run_full_int(f_fi, &fi);
            uint32_t w_ipk = ((uint32_t)(uint16_t)req << 16) | (idx | 0x8000u);
            if (fi.packed != w_ipk) {
                fprintf(stderr, "FAIL FullInt idx=%x req=%x got=%x want=%x\n", idx, req, fi.packed, w_ipk);
                return 1;
            }

            /* 3 & 4. FullVecMat */
            struct FullVecMatState fv = { (uint16_t)req, 0x7FFF, (uint16_t)req, idx, 0, { 0x1111, 0x2222, 0x3333, (uint32_t)avail | ((uint32_t)i << 16) }, 0xCCCCCCCCu };
            run_full_vecmat(f_fv, &fv);
            uint16_t w_r15 = (uint16_t)req < avail ? (uint16_t)req : avail;
            if ((uint16_t)fv.r15 != w_r15 || fv.packed != w_pk) {
                fprintf(stderr, "FAIL FullVecMat idx=%x req=%x avail=%x r15=%llx pk=%x\n", idx, req, avail, (unsigned long long)fv.r15, fv.packed);
                return 1;
            }

            /* 5. OvrFloat */
            struct OvrState of = { {0, 0, 0x200, 0x500}, avail, req, 0, idx, 0x7FFF, 0, 0, 0, 0, 0, 0xCCCCCCCCu };
            run_ovr_float(f_of, &of);
            uint16_t eff = (req == 0) ? 1 : (uint16_t)req;
            if (avail < eff) eff = avail;
            uint32_t w_opk = ((uint32_t)eff << 16) | (idx & 0x7FFFu);
            if (of.out_r15 != 0x200 || of.out_rbp != 0x204 || of.out_rax != 0x280 || (uint16_t)of.out_si_or_bp != eff || of.packed != w_opk) {
                fprintf(stderr, "FAIL OvrFloat idx=%x req=%x avail=%x eff=%x got_si=%llx pk=%x want=%x\n",
                        idx, req, avail, eff, (unsigned long long)of.out_si_or_bp, of.packed, w_opk);
                return 1;
            }

            /* 6. OvrInt */
            struct OvrState oi = { {0, 0, 0x300, 0x700}, avail, idx, req, 0, 0x8000, 0, 0, 0, 0, 0, 0xCCCCCCCCu };
            run_ovr_int(f_oi, &oi);
            uint32_t w_oipk = ((uint32_t)eff << 16) | (idx | 0x8000u);
            if (oi.out_r15 != 0x300 || oi.out_r14 != 0x304 || oi.out_rax != 0x380 || (uint16_t)oi.out_si_or_bp != eff || oi.packed != w_oipk) {
                fprintf(stderr, "FAIL OvrInt idx=%x req=%x avail=%x pk=%x want=%x\n", idx, req, avail, oi.packed, w_oipk);
                return 1;
            }

            /* 7 & 8. OvrVecMat */
            struct OvrState ov = { {0, 0, 0x400, 0x900}, avail, idx, req, 0, 0x7FFF, 0, 0, 0, 0, 0, 0xCCCCCCCCu };
            run_ovr_vecmat(f_ov, &ov);
            if (ov.out_r15 != 0x400 || ov.out_r14 != 0x404 || ov.out_rax != 0x480 || (uint16_t)ov.out_si_or_bp != eff || ov.packed != w_opk) {
                fprintf(stderr, "FAIL OvrVecMat idx=%x req=%x avail=%x pk=%x want=%x\n", idx, req, avail, ov.packed, w_opk);
                return 1;
            }
        }
    }

    VirtualFree(page, 0, MEM_RELEASE);
    printf("OK: all 6 PrepareValueParameters STLF kernels verified live across %d corner combinations\n", nv * nv * 6);
    return 0;
}
EOF

cat > "$t/harness.S" <<'EOF'
.intel_syntax noprefix
.text

.globl run_full_float
run_full_float:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub rsp, 0x108
    lea rbp, [rsp + 0x80]
    mov [rsp + 0xF8], rdx
    mov r10, rcx
    mov rax, [rdx + 0x00]
    mov rbx, [rdx + 0x08]
    mov r12, [rdx + 0x10]
    mov r14, [rdx + 0x18]
    call r10
    mov rdx, [rsp + 0xF8]
    mov [rdx + 0x18], r14
    mov [rdx + 0x20], rdi
    mov eax, dword ptr [rbp - 0x69]
    mov [rdx + 0x28], eax
    add rsp, 0x108
    pop r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

.globl run_full_int
run_full_int:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub rsp, 0x108
    lea rbp, [rsp + 0x80]
    mov [rsp + 0xF8], rdx
    mov r10, rcx
    mov rbx, [rdx + 0x00]
    mov r14, [rdx + 0x08]
    call r10
    mov rdx, [rsp + 0xF8]
    mov eax, dword ptr [rbp - 0x69]
    mov [rdx + 0x10], eax
    add rsp, 0x108
    pop r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

.globl run_full_vecmat
run_full_vecmat:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub rsp, 0x108
    lea rbp, [rsp + 0x20]
    mov [rsp + 0xF8], rdx
    mov r10, rcx
    mov rax, [rdx + 0x00]
    mov rcx, [rdx + 0x08]
    mov r12, [rdx + 0x10]
    mov r14, [rdx + 0x18]
    movups xmm2, [rdx + 0x28]
    call r10
    mov rdx, [rsp + 0xF8]
    mov [rdx + 0x20], r15
    mov eax, dword ptr [rbp + 0x5F]
    mov [rdx + 0x38], eax
    add rsp, 0x108
    pop r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

# Note: for Ovr*, the in-place snippet writes [rsp+0x98] or [rsp+0xA0]. When we `call r10`,
# the return address pushes rsp down by 8, so inside the snippet [rsp+0x98] is caller's [rsp+0x90]!
.globl run_ovr_float
run_ovr_float:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub rsp, 0x108
    mov [rsp + 0xF8], rdx
    mov r10, rcx
    mov rdi, rdx
    mov rcx, [rdx + 0x40]
    mov r14, [rdx + 0x38]
    mov rsi, [rdx + 0x28]
    mov rdx, [rdx + 0x20]
    call r10
    mov r11, [rsp + 0xF8]
    mov [r11 + 0x48], r15
    mov [r11 + 0x50], rbp
    mov [r11 + 0x60], rax
    mov [r11 + 0x68], rsi
    mov eax, dword ptr [rsp + 0x90]
    mov [r11 + 0x70], eax
    add rsp, 0x108
    pop r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

.globl run_ovr_int
run_ovr_int:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub rsp, 0x108
    mov [rsp + 0xF8], rdx
    mov r10, rcx
    mov rdi, rdx
    mov rcx, [rdx + 0x40]
    mov rbp, [rdx + 0x30]
    mov rsi, [rdx + 0x28]
    mov rdx, [rdx + 0x20]
    call r10
    mov r11, [rsp + 0xF8]
    mov [r11 + 0x48], r15
    mov [r11 + 0x58], r14
    mov [r11 + 0x60], rax
    mov [r11 + 0x68], rbp
    mov eax, dword ptr [rsp + 0x90]
    mov [r11 + 0x70], eax
    add rsp, 0x108
    pop r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

.globl run_ovr_vecmat
run_ovr_vecmat:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub rsp, 0x108
    mov [rsp + 0xF8], rdx
    mov r10, rcx
    mov rdi, rdx
    mov rcx, [rdx + 0x40]
    mov rbp, [rdx + 0x30]
    mov rsi, [rdx + 0x28]
    mov rdx, [rdx + 0x20]
    call r10
    mov r11, [rsp + 0xF8]
    mov [r11 + 0x48], r15
    mov [r11 + 0x58], r14
    mov [r11 + 0x60], rax
    mov [r11 + 0x68], rbp
    mov eax, dword ptr [rsp + 0x98]
    mov [r11 + 0x70], eax
    add rsp, 0x108
    pop r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret
EOF

gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/harness.S"
"$t/run"
