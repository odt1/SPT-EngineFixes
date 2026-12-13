.intel_syntax noprefix
.text
# Out-of-band bitset swap-remove sync cave for UnityPlayer!LODGroupManager::RemoveLODGroup
# (RVA 0x4FD550..0x4FD7CE; patch site RVA 0x4FD7A0 -> resume RVA 0x4FD7A5) in UnityPlayer.dll
# 2022.3.43f1 (PDB id BD9605D7A8BC4F21AF766D4707334ADC1).
#
# Verified via Binary Ninja HLIL + full CFG + .pdata unwind inspection:
#   - 0x4FD7A0 is the sole exit basic block of RemoveLODGroup (entered from 0x4FD750 jbe and
#     0x4FD760..0x4FD79E per-camera cache loop fallthrough), strictly after prolog (ends 0x4FD581)
#     and before add rsp, 0x40 (0x4FD7B7).
#   - Patch site: exact 5-byte instruction at 0x4FD7A0:
#       48 8b 5c 24 70   mov rbx, qword ptr [rsp + 0x70]
#     replaced by E9 rel32 (5B, zero NOPs), resuming at 0x4FD7A5.
#   - Guaranteed live state at 0x4FD7A0:
#       rdi        = LODGroupManager* this (invariant from 0x4FD570 mov rdi, rcx)
#       [rdi+0x18] = uint64 lastSlot (oldCount - 1, post-decrement at 0x4FD748)
#       r15        = uint64 removedSlot (zero-extended arg2 from 0x4FD573 mov r15d, edx)
#   - Volatile caller-saved scratch registers free at 0x4FD7A0 (void return):
#       rax, rcx, rdx, r8, r9, r10, r11
#   - Preserves rsp, rbp, rsi, rdi, r12..r15, xmm6..xmm15; restores rbx = [rsp+0x70].
#
# Shared 16-byte LodGroupNative BitsetControl block layout (*cell_slot):
#   [+0x00] uint32 passCounter
#   [+0x04] uint32 bitCapacity (slot bits covered by bitsPtr; 0 = inactive)
#   [+0x08] uint8_t* bitsPtr   (bit i == 1 iff slot i is force-culled by StaticLodCuller)
#
# Operation:
#   0. Multi-manager guard (Wave A1): if globalMgrSlot == NULL || *globalMgrSlot == NULL ||
#      this (rdi) != *globalMgrSlot, skip bitset update cleanly (protects secondary Unity
#      Terrain tree LODGroupManagers from mutating StaticLodCuller's global bitset).
#   1. If lastSlot < bitCapacity: read srcBit = bit[lastSlot] and clear bit[lastSlot] = 0.
#      Else: srcBit = 0.
#   2. If removedSlot < lastSlot && removedSlot < bitCapacity: bit[removedSlot] = srcBit.
#      (When removedSlot == lastSlot, step 1 already cleared bit[removedSlot].)

.globl lod_remove_sync, lod_remove_sync_end
.globl lod_remove_sync_back_slot, lod_remove_sync_cell_slot, lod_remove_sync_global_mgr_slot

lod_remove_sync:
    mov       r10, qword ptr [rip + lod_remove_sync_global_mgr_slot]
    test      r10, r10
    jz        .Lr_done
    mov       rax, qword ptr [r10]
    test      rax, rax
    jz        .Lr_done
    cmp       rdi, rax
    jne       .Lr_done

    mov       r10, qword ptr [rip + lod_remove_sync_cell_slot]
    test      r10, r10
    jz        .Lr_done

    mov       r11d, dword ptr [r10 + 4]
    test      r11, r11
    jz        .Lr_done

    mov       r10, qword ptr [r10 + 8]
    test      r10, r10
    jz        .Lr_done

    mov       rax, qword ptr [rdi + 0x18]
    xor       r8d, r8d

    cmp       rax, r11
    jae       .Lr_check_dst

    mov       r9, rax
    shr       r9, 3
    mov       ecx, eax
    and       ecx, 7
    mov       edx, 1
    shl       edx, cl
    movzx     r8d, byte ptr [r10 + r9]
    and       r8d, edx
    not       dl
    and       byte ptr [r10 + r9], dl

.Lr_check_dst:
    cmp       r15, rax
    jae       .Lr_done

    cmp       r15, r11
    jae       .Lr_done

    mov       r9, r15
    shr       r9, 3
    mov       ecx, r15d
    and       ecx, 7
    mov       edx, 1
    shl       edx, cl
    test      r8d, r8d
    jz        .Lr_clear_dst
    or        byte ptr [r10 + r9], dl
    jmp       .Lr_done

.Lr_clear_dst:
    not       dl
    and       byte ptr [r10 + r9], dl

.Lr_done:
    mov       rbx, qword ptr [rsp + 0x70]
    jmp       qword ptr [rip + lod_remove_sync_back_slot]

.balign 8, 0x90
lod_remove_sync_back_slot:
    .quad 0
lod_remove_sync_cell_slot:
    .quad 0
lod_remove_sync_global_mgr_slot:
    .quad 0
lod_remove_sync_end:
