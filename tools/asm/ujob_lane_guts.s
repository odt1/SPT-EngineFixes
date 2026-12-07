# EngineFixes clean-room cave for UnityPlayer!lane_guts (RVA 0x578460..0x578477, 24 bytes).
# Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1.
#
# In stock Unity, lane_guts unconditionally decrements [rdi+0x108], writes [rdi+0x100]
# (dirtying the lane's bottom cacheline on every empty poll), executes `lock or [rsp], r13d`,
# discovers the lane was already empty, and writes both fields back at 0x578573.
#
# Because each lane is strictly single-producer (only the owning thread increments bottom) and
# thieves only monotonically increment top ([rdi+0xc0]), checking `(bottom - 1) - top >= 0x1000`
# BEFORE modifying bottom or issuing the StoreLoad fence is 100% linearizable on x86-64 TSO:
#   - Empty (top >= bottom): skips both writes, the fence, and the restore, jumping straight
#     to 0x578588 (shutdown / steal / sleep path).
#   - Non-empty (top < bottom): commits bottom - 1 to [rdi+0x108] and [rdi+0x100] and jumps to
#     0x578478, executing Unity's exact `lock or [rsp], r13d` Dekker barrier + re-read of top.
#
# Live registers preserved: rbx, rbp, rsi, rdi (lane*), r12..r15, rsp, xmm6..xmm15.
# Clobbered (dead on both exits): rax, r9 (set to bottom-1 on non-empty exit), flags.

    .intel_syntax noprefix
    .text
    .globl lane_guts_empty_fast
    .globl nonempty_slot
    .globl empty_slot
    .globl lane_guts_end

lane_guts_empty_fast:
    mov  r9, qword ptr [rdi + 0x108]
    dec  r9
    mov  rax, r9
    sub  rax, qword ptr [rdi + 0xc0]
    cmp  rax, 0x1000
    jae  .Lempty
    mov  qword ptr [rdi + 0x108], r9
    mov  qword ptr [rdi + 0x100], r9
    jmp  qword ptr [rip + nonempty_slot]
.Lempty:
    jmp  qword ptr [rip + empty_slot]

    .p2align 3, 0x90
nonempty_slot:
    .quad 0
empty_slot:
    .quad 0
lane_guts_end:
