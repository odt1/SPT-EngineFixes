namespace EngineFixes.Systems;

/// <summary>Whether the developer-only <c>DebugBotData.txt</c> file was seen on disk.</summary>
public enum DebugBotDataFile : byte
{
    Unknown = 0,
    Absent = 1,
    Present = 2,
}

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

    /// <summary>
    /// Whether <c>DebugBotData.Load</c> still has to run. An absent file is remembered; the skipped original returns the
    /// same null it returns for a missing file. An unknown state always runs the original (the caller probes first).
    /// </summary>
    public static bool RunDebugDataLoad(DebugBotDataFile file, bool active)
        => !active || file != DebugBotDataFile.Absent;
}
