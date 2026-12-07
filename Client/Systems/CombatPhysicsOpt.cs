using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using EFT;
using EFT.AssetsManager;
using EFT.CameraControl;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Eliminates four recurring vanilla combat/world physics hotspots with zero local gameplay change:
/// 1. ColliderExtrusion disabled-collider guard (lossless): skips Physics.OverlapSphereNonAlloc
///    and Physics.ComputePenetration on disabled AI PlayerOverlapManager colliders.
/// 2. Distant shell casing raycast cull: finishes and flags distant ejected shells for pool return
///    beyond ShellPhysicsMaxDistance from the main camera.
/// 3. LaserBeam.LateUpdate optimization: caches Default layer, shader property IDs, and transform
///    pose, and throttles steady distant non-local laser raycasts to 1-in-3 frames while drawing
///    both meshes from cached hit state.
/// 4. VehicleBase.SnapToSurface distant BTR throttle: throttles distant/behind-camera surface-snap
///    raycasts on flat, steady terrain to at most every 2nd FixedUpdate (25 Hz), snapping at full
///    50 Hz on slopes, elevation changes, teleports, and post-Reset/MoveEnable spawns.
/// </summary>
internal static class CombatPhysicsOpt
{
    private const float LaserThrottleDistSqr = 60f * 60f;
    private const float LaserScopedThrottleDistSqr = 120f * 120f;
    private const float LaserMoveThresholdSqr = 0.01f;
    private const float LaserDirDotThreshold = 0.9998f;
    private const int LaserMaxStaleFrames = 4;

    private const float VehicleBehindThrottleDistSqr = 150f * 150f;
    private const float VehicleFarThrottleDistSqr = 200f * 200f;
    private const float VehicleFlatDeltaYMax = 0.02f;
    private const float VehicleFlatUpYMin = 0.995f;
    private const float VehicleTeleportDistSqr = 25f;

    // Pure value-type cache payload (zero Unity object references) inside a Boehm-ephemeron CWT.
    private sealed class LaserState
    {
        public bool Valid;
        public bool HasHit;
        public Vector3 HitPoint;
        public Quaternion PointRotation;
        public Vector3 LastPos;
        public Vector3 LastForward;
        public int LastRaycastFrame;
    }

    // Pure value-type per-vehicle snap tracking (zero Unity object references) inside a Boehm-ephemeron CWT.
    private sealed class VehicleSnapState
    {
        public bool HasBaseline;
        public Vector3 LastPos;
        public float LastUpY;
        public float LastSnapDeltaY;
        public int ThrottleTick;
    }

    private struct VehicleSnapCallState
    {
        public bool Track;
        public float PreSnapY;
    }

    // Verified against EFT 0.16.9.40743 (SPT 4.1.6) Assembly-CSharp.dll.
    private static class Fields
    {
        internal static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr> ObjectCachedPtr =
            AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr");

        internal static readonly AccessTools.FieldRef<ColliderExtrusion, int> ExtrusionNeighboursCount =
            AccessTools.FieldRefAccess<ColliderExtrusion, int>("_neighboursCount");

        internal static readonly AccessTools.FieldRef<ColliderExtrusion, Vector3> ExtrusionDepenetration =
            AccessTools.FieldRefAccess<ColliderExtrusion, Vector3>("_depenetration");

        internal static readonly AccessTools.FieldRef<LaserBeam, bool> LaserIsYourPlayer =
            AccessTools.FieldRefAccess<LaserBeam, bool>("_isYourPlayer");

        internal static readonly AccessTools.FieldRef<LaserBeam, Mesh?> LaserPointMesh =
            AccessTools.FieldRefAccess<LaserBeam, Mesh?>("_pointMesh");

        internal static readonly AccessTools.FieldRef<LaserBeam, Mesh?> LaserBeamMesh =
            AccessTools.FieldRefAccess<LaserBeam, Mesh?>("_beamMesh");

        internal static readonly AccessTools.FieldRef<LaserBeam, Light?> LaserLight =
            AccessTools.FieldRefAccess<LaserBeam, Light?>("_light");

        internal static readonly AccessTools.FieldRef<LaserBeam, MaterialPropertyBlock?> LaserBeamBlock =
            AccessTools.FieldRefAccess<LaserBeam, MaterialPropertyBlock?>("_beamBlock");

        internal static readonly AccessTools.FieldRef<LaserBeam, MaterialPropertyBlock?> LaserPointBlock =
            AccessTools.FieldRefAccess<LaserBeam, MaterialPropertyBlock?>("_pointBlock");

        internal static readonly AccessTools.FieldRef<VehicleBase, Vector3> VehiclePrevSnapPos =
            AccessTools.FieldRefAccess<VehicleBase, Vector3>("_previousSnapPosition");
    }

    public static long DeadExtrusionsSkipped;
    public static long ShellsCulled;
    public static long LasersThrottled;
    public static long VehicleSnapsThrottled;

    private static bool _initialized;
    private static int _defaultLayer;
    private static int _laserDistId;
    private static int _laserIntensityId;
    private static int _laserSizeId;
    private static int _laserMaxDistId;
    private static ConditionalWeakTable<LaserBeam, LaserState> _laserCache = new();
    private static ConditionalWeakTable<VehicleBase, VehicleSnapState> _vehicleSnapCache = new();

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;

        try
        {
            // Validate every reflected field before attaching any Harmony hook.
            RuntimeHelpers.RunClassConstructor(typeof(Fields).TypeHandle);

            int layer = LayerMask.NameToLayer("Default");
            _defaultLayer = layer >= 0 ? layer : 0;
            _laserDistId = Shader.PropertyToID("_Distance");
            _laserIntensityId = Shader.PropertyToID("_Intensity");
            _laserSizeId = Shader.PropertyToID("_Size");
            _laserMaxDistId = Shader.PropertyToID("_MaxDist");

            PatchPrefix(
                harmony,
                AccessTools.Method(
                    typeof(ColliderExtrusion),
                    nameof(ColliderExtrusion.Calculate),
                    new[] { typeof(Vector3), typeof(Quaternion), typeof(float) }),
                nameof(ColliderExtrusionCalculatePrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(
                    typeof(ColliderExtrusion),
                    nameof(ColliderExtrusion.RefreshNeighbours),
                    new[] { typeof(Vector3), typeof(Vector3) }),
                nameof(ColliderExtrusionRefreshNeighboursPrefix));

            int hookCount = 2;
            if (!RuntimeGate.IsHeadless)
            {
                PatchPrefix(
                    harmony,
                    AccessTools.Method(
                        typeof(Shell),
                        nameof(Shell.ActivatePhysics),
                        new[] { typeof(Vector3), typeof(Vector3), typeof(Vector3), typeof(Vector3) }),
                    nameof(ShellActivatePhysicsPrefix));

                PatchPrefix(
                    harmony,
                    AccessTools.Method(typeof(LaserBeam), nameof(LaserBeam.LateUpdate), Type.EmptyTypes),
                    nameof(LaserBeamLateUpdatePrefix));
                hookCount += 2;
            }

            if (!RuntimeGate.IsFikaInstalled && !RuntimeGate.IsHeadless)
            {
                MethodInfo snapToSurface = AccessTools.Method(typeof(VehicleBase), nameof(VehicleBase.SnapToSurface), Type.EmptyTypes)
                    ?? throw new MissingMethodException(nameof(VehicleBase), nameof(VehicleBase.SnapToSurface));
                MethodInfo snapPrefix = AccessTools.Method(typeof(CombatPhysicsOpt), nameof(VehicleSnapToSurfacePrefix))
                    ?? throw new MissingMethodException(typeof(CombatPhysicsOpt).FullName, nameof(VehicleSnapToSurfacePrefix));
                MethodInfo snapPostfix = AccessTools.Method(typeof(CombatPhysicsOpt), nameof(VehicleSnapToSurfacePostfix))
                    ?? throw new MissingMethodException(typeof(CombatPhysicsOpt).FullName, nameof(VehicleSnapToSurfacePostfix));
                harmony.Patch(snapToSurface, prefix: new HarmonyMethod(snapPrefix), postfix: new HarmonyMethod(snapPostfix));

                PatchPostfix(
                    harmony,
                    AccessTools.Method(typeof(VehicleBase), nameof(VehicleBase.Reset), Type.EmptyTypes),
                    nameof(VehicleInvalidateSnapStatePostfix));

                PatchPostfix(
                    harmony,
                    AccessTools.Method(typeof(VehicleBase), nameof(VehicleBase.MoveEnable), Type.EmptyTypes),
                    nameof(VehicleInvalidateSnapStatePostfix));

                hookCount += 3;
            }
            else if (Settings.DetailedPatchLogging.Value)
            {
                log.LogInfo("[CombatPhysicsOpt] Skipped VehicleBase.SnapToSurface throttle (FIKA/Headless authoritative BTR sync).");
            }

            if (Settings.DetailedPatchLogging.Value)
                log.LogInfo($"[CombatPhysicsOpt] Installed {hookCount} combat physics optimization hooks.");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatPhysics, ex, nameof(CombatPhysicsOpt));
        }
    }

    public static void OnRaidStart()
    {
        ResetState();
    }

    public static void OnRaidEnd()
    {
        ResetState();
    }

    public static void Shutdown()
    {
        ResetState();
        _initialized = false;
    }

    private static void ResetState()
    {
        _laserCache = new ConditionalWeakTable<LaserBeam, LaserState>();
        _vehicleSnapCache = new ConditionalWeakTable<VehicleBase, VehicleSnapState>();
    }

    private static void PatchPrefix(Harmony harmony, MethodBase? target, string prefixName)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {prefixName}.");
        MethodInfo prefix = AccessTools.Method(typeof(CombatPhysicsOpt), prefixName)
            ?? throw new MissingMethodException(typeof(CombatPhysicsOpt).FullName, prefixName);
        harmony.Patch(target, prefix: new HarmonyMethod(prefix));
    }

    private static void PatchPostfix(Harmony harmony, MethodBase? target, string postfixName)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {postfixName}.");
        MethodInfo postfix = AccessTools.Method(typeof(CombatPhysicsOpt), postfixName)
            ?? throw new MissingMethodException(typeof(CombatPhysicsOpt).FullName, postfixName);
        harmony.Patch(target, postfix: new HarmonyMethod(postfix));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAliveNative(UnityEngine.Object? obj) =>
        obj is not null && Fields.ObjectCachedPtr(obj) != IntPtr.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsActiveCamera(Camera? cam) =>
        IsAliveNative(cam) && cam!.isActiveAndEnabled;

    private static bool TryGetActiveReferenceCamera(out Camera? cam, out bool isOpticRendering)
    {
        if (CameraCullTracker.IsMultiCameraSuspended)
        {
            cam = null;
            isOpticRendering = false;
            return false;
        }

        if (CameraManager.Exist)
        {
            CameraManager? camMgr = CameraManager.Instance;
            Camera? main = camMgr?.Camera;
            if (IsActiveCamera(main))
            {
                cam = main;
                isOpticRendering = camMgr!.OpticCameraManager?.IsAnyOpticCameraRendering ?? false;
                return true;
            }
        }

        Camera? fallback = Camera.main;
        if (IsActiveCamera(fallback))
        {
            cam = fallback;
            isOpticRendering = false;
            return true;
        }

        cam = null;
        isOpticRendering = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsColliderInactive(Collider? col) =>
        col is null
        || Fields.ObjectCachedPtr(col) == IntPtr.Zero
        || !col.enabled
        || !col.gameObject.activeInHierarchy;

    private static bool ColliderExtrusionCalculatePrefix(ColliderExtrusion __instance)
    {
        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.OptimizeCombatPhysics))
            return true;

        try
        {
            if (IsColliderInactive(__instance._collider))
            {
                Fields.ExtrusionDepenetration(__instance) = Vector3.zero;
                Fields.ExtrusionNeighboursCount(__instance) = 0;
                DeadExtrusionsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatPhysics, ex, nameof(ColliderExtrusionCalculatePrefix));
        }

        return true;
    }

    private static bool ColliderExtrusionRefreshNeighboursPrefix(ColliderExtrusion __instance)
    {
        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.OptimizeCombatPhysics))
            return true;

        try
        {
            if (IsColliderInactive(__instance._collider))
            {
                Fields.ExtrusionNeighboursCount(__instance) = 0;
                DeadExtrusionsSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatPhysics, ex, nameof(ColliderExtrusionRefreshNeighboursPrefix));
        }

        return true;
    }

    private static bool ShellActivatePhysicsPrefix(Shell __instance, Vector3 beginPoint)
    {
        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.OptimizeCombatPhysics))
            return true;

        try
        {
            float maxDist = Settings.ShellPhysicsMaxDistance.Value;
            if (maxDist <= 0f)
                return true;

            if (!TryGetActiveReferenceCamera(out Camera? cam, out _))
                return true;

            Vector3 delta = beginPoint - cam!.transform.position;
            if (delta.sqrMagnitude <= maxDist * maxDist)
                return true;

            __instance.transform.position = beginPoint;
            __instance.OnDone();
            if (__instance.TryGetComponent<AmmoPoolObject>(out AmmoPoolObject ammoPool))
                ammoPool.ShouldBeDestroyed = true;

            ShellsCulled++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatPhysics, ex, nameof(ShellActivatePhysicsPrefix));
            return true;
        }
    }

    private static bool LaserBeamLateUpdatePrefix(LaserBeam __instance)
    {
        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.OptimizeCombatPhysics))
            return true;

        try
        {
            if (Fields.LaserBeamMesh(__instance) is not { } beamMesh || !IsAliveNative(beamMesh)
                || Fields.LaserPointMesh(__instance) is not { } pointMesh || !IsAliveNative(pointMesh)
                || Fields.LaserLight(__instance) is not { } light || !IsAliveNative(light)
                || Fields.LaserBeamBlock(__instance) is not { } beamBlock
                || Fields.LaserPointBlock(__instance) is not { } pointBlock)
            {
                return true;
            }

            Transform tr = __instance.transform;
            Vector3 pos = tr.position;
            Quaternion rot = tr.rotation;
            Vector3 forward = rot * Vector3.forward;

            LaserState? state = null;
            int frame = 0;

            if (!Fields.LaserIsYourPlayer(__instance) && TryGetActiveReferenceCamera(out Camera? cam, out bool isOpticRendering))
            {
                float threshSqr = isOpticRendering
                    ? LaserScopedThrottleDistSqr
                    : LaserThrottleDistSqr;
                if ((pos - cam!.transform.position).sqrMagnitude > threshSqr)
                {
                    frame = Time.frameCount;
                    state = _laserCache.GetOrCreateValue(__instance);
                    if (state.Valid
                        && unchecked((uint)(frame + __instance.GetInstanceID())) % 3u != 0u
                        && frame - state.LastRaycastFrame <= LaserMaxStaleFrames
                        && (pos - state.LastPos).sqrMagnitude < LaserMoveThresholdSqr
                        && Vector3.Dot(forward, state.LastForward) > LaserDirDotThreshold)
                    {
                        if (state.HasHit)
                        {
                            Graphics.DrawMesh(
                                pointMesh,
                                state.HitPoint,
                                state.PointRotation,
                                __instance.PointMaterial,
                                _defaultLayer,
                                null,
                                0,
                                pointBlock);
                        }

                        Graphics.DrawMesh(
                            beamMesh,
                            pos,
                            rot,
                            __instance.BeamMaterial,
                            _defaultLayer,
                            null,
                            0,
                            beamBlock);
                        LasersThrottled++;
                        return false;
                    }
                }
            }

            float maxDist = __instance.MaxDistance;
            float rayStart = __instance.RayStart;
            if (Physics.Raycast(pos + forward * rayStart, forward, out RaycastHit hitInfo, maxDist, __instance.Mask))
            {
                float frac = hitInfo.distance / maxDist;
                float pointSize = Mathf.Lerp(__instance.PointSizeClose, __instance.PointSizeFar, frac);
                float intensity = (1f - frac) * __instance.IntensityFactor;
                beamBlock.SetFloat(_laserDistId, hitInfo.distance + rayStart);
                beamBlock.SetFloat(_laserIntensityId, intensity);
                pointBlock.SetFloat(_laserIntensityId, intensity);
                pointBlock.SetFloat(_laserSizeId, pointSize);
                pointBlock.SetFloat(_laserMaxDistId, maxDist);
                Vector3 lightPos = hitInfo.point + (hitInfo.normal - forward).normalized * __instance.SurfaceOffsetForLight;
                light.transform.SetPositionAndRotation(
                    lightPos,
                    Quaternion.Lerp(Quaternion.LookRotation(hitInfo.point - lightPos, Vector3.up), rot, 0.25f));
                light.intensity = intensity * __instance.LightIntensity;
                light.spotAngle = Mathf.Lerp(__instance.AngleCloseFar.x, __instance.AngleCloseFar.y, frac);
                Quaternion pointRot = Quaternion.LookRotation(hitInfo.normal);
                Graphics.DrawMesh(
                    pointMesh,
                    hitInfo.point,
                    pointRot,
                    __instance.PointMaterial,
                    _defaultLayer,
                    null,
                    0,
                    pointBlock);

                if (state != null)
                {
                    state.Valid = true;
                    state.HasHit = true;
                    state.HitPoint = hitInfo.point;
                    state.PointRotation = pointRot;
                    state.LastPos = pos;
                    state.LastForward = forward;
                    state.LastRaycastFrame = frame;
                }
            }
            else
            {
                light.intensity = 0f;
                beamBlock.SetFloat(_laserDistId, maxDist);
                beamBlock.SetFloat(_laserIntensityId, __instance.IntensityFactor);

                if (state != null)
                {
                    state.Valid = true;
                    state.HasHit = false;
                    state.LastPos = pos;
                    state.LastForward = forward;
                    state.LastRaycastFrame = frame;
                }
            }

            Graphics.DrawMesh(beamMesh, pos, rot, __instance.BeamMaterial, _defaultLayer, null, 0, beamBlock);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatPhysics, ex, nameof(LaserBeamLateUpdatePrefix));
            return true;
        }
    }

    private static bool VehicleSnapToSurfacePrefix(VehicleBase __instance, out VehicleSnapCallState __state)
    {
        __state = default;
        if (RuntimeGate.IsFikaInstalled
            || RuntimeGate.IsHeadless
            || !RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.OptimizeCombatPhysics))
            return true;

        try
        {
            Transform vehicleTr = __instance.transform;
            Vector3 pos = vehicleTr.position;
            __state = new VehicleSnapCallState { Track = true, PreSnapY = pos.y };

            // Always let the initial surface snap after spawn or reset complete.
            if (Fields.VehiclePrevSnapPos(__instance) == Vector3.zero)
                return true;

            VehicleSnapState state = _vehicleSnapCache.GetOrCreateValue(__instance);
            if (!state.HasBaseline)
                return true;

            // Force full 50 Hz snapping on elevation changes, slopes (> ~5.7 deg pitch/roll), or teleports/respawns.
            // Check both current transform.up.y and post-snap LastUpY because MoveByPathSpline lerps pitch toward
            // horizontal; very gentle slopes (< 5.7 deg) with sub-20 mm per-tick height change may step at 25 Hz.
            if (Math.Abs(pos.y - state.LastPos.y) > VehicleFlatDeltaYMax
                || state.LastSnapDeltaY > VehicleFlatDeltaYMax
                || vehicleTr.up.y < VehicleFlatUpYMin
                || state.LastUpY < VehicleFlatUpYMin
                || (pos - state.LastPos).sqrMagnitude > VehicleTeleportDistSqr)
            {
                return true;
            }

            if (!TryGetActiveReferenceCamera(out Camera? cam, out bool isOpticRendering))
                return true;

            Transform camTr = cam!.transform;
            Vector3 toVehicle = pos - camTr.position;
            float distSqr = toVehicle.sqrMagnitude;
            if (distSqr <= VehicleBehindThrottleDistSqr)
                return true;

            bool behindCamera = Vector3.Dot(camTr.forward, toVehicle) < 0f;
            if (!behindCamera)
            {
                if (distSqr <= VehicleFarThrottleDistSqr)
                    return true;
                if (isOpticRendering)
                    return true;
            }

            // Cap throttling to at most 1-in-2 FixedUpdates (25 Hz) on flat, steady terrain.
            if ((++state.ThrottleTick & 1) != 0)
            {
                VehicleSnapsThrottled++;
                __state.Track = false;
                return false;
            }
        }
        catch (Exception ex)
        {
            __state.Track = false;
            RuntimeGate.Fail(Settings.OptimizeCombatPhysics, ex, nameof(VehicleSnapToSurfacePrefix));
        }

        return true;
    }

    private static void VehicleSnapToSurfacePostfix(VehicleBase __instance, bool __runOriginal, VehicleSnapCallState __state)
    {
        if (!__runOriginal || !__state.Track || __instance == null)
            return;

        try
        {
            Transform vehicleTr = __instance.transform;
            Vector3 postPos = vehicleTr.position;
            VehicleSnapState state = _vehicleSnapCache.GetOrCreateValue(__instance);
            state.LastSnapDeltaY = state.HasBaseline
                ? Math.Abs(postPos.y - __state.PreSnapY)
                : float.MaxValue;
            state.LastPos = postPos;
            state.LastUpY = vehicleTr.up.y;
            state.HasBaseline = true;
            state.ThrottleTick = 0;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatPhysics, ex, nameof(VehicleSnapToSurfacePostfix));
        }
    }

    private static void VehicleInvalidateSnapStatePostfix(VehicleBase __instance)
    {
        if (__instance != null)
            _vehicleSnapCache.Remove(__instance);
    }
}
