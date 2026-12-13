using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using EngineFixes.Core;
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

        Check(FrameCapPolicy.WantsFrameCap(0, bootFrameCapActive: true, 240), "cold boot frame cap wants frame cap when limit > 0");
        Check(!FrameCapPolicy.WantsFrameCap(0, bootFrameCapActive: true, 0), "cold boot frame cap respects 0 vanilla sentinel");
        Check(FrameCapPolicy.WantsPriority(0, 0, includeLoot: false, bootPriorityActive: true), "cold boot priority holds priority even without map/loot scopes");
    }

    internal static void TestBootLoadingStateAndColdBootPolicy()
    {
        // Normal client cold boot: priority on immediately -> frame cap on at TarkovApplication.Awake ->
        // frame cap disarms cleanly when GraphicsSettingsController.ChangeFramerate runs -> priority ends at OnApplicationLoaded.
        var state = new BootLoadingState();
        Check(!state.AnyActive && !state.Ended, "default state is inactive");

        state.Start(nowTicks: 1000, timeoutTicks: 500);
        Check(state.PriorityActive && !state.FrameCapActive && !state.Ended && state.AnyActive, "Start enables priority only before TarkovApplication.Awake");

        Check(state.OnApplicationAwake(isHeadless: false), "client TarkovApplication.Awake arms boot frame cap");
        Check(state.PriorityActive && state.FrameCapActive, "both priority and frame cap active during cold boot");
        Check(!state.OnApplicationAwake(isHeadless: false), "duplicate Awake is a no-op");

        Check(state.OnGameAppliedFramerate(), "GraphicsSettingsController.ChangeFramerate disarms boot frame cap");
        Check(state.PriorityActive && !state.FrameCapActive && !state.Ended, "priority stays active until OnApplicationLoaded");
        Check(!state.OnGameAppliedFramerate(), "second ChangeFramerate is a no-op");

        Check(state.End(), "OnApplicationLoaded ends cold-boot window");
        Check(!state.AnyActive && state.Ended, "ended boot state clears both flags");
        Check(!state.End(), "second End is a no-op");
        Check(!state.OnApplicationAwake(isHeadless: false), "Awake after End does not re-arm");

        // FIKA Headless: priority activates, frame cap NEVER activates.
        var headless = new BootLoadingState();
        headless.Start(nowTicks: 2000, timeoutTicks: 500);
        Check(!headless.OnApplicationAwake(isHeadless: true), "headless never arms boot frame cap");
        Check(headless.PriorityActive && !headless.FrameCapActive, "headless keeps priority active and frame cap off");
        Check(headless.End() && !headless.AnyActive && headless.Ended, "headless ends cleanly at OnApplicationLoaded");

        // Safety timeout ends both priority and frame cap deterministically.
        var timedOut = new BootLoadingState();
        timedOut.Start(nowTicks: 10_000, timeoutTicks: 1_000);
        timedOut.OnApplicationAwake(isHeadless: false);
        Check(!timedOut.Tick(10_999), "not timed out before deadline");
        Check(timedOut.Tick(11_000), "times out at deadline");
        Check(!timedOut.AnyActive && timedOut.Ended, "timeout clears priority and frame cap");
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
        Check(SceneSchedulePolicy.ResolveMode(true, 0, true, false) == SceneScheduleMode.Vanilla,
            "parallel mode forces activation, so a preset that holds scenes at the gate stays vanilla");
        Check(SceneSchedulePolicy.ResolveMode(true, 0, false, false) == SceneScheduleMode.Vanilla && SceneSchedulePolicy.ResolveMode(true, 3, false, false) == SceneScheduleMode.Vanilla,
            "no mode ever applies to a preset without scene activation");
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

    // -------------------------------------------------------------------------
    // Lease release, committed parallel presets, loading scope state machine
    // -------------------------------------------------------------------------

    internal static void TestLeaseReleaseWritesOnlyWhenThereIsSomethingToRestore()
    {
        // The setting already held the desired value: starting and releasing the lease never touches it.
        var lease = new IntLease();
        Check(lease.Step(true, 240, 240) == LeaseStep.None, "no write when the value is already applied");
        Check(lease.Step(false, 240, 240) == LeaseStep.None && !lease.Active, "release has nothing to restore when prior equals applied");

        // Same start, but somebody changed the value meanwhile: it still belongs to them.
        lease = new IntLease();
        lease.Step(true, 240, 240);
        Check(lease.Step(false, 240, 90) == LeaseStep.Preserved, "an external change is preserved even when prior equals applied");
    }

    private sealed class FakePreset
    {
        public readonly List<FakePreset> Children = new();
        public bool Done;
    }

    private static ParallelCommitTracker<FakePreset> NewTracker()
        => new((parent, child) => parent.Children.Contains(child), preset => preset.Done);

    internal static void TestParallelCommitTrackerCoversChildrenOnly()
    {
        ParallelCommitTracker<FakePreset> tracker = NewTracker();
        var root = new FakePreset();
        var child = new FakePreset();
        var grandChild = new FakePreset();
        var stranger = new FakePreset();

        Check(!tracker.TryClaim(root) && !tracker.HasActive(), "a preset nobody committed is never claimed");
        tracker.Commit(root);
        Check(tracker.HasActive() && tracker.TryClaim(root), "a committed preset is claimed and active");

        // A child preset is created after the parent committed and added to the parent's list once it was created.
        Check(!tracker.TryClaim(child), "an unrelated preset is not claimed before it is registered as a child");
        root.Children.Add(child);
        Check(tracker.TryClaim(child), "a child preset of a committed preset inherits the commitment");
        child.Children.Add(grandChild);
        Check(tracker.TryClaim(grandChild), "grandchildren are recognized through the committed child");
        Check(!tracker.TryClaim(stranger), "a preset outside the chain (another caller's parallel preset) stays untouched");

        // A preset adopted inside its own Execute is committed before the finalizer commits it again: registering twice is harmless.
        var adopted = new FakePreset();
        tracker.Commit(adopted);
        tracker.Commit(adopted);
        int tracked = tracker.Count;
        Check(tracker.TryClaim(adopted) && tracker.Count == tracked, "committing the same preset twice tracks it once");
        var adoptedChild = new FakePreset();
        adopted.Children.Add(adoptedChild);
        Check(tracker.TryClaim(adoptedChild), "children of an adopted preset are claimed");
        adopted.Done = true;
        adoptedChild.Done = true;

        // Finished presets are forgotten.
        grandChild.Done = true;
        child.Done = true;
        root.Done = true;
        Check(!tracker.HasActive() && !tracker.TryClaim(root) && tracker.Count == 0, "finished presets are pruned");

        // Draining hands every live tracked preset back (plugin shutdown clears their flags) and forgets them.
        var open = new FakePreset();
        tracker.Commit(open);
        FakePreset[] drained = tracker.Drain();
        Check(drained.Length == 1 && ReferenceEquals(drained[0], open) && tracker.Count == 0 && !tracker.TryClaim(open), "drain empties the tracker");

        // Weak references do not root completed or abandoned presets across raids.
        static WeakReference CommitTransient(ParallelCommitTracker<FakePreset> t)
        {
            var transient = new FakePreset();
            t.Commit(transient);
            return new WeakReference(transient);
        }

        WeakReference weakRef = CommitTransient(tracker);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check(!weakRef.IsAlive && !tracker.HasActive() && tracker.Count == 0, "tracker must not strongly root completed presets");
    }

    private sealed class ScopeFixture
    {
        private readonly int _mainThread = Environment.CurrentManagedThreadId;
        public long Now;
        public int Changes;

        public ScopeFixture(long timeoutTicks = 100)
        {
            Core = new LoadingScopeCore(
                () => Environment.CurrentManagedThreadId == _mainThread, () => Volatile.Read(ref Now), timeoutTicks);
            Core.Start();
            Core.Changed = () => Changes++;
        }

        public LoadingScopeCore Core { get; }

        public void OnWorker(Action action)
        {
            var thread = new Thread(() => action());
            thread.Start();
            Check(thread.Join(5000), "worker thread finished");
        }
    }

    internal static void TestLoadingScopeLifecycleAndTimeout()
    {
        var f = new ScopeFixture(timeoutTicks: 100);
        LoadingScopeCore scope = f.Core;

        LoadingAttempt? attempt = scope.Begin();
        Check(attempt != null && scope.IsLoading && !scope.IsMapLoading && f.Changes == 1, "an attempt opens and notifies");
        Check(scope.Begin() == null, "an outer matching call still owns the root");

        LoadingLease? map = scope.EnterMap();
        LoadingLease? loot = scope.EnterLoot();
        Check(map != null && loot != null && scope.IsMapLoading && scope.MapLeaseCount == 1 && scope.LootLeaseCount == 1, "scopes open inside the attempt");

        f.Now = 10_000;
        scope.Tick();
        Check(scope.IsLoading, "an attempt never times out while a map scope is open");

        scope.Leave(map);
        scope.Leave(map);
        Check(!scope.IsMapLoading && scope.IsLoading && scope.MapLeaseCount == 0 && scope.LootLeaseCount == 1, "closing a scope twice closes it once");

        // The timeout clock restarted when the last map scope closed.
        f.Now = 10_099;
        scope.Tick();
        Check(scope.IsLoading, "not yet timed out");
        f.Now = 10_100;
        scope.Tick();
        Check(!scope.IsLoading && scope.Current == null && scope.LootLeaseCount == 0 && attempt!.Closed && loot!.Closed, "timeout ends the attempt and closes its scopes");

        // Scopes need an open attempt and are capped per kind.
        Check(scope.EnterMap() == null && scope.EnterLoot() == null, "no scope without an attempt");
        Check(scope.Begin() != null, "a new attempt opens after the timeout");
        for (int i = 0; i < 8; i++)
            Check(scope.EnterMap() != null, "scope " + i + " opens");
        Check(scope.EnterMap() == null && scope.EnterLoot() != null, "the map scope cap does not limit loot scopes");
    }

    internal static void TestLoadingScopeDynamicTimeoutAndLootRefresh()
    {
        long now = 0;
        long activeTimeout = 600;
        int mainThread = Environment.CurrentManagedThreadId;
        var scope = new LoadingScopeCore(
            () => Environment.CurrentManagedThreadId == mainThread,
            () => Volatile.Read(ref now),
            () => Volatile.Read(ref activeTimeout));
        scope.Start();

        // Simulate a long FIKA lobby wait after map load finishes: extended timeout keeps scope open.
        LoadingAttempt attempt = scope.Begin()!;
        LoadingLease map = scope.EnterMap()!;
        now = 50;
        scope.Leave(map);

        now = 649;
        scope.Tick();
        Check(scope.IsLoading && !attempt.Closed, "extended timeout keeps attempt open during long lobby wait");

        // Loot loading opens at t=649 and refreshes TimeoutFrom so loot + bot spawns get a fresh window.
        LoadingLease? loot = scope.EnterLoot();
        Check(loot != null && scope.LootLeaseCount == 1, "loot lease opens after long lobby wait");

        now = 1248;
        scope.Tick();
        Check(scope.IsLoading && !loot!.Closed, "EnterLoot refreshed timeout window");

        // A wedged loot task still times out cleanly once the refreshed window elapses.
        now = 1249;
        scope.Tick();
        Check(!scope.IsLoading && attempt.Closed && loot!.Closed && scope.LootLeaseCount == 0,
            "wedged loot lease still times out after refreshed window");

        // Dynamic timeout provider reflects shorter non-FIKA window immediately.
        activeTimeout = 100;
        now = 2000;
        LoadingAttempt shortAttempt = scope.Begin()!;
        now = 2099;
        scope.Tick();
        Check(scope.IsLoading, "short timeout not yet elapsed");
        now = 2100;
        scope.Tick();
        Check(!scope.IsLoading && shortAttempt.Closed, "dynamic shorter timeout fires on schedule");
    }

    internal static void TestLoadingScopeTerminalEvents()
    {
        var f = new ScopeFixture();
        LoadingScopeCore scope = f.Core;

        // A failed root ends the attempt and everything in it.
        LoadingAttempt a = scope.Begin()!;
        LoadingLease mapA = scope.EnterMap()!;
        LoadingLease lootA = scope.EnterLoot()!;
        scope.RootFinished(a, failed: true);
        Check(!scope.IsLoading && !scope.IsMapLoading && scope.MapLeaseCount == 0 && scope.LootLeaseCount == 0 && mapA.Closed && lootA.Closed, "failed root ends the attempt and closes its scopes");

        // A successful root keeps the attempt open until the game started; the next matching call supersedes it.
        LoadingAttempt b = scope.Begin()!;
        LoadingLease mapB = scope.EnterMap()!;
        scope.RootFinished(b, failed: false);
        Check(scope.IsLoading && !b.Closed, "a returned root alone does not end the attempt");
        LoadingAttempt c = scope.Begin()!;
        Check(!ReferenceEquals(b, c) && b.Closed && mapB.Closed && scope.MapLeaseCount == 0 && ReferenceEquals(scope.Current, c), "a returned attempt is superseded by the next one");

        // Late events of an ended attempt never touch the new one.
        scope.RootFinished(a, failed: true);
        scope.RootFinished(b, failed: true);
        scope.Leave(mapA);
        scope.Leave(mapB);
        Check(ReferenceEquals(scope.Current, c) && scope.IsLoading && scope.MapLeaseCount == 0 && scope.LootLeaseCount == 0, "stale completions are ignored and never underflow the counters");
        LoadingLease mapC = scope.EnterMap()!;
        scope.Leave(mapB);
        Check(scope.MapLeaseCount == 1 && !mapC.Closed, "a stale scope close does not close a live scope");

        // Only the metrics object the attempt adopted ends it, and only the first one is adopted.
        var first = new object();
        var second = new object();
        scope.AttachMetrics(first);
        scope.AttachMetrics(second);
        scope.GameStarted(second);
        Check(scope.IsLoading, "another metrics object does not end the attempt");
        scope.GameStarted(first);
        Check(!scope.IsLoading && mapC.Closed, "the adopted metrics object ends the attempt");

        // EndCurrent (session ended, back to menu) ends whatever is open and is harmless otherwise.
        scope.EndCurrent();
        Check(scope.Begin() != null, "an attempt opens again");
        scope.EndCurrent();
        Check(!scope.IsLoading && scope.Current == null, "EndCurrent ends the open attempt");
    }

    internal static void TestLoadingScopeKeepsWorkerOrder()
    {
        // A worker thread ended the previous attempt before the next matching call: the end must not land on the new attempt.
        var f = new ScopeFixture();
        LoadingScopeCore scope = f.Core;
        LoadingAttempt old = scope.Begin()!;
        scope.RootFinished(old, failed: false);
        f.OnWorker(scope.EndCurrent);
        LoadingAttempt? next = scope.Begin();
        Check(next != null && !ReferenceEquals(next, old) && old.Closed, "the queued end applies to the old attempt");
        scope.Tick();
        Check(ReferenceEquals(scope.Current, next) && scope.IsLoading, "the queued end never closes the next attempt");

        // A worker closed a scope before the next scope request: the slot is free again.
        f.OnWorker(scope.EndCurrent);
        scope.Tick();
        LoadingAttempt capped = scope.Begin()!;
        var leases = new List<LoadingLease>();
        for (int i = 0; i < 8; i++)
            leases.Add(scope.EnterMap()!);
        Check(scope.EnterMap() == null, "scope cap reached");
        f.OnWorker(() => scope.Leave(leases[0]));
        Check(scope.EnterMap() != null && !capped.Closed, "a scope closed by a worker frees its slot before the next request");

        // Nothing opens off the main thread, and work queued while stopped is dropped.
        LoadingAttempt? offThread = null;
        f.OnWorker(() => offThread = scope.Begin());
        Check(offThread == null, "an attempt never opens on a worker thread");
        scope.Shutdown();
        Check(!scope.IsLoading && capped.Closed && scope.Begin() == null, "shutdown ends the attempt and refuses new ones");
        f.OnWorker(scope.EndCurrent);
        scope.Start();
        LoadingAttempt restarted = scope.Begin()!;
        scope.Tick();
        Check(ReferenceEquals(scope.Current, restarted), "work queued while stopped does not reach the restarted scope");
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

    private static string ProbeReplacementWrongReturn(ProbeTarget manager, string bundle, bool logErrors, string scene) => scene;

    private static int ProbeReplacementWrongParameter(ProbeTarget manager, string bundle, int logErrors, string scene) => logErrors;

    private static int ProbeReplacementWrongReceiver(string manager, string bundle, bool logErrors, string scene) => scene.Length;

    private sealed class ProbeInstanceReplacement
    {
        public int Replace(ProbeTarget manager, string bundle, bool logErrors, string scene) => 0;
    }

    internal static void TestSceneProbeIlRejectsIncompatibleReplacements()
    {
        string selfDll = typeof(LoadingTests).Assembly.Location;
        MethodInfo target = typeof(ProbeTarget).GetMethod(nameof(ProbeTarget.Load))!;
        using Cecil.AssemblyDefinition asm = Cecil.AssemblyDefinition.ReadAssembly(selfDll);
        Cecil.MethodDefinition method = MoveNextOf(asm, nameof(ProbeSingleCall));
        int before = method.Body.Instructions.Count;
        FieldInfo sceneField = MachineOf(nameof(ProbeSingleCall)).GetField("sceneName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

        MethodInfo Static(string name) => typeof(LoadingTests).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;
        MethodInfo[] rejected =
        {
            typeof(ProbeInstanceReplacement).GetMethod(nameof(ProbeInstanceReplacement.Replace))!,
            Static(nameof(ProbeReplacementWrongReturn)),
            Static(nameof(ProbeReplacementWrongParameter)),
            Static(nameof(ProbeReplacementWrongReceiver)),
        };

        foreach (MethodInfo replacement in rejected)
        {
            Check(Rewrite(method, target, replacement, sceneField) == 0 && method.Body.Instructions.Count == before,
                replacement.Name + " must be rejected before the IL is touched");
        }
    }

    private static string? LiveManagedAssembly()
    {
        string? root = Environment.GetEnvironmentVariable("SPT_PATH");
        if (string.IsNullOrWhiteSpace(root))
        {
            foreach (AssemblyMetadataAttribute attr in typeof(LoadingTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (attr.Key == "SptRoot" && !string.IsNullOrWhiteSpace(attr.Value))
                    root = attr.Value;
            }
        }

        if (string.IsNullOrWhiteSpace(root))
            return null;

        string managed = Path.Combine(root, "EscapeFromTarkov_Data", "Managed", "Assembly-CSharp.dll");
        return File.Exists(managed) ? managed : null;
    }

    internal static void TestSceneProbeIlLiveGame()
    {
        string? managed = LiveManagedAssembly();
        if (managed == null)
        {
            Console.WriteLine("       [SKIP] Live Assembly-CSharp.dll scene probe verification (SPT Managed dir not found)");
            return;
        }

        using Cecil.AssemblyDefinition game = Cecil.AssemblyDefinition.ReadAssembly(managed);
        Cecil.TypeDefinition assets = game.MainModule.GetType("EFT.AssetsManager.AssetsManager");
        Cecil.TypeDefinition operation = assets.NestedTypes.Single(t => t.Name == "LoadSceneOperation");
        Cecil.MethodDefinition coroutine = operation.Methods.Single(m => m.Name == "Coroutine" && m.Parameters.Count == 6);
        Cecil.CustomAttribute stateMachineAttribute = coroutine.CustomAttributes.Single(a => a.AttributeType.Name == nameof(AsyncStateMachineAttribute));
        Cecil.TypeDefinition machine = ((Cecil.TypeReference)stateMachineAttribute.ConstructorArguments[0].Value).Resolve();
        Cecil.MethodDefinition moveNext = machine.Methods.Single(m => m.Name == "MoveNext");
        Cecil.FieldDefinition sceneName = machine.Fields.Single(f => f.Name == "sceneName");
        Check(sceneName.FieldType.FullName == "System.String", "the state machine keeps the scene name as a string field");
        object?[][] shapeBefore = HandlerShape(moveNext);
        int before = moveNext.Body.Instructions.Count;

        MethodInfo replacement = typeof(LoadingTests).GetMethod(nameof(ProbeReplacement), BindingFlags.Static | BindingFlags.NonPublic)!;
        int replaced = 0;
        using (var context = new ILContext(moveNext))
        {
            context.Invoke(il => replaced = SceneProbeIlPatcher.ReplaceSingleCall(
                il,
                reference => reference.Name == "LoadBundleAsync" && reference.DeclaringType.Name == "BundlesManager"
                    && reference.Parameters.Count == 2 && reference.Parameters[0].ParameterType.FullName == "System.String"
                    && reference.Parameters[1].ParameterType.FullName == "System.Boolean",
                () => sceneName,
                () => il.Import(replacement)));
        }

        Check(replaced == 1, "the live scene coroutine contains exactly one BundlesManager.LoadBundleAsync(string, bool) call");
        Check(moveNext.Body.Instructions.Count == before + 2, "the scene name load is inserted in front of the call");
        object?[][] shapeAfter = HandlerShape(moveNext);
        Check(shapeAfter.Length == shapeBefore.Length && shapeAfter.Length >= 1, "the live exception handlers survive the rewrite");
        for (int i = 0; i < shapeAfter.Length; i++)
            Check(shapeAfter[i].SequenceEqual(shapeBefore[i], ReferenceEqualityComparer.Instance), "live handler " + i + " boundaries and catch exit unchanged");
        Console.WriteLine("       Verified scene probe rewrite against live Assembly-CSharp.dll");
    }

    private sealed class FakeBundleYieldHost
    {
        public static void AnchorAllAssets() { }
        public static int YieldStub(int a, object? b) => a;
        public static int YieldReplacement(int a, object? b) => a + 1;

        public static int ValidShape()
        {
            int x = YieldStub(1, null);
            x += YieldStub(2, null);
            AnchorAllAssets();
            x += YieldStub(3, null);
            return x;
        }

        public static int ForeignTwoPostAnchor()
        {
            int x = YieldStub(1, null);
            x += YieldStub(2, null);
            AnchorAllAssets();
            x += YieldStub(3, null);
            x += YieldStub(4, null);
            return x;
        }

        public static int ForeignOnePreAnchor()
        {
            int x = YieldStub(1, null);
            AnchorAllAssets();
            x += YieldStub(2, null);
            return x;
        }
    }

    private static float MeasureMemoryStub() => 0f;

    internal static void TestBundleYieldAndCollectAsyncIlLiveGame()
    {
        // 1. Synthetic valid + foreign shape fail-closed tests.
        string selfDll = typeof(LoadingTests).Assembly.Location;
        MethodInfo replacement = typeof(FakeBundleYieldHost).GetMethod(nameof(FakeBundleYieldHost.YieldReplacement))!;
        string hostName = typeof(FakeBundleYieldHost).FullName!;

        using (Cecil.AssemblyDefinition selfAsm = Cecil.AssemblyDefinition.ReadAssembly(selfDll))
        {
            Cecil.TypeDefinition owner = selfAsm.MainModule.GetType(typeof(LoadingTests).FullName);
            Cecil.TypeDefinition host = owner.NestedTypes.Single(t => t.Name == nameof(FakeBundleYieldHost));

            int RunReplace(string methodName)
            {
                Cecil.MethodDefinition m = host.Methods.Single(x => x.Name == methodName);
                int count = 0;
                using var ctx = new ILContext(m);
                ctx.Invoke(il => count = BotAudioIlPatcher.ReplaceSingleCallAfterAnchor(
                    il, hostName, nameof(FakeBundleYieldHost.AnchorAllAssets),
                    hostName, nameof(FakeBundleYieldHost.YieldStub), 2, 2, replacement));
                return count;
            }

            Check(RunReplace(nameof(FakeBundleYieldHost.ValidShape)) == 1, "valid 2-before / 1-after shape replaces exactly 1 call");
            Cecil.MethodDefinition validM = host.Methods.Single(x => x.Name == nameof(FakeBundleYieldHost.ValidShape));
            int remainingStub = validM.Body.Instructions.Count(i => i.Operand is Cecil.MethodReference mr && mr.Name == nameof(FakeBundleYieldHost.YieldStub));
            int replacedCalls = validM.Body.Instructions.Count(i => i.Operand is Cecil.MethodReference mr && mr.Name == nameof(FakeBundleYieldHost.YieldReplacement));
            Check(remainingStub == 2 && replacedCalls == 1, "only the post-anchor yield is replaced; the two pre-anchor yields stay untouched");

            Check(RunReplace(nameof(FakeBundleYieldHost.ForeignTwoPostAnchor)) == 0, "two post-anchor yields fail closed");
            Check(RunReplace(nameof(FakeBundleYieldHost.ForeignOnePreAnchor)) == 0, "wrong pre-anchor yield count fails closed");
        }

        // 2. Live Assembly-CSharp.dll verification for EasyBundle.LoadingCoroutine & InGameMemoryManagement.CollectAsync.
        string? managed = LiveManagedAssembly();
        if (managed == null)
        {
            Console.WriteLine("       [SKIP] Live Assembly-CSharp.dll EasyBundle/CollectAsync IL verification (SPT Managed dir not found)");
            return;
        }

        using Cecil.AssemblyDefinition game = Cecil.AssemblyDefinition.ReadAssembly(managed);

        // EasyBundle.LoadingCoroutine MoveNext
        Cecil.TypeDefinition easyBundle = game.MainModule.GetType("Diz.Resources.EasyBundle");
        Cecil.MethodDefinition loadingCoro = easyBundle.Methods.Single(m => m.Name == "LoadingCoroutine" && m.Parameters.Count == 0);
        Cecil.CustomAttribute bundleSmAttr = loadingCoro.CustomAttributes.Single(a => a.AttributeType.Name == nameof(AsyncStateMachineAttribute));
        Cecil.TypeDefinition bundleMachine = ((Cecil.TypeReference)bundleSmAttr.ConstructorArguments[0].Value).Resolve();
        Cecil.MethodDefinition bundleMoveNext = bundleMachine.Methods.Single(m => m.Name == "MoveNext");
        object?[][] bundleHandlersBefore = HandlerShape(bundleMoveNext);
        int bundleInsBefore = bundleMoveNext.Body.Instructions.Count;

        int bundleReplaced = 0;
        using (var ctx = new ILContext(bundleMoveNext))
        {
            ctx.Invoke(il => bundleReplaced = BotAudioIlPatcher.ReplaceSingleCallAfterAnchor(
                il,
                anchorDeclaringType: "UnityEngine.AssetBundleRequest",
                anchorMethodName: "get_allAssets",
                targetDeclaringType: "Diz.Jobs.JobScheduler",
                targetMethodName: "Yield",
                targetParamCount: 2,
                expectedTargetsBeforeAnchor: 2,
                replacement: replacement));
        }

        Check(bundleReplaced == 1, "live EasyBundle.LoadingCoroutine has exact 2-before / 1-after get_allAssets JobScheduler.Yield shape");
        Check(bundleMoveNext.Body.Instructions.Count == bundleInsBefore, "1-for-1 call operand replacement changes zero instruction counts");
        object?[][] bundleHandlersAfter = HandlerShape(bundleMoveNext);
        Check(bundleHandlersAfter.Length == bundleHandlersBefore.Length, "EasyBundle exception handler count preserved");
        for (int i = 0; i < bundleHandlersAfter.Length; i++)
            Check(bundleHandlersAfter[i].SequenceEqual(bundleHandlersBefore[i], ReferenceEqualityComparer.Instance), "EasyBundle handler " + i + " preserved");

        // InGameMemoryManagement.CollectAsync MoveNext
        Cecil.TypeDefinition memType = game.MainModule.GetType("InGameMemoryManagement");
        Cecil.MethodDefinition collectAsync = memType.Methods.Single(m => m.Name == "CollectAsync" && m.Parameters.Count == 0);
        Cecil.CustomAttribute memSmAttr = collectAsync.CustomAttributes.Single(a => a.AttributeType.Name == nameof(AsyncStateMachineAttribute));
        Cecil.TypeDefinition memMachine = ((Cecil.TypeReference)memSmAttr.ConstructorArguments[0].Value).Resolve();
        Cecil.MethodDefinition memMoveNext = memMachine.Methods.Single(m => m.Name == "MoveNext");
        object?[][] memHandlersBefore = HandlerShape(memMoveNext);
        MethodInfo memReplacement = typeof(LoadingTests).GetMethod(nameof(MeasureMemoryStub), BindingFlags.Static | BindingFlags.NonPublic)!;

        int memReplaced = 0;
        using (var ctx = new ILContext(memMoveNext))
        {
            ctx.Invoke(il => memReplaced = BotAudioIlPatcher.ReplaceCalls(
                il, "InGameMemoryManagement", "GetTotalAllocatedMemoryGB", 0, null, memReplacement, expected: 2));
        }

        Check(memReplaced == 2, "live InGameMemoryManagement.CollectAsync has exactly 2 GetTotalAllocatedMemoryGB calls");
        object?[][] memHandlersAfter = HandlerShape(memMoveNext);
        Check(memHandlersAfter.Length == memHandlersBefore.Length, "CollectAsync exception handler count preserved");
        for (int i = 0; i < memHandlersAfter.Length; i++)
            Check(memHandlersAfter[i].SequenceEqual(memHandlersBefore[i], ReferenceEqualityComparer.Instance), "CollectAsync handler " + i + " preserved");

        Console.WriteLine("       Verified EasyBundle.LoadingCoroutine & InGameMemoryManagement.CollectAsync IL rewrites against live Assembly-CSharp.dll");
    }
#endif
}
