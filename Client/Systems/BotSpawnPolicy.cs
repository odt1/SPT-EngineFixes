namespace EngineFixes.Systems;

/// <summary>
/// Pure decisions for the bot spawn waits. Compiled into both EngineFixes.Client (netstandard2.1)
/// and EngineFixes.Tests (net10.0).
/// </summary>
public static class BotSpawnPolicy
{
    /// <summary>The fixed wait EFT puts before the first bot profile batch.</summary>
    public const int NativeProfileDelayMs = 500;

    /// <summary>The replacement wait; requests stay in order, only the idle time goes.</summary>
    public const int ReducedProfileDelayMs = 1;

    /// <summary>Only EFT's own 500 ms constant is replaced, and only while the reduction is active.</summary>
    public static int ProfileDelayMs(int requestedMs, bool active)
        => active && requestedMs == NativeProfileDelayMs ? ReducedProfileDelayMs : requestedMs;
}
