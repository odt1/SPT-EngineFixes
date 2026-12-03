.intel_syntax noprefix
.text
# W3-S9: Loop-invariant PPtr hoist + pointer-chase optimization for
# UnityPlayer!ComputeNeedsPerObjectLights (RVA 0x40ED90, patched at loop preheader RVA 0x40EDF2).
#
# Entry state at RVA 0x40EDF2 (14 bytes replaced by jump to this cave):
#   Original bytes at 0x40EDF2..0x40EDFF:
#     44 0F B6 64 24 70         movzx r12d, byte ptr [rsp+0x70]
#     0F 1F 84 00 00 00 00 00   nop dword ptr [rax+rax+0]
#   Registers live on entry:
#     r13 = Renderer** ptr-to-base (base = [r13], stride = 0x198)
#     r14 = uint64_t count (> 0)
#     r15 = dynamic_bitset* out (words = [r15+8])
#     rsi = 0 (loop index)
#     edx = 0xFFFE
#     [rsp+0x60] = int32 lightmap mode (<= 4 check)
#     [rsp+0x70] = uint8 flag (loaded into r12d)
#     callee-saved rbx, rbp, rdi, r12 already saved in frame; 32B shadow space at [rsp..rsp+0x1F].
#   Exit: jumps to RVA 0x40EEEF (loop epilog restoring r12, rdi, rbp, rbx, rsi, r15, r14, r13).
#
# Improvements over stock loop (0x40EE00..0x40EEEF + 0x40EF13..0x40EF2E):
# 1. Lazily resolves PPtr::operator*([g_0x181C917F0]+0x38) -> dword [rax+0xC0] at most ONCE per
#    call (cached in r10; sentinel r10 = -1 before first hit, zero-extended uint32 >= 0 after).
# 2. Uses a running renderer pointer rdi += 0x198 instead of `imul rdi, rbp, 0x198; add rdi, [r13]`.
# 3. Prefetches next renderer's flags (+0xE4) and material pointer (+0x158) across the 0x198 stride.
# 4. In the material loop, checks customRenderQueue ([rbx+8]) > 2500 BEFORE dereferencing
#    [Material+0x10] (SharedMaterialData*) and loads [SharedMaterialData+0x38] (Shader*) ONCE
#    instead of twice.
#
# Target build: Unity 2022.3.43f1 (BD9605D7A8BC4F21AF766D4707334ADC1).

.globl per_obj_lights, per_obj_lights_end
.globl pol_global_slot, pol_pptr_slot, pol_exit_slot

per_obj_lights:
    movzx r12d, byte ptr [rsp + 0x70]
    cmp dword ptr [rsp + 0x60], 4
    setle al
    or r12b, al
    mov rdi, [r13]
    mov r10, -1
    mov edx, 0xFFFE
.Lpol_loop:
    lea rax, [rsi + 1]
    cmp rax, r14
    jae .Lpol_no_pf
    prefetcht0 [rdi + 0x198 + 0xE4]
    prefetcht0 [rdi + 0x198 + 0x158]
.Lpol_no_pf:
    mov ebp, esi
    mov rbx, [rdi + 0x158]
    test r12b, r12b
    je .Lpol_check_flags
    movzx eax, word ptr [rdi + 0xE4]
    and ax, dx
    cmp ax, dx
    jne .Lpol_set_bit
.Lpol_check_flags:
    test dword ptr [rdi + 0xE8], 0x38000
    je .Lpol_mats
    test r10, r10
    jns .Lpol_have_pptr
    mov rax, [rip + pol_global_slot]
    mov rcx, [rax]
    add rcx, 0x38
    call qword ptr [rip + pol_pptr_slot]
    xor r10d, r10d
    test rax, rax
    jz .Lpol_restore_dx
    mov r10d, dword ptr [rax + 0xC0]
.Lpol_restore_dx:
    mov edx, 0xFFFE
.Lpol_have_pptr:
    test r10d, r10d
    jg .Lpol_set_bit
.Lpol_mats:
    movsxd r8, dword ptr [rdi + 0xFC]
    xor ecx, ecx
    test r8, r8
    jle .Lpol_clear_bit
.Lpol_mat_loop:
    mov eax, dword ptr [rbx + 8]
    cmp eax, 0x9C4
    jg .Lpol_set_bit
    mov r9, [rbx]
    mov r9, [r9 + 0x10]
    mov r9, [r9 + 0x38]
    test eax, eax
    jns .Lpol_have_q
    mov eax, dword ptr [r9 + 0x5C]
    cmp eax, 0x9C4
    jg .Lpol_set_bit
.Lpol_have_q:
    cmp dword ptr [r9 + 0x50], -1
    je .Lpol_set_bit
    inc rcx
    add rbx, 0x10
    cmp rcx, r8
    jl .Lpol_mat_loop
.Lpol_clear_bit:
    mov rcx, [r15 + 8]
    mov rax, rsi
    shr rax, 5
    and ebp, 0x1F
    mov r8d, dword ptr [rcx + rax*4]
    btr r8d, ebp
    mov dword ptr [rcx + rax*4], r8d
    inc rsi
    add rdi, 0x198
    cmp rsi, r14
    jb .Lpol_loop
    jmp qword ptr [rip + pol_exit_slot]
.Lpol_set_bit:
    mov rcx, [r15 + 8]
    mov rax, rsi
    shr rax, 5
    and ebp, 0x1F
    mov r8d, dword ptr [rcx + rax*4]
    bts r8d, ebp
    mov dword ptr [rcx + rax*4], r8d
    inc rsi
    add rdi, 0x198
    cmp rsi, r14
    jb .Lpol_loop
    jmp qword ptr [rip + pol_exit_slot]
    .balign 8, 0x90
pol_global_slot:
    .quad 0
pol_pptr_slot:
    .quad 0
pol_exit_slot:
    .quad 0
per_obj_lights_end:
