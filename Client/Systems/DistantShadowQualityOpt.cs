using System;
using System.Collections.Generic;
using System.IO;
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
/// Distant shadow mask resolution fix (Quarter/Half/Full, default Half) and stratified PCF filter sample reduction
/// (default 25/12/8 taps) using the embedded 22.8 KB <c>distantshadows</c> Unity AssetBundle (zero external files on disk).
/// Dormant on FIKA Headless. Composes cleanly with <see cref="ShadowCasterCuller"/> (idle depth gate),
/// <see cref="RenderPassOpt"/> (unscoped optic skip + keyword dirty cache), and <see cref="RaidFixes"/> (completed blend trim).
/// Ported from rootdarkarchon's SPT-FuckTheseFX (MIT).
/// </summary>
internal static class DistantShadowQualityOpt
{
    internal const string EmbeddedBundleResourceName = "EngineFixes.Resources.distantshadows";
    private const string EmbeddedShaderAssetPath = "Assets/DistantShadowSampling.shader";
    private static readonly Guid ExpectedAssemblyCSharpMvid = new("cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7");

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _resolutionPatched;
    private static bool _samplingPatched;
    private static bool _samplingManipulatorMatched;
    private static bool _suppressSamplingForRestore;
    private static bool _samplingWarned;

    private static AssetBundle? _bundle;
    private static Shader? _shader;
    private static MethodInfo? _setupMaskMethod;
    private static Vector4[][]? _taps;

    private static readonly Dictionary<DistantShadow, DistantShadowResolutionState> ResStates = new();
    private static readonly List<DistantShadow> DeadShadows = new();
    private static readonly Dictionary<Material, Material> ClonedMaterials = new();
    private static readonly List<Material> DeadMaterials = new();
    private static readonly Dictionary<CommandBuffer, MaskRecording> Recordings = new();
    private static readonly List<KeyValuePair<CommandBuffer, MaskRecording>> PendingRestores = new();
    private static readonly HashSet<CommandBuffer> CustomMaterialBuffers = new();
    private static readonly List<CommandBuffer> DeadBuffers = new();
    private static int _cleanupCounter;

    private static int _idDsCount;
    private static int _idDsTaps;

    private sealed class MaskRecording
    {
        public DistantShadow? Owner;
        public int Current;
        public int Previous;
        public Vector4 Projection;
        public Vector4 Parameters;
        public Rect LowViewport;
        public Rect FullViewport;
        public DistantShadow.ResolutionState Resolution;
        public RenderTexture? Depth;
        public RenderTexture? Mask;
        public RenderTexture? Blur;
        public RenderTexture? HighMask;
        public RenderTexture? HighBuffer;

        public object[] BuildArgs(CommandBuffer cb) => new object[]
        {
            cb, Current, Previous, Projection, Parameters, LowViewport, FullViewport,
            Resolution, Depth!, Mask!, Blur!, HighMask!, HighBuffer!,
        };
    }

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized || RuntimeGate.IsHeadless)
            return;

        _log = log;
        _initialized = true;
        _idDsCount = Shader.PropertyToID("_FTFX_DSCount");
        _idDsTaps = Shader.PropertyToID("_FTFX_DSTaps");

        InstallResolutionPatch(harmony, log);
        if (_resolutionPatched)
            InstallSamplingPatch(harmony, log);
        else
            MarkSamplingUnavailable("disabled: resolution patch unavailable");

        if (Settings.DetailedPatchLogging.Value)
            log.LogInfo($"[DistantShadowQualityOpt] Initialized (Resolution={_resolutionPatched}, StratifiedPcf={_samplingPatched}).");
    }

    public static void Apply()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        if (!IsResolutionActive())
            RestoreExternalResolutions();

        if (!IsSamplingActive())
            ReRecordNativeCommandBuffers();
    }

    public static void Tick()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        if (++_cleanupCounter < 300)
            return;
        _cleanupCounter = 0;

        PruneDeadEntries();
    }

    public static void OnRaidEnd()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        _suppressSamplingForRestore = true;
        try
        {
            RestoreExternalResolutions();
            ReRecordNativeCommandBuffers();
            Recordings.Clear();
            CustomMaterialBuffers.Clear();
            DestroyClonedMaterials();
            Shader.DisableKeyword("HALF_DEPTH");
            Shader.DisableKeyword("QUARTER_DEPTH");
        }
        finally
        {
            _suppressSamplingForRestore = false;
        }
    }

    public static void Shutdown()
    {
        _initialized = false;
        _suppressSamplingForRestore = true;

        try
        {
            RestoreExternalResolutions();
            ReRecordNativeCommandBuffers();
            Recordings.Clear();
            CustomMaterialBuffers.Clear();
            DestroyClonedMaterials();
            Shader.DisableKeyword("HALF_DEPTH");
            Shader.DisableKeyword("QUARTER_DEPTH");
        }
        finally
        {
            _suppressSamplingForRestore = false;
        }

        if (_bundle != null)
        {
            try { _bundle.Unload(true); } catch { }
            _bundle = null;
        }

        _shader = null;
        _setupMaskMethod = null;
        _taps = null;
        _resolutionPatched = false;
        _samplingPatched = false;
        _samplingManipulatorMatched = false;
        _samplingWarned = false;
        _cleanupCounter = 0;
        _log = null;
    }

    private static bool IsResolutionActive()
    {
        return _initialized
            && _resolutionPatched
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.FixDistantShadowResolution);
    }

    private static bool IsSamplingActive()
    {
        return _initialized
            && !_suppressSamplingForRestore
            && _samplingPatched
            && _samplingManipulatorMatched
            && _shader != null
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.FixDistantShadowResolution)
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.AdjustDistantShadowFilterSamples);
    }

    private static void MarkResolutionUnavailable(string reason)
    {
        RuntimeGate.MarkUnavailable(Settings.FixDistantShadowResolution, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowResolution, reason);
    }

    private static void MarkSamplingUnavailable(string reason)
    {
        RuntimeGate.MarkUnavailable(Settings.AdjustDistantShadowFilterSamples, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowQuarterSamples, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowHalfSamples, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowFullSamples, reason);
    }

    // =========================================================================
    // 1. Resolution Control (DistantShadow.Update Prefix at Priority.Last)
    // =========================================================================

    private static void InstallResolutionPatch(Harmony harmony, ManualLogSource log)
    {
        try
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            {
                MarkResolutionUnavailable("disabled: requires Direct3D11");
                return;
            }

            MethodInfo? mUpdate = AccessTools.DeclaredMethod(typeof(DistantShadow), nameof(DistantShadow.Update), Type.EmptyTypes);
            if (mUpdate == null || mUpdate.ReturnType != typeof(void))
            {
                MarkResolutionUnavailable("disabled: DistantShadow.Update not found");
                return;
            }

            if (Convert.ToInt32(Enum.Parse(typeof(DistantShadow.ResolutionState), "QUARTER")) != 0
                || Convert.ToInt32(Enum.Parse(typeof(DistantShadow.ResolutionState), "HALF")) != 1
                || Convert.ToInt32(Enum.Parse(typeof(DistantShadow.ResolutionState), "FULL")) != 2)
            {
                MarkResolutionUnavailable("disabled: ResolutionState enum layout changed");
                return;
            }

            _setupMaskMethod = AccessTools.DeclaredMethod(
                typeof(DistantShadow),
                nameof(DistantShadow.SetupComputeShadowMaskCommandBuffer),
                new[]
                {
                    typeof(CommandBuffer), typeof(int), typeof(int), typeof(Vector4), typeof(Vector4),
                    typeof(Rect), typeof(Rect), typeof(DistantShadow.ResolutionState), typeof(RenderTexture),
                    typeof(RenderTexture), typeof(RenderTexture), typeof(RenderTexture), typeof(RenderTexture),
                });

            harmony.Patch(
                mUpdate,
                prefix: new HarmonyMethod(typeof(DistantShadowQualityOpt), nameof(BeforeDistantShadowUpdate)) { priority = Priority.Last });

            if (_setupMaskMethod != null)
            {
                harmony.Patch(
                    _setupMaskMethod,
                    prefix: new HarmonyMethod(typeof(DistantShadowQualityOpt), nameof(BeforeMaskRecordingPrefix)));
            }

            _resolutionPatched = true;
        }
        catch (Exception ex)
        {
            log.LogWarning($"[DistantShadowQualityOpt] Resolution patch skipped: {ex.Message}");
            RuntimeGate.Fail(Settings.FixDistantShadowResolution, ex, nameof(InstallResolutionPatch));
        }
    }

    private static void EmitKeywordDisables(CommandBuffer cmdBuf, DistantShadow.ResolutionState resState)
    {
        // Vanilla SetupComputeShadowMaskCommandBuffer only enables QUARTER_DEPTH or HALF_DEPTH without
        // disabling the other, so live Quarter <-> Half <-> Full switches would otherwise leak both keywords.
        if (resState == DistantShadow.ResolutionState.QUARTER)
        {
            cmdBuf.DisableShaderKeyword("HALF_DEPTH");
        }
        else if (resState == DistantShadow.ResolutionState.HALF)
        {
            cmdBuf.DisableShaderKeyword("QUARTER_DEPTH");
        }
        else if (resState == DistantShadow.ResolutionState.FULL)
        {
            cmdBuf.DisableShaderKeyword("QUARTER_DEPTH");
            cmdBuf.DisableShaderKeyword("HALF_DEPTH");
        }
    }

    private static void BeforeMaskRecordingPrefix(
        bool __runOriginal,
        CommandBuffer cmdBuf,
        DistantShadow.ResolutionState resState)
    {
        if (!__runOriginal || cmdBuf == null)
            return;

        CustomMaterialBuffers.Remove(cmdBuf);
        if (!_initialized)
            return;

        EmitKeywordDisables(cmdBuf, resState);
    }

    private static bool CanUseStratifiedShader(DistantShadow owner, Material? original)
    {
        return owner.EnableDistantShadowPCF
            && !owner.EnableAdaptiveBias
            && !owner.EnableMultiviewTiles
            && !owner.EnablePCFShift
            && original != null
            && original.shader != null
            && original.shader.name == "EFT/DistantShadowComputeMask"
            && !original.IsKeywordEnabled("ADAPTIVE_DEPTH_BIAS")
            && !original.IsKeywordEnabled("DISTANT_SHADOW_MULTIPROJECTION")
            && !original.IsKeywordEnabled("ENABLE_PCF_SHIFT");
    }

    private static void BeforeDistantShadowUpdate(DistantShadow __instance)
    {
        if (!_initialized || __instance == null)
            return;

        try
        {
            int requested = IsResolutionActive() ? (int)Settings.DistantShadowResolution.Value : -1;

            // Guard against silent 4x/16x GPU tax: when the user opted into Half/Full WITH stratified
            // sample reduction (< 25 taps) to keep GPU cost bounded, do not force Half/Full if stratified
            // sampling is unavailable/failed or this DistantShadow instance must fall back to the 25-tap native shader.
            if (requested > (int)DistantShadow.ResolutionState.QUARTER
                && Settings.AdjustDistantShadowFilterSamples.Value
                && DistantShadowSampleMath.SelectSampleCount(
                    requested,
                    Settings.DistantShadowQuarterSamples.Value,
                    Settings.DistantShadowHalfSamples.Value,
                    Settings.DistantShadowFullSamples.Value) < 25
                && (!IsSamplingActive() || !CanUseStratifiedShader(__instance, __instance.ComputeShadowMaskMaterial)))
            {
                requested = -1;
            }

            bool overriding = requested >= 0 && requested <= 2;

            if (!ResStates.TryGetValue(__instance, out DistantShadowResolutionState? state))
            {
                if (!overriding)
                    return;

                state = new DistantShadowResolutionState();
                ResStates.Add(__instance, state);
            }

            // Runs before EFT checks texture dimensions and before CheckCommandBuffers builds keyword masks.
            __instance.CurrentMaskResolution = (DistantShadow.ResolutionState)state.Select((int)__instance.CurrentMaskResolution, requested);
            if (!overriding)
                ResStates.Remove(__instance);
        }
        catch (Exception ex)
        {
            RestoreExternalResolutions();
            RuntimeGate.Fail(Settings.FixDistantShadowResolution, ex, nameof(BeforeDistantShadowUpdate));
        }
    }

    private static void RestoreExternalResolutions()
    {
        if (ResStates.Count == 0)
            return;

        foreach (KeyValuePair<DistantShadow, DistantShadowResolutionState> pair in ResStates)
        {
            if (pair.Key != null)
            {
                pair.Key.CurrentMaskResolution = (DistantShadow.ResolutionState)pair.Value.Select(
                    (int)pair.Key.CurrentMaskResolution,
                    -1);
            }
        }

        ResStates.Clear();
    }

    // =========================================================================
    // 2. Stratified PCF Sample Control (embedded 22.8 KB AssetBundle)
    // =========================================================================

    private static void InstallSamplingPatch(Harmony harmony, ManualLogSource log)
    {
        try
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            {
                MarkSamplingUnavailable("disabled: requires Direct3D11");
                return;
            }

            if (typeof(DistantShadow).Module.ModuleVersionId != ExpectedAssemblyCSharpMvid)
            {
                MarkSamplingUnavailable("disabled: Assembly-CSharp build mismatch");
                return;
            }

            _setupMaskMethod ??= AccessTools.DeclaredMethod(
                typeof(DistantShadow),
                nameof(DistantShadow.SetupComputeShadowMaskCommandBuffer),
                new[]
                {
                    typeof(CommandBuffer), typeof(int), typeof(int), typeof(Vector4), typeof(Vector4),
                    typeof(Rect), typeof(Rect), typeof(DistantShadow.ResolutionState), typeof(RenderTexture),
                    typeof(RenderTexture), typeof(RenderTexture), typeof(RenderTexture), typeof(RenderTexture),
                });
            if (_setupMaskMethod == null)
            {
                MarkSamplingUnavailable("disabled: SetupComputeShadowMaskCommandBuffer not found");
                return;
            }

            byte[]? bundleBytes = LoadEmbeddedBundleBytes();
            if (bundleBytes == null || bundleBytes.Length == 0)
            {
                MarkSamplingUnavailable("disabled: embedded shader resource missing");
                return;
            }

            _bundle = AssetBundle.LoadFromMemory(bundleBytes);
            _shader = _bundle != null ? _bundle.LoadAsset<Shader>(EmbeddedShaderAssetPath) : null;
            if (_shader == null || !_shader.isSupported)
            {
                if (_bundle != null)
                {
                    _bundle.Unload(true);
                    _bundle = null;
                }
                _shader = null;
                MarkSamplingUnavailable("disabled: distant shadow shader unsupported");
                return;
            }

            _taps = new Vector4[26][];
            for (int count = 1; count <= 25; count++)
            {
                (float X, float Y)[] coords = DistantShadowSampleMath.ComputeTapCoords(count);
                var vec = new Vector4[25];
                for (int i = 0; i < 25; i++)
                    vec[i] = new Vector4(coords[i].X, coords[i].Y, 0f, 0f);
                _taps[count] = vec;
            }

            _samplingManipulatorMatched = false;
            if (!ManipulatorInstaller.Patch(
                harmony,
                _setupMaskMethod,
                typeof(DistantShadowQualityOpt),
                nameof(ReplaceMaskDrawIlManipulator),
                () => _samplingManipulatorMatched,
                priority: Priority.First))
            {
                _bundle?.Unload(true);
                _bundle = null;
                _shader = null;
                MarkSamplingUnavailable("disabled: unsupported SetupComputeShadowMaskCommandBuffer IL");
                return;
            }

            harmony.Patch(
                _setupMaskMethod,
                postfix: new HarmonyMethod(typeof(DistantShadowQualityOpt), nameof(AfterMaskRecordingPostfix)));

            _samplingPatched = true;
        }
        catch (Exception ex)
        {
            log.LogWarning($"[DistantShadowQualityOpt] Stratified PCF sampling unavailable; retaining native shader: {ex.Message}");
            if (_bundle != null)
            {
                try { _bundle.Unload(true); } catch { }
                _bundle = null;
            }
            _shader = null;
            RuntimeGate.Fail(Settings.AdjustDistantShadowFilterSamples, ex, nameof(InstallSamplingPatch));
        }
    }

    private static byte[]? LoadEmbeddedBundleBytes()
    {
        using Stream? stream = typeof(DistantShadowQualityOpt).Assembly.GetManifestResourceStream(EmbeddedBundleResourceName);
        if (stream == null)
            return null;

        using var ms = new MemoryStream((int)stream.Length);
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static void ReplaceMaskDrawIlManipulator(ILContext il)
    {
        MethodInfo? selectMethod = AccessTools.Method(typeof(DistantShadowQualityOpt), nameof(SelectMaskMaterial));
        _samplingManipulatorMatched = RenderPassIlPatcher.TryPatchDistantShadowMaskDraw(il, selectMethod);
    }

    internal static Material? SelectMaskMaterial(
        Material? original,
        DistantShadow? owner,
        DistantShadow.ResolutionState resolution,
        CommandBuffer? cb)
    {
        if (IsSamplingActive()
            && _taps != null
            && owner != null
            && original != null
            && (int)resolution >= 0
            && (int)resolution <= 2
            && CanUseStratifiedShader(owner, original))
        {
            int count = DistantShadowSampleMath.SelectSampleCount(
                (int)resolution,
                Settings.DistantShadowQuarterSamples.Value,
                Settings.DistantShadowHalfSamples.Value,
                Settings.DistantShadowFullSamples.Value);

            // 25 retains the exact native draw path.
            if (count < 25 && IsMaskBuffer(owner, cb))
            {
                try
                {
                    if (!ClonedMaterials.TryGetValue(original, out Material? material) || material == null)
                    {
                        // new Material(original) already copies all serialized properties and local keywords;
                        // EFT only drives per-frame DistantShadow uniforms via CommandBuffer.SetGlobal*,
                        // so re-syncing periodically in PruneDeadEntries avoids per-frame material dirtying.
                        material = new Material(original)
                        {
                            shader = _shader,
                            hideFlags = HideFlags.HideAndDontSave,
                        };
                        ClonedMaterials[original] = material;
                    }

                    cb!.SetGlobalInt(_idDsCount, count);
                    cb.SetGlobalVectorArray(_idDsTaps, _taps[count]);
                    CustomMaterialBuffers.Add(cb);
                    return material;
                }
                catch (Exception ex)
                {
                    if (!_samplingWarned)
                    {
                        _samplingWarned = true;
                        _log?.LogWarning($"[DistantShadowQualityOpt] Distant shadow draw retained natively: {ex.Message}");
                    }
                }
            }
        }

        return original;
    }

    private static bool IsMaskBuffer(DistantShadow? owner, CommandBuffer? cb)
    {
        return owner != null
            && owner.MasterCamera != null
            && cb != null
            && (ReferenceEquals(owner._computeMaskCmdBuf, cb) || ReferenceEquals(owner._computeMaskOpticCmdBuf, cb));
    }

    private static void AfterMaskRecordingPostfix(
        DistantShadow __instance,
        bool __runOriginal,
        CommandBuffer cmdBuf,
        int targetIdx,
        int targetIdxOld,
        Vector4 GlobalShadowProj,
        Vector4 TextureParams,
        Rect lowResViewport,
        Rect fullResViewport,
        DistantShadow.ResolutionState resState,
        RenderTexture lowResDepth,
        RenderTexture lowResShadowMask,
        RenderTexture blurMask,
        RenderTexture hiResShadowMask,
        RenderTexture hiResShadowMaskBuf)
    {
        // Skip recording when RenderPassOpt skipped an unscoped optic command buffer or no custom material was bound.
        if (!__runOriginal || !_initialized || !_samplingPatched || cmdBuf == null)
            return;

        if (!CustomMaterialBuffers.Remove(cmdBuf))
        {
            Recordings.Remove(cmdBuf);
            return;
        }

        if (!IsMaskBuffer(__instance, cmdBuf))
            return;

        if (!Recordings.TryGetValue(cmdBuf, out MaskRecording? rec))
            Recordings[cmdBuf] = rec = new MaskRecording();

        rec.Owner = __instance;
        rec.Current = targetIdx;
        rec.Previous = targetIdxOld;
        rec.Projection = GlobalShadowProj;
        rec.Parameters = TextureParams;
        rec.LowViewport = lowResViewport;
        rec.FullViewport = fullResViewport;
        rec.Resolution = resState;
        rec.Depth = lowResDepth;
        rec.Mask = lowResShadowMask;
        rec.Blur = blurMask;
        rec.HighMask = hiResShadowMask;
        rec.HighBuffer = hiResShadowMaskBuf;
    }

    private static void ReRecordNativeCommandBuffers()
    {
        if (Recordings.Count == 0 || _setupMaskMethod == null)
            return;

        // Snapshot and clear Recordings before invoking SetupComputeShadowMaskCommandBuffer:
        // AfterMaskRecordingPostfix removes non-custom buffers from Recordings mid-invoke,
        // which would throw InvalidOperationException if we enumerated Recordings directly.
        DistantShadowSampleMath.DrainSnapshot(Recordings, PendingRestores);

        try
        {
            for (int i = 0; i < PendingRestores.Count; i++)
            {
                CommandBuffer cb = PendingRestores[i].Key;
                MaskRecording rec = PendingRestores[i].Value;
                DistantShadow? owner = rec.Owner;
                if (owner == null || !IsMaskBuffer(owner, cb))
                    continue;

                bool isOpticBuffer = ReferenceEquals(owner._computeMaskOpticCmdBuf, cb);

                // Never re-populate buffers on disabled DistantShadow instances (DisableFeature clears buffers
                // without detaching from MasterCamera) or on inactive/unscoped optic cameras.
                if (!owner.isActiveAndEnabled
                    || !owner.PreComputeMask
                    || owner.MasterCamera == null
                    || !owner.MasterCamera.enabled
                    || (isOpticBuffer && (owner._opticCamera == null || !owner._opticCamera.isActiveAndEnabled || owner._opticCamera.targetTexture == null)))
                {
                    try { cb.Clear(); } catch { }
                    continue;
                }

                if (owner.ComputeShadowMaskMaterial == null
                    || owner.DownscaleDepthMaterial == null
                    || owner.UpscaleShadowMaskMaterial == null
                    || owner.ShadowMaskBlurMaterial == null
                    || owner._haltonOffsetsBuffer == null
                    || !owner._haltonOffsetsBuffer.IsValid()
                    || owner.mesh == null
                    || owner._depthRTs == null
                    || owner.CameraParametersCache == null
                    || (uint)rec.Current >= (uint)owner._depthRTs.Length
                    || (uint)rec.Previous >= (uint)owner._depthRTs.Length
                    || owner._depthRTs[rec.Current] == null
                    || owner._depthRTs[rec.Previous] == null
                    || (uint)rec.Current >= (uint)owner.CameraParametersCache.Count
                    || (uint)rec.Previous >= (uint)owner.CameraParametersCache.Count
                    || owner.CameraParametersCache[rec.Current] == null
                    || owner.CameraParametersCache[rec.Previous] == null
                    || rec.Depth == null
                    || rec.Mask == null
                    || rec.Blur == null
                    || rec.HighMask == null
                    || rec.HighBuffer == null)
                {
                    try { cb.Clear(); } catch { }
                    continue;
                }

                try
                {
                    cb.Clear();
                    EmitKeywordDisables(cb, rec.Resolution);
                    _setupMaskMethod.Invoke(owner, rec.BuildArgs(cb));
                }
                catch (Exception ex)
                {
                    _log?.LogWarning($"[DistantShadowQualityOpt] Native command-buffer restoration warning: {ex.Message}");
                }
            }
        }
        finally
        {
            PendingRestores.Clear();
        }
    }

    private static void PruneDeadEntries()
    {
        DeadShadows.Clear();
        foreach (KeyValuePair<DistantShadow, DistantShadowResolutionState> pair in ResStates)
        {
            if (pair.Key == null)
                DeadShadows.Add(pair.Key!);
        }
        for (int i = 0; i < DeadShadows.Count; i++)
            ResStates.Remove(DeadShadows[i]);
        DeadShadows.Clear();

        DeadMaterials.Clear();
        foreach (KeyValuePair<Material, Material> pair in ClonedMaterials)
        {
            if (pair.Key == null)
                DeadMaterials.Add(pair.Key!);
            else if (pair.Value != null)
                pair.Value.CopyPropertiesFromMaterial(pair.Key);
        }
        for (int i = 0; i < DeadMaterials.Count; i++)
        {
            DestroyMaterial(ClonedMaterials[DeadMaterials[i]]);
            ClonedMaterials.Remove(DeadMaterials[i]);
        }
        DeadMaterials.Clear();

        DeadBuffers.Clear();
        foreach (KeyValuePair<CommandBuffer, MaskRecording> pair in Recordings)
        {
            if (pair.Value.Owner == null)
                DeadBuffers.Add(pair.Key);
        }
        for (int i = 0; i < DeadBuffers.Count; i++)
            Recordings.Remove(DeadBuffers[i]);
        DeadBuffers.Clear();
    }

    private static void DestroyClonedMaterials()
    {
        foreach (Material mat in ClonedMaterials.Values)
            DestroyMaterial(mat);
        ClonedMaterials.Clear();
    }

    private static void DestroyMaterial(Material? material)
    {
        if (material == null)
            return;

        if (Application.isPlaying)
            UnityEngine.Object.Destroy(material);
        else
            UnityEngine.Object.DestroyImmediate(material);
    }
}
