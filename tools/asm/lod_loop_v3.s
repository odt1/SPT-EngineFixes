.intel_syntax noprefix
.text
# Wave B1+A1: Thin baseline x86-64 trampoline for the perspective loop of
# UnityPlayer!LODGroupManager::CalculateLODMasks (RVA 0x4FC7C0 -> back_slot RVA 0x4FC872)
# in UnityPlayer.dll 2022.3.43f1 (PDB id BD9605D7A8BC4F21AF766D4707334ADC1).
#
# Calls stateless AVX2 / SSE2 C11 kernel in EngineFixesNative.dll (Native/lodloop.c:
# EngineFixesLodLoopV3Avx2 or EngineFixesLodLoopV3Sse2) with a stack-allocated 64-byte
# LodLoopV3Context, then resumes UnityPlayer's epilogue at RVA 0x4FC872.
#
# Live entry state at 0x4FC7C0:
#   rsp % 16 == 0 (5 pushes + sub rsp, 0x60 in prologue)
#   rsi        = LODGroupManager* manager
#   r12        = LODParameters* params
#   [rsp+0xA8] = uint8_t* masks
#   rbp        = &fades[1] (so rbp - 4 == &fades[0])
#   r14        = uint64_t count
#   r15b       = uint8_t maxLodBit
#   xmm6       = float distScaleSq
#   xmm7       = float fadeParam
#
# A1 Multi-manager guard:
#   Computes isPrimary = (runtime != NULL && runtime->globalMgrSlot != NULL &&
#                         manager == *(runtime->globalMgrSlot)) where globalMgrSlot
#   points to UnityPlayer + 0x1CF96A0 (gLODGroupManager). Secondary Terrain tree
#   LODGroupManagers pass isPrimary = 0 so they run cleanly without touching our
#   global forced-cull bitset or passCounter.
#
# Preserves rsp (% 16 == 0), Unity's entire frame [entry_rsp+0x00..0xB0], and all
# Win64 non-volatile GPRs (rbx, rbp, rsi, rdi, r12..r15) and xmm6..xmm15.
# Zero VEX/AVX/SSE4/BMI instructions in the trampoline itself.
#
# Patch site: exact 19 bytes at RVA 0x4FC7C0 -> E9 rel32 (5B) + 14 NOPs.
# Address slots (filled at runtime):
#   lod_v3_fn_slot      = EngineFixesLodLoopV3Avx2 or EngineFixesLodLoopV3Sse2
#   lod_v3_back_slot    = UnityPlayer + 0x4FC872
#   lod_v3_runtime_slot = permanent 32-byte LodLoopV3Runtime struct

.globl lod_loop_v3_trampoline, lod_loop_v3_end
.globl lod_v3_fn_slot, lod_v3_back_slot, lod_v3_runtime_slot

lod_loop_v3_trampoline:
    sub       rsp, 0x60
    mov       qword ptr [rsp + 0x20], rsi
    mov       qword ptr [rsp + 0x28], r12
    mov       rax, qword ptr [rsp + 0x108]
    mov       qword ptr [rsp + 0x30], rax
    lea       rax, [rbp - 4]
    mov       qword ptr [rsp + 0x38], rax
    mov       qword ptr [rsp + 0x40], r14
    movss     dword ptr [rsp + 0x48], xmm6
    movss     dword ptr [rsp + 0x4C], xmm7
    movzx     eax, r15b
    mov       dword ptr [rsp + 0x50], eax

    mov       rdx, qword ptr [rip + lod_v3_runtime_slot]
    mov       qword ptr [rsp + 0x58], rdx
    xor       eax, eax
    test      rdx, rdx
    jz        .Lv3_store_primary
    mov       r8, qword ptr [rdx + 0x08]
    test      r8, r8
    jz        .Lv3_store_primary
    mov       r9, qword ptr [r8]
    test      r9, r9
    jz        .Lv3_store_primary
    cmp       rsi, r9
    sete      al
.Lv3_store_primary:
    mov       dword ptr [rsp + 0x54], eax

    lea       rcx, [rsp + 0x20]
    call      qword ptr [rip + lod_v3_fn_slot]
    add       rsp, 0x60
    jmp       qword ptr [rip + lod_v3_back_slot]

.balign 8, 0x90
lod_v3_fn_slot:
    .quad 0
lod_v3_back_slot:
    .quad 0
lod_v3_runtime_slot:
    .quad 0
lod_loop_v3_end:
