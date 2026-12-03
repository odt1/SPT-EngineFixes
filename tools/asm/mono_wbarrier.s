.intel_syntax noprefix
.text
# W3-S2: Fast path for mono-2.0-bdwgc!mono_gc_wbarrier_set_field (RVA 0x1C5560).
#
# Stock mono_gc_wbarrier_set_field builds a stack frame, reads Win32 TLS via gs:[0x30] to look up
# MonoThreadInfo*, checks mono_threads_suspend_policy_hidden_dont_modify (RVA 0xA15FC0) twice
# (always 1 = PREEMPTIVE on Unity Mono), stores *field_ptr = value, checks GC_incremental
# (RVA 0x74DCA4), and calls GC_dirty_inner(field_ptr) unconditionally — even when value == NULL
# (e.g. Unity icall ScriptingObjectPtr glue) or the 4 KB page's dirty bit is already set.
#
# In-place replacement at RVA 0x1C5560..0x1C55CA (107 bytes, zero incoming branches from >= 0x1C55CB):
# - Fast path (policy == 1, 100% of calls): leaf function, zero frame, zero TLS read, stores
#   *field_ptr = value, returns immediately on value == NULL or GC_incremental == 0, tests the
#   page bit in GC_arrays+0x466e0 (RVA 0x7B5680) with a plain load + register BT, and tail-calls
#   GC_dirty_inner (RVA 0x4E5470) only on the ~1% clean-page cold path.
# - Slow path (policy != 1): jumps to wbarrier_slow, which executes the exact original 107-byte
#   prologue + TLS lookup using absolute module slots and jumps back to RVA 0x1C55CB.
#
# Note: RIP-relative displacements inside wbarrier_fast are emitted with .byte/.long so PE-COFF
# `as --64` emits zero relocations and every displacement resolves to the exact Mono RVA.
#
# Target build: Unity 2022.3.43f1 MonoBleedingEdge (build id 84118EDF9E7A43D6B39AAD583715AA2F1).
# Patched via EngineFixesNative!EngineFixesPatchBytesSafe (thread-suspended).

.globl wbarrier_fast, wbarrier_fast_slow_slot, wbarrier_fast_end
.globl wbarrier_slow, wbarrier_slow_inited_slot, wbarrier_slow_name_slot
.globl wbarrier_slow_tlskey_slot, wbarrier_slow_resume_slot, wbarrier_slow_end

wbarrier_fast:
    # cmp byte ptr [rip + policy_0xA15FC0], 1
    .byte 0x80, 0x3D
    .long (0xA15FC0 - 0x1C5560) - (. + 5 - wbarrier_fast)
    .byte 0x01
    jne .Lwb_slow
    mov [rdx], r8
    test r8, r8
    jz .Lwb_ret
    # cmp dword ptr [rip + GC_incremental_0x74DCA4], 0
    .byte 0x83, 0x3D
    .long (0x74DCA4 - 0x1C5560) - (. + 5 - wbarrier_fast)
    .byte 0x00
    jz .Lwb_ret
    mov rcx, rdx
    shr rdx, 12
    and edx, 0x1FFFFF
    # lea r9, [rip + GC_dirty_bits_0x7B5680]
    .byte 0x4C, 0x8D, 0x0D
    .long (0x7B5680 - 0x1C5560) - (. + 4 - wbarrier_fast)
    mov eax, edx
    shr rax, 6
    mov r10, [r9 + rax*8]
    bt r10, rdx
    jc .Lwb_ret
    # jmp GC_dirty_inner (0x4E5470)
    .byte 0xE9
    .long (0x4E5470 - 0x1C5560) - (. + 4 - wbarrier_fast)
.Lwb_ret:
    ret
.Lwb_slow:
    .byte 0xFF, 0x25
    .long wbarrier_fast_slow_slot - .Lwb_jmp_end
.Lwb_jmp_end:
    .balign 8, 0x90
wbarrier_fast_slow_slot:
    .quad 0
    .fill 107 - (. - wbarrier_fast), 1, 0x90
wbarrier_fast_end:

.balign 16, 0x90
wbarrier_slow:
    mov [rsp+0x10], rbx
    mov [rsp+0x18], rbp
    push rsi
    sub rsp, 0x30
    lea rax, [rsp+0x20]
    xor ebx, ebx
    mov r9, [rip + wbarrier_slow_inited_slot]
    cmp dword ptr [r9], ebx
    mov rbp, r8
    mov [rsp+0x20], rax
    mov rsi, rdx
    mov rax, [rip + wbarrier_slow_name_slot]
    mov [rsp+0x28], rax
    je .Lwb_slow_null
    mov rcx, qword ptr gs:[0x30]
    mov r9, [rip + wbarrier_slow_tlskey_slot]
    mov eax, dword ptr [r9]
    cmp eax, 0x40
    jae .Lwb_slow_exp
    mov rcx, [rcx + rax*8 + 0x1480]
    jmp .Lwb_slow_resume
.Lwb_slow_exp:
    mov rdx, [rcx + 0x1780]
    test rdx, rdx
    je .Lwb_slow_null
    add eax, -0x40
    mov rcx, [rdx + rax*8]
    jmp .Lwb_slow_resume
.Lwb_slow_null:
    mov rcx, rbx
.Lwb_slow_resume:
    jmp qword ptr [rip + wbarrier_slow_resume_slot]
    .balign 8, 0x90
wbarrier_slow_inited_slot:
    .quad 0
wbarrier_slow_name_slot:
    .quad 0
wbarrier_slow_tlskey_slot:
    .quad 0
wbarrier_slow_resume_slot:
    .quad 0
wbarrier_slow_end:
