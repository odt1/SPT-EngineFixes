using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using EngineFixes.Systems;
#if HAS_MONOMOD
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Cecil = Mono.Cecil;
#endif

/// <summary>
/// Offline tests for the loading pacing policy (priority and frame limit leases) and the bounded scene scheduler.
/// </summary>
internal static class LoadingTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception("ASSERT FAILED: " + message);
    }

    private static void SpinUntilTrue(Func<bool> condition, string message)
    {
        Check(SpinWait.SpinUntil(condition, 5000), message);
    }

    // -------------------------------------------------------------------------
    // Frame cap and priority policy
    // -------------------------------------------------------------------------

    internal static void TestFrameLimitSentinels()
    {
        Check(FrameCapPolicy.ResolveLimit(0) == 0, "0 is the vanilla sentinel");
        Check(FrameCapPolicy.ResolveLimit(-1) == 0, "negative is vanilla");
        Check(FrameCapPolicy.ResolveLimit(1) == 60, "1 is raised to 60");
        Check(FrameCapPolicy.ResolveLimit(59) == 60, "59 is raised to 60");
        Check(FrameCapPolicy.ResolveLimit(60) == 60, "60 stays 60");
        Check(FrameCapPolicy.ResolveLimit(240) == 240, "240 stays 240");
        Check(FrameCapPolicy.ResolveLimit(360) == 360, "360 stays 360");
        Check(FrameCapPolicy.ResolveLimit(361) == 360, "361 is clamped to 360");

        Check(!FrameCapPolicy.WantsFrameCap(0, 240), "no map scope: no frame cap");
        Check(!FrameCapPolicy.WantsFrameCap(1, 0), "vanilla limit: no frame cap");
        Check(FrameCapPolicy.WantsFrameCap(2, 60), "open map scope with a limit: frame cap");

        Check(!FrameCapPolicy.WantsPriority(0, 0, true), "no scopes: no priority");
        Check(FrameCapPolicy.WantsPriority(1, 0, false), "a map scope always holds priority");
        Check(!FrameCapPolicy.WantsPriority(0, 1, false), "a loot scope alone does not hold priority in map-only modes");
        Check(FrameCapPolicy.WantsPriority(0, 1, true), "a loot scope keeps priority after the map scope closed in map-and-loot modes");
    }

    internal static void TestLeaseRestoresOnlyUnchangedValue()
    {
        // Applied value untouched: the prior value comes back.
        int setting = 144;
        var lease = new IntLease();
        Apply(ref lease, ref setting, wanted: true, desired: 240);
        Check(setting == 240 && lease.Active && lease.Prior == 144, "lease applies and remembers the prior value");
        Apply(ref lease, ref setting, wanted: false, desired: 240);
        Check(setting == 144 && !lease.Active, "unchanged applied value is restored");

        // The player (or another mod) changed the setting while it was overridden: leave it alone.
        setting = 144;
        lease = new IntLease();
        Apply(ref lease, ref setting, wanted: true, desired: 240);
        setting = 90;
        LeaseStep step = lease.Step(false, 240, setting);
        Check(step == LeaseStep.Preserved && setting == 90 && !lease.Active, "external change is preserved, never overwritten");

        // A change that happens to equal the applied value is indistinguishable and restored.
        setting = 100;
        lease = new IntLease();
        Apply(ref lease, ref setting, wanted: true, desired: 240);
        Check(lease.Step(false, 240, 240) == LeaseStep.Restore && lease.Prior == 100, "restore decision uses prior captured at apply time");

        // Nothing to undo when the lease never started.
        lease = new IntLease();
        Check(lease.Step(false, 240, 77) == LeaseStep.None && !lease.Active, "inactive unwanted lease is a no-op");
    }

    internal static void TestLeaseIsLevelTriggered()
    {
        int setting = 60;
        var lease = new IntLease();

        // Already at the desired value: the lease starts without writing and still restores to the same value.
        Check(lease.Step(true, 60, setting) == LeaseStep.None && lease.Active && lease.Prior == 60, "no redundant write when the value is already applied");
        Check(lease.Step(true, 60, setting) == LeaseStep.None, "repeated wanted passes do not write again");

        // Retarget while overridden (limit changed live) rewrites our own value.
        lease = new IntLease();
        setting = 144;
        Apply(ref lease, ref setting, wanted: true, desired: 240);
        Apply(ref lease, ref setting, wanted: true, desired: 120);
        Check(setting == 120 && lease.Prior == 144, "live retarget changes the applied value and keeps the original prior");
        Apply(ref lease, ref setting, wanted: false, desired: 120);
        Check(setting == 144, "release after retarget restores the original prior");

        // Retarget never fights a foreign write.
        lease = new IntLease();
        setting = 144;
        Apply(ref lease, ref setting, wanted: true, desired: 240);
        setting = 75;
        Check(lease.Step(true, 120, setting) == LeaseStep.None && setting == 75, "foreign value is not retargeted");
        Check(lease.Step(false, 120, setting) == LeaseStep.Preserved, "foreign value is preserved on release");

        // Switching off mid-load restores immediately, switching back on re-captures the then-current value.
        lease = new IntLease();
        setting = 144;
        Apply(ref lease, ref setting, wanted: true, desired: 240);
        Apply(ref lease, ref setting, wanted: false, desired: 240);
        Check(setting == 144, "feature switched off mid-load restores vanilla at once");
        setting = 165;
        Apply(ref lease, ref setting, wanted: true, desired: 240);
        Check(setting == 240 && lease.Prior == 165, "feature switched back on re-applies against the current value");
    }

    private static void Apply(ref IntLease lease, ref int setting, bool wanted, int desired)
    {
        switch (lease.Step(wanted, desired, setting))
        {
            case LeaseStep.Write:
                setting = lease.Applied;
                break;
            case LeaseStep.Restore:
                setting = lease.Prior;
                break;
        }
    }

    // -------------------------------------------------------------------------
    // Scene scheduling
    // -------------------------------------------------------------------------

    internal static void TestSceneModeResolution()
    {
        Check(SceneSchedulePolicy.ClampWindow(0) == 1 && SceneSchedulePolicy.ClampWindow(2) == 2 && SceneSchedulePolicy.ClampWindow(9) == 4,
            "window is clamped to 1-4");

        Check(SceneSchedulePolicy.ResolveMode(false, 2, true, true) == SceneScheduleMode.Vanilla, "outside a map scope nothing changes");
        Check(SceneSchedulePolicy.ResolveMode(true, 2, false, true) == SceneScheduleMode.Bounded, "window > 0 selects bounded scheduling");
        Check(SceneSchedulePolicy.ResolveMode(true, 2, true, true) == SceneScheduleMode.Bounded, "bounded wins over parallel mode");
        Check(SceneSchedulePolicy.ResolveMode(true, 2, true, false) == SceneScheduleMode.Vanilla,
            "a preset that holds scenes at the gate is never rescheduled, and parallel mode stays off while bounded is configured");
        Check(SceneSchedulePolicy.ResolveMode(true, 0, true, true) == SceneScheduleMode.Parallel, "parallel mode only applies when the window is 0");
        Check(SceneSchedulePolicy.ResolveMode(true, 0, false, true) == SceneScheduleMode.Vanilla, "window 0 and parallel off is vanilla");
        Check(SceneSchedulePolicy.CanReplace(true, true) && !SceneSchedulePolicy.CanReplace(false, true) && !SceneSchedulePolicy.CanReplace(true, false),
            "replacement needs the feature on and activation permitted");
    }

    internal static void TestBoundedScheduleOrderWindowAndFirstScene()
    {
        const int sceneCount = 8;
        var harness = new SceneHarness(sceneCount, window: 3);
        harness.Start();

        SpinUntilTrue(() => harness.LaunchedCount == 3, "window of 3 scenes launches first");
        Check(harness.Launched.SequenceEqual(new[] { 1, 2, 3 }), "launches start at index 1 in order, never index 0");

        // Several finish in one frame: all completions are processed before replenishing, in submission order.
        harness.Complete(1);
        harness.Complete(2);
        harness.Complete(3);
        SpinUntilTrue(() => harness.LaunchedCount == 6, "window refilled after completions");
        Check(harness.Launched.SequenceEqual(new[] { 1, 2, 3, 4, 5, 6 }), "refill keeps ascending order");

        harness.Complete(4);
        SpinUntilTrue(() => harness.LaunchedCount == 7, "one slot opened, one scene launched");
        harness.Complete(5);
        harness.Complete(6);
        harness.Complete(7);
        harness.Finish();

        Check(harness.Stats.Outcome == "completed", "outcome completed, got " + harness.Stats.Outcome);
        Check(harness.Stats.Submitted == 7 && harness.Stats.Completed == 7 && harness.Stats.Requested == 7, "all additional scenes submitted and completed");
        Check(harness.Stats.Peak <= 3 && harness.Stats.Peak >= 1, "in-flight peak never exceeds the window, got " + harness.Stats.Peak);
        Check(harness.MaxInFlight <= 3, "launch callbacks never saw more than the window in flight, got " + harness.MaxInFlight);
        Check(!harness.Launched.Contains(0), "scene 0 is never launched by the scheduler");
        Check(harness.ProgressReports == 7, "one progress report per completed scene, got " + harness.ProgressReports);
    }

    internal static void TestBoundedScheduleSingleSceneAndWindowClamp()
    {
        var single = new SceneHarness(1, window: 2);
        single.Start();
        single.Finish();
        Check(single.LaunchedCount == 0 && single.Stats.Outcome == "completed" && single.Stats.Requested == 0, "a lone first scene launches nothing");

        var wide = new SceneHarness(10, window: 99);
        wide.Start();
        SpinUntilTrue(() => wide.LaunchedCount == 4, "window above 4 is clamped to 4");
        Check(!SpinWait.SpinUntil(() => wide.LaunchedCount > 4, 100), "no fifth scene while four are in flight");
        for (int i = 1; i <= 9; i++)
        {
            int index = i;
            SpinUntilTrue(() => wide.Launched.Contains(index), "scene " + index + " launched");
            wide.Complete(index);
        }

        wide.Finish();
        Check(wide.MaxInFlight <= 4 && wide.Stats.Window == 4, "clamped window honored");
    }

    internal static void TestBoundedScheduleCancelDrainsInFlight()
    {
        var cts = new CancellationTokenSource();
        var harness = new SceneHarness(6, window: 2, token: cts.Token);
        harness.Start();
        SpinUntilTrue(() => harness.LaunchedCount == 2, "two scenes in flight");

        cts.Cancel();
        harness.Complete(1);
        Check(!SpinWait.SpinUntil(() => harness.LaunchedCount > 2, 150), "no scene is admitted after cancellation");
        Check(!harness.Run.IsCompleted, "the task waits for the in-flight scene that cannot be canceled");

        harness.Complete(2);
        harness.Finish();
        Check(harness.Stats.Outcome == "canceled", "canceled outcome, got " + harness.Stats.Outcome);
        Check(harness.Stats.Submitted == 2 && harness.Stats.Completed == 2, "both in-flight scenes were drained");

        // Canceled before the first admission: nothing launches at all.
        var early = new CancellationTokenSource();
        early.Cancel();
        var none = new SceneHarness(5, window: 2, token: early.Token);
        none.Start();
        none.Finish();
        Check(none.LaunchedCount == 0 && none.Stats.Outcome == "canceled", "pre-canceled preset launches nothing");
    }

    internal static void TestBoundedScheduleScopeEndFinishesVanillaWay()
    {
        // The owning loading scope ends mid-preset: drain what is loading, then load every remaining scene one at a time,
        // in order. The preset must still complete (vanilla never aborts because a mod's scope ended).
        bool[] scopeOpen = { true };
        var ended = new SceneHarness(6, window: 2, active: () => Volatile.Read(ref scopeOpen[0]));
        ended.Start();
        SpinUntilTrue(() => ended.LaunchedCount == 2, "two scenes in flight");
        Volatile.Write(ref scopeOpen[0], false);
        ended.Complete(1);
        Check(!SpinWait.SpinUntil(() => ended.LaunchedCount > 2, 150), "pending scene drains before sequential loading begins");
        ended.Complete(2);
        for (int index = 3; index <= 5; index++)
        {
            int expected = index;
            SpinUntilTrue(() => ended.LaunchedCount == expected, "scene " + expected + " launched");
            Check(!SpinWait.SpinUntil(() => ended.LaunchedCount > expected, 100), "one scene at a time after the scope ended");
            ended.Complete(expected);
        }

        ended.Finish();
        Check(ended.Launched.SequenceEqual(new[] { 1, 2, 3, 4, 5 }), "every remaining scene loaded in order");
        Check(ended.Stats.Submitted == 5 && ended.Stats.Completed == 5, "all scenes submitted and completed");
        Check(ended.Stats.Outcome == "scope-ended-sequential", "outcome, got " + ended.Stats.Outcome);

        // A scope that was already over when the loop starts is plain sequential loading.
        var late = new SceneHarness(4, window: 3, active: () => false);
        late.Start();
        for (int index = 1; index <= 3; index++)
        {
            int expected = index;
            SpinUntilTrue(() => late.LaunchedCount == expected, "scene " + expected + " launched");
            Check(!SpinWait.SpinUntil(() => late.LaunchedCount > expected, 100), "window 1 when the scope is already over");
            late.Complete(expected);
        }

        late.Finish();
        Check(late.MaxInFlight == 1, "never more than one scene in flight after scope end");

        // Token cancellation still stops submission after the scope ended.
        var cts = new CancellationTokenSource();
        var stopped = new SceneHarness(6, window: 2, token: cts.Token, active: () => false);
        stopped.Start();
        SpinUntilTrue(() => stopped.LaunchedCount == 1, "first sequential scene launched");
        cts.Cancel();
        stopped.Complete(1);
        stopped.Finish();
        Check(stopped.LaunchedCount == 1 && stopped.Stats.Outcome == "canceled", "cancellation ends sequential loading, got " + stopped.Stats.Outcome);
    }

    internal static void TestBoundedScheduleScopeEndAndFaults()
    {
        // Scope-end handling lives in TestBoundedScheduleScopeEndFinishesVanillaWay.
        // A launch fault drains what is already loading and then rethrows.
        var faulting = new SceneHarness(6, window: 2, failLaunchOf: 2);
        faulting.Start();
        SpinUntilTrue(() => faulting.LaunchedCount == 1, "scene 1 launched before the fault");
        Check(!faulting.Run.IsCompleted, "the fault waits for scene 1 to finish loading");
        faulting.Complete(1);
        Exception? launchError = faulting.FinishExpectingFault();
        Check(launchError is InvalidOperationException && launchError.Message == "boom", "launch fault is rethrown unchanged");
        Check(faulting.Stats.Outcome == "faulted" && faulting.Stats.Completed == 1, "faulted outcome with the in-flight scene drained");

        // A faulted scene task is reported after the rest drained.
        var failedScene = new SceneHarness(4, window: 2);
        failedScene.Start();
        SpinUntilTrue(() => failedScene.LaunchedCount == 2, "two scenes in flight");
        failedScene.Fail(1, new IOException("scene failed"));
        failedScene.Complete(2);
        Exception? sceneError = failedScene.FinishExpectingFault();
        Check(sceneError is IOException, "scene fault is rethrown, got " + sceneError?.GetType().Name);
        Check(failedScene.LaunchedCount == 2, "no scene is admitted after a fault");
    }

    private sealed class SceneHarness
    {
        private readonly object _gate = new();
        private readonly Dictionary<int, TaskCompletionSource<bool>> _scenes = new();
        private readonly List<int> _launched = new();
        private readonly int _failLaunchOf;
        private int _inFlight;
        private int _maxInFlight;
        private int _progress;
        private readonly int _count;
        private readonly int _window;
        private readonly CancellationToken _token;
        private readonly Func<bool> _active;

        public SceneHarness(int count, int window, CancellationToken token = default, Func<bool>? active = null, int failLaunchOf = -1)
        {
            _count = count;
            _window = window;
            _token = token;
            _active = active ?? (() => true);
            _failLaunchOf = failLaunchOf;
        }

        public SceneScheduleStats Stats { get; } = new();

        public Task Run { get; private set; } = Task.CompletedTask;

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public int ProgressReports => Volatile.Read(ref _progress);

        public int LaunchedCount
        {
            get
            {
                lock (_gate)
                    return _launched.Count;
            }
        }

        public IReadOnlyList<int> Launched
        {
            get
            {
                lock (_gate)
                    return _launched.ToArray();
            }
        }

        public void Start()
        {
            Run = Task.Run(() => SceneSchedulePolicy.RunAsync(
                _count, _window, _token, _active, Launch, new Progress(this), Stats));
        }

        public void Complete(int index) => Scene(index).TrySetResult(true);

        public void Fail(int index, Exception error) => Scene(index).TrySetException(error);

        public void Finish() => Check(Run.Wait(5000), "scheduler task completes");

        public Exception? FinishExpectingFault()
        {
            try
            {
                Check(Run.Wait(5000), "scheduler task completes");
                return null;
            }
            catch (AggregateException error)
            {
                return error.InnerException;
            }
        }

        private TaskCompletionSource<bool> Scene(int index)
        {
            SpinUntilTrue(() => { lock (_gate) return _scenes.ContainsKey(index); }, "scene " + index + " was launched");
            lock (_gate)
                return _scenes[index];
        }

        private Task? Launch(int index)
        {
            if (index == _failLaunchOf)
                throw new InvalidOperationException("boom");

            var scene = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _launched.Add(index);
                _scenes[index] = scene;
                int inFlight = _scenes.Values.Count(s => !s.Task.IsCompleted);
                _inFlight = inFlight;
                if (inFlight > _maxInFlight)
                    _maxInFlight = inFlight;
            }

            return scene.Task;
        }

        private sealed class Progress : IProgress<float>
        {
            private readonly SceneHarness _owner;

            public Progress(SceneHarness owner) => _owner = owner;

            public void Report(float value)
            {
                if (value == 0.5f)
                    Interlocked.Increment(ref _owner._progress);
            }
        }
    }

#if HAS_MONOMOD
    // -------------------------------------------------------------------------
    // Scene probe IL rewrite
    // -------------------------------------------------------------------------

    private sealed class ProbeTarget
    {
        public int Load(string bundle, bool logErrors) => bundle.Length + (logErrors ? 1 : 0);
    }

    private static int ProbeReplacement(ProbeTarget manager, string bundle, bool logErrors, string scene)
        => manager.Load(bundle, logErrors) + scene.Length;

    private static int ProbeReplacementWrongField(ProbeTarget manager, string bundle, bool logErrors, int scene) => scene;

    private static async Task<int> ProbeSingleCall(ProbeTarget manager, string bundle, string sceneName)
    {
        try
        {
            await Task.Yield();
            int result = manager.Load(bundle, true);
            return result + sceneName.Length;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static async Task<int> ProbeTwoCalls(ProbeTarget manager, string bundle, string sceneName)
    {
        await Task.Yield();
        return manager.Load(bundle, true) + manager.Load(sceneName, false);
    }

    internal static void TestSceneProbeIlRewrite()
    {
        string selfDll = typeof(LoadingTests).Assembly.Location;
        Check(File.Exists(selfDll), "test assembly path missing");
        MethodInfo target = typeof(ProbeTarget).GetMethod(nameof(ProbeTarget.Load))!;
        MethodInfo replacement = typeof(LoadingTests).GetMethod(nameof(ProbeReplacement), BindingFlags.Static | BindingFlags.NonPublic)!;
        MethodInfo wrongType = typeof(LoadingTests).GetMethod(nameof(ProbeReplacementWrongField), BindingFlags.Static | BindingFlags.NonPublic)!;

        using Cecil.AssemblyDefinition asm = Cecil.AssemblyDefinition.ReadAssembly(selfDll);
        Cecil.MethodDefinition single = MoveNextOf(asm, nameof(ProbeSingleCall));
        int before = single.Body.Instructions.Count;
        object?[][] shapeBefore = HandlerShape(single);

        FieldInfo sceneField = MachineOf(nameof(ProbeSingleCall)).GetField("sceneName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        FieldInfo otherField = MachineOf(nameof(ProbeSingleCall)).GetField("<>1__state", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        Check(sceneField != null && otherField != null, "state machine fields resolved");

        // A replacement whose last parameter does not match the field type changes nothing.
        Check(Rewrite(single, target, wrongType, sceneField!) == 0 && single.Body.Instructions.Count == before, "mismatched extra parameter type must not rewrite");
        Check(Rewrite(single, target, replacement, otherField!) == 0 && single.Body.Instructions.Count == before, "field of the wrong type must not rewrite");

        // Two matching call sites are ambiguous: fail closed.
        Cecil.MethodDefinition two = MoveNextOf(asm, nameof(ProbeTwoCalls));
        int twoBefore = two.Body.Instructions.Count;
        FieldInfo twoField = MachineOf(nameof(ProbeTwoCalls)).GetField("sceneName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        Check(Rewrite(two, target, replacement, twoField) == 0 && two.Body.Instructions.Count == twoBefore, "ambiguous call sites must not rewrite");

        // Runtime shape: HarmonyX hands the manipulator a DynamicMethodDefinition copy hosted in a synthetic DMD<...>
        // type without the state machine's fields. Strip the field from the Cecil host type so the rewrite below
        // proves it never depends on il.Method.DeclaringType.
        Cecil.TypeDefinition host = single.DeclaringType;
        host.Fields.Remove(host.Fields.Single(f => f.Name == "sceneName"));

        Check(Rewrite(single, target, replacement, sceneField!) == 1, "exactly one call site is rewritten");
        Check(single.Body.Instructions.Count == before + 2, "two instructions (ldarg.0, ldfld) are inserted");

        Instruction? call = single.Body.Instructions.SingleOrDefault(i => i.Operand is Cecil.MethodReference mr && mr.Name == nameof(ProbeReplacement));
        Check(call != null && call.OpCode == OpCodes.Call, "the original call is replaced by a static call");
        Check(single.Body.Instructions.All(i => !(i.Operand is Cecil.MethodReference mr) || mr.Name != nameof(ProbeTarget.Load)),
            "no call to the original method remains");
        Instruction ldfld = call!.Previous!;
        Check(ldfld.OpCode == OpCodes.Ldfld && ldfld.Operand is Cecil.FieldReference field && field.Name == "sceneName", "the scene name field is loaded right before the call");
        Check(ldfld.Previous!.OpCode == OpCodes.Ldarg_0, "the state machine is loaded first");

        // Exception handler boundaries and the catch exits (leave targets) are exactly what they were.
        object?[][] after = HandlerShape(single);
        Check(after.Length == shapeBefore.Length && after.Length >= 1, "exception handlers preserved");
        for (int i = 0; i < after.Length; i++)
            Check(after[i].SequenceEqual(shapeBefore[i], ReferenceEqualityComparer.Instance), "handler " + i + " boundaries and catch exit unchanged");
    }

    private static object?[][] HandlerShape(Cecil.MethodDefinition method)
    {
        return method.Body.ExceptionHandlers.Select(h =>
        {
            Instruction? last = h.HandlerEnd?.Previous;
            bool leaves = last != null && (last.OpCode == OpCodes.Leave || last.OpCode == OpCodes.Leave_S);
            return new object?[] { h.TryStart, h.TryEnd, h.HandlerStart, h.HandlerEnd, last, leaves ? last!.Operand : null };
        }).ToArray();
    }

    private static int Rewrite(Cecil.MethodDefinition method, MethodInfo target, MethodInfo replacement, FieldInfo field)
    {
        int replaced = 0;
        using var context = new ILContext(method);
        context.Invoke(il => replaced = SceneProbeIlPatcher.ReplaceCallAppendingThisField(il, target, replacement, field));
        return replaced;
    }

    private static Type MachineOf(string asyncMethodName)
    {
        MethodInfo method = typeof(LoadingTests).GetMethod(asyncMethodName, BindingFlags.Static | BindingFlags.NonPublic)!;
        return method.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType;
    }

    private static Cecil.MethodDefinition MoveNextOf(Cecil.AssemblyDefinition asm, string asyncMethodName)
    {
        MethodInfo method = typeof(LoadingTests).GetMethod(asyncMethodName, BindingFlags.Static | BindingFlags.NonPublic)!;
        Type machine = method.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType;
        Cecil.TypeDefinition owner = asm.MainModule.GetType(typeof(LoadingTests).FullName);
        Cecil.TypeDefinition machineDef = owner.NestedTypes.Single(t => t.Name == machine.Name);
        return machineDef.Methods.Single(m => m.Name == "MoveNext");
    }
#endif
}
