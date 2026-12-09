using System;

namespace EngineFixes.Systems;

/// <summary>
/// Pure decision math for capping EFT's <c>Diz.Jobs.JobScheduler.FrameTicks</c> during a raid.
/// Compiled into both EngineFixes.Client (netstandard2.1) and EngineFixes.Tests (net10.0).
/// </summary>
public static class JobBudgetMath
{
    /// <summary>Smallest accepted per-frame budget in milliseconds; smaller non-zero values are raised to it.</summary>
    public const float MinBudgetMs = 0.25f;

    /// <summary>
    /// Scheduler <c>FrameTicks</c> for a per-frame continuation budget. EFT's loop budget is half of
    /// <c>FrameTicks</c>, so the written value is twice the wanted budget.
    /// </summary>
    /// <param name="budgetMs">Configured budget; zero, negative and NaN mean vanilla.</param>
    /// <returns>Zero for vanilla, otherwise ticks for <paramref name="budgetMs"/> raised to <see cref="MinBudgetMs"/>.</returns>
    public static long TicksForBudget(float budgetMs)
    {
        if (!(budgetMs > 0f))
            return 0L;
        if (budgetMs < MinBudgetMs)
            budgetMs = MinBudgetMs;
        return (long)((double)budgetMs * 2.0 * TimeSpan.TicksPerMillisecond);
    }
}

/// <summary>
/// Level-triggered cap state for <c>JobScheduler.FrameTicks</c>: writes only on change, adopts a value EFT wrote over the
/// cap as the new native one, never raises the scheduler above its native value, and restores the native value only while
/// the cap is still the live value.
/// </summary>
public struct JobBudgetState
{
    /// <summary>The scheduler's own <c>FrameTicks</c>, restored when the cap ends.</summary>
    public long Native;

    /// <summary>The cap value last written.</summary>
    public long Applied;

    /// <summary>Whether the capped value is currently written to the scheduler.</summary>
    public bool Active;

    /// <summary>
    /// Applies, follows or removes the cap for one frame. A cap at or above the native value leaves the scheduler alone.
    /// </summary>
    /// <param name="wanted">Whether the cap should be in effect this frame.</param>
    /// <param name="capTicks">Cap in ticks; zero or less means vanilla.</param>
    /// <param name="current">The scheduler's <c>FrameTicks</c> right now.</param>
    /// <param name="write">The value to write when this returns true.</param>
    /// <returns>True when <paramref name="write"/> must be written to the scheduler.</returns>
    public bool Step(bool wanted, long capTicks, long current, out long write)
    {
        write = 0L;
        if (!wanted || capTicks <= 0L)
            return Release(current, out write);

        // First application, or EFT wrote a new value over the cap (SetTargetFrameRate after a frame-limit change).
        if (!Active || current != Applied)
            Native = current;

        if (Native <= capTicks)
        {
            bool restore = Active && current == Applied;
            Active = false;
            write = Native;
            return restore;
        }

        Applied = capTicks;
        Active = true;
        write = capTicks;
        return current != capTicks;
    }

    /// <summary>Ends the cap; the native value is written back unless something else has replaced the cap since.</summary>
    /// <param name="current">The scheduler's <c>FrameTicks</c> right now.</param>
    /// <param name="write">The native value when this returns true.</param>
    /// <returns>True when <paramref name="write"/> must be written to the scheduler.</returns>
    public bool Release(long current, out long write)
    {
        write = Native;
        if (!Active)
            return false;
        Active = false;
        return current == Applied;
    }

    /// <summary>Forgets the cap without a write, for a scheduler that no longer exists.</summary>
    public void Forget() => Active = false;
}
