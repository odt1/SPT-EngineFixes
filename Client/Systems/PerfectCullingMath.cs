using System;

namespace EngineFixes.Systems;

/// <summary>
/// Pure C# (zero-Unity) decision math for PerfectCullingFixes (ScreenDistanceSwitcher LOD bias floor
/// and AdaptiveGrid rock-lip/empty-cell fallback), compiled directly into both ODT-EngineFixes and
/// EngineFixes.Tests for offline unit verification.
/// </summary>
internal static class PerfectCullingMath
{
    public const float VanillaGridQueryRadius = 5.0f;
    public const float ExpandedGridQueryRadius = 7.0f;
    public const float MaxScreenSwitcherLodBias = 4.0f;

    /// <summary>
    /// Maximum distance squared from camera to the previous active cell's closest point to retain
    /// that cell when overlap cells exist but every LowPolyCollider snap ray is blocked (8 m).
    /// </summary>
    public const float RetainActiveWithOverlapMaxSqrDist = 64.0f;

    /// <summary>
    /// Maximum distance squared from camera to the previous active cell's closest point to retain
    /// that cell when the camera climbs slightly outside the adaptive grid overlap cube (12 m).
    /// </summary>
    public const float RetainActiveNoOverlapMaxSqrDist = 144.0f;

    /// <summary>
    /// Maximum distance squared from camera to a blocked overlap cell to snap to as geometric fallback (7 m).
    /// </summary>
    public const float BlockedOverlapFallbackMaxSqrDist = 49.0f;

    public static float ComputeGridQueryRadius(bool fixEnabled)
    {
        return fixEnabled ? ExpandedGridQueryRadius : VanillaGridQueryRadius;
    }

    public static float ComputeEffectiveScreenSwitcherLodBias(float qualityLodBias, float minFloor)
    {
        float safeQuality = float.IsNaN(qualityLodBias) || float.IsInfinity(qualityLodBias) || qualityLodBias <= 0f
            ? 2.0f
            : qualityLodBias;

        if (float.IsNaN(minFloor) || float.IsInfinity(minFloor) || minFloor <= 0f)
            return safeQuality;

        float clampedFloor = minFloor > MaxScreenSwitcherLodBias ? MaxScreenSwitcherLodBias : minFloor;
        return safeQuality < clampedFloor ? clampedFloor : safeQuality;
    }

    /// <summary>
    /// Decides how to recover when vanilla PerfectCullingCrossSceneSampler.RecomputeVisibilityJob.GetNearestOriented
    /// returns null (either because every LowPolyCollider snap ray hit a rock/wall lip, or because the camera
    /// moved slightly outside the 5 m overlap cube).
    /// Returns the fallback candidate index in [0, candidateCount) or -1; sets keepActiveCell=true when the
    /// prior active cell should be preserved instead of switching or clearing to null.
    /// </summary>
    public static int SelectFallbackCellIndex(
        ReadOnlySpan<float> candidateSqrDists,
        int candidateCount,
        bool hasActiveCell,
        bool insideActiveCell,
        float activeCellSqrDist,
        out bool keepActiveCell)
    {
        int count = candidateCount < 0 ? 0 : (candidateCount > candidateSqrDists.Length ? candidateSqrDists.Length : candidateCount);

        if (hasActiveCell)
        {
            float retainLimit = count > 0
                ? RetainActiveWithOverlapMaxSqrDist
                : RetainActiveNoOverlapMaxSqrDist;

            if (insideActiveCell
                || (!float.IsNaN(activeCellSqrDist) && !float.IsInfinity(activeCellSqrDist) && activeCellSqrDist >= 0f && activeCellSqrDist <= retainLimit))
            {
                keepActiveCell = true;
                return -1;
            }
        }

        keepActiveCell = false;
        if (count == 0)
            return -1;

        int bestIdx = -1;
        float bestSqr = BlockedOverlapFallbackMaxSqrDist;
        for (int i = 0; i < count; i++)
        {
            float d = candidateSqrDists[i];
            if (float.IsNaN(d) || float.IsInfinity(d) || d < 0f)
                continue;
            if (d <= bestSqr)
            {
                bestSqr = d;
                bestIdx = i;
            }
        }

        return bestIdx;
    }
}
