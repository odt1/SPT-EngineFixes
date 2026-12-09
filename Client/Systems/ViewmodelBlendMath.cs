namespace EngineFixes.Systems;

/// <summary>
/// Pure C# math for <see cref="ViewmodelInterpolation"/>: blend factor between two 50 Hz effector ticks,
/// snapshot-history bookkeeping and the scalar lerp / restore used on every swapped component.
/// Compiled into both EngineFixes.Client (netstandard2.1) and EngineFixes.Tests (net10.0).
/// </summary>
public static class ViewmodelBlendMath
{
    /// <summary>No snapshot pair: the swap set was just discontinuous (reset, teleport, first person left).</summary>
    public const int NoHistory = 0;

    /// <summary>One snapshot (the reset pose): still nothing to blend towards.</summary>
    public const int SeededHistory = 1;

    /// <summary>Two consecutive tick snapshots: prev and cur can be blended.</summary>
    public const int ReadyHistory = 2;

    /// <summary>
    /// Position of the frame between the previous and the latest fixed tick, in [0, 1].
    /// <paramref name="time"/> is Time.time, <paramref name="fixedTime"/> Time.fixedTime. Below 50 fps a frame can run
    /// several ticks and the difference can exceed one step (clamped to 1); a non-positive or NaN step, or a NaN
    /// difference, presents the latest tick unblended (1).
    /// </summary>
    public static float BlendAlpha(float time, float fixedTime, float fixedDeltaTime)
    {
        if (!(fixedDeltaTime > 0f) || float.IsInfinity(fixedDeltaTime))
            return 1f;

        float alpha = (time - fixedTime) / fixedDeltaTime;
        if (float.IsNaN(alpha))
            return 1f;

        return alpha < 0f ? 0f : (alpha > 1f ? 1f : alpha);
    }

    /// <summary>True once two consecutive tick snapshots exist.</summary>
    public static bool CanBlend(int history) => history >= ReadyHistory;

    /// <summary>History after one more tick snapshot, saturating at <see cref="ReadyHistory"/>.</summary>
    public static int AdvanceHistory(int history) => history < ReadyHistory ? history + 1 : ReadyHistory;

    /// <summary>
    /// True when the fixed time step differs from the tracked one. NaN equals NaN, so a persistently invalid step
    /// does not restart the history every frame.
    /// </summary>
    public static bool StepChanged(float fixedDeltaTime, float trackedFixedDeltaTime) =>
        !fixedDeltaTime.Equals(trackedFixedDeltaTime);

    /// <summary>
    /// True when the snapshot history must restart: any tracked object identity changed (animation, strategy, hands
    /// container, recoil effect or values, hands controller, effector parts) or the fixed time step changed.
    /// </summary>
    public static bool RestartsHistory(bool identityChanged, float fixedDeltaTime, float trackedFixedDeltaTime) =>
        identityChanged || StepChanged(fixedDeltaTime, trackedFixedDeltaTime);

    /// <summary>
    /// Clamped linear interpolation that returns exactly <paramref name="b"/> at t = 1 (and for NaN) and exactly
    /// <paramref name="a"/> at t = 0, so an unblended frame never perturbs the simulated state by rounding.
    /// </summary>
    public static float Lerp(float a, float b, float t)
    {
        if (!(t < 1f))
            return b;
        if (!(t > 0f))
            return a;
        return a + (b - a) * t;
    }

    /// <summary>
    /// Value to put back after a frame: the simulated tick state plus whatever was written to the field since the
    /// blended pose was written. Exactly <paramref name="cur"/> when the field still holds <paramref name="blended"/>.
    /// </summary>
    public static float Restore(float cur, float now, float blended) => cur + (now - blended);
}
