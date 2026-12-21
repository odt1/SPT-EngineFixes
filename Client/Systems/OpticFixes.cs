using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using Diz.DependencyManager;
using Diz.Resources;
using EFT;
using EFT.Animations;
using EFT.AssetsManager;
using EFT.CameraControl;
using EFT.InventoryLogic;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace EngineFixes.Systems;

/// <summary>
/// Clean-room, lossless optic and scope rendering fixes derived directly from EFT 0.16.9.40743
/// and Unity.Postprocessing.Runtime:
/// 1. D1 (Settings.FixOpticScopeRendering): Prevents ProceduralWeaponAnimation.method_1() from
///    leaving OpticSight (and therefore BaseOpticCamera) enabled while aiming through a 1x
///    backup iron/reflex sight on an integrated hybrid scope (e.g. Elcan SpecterDR, NcSTAR ADO,
///    G36 HKV, AUG StG77), while preserving standalone optic/thermal/rangefinder prefabs whose
///    ScopeTransform is not mod_aim_camera (AGS-30 PAG-17, T-12W, Ranger 1500) and always-on
///    camera-plane optics (MP-155 Ultima, T-12W). Scoped strictly to the local player so FIKA
///    peers, bots, and Spectator/FreeCam are unaffected.
/// 2. D2 (Settings.FixOpticScopeRendering): Fixes vanilla SSAA.DisableCollimatorRenderer(int)
///    calling _prop.SetLensRenderer(null, null, null) instead of _prop.SetLensCollimator(null),
///    which wiped the active magnified scope lens and caused black lenses when a collimator
///    disabled. Hooks both delegate-bound CameraManager.OpticCameraManagerOnCollimatorDisabled
///    (immune to Mono JIT inlining of the 31-byte SSAA wrapper) and SSAA.DisableCollimatorRenderer.
/// 3. D3 (Settings.FastOpticDepthPrepass): Replaces heavy multi-pass PBR weapon/sight/hand
///    materials (and vanilla renderer.material cloning) in SSAAPropagator's Stub DEPTH_PREPASS
///    with a single shared 1-pass depth-only shader (Custom/DepthWriter with opaque 1-pass
///    fallbacks), keeping identical depth occlusion, cutout fidelity, and full compatibility
///    with FuckTheseOptics and ScopeGlassplay (SSAAPropagator.FillCommandBuffer is untouched).
/// 4. D4 (Settings.FixOpticScopeRendering): Fixes broken vanilla scope prefabs shipped with
///    OpticSight.enabled == true (e.g. scope_30mm_march_f_shorty_1_8x24.bundle) that hijack
///    BaseOpticCamera(Clone) permanently when spawned as loose loot or on AI weapons and spam
///    ScopeZoomHandler.get_MinFov() NullReferenceExceptions every frame. Disables rogue
///    OpticSight components at pool creation (SightModVisualControllers.Init, mirroring
///    WeaponModPoolObject.ReturnToPool) and guards OpticSight.OnEnable against loose-loot,
///    unmounted weapon-mod, AI-owned, and uninitialized adjustable optics without touching
///    valid local-player optics, standalone optics, or FIKA Spectator.
/// </summary>
internal static class OpticFixes
{
    internal const string DerpGuid = "com.Shibatsu.DynamicExternalResolution";
    internal const string FtfxGuid = "com.rootdarkarchon.fuckthesefx";
    internal const string ReflectSixGuid = "com.matsix.reflectsix";

    private const string PrimaryDepthShaderName = "Custom/DepthWriter";
    private const string InternalColoredShaderName = "Hidden/Internal-Colored";
    private const string ShadersBundleKey = "shaders";

    // Verified 1-pass, ZWrite On, ZTest LEqual, Cull Back candidates (never ZTest Always / Cull Off).
    private static readonly string[] DepthShaderCandidates =
    {
        PrimaryDepthShaderName,    // Dedicated 1-pass ColorMask 0 depth writer in EFT "shaders" bundle
        InternalColoredShaderName, // Built-in 1-pass shader configured explicitly for opaque depth
        "Unlit/Color2",            // 1-pass opaque unlit shader in EFT "shaders" bundle
        "Unlit/Color",             // Built-in 1-pass opaque unlit shader
    };

    private static readonly int PropZWrite = Shader.PropertyToID("_ZWrite");
    private static readonly int PropZTest = Shader.PropertyToID("_ZTest");
    private static readonly int PropCull = Shader.PropertyToID("_Cull");
    private static readonly int PropSrcBlend = Shader.PropertyToID("_SrcBlend");
    private static readonly int PropDstBlend = Shader.PropertyToID("_DstBlend");
    private static readonly int PropZBias = Shader.PropertyToID("_ZBias");
    private static readonly int PropReflectionIntensity = Shader.PropertyToID("_ReflectionIntensity");

    // Weakly tracked SSAAPropagator instances so raid teardown never retains strong camera/component refs.
    private static readonly List<WeakReference<SSAAPropagator>> TrackedPropagators = new(4);

    // Unity.Postprocessing.Runtime.dll is not publicized; bind private SSAA / SSAAPropagator fields via FieldRef.
    private static AccessTools.FieldRef<SSAA, int>? _ssaaObjectIdRef;
    private static AccessTools.FieldRef<SSAA, Renderer?>? _ssaaCollimatorRendererRef;
    private static AccessTools.FieldRef<SSAA, SSAAPropagator?>? _ssaaPropRef;

    private static AccessTools.FieldRef<SSAAPropagator, Renderer?>? _propOpticLensRendererRef;
    private static AccessTools.FieldRef<SSAAPropagator, Material?>? _propOpticLensMaterialRef;
    private static AccessTools.FieldRef<SSAAPropagator, Renderer?[]?>? _propSightRenderersRef;
    private static AccessTools.FieldRef<SSAAPropagator, Material?[]?>? _propSightMaterialsRef;
    private static AccessTools.FieldRef<SSAAPropagator, Renderer?[]?>? _propOtherRenderersRef;
    private static AccessTools.FieldRef<SSAAPropagator, Material?[]?>? _propOtherMaterialsRef;
    private static AccessTools.FieldRef<SSAAPropagator, Renderer?>? _propCollimatorRendererRef;
    private static AccessTools.FieldRef<ScopeZoomHandler, IAdjustableOpticData?>? _zoomAdjustableDataRef;

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static volatile bool _active;

    // Live toggle transition tracking
    private static bool _lastFixOpticGate;
    private static bool _lastFastPrepassGate;
    private static bool _lastDisableOpticSsrGate;
    private static bool _opticSsrSuppressedOnCam;
    private static bool _suppressedBackupOptic;
    private static int _lootLayer = -2;
    private static OpticSight? _suppressingOnDisable;
    private static bool _loggedRogueOpticBlock;

    // D3 shared depth-prepass material state
    private static Material? _depthMaterial;
    private static string? _resolvedShaderName;
    private static string? _loggedShaderName;
    private static bool _usingFallbackMaterial;
    private static bool _loggedShaderFailure;

    // D5 BaseOpticCamera SSR suppression state (yields automatically if FTFX or ReflectSix Optic SSR is ON)
    private static bool _chainloaderComplete;
    private static bool _ftfxConfigResolved;
    private static WeakReference<BaseUnityPlugin>? _ftfxPluginRef;
    private static Func<bool>? _ftfxIsAbBypassedGetter;
    private static ConfigEntry<bool>? _ftfxSsrEnabledEntry;
    private static ConfigEntry<bool>? _ftfxOpticSsrEnabledEntry;
    private static bool _reflectSixConfigResolved;
    private static WeakReference<BaseUnityPlugin>? _reflectSixPluginRef;
    private static ConfigEntry<bool>? _reflectSixEnabledEntry;
    private static ConfigEntry<bool>? _reflectSixScopeReflEntry;
    public static long OpticSsrSkips;

    internal static void NotifyChainloaderComplete()
    {
        _chainloaderComplete = true;
    }

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized || RuntimeGate.IsHeadless)
            return;

        _initialized = true;
        _active = true;
        _log = log;
        _lastFixOpticGate = false;
        _lastFastPrepassGate = false;
        _lastDisableOpticSsrGate = false;
        _opticSsrSuppressedOnCam = false;
        _suppressedBackupOptic = false;

        DetectDerpOverlap(out bool yieldOpticScopeRendering, out bool yieldOpticDepthPrepass, out bool yieldOpticSsr);

        int installedHooks = 0;
        if (yieldOpticScopeRendering)
        {
            RuntimeGate.MarkUnavailable(Settings.FixOpticScopeRendering, "yielded to DERP");
        }
        else
        {
            installedHooks += InitOpticScopeRenderingHooks(harmony);
        }

        if (yieldOpticDepthPrepass)
        {
            RuntimeGate.MarkUnavailable(Settings.FastOpticDepthPrepass, "yielded to DERP");
        }
        else
        {
            installedHooks += InitOpticDepthPrepassHooks(harmony);
        }

        if (yieldOpticSsr)
        {
            RuntimeGate.MarkUnavailable(Settings.DisableOpticSsr, "yielded to DERP");
        }
        else
        {
            _chainloaderComplete = false;
            _ftfxConfigResolved = false;
            _reflectSixConfigResolved = false;
            installedHooks += InitOpticSsrHooks(harmony);
        }

        if (installedHooks > 0 && Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value)
        {
            log.LogInfo($"[OpticFixes] Installed {installedHooks} optic rendering and depth prepass hooks.");
        }
    }

    private static void DetectDerpOverlap(
        out bool yieldOpticScopeRendering,
        out bool yieldOpticDepthPrepass,
        out bool yieldOpticSsr)
    {
        yieldOpticScopeRendering = false;
        yieldOpticDepthPrepass = false;
        yieldOpticSsr = false;

        if (!Chainloader.PluginInfos.TryGetValue(DerpGuid, out PluginInfo? derpInfo))
            return;

        Assembly? derpAsm = derpInfo?.Instance?.GetType().Assembly;
        if (derpAsm == null)
            return;

        Type?[]? types;
        try
        {
            types = derpAsm.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types;
        }
        catch
        {
            return;
        }

        if (types == null)
            return;

        for (int i = 0; i < types.Length; i++)
        {
            Type? type = types[i];
            if (type == null)
                continue;

            string name = type.Name;
            if (string.Equals(name, "ProceduralWeaponAnimationOpticFixPatch", StringComparison.Ordinal)
                || string.Equals(name, "OpticAndRtCachePatches", StringComparison.Ordinal))
            {
                yieldOpticScopeRendering = true;
            }
            else if (string.Equals(name, "ScopeDepthPrepassPatch", StringComparison.Ordinal)
                || string.Equals(name, "ScopeDepthPrepassPatches", StringComparison.Ordinal))
            {
                yieldOpticDepthPrepass = true;
            }
            else if (string.Equals(name, "ScreenSpaceReflectionsOpticPatch", StringComparison.Ordinal))
            {
                yieldOpticSsr = true;
            }
        }
    }

    public static void Apply()
    {
        if (!_initialized || !_active || RuntimeGate.IsHeadless)
            return;

        bool nowFixOptic = RuntimeGate.GateFixOpticScopeRendering;
        if (nowFixOptic != _lastFixOpticGate)
        {
            _lastFixOpticGate = nowFixOptic;
            // On OFF transition, restore any backup-suppressed OpticSight to vanilla state;
            // on ON transition, immediately suppress a hidden backup optic or release a
            // hijacked loose-loot/uninitialized optic camera.
            if (nowFixOptic)
            {
                ReleaseRogueActiveOpticSafe();
            }
            if (nowFixOptic || _suppressedBackupOptic)
            {
                RefreshLocalPlayerOpticStateSafe();
                if (!nowFixOptic)
                    _suppressedBackupOptic = false;
            }
        }

        bool nowFastPrepass = RuntimeGate.GateFastOpticDepthPrepass;
        if (nowFastPrepass != _lastFastPrepassGate)
        {
            _lastFastPrepassGate = nowFastPrepass;
            if (nowFastPrepass)
            {
                TryRefreshActiveOpticSafe();
            }
            else
            {
                RestoreAllTrackedPropagatorsSafe();
            }
        }

        bool nowDisableOpticSsr = RuntimeGate.GateDisableOpticSsr;
        if (nowDisableOpticSsr != _lastDisableOpticSsrGate)
        {
            _lastDisableOpticSsrGate = nowDisableOpticSsr;
            if (nowDisableOpticSsr)
            {
                Camera? opticCam = CameraManager.Exist ? CameraManager.Instance?.OpticCameraManager?.Camera : null;
                if (opticCam != null && !IsFtfxOpticSsrActive() && !IsReflectSixOpticSsrActive(opticCam))
                    ReleaseOpticSsrResourcesSafe();
            }
            else
            {
                _opticSsrSuppressedOnCam = false;
                ResetOpticSsrHistorySafe();
            }
        }
    }

    public static void OnRaidEnd()
    {
        _suppressedBackupOptic = false;
        _suppressingOnDisable = null;
        _opticSsrSuppressedOnCam = false;
        if (_depthMaterial != null)
        {
            SweepTrackedMaterialReferences(_depthMaterial, replacement: null);
        }
        // Drop all weak propagator references on world/raid teardown so zero scene objects are retained.
        TrackedPropagators.Clear();
    }

    public static void Shutdown()
    {
        // Flip _active off first so any refresh calls below execute unmodified vanilla methods
        // even before Harmony.UnpatchSelf() runs during Plugin.OnDestroy().
        _active = false;

        if (_suppressedBackupOptic)
        {
            RefreshLocalPlayerOpticStateSafe();
            _suppressedBackupOptic = false;
        }

        if (_depthMaterial != null)
        {
            RestoreAllTrackedPropagatorsSafe();
            try
            {
                UnityEngine.Object.DestroyImmediate(_depthMaterial);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[OpticFixes] Failed to destroy depth prepass material: {ex.Message}");
            }
            _depthMaterial = null;
        }

        if (_opticSsrSuppressedOnCam)
        {
            _opticSsrSuppressedOnCam = false;
            ResetOpticSsrHistorySafe();
        }

        TrackedPropagators.Clear();
        _lastFixOpticGate = false;
        _lastFastPrepassGate = false;
        _lastDisableOpticSsrGate = false;
        _resolvedShaderName = null;
        _loggedShaderName = null;
        _usingFallbackMaterial = false;
        _loggedShaderFailure = false;
        _ssaaObjectIdRef = null;
        _ssaaCollimatorRendererRef = null;
        _ssaaPropRef = null;
        _propOpticLensRendererRef = null;
        _propOpticLensMaterialRef = null;
        _propSightRenderersRef = null;
        _propSightMaterialsRef = null;
        _propOtherRenderersRef = null;
        _propOtherMaterialsRef = null;
        _propCollimatorRendererRef = null;
        _zoomAdjustableDataRef = null;
        _lootLayer = -2;
        _suppressingOnDisable = null;
        _loggedRogueOpticBlock = false;
        _chainloaderComplete = false;
        _ftfxConfigResolved = false;
        _ftfxPluginRef = null;
        _ftfxIsAbBypassedGetter = null;
        _ftfxSsrEnabledEntry = null;
        _ftfxOpticSsrEnabledEntry = null;
        _reflectSixConfigResolved = false;
        _reflectSixPluginRef = null;
        _reflectSixEnabledEntry = null;
        _reflectSixScopeReflEntry = null;
        _initialized = false;
        _log = null;
    }

    // =========================================================================
    // Initialization (isolated per setting so one failure never disables the other)
    // =========================================================================

    private static int InitOpticScopeRenderingHooks(Harmony harmony)
    {
        try
        {
            // Resolve every target and FieldRef first so a mismatch patches nothing.
            MethodInfo pwaMethod1 = AccessTools.Method(
                typeof(ProceduralWeaponAnimation),
                nameof(ProceduralWeaponAnimation.method_1),
                Type.EmptyTypes)
                ?? throw new MissingMethodException(typeof(ProceduralWeaponAnimation).FullName, nameof(ProceduralWeaponAnimation.method_1));

            MethodInfo cmCollimatorDisabled = AccessTools.Method(
                typeof(CameraManager),
                nameof(CameraManager.OpticCameraManagerOnCollimatorDisabled),
                new[] { typeof(CollimatorSight) })
                ?? throw new MissingMethodException(typeof(CameraManager).FullName, nameof(CameraManager.OpticCameraManagerOnCollimatorDisabled));

            MethodInfo ssaaDisableCollimator = AccessTools.Method(
                typeof(SSAA),
                nameof(SSAA.DisableCollimatorRenderer),
                new[] { typeof(int) })
                ?? throw new MissingMethodException(typeof(SSAA).FullName, nameof(SSAA.DisableCollimatorRenderer));

            MethodInfo sightModInit = AccessTools.Method(
                typeof(SightModVisualControllers),
                nameof(SightModVisualControllers.Init),
                Type.EmptyTypes)
                ?? throw new MissingMethodException(typeof(SightModVisualControllers).FullName, nameof(SightModVisualControllers.Init));

            MethodInfo opticSightOnEnable = AccessTools.Method(
                typeof(OpticSight),
                nameof(OpticSight.OnEnable),
                Type.EmptyTypes)
                ?? throw new MissingMethodException(typeof(OpticSight).FullName, nameof(OpticSight.OnEnable));

            MethodInfo opticSightOnDisable = AccessTools.Method(
                typeof(OpticSight),
                nameof(OpticSight.OnDisable),
                Type.EmptyTypes)
                ?? throw new MissingMethodException(typeof(OpticSight).FullName, nameof(OpticSight.OnDisable));

            _ssaaObjectIdRef = BindField<SSAA, int>("_objectId");
            _ssaaCollimatorRendererRef = BindField<SSAA, Renderer?>("_collimatorRenderer");
            _ssaaPropRef ??= BindField<SSAA, SSAAPropagator?>("_prop");
            _zoomAdjustableDataRef = BindField<ScopeZoomHandler, IAdjustableOpticData?>("_adjustableOpticData");

            PatchPrefix(harmony, pwaMethod1, nameof(PwaMethod1Prefix));
            PatchPrefix(harmony, cmCollimatorDisabled, nameof(CameraManagerCollimatorDisabledPrefix));
            PatchPrefix(harmony, ssaaDisableCollimator, nameof(SsaaDisableCollimatorRendererPrefix));
            PatchPostfix(harmony, sightModInit, nameof(SightModVisualControllersInitPostfix));
            PatchPrefix(harmony, opticSightOnEnable, nameof(OpticSightOnEnablePrefix));
            PatchPrefix(harmony, opticSightOnDisable, nameof(OpticSightOnDisablePrefix));
            return 6;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixOpticScopeRendering, ex, nameof(InitOpticScopeRenderingHooks));
            return 0;
        }
    }

    private static int InitOpticDepthPrepassHooks(Harmony harmony)
    {
        try
        {
            MethodInfo setLensRenderer = AccessTools.Method(
                typeof(SSAAPropagator),
                nameof(SSAAPropagator.SetLensRenderer),
                new[] { typeof(Renderer), typeof(Renderer[]), typeof(Renderer[]) })
                ?? throw new MissingMethodException(typeof(SSAAPropagator).FullName, nameof(SSAAPropagator.SetLensRenderer));

            _ssaaPropRef ??= BindField<SSAA, SSAAPropagator?>("_prop");
            _propOpticLensRendererRef = BindField<SSAAPropagator, Renderer?>("_opticLensRenderer");
            _propOpticLensMaterialRef = BindField<SSAAPropagator, Material?>("_opticLensMaterial");
            _propSightRenderersRef = BindField<SSAAPropagator, Renderer?[]?>("_sightNonLensRenderers");
            _propSightMaterialsRef = BindField<SSAAPropagator, Material?[]?>("_sightNonLensRenderersMaterials");
            _propOtherRenderersRef = BindField<SSAAPropagator, Renderer?[]?>("_otherWeaponRenderers");
            _propOtherMaterialsRef = BindField<SSAAPropagator, Material?[]?>("_otherWeaponRenderersMaterials");
            _propCollimatorRendererRef = BindField<SSAAPropagator, Renderer?>("_collimatorRenderer");

            PatchPrefix(harmony, setLensRenderer, nameof(SsaaPropagatorSetLensRendererPrefix));
            return 1;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastOpticDepthPrepass, ex, nameof(InitOpticDepthPrepassHooks));
            return 0;
        }
    }

    private static void EnsureFtfxSsrConfigResolved()
    {
        if (_ftfxConfigResolved)
            return;

        if (!Chainloader.PluginInfos.TryGetValue(FtfxGuid, out PluginInfo? ftfxInfo))
        {
            if (_chainloaderComplete)
                _ftfxConfigResolved = true;
            return;
        }

        // Wait until FTFX's Awake() has constructed its Config and bound its SSR entries if
        // EngineFixes loaded earlier; latch permanently only after Plugin.Start() confirms
        // BepInEx Chainloader has finished Awake() for all plugins.
        BaseUnityPlugin? inst = ftfxInfo?.Instance;
        if (inst == null || inst.Config == null)
            return;

        try
        {
            ConfigFile cfg = inst.Config;
            bool gotEnabled = cfg.TryGetEntry(new ConfigDefinition("4. Stochastic GGX SSR", "Enabled"), out _ftfxSsrEnabledEntry);
            bool gotOptic = cfg.TryGetEntry(new ConfigDefinition("4. Stochastic GGX SSR", "Optic SSR enabled"), out _ftfxOpticSsrEnabledEntry);
            if ((!gotEnabled || !gotOptic) && !_chainloaderComplete)
                return;

            _ftfxPluginRef = new WeakReference<BaseUnityPlugin>(inst);
            PropertyInfo? abProp = AccessTools.Property(inst.GetType(), "IsAbBypassed");
            if (abProp != null && abProp.PropertyType == typeof(bool) && abProp.GetMethod != null)
            {
                MethodInfo getter = abProp.GetMethod;
                _ftfxIsAbBypassedGetter = getter.IsStatic
                    ? (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getter)
                    : () => _ftfxPluginRef != null && _ftfxPluginRef.TryGetTarget(out BaseUnityPlugin? p) && p != null && (bool)getter.Invoke(p, null);
            }
            _ftfxConfigResolved = true;
        }
        catch
        {
            _ftfxSsrEnabledEntry = null;
            _ftfxOpticSsrEnabledEntry = null;
            _ftfxIsAbBypassedGetter = null;
            _ftfxConfigResolved = _chainloaderComplete;
        }
    }

    private static bool IsFtfxOpticSsrActive()
    {
        EnsureFtfxSsrConfigResolved();
        if (_ftfxSsrEnabledEntry == null || !_ftfxSsrEnabledEntry.Value
            || _ftfxOpticSsrEnabledEntry == null || !_ftfxOpticSsrEnabledEntry.Value)
        {
            return false;
        }

        if (_ftfxPluginRef != null)
        {
            if (!_ftfxPluginRef.TryGetTarget(out BaseUnityPlugin? inst) || inst == null || !inst.enabled)
                return false;
        }

        if (_ftfxIsAbBypassedGetter != null)
        {
            try
            {
                if (_ftfxIsAbBypassedGetter())
                    return false;
            }
            catch { }
        }

        return true;
    }

    private static void EnsureReflectSixConfigResolved()
    {
        if (_reflectSixConfigResolved)
            return;

        if (!Chainloader.PluginInfos.TryGetValue(ReflectSixGuid, out PluginInfo? rsInfo))
        {
            if (_chainloaderComplete)
                _reflectSixConfigResolved = true;
            return;
        }

        // Wait until ReflectSix's Awake() binds its General config entries if EngineFixes loaded earlier;
        // latch permanently only after Plugin.Start() confirms BepInEx Chainloader has finished Awake().
        BaseUnityPlugin? inst = rsInfo?.Instance;
        if (inst == null || inst.Config == null)
            return;

        try
        {
            ConfigFile cfg = inst.Config;
            bool gotEnabled = cfg.TryGetEntry(new ConfigDefinition("General", "Enabled"), out _reflectSixEnabledEntry);
            bool gotScope = cfg.TryGetEntry(new ConfigDefinition("General", "Reflections In Scopes"), out _reflectSixScopeReflEntry);
            if ((!gotEnabled || !gotScope) && !_chainloaderComplete)
                return;

            _reflectSixPluginRef = new WeakReference<BaseUnityPlugin>(inst);
            _reflectSixConfigResolved = true;
        }
        catch
        {
            _reflectSixEnabledEntry = null;
            _reflectSixScopeReflEntry = null;
            _reflectSixPluginRef = null;
            _reflectSixConfigResolved = _chainloaderComplete;
        }
    }

    /// <summary>
    /// Mirrors ReflectSix's SsrRenderer.ScopeActive(cam): yields whenever ReflectSix is enabled
    /// with "Reflections In Scopes" ON and the optic camera is not running an active ThermalVision,
    /// so AmbientLightInitAmbientBufferPrefix never under-draws cubemap reflection against
    /// ReflectSix's _SsrGameReflInt subtraction.
    /// </summary>
    private static bool IsReflectSixOpticSsrActive(Camera? opticCam)
    {
        EnsureReflectSixConfigResolved();
        if (_reflectSixEnabledEntry == null || !_reflectSixEnabledEntry.Value
            || _reflectSixScopeReflEntry == null || !_reflectSixScopeReflEntry.Value)
        {
            return false;
        }

        if (_reflectSixPluginRef != null)
        {
            if (!_reflectSixPluginRef.TryGetTarget(out BaseUnityPlugin? inst) || inst == null || !inst.enabled)
                return false;
        }

        if (opticCam == null)
            return true;

        OpticCameraManager? ocm = CameraManager.Exist ? CameraManager.Instance?.OpticCameraManager : null;
        ThermalVision? tv = ocm != null && ReferenceEquals(opticCam, ocm.Camera)
            ? ocm._thermalVision
            : opticCam.GetComponent<ThermalVision>();

        // ReflectSix skips thermal sights (tv != null && tv.enabled && tv.On), allowing DisableOpticSsr there.
        return tv == null || !tv.enabled || !tv.On;
    }

    private static readonly AccessTools.FieldRef<PostProcessBundle, PostProcessEffectRenderer>? BundleRendererRef =
        BindBundleRendererRef();

    private static AccessTools.FieldRef<PostProcessBundle, PostProcessEffectRenderer>? BindBundleRendererRef()
    {
        try { return AccessTools.FieldRefAccess<PostProcessBundle, PostProcessEffectRenderer>("m_Renderer"); }
        catch { return null; }
    }

    private static PostProcessEffectRenderer? GetOpticSsrRendererSafe()
    {
        if (BundleRendererRef == null || !CameraManager.Exist)
            return null;

        Camera? opticCam = CameraManager.Instance?.OpticCameraManager?.Camera;
        if (opticCam == null)
            return null;

        PostProcessLayer? layer = opticCam.GetComponent<PostProcessLayer>();
        if (layer == null)
            return null;

        PostProcessBundle? bundle = layer.GetBundle<ScreenSpaceReflections>();
        return bundle != null ? BundleRendererRef(bundle) : null;
    }

    private static void ReleaseOpticSsrResourcesSafe()
    {
        try
        {
            PostProcessEffectRenderer? renderer = GetOpticSsrRendererSafe();
            if (renderer != null)
            {
                renderer.Release();
                renderer.ResetHistory();
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[OpticFixes] ReleaseOpticSsrResources failed: {ex.Message}");
        }
    }

    private static void ResetOpticSsrHistorySafe()
    {
        try
        {
            PostProcessEffectRenderer? renderer = GetOpticSsrRendererSafe();
            renderer?.ResetHistory();
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[OpticFixes] ResetOpticSsrHistory failed: {ex.Message}");
        }
    }

    private static int InitOpticSsrHooks(Harmony harmony)
    {
        try
        {
            MethodInfo? mIsEnabled = AccessTools.Method(
                typeof(ScreenSpaceReflections),
                nameof(ScreenSpaceReflections.IsEnabledAndSupported),
                new[] { typeof(PostProcessRenderContext) });
            MethodInfo? mInitAmbient = AccessTools.Method(
                typeof(AmbientLight),
                nameof(AmbientLight.InitAmbientBuffer),
                new[] { typeof(AmbientLight.CamSettings), typeof(Camera) });
            if (mIsEnabled == null || mInitAmbient == null)
            {
                RuntimeGate.MarkUnavailable(Settings.DisableOpticSsr, "disabled: ScreenSpaceReflections or AmbientLight target missing");
                return 0;
            }

            MethodInfo ssrPrefix = AccessTools.Method(typeof(OpticFixes), nameof(ScreenSpaceReflectionsIsEnabledPrefix))
                ?? throw new MissingMethodException(typeof(OpticFixes).FullName, nameof(ScreenSpaceReflectionsIsEnabledPrefix));
            MethodInfo ambPrefix = AccessTools.Method(typeof(OpticFixes), nameof(AmbientLightInitAmbientBufferPrefix))
                ?? throw new MissingMethodException(typeof(OpticFixes).FullName, nameof(AmbientLightInitAmbientBufferPrefix));
            MethodInfo ambFinalizer = AccessTools.Method(typeof(OpticFixes), nameof(AmbientLightInitAmbientBufferFinalizer))
                ?? throw new MissingMethodException(typeof(OpticFixes).FullName, nameof(AmbientLightInitAmbientBufferFinalizer));

            harmony.Patch(mIsEnabled, prefix: new HarmonyMethod(ssrPrefix) { priority = Priority.Last });
            harmony.Patch(mInitAmbient,
                prefix: new HarmonyMethod(ambPrefix) { priority = Priority.Last },
                finalizer: new HarmonyMethod(ambFinalizer) { priority = Priority.First });
            return 2;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.DisableOpticSsr, ex, nameof(InitOpticSsrHooks));
            return 0;
        }
    }

    // =========================================================================
    // D5: Disable vanilla ScreenSpaceReflections on BaseOpticCamera
    // =========================================================================

    private static bool ScreenSpaceReflectionsIsEnabledPrefix(
        ScreenSpaceReflections __instance,
        PostProcessRenderContext context,
        ref bool __result,
        bool __runOriginal)
    {
        if (!__runOriginal)
        {
            // A higher-priority mod (e.g. ReflectSix re-enabled mid-ADS) already took over this camera;
            // clear our prior suppression state once so re-enabling vanilla SSR later resets history cleanly.
            if (_opticSsrSuppressedOnCam)
            {
                try
                {
                    Camera? opticCam = CameraManager.Exist ? CameraManager.Instance?.OpticCameraManager?.Camera : null;
                    if (opticCam != null && context != null && ReferenceEquals(context.camera, opticCam))
                    {
                        _opticSsrSuppressedOnCam = false;
                        ResetOpticSsrHistorySafe();
                    }
                }
                catch
                {
                    _opticSsrSuppressedOnCam = false;
                }
            }
            return true;
        }

        if (!_active || !RuntimeGate.GateDisableOpticSsr)
            return true;

        try
        {
            if (__instance == null
                || __instance.enabled == null
                || !__instance.enabled.value
                || context == null
                || context.camera == null)
            {
                return true;
            }

            Camera? opticCam = CameraManager.Exist ? CameraManager.Instance?.OpticCameraManager?.Camera : null;
            bool isOpticCam = opticCam != null && ReferenceEquals(context.camera, opticCam);
            if (!isOpticCam)
                return true;

            bool ftfxOpticSsrActive = IsFtfxOpticSsrActive();
            bool reflectSixOpticSsrActive = IsReflectSixOpticSsrActive(opticCam);
            if (!OpticSightPolicy.ShouldDisableOpticSsr(isOpticCam, ftfxOpticSsrActive, reflectSixOpticSsrActive))
            {
                if (_opticSsrSuppressedOnCam)
                {
                    _opticSsrSuppressedOnCam = false;
                    ResetOpticSsrHistorySafe();
                }
                return true;
            }

            if (!_opticSsrSuppressedOnCam)
            {
                _opticSsrSuppressedOnCam = true;
                ReleaseOpticSsrResourcesSafe();
            }

            __result = false;
            OpticSsrSkips++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.DisableOpticSsr, ex, nameof(ScreenSpaceReflectionsIsEnabledPrefix));
            return true;
        }
    }

    /// <summary>
    /// Vanilla AmbientLight.method_3() writes _ReflectionIntensity = 1.0 (5x brighter than dry
    /// ReflectionIntensity = 0.2 and triggering the eq(1.0) branch in Hidden/WriteScreenAmbient)
    /// whenever the MAIN camera has SSR enabled, expecting vanilla ScreenSpaceReflections Pass 3
    /// Composite to replace/attenuate it. When DisableOpticSsr suppresses vanilla SSR strictly on
    /// BaseOpticCamera, record BaseOpticCamera's Custom Ambient CommandBuffer with vanilla's exact
    /// non-SSR reflection intensity formula so the scope matches native SSR-OFF exposure cleanly.
    /// </summary>
    private static void AmbientLightInitAmbientBufferPrefix(
        AmbientLight __instance,
        Camera currentCamera,
        ref float __state,
        bool __runOriginal)
    {
        __state = float.NaN;
        if (!__runOriginal || !_active || !RuntimeGate.GateDisableOpticSsr)
            return;

        try
        {
            if (__instance == null || currentCamera == null)
                return;

            Camera? opticCam = CameraManager.Exist ? CameraManager.Instance?.OpticCameraManager?.Camera : null;
            if (opticCam == null || !ReferenceEquals(currentCamera, opticCam))
                return;

            if (!OpticSightPolicy.ShouldDisableOpticSsr(
                isOpticCamera: true,
                IsFtfxOpticSsrActive(),
                IsReflectSixOpticSsrActive(opticCam)))
            {
                return;
            }

            MaterialPropertyBlock? block = __instance._screenAmbientBlock;
            if (block == null || !__instance.IsSSREnable)
                return;

            __state = block.GetFloat(PropReflectionIntensity);

            float wetMul = __instance._reflectionWettingFunc != null
                ? __instance._reflectionWettingFunc.Evaluate(RainController.Wetting)
                : 1f;
            float nonSsrIntensity = wetMul * __instance.ReflectionIntensity;
            // Guard against exact 1.0f sentinel checked by Hidden/WriteScreenAmbient (eq cb0[20].z, 1.0).
            if (Mathf.Approximately(nonSsrIntensity, 1f))
                nonSsrIntensity = 0.999f;

            block.SetFloat(PropReflectionIntensity, nonSsrIntensity);
        }
        catch (Exception ex)
        {
            __state = float.NaN;
            RuntimeGate.Fail(Settings.DisableOpticSsr, ex, nameof(AmbientLightInitAmbientBufferPrefix));
        }
    }

    private static Exception? AmbientLightInitAmbientBufferFinalizer(
        AmbientLight __instance,
        float __state,
        Exception? __exception)
    {
        if (!float.IsNaN(__state) && __instance != null)
        {
            MaterialPropertyBlock? block = __instance._screenAmbientBlock;
            if (block != null)
                block.SetFloat(PropReflectionIntensity, __state);
        }
        return __exception;
    }

    // =========================================================================
    // D1: Disable hidden BaseOpticCamera on hybrid 1x backup sights
    // =========================================================================

    private static bool PwaMethod1Prefix(ProceduralWeaponAnimation __instance, bool __runOriginal)
    {
        if (!__runOriginal || !_active || !RuntimeGate.GateFixOpticScopeRendering)
            return true;

        try
        {
            if (__instance == null || !IsLocalPlayerAnimation(__instance))
                return true;

            if (!__instance.FirstPersonPointOfView || !__instance.IsAiming)
            {
                _suppressedBackupOptic = false;
                return true;
            }

            if (__instance.HandsContainer == null
                || __instance.HandsContainer.WeaponRootAnim == null
                || __instance.ScopeAimTransforms == null
                || __instance.ScopeAimTransforms.Count == 0
                || __instance.AimIndex < 0)
            {
                return true;
            }

            List<ProceduralWeaponAnimation.SightNBone>? optics = __instance._optics;
            if (optics == null || optics.Count == 0)
                return true;

            ProceduralWeaponAnimation.SightNBone? currentScope = __instance.CurrentScope;
            if (currentScope == null || IsOpticBackedAimBone(__instance, currentScope))
            {
                _suppressedBackupOptic = false;
                return true;
            }

            // Vanilla method_1() matches by ScopePrefabCache without checking BoneRelatesToOptics,
            // so integrated hybrid sights (Elcan, NcSTAR ADO P4, AUG StG77, G36 HKV) leave OpticSight
            // enabled and keep rendering BaseOpticCamera while aiming through their 1x backup sight.
            // Mirror vanilla's two-pass loop: disable all non-camera-plane optic modes first, then
            // keep any CurrentModIgnoreOpticsForCameraPlane optic active (e.g. MP-155 Ultima, T-12W).
            bool suppressedAny = false;
            for (int i = 0; i < optics.Count; i++)
            {
                ScopePrefabCache? cache = optics[i]?.ScopePrefabCache;
                if (cache == null)
                    continue;

                int modeCount = cache.ModesCount;
                int activeModeId = cache.CurrentModeId;
                bool keepActiveSpecial = activeModeId >= 0
                    && activeModeId < modeCount
                    && cache.CurrentModIgnoreOpticsForCameraPlane;

                for (int mode = 0; mode < modeCount; mode++)
                {
                    if (keepActiveSpecial && mode == activeModeId)
                        continue;

                    OpticSight? opticSight = cache.GetOpticSight(mode);
                    if (opticSight == null)
                        continue;

                    if (opticSight.enabled)
                        opticSight.enabled = false;

                    SetLensFadeSafe(opticSight, isHide: true);
                    suppressedAny = true;
                }
            }

            for (int i = 0; i < optics.Count; i++)
            {
                ScopePrefabCache? cache = optics[i]?.ScopePrefabCache;
                if (cache == null)
                    continue;

                int modeCount = cache.ModesCount;
                int activeModeId = cache.CurrentModeId;
                if (activeModeId < 0 || activeModeId >= modeCount || !cache.CurrentModIgnoreOpticsForCameraPlane)
                    continue;

                OpticSight? specialSight = cache.CurrentModOpticSight;
                if (specialSight != null)
                {
                    if (!specialSight.enabled)
                        specialSight.enabled = true;

                    SetLensFadeSafe(specialSight, isHide: false);
                }
            }

            _suppressedBackupOptic = suppressedAny;
            return false;
        }
        catch (Exception ex)
        {
            _suppressedBackupOptic = false;
            RuntimeGate.Fail(Settings.FixOpticScopeRendering, ex, nameof(PwaMethod1Prefix));
            return true;
        }
    }

    /// <summary>
    /// Determines whether the currently active aim slot genuinely renders through an OpticSight.
    /// Standalone optic/thermal/rangefinder prefabs (AGS-30 PAG-17, Torrey Pines T-12W, Ranger 1500)
    /// point OpticSight.ScopeTransform at a child other than mod_aim_camera, leaving BoneRelatesToOptics
    /// false on their sole aim bone. A !BoneRelatesToOptics aim bone is classified as a 1x backup sight
    /// only when a sibling SightNBone sharing the exact same ScopePrefabCache owns BoneRelatesToOptics == true.
    /// </summary>
    internal static bool IsOpticBackedAimBone(
        ProceduralWeaponAnimation? pwa,
        ProceduralWeaponAnimation.SightNBone? scope)
    {
        if (scope == null)
            return false;

        ScopePrefabCache? cache = scope.ScopePrefabCache;
        if (cache == null)
            return false;

        int modeCount = cache.ModesCount;
        int modeId = cache.CurrentModeId;
        if (modeId < 0 || modeId >= modeCount || !cache.CurrentModHasOptics)
            return false;

        if (scope.BoneRelatesToOptics)
            return true;

        List<ProceduralWeaponAnimation.SightNBone>? aimTransforms = pwa != null ? pwa.ScopeAimTransforms : null;
        if (aimTransforms != null)
        {
            for (int i = 0; i < aimTransforms.Count; i++)
            {
                ProceduralWeaponAnimation.SightNBone? sibling = aimTransforms[i];
                if (sibling != null
                    && !ReferenceEquals(sibling, scope)
                    && ReferenceEquals(sibling.ScopePrefabCache, cache)
                    && sibling.BoneRelatesToOptics)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsLocalPlayerAnimation(ProceduralWeaponAnimation pwa)
    {
        ProceduralWeaponAnimation? localPwa = GetLocalPlayerPwa();
        return localPwa != null && ReferenceEquals(localPwa, pwa);
    }

    private static ProceduralWeaponAnimation? GetLocalPlayerPwa()
    {
        if (!Singleton<GameWorld>.Instantiated)
            return null;

        GameWorld? world = Singleton<GameWorld>.Instance;
        if (world == null)
            return null;

        Player? main = world.MainPlayer;
        if (main == null || !main.IsYourPlayer)
            return null;

        ProceduralWeaponAnimation? pwa = main.ProceduralWeaponAnimation;
        return pwa != null ? pwa : null;
    }

    private static void SetLensFadeSafe(OpticSight opticSight, bool isHide)
    {
        if (opticSight.LensRenderer != null && opticSight.LensRenderer.sharedMaterial != null)
        {
            opticSight.LensFade(isHide);
        }
    }

    private static void RefreshLocalPlayerOpticStateSafe()
    {
        try
        {
            ProceduralWeaponAnimation? pwa = GetLocalPlayerPwa();
            if (pwa == null
                || !pwa.isActiveAndEnabled
                || !pwa.FirstPersonPointOfView
                || pwa.HandsContainer == null
                || pwa.HandsContainer.WeaponRootAnim == null
                || pwa.ScopeAimTransforms == null
                || pwa.ScopeAimTransforms.Count == 0
                || pwa.AimIndex < 0
                || pwa._optics == null
                || pwa._optics.Count == 0)
            {
                return;
            }

            pwa.method_1();
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[OpticFixes] RefreshLocalPlayerOpticState failed: {ex.Message}");
        }
    }

    // =========================================================================
    // D2: Fix vanilla SSAA.DisableCollimatorRenderer black-lens bug
    // =========================================================================

    private static bool CameraManagerCollimatorDisabledPrefix(
        CameraManager __instance,
        CollimatorSight sight,
        bool __runOriginal)
    {
        if (!__runOriginal || !_active || !RuntimeGate.GateFixOpticScopeRendering)
            return true;

        try
        {
            if (__instance != null && __instance.SSAA != null && sight != null && sight.gameObject != null)
            {
                DisableCollimatorRendererFixed(__instance.SSAA, sight.gameObject.GetInstanceID());
            }
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixOpticScopeRendering, ex, nameof(CameraManagerCollimatorDisabledPrefix));
            return true;
        }
    }

    private static bool SsaaDisableCollimatorRendererPrefix(SSAA __instance, int objectId, bool __runOriginal)
    {
        if (!__runOriginal || !_active || !RuntimeGate.GateFixOpticScopeRendering)
            return true;

        try
        {
            if (__instance != null)
            {
                DisableCollimatorRendererFixed(__instance, objectId);
            }
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixOpticScopeRendering, ex, nameof(SsaaDisableCollimatorRendererPrefix));
            return true;
        }
    }

    private static void DisableCollimatorRendererFixed(SSAA ssaa, int objectId)
    {
        if (objectId != _ssaaObjectIdRef!(ssaa))
            return;

        _ssaaCollimatorRendererRef!(ssaa) = null;
        SSAAPropagator? prop = _ssaaPropRef!(ssaa);
        if (prop != null)
        {
            prop.SetLensCollimator(null);
        }
    }

    // =========================================================================
    // D4: Prevent broken scope prefabs (loose loot / unmounted / AI / uninit
    //     adjustable optics) from hijacking BaseOpticCamera and spamming NREs
    // =========================================================================

    private static int GetLootLayer()
    {
        if (_lootLayer == -2)
        {
            _lootLayer = LayerMask.NameToLayer("Loot");
        }
        return _lootLayer;
    }

    private static bool IsRogueOpticSight(OpticSight opticSight)
    {
        GameObject? go = opticSight.gameObject;
        if (go == null)
            return false;

        int lootLayer = GetLootLayer();
        bool isLootLayer = lootLayer >= 0 && go.layer == lootLayer;
        bool hasWeaponModPoolParent = go.GetComponentInParent<WeaponModPoolObject>() != null;
        bool hasWeaponPrefabParent = go.GetComponentInParent<WeaponPrefab>() != null;

        Player? ownerPlayer = go.GetComponentInParent<Player>();
        bool isNonLocalPlayerOwned = ownerPlayer != null && !ownerPlayer.IsYourPlayer;

        bool isAdjustableOptic = false;
        bool hasInitializedZoomHandler = true;
        if (opticSight.CameraData is ScopeSmoothCameraData smooth)
        {
            isAdjustableOptic = true;
            ScopeZoomHandler? zoomHandler = smooth.ScopeZoomHandler;
            hasInitializedZoomHandler = zoomHandler != null
                && _zoomAdjustableDataRef != null
                && _zoomAdjustableDataRef(zoomHandler) != null;
        }

        return OpticSightPolicy.ShouldBlockOpticSightEnable(
            isLootLayer,
            hasWeaponModPoolParent,
            hasWeaponPrefabParent,
            isNonLocalPlayerOwned,
            isAdjustableOptic,
            hasInitializedZoomHandler);
    }

    private static void DisableOpticSightQuietly(OpticSight opticSight)
    {
        if (!opticSight.enabled)
            return;

        OpticSight? prev = _suppressingOnDisable;
        _suppressingOnDisable = opticSight;
        try
        {
            opticSight.enabled = false;
        }
        finally
        {
            _suppressingOnDisable = prev;
        }
    }

    /// <summary>
    /// Mirrors WeaponModPoolObject.ReturnToPool() during initial pool creation:
    /// vanilla forgets to disable OpticSight components in OnCreatePoolObject, so prefabs
    /// shipped with OpticSight.enabled == true (such as scope_30mm_march_f_shorty_1_8x24)
    /// fire OpticSight.OnEnable() the instant a loose-loot or bot clone activates.
    /// </summary>
    private static void SightModVisualControllersInitPostfix(SightModVisualControllers __instance)
    {
        if (!_active || !RuntimeGate.GateFixOpticScopeRendering || __instance == null)
            return;

        try
        {
            GameObject? go = __instance.gameObject;
            if (go == null)
                return;

            OpticSight[]? sights = go.GetComponentsInChildren<OpticSight>(includeInactive: true);
            if (sights == null || sights.Length == 0)
                return;

            bool isInactiveInPool = !go.activeInHierarchy;
            OpticSight? activeSight = null;
            if (!isInactiveInPool && CameraManager.Exist)
            {
                activeSight = CameraManager.Instance?.OpticCameraManager?.CurrentOpticSight;
            }

            for (int i = 0; i < sights.Length; i++)
            {
                OpticSight? sight = sights[i];
                if (sight == null || !sight.enabled)
                    continue;

                if (isInactiveInPool)
                {
                    // Inactive pool clone: safe to disable unconditionally without firing OnDisable.
                    sight.enabled = false;
                }
                else if (sight != activeSight && IsRogueOpticSight(sight))
                {
                    DisableOpticSightQuietly(sight);
                }
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixOpticScopeRendering, ex, nameof(SightModVisualControllersInitPostfix));
        }
    }

    private static bool OpticSightOnEnablePrefix(OpticSight __instance, bool __runOriginal)
    {
        if (!__runOriginal || !_active || !RuntimeGate.GateFixOpticScopeRendering || __instance == null)
            return true;

        try
        {
            if (!IsRogueOpticSight(__instance))
                return true;

            if (!_loggedRogueOpticBlock)
            {
                _loggedRogueOpticBlock = true;
                string rootName = __instance.transform != null && __instance.transform.root != null
                    ? __instance.transform.root.name
                    : __instance.name;
                _log?.LogInfo($"[OpticFixes] Blocked rogue OpticSight.OnEnable on '{rootName}' (layer={__instance.gameObject.layer}) from hijacking BaseOpticCamera.");
            }

            DisableOpticSightQuietly(__instance);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixOpticScopeRendering, ex, nameof(OpticSightOnEnablePrefix));
            return true;
        }
    }

    private static bool OpticSightOnDisablePrefix(OpticSight __instance)
    {
        // Suppress OpticSight.OnDisable side effects (OpticRetrice.Clear + OpticSightState broadcast)
        // strictly while DisableOpticSightQuietly is turning off a blocked rogue OpticSight.
        return _suppressingOnDisable == null || !ReferenceEquals(__instance, _suppressingOnDisable);
    }

    private static void ReleaseRogueActiveOpticSafe()
    {
        try
        {
            if (!CameraManager.Exist)
                return;

            OpticCameraManager? opticMgr = CameraManager.Instance?.OpticCameraManager;
            OpticSight? current = opticMgr?.CurrentOpticSight;
            if (opticMgr == null || current == null || !IsRogueOpticSight(current))
                return;

            opticMgr.OnOpticSightDisabled(current);
            DisableOpticSightQuietly(current);
            Transform? curTr = current.transform;
            string curRootName = curTr != null && curTr.root != null ? curTr.root.name : current.name;
            _log?.LogInfo($"[OpticFixes] Released hijacked BaseOpticCamera from rogue OpticSight '{curRootName}'.");
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[OpticFixes] ReleaseRogueActiveOptic failed: {ex.Message}");
        }
    }

    // =========================================================================
    // D3: Minimal 1-pass depth prepass for SSAAPropagator Stub pass
    // =========================================================================

    private static bool SsaaPropagatorSetLensRendererPrefix(
        SSAAPropagator __instance,
        Renderer? opticLensRenderer,
        Renderer?[]? sightNonLensRenderers,
        Renderer?[]? otherWeaponRenderers,
        bool __runOriginal)
    {
        if (!__runOriginal || !_active || !RuntimeGate.GateFastOpticDepthPrepass || __instance == null)
            return true;

        try
        {
            bool hasSightRenderers = sightNonLensRenderers != null && sightNonLensRenderers.Length != 0;
            if (!hasSightRenderers)
            {
                _propOpticLensRendererRef!(__instance) = opticLensRenderer;
                ClearArraySafe(_propSightRenderersRef!(__instance));
                ClearArraySafe(_propSightMaterialsRef!(__instance));
                ClearArraySafe(_propOtherRenderersRef!(__instance));
                ClearArraySafe(_propOtherMaterialsRef!(__instance));

                _propOpticLensMaterialRef!(__instance) = opticLensRenderer != null ? opticLensRenderer.material : null;
                SyncCollimatorVisibility(__instance, opticLensRenderer);
                return false;
            }

            Material? depthMat = GetOrCreateDepthMaterial();
            if (depthMat == null)
                return true;

            TrackPropagator(__instance);
            _propOpticLensRendererRef!(__instance) = opticLensRenderer;

            Renderer?[]? sightArr = _propSightRenderersRef!(__instance);
            Material?[]? sightMatArr = _propSightMaterialsRef!(__instance);
            int validSightCount = PopulatePrepassPair(
                sightNonLensRenderers!,
                opticLensRenderer,
                depthMat,
                ref sightArr,
                ref sightMatArr);

            int validOtherCount = 0;
            if (otherWeaponRenderers != null && otherWeaponRenderers.Length != 0)
            {
                Renderer?[]? otherArr = _propOtherRenderersRef!(__instance);
                Material?[]? otherMatArr = _propOtherMaterialsRef!(__instance);
                validOtherCount = PopulatePrepassPair(
                    otherWeaponRenderers,
                    opticLensRenderer,
                    depthMat,
                    ref otherArr,
                    ref otherMatArr);

                if (validOtherCount == 0)
                {
                    _propOtherRenderersRef!(__instance) = Array.Empty<Renderer?>();
                    _propOtherMaterialsRef!(__instance) = Array.Empty<Material?>();
                }
                else
                {
                    _propOtherRenderersRef!(__instance) = otherArr;
                    _propOtherMaterialsRef!(__instance) = otherMatArr;
                }
            }
            else
            {
                // Keep non-null empty arrays: vanilla SSAAPropagator.FillCommandBuffer and OnRenderImage
                // read _otherWeaponRenderers.Length without a null check.
                _propOtherRenderersRef!(__instance) = Array.Empty<Renderer?>();
                _propOtherMaterialsRef!(__instance) = Array.Empty<Material?>();
            }

            if (validSightCount == 0 && validOtherCount == 0)
            {
                _propSightRenderersRef!(__instance) = Array.Empty<Renderer?>();
                _propSightMaterialsRef!(__instance) = Array.Empty<Material?>();
            }
            else
            {
                // When validSightCount == 0 && validOtherCount > 0, sightArr keeps Length >= 1 (all null)
                // so FillCommandBuffer's `_sightNonLensRenderers.Length != 0` guard still executes WEAPON_DEPTH.
                _propSightRenderersRef!(__instance) = sightArr;
                _propSightMaterialsRef!(__instance) = sightMatArr;
            }

            _propOpticLensMaterialRef!(__instance) = opticLensRenderer != null ? opticLensRenderer.material : null;
            SyncCollimatorVisibility(__instance, opticLensRenderer);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FastOpticDepthPrepass, ex, nameof(SsaaPropagatorSetLensRendererPrefix));
            return true;
        }
    }

    private static void SyncCollimatorVisibility(SSAAPropagator propagator, Renderer? opticLensRenderer)
    {
        Renderer? collimator = _propCollimatorRendererRef!(propagator);
        if (collimator != null)
        {
            collimator.forceRenderingOff = opticLensRenderer == null;
        }
    }

    /// <summary>
    /// Selects the lossless depth-prepass material for a single renderer without calling renderer.material
    /// (zero material cloning). Skips the optic lens itself and transparent/glass/collimator materials
    /// (which have ZWrite Off in vanilla), preserves sharedMaterial for AlphaTest cutouts, and uses the
    /// shared 1-pass depth material for opaque housing/weapon/hand geometry.
    /// </summary>
    private static Material? ResolvePrepassMaterial(Renderer? renderer, Renderer? opticLensRenderer, Material depthMat)
    {
        if (renderer == null
            || renderer == opticLensRenderer
            || renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly)
        {
            return null;
        }

        Material? shared = renderer.sharedMaterial;
        if (shared == null)
            return null;

        int queue = shared.renderQueue;
        string renderType = shared.GetTag("RenderType", searchFallbacks: false, defaultValue: string.Empty);

        if (queue >= (int)UnityEngine.Rendering.RenderQueue.Transparent
            || string.Equals(renderType, "Transparent", StringComparison.Ordinal))
        {
            return null;
        }

        if (queue >= (int)UnityEngine.Rendering.RenderQueue.AlphaTest
            || string.Equals(renderType, "TransparentCutout", StringComparison.Ordinal))
        {
            return shared;
        }

        return depthMat;
    }

    private static int PopulatePrepassPair(
        Renderer?[] source,
        Renderer? opticLensRenderer,
        Material depthMat,
        ref Renderer?[]? targetRenderers,
        ref Material?[]? targetMaterials)
    {
        int srcLen = source.Length;
        if (targetRenderers == null
            || targetRenderers.Length < srcLen
            || targetMaterials == null
            || targetMaterials.Length != targetRenderers.Length)
        {
            targetRenderers = new Renderer?[srcLen];
            targetMaterials = new Material?[srcLen];
        }

        int writeIdx = 0;
        for (int i = 0; i < srcLen; i++)
        {
            Renderer? r = source[i];
            Material? m = ResolvePrepassMaterial(r, opticLensRenderer, depthMat);
            if (m != null)
            {
                targetRenderers[writeIdx] = r;
                targetMaterials[writeIdx] = m;
                writeIdx++;
            }
        }

        for (int i = writeIdx; i < targetRenderers.Length; i++)
        {
            targetRenderers[i] = null;
            targetMaterials[i] = null;
        }

        return writeIdx;
    }

    private static Material? GetOrCreateDepthMaterial()
    {
        if (_depthMaterial != null)
        {
            // If an early call resolved a fallback shader before EFT's "shaders" bundle finished loading,
            // opportunistically upgrade to the zero-color-write Custom/DepthWriter shader.
            if (_usingFallbackMaterial)
            {
                Shader? primaryShader = FindCandidateShader(PrimaryDepthShaderName);
                Material? upgraded = TryCreateDepthMaterial(primaryShader, PrimaryDepthShaderName);
                if (upgraded != null)
                {
                    Material oldMat = _depthMaterial;
                    _depthMaterial = upgraded;
                    _resolvedShaderName = primaryShader!.name;
                    _usingFallbackMaterial = false;
                    LogResolvedShader();

                    SweepTrackedMaterialReferences(oldMat, upgraded);
                    UnityEngine.Object.DestroyImmediate(oldMat);
                }
            }

            return _depthMaterial;
        }

        for (int i = 0; i < DepthShaderCandidates.Length; i++)
        {
            string candidate = DepthShaderCandidates[i];
            Shader? shader = FindCandidateShader(candidate);
            Material? mat = TryCreateDepthMaterial(shader, candidate);
            if (mat == null)
                continue;

            _depthMaterial = mat;
            _resolvedShaderName = shader!.name;
            _usingFallbackMaterial = i > 0;
            LogResolvedShader();
            return _depthMaterial;
        }

        if (!_loggedShaderFailure)
        {
            _loggedShaderFailure = true;
            _log?.LogWarning("[OpticFixes] Could not resolve a 1-pass depth prepass shader; falling back to vanilla SSAAPropagator.SetLensRenderer.");
        }

        return null;
    }

    private static void LogResolvedShader()
    {
        if (string.Equals(_loggedShaderName, _resolvedShaderName, StringComparison.Ordinal))
            return;

        _loggedShaderName = _resolvedShaderName;
        if (Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value && _depthMaterial != null)
        {
            _log?.LogInfo($"[OpticFixes] Scope depth prepass using shader '{_resolvedShaderName}' (passCount={_depthMaterial.passCount}).");
        }
    }

    private static Shader? FindCandidateShader(string candidate)
    {
        Shader? shader = Shader.Find(candidate);
        if (shader != null)
            return shader;

        if (string.Equals(candidate, PrimaryDepthShaderName, StringComparison.Ordinal)
            || string.Equals(candidate, "Unlit/Color2", StringComparison.Ordinal))
        {
            shader = FindShaderInEasyAssets(ShadersBundleKey, candidate);
            if (shader != null)
                return shader;

            Shader[] loaded = Resources.FindObjectsOfTypeAll<Shader>();
            for (int i = 0; i < loaded.Length; i++)
            {
                Shader? s = loaded[i];
                if (s != null && string.Equals(s.name, candidate, StringComparison.Ordinal))
                    return s;
            }
        }

        return null;
    }

    private static Shader? FindShaderInEasyAssets(string bundleKey, string shaderName)
    {
        try
        {
            if (!Singleton<IEasyAssets>.Instantiated)
                return null;

            DependencyGraph<IEasyBundle>? graph = Singleton<IEasyAssets>.Instance?.System;
            if (graph?.Nodes == null || !graph.Nodes.TryGetValue(bundleKey, out Node<IEasyBundle>? node))
                return null;

            IEasyBundle? bundle = node?.Data;
            if (bundle?.LoadState == null || bundle.LoadState.Value != ELoadState.Loaded)
                return null;

            UnityEngine.Object[]? assets = bundle.Assets;
            if (assets != null)
            {
                for (int i = 0; i < assets.Length; i++)
                {
                    if (assets[i] is Shader shader && string.Equals(shader.name, shaderName, StringComparison.Ordinal))
                        return shader;
                }
            }
        }
        catch
        {
            // Bundle graph may still be initializing; caller falls through cleanly with zero error log spam.
        }

        return null;
    }

    private static Material? TryCreateDepthMaterial(Shader? shader, string candidateName)
    {
        if (shader == null || !shader.isSupported)
            return null;

        Material mat = new Material(shader)
        {
            name = "EngineFixes_OpticDepthPrepass",
            hideFlags = HideFlags.HideAndDontSave,
        };

        if (mat.passCount != 1)
        {
            UnityEngine.Object.DestroyImmediate(mat);
            return null;
        }

        if (string.Equals(candidateName, InternalColoredShaderName, StringComparison.Ordinal))
        {
            if (mat.HasProperty(PropZWrite)) mat.SetInt(PropZWrite, 1);
            if (mat.HasProperty(PropZTest)) mat.SetInt(PropZTest, (int)CompareFunction.LessEqual);
            if (mat.HasProperty(PropCull)) mat.SetInt(PropCull, (int)CullMode.Back);
            if (mat.HasProperty(PropSrcBlend)) mat.SetInt(PropSrcBlend, (int)BlendMode.One);
            if (mat.HasProperty(PropDstBlend)) mat.SetInt(PropDstBlend, (int)BlendMode.Zero);
            if (mat.HasProperty(PropZBias)) mat.SetFloat(PropZBias, 0f);
        }

        return mat;
    }

    private static void TrackPropagator(SSAAPropagator propagator)
    {
        bool found = false;
        for (int i = TrackedPropagators.Count - 1; i >= 0; i--)
        {
            if (!TrackedPropagators[i].TryGetTarget(out SSAAPropagator? existing) || existing == null)
            {
                TrackedPropagators.RemoveAt(i);
                continue;
            }

            if (ReferenceEquals(existing, propagator))
                found = true;
        }

        if (!found)
            TrackedPropagators.Add(new WeakReference<SSAAPropagator>(propagator));
    }

    private static void TryRefreshActiveOpticSafe()
    {
        try
        {
            if (!CameraManager.Exist)
                return;

            CameraManager? camMgr = CameraManager.Instance;
            OpticCameraManager? opticMgr = camMgr?.OpticCameraManager;
            if (camMgr == null
                || camMgr.SSAA == null
                || camMgr.ReflexController == null
                || opticMgr == null
                || !opticMgr.IsAnyOpticCameraRendering)
            {
                return;
            }

            OpticSight? activeSight = opticMgr.CurrentOpticSight;
            if (activeSight == null
                || activeSight.LensRenderer == null
                || activeSight.gameObject == null
                || activeSight.gameObject.GetComponentInParent<WeaponPrefab>() == null
                || activeSight.gameObject.GetComponentInParent<ScopePrefabCache>() == null)
            {
                return;
            }

            // Guard vanilla method_10() null assumptions in case FixAmbientAndSpawnLeaks is OFF.
            camMgr.handsRenderers ??= Array.Empty<Renderer>();
            camMgr.sightRenderers ??= Array.Empty<Renderer>();
            camMgr.method_10();
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[OpticFixes] TryRefreshActiveOptic failed: {ex.Message}");
        }
    }

    private static void RestoreAllTrackedPropagatorsSafe()
    {
        // Refresh the active optic first so vanilla CameraManager.method_10() repopulates
        // SSAAPropagator with exact vanilla renderer/material arrays.
        TryRefreshActiveOpticSafe();

        if (_depthMaterial != null)
        {
            SweepTrackedMaterialReferences(_depthMaterial, replacement: null);
        }

        TrackedPropagators.Clear();
    }

    private static void SweepTrackedMaterialReferences(Material target, Material? replacement)
    {
        if (_propSightRenderersRef == null
            || _propSightMaterialsRef == null
            || _propOtherRenderersRef == null
            || _propOtherMaterialsRef == null)
        {
            return;
        }

        SSAAPropagator? mainProp = null;
        if (CameraManager.Exist && CameraManager.Instance != null && CameraManager.Instance.SSAA != null && _ssaaPropRef != null)
        {
            mainProp = _ssaaPropRef(CameraManager.Instance.SSAA);
            if (mainProp != null)
            {
                ReplaceMaterialReferencesInPropagator(mainProp, target, replacement);
            }
        }

        for (int i = TrackedPropagators.Count - 1; i >= 0; i--)
        {
            if (!TrackedPropagators[i].TryGetTarget(out SSAAPropagator? prop) || prop == null)
            {
                TrackedPropagators.RemoveAt(i);
                continue;
            }

            if (mainProp != null && ReferenceEquals(prop, mainProp))
                continue;

            ReplaceMaterialReferencesInPropagator(prop, target, replacement);
        }
    }

    private static void ReplaceMaterialReferencesInPropagator(SSAAPropagator prop, Material target, Material? replacement)
    {
        try
        {
            ReplaceMaterialSlots(_propSightRenderersRef!(prop), _propSightMaterialsRef!(prop), target, replacement);
            ReplaceMaterialSlots(_propOtherRenderersRef!(prop), _propOtherMaterialsRef!(prop), target, replacement);
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[OpticFixes] Failed to restore SSAAPropagator material references: {ex.Message}");
        }
    }

    private static void ReplaceMaterialSlots(
        Renderer?[]? renderers,
        Material?[]? materials,
        Material target,
        Material? replacement)
    {
        if (materials == null)
            return;

        for (int i = 0; i < materials.Length; i++)
        {
            if (ReferenceEquals(materials[i], target))
            {
                if (replacement != null)
                {
                    materials[i] = replacement;
                }
                else
                {
                    Renderer? r = (renderers != null && i < renderers.Length) ? renderers[i] : null;
                    materials[i] = r != null ? r.sharedMaterial : null;
                }
            }
        }
    }

    private static void ClearArraySafe<T>(T[]? array) where T : class?
    {
        if (array != null && array.Length != 0)
            Array.Clear(array, 0, array.Length);
    }

    // =========================================================================
    // Reflection / Harmony helpers
    // =========================================================================

    private static AccessTools.FieldRef<TObj, TField> BindField<TObj, TField>(string fieldName)
    {
        FieldInfo field = AccessTools.Field(typeof(TObj), fieldName)
            ?? throw new MissingFieldException(typeof(TObj).FullName, fieldName);
        if (field.FieldType != typeof(TField) && !typeof(TField).IsAssignableFrom(field.FieldType))
            throw new MissingFieldException(typeof(TObj).FullName, $"{fieldName} (expected {typeof(TField).Name}, got {field.FieldType.Name})");
        return AccessTools.FieldRefAccess<TObj, TField>(field);
    }

    private static void PatchPrefix(Harmony harmony, MethodBase target, string prefixName)
    {
        MethodInfo prefix = AccessTools.Method(typeof(OpticFixes), prefixName)
            ?? throw new MissingMethodException(typeof(OpticFixes).FullName, prefixName);
        harmony.Patch(target, prefix: new HarmonyMethod(prefix));
    }

    private static void PatchPostfix(Harmony harmony, MethodBase target, string postfixName)
    {
        MethodInfo postfix = AccessTools.Method(typeof(OpticFixes), postfixName)
            ?? throw new MissingMethodException(typeof(OpticFixes).FullName, postfixName);
        harmony.Patch(target, postfix: new HarmonyMethod(postfix));
    }
}
