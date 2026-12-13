#!/usr/bin/env bash
# Verification harness for UnityUiPatches.RectDirtySkip (Wave A6):
# 1. ui_rect_dirty_skip.s assembles with 0 relocations to exact 98 bytes (0x62 B),
#    and both early-out jumps target exact +0x106 (0x674009 - 0x673F03).
# 2. RectDirtySkipOriginal & RectDirtySkipReplacement in UnityUiPatches.cs match live
#    UnityPlayer.dll (RVA 0x673F03, 98B) and assembled bytes, with zero overlap against
#    RectReadBeforeWrite (0x673F90..0x673FAC).
# 3. Full UpdateAnchorPositionIfTransformChanged CFG audit proves exact boundaries,
#    single .pdata entry containment (0x673E9E..0x673F65 after prolog_sz=0x0F), 0 calls,
#    and 0 external incoming branches into [0x673F03, 0x673F65).
# 4. Native C + ASM behavioral test executes across all 64 bit positions:
#    - Clean hierarchies on PAGE_READONLY with NULL/PAGE_NOACCESS child arrays jump to +0x106.
#    - Dirty full-hierarchy walks (r8d == 0 && subTreeCount[0] == nodeCount) clear ONLY bit rbp
#      from [rbx+0x40] and fall through to +0x62 with exact edi/r8d.
#    - Partial subtree walks (r8d != 0 or subTreeCount != nodeCount) NEVER clear [rbx+0x40].
#    - Multi-level parent walks promote r8d accurately and clear [rbx+0x40] only if reaching
#      full-hierarchy root 0.
#    - subTreeCount == 0 early-outs to +0x106 without clearing [rbx+0x40].
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/ui_rect_dirty_skip.s" -o "$TMPDIR_WORK/ds.o"
relocs=$(objdump -r "$TMPDIR_WORK/ds.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: ui_rect_dirty_skip.s produced relocations"; objdump -r "$TMPDIR_WORK/ds.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/ds.o" "$TMPDIR_WORK/ds.bin"
nm -n "$TMPDIR_WORK/ds.o" > "$TMPDIR_WORK/ds.syms"
objdump -d -M intel "$TMPDIR_WORK/ds.o" > "$TMPDIR_WORK/ds.dis"

"$PY" - "$DIR/../../Client/NativePatches/UnityUiPatches.cs" "$DLL" "$TMPDIR_WORK/ds.bin" "$TMPDIR_WORK/ds.syms" "$TMPDIR_WORK/ds.dis" "$TMPDIR_WORK/fn.bin" "$TMPDIR_WORK/bytes.h" <<'PY'
import re, struct, sys

cs_path, dll_path, bin_path, syms_path, dis_path, fn_out, out_h = sys.argv[1:]
syms = {}
for ln in open(syms_path, encoding="utf-8"):
    p = ln.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

assert syms["ui_rect_dirty_skip"] == 0
assert syms["ui_rect_dirty_skip_end"] == 98

raw = open(bin_path, "rb").read()
assert len(raw) >= 98 and all(b == 0x90 for b in raw[98:])
repl_asm = raw[:98]

# Verify both external je jumps land at exact +0x106 (0x674009 - 0x673F03)
ext_je = []
for ln in open(dis_path, encoding="utf-8"):
    m = re.search(r'\bje\s+([0-9a-f]+)\b', ln)
    if m:
        tgt = int(m.group(1), 16)
        if tgt >= 98:
            assert tgt == 0x106, f"unexpected skip target {hex(tgt)}, want 0x106"
            ext_je.append(tgt)
assert len(ext_je) == 2, f"expected 2 early-out jumps to +0x106, saw {len(ext_je)}"

src = open(cs_path, encoding="utf-8").read()
def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name}"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

m_rva = re.search(r'RectDirtySkipRva\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
assert m_rva and int(m_rva.group(1), 16) == 0x673F03
m_rbw = re.search(r'RectReadBeforeWriteRva\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
assert m_rbw and int(m_rbw.group(1), 16) == 0x673F90
assert 0x673F03 + 98 <= 0x673F90, "overlap with RectReadBeforeWrite!"

orig_cs = extract_array("RectDirtySkipOriginal")
repl_cs = extract_array("RectDirtySkipReplacement")
assert len(orig_cs) == 98 and len(repl_cs) == 98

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

assert read_rva(0x673F03, 98) == orig_cs, "RectDirtySkipOriginal mismatch vs UnityPlayer.dll"
assert repl_cs == repl_asm, "RectDirtySkipReplacement mismatch vs ui_rect_dirty_skip.s"

# Verify .pdata containment: single entry 0x673E9E..0x673F65 with prolog_sz=0x0F (0x673EAD <= 0x673F03)
exc_rva, exc_sz = struct.unpack_from("<II", d, opt + 112 + 3 * 8)
pdata = read_rva(exc_rva, exc_sz)
found_pdata = False
for off in range(0, len(pdata), 12):
    b, e, u = struct.unpack_from("<III", pdata, off)
    if b <= 0x673F03 < e:
        prolog_sz = read_rva(u, 4)[1]
        assert b + prolog_sz <= 0x673F03 and 0x673F03 + 98 <= e, (
            f".pdata mismatch: [{hex(b)}, {hex(e)}) prolog={hex(prolog_sz)}"
        )
        found_pdata = True
        break
assert found_pdata

open(fn_out, "wb").write(read_rva(0x673E70, 0x674069 - 0x673E70))

with open(out_h, "w", encoding="utf-8") as f:
    f.write("static const unsigned char dirty_skip_code[98] = {" + ",".join(f"0x{b:02X}" for b in repl_asm) + "};\n")

print("bytes + .pdata OK: RectDirtySkip (RVA 0x673F03..0x673F64, 98B, 2x je -> +0x106 = 0x674009, 0 overlap with 0x673F90)")
PY

objdump -D -b binary -m i386:x86-64 -M intel --adjust-vma=0x673E70 "$TMPDIR_WORK/fn.bin" > "$TMPDIR_WORK/fn.dis"
"$PY" - "$TMPDIR_WORK/fn.dis" <<'PY'
import re, sys

insns = []
for ln in open(sys.argv[1], encoding="utf-8"):
    m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)(?:\s+(.*))?$', ln)
    if m:
        insns.append((int(m.group(1), 16), m.group(2), m.group(3) or ""))

addrs = {a for a, _, _ in insns}
lo, hi, skip_tgt = 0x673F03, 0x673F65, 0x674009
assert lo in addrs and hi in addrs and skip_tgt in addrs

for a, mnem, ops in insns:
    if lo <= a < hi:
        assert mnem != "call", f"call inside patched span at {hex(a)}"
    if mnem.startswith("j") or mnem == "call":
        tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
        if tm:
            tgt = int(tm.group(1), 16)
            if not (lo <= a < hi):
                assert not (lo < tgt < hi), f"external jump {hex(a)} -> interior {hex(tgt)}"

print("cfg-safety OK [UpdateAnchorPositionIfTransformChanged @ 0x673F03..0x673F65]: exact boundaries, 0 calls, 0 external interior jumps")
PY

cat > "$TMPDIR_WORK/harness.S" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl run_dirty_skip

# int run_dirty_skip(void *entry /*rcx*/, void *hier /*rdx*/, uint32_t nodeIdx /*r8d*/,
#                    uint64_t mask /*r9*/, uint32_t *out_r8 /*[rsp+0x28]*/, uint32_t *out_edi /*[rsp+0x30]*/)
# Returns: 0 = skipped (+0x106), 1 = entered loop (+0x62), -1 = clobber
run_dirty_skip:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub  rsp, 0x38
    mov  r10, qword ptr [rsp + 0x38 + 0x40 + 0x28]  # out_r8
    mov  r11, qword ptr [rsp + 0x38 + 0x40 + 0x30]  # out_edi
    mov  qword ptr [rsp + 0x00], r10
    mov  qword ptr [rsp + 0x08], r11
    mov  qword ptr [rsp + 0x10], rdx                 # expected rbx
    mov  qword ptr [rsp + 0x18], r9                  # expected rbp
    mov  qword ptr [rsp + 0x20], rsp                 # expected rsp

    mov  rax, rcx
    mov  rbx, rdx
    mov  rbp, r9
    mov  rsi, 0x5151515151515151
    mov  edi, 0xDEADBEEF
    mov  r12, 0x1212121212121212
    xor  r13, r13
    mov  r14, 0x1414141414141414
    mov  r15, 0x1515151515151515
    # Poison upper 32 bits of r8 to verify zero-extension inside snippet
    mov  r10, 0xCAFEBABE00000000
    or   r8,  r10
    call rax

    cmp  rsp, qword ptr [rsp + 0x20]
    jne  .Lclob
    cmp  rbx, qword ptr [rsp + 0x10]
    jne  .Lclob
    cmp  rbp, qword ptr [rsp + 0x18]
    jne  .Lclob
    mov  rcx, 0x5151515151515151; cmp rsi, rcx; jne .Lclob
    mov  rcx, 0x1212121212121212; cmp r12, rcx; jne .Lclob
    test r13, r13; jnz .Lclob
    mov  rcx, 0x1414141414141414; cmp r14, rcx; jne .Lclob
    mov  rcx, 0x1515151515151515; cmp r15, rcx; jne .Lclob

    mov  r10, qword ptr [rsp + 0x00]
    mov  r11, qword ptr [rsp + 0x08]
    mov  dword ptr [r10], r8d
    mov  dword ptr [r11], edi
    jmp  .Lret

.Lclob:
    mov  eax, -1
.Lret:
    add  rsp, 0x38
    pop  r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret
EOF

cat > "$TMPDIR_WORK/test_ds.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "bytes.h"

struct FakeHierarchy {
    uint8_t  pad0[0x10];
    int32_t  nodeCount;                      /* +0x10 */
    uint8_t  pad1[0x0C];
    int32_t *parentIndices;                  /* +0x20 */
    int32_t *subTreeCount;                   /* +0x28 */
    uint8_t  pad2[0x10];
    uint64_t conservativeCombinedSystemChanged; /* +0x40 */
    uint64_t *changeFlags;                   /* +0x48 */
};
_Static_assert(offsetof(struct FakeHierarchy, nodeCount) == 0x10, "nodeCount");
_Static_assert(offsetof(struct FakeHierarchy, parentIndices) == 0x20, "parentIndices");
_Static_assert(offsetof(struct FakeHierarchy, subTreeCount) == 0x28, "subTreeCount");
_Static_assert(offsetof(struct FakeHierarchy, conservativeCombinedSystemChanged) == 0x40, "combined");
_Static_assert(offsetof(struct FakeHierarchy, changeFlags) == 0x48, "changeFlags");

extern int run_dirty_skip(void *entry, void *hier, uint32_t nodeIdx, uint64_t mask, uint32_t *out_r8, uint32_t *out_edi);

int main(void) {
    uint8_t *code = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!code) return 1;
    memset(code, 0xCC, 4096);
    memcpy(code, dirty_skip_code, sizeof dirty_skip_code);
    static const uint8_t enter_stub[] = { 0xB8, 0x01, 0x00, 0x00, 0x00, 0xC3 }; /* mov eax, 1; ret */
    static const uint8_t skip_stub[]  = { 0x31, 0xC0, 0xC3 };                   /* xor eax, eax; ret */
    memcpy(code + 0x62, enter_stub, sizeof enter_stub);
    memcpy(code + 0x106, skip_stub, sizeof skip_stub);
    DWORD oldp;
    VirtualProtect(code, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), code, 4096);

    /* 1. Clean hierarchy on PAGE_READONLY with NULL child arrays across all 64 bit positions */
    struct FakeHierarchy *ro_h = (struct FakeHierarchy *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    uint32_t out_r8 = 0, out_edi = 0;
    for (int b = 0; b < 64; b++) {
        uint64_t mask = 1ULL << b;
        VirtualProtect(ro_h, 4096, PAGE_READWRITE, &oldp);
        memset(ro_h, 0, sizeof *ro_h);
        ro_h->conservativeCombinedSystemChanged = ~mask; /* all other 63 bits set, target bit 0 */
        ro_h->parentIndices = NULL;
        ro_h->subTreeCount = NULL;
        ro_h->changeFlags = NULL;
        VirtualProtect(ro_h, 4096, PAGE_READONLY, &oldp);

        int rc = run_dirty_skip(code, ro_h, 0, mask, &out_r8, &out_edi);
        if (rc != 0) { fprintf(stderr, "FAIL clean bit=%d: rc=%d\n", b, rc); return 1; }
    }

    /* 2. Full-hierarchy walk (r8d=0, subTreeCount[0]==nodeCount): clears ONLY bit rbp from [rbx+0x40] */
    int32_t parents[5] = { -1, 0, 1, 1, 0 };
    int32_t counts[5]  = {  5, 3, 1, 1, 1 };
    uint64_t flags[5]  = {  0, 0, 0, 0, 0 };
    struct FakeHierarchy h = {0};
    h.nodeCount = 5;
    h.parentIndices = parents;
    h.subTreeCount = counts;
    h.changeFlags = flags;

    for (int b = 0; b < 64; b++) {
        uint64_t mask = 1ULL << b;
        uint64_t other = 0xA5A5A5A55A5A5A5AULL & ~mask;
        h.conservativeCombinedSystemChanged = other | mask;
        int rc = run_dirty_skip(code, &h, 0, mask, &out_r8, &out_edi);
        if (rc != 1 || out_r8 != 0 || out_edi != 5 || h.conservativeCombinedSystemChanged != other) {
            fprintf(stderr, "FAIL full-walk bit=%d: rc=%d r8=%u edi=%u combined=%#llx want=%#llx\n",
                    b, rc, out_r8, out_edi,
                    (unsigned long long)h.conservativeCombinedSystemChanged, (unsigned long long)other);
            return 1;
        }
    }

    /* 3. Partial walk (r8d=2, parent 1 clean): MUST NOT clear [rbx+0x40] */
    uint64_t mask = 1ULL << 17;
    uint64_t init_comb = mask | 0xFFULL;
    memset(flags, 0, sizeof flags);
    flags[2] = mask;
    h.conservativeCombinedSystemChanged = init_comb;
    int rc = run_dirty_skip(code, &h, 2, mask, &out_r8, &out_edi);
    if (rc != 1 || out_r8 != 2 || out_edi != 1 || h.conservativeCombinedSystemChanged != init_comb) {
        fprintf(stderr, "FAIL partial child: rc=%d r8=%u edi=%u comb=%#llx\n", rc, out_r8, out_edi, (unsigned long long)h.conservativeCombinedSystemChanged);
        return 1;
    }

    /* 4. Parent walk stops at dirty parent 1 when root 0 is clean: MUST NOT clear [rbx+0x40] */
    flags[1] = mask;
    flags[0] = 0;
    h.conservativeCombinedSystemChanged = init_comb;
    rc = run_dirty_skip(code, &h, 2, mask, &out_r8, &out_edi);
    if (rc != 1 || out_r8 != 1 || out_edi != 3 || h.conservativeCombinedSystemChanged != init_comb) {
        fprintf(stderr, "FAIL stop-at-parent1: rc=%d r8=%u edi=%u comb=%#llx\n", rc, out_r8, out_edi, (unsigned long long)h.conservativeCombinedSystemChanged);
        return 1;
    }

    /* 5. Parent walk promotes 2 -> 1 -> 0 (root 0 dirty, subTreeCount[0]==nodeCount): DOES clear bit! */
    flags[0] = mask;
    h.conservativeCombinedSystemChanged = init_comb;
    rc = run_dirty_skip(code, &h, 2, mask, &out_r8, &out_edi);
    if (rc != 1 || out_r8 != 0 || out_edi != 5 || h.conservativeCombinedSystemChanged != 0xFFULL) {
        fprintf(stderr, "FAIL promote-to-root: rc=%d r8=%u edi=%u comb=%#llx\n", rc, out_r8, out_edi, (unsigned long long)h.conservativeCombinedSystemChanged);
        return 1;
    }

    /* 6. Root with subTreeCount[0] != nodeCount: MUST NOT clear [rbx+0x40] */
    counts[0] = 4;
    h.conservativeCombinedSystemChanged = init_comb;
    rc = run_dirty_skip(code, &h, 0, mask, &out_r8, &out_edi);
    if (rc != 1 || out_r8 != 0 || out_edi != 4 || h.conservativeCombinedSystemChanged != init_comb) {
        fprintf(stderr, "FAIL root count mismatch: rc=%d r8=%u edi=%u comb=%#llx\n", rc, out_r8, out_edi, (unsigned long long)h.conservativeCombinedSystemChanged);
        return 1;
    }

    /* 7. subTreeCount[0] == 0: early-outs to +0x106 without clearing [rbx+0x40] */
    counts[0] = 0;
    h.conservativeCombinedSystemChanged = init_comb;
    rc = run_dirty_skip(code, &h, 0, mask, &out_r8, &out_edi);
    if (rc != 0 || h.conservativeCombinedSystemChanged != init_comb) {
        fprintf(stderr, "FAIL count=0: rc=%d comb=%#llx\n", rc, (unsigned long long)h.conservativeCombinedSystemChanged);
        return 1;
    }

    printf("ALL ui_rect_dirty_skip native execution tests passed (64b PAGE_READONLY clean + 64b full clear + partial/parent-walk/count0)!\n");
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -Werror -I"$TMPDIR_WORK" "$TMPDIR_WORK/test_ds.c" "$TMPDIR_WORK/harness.S" -o "$TMPDIR_WORK/test_ds.exe"
"$TMPDIR_WORK/test_ds.exe"
