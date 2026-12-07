# EngineFixes clean-room trampoline cave for UnityPlayer!TextureStreamingCombineDesiredMipLevels
# Loop 2 (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1, RVA 0x6696FF..0x66970B, 13 bytes).
#
# Replaces vanilla Loop 2 (outer-over-batches x inner-over-textures 12B AoS RMW) with a call to
# EngineFixesCombineMipBatchesAvx2 / EngineFixesCombineMipBatchesSse2 in EngineFixesNative.dll
# (L1-tiled 512-texture AVX2/SSE2 reduction), then jumps directly to vanilla Loop 3 (RVA 0x669923).
#
# Live entry state at 0x6696FF:
#   rsp % 16 == 0 (4 pushes + sub rsp, 8 in prologue)
#   rbx == 0, r11 == TextureStreamingResults*, r13 == TextureStreamingData*, r14d == maxLevelReduction
#   xmm2 == 0.0f, [rsp+0x40] == saved rsi, [rsp+0x48] == saved r12
#
# Required exit state at 0x669923 (Loop 3 entry):
#   rsp unchanged (% 16 == 0), rbx == 0, r11 == results*, r13 == data*, r14d == maxLevelReduction,
#   xmm2 == 0.0f (used by comiss xmm0, xmm2 at 0x66994D), [rsp+0x40]/[rsp+0x48] intact.

    .intel_syntax noprefix
    .text
    .globl mip_combine_trampoline
    .globl fn_slot
    .globl loop3_slot
    .globl mip_combine_end

mip_combine_trampoline:
    mov  rdx, qword ptr [r11 + 0x20]
    test rdx, rdx
    jz   .Ldone
    mov  r8, qword ptr [r13 + 0x18]
    test r8, r8
    jz   .Ldone
    mov  rcx, r11
    push r11
    sub  rsp, 0x28
    call qword ptr [rip + fn_slot]
    add  rsp, 0x28
    pop  r11
    xorps xmm2, xmm2
.Ldone:
    jmp  qword ptr [rip + loop3_slot]

    .p2align 3, 0x90
fn_slot:
    .quad 0
loop3_slot:
    .quad 0
mip_combine_end:
