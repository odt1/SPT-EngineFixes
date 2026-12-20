#!/bin/bash
# Verification harness for MonoRuntimePatches.GcCollectALittleGuard (RVA 0x4E2E6C, 21 bytes):
# 1. Assembles mono_gc_collect_a_little.s with GNU as --64 (0 relocations, exact 21 bytes).
# 2. Verifies MonoRuntimePatches.GcCollectALittleOriginal matches live mono-2.0-bdwgc.dll at 0x4E2E6C
#    and MonoRuntimePatches.GcCollectALittlePatched matches the assembled 21 bytes.
# 3. Verifies exact RIP-relative targets (GC_dont_gc @ 0x74E304, unlock @ 0x4E2E8A, inner @ 0x4E2EC0).
# 4. Executes a native C harness simulating the full GC_collect_a_little function (lock, inner call
#    that exercises Win64 rbx preservation, GC_mark_state read, unlock, and GC_debugging_started tail)
#    across all combinations of GC_need_to_lock, GC_dont_gc, GC_mark_state, and GC_debugging_started.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 "$here/mono_gc_collect_a_little.s" -o "$t/p.o"
relocs=$(objdump -r "$t/p.o" | grep -c 'R_X86_64' || true)
test "$relocs" -eq 0 || { echo "FAIL: mono_gc_collect_a_little.s produced relocations"; objdump -r "$t/p.o"; exit 1; }
objcopy -O binary -j .text "$t/p.o" "$t/p.bin"
objdump -d -M intel --adjust-vma=0x1804E2E6C --stop-address=0x1804E2E81 "$t/p.o"

"$py" - "$here/../../Client/NativePatches/MonoRuntimePatches.cs" "$dll" "$t/p.bin" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs_path, dll_path, bin_path, out_h = sys.argv[1:]
asm_bytes = open(bin_path, 'rb').read()[:21]
assert len(asm_bytes) == 21, f'assembled length {len(asm_bytes)}, want 21'

# Check RIP-relative target for cmp [rip+disp32], 0 at offset +2 (end at +9 -> RVA 0x4E2E75)
assert asm_bytes[0:2] == b'\x31\xdb', f'expected xor ebx, ebx at +0, got {asm_bytes[0:2].hex()}'
assert asm_bytes[2:4] == b'\x83\x3d' and asm_bytes[8] == 0x00, 'expected cmp dword ptr [rip+disp32], 0 at +2'
disp_dont_gc = struct.unpack_from('<i', asm_bytes, 4)[0]
assert 0x4E2E6C + 9 + disp_dont_gc == 0x74E304, f'GC_dont_gc target {hex(0x4E2E6C + 9 + disp_dont_gc)}, want 0x74E304'

# Check jne rel8 at offset +9 (end at +11 -> RVA 0x4E2E77)
assert asm_bytes[9] == 0x75, f'expected jne rel8 at +9, got {hex(asm_bytes[9])}'
rel_unlock = struct.unpack_from('<b', asm_bytes, 10)[0]
assert 0x4E2E6C + 11 + rel_unlock == 0x4E2E8A, f'unlock target {hex(0x4E2E6C + 11 + rel_unlock)}, want 0x4E2E8A'

# Check call rel32 at offset +16 (end at +21 -> RVA 0x4E2E81)
assert asm_bytes[11:16] == b'\xb9\x01\x00\x00\x00', 'expected mov ecx, 1 at +11'
assert asm_bytes[16] == 0xE8, f'expected call rel32 at +16, got {hex(asm_bytes[16])}'
rel_inner = struct.unpack_from('<i', asm_bytes, 17)[0]
assert 0x4E2E6C + 21 + rel_inner == 0x4E2EC0, f'inner target {hex(0x4E2E6C + 21 + rel_inner)}, want 0x4E2EC0'

src = open(cs_path, encoding='utf-8').read()
m = re.search(r'const\s+long\s+GcCollectALittleRva\s*=\s*(0x[0-9A-Fa-f]+)\s*;', src)
assert m, 'could not parse GcCollectALittleRva in MonoRuntimePatches.cs'
rva = int(m.group(1), 16)
assert rva == 0x4E2E6C, f'unexpected GcCollectALittleRva {hex(rva)}, want 0x4E2E6C'

def extract_array(name):
    am = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*(?:new\s+byte\[\]\s*)?\{{(.*?)\}}\s*;', src, re.S)
    assert am, f'could not find byte[] {name} in MonoRuntimePatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', am.group(1)))

original = extract_array('GcCollectALittleOriginal')
patched = extract_array('GcCollectALittlePatched')
assert len(original) == 21, f'GcCollectALittleOriginal length {len(original)}, want 21'
assert len(patched) == 21, f'GcCollectALittlePatched length {len(patched)}, want 21'
assert patched == asm_bytes, f'GcCollectALittlePatched mismatch: cs={patched.hex()} asm={asm_bytes.hex()}'

d = open(dll_path, 'rb').read()
e = struct.unpack_from('<I', d, 0x3C)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
at = None
for s in range(n):
    vs, va, rs, rp = struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8)
    if va <= rva < va + vs:
        at = rva - va + rp
        break
assert at is not None, f'RVA {hex(rva)} not mapped in {dll_path}'
dll_bytes = d[at:at + 21]
assert dll_bytes == original, f'GcCollectALittleOriginal differs from DLL at {hex(rva)}: dll={dll_bytes.hex()} cs={original.hex()}'

with open(out_h, 'w', encoding='utf-8') as f:
    f.write('static const unsigned char patched_21[21] = {%s};\n' % ', '.join(f'0x{b:02X}' for b in patched))

print(f'bytes OK: GcCollectALittleGuard (21B @ 0x{rva:X} matches mono-2.0-bdwgc.dll and mono_gc_collect_a_little.s)')
EOF

cat > "$t/run.c" <<'EOF'
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifdef _WIN32
#include <windows.h>
#else
#include <sys/mman.h>
#endif
#include "bytes.h"

/* Simulate mono!GC_collect_a_little (0x4E2E50..0x4E2EB9) in a single RWX page with
   exact patched 21-byte core, verifying lock balance, inner call behavior, rbx Win64 ABI
   preservation, GC_mark_state evaluation, and GC_debugging_started/GC_print_all_smashed tail. */

typedef int (__attribute__((ms_abi)) *collect_fn_t)(void);

static int g_lock_depth = 0;
static int g_enter_calls = 0;
static int g_leave_calls = 0;
static int g_inner_calls = 0;
static int g_inner_last_arg = -1;
static int g_inner_lock_at_call = -1;
static int g_inner_next_mark_state = -1;
static int g_print_smashed_calls = 0;
static int g_print_smashed_lock_at_call = -1;
static int *g_mark_state_ptr = NULL;

static void __attribute__((ms_abi)) mock_enter(void *cs)
{
    (void)cs;
    g_enter_calls++;
    g_lock_depth++;
}

static void __attribute__((ms_abi)) mock_leave(void *cs)
{
    (void)cs;
    g_leave_calls++;
    g_lock_depth--;
}

static void __attribute__((ms_abi)) mock_inner(int n)
{
    g_inner_calls++;
    g_inner_last_arg = n;
    g_inner_lock_at_call = g_lock_depth;
    if (g_inner_next_mark_state >= 0 && g_mark_state_ptr)
        *g_mark_state_ptr = g_inner_next_mark_state;
}

static void __attribute__((ms_abi)) mock_print_all_smashed(void)
{
    g_print_smashed_calls++;
    g_print_smashed_lock_at_call = g_lock_depth;
}

static void write_i32(uint8_t *p, int32_t v) { memcpy(p, &v, 4); }
static void write_u64(uint8_t *p, uint64_t v) { memcpy(p, &v, 8); }

int main(void)
{
#ifdef _WIN32
    uint8_t *page = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
#else
    uint8_t *page = (uint8_t *)mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
#endif
    if (!page) { fprintf(stderr, "alloc failed\n"); return 1; }
    memset(page, 0xCC, 4096);

    /* Data layout at page + 0x800 (all within +/-2GB RIP-relative reach of code at page + 0x000) */
    int *p_need_lock = (int *)(page + 0x800);
    int *p_dont_gc   = (int *)(page + 0x804);
    int *p_mark      = (int *)(page + 0x808);
    int *p_dbg_start = (int *)(page + 0x80C);
    uint8_t *p_cs    = page + 0x810;
    uint64_t *p_enter_iat = (uint64_t *)(page + 0x840);
    uint64_t *p_leave_iat = (uint64_t *)(page + 0x848);
    uint64_t *p_smashed_fn = (uint64_t *)(page + 0x850);
    uint64_t *p_inner_fn  = (uint64_t *)(page + 0x858);

    g_mark_state_ptr = p_mark;
    write_u64((uint8_t *)p_enter_iat, (uint64_t)(uintptr_t)&mock_enter);
    write_u64((uint8_t *)p_leave_iat, (uint64_t)(uintptr_t)&mock_leave);
    write_u64((uint8_t *)p_smashed_fn, (uint64_t)(uintptr_t)&mock_print_all_smashed);
    write_u64((uint8_t *)p_inner_fn,  (uint64_t)(uintptr_t)&mock_inner);

    /* Reconstruct exact mono!GC_collect_a_little layout at offsets 0x00..0x69 (matching 0x4E2E50..0x4E2EB9) */
    /* +0x00: push rbx; sub rsp, 0x20 */
    page[0x00] = 0x40; page[0x01] = 0x53;
    page[0x02] = 0x48; page[0x03] = 0x83; page[0x04] = 0xEC; page[0x05] = 0x20;
    /* +0x06: cmp dword ptr [rip + p_need_lock], 0 (end +0x0D) */
    page[0x06] = 0x83; page[0x07] = 0x3D; write_i32(page + 0x08, (int32_t)((uint8_t *)p_need_lock - (page + 0x0D))); page[0x0C] = 0x00;
    /* +0x0D: je +0x0D (-> +0x1C) */
    page[0x0D] = 0x74; page[0x0E] = 0x0D;
    /* +0x0F: lea rcx, [rip + p_cs] (end +0x16) */
    page[0x0F] = 0x48; page[0x10] = 0x8D; page[0x11] = 0x0D; write_i32(page + 0x12, (int32_t)(p_cs - (page + 0x16)));
    /* +0x16: call [rip + p_enter_iat] (end +0x1C) */
    page[0x16] = 0xFF; page[0x17] = 0x15; write_i32(page + 0x18, (int32_t)((uint8_t *)p_enter_iat - (page + 0x1C)));

    /* +0x1C..+0x30 (21 bytes): exact patched_21 with relocated disp32 for p_dont_gc (same opcode/rel8/rel32 structure!) */
    memcpy(page + 0x1C, patched_21, 21);
    write_i32(page + 0x1C + 4, (int32_t)((uint8_t *)p_dont_gc - (page + 0x1C + 9)));
    /* Note: jne +0x13 at +0x25 -> +0x27 + 0x13 = +0x3A (exact unlock offset!), call +0x3F at +0x2C -> +0x31 + 0x3F = +0x70 (inner stub!) */

    /* +0x31: cmp [rip + p_mark], ebx (end +0x37); setne bl (+0x37..+0x39) */
    page[0x31] = 0x39; page[0x32] = 0x1D; write_i32(page + 0x33, (int32_t)((uint8_t *)p_mark - (page + 0x37)));
    page[0x37] = 0x0F; page[0x38] = 0x95; page[0x39] = 0xC3;

    /* +0x3A (matches 0x4E2E8A): cmp [rip + p_need_lock], 0 (end +0x41) */
    page[0x3A] = 0x83; page[0x3B] = 0x3D; write_i32(page + 0x3C, (int32_t)((uint8_t *)p_need_lock - (page + 0x41))); page[0x40] = 0x00;
    /* +0x41: je +0x0D (-> +0x50) */
    page[0x41] = 0x74; page[0x42] = 0x0D;
    /* +0x43: lea rcx, [rip + p_cs] (end +0x4A) */
    page[0x43] = 0x48; page[0x44] = 0x8D; page[0x45] = 0x0D; write_i32(page + 0x46, (int32_t)(p_cs - (page + 0x4A)));
    /* +0x4A: call [rip + p_leave_iat] (end +0x50) */
    page[0x4A] = 0xFF; page[0x4B] = 0x15; write_i32(page + 0x4C, (int32_t)((uint8_t *)p_leave_iat - (page + 0x50)));

    /* +0x50: test ebx, ebx; jne +0x0E (-> +0x62) */
    page[0x50] = 0x85; page[0x51] = 0xDB;
    page[0x52] = 0x75; page[0x53] = 0x0E;
    /* +0x54: cmp [rip + p_dbg_start], ebx (end +0x5A); je +0x06 (-> +0x62) */
    page[0x54] = 0x39; page[0x55] = 0x1D; write_i32(page + 0x56, (int32_t)((uint8_t *)p_dbg_start - (page + 0x5A)));
    page[0x5A] = 0x74; page[0x5B] = 0x06;
    /* +0x5C: call [rip + p_smashed_fn] (end +0x62) */
    page[0x5C] = 0xFF; page[0x5D] = 0x15; write_i32(page + 0x5E, (int32_t)((uint8_t *)p_smashed_fn - (page + 0x62)));
    /* +0x62: mov eax, ebx; add rsp, 0x20; pop rbx; ret */
    page[0x62] = 0x8B; page[0x63] = 0xC3;
    page[0x64] = 0x48; page[0x65] = 0x83; page[0x66] = 0xC4; page[0x67] = 0x20;
    page[0x68] = 0x5B; page[0x69] = 0xC3;

    /* +0x70 (matches 0x4E2EC0): inner stub -> jmp [rip + p_inner_fn] */
    page[0x70] = 0xFF; page[0x71] = 0x25; write_i32(page + 0x72, (int32_t)((uint8_t *)p_inner_fn - (page + 0x76)));

#ifdef _WIN32
    DWORD old_prot = 0;
    if (!VirtualProtect(page, 4096, PAGE_EXECUTE_READWRITE, &old_prot)) { fprintf(stderr, "VirtualProtect failed\n"); return 1; }
    FlushInstructionCache(GetCurrentProcess(), page, 4096);
#else
    if (mprotect(page, 4096, PROT_READ | PROT_WRITE | PROT_EXEC) != 0) { fprintf(stderr, "mprotect failed\n"); return 1; }
#endif

    collect_fn_t fn = (collect_fn_t)(void *)page;
    int cases = 0;

    for (int need_lock = 0; need_lock <= 1; need_lock++) {
        for (int dont_gc = 0; dont_gc <= 2; dont_gc++) {
            for (int init_mark = 0; init_mark <= 5; init_mark += 5) {
                for (int next_mark = 0; next_mark <= 5; next_mark += 5) {
                    for (int dbg_start = 0; dbg_start <= 1; dbg_start++) {
                        *p_need_lock = need_lock;
                        *p_dont_gc = dont_gc;
                        *p_mark = init_mark;
                        *p_dbg_start = dbg_start;
                        g_lock_depth = 0;
                        g_enter_calls = 0;
                        g_leave_calls = 0;
                        g_inner_calls = 0;
                        g_inner_last_arg = -1;
                        g_inner_lock_at_call = -1;
                        g_inner_next_mark_state = next_mark;
                        g_print_smashed_calls = 0;
                        g_print_smashed_lock_at_call = -1;

                        int ret = fn();
                        int want_ret = (dont_gc != 0) ? 0 : (next_mark != 0 ? 1 : 0);
                        int want_inner = (dont_gc == 0) ? 1 : 0;
                        int want_dbg = (want_ret == 0 && dbg_start != 0) ? 1 : 0;

                        if (ret != want_ret
                            || g_lock_depth != 0
                            || g_enter_calls != need_lock
                            || g_leave_calls != need_lock
                            || g_inner_calls != want_inner
                            || (want_inner && (g_inner_last_arg != 1 || g_inner_lock_at_call != need_lock))
                            || g_print_smashed_calls != want_dbg
                            || (want_dbg && g_print_smashed_lock_at_call != 0))
                        {
                            fprintf(stderr,
                                "FAIL case lock=%d dont_gc=%d init_mark=%d next_mark=%d dbg=%d: "
                                "ret=%d(want %d) lock_depth=%d enter=%d leave=%d inner=%d arg=%d dbg_calls=%d\n",
                                need_lock, dont_gc, init_mark, next_mark, dbg_start,
                                ret, want_ret, g_lock_depth, g_enter_calls, g_leave_calls,
                                g_inner_calls, g_inner_last_arg, g_print_smashed_calls);
                            return 1;
                        }
                        cases++;
                    }
                }
            }
        }
    }

#ifdef _WIN32
    VirtualFree(page, 0, MEM_RELEASE);
#else
    munmap(page, 4096);
#endif
    printf("OK native execution: all %d GC_collect_a_little state combinations passed (lock balance, Win64 ABI, disabled-GC returns 0)\n", cases);
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c"
"$t/run"
