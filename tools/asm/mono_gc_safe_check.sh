#!/bin/bash
# Checks MonoRuntimePatches (4 cooperative-GC safe-region fast paths):
# 1. mono_gc_safe.s assembles with 0 relocations to exact sizes (39B+144B, 55B, 25B, 31B+56B).
# 2. All 4 originals match mono-2.0-bdwgc.dll (none overwrite any `call` return address), all 6 byte
#    arrays in MonoRuntimePatches.cs match assembled bytes, and every RIP-relative RVA resolves cleanly.
# 3. Live executable test exercises all 4 routines under policy == 1 (leaf early return + ABI regs)
#    and policy == 2 / 3 (full slow-path continuation & Win32 TLS lookup).
# usage: mono_gc_safe_check.sh [path to mono-2.0-bdwgc.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/r.o" "$here/mono_gc_safe.s"
relocs=$(objdump -r "$t/r.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: mono_gc_safe.s produced relocations"; objdump -r "$t/r.o"; exit 1; }
objcopy -O binary -j .text "$t/r.o" "$t/asm.bin"
nm "$t/r.o" > "$t/nm.txt"

"$py" - "$here/../../Client/NativePatches/MonoRuntimePatches.cs" "$dll" "$t/asm.bin" "$t/nm.txt" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs, dll_path, asm_path, nm_path, out_h = sys.argv[1:]
syms = {}
for line in open(nm_path, encoding='utf-8'):
    p = line.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

raw = open(asm_path, 'rb').read()
def slice_sym(a, b): return raw[syms[a]:syms[b]]

eu   = slice_sym('gc_enter_unbal', 'gc_enter_unbal_end')
eus  = slice_sym('gc_enter_unbal_slow', 'gc_enter_unbal_slow_end')
ei   = slice_sym('gc_enter_info', 'gc_enter_info_end')
xi   = slice_sym('gc_exit_internal', 'gc_exit_internal_end')
xu   = slice_sym('gc_exit_unbal', 'gc_exit_unbal_end')
xus  = slice_sym('gc_exit_unbal_slow', 'gc_exit_unbal_slow_end')

assert (len(eu), len(eus), len(ei), len(xi), len(xu), len(xus)) == (39, 144, 55, 25, 31, 56)
assert syms['gc_enter_unbal_slow_slot']   - syms['gc_enter_unbal']      == 0x18
assert syms['gc_enter_unbal_inited_slot'] - syms['gc_enter_unbal_slow'] == 0x70
assert syms['gc_enter_unbal_name_slot']   - syms['gc_enter_unbal_slow'] == 0x78
assert syms['gc_enter_unbal_tlskey_slot'] - syms['gc_enter_unbal_slow'] == 0x80
assert syms['gc_enter_unbal_target_slot'] - syms['gc_enter_unbal_slow'] == 0x88
assert syms['gc_exit_unbal_slow_slot']    - syms['gc_exit_unbal']       == 0x10
assert syms['gc_exit_unbal_name_slot']    - syms['gc_exit_unbal_slow']  == 0x28
assert syms['gc_exit_unbal_target_slot']  - syms['gc_exit_unbal_slow']  == 0x30

def check_rel(buf, base, off, tail, want, label):
    disp = struct.unpack_from('<i', buf, off)[0]
    got = base + off + tail + disp
    assert got == want, f'{label}: got 0x{got:X}, want 0x{want:X}'

# Check every RIP-relative RVA across all 4 functions.
check_rel(eu, 0x88110, 3, 4, 0xA15FC0, 'eu.policy')
check_rel(ei, 0x88190, 3, 4, 0xA15FC0, 'ei.policy')
check_rel(ei, 0x88190, 39, 4, 0x74A2F8, 'ei.cookie')
check_rel(xi, 0x884C0, 3, 4, 0xA15FC0, 'xi.policy')
check_rel(xu, 0x88790, 2, 5, 0xA15FC0, 'xu.policy')

src = open(cs, encoding='utf-8').read()
def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*(?:new\s+byte\[\]\s*)?\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing byte[] {name} in MonoRuntimePatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

d = open(dll_path, 'rb').read()
e = struct.unpack_from('<I', d, 0x3C)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
def read_rva(rva, sz):
    for s in range(n):
        vs, va, rs, rp = struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8)
        if va <= rva < va + vs:
            return d[rva - va + rp : rva - va + rp + sz]
    raise RuntimeError(f'RVA 0x{rva:X} not mapped')

for name, rva, sz, rep in [
    ('CoopGcEnterUnbal', 0x88110, 39, eu),
    ('CoopGcEnterInfo', 0x88190, 55, ei),
    ('CoopGcExitInternal', 0x884C0, 25, xi),
    ('CoopGcExitUnbal', 0x88790, 31, xu),
]:
    assert extract_array(name + 'Original') == read_rva(rva, sz), f'{name}Original differs from DLL'
    assert extract_array(name + 'Patched') == rep, f'{name}Patched differs from assembled bytes'
assert extract_array('CoopGcEnterUnbalSlowCave') == eus, 'CoopGcEnterUnbalSlowCave differs'
assert extract_array('CoopGcExitUnbalSlowCave') == xus, 'CoopGcExitUnbalSlowCave differs'

# Confirm untouched stock epilog immediately follows CoopGcExitUnbal (0x887AF..0x887B3).
assert read_rva(0x887AF, 5) == b'\x48\x83\xC4\x38\xC3', 'stock CoopGcExitUnbal epilog mismatch'

with open(out_h, 'w', encoding='utf-8') as f:
    for cname, b in [('eu_bytes', eu), ('eus_bytes', eus), ('ei_bytes', ei), ('xi_bytes', xi), ('xu_bytes', xu), ('xus_bytes', xus)]:
        f.write(f'static const unsigned char {cname}[{len(b)}] = {{%s}};\n' % ','.join(str(x) for x in b))
print('bytes OK: all 4 CoopGc originals match DLL (0 overwritten ret sites) + 6 arrays + 5 RIP RVAs verified')
EOF

cat > "$t/harness.S" <<'EOF'
.intel_syntax noprefix
.text
# call_fn2(void *fn, uint64_t a0, uint64_t a1, uint64_t *regs_out) -> uint64_t
.globl call_fn2
call_fn2:
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    sub rsp, 0x38
    mov rax, rcx
    mov rcx, rdx
    mov rdx, r8
    mov [rsp + 0x20], r9
    mov [rsp + 0x28], rsp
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
    mov [r10 + 0x00], rbx
    mov [r10 + 0x08], rbp
    mov [r10 + 0x10], rsi
    mov [r10 + 0x18], rdi
    mov [r10 + 0x20], r12
    mov [r10 + 0x28], r13
    mov [r10 + 0x30], r14
    mov [r10 + 0x38], r15
    mov r11, [rsp + 0x28]
    sub r11, rsp
    mov [r10 + 0x40], r11
    add rsp, 0x38
    pop r15
    pop r14
    pop r13
    pop r12
    pop rdi
    pop rsi
    pop rbp
    pop rbx
    ret

# Continuation appended right after gc_enter_info (offset +55):
# Captures rbx, rdi, ecx, [rsp+0x130]^rsp, returns 0x55AA1234, unwinds stock frame.
.globl ei_cont_start, ei_cont_end
.extern g_ei_cap
ei_cont_start:
    movabs r10, offset g_ei_cap
    mov [r10 + 0x00], rbx
    mov [r10 + 0x08], rdi
    mov [r10 + 0x10], rcx
    mov rax, [rsp + 0x130]
    xor rax, rsp
    mov [r10 + 0x18], rax
    mov qword ptr [r10 + 0x20], 1
    mov eax, 0x55AA1234
    mov rbx, [rsp + 0x170]
    add rsp, 0x140
    pop rdi
    pop rsi
    pop rbp
    ret
ei_cont_end:

# Continuation appended right after gc_exit_internal (offset +25):
# Captures rbx, rdx, ecx, unwinds stock frame (add rsp, 0x50; pop rbx; ret).
.globl xi_cont_start, xi_cont_end
.extern g_xi_cap
xi_cont_start:
    movabs r10, offset g_xi_cap
    mov [r10 + 0x00], rbx
    mov [r10 + 0x08], rdx
    mov [r10 + 0x10], rcx
    mov qword ptr [r10 + 0x18], 1
    add rsp, 0x50
    pop rbx
    ret
xi_cont_end:
EOF

cat > "$t/run.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "bytes.h"

extern uint64_t call_fn2(void *fn, uint64_t a0, uint64_t a1, uint64_t *regs_out);
extern uint8_t ei_cont_start[], ei_cont_end[];
extern uint8_t xi_cont_start[], xi_cont_end[];

uint64_t g_ei_cap[8];
uint64_t g_xi_cap[8];

static uint64_t g_eu_callee_ti, g_eu_callee_stack, g_eu_callee_name;
static int g_eu_callee_calls;
static uint64_t __attribute__((ms_abi)) fake_enter_info_callee(void *ti, uint64_t *info)
{
    g_eu_callee_calls++;
    g_eu_callee_ti = (uintptr_t)ti;
    g_eu_callee_stack = info[0];
    g_eu_callee_name = info[1];
    return 0x77778888ULL;
}

static uint64_t g_xu_callee_cookie, g_xu_callee_stack, g_xu_callee_name;
static int g_xu_callee_calls;
static void __attribute__((ms_abi)) fake_exit_internal_callee(void *cookie, uint64_t *info)
{
    g_xu_callee_calls++;
    g_xu_callee_cookie = (uintptr_t)cookie;
    g_xu_callee_stack = info[0];
    g_xu_callee_name = info[1];
}

static int check_regs(const char *label, const uint64_t regs[9])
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
    return 0;
}

static void patch_rel32(uint8_t *code, size_t disp_off, size_t tail, void *target)
{
    intptr_t diff = (intptr_t)target - (intptr_t)(code + disp_off + tail);
    int32_t d32 = (int32_t)diff;
    if ((intptr_t)d32 != diff) { fprintf(stderr, "FAIL: rel32 overflow\n"); exit(1); }
    memcpy(code + disp_off, &d32, 4);
}

int main(void)
{
    uint8_t *arena = (uint8_t *)VirtualAlloc(NULL, 64 * 1024, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!arena) { fprintf(stderr, "FAIL: VirtualAlloc\n"); return 1; }

    uint8_t *eu   = arena + 0x0000;
    uint8_t *eus  = arena + 0x0100;
    uint8_t *ei   = arena + 0x0200;
    uint8_t *xi   = arena + 0x0400;
    uint8_t *xu   = arena + 0x0600;
    uint8_t *xus  = arena + 0x0700;

    int8_t   *g_policy = (int8_t *)(arena + 0x1000);
    int32_t  *g_inited = (int32_t *)(arena + 0x1008);
    uint32_t *g_tlskey = (uint32_t *)(arena + 0x1010);
    uint64_t *g_cookie = (uint64_t *)(arena + 0x1018);
    char     *g_eu_name = (char *)(arena + 0x1040);
    char     *g_xu_name = (char *)(arena + 0x1080);
    strcpy(g_eu_name, "enter_unbal");
    strcpy(g_xu_name, "exit_unbal");
    *g_cookie = 0xDEADBEEFCAFEBABEULL;

    uint64_t v;
    memcpy(eu, eu_bytes, sizeof eu_bytes);
    memcpy(eus, eus_bytes, sizeof eus_bytes);
    patch_rel32(eu, 3, 4, g_policy);
    v = (uint64_t)(uintptr_t)eus; memcpy(eu + 0x18, &v, 8);
    v = (uint64_t)(uintptr_t)g_inited; memcpy(eus + 0x70, &v, 8);
    v = (uint64_t)(uintptr_t)g_eu_name; memcpy(eus + 0x78, &v, 8);
    v = (uint64_t)(uintptr_t)g_tlskey; memcpy(eus + 0x80, &v, 8);
    v = (uint64_t)(uintptr_t)&fake_enter_info_callee; memcpy(eus + 0x88, &v, 8);

    memcpy(ei, ei_bytes, sizeof ei_bytes);
    memcpy(ei + sizeof ei_bytes, ei_cont_start, (size_t)(ei_cont_end - ei_cont_start));
    patch_rel32(ei, 3, 4, g_policy);
    patch_rel32(ei, 39, 4, g_cookie);

    memcpy(xi, xi_bytes, sizeof xi_bytes);
    memcpy(xi + sizeof xi_bytes, xi_cont_start, (size_t)(xi_cont_end - xi_cont_start));
    patch_rel32(xi, 3, 4, g_policy);

    memcpy(xu, xu_bytes, sizeof xu_bytes);
    memcpy(xus, xus_bytes, sizeof xus_bytes);
    patch_rel32(xu, 2, 5, g_policy);
    v = (uint64_t)(uintptr_t)xus; memcpy(xu + 0x10, &v, 8);
    v = (uint64_t)(uintptr_t)g_xu_name; memcpy(xus + 0x28, &v, 8);
    v = (uint64_t)(uintptr_t)&fake_exit_internal_callee; memcpy(xus + 0x30, &v, 8);

    DWORD oldp;
    VirtualProtect(arena, 0x1000, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), arena, 0x1000);

    int failed = 0;
    uint64_t regs[9];

    /* 1. Fast path (policy == 1) for all 4 functions */
    *g_policy = 1;
    g_eu_callee_calls = 0; g_xu_callee_calls = 0;
    memset(g_ei_cap, 0, sizeof g_ei_cap);
    memset(g_xi_cap, 0, sizeof g_xi_cap);

    uint64_t r1 = call_fn2(eu, 0xAAA1, 0xBBB1, regs);
    if (r1 != 0 || g_eu_callee_calls != 0) { fprintf(stderr, "FAIL eu fast r=%#llx\n", (unsigned long long)r1); failed = 1; }
    failed |= check_regs("eu fast", regs);

    uint64_t r2 = call_fn2(ei, 0xAAA2, 0xBBB2, regs);
    if (r2 != 0 || g_ei_cap[4] != 0) { fprintf(stderr, "FAIL ei fast r=%#llx\n", (unsigned long long)r2); failed = 1; }
    failed |= check_regs("ei fast", regs);

    call_fn2(xi, 0xAAA3, 0xBBB3, regs);
    if (g_xi_cap[3] != 0) { fprintf(stderr, "FAIL xi fast\n"); failed = 1; }
    failed |= check_regs("xi fast", regs);

    call_fn2(xu, 0xAAA4, 0xBBB4, regs);
    if (g_xu_callee_calls != 0) { fprintf(stderr, "FAIL xu fast\n"); failed = 1; }
    failed |= check_regs("xu fast", regs);

    /* 2. Slow paths (policy == 2 and policy == 3) */
    for (int pol = 2; pol <= 3; pol++) {
        *g_policy = (int8_t)pol;

        /* eu slow: inited = 0 */
        *g_inited = 0; g_eu_callee_calls = 0;
        r1 = call_fn2(eu, 0x11110000ULL, 0, regs);
        if (r1 != 0x77778888ULL || g_eu_callee_calls != 1 || g_eu_callee_ti != 0 ||
            g_eu_callee_stack != 0x11110000ULL || g_eu_callee_name != (uintptr_t)g_eu_name) {
            fprintf(stderr, "FAIL eu slow inited=0 pol=%d\n", pol); failed = 1;
        }
        failed |= check_regs("eu slow inited=0", regs);

        /* eu slow: inited = 1 with real TLS */
        DWORD key = TlsAlloc();
        void *ti = (void *)0x0000777711112222ULL;
        TlsSetValue(key, ti);
        *g_inited = 1; *g_tlskey = key; g_eu_callee_calls = 0;
        r1 = call_fn2(eu, 0x22220000ULL, 0, regs);
        TlsFree(key);
        if (r1 != 0x77778888ULL || g_eu_callee_calls != 1 || g_eu_callee_ti != (uintptr_t)ti ||
            g_eu_callee_stack != 0x22220000ULL || g_eu_callee_name != (uintptr_t)g_eu_name) {
            fprintf(stderr, "FAIL eu slow TLS pol=%d\n", pol); failed = 1;
        }
        failed |= check_regs("eu slow TLS", regs);

        /* ei slow: falls into ei_cont with rbx=arg0, rdi=arg1, ecx=pol-1, cookie verified */
        memset(g_ei_cap, 0, sizeof g_ei_cap);
        r2 = call_fn2(ei, 0x33330000ULL, 0x44440000ULL, regs);
        if (r2 != 0x55AA1234ULL || g_ei_cap[4] != 1 || g_ei_cap[0] != 0x33330000ULL ||
            g_ei_cap[1] != 0x44440000ULL || g_ei_cap[2] != (uint64_t)(pol - 1) ||
            g_ei_cap[3] != *g_cookie) {
            fprintf(stderr, "FAIL ei slow pol=%d: r=%#llx cap=%#llx,%#llx,%#llx,%#llx\n",
                    pol, (unsigned long long)r2, (unsigned long long)g_ei_cap[0],
                    (unsigned long long)g_ei_cap[1], (unsigned long long)g_ei_cap[2],
                    (unsigned long long)g_ei_cap[3]);
            failed = 1;
        }
        failed |= check_regs("ei slow", regs);

        /* xi slow: falls into xi_cont with rbx=arg0, rdx=arg1, ecx=pol-1 */
        memset(g_xi_cap, 0, sizeof g_xi_cap);
        call_fn2(xi, 0x55550000ULL, 0x66660000ULL, regs);
        if (g_xi_cap[3] != 1 || g_xi_cap[0] != 0x55550000ULL ||
            g_xi_cap[1] != 0x66660000ULL || g_xi_cap[2] != (uint64_t)(pol - 1)) {
            fprintf(stderr, "FAIL xi slow pol=%d\n", pol); failed = 1;
        }
        failed |= check_regs("xi slow", regs);

        /* xu slow: jumps to xus cave, calls fake_exit_internal_callee */
        g_xu_callee_calls = 0;
        call_fn2(xu, 0x77770000ULL, 0x88880000ULL, regs);
        if (g_xu_callee_calls != 1 || g_xu_callee_cookie != 0x77770000ULL ||
            g_xu_callee_stack != 0x88880000ULL || g_xu_callee_name != (uintptr_t)g_xu_name) {
            fprintf(stderr, "FAIL xu slow pol=%d\n", pol); failed = 1;
        }
        failed |= check_regs("xu slow", regs);
    }

    VirtualFree(arena, 0, MEM_RELEASE);
    if (!failed)
        printf("OK: mono_gc_safe passed all 4 routines on policy == 1 (fast leaf) and policy == 2/3 (slow paths + TLS)\n");
    return failed;
}
EOF

gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/harness.S"
"$t/run"
