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
        bool isNonLocalPlayerOwned,
        bool isAdjustableOptic,
        bool hasInitializedZoomHandler)
    {
        if (isLootLayer)
            return true;

        if (hasWeaponModPoolParent && !hasWeaponPrefabParent)
            return true;

        if (isNonLocalPlayerOwned)
            return true;

        if (isAdjustableOptic && !hasInitializedZoomHandler)
            return true;

        return false;
    }

    /// <summary>
    /// Decides whether vanilla Unity PostProcessing v2 ScreenSpaceReflections should be suppressed
    /// on the active camera. Only targets the magnified BaseOpticCamera and yields whenever a
    /// third-party SSR replacement (such as FTFX Stochastic GGX SSR or ReflectSix Reflections In
    /// Scopes) actively handles optic SSR on that camera.
    /// </summary>
    internal static bool ShouldDisableOpticSsr(
        bool isOpticCamera,
        bool ftfxOpticSsrActive,
        bool reflectSixOpticSsrActive = false)
    {
        return isOpticCamera && !ftfxOpticSsrActive && !reflectSixOpticSsrActive;
    }
}
