using System;
using System.Runtime.CompilerServices;

namespace EngineFixes.Systems;

/// <summary>
/// Pure zero-Unity policy and math helpers for Wave 5C combat-loop optimizations (<see cref="CombatLoopOpt"/>).
/// Compiled directly into both <c>EngineFixes.Client</c> (<c>netstandard2.1</c>) and <c>EngineFixes.Tests</c>
/// (<c>net10.0</c>) for deterministic offline verification.
/// </summary>
internal static class CombatLoopPolicy
{
    /// <summary>
    /// Exact squared magnitude-product cutoff matching <c>UnityEngine.Vector3.Angle</c>:
    /// <c>(float)Math.Sqrt(from.sqrMagnitude * to.sqrMagnitude) &lt; 1E-15f</c> -&gt; <c>0f</c> degrees.
    /// Since <c>(1e-15)^2 = 1e-30</c>, any <c>toSqr * dirSqr &lt; 1e-30</c> produces a 0-degree angle.
    /// </summary>
    public const double DegenerateMagnitudeProductThreshold = 1e-30;

    /// <summary>
    /// Minimum frames elapsed after <c>Player.OnDead</c> before the corpse fallback can skip
    /// dead-AI late/fixed updates when <c>GameWorld.UnregisterPlayer</c> has not yet fired
    /// (e.g. stationary-weapon deaths or mid-raid toggle-on). Guarantees <c>OnDeadCoroutine</c>'s
    /// <c>yield return null</c> has already completed.
    /// </summary>
    public const uint DeadAiCorpseSettleFrames = 2u;

    /// <summary>
    /// Decides whether a dead AI player's <c>LateUpdate</c>, <c>ComplexLateUpdate</c>, <c>FixedUpdate</c>,
    /// or <c>LateFixedUpdateRoutine</c> tick can be safely skipped.
    /// </summary>
    /// <remarks>
    /// Never skips living players, non-AI players, the local player (<paramref name="isYourPlayer"/>),
    /// FIKA <c>ObservedPlayer</c> instances (which run <c>_observedCorpseCulling.ManualUpdate</c> in
    /// <c>LateUpdate</c> after death and handle remote Revive states), or FIKA Revive downed players
    /// (whose <c>IsAlive</c> is temporarily false without calling <c>OnDead</c> and without a <c>Corpse</c>).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ShouldSkipDeadAiLateUpdate(
        bool isAi,
        bool isYourPlayer,
        bool isObservedPlayerType,
        bool isSettledDead,
        bool isAlive,
        bool hasCorpse,
        bool isFikaInstalled,
        int currentFrame,
        int deadFrame)
    {
        if (!isAi || isYourPlayer || isObservedPlayerType || isAlive)
            return false;

        if (isSettledDead)
            return true;

        // Fallback when UnregisterPlayer has not fired (e.g., mid-raid toggle-on or stationary-weapon death).
        // Requiring hasCorpse guarantees FIKA Revive downed players (IsAlive == false, Corpse == null)
        // are never skipped even under fallback.
        if (!hasCorpse)
            return false;

        _ = isFikaInstalled;
        return deadFrame < 0 || (uint)(currentFrame - deadFrame) >= DeadAiCorpseSettleFrames;
    }

    /// <summary>
    /// Exact mathematical equivalent of vanilla <c>BasePlayerCulling.CullingStateToggle.CheckBallistic</c>:
    /// <c>!((target - shotPos).sqrMagnitude &gt; maxDistSqr) &amp;&amp; Vector3.Angle(shotDir, target - shotPos) &lt; maxAngleDeg</c>.
    /// Uses squared-cosine comparison in <c>double</c> precision for acute angles (eliminating <c>Sqrt</c>,
    /// <c>Acos</c>, and division in the hot combat shot loop) and falls back to exact <c>Math.Acos</c> for obtuse angles.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsBallisticConeHit(
        float dx,
        float dy,
        float dz,
        float dirX,
        float dirY,
        float dirZ,
        float maxDistSqr,
        float maxAngleDeg)
    {
        float toSqr = dx * dx + dy * dy + dz * dz;
        if (!(toSqr <= maxDistSqr))
            return false;

        if (!(maxAngleDeg > 0f))
            return false;

        float dirSqr = dirX * dirX + dirY * dirY + dirZ * dirZ;
        double denom = (double)toSqr * (double)dirSqr;
        if (double.IsNaN(denom))
            return false;

        if (maxAngleDeg > 180f)
            return true;

        if (denom < DegenerateMagnitudeProductThreshold)
            return true;

        double dot = (double)dx * dirX + (double)dy * dirY + (double)dz * dirZ;

        if (maxAngleDeg < 90f)
        {
            if (dot <= 0.0)
                return false;

            double cos = Math.Cos((double)maxAngleDeg * (Math.PI / 180.0));
            return dot * dot > cos * cos * denom;
        }

        if (maxAngleDeg == 90f)
            return dot > 0.0;

        if (dot >= 0.0)
            return true;

        double cosAngle = dot / Math.Sqrt(denom);
        if (cosAngle < -1.0)
            cosAngle = -1.0;
        else if (cosAngle > 1.0)
            cosAngle = 1.0;

        return Math.Acos(cosAngle) * (180.0 / Math.PI) < (double)maxAngleDeg;
    }

    /// <summary>
    /// Hot-loop specialization of <see cref="IsBallisticConeHit"/> for acute cones
    /// (<c>0 &lt; maxAngleDeg &lt; 90</c>, such as vanilla <c>CULLING_PLAYER_BALLISTICS_ANGLE = 45f</c>)
    /// with <c>cos^2(maxAngleDeg)</c> hoisted outside the active-shots loop.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsBallisticConeHitAcutePrecomputed(
        float dx,
        float dy,
        float dz,
        float dirX,
        float dirY,
        float dirZ,
        float maxDistSqr,
        double cosMaxAngleSq)
    {
        float toSqr = dx * dx + dy * dy + dz * dz;
        if (!(toSqr <= maxDistSqr))
            return false;

        float dirSqr = dirX * dirX + dirY * dirY + dirZ * dirZ;
        double denom = (double)toSqr * (double)dirSqr;
        if (double.IsNaN(denom))
            return false;

        if (denom < DegenerateMagnitudeProductThreshold)
            return true;

        double dot = (double)dx * dirX + (double)dy * dirY + (double)dz * dirZ;
        if (dot <= 0.0)
            return false;

        return dot * dot > cosMaxAngleSq * denom;
    }

    /// <summary>
    /// Bit-exact equality check for the four <c>MetaXRAudioSource</c> native spatializer parameters.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MetaXrCoreParamsEqual(
        bool prevEnableSpatialization,
        float prevGainBoostDb,
        bool prevEnableAcoustics,
        float prevReverbSendDb,
        bool curEnableSpatialization,
        float curGainBoostDb,
        bool curEnableAcoustics,
        float curReverbSendDb)
    {
        return prevEnableSpatialization == curEnableSpatialization
            && prevEnableAcoustics == curEnableAcoustics
            && BitConverter.SingleToInt32Bits(prevGainBoostDb) == BitConverter.SingleToInt32Bits(curGainBoostDb)
            && BitConverter.SingleToInt32Bits(prevReverbSendDb) == BitConverter.SingleToInt32Bits(curReverbSendDb);
    }

    /// <summary>
    /// Bit-exact equality check for the eight <c>MetaXRAudioSourceExperimentalFeatures</c>
    /// native spatializer parameters.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MetaXrExpParamsEqual(
        float prevHrtfIntensity,
        float prevVolumetricRadius,
        float prevEarlyReflectionsSendDb,
        float prevReverbReach,
        float prevOcclusionIntensity,
        float prevDirectivityIntensity,
        int prevDirectivityPattern,
        bool prevDirectSoundEnabled,
        float curHrtfIntensity,
        float curVolumetricRadius,
        float curEarlyReflectionsSendDb,
        float curReverbReach,
        float curOcclusionIntensity,
        float curDirectivityIntensity,
        int curDirectivityPattern,
        bool curDirectSoundEnabled)
    {
        return prevDirectivityPattern == curDirectivityPattern
            && prevDirectSoundEnabled == curDirectSoundEnabled
            && BitConverter.SingleToInt32Bits(prevHrtfIntensity) == BitConverter.SingleToInt32Bits(curHrtfIntensity)
            && BitConverter.SingleToInt32Bits(prevVolumetricRadius) == BitConverter.SingleToInt32Bits(curVolumetricRadius)
            && BitConverter.SingleToInt32Bits(prevEarlyReflectionsSendDb) == BitConverter.SingleToInt32Bits(curEarlyReflectionsSendDb)
            && BitConverter.SingleToInt32Bits(prevReverbReach) == BitConverter.SingleToInt32Bits(curReverbReach)
            && BitConverter.SingleToInt32Bits(prevOcclusionIntensity) == BitConverter.SingleToInt32Bits(curOcclusionIntensity)
            && BitConverter.SingleToInt32Bits(prevDirectivityIntensity) == BitConverter.SingleToInt32Bits(curDirectivityIntensity);
    }

    /// <summary>
    /// Decides whether <c>SpringMagazineVisual.UpdateCartridgesActiveState</c> can skip scanning
    /// <c>_cartridgesTransforms</c>. Since the vanilla loop only ever deactivates cartridges with
    /// <c>Id &gt; _magazine.Count</c>, repeating the scan with the same magazine reference, cartridge
    /// transform array, and round count is a strict no-op.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ShouldSkipSpringMagUpdate(
        int currentCount,
        int cachedCount,
        bool sameMagazineRef,
        bool sameCartridgeArrayRef)
    {
        return sameMagazineRef && sameCartridgeArrayRef && currentCount == cachedCount;
    }
}
