# Clean-room x86-64 GAS inline bugfix for UnityPlayer!TextureStreamingUpdateCamera+0x2BB
# Target binary: UnityPlayer.dll (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1)
#
# Bug at RVA 0x66953B..0x669548 (13 bytes):
#   TextureStreamingUpdateCamera computes min(old_mip, new_mip) at 0x66952D..0x66953A using
#   rdx = [r13] and rsi = (int64)[r14 + rbp*4], then unconditionally overwrites
#   dword ptr [rax + rcx*8] (distSq) with xmm6 instead of taking min(old_distSq, new_distSq).
#   Because TextureStreamingJob initializes every entry's distSq to FLT_MAX (0x7F7FFFFF, RVA 0x66A2C1)
#   and TextureStreamingAdjustWithBudget sorts eviction priority by distSq, a distant renderer
#   visited later in the same slice/camera pass clobbers a close renderer's distSq (e.g. player
#   weapon attachment overwritten by a distant bot sharing the same texture).
#
# Inline replacement (13 bytes exact, zero cave needed):
#   Reuses rdx (= [r13], loaded at 0x66950B on all paths) and rsi (= texIdx, callee-saved across
#   logf from 0x66940E) and dead xmm0 to store min(xmm6, [rdx + rsi*8]) while preserving xmm6
#   for subsequent textures on the same renderer. rax and rcx are dead at 0x669548.

    .intel_syntax noprefix
    .text

    .globl ef_mip_distsq_inline
    .globl ef_mip_distsq_inline_end
ef_mip_distsq_inline:
    movaps  xmm0, xmm6                       # 0F 28 C6       (3B) preserve xmm6 (renderer distSq)
    minss   xmm0, dword ptr [rdx + rsi*8]    # F3 0F 5D 04 F2 (5B) min(new_distSq, old_distSq)
    movss   dword ptr [rdx + rsi*8], xmm0    # F3 0F 11 04 F2 (5B) store minimum distSq
ef_mip_distsq_inline_end:
