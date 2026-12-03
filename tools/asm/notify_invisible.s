.intel_syntax noprefix
.text
# Replacement for the per-entry loop in EarlyUpdateRendererNotifyInvisibleRegistrator::Forward
# (RVA 0x5CCAE0). Walks every scene entry (vis bytes at [rbx+0xc8], nodes stride 0x18 at
# [rbx+0x88]): any entry whose byte is 2 gets renderer->OnBecameInvisible() (vtable +0xe0,
# this = node ? node - 0x38 : 0), then its (possibly mutated) byte is updated to (b & 1) << 1.
# Entered by jmp with: rbx = RendererScene*, rdi = 0 (index), r15 = count (> 0), r13 = 0,
# r14 = 0; caller already saved rsi, rdi, r13, r14 (restored at 0x5CCB26). Must preserve
# rbx, rbp, r12, r13, r15, and xmm6..xmm15; uses only volatile xmm0..xmm3 / ymm0..ymm3 and
# r14 as a callee-saved block limit across the virtual call.
# Two variants selected at assemble time via --defsym AVX2=0 (SSE2 baseline, 16 bytes/iter,
# default) or --defsym AVX2=1 (AVX2, 32 bytes/iter, requires CPUID AVX2 + OSXSAVE XMM/YMM
# check before installing). Both fast-skip all-zero chunks with zero writes (avoiding cache-line
# dirtying on already-invisible renderers), fall back to scalar per-entry work only for chunks
# containing a 2 byte, and vectorize (b & 1) << 1 for all other non-zero chunks. AVX2 emits
# vzeroupper on every exit path (before scalar callback blocks, tail, and loop exit).
# Patch site (UnityLoopPatches.NotifyInvisible): the 20 bytes at RVA 0x5CCAE0..0x5CCAF3
#   48 8B B3 C8 00 00 00   mov rsi,[rbx+0xc8]
#   80 3C 3E 02            cmp byte ptr [rsi+rdi],2
#   75 22                  jne 0x5CCB0F
#   48 8B 83 88 00 00 00   mov rax,[rbx+0x88]
# become jmp [rip+0] + this routine's address + 6 nops. Address slot, filled at runtime:
# back_slot = RVA 0x5CCB26 (register restores right after the loop).
# Unity 2022.3.43f1, UnityPlayer_Win64_player_mono_x64.pdb id BD9605D7A8BC4F21AF766D4707334ADC1.
# Assemble SSE2 with: as --64 --defsym AVX2=0 -o r.o notify_invisible.s (verify via notify_invisible_check.sh)
# Assemble AVX2 with: as --64 --defsym AVX2=1 -o r.o notify_invisible.s
.ifndef AVX2
.set AVX2, 0
.endif

cave:
.if AVX2
    lea rax, [rdi+32]
    cmp rax, r15
    ja tail
init:
    mov eax, 0x02020202
    vmovd xmm1, eax
    vpbroadcastd ymm1, xmm1
    vpsrld ymm2, ymm1, 1
    mov rsi, [rbx+0xc8]
loop32:
    lea rax, [rdi+32]
    cmp rax, r15
    ja tail_vzero
    vmovdqu ymm0, [rsi+rdi]
    vptest ymm0, ymm0
    jz advance32
    vpcmpeqb ymm3, ymm0, ymm1
    vpmovmskb eax, ymm3
    test eax, eax
    jnz block32
    vpand ymm0, ymm0, ymm2
    vpaddb ymm0, ymm0, ymm0
    vmovdqu [rsi+rdi], ymm0
advance32:
    add rdi, 32
    jmp loop32
block32:
    vzeroupper
    lea r14, [rdi+32]
    jmp one
tail_vzero:
    vzeroupper
.else
    lea rax, [rdi+16]
    cmp rax, r15
    ja tail
init:
    mov eax, 0x02020202
    movd xmm1, eax
    pshufd xmm1, xmm1, 0
    movdqa xmm2, xmm1
    psrld xmm2, 1
    mov rsi, [rbx+0xc8]
loop16:
    lea rax, [rdi+16]
    cmp rax, r15
    ja tail
    movdqu xmm0, [rsi+rdi]
    pxor xmm3, xmm3
    pcmpeqb xmm3, xmm0
    pmovmskb eax, xmm3
    cmp eax, 0xffff
    je advance16
    movdqa xmm3, xmm0
    pcmpeqb xmm3, xmm1
    pmovmskb eax, xmm3
    test eax, eax
    jnz block16
    pand xmm0, xmm2
    paddb xmm0, xmm0
    movdqu [rsi+rdi], xmm0
advance16:
    add rdi, 16
    jmp loop16
block16:
    lea r14, [rdi+16]
    jmp one
.endif
tail:
    cmp rdi, r15
    jae done
    mov r14, r15
one:
    mov rsi, [rbx+0xc8]
    cmp byte ptr [rsi+rdi], 2
    jne store
    mov rax, [rbx+0x88]
    lea rdx, [rdi+rdi*2]
    mov rcx, [rax+rdx*8]
    test rcx, rcx
    lea rdx, [rcx-0x38]
    cmove rdx, r13
    mov rcx, rdx
    mov rax, [rdx]
    call qword ptr [rax+0xe0]
    mov rsi, [rbx+0xc8]
store:
    movzx eax, byte ptr [rsi+rdi]
    and al, 1
    add al, al
    mov byte ptr [rsi+rdi], al
    inc rdi
    cmp rdi, r14
    jb one
.if AVX2
    lea rax, [rdi+32]
.else
    lea rax, [rdi+16]
.endif
    cmp rax, r15
    jbe init
    cmp rdi, r15
    jb tail
done:
    jmp qword ptr [rip+back_slot]
.balign 8
back_slot:
    .quad 0
cave_end:
