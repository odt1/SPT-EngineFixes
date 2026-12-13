# EngineFixes zero-cave in-place patches for UnityPlayer.dll culling and mesh-prep jobs
# (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1).
#
# 1. Unity.PrepareMeshNoDupFlatten (PrepareMeshRenderNodes<1>, RVA 0x506038..0x50603B, 4B):
#    Exact duplicate read-only call to BaseRenderer::CanFlattenSharedMaterialData<1>(rsi + 0x38)
#    at RVA 0x506038..0x506048, already evaluated at RVA 0x505FF2..0x506002 with zero intervening
#    writes or calls. Replaced with a 4B jmp short (+0x11 -> 0x506049) over only the leading
#    `lea rcx, [rsi + 0x38]`, leaving `call 0x3825C0` and its return address 0x506041..0x506048
#    untouched so suspended sibling threads inside the callee return safely on live apply/restore.
#    rax/rcx are immediately overwritten on both fallthrough (0x506049/0x506057) and je 0x5062E9.
#
# 2. Unity.CullDynamicLodFirst (CullDynamicObjectsJob, RVA 0x3C3DB1..0x3C3DF6, 70B):
#    Short-circuits the L2-resident LODDataArray visibility mask BEFORE dereferencing cold
#    BaseRenderer+0x108 (forceRenderingOff), while keeping exact renderer != NULL and bit-29
#    hidden checks first. Skip target: 0x3C3E06 (+0x55); visible fallthrough: 0x3C3DF7 (+0x46).
#    Live regs preserved: rbx, rbp, rdx, r9, r10, r11, r12, r13, r14, r15 (r15b == 0), rsp.
#    Scratch dead after +0x46 and at +0x55: rax, rcx, r8.
#
# 3. Unity.ShadowKernel8LodFirst (ProcessShadowCasterNodeVisibilityAndCullWithoutUmbra_Kernel<0,8>,
#    RVA 0x411B82..0x411BD0, 79B):
#    Same lossless LOD-before-forceRenderingOff reorder. Skip: 0x411CC8 (+0x146); fallthrough:
#    0x411BD1 (+0x4F). Live regs preserved: rbx, rbp, rdx, rdi, r9..r15, rsp, xmm*.
#    Scratch dead after +0x4F and at +0x146: rax, rcx, r8.
#
# 4. Unity.ShadowKernel12LodFirst (ProcessShadowCasterNodeVisibilityAndCullWithoutUmbra_Kernel<0,12>,
#    RVA 0x412582..0x4125D0, 79B):
#    Same lossless LOD-before-forceRenderingOff reorder. Skip: 0x412725 (+0x1A3); fallthrough:
#    0x4125D1 (+0x4F). Live regs preserved: rbx, rbp, rdx, rsi, r9..r15, rsp, xmm*.
#    Scratch dead after +0x4F and at +0x1A3: rax, rcx, r8.

    .intel_syntax noprefix
    .text
    .globl prepare_mesh_skip, prepare_mesh_skip_end
    .globl cull_dynamic_lod_first, cull_dynamic_lod_first_end
    .globl shadow_kernel8_lod_first, shadow_kernel8_lod_first_end
    .globl shadow_kernel12_lod_first, shadow_kernel12_lod_first_end

# 1. PrepareMeshRenderNodes<1> RVA 0x506038..0x50603B (4 bytes; jmp short +0x11 -> 0x506049)
prepare_mesh_skip:
    jmp  .Lafter_dup_flatten
    nop
    nop
prepare_mesh_skip_end:
    .space 13
.Lafter_dup_flatten:

# 2. CullDynamicObjectsJob RVA 0x3C3DB1..0x3C3DF6 (70 bytes; skip +0x55, fallthrough +0x46)
    .balign 16, 0x90
cull_dynamic_lod_first:
    cmp  qword ptr [rdx - 0x14], 0
    je   cull_dynamic_lod_first + 0x55
    bt   r8d, 0x1d
    jb   cull_dynamic_lod_first + 0x55
    and  r8d, 0x0fffffff
    jz   .Lcd_check_force_off
    movzx eax, word ptr [rdx - 0x4]
    lea  rcx, [rax + rax*2]
    mov  rax, qword ptr [r11 + 0x1b8]
    mov  rax, qword ptr [rax + rcx*8]
    movzx ecx, byte ptr [r8 + rax]
    test byte ptr [rdx - 0x2], cl
    je   cull_dynamic_lod_first + 0x55
.Lcd_check_force_off:
    mov  rax, qword ptr [rdx - 0x14]
    cmp  byte ptr [rax + 0x108], r15b
    jne  cull_dynamic_lod_first + 0x55
    .nops 70 - (. - cull_dynamic_lod_first)
cull_dynamic_lod_first_end:

# 3. ShadowKernel<0,8> RVA 0x411B82..0x411BD0 (79 bytes; skip +0x146, fallthrough +0x4F)
    .balign 16, 0x90
shadow_kernel8_lod_first:
    cmp  qword ptr [rdx - 0x14], 0
    je   shadow_kernel8_lod_first + 0x146
    bt   r8d, 0x1d
    jb   shadow_kernel8_lod_first + 0x146
    and  r8d, 0x0fffffff
    jz   .Lsk8_check_force_off
    movzx eax, word ptr [rdx - 0x4]
    lea  rax, [rax + rax*2]
    mov  rax, qword ptr [r14 + rax*8]
    movzx ecx, byte ptr [r8 + rax]
    test byte ptr [rdx - 0x2], cl
    je   shadow_kernel8_lod_first + 0x146
.Lsk8_check_force_off:
    mov  rax, qword ptr [rdx - 0x14]
    cmp  byte ptr [rax + 0x108], 0
    jne  shadow_kernel8_lod_first + 0x146
    .nops 79 - (. - shadow_kernel8_lod_first)
shadow_kernel8_lod_first_end:

# 4. ShadowKernel<0,12> RVA 0x412582..0x4125D0 (79 bytes; skip +0x1A3, fallthrough +0x4F)
    .balign 16, 0x90
shadow_kernel12_lod_first:
    cmp  qword ptr [rdx - 0x14], 0
    je   shadow_kernel12_lod_first + 0x1A3
    bt   r8d, 0x1d
    jb   shadow_kernel12_lod_first + 0x1A3
    and  r8d, 0x0fffffff
    jz   .Lsk12_check_force_off
    movzx eax, word ptr [rdx - 0x4]
    lea  rax, [rax + rax*2]
    mov  rax, qword ptr [r14 + rax*8]
    movzx ecx, byte ptr [r8 + rax]
    test byte ptr [rdx - 0x2], cl
    je   shadow_kernel12_lod_first + 0x1A3
.Lsk12_check_force_off:
    mov  rax, qword ptr [rdx - 0x14]
    cmp  byte ptr [rax + 0x108], 0
    jne  shadow_kernel12_lod_first + 0x1A3
    .nops 79 - (. - shadow_kernel12_lod_first)
shadow_kernel12_lod_first_end:
