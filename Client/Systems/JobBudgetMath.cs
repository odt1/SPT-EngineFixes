using System;

namespace EngineFixes.Systems;

/// <summary>
/// Pure decision math for bounding the spin loop of EFT's <c>Diz.Jobs.JobScheduler.ExecuteContinuations</c> during a raid.
/// Compiled into both EngineFixes.Client (netstandard2.1) and EngineFixes.Tests (net10.0).
/// </summary>
/// <remarks>
/// <c>ExecuteContinuations</c> runs a <c>ManualUpdate</c> pass while <c>HasFrameTime &amp;&amp; HasContinuations</c> hold and,
/// after each pass, repeats only while <c>HasLoopTicks</c> holds. A <c>while (!done) await JobScheduler.Yield()</c> poll
/// re-queues itself into the next pass of the same frame, so the repeat passes spin until the loop budget
/// (<c>FrameTicks / 2</c>) is spent. This math only shortens that repeat decision; <c>FrameTicks</c>, <c>HasFrameTime</c> and
/// the per-continuation checks inside a pass are left to EFT, so no continuation is delayed beyond what vanilla does.
/// </remarks>
public static class JobBudgetMath
{
    /// <summary>Smallest accepted spin budget in milliseconds; smaller non-zero values are raised to it.</summary>
    public const float MinBudgetMs = 0.25f;

    /// <summary>Largest accepted spin budget in milliseconds (the setting's range); larger values, including infinity, are lowered to it.</summary>
    public const float MaxBudgetMs = 4f;

    /// <summary>Stopwatch ticks for a spin budget, in the unit of the scheduler's own <c>Stopwatch</c>.</summary>
    /// <param name="budgetMs">Configured budget; zero, negative and NaN mean vanilla.</param>
    /// <param name="ticksPerSecond"><c>Stopwatch.Frequency</c> of the scheduler's stopwatch.</param>
    /// <returns>
    /// Zero for vanilla, otherwise ticks for <paramref name="budgetMs"/> clamped to
    /// <see cref="MinBudgetMs"/>..<see cref="MaxBudgetMs"/>.
    /// </returns>
    public static long SpinTicksForBudget(float budgetMs, long ticksPerSecond)
    {
        if (!(budgetMs > 0f) || ticksPerSecond <= 0L)
            return 0L;

        double ms = Math.Min(Math.Max(budgetMs, MinBudgetMs), MaxBudgetMs);
        return (long)(ms * ticksPerSecond / 1000.0);
    }

    /// <summary>
    /// Whether the scheduler may start another pass. Never true when EFT's own loop budget is spent, so the cap can only
    /// shorten the loop, never extend it.
    /// </summary>
    /// <param name="nativeHasLoopTicks">EFT's <c>HasLoopTicks</c> for this pass.</param>
    /// <param name="loopElapsedTicks">The scheduler's loop stopwatch, restarted when <c>ExecuteContinuations</c> began.</param>
    /// <param name="spinTicks">Spin budget in stopwatch ticks; zero or less means vanilla.</param>
    /// <param name="capApplies">False outside a raid, under the kill switch and while EFT's force mode (loading) is on.</param>
    public static bool SpinHasTime(bool nativeHasLoopTicks, long loopElapsedTicks, long spinTicks, bool capApplies)
        => nativeHasLoopTicks && (!capApplies || spinTicks <= 0L || loopElapsedTicks <= spinTicks);
}
