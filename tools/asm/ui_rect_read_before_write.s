.intel_syntax noprefix
.text
# Wave 5 (W5.4c) Patch A: In-place read-before-write replacement for the hot loop body in
# UnityPlayer!UI::RectTransform::UpdateAnchorPositionIfTransformChanged (RVA 0x673E70).
#
# Why:
#   Every canvas update walks every node in the TransformHierarchy subtree (thousands of nodes,
#   often 8+ times per frame). Stock code at RVA 0x673F90..0x673FAC unconditionally masks and
#   writes `changeFlags[rsi] = changeFlags[rsi] & ~bit` BEFORE testing `(changeFlags[rsi] & bit)`,
#   dirtying L1/L2 cache lines on every clean UI transform in the subtree.
#
# Original 29 bytes at RVA 0x673F90..0x673FAC:
#   0x673F90: 48 8B 43 48     mov  rax, qword ptr [rbx+0x48]
#   0x673F94: 41 8B F0        mov  esi, r8d
#   0x673F97: 48 8B 14 F0     mov  rdx, qword ptr [rax+rsi*8]
#   0x673F9B: 48 8D 0C F0     lea  rcx, [rax+rsi*8]
#   0x673F9F: 48 8B C2        mov  rax, rdx
#   0x673FA2: 49 23 C7        and  rax, r15
#   0x673FA5: 48 89 01        mov  qword ptr [rcx], rax
#   0x673FA8: 48 85 D5        test rbp, rdx
#   0x673FAB: 74 45           je   0x673FF2
#
# Register contract (verified against UnityPlayer.dll BD9605D7A8BC4F21AF766D4707334ADC1):
#   In : rbx = TransformHierarchy*, r8d = node index, rbp = (1ULL << globalChangeBit),
#        r15 = ~rbp, edi = remaining count, r9/r10/r12/r13/r14 live across loop.
#   Out (clean -> je 0x673FF2, offset +0x62): rsi = zero-extended r8d; changeFlags[rsi] NOT written;
#        rax overwritten at 0x673FF2 (mov rax, [rbx+0x70]); rcx/rdx dead.
#   Out (dirty -> fallthrough 0x673FAD, offset +0x1D): rsi = zero-extended r8d; changeFlags[rsi] &= r15;
#        rax/rcx/rdx immediately overwritten at 0x673FAD..0x673FB8.
#
# Safety:
#   0 calls and 0 interior jump targets in [0x673F90, 0x673FAD); loop back-edge at 0x673FFD targets
#   exact entry 0x673F90. Baseline x86-64 only, patched in-place via EngineFixesPatchBytesSafe.
#
# Target build: Unity 2022.3.43f1 (UnityPlayer_Win64_player_mono_x64.pdb id BD9605D7A8BC4F21AF766D4707334ADC1).

.globl ui_rect_rbw, ui_rect_rbw_end

ui_rect_rbw:
    mov rax, qword ptr [rbx + 0x48]
    mov esi, r8d
    mov rdx, qword ptr [rax + rsi*8]
    test rbp, rdx
    je ui_rect_rbw + 0x62
    and rdx, r15
    mov qword ptr [rax + rsi*8], rdx
    .fill 29 - (. - ui_rect_rbw), 1, 0x90
ui_rect_rbw_end:
