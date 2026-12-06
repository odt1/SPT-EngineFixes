#!/bin/bash
# Checks UnityLoopPatches.IsSmb: its IsSmbOriginal 15-byte prologue matches UnityPlayer.dll
# at RVA 0x77C680 (strictly within .pdata UNWIND_INFO prolog_sz == 15), is_smb.s assembles to
# 38 bytes matching IsSmbRoutine, and the cave leaf routine run natively via ms_abi (and via a
# 15-byte E9 rel32 trampoline) returns the exact MonoScriptCache::m_IsStateMachineBehaviour byte
# without touching refcounts.
# Works on Windows MSYS2 UCRT64 and Linux x86-64; needs as, objcopy, nm, gcc, and python3/python.
# usage: is_smb_check.sh [path to UnityPlayer.dll, default $SPT_PATH/UnityPlayer.dll]
set -e
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/r.o" "$here/is_smb.s"
objcopy -O binary -j .text "$t/r.o" "$t/asm.bin"
nm "$t/r.o" > "$t/syms.txt"

"$py" - "$here/../../Client/NativePatches/UnityLoopPatches.cs" "$dll" "$t/asm.bin" "$t/syms.txt" "$t/bytes.h" <<'EOF'
import re, struct, sys
cs_path, dll, asm_path, syms_path, out_h = sys.argv[1:]

src = open(cs_path, encoding='utf-8').read()
def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing byte[] {name} in UnityLoopPatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

m_rva = re.search(r'const\s+long\s+IsSmbRva\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
assert m_rva and int(m_rva.group(1), 16) == 0x77C680
expected_original = extract_array('IsSmbOriginal')
assert len(expected_original) == 15, f'expected 15B prologue IsSmbOriginal, got {len(expected_original)}'
cs_routine = extract_array('IsSmbRoutine')

syms = {}
for line in open(syms_path):
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

assert 'is_smb_end' in syms, 'missing is_smb_end symbol'
end_off = syms['is_smb_end']
assert end_off == 38, f'assembled size {end_off}, expected 38'

raw = open(asm_path, 'rb').read()
assert len(raw) >= end_off, f'asm binary truncated: {len(raw)} < {end_off}'
assert all(b == 0x90 for b in raw[end_off:]), 'unexpected non-NOP trailing COFF padding'
routine = raw[:end_off]
assert cs_routine == routine, 'IsSmbRoutine in UnityLoopPatches.cs differs from assembled is_smb.s'

d = open(dll, 'rb').read()
e = struct.unpack_from('<I', d, 0x3c)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
secs = [struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8) for s in range(n)]

def rva_to_off(rva):
    for vs, va, rs, rp in secs:
        if va <= rva < va + vs:
            return rva - va + rp
    return None

at = rva_to_off(0x77C680)
assert at is not None, 'RVA 0x77C680 not found in PE sections'
actual_original = d[at:at + len(expected_original)]
assert actual_original == expected_original, (
    f'Original bytes at 0x77C680 differ from DLL:\n'
    f'  got:  {actual_original.hex(" ")}\n'
    f'  want: {expected_original.hex(" ")}'
)

# Verify .pdata RUNTIME_FUNCTION + UNWIND_INFO prolog_sz == 15 so all 15 patched bytes stay inside prologue
exc_rva, exc_size = struct.unpack_from('<II', d, opt + 112 + 3 * 8)
exc_off = rva_to_off(exc_rva)
assert exc_off is not None, '.pdata not mapped'
prolog_sz = None
for i in range(0, exc_size, 12):
    b_rva, e_rva, uw_rva = struct.unpack_from('<III', d, exc_off + i)
    if b_rva == 0x77C680:
        uw_off = rva_to_off(uw_rva)
        assert uw_off is not None
        prolog_sz = d[uw_off + 1]
        break
assert prolog_sz == 15, f'expected UNWIND_INFO SizeOfProlog == 15 at 0x77C680, got {prolog_sz}'

def fmt_cs(b):
    return ',\n'.join('    ' + ', '.join(f'0x{x:02X}' for x in b[i:i + 16]) for i in range(0, len(b), 16))

print(f'bytes: Original matches UnityPlayer.dll at 0x77C680 ({len(expected_original)}B == prolog_sz {prolog_sz}), Routine ({len(routine)}B)')
print('Original (15 bytes):')
print(fmt_cs(expected_original))
print('Routine (38 bytes):')
print(fmt_cs(routine))

with open(out_h, 'w') as f:
    f.write('static const unsigned char routine[] = {%s};\n' % ','.join(map(str, routine)))
EOF

cat > "$t/enter.S" <<'EOF'
.intel_syntax noprefix
.text
# call_is_smb(void *fn, const void *mb, uint64_t *regs_out)
# Calls the replacement using Windows x64 ABI (rcx = mb) while verifying non-volatile GPRs
# (rbx, rbp, rsi, rdi, r12, r13, r14, r15) and rsp are completely untouched.
.globl call_is_smb
call_is_smb:
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    sub rsp, 0x38
#ifdef _WIN32
    mov rax, rcx
    mov rcx, rdx
    mov [rsp+0x20], r8
#else
    mov rax, rdi
    mov rcx, rsi
    mov [rsp+0x20], rdx
#endif
    mov [rsp+0x28], rsp
    mov rbx, 0x1111222233334444
    mov rbp, 0x2222333344445555
    mov rsi, 0x3333444455556666
    mov rdi, 0x4444555566667777
    mov r12, 0x5555666677778888
    mov r13, 0x6666777788889999
    mov r14, 0x777788889999aaaa
    mov r15, 0x88889999aaaabbbb
    call rax
    mov r10, [rsp+0x20]
    mov [r10+0x00], rbx
    mov [r10+0x08], rbp
    mov [r10+0x10], rsi
    mov [r10+0x18], rdi
    mov [r10+0x20], r12
    mov [r10+0x28], r13
    mov [r10+0x30], r14
    mov [r10+0x38], r15
    mov r11, [rsp+0x28]
    sub r11, rsp
    mov [r10+0x40], r11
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
EOF

cat > "$t/run.c" <<'EOF'
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "bytes.h"

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
static void *alloc_page(size_t n, int exec)
{
    return VirtualAlloc(NULL, n, MEM_COMMIT | MEM_RESERVE,
                        exec ? PAGE_EXECUTE_READWRITE : PAGE_READWRITE);
}
static void protect_rx(void *p, size_t n)
{
    DWORD old;
    VirtualProtect(p, n, PAGE_EXECUTE_READ, &old);
    FlushInstructionCache(GetCurrentProcess(), p, n);
}
static void protect_ro(void *p, size_t n)
{
    DWORD old;
    VirtualProtect(p, n, PAGE_READONLY, &old);
}
static void free_page(void *p, size_t n)
{
    (void)n;
    VirtualFree(p, 0, MEM_RELEASE);
}
#else
#include <sys/mman.h>
static void *alloc_page(size_t n, int exec)
{
    return mmap(0, n, PROT_READ | PROT_WRITE | (exec ? PROT_EXEC : 0),
                MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
}
static void protect_rx(void *p, size_t n) { mprotect(p, n, PROT_READ | PROT_EXEC); }
static void protect_ro(void *p, size_t n) { mprotect(p, n, PROT_READ); }
static void free_page(void *p, size_t n) { munmap(p, n); }
#endif

typedef uint32_t (__attribute__((ms_abi)) *is_smb_fn)(const void *mb);
extern uint32_t call_is_smb(void *fn, const void *mb, uint64_t *regs_out);

struct FakeScript {
    uint8_t pad[0x38];
    uint8_t is_smb;
    uint8_t tail[7];
};
struct FakeCtrl {
    void *vtable;
    int32_t strong_ref;
    int32_t weak_ref;
};
struct FakeMonoBehaviour {
    uint8_t pad[0xf0];
    void *script;
    void *ctrl;
};

_Static_assert(offsetof(struct FakeScript, is_smb) == 0x38, "script+0x38");
_Static_assert(offsetof(struct FakeCtrl, strong_ref) == 0x08, "ctrl+0x08");
_Static_assert(offsetof(struct FakeCtrl, weak_ref) == 0x0c, "ctrl+0x0c");
_Static_assert(offsetof(struct FakeMonoBehaviour, script) == 0xf0, "mb+0xf0");
_Static_assert(offsetof(struct FakeMonoBehaviour, ctrl) == 0xf8, "mb+0xf8");

static int check_regs(const char *label, const uint64_t regs[9])
{
    static const uint64_t want[9] = {
        0x1111222233334444ULL, 0x2222333344445555ULL,
        0x3333444455556666ULL, 0x4444555566667777ULL,
        0x5555666677778888ULL, 0x6666777788889999ULL,
        0x777788889999aaaaULL, 0x88889999aaaabbbbULL,
        0ULL,
    };
    for (int i = 0; i < 9; i++)
    {
        if (regs[i] != want[i])
        {
            printf("FAIL [%s]: reg[%d] = %#llx, want %#llx\n",
                   label, i, (unsigned long long)regs[i], (unsigned long long)want[i]);
            return 1;
        }
    }
    return 0;
}

static int run_case(const char *label, is_smb_fn fn, const struct FakeMonoBehaviour *mb,
                    const struct FakeCtrl *ctrl, int32_t want_strong, int32_t want_weak,
                    uint32_t want_ret)
{
    int failed = 0;
    uint32_t direct = fn(mb);
    uint64_t regs[9] = {0};
    uint32_t wrapped = call_is_smb((void *)fn, mb, regs);
    if (direct != want_ret || wrapped != want_ret)
    {
        printf("FAIL [%s]: direct=%u wrapped=%u, want %u\n", label, direct, wrapped, want_ret);
        failed = 1;
    }
    failed |= check_regs(label, regs);
    if (ctrl && (ctrl->strong_ref != want_strong || ctrl->weak_ref != want_weak))
    {
        printf("FAIL [%s]: refcounts mutated: strong=%d (want %d) weak=%d (want %d)\n",
               label, ctrl->strong_ref, want_strong, ctrl->weak_ref, want_weak);
        failed = 1;
    }
    return failed;
}

int main(void)
{
    uint8_t *code = (uint8_t *)alloc_page(4096, 1);
    if (!code) { printf("FAIL: alloc_page(code)\n"); return 1; }
    /* Place a 15-byte E9 rel32 + 10 NOP trampoline at code+0x00 jumping to leaf cave at code+0x40 */
    memset(code, 0x90, 15);
    code[0] = 0xE9;
    int32_t rel = 0x40 - 5;
    memcpy(code + 1, &rel, 4);
    memcpy(code + 0x40, routine, sizeof routine);
    protect_rx(code, 4096);
    is_smb_fn fn = (is_smb_fn)code;

    struct FakeScript script0 = {0};
    struct FakeScript script1 = {0};
    script0.is_smb = 0;
    script1.is_smb = 1;

    struct FakeCtrl ctrl = { .vtable = (void *)0xBAD0, .strong_ref = 0, .weak_ref = 5 };
    struct FakeMonoBehaviour mb = {0};
    int failed = 0;

    // 1. ctrl == NULL (with valid script and with bogus pointer)
    mb.ctrl = NULL; mb.script = &script1;
    failed |= run_case("ctrl==NULL valid script", fn, &mb, NULL, 0, 0, 0);
    mb.ctrl = NULL; mb.script = (void *)0xDEAD;
    failed |= run_case("ctrl==NULL dangling script", fn, &mb, NULL, 0, 0, 0);

    // 2. ctrl != NULL, strong_ref == 0, script != NULL (flag=1) -> 0, refcounts untouched
    ctrl.strong_ref = 0; ctrl.weak_ref = 5;
    mb.ctrl = &ctrl; mb.script = &script1;
    failed |= run_case("strong==0 valid script", fn, &mb, &ctrl, 0, 5, 0);
    mb.script = (void *)0xDEAD;
    failed |= run_case("strong==0 dangling script", fn, &mb, &ctrl, 0, 5, 0);

    // 3. ctrl != NULL, strong_ref > 0, script == NULL -> 0, refcounts untouched
    ctrl.strong_ref = 2; ctrl.weak_ref = 7;
    mb.ctrl = &ctrl; mb.script = NULL;
    failed |= run_case("strong>0 script==NULL", fn, &mb, &ctrl, 2, 7, 0);

    // 4. ctrl != NULL, strong_ref > 0, script->flag == 0 -> 0, refcounts untouched
    ctrl.strong_ref = 1; ctrl.weak_ref = 1;
    mb.ctrl = &ctrl; mb.script = &script0;
    failed |= run_case("strong>0 flag==0", fn, &mb, &ctrl, 1, 1, 0);

    // 5. ctrl != NULL, strong_ref > 0, script->flag == 1 -> 1, refcounts untouched
    ctrl.strong_ref = 1; ctrl.weak_ref = 1;
    mb.ctrl = &ctrl; mb.script = &script1;
    failed |= run_case("strong>0 flag==1", fn, &mb, &ctrl, 1, 1, 1);

    // 6. All 256 byte values in script->is_smb (verifies full 32-bit zero-extension)
    ctrl.strong_ref = 42; ctrl.weak_ref = 99;
    struct FakeScript script_v = {0};
    mb.script = &script_v;
    for (int v = 0; v < 256; v++)
    {
        script_v.is_smb = (uint8_t)v;
        uint32_t got = fn(&mb);
        if (got != (uint32_t)v || ctrl.strong_ref != 42 || ctrl.weak_ref != 99)
        {
            printf("FAIL [byte %#x]: got=%#x strong=%d weak=%d\n",
                   v, got, ctrl.strong_ref, ctrl.weak_ref);
            failed = 1;
            break;
        }
    }

    // 7. Hardware-enforced lockless/read-only check: ctrl on a READONLY page
    struct FakeCtrl *ro_ctrl = (struct FakeCtrl *)alloc_page(4096, 0);
    if (!ro_ctrl) { printf("FAIL: alloc_page(ro_ctrl)\n"); return 1; }
    ro_ctrl[0] = (struct FakeCtrl){ .vtable = (void *)0xBAD0, .strong_ref = 0, .weak_ref = 3 };
    ro_ctrl[1] = (struct FakeCtrl){ .vtable = (void *)0xBAD0, .strong_ref = 7, .weak_ref = 9 };
    protect_ro(ro_ctrl, 4096);

    mb.ctrl = &ro_ctrl[0]; mb.script = &script1;
    failed |= run_case("readonly ctrl strong==0", fn, &mb, &ro_ctrl[0], 0, 3, 0);
    mb.ctrl = &ro_ctrl[1]; mb.script = &script1;
    failed |= run_case("readonly ctrl strong>0 flag==1", fn, &mb, &ro_ctrl[1], 7, 9, 1);
    mb.ctrl = &ro_ctrl[1]; mb.script = &script0;
    failed |= run_case("readonly ctrl strong>0 flag==0", fn, &mb, &ro_ctrl[1], 7, 9, 0);

    free_page(ro_ctrl, 4096);
    free_page(code, 4096);

    if (!failed)
        printf("OK: is_smb passed all edge cases, 256 byte values, register preservation, and read-only ctrl check\n");
    return failed;
}
EOF

gcc -O1 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/enter.S"
"$t/run"
