.intel_syntax noprefix
.text
# W3b-Props: STLF-free caves for UnityPlayer!ShaderLab::PropertyLocationFrom and
# ShaderLab::shaderprops::{GetFloat, GetInt, GetVector, GetMatrix}.
#
# Why:
#   1. PropertyLocationFrom (RVA 0x667A70) stores [out+0x00] (8B), [out+0x08] (4B), [out+0x0C] (4B),
#      and [out+0x10] (4B), immediately followed by callers reading movups [rax] (16B) and
#      movsd [rax+0x10] (8B) -> guaranteed 15-20 cycle store-to-load forwarding (STLF) stalls.
#   2. GetFloat (0x667B20), GetInt (0x667D10), GetVector (0x667F10), and GetMatrix (0x668110) build
#      a 5-register-save + 64B stack frame even for builtin properties, copy PropertyLocation through
#      a stack temporary with 8B+4B+4B+4B stores -> 16B+8B loads (double STLF stall), and run an
#      unpatched branch-heavy inlined std::lower_bound on the global property sheet.
#
# All 5 caves patch only entry prologues with 0 calls (20B at 0x667A70; 15B at 0x667B20/D10/F10/8110),
# use baseline SSE2 only (zero AVX/vzeroupper), write PropertyLocation directly to [out] as ONE 16B
# movups + ONE 8B mov qword (matching callers' movups+movsd for zero-stall STLF end-to-end), tail-call
# PropertyLocationFrom as a 5-instruction leaf on builtin params, and route both local and global sheet
# lookups through FindPropertyIndex (RVA 0x46E10).
#
# Target build: Unity 2022.3.43f1 (UnityPlayer_Win64_player_mono_x64.pdb id BD9605D7A8BC4F21AF766D4707334ADC1).
# Runs on MainThread, RenderThread, and JobWorkers: patched via EngineFixesPatchBytesSafe.
# Note: Get* sheet-path caves allocate sub rsp, 0x28 in unregistered VirtualAlloc pages without
# RtlAddFunctionTable (original .pdata has flags=0 / no SEH handlers), so ETW/WPR stack samples
# landing inside the sheet-lookup path or inside FindPropertyIndex called from Get* may truncate.

.globl prop_loc_from, prop_loc_from_slot_tbl, prop_loc_from_end
.globl get_float, get_float_slot_prop_loc, get_float_slot_find_prop, get_float_slot_def, get_float_end
.globl get_int, get_int_slot_prop_loc, get_int_slot_find_prop, get_int_slot_def, get_int_end
.globl get_vector, get_vector_slot_prop_loc, get_vector_slot_find_prop, get_vector_slot_def, get_vector_end
.globl get_matrix, get_matrix_slot_prop_loc, get_matrix_slot_find_prop, get_matrix_slot_def, get_matrix_end

# ShaderLab::PropertyLocationFrom(rcx=out, rdx=builtins, r8d=nameId) -> rax=out
# Entry patch site: RVA 0x667A70, 20 bytes exact, pure leaf.
prop_loc_from:
    mov r9, rcx
    mov r10d, r8d
    and r10d, 0x3FFFFFFF
    and r8d, 0xC0000000
    cmp r8d, 0x80000000
    je .Lplf_mat
    cmp r8d, 0xC0000000
    je .Lplf_tex
    cmp r8d, 0x40000000
    je .Lplf_vec
    xor r8d, r8d
    xor eax, eax
    jmp .Lplf_store
.Lplf_vec:
    mov eax, r10d
    shl rax, 4
    lea r8, [rdx + rax + 4]
    mov rax, [rip + prop_loc_from_slot_tbl]
    mov rax, [rax]
    mov rcx, [rax + 0x60]
    movzx eax, word ptr [rcx + r10*2]
    jmp .Lplf_store
.Lplf_tex:
    lea rcx, [r10 + r10*2]
    mov eax, 1
    lea r8, [rdx + rcx*8 + 0xCF4]
    jmp .Lplf_store
.Lplf_mat:
    mov eax, r10d
    shl rax, 6
    lea r8, [rdx + rax + 0x7B4]
    mov rax, [rip + prop_loc_from_slot_tbl]
    mov rax, [rax]
    mov rcx, [rax + 0xA0]
    movzx eax, word ptr [rcx + r10*2]
.Lplf_store:
    shl rax, 32
    or rax, r10
    movq xmm0, r8
    movq xmm1, rax
    punpcklqdq xmm0, xmm1
    movups [r9], xmm0
    mov qword ptr [r9 + 0x10], 2
    mov rax, r9
    ret
.balign 8, 0x90
prop_loc_from_slot_tbl:
    .quad 0
prop_loc_from_end:

# Macro emitting a Get{Float,Int,Vector,Matrix} cave:
#   rcx = PropertyLocation* out
#   rdx = const ShaderPropertySheet* localSheet
#   r8  = const ShaderPropertySheet* globalSheet
#   r9d = int32_t nameId
#   [rsp + 0x28] = const BuiltinShaderParamValues* builtins
#   returns rax = out
.macro EMIT_GET_PROP name, prop_type, base_off
.balign 16, 0x90
\name:
    cmp r9d, -1
    je .L_\name\()_invalid
    test r9d, 0xC0000000
    jz .L_\name\()_sheet
    mov rdx, [rsp + 0x28]
    mov r8d, r9d
    jmp qword ptr [rip + \name\()_slot_prop_loc]
.L_\name\()_invalid:
    mov rax, [rip + \name\()_slot_def]
    movq xmm0, rax
    mov rax, 0x00000001FFFFFFFF
    movq xmm1, rax
    punpcklqdq xmm0, xmm1
    movups [rcx], xmm0
    mov qword ptr [rcx + 0x10], 3
    mov rax, rcx
    ret
.L_\name\()_sheet:
    mov [rsp + 0x08], rbx
    mov [rsp + 0x10], rbp
    mov [rsp + 0x18], rsi
    mov [rsp + 0x20], rdi
    sub rsp, 0x28
    mov rdi, rcx
    mov rsi, rdx
    mov rbp, r8
    mov ebx, r9d
    mov rcx, rsi
    mov edx, ebx
.if \prop_type == 0
    xor r8d, r8d
.else
    mov r8d, \prop_type
.endif
    call qword ptr [rip + \name\()_slot_find_prop]
    test eax, eax
    jns .L_\name\()_local
    mov rcx, rbp
    mov edx, ebx
.if \prop_type == 0
    xor r8d, r8d
.else
    mov r8d, \prop_type
.endif
    call qword ptr [rip + \name\()_slot_find_prop]
    test eax, eax
    js .L_\name\()_not_found
    mov rsi, rbp
    mov r10d, 1
    jmp .L_\name\()_unpack
.L_\name\()_local:
    xor r10d, r10d
.L_\name\()_unpack:
    movsxd rcx, eax
    mov rax, [rsi + 0x30]
    mov r8, [rax + rcx*8]
    mov edx, r8d
    shr r8, 20
    and edx, 0xFFFFF
    and r8d, 0xFFFFF
    add edx, dword ptr [rsi + \base_off]
    xor ecx, ecx
    test edx, edx
    js .L_\name\()_null_ptr
    movsxd rcx, edx
    add rcx, [rsi + 0x50]
.L_\name\()_null_ptr:
    shl r8, 32
    mov eax, edx
    or r8, rax
    movq xmm0, rcx
    movq xmm1, r8
    punpcklqdq xmm0, xmm1
    movups [rdi], xmm0
    mov qword ptr [rdi + 0x10], r10
    jmp .L_\name\()_epilog
.L_\name\()_not_found:
    mov rax, [rip + \name\()_slot_def]
    movq xmm0, rax
    mov rax, 0x00000001FFFFFFFF
    movq xmm1, rax
    punpcklqdq xmm0, xmm1
    movups [rdi], xmm0
    mov qword ptr [rdi + 0x10], 4
.L_\name\()_epilog:
    mov rax, rdi
    add rsp, 0x28
    mov rbx, [rsp + 0x08]
    mov rbp, [rsp + 0x10]
    mov rsi, [rsp + 0x18]
    mov rdi, [rsp + 0x20]
    ret
.balign 8, 0x90
\name\()_slot_prop_loc:
    .quad 0
\name\()_slot_find_prop:
    .quad 0
\name\()_slot_def:
    .quad 0
\name\()_end:
.endm

EMIT_GET_PROP get_float,  0, 0xB0
EMIT_GET_PROP get_int,    1, 0xB8
EMIT_GET_PROP get_vector, 2, 0xC0
EMIT_GET_PROP get_matrix, 3, 0xC8
