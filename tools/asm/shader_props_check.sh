#!/bin/bash
# Checks UnityShaderPatches (PropertyLocationFrom + GetFloat/GetInt/GetVector/GetMatrix):
# 1. shader_props.s assembles with 0 relocations.
# 2. All 5 original entry slices match UnityPlayer.dll at their exact RVAs and caves + slot offsets
#    in UnityShaderPatches.cs match assembled bytes byte-for-byte.
# 3. Exhaustive native execution of all 5 caves across every branch (invalid -1, all 4 builtin tags,
#    local hit, global hit, local-shadows-global, negative offset -> NULL ptr, not found) verifying
#    full 24-byte PropertyLocation (including zeroed padding bytes 20..23), rax == out, and ABI regs.
# usage: shader_props_check.sh [path to UnityPlayer.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/sp.o" "$here/shader_props.s"
relocs=$(objdump -r "$t/sp.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: shader_props.s produced relocations"; objdump -r "$t/sp.o"; exit 1; }
objcopy -O binary -j .text "$t/sp.o" "$t/sp.bin"
nm "$t/sp.o" > "$t/sp.nm"

as --64 -o "$t/fp.o" "$here/find_prop_index.s"
objcopy -O binary -j .text "$t/fp.o" "$t/fp.bin"
nm "$t/fp.o" > "$t/fp.nm"

"$py" - "$here/../../Client/NativePatches/UnityShaderPatches.cs" "$dll" "$t/sp.bin" "$t/sp.nm" "$t/fp.bin" "$t/fp.nm" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs, dll_path, sp_bin, sp_nm, fp_bin, fp_nm, out_h = sys.argv[1:]

def load_syms(path):
    s = {}
    for line in open(path, encoding='utf-8'):
        p = line.split()
        if len(p) == 3:
            s[p[2]] = int(p[0], 16)
    return s

sp_syms = load_syms(sp_nm)
fp_syms = load_syms(fp_nm)
sp_raw = open(sp_bin, 'rb').read()
fp_raw = open(fp_bin, 'rb').read()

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

assert 'NativePatchEngine.BytePatch' in src and 'VirtualProtect' not in src, 'UnityShaderPatches.cs must use NativePatchEngine.BytePatch exclusively'

def extract_arr(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing byte[] {name} in UnityShaderPatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+long\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f'missing const {name} in UnityShaderPatches.cs'
    return int(m.group(1), 16)

def extract_slots(name):
    m = re.search(rf'{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing {name} in UnityShaderPatches.cs'
    return [(int(a, 16), int(b, 16)) for a, b in re.findall(r'\(\s*0x([0-9A-Fa-f]+)\s*,\s*0x([0-9A-Fa-f]+)\s*\)', m.group(1))]

# Verify PropertyLocationFrom
assert extract_const('PropertyLocationFromRva') == 0x667A70
plf_asm = sp_raw[sp_syms['prop_loc_from']:sp_syms['prop_loc_from_end']]
plf_slot = sp_syms['prop_loc_from_slot_tbl'] - sp_syms['prop_loc_from']
assert extract_arr('PropertyLocationFromOriginal') == read_rva(0x667A70, 20), 'PropertyLocationFrom original mismatch'
assert extract_arr('PropertyLocationFromRoutine') == plf_asm, 'PropertyLocationFrom cave mismatch'
assert extract_slots('PropertyLocationFromSlots') == [(plf_slot, 0x1CEC100)], 'PropertyLocationFrom slots mismatch'

# Verify GetShaderPropOriginal matches all 4 RVAs in UnityPlayer.dll
gorig = extract_arr('GetShaderPropOriginal')
assert len(gorig) == 15
for rva in (0x667B20, 0x667D10, 0x667F10, 0x668110):
    assert read_rva(rva, 15) == gorig, f'Get* entry at {hex(rva)} mismatch'

specs = [
    ('GetFloatProp',  'get_float',  0x667B20, 0x198A114),
    ('GetIntProp',    'get_int',    0x667D10, 0x198A110),
    ('GetVectorProp', 'get_vector', 0x667F10, 0x1CFF408),
    ('GetMatrixProp', 'get_matrix', 0x668110, 0x1BFFAC0),
]

with open(out_h, 'w', encoding='utf-8') as f:
    f.write(f'static const unsigned char plf_code[{len(plf_asm)}] = {{{",".join(str(b) for b in plf_asm)}}};\n')
    f.write(f'#define PLF_SLOT_TBL {plf_slot}\n')
    fp_sse2 = fp_raw[fp_syms['find_prop_sse2']:fp_syms['find_prop_sse2_end']]
    f.write(f'static const unsigned char fp_code[{len(fp_sse2)}] = {{{",".join(str(b) for b in fp_sse2)}}};\n')
    for field, sym, rva, def_rva in specs:
        assert extract_const(field + 'Rva') == rva, f'{field}Rva mismatch'
        base = sp_syms[sym]
        asm_b = sp_raw[base:sp_syms[sym + '_end']]
        s_plf = sp_syms[sym + '_slot_prop_loc'] - base
        s_fp  = sp_syms[sym + '_slot_find_prop'] - base
        s_def = sp_syms[sym + '_slot_def'] - base
        assert extract_arr(field + 'Routine') == asm_b, f'{field} cave mismatch'
        assert extract_slots(field + 'Slots') == [(s_plf, 0x667A70), (s_fp, 0x46E10), (s_def, def_rva)], f'{field} slots mismatch'
        f.write(f'static const unsigned char {sym}_code[{len(asm_b)}] = {{{",".join(str(b) for b in asm_b)}}};\n')
        f.write(f'#define {sym.upper()}_SLOT_PLF {s_plf}\n')
        f.write(f'#define {sym.upper()}_SLOT_FP {s_fp}\n')
        f.write(f'#define {sym.upper()}_SLOT_DEF {s_def}\n')

print('bytes OK: PropertyLocationFrom (20B/192B) + GetFloat/Int/Vector/Matrix (15B/344B) + safe-patch match DLL & UnityShaderPatches.cs')
EOF

cat > "$t/harness.S" <<'EOF'
.intel_syntax noprefix
.text
# call_plf(void *fn, void *out, void *builtins, int32_t nameId, uint64_t *regs_out) -> void*
# regs_out: [0..7] rbx..r15, [8] rsp delta, [9..28] xmm6..xmm15 (lo, hi)
.globl call_plf
call_plf:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub rsp, 0xD8
    movdqu [rsp + 0x30], xmm6;  movdqu [rsp + 0x40], xmm7
    movdqu [rsp + 0x50], xmm8;  movdqu [rsp + 0x60], xmm9
    movdqu [rsp + 0x70], xmm10; movdqu [rsp + 0x80], xmm11
    movdqu [rsp + 0x90], xmm12; movdqu [rsp + 0xA0], xmm13
    movdqu [rsp + 0xB0], xmm14; movdqu [rsp + 0xC0], xmm15
    mov rax, rcx
    mov rcx, rdx
    mov rdx, r8
    mov r8d, r9d
    mov r9, [rsp + 0xD8 + 0x40 + 0x28]
    mov [rsp + 0x20], r9
    mov [rsp + 0x28], rsp
    mov r10, 0x030405060708090A
    mov r11, 0x1213141516171819
    mov rbx, 0x0101010101010101
    movq xmm2, r11
    movq xmm6,  r10; punpcklqdq xmm6,  xmm2; add r10, rbx
    movq xmm7,  r10; punpcklqdq xmm7,  xmm2; add r10, rbx
    movq xmm8,  r10; punpcklqdq xmm8,  xmm2; add r10, rbx
    movq xmm9,  r10; punpcklqdq xmm9,  xmm2; add r10, rbx
    movq xmm10, r10; punpcklqdq xmm10, xmm2; add r10, rbx
    movq xmm11, r10; punpcklqdq xmm11, xmm2; add r10, rbx
    movq xmm12, r10; punpcklqdq xmm12, xmm2; add r10, rbx
    movq xmm13, r10; punpcklqdq xmm13, xmm2; add r10, rbx
    movq xmm14, r10; punpcklqdq xmm14, xmm2; add r10, rbx
    movq xmm15, r10; punpcklqdq xmm15, xmm2
    mov rbx, 0x1111222233334444
    mov rbp, 0x2222333344445555
    mov rsi, 0x3333444455556666
    mov rdi, 0x4444555566667777
    mov r12, 0x5555666677778888
    mov r13, 0x6666777788889999
    mov r14, 0x777788889999aaaa
    mov r15, 0x88889999aaaabbbb
    call rax
    mov r10, [rsp + 0x20]
    mov [r10 + 0x00], rbx; mov [r10 + 0x08], rbp; mov [r10 + 0x10], rsi; mov [r10 + 0x18], rdi
    mov [r10 + 0x20], r12; mov [r10 + 0x28], r13; mov [r10 + 0x30], r14; mov [r10 + 0x38], r15
    mov r11, [rsp + 0x28]; sub r11, rsp; mov [r10 + 0x40], r11
    movdqu [r10 + 0x48], xmm6;  movdqu [r10 + 0x58], xmm7
    movdqu [r10 + 0x68], xmm8;  movdqu [r10 + 0x78], xmm9
    movdqu [r10 + 0x88], xmm10; movdqu [r10 + 0x98], xmm11
    movdqu [r10 + 0xA8], xmm12; movdqu [r10 + 0xB8], xmm13
    movdqu [r10 + 0xC8], xmm14; movdqu [r10 + 0xD8], xmm15
    movdqu xmm6,  [rsp + 0x30]; movdqu xmm7,  [rsp + 0x40]
    movdqu xmm8,  [rsp + 0x50]; movdqu xmm9,  [rsp + 0x60]
    movdqu xmm10, [rsp + 0x70]; movdqu xmm11, [rsp + 0x80]
    movdqu xmm12, [rsp + 0x90]; movdqu xmm13, [rsp + 0xA0]
    movdqu xmm14, [rsp + 0xB0]; movdqu xmm15, [rsp + 0xC0]
    add rsp, 0xD8
    pop r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

# call_get(void *fn, void *out, void *local, void *global, int32_t nameId, void *builtins, uint64_t *regs_out) -> void*
.globl call_get
call_get:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub rsp, 0xE8
    movdqu [rsp + 0x40], xmm6;  movdqu [rsp + 0x50], xmm7
    movdqu [rsp + 0x60], xmm8;  movdqu [rsp + 0x70], xmm9
    movdqu [rsp + 0x80], xmm10; movdqu [rsp + 0x90], xmm11
    movdqu [rsp + 0xA0], xmm12; movdqu [rsp + 0xB0], xmm13
    movdqu [rsp + 0xC0], xmm14; movdqu [rsp + 0xD0], xmm15
    mov rax, rcx
    mov rcx, rdx
    mov rdx, r8
    mov r8, r9
    mov r9d, dword ptr [rsp + 0xE8 + 0x40 + 0x28]   # arg5: nameId
    mov r10, qword ptr [rsp + 0xE8 + 0x40 + 0x30]   # arg6: builtins
    mov r11, qword ptr [rsp + 0xE8 + 0x40 + 0x38]   # arg7: regs_out
    mov [rsp + 0x20], r10                           # 5th arg for Get*
    mov [rsp + 0x30], r11
    mov [rsp + 0x38], rsp
    mov r10, 0x030405060708090A
    mov r11, 0x1213141516171819
    mov rbx, 0x0101010101010101
    movq xmm2, r11
    movq xmm6,  r10; punpcklqdq xmm6,  xmm2; add r10, rbx
    movq xmm7,  r10; punpcklqdq xmm7,  xmm2; add r10, rbx
    movq xmm8,  r10; punpcklqdq xmm8,  xmm2; add r10, rbx
    movq xmm9,  r10; punpcklqdq xmm9,  xmm2; add r10, rbx
    movq xmm10, r10; punpcklqdq xmm10, xmm2; add r10, rbx
    movq xmm11, r10; punpcklqdq xmm11, xmm2; add r10, rbx
    movq xmm12, r10; punpcklqdq xmm12, xmm2; add r10, rbx
    movq xmm13, r10; punpcklqdq xmm13, xmm2; add r10, rbx
    movq xmm14, r10; punpcklqdq xmm14, xmm2; add r10, rbx
    movq xmm15, r10; punpcklqdq xmm15, xmm2
    mov rbx, 0x1111222233334444
    mov rbp, 0x2222333344445555
    mov rsi, 0x3333444455556666
    mov rdi, 0x4444555566667777
    mov r12, 0x5555666677778888
    mov r13, 0x6666777788889999
    mov r14, 0x777788889999aaaa
    mov r15, 0x88889999aaaabbbb
    call rax
    mov r10, [rsp + 0x30]
    mov [r10 + 0x00], rbx; mov [r10 + 0x08], rbp; mov [r10 + 0x10], rsi; mov [r10 + 0x18], rdi
    mov [r10 + 0x20], r12; mov [r10 + 0x28], r13; mov [r10 + 0x30], r14; mov [r10 + 0x38], r15
    mov r11, [rsp + 0x38]; sub r11, rsp; mov [r10 + 0x40], r11
    movdqu [r10 + 0x48], xmm6;  movdqu [r10 + 0x58], xmm7
    movdqu [r10 + 0x68], xmm8;  movdqu [r10 + 0x78], xmm9
    movdqu [r10 + 0x88], xmm10; movdqu [r10 + 0x98], xmm11
    movdqu [r10 + 0xA8], xmm12; movdqu [r10 + 0xB8], xmm13
    movdqu [r10 + 0xC8], xmm14; movdqu [r10 + 0xD8], xmm15
    movdqu xmm6,  [rsp + 0x40]; movdqu xmm7,  [rsp + 0x50]
    movdqu xmm8,  [rsp + 0x60]; movdqu xmm9,  [rsp + 0x70]
    movdqu xmm10, [rsp + 0x80]; movdqu xmm11, [rsp + 0x90]
    movdqu xmm12, [rsp + 0xA0]; movdqu xmm13, [rsp + 0xB0]
    movdqu xmm14, [rsp + 0xC0]; movdqu xmm15, [rsp + 0xD0]
    add rsp, 0xE8
    pop r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret
EOF

cat > "$t/run.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "bytes.h"

struct PropertyLocation {
    const void *ptr;
    int32_t offset;
    int32_t count;
    int32_t source;
    uint32_t pad;
};
_Static_assert(sizeof(struct PropertyLocation) == 24, "PropertyLocation size 24");

struct FakeBuiltinTable {
    uint8_t pad0[0x60];
    uint16_t *vecCounts;
    uint8_t pad1[0x38];
    uint16_t *matCounts;
};
_Static_assert(offsetof(struct FakeBuiltinTable, vecCounts) == 0x60, "vecCounts+0x60");
_Static_assert(offsetof(struct FakeBuiltinTable, matCounts) == 0xA0, "matCounts+0xA0");

struct FakeSheet {
    uint8_t   pad0[0x10];
    int32_t  *names;       /* +0x10 */
    uint8_t   pad1[0x18];
    uint64_t *infos;       /* +0x30 */
    uint8_t   pad2[0x18];
    uint8_t  *values;      /* +0x50 */
    uint8_t   pad3[0x18];
    int64_t   offsets[8];  /* +0x70 */
    int32_t   baseFloat;   /* +0xB0 */
    int32_t   padB4;
    int32_t   baseInt;     /* +0xB8 */
    int32_t   padBC;
    int32_t   baseVector;  /* +0xC0 */
    int32_t   padC4;
    int32_t   baseMatrix;  /* +0xC8 */
};
_Static_assert(offsetof(struct FakeSheet, names) == 0x10, "names");
_Static_assert(offsetof(struct FakeSheet, infos) == 0x30, "infos");
_Static_assert(offsetof(struct FakeSheet, values) == 0x50, "values");
_Static_assert(offsetof(struct FakeSheet, offsets) == 0x70, "offsets");
_Static_assert(offsetof(struct FakeSheet, baseFloat) == 0xB0, "baseFloat");
_Static_assert(offsetof(struct FakeSheet, baseInt) == 0xB8, "baseInt");
_Static_assert(offsetof(struct FakeSheet, baseVector) == 0xC0, "baseVector");
_Static_assert(offsetof(struct FakeSheet, baseMatrix) == 0xC8, "baseMatrix");

extern void *call_plf(void *fn, void *out, void *builtins, int32_t nameId, uint64_t *regs_out);
extern void *call_get(void *fn, void *out, void *local, void *global, int32_t nameId, void *builtins, uint64_t *regs_out);

static int check_regs(const char *label, const uint64_t regs[29])
{
    static const uint64_t want[9] = {
        0x1111222233334444ULL, 0x2222333344445555ULL,
        0x3333444455556666ULL, 0x4444555566667777ULL,
        0x5555666677778888ULL, 0x6666777788889999ULL,
        0x777788889999aaaaULL, 0x88889999aaaabbbbULL, 0ULL
    };
    for (int i = 0; i < 9; i++) {
        if (regs[i] != want[i]) {
            fprintf(stderr, "FAIL [%s]: reg[%d]=%#llx want %#llx\n",
                    label, i, (unsigned long long)regs[i], (unsigned long long)want[i]);
            return 1;
        }
    }
    uint64_t lo = 0x030405060708090AULL;
    const uint64_t hi = 0x1213141516171819ULL;
    for (int xi = 0; xi < 10; xi++) {
        if (regs[9 + xi * 2] != lo || regs[10 + xi * 2] != hi) {
            fprintf(stderr, "FAIL [%s]: xmm%d clobbered\n", label, 6 + xi);
            return 1;
        }
        lo += 0x0101010101010101ULL;
    }
    return 0;
}

static int check_loc(const char *label, void *ret, const struct PropertyLocation *got,
                     const void *wptr, int32_t woff, int32_t wcnt, int32_t wsrc)
{
    if (ret != got || got->ptr != wptr || got->offset != woff || got->count != wcnt ||
        got->source != wsrc || got->pad != 0) {
        fprintf(stderr, "FAIL [%s]: ret=%p out=%p ptr=%p(want %p) off=%d(want %d) cnt=%d(want %d) src=%d(want %d) pad=%#x\n",
                label, ret, (const void *)got, got->ptr, wptr, got->offset, woff, got->count, wcnt, got->source, wsrc, got->pad);
        return 1;
    }
    return 0;
}

static uint64_t pack_info(uint32_t rel_off, uint32_t cnt)
{
    return ((uint64_t)(cnt & 0xFFFFFu) << 20) | (rel_off & 0xFFFFFu);
}

int main(void)
{
    uint16_t vec_cnts[16] = { 1, 2, 3, 4, 8, 16, 32, 64 };
    uint16_t mat_cnts[16] = { 1, 5, 7, 9, 11, 13, 15, 17 };
    struct FakeBuiltinTable tbl;
    memset(&tbl, 0, sizeof tbl);
    tbl.vecCounts = vec_cnts;
    tbl.matCounts = mat_cnts;
    struct FakeBuiltinTable *tbl_global = &tbl;

    uint8_t builtins[0x2000];
    uint8_t def_float[4], def_int[4], def_vec[16], def_mat[64];

    uint8_t *page = (uint8_t *)VirtualAlloc(NULL, 8192, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    uint8_t *fn_fp  = page + 0x000;
    uint8_t *fn_plf = page + 0x200;
    uint8_t *fn_gf  = page + 0x400;
    uint8_t *fn_gi  = page + 0x600;
    uint8_t *fn_gv  = page + 0x800;
    uint8_t *fn_gm  = page + 0xA00;

    memcpy(fn_fp,  fp_code, sizeof fp_code);
    memcpy(fn_plf, plf_code, sizeof plf_code);
    *(uint64_t *)(fn_plf + PLF_SLOT_TBL) = (uint64_t)&tbl_global;

    memcpy(fn_gf, get_float_code, sizeof get_float_code);
    *(uint64_t *)(fn_gf + GET_FLOAT_SLOT_PLF) = (uint64_t)fn_plf;
    *(uint64_t *)(fn_gf + GET_FLOAT_SLOT_FP)  = (uint64_t)fn_fp;
    *(uint64_t *)(fn_gf + GET_FLOAT_SLOT_DEF) = (uint64_t)def_float;

    memcpy(fn_gi, get_int_code, sizeof get_int_code);
    *(uint64_t *)(fn_gi + GET_INT_SLOT_PLF) = (uint64_t)fn_plf;
    *(uint64_t *)(fn_gi + GET_INT_SLOT_FP)  = (uint64_t)fn_fp;
    *(uint64_t *)(fn_gi + GET_INT_SLOT_DEF) = (uint64_t)def_int;

    memcpy(fn_gv, get_vector_code, sizeof get_vector_code);
    *(uint64_t *)(fn_gv + GET_VECTOR_SLOT_PLF) = (uint64_t)fn_plf;
    *(uint64_t *)(fn_gv + GET_VECTOR_SLOT_FP)  = (uint64_t)fn_fp;
    *(uint64_t *)(fn_gv + GET_VECTOR_SLOT_DEF) = (uint64_t)def_vec;

    memcpy(fn_gm, get_matrix_code, sizeof get_matrix_code);
    *(uint64_t *)(fn_gm + GET_MATRIX_SLOT_PLF) = (uint64_t)fn_plf;
    *(uint64_t *)(fn_gm + GET_MATRIX_SLOT_FP)  = (uint64_t)fn_fp;
    *(uint64_t *)(fn_gm + GET_MATRIX_SLOT_DEF) = (uint64_t)def_mat;

    DWORD oldp;
    VirtualProtect(page, 8192, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), page, 8192);

    struct PropertyLocation out;
    uint64_t regs[29];
    int failed = 0;

    /* 1. Direct PropertyLocationFrom tests (all 4 top-2-bit tag cases) */
    memset(&out, 0xCC, sizeof out);
    void *r = call_plf(fn_plf, &out, builtins, 0x00000003, regs);
    failed |= check_regs("plf tag 0", regs) | check_loc("plf tag 0", r, &out, NULL, 3, 0, 2);

    memset(&out, 0xCC, sizeof out);
    r = call_plf(fn_plf, &out, builtins, 0x40000005, regs);
    failed |= check_regs("plf vec", regs) | check_loc("plf vec", r, &out, builtins + 4 + 5 * 16, 5, vec_cnts[5], 2);

    memset(&out, 0xCC, sizeof out);
    r = call_plf(fn_plf, &out, builtins, (int32_t)0x80000004u, regs);
    failed |= check_regs("plf mat", regs) | check_loc("plf mat", r, &out, builtins + 0x7B4 + 4 * 64, 4, mat_cnts[4], 2);

    memset(&out, 0xCC, sizeof out);
    r = call_plf(fn_plf, &out, builtins, (int32_t)0xC0000003u, regs);
    failed |= check_regs("plf tex", regs) | check_loc("plf tex", r, &out, builtins + 0xCF4 + 3 * 24, 3, 1, 2);

    /* 2. Build local and global sheets covering all 4 types (0=float, 1=int, 2=vector, 3=matrix) */
    int32_t l_names[12] = { 10, 20, 30,  11, 21, 31,  12, 22, 32,  13, 23, 33 };
    uint64_t l_infos[12];
    int32_t g_names[12] = { 20, 40, 50,  21, 41, 51,  22, 42, 52,  23, 43, 53 };
    uint64_t g_infos[12];
    for (int t = 0; t < 4; t++) {
        l_infos[t * 3 + 0] = pack_info(16, 1 + t);   /* local normal hit */
        l_infos[t * 3 + 1] = pack_info(32, 2 + t);   /* local shadows global */
        l_infos[t * 3 + 2] = pack_info(4, 3 + t);    /* will be negative when baseOff == -10 */
        g_infos[t * 3 + 0] = pack_info(64, 9 + t);   /* shadowed by local */
        g_infos[t * 3 + 1] = pack_info(80, 4 + t);   /* global normal hit */
        g_infos[t * 3 + 2] = pack_info(2, 5 + t);    /* global negative when baseOff == -10 */
    }
    uint8_t l_vals[256], g_vals[256];
    struct FakeSheet local, global;
    memset(&local, 0, sizeof local);
    memset(&global, 0, sizeof global);
    local.names = l_names; local.infos = l_infos; local.values = l_vals;
    global.names = g_names; global.infos = g_infos; global.values = g_vals;
    for (int t = 0; t <= 4; t++) { local.offsets[t] = t * 3; global.offsets[t] = t * 3; }
    local.baseFloat = 100; local.baseInt = 110; local.baseVector = 120; local.baseMatrix = 130;
    global.baseFloat = 200; global.baseInt = 210; global.baseVector = 220; global.baseMatrix = 230;

    void *fns[4] = { fn_gf, fn_gi, fn_gv, fn_gm };
    void *defs[4] = { def_float, def_int, def_vec, def_mat };
    int32_t lbases[4] = { 100, 110, 120, 130 };
    int32_t gbases[4] = { 200, 210, 220, 230 };
    const char *tnames[4] = { "GetFloat", "GetInt", "GetVector", "GetMatrix" };

    for (int t = 0; t < 4; t++) {
        /* invalid nameId == -1 */
        memset(&out, 0xCC, sizeof out);
        r = call_get(fns[t], &out, &local, &global, -1, builtins, regs);
        failed |= check_regs(tnames[t], regs) | check_loc(tnames[t], r, &out, defs[t], -1, 1, 3);

        /* builtin vector / matrix / tex tail-call */
        memset(&out, 0xCC, sizeof out);
        r = call_get(fns[t], &out, &local, &global, 0x40000002, builtins, regs);
        failed |= check_regs(tnames[t], regs) | check_loc(tnames[t], r, &out, builtins + 4 + 2 * 16, 2, vec_cnts[2], 2);

        memset(&out, 0xCC, sizeof out);
        r = call_get(fns[t], &out, &local, &global, (int32_t)0x80000003u, builtins, regs);
        failed |= check_regs(tnames[t], regs) | check_loc(tnames[t], r, &out, builtins + 0x7B4 + 3 * 64, 3, mat_cnts[3], 2);

        memset(&out, 0xCC, sizeof out);
        r = call_get(fns[t], &out, &local, &global, (int32_t)0xC0000001u, builtins, regs);
        failed |= check_regs(tnames[t], regs) | check_loc(tnames[t], r, &out, builtins + 0xCF4 + 24, 1, 1, 2);

        /* local hit */
        memset(&out, 0xCC, sizeof out);
        r = call_get(fns[t], &out, &local, &global, 10 + t, builtins, regs);
        failed |= check_regs(tnames[t], regs) | check_loc(tnames[t], r, &out, l_vals + lbases[t] + 16, lbases[t] + 16, 1 + t, 0);

        /* local shadows global */
        memset(&out, 0xCC, sizeof out);
        r = call_get(fns[t], &out, &local, &global, 20 + t, builtins, regs);
        failed |= check_regs(tnames[t], regs) | check_loc(tnames[t], r, &out, l_vals + lbases[t] + 32, lbases[t] + 32, 2 + t, 0);

        /* global hit */
        memset(&out, 0xCC, sizeof out);
        r = call_get(fns[t], &out, &local, &global, 40 + t, builtins, regs);
        failed |= check_regs(tnames[t], regs) | check_loc(tnames[t], r, &out, g_vals + gbases[t] + 80, gbases[t] + 80, 4 + t, 1);

        /* not found in either */
        memset(&out, 0xCC, sizeof out);
        r = call_get(fns[t], &out, &local, &global, 999, builtins, regs);
        failed |= check_regs(tnames[t], regs) | check_loc(tnames[t], r, &out, defs[t], -1, 1, 4);
    }

    /* 3. Negative offset (relOff + baseOff < 0) -> ptr == NULL, offset preserved as signed negative */
    local.baseFloat = -10; local.baseInt = -10; local.baseVector = -10; local.baseMatrix = -10;
    global.baseFloat = -10; global.baseInt = -10; global.baseVector = -10; global.baseMatrix = -10;
    for (int t = 0; t < 4; t++) {
        memset(&out, 0xCC, sizeof out);
        r = call_get(fns[t], &out, &local, &global, 30 + t, builtins, regs);
        failed |= check_regs("neg local", regs) | check_loc("neg local", r, &out, NULL, -6, 3 + t, 0);

        memset(&out, 0xCC, sizeof out);
        r = call_get(fns[t], &out, &local, &global, 50 + t, builtins, regs);
        failed |= check_regs("neg global", regs) | check_loc("neg global", r, &out, NULL, -8, 5 + t, 1);
    }

    VirtualFree(page, 0, MEM_RELEASE);
    if (!failed) printf("OK: PropertyLocationFrom + GetFloat/Int/Vector/Matrix all branches, 24B layout, and ABI passed\n");
    return failed;
}
EOF

gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/harness.S"
"$t/run"
