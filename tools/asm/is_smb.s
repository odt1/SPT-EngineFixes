.intel_syntax noprefix
.text
# Cave-backed lockless leaf replacement for MonoBehaviour::IsStateMachineBehaviour (RVA 0x77C680).
# Unity's version promotes m_ScriptCache (std::weak_ptr<MonoScriptCache>, ptr at +0xf0, control
# block at +0xf8) into a temporary std::shared_ptr<MonoScriptCache> just to read byte [cache+0x38]
# (m_IsStateMachineBehaviour), executing four atomic lock instructions (lock inc weak, lock
# cmpxchg strong, lock xadd weak, lock xadd strong) on every call.
# Caveat: AwakeFromLoadThreaded can invoke this from a preload thread, where MonoScriptCache
# ownership is held by the loaded MonoScript asset for the duration of the scene/bundle load and
# not concurrently torn down during AwakeFromLoadThreaded.
# Windows x64 ABI: rcx = MonoBehaviour* this; returns zero-extended byte [cache+0x38] in eax
# (0 if ctrl == NULL, strong refcount [ctrl+8] == 0, or cache == NULL). Leaf function: touches
# only volatile rax and rdx, leaves rsp, rcx, and all non-volatile registers untouched, and
# performs no atomic writes on the control block.
# Patch site (UnityLoopPatches.IsSmb): ONLY the exact 15-byte prologue at RVA 0x77C680..0x77C68E
# (strictly within .pdata UNWIND_INFO prolog_sz = 15, so RtlVirtualUnwind treats both the jump
# at 0x77C680 and this leaf cave outside UnityPlayer.dll as leaf functions with zero stack unwind):
#   48 89 5C 24 08         mov [rsp+8],rbx
#   48 89 74 24 10         mov [rsp+0x10],rsi
#   57                     push rdi
#   48 83 EC 20            sub rsp,0x20
# are replaced with E9 rel32 (5B) + 10 NOPs jumping to this 38-byte leaf cave.
# Unity 2022.3.43f1, UnityPlayer_Win64_player_mono_x64.pdb id BD9605D7A8BC4F21AF766D4707334ADC1.
# Verify with is_smb_check.sh (EngineFixes/Client/NativePatches/UnityLoopPatches.cs).
.globl is_smb, is_smb_end
is_smb:
    mov rdx, [rcx+0xf8]
    test rdx, rdx
    jz ret0
    cmp dword ptr [rdx+8], 0
    jz ret0
    mov rax, [rcx+0xf0]
    test rax, rax
    jz ret0
    movzx eax, byte ptr [rax+0x38]
    ret
ret0:
    xor eax, eax
    ret
is_smb_end:
