#!/bin/bash
# Checks UnityUiPatches.CanvasDedup:
# 1. ui_canvas_dedup.s assembles with 0 relocations to exact 248 bytes (0xF8),
#    and all trailing PE-COFF padding bytes are 0x90.
# 2. CanvasDedupOriginal (65B) matches UnityPlayer.dll at RVA 0xEC879C, float constant at
#    RVA 0x1A9A414 is exact 0.5f (0x3F000000), and CanvasDedupRoutine + CanvasDedupSlots in
#    UnityUiPatches.cs match assembled bytes and slot offsets byte-for-byte.
# 3. Disassembles full UpdateCanvasRectTransform (0xEC8580..0xEC8C72) and verifies exact
#    instruction boundaries for [0xEC879C, 0xEC87DD) and 0 branch targets landing strictly inside
#    (0xEC879C, 0xEC87DD).
# 4. Executes the assembled trampoline cave directly on fake RectTransform structs with mock
#    UpdateAnchorPositionIfTransformChanged / SetAnchorMin / SetAnchorMax / SetPivot functions:
#    - Fast path (anchorMin=(+0,+0), anchorMax=(+0,+0), pivot=(+0.5,+0.5)): calls UpdateAnchor
#      exactly once with (rsi, 1), increments s_EnterCounter during call and restores after,
#      calls SetAnchorMin/Max/Pivot 0 times, sets xmm11 == 0.5f (exact 128-bit), preserves all
#      callee-saved GPRs, rbp, rsp, and xmm6..xmm10/xmm12..xmm15.
#    - Slow path (any mismatch, including -0.0f, NaN, non-default anchors/pivot): calls
#      SetAnchorMin(&zero), SetAnchorMax(&zero), SetPivot(rbp+0x40={0.5f,0.5f}) in exact order,
#      leaves s_EnterCounter untouched by cave, sets xmm11 == 0.5f, preserves all ABI regs.
# usage: ui_canvas_dedup_check.sh [path to UnityPlayer.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/c.o" "$here/ui_canvas_dedup.s"
relocs=$(objdump -r "$t/c.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: ui_canvas_dedup.s produced relocations"; objdump -r "$t/c.o"; exit 1; }
objcopy -O binary -j .text "$t/c.o" "$t/c.bin"
nm "$t/c.o" > "$t/c.nm"

"$py" - "$here/../../Client/NativePatches/UnityUiPatches.cs" "$dll" "$t/c.bin" "$t/c.nm" "$t/fn.bin" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs, dll_path, c_bin, c_nm, fn_out, out_h = sys.argv[1:]

syms = {}
for line in open(c_nm, encoding='utf-8'):
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

assert syms.get('ui_canvas_dedup') == 0, f'unexpected start offset: {syms.get("ui_canvas_dedup")}'
end_off = syms['ui_canvas_dedup_end']
assert end_off == 248, f'unexpected end offset: {end_off}, want 248'

raw = open(c_bin, 'rb').read()
assert len(raw) >= end_off, f'assembled binary truncated: {len(raw)}'
assert all(b == 0x90 for b in raw[end_off:]), f'non-NOP trailing COFF padding: {raw[end_off:].hex(" ")}'
cave_asm = raw[:end_off]

slot_names = [
    ('ui_canvas_dedup_slot_enter_cnt',      0x1CF9AAC, 'SLOT_ENTER_CNT'),
    ('ui_canvas_dedup_slot_update_anchor',  0x673E70,  'SLOT_UPDATE_ANCHOR'),
    ('ui_canvas_dedup_slot_vec2_zero',      0x1CFF450, 'SLOT_VEC2_ZERO'),
    ('ui_canvas_dedup_slot_set_anchor_min', 0x4B1D0,   'SLOT_SET_ANCHOR_MIN'),
    ('ui_canvas_dedup_slot_set_anchor_max', 0x4B2A0,   'SLOT_SET_ANCHOR_MAX'),
    ('ui_canvas_dedup_slot_set_pivot',      0x4B440,   'SLOT_SET_PIVOT'),
    ('ui_canvas_dedup_slot_resume',         0xEC87DD,  'SLOT_RESUME'),
]
expected_slots = [(syms[s], rva) for s, rva, _ in slot_names]

src = open(cs, encoding='utf-8').read()
def parse_byte_array(name):
    m = re.search(rf'{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing {name} in UnityUiPatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

m_rva = re.search(r'CanvasDedupRva\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
assert m_rva and int(m_rva.group(1), 16) == 0xEC879C, 'CanvasDedupRva mismatch'

orig_cs = parse_byte_array('CanvasDedupOriginal')
cave_cs = parse_byte_array('CanvasDedupRoutine')
assert len(orig_cs) == 65, f'expected 65B original, got {len(orig_cs)}'
assert len(cave_cs) == end_off, f'expected {end_off}B routine, got {len(cave_cs)}'

m_slots = re.search(r'CanvasDedupSlots\s*=\s*\{(.*?)\}\s*;', src, re.S)
assert m_slots, 'missing CanvasDedupSlots in UnityUiPatches.cs'
cs_slots = [(int(a, 16), int(b, 16)) for a, b in re.findall(r'\(\s*0x([0-9A-Fa-f]+)\s*,\s*0x([0-9A-Fa-f]+)\s*\)', m_slots.group(1))]
assert cs_slots == expected_slots, f'CanvasDedupSlots mismatch:\n  cs:  {cs_slots}\n  asm: {expected_slots}'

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

dll_orig = read_rva(0xEC879C, 65)
assert orig_cs == dll_orig, f'Original mismatch:\n  cs:  {orig_cs.hex(" ")}\n  dll: {dll_orig.hex(" ")}'
assert cave_cs == cave_asm, f'Routine mismatch:\n  cs:  {cave_cs.hex(" ")}\n  asm: {cave_asm.hex(" ")}'

# Verify float constant at RVA 0x1A9A414 is exact +0.5f (0x3F000000)
const_05 = struct.unpack('<I', read_rva(0x1A9A414, 4))[0]
assert const_05 == 0x3F000000, f'constant at 0x1A9A414 = {hex(const_05)}, expected 0x3F000000'

# Dump full UpdateCanvasRectTransform (0xEC8580..0xEC8C72) for CFG audit
open(fn_out, 'wb').write(read_rva(0xEC8580, 0xEC8C72 - 0xEC8580))

with open(out_h, 'w', encoding='utf-8') as f:
    f.write(f'static const unsigned char dedup_code[{len(cave_asm)}] = {{{",".join(str(b) for b in cave_asm)}}};\n')
    for s, _, macro in slot_names:
        f.write(f'#define {macro} {syms[s]}\n')

print(f'bytes OK: CanvasDedup (RVA 0xEC879C, 65B -> 0xEC87DD, cave {len(cave_asm)}B, _real@0x1A9A414=0x3F000000) matches DLL & UnityUiPatches.cs')
EOF

objdump -D -b binary -m i386:x86-64 -M intel --adjust-vma=0xEC8580 "$t/fn.bin" > "$t/fn.dis"
"$py" - "$t/fn.dis" <<'EOF'
import re, sys

insns = []
for ln in open(sys.argv[1], encoding='utf-8'):
    m = re.match(r'^\s*([0-9a-f]+):\s+([0-9a-f ]+?)\t(\S+)(?:\s+(.*))?$', ln)
    if m:
        insns.append((int(m.group(1), 16), m.group(3), m.group(4) or ''))

addrs = {a for a, _, _ in insns}
lo, hi = 0xEC879C, 0xEC87DD
assert lo in addrs and hi in addrs, f'non-instruction boundary [{hex(lo)}, {hex(hi)})'

entry_jumps = []
for a, mnem, ops in insns:
    if mnem.startswith('j') or mnem == 'call':
        tm = re.search(r'0x([0-9a-f]+)', ops)
        if tm:
            tgt = int(tm.group(1), 16)
            assert not (lo < tgt < hi), f'branch from {hex(a)} targets strictly inside ({hex(lo)}, {hex(hi)}) at {hex(tgt)}'
            if tgt == lo:
                entry_jumps.append(hex(a))

print(f'cfg-safety OK [UpdateCanvasRectTransform]: exact boundaries [0xEC879C, 0xEC87DD), 0 interior jumps, entry jumps from {entry_jumps}')
EOF

cat > "$t/harness.S" <<'EOF'
.intel_syntax noprefix
.text
# void run_canvas_dedup(void *cave, void *rect_transform, void *fake_rbp, uint64_t *regs_out)
# Simulates jumping from UpdateCanvasRectTransform at 0xEC879C into the cave with:
#   rsp % 16 == 0 and 32B shadow space at [rsp..rsp+0x1F],
#   rsi = rect_transform, rbp = fake_rbp,
#   callee-saved GPRs & XMMs loaded with sentinels (xmm11 poisoned to prove overwrite).
# Cave returns by jumping to dedup_resume_label (patched into SLOT_RESUME).
# regs_out: [0..7] rbx, rbp, rsi, rdi, r12, r13, r14, r15; [8] rsp_delta; [9..28] xmm6..xmm15 (lo, hi).
.globl run_canvas_dedup, dedup_resume_label
run_canvas_dedup:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    # 8 pushes (64B) + return addr (8B) -> rsp % 16 == 8; sub 0xE8 -> rsp % 16 == 0!
    sub rsp, 0xE8
    movdqu [rsp + 0x40], xmm6;  movdqu [rsp + 0x50], xmm7
    movdqu [rsp + 0x60], xmm8;  movdqu [rsp + 0x70], xmm9
    movdqu [rsp + 0x80], xmm10; movdqu [rsp + 0x90], xmm11
    movdqu [rsp + 0xA0], xmm12; movdqu [rsp + 0xB0], xmm13
    movdqu [rsp + 0xC0], xmm14; movdqu [rsp + 0xD0], xmm15
    mov [rsp + 0x28], r9        # save regs_out
    mov [rsp + 0x30], rsp       # save expected rsp
    mov rax, rcx                # cave
    mov rsi, rdx                # RectTransform*
    mov rbp, r8                 # fake_rbp
    # Load sentinels into xmm6..xmm15 (xmm11 intentionally poisoned)
    mov r10, 0x030405060708090A
    mov r11, 0x1213141516171819
    mov rbx, 0x0101010101010101
    movq xmm2, r11
    movq xmm6,  r10; punpcklqdq xmm6,  xmm2; add r10, rbx
    movq xmm7,  r10; punpcklqdq xmm7,  xmm2; add r10, rbx
    movq xmm8,  r10; punpcklqdq xmm8,  xmm2; add r10, rbx
    movq xmm9,  r10; punpcklqdq xmm9,  xmm2; add r10, rbx
    movq xmm10, r10; punpcklqdq xmm10, xmm2; add r10, rbx
    mov rcx, 0xDEADBEEFCAFEBABE
    movq xmm11, rcx; punpcklqdq xmm11, xmm2; add r10, rbx
    movq xmm12, r10; punpcklqdq xmm12, xmm2; add r10, rbx
    movq xmm13, r10; punpcklqdq xmm13, xmm2; add r10, rbx
    movq xmm14, r10; punpcklqdq xmm14, xmm2; add r10, rbx
    movq xmm15, r10; punpcklqdq xmm15, xmm2
    mov rbx, 0x1111222233334444
    mov rdi, 0x4444555566667777
    mov r12, 0x5555666677778888
    mov r13, 0x6666777788889999
    mov r14, 0x777788889999AAAA
    mov r15, 0x88889999AAAABBBB
    jmp rax

dedup_resume_label:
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

struct FakeRectTransform {
    uint8_t pad0[0xC8];
    uint32_t anchorMinX; /* +0xC8 */
    uint32_t anchorMinY; /* +0xCC */
    uint32_t anchorMaxX; /* +0xD0 */
    uint32_t anchorMaxY; /* +0xD4 */
    uint8_t pad1[0x10];  /* +0xD8..+0xE7: anchoredPosition, sizeDelta */
    uint32_t pivotX;     /* +0xE8 */
    uint32_t pivotY;     /* +0xEC */
};
_Static_assert(offsetof(struct FakeRectTransform, anchorMinX) == 0xC8, "anchorMin+0xC8");
_Static_assert(offsetof(struct FakeRectTransform, anchorMaxX) == 0xD0, "anchorMax+0xD0");
_Static_assert(offsetof(struct FakeRectTransform, pivotX) == 0xE8, "pivot+0xE8");

struct CallEvent {
    int kind; /* 1=UpdateAnchor, 2=SetAnchorMin, 3=SetAnchorMax, 4=SetPivot */
    const void *rt;
    const void *arg_ptr;
    uint8_t arg_bool;
    uint32_t vx, vy;
    int32_t enter_cnt_during;
};

static int32_t g_enter_counter = 0;
static uint32_t g_vec2_zero[2] = { 0x00000000u, 0x00000000u };
static struct CallEvent g_log[16];
static int g_log_n = 0;
static int g_mutate_during_pass1 = 0;

static void reset_log(int32_t initial_enter)
{
    g_enter_counter = initial_enter;
    g_log_n = 0;
    g_mutate_during_pass1 = 0;
    memset(g_log, 0, sizeof g_log);
}

static void __attribute__((ms_abi)) mock_update_anchor(void *rt_raw, uint8_t send_notif)
{
    /* Exercise aligned SSE stack access inside mock to verify 16-byte stack alignment */
    volatile __attribute__((aligned(16))) uint64_t stack_probe[2] = { 1, 2 };
    (void)stack_probe;
    if (g_log_n < 16) {
        g_log[g_log_n++] = (struct CallEvent){
            .kind = 1, .rt = rt_raw, .arg_bool = send_notif, .enter_cnt_during = g_enter_counter
        };
    }
    struct FakeRectTransform *rt = (struct FakeRectTransform *)rt_raw;
    if (g_mutate_during_pass1 == 1) rt->anchorMinX = 0x3E800000u;      /* 0.25f */
    else if (g_mutate_during_pass1 == 2) rt->anchorMaxY = 0x3F800000u; /* 1.0f */
    else if (g_mutate_during_pass1 == 3) rt->pivotX = 0x00000000u;     /* 0.0f */
    else if (g_mutate_during_pass1 == 4) rt->pivotY = 0x80000000u;     /* -0.0f */
}

static uint8_t __attribute__((ms_abi)) mock_set_anchor_min(const void *rt, const uint32_t *v)
{
    if (g_log_n < 16) {
        g_log[g_log_n++] = (struct CallEvent){
            .kind = 2, .rt = rt, .arg_ptr = v, .vx = v[0], .vy = v[1], .enter_cnt_during = g_enter_counter
        };
    }
    return 0;
}

static uint8_t __attribute__((ms_abi)) mock_set_anchor_max(const void *rt, const uint32_t *v)
{
    if (g_log_n < 16) {
        g_log[g_log_n++] = (struct CallEvent){
            .kind = 3, .rt = rt, .arg_ptr = v, .vx = v[0], .vy = v[1], .enter_cnt_during = g_enter_counter
        };
    }
    return 0;
}

static uint8_t __attribute__((ms_abi)) mock_set_pivot(const void *rt, const uint32_t *v)
{
    if (g_log_n < 16) {
        g_log[g_log_n++] = (struct CallEvent){
            .kind = 4, .rt = rt, .arg_ptr = v, .vx = v[0], .vy = v[1], .enter_cnt_during = g_enter_counter
        };
    }
    return 0;
}

extern void run_canvas_dedup(void *cave, void *rt, void *fake_rbp, uint64_t *regs_out);
extern char dedup_resume_label[];

static uint32_t f2u(float f)
{
    uint32_t u;
    memcpy(&u, &f, sizeof u);
    return u;
}

static int check_regs(const char *label, const uint64_t regs[29], const void *want_rbp, const void *want_rsi)
{
    const uint64_t want[9] = {
        0x1111222233334444ULL,
        (uint64_t)(uintptr_t)want_rbp,
        (uint64_t)(uintptr_t)want_rsi,
        0x4444555566667777ULL,
        0x5555666677778888ULL,
        0x6666777788889999ULL,
        0x777788889999AAAAULL,
        0x88889999AAAABBBBULL,
        0ULL,
    };
    for (int i = 0; i < 9; i++) {
        if (regs[i] != want[i]) {
            fprintf(stderr, "FAIL [%s]: gpr[%d]=%#llx want %#llx\n",
                    label, i, (unsigned long long)regs[i], (unsigned long long)want[i]);
            return 1;
        }
    }
    uint64_t lo = 0x030405060708090AULL;
    const uint64_t hi = 0x1213141516171819ULL;
    for (int xi = 0; xi < 10; xi++) {
        uint64_t wlo = (xi == 5) ? 0x000000003F000000ULL : lo; /* xmm11 = {0.5f, 0, 0, 0} */
        uint64_t whi = (xi == 5) ? 0x0000000000000000ULL : hi;
        if (regs[9 + xi * 2] != wlo || regs[10 + xi * 2] != whi) {
            fprintf(stderr, "FAIL [%s]: xmm%d got=(%#llx,%#llx) want=(%#llx,%#llx)\n",
                    label, 6 + xi,
                    (unsigned long long)regs[9 + xi * 2], (unsigned long long)regs[10 + xi * 2],
                    (unsigned long long)wlo, (unsigned long long)whi);
            return 1;
        }
        lo += 0x0101010101010101ULL;
    }
    return 0;
}

static int check_fast(const char *label, void *cave, struct FakeRectTransform *rt,
                      uint8_t *fake_rbp, int32_t init_enter)
{
    uint64_t regs[29] = {0};
    reset_log(init_enter);
    run_canvas_dedup(cave, rt, fake_rbp, regs);
    if (check_regs(label, regs, fake_rbp, rt)) return 1;
    if (g_log_n != 1 || g_log[0].kind != 1 || g_log[0].rt != rt || g_log[0].arg_bool != 1 ||
        g_log[0].enter_cnt_during != init_enter + 1 || g_enter_counter != init_enter) {
        fprintf(stderr, "FAIL [%s]: fast-path calls=%d kind=%d rt=%p bool=%u enter_during=%d enter_after=%d\n",
                label, g_log_n, g_log[0].kind, g_log[0].rt, g_log[0].arg_bool,
                g_log[0].enter_cnt_during, g_enter_counter);
        return 1;
    }
    return 0;
}

static int check_slow(const char *label, void *cave, struct FakeRectTransform *rt,
                      uint8_t *fake_rbp, int32_t init_enter)
{
    uint64_t regs[29] = {0};
    memset(fake_rbp + 0x40, 0xCC, 8);
    reset_log(init_enter);
    run_canvas_dedup(cave, rt, fake_rbp, regs);
    if (check_regs(label, regs, fake_rbp, rt)) return 1;
    if (g_enter_counter != init_enter) {
        fprintf(stderr, "FAIL [%s]: slow-path mutated s_EnterCounter: %d != %d\n",
                label, g_enter_counter, init_enter);
        return 1;
    }
    if (g_log_n != 3 ||
        g_log[0].kind != 2 || g_log[0].rt != rt || g_log[0].arg_ptr != g_vec2_zero || g_log[0].vx != 0 || g_log[0].vy != 0 ||
        g_log[1].kind != 3 || g_log[1].rt != rt || g_log[1].arg_ptr != g_vec2_zero || g_log[1].vx != 0 || g_log[1].vy != 0 ||
        g_log[2].kind != 4 || g_log[2].rt != rt || g_log[2].arg_ptr != (fake_rbp + 0x40) ||
        g_log[2].vx != 0x3F000000u || g_log[2].vy != 0x3F000000u) {
        fprintf(stderr, "FAIL [%s]: slow-path call mismatch (n=%d kinds=[%d,%d,%d] pivot=(%#x,%#x))\n",
                label, g_log_n, g_log[0].kind, g_log[1].kind, g_log[2].kind, g_log[2].vx, g_log[2].vy);
        return 1;
    }
    return 0;
}

int main(void)
{
    uint8_t *cave = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!cave) { fprintf(stderr, "FAIL: VirtualAlloc(cave)\n"); return 1; }
    memcpy(cave, dedup_code, sizeof dedup_code);
    *(uint64_t *)(cave + SLOT_ENTER_CNT)      = (uint64_t)(uintptr_t)&g_enter_counter;
    *(uint64_t *)(cave + SLOT_UPDATE_ANCHOR)  = (uint64_t)(uintptr_t)&mock_update_anchor;
    *(uint64_t *)(cave + SLOT_VEC2_ZERO)      = (uint64_t)(uintptr_t)g_vec2_zero;
    *(uint64_t *)(cave + SLOT_SET_ANCHOR_MIN) = (uint64_t)(uintptr_t)&mock_set_anchor_min;
    *(uint64_t *)(cave + SLOT_SET_ANCHOR_MAX) = (uint64_t)(uintptr_t)&mock_set_anchor_max;
    *(uint64_t *)(cave + SLOT_SET_PIVOT)      = (uint64_t)(uintptr_t)&mock_set_pivot;
    *(uint64_t *)(cave + SLOT_RESUME)         = (uint64_t)(uintptr_t)dedup_resume_label;

    DWORD oldp;
    VirtualProtect(cave, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), cave, 4096);

    __attribute__((aligned(16))) uint8_t fake_frame[0x80];
    memset(fake_frame, 0xAA, sizeof fake_frame);

    struct FakeRectTransform rt;
    int failed = 0;

    /* 1. Fast path: exact (+0,+0) / (+0,+0) / (+0.5,+0.5), s_EnterCounter == 0 and nested == 3 */
    memset(&rt, 0, sizeof rt);
    rt.pivotX = 0x3F000000u; rt.pivotY = 0x3F000000u;
    failed |= check_fast("fast enter=0", cave, &rt, fake_frame, 0);
    failed |= check_fast("fast enter=3", cave, &rt, fake_frame, 3);

    /* 2. Slow path cases: every single component mismatch + -0.0f + NaN + fresh canvas */
    struct { const char *name; uint32_t minX, minY, maxX, maxY, pivX, pivY; } slow_cases[] = {
        { "anchorMin.x=0.1f",   f2u(0.1f),  0,          0,          0,          0x3F000000u, 0x3F000000u },
        { "anchorMin.y=1.0f",   0,          f2u(1.0f),  0,          0,          0x3F000000u, 0x3F000000u },
        { "anchorMin.x=-0.0f",  0x80000000u,0,          0,          0,          0x3F000000u, 0x3F000000u },
        { "anchorMin.y=-0.0f",  0,          0x80000000u,0,          0,          0x3F000000u, 0x3F000000u },
        { "anchorMax.x=0.5f",   0,          0,          f2u(0.5f),  0,          0x3F000000u, 0x3F000000u },
        { "anchorMax.y=1.0f",   0,          0,          0,          f2u(1.0f),  0x3F000000u, 0x3F000000u },
        { "anchorMax.x=-0.0f",  0,          0,          0x80000000u,0,          0x3F000000u, 0x3F000000u },
        { "anchorMax.y=-0.0f",  0,          0,          0,          0x80000000u,0x3F000000u, 0x3F000000u },
        { "pivot.x=0.0f",       0,          0,          0,          0,          0x00000000u, 0x3F000000u },
        { "pivot.y=1.0f",       0,          0,          0,          0,          0x3F000000u, f2u(1.0f)   },
        { "pivot.x=-0.5f",      0,          0,          0,          0,          0xBF000000u, 0x3F000000u },
        { "pivot.y=NaN",        0,          0,          0,          0,          0x3F000000u, 0x7FC00000u },
        { "fresh canvas",       0,          0,          f2u(1.0f),  f2u(1.0f),  0x3F000000u, 0x3F000000u },
    };

    for (size_t i = 0; i < sizeof(slow_cases) / sizeof(slow_cases[0]); i++) {
        memset(&rt, 0, sizeof rt);
        rt.anchorMinX = slow_cases[i].minX;
        rt.anchorMinY = slow_cases[i].minY;
        rt.anchorMaxX = slow_cases[i].maxX;
        rt.anchorMaxY = slow_cases[i].maxY;
        rt.pivotX     = slow_cases[i].pivX;
        rt.pivotY     = slow_cases[i].pivY;
        failed |= check_slow(slow_cases[i].name, cave, &rt, fake_frame, (int32_t)(i % 3));
    }

    /* 3. Post-Pass-1 callback mutation cases: managed OnRectTransformDimensionsChange mutates
     *    root anchorMin/anchorMax/pivot during Pass 1 -> cave MUST fall through to .Lslow! */
    const char *mut_names[4] = {
        "pass1 mutates anchorMin.x",
        "pass1 mutates anchorMax.y",
        "pass1 mutates pivot.x",
        "pass1 mutates pivot.y=-0.0f",
    };
    for (int mk = 1; mk <= 4; mk++) {
        uint64_t regs[29] = {0};
        int32_t init_enter = mk;
        memset(&rt, 0, sizeof rt);
        rt.pivotX = 0x3F000000u;
        rt.pivotY = 0x3F000000u;
        memset(fake_frame + 0x40, 0xCC, 8);
        reset_log(init_enter);
        g_mutate_during_pass1 = mk;
        run_canvas_dedup(cave, &rt, fake_frame, regs);
        if (check_regs(mut_names[mk - 1], regs, fake_frame, &rt)) { failed = 1; continue; }
        if (g_enter_counter != init_enter) {
            fprintf(stderr, "FAIL [%s]: enter_counter leaked %d != %d\n", mut_names[mk - 1], g_enter_counter, init_enter);
            failed = 1;
            continue;
        }
        if (g_log_n != 4 ||
            g_log[0].kind != 1 || g_log[0].rt != &rt || g_log[0].arg_bool != 1 || g_log[0].enter_cnt_during != init_enter + 1 ||
            g_log[1].kind != 2 || g_log[1].rt != &rt || g_log[1].arg_ptr != g_vec2_zero || g_log[1].enter_cnt_during != init_enter ||
            g_log[2].kind != 3 || g_log[2].rt != &rt || g_log[2].arg_ptr != g_vec2_zero || g_log[2].enter_cnt_during != init_enter ||
            g_log[3].kind != 4 || g_log[3].rt != &rt || g_log[3].arg_ptr != (fake_frame + 0x40) ||
            g_log[3].vx != 0x3F000000u || g_log[3].vy != 0x3F000000u || g_log[3].enter_cnt_during != init_enter) {
            fprintf(stderr, "FAIL [%s]: expected UpdateAnchor + 3 slow setters, got n=%d kinds=[%d,%d,%d,%d]\n",
                    mut_names[mk - 1], g_log_n, g_log[0].kind, g_log[1].kind, g_log[2].kind, g_log[3].kind);
            failed = 1;
        }
    }

    VirtualFree(cave, 0, MEM_RELEASE);
    if (!failed)
        printf("OK: ui_canvas_dedup passed 2 fast-path, %zu slow-path, and 4 post-Pass-1 mutation cases (s_EnterCounter, xmm11=0.5f, ABI regs verified)\n",
               sizeof(slow_cases) / sizeof(slow_cases[0]));
    return failed;
}
EOF

gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/harness.S"
"$t/run"
