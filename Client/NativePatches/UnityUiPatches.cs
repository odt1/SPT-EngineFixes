using System;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;

namespace EngineFixes.NativePatches;

/// <summary>
/// Stop-the-world native patches for UnityPlayer.dll UI::RectTransform and UI::Canvas hot paths
/// (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1), controlled by
/// Settings.FastUnityUiPass:
/// 1. RectDirtySkip (in-place, RVA 0x673F03..0x673F64, 98B; tools/asm/ui_rect_dirty_skip.s):
///    O(1) TransformHierarchy+0x40 dirty-bit early-out plus conservative pre-loop bit clear on
///    full-hierarchy walks inside UI::RectTransform::UpdateAnchorPositionIfTransformChanged.
/// 2. RectReadBeforeWrite (in-place, RVA 0x673F90, 29B; tools/asm/ui_rect_read_before_write.s):
///    Skips dirtying changeFlags cache lines on clean RectTransform nodes.
/// 3. CanvasDedup (trampoline cave, RVA 0xEC879C -> 0xEC87DD, 65B; tools/asm/ui_canvas_dedup.s):
///    Deduplicates 3 redundant UpdateAnchorPositionIfTransformChanged walks in
///    UI::Canvas::UpdateCanvasRectTransform when anchorMin/anchorMax/pivot are unchanged.
/// </summary>
internal static class UnityUiPatches
{
    internal const long RectDirtySkipRva = 0x673F03;

    internal static readonly byte[] RectDirtySkipOriginal =
    {
        0x48, 0x8B, 0x43, 0x20, 0x46, 0x39, 0x2C, 0x80, 0x7C, 0x46, 0x0F, 0x1F, 0x00, 0x48, 0x8B, 0x43,
        0x20, 0x41, 0x8B, 0xC8, 0x66, 0x0F, 0x7F, 0x4C, 0x24, 0x20, 0x8B, 0x14, 0x88, 0x8B, 0xCA, 0x89,
        0x54, 0x24, 0x28, 0x48, 0x8B, 0x54, 0x24, 0x20, 0x48, 0x8B, 0x42, 0x48, 0x48, 0x85, 0x2C, 0xC8,
        0x74, 0x1E, 0x48, 0x8B, 0x42, 0x20, 0x0F, 0x28, 0x4C, 0x24, 0x20, 0x0F, 0x29, 0x4C, 0x24, 0x20,
        0x44, 0x8B, 0x44, 0x24, 0x28, 0x48, 0x8B, 0x5C, 0x24, 0x20, 0x44, 0x39, 0x2C, 0x88, 0x7D, 0xBD,
        0x48, 0x8B, 0x43, 0x28, 0x41, 0x8B, 0xC8, 0x8B, 0x3C, 0x88, 0x85, 0xFF, 0x0F, 0x84, 0xA4, 0x00,
        0x00, 0x00,
    };

    // tools/asm/ui_rect_dirty_skip.s -> ui_rect_dirty_skip..ui_rect_dirty_skip_end (98 bytes)
    internal static readonly byte[] RectDirtySkipReplacement =
    {
        0x48, 0x85, 0x6B, 0x40, 0x0F, 0x84, 0xFC, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x43, 0x20, 0x4C, 0x8B,
        0x4B, 0x48, 0x44, 0x89, 0xC1, 0x8B, 0x14, 0x88, 0x85, 0xD2, 0x78, 0x0B, 0x49, 0x85, 0x2C, 0xD1,
        0x74, 0x05, 0x41, 0x89, 0xD0, 0xEB, 0xEB, 0x48, 0x8B, 0x43, 0x28, 0x44, 0x89, 0xC1, 0x8B, 0x3C,
        0x88, 0x85, 0xFF, 0x0F, 0x84, 0xCD, 0x00, 0x00, 0x00, 0x45, 0x85, 0xC0, 0x75, 0x0F, 0x3B, 0x7B,
        0x10, 0x75, 0x0A, 0x48, 0x89, 0xE8, 0x48, 0xF7, 0xD0, 0x48, 0x21, 0x43, 0x40, 0x66, 0x2E, 0x0F,
        0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00, 0x66, 0x66, 0x2E, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00,
        0x00, 0x00,
    };

    internal const long RectReadBeforeWriteRva = 0x673F90;

    internal static readonly byte[] RectReadBeforeWriteOriginal =
    {
        0x48, 0x8B, 0x43, 0x48, 0x41, 0x8B, 0xF0, 0x48, 0x8B, 0x14, 0xF0, 0x48, 0x8D, 0x0C, 0xF0, 0x48,
        0x8B, 0xC2, 0x49, 0x23, 0xC7, 0x48, 0x89, 0x01, 0x48, 0x85, 0xD5, 0x74, 0x45,
    };

    internal static readonly byte[] RectReadBeforeWriteReplacement =
    {
        0x48, 0x8B, 0x43, 0x48, 0x44, 0x89, 0xC6, 0x48, 0x8B, 0x14, 0xF0, 0x48, 0x85, 0xD5, 0x74, 0x52,
        0x4C, 0x21, 0xFA, 0x48, 0x89, 0x14, 0xF0, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90,
    };

    internal const long CanvasDedupRva = 0xEC879C;

    internal static readonly byte[] CanvasDedupOriginal =
    {
        0x48, 0x8D, 0x15, 0xAD, 0x6C, 0xE3, 0x00, 0x48, 0x8B, 0xCE, 0xE8, 0x25, 0x2A, 0x18, 0xFF, 0x48,
        0x8D, 0x15, 0x9E, 0x6C, 0xE3, 0x00, 0x48, 0x8B, 0xCE, 0xE8, 0xE6, 0x2A, 0x18, 0xFF, 0xF3, 0x44,
        0x0F, 0x10, 0x1D, 0x51, 0x1C, 0xBD, 0x00, 0x48, 0x8D, 0x55, 0x40, 0x48, 0x8B, 0xCE, 0xC7, 0x45,
        0x40, 0x00, 0x00, 0x00, 0x3F, 0xC7, 0x45, 0x44, 0x00, 0x00, 0x00, 0x3F, 0xE8, 0x63, 0x2C, 0x18,
        0xFF,
    };

    // tools/asm/ui_canvas_dedup.s -> ui_canvas_dedup..ui_canvas_dedup_end (248 bytes)
    internal static readonly byte[] CanvasDedupRoutine =
    {
        0x48, 0x8B, 0x86, 0xC8, 0x00, 0x00, 0x00, 0x48, 0x0B, 0x86, 0xD0, 0x00, 0x00, 0x00, 0x75, 0x66,
        0x48, 0xB9, 0x00, 0x00, 0x00, 0x3F, 0x00, 0x00, 0x00, 0x3F, 0x48, 0x39, 0x8E, 0xE8, 0x00, 0x00,
        0x00, 0x75, 0x53, 0x48, 0x8B, 0x05, 0x96, 0x00, 0x00, 0x00, 0xFF, 0x00, 0x48, 0x89, 0xF1, 0xBA,
        0x01, 0x00, 0x00, 0x00, 0xFF, 0x15, 0x8E, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x05, 0x7F, 0x00, 0x00,
        0x00, 0xFF, 0x08, 0x48, 0x8B, 0x86, 0xC8, 0x00, 0x00, 0x00, 0x48, 0x0B, 0x86, 0xD0, 0x00, 0x00,
        0x00, 0x75, 0x23, 0x48, 0xB9, 0x00, 0x00, 0x00, 0x3F, 0x00, 0x00, 0x00, 0x3F, 0x48, 0x39, 0x8E,
        0xE8, 0x00, 0x00, 0x00, 0x75, 0x10, 0xB8, 0x00, 0x00, 0x00, 0x3F, 0x66, 0x44, 0x0F, 0x6E, 0xD8,
        0xFF, 0x25, 0x7A, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x15, 0x53, 0x00, 0x00, 0x00, 0x48, 0x89, 0xF1,
        0xFF, 0x15, 0x52, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x15, 0x43, 0x00, 0x00, 0x00, 0x48, 0x89, 0xF1,
        0xFF, 0x15, 0x4A, 0x00, 0x00, 0x00, 0x48, 0xB8, 0x00, 0x00, 0x00, 0x3F, 0x00, 0x00, 0x00, 0x3F,
        0x66, 0x44, 0x0F, 0x6E, 0xD8, 0x48, 0x89, 0x45, 0x40, 0x48, 0x8D, 0x55, 0x40, 0x48, 0x89, 0xF1,
        0xFF, 0x15, 0x32, 0x00, 0x00, 0x00, 0xFF, 0x25, 0x34, 0x00, 0x00, 0x00, 0x0F, 0x1F, 0x40, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    // Cave address slots: s_EnterCounter, UpdateAnchorPositionIfTransformChanged, Vector2f::zero,
    // SetAnchorMin, SetAnchorMax, SetPivot, resume UpdateCanvasRectTransform+0x25D.
    internal static readonly (int Offset, long Rva)[] CanvasDedupSlots =
    {
        (0xC0, 0x1CF9AAC),
        (0xC8, 0x673E70),
        (0xD0, 0x1CFF450),
        (0xD8, 0x4B1D0),
        (0xE0, 0x4B2A0),
        (0xE8, 0x4B440),
        (0xF0, 0xEC87DD),
    };

    private static NativePatchEngine.BytePatch? _rectDirtySkipPatch;
    private static bool _rectDirtySkipFailed;

    private static NativePatchEngine.BytePatch? _rectPatch;
    private static bool _rectFailed;

    private static NativePatchEngine.BytePatch? _canvasPatch;
    private static IntPtr _canvasCaveAddress;
    private static bool _canvasFailed;

    private static bool _ready;
    private static int _loggedAppliedCount = -1;

    internal static void Init(ManualLogSource log)
    {
        _ready = BuildVerifier.UnityPlayerMatched && BuildVerifier.UnityPlayerBase != IntPtr.Zero && NativeBridge.Available;
        _rectDirtySkipFailed = false;
        _rectFailed = false;
        _canvasFailed = false;
        _loggedAppliedCount = -1;

        if (!_ready && Settings.FastUnityUiPass != null)
        {
            string reason = !NativeBridge.Available
                ? "EngineFixesNative.dll unavailable"
                : "UnityPlayer.dll build mismatch";
            RuntimeGate.MarkUnavailable(Settings.FastUnityUiPass, reason);
        }
    }

    /// <summary>
    /// Synchronizes UI native patches with current settings.
    /// Must be invoked exclusively on Unity's main thread and is non-reentrant.
    /// </summary>
    internal static void Apply(ManualLogSource log)
    {
        if (!_ready)
            return;

        IntPtr unityBase = BuildVerifier.UnityPlayerBase;
        bool want = RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FastUnityUiPass);

        SyncRectDirtySkip(unityBase, want, log);
        SyncRect(unityBase, want, log);
        SyncCanvas(unityBase, want, log);

        int applied = (_rectDirtySkipPatch != null && _rectDirtySkipPatch.Applied ? 1 : 0)
            + (_rectPatch != null && _rectPatch.Applied ? 1 : 0)
            + (_canvasPatch != null && _canvasPatch.Applied ? 1 : 0);

        if (applied != _loggedAppliedCount && (_loggedAppliedCount >= 0 || applied > 0))
        {
            _loggedAppliedCount = applied;
            log.LogInfo($"[UnityUiPatches] UI RectTransform & Canvas pass: {(applied > 0 ? $"ON ({applied}/3)" : "OFF")}");
        }
    }

    /// <summary>
    /// Restores UI native patches symmetrically and clears patch state.
    /// Must be invoked exclusively on Unity's main thread and is non-reentrant.
    /// </summary>
    internal static void Shutdown(ManualLogSource log)
    {
        if (_canvasPatch != null && _canvasPatch.Applied)
            _canvasPatch.SetEnabled(false, log);
        if (_rectPatch != null && _rectPatch.Applied)
            _rectPatch.SetEnabled(false, log);
        if (_rectDirtySkipPatch != null && _rectDirtySkipPatch.Applied)
            _rectDirtySkipPatch.SetEnabled(false, log);

        _canvasPatch = null;
        _canvasCaveAddress = IntPtr.Zero;
        _canvasFailed = false;

        _rectPatch = null;
        _rectFailed = false;

        _rectDirtySkipPatch = null;
        _rectDirtySkipFailed = false;

        _ready = false;
        _loggedAppliedCount = -1;
    }

    private static void SyncRectDirtySkip(IntPtr unityBase, bool enable, ManualLogSource log)
    {
        if (!enable)
        {
            if (_rectDirtySkipPatch != null && _rectDirtySkipPatch.Applied && _rectDirtySkipPatch.SetEnabled(false, log))
                LogDetail(log, "Unity.UiRectDirtySkip", RectDirtySkipRva, IntPtr.Zero, enabled: false);
            return;
        }

        if (_rectDirtySkipFailed)
            return;

        if (_rectDirtySkipPatch == null)
        {
            IntPtr target = new IntPtr(unityBase.ToInt64() + RectDirtySkipRva);
            if (!NativePatchEngine.VerifyBytes(target, RectDirtySkipOriginal))
            {
                log.LogWarning($"[UnityUiPatches] Original byte mismatch for RectDirtySkip at RVA 0x{RectDirtySkipRva:X}; skipping.");
                _rectDirtySkipFailed = true;
                return;
            }
            _rectDirtySkipPatch = new NativePatchEngine.BytePatch("Unity.UiRectDirtySkip", target, RectDirtySkipOriginal, RectDirtySkipReplacement);
        }

        if (!_rectDirtySkipPatch.Applied && _rectDirtySkipPatch.SetEnabled(true, log))
            LogDetail(log, "Unity.UiRectDirtySkip", RectDirtySkipRva, IntPtr.Zero, enabled: true);
    }

    private static void SyncRect(IntPtr unityBase, bool enable, ManualLogSource log)
    {
        if (!enable)
        {
            if (_rectPatch != null && _rectPatch.Applied && _rectPatch.SetEnabled(false, log))
                LogDetail(log, "Unity.UiRectReadBeforeWrite", RectReadBeforeWriteRva, IntPtr.Zero, enabled: false);
            return;
        }

        if (_rectFailed)
            return;

        if (_rectPatch == null)
        {
            IntPtr target = new IntPtr(unityBase.ToInt64() + RectReadBeforeWriteRva);
            if (!NativePatchEngine.VerifyBytes(target, RectReadBeforeWriteOriginal))
            {
                log.LogWarning($"[UnityUiPatches] Original byte mismatch for RectReadBeforeWrite at RVA 0x{RectReadBeforeWriteRva:X}; skipping.");
                _rectFailed = true;
                return;
            }
            _rectPatch = new NativePatchEngine.BytePatch("Unity.UiRectReadBeforeWrite", target, RectReadBeforeWriteOriginal, RectReadBeforeWriteReplacement);
        }

        if (!_rectPatch.Applied && _rectPatch.SetEnabled(true, log))
            LogDetail(log, "Unity.UiRectReadBeforeWrite", RectReadBeforeWriteRva, IntPtr.Zero, enabled: true);
    }

    private static void SyncCanvas(IntPtr unityBase, bool enable, ManualLogSource log)
    {
        if (!enable)
        {
            if (_canvasPatch != null && _canvasPatch.Applied && _canvasPatch.SetEnabled(false, log))
                LogDetail(log, "Unity.UiCanvasDedup", CanvasDedupRva, _canvasCaveAddress, enabled: false);
            return;
        }

        if (_canvasFailed)
            return;

        if (_canvasPatch == null)
        {
            IntPtr target = new IntPtr(unityBase.ToInt64() + CanvasDedupRva);
            if (!NativePatchEngine.VerifyBytes(target, CanvasDedupOriginal))
            {
                log.LogWarning($"[UnityUiPatches] Original byte mismatch for CanvasDedup at RVA 0x{CanvasDedupRva:X}; skipping.");
                _canvasFailed = true;
                return;
            }

            byte[] code = (byte[])CanvasDedupRoutine.Clone();
            for (int i = 0; i < CanvasDedupSlots.Length; i++)
            {
                var (offset, rva) = CanvasDedupSlots[i];
                NativePatchEngine.WriteUInt64(code, offset, unchecked((ulong)(unityBase.ToInt64() + rva)));
            }

            IntPtr caveAddr = NativePatchEngine.AllocateNearCave("Unity.UiCanvasDedup", target, code);
            if (caveAddr == IntPtr.Zero)
            {
                log.LogError("[UnityUiPatches] Failed to allocate cave for CanvasDedup; skipping.");
                _canvasFailed = true;
                return;
            }

            _canvasCaveAddress = caveAddr;
            byte[] jump = NativePatchEngine.MakeRel32Jump(target, caveAddr, CanvasDedupOriginal.Length);
            _canvasPatch = new NativePatchEngine.BytePatch("Unity.UiCanvasDedup", target, CanvasDedupOriginal, jump);
        }

        if (!_canvasPatch.Applied && _canvasPatch.SetEnabled(true, log))
            LogDetail(log, "Unity.UiCanvasDedup", CanvasDedupRva, _canvasCaveAddress, enabled: true);
    }

    private static void LogDetail(ManualLogSource log, string name, long rva, IntPtr cave, bool enabled)
    {
        bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;
        if (!detailed)
            return;
        if (enabled && cave != IntPtr.Zero)
            log.LogInfo($"[UnityUiPatches] {name}: ON (RVA 0x{rva:X}, cave=0x{cave.ToInt64():X})");
        else
            log.LogInfo($"[UnityUiPatches] {name}: {(enabled ? "ON" : "OFF")} (RVA 0x{rva:X})");
    }
}
