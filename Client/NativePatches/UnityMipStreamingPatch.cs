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
/// </summary>
internal static class UnityMipStreamingPatch
{
    internal const long DistSqRva = 0x66953B;
    internal const long CombineRva = 0x6696FF;
    internal const long CombineLoop3Rva = 0x669923;
    internal const int CombineFnSlot = 0x30;
    internal const int CombineLoop3Slot = 0x38;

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

    private static NativePatchEngine.BytePatch? _distSqPatch;
    private static NativePatchEngine.BytePatch? _combinePatch;
    private static IntPtr _combineTarget;
    private static IntPtr _combineFn;
    private static IntPtr _combineLoop3Addr;
    private static bool _combineUsesAvx2;
    private static bool _combineReady;
    private static bool _combineAllocFailed;
    private static bool _ready;
    private static int _loggedActiveCount;

    public static bool IsActive => _distSqPatch != null && _distSqPatch.Applied;
    public static bool IsCombineActive => _combinePatch != null && _combinePatch.Applied;

    internal static void Init(ManualLogSource log)
    {
        _distSqPatch = null;
        _combinePatch = null;
        _combineTarget = IntPtr.Zero;
        _combineFn = IntPtr.Zero;
        _combineLoop3Addr = IntPtr.Zero;
        _combineUsesAvx2 = false;
        _combineReady = false;
        _combineAllocFailed = false;
        _ready = false;
        _loggedActiveCount = 0;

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

        long unityBase = BuildVerifier.UnityPlayerBase.ToInt64();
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

        _ready = _distSqPatch != null || _combineReady;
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

        _ready = _distSqPatch != null || _combinePatch != null || (_combineReady && !_combineAllocFailed);

        int activeCount = (_distSqPatch != null && _distSqPatch.Applied ? 1 : 0)
            + (_combinePatch != null && _combinePatch.Applied ? 1 : 0);
        if (activeCount != _loggedActiveCount)
        {
            _loggedActiveCount = activeCount;
            if (activeCount > 0)
            {
                string combineTag = _combinePatch != null && _combinePatch.Applied
                    ? (_combineUsesAvx2 ? "AVX2" : "SSE2")
                    : "off";
                log.LogInfo(
                    $"[UnityMipStreamingPatch] ON ({activeCount}/2: distSq={(_distSqPatch != null && _distSqPatch.Applied ? "ON" : "off")}, combine={combineTag})");
            }
            else
            {
                log.LogInfo("[UnityMipStreamingPatch] OFF");
            }
        }
    }

    internal static void Shutdown(ManualLogSource log)
    {
        if (_combinePatch != null && _combinePatch.Applied)
            _combinePatch.SetEnabled(false, log);
        if (_distSqPatch != null && _distSqPatch.Applied)
            _distSqPatch.SetEnabled(false, log);
        _combinePatch = null;
        _distSqPatch = null;
        _combineTarget = IntPtr.Zero;
        _combineFn = IntPtr.Zero;
        _combineLoop3Addr = IntPtr.Zero;
        _combineUsesAvx2 = false;
        _combineReady = false;
        _combineAllocFailed = false;
        _ready = false;
        _loggedActiveCount = 0;
    }
}
