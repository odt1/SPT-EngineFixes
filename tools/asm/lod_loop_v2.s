.intel_syntax noprefix
.text
# Wave 6B: Replacement v2 for the perspective loop of LODGroupManager::CalculateLODMasks
# (RVA 0x4FC7C0 -> back_slot RVA 0x4FC872) in UnityPlayer.dll 2022.3.43f1
# (PDB id BD9605D7A8BC4F21AF766D4707334ADC1).
#
# Entered by jmp with Unity's perspective loop state:
#   rsi        = LODGroupManager* (slots array at [rsi+0x08], 0x68 bytes/slot; maxLod at [rsi+0x2c])
#   r12        = LODParameters* (camera position floats at [r12+0x04], [r12+0x08], [r12+0x0c])
#   rbx        = group index (starts at 1)
#   r14        = group count
#   rdi        = rbx * 0x68 (byte offset into slots)
#   rbp        = &fades[rbx]
#   [rsp+0xa8] = masks base pointer (uint8_t*)
#   r15b       = maximum-LOD mask (1 << min(maxLod, 7))
#   xmm6       = distance scale squared (mulss xmm6, xmm6 at 0x4FC798)
#   xmm7       = fade parameter (fadeTime / fadeTransitionWidth)
#   r13        = scratch (already saved at [rsp+0x98] by 0x4FC7A5, restored at 0x4FC872)
#   [rsp+0x38..0x3f] = unused 8-byte alignment slot in CalculateLODMasks's stack frame
#     (between arg 7 at [rsp+0x30] and saved xmm7 at [rsp+0x40]; never touched by
#      CalculateLODMask 0x4FC400 or sqrt_slot 0x18343FC). Used here to spill active_mask
#      at [rsp+0x38] across slow calls and hoisted (counter & 255) at [rsp+0x3c].
#
# Preserves rsp (zero stack shift), xmm6..xmm15 (only xmm0..xmm5 / ymm0..ymm5 used),
# and rsi, r12, r14, r15. rbx, rbp, rdi, r13 are restored by CalculateLODMasks at 0x4FC872.
#
# Key design choices in EngineFixes UnityLodLoopV2Patch:
# 1. Hoists 0x80 vector mask, [rsp+0xa8] masks base, [rsi+0x08] slots base, camera pos
#    {camX, camY, camZ, 0}, and 1/256 pass counter once before the loop (reloaded after slow calls).
# 2. Aligns the vector loop to 32 (AVX2) / 16 (SSE2) so no chunk ever straddles an 8192-group
#    refresh block boundary (8192 = 256*32 = 512*16). Refresh cadence is 1/256:
#    ((idx >> 13) & 255) == (counter & 255).
# 3. Outer skip processes 32 bytes/iter (AVX2: vpcmpeqb + vpmovmskb + xor -1) or 16 bytes/iter
#    (SSE2: pcmpeqb + pmovmskb + xor 0xffff), then walks ONLY active set bits with bsf + clear
#    lowest bit and issues prefetcht0 on the next active slot's two cache lines when available.
# 4. Inlines a sqrt-free CalculateLODMask fast path for forced groups, non-animated culled groups,
#    and LODFadeMode.None active groups (zero sqrtss, zero call), falling back to sqrt_slot /
#    sqrtss + mask_slot (with vzeroupper in AVX2) for percentage/SpeedTree/animated fades,
#    negative dist2, or any NaN input.
#
# Patch site: exact 19 bytes at RVA 0x4FC7C0 -> E9 rel32 (5B) + 14 nops.
# Address slots per routine (filled at runtime):
#   *_back_slot = RVA 0x4FC872
#   *_mask_slot = RVA 0x4FC400 (LODGroupManager::CalculateLODMask)
#   *_sqrt_slot = RVA 0x18343FC (CRT sqrtf negative-input helper)
#   *_cell_slot = writable 16-byte LodGroupNative BitsetControl block:
#                 [+0x00] uint32 passCounter (atomically incremented via lock xadd)
#                 [+0x04] uint32 bitCapacity (slot bits covered by bitsPtr; multiple of 256, 0 = inactive)
#                 [+0x08] uint8_t* bitsPtr   (out-of-band forced-cull bitset; bit i == 1 iff force-culled by us)

.globl lod_loop_v2_avx2, lod_loop_v2_avx2_end
.globl lod_loop_v2_avx2_back_slot, lod_loop_v2_avx2_mask_slot
.globl lod_loop_v2_avx2_sqrt_slot, lod_loop_v2_avx2_cell_slot

.globl lod_loop_v2_sse2, lod_loop_v2_sse2_end
.globl lod_loop_v2_sse2_back_slot, lod_loop_v2_sse2_mask_slot
.globl lod_loop_v2_sse2_sqrt_slot, lod_loop_v2_sse2_cell_slot

# ==============================================================================
# Routine 1: AVX2 + OSXSAVE (32 bytes/iter fast skip, VEX-clean, vzeroupper on exits/calls)
# ==============================================================================
lod_loop_v2_avx2:
    mov       rax, qword ptr [rip + lod_loop_v2_avx2_cell_slot]
    mov       edx, 1
    lock xadd dword ptr [rax], edx
    inc       edx
    mov       dword ptr [rsp + 0x3c], edx

    cmp       rbx, r14
    jae       .La_done_novex

    mov       r8, qword ptr [rsp + 0xa8]
    mov       r10, qword ptr [rsi + 8]
    vmovsd    xmm4, qword ptr [r12 + 4]
    vmovss    xmm0, dword ptr [r12 + 0xc]
    vmovlhps  xmm4, xmm4, xmm0
    mov       eax, 0x80808080
    vmovd     xmm5, eax
    vpbroadcastd ymm5, xmm5

.La_main_loop:
    cmp       rbx, r14
    jae       .La_done
    test      bl, 31
    jnz       .La_scalar

.La_chunk32:
    lea       rax, [rbx + 32]
    cmp       rax, r14
    ja        .La_scalar

    mov       eax, ebx
    shr       eax, 13
    cmp       al, byte ptr [rsp + 0x3c]
    je        .La_refresh32

    mov       rdx, qword ptr [rip + lod_loop_v2_avx2_cell_slot]
    mov       ecx, dword ptr [rdx + 4]
    lea       rax, [rbx + 32]
    cmp       rax, rcx
    ja        .La_refresh32
    mov       rdx, qword ptr [rdx + 8]
    test      rdx, rdx
    jz        .La_refresh32
    mov       rcx, rbx
    shr       rcx, 3
    mov       eax, dword ptr [rdx + rcx]
    test      eax, eax
    jz        .La_refresh32

    vpcmpeqb  ymm0, ymm5, ymmword ptr [r8 + rbx]
    vpmovmskb r11d, ymm0
    and       r11d, eax
    xor       r11d, -1
    jz        .La_skip32
    jmp       .La_bit_loop

.La_refresh32:
    or        r11d, -1

.La_bit_loop:
    bsf       eax, r11d
    lea       ecx, [r11 - 1]
    and       r11d, ecx
    jz        .La_no_pf
    bsf       ecx, r11d
    imul      rcx, rcx, 0x68
    add       rcx, rdi
    prefetcht0 [r10 + rcx]
    prefetcht0 [r10 + rcx + 0x40]
.La_no_pf:
    lea       rdx, [rbp + rax*4]
    lea       r9, [rbx + rax]
    add       r9, r8
    imul      rax, rax, 0x68
    add       rax, rdi
    lea       r13, [r10 + rax]
    jmp       .La_eval_slot

.La_skip32:
    add       rbx, 32
    add       rbp, 128
    add       rdi, 32 * 0x68
    jmp       .La_chunk32

.La_scalar:
    cmp       rbx, r14
    jae       .La_done
    lea       r9, [r8 + rbx]
    cmp       byte ptr [r9], 0x80
    jne       .La_scalar_eval
    mov       eax, ebx
    shr       eax, 13
    cmp       al, byte ptr [rsp + 0x3c]
    je        .La_scalar_eval
    mov       rdx, qword ptr [rip + lod_loop_v2_avx2_cell_slot]
    mov       ecx, dword ptr [rdx + 4]
    cmp       rbx, rcx
    jae       .La_scalar_eval
    mov       rdx, qword ptr [rdx + 8]
    test      rdx, rdx
    jz        .La_scalar_eval
    mov       rcx, rbx
    shr       rcx, 3
    movzx     eax, byte ptr [rdx + rcx]
    mov       ecx, ebx
    and       ecx, 7
    bt        eax, ecx
    jc        .La_next1
.La_scalar_eval:
    lea       r13, [r10 + rdi]
    mov       rdx, rbp
    xor       r11d, r11d

.La_eval_slot:
    movzx     ecx, byte ptr [r13 + 0x60]
    test      cl, cl
    jz        .La_not_forced
    mov       byte ptr [r9], cl
    mov       dword ptr [rdx], 0
    jmp       .La_slot_done

.La_not_forced:
    vmovups   xmm0, xmmword ptr [r13]
    vsubps    xmm0, xmm0, xmm4
    vmulps    xmm0, xmm0, xmm0
    vshufps   xmm1, xmm0, xmm0, 1
    vmovhlps  xmm2, xmm0, xmm0
    vaddss    xmm0, xmm0, xmm1
    vaddss    xmm2, xmm0, xmm2
    vmulss    xmm2, xmm2, xmm6

    vxorps    xmm0, xmm0, xmm0
    vucomiss  xmm0, xmm2
    jp        .La_call_slow_sqrt
    ja        .La_call_slow_neg

    mov       ecx, dword ptr [rsi + 0x2c]
    mov       eax, dword ptr [r13 + 0x14]
    vmovss    xmm1, dword ptr [r13 + 0x10]
    vucomiss  xmm1, xmm0
    jp        .La_maxdist_nan
    jbe       .La_culled
    vmulss    xmm1, xmm1, xmm1
    vucomiss  xmm2, xmm1
    jae       .La_culled
    cmp       ecx, eax
    jae       .La_culled
    jmp       .La_active_lod

.La_maxdist_nan:
    cmp       ecx, eax
    jae       .La_culled
    jmp       .La_call_slow_sqrt

.La_culled:
    test      eax, eax
    jz        .La_write_zero
    cmp       eax, 8
    jae       .La_write_zero
    mov       ecx, dword ptr [r13 + rax*4 + 0x34]
    and       ecx, -3
    cmp       ecx, 0x80000001
    je        .La_call_slow_sqrt

.La_write_zero:
    mov       byte ptr [r9], 0
    mov       dword ptr [rdx], 0
    jmp       .La_slot_done

.La_active_lod:
    movzx     eax, r15b
.La_lod_loop:
    vmovss    xmm1, dword ptr [r13 + rcx*4 + 0x18]
    vucomiss  xmm1, xmm0
    jp        .La_call_slow_sqrt
    jbe       .La_lod_next
    vmulss    xmm1, xmm1, xmm1
    vucomiss  xmm2, xmm1
    jb        .La_lod_found
.La_lod_next:
    add       al, al
    inc       ecx
    cmp       ecx, dword ptr [r13 + 0x14]
    jb        .La_lod_loop
    jmp       .La_write_zero

.La_lod_found:
    cmp       dword ptr [r13 + rcx*4 + 0x38], 0
    jne       .La_call_slow_sqrt
    mov       byte ptr [r9], al
    mov       dword ptr [rdx], 0
    jmp       .La_slot_done

.La_call_slow_neg:
    mov       qword ptr [rsp + 0x28], r9
    mov       qword ptr [rsp + 0x30], rdx
    mov       dword ptr [rsp + 0x38], r11d
    vmovaps   xmm0, xmm2
    vzeroupper
    call      qword ptr [rip + lod_loop_v2_avx2_sqrt_slot]
    jmp       .La_call_mask

.La_call_slow_sqrt:
    mov       qword ptr [rsp + 0x28], r9
    mov       qword ptr [rsp + 0x30], rdx
    mov       dword ptr [rsp + 0x38], r11d
    vxorps    xmm0, xmm0, xmm0
    vsqrtss   xmm0, xmm0, xmm2
    vzeroupper

.La_call_mask:
    mov       r8d, dword ptr [rsi + 0x2c]
    movzx     r9d, r15b
    movaps    xmm1, xmm0
    mov       rcx, r13
    movss     dword ptr [rsp + 0x20], xmm7
    call      qword ptr [rip + lod_loop_v2_avx2_mask_slot]

    mov       r11d, dword ptr [rsp + 0x38]
    mov       r8, qword ptr [rsp + 0xa8]
    mov       r10, qword ptr [rsi + 8]
    vmovsd    xmm4, qword ptr [r12 + 4]
    vmovss    xmm0, dword ptr [r12 + 0xc]
    vmovlhps  xmm4, xmm4, xmm0
    mov       eax, 0x80808080
    vmovd     xmm5, eax
    vpbroadcastd ymm5, xmm5

.La_slot_done:
    test      r11d, r11d
    jnz       .La_bit_loop
    test      bl, 31
    jnz       .La_next1
    lea       rax, [rbx + 32]
    cmp       rax, r14
    ja        .La_next1
    add       rbx, 32
    add       rbp, 128
    add       rdi, 32 * 0x68
    jmp       .La_chunk32

.La_next1:
    inc       rbx
    add       rbp, 4
    add       rdi, 0x68
    jmp       .La_main_loop

.La_done:
    vzeroupper
.La_done_novex:
    jmp       qword ptr [rip + lod_loop_v2_avx2_back_slot]

.balign 8, 0x90
lod_loop_v2_avx2_back_slot:
    .quad 0
lod_loop_v2_avx2_mask_slot:
    .quad 0
lod_loop_v2_avx2_sqrt_slot:
    .quad 0
lod_loop_v2_avx2_cell_slot:
    .quad 0
lod_loop_v2_avx2_end:

# ==============================================================================
# Routine 2: Baseline x86-64 / SSE2 fallback (16 bytes/iter, zero AVX/AVX2/SSE4/BMI)
# ==============================================================================
.balign 16, 0x90
lod_loop_v2_sse2:
    mov       rax, qword ptr [rip + lod_loop_v2_sse2_cell_slot]
    mov       edx, 1
    lock xadd dword ptr [rax], edx
    inc       edx
    mov       dword ptr [rsp + 0x3c], edx

    cmp       rbx, r14
    jae       .Ls_done

    mov       r8, qword ptr [rsp + 0xa8]
    mov       r10, qword ptr [rsi + 8]
    movsd     xmm4, qword ptr [r12 + 4]
    movss     xmm0, dword ptr [r12 + 0xc]
    movlhps   xmm4, xmm0
    mov       eax, 0x80808080
    movd      xmm5, eax
    pshufd    xmm5, xmm5, 0

.Ls_main_loop:
    cmp       rbx, r14
    jae       .Ls_done
    test      bl, 15
    jnz       .Ls_scalar

.Ls_chunk16:
    lea       rax, [rbx + 16]
    cmp       rax, r14
    ja        .Ls_scalar

    mov       eax, ebx
    shr       eax, 13
    cmp       al, byte ptr [rsp + 0x3c]
    je        .Ls_refresh16

    mov       rdx, qword ptr [rip + lod_loop_v2_sse2_cell_slot]
    mov       ecx, dword ptr [rdx + 4]
    lea       rax, [rbx + 16]
    cmp       rax, rcx
    ja        .Ls_refresh16
    mov       rdx, qword ptr [rdx + 8]
    test      rdx, rdx
    jz        .Ls_refresh16
    mov       rcx, rbx
    shr       rcx, 3
    movzx     eax, word ptr [rdx + rcx]
    test      eax, eax
    jz        .Ls_refresh16

    movdqu    xmm0, xmmword ptr [r8 + rbx]
    pcmpeqb   xmm0, xmm5
    pmovmskb  r11d, xmm0
    and       r11d, eax
    xor       r11d, 0xffff
    jz        .Ls_skip16
    jmp       .Ls_bit_loop

.Ls_refresh16:
    mov       r11d, 0xffff

.Ls_bit_loop:
    bsf       eax, r11d
    lea       ecx, [r11 - 1]
    and       r11d, ecx
    jz        .Ls_no_pf
    bsf       ecx, r11d
    imul      rcx, rcx, 0x68
    add       rcx, rdi
    prefetcht0 [r10 + rcx]
    prefetcht0 [r10 + rcx + 0x40]
.Ls_no_pf:
    lea       rdx, [rbp + rax*4]
    lea       r9, [rbx + rax]
    add       r9, r8
    imul      rax, rax, 0x68
    add       rax, rdi
    lea       r13, [r10 + rax]
    jmp       .Ls_eval_slot

.Ls_skip16:
    add       rbx, 16
    add       rbp, 64
    add       rdi, 16 * 0x68
    jmp       .Ls_chunk16

.Ls_scalar:
    cmp       rbx, r14
    jae       .Ls_done
    lea       r9, [r8 + rbx]
    cmp       byte ptr [r9], 0x80
    jne       .Ls_scalar_eval
    mov       eax, ebx
    shr       eax, 13
    cmp       al, byte ptr [rsp + 0x3c]
    je        .Ls_scalar_eval
    mov       rdx, qword ptr [rip + lod_loop_v2_sse2_cell_slot]
    mov       ecx, dword ptr [rdx + 4]
    cmp       rbx, rcx
    jae       .Ls_scalar_eval
    mov       rdx, qword ptr [rdx + 8]
    test      rdx, rdx
    jz        .Ls_scalar_eval
    mov       rcx, rbx
    shr       rcx, 3
    movzx     eax, byte ptr [rdx + rcx]
    mov       ecx, ebx
    and       ecx, 7
    bt        eax, ecx
    jc        .Ls_next1
.Ls_scalar_eval:
    lea       r13, [r10 + rdi]
    mov       rdx, rbp
    xor       r11d, r11d

.Ls_eval_slot:
    movzx     ecx, byte ptr [r13 + 0x60]
    test      cl, cl
    jz        .Ls_not_forced
    mov       byte ptr [r9], cl
    mov       dword ptr [rdx], 0
    jmp       .Ls_slot_done

.Ls_not_forced:
    movups    xmm0, xmmword ptr [r13]
    subps     xmm0, xmm4
    mulps     xmm0, xmm0
    movaps    xmm1, xmm0
    shufps    xmm1, xmm1, 1
    movaps    xmm2, xmm0
    addss     xmm2, xmm1
    movhlps   xmm1, xmm0
    addss     xmm2, xmm1
    mulss     xmm2, xmm6

    xorps     xmm0, xmm0
    ucomiss   xmm0, xmm2
    jp        .Ls_call_slow_sqrt
    ja        .Ls_call_slow_neg

    mov       ecx, dword ptr [rsi + 0x2c]
    mov       eax, dword ptr [r13 + 0x14]
    movss     xmm1, dword ptr [r13 + 0x10]
    ucomiss   xmm1, xmm0
    jp        .Ls_maxdist_nan
    jbe       .Ls_culled
    mulss     xmm1, xmm1
    ucomiss   xmm2, xmm1
    jae       .Ls_culled
    cmp       ecx, eax
    jae       .Ls_culled
    jmp       .Ls_active_lod

.Ls_maxdist_nan:
    cmp       ecx, eax
    jae       .Ls_culled
    jmp       .Ls_call_slow_sqrt

.Ls_culled:
    test      eax, eax
    jz        .Ls_write_zero
    cmp       eax, 8
    jae       .Ls_write_zero
    mov       ecx, dword ptr [r13 + rax*4 + 0x34]
    and       ecx, -3
    cmp       ecx, 0x80000001
    je        .Ls_call_slow_sqrt

.Ls_write_zero:
    mov       byte ptr [r9], 0
    mov       dword ptr [rdx], 0
    jmp       .Ls_slot_done

.Ls_active_lod:
    movzx     eax, r15b
.Ls_lod_loop:
    movss     xmm1, dword ptr [r13 + rcx*4 + 0x18]
    ucomiss   xmm1, xmm0
    jp        .Ls_call_slow_sqrt
    jbe       .Ls_lod_next
    mulss     xmm1, xmm1
    ucomiss   xmm2, xmm1
    jb        .Ls_lod_found
.Ls_lod_next:
    add       al, al
    inc       ecx
    cmp       ecx, dword ptr [r13 + 0x14]
    jb        .Ls_lod_loop
    jmp       .Ls_write_zero

.Ls_lod_found:
    cmp       dword ptr [r13 + rcx*4 + 0x38], 0
    jne       .Ls_call_slow_sqrt
    mov       byte ptr [r9], al
    mov       dword ptr [rdx], 0
    jmp       .Ls_slot_done

.Ls_call_slow_neg:
    mov       qword ptr [rsp + 0x28], r9
    mov       qword ptr [rsp + 0x30], rdx
    mov       dword ptr [rsp + 0x38], r11d
    movaps    xmm0, xmm2
    call      qword ptr [rip + lod_loop_v2_sse2_sqrt_slot]
    jmp       .Ls_call_mask

.Ls_call_slow_sqrt:
    mov       qword ptr [rsp + 0x28], r9
    mov       qword ptr [rsp + 0x30], rdx
    mov       dword ptr [rsp + 0x38], r11d
    xorps     xmm0, xmm0
    sqrtss    xmm0, xmm2

.Ls_call_mask:
    mov       r8d, dword ptr [rsi + 0x2c]
    movzx     r9d, r15b
    movaps    xmm1, xmm0
    mov       rcx, r13
    movss     dword ptr [rsp + 0x20], xmm7
    call      qword ptr [rip + lod_loop_v2_sse2_mask_slot]

    mov       r11d, dword ptr [rsp + 0x38]
    mov       r8, qword ptr [rsp + 0xa8]
    mov       r10, qword ptr [rsi + 8]
    movsd     xmm4, qword ptr [r12 + 4]
    movss     xmm0, dword ptr [r12 + 0xc]
    movlhps   xmm4, xmm0
    mov       eax, 0x80808080
    movd      xmm5, eax
    pshufd    xmm5, xmm5, 0

.Ls_slot_done:
    test      r11d, r11d
    jnz       .Ls_bit_loop
    test      bl, 15
    jnz       .Ls_next1
    lea       rax, [rbx + 16]
    cmp       rax, r14
    ja        .Ls_next1
    add       rbx, 16
    add       rbp, 64
    add       rdi, 16 * 0x68
    jmp       .Ls_chunk16

.Ls_next1:
    inc       rbx
    add       rbp, 4
    add       rdi, 0x68
    jmp       .Ls_main_loop

.Ls_done:
    jmp       qword ptr [rip + lod_loop_v2_sse2_back_slot]

.balign 8, 0x90
lod_loop_v2_sse2_back_slot:
    .quad 0
lod_loop_v2_sse2_mask_slot:
    .quad 0
lod_loop_v2_sse2_sqrt_slot:
    .quad 0
lod_loop_v2_sse2_cell_slot:
    .quad 0
lod_loop_v2_sse2_end:
