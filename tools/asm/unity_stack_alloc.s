# Wave 4C: Clean-room GAS in-place patches + tiny caves for Unity's strictly thread-local
# StackAllocator<0> and TLSAllocator<0> (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1).
#
# Whole-binary invariant (verified via Binary Ninja xrefs across all 59,745 functions):
#   StackAllocator<0> instances are allocated exclusively in TLSAllocator<0>::ThreadInitialize
#   (0x3620D0) and retrieved exclusively via TlsGetValue(TLSAllocator<0>::m_UniqueThreadAllocator)
#   in Allocate (0x361B90, 0x35CCAC), Reallocate (0x361BE0), Deallocate (0x361C50),
#   TryDeallocate (0x361DA0), and FrameMaintenance (0x362780). Only the owning thread ever writes
#   to +0x4C/+0x50/+0x60/+0x68/+0x70; cross-thread profiler readers only perform aligned 8-byte
#   reads (single-copy atomic on x86-64). No subclass overrides StackAllocator<0>::GetPtrSize
#   (0x3616B0: mov eax, [rdx-8]; shr rax, 1; ret).
#
# Every patched span avoids call instructions and their return addresses for 100% safe live toggle:
#   1. stack_alloc_getptrsize_inline (9B):
#      - StackAllocator<0>::Allocate+0xDA (0x36128A..0x361292, skips untouched call @ 0x361293 -> 0x361296)
#      - TLSAllocator<0>::TryDeallocate+0x56 (0x361DF6..0x361DFE, skips untouched call @ 0x361DFF -> 0x361E02)
#   2. stack_alloc_nolock_inline (76B):
#      - StackAllocator<0>::Allocate+0xFB (0x3612AB..0x3612F6, replaces 5 LOCK ops + 2 CAS loops)
#   3. stack_trydealloc_getptrsize_cave (24B near cave, back_slot = 0x10):
#      - StackAllocator<0>::TryDeallocate+0x34 (0x3615A4..0x3615A9, 6B E9 rel32+nop; skips untouched call @ 0x3615AA -> 0x3615AD)
#   4. stack_trydealloc_lifo_nolock_inline (34B):
#      - StackAllocator<0>::TryDeallocate+0x52 (0x3615C2..0x3615E3, replaces 3 LOCK XADD)
#      - TLSAllocator<0>::TryDeallocate+0x77 (0x361E17..0x361E38, replaces 3 LOCK XADD)
#   5. stack_trydealloc_ooo_nolock_inline (25B, starts strictly after GetOverheadSize return addr):
#      - StackAllocator<0>::TryDeallocate+0xD3 (0x361643..0x36165B, replaces 3 LOCK XADD)
#      - TLSAllocator<0>::TryDeallocate+0xF8 (0x361E98..0x361EB0, replaces 3 LOCK XADD)
#   6. stack_get_overhead_cave (34B leaf cave):
#      - StackAllocator<0>::GetOverheadSize (0x3616C0, 5B E9 rel32 at entry, speeds up all 2,776 OOO callers)

    .intel_syntax noprefix
    .text
    .globl stack_alloc_getptrsize_inline, stack_alloc_getptrsize_inline_end
    .globl stack_alloc_nolock_inline, stack_alloc_nolock_inline_end
    .globl stack_trydealloc_getptrsize_cave, trydealloc_back_slot, stack_trydealloc_getptrsize_cave_end
    .globl stack_trydealloc_lifo_nolock_inline, stack_trydealloc_lifo_nolock_inline_end
    .globl stack_trydealloc_ooo_nolock_inline, stack_trydealloc_ooo_nolock_inline_end
    .globl stack_get_overhead_cave, stack_get_overhead_cave_end

# 1. Inline GetPtrSize(rsi) in 9B, jumping over the untouched 3-byte `call [rax+0x30]`
stack_alloc_getptrsize_inline:
    mov  eax, dword ptr [rsi - 8]
    shr  rax, 1
    jmp  .Lafter_getptrsize_call
    nop
stack_alloc_getptrsize_inline_end:
    .space 3
.Lafter_getptrsize_call:

# 2. StackAllocator<0>::Allocate non-LOCK stats update (76B exact, RVA 0x3612AB..0x3612F6)
    .balign 16, 0x90
stack_alloc_nolock_inline:
    add  qword ptr [rbx + 0x68], rcx
    mov  rcx, qword ptr [rbx + 0x50]
    add  rcx, rbp
    mov  qword ptr [rbx + 0x50], rcx
    cmp  rcx, qword ptr [rbx + 0x60]
    jbe  .Lalloc_skip_peak
    mov  qword ptr [rbx + 0x60], rcx
.Lalloc_skip_peak:
    cmp  rcx, qword ptr [rbx + 0x70]
    jbe  .Lalloc_skip_fpeak
    mov  qword ptr [rbx + 0x70], rcx
.Lalloc_skip_fpeak:
    inc  dword ptr [rbx + 0x4C]
    .nops 76 - (. - stack_alloc_nolock_inline)
stack_alloc_nolock_inline_end:

# 3. StackAllocator<0>::TryDeallocate inline GetPtrSize cave (24B, skips untouched call @ 0x3615AA -> 0x3615AD)
    .balign 16, 0x90
stack_trydealloc_getptrsize_cave:
    mov  eax, dword ptr [rsi - 8]
    shr  rax, 1
    jmp  qword ptr [rip + trydealloc_back_slot]
    .balign 8, 0x90
trydealloc_back_slot:
    .quad 0
stack_trydealloc_getptrsize_cave_end:

# 4. LIFO TryDeallocate non-LOCK stats update (34B exact, RVAs 0x3615C2 & 0x361E17)
    .balign 16, 0x90
stack_trydealloc_lifo_nolock_inline:
    mov  eax, dword ptr [rdi - 8]
    shr  rax, 1
    sub  qword ptr [rbx + 0x50], rax
    sub  qword ptr [rbx + 0x68], rcx
    dec  dword ptr [rbx + 0x4C]
    .nops 34 - (. - stack_trydealloc_lifo_nolock_inline)
stack_trydealloc_lifo_nolock_inline_end:

# 5. Out-of-order TryDeallocate non-LOCK stats update (25B exact, RVAs 0x361643 & 0x361E98)
#    Live inputs: rbx = this, rcx = -size, rax = +overhead
    .balign 16, 0x90
stack_trydealloc_ooo_nolock_inline:
    add  qword ptr [rbx + 0x50], rcx
    sub  qword ptr [rbx + 0x68], rax
    dec  dword ptr [rbx + 0x4C]
    .nops 25 - (. - stack_trydealloc_ooo_nolock_inline)
stack_trydealloc_ooo_nolock_inline_end:

# 6. StackAllocator<0>::GetOverheadSize leaf replacement cave (RVA 0x3616C0, 5B E9 rel32)
#    Win64 ABI: rcx = StackAllocator<0>* this, rdx = void* ptr -> rax = overhead bytes
    .balign 16, 0x90
stack_get_overhead_cave:
    mov  r8,  qword ptr [rdx - 0x10]
    mov  rax, rdx
    test r8,  r8
    jz   .Loverhead_first
    mov  ecx, dword ptr [r8 - 8]
    shr  rcx, 1
    sub  rax, r8
    sub  rax, rcx
    ret
.Loverhead_first:
    sub  rax, qword ptr [rcx + 0x108]
    ret
stack_get_overhead_cave_end:
