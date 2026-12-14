#!/usr/bin/env bash
# Verification harness for Wave 5A (Settings.FastUnityIcalls):
#   - 9 native x86-64 fast-path caves in UnityPlayer.dll
#   - Proves zero relocations, exact byte parity with UnityPlayer.dll & UnityIcallPatches.cs
#   - Proves every stolen prologue is >=5B on an exact instruction boundary strictly inside
#     .pdata UNWIND_INFO SizeOfProlog, with zero calls and zero internal/external branch targets
#     entering [entry+1 .. entry+stolenLen-1]
#   - Executes all 9 assembled x86-64 caves in RX memory via E9 rel32 trampolines, verifying
#     every fast path, every slow-path fallback, prologue replay + register preservation
#     (rbx/rbp/rsi/rdi/r12-r15 + xmm6-xmm15 + rsp), and 16-byte stack/sret alignment.
# usage: unity_icalls_check.sh [path to UnityPlayer.dll]
set -euo pipefail

if [[ -d "/c/msys64/ucrt64/bin" ]]; then
    export PATH="/c/msys64/ucrt64/bin:$PATH"
fi

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_icalls.s" -o "$TMPDIR_WORK/ic.o"
relocs=$(objdump -r "$TMPDIR_WORK/ic.o" | grep -c 'RELOCATION' || true)
test "$relocs" -eq 0 || { echo "FAIL: unity_icalls.s produced relocations"; objdump -r "$TMPDIR_WORK/ic.o"; exit 1; }
objcopy -O binary -j .text "$TMPDIR_WORK/ic.o" "$TMPDIR_WORK/ic.bin"
nm -n "$TMPDIR_WORK/ic.o" > "$TMPDIR_WORK/ic.syms"

"$PY" - "$DIR/../../Client/NativePatches/UnityIcallPatches.cs" "$DLL" "$TMPDIR_WORK/ic.bin" "$TMPDIR_WORK/ic.syms" "$TMPDIR_WORK" <<'PY'
import os, re, struct, subprocess, sys

cs_path, dll_path, bin_path, syms_path, tmpdir = sys.argv[1:]
src = open(cs_path, encoding="utf-8").read()

def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name}"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+(?:long|int)\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f"missing const {name}"
    return int(m.group(1), 16)

syms = {}
for ln in open(syms_path, encoding="utf-8"):
    p = ln.split()
    if len(p) == 3:
        syms[p[2]] = int(p[0], 16)

raw = open(bin_path, "rb").read()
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

exc_rva, exc_sz = struct.unpack_from("<II", d, opt + 112 + 3 * 8)
pdata = read_rva(exc_rva, exc_sz)
def pdata_info(rva):
    for off in range(0, len(pdata), 12):
        b, e, uw = struct.unpack_from("<III", pdata, off)
        if b == rva:
            prolog_sz = read_rva(uw + 1, 1)[0]
            return b, e, prolog_sz
    raise AssertionError(f"no .pdata entry starting at 0x{rva:X}")

# Site descriptors:
# (prefix, entry_rva, stolen_len, asm_sym, [(cs_slot_const, asm_slot_sym, cs_target_const, expected_rva), ...])
sites = [
    ("BehaviourGetEnabled", 0xA27E0, 5, "ef_behaviour_get_enabled", [
        ("BehaviourGetEnabledBackSlot", "behaviour_get_enabled_back_slot", "BehaviourGetEnabledBackRva", 0xA27E5),
    ]),
    ("ComponentGetTransform", 0xF8800, 5, "ef_comp_get_transform", [
        ("ComponentGetTransformBackSlot", "comp_get_transform_back_slot", "ComponentGetTransformBackRva", 0xF8805),
    ]),
    ("ComponentGetGameObject", 0xF8BB0, 7, "ef_comp_get_gameobject", [
        ("ComponentGetGameObjectBackSlot", "comp_get_gameobject_back_slot", "ComponentGetGameObjectBackRva", 0xF8BB7),
    ]),
    ("GameObjectGetTransform", 0xFD2D0, 5, "ef_go_get_transform", [
        ("GameObjectGetTransformBackSlot", "go_get_transform_back_slot", "GameObjectGetTransformBackRva", 0xFD2D5),
    ]),
    ("TransformGetPosition", 0x1120D0, 5, "ef_transform_get_position", [
        ("TransformGetPositionTargetSlot", "tr_get_pos_target_slot", "TransformGetPositionTargetRva", 0x6779B0),
        ("TransformGetPositionBackSlot",   "tr_get_pos_back_slot",   "TransformGetPositionBackRva",   0x1120D5),
    ]),
    ("TransformGetRotation", 0x112850, 5, "ef_transform_get_rotation", [
        ("TransformGetRotationCalcSlot", "tr_get_rot_calc_slot", "TransformGetRotationCalcRva", 0x4C210),
        ("TransformGetRotationBackSlot", "tr_get_rot_back_slot", "TransformGetRotationBackRva", 0x112855),
    ]),
    ("TransformSetPosRot", 0x1136F0, 5, "ef_transform_set_pos_rot", [
        ("TransformSetPosRotTargetSlot", "tr_set_pos_rot_target_slot", "TransformSetPosRotTargetRva", 0x677460),
        ("TransformSetPosRotBackSlot",   "tr_set_pos_rot_back_slot",   "TransformSetPosRotBackRva",   0x1136F5),
    ]),
    ("TransformSetRotation", 0x1129C0, 5, "ef_transform_set_rot", [
        ("TransformSetRotationTargetSlot", "tr_set_rot_target_slot", "TransformSetRotationTargetRva", 0x676DC0),
        ("TransformSetRotationBackSlot",   "tr_set_rot_back_slot",   "TransformSetRotationBackRva",   0x1129C5),
    ]),
    ("TransformGetHasChanged", 0x116380, 5, "ef_transform_get_has_changed", [
        ("TransformGetHasChangedShiftSlot", "tr_has_changed_shift_slot", "TransformGetHasChangedShiftRva", 0x1C02248),
        ("TransformGetHasChangedBackSlot",  "tr_has_changed_back_slot",  "TransformGetHasChangedBackRva",  0x116385),
    ]),
]

# Verify key call/global references inside live UnityPlayer.dll
assert read_rva(0xA28BA, 6) == bytes([0xFF, 0x90, 0xC8, 0x00, 0x00, 0x00]), "0xA28BA call [rax+0xC8] mismatch"
assert read_rva(0x1121B3, 5) == bytes([0xE8, 0xF8, 0x57, 0x56, 0x00]), "0x1121B3 call Transform::GetPosition mismatch"
assert read_rva(0x11295D, 5) == bytes([0xE8, 0xAE, 0x98, 0xF3, 0xFF]), "0x11295D call CalculateGlobalRotation mismatch"
assert read_rva(0x1137D5, 5) == bytes([0xE8, 0x86, 0x3C, 0x56, 0x00]), "0x1137D5 call Transform::SetPositionAndRotation mismatch"
assert read_rva(0x112AA2, 5) == bytes([0xE8, 0x19, 0x43, 0x56, 0x00]), "0x112AA2 call Transform::SetRotation mismatch"
# Verify 0x116459: 8B 0D E9 BD AE 01 -> RIP(0x11645F) + 0x1AEBDE9 == 0x1C02248
disp_hc = struct.unpack_from("<i", read_rva(0x11645B, 4), 0)[0]
assert read_rva(0x116459, 2) == bytes([0x8B, 0x0D]) and (0x11645F + disp_hc) == 0x1C02248, "0x116459 global shift mismatch"

h_lines = []
for prefix, rva, ln, sym, slots in sites:
    assert ln >= 5, f"{prefix}: stolen length {ln} < 5"
    assert extract_const(f"{prefix}Rva") == rva
    orig_cs = extract_array(f"{prefix}Original")
    routine_cs = extract_array(f"{prefix}Routine")
    assert len(orig_cs) == ln, f"{prefix}: Original len {len(orig_cs)} != {ln}"
    assert read_rva(rva, ln) == orig_cs, f"{prefix}: Original mismatch vs UnityPlayer.dll at 0x{rva:X}"

    a, b = syms[sym], syms[sym + "_end"]
    asm_bs = raw[a:b]
    assert routine_cs == asm_bs, f"{prefix}: Routine in UnityIcallPatches.cs differs from assembled {sym}"

    # Verify all slots are 8B-aligned and match C# constants
    for cs_slot, asm_slot, cs_tgt, exp_rva in slots:
        off = syms[asm_slot] - a
        assert off % 8 == 0, f"{prefix}: unaligned slot {asm_slot} at +0x{off:X}"
        assert extract_const(cs_slot) == off, f"{prefix}: {cs_slot} mismatch (cs=0x{extract_const(cs_slot):X}, asm=0x{off:X})"
        assert extract_const(cs_tgt) == exp_rva, f"{prefix}: {cs_tgt} mismatch"
        assert asm_bs[off:off+8] == b"\x00" * 8, f"{prefix}: slot {asm_slot} not zero-initialized"
        h_lines.append(f"#define SLOT_{asm_slot.upper()} 0x{off:X}")

    # Verify .pdata prolog_sz and full-function CFG safety
    fb, fe, prolog_sz = pdata_info(rva)
    assert ln <= prolog_sz, f"{prefix}: stolen len {ln} exceeds .pdata SizeOfProlog {prolog_sz}"
    fn_bin = os.path.join(tmpdir, f"fn_{fb:X}.bin")
    open(fn_bin, "wb").write(read_rva(fb, fe - fb))
    fdis = subprocess.check_output(
        ["objdump", "-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", f"--adjust-vma=0x{fb:X}", fn_bin],
        text=True,
    )
    insns = []
    for ln_txt in fdis.splitlines():
        m = re.match(r'^\s*([0-9a-f]+):\s+[0-9a-f ]+\t(\S+)(?:\s+(.*))?$', ln_txt)
        if m:
            insns.append((int(m.group(1), 16), m.group(2), m.group(3) or ""))
    addrs = {addr for addr, _, _ in insns}
    lo, hi = rva, rva + ln
    assert lo in addrs and hi in addrs, f"{prefix}: [{hex(lo)}, {hex(hi)}) not on instruction boundary"
    for addr, mn, ops in insns:
        if lo <= addr < hi:
            assert mn != "call", f"{prefix}: call inside stolen prologue at {hex(addr)}"
            assert "rip" not in ops.lower(), f"{prefix}: RIP-relative operand in stolen prologue at {hex(addr)}: {mn} {ops}"
        if mn.startswith("j") or mn == "call":
            tm = re.match(r'^0x([0-9a-f]+)\b', ops.strip())
            if tm:
                tgt = int(tm.group(1), 16)
                assert not (lo < tgt < hi), f"{prefix}: branch at {hex(addr)} targets stolen interior {hex(tgt)}"

    h_lines.append(f"#define STOLEN_{sym.upper()} {ln}")
    h_lines.append(f"static const unsigned char {sym}_bytes[{len(asm_bs)}] = {{" + ",".join(f"0x{x:02X}" for x in asm_bs) + "};")

open(os.path.join(tmpdir, "bytes.h"), "w", encoding="utf-8").write("\n".join(h_lines) + "\n")
print("bytes + pdata + cfg-safety OK: all 9 Unity icall caves verified against UnityPlayer.dll & UnityIcallPatches.cs")
PY

cat > "$TMPDIR_WORK/harness.S" <<'EOF'
    .intel_syntax noprefix
    .text

    .globl call_abi_checked
    .globl slow_stub_home18_rbx
    .globl slow_stub_home10_rbx
    .globl slow_stub_home20_rbx
    .globl slow_stub_push4_rbp_rbx_rsi_rdi
    .globl slow_stub_push3_mov_rbp
    .globl slow_stub_push3_rbp_rbx_r14
    .globl fake_get_enabled_vfn
    .globl fake_get_position_fn
    .globl fake_calc_global_rot_fn
    .globl fake_set_pos_rot_fn
    .globl fake_set_rot_fn

# Shared state struct recorded by slow stubs and fake callees:
#   struct CallTrace {
#       uint64_t called;         // +0x00: 1=fast callee, 2=slow stub
#       uint64_t arg_rcx;        // +0x08
#       uint64_t arg_rdx;        // +0x10
#       uint64_t arg_r8;         // +0x18
#       uint64_t rsp_mod16;      // +0x20: rsp & 15 at stub/callee entry
#       uint64_t saved_slot_val; // +0x28: value observed in home space or stack
#       uint64_t extra0;         // +0x30
#       uint64_t extra1;         // +0x38
#       uint64_t extra2;         // +0x40
#       uint64_t extra3;         // +0x48
#       uint64_t ret_val;        // +0x50: value to return in rax
#       uint64_t rbp_val;        // +0x58: observed rbp
#       uint64_t rsp_val;        // +0x60: observed rsp
#   };
    .extern g_trace

# uint64_t call_abi_checked(void *fn /*rcx*/, uint64_t a1 /*rdx*/, uint64_t a2 /*r8*/, uint64_t a3 /*r9*/, uint64_t *err_out /*[rsp+0x28]*/)
# Calls fn(a1, a2, a3) with Win64 ABI (RSP%16==0 before call, 32B home space), fills all callee-saved
# GPRs (rbx, rbp, rsi, rdi, r12..r15) and XMMs (xmm6..xmm15) with known sentinels, and verifies every
# single one + RSP is preserved upon return. Writes 0 to *err_out on success, nonzero bitmask on mismatch.
call_abi_checked:
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    sub  rsp, 0x108              # 8 pushes (64B) + ret (8B) + 0x108 (264B) = 336B (0 mod 16!)
    # Save caller's xmm6..xmm15 at [rsp+0x60..0xFF]
    movaps [rsp+0x60], xmm6
    movaps [rsp+0x70], xmm7
    movaps [rsp+0x80], xmm8
    movaps [rsp+0x90], xmm9
    movaps [rsp+0xA0], xmm10
    movaps [rsp+0xB0], xmm11
    movaps [rsp+0xC0], xmm12
    movaps [rsp+0xD0], xmm13
    movaps [rsp+0xE0], xmm14
    movaps [rsp+0xF0], xmm15

    # Original 5th arg was at [entry_rsp + 0x28] = [rsp + 0x108 + 0x40 + 0x28] = [rsp + 0x170]
    mov  rax, [rsp+0x170]
    mov  [rsp+0x20], rax         # save err_out ptr
    mov  [rsp+0x28], rsp         # save expected rsp
    mov  r10, rcx                # fn
    mov  rcx, rdx                # a1
    mov  rdx, r8                 # a2
    mov  r8,  r9                 # a3

    # Load GPR sentinels
    mov  rbx, 0x1111222233334444
    mov  rbp, 0x2222333344445555
    mov  rsi, 0x3333444455556666
    mov  rdi, 0x4444555566667777
    mov  r12, 0x5555666677778888
    mov  r13, 0x6666777788889999
    mov  r14, 0x777788889999AAAA
    mov  r15, 0x88889999AAAABBBB

    # Load XMM6..XMM15 sentinels
    mov  rax, 0x6006600660066006; movq xmm6, rax
    mov  rax, 0x7007700770077007; movq xmm7, rax
    mov  rax, 0x8008800880088008; movq xmm8, rax
    mov  rax, 0x9009900990099009; movq xmm9, rax
    mov  rax, 0xA00AA00AA00AA00A; movq xmm10, rax
    mov  rax, 0xB00BB00BB00BB00B; movq xmm11, rax
    mov  rax, 0xC00CC00CC00CC00C; movq xmm12, rax
    mov  rax, 0xD00DD00DD00DD00D; movq xmm13, rax
    mov  rax, 0xE00EE00EE00EE00E; movq xmm14, rax
    mov  rax, 0xF00FF00FF00FF00F; movq xmm15, rax

    # Poison volatile rax before call
    mov  rax, 0xDEAD0000DEAD0000
    call r10
    mov  [rsp+0x30], rax         # save return value

    xor  r11d, r11d              # error bitmask
    cmp  rsp, [rsp+0x28]; je 1f; or r11d, 0x0001
1:  mov  rax, 0x1111222233334444; cmp rbx, rax; je 1f; or r11d, 0x0002
1:  mov  rax, 0x2222333344445555; cmp rbp, rax; je 1f; or r11d, 0x0004
1:  mov  rax, 0x3333444455556666; cmp rsi, rax; je 1f; or r11d, 0x0008
1:  mov  rax, 0x4444555566667777; cmp rdi, rax; je 1f; or r11d, 0x0010
1:  mov  rax, 0x5555666677778888; cmp r12, rax; je 1f; or r11d, 0x0020
1:  mov  rax, 0x6666777788889999; cmp r13, rax; je 1f; or r11d, 0x0040
1:  mov  rax, 0x777788889999AAAA; cmp r14, rax; je 1f; or r11d, 0x0080
1:  mov  rax, 0x88889999AAAABBBB; cmp r15, rax; je 1f; or r11d, 0x0100

    movq rcx, xmm6;  mov rax, 0x6006600660066006; cmp rcx, rax; je 1f; or r11d, 0x0200
1:  movq rcx, xmm7;  mov rax, 0x7007700770077007; cmp rcx, rax; je 1f; or r11d, 0x0400
1:  movq rcx, xmm8;  mov rax, 0x8008800880088008; cmp rcx, rax; je 1f; or r11d, 0x0800
1:  movq rcx, xmm9;  mov rax, 0x9009900990099009; cmp rcx, rax; je 1f; or r11d, 0x1000
1:  movq rcx, xmm10; mov rax, 0xA00AA00AA00AA00A; cmp rcx, rax; je 1f; or r11d, 0x2000
1:  movq rcx, xmm11; mov rax, 0xB00BB00BB00BB00B; cmp rcx, rax; je 1f; or r11d, 0x4000
1:  movq rcx, xmm12; mov rax, 0xC00CC00CC00CC00C; cmp rcx, rax; je 1f; or r11d, 0x8000
1:  movq rcx, xmm13; mov rax, 0xD00DD00DD00DD00D; cmp rcx, rax; je 1f; or r11d, 0x10000
1:  movq rcx, xmm14; mov rax, 0xE00EE00EE00EE00E; cmp rcx, rax; je 1f; or r11d, 0x20000
1:  movq rcx, xmm15; mov rax, 0xF00FF00FF00FF00F; cmp rcx, rax; je 1f; or r11d, 0x40000
1:
    mov  rcx, [rsp+0x20]
    mov  [rcx], r11
    mov  rax, [rsp+0x30]

    movaps xmm6,  [rsp+0x60]
    movaps xmm7,  [rsp+0x70]
    movaps xmm8,  [rsp+0x80]
    movaps xmm9,  [rsp+0x90]
    movaps xmm10, [rsp+0xA0]
    movaps xmm11, [rsp+0xB0]
    movaps xmm12, [rsp+0xC0]
    movaps xmm13, [rsp+0xD0]
    movaps xmm14, [rsp+0xE0]
    movaps xmm15, [rsp+0xF0]
    add  rsp, 0x108
    pop  r15
    pop  r14
    pop  r13
    pop  r12
    pop  rdi
    pop  rsi
    pop  rbp
    pop  rbx
    ret

# Slow-path back stubs (entered via `jmp [rip + back_slot]` AFTER stolen prologue replay!)
slow_stub_home18_rbx:
    lea  r11, [rip + g_trace]
    mov  qword ptr [r11 + 0x00], 2
    mov  [r11 + 0x08], rcx
    mov  [r11 + 0x10], rdx
    mov  [r11 + 0x18], r8
    mov  rax, rsp
    and  rax, 15
    mov  [r11 + 0x20], rax
    mov  rax, [rsp + 0x18]
    mov  [r11 + 0x28], rax
    mov  rax, [r11 + 0x50]
    ret

slow_stub_home10_rbx:
    lea  r11, [rip + g_trace]
    mov  qword ptr [r11 + 0x00], 2
    mov  [r11 + 0x08], rcx
    mov  [r11 + 0x10], rdx
    mov  [r11 + 0x18], r8
    mov  rax, rsp
    and  rax, 15
    mov  [r11 + 0x20], rax
    mov  rax, [rsp + 0x10]
    mov  [r11 + 0x28], rax
    mov  rax, [r11 + 0x50]
    ret

slow_stub_home20_rbx:
    lea  r11, [rip + g_trace]
    mov  qword ptr [r11 + 0x00], 2
    mov  [r11 + 0x08], rcx
    mov  [r11 + 0x10], rdx
    mov  [r11 + 0x18], r8
    mov  rax, rsp
    and  rax, 15
    mov  [r11 + 0x20], rax
    mov  rax, [rsp + 0x20]
    mov  [r11 + 0x28], rax
    mov  rax, [r11 + 0x50]
    ret

# Replayed: push rbp; push rbx; push rsi; push rdi (4 pushes = 32B)
slow_stub_push4_rbp_rbx_rsi_rdi:
    lea  r11, [rip + g_trace]
    mov  qword ptr [r11 + 0x00], 2
    mov  [r11 + 0x08], rcx
    mov  rax, rsp
    and  rax, 15
    mov  [r11 + 0x20], rax
    mov  rax, [rsp + 0x18]; mov [r11 + 0x30], rax   # pushed rbp
    mov  rax, [rsp + 0x10]; mov [r11 + 0x38], rax   # pushed rbx
    mov  rax, [rsp + 0x08]; mov [r11 + 0x40], rax   # pushed rsi
    mov  rax, [rsp + 0x00]; mov [r11 + 0x48], rax   # pushed rdi
    mov  rax, [r11 + 0x50]
    pop  rdi
    pop  rsi
    pop  rbx
    pop  rbp
    ret

# Replayed: push rbp; push rbx; push rdi; mov rbp, rsp (3 pushes = 24B, rbp == rsp)
slow_stub_push3_mov_rbp:
    lea  r11, [rip + g_trace]
    mov  qword ptr [r11 + 0x00], 2
    mov  [r11 + 0x08], rcx
    mov  rax, rsp
    and  rax, 15
    mov  [r11 + 0x20], rax
    mov  [r11 + 0x58], rbp
    mov  [r11 + 0x60], rsp
    mov  rax, [rsp + 0x10]; mov [r11 + 0x30], rax   # pushed rbp
    mov  rax, [rsp + 0x08]; mov [r11 + 0x38], rax   # pushed rbx
    mov  rax, [rsp + 0x00]; mov [r11 + 0x40], rax   # pushed rdi
    mov  rax, [r11 + 0x50]
    pop  rdi
    pop  rbx
    pop  rbp
    ret

# Replayed: push rbp; push rbx; push r14 (3 pushes = 24B)
slow_stub_push3_rbp_rbx_r14:
    lea  r11, [rip + g_trace]
    mov  qword ptr [r11 + 0x00], 2
    mov  [r11 + 0x08], rcx
    mov  rax, rsp
    and  rax, 15
    mov  [r11 + 0x20], rax
    mov  rax, [rsp + 0x10]; mov [r11 + 0x30], rax   # pushed rbp
    mov  rax, [rsp + 0x08]; mov [r11 + 0x38], rax   # pushed rbx
    mov  rax, [rsp + 0x00]; mov [r11 + 0x40], rax   # pushed r14
    mov  rax, [r11 + 0x50]
    pop  r14
    pop  rbx
    pop  rbp
    ret

# Fake fast-path callees (verify Win64 RSP%16==8, arguments, alignment)
fake_get_enabled_vfn:
    lea  r11, [rip + g_trace]
    mov  qword ptr [r11 + 0x00], 1
    mov  [r11 + 0x08], rcx
    mov  rax, rsp
    and  rax, 15
    mov  [r11 + 0x20], rax
    movzx eax, byte ptr [rcx + 0x18]
    ret

# Transform::GetPosition(Transform* rcx, Vector3f* rdx) -> writes 3 floats via movss, returns rdx
fake_get_position_fn:
    lea  r11, [rip + g_trace]
    mov  qword ptr [r11 + 0x00], 1
    mov  [r11 + 0x08], rcx
    mov  [r11 + 0x10], rdx
    mov  rax, rsp
    and  rax, 15
    mov  [r11 + 0x20], rax
    movss xmm0, dword ptr [rcx + 0x50]
    movss dword ptr [rdx + 0x00], xmm0
    movss xmm1, dword ptr [rcx + 0x54]
    movss dword ptr [rdx + 0x04], xmm1
    movss xmm2, dword ptr [rcx + 0x58]
    movss dword ptr [rdx + 0x08], xmm2
    mov  rax, rdx
    ret

# CalculateGlobalRotation(Quaternionf* sret_aligned16 rcx, const TransformAccessReadOnly* rdx)
# Hardware-enforces 16B alignment of rcx via movaps + pxor xmm0, [rcx]!
fake_calc_global_rot_fn:
    lea  r11, [rip + g_trace]
    mov  qword ptr [r11 + 0x00], 1
    mov  [r11 + 0x08], rcx
    mov  [r11 + 0x10], rdx
    mov  rax, rsp
    and  rax, 15
    mov  [r11 + 0x20], rax
    mov  rax, [rdx + 0x00]; mov [r11 + 0x30], rax   # hierarchy*
    mov  eax, [rdx + 0x08]; mov [r11 + 0x38], rax   # index
    # Write initial quaternion via aligned movaps, then pxor with [rcx] (mirroring 0x4C2DB!)
    mov  r9, [rdx + 0x00]
    movups xmm1, [r9 + 0x50]
    movaps [rcx], xmm1
    xorps  xmm0, xmm0
    pxor   xmm0, xmmword ptr [rcx]
    movaps [rcx], xmm0
    mov  rax, rcx
    ret

fake_set_pos_rot_fn:
    lea  r11, [rip + g_trace]
    mov  qword ptr [r11 + 0x00], 1
    mov  [r11 + 0x08], rcx
    mov  [r11 + 0x10], rdx
    mov  [r11 + 0x18], r8
    mov  rax, rsp
    and  rax, 15
    mov  [r11 + 0x20], rax
    ret

fake_set_rot_fn:
    lea  r11, [rip + g_trace]
    mov  qword ptr [r11 + 0x00], 1
    mov  [r11 + 0x08], rcx
    mov  [r11 + 0x10], rdx
    mov  rax, rsp
    and  rax, 15
    mov  [r11 + 0x20], rax
    ret
EOF

cat > "$TMPDIR_WORK/test_icalls.c" <<'EOF'
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "bytes.h"

struct CallTrace {
    uint64_t called;
    uint64_t arg_rcx;
    uint64_t arg_rdx;
    uint64_t arg_r8;
    uint64_t rsp_mod16;
    uint64_t saved_slot_val;
    uint64_t extra0;
    uint64_t extra1;
    uint64_t extra2;
    uint64_t extra3;
    uint64_t ret_val;
    uint64_t rbp_val;
    uint64_t rsp_val;
};

struct CallTrace g_trace;

extern uint64_t call_abi_checked(void *fn, uint64_t a1, uint64_t a2, uint64_t a3, uint64_t *err_out);
extern void slow_stub_home18_rbx(void);
extern void slow_stub_home10_rbx(void);
extern void slow_stub_home20_rbx(void);
extern void slow_stub_push4_rbp_rbx_rsi_rdi(void);
extern void slow_stub_push3_mov_rbp(void);
extern void slow_stub_push3_rbp_rbx_r14(void);
extern void fake_get_enabled_vfn(void);
extern void fake_get_position_fn(void);
extern void fake_calc_global_rot_fn(void);
extern void fake_set_pos_rot_fn(void);
extern void fake_set_rot_fn(void);

#define SENT_RBX 0x1111222233334444ULL
#define SENT_RBP 0x2222333344445555ULL
#define SENT_RSI 0x3333444455556666ULL
#define SENT_RDI 0x4444555566667777ULL
#define SENT_R14 0x777788889999AAAAULL

#define CHECK(cond, ...) do { if (!(cond)) { fprintf(stderr, "FAIL: " __VA_ARGS__); fprintf(stderr, "\n"); return 1; } } while (0)

static uint8_t *install_cave_with_trampoline(const uint8_t *code, size_t len, int stolen_len, uint8_t **cave_out)
{
    uint8_t *page = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!page) return NULL;
    memset(page, 0xCC, 4096);
    /* Place E9 rel32 + NOPs at page+0x00 jumping to cave at page+0x100 */
    page[0] = 0xE9;
    int32_t rel = 0x100 - 5;
    memcpy(page + 1, &rel, 4);
    for (int i = 5; i < stolen_len; i++) page[i] = 0x90;
    memcpy(page + 0x100, code, len);
    *cave_out = page + 0x100;
    return page;
}

static void seal_rx(uint8_t *page)
{
    DWORD oldp;
    VirtualProtect(page, 4096, PAGE_EXECUTE_READ, &oldp);
    FlushInstructionCache(GetCurrentProcess(), page, 4096);
}

static void write_u64(uint8_t *buf, size_t off, uint64_t v)
{
    memcpy(buf + off, &v, 8);
}

static void reset_trace(uint64_t slow_ret)
{
    memset(&g_trace, 0, sizeof g_trace);
    g_trace.ret_val = slow_ret;
}

int main(void)
{
    uint64_t err = 0;

    /* =========================================================================
     * 1. Behaviour_Get_Custom_PropEnabled (0xA27E0)
     * ========================================================================= */
    {
        uint8_t *cave = NULL;
        uint8_t *fn = install_cave_with_trampoline(ef_behaviour_get_enabled_bytes, sizeof ef_behaviour_get_enabled_bytes, STOLEN_EF_BEHAVIOUR_GET_ENABLED, &cave);
        write_u64(cave, SLOT_BEHAVIOUR_GET_ENABLED_BACK_SLOT, (uint64_t)(uintptr_t)&slow_stub_home18_rbx);
        seal_rx(fn);

        void *vtable[0xD0 / 8];
        memset(vtable, 0, sizeof vtable);
        vtable[0xC8 / 8] = (void *)&fake_get_enabled_vfn;

        uint8_t nativeBeh[0x40];
        memset(nativeBeh, 0, sizeof nativeBeh);
        *(void **)(nativeBeh + 0x00) = vtable;

        uint8_t wrapper[0x20];
        memset(wrapper, 0, sizeof wrapper);
        *(void **)(wrapper + 0x10) = nativeBeh;

        /* Fast path: enabled = 0 and enabled = 1 */
        for (uint8_t v = 0; v <= 1; v++) {
            nativeBeh[0x18] = v;
            reset_trace(0xAA);
            uint64_t r = call_abi_checked(fn, (uint64_t)(uintptr_t)wrapper, 0, 0, &err);
            CHECK(err == 0 && r == v && g_trace.called == 1 && g_trace.arg_rcx == (uint64_t)(uintptr_t)nativeBeh && g_trace.rsp_mod16 == 8,
                  "BehaviourGetEnabled fast v=%u err=0x%llX r=%llu", v, (unsigned long long)err, (unsigned long long)r);
        }

        /* Slow path 1: wrapper == NULL */
        reset_trace(0x77);
        uint64_t r = call_abi_checked(fn, 0, 0, 0, &err);
        CHECK(err == 0 && r == 0x77 && g_trace.called == 2 && g_trace.arg_rcx == 0 && g_trace.rsp_mod16 == 8 && g_trace.saved_slot_val == SENT_RBX,
              "BehaviourGetEnabled slow null");

        /* Slow path 2: wrapper != NULL, native == NULL (original rcx MUST be preserved for MissingReferenceException!) */
        *(void **)(wrapper + 0x10) = NULL;
        reset_trace(0x88);
        r = call_abi_checked(fn, (uint64_t)(uintptr_t)wrapper, 0, 0, &err);
        CHECK(err == 0 && r == 0x88 && g_trace.called == 2 && g_trace.arg_rcx == (uint64_t)(uintptr_t)wrapper && g_trace.rsp_mod16 == 8 && g_trace.saved_slot_val == SENT_RBX,
              "BehaviourGetEnabled slow destroyed rcx=0x%llX", (unsigned long long)g_trace.arg_rcx);
        VirtualFree(fn, 0, MEM_RELEASE);
    }

    /* =========================================================================
     * 2. Component_Get_Custom_PropTransform (0xF8800)
     * ========================================================================= */
    {
        uint8_t *cave = NULL;
        uint8_t *fn = install_cave_with_trampoline(ef_comp_get_transform_bytes, sizeof ef_comp_get_transform_bytes, STOLEN_EF_COMP_GET_TRANSFORM, &cave);
        write_u64(cave, SLOT_COMP_GET_TRANSFORM_BACK_SLOT, (uint64_t)(uintptr_t)&slow_stub_push4_rbp_rbx_rsi_rdi);
        seal_rx(fn);

        uint8_t compWrap[0x20], comp[0x40], go[0x50], tr[0x40], trWrap[0x20], otherObj[0x40];
        uint64_t compEntries[4];
        memset(compWrap, 0, sizeof compWrap);
        memset(comp, 0, sizeof comp);
        memset(go, 0, sizeof go);
        memset(tr, 0, sizeof tr);
        memset(trWrap, 0, sizeof trWrap);
        memset(otherObj, 0, sizeof otherObj);
        memset(compEntries, 0, sizeof compEntries);

        /* Setup valid chain */
        *(void **)(compWrap + 0x10) = comp;
        *(void **)(comp + 0x30) = go;
        *(uint64_t *)(go + 0x40) = 1;
        *(void **)(go + 0x30) = compEntries;
        compEntries[1] = (uint64_t)(uintptr_t)tr;
        *(uint32_t *)(tr + 0x20) = 2;
        *(uint64_t *)(tr + 0x18) = 0x123456;
        *(void **)(tr + 0x28) = trWrap;
        *(void **)(trWrap + 0x10) = tr;

        /* Fast path */
        reset_trace(0xCAFE);
        uint64_t r = call_abi_checked(fn, (uint64_t)(uintptr_t)compWrap, 0, 0, &err);
        CHECK(err == 0 && r == (uint64_t)(uintptr_t)trWrap && g_trace.called == 0, "ComponentGetTransform fast");

        /* Helper to verify slow path with exact 4 pushed registers and original rcx */
        #define CHECK_COMP_TR_SLOW(arg, tag) do { \
            reset_trace(0xBEEF0002ULL); \
            uint64_t rr = call_abi_checked(fn, (uint64_t)(uintptr_t)(arg), 0, 0, &err); \
            CHECK(err == 0 && rr == 0xBEEF0002ULL && g_trace.called == 2 && g_trace.arg_rcx == (uint64_t)(uintptr_t)(arg) \
                  && g_trace.rsp_mod16 == 8 && g_trace.extra0 == SENT_RBP && g_trace.extra1 == SENT_RBX \
                  && g_trace.extra2 == SENT_RSI && g_trace.extra3 == SENT_RDI, \
                  "ComponentGetTransform slow (%s)", tag); \
        } while (0)

        CHECK_COMP_TR_SLOW(NULL, "arg1==NULL");
        *(void **)(compWrap + 0x10) = NULL;   CHECK_COMP_TR_SLOW(compWrap, "comp==NULL");  *(void **)(compWrap + 0x10) = comp;
        *(void **)(comp + 0x30) = NULL;       CHECK_COMP_TR_SLOW(compWrap, "go==NULL");    *(void **)(comp + 0x30) = go;
        *(uint64_t *)(go + 0x40) = 0;         CHECK_COMP_TR_SLOW(compWrap, "size==0");     *(uint64_t *)(go + 0x40) = 1;
        *(void **)(go + 0x30) = NULL;         CHECK_COMP_TR_SLOW(compWrap, "data==NULL");  *(void **)(go + 0x30) = compEntries;
        compEntries[1] = 0;                   CHECK_COMP_TR_SLOW(compWrap, "tr==NULL");    compEntries[1] = (uint64_t)(uintptr_t)tr;
        *(uint32_t *)(tr + 0x20) = 1;         CHECK_COMP_TR_SLOW(compWrap, "kind==1");     *(uint32_t *)(tr + 0x20) = 2;
        *(uint32_t *)(tr + 0x20) = 0;         CHECK_COMP_TR_SLOW(compWrap, "kind==0");     *(uint32_t *)(tr + 0x20) = 2;
        *(uint64_t *)(tr + 0x18) = 0;         CHECK_COMP_TR_SLOW(compWrap, "handle==0");   *(uint64_t *)(tr + 0x18) = 0x123456;
        *(void **)(tr + 0x28) = NULL;         CHECK_COMP_TR_SLOW(compWrap, "wrap==NULL");  *(void **)(tr + 0x28) = trWrap;
        *(void **)(trWrap + 0x10) = NULL;     CHECK_COMP_TR_SLOW(compWrap, "backptr==0");  *(void **)(trWrap + 0x10) = tr;
        *(void **)(trWrap + 0x10) = otherObj; CHECK_COMP_TR_SLOW(compWrap, "backptr!=tr"); *(void **)(trWrap + 0x10) = tr;
        VirtualFree(fn, 0, MEM_RELEASE);
    }

    /* =========================================================================
     * 3. Component_Get_Custom_PropGameObject (0xF8BB0, 7B stolen)
     * ========================================================================= */
    {
        uint8_t *cave = NULL;
        uint8_t *fn = install_cave_with_trampoline(ef_comp_get_gameobject_bytes, sizeof ef_comp_get_gameobject_bytes, STOLEN_EF_COMP_GET_GAMEOBJECT, &cave);
        write_u64(cave, SLOT_COMP_GET_GAMEOBJECT_BACK_SLOT, (uint64_t)(uintptr_t)&slow_stub_push3_mov_rbp);
        seal_rx(fn);

        uint8_t compWrap[0x20], comp[0x40], go[0x40], goWrap[0x20], otherObj[0x40];
        memset(compWrap, 0, sizeof compWrap);
        memset(comp, 0, sizeof comp);
        memset(go, 0, sizeof go);
        memset(goWrap, 0, sizeof goWrap);
        memset(otherObj, 0, sizeof otherObj);

        *(void **)(compWrap + 0x10) = comp;
        *(void **)(comp + 0x30) = go;
        *(uint32_t *)(go + 0x20) = 2;
        *(uint64_t *)(go + 0x18) = 0x777;
        *(void **)(go + 0x28) = goWrap;
        *(void **)(goWrap + 0x10) = go;

        reset_trace(0xCAFE);
        uint64_t r = call_abi_checked(fn, (uint64_t)(uintptr_t)compWrap, 0, 0, &err);
        CHECK(err == 0 && r == (uint64_t)(uintptr_t)goWrap && g_trace.called == 0, "ComponentGetGameObject fast");

        #define CHECK_COMP_GO_SLOW(arg, tag) do { \
            reset_trace(0xBEEF0003ULL); \
            uint64_t rr = call_abi_checked(fn, (uint64_t)(uintptr_t)(arg), 0, 0, &err); \
            CHECK(err == 0 && rr == 0xBEEF0003ULL && g_trace.called == 2 && g_trace.arg_rcx == (uint64_t)(uintptr_t)(arg) \
                  && g_trace.rsp_mod16 == 0 && g_trace.rbp_val == g_trace.rsp_val \
                  && g_trace.extra0 == SENT_RBP && g_trace.extra1 == SENT_RBX && g_trace.extra2 == SENT_RDI, \
                  "ComponentGetGameObject slow (%s)", tag); \
        } while (0)

        CHECK_COMP_GO_SLOW(NULL, "arg1==NULL");
        *(void **)(compWrap + 0x10) = NULL;   CHECK_COMP_GO_SLOW(compWrap, "comp==NULL");  *(void **)(compWrap + 0x10) = comp;
        *(void **)(comp + 0x30) = NULL;       CHECK_COMP_GO_SLOW(compWrap, "go==NULL");    *(void **)(comp + 0x30) = go;
        *(uint32_t *)(go + 0x20) = 1;         CHECK_COMP_GO_SLOW(compWrap, "kind!=2");     *(uint32_t *)(go + 0x20) = 2;
        *(uint64_t *)(go + 0x18) = 0;         CHECK_COMP_GO_SLOW(compWrap, "handle==0");   *(uint64_t *)(go + 0x18) = 0x777;
        *(void **)(go + 0x28) = NULL;         CHECK_COMP_GO_SLOW(compWrap, "wrap==NULL");  *(void **)(go + 0x28) = goWrap;
        *(void **)(goWrap + 0x10) = NULL;     CHECK_COMP_GO_SLOW(compWrap, "backptr==0");  *(void **)(goWrap + 0x10) = go;
        *(void **)(goWrap + 0x10) = otherObj; CHECK_COMP_GO_SLOW(compWrap, "backptr!=go"); *(void **)(goWrap + 0x10) = go;
        VirtualFree(fn, 0, MEM_RELEASE);
    }

    /* =========================================================================
     * 4. GameObject_Get_Custom_PropTransform (0xFD2D0)
     * ========================================================================= */
    {
        uint8_t *cave = NULL;
        uint8_t *fn = install_cave_with_trampoline(ef_go_get_transform_bytes, sizeof ef_go_get_transform_bytes, STOLEN_EF_GO_GET_TRANSFORM, &cave);
        write_u64(cave, SLOT_GO_GET_TRANSFORM_BACK_SLOT, (uint64_t)(uintptr_t)&slow_stub_push3_rbp_rbx_r14);
        seal_rx(fn);

        uint8_t goWrap[0x20], go[0x50], tr[0x40], trWrap[0x20], otherObj[0x40];
        uint64_t compEntries[4];
        memset(goWrap, 0, sizeof goWrap);
        memset(go, 0, sizeof go);
        memset(tr, 0, sizeof tr);
        memset(trWrap, 0, sizeof trWrap);
        memset(otherObj, 0, sizeof otherObj);
        memset(compEntries, 0, sizeof compEntries);

        *(void **)(goWrap + 0x10) = go;
        *(uint64_t *)(go + 0x40) = 3;
        *(void **)(go + 0x30) = compEntries;
        compEntries[1] = (uint64_t)(uintptr_t)tr;
        *(uint32_t *)(tr + 0x20) = 2;
        *(uint64_t *)(tr + 0x18) = 0x999;
        *(void **)(tr + 0x28) = trWrap;
        *(void **)(trWrap + 0x10) = tr;

        reset_trace(0xCAFE);
        uint64_t r = call_abi_checked(fn, (uint64_t)(uintptr_t)goWrap, 0, 0, &err);
        CHECK(err == 0 && r == (uint64_t)(uintptr_t)trWrap && g_trace.called == 0, "GameObjectGetTransform fast");

        #define CHECK_GO_TR_SLOW(arg, tag) do { \
            reset_trace(0xBEEF0004ULL); \
            uint64_t rr = call_abi_checked(fn, (uint64_t)(uintptr_t)(arg), 0, 0, &err); \
            CHECK(err == 0 && rr == 0xBEEF0004ULL && g_trace.called == 2 && g_trace.arg_rcx == (uint64_t)(uintptr_t)(arg) \
                  && g_trace.rsp_mod16 == 0 && g_trace.extra0 == SENT_RBP && g_trace.extra1 == SENT_RBX \
                  && g_trace.extra2 == SENT_R14, \
                  "GameObjectGetTransform slow (%s)", tag); \
        } while (0)

        CHECK_GO_TR_SLOW(NULL, "arg1==NULL");
        *(void **)(goWrap + 0x10) = NULL;     CHECK_GO_TR_SLOW(goWrap, "go==NULL");    *(void **)(goWrap + 0x10) = go;
        *(uint64_t *)(go + 0x40) = 0;         CHECK_GO_TR_SLOW(goWrap, "size==0");     *(uint64_t *)(go + 0x40) = 3;
        *(void **)(go + 0x30) = NULL;         CHECK_GO_TR_SLOW(goWrap, "data==NULL");  *(void **)(go + 0x30) = compEntries;
        compEntries[1] = 0;                   CHECK_GO_TR_SLOW(goWrap, "tr==NULL");    compEntries[1] = (uint64_t)(uintptr_t)tr;
        *(uint32_t *)(tr + 0x20) = 0;         CHECK_GO_TR_SLOW(goWrap, "kind!=2");     *(uint32_t *)(tr + 0x20) = 2;
        *(uint64_t *)(tr + 0x18) = 0;         CHECK_GO_TR_SLOW(goWrap, "handle==0");   *(uint64_t *)(tr + 0x18) = 0x999;
        *(void **)(tr + 0x28) = NULL;         CHECK_GO_TR_SLOW(goWrap, "wrap==NULL");  *(void **)(tr + 0x28) = trWrap;
        *(void **)(trWrap + 0x10) = NULL;     CHECK_GO_TR_SLOW(goWrap, "backptr==0");  *(void **)(trWrap + 0x10) = tr;
        *(void **)(trWrap + 0x10) = otherObj; CHECK_GO_TR_SLOW(goWrap, "backptr!=tr"); *(void **)(trWrap + 0x10) = tr;
        VirtualFree(fn, 0, MEM_RELEASE);
    }

    /* =========================================================================
     * 5. Transform_CUSTOM_get_position_Injected (0x1120D0)
     * ========================================================================= */
    {
        uint8_t *cave = NULL;
        uint8_t *fn = install_cave_with_trampoline(ef_transform_get_position_bytes, sizeof ef_transform_get_position_bytes, STOLEN_EF_TRANSFORM_GET_POSITION, &cave);
        write_u64(cave, SLOT_TR_GET_POS_TARGET_SLOT, (uint64_t)(uintptr_t)&fake_get_position_fn);
        write_u64(cave, SLOT_TR_GET_POS_BACK_SLOT,   (uint64_t)(uintptr_t)&slow_stub_home10_rbx);
        seal_rx(fn);

        uint8_t trWrap[0x20], tr[0x70];
        memset(trWrap, 0, sizeof trWrap);
        memset(tr, 0, sizeof tr);
        *(void **)(trWrap + 0x10) = tr;
        float posIn[3] = { 12.5f, -44.25f, 999.75f };
        memcpy(tr + 0x50, posIn, sizeof posIn);

        /* Deliberately unaligned out buffer (offset +4 inside aligned array) with sentinel guards! */
        __attribute__((aligned(16))) uint32_t outBuf[8];
        for (int i = 0; i < 8; i++) outBuf[i] = 0xA5A5A5A5u;
        float *unalignedOut = (float *)&outBuf[1];

        reset_trace(0);
        call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, (uint64_t)(uintptr_t)unalignedOut, 0, &err);
        CHECK(err == 0 && g_trace.called == 1 && g_trace.arg_rcx == (uint64_t)(uintptr_t)tr
              && g_trace.arg_rdx == (uint64_t)(uintptr_t)unalignedOut && g_trace.rsp_mod16 == 8
              && unalignedOut[0] == posIn[0] && unalignedOut[1] == posIn[1] && unalignedOut[2] == posIn[2]
              && outBuf[0] == 0xA5A5A5A5u && outBuf[4] == 0xA5A5A5A5u,
              "TransformGetPosition fast");

        /* Slow paths */
        reset_trace(0);
        call_abi_checked(fn, 0, (uint64_t)(uintptr_t)unalignedOut, 0, &err);
        CHECK(err == 0 && g_trace.called == 2 && g_trace.arg_rcx == 0 && g_trace.arg_rdx == (uint64_t)(uintptr_t)unalignedOut
              && g_trace.rsp_mod16 == 8 && g_trace.saved_slot_val == SENT_RBX, "TransformGetPosition slow null");

        *(void **)(trWrap + 0x10) = NULL;
        reset_trace(0);
        call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, (uint64_t)(uintptr_t)unalignedOut, 0, &err);
        CHECK(err == 0 && g_trace.called == 2 && g_trace.arg_rcx == (uint64_t)(uintptr_t)trWrap
              && g_trace.arg_rdx == (uint64_t)(uintptr_t)unalignedOut && g_trace.rsp_mod16 == 8
              && g_trace.saved_slot_val == SENT_RBX, "TransformGetPosition slow destroyed");
        VirtualFree(fn, 0, MEM_RELEASE);
    }

    /* =========================================================================
     * 6. Transform_CUSTOM_get_rotation_Injected (0x112850)
     * ========================================================================= */
    {
        uint8_t *cave = NULL;
        uint8_t *fn = install_cave_with_trampoline(ef_transform_get_rotation_bytes, sizeof ef_transform_get_rotation_bytes, STOLEN_EF_TRANSFORM_GET_ROTATION, &cave);
        write_u64(cave, SLOT_TR_GET_ROT_CALC_SLOT, (uint64_t)(uintptr_t)&fake_calc_global_rot_fn);
        write_u64(cave, SLOT_TR_GET_ROT_BACK_SLOT, (uint64_t)(uintptr_t)&slow_stub_home10_rbx);
        seal_rx(fn);

        uint8_t trWrap[0x20], tr[0x60], hier[0x80];
        memset(trWrap, 0, sizeof trWrap);
        memset(tr, 0, sizeof tr);
        memset(hier, 0, sizeof hier);
        *(void **)(trWrap + 0x10) = tr;
        *(void **)(tr + 0x38) = hier;
        *(uint32_t *)(tr + 0x40) = 42;
        *(uint64_t *)(hier + 0x00) = 0; /* no active job fence */
        float quatIn[4] = { 0.125f, -0.25f, 0.5f, 0.8125f };
        memcpy(hier + 0x50, quatIn, sizeof quatIn);

        /* Test both +4 (4B-aligned) and +8 (8B-aligned) unaligned out Quaternion buffers! */
        __attribute__((aligned(16))) uint32_t qBuf[10];
        for (int off = 1; off <= 2; off++) {
            for (int i = 0; i < 10; i++) qBuf[i] = 0x5A5A5A5Au;
            float *qOut = (float *)&qBuf[off];
            reset_trace(0);
            call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, (uint64_t)(uintptr_t)qOut, 0, &err);
            CHECK(err == 0 && g_trace.called == 1 && (g_trace.arg_rcx & 15) == 0
                  && g_trace.rsp_mod16 == 8 && g_trace.extra0 == (uint64_t)(uintptr_t)hier && g_trace.extra1 == 42
                  && qOut[0] == quatIn[0] && qOut[1] == quatIn[1] && qOut[2] == quatIn[2] && qOut[3] == quatIn[3]
                  && qBuf[off - 1] == 0x5A5A5A5Au && qBuf[off + 4] == 0x5A5A5A5Au,
                  "TransformGetRotation fast off=%d", off);
        }

        float *qOut = (float *)&qBuf[1];
        /* Slow path: active job fence */
        *(uint64_t *)(hier + 0x00) = 0x1;
        reset_trace(0);
        call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, (uint64_t)(uintptr_t)qOut, 0, &err);
        CHECK(err == 0 && g_trace.called == 2 && g_trace.arg_rcx == (uint64_t)(uintptr_t)trWrap
              && g_trace.arg_rdx == (uint64_t)(uintptr_t)qOut && g_trace.rsp_mod16 == 8
              && g_trace.saved_slot_val == SENT_RBX, "TransformGetRotation slow fence");
        *(uint64_t *)(hier + 0x00) = 0;

        /* Slow path: hierarchy == NULL */
        *(void **)(tr + 0x38) = NULL;
        reset_trace(0);
        call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, (uint64_t)(uintptr_t)qOut, 0, &err);
        CHECK(err == 0 && g_trace.called == 2 && g_trace.arg_rcx == (uint64_t)(uintptr_t)trWrap
              && g_trace.arg_rdx == (uint64_t)(uintptr_t)qOut && g_trace.saved_slot_val == SENT_RBX, "TransformGetRotation slow hier==NULL");
        *(void **)(tr + 0x38) = hier;

        /* Slow path: tr == NULL */
        *(void **)(trWrap + 0x10) = NULL;
        reset_trace(0);
        call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, (uint64_t)(uintptr_t)qOut, 0, &err);
        CHECK(err == 0 && g_trace.called == 2 && g_trace.arg_rcx == (uint64_t)(uintptr_t)trWrap
              && g_trace.arg_rdx == (uint64_t)(uintptr_t)qOut && g_trace.saved_slot_val == SENT_RBX, "TransformGetRotation slow destroyed");

        /* Slow path: arg1 == NULL */
        reset_trace(0);
        call_abi_checked(fn, 0, (uint64_t)(uintptr_t)qOut, 0, &err);
        CHECK(err == 0 && g_trace.called == 2 && g_trace.arg_rcx == 0
              && g_trace.arg_rdx == (uint64_t)(uintptr_t)qOut && g_trace.saved_slot_val == SENT_RBX, "TransformGetRotation slow null");
        VirtualFree(fn, 0, MEM_RELEASE);
    }

    /* =========================================================================
     * 7. Transform_CUSTOM_SetPositionAndRotation_Injected (0x1136F0)
     * ========================================================================= */
    {
        uint8_t *cave = NULL;
        uint8_t *fn = install_cave_with_trampoline(ef_transform_set_pos_rot_bytes, sizeof ef_transform_set_pos_rot_bytes, STOLEN_EF_TRANSFORM_SET_POS_ROT, &cave);
        write_u64(cave, SLOT_TR_SET_POS_ROT_TARGET_SLOT, (uint64_t)(uintptr_t)&fake_set_pos_rot_fn);
        write_u64(cave, SLOT_TR_SET_POS_ROT_BACK_SLOT,   (uint64_t)(uintptr_t)&slow_stub_home10_rbx);
        seal_rx(fn);

        uint8_t trWrap[0x20], tr[0x20];
        memset(trWrap, 0, sizeof trWrap);
        *(void **)(trWrap + 0x10) = tr;
        uint64_t posPtr = 0x1000000012345678ULL;
        uint64_t rotPtr = 0x2000000087654321ULL;

        reset_trace(0);
        call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, posPtr, rotPtr, &err);
        CHECK(err == 0 && g_trace.called == 1 && g_trace.arg_rcx == (uint64_t)(uintptr_t)tr
              && g_trace.arg_rdx == posPtr && g_trace.arg_r8 == rotPtr && g_trace.rsp_mod16 == 8,
              "TransformSetPosRot fast");

        reset_trace(0);
        call_abi_checked(fn, 0, posPtr, rotPtr, &err);
        CHECK(err == 0 && g_trace.called == 2 && g_trace.arg_rcx == 0 && g_trace.arg_rdx == posPtr
              && g_trace.arg_r8 == rotPtr && g_trace.rsp_mod16 == 8 && g_trace.saved_slot_val == SENT_RBX,
              "TransformSetPosRot slow null");

        *(void **)(trWrap + 0x10) = NULL;
        reset_trace(0);
        call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, posPtr, rotPtr, &err);
        CHECK(err == 0 && g_trace.called == 2 && g_trace.arg_rcx == (uint64_t)(uintptr_t)trWrap
              && g_trace.arg_rdx == posPtr && g_trace.arg_r8 == rotPtr && g_trace.saved_slot_val == SENT_RBX,
              "TransformSetPosRot slow destroyed");
        VirtualFree(fn, 0, MEM_RELEASE);
    }

    /* =========================================================================
     * 8. Transform_CUSTOM_set_rotation_Injected (0x1129C0)
     * ========================================================================= */
    {
        uint8_t *cave = NULL;
        uint8_t *fn = install_cave_with_trampoline(ef_transform_set_rot_bytes, sizeof ef_transform_set_rot_bytes, STOLEN_EF_TRANSFORM_SET_ROT, &cave);
        write_u64(cave, SLOT_TR_SET_ROT_TARGET_SLOT, (uint64_t)(uintptr_t)&fake_set_rot_fn);
        write_u64(cave, SLOT_TR_SET_ROT_BACK_SLOT,   (uint64_t)(uintptr_t)&slow_stub_home10_rbx);
        seal_rx(fn);

        uint8_t trWrap[0x20], tr[0x20];
        memset(trWrap, 0, sizeof trWrap);
        *(void **)(trWrap + 0x10) = tr;
        uint64_t rotPtr = 0x30000000ABCDEF01ULL;

        reset_trace(0);
        call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, rotPtr, 0, &err);
        CHECK(err == 0 && g_trace.called == 1 && g_trace.arg_rcx == (uint64_t)(uintptr_t)tr
              && g_trace.arg_rdx == rotPtr && g_trace.rsp_mod16 == 8, "TransformSetRotation fast");

        reset_trace(0);
        call_abi_checked(fn, 0, rotPtr, 0, &err);
        CHECK(err == 0 && g_trace.called == 2 && g_trace.arg_rcx == 0 && g_trace.arg_rdx == rotPtr
              && g_trace.rsp_mod16 == 8 && g_trace.saved_slot_val == SENT_RBX, "TransformSetRotation slow null");

        *(void **)(trWrap + 0x10) = NULL;
        reset_trace(0);
        call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, rotPtr, 0, &err);
        CHECK(err == 0 && g_trace.called == 2 && g_trace.arg_rcx == (uint64_t)(uintptr_t)trWrap
              && g_trace.arg_rdx == rotPtr && g_trace.saved_slot_val == SENT_RBX, "TransformSetRotation slow destroyed");
        VirtualFree(fn, 0, MEM_RELEASE);
    }

    /* =========================================================================
     * 9. Transform_Get_Custom_PropHasChanged (0x116380)
     * ========================================================================= */
    {
        uint32_t globalShift = 0;
        uint8_t *cave = NULL;
        uint8_t *fn = install_cave_with_trampoline(ef_transform_get_has_changed_bytes, sizeof ef_transform_get_has_changed_bytes, STOLEN_EF_TRANSFORM_GET_HAS_CHANGED, &cave);
        write_u64(cave, SLOT_TR_HAS_CHANGED_SHIFT_SLOT, (uint64_t)(uintptr_t)&globalShift);
        write_u64(cave, SLOT_TR_HAS_CHANGED_BACK_SLOT,  (uint64_t)(uintptr_t)&slow_stub_home20_rbx);
        seal_rx(fn);

        uint8_t trWrap[0x20], tr[0x60], hier[0x60];
        uint64_t flags[128];
        memset(trWrap, 0, sizeof trWrap);
        memset(tr, 0, sizeof tr);
        memset(hier, 0, sizeof hier);
        memset(flags, 0, sizeof flags);

        *(void **)(trWrap + 0x10) = tr;
        *(void **)(tr + 0x38) = hier;
        *(void **)(hier + 0x48) = flags;

        /* Exhaustive shift test 0..63 + wraparound (64, 65, 0xFFFFFFFF) across multiple indices */
        uint32_t testIndices[] = { 0, 1, 17, 127 };
        for (size_t ii = 0; ii < sizeof(testIndices)/sizeof(testIndices[0]); ii++) {
            uint32_t idx = testIndices[ii];
            *(uint32_t *)(tr + 0x40) = idx;
            for (uint32_t s = 0; s < 67; s++) {
                globalShift = (s == 66) ? 0xFFFFFFFFu : s;
                uint64_t mask = 1ULL << (globalShift & 63u);

                /* Only target bit set -> 1 (full 64-bit rax == 1) */
                flags[idx] = mask;
                reset_trace(0xEE);
                uint64_t r1 = call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, 0, 0, &err);
                CHECK(err == 0 && r1 == 1 && g_trace.called == 0,
                      "HasChanged fast=1 idx=%u shift=%u r=%llu", idx, globalShift, (unsigned long long)r1);

                /* All bits EXCEPT target bit set -> 0 (full 64-bit rax == 0) */
                flags[idx] = ~mask;
                reset_trace(0xEE);
                uint64_t r0 = call_abi_checked(fn, (uint64_t)(uintptr_t)trWrap, 0, 0, &err);
                CHECK(err == 0 && r0 == 0 && g_trace.called == 0,
                      "HasChanged fast=0 idx=%u shift=%u r=%llu", idx, globalShift, (unsigned long long)r0);
            }
        }

        /* Slow paths: fence != 0, changeFlags == NULL, hier == NULL, tr == NULL, arg1 == NULL */
        #define CHECK_HC_SLOW(arg, tag) do { \
            reset_trace(0xBEEF0009ULL); \
            uint64_t rr = call_abi_checked(fn, (uint64_t)(uintptr_t)(arg), 0, 0, &err); \
            CHECK(err == 0 && rr == 0xBEEF0009ULL && g_trace.called == 2 && g_trace.arg_rcx == (uint64_t)(uintptr_t)(arg) \
                  && g_trace.rsp_mod16 == 8 && g_trace.saved_slot_val == SENT_RBX, \
                  "HasChanged slow (%s)", tag); \
        } while (0)

        *(uint64_t *)(hier + 0x00) = 0x42; CHECK_HC_SLOW(trWrap, "fence!=0");    *(uint64_t *)(hier + 0x00) = 0;
        *(void **)(hier + 0x48) = NULL;    CHECK_HC_SLOW(trWrap, "flags==NULL"); *(void **)(hier + 0x48) = flags;
        *(void **)(tr + 0x38) = NULL;      CHECK_HC_SLOW(trWrap, "hier==NULL");  *(void **)(tr + 0x38) = hier;
        *(void **)(trWrap + 0x10) = NULL;  CHECK_HC_SLOW(trWrap, "tr==NULL");    *(void **)(trWrap + 0x10) = tr;
        CHECK_HC_SLOW(NULL, "arg1==NULL");
        VirtualFree(fn, 0, MEM_RELEASE);
    }

    printf("ALL unity_icalls native execution tests passed (all 9 caves + fast paths + all slow-path fallbacks + prologue replay + GPR/XMM ABI + 16B alignment)!\n");
    return 0;
}
EOF

gcc -O2 -Wall -Wextra -Werror -I"$TMPDIR_WORK" "$TMPDIR_WORK/test_icalls.c" "$TMPDIR_WORK/harness.S" -o "$TMPDIR_WORK/test_icalls.exe"
"$TMPDIR_WORK/test_icalls.exe"
