#!/bin/bash
# Checks UnityUiPatches.RectReadBeforeWrite:
# 1. ui_rect_read_before_write.s assembles with 0 relocations to exact 29 bytes (0x1D),
#    and all trailing PE-COFF padding bytes are 0x90.
# 2. RectReadBeforeWriteOriginal matches UnityPlayer.dll at RVA 0x673F90, and
#    RectReadBeforeWriteReplacement in UnityUiPatches.cs matches the assembled bytes.
# 3. Disassembles full UpdateAnchorPositionIfTransformChanged (0x673E70..0x674069) and verifies
#    exact instruction boundaries, 0 calls in [0x673F90, 0x673FAD), 0 interior branch targets in
#    (0x673F90, 0x673FAD), loop back-edge at 0x673FFD -> 0x673F90, and replacement `je` lands at
#    exact offset +0x62 (0x673FF2 - 0x673F90).
# 4. Executes the assembled 29-byte snippet live across all 64 flag bit positions:
#    - Clean entries on a hardware PAGE_READONLY page (any stray write segfaults!) jump to +0x62.
#    - Dirty entries clear only the target bit, preserve all other 63 bits & neighbors, and fall
#      through to +0x1D.
#    - Zero-extension of r8d -> rsi and preservation of all live registers verified.
# usage: ui_rect_read_before_write_check.sh [path to UnityPlayer.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/p.o" "$here/ui_rect_read_before_write.s"
relocs=$(objdump -r "$t/p.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: ui_rect_read_before_write.s produced relocations"; objdump -r "$t/p.o"; exit 1; }
objcopy -O binary -j .text "$t/p.o" "$t/p.bin"
nm "$t/p.o" > "$t/p.nm"
objdump -d -M intel "$t/p.o" > "$t/p.dis"

"$py" - "$here/../../Client/NativePatches/UnityUiPatches.cs" "$dll" "$t/p.bin" "$t/p.nm" "$t/p.dis" "$t/fn.bin" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs, dll_path, p_bin, p_nm, p_dis, fn_out, out_h = sys.argv[1:]

syms = {}
for line in open(p_nm, encoding='utf-8'):
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

assert syms.get('ui_rect_rbw') == 0, f'unexpected start offset: {syms.get("ui_rect_rbw")}'
assert syms.get('ui_rect_rbw_end') == 29, f'unexpected end offset: {syms.get("ui_rect_rbw_end")}, want 29'

raw = open(p_bin, 'rb').read()
assert len(raw) >= 29, f'assembled binary truncated: {len(raw)}'
assert all(b == 0x90 for b in raw[29:]), f'non-NOP trailing COFF padding: {raw[29:].hex(" ")}'
repl_asm = raw[:29]

# Verify the assembled je target resolves to exact +0x62 (0x673FF2 - 0x673F90)
je_found = False
for line in open(p_dis, encoding='utf-8'):
    m = re.search(r'\bje\s+([0-9a-f]+)\b', line)
    if m:
        tgt = int(m.group(1), 16)
        assert tgt == 0x62, f'je target offset {hex(tgt)}, expected 0x62'
        je_found = True
assert je_found, 'missing je instruction in assembled ui_rect_rbw'

src = open(cs, encoding='utf-8').read()
def parse_byte_array(name):
    m = re.search(rf'{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing {name} in UnityUiPatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

m_rva = re.search(r'RectReadBeforeWriteRva\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
assert m_rva and int(m_rva.group(1), 16) == 0x673F90, 'RectReadBeforeWriteRva mismatch'

orig_cs = parse_byte_array('RectReadBeforeWriteOriginal')
repl_cs = parse_byte_array('RectReadBeforeWriteReplacement')
assert len(orig_cs) == 29 and len(repl_cs) == 29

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

dll_orig = read_rva(0x673F90, 29)
assert orig_cs == dll_orig, f'Original mismatch:\n  cs:  {orig_cs.hex(" ")}\n  dll: {dll_orig.hex(" ")}'
assert repl_cs == repl_asm, f'Replacement mismatch:\n  cs:  {repl_cs.hex(" ")}\n  asm: {repl_asm.hex(" ")}'

# Dump full UpdateAnchorPositionIfTransformChanged (0x673E70..0x674069) for CFG audit
open(fn_out, 'wb').write(read_rva(0x673E70, 0x674069 - 0x673E70))

with open(out_h, 'w', encoding='utf-8') as f:
    f.write(f'static const unsigned char rbw_code[{len(repl_asm)}] = {{{",".join(str(b) for b in repl_asm)}}};\n')

print(f'bytes OK: RectReadBeforeWrite (RVA 0x673F90, 29B, je -> +0x62 = 0x673FF2) matches DLL & UnityUiPatches.cs')
EOF

objdump -D -b binary -m i386:x86-64 -M intel --adjust-vma=0x673E70 "$t/fn.bin" > "$t/fn.dis"
"$py" - "$t/fn.dis" <<'EOF'
import re, sys

insns = []
for ln in open(sys.argv[1], encoding='utf-8'):
    m = re.match(r'^\s*([0-9a-f]+):\s+([0-9a-f ]+?)\t(\S+)(?:\s+(.*))?$', ln)
    if m:
        insns.append((int(m.group(1), 16), m.group(3), m.group(4) or ''))

addrs = {a for a, _, _ in insns}
lo, hi = 0x673F90, 0x673FAD
assert lo in addrs and hi in addrs, f'non-instruction boundary [{hex(lo)}, {hex(hi)})'
assert 0x673FF2 in addrs, 'skip target 0x673FF2 not on instruction boundary'

back_edge_ok = False
for a, mnem, ops in insns:
    if lo <= a < hi:
        assert mnem != 'call', f'call inside patched range at {hex(a)}'
    if mnem.startswith('j') or mnem == 'call':
        tm = re.search(r'0x([0-9a-f]+)', ops)
        if tm:
            tgt = int(tm.group(1), 16)
            assert not (lo < tgt < hi), f'branch from {hex(a)} targets strictly inside ({hex(lo)}, {hex(hi)}) at {hex(tgt)}'
            if a == 0x673FFD and tgt == lo:
                back_edge_ok = True

assert back_edge_ok, 'missing expected loop back-edge 0x673FFD -> 0x673F90'
print('cfg-safety OK [UpdateAnchorPositionIfTransformChanged]: exact boundaries, 0 calls, 0 interior jumps, back-edge 0x673FFD -> 0x673F90 verified')
EOF

cat > "$t/harness.S" <<'EOF'
.intel_syntax noprefix
.text
# int run_rbw(void *entry, void *hierarchy, uint32_t idx, uint64_t mask, uint64_t inv_mask, uint64_t *regs_out)
# Calls entry with exact UpdateAnchorPositionIfTransformChanged loop registers:
#   rbx = hierarchy, r8d = idx, rbp = mask, r15 = inv_mask,
#   rsi poisoned with upper 32 bits != 0 to prove zero-extension of r8d -> rsi,
#   rdi/r9/r10/r12/r13/r14 filled with sentinels.
# entry returns eax = 0 if it jumped to +0x62 (clean skip), or eax = 1 if it fell through to +0x1D (dirty).
# regs_out[0..10]: rsi, rbx, rbp, rdi, r9, r10, r12, r13, r14, r15, rsp_delta.
.globl run_rbw
run_rbw:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub rsp, 0x38
    mov rax, rcx                                    # entry
    mov rbx, rdx                                    # hierarchy
    mov r11, [rsp + 0x38 + 0x40 + 0x28]             # arg5: inv_mask
    mov r10, [rsp + 0x38 + 0x40 + 0x30]             # arg6: regs_out
    mov [rsp + 0x20], r10
    mov [rsp + 0x28], rsp
    mov rbp, r9                                     # mask (arg4)
    mov r15, r11                                    # inv_mask (arg5)
    # r8d already holds idx (arg3); poison upper 32 bits of r8 & rsi to test zero-extension
    mov r11, 0xCAFEBABE00000000
    or r8, r11
    mov rsi, 0xDEADBEEF12345678
    mov rdi, 0x4444555566667777
    mov r9,  0x5555666677778888
    mov r10, 0x6666777788889999
    mov r12, 0x777788889999AAAA
    mov r13, 0x88889999AAAABBBB
    mov r14, 0x9999AAAABBBBCCCC
    call rax
    mov r11, [rsp + 0x20]
    mov [r11 + 0x00], rsi
    mov [r11 + 0x08], rbx
    mov [r11 + 0x10], rbp
    mov [r11 + 0x18], rdi
    mov [r11 + 0x20], r9
    mov [r11 + 0x28], r10
    mov [r11 + 0x30], r12
    mov [r11 + 0x38], r13
    mov [r11 + 0x40], r14
    mov [r11 + 0x48], r15
    mov rcx, [rsp + 0x28]
    sub rcx, rsp
    mov [r11 + 0x50], rcx
    add rsp, 0x38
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

struct FakeHierarchy {
    uint8_t pad0[0x48];
    uint64_t *changeFlags;
    uint8_t pad1[0x20];
    int32_t *nextNode;
};
_Static_assert(offsetof(struct FakeHierarchy, changeFlags) == 0x48, "hierarchy+0x48");
_Static_assert(offsetof(struct FakeHierarchy, nextNode) == 0x70, "hierarchy+0x70");

extern int run_rbw(void *entry, void *hierarchy, uint32_t idx, uint64_t mask, uint64_t inv_mask, uint64_t *regs_out);

static int check_regs(const char *label, const uint64_t regs[11], uint32_t want_idx,
                      const void *want_rbx, uint64_t want_rbp, uint64_t want_r15)
{
    const uint64_t want[11] = {
        (uint64_t)want_idx,
        (uint64_t)(uintptr_t)want_rbx,
        want_rbp,
        0x4444555566667777ULL,
        0x5555666677778888ULL,
        0x6666777788889999ULL,
        0x777788889999AAAAULL,
        0x88889999AAAABBBBULL,
        0x9999AAAABBBBCCCCULL,
        want_r15,
        0ULL,
    };
    for (int i = 0; i < 11; i++) {
        if (regs[i] != want[i]) {
            fprintf(stderr, "FAIL [%s]: reg[%d]=%#llx want %#llx\n",
                    label, i, (unsigned long long)regs[i], (unsigned long long)want[i]);
            return 1;
        }
    }
    return 0;
}

int main(void)
{
    /* Build executable test page with exact relative offsets:
     *   +0x00 .. +0x1C : 29-byte ui_rect_rbw replacement
     *   +0x1D          : dirty fallthrough stub -> mov eax, 1; ret
     *   +0x62          : clean skip target (0x673FF2 - 0x673F90) -> xor eax, eax; ret
     *   all gaps filled with 0xCC (int3) so any wrong jump target traps immediately.
     */
    uint8_t *code = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!code) { fprintf(stderr, "FAIL: VirtualAlloc(code)\n"); return 1; }
    memset(code, 0xCC, 4096);
    memcpy(code + 0x00, rbw_code, sizeof rbw_code);
    static const uint8_t dirty_stub[] = { 0xB8, 0x01, 0x00, 0x00, 0x00, 0xC3 }; /* mov eax, 1; ret */
    static const uint8_t clean_stub[] = { 0x31, 0xC0, 0xC3 };                   /* xor eax, eax; ret */
    memcpy(code + 0x1D, dirty_stub, sizeof dirty_stub);
    memcpy(code + 0x62, clean_stub, sizeof clean_stub);
    DWORD oldp;
    VirtualProtect(code, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), code, 4096);

    /* 1. Hardware-enforced zero-write proof for clean entries on a PAGE_READONLY page */
    uint64_t *ro_flags = (uint64_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!ro_flags) { fprintf(stderr, "FAIL: VirtualAlloc(ro_flags)\n"); return 1; }
    for (int b = 0; b < 64; b++) {
        uint64_t mask = 1ULL << b;
        ro_flags[b * 4 + 0] = 0ULL;
        ro_flags[b * 4 + 1] = ~mask;
        ro_flags[b * 4 + 2] = 0xAAAAAAAAAAAAAAAAULL & ~mask;
        ro_flags[b * 4 + 3] = 0x5555555555555555ULL & ~mask;
    }
    VirtualProtect(ro_flags, 4096, PAGE_READONLY, &oldp);

    struct FakeHierarchy h = {0};
    h.changeFlags = ro_flags;
    uint64_t regs[11];
    int failed = 0;
    int clean_tests = 0;

    for (int b = 0; b < 64; b++) {
        uint64_t mask = 1ULL << b;
        uint64_t inv = ~mask;
        for (int k = 0; k < 4; k++) {
            uint32_t idx = (uint32_t)(b * 4 + k);
            int taken = run_rbw(code, &h, idx, mask, inv, regs);
            if (taken != 0) {
                fprintf(stderr, "FAIL [clean bit=%d k=%d]: returned %d, want 0 (skip)\n", b, k, taken);
                return 1;
            }
            failed |= check_regs("clean_ro", regs, idx, &h, mask, inv);
            clean_tests++;
        }
    }

    /* 2. Dirty entries on RW page: verify bit cleared, other 63 bits & neighbors untouched */
    uint64_t *rw_flags = (uint64_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!rw_flags) { fprintf(stderr, "FAIL: VirtualAlloc(rw_flags)\n"); return 1; }
    h.changeFlags = rw_flags;

    static const uint64_t patterns[] = {
        0ULL,
        ~0ULL,
        0xAAAAAAAAAAAAAAAAULL,
        0x5555555555555555ULL,
        0x0123456789ABCDEFULL,
        0xFEDCBA9876543210ULL,
    };
    int dirty_tests = 0;
    for (int b = 0; b < 64; b++) {
        uint64_t mask = 1ULL << b;
        uint64_t inv = ~mask;
        for (size_t p = 0; p < sizeof(patterns) / sizeof(patterns[0]); p++) {
            uint32_t idx = (uint32_t)(1 + (b * 6 + (int)p) % 500);
            uint64_t before = patterns[p] | mask;
            uint64_t left_guard = 0x13579BDF2468ACE0ULL ^ (uint64_t)idx;
            uint64_t right_guard = 0xCAFE0123DEAD4567ULL ^ (uint64_t)b;
            rw_flags[idx - 1] = left_guard;
            rw_flags[idx] = before;
            rw_flags[idx + 1] = right_guard;

            int taken = run_rbw(code, &h, idx, mask, inv, regs);
            uint64_t want_after = before & inv;
            if (taken != 1 || rw_flags[idx] != want_after ||
                rw_flags[idx - 1] != left_guard || rw_flags[idx + 1] != right_guard) {
                fprintf(stderr, "FAIL [dirty bit=%d pat=%zu]: taken=%d after=%#llx want=%#llx\n",
                        b, p, taken, (unsigned long long)rw_flags[idx], (unsigned long long)want_after);
                return 1;
            }
            failed |= check_regs("dirty_rw", regs, idx, &h, mask, inv);
            dirty_tests++;
        }
    }

    VirtualFree(rw_flags, 0, MEM_RELEASE);
    VirtualFree(ro_flags, 0, MEM_RELEASE);
    VirtualFree(code, 0, MEM_RELEASE);

    if (!failed)
        printf("OK: ui_rect_read_before_write passed %d clean PAGE_READONLY tests and %d dirty RW tests across all 64 bits\n",
               clean_tests, dirty_tests);
    return failed;
}
EOF

gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/harness.S"
"$t/run"
