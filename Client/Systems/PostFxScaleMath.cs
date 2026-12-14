using System;

namespace EngineFixes.Systems;

/// <summary>
/// Pure math policies for Prism auto-exposure grid scaling and UltimateBloom input scaling.
/// Ported from rootdarkarchon's SPT-FuckTheseFX (MIT).
/// </summary>
internal static class PostFxScaleMath
{
    public static int ScaleExposure(int nativeSide, int percent)
    {
        if (nativeSide <= 0)
            return 1;

        percent = Math.Max(1, Math.Min(100, percent));
        // Preserve the game's integer division exactly at 100%, including its optional median-DOF input.
        if (percent == 100)
            return nativeSide;

        return Math.Max(1, (int)Math.Floor(nativeSide * (double)percent / 100.0));
    }

    public static void ResolveBloomDimensions(
        int sourceWidth,
        int sourceHeight,
        float scale,
        out int width,
        out int height)
    {
        width = sourceWidth;
        height = sourceHeight;
        if (sourceWidth <= 0 || sourceHeight <= 0)
            return;

        if (float.IsNaN(scale) || float.IsInfinity(scale))
            scale = 1f;

        scale = Math.Max(0.25f, Math.Min(1f, scale));
        if (scale >= 1f)
            return;

        width = Math.Max(1, (int)Math.Round(sourceWidth * (double)scale, MidpointRounding.AwayFromZero));
        height = Math.Max(1, (int)Math.Round(sourceHeight * (double)scale, MidpointRounding.AwayFromZero));
    }
}
