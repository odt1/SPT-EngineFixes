# Clean-room x86-64 GAS inline patches for MetaXRAudioUnity.dll!sub_1800e2500
# Target binary: MetaXRAudioUnity.dll 1.103.0
#   RSDS PDB ID:   0EB4B5089C461CF08A96B91EAA87F0911
#   TimeDateStamp: 0x3BC1BACD
#   SizeOfImage:   0x00274000
#   SHA-256:       c08887f9908c6fb251fc9193e466c5bb11318c55941d68c26feb38ceef99e31b
#
# Root cause fixed (two inline sites in ovra::GeometricAudioContext cluster source mixer):
#
# Site 2 - MetaXR.EvictStarvedFadeOut (RVA 0xE2730..0xE2753, 36 bytes exact):
#   Reachable only when reader.lastSeenEpoch < cluster.epoch (fading out of an old cluster).
#   Vanilla checks currentGain == 0 && targetGain == 0 && fadeTime == 0 via three ucomiss/jp/jne
#   blocks, but when a stopped AudioSource yields r14 == 0 samples, MixFirst/MixAdd compute
#   dt = 0 / sampleRate = 0.0f < fadeTime (0.05f) and never advance currentGain/fadeTime to zero.
#   The reader stays permanently zombified in the old cluster.
#   Replacement:
#     - If r14 == 0, jump directly to 0xE2754 (evict immediately; zero samples were already mixed).
#     - Otherwise, preserve exact IEEE-754 +-0.0f parity (NaN-safe: ((a | b | c) & 0x7FFFFFFF) == 0)
#       and branch to 0xE278C if any fade field is non-zero or NaN.
#   Clobbers only eax and EFLAGS (dead at both 0xE2754 and 0xE278C); preserves xmm6 (0.0f) and all
#   other live registers (rsi, rdi, rbx, rbp, r12, r13, r14, r15).
#
# Site 1 - MetaXR.StopStaleWriteGenPump (RVA 0xE278C..0xE2793, 8 bytes exact):
#   Vanilla executes:
#     mov eax, dword ptr [rdi + 8*rbx + 0x2c]  ; reader.nextReadGen
#     mov dword ptr [r15 + 0x34], eax          ; sourceBuf->writeGen = reader.nextReadGen (BUG!)
#   and falls through into readOffset += r14; if (readOffset >= availSamples) reader.nextReadGen++.
#   When r14 == 0, 0 >= 0 is true, so a silent reader overwrites shared sourceBuf->writeGen with
#   W+1 and increments its own nextReadGen to W+2, pumping a second cluster reader on the same
#   SourceBuffer to replay the frozen 1024-sample block forever at 48000 / 1024 = 46.875 Hz.
#   When r14 > 0, 0xE2602 already set reader.nextReadGen = sourceBuf->writeGen, making the write
#   back to [r15 + 0x34] a no-op.
#   Replacement:
#     - test r14, r14; jz 0xE27BB (skip directly to `inc r12d` when zero samples were read);
#       3-byte NOP padding.
#   Makes ListenerRead strictly read-only on sourceBuf->writeGen and preserves reader.nextReadGen
#   during silence so sources resume cleanly on the next SourceWrite.
#
# Layout below matches exact byte distances inside MetaXRAudioUnity.dll sub_1800e2500 so GAS
# resolves every rel8 branch displacement symbolically with zero manual offset arithmetic:
#   +0x00 (RVA 0xE2730): ef_metaxr_evict_patch       (36 bytes: 0xE2730..0xE2753)
#   +0x24 (RVA 0xE2754): .L_evict_0xE2754            (56-byte gap: 0xE2754..0xE278B)
#   +0x5C (RVA 0xE278C): ef_metaxr_pump_patch        ( 8 bytes: 0xE278C..0xE2793)
#   +0x64 (RVA 0xE2794): .L_advance_0xE2794          (39-byte gap: 0xE2794..0xE27BA)
#   +0x8B (RVA 0xE27BB): .L_next_iter_0xE27BB        (`inc r12d`)

    .intel_syntax noprefix
    .text

    .globl ef_metaxr_evict_patch
    .globl ef_metaxr_evict_patch_end
    .globl ef_metaxr_pump_patch
    .globl ef_metaxr_pump_patch_end

ef_metaxr_evict_patch:
    test    r14, r14
    jz      .L_evict_0xE2754
    mov     eax, dword ptr [rbp + 0x0C]
    or      eax, dword ptr [rbp + 0x10]
    or      eax, dword ptr [rbp + 0x14]
    test    eax, 0x7FFFFFFF
    jnz     ef_metaxr_pump_patch
    .rept 15
    nop
    .endr
ef_metaxr_evict_patch_end:

.L_evict_0xE2754:
    .space  0x38, 0x90

ef_metaxr_pump_patch:
    test    r14, r14
    jz      .L_next_iter_0xE27BB
    nop     dword ptr [rax]
ef_metaxr_pump_patch_end:

.L_advance_0xE2794:
    .space  0x27, 0x90

.L_next_iter_0xE27BB:
    nop
