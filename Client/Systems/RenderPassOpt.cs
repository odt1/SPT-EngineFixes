using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using EFT.BlitDebug;
using EFT.EnvironmentEffect;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using MonoMod.Cil;
using Prism.Utils;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;
using UnityEngine.SceneManagement;
using CameraNightVision = BSG.CameraEffects.NightVision;
using LegacyDepthOfField = UnityStandardAssets.ImageEffects.DepthOfField;

namespace EngineFixes.Systems;

/// <summary>
/// Global, lossless, FIKA-safe render-pass optimizations (dormant on FIKA Headless):
///   C3. DistortCameraFX: skip empty-particle / forceRenderingOff DistortRenderers, detach empty
///       "Render Distort Values" CB, and skip no-op identity blits when _doNotRender is true.
///   C4. StaticDeferredDecalRenderer: keep BeginCB/EndCB attached without per-frame remove/rebuild,
///       cull decal buckets per camera with pure-managed 6-plane AABB frustum tests, and preserve
///       MipStreaming TextureQuadTree updates.
///   C5. PrismEffects lazy temporary RT allocation (-84..100 MB VRAM, eliminates dead TempDofDest/DofTex);
///       lossless OnRenderImage identity-blit bypasses (PostProcessLayer, dry RainScreenDrops,
///       dry/no-glasses ScreenWater, and SSAAPropagatorOpaque disable when !DOWNSCALE while keeping
///       SSAAPropagator.enabled intact for FTFX); DistantShadow unscoped optic CB guard + keyword dirty
///       tracking; lazy detach of 16 zero-byte CommandBuffers across PostProcessLayer, SSAAImpl,
///       ThermalVision, NightVision, DistantShadow, and WaterRendererv2; and FTFX-transpiler-safe
///       UltimateBloom helper caching.
/// </summary>
internal static class RenderPassOpt
{
    private const float DecalBoundsPadding = 0.25f;

    private struct Frustum6
    {
        public float Nx0, Ny0, Nz0, D0, Ax0, Ay0, Az0;
        public float Nx1, Ny1, Nz1, D1, Ax1, Ay1, Az1;
        public float Nx2, Ny2, Nz2, D2, Ax2, Ay2, Az2;
        public float Nx3, Ny3, Nz3, D3, Ax3, Ay3, Az3;
        public float Nx4, Ny4, Nz4, D4, Ax4, Ay4, Az4;
        public float Nx5, Ny5, Nz5, D5, Ax5, Ay5, Az5;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Frustum6 FromPlanes(Plane[] planes)
        {
            Frustum6 f = default;
            Vector3 n = planes[0].normal;
            f.Nx0 = n.x; f.Ny0 = n.y; f.Nz0 = n.z; f.D0 = planes[0].distance;
            f.Ax0 = Math.Abs(n.x); f.Ay0 = Math.Abs(n.y); f.Az0 = Math.Abs(n.z);

            n = planes[1].normal;
            f.Nx1 = n.x; f.Ny1 = n.y; f.Nz1 = n.z; f.D1 = planes[1].distance;
            f.Ax1 = Math.Abs(n.x); f.Ay1 = Math.Abs(n.y); f.Az1 = Math.Abs(n.z);

            n = planes[2].normal;
            f.Nx2 = n.x; f.Ny2 = n.y; f.Nz2 = n.z; f.D2 = planes[2].distance;
            f.Ax2 = Math.Abs(n.x); f.Ay2 = Math.Abs(n.y); f.Az2 = Math.Abs(n.z);

            n = planes[3].normal;
            f.Nx3 = n.x; f.Ny3 = n.y; f.Nz3 = n.z; f.D3 = planes[3].distance;
            f.Ax3 = Math.Abs(n.x); f.Ay3 = Math.Abs(n.y); f.Az3 = Math.Abs(n.z);

            n = planes[4].normal;
            f.Nx4 = n.x; f.Ny4 = n.y; f.Nz4 = n.z; f.D4 = planes[4].distance;
            f.Ax4 = Math.Abs(n.x); f.Ay4 = Math.Abs(n.y); f.Az4 = Math.Abs(n.z);

            n = planes[5].normal;
            f.Nx5 = n.x; f.Ny5 = n.y; f.Nz5 = n.z; f.D5 = planes[5].distance;
            f.Ax5 = Math.Abs(n.x); f.Ay5 = Math.Abs(n.y); f.Az5 = Math.Abs(n.z);
            return f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool IntersectsAabb(float cx, float cy, float cz, float ex, float ey, float ez)
        {
            if (Nx0 * cx + Ny0 * cy + Nz0 * cz + D0 + (Ax0 * ex + Ay0 * ey + Az0 * ez) < 0f) return false;
            if (Nx1 * cx + Ny1 * cy + Nz1 * cz + D1 + (Ax1 * ex + Ay1 * ey + Az1 * ez) < 0f) return false;
            if (Nx2 * cx + Ny2 * cy + Nz2 * cz + D2 + (Ax2 * ex + Ay2 * ey + Az2 * ez) < 0f) return false;
            if (Nx3 * cx + Ny3 * cy + Nz3 * cz + D3 + (Ax3 * ex + Ay3 * ey + Az3 * ez) < 0f) return false;
            if (Nx4 * cx + Ny4 * cy + Nz4 * cz + D4 + (Ax4 * ex + Ay4 * ey + Az4 * ez) < 0f) return false;
            if (Nx5 * cx + Ny5 * cy + Nz5 * cz + D5 + (Ax5 * ex + Ay5 * ey + Az5 * ez) < 0f) return false;
            return true;
        }
    }

    // C3 state
    private sealed class DistortRendererMeta
    {
        public bool HasParticleSystem;
        public ParticleSystem? ParticleSystem;
    }

    private sealed class DistortFxState
    {
        public bool CbDetached;
    }

    // C4 state
    private sealed class DecalCamCache
    {
        public readonly WeakReference<Camera> CamRef;
        public int LastGen = -1;
        public int LastInstanceCount = -1;
        public int LastVisibleCount = -1;
        public bool Attached = true;
        public bool EndCbRecorded;
        public byte[] LastVisMask = Array.Empty<byte>();
        public byte[] CurVisMask = Array.Empty<byte>();

        public DecalCamCache(Camera cam)
        {
            CamRef = new WeakReference<Camera>(cam);
        }
    }

    private sealed class DecalRendererState
    {
        public int Generation;
        public int LastMaterialGen = -1;
        public readonly Dictionary<int, DecalCamCache> CamCaches = new(4);
    }

    // C5 DistantShadow state
    private sealed class DistantShadowState
    {
        public bool KeywordsValid;
        public int LastKwMask;
        public bool AfterShadowDetached;
        public bool RenderObjectsDetached;
        public int SavedFrame = -1;
        public int OpticSkippedFrame = -1;
        public int OpticRecordedFrame = -1;
        public int LastTargetIdx;
        public int LastTargetIdxOld;
        public Vector4 LastGlobalShadowProj;
        public Vector4 LastTextureParams;
    }

    // C5 Empty CB states
    private sealed class PostProcessCbState
    {
        public bool ReflDetached;
        public bool LightDetached;
    }

    private sealed class SsaaImplCbState
    {
        public bool CbsDetached;
    }

    private sealed class ThermalCbState
    {
        public bool CbsDetached;
    }

    private sealed class NightVisionCbState
    {
        public bool CbDetached;
    }

    // C5 UltimateBloom helper cache state
    private sealed class BloomCacheState
    {
        public bool MaterialsReady;
        public UltimateBloom.FlareType LastFlareType;
        public bool LastUseFlareDirt;
        public bool LastUseBokehFlare;
        public bool ResDataReady;
        public float LastSamplingMinHeight;
        public int LastResSamplingLen;
        public float[]? LastResSamplingArr;
    }

    internal static long DistortEmptyPassesSkipped;
    internal static long DecalRebuildsSkipped;
    internal static long PrismLazyPassesRun;
    internal static long IdentityBlitsSkipped;
    internal static long DistantShadowOpticSkips;
    internal static long DistantShadowKeywordSkips;
    internal static long BloomHelperSkips;
    internal static long WetRenderPassesSkipped;

    private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr>? CachedPtrRef = BindCachedPtr();
    private static readonly AccessTools.FieldRef<CommandBuffer, IntPtr>? CmdBufPtrRef = BindCmdBufPtr();
    private static readonly Plane[] ScratchPlanes = new Plane[6];

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _preCullSubscribed;
    private static bool _sceneLoadedSubscribed;
    private static bool _dofManipulatorMatched;

    private static readonly Guid ExpectedAssemblyCSharpMvid = new("cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7");
    private static readonly Guid ExpectedFirstpassMvid = new("79ed6e2f-9190-49a0-a4ee-138078f70dc9");
    private static readonly Guid ExpectedPostProcessMvid = new("bb1716ca-81b5-4288-9a04-95ef431a6ddf");

    private static AccessTools.FieldRef<LegacyDepthOfField, SSAAPropagator?>? _dofPropagatorRef;
    private static AccessTools.FieldRef<LegacyDepthOfField, float>? _dofFocusRef;

    // Non-publicized Unity.Postprocessing.Runtime.dll field refs
    private static AccessTools.FieldRef<PostProcessLayer, Camera?>? _ppCameraRef;
    private static AccessTools.FieldRef<PostProcessLayer, SSAAPropagator?>? _ppPropagatorRef;
    private static AccessTools.FieldRef<PostProcessLayer, CommandBuffer?>? _ppBeforeReflRef;
    private static AccessTools.FieldRef<PostProcessLayer, CommandBuffer?>? _ppBeforeLightRef;
    private static AccessTools.FieldRef<PostProcessLayer, bool>? _ppIsBufferSetRef;

    private static AccessTools.FieldRef<SSAAImpl, Camera?>? _ssaaCameraRef;
    private static AccessTools.FieldRef<SSAAImpl, SSAAPropagator?>? _ssaaPropagatorRef;
    private static AccessTools.FieldRef<SSAAImpl, CommandBuffer?>? _ssaaAfterOpaqueRef;
    private static AccessTools.FieldRef<SSAAImpl, CommandBuffer?>? _ssaaAfterAlphaRef;

    private static AccessTools.FieldRef<SSAAPropagatorOpaque, SSAA?>? _propOpaqueSsaaRef;

    // Shader IDs
    private static int _idDistortValuesTex;
    private static int _idDecalNormals;
    private static int _idDecalId;

    // SSAAPropagator active chain tracking (int instance ID -> frameCount; zero strong refs)
    private static readonly Dictionary<int, int> ActiveSsaaChains = new(4);

    // Per-instance caches (CWTs + weak-ref restore lists so zero Unity objects ever leak)
    private static ConditionalWeakTable<DistortRenderer, DistortRendererMeta> _distortMeta = new();
    private static ConditionalWeakTable<DistortCameraFX, DistortFxState> _distortStates = new();
    private static readonly List<WeakReference<DistortCameraFX>> TrackedDistortFx = new(4);

    private static ConditionalWeakTable<StaticDeferredDecalRenderer, DecalRendererState> _decalStates = new();
    private static readonly List<WeakReference<StaticDeferredDecalRenderer>> TrackedDecalRenderers = new(2);

    private static readonly Dictionary<int, WeakReference<SSAAPropagatorOpaque>> DisabledPropOpaques = new(4);

    private static ConditionalWeakTable<DistantShadow, DistantShadowState> _dsStates = new();
    private static readonly List<WeakReference<DistantShadow>> TrackedDistantShadows = new(2);

    private static ConditionalWeakTable<PostProcessLayer, PostProcessCbState> _ppStates = new();
    private static readonly List<WeakReference<PostProcessLayer>> TrackedPostProcessLayers = new(4);

    private static ConditionalWeakTable<SSAAImpl, SsaaImplCbState> _ssaaStates = new();
    private static readonly List<WeakReference<SSAAImpl>> TrackedSsaaImpls = new(4);

    private static ConditionalWeakTable<ThermalVision, ThermalCbState> _thermalStates = new();
    private static readonly List<WeakReference<ThermalVision>> TrackedThermals = new(4);

    private static ConditionalWeakTable<CameraNightVision, NightVisionCbState> _nvStates = new();
    private static readonly List<WeakReference<CameraNightVision>> TrackedNightVisions = new(4);

    private static readonly List<WeakReference<WetRenderer>> TrackedWetRenderers = new(2);

    private static ConditionalWeakTable<UltimateBloom, BloomCacheState> _bloomStates = new();

    private static AccessTools.FieldRef<UnityEngine.Object, IntPtr>? BindCachedPtr()
    {
        try
        {
            return AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr");
        }
        catch
        {
            return null;
        }
    }

    private static AccessTools.FieldRef<CommandBuffer, IntPtr>? BindCmdBufPtr()
    {
        try
        {
            return AccessTools.FieldRefAccess<CommandBuffer, IntPtr>("m_Ptr");
        }
        catch
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsUnityAlive(UnityEngine.Object? obj)
    {
        if (obj is null)
            return false;
        return CachedPtrRef != null ? CachedPtrRef(obj) != IntPtr.Zero : obj != null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCmdBufAlive(CommandBuffer? cb)
    {
        if (cb is null)
            return false;
        return CmdBufPtrRef != null ? CmdBufPtrRef(cb) != IntPtr.Zero : true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFeatureActive()
    {
        return _initialized
            && !RuntimeGate.IsHeadless
            && RuntimeGate.GateTrimIdleGpuPasses;
    }

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized || RuntimeGate.IsHeadless)
            return;

        _log = log;

        _idDistortValuesTex = Shader.PropertyToID("_DistortValuesTex");
        _idDecalNormals = Shader.PropertyToID("_NormalsCopy");
        _idDecalId = Shader.PropertyToID("decalID");

        BindPostProcessingFieldRefs(log);

        InstallDistortPatches(harmony, log);
        InstallStaticDecalPatches(harmony, log);
        InstallPrismLazyRtPatches(harmony, log);
        InstallIdentityBlitPatches(harmony, log);
        InstallDistantShadowPatches(harmony, log);
        InstallEmptyCbPatches(harmony, log);
        InstallUltimateBloomPatches(harmony, log);

        Camera.onPreCull += OnCameraPreCull;
        _preCullSubscribed = true;
        SceneManager.sceneLoaded += OnSceneLoaded;
        _sceneLoadedSubscribed = true;

        _initialized = true;

        if (Settings.DetailedPatchLogging.Value)
            log.LogInfo("[RenderPassOpt] Initialized Distort, StaticDecal, Prism lazy RT, identity-blit, DistantShadow, empty-CB, and UltimateBloom hooks.");
    }

    public static void Apply()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        if (!RuntimeGate.GateTrimIdleGpuPasses)
        {
            RestoreAllManagedState();
            return;
        }

        // Re-sync tracked SSAAImpl components (Awake/ApplySwitch may have already run while feature was OFF).
        for (int i = TrackedSsaaImpls.Count - 1; i >= 0; i--)
        {
            if (!TrackedSsaaImpls[i].TryGetTarget(out SSAAImpl? impl) || !IsUnityAlive(impl))
            {
                TrackedSsaaImpls.RemoveAt(i);
                continue;
            }

            try
            {
                SyncSsaaImplCbs(impl!);
                SyncPropOpaqueForSsaaImpl(impl!);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[RenderPassOpt] Error syncing SSAAImpl on Apply: {ex.Message}");
            }
        }

        // Re-sync tracked ThermalVision, NightVision, DistantShadow, and DistortCameraFX instances
        // so live OFF -> ON toggling immediately matches cold-start empty-CB state.
        for (int i = TrackedThermals.Count - 1; i >= 0; i--)
        {
            if (!TrackedThermals[i].TryGetTarget(out ThermalVision? tv) || !IsUnityAlive(tv))
            {
                TrackedThermals.RemoveAt(i);
                continue;
            }

            try
            {
                if (!tv!.On || !tv.isActiveAndEnabled)
                {
                    ThermalCbState state = GetOrTrackThermal(tv);
                    DetachThermalBuffersIfNeeded(tv, state);
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[RenderPassOpt] Error syncing ThermalVision on Apply: {ex.Message}");
            }
        }

        for (int i = TrackedNightVisions.Count - 1; i >= 0; i--)
        {
            if (!TrackedNightVisions[i].TryGetTarget(out CameraNightVision? nv) || !IsUnityAlive(nv))
            {
                TrackedNightVisions.RemoveAt(i);
                continue;
            }

            try
            {
                if (!nv!.On || !nv.isActiveAndEnabled)
                {
                    NightVisionCbState state = GetOrTrackNightVision(nv);
                    DetachNightVisionBufferIfNeeded(nv, state);
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[RenderPassOpt] Error syncing NightVision on Apply: {ex.Message}");
            }
        }

        for (int i = TrackedDistantShadows.Count - 1; i >= 0; i--)
        {
            if (!TrackedDistantShadows[i].TryGetTarget(out DistantShadow? ds) || !IsUnityAlive(ds))
            {
                TrackedDistantShadows.RemoveAt(i);
                continue;
            }

            try
            {
                SyncDistantShadowEmptyCbs(ds!);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[RenderPassOpt] Error syncing DistantShadow on Apply: {ex.Message}");
            }
        }

        bool distortEmpty = DistortCameraFX.DistortNBlurRenderers == null
            || DistortCameraFX.DistortNBlurRenderers.Count == 0;
        for (int i = TrackedDistortFx.Count - 1; i >= 0; i--)
        {
            if (!TrackedDistortFx[i].TryGetTarget(out DistortCameraFX? fx) || !IsUnityAlive(fx))
            {
                TrackedDistortFx.RemoveAt(i);
                continue;
            }

            try
            {
                if (distortEmpty
                    && fx!.isActiveAndEnabled
                    && IsUnityAlive(fx._camera)
                    && IsCmdBufAlive(fx._renderersBuffer)
                    && fx._renderersBuffer.sizeInBytes == 0)
                {
                    DistortFxState state = GetOrTrackDistortState(fx);
                    DetachDistortBufferIfNeeded(fx._camera, fx._renderersBuffer, state);
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[RenderPassOpt] Error syncing DistortCameraFX on Apply: {ex.Message}");
            }
        }

        for (int i = TrackedWetRenderers.Count - 1; i >= 0; i--)
        {
            if (!TrackedWetRenderers[i].TryGetTarget(out WetRenderer? wet) || !IsUnityAlive(wet))
            {
                TrackedWetRenderers.RemoveAt(i);
                continue;
            }

            try
            {
                if (ShouldSkipDryWetRenderer(wet!.Intensity, WetRenderer.WetOffMaskUsed))
                    DetachWetBuffers(wet);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[RenderPassOpt] Error syncing WetRenderer on Apply: {ex.Message}");
            }
        }
    }

    public static void OnRaidEnd()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        RestoreAllManagedState();
        ActiveSsaaChains.Clear();
        TrackedWetRenderers.Clear();
        _distortMeta = new ConditionalWeakTable<DistortRenderer, DistortRendererMeta>();
        _bloomStates = new ConditionalWeakTable<UltimateBloom, BloomCacheState>();
    }

    public static void Shutdown()
    {
        _initialized = false;

        if (_preCullSubscribed)
        {
            Camera.onPreCull -= OnCameraPreCull;
            _preCullSubscribed = false;
        }

        if (_sceneLoadedSubscribed)
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            _sceneLoadedSubscribed = false;
        }

        RestoreAllManagedState();
        ActiveSsaaChains.Clear();
        _dofManipulatorMatched = false;
        _dofPropagatorRef = null;
        _dofFocusRef = null;

        TrackedDistortFx.Clear();
        TrackedDecalRenderers.Clear();
        DisabledPropOpaques.Clear();
        TrackedDistantShadows.Clear();
        TrackedPostProcessLayers.Clear();
        TrackedSsaaImpls.Clear();
        TrackedThermals.Clear();
        TrackedNightVisions.Clear();
        TrackedWetRenderers.Clear();

        _distortMeta = new ConditionalWeakTable<DistortRenderer, DistortRendererMeta>();
        _distortStates = new ConditionalWeakTable<DistortCameraFX, DistortFxState>();
        _decalStates = new ConditionalWeakTable<StaticDeferredDecalRenderer, DecalRendererState>();
        _dsStates = new ConditionalWeakTable<DistantShadow, DistantShadowState>();
        _ppStates = new ConditionalWeakTable<PostProcessLayer, PostProcessCbState>();
        _ssaaStates = new ConditionalWeakTable<SSAAImpl, SsaaImplCbState>();
        _thermalStates = new ConditionalWeakTable<ThermalVision, ThermalCbState>();
        _nvStates = new ConditionalWeakTable<CameraNightVision, NightVisionCbState>();
        _bloomStates = new ConditionalWeakTable<UltimateBloom, BloomCacheState>();

        _ppCameraRef = null;
        _ppPropagatorRef = null;
        _ppBeforeReflRef = null;
        _ppBeforeLightRef = null;
        _ppIsBufferSetRef = null;
        _ssaaCameraRef = null;
        _ssaaPropagatorRef = null;
        _ssaaAfterOpaqueRef = null;
        _ssaaAfterAlphaRef = null;
        _propOpaqueSsaaRef = null;
        _log = null;
    }

    private static void BindPostProcessingFieldRefs(ManualLogSource log)
    {
        try
        {
            _ppCameraRef = AccessTools.FieldRefAccess<PostProcessLayer, Camera?>("m_Camera");
            _ppPropagatorRef = AccessTools.FieldRefAccess<PostProcessLayer, SSAAPropagator?>("_ssaaPropagator");
            _ppBeforeReflRef = AccessTools.FieldRefAccess<PostProcessLayer, CommandBuffer?>("m_LegacyCmdBufferBeforeReflections");
            _ppBeforeLightRef = AccessTools.FieldRefAccess<PostProcessLayer, CommandBuffer?>("m_LegacyCmdBufferBeforeLighting");
            _ppIsBufferSetRef = AccessTools.FieldRefAccess<PostProcessLayer, bool>("isBufferSet");
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] PostProcessLayer field binding failed: {ex.Message}");
        }

        try
        {
            _ssaaCameraRef = AccessTools.FieldRefAccess<SSAAImpl, Camera?>("_currentCamera");
            _ssaaPropagatorRef = AccessTools.FieldRefAccess<SSAAImpl, SSAAPropagator?>("_ssaaPropagator");
            _ssaaAfterOpaqueRef = AccessTools.FieldRefAccess<SSAAImpl, CommandBuffer?>("_cmdBufAfterForwardOpaque");
            _ssaaAfterAlphaRef = AccessTools.FieldRefAccess<SSAAImpl, CommandBuffer?>("_cmdBufAfterForwardAlpha");
            _propOpaqueSsaaRef = AccessTools.FieldRefAccess<SSAAPropagatorOpaque, SSAA?>("m_ssaa");
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] SSAA field binding failed: {ex.Message}");
        }
    }

    private static void RestoreAllManagedState()
    {
        RestoreDistortBuffers();
        RestoreDecalRenderers();
        RestoreDisabledPropOpaques();
        RestoreDistantShadowBuffers();
        RestorePostProcessBuffers();
        RestoreSsaaImplBuffers();
        RestoreThermalBuffers();
        RestoreNightVisionBuffers();
    }

    // =========================================================================
    // C3. DistortCameraFX empty-particle culling + CB detach + identity skip
    // =========================================================================

    private static void InstallDistortPatches(Harmony harmony, ManualLogSource log)
    {
        try
        {
            MethodInfo? mDraw = AccessTools.Method(typeof(DistortCameraFX), nameof(DistortCameraFX.DrawRenderers), new[] { typeof(CommandBuffer), typeof(Camera) });
            MethodInfo? mPreCull = AccessTools.Method(typeof(DistortCameraFX), nameof(DistortCameraFX.OnPreCull), Type.EmptyTypes);
            MethodInfo? mOnEnable = AccessTools.Method(typeof(DistortCameraFX), nameof(DistortCameraFX.OnEnable), Type.EmptyTypes);
            MethodInfo? mOnDisable = AccessTools.Method(typeof(DistortCameraFX), nameof(DistortCameraFX.OnDisable), Type.EmptyTypes);
            MethodInfo? mOnRenderImage = AccessTools.Method(typeof(DistortCameraFX), nameof(DistortCameraFX.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) });

            if (mDraw != null)
                harmony.Patch(mDraw, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DistortDrawRenderersPrefix)));
            if (mPreCull != null)
                harmony.Patch(mPreCull, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DistortOnPreCullPostfix)));
            if (mOnEnable != null)
                harmony.Patch(mOnEnable, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DistortOnEnableDisablePostfix)));
            if (mOnDisable != null)
                harmony.Patch(mOnDisable, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DistortOnEnableDisablePostfix)));
            if (mOnRenderImage != null)
                harmony.Patch(mOnRenderImage, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DistortOnRenderImagePrefix)));
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] DistortCameraFX patches skipped: {ex.Message}");
        }
    }

    private static DistortFxState GetOrTrackDistortState(DistortCameraFX fx)
    {
        if (_distortStates.TryGetValue(fx, out DistortFxState? existing))
            return existing;

        var state = new DistortFxState();
        _distortStates.Add(fx, state);
        TrackedDistortFx.Add(new WeakReference<DistortCameraFX>(fx));
        return state;
    }

    private static DistortRendererMeta GetDistortRendererMeta(DistortRenderer dr)
    {
        if (_distortMeta.TryGetValue(dr, out DistortRendererMeta? meta))
            return meta;

        ParticleSystem? ps = dr.Renderer is ParticleSystemRenderer
            ? dr.GetComponent<ParticleSystem>()
            : null;
        meta = new DistortRendererMeta
        {
            HasParticleSystem = IsUnityAlive(ps),
            ParticleSystem = ps,
        };
        _distortMeta.Add(dr, meta);
        return meta;
    }

    private static void DistortOnEnableDisablePostfix(DistortCameraFX __instance)
    {
        if (!IsUnityAlive(__instance))
            return;

        DistortFxState state = GetOrTrackDistortState(__instance);
        state.CbDetached = false;
    }

    private static void DistortOnPreCullPostfix(DistortCameraFX __instance)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance))
            return;

        try
        {
            // When DistortNBlurRenderers.Count == 0, vanilla OnPreCull skips DrawRenderers() altogether;
            // detach the now-empty _renderersBuffer here so it never lingers on the camera.
            if (__instance._doNotRender
                && (DistortCameraFX.DistortNBlurRenderers == null || DistortCameraFX.DistortNBlurRenderers.Count == 0)
                && IsUnityAlive(__instance._camera)
                && IsCmdBufAlive(__instance._renderersBuffer))
            {
                DistortFxState state = GetOrTrackDistortState(__instance);
                DetachDistortBufferIfNeeded(__instance._camera, __instance._renderersBuffer, state);
            }
        }
        catch (Exception ex)
        {
            RestoreDistortBuffers();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "DistortCameraFX.OnPreCull");
        }
    }

    private static bool DistortDrawRenderersPrefix(
        DistortCameraFX __instance,
        CommandBuffer buffer,
        Camera currentCamera,
        ref bool __result)
    {
        if (!IsFeatureActive())
        {
            if (IsUnityAlive(__instance) && _distortStates.TryGetValue(__instance, out DistortFxState? offState) && offState.CbDetached)
            {
                if (IsUnityAlive(currentCamera) && IsCmdBufAlive(buffer))
                    currentCamera.AddCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, buffer);
                offState.CbDetached = false;
            }
            return true;
        }

        if (!IsUnityAlive(__instance) || !IsUnityAlive(currentCamera) || !IsCmdBufAlive(buffer))
            return true;

        try
        {
            List<DistortRenderer>? renderers = DistortCameraFX.DistortNBlurRenderers;
            DistortFxState state = GetOrTrackDistortState(__instance);

            if (renderers == null || renderers.Count == 0)
            {
                DetachDistortBufferIfNeeded(currentCamera, buffer, state);
                __result = false;
                DistortEmptyPassesSkipped++;
                return false;
            }

            bool hasPlanes = false;
            Frustum6 frustum = default;
            bool drewAny = false;
            int count = renderers.Count;

            for (int i = 0; i < count; i++)
            {
                DistortRenderer? dr = renderers[i];
                if (!IsUnityAlive(dr))
                    continue;

                DistortRendererMeta meta = GetDistortRendererMeta(dr!);
                if (meta.HasParticleSystem)
                {
                    ParticleSystem? ps = meta.ParticleSystem;
                    if (!IsUnityAlive(ps) || ps!.particleCount == 0)
                        continue;
                }

                Renderer? r = dr!.Renderer;
                if (!IsUnityAlive(r) || r!.forceRenderingOff)
                    continue;

                Material? mat = dr.MeterialToRender;
                if (!IsUnityAlive(mat))
                    continue;

                if (!hasPlanes)
                {
                    GeometryUtility.CalculateFrustumPlanes(currentCamera, ScratchPlanes);
                    frustum = Frustum6.FromPlanes(ScratchPlanes);
                    hasPlanes = true;
                }

                Bounds bounds = r.bounds;
                Vector3 c = bounds.center;
                Vector3 e = bounds.extents;
                if (!frustum.IntersectsAabb(c.x, c.y, c.z, e.x, e.y, e.z))
                    continue;

                if (!drewAny)
                {
                    if (state.CbDetached)
                    {
                        currentCamera.AddCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, buffer);
                        state.CbDetached = false;
                    }

                    buffer.SetRenderTarget(__instance._distortTexture, BuiltinRenderTextureType.CurrentActive);
                    buffer.ClearRenderTarget(clearDepth: false, clearColor: true, new Color(0.5f, 0.5f, 0f, 0f));
                    drewAny = true;
                }

                buffer.DrawRenderer(r, mat);
            }

            if (drewAny)
            {
                __instance.Material.SetTexture(_idDistortValuesTex, __instance._distortTexture);
                __result = true;
                return false;
            }

            DetachDistortBufferIfNeeded(currentCamera, buffer, state);
            __result = false;
            DistortEmptyPassesSkipped++;
            return false;
        }
        catch (Exception ex)
        {
            RestoreDistortBuffers();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "DistortCameraFX.DrawRenderers");
            return true;
        }
    }

    private static void DetachDistortBufferIfNeeded(Camera cam, CommandBuffer buffer, DistortFxState state)
    {
        if (!state.CbDetached)
        {
            cam.RemoveCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, buffer);
            state.CbDetached = true;
        }
    }

    private static bool DistortOnRenderImagePrefix(
        DistortCameraFX __instance,
        RenderTexture destination,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            if (__instance._doNotRender && TrySkipSsaaPropagatorCopy(__instance._ssaaPropagator, destination))
            {
                IdentityBlitsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "DistortCameraFX.OnRenderImage");
        }

        return true;
    }

    private static void RestoreDistortBuffers()
    {
        for (int i = TrackedDistortFx.Count - 1; i >= 0; i--)
        {
            if (!TrackedDistortFx[i].TryGetTarget(out DistortCameraFX? fx) || !IsUnityAlive(fx))
            {
                TrackedDistortFx.RemoveAt(i);
                continue;
            }

            if (_distortStates.TryGetValue(fx!, out DistortFxState? state) && state.CbDetached)
            {
                state.CbDetached = false;
                if (fx!.isActiveAndEnabled && IsUnityAlive(fx._camera) && IsCmdBufAlive(fx._renderersBuffer))
                {
                    fx._camera.RemoveCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, fx._renderersBuffer);
                    fx._camera.AddCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, fx._renderersBuffer);
                }
            }
        }
    }

    // =========================================================================
    // C4. StaticDeferredDecalRenderer CB rebuild elimination + frustum culling
    // =========================================================================

    private static void InstallStaticDecalPatches(Harmony harmony, ManualLogSource log)
    {
        try
        {
            Type tDecal = typeof(StaticDeferredDecalRenderer);
            MethodInfo? mCamRender = AccessTools.Method(tDecal, nameof(StaticDeferredDecalRenderer.CameraRender), new[] { typeof(Camera) });
            MethodInfo? mUpdateBufs = AccessTools.Method(tDecal, nameof(StaticDeferredDecalRenderer.UpdateInstancesBuffers), Type.EmptyTypes);
            MethodInfo? mReInit = AccessTools.Method(tDecal, nameof(StaticDeferredDecalRenderer.ReInitialize), Type.EmptyTypes);
            MethodInfo? mClearCams = AccessTools.Method(tDecal, nameof(StaticDeferredDecalRenderer.ClearCamerasData), Type.EmptyTypes);
            MethodInfo? mClearDecals = AccessTools.Method(tDecal, nameof(StaticDeferredDecalRenderer.ClearDecals), Type.EmptyTypes);
            MethodInfo? mRemoveDecal = AccessTools.Method(tDecal, nameof(StaticDeferredDecalRenderer.RemoveDecal), new[] { typeof(StaticDeferredDecal), typeof(bool) });
            MethodInfo? mRemoveCamBufs = AccessTools.Method(tDecal, nameof(StaticDeferredDecalRenderer.RemoveCommandBuffersForCamera), new[] { typeof(Camera) });
            MethodInfo? mOnDestroy = AccessTools.Method(tDecal, nameof(StaticDeferredDecalRenderer.OnDestroy), Type.EmptyTypes);

            if (mCamRender == null || mUpdateBufs == null || mClearCams == null)
            {
                log.LogWarning("[RenderPassOpt] StaticDeferredDecalRenderer target methods missing; skipped.");
                return;
            }

            harmony.Patch(mCamRender, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(StaticDecalCameraRenderPrefix)));

            var bumpMethod = new HarmonyMethod(typeof(RenderPassOpt), nameof(StaticDecalBumpGenerationPostfix));
            var clearMethod = new HarmonyMethod(typeof(RenderPassOpt), nameof(StaticDecalClearCachesPostfix));

            harmony.Patch(mUpdateBufs, postfix: bumpMethod);
            if (mReInit != null) harmony.Patch(mReInit, postfix: clearMethod);
            harmony.Patch(mClearCams, postfix: clearMethod);
            if (mClearDecals != null) harmony.Patch(mClearDecals, postfix: bumpMethod);
            if (mRemoveDecal != null) harmony.Patch(mRemoveDecal, postfix: bumpMethod);
            if (mRemoveCamBufs != null)
                harmony.Patch(mRemoveCamBufs, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(StaticDecalRemoveCamBuffersPostfix)));
            if (mOnDestroy != null) harmony.Patch(mOnDestroy, postfix: clearMethod);
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] StaticDeferredDecalRenderer patches skipped: {ex.Message}");
        }
    }

    private static DecalRendererState GetOrTrackDecalState(StaticDeferredDecalRenderer renderer)
    {
        if (_decalStates.TryGetValue(renderer, out DecalRendererState? state))
            return state;

        state = new DecalRendererState();
        _decalStates.Add(renderer, state);
        TrackedDecalRenderers.Add(new WeakReference<StaticDeferredDecalRenderer>(renderer));
        return state;
    }

    private static void StaticDecalBumpGenerationPostfix(StaticDeferredDecalRenderer __instance)
    {
        if (!ReferenceEquals(__instance, null) && _decalStates.TryGetValue(__instance, out DecalRendererState? state))
        {
            state.Generation++;
        }
    }

    private static void StaticDecalClearCachesPostfix(StaticDeferredDecalRenderer __instance)
    {
        if (!ReferenceEquals(__instance, null) && _decalStates.TryGetValue(__instance, out DecalRendererState? state))
        {
            state.Generation++;
            state.CamCaches.Clear();
        }
    }

    private static void StaticDecalRemoveCamBuffersPostfix(StaticDeferredDecalRenderer __instance, Camera cam)
    {
        if (ReferenceEquals(__instance, null) || ReferenceEquals(cam, null))
            return;

        if (_decalStates.TryGetValue(__instance, out DecalRendererState? state)
            && state.CamCaches.TryGetValue(cam.GetInstanceID(), out DecalCamCache? camCache))
        {
            camCache.Attached = false;
            camCache.LastGen = -1;
            camCache.EndCbRecorded = false;
            camCache.LastVisibleCount = 0;
        }
    }

    private static bool StaticDecalCameraRenderPrefix(
        StaticDeferredDecalRenderer __instance,
        Camera currentCamera,
        bool __runOriginal)
    {
        if (!__runOriginal)
            return false;

        if (!IsFeatureActive())
            return true;

        if (!IsUnityAlive(__instance) || !IsUnityAlive(currentCamera))
            return true;

        try
        {
            if (__instance._instances == null || __instance._instances.Count == 0
                || EFTHardSettings.Instance == null
                || !EFTHardSettings.Instance.STATIC_DEFERRED_DECALS_ENABLED)
            {
                if (_decalStates.TryGetValue(__instance, out DecalRendererState? emptyState)
                    && emptyState.CamCaches.TryGetValue(currentCamera.GetInstanceID(), out DecalCamCache? emptyCamCache)
                    && emptyCamCache.Attached)
                {
                    if (__instance._cameras != null
                        && __instance._cameras.TryGetValue(currentCamera, out StaticDeferredDecalRenderer.CameraDecalsCommandBuffers? emptyCbs)
                        && emptyCbs != null)
                    {
                        if (IsCmdBufAlive(emptyCbs.BeginCB))
                        {
                            emptyCbs.BeginCB.Clear();
                            currentCamera.RemoveCommandBuffer(CameraEvent.BeforeReflections, emptyCbs.BeginCB);
                        }
                        if (IsCmdBufAlive(emptyCbs.EndCB))
                        {
                            emptyCbs.EndCB.Clear();
                            currentCamera.RemoveCommandBuffer(CameraEvent.BeforeReflections, emptyCbs.EndCB);
                        }
                    }

                    emptyCamCache.Attached = false;
                    emptyCamCache.LastGen = -1;
                    emptyCamCache.EndCbRecorded = false;
                    emptyCamCache.LastVisibleCount = 0;
                }

                return false;
            }

            bool isOptic = currentCamera.CompareTag("OpticCamera");
            if (!isOptic && !currentCamera.CompareTag("MainCamera") && Application.isPlaying)
                return false;

            bool useQuadTree = Application.isPlaying
                ? __instance.UseQuadTreeRenderInPlayMode
                : __instance.UseQuadTreeRenderInEditor;
            if (useQuadTree)
                return true;

            DecalRendererState state = GetOrTrackDecalState(__instance);

            if (!__instance._cameras.TryGetValue(currentCamera, out StaticDeferredDecalRenderer.CameraDecalsCommandBuffers? cbs)
                || cbs == null || !IsCmdBufAlive(cbs.BeginCB) || !IsCmdBufAlive(cbs.EndCB))
            {
                if (cbs != null)
                {
                    __instance.RemoveCommandBuffersForCamera(currentCamera);
                    __instance._cameras.Remove(currentCamera);
                }
                __instance.AddCommandBufferOnCamera(currentCamera);
                cbs = __instance._cameras[currentCamera];
                state.CamCaches.Remove(currentCamera.GetInstanceID());
            }

            int camId = currentCamera.GetInstanceID();
            if (!state.CamCaches.TryGetValue(camId, out DecalCamCache? camCache)
                || !camCache.CamRef.TryGetTarget(out Camera? cachedCam)
                || !ReferenceEquals(cachedCam, currentCamera))
            {
                camCache = new DecalCamCache(currentCamera);
                state.CamCaches[camId] = camCache;
            }

            bool useTexQuadTree = Application.isPlaying
                ? __instance.UseTexturesQuadTreeInPlayMode
                : __instance.UseTexturesQuadTreeInEditor;

            StaticDeferredDecalQuadTree.ThreadSkipJob = true;
            StaticDeferredDecalQuadTree.ThreadSleepTime = __instance.TreeThreadSleepTime;
            TextureQuadTree.ThreadSkipJob = !useTexQuadTree;
            TextureQuadTree.ThreadSleepTime = __instance.TreeThreadSleepTime;

            Frustum6 frustum;
            if (useTexQuadTree && __instance._texturesQuadTrees != null)
            {
                __instance.CameraFrustum.Update(currentCamera);
                float hScale = (float)currentCamera.pixelWidth * currentCamera.nearClipPlane;
                float vScale = (float)currentCamera.pixelHeight * currentCamera.nearClipPlane;
                if (hScale > __instance.CameraMaxHScale) __instance.CameraMaxHScale = hScale;
                if (vScale > __instance.CameraMaxVScale) __instance.CameraMaxVScale = vScale;

                List<TextureQuadTree>? texList = __instance._texturesQuadTreesList;
                if (texList != null && texList.Count > 0)
                {
                    int texCount = texList.Count;
                    int updates = __instance.UpdateTexturesPerFrame;
                    for (int k = 0; k < updates; k++)
                    {
                        __instance._lastUpdatedTexture = (__instance._lastUpdatedTexture + 1) % texCount;
                        TextureQuadTree qt = texList[__instance._lastUpdatedTexture];
                        qt.SetThreadParams(currentCamera, __instance.CameraFrustum, __instance.CameraMaxHScale, __instance.CameraMaxVScale);
                        qt.UpdateTextureRequestedMipMapLevel();
                    }
                }

                frustum = Frustum6.FromPlanes(__instance.CameraFrustum._planes);
            }
            else
            {
                GeometryUtility.CalculateFrustumPlanes(currentCamera, ScratchPlanes);
                frustum = Frustum6.FromPlanes(ScratchPlanes);
            }

            IList<StaticDeferredDecalDrawInstance> values = __instance._instances.Values;
            int instCount = values.Count;

            if (state.LastMaterialGen != state.Generation)
            {
                for (int j = 0; j < instCount; j++)
                {
                    StaticDeferredDecalDrawInstance inst = values[j];
                    if (inst != null && IsUnityAlive(inst.Material))
                        inst.Material.SetInt(_idDecalId, inst.StartIndex);
                }
                state.LastMaterialGen = state.Generation;
            }

            if (camCache.CurVisMask.Length < instCount)
            {
                int newLen = Math.Max(32, instCount);
                camCache.CurVisMask = new byte[newLen];
                camCache.LastVisMask = new byte[newLen];
                camCache.LastGen = -1;
            }

            byte[] curMask = camCache.CurVisMask;
            int visibleCount = 0;
            for (int j = 0; j < instCount; j++)
            {
                StaticDeferredDecalDrawInstance inst = values[j];
                if (inst == null || !IsUnityAlive(inst.Material) || inst.ArgsBuffer == null)
                {
                    curMask[j] = 0;
                    continue;
                }

                Bounds b = inst.Bounds;
                Vector3 ext = b.extents;
                bool visible;
                if (ext.x <= 0f && ext.y <= 0f && ext.z <= 0f)
                {
                    // Guard against degenerate/uninitialized bounds: never falsely cull.
                    visible = true;
                }
                else
                {
                    Vector3 c = b.center;
                    visible = frustum.IntersectsAabb(
                        c.x, c.y, c.z,
                        ext.x + DecalBoundsPadding,
                        ext.y + DecalBoundsPadding,
                        ext.z + DecalBoundsPadding);
                }

                curMask[j] = visible ? (byte)1 : (byte)0;
                if (visible)
                    visibleCount++;
            }

            if (camCache.LastGen == state.Generation
                && camCache.LastInstanceCount == instCount
                && camCache.LastVisibleCount == visibleCount
                && ByteMasksEqual(camCache.LastVisMask, curMask, instCount))
            {
                DecalRebuildsSkipped++;
                return false;
            }

            // Visibility set or instance generation changed: swap masks and rebuild CBs in place.
            camCache.CurVisMask = camCache.LastVisMask;
            camCache.LastVisMask = curMask;
            camCache.LastGen = state.Generation;
            camCache.LastInstanceCount = instCount;
            camCache.LastVisibleCount = visibleCount;

            if (visibleCount == 0)
            {
                cbs.BeginCB.Clear();
                cbs.EndCB.Clear();
                if (camCache.Attached)
                {
                    currentCamera.RemoveCommandBuffer(CameraEvent.BeforeReflections, cbs.BeginCB);
                    currentCamera.RemoveCommandBuffer(CameraEvent.BeforeReflections, cbs.EndCB);
                    camCache.Attached = false;
                }
                camCache.EndCbRecorded = false;
                return false;
            }

            Mesh mesh = __instance.GetMesh();
            cbs.BeginCB.Clear();
            cbs.BeginCB.GetTemporaryRT(_idDecalNormals, -1, -1);
            cbs.BeginCB.Blit(BuiltinRenderTextureType.GBuffer2, _idDecalNormals);
            cbs.BeginCB.SetRenderTarget(__instance._mrt, BuiltinRenderTextureType.CameraTarget);

            for (int j = 0; j < instCount; j++)
            {
                if (curMask[j] == 0)
                    continue;

                StaticDeferredDecalDrawInstance inst = values[j];
                cbs.BeginCB.DrawMeshInstancedIndirect(mesh, 0, inst.Material, -1, inst.ArgsBuffer);
            }

            if (!camCache.EndCbRecorded)
            {
                cbs.EndCB.Clear();
                cbs.EndCB.ReleaseTemporaryRT(_idDecalNormals);
                camCache.EndCbRecorded = true;
            }

            if (!camCache.Attached)
            {
                currentCamera.AddCommandBuffer(CameraEvent.BeforeReflections, cbs.BeginCB);
                currentCamera.AddCommandBuffer(CameraEvent.BeforeReflections, cbs.EndCB);
                camCache.Attached = true;
            }

            return false;
        }
        catch (Exception ex)
        {
            RestoreDecalRenderers();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "StaticDeferredDecalRenderer.CameraRender");
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ByteMasksEqual(byte[] a, byte[] b, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }

    private static void RestoreDecalRenderers()
    {
        for (int i = TrackedDecalRenderers.Count - 1; i >= 0; i--)
        {
            if (!TrackedDecalRenderers[i].TryGetTarget(out StaticDeferredDecalRenderer? renderer) || !IsUnityAlive(renderer))
            {
                TrackedDecalRenderers.RemoveAt(i);
                continue;
            }

            if (!_decalStates.TryGetValue(renderer!, out DecalRendererState? state))
                continue;

            foreach (KeyValuePair<int, DecalCamCache> pair in state.CamCaches)
            {
                DecalCamCache cc = pair.Value;
                if (!cc.Attached && cc.CamRef.TryGetTarget(out Camera? cam) && IsUnityAlive(cam))
                {
                    if (renderer!._cameras != null
                        && renderer._cameras.TryGetValue(cam!, out StaticDeferredDecalRenderer.CameraDecalsCommandBuffers? cbs)
                        && cbs != null)
                    {
                        if (IsCmdBufAlive(cbs.BeginCB))
                            cam!.AddCommandBuffer(CameraEvent.BeforeReflections, cbs.BeginCB);
                        if (IsCmdBufAlive(cbs.EndCB))
                            cam!.AddCommandBuffer(CameraEvent.BeforeReflections, cbs.EndCB);
                    }
                    cc.Attached = true;
                }
            }

            state.CamCaches.Clear();
            state.LastMaterialGen = -1;
        }
    }

    // =========================================================================
    // C5.1. PrismEffects.OnRenderImageInternal lazy temporary RT allocation
    // =========================================================================

    private static void InstallPrismLazyRtPatches(Harmony harmony, ManualLogSource log)
    {
        try
        {
            MethodInfo? mInternal = AccessTools.Method(
                typeof(PrismEffects),
                nameof(PrismEffects.OnRenderImageInternal),
                new[] { typeof(RenderTexture), typeof(RenderTexture) });

            if (mInternal == null)
            {
                log.LogWarning("[RenderPassOpt] PrismEffects.OnRenderImageInternal not found; skipped.");
                return;
            }

            harmony.Patch(mInternal, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(PrismOnRenderImageInternalPrefix)));
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] PrismEffects lazy RT patch skipped: {ex.Message}");
        }
    }

    private static bool PrismOnRenderImageInternalPrefix(
        PrismEffects __instance,
        RenderTexture source,
        RenderTexture destination,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance) || __instance.useBloom)
            return true;

        RenderTexture? aoRt = null;
        RenderTexture? tempDest = null;
        RenderTexture? raysTex = null;
        RenderTexture? medianRt = null;

        try
        {
            if (__instance.shouldSkipNextFrame)
            {
                Graphics.CopyTexture(source, destination);
                __instance.shouldSkipNextFrame = false;
                return false;
            }

            if (!__instance.CreateMaterials())
            {
                Graphics.CopyTexture(source, destination);
                return false;
            }

            EnvironmentManager? envMgr = EnvironmentManager.Instance;
            if (envMgr != null)
            {
                __instance.exposureSpeed = envMgr.PrismExposureSpeed;
                __instance.exposureMiddleGrey = envMgr.PrismExposureOffset;
            }

            __instance.UpdateShaderValues();

            if (__instance.threeDLookupTex == null && __instance.useLut)
                __instance.SetIdentityLut();
            if (__instance.secondaryThreeDLookupTex == null && __instance.useSecondLut)
                __instance.SetIdentityLut(secondary: true);

            RenderTextureFormat hdrFmt = __instance.m_Camera.allowHDR
                ? RuntimeUtilities.defaultHDRRenderTextureFormat
                : RenderTextureFormat.ARGB32;

            if (__instance.isParentPrism)
            {
                if (!__instance.renderTexture_0
                    || __instance.renderTexture_0.width != source.width
                    || __instance.renderTexture_0.height != source.height)
                {
                    __instance.renderTexture_0 = new RenderTexture(
                        source.width,
                        source.height,
                        16,
                        RenderTextureFormat.RHalf,
                        RenderTextureReadWrite.Linear)
                    {
                        name = "PrismEffects DepthTex",
                    };
                }

                Graphics.SetRenderTarget(__instance.renderTexture_0);
                GL.Clear(clearDepth: true, clearColor: true, Color.white);
                DebugGraphics.Blit(source, __instance.renderTexture_0, __instance.m_Material3, 5);
                Shader.SetGlobalTexture(PrismEffects.int_67, __instance.renderTexture_0);
                if (__instance.debugDofPass)
                {
                    DebugGraphics.Blit(__instance.renderTexture_0, destination, __instance.m_Material3, 6);
                    return false;
                }
            }

            if (__instance.useAmbientObscurance)
            {
                int aoDiv = __instance.aoDownsample ? 2 : 1;
                int aoW = source.width / aoDiv;
                int aoH = source.height / aoDiv;
                RenderTextureFormat aoFmt = __instance.aoTextureFormat;

                aoRt = RenderTexture.GetTemporary(aoW, aoH, 0, aoFmt, RenderTextureReadWrite.Linear);
                aoRt.name = "Prism Effects AO RT";

                __instance.SetAOShaderValues(__instance.m_AOMaterial);
                DebugGraphics.Blit(null, aoRt, __instance.m_AOMaterial, 0);

                if (__instance.aoBlurType == AOBlurType.Fast)
                {
                    for (int i = 0; i < __instance.aoBlurIterations; i++)
                    {
                        __instance.m_AOMaterial.SetVector(PrismEffects.int_77, new Vector4(-1f, 0f, 0f, 0f));
                        RenderTexture? tmp = RenderTexture.GetTemporary(aoW, aoH, 0, aoFmt, RenderTextureReadWrite.Linear);
                        try
                        {
                            tmp.name = "PrismEffects TmpRT3";
                            DebugGraphics.Blit(aoRt, tmp, __instance.m_AOMaterial, (int)__instance.aoBlurType);
                            RenderTexture.ReleaseTemporary(aoRt);
                            aoRt = null;

                            __instance.m_AOMaterial.SetVector(PrismEffects.int_77, new Vector4(0f, 1f, 0f, 0f));
                            aoRt = RenderTexture.GetTemporary(aoW, aoH, 0, aoFmt, RenderTextureReadWrite.Linear);
                            aoRt.name = "PrismEffects AOTex";
                            DebugGraphics.Blit(tmp, aoRt, __instance.m_AOMaterial, (int)__instance.aoBlurType);
                        }
                        finally
                        {
                            if (tmp != null)
                                RenderTexture.ReleaseTemporary(tmp);
                        }
                    }
                }
                else
                {
                    for (int j = 0; j < __instance.aoBlurIterations; j++)
                    {
                        for (int k = 0; k < 2; k++)
                        {
                            __instance.m_AOMaterial.SetVector(PrismEffects.int_77, new Vector4(-1f, 0f, 0f, 0f));
                            RenderTexture? tmp = RenderTexture.GetTemporary(aoW, aoH, 0, aoFmt, RenderTextureReadWrite.Linear);
                            try
                            {
                                tmp.name = "PrismEffects TmpRT3";
                                DebugGraphics.Blit(aoRt, tmp, __instance.m_AOMaterial, (int)(__instance.aoBlurType + k));
                                RenderTexture.ReleaseTemporary(aoRt);
                                aoRt = null;

                                __instance.m_AOMaterial.SetVector(PrismEffects.int_77, new Vector4(0f, 1f, 0f, 0f));
                                aoRt = RenderTexture.GetTemporary(aoW, aoH, 0, aoFmt, RenderTextureReadWrite.Linear);
                                aoRt.name = "PrismEffects AOTex";
                                DebugGraphics.Blit(tmp, aoRt, __instance.m_AOMaterial, (int)(__instance.aoBlurType + k));
                            }
                            finally
                            {
                                if (tmp != null)
                                    RenderTexture.ReleaseTemporary(tmp);
                            }
                        }
                    }
                }

                if (__instance.aoShowDebug)
                {
                    DebugGraphics.Blit(aoRt, destination, __instance.m_AOMaterial, 2);
                    __instance.firstRun = false;
                    PrismLazyPassesRun++;
                    return false;
                }

                __instance.m_Material.SetTexture(PrismEffects.int_78, aoRt);
                if (__instance.isParentPrism)
                {
                    Shader.SetGlobalFloat(PrismEffects.int_29, __instance.aoIntensity);
                    Shader.SetGlobalTexture(PrismEffects.int_78, aoRt);
                }
            }

            bool useMedian = __instance.useMedianDoF;
            if (useMedian)
            {
                medianRt = RenderTexture.GetTemporary(source.width / 2, source.height / 2, 0, hdrFmt);
                medianRt.name = "Prism Effects FullSizeMedian";
                DebugGraphics.Blit(source, medianRt, __instance.m_Material2, 6);
                __instance.m_Material.SetTexture(PrismEffects.int_68, medianRt);
                __instance.m_Material.SetFloat(PrismEffects.int_69, 1f);
            }
            else
            {
                __instance.m_Material.SetTexture(PrismEffects.int_68, source);
                __instance.m_Material.SetFloat(PrismEffects.int_69, 0f);
            }

            if (__instance.debugDofPass && __instance.useDof)
            {
                __instance.SetDofValues(__instance.m_Material2);
                DebugGraphics.Blit(source, destination, __instance.m_Material2, 9);
                __instance.firstRun = false;
                PrismLazyPassesRun++;
                return false;
            }

            if (__instance.useExposure)
            {
                if (__instance.m_MasterEffectExposure != null)
                {
                    Graphics.Blit(__instance.m_MasterEffectExposure.AdaptationTexture, __instance._adaptationTexture);
                    __instance.m_Material.SetTexture(PrismEffects.int_65, __instance._adaptationTexture);
                    __instance.m_Material2.SetTexture(PrismEffects.int_65, __instance._adaptationTexture);
                }
                else
                {
                    // Calls PrismEffects.HandleExposure directly so FTFX PrismExposureIntegration stays intact.
                    __instance.HandleExposure(useMedian ? medianRt! : source, hdrFmt);
                }

                if (__instance.debugViewExposure)
                {
                    DebugGraphics.Blit(source, destination, __instance.m_Material2, 11);
                    __instance.firstRun = false;
                    PrismLazyPassesRun++;
                    return false;
                }
            }

            if (__instance.useRays)
            {
                raysTex = RenderTexture.GetTemporary(source.width / 4, source.height / 4, 0, RenderTextureFormat.ARGB32);
                raysTex.name = "Prism Effects Rays Tex";

                RenderTexture halfDown = RenderTexture.GetTemporary(source.width / 2, source.height / 2, 0, hdrFmt);
                halfDown.name = "PrismEffects HalfRezColorDown";
                halfDown.filterMode = FilterMode.Bilinear;
                try
                {
                    DebugGraphics.Blit(useMedian ? medianRt! : source, halfDown, __instance.m_Material2, 2);
                    DebugGraphics.Blit(halfDown, raysTex, __instance.m_Material2, 2);
                    __instance.HandleGodrays(raysTex);
                    if (__instance.raysShowDebug)
                    {
                        Graphics.Blit(raysTex, destination);
                        __instance.firstRun = false;
                        PrismLazyPassesRun++;
                        return false;
                    }
                }
                finally
                {
                    RenderTexture.ReleaseTemporary(halfDown);
                }
            }

            if (__instance.useSharpen)
            {
                tempDest = RenderTexture.GetTemporary(source.width, source.height, 0, hdrFmt);
                tempDest.name = "Prism Effects TempDest";
                DebugGraphics.Blit(source, tempDest, __instance.m_Material, 0);

                RenderTexture chromDest = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGB32);
                chromDest.name = "PrismEffects ChromDest";
                try
                {
                    DebugGraphics.Blit(tempDest, chromDest, __instance.m_Material2, 0);
                    Graphics.CopyTexture(chromDest, destination);
                }
                finally
                {
                    RenderTexture.ReleaseTemporary(chromDest);
                }
            }
            else if (__instance.forceSecondChromaticPass)
            {
                tempDest = RenderTexture.GetTemporary(source.width, source.height, 0, hdrFmt);
                tempDest.name = "Prism Effects TempDest";
                DebugGraphics.Blit(source, tempDest, __instance.m_Material, 0);

                if (__instance.useChromaticBlur)
                {
                    RenderTexture blur1 = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGB32);
                    RenderTexture blur2 = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGB32);
                    RenderTexture chromDest = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGB32);
                    try
                    {
                        blur1.name = "PrismEffects BlurChrom";
                        blur2.name = "PrismEffects BlurChrom2";
                        chromDest.name = "PrismEffects ChromDest";

                        __instance.m_Material2.SetVector(PrismEffects.int_66, new Vector2(0f, __instance.chromaticBlurWidth));
                        DebugGraphics.Blit(tempDest, blur1, __instance.m_Material2, 12);
                        __instance.m_Material2.SetVector(PrismEffects.int_66, new Vector2(__instance.chromaticBlurWidth, 0f));
                        DebugGraphics.Blit(blur1, blur2, __instance.m_Material2, 12);
                        DebugGraphics.Blit(blur2, chromDest, __instance.m_Material2, 1);
                        Graphics.CopyTexture(chromDest, destination);
                    }
                    finally
                    {
                        RenderTexture.ReleaseTemporary(blur1);
                        RenderTexture.ReleaseTemporary(blur2);
                        RenderTexture.ReleaseTemporary(chromDest);
                    }
                }
                else
                {
                    RenderTexture chromDest = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGB32);
                    chromDest.name = "PrismEffects ChromDest";
                    try
                    {
                        DebugGraphics.Blit(tempDest, chromDest, __instance.m_Material2, 1);
                        Graphics.CopyTexture(chromDest, destination);
                    }
                    finally
                    {
                        RenderTexture.ReleaseTemporary(chromDest);
                    }
                }
            }
            else
            {
                DebugGraphics.Blit(source, destination, __instance.m_Material, 0);
            }

            __instance.firstRun = false;
            PrismLazyPassesRun++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "PrismEffects.OnRenderImageInternal");
            return true;
        }
        finally
        {
            if (raysTex != null) RenderTexture.ReleaseTemporary(raysTex);
            if (tempDest != null) RenderTexture.ReleaseTemporary(tempDest);
            if (medianRt != null) RenderTexture.ReleaseTemporary(medianRt);
            if (aoRt != null) RenderTexture.ReleaseTemporary(aoRt);
        }
    }

    // =========================================================================
    // C5.2. Lossless OnRenderImage identity-blit bypasses + SSAAPropagatorOpaque
    // =========================================================================

    private static void InstallIdentityBlitPatches(Harmony harmony, ManualLogSource log)
    {
        try
        {
            MethodInfo? mFillCb = AccessTools.Method(
                typeof(SSAAPropagator),
                nameof(SSAAPropagator.FillCommandBuffer),
                new[] { typeof(CommandBuffer), typeof(RenderTargetIdentifier), typeof(RenderTargetIdentifier) });
            MethodInfo? mSsaaOnRender = AccessTools.Method(
                typeof(SSAAImpl),
                "OnRenderImage",
                new[] { typeof(RenderTexture), typeof(RenderTexture) });

            if (mFillCb != null && mSsaaOnRender != null)
            {
                harmony.Patch(mFillCb, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(SsaaPropagatorFillCommandBufferPostfix)));
                harmony.Patch(mSsaaOnRender, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(SsaaImplOnRenderImagePostfix)));

                MethodInfo? mPpRender = AccessTools.Method(typeof(PostProcessLayer), "OnRenderImage", new[] { typeof(RenderTexture), typeof(RenderTexture) });
                if (mPpRender != null && _ppPropagatorRef != null)
                    harmony.Patch(mPpRender, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(PostProcessLayerOnRenderImagePrefix)));

                MethodInfo? mRainRender = AccessTools.Method(typeof(RainScreenDrops), nameof(RainScreenDrops.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) });
                if (mRainRender != null)
                    harmony.Patch(mRainRender, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(RainScreenDropsOnRenderImagePrefix)));

                MethodInfo? mScreenWaterRender = AccessTools.Method(typeof(ScreenWater), nameof(ScreenWater.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) });
                if (mScreenWaterRender != null)
                    harmony.Patch(mScreenWaterRender, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(ScreenWaterOnRenderImagePrefix)));

                // Priority.Last + __runOriginal guards ensure full compatibility with FTFX's
                // RCAS sharpen and vintage filter replacements (which run at Priority.First).
                MethodInfo? mSharpenRender = AccessTools.Method(typeof(CC_Sharpen), nameof(CC_Sharpen.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) });
                if (mSharpenRender != null)
                    harmony.Patch(mSharpenRender, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(SharpenOnRenderImagePrefix)) { priority = Priority.Last });

                MethodInfo? mVintageRender = AccessTools.Method(typeof(CC_Vintage), nameof(CC_Vintage.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) });
                if (mVintageRender != null)
                    harmony.Patch(mVintageRender, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(VintageOnRenderImagePrefix)) { priority = Priority.Last });

                // Neutral status-effect copy skips and zero-aperture DoF disc early exit
                // (ported from rootdarkarchon's SPT-FuckTheseFX; validated against pinned EFT 40743 MVIDs).
                if (typeof(DeathFade).Module.ModuleVersionId == ExpectedAssemblyCSharpMvid
                    && typeof(LegacyDepthOfField).Module.ModuleVersionId == ExpectedFirstpassMvid
                    && typeof(SSAAPropagator).Module.ModuleVersionId == ExpectedPostProcessMvid)
                {
                    MethodInfo? mDeath = AccessTools.DeclaredMethod(typeof(DeathFade), nameof(DeathFade.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) });
                    if (mDeath != null)
                        harmony.Patch(mDeath, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DeathFadeOnRenderImagePrefix)));

                    MethodInfo? mBlood = AccessTools.DeclaredMethod(typeof(BloodOnScreen), nameof(BloodOnScreen.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) });
                    if (mBlood != null)
                        harmony.Patch(mBlood, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(BloodOnScreenOnRenderImagePrefix)));

                    MethodInfo? mGray = AccessTools.DeclaredMethod(typeof(PostprocessGrayscale), nameof(PostprocessGrayscale.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) });
                    if (mGray != null)
                        harmony.Patch(mGray, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(GrayscaleOnRenderImagePrefix)));

                    MethodInfo? mInfect = AccessTools.DeclaredMethod(typeof(InfectionEffect), nameof(InfectionEffect.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) });
                    if (mInfect != null)
                        harmony.Patch(mInfect, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(InfectionOnRenderImagePrefix)));

                    _dofPropagatorRef = AccessTools.FieldRefAccess<LegacyDepthOfField, SSAAPropagator?>("_ssaaPropagator");
                    _dofFocusRef = AccessTools.FieldRefAccess<LegacyDepthOfField, float>("focalDistance01");
                    MethodInfo? mDof = AccessTools.DeclaredMethod(typeof(LegacyDepthOfField), "OnRenderImage", new[] { typeof(RenderTexture), typeof(RenderTexture) });
                    if (mDof != null)
                    {
                        _dofManipulatorMatched = false;
                        if (!ManipulatorInstaller.Patch(
                            harmony,
                            mDof,
                            typeof(RenderPassOpt),
                            nameof(DofZeroExitIlManipulator),
                            () => _dofManipulatorMatched))
                        {
                            log.LogWarning("[RenderPassOpt] DepthOfField.OnRenderImage IL contract mismatch; zero-aperture early exit skipped.");
                        }
                    }
                }
                else
                {
                    log.LogWarning("[RenderPassOpt] Neutral screen-effect MVID mismatch; folded FTFX status/DoF skips left native.");
                }
            }
            else
            {
                log.LogWarning("[RenderPassOpt] SSAAPropagator chain hooks missing; identity-blit skips disabled.");
            }

            MethodInfo? mPropOpaqRender = AccessTools.Method(typeof(SSAAPropagatorOpaque), "OnRenderImage", new[] { typeof(RenderTexture), typeof(RenderTexture) });
            MethodInfo? mSsaaSwitch = AccessTools.Method(typeof(SSAA), nameof(SSAA.Switch), new[] { typeof(float) });

            if (mPropOpaqRender != null && _propOpaqueSsaaRef != null)
                harmony.Patch(mPropOpaqRender, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(SsaaPropOpaqueOnRenderImagePrefix)));
            if (mSsaaSwitch != null)
                harmony.Patch(mSsaaSwitch, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(SsaaSwitchPostfix)));
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] Identity-blit patches skipped: {ex.Message}");
        }
    }

    private static void SsaaPropagatorFillCommandBufferPostfix(SSAAPropagator __instance)
    {
        if (IsUnityAlive(__instance))
            ActiveSsaaChains[__instance.GetInstanceID()] = Time.frameCount;
    }

    private static void SsaaImplOnRenderImagePostfix(SSAAImpl __instance)
    {
        if (!IsUnityAlive(__instance) || _ssaaPropagatorRef == null)
            return;

        SSAAPropagator? prop = _ssaaPropagatorRef(__instance);
        if (IsUnityAlive(prop))
            ActiveSsaaChains.Remove(prop!.GetInstanceID());
    }

    private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        ActiveSsaaChains.Clear();
    }

    private static bool TryGetActiveSsaaChain(SSAAPropagator? propagator, out RenderTexture? currentSource)
    {
        currentSource = null;
        if (!IsUnityAlive(propagator) || !propagator!.isActiveAndEnabled)
            return false;

        if (!ActiveSsaaChains.TryGetValue(propagator.GetInstanceID(), out int chainFrame)
            || chainFrame != Time.frameCount)
        {
            return false;
        }

        if (!propagator.GetSourceDestination(out RenderTexture? pSrc, out RenderTexture? pDst))
            return false;

        if (!IsUnityAlive(pSrc) || !IsUnityAlive(pDst) || ReferenceEquals(pSrc, pDst)
            || !pSrc!.IsCreated() || !pDst!.IsCreated())
        {
            return false;
        }

        currentSource = pSrc;
        return true;
    }

    private static bool TrySkipSsaaPropagatorCopy(SSAAPropagator? propagator, RenderTexture? unityDestination)
    {
        if (!TryGetActiveSsaaChain(propagator, out _))
            return false;

        RenderTexture.active = unityDestination;
        return true;
    }

    private static bool DeathFadeOnRenderImagePrefix(
        DeathFade __instance,
        RenderTexture destination,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            if (Math.Abs(__instance._closeEyesValue) < Mathf.Epsilon
                && Math.Abs(__instance._fadeValue) < Mathf.Epsilon
                && TrySkipSsaaPropagatorCopy(__instance._ssaaPropagator, destination))
            {
                IdentityBlitsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "DeathFade.OnRenderImage");
        }

        return true;
    }

    private static bool BloodOnScreenOnRenderImagePrefix(
        BloodOnScreen __instance,
        RenderTexture destination,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            if (Time.time - __instance._lastHitTime > __instance.MaxBloodTime
                && TrySkipSsaaPropagatorCopy(__instance._ssaaPropagator, destination))
            {
                IdentityBlitsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "BloodOnScreen.OnRenderImage");
        }

        return true;
    }

    private static bool GrayscaleOnRenderImagePrefix(
        PostprocessGrayscale __instance,
        RenderTexture destination,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            if (Math.Abs(__instance._effectAmount) < Mathf.Epsilon
                && TrySkipSsaaPropagatorCopy(__instance._ssaaPropagator, destination))
            {
                IdentityBlitsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "PostprocessGrayscale.OnRenderImage");
        }

        return true;
    }

    private static bool InfectionOnRenderImagePrefix(
        InfectionEffect __instance,
        RenderTexture destination,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            float value = Mathf.Clamp01(__instance._effectValue);
            // Match the native unordered comparison, including NaN, and preserve the clamp write when skipping.
            if (value > 0f)
                return true;

            if (TrySkipSsaaPropagatorCopy(__instance._ssaaPropagator, destination))
            {
                __instance._effectValue = value;
                IdentityBlitsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "InfectionEffect.OnRenderImage");
        }

        return true;
    }

    private static bool SharpenOnRenderImagePrefix(
        CC_Sharpen __instance,
        RenderTexture destination,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            // Match vanilla's exact neutral early-out (strength == 0 && !DoDesaturate) and skip
            // the full-resolution BlitOrCopy inside the active SSAAPropagator ping-pong chain.
            if (__instance.strength == 0f
                && !__instance.DoDesaturate
                && TrySkipSsaaPropagatorCopy(__instance._ssaaPropagator, destination))
            {
                IdentityBlitsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "CC_Sharpen.OnRenderImage");
        }

        return true;
    }

    private static bool VintageOnRenderImagePrefix(
        CC_Vintage __instance,
        RenderTexture destination,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            // Only skip once filter has settled to None (lookupTexture == null); let any
            // transition frame run vanilla so m_CurrentFilter and lookupTexture update cleanly.
            if (__instance.filter == CC_Vintage.Filter.None
                && __instance.m_CurrentFilter == CC_Vintage.Filter.None
                && __instance.lookupTexture == null
                && TrySkipSsaaPropagatorCopy(__instance._ssaaPropagator, destination))
            {
                IdentityBlitsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "CC_Vintage.OnRenderImage");
        }

        return true;
    }

    private static void DofZeroExitIlManipulator(ILContext il, ILLabel retLabel)
    {
        MethodInfo? canExit = AccessTools.Method(typeof(RenderPassOpt), nameof(CanExitDof));
        _dofManipulatorMatched = RenderPassIlPatcher.TryPatchDofZeroExit(il, canExit, retLabel);
    }

    internal static bool CanExitDof(LegacyDepthOfField effect, RenderTexture source)
    {
        if (!IsFeatureActive()
            || !IsUnityAlive(effect)
            || !IsUnityAlive(source)
            || _dofPropagatorRef == null
            || _dofFocusRef == null
            || effect.aperture != 0f
            || effect.visualizeFocus
            || effect.nearBlur
            || effect.dofHdrShader == null
            || effect.dofHdrShader.name != "Hidden/Dof/DepthOfFieldHdr"
            || SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
        {
            return false;
        }

        if (!TryGetActiveSsaaChain(_dofPropagatorRef(effect), out RenderTexture? current)
            || !ReferenceEquals(current, source))
        {
            return false;
        }

        RenderTextureFormat format = source.format;
        if (format != RenderTextureFormat.ARGB32
            && format != RenderTextureFormat.ARGBHalf
            && format != RenderTextureFormat.ARGBFloat)
        {
            return false;
        }

        float focus = _dofFocusRef(effect);
        if (float.IsNaN(effect.focalSize) || float.IsInfinity(effect.focalSize)
            || float.IsNaN(focus) || float.IsInfinity(focus))
        {
            return false;
        }

        IdentityBlitsSkipped++;
        return true;
    }

    private static bool PostProcessLayerOnRenderImagePrefix(
        PostProcessLayer __instance,
        RenderTexture dst,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance) || _ppPropagatorRef == null)
            return true;

        try
        {
            if (__instance.finalBlitToCameraTarget)
                return true;

            SSAAPropagator? prop = _ppPropagatorRef(__instance);
            if (TrySkipSsaaPropagatorCopy(prop, dst))
            {
                IdentityBlitsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "PostProcessLayer.OnRenderImage");
        }

        return true;
    }

    private static bool RainScreenDropsOnRenderImagePrefix(
        RainScreenDrops __instance,
        RenderTexture destination,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            bool isNoOp = __instance.DuDvMap == null
                || __instance._zeroIntensityTimer > __instance._lastDropFadeTime
                || __instance._dropsPlacer == null
                || !__instance.DuDvMap.IsCreated();

            if (isNoOp && TrySkipSsaaPropagatorCopy(__instance._ssaaPropagator, destination))
            {
                IdentityBlitsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "RainScreenDrops.OnRenderImage");
        }

        return true;
    }

    private static bool ScreenWaterOnRenderImagePrefix(
        ScreenWater __instance,
        RenderTexture destination,
        bool __runOriginal)
    {
        if (!__runOriginal || !IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            if ((__instance.Intensity < Mathf.Epsilon || !__instance._hasGlases)
                && TrySkipSsaaPropagatorCopy(__instance._ssaaPropagator, destination))
            {
                IdentityBlitsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "ScreenWater.OnRenderImage");
        }

        return true;
    }

    private static bool SsaaPropOpaqueOnRenderImagePrefix(SSAAPropagatorOpaque __instance)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance) || _propOpaqueSsaaRef == null)
            return true;

        try
        {
            // Keep SSAAPropagator.enabled = true (FTFX HasChain invariant!).
            // For SSAAPropagatorOpaque ([ImageEffectOpaque]), disabling the component when DOWNSCALE
            // is inactive lets Unity skip both the callback and the extra opaque RT swap cleanly.
            // Return true on this frame so the current frame's destination RT is still blitted.
            SSAA? ssaa = _propOpaqueSsaaRef(__instance);
            if (IsUnityAlive(ssaa) && ssaa!.GetCurrentSSRatio() <= 1f && !IsUnityAlive(ssaa.GetRT()))
            {
                DisablePropOpaque(__instance);
            }
        }
        catch (Exception ex)
        {
            RestoreDisabledPropOpaques();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "SSAAPropagatorOpaque.OnRenderImage");
        }

        return true;
    }

    private static void SsaaSwitchPostfix(SSAA __instance, float superSamplingRatio)
    {
        if (!IsUnityAlive(__instance))
            return;

        try
        {
            SSAAPropagatorOpaque? propOpaq = __instance.GetComponent<SSAAPropagatorOpaque>();
            if (!IsUnityAlive(propOpaq))
                return;

            // Note: SSAA.Switch runs before SSAAImpl.ApplySwitch applies the new ratio;
            // re-enable immediately if switching to > 1f (DOWNSCALE), else sync on ApplySwitch.
            if (!IsFeatureActive()
                || superSamplingRatio > 1f
                || __instance.GetCurrentSSRatio() > 1f
                || IsUnityAlive(__instance.GetRT()))
            {
                EnablePropOpaqueIfOwned(propOpaq!);
            }
            else
            {
                DisablePropOpaque(propOpaq!);
            }
        }
        catch (Exception ex)
        {
            RestoreDisabledPropOpaques();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "SSAA.Switch");
        }
    }

    private static void SyncPropOpaqueForSsaaImpl(SSAAImpl impl)
    {
        SSAAPropagatorOpaque? propOpaq = impl.GetComponent<SSAAPropagatorOpaque>();
        if (!IsUnityAlive(propOpaq))
            return;

        SSAA? ssaa = (_propOpaqueSsaaRef != null ? _propOpaqueSsaaRef(propOpaq!) : null)
            ?? impl.GetComponent<SSAA>();
        if (IsFeatureActive()
            && (!IsUnityAlive(ssaa) || ssaa!.GetCurrentSSRatio() <= 1f)
            && !IsUnityAlive(impl.GetRT()))
        {
            DisablePropOpaque(propOpaq!);
        }
        else
        {
            EnablePropOpaqueIfOwned(propOpaq!);
        }
    }

    private static void DisablePropOpaque(SSAAPropagatorOpaque comp)
    {
        int id = comp.GetInstanceID();
        if (!comp.enabled)
            return;

        comp.enabled = false;
        DisabledPropOpaques[id] = new WeakReference<SSAAPropagatorOpaque>(comp);
    }

    private static void EnablePropOpaqueIfOwned(SSAAPropagatorOpaque comp)
    {
        int id = comp.GetInstanceID();
        if (DisabledPropOpaques.Remove(id) && !comp.enabled)
        {
            comp.enabled = true;
        }
    }

    private static void RestoreDisabledPropOpaques()
    {
        if (DisabledPropOpaques.Count == 0)
            return;

        foreach (KeyValuePair<int, WeakReference<SSAAPropagatorOpaque>> pair in DisabledPropOpaques)
        {
            if (pair.Value.TryGetTarget(out SSAAPropagatorOpaque? comp) && IsUnityAlive(comp) && !comp!.enabled)
            {
                comp.enabled = true;
            }
        }

        DisabledPropOpaques.Clear();
    }

    // =========================================================================
    // C5.3. DistantShadow unscoped optic CB guard + keyword dirty + empty CBs
    // =========================================================================

    private static void InstallDistantShadowPatches(Harmony harmony, ManualLogSource log)
    {
        try
        {
            Type tDs = typeof(DistantShadow);
            MethodInfo? mSetupMask = AccessTools.Method(tDs, nameof(DistantShadow.SetupComputeShadowMaskCommandBuffer));
            MethodInfo? mCheckCbs = AccessTools.Method(tDs, nameof(DistantShadow.CheckCommandBuffers), Type.EmptyTypes);
            MethodInfo? mUpdate = AccessTools.Method(tDs, nameof(DistantShadow.Update), Type.EmptyTypes);
            MethodInfo? mDisable = AccessTools.Method(tDs, nameof(DistantShadow.DisableFeature), Type.EmptyTypes);
            MethodInfo? mEnable = AccessTools.Method(tDs, nameof(DistantShadow.EnableFeature), Type.EmptyTypes);
            MethodInfo? mOnDestroy = AccessTools.Method(tDs, nameof(DistantShadow.OnDestroy), Type.EmptyTypes);

            if (mSetupMask != null)
            {
                // Priority.High so this runs BEFORE RaidFixes's DistantShadowSetupComputeMaskPrefix.
                harmony.Patch(
                    mSetupMask,
                    prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DistantShadowSetupMaskPrefix)) { priority = Priority.High });
            }

            if (mCheckCbs != null)
                harmony.Patch(mCheckCbs, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DistantShadowCheckCommandBuffersPrefix)));

            if (mUpdate != null)
            {
                // Priority.Last so this runs AFTER ShadowCasterCuller.DistantShadowIdleGate and RaidFixes postfixes.
                harmony.Patch(
                    mUpdate,
                    postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DistantShadowUpdatePostfix)) { priority = Priority.Last });
            }

            if (mDisable != null)
                harmony.Patch(mDisable, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DistantShadowInvalidateKeywordsPostfix)));
            if (mEnable != null)
                harmony.Patch(mEnable, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DistantShadowInvalidateKeywordsPostfix)));
            if (mOnDestroy != null)
                harmony.Patch(mOnDestroy, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(DistantShadowOnDestroyPostfix)));
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] DistantShadow patches skipped: {ex.Message}");
        }
    }

    private static DistantShadowState GetOrTrackDistantShadow(DistantShadow ds)
    {
        if (_dsStates.TryGetValue(ds, out DistantShadowState? state))
            return state;

        state = new DistantShadowState();
        _dsStates.Add(ds, state);
        TrackedDistantShadows.Add(new WeakReference<DistantShadow>(ds));
        return state;
    }

    private static void DistantShadowInvalidateKeywordsPostfix(DistantShadow __instance)
    {
        if (!ReferenceEquals(__instance, null) && _dsStates.TryGetValue(__instance, out DistantShadowState? state))
            state.KeywordsValid = false;
    }

    private static void DistantShadowOnDestroyPostfix(DistantShadow __instance)
    {
        if (!ReferenceEquals(__instance, null) && _dsStates.TryGetValue(__instance, out DistantShadowState? state))
        {
            state.KeywordsValid = false;
            state.AfterShadowDetached = false;
            state.RenderObjectsDetached = false;
        }
    }

    private static bool DistantShadowSetupMaskPrefix(
        DistantShadow __instance,
        CommandBuffer cmdBuf,
        int targetIdx,
        int targetIdxOld,
        Vector4 GlobalShadowProj,
        Vector4 TextureParams)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance) || cmdBuf == null)
            return true;

        try
        {
            DistantShadowState state = GetOrTrackDistantShadow(__instance);
            int frame = Time.frameCount;

            if (ReferenceEquals(cmdBuf, __instance._computeMaskCmdBuf))
            {
                state.SavedFrame = frame;
                state.LastTargetIdx = targetIdx;
                state.LastTargetIdxOld = targetIdxOld;
                state.LastGlobalShadowProj = GlobalShadowProj;
                state.LastTextureParams = TextureParams;
                return true;
            }

            if (ReferenceEquals(cmdBuf, __instance._computeMaskOpticCmdBuf))
            {
                Camera? optic = __instance._opticCamera;
                if (!IsUnityAlive(optic) || !optic!.isActiveAndEnabled)
                {
                    state.OpticSkippedFrame = frame;
                    DistantShadowOpticSkips++;
                    return false;
                }

                state.OpticRecordedFrame = frame;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "DistantShadow.SetupComputeShadowMaskCommandBuffer");
        }

        return true;
    }

    private static void OnCameraPreCull(Camera cam)
    {
        if (!IsFeatureActive() || TrackedDistantShadows.Count == 0 || !IsUnityAlive(cam))
            return;

        try
        {
            int frame = Time.frameCount;
            for (int i = TrackedDistantShadows.Count - 1; i >= 0; i--)
            {
                if (!TrackedDistantShadows[i].TryGetTarget(out DistantShadow? ds) || !IsUnityAlive(ds))
                {
                    TrackedDistantShadows.RemoveAt(i);
                    continue;
                }

                if (!ReferenceEquals(ds!._opticCamera, cam))
                    continue;

                if (!_dsStates.TryGetValue(ds, out DistantShadowState? state))
                    continue;

                // Frame-0 scope-in safety net: if DistantShadow.Update ran earlier this frame while
                // the optic camera was inactive and the player then scoped in before rendering,
                // populate _computeMaskOpticCmdBuf immediately before BaseOpticCamera renders.
                if (state.OpticSkippedFrame == frame
                    && state.OpticRecordedFrame != frame
                    && state.SavedFrame == frame
                    && ds.PreComputeMask
                    && cam.isActiveAndEnabled
                    && cam.targetTexture != null
                    && IsCmdBufAlive(ds._computeMaskOpticCmdBuf)
                    && IsUnityAlive(ds.mesh)
                    && IsUnityAlive(ds._lowResDepthOptic)
                    && IsUnityAlive(ds._shadowMaskQuarterOptic)
                    && IsUnityAlive(ds._blurMaskOptic)
                    && IsUnityAlive(ds._shadowMaskFullOptic)
                    && IsUnityAlive(ds._shadowMaskFullOpticBuf)
                    && IsUnityAlive(ds.DownscaleDepthMaterial)
                    && IsUnityAlive(ds.ComputeShadowMaskMaterial)
                    && IsUnityAlive(ds.UpscaleShadowMaskMaterial)
                    && IsUnityAlive(ds.ShadowMaskBlurMaterial)
                    && ds._haltonOffsetsBuffer != null
                    && ds._haltonOffsetsBuffer.IsValid())
                {
                    // Derive resolution from actual RT dimensions in case DistantShadowQualityOpt restored
                    // CurrentMaskResolution mid-frame before DistantShadow.Update() recreated optic RTs.
                    int optFullW = ds._shadowMaskFullOptic.width;
                    int optLowW = ds._lowResDepthOptic.width;
                    DistantShadow.ResolutionState optRes = optLowW == optFullW / 4
                        ? DistantShadow.ResolutionState.QUARTER
                        : (optLowW == optFullW / 2
                            ? DistantShadow.ResolutionState.HALF
                            : (optLowW == optFullW ? DistantShadow.ResolutionState.FULL : ds.CurrentMaskResolution));

                    ds._computeMaskOpticCmdBuf.Clear();
                    ds.SetupComputeShadowMaskCommandBuffer(
                        ds._computeMaskOpticCmdBuf,
                        state.LastTargetIdx,
                        state.LastTargetIdxOld,
                        state.LastGlobalShadowProj,
                        state.LastTextureParams,
                        new Rect(0f, 0f, optLowW, ds._lowResDepthOptic.height),
                        new Rect(0f, 0f, optFullW, ds._shadowMaskFullOptic.height),
                        optRes,
                        ds._lowResDepthOptic,
                        ds._shadowMaskQuarterOptic,
                        ds._blurMaskOptic,
                        ds._shadowMaskFullOptic,
                        ds._shadowMaskFullOpticBuf);
                }
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "RenderPassOpt.OnCameraPreCull");
        }
    }

    private static bool DistantShadowCheckCommandBuffersPrefix(DistantShadow __instance, ref bool __result)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            if (!IsUnityAlive(__instance.MasterCamera)
                || !IsCmdBufAlive(__instance._renderObjectsCmdBuf)
                || !IsCmdBufAlive(__instance._afterShadowCmdBuf)
                || !IsCmdBufAlive(__instance._disableKeywordsCmdBuf)
                || !IsCmdBufAlive(__instance._enableKeywordsCmdBuf)
                || !IsCmdBufAlive(__instance._computeMaskCmdBuf)
                || !IsCmdBufAlive(__instance._computeMaskOpticCmdBuf)
                || !IsCmdBufAlive(__instance._disableOpticKeywordsCmdBuf)
                || !IsCmdBufAlive(__instance._enableOpticKeywordsCmdBuf)
                || !IsUnityAlive(__instance.mesh))
            {
                if (_dsStates.TryGetValue(__instance, out DistantShadowState? resetState))
                    resetState.KeywordsValid = false;
                return true;
            }

            DistantShadowState state = GetOrTrackDistantShadow(__instance);
            int kwMask = ComputeDistantShadowKeywordMask(__instance);

            if (state.KeywordsValid && state.LastKwMask == kwMask)
            {
                __result = true;
                DistantShadowKeywordSkips++;
                return false;
            }

            state.LastKwMask = kwMask;
            state.KeywordsValid = true;
            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "DistantShadow.CheckCommandBuffers");
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeDistantShadowKeywordMask(DistantShadow ds)
    {
        int mask = 0;
        if (ds.EnableShadowsBlend) mask |= 1 << 0;
        if (ds.EnableAdaptiveBias) mask |= 1 << 1;
        if (ds.EnableDistantShadowKeyword) mask |= 1 << 2;
        if (ds.EnableDistantShadowPCF) mask |= 1 << 3;
        if (ds.EnableMultiviewTiles) mask |= 1 << 4;
        if (ds.EnablePCFShift) mask |= 1 << 5;
        if (ds.DisableWind) mask |= 1 << 6;
        if (ds.PreComputeMask) mask |= 1 << 7;
        if (ds.EnableParallax && ds.PostWarmupFramesCount == 0) mask |= 1 << 8;
        if (ds.UseGaussDistribution) mask |= 1 << 9;
        if (ds.ReduceBlurSamples) mask |= 1 << 10;
        if (ds.EnableShadowmaskBlur && ds.EnableBlurMask && ds.CurrentMaskResolution == DistantShadow.ResolutionState.QUARTER)
            mask |= 1 << 11;
        return mask;
    }

    private static void DistantShadowUpdatePostfix(DistantShadow __instance)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance))
            return;

        try
        {
            SyncDistantShadowEmptyCbs(__instance);
        }
        catch (Exception ex)
        {
            RestoreDistantShadowBuffers();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "DistantShadow.UpdatePostfix");
        }
    }

    private static void SyncDistantShadowEmptyCbs(DistantShadow ds)
    {
        Camera? master = ds.MasterCamera;
        if (!IsUnityAlive(master))
            return;

        DistantShadowState state = GetOrTrackDistantShadow(ds);

        CommandBuffer? afterShadow = ds._afterShadowCmdBuf;
        if (IsCmdBufAlive(afterShadow))
        {
            bool empty = afterShadow!.sizeInBytes == 0;
            if (empty && !state.AfterShadowDetached)
            {
                master!.RemoveCommandBuffer(CameraEvent.BeforeLighting, afterShadow);
                state.AfterShadowDetached = true;
            }
            else if (!empty && state.AfterShadowDetached)
            {
                master!.AddCommandBuffer(CameraEvent.BeforeLighting, afterShadow);
                state.AfterShadowDetached = false;
            }
        }

        CommandBuffer? renderObjects = ds._renderObjectsCmdBuf;
        if (IsCmdBufAlive(renderObjects))
        {
            bool empty = renderObjects!.sizeInBytes == 0;
            if (empty && !state.RenderObjectsDetached)
            {
                master!.RemoveCommandBuffer(CameraEvent.AfterEverything, renderObjects);
                state.RenderObjectsDetached = true;
            }
            else if (!empty && state.RenderObjectsDetached)
            {
                ReattachDistantShadowRenderObjectsInOrder(master!, ds);
                state.RenderObjectsDetached = false;
            }
        }
    }

    private static void ReattachDistantShadowRenderObjectsInOrder(Camera master, DistantShadow ds)
    {
        // Keep DistantShadowObjects strictly BEFORE DisableDistantShadowKeywords at AfterEverything
        // so DISABLE_WIND_EFT remains enabled during distant shadow depth rendering.
        CommandBuffer? disableKw = ds._disableKeywordsCmdBuf;
        if (IsCmdBufAlive(disableKw))
            master.RemoveCommandBuffer(CameraEvent.AfterEverything, disableKw);

        if (IsCmdBufAlive(ds._renderObjectsCmdBuf))
            master.AddCommandBuffer(CameraEvent.AfterEverything, ds._renderObjectsCmdBuf);

        if (IsCmdBufAlive(disableKw))
            master.AddCommandBuffer(CameraEvent.AfterEverything, disableKw);
    }

    private static void RestoreDistantShadowBuffers()
    {
        for (int i = TrackedDistantShadows.Count - 1; i >= 0; i--)
        {
            if (!TrackedDistantShadows[i].TryGetTarget(out DistantShadow? ds) || !IsUnityAlive(ds))
            {
                TrackedDistantShadows.RemoveAt(i);
                continue;
            }

            if (!_dsStates.TryGetValue(ds!, out DistantShadowState? state))
                continue;

            state.KeywordsValid = false;
            Camera? master = ds!.MasterCamera;
            if (!IsUnityAlive(master))
            {
                state.AfterShadowDetached = false;
                state.RenderObjectsDetached = false;
                continue;
            }

            if (state.AfterShadowDetached)
            {
                state.AfterShadowDetached = false;
                if (IsCmdBufAlive(ds._afterShadowCmdBuf))
                {
                    master!.RemoveCommandBuffer(CameraEvent.BeforeLighting, ds._afterShadowCmdBuf);
                    master.AddCommandBuffer(CameraEvent.BeforeLighting, ds._afterShadowCmdBuf);
                }
            }

            if (state.RenderObjectsDetached)
            {
                state.RenderObjectsDetached = false;
                if (IsCmdBufAlive(ds._renderObjectsCmdBuf))
                {
                    master!.RemoveCommandBuffer(CameraEvent.AfterEverything, ds._renderObjectsCmdBuf);
                    ReattachDistantShadowRenderObjectsInOrder(master, ds);
                }
            }
        }
    }

    // =========================================================================
    // C5.4. Zero-byte CommandBuffer lazy attach/detach (16 empty CBs total)
    // =========================================================================

    private static void InstallEmptyCbPatches(Harmony harmony, ManualLogSource log)
    {
        // 1. PostProcessLayer: Deferred Ambient Occlusion (BeforeReflections + BeforeLighting) x2 cams = 4 CBs
        try
        {
            if (_ppCameraRef != null && _ppBeforeReflRef != null && _ppBeforeLightRef != null && _ppIsBufferSetRef != null)
            {
                MethodInfo? mBuild = AccessTools.Method(typeof(PostProcessLayer), "BuildCommandBuffers", Type.EmptyTypes);
                MethodInfo? mInitLegacy = AccessTools.Method(typeof(PostProcessLayer), "InitLegacy", Type.EmptyTypes);
                MethodInfo? mRemoveBufs = AccessTools.Method(typeof(PostProcessLayer), "RemoveBuffers", Type.EmptyTypes);

                if (mBuild != null)
                    harmony.Patch(mBuild, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(PostProcessBuildCommandBuffersPostfix)));
                if (mInitLegacy != null)
                    harmony.Patch(mInitLegacy, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(PostProcessResetCbStatePostfix)));
                if (mRemoveBufs != null)
                    harmony.Patch(mRemoveBufs, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(PostProcessResetCbStatePostfix)));
            }
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] PostProcessLayer empty-CB patches skipped: {ex.Message}");
        }

        // 2. SSAAImpl: CopyCameraSSAA_AfterForwardOpaque (x2) + CopyCameraSSAA_ForwardAlpha (x1) = 3 CBs
        try
        {
            if (_ssaaCameraRef != null && _ssaaAfterOpaqueRef != null && _ssaaAfterAlphaRef != null)
            {
                MethodInfo? mAwake = AccessTools.Method(typeof(SSAAImpl), "Awake", Type.EmptyTypes);
                MethodInfo? mApplySwitch = AccessTools.Method(typeof(SSAAImpl), "ApplySwitch", Type.EmptyTypes);
                MethodInfo? mOnDestroy = AccessTools.Method(typeof(SSAAImpl), "OnDestroy", Type.EmptyTypes);

                if (mAwake != null)
                    harmony.Patch(mAwake, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(SsaaImplAwakeOrSwitchPostfix)));
                if (mApplySwitch != null)
                    harmony.Patch(mApplySwitch, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(SsaaImplAwakeOrSwitchPostfix)));
                if (mOnDestroy != null)
                    harmony.Patch(mOnDestroy, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(SsaaImplOnDestroyPostfix)));
            }
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] SSAAImpl empty-CB patches skipped: {ex.Message}");
        }

        // 3. ThermalVision: CopyGBuffer0CB + Thermal Vision+01 x2 cams = 4 CBs
        try
        {
            MethodInfo? mInit = AccessTools.Method(typeof(ThermalVision), nameof(ThermalVision.Init), Type.EmptyTypes);
            MethodInfo? mPreCull = AccessTools.Method(typeof(ThermalVision), nameof(ThermalVision.OnPreCull), Type.EmptyTypes);
            MethodInfo? mDisable = AccessTools.Method(typeof(ThermalVision), nameof(ThermalVision.OnDisable), Type.EmptyTypes);
            MethodInfo? mDestroy = AccessTools.Method(typeof(ThermalVision), nameof(ThermalVision.OnDestroy), Type.EmptyTypes);

            if (mInit != null)
                harmony.Patch(mInit, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(ThermalInitPostfix)));
            if (mPreCull != null)
                harmony.Patch(mPreCull, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(ThermalOnPreCullPostfix)));
            if (mDisable != null)
                harmony.Patch(mDisable, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(ThermalOnDisablePostfix)));
            if (mDestroy != null)
                harmony.Patch(mDestroy, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(ThermalOnDestroyPostfix)));
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] ThermalVision empty-CB patches skipped: {ex.Message}");
        }

        // 4. NightVision: NightVisionCB+1 on OpticCamera = 1 CB
        try
        {
            MethodInfo? mInit = AccessTools.Method(typeof(CameraNightVision), nameof(CameraNightVision.Init), Type.EmptyTypes);
            MethodInfo? mPreCull = AccessTools.Method(typeof(CameraNightVision), nameof(CameraNightVision.OnPreCull), Type.EmptyTypes);
            MethodInfo? mDisable = AccessTools.Method(typeof(CameraNightVision), nameof(CameraNightVision.OnDisable), Type.EmptyTypes);
            MethodInfo? mDestroy = AccessTools.Method(typeof(CameraNightVision), nameof(CameraNightVision.OnDestroy), Type.EmptyTypes);

            if (mInit != null)
                harmony.Patch(mInit, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(NightVisionInitPostfix)));
            if (mPreCull != null)
                harmony.Patch(mPreCull, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(NightVisionOnPreCullPostfix)));
            if (mDisable != null)
                harmony.Patch(mDisable, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(NightVisionOnDisablePostfix)));
            if (mDestroy != null)
                harmony.Patch(mDestroy, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(NightVisionOnDestroyPostfix)));
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] NightVision empty-CB patches skipped: {ex.Message}");
        }

        // 5. WaterRendererv2: Draw Water v2 x2 cams when _waters is empty = 2 CBs
        try
        {
            MethodInfo? mCamRender = AccessTools.Method(typeof(WaterRendererv2), nameof(WaterRendererv2.CameraRender), new[] { typeof(Camera) });
            if (mCamRender != null)
                harmony.Patch(mCamRender, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(WaterV2CameraRenderPrefix)));
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] WaterRendererv2 empty-CB patch skipped: {ex.Message}");
        }

        // 6. WetRenderer: detach "Wetting" BeforeReflections CB when Intensity <= 0 and !WetOffMaskUsed
        try
        {
            MethodInfo? mWetRender = AccessTools.Method(typeof(WetRenderer), nameof(WetRenderer.ManualOnRenderObject), new[] { typeof(Camera) });
            MethodInfo? mWetUpdate = AccessTools.Method(typeof(WetRenderer), nameof(WetRenderer.Update), Type.EmptyTypes);
            if (mWetRender != null)
                harmony.Patch(mWetRender, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(WetManualOnRenderObjectPrefix)));
            if (mWetUpdate != null)
                harmony.Patch(mWetUpdate, postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(WetUpdatePostfix)));
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] WetRenderer dry-skip patch skipped: {ex.Message}");
        }
    }

    // --- PostProcessLayer empty CBs ---

    private static PostProcessCbState GetOrTrackPostProcess(PostProcessLayer layer)
    {
        if (_ppStates.TryGetValue(layer, out PostProcessCbState? state))
            return state;

        state = new PostProcessCbState();
        _ppStates.Add(layer, state);
        TrackedPostProcessLayers.Add(new WeakReference<PostProcessLayer>(layer));
        return state;
    }

    private static void PostProcessResetCbStatePostfix(PostProcessLayer __instance)
    {
        if (!ReferenceEquals(__instance, null) && _ppStates.TryGetValue(__instance, out PostProcessCbState? state))
        {
            state.ReflDetached = false;
            state.LightDetached = false;
        }
    }

    private static void PostProcessBuildCommandBuffersPostfix(PostProcessLayer __instance)
    {
        if (!IsUnityAlive(__instance) || _ppCameraRef == null || _ppBeforeReflRef == null || _ppBeforeLightRef == null || _ppIsBufferSetRef == null)
            return;

        try
        {
            if (!_ppIsBufferSetRef(__instance))
                return;

            Camera? cam = _ppCameraRef(__instance);
            if (!IsUnityAlive(cam))
                return;

            CommandBuffer? cbRefl = _ppBeforeReflRef(__instance);
            CommandBuffer? cbLight = _ppBeforeLightRef(__instance);

            if (!IsFeatureActive())
            {
                if (_ppStates.TryGetValue(__instance, out PostProcessCbState? offState))
                {
                    if (offState.ReflDetached && IsCmdBufAlive(cbRefl))
                    {
                        cam!.AddCommandBuffer(CameraEvent.BeforeReflections, cbRefl);
                        offState.ReflDetached = false;
                    }
                    if (offState.LightDetached && IsCmdBufAlive(cbLight))
                    {
                        cam!.AddCommandBuffer(CameraEvent.BeforeLighting, cbLight);
                        offState.LightDetached = false;
                    }
                }
                return;
            }

            PostProcessCbState state = GetOrTrackPostProcess(__instance);

            if (IsCmdBufAlive(cbRefl))
            {
                bool empty = cbRefl!.sizeInBytes == 0;
                if (empty && !state.ReflDetached)
                {
                    cam!.RemoveCommandBuffer(CameraEvent.BeforeReflections, cbRefl);
                    state.ReflDetached = true;
                }
                else if (!empty && state.ReflDetached)
                {
                    cam!.AddCommandBuffer(CameraEvent.BeforeReflections, cbRefl);
                    state.ReflDetached = false;
                }
            }

            if (IsCmdBufAlive(cbLight))
            {
                bool empty = cbLight!.sizeInBytes == 0;
                if (empty && !state.LightDetached)
                {
                    cam!.RemoveCommandBuffer(CameraEvent.BeforeLighting, cbLight);
                    state.LightDetached = true;
                }
                else if (!empty && state.LightDetached)
                {
                    cam!.AddCommandBuffer(CameraEvent.BeforeLighting, cbLight);
                    state.LightDetached = false;
                }
            }
        }
        catch (Exception ex)
        {
            RestorePostProcessBuffers();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "PostProcessLayer.BuildCommandBuffers");
        }
    }

    private static void RestorePostProcessBuffers()
    {
        if (_ppCameraRef == null || _ppBeforeReflRef == null || _ppBeforeLightRef == null || _ppIsBufferSetRef == null)
            return;

        for (int i = TrackedPostProcessLayers.Count - 1; i >= 0; i--)
        {
            if (!TrackedPostProcessLayers[i].TryGetTarget(out PostProcessLayer? layer) || !IsUnityAlive(layer))
            {
                TrackedPostProcessLayers.RemoveAt(i);
                continue;
            }

            if (!_ppStates.TryGetValue(layer!, out PostProcessCbState? state))
                continue;

            bool bufferSet = _ppIsBufferSetRef(layer!);
            Camera? cam = _ppCameraRef(layer!);
            if (bufferSet && IsUnityAlive(cam))
            {
                if (state.ReflDetached)
                {
                    CommandBuffer? cb = _ppBeforeReflRef(layer!);
                    if (IsCmdBufAlive(cb))
                    {
                        cam!.RemoveCommandBuffer(CameraEvent.BeforeReflections, cb);
                        cam.AddCommandBuffer(CameraEvent.BeforeReflections, cb);
                    }
                }
                if (state.LightDetached)
                {
                    CommandBuffer? cb = _ppBeforeLightRef(layer!);
                    if (IsCmdBufAlive(cb))
                    {
                        cam!.RemoveCommandBuffer(CameraEvent.BeforeLighting, cb);
                        cam.AddCommandBuffer(CameraEvent.BeforeLighting, cb);
                    }
                }
            }

            state.ReflDetached = false;
            state.LightDetached = false;
        }
    }

    // --- SSAAImpl empty CBs + SSAAPropagatorOpaque sync ---

    private static SsaaImplCbState GetOrTrackSsaaImpl(SSAAImpl impl)
    {
        if (_ssaaStates.TryGetValue(impl, out SsaaImplCbState? state))
            return state;

        state = new SsaaImplCbState();
        _ssaaStates.Add(impl, state);
        TrackedSsaaImpls.Add(new WeakReference<SSAAImpl>(impl));
        return state;
    }

    private static void SsaaImplOnDestroyPostfix(SSAAImpl __instance)
    {
        if (!ReferenceEquals(__instance, null) && _ssaaStates.TryGetValue(__instance, out SsaaImplCbState? state))
            state.CbsDetached = false;
    }

    private static void SsaaImplAwakeOrSwitchPostfix(SSAAImpl __instance)
    {
        if (!IsUnityAlive(__instance))
            return;

        try
        {
            SyncSsaaImplCbs(__instance);
            SyncPropOpaqueForSsaaImpl(__instance);
        }
        catch (Exception ex)
        {
            RestoreSsaaImplBuffers();
            RestoreDisabledPropOpaques();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "SSAAImpl.Sync");
        }
    }

    private static void SyncSsaaImplCbs(SSAAImpl impl)
    {
        if (_ssaaCameraRef == null || _ssaaAfterOpaqueRef == null || _ssaaAfterAlphaRef == null)
            return;

        Camera? cam = _ssaaCameraRef(impl);
        CommandBuffer? cbOpaque = _ssaaAfterOpaqueRef(impl);
        CommandBuffer? cbAlpha = _ssaaAfterAlphaRef(impl);
        if (!IsUnityAlive(cam) || !IsCmdBufAlive(cbOpaque) || !IsCmdBufAlive(cbAlpha))
            return;

        SsaaImplCbState state = GetOrTrackSsaaImpl(impl);
        bool bothEmpty = cbOpaque!.sizeInBytes == 0 && cbAlpha!.sizeInBytes == 0;

        if (IsFeatureActive() && bothEmpty)
        {
            if (!state.CbsDetached)
            {
                cam!.RemoveCommandBuffer(CameraEvent.AfterForwardOpaque, cbOpaque);
                cam.RemoveCommandBuffer(CameraEvent.AfterSkybox, cbOpaque);
                cam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, cbAlpha);
                state.CbsDetached = true;
            }
        }
        else if (state.CbsDetached)
        {
            cam!.AddCommandBuffer(CameraEvent.AfterForwardOpaque, cbOpaque);
            cam.AddCommandBuffer(CameraEvent.AfterSkybox, cbOpaque);
            cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, cbAlpha);
            state.CbsDetached = false;
        }
    }

    private static void RestoreSsaaImplBuffers()
    {
        if (_ssaaCameraRef == null || _ssaaAfterOpaqueRef == null || _ssaaAfterAlphaRef == null)
            return;

        for (int i = TrackedSsaaImpls.Count - 1; i >= 0; i--)
        {
            if (!TrackedSsaaImpls[i].TryGetTarget(out SSAAImpl? impl) || !IsUnityAlive(impl))
            {
                TrackedSsaaImpls.RemoveAt(i);
                continue;
            }

            if (!_ssaaStates.TryGetValue(impl!, out SsaaImplCbState? state) || !state.CbsDetached)
                continue;

            state.CbsDetached = false;
            Camera? cam = _ssaaCameraRef(impl!);
            CommandBuffer? cbOpaque = _ssaaAfterOpaqueRef(impl!);
            CommandBuffer? cbAlpha = _ssaaAfterAlphaRef(impl!);
            if (IsUnityAlive(cam))
            {
                if (IsCmdBufAlive(cbOpaque))
                {
                    cam!.RemoveCommandBuffer(CameraEvent.AfterForwardOpaque, cbOpaque);
                    cam.AddCommandBuffer(CameraEvent.AfterForwardOpaque, cbOpaque);
                    cam.RemoveCommandBuffer(CameraEvent.AfterSkybox, cbOpaque);
                    cam.AddCommandBuffer(CameraEvent.AfterSkybox, cbOpaque);
                }
                if (IsCmdBufAlive(cbAlpha))
                {
                    cam!.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, cbAlpha);
                    cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, cbAlpha);
                }
            }
        }
    }

    // --- ThermalVision empty CBs ---

    private static ThermalCbState GetOrTrackThermal(ThermalVision tv)
    {
        if (_thermalStates.TryGetValue(tv, out ThermalCbState? state))
            return state;

        state = new ThermalCbState();
        _thermalStates.Add(tv, state);
        TrackedThermals.Add(new WeakReference<ThermalVision>(tv));
        return state;
    }

    private static void DetachThermalBuffersIfNeeded(ThermalVision tv, ThermalCbState state)
    {
        if (state.CbsDetached)
            return;

        Camera? cam = tv._camera;
        CommandBuffer? copyCb = tv._copyGBufferCB;
        CommandBuffer? tvCb = tv._thermalVisionCB;
        if (!IsUnityAlive(cam) || !IsCmdBufAlive(copyCb) || !IsCmdBufAlive(tvCb))
            return;

        if (copyCb!.sizeInBytes != 0 || tvCb!.sizeInBytes != 0)
            return;

        cam!.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, copyCb);
        cam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, tvCb);
        state.CbsDetached = true;
    }

    private static void ThermalInitPostfix(ThermalVision __instance)
    {
        if (!IsUnityAlive(__instance))
            return;

        try
        {
            ThermalCbState state = GetOrTrackThermal(__instance);
            state.CbsDetached = false;

            if (IsFeatureActive() && !__instance.On)
            {
                DetachThermalBuffersIfNeeded(__instance, state);
            }
        }
        catch (Exception ex)
        {
            RestoreThermalBuffers();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "ThermalVision.Init");
        }
    }

    private static void ThermalOnDestroyPostfix(ThermalVision __instance)
    {
        if (!ReferenceEquals(__instance, null) && _thermalStates.TryGetValue(__instance, out ThermalCbState? state))
            state.CbsDetached = false;
    }

    private static void ThermalOnDisablePostfix(ThermalVision __instance)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance))
            return;

        try
        {
            // Vanilla OnDisable clears both CBs; detach them without ever re-attaching during disable.
            ThermalCbState state = GetOrTrackThermal(__instance);
            DetachThermalBuffersIfNeeded(__instance, state);
        }
        catch (Exception ex)
        {
            RestoreThermalBuffers();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "ThermalVision.OnDisable");
        }
    }

    private static void ThermalOnPreCullPostfix(ThermalVision __instance)
    {
        if (!IsUnityAlive(__instance))
            return;

        try
        {
            Camera? cam = __instance._camera;
            CommandBuffer? copyCb = __instance._copyGBufferCB;
            CommandBuffer? tvCb = __instance._thermalVisionCB;
            if (!IsUnityAlive(cam) || !IsCmdBufAlive(copyCb) || !IsCmdBufAlive(tvCb))
                return;

            ThermalCbState state = GetOrTrackThermal(__instance);
            if (IsFeatureActive() && !__instance.On)
            {
                DetachThermalBuffersIfNeeded(__instance, state);
            }
            else if (state.CbsDetached)
            {
                cam!.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, copyCb);
                cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, tvCb);
                state.CbsDetached = false;
            }
        }
        catch (Exception ex)
        {
            RestoreThermalBuffers();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "ThermalVision.SyncCbs");
        }
    }

    private static void RestoreThermalBuffers()
    {
        for (int i = TrackedThermals.Count - 1; i >= 0; i--)
        {
            if (!TrackedThermals[i].TryGetTarget(out ThermalVision? tv) || !IsUnityAlive(tv))
            {
                TrackedThermals.RemoveAt(i);
                continue;
            }

            if (!_thermalStates.TryGetValue(tv!, out ThermalCbState? state) || !state.CbsDetached)
                continue;

            state.CbsDetached = false;
            Camera? cam = tv!._camera;
            if (IsUnityAlive(cam))
            {
                if (IsCmdBufAlive(tv._copyGBufferCB))
                {
                    cam!.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, tv._copyGBufferCB);
                    cam.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, tv._copyGBufferCB);
                }
                if (IsCmdBufAlive(tv._thermalVisionCB))
                {
                    cam!.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, tv._thermalVisionCB);
                    cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, tv._thermalVisionCB);
                }
            }
        }
    }

    // --- NightVision empty CB (OpticCamera) ---

    private static NightVisionCbState GetOrTrackNightVision(CameraNightVision nv)
    {
        if (_nvStates.TryGetValue(nv, out NightVisionCbState? state))
            return state;

        state = new NightVisionCbState();
        _nvStates.Add(nv, state);
        TrackedNightVisions.Add(new WeakReference<CameraNightVision>(nv));
        return state;
    }

    private static void DetachNightVisionBufferIfNeeded(CameraNightVision nv, NightVisionCbState state)
    {
        if (state.CbDetached)
            return;

        Camera? cam = nv._camera;
        CommandBuffer? nvCb = nv._nightVisionCB;
        if (!IsUnityAlive(cam) || !IsCmdBufAlive(nvCb) || nvCb!.sizeInBytes != 0)
            return;

        cam!.RemoveCommandBuffer(CameraEvent.BeforeImageEffects, nvCb);
        state.CbDetached = true;
    }

    private static void NightVisionInitPostfix(CameraNightVision __instance)
    {
        if (!IsUnityAlive(__instance))
            return;

        try
        {
            if (!IsUnityAlive(__instance._camera) || !IsCmdBufAlive(__instance._nightVisionCB))
                return;

            NightVisionCbState state = GetOrTrackNightVision(__instance);
            state.CbDetached = false;

            if (IsFeatureActive() && !__instance.On)
            {
                DetachNightVisionBufferIfNeeded(__instance, state);
            }
        }
        catch (Exception ex)
        {
            RestoreNightVisionBuffers();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "NightVision.Init");
        }
    }

    private static void NightVisionOnDestroyPostfix(CameraNightVision __instance)
    {
        if (!ReferenceEquals(__instance, null) && _nvStates.TryGetValue(__instance, out NightVisionCbState? state))
            state.CbDetached = false;
    }

    private static void NightVisionOnDisablePostfix(CameraNightVision __instance)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance))
            return;

        try
        {
            if (!IsUnityAlive(__instance._camera) || !IsCmdBufAlive(__instance._nightVisionCB))
                return;

            // Vanilla OnDisable clears _nightVisionCB; detach it without ever re-attaching during disable.
            NightVisionCbState state = GetOrTrackNightVision(__instance);
            DetachNightVisionBufferIfNeeded(__instance, state);
        }
        catch (Exception ex)
        {
            RestoreNightVisionBuffers();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "NightVision.OnDisable");
        }
    }

    private static void NightVisionOnPreCullPostfix(CameraNightVision __instance)
    {
        if (!IsUnityAlive(__instance))
            return;

        try
        {
            Camera? cam = __instance._camera;
            CommandBuffer? nvCb = __instance._nightVisionCB;
            if (!IsUnityAlive(cam) || !IsCmdBufAlive(nvCb))
                return;

            NightVisionCbState state = GetOrTrackNightVision(__instance);
            if (IsFeatureActive() && !__instance.On)
            {
                DetachNightVisionBufferIfNeeded(__instance, state);
            }
            else if (state.CbDetached)
            {
                cam!.AddCommandBuffer(CameraEvent.BeforeImageEffects, nvCb);
                state.CbDetached = false;
            }
        }
        catch (Exception ex)
        {
            RestoreNightVisionBuffers();
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "NightVision.SyncCb");
        }
    }

    private static void RestoreNightVisionBuffers()
    {
        for (int i = TrackedNightVisions.Count - 1; i >= 0; i--)
        {
            if (!TrackedNightVisions[i].TryGetTarget(out CameraNightVision? nv) || !IsUnityAlive(nv))
            {
                TrackedNightVisions.RemoveAt(i);
                continue;
            }

            if (!_nvStates.TryGetValue(nv!, out NightVisionCbState? state) || !state.CbDetached)
                continue;

            state.CbDetached = false;
            if (IsUnityAlive(nv!._camera) && IsCmdBufAlive(nv._nightVisionCB))
            {
                nv._camera.RemoveCommandBuffer(CameraEvent.BeforeImageEffects, nv._nightVisionCB);
                nv._camera.AddCommandBuffer(CameraEvent.BeforeImageEffects, nv._nightVisionCB);
            }
        }
    }

    // --- WaterRendererv2 empty CB ---

    private static bool WaterV2CameraRenderPrefix(WaterRendererv2 __instance, Camera currentCamera)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance) || !IsUnityAlive(currentCamera))
            return true;

        try
        {
            if (__instance._waters != null && __instance._waters.Count > 0)
                return true;

            CommandBufferManager? mgr = __instance._commandBufferManager;
            if (mgr != null && mgr.Cameras.TryGetValue(currentCamera, out CommandBuffer? existing))
            {
                if (IsCmdBufAlive(existing))
                    currentCamera.RemoveCommandBuffer(mgr.CameraEvent, existing);
                mgr.Cameras.Remove(currentCamera);
                mgr.SSAAs.Remove(currentCamera);
                if (IsCmdBufAlive(existing))
                    existing!.Dispose();
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "WaterRendererv2.CameraRender");
            return true;
        }
    }

    // --- WetRenderer dry-weather skip ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ShouldSkipDryWetRenderer(float intensity, bool wetOffMaskUsed)
    {
        // Hidden/Wet outputs o0.w = wet * _SurfaceWetDiffuseColor.a and o1.w = wet * _SurfaceWetSpecColor.a
        // with Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha, so Intensity <= 0 is an exact
        // bit-for-bit identity on both GBuffer0 and GBuffer1. When WetOffMaskUsed is true (winter snow),
        // WetRenderer's CB also releases SnowWetRenderer's temporary _wetOffMask RT, so never skip it.
        return intensity <= 1e-5f && !wetOffMaskUsed;
    }

    private static void TrackWetRenderer(WetRenderer wet)
    {
        for (int i = TrackedWetRenderers.Count - 1; i >= 0; i--)
        {
            if (!TrackedWetRenderers[i].TryGetTarget(out WetRenderer? existing) || !IsUnityAlive(existing))
            {
                TrackedWetRenderers.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(existing, wet))
                return;
        }
        TrackedWetRenderers.Add(new WeakReference<WetRenderer>(wet));
    }

    private static void DetachWetBuffers(WetRenderer wet)
    {
        CommandBufferManager? mgr = wet._cbManager;
        if (mgr == null || mgr.Cameras == null || mgr.Cameras.Count == 0)
            return;

        foreach (KeyValuePair<Camera, CommandBuffer> kv in mgr.Cameras)
        {
            if (IsUnityAlive(kv.Key) && IsCmdBufAlive(kv.Value))
                kv.Key.RemoveCommandBuffer(mgr.CameraEvent, kv.Value);
            if (IsCmdBufAlive(kv.Value))
                kv.Value.Dispose();
        }
        mgr.Cameras.Clear();
        mgr.SSAAs?.Clear();
    }

    private static bool WetManualOnRenderObjectPrefix(WetRenderer __instance, bool __runOriginal)
    {
        if (!__runOriginal || !IsUnityAlive(__instance))
            return true;

        try
        {
            // Track unconditionally so a live OFF -> ON toggle in Apply() detaches immediately.
            TrackWetRenderer(__instance);
            if (!IsFeatureActive())
                return true;

            if (!ShouldSkipDryWetRenderer(__instance.Intensity, WetRenderer.WetOffMaskUsed))
                return true;

            DetachWetBuffers(__instance);
            WetRenderPassesSkipped++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "WetRenderer.ManualOnRenderObject");
            return true;
        }
    }

    private static void WetUpdatePostfix(WetRenderer __instance)
    {
        if (!IsUnityAlive(__instance))
            return;

        try
        {
            TrackWetRenderer(__instance);
            if (!IsFeatureActive())
                return;

            if (ShouldSkipDryWetRenderer(__instance.Intensity, WetRenderer.WetOffMaskUsed))
                DetachWetBuffers(__instance);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "WetRenderer.Update");
        }
    }

    // =========================================================================
    // C5.5. FTFX-transpiler-safe UltimateBloom helper caching
    // =========================================================================

    private static void InstallUltimateBloomPatches(Harmony harmony, ManualLogSource log)
    {
        try
        {
            // Cache pure helper methods; PostFxScaleOpt owns OnRenderImageInternal input scaling.
            Type tBloom = typeof(UltimateBloom);
            MethodInfo? mCreateMats = AccessTools.Method(tBloom, nameof(UltimateBloom.CreateMaterials), Type.EmptyTypes);
            MethodInfo? mCompRes = AccessTools.Method(tBloom, nameof(UltimateBloom.ComputeResolutionRelativeData), Type.EmptyTypes);
            MethodInfo? mForceReload = AccessTools.Method(tBloom, nameof(UltimateBloom.ForceShadersReload), Type.EmptyTypes);
            MethodInfo? mOnDisable = AccessTools.Method(tBloom, nameof(UltimateBloom.OnDisable), Type.EmptyTypes);
            MethodInfo? mDownsample = AccessTools.Method(
                tBloom,
                nameof(UltimateBloom.CachedDownsample),
                new[] { typeof(RenderTexture), typeof(RenderTexture[]), typeof(DeluxeFilmicCurve), typeof(bool) });
            MethodInfo? mUpsample = AccessTools.Method(
                tBloom,
                nameof(UltimateBloom.CachedUpsample),
                new[] { typeof(RenderTexture[]), typeof(RenderTexture[]), typeof(int), typeof(int), typeof(UltimateBloom.BlurSampleCount) });

            if (mCreateMats != null)
            {
                harmony.Patch(
                    mCreateMats,
                    prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(BloomCreateMaterialsPrefix)),
                    postfix: new HarmonyMethod(typeof(RenderPassOpt), nameof(BloomCreateMaterialsPostfix)));
            }

            if (mCompRes != null)
                harmony.Patch(mCompRes, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(BloomComputeResDataPrefix)));

            var invalidateMethod = new HarmonyMethod(typeof(RenderPassOpt), nameof(BloomInvalidateMaterialsPostfix));
            if (mForceReload != null) harmony.Patch(mForceReload, postfix: invalidateMethod);
            if (mOnDisable != null) harmony.Patch(mOnDisable, postfix: invalidateMethod);

            if (mDownsample != null)
                harmony.Patch(mDownsample, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(BloomCachedDownsamplePrefix)));
            if (mUpsample != null)
                harmony.Patch(mUpsample, prefix: new HarmonyMethod(typeof(RenderPassOpt), nameof(BloomCachedUpsamplePrefix)));
        }
        catch (Exception ex)
        {
            log.LogWarning($"[RenderPassOpt] UltimateBloom helper patches skipped: {ex.Message}");
        }
    }

    private static void BloomInvalidateMaterialsPostfix(UltimateBloom __instance)
    {
        if (!ReferenceEquals(__instance, null) && _bloomStates.TryGetValue(__instance, out BloomCacheState? state))
            state.MaterialsReady = false;
    }

    private static bool BloomCreateMaterialsPrefix(UltimateBloom __instance)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            if (!_bloomStates.TryGetValue(__instance, out BloomCacheState? state) || !state.MaterialsReady)
                return true;

            bool useFlareDirt = __instance.m_UseLensDust || __instance.m_UseLensFlare
                || __instance.m_UseAnamorphicFlare || __instance.m_UseStarFlare;
            bool needBokeh = __instance.m_UseBokehFlare && __instance.m_FlareSpriteRenderer == null
                && IsUnityAlive(__instance.m_FlareShape);

            if (needBokeh
                || state.LastFlareType != __instance.m_FlareType
                || state.LastUseFlareDirt != useFlareDirt
                || state.LastUseBokehFlare != __instance.m_UseBokehFlare
                || __instance.m_DownSamples == null
                || __instance.m_UpSamples == null
                || __instance.m_AnamorphicUpscales == null
                || __instance.m_StarUpscales == null
                || !IsUnityAlive(__instance.m_SamplingMaterial)
                || !IsUnityAlive(__instance.m_CombineMaterial)
                || !IsUnityAlive(__instance.m_BrightpassMaterial)
                || !IsUnityAlive(__instance.m_FlareMaterial)
                || !IsUnityAlive(__instance.m_BrightpassWithMaskMaterial)
                || !IsUnityAlive(__instance.m_FlareMaskMaterial)
                || !IsUnityAlive(__instance.m_MixerMaterial)
                || !IsUnityAlive(__instance.m_FlareBokehMaterial))
            {
                state.MaterialsReady = false;
                return true;
            }

            BloomHelperSkips++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "UltimateBloom.CreateMaterials");
            return true;
        }
    }

    private static void BloomCreateMaterialsPostfix(UltimateBloom __instance)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance))
            return;

        try
        {
            bool allReady = __instance.m_BloomIntensities != null && __instance.m_BloomIntensities.Length >= 8
                && __instance.m_BloomColors != null && __instance.m_BloomColors.Length >= 8
                && __instance.m_BloomUsages != null && __instance.m_BloomUsages.Length >= 8
                && __instance.m_AnamorphicBloomIntensities != null && __instance.m_AnamorphicBloomIntensities.Length >= 8
                && __instance.m_AnamorphicBloomColors != null && __instance.m_AnamorphicBloomColors.Length >= 8
                && __instance.m_AnamorphicBloomUsages != null && __instance.m_AnamorphicBloomUsages.Length >= 8
                && __instance.m_StarBloomIntensities != null && __instance.m_StarBloomIntensities.Length >= 8
                && __instance.m_StarBloomColors != null && __instance.m_StarBloomColors.Length >= 8
                && __instance.m_StarBloomUsages != null && __instance.m_StarBloomUsages.Length >= 8
                && __instance.m_DownSamples != null
                && __instance.m_UpSamples != null
                && __instance.m_AnamorphicUpscales != null
                && __instance.m_StarUpscales != null
                && IsUnityAlive(__instance.m_FlareShader)
                && IsUnityAlive(__instance.m_SamplingShader)
                && IsUnityAlive(__instance.m_BrightpassShader)
                && IsUnityAlive(__instance.m_BrightpassWithMaskShader)
                && IsUnityAlive(__instance.m_FlareMaskShader)
                && IsUnityAlive(__instance.m_MixerShader)
                && IsUnityAlive(__instance.m_FlareBokehShader)
                && IsUnityAlive(__instance.m_CombineShader)
                && IsUnityAlive(__instance.m_SamplingMaterial)
                && IsUnityAlive(__instance.m_CombineMaterial)
                && IsUnityAlive(__instance.m_BrightpassMaterial)
                && IsUnityAlive(__instance.m_FlareMaterial)
                && IsUnityAlive(__instance.m_BrightpassWithMaskMaterial)
                && IsUnityAlive(__instance.m_FlareMaskMaterial)
                && IsUnityAlive(__instance.m_MixerMaterial)
                && IsUnityAlive(__instance.m_FlareBokehMaterial);

            if (!allReady)
                return;

            BloomCacheState state = _bloomStates.GetOrCreateValue(__instance);
            state.LastFlareType = __instance.m_FlareType;
            state.LastUseFlareDirt = __instance.m_UseLensDust || __instance.m_UseLensFlare
                || __instance.m_UseAnamorphicFlare || __instance.m_UseStarFlare;
            state.LastUseBokehFlare = __instance.m_UseBokehFlare;
            state.MaterialsReady = true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "UltimateBloom.CreateMaterialsPostfix");
        }
    }

    private static bool BloomComputeResDataPrefix(UltimateBloom __instance)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance))
            return true;

        try
        {
            float[]? arr = __instance.m_ResSamplingPixelCount;
            if (arr == null)
                return true;

            BloomCacheState state = _bloomStates.GetOrCreateValue(__instance);
            if (state.ResDataReady
                && state.LastSamplingMinHeight == __instance.m_SamplingMinHeight
                && state.LastResSamplingLen == arr.Length
                && ReferenceEquals(state.LastResSamplingArr, arr))
            {
                BloomHelperSkips++;
                return false;
            }

            state.LastSamplingMinHeight = __instance.m_SamplingMinHeight;
            state.LastResSamplingLen = arr.Length;
            state.LastResSamplingArr = arr;
            state.ResDataReady = true;
            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "UltimateBloom.ComputeResolutionRelativeData");
            return true;
        }
    }

    private static bool BloomCachedDownsamplePrefix(
        UltimateBloom __instance,
        RenderTexture source,
        RenderTexture[] destinations,
        DeluxeFilmicCurve? intensityCurve,
        bool hdr)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance) || destinations == null || destinations.Length > 16)
            return true;

        uint allocatedMask = 0;
        try
        {
            int num = destinations.Length;
            RenderTexture curSrc = source;
            int srcW = source.width;
            int srcH = source.height;
            bool curveApplied = false;
            bool directDown = __instance.m_DirectDownSample;
            bool[]? bufUsage = __instance.m_BufferUsage;
            bool triBlit = __instance.useTriangleBlit;
            bool temporal = __instance.m_TemporalStableDownsampling;
            RenderTextureFormat fmt = __instance.m_Format;

            for (int i = 0; i < num; i++)
            {
                if (directDown && (bufUsage == null || !bufUsage[i]))
                    continue;

                int div = 1 << (i + 1);
                RenderTexture dst = RenderTexture.GetTemporary(Math.Max(1, srcW / div), Math.Max(1, srcH / div), 0, fmt);
                destinations[i] = dst;
                allocatedMask |= 1u << i;
                dst.filterMode = FilterMode.Bilinear;

                float invW = 1f / (float)curSrc.width;
                float invH = 1f / (float)curSrc.height;
                MaterialPropertyBlock? samplingProp = triBlit ? __instance.GetSamplingProp() : null;

                if (intensityCurve != null && !curveApplied)
                {
                    intensityCurve.StoreK();
                    float maxVal = hdr ? 2f : 1f;
                    if (triBlit)
                    {
                        samplingProp!.SetFloat(UltimateBloom._curveExposure, intensityCurve.GetExposure());
                        samplingProp.SetFloat(UltimateBloom._k, intensityCurve.m_k);
                        samplingProp.SetFloat(UltimateBloom._crossover, intensityCurve.m_CrossOverPoint);
                        samplingProp.SetVector(UltimateBloom._toe, intensityCurve.m_ToeCoef);
                        samplingProp.SetVector(UltimateBloom._shoulder, intensityCurve.m_ShoulderCoef);
                        samplingProp.SetFloat(UltimateBloom._maxValue, maxVal);
                    }
                    else
                    {
                        Material mat = __instance.m_SamplingMaterial;
                        mat.SetFloat(UltimateBloom._curveExposure, intensityCurve.GetExposure());
                        mat.SetFloat(UltimateBloom._k, intensityCurve.m_k);
                        mat.SetFloat(UltimateBloom._crossover, intensityCurve.m_CrossOverPoint);
                        mat.SetVector(UltimateBloom._toe, intensityCurve.m_ToeCoef);
                        mat.SetVector(UltimateBloom._shoulder, intensityCurve.m_ShoulderCoef);
                        mat.SetFloat(UltimateBloom._maxValue, maxVal);
                    }

                    __instance.RenderSimple(
                        curSrc,
                        dst,
                        invW,
                        invH,
                        temporal ? UltimateBloom.SimpleSampleCount.ThirteenTemporalCurve : UltimateBloom.SimpleSampleCount.FourCurve,
                        samplingProp);
                    curveApplied = true;
                }
                else
                {
                    __instance.RenderSimple(
                        curSrc,
                        dst,
                        invW,
                        invH,
                        temporal ? UltimateBloom.SimpleSampleCount.ThirteenTemporal : UltimateBloom.SimpleSampleCount.Four,
                        samplingProp);
                }

                curSrc = dst;
            }

            return false;
        }
        catch (Exception ex)
        {
            if (allocatedMask != 0)
            {
                for (int k = 0; k < destinations.Length; k++)
                {
                    if ((allocatedMask & (1u << k)) != 0)
                    {
                        RenderTexture? rt = destinations[k];
                        destinations[k] = null!;
                        if (rt != null)
                            RenderTexture.ReleaseTemporary(rt);
                    }
                }
            }
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "UltimateBloom.CachedDownsample");
            return true;
        }
    }

    private static bool BloomCachedUpsamplePrefix(
        UltimateBloom __instance,
        RenderTexture[] sources,
        RenderTexture[] destinations,
        int originalWidth,
        int originalHeight,
        UltimateBloom.BlurSampleCount upsamplingCount)
    {
        if (!IsFeatureActive() || !IsUnityAlive(__instance) || destinations == null || destinations.Length > 16)
            return true;

        RenderTexture[]? upSamples = __instance.m_UpSamples;
        if (upSamples == null || upSamples.Length < destinations.Length)
            return true;

        uint allocatedMask = 0;
        try
        {
            RenderTexture? accum = null;
            for (int i = 0; i < upSamples.Length; i++)
                upSamples[i] = null!;

            bool directUp = __instance.m_DirectUpsample;
            bool triBlit = __instance.useTriangleBlit;
            bool[] usages = __instance.m_BloomUsages;
            Color[] colors = __instance.m_BloomColors;
            float[] intensities = __instance.m_BloomIntensities;
            RenderTexture[] downSamples = __instance.m_DownSamples;
            RenderTextureFormat fmt = __instance.m_Format;
            int downCountMinus1 = __instance.m_DownscaleCount - 1;

            for (int level = destinations.Length - 1; level >= 0; level--)
            {
                bool used = usages[level];
                if (used || !directUp)
                {
                    int div = 1 << level;
                    RenderTexture rt = RenderTexture.GetTemporary(Math.Max(1, originalWidth / div), Math.Max(1, originalHeight / div), 0, fmt);
                    upSamples[level] = rt;
                    allocatedMask |= 1u << level;
                    rt.filterMode = FilterMode.Bilinear;
                }

                if (used)
                {
                    RenderTexture srcLevel = sources[level];
                    __instance.GaussianBlurSeparate(
                        downSamples[level],
                        upSamples[level],
                        1f / (float)srcLevel.width,
                        1f / (float)srcLevel.height,
                        accum,
                        upsamplingCount,
                        colors[level],
                        intensities[level],
                        triBlit ? __instance.GetSamplingProp() : null);
                }
                else if (level < downCountMinus1)
                {
                    if (!directUp)
                    {
                        RenderTexture upRt = upSamples[level];
                        __instance.RenderSimple(
                            accum,
                            upRt,
                            1f / (float)upRt.width,
                            1f / (float)upRt.height,
                            UltimateBloom.SimpleSampleCount.Four,
                            triBlit ? __instance.GetSamplingProp() : null);
                    }
                }
                else if (triBlit)
                {
                    __instance._cmdBuf.BlitFullscreenTriangle(Texture2D.blackTexture, upSamples[level]);
                }
                else
                {
                    Graphics.Blit(Texture2D.blackTexture, upSamples[level]);
                }

                if (used || !directUp)
                    accum = upSamples[level];
            }

            __instance.m_LastBloomUpsample = accum;
            return false;
        }
        catch (Exception ex)
        {
            if (allocatedMask != 0)
            {
                for (int k = 0; k < destinations.Length; k++)
                {
                    if ((allocatedMask & (1u << k)) != 0)
                    {
                        RenderTexture? rt = upSamples[k];
                        upSamples[k] = null!;
                        if (rt != null)
                            RenderTexture.ReleaseTemporary(rt);
                    }
                }
            }
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, "UltimateBloom.CachedUpsample");
            return true;
        }
    }
}
