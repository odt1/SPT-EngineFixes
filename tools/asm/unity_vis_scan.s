# Clean-room x86-64 GAS routines for UnityPlayer!RendererScene::SceneAfterCullingOutputReady+0xe2
# Target binary: UnityPlayer.dll (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1)
#
# Original loop at RVA 0x3EE942..0x3EE981:
#   rbx = RendererScene*
#   r13 = 0
#   rdi = 0 (index), rsi = 0 (byte offset rdi * 0x18)
#   r15 = count (> 0)
#   Loop checks byte ptr [r14 + rdi] == 1 (r14 = [rbx + 0xC8]), calls virtual
#   NotifyBecameVisible ([rcx]->[+0xD8]) on node [ [rbx+0x88] + rdi*0x18 ] - 0x38,
#   and sets bit 2 (or byte ptr [r14 + rdi], 4).
#   Exit resumes at RVA 0x3EE981 (restores r15, r14, rsi).
#
# Patch site: RVA 0x3EE942 (14 bytes: mov r14,[rbx+0xC8]; cmp byte [r14+rdi],1; jne +0x24)
# patched with JMP rel32 (5B) + 9 NOPs to either avx2 or sse2 cave below.
# The cave ends with an indirect jmp [rip + .Lexit_ptr] patched at runtime to UnityPlayer+0x3EE981.
#
# Safety invariants:
# - Uses only Win64 caller-saved volatile registers (rax, rcx, rdx, r8, r9, xmm0, xmm1 / ymm0, ymm1)
#   plus the loop's own rdi, rsi, r14, r15 (all restored at 0x3EE981).
# - Reloads r14 = [rbx + 0xC8] before scanning and after every virtual call (exact Unity semantics
#   even if NotifyBecameVisible reallocates the visibility flags array).
# - Zero-cost vzeroupper on AVX2 exit path.

    .intel_syntax noprefix
    .text

# ---------------------------------------------------------------------------
# SSE2 variant (16 bytes per iteration) - baseline x86-64, no CPUID needed
# ---------------------------------------------------------------------------
    .globl ef_vis_scan_sse2
    .globl ef_vis_scan_sse2_exit_slot
    .globl ef_vis_scan_sse2_end
ef_vis_scan_sse2:
    mov     r14, qword ptr [rbx + 0xC8]
    mov     eax, 0x01010101
    movd    xmm1, eax
    pshufd  xmm1, xmm1, 0

.Ls_vec_loop:
    cmp     r15, 16
    jb      .Ls_tail
    movdqu  xmm0, xmmword ptr [r14 + rdi]
    pcmpeqb xmm0, xmm1
    pmovmskb eax, xmm0
    test    eax, eax
    jnz     .Ls_vec_hit
    add     rdi, 16
    sub     r15, 16
    jnz     .Ls_vec_loop
    jmp     .Ls_done

.Ls_vec_hit:
    # Walk the 16-byte chunk scalarly, reloading r14=[rbx+0xC8] and re-checking
    # byte [r14+rdi] == 1 before every call so re-entrant OnBecameVisible callbacks
    # that mutate later lanes in the same chunk never fire on stale flags.
    # rsi is callee-saved and restored at 0x3EE981.
    mov     esi, 16
.Ls_hit_loop:
    mov     r14, qword ptr [rbx + 0xC8]
    cmp     byte ptr [r14 + rdi], 1
    jne     .Ls_hit_next
    lea     rax, [rdi + rdi*2]          # index * 3
    shl     rax, 3                      # index * 24 (0x18)
    mov     rdx, qword ptr [rbx + 0x88]
    mov     rdx, qword ptr [rdx + rax]
    test    rdx, rdx
    lea     rcx, [rdx - 0x38]
    cmove   rcx, r13
    mov     rax, qword ptr [rcx]
    call    qword ptr [rax + 0xD8]
    mov     r14, qword ptr [rbx + 0xC8]
    or      byte ptr [r14 + rdi], 4
.Ls_hit_next:
    inc     rdi
    dec     esi
    jnz     .Ls_hit_loop

    # Restore xmm1 = 0x01 * 16 after virtual call(s); r14 already freshly loaded from [rbx+0xC8]
    mov     eax, 0x01010101
    movd    xmm1, eax
    pshufd  xmm1, xmm1, 0
    sub     r15, 16
    jnz     .Ls_vec_loop
    jmp     .Ls_done

.Ls_tail:
    test    r15, r15
    jz      .Ls_done
.Ls_tail_loop:
    mov     r14, qword ptr [rbx + 0xC8]
    cmp     byte ptr [r14 + rdi], 1
    jne     .Ls_tail_next
    lea     rax, [rdi + rdi*2]
    shl     rax, 3
    mov     rdx, qword ptr [rbx + 0x88]
    mov     rdx, qword ptr [rdx + rax]
    test    rdx, rdx
    lea     rcx, [rdx - 0x38]
    cmove   rcx, r13
    mov     rax, qword ptr [rcx]
    call    qword ptr [rax + 0xD8]
    mov     r14, qword ptr [rbx + 0xC8]
    or      byte ptr [r14 + rdi], 4
.Ls_tail_next:
    inc     rdi
    sub     r15, 1
    jnz     .Ls_tail_loop

.Ls_done:
    jmp     qword ptr [rip + ef_vis_scan_sse2_exit_slot]

    .p2align 3
ef_vis_scan_sse2_exit_slot:
    .quad   0
ef_vis_scan_sse2_end:

# ---------------------------------------------------------------------------
# AVX2 variant (32 bytes per iteration) - gated on CPUID+OSXSAVE AVX2
# ---------------------------------------------------------------------------
    .p2align 4
    .globl ef_vis_scan_avx2
    .globl ef_vis_scan_avx2_exit_slot
    .globl ef_vis_scan_avx2_end
ef_vis_scan_avx2:
    mov     r14, qword ptr [rbx + 0xC8]
    mov     eax, 0x01010101
    vmovd   xmm1, eax
    vpbroadcastb ymm1, xmm1

.La_vec_loop:
    cmp     r15, 32
    jb      .La_tail_start
    vmovdqu ymm0, ymmword ptr [r14 + rdi]
    vpcmpeqb ymm0, ymm0, ymm1
    vpmovmskb eax, ymm0
    test    eax, eax
    jnz     .La_vec_hit
    add     rdi, 32
    sub     r15, 32
    jnz     .La_vec_loop
    jmp     .La_done

.La_vec_hit:
    vzeroupper
    mov     esi, 32
.La_hit_loop:
    mov     r14, qword ptr [rbx + 0xC8]
    cmp     byte ptr [r14 + rdi], 1
    jne     .La_hit_next
    lea     rax, [rdi + rdi*2]
    shl     rax, 3
    mov     rdx, qword ptr [rbx + 0x88]
    mov     rdx, qword ptr [rdx + rax]
    test    rdx, rdx
    lea     rcx, [rdx - 0x38]
    cmove   rcx, r13
    mov     rax, qword ptr [rcx]
    call    qword ptr [rax + 0xD8]
    mov     r14, qword ptr [rbx + 0xC8]
    or      byte ptr [r14 + rdi], 4
.La_hit_next:
    inc     rdi
    dec     esi
    jnz     .La_hit_loop

    sub     r15, 32
    jz      .La_done_clean
    cmp     r15, 32
    jb      .La_tail_loop
    mov     eax, 0x01010101
    vmovd   xmm1, eax
    vpbroadcastb ymm1, xmm1
    jmp     .La_vec_loop

.La_tail_start:
    vzeroupper
    test    r15, r15
    jz      .La_done_clean
.La_tail_loop:
    mov     r14, qword ptr [rbx + 0xC8]
    cmp     byte ptr [r14 + rdi], 1
    jne     .La_tail_next
    lea     rax, [rdi + rdi*2]
    shl     rax, 3
    mov     rdx, qword ptr [rbx + 0x88]
    mov     rdx, qword ptr [rdx + rax]
    test    rdx, rdx
    lea     rcx, [rdx - 0x38]
    cmove   rcx, r13
    mov     rax, qword ptr [rcx]
    call    qword ptr [rax + 0xD8]
    mov     r14, qword ptr [rbx + 0xC8]
    or      byte ptr [r14 + rdi], 4
.La_tail_next:
    inc     rdi
    sub     r15, 1
    jnz     .La_tail_loop
    jmp     .La_done_clean

.La_done:
    vzeroupper
.La_done_clean:
    jmp     qword ptr [rip + ef_vis_scan_avx2_exit_slot]

    .p2align 3
ef_vis_scan_avx2_exit_slot:
    .quad   0
ef_vis_scan_avx2_end:
