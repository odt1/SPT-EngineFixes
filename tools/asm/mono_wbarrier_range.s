.intel_syntax noprefix
.text
# Wave 5B: Fast-path leaf cave for mono-2.0-bdwgc!mono_gc_wbarrier_range_copy
# (RVA 0x26FFF0, size 45B; Unity 2022.3.43f1, RSDS 84118EDF9E7A43D6B39AAD583715AA2F1).
#
# Signature: void (void* dest /*rcx*/, const void* src /*rdx*/, int32_t size /*r8d*/)
#
# Stock mono_gc_wbarrier_range_copy builds a 0x28-byte stack frame, calls CRT memcpy (0x4FC210),
# tears down its frame, and tail-calls mono_gc_dirty_range (0x26E690), which checks
# gc_strict_wbarriers (RVA 0x75488C), checks GC_incremental (RVA 0x74DCA4), and tail-calls
# GC_dirty_inner(dest) (RVA 0x4E5470).
#
# Entry patch at RVA 0x26FFF0..0x26FFF4 (exact 5B `mov qword ptr [rsp+0x08], rbx`, 0 interior
# branches, 0 calls): 5B `jmp rel32` into this near cave.
#
# Fast path (100% LEAF, zero stack writes, zero push/pop, SSE2 only, volatile regs only):
# - Guards: gc_strict_wbarriers == 0 and (uint32_t)size <= 64 (rejects size < 0 and size > 64).
#   Any failure jumps to .Lwb_slow with rcx/rdx/r8 100% untouched.
# - Overlap-safe inline copy (loads ALL source registers BEFORE storing ANY destination byte,
#   preserving exact overlap semantics in both directions and natural 8B alignment on all
#   pointer-bearing struct sizes 8/16/24/32/40/48/56/64):
#   - 16..32 (straight-line fall-through): 2x movdqu load -> 2x movdqu store
#   - 33..64: 4x movdqu load -> 4x movdqu store
#   -  8..15: 2x qword load -> 2x qword store
#   -  4..7 : 2x dword load -> 2x dword store
#   -  2..3 : 2x word load  -> 2x word store
#   -  1    : 1x byte load  -> 1x byte store
#   -  0    : skips copy without dereferencing dest/src, still executes .Lwb_dirty (matches vanilla)
# - .Lwb_dirty: checks GC_incremental == 0 -> ret; tests page bit in GC_arrays._dirty_pages
#   (RVA 0x7B5680) via read-before-CAS register BT; returns immediately if already dirty, or
#   tail-jumps to GC_dirty_inner (RVA 0x4E5470) with rcx == dest intact when clean.
#
# Slow path: replays exact stolen 5B (`mov qword ptr [rsp+0x08], rbx`) and jumps to RVA 0x26FFF5.

.globl wbarrier_range_cave
.globl wbarrier_range_slot_strict, wbarrier_range_slot_gc_inc
.globl wbarrier_range_slot_dirty_pages, wbarrier_range_slot_gc_dirty_inner
.globl wbarrier_range_slot_resume, wbarrier_range_cave_end

wbarrier_range_cave:
    mov  r9, qword ptr [rip + wbarrier_range_slot_strict]
    cmp  dword ptr [r9], 0
    jne  .Lwb_slow
    cmp  r8d, 64
    ja   .Lwb_slow                      # rejects size < 0 and size > 64
    mov  r8d, r8d                       # zero-extend r8d -> r8 (guard dirty upper 32 bits)

    cmp  r8d, 16
    jb   .Lwb_lt16                      # 0..15
    cmp  r8d, 32
    ja   .Lwb_33_64                     # 33..64

    # 16..32 (straight-line fall-through: covers 16B, 24B Dictionary.Entry, 32B structs)
    movdqu xmm0, xmmword ptr [rdx]
    movdqu xmm1, xmmword ptr [rdx + r8 - 16]
    movdqu xmmword ptr [rcx], xmm0
    movdqu xmmword ptr [rcx + r8 - 16], xmm1

.Lwb_dirty:
    mov  r9, qword ptr [rip + wbarrier_range_slot_gc_inc]
    cmp  dword ptr [r9], 0
    je   .Lwb_ret
    mov  r10, rcx                       # rcx is still dest
    shr  r10, 12
    and  r10d, 0x1FFFFF
    mov  r9, qword ptr [rip + wbarrier_range_slot_dirty_pages]
    mov  eax, r10d
    shr  rax, 6
    mov  r11, qword ptr [r9 + rax*8]
    bt   r11, r10                       # register-register bt tests bit (r10 & 63)
    jc   .Lwb_ret
    jmp  qword ptr [rip + wbarrier_range_slot_gc_dirty_inner]
.Lwb_ret:
    ret

.Lwb_33_64:
    movdqu xmm0, xmmword ptr [rdx]
    movdqu xmm1, xmmword ptr [rdx + 16]
    movdqu xmm2, xmmword ptr [rdx + r8 - 32]
    movdqu xmm3, xmmword ptr [rdx + r8 - 16]
    movdqu xmmword ptr [rcx], xmm0
    movdqu xmmword ptr [rcx + 16], xmm1
    movdqu xmmword ptr [rcx + r8 - 32], xmm2
    movdqu xmmword ptr [rcx + r8 - 16], xmm3
    jmp  .Lwb_dirty

.Lwb_lt16:
    cmp  r8d, 8
    jb   .Lwb_lt8                       # 0..7
    mov  rax, qword ptr [rdx]
    mov  r10, qword ptr [rdx + r8 - 8]
    mov  qword ptr [rcx], rax
    mov  qword ptr [rcx + r8 - 8], r10
    jmp  .Lwb_dirty

.Lwb_lt8:
    cmp  r8d, 4
    jb   .Lwb_lt4                       # 0..3
    mov  eax, dword ptr [rdx]
    mov  r10d, dword ptr [rdx + r8 - 4]
    mov  dword ptr [rcx], eax
    mov  dword ptr [rcx + r8 - 4], r10d
    jmp  .Lwb_dirty

.Lwb_lt4:
    cmp  r8d, 2
    jb   .Lwb_lt2                       # 0..1
    movzx eax, word ptr [rdx]
    movzx r10d, word ptr [rdx + r8 - 2]
    mov  word ptr [rcx], ax
    mov  word ptr [rcx + r8 - 2], r10w
    jmp  .Lwb_dirty

.Lwb_lt2:
    test r8d, r8d
    jz   .Lwb_dirty                     # size == 0: no deref, still dirty-checks dest
    mov  al, byte ptr [rdx]
    mov  byte ptr [rcx], al
    jmp  .Lwb_dirty

.Lwb_slow:
    mov  qword ptr [rsp + 0x08], rbx
    jmp  qword ptr [rip + wbarrier_range_slot_resume]

.balign 8, 0x90
wbarrier_range_slot_strict:
    .quad 0
wbarrier_range_slot_gc_inc:
    .quad 0
wbarrier_range_slot_dirty_pages:
    .quad 0
wbarrier_range_slot_gc_dirty_inner:
    .quad 0
wbarrier_range_slot_resume:
    .quad 0
wbarrier_range_cave_end:
