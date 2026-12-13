.intel_syntax noprefix
.text
# Wave A6: Zero-cave in-place O(1) hierarchy dirty-bit skip + conservative full-hierarchy clear
# for UnityPlayer!UI::RectTransform::UpdateAnchorPositionIfTransformChanged (RVA 0x673E70),
# replacing RVA 0x673F03..0x673F64 (98 bytes, 0x62 B).
#
# Why:
#   Every TransformHierarchy maintains a 64-bit conservativeCombinedSystemChanged bitmask at
#   [rbx + 0x40] (verified in SetLocalTR @ 0x4C9B0 and TransformChangeDispatch::ClearJob @ 0x67DB18)
#   and total node count int32_t at [rbx + 0x10].
#   Stock UpdateAnchorPositionIfTransformChanged:
#   1. Never tests ([rbx + 0x40] & rbp) before walking parent chains and the full subTreeCount loop.
#   2. Never clears bit rbp (1ULL << gRectTransformGlobalTChangeSystem, RVA 0x1C02178) from
#      [rbx + 0x40] even after walking the entire hierarchy (r8d == 0 && edi == [rbx + 0x10]).
#
# In-place replacement at RVA 0x673F03..0x673F64 (98 bytes, zero calls, zero external incoming
# branches, strictly inside single .pdata entry 0x673E9E..0x673F65 after prolog_sz=0x0F, zero
# overlap with RectReadBeforeWrite at 0x673F90..0x673FAC):
#   1. Test ([rbx + 0x40] & rbp) -> jz 0x674009 (+0x106) O(1) early-out on clean hierarchies.
#   2. Register-clean parent-chain walk (exact semantics of stock 0x673F03..0x673F52 without stack
#      xmm1 spills): walk up parentIndices ([rbx + 0x20]) while parent >= 0 and changeFlags[parent]
#      has bit rbp set.
#   3. Load edi = subTreeCount[r8d] ([rbx + 0x28]); if edi == 0 -> jz 0x674009 (+0x106).
#   4. If walking the ENTIRE hierarchy (r8d == 0 && edi == [rbx + 0x10]), clear bit rbp from
#      [rbx + 0x40] BEFORE entering the loop at 0x673F65 so any managed OnRectTransformDimensionsChange
#      callback that mutates a transform during the walk re-sets [rbx + 0x40] |= rbp via SetLocalTR.
#      Partial subtree walks leave [rbx + 0x40] untouched (100% conservative).
#
# Register contract at 0x673F03 (verified against UnityPlayer.dll BD9605D7A8BC4F21AF766D4707334ADC1):
#   In : rbx = TransformHierarchy*, r8d = nodeIdx, rbp = (1ULL << gRectTransformGlobalTChangeSystem),
#        r12b = sendWillRenderCanvases, r13 = 0, r14 = RectTransform*, rsp unchanged.
#   Out (clean/empty -> jz +0x106 = 0x674009): r12, r13, r14 preserved (rsi/r15 not yet saved;
#        0x674009 restores rdi, rbp, r13, rbx, r14, r12).
#   Out (dirty -> fallthrough +0x62 = 0x673F65): rbx, rbp, r8d (zero-extended), edi = subTreeCount[r8d],
#        r12, r13, r14 preserved. rax, rcx, rdx, r9 dead at 0x673F65 (r9 loaded at 0x673F6A) and 0x674009.

.globl ui_rect_dirty_skip, ui_rect_dirty_skip_end

ui_rect_dirty_skip:
    # 1. O(1) hierarchy dirty check
    test qword ptr [rbx + 0x40], rbp
    jz   ui_rect_dirty_skip + 0x106

    # 2. Walk up dirty ancestors (exact semantics of stock 0x673F03..0x673F52)
    mov  rax, qword ptr [rbx + 0x20]
    mov  r9,  qword ptr [rbx + 0x48]
.Lparent_loop:
    mov  ecx, r8d
    mov  edx, dword ptr [rax + rcx*4]
    test edx, edx
    js   .Lparent_done
    test qword ptr [r9 + rdx*8], rbp
    jz   .Lparent_done
    mov  r8d, edx
    jmp  .Lparent_loop

.Lparent_done:
    # 3. Load subTreeCount[r8d] and early-out if 0
    mov  rax, qword ptr [rbx + 0x28]
    mov  ecx, r8d
    mov  edi, dword ptr [rax + rcx*4]
    test edi, edi
    jz   ui_rect_dirty_skip + 0x106

    # 4. Pre-loop clear of bit rbp on full-hierarchy walks only (r8d == 0 && edi == nodeCount)
    test r8d, r8d
    jnz  .Lenter_loop
    cmp  edi, dword ptr [rbx + 0x10]
    jne  .Lenter_loop
    mov  rax, rbp
    not  rax
    and  qword ptr [rbx + 0x40], rax

.Lenter_loop:
    .nops 98 - (. - ui_rect_dirty_skip)
ui_rect_dirty_skip_end:
