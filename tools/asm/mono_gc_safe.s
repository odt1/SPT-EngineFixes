.intel_syntax noprefix
.text
# W3-S7: Fast paths for the 4 hot cooperative-GC safe-region stubs in mono-2.0-bdwgc.dll.
#
# Unity Mono runs in PREEMPTIVE suspend mode (mono_threads_suspend_policy_hidden_dont_modify at
# RVA 0xA15FC0 == 1). Yet these four functions build stack frames (up to 320 bytes + security
# cookie) and perform Win32 TLS lookups before testing the policy byte and immediately returning
# 0 / void.
#
# All 4 sites test policy == 1 FIRST as a leaf fast path and preserve the exact original slow path
# if policy != 1. None of the 4 overwritten ranges contain any `call` return addresses, so live
# thread-suspended patching via EngineFixesPatchBytesSafe cannot invalidate an in-flight sibling
# thread's return address on the stack:
#   1. mono_threads_enter_gc_safe_region_unbalanced           @ RVA 0x88110 (39 B + slow cave)
#   2. mono_threads_enter_gc_safe_region_unbalanced_with_info @ RVA 0x88190 (55 B, pure in-place)
#   3. mono_threads_exit_gc_safe_region_unbalanced_internal   @ RVA 0x884C0 (25 B, pure in-place)
#   4. mono_threads_exit_gc_safe_region_unbalanced            @ RVA 0x88790 (31 B + slow cave;
#      leaves stock epilog 0x887AF..0x887B3 `add rsp, 0x38; ret` untouched)
#
# Note: RIP-relative displacements inside in-place routines are emitted with .byte/.long so PE-COFF
# `as --64` emits zero relocations and every displacement resolves to the exact Mono RVA.
#
# Target build: Unity 2022.3.43f1 MonoBleedingEdge (build id 84118EDF9E7A43D6B39AAD583715AA2F1).
# Patched via EngineFixesNative!EngineFixesPatchBytesSafe (thread-suspended).

.globl gc_enter_unbal, gc_enter_unbal_slow_slot, gc_enter_unbal_end
.globl gc_enter_unbal_slow, gc_enter_unbal_inited_slot, gc_enter_unbal_name_slot
.globl gc_enter_unbal_tlskey_slot, gc_enter_unbal_target_slot, gc_enter_unbal_slow_end
.globl gc_enter_info, gc_enter_info_end
.globl gc_exit_internal, gc_exit_internal_end
.globl gc_exit_unbal, gc_exit_unbal_slow_slot, gc_exit_unbal_end
.globl gc_exit_unbal_slow, gc_exit_unbal_name_slot, gc_exit_unbal_target_slot, gc_exit_unbal_slow_end

# 1. mono_threads_enter_gc_safe_region_unbalanced @ RVA 0x88110 (39 bytes, 0x88110..0x88136)
#    Stops on exact instruction boundary before 0x88137 (strictly before all three `call 0x88190`
#    sites and their `add rsp, 0x38; ret` return addresses at 0x88154 / 0x88176 / 0x88187).
gc_enter_unbal:
    # movsx eax, byte ptr [rip + policy_0xA15FC0]
    .byte 0x0F, 0xBE, 0x05
    .long (0xA15FC0 - 0x88110) - (. + 4 - gc_enter_unbal)
    sub eax, 1
    jne .Leu_slow
    ret
.Leu_slow:
    .byte 0xFF, 0x25
    .long gc_enter_unbal_slow_slot - .Leu_jmp_end
.Leu_jmp_end:
    .balign 8, 0x90
gc_enter_unbal_slow_slot:
    .quad 0
    .fill 39 - (. - gc_enter_unbal), 1, 0x90
gc_enter_unbal_end:

.balign 16, 0x90
gc_enter_unbal_slow:
    sub rsp, 0x38
    mov r9, [rip + gc_enter_unbal_inited_slot]
    mov rax, [rip + gc_enter_unbal_name_slot]
    cmp dword ptr [r9], 0
    mov [rsp+0x28], rax
    mov [rsp+0x20], rcx
    je .Leus_null
    mov rcx, qword ptr gs:[0x30]
    mov r9, [rip + gc_enter_unbal_tlskey_slot]
    mov eax, dword ptr [r9]
    cmp eax, 0x40
    jae .Leus_exp
    mov rcx, [rcx + rax*8 + 0x1480]
    jmp .Leus_call
.Leus_exp:
    mov rdx, [rcx + 0x1780]
    test rdx, rdx
    je .Leus_null
    add eax, -0x40
    mov rcx, [rdx + rax*8]
    jmp .Leus_call
.Leus_null:
    xor ecx, ecx
.Leus_call:
    lea rdx, [rsp+0x20]
    call qword ptr [rip + gc_enter_unbal_target_slot]
    add rsp, 0x38
    ret
    .balign 8, 0x90
gc_enter_unbal_inited_slot:
    .quad 0
gc_enter_unbal_name_slot:
    .quad 0
gc_enter_unbal_tlskey_slot:
    .quad 0
gc_enter_unbal_target_slot:
    .quad 0
gc_enter_unbal_slow_end:

# 2. mono_threads_enter_gc_safe_region_unbalanced_with_info @ RVA 0x88190 (55 bytes, 0x88190..0x881C6)
.balign 16, 0x90
gc_enter_info:
    # movsx eax, byte ptr [rip + policy_0xA15FC0]
    .byte 0x0F, 0xBE, 0x05
    .long (0xA15FC0 - 0x88190) - (. + 4 - gc_enter_info)
    sub eax, 1
    jne .Lei_slow
    ret
.Lei_slow:
    mov [rsp+0x18], rbx
    push rbp
    push rsi
    push rdi
    sub rsp, 0x140
    mov rbx, rcx
    mov ecx, eax
    mov rdi, rdx
    # mov rax, qword ptr [rip + __security_cookie_0x74A2F8]
    .byte 0x48, 0x8B, 0x05
    .long (0x74A2F8 - 0x88190) - (. + 4 - gc_enter_info)
    xor rax, rsp
    mov [rsp+0x130], rax
    .fill 55 - (. - gc_enter_info), 1, 0x90
gc_enter_info_end:

# 3. mono_threads_exit_gc_safe_region_unbalanced_internal @ RVA 0x884C0 (25 bytes, 0x884C0..0x884D8)
.balign 16, 0x90
gc_exit_internal:
    # movsx eax, byte ptr [rip + policy_0xA15FC0]
    .byte 0x0F, 0xBE, 0x05
    .long (0xA15FC0 - 0x884C0) - (. + 4 - gc_exit_internal)
    sub eax, 1
    jne .Lxi_slow
    ret
.Lxi_slow:
    push rbx
    sub rsp, 0x50
    mov rbx, rcx
    mov ecx, eax
    .fill 25 - (. - gc_exit_internal), 1, 0x90
gc_exit_internal_end:

# 4. mono_threads_exit_gc_safe_region_unbalanced @ RVA 0x88790 (31 bytes, 0x88790..0x887AE)
#    Stops on exact instruction boundary right after `call 0x884C0` so stock epilog
#    0x887AF..0x887B3 (`add rsp, 0x38; ret`) stays untouched for in-flight threads.
.balign 16, 0x90
gc_exit_unbal:
    # cmp byte ptr [rip + policy_0xA15FC0], 1
    .byte 0x80, 0x3D
    .long (0xA15FC0 - 0x88790) - (. + 5 - gc_exit_unbal)
    .byte 0x01
    jne .Lxu_slow
    ret
.Lxu_slow:
    .byte 0xFF, 0x25
    .long gc_exit_unbal_slow_slot - .Lxu_jmp_end
.Lxu_jmp_end:
    .balign 8, 0x90
gc_exit_unbal_slow_slot:
    .quad 0
    .fill 31 - (. - gc_exit_unbal), 1, 0x90
gc_exit_unbal_end:

.balign 16, 0x90
gc_exit_unbal_slow:
    sub rsp, 0x38
    mov rax, [rip + gc_exit_unbal_name_slot]
    mov [rsp+0x20], rdx
    lea rdx, [rsp+0x20]
    mov [rsp+0x28], rax
    call qword ptr [rip + gc_exit_unbal_target_slot]
    add rsp, 0x38
    ret
    .balign 8, 0x90
gc_exit_unbal_name_slot:
    .quad 0
gc_exit_unbal_target_slot:
    .quad 0
gc_exit_unbal_slow_end:
