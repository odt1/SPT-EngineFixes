# Clean-room x86-64 GAS inline patch for UnityPlayer!CullLights+0x21
# Target binary: UnityPlayer.dll (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1)
#
# Original 32-byte range at RVA 0x3FC771..0x3FC791:
#   Walks intrusive doubly-linked list [rcx + 8] counting every Light node into r14,
#   branching to 0x3FC7B4 if r14 != 0 else falling through to 0x3FC791.
#
# Inline replacement (32 bytes exact, zero cave needed):
#   Reads O(1) active non-baked light count directly from LightManager::hash_set.size
#   at dword ptr [rcx + 0x1C] (verified in Light::AddToManager / Light::RemoveFromManager),
#   matching FindActiveLights which only iterates the hash_set at [rcx + 0x10].
#   Preserves r8 (= 0), rcx, rsi, and all callee-saved registers.

    .intel_syntax noprefix
    .text

    .globl ef_light_count_inline
    .globl ef_light_count_inline_end
ef_light_count_inline:
    mov     r14d, dword ptr [rcx + 0x1C]    # 44 8B 71 1C (4B) -> zero-extends to r14
    test    r14, r14                        # 4D 85 F6    (3B)
    # 0x3FC771 + 7 = 0x3FC778; rel8 to 0x3FC7B4 is 0x3FC7B4 - 0x3FC77A = +0x3A
    .byte   0x75, 0x3A                      # jne +0x3A -> 0x3FC7B4 (2B)
    # 0x3FC77A + 2 = 0x3FC77C; rel8 to 0x3FC791 is 0x3FC791 - 0x3FC77C = +0x15
    .byte   0xEB, 0x15                      # jmp +0x15 -> 0x3FC791 (2B)
    .rept 21
    nop
    .endr
ef_light_count_inline_end:
