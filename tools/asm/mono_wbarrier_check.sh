#!/bin/bash
# Checks MonoRuntimePatches.WbarrierSetField:
# 1. mono_wbarrier.s assembles with 0 relocations to 107B fast + 160B slow cave.
# 2. MonoRuntimePatches.cs byte arrays match mono-2.0-bdwgc.dll at RVA 0x1C5560 and assembled bytes,
#    and every RIP-relative instruction in WbarrierPatched resolves to its exact Mono RVA.
# 3. Live executable test exercises both policy == 1 (NULL store, GC_incremental == 0,
#    already-dirty bit, clean bit tail-calling GC_dirty_inner) and policy == 2 (slow cave
#    prologue + Win32 TLS lookup + jump to resume stub).
# usage: mono_wbarrier_check.sh [path to mono-2.0-bdwgc.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/r.o" "$here/mono_wbarrier.s"
relocs=$(objdump -r "$t/r.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: mono_wbarrier.s produced relocations"; objdump -r "$t/r.o"; exit 1; }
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
fast = raw[syms['wbarrier_fast']:syms['wbarrier_fast_end']]
slow = raw[syms['wbarrier_slow']:syms['wbarrier_slow_end']]
assert len(fast) == 107, f'fast len {len(fast)} != 107'
assert len(slow) == 160, f'slow len {len(slow)} != 160'

fast_slow_slot = syms['wbarrier_fast_slow_slot'] - syms['wbarrier_fast']
slow_inited_slot = syms['wbarrier_slow_inited_slot'] - syms['wbarrier_slow']
slow_name_slot = syms['wbarrier_slow_name_slot'] - syms['wbarrier_slow']
slow_tlskey_slot = syms['wbarrier_slow_tlskey_slot'] - syms['wbarrier_slow']
slow_resume_slot = syms['wbarrier_slow_resume_slot'] - syms['wbarrier_slow']
assert fast_slow_slot == 0x50
assert (slow_inited_slot, slow_name_slot, slow_tlskey_slot, slow_resume_slot) == (0x80, 0x88, 0x90, 0x98)

# Verify exact decoded Mono RVAs for all 4 RIP-relative instructions in fast path (base 0x1C5560).
base = 0x1C5560
def check_rel32(off, tail, want_rva, label):
    disp = struct.unpack_from('<i', fast, off)[0]
    got = base + off + tail + disp
    assert got == want_rva, f'{label}: got RVA 0x{got:X}, want 0x{want_rva:X}'

assert fast[0:2] == b'\x80\x3D'
check_rel32(2, 5, 0xA15FC0, 'policy')
assert fast[17:19] == b'\x83\x3D'
check_rel32(19, 5, 0x74DCA4, 'GC_incremental')
assert fast[39:42] == b'\x4C\x8D\x0D'
check_rel32(42, 4, 0x7B5680, 'GC_dirty_bits')
assert fast[62:63] == b'\xE9'
check_rel32(63, 4, 0x4E5470, 'GC_dirty_inner')

src = open(cs, encoding='utf-8').read()
def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*(?:new\s+byte\[\]\s*)?\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing byte[] {name} in MonoRuntimePatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

orig_cs = extract_array('WbarrierOriginal')
fast_cs = extract_array('WbarrierPatched')
slow_cs = extract_array('WbarrierSlowCave')
assert fast_cs == fast, 'WbarrierPatched in MonoRuntimePatches.cs differs from assembled mono_wbarrier.s'
assert slow_cs == slow, 'WbarrierSlowCave in MonoRuntimePatches.cs differs from assembled mono_wbarrier.s'

d = open(dll_path, 'rb').read()
e = struct.unpack_from('<I', d, 0x3C)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
at = None
for s in range(n):
    vs, va, rs, rp = struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8)
    if va <= base < va + vs:
        at = base - va + rp
        break
assert at is not None
dll_orig = d[at:at + 107]
assert orig_cs == dll_orig, 'WbarrierOriginal differs from mono-2.0-bdwgc.dll at 0x1C5560'

with open(out_h, 'w', encoding='utf-8') as f:
    f.write('static const unsigned char wb_fast[107] = {%s};\n' % ','.join(str(b) for b in fast))
    f.write('static const unsigned char wb_slow[160] = {%s};\n' % ','.join(str(b) for b in slow))
print('bytes OK: WbarrierOriginal matches DLL at 0x1C5560 (107B), fast (107B) + slow (160B) + 4 RIP RVAs verified')
EOF

cat > "$t/harness.S" <<'EOF'
.intel_syntax noprefix
.text
# call_wb(void *fn, void *obj, void *field_ptr, void *value, uint64_t *regs_out)
.globl call_wb
call_wb:
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    sub rsp, 0x48
    mov rax, rcx
    mov rcx, rdx
    mov rdx, r8
    mov r8, r9
    mov r9, [rsp + 0x48 + 0x40 + 0x28]   # 5th arg regs_out
    mov [rsp + 0x28], r9
    mov [rsp + 0x30], rsp
    mov rbx, 0x1111222233334444
    mov rbp, 0x2222333344445555
    mov rsi, 0x3333444455556666
    mov rdi, 0x4444555566667777
    mov r12, 0x5555666677778888
    mov r13, 0x6666777788889999
    mov r14, 0x777788889999aaaa
    mov r15, 0x88889999aaaabbbb
    call rax
    mov r10, [rsp + 0x28]
    mov [r10 + 0x00], rbx
    mov [r10 + 0x08], rbp
    mov [r10 + 0x10], rsi
    mov [r10 + 0x18], rdi
    mov [r10 + 0x20], r12
    mov [r10 + 0x28], r13
    mov [r10 + 0x30], r14
    mov [r10 + 0x38], r15
    mov r11, [rsp + 0x30]
    sub r11, rsp
    mov [r10 + 0x40], r11
    add rsp, 0x48
    pop r15
    pop r14
    pop r13
    pop r12
    pop rdi
    pop rsi
    pop rbp
    pop rbx
    ret

# fake_resume_stub: entered from wbarrier_slow at RVA 0x1C55CB with stock stack frame:
#   [rsp+0x20] = &rsp+0x20, [rsp+0x28] = name, rcx = thread_info, rbp = value, rsi = field_ptr, rbx = 0
#   saved rsi at [rsp+0x30], saved rbx at [rsp+0x48], saved rbp at [rsp+0x50] (rsp+0x38+0x10 / +0x18).
.globl fake_resume_stub
.extern g_slow_capture
fake_resume_stub:
    lea rax, [rip + g_slow_capture]
    mov [rax + 0x00], rcx
    mov [rax + 0x08], rbp
    mov [rax + 0x10], rsi
    mov [rax + 0x18], rbx
    mov r10, [rsp + 0x20]
    lea r11, [rsp + 0x20]
    sub r10, r11
    mov [rax + 0x20], r10        # 0 if [rsp+0x20] == &rsp+0x20
    mov r10, [rsp + 0x28]
    mov [rax + 0x28], r10        # name ptr
    mov qword ptr [rax + 0x30], 1
    # Unwind stock prologue: add rsp, 0x30; pop rsi; mov rbx,[rsp+0x10]; mov rbp,[rsp+0x18]; ret
    add rsp, 0x30
    pop rsi
    mov rbx, [rsp + 0x10]
    mov rbp, [rsp + 0x18]
    ret
EOF

cat > "$t/run.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "bytes.h"

extern void call_wb(void *fn, void *obj, void *field_ptr, void *value, uint64_t *regs_out);
extern void fake_resume_stub(void);

uint64_t g_slow_capture[8];

static int g_dirty_calls = 0;
static void *g_dirty_last_arg = NULL;

static void __attribute__((ms_abi)) fake_gc_dirty(void *ptr)
{
    g_dirty_calls++;
    g_dirty_last_arg = ptr;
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
    /* Allocate one contiguous 512 KB region holding code + fake globals + dirty bitmap so all
       32-bit RIP-relative displacements stay well within +-2 GB. */
    uint8_t *arena = (uint8_t *)VirtualAlloc(NULL, 512 * 1024, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!arena) { fprintf(stderr, "FAIL: VirtualAlloc\n"); return 1; }

    uint8_t *fast = arena + 0x0000;
    uint8_t *slow = arena + 0x0200;
    uint8_t *dirty_tramp = arena + 0x0400;
    int8_t  *g_policy = (int8_t *)(arena + 0x1000);
    int32_t *g_incr   = (int32_t *)(arena + 0x1008);
    int32_t *g_inited = (int32_t *)(arena + 0x1010);
    uint32_t *g_tlskey = (uint32_t *)(arena + 0x1018);
    const char *fake_name = "mono_gc_wbarrier_set_field";
    uint64_t *bitmap = (uint64_t *)(arena + 0x10000); /* 32768 * 8 = 256 KB */

    memcpy(fast, wb_fast, sizeof wb_fast);
    memcpy(slow, wb_slow, sizeof wb_slow);

    /* Trampoline for fake_gc_dirty: movabs rax, fake_gc_dirty; jmp rax */
    uint64_t dirty_addr = (uint64_t)(uintptr_t)&fake_gc_dirty;
    dirty_tramp[0] = 0x48; dirty_tramp[1] = 0xB8;
    memcpy(dirty_tramp + 2, &dirty_addr, 8);
    dirty_tramp[10] = 0xFF; dirty_tramp[11] = 0xE0;

    /* Retarget the 4 RIP-relative instructions inside fast copy to our arena globals/trampoline. */
    patch_rel32(fast, 2, 5, g_policy);
    patch_rel32(fast, 19, 5, g_incr);
    patch_rel32(fast, 42, 4, bitmap);
    patch_rel32(fast, 63, 4, dirty_tramp);
    uint64_t slow_ptr = (uint64_t)(uintptr_t)slow;
    memcpy(fast + 0x50, &slow_ptr, 8);

    /* Fill slow cave slots. */
    uint64_t v;
    v = (uint64_t)(uintptr_t)g_inited;  memcpy(slow + 0x80, &v, 8);
    v = (uint64_t)(uintptr_t)fake_name; memcpy(slow + 0x88, &v, 8);
    v = (uint64_t)(uintptr_t)g_tlskey;  memcpy(slow + 0x90, &v, 8);
    v = (uint64_t)(uintptr_t)&fake_resume_stub; memcpy(slow + 0x98, &v, 8);

    DWORD oldp;
    VirtualProtect(arena, 0x1000, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), arena, 0x1000);

    int failed = 0;
    uint64_t regs[9];
    void *slot = (void *)0xCAFEBABEULL;
    void *val  = (void *)0xDEADBEEFULL;
    void *obj  = (void *)0x12345678ULL;

    /* 1. policy == 1, value == NULL -> stores NULL, skips dirty check & GC_dirty_inner */
    *g_policy = 1; *g_incr = 1; memset(bitmap, 0, 32768 * 8);
    g_dirty_calls = 0; slot = val;
    call_wb(fast, obj, &slot, NULL, regs);
    if (slot != NULL || g_dirty_calls != 0) { fprintf(stderr, "FAIL null store\n"); failed = 1; }
    failed |= check_regs("null store", regs);

    /* 2. policy == 1, GC_incremental == 0 -> stores value, does NOT call GC_dirty_inner */
    *g_policy = 1; *g_incr = 0;
    g_dirty_calls = 0; slot = NULL;
    call_wb(fast, obj, &slot, val, regs);
    if (slot != val || g_dirty_calls != 0) { fprintf(stderr, "FAIL incr=0\n"); failed = 1; }
    failed |= check_regs("incr=0", regs);

    /* 3. policy == 1, GC_incremental == 1, clean page -> stores value, tail-calls GC_dirty_inner(&slot) */
    *g_policy = 1; *g_incr = 1; memset(bitmap, 0, 32768 * 8);
    uint64_t page_idx = ((uintptr_t)&slot >> 12) & 0x1FFFFFULL;
    uint64_t w_idx = page_idx >> 6, b_idx = page_idx & 63;
    g_dirty_calls = 0; g_dirty_last_arg = NULL; slot = NULL;
    call_wb(fast, obj, &slot, val, regs);
    if (slot != val || g_dirty_calls != 1 || g_dirty_last_arg != &slot) {
        fprintf(stderr, "FAIL clean page: calls=%d arg=%p want=%p\n", g_dirty_calls, g_dirty_last_arg, (void *)&slot);
        failed = 1;
    }
    failed |= check_regs("clean page", regs);

    /* 4. policy == 1, already-dirty page -> stores value, skips GC_dirty_inner */
    bitmap[w_idx] = 1ULL << b_idx;
    g_dirty_calls = 0; slot = NULL;
    call_wb(fast, obj, &slot, val, regs);
    if (slot != val || g_dirty_calls != 0) { fprintf(stderr, "FAIL dirty page\n"); failed = 1; }
    failed |= check_regs("dirty page", regs);

    /* 5. Test every bit 0..63 on a 64-page aligned array (clean vs dirty) */
    uint8_t *pages = (uint8_t *)VirtualAlloc(NULL, 64 * 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    for (int p = 0; p < 64; p++) {
        void **fp = (void **)(pages + p * 4096 + (p * 16));
        uint64_t pidx = ((uintptr_t)fp >> 12) & 0x1FFFFFULL;
        uint64_t wi = pidx >> 6, bi = pidx & 63;
        bitmap[wi] = ~(1ULL << bi); /* every OTHER bit set, target bit 0 */
        g_dirty_calls = 0; g_dirty_last_arg = NULL; *fp = NULL;
        call_wb(fast, obj, fp, val, regs);
        if (*fp != val || g_dirty_calls != 1 || g_dirty_last_arg != (void *)fp) {
            fprintf(stderr, "FAIL page %d clean\n", p); failed = 1; break;
        }
        bitmap[wi] = (1ULL << bi); /* ONLY target bit set */
        g_dirty_calls = 0; *fp = NULL;
        call_wb(fast, obj, fp, val, regs);
        if (*fp != val || g_dirty_calls != 0) {
            fprintf(stderr, "FAIL page %d dirty\n", p); failed = 1; break;
        }
    }
    VirtualFree(pages, 0, MEM_RELEASE);

    /* 6. policy == 2 (slow path), inited == 0 -> resumes with rcx == 0, rbp == val, rsi == &slot */
    *g_policy = 2; *g_inited = 0; *g_tlskey = 0;
    memset(g_slow_capture, 0, sizeof g_slow_capture);
    call_wb(fast, obj, &slot, val, regs);
    if (g_slow_capture[6] != 1 || g_slow_capture[0] != 0 ||
        g_slow_capture[1] != (uintptr_t)val || g_slow_capture[2] != (uintptr_t)&slot ||
        g_slow_capture[3] != 0 || g_slow_capture[4] != 0 ||
        g_slow_capture[5] != (uintptr_t)fake_name) {
        fprintf(stderr, "FAIL slow inited=0: cap=%llu rcx=%#llx rbp=%#llx rsi=%#llx rbx=%#llx self=%#llx name=%#llx\n",
                (unsigned long long)g_slow_capture[6], (unsigned long long)g_slow_capture[0],
                (unsigned long long)g_slow_capture[1], (unsigned long long)g_slow_capture[2],
                (unsigned long long)g_slow_capture[3], (unsigned long long)g_slow_capture[4],
                (unsigned long long)g_slow_capture[5]);
        failed = 1;
    }
    failed |= check_regs("slow inited=0", regs);

    /* 7. policy == 2 (slow path), inited == 1 with real Win32 TLS key */
    DWORD key = TlsAlloc();
    void *sentinel_ti = (void *)0x0000123456789ABCULL;
    TlsSetValue(key, sentinel_ti);
    *g_inited = 1; *g_tlskey = key;
    memset(g_slow_capture, 0, sizeof g_slow_capture);
    call_wb(fast, obj, &slot, val, regs);
    TlsFree(key);
    if (g_slow_capture[6] != 1 || g_slow_capture[0] != (uintptr_t)sentinel_ti ||
        g_slow_capture[1] != (uintptr_t)val || g_slow_capture[2] != (uintptr_t)&slot ||
        g_slow_capture[4] != 0 || g_slow_capture[5] != (uintptr_t)fake_name) {
        fprintf(stderr, "FAIL slow TLS key=%lu: got rcx=%#llx want %#llx\n",
                (unsigned long)key, (unsigned long long)g_slow_capture[0],
                (unsigned long long)(uintptr_t)sentinel_ti);
        failed = 1;
    }
    failed |= check_regs("slow TLS", regs);

    VirtualFree(arena, 0, MEM_RELEASE);
    if (!failed)
        printf("OK: mono_wbarrier passed fast path (NULL, incr=0, 64-page clean/dirty) + slow cave (inited=0/1 + real TLS)\n");
    return failed;
}
EOF

gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/harness.S"
"$t/run"
