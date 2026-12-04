using System;
using System.Runtime.CompilerServices;

namespace EngineFixes.Systems;

/// <summary>
/// Pure-C# conservative frustum visibility math for VolumetricLightRenderer Point and Spot lights.
/// Compiled into both EngineFixes.Client (netstandard2.1) and EngineFixes.Tests (net10.0) for
/// deterministic offline testing without a Unity runtime.
/// </summary>
internal static class VolumetricLightMath
{
    public const float MinLightRange = 0.001f;
    public const float BoundsPaddingMeters = 1.0f;
    public const float SpotAnglePaddingDeg = 2.0f;
    public const float AlwaysVisibleSpotAngleDeg = 175.0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

    /// <summary>
    /// Tests whether a bounding sphere intersects or lies inside all 6 inward-facing frustum planes.
    /// Plane layout: 6 planes * 4 floats (nx, ny, nz, d) where signed distance is dot(n, p) + d >= 0 inside.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSphereInsideFrustum(float[] planes24, float cx, float cy, float cz, float radius)
    {
        if (planes24 == null || planes24.Length < 24)
            return true;
        if (!IsFinite(cx) || !IsFinite(cy) || !IsFinite(cz) || !IsFinite(radius))
            return true;

        for (int i = 0; i < 24; i += 4)
        {
            float dist = planes24[i] * cx + planes24[i + 1] * cy + planes24[i + 2] * cz + planes24[i + 3];
            if (dist + radius < 0f)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Conservative point-light sphere vs frustum check with +1 m margin matching
    /// VolumetricLight.IsCameraInPointLightBounds().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsPointLightVisible(float[] planes24, float px, float py, float pz, float range)
    {
        if (!IsFinite(range) || range <= MinLightRange)
            return false;
        return IsSphereInsideFrustum(planes24, px, py, pz, range + BoundsPaddingMeters);
    }

    /// <summary>
    /// Conservative spotlight cone bounding-sphere vs frustum check.
    /// Encloses the entire cone (apex + base disk) for every spot angle using a sphere centered at
    /// apex + forward * (0.5 * range) with radius sqrt((0.5 * range)^2 + (range * tan(halfAngle))^2) + 1 m.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSpotLightVisible(
        float[] planes24,
        float px, float py, float pz,
        float fx, float fy, float fz,
        float range,
        float spotAngleDeg)
    {
        if (!IsFinite(range) || range <= MinLightRange)
            return false;
        if (!IsFinite(spotAngleDeg) || spotAngleDeg >= AlwaysVisibleSpotAngleDeg)
            return true;
        if (spotAngleDeg <= 0.01f)
            return false;

        float halfDeg = (spotAngleDeg + SpotAnglePaddingDeg) * 0.5f;
        if (halfDeg < 0.5f)
            halfDeg = 0.5f;
        else if (halfDeg > 89.0f)
            halfDeg = 89.0f;

        float halfRad = halfDeg * (MathF.PI / 180.0f);
        float halfRange = 0.5f * range;
        float baseRadius = range * MathF.Tan(halfRad);
        float boundRadius = MathF.Sqrt(halfRange * halfRange + baseRadius * baseRadius) + BoundsPaddingMeters;

        float cx = px + fx * halfRange;
        float cy = py + fy * halfRange;
        float cz = pz + fz * halfRange;
        return IsSphereInsideFrustum(planes24, cx, cy, cz, boundRadius);
    }
}
