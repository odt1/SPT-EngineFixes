namespace EngineFixes.Systems;

/// <summary>
/// Pure mapping for the audio bake-data reader batch size. Compiled into both EngineFixes.Client (netstandard2.1)
/// and EngineFixes.Tests (net10.0).
/// </summary>
public static class AudioLoadingMath
{
    /// <summary>The reader's native batch size, and the config sentinel for vanilla.</summary>
    public const int VanillaBatchSize = 300;

    /// <summary>Largest accepted batch size.</summary>
    public const int MaxBatchSize = 4800;

    /// <summary>Clamps a configured batch size to the accepted range; anything at or below the vanilla size is vanilla.</summary>
    public static int ConfiguredBatchSize(int configured)
    {
        if (configured <= VanillaBatchSize)
            return VanillaBatchSize;
        return configured > MaxBatchSize ? MaxBatchSize : configured;
    }

    /// <summary>
    /// Divisor the reader uses right now: the configured size only while a map loads, the vanilla size otherwise
    /// (outside loading the reader's batching must not change).
    /// </summary>
    public static int EffectiveBatchSize(int configuredBatchSize, bool mapLoading)
        => mapLoading ? ConfiguredBatchSize(configuredBatchSize) : VanillaBatchSize;
}
