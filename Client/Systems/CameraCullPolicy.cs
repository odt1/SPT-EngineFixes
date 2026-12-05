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
/// Pure C# active-camera and multi-camera safety classification policy shared by StaticLodCuller and
/// ShadowCasterCuller (zero UnityEngine/BepInEx dependencies; compiled directly into both
/// EngineFixes.Client and EngineFixes.Tests).
/// </summary>
internal static class CameraCullPolicy
{
    /// <summary>
    /// Number of frames primary/external culling remains suspended after observing a second live
    /// world-rendering camera in the same frame so cameras do not ping-pong force/unforce state.
    /// </summary>
    public const int ExternalCameraSuspendGraceFrames = 2;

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
    /// Decides how a culler should respond to a Camera.onPreCull callback:
    /// - Known OpticCamera is checked by identity first so unscope transitions and IE_PreWarm never
    ///   masquerade as external world cameras.
    /// - Known MainCamera evaluates primary culling unless inside a multi-camera suspend window.
    /// - Unrecognized world perspective cameras replace primary culling when MainCamera is inactive
    ///   (separate freecam / Killcam / UnityExplorer camera), or immediately suspend culling when
    ///   rendering alongside an active MainCamera or another external world camera in the same frame.
    /// </summary>
    public static PreCullCameraAction DecidePreCullAction(
        bool isCullingMainCam,
        bool isCullingOpticCam,
        bool isOpticRendering,
        bool isMainCamActive,
        bool isCullingWorldPerspective,
        int currentFrame,
        int suspendUntilFrame,
        bool hasOtherExternalWorldCamThisFrame = false)
    {
        if (isCullingOpticCam)
        {
            if (!isOpticRendering)
                return PreCullCameraAction.Ignore;
            if (currentFrame <= suspendUntilFrame)
                return PreCullCameraAction.Ignore;
            return isMainCamActive ? PreCullCameraAction.EvaluatePrimary : PreCullCameraAction.Ignore;
        }

        if (isCullingMainCam)
        {
            if (currentFrame <= suspendUntilFrame)
                return PreCullCameraAction.Ignore;
            return PreCullCameraAction.EvaluatePrimary;
        }

        if (!isCullingWorldPerspective)
            return PreCullCameraAction.Ignore;

        if (isMainCamActive || hasOtherExternalWorldCamThisFrame)
            return PreCullCameraAction.SuspendForMultiCamera;

        if (currentFrame <= suspendUntilFrame)
            return PreCullCameraAction.Ignore;

        return PreCullCameraAction.EvaluateExternalPrimary;
    }
}
