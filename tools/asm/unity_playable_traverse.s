# Wave 4A: Clean-room GAS tail-jump trampolines for UnityPlayer PlayableGraph traversal
# (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1):
#
# 1. playable_traverse_trampoline (Unity.PlayableTraverse)
#    Patch site: PreOrderPlayableTraverser::Traverse (RVA 0x768160, 5B: 40 53 56 41 57 -> E9 rel32).
#    Entry ABI: Win64 call (rsp % 16 == 8), rcx = PreOrderPlayableTraverser*, rdx = DirectorVisitorInfo*.
#    Tail-jumps directly to EngineFixesNative!EngineFixesPlayableTraverse (zero extra stack frame).
#
# 2. preprocess_anim_trampoline (Unity.PreProcessAnimation)
#    Patch site: AnimationPlayable::PreProcessAnimation (RVA 0xB46C20, 5B: 48 89 6C 24 18 -> E9 rel32).
#    Entry ABI: Win64 call (rsp % 16 == 8), rcx = AnimationPlayable*, rdx = animData, r8 = animNodeState.
#    Tail-jumps directly to EngineFixesNative!EngineFixesPreProcessAnimation.

    .intel_syntax noprefix
    .text
    .globl playable_traverse_trampoline, traverse_fn_slot, playable_traverse_end
    .globl preprocess_anim_trampoline, preprocess_fn_slot, preprocess_anim_end

playable_traverse_trampoline:
    jmp  qword ptr [rip + traverse_fn_slot]
    .balign 8, 0x90
traverse_fn_slot:
    .quad 0
playable_traverse_end:

    .balign 16, 0x90
preprocess_anim_trampoline:
    jmp  qword ptr [rip + preprocess_fn_slot]
    .balign 8, 0x90
preprocess_fn_slot:
    .quad 0
preprocess_anim_end:
