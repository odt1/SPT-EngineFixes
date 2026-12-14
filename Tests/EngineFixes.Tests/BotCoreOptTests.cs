using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
#if HAS_MONOMOD
using Mono.Cecil;
using Mono.Cecil.Cil;
#endif

namespace EngineFixes.Tests;

/// <summary>
/// Offline unit tests and live Assembly-CSharp.dll PE/IL verification for Wave 3
/// (BotCoreOpt + FrameAllocOpt Wave 3C/3D optimizations).
/// </summary>
internal static class BotCoreOptTests
{
    private const float MuzzleNearSqr = 20f * 20f;
    private const float MuzzleFarSqr = 22f * 22f;
    private const float VanillaFumeVisibleSqr = 10f * 10f;
    private const int MuzzleStaggerMask = 7;
    private const int MuzzleStaggerPeriod = 8;
    private const long DefaultCoreStopwatchSkipTicks = 10_000_000L;

    public static void Run()
    {
        TestRollingMedianAverageBitExactParity();
        TestMuzzleStaggerAndHysteresisMath();
        TestMuzzleIndoorAttenuationDedup();
        TestStationaryTriggerSearchParity();
        TestConditionCounterSnapshotParity();
#if HAS_MONOMOD
        TestLiveAssemblyCSharpTargetsAndIlPatterns();
#endif
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception("ASSERT FAILED: " + message);
    }

    // -------------------------------------------------------------------------
    // 1. RollingMedian.Avarage bit-exact IEEE-754 parity vs Enumerable.Sum
    // -------------------------------------------------------------------------

    private static float FastRollingMedianAverage(float[] buffer, int bufferCount)
    {
        if (bufferCount == 0)
            return 0f;

        double sum = 0.0;
        for (int i = 0; i < buffer.Length; i++)
        {
            sum += buffer[i];
        }

        return (float)sum / (float)bufferCount;
    }

    private static float VanillaRollingMedianAverage(float[] buffer, int bufferCount)
    {
        if (bufferCount == 0)
            return 0f;

        return buffer.Sum() / (float)bufferCount;
    }

    private static void AssertFloatBitExact(float got, float expected, string context)
    {
        if (float.IsNaN(expected))
        {
            Check(float.IsNaN(got), $"{context}: expected NaN, got {got}");
            return;
        }

        int gotBits = BitConverter.SingleToInt32Bits(got);
        int expBits = BitConverter.SingleToInt32Bits(expected);
        Check(gotBits == expBits, $"{context}: expected {expected:R} (0x{expBits:X8}), got {got:R} (0x{gotBits:X8})");
    }

    internal static void TestRollingMedianAverageBitExactParity()
    {
        // Empty buffer
        AssertFloatBitExact(FastRollingMedianAverage(new float[8], 0), VanillaRollingMedianAverage(new float[8], 0), "empty buffer");

        // Special float cases: zeros, -0f, negatives, subnormals, extreme magnitudes, Infinity, NaN
        float[][] edgeCases =
        {
            new[] { 0f, 0f, 0f, 0f },
            new[] { -0f, -0f, -0f },
            new[] { -1f, 1f, -0.5f, 0.5f },
            new[] { 1e7f, 1e-7f, 1e-7f, -1e7f },
            new[] { float.Epsilon, float.Epsilon, -float.Epsilon, 0f },
            new[] { 123456.789f, -0.0001234f, 0.33333334f, 42.125f, -99999.5f },
            new[] { float.MaxValue * 0.25f, float.MaxValue * 0.25f, float.MaxValue * 0.25f },
            new[] { float.PositiveInfinity, 1f },
            new[] { float.NegativeInfinity, -1f },
            new[] { float.NaN, 1f, 2f },
        };

        for (int c = 0; c < edgeCases.Length; c++)
        {
            float[] arr = edgeCases[c];
            for (int count = 1; count <= arr.Length; count++)
            {
                AssertFloatBitExact(
                    FastRollingMedianAverage(arr, count),
                    VanillaRollingMedianAverage(arr, count),
                    $"edge case #{c} count={count}");
            }
        }

        // Simulate real RollingMedian.AddValue circular fills (partial -> wrapped) across multiple sizes
        var rng = new Random(0x3D4A9173);
        int[] sizes = { 1, 2, 3, 5, 10, 16, 32, 64 };
        foreach (int size in sizes)
        {
            float[] buf = new float[size];
            int count = 0;
            int counter = 0;

            for (int step = 0; step < size * 4; step++)
            {
                float val = step % 7 == 0
                    ? 0f
                    : (float)((rng.NextDouble() * 2.0 - 1.0) * Math.Pow(10.0, rng.Next(-5, 6)));

                if (count < size)
                    count++;
                counter = (counter + 1) % size;
                buf[counter] = val;

                AssertFloatBitExact(
                    FastRollingMedianAverage(buf, count),
                    VanillaRollingMedianAverage(buf, count),
                    $"circular size={size} step={step}");
            }
        }

        // 500 random arrays (partial and full counts)
        for (int trial = 0; trial < 500; trial++)
        {
            int len = rng.Next(1, 48);
            int count = rng.Next(1, len + 1);
            float[] buf = new float[len];
            for (int i = 0; i < count; i++)
            {
                buf[i] = (float)((rng.NextDouble() - 0.5) * 1000.0);
            }

            AssertFloatBitExact(
                FastRollingMedianAverage(buf, count),
                VanillaRollingMedianAverage(buf, count),
                $"random trial={trial} len={len} count={count}");
        }
    }

    // -------------------------------------------------------------------------
    // 2. MuzzleManager stagger / hysteresis math & shot reactivation
    // -------------------------------------------------------------------------

    private static bool EvaluateMuzzleNear(float sqrDist, bool wasNear)
    {
        if (float.IsNaN(sqrDist))
            return true;
        return wasNear ? sqrDist <= MuzzleFarSqr : sqrDist <= MuzzleNearSqr;
    }

    private static bool ShouldRefreshMuzzleDistance(int frame, int staggerSlot, int lastCheckFrame)
    {
        return lastCheckFrame < 0
            || ((frame + staggerSlot) & MuzzleStaggerMask) == 0
            || (uint)(frame - lastCheckFrame) >= (uint)MuzzleStaggerPeriod;
    }

    private static bool IsMuzzleCurveIdle(bool tAfterEnd, float nextTime, float now, float shotLength, float tMaxAllowed)
    {
        if (!tAfterEnd || shotLength <= 0f)
            return false;
        float t = 1f - (nextTime - now) / shotLength;
        return t > tMaxAllowed;
    }

    internal static void TestMuzzleStaggerAndHysteresisMath()
    {
        // 20 m threshold must give a full 10 m buffer outside vanilla's 10 m visible fume emission radius.
        Check(MuzzleNearSqr == 400f, "enter-near threshold must be 20 m (400 sqr)");
        Check(MuzzleFarSqr == 484f, "exit-far threshold must be 22 m (484 sqr)");
        Check(VanillaFumeVisibleSqr == 100f && MuzzleNearSqr >= VanillaFumeVisibleSqr * 4f,
            "20 m threshold must be at least 2x vanilla 10 m fume radius");

        // Inside 10 m emission radius: always near regardless of prior state.
        Check(EvaluateMuzzleNear(0f, wasNear: false), "0 m must be near");
        Check(EvaluateMuzzleNear(VanillaFumeVisibleSqr, wasNear: false), "10 m must be near");
        Check(EvaluateMuzzleNear(MuzzleNearSqr, wasNear: false), "20 m boundary must enter near");

        // Hysteresis band (20 m..22 m]: preserves prior state cleanly.
        Check(EvaluateMuzzleNear(21f * 21f, wasNear: true), "21 m must stay near while exiting");
        Check(!EvaluateMuzzleNear(21f * 21f, wasNear: false), "21 m must stay far while approaching");
        Check(EvaluateMuzzleNear(MuzzleFarSqr, wasNear: true), "22 m exact boundary stays near");
        Check(!EvaluateMuzzleNear(22.01f * 22.01f, wasNear: true), "22.01 m must exit to far");

        // NaN fails safe to near (never suppress updates on corrupt transform).
        Check(EvaluateMuzzleNear(float.NaN, wasNear: false), "NaN must fail safe to near");

        // Stagger coverage: every slot 0..7 fires exactly once in every contiguous 8-frame window.
        for (int slot = 0; slot < MuzzleStaggerPeriod; slot++)
        {
            // Initial check always triggers immediately when lastCheckFrame < 0.
            Check(ShouldRefreshMuzzleDistance(1, slot, -1), $"slot {slot} must trigger on first frame");

            for (int start = 0; start < 256; start++)
            {
                int hits = 0;
                for (int offset = 0; offset < MuzzleStaggerPeriod; offset++)
                {
                    if (((start + offset + slot) & MuzzleStaggerMask) == 0)
                        hits++;
                }
                Check(hits == 1, $"slot {slot} window [{start}..{start + 7}] must refresh exactly once, got {hits}");
            }

            // Elapsed fallback triggers after >= 8 frames even off-slot (e.g., after component was disabled).
            Check(ShouldRefreshMuzzleDistance(100, slot, 92), $"slot {slot} must refresh after 8 elapsed frames");
        }

        // Worst-case closing distance over 8 frames at 15 m/s even at 30 fps (4.0 m) < 10 m safety margin.
        float worstCaseApproachMeters = 15f * (MuzzleStaggerPeriod / 30f);
        Check(worstCaseApproachMeters < (20f - 10f), "worst-case stagger approach must stay within 10 m safety buffer");

        // Shot() reactivation guard: even when _tAfterEnd is latched true from a previous shot,
        // firing again sets _nextTime = now + shotLength -> t = 0 <= _tMaxAllowedValue -> NOT idle!
        const float shotLen = 0.1f;
        const float tMax = 1.0f;
        Check(!IsMuzzleCurveIdle(tAfterEnd: false, nextTime: 0f, now: 100f, shotLength: shotLen, tMaxAllowed: tMax),
            "_tAfterEnd == false must never be skipped");
        Check(IsMuzzleCurveIdle(tAfterEnd: true, nextTime: 10f, now: 100f, shotLength: shotLen, tMaxAllowed: tMax),
            "old completed shot with _tAfterEnd == true is idle");
        Check(!IsMuzzleCurveIdle(tAfterEnd: true, nextTime: 100.1f, now: 100f, shotLength: shotLen, tMaxAllowed: tMax),
            "newly fired shot with _tAfterEnd still true must NOT be skipped (t == 0 <= tMax)");
        Check(!IsMuzzleCurveIdle(tAfterEnd: true, nextTime: 100.1f, now: 100.1f, shotLength: shotLen, tMaxAllowed: tMax),
            "shot at t == 1.0 == tMax must NOT be skipped");
        Check(IsMuzzleCurveIdle(tAfterEnd: true, nextTime: 100.1f, now: 100.11f, shotLength: shotLen, tMaxAllowed: tMax),
            "shot past tMax with _tAfterEnd == true becomes idle");
        Check(!IsMuzzleCurveIdle(tAfterEnd: true, nextTime: 10f, now: 100f, shotLength: 0f, tMaxAllowed: tMax),
            "zero ShotLength must fail safe (not idle)");
        Check(!IsMuzzleCurveIdle(tAfterEnd: true, nextTime: 10f, now: 100f, shotLength: shotLen, tMaxAllowed: float.MaxValue),
            "non-ClampForever curve (_tMaxAllowedValue == float.MaxValue) must never be skipped");
    }

    internal static void TestMuzzleIndoorAttenuationDedup()
    {
        int lastFrame = -1;
        int lastHash = 0;
        int ran = 0;
        int skipped = 0;

        bool ShouldRun(int frame, int hash)
        {
            if (lastFrame == frame && lastHash == hash)
            {
                skipped++;
                return false;
            }
            lastFrame = frame;
            lastHash = hash;
            ran++;
            return true;
        }

        // Frame 10: 58 weapons call UpdateMBOITIndoorAttenuation on same Effects instance -> 1 run, 57 skips.
        for (int w = 0; w < 58; w++)
        {
            bool exec = ShouldRun(10, 42);
            Check(exec == (w == 0), $"frame 10 weapon {w}: expected exec={w == 0}");
        }
        Check(ran == 1 && skipped == 57, $"frame 10 expected 1 ran / 57 skipped, got {ran}/{skipped}");

        // Frame 11: runs once again.
        for (int w = 0; w < 58; w++)
        {
            ShouldRun(11, 42);
        }
        Check(ran == 2 && skipped == 114, $"frame 11 expected 2 ran / 114 skipped, got {ran}/{skipped}");

        // Different Effects instance on same frame still executes once.
        Check(ShouldRun(11, 99), "distinct Effects instance on same frame must run once");
        Check(!ShouldRun(11, 99), "repeat call on distinct Effects instance same frame must skip");
    }

    // -------------------------------------------------------------------------
    // 3. TriggerColliderSearcher stationary diff & multi-exit parity
    // -------------------------------------------------------------------------

    internal static void TestStationaryTriggerSearchParity()
    {
        // Verify _defaultCore vs _hoboCore tick thresholds.
        long defaultCoreTicks = (long)(9999f * 10000f);
        long hoboCoreTicks = (long)(0.5f * 10000f);
        Check(defaultCoreTicks >= DefaultCoreStopwatchSkipTicks, "_defaultCore (~10 s) must skip Stopwatch");
        Check(hoboCoreTicks < DefaultCoreStopwatchSkipTicks, "_hoboCore (0.5 ms) must preserve Stopwatch");

        // Simulate vanilla vs optimized diff behavior across move, stationary, and simultaneous 2-collider exit.
        object c1 = new();
        object c2 = new();
        object c3 = new();

        var vanillaEntered = new List<object>();
        var optEntered = new List<object>();
        var vanillaLog = new List<string>();
        var optLog = new List<string>();
        bool diffPending = true;
        int optSkips = 0;

        void StepVanilla(object[] hits)
        {
            int count2 = vanillaEntered.Count;
            for (int i = 0; i < count2; i++)
            {
                object col = vanillaEntered[i];
                bool found = false;
                for (int j = 0; j < hits.Length; j++)
                {
                    if (ReferenceEquals(hits[j], col)) { found = true; break; }
                }
                if (!found)
                {
                    vanillaEntered.RemoveAt(i);
                    vanillaLog.Add("exit:" + col.GetHashCode());
                    count2 = vanillaEntered.Count;
                }
            }
            for (int i = 0; i < hits.Length; i++)
            {
                object col = hits[i];
                bool found = false;
                for (int k = 0; k < count2; k++)
                {
                    if (ReferenceEquals(col, vanillaEntered[k])) { found = true; break; }
                }
                if (!found)
                {
                    vanillaEntered.Add(col);
                    vanillaLog.Add("enter:" + col.GetHashCode());
                    count2 = vanillaEntered.Count;
                }
            }
        }

        void StepOpt(object[] hits, bool moved)
        {
            if (moved)
                diffPending = true;
            if (!diffPending)
            {
                optSkips++;
                return;
            }
            bool anyExited = false;
            int count2 = optEntered.Count;
            for (int i = 0; i < count2; i++)
            {
                object col = optEntered[i];
                bool found = false;
                for (int j = 0; j < hits.Length; j++)
                {
                    if (ReferenceEquals(hits[j], col)) { found = true; break; }
                }
                if (!found)
                {
                    optEntered.RemoveAt(i);
                    optLog.Add("exit:" + col.GetHashCode());
                    count2 = optEntered.Count;
                    anyExited = true;
                }
            }
            for (int i = 0; i < hits.Length; i++)
            {
                object col = hits[i];
                bool found = false;
                for (int k = 0; k < count2; k++)
                {
                    if (ReferenceEquals(col, optEntered[k])) { found = true; break; }
                }
                if (!found)
                {
                    optEntered.Add(col);
                    optLog.Add("enter:" + col.GetHashCode());
                    count2 = optEntered.Count;
                }
            }
            diffPending = anyExited;
        }

        // Move into [c1, c2], stay stationary for 5 frames, then move out to [c3] (exiting both c1 and c2!),
        // then stay stationary for 5 more frames.
        (object[] Hits, bool Moved)[] timeline =
        {
            (new[] { c1, c2 }, true),
            (new[] { c1, c2 }, false),
            (new[] { c1, c2 }, false),
            (new[] { c1, c2 }, false),
            (new[] { c3 }, true),       // simultaneous exit of c1 & c2 -> vanilla exits c1 on this frame
            (new[] { c3 }, false),      // vanilla exits c2 on next frame; opt must ALSO exit c2 on this frame!
            (new[] { c3 }, false),      // settled -> opt skips!
            (new[] { c3 }, false),      // settled -> opt skips!
        };

        for (int step = 0; step < timeline.Length; step++)
        {
            StepVanilla(timeline[step].Hits);
            StepOpt(timeline[step].Hits, timeline[step].Moved);
            Check(vanillaEntered.SequenceEqual(optEntered), $"step {step}: entered lists diverged");
            Check(vanillaLog.SequenceEqual(optLog), $"step {step}: enter/exit event logs diverged");
        }

        Check(optSkips == 4, $"expected 4 stationary diff skips (3 after enter + 1 after multi-exit settled), got {optSkips}");
    }

    // -------------------------------------------------------------------------
    // 4. ConditionCounterManager 0 / 1 / N match + re-entrant mutation parity
    // -------------------------------------------------------------------------

    internal static void TestConditionCounterSnapshotParity()
    {
        // Verify 0-match, 1-match, and N-match snapshot logic produces identical callback sequence
        // to GetCounters(checks).ToArray() even when a callback clears/mutates _counters re-entrantly.
        void RunScenario(int[] initial, Func<int, bool> matches, bool clearOnFirstCallback)
        {
            var vanillaList = new List<int>(initial);
            var vanillaFired = new List<int>();
            int[] snap = vanillaList.Where(matches).ToArray();
            foreach (int c in snap)
            {
                vanillaFired.Add(c);
                if (clearOnFirstCallback)
                    vanillaList.Clear();
            }

            var fastList = new List<int>(initial);
            var fastFired = new List<int>();
            int? firstMatch = null;
            List<int>? multiMatches = null;
            for (int i = 0; i < fastList.Count; i++)
            {
                int c = fastList[i];
                if (matches(c))
                {
                    if (!firstMatch.HasValue)
                    {
                        firstMatch = c;
                    }
                    else
                    {
                        if (multiMatches == null)
                        {
                            multiMatches = new List<int>(4) { firstMatch.Value };
                        }
                        multiMatches.Add(c);
                    }
                }
            }

            if (multiMatches != null)
            {
                for (int i = 0; i < multiMatches.Count; i++)
                {
                    fastFired.Add(multiMatches[i]);
                    if (clearOnFirstCallback)
                        fastList.Clear();
                }
            }
            else if (firstMatch.HasValue)
            {
                fastFired.Add(firstMatch.Value);
                if (clearOnFirstCallback)
                    fastList.Clear();
            }

            Check(vanillaFired.SequenceEqual(fastFired), "ConditionCounterManager fired order must match .ToArray()");
            Check(vanillaList.SequenceEqual(fastList), "ConditionCounterManager post-mutation list must match");
        }

        RunScenario(new[] { 1, 2, 3 }, _ => false, clearOnFirstCallback: true);
        RunScenario(new[] { 1, 2, 3 }, x => x == 2, clearOnFirstCallback: true);
        RunScenario(new[] { 1, 2, 3, 4, 5 }, x => x % 2 == 1, clearOnFirstCallback: true);
        RunScenario(new[] { 10, 20, 30 }, _ => true, clearOnFirstCallback: false);
    }

    // -------------------------------------------------------------------------
    // 5. Live Assembly-CSharp.dll PE metadata & IL pattern verification
    // -------------------------------------------------------------------------

#if HAS_MONOMOD
    private static string ResolveSptPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("SPT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath;

        foreach (AssemblyMetadataAttribute attr in typeof(BotCoreOptTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "SptRoot" && !string.IsNullOrWhiteSpace(attr.Value))
                return attr.Value;
        }

        return @"C:\Games\SPT";
    }

    private static TypeDefinition RequireType(ModuleDefinition module, string fullName)
    {
        TypeDefinition? td = module.GetType(fullName);
        Check(td != null, $"Missing type in Assembly-CSharp.dll: {fullName}");
        return td!;
    }

    private static FieldDefinition RequireField(TypeDefinition type, string name, string? expectedTypeFullName = null)
    {
        FieldDefinition? fd = type.Fields.FirstOrDefault(f => f.Name == name);
        Check(fd != null, $"Missing field {type.FullName}.{name}");
        if (expectedTypeFullName != null)
        {
            Check(fd!.FieldType.FullName == expectedTypeFullName,
                $"Field {type.FullName}.{name} type mismatch: expected {expectedTypeFullName}, got {fd.FieldType.FullName}");
        }
        return fd!;
    }

    private static MethodDefinition RequireMethod(TypeDefinition type, string name, params string[] paramTypeFullNames)
    {
        MethodDefinition? md = type.Methods.FirstOrDefault(m =>
            m.Name == name
            && m.Parameters.Count == paramTypeFullNames.Length
            && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(paramTypeFullNames));
        Check(md != null, $"Missing method {type.FullName}.{name}({string.Join(", ", paramTypeFullNames)})");
        return md!;
    }

    internal static void TestLiveAssemblyCSharpTargetsAndIlPatterns()
    {
        string managedPath = Path.Combine(ResolveSptPath(), "EscapeFromTarkov_Data", "Managed", "Assembly-CSharp.dll");
        if (!File.Exists(managedPath))
        {
            Console.WriteLine("       [SKIP] Live Assembly-CSharp.dll Wave 3 PE/IL verification (SPT Managed dir not found)");
            return;
        }

        using AssemblyDefinition asm = AssemblyDefinition.ReadAssembly(managedPath);
        ModuleDefinition mod = asm.MainModule;

        // --- Wave 3A: SimpleCharacterController.Move dead _isAbsoluteGrounded raycast ---
        TypeDefinition scc = RequireType(mod, "SimpleCharacterController");
        RequireField(scc, "_isAbsoluteGrounded", "System.Boolean");
        RequireField(scc, "_collisionMask", "UnityEngine.LayerMask");
        MethodDefinition sccMove = RequireMethod(scc, "Move", "UnityEngine.Vector3", "System.Single");
        Check(sccMove.ReturnType.FullName == "UnityEngine.CollisionFlags", "SimpleCharacterController.Move return type mismatch");

        var moveInstrs = sccMove.Body.Instructions;
        int raycastCalls = 0;
        int anchoredCalls = 0;
        for (int i = 0; i < moveInstrs.Count; i++)
        {
            Instruction ins = moveInstrs[i];
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                && ins.Operand is MethodReference mr
                && !mr.HasThis
                && mr.Name == "Raycast"
                && mr.DeclaringType?.FullName == "UnityEngine.Physics"
                && mr.Parameters.Count == 5
                && mr.Parameters[0].ParameterType.FullName == "UnityEngine.Vector3"
                && mr.Parameters[1].ParameterType.FullName == "UnityEngine.Vector3"
                && mr.Parameters[2].ParameterType.FullName == "System.Single"
                && mr.Parameters[3].ParameterType.FullName == "System.Int32"
                && mr.Parameters[4].ParameterType.FullName == "UnityEngine.QueryTriggerInteraction")
            {
                raycastCalls++;
                int limit = Math.Min(moveInstrs.Count - 1, i + 10);
                for (int j = i + 1; j <= limit; j++)
                {
                    if (moveInstrs[j].OpCode == OpCodes.Stfld
                        && moveInstrs[j].Operand is FieldReference fr
                        && fr.Name == "_isAbsoluteGrounded"
                        && fr.DeclaringType?.FullName == "SimpleCharacterController"
                        && moveInstrs[j - 1].OpCode == OpCodes.Or)
                    {
                        anchoredCalls++;
                        break;
                    }
                }
            }
        }
        Check(raycastCalls == 1 && anchoredCalls == 1,
            $"SimpleCharacterController.Move must have exactly 1 Physics.Raycast feeding _isAbsoluteGrounded (got calls={raycastCalls}, anchored={anchoredCalls})");

        // --- Wave 3B: MuzzleManager + Systems.Effects.Effects ---
        TypeDefinition muzzleMgr = RequireType(mod, "MuzzleManager");
        MethodDefinition muzzleUpdate = RequireMethod(muzzleMgr, "ManualUpdate");
        Check(muzzleUpdate.Body.CodeSize > 48, $"MuzzleManager.ManualUpdate IL size {muzzleUpdate.Body.CodeSize} must exceed Mono inline threshold");
        RequireField(muzzleMgr, "_tAfterEnd", "System.Boolean");
        RequireField(muzzleMgr, "_tMaxAllowedValue", "System.Single");
        RequireField(muzzleMgr, "_nextTime", "System.Single");
        RequireField(muzzleMgr, "ShotLength", "System.Single");
        RequireField(muzzleMgr, "_muzzleFumes", "MuzzleFume[]");
        RequireField(muzzleMgr, "Hierarchy", "UnityEngine.Transform");

        TypeDefinition effects = RequireType(mod, "Systems.Effects.Effects");
        MethodDefinition updateIndoor = RequireMethod(effects, "UpdateMBOITIndoorAttenuation");
        Check(updateIndoor.Body.CodeSize > 48, $"Effects.UpdateMBOITIndoorAttenuation IL size {updateIndoor.Body.CodeSize} must exceed Mono inline threshold");

        // --- Wave 3E: TriggerColliderSearcher.Core ---
        TypeDefinition tcs = RequireType(mod, "TriggerColliderSearcher");
        TypeDefinition? core = tcs.NestedTypes.FirstOrDefault(t => t.Name == "Core");
        Check(core != null, "Missing nested type TriggerColliderSearcher/Core");
        MethodDefinition coreCtor = RequireMethod(core!, ".ctor", "System.String", "UnityEngine.Collider", "System.Single");
        Check(coreCtor.Body.CodeSize > 48 && coreCtor.Body.ExceptionHandlers.Count == 0,
            "TriggerColliderSearcher.Core..ctor must be > 48 bytes with 0 exception handlers");

        var ctorInstrs = coreCtor.Body.Instructions;
        int searchCalls = 0;
        int searchAnchored = 0;
        for (int i = 0; i < ctorInstrs.Count; i++)
        {
            Instruction ins = ctorInstrs[i];
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                && ins.Operand is MethodReference mr
                && mr.HasThis
                && mr.Name == "Search"
                && mr.Parameters.Count == 0
                && mr.DeclaringType?.FullName == "TriggerColliderSearcher/Core")
            {
                searchCalls++;
                if (i + 1 < ctorInstrs.Count
                    && ctorInstrs[i + 1].OpCode == OpCodes.Stfld
                    && ctorInstrs[i + 1].Operand is FieldReference fr
                    && fr.Name == "_searchWorker")
                {
                    searchAnchored++;
                }
            }
        }
        Check(searchCalls == 1 && searchAnchored == 1,
            $"TriggerColliderSearcher.Core..ctor must have exactly 1 Core.Search() -> _searchWorker store (got calls={searchCalls}, anchored={searchAnchored})");

        RequireField(core!, "_hits", "UnityEngine.Collider[]");
        RequireField(core!, "_hitsTempBuffer", "UnityEngine.Collider[][]");
        RequireField(core!, "_boundsGetter");
        RequireField(core!, "OverrideTransformPosition", "UnityEngine.Transform");
        RequireField(core!, "_physicsWorldTypeMask");
        RequireField(core!, "_collider", "UnityEngine.Collider");
        RequireField(core!, "_castLayerMask", "UnityEngine.LayerMask");
        RequireField(core!, "_enteredColliders");
        RequireField(core!, "_enteredCollidersWithStay");
        RequireField(core!, "_coroutineTimeBreakerInterval", "System.Int64");
        RequireField(core!, "_stopwatch", "System.Diagnostics.Stopwatch");
        RequireField(core!, "_searchWorker", "System.Collections.IEnumerator");
        RequireMethod(core!, "PerformEnter", "UnityEngine.Collider");
        RequireMethod(core!, "PerformExit", "UnityEngine.Collider", "System.Int32");
        RequireMethod(core!, "PerformStay", "UnityEngine.Collider");

        // --- Wave 3C: Player.LateUpdate -> ProceduralWeaponAnimation.StartFovCoroutine ---
        TypeDefinition playerType = RequireType(mod, "EFT.Player");
        MethodDefinition playerLateUpdate = RequireMethod(playerType, "LateUpdate");
        Check(playerLateUpdate.Body.CodeSize > 48 && playerLateUpdate.Body.ExceptionHandlers.Count == 0,
            "Player.LateUpdate must be > 48 bytes with 0 exception handlers");
        int fovCalls = 0;
        foreach (Instruction ins in playerLateUpdate.Body.Instructions)
        {
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                && ins.Operand is MethodReference mr
                && mr.HasThis
                && mr.Name == "StartFovCoroutine"
                && mr.Parameters.Count == 1
                && mr.DeclaringType?.FullName == "EFT.Animations.ProceduralWeaponAnimation"
                && mr.Parameters[0].ParameterType.FullName == "EFT.Player")
            {
                fovCalls++;
            }
        }
        Check(fovCalls == 1, $"Player.LateUpdate must contain exactly 1 StartFovCoroutine(Player) call, got {fovCalls}");

        TypeDefinition pwaType = RequireType(mod, "EFT.Animations.ProceduralWeaponAnimation");
        RequireField(pwaType, "_strategy", "IProceduralAnimationStrategy");
        RequireMethod(pwaType, "get_PointOfView");
        RequireMethod(pwaType, "StartFovCoroutine", "EFT.Player");
        RequireType(mod, "ThirdPersonStrategy");
        RequireType(mod, "StationaryStrategy");
        RequireType(mod, "MountingStrategy");
        RequireType(mod, "FirstPersonStrategy");
        RequireField(playerType, "RibcageScaleCurrent", "System.Single");
        RequireMethod(playerType, "get_PlayerBones");

        // --- Wave 3D-1: Quest GetItemsForConditionCount (Backend + Game) ---
        TypeDefinition qBackend = RequireType(mod, "EFT.Quests.ConditionsConnectorsManagerQuestClientBackend");
        MethodDefinition mBackendCount = RequireMethod(qBackend, "GetItemsForConditionCount", "EFT.InventoryLogic.Inventory", "EFT.Quests.ConditionFindItem");
        Check(mBackendCount.IsVirtual && mBackendCount.ReturnType.FullName == "System.Int32", "Backend GetItemsForConditionCount signature mismatch");

        TypeDefinition qGame = RequireType(mod, "EFT.Quests.ConditionsConnectorsManagerQuestClientGame");
        MethodDefinition mGameCount = RequireMethod(qGame, "GetItemsForConditionCount", "EFT.InventoryLogic.Inventory", "EFT.Quests.ConditionFindItem");
        Check(mGameCount.IsVirtual && mGameCount.ReturnType.FullName == "System.Int32", "Game GetItemsForConditionCount signature mismatch");

        TypeDefinition condFind = RequireType(mod, "EFT.Quests.ConditionFindItem");
        RequireMethod(condFind, "get_TargetIsCategory");
        TypeDefinition condItem = RequireType(mod, "EFT.Quests.ConditionItem");
        RequireField(condItem, "minDurability", "System.Int32");
        RequireField(condItem, "maxDurability", "System.Int32");
        RequireField(condItem, "dogtagLevel", "System.Int32");
        RequireField(condItem, "onlyFoundInRaid", "System.Boolean");
        RequireField(condItem, "isEncoded", "System.Boolean");

        TypeDefinition invType = RequireType(mod, "EFT.InventoryLogic.Inventory");
        RequireField(invType, "Stash");
        RequireField(invType, "Equipment");
        RequireField(invType, "QuestRaidItems");
        RequireField(invType, "QuestStashItems");
        RequireField(invType, "SortingTable");
        RequireField(RequireType(mod, "EFT.InventoryLogic.GridItemCollection"), "Items");
        RequireField(RequireType(mod, "EFT.InventoryLogic.StackSlot"), "_items");

        // --- Wave 3D-2: EnemyInfo.HaveNightVision ---
        TypeDefinition enemyInfo = RequireType(mod, "EnemyInfo");
        MethodDefinition haveNvg = RequireMethod(enemyInfo, "HaveNightVision");
        Check(haveNvg.ReturnType.FullName == "System.Boolean" && haveNvg.Body.CodeSize > 48,
            $"EnemyInfo.HaveNightVision mismatch (IL size={haveNvg.Body.CodeSize})");
        RequireType(mod, "EFT.InventoryLogic.NightVisionComponent");

        // --- Wave 3D-3: ConditionCounterManager.Test ---
        TypeDefinition ccm = RequireType(mod, "EFT.Quests.ConditionCounterManager");
        MethodDefinition ccmTest2 = RequireMethod(ccm, "Test", "System.Int32", "EFT.Quests.ConditionCheck[]");
        Check(!ccmTest2.IsStatic, "ConditionCounterManager.Test(int, ConditionCheck[]) must be instance");
        MethodDefinition ccmTest3 = RequireMethod(ccm, "Test", "System.Int32", "EFT.Quests.TaskConditionCounter", "EFT.Quests.ConditionCheck[]");
        Check(ccmTest3.IsStatic, "ConditionCounterManager.Test(int, TaskConditionCounter, ConditionCheck[]) must be static");
        RequireField(ccm, "_counters");
        RequireMethod(RequireType(mod, "EFT.Quests.ConditionCollection"), "MatchIdentities", "EFT.Quests.ConditionCheck[]");

        // --- Wave 3D-4: RollingMedian.get_Avarage ---
        TypeDefinition rm = RequireType(mod, "RollingMedian");
        MethodDefinition rmAvg = RequireMethod(rm, "get_Avarage");
        Check(rmAvg.ReturnType.FullName == "System.Single" && rmAvg.Body.CodeSize > 48,
            $"RollingMedian.get_Avarage mismatch (IL size={rmAvg.Body.CodeSize})");
        RequireField(rm, "bufferCount", "System.Int32");
        RequireField(rm, "_dirty", "System.Boolean");
        RequireField(rm, "buffer", "System.Single[]");
        RequireField(rm, "cachedAvarage", "System.Single");

        Console.WriteLine("       Verified Wave 3 PE metadata & exact IL patterns against live Assembly-CSharp.dll");
    }
#endif
}
