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

/// <summary>Outcome of one <see cref="ClipLayoutCheck.Sample"/>.</summary>
public enum ClipLayoutState : byte
{
    /// <summary>Everything seen so far agrees, but not enough (or not varied enough) to trust the offsets.</summary>
    Pending = 0,

    /// <summary>The offsets are trusted; later samples are not needed.</summary>
    Verified = 1,

    /// <summary>The native bytes contradict the managed getters (or are not booleans): the layout is not the verified one.</summary>
    Mismatch = 2,
}

/// <summary>
/// Decides whether the native <c>SampleClip</c> flag bytes can be trusted, from raw reads compared with the managed
/// <c>AudioClip.loadInBackground</c> / <c>preloadAudioData</c> getters. One agreeing clip proves little (two zero bytes agree
/// with every clip that has both options off, which is also what a shifted layout reading unrelated zeros looks like), so the
/// layout is verified only after <see cref="SamplesRequired"/> agreeing clips that include one with <c>preloadAudioData</c> on
/// and one with it off. Compiled into both EngineFixes.Client (netstandard2.1) and EngineFixes.Tests (net10.0).
/// </summary>
public sealed class ClipLayoutCheck
{
    /// <summary>Agreeing clips needed before the layout is trusted.</summary>
    public const int SamplesRequired = 8;

    private int _samples;
    private bool _sawPreloadOn;
    private bool _sawPreloadOff;
    private ClipLayoutState _state;

    /// <summary>Compares one clip's raw native bytes with its managed getters and returns the state after it.</summary>
    public ClipLayoutState Sample(byte nativeBackground, byte nativePreload, bool managedBackground, bool managedPreload)
    {
        if (_state != ClipLayoutState.Pending)
            return _state;

        if (nativeBackground > 1 || nativePreload > 1
            || (nativeBackground != 0) != managedBackground
            || (nativePreload != 0) != managedPreload)
        {
            _state = ClipLayoutState.Mismatch;
            return _state;
        }

        _samples++;
        if (nativePreload != 0)
            _sawPreloadOn = true;
        else
            _sawPreloadOff = true;

        if (_samples >= SamplesRequired && _sawPreloadOn && _sawPreloadOff)
            _state = ClipLayoutState.Verified;
        return _state;
    }

    /// <summary>Forgets every sample.</summary>
    public void Reset()
    {
        _samples = 0;
        _sawPreloadOn = false;
        _sawPreloadOff = false;
        _state = ClipLayoutState.Pending;
    }
}
