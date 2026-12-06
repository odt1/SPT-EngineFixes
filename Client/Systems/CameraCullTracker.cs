using System;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using EFT.CameraControl;
using EngineFixes.Config;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace EngineFixes.Systems;

/// <summary>
/// Shared Unity-side active-camera and multi-camera pre-cull tracker used by StaticLodCuller,
/// ShadowCasterCuller, and CombatPhysicsOpt (wrapping pure C# <see cref="CameraCullPolicy"/>).
/// Holds zero UnityEngine.Object references to guarantee clean raid teardown.
/// </summary>
internal sealed class CameraCullTracker
{
    private enum TrackMode : byte
    {
        Primary = 0,
        ExternalPrimary = 1,
        MultiCameraSuspended = 2,
    }

    private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr>? CachedPtrRef = BindCachedPtr();
    private static readonly AccessTools.FieldRef<OpticCameraManager, Coroutine?>? WarmUpRoutineRef = BindWarmUpRoutine();
    private static int _globalMultiCamSuspendUntilFrame = -1;

    private readonly string _tag;
    private int _suspendUntilFrame = -1;
    private int _lastExternalCamId;
    private int _lastExternalCamFrame = -1;
    private int _lastPrimaryCamFrame = -1;
    private TrackMode _mode;
    private int _loggedCameraId;

    public CameraCullTracker(string tag)
    {
        _tag = tag;
    }

    /// <summary>
    /// True while any culler is inside a multi-camera suspend grace window (allows CombatPhysicsOpt
    /// to pass through cleanly instead of distance-culling against a parked FPS Camera).
    /// </summary>
    public static bool IsMultiCameraSuspended => Time.frameCount <= _globalMultiCamSuspendUntilFrame;

    public static void ResetGlobalSuspend()
    {
        _globalMultiCamSuspendUntilFrame = -1;
    }

    public void Reset()
    {
        _suspendUntilFrame = -1;
        _lastExternalCamId = 0;
        _lastExternalCamFrame = -1;
        _lastPrimaryCamFrame = -1;
        _mode = TrackMode.Primary;
        _loggedCameraId = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

    private static AccessTools.FieldRef<OpticCameraManager, Coroutine?>? BindWarmUpRoutine()
    {
        try
        {
            return AccessTools.FieldRefAccess<OpticCameraManager, Coroutine?>("_warmUpRoutine");
        }
        catch
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsOpticWarmingUp(OpticCameraManager ocm)
    {
        return WarmUpRoutineRef == null || WarmUpRoutineRef(ocm) != null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsUnityAlive(UnityEngine.Object? obj)
    {
        if (obj is null)
            return false;
        return CachedPtrRef != null ? CachedPtrRef(obj) != IntPtr.Zero : obj != null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsActiveCamera(Camera? cam)
    {
        return IsUnityAlive(cam) && cam!.isActiveAndEnabled;
    }

    private static bool IsAuxiliaryTargetTexture(RenderTexture rt)
    {
        TextureDimension dim = rt.dimension;
        bool isNon2D = dim != TextureDimension.Tex2D && dim != TextureDimension.Tex2DArray;
        GraphicsFormat gf = rt.graphicsFormat;
        // Depth/shadowmap RTs have GraphicsFormat.None (1 icall, no 72 B RenderTextureDescriptor copy);
        // 1-2 channel RTs (RFloat/RHalf/R8/RGFloat) are data/mask buffers rather than RGB color viewports.
        bool isNonColor = gf == GraphicsFormat.None || GraphicsFormatUtility.GetColorComponentCount(gf) < 3u;
        return CameraCullPolicy.IsAuxiliaryTargetTexture(isNon2D, isNonColor, rt.width, rt.height);
    }

    private static ExternalCameraKind ClassifyExternalCamera(Camera cam, int managedLayerMask)
    {
        // Short-circuit cheap Camera properties before touching cam.targetTexture so non-Game and
        // disjoint-layer cameras (ReflectionProbe, ItemIconCreator, AreaLight clear pass) exit early.
        // Do NOT reject !cam.isActiveAndEnabled: Camera.onPreCull only fires for cameras actually
        // rendering, including disabled manual Camera.Render() world/freecam/screenshot cameras.
        if (cam.cameraType != CameraType.Game)
            return ExternalCameraKind.None;
        int mask = cam.cullingMask;
        if ((mask & managedLayerMask) == 0)
            return ExternalCameraKind.None;

        RenderTexture? rt = cam.targetTexture;
        bool hasRt = IsUnityAlive(rt);
        bool isAuxRt = hasRt && IsAuxiliaryTargetTexture(rt!);
        return CameraCullPolicy.ClassifyExternalCamera(
            isGameCameraType: true,
            isOrthographic: cam.orthographic,
            cullingMask: mask,
            managedLayerMask: managedLayerMask,
            hasTargetTexture: hasRt,
            isAuxiliaryTargetTexture: isAuxRt);
    }

    public PreCullCameraAction DecidePreCull(
        Camera cam,
        int managedLayerMask,
        ManualLogSource? log,
        out Camera? primaryCam,
        out Camera? activeOpticCam)
    {
        CameraManager? camMgr = CameraManager.Exist ? CameraManager.Instance : null;
        Camera? camMgrCam = camMgr?.Camera;
        bool mainAlive = IsUnityAlive(camMgrCam);
        bool isMainCam = mainAlive && ReferenceEquals(cam, camMgrCam);
        bool mainActive = mainAlive && camMgrCam!.isActiveAndEnabled;

        OpticCameraManager? ocm = camMgr?.OpticCameraManager;
        Camera? rawOpticCam = ocm?.Camera;
        bool isOpticCam = IsUnityAlive(rawOpticCam) && ReferenceEquals(cam, rawOpticCam);
        bool opticRendering = ocm != null
            && (ocm.IsAnyOpticCameraRendering || (IsActiveCamera(rawOpticCam) && !IsOpticWarmingUp(ocm)));

        int frame = Time.frameCount;
        bool hasPrimarySameFrame = _lastPrimaryCamFrame == frame;
        bool hasOtherExternalSameFrame = false;
        bool isWorldPerspective = false;
        bool isWorldOrthographic = false;

        if (isMainCam)
        {
            hasOtherExternalSameFrame = _lastExternalCamFrame == frame;
            _lastPrimaryCamFrame = frame;
        }
        else if (isOpticCam)
        {
            if (opticRendering && !mainActive)
            {
                int camId = cam.GetInstanceID();
                hasOtherExternalSameFrame = _lastExternalCamFrame == frame && _lastExternalCamId != camId;
                _lastExternalCamId = camId;
                _lastExternalCamFrame = frame;
            }
            else if (opticRendering && mainActive)
            {
                hasOtherExternalSameFrame = _lastExternalCamFrame == frame;
            }
        }
        else
        {
            ExternalCameraKind extKind = ClassifyExternalCamera(cam, managedLayerMask);
            isWorldPerspective = extKind == ExternalCameraKind.WorldPerspective;
            isWorldOrthographic = extKind == ExternalCameraKind.WorldOrthographic;
            if (extKind != ExternalCameraKind.None)
            {
                int camId = cam.GetInstanceID();
                hasOtherExternalSameFrame = _lastExternalCamFrame == frame && _lastExternalCamId != camId;
                _lastExternalCamId = camId;
                _lastExternalCamFrame = frame;
            }
        }

        PreCullCameraAction action = CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: isMainCam,
            isCullingOpticCam: isOpticCam,
            isOpticRendering: opticRendering,
            isMainCamActive: mainActive,
            isCullingWorldPerspective: isWorldPerspective,
            currentFrame: frame,
            suspendUntilFrame: _suspendUntilFrame,
            hasOtherExternalWorldCamThisFrame: hasOtherExternalSameFrame,
            hasPrimaryCamThisFrame: hasPrimarySameFrame,
            isCullingWorldOrthographic: isWorldOrthographic);

        primaryCam = camMgrCam;
        activeOpticCam = (opticRendering && IsActiveCamera(rawOpticCam)) ? rawOpticCam : null;

        if (action == PreCullCameraAction.SuspendForMultiCamera)
        {
            int until = frame + CameraCullPolicy.ExternalCameraSuspendGraceFrames;
            _suspendUntilFrame = until;
            if (until > _globalMultiCamSuspendUntilFrame)
                _globalMultiCamSuspendUntilFrame = until;
            LogTransition(TrackMode.MultiCameraSuspended, cam, log);
        }

        return action;
    }

    public void LogActiveMode(PreCullCameraAction action, Camera targetCam, ManualLogSource? log)
    {
        TrackMode mode = action == PreCullCameraAction.EvaluatePrimary
            ? TrackMode.Primary
            : TrackMode.ExternalPrimary;
        LogTransition(mode, targetCam, log);
    }

    private void LogTransition(TrackMode mode, Camera cam, ManualLogSource? log)
    {
        if (mode == _mode)
        {
            if (mode != TrackMode.ExternalPrimary)
                return;
            int id = cam.GetInstanceID();
            if (id == _loggedCameraId)
                return;
            _loggedCameraId = id;
        }
        else
        {
            _mode = mode;
            _loggedCameraId = mode == TrackMode.ExternalPrimary ? cam.GetInstanceID() : 0;
        }

        if (Settings.DetailedPatchLogging == null || !Settings.DetailedPatchLogging.Value)
            return;

        if (mode == TrackMode.ExternalPrimary)
        {
            log?.LogInfo(
                $"[{_tag}] Tracking external primary camera '{cam.name}' " +
                $"(targetTexture={IsUnityAlive(cam.targetTexture)}, cullingMask=0x{cam.cullingMask:X8}).");
        }
        else if (mode == TrackMode.MultiCameraSuspended)
        {
            log?.LogInfo(
                $"[{_tag}] Suspending culling for multi-camera frame due to '{cam.name}' " +
                $"(targetTexture={IsUnityAlive(cam.targetTexture)}, cullingMask=0x{cam.cullingMask:X8}).");
        }
        else
        {
            log?.LogInfo($"[{_tag}] Resumed primary camera '{cam.name}'.");
        }
    }
}
