# Wave B2: Clean-room GAS patches for UnityPlayer TextureStreamingManager
# (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1):
#
# 1. mip_update_trampoline (Site A: Unity.MipUpdateRenderers)
#    Patch site: TextureStreamingManager::UpdateRenderers+0x14F (RVA 0x66BA3F..0x66BA52, 20 bytes).
#    Exit target: RVA 0x66BC60 (ReadWriteLock::WriteUnlock).
#    Live entry state at 0x66BA3F:
#      rsp % 16 == 0 (7 pushes + sub rsp, 0xF0 in prologue; xmm6..xmm8 saved at [rsp+0xC0..0xEF])
#      r13 = TextureStreamingManager* mgr
#      r14 = TextureStreamingData* data
#      rsi = int64_t startIdx
#      r15 = int64_t endIdx (startIdx < endIdx guaranteed by 0x66BA01)
#      rax = uint8_t* dirtyFlagsBuf ([rsp+0x60])
#    Required exit state at 0x66BC60:
#      rsp unchanged (% 16 == 0), r13 (mgr) & r15 (endIdx) preserved (Win64 non-volatile),
#      Unity stack slots [rsp+0x40]/[rsp+0x48]/[rsp+0x60]/[rsp+0xC0..0xEF]/[rsp+0x140] intact.
#
# 2. mip_skip_dead_matrix (Site B: Unity.MipSkipDeadGlobalMatrix)
#    Patch site: TextureStreamingManager::ExtractStreamingTexturesSlow+0x177 (RVA 0x66AFE7, 8 bytes inline).
#    Skips 137 bytes (0x66AFE7..0x66B06F) of provably dead GetComponent<Transform> + fence +
#    CalculateGlobalMatrix(&[rbp-0x29]) -> jumps directly to RVA 0x66B070. Zero code cave needed.

    .intel_syntax noprefix
    .text
    .globl mip_update_trampoline
    .globl unity_base_slot
    .globl fn_slot
    .globl exit_slot
    .globl mip_update_end
    .globl mip_skip_dead_matrix
    .globl mip_skip_dead_matrix_end

mip_update_trampoline:
    sub  rsp, 0x30                        # keeps rsp % 16 == 0 before call (32B shadow + arg5 + arg6)
    mov  rcx, r13                         # arg1: TextureStreamingManager* mgr
    mov  rdx, r14                         # arg2: TextureStreamingData* data
    mov  r8,  rsi                         # arg3: int64_t startIdx
    mov  r9,  r15                         # arg4: int64_t endIdx
    mov  qword ptr [rsp + 0x20], rax      # arg5: uint8_t* dirtyFlagsBuf
    mov  rax, qword ptr [rip + unity_base_slot]
    mov  qword ptr [rsp + 0x28], rax      # arg6: uintptr_t unityBase
    call qword ptr [rip + fn_slot]
    add  rsp, 0x30
    jmp  qword ptr [rip + exit_slot]      # -> unityBase + 0x66BC60 (WriteUnlock)

    .balign 8, 0x90
unity_base_slot:
    .quad 0
fn_slot:
    .quad 0
exit_slot:
    .quad 0
mip_update_end:

    .balign 16, 0x90
mip_skip_dead_matrix:
    jmp  mip_skip_dead_matrix + (0x66B070 - 0x66AFE7)
    nop  dword ptr [rax]
mip_skip_dead_matrix_end:
