using System;
using System.Collections.Generic;

namespace EngineFixes.Systems;

/// <summary>
/// Pure math and external-ownership state machine for DistantShadow resolution and stratified PCF sampling.
/// Ported from rootdarkarchon's SPT-FuckTheseFX (MIT) and extended with CPU-precomputed Gaussian weights.
/// </summary>
internal static class DistantShadowSampleMath
{
    internal const float GaussCos = 0.986143f;
    internal const float GaussSin = 0.165896f;

    public static int SelectSampleCount(int resolution, int quarter, int half, int full)
    {
        int raw = resolution == 0 ? quarter : (resolution == 1 ? half : full);
        if (raw < 1)
            return 1;
        if (raw > 25)
            return 25;
        return raw;
    }

    /// <summary>
    /// Builds 25 tap coordinates (first <paramref name="count"/> active) stratified across EFT's native
    /// 5x5 footprint centered at (-0.5, -0.5) with width 5 texels. At 25, reproduces the exact native grid.
    /// </summary>
    public static (float X, float Y)[] ComputeTapCoords(int count)
    {
        if (count < 1)
            count = 1;
        else if (count > 25)
            count = 25;

        var taps = new (float X, float Y)[25];
        if (count == 25)
        {
            for (int i = 0; i < 25; i++)
                taps[i] = ((i % 5) - 2.5f, (i / 5) - 2.5f);
            return taps;
        }

        int rows = Math.Max(1, (int)Math.Round(Math.Sqrt(count), MidpointRounding.ToEven));
        int index = 0;
        for (int y = 0; y < rows; y++)
        {
            int columns = (count / rows) + (y < (count % rows) ? 1 : 0);
            float start = (float)index / count;
            float height = (float)columns / count;
            for (int x = 0; x < columns; x++)
            {
                taps[index++] = (
                    -3f + (5f * (x + 0.5f) / columns),
                    -3f + (5f * (start + (height * 0.5f))));
            }
        }

        return taps;
    }

    /// <summary>
    /// Precomputes both uniform and rotated Gaussian tap arrays (length 25; first <paramref name="count"/> active)
    /// with normalized weights so the GPU shader never evaluates rotation, <c>exp()</c>, or normalization divides per pixel.
    /// </summary>
    public static void ComputePreweightedTaps(
        int count,
        out (float X, float Y, float Weight)[] uniformTaps,
        out (float X, float Y, float Weight)[] gaussTaps)
    {
        if (count < 1)
            count = 1;
        else if (count > 25)
            count = 25;

        (float X, float Y)[] coords = ComputeTapCoords(count);
        uniformTaps = new (float X, float Y, float Weight)[25];
        gaussTaps = new (float X, float Y, float Weight)[25];

        float invCount = 1f / count;
        double sumGauss = 0.0;
        var rawWeights = new double[count];
        var rotX = new float[count];
        var rotY = new float[count];

        for (int i = 0; i < count; i++)
        {
            float tx = coords[i].X;
            float ty = coords[i].Y;
            uniformTaps[i] = (tx, ty, invCount);

            float rx = GaussCos * tx - GaussSin * ty;
            float ry = GaussSin * tx + GaussCos * ty;
            double w = Math.Exp(-0.5 * ((double)rx * rx + (double)ry * ry));
            rotX[i] = rx;
            rotY[i] = ry;
            rawWeights[i] = w;
            sumGauss += w;
        }

        double invGauss = sumGauss > 0.0 ? 1.0 / sumGauss : invCount;
        for (int i = 0; i < count; i++)
        {
            gaussTaps[i] = (rotX[i], rotY[i], (float)(rawWeights[i] * invGauss));
        }
    }

    /// <summary>
    /// Copies all entries from <paramref name="source"/> into <paramref name="destination"/> and clears
    /// <paramref name="source"/> before callers iterate the snapshot, preventing
    /// <see cref="InvalidOperationException"/> when re-entrant Harmony hooks mutate <paramref name="source"/>.
    /// </summary>
    public static void DrainSnapshot<TKey, TValue>(
        Dictionary<TKey, TValue> source,
        List<KeyValuePair<TKey, TValue>> destination)
        where TKey : notnull
    {
        destination.Clear();
        if (source.Count == 0)
            return;

        foreach (KeyValuePair<TKey, TValue> pair in source)
            destination.Add(pair);
        source.Clear();
    }
}

/// <summary>
/// Preserves the last externally selected <c>DistantShadow.CurrentMaskResolution</c> so disabling
/// EngineFixes' override restores vanilla (or another mod's) resolution cleanly without fighting external writes.
/// </summary>
internal sealed class DistantShadowResolutionState
{
    private bool _owned;
    private int _external;
    private int _applied;

    public int Select(int current, int requested)
    {
        if (requested < 0 || requested > 2)
        {
            int restored = _owned && current == _applied ? _external : current;
            _owned = false;
            return restored;
        }

        if (!_owned || current != _applied)
            _external = current;

        _owned = true;
        _applied = requested;
        return requested;
    }
}
