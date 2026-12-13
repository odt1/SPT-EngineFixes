#!/usr/bin/env bash
# Verification harness for UnityMipStreamingPatch Wave B2:
#   - Site A: Unity.MipUpdateRenderers (tools/asm/unity_mip_update.s @ RVA 0x66BA3F -> 0x66BC60 + Native/mipupdate.c)
#   - Site B: Unity.MipSkipDeadGlobalMatrix (RVA 0x66AFE7 -> 0x66B070, 8B inline jump)
# usage: unity_mip_update_check.sh [path to UnityPlayer.dll]
set -euo pipefail

if [[ -d "/c/msys64/ucrt64/bin" ]]; then
    export PATH="/c/msys64/ucrt64/bin:$PATH"
fi

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_mip_update.s" -o "$TMPDIR_WORK/mu.o"
relocs=$(objdump -r "$TMPDIR_WORK/mu.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: unity_mip_update.s produced relocations"; objdump -r "$TMPDIR_WORK/mu.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/mu.o" "$TMPDIR_WORK/mu.bin"
nm -n "$TMPDIR_WORK/mu.o" > "$TMPDIR_WORK/mu.syms"
objdump -d -M intel "$TMPDIR_WORK/mu.o" > "$TMPDIR_WORK/mu.dis"

# Compile Native/mipupdate.c object + standalone UCRT DLL check
gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    -c "$DIR/../../Native/mipupdate.c" -o "$TMPDIR_WORK/mipupdate.o"
undefs=$(nm -u "$TMPDIR_WORK/mipupdate.o" | wc -l)
test "$undefs" -eq 0 || { echo "FAIL: Native/mipupdate.c has undefined external symbols:"; nm -u "$TMPDIR_WORK/mipupdate.o"; exit 1; }
objdump -d -M intel "$TMPDIR_WORK/mipupdate.o" > "$TMPDIR_WORK/mipupdate.dis"

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    -shared -Wl,--kill-at -static-libgcc \
    -o "$TMPDIR_WORK/mipupdate_test.dll" "$DIR/../../Native/mipupdate.c"
if objdump -p "$TMPDIR_WORK/mipupdate_test.dll" | grep -qi 'msvcrt\.dll'; then
    echo "FAIL: mipupdate.c unexpectedly links msvcrt.dll!" >&2
    exit 1
fi

"$PY" - "$DIR/../../Client/NativePatches/UnityMipStreamingPatch.cs" "$DLL" "$TMPDIR_WORK/mu.bin" "$TMPDIR_WORK/mu.syms" "$TMPDIR_WORK/mu.dis" "$TMPDIR_WORK/mipupdate.dis" "$TMPDIR_WORK/fn_upd.bin" "$TMPDIR_WORK/fn_ext.bin" "$TMPDIR_WORK/bytes.h" <<'PY'
import re, struct, sys

cs_path, dll_path, bin_path, syms_path, dis_path, c_dis_path, fn_upd_out, fn_ext_out, out_h = sys.argv[1:]

# 1. Verify UnityMipStreamingPatch.cs has consistent line endings
cs_raw = open(cs_path, "rb").read()
crlf = cs_raw.count(b"\r\n")
bare_lf = cs_raw.count(b"\n") - crlf
assert (crlf == 0 and bare_lf > 0) or (crlf > 0 and bare_lf == 0), f"mixed line endings (CRLF={crlf}, LF={bare_lf})"
src = cs_raw.decode("utf-8")

def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name}"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+(?:long|int)\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f"missing const {name}"
    return int(m.group(1), 16)

# 2. Verify symbols & baseline ISA of unity_mip_update.s
syms = {}
for line in open(syms_path, encoding="utf-8"):
    p = line.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

t_start = syms["mip_update_trampoline"]
t_end = syms["mip_update_end"]
ub_slot = syms["unity_base_slot"] - t_start
fn_slot = syms["fn_slot"] - t_start
ex_slot = syms["exit_slot"] - t_start
s_start = syms["mip_skip_dead_matrix"]
s_end = syms["mip_skip_dead_matrix_end"]

assert t_start == 0
assert ub_slot % 8 == 0 and fn_slot % 8 == 0 and ex_slot % 8 == 0
assert s_end - s_start == 8

raw = open(bin_path, "rb").read()
assert all(b == 0x90 for b in raw[s_end:]), f"unexpected non-NOP trailing padding: {raw[s_end:].hex(' ')}"
tramp_asm = raw[t_start:t_end]
skip_asm = raw[s_start:s_end]

# Audit trampoline & mipupdate.c pure SSE2 / baseline x86-64 ISA
for label, path, max_addr in [("trampoline", dis_path, ub_slot), ("mipupdate.c", c_dis_path, None)]:
    cnt = 0
    for ln in open(path, encoding="utf-8"):
        m = re.match(r'^\s*([0-9a-f]+):\s+((?:[0-9a-f]{2} )+)\s*(\S+)(?:\s+(.*))?$', ln)
        if not m:
            continue
        addr = int(m.group(1), 16)
        if max_addr is not None and addr >= max_addr:
            continue
        hb = m.group(2).strip().split()
        mn = m.group(3)
        cnt += 1
        assert not mn.startswith("v"), f"{label} contains VEX/AVX mnemonic at {hex(addr)}: {mn}"
        assert hb[0] not in ("c4", "c5", "62"), f"{label} contains VEX/EVEX prefix at {hex(addr)}: {hb}"
        hj = " ".join(hb)
        assert "0f 38" not in hj and "0f 3a" not in hj, f"{label} contains SSSE3/SSE4 opcode at {hex(addr)}: {hj}"
    assert cnt >= 10, f"too few instructions audited in {label}: {cnt}"

# 3. Verify constants & byte arrays in UnityMipStreamingPatch.cs
assert extract_const("UpdateRenderersRva") == 0x66BA3F
assert extract_const("UpdateRenderersExitRva") == 0x66BC60
assert extract_const("UpdateUnityBaseSlot") == ub_slot
assert extract_const("UpdateFnSlot") == fn_slot
assert extract_const("UpdateExitSlot") == ex_slot
assert extract_const("SkipDeadMatrixRva") == 0x66AFE7

cs_upd_orig = extract_array("UpdateRenderersOriginal")
cs_upd_rout = extract_array("UpdateRenderersRoutine")
cs_skip_orig = extract_array("SkipDeadMatrixOriginal")
cs_skip_repl = extract_array("SkipDeadMatrixReplacement")

assert len(cs_upd_orig) == 20
assert len(cs_skip_orig) == 8
assert cs_upd_rout == tramp_asm, f"UpdateRenderersRoutine mismatch (cs={len(cs_upd_rout)}B, asm={len(tramp_asm)}B)"
assert cs_skip_repl == skip_asm, f"SkipDeadMatrixReplacement mismatch: cs={cs_skip_repl.hex(' ')} asm={skip_asm.hex(' ')}"

# 4. Verify live UnityPlayer.dll bytes and dump functions for CFG safety audit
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

assert read_rva(0x66BA3F, 20) == cs_upd_orig, "RVA 0x66BA3F mismatch vs UnityPlayer.dll"
# 0x66BC60: lea rcx, [r13+0x30]; call 0x358330 (WriteUnlock)
exit_landing = bytes([0x49, 0x8D, 0x4D, 0x30, 0xE8, 0xC7, 0xC6, 0xCE, 0xFF])
assert read_rva(0x66BC60, len(exit_landing)) == exit_landing, "RVA 0x66BC60 WriteUnlock landing mismatch"

assert read_rva(0x66AFE7, 8) == cs_skip_orig, "RVA 0x66AFE7 mismatch vs UnityPlayer.dll"
# 0x66B070: mov rcx, [r15+0x38]; lea rax, [r15+0x38]
skip_landing = bytes([0x49, 0x8B, 0x4F, 0x38, 0x49, 0x8D, 0x47, 0x38])
assert read_rva(0x66B070, len(skip_landing)) == skip_landing, "RVA 0x66B070 landing mismatch"

open(fn_upd_out, "wb").write(read_rva(0x66B8F0, 0x66BD10 - 0x66B8F0))
open(fn_ext_out, "wb").write(read_rva(0x66AE70, 0x66B3BB - 0x66AE70))

with open(out_h, "w", encoding="utf-8") as f:
    f.write(f"#define CAVE_LEN {len(tramp_asm)}\n")
    f.write(f"#define UNITY_BASE_SLOT 0x{ub_slot:X}\n")
    f.write(f"#define FN_SLOT 0x{fn_slot:X}\n")
    f.write(f"#define EXIT_SLOT 0x{ex_slot:X}\n")
    f.write("static const unsigned char CAVE_BYTES[] = {" + ",".join(f"0x{b:02X}" for b in tramp_asm) + "};\n")

print(f"bytes OK: MipUpdateRenderers (20B @ 0x66BA3F, {len(tramp_asm)}B trampoline -> 0x66BC60) & "
      f"MipSkipDeadGlobalMatrix (8B @ 0x66AFE7 -> 0x66B070) match UnityPlayer.dll & UnityMipStreamingPatch.cs; pure SSE2 audit OK")
PY

objdump -D -b binary -m i386:x86-64 -M intel --adjust-vma=0x66B8F0 "$TMPDIR_WORK/fn_upd.bin" > "$TMPDIR_WORK/fn_upd.dis"
objdump -D -b binary -m i386:x86-64 -M intel --adjust-vma=0x66AE70 "$TMPDIR_WORK/fn_ext.bin" > "$TMPDIR_WORK/fn_ext.dis"
"$PY" - "$TMPDIR_WORK/fn_upd.dis" "$TMPDIR_WORK/fn_ext.dis" <<'PY'
import re, sys

def parse_dis(path):
    insns = []
    for ln in open(path, encoding="utf-8"):
        m = re.match(r'^\s*([0-9a-f]+):\s+([0-9a-f ]+?)\t(\S+)(?:\s+(.*))?$', ln)
        if m:
            insns.append((int(m.group(1), 16), m.group(3), m.group(4) or ""))
    return insns

# 1. CFG audit: UpdateRenderers (0x66B8F0..0x66BD10)
u_insns = parse_dis(sys.argv[1])
u_addrs = {a for a, _, _ in u_insns}
lo, hi, exit_rva = 0x66BA3F, 0x66BA53, 0x66BC60
assert lo in u_addrs and hi in u_addrs and exit_rva in u_addrs
for a, mn, ops in u_insns:
    if mn.startswith("j") or mn == "call":
        tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
        if tm:
            tgt = int(tm.group(1), 16)
            assert not (lo < tgt < hi), f"UpdateRenderers branch {hex(a)} enters patch interior at {hex(tgt)}"
            if a < lo or a >= exit_rva:
                assert not (lo < tgt < exit_rva), f"UpdateRenderers external branch {hex(a)} enters bypassed loop at {hex(tgt)}"

# 2. CFG audit: ExtractStreamingTexturesSlow (0x66AE70..0x66B3BB)
e_insns = parse_dis(sys.argv[2])
e_addrs = {a for a, _, _ in e_insns}
slo, shi, stgt = 0x66AFE7, 0x66AFEF, 0x66B070
assert slo in e_addrs and shi in e_addrs and stgt in e_addrs
# Note: 0x66B18F..0x66B197 is the cold Transform-found stub reached EXCLUSIVELY from 0x66B018 inside the dead block.
helper_callers = []
for a, mn, ops in e_insns:
    if mn.startswith("j") or mn == "call":
        tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
        if tm:
            tgt = int(tm.group(1), 16)
            assert not (slo < tgt < shi), f"ExtractSlow branch {hex(a)} enters 8B patch interior at {hex(tgt)}"
            if tgt == 0x66B18F:
                helper_callers.append(a)
            if (a < slo or a >= stgt) and not (0x66B18F <= a <= 0x66B197):
                assert not (slo < tgt < stgt), f"ExtractSlow external branch {hex(a)} enters dead block at {hex(tgt)}"
assert helper_callers == [0x66B018], f"expected 0x66B18F reached only from 0x66B018, saw {[hex(x) for x in helper_callers]}"

print("cfg-safety OK [UpdateRenderers 0x66BA3F..0x66BC60 & ExtractStreamingTexturesSlow 0x66AFE7..0x66B070]: 0 external entries")
PY

cat > "$TMPDIR_WORK/harness.s" <<'EOF'
    .intel_syntax noprefix
    .text
    .globl run_mip_update_asm
    .globl update_exit_stub

# int run_mip_update_asm(void *cave /*rcx*/, void *mgr /*rdx*/, void *data /*r8*/,
#                        int64_t startIdx /*r9*/, int64_t endIdx /*[rsp+0x28]*/,
#                        uint8_t *dirtyBuf /*[rsp+0x30]*/)
# Simulates UnityPlayer!TextureStreamingManager::UpdateRenderers at RVA 0x66BA3F:
#   rsp % 16 == 0, r13 = mgr, r14 = data, rsi = startIdx, r15 = endIdx, rax = dirtyBuf
#   Seeds Unity stack frame canary at [rsp+0x40..0x14F] (including [rsp+0x40]/[0x48]/[0x60]/[0xC0..0xEF]/[0x140]),
#   all non-volatile GPRs & xmm6..xmm15, and poisons volatile regs.
run_mip_update_asm:
    mov  r10, qword ptr [rsp + 0x28]    # endIdx
    mov  r11, qword ptr [rsp + 0x30]    # dirtyBuf
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    # 8 pushes (64B) + ret (8B) => rsp % 16 == 8; sub 0x228 => rsp % 16 == 0!
    sub  rsp, 0x228
    movdqu [rsp + 0x160], xmm6
    movdqu [rsp + 0x170], xmm7
    movdqu [rsp + 0x180], xmm8
    movdqu [rsp + 0x190], xmm9
    movdqu [rsp + 0x1A0], xmm10
    movdqu [rsp + 0x1B0], xmm11
    movdqu [rsp + 0x1C0], xmm12
    movdqu [rsp + 0x1D0], xmm13
    movdqu [rsp + 0x1E0], xmm14
    movdqu [rsp + 0x1F0], xmm15
    mov  qword ptr [rsp + 0x200], rdx   # expected mgr (r13)
    mov  qword ptr [rsp + 0x208], r8    # expected data (r14)
    mov  qword ptr [rsp + 0x210], r9    # expected startIdx (rsi)
    mov  qword ptr [rsp + 0x218], r10   # expected endIdx (r15)
    mov  qword ptr [rsp + 0x220], rsp   # expected rsp

    # Fill Unity frame [rsp+0x00..0x15F] (44 qwords) with canary 0xA5A5A5A5A5A5A5A5
    mov  rax, 0xA5A5A5A5A5A5A5A5
    mov  ebx, 44
    mov  rdi, rsp
.Lfill_can:
    mov  qword ptr [rdi], rax
    add  rdi, 8
    dec  ebx
    jnz  .Lfill_can

    mov  r13, rdx
    mov  r14, r8
    mov  rsi, r9
    mov  r15, r10
    mov  rax, r11                       # dirtyFlagsBuf in rax at 0x66BA3F!
    mov  rbx, 0x1111222233334444
    mov  rbp, 0x2222333344445555
    mov  rdi, 0x3333444455556666
    mov  r12, 0x4444555566667777

    lea  r9, [rip + mu_xmm_sentinels]
    movdqu xmm6,  [r9 + 0x00]
    movdqu xmm7,  [r9 + 0x10]
    movdqu xmm8,  [r9 + 0x20]
    movdqu xmm9,  [r9 + 0x30]
    movdqu xmm10, [r9 + 0x40]
    movdqu xmm11, [r9 + 0x50]
    movdqu xmm12, [r9 + 0x60]
    movdqu xmm13, [r9 + 0x70]
    movdqu xmm14, [r9 + 0x80]
    movdqu xmm15, [r9 + 0x90]

    # Poison volatile regs (keep rax=dirtyBuf and rcx=cave)
    mov  rdx, 0xBAD0C0DE00000002
    mov  r8,  0xBAD0C0DE00000008
    mov  r9,  0xBAD0C0DE00000009
    mov  r10, 0xBAD0C0DE0000000A
    mov  r11, 0xBAD0C0DE0000000B
    pcmpeqd xmm0, xmm0
    pcmpeqd xmm1, xmm1
    pcmpeqd xmm2, xmm2
    pcmpeqd xmm3, xmm3
    pcmpeqd xmm4, xmm4
    pcmpeqd xmm5, xmm5

    jmp  rcx

update_exit_stub:
    xor  eax, eax
    cmp  rsp, qword ptr [rsp + 0x220]
    jne  .Lerr_rsp
    cmp  r13, qword ptr [rsp + 0x200]
    jne  .Lerr_r13
    cmp  r14, qword ptr [rsp + 0x208]
    jne  .Lerr_r14
    cmp  rsi, qword ptr [rsp + 0x210]
    jne  .Lerr_rsi
    cmp  r15, qword ptr [rsp + 0x218]
    jne  .Lerr_r15
    mov  rcx, 0x1111222233334444
    cmp  rbx, rcx
    jne  .Lerr_rbx
    mov  rcx, 0x2222333344445555
    cmp  rbp, rcx
    jne  .Lerr_rbp
    mov  rcx, 0x3333444455556666
    cmp  rdi, rcx
    jne  .Lerr_rdi
    mov  rcx, 0x4444555566667777
    cmp  r12, rcx
    jne  .Lerr_r12

    # Verify 44-qword Unity stack canary [rsp+0x00..0x15F] completely untouched
    mov  rdx, 0xA5A5A5A5A5A5A5A5
    mov  ecx, 44
    mov  r8, rsp
.Lchk_can:
    cmp  qword ptr [r8], rdx
    jne  .Lerr_canary
    add  r8, 8
    dec  ecx
    jnz  .Lchk_can

    lea  r9, [rip + mu_xmm_sentinels]
    movdqa xmm0, xmm6;  movdqu xmm1, [r9 + 0x00]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm
    movdqa xmm0, xmm7;  movdqu xmm1, [r9 + 0x10]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm
    movdqa xmm0, xmm8;  movdqu xmm1, [r9 + 0x20]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm
    movdqa xmm0, xmm9;  movdqu xmm1, [r9 + 0x30]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm
    movdqa xmm0, xmm10; movdqu xmm1, [r9 + 0x40]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm
    movdqa xmm0, xmm11; movdqu xmm1, [r9 + 0x50]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm
    movdqa xmm0, xmm12; movdqu xmm1, [r9 + 0x60]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm
    movdqa xmm0, xmm13; movdqu xmm1, [r9 + 0x70]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm
    movdqa xmm0, xmm14; movdqu xmm1, [r9 + 0x80]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm
    movdqa xmm0, xmm15; movdqu xmm1, [r9 + 0x90]; pcmpeqb xmm0, xmm1; pmovmskb ecx, xmm0; cmp ecx, 0xFFFF; jne .Lerr_xmm
    jmp  .Ldone

.Lerr_rsp:    mov eax, -1;  jmp .Ldone
.Lerr_r13:    mov eax, -2;  jmp .Ldone
.Lerr_r14:    mov eax, -3;  jmp .Ldone
.Lerr_rsi:    mov eax, -4;  jmp .Ldone
.Lerr_r15:    mov eax, -5;  jmp .Ldone
.Lerr_rbx:    mov eax, -6;  jmp .Ldone
.Lerr_rbp:    mov eax, -7;  jmp .Ldone
.Lerr_rdi:    mov eax, -8;  jmp .Ldone
.Lerr_r12:    mov eax, -9;  jmp .Ldone
.Lerr_canary: mov eax, -10; jmp .Ldone
.Lerr_xmm:    mov eax, -11; jmp .Ldone

.Ldone:
    movdqu xmm6,  [rsp + 0x160]
    movdqu xmm7,  [rsp + 0x170]
    movdqu xmm8,  [rsp + 0x180]
    movdqu xmm9,  [rsp + 0x190]
    movdqu xmm10, [rsp + 0x1A0]
    movdqu xmm11, [rsp + 0x1B0]
    movdqu xmm12, [rsp + 0x1C0]
    movdqu xmm13, [rsp + 0x1D0]
    movdqu xmm14, [rsp + 0x1E0]
    movdqu xmm15, [rsp + 0x1F0]
    add  rsp, 0x228
    pop  r15
    pop  r14
    pop  r13
    pop  r12
    pop  rdi
    pop  rsi
    pop  rbp
    pop  rbx
    ret

    .data
    .balign 16
mu_xmm_sentinels:
    .quad 0x0606060606060606, 0x6060606060606060
    .quad 0x0707070707070707, 0x7070707070707070
    .quad 0x0808080808080808, 0x8080808080808080
    .quad 0x0909090909090909, 0x9090909090909090
    .quad 0x0A0A0A0A0A0A0A0A, 0xA0A0A0A0A0A0A0A0
    .quad 0x0B0B0B0B0B0B0B0B, 0xB0B0B0B0B0B0B0B0
    .quad 0x0C0C0C0C0C0C0C0C, 0xC0C0C0C0C0C0C0C0
    .quad 0x0D0D0D0D0D0D0D0D, 0xD0D0D0D0D0D0D0D0
    .quad 0x0E0E0E0E0E0E0E0E, 0xE0E0E0E0E0E0E0E0
    .quad 0x0F0F0F0F0F0F0F0F, 0xF0F0F0F0F0F0F0F0
EOF

cat > "$TMPDIR_WORK/test_mu.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <math.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

extern int run_mip_update_asm(void *cave, void *mgr, void *data,
                              int64_t startIdx, int64_t endIdx, uint8_t *dirtyBuf);
extern void update_exit_stub(void);

typedef void (*UpdateFn)(void *, void *, int64_t, int64_t, uint8_t *, uintptr_t);
extern void EngineFixesUpdateStreamingRenderers(
    void *mgrPtr, void *dataPtr, int64_t startIdx, int64_t endIdx,
    uint8_t *dirtyFlagsBuf, uintptr_t unityBase);

/* Exact UnityPlayer.dll RVAs verified by sparse VirtualAlloc mapping */
#define RVA_TRANSFORM_TYPE_MIN      0x1BE9310ULL
#define RVA_TRANSFORM_TYPE_RANGE    0x1BE9314ULL
#define RVA_STATIC_BATCH_DEFAULT_TF 0x1CF9578ULL
#define RVA_RENDERER_UPDATE_MGR     0x1CF95D8ULL
#define RVA_JOB_QUEUE               0x1CF9850ULL
#define RVA_CALC_GLOBAL_MATRIX      0x004B650ULL
#define RVA_GAMEOBJECT_IS_ACTIVE    0x0375460ULL
#define RVA_RENDERER_GET_WORLD_AABB 0x0466770ULL
#define RVA_UJOB_WAIT_FOR           0x0579570ULL
#define RVA_SQRTF_NEG               0x18343FCULL

typedef struct {
    float worldAABB[6];
    float worldScale;
    int32_t firstTextureInfoIndex;
    uint32_t flags;
} StreamingRenderer;

typedef struct {
    uint32_t classId;
    uint32_t pad;
    void *ptr;
} ComponentPair;

typedef struct {
    void *hierarchy;
    uint32_t index;
    uint32_t pad;
} TransformAccess;

typedef struct {
    uint8_t pad0[0x30];
    ComponentPair *comps;   // +0x30
    uint64_t pad1;          // +0x38
    uint64_t compCount;     // +0x40
    uint8_t pad2[0x56 - 0x48];
    uint8_t isActive;       // +0x56
    uint8_t activeCached;   // +0x57
} FakeGameObject;
_Static_assert(offsetof(FakeGameObject, comps) == 0x30, "GO comps");
_Static_assert(offsetof(FakeGameObject, compCount) == 0x40, "GO compCount");
_Static_assert(offsetof(FakeGameObject, activeCached) == 0x57, "GO activeCached");

typedef struct {
    uint64_t fenceJob;            // +0x00
    uint32_t fenceVersion;        // +0x08
    uint32_t pad0;                // +0x0C
    uint8_t pad1[0x10];           // +0x10..0x1F
    int32_t *parentIndices;       // +0x20
    uint8_t pad2[0x20];           // +0x28..0x47
    uint64_t *changeFlags;        // +0x48
    uint64_t *interest;           // +0x50
    uint8_t pad3[0x10];           // +0x58..0x67
    uint8_t *localTransformTypes; // +0x68
    /* Test-only metadata beyond Unity offsets */
    float (*nodeMatrices)[16];
} FakeHierarchy;
_Static_assert(offsetof(FakeHierarchy, parentIndices) == 0x20, "H parentIndices");
_Static_assert(offsetof(FakeHierarchy, changeFlags) == 0x48, "H changeFlags");
_Static_assert(offsetof(FakeHierarchy, interest) == 0x50, "H interest");
_Static_assert(offsetof(FakeHierarchy, localTransformTypes) == 0x68, "H localTransformTypes");

typedef struct {
    uint8_t pad0[0x38];
    FakeHierarchy *hierarchy;     // +0x38
    uint32_t index;               // +0x40
    uint32_t pad1;                // +0x44
} FakeTransform;
_Static_assert(offsetof(FakeTransform, hierarchy) == 0x38, "TF hierarchy");
_Static_assert(offsetof(FakeTransform, index) == 0x40, "TF index");

typedef struct {
    uint8_t pad0[0x30];
    FakeGameObject *go;           // +0x30
    uint64_t pad1;                // +0x38
    float worldMatrix[16];        // +0x40..0x7F
    float prevMatrix[16];         // +0x80..0xBF
    float worldAABB[6];           // +0xC0..0xD7
    float localAABB[6];           // +0xD8..0xEF
    uint32_t lastMvFrame;         // +0xF0
    uint8_t transformType;        // +0xF4
    uint8_t pad2[3];              // +0xF5..0xF7
    uint16_t sbFirst;             // +0xF8
    uint16_t sbCount;             // +0xFA
    uint8_t pad3[0x128 - 0xFC];
    uint32_t rendererFlags;       // +0x128
    uint8_t pad4[0x190 - 0x12C];
    int32_t staticBatchRoot;      // +0x190
    uint8_t pad5[0x1B4 - 0x194];
    uint8_t enabled;              // +0x1B4
    uint8_t pad6[11];
    /* Test-only fresh AABB written when dirty fallback GetWorldAABB runs */
    float dirtyFreshAABB[6];
} FakeRenderer;
_Static_assert(offsetof(FakeRenderer, go) == 0x30, "R go");
_Static_assert(offsetof(FakeRenderer, worldMatrix) == 0x40, "R worldMatrix");
_Static_assert(offsetof(FakeRenderer, worldAABB) == 0xC0, "R worldAABB");
_Static_assert(offsetof(FakeRenderer, transformType) == 0xF4, "R transformType");
_Static_assert(offsetof(FakeRenderer, sbCount) == 0xFA, "R sbCount");
_Static_assert(offsetof(FakeRenderer, rendererFlags) == 0x128, "R rendererFlags");
_Static_assert(offsetof(FakeRenderer, staticBatchRoot) == 0x190, "R staticBatchRoot");
_Static_assert(offsetof(FakeRenderer, enabled) == 0x1B4, "R enabled");

typedef struct {
    uint8_t pad0[0x168];
    FakeRenderer **renderers;     // +0x168
    uint64_t pad1;                // +0x170
    uint64_t rendererCount;       // +0x178
} FakeManager;
_Static_assert(offsetof(FakeManager, renderers) == 0x168, "Mgr renderers");
_Static_assert(offsetof(FakeManager, rendererCount) == 0x178, "Mgr count");

typedef struct {
    uint8_t pad0[0x28];
    StreamingRenderer *srArr;     // +0x28
    uint64_t pad1;                // +0x30
    uint64_t srCount;             // +0x38
} FakeData;
_Static_assert(offsetof(FakeData, srArr) == 0x28, "Data srArr");
_Static_assert(offsetof(FakeData, srCount) == 0x38, "Data srCount");

typedef struct {
    uint8_t registered;           // +0x00
    uint8_t pad0[0x0F];
    uint32_t slotBit;             // +0x10
    uint32_t pad1;                // +0x14
    uint64_t dirtyMask;           // +0x18
    uint8_t pad2[0x48 - 0x20];
} RumEntry;
_Static_assert(sizeof(RumEntry) == 0x48, "RumEntry size");

typedef struct {
    uint8_t pad0[0x20];
    void *ctrl;                   // +0x20
} FakeJobQueue;

static uint64_t g_is_active_calls = 0;
static uint64_t g_get_aabb_calls = 0;
static uint64_t g_calc_mat_calls = 0;
static uint64_t g_wait_calls = 0;
static uint64_t g_sqrt_neg_calls = 0;
static void *g_expected_job_ctrl = (void *)(uintptr_t)0xCAFEBABE12340000ULL;

static uint32_t f2u(float f) { uint32_t u; memcpy(&u, &f, 4); return u; }
static float u2f(uint32_t u) { float f; memcpy(&f, &u, 4); return f; }

static uint8_t mock_is_active(void *goPtr)
{
    g_is_active_calls++;
    FakeGameObject *go = (FakeGameObject *)goPtr;
    go->activeCached = go->isActive ? 1u : 0u;
    return go->activeCached;
}

static void mock_get_world_aabb(void *rPtr, float *outAabb)
{
    g_get_aabb_calls++;
    FakeRenderer *r = (FakeRenderer *)rPtr;
    memcpy(r->worldAABB, r->dirtyFreshAABB, 24);
    memcpy(outAabb, r->dirtyFreshAABB, 24);
}

static float *mock_calc_global_matrix(float *outMat, const TransformAccess *ta)
{
    g_calc_mat_calls++;
    FakeHierarchy *h = (FakeHierarchy *)ta->hierarchy;
    memcpy(outMat, h->nodeMatrices[ta->index], 64);
    return outMat;
}

static void mock_ujob_wait_for(void *ctrl, uint64_t jobHandle, int32_t mode)
{
    g_wait_calls++;
    if (ctrl != g_expected_job_ctrl || jobHandle == 0 || mode != 1) {
        fprintf(stderr, "FAIL: bad ujob_wait_for args ctrl=%p job=%llu mode=%d\n",
                ctrl, (unsigned long long)jobHandle, mode);
        exit(1);
    }
}

static float mock_sqrt_neg(float x)
{
    g_sqrt_neg_calls++;
    return sqrtf(x);
}

static float oracle_scale(const float *m)
{
    float c0 = (m[1] * m[1] + m[0] * m[0]) + m[2] * m[2];
    float c1 = (m[5] * m[5] + m[4] * m[4]) + m[6] * m[6];
    float c2 = (m[9] * m[9] + m[8] * m[8]) + m[10] * m[10];
    float prod;
    if (c0 > c1) prod = (c1 > c2) ? (c1 * c0) : (c2 * c0);
    else         prod = (c2 > c0) ? (c2 * c1) : (c1 * c0);
    return (prod < 0.0f) ? sqrtf(prod) : sqrtf(prod);
}

/* Sparse virtual UnityPlayer.dll image: commits ONLY the exact target RVA pages! */
static uint8_t *g_fake_unity = NULL;
static RumEntry g_rum[64];
static FakeJobQueue g_job_queue;
static FakeHierarchy g_default_sb_h;
static FakeTransform g_default_sb_tf;

static void commit_page(uint8_t *base, uint64_t rva, DWORD prot)
{
    uintptr_t page = ((uintptr_t)(base + rva)) & ~(uintptr_t)0xFFFull;
    if (!VirtualAlloc((void *)page, 4096, MEM_COMMIT, PAGE_READWRITE)) {
        fprintf(stderr, "VirtualAlloc(MEM_COMMIT rva=0x%llX) failed (%lu)\n",
                (unsigned long long)rva, (unsigned long)GetLastError());
        exit(1);
    }
    (void)prot;
}

static void write_abs_jump_thunk(uint8_t *base, uint64_t rva, void *target)
{
    commit_page(base, rva, PAGE_EXECUTE_READWRITE);
    uint8_t *p = base + rva;
    /* FF 25 00 00 00 00 <target64> (14B exact indirect jump) */
    p[0] = 0xFF; p[1] = 0x25; p[2] = 0; p[3] = 0; p[4] = 0; p[5] = 0;
    uint64_t addr = (uint64_t)(uintptr_t)target;
    memcpy(p + 6, &addr, 8);
    DWORD oldp;
    VirtualProtect((void *)(((uintptr_t)p) & ~(uintptr_t)0xFFFull), 4096, PAGE_EXECUTE_READWRITE, &oldp);
    FlushInstructionCache(GetCurrentProcess(), p, 14);
}

static void init_fake_unity(void)
{
    g_fake_unity = (uint8_t *)VirtualAlloc(NULL, 0x1E00000, MEM_RESERVE, PAGE_NOACCESS);
    if (!g_fake_unity) { fprintf(stderr, "VirtualAlloc(reserve) failed\n"); exit(1); }

    commit_page(g_fake_unity, RVA_TRANSFORM_TYPE_MIN, PAGE_READWRITE);
    commit_page(g_fake_unity, RVA_STATIC_BATCH_DEFAULT_TF, PAGE_READWRITE);
    commit_page(g_fake_unity, RVA_RENDERER_UPDATE_MGR, PAGE_READWRITE);
    commit_page(g_fake_unity, RVA_JOB_QUEUE, PAGE_READWRITE);

    *(uint32_t *)(g_fake_unity + RVA_TRANSFORM_TYPE_MIN) = 4u;
    *(uint32_t *)(g_fake_unity + RVA_TRANSFORM_TYPE_RANGE) = 2u; /* classId 4 or 5 => Transform */

    memset(&g_default_sb_h, 0, sizeof g_default_sb_h);
    memset(&g_default_sb_tf, 0, sizeof g_default_sb_tf);
    g_default_sb_tf.hierarchy = &g_default_sb_h;
    *(void **)(g_fake_unity + RVA_STATIC_BATCH_DEFAULT_TF) = &g_default_sb_tf;

    memset(g_rum, 0, sizeof g_rum);
    for (int rt = 1; rt <= 11; rt++) {
        g_rum[rt].registered = 1;
        g_rum[rt].slotBit = (uint32_t)(rt + 3);
        g_rum[rt].dirtyMask = (1ULL << 2) | (1ULL << 5);
    }
    *(void **)(g_fake_unity + RVA_RENDERER_UPDATE_MGR) = g_rum;

    memset(&g_job_queue, 0, sizeof g_job_queue);
    g_job_queue.ctrl = g_expected_job_ctrl;
    *(void **)(g_fake_unity + RVA_JOB_QUEUE) = &g_job_queue;

    write_abs_jump_thunk(g_fake_unity, RVA_GAMEOBJECT_IS_ACTIVE, (void *)&mock_is_active);
    write_abs_jump_thunk(g_fake_unity, RVA_RENDERER_GET_WORLD_AABB, (void *)&mock_get_world_aabb);
    write_abs_jump_thunk(g_fake_unity, RVA_CALC_GLOBAL_MATRIX, (void *)&mock_calc_global_matrix);
    write_abs_jump_thunk(g_fake_unity, RVA_UJOB_WAIT_FOR, (void *)&mock_ujob_wait_for);
    write_abs_jump_thunk(g_fake_unity, RVA_SQRTF_NEG, (void *)&mock_sqrt_neg);
}

static void fill_diag_matrix(float m[16], float sx, float sy, float sz)
{
    memset(m, 0, 64);
    m[0] = sx; m[5] = sy; m[10] = sz; m[15] = 1.0f;
}

static void reset_counters(void)
{
    g_is_active_calls = g_get_aabb_calls = g_calc_mat_calls = g_wait_calls = g_sqrt_neg_calls = 0;
}

static void run_unit_tests(unsigned char *cave, UpdateFn fn, const char *tag)
{
    void *fn_ptr = NULL;
    memcpy(&fn_ptr, &fn, sizeof fn_ptr);
    uint64_t ub = (uint64_t)(uintptr_t)g_fake_unity;
    memcpy(cave + UNITY_BASE_SLOT, &ub, 8);
    memcpy(cave + FN_SLOT, &fn_ptr, 8);
    FlushInstructionCache(GetCurrentProcess(), cave, CAVE_LEN);

    /* Shared hierarchy with 8 nodes:
     *   0: root unit scale (tt=0)
     *   1: child of 0, unit scale (tt=0)
     *   2: root scaled 2x (tt=1)
     *   3: child of 2, local tt=0 (ancestor scaled!)
     *   4: child of 0, non-uniform (2, 3, 5) (tt=2)
     *   5: child of 0, odd-negative (-2, -2, -2) (tt=6)
     */
    int32_t parents[8] = { -1, 0, -1, 2, 0, 0, -1, -1 };
    uint64_t cflags[8] = { 0, 0, 0, 0, 0, 0, 0, 0 };
    uint64_t interest[8];
    for (int i = 0; i < 8; i++) interest[i] = ~0ULL;
    uint8_t localTT[8] = { 0, 0, 1, 0, 2, 6, 0, 0 };
    float nodeMats[8][16];
    fill_diag_matrix(nodeMats[0], 1.0f, 1.0f, 1.0f);
    fill_diag_matrix(nodeMats[1], 1.0f, 1.0f, 1.0f);
    fill_diag_matrix(nodeMats[2], 2.0f, 2.0f, 2.0f);
    fill_diag_matrix(nodeMats[3], 2.0f, 2.0f, 2.0f);
    fill_diag_matrix(nodeMats[4], 2.0f, 3.0f, 5.0f); /* top2: 3 & 5 -> sqrt(9*25)=15.0 */
    fill_diag_matrix(nodeMats[5], -2.0f, -2.0f, -2.0f); /* sqrt(4*4)=4.0 */
    fill_diag_matrix(nodeMats[6], 3.0f, 4.0f, 1.0f); /* top2: 3 & 4 -> 12.0 */
    fill_diag_matrix(nodeMats[7], 7.0f, 1.0f, 2.0f); /* top2: 7 & 2 -> 14.0 */

    FakeHierarchy H;
    memset(&H, 0, sizeof H);
    H.parentIndices = parents;
    H.changeFlags = cflags;
    H.interest = interest;
    H.localTransformTypes = localTT;
    H.nodeMatrices = nodeMats;

    enum { N = 14 };
    FakeTransform tfs[N];
    ComponentPair comps[N][2];
    FakeGameObject gos[N];
    FakeRenderer rends[N];
    FakeRenderer *rPtrs[N];
    StreamingRenderer srs[N];
    uint8_t dirtyBuf[N];

    memset(tfs, 0, sizeof tfs);
    memset(comps, 0, sizeof comps);
    memset(gos, 0, sizeof gos);
    memset(rends, 0, sizeof rends);
    memset(srs, 0, sizeof srs);
    memset(dirtyBuf, 0xEE, sizeof dirtyBuf);

    for (int i = 0; i < N; i++) {
        tfs[i].hierarchy = &H;
        tfs[i].index = 1; /* default: unit scale child of root */
        comps[i][0].classId = 99; comps[i][0].ptr = NULL;
        comps[i][1].classId = 4;  comps[i][1].ptr = &tfs[i];
        gos[i].comps = comps[i];
        gos[i].compCount = 2;
        gos[i].isActive = 1;
        gos[i].activeCached = 1;
        rends[i].go = &gos[i];
        rends[i].rendererFlags = 1u; /* MeshRenderer */
        rends[i].enabled = 1;
        rends[i].transformType = 0;
        for (int a = 0; a < 6; a++) {
            rends[i].worldAABB[a] = (float)(i * 10 + a);
            rends[i].dirtyFreshAABB[a] = (float)(i * 100 + a + 1);
        }
        fill_diag_matrix(rends[i].worldMatrix, 1.0f, 1.0f, 1.0f);
        rPtrs[i] = &rends[i];
        srs[i].flags = 0x80000003u; /* already active + 3 streaming textures */
        srs[i].worldScale = -99.0f;
    }

    /* Slot 0: Clean unscaled MeshRenderer -> 0 calls, scale=1.0, AABB from r+0xC0 */
    /* Slot 1: Clean scaled MeshRenderer (2,3,5 -> 15.0) -> 0 calls, scale from r+0x40 */
    rends[1].transformType = 2;
    fill_diag_matrix(rends[1].worldMatrix, 2.0f, 3.0f, 5.0f);

    /* Slot 2: Clean SkinnedMeshRenderer (rtype=2), unscaled hierarchy, POISONED r+0x40 & r+0xF4! */
    rends[2].rendererFlags = 2u;
    rends[2].transformType = 2; /* poisoned! */
    fill_diag_matrix(rends[2].worldMatrix, 999.0f, 999.0f, 999.0f); /* poisoned! */
    tfs[2].index = 1; /* unit scale hierarchy -> must yield 1.0f without CalcGlobalMatrix! */

    /* Slot 3: Clean SkinnedMeshRenderer (rtype=2), SCALED ANCESTOR (node 3 -> parent 2 has tt=1), POISONED r+0xF4=0! */
    rends[3].rendererFlags = 2u;
    rends[3].transformType = 0; /* poisoned as if SkinnedMeshRenderer stripped scale! */
    fill_diag_matrix(rends[3].worldMatrix, 1.0f, 1.0f, 1.0f);
    tfs[3].index = 3; /* must detect parent scale -> call CalcGlobalMatrix -> 2*2 = 4.0f! */

    /* Slot 4: Static-batched MeshRenderer (sbCount=2, sbRoot=0), unscaled hierarchy, POISONED r+0x40! */
    rends[4].sbCount = 2;
    rends[4].staticBatchRoot = 0;
    rends[4].transformType = 2;
    fill_diag_matrix(rends[4].worldMatrix, 777.0f, 777.0f, 777.0f);
    tfs[4].index = 1; /* unit scale -> 1.0f, 0 calls! */

    /* Slot 5: Static-batched MeshRenderer (sbCount=2, sbRoot=0), scaled node 4, POISONED r+0xF4=0! */
    rends[5].sbCount = 2;
    rends[5].staticBatchRoot = 0;
    rends[5].transformType = 0;
    tfs[5].index = 4; /* scaled (2,3,5) -> must call CalcGlobalMatrix -> 15.0f! */

    /* Slot 6: Static-batched MeshRenderer with NON-ZERO sbRoot -> must call GetWorldAABB + CalcGlobalMatrix! */
    rends[6].sbCount = 1;
    rends[6].staticBatchRoot = 12345;
    tfs[6].index = 6; /* (3,4,1) -> 12.0f */

    /* Slot 7: Dirty MeshRenderer (changeFlags bit 2 set) -> must call GetWorldAABB + CalcGlobalMatrix! */
    tfs[7].index = 7;
    cflags[7] = (1ULL << 2); /* dirty! */

    /* Slot 8: Empty inactive renderer (count=0, dirty=0) -> skipped! sentinel scale -99.0f untouched! */
    gos[8].activeCached = 0;
    srs[8].flags = 0x80000000u; /* was active, now inactive, 0 textures, not dirty */
    srs[8].worldScale = -99.0f;

    /* Slot 9: Newly activated empty renderer (0 -> 1 sets bit 29!) -> NOT skipped, dirtyBuf[9]=1! */
    srs[9].flags = 0x00000000u; /* was inactive, 0 textures -> becomes active+dirty! */

    /* Slot 10: Uncached GameObject::IsActive (activeCached == 0xFF, isActive == 1) -> calls mock_is_active! */
    gos[10].activeCached = 0xFFu;
    gos[10].isActive = 1;
    srs[10].flags = 0x00000001u; /* was inactive -> becomes active+dirty */

    /* Slot 11: Renderer disabled (r->enabled == 0) with active GO -> active=0, keeps pre-existing dirty=1! */
    rends[11].enabled = 0;
    srs[11].flags = 0xA0000002u; /* active=1, dirty=1, count=2 -> active becomes 0, dirty stays 1 */

    /* Slot 12: go == NULL -> active=0, no crash! */
    rends[12].go = NULL;
    srs[12].flags = 0x80000002u;

    /* Slot 13: Unregistered rtype (12) -> fallback GetWorldAABB + CalcGlobalMatrix */
    rends[13].rendererFlags = 12u;
    tfs[13].index = 5; /* (-2,-2,-2) -> 4.0f */

    FakeManager mgr; memset(&mgr, 0, sizeof mgr);
    mgr.renderers = rPtrs; mgr.rendererCount = N;
    FakeData data; memset(&data, 0, sizeof data);
    data.srArr = srs; data.srCount = N;

    reset_counters();
    int rc = run_mip_update_asm(cave, &mgr, &data, 0, N, dirtyBuf);
    if (rc != 0) { fprintf(stderr, "FAIL [%s] trampoline ABI rc=%d\n", tag, rc); exit(1); }

    /* Verify exact call counts:
     * - IsActive: ONLY slot 10 => 1
     * - GetWorldAABB: slots 6, 7, 13 => 3
     * - CalcGlobalMatrix: slots 3, 5, 6, 7, 13 => 5
     * - ujob_wait_for: 0 (tested separately below with non-zero fence)
     */
    if (g_is_active_calls != 1 || g_get_aabb_calls != 3 || g_calc_mat_calls != 5 || g_wait_calls != 0) {
        fprintf(stderr, "FAIL [%s] call counts: isAct=%llu(1) aabb=%llu(3) mat=%llu(5) wait=%llu(0)\n",
                tag, (unsigned long long)g_is_active_calls, (unsigned long long)g_get_aabb_calls,
                (unsigned long long)g_calc_mat_calls, (unsigned long long)g_wait_calls);
        exit(1);
    }

    /* Verify outputs */
    if (srs[0].worldScale != 1.0f || srs[0].worldAABB[0] != 0.0f) { fprintf(stderr, "FAIL [%s] slot0\n", tag); exit(1); }
    if (srs[1].worldScale != 15.0f || srs[1].worldAABB[0] != 10.0f) { fprintf(stderr, "FAIL [%s] slot1 got=%g\n", tag, srs[1].worldScale); exit(1); }
    if (srs[2].worldScale != 1.0f) { fprintf(stderr, "FAIL [%s] slot2 skinned unscaled got=%g\n", tag, srs[2].worldScale); exit(1); }
    if (srs[3].worldScale != 4.0f) { fprintf(stderr, "FAIL [%s] slot3 skinned scaled-ancestor got=%g\n", tag, srs[3].worldScale); exit(1); }
    if (srs[4].worldScale != 1.0f) { fprintf(stderr, "FAIL [%s] slot4 sb unscaled got=%g\n", tag, srs[4].worldScale); exit(1); }
    if (srs[5].worldScale != 15.0f) { fprintf(stderr, "FAIL [%s] slot5 sb scaled got=%g\n", tag, srs[5].worldScale); exit(1); }
    if (srs[6].worldScale != 12.0f || srs[6].worldAABB[0] != 601.0f) { fprintf(stderr, "FAIL [%s] slot6 sbRoot!=0\n", tag); exit(1); }
    if (srs[7].worldScale != 14.0f || srs[7].worldAABB[0] != 701.0f) { fprintf(stderr, "FAIL [%s] slot7 dirty\n", tag); exit(1); }
    if (srs[8].worldScale != -99.0f || (srs[8].flags & 0x80000000u) != 0 || dirtyBuf[8] != 0) { fprintf(stderr, "FAIL [%s] slot8 empty skip\n", tag); exit(1); }
    if (srs[9].worldScale != 1.0f || dirtyBuf[9] != 1 || (srs[9].flags & 0xA0000000u) != 0xA0000000u) { fprintf(stderr, "FAIL [%s] slot9 0->1 dirty\n", tag); exit(1); }
    if (srs[10].worldScale != 1.0f || dirtyBuf[10] != 1 || gos[10].activeCached != 1) { fprintf(stderr, "FAIL [%s] slot10 uncached IsActive\n", tag); exit(1); }
    if ((srs[11].flags & 0x80000000u) != 0 || dirtyBuf[11] != 1 || srs[11].worldScale != 1.0f) { fprintf(stderr, "FAIL [%s] slot11 disabled\n", tag); exit(1); }
    if ((srs[12].flags & 0x80000000u) != 0 || dirtyBuf[12] != 0) { fprintf(stderr, "FAIL [%s] slot12 null go\n", tag); exit(1); }
    if (srs[13].worldScale != 4.0f || srs[13].worldAABB[0] != 1301.0f) { fprintf(stderr, "FAIL [%s] slot13 unregistered\n", tag); exit(1); }

    /* Fence test: non-zero fenceJob must trigger GetWorldAABB + ujob_wait_for + clear fence + CalcGlobalMatrix */
    {
        H.fenceJob = 0x123456789ABCDEF0ULL;
        H.fenceVersion = 77u;
        FakeRenderer *onePtr[1] = { &rends[0] };
        StreamingRenderer oneSr = { {0}, -1.0f, 0, 0x80000001u };
        uint8_t oneDirty = 0xFF;
        FakeManager m1; memset(&m1, 0, sizeof m1); m1.renderers = onePtr; m1.rendererCount = 1;
        FakeData d1; memset(&d1, 0, sizeof d1); d1.srArr = &oneSr; d1.srCount = 1;
        reset_counters();
        rc = run_mip_update_asm(cave, &m1, &d1, 0, 1, &oneDirty);
        if (rc != 0 || g_wait_calls != 1 || g_get_aabb_calls != 1 || g_calc_mat_calls != 1
            || H.fenceJob != 0 || H.fenceVersion != 0 || oneSr.worldScale != 1.0f) {
            fprintf(stderr, "FAIL [%s] fence test rc=%d wait=%llu aabb=%llu mat=%llu job=%llu ver=%u\n",
                    tag, rc, (unsigned long long)g_wait_calls, (unsigned long long)g_get_aabb_calls,
                    (unsigned long long)g_calc_mat_calls, (unsigned long long)H.fenceJob, H.fenceVersion);
            exit(1);
        }
    }

    /* IEEE-754 scale column-order & NaN parity test across all 6 orderings + ties + zero + NaN */
    {
        float qnan = u2f(0x7FC00000u);
        const float cases[][3] = {
            { 1.0f, 2.0f, 3.0f }, { 1.0f, 3.0f, 2.0f }, { 2.0f, 1.0f, 3.0f },
            { 2.0f, 3.0f, 1.0f }, { 3.0f, 1.0f, 2.0f }, { 3.0f, 2.0f, 1.0f },
            { 2.0f, 2.0f, 2.0f }, { 0.0f, 0.0f, 0.0f }, { -3.0f, 4.0f, -5.0f },
            { qnan, 2.0f, 3.0f }, { 2.0f, qnan, 3.0f }, { 2.0f, 3.0f, qnan },
        };
        for (size_t ci = 0; ci < sizeof(cases) / sizeof(cases[0]); ci++) {
            FakeRenderer rr = rends[1];
            rr.transformType = 2;
            fill_diag_matrix(rr.worldMatrix, cases[ci][0], cases[ci][1], cases[ci][2]);
            FakeRenderer *rp[1] = { &rr };
            StreamingRenderer sr = { {0}, -1.0f, 0, 0x80000001u };
            uint8_t db = 0xFF;
            FakeManager mm; memset(&mm, 0, sizeof mm); mm.renderers = rp; mm.rendererCount = 1;
            FakeData dd; memset(&dd, 0, sizeof dd); dd.srArr = &sr; dd.srCount = 1;
            rc = run_mip_update_asm(cave, &mm, &dd, 0, 1, &db);
            float want = oracle_scale(rr.worldMatrix);
            int ok = (isnan(sr.worldScale) && isnan(want)) || (f2u(sr.worldScale) == f2u(want));
            if (rc != 0 || !ok) {
                fprintf(stderr, "FAIL [%s] scale_case[%zu]: got=%g(%#x) want=%g(%#x)\n",
                        tag, ci, sr.worldScale, f2u(sr.worldScale), want, f2u(want));
                exit(1);
            }
        }
    }

    /* Randomized 600-renderer multi-slice fuzz test against vanilla reference oracle */
    {
        enum { FN = 600 };
        int32_t fp[FN];
        uint64_t fcf[FN], fint[FN];
        uint8_t fltt[FN];
        float fmat[FN][16];
        FakeHierarchy fh;
        memset(&fh, 0, sizeof fh);
        fh.parentIndices = fp; fh.changeFlags = fcf; fh.interest = fint;
        fh.localTransformTypes = fltt; fh.nodeMatrices = fmat;

        FakeTransform *ftfs = (FakeTransform *)calloc(FN, sizeof *ftfs);
        ComponentPair *fcomps = (ComponentPair *)calloc(FN, sizeof *fcomps);
        FakeGameObject *fgos = (FakeGameObject *)calloc(FN, sizeof *fgos);
        FakeRenderer *frends = (FakeRenderer *)calloc(FN, sizeof *frends);
        FakeRenderer **frptrs = (FakeRenderer **)calloc(FN, sizeof *frptrs);
        StreamingRenderer *fsrs = (StreamingRenderer *)calloc(FN, sizeof *fsrs);
        StreamingRenderer *fref = (StreamingRenderer *)calloc(FN, sizeof *fref);
        uint8_t *fdgot = (uint8_t *)calloc(FN, 1);
        uint8_t *fdref = (uint8_t *)calloc(FN, 1);

        uint32_t rng = 0x9E3779B9u;
        #define NEXT() (rng ^= rng << 13, rng ^= rng >> 17, rng ^= rng << 5, rng)

        for (int i = 0; i < FN; i++) {
            fp[i] = (i > 0 && (NEXT() % 3 != 0)) ? (int32_t)(NEXT() % (uint32_t)i) : -1;
            int scaled = (NEXT() % 4 == 0);
            fltt[i] = scaled ? (uint8_t)(1u + (NEXT() % 2u)) : 0u;
            /* Determine true hierarchy scale bit */
            int anyScaled = 0;
            for (int c = i; c >= 0; c = fp[c]) if (fltt[c] & 3u) { anyScaled = 1; break; }
            if (anyScaled) {
                float sx = 0.5f + (float)(NEXT() % 40) * 0.25f;
                float sy = 0.5f + (float)(NEXT() % 40) * 0.25f;
                float sz = 0.5f + (float)(NEXT() % 40) * 0.25f;
                fill_diag_matrix(fmat[i], sx, sy, sz);
                /* Add arbitrary off-diagonal values on some scaled matrices to test full 3-col dot */
                if ((NEXT() & 3u) == 0u) {
                    fmat[i][1] = 0.75f; fmat[i][6] = -1.25f; fmat[i][8] = 0.5f;
                }
            } else {
                fill_diag_matrix(fmat[i], 1.0f, 1.0f, 1.0f);
            }
            uint32_t rt = 1u + (NEXT() % 3u); /* 1=Mesh, 2=Skinned, 3=Sprite */
            int dirty = (NEXT() % 10 == 0);
            fint[i] = (NEXT() % 15 == 0) ? 0ULL : ~0ULL;
            fcf[i] = dirty ? (1ULL << 2) : 0ULL;

            ftfs[i].hierarchy = &fh;
            ftfs[i].index = (uint32_t)i;
            fcomps[i].classId = 4u;
            fcomps[i].ptr = &ftfs[i];
            fgos[i].comps = &fcomps[i];
            fgos[i].compCount = 1;
            fgos[i].isActive = (uint8_t)(NEXT() % 5 != 0);
            fgos[i].activeCached = (NEXT() % 12 == 0) ? 0xFFu : fgos[i].isActive;

            frends[i].go = &fgos[i];
            frends[i].rendererFlags = rt;
            frends[i].sbCount = (rt == 1u && NEXT() % 6 == 0) ? 1u : 0u;
            frends[i].staticBatchRoot = (frends[i].sbCount && NEXT() % 3 == 0) ? 42 : 0;
            frends[i].enabled = (uint8_t)(NEXT() % 8 != 0);
            frends[i].transformType = (rt == 1u && frends[i].sbCount == 0u) ? (anyScaled ? 2u : 0u) : 0u;
            memcpy(frends[i].worldMatrix, fmat[i], 64);
            for (int a = 0; a < 6; a++) {
                frends[i].worldAABB[a] = (float)(i + a) * 0.5f;
                frends[i].dirtyFreshAABB[a] = frends[i].worldAABB[a] + (dirty ? 1000.0f : 0.0f);
            }
            frptrs[i] = &frends[i];

            uint32_t texCnt = (NEXT() % 3 == 0) ? 0u : (1u + (NEXT() % 8u));
            uint32_t prevAct = (NEXT() & 1u) ? 0x80000000u : 0u;
            uint32_t prevDirty = (NEXT() % 7 == 0) ? 0x20000000u : 0u;
            fsrs[i].flags = prevAct | prevDirty | texCnt;
            fsrs[i].worldScale = -5.0f;
            fref[i] = fsrs[i];
        }
        #undef NEXT

        int64_t startIdx = 37, endIdx = 549; /* 512 renderers at non-zero startIdx */
        /* Compute exact reference */
        for (int64_t idx = startIdx; idx < endIdx; idx++) {
            FakeRenderer *r = frptrs[idx];
            int act = (r->go->isActive != 0 && r->enabled != 0);
            uint32_t fl = fref[idx].flags;
            if (act) {
                if ((fl >> 31) == 0) fl |= 0x20000000u;
                fl |= 0x80000000u;
            } else {
                fl &= 0x7FFFFFFFu;
            }
            fref[idx].flags = fl;
            fdref[idx - startIdx] = (uint8_t)((fl >> 29) & 1u);
            if ((fl & 0x3FFFFFFFu) != 0u) {
                uint32_t rt = r->rendererFlags & 0x3Fu;
                int isClean = g_rum[rt].registered && ((fint[idx] >> (g_rum[rt].slotBit & 63u)) & 1ULL)
                    && ((fcf[idx] & g_rum[rt].dirtyMask) == 0ULL)
                    && (r->sbCount == 0u || r->staticBatchRoot == 0);
                memcpy(fref[idx].worldAABB, isClean ? r->worldAABB : r->dirtyFreshAABB, 24);
                fref[idx].worldScale = oracle_scale(fmat[idx]);
            }
        }

        FakeManager fm; memset(&fm, 0, sizeof fm); fm.renderers = frptrs; fm.rendererCount = FN;
        FakeData fd; memset(&fd, 0, sizeof fd); fd.srArr = fsrs; fd.srCount = FN;
        rc = run_mip_update_asm(cave, &fm, &fd, startIdx, endIdx, fdgot);
        if (rc != 0) { fprintf(stderr, "FAIL [%s] fuzz ABI rc=%d\n", tag, rc); exit(1); }

        for (int64_t idx = startIdx; idx < endIdx; idx++) {
            if (fdgot[idx - startIdx] != fdref[idx - startIdx]
                || fsrs[idx].flags != fref[idx].flags
                || f2u(fsrs[idx].worldScale) != f2u(fref[idx].worldScale)
                || memcmp(fsrs[idx].worldAABB, fref[idx].worldAABB, 24) != 0)
            {
                fprintf(stderr, "FAIL [%s] fuzz idx=%lld: flags=%#x/%#x dirty=%u/%u scale=%g/%g aabb0=%g/%g\n",
                        tag, (long long)idx, fsrs[idx].flags, fref[idx].flags,
                        fdgot[idx - startIdx], fdref[idx - startIdx],
                        fsrs[idx].worldScale, fref[idx].worldScale,
                        fsrs[idx].worldAABB[0], fref[idx].worldAABB[0]);
                exit(1);
            }
        }

        free(ftfs); free(fcomps); free(fgos); free(frends); free(frptrs);
        free(fsrs); free(fref); free(fdgot); free(fdref);
    }
}

int main(int argc, char **argv)
{
    init_fake_unity();

    unsigned char *cave = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!cave) { fprintf(stderr, "VirtualAlloc(cave) failed\n"); return 1; }
    memcpy(cave, CAVE_BYTES, CAVE_LEN);
    void *ex = (void *)&update_exit_stub;
    memcpy(cave + EXIT_SLOT, &ex, 8);

    /* 1. Test freshly compiled Native/mipupdate.c */
    run_unit_tests(cave, EngineFixesUpdateStreamingRenderers, "src");

    /* 2. Test dynamically loaded temp UCRT DLL & shipped EngineFixesNative.dll (when built with mipupdate.c) */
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
        FARPROC pFn = GetProcAddress(h, "EngineFixesUpdateStreamingRenderers");
        if (!pFn) {
            FreeLibrary(h);
            if (required) {
                fprintf(stderr, "FAIL: missing EngineFixesUpdateStreamingRenderers in '%s'\n", dll_path);
                return 1;
            }
            printf("NOTE: '%s' does not yet export EngineFixesUpdateStreamingRenderers (add mipupdate.c to Native/build.sh)\n", dll_path);
            continue;
        }
        UpdateFn dllFn = NULL;
        memcpy(&dllFn, &pFn, sizeof dllFn);
        run_unit_tests(cave, dllFn, ai == 1 ? "tmpdll" : "shipped");
        FreeLibrary(h);
    }

    VirtualFree(cave, 0, MEM_RELEASE);
    VirtualFree(g_fake_unity, 0, MEM_RELEASE);

    printf("ALL unity_mip_update native execution tests passed "
           "(80B trampoline + 8B dead-matrix skip, pure SSE2, clean MeshRenderer/SkinnedMeshRenderer/static-batch guards, "
           "empty skip, fence wait, IsActive fallback, 512-renderer fuzz, full ABI/canary)!\n");
    return 0;
}
EOF

gcc -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off -I"$TMPDIR_WORK" \
    "$TMPDIR_WORK/test_mu.c" "$DIR/../../Native/mipupdate.c" "$TMPDIR_WORK/harness.s" \
    -o "$TMPDIR_WORK/test_mu.exe" -lm

if command -v cygpath >/dev/null 2>&1; then
    TMP_DLL_WIN="$(cygpath -w "$TMPDIR_WORK/mipupdate_test.dll")"
    SHIPPED_DLL_WIN="$(cygpath -w "$DIR/../../Native/EngineFixesNative.dll")"
else
    TMP_DLL_WIN="$TMPDIR_WORK/mipupdate_test.dll"
    SHIPPED_DLL_WIN="$DIR/../../Native/EngineFixesNative.dll"
fi

if grep -q 'mipupdate\.c' "$DIR/../../Native/build.sh" 2>/dev/null; then
    EF_REQUIRE_SHIPPED_DLL=1 "$TMPDIR_WORK/test_mu.exe" "$TMP_DLL_WIN" "$SHIPPED_DLL_WIN"
else
    "$TMPDIR_WORK/test_mu.exe" "$TMP_DLL_WIN" "$SHIPPED_DLL_WIN"
fi
