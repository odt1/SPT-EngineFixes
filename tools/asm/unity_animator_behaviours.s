# Wave 4D: Clean-room GAS tail-jump trampolines for Animator::FireBehaviours and
# mecanim::statemachine::GetActiveChildCount (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1):
#
# 1. animator_fire_behaviours_trampoline (Unity.AnimatorFireBehaviours)
#    Patch site: Animator::FireBehaviours (RVA 0xB19570, 5B: 44 89 4C 24 20 -> E9 rel32).
#    Entry ABI: Win64 call (rsp % 16 == 8), rcx = Animator*, edx = StateMachineMessage,
#               r8 = animJob, r9d = targetLayer.
#    Tail-jumps directly to EngineFixesNative!EngineFixesAnimatorFireBehaviours.
#
# 2. active_child_count_trampoline (Unity.GetActiveChildCount.{AVX2,SSE2})
#    Patch site: mecanim::statemachine::GetActiveChildCount (RVA 0xB8C350, 7B: 48 83 EC 08 45 84 C9 -> E9 rel32 + 2 NOPs).
#    Entry ABI: Win64 call (rsp % 16 == 8), rcx = evalCtx, rdx = smMem, r8d = idx, r9b = isTransition.
#    Tail-jumps directly to EngineFixesNative!EngineFixesGetActiveChildCount{Avx2,Sse2}.

    .intel_syntax noprefix
    .text
    .globl animator_fire_behaviours_trampoline, fire_behaviours_fn_slot, animator_fire_behaviours_end
    .globl active_child_count_trampoline, active_child_fn_slot, active_child_count_end

animator_fire_behaviours_trampoline:
    jmp  qword ptr [rip + fire_behaviours_fn_slot]
    .balign 8, 0x90
fire_behaviours_fn_slot:
    .quad 0
animator_fire_behaviours_end:

    .balign 16, 0x90
active_child_count_trampoline:
    jmp  qword ptr [rip + active_child_fn_slot]
    .balign 8, 0x90
active_child_fn_slot:
    .quad 0
active_child_count_end:
