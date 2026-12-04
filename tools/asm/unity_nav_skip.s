# Clean-room x86-64 GAS routines for UnityPlayer!NavMeshManager::UpdateNavMeshObstacles
# Target binary: UnityPlayer.dll (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1)
#
# All three patches check CrowdManager ([r13 + 0x90]) for any active NavMeshAgent
# (agent array at [crowd + 0xA0], count int32 at [crowd + 0x80], stride 0x2C0,
# active bit byte [agent + 0x2BA] & 1).
# NavMeshCarving ([r13 + 0x98]) is NEVER skipped for dirty or moving obstacles.
# Intentional invariant: when 0 active NavMeshAgents exist, Rigidbody velocity sync into
# NavMeshObstacle::m_Velocity (+0x6C..0x74) is skipped (unused by NavMeshCarving and EFT).
#
# 1) NavObsLoop at RVA 0xA47740 (17 bytes):
#    Original:
#      49 8b 75 40            mov  rsi, qword ptr [r13 + 0x40]
#      48 8b 1c 37            mov  rbx, qword ptr [rdi + rsi]
#      f6 83 a4 00 00 00 08   test byte ptr [rbx + 0xA4], 8
#      74 0e                  je   UnityPlayer+0xA4775F
#      (fallthrough: UnityPlayer+0xA47751 -> SnapshotTransform)
#    Live on entry: r13 = NavMeshManager*, r12 = 0, r15 = index, rdi = index * 0x18,
#      rbp = frame ptr ([rbp+0xA0] = saved r15), xmm6..xmm14 live (untouched), r14 untouched.
#    When 0 active NavMeshAgents exist, runs a tight 1-cache-line prefetched scan skipping
#    clean stationary obstacles ([obs+0xA4] == 0 && [obs+0xA8] == 0 && entry.crowdHandle == 0).
#    Dirty/moving obstacles break out to 0xA47751 (bit 3) or 0xA4775F (no bit 3) with exact
#    vanilla state. Stale crowd handles (e.g. after A/B toggle or last agent destroyed) break
#    out to 0xA47945 (CrowdManager::RemoveObstacle + zero handle).
#
# 2) NavVelocity at RVA 0xA47831 (12 bytes):
#    Original:
#      48 8b 0d b0 1f 2b 01   mov  rcx, [UnityPlayer+0x1CF97E8]
#      48 85 c9               test rcx, rcx
#      74 25                  je   UnityPlayer+0xA47862
#    Registers live on entry: rbx = NavMeshObstacle*, r13 = NavMeshManager*
#    Free scratch registers: rax, rcx, rdx (all dead at 0xA47862 and overwritten at 0xA4783D..0xA47844)
#
# 3) NavCrowd at RVA 0xA4791A (16 bytes):
#    Original:
#      49 8b 9d 90 00 00 00   mov  rbx, [r13 + 0x90]
#      48 85 db               test rbx, rbx
#      0f 84 f3 04 00 00      je   UnityPlayer+0xA47E1D
#    Registers live on entry: r13 = NavMeshManager*, r12 = 0, rdi/rsi = obstacle list cursor
#    When 0 active NavMeshAgents exist and [rdi + rsi + 0x10] != 0 (stale CrowdManager handle),
#    jumps to 0xA47945 (CrowdManager::RemoveObstacle + clear handle -> 0xA47E1D) instead of
#    0xA4792A (which would run GetWorldExtents + GetWorldCenterAndAxes every frame forever).
#    Free scratch registers: rax, rcx (overwritten at 0xA4792A/0xA47945 and dead at 0xA47E1D).

    .intel_syntax noprefix
    .text

    .globl ef_nav_obs_loop
    .globl ef_nav_obs_snap_slot
    .globl ef_nav_obs_body_slot
    .globl ef_nav_obs_remove_crowd_slot
    .globl ef_nav_obs_done_slot
    .globl ef_nav_obs_loop_end
ef_nav_obs_loop:
    mov     rsi, qword ptr [r13 + 0x40]     # m_Obstacles.data
    mov     r10, qword ptr [r13 + 0x90]     # CrowdManager*
    test    r10, r10
    jz      .Lno_fast_init
    mov     ecx, dword ptr [r10 + 0x80]     # m_MaxAgents
    test    ecx, ecx
    jle     .Lno_fast_init
    mov     rdx, qword ptr [r10 + 0xA0]     # CrowdAgent* m_Agents
    test    rdx, rdx
    jz      .Lno_fast_init
.Lno_agent_scan:
    test    byte ptr [rdx + 0x2BA], 1
    jnz     .Lno_vanilla
    add     rdx, 0x2C0
    dec     ecx
    jnz     .Lno_agent_scan

.Lno_fast_init:
    mov     r8, qword ptr [r13 + 0x50]      # m_Obstacles.size
    cmp     r15, r8
    jae     .Lno_done
    xor     r9d, r9d
    lea     rax, [r8 - 8]
    cmp     r8, 8
    cmova   r9, rax

.Lno_fast_loop:
    cmp     r15, r9
    jae     .Lno_no_pf
    mov     rdx, qword ptr [rsi + rdi + 0xC0]   # m_Obstacles[i + 8].m_Obstacle
    prefetcht0 [rdx + 0xA4]
.Lno_no_pf:
    mov     rbx, qword ptr [rsi + rdi]      # NavMeshObstacle*
    cmp     qword ptr [rbx + 0xA4], 0       # m_DirtyFlags (+0xA4) | m_CarvingState (+0xA8)
    jne     .Lno_dirty
    cmp     qword ptr [rsi + rdi + 0x10], 0 # m_CrowdHandle
    jne     .Lno_stale_crowd
.Lno_advance:
    inc     r15
    add     rdi, 0x18
    cmp     r15, r8
    jb      .Lno_fast_loop
.Lno_done:
    mov     qword ptr [rbp + 0xA0], r15
    jmp     qword ptr [rip + ef_nav_obs_done_slot]

.Lno_stale_crowd:
    test    r10, r10
    jz      .Lno_advance
    mov     rbx, r10                        # rbx = CrowdManager* (non-NULL)
    mov     qword ptr [rbp + 0xA0], r15
    jmp     qword ptr [rip + ef_nav_obs_remove_crowd_slot]

.Lno_dirty:
    mov     qword ptr [rbp + 0xA0], r15
    test    byte ptr [rbx + 0xA4], 8
    jz      .Lno_body
    jmp     qword ptr [rip + ef_nav_obs_snap_slot]

.Lno_vanilla:
    mov     rbx, qword ptr [rsi + rdi]
    test    byte ptr [rbx + 0xA4], 8
    jnz     .Lno_snap_vanilla
.Lno_body:
    jmp     qword ptr [rip + ef_nav_obs_body_slot]
.Lno_snap_vanilla:
    jmp     qword ptr [rip + ef_nav_obs_snap_slot]

    .p2align 3
ef_nav_obs_snap_slot:
    .quad   0
ef_nav_obs_body_slot:
    .quad   0
ef_nav_obs_remove_crowd_slot:
    .quad   0
ef_nav_obs_done_slot:
    .quad   0
ef_nav_obs_loop_end:

    .p2align 4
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
    .globl ef_nav_crowd_remove_slot
    .globl ef_nav_crowd_skip_slot
    .globl ef_nav_crowd_end
ef_nav_crowd:
    mov     rbx, qword ptr [r13 + 0x90]     # CrowdManager*
    test    rbx, rbx
    jz      .Lnc_skip
    mov     ecx, dword ptr [rbx + 0x80]     # m_MaxAgents
    test    ecx, ecx
    jle     .Lnc_no_agents
    mov     rax, qword ptr [rbx + 0xA0]     # CrowdAgent* m_Agents
    test    rax, rax
    jz      .Lnc_no_agents
.Lnc_loop:
    test    byte ptr [rax + 0x2BA], 1
    jnz     .Lnc_continue
    add     rax, 0x2C0
    dec     ecx
    jnz     .Lnc_loop
.Lnc_no_agents:
    cmp     qword ptr [rdi + rsi + 0x10], 0
    jne     .Lnc_remove
.Lnc_skip:
    jmp     qword ptr [rip + ef_nav_crowd_skip_slot]

.Lnc_remove:
    jmp     qword ptr [rip + ef_nav_crowd_remove_slot]

.Lnc_continue:
    jmp     qword ptr [rip + ef_nav_crowd_continue_slot]

    .p2align 3
ef_nav_crowd_continue_slot:
    .quad   0
ef_nav_crowd_remove_slot:
    .quad   0
ef_nav_crowd_skip_slot:
    .quad   0
ef_nav_crowd_end:
