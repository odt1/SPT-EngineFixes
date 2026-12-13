#!/usr/bin/env bash
# Verification harness for UnityLodLoopV2Patch v3 upgrade (Wave B1 + A1):
#   tools/asm/lod_loop_v3.s @ RVA 0x4FC7C0 (-> 0x4FC872) + Native/lodloop.c.
#
# Checks:
# 1. lod_loop_v3.s assembles with 0 relocations to exact trampoline delimited by
#    lod_loop_v3_end, all trailing COFF padding == 0x90, zero VEX/AVX/SSE4/BMI insns.
# 2. Original (19B) matches UnityPlayer.dll at RVA 0x4FC7C0; RoutineV3, slot offsets,
#    RVAs (TargetRva, BackRva, MaskRva, SqrtRva, GlobalMgrRva), and pure LF endings in
#    UnityLodLoopV2Patch.cs match byte-for-byte.
# 3. CFG safety audit on UnityPlayer.dll!LODGroupManager::CalculateLODMasks (0x4FC670..0x4FC8A3).
# 4. Native/lodloop.c compiles clean (-std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off),
#    has 0 undefined symbols, links clean as UCRT DLL with 0 msvcrt.dll imports, and
#    EngineFixesLodLoopV3Sse2 has 0 VEX/AVX/SSE3/SSSE3/SSE4/POPCNT/non-rep-bsf BMI insns.
# 5. Native x64 execution harness runs BOTH EngineFixesLodLoopV3Avx2 and EngineFixesLodLoopV3Sse2
#    through the assembled trampoline in Unity's exact CalculateLODMasks stack frame against
#    the bit-exact C oracle of CalculateLODMask across all V2 edge cases PLUS V3 CrossFade
#    ULP-boundary sweeps, inline SpeedTree/Animated (0 slow calls), A1 multi-manager guard,
#    8-residue alignment stress, PAGE_NOACCESS guards, and 4096-slot randomized fuzzing.
# usage: lod_loop_v3_check.sh [path to UnityPlayer.dll]
set -euo pipefail

if [[ -d "/c/msys64/ucrt64/bin" ]]; then
    export PATH="/c/msys64/ucrt64/bin:$PATH"
fi

here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/v3.o" "$here/lod_loop_v3.s"
relocs=$(objdump -r "$t/v3.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: lod_loop_v3.s produced relocations"; objdump -r "$t/v3.o"; exit 1; }
objcopy -O binary -j .text "$t/v3.o" "$t/v3.bin"
nm -n "$t/v3.o" > "$t/v3.nm"
objdump -d -M intel "$t/v3.o" > "$t/v3.dis"

# Compile Native/lodloop.c object + standalone UCRT DLL sanity check
gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    -c "$here/../../Native/lodloop.c" -o "$t/lodloop.o"
undefs=$(nm -u "$t/lodloop.o" | wc -l)
test "$undefs" -eq 0 || { echo "FAIL: Native/lodloop.c has undefined external symbols:"; nm -u "$t/lodloop.o"; exit 1; }
objdump -d -M intel "$t/lodloop.o" > "$t/lodloop.dis"

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    -shared -Wl,--kill-at -static-libgcc \
    -o "$t/lodloop_test.dll" "$here/../../Native/lodloop.c"
if objdump -p "$t/lodloop_test.dll" | grep -qi 'msvcrt\.dll'; then
    echo "FAIL: lodloop.c unexpectedly links msvcrt.dll!" >&2
    exit 1
fi

"$py" - "$here/../../Client/NativePatches/UnityLodLoopV2Patch.cs" "$dll" "$t/v3.bin" "$t/v3.nm" "$t/v3.dis" "$t/lodloop.dis" "$t/fn.bin" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs_path, dll_path, bin_path, nm_path, dis_path, c_dis_path, fn_out, out_h = sys.argv[1:]

syms = {}
for line in open(nm_path, encoding='utf-8'):
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

start = syms['lod_loop_v3_trampoline']
end   = syms['lod_loop_v3_end']
fn_slot      = syms['lod_v3_fn_slot'] - start
back_slot    = syms['lod_v3_back_slot'] - start
runtime_slot = syms['lod_v3_runtime_slot'] - start

assert start == 0, f'unexpected trampoline start: {start}'
assert fn_slot % 8 == 0 and back_slot % 8 == 0 and runtime_slot % 8 == 0

raw = open(bin_path, 'rb').read()
assert len(raw) >= end, f'assembled binary truncated: {len(raw)} < {end}'
assert all(b == 0x90 for b in raw[end:]), f'non-NOP trailing COFF padding: {raw[end:].hex(" ")}'
tramp_asm = raw[start:end]

# Audit trampoline disassembly: pure baseline x86-64 + SSE1 movss (ZERO VEX/AVX/SSE4/BMI)
tramp_insns = []
for ln in open(dis_path, encoding='utf-8'):
    m = re.match(r'^\s*([0-9a-f]+):\s+((?:[0-9a-f]{2} )+)\s*(\S+)(?:\s+(.*))?$', ln)
    if m:
        addr = int(m.group(1), 16)
        if addr < fn_slot:
            tramp_insns.append((addr, m.group(2).strip().split(), m.group(3), (m.group(4) or '').strip()))

assert len(tramp_insns) >= 15
for a, hb, mn, ops in tramp_insns:
    assert not mn.startswith('v'), f'trampoline contains VEX/AVX mnemonic at {hex(a)}: {mn} {ops}'
    assert hb[0] not in ('c4', 'c5', '62'), f'trampoline contains VEX/EVEX prefix at {hex(a)}: {hb}'
    hj = ' '.join(hb)
    assert '0f 38' not in hj and '0f 3a' not in hj, f'trampoline contains SSSE3/SSE4 opcode at {hex(a)}: {hj}'

# Audit Native/lodloop.c SSE2 functions: ZERO VEX/AVX/SSE3/SSSE3/SSE4/POPCNT/BMI (excluding rep-bsf F3 0F BC)
c_txt = open(c_dis_path, encoding='utf-8').read()
c_funcs = re.split(r'\n(?=[0-9a-f]+ <[^>]+>:)', c_txt)
sse2_checked = 0
avx2_checked = 0
forbidden_mnems = {
    'lzcnt', 'blsr', 'blsi', 'blsmsk', 'andn', 'bextr', 'bzhi', 'mulx', 'pdep', 'pext',
    'rorx', 'sarx', 'shlx', 'shrx', 'popcnt', 'pshufb', 'palignr', 'ptest', 'roundss', 'roundps',
    'insertps', 'extractps', 'blendps', 'blendvps', 'pblendvb', 'pblendw', 'dpps', 'haddps',
    'hsubps', 'addsubps', 'movshdup', 'movsldup', 'movddup', 'lddqu', 'pmulld', 'pcmpeqq',
}
for fn in c_funcs:
    fm = re.match(r'^[0-9a-f]+ <([^>]+)>:', fn)
    if not fm:
        continue
    fname = fm.group(1)
    if 'Avx2' in fname or 'avx2' in fname:
        avx2_checked += 1
        continue
    sse2_checked += 1
    for ln in fn.splitlines():
        im = re.match(r'^\s*([0-9a-f]+):\s+((?:[0-9a-f]{2} )+)\s*(\S+)(?:\s+(.*))?$', ln)
        if not im:
            continue
        hb = im.group(2).strip().split()
        mn = im.group(3)
        assert not mn.startswith('v'), f'{fname} contains VEX/AVX mnemonic: {mn} ({ln.strip()})'
        assert mn not in forbidden_mnems, f'{fname} contains non-SSE2 mnemonic: {mn} ({ln.strip()})'
        assert hb[0] not in ('c4', 'c5', '62'), f'{fname} contains VEX/EVEX prefix: {hb}'
        hj = ' '.join(hb)
        assert '0f 38' not in hj and '0f 3a' not in hj, f'{fname} contains SSSE3/SSE4 opcode: {hj} ({mn})'

assert sse2_checked >= 2 and avx2_checked >= 2, f'unexpected function counts sse2={sse2_checked} avx2={avx2_checked}'

# Check UnityLodLoopV2Patch.cs line endings, constants, and byte arrays
cs_raw = open(cs_path, 'rb').read()
crlf_cnt = cs_raw.count(b'\r\n')
bare_lf = cs_raw.count(b'\n') - crlf_cnt
assert (crlf_cnt == 0 and bare_lf > 0) or (crlf_cnt > 0 and bare_lf == 0), (
    f'UnityLodLoopV2Patch.cs has mixed line endings (CRLF={crlf_cnt}, bare_LF={bare_lf})'
)
src = cs_raw.decode('utf-8')

def parse_const(name):
    m = re.search(rf'const\s+(?:long|int)\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f'missing const {name} in UnityLodLoopV2Patch.cs'
    return int(m.group(1), 16)

assert parse_const('TargetRva')     == 0x4FC7C0
assert parse_const('BackRva')       == 0x4FC872
assert parse_const('MaskRva')       == 0x4FC400
assert parse_const('SqrtRva')       == 0x18343FC
assert parse_const('GlobalMgrRva')  == 0x1CF96A0
assert parse_const('V3FnSlot')      == fn_slot
assert parse_const('V3BackSlot')    == back_slot
assert parse_const('V3RuntimeSlot') == runtime_slot

def parse_byte_array(name):
    m = re.search(rf'{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing {name} in UnityLodLoopV2Patch.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

orig_cs = parse_byte_array('Original')
v3_cs   = parse_byte_array('RoutineV3')
assert len(orig_cs) == 19, f'expected 19B Original, got {len(orig_cs)}'
assert v3_cs == tramp_asm, f'RoutineV3 mismatch (cs={len(v3_cs)}B, asm={len(tramp_asm)}B)'

# Verify DLL bytes at RVA 0x4FC7C0 and epilogue landing at 0x4FC872
d = open(dll_path, 'rb').read()
e = struct.unpack_from('<I', d, 0x3C)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
secs = [struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8) for s in range(n)]

def read_rva(rva, ln):
    for vs, va, rs, rp in secs:
        if va <= rva < va + max(vs, rs):
            off = rva - va + rp
            return d[off:off+ln]
    raise RuntimeError(f'RVA {hex(rva)} not found')

dll_orig = read_rva(0x4FC7C0, 19)
assert orig_cs == dll_orig, f'Original mismatch vs DLL:\n  cs:  {orig_cs.hex(" ")}\n  dll: {dll_orig.hex(" ")}'
# 0x4FC872: mov r13, qword ptr [rsp+0x98] (4C 8B AC 24 98 00 00 00)
epilog_landing = bytes([0x4C, 0x8B, 0xAC, 0x24, 0x98, 0x00, 0x00, 0x00])
assert read_rva(0x4FC872, 8) == epilog_landing, 'epilogue landing at 0x4FC872 mismatch'
open(fn_out, 'wb').write(read_rva(0x4FC670, 0x4FC8A3 - 0x4FC670))

with open(out_h, 'w', encoding='utf-8') as f:
    f.write(f'static const unsigned char routine_v3[{len(tramp_asm)}] = {{{",".join(str(b) for b in tramp_asm)}}};\n')
    f.write(f'#define V3_FN_SLOT 0x{fn_slot:X}\n')
    f.write(f'#define V3_BACK_SLOT 0x{back_slot:X}\n')
    f.write(f'#define V3_RUNTIME_SLOT 0x{runtime_slot:X}\n')

print(f'bytes OK: Original (19B @ 0x4FC7C0) matches DLL; RoutineV3 ({len(tramp_asm)}B, {len(tramp_insns)} baseline insns, 0 VEX) '
      f'matches lod_loop_v3.s & UnityLodLoopV2Patch.cs; lodloop.c ISA audit OK (sse2_fns={sse2_checked}, avx2_fns={avx2_checked})')
EOF

objdump -D -b binary -m i386:x86-64 -M intel --adjust-vma=0x4FC670 "$t/fn.bin" > "$t/fn.dis"
"$py" - "$t/fn.dis" <<'EOF'
import re, sys

insns = []
for ln in open(sys.argv[1], encoding='utf-8'):
    m = re.match(r'^\s*([0-9a-f]+):\s+([0-9a-f ]+?)\t(\S+)(?:\s+(.*))?$', ln)
    if m:
        insns.append((int(m.group(1), 16), m.group(3), m.group(4) or ''))

addrs = {a for a, _, _ in insns}
lo, hi, back = 0x4FC7C0, 0x4FC7D3, 0x4FC872
assert lo in addrs and hi in addrs and back in addrs

entry_jumps = []
for a, mnem, ops in insns:
    if mnem.startswith('j') or mnem == 'call':
        tm = re.search(r'0x([0-9a-f]+)', ops)
        if tm:
            tgt = int(tm.group(1), 16)
            assert not (lo < tgt < hi), f'branch from {hex(a)} targets interior ({hex(lo)}, {hex(hi)}) at {hex(tgt)}'
            if tgt == lo:
                entry_jumps.append(hex(a))

print(f'cfg-safety OK [CalculateLODMasks]: exact boundaries [0x4FC7C0, 0x4FC7D3) & back 0x4FC872, 0 interior jumps, loop back-edges from {entry_jumps}')
EOF

cat > "$t/harness.S" <<'EOF'
.intel_syntax noprefix
.text

# struct RunArgs {
#   +0x00: void *manager;
#   +0x08: const void *params;
#   +0x10: uint8_t *masks;
#   +0x18: float *fades;
#   +0x20: uint64_t count;
#   +0x28: float scale2;
#   +0x2C: float fade_param;
#   +0x30: uint32_t max_lod_bit;
# };
#
# void run_lod_v3(void *cave, const struct RunArgs *args, uint64_t *regs_out)
# Win64 ABI: rcx = cave, rdx = args, r8 = regs_out.
# Simulates UnityPlayer!CalculateLODMasks exact perspective-loop stack frame at 0x4FC7C0:
#   [rsp+0x00..0x9f] = canary (must NOT be modified by v3 trampoline or C kernel!)
#   [rsp+0xa8]       = masks base pointer
#   rsp % 16 == 0!
#
# regs_out layout (30 uint64_t):
#   [0]  rbx (invariant == 1)
#   [1]  rbp (invariant == &fades[1])
#   [2]  rsi (invariant == manager)
#   [3]  rdi (invariant == 0x68)
#   [4]  r12 (invariant == params)
#   [5]  r13 (invariant == sentinel)
#   [6]  r14 (invariant == count)
#   [7]  r15 (invariant == max_lod_bit)
#   [8]  rsp_delta (must be 0)
#   [9]  canary_corrupted_count across [rsp+0x00..0x9f] (20 qwords, must be 0!)
#   [10..29] xmm6..xmm15 (lo64, hi64 each)
.globl run_lod_v3, lod_v3_back
run_lod_v3:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    sub rsp, 0x178              # 8 pushes (64B) + ret (8B) + 0x178 => rsp % 16 == 0
    movdqu [rsp + 0x0c0], xmm6;  movdqu [rsp + 0x0d0], xmm7
    movdqu [rsp + 0x0e0], xmm8;  movdqu [rsp + 0x0f0], xmm9
    movdqu [rsp + 0x100], xmm10; movdqu [rsp + 0x110], xmm11
    movdqu [rsp + 0x120], xmm12; movdqu [rsp + 0x130], xmm13
    movdqu [rsp + 0x140], xmm14; movdqu [rsp + 0x150], xmm15
    mov [rsp + 0x160], r8       # regs_out
    mov [rsp + 0x168], rsp      # expected rsp

    # Fill [rsp+0x00..0x9f] (160 bytes = 20 qwords) with canary 0x5A5A5A5A5A5A5A5A
    mov rax, 0x5A5A5A5A5A5A5A5A
    mov r9d, 20
    mov r10, rsp
.Lfill_canary:
    mov [r10], rax
    add r10, 8
    dec r9d
    jnz .Lfill_canary

    # Populate Unity frame slot [rsp+0xa8] = args->masks
    mov rax, [rdx + 0x10]
    mov [rsp + 0xa8], rax

    # Seed xmm6 = {scale2, 0xCAFEBABE, ...}, xmm7 = {fade_param, 0xDEADBEEF, ...}, xmm8..xmm15 sentinels
    mov r10, 0x030405060708090A
    mov r11, 0x1213141516171819
    mov rbx, 0x0101010101010101
    movq xmm2, r11

    mov eax, [rdx + 0x28]
    mov r9, 0xCAFEBABE00000000
    or rax, r9
    movq xmm6, rax;  punpcklqdq xmm6,  xmm2

    mov eax, [rdx + 0x2c]
    mov r9, 0xDEADBEEF00000000
    or rax, r9
    movq xmm7, rax;  punpcklqdq xmm7,  xmm2

    movq xmm8,  r10; punpcklqdq xmm8,  xmm2; add r10, rbx
    movq xmm9,  r10; punpcklqdq xmm9,  xmm2; add r10, rbx
    movq xmm10, r10; punpcklqdq xmm10, xmm2; add r10, rbx
    movq xmm11, r10; punpcklqdq xmm11, xmm2; add r10, rbx
    movq xmm12, r10; punpcklqdq xmm12, xmm2; add r10, rbx
    movq xmm13, r10; punpcklqdq xmm13, xmm2; add r10, rbx
    movq xmm14, r10; punpcklqdq xmm14, xmm2; add r10, rbx
    movq xmm15, r10; punpcklqdq xmm15, xmm2

    # Unity loop state at 0x4FC7C0
    mov rax, rcx                # cave
    mov rsi, [rdx + 0x00]       # manager
    mov r12, [rdx + 0x08]       # params
    mov rbp, [rdx + 0x18]       # fades
    add rbp, 4                  # &fades[1]
    mov r14, [rdx + 0x20]       # count
    mov r15d, [rdx + 0x30]      # max_lod_bit
    mov ebx, 1
    mov edi, 0x68
    mov r13, 0x6666777788889999

    # Poison volatile regs
    mov rcx, 0xBAD0C0DE00000001
    mov rdx, 0xBAD0C0DE00000002
    mov r8,  0xBAD0C0DE00000008
    mov r9,  0xBAD0C0DE00000009
    mov r10, 0xBAD0C0DE0000000A
    mov r11, 0xBAD0C0DE0000000B
    pcmpeqd xmm0, xmm0
    pcmpeqd xmm1, xmm1
    pcmpeqd xmm2, xmm2
    pcmpeqd xmm3, xmm3
    pcmpeqd xmm4, xmm4
    pcmpeqd xmm5, xmm5

    jmp rax

lod_v3_back:
    mov r10, [rsp + 0x160]
    mov [r10 + 0x00], rbx
    mov [r10 + 0x08], rbp
    mov [r10 + 0x10], rsi
    mov [r10 + 0x18], rdi
    mov [r10 + 0x20], r12
    mov [r10 + 0x28], r13
    mov [r10 + 0x30], r14
    mov [r10 + 0x38], r15
    mov r11, [rsp + 0x168]
    sub r11, rsp
    mov [r10 + 0x40], r11

    # Check 20-qword canary across entire Unity frame [rsp+0x00..0x9f]
    xor eax, eax
    mov r8, 0x5A5A5A5A5A5A5A5A
    mov ecx, 20
    mov r9, rsp
.Lchk_canary:
    cmp [r9], r8
    je .Lcan_ok
    inc rax
.Lcan_ok:
    add r9, 8
    dec ecx
    jnz .Lchk_canary
    mov [r10 + 0x48], rax

    movdqu [r10 + 0x50], xmm6;  movdqu [r10 + 0x60], xmm7
    movdqu [r10 + 0x70], xmm8;  movdqu [r10 + 0x80], xmm9
    movdqu [r10 + 0x90], xmm10; movdqu [r10 + 0xA0], xmm11
    movdqu [r10 + 0xB0], xmm12; movdqu [r10 + 0xC0], xmm13
    movdqu [r10 + 0xD0], xmm14; movdqu [r10 + 0xE0], xmm15

    movdqu xmm6,  [rsp + 0x0c0]; movdqu xmm7,  [rsp + 0x0d0]
    movdqu xmm8,  [rsp + 0x0e0]; movdqu xmm9,  [rsp + 0x0f0]
    movdqu xmm10, [rsp + 0x100]; movdqu xmm11, [rsp + 0x110]
    movdqu xmm12, [rsp + 0x120]; movdqu xmm13, [rsp + 0x130]
    movdqu xmm14, [rsp + 0x140]; movdqu xmm15, [rsp + 0x150]
    add rsp, 0x178
    pop r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

.extern mock_sqrt_c, mock_mask_c, g_misaligned_calls
.globl mock_sqrt_thunk, mock_mask_thunk

mock_sqrt_thunk:
    mov rax, rsp
    and eax, 15
    cmp eax, 8
    je .Lsq_aligned
    inc qword ptr [rip + g_misaligned_calls]
.Lsq_aligned:
    sub rsp, 0x28
    call mock_sqrt_c
    add rsp, 0x28
    mov rax, 0xDEAD0001DEAD0001
    mov rcx, 0xDEAD0002DEAD0002
    mov rdx, 0xDEAD0003DEAD0003
    mov r8,  0xDEAD0008DEAD0008
    mov r9,  0xDEAD0009DEAD0009
    mov r10, 0xDEAD000ADEAD000A
    mov r11, 0xDEAD000BDEAD000B
    pcmpeqd xmm1, xmm1
    pcmpeqd xmm2, xmm2
    pcmpeqd xmm3, xmm3
    pcmpeqd xmm4, xmm4
    pcmpeqd xmm5, xmm5
    ret

mock_mask_thunk:
    mov rax, rsp
    and eax, 15
    cmp eax, 8
    je .Lmk_aligned
    inc qword ptr [rip + g_misaligned_calls]
.Lmk_aligned:
    sub rsp, 0x48
    mov eax, [rsp + 0x48 + 0x28]
    mov [rsp + 0x20], eax
    mov rax, [rsp + 0x48 + 0x30]
    mov [rsp + 0x28], rax
    mov rax, [rsp + 0x48 + 0x38]
    mov [rsp + 0x30], rax
    call mock_mask_c
    add rsp, 0x48
    mov rax, 0xFEED0001FEED0001
    mov rcx, 0xFEED0002FEED0002
    mov rdx, 0xFEED0003FEED0003
    mov r8,  0xFEED0008FEED0008
    mov r9,  0xFEED0009FEED0009
    mov r10, 0xFEED000AFEED000A
    mov r11, 0xFEED000BFEED000B
    pcmpeqd xmm0, xmm0
    pcmpeqd xmm1, xmm1
    pcmpeqd xmm2, xmm2
    pcmpeqd xmm3, xmm3
    pcmpeqd xmm4, xmm4
    pcmpeqd xmm5, xmm5
    ret
EOF

cat > "$t/run.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <math.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

struct LodSlot {
    float x;
    float y;
    float z;
    float size;
    float maxDistance;
    uint32_t lodCount;
    float distances[8];
    uint32_t fadeInfo[8];
    uint8_t pad[8];
    uint8_t forceLodMask;
    uint8_t pad2[7];
};
_Static_assert(sizeof(struct LodSlot) == 0x68, "LodSlot size");

struct LodManager {
    uint8_t pad0[8];
    struct LodSlot *slots;
    uint8_t pad1[0x2c - 0x10];
    uint32_t maxLod;
};

struct LodParams {
    uint32_t ortho;
    float camX;
    float camY;
    float camZ;
};

struct BitsetControl {
    uint32_t passCounter;
    uint32_t bitCapacity;
    uint8_t *bitsPtr;
};

struct LodLoopV3Runtime {
    struct BitsetControl *bitsetControl;
    const void *const *globalMgrSlot;
    float (*sqrtNegFn)(float);
    void (*maskSlowFn)(const struct LodSlot *, float, uint32_t, uint8_t, float, uint8_t *, float *);
};

struct RunArgs {
    struct LodManager *manager;
    const struct LodParams *params;
    uint8_t *masks;
    float *fades;
    uint64_t count;
    float scale2;
    float fade_param;
    uint32_t max_lod_bit;
};

typedef void (*LodV3Fn)(const void *ctx);

extern void EngineFixesLodLoopV3Avx2(const void *ctx);
extern void EngineFixesLodLoopV3Sse2(const void *ctx);
extern void run_lod_v3(void *cave, const struct RunArgs *args, uint64_t *regs_out);
extern char lod_v3_back[];
extern float mock_sqrt_thunk(float x);
extern void mock_mask_thunk(const struct LodSlot *slot, float dist, uint32_t max_lod,
                            uint8_t max_lod_bit, float fade_param, uint8_t *out_mask, float *out_fade);

uint64_t g_misaligned_calls = 0;
static uint64_t g_sqrt_calls = 0;
static uint64_t g_mask_calls = 0;

static uint32_t f2u(float f) { uint32_t u; memcpy(&u, &f, 4); return u; }
static float u2f(uint32_t u) { float f; memcpy(&f, &u, 4); return f; }
static void set_bit(uint8_t *bits, uint64_t idx) { bits[idx >> 3] |= (uint8_t)(1u << (idx & 7)); }
static void clear_bit(uint8_t *bits, uint64_t idx) { bits[idx >> 3] &= (uint8_t)~(1u << (idx & 7)); }

/* Exact transcription of UnityPlayer.dll!LODGroupManager::CalculateLODMask (0x4FC400..0x4FC668) */
static void oracle_calculate_lod_mask(const struct LodSlot *slot, float dist,
                                      uint32_t max_lod, uint8_t max_lod_bit,
                                      float fade_param, uint8_t *out_mask, float *out_fade)
{
    if (slot->forceLodMask != 0) {
        *out_mask = slot->forceLodMask;
        *out_fade = 0.0f;
        return;
    }

    uint32_t lod_count = slot->lodCount;
    int dist_ge_max = (!isnan(dist) && !isnan(slot->maxDistance) && dist >= slot->maxDistance);
    if (dist_ge_max || max_lod >= lod_count) {
        int anim_last = 0;
        if (lod_count != 0 && lod_count < 8) {
            uint32_t fb = slot->fadeInfo[lod_count - 1];
            if ((fb & ~2u) == 0x80000001u) anim_last = 1;
        }
        if (lod_count >= 8 || !anim_last) {
            *out_mask = 0;
            *out_fade = 0.0f;
            return;
        }
        uint8_t dl = (uint8_t)(1u << lod_count);
        int zero_ge_fp = (!isnan(fade_param) && 0.0f >= fade_param);
        if (!zero_ge_fp) {
            uint8_t cur = *out_mask;
            uint8_t prev = (uint8_t)(dl >> 1);
            uint8_t both = (uint8_t)(prev | dl);
            if (cur == prev) {
                *out_mask = both;
                *out_fade = 1.0f;
                return;
            }
            if (cur == both) {
                float nf = *out_fade - fade_param;
                *out_fade = nf;
                if (isnan(nf) || 0.0f < nf) return;
                *out_mask = dl;
                *out_fade = 0.0f;
                return;
            }
        }
        *out_mask = dl;
        *out_fade = 0.0f;
        return;
    }

    uint32_t i = max_lod;
    uint8_t bit = max_lod_bit;
    for (; i < lod_count; i++, bit = (uint8_t)(bit << 1)) {
        float d = slot->distances[i];
        if (isnan(dist) || isnan(d) || dist < d) {
            uint32_t fb = slot->fadeInfo[i];
            float fbf = u2f(fb);
            if (!isnan(fbf) && fbf > 0.0f) {
                float rem = d - dist;
                if (!isnan(rem) && fbf > rem) {
                    *out_mask = (uint8_t)((bit << 1) | bit);
                    *out_fade = rem / fbf;
                    return;
                }
                *out_mask = bit;
                *out_fade = 0.0f;
                return;
            }
            if (fb == 0x80000000u) {
                *out_mask = bit;
                float prev_d = (i >= 1) ? slot->distances[i - 1] : slot->size;
                float num = dist - prev_d;
                float den = d - prev_d;
                float mx = (!isnan(num) && 0.0f > num) ? 0.0f : num;
                *out_fade = mx / den;
                return;
            }
            if ((fb & ~2u) == 0x80000001u) {
                int zero_ge_fp = (!isnan(fade_param) && 0.0f >= fade_param);
                if (!zero_ge_fp) {
                    if (fb & 2u) {
                        uint8_t cur = *out_mask;
                        uint8_t prev = (uint8_t)(bit >> 1);
                        uint8_t both = (uint8_t)(prev | bit);
                        if (cur == prev) {
                            *out_mask = both;
                            *out_fade = 1.0f;
                            return;
                        }
                        if (cur == both) {
                            float nf = *out_fade - fade_param;
                            *out_fade = nf;
                            if (isnan(nf) || 0.0f < nf) return;
                            *out_mask = bit;
                            *out_fade = 0.0f;
                            return;
                        }
                    }
                    if (bit < 0x80u) {
                        uint8_t cur = *out_mask;
                        uint8_t nxt = (uint8_t)(bit << 1);
                        uint8_t both = (uint8_t)(nxt | bit);
                        if (cur == nxt) {
                            *out_mask = both;
                            *out_fade = 0.0f;
                            return;
                        }
                        if (cur == both) {
                            float nf = *out_fade + fade_param;
                            *out_fade = nf;
                            if (isnan(nf) || nf < 1.0f) return;
                            *out_mask = bit;
                            *out_fade = 0.0f;
                            return;
                        }
                    }
                }
            }
            *out_mask = bit;
            *out_fade = 0.0f;
            return;
        }
    }

    *out_mask = 0;
    *out_fade = 0.0f;
}

float mock_sqrt_c(float x)
{
    g_sqrt_calls++;
    return sqrtf(x);
}

void mock_mask_c(const struct LodSlot *slot, float dist, uint32_t max_lod,
                 uint8_t max_lod_bit, float fade_param, uint8_t *out_mask, float *out_fade)
{
    volatile __attribute__((aligned(16))) uint64_t sse_stack_probe[2] = { 1, 2 };
    (void)sse_stack_probe;
    g_mask_calls++;
    oracle_calculate_lod_mask(slot, dist, max_lod, max_lod_bit, fade_param, out_mask, out_fade);
}

static void oracle_run_perspective(const struct LodManager *mgr, const struct LodParams *p,
                                   uint8_t *masks, float *fades, uint64_t count,
                                   float scale2, float fade_param, uint8_t max_lod_bit,
                                   uint32_t next_counter, const struct BitsetControl *ctrl,
                                   int is_primary)
{
    for (uint64_t i = 1; i < count; i++) {
        int forced_bit = is_primary && ctrl != NULL
            && i < ctrl->bitCapacity && ctrl->bitsPtr != NULL
            && (((ctrl->bitsPtr[i >> 3] >> (i & 7)) & 1u) != 0);
        if (masks[i] == 0x80 && forced_bit && (((uint32_t)(i >> 13) & 255u) != (next_counter & 255u)))
            continue;
        const struct LodSlot *s = &mgr->slots[i];
        float dx = s->x - p->camX;
        float dy = s->y - p->camY;
        float dz = s->z - p->camZ;
        float dist2 = ((dx * dx + dy * dy) + dz * dz) * scale2;
        float dist = sqrtf(dist2);
        oracle_calculate_lod_mask(s, dist, mgr->maxLod, max_lod_bit, fade_param, &masks[i], &fades[i]);
    }
}

static int check_regs(const char *tag, const uint64_t regs[30], const struct RunArgs *a)
{
    if (regs[0] != 1ULL) { fprintf(stderr, "FAIL [%s]: rbx=%llu want 1\n", tag, (unsigned long long)regs[0]); return 1; }
    uint64_t want_rbp = (uint64_t)(uintptr_t)(a->fades + 1);
    if (regs[1] != want_rbp) { fprintf(stderr, "FAIL [%s]: rbp=%#llx want %#llx\n", tag, (unsigned long long)regs[1], (unsigned long long)want_rbp); return 1; }
    if (regs[2] != (uint64_t)(uintptr_t)a->manager) { fprintf(stderr, "FAIL [%s]: rsi clobbered\n", tag); return 1; }
    if (regs[3] != 0x68ULL) { fprintf(stderr, "FAIL [%s]: rdi clobbered\n", tag); return 1; }
    if (regs[4] != (uint64_t)(uintptr_t)a->params) { fprintf(stderr, "FAIL [%s]: r12 clobbered\n", tag); return 1; }
    if (regs[5] != 0x6666777788889999ULL) { fprintf(stderr, "FAIL [%s]: r13 clobbered\n", tag); return 1; }
    if (regs[6] != a->count) { fprintf(stderr, "FAIL [%s]: r14 clobbered\n", tag); return 1; }
    if (regs[7] != a->max_lod_bit) { fprintf(stderr, "FAIL [%s]: r15 clobbered\n", tag); return 1; }
    if (regs[8] != 0) { fprintf(stderr, "FAIL [%s]: rsp delta=%lld\n", tag, (long long)regs[8]); return 1; }
    if (regs[9] != 0) { fprintf(stderr, "FAIL [%s]: Unity stack canary corrupted (%llu qwords)\n", tag, (unsigned long long)regs[9]); return 1; }
    if (g_misaligned_calls != 0) { fprintf(stderr, "FAIL [%s]: misaligned external call (%llu)\n", tag, (unsigned long long)g_misaligned_calls); return 1; }

    const uint64_t hi = 0x1213141516171819ULL;
    uint64_t want_x6_lo = 0xCAFEBABE00000000ULL | (uint64_t)f2u(a->scale2);
    uint64_t want_x7_lo = 0xDEADBEEF00000000ULL | (uint64_t)f2u(a->fade_param);
    if (regs[10] != want_x6_lo || regs[11] != hi) { fprintf(stderr, "FAIL [%s]: xmm6 clobbered\n", tag); return 1; }
    if (regs[12] != want_x7_lo || regs[13] != hi) { fprintf(stderr, "FAIL [%s]: xmm7 clobbered\n", tag); return 1; }
    uint64_t lo = 0x030405060708090AULL;
    for (int xi = 2; xi < 10; xi++) {
        if (regs[10 + xi * 2] != lo || regs[11 + xi * 2] != hi) {
            fprintf(stderr, "FAIL [%s]: xmm%d clobbered\n", tag, 6 + xi);
            return 1;
        }
        lo += 0x0101010101010101ULL;
    }
    return 0;
}

static int compare_outputs(const char *tag, const uint8_t *got_m, const float *got_f,
                           const uint8_t *want_m, const float *want_f, uint64_t count)
{
    for (uint64_t i = 0; i < count; i++) {
        int f_ok = (isnan(got_f[i]) && isnan(want_f[i])) || (f2u(got_f[i]) == f2u(want_f[i]));
        if (got_m[i] != want_m[i] || !f_ok) {
            fprintf(stderr, "FAIL [%s] idx=%llu: got=(mask=%#x, fade=%g [%#x]) want=(mask=%#x, fade=%g [%#x])\n",
                    tag, (unsigned long long)i,
                    got_m[i], got_f[i], f2u(got_f[i]),
                    want_m[i], want_f[i], f2u(want_f[i]));
            return 1;
        }
    }
    return 0;
}

static struct LodSlot make_slot(float x, float y, float z, float max_d, uint32_t lod_cnt,
                                const float *dists, const uint32_t *fades, uint8_t force_mask)
{
    struct LodSlot s;
    memset(&s, 0, sizeof s);
    s.x = x; s.y = y; s.z = z; s.size = 1.5f;
    s.maxDistance = max_d;
    s.lodCount = lod_cnt;
    if (dists) memcpy(s.distances, dists, sizeof(float) * (lod_cnt < 8 ? lod_cnt : 8));
    if (fades) memcpy(s.fadeInfo, fades, sizeof(uint32_t) * (lod_cnt < 8 ? lod_cnt : 8));
    s.forceLodMask = force_mask;
    return s;
}

static void *alloc_cave(LodV3Fn fn, struct LodLoopV3Runtime *rt)
{
    uint8_t *mem = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!mem) { fprintf(stderr, "VirtualAlloc failed\n"); exit(1); }
    memcpy(mem, routine_v3, sizeof routine_v3);
    *(uint64_t *)(mem + V3_FN_SLOT)      = (uint64_t)(uintptr_t)fn;
    *(uint64_t *)(mem + V3_BACK_SLOT)    = (uint64_t)(uintptr_t)lod_v3_back;
    *(uint64_t *)(mem + V3_RUNTIME_SLOT) = (uint64_t)(uintptr_t)rt;
    DWORD oldp;
    VirtualProtect(mem, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), mem, 4096);
    return mem;
}

static uint8_t max_lod_bit_of(uint32_t max_lod)
{
    uint32_t c = max_lod > 7u ? 7u : max_lod;
    return (uint8_t)(1u << c);
}

static int run_suite(const char *vname, LodV3Fn fn)
{
    int failed = 0;
    uint64_t regs[30];
    struct LodParams params = { 0, 10.0f, -5.0f, 20.0f };
    enum { BITS_CAP = 32768, BITS_BYTES = BITS_CAP / 8 };
    uint8_t *bits_buf = (uint8_t *)calloc(BITS_BYTES, 1);
    if (!bits_buf) return 1;

    const void *global_mgr_ptr = NULL;
    struct BitsetControl ctrl = { 0, BITS_CAP, bits_buf };
    struct LodLoopV3Runtime rt = { &ctrl, &global_mgr_ptr, mock_sqrt_thunk, mock_mask_thunk };
    void *cave = alloc_cave(fn, &rt);

    const float d4[4] = { 10.0f, 30.0f, 80.0f, 200.0f };
    const uint32_t f0[4] = { 0, 0, 0, 0 };

    /* --- Test 1: Boundary counts (1, 2, 16, 17, 32, 33, 64, 65) with 0 slow calls --- */
    const uint64_t counts[] = { 1, 2, 16, 17, 32, 33, 64, 65 };
    for (size_t ci = 0; ci < sizeof(counts)/sizeof(counts[0]); ci++) {
        uint64_t n = counts[ci];
        struct LodSlot *slots = (struct LodSlot *)calloc(n + 4, sizeof *slots);
        uint8_t *got_m = (uint8_t *)calloc(n + 4, 1);
        uint8_t *ref_m = (uint8_t *)calloc(n + 4, 1);
        float *got_f = (float *)calloc(n + 4, sizeof(float));
        float *ref_f = (float *)calloc(n + 4, sizeof(float));
        memset(bits_buf, 0, BITS_BYTES);
        for (uint64_t i = 1; i < n; i++) {
            float dist = (float)((i * 17) % 260);
            slots[i] = make_slot(params.camX + dist, params.camY, params.camZ, 200.0f, 4, d4, f0, (i % 7 == 0) ? 0x04 : 0);
            got_m[i] = ref_m[i] = (i % 5 == 0) ? 0x80 : 0x01;
            if (i % 5 == 0) set_bit(bits_buf, i);
            got_f[i] = ref_f[i] = 0.25f;
        }
        struct LodManager mgr = { .slots = slots, .maxLod = 0 };
        global_mgr_ptr = &mgr;
        ctrl.passCounter = 5;
        g_mask_calls = g_sqrt_calls = g_misaligned_calls = 0;
        struct RunArgs args = { &mgr, &params, got_m, got_f, n, 1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v3(cave, &args, regs);
        oracle_run_perspective(&mgr, &params, ref_m, ref_f, n, 1.0f, 0.1f, max_lod_bit_of(0), 6, &ctrl, 1);
        char tag[64];
        snprintf(tag, sizeof tag, "%s/count=%llu", vname, (unsigned long long)n);
        failed |= check_regs(tag, regs, &args);
        failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, n);
        if (g_mask_calls != 0 || g_sqrt_calls != 0 || ctrl.passCounter != 6) {
            fprintf(stderr, "FAIL [%s]: mask=%llu sqrt=%llu ctr=%u\n", tag,
                    (unsigned long long)g_mask_calls, (unsigned long long)g_sqrt_calls, ctrl.passCounter);
            failed = 1;
        }
        free(slots); free(got_m); free(ref_m); free(got_f); free(ref_f);
    }

    /* --- Test 2: Mixed 0x80 & active at every bit offset 0..31 + dense & skipped chunks --- */
    {
        enum { N = 192 };
        struct LodSlot slots[N];
        uint8_t got_m[N], ref_m[N];
        float got_f[N], ref_f[N];
        for (int k = 0; k < 32; k++) {
            memset(slots, 0, sizeof slots);
            memset(got_m, 0x80, sizeof got_m);
            memset(got_f, 0, sizeof got_f);
            memset(bits_buf, 0xFF, (N + 7) / 8);
            for (int i = 1; i < N; i++) {
                slots[i] = make_slot(params.camX + 5.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            }
            got_m[32 + k] = 0x02;
            got_m[96 + k] = 0x04;
            got_m[96 + (31 - k)] = 0x08;
            /* Make [128..159] a fully dense active chunk */
            for (int i = 128; i < 160; i++) { got_m[i] = 0x01; clear_bit(bits_buf, (uint64_t)i); }
            memcpy(ref_m, got_m, sizeof got_m);
            memcpy(ref_f, got_f, sizeof got_f);

            struct LodManager mgr = { .slots = slots, .maxLod = 0 };
            global_mgr_ptr = &mgr;
            ctrl.passCounter = 10;
            g_mask_calls = g_sqrt_calls = 0;
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.1f, max_lod_bit_of(0) };
            run_lod_v3(cave, &args, regs);
            oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.0f, 0.1f, max_lod_bit_of(0), 11, &ctrl, 1);
            char tag[64];
            snprintf(tag, sizeof tag, "%s/bit=%d", vname, k);
            failed |= check_regs(tag, regs, &args);
            failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
            if (g_mask_calls != 0 || g_sqrt_calls != 0) failed = 1;
        }
    }

    /* --- Test 3: 1/256 refresh block boundaries across 256 passes --- */
    {
        const uint64_t N = 16500;
        struct LodSlot *slots = (struct LodSlot *)calloc(N, sizeof *slots);
        uint8_t *masks = (uint8_t *)malloc(N);
        float *fades = (float *)calloc(N, sizeof(float));
        memset(masks, 0x80, N);
        memset(bits_buf, 0xFF, (N + 7) / 8);
        for (uint64_t i = 1; i < N; i++) {
            slots[i] = make_slot(params.camX + 15.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0x80);
        }
        const uint64_t probes[] = { 1, 15, 16, 31, 32, 8190, 8191, 8192, 8193, 8223, 8224, 16382, 16383, 16384, 16499 };
        for (size_t pi = 0; pi < sizeof(probes)/sizeof(probes[0]); pi++) slots[probes[pi]].forceLodMask = 0;

        struct LodManager mgr = { .slots = slots, .maxLod = 0 };
        global_mgr_ptr = &mgr;
        ctrl.passCounter = 0;
        g_mask_calls = g_sqrt_calls = 0;
        struct RunArgs args = { &mgr, &params, masks, fades, N, 1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v3(cave, &args, regs);
        failed |= check_regs("refresh/p1", regs, &args);
        if (masks[8191] != 0x80 || masks[8192] != 0x02 || masks[16383] != 0x02 || masks[16384] != 0x80 || masks[1] != 0x80) {
            fprintf(stderr, "FAIL [%s/refresh/p1]\n", vname); failed = 1;
        }
        run_lod_v3(cave, &args, regs);
        if (masks[8191] != 0x80 || masks[16384] != 0x02 || masks[16499] != 0x02) {
            fprintf(stderr, "FAIL [%s/refresh/p2]\n", vname); failed = 1;
        }
        ctrl.passCounter = 254;
        run_lod_v3(cave, &args, regs);
        if (masks[1] != 0x80 || masks[31] != 0x80 || masks[32] != 0x80 || masks[8191] != 0x80) {
            fprintf(stderr, "FAIL [%s/refresh/p255]\n", vname); failed = 1;
        }
        run_lod_v3(cave, &args, regs);
        if (ctrl.passCounter != 256 || masks[1] != 0x02 || masks[31] != 0x02 || masks[32] != 0x02 || masks[8191] != 0x02) {
            fprintf(stderr, "FAIL [%s/refresh/p256]\n", vname); failed = 1;
        }
        if (g_mask_calls != 0 || g_sqrt_calls != 0) failed = 1;
        free(slots); free(masks); free(fades);
    }

    /* --- Test 4: Fast-path across maxLod=0,1,2,7 & lodCount=0..8 (incl NaN maxDist & distances[i]) --- */
    {
        const uint32_t max_lods[] = { 0, 1, 2, 7 };
        const float d8[8] = { 5.0f, 10.0f, 20.0f, 40.0f, 60.0f, 80.0f, 120.0f, 200.0f };
        const float d_neg[4] = { -5.0f, 0.0f, 25.0f, 100.0f };
        const float d_inf[4] = { 10.0f, INFINITY, 50.0f, 100.0f };
        const float qnan = u2f(0x7FC00000u);
        const float d_nan[4] = { 10.0f, qnan, 80.0f, 200.0f };
        const uint32_t f8[8] = { 0, 0, 0, 0, 0, 0, 0, 0 };

        for (size_t mi = 0; mi < sizeof(max_lods)/sizeof(max_lods[0]); mi++) {
            uint32_t ml = max_lods[mi];
            uint8_t mlb = max_lod_bit_of(ml);
            enum { N = 128 };
            struct LodSlot slots[N];
            uint8_t got_m[N], ref_m[N];
            float got_f[N], ref_f[N];
            memset(slots, 0, sizeof slots);
            memset(got_m, 0x01, sizeof got_m);
            memset(bits_buf, 0, (N + 7) / 8);
            for (int i = 0; i < N; i++) got_f[i] = 0.75f;

            int idx = 1;
            const uint8_t fbytes[] = { 0x01, 0x02, 0x04, 0x0F, 0x3F, 0x7F, 0xFF };
            for (size_t fb = 0; fb < sizeof(fbytes); fb++)
                slots[idx++] = make_slot(params.camX + 999.0f, params.camY, params.camZ, 10.0f, 4, d4, f0, fbytes[fb]);
            slots[idx++] = make_slot(params.camX + 250.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 200.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX, params.camY, params.camZ, 0.0f, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX, params.camY, params.camZ, -0.0f, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 1.0f, params.camY, params.camZ, -5.0f, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 1.0f, params.camY, params.camZ, -INFINITY, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 1e25f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            /* NaN maxDistance (must NOT cull when maxLod < lodCount; MUST cull when lodCount == 0!) */
            slots[idx++] = make_slot(params.camX + 20.0f, params.camY, params.camZ, qnan, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 20.0f, params.camY, params.camZ, qnan, 0, d4, f0, 0);
            /* NaN in distances[1] (must select LOD1 per vanilla comiss/jb!) */
            slots[idx++] = make_slot(params.camX + 20.0f, params.camY, params.camZ, 200.0f, 4, d_nan, f0, 0);
            slots[idx++] = make_slot(params.camX + 1.0f, params.camY, params.camZ, 200.0f, 0, NULL, NULL, 0);
            slots[idx++] = make_slot(params.camX + 3.0f, params.camY, params.camZ, 200.0f, 1, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 50.0f, params.camY, params.camZ, 200.0f, 1, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 250.0f, params.camY, params.camZ, 500.0f, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 12.0f, params.camY, params.camZ, 200.0f, 4, d_neg, f0, 0);
            slots[idx++] = make_slot(params.camX + 15.0f, params.camY, params.camZ, INFINITY, 4, d_inf, f0, 0);
            const float test_dists[] = { 0.0f, 3.0f, 7.0f, 15.0f, 30.0f, 50.0f, 70.0f, 100.0f, 150.0f, 250.0f };
            for (size_t di = 0; di < sizeof(test_dists)/sizeof(test_dists[0]); di++) {
                uint32_t f8a[8] = { 0, 0, 0, 0, 0, 0, 0, 0 };
                if (di == 9) f8a[7] = 0x80000001u;
                slots[idx++] = make_slot(params.camX + test_dists[di], params.camY, params.camZ, 200.0f, 8, d8, f8a, 0);
            }
            for (; idx < N; idx++) {
                float d = (float)((idx * 13) % 230);
                slots[idx] = make_slot(params.camX + d * 0.6f, params.camY + d * 0.8f, params.camZ, 200.0f, 8, d8, f8, 0);
            }

            memcpy(ref_m, got_m, sizeof got_m);
            memcpy(ref_f, got_f, sizeof got_f);
            struct LodManager mgr = { .slots = slots, .maxLod = ml };
            global_mgr_ptr = &mgr;
            ctrl.passCounter = 10;
            g_mask_calls = g_sqrt_calls = 0;
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.5f * 1.5f, 0.25f, mlb };
            run_lod_v3(cave, &args, regs);
            oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.5f * 1.5f, 0.25f, mlb, 11, &ctrl, 1);
            char tag[64];
            snprintf(tag, sizeof tag, "%s/fast_maxLod=%u", vname, ml);
            failed |= check_regs(tag, regs, &args);
            failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
            if (g_mask_calls != 0 || g_sqrt_calls != 0) {
                fprintf(stderr, "FAIL [%s]: expected 0 slow calls in V3, got mask=%llu sqrt=%llu\n",
                        tag, (unsigned long long)g_mask_calls, (unsigned long long)g_sqrt_calls);
                failed = 1;
            }
        }
    }

    /* --- Test 5 (V3): Exhaustive CrossFade ULP-boundary sweep + NaN/Inf/subnormal/None-sliver (0 maskSlowFn calls!) --- */
    {
        enum { N = 512 };
        struct LodSlot slots[N];
        uint8_t got_m[N], ref_m[N];
        float got_f[N], ref_f[N];
        memset(slots, 0, sizeof slots);
        memset(got_m, 0x01, sizeof got_m);
        memset(got_f, 0, sizeof got_f);
        memset(bits_buf, 0, (N + 7) / 8);

        /* Use cam = (0,0,0) so dx == dist exactly with zero subtraction rounding */
        struct LodParams zparams = { 0, 0.0f, 0.0f, 0.0f };
        int idx = 1;
        const struct { float lodD; float fw; } cf_scales[] = {
            { 10.0f, 2.0f },
            { 100.0f, 5.0f },
            { 1000.0f, 12.5f },
            { 50000.0f, 250.0f },
            { 0.01f, 0.002f },
            { 100.0f, 1e-4f },
        };
        for (size_t si = 0; si < sizeof(cf_scales)/sizeof(cf_scales[0]); si++) {
            float ld = cf_scales[si].lodD;
            float fw = cf_scales[si].fw;
            float edge = ld - fw;
            float ds[4] = { ld, ld * 2.0f, ld * 4.0f, ld * 8.0f };
            uint32_t fs[4] = { f2u(fw), f2u(fw), f2u(fw), f2u(fw) };

            /* Sweep -16..+16 ULPs around exact fade transition edge */
            float x = edge;
            for (int u = 0; u < 16; u++) x = nextafterf(x, 0.0f);
            for (int u = -16; u <= 16 && idx < N - 32; u++) {
                slots[idx++] = make_slot(x, 0.0f, 0.0f, ld * 10.0f, 4, ds, fs, 0);
                x = nextafterf(x, INFINITY);
            }
            /* Strictly outside transition band (sqrt-free fast path!) */
            slots[idx++] = make_slot(edge * 0.25f, 0.0f, 0.0f, ld * 10.0f, 4, ds, fs, 0);
            slots[idx++] = make_slot(edge * 0.50f, 0.0f, 0.0f, ld * 10.0f, 4, ds, fs, 0);
            /* Deep inside transition band */
            slots[idx++] = make_slot(ld - fw * 0.25f, 0.0f, 0.0f, ld * 10.0f, 4, ds, fs, 0);
        }

        /* Special CrossFade edge cases */
        float qnan = u2f(0x7FC00000u);
        float nnan = u2f(0xFFC00000u);
        float ds100[4] = { 100.0f, 200.0f, 300.0f, 400.0f };
        uint32_t f_ge[4]   = { f2u(100.0f), f2u(250.0f), 0, 0 };    /* fadeWidth >= lodDist */
        uint32_t f_inf[4]  = { f2u(INFINITY), 0, 0, 0 };            /* fadeWidth == +Inf */
        uint32_t f_pnan[4] = { f2u(qnan), 0, 0, 0 };                /* fadeWidth == +NaN (sign bit 0!) */
        uint32_t f_nnan[4] = { f2u(nnan), 0, 0, 0 };                /* fadeWidth == -NaN (sign bit 1!) */
        uint32_t f_sub[4]  = { 0x00000001u, 0, 0, 0 };              /* tiny subnormal fadeWidth */
        float ds_inf[4] = { INFINITY, INFINITY, INFINITY, INFINITY };
        float ds_nan[4] = { qnan, 200.0f, 300.0f, 400.0f };
        uint32_t f_five[4] = { f2u(5.0f), f2u(5.0f), f2u(5.0f), f2u(5.0f) };

        slots[idx++] = make_slot(50.0f, 0.0f, 0.0f, 500.0f, 4, ds100, f_ge, 0);
        slots[idx++] = make_slot(150.0f, 0.0f, 0.0f, 500.0f, 4, ds100, f_ge, 0);
        slots[idx++] = make_slot(50.0f, 0.0f, 0.0f, 500.0f, 4, ds100, f_inf, 0);
        slots[idx++] = make_slot(50.0f, 0.0f, 0.0f, 500.0f, 4, ds100, f_pnan, 0);
        slots[idx++] = make_slot(50.0f, 0.0f, 0.0f, 500.0f, 4, ds100, f_nnan, 0);
        slots[idx++] = make_slot(99.99999f, 0.0f, 0.0f, 500.0f, 4, ds100, f_sub, 0);
        slots[idx++] = make_slot(50.0f, 0.0f, 0.0f, INFINITY, 4, ds_inf, f_inf, 0);
        slots[idx++] = make_slot(50.0f, 0.0f, 0.0f, INFINITY, 4, ds_inf, f_five, 0);
        slots[idx++] = make_slot(50.0f, 0.0f, 0.0f, INFINITY, 4, ds_inf, f0, 0);
        slots[idx++] = make_slot(50.0f, 0.0f, 0.0f, 500.0f, 4, ds_nan, f_five, 0);
        /* fadeBits == 0 within 1e-7 * lodDist of cutoff */
        slots[idx++] = make_slot(nextafterf(100.0f, 0.0f), 0.0f, 0.0f, 500.0f, 4, ds100, f0, 0);
        /* Tiny normal lodDist near square-underflow + subnormal fadeWidth */
        float ds_tiny[4] = { 1e-15f, 1.0f, 2.0f, 3.0f };
        slots[idx++] = make_slot(nextafterf(1e-15f, 0.0f), 0.0f, 0.0f, 5.0f, 4, ds_tiny, f_sub, 0);
        slots[idx++] = make_slot(5e-16f, 0.0f, 0.0f, 5.0f, 4, ds_tiny, f_sub, 0);

        uint64_t count = (uint64_t)idx;
        memcpy(ref_m, got_m, sizeof got_m);
        memcpy(ref_f, got_f, sizeof got_f);
        struct LodManager mgr = { .slots = slots, .maxLod = 0 };
        global_mgr_ptr = &mgr;
        ctrl.passCounter = 15;
        g_mask_calls = g_sqrt_calls = 0;
        struct RunArgs args = { &mgr, &zparams, got_m, got_f, count, 1.0f, 0.25f, max_lod_bit_of(0) };
        run_lod_v3(cave, &args, regs);
        oracle_run_perspective(&mgr, &zparams, ref_m, ref_f, count, 1.0f, 0.25f, max_lod_bit_of(0), 16, &ctrl, 1);
        char tag[64];
        snprintf(tag, sizeof tag, "%s/crossfade_ulp_sweep", vname);
        failed |= check_regs(tag, regs, &args);
        failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, count);
        if (g_mask_calls != 0 || g_sqrt_calls != 0) {
            fprintf(stderr, "FAIL [%s]: V3 CrossFade must have 0 maskSlowFn calls, got mask=%llu sqrt=%llu\n",
                    tag, (unsigned long long)g_mask_calls, (unsigned long long)g_sqrt_calls);
            failed = 1;
        }
    }

    /* --- Test 6 (V3): Inline SpeedTree (0x80000000) & Animated (0x80000001/3) -> 0 maskSlowFn calls! --- */
    {
        enum { N = 96 };
        struct LodSlot slots[N];
        uint8_t got_m[N], ref_m[N];
        float got_f[N], ref_f[N];
        memset(slots, 0, sizeof slots);
        memset(got_m, 0x80, sizeof got_m);
        memset(got_f, 0, sizeof got_f);
        memset(bits_buf, 0xFF, (N + 7) / 8);

        const int bases[2] = { 1, 32 };
        for (int b = 0; b < 2; b++) {
            int k = bases[b];
            uint32_t f_pct[4] = { f2u(4.0f), f2u(5.0f), f2u(10.0f), f2u(20.0f) };
            slots[k] = make_slot(params.camX + 8.0f,  params.camY, params.camZ, 200.0f, 4, d4, f_pct, 0); got_m[k] = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k] = make_slot(params.camX + 3.0f,  params.camY, params.camZ, 200.0f, 4, d4, f_pct, 0); got_m[k] = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;

            /* SpeedTree: LOD0 (num>0), LOD0 (num<0 clamped to +0.0f), LOD0 (dist==size -> +0.0f), LOD2 (uses d[1]), LOD0 NaN size */
            uint32_t f_st[4] = { 0x80000000u, 0x80000000u, 0x80000000u, 0x80000000u };
            slots[k] = make_slot(params.camX + 5.0f,  params.camY, params.camZ, 200.0f, 4, d4, f_st, 0); got_m[k] = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k] = make_slot(params.camX + 0.5f,  params.camY, params.camZ, 200.0f, 4, d4, f_st, 0); got_m[k] = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k] = make_slot(params.camX + 1.5f,  params.camY, params.camZ, 200.0f, 4, d4, f_st, 0); got_m[k] = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k] = make_slot(params.camX + 50.0f, params.camY, params.camZ, 200.0f, 4, d4, f_st, 0); got_m[k] = 0x04; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k] = make_slot(params.camX + 5.0f,  params.camY, params.camZ, 200.0f, 4, d4, f_st, 0); slots[k].size = u2f(0x7FC00000u); got_m[k] = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;

            /* Animated active & culled */
            uint32_t f_an1[4] = { 0x80000001u, 0x80000001u, 0x80000001u, 0x80000001u };
            uint32_t f_an3[4] = { 0x80000003u, 0x80000003u, 0x80000003u, 0x80000003u };
            slots[k] = make_slot(params.camX + 5.0f,  params.camY, params.camZ, 200.0f, 4, d4, f_an1, 0); got_m[k] = 0x02; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k] = make_slot(params.camX + 20.0f, params.camY, params.camZ, 200.0f, 4, d4, f_an3, 0); got_m[k] = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k] = make_slot(params.camX + 20.0f, params.camY, params.camZ, 200.0f, 4, d4, f_an3, 0); got_m[k] = 0x04; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k] = make_slot(params.camX + 250.0f, params.camY, params.camZ, 200.0f, 4, d4, f_an1, 0); got_m[k] = 0x08; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k] = make_slot(params.camX + 250.0f, params.camY, params.camZ, 200.0f, 4, d4, f_an3, 0); got_m[k] = 0x08; clear_bit(bits_buf, (uint64_t)k); k++;
        }

        memcpy(ref_m, got_m, sizeof got_m);
        memcpy(ref_f, got_f, sizeof got_f);
        struct LodManager mgr = { .slots = slots, .maxLod = 0 };
        global_mgr_ptr = &mgr;
        ctrl.passCounter = 20;

        const float fparams[7] = { 0.35f, 0.35f, 0.35f, 0.35f, 0.0f, -0.1f, u2f(0x7FC00000u) };
        for (int step = 0; step < 7; step++) {
            g_mask_calls = g_sqrt_calls = 0;
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, fparams[step], max_lod_bit_of(0) };
            run_lod_v3(cave, &args, regs);
            oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.0f, fparams[step], max_lod_bit_of(0), (uint32_t)(21 + step), &ctrl, 1);
            char tag[64];
            snprintf(tag, sizeof tag, "%s/inline_fades_step=%d", vname, step);
            failed |= check_regs(tag, regs, &args);
            failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
            if (g_mask_calls != 0 || g_sqrt_calls != 0) {
                fprintf(stderr, "FAIL [%s]: V3 inline fades must make 0 slow calls, got mask=%llu sqrt=%llu\n",
                        tag, (unsigned long long)g_mask_calls, (unsigned long long)g_sqrt_calls);
                failed = 1;
            }
        }
    }

    /* --- Test 7: Negative dist2 (sqrtNegFn) & NaN in x/y/z (maskSlowFn) --- */
    {
        enum { N = 64 };
        struct LodSlot slots[N];
        uint8_t got_m[N], ref_m[N];
        float got_f[N], ref_f[N];
        float qnan = u2f(0x7FC00000u);

        memset(slots, 0, sizeof slots);
        memset(got_m, 0x80, sizeof got_m);
        memset(got_f, 0, sizeof got_f);
        memset(bits_buf, 0xFF, (N + 7) / 8);
        slots[5]  = make_slot(params.camX + 3.0f, params.camY + 4.0f, params.camZ, 200.0f, 4, d4, f0, 0); got_m[5]  = 0x01; clear_bit(bits_buf, 5);
        slots[35] = make_slot(params.camX + 5.0f, params.camY, params.camZ + 12.0f, 200.0f, 4, d4, f0, 0); got_m[35] = 0x01; clear_bit(bits_buf, 35);
        slots[40] = make_slot(params.camX, params.camY, params.camZ, 200.0f, 4, d4, f0, 0); got_m[40] = 0x01; clear_bit(bits_buf, 40);
        memcpy(ref_m, got_m, sizeof got_m);
        memcpy(ref_f, got_f, sizeof got_f);

        struct LodManager mgr = { .slots = slots, .maxLod = 0 };
        global_mgr_ptr = &mgr;
        ctrl.passCounter = 30;
        g_mask_calls = g_sqrt_calls = 0;
        struct RunArgs args = { &mgr, &params, got_m, got_f, N, -1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v3(cave, &args, regs);
        oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, -1.0f, 0.1f, max_lod_bit_of(0), 31, &ctrl, 1);
        char tag[64];
        snprintf(tag, sizeof tag, "%s/neg_dist2", vname);
        failed |= check_regs(tag, regs, &args);
        failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
        if (g_sqrt_calls != 2 || g_mask_calls != 2) {
            fprintf(stderr, "FAIL [%s]: expected sqrt=2 mask=2, got sqrt=%llu mask=%llu\n",
                    tag, (unsigned long long)g_sqrt_calls, (unsigned long long)g_mask_calls);
            failed = 1;
        }

        memset(slots, 0, sizeof slots);
        memset(got_m, 0x80, sizeof got_m);
        memset(got_f, 0, sizeof got_f);
        memset(bits_buf, 0xFF, (N + 7) / 8);
        slots[2]  = make_slot(qnan, params.camY, params.camZ, 200.0f, 4, d4, f0, 0); got_m[2]  = 0x01; clear_bit(bits_buf, 2);
        slots[3]  = make_slot(params.camX, qnan, params.camZ, 200.0f, 4, d4, f0, 0); got_m[3]  = 0x01; clear_bit(bits_buf, 3);
        slots[4]  = make_slot(params.camX, params.camY, qnan, 200.0f, 4, d4, f0, 0); got_m[4]  = 0x01; clear_bit(bits_buf, 4);
        slots[45] = make_slot(params.camX + 50.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0); got_m[45] = 0x01; clear_bit(bits_buf, 45);
        memcpy(ref_m, got_m, sizeof got_m);
        memcpy(ref_f, got_f, sizeof got_f);
        ctrl.passCounter = 40;
        g_mask_calls = g_sqrt_calls = 0;
        struct RunArgs args2 = { &mgr, &params, got_m, got_f, N, 1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v3(cave, &args2, regs);
        oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.0f, 0.1f, max_lod_bit_of(0), 41, &ctrl, 1);
        snprintf(tag, sizeof tag, "%s/nan_xyz", vname);
        failed |= check_regs(tag, regs, &args2);
        failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
        if (g_sqrt_calls != 0 || g_mask_calls != 3) {
            fprintf(stderr, "FAIL [%s]: expected sqrt=0 mask=3, got sqrt=%llu mask=%llu\n",
                    tag, (unsigned long long)g_sqrt_calls, (unsigned long long)g_mask_calls);
            failed = 1;
        }
    }

    /* --- Test 8: Hardware PAGE_NOACCESS proofs (skipped 0x80 chunks & bitsPtr OOB) --- */
    {
        uint8_t *slot_mem = (uint8_t *)VirtualAlloc(NULL, 3 * 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        enum { N = 112 };
        struct LodSlot *slots = (struct LodSlot *)slot_mem;
        uint8_t got_m[N], ref_m[N];
        float got_f[N], ref_f[N];
        memset(got_m, 0x80, sizeof got_m);
        memset(got_f, 0, sizeof got_f);
        memset(bits_buf, 0xFF, (N + 7) / 8);
        for (int i = 1; i < 32; i++) {
            slots[i] = make_slot(params.camX + (float)(i * 3), params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            got_m[i] = 0x01; clear_bit(bits_buf, (uint64_t)i);
        }
        for (int i = 96; i < N; i++) {
            slots[i] = make_slot(params.camX + (float)((i - 90) * 5), params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            got_m[i] = 0x02; clear_bit(bits_buf, (uint64_t)i);
        }
        DWORD oldp;
        VirtualProtect(slot_mem + 4096, 4096, PAGE_NOACCESS, &oldp);
        memcpy(ref_m, got_m, sizeof got_m);
        memcpy(ref_f, got_f, sizeof got_f);
        struct LodManager mgr = { .slots = slots, .maxLod = 0 };
        global_mgr_ptr = &mgr;
        ctrl.passCounter = 50;
        g_mask_calls = g_sqrt_calls = 0;
        struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v3(cave, &args, regs);
        oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.0f, 0.1f, max_lod_bit_of(0), 51, &ctrl, 1);
        failed |= check_regs("guard_slots", regs, &args);
        failed |= compare_outputs("guard_slots", got_m, got_f, ref_m, ref_f, N);
        VirtualFree(slot_mem, 0, MEM_RELEASE);

        /* bitsPtr OOB guard */
        uint8_t *guard_mem = (uint8_t *)VirtualAlloc(NULL, 2 * 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        VirtualProtect(guard_mem + 4096, 4096, PAGE_NOACCESS, &oldp);
        uint8_t *tail_bits = guard_mem + 4096 - 4;
        memset(tail_bits, 0xFF, 4);
        struct LodSlot s2[96];
        memset(s2, 0, sizeof s2);
        for (int i = 1; i < 96; i++) s2[i] = make_slot(params.camX + 15.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
        memset(got_m, 0x80, 96);
        memset(got_f, 0, 96 * sizeof(float));
        struct LodManager mgr2 = { .slots = s2, .maxLod = 0 };
        global_mgr_ptr = &mgr2;
        ctrl.bitCapacity = 32;
        ctrl.bitsPtr = tail_bits;
        ctrl.passCounter = 10;
        struct RunArgs args2 = { &mgr2, &params, got_m, got_f, 96, 1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v3(cave, &args2, regs);
        failed |= check_regs("guard_bits_oob", regs, &args2);
        if (got_m[11] != 0x80 || got_m[31] != 0x80 || got_m[32] != 0x02 || got_m[95] != 0x02) {
            fprintf(stderr, "FAIL [%s/guard_bits_oob]: m[11]=%#x m[32]=%#x m[95]=%#x\n", vname, got_m[11], got_m[32], got_m[95]);
            failed = 1;
        }
        ctrl.bitCapacity = BITS_CAP;
        ctrl.bitsPtr = bits_buf;
        VirtualFree(guard_mem, 0, MEM_RELEASE);
    }

    /* --- Test 9 (Wave A1): Secondary LODGroupManager (Terrain trees) MUST disable bitset & leave passCounter untouched --- */
    {
        enum { N = 96 };
        struct LodSlot slots[N];
        uint8_t got_m[N], ref_m[N];
        float got_f[N], ref_f[N];
        memset(slots, 0, sizeof slots);
        for (int i = 1; i < N; i++) {
            slots[i] = make_slot(params.camX + 15.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            got_m[i] = ref_m[i] = 0x80;
            got_f[i] = ref_f[i] = 0.5f;
        }
        memset(bits_buf, 0xFF, (N + 7) / 8);

        struct LodManager primary_mgr = { .slots = slots, .maxLod = 0 };
        struct LodManager terrain_mgr = { .slots = slots, .maxLod = 0 };
        global_mgr_ptr = &primary_mgr; /* global slot points to primary, NOT terrain_mgr! */
        ctrl.passCounter = 77;
        g_mask_calls = g_sqrt_calls = 0;

        struct RunArgs args = { &terrain_mgr, &params, got_m, got_f, N, 1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v3(cave, &args, regs);
        oracle_run_perspective(&terrain_mgr, &params, ref_m, ref_f, N, 1.0f, 0.1f, max_lod_bit_of(0), 77, &ctrl, 0);
        failed |= check_regs("a1_secondary_mgr", regs, &args);
        failed |= compare_outputs("a1_secondary_mgr", got_m, got_f, ref_m, ref_f, N);
        if (ctrl.passCounter != 77) {
            fprintf(stderr, "FAIL [%s/a1_secondary_mgr]: passCounter mutated (%u != 77)\n", vname, ctrl.passCounter);
            failed = 1;
        }

        /* *globalMgrSlot == NULL -> also treated as non-primary, safe */
        global_mgr_ptr = NULL;
        for (int i = 1; i < N; i++) { got_m[i] = ref_m[i] = 0x80; got_f[i] = ref_f[i] = 0.5f; }
        run_lod_v3(cave, &args, regs);
        oracle_run_perspective(&terrain_mgr, &params, ref_m, ref_f, N, 1.0f, 0.1f, max_lod_bit_of(0), 77, &ctrl, 0);
        failed |= check_regs("a1_null_global_mgr", regs, &args);
        failed |= compare_outputs("a1_null_global_mgr", got_m, got_f, ref_m, ref_f, N);
        if (ctrl.passCounter != 77) failed = 1;
    }

    /* --- Test 10: Alignment stress across all 8 (addr & 63) residues (0, 8, ..., 56) --- */
    {
        enum { N = 96 };
        uint8_t *raw_buf = (uint8_t *)calloc(N * sizeof(struct LodSlot) + 128, 1);
        for (int res = 0; res < 8; res++) {
            uintptr_t base = ((uintptr_t)raw_buf + 63u) & ~(uintptr_t)63u;
            struct LodSlot *slots = (struct LodSlot *)(base + (uintptr_t)(res * 8));
            uint8_t got_m[N], ref_m[N];
            float got_f[N], ref_f[N];
            memset(bits_buf, 0, (N + 7) / 8);
            for (int i = 1; i < N; i++) {
                uint32_t cf[4] = { f2u(2.0f), f2u(4.0f), f2u(8.0f), f2u(16.0f) };
                slots[i] = make_slot(params.camX + (float)((i * 11) % 220), params.camY, params.camZ, 200.0f, 4, d4,
                                     (i & 1) ? cf : f0, (i % 13 == 0) ? 0x08 : 0);
                got_m[i] = ref_m[i] = (i % 9 == 0) ? 0x80 : 0x01;
                if (i % 9 == 0) set_bit(bits_buf, (uint64_t)i);
                got_f[i] = ref_f[i] = 0.0f;
            }
            struct LodManager mgr = { .slots = slots, .maxLod = 0 };
            global_mgr_ptr = &mgr;
            ctrl.passCounter = 10;
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.25f, max_lod_bit_of(0) };
            run_lod_v3(cave, &args, regs);
            oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.0f, 0.25f, max_lod_bit_of(0), 11, &ctrl, 1);
            char tag[64];
            snprintf(tag, sizeof tag, "%s/align_res=%d", vname, res * 8);
            failed |= check_regs(tag, regs, &args);
            failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
        }
        free(raw_buf);
    }

    /* --- Test 11: Randomized 4096-slot multi-pass oracle fuzz test (dense + sparse + all fade modes) --- */
    {
        enum { N = 4096 };
        struct LodSlot *slots = (struct LodSlot *)calloc(N, sizeof *slots);
        uint8_t *got_m = (uint8_t *)malloc(N);
        uint8_t *ref_m = (uint8_t *)malloc(N);
        float *got_f = (float *)calloc(N, sizeof(float));
        float *ref_f = (float *)calloc(N, sizeof(float));
        uint32_t rng = 0x2468ACE1u;
        #define NEXT_U32() (rng ^= rng << 13, rng ^= rng >> 17, rng ^= rng << 5, rng)

        memset(bits_buf, 0, (N + 7) / 8);
        for (int i = 1; i < N; i++) {
            float dx = (float)((int)(NEXT_U32() % 401) - 200);
            float dy = (float)((int)(NEXT_U32() % 401) - 200);
            float dz = (float)((int)(NEXT_U32() % 401) - 200);
            uint32_t lc = NEXT_U32() % 9;
            float dd[8];
            uint32_t fi[8];
            float acc = 8.5f;
            for (uint32_t j = 0; j < 8; j++) {
                acc += 12.0f + (float)(NEXT_U32() % 45);
                dd[j] = acc;
                uint32_t mode = NEXT_U32() % 16;
                if (mode < 6) fi[j] = 0;
                else if (mode < 12) fi[j] = f2u(1.0f + (float)(NEXT_U32() % 15)); /* heavy CrossFade! */
                else if (mode == 12) fi[j] = 0x80000000u;
                else if (mode == 13) fi[j] = 0x80000001u;
                else if (mode == 14) fi[j] = 0x80000003u;
                else fi[j] = f2u(-2.0f);
            }
            float max_d = (NEXT_U32() % 20 == 0) ? -1.0f : acc + 5.0f;
            uint8_t force = (NEXT_U32() % 16 == 0) ? (uint8_t)(1u << (NEXT_U32() % 8)) : 0;
            slots[i] = make_slot(params.camX + dx, params.camY + dy, params.camZ + dz, max_d, lc, dd, fi, force);
            /* Mix dense chunks [256..511], skipped chunks [512..767], and random sparse elsewhere */
            if (i >= 256 && i < 512) {
                got_m[i] = 0x01;
            } else if (i >= 512 && i < 768) {
                got_m[i] = 0x80;
                set_bit(bits_buf, (uint64_t)i);
            } else {
                got_m[i] = (NEXT_U32() % 3 == 0) ? 0x80 : (uint8_t)(1u << (NEXT_U32() % 5));
                if ((NEXT_U32() & 1u) != 0) set_bit(bits_buf, (uint64_t)i);
            }
            got_f[i] = (float)(NEXT_U32() % 10) * 0.1f;
        }
        #undef NEXT_U32

        memcpy(ref_m, got_m, N);
        memcpy(ref_f, got_f, N * sizeof(float));
        ctrl.passCounter = 253;
        for (int pass = 0; pass < 4; pass++) {
            uint32_t ml = (uint32_t)(pass % 4);
            uint8_t mlb = max_lod_bit_of(ml);
            struct LodManager mgr = { .slots = slots, .maxLod = ml };
            global_mgr_ptr = &mgr;
            g_mask_calls = g_sqrt_calls = 0;
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.25f, mlb };
            run_lod_v3(cave, &args, regs);
            oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.0f, 0.25f, mlb, (uint32_t)(254 + pass), &ctrl, 1);
            char tag[64];
            snprintf(tag, sizeof tag, "%s/fuzz_pass=%d", vname, pass);
            failed |= check_regs(tag, regs, &args);
            failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
            if (g_mask_calls != 0 || g_sqrt_calls != 0) {
                fprintf(stderr, "FAIL [%s]: fuzz pass expected 0 slow calls, got mask=%llu sqrt=%llu\n",
                        tag, (unsigned long long)g_mask_calls, (unsigned long long)g_sqrt_calls);
                failed = 1;
            }
        }
        free(slots); free(got_m); free(ref_m); free(got_f); free(ref_f);
    }

    VirtualFree(cave, 0, MEM_RELEASE);
    free(bits_buf);
    return failed;
}

int main(int argc, char **argv)
{
    int failed = 0;
    int has_avx2 = __builtin_cpu_supports("avx2");

    /* 1. Test freshly compiled Native/lodloop.c (both SSE2 & AVX2) */
    failed |= run_suite("src-SSE2", EngineFixesLodLoopV3Sse2);
    if (has_avx2) {
        failed |= run_suite("src-AVX2", EngineFixesLodLoopV3Avx2);
    } else {
        fprintf(stderr, "FAIL: host CPU lacks AVX2\n");
        return 1;
    }

    /* 2. Dynamically load temp UCRT DLL (and shipped EngineFixesNative.dll when built with lodloop.c) */
    for (int ai = 1; ai < argc; ai++) {
        const char *dll_path = argv[ai];
        int required = (ai == 1) || (getenv("EF_REQUIRE_SHIPPED_DLL") != NULL);
        HMODULE h = LoadLibraryA(dll_path);
        if (!h) {
            if (required) {
                fprintf(stderr, "FAIL: LoadLibraryA('%s') failed (%lu)\n", dll_path, (unsigned long)GetLastError());
                return 1;
            }
            continue;
        }
        FARPROC pSse2 = GetProcAddress(h, "EngineFixesLodLoopV3Sse2");
        FARPROC pAvx2 = GetProcAddress(h, "EngineFixesLodLoopV3Avx2");
        if (!pSse2 || !pAvx2) {
            FreeLibrary(h);
            if (required) {
                fprintf(stderr, "FAIL: missing EngineFixesLodLoopV3* exports in '%s'\n", dll_path);
                return 1;
            }
            printf("NOTE: '%s' does not yet export EngineFixesLodLoopV3* (add lodloop.c to Native/build.sh)\n", dll_path);
            continue;
        }
        LodV3Fn dSse2 = NULL, dAvx2 = NULL;
        memcpy(&dSse2, &pSse2, sizeof dSse2);
        memcpy(&dAvx2, &pAvx2, sizeof dAvx2);
        failed |= run_suite(ai == 1 ? "tmpdll-SSE2" : "shipped-SSE2", dSse2);
        failed |= run_suite(ai == 1 ? "tmpdll-AVX2" : "shipped-AVX2", dAvx2);
        FreeLibrary(h);
    }

    if (!failed) {
        printf("OK: lod_loop_v3 passed full bit-exact oracle suite for AVX2 + SSE2 "
               "(%zuB zero-VEX trampoline, CrossFade +-16 ULP sweep, inline SpeedTree/Animated 0-call, "
               "A1 multi-manager guard, 8-residue alignment, PAGE_NOACCESS guards, 4096-slot fuzz, full ABI/canary)\n",
               sizeof routine_v3);
    }
    return failed;
}
EOF

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off -I"$t" \
    -o "$t/run.exe" "$t/run.c" "$here/../../Native/lodloop.c" "$t/harness.S" -lm

if command -v cygpath >/dev/null 2>&1; then
    TMP_DLL_WIN="$(cygpath -w "$t/lodloop_test.dll")"
    SHIPPED_DLL_WIN="$(cygpath -w "$here/../../Native/EngineFixesNative.dll")"
else
    TMP_DLL_WIN="$t/lodloop_test.dll"
    SHIPPED_DLL_WIN="$here/../../Native/EngineFixesNative.dll"
fi

if grep -q 'lodloop\.c' "$here/../../Native/build.sh" 2>/dev/null; then
    EF_REQUIRE_SHIPPED_DLL=1 "$t/run.exe" "$TMP_DLL_WIN" "$SHIPPED_DLL_WIN"
else
    "$t/run.exe" "$TMP_DLL_WIN" "$SHIPPED_DLL_WIN"
fi
