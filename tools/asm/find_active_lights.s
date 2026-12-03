.intel_syntax noprefix
.text
# W3-S11: Faster sparse hash-set advance + lookahead Light* prefetch for
# UnityPlayer!FindActiveLights (RVA 0x4006FC..0x40071B, 32 bytes replaced by jump to this cave).
#
# Live registers at RVA 0x4006FC:
#   rbx = current hash_set bucket pointer (16-byte slots: { uint32 hash; uint32 pad; Light* ptr; })
#   r14 = end pointer of hash_set bucket array
#   r10, r11d, r12, r13, rsi, rbp, xmm6..xmm9 = live loop state (MUST BE PRESERVED!)
#   rax, rcx, rdx, rdi, r8, r9, r15 = dead on entry to 0x4006FC (0x400500 immediately reloads rdi,
#     r9d, rdx, r15d, rax, rcx; 0x40071C is the function epilog restoring callee-saved registers).
#
# Note: Only uses rax and rcx as scratch (never touches rdi, rdx, r8..r15, xmm*).
#
# Improvements over stock 1-slot scan (0x4006FC..0x40071B):
# 1. Advances rbx += 16 and unrolls empty/tombstone (>= 0xFFFFFFFE) skipping 4 buckets (1 cache line)
#    at a time so sparse LightManager hash sets advance with fewer loop branches.
# 2. Once the next occupied bucket rbx is found, peeks ahead up to 4 buckets for the FOLLOWING
#    occupied bucket and issues prefetcht0 [next_light + 0x30] and prefetcht0 [next_light + 0x50]
#    to hide the L3/DRAM pointer-chase stalls at 0x40050b (`mov rdx, [rdi+0x50]`) and 0x4005a8.
#
# Target build: Unity 2022.3.43f1 (BD9605D7A8BC4F21AF766D4707334ADC1).

.globl find_lights_scan, find_lights_scan_end
.globl fls_loop_slot, fls_done_slot

find_lights_scan:
    add rbx, 0x10
.Lfls_scan4:
    lea rax, [rbx + 0x40]
    cmp rax, r14
    ja .Lfls_tail
    cmp dword ptr [rbx], 0xFFFFFFFE
    jb .Lfls_found
    cmp dword ptr [rbx + 0x10], 0xFFFFFFFE
    jb .Lfls_found1
    cmp dword ptr [rbx + 0x20], 0xFFFFFFFE
    jb .Lfls_found2
    cmp dword ptr [rbx + 0x30], 0xFFFFFFFE
    jb .Lfls_found3
    mov rbx, rax
    jmp .Lfls_scan4
.Lfls_found1:
    add rbx, 0x10
    jmp .Lfls_found
.Lfls_found2:
    add rbx, 0x20
    jmp .Lfls_found
.Lfls_found3:
    add rbx, 0x30
    jmp .Lfls_found
.Lfls_tail:
    cmp rbx, r14
    jae .Lfls_done
    cmp dword ptr [rbx], 0xFFFFFFFE
    jb .Lfls_found
    add rbx, 0x10
    jmp .Lfls_tail
.Lfls_found:
    # Peek ahead up to 4 buckets for the next occupied slot and prefetch its Light object.
    lea rax, [rbx + 0x10]
    cmp rax, r14
    jae .Lfls_go
    cmp dword ptr [rax], 0xFFFFFFFE
    jb .Lfls_pf
    add rax, 0x10
    cmp rax, r14
    jae .Lfls_go
    cmp dword ptr [rax], 0xFFFFFFFE
    jb .Lfls_pf
    add rax, 0x10
    cmp rax, r14
    jae .Lfls_go
    cmp dword ptr [rax], 0xFFFFFFFE
    jb .Lfls_pf
    add rax, 0x10
    cmp rax, r14
    jae .Lfls_go
    cmp dword ptr [rax], 0xFFFFFFFE
    jae .Lfls_go
.Lfls_pf:
    mov rcx, [rax + 8]
    test rcx, rcx
    jz .Lfls_go
    prefetcht0 [rcx + 0x30]
    prefetcht0 [rcx + 0x50]
.Lfls_go:
    jmp qword ptr [rip + fls_loop_slot]
.Lfls_done:
    jmp qword ptr [rip + fls_done_slot]
    .balign 8, 0x90
fls_loop_slot:
    .quad 0
fls_done_slot:
    .quad 0
find_lights_scan_end:
