# Clean-room x86-64 GAS routines for UnityPlayer!NavMeshManager::UpdateNavMeshObstacles
# Target binary: UnityPlayer.dll (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1)
#
# Both patches check CrowdManager ([r13 + 0x90]) for any active NavMeshAgent
# (agent array at [crowd + 0xA0], count int32 at [crowd + 0x80], stride 0x2C0,
# active bit byte [agent + 0x2BA] & 1).
# NavMeshCarving ([r13 + 0x98]) is NEVER skipped.
#
# 1) NavVelocity at RVA 0xA47831 (12 bytes):
#    Original:
#      48 8b 0d b0 1f 2b 01   mov  rcx, [UnityPlayer+0x1CF97E8]
#      48 85 c9               test rcx, rcx
#      74 25                  je   UnityPlayer+0xA47862
#    Registers live on entry: rbx = NavMeshObstacle*, r13 = NavMeshManager*
#    Free scratch registers: rax, rcx, rdx (all dead at 0xA47862 and overwritten at 0xA4783D..0xA47844)
#
# 2) NavCrowd at RVA 0xA4791A (16 bytes):
#    Original:
#      49 8b 9d 90 00 00 00   mov  rbx, [r13 + 0x90]
#      48 85 db               test rbx, rbx
#      0f 84 f3 04 00 00      je   UnityPlayer+0xA47E1D
#    Registers live on entry: r13 = NavMeshManager*, rdi/rsi = obstacle list cursor
#    Safety invariant: if [rdi + rsi + 0x10] != 0 (obstacle already has a live CrowdManager handle),
#    always fall through to 0xA4792A so CrowdManager::RemoveObstacle can clean it up even after
#    the last NavMeshAgent is destroyed.
#    Free scratch registers: rax, rcx (overwritten at 0xA4792A and dead at 0xA47E1D).

    .intel_syntax noprefix
    .text

    .globl ef_nav_velocity
    .globl ef_nav_velocity_phys_ptr_slot
    .globl ef_nav_velocity_continue_slot
    .globl ef_nav_velocity_skip_slot
    .globl ef_nav_velocity_end
ef_nav_velocity:
    mov     rax, qword ptr [r13 + 0x90]     # CrowdManager*
    test    rax, rax
    jz      .Lnv_skip
    mov     ecx, dword ptr [rax + 0x80]     # m_MaxAgents
    test    ecx, ecx
    jle     .Lnv_skip
    mov     rdx, qword ptr [rax + 0xA0]     # CrowdAgent* m_Agents
    test    rdx, rdx
    jz      .Lnv_skip
.Lnv_loop:
    test    byte ptr [rdx + 0x2BA], 1
    jnz     .Lnv_has_agent
    add     rdx, 0x2C0
    dec     ecx
    jnz     .Lnv_loop
.Lnv_skip:
    jmp     qword ptr [rip + ef_nav_velocity_skip_slot]

.Lnv_has_agent:
    mov     rax, qword ptr [rip + ef_nav_velocity_phys_ptr_slot]
    mov     rcx, qword ptr [rax]
    test    rcx, rcx
    jz      .Lnv_skip
    jmp     qword ptr [rip + ef_nav_velocity_continue_slot]

    .p2align 3
ef_nav_velocity_phys_ptr_slot:
    .quad   0
ef_nav_velocity_continue_slot:
    .quad   0
ef_nav_velocity_skip_slot:
    .quad   0
ef_nav_velocity_end:

    .p2align 4
    .globl ef_nav_crowd
    .globl ef_nav_crowd_continue_slot
    .globl ef_nav_crowd_skip_slot
    .globl ef_nav_crowd_end
ef_nav_crowd:
    mov     rbx, qword ptr [r13 + 0x90]     # CrowdManager*
    test    rbx, rbx
    jz      .Lnc_skip
    # Preserve cleanup if this obstacle already holds a CrowdManager obstacle handle
    cmp     qword ptr [rdi + rsi + 0x10], 0
    jne     .Lnc_continue
    mov     ecx, dword ptr [rbx + 0x80]     # m_MaxAgents
    test    ecx, ecx
    jle     .Lnc_skip
    mov     rax, qword ptr [rbx + 0xA0]     # CrowdAgent* m_Agents
    test    rax, rax
    jz      .Lnc_skip
.Lnc_loop:
    test    byte ptr [rax + 0x2BA], 1
    jnz     .Lnc_continue
    add     rax, 0x2C0
    dec     ecx
    jnz     .Lnc_loop
.Lnc_skip:
    jmp     qword ptr [rip + ef_nav_crowd_skip_slot]

.Lnc_continue:
    jmp     qword ptr [rip + ef_nav_crowd_continue_slot]

    .p2align 3
ef_nav_crowd_continue_slot:
    .quad   0
ef_nav_crowd_skip_slot:
    .quad   0
ef_nav_crowd_end:
