# Wave 5A: Clean-room GAS fast-path caves for the 9 hottest Unity C#->C++ scripting icalls
# in UnityPlayer.dll (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1).
#
# Every patched entry point uses a 5B (or 7B for Component_Get_Custom_PropGameObject) E9 rel32
# jump at function entry strictly within .pdata UNWIND_INFO SizeOfProlog, with zero internal
# branch targets inside the stolen prologue and zero RIP-relative operands in stolen bytes.
# All non-fast-path cases (null wrapper, destroyed native ptr, missing GameObject/Transform,
# weak/uncached/stale wrapper, or active TransformAccessJob fence) preserve every argument
# register untouched, replay the exact stolen prologue bytes, and jump to entry + stolenLen.
#
# Sites:
#   1. ef_behaviour_get_enabled     (0xA27E0, 5B stolen -> 0xA27E5; COMDAT-folded 6x get_enabled)
#   2. ef_comp_get_transform        (0xF8800, 5B stolen -> 0xF8805; 4-cond strong wrapper proof)
#   3. ef_comp_get_gameobject       (0xF8BB0, 7B stolen -> 0xF8BB7; 4-cond strong wrapper proof)
#   4. ef_go_get_transform          (0xFD2D0, 5B stolen -> 0xFD2D5; 4-cond strong wrapper proof)
#   5. ef_transform_get_position    (0x1120D0, 5B stolen -> 0x1120D5; leaf tail-call -> 0x6779B0)
#   6. ef_transform_get_rotation    (0x112850, 5B stolen -> 0x112855; 16B aligned sret -> 0x4C210)
#   7. ef_transform_set_pos_rot     (0x1136F0, 5B stolen -> 0x1136F5; leaf tail-call -> 0x677460)
#   8. ef_transform_set_rot         (0x1129C0, 5B stolen -> 0x1129C5; leaf tail-call -> 0x676DC0)
#   9. ef_transform_get_has_changed (0x116380, 5B stolen -> 0x116385; leaf bit test, shift @ 0x1C02248)

    .intel_syntax noprefix
    .text

    .globl ef_behaviour_get_enabled, behaviour_get_enabled_back_slot, ef_behaviour_get_enabled_end
    .globl ef_comp_get_transform, comp_get_transform_back_slot, ef_comp_get_transform_end
    .globl ef_comp_get_gameobject, comp_get_gameobject_back_slot, ef_comp_get_gameobject_end
    .globl ef_go_get_transform, go_get_transform_back_slot, ef_go_get_transform_end
    .globl ef_transform_get_position, tr_get_pos_target_slot, tr_get_pos_back_slot, ef_transform_get_position_end
    .globl ef_transform_get_rotation, tr_get_rot_calc_slot, tr_get_rot_back_slot, ef_transform_get_rotation_end
    .globl ef_transform_set_pos_rot, tr_set_pos_rot_target_slot, tr_set_pos_rot_back_slot, ef_transform_set_pos_rot_end
    .globl ef_transform_set_rot, tr_set_rot_target_slot, tr_set_rot_back_slot, ef_transform_set_rot_end
    .globl ef_transform_get_has_changed, tr_has_changed_shift_slot, tr_has_changed_back_slot, ef_transform_get_has_changed_end

# -----------------------------------------------------------------------------
# 1. Behaviour_Get_Custom_PropEnabled (RVA 0xA27E0, COMDAT-folded 6x get_enabled)
#    Win64 ABI: uint8_t (ScriptingBackendNativeObjectPtrOpaque* rcx)
#    Stolen 5B: 48 89 5C 24 18 (mov [rsp+0x18], rbx) -> resume 0xA27E5
# -----------------------------------------------------------------------------
    .balign 16, 0x90
ef_behaviour_get_enabled:
    test rcx, rcx
    jz   .Lbeh_en_slow
    mov  rax, qword ptr [rcx + 0x10]
    test rax, rax
    jz   .Lbeh_en_slow
    mov  rcx, rax
    mov  rax, qword ptr [rcx]
    jmp  qword ptr [rax + 0xC8]
.Lbeh_en_slow:
    mov  qword ptr [rsp + 0x18], rbx
    jmp  qword ptr [rip + behaviour_get_enabled_back_slot]
    .balign 8, 0x90
behaviour_get_enabled_back_slot:
    .quad 0
ef_behaviour_get_enabled_end:

# -----------------------------------------------------------------------------
# 2. Component_Get_Custom_PropTransform (RVA 0xF8800)
#    Win64 ABI: void* (ScriptingBackendNativeObjectPtrOpaque* rcx)
#    Stolen 5B: 40 55 53 56 57 (push rbp; push rbx; push rsi; push rdi) -> resume 0xF8805
#    4-condition strong wrapper proof on Transform* (rdx):
#      [rdx+0x20]==2, [rdx+0x18]!=0, rax=[rdx+0x28]!=0, [rax+0x10]==rdx
# -----------------------------------------------------------------------------
    .balign 16, 0x90
ef_comp_get_transform:
    test rcx, rcx
    jz   .Lcomp_tr_slow
    mov  rax, qword ptr [rcx + 0x10]
    test rax, rax
    jz   .Lcomp_tr_slow
    mov  rax, qword ptr [rax + 0x30]
    test rax, rax
    jz   .Lcomp_tr_slow
    cmp  qword ptr [rax + 0x40], 0
    jz   .Lcomp_tr_slow
    mov  rax, qword ptr [rax + 0x30]
    test rax, rax
    jz   .Lcomp_tr_slow
    mov  rdx, qword ptr [rax + 0x08]
    test rdx, rdx
    jz   .Lcomp_tr_slow
    cmp  dword ptr [rdx + 0x20], 2
    jne  .Lcomp_tr_slow
    cmp  qword ptr [rdx + 0x18], 0
    je   .Lcomp_tr_slow
    mov  rax, qword ptr [rdx + 0x28]
    test rax, rax
    jz   .Lcomp_tr_slow
    cmp  qword ptr [rax + 0x10], rdx
    jne  .Lcomp_tr_slow
    ret
.Lcomp_tr_slow:
    push rbp
    push rbx
    push rsi
    push rdi
    jmp  qword ptr [rip + comp_get_transform_back_slot]
    .balign 8, 0x90
comp_get_transform_back_slot:
    .quad 0
ef_comp_get_transform_end:

# -----------------------------------------------------------------------------
# 3. Component_Get_Custom_PropGameObject (RVA 0xF8BB0)
#    Win64 ABI: void* (ScriptingBackendNativeObjectPtrOpaque* rcx)
#    Stolen 7B: 40 55 53 57 48 8B EC (push rbp; push rbx; push rdi; mov rbp, rsp) -> resume 0xF8BB7
#    4-condition strong wrapper proof on GameObject* (rdx).
# -----------------------------------------------------------------------------
    .balign 16, 0x90
ef_comp_get_gameobject:
    test rcx, rcx
    jz   .Lcomp_go_slow
    mov  rax, qword ptr [rcx + 0x10]
    test rax, rax
    jz   .Lcomp_go_slow
    mov  rdx, qword ptr [rax + 0x30]
    test rdx, rdx
    jz   .Lcomp_go_slow
    cmp  dword ptr [rdx + 0x20], 2
    jne  .Lcomp_go_slow
    cmp  qword ptr [rdx + 0x18], 0
    je   .Lcomp_go_slow
    mov  rax, qword ptr [rdx + 0x28]
    test rax, rax
    jz   .Lcomp_go_slow
    cmp  qword ptr [rax + 0x10], rdx
    jne  .Lcomp_go_slow
    ret
.Lcomp_go_slow:
    push rbp
    push rbx
    push rdi
    mov  rbp, rsp
    jmp  qword ptr [rip + comp_get_gameobject_back_slot]
    .balign 8, 0x90
comp_get_gameobject_back_slot:
    .quad 0
ef_comp_get_gameobject_end:

# -----------------------------------------------------------------------------
# 4. GameObject_Get_Custom_PropTransform (RVA 0xFD2D0)
#    Win64 ABI: void* (ScriptingBackendNativeObjectPtrOpaque* rcx)
#    Stolen 5B: 40 55 53 41 56 (push rbp; push rbx; push r14) -> resume 0xFD2D5
#    4-condition strong wrapper proof on Transform* (rdx).
# -----------------------------------------------------------------------------
    .balign 16, 0x90
ef_go_get_transform:
    test rcx, rcx
    jz   .Lgo_tr_slow
    mov  rax, qword ptr [rcx + 0x10]
    test rax, rax
    jz   .Lgo_tr_slow
    cmp  qword ptr [rax + 0x40], 0
    jz   .Lgo_tr_slow
    mov  rax, qword ptr [rax + 0x30]
    test rax, rax
    jz   .Lgo_tr_slow
    mov  rdx, qword ptr [rax + 0x08]
    test rdx, rdx
    jz   .Lgo_tr_slow
    cmp  dword ptr [rdx + 0x20], 2
    jne  .Lgo_tr_slow
    cmp  qword ptr [rdx + 0x18], 0
    je   .Lgo_tr_slow
    mov  rax, qword ptr [rdx + 0x28]
    test rax, rax
    jz   .Lgo_tr_slow
    cmp  qword ptr [rax + 0x10], rdx
    jne  .Lgo_tr_slow
    ret
.Lgo_tr_slow:
    push rbp
    push rbx
    push r14
    jmp  qword ptr [rip + go_get_transform_back_slot]
    .balign 8, 0x90
go_get_transform_back_slot:
    .quad 0
ef_go_get_transform_end:

# -----------------------------------------------------------------------------
# 5. Transform_CUSTOM_get_position_Injected (RVA 0x1120D0)
#    Win64 ABI: void (ScriptingBackendNativeObjectPtrOpaque* rcx, Vector3f& rdx)
#    Stolen 5B: 48 89 5C 24 10 (mov [rsp+0x10], rbx) -> resume 0x1120D5
#    Transform::GetPosition (RVA 0x6779B0) takes (Transform* rcx, Vector3f* sret rdx),
#    handles TransformAccessJob fence itself, and writes 12B via unaligned-safe movss
#    in its epilogue only -> exact zero-frame leaf tail-call.
# -----------------------------------------------------------------------------
    .balign 16, 0x90
ef_transform_get_position:
    test rcx, rcx
    jz   .Ltr_get_pos_slow
    mov  rax, qword ptr [rcx + 0x10]
    test rax, rax
    jz   .Ltr_get_pos_slow
    mov  rcx, rax
    jmp  qword ptr [rip + tr_get_pos_target_slot]
.Ltr_get_pos_slow:
    mov  qword ptr [rsp + 0x10], rbx
    jmp  qword ptr [rip + tr_get_pos_back_slot]
    .balign 8, 0x90
tr_get_pos_target_slot:
    .quad 0
tr_get_pos_back_slot:
    .quad 0
ef_transform_get_position_end:

# -----------------------------------------------------------------------------
# 6. Transform_CUSTOM_get_rotation_Injected (RVA 0x112850)
#    Win64 ABI: void (ScriptingBackendNativeObjectPtrOpaque* rcx, Quaternionf& rdx)
#    Stolen 5B: 48 89 5C 24 10 (mov [rsp+0x10], rbx) -> resume 0x112855
#    CalculateGlobalRotation (RVA 0x4C210) takes (Quaternionf* sret_aligned16 rcx,
#    const TransformAccessReadOnly* rdx) and executes aligned `pxor xmm3, [r10]` on sret,
#    so we allocate a 16B-aligned stack buffer [rsp+0x20..0x2F] (RSP%16==0 after sub 0x38),
#    then copy via movaps/movups to caller's unaligned out Quaternionf&.
# -----------------------------------------------------------------------------
    .balign 16, 0x90
ef_transform_get_rotation:
    test rcx, rcx
    jz   .Ltr_get_rot_slow
    mov  rax, qword ptr [rcx + 0x10]
    test rax, rax
    jz   .Ltr_get_rot_slow
    mov  r8, qword ptr [rax + 0x38]
    test r8, r8
    jz   .Ltr_get_rot_slow
    cmp  qword ptr [r8], 0
    jne  .Ltr_get_rot_slow
    sub  rsp, 0x38
    mov  qword ptr [rsp + 0x30], rdx
    lea  rcx, [rsp + 0x20]
    lea  rdx, [rax + 0x38]
    call qword ptr [rip + tr_get_rot_calc_slot]
    movaps xmm0, xmmword ptr [rax]
    mov  rdx, qword ptr [rsp + 0x30]
    movups xmmword ptr [rdx], xmm0
    add  rsp, 0x38
    ret
.Ltr_get_rot_slow:
    mov  qword ptr [rsp + 0x10], rbx
    jmp  qword ptr [rip + tr_get_rot_back_slot]
    .balign 8, 0x90
tr_get_rot_calc_slot:
    .quad 0
tr_get_rot_back_slot:
    .quad 0
ef_transform_get_rotation_end:

# -----------------------------------------------------------------------------
# 7. Transform_CUSTOM_SetPositionAndRotation_Injected (RVA 0x1136F0)
#    Win64 ABI: void (ScriptingBackendNativeObjectPtrOpaque* rcx, const Vector3f& rdx, const Quaternionf& r8)
#    Stolen 5B: 48 89 5C 24 10 (mov [rsp+0x10], rbx) -> resume 0x1136F5
#    Transform::SetPositionAndRotation (RVA 0x677460) takes (Transform* rcx, const Vector3f& rdx, const Quaternionf& r8).
# -----------------------------------------------------------------------------
    .balign 16, 0x90
ef_transform_set_pos_rot:
    test rcx, rcx
    jz   .Ltr_set_pos_rot_slow
    mov  rax, qword ptr [rcx + 0x10]
    test rax, rax
    jz   .Ltr_set_pos_rot_slow
    mov  rcx, rax
    jmp  qword ptr [rip + tr_set_pos_rot_target_slot]
.Ltr_set_pos_rot_slow:
    mov  qword ptr [rsp + 0x10], rbx
    jmp  qword ptr [rip + tr_set_pos_rot_back_slot]
    .balign 8, 0x90
tr_set_pos_rot_target_slot:
    .quad 0
tr_set_pos_rot_back_slot:
    .quad 0
ef_transform_set_pos_rot_end:

# -----------------------------------------------------------------------------
# 8. Transform_CUSTOM_set_rotation_Injected (RVA 0x1129C0)
#    Win64 ABI: void (ScriptingBackendNativeObjectPtrOpaque* rcx, const Quaternionf& rdx)
#    Stolen 5B: 48 89 5C 24 10 (mov [rsp+0x10], rbx) -> resume 0x1129C5
#    Transform::SetRotation (RVA 0x676DC0) takes (Transform* rcx, const Quaternionf& rdx).
# -----------------------------------------------------------------------------
    .balign 16, 0x90
ef_transform_set_rot:
    test rcx, rcx
    jz   .Ltr_set_rot_slow
    mov  rax, qword ptr [rcx + 0x10]
    test rax, rax
    jz   .Ltr_set_rot_slow
    mov  rcx, rax
    jmp  qword ptr [rip + tr_set_rot_target_slot]
.Ltr_set_rot_slow:
    mov  qword ptr [rsp + 0x10], rbx
    jmp  qword ptr [rip + tr_set_rot_back_slot]
    .balign 8, 0x90
tr_set_rot_target_slot:
    .quad 0
tr_set_rot_back_slot:
    .quad 0
ef_transform_set_rot_end:

# -----------------------------------------------------------------------------
# 9. Transform_Get_Custom_PropHasChanged (RVA 0x116380)
#    Win64 ABI: uint8_t (ScriptingBackendNativeObjectPtrOpaque* rcx)
#    Stolen 5B: 48 89 5C 24 20 (mov [rsp+0x20], rbx) -> resume 0x116385
#    Zero-frame leaf bit test using runtime global shift at unityBase + 0x1C02248.
# -----------------------------------------------------------------------------
    .balign 16, 0x90
ef_transform_get_has_changed:
    test rcx, rcx
    jz   .Ltr_has_changed_slow
    mov  rax, qword ptr [rcx + 0x10]
    test rax, rax
    jz   .Ltr_has_changed_slow
    mov  r8, qword ptr [rax + 0x38]
    test r8, r8
    jz   .Ltr_has_changed_slow
    cmp  qword ptr [r8], 0
    jne  .Ltr_has_changed_slow
    mov  r9, qword ptr [r8 + 0x48]
    test r9, r9
    jz   .Ltr_has_changed_slow
    mov  r11, qword ptr [rip + tr_has_changed_shift_slot]
    mov  ecx, dword ptr [r11]
    mov  r10d, 1
    shl  r10, cl
    mov  edx, dword ptr [rax + 0x40]
    xor  eax, eax
    test qword ptr [r9 + rdx*8], r10
    setne al
    ret
.Ltr_has_changed_slow:
    mov  qword ptr [rsp + 0x20], rbx
    jmp  qword ptr [rip + tr_has_changed_back_slot]
    .balign 8, 0x90
tr_has_changed_shift_slot:
    .quad 0
tr_has_changed_back_slot:
    .quad 0
ef_transform_get_has_changed_end:
