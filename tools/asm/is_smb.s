.intel_syntax noprefix
.text
# In-place lockless replacement for MonoBehaviour::IsStateMachineBehaviour (RVA 0x77C680).
# Unity's version promotes m_Script (core::weak_ptr<MonoScript>, script at +0xf0, control block
# at +0xf8) into a temporary core::shared_ptr<MonoScript> just to read byte [script+0x38]
# (m_IsStateMachineBehaviour), executing four atomic lock instructions (lock inc weak, lock
# cmpxchg strong, lock xadd weak, lock xadd strong) on every call. All 11 direct call/jmp xrefs
# in UnityPlayer.dll are main-thread-only MonoBehaviour methods, so the weak_ptr's target cannot
# be concurrently destroyed during the call.
# Windows x64 ABI: rcx = MonoBehaviour* this; returns zero-extended byte [script+0x38] in eax
# (0 if ctrl == NULL, strong refcount [ctrl+8] == 0, or script == NULL). Leaf function: touches
# only volatile rax and rdx, leaves rsp, rcx, and all non-volatile registers untouched, and
# performs no atomic writes on the control block.
# Patch site (UnityLoopPatches.IsSmb): the 43 bytes at RVA 0x77C680..0x77C6AA
#   48 89 5C 24 08         mov [rsp+8],rbx
#   48 89 74 24 10         mov [rsp+0x10],rsi
#   57                     push rdi
#   48 83 EC 20            sub rsp,0x20
#   48 8B 91 F8 00 00 00   mov rdx,[rcx+0xf8]
#   BE FF FF FF FF         mov esi,0xffffffff
#   48 85 D2               test rdx,rdx
#   74 49                  je 0x77C6E9
#   48 8B B9 F0 00 00 00   mov rdi,[rcx+0xf0]
#   F0 FF 42 0C            lock inc dword ptr [rdx+0xc]
# are overwritten in-place with these 43 bytes (38 bytes of code + 5 nops, symmetric restore).
# Unity 2022.3.43f1, UnityPlayer_Win64_player_mono_x64.pdb id BD9605D7A8BC4F21AF766D4707334ADC1.
# Verify with is_smb_check.sh (EngineFixes/Client/NativePatches/UnityLoopPatches.cs).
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
    .fill 43 - (. - is_smb), 1, 0x90
is_smb_end:
