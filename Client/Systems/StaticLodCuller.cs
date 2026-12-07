using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using EFT;
using EFT.CameraControl;
using EFT.Interactive;
using EFT.MovingPlatforms;
using EFT.NextObservedPlayer;
using EFT.SynchronizableObjects;
using EFT.Vehicle;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using Koenigz.PerfectCulling;
using Koenigz.PerfectCulling.EFT;
using UnityEngine;
using UnityEngine.Rendering;

namespace EngineFixes.Systems;

/// <summary>
/// Clean-room spatial static LODGroup frustum, distance, and scoped-optic culler.
///
/// Partitions static level LODGroups into ~24 m spatial cells after raid settle and drives
/// UnityPlayer's native forced-LOD mask table via <see cref="LodGroupNative"/> (0x80 = culled)
/// using <see cref="NativeBridge.TryClassifyLodCells"/> / <see cref="NativeBridge.TryClassifyOpticCells"/>
/// with exact float32 managed fallbacks.
///
/// Key safety properties:
/// - Computes true world-space AABBs from MeshFilter.sharedMesh.bounds transformed by
///   localToWorldMatrix for disabled MeshRenderers (e.g., culled at scan time by PerfectCulling
///   or DisablerCullingObject) so cell bounding spheres are never shrunk to zero.
/// - Samples QualitySettings.shadowDistance and QualitySettings.lodBias in Tick() (Update),
///   never collapsing them on Camera.onPreCull overrides (such as DERP DisableExternalShadows
///   or CameraLodBiasController).
/// - All native slot operations validate live NativePtr identity and skip lodCount >= 7 via
///   LodGroupNative.
/// - PerfectCullingCrossSceneGroup.UpdateSwitchQueuesMT hook early-returns off the main thread.
/// </summary>
internal static class StaticLodCuller
{
    private const float BuildDelaySeconds = 10f;
    private const float CellSize = 24f;
    private const double BuildSliceMs = 2.0;

    // Frustum classification hysteresis margins (meters / distance fraction).
    private const float ShowMargin = 4f;
    private const float HideMargin = 10f;
    private const float HideShare = 0.06f;
    private const float OpticScopeMargin = 6f;

    // Conservative TooFar padding above Unity's exact screen-relative transition cutoff.
    private const float TooFarSafetyFactor = 1.15f;
    private const float TooFarSafetyMeters = 10f;
    private const float TooFarMinDistance = 30f;

    // Stationary camera skip thresholds (re-evaluates whenever pose/FOV/zoom changes or PerfectCulling switches).
    private const float MoveEpsilonSqr = 0.04f; // 0.2 m
    private const float RotDotThreshold = 0.99999f;      // ~0.51 deg for main FOV
    private const float OpticRotDotThreshold = 0.999999f; // ~0.16 deg for zoomed optic cone
    private const float ScalarEpsilon = 1e-4f;

    // Bit masks matching Native/lodcull.c outFlags.
    private const byte FlagInShowView = 1;
    private const byte FlagInHideView = 2;
    private const byte FlagNearLeKeep = 4;

    // Per-cell applied state cache to avoid redundant per-group walks.
    private const byte AppliedUnforced = 0;
    private const byte AppliedForced = 1;
    private const byte AppliedMixed = 2;

    private static readonly string[] ExcludedLayerNames =
    {
        "Loot",
        "Interactive",
        "PlayerRenderers",
        "Player",
        "Deadbody",
        "Weapon Preview",
        "UI",
        "Sky",
        "LevelBorder",
    };

    private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr>? CachedPtrRef = BindCachedPtr();
    private static AccessTools.FieldRef<PerfectCullingCrossSceneGroup, FastArray<ushort>?>? _queueActivateRef;
    private static AccessTools.FieldRef<PerfectCullingCrossSceneGroup, FastArray<ushort>?>? _queueDeactivateRef;

    private static ManualLogSource? _log;
    private static bool _initialized;

    // Build scheduling & incremental build state.
    private static IEnumerator<bool>? _buildRoutine;
    private static bool _built;
    private static float _buildAt = -1f;
    private static int _lastBuildStepFrame = -1;

    // Update()-sampled settings (protected against Camera.onPreCull temporary overrides).
    private static float _sampledShadowDistance;
    private static int _zeroShadowFrames;
    private static float _sampledLodBias = 2f;

    // Flat per-cell spatial data.
    private static int _cellCount;
    private static float[] _cellCenters = Array.Empty<float>();
    private static float[] _cellRadii = Array.Empty<float>();
    private static float[] _cellMinMetric = Array.Empty<float>();
    private static float[] _cellMaxMetric = Array.Empty<float>();
    private static int[] _cellStart = Array.Empty<int>();
    private static int[] _cellGroupCount = Array.Empty<int>();
    private static byte[] _cellMainViewState = Array.Empty<byte>(); // 0 = visible, 1 = culled by view
    private static byte[] _cellAppliedState = Array.Empty<byte>();  // AppliedUnforced / AppliedForced / AppliedMixed
    private static float[] _cellNear = Array.Empty<float>();
    private static byte[] _cellFlags = Array.Empty<byte>();
    private static float[] _opticNear = Array.Empty<float>();
    private static byte[] _opticFlags = Array.Empty<byte>();

    // Flat per-group data ordered by cell.
    private static int _groupCount;
    private static LODGroup[] _groups = Array.Empty<LODGroup>();
    private static IntPtr[] _groupNative = Array.Empty<IntPtr>();
    private static int[] _groupSlot = Array.Empty<int>();
    private static float[] _groupMetric = Array.Empty<float>(); // worldSize / lastHeight (PositiveInfinity = never TooFar)
    private static byte[] _groupForced = Array.Empty<byte>();   // 0 = normal, 1 = forced 0x80 by us
    private static int _forcedCount;

    // Reusable per-camera scratch buffers (zero per-frame allocs).
    private static readonly Plane[] FrustumPlanes = new Plane[6];
    private static readonly float[] PlanesFloat = new float[16];

    // Main + active-optic stationary union cache (eliminates per-frame Main <-> Optic ping-pong).
    private static bool _lastMainPoseValid;
    private static Camera? _lastMainCam;
    private static Vector3 _lastMainPos;
    private static Quaternion _lastMainRot;
    private static float _lastMainFov;
    private static float _lastMainAspect;
    private static float _lastMainKeepDist;
    private static float _lastMainLodBias;
    private static bool _lastOpticActive;
    private static Camera? _lastOpticCam;
    private static CameraLodBiasController? _lastOpticLodBiasCtrl;
    private static Vector3 _lastOpticPos;
    private static Quaternion _lastOpticRot;
    private static float _lastOpticFov;
    private static float _lastOpticAspect;
    private static float _lastOpticLodBias;
    private static bool _dirtyFromSwitch;

    // Active-camera / multi-camera compatibility state (cleared in ClearData; zero Unity refs).
    private static int _managedLayerMask;
    private static readonly CameraCullTracker CameraTracker = new("StaticLodCuller");

    public static int ManagedGroups => _groupCount;
    public static int CellCount => _cellCount;
    public static int ForcedGroups => _forcedCount;
    public static bool IsBuilding => (_buildRoutine != null || _lastBuildStepFrame == Time.frameCount) && RuntimeGate.InRaid && IsFeatureEnabled();
    public static bool IsPendingBuild => _initialized && RuntimeGate.InRaid && IsFeatureEnabled() && !_built;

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsUnityAlive(UnityEngine.Object? obj)
    {
        if (obj is null)
            return false;
        return CachedPtrRef != null ? CachedPtrRef(obj) != IntPtr.Zero : obj != null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFeatureEnabled()
    {
        return LodGroupNative.IsReady
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.StaticLodCull);
    }

    /// <summary>
    /// Coordination helper for ShadowCasterCuller and diagnostics: reports whether a live
    /// LODGroup currently has our forced-cull (0x80) mask set in UnityPlayer's slot table.
    /// </summary>
    public static bool IsGroupForced(LODGroup? group)
    {
        return LodGroupNative.IsLiveGroupForcedCulled(group);
    }

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _log = log;

        if (!LodGroupNative.IsReady)
        {
            RuntimeGate.MarkUnavailable(Settings.StaticLodCull, "LODGroupManager layout unavailable");
            _initialized = true;
            return;
        }

        try
        {
            _queueActivateRef = AccessTools.FieldRefAccess<PerfectCullingCrossSceneGroup, FastArray<ushort>?>("_queueActivate");
            _queueDeactivateRef = AccessTools.FieldRefAccess<PerfectCullingCrossSceneGroup, FastArray<ushort>?>("_queueDeactivate");
        }
        catch (Exception ex)
        {
            log.LogWarning($"[StaticLodCuller] PerfectCulling queue fields not bound ({ex.Message}); switch hook will invalidate unconditionally.");
            _queueActivateRef = null;
            _queueDeactivateRef = null;
        }

        MethodInfo? switchMethod = AccessTools.Method(
            typeof(PerfectCullingCrossSceneGroup),
            nameof(PerfectCullingCrossSceneGroup.UpdateSwitchQueuesMT),
            Type.EmptyTypes);

        if (switchMethod != null)
        {
            harmony.Patch(
                switchMethod,
                prefix: new HarmonyMethod(typeof(StaticLodCuller), nameof(OnSwitchQueuesPrefix)),
                postfix: new HarmonyMethod(typeof(StaticLodCuller), nameof(OnSwitchQueuesPostfix)));
        }
        else
        {
            log.LogWarning("[StaticLodCuller] PerfectCullingCrossSceneGroup.UpdateSwitchQueuesMT not found.");
        }

        Camera.onPreCull += OnPreCull;
        _initialized = true;
    }

    public static void OnRaidStart()
    {
        ClearData();
        _buildAt = Time.unscaledTime + BuildDelaySeconds;
        SampleSettingsFromUpdate();
    }

    public static void OnRaidEnd()
    {
        ClearData();
    }

    public static void Apply(bool enabled)
    {
        if (!enabled || !IsFeatureEnabled())
        {
            if (_buildRoutine != null)
            {
                _buildRoutine.Dispose();
                _buildRoutine = null;
                _buildAt = -1f;
            }
            CullerBuildCache.Clear();
            if (_forcedCount > 0)
                UnforceAll();
            return;
        }

        _lastMainPoseValid = false;
        if (RuntimeGate.InRaid && !_built && _buildAt < 0f)
            _buildAt = Time.unscaledTime + BuildDelaySeconds;
    }

    public static void Tick()
    {
        if (!_initialized)
            return;

        CullerBuildCache.ExpireIfStale(Time.unscaledTime);

        // Audit P1 fix: always sample QualitySettings.shadowDistance and lodBias in Update(),
        // NEVER letting Camera.onPreCull temporary overrides (DERP / CameraLodBiasController) collapse them.
        SampleSettingsFromUpdate();

        if (!RuntimeGate.InRaid || !IsFeatureEnabled())
        {
            if (_forcedCount > 0)
                UnforceAll();
            return;
        }

        if (_built)
            return;

        if (_buildAt < 0f)
            _buildAt = Time.unscaledTime + BuildDelaySeconds;

        if (Time.unscaledTime < _buildAt)
            return;

        if (_buildRoutine == null)
        {
            if (!HasBuildReadyCamera())
                return;

            _buildRoutine = BuildSpatialIndex();
        }

        try
        {
            _lastBuildStepFrame = Time.frameCount;
            if (!_buildRoutine.MoveNext())
            {
                _buildRoutine.Dispose();
                _buildRoutine = null;
                _built = true;
                _lastMainPoseValid = false;
            }
        }
        catch (Exception ex)
        {
            _buildRoutine?.Dispose();
            _buildRoutine = null;
            ClearData();
            RuntimeGate.Fail(Settings.StaticLodCull, ex, "StaticLodCuller.Build");
        }
    }

    public static void Shutdown()
    {
        if (_initialized)
        {
            Camera.onPreCull -= OnPreCull;
        }

        ClearData();
        _initialized = false;
    }

    private static void SampleSettingsFromUpdate()
    {
        float rawShadow = QualitySettings.shadowDistance;
        if (float.IsFinite(rawShadow))
        {
            if (rawShadow > 0f)
            {
                _sampledShadowDistance = rawShadow;
                _zeroShadowFrames = 0;
            }
            else if (++_zeroShadowFrames > 120)
            {
                _sampledShadowDistance = 0f;
            }
        }

        float rawLodBias = QualitySettings.lodBias;
        if (float.IsFinite(rawLodBias) && rawLodBias > 0f)
        {
            _sampledLodBias = rawLodBias;
        }
    }

    private static void OnSwitchQueuesPrefix(PerfectCullingCrossSceneGroup __instance, out bool __state)
    {
        __state = false;
        // Audit P2 fix: immediately early-return if invoked off the main thread.
        if (!RuntimeGate.IsMainThread || !_built || !IsFeatureEnabled())
            return;

        if (_queueActivateRef == null || _queueDeactivateRef == null)
        {
            __state = true;
            return;
        }

        FastArray<ushort>? act = _queueActivateRef(__instance);
        FastArray<ushort>? deact = _queueDeactivateRef(__instance);
        __state = (act != null && act.Count > 0) || (deact != null && deact.Count > 0);
    }

    private static void OnSwitchQueuesPostfix(bool __state)
    {
        // Audit P2 fix: immediately early-return if invoked off the main thread.
        if (!RuntimeGate.IsMainThread)
            return;

        if (!__state || !_built || !IsFeatureEnabled())
            return;

        _dirtyFromSwitch = true;
    }

    private static bool HasBuildReadyCamera()
    {
        Camera? cam = CameraManager.Exist ? CameraManager.Instance?.Camera : null;
        if (IsUnityAlive(cam))
            return true;
        return IsUnityAlive(Camera.main);
    }

    private static void OnPreCull(Camera cam)
    {
        if (!_built || _cellCount == 0 || !RuntimeGate.InRaid || !IsFeatureEnabled())
            return;

        try
        {
            if (!IsUnityAlive(cam))
                return;

            PreCullCameraAction action = CameraTracker.DecidePreCull(
                cam,
                _managedLayerMask,
                _log,
                out Camera? primaryCam,
                out Camera? activeOpticCam);

            if (action == PreCullCameraAction.Ignore)
                return;

            if (action == PreCullCameraAction.SuspendForMultiCamera)
            {
                if (_forcedCount > 0)
                    UnforceAll();
                return;
            }

            if (action == PreCullCameraAction.EvaluatePrimary)
            {
                CameraTracker.LogActiveMode(action, primaryCam!, _log);
                bool isOpticPreCull = activeOpticCam != null && ReferenceEquals(cam, activeOpticCam);
                EvaluateCameras(primaryCam!, activeOpticCam, isOpticPreCull);
            }
            else
            {
                CameraTracker.LogActiveMode(action, cam, _log);
                EvaluateCameras(cam, opticCam: null, isOpticPreCull: false);
            }
        }
        catch (Exception ex)
        {
            UnforceAll();
            RuntimeGate.Fail(Settings.StaticLodCull, ex, "StaticLodCuller.OnPreCull");
        }
    }

    private static void ExtractSidePlanes(Camera cam)
    {
        GeometryUtilityExtensions.CalculateFrustumPlanesNonAlloc(cam, FrustumPlanes);
        for (int p = 0; p < 4; p++)
        {
            Vector3 n = FrustumPlanes[p].normal;
            int o = p * 4;
            PlanesFloat[o] = n.x;
            PlanesFloat[o + 1] = n.y;
            PlanesFloat[o + 2] = n.z;
            PlanesFloat[o + 3] = FrustumPlanes[p].distance;
        }
    }

    private static float ComputeEffectiveShadowKeepDist()
    {
        float cur = QualitySettings.shadowDistance;
        float shadowDist = float.IsFinite(cur) ? Math.Max(cur, _sampledShadowDistance) : _sampledShadowDistance;
        return ShadowCullMath.KeepDistance(shadowDist);
    }

    private static float ComputeEffectiveLodBias()
    {
        float cur = QualitySettings.lodBias;
        float bias = float.IsFinite(cur) && cur > 0f ? Math.Max(cur, _sampledLodBias) : _sampledLodBias;
        return bias > 0f ? bias : 2f;
    }

    private static float ComputeCameraMetricScale(float fovDeg, float lodBias)
    {
        float clampedFov = Math.Clamp(fovDeg, 1f, 175f);
        float tanHalf = MathF.Tan(clampedFov * (MathF.PI / 360f));
        if (!(tanHalf > 1e-4f))
            tanHalf = 1e-4f;
        return (lodBias / (2f * tanHalf)) * TooFarSafetyFactor;
    }

    /// <summary>
    /// Evaluates the union (mainCam U opticCam) in a single pass per camera pose change,
    /// avoiding per-frame force/unforce ping-pong when FPS Camera and BaseOpticCamera both cull.
    /// A static LODGroup stays unforced if EITHER camera needs it and forced (0x80) only when
    /// culled by BOTH cameras.
    /// </summary>
    private static void EvaluateCameras(Camera mainCam, Camera? opticCam, bool isOpticPreCull = false)
    {
        if (mainCam.orthographic || (opticCam != null && opticCam.orthographic))
        {
            if (_forcedCount > 0)
                UnforceAll();
            else
                _lastMainPoseValid = false;
            return;
        }

        Transform mainTr = mainCam.transform;
        Vector3 mainEye = mainTr.position;
        Quaternion mainRot = mainTr.rotation;
        float mainFov = mainCam.fieldOfView;
        float mainAspect = mainCam.aspect;
        float keepDist = ComputeEffectiveShadowKeepDist();
        // When BaseOpticCamera is currently pre-culling, its CameraLodBiasController.OnPreCull()
        // has already multiplied QualitySettings.lodBias; keep mainLodBias anchored to the
        // Update()-sampled base bias so mainCam and opticCam never ping-pong the pose cache.
        float lodBias = isOpticPreCull
            ? (_sampledLodBias > 0f ? _sampledLodBias : 2f)
            : ComputeEffectiveLodBias();

        bool opticActive = opticCam != null;
        Vector3 opticEye = default;
        Quaternion opticRot = default;
        float opticFov = 0f;
        float opticAspect = 0f;
        float opticLodBias = lodBias;
        CameraLodBiasController? opticLodBiasCtrl = null;
        if (opticActive)
        {
            Transform opticTr = opticCam!.transform;
            opticEye = opticTr.position;
            opticRot = opticTr.rotation;
            opticFov = opticCam.fieldOfView;
            opticAspect = opticCam.aspect;
            opticLodBiasCtrl = ReferenceEquals(_lastOpticCam, opticCam)
                ? _lastOpticLodBiasCtrl
                : opticCam.GetComponent<CameraLodBiasController>();
            float opticFactor = (IsUnityAlive(opticLodBiasCtrl)
                && opticLodBiasCtrl!.isActiveAndEnabled
                && float.IsFinite(opticLodBiasCtrl.LodBiasFactor)
                && opticLodBiasCtrl.LodBiasFactor > 1f)
                ? opticLodBiasCtrl.LodBiasFactor
                : 1f;
            opticLodBias = lodBias * opticFactor;
            if (isOpticPreCull)
            {
                float liveCur = QualitySettings.lodBias;
                if (float.IsFinite(liveCur) && liveCur > opticLodBias)
                    opticLodBias = liveCur;
            }
        }

        if (!_dirtyFromSwitch
            && _lastMainPoseValid
            && ReferenceEquals(_lastMainCam, mainCam)
            && _lastOpticActive == opticActive
            && Math.Abs(mainFov - _lastMainFov) <= ScalarEpsilon
            && Math.Abs(mainAspect - _lastMainAspect) <= ScalarEpsilon
            && Math.Abs(keepDist - _lastMainKeepDist) <= ScalarEpsilon
            && Math.Abs(lodBias - _lastMainLodBias) <= ScalarEpsilon)
        {
            float mdx = mainEye.x - _lastMainPos.x;
            float mdy = mainEye.y - _lastMainPos.y;
            float mdz = mainEye.z - _lastMainPos.z;
            float mdot = mainRot.x * _lastMainRot.x + mainRot.y * _lastMainRot.y + mainRot.z * _lastMainRot.z + mainRot.w * _lastMainRot.w;
            bool mainStationary = mdx * mdx + mdy * mdy + mdz * mdz < MoveEpsilonSqr && Math.Abs(mdot) >= RotDotThreshold;

            if (mainStationary)
            {
                if (!opticActive)
                    return;

                if (ReferenceEquals(_lastOpticCam, opticCam)
                    && Math.Abs(opticFov - _lastOpticFov) <= ScalarEpsilon
                    && Math.Abs(opticAspect - _lastOpticAspect) <= ScalarEpsilon
                    && Math.Abs(opticLodBias - _lastOpticLodBias) <= ScalarEpsilon)
                {
                    float odx = opticEye.x - _lastOpticPos.x;
                    float ody = opticEye.y - _lastOpticPos.y;
                    float odz = opticEye.z - _lastOpticPos.z;
                    float odot = opticRot.x * _lastOpticRot.x + opticRot.y * _lastOpticRot.y + opticRot.z * _lastOpticRot.z + opticRot.w * _lastOpticRot.w;
                    if (odx * odx + ody * ody + odz * odz < MoveEpsilonSqr && Math.Abs(odot) >= OpticRotDotThreshold)
                        return;
                }
            }
        }

        _dirtyFromSwitch = false;
        _lastMainCam = mainCam;
        _lastMainPos = mainEye;
        _lastMainRot = mainRot;
        _lastMainFov = mainFov;
        _lastMainAspect = mainAspect;
        _lastMainKeepDist = keepDist;
        _lastMainLodBias = lodBias;
        _lastMainPoseValid = true;
        _lastOpticActive = opticActive;
        _lastOpticCam = opticCam;
        _lastOpticLodBiasCtrl = opticLodBiasCtrl;
        _lastOpticPos = opticEye;
        _lastOpticRot = opticRot;
        _lastOpticFov = opticFov;
        _lastOpticAspect = opticAspect;
        _lastOpticLodBias = opticLodBias;

        ExtractSidePlanes(mainCam);

        if (!NativeBridge.TryClassifyLodCells(
                _cellCount,
                _cellCenters,
                _cellRadii,
                PlanesFloat,
                mainEye.x, mainEye.y, mainEye.z,
                ShowMargin, HideMargin, HideShare, keepDist,
                _cellNear,
                _cellFlags))
        {
            ClassifyLodCellsManaged(
                _cellCount,
                _cellCenters,
                _cellRadii,
                PlanesFloat,
                mainEye.x, mainEye.y, mainEye.z,
                ShowMargin, HideMargin, HideShare, keepDist,
                _cellNear,
                _cellFlags);
        }

        float mainScale = ComputeCameraMetricScale(mainFov, lodBias);
        float opticScale = 0f;
        if (opticActive)
        {
            ExtractSidePlanes(opticCam!);

            if (!NativeBridge.TryClassifyOpticCells(
                    _cellCount,
                    _cellCenters,
                    _cellRadii,
                    PlanesFloat,
                    opticEye.x, opticEye.y, opticEye.z,
                    OpticScopeMargin, keepDist,
                    _opticNear,
                    _opticFlags))
            {
                ClassifyOpticCellsManaged(
                    _cellCount,
                    _cellCenters,
                    _cellRadii,
                    PlanesFloat,
                    opticEye.x, opticEye.y, opticEye.z,
                    OpticScopeMargin, keepDist,
                    _opticNear,
                    _opticFlags);
            }

            // Optic FOV zoom stretches TooFar cutoff by the exact angular magnification ratio
            // (1 / tan(opticFov / 2)) and any BaseOpticCamera CameraLodBiasController boost so
            // distant scoped targets remain crisp.
            opticScale = ComputeCameraMetricScale(opticFov, opticLodBias);
        }

        byte[] flagsArr = _cellFlags;
        float[] nearArr = _cellNear;
        byte[] opticFlagsArr = _opticFlags;
        float[] opticNearArr = _opticNear;
        byte[] viewState = _cellMainViewState;
        float[] minMetric = _cellMinMetric;
        float[] maxMetric = _cellMaxMetric;

        for (int c = 0; c < _cellCount; c++)
        {
            byte f = flagsArr[c];
            bool nearLeKeep = (f & FlagNearLeKeep) != 0;
            bool wasCulled = viewState[c] != 0;

            bool culledByMainView;
            if (nearLeKeep)
                culledByMainView = false;
            else if (wasCulled)
                culledByMainView = (f & FlagInShowView) == 0;
            else
                culledByMainView = (f & FlagInHideView) == 0;

            viewState[c] = culledByMainView ? (byte)1 : (byte)0;

            bool mainNeedsAny = false;
            float mainNear = nearArr[c];
            if (!culledByMainView)
            {
                if (mainNear <= TooFarMinDistance)
                {
                    SetCellAllUnforced(c);
                    continue;
                }

                float mainMaxCutoff = maxMetric[c] * mainScale + TooFarSafetyMeters;
                if (mainNear <= mainMaxCutoff)
                {
                    float mainMinCutoff = minMetric[c] * mainScale + TooFarSafetyMeters;
                    if (mainNear <= mainMinCutoff)
                    {
                        SetCellAllUnforced(c);
                        continue;
                    }
                    mainNeedsAny = true;
                }
            }

            bool opticNeedsAny = false;
            float opticNear = 0f;
            if (opticActive)
            {
                byte of = opticFlagsArr[c];
                if ((of & (FlagInShowView | FlagNearLeKeep)) != 0)
                {
                    opticNear = opticNearArr[c];
                    if (opticNear <= TooFarMinDistance)
                    {
                        SetCellAllUnforced(c);
                        continue;
                    }

                    float opticMaxCutoff = maxMetric[c] * opticScale + TooFarSafetyMeters;
                    if (opticNear <= opticMaxCutoff)
                    {
                        float opticMinCutoff = minMetric[c] * opticScale + TooFarSafetyMeters;
                        if (opticNear <= opticMinCutoff)
                        {
                            SetCellAllUnforced(c);
                            continue;
                        }
                        opticNeedsAny = true;
                    }
                }
            }

            if (!mainNeedsAny && !opticNeedsAny)
            {
                SetCellAllForced(c);
                continue;
            }

            // A group is tooFar for a camera iff metric < (near - pad) / scale;
            // for the union of both cameras, it is tooFar iff tooFar for BOTH, i.e., metric < min(threshMain, threshOptic).
            float metricThreshold;
            if (mainNeedsAny && opticNeedsAny)
            {
                float tMain = (mainNear - TooFarSafetyMeters) / mainScale;
                float tOptic = (opticNear - TooFarSafetyMeters) / opticScale;
                metricThreshold = tMain < tOptic ? tMain : tOptic;
            }
            else if (mainNeedsAny)
            {
                metricThreshold = (mainNear - TooFarSafetyMeters) / mainScale;
            }
            else
            {
                metricThreshold = (opticNear - TooFarSafetyMeters) / opticScale;
            }

            ApplyCellPerGroupThreshold(c, metricThreshold);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetCellAllForced(int cell)
    {
        if (_cellAppliedState[cell] == AppliedForced)
            return;

        int start = _cellStart[cell];
        int end = start + _cellGroupCount[cell];
        for (int g = start; g < end; g++)
        {
            if (_groupForced[g] != 0)
                continue;

            if (LodGroupNative.TryForceCull(_groups[g], _groupNative[g], _groupSlot[g]))
            {
                _groupForced[g] = 1;
                _forcedCount++;
            }
        }

        _cellAppliedState[cell] = AppliedForced;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetCellAllUnforced(int cell)
    {
        if (_cellAppliedState[cell] == AppliedUnforced)
            return;

        int start = _cellStart[cell];
        int end = start + _cellGroupCount[cell];
        for (int g = start; g < end; g++)
        {
            if (_groupForced[g] == 0)
                continue;

            LodGroupNative.Unforce(_groups[g], _groupNative[g], _groupSlot[g]);
            _groupForced[g] = 0;
            _forcedCount--;
        }

        _cellAppliedState[cell] = AppliedUnforced;
    }

    private static void ApplyCellPerGroupThreshold(int cell, float metricThreshold)
    {
        int start = _cellStart[cell];
        int end = start + _cellGroupCount[cell];
        bool anyForced = false;
        bool anyUnforced = false;

        for (int g = start; g < end; g++)
        {
            bool tooFar = _groupMetric[g] < metricThreshold;

            if (tooFar)
            {
                if (_groupForced[g] == 0)
                {
                    if (LodGroupNative.TryForceCull(_groups[g], _groupNative[g], _groupSlot[g]))
                    {
                        _groupForced[g] = 1;
                        _forcedCount++;
                    }
                }
                if (_groupForced[g] != 0)
                    anyForced = true;
                else
                    anyUnforced = true;
            }
            else
            {
                if (_groupForced[g] != 0)
                {
                    LodGroupNative.Unforce(_groups[g], _groupNative[g], _groupSlot[g]);
                    _groupForced[g] = 0;
                    _forcedCount--;
                }
                anyUnforced = true;
            }
        }

        if (anyForced && !anyUnforced)
            _cellAppliedState[cell] = AppliedForced;
        else if (!anyForced)
            _cellAppliedState[cell] = AppliedUnforced;
        else
            _cellAppliedState[cell] = AppliedMixed;
    }

    internal static void ResyncForcedBits()
    {
        LodGroupNative.ClearAllForcedBits();
        if (_forcedCount <= 0 || _groupCount <= 0)
            return;

        for (int g = 0; g < _groupCount; g++)
        {
            if (_groupForced[g] == 0)
                continue;

            LodGroupNative.TryMarkForcedBitIfCulled(_groups[g], _groupNative[g]);
        }
    }

    private static void UnforceAll()
    {
        for (int g = 0; g < _groupCount; g++)
        {
            if (_groupForced[g] == 0)
                continue;

            LodGroupNative.Unforce(_groups[g], _groupNative[g], _groupSlot[g]);
            _groupForced[g] = 0;
        }

        _forcedCount = 0;
        LodGroupNative.ClearAllForcedBits();
        if (_cellAppliedState.Length > 0)
            Array.Clear(_cellAppliedState, 0, _cellAppliedState.Length);
        if (_cellMainViewState.Length > 0)
            Array.Clear(_cellMainViewState, 0, _cellMainViewState.Length);
        _lastMainPoseValid = false;
        _lastMainCam = null;
        _lastOpticActive = false;
        _lastOpticCam = null;
        _lastOpticLodBiasCtrl = null;
        _lastOpticLodBias = 0f;
    }

    private static void ClearData()
    {
        UnforceAll();
        CullerBuildCache.Clear();

        _buildRoutine?.Dispose();
        _buildRoutine = null;
        _built = false;
        _buildAt = -1f;
        _lastBuildStepFrame = -1;

        _cellCount = 0;
        _cellCenters = Array.Empty<float>();
        _cellRadii = Array.Empty<float>();
        _cellMinMetric = Array.Empty<float>();
        _cellMaxMetric = Array.Empty<float>();
        _cellStart = Array.Empty<int>();
        _cellGroupCount = Array.Empty<int>();
        _cellMainViewState = Array.Empty<byte>();
        _cellAppliedState = Array.Empty<byte>();
        _cellNear = Array.Empty<float>();
        _cellFlags = Array.Empty<byte>();
        _opticNear = Array.Empty<float>();
        _opticFlags = Array.Empty<byte>();

        _groupCount = 0;
        _groups = Array.Empty<LODGroup>();
        _groupNative = Array.Empty<IntPtr>();
        _groupSlot = Array.Empty<int>();
        _groupMetric = Array.Empty<float>();
        _groupForced = Array.Empty<byte>();
        _forcedCount = 0;

        _lastMainPoseValid = false;
        _lastMainCam = null;
        _lastMainAspect = 0f;
        _lastOpticActive = false;
        _lastOpticCam = null;
        _lastOpticLodBiasCtrl = null;
        _lastOpticAspect = 0f;
        _lastOpticLodBias = 0f;
        _dirtyFromSwitch = false;
        _managedLayerMask = 0;
        CameraTracker.Reset();
        _sampledShadowDistance = 0f;
        _zeroShadowFrames = 0;
        _sampledLodBias = 2f;
    }

    private struct CandidateGroup
    {
        public long CellKey;
        public LODGroup Group;
        public IntPtr NativePtr;
        public int Slot;
        public Vector3 Center;
        public float Radius;
        public float Metric;
    }

    private static IEnumerator<bool> BuildSpatialIndex()
    {
        long sliceTicks = (long)(BuildSliceMs * Stopwatch.Frequency / 1000.0);
        long startTick = Stopwatch.GetTimestamp();

        int excludedLayerMask = 0;
        for (int i = 0; i < ExcludedLayerNames.Length; i++)
        {
            int layer = LayerMask.NameToLayer(ExcludedLayerNames[i]);
            if (layer >= 0)
                excludedLayerMask |= 1 << layer;
        }

        // Collect LODGroups controlled directly by ScreenDistanceSwitcher via EFT's static
        // registry so we never interfere and never run a full inactive-object table scan.
        var excludedGroups = new HashSet<LODGroup>();
        List<ScreenDistanceSwitcher>? switchers = ScreenDistanceSwitcher.AllSwitchers;
        if (switchers != null)
        {
            for (int i = 0; i < switchers.Count; i++)
            {
                ScreenDistanceSwitcher sw = switchers[i];
                if (IsUnityAlive(sw) && IsUnityAlive(sw._controlLodGroup))
                    excludedGroups.Add(sw._controlLodGroup);
            }
        }

        // Only active LODGroups are indexed below (!group.gameObject.activeInHierarchy is skipped),
        // so FindObjectsInactive.Exclude is lossless and avoids walking inactive prefabs/pools.
        LODGroup[] allGroups = UnityEngine.Object.FindObjectsByType<LODGroup>(
            FindObjectsInactive.Exclude,
            FindObjectsSortMode.None);

        if (ShadowCasterCuller.NeedsSharedLodGroups())
            CullerBuildCache.StoreLodGroups(allGroups, Time.unscaledTime);

        // Give the native LODGroup scan its own frame before starting the 2 ms candidate slices.
        yield return true;
        startTick = Stopwatch.GetTimestamp();

        var ancestorDynamicCache = new Dictionary<Transform, bool>(1024);
        var tempComponents = new List<Component>(16);
        var candidates = new List<CandidateGroup>(Math.Min(allGroups.Length, 4096));
        int managedLayerMask = 0;

        for (int i = 0; i < allGroups.Length; i++)
        {
            if ((i & 63) == 0 && Stopwatch.GetTimestamp() - startTick > sliceTicks)
            {
                yield return true;
                startTick = Stopwatch.GetTimestamp();
            }

            LODGroup group = allGroups[i];
            if (!IsUnityAlive(group) || !group.enabled || !group.gameObject.activeInHierarchy)
                continue;

            int lodCount = group.lodCount;
            if (lodCount <= 0 || lodCount >= 7)
                continue;

            if (excludedGroups.Contains(group))
                continue;

            GameObject go = group.gameObject;
            var scene = go.scene;
            if (!scene.IsValid() || string.Equals(scene.name, "DontDestroyOnLoad", StringComparison.Ordinal))
                continue;

            if ((excludedLayerMask & (1 << go.layer)) != 0)
                continue;

            if (IsDynamicHierarchy(group, ancestorDynamicCache, excludedLayerMask, tempComponents))
                continue;

            int slot = LodGroupNative.TryGetCullableSlot(group, out IntPtr nativePtr);
            if (slot <= 0 || nativePtr == IntPtr.Zero)
                continue;

            LOD[] lods = group.GetLODs();
            if (lods == null || lods.Length == 0 || lods.Length >= 7)
                continue;

            if (!TryComputeGroupSphere(group, lods, out Vector3 center, out float radius, out bool hasSkinned, out int groupLayerMask))
                continue;
            if (hasSkinned)
                continue;

            managedLayerMask |= (1 << go.layer) | groupLayerMask;
            float metric = ComputeGroupDistanceMetric(group, lods);

            long key = radius > CellSize
                ? long.MinValue + i
                : PackCellKey(
                    Mathf.FloorToInt(center.x / CellSize),
                    Mathf.FloorToInt(center.y / CellSize),
                    Mathf.FloorToInt(center.z / CellSize));

            candidates.Add(new CandidateGroup
            {
                CellKey = key,
                Group = group,
                NativePtr = nativePtr,
                Slot = slot,
                Center = center,
                Radius = radius,
                Metric = metric,
            });
        }

        yield return true;

        candidates.Sort((a, b) => a.CellKey.CompareTo(b.CellKey));

        yield return true;

        int totalGroups = candidates.Count;
        if (totalGroups == 0)
        {
            _cellCount = 0;
            _groupCount = 0;
            yield break;
        }

        // First pass: count unique cells.
        int cells = 1;
        for (int i = 1; i < totalGroups; i++)
        {
            if (candidates[i].CellKey != candidates[i - 1].CellKey)
                cells++;
        }

        var groups = new LODGroup[totalGroups];
        var groupNative = new IntPtr[totalGroups];
        var groupSlot = new int[totalGroups];
        var groupMetric = new float[totalGroups];
        var groupForced = new byte[totalGroups];

        var cellCenters = new float[cells * 3];
        var cellRadii = new float[cells];
        var cellMinMetric = new float[cells];
        var cellMaxMetric = new float[cells];
        var cellStart = new int[cells];
        var cellGroupCount = new int[cells];

        int cellIdx = -1;
        Vector3 cellMin = default;
        Vector3 cellMax = default;
        float curMinMetric = float.PositiveInfinity;
        float curMaxMetric = 0f;

        for (int i = 0; i < totalGroups; i++)
        {
            CandidateGroup cg = candidates[i];
            if (i == 0 || cg.CellKey != candidates[i - 1].CellKey)
            {
                if (cellIdx >= 0)
                {
                    FinalizeCell(
                        cellIdx, i, cellMin, cellMax, curMinMetric, curMaxMetric,
                        cellStart, cellGroupCount, cellCenters, cellRadii, cellMinMetric, cellMaxMetric);
                }

                cellIdx++;
                cellStart[cellIdx] = i;
                Vector3 radVec = new Vector3(cg.Radius, cg.Radius, cg.Radius);
                cellMin = cg.Center - radVec;
                cellMax = cg.Center + radVec;
                curMinMetric = cg.Metric;
                curMaxMetric = cg.Metric;
            }
            else
            {
                Vector3 radVec = new Vector3(cg.Radius, cg.Radius, cg.Radius);
                cellMin = Vector3.Min(cellMin, cg.Center - radVec);
                cellMax = Vector3.Max(cellMax, cg.Center + radVec);
                if (cg.Metric < curMinMetric) curMinMetric = cg.Metric;
                if (cg.Metric > curMaxMetric) curMaxMetric = cg.Metric;
            }

            groups[i] = cg.Group;
            groupNative[i] = cg.NativePtr;
            groupSlot[i] = cg.Slot;
            groupMetric[i] = cg.Metric;
        }

        FinalizeCell(
            cellIdx, totalGroups, cellMin, cellMax, curMinMetric, curMaxMetric,
            cellStart, cellGroupCount, cellCenters, cellRadii, cellMinMetric, cellMaxMetric);

        _groups = groups;
        _groupNative = groupNative;
        _groupSlot = groupSlot;
        _groupMetric = groupMetric;
        _groupForced = groupForced;
        _groupCount = totalGroups;

        _cellCount = cells;
        _cellCenters = cellCenters;
        _cellRadii = cellRadii;
        _cellMinMetric = cellMinMetric;
        _cellMaxMetric = cellMaxMetric;
        _cellStart = cellStart;
        _cellGroupCount = cellGroupCount;
        _cellMainViewState = new byte[cells];
        _cellAppliedState = new byte[cells];
        _cellNear = new float[cells];
        _cellFlags = new byte[cells];
        _opticNear = new float[cells];
        _opticFlags = new byte[cells];
        _forcedCount = 0;
        managedLayerMask &= ~excludedLayerMask;
        _managedLayerMask = managedLayerMask != 0 ? managedLayerMask : ~excludedLayerMask;

        _log?.LogInfo($"[StaticLodCuller] Indexed {totalGroups} static LODGroups in {cells} cells (native SIMD={NativeBridge.Available}, layers=0x{_managedLayerMask:X8}).");
    }

    private static void FinalizeCell(
        int cellIdx,
        int endExclusive,
        Vector3 min,
        Vector3 max,
        float minMetric,
        float maxMetric,
        int[] cellStart,
        int[] cellGroupCount,
        float[] cellCenters,
        float[] cellRadii,
        float[] cellMinMetric,
        float[] cellMaxMetric)
    {
        cellGroupCount[cellIdx] = endExclusive - cellStart[cellIdx];
        Vector3 center = (min + max) * 0.5f;
        float radius = (max - min).magnitude * 0.5f;
        int o = cellIdx * 3;
        cellCenters[o] = center.x;
        cellCenters[o + 1] = center.y;
        cellCenters[o + 2] = center.z;
        cellRadii[cellIdx] = radius;
        cellMinMetric[cellIdx] = minMetric;
        cellMaxMetric[cellIdx] = maxMetric;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long PackCellKey(int gx, int gy, int gz)
    {
        return ((long)gx & 0x1FFFFFL) << 42
            | ((long)gy & 0x1FFFFFL) << 21
            | ((long)gz & 0x1FFFFFL);
    }

    private static bool IsDynamicComponent(Component? c)
    {
        if (c == null)
            return false;

        return c is Rigidbody
            || c is Animator
            || c is Animation
            || c is InteractableObject
            || c is WorldInteractiveObject
            || c is Player
            || c is ObservedPlayerView
            || c is MovingPlatform
            || c is WindowBreaker
            || c is LampController
            || c is Turnable
            || c is PhysicsTriggerHandler
            || c is BTRView
            || c is VehicleBase
            || c is WheelDrive
            || c is SynchronizableObject
            || c is ExfiltrationSubscriber;
    }

    private static bool HasDynamicSelfComponent(GameObject go, List<Component> buffer)
    {
        buffer.Clear();
        go.GetComponents(buffer);
        for (int i = 0; i < buffer.Count; i++)
        {
            if (IsDynamicComponent(buffer[i]))
                return true;
        }
        return false;
    }

    private static bool IsAncestorDynamic(
        Transform? tr,
        Dictionary<Transform, bool> cache,
        int excludedLayerMask,
        List<Component> buffer)
    {
        if (tr == null)
            return false;

        if (cache.TryGetValue(tr, out bool cached))
            return cached;

        GameObject go = tr.gameObject;
        bool dynamic = (excludedLayerMask & (1 << go.layer)) != 0
            || HasDynamicSelfComponent(go, buffer)
            || IsAncestorDynamic(tr.parent, cache, excludedLayerMask, buffer);

        cache[tr] = dynamic;
        return dynamic;
    }

    private static bool IsDynamicHierarchy(
        LODGroup group,
        Dictionary<Transform, bool> ancestorCache,
        int excludedLayerMask,
        List<Component> buffer)
    {
        Transform tr = group.transform;
        if (IsAncestorDynamic(tr, ancestorCache, excludedLayerMask, buffer))
            return true;

        // Also reject LODGroups whose descendants contain dynamic or interactive controllers.
        buffer.Clear();
        group.GetComponentsInChildren(true, buffer);
        for (int i = 0; i < buffer.Count; i++)
        {
            Component c = buffer[i];
            if (c == null)
                continue;
            if (IsDynamicComponent(c))
                return true;
            if ((excludedLayerMask & (1 << c.gameObject.layer)) != 0)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Audit P1 fix: computes a conservative world-space bounding sphere over every LOD renderer,
    /// transforming MeshFilter.sharedMesh.bounds by localToWorldMatrix whenever a MeshRenderer is
    /// disabled at build time (e.g., hidden by PerfectCulling or DisablerCullingObject).
    /// </summary>
    private static bool TryComputeGroupSphere(
        LODGroup group,
        LOD[] lods,
        out Vector3 center,
        out float radius,
        out bool hasSkinned,
        out int layerMask)
    {
        hasSkinned = false;
        layerMask = 0;
        bool hasBounds = false;
        Vector3 min = default;
        Vector3 max = default;

        for (int l = 0; l < lods.Length; l++)
        {
            Renderer[]? renderers = lods[l].renderers;
            if (renderers == null)
                continue;

            for (int rIdx = 0; rIdx < renderers.Length; rIdx++)
            {
                Renderer r = renderers[rIdx];
                if (!IsUnityAlive(r))
                    continue;

                if (r is SkinnedMeshRenderer)
                {
                    hasSkinned = true;
                    center = default;
                    radius = 0f;
                    layerMask = 0;
                    return false;
                }

                int rLayer = r.gameObject.layer;
                if ((uint)rLayer < 32u)
                    layerMask |= 1 << rLayer;

                if (TryGetRendererWorldAabb(r, out Vector3 rMin, out Vector3 rMax))
                {
                    if (!hasBounds)
                    {
                        min = rMin;
                        max = rMax;
                        hasBounds = true;
                    }
                    else
                    {
                        min = Vector3.Min(min, rMin);
                        max = Vector3.Max(max, rMax);
                    }
                }
            }
        }

        Vector3 worldRef = group.transform.TransformPoint(group.localReferencePoint);
        if (!IsFiniteVector(worldRef))
        {
            center = default;
            radius = 0f;
            return false;
        }

        if (hasBounds)
        {
            // Ensure Unity's LOD reference point is always enclosed by the group sphere so
            // cellNear = dist(eye, cellCenter) - cellRadius <= dist(eye, worldRef) holds.
            min = Vector3.Min(min, worldRef);
            max = Vector3.Max(max, worldRef);
            center = (min + max) * 0.5f;
            radius = (max - min).magnitude * 0.5f;
        }
        else
        {
            float maxScale = GetMaxAbsLossyScale(group.transform);
            center = worldRef;
            // sqrt(3) / 2 (~0.866) encloses every corner of a box with max axis group.size.
            radius = Math.Max(0.5f, group.size * maxScale * 0.87f);
        }

        if (!IsFiniteVector(center) || !float.IsFinite(radius) || radius <= 0f || radius >= 5000f)
        {
            center = default;
            radius = 0f;
            return false;
        }

        return true;
    }

    private static bool TryGetRendererWorldAabb(Renderer r, out Vector3 worldMin, out Vector3 worldMax)
    {
        if (r.enabled && r.gameObject.activeInHierarchy)
        {
            Bounds b = r.bounds;
            Vector3 ext = b.extents;
            if (IsFiniteVector(b.center) && IsFiniteVector(ext) && (ext.x > 0f || ext.y > 0f || ext.z > 0f))
            {
                worldMin = b.min;
                worldMax = b.max;
                return true;
            }
        }

        // Disabled MeshRenderer (or zero live bounds): compute world AABB directly from sharedMesh.bounds.
        // Never transform static-batched "Combined Mesh" bounds (already baked in world space).
        if (r.isPartOfStaticBatch)
        {
            worldMin = default;
            worldMax = default;
            return false;
        }

        if (r is MeshRenderer && r.TryGetComponent(out MeshFilter mf) && IsUnityAlive(mf))
        {
            Mesh? mesh = mf.sharedMesh;
            if (IsUnityAlive(mesh))
            {
                Bounds lb = mesh!.bounds;
                Vector3 lc = lb.center;
                Vector3 le = lb.extents;
                if (IsFiniteVector(lc) && IsFiniteVector(le)
                    && le.x >= 0f && le.y >= 0f && le.z >= 0f
                    && (le.x > 0f || le.y > 0f || le.z > 0f))
                {
                    Matrix4x4 m = r.transform.localToWorldMatrix;
                    Vector3 wc = m.MultiplyPoint3x4(lc);
                    float ex = Math.Abs(m.m00) * le.x + Math.Abs(m.m01) * le.y + Math.Abs(m.m02) * le.z;
                    float ey = Math.Abs(m.m10) * le.x + Math.Abs(m.m11) * le.y + Math.Abs(m.m12) * le.z;
                    float ez = Math.Abs(m.m20) * le.x + Math.Abs(m.m21) * le.y + Math.Abs(m.m22) * le.z;
                    if (IsFiniteVector(wc) && float.IsFinite(ex) && float.IsFinite(ey) && float.IsFinite(ez))
                    {
                        Vector3 we = new Vector3(ex, ey, ez);
                        worldMin = wc - we;
                        worldMax = wc + we;
                        return true;
                    }
                }
            }
        }

        worldMin = default;
        worldMax = default;
        return false;
    }

    private static float ComputeGroupDistanceMetric(LODGroup group, LOD[] lods)
    {
        // Match Unity UpdateLODGroupParameters (0x4FD1D0): max_i(worldSize / lods[i].screenRelativeTransitionHeight),
        // which equals worldSize / min_i(screenRelativeTransitionHeight).
        float minHeight = float.PositiveInfinity;
        for (int i = 0; i < lods.Length; i++)
        {
            float h = lods[i].screenRelativeTransitionHeight;
            if (!float.IsFinite(h) || h <= 1e-4f)
                return float.PositiveInfinity;
            if (h < minHeight)
                minHeight = h;
        }

        if (!float.IsFinite(minHeight) || minHeight <= 1e-4f)
            return float.PositiveInfinity;

        float worldSize = group.size * GetMaxAbsLossyScale(group.transform);
        if (!float.IsFinite(worldSize) || worldSize <= 0f)
            return float.PositiveInfinity;

        float metric = worldSize / minHeight;
        return float.IsFinite(metric) && metric > 0f ? metric : float.PositiveInfinity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float GetMaxAbsLossyScale(Transform tr)
    {
        Vector3 s = tr.lossyScale;
        return Math.Max(Math.Abs(s.x), Math.Max(Math.Abs(s.y), Math.Abs(s.z)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFiniteVector(Vector3 v)
    {
        return float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);
    }

    /// <summary>
    /// Exact float32 managed fallback matching Native/lodcull.c EngineFixesClassifyLodCells.
    /// </summary>
    private static void ClassifyLodCellsManaged(
        int cellCount,
        float[] centers,
        float[] radii,
        float[] planes,
        float eyeX, float eyeY, float eyeZ,
        float showMargin, float hideMargin, float hideShare, float keepDist,
        float[] outNear,
        byte[] outFlags)
    {
        for (int i = 0; i < cellCount; i++)
        {
            int b = i * 3;
            float cx = centers[b];
            float cy = centers[b + 1];
            float cz = centers[b + 2];
            float rad = radii[i];

            float dx = cx - eyeX;
            float dy = cy - eyeY;
            float dz = cz - eyeZ;
            float dist = MathF.Sqrt((dx * dx + dy * dy) + dz * dz);
            float near = dist - rad;
            outNear[i] = near;

            float d0 = ((planes[0] * cx + planes[1] * cy) + planes[2] * cz) + planes[3];
            float d1 = ((planes[4] * cx + planes[5] * cy) + planes[6] * cz) + planes[7];
            float d2 = ((planes[8] * cx + planes[9] * cy) + planes[10] * cz) + planes[11];
            float d3 = ((planes[12] * cx + planes[13] * cy) + planes[14] * cz) + planes[15];

            float negShow = -(rad + showMargin);
            float negHide = -((rad + hideMargin) + hideShare * dist);

            byte flags = 0;
            if (d0 >= negShow && d1 >= negShow && d2 >= negShow && d3 >= negShow)
                flags |= FlagInShowView;
            if (d0 >= negHide && d1 >= negHide && d2 >= negHide && d3 >= negHide)
                flags |= FlagInHideView;
            if (near <= keepDist)
                flags |= FlagNearLeKeep;
            outFlags[i] = flags;
        }
    }

    /// <summary>
    /// Exact float32 managed fallback matching Native/lodcull.c EngineFixesClassifyOpticCells.
    /// </summary>
    private static void ClassifyOpticCellsManaged(
        int cellCount,
        float[] centers,
        float[] radii,
        float[] planes,
        float eyeX, float eyeY, float eyeZ,
        float scopeMargin, float shadowKeepDist,
        float[] outNear,
        byte[] outFlags)
    {
        for (int i = 0; i < cellCount; i++)
        {
            int b = i * 3;
            float cx = centers[b];
            float cy = centers[b + 1];
            float cz = centers[b + 2];
            float rad = radii[i];

            float dx = cx - eyeX;
            float dy = cy - eyeY;
            float dz = cz - eyeZ;
            float dist = MathF.Sqrt((dx * dx + dy * dy) + dz * dz);
            float near = dist - rad;
            outNear[i] = near;

            float d0 = ((planes[0] * cx + planes[1] * cy) + planes[2] * cz) + planes[3];
            float d1 = ((planes[4] * cx + planes[5] * cy) + planes[6] * cz) + planes[7];
            float d2 = ((planes[8] * cx + planes[9] * cy) + planes[10] * cz) + planes[11];
            float d3 = ((planes[12] * cx + planes[13] * cy) + planes[14] * cz) + planes[15];

            float negScope = -(rad + scopeMargin);

            byte flags = 0;
            if (d0 >= negScope && d1 >= negScope && d2 >= negScope && d3 >= negScope)
                flags |= FlagInShowView;
            if (near <= shadowKeepDist)
                flags |= FlagNearLeKeep;
            outFlags[i] = flags;
        }
    }
}
