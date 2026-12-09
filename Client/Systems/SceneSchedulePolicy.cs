using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace EngineFixes.Systems;

/// <summary>How additional scenes of a preset are scheduled.</summary>
internal enum SceneScheduleMode
{
    /// <summary>The game's own strictly sequential loader.</summary>
    Vanilla = 0,

    /// <summary>EngineFixes' bounded as-ready scheduler.</summary>
    Bounded = 1,

    /// <summary>The game's unused parallel loader.</summary>
    Parallel = 2,
}

/// <summary>Outcome counters of one bounded scheduling run.</summary>
internal sealed class SceneScheduleStats
{
    /// <summary>Additional scenes requested (every scene except the first).</summary>
    public int Requested;

    /// <summary>The in-flight window used.</summary>
    public int Window;

    /// <summary>Scenes launched.</summary>
    public int Submitted;

    /// <summary>Launched scenes that finished.</summary>
    public int Completed;

    /// <summary>Largest number of scenes loading at once.</summary>
    public int Peak;

    /// <summary>One of completed, canceled, scope-ended or faulted.</summary>
    public string? Outcome;
}

/// <summary>
/// Unity-free scene scheduling decisions and the bounded scheduling loop. Replaces only the additional-scene
/// scheduling task, never the first scene or the preset's completion and child ordering. No operation is held
/// at Unity's 0.9 activation gate.
/// </summary>
internal static class SceneSchedulePolicy
{
    /// <summary>Smallest in-flight window.</summary>
    public const int MinWindow = 1;

    /// <summary>Largest in-flight window.</summary>
    public const int MaxWindow = 4;

    /// <summary>Clamps a configured window (callers handle 0 = vanilla before this).</summary>
    public static int ClampWindow(int configured)
        => configured < MinWindow ? MinWindow : (configured > MaxWindow ? MaxWindow : configured);

    /// <summary>
    /// Bounded scheduling can replace a preset's scene loop only while enabled and only for presets whose scenes
    /// activate as ready (a preset that holds scenes at the activation gate keeps the native loop).
    /// </summary>
    public static bool CanReplace(bool enabled, bool permitsActivation) => enabled && permitsActivation;

    /// <summary>
    /// Picks the scene scheduling mode for a preset. Only inside a map load scope, and only for presets whose
    /// scenes activate as they become ready: both replacements start scenes with activation allowed, which would
    /// break a caller that holds scenes at Unity's 0.9 gate to activate them itself. The bounded window wins over
    /// parallel mode: parallel mode is considered only when the window is 0.
    /// </summary>
    /// <param name="inMapScope">A map load scope is open.</param>
    /// <param name="boundedWindow">Configured extra scenes in flight (0 = off).</param>
    /// <param name="parallelEnabled">The experimental parallel loader is switched on.</param>
    /// <param name="allowSceneActivation">The preset activates scenes as they become ready.</param>
    public static SceneScheduleMode ResolveMode(
        bool inMapScope, int boundedWindow, bool parallelEnabled, bool allowSceneActivation)
    {
        if (!inMapScope || !allowSceneActivation)
            return SceneScheduleMode.Vanilla;
        if (boundedWindow > 0)
            return SceneScheduleMode.Bounded;
        return parallelEnabled ? SceneScheduleMode.Parallel : SceneScheduleMode.Vanilla;
    }

    /// <summary>
    /// Launches scenes 1..<paramref name="sceneCount"/>-1 with at most <paramref name="window"/> in flight.
    /// <c>launch(0)</c> is never called: the first scene is loaded before this task starts. Admission stops on
    /// cancellation or on a launch/progress fault; scenes already loading cannot be canceled, so they are drained
    /// before the task completes. When <paramref name="active"/> turns false (the loading scope ended) the remaining
    /// scenes are still loaded, one at a time in order, exactly as the game's own loop would.
    /// </summary>
    /// <param name="sceneCount">Total scenes in the preset, including the first.</param>
    /// <param name="window">In-flight window (clamped to 1-4).</param>
    /// <param name="token">The preset's cancellation token.</param>
    /// <param name="active">False once the owning loading scope ended.</param>
    /// <param name="launch">Starts one scene and returns its completion task.</param>
    /// <param name="progress">Receives 0.5 per completed scene.</param>
    /// <param name="stats">Filled with the outcome.</param>
    public static async Task RunAsync(
        int sceneCount,
        int window,
        CancellationToken token,
        Func<bool> active,
        Func<int, Task?> launch,
        IProgress<float>? progress,
        SceneScheduleStats stats)
    {
        stats.Requested = Math.Max(0, sceneCount - 1);
        stats.Window = ClampWindow(window);
        var pending = new List<Task>(stats.Window);
        int next = 1;
        ExceptionDispatchInfo? fault = null;
        bool scopeEnded = false;
        try
        {
            while (next < sceneCount || pending.Count != 0)
            {
                // Once the owning scope ends, finish the preset the vanilla way: one scene at a time, in order.
                // Only the preset's token and real faults may stop submission early.
                if (!scopeEnded && next < sceneCount && !active())
                    scopeEnded = true;

                int limit = scopeEnded ? 1 : stats.Window;
                while (next < sceneCount && pending.Count < limit
                    && !token.IsCancellationRequested && fault == null)
                {
                    try
                    {
                        Task? task = launch(next);
                        if (task == null)
                            throw new InvalidOperationException("Native scene completion task is null.");
                        next++;
                        stats.Submitted++;
                        pending.Add(task);
                        int inFlight = 0;
                        foreach (Task item in pending)
                        {
                            if (!item.IsCompleted)
                                inFlight++;
                        }

                        stats.Peak = Math.Max(stats.Peak, inFlight);
                    }
                    catch (Exception error)
                    {
                        fault = ExceptionDispatchInfo.Capture(error);
                    }
                }

                if (pending.Count == 0)
                    break;

                await Task.WhenAny(pending);

                // Process all completions before replenishing, in submission order even when several finish in one frame.
                for (int i = 0; i < pending.Count;)
                {
                    Task task = pending[i];
                    if (!task.IsCompleted)
                    {
                        i++;
                        continue;
                    }

                    pending.RemoveAt(i);
                    try
                    {
                        await task;
                        stats.Completed++;
                        if (fault == null && !token.IsCancellationRequested)
                            progress?.Report(0.5f);
                    }
                    catch (Exception error)
                    {
                        fault ??= ExceptionDispatchInfo.Capture(error);
                    }
                }
            }

            if (fault != null)
            {
                stats.Outcome = "faulted";
                fault.Throw();
            }

            if (token.IsCancellationRequested)
                stats.Outcome = "canceled";
            else
                stats.Outcome = scopeEnded ? "scope-ended-sequential" : "completed";
        }
        finally
        {
            stats.Outcome ??= "faulted";

            // Completed tasks may be retained by callers; do not let their state machines retain managers or operation lists.
            launch = null!;
            active = null!;
            progress = null;
            pending.Clear();
        }
    }
}

/// <summary>
/// Remembers the scene preset operations that EngineFixes switched to the game's parallel loader, together with
/// their child presets (which inherit the flag), so each of them completes in the mode it was committed to even
/// when the settings change meanwhile. Unity-free: the operation type and its relations are injected.
/// </summary>
/// <typeparam name="T">The preset operation type.</typeparam>
internal sealed class ParallelCommitTracker<T> where T : class
{
    private readonly object _gate = new();
    private readonly List<WeakReference<T>> _committed = new();
    private readonly Func<T, T, bool> _isChildOf;
    private readonly Predicate<T> _isDone;

    /// <param name="isChildOf">True when the second operation is a child preset of the first.</param>
    /// <param name="isDone">True when the operation finished and no longer needs tracking.</param>
    public ParallelCommitTracker(Func<T, T, bool> isChildOf, Predicate<T> isDone)
    {
        _isChildOf = isChildOf;
        _isDone = isDone;
    }

    /// <summary>Number of live, active operations currently tracked.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                PruneLocked();
                return _committed.Count;
            }
        }
    }

    /// <summary>True while at least one committed parallel preset is still in progress.</summary>
    public bool HasActive()
    {
        lock (_gate)
        {
            PruneLocked();
            return _committed.Count > 0;
        }
    }

    /// <summary>Registers an operation whose parallel flag was switched on by EngineFixes.</summary>
    public void Commit(T operation)
    {
        lock (_gate)
        {
            PruneLocked();
            if (!ContainsLocked(operation))
                _committed.Add(new WeakReference<T>(operation));
        }
    }

    /// <summary>
    /// True when the operation was committed, or is a child preset of a committed operation (it is then committed
    /// itself, so its own children are recognized too).
    /// </summary>
    public bool TryClaim(T operation)
    {
        lock (_gate)
        {
            PruneLocked();
            if (ContainsLocked(operation))
                return true;

            for (int i = 0; i < _committed.Count; i++)
            {
                if (_committed[i].TryGetTarget(out T? parent) && _isChildOf(parent, operation))
                {
                    _committed.Add(new WeakReference<T>(operation));
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Returns every live tracked operation and forgets them.</summary>
    public T[] Drain()
    {
        lock (_gate)
        {
            var live = new List<T>(_committed.Count);
            for (int i = 0; i < _committed.Count; i++)
            {
                if (_committed[i].TryGetTarget(out T? target) && !_isDone(target))
                    live.Add(target);
            }

            _committed.Clear();
            return live.ToArray();
        }
    }

    private void PruneLocked()
    {
        for (int i = _committed.Count - 1; i >= 0; i--)
        {
            if (!_committed[i].TryGetTarget(out T? target) || _isDone(target))
                _committed.RemoveAt(i);
        }
    }

    private bool ContainsLocked(T operation)
    {
        for (int i = 0; i < _committed.Count; i++)
        {
            if (_committed[i].TryGetTarget(out T? target) && ReferenceEquals(target, operation))
                return true;
        }

        return false;
    }
}
