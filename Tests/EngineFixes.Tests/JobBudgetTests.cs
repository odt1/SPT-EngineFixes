using System;
using EngineFixes.Systems;
#if HAS_MONOMOD
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
#endif

namespace EngineFixes.Tests;

/// <summary>Offline tests for the raid job scheduler spin budget (decision math and its IL call-site replacement).</summary>
internal static class JobBudgetTests
{
    private const long TenMhz = 10_000_000L;

    private static void Check(bool cond, string message)
    {
        if (!cond)
            throw new Exception("ASSERT FAILED: " + message);
    }

    internal static void TestSpinTicksForBudget()
    {
        // The budget is milliseconds of real time: the tick count follows the stopwatch frequency.
        Check(JobBudgetMath.SpinTicksForBudget(1.0f, TenMhz) == 10_000L, "1.0 ms at 10 MHz is 10000 ticks");
        Check(JobBudgetMath.SpinTicksForBudget(1.0f, 1_000_000_000L) == 1_000_000L, "1.0 ms at 1 GHz is 1000000 ticks");
        Check(JobBudgetMath.SpinTicksForBudget(4.0f, TenMhz) == 40_000L, "4.0 ms at 10 MHz is 40000 ticks");

        // 0 is vanilla; so are negative, NaN, -Inf and an unusable frequency.
        Check(JobBudgetMath.SpinTicksForBudget(0f, TenMhz) == 0L, "0 is the vanilla sentinel");
        Check(JobBudgetMath.SpinTicksForBudget(-1f, TenMhz) == 0L, "negative is vanilla");
        Check(JobBudgetMath.SpinTicksForBudget(float.NaN, TenMhz) == 0L, "NaN is vanilla");
        Check(JobBudgetMath.SpinTicksForBudget(float.NegativeInfinity, TenMhz) == 0L, "-Inf is vanilla");
        Check(JobBudgetMath.SpinTicksForBudget(1.0f, 0L) == 0L, "a zero frequency is vanilla instead of a zero-length budget");

        // Anything between 0 and 0.25 ms is raised to 0.25 ms.
        long floor = JobBudgetMath.SpinTicksForBudget(JobBudgetMath.MinBudgetMs, TenMhz);
        Check(floor == 2_500L, "0.25 ms at 10 MHz is 2500 ticks");
        Check(JobBudgetMath.SpinTicksForBudget(0.01f, TenMhz) == floor, "0.01 ms is raised to the floor");
        Check(JobBudgetMath.SpinTicksForBudget(0.2499f, TenMhz) == floor, "just below the floor is raised to it");
        Check(JobBudgetMath.SpinTicksForBudget(0.3f, TenMhz) == 3_000L, "a budget above the floor is kept");

        // Anything above the setting's range, including +Inf, is lowered to 4 ms; it never overflows into a negative or zero budget.
        long ceiling = JobBudgetMath.SpinTicksForBudget(JobBudgetMath.MaxBudgetMs, TenMhz);
        Check(JobBudgetMath.SpinTicksForBudget(4.5f, TenMhz) == ceiling, "above the range is lowered to the maximum");
        Check(JobBudgetMath.SpinTicksForBudget(float.MaxValue, TenMhz) == ceiling, "float.MaxValue is lowered to the maximum");
        Check(JobBudgetMath.SpinTicksForBudget(float.PositiveInfinity, TenMhz) == ceiling, "+Inf is lowered to the maximum, not overflowed");
    }

    internal static void TestSpinDecision()
    {
        const long spin = 10_000L; // 1 ms at 10 MHz

        // EFT's own loop budget wins: the cap never starts a pass vanilla would not.
        Check(!JobBudgetMath.SpinHasTime(false, 0L, spin, true), "an exhausted native budget stays exhausted");
        Check(!JobBudgetMath.SpinHasTime(false, 0L, 0L, false), "an exhausted native budget stays exhausted without a cap");
        Check(!JobBudgetMath.SpinHasTime(false, 0L, spin, false), "an exhausted native budget stays exhausted when the cap does not apply");

        // Inside a raid the loop continues up to and including the budget, then stops.
        Check(JobBudgetMath.SpinHasTime(true, 0L, spin, true), "a fresh loop continues");
        Check(JobBudgetMath.SpinHasTime(true, spin, spin, true), "the loop continues at exactly the budget");
        Check(!JobBudgetMath.SpinHasTime(true, spin + 1L, spin, true), "the loop stops once the budget is spent");

        // Outside a raid, under the kill switch, in force mode or with the sentinel the loop is vanilla.
        Check(JobBudgetMath.SpinHasTime(true, spin * 100L, spin, false), "a cap that does not apply leaves vanilla's answer");
        Check(JobBudgetMath.SpinHasTime(true, spin * 100L, 0L, true), "the vanilla sentinel leaves vanilla's answer");
        Check(JobBudgetMath.SpinHasTime(true, spin * 100L, -1L, true), "a negative budget leaves vanilla's answer");
    }

#if HAS_MONOMOD
    private sealed class SampleScheduler
    {
        public bool HasLoopTicks => true;

        public bool HasFrameTime => true;

        public static bool StaticHasLoopTicks => true;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void ExecuteOnce()
        {
            for (int i = 0; i < 3; i++)
            {
                if (!HasLoopTicks)
                    break;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void ExecuteTwice()
        {
            if (HasLoopTicks && HasLoopTicks)
                return;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void ExecuteOther()
        {
            if (HasFrameTime || StaticHasLoopTicks)
                return;
        }
    }

    private sealed class OtherScheduler
    {
        public bool HasLoopTicks => true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CallOther(OtherScheduler other)
    {
        if (other.HasLoopTicks)
            return;
    }

    private static bool SampleSpinHook(SampleScheduler scheduler) => scheduler.HasLoopTicks;

    private static int SampleWrongShape(SampleScheduler scheduler, int extra) => extra;

    private static MethodInfo Hook() => typeof(JobBudgetTests).GetMethod(nameof(SampleSpinHook), BindingFlags.Static | BindingFlags.NonPublic)!;

    private static int Apply(MethodDefinition method, Func<ILContext, int> manipulator)
    {
        int result = 0;
        using var context = new ILContext(method);
        context.Invoke(il => result = manipulator(il));
        return result;
    }

    private static int CountCalls(MethodDefinition method, string name)
        => method.Body.Instructions.Count(ins => ins.Operand is MethodReference mr && mr.Name == name);

    private static T One<T>(IEnumerable<T> items, string what)
    {
        List<T> list = items.ToList();
        Check(list.Count == 1, $"expected exactly one {what}, found {list.Count}");
        return list[0];
    }

    private static MethodDefinition Method(AssemblyDefinition asm, Type owner, string name)
        => asm.MainModule.GetType(owner.FullName!.Replace('+', '/'))!.Methods.Single(m => m.Name == name);

    private static string ResolveSptPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("SPT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath;

        foreach (AssemblyMetadataAttribute attr in typeof(JobBudgetTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "SptRoot" && !string.IsNullOrWhiteSpace(attr.Value))
                return attr.Value;
        }

        return @"C:\Games\SPT";
    }

    internal static void TestJobBudgetIlManipulator()
    {
        using AssemblyDefinition self = AssemblyDefinition.ReadAssembly(typeof(JobBudgetTests).Assembly.Location);
        string owner = typeof(SampleScheduler).FullName!;
        const string getter = "get_HasLoopTicks";
        MethodInfo hook = Hook();

        // Exactly one matching call: replaced by the hook, which keeps the receiver on the stack.
        MethodDefinition once = Method(self, typeof(SampleScheduler), nameof(SampleScheduler.ExecuteOnce));
        Check(CountCalls(once, getter) == 1, "sample must contain exactly one HasLoopTicks call");
        Check(Apply(once, il => JobBudgetIlPatcher.ReplaceInstanceBoolGetter(il, owner, getter, hook, 1)) == 1, "the single call site is replaced");
        Check(CountCalls(once, getter) == 0 && CountCalls(once, nameof(SampleSpinHook)) == 1, "the getter call must become the hook call");
        Instruction call = once.Body.Instructions.Single(ins => ins.Operand is MethodReference mr && mr.Name == nameof(SampleSpinHook));
        Check(call.OpCode == OpCodes.Call, "the hook is a static call");

        // Two calls where one is expected, an unexpected count, another type, a static or differently named getter: nothing may change.
        MethodDefinition twice = Method(self, typeof(SampleScheduler), nameof(SampleScheduler.ExecuteTwice));
        Check(Apply(twice, il => JobBudgetIlPatcher.ReplaceInstanceBoolGetter(il, owner, getter, hook, 1)) == 0, "two call sites must fail closed");
        Check(CountCalls(twice, getter) == 2 && CountCalls(twice, nameof(SampleSpinHook)) == 0, "a failed match must leave the method untouched");
        Check(Apply(twice, il => JobBudgetIlPatcher.ReplaceInstanceBoolGetter(il, owner, getter, hook, 2)) == 2, "the matching count is replaced");

        MethodDefinition other = Method(self, typeof(JobBudgetTests), nameof(CallOther));
        Check(Apply(other, il => JobBudgetIlPatcher.ReplaceInstanceBoolGetter(il, owner, getter, hook, 1)) == 0, "a getter of another type must be left alone");
        MethodDefinition unrelated = Method(self, typeof(SampleScheduler), nameof(SampleScheduler.ExecuteOther));
        Check(Apply(unrelated, il => JobBudgetIlPatcher.ReplaceInstanceBoolGetter(il, owner, getter, hook, 1)) == 0, "a method without the call must fail closed");
        Check(Apply(unrelated, il => JobBudgetIlPatcher.ReplaceInstanceBoolGetter(il, owner, "get_StaticHasLoopTicks", hook, 1)) == 0, "a static getter must not match");

        // A replacement that does not fit the call is a programming error, not a silent no-op.
        MethodInfo wrong = typeof(JobBudgetTests).GetMethod(nameof(SampleWrongShape), BindingFlags.Static | BindingFlags.NonPublic)!;
        bool threw = false;
        try
        {
            Apply(Method(self, typeof(SampleScheduler), nameof(SampleScheduler.ExecuteOnce)), il => JobBudgetIlPatcher.ReplaceInstanceBoolGetter(il, owner, getter, wrong, 1));
        }
        catch (ArgumentException)
        {
            threw = true;
        }

        Check(threw, "a replacement with the wrong signature must be rejected");

        string managed = Path.Combine(ResolveSptPath(), "EscapeFromTarkov_Data", "Managed", "Assembly-CSharp.dll");
        if (!File.Exists(managed))
        {
            Console.WriteLine("       [SKIP] Live Assembly-CSharp.dll JobScheduler verification (SPT Managed dir not found)");
            return;
        }

        using AssemblyDefinition game = AssemblyDefinition.ReadAssembly(managed);
        TypeDefinition scheduler = One(game.MainModule.GetTypes().Where(t => t.FullName == "Diz.Jobs.JobScheduler"), "Diz.Jobs.JobScheduler");
        FieldDefinition loop = One(scheduler.Fields.Where(f => f.Name == "_loop"), "JobScheduler._loop");
        Check(loop.FieldType.FullName == "System.Diagnostics.Stopwatch", "JobScheduler._loop must be a Stopwatch (the hook reads its ElapsedTicks)");

        // ExecuteContinuations has exactly one HasLoopTicks call (the loop-continue test after a pass); ProcessContinuations
        // has the per-continuation one, which is deliberately left to EFT.
        MethodDefinition execute = One(scheduler.Methods.Where(m => m.Name == "ExecuteContinuations" && !m.HasParameters), "ExecuteContinuations");
        Check(CountCalls(execute, getter) == 1, "ExecuteContinuations must contain exactly one HasLoopTicks call");
        Check(Apply(execute, il => JobBudgetIlPatcher.ReplaceInstanceBoolGetter(il, "Diz.Jobs.JobScheduler", getter, hook, 1)) == 1,
            "the live ExecuteContinuations call site is replaced");
        Check(CountCalls(execute, getter) == 0 && CountCalls(execute, nameof(SampleSpinHook)) == 1, "the live getter call must become the hook call");
        Check(CountCalls(execute, "ManualUpdate") == 1 && CountCalls(execute, "get_HasFrameTime") == 1,
            "the pass and the frame-time test must stay vanilla");
        Console.WriteLine("       Verified JobBudget IL manipulator against synthetic samples + live Assembly-CSharp.dll");
    }
#endif
}
