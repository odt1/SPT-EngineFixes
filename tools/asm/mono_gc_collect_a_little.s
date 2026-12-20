# EngineFixes clean-room 21-byte in-place patch for mono-2.0-bdwgc.dll!GC_collect_a_little
# (RVA 0x4E2E6C..0x4E2E80; Unity 2022.3.43f1, RSDS 84118EDF9E7A43D6B39AAD583715AA2F1).
#
# Stock mono!GC_collect_a_little (0x4E2E50..0x4E2EB9):
#   0x4E2E56: if (GC_need_to_lock) EnterCriticalSection(&GC_allocate_ml);
#   0x4E2E6C: cmp dword ptr [rip + GC_dont_gc], 0   (7B)
#   0x4E2E73: jne 0x4E2E7F                          (2B)  <-- skips inner, STILL reads GC_mark_state!
#   0x4E2E75: mov ecx, 1                            (5B)
#   0x4E2E7A: call GC_collect_a_little_inner        (5B)  (0x4E2EC0; preserves rbx per Win64 ABI)
#   0x4E2E7F: xor ebx, ebx                          (2B)
#   0x4E2E81: cmp [rip + GC_mark_state], ebx; setne bl    (9B)
#   0x4E2E8A: if (GC_need_to_lock) LeaveCriticalSection(&GC_allocate_ml);
#   0x4E2EA0: if (ebx == 0 && GC_debugging_started) GC_print_all_smashed();  (0x74E098 / 0x74E0C8)
#   0x4E2EB2: mov eax, ebx; add rsp, 0x20; pop rbx; ret
#
# Bug fixed: when GC_dont_gc != 0 (GarbageCollector.Mode.Disabled) while a mark cycle is in
# flight (GC_mark_state != 0), stock GC_collect_a_little does zero work yet returns 1. Because
# UnityPlayer!TimeManager::EndSyncFrame (VSync / FPS-cap path) omits the GCMode != Disabled check,
# UnityPlayer!GarbageCollector::CollectIncremental spins calling GC_collect_a_little() at 100% CPU
# for the full frame budget, feeding VSync's 100-frame min-ring into a ~30s death spiral (~10 FPS).
#
# Fix (exact 21 bytes, zero cave, 100% reversible):
#   Move `xor ebx, ebx` before the `GC_dont_gc` check and branch directly to 0x4E2E8A (unlock)
#   when GC_dont_gc != 0, returning 0 immediately while preserving lock/debug-tail symmetry.
#   When GC_dont_gc == 0, `GC_collect_a_little_inner(1)` preserves rbx (= 0) per Win64 ABI and
#   falls straight through into stock 0x4E2E81 (`cmp [GC_mark_state], ebx; setne bl`).

    .intel_syntax noprefix
    .text
    .set BASE_RVA,       0x4E2E6C
    .set GC_DONT_GC_RVA, 0x74E304

    .globl patch_start, patch_end
patch_start:
    xor  ebx, ebx
    cmp  dword ptr [rip + (GC_DONT_GC_RVA - (BASE_RVA + 9))], 0
    jne  .Lunlock
    mov  ecx, 1
    call .Linner
patch_end:

    .org (0x4E2E8A - BASE_RVA)
.Lunlock:
    .org (0x4E2EC0 - BASE_RVA)
.Linner:
