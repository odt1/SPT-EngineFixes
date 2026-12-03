.intel_syntax noprefix
.text
# W3b-S8: Trampoline-cave SIMD + branchless replacement for UnityPlayer!ShaderPropertySheet::FindPropertyIndex
# (entry trampoline at RVA 0x46E10..0x46E20, 17 bytes exact, zero calls in patched entry).
#
# Windows x64 ABI + MSVC /LTCG contract (verified across all 452 call sites / 255 callers in UnityPlayer.dll):
#   rcx = const ShaderPropertySheet* this
#   edx = int32_t nameId (signed 32-bit property ID)
#   r8d = int32_t type (sign-extended index into [this+0x70+type*8 .. this+0x78+type*8])
#   returns int32_t index into [this+0x10] (first matching element if duplicates exist), or -1.
#   Preserves ALL Win64 callee-saved regs PLUS rdx and xmm0..xmm15 (vanilla FindPropertyIndex is
#   integer-only; LTCG callers such as UI::Canvas::BatchRequiresClipping rely on xmm1 preservation,
#   and >=6 callers rely on rdx preservation). SIMD paths (len >= 4) spill xmm0/xmm1 into the
#   caller's 32-byte home space [rsp+0x08..0x27] and restore them before every return (after vzeroupper).
#
# Pure leaf caves (zero stack frame, zero callee-saved registers touched; clobbers only volatile
# rax, rcx, r8..r11):
# - find_prop_avx2:
#     len <= 0  : immediate -1 (zero xmm spill)
#     len 1..3  : direct linear compares (zero loop, zero SIMD, zero xmm spill, zero vzeroupper)
#     len 4..7  : 2-load overlapping 4-wide SSE2 scan (zero vzeroupper)
#     len > 32  : branchless cmov lower_bound narrowing into [16, 32], then AVX2 finish
#     len 8..32 : 8-wide vpcmpeqd+vpmovmskb+bsf with overlapping last-8 tail (1..4 loads, vzeroupper)
# - find_prop_sse2 (baseline x86-64 fallback):
#     len <= 0  : immediate -1 (zero xmm spill)
#     len 1..3  : direct linear compares (zero xmm spill)
#     len > 16  : branchless cmov lower_bound narrowing into [8, 16], then SSE2 finish
#     len 4..16 : 4-wide pcmpeqd+pmovmskb+bsf with overlapping last-4 tail (1..4 loads)
#
# Target build: Unity 2022.3.43f1 (UnityPlayer_Win64_player_mono_x64.pdb id BD9605D7A8BC4F21AF766D4707334ADC1).
# Runs on MainThread, RenderThread, and JobWorkers: patched via EngineFixesPatchBytesSafe.

.globl find_prop_avx2, find_prop_avx2_end
.globl find_prop_sse2, find_prop_sse2_end

find_prop_avx2:
    movsxd rax, r8d
    mov r10, [rcx + 0x10]
    mov r8, [rcx + rax*8 + 0x70]
    mov r9, [rcx + rax*8 + 0x78]
    sub r9, r8
    jle .La_nf
    lea rcx, [r10 + r8*4]
    cmp r9, 4
    jae .La_ge4
    cmp dword ptr [rcx], edx
    je .La_ret0
    cmp r9, 1
    je .La_nf
    cmp dword ptr [rcx + 4], edx
    je .La_ret1
    cmp r9, 2
    je .La_nf
    cmp dword ptr [rcx + 8], edx
    je .La_ret2
.La_nf:
    or eax, -1
    ret
.La_ret0:
    mov eax, r8d
    ret
.La_ret1:
    lea eax, [r8 + 1]
    ret
.La_ret2:
    lea eax, [r8 + 2]
    ret
.La_ge4:
    cmp r9, 8
    jae .La_ge8
    movdqu [rsp + 0x08], xmm0
    movdqu [rsp + 0x18], xmm1
    movd xmm0, edx
    pshufd xmm0, xmm0, 0
    movdqu xmm1, [rcx]
    pcmpeqd xmm1, xmm0
    pmovmskb eax, xmm1
    test eax, eax
    jnz .La_found_sse
    lea rcx, [rcx + r9*4 - 16]
    movdqu xmm1, [rcx]
    pcmpeqd xmm1, xmm0
    pmovmskb eax, xmm1
    test eax, eax
    jz .La_nf_xmm
.La_found_sse:
    bsf eax, eax
    movdqu xmm0, [rsp + 0x08]
    movdqu xmm1, [rsp + 0x18]
    add rcx, rax
    sub rcx, r10
    shr rcx, 2
    mov eax, ecx
    ret
.La_ge8:
    cmp r9, 32
    jbe .La_avx8
.La_narrow:
    mov rax, r9
    shr rax, 1
    sub r9, rax
    lea r8, [rcx + rax*4]
    cmp dword ptr [r8 - 4], edx
    cmovl rcx, r8
    cmovge r9, rax
    cmp r9, 32
    ja .La_narrow
.La_avx8:
    movdqu [rsp + 0x08], xmm0
    movdqu [rsp + 0x18], xmm1
    lea r11, [rcx + r9*4 - 32]
    vmovd xmm0, edx
    vpbroadcastd ymm0, xmm0
.La_loop8:
    vpcmpeqd ymm1, ymm0, [rcx]
    vpmovmskb eax, ymm1
    test eax, eax
    jnz .La_found_avx
    cmp rcx, r11
    je .La_nf_vz
    add rcx, 32
    cmp rcx, r11
    cmova rcx, r11
    jmp .La_loop8
.La_found_avx:
    bsf eax, eax
    vzeroupper
    movdqu xmm0, [rsp + 0x08]
    movdqu xmm1, [rsp + 0x18]
    add rcx, rax
    sub rcx, r10
    shr rcx, 2
    mov eax, ecx
    ret
.La_nf_vz:
    vzeroupper
.La_nf_xmm:
    movdqu xmm0, [rsp + 0x08]
    movdqu xmm1, [rsp + 0x18]
    or eax, -1
    ret
find_prop_avx2_end:

.balign 16, 0x90
find_prop_sse2:
    movsxd rax, r8d
    mov r10, [rcx + 0x10]
    mov r8, [rcx + rax*8 + 0x70]
    mov r9, [rcx + rax*8 + 0x78]
    sub r9, r8
    jle .Ls_nf
    lea rcx, [r10 + r8*4]
    cmp r9, 4
    jae .Ls_ge4
    cmp dword ptr [rcx], edx
    je .Ls_ret0
    cmp r9, 1
    je .Ls_nf
    cmp dword ptr [rcx + 4], edx
    je .Ls_ret1
    cmp r9, 2
    je .Ls_nf
    cmp dword ptr [rcx + 8], edx
    je .Ls_ret2
.Ls_nf:
    or eax, -1
    ret
.Ls_ret0:
    mov eax, r8d
    ret
.Ls_ret1:
    lea eax, [r8 + 1]
    ret
.Ls_ret2:
    lea eax, [r8 + 2]
    ret
.Ls_ge4:
    cmp r9, 16
    jbe .Ls_sse4
.Ls_narrow:
    mov rax, r9
    shr rax, 1
    sub r9, rax
    lea r8, [rcx + rax*4]
    cmp dword ptr [r8 - 4], edx
    cmovl rcx, r8
    cmovge r9, rax
    cmp r9, 16
    ja .Ls_narrow
.Ls_sse4:
    movdqu [rsp + 0x08], xmm0
    movdqu [rsp + 0x18], xmm1
    lea r11, [rcx + r9*4 - 16]
    movd xmm0, edx
    pshufd xmm0, xmm0, 0
.Ls_loop4:
    movdqu xmm1, [rcx]
    pcmpeqd xmm1, xmm0
    pmovmskb eax, xmm1
    test eax, eax
    jnz .Ls_found_sse
    cmp rcx, r11
    je .Ls_nf_xmm
    add rcx, 16
    cmp rcx, r11
    cmova rcx, r11
    jmp .Ls_loop4
.Ls_found_sse:
    bsf eax, eax
    movdqu xmm0, [rsp + 0x08]
    movdqu xmm1, [rsp + 0x18]
    add rcx, rax
    sub rcx, r10
    shr rcx, 2
    mov eax, ecx
    ret
.Ls_nf_xmm:
    movdqu xmm0, [rsp + 0x08]
    movdqu xmm1, [rsp + 0x18]
    or eax, -1
    ret
find_prop_sse2_end:
