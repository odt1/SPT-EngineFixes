.intel_syntax noprefix
.text
# Wave 5B: Fast-path leaf cave for mono-2.0-bdwgc!ves_icall_System_Array_ClearInternal_raw
# (RVA 0x1168C0, size 257B; Unity 2022.3.43f1, RSDS 84118EDF9E7A43D6B39AAD583715AA2F1).
#
# Signature: void (MonoArray** a0 /*rcx*/, int32_t index /*edx*/, int32_t count /*r8d*/)
#
# Stock ves_icall_System_Array_ClearInternal_raw saves 8 callee-saved regs, calls
# mono_thread_info_current() to open a MonoHandleStack frame (even though zero handles are
# allocated when klass->fields_inited is already set), calls scalar mono_gc_bzero_aligned,
# and executes `lock or dword ptr [rsp], 0` on return.
#
# Entry patch at RVA 0x1168C0..0x1168C4 (exact 5B `mov qword ptr [rsp+0x08], rbx`, 0 interior
# branches, 0 calls): 5B `jmp rel32` into this near cave.
#
# Fast path (100% LEAF, zero stack writes, zero TLS read, zero LOCK, SSE2 only):
# - Guards: a0 != NULL, arr = *a0 != NULL, vtable = arr->vtable != NULL, klass = vtable->klass != NULL,
#   klass->rank ([klass+0x1A]) != 0, klass->fields_inited ([klass+0x20] & 2) != 0,
#   index >= 0, count >= 0, elem_size = *(int32_t*)(klass+0x90) >= 0.
#   Any failure jumps to .Lac_slow with rcx/edx/r8d 100% untouched.
# - count == 0 or elem_size == 0 -> immediate ret.
# - dest = arr + 0x20 + (int64)index * elem_size; bytes = (int64)count * elem_size.
# - When (dest & 7) == 0 (all reference arrays and 8B-aligned structs):
#   Strictly preserves natural 8B/16B store alignment (optional 8B aligned head to reach 16B
#   alignment, unrolled 64B movdqa loop, 16B movdqa loop, 8B aligned qword tail, 4/2/1B primitive
#   tail) so BDWGC conservative scanning on sibling threads never observes a torn 64-bit pointer.
# - When (dest & 7) != 0 (byte[]/short[]/int[] at unaligned offset; cannot hold GC refs):
#   Unrolled 64B movdqu loop, 16B movdqu loop, 8/4/2/1B tail.
#
# Slow path: replays exact stolen 5B (`mov qword ptr [rsp+0x08], rbx`) and jumps to RVA 0x1168C5.

.globl array_clear_cave, array_clear_slot_resume, array_clear_cave_end

array_clear_cave:
    test rcx, rcx
    jz   .Lac_slow
    mov  rax, qword ptr [rcx]           # arr = *a0
    test rax, rax
    jz   .Lac_slow
    mov  r9, qword ptr [rax]            # vtable = arr->vtable
    test r9, r9
    jz   .Lac_slow
    mov  r9, qword ptr [r9]             # klass = vtable->klass
    test r9, r9
    jz   .Lac_slow
    cmp  byte ptr [r9 + 0x1A], 0        # klass->rank != 0
    je   .Lac_slow
    test byte ptr [r9 + 0x20], 2        # klass->fields_inited
    jz   .Lac_slow
    test edx, edx                       # index >= 0
    js   .Lac_slow
    test r8d, r8d                       # count >= 0
    js   .Lac_slow
    jz   .Lac_ret                       # count == 0 -> no-op
    movsxd r9, dword ptr [r9 + 0x90]    # elem_size = klass->sizes.element_size
    test r9, r9
    js   .Lac_slow
    jz   .Lac_ret

    mov  r10d, edx                      # zero-extend index (>= 0)
    imul r10, r9                        # byte_offset = (int64)index * elem_size
    mov  r11d, r8d                      # zero-extend count (> 0)
    imul r11, r9                        # bytes = (int64)count * elem_size (> 0)
    lea  r10, [rax + r10 + 0x20]        # dest = arr + sizeof(MonoArray) + byte_offset

    pxor xmm0, xmm0
    xor  eax, eax
    test r10b, 7
    jnz  .Lac_unaligned

    # (dest & 7) == 0: strictly aligned 8B/16B stores (BDWGC tear-free)
    cmp  r11, 16
    jb   .Lac_tail8
    test r10b, 15
    jz   .Lac_a_aligned16
    mov  qword ptr [r10], rax           # 8B aligned head -> (r10 & 15) == 0
    add  r10, 8
    sub  r11, 8
.Lac_a_aligned16:
    cmp  r11, 64
    jb   .Lac_a_16
.Lac_a_64_loop:
    movdqa xmmword ptr [r10], xmm0
    movdqa xmmword ptr [r10 + 16], xmm0
    movdqa xmmword ptr [r10 + 32], xmm0
    movdqa xmmword ptr [r10 + 48], xmm0
    add  r10, 64
    sub  r11, 64
    cmp  r11, 64
    jae  .Lac_a_64_loop
.Lac_a_16:
    cmp  r11, 16
    jb   .Lac_tail8
.Lac_a_16_loop:
    movdqa xmmword ptr [r10], xmm0
    add  r10, 16
    sub  r11, 16
    cmp  r11, 16
    jae  .Lac_a_16_loop

.Lac_tail8:
    test r11, r11
    jz   .Lac_ret
    cmp  r11, 8
    jb   .Lac_tail4
    mov  qword ptr [r10], rax
    add  r10, 8
    sub  r11, 8
    jz   .Lac_ret
.Lac_tail4:
    test r11b, 4
    jz   .Lac_tail2
    mov  dword ptr [r10], eax
    add  r10, 4
.Lac_tail2:
    test r11b, 2
    jz   .Lac_tail1
    mov  word ptr [r10], ax
    add  r10, 2
.Lac_tail1:
    test r11b, 1
    jz   .Lac_ret
    mov  byte ptr [r10], al
.Lac_ret:
    ret

.Lac_unaligned:
    cmp  r11, 64
    jb   .Lac_u_16
.Lac_u_64_loop:
    movdqu xmmword ptr [r10], xmm0
    movdqu xmmword ptr [r10 + 16], xmm0
    movdqu xmmword ptr [r10 + 32], xmm0
    movdqu xmmword ptr [r10 + 48], xmm0
    add  r10, 64
    sub  r11, 64
    cmp  r11, 64
    jae  .Lac_u_64_loop
.Lac_u_16:
    cmp  r11, 16
    jb   .Lac_tail8
.Lac_u_16_loop:
    movdqu xmmword ptr [r10], xmm0
    add  r10, 16
    sub  r11, 16
    cmp  r11, 16
    jae  .Lac_u_16_loop
    jmp  .Lac_tail8

.Lac_slow:
    mov  qword ptr [rsp + 0x08], rbx
    jmp  qword ptr [rip + array_clear_slot_resume]

.balign 8, 0x90
array_clear_slot_resume:
    .quad 0
array_clear_cave_end:
