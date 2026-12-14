# Wave 4B: Clean-room GAS tail-jump trampoline for PhysX ShapeSim::onVolumeOrTransformChange
# (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1):
#
# physx_shape_change_trampoline (Unity.PhysxShapeChange)
#   Patch site: physx::Sc::ShapeSim::onVolumeOrTransformChange (RVA 0x147C990, 5B: 48 89 6C 24 18 -> E9 rel32).
#   Entry ABI: Win64 call (rsp % 16 == 8), rcx = ShapeSim*, dl = bool isDynamic.
#   Tail-jumps directly to EngineFixesNative!EngineFixesShapeSimOnVolumeOrTransformChange.

    .intel_syntax noprefix
    .text
    .globl physx_shape_change_trampoline, shape_change_fn_slot, physx_shape_change_end

physx_shape_change_trampoline:
    jmp  qword ptr [rip + shape_change_fn_slot]
    .balign 8, 0x90
shape_change_fn_slot:
    .quad 0
physx_shape_change_end:
