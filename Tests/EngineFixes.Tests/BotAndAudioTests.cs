using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using EngineFixes.Systems;
#if HAS_MONOMOD
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
#endif

namespace EngineFixes.Tests;

/// <summary>Offline tests for the audio reader batch mapping and the bot spawn wait decisions.</summary>
internal static class BotAndAudioTests
{
    private static void Check(bool cond, string message)
    {
        if (!cond)
            throw new Exception("ASSERT FAILED: " + message);
    }

    internal static void TestAudioBatchSizeMapping()
    {
        // 300 is the vanilla sentinel; anything at or below it is vanilla.
        Check(AudioLoadingMath.ConfiguredBatchSize(300) == 300, "300 is vanilla");
        Check(AudioLoadingMath.ConfiguredBatchSize(299) == 300, "299 is vanilla");
        Check(AudioLoadingMath.ConfiguredBatchSize(0) == 300, "0 is vanilla");
        Check(AudioLoadingMath.ConfiguredBatchSize(-5) == 300, "negative is vanilla");
        Check(AudioLoadingMath.ConfiguredBatchSize(301) == 301, "301 is kept");
        Check(AudioLoadingMath.ConfiguredBatchSize(1200) == 1200, "the default is kept");
        Check(AudioLoadingMath.ConfiguredBatchSize(4800) == 4800, "the maximum is kept");
        Check(AudioLoadingMath.ConfiguredBatchSize(4801) == 4800, "above the maximum is clamped");
        Check(AudioLoadingMath.ConfiguredBatchSize(int.MaxValue) == 4800, "int.MaxValue is clamped");

        // Outside map loading the reader keeps its vanilla batching whatever is configured.
        Check(AudioLoadingMath.EffectiveBatchSize(1200, mapLoading: false) == 300, "no larger batches outside map loading");
        Check(AudioLoadingMath.EffectiveBatchSize(1200, mapLoading: true) == 1200, "configured size while a map loads");
        Check(AudioLoadingMath.EffectiveBatchSize(300, mapLoading: true) == 300, "vanilla sentinel while a map loads");
        Check(AudioLoadingMath.EffectiveBatchSize(9999, mapLoading: true) == 4800, "clamped while a map loads");

        // The reader yields when iteration % size == 0: a larger size means fewer yields over the same records.
        Check(CountYields(3000, AudioLoadingMath.EffectiveBatchSize(1200, true)) < CountYields(3000, AudioLoadingMath.EffectiveBatchSize(1200, false)),
            "a larger batch must yield less often than vanilla");
        Check(CountYields(3000, 300) == 10, "vanilla yields every 300 iterations");
    }

    internal static void TestBotSpawnWaitDecisions()
    {
        // Only EFT's own 500 ms constant is replaced, and only while the reduction is active.
        Check(BotSpawnPolicy.ProfileDelayMs(500, active: true) == 1, "500 ms becomes 1 ms while active");
        Check(BotSpawnPolicy.ProfileDelayMs(500, active: false) == 500, "500 ms is kept while inactive");
        Check(BotSpawnPolicy.ProfileDelayMs(499, active: true) == 499, "499 ms is not EFT's constant");
        Check(BotSpawnPolicy.ProfileDelayMs(501, active: true) == 501, "501 ms is not EFT's constant");
        Check(BotSpawnPolicy.ProfileDelayMs(0, active: true) == 0, "0 ms stays 0");
        Check(BotSpawnPolicy.ProfileDelayMs(1, active: true) == 1, "1 ms stays 1");

        // A missing developer file is remembered; everything else runs the original.
        Check(!BotSpawnPolicy.RunDebugDataLoad(DebugBotDataFile.Absent, active: true), "an absent file skips the load while active");
        Check(BotSpawnPolicy.RunDebugDataLoad(DebugBotDataFile.Absent, active: false), "an absent file still loads while inactive");
        Check(BotSpawnPolicy.RunDebugDataLoad(DebugBotDataFile.Present, active: true), "a present file loads");
        Check(BotSpawnPolicy.RunDebugDataLoad(DebugBotDataFile.Unknown, active: true), "an unprobed file loads");
        Check(BotSpawnPolicy.RunDebugDataLoad(DebugBotDataFile.Unknown, active: false), "an unprobed file loads while inactive");
    }

    private static int CountYields(int iterations, int batchSize)
    {
        int yields = 0;
        for (int i = 1; i <= iterations; i++)
        {
            if (i % batchSize == 0)
                yields++;
        }

        return yields;
    }

#if HAS_MONOMOD
    // -------------------------------------------------------------------------
    // IL manipulators
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool SampleBatchGetter(int iterations) => iterations % 300 == 0 && iterations + 300 > 7;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool SampleTwoBatchDivisors(int iterations) => iterations % 300 == 0 || (iterations + 1) % 300 == 0;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T[] SampleGenericProbe<T>() => new T[1];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SampleTwoInstantiations() => SampleGenericProbe<string>().Length + SampleGenericProbe<int>().Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task SampleDelay500() => await Task.Delay(500);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task SampleDelay100() => await Task.Delay(100);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task SampleTwoDelays()
    {
        await Task.Delay(500);
        await Task.Delay(500);
    }

    private static int SampleHookDivisor() => 1;
    private static int SampleHookDelay(int milliseconds) => milliseconds;
    private static string[] SampleHookStrings() => Array.Empty<string>();

    private static MethodInfo Hook(string name) => typeof(BotAndAudioTests).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;

    private static int Apply(MethodDefinition method, Func<ILContext, int> manipulator)
    {
        int result = 0;
        using var context = new ILContext(method);
        context.Invoke(il => result = manipulator(il));
        return result;
    }

    /// <summary>The target opcode of every catch handler's trailing leave; asserts that each handler still ends in a leave to an instruction outside it.</summary>
    private static List<string> CatchLeaves(MethodDefinition method)
    {
        var body = method.Body.Instructions;
        var shapes = new List<string>();
        foreach (ExceptionHandler handler in method.Body.ExceptionHandlers)
        {
            Check(handler.TryStart != null && handler.TryEnd != null && handler.HandlerStart != null && handler.HandlerEnd != null,
                "every exception region boundary must stay inside the method");
            if (handler.HandlerType != ExceptionHandlerType.Catch)
                continue;

            int start = body.IndexOf(handler.HandlerStart);
            int end = body.IndexOf(handler.HandlerEnd);
            Check(start >= 0 && end > start, "a catch handler must span instructions of the method");
            Instruction last = body[end - 1];
            Check(last.OpCode == OpCodes.Leave || last.OpCode == OpCodes.Leave_S, "a catch handler must end in a leave");
            Instruction target = (Instruction)last.Operand;
            int targetIndex = body.IndexOf(target);
            Check(targetIndex >= 0 && (targetIndex < start || targetIndex >= end), "the catch leave must target an instruction outside the handler");
            shapes.Add(target.OpCode.Code.ToString());
        }

        return shapes;
    }

    /// <summary>Applies a manipulator to an async MoveNext and asserts its catch-leave shapes are unchanged and the inserted hook sits inside the try region.</summary>
    private static int ApplyKeepingCatchLeave(MethodDefinition method, Func<ILContext, int> manipulator, string hookName)
    {
        List<string> before = CatchLeaves(method);
        Check(before.Count > 0, "an async state machine must have a catch handler to protect");

        int result = Apply(method, manipulator);

        Check(before.SequenceEqual(CatchLeaves(method)), "the catch block's leave and its target must be unchanged by the manipulator");
        if (result > 0)
        {
            var body = method.Body.Instructions;
            int hook = body.ToList().FindIndex(i => i.Operand is MethodReference mr && mr.Name == hookName);
            Check(hook >= 0, "the inserted hook call must be present");
            Check(method.Body.ExceptionHandlers.Any(h => h.HandlerType == ExceptionHandlerType.Catch
                    && hook >= body.IndexOf(h.TryStart) && hook < body.IndexOf(h.TryEnd)),
                "the hook call must stay inside the try region guarded by the catch");
        }

        return result;
    }

    private static int CountCalls(MethodDefinition method, string name)
    {
        int count = 0;
        foreach (Instruction ins in method.Body.Instructions)
        {
            if (ins.Operand is MethodReference mr && mr.Name == name)
                count++;
        }

        return count;
    }

    private static int CountConstants(MethodDefinition method, int value)
    {
        int count = 0;
        foreach (Instruction ins in method.Body.Instructions)
        {
            if (ins.OpCode == OpCodes.Ldc_I4 && ins.Operand is int v && v == value)
                count++;
        }

        return count;
    }

    private static T One<T>(IEnumerable<T> items, string what)
    {
        List<T> list = items.ToList();
        Check(list.Count == 1, $"expected exactly one {what}, found {list.Count}");
        return list[0];
    }

    private static MethodDefinition SampleMethod(AssemblyDefinition asm, string name)
    {
        TypeDefinition type = asm.MainModule.GetType(typeof(BotAndAudioTests).FullName)!;
        return type.Methods.Single(m => m.Name == name);
    }

    private static MethodDefinition SampleMoveNext(AssemblyDefinition asm, string name)
    {
        MethodInfo method = typeof(BotAndAudioTests).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;
        string stateMachine = method.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType.Name;
        TypeDefinition owner = asm.MainModule.GetType(typeof(BotAndAudioTests).FullName)!;
        return owner.NestedTypes.Single(t => t.Name == stateMachine).Methods.Single(m => m.Name == "MoveNext");
    }

    private static string ResolveSptPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("SPT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath;

        foreach (AssemblyMetadataAttribute attr in typeof(BotAndAudioTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "SptRoot" && !string.IsNullOrWhiteSpace(attr.Value))
                return attr.Value;
        }

        return @"C:\Games\SPT";
    }

    internal static void TestBotAudioIlManipulators()
    {
        using AssemblyDefinition self = AssemblyDefinition.ReadAssembly(typeof(BotAndAudioTests).Assembly.Location);
        MethodInfo divisor = Hook(nameof(SampleHookDivisor));
        MethodInfo delayHook = Hook(nameof(SampleHookDelay));
        MethodInfo strings = Hook(nameof(SampleHookStrings));

        // Batch divisor: only the constant that feeds `rem` is replaced; an unrelated 300 stays.
        MethodDefinition getter = SampleMethod(self, nameof(SampleBatchGetter));
        Check(CountConstants(getter, 300) == 2, "sample getter must contain a divisor and a decoy 300");
        Check(Apply(getter, il => BotAudioIlPatcher.ReplaceConstantFeedingRem(il, 300, divisor)) == 1, "one divisor replaced");
        Check(CountConstants(getter, 300) == 1 && CountCalls(getter, nameof(SampleHookDivisor)) == 1,
            "the decoy 300 must stay and the divisor must become the hook call");

        // Two divisors, or a different constant: nothing may change.
        MethodDefinition two = SampleMethod(self, nameof(SampleTwoBatchDivisors));
        Check(Apply(two, il => BotAudioIlPatcher.ReplaceConstantFeedingRem(il, 300, divisor)) == 0, "two divisors must fail closed");
        Check(CountConstants(two, 300) == 2 && CountCalls(two, nameof(SampleHookDivisor)) == 0, "a failed match must leave the method untouched");
        Check(Apply(SampleMethod(self, nameof(SampleBatchGetter)), il => BotAudioIlPatcher.ReplaceConstantFeedingRem(il, 301, divisor)) == 0,
            "a different constant must fail closed");

        // Generic calls: only the requested instantiation is replaced.
        string owner = typeof(BotAndAudioTests).FullName!;
        MethodDefinition generic = SampleMethod(self, nameof(SampleTwoInstantiations));
        Check(Apply(generic, il => BotAudioIlPatcher.ReplaceCalls(il, owner, nameof(SampleGenericProbe), 0, new[] { "System.Int32" }, strings, 2)) == 0,
            "a wrong expected count must fail closed");
        Check(Apply(generic, il => BotAudioIlPatcher.ReplaceCalls(il, owner, nameof(SampleGenericProbe), 0, new[] { "System.String" }, strings, 1)) == 1,
            "the string instantiation is replaced once");
        Check(CountCalls(generic, nameof(SampleHookStrings)) == 1 && CountCalls(generic, nameof(SampleGenericProbe)) == 1,
            "the int instantiation must remain");

        // Task.Delay(500): hook inserted once, only for the exact single call fed by 500, and the catch block's trailing
        // `leave` (the shape HarmonyX's transpiler writer corrupts) survives with its try region and target intact.
        MethodDefinition delay500 = SampleMoveNext(self, nameof(SampleDelay500));
        Check(ApplyKeepingCatchLeave(delay500, il => BotAudioIlPatcher.InsertHookBeforeDelay(il, 500, delayHook), nameof(SampleHookDelay)) == 1, "one delay hook inserted");
        Check(CountCalls(delay500, nameof(SampleHookDelay)) == 1, "the hook call must be present");
        Check(Apply(SampleMoveNext(self, nameof(SampleDelay100)), il => BotAudioIlPatcher.InsertHookBeforeDelay(il, 500, delayHook)) == 0,
            "a different delay must fail closed");
        Check(Apply(SampleMoveNext(self, nameof(SampleTwoDelays)), il => BotAudioIlPatcher.InsertHookBeforeDelay(il, 500, delayHook)) == 0,
            "two delays must fail closed");

        // The Delay reference must be a plain call: the same constant feeding a Task.Delay reached any other way is left alone.
        using (AssemblyDefinition other = AssemblyDefinition.ReadAssembly(typeof(BotAndAudioTests).Assembly.Location))
        {
            MethodDefinition indirect = SampleMoveNext(other, nameof(SampleDelay500));
            Instruction delayCall = indirect.Body.Instructions.Single(i => i.Operand is MethodReference mr && mr.Name == "Delay");
            delayCall.OpCode = OpCodes.Callvirt;
            Check(Apply(indirect, il => BotAudioIlPatcher.InsertHookBeforeDelay(il, 500, delayHook)) == 0, "a Delay reference that is not a call must fail closed");
            Check(CountCalls(indirect, nameof(SampleHookDelay)) == 0, "a failed match must not insert the hook");
        }

        string managed = Path.Combine(ResolveSptPath(), "EscapeFromTarkov_Data", "Managed", "Assembly-CSharp.dll");
        if (!File.Exists(managed))
        {
            Console.WriteLine("       [SKIP] Live Assembly-CSharp.dll manipulator verification (SPT Managed dir not found)");
            return;
        }

        using AssemblyDefinition game = AssemblyDefinition.ReadAssembly(managed);
        TypeDefinition Type(string simpleName) => One(game.MainModule.GetTypes().Where(t => t.Name == simpleName), simpleName);

        TypeDefinition marker = Type("SpawnPointMarker");
        MethodDefinition create = One(marker.Methods.Where(m => m.Name == "Create" && m.Parameters.Count == 2 && m.Parameters[1].ParameterType.FullName == "UnityEngine.GameObject"), "SpawnPointMarker.Create(params, GameObject)");
        string proxy = Type("FindObjectsProxy").FullName;
        string zone = Type("BotZone").FullName;
        Check(Apply(create, il => BotAudioIlPatcher.ReplaceCalls(il, proxy, "FindUnityObjectsOfType", 0, new[] { zone }, strings, 1)) == 1,
            "SpawnPointMarker.Create must contain exactly one BotZone discovery call");

        TypeDefinition memory = Type("InGameMemoryManagement");
        MethodDefinition collect = One(memory.Methods.Where(m => m.Name == "Collect" && m.Parameters.Count == 5), "Collect/5");
        MethodInfo floatHook = typeof(BotAndAudioTests).GetMethod(nameof(SampleHookFloat), BindingFlags.Static | BindingFlags.NonPublic)!;
        Check(Apply(collect, il => BotAudioIlPatcher.ReplaceCalls(il, memory.FullName, "GetTotalAllocatedMemoryGB", 0, null, floatHook, 2)) == 2,
            "InGameMemoryManagement.Collect must contain exactly two GetTotalAllocatedMemoryGB calls");

        // The single Settings read in Collect must only gate the aggressive second pass, or clearing AggressiveGC on the
        // copy it gets would change more than that.
        Instruction settingsRead = One(
            collect.Body.Instructions.Where(i => i.Operand is MethodReference mr && mr.DeclaringType.FullName == memory.FullName && mr.Name == "get_Settings"),
            "InGameMemoryManagement.Settings read in Collect");
        Check(settingsRead.Next.OpCode == OpCodes.Ldfld && settingsRead.Next.Operand is FieldReference { Name: "AggressiveGC" }
                && (settingsRead.Next.Next.OpCode == OpCodes.Brfalse || settingsRead.Next.Next.OpCode == OpCodes.Brfalse_S),
            "the Settings read in InGameMemoryManagement.Collect must feed only the AggressiveGC branch");
        Check(collect.Body.Instructions.Count(i => i.Operand is MethodReference mr && mr.DeclaringType.FullName == "System.GC" && mr.Name == "Collect") == 2,
            "InGameMemoryManagement.Collect must contain the plain and the aggressive GC.Collect");
        MethodInfo settingsHook = typeof(BotAndAudioTests).GetMethod(nameof(SampleHookSettings), BindingFlags.Static | BindingFlags.NonPublic)!;
        Check(Apply(collect, il => BotAudioIlPatcher.ReplaceCalls(il, memory.FullName, "get_Settings", 0, null, settingsHook, 1)) == 1,
            "InGameMemoryManagement.Collect must read InGameMemoryManagement.Settings exactly once");

        MethodDefinition collectAsync = One(
            One(memory.NestedTypes.Where(t => t.Name == "CG_CollectAsync"), "CollectAsync state machine")
                .Methods.Where(m => m.Name == "MoveNext"),
            "CollectAsync MoveNext");
        Check(Apply(collectAsync, il => BotAudioIlPatcher.ReplaceCalls(il, memory.FullName, "GetTotalAllocatedMemoryGB", 0, null, floatHook, 2)) == 2,
            "InGameMemoryManagement.CollectAsync MoveNext must contain exactly two GetTotalAllocatedMemoryGB calls");

        TypeDefinition easyBundle = Type("EasyBundle");
        MethodDefinition loadingCoroutine = One(
            One(easyBundle.NestedTypes.Where(t => t.Name == "CG_LoadingCoroutine"), "EasyBundle.LoadingCoroutine state machine")
                .Methods.Where(m => m.Name == "MoveNext"),
            "EasyBundle.LoadingCoroutine MoveNext");
        MethodInfo yieldHook = typeof(BotAndAudioTests).GetMethod(nameof(SampleHookYield), BindingFlags.Static | BindingFlags.NonPublic)!;
        Check(Apply(loadingCoroutine, il => BotAudioIlPatcher.ReplaceSingleCallAfterAnchor(
                il,
                "UnityEngine.AssetBundleRequest",
                "get_allAssets",
                "Diz.Jobs.JobScheduler",
                "Yield",
                2,
                2,
                yieldHook)) == 1,
            "EasyBundle.LoadingCoroutine MoveNext must contain exactly 2 Yield(2) calls before and 1 after get_allAssets");

        MethodDefinition reader = One(Type("AudioBakeDataReader").Methods.Where(m => m.Name == "get_HasReachedMaxIterationsPerFrame"), "getter");
        Check(Apply(reader, il => BotAudioIlPatcher.ReplaceConstantFeedingRem(il, 300, divisor)) == 1,
            "AudioBakeDataReader.HasReachedMaxIterationsPerFrame must contain exactly one modulo-300 divisor");

        TypeDefinition profileClient = Type("BotProfileClient");
        MethodDefinition loadBots = One(One(profileClient.NestedTypes.Where(t => t.Name == "CG_LoadBots"), "LoadBots state machine: " + string.Join(", ", profileClient.NestedTypes.Select(t => t.Name)))
            .Methods.Where(m => m.Name == "MoveNext"), "LoadBots MoveNext");
        Check(ApplyKeepingCatchLeave(loadBots, il => BotAudioIlPatcher.InsertHookBeforeDelay(il, 500, delayHook), delayHook.Name) == 1,
            "BotProfileClient.LoadBots must contain exactly one unlabelled Task.Delay(500)");
        Console.WriteLine("       Verified IL manipulators against synthetic samples + live Assembly-CSharp.dll");
    }

    private static float SampleHookFloat() => 0f;

    private static object? SampleHookSettings() => null;

    private static object? SampleHookYield(int priority, object yield) => null;
#endif
}
