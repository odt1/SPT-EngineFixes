using System;

namespace EngineFixes.Systems;

/// <summary>
/// Pure C# shadow-culling and DistantShadow idle-gate math (zero UnityEngine/BepInEx dependencies;
/// compiled directly into both EngineFixes.Client and EngineFixes.Tests).
/// </summary>
internal static class ShadowCullMath
{
    // Minimum floor of 15 m plus 15 m cushion so shadow casters entering QualitySettings.shadowDistance
    // are always re-enabled before any directional shadow can sample them.
    public const float MinShadowFloor = 15f;
    public const float KeepCushion = 15f;
    public const float HysteresisBand = 10f;

    // Layers excluded from all directional lights (e.g. EFT Layer 21 CullingMask) but still included
    // in local Point/Spot/Area shadow lights stay active only within local light range (40 m keep,
    // 50 m hide), independent of sun shadowDistance.
    public const float LocalOnlyKeepDistance = 40f;
    public const float LocalOnlyHideDistance = LocalOnlyKeepDistance + HysteresisBand;

    // DistantShadow idle gate defaults and safe lower bounds: pause restarting the 68k-object depth
    // pass once warmup completes until the sun moves >= 2.0 deg or the player camera moves >= 120 m
    // (inside the 1000 m x 1000 m DistantShadow map).
    public const float DefaultDistantSunDeltaDeg = 2.0f;
    public const float DefaultDistantCamMoveMeters = 120f;
    public const float MinDistantSunDeltaDeg = 0.1f;
    public const float MinDistantCamMoveMeters = 10f;

    public enum ShadowLayerKind : byte
    {
        Directional = 0,
        LocalOnly = 1,
        Dead = 2,
    }

    public static float KeepDistance(float shadowDistance)
    {
        if (!float.IsFinite(shadowDistance) || shadowDistance < 0f)
            shadowDistance = 0f;
        return Math.Max(shadowDistance, MinShadowFloor) + KeepCushion;
    }

    public static float HideDistance(float keepDistance) => keepDistance + HysteresisBand;

    public static float ClampDistantSunDeltaDeg(float degrees) =>
        float.IsFinite(degrees) ? Math.Max(MinDistantSunDeltaDeg, degrees) : DefaultDistantSunDeltaDeg;

    public static float ClampDistantCamMoveMeters(float meters) =>
        float.IsFinite(meters) ? Math.Max(MinDistantCamMoveMeters, meters) : DefaultDistantCamMoveMeters;

    /// <summary>
    /// Cell hysteresis transition: returns true when the cell should be culled, false when active.
    /// </summary>
    public static bool NextCellState(bool wasOff, float nearDistance, float keepDistance, float hideDistance)
    {
        if (nearDistance <= keepDistance)
            return false;
        if (nearDistance > hideDistance)
            return true;
        return wasOff;
    }

    /// <summary>
    /// Sqrt-free cell hysteresis transition matching NextCellState(wasOff, sqrt(distSqr) - radius, keep, hide).
    /// Non-finite distSqr or radius safely keeps the cell active.
    /// </summary>
    public static bool NextCellStateSqr(bool wasOff, float distSqr, float radius, float keepDistance, float hideDistance)
    {
        if (!float.IsFinite(distSqr) || !float.IsFinite(radius))
            return false;
        float limit = (wasOff ? keepDistance : hideDistance) + radius;
        if (limit < 0f)
            return true;
        return distSqr > limit * limit;
    }

    /// <summary>
    /// A layer excluded from every directional and shadow-casting light in the scene can never
    /// contribute to any shadow map (for example EFT's Layer 21 CullingMask on Streets).
    /// </summary>
    public static bool IsDeadLayer(int combinedShadowLightMask, int layer) =>
        combinedShadowLightMask != 0 && (uint)layer < 32u && (combinedShadowLightMask & (1 << layer)) == 0;

    /// <summary>
    /// Separates directional shadow layers (culled at sun shadowDistance + cushion) from layers
    /// excluded from directional lights: LocalOnly (cast only by local Point/Spot/Area shadow lights,
    /// culled at LocalOnlyKeepDistance/LocalOnlyHideDistance) vs truly Dead (permanently disabled).
    /// </summary>
    public static ShadowLayerKind ClassifyShadowLayer(int directionalShadowMask, int localShadowMask, int layer)
    {
        if ((uint)layer >= 32u || directionalShadowMask == 0)
            return ShadowLayerKind.Directional;
        int bit = 1 << layer;
        if ((directionalShadowMask & bit) != 0)
            return ShadowLayerKind.Directional;
        return (localShadowMask & bit) != 0 ? ShadowLayerKind.LocalOnly : ShadowLayerKind.Dead;
    }

    public static bool IsTinyProp(float boundsMaxAxis, float minSizeMeters) =>
        minSizeMeters > 0f && float.IsFinite(boundsMaxAxis) && boundsMaxAxis < minSizeMeters;

    /// <summary>
    /// Uses squared chord length between unit vectors in double precision instead of float dot(a, b)
    /// near 1.0 to avoid catastrophic cancellation at small angles like 0.25 deg.
    /// </summary>
    public static bool ShouldResumeDistantShadow(
        double idleSunX, double idleSunY, double idleSunZ,
        double curSunX, double curSunY, double curSunZ,
        double idleCamX, double idleCamY, double idleCamZ,
        double curCamX, double curCamY, double curCamZ,
        double sunDeltaDeg, double camMoveMeters)
    {
        double idleLenSqr = idleSunX * idleSunX + idleSunY * idleSunY + idleSunZ * idleSunZ;
        double curLenSqr = curSunX * curSunX + curSunY * curSunY + curSunZ * curSunZ;
        if (!(idleLenSqr > 1e-6) || !(curLenSqr > 1e-6))
            return true;

        double invIdle = 1.0 / Math.Sqrt(idleLenSqr);
        double invCur = 1.0 / Math.Sqrt(curLenSqr);
        double dx = curSunX * invCur - idleSunX * invIdle;
        double dy = curSunY * invCur - idleSunY * invIdle;
        double dz = curSunZ * invCur - idleSunZ * invIdle;
        double chordSqr = dx * dx + dy * dy + dz * dz;

        double clampedDeg = Math.Min(180.0, Math.Max(0.0, sunDeltaDeg));
        double halfRad = clampedDeg * (Math.PI / 360.0);
        double chordLimit = 2.0 * Math.Sin(halfRad);
        if (!(chordSqr < chordLimit * chordLimit))
            return true;

        double cdx = curCamX - idleCamX;
        double cdy = curCamY - idleCamY;
        double cdz = curCamZ - idleCamZ;
        double camDistSqr = cdx * cdx + cdy * cdy + cdz * cdz;
        double camLimit = Math.Max(0.0, camMoveMeters);
        return !(camDistSqr < camLimit * camLimit);
    }
}
