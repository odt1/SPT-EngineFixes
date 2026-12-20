using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace EngineFixes.Systems;

/// <summary>
/// Full 4-shader /O3 DistantShadow pipeline overhaul and resolution fix (Quarter/Half/Full, default Half) using
/// the embedded 31.1 KB <c>distantshadows</c> Unity 2022.3.43f1 AssetBundle (zero external files on disk):
///   1. <c>DistantShadowDownscale.shader</c>: /O3 checkerboard min/max depth reduction without /Od integer divides.
///   2. <c>DistantShadowSampling.shader</c>: Pass 0 with reversed-Z sky &amp; frustum early-outs, wave-uniform
///      sub-texel parallax skip + 12-step orthographic <c>FindOccluder</c>, CPU-preweighted rotated Gaussian taps,
///      and blend-finished skip; Pass 1 <c>_BlurMask</c> extended to <c>Half</c> resolution (4 contiguous gathers
///      matching vanilla Quarter's 8x8 full-res footprint).
///   3. <c>DistantShadowUpscale.shader</c>: Fixes EFT's <c>HALF_DEPTH</c> center-tap bug (<c>pos &gt;&gt; 2</c> -&gt;
///      <c>pos &gt;&gt; 1</c>), replaces 10x 4x4 <c>unity_CameraInvProjection</c> matmuls + 3 GPU scratch arrays
///      with <c>rcp(_ZBufferParams.z * z + _ZBufferParams.w)</c>, and runs with <c>ENABLE_BLUR_MASK</c> at Half.
///   4. <c>DistantShadowBlur.shader</c>: Replaces 16-28x 4x4 matmuls + scratch arrays + UV roundtrips with
///      direct clamped integer loads + <c>rcp</c> eye-depth and <c>ENABLE_BLUR_MASK</c> early discard at Half.
/// Dormant on FIKA Headless. Composes cleanly with <see cref="ShadowCasterCuller"/> (idle depth gate),
/// <see cref="RenderPassOpt"/> (unscoped optic skip + keyword dirty cache), and <see cref="RaidFixes"/> (completed blend trim).
/// Resolution and stratified PCF concept originally ported from rootdarkarchon's SPT-FuckTheseFX (MIT).
/// </summary>
internal static class DistantShadowQualityOpt
{
    internal const string EmbeddedBundleResourceName = "EngineFixes.Resources.distantshadows";
    internal const string DownscaleShaderAssetPath = "Assets/DistantShadowDownscale.shader";
    internal const string SamplingShaderAssetPath = "Assets/DistantShadowSampling.shader";
    internal const string UpscaleShaderAssetPath = "Assets/DistantShadowUpscale.shader";
    internal const string BlurShaderAssetPath = "Assets/DistantShadowBlur.shader";
    private static readonly Guid ExpectedAssemblyCSharpMvid = new("cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7");

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _resolutionPatched;
    private static bool _pipelinePatched;
    private static bool _suppressForRestore;
    private static bool _pipelineWarned;

    private static AssetBundle? _bundle;
    private static Shader? _downscaleShader;
    private static Shader? _samplingShader;
    private static Shader? _upscaleShader;
    private static Shader? _blurShader;
    private static MethodInfo? _setupMaskMethod;
    private static Vector4[][]? _uniformTaps;
    private static Vector4[][]? _gaussTaps;

    // UnityEngine.Object overrides Equals() so any two destroyed ("fake-null") objects compare equal,
    // which can conflate distinct destroyed keys in Dictionary<T, V>. Reference equality is immune.
    private sealed class ReferenceEqualityComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ReferenceEqualityComparer<T> Instance = new();
        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private static readonly Dictionary<DistantShadow, DistantShadowResolutionState> ResStates = new(ReferenceEqualityComparer<DistantShadow>.Instance);
    private static readonly List<DistantShadow> DeadShadows = new();
    private static readonly Dictionary<Material, Material> ClonedMaterials = new(ReferenceEqualityComparer<Material>.Instance);
    private static readonly List<Material> DeadMaterials = new();
    private static readonly Dictionary<CommandBuffer, MaskRecording> Recordings = new();
    private static readonly List<KeyValuePair<CommandBuffer, MaskRecording>> PendingRestores = new();
    private static readonly List<CommandBuffer> DeadBuffers = new();
    private static int _cleanupCounter;

    // EFT global shader property IDs
    private static int _idGlobalShadow;
    private static int _idGlobalShadowSampled;
    private static int _idGlobalShadowWorldToScreen;
    private static int _idGlobalShadowWorldToView;
    private static int _idGlobalShadowProjection;
    private static int _idParallaxSearchMul;
    private static int _idGlobalShadowSettings;
    private static int _idDepthTextureTexelSize;
    private static int _idGlobalShadowSampled2;
    private static int _idGlobalShadowWorldToScreen2;
    private static int _idGlobalShadowWorldToView2;
    private static int _idGlobalShadowProjection2;
    private static int _idGlobalShadowProj;
    private static int _idGlobalShadowTexelSize;
    private static int _idDebugParams;
    private static int _idGlobalShadowL0;
    private static int _idGlobalShadowL0Old;
    private static int _idGlobalShadowL1;
    private static int _idLowResDepth;
    private static int _idHaltonOffsets;
    private static int _idShadowMaskLowRes;
    private static int _idBlurMask;
    private static int _idDsBlurThreshold;
    private static int _idMainTex;
    private static int _idPreComputedGlobalShadow;

    // EngineFixes stratified PCF shader property IDs
    private static int _idDsCount;
    private static int _idDsInvCount;
    private static int _idDsTaps;
    private static int _idDsGaussTaps;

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
        InitShaderIds();

        InstallPatches(harmony, log);

        if (Settings.DetailedPatchLogging.Value)
            log.LogInfo($"[DistantShadowQualityOpt] Initialized (Resolution={_resolutionPatched}, OptimizedPipeline={_pipelinePatched}).");
    }

    private static void InitShaderIds()
    {
        _idGlobalShadow = Shader.PropertyToID("GlobalShadow");
        _idGlobalShadowSampled = Shader.PropertyToID("GlobalShadowSampled");
        _idGlobalShadowWorldToScreen = Shader.PropertyToID("GlobalShadowWorldToScreen");
        _idGlobalShadowWorldToView = Shader.PropertyToID("GlobalShadowWorldToView");
        _idGlobalShadowProjection = Shader.PropertyToID("GlobalShadowProjection");
        _idParallaxSearchMul = Shader.PropertyToID("ParallaxSearchMul");
        _idGlobalShadowSettings = Shader.PropertyToID("GlobalShadowSettings");
        _idDepthTextureTexelSize = Shader.PropertyToID("DepthTexture_TexelSize");
        _idGlobalShadowSampled2 = Shader.PropertyToID("GlobalShadowSampled2");
        _idGlobalShadowWorldToScreen2 = Shader.PropertyToID("GlobalShadowWorldToScreen2");
        _idGlobalShadowWorldToView2 = Shader.PropertyToID("GlobalShadowWorldToView2");
        _idGlobalShadowProjection2 = Shader.PropertyToID("GlobalShadowProjection2");
        _idGlobalShadowProj = Shader.PropertyToID("GlobalShadowProj");
        _idGlobalShadowTexelSize = Shader.PropertyToID("GlobalShadowTexelSize");
        _idDebugParams = Shader.PropertyToID("DebugParams");
        _idGlobalShadowL0 = Shader.PropertyToID("GlobalShadowL0");
        _idGlobalShadowL0Old = Shader.PropertyToID("GlobalShadowL0Old");
        _idGlobalShadowL1 = Shader.PropertyToID("GlobalShadowL1");
        _idLowResDepth = Shader.PropertyToID("_LowResDepth");
        _idHaltonOffsets = Shader.PropertyToID("HaltonOffsets");
        _idShadowMaskLowRes = Shader.PropertyToID("ShadowMaskLowRes");
        _idBlurMask = Shader.PropertyToID("_BlurMask");
        _idDsBlurThreshold = Shader.PropertyToID("DSBlurThreshold");
        _idMainTex = Shader.PropertyToID("_MainTex");
        _idPreComputedGlobalShadow = Shader.PropertyToID("PreComputedGlobalShadow");

        _idDsCount = Shader.PropertyToID("_FTFX_DSCount");
        _idDsInvCount = Shader.PropertyToID("_EF_DSInvCount");
        _idDsTaps = Shader.PropertyToID("_FTFX_DSTaps");
        _idDsGaussTaps = Shader.PropertyToID("_EF_DSGaussTaps");
    }

    public static void Apply()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        if (!IsResolutionActive())
            RestoreExternalResolutions();

        if (!IsOptimizedPipelineActive())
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

        _suppressForRestore = true;
        try
        {
            RestoreExternalResolutions();
            ReRecordNativeCommandBuffers();
            Recordings.Clear();
            DestroyClonedMaterials();
            Shader.DisableKeyword("HALF_DEPTH");
            Shader.DisableKeyword("QUARTER_DEPTH");
            Shader.DisableKeyword("ENABLE_BLUR_MASK");
        }
        finally
        {
            _suppressForRestore = false;
        }
    }

    public static void Shutdown()
    {
        _initialized = false;
        _suppressForRestore = true;

        try
        {
            RestoreExternalResolutions();
            ReRecordNativeCommandBuffers();
            Recordings.Clear();
            DestroyClonedMaterials();
            Shader.DisableKeyword("HALF_DEPTH");
            Shader.DisableKeyword("QUARTER_DEPTH");
            Shader.DisableKeyword("ENABLE_BLUR_MASK");
        }
        finally
        {
            _suppressForRestore = false;
        }

        UnloadShaders();
        _setupMaskMethod = null;
        _uniformTaps = null;
        _gaussTaps = null;
        _resolutionPatched = false;
        _pipelinePatched = false;
        _pipelineWarned = false;
        _cleanupCounter = 0;
        _log = null;
    }

    private static void UnloadShaders()
    {
        if (_bundle != null)
        {
            try { _bundle.Unload(true); } catch { }
            _bundle = null;
        }

        _downscaleShader = null;
        _samplingShader = null;
        _upscaleShader = null;
        _blurShader = null;
    }

    private static bool IsResolutionActive()
    {
        return _initialized
            && _resolutionPatched
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.FixDistantShadowResolution);
    }

    private static bool IsOptimizedPipelineActive()
    {
        return _initialized
            && !_suppressForRestore
            && _pipelinePatched
            && _downscaleShader != null
            && _samplingShader != null
            && _upscaleShader != null
            && _blurShader != null
            && _uniformTaps != null
            && _gaussTaps != null
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.FixDistantShadowResolution);
    }

    private static void MarkAllUnavailable(string reason)
    {
        RuntimeGate.MarkUnavailable(Settings.FixDistantShadowResolution, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowResolution, reason);
        MarkSamplingUnavailable(reason);
    }

    private static void MarkSamplingUnavailable(string reason)
    {
        RuntimeGate.MarkUnavailable(Settings.AdjustDistantShadowFilterSamples, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowQuarterSamples, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowHalfSamples, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowFullSamples, reason);
    }

    // =========================================================================
    // 1. Installation (Resolution Control + 4-Shader /O3 Embedded AssetBundle)
    // =========================================================================

    private static void InstallPatches(Harmony harmony, ManualLogSource log)
    {
        try
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            {
                MarkAllUnavailable("disabled: requires Direct3D11");
                return;
            }

            if (typeof(DistantShadow).Module.ModuleVersionId != ExpectedAssemblyCSharpMvid)
            {
                MarkAllUnavailable("disabled: Assembly-CSharp build mismatch");
                return;
            }

            MethodInfo? mUpdate = AccessTools.DeclaredMethod(typeof(DistantShadow), nameof(DistantShadow.Update), Type.EmptyTypes);
            if (mUpdate == null || mUpdate.ReturnType != typeof(void))
            {
                MarkAllUnavailable("disabled: DistantShadow.Update not found");
                return;
            }

            if (Convert.ToInt32(Enum.Parse(typeof(DistantShadow.ResolutionState), "QUARTER")) != 0
                || Convert.ToInt32(Enum.Parse(typeof(DistantShadow.ResolutionState), "HALF")) != 1
                || Convert.ToInt32(Enum.Parse(typeof(DistantShadow.ResolutionState), "FULL")) != 2)
            {
                MarkAllUnavailable("disabled: ResolutionState enum layout changed");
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

            if (_setupMaskMethod == null)
            {
                MarkAllUnavailable("disabled: SetupComputeShadowMaskCommandBuffer not found");
                return;
            }

            bool shadersLoaded = LoadEmbeddedShaders(log);
            if (shadersLoaded)
                BuildPreweightedTapTables();
            else
                MarkSamplingUnavailable("disabled: embedded distant shadow shader bundle unavailable");

            harmony.Patch(
                mUpdate,
                prefix: new HarmonyMethod(typeof(DistantShadowQualityOpt), nameof(BeforeDistantShadowUpdate)) { priority = Priority.Last });

            // Run AFTER RenderPassOpt (unscoped optic skip -> __runOriginal=false) and RaidFixes
            // (completed-blend DisableShaderKeyword) so both compose cleanly before we record draws.
            harmony.Patch(
                _setupMaskMethod,
                prefix: new HarmonyMethod(typeof(DistantShadowQualityOpt), nameof(SetupComputeMaskPrefix)) { priority = Priority.Last });

            _resolutionPatched = true;
            _pipelinePatched = shadersLoaded;
        }
        catch (Exception ex)
        {
            UnloadShaders();
            log.LogWarning($"[DistantShadowQualityOpt] Patch skipped: {ex.Message}");
            RuntimeGate.Fail(Settings.FixDistantShadowResolution, ex, nameof(InstallPatches));
        }
    }

    private static bool LoadEmbeddedShaders(ManualLogSource log)
    {
        byte[]? bundleBytes = LoadEmbeddedBundleBytes();
        if (bundleBytes == null || bundleBytes.Length == 0)
        {
            log.LogWarning("[DistantShadowQualityOpt] Embedded shader bundle resource missing.");
            return false;
        }

        _bundle = AssetBundle.LoadFromMemory(bundleBytes);
        if (_bundle == null)
        {
            log.LogWarning("[DistantShadowQualityOpt] AssetBundle.LoadFromMemory returned null.");
            return false;
        }

        _downscaleShader = _bundle.LoadAsset<Shader>(DownscaleShaderAssetPath);
        _samplingShader = _bundle.LoadAsset<Shader>(SamplingShaderAssetPath);
        _upscaleShader = _bundle.LoadAsset<Shader>(UpscaleShaderAssetPath);
        _blurShader = _bundle.LoadAsset<Shader>(BlurShaderAssetPath);

        if (_downscaleShader == null || !_downscaleShader.isSupported
            || _samplingShader == null || !_samplingShader.isSupported || _samplingShader.passCount < 2
            || _upscaleShader == null || !_upscaleShader.isSupported
            || _blurShader == null || !_blurShader.isSupported || _blurShader.passCount < 2)
        {
            log.LogWarning("[DistantShadowQualityOpt] One or more embedded distant shadow shaders are missing or unsupported on this GPU.");
            UnloadShaders();
            return false;
        }

        return true;
    }

    private static void BuildPreweightedTapTables()
    {
        _uniformTaps = new Vector4[26][];
        _gaussTaps = new Vector4[26][];

        for (int count = 1; count <= 25; count++)
        {
            DistantShadowSampleMath.ComputePreweightedTaps(count, out var uTaps, out var gTaps);
            var uVec = new Vector4[25];
            var gVec = new Vector4[25];
            for (int i = 0; i < 25; i++)
            {
                uVec[i] = new Vector4(uTaps[i].X, uTaps[i].Y, uTaps[i].Weight, 0f);
                gVec[i] = new Vector4(gTaps[i].X, gTaps[i].Y, gTaps[i].Weight, 0f);
            }
            _uniformTaps[count] = uVec;
            _gaussTaps[count] = gVec;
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

    private static bool IsExpectedMaterial(Material? mat, string expectedShaderName)
    {
        return mat != null
            && mat.shader != null
            && string.Equals(mat.shader.name, expectedShaderName, StringComparison.Ordinal);
    }

    internal static bool CanUseOptimizedPipeline(DistantShadow? owner)
    {
        if (owner == null)
            return false;

        return owner.EnableDistantShadowPCF
            && !owner.EnableAdaptiveBias
            && !owner.EnableMultiviewTiles
            && !owner.EnablePCFShift
            && IsExpectedMaterial(owner.DownscaleDepthMaterial, "EFT/DistantShadowDownscaleDepth")
            && IsExpectedMaterial(owner.ComputeShadowMaskMaterial, "EFT/DistantShadowComputeMask")
            && IsExpectedMaterial(owner.UpscaleShadowMaskMaterial, "EFT/DistantShadowUpscaleMask")
            && IsExpectedMaterial(owner.ShadowMaskBlurMaterial, "EFT/DistantShadowBlur")
            && !owner.ComputeShadowMaskMaterial.IsKeywordEnabled("ADAPTIVE_DEPTH_BIAS")
            && !owner.ComputeShadowMaskMaterial.IsKeywordEnabled("DISTANT_SHADOW_MULTIPROJECTION")
            && !owner.ComputeShadowMaskMaterial.IsKeywordEnabled("ENABLE_PCF_SHIFT");
    }

    // =========================================================================
    // 2. Resolution Control (DistantShadow.Update Prefix at Priority.Last)
    // =========================================================================

    private static void BeforeDistantShadowUpdate(DistantShadow __instance)
    {
        if (!_initialized || __instance == null)
            return;

        try
        {
            int requested = IsResolutionActive() ? (int)Settings.DistantShadowResolution.Value : -1;

            // Guard against silent 4x/16x GPU tax and EFT's HALF_DEPTH (pos >> 2) upscale bug:
            // never force Half/Full if our optimized 4-shader pipeline is unavailable or cannot
            // handle this DistantShadow instance's shader configuration.
            if (requested > (int)DistantShadow.ResolutionState.QUARTER
                && (!IsOptimizedPipelineActive() || !CanUseOptimizedPipeline(__instance)))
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
    // 3. Optimized 4-Shader CommandBuffer Recording (Priority.Last Prefix)
    // =========================================================================

    private static Material GetOrCreateClonedMaterial(Material original, Shader replacementShader)
    {
        if (ClonedMaterials.TryGetValue(original, out Material? material)
            && material != null
            && ReferenceEquals(material.shader, replacementShader))
        {
            return material;
        }

        if (material != null)
            DestroyMaterial(material);

        // new Material(original) already copies all serialized properties and local keywords;
        // EFT only drives per-frame DistantShadow uniforms via CommandBuffer.SetGlobal* / MPB,
        // so re-syncing periodically in PruneDeadEntries avoids per-frame material dirtying.
        material = new Material(original)
        {
            shader = replacementShader,
            hideFlags = HideFlags.HideAndDontSave,
        };
        ClonedMaterials[original] = material;
        return material;
    }

    private static bool SetupComputeMaskPrefix(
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
        RenderTexture? blurMask,
        RenderTexture hiResShadowMask,
        RenderTexture hiResShadowMaskBuf)
    {
        if (!__runOriginal || cmdBuf == null)
            return true;

        if (!_initialized)
            return true;

        EmitKeywordDisables(cmdBuf, resState);

        if (!IsOptimizedPipelineActive()
            || !CanUseOptimizedPipeline(__instance)
            || !IsMaskBuffer(__instance, cmdBuf))
        {
            Recordings.Remove(cmdBuf);
            return true;
        }

        if (__instance.mesh == null
            || __instance._haltonOffsetsBuffer == null
            || !__instance._haltonOffsetsBuffer.IsValid()
            || __instance._depthRTs == null
            || __instance.CameraParametersCache == null
            || (uint)targetIdx >= (uint)__instance._depthRTs.Length
            || (uint)targetIdx >= (uint)__instance.CameraParametersCache.Count
            || __instance._depthRTs[targetIdx] == null
            || __instance.CameraParametersCache[targetIdx] == null
            || (__instance.EnableShadowsBlend
                && ((uint)targetIdxOld >= (uint)__instance._depthRTs.Length
                    || (uint)targetIdxOld >= (uint)__instance.CameraParametersCache.Count
                    || __instance._depthRTs[targetIdxOld] == null
                    || __instance.CameraParametersCache[targetIdxOld] == null)))
        {
            Recordings.Remove(cmdBuf);
            return true;
        }

        try
        {
            int count = RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.AdjustDistantShadowFilterSamples)
                ? DistantShadowSampleMath.SelectSampleCount(
                    (int)resState,
                    Settings.DistantShadowQuarterSamples.Value,
                    Settings.DistantShadowHalfSamples.Value,
                    Settings.DistantShadowFullSamples.Value)
                : 25;

            Material downscaleMat = GetOrCreateClonedMaterial(__instance.DownscaleDepthMaterial, _downscaleShader!);
            Material samplingMat = GetOrCreateClonedMaterial(__instance.ComputeShadowMaskMaterial, _samplingShader!);
            Material upscaleMat = GetOrCreateClonedMaterial(__instance.UpscaleShadowMaskMaterial, _upscaleShader!);
            Material blurMat = GetOrCreateClonedMaterial(__instance.ShadowMaskBlurMaterial, _blurShader!);

            DistantShadow.CachedParameters curParams = __instance.CameraParametersCache[targetIdx];
            cmdBuf.SetGlobalTexture(_idGlobalShadow, __instance._depthRTs[targetIdx]);
            cmdBuf.SetGlobalTexture(_idGlobalShadowSampled, __instance._depthRTs[targetIdx]);
            cmdBuf.SetGlobalMatrix(_idGlobalShadowWorldToScreen, curParams._cachedGlobalShadowWorldToScreen);
            cmdBuf.SetGlobalMatrix(_idGlobalShadowWorldToView, curParams._cachedGlobalShadowWorldToView);
            cmdBuf.SetGlobalMatrix(_idGlobalShadowProjection, curParams._cachedGlobalShadowProjGPU);

            float parallaxMul = __instance.ParallaxSearchMul;
            if (__instance.AutoParallaxSearchMul)
            {
                float autoMul = __instance.SunAltSpeed != 0f
                    ? Mathf.Max(__instance.ComputeParallaxSearchMul(__instance.SunAltSpeed, __instance.SunAltCosine), 0f)
                    : 0f;
                // Match vanilla EFT computation verbatim; our shader handles wave-uniform sub-texel skip + 12-step ortho march.
                autoMul = Mathf.Min(parallaxMul, __instance.ParallaxSearchMul);
                parallaxMul = Mathf.Lerp(parallaxMul, autoMul, __instance.AutoMulChangeSpeed);
            }
            parallaxMul *= Mathf.Clamp01(__instance.ParallaxSearchMulFadeInTimeCur / 10f);
            cmdBuf.SetGlobalFloat(_idParallaxSearchMul, parallaxMul);

            float adaptiveFlag = __instance.EnableAdaptiveBias ? 1f : 0f;
            cmdBuf.SetGlobalVector(
                _idGlobalShadowSettings,
                new Vector4(adaptiveFlag, __instance.ConstantBias, __instance.AdaptiveBiasK, __instance.PCFShift));

            int fullW = Math.Max(1, __instance.FullResWidth());
            int fullH = Math.Max(1, __instance.FullResHeight());
            cmdBuf.SetGlobalVector(
                _idDepthTextureTexelSize,
                new Vector4(fullW, fullH, 1f / fullW, 1f / fullH));

            if (__instance.EnableShadowsBlend)
            {
                DistantShadow.CachedParameters oldParams = __instance.CameraParametersCache[targetIdxOld];
                cmdBuf.SetGlobalTexture(_idGlobalShadowSampled2, __instance._depthRTs[targetIdxOld]);
                cmdBuf.SetGlobalMatrix(_idGlobalShadowWorldToScreen2, oldParams._cachedGlobalShadowWorldToScreen);
                cmdBuf.SetGlobalMatrix(_idGlobalShadowWorldToView2, oldParams._cachedGlobalShadowWorldToView);
                cmdBuf.SetGlobalMatrix(_idGlobalShadowProjection2, oldParams._cachedGlobalShadowProjGPU);
            }

            cmdBuf.SetGlobalVector(_idGlobalShadowProj, GlobalShadowProj);
            cmdBuf.SetGlobalVector(_idGlobalShadowTexelSize, TextureParams);
            cmdBuf.SetGlobalVector(_idDebugParams, new Vector4(__instance.SamplingRotation / 180f, 0f, 0f, 0f));
            cmdBuf.SetGlobalVector(_idGlobalShadowL0, curParams._cachedLightDirection);
            if ((uint)targetIdxOld < (uint)__instance.CameraParametersCache.Count
                && __instance.CameraParametersCache[targetIdxOld] != null)
            {
                cmdBuf.SetGlobalVector(_idGlobalShadowL0Old, __instance.CameraParametersCache[targetIdxOld]._cachedLightDirection);
            }
            if (TODSkyProvider.IsAvailable)
            {
                cmdBuf.SetGlobalVector(_idGlobalShadowL1, -TODSkyProvider.Instance.LightObject.transform.forward);
            }

            Mesh fsMesh = __instance.mesh;

            // Pass 1: Checkerboard min/max depth downscale (/O3)
            if (resState == DistantShadow.ResolutionState.QUARTER || resState == DistantShadow.ResolutionState.HALF)
            {
                cmdBuf.SetRenderTarget(lowResDepth);
                cmdBuf.SetViewport(lowResViewport);
                if (resState == DistantShadow.ResolutionState.QUARTER)
                    cmdBuf.EnableShaderKeyword("QUARTER_DEPTH");
                else
                    cmdBuf.EnableShaderKeyword("HALF_DEPTH");

                cmdBuf.DrawMesh(fsMesh, Matrix4x4.identity, downscaleMat);
            }

            // Pass 2: Compute distant shadow mask (/O3 Pass 0: sky/frustum early-out, fast ortho parallax, CPU-preweighted PCF)
            if (resState == DistantShadow.ResolutionState.FULL)
            {
                cmdBuf.SetRenderTarget(hiResShadowMask);
                cmdBuf.SetViewport(fullResViewport);
                cmdBuf.DisableShaderKeyword("LOWRES_DEPTH");
            }
            else
            {
                cmdBuf.SetRenderTarget(lowResShadowMask);
                cmdBuf.SetViewport(lowResViewport);
                cmdBuf.SetGlobalTexture(_idLowResDepth, lowResDepth);
                cmdBuf.EnableShaderKeyword("LOWRES_DEPTH");
            }

            cmdBuf.SetGlobalBuffer(_idHaltonOffsets, __instance._haltonOffsetsBuffer);
            cmdBuf.SetGlobalInt(_idDsCount, count);
            cmdBuf.SetGlobalFloat(_idDsInvCount, 1f / count);
            cmdBuf.SetGlobalVectorArray(_idDsTaps, _uniformTaps![count]);
            cmdBuf.SetGlobalVectorArray(_idDsGaussTaps, _gaussTaps![count]);
            cmdBuf.DrawMesh(fsMesh, Matrix4x4.identity, samplingMat, 0, 0);

            // Pass 3 & 4: Active-region _BlurMask (now enabled at BOTH Quarter and Half!) + /O3 bug-fixed UpscaleMask
            string blurMaskKw = string.IsNullOrEmpty(__instance.BlurMaskKeyword) ? "ENABLE_BLUR_MASK" : __instance.BlurMaskKeyword;
            bool useBlurMask = __instance.EnableShadowmaskBlur
                && __instance.EnableBlurMask
                && blurMask != null
                && (resState == DistantShadow.ResolutionState.QUARTER || resState == DistantShadow.ResolutionState.HALF);

            if (resState == DistantShadow.ResolutionState.QUARTER || resState == DistantShadow.ResolutionState.HALF)
            {
                cmdBuf.SetGlobalTexture(_idShadowMaskLowRes, lowResShadowMask);
                if (useBlurMask)
                {
                    cmdBuf.SetRenderTarget(blurMask);
                    cmdBuf.SetViewport(fullResViewport);
                    cmdBuf.DrawMesh(fsMesh, Matrix4x4.identity, samplingMat, 0, 1);
                    cmdBuf.SetGlobalTexture(_idBlurMask, blurMask);
                    cmdBuf.EnableShaderKeyword(blurMaskKw);
                }
                else
                {
                    cmdBuf.DisableShaderKeyword(blurMaskKw);
                }

                cmdBuf.SetRenderTarget(hiResShadowMask);
                cmdBuf.SetViewport(fullResViewport);
                if (useBlurMask)
                    cmdBuf.ClearRenderTarget(clearDepth: false, clearColor: true, Color.white);

                cmdBuf.DrawMesh(fsMesh, Matrix4x4.identity, upscaleMat);
            }
            else
            {
                cmdBuf.DisableShaderKeyword(blurMaskKw);
            }

            // Pass 5 & 6: Separable bilateral H+V blur (/O3, rcp eye-depth, direct integer loads, _BlurMask discard)
            if (__instance.EnableShadowmaskBlur)
            {
                string fixGlowKw = string.IsNullOrEmpty(__instance.DistantShadowFixGlow) ? "DISTANT_SHADOW_FIX_GLOW" : __instance.DistantShadowFixGlow;
                if (__instance.FixGlowEffect)
                    cmdBuf.EnableShaderKeyword(fixGlowKw);
                else
                    cmdBuf.DisableShaderKeyword(fixGlowKw);

                cmdBuf.SetRenderTarget(hiResShadowMaskBuf);
                cmdBuf.SetGlobalFloat(_idDsBlurThreshold, __instance.BlurDepthThreshold);
                if (useBlurMask)
                    cmdBuf.ClearRenderTarget(clearDepth: false, clearColor: true, Color.white);

                if (__instance._mpb0 == null)
                    __instance._mpb0 = new MaterialPropertyBlock();
                __instance._mpb0.Clear();
                __instance._mpb0.SetTexture(_idMainTex, hiResShadowMask);
                cmdBuf.DrawMesh(fsMesh, Matrix4x4.identity, blurMat, 0, 0, __instance._mpb0);

                cmdBuf.SetRenderTarget(hiResShadowMask);
                if (useBlurMask)
                    cmdBuf.ClearRenderTarget(clearDepth: false, clearColor: true, Color.white);

                if (__instance._mpb1 == null)
                    __instance._mpb1 = new MaterialPropertyBlock();
                __instance._mpb1.Clear();
                __instance._mpb1.SetTexture(_idMainTex, hiResShadowMaskBuf);
                cmdBuf.DrawMesh(fsMesh, Matrix4x4.identity, blurMat, 0, 1, __instance._mpb1);

                cmdBuf.DisableShaderKeyword(fixGlowKw);
            }

            if (useBlurMask)
                cmdBuf.DisableShaderKeyword(blurMaskKw);

            if (__instance.PreComputeMask)
                cmdBuf.SetGlobalTexture(_idPreComputedGlobalShadow, hiResShadowMask);

            SaveRecording(
                __instance, cmdBuf, targetIdx, targetIdxOld, GlobalShadowProj, TextureParams,
                lowResViewport, fullResViewport, resState, lowResDepth, lowResShadowMask,
                blurMask, hiResShadowMask, hiResShadowMaskBuf);

            return false;
        }
        catch (Exception ex)
        {
            if (!_pipelineWarned)
            {
                _pipelineWarned = true;
                _log?.LogWarning($"[DistantShadowQualityOpt] Optimized recording fell back to vanilla: {ex.Message}");
            }

            try
            {
                cmdBuf.Clear();
                EmitKeywordDisables(cmdBuf, resState);
            }
            catch
            {
            }

            Recordings.Remove(cmdBuf);
            return true;
        }
    }

    private static void SaveRecording(
        DistantShadow owner,
        CommandBuffer cmdBuf,
        int targetIdx,
        int targetIdxOld,
        Vector4 globalShadowProj,
        Vector4 textureParams,
        Rect lowResViewport,
        Rect fullResViewport,
        DistantShadow.ResolutionState resState,
        RenderTexture lowResDepth,
        RenderTexture lowResShadowMask,
        RenderTexture? blurMask,
        RenderTexture hiResShadowMask,
        RenderTexture hiResShadowMaskBuf)
    {
        if (!Recordings.TryGetValue(cmdBuf, out MaskRecording? rec))
            Recordings[cmdBuf] = rec = new MaskRecording();

        rec.Owner = owner;
        rec.Current = targetIdx;
        rec.Previous = targetIdxOld;
        rec.Projection = globalShadowProj;
        rec.Parameters = textureParams;
        rec.LowViewport = lowResViewport;
        rec.FullViewport = fullResViewport;
        rec.Resolution = resState;
        rec.Depth = lowResDepth;
        rec.Mask = lowResShadowMask;
        rec.Blur = blurMask;
        rec.HighMask = hiResShadowMask;
        rec.HighBuffer = hiResShadowMaskBuf;
    }

    private static bool IsMaskBuffer(DistantShadow? owner, CommandBuffer? cb)
    {
        return owner != null
            && owner.MasterCamera != null
            && cb != null
            && (ReferenceEquals(owner._computeMaskCmdBuf, cb) || ReferenceEquals(owner._computeMaskOpticCmdBuf, cb));
    }

    private static void ReRecordNativeCommandBuffers()
    {
        if (Recordings.Count == 0 || _setupMaskMethod == null)
            return;

        // Snapshot and clear Recordings before invoking SetupComputeShadowMaskCommandBuffer:
        // SetupComputeMaskPrefix removes non-custom buffers from Recordings mid-invoke,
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
