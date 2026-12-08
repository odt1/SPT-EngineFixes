using System.Runtime.CompilerServices;

namespace EngineFixes.Systems;

/// <summary>
/// Controls how aggressively raid-start LOD and shadow spatial indexes build and perform their
/// initial one-shot proxy drain right after spawning. Mid-raid culling and post-ShowAll() recovery
/// always use smooth pacing once the initial raid-start drain finishes.
/// </summary>
public enum CullerWarmupMode
{
    Aggressive = 0,
    Balanced = 1,
    Smooth = 2,
}

/// <summary>
/// Resolved timing and hybrid disable-budget parameters for a <see cref="CullerWarmupMode"/>.
/// </summary>
public readonly struct CullerWarmupProfile
{
    public float BuildDelaySeconds { get; }
    public float ShadowBuildForceCapSeconds { get; }
    public double BuildSliceMs { get; }
    public int InitialDisableBudget { get; }
    public double InitialDisableBudgetMs { get; }
    public int SteadyDisableBudget { get; }
    public double SteadyDisableBudgetMs { get; }

    public CullerWarmupProfile(
        float buildDelaySeconds,
        float shadowBuildForceCapSeconds,
        double buildSliceMs,
        int initialDisableBudget,
        double initialDisableBudgetMs,
        int steadyDisableBudget,
        double steadyDisableBudgetMs)
    {
        BuildDelaySeconds = buildDelaySeconds;
        ShadowBuildForceCapSeconds = shadowBuildForceCapSeconds;
        BuildSliceMs = buildSliceMs;
        InitialDisableBudget = initialDisableBudget;
        InitialDisableBudgetMs = initialDisableBudgetMs;
        SteadyDisableBudget = steadyDisableBudget;
        SteadyDisableBudgetMs = steadyDisableBudgetMs;
    }
}

/// <summary>
/// Pure C# scheduling, cache-TTL, scene-hierarchy expansion, and sorted cell split policy
/// shared by StaticLodCuller and ShadowCasterCuller.
/// Compiled into both EngineFixes.Client (netstandard2.1) and EngineFixes.Tests (net10.0).
/// </summary>
public static class CullerBuildPolicy
{
    public const float ShadowBuildDeferralWindowSeconds = 15f;
    public const float SharedCacheTtlSeconds = 20f;
    public const int DisableBudgetPollMask = 15;
    public const int MaxSceneExpandDepth = 4;
    public const int Depth2ExpandChildThreshold = 8;
    public const int Depth3ExpandChildThreshold = 32;

    /// <summary>
    /// Returns the timing and hybrid disable-budget profile for <paramref name="mode"/>.
    /// Unknown enum values fall back safely to <see cref="CullerWarmupMode.Aggressive"/>.
    /// Every profile enforces a 15 s force-cap deferral window (5 s below <see cref="SharedCacheTtlSeconds"/>).
    /// </summary>
    public static CullerWarmupProfile GetWarmupProfile(CullerWarmupMode mode)
    {
        return mode switch
        {
            CullerWarmupMode.Balanced => new CullerWarmupProfile(
                buildDelaySeconds: 5f,
                shadowBuildForceCapSeconds: 5f + ShadowBuildDeferralWindowSeconds,
                buildSliceMs: 2.5,
                initialDisableBudget: 350,
                initialDisableBudgetMs: 1.5,
                steadyDisableBudget: 350,
                steadyDisableBudgetMs: 1.5),
            CullerWarmupMode.Smooth => new CullerWarmupProfile(
                buildDelaySeconds: 8f,
                shadowBuildForceCapSeconds: 8f + ShadowBuildDeferralWindowSeconds,
                buildSliceMs: 1.5,
                initialDisableBudget: 200,
                initialDisableBudgetMs: 1.0,
                steadyDisableBudget: 200,
                steadyDisableBudgetMs: 1.0),
            _ => new CullerWarmupProfile(
                buildDelaySeconds: 2f,
                shadowBuildForceCapSeconds: 2f + ShadowBuildDeferralWindowSeconds,
                buildSliceMs: 5.0,
                initialDisableBudget: 750,
                initialDisableBudgetMs: 3.0,
                steadyDisableBudget: 350,
                steadyDisableBudgetMs: 1.5),
        };
    }

    /// <summary>
    /// Decides whether a scene Transform at the given depth should be expanded into its direct
    /// children during the time-sliced DFS walk instead of swept in one GetComponentsInChildren call.
    /// Expanding depths 0-1 (scene root and top category containers) plus large depth 2-3 containers
    /// bounds each C++ subtree sweep to sub-millisecond chunks without allocating a BFS queue.
    /// </summary>
    public static bool ShouldExpandSceneNode(int depth, int childCount)
    {
        if (childCount <= 0 || depth < 0)
            return false;

        if (depth <= 1)
            return true;

        if (depth == 2)
            return childCount > Depth2ExpandChildThreshold;

        if (depth == 3)
            return childCount > Depth3ExpandChildThreshold;

        return false;
    }

    /// <summary>
    /// Serializes raid-start spatial builds so StaticLodCuller and ShadowCasterCuller never run
    /// heavy Unity object scans or build slices on the same frame. Always defers while
    /// StaticLodCuller is actively stepping its build iterator, and defers until StaticLodCuller
    /// starts (so it can share its active LODGroup[] scan) up to forceBuildAtSec.
    /// </summary>
    public static bool ShouldDeferShadowBuild(
        bool staticLodBuilding,
        bool staticLodPending,
        float nowSec,
        float forceBuildAtSec)
    {
        if (staticLodBuilding)
            return true;

        if (!staticLodPending)
            return false;

        if (float.IsNaN(nowSec) || float.IsInfinity(nowSec) || float.IsNaN(forceBuildAtSec))
            return false;

        return nowSec < forceBuildAtSec;
    }

    /// <summary>
    /// Returns true when a raid-scoped shared scan cache entry is invalid or older than ttlSec
    /// and should be dropped immediately so no Unity object references linger.
    /// </summary>
    public static bool IsSharedCacheExpired(
        float storedAtSec,
        float nowSec,
        float ttlSec = SharedCacheTtlSeconds)
    {
        if (storedAtSec < 0f || ttlSec <= 0f)
            return true;

        if (float.IsNaN(storedAtSec) || float.IsInfinity(storedAtSec)
            || float.IsNaN(nowSec) || float.IsInfinity(nowSec))
            return true;

        float elapsed = nowSec - storedAtSec;
        return elapsed < 0f || elapsed >= ttlSec;
    }

    /// <summary>
    /// Evaluates the hybrid count + wall-clock disable budget used by <c>ShadowCasterCuller.Step</c>
    /// inside <c>Camera.onPreCull</c>. Stops immediately once the per-frame count cap is reached, or
    /// on every 16th disable once elapsed ticks hit <paramref name="maxTicks"/>, keeping fast CPUs
    /// at full throughput while preventing frame-time spikes on slower CPUs or heavy frames.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldStopDisableBudget(
        int remainingCount,
        int disabledCount,
        long elapsedTicks,
        long maxTicks)
    {
        if (remainingCount <= 0)
            return true;

        return maxTicks > 0
            && disabledCount > 0
            && (disabledCount & DisableBudgetPollMask) == 0
            && elapsedTicks >= maxTicks;
    }

    /// <summary>
    /// Computes the next forced-prefix split index in [0, count] for a cell whose group metrics
    /// in [start, start + count) are sorted ascending, starting from the previous split index.
    /// Returns in O(1) (two float compares) when unchanged, or steps linearly across only the
    /// delta groups whose (metric &lt; metricThreshold) predicate flipped.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int StepSortedSplit(
        float[] metrics,
        int start,
        int count,
        int currentSplit,
        float metricThreshold)
    {
        if (count <= 0 || float.IsNaN(metricThreshold))
            return 0;

        int split = currentSplit;
        if (split < 0)
            split = 0;
        else if (split > count)
            split = count;

        if ((split == 0 || metrics[start + split - 1] < metricThreshold)
            && (split == count || metrics[start + split] >= metricThreshold))
        {
            return split;
        }

        while (split < count && metrics[start + split] < metricThreshold)
            split++;

        while (split > 0 && metrics[start + split - 1] >= metricThreshold)
            split--;

        return split;
    }
}
