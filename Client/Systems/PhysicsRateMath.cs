using System;

namespace EngineFixes.Systems;

/// <summary>
/// Pure C# fixed-step 60 Hz accumulator math for PhysicsExtensions.Simulation.SmoothSimulate.
/// Compiled into both EngineFixes.Client (netstandard2.1) and EngineFixes.Tests (net10.0).
/// </summary>
public static class PhysicsRateMath
{
    public const float TargetStep = 1f / 60f;

    /// <summary>
    /// Decides whether to run a Physics.Simulate step and outputs the simulation delta time.
    /// Above 60 fps (0 &lt; deltaTime &lt; TargetStep), accumulates time and emits exact 1/60 s steps
    /// while preserving fractional remainder. When frametimes oscillate across 60 fps (owed &gt; 0
    /// followed by deltaTime &gt;= TargetStep), drains the pending debt instead of dropping it,
    /// clamping each step strictly to maxStep so physics never runs in slow motion.
    /// </summary>
    public static bool TryConsumeStep(ref float owed, float deltaTime, float maxStep, out float simDt)
    {
        if (deltaTime <= 0f || float.IsNaN(deltaTime) || float.IsInfinity(deltaTime))
        {
            owed = 0f;
            simDt = deltaTime;
            return true;
        }

        if (float.IsNaN(owed) || float.IsInfinity(owed) || owed < 0f)
            owed = 0f;

        // Pure below-60-fps pass-through only when no unsimulated debt is pending.
        if (deltaTime >= TargetStep && owed <= 0f)
        {
            simDt = deltaTime;
            return true;
        }

        float total = owed + deltaTime;
        if (total < TargetStep)
        {
            owed = total;
            simDt = 0f;
            return false;
        }

        // Only hold to exact 1/60 s steps while rendering faster than 60 fps.
        // When deltaTime >= TargetStep (<= 60 fps) with leftover debt, drain up to clampedMax
        // immediately so steady 33.4-59.9 fps never locks into a 16.67 ms / maxStep sawtooth.
        if (deltaTime < TargetStep && total < 2f * TargetStep)
        {
            simDt = TargetStep;
            owed = total - TargetStep;
            return true;
        }

        float clampedMax = (!float.IsNaN(maxStep) && !float.IsInfinity(maxStep) && maxStep > TargetStep)
            ? maxStep
            : TargetStep;

        simDt = total > clampedMax ? clampedMax : total;
        // Preserve small sub-step residual when oscillating near 60 fps (deltaTime <= clampedMax and
        // remainder < TargetStep) so real-time vs simulated-time stays 1.0x; drop excess on true hitches.
        float remainder = total - simDt;
        owed = deltaTime <= clampedMax && remainder > 0f && remainder < TargetStep
            ? remainder
            : 0f;
        return true;
    }
}
