.intel_syntax noprefix
.text
# Replacement for the spin-budget / QueryPerformanceCounter block in UnityPlayer!ujob_wait_for
# (RVA 0x57970E). In stock Unity 2022.3.43f1, every time a waiting thread exceeds 10 work-steal
# spins (r14d > 10) for the first time (r13 == 0), Unity calls QueryPerformanceCounter and then
# runs strlen("job-system-wait-spin-time-ns") + BootConfig::FindPtr + GetValue + sscanf("%llu")
# + double divsd to compute the spin deadline from the default 500,000 ns (500 us) spin window,
# and then tight-spins with zero PAUSE backoff until the deadline expires.
#
# This routine reads a live 64-bit QPC-tick spin budget from a writable cell (cell_slot):
#   - spinTicks == 0: skips QueryPerformanceCounter completely, clears r14d, and jumps straight
#     to RVA 0x57983E (WaitOnAddress / semaphore sleep).
#   - spinTicks > 0, r13 == 0 (first spin entry): calls QueryPerformanceCounter(&[rbp-0x31])
#     through Unity's own IAT slot (qpc_iat_slot), sets r13 = r15 = start_qpc, computes
#     saturated rdi = start_qpc + spinTicks (preserving r14d), and jumps to RVA 0x579835
#     (cmp r15, rdi; jb 0x5798f2).
#   - spinTicks > 0, r13 != 0 (already spinning): executes 8x PAUSE backoff to relieve SMT/bus
#     contention, calls QueryPerformanceCounter(&[rbp-0x29]), loads r15 = now_qpc, clears r14d,
#     and jumps to RVA 0x579835.
#
# Entered by jmp from RVA 0x57970E (after cmp r14d, 0xa; jle 0x5798f2):
#   rbx = job handle low, rsi = job handle high, rbp = frame pointer (rsp + 0x79),
#   r12 = ujob_control_t*, r13 = spin start QPC (0 on first entry), r14d = spin count (> 10),
#   rdi = spin deadline QPC (valid when r13 != 0), rsp = 16-byte aligned with 32-byte Win64
#   shadow space at [rsp+0..0x1f]. Preserves rbx, rbp, rsi, r12, rsp, and xmm6..xmm15.
#   Only x86-64 baseline instructions (including SSE2 PAUSE); no CPUID guard needed.
#
# Thread safety: ujob_wait_for runs on both MainThread and job worker threads, so the 19-byte
# patch site MUST be installed and restored via NativePatchEngine / EngineFixesPatchBytesSafe (thread-suspended patch).
#
# Patch site (UnityJobWaitPatch): the 19 bytes at RVA 0x57970E..0x579720
#   33 C0                    xor eax, eax
#   4D 85 ED                 test r13, r13
#   0F 85 07 01 00 00        jne 0x579820
#   48 8D 4D CF              lea rcx, [rbp-0x31]
#   48 89 45 CF              mov qword ptr [rbp-0x31], rax
# become jmp [rip+0] + this routine's address + 5 nops.
# Address slots filled at runtime:
#   qpc_iat_slot  = RVA 0x184A700 (UnityPlayer!_imp_QueryPerformanceCounter)
#   back_cmp_slot = RVA 0x579835  (cmp r15, rdi; jb 0x5798f2)
#   sleep_slot    = RVA 0x57983E  (WaitOnAddress / semaphore sleep entry)
#   cell_slot     = writable 8-byte cell holding uint64_t spinTicks (UnityJobWaitPatch.CellSlot)
# Unity 2022.3.43f1, UnityPlayer_Win64_player_mono_x64.pdb id BD9605D7A8BC4F21AF766D4707334ADC1.
# Assemble with: as --64 -o r.o ujob_wait_spin.s (or tools/engine-patches/ujob_wait_check.sh)

cave:
    mov rax, [rip+cell_slot]
    mov rdx, [rax]
    test rdx, rdx
    jz sleep_now
    test r13, r13
    jnz spin_check
    xor eax, eax
    mov [rbp-0x31], rax
    lea rcx, [rbp-0x31]
    mov rax, [rip+qpc_iat_slot]
    call qword ptr [rax]
    mov rax, [rip+cell_slot]
    mov rdx, [rax]
    mov r13, [rbp-0x31]
    mov r15, r13
    mov rdi, r13
    add rdi, rdx
    sbb rax, rax
    or rdi, rax
    jmp qword ptr [rip+back_cmp_slot]
spin_check:
    pause
    pause
    pause
    pause
    pause
    pause
    pause
    pause
    xor eax, eax
    mov [rbp-0x29], rax
    lea rcx, [rbp-0x29]
    mov rax, [rip+qpc_iat_slot]
    call qword ptr [rax]
    mov r15, [rbp-0x29]
    xor r14d, r14d
    jmp qword ptr [rip+back_cmp_slot]
sleep_now:
    xor r14d, r14d
    jmp qword ptr [rip+sleep_slot]
.balign 8
qpc_iat_slot:
    .quad 0
back_cmp_slot:
    .quad 0
sleep_slot:
    .quad 0
cell_slot:
    .quad 0
cave_end:
