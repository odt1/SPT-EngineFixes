# EngineFixes clean-room cave for UnityPlayer!lane_guts worker idle spin
# (RVA 0x5785D7..0x5785E3, 13 bytes; Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1).
#
# Stock Unity executes 10 retries (esi = 0..9 -> 0x578699) and on esi == 10 falls through to
# 0x5785E4 (lock cmpxchg [rdi] + WaitOnAddress). Entering WaitOnAddress decrements [ctrl+0x40]
# (awake_worker_count) and forces MainThread / sibling workers into NtAlertThreadByThreadIdEx
# syscalls plus 7-15 us OS scheduler wakeup latency on the next job burst.
#
# Deadlock-free design:
# - esi = 0..8: runs stock 9 fast steals (-> 0x578699).
# - esi == 9 (now 10): if spinTscTicks > 0 AND r14 == primaryCtrlPtr (foreground g_jobQueue only),
#   runs a bounded PAUSE spin watching read-only activity markers:
#     [r14 + 0x3c] != 0          -> shutdown exit (0x5786AF)
#     [r14 + 0x40] > [r14 + 0x38]-> surplus worker sleeps immediately (0x5785E4)
#     [rdi] != ebp               -> lane state poked -> wake reset (0x578696)
#     [r14 + 0x300] changed      -> global pending job count changed -> wake reset (0x578696)
#     [r14 + 0x340] changed      -> 64-bit monotonic completed jobs changed -> wake reset (0x578696)
#     [[r14] + 0x100] changed    -> lane0->bottom changed -> wake reset (0x578696)
#   Re-reads live [ctrlBlock + 0x00] (spinTscTicks) every 16x PAUSE (~150-250 ns) so Alt-Tab,
#   raid exit, A/B disable, or Shutdown kills the spin immediately.
# - On spin timeout (or when disabled / non-primary queue): ALWAYS jumps to 0x578699 (pause; jmp
#   0x578460) with esi == 10 so one fresh ebp = *rdi + lane_try_steal runs before WaitOnAddress.
# - esi >= 10 (after final post-spin steal returned empty): jumps to 0x5785E4 (WaitOnAddress).
#
# Control block layout (16-byte RW near data at ctrl_block_slot):
#   +0x00: volatile uint64_t spinTscTicks   (0 = off)
#   +0x08: volatile uint64_t primaryCtrlPtr (*(uint64_t*)(*(uint64_t*)(unityBase + 0x1CF9850) + 0x20))
#
# Live registers preserved: rbx, rbp, rsi (incremented by 1), rdi (lane*), r12, r13 (0), r14, r15,
#   rsp (zero stack writes), xmm6..xmm15.
# Scratch clobbered (dead on all 4 exits): rax, rcx, rdx, r8, r9, r10, r11, flags.

    .intel_syntax noprefix
    .text
    .globl lane_guts_worker_spin
    .globl ctrl_block_slot
    .globl retry_pause_slot
    .globl wake_reset_slot
    .globl sleep_slot
    .globl exit_slot
    .globl lane_guts_worker_spin_end

lane_guts_worker_spin:
    mov  eax, esi
    inc  esi
    cmp  eax, 9
    jl   .Lretry_pause
    jg   .Lsleep

    # esi was 9 (now 10): check live control block
    mov  r11, qword ptr [rip + ctrl_block_slot]
    mov  r8,  qword ptr [r11]
    test r8,  r8
    jz   .Lretry_pause
    cmp  r14, qword ptr [r11 + 8]
    jne  .Lretry_pause

    # Immediate bailouts before spinning
    cmp  dword ptr [r14 + 0x3c], 0
    jne  .Lexit_shutdown
    mov  eax, dword ptr [r14 + 0x40]
    cmp  eax, dword ptr [r14 + 0x38]
    ja   .Lsleep
    cmp  dword ptr [rdi], ebp
    jne  .Lwake_reset

    # Snapshot read-only activity markers (zero writes, zero atomics)
    rdtsc
    shl  rdx, 32
    or   rax, rdx
    mov  r8,  rax
    mov  r9d, dword ptr [r14 + 0x300]
    mov  r10, qword ptr [r14 + 0x340]
    mov  rax, qword ptr [r14]
    mov  rcx, qword ptr [rax + 0x100]

.Lspin_loop:
    .rept 16
    pause
    .endr

    cmp  dword ptr [r14 + 0x3c], 0
    jne  .Lexit_shutdown
    cmp  dword ptr [rdi], ebp
    jne  .Lwake_reset
    cmp  dword ptr [r14 + 0x300], r9d
    jne  .Lwake_reset
    cmp  qword ptr [r14 + 0x340], r10
    jne  .Lwake_reset
    mov  rax, qword ptr [r14]
    cmp  qword ptr [rax + 0x100], rcx
    jne  .Lwake_reset
    mov  eax, dword ptr [r14 + 0x40]
    cmp  eax, dword ptr [r14 + 0x38]
    ja   .Lsleep

    rdtsc
    shl  rdx, 32
    or   rax, rdx
    sub  rax, r8
    cmp  rax, qword ptr [r11]
    jb   .Lspin_loop

.Lretry_pause:
    jmp  qword ptr [rip + retry_pause_slot]
.Lwake_reset:
    jmp  qword ptr [rip + wake_reset_slot]
.Lsleep:
    jmp  qword ptr [rip + sleep_slot]
.Lexit_shutdown:
    jmp  qword ptr [rip + exit_slot]

    .p2align 3, 0x90
ctrl_block_slot:
    .quad 0
retry_pause_slot:
    .quad 0
wake_reset_slot:
    .quad 0
sleep_slot:
    .quad 0
exit_slot:
    .quad 0
lane_guts_worker_spin_end:
