namespace EngineFixes.Systems;

/// <summary>
/// Action decided by <see cref="CameraCullPolicy.DecidePreCullAction"/> for a single Camera.onPreCull callback.
/// </summary>
internal enum PreCullCameraAction : byte
{
    Ignore = 0,
    EvaluatePrimary = 1,
    EvaluateExternalPrimary = 2,
    SuspendForMultiCamera = 3,
}

/// <summary>
/// Classification of an unrecognized external camera observed during Camera.onPreCull.
/// </summary>
internal enum ExternalCameraKind : byte
{
    None = 0,
    WorldPerspective = 1,
    WorldOrthographic = 2,
}

/// <summary>
/// Pure C# active-camera and multi-camera safety classification policy shared by StaticLodCuller and
/// ShadowCasterCuller (zero UnityEngine/BepInEx dependencies; compiled directly into both
/// EngineFixes.Client and EngineFixes.Tests).
/// </summary>
internal static class CameraCullPolicy
{
    /// <summary>
    /// Number of frames primary/external culling remains suspended after observing a second live
    /// world-rendering camera in the same frame so cameras (including 15-30 Hz throttled secondary
    /// cameras) do not ping-pong force/unforce state.
    /// </summary>
    public const int ExternalCameraSuspendGraceFrames = 20;

    /// <summary>
    /// Minimum RenderTexture width/height (px) for a targetTexture camera to be treated as a real
    /// world camera rather than a tiny probe/luminance/exposure auxiliary render.
    /// </summary>
    public const int MinWorldRenderTextureDimension = 128;

    /// <summary>
    /// Classifies whether a camera's RenderTexture is an auxiliary offscreen buffer (cubemap,
    /// volume, shadowmap, depth-only, or tiny probe) rather than a real world color viewport.
    /// </summary>
    public static bool IsAuxiliaryTargetTexture(
        bool isNon2DDimension,
        bool isDepthOrShadowFormat,
        int width,
        int height)
    {
        return isNon2DDimension
            || isDepthOrShadowFormat
            || width < MinWorldRenderTextureDimension
            || height < MinWorldRenderTextureDimension;
    }

    /// <summary>
    /// Returns true iff an unrecognized camera is an active perspective Game camera that renders
    /// at least one layer managed by the culler into either the screen or a full color viewport RT.
    /// Auxiliary cameras (disabled manual-Render cameras, orthographic cameras, UI/Weapon Preview
    /// cameras, cubemap/shadowmap/depth/tiny-RT cameras) return false.
    /// </summary>
    public static bool IsWorldPerspectiveCamera(
        bool isActiveAndEnabled,
        bool isGameCameraType,
        bool isOrthographic,
        int cullingMask,
        int managedLayerMask,
        bool hasTargetTexture,
        bool isAuxiliaryTargetTexture)
    {
        if (!isActiveAndEnabled || !isGameCameraType || isOrthographic)
            return false;
        if ((cullingMask & managedLayerMask) == 0)
            return false;
        if (hasTargetTexture && isAuxiliaryTargetTexture)
            return false;
        return true;
    }

    /// <summary>
    /// Classifies an unrecognized camera observed during Camera.onPreCull (including disabled
    /// manual-Render cameras, because Camera.onPreCull only fires when a camera is actively
    /// rendering):
    /// - WorldPerspective: perspective Game camera rendering managed layers into either the screen
    ///   or a full color 2D viewport RT (can replace an inactive MainCamera or suspend multi-camera).
    /// - WorldOrthographic: orthographic Game camera rendering managed layers into either the
    ///   screen or a full color 2D viewport RT (cannot use perspective frustum/LOD math, so always
    ///   suspends culling so orthographic map/photo/freecam views never see stale culled geometry).
    /// - None: auxiliary cameras (non-Game cameraType, disjoint layer mask, or auxiliary
    ///   cubemap/shadowmap/depth/tiny RT).
    /// </summary>
    public static ExternalCameraKind ClassifyExternalCamera(
        bool isGameCameraType,
        bool isOrthographic,
        int cullingMask,
        int managedLayerMask,
        bool hasTargetTexture,
        bool isAuxiliaryTargetTexture)
    {
        if (!isGameCameraType)
            return ExternalCameraKind.None;
        if ((cullingMask & managedLayerMask) == 0)
            return ExternalCameraKind.None;
        if (hasTargetTexture && isAuxiliaryTargetTexture)
            return ExternalCameraKind.None;
        return isOrthographic
            ? ExternalCameraKind.WorldOrthographic
            : ExternalCameraKind.WorldPerspective;
    }

    /// <summary>
    /// Decides how a culler should respond to a Camera.onPreCull callback:
    /// - Known OpticCamera is checked by identity first so unscope transitions and IE_PreWarm never
    ///   masquerade as external world cameras. When OpticCamera is actively rendering while
    ///   MainCamera is disabled (e.g. standalone AttachToCamera or a mod disabling only FPS Camera),
    ///   it participates as an external world camera so LODs/shadows are never stranded or torn.
    /// - Known MainCamera evaluates primary culling unless another external world camera rendered in
    ///   the same frame (suspends immediately) or a multi-camera suspend grace window is active.
    /// - Unrecognized orthographic world cameras immediately suspend culling so they never observe
    ///   stale perspective-culled geometry.
    /// - Unrecognized world perspective cameras replace primary culling when MainCamera is inactive
    ///   (separate freecam / Killcam / UnityExplorer camera), or immediately suspend culling when
    ///   rendering alongside an active/culling MainCamera or another external world camera.
    /// </summary>
    public static PreCullCameraAction DecidePreCullAction(
        bool isCullingMainCam,
        bool isCullingOpticCam,
        bool isOpticRendering,
        bool isMainCamActive,
        bool isCullingWorldPerspective,
        int currentFrame,
        int suspendUntilFrame,
        bool hasOtherExternalWorldCamThisFrame = false,
        bool hasPrimaryCamThisFrame = false,
        bool isCullingWorldOrthographic = false)
    {
        if (isCullingOpticCam)
        {
            if (!isOpticRendering)
                return PreCullCameraAction.Ignore;
            if (isMainCamActive)
            {
                if (hasOtherExternalWorldCamThisFrame)
                    return PreCullCameraAction.SuspendForMultiCamera;
                if (currentFrame <= suspendUntilFrame)
                    return PreCullCameraAction.Ignore;
                return PreCullCameraAction.EvaluatePrimary;
            }

            if (hasPrimaryCamThisFrame || hasOtherExternalWorldCamThisFrame)
                return PreCullCameraAction.SuspendForMultiCamera;
            if (currentFrame <= suspendUntilFrame)
                return PreCullCameraAction.Ignore;
            return PreCullCameraAction.EvaluateExternalPrimary;
        }

        if (isCullingMainCam)
        {
            if (hasOtherExternalWorldCamThisFrame)
                return PreCullCameraAction.SuspendForMultiCamera;
            if (currentFrame <= suspendUntilFrame)
                return PreCullCameraAction.Ignore;
            return PreCullCameraAction.EvaluatePrimary;
        }

        if (isCullingWorldOrthographic)
            return PreCullCameraAction.SuspendForMultiCamera;

        if (!isCullingWorldPerspective)
            return PreCullCameraAction.Ignore;

        if (isMainCamActive || hasPrimaryCamThisFrame || hasOtherExternalWorldCamThisFrame)
            return PreCullCameraAction.SuspendForMultiCamera;

        if (currentFrame <= suspendUntilFrame)
            return PreCullCameraAction.Ignore;

        return PreCullCameraAction.EvaluateExternalPrimary;
    }
}
