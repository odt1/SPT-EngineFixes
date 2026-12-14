namespace EngineFixes.Systems;

/// <summary>
/// Pure policy helpers for <see cref="OpticFixes"/> (compiled directly into offline unit tests).
/// </summary>
internal static class OpticSightPolicy
{
    /// <summary>
    /// Classifies whether an <c>OpticSight</c> activation is a rogue prefab hijack (e.g. a
    /// broken scope bundle shipped with <c>OpticSight.enabled == true</c> such as
    /// <c>scope_30mm_march_f_shorty_1_8x24</c>) rather than a legitimate player optic.
    /// </summary>
    internal static bool ShouldBlockOpticSightEnable(
        bool isLootLayer,
        bool hasWeaponModPoolParent,
        bool hasWeaponPrefabParent,
        bool isAiBotOwned,
        bool isAdjustableOptic,
        bool hasInitializedZoomHandler)
    {
        if (isLootLayer)
            return true;

        if (hasWeaponModPoolParent && !hasWeaponPrefabParent)
            return true;

        if (isAiBotOwned)
            return true;

        if (isAdjustableOptic && !hasInitializedZoomHandler)
            return true;

        return false;
    }
}
