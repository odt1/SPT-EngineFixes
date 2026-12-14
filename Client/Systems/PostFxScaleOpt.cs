using System;
using System.Reflection;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using MonoMod.Cil;
using UnityEngine;
using UnityEngine.Rendering;

namespace EngineFixes.Systems;

/// <summary>
/// Configurable GPU render-pass input scaling for Prism auto-exposure and UltimateBloom (dormant on FIKA Headless):
///   - PrismEffects.HandleExposure: scales only the initial square exposure reduction RT (100% = exact vanilla).
///   - UltimateBloom.OnRenderImageInternal: scales bloom's working input RT while preserving the untouched full-res
///     scene buffer in both native combine paths (100% = exact vanilla, no reduced copy).
/// Ported from rootdarkarchon's SPT-FuckTheseFX (MIT) using in-place MonoMod ILContext manipulators.
/// </summary>
internal static class PostFxScaleOpt
{
    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _prismPatched;
    private static bool _bloomPatched;
    private static bool _bloomWarned;

    private static bool _prismManipulatorMatched;
    private static bool _bloomManipulatorMatched;

    [ThreadStatic]
    private static BloomFrameState? _currentBloom;

    private sealed class BloomFrameState
    {
        public BloomFrameState? Previous;
        public RenderTexture? Original;
        public RenderTexture? Reduced;
    }

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized || RuntimeGate.IsHeadless)
            return;

        _log = log;
        _initialized = true;

        InstallPrismExposurePatch(harmony, log);
        InstallUltimateBloomPatch(harmony, log);

        if (Settings.DetailedPatchLogging.Value)
            log.LogInfo($"[PostFxScaleOpt] Initialized (PrismExposure={_prismPatched}, UltimateBloomScale={_bloomPatched}).");
    }

    public static void Shutdown()
    {
        _initialized = false;
        _prismPatched = false;
        _bloomPatched = false;
        _prismManipulatorMatched = false;
        _bloomManipulatorMatched = false;
        _bloomWarned = false;
        _currentBloom = null;
        _log = null;
    }

    // =========================================================================
    // 1. Prism Auto Exposure Resolution (%)
    // =========================================================================

    private static void InstallPrismExposurePatch(Harmony harmony, ManualLogSource log)
    {
        try
        {
            MethodInfo? mHandleExposure = AccessTools.DeclaredMethod(
                typeof(PrismEffects),
                nameof(PrismEffects.HandleExposure),
                new[] { typeof(RenderTexture), typeof(RenderTextureFormat) });
            if (mHandleExposure == null || mHandleExposure.IsStatic || mHandleExposure.ReturnType != typeof(void))
            {
                RuntimeGate.MarkUnavailable(Settings.PrismExposureResolutionPercent, "disabled: PrismEffects.HandleExposure not found");
                return;
            }

            _prismManipulatorMatched = false;
            if (!ManipulatorInstaller.Patch(
                harmony,
                mHandleExposure,
                typeof(PostFxScaleOpt),
                nameof(PrismExposureIlManipulator),
                () => _prismManipulatorMatched))
            {
                RuntimeGate.MarkUnavailable(Settings.PrismExposureResolutionPercent, "disabled: unsupported PrismEffects.HandleExposure IL");
                return;
            }

            _prismPatched = true;
        }
        catch (Exception ex)
        {
            log.LogWarning($"[PostFxScaleOpt] Prism exposure patch skipped: {ex.Message}");
            RuntimeGate.Fail(Settings.PrismExposureResolutionPercent, ex, nameof(InstallPrismExposurePatch));
        }
    }

    private static void PrismExposureIlManipulator(ILContext il)
    {
        MethodInfo? replacement = AccessTools.Method(typeof(PostFxScaleOpt), nameof(GetExposureInput));
        _prismManipulatorMatched = RenderPassIlPatcher.TryPatchPrismExposureInput(il, replacement);
    }

    internal static RenderTexture GetExposureInput(int width, int height, int depth, RenderTextureFormat format)
    {
        if (!_initialized || !RuntimeGate.GatePrismExposureScale)
            return RenderTexture.GetTemporary(width, height, depth, format);

        int percent = Settings.PrismExposureResolutionPercent.Value;
        return RenderTexture.GetTemporary(
            PostFxScaleMath.ScaleExposure(width, percent),
            PostFxScaleMath.ScaleExposure(height, percent),
            depth,
            format);
    }

    // =========================================================================
    // 2. Ultimate Bloom Input Scale (%)
    // =========================================================================

    private static void InstallUltimateBloomPatch(Harmony harmony, ManualLogSource log)
    {
        try
        {
            MethodInfo? mInternal = AccessTools.DeclaredMethod(
                typeof(UltimateBloom),
                nameof(UltimateBloom.OnRenderImageInternal),
                new[] { typeof(RenderTexture), typeof(RenderTexture) });
            if (mInternal == null || mInternal.IsStatic || mInternal.ReturnType != typeof(void))
            {
                RuntimeGate.MarkUnavailable(Settings.UltimateBloomInputScalePercent, "disabled: UltimateBloom.OnRenderImageInternal not found");
                return;
            }

            // Fail closed: install IL manipulator first and ONLY add prefix/finalizer if both native
            // combine source sites matched verbatim.
            _bloomManipulatorMatched = false;
            if (!ManipulatorInstaller.Patch(
                harmony,
                mInternal,
                typeof(PostFxScaleOpt),
                nameof(BloomPreserveSceneSourceIlManipulator),
                () => _bloomManipulatorMatched))
            {
                RuntimeGate.MarkUnavailable(Settings.UltimateBloomInputScalePercent, "disabled: unsupported UltimateBloom combine IL");
                return;
            }

            harmony.Patch(
                mInternal,
                prefix: new HarmonyMethod(typeof(PostFxScaleOpt), nameof(BeforeBloomPrefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(PostFxScaleOpt), nameof(AfterBloomFinalizer)) { priority = Priority.Last });

            if (!_bloomManipulatorMatched)
            {
                harmony.Unpatch(mInternal, HarmonyPatchType.All, harmony.Id);
                RuntimeGate.MarkUnavailable(Settings.UltimateBloomInputScalePercent, "disabled: UltimateBloom combine IL changed after patch");
                return;
            }

            _bloomPatched = true;
        }
        catch (Exception ex)
        {
            log.LogWarning($"[PostFxScaleOpt] UltimateBloom scale patch skipped: {ex.Message}");
            RuntimeGate.Fail(Settings.UltimateBloomInputScalePercent, ex, nameof(InstallUltimateBloomPatch));
        }
    }

    private static void BloomPreserveSceneSourceIlManipulator(ILContext il)
    {
        MethodInfo? restore = AccessTools.Method(typeof(PostFxScaleOpt), nameof(CompositeSource));
        _bloomManipulatorMatched = RenderPassIlPatcher.TryPatchBloomPreserveSceneSource(il, restore);
    }

    internal static RenderTexture CompositeSource(RenderTexture source)
    {
        BloomFrameState? frame = _currentBloom;
        return frame != null && ReferenceEquals(frame.Reduced, source) && frame.Original != null
            ? frame.Original
            : source;
    }

    private static void BeforeBloomPrefix(UltimateBloom __instance, ref RenderTexture source, out BloomFrameState? __state)
    {
        __state = null;
        // Fail closed if a later transpiler invalidated BloomPreserveSceneSourceIlManipulator on rebuild.
        if (!_initialized || !_bloomManipulatorMatched || !RuntimeGate.GateBloomInputScale)
            return;

        RenderTexture original = source;
        try
        {
            // Isolate nested calls even when an inner camera uses the unscaled path.
            if (_currentBloom != null)
            {
                __state = new BloomFrameState { Previous = _currentBloom, Original = original };
                _currentBloom = __state;
            }

            if (original == null || original.dimension != TextureDimension.Tex2D || original.volumeDepth != 1)
                return;

            float scale = Settings.UltimateBloomInputScalePercent.Value / 100f;
            PostFxScaleMath.ResolveBloomDimensions(original.width, original.height, scale, out int width, out int height);
            if (width == original.width && height == original.height)
                return;

            int downsamples = __instance != null ? Math.Max(1, __instance.GetNeededDownsamples()) : 5;
            int minDim = downsamples < 16 ? (1 << downsamples) : 65536;
            if (width < minDim || height < minDim)
                return;

            if (__state == null)
            {
                __state = new BloomFrameState { Previous = _currentBloom, Original = original };
                _currentBloom = __state;
            }

            RenderTextureDescriptor descriptor = original.descriptor;
            descriptor.width = width;
            descriptor.height = height;
            descriptor.depthBufferBits = 0;
            descriptor.msaaSamples = 1;
            descriptor.bindMS = false;
            descriptor.useMipMap = false;
            descriptor.autoGenerateMips = false;
            descriptor.enableRandomWrite = false;
            descriptor.useDynamicScale = false;
            descriptor.memoryless = RenderTextureMemoryless.None;

            RenderTexture reduced = RenderTexture.GetTemporary(descriptor);
            reduced.name = "EngineFixes Bloom Input";
            reduced.filterMode = FilterMode.Bilinear;
            reduced.wrapMode = TextureWrapMode.Clamp;
            __state.Reduced = reduced;

            RenderTexture? previousTarget = RenderTexture.active;
            bool previousSrgb = GL.sRGBWrite;
            try
            {
                GL.sRGBWrite = reduced.sRGB;
                Graphics.Blit(original, reduced);
            }
            finally
            {
                RenderTexture.active = previousTarget;
                GL.sRGBWrite = previousSrgb;
            }

            source = reduced;
        }
        catch (Exception ex)
        {
            ReleaseBloomState(__state);
            __state = null;
            source = original;
            if (!_bloomWarned)
            {
                _bloomWarned = true;
                _log?.LogWarning($"[PostFxScaleOpt] Bloom input resize failed; using original input: {ex.Message}");
            }
        }
    }

    private static Exception? AfterBloomFinalizer(Exception? __exception, ref RenderTexture source, BloomFrameState? __state)
    {
        if (__state != null)
        {
            if (__state.Original != null)
                source = __state.Original;
            ReleaseBloomState(__state);
        }

        return __exception;
    }

    private static void ReleaseBloomState(BloomFrameState? state)
    {
        if (state == null)
            return;

        _currentBloom = state.Previous;
        if (state.Reduced != null)
        {
            RenderTexture.ReleaseTemporary(state.Reduced);
            state.Reduced = null;
        }
    }
}
