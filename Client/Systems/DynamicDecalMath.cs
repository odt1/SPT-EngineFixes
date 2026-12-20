using System;
using System.Runtime.CompilerServices;

namespace EngineFixes.Systems;

/// <summary>
/// Pure-C# frustum, distance, and camera-motion culling math for DeferredDecalRenderer.
/// Zero Unity dependencies so it compiles directly into EngineFixes.Tests for offline verification.
/// </summary>
internal static class DynamicDecalMath
{
    public const float DefaultFallbackCullDistance = 60f;
    public const float MinCullDistance = 1f;
    public const float MinOpticFovDeg = 4f;
    public const float ReferenceOpticFovDeg = 60f;
    public const float MaxOpticZoomDistanceMultiplier = 3f;

    // Stationary camera thresholds: 5 cm translation, FOV-scaled rotation (< 1% viewport shift,
    // capped at ~0.57 deg), 0.05 deg FOV change, and 1e-4 aspect ratio delta.
    public const float StationaryPosDeltaSqr = 0.0025f;
    public const float MaxStationaryAngleRad = 0.01f;
    public const float StationaryViewportAngleFraction = 0.01f;
    public const float StationaryFovDeltaDeg = 0.05f;
    public const float StationaryAspectDelta = 1e-4f;
    private const float DegToRad = (float)(Math.PI / 180.0);

    /// <summary>
    /// Computes the exact circumscribed bounding sphere radius of a unit cube ([-0.5, 0.5]^3)
    /// scaled by (sx, sy, sz). Conservative across arbitrary rotations so rotated decal projectors
    /// are never falsely culled.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ComputeCubeBoundingRadius(float sx, float sy, float sz)
    {
        if (float.IsNaN(sx) || float.IsInfinity(sx)) sx = 0f;
        if (float.IsNaN(sy) || float.IsInfinity(sy)) sy = 0f;
        if (float.IsNaN(sz) || float.IsInfinity(sz)) sz = 0f;
        return 0.5f * (float)Math.Sqrt(sx * sx + sy * sy + sz * sz);
    }

    /// <summary>
    /// Computes the effective dynamic-decal cull distance for a camera.
    /// Main cameras honor vanilla _cullDistance verbatim; magnified OpticCamera instances scale
    /// distance smoothly with zoom (up to 3x within their narrow FOV cone) so bullet impacts
    /// stay visible on distant walls viewed through high-power scopes while 99%+ outside the
    /// narrow cone are culled.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ComputeEffectiveCullDistance(float baseCullDistance, bool isOpticCamera, float cameraFovDeg)
    {
        if (float.IsNaN(baseCullDistance) || float.IsInfinity(baseCullDistance))
            baseCullDistance = DefaultFallbackCullDistance;

        float clampedBase = baseCullDistance < MinCullDistance ? MinCullDistance : baseCullDistance;
        if (!isOpticCamera)
            return clampedBase;

        if (float.IsNaN(cameraFovDeg) || float.IsInfinity(cameraFovDeg) || cameraFovDeg <= 0f)
            return clampedBase;

        float clampedFov = cameraFovDeg < MinOpticFovDeg
            ? MinOpticFovDeg
            : (cameraFovDeg > ReferenceOpticFovDeg ? ReferenceOpticFovDeg : cameraFovDeg);
        float zoomScale = ReferenceOpticFovDeg / clampedFov;
        if (zoomScale < 1f) zoomScale = 1f;
        if (zoomScale > MaxOpticZoomDistanceMultiplier) zoomScale = MaxOpticZoomDistanceMultiplier;
        return clampedBase * zoomScale;
    }

    /// <summary>
    /// Computes the minimum unit-vector dot product for a stationary camera check, scaled by
    /// vertical FOV so high-zoom scopes (4-8 deg FOV) keep frustum-edge slip below 1% of viewport height.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ComputeStationaryMinDot(float cameraFovDeg)
    {
        float safeFov = (float.IsNaN(cameraFovDeg) || float.IsInfinity(cameraFovDeg) || cameraFovDeg <= 0f)
            ? MinOpticFovDeg
            : cameraFovDeg;
        float maxAngleRad = safeFov * DegToRad * StationaryViewportAngleFraction;
        if (maxAngleRad > MaxStationaryAngleRad)
            maxAngleRad = MaxStationaryAngleRad;
        return (float)Math.Cos(maxAngleRad);
    }

    /// <summary>
    /// Squared-distance + 6-plane frustum sphere test against 24 packed plane floats
    /// (6 planes of [nx, ny, nz, distance] matching Unity's Plane convention: n.p + d >= -r).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSphereVisible(
        float px,
        float py,
        float pz,
        float radius,
        float camX,
        float camY,
        float camZ,
        float cullDist,
        float[] planes24)
    {
        float r = radius < 0f ? 0f : radius;
        float dx = px - camX;
        float dy = py - camY;
        float dz = pz - camZ;
        float maxD = cullDist + r;
        if (dx * dx + dy * dy + dz * dz > maxD * maxD)
            return false;

        float negR = -r;
        for (int i = 0; i < 24; i += 4)
        {
            float dist = planes24[i] * px + planes24[i + 1] * py + planes24[i + 2] * pz + planes24[i + 3];
            if (dist < negR)
                return false;
        }

        return true;
    }

    /// <summary>
    /// True when the camera has not moved, rotated (pitch/yaw/roll), zoomed, or changed aspect
    /// past the FOV-scaled stationary thresholds and no dynamic decal has spawned, moved, or died
    /// since the last recorded buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldSkipCameraScan(
        bool bufferDirty,
        int decalsGen,
        int lastDecalsGen,
        bool bufferValid,
        float camX,
        float camY,
        float camZ,
        float lastCamX,
        float lastCamY,
        float lastCamZ,
        float fwdX,
        float fwdY,
        float fwdZ,
        float lastFwdX,
        float lastFwdY,
        float lastFwdZ,
        float upX,
        float upY,
        float upZ,
        float lastUpX,
        float lastUpY,
        float lastUpZ,
        float fov,
        float lastFov,
        float aspect,
        float lastAspect)
    {
        if (bufferDirty || !bufferValid || decalsGen != lastDecalsGen)
            return false;

        float dx = camX - lastCamX;
        float dy = camY - lastCamY;
        float dz = camZ - lastCamZ;
        if (dx * dx + dy * dy + dz * dz >= StationaryPosDeltaSqr)
            return false;

        if (Math.Abs(fov - lastFov) >= StationaryFovDeltaDeg)
            return false;

        if (Math.Abs(aspect - lastAspect) >= StationaryAspectDelta)
            return false;

        float minDot = ComputeStationaryMinDot(fov);
        float fwdDot = fwdX * lastFwdX + fwdY * lastFwdY + fwdZ * lastFwdZ;
        if (fwdDot <= minDot)
            return false;

        float upDot = upX * lastUpX + upY * lastUpY + upZ * lastUpZ;
        if (upDot <= minDot)
            return false;

        return true;
    }

    /// <summary>
    /// Exact visibility-set equality test (zero hash-collision risk) between the current
    /// scratch visibility list and the camera's previously recorded visibility list.
    /// </summary>
    public static bool VisibleSetsEqual(int[] current, int currentCount, int[]? previous, int previousCount)
    {
        if (currentCount != previousCount)
            return false;
        if (currentCount == 0)
            return true;
        if (previous == null || previous.Length < currentCount)
            return false;

        for (int i = 0; i < currentCount; i++)
        {
            if (current[i] != previous[i])
                return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves the slot index written by DeferredDecalRenderer.GetDynamicDecal just before
    /// _currentDynamicDecalIndex incremented modulo ringLength.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ResolveLastWrittenSlotIndex(int currentDynamicDecalIndex, int ringLength)
    {
        if (ringLength <= 0)
            return -1;
        int prev = currentDynamicDecalIndex - 1;
        if (prev < 0)
            prev += ringLength;
        return prev >= 0 && prev < ringLength ? prev : -1;
    }
}
