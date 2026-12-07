using System;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using UnityEngine;

namespace EngineFixes.NativePatches;

/// <summary>
/// Stop-the-world native bugfix for UnityPlayer!TextureStreamingUpdateCamera+0x2BB
/// (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1, RVA 0x66953B, 13 bytes inline).
///
/// Unity's TextureStreamingUpdateCamera keeps min(old_mip, new_mip) per texture, but unconditionally
/// overwrites distSq with the last renderer visited in the slice/camera pass instead of keeping
/// min(old_distSq, new_distSq). Under budget pressure, a distant bot/prop sharing a texture with a
/// close first-person weapon attachment overwrites distSq from ~0.1 to 40000+, pushing the player's
/// attachment to the back of TextureStreamingAdjustWithBudget's eviction sort.
///
/// The 13-byte inline replacement (tools/asm/unity_mip_distsq.s) reuses live rdx (= [r13]) and
/// rsi (= texIdx) to store min(xmm6, [rdx + rsi*8]) without clobbering xmm6.
/// </summary>
internal static class UnityMipStreamingPatch
{
    internal const long DistSqRva = 0x66953B;

    internal static readonly byte[] DistSqOriginal =
    {
        0x49, 0x63, 0x0C, 0xAE, 0x49, 0x8B, 0x45, 0x00, 0xF3, 0x0F, 0x11, 0x34, 0xC8,
    };

    // tools/asm/unity_mip_distsq.s -> ef_mip_distsq_inline (13 bytes exact, zero cave needed)
    internal static readonly byte[] DistSqReplacement =
    {
        0x0F, 0x28, 0xC6, 0xF3, 0x0F, 0x5D, 0x04, 0xF2, 0xF3, 0x0F, 0x11, 0x04, 0xF2,
    };

    private static NativePatchEngine.BytePatch? _patch;
    private static bool _ready;
    private static bool _loggedOn;

    public static bool IsActive => _patch != null && _patch.Applied;

    internal static void Init(ManualLogSource log)
    {
        _patch = null;
        _ready = false;
        _loggedOn = false;

        if (RuntimeGate.IsHeadless || !NativeBridge.Available || !BuildVerifier.UnityPlayerMatched || BuildVerifier.UnityPlayerBase == IntPtr.Zero)
            return;

        IntPtr target = new IntPtr(BuildVerifier.UnityPlayerBase.ToInt64() + DistSqRva);
        if (!NativePatchEngine.VerifyBytes(target, DistSqOriginal))
        {
            log.LogWarning($"[UnityMipStreamingPatch] Byte signature mismatch at UnityPlayer+0x{DistSqRva:X}; native distSq fix skipped.");
            return;
        }

        _patch = new NativePatchEngine.BytePatch("Unity.MipDistSq", target, DistSqOriginal, DistSqReplacement);
        _ready = true;

        if (Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value)
            log.LogInfo($"[UnityMipStreamingPatch] Verified TextureStreamingUpdateCamera+0x2BB at 0x{target.ToInt64():X} (13B inline).");
    }

    internal static void Apply(ManualLogSource log)
    {
        if (RuntimeGate.IsHeadless || !_ready || _patch == null)
            return;

        bool want = RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FixMipStreaming)
            && Settings.EnableRenderingAndRaidFixes.Value
            && !RuntimeGate.IsFailed(Settings.EnableRenderingAndRaidFixes)
            && !RuntimeGate.IsUnavailable(Settings.EnableRenderingAndRaidFixes)
            && QualitySettings.streamingMipmapsActive;

        if (!_patch.SetEnabled(want, log) && want)
        {
            log.LogWarning("[UnityMipStreamingPatch] BytePatch failed for Unity.MipDistSq; native distSq fix disabled while managed MipStreamingFix remains active.");
            _ready = false;
            return;
        }

        bool isOn = _patch.Applied;
        if (isOn != _loggedOn)
        {
            _loggedOn = isOn;
            log.LogInfo($"[UnityMipStreamingPatch] TextureStreamingUpdateCamera distSq min() fix: {(isOn ? "ON" : "OFF")}");
        }
    }

    internal static void Shutdown(ManualLogSource log)
    {
        if (_patch != null && _patch.Applied)
            _patch.SetEnabled(false, log);
        _patch = null;
        _ready = false;
        _loggedOn = false;
    }
}
