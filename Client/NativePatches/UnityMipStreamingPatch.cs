using System;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using UnityEngine;

namespace EngineFixes.NativePatches;

/// <summary>
/// Stop-the-world native patches for UnityPlayer's TextureStreaming pipeline
/// (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1):
///
/// 1. Unity.MipDistSq (TextureStreamingUpdateCamera+0x2BB, RVA 0x66953B, 13 bytes inline):
///    Unity keeps min(old_mip, new_mip) per texture, but unconditionally overwrites distSq with
///    the last renderer visited in the slice/camera pass instead of keeping min(old_distSq, new_distSq).
///    Under budget pressure, a distant bot/prop sharing a texture with a close first-person weapon
///    attachment overwrites distSq from ~0.1 to 40000+, pushing the attachment to the back of
///    TextureStreamingAdjustWithBudget's eviction sort. The 13-byte inline replacement
///    (tools/asm/unity_mip_distsq.s) reuses live rdx (= [r13]) and rsi (= texIdx) to store
///    min(xmm6, [rdx + rsi*8]) without clobbering xmm6.
///
/// 2. Unity.MipCombine (TextureStreamingCombineDesiredMipLevels Loop 2, RVA 0x6696FF..0x66970B, 13 bytes):
///    Vanilla Loop 2 runs outer-over-batches (~151 batches) x inner-over-textures (~5,000+ textures),
///    performing unaligned 12-byte AoS read-modify-writes directly on finalMipLevels[] per batch.
///    The 64-byte trampoline cave (tools/asm/unity_mip_combine.s) calls our stateless L1-tiled
///    AVX2/SSE2 kernel in EngineFixesNative.dll (Native/mipcombine.c: 512-texture 4 KB stack tile,
///    exact IEEE-754 vminps(batch, acc) parity, scattering only distSq + calculatedMip) and jumps
///    directly to vanilla Loop 3 (RVA 0x669923) with xmm2 = 0.0f restored.
///
/// 3. Unity.MipUpdateRenderers (TextureStreamingManager::UpdateRenderers+0x14F, RVA 0x66BA3F..0x66BA52, 20 bytes):
///    Replaces vanilla's unprefetched 5-call/renderer slice loop with an 80-byte trampoline cave
///    (tools/asm/unity_mip_update.s) calling our pure-SSE2 16-renderer mini-batch prefetched C kernel
///    (Native/mipupdate.c: EngineFixesUpdateStreamingRenderers), with inline IsActive/GetEnabled,
///    empty-renderer skip, clean UpdateSingleRenderer fast path, strict MeshRenderer-only
///    m_TransformInfo reuse, and unit-scale ancestor check before jumping to RVA 0x66BC60.
///
/// 4. Unity.MipSkipDeadGlobalMatrix (ExtractStreamingTexturesSlow+0x177, RVA 0x66AFE7, 8 bytes inline):
///    Skips 137 bytes (0x66AFE7..0x66B06F) of provably dead GetComponent&lt;Transform&gt; + fence +
///    CalculateGlobalMatrix(&amp;[rbp-0x29]) via an inline 8-byte jmp rel32 to RVA 0x66B070.
/// </summary>
internal static class UnityMipStreamingPatch
{
    internal const long DistSqRva = 0x66953B;
    internal const long CombineRva = 0x6696FF;
    internal const long CombineLoop3Rva = 0x669923;
    internal const int CombineFnSlot = 0x30;
    internal const int CombineLoop3Slot = 0x38;

    internal const long UpdateRenderersRva = 0x66BA3F;
    internal const long UpdateRenderersExitRva = 0x66BC60;
    internal const int UpdateUnityBaseSlot = 0x38;
    internal const int UpdateFnSlot = 0x40;
    internal const int UpdateExitSlot = 0x48;

    internal const long SkipDeadMatrixRva = 0x66AFE7;

    internal static readonly byte[] DistSqOriginal =
    {
        0x49, 0x63, 0x0C, 0xAE, 0x49, 0x8B, 0x45, 0x00, 0xF3, 0x0F, 0x11, 0x34, 0xC8,
    };

    // tools/asm/unity_mip_distsq.s -> ef_mip_distsq_inline (13 bytes exact, zero cave needed)
    internal static readonly byte[] DistSqReplacement =
    {
        0x0F, 0x28, 0xC6, 0xF3, 0x0F, 0x5D, 0x04, 0xF2, 0xF3, 0x0F, 0x11, 0x04, 0xF2,
    };

    // UnityPlayer!TextureStreamingCombineDesiredMipLevels+0xFF (RVA 0x6696FF, 13 bytes):
    //   mov r12d, ebx; cmp qword ptr [r11+0x20], rbx; jbe 0x180669923
    internal static readonly byte[] CombineOriginal =
    {
        0x44, 0x8B, 0xE3, 0x49, 0x39, 0x5B, 0x20, 0x0F, 0x86, 0x17, 0x02, 0x00, 0x00,
    };

    // tools/asm/unity_mip_combine.s -> mip_combine_trampoline (64 bytes, fn_slot=0x30, loop3_slot=0x38)
    internal static readonly byte[] CombineRoutine =
    {
        0x49, 0x8B, 0x53, 0x20, 0x48, 0x85, 0xD2, 0x74, 0x21, 0x4D, 0x8B, 0x45,
        0x18, 0x4D, 0x85, 0xC0, 0x74, 0x18, 0x4C, 0x89, 0xD9, 0x41, 0x53, 0x48,
        0x83, 0xEC, 0x28, 0xFF, 0x15, 0x0F, 0x00, 0x00, 0x00, 0x48, 0x83, 0xC4,
        0x28, 0x41, 0x5B, 0x0F, 0x57, 0xD2, 0xFF, 0x25, 0x08, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
    };

    // UnityPlayer!TextureStreamingManager::UpdateRenderers+0x14F (RVA 0x66BA3F..0x66BA52, 20 bytes)
    internal static readonly byte[] UpdateRenderersOriginal =
    {
        0x49, 0xC1, 0xE4, 0x02, 0x48, 0x2B, 0xC6, 0x66, 0x44, 0x0F,
        0x70, 0xC0, 0x00, 0x48, 0x8B, 0xF0, 0x44, 0x0F, 0x54, 0xC7,
    };

    // tools/asm/unity_mip_update.s -> mip_update_trampoline (80 bytes, unity_base_slot=0x38, fn_slot=0x40, exit_slot=0x48)
    internal static readonly byte[] UpdateRenderersRoutine =
    {
        0x48, 0x83, 0xEC, 0x30, 0x4C, 0x89, 0xE9, 0x4C, 0x89, 0xF2, 0x49, 0x89, 0xF0, 0x4D, 0x89, 0xF9,
        0x48, 0x89, 0x44, 0x24, 0x20, 0x48, 0x8B, 0x05, 0x1C, 0x00, 0x00, 0x00, 0x48, 0x89, 0x44, 0x24,
        0x28, 0xFF, 0x15, 0x19, 0x00, 0x00, 0x00, 0x48, 0x83, 0xC4, 0x30, 0xFF, 0x25, 0x17, 0x00, 0x00,
        0x00, 0x0F, 0x1F, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    // UnityPlayer!TextureStreamingManager::ExtractStreamingTexturesSlow+0x177 (RVA 0x66AFE7, 8 bytes):
    //   mov rax, qword ptr [rsi+0x30]; mov rdx, qword ptr [rax+0x40]
    internal static readonly byte[] SkipDeadMatrixOriginal =
    {
        0x48, 0x8B, 0x46, 0x30, 0x48, 0x8B, 0x50, 0x40,
    };

    // tools/asm/unity_mip_update.s -> mip_skip_dead_matrix (8 bytes exact: jmp 0x66B070; nop dword ptr [rax])
    internal static readonly byte[] SkipDeadMatrixReplacement =
    {
        0xE9, 0x84, 0x00, 0x00, 0x00, 0x0F, 0x1F, 0x00,
    };

    private static NativePatchEngine.BytePatch? _distSqPatch;
    private static NativePatchEngine.BytePatch? _combinePatch;
    private static NativePatchEngine.BytePatch? _updatePatch;
    private static NativePatchEngine.BytePatch? _skipDeadMatrixPatch;

    private static IntPtr _combineTarget;
    private static IntPtr _combineFn;
    private static IntPtr _combineLoop3Addr;
    private static bool _combineUsesAvx2;
    private static bool _combineReady;
    private static bool _combineAllocFailed;

    private static IntPtr _updateTarget;
    private static IntPtr _updateFn;
    private static IntPtr _updateExitAddr;
    private static IntPtr _unityBase;
    private static bool _updateReady;
    private static bool _updateAllocFailed;

    private static bool _ready;
    private static int _loggedActiveMask;

    public static bool IsActive => _distSqPatch != null && _distSqPatch.Applied;
    public static bool IsCombineActive => _combinePatch != null && _combinePatch.Applied;
    public static bool IsUpdateRenderersActive => _updatePatch != null && _updatePatch.Applied;
    public static bool IsSkipDeadMatrixActive => _skipDeadMatrixPatch != null && _skipDeadMatrixPatch.Applied;

    internal static void Init(ManualLogSource log)
    {
        _distSqPatch = null;
        _combinePatch = null;
        _updatePatch = null;
        _skipDeadMatrixPatch = null;

        _combineTarget = IntPtr.Zero;
        _combineFn = IntPtr.Zero;
        _combineLoop3Addr = IntPtr.Zero;
        _combineUsesAvx2 = false;
        _combineReady = false;
        _combineAllocFailed = false;

        _updateTarget = IntPtr.Zero;
        _updateFn = IntPtr.Zero;
        _updateExitAddr = IntPtr.Zero;
        _unityBase = IntPtr.Zero;
        _updateReady = false;
        _updateAllocFailed = false;

        _ready = false;
        _loggedActiveMask = 0;

        if (RuntimeGate.IsHeadless)
            return;

        if (!NativeBridge.Available || !BuildVerifier.UnityPlayerMatched || BuildVerifier.UnityPlayerBase == IntPtr.Zero)
        {
            if (Settings.FastUnityMipStreaming != null)
            {
                string reason = !NativeBridge.Available
                    ? "EngineFixesNative.dll unavailable"
                    : "UnityPlayer.dll build mismatch";
                RuntimeGate.MarkUnavailable(Settings.FastUnityMipStreaming, reason);
            }
            return;
        }

        _unityBase = BuildVerifier.UnityPlayerBase;
        long unityBase = _unityBase.ToInt64();
        bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;

        IntPtr distTarget = new IntPtr(unityBase + DistSqRva);
        if (NativePatchEngine.VerifyBytes(distTarget, DistSqOriginal))
        {
            _distSqPatch = new NativePatchEngine.BytePatch("Unity.MipDistSq", distTarget, DistSqOriginal, DistSqReplacement);
            if (detailed)
                log.LogInfo($"[UnityMipStreamingPatch] Verified TextureStreamingUpdateCamera+0x2BB at 0x{distTarget.ToInt64():X} (13B inline).");
        }
        else
        {
            log.LogWarning($"[UnityMipStreamingPatch] Byte signature mismatch at UnityPlayer+0x{DistSqRva:X}; native distSq fix skipped.");
        }

        IntPtr combineTarget = new IntPtr(unityBase + CombineRva);
        IntPtr combineFn = NativeBridge.GetCombineMipBatchesAddress(out bool isAvx2);
        if (combineFn == IntPtr.Zero)
        {
            log.LogWarning("[UnityMipStreamingPatch] Native mip combine export not found in EngineFixesNative.dll; Loop 2 SIMD optimization skipped.");
        }
        else if (!NativePatchEngine.VerifyBytes(combineTarget, CombineOriginal))
        {
            log.LogWarning($"[UnityMipStreamingPatch] Byte signature mismatch at UnityPlayer+0x{CombineRva:X}; Loop 2 SIMD optimization skipped.");
        }
        else
        {
            _combineTarget = combineTarget;
            _combineFn = combineFn;
            _combineLoop3Addr = new IntPtr(unityBase + CombineLoop3Rva);
            _combineUsesAvx2 = isAvx2;
            _combineReady = true;
            if (detailed)
            {
                log.LogInfo(
                    $"[UnityMipStreamingPatch] Verified TextureStreamingCombineDesiredMipLevels+0xFF at 0x{combineTarget.ToInt64():X} "
                    + $"({(isAvx2 ? "AVX2" : "SSE2")} @ 0x{combineFn.ToInt64():X}; cave deferred until activation).");
            }
        }

        IntPtr updateTarget = new IntPtr(unityBase + UpdateRenderersRva);
        IntPtr updateFn = NativeBridge.GetUpdateStreamingRenderersAddress();
        if (updateFn == IntPtr.Zero)
        {
            log.LogWarning("[UnityMipStreamingPatch] Native UpdateStreamingRenderers export not found in EngineFixesNative.dll; UpdateRenderers optimization skipped.");
        }
        else if (!NativePatchEngine.VerifyBytes(updateTarget, UpdateRenderersOriginal))
        {
            log.LogWarning($"[UnityMipStreamingPatch] Byte signature mismatch at UnityPlayer+0x{UpdateRenderersRva:X}; UpdateRenderers optimization skipped.");
        }
        else
        {
            _updateTarget = updateTarget;
            _updateFn = updateFn;
            _updateExitAddr = new IntPtr(unityBase + UpdateRenderersExitRva);
            _updateReady = true;
            if (detailed)
            {
                log.LogInfo(
                    $"[UnityMipStreamingPatch] Verified TextureStreamingManager::UpdateRenderers+0x14F at 0x{updateTarget.ToInt64():X} "
                    + $"(SSE2 @ 0x{updateFn.ToInt64():X}; cave deferred until activation).");
            }
        }

        IntPtr skipTarget = new IntPtr(unityBase + SkipDeadMatrixRva);
        if (NativePatchEngine.VerifyBytes(skipTarget, SkipDeadMatrixOriginal))
        {
            _skipDeadMatrixPatch = new NativePatchEngine.BytePatch(
                "Unity.MipSkipDeadGlobalMatrix",
                skipTarget,
                SkipDeadMatrixOriginal,
                SkipDeadMatrixReplacement);
            if (detailed)
                log.LogInfo($"[UnityMipStreamingPatch] Verified ExtractStreamingTexturesSlow+0x177 at 0x{skipTarget.ToInt64():X} (8B inline).");
        }
        else
        {
            log.LogWarning($"[UnityMipStreamingPatch] Byte signature mismatch at UnityPlayer+0x{SkipDeadMatrixRva:X}; dead CalculateGlobalMatrix skip skipped.");
        }

        _ready = _distSqPatch != null || _combineReady || _updateReady || _skipDeadMatrixPatch != null;
    }

    internal static void Apply(ManualLogSource log)
    {
        if (RuntimeGate.IsHeadless || !_ready)
            return;

        bool want = RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FastUnityMipStreaming)
            && RuntimeGate.IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixMipStreaming)
            && QualitySettings.streamingMipmapsActive;

        if (_distSqPatch != null && !_distSqPatch.SetEnabled(want, log) && want)
        {
            log.LogWarning("[UnityMipStreamingPatch] BytePatch failed for Unity.MipDistSq; native distSq fix disabled while managed MipStreamingFix remains active.");
            _distSqPatch = null;
        }

        if (want && _combineReady && _combinePatch == null && !_combineAllocFailed)
        {
            byte[] caveCode = (byte[])CombineRoutine.Clone();
            NativePatchEngine.WriteUInt64(caveCode, CombineFnSlot, unchecked((ulong)_combineFn.ToInt64()));
            NativePatchEngine.WriteUInt64(caveCode, CombineLoop3Slot, unchecked((ulong)_combineLoop3Addr.ToInt64()));

            IntPtr cave = NativePatchEngine.AllocateNearCave("Unity.MipCombine", _combineTarget, caveCode);
            if (cave != IntPtr.Zero)
            {
                byte[] jmp = NativePatchEngine.MakeRel32Jump(_combineTarget, cave, CombineOriginal.Length);
                _combinePatch = new NativePatchEngine.BytePatch("Unity.MipCombine", _combineTarget, CombineOriginal, jmp);
                bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;
                if (detailed)
                {
                    log.LogInfo(
                        $"[UnityMipStreamingPatch] Allocated Unity.MipCombine cave at 0x{cave.ToInt64():X} "
                        + $"({(_combineUsesAvx2 ? "AVX2" : "SSE2")} @ 0x{_combineFn.ToInt64():X}).");
                }
            }
            else
            {
                log.LogError("[UnityMipStreamingPatch] Failed to allocate near cave for Unity.MipCombine; Loop 2 SIMD optimization disabled.");
                _combineAllocFailed = true;
                _combineReady = false;
            }
        }

        if (_combinePatch != null && !_combinePatch.SetEnabled(want, log) && want)
        {
            log.LogWarning("[UnityMipStreamingPatch] BytePatch failed for Unity.MipCombine; Loop 2 SIMD optimization disabled.");
            _combinePatch = null;
            _combineReady = false;
            _combineAllocFailed = true;
        }

        if (want && _updateReady && _updatePatch == null && !_updateAllocFailed)
        {
            byte[] caveCode = (byte[])UpdateRenderersRoutine.Clone();
            NativePatchEngine.WriteUInt64(caveCode, UpdateUnityBaseSlot, unchecked((ulong)_unityBase.ToInt64()));
            NativePatchEngine.WriteUInt64(caveCode, UpdateFnSlot, unchecked((ulong)_updateFn.ToInt64()));
            NativePatchEngine.WriteUInt64(caveCode, UpdateExitSlot, unchecked((ulong)_updateExitAddr.ToInt64()));

            IntPtr cave = NativePatchEngine.AllocateNearCave("Unity.MipUpdateRenderers", _updateTarget, caveCode);
            if (cave != IntPtr.Zero)
            {
                byte[] jmp = NativePatchEngine.MakeRel32Jump(_updateTarget, cave, UpdateRenderersOriginal.Length);
                _updatePatch = new NativePatchEngine.BytePatch("Unity.MipUpdateRenderers", _updateTarget, UpdateRenderersOriginal, jmp);
                bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;
                if (detailed)
                {
                    log.LogInfo(
                        $"[UnityMipStreamingPatch] Allocated Unity.MipUpdateRenderers cave at 0x{cave.ToInt64():X} "
                        + $"(SSE2 @ 0x{_updateFn.ToInt64():X}).");
                }
            }
            else
            {
                log.LogError("[UnityMipStreamingPatch] Failed to allocate near cave for Unity.MipUpdateRenderers; UpdateRenderers optimization disabled.");
                _updateAllocFailed = true;
                _updateReady = false;
            }
        }

        if (_updatePatch != null && !_updatePatch.SetEnabled(want, log) && want)
        {
            log.LogWarning("[UnityMipStreamingPatch] BytePatch failed for Unity.MipUpdateRenderers; UpdateRenderers optimization disabled.");
            _updatePatch = null;
            _updateReady = false;
            _updateAllocFailed = true;
        }

        if (_skipDeadMatrixPatch != null && !_skipDeadMatrixPatch.SetEnabled(want, log) && want)
        {
            log.LogWarning("[UnityMipStreamingPatch] BytePatch failed for Unity.MipSkipDeadGlobalMatrix; dead CalculateGlobalMatrix skip disabled.");
            _skipDeadMatrixPatch = null;
        }

        _ready = _distSqPatch != null
            || _combinePatch != null
            || (_combineReady && !_combineAllocFailed)
            || _updatePatch != null
            || (_updateReady && !_updateAllocFailed)
            || _skipDeadMatrixPatch != null;

        bool distOn = _distSqPatch != null && _distSqPatch.Applied;
        bool combineOn = _combinePatch != null && _combinePatch.Applied;
        bool updateOn = _updatePatch != null && _updatePatch.Applied;
        bool skipOn = _skipDeadMatrixPatch != null && _skipDeadMatrixPatch.Applied;

        int activeMask = (distOn ? 1 : 0)
            | (combineOn ? 2 : 0)
            | (updateOn ? 4 : 0)
            | (skipOn ? 8 : 0);

        if (activeMask != _loggedActiveMask)
        {
            _loggedActiveMask = activeMask;
            if (activeMask != 0)
            {
                int activeCount = (distOn ? 1 : 0) + (combineOn ? 1 : 0) + (updateOn ? 1 : 0) + (skipOn ? 1 : 0);
                string combineTag = combineOn ? (_combineUsesAvx2 ? "AVX2" : "SSE2") : "off";
                log.LogInfo(
                    $"[UnityMipStreamingPatch] ON ({activeCount}/4: distSq={(distOn ? "ON" : "off")}, combine={combineTag}, update={(updateOn ? "ON" : "off")}, skipDeadMat={(skipOn ? "ON" : "off")})");
            }
            else
            {
                log.LogInfo("[UnityMipStreamingPatch] OFF");
            }
        }
    }

    internal static void Shutdown(ManualLogSource log)
    {
        if (_skipDeadMatrixPatch != null && _skipDeadMatrixPatch.Applied)
            _skipDeadMatrixPatch.SetEnabled(false, log);
        if (_updatePatch != null && _updatePatch.Applied)
            _updatePatch.SetEnabled(false, log);
        if (_combinePatch != null && _combinePatch.Applied)
            _combinePatch.SetEnabled(false, log);
        if (_distSqPatch != null && _distSqPatch.Applied)
            _distSqPatch.SetEnabled(false, log);

        _skipDeadMatrixPatch = null;
        _updatePatch = null;
        _combinePatch = null;
        _distSqPatch = null;

        _combineTarget = IntPtr.Zero;
        _combineFn = IntPtr.Zero;
        _combineLoop3Addr = IntPtr.Zero;
        _combineUsesAvx2 = false;
        _combineReady = false;
        _combineAllocFailed = false;

        _updateTarget = IntPtr.Zero;
        _updateFn = IntPtr.Zero;
        _updateExitAddr = IntPtr.Zero;
        _unityBase = IntPtr.Zero;
        _updateReady = false;
        _updateAllocFailed = false;

        _ready = false;
        _loggedActiveMask = 0;
    }
}
