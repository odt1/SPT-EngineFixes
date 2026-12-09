using System;
using System.Diagnostics;

namespace EngineFixes.Core.JitPrewarm;

/// <summary>
/// Monotonic per-frame QPC deadline shared across recording and prewarming work.
/// Pure logic with strict clamping against NaN, Infinity, negative budgets, and tick overflow.
/// </summary>
internal readonly struct JitTimeSlice
{
    private readonly long _startTicks;
    private readonly long _budgetTicks;
    private readonly long _deadlineTicks;

    private JitTimeSlice(long startTicks, long budgetTicks)
    {
        _startTicks = startTicks;
        _budgetTicks = budgetTicks < 0L ? 0L : budgetTicks;
        _deadlineTicks = startTicks > 0L && _budgetTicks > long.MaxValue - startTicks
            ? long.MaxValue
            : startTicks + _budgetTicks;
    }

    /// <summary>Starts a slice lasting <paramref name="milliseconds"/> from now (non-finite or negative inputs yield a zero budget).</summary>
    internal static JitTimeSlice Start(double milliseconds)
    {
        long budgetTicks = 0L;
        if (!double.IsNaN(milliseconds) && !double.IsInfinity(milliseconds) && milliseconds > 0d)
        {
            double scaled = milliseconds * Stopwatch.Frequency / 1000d;
            budgetTicks = scaled >= long.MaxValue ? long.MaxValue : (long)scaled;
        }

        return new JitTimeSlice(Stopwatch.GetTimestamp(), budgetTicks);
    }

    /// <summary>Deterministic factory for unit tests.</summary>
    internal static JitTimeSlice FromTicks(long startTicks, long budgetTicks) => new(startTicks, budgetTicks);

    /// <summary>Returns a sub-slice of this slice clamped to <c>[0, 1]</c>, never extending past the parent deadline.</summary>
    internal JitTimeSlice Portion(double fraction)
    {
        if (double.IsNaN(fraction) || fraction <= 0d)
            return new JitTimeSlice(_startTicks, 0L);
        if (fraction >= 1d)
            return this;

        return new JitTimeSlice(_startTicks, (long)(_budgetTicks * fraction));
    }

    internal bool IsExpired() => Stopwatch.GetTimestamp() >= _deadlineTicks;

    internal bool IsExpired(long nowTicks) => nowTicks >= _deadlineTicks;
}
