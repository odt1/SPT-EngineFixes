namespace EngineFixes.Systems;

/// <summary>
/// Pure C# decision math for raid GC pause headroom and bounded inventory incremental GC slices.
/// Compiled into both EngineFixes.Client (netstandard2.1) and EngineFixes.Tests (net10.0).
/// </summary>
public static class RaidGcMath
{
    public const int MinHeadroomGb = 1;
    public const int MaxHeadroomGb = 32;
    public const int DefaultMinimumRamGb = 25;
    // Server values above this (notably SPT 4.1.7's int.MaxValue sentinel from
    // PostDbLoadService.KeepGarbageCollectorOnInRaid) disable vanilla raid GC pause rather
    // than describing a real physical RAM requirement; fall back to EFT's 25 GB floor.
    public const int MaxPlausibleServerRamFloorGb = 256;
    public const long BytesPerMb = 1024L * 1024L;
    public const long BytesPerGb = 1024L * 1024L * 1024L;

    public const double InventoryResumeCooldownSec = 5.0;
    public const double InventoryContinuationIntervalSec = 0.05;
    public const int MaxInventorySlicesPerVisit = 250;
    public const int MinInventoryContinuationFrameGap = 2;
    public const int MaxExternalEnabledChecksBeforeRepause = 2;

    /// <summary>
    /// Resolves the effective usable-RAM floor (in GB) for opt-in raid GC pause.
    /// Honors plausible server-configured floors (1..256 GB, e.g. EFT/SPT 4.1.6's 25 GB),
    /// while falling back to EFT's 25 GB floor when unset (&lt;= 0) or set to a sentinel
    /// such as SPT 4.1.7's int.MaxValue ("keep vanilla GC on in raid").
    /// </summary>
    public static int ResolveMinimumRamGb(int serverRequiredGb)
    {
        if (serverRequiredGb <= 0 || serverRequiredGb > MaxPlausibleServerRamFloorGb)
            return DefaultMinimumRamGb;
        return serverRequiredGb;
    }

    public static bool HasSufficientRam(float currentMemoryGb, int serverRequiredGb)
    {
        if (float.IsNaN(currentMemoryGb) || float.IsInfinity(currentMemoryGb) || currentMemoryGb <= 0f)
            return false;
        return currentMemoryGb >= ResolveMinimumRamGb(serverRequiredGb);
    }

    public static int ClampHeadroomGb(int gb)
    {
        if (gb < MinHeadroomGb)
            return MinHeadroomGb;
        if (gb > MaxHeadroomGb)
            return MaxHeadroomGb;
        return gb;
    }

    public static bool ShouldForceSafetyCollect(long currentBytes, long baselineBytes, int headroomGb)
    {
        long growth = currentBytes - baselineBytes;
        if (growth <= 0L)
            return false;

        long limitBytes = (long)ClampHeadroomGb(headroomGb) * BytesPerGb;
        return growth >= limitBytes;
    }

    public static bool ShouldRunInventorySlice(
        long currentBytes,
        long lastSliceBytes,
        double nowSec,
        double lastSliceSec,
        int minGrowthMb,
        int cooldownSec)
    {
        if (double.IsNaN(nowSec) || double.IsInfinity(nowSec))
            return false;

        long minGrowthBytes = minGrowthMb > 0 ? (long)minGrowthMb * BytesPerMb : 0L;
        if (currentBytes - lastSliceBytes < minGrowthBytes)
            return false;

        double minCooldown = cooldownSec > 0 ? (double)cooldownSec : 0.0;
        double elapsed = nowSec - lastSliceSec;
        if (double.IsNaN(elapsed) || elapsed < minCooldown)
            return false;

        return true;
    }

    /// <summary>
    /// Decides whether re-opening Inventory should resume a previously started incremental GC cycle
    /// that had not finished when Inventory closed, using a short resume cooldown (capped at
    /// InventoryResumeCooldownSec) so rapid Tab mashing stays stutter-free without blocking
    /// cycle completion behind the full new-cycle cooldown.
    /// </summary>
    public static bool ShouldResumeInventoryCycle(double nowSec, double lastSliceSec, int cooldownSec)
    {
        if (double.IsNaN(nowSec) || double.IsInfinity(nowSec)
            || double.IsNaN(lastSliceSec) || double.IsInfinity(lastSliceSec))
        {
            return false;
        }

        double configuredCooldown = cooldownSec > 0 ? (double)cooldownSec : 0.0;
        double effectiveCooldown = configuredCooldown < InventoryResumeCooldownSec
            ? configuredCooldown
            : InventoryResumeCooldownSec;

        double elapsed = nowSec - lastSliceSec;
        return !double.IsNaN(elapsed) && elapsed >= effectiveCooldown;
    }

    /// <summary>
    /// Decides whether Tick() should advance an in-progress incremental GC cycle by one small
    /// continuation slice while the player remains on the Inventory screen, enforcing both a
    /// wall-time interval (default 50 ms) and a minimum frame gap (default >= 2 frames) so
    /// low-FPS PCs always render at least one completely GC-free UI/input frame between slices.
    /// </summary>
    public static bool ShouldStepInventoryContinuation(
        bool cycleInProgress,
        bool inInventoryScreen,
        int visitSlicesRun,
        double nowSec,
        double lastStepSec,
        int currentFrame,
        int lastStepFrame,
        int maxSlicesPerVisit = MaxInventorySlicesPerVisit,
        double stepIntervalSec = InventoryContinuationIntervalSec,
        int minFrameGap = MinInventoryContinuationFrameGap)
    {
        if (!cycleInProgress || !inInventoryScreen)
            return false;

        if (maxSlicesPerVisit <= 0 || visitSlicesRun < 0 || visitSlicesRun >= maxSlicesPerVisit)
            return false;

        if (minFrameGap > 0 && lastStepFrame >= 0 && currentFrame - lastStepFrame < minFrameGap)
            return false;

        if (double.IsNaN(nowSec) || double.IsInfinity(nowSec)
            || double.IsNaN(lastStepSec) || double.IsInfinity(lastStepSec)
            || double.IsNaN(stepIntervalSec) || double.IsInfinity(stepIntervalSec))
        {
            return false;
        }

        double minInterval = stepIntervalSec > 0.0 ? stepIntervalSec : 0.0;
        double elapsed = nowSec - lastStepSec;
        return !double.IsNaN(elapsed) && elapsed >= minInterval;
    }

    /// <summary>
    /// Decides whether Tick() should re-assert GarbageCollector.Mode.Disabled after GCMode was
    /// flipped to Enabled externally during a paused raid: immediately when a collection cycle
    /// completes (gcCountChanged), or after consecutiveUnchangedChecks headroom polls if GCMode
    /// stays stuck Enabled without completing a collection.
    /// </summary>
    public static bool ShouldRepauseAfterExternalEnable(
        bool gcCountChanged,
        int consecutiveUnchangedChecks,
        int maxUnchangedChecks = MaxExternalEnabledChecksBeforeRepause)
    {
        if (gcCountChanged)
            return true;

        int limit = maxUnchangedChecks > 0 ? maxUnchangedChecks : 1;
        return consecutiveUnchangedChecks >= limit;
    }
}
