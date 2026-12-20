using System;
using System.IO;
using System.Linq;
using System.Reflection;
using EngineFixes.Systems;
#if HAS_MONOMOD
using Mono.Cecil;
#endif

namespace EngineFixes.Tests;

/// <summary>
/// Offline unit tests and live Assembly-CSharp.dll / Meta.XR.Audio.dll PE verification for Wave 5C
/// (<see cref="CombatLoopPolicy"/> and <see cref="CombatLoopOpt"/>).
/// </summary>
internal static class CombatLoopTests
{
    public static void Run()
    {
        TestDeadAiLateUpdatePolicy();
        TestBallisticConeParityAndFuzz();
#if HAS_MONOMOD
        TestLiveAssemblyTargets();
#endif
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception("ASSERT FAILED: " + message);
    }

    private static void TestDeadAiLateUpdatePolicy()
    {
        // Living AI, local player, non-AI human, and FIKA ObservedPlayer are NEVER skipped.
        Check(!CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, true, true, true, false, 100, 10), "alive AI must not skip");
        Check(!CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(false, true, false, true, false, true, false, 100, 10), "local player must not skip");
        Check(!CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, true, false, true, false, true, false, 100, 10), "isYourPlayer must not skip even if isAi=true");
        Check(!CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(false, false, false, true, false, true, true, 100, 10), "non-AI human must not skip");
        Check(!CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, true, true, false, true, true, 100, 10), "FIKA ObservedPlayer must not skip");

        // FIKA Revive downed state (IsAlive == false, not settled, Corpse == null): never skipped.
        Check(!CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(false, false, false, false, false, false, true, 100, -1), "FIKA Revive downed human must not skip");
        Check(!CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, false, false, false, true, 100, 50), "AI without Corpse and not settled must not skip");

        // Settled dead AI (via UnregisterPlayer after OnDead): always skipped.
        Check(CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, true, false, false, false, 100, 100), "settled dead AI skips immediately");
        Check(CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, true, false, true, true, 100, 100), "settled dead AI under FIKA skips");

        // Unsettled dead AI with Corpse: requires >= 2 frames grace so OnDeadCoroutine completes.
        Check(!CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, false, false, true, false, 100, 100), "frame 0 after OnDead must not skip");
        Check(!CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, false, false, true, false, 101, 100), "frame 1 after OnDead must not skip");
        Check(CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, false, false, true, false, 102, 100), "frame 2 after OnDead skips");
        Check(CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, false, false, true, true, 105, 100), "frame 5 after OnDead under FIKA skips");

        // Mid-raid toggle-on fallback (deadFrame < 0): requires hasCorpse == true.
        Check(CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, false, false, true, true, 500, -1), "pre-existing dead AI corpse skips");
        Check(!CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, false, false, false, true, 500, -1), "pre-existing without corpse must not skip");

        // Signed 32-bit frame wraparound check.
        Check(!CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, false, false, true, false, int.MinValue, int.MaxValue), "wraparound delta=1 must not skip");
        Check(CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(true, false, false, false, false, true, false, int.MinValue + 1, int.MaxValue), "wraparound delta=2 skips");
    }

    private static bool ReferenceVanillaCheckBallistic(
        float dx, float dy, float dz,
        float dirX, float dirY, float dirZ,
        float maxDistSqr, float maxAngleDeg)
    {
        float toSqr = dx * dx + dy * dy + dz * dz;
        if (toSqr > maxDistSqr)
            return false;

        // Exact UnityEngine.Vector3.Angle(zeroDirection, to) * Mathf.Sign(...) wrapped in Mathf.Abs
        float dirSqr = dirX * dirX + dirY * dirY + dirZ * dirZ;
        float num = (float)Math.Sqrt((double)(dirSqr * toSqr));
        float angle;
        if (num < 1E-15f)
        {
            angle = 0f;
        }
        else
        {
            float dot = dirX * dx + dirY * dy + dirZ * dz;
            float clamped = Math.Clamp(dot / num, -1f, 1f);
            angle = (float)Math.Acos(clamped) * 57.29578f;
        }

        // Mathf.Sign returns +1 or -1, so Mathf.Abs(angle * sign) == angle.
        return Math.Abs(angle) < maxAngleDeg;
    }

    private static void TestBallisticConeParityAndFuzz()
    {
        // Boundary and degenerate cases
        Check(!CombatLoopPolicy.IsBallisticConeHit(10f, 0f, 0f, 1f, 0f, 0f, 99f, 45f), "beyond maxDistSqr");
        Check(CombatLoopPolicy.IsBallisticConeHit(10f, 0f, 0f, 1f, 0f, 0f, 100f, 45f), "exact maxDistSqr inside cone");
        Check(!CombatLoopPolicy.IsBallisticConeHit(1f, 0f, 0f, 1f, 0f, 0f, 100f, 0f), "angle <= 0 false");
        Check(!CombatLoopPolicy.IsBallisticConeHit(1f, 0f, 0f, 1f, 0f, 0f, 100f, -10f), "negative angle false");
        Check(!CombatLoopPolicy.IsBallisticConeHit(-1f, 0f, 0f, 1f, 0f, 0f, 100f, 180f), "antiparallel at exact 180 deg is 180 < 180 -> false");
        Check(CombatLoopPolicy.IsBallisticConeHit(-1f, 0.1f, 0f, 1f, 0f, 0f, 100f, 180f), "non-antiparallel at 180 deg -> true");
        Check(CombatLoopPolicy.IsBallisticConeHit(-1f, 0f, 0f, 1f, 0f, 0f, 100f, 180.1f), "angle > 180 true");
        Check(CombatLoopPolicy.IsBallisticConeHit(0f, 0f, 0f, 1f, 0f, 0f, 100f, 45f), "zero to-vector degenerate -> 0 deg -> true");
        Check(CombatLoopPolicy.IsBallisticConeHit(1f, 0f, 0f, 0f, 0f, 0f, 100f, 45f), "zero dir-vector degenerate -> 0 deg -> true");
        Check(!CombatLoopPolicy.IsBallisticConeHit(float.NaN, 0f, 0f, 1f, 0f, 0f, 100f, 45f), "NaN dx false");
        Check(!CombatLoopPolicy.IsBallisticConeHit(1f, 0f, 0f, 1f, 0f, 0f, float.NaN, 45f), "NaN maxDistSqr false");
        Check(!CombatLoopPolicy.IsBallisticConeHit(1f, 0f, 0f, 1f, 0f, 0f, 100f, float.NaN), "NaN maxAngle false");

        // 10,000-seed differential fuzz across acute (15, 45, 75), right (90), and obtuse (120, 165) cones
        var rng = new Random(0x5A1C0B47);
        float[] testAngles = { 15f, 45f, 75f, 90f, 120f, 165f };
        int boundaryToleranceCount = 0;

        for (int i = 0; i < 10_000; i++)
        {
            float scale = (i % 5 == 0) ? 500f : 30f;
            float dx = (float)(rng.NextDouble() * 2.0 - 1.0) * scale;
            float dy = (float)(rng.NextDouble() * 2.0 - 1.0) * scale;
            float dz = (float)(rng.NextDouble() * 2.0 - 1.0) * scale;
            float dirX = (float)(rng.NextDouble() * 2.0 - 1.0);
            float dirY = (float)(rng.NextDouble() * 2.0 - 1.0);
            float dirZ = (float)(rng.NextDouble() * 2.0 - 1.0);
            float maxDistSqr = scale * scale * 2f;
            float maxAngle = testAngles[i % testAngles.Length];

            bool got = CombatLoopPolicy.IsBallisticConeHit(dx, dy, dz, dirX, dirY, dirZ, maxDistSqr, maxAngle);
            bool expected = ReferenceVanillaCheckBallistic(dx, dy, dz, dirX, dirY, dirZ, maxDistSqr, maxAngle);
            if (got != expected)
            {
                // Only allowable at extreme float32 acos rounding within 0.002 deg of the exact cone surface
                double toSqr = (double)dx * dx + (double)dy * dy + (double)dz * dz;
                double dirSqr = (double)dirX * dirX + (double)dirY * dirY + (double)dirZ * dirZ;
                double dot = (double)dx * dirX + (double)dy * dirY + (double)dz * dirZ;
                double exactDeg = Math.Acos(Math.Clamp(dot / Math.Sqrt(toSqr * dirSqr), -1.0, 1.0)) * (180.0 / Math.PI);
                Check(Math.Abs(exactDeg - maxAngle) < 0.005, $"Mismatch away from cone surface: exact={exactDeg} max={maxAngle}");
                boundaryToleranceCount++;
            }

            if (maxAngle < 90f)
            {
                double cos = Math.Cos((double)maxAngle * (Math.PI / 180.0));
                bool pre = CombatLoopPolicy.IsBallisticConeHitAcutePrecomputed(dx, dy, dz, dirX, dirY, dirZ, maxDistSqr, cos * cos);
                Check(pre == got, $"Precomputed acute helper disagreed with general helper at seed {i}");
            }
        }

        Check(boundaryToleranceCount < 10, $"Unexpected number of float32 boundary diffs: {boundaryToleranceCount}");
    }

#if HAS_MONOMOD
    private static void TestLiveAssemblyTargets()
    {
        string? sptRoot = typeof(CombatLoopTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "SptRoot")?.Value;
        if (string.IsNullOrEmpty(sptRoot))
            return;

        string managedDir = Path.Combine(sptRoot, "EscapeFromTarkov_Data", "Managed");
        string acsPath = Path.Combine(managedDir, "Assembly-CSharp.dll");
        Check(File.Exists(acsPath), $"Missing {acsPath}");

        using var acs = AssemblyDefinition.ReadAssembly(acsPath);
        ModuleDefinition mod = acs.MainModule;

        void AssertMethod(ModuleDefinition m, string typeFullName, string methodName, int paramCount)
        {
            TypeDefinition? t = m.GetType(typeFullName);
            Check(t != null, $"Type not found: {typeFullName}");
            bool found = t!.Methods.Any(x => x.Name == methodName && x.Parameters.Count == paramCount);
            Check(found, $"Method not found: {typeFullName}.{methodName}({paramCount} params)");
        }

        // Dead-AI + FakeCallbackCoroutine targets
        AssertMethod(mod, "EFT.Player", "OnDead", 1);
        AssertMethod(mod, "EFT.Player", "Dispose", 0);
        AssertMethod(mod, "EFT.Player", "LateUpdate", 0);
        AssertMethod(mod, "EFT.Player", "ComplexLateUpdate", 2);
        AssertMethod(mod, "EFT.Player", "LateFixedUpdateRoutine", 0);
        AssertMethod(mod, "EFT.Player", "FakeCallbackCoroutine", 0);
        AssertMethod(mod, "EFT.GameWorld", "UnregisterPlayer", 1);

        // BasePlayerCulling.CullingStateToggle targets
        AssertMethod(mod, "BasePlayerCulling/CullingStateToggle", "ManualUpdate", 0);
        AssertMethod(mod, "BasePlayerCulling/CullingStateToggle", "CheckBallistic", 1);
    }
#endif
}
