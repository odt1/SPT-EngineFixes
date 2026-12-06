#!/bin/bash
# Checks UnityLodLoopV2Patch:
# 1. lod_loop_v2.s assembles with 0 relocations to exact AVX2 and SSE2 routines
#    delimited by explicit *_end symbols, with all trailing COFF padding bytes == 0x90.
# 2. Original (19B) matches UnityPlayer.dll at RVA 0x4FC7C0; RoutineAvx2, RoutineSse2, slot
#    offsets, RVAs, and consistent line endings in UnityLodLoopV2Patch.cs match byte-for-byte.
# 3. Disassembly audit:
#    - lod_loop_v2_avx2 has exact 3 vzeroupper instructions (before sqrt_slot, mask_slot, and
#      back_slot exit), with zero VEX instructions between vzeroupper and any external call/exit.
#    - lod_loop_v2_sse2 has ZERO AVX/AVX2/VEX/EVEX/SSE3/SSSE3/SSE4/BMI/POPCNT instructions.
# 4. CFG safety audit on UnityPlayer.dll!LODGroupManager::CalculateLODMasks (0x4FC670..0x4FC8A3):
#    exact instruction boundaries [0x4FC7C0, 0x4FC7D3) and 0x4FC872, 0 interior jump targets.
# 5. Native x64 execution harness runs BOTH lod_loop_v2_avx2 AND lod_loop_v2_sse2 in Unity's
#    exact CalculateLODMasks stack frame & register state against a bit-exact C oracle of
#    CalculateLODMask across:
#    - count = 1, 2, 16, 17, 32, 33, 64, 65
#    - 32+ forced 0x80 runs (zero slot reads / zero mask_slot calls)
#    - mixed 0x80 & active indices at every bit offset 0..31
#    - 1/256 refresh block boundaries (idx 1, 31, 32, 8191, 8192, 16383, 16384 across 256 passes)
#    - non-0x80 forced bytes (0x01..0x7F, 0xFF) with mask_slot calls == 0
#    - culled groups (dist2 >= maxDist2, negative/zero/-Inf maxDist, +Inf dist2, maxLod >= lodCount)
#    - maxLod = 0, 1, 2, 7 and lodCount = 0, 1, 4, 8 with LODFadeMode.None (mask_slot calls == 0!)
#    - percentage cross-fade, SpeedTree (0x80000000), animated cross-fade (0x80000001/0x80000003)
#      both active and culled-fade (multi-frame transitions + fadeParam <= 0)
#    - negative dist2 (asserting sqrt_slot called) and NaN in x/y/z/cam/scale/maxDist/distances[i]
#    - volatile-register clobbering + 16B stack alignment check inside mock sqrt_slot / mask_slot
#    - stack frame canary [rsp+0x40..0x9F] and full callee-saved register verification
#      (rbx, rbp, rsi, rdi, r12..r15, rsp, xmm6..xmm15).
# usage: lod_loop_v2_check.sh [path to UnityPlayer.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/v2.o" "$here/lod_loop_v2.s"
relocs=$(objdump -r "$t/v2.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: lod_loop_v2.s produced relocations"; objdump -r "$t/v2.o"; exit 1; }
objcopy -O binary -j .text "$t/v2.o" "$t/v2.bin"
nm "$t/v2.o" > "$t/v2.nm"
objdump -d -M intel "$t/v2.o" > "$t/v2.dis"

"$py" - "$here/../../Client/NativePatches/UnityLodLoopV2Patch.cs" "$dll" "$t/v2.bin" "$t/v2.nm" "$t/v2.dis" "$t/fn.bin" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs_path, dll_path, bin_path, nm_path, dis_path, fn_out, out_h = sys.argv[1:]

syms = {}
for line in open(nm_path, encoding='utf-8'):
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

avx2_start = syms['lod_loop_v2_avx2']
avx2_end   = syms['lod_loop_v2_avx2_end']
sse2_start = syms['lod_loop_v2_sse2']
sse2_end   = syms['lod_loop_v2_sse2_end']

assert avx2_start == 0, f'unexpected avx2 start: {avx2_start}'
assert sse2_start % 16 == 0, f'sse2 start {sse2_start:#x} not 16-byte aligned'
assert sse2_start >= avx2_end, 'avx2 and sse2 overlap'

raw = open(bin_path, 'rb').read()
assert len(raw) >= sse2_end, f'assembled binary truncated: {len(raw)} < {sse2_end}'
assert all(b == 0x90 for b in raw[sse2_end:]), f'non-NOP trailing COFF padding: {raw[sse2_end:].hex(" ")}'

avx2_asm = raw[avx2_start:avx2_end]
sse2_asm = raw[sse2_start:sse2_end]

def get_slots(prefix, base):
    res = {}
    for k in ('back_slot', 'mask_slot', 'sqrt_slot', 'cell_slot'):
        off = syms[f'{prefix}_{k}'] - base
        assert off % 8 == 0, f'{prefix}_{k} offset {off:#x} not 8-byte aligned'
        res[k] = off
    return res

avx2_slots = get_slots('lod_loop_v2_avx2', avx2_start)
sse2_slots = get_slots('lod_loop_v2_sse2', sse2_start)

# Disassembly ISA & vzeroupper audit
insns = []
for ln in open(dis_path, encoding='utf-8'):
    m = re.match(r'^\s*([0-9a-f]+):\s+((?:[0-9a-f]{2} )+)\s*(\S+)(?:\s+(.*))?$', ln)
    if m:
        addr = int(m.group(1), 16)
        hexbytes = m.group(2).strip().split()
        mnem = m.group(3)
        ops = (m.group(4) or '').strip()
        insns.append((addr, hexbytes, mnem, ops))

# Audit AVX2 vzeroupper placement
avx2_code_end = syms['lod_loop_v2_avx2_back_slot']
avx2_insns = [x for x in insns if avx2_start <= x[0] < avx2_code_end]
vzero_addrs = [a for a, _, mn, _ in avx2_insns if mn == 'vzeroupper']
assert len(vzero_addrs) == 3, f'AVX2 expected 3 vzeroupper instructions, found {len(vzero_addrs)}: {[hex(x) for x in vzero_addrs]}'
# Verify no VEX instruction sits between vzeroupper and any external call / back_slot jump
for idx, (a, hb, mn, ops) in enumerate(avx2_insns):
    if mn == 'call' or (mn == 'jmp' and 'back_slot' in ops):
        # Walk backward to find preceding vzeroupper or jmp (for .La_call_mask entered from both vzeroupper paths,
        # or .La_done_novex entered before any VEX instruction executed)
        prev = avx2_insns[idx - 1]
        if mn == 'call' and 'sqrt_slot' in ops:
            assert prev[2] == 'vzeroupper', f'expected vzeroupper immediately before sqrt_slot call at {hex(a)}, got {prev[2]}'
        elif mn == 'call' and 'mask_slot' in ops:
            # Verify all instructions from .La_call_mask (after vzeroupper) to call mask_slot are non-VEX
            j = idx - 1
            while j >= 0 and avx2_insns[j][2] != 'vzeroupper':
                assert not avx2_insns[j][2].startswith('v') and avx2_insns[j][1][0] not in ('c4', 'c5', '62'), (
                    f'VEX instruction {avx2_insns[j]} between vzeroupper and mask_slot call at {hex(a)}'
                )
                j -= 1
            assert j >= 0, f'no vzeroupper found before mask_slot call at {hex(a)}'
        elif mn == 'jmp' and 'back_slot' in ops:
            assert prev[2] == 'vzeroupper', f'expected vzeroupper immediately before back_slot jmp at {hex(a)}, got {prev[2]}'

# Audit SSE2 routine: ZERO non-SSE2 instructions!
sse2_code_end = syms['lod_loop_v2_sse2_back_slot']
sse2_insns = [x for x in insns if sse2_start <= x[0] < sse2_code_end]
assert len(sse2_insns) > 50, f'too few SSE2 instructions parsed: {len(sse2_insns)}'
forbidden_mnems = {
    'tzcnt', 'lzcnt', 'blsr', 'blsi', 'blsmsk', 'andn', 'bextr', 'bzhi', 'mulx', 'pdep', 'pext',
    'rorx', 'sarx', 'shlx', 'shrx', 'popcnt', 'pshufb', 'palignr', 'ptest', 'roundss', 'roundps',
    'insertps', 'extractps', 'blendps', 'blendvps', 'pblendvb', 'pblendw', 'dpps', 'haddps',
    'hsubps', 'addsubps', 'movshdup', 'movsldup', 'movddup', 'lddqu', 'phaddw', 'phaddd',
    'pmaddubsw', 'pmulhrsw', 'psignb', 'psignw', 'psignd', 'pabsb', 'pabsw', 'pabsd',
    'pmovsxbw', 'pmovsxbd', 'pmovsxbq', 'pmovsxwd', 'pmovsxwq', 'pmovsxdq',
    'pmovzxbw', 'pmovzxbd', 'pmovzxbq', 'pmovzxwd', 'pmovzxwq', 'pmovzxdq',
    'pminsb', 'pmaxsb', 'pminuw', 'pmaxuw', 'pminud', 'pmaxud', 'pminsd', 'pmaxsd',
    'pcmpeqq', 'pcmpgtq', 'pmulld', 'pmuldq', 'packusdw', 'pinsrb', 'pinsrd', 'pinsrq',
    'pextrb', 'pextrd', 'pextrq', 'mpsadbw', 'phminposuw',
}
for a, hb, mn, ops in sse2_insns:
    assert not mn.startswith('v'), f'SSE2 contains VEX/AVX mnemonic at {hex(a)}: {mn} {ops}'
    assert mn not in forbidden_mnems, f'SSE2 contains non-SSE2 mnemonic at {hex(a)}: {mn} {ops}'
    assert hb[0] not in ('c4', 'c5', '62'), f'SSE2 contains VEX/EVEX prefix at {hex(a)}: {hb}'
    hex_joined = ' '.join(hb)
    assert '0f 38' not in hex_joined and '0f 3a' not in hex_joined, f'SSE2 contains SSSE3/SSE4 3-byte opcode at {hex(a)}: {hex_joined} ({mn})'

# Check UnityLodLoopV2Patch.cs consistent line endings (no mixed CRLF/LF) + exact byte/slot match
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

assert parse_const('TargetRva') == 0x4FC7C0
assert parse_const('BackRva')   == 0x4FC872
assert parse_const('MaskRva')   == 0x4FC400
assert parse_const('SqrtRva')   == 0x18343FC
assert parse_const('Avx2CellSlot') == avx2_slots['cell_slot']
assert parse_const('Sse2CellSlot') == sse2_slots['cell_slot']

def parse_byte_array(name):
    m = re.search(rf'{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing {name} in UnityLodLoopV2Patch.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

orig_cs = parse_byte_array('Original')
avx2_cs = parse_byte_array('RoutineAvx2')
sse2_cs = parse_byte_array('RoutineSse2')
assert len(orig_cs) == 19, f'expected 19B Original, got {len(orig_cs)}'
assert avx2_cs == avx2_asm, f'RoutineAvx2 mismatch (cs={len(avx2_cs)}B, asm={len(avx2_asm)}B)'
assert sse2_cs == sse2_asm, f'RoutineSse2 mismatch (cs={len(sse2_cs)}B, asm={len(sse2_asm)}B)'

def parse_slots(name):
    m = re.search(rf'{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing {name} in UnityLodLoopV2Patch.cs'
    return [(int(a, 16), b) for a, b in re.findall(r'\(\s*0x([0-9A-Fa-f]+)\s*,\s*(\w+)\s*\)', m.group(1))]

want_avx2_slots = [(avx2_slots['back_slot'], 'BackRva'), (avx2_slots['mask_slot'], 'MaskRva'), (avx2_slots['sqrt_slot'], 'SqrtRva')]
want_sse2_slots = [(sse2_slots['back_slot'], 'BackRva'), (sse2_slots['mask_slot'], 'MaskRva'), (sse2_slots['sqrt_slot'], 'SqrtRva')]
assert parse_slots('Avx2Slots') == want_avx2_slots, f'Avx2Slots mismatch'
assert parse_slots('Sse2Slots') == want_sse2_slots, f'Sse2Slots mismatch'

# Verify DLL bytes at RVA 0x4FC7C0 and dump CalculateLODMasks (0x4FC670..0x4FC8A3) for CFG audit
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

dll_orig = read_rva(0x4FC7C0, 19)
assert orig_cs == dll_orig, f'Original mismatch vs DLL:\n  cs:  {orig_cs.hex(" ")}\n  dll: {dll_orig.hex(" ")}'
open(fn_out, 'wb').write(read_rva(0x4FC670, 0x4FC8A3 - 0x4FC670))

with open(out_h, 'w', encoding='utf-8') as f:
    f.write(f'static const unsigned char routine_avx2[{len(avx2_asm)}] = {{{",".join(str(b) for b in avx2_asm)}}};\n')
    f.write(f'static const unsigned char routine_sse2[{len(sse2_asm)}] = {{{",".join(str(b) for b in sse2_asm)}}};\n')
    for k, v in avx2_slots.items():
        f.write(f'#define AVX2_{k.upper()} 0x{v:X}\n')
    for k, v in sse2_slots.items():
        f.write(f'#define SSE2_{k.upper()} 0x{v:X}\n')

print(f'bytes OK: Original (19B @ 0x4FC7C0) matches DLL; AVX2 ({len(avx2_asm)}B, vzeroupper={len(vzero_addrs)}), '
      f'SSE2 ({len(sse2_asm)}B, 0 non-SSE2 insns across {len(sse2_insns)} insns) match lod_loop_v2.s & UnityLodLoopV2Patch.cs')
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
assert lo in addrs and hi in addrs and back in addrs, f'non-instruction boundary [{hex(lo)}, {hex(hi)}) or back {hex(back)}'

entry_jumps = []
for a, mnem, ops in insns:
    if mnem.startswith('j') or mnem == 'call':
        tm = re.search(r'0x([0-9a-f]+)', ops)
        if tm:
            tgt = int(tm.group(1), 16)
            assert not (lo < tgt < hi), f'branch from {hex(a)} targets strictly inside ({hex(lo)}, {hex(hi)}) at {hex(tgt)}'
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
# void run_lod_v2(void *cave, const struct RunArgs *args, uint64_t *regs_out)
# Win64 ABI: rcx = cave, rdx = args, r8 = regs_out.
# Sets up UnityPlayer!CalculateLODMasks's exact perspective-loop stack frame & registers:
#   [rsp+0x00..0x1f] = 32B shadow space
#   [rsp+0x20..0x37] = outgoing args 5..7 for CalculateLODMask
#   [rsp+0x38..0x3f] = unused 8B alignment gap in Unity's frame (cave scratch)
#   [rsp+0x40..0x9f] = canary pattern (must NOT be modified by cave!)
#   [rsp+0xa8]       = masks base pointer
#   [rsp+0xb0]       = Unity scratch spill slot
#   [rsp+0xc0..0x15f]= harness saved xmm6..xmm15
#   [rsp+0x160]      = regs_out
#   [rsp+0x168]      = expected rsp
#   rsp % 16 == 0!
#
# regs_out layout (32 uint64_t):
#   [0]  rbx (final group index)
#   [1]  rbp (final fade ptr)
#   [2]  rsi (manager - invariant)
#   [3]  rdi (final slot byte offset)
#   [4]  r12 (params - invariant)
#   [5]  r14 (count - invariant)
#   [6]  r15 (maxLodBit - invariant)
#   [7]  rsp_delta (expected_rsp - actual_rsp, must be 0)
#   [8]  canary_corrupted_count (must be 0)
#   [9..28] xmm6..xmm15 (lo64, hi64 each)
.globl run_lod_v2, lod_v2_back
run_lod_v2:
    push rbx; push rbp; push rsi; push rdi; push r12; push r13; push r14; push r15
    # 8 pushes (64B) + return addr (8B) => rsp % 16 == 8; sub 0x178 => rsp % 16 == 0!
    sub rsp, 0x178
    movdqu [rsp + 0x0c0], xmm6;  movdqu [rsp + 0x0d0], xmm7
    movdqu [rsp + 0x0e0], xmm8;  movdqu [rsp + 0x0f0], xmm9
    movdqu [rsp + 0x100], xmm10; movdqu [rsp + 0x110], xmm11
    movdqu [rsp + 0x120], xmm12; movdqu [rsp + 0x130], xmm13
    movdqu [rsp + 0x140], xmm14; movdqu [rsp + 0x150], xmm15
    mov [rsp + 0x160], r8       # regs_out
    mov [rsp + 0x168], rsp      # expected rsp

    # Fill [rsp+0x40..0x9f] (96 bytes = 12 qwords) with canary 0x5A5A5A5A5A5A5A5A
    mov rax, 0x5A5A5A5A5A5A5A5A
    mov r9d, 12
    lea r10, [rsp + 0x40]
.Lfill_canary:
    mov [r10], rax
    add r10, 8
    dec r9d
    jnz .Lfill_canary

    # Populate Unity frame slot [rsp+0xa8] = args->masks
    mov rax, [rdx + 0x10]
    mov [rsp + 0xa8], rax

    # Seed xmm6 = {scale2, 0xCAFEBABE, ...}, xmm7 = {fade_param, 0xDEADBEEF, ...}, xmm8..xmm15 = sentinels
    mov r10, 0x030405060708090A
    mov r11, 0x1213141516171819
    mov rbx, 0x0101010101010101
    movq xmm2, r11

    mov eax, [rdx + 0x28]       # scale2 bits
    mov r9, 0xCAFEBABE00000000
    or rax, r9
    movq xmm6, rax;  punpcklqdq xmm6,  xmm2

    mov eax, [rdx + 0x2c]       # fade_param bits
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
    mov r15d, [rdx + 0x30]      # max_lod_bit (zero-extended)
    mov ebx, 1
    mov edi, 0x68
    mov r13, 0x6666777788889999

    # Poison volatile regs (prove cave does not rely on any pre-populated volatile reg)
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

lod_v2_back:
    mov r10, [rsp + 0x160]      # regs_out
    mov [r10 + 0x00], rbx
    mov [r10 + 0x08], rbp
    mov [r10 + 0x10], rsi
    mov [r10 + 0x18], rdi
    mov [r10 + 0x20], r12
    mov [r10 + 0x28], r14
    mov [r10 + 0x30], r15
    mov r11, [rsp + 0x168]
    sub r11, rsp
    mov [r10 + 0x38], r11

    # Check 12-qword canary at [rsp+0x40..0x9f]
    xor eax, eax
    mov r8, 0x5A5A5A5A5A5A5A5A
    mov ecx, 12
    lea r9, [rsp + 0x40]
.Lchk_canary:
    cmp [r9], r8
    je .Lcan_ok
    inc rax
.Lcan_ok:
    add r9, 8
    dec ecx
    jnz .Lchk_canary
    mov [r10 + 0x40], rax

    movdqu [r10 + 0x48], xmm6;  movdqu [r10 + 0x58], xmm7
    movdqu [r10 + 0x68], xmm8;  movdqu [r10 + 0x78], xmm9
    movdqu [r10 + 0x88], xmm10; movdqu [r10 + 0x98], xmm11
    movdqu [r10 + 0xA8], xmm12; movdqu [r10 + 0xB8], xmm13
    movdqu [r10 + 0xC8], xmm14; movdqu [r10 + 0xD8], xmm15

    movdqu xmm6,  [rsp + 0x0c0]; movdqu xmm7,  [rsp + 0x0d0]
    movdqu xmm8,  [rsp + 0x0e0]; movdqu xmm9,  [rsp + 0x0f0]
    movdqu xmm10, [rsp + 0x100]; movdqu xmm11, [rsp + 0x110]
    movdqu xmm12, [rsp + 0x120]; movdqu xmm13, [rsp + 0x130]
    movdqu xmm14, [rsp + 0x140]; movdqu xmm15, [rsp + 0x150]
    add rsp, 0x178
    pop r15; pop r14; pop r13; pop r12; pop rdi; pop rsi; pop rbp; pop rbx
    ret

# Volatile-clobbering & stack-alignment-verifying wrappers around C mock_sqrt_c / mock_mask_c.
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
    # Clobber ALL volatile GPRs & xmm1..xmm5 (keep return float in xmm0)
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
    # Forward 7-arg Win64 call: rcx, xmm1, r8d, r9d, [rsp+0x28], [rsp+0x30], [rsp+0x38]
    sub rsp, 0x48
    mov eax, [rsp + 0x48 + 0x28]
    mov [rsp + 0x20], eax
    mov rax, [rsp + 0x48 + 0x30]
    mov [rsp + 0x28], rax
    mov rax, [rsp + 0x48 + 0x38]
    mov [rsp + 0x30], rax
    call mock_mask_c
    add rsp, 0x48
    # Clobber ALL volatile GPRs & xmm0..xmm5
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
    float x;            /* +0x00 */
    float y;            /* +0x04 */
    float z;            /* +0x08 */
    float size;         /* +0x0C (used by SpeedTree LOD 0) */
    float maxDistance;  /* +0x10 */
    uint32_t lodCount;  /* +0x14 */
    float distances[8]; /* +0x18..+0x37 */
    uint32_t fadeInfo[8]; /* +0x38..+0x57 */
    uint8_t pad[8];     /* +0x58..+0x5F */
    uint8_t forceLodMask; /* +0x60 */
    uint8_t pad2[7];    /* +0x61..+0x67 */
};
_Static_assert(sizeof(struct LodSlot) == 0x68, "LodSlot size == 0x68");
_Static_assert(offsetof(struct LodSlot, maxDistance) == 0x10, "maxDistance == 0x10");
_Static_assert(offsetof(struct LodSlot, lodCount) == 0x14, "lodCount == 0x14");
_Static_assert(offsetof(struct LodSlot, distances) == 0x18, "distances == 0x18");
_Static_assert(offsetof(struct LodSlot, fadeInfo) == 0x38, "fadeInfo == 0x38");
_Static_assert(offsetof(struct LodSlot, forceLodMask) == 0x60, "forceLodMask == 0x60");

struct LodManager {
    uint8_t pad0[8];
    struct LodSlot *slots; /* +0x08 */
    uint8_t pad1[0x2c - 0x10];
    uint32_t maxLod;       /* +0x2C */
};
_Static_assert(offsetof(struct LodManager, slots) == 0x08, "slots == 0x08");
_Static_assert(offsetof(struct LodManager, maxLod) == 0x2C, "maxLod == 0x2C");

struct LodParams {
    uint32_t ortho;  /* +0x00 */
    float camX;      /* +0x04 */
    float camY;      /* +0x08 */
    float camZ;      /* +0x0C */
};

struct BitsetControl {
    uint32_t passCounter; /* +0x00 (atomic lock xadd) */
    uint32_t bitCapacity; /* +0x04 (slot bits covered by bitsPtr; multiple of 256) */
    uint8_t *bitsPtr;     /* +0x08 (out-of-band forced-cull bitset) */
};
_Static_assert(sizeof(struct BitsetControl) == 16, "BitsetControl size == 16");
_Static_assert(offsetof(struct BitsetControl, passCounter) == 0, "passCounter == 0");
_Static_assert(offsetof(struct BitsetControl, bitCapacity) == 4, "bitCapacity == 4");
_Static_assert(offsetof(struct BitsetControl, bitsPtr) == 8, "bitsPtr == 8");

static void set_bit(uint8_t *bits, uint64_t idx)
{
    bits[idx >> 3] |= (uint8_t)(1u << (idx & 7));
}

static void clear_bit(uint8_t *bits, uint64_t idx)
{
    bits[idx >> 3] &= (uint8_t)~(1u << (idx & 7));
}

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

extern void run_lod_v2(void *cave, const struct RunArgs *args, uint64_t *regs_out);
extern char lod_v2_back[];
extern float mock_sqrt_thunk(float x);
extern void mock_mask_thunk(const struct LodSlot *slot, float dist, uint32_t max_lod,
                            uint8_t max_lod_bit, float fade_param, uint8_t *out_mask, float *out_fade);

uint64_t g_misaligned_calls = 0;
static uint64_t g_sqrt_calls = 0;
static uint64_t g_mask_calls = 0;

static uint32_t f2u(float f) { uint32_t u; memcpy(&u, &f, 4); return u; }
static float u2f(uint32_t u) { float f; memcpy(&f, &u, 4); return f; }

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
                float mx = (0.0f > num) ? 0.0f : num;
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
                                   uint32_t next_counter, const struct BitsetControl *ctrl)
{
    for (uint64_t i = 1; i < count; i++) {
        int forced_bit = (i < ctrl->bitCapacity && ctrl->bitsPtr != NULL &&
                          (((ctrl->bitsPtr[i >> 3] >> (i & 7)) & 1u) != 0));
        if (masks[i] == 0x80 && forced_bit && (((uint32_t)(i >> 13) & 255u) != (next_counter & 255u)))
            continue;
        const struct LodSlot *s = &mgr->slots[i];
        float dx = s->x - p->camX;
        float dy = s->y - p->camY;
        float dz = s->z - p->camZ;
        float dist2 = ((dx * dx + dy * dy) + dz * dz) * scale2;
        float dist = (!isnan(dist2) && 0.0f > dist2) ? sqrtf(dist2) : sqrtf(dist2);
        oracle_calculate_lod_mask(s, dist, mgr->maxLod, max_lod_bit, fade_param, &masks[i], &fades[i]);
    }
}

static int check_regs(const char *tag, const uint64_t regs[29], const struct RunArgs *a)
{
    if (regs[0] != a->count) { fprintf(stderr, "FAIL [%s]: final rbx=%llu want %llu\n", tag, (unsigned long long)regs[0], (unsigned long long)a->count); return 1; }
    uint64_t want_rbp = (uint64_t)(uintptr_t)(a->fades + a->count);
    if (regs[1] != want_rbp) { fprintf(stderr, "FAIL [%s]: final rbp=%#llx want %#llx\n", tag, (unsigned long long)regs[1], (unsigned long long)want_rbp); return 1; }
    if (regs[2] != (uint64_t)(uintptr_t)a->manager) { fprintf(stderr, "FAIL [%s]: rsi clobbered\n", tag); return 1; }
    uint64_t want_rdi = a->count * 0x68ULL;
    if (regs[3] != want_rdi) { fprintf(stderr, "FAIL [%s]: final rdi=%#llx want %#llx\n", tag, (unsigned long long)regs[3], (unsigned long long)want_rdi); return 1; }
    if (regs[4] != (uint64_t)(uintptr_t)a->params) { fprintf(stderr, "FAIL [%s]: r12 clobbered\n", tag); return 1; }
    if (regs[5] != a->count) { fprintf(stderr, "FAIL [%s]: r14 clobbered\n", tag); return 1; }
    if (regs[6] != a->max_lod_bit) { fprintf(stderr, "FAIL [%s]: r15 clobbered\n", tag); return 1; }
    if (regs[7] != 0) { fprintf(stderr, "FAIL [%s]: rsp delta=%lld\n", tag, (long long)regs[7]); return 1; }
    if (regs[8] != 0) { fprintf(stderr, "FAIL [%s]: stack canary corrupted (%llu qwords)\n", tag, (unsigned long long)regs[8]); return 1; }
    if (g_misaligned_calls != 0) { fprintf(stderr, "FAIL [%s]: misaligned external call (%llu)\n", tag, (unsigned long long)g_misaligned_calls); return 1; }

    const uint64_t hi = 0x1213141516171819ULL;
    uint64_t want_x6_lo = 0xCAFEBABE00000000ULL | (uint64_t)f2u(a->scale2);
    uint64_t want_x7_lo = 0xDEADBEEF00000000ULL | (uint64_t)f2u(a->fade_param);
    if (regs[9] != want_x6_lo || regs[10] != hi) { fprintf(stderr, "FAIL [%s]: xmm6 clobbered\n", tag); return 1; }
    if (regs[11] != want_x7_lo || regs[12] != hi) { fprintf(stderr, "FAIL [%s]: xmm7 clobbered\n", tag); return 1; }
    uint64_t lo = 0x030405060708090AULL;
    for (int xi = 2; xi < 10; xi++) {
        if (regs[9 + xi * 2] != lo || regs[10 + xi * 2] != hi) {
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

static void *alloc_cave(const unsigned char *code, size_t len,
                        size_t back_off, size_t mask_off, size_t sqrt_off, size_t cell_off,
                        struct BitsetControl *ctrl)
{
    uint8_t *mem = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!mem) { fprintf(stderr, "VirtualAlloc failed\n"); exit(1); }
    memcpy(mem, code, len);
    *(uint64_t *)(mem + back_off) = (uint64_t)(uintptr_t)lod_v2_back;
    *(uint64_t *)(mem + mask_off) = (uint64_t)(uintptr_t)mock_mask_thunk;
    *(uint64_t *)(mem + sqrt_off) = (uint64_t)(uintptr_t)mock_sqrt_thunk;
    *(uint64_t *)(mem + cell_off) = (uint64_t)(uintptr_t)ctrl;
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

static int run_suite(const char *vname, void *cave, struct BitsetControl *ctrl)
{
    int failed = 0;
    uint64_t regs[29];
    struct LodParams params = { 0, 10.0f, -5.0f, 20.0f };
    enum { BITS_CAP = 32768, BITS_BYTES = BITS_CAP / 8 };
    uint8_t *bits_buf = (uint8_t *)calloc(BITS_BYTES, 1);
    if (!bits_buf) { fprintf(stderr, "calloc(bits_buf) failed\n"); return 1; }
    ctrl->bitCapacity = BITS_CAP;
    ctrl->bitsPtr = bits_buf;

    /* --- Test 1: Boundary counts (1, 2, 16, 17, 32, 33, 64, 65) with zero-call fast path --- */
    const uint64_t counts[] = { 1, 2, 16, 17, 32, 33, 64, 65 };
    const float d4[4] = { 10.0f, 30.0f, 80.0f, 200.0f };
    const uint32_t f0[4] = { 0, 0, 0, 0 };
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
        ctrl->passCounter = 5; /* block 5 -> block 0 NOT refreshed */
        g_mask_calls = g_sqrt_calls = g_misaligned_calls = 0;
        struct RunArgs args = { &mgr, &params, got_m, got_f, n, 1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v2(cave, &args, regs);
        oracle_run_perspective(&mgr, &params, ref_m, ref_f, n, 1.0f, 0.1f, max_lod_bit_of(0), 6, ctrl);
        char tag[64];
        snprintf(tag, sizeof tag, "%s/count=%llu", vname, (unsigned long long)n);
        failed |= check_regs(tag, regs, &args);
        failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, n);
        if (g_mask_calls != 0 || g_sqrt_calls != 0) {
            fprintf(stderr, "FAIL [%s]: expected 0 slow calls, got mask=%llu sqrt=%llu\n",
                    tag, (unsigned long long)g_mask_calls, (unsigned long long)g_sqrt_calls);
            failed = 1;
        }
        if (ctrl->passCounter != 6) { fprintf(stderr, "FAIL [%s]: passCounter=%u want 6\n", tag, ctrl->passCounter); failed = 1; }
        free(slots); free(got_m); free(ref_m); free(got_f); free(ref_f);
    }

    /* --- Test 2: Mixed 0x80 & active at EVERY bit offset 0..31 + 32+ forced 0x80 skip runs --- */
    {
        enum { N = 192 };
        struct LodSlot slots[N];
        uint8_t got_m[N], ref_m[N];
        float got_f[N], ref_f[N];
        /* Single bit set at every offset k = 0..31 in chunk [32..63], surrounded by 32+ 0x80 runs */
        for (int k = 0; k < 32; k++) {
            memset(slots, 0, sizeof slots);
            memset(got_m, 0x80, sizeof got_m);
            memset(got_f, 0, sizeof got_f);
            memset(bits_buf, 0xFF, (N + 7) / 8);
            for (int i = 1; i < N; i++) {
                /* Deliberately make forced=0 on 0x80 slots so skipping vs reading is distinguishable */
                slots[i] = make_slot(params.camX + 5.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            }
            /* Activate bit k in [32..63], plus pair (k, 31-k) in [96..127] */
            got_m[32 + k] = 0x02;
            got_m[96 + k] = 0x04;
            got_m[96 + (31 - k)] = 0x08;
            memcpy(ref_m, got_m, sizeof got_m);
            memcpy(ref_f, got_f, sizeof got_f);

            struct LodManager mgr = { .slots = slots, .maxLod = 0 };
            ctrl->passCounter = 10; /* next = 11 -> block 0 not refreshed */
            g_mask_calls = g_sqrt_calls = 0;
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.1f, max_lod_bit_of(0) };
            run_lod_v2(cave, &args, regs);
            oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.0f, 0.1f, max_lod_bit_of(0), 11, ctrl);
            char tag[64];
            snprintf(tag, sizeof tag, "%s/bit=%d", vname, k);
            failed |= check_regs(tag, regs, &args);
            failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
            if (g_mask_calls != 0) {
                fprintf(stderr, "FAIL [%s]: expected 0 mask_slot calls, got %llu\n", tag, (unsigned long long)g_mask_calls);
                failed = 1;
            }
        }
    }

    /* --- Test 3: 1/256 refresh block boundary (blocks 0, 1, 2 across 256 passes) --- */
    {
        const uint64_t N = 16500; /* block 0: 1..8191, block 1: 8192..16383, block 2: 16384..16499 */
        struct LodSlot *slots = (struct LodSlot *)calloc(N, sizeof *slots);
        uint8_t *masks = (uint8_t *)malloc(N);
        float *fades = (float *)calloc(N, sizeof(float));
        memset(masks, 0x80, N);
        memset(bits_buf, 0xFF, (N + 7) / 8);
        for (uint64_t i = 1; i < N; i++) {
            slots[i] = make_slot(params.camX + 15.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0x80);
        }
        /* Clear forceLodMask behind EngineFixes's back at exact block boundaries */
        const uint64_t probes[] = { 1, 15, 16, 31, 32, 8190, 8191, 8192, 8193, 8223, 8224, 16382, 16383, 16384, 16499 };
        for (size_t pi = 0; pi < sizeof(probes)/sizeof(probes[0]); pi++) {
            slots[probes[pi]].forceLodMask = 0; /* dist=15 -> LOD1 (mask=0x02) when refreshed */
        }

        struct LodManager mgr = { .slots = slots, .maxLod = 0 };
        ctrl->passCounter = 0;
        g_mask_calls = g_sqrt_calls = 0;

        /* Pass 1: counter=1 -> ONLY block 1 (8192..16383) refreshed! */
        struct RunArgs args = { &mgr, &params, masks, fades, N, 1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v2(cave, &args, regs);
        failed |= check_regs("refresh/pass1", regs, &args);
        if (masks[8191] != 0x80 || masks[8192] != 0x02 || masks[16383] != 0x02 || masks[16384] != 0x80 || masks[1] != 0x80) {
            fprintf(stderr, "FAIL [%s/refresh/pass1]: m[1]=%#x m[8191]=%#x m[8192]=%#x m[16383]=%#x m[16384]=%#x\n",
                    vname, masks[1], masks[8191], masks[8192], masks[16383], masks[16384]);
            failed = 1;
        }
        /* Pass 2: counter=2 -> block 2 (16384..16499) refreshed; block 0 STILL 0x80! */
        run_lod_v2(cave, &args, regs);
        if (masks[8191] != 0x80 || masks[16384] != 0x02 || masks[16499] != 0x02) {
            fprintf(stderr, "FAIL [%s/refresh/pass2]: m[8191]=%#x m[16384]=%#x m[16499]=%#x\n",
                    vname, masks[8191], masks[16384], masks[16499]);
            failed = 1;
        }
        /* Jump counter to 254 -> pass 255: block 255 -> block 0 STILL 0x80! */
        ctrl->passCounter = 254;
        run_lod_v2(cave, &args, regs);
        if (masks[1] != 0x80 || masks[31] != 0x80 || masks[32] != 0x80 || masks[8191] != 0x80) {
            fprintf(stderr, "FAIL [%s/refresh/pass255]: block 0 refreshed early: m[1]=%#x m[31]=%#x m[32]=%#x m[8191]=%#x\n",
                    vname, masks[1], masks[31], masks[32], masks[8191]);
            failed = 1;
        }
        /* Pass 256: counter=256 (low byte == 0) -> block 0 (1..8191) refreshed! */
        run_lod_v2(cave, &args, regs);
        if (ctrl->passCounter != 256 || masks[1] != 0x02 || masks[15] != 0x02 || masks[16] != 0x02 ||
            masks[31] != 0x02 || masks[32] != 0x02 || masks[8190] != 0x02 || masks[8191] != 0x02) {
            fprintf(stderr, "FAIL [%s/refresh/pass256]: block 0 missed: passCounter=%u m[1]=%#x m[31]=%#x m[32]=%#x m[8191]=%#x\n",
                    vname, ctrl->passCounter, masks[1], masks[31], masks[32], masks[8191]);
            failed = 1;
        }
        if (g_mask_calls != 0 || g_sqrt_calls != 0) {
            fprintf(stderr, "FAIL [%s/refresh]: expected 0 slow calls, got mask=%llu sqrt=%llu\n",
                    vname, (unsigned long long)g_mask_calls, (unsigned long long)g_sqrt_calls);
            failed = 1;
        }
        free(slots); free(masks); free(fades);
    }

    /* --- Test 4: Comprehensive fast-path (ZERO mask_slot calls) across maxLod=0,1,2,7 & lodCount=0,1,4,8 --- */
    {
        const uint32_t max_lods[] = { 0, 1, 2, 7 };
        const float d8[8] = { 5.0f, 10.0f, 20.0f, 40.0f, 60.0f, 80.0f, 120.0f, 200.0f };
        const float d_neg[4] = { -5.0f, 0.0f, 25.0f, 100.0f };
        const float d_inf[4] = { 10.0f, INFINITY, 50.0f, 100.0f };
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
            /* Non-0x80 forced bytes */
            const uint8_t fbytes[] = { 0x01, 0x02, 0x04, 0x0F, 0x3F, 0x7F, 0xFF };
            for (size_t fb = 0; fb < sizeof(fbytes); fb++)
                slots[idx++] = make_slot(params.camX + 999.0f, params.camY, params.camZ, 10.0f, 4, d4, f0, fbytes[fb]);
            /* Culled: dist2 > maxDist2, dist2 == maxDist2, maxDist == 0, -0, -5, -Inf, dist2 == +Inf */
            slots[idx++] = make_slot(params.camX + 250.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 200.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX, params.camY, params.camZ, 0.0f, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX, params.camY, params.camZ, -0.0f, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 1.0f, params.camY, params.camZ, -5.0f, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 1.0f, params.camY, params.camZ, -INFINITY, 4, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 1e25f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            /* lodCount = 0, 1, 4, 8 (including lodCount == 8 culled with animated fadeInfo[7] which does NOT animate!) */
            slots[idx++] = make_slot(params.camX + 1.0f, params.camY, params.camZ, 200.0f, 0, NULL, NULL, 0);
            slots[idx++] = make_slot(params.camX + 3.0f, params.camY, params.camZ, 200.0f, 1, d4, f0, 0);
            slots[idx++] = make_slot(params.camX + 50.0f, params.camY, params.camZ, 200.0f, 1, d4, f0, 0);
            /* lodCount = 4 fallthrough: dist < maxDist (500) but >= distances[3] (200) */
            slots[idx++] = make_slot(params.camX + 250.0f, params.camY, params.camZ, 500.0f, 4, d4, f0, 0);
            /* Negative/zero distances[0..1] skipped */
            slots[idx++] = make_slot(params.camX + 12.0f, params.camY, params.camZ, 200.0f, 4, d_neg, f0, 0);
            /* +Inf distance and +Inf maxDistance */
            slots[idx++] = make_slot(params.camX + 15.0f, params.camY, params.camZ, INFINITY, 4, d_inf, f0, 0);
            /* All 8 LOD levels active + culled for lodCount = 8 (fadeInfo[7] = 0x80000001 still fast-culled because lodCount >= 8!) */
            const float test_dists[] = { 0.0f, 3.0f, 7.0f, 15.0f, 30.0f, 50.0f, 70.0f, 100.0f, 150.0f, 250.0f };
            for (size_t di = 0; di < sizeof(test_dists)/sizeof(test_dists[0]); di++) {
                uint32_t f8a[8] = { 0, 0, 0, 0, 0, 0, 0, 0 };
                if (di == 9) f8a[7] = 0x80000001u; /* culled with lodCount==8 -> Unity writes 0 without calling anim */
                slots[idx++] = make_slot(params.camX + test_dists[di], params.camY, params.camZ, 200.0f, 8, d8, f8a, 0);
            }
            /* Place more fast-path groups into aligned chunks [32..63] and [64..95] */
            for (; idx < N; idx++) {
                float d = (float)((idx * 13) % 230);
                slots[idx] = make_slot(params.camX + d * 0.6f, params.camY + d * 0.8f, params.camZ, 200.0f, 8, d8, f8, 0);
                if (idx % 4 == 0) {
                    got_m[idx] = 0x80;
                    if (idx % 8 == 0) set_bit(bits_buf, (uint64_t)idx);
                }
            }

            memcpy(ref_m, got_m, sizeof got_m);
            memcpy(ref_f, got_f, sizeof got_f);
            struct LodManager mgr = { .slots = slots, .maxLod = ml };
            ctrl->passCounter = 10;
            g_mask_calls = g_sqrt_calls = 0;
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.5f * 1.5f, 0.25f, mlb };
            run_lod_v2(cave, &args, regs);
            oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.5f * 1.5f, 0.25f, mlb, 11, ctrl);
            char tag[64];
            snprintf(tag, sizeof tag, "%s/fast_maxLod=%u", vname, ml);
            failed |= check_regs(tag, regs, &args);
            failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
            if (g_mask_calls != 0 || g_sqrt_calls != 0) {
                fprintf(stderr, "FAIL [%s]: fast-path called slow helper! mask=%llu sqrt=%llu\n",
                        tag, (unsigned long long)g_mask_calls, (unsigned long long)g_sqrt_calls);
                failed = 1;
            }
        }
    }

    /* --- Test 5: All fade modes (percentage, SpeedTree, animated active & culled) + multi-pass --- */
    {
        enum { N = 96 };
        struct LodSlot slots[N];
        uint8_t got_m[N], ref_m[N];
        float got_f[N], ref_f[N];
        memset(slots, 0, sizeof slots);
        memset(got_m, 0x80, sizeof got_m);
        memset(got_f, 0, sizeof got_f);
        memset(bits_buf, 0xFF, (N + 7) / 8);

        /* Place fade cases both in scalar prefix (1..31) and in vector chunk [32..63] */
        const int bases[2] = { 1, 32 };
        for (int b = 0; b < 2; b++) {
            int k = bases[b];
            /* Percentage cross-fade: inside transition zone & outside transition zone */
            uint32_t f_pct[4] = { f2u(4.0f), f2u(5.0f), f2u(10.0f), f2u(20.0f) };
            slots[k]   = make_slot(params.camX + 8.0f,  params.camY, params.camZ, 200.0f, 4, d4, f_pct, 0); got_m[k]   = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k]   = make_slot(params.camX + 3.0f,  params.camY, params.camZ, 200.0f, 4, d4, f_pct, 0); got_m[k]   = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;
            /* SpeedTree: LOD 0 (uses slot.size) and LOD 2 (uses distances[1]) */
            uint32_t f_st[4] = { 0x80000000u, 0x80000000u, 0x80000000u, 0x80000000u };
            slots[k]   = make_slot(params.camX + 5.0f,  params.camY, params.camZ, 200.0f, 4, d4, f_st,  0); got_m[k]   = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k]   = make_slot(params.camX + 50.0f, params.camY, params.camZ, 200.0f, 4, d4, f_st,  0); got_m[k]   = 0x04; clear_bit(bits_buf, (uint64_t)k); k++;
            /* Animated cross-fade 0x80000001 (fade-in from higher LOD) and 0x80000003 (both directions) */
            uint32_t f_an1[4] = { 0x80000001u, 0x80000001u, 0x80000001u, 0x80000001u };
            uint32_t f_an3[4] = { 0x80000003u, 0x80000003u, 0x80000003u, 0x80000003u };
            slots[k]   = make_slot(params.camX + 5.0f,  params.camY, params.camZ, 200.0f, 4, d4, f_an1, 0); got_m[k]   = 0x02; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k]   = make_slot(params.camX + 20.0f, params.camY, params.camZ, 200.0f, 4, d4, f_an3, 0); got_m[k]   = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k]   = make_slot(params.camX + 20.0f, params.camY, params.camZ, 200.0f, 4, d4, f_an3, 0); got_m[k]   = 0x04; clear_bit(bits_buf, (uint64_t)k); k++;
            /* Culled animated cross-fade out of last LOD (lodCount = 4, 0x80000001 & 0x80000003) */
            slots[k]   = make_slot(params.camX + 250.0f, params.camY, params.camZ, 200.0f, 4, d4, f_an1, 0); got_m[k]   = 0x08; clear_bit(bits_buf, (uint64_t)k); k++;
            slots[k]   = make_slot(params.camX + 250.0f, params.camY, params.camZ, 200.0f, 4, d4, f_an3, 0); got_m[k]   = 0x08; clear_bit(bits_buf, (uint64_t)k); k++;
            /* Interleave a fast-path LODFadeMode.None slot RIGHT AFTER slow calls to verify ymm5/xmm4/r8/r10 reload! */
            slots[k]   = make_slot(params.camX + 18.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0); got_m[k]   = 0x01; clear_bit(bits_buf, (uint64_t)k); k++;
            /* Interleave a forced 0x80 slot (bit remains 1) */
            slots[k]   = make_slot(params.camX + 18.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0); got_m[k]   = 0x80; k++;
        }

        memcpy(ref_m, got_m, sizeof got_m);
        memcpy(ref_f, got_f, sizeof got_f);
        struct LodManager mgr = { .slots = slots, .maxLod = 0 };
        ctrl->passCounter = 20;

        /* Run 6 consecutive frames to step animated cross-fades from start -> mid -> finish, plus fade_param = 0 */
        const float fparams[6] = { 0.35f, 0.35f, 0.35f, 0.35f, 0.0f, -0.1f };
        for (int step = 0; step < 6; step++) {
            g_mask_calls = g_sqrt_calls = 0;
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, fparams[step], max_lod_bit_of(0) };
            run_lod_v2(cave, &args, regs);
            oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.0f, fparams[step], max_lod_bit_of(0), (uint32_t)(21 + step), ctrl);
            char tag[64];
            snprintf(tag, sizeof tag, "%s/fades_step=%d", vname, step);
            failed |= check_regs(tag, regs, &args);
            failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
            if (g_mask_calls != 18) {
                fprintf(stderr, "FAIL [%s]: expected 18 mask_slot calls (9x2), got %llu\n",
                        tag, (unsigned long long)g_mask_calls);
                failed = 1;
            }
            if (g_sqrt_calls != 0) {
                fprintf(stderr, "FAIL [%s]: unexpected sqrt_slot calls=%llu\n", tag, (unsigned long long)g_sqrt_calls);
                failed = 1;
            }
        }
    }

    /* --- Test 6: Negative dist2 (sqrt_slot) & NaN inputs (x/y/z/maxDist/distances[i]) --- */
    {
        enum { N = 64 };
        struct LodSlot slots[N];
        uint8_t got_m[N], ref_m[N];
        float got_f[N], ref_f[N];
        float qnan = u2f(0x7FC00000u);

        /* 6A: Negative dist2 via negative scale2 = -1.0f */
        memset(slots, 0, sizeof slots);
        memset(got_m, 0x80, sizeof got_m);
        memset(got_f, 0, sizeof got_f);
        memset(bits_buf, 0xFF, (N + 7) / 8);
        slots[5]  = make_slot(params.camX + 3.0f, params.camY + 4.0f, params.camZ, 200.0f, 4, d4, f0, 0); got_m[5]  = 0x01; clear_bit(bits_buf, 5);
        slots[35] = make_slot(params.camX + 5.0f, params.camY, params.camZ + 12.0f, 200.0f, 4, d4, f0, 0); got_m[35] = 0x01; clear_bit(bits_buf, 35);
        /* Slot with dist2 == 0.0f * -1.0f == -0.0f (NOT strictly < 0 -> must NOT call sqrt_slot!) */
        slots[40] = make_slot(params.camX, params.camY, params.camZ, 200.0f, 4, d4, f0, 0); got_m[40] = 0x01; clear_bit(bits_buf, 40);
        memcpy(ref_m, got_m, sizeof got_m);
        memcpy(ref_f, got_f, sizeof got_f);

        struct LodManager mgr = { .slots = slots, .maxLod = 0 };
        ctrl->passCounter = 30;
        g_mask_calls = g_sqrt_calls = 0;
        struct RunArgs args = { &mgr, &params, got_m, got_f, N, -1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v2(cave, &args, regs);
        oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, -1.0f, 0.1f, max_lod_bit_of(0), 31, ctrl);
        char tag[64];
        snprintf(tag, sizeof tag, "%s/neg_dist2", vname);
        failed |= check_regs(tag, regs, &args);
        failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
        if (g_sqrt_calls != 2 || g_mask_calls != 2) {
            fprintf(stderr, "FAIL [%s]: expected sqrt=2 mask=2, got sqrt=%llu mask=%llu\n",
                    tag, (unsigned long long)g_sqrt_calls, (unsigned long long)g_mask_calls);
            failed = 1;
        }

        /* 6B: NaN in slot.x, slot.y, slot.z, maxDist (maxLod<lodCount & maxLod>=lodCount), distances[i] */
        memset(slots, 0, sizeof slots);
        memset(got_m, 0x80, sizeof got_m);
        memset(got_f, 0, sizeof got_f);
        memset(bits_buf, 0xFF, (N + 7) / 8);
        float d_nan[4] = { 10.0f, qnan, 80.0f, 200.0f };
        slots[2]  = make_slot(qnan, params.camY, params.camZ, 200.0f, 4, d4, f0, 0); got_m[2]  = 0x01; clear_bit(bits_buf, 2);
        slots[3]  = make_slot(params.camX, qnan, params.camZ, 200.0f, 4, d4, f0, 0); got_m[3]  = 0x01; clear_bit(bits_buf, 3);
        slots[4]  = make_slot(params.camX, params.camY, qnan, 200.0f, 4, d4, f0, 0); got_m[4]  = 0x01; clear_bit(bits_buf, 4);
        slots[33] = make_slot(params.camX + 20.0f, params.camY, params.camZ, qnan, 4, d4, f0, 0); got_m[33] = 0x01; clear_bit(bits_buf, 33);
        slots[34] = make_slot(params.camX + 20.0f, params.camY, params.camZ, qnan, 0, d4, f0, 0); got_m[34] = 0x01; clear_bit(bits_buf, 34); /* maxLod>=lodCount -> culled fast! */
        slots[36] = make_slot(params.camX + 20.0f, params.camY, params.camZ, 200.0f, 4, d_nan, f0, 0); got_m[36] = 0x01; clear_bit(bits_buf, 36);
        /* Follow-up normal fast-path slot in same chunk */
        slots[45] = make_slot(params.camX + 50.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0); got_m[45] = 0x01; clear_bit(bits_buf, 45);
        memcpy(ref_m, got_m, sizeof got_m);
        memcpy(ref_f, got_f, sizeof got_f);

        ctrl->passCounter = 40;
        g_mask_calls = g_sqrt_calls = 0;
        struct RunArgs args2 = { &mgr, &params, got_m, got_f, N, 1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v2(cave, &args2, regs);
        oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.0f, 0.1f, max_lod_bit_of(0), 41, ctrl);
        snprintf(tag, sizeof tag, "%s/nan_inputs", vname);
        failed |= check_regs(tag, regs, &args2);
        failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
        if (g_sqrt_calls != 0 || g_mask_calls != 5) {
            fprintf(stderr, "FAIL [%s]: expected sqrt=0 mask=5, got sqrt=%llu mask=%llu\n",
                    tag, (unsigned long long)g_sqrt_calls, (unsigned long long)g_mask_calls);
            failed = 1;
        }
    }

    /* --- Test 7: Hardware PAGE_NOACCESS proof that skipped forced 0x80 chunks NEVER read slots[] --- */
    {
        /* Allocate 3 pages (12288 bytes >= 118 slots); protect middle page [4096..8191] as PAGE_NOACCESS.
         * Slots whose bytes fall entirely or partly in [4096..8191] are indices 39..78.
         * Mark chunk [32..95] all-0x80 AND forced-bit=1 so any read into [4096..8191] immediately faults! */
        uint8_t *slot_mem = (uint8_t *)VirtualAlloc(NULL, 3 * 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (!slot_mem) { fprintf(stderr, "VirtualAlloc(guard) failed\n"); free(bits_buf); return 1; }
        enum { N = 112 };
        struct LodSlot *slots = (struct LodSlot *)slot_mem;
        uint8_t got_m[N], ref_m[N];
        float got_f[N], ref_f[N];
        memset(got_m, 0x80, sizeof got_m);
        memset(got_f, 0, sizeof got_f);
        memset(bits_buf, 0xFF, (N + 7) / 8);
        /* Populate accessible prefix [1..31] and suffix [96..111] with active slots */
        for (int i = 1; i < 32; i++) {
            slots[i] = make_slot(params.camX + (float)(i * 3), params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            got_m[i] = 0x01;
            clear_bit(bits_buf, (uint64_t)i);
        }
        for (int i = 96; i < N; i++) {
            slots[i] = make_slot(params.camX + (float)((i - 90) * 5), params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
            got_m[i] = 0x02;
            clear_bit(bits_buf, (uint64_t)i);
        }
        DWORD oldp;
        if (!VirtualProtect(slot_mem + 4096, 4096, PAGE_NOACCESS, &oldp)) {
            fprintf(stderr, "VirtualProtect(PAGE_NOACCESS) failed\n");
            VirtualFree(slot_mem, 0, MEM_RELEASE);
            free(bits_buf);
            return 1;
        }
        memcpy(ref_m, got_m, sizeof got_m);
        memcpy(ref_f, got_f, sizeof got_f);
        struct LodManager mgr = { .slots = slots, .maxLod = 0 };
        ctrl->passCounter = 50; /* block 0 NOT refreshed */
        g_mask_calls = g_sqrt_calls = 0;
        struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.1f, max_lod_bit_of(0) };
        run_lod_v2(cave, &args, regs);
        oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.0f, 0.1f, max_lod_bit_of(0), 51, ctrl);
        char tag[64];
        snprintf(tag, sizeof tag, "%s/guard_page_0x80", vname);
        failed |= check_regs(tag, regs, &args);
        failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
        if (g_mask_calls != 0 || g_sqrt_calls != 0) {
            fprintf(stderr, "FAIL [%s]: unexpected slow calls mask=%llu sqrt=%llu\n",
                    tag, (unsigned long long)g_mask_calls, (unsigned long long)g_sqrt_calls);
            failed = 1;
        }
        VirtualFree(slot_mem, 0, MEM_RELEASE);
    }

    /* --- Test 8: Randomized 2048-slot multi-pass oracle stress test (mixed forced & unforced 0x80) --- */
    {
        enum { N = 2048 };
        struct LodSlot *slots = (struct LodSlot *)calloc(N, sizeof *slots);
        uint8_t *got_m = (uint8_t *)malloc(N);
        uint8_t *ref_m = (uint8_t *)malloc(N);
        float *got_f = (float *)calloc(N, sizeof(float));
        float *ref_f = (float *)calloc(N, sizeof(float));
        uint32_t rng = 0x13579BDFu;
        #define NEXT_U32() (rng ^= rng << 13, rng ^= rng >> 17, rng ^= rng << 5, rng)

        memset(bits_buf, 0, (N + 7) / 8);
        for (int i = 1; i < N; i++) {
            uint32_t r = NEXT_U32();
            /* Integer coordinates & half-integer distances avoid 1-ULP sqrt boundary ambiguity */
            float dx = (float)((int)(r % 401) - 200);
            float dy = (float)((int)((NEXT_U32()) % 401) - 200);
            float dz = (float)((int)((NEXT_U32()) % 401) - 200);
            uint32_t lc = NEXT_U32() % 9; /* 0..8 */
            float dd[8];
            uint32_t fi[8];
            float acc = 8.5f;
            for (uint32_t j = 0; j < 8; j++) {
                acc += 12.0f + (float)(NEXT_U32() % 45);
                dd[j] = acc;
                uint32_t mode = NEXT_U32() % 16;
                if (mode < 11) fi[j] = 0;                 /* None (fast path) */
                else if (mode == 11) fi[j] = f2u(5.0f);   /* Percentage */
                else if (mode == 12) fi[j] = 0x80000000u; /* SpeedTree */
                else if (mode == 13) fi[j] = 0x80000001u; /* Animated */
                else if (mode == 14) fi[j] = 0x80000003u; /* Animated bidir */
                else fi[j] = f2u(-2.0f);                  /* Non-zero negative -> treated as None by Unity */
            }
            float max_d = (NEXT_U32() % 20 == 0) ? -1.0f : acc + 5.0f;
            uint8_t force = (NEXT_U32() % 8 == 0) ? (uint8_t)(1u << (NEXT_U32() % 8)) : 0;
            slots[i] = make_slot(params.camX + dx, params.camY + dy, params.camZ + dz, max_d, lc, dd, fi, force);
            got_m[i] = (NEXT_U32() % 3 == 0) ? 0x80 : (uint8_t)(1u << (NEXT_U32() % 5));
            if ((NEXT_U32() & 1u) != 0) set_bit(bits_buf, (uint64_t)i);
            got_f[i] = (float)(NEXT_U32() % 10) * 0.1f;
        }
        #undef NEXT_U32

        memcpy(ref_m, got_m, N);
        memcpy(ref_f, got_f, N * sizeof(float));
        ctrl->passCounter = 253;
        for (int pass = 0; pass < 4; pass++) {
            uint32_t ml = (uint32_t)(pass % 3);
            uint8_t mlb = max_lod_bit_of(ml);
            struct LodManager mgr = { .slots = slots, .maxLod = ml };
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.25f, mlb };
            run_lod_v2(cave, &args, regs);
            oracle_run_perspective(&mgr, &params, ref_m, ref_f, N, 1.0f, 0.25f, mlb, (uint32_t)(254 + pass), ctrl);
            char tag[64];
            snprintf(tag, sizeof tag, "%s/fuzz_pass=%d", vname, pass);
            failed |= check_regs(tag, regs, &args);
            failed |= compare_outputs(tag, got_m, got_f, ref_m, ref_f, N);
        }
        free(slots); free(got_m); free(ref_m); free(got_f); free(ref_f);
    }

    /* --- Test 9: Out-of-band bitset correctness & safety invariants (H1 + M2 + F6) --- */
    {
        enum { N = 96 };
        const float d8[8] = { 5.0f, 10.0f, 20.0f, 40.0f, 60.0f, 80.0f, 120.0f, 200.0f };
        const uint32_t f8z[8] = { 0, 0, 0, 0, 0, 0, 0, 0 };
        const uint32_t f7anim[7] = { 0, 0, 0, 0, 0, 0, 0x80000001u };
        struct LodSlot slots[N];
        uint8_t got_m[N];
        float got_f[N];

        /* 9A+9B+9C+9D: Unforced lodCount==8 (0x80, bit=0), unforced lodCount==7 anim crossfade (0x80, bit=0),
         * swap-removed (0x01, bit=1), and forced (0x80, bit=1) in BOTH scalar prefix and vector chunk! */
        memset(slots, 0, sizeof slots);
        memset(got_m, 0x80, sizeof got_m);
        memset(got_f, 0, sizeof got_f);
        memset(bits_buf, 0xFF, (N + 7) / 8); /* surround everything with forced bits = 1 */
        for (int i = 1; i < N; i++) {
            slots[i] = make_slot(params.camX + 15.0f, params.camY, params.camZ, 200.0f, 4, d4, f0, 0);
        }

        /* 9A: Unforced lodCount==8 with masks[i]==0x80 (LOD7) and bit[i]==0 -> MUST evaluate to LOD0 (0x01)! */
        slots[5]  = make_slot(params.camX + 2.0f, params.camY, params.camZ, 200.0f, 8, d8, f8z, 0); clear_bit(bits_buf, 5);
        slots[37] = make_slot(params.camX + 2.0f, params.camY, params.camZ, 200.0f, 8, d8, f8z, 0); clear_bit(bits_buf, 37);

        /* 9B: Unforced lodCount==7 animated crossfade with masks[i]==0x80 (1<<7) and bit[i]==0 -> MUST call slow mask (0x80 -> 0xC0)! */
        slots[7]  = make_slot(params.camX + 100.0f, params.camY, params.camZ, 200.0f, 7, d8, f7anim, 0); clear_bit(bits_buf, 7);
        slots[41] = make_slot(params.camX + 100.0f, params.camY, params.camZ, 200.0f, 7, d8, f7anim, 0); clear_bit(bits_buf, 41);

        /* 9C: Swap-removed slot with bit[i]==1 and masks[i]==0x01 (!= 0x80) -> MUST evaluate immediately to LOD1 (0x02)! */
        got_m[9]  = 0x01; /* bit[9] == 1 */
        got_m[45] = 0x01; /* bit[45] == 1 */

        /* 9D: Forced slots at 11 (scalar) and 47 (vector): masks==0x80, bit==1, forceLodMask==0 ->
         * MUST be skipped on passes 1..255 and refreshed on pass 256! */
        struct LodManager mgr = { .slots = slots, .maxLod = 0 };
        ctrl->bitCapacity = BITS_CAP;
        ctrl->bitsPtr = bits_buf;
        ctrl->passCounter = 0;

        for (int pass = 1; pass <= 255; pass++) {
            g_mask_calls = g_sqrt_calls = 0;
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.25f, max_lod_bit_of(0) };
            run_lod_v2(cave, &args, regs);
            if (pass == 1) {
                failed |= check_regs("test9/pass1", regs, &args);
                if (got_m[5] != 0x01 || got_m[37] != 0x01) {
                    fprintf(stderr, "FAIL [%s/9A_lod8_unforced]: m[5]=%#x m[37]=%#x want 0x01\n", vname, got_m[5], got_m[37]);
                    failed = 1;
                }
                if (got_m[7] != 0xC0 || got_m[41] != 0xC0 || g_mask_calls != 2) {
                    fprintf(stderr, "FAIL [%s/9B_lod7_anim_unforced]: m[7]=%#x m[41]=%#x mask_calls=%llu want 0xC0/2\n",
                            vname, got_m[7], got_m[41], (unsigned long long)g_mask_calls);
                    failed = 1;
                }
                if (got_m[9] != 0x02 || got_m[45] != 0x02) {
                    fprintf(stderr, "FAIL [%s/9C_swap_removed]: m[9]=%#x m[45]=%#x want 0x02\n", vname, got_m[9], got_m[45]);
                    failed = 1;
                }
            }
            if (got_m[11] != 0x80 || got_m[47] != 0x80 || got_m[32] != 0x80) {
                fprintf(stderr, "FAIL [%s/9D_forced_skip pass=%d]: m[11]=%#x m[32]=%#x m[47]=%#x want 0x80\n",
                        vname, pass, got_m[11], got_m[32], got_m[47]);
                failed = 1;
                break;
            }
        }
        /* Pass 256 (low byte == 0): block 0 refreshes -> forced slots 11, 32, 47 now evaluate to LOD1 (0x02)! */
        {
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.25f, max_lod_bit_of(0) };
            run_lod_v2(cave, &args, regs);
            if (ctrl->passCounter != 256 || got_m[11] != 0x02 || got_m[32] != 0x02 || got_m[47] != 0x02) {
                fprintf(stderr, "FAIL [%s/9D_forced_refresh256]: ctr=%u m[11]=%#x m[32]=%#x m[47]=%#x want 256/0x02\n",
                        vname, ctrl->passCounter, got_m[11], got_m[32], got_m[47]);
                failed = 1;
            }
        }

        /* 9E: bitCapacity == 0 with non-null all-1s bitsPtr -> MUST NOT CRASH, evaluates ALL 0x80 slots! */
        memset(got_m, 0x80, sizeof got_m);
        memset(bits_buf, 0xFF, (N + 7) / 8);
        ctrl->bitCapacity = 0;
        ctrl->bitsPtr = bits_buf;
        ctrl->passCounter = 10;
        {
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.25f, max_lod_bit_of(0) };
            run_lod_v2(cave, &args, regs);
            failed |= check_regs("test9/cap0", regs, &args);
            if (got_m[11] != 0x02 || got_m[32] != 0x02 || got_m[47] != 0x02 || got_m[63] != 0x02) {
                fprintf(stderr, "FAIL [%s/9E_cap0]: m[11]=%#x m[32]=%#x m[47]=%#x m[63]=%#x want 0x02\n",
                        vname, got_m[11], got_m[32], got_m[47], got_m[63]);
                failed = 1;
            }
        }

        /* 9F: bitsPtr == NULL with non-zero bitCapacity -> MUST NOT CRASH, evaluates ALL 0x80 slots! */
        memset(got_m, 0x80, sizeof got_m);
        ctrl->bitCapacity = BITS_CAP;
        ctrl->bitsPtr = NULL;
        ctrl->passCounter = 10;
        {
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.25f, max_lod_bit_of(0) };
            run_lod_v2(cave, &args, regs);
            failed |= check_regs("test9/null_ptr", regs, &args);
            if (got_m[11] != 0x02 || got_m[32] != 0x02 || got_m[47] != 0x02 || got_m[63] != 0x02) {
                fprintf(stderr, "FAIL [%s/9F_null_ptr]: m[11]=%#x m[32]=%#x m[47]=%#x m[63]=%#x want 0x02\n",
                        vname, got_m[11], got_m[32], got_m[47], got_m[63]);
                failed = 1;
            }
        }

        /* 9G: Hardware PAGE_NOACCESS guard proving bitCapacity < count NEVER reads OOB past bitsPtr[bitCapacity/8]! */
        {
            uint8_t *guard_mem = (uint8_t *)VirtualAlloc(NULL, 2 * 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (!guard_mem) { fprintf(stderr, "VirtualAlloc(bits guard) failed\n"); free(bits_buf); return 1; }
            DWORD oldp;
            VirtualProtect(guard_mem + 4096, 4096, PAGE_NOACCESS, &oldp);
            uint8_t *tail_bits = guard_mem + 4096 - 4; /* exact 4 bytes = 32 bits right before PAGE_NOACCESS */
            memset(tail_bits, 0xFF, 4);
            memset(got_m, 0x80, sizeof got_m);
            ctrl->bitCapacity = 32;
            ctrl->bitsPtr = tail_bits;
            ctrl->passCounter = 10;
            struct RunArgs args = { &mgr, &params, got_m, got_f, N, 1.0f, 0.25f, max_lod_bit_of(0) };
            run_lod_v2(cave, &args, regs);
            failed |= check_regs("test9/guard_bits_oob", regs, &args);
            /* [1..31] skipped (0x80), [32..95] evaluated (0x02, or 0x01/0xC0 for special slots) with zero OOB fault! */
            if (got_m[11] != 0x80 || got_m[31] != 0x80 || got_m[32] != 0x02 || got_m[63] != 0x02 || got_m[95] != 0x02) {
                fprintf(stderr, "FAIL [%s/9G_guard_bits]: m[11]=%#x m[31]=%#x m[32]=%#x m[63]=%#x m[95]=%#x\n",
                        vname, got_m[11], got_m[31], got_m[32], got_m[63], got_m[95]);
                failed = 1;
            }
            VirtualFree(guard_mem, 0, MEM_RELEASE);
        }

        ctrl->bitCapacity = BITS_CAP;
        ctrl->bitsPtr = bits_buf;
    }

    free(bits_buf);
    return failed;
}

int main(void)
{
    int failed = 0;
    static struct BitsetControl ctrl_avx2 = {0}, ctrl_sse2 = {0};

    void *cave_sse2 = alloc_cave(routine_sse2, sizeof routine_sse2,
                                 SSE2_BACK_SLOT, SSE2_MASK_SLOT, SSE2_SQRT_SLOT, SSE2_CELL_SLOT,
                                 &ctrl_sse2);
    failed |= run_suite("SSE2", cave_sse2, &ctrl_sse2);
    VirtualFree(cave_sse2, 0, MEM_RELEASE);

    if (__builtin_cpu_supports("avx2")) {
        void *cave_avx2 = alloc_cave(routine_avx2, sizeof routine_avx2,
                                     AVX2_BACK_SLOT, AVX2_MASK_SLOT, AVX2_SQRT_SLOT, AVX2_CELL_SLOT,
                                     &ctrl_avx2);
        failed |= run_suite("AVX2", cave_avx2, &ctrl_avx2);
        VirtualFree(cave_avx2, 0, MEM_RELEASE);
    } else {
        fprintf(stderr, "FAIL: CPU lacks AVX2; expected AVX2 verification on this host\n");
        failed = 1;
    }

    if (!failed)
        printf("OK: lod_loop_v2 passed full bit-exact oracle suite for BOTH AVX2 (%zuB) and SSE2 (%zuB) "
               "(counts, 32+ forced runs, bit offsets 0..31, 1/256 refresh boundaries, out-of-band bitset lod8/lod7/swap/null/cap0/OOB-guard, "
               "forced/culled/None 0-call fast path, all fade modes, neg dist2, NaN, stack alignment, canary, and callee-saved ABI regs)\n",
               sizeof routine_avx2, sizeof routine_sse2);
    return failed;
}
EOF

gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/harness.S" -lm
"$t/run"
