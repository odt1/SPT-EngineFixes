using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Ephemeral raid-start handoff cache allowing StaticLodCuller to pass its active LODGroup[]
/// scan to ShadowCasterCuller without running a duplicate FindObjectsByType&lt;LODGroup&gt;.
/// Cleared immediately upon consumption, TTL expiry, culler disable, raid exit, or shutdown
/// so no Unity object references are ever retained across raids.
/// </summary>
internal static class CullerBuildCache
{
    private static LODGroup[]? _lodGroups;
    private static float _storedAtSec = -1f;

    public static void StoreLodGroups(LODGroup[]? groups, float nowSec)
    {
        if (groups == null || groups.Length == 0 || float.IsNaN(nowSec) || float.IsInfinity(nowSec))
        {
            Clear();
            return;
        }

        _lodGroups = groups;
        _storedAtSec = nowSec;
    }

    public static bool TryTakeLodGroups(float nowSec, out LODGroup[]? groups)
    {
        LODGroup[]? cached = _lodGroups;
        float storedAt = _storedAtSec;
        _lodGroups = null;
        _storedAtSec = -1f;

        if (cached == null || CullerBuildPolicy.IsSharedCacheExpired(storedAt, nowSec))
        {
            groups = null;
            return false;
        }

        groups = cached;
        return true;
    }

    public static void ExpireIfStale(float nowSec)
    {
        if (_lodGroups != null && CullerBuildPolicy.IsSharedCacheExpired(_storedAtSec, nowSec))
            Clear();
    }

    public static void Clear()
    {
        _lodGroups = null;
        _storedAtSec = -1f;
    }
}
