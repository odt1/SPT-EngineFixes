.intel_syntax noprefix
.text
# Wave 5 (W5.4c) Patch B: Trampoline cave deduplicating redundant RectTransform updates in
# UnityPlayer!UI::Canvas::UpdateCanvasRectTransform (RVA 0xEC8580), call block at
# RVA 0xEC879C..0xEC87DC (65 bytes, resuming at RVA 0xEC87DD).
#
# Why:
#   On every canvas update, UpdateCanvasRectTransform unconditionally calls SetAnchorMin(0,0),
#   SetAnchorMax(0,0), and SetPivot(0.5,0.5) in sequence. Each setter increments s_EnterCounter,
#   calls UpdateAnchorPositionIfTransformChanged(rsi, true) (walking the entire canvas transform
#   subtree), compares floats via CompareFloatRobust, and early-returns when unchanged. On steady-
#   state canvases (anchorMin=(0,0), anchorMax=(0,0), pivot=(0.5,0.5)), that runs 3 full subtree
#   walks where the 2nd and 3rd walks do nothing.
#
# Fast path:
#   Check anchorMin ([rsi+0xC8] == 0), anchorMax ([rsi+0xD0] == 0), and pivot ([rsi+0xE8] ==
#   0x3F0000003F000000, exact +0.0f/+0.5f bit patterns). When all 3 match:
#     1. ++s_EnterCounter (RVA 0x1CF9AAC)
#     2. Call UpdateAnchorPositionIfTransformChanged(rcx=rsi, dl=1) ONCE (RVA 0x673E70)
#     3. --s_EnterCounter
#     4. Re-check anchorMin/anchorMax/pivot in case a managed OnRectTransformDimensionsChange
#        callback mutated root anchors or pivot during Pass 1; if mutated, fall through to .Lslow
#        so vanilla SetAnchorMin/SetAnchorMax/SetPivot snap them back immediately.
#     5. Load xmm11 = 0.5f (0x3F000000, exact match to [0x181A9A414])
#     6. Jump back to RVA 0xEC87DD
#   UpdateAnchorPositionIfTransformChanged / UpdateRectTransform itself never mutates the canvas
#   root's anchorMin/Max/pivot (SendMessageAny(kRectTransformDimensionsChange) catches managed
#   exceptions internally so --s_EnterCounter never leaks), so on steady-state canvases the 2nd
#   and 3rd CompareFloatRobust checks early-out without changing anchor/pivot values.
#
# Slow path (any mismatch, including -0.0f or newly created canvas):
#   Executes the exact 3 vanilla calls (SetAnchorMin(&zero), SetAnchorMax(&zero), SetPivot(0.5,0.5)
#   with [rbp+0x40..0x47] = {0.5f, 0.5f} and xmm11 = 0.5f) and jumps back to RVA 0xEC87DD.
#
# Stack & ABI contract at RVA 0xEC879C (verified against UnityPlayer.dll BD9605D7A8BC4F21AF766D4707334ADC1):
#   Prologue pushed 3 regs (24B) + sub rsp, 0x120 -> rsp is 16-byte aligned with 32B shadow space
#   already allocated at [rsp..rsp+0x1F]; rbp = rsp_entry - 0x38 (16-byte aligned).
#   Live across site: rsi (RectTransform*), rdi (Canvas*), rbp, r12, r13, xmm9, xmm10, callee-saved
#   regs; xmm11 set to 0.5f on exit; rax/rcx/rdx/r8..r11 dead at 0xEC87DD.
#   Baseline x86-64 + SSE2 only (movd xmm11, eax). MainThread-only callers, patched via EngineFixesPatchBytesSafe.
#
# Target build: Unity 2022.3.43f1 (UnityPlayer_Win64_player_mono_x64.pdb id BD9605D7A8BC4F21AF766D4707334ADC1).

.globl ui_canvas_dedup
.globl ui_canvas_dedup_slot_enter_cnt
.globl ui_canvas_dedup_slot_update_anchor
.globl ui_canvas_dedup_slot_vec2_zero
.globl ui_canvas_dedup_slot_set_anchor_min
.globl ui_canvas_dedup_slot_set_anchor_max
.globl ui_canvas_dedup_slot_set_pivot
.globl ui_canvas_dedup_slot_resume
.globl ui_canvas_dedup_end

ui_canvas_dedup:
    mov rax, qword ptr [rsi + 0xC8]
    or rax, qword ptr [rsi + 0xD0]
    jnz .Lslow
    mov rcx, 0x3F0000003F000000
    cmp qword ptr [rsi + 0xE8], rcx
    jne .Lslow
    mov rax, qword ptr [rip + ui_canvas_dedup_slot_enter_cnt]
    inc dword ptr [rax]
    mov rcx, rsi
    mov edx, 1
    call qword ptr [rip + ui_canvas_dedup_slot_update_anchor]
    mov rax, qword ptr [rip + ui_canvas_dedup_slot_enter_cnt]
    dec dword ptr [rax]
    mov rax, qword ptr [rsi + 0xC8]
    or rax, qword ptr [rsi + 0xD0]
    jnz .Lslow
    mov rcx, 0x3F0000003F000000
    cmp qword ptr [rsi + 0xE8], rcx
    jne .Lslow
    mov eax, 0x3F000000
    movd xmm11, eax
    jmp qword ptr [rip + ui_canvas_dedup_slot_resume]

.Lslow:
    mov rdx, qword ptr [rip + ui_canvas_dedup_slot_vec2_zero]
    mov rcx, rsi
    call qword ptr [rip + ui_canvas_dedup_slot_set_anchor_min]
    mov rdx, qword ptr [rip + ui_canvas_dedup_slot_vec2_zero]
    mov rcx, rsi
    call qword ptr [rip + ui_canvas_dedup_slot_set_anchor_max]
    mov rax, 0x3F0000003F000000
    movd xmm11, eax
    mov qword ptr [rbp + 0x40], rax
    lea rdx, [rbp + 0x40]
    mov rcx, rsi
    call qword ptr [rip + ui_canvas_dedup_slot_set_pivot]
    jmp qword ptr [rip + ui_canvas_dedup_slot_resume]

.balign 8, 0x90
ui_canvas_dedup_slot_enter_cnt:
    .quad 0
ui_canvas_dedup_slot_update_anchor:
    .quad 0
ui_canvas_dedup_slot_vec2_zero:
    .quad 0
ui_canvas_dedup_slot_set_anchor_min:
    .quad 0
ui_canvas_dedup_slot_set_anchor_max:
    .quad 0
ui_canvas_dedup_slot_set_pivot:
    .quad 0
ui_canvas_dedup_slot_resume:
    .quad 0
ui_canvas_dedup_end:
