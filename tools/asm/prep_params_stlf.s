.intel_syntax noprefix
.text
# W3b-PrepParams: 8 pure in-place STLF-elimination replacements in
#   UnityPlayer!PrepareValueParameters<FullParameterPreparer>       (4 loops: float/int/vector/matrix)
#   UnityPlayer!PrepareValueParameters<OverridingParameterPreparer> (4 loops: float/int/vector/matrix)
#
# Why:
#   MSVC lowered packed 32-bit param header structs { uint16 index|flag; uint16 count; } into two
#   separate 16-bit stack stores immediately followed by a 32-bit stack load (2B+2B -> 4B STLF stall,
#   ~15-20 cycles per shader parameter). In OverridingParameterPreparer, MSVC also emitted two 32-bit
#   stores to [rsp+0x20]/[rsp+0x24] immediately followed by a 64-bit load of [rsp+0x20] just to read
#   back edx (4B+4B -> 8B STLF stall) plus a redundant [rsp+0x30] stack round-trip.
#
# Safety:
#   Every one of the 8 ranges is straight-line code with 0 call instructions and 0 interior jump
#   targets, replaced exact-length in-place with baseline SSE2/x64 instructions via EngineFixesPatchBytesSafe.
#
# Target build: Unity 2022.3.43f1 (UnityPlayer_Win64_player_mono_x64.pdb id BD9605D7A8BC4F21AF766D4707334ADC1).

.globl prep_full_float, prep_full_float_end
.globl prep_full_int, prep_full_int_end
.globl prep_full_vecmat, prep_full_vecmat_end
.globl prep_ovr_float, prep_ovr_float_end
.globl prep_ovr_int, prep_ovr_int_end
.globl prep_ovr_vecmat, prep_ovr_vecmat_end

# 1. FullParameterPreparer float loop: RVA 0x707E13..0x707E30 (30 bytes exact)
#    In : eax = zero-ext r15w, ebx = count (low16 in bx), r12 = vec.size, r14w = avail count
#    Out: r14w = min(r14w, bx), rdi = r12 + 4, [rbp-0x69] = (bx<<16) | (ax & 0x7FFF)
#    Dead at exit: rax, rcx, flags
prep_full_float:
    cmp bx, r14w
    cmovb r14w, bx
    lea rdi, [r12 + 4]
    and eax, 0x7FFF
    mov ecx, ebx
    shl ecx, 16
    or eax, ecx
    mov dword ptr [rbp - 0x69], eax
    .fill 30 - (. - prep_full_float), 1, 0x90
prep_full_float_end:

.balign 16, 0x90
# 2. FullParameterPreparer int loop: RVA 0x70805A..0x70806D (20 bytes exact)
#    In : r14w = param index, ebx = count (low16 in bx)
#    Out: [rbp-0x69] = (bx<<16) | (r14w | 0x8000)
#    Dead at exit: rax, rcx, flags
prep_full_int:
    movzx eax, r14w
    mov ecx, ebx
    shl ecx, 16
    or eax, 0x8000
    or eax, ecx
    mov dword ptr [rbp - 0x69], eax
    .fill 20 - (. - prep_full_int), 1, 0x90
prep_full_int_end:

.balign 16, 0x90
# 3 & 4. FullParameterPreparer vector loop (RVA 0x7081AF..0x7081D5) and matrix loop
#        (RVA 0x7082F7..0x70831D), byte-identical 39 bytes exact.
#    In : ax = count, r12d = movzx ax, r14w = param index, ecx = 0x7FFF, xmm2 = {ptr, off, avail}
#    Out: r15 = zero-ext avail min ax (low16 = min(avail16, ax), upper 48 bits preserved as 0),
#         [rbp+0x5F] = (r12w<<16) | (r14w & 0x7FFF)
#    Dead at exit: rax, rcx, xmm2, flags
prep_full_vecmat:
    psrldq xmm2, 12
    movd r15d, xmm2
    cmp ax, r15w
    cmovb r15w, ax
    movzx eax, r14w
    and eax, ecx
    mov ecx, r12d
    shl ecx, 16
    or eax, ecx
    mov dword ptr [rbp + 0x5F], eax
    .byte 0x0F, 0x1F, 0x00
    .fill 39 - (. - prep_full_vecmat), 1, 0x90
prep_full_vecmat_end:

.balign 16, 0x90
# 5. OverridingParameterPreparer float loop: RVA 0x70878C..0x7087D4 (73 bytes exact)
#    In : rdi = dst vector*, edx = sheet avail count (0..0xFFFFF), esi = req count,
#         r14w = param index, ecx = 0x7FFF
#    Out: r15 = [rdi+0x10], rbp = r15+4, si = min(req==0?1:req, dx),
#         [rsp+0x98] = (si<<16) | (r14w & 0x7FFF), rax = [rdi+0x18] >> 1
#    Dead at exit: rcx, flags (edx untouched; [rsp+0x30] dead)
prep_ovr_float:
    mov r15, [rdi + 0x10]
    test esi, esi
    mov eax, 1
    cmove si, ax
    lea rbp, [r15 + 4]
    cmp dx, si
    cmovb si, dx
    movzx eax, r14w
    and eax, ecx
    mov ecx, esi
    shl ecx, 16
    or eax, ecx
    mov dword ptr [rsp + 0x98], eax
    mov rax, [rdi + 0x18]
    shr rax, 1
    .byte 0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00
    .byte 0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00
    .byte 0x66, 0x90
    .fill 73 - (. - prep_ovr_float), 1, 0x90
prep_ovr_float_end:

.balign 16, 0x90
# 6. OverridingParameterPreparer int loop: RVA 0x708918..0x70895F (72 bytes exact)
#    In : rdi = dst vector*, edx = sheet avail count, ebp = req count, si = param index, ecx = 0x8000
#    Out: r15 = [rdi+0x10], r14 = r15+4, bp = min(req==0?1:req, dx),
#         [rsp+0x98] = (bp<<16) | (si | 0x8000), rax = [rdi+0x18] >> 1
#    Dead at exit: rcx, flags
prep_ovr_int:
    mov r15, [rdi + 0x10]
    test ebp, ebp
    mov eax, 1
    cmove bp, ax
    lea r14, [r15 + 4]
    cmp dx, bp
    cmovb bp, dx
    movzx eax, si
    or eax, ecx
    mov ecx, ebp
    shl ecx, 16
    or eax, ecx
    mov dword ptr [rsp + 0x98], eax
    mov rax, [rdi + 0x18]
    shr rax, 1
    .byte 0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00
    .byte 0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00
    .byte 0x66, 0x90
    .fill 72 - (. - prep_ovr_int), 1, 0x90
prep_ovr_int_end:

.balign 16, 0x90
# 7 & 8. OverridingParameterPreparer vector loop (RVA 0x708A6C..0x708AB3) and matrix loop
#        (RVA 0x708BC8..0x708C0F), byte-identical 72 bytes exact.
#    In : rdi = dst vector*, edx = sheet avail count, ebp = req count, si = param index, ecx = 0x7FFF
#    Out: r15 = [rdi+0x10], r14 = r15+4, bp = min(req==0?1:req, dx),
#         [rsp+0xA0] = (bp<<16) | (si & 0x7FFF), rax = [rdi+0x18] >> 1
#    Dead at exit: rcx, flags
prep_ovr_vecmat:
    mov r15, [rdi + 0x10]
    test ebp, ebp
    mov eax, 1
    cmove bp, ax
    lea r14, [r15 + 4]
    cmp dx, bp
    cmovb bp, dx
    movzx eax, si
    and eax, ecx
    mov ecx, ebp
    shl ecx, 16
    or eax, ecx
    mov dword ptr [rsp + 0xA0], eax
    mov rax, [rdi + 0x18]
    shr rax, 1
    .byte 0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00
    .byte 0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00
    .byte 0x66, 0x90
    .fill 72 - (. - prep_ovr_vecmat), 1, 0x90
prep_ovr_vecmat_end:
