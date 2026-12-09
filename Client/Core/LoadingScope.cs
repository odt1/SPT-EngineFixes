using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;

namespace EngineFixes.Core;

/// <summary>
/// State of the raid loading attempt: from the matching/reconnect entry points until the game started, the
/// matching task failed or was canceled, or the safety timeout elapsed. Holds map and loot-bundle leases that
/// the loading effects (priority, frame limit, audio batching, scene scheduling...) key off. No Harmony here.
/// </summary>
/// <remarks>
/// All mutation happens on the Unity main thread. Hooks that fire on thread-pool continuations enqueue their
/// work; <see cref="Tick"/> drains the queue on the main thread. <see cref="IsLoading"/> and
/// <see cref="IsMapLoading"/> are volatile and safe to read from any thread.
/// </remarks>
internal static class LoadingScope
{
    /// <summary>An attempt that never reaches a terminal event is closed after this many seconds.</summary>
    internal const double TimeoutSeconds = 600.0;

    private const int MaxLeasesPerKind = 8;

    private static readonly ConcurrentQueue<Work> Pending = new();
    private static readonly List<Lease> OpenLeases = new();
    private static readonly long TimeoutTicks = (long)(TimeoutSeconds * Stopwatch.Frequency);

    private static volatile bool _isLoading;
    private static volatile bool _isMapLoading;
    private static Attempt? _current;
    private static bool _stopped = true;

    /// <summary>One loading attempt.</summary>
    internal sealed class Attempt
    {
        /// <summary>Timestamp when the attempt began.</summary>
        internal readonly long StartTimestamp;

        /// <summary>
        /// When the timeout clock started: the attempt start, restarted whenever the last map scope closes. An attempt
        /// never times out while a map scope is open, however long the map takes to load.
        /// </summary>
        internal long TimeoutFrom;

        /// <summary>The root matching task returned (successfully); the attempt stays open until the game started.</summary>
        internal bool Returned;

        /// <summary>The attempt ended.</summary>
        internal bool Closed;

        /// <summary>The first <c>ClientMetricsEvents</c> created during the attempt; its SetGameStarted ends the attempt.</summary>
        internal object? Metrics;

        internal Attempt(long startTimestamp)
        {
            StartTimestamp = startTimestamp;
            TimeoutFrom = startTimestamp;
        }
    }

    /// <summary>A map-load or loot-bundle-load scope inside an attempt.</summary>
    internal sealed class Lease
    {
        /// <summary>The owning attempt.</summary>
        internal readonly Attempt Owner;

        /// <summary>True for a map scope, false for a loot-bundle scope.</summary>
        internal readonly bool IsMap;

        /// <summary>The lease ended.</summary>
        internal bool Closed;

        internal Lease(Attempt owner, bool isMap)
        {
            Owner = owner;
            IsMap = isMap;
        }
    }

    private enum WorkKind
    {
        RootFinished,
        Leave,
        Metrics,
        GameStarted,
        EndCurrent,
    }

    private readonly struct Work
    {
        internal readonly WorkKind Kind;
        internal readonly Attempt? Attempt;
        internal readonly Lease? Lease;
        internal readonly object? Metrics;
        internal readonly bool Failed;

        internal Work(WorkKind kind, Attempt? attempt = null, Lease? lease = null, object? metrics = null, bool failed = false)
        {
            Kind = kind;
            Attempt = attempt;
            Lease = lease;
            Metrics = metrics;
            Failed = failed;
        }
    }

    /// <summary>An attempt is open. Safe from any thread.</summary>
    public static bool IsLoading => _isLoading;

    /// <summary>A map scope (<c>LoadMapAndData</c>) is open. Safe from any thread.</summary>
    public static bool IsMapLoading => _isMapLoading;

    /// <summary>Open map scopes. Main thread only.</summary>
    internal static int MapLeaseCount { get; private set; }

    /// <summary>Open loot-bundle scopes. Main thread only.</summary>
    internal static int LootLeaseCount { get; private set; }

    /// <summary>The open attempt, or null. Main thread only; used to capture scope identity.</summary>
    internal static Attempt? Current => _current;

    /// <summary>Raised on the main thread after every state change.</summary>
    internal static Action? Changed { get; set; }

    /// <summary>Allows the scope to open attempts. Main thread.</summary>
    internal static void Start()
    {
        _stopped = false;
    }

    /// <summary>Ends the open attempt, drops queued work and refuses new attempts until <see cref="Start"/>. Main thread.</summary>
    internal static void Shutdown()
    {
        _stopped = true;
        while (Pending.TryDequeue(out _))
        {
        }

        Attempt? current = _current;
        if (current != null)
            End(current);
    }

    /// <summary>
    /// Opens an attempt at a matching/reconnect entry point. Returns null off the main thread or while an
    /// outer matching call still owns the root; a finished-but-unended previous attempt is superseded.
    /// </summary>
    internal static Attempt? Begin()
    {
        if (_stopped || !RuntimeGate.IsMainThread)
            return null;

        Attempt? current = _current;
        if (current != null)
        {
            if (!current.Returned)
                return null;
            End(current);
        }

        var attempt = new Attempt(Stopwatch.GetTimestamp());
        _current = attempt;
        _isLoading = true;
        NotifyChanged();
        return attempt;
    }

    /// <summary>Opens a map scope inside the open attempt, or returns null.</summary>
    internal static Lease? EnterMap() => Enter(isMap: true);

    /// <summary>Opens a loot-bundle scope inside the open attempt, or returns null.</summary>
    internal static Lease? EnterLoot() => Enter(isMap: false);

    /// <summary>Closes a scope; callable from any thread.</summary>
    internal static void Leave(Lease? lease)
    {
        if (lease != null)
            Dispatch(new Work(WorkKind.Leave, lease: lease));
    }

    /// <summary>The root task finished; a failed or canceled root ends the attempt. Callable from any thread.</summary>
    internal static void RootFinished(Attempt? attempt, bool failed)
    {
        if (attempt != null)
            Dispatch(new Work(WorkKind.RootFinished, attempt: attempt, failed: failed));
    }

    /// <summary>Remembers the first <c>ClientMetricsEvents</c> created in the attempt. Callable from any thread.</summary>
    internal static void AttachMetrics(object metrics)
    {
        Dispatch(new Work(WorkKind.Metrics, metrics: metrics));
    }

    /// <summary>The attempt's metrics object reported the game started. Callable from any thread.</summary>
    internal static void GameStarted(object metrics)
    {
        Dispatch(new Work(WorkKind.GameStarted, metrics: metrics));
    }

    /// <summary>Ends the open attempt (the game world started). Callable from any thread.</summary>
    internal static void EndCurrent()
    {
        Dispatch(new Work(WorkKind.EndCurrent));
    }

    /// <summary>Drains queued work and closes an attempt that exceeded <see cref="TimeoutSeconds"/>. Main thread, allocation-free.</summary>
    internal static void Tick()
    {
        Drain();

        Attempt? current = _current;
        if (current != null && MapLeaseCount == 0 && Stopwatch.GetTimestamp() - current.TimeoutFrom >= TimeoutTicks)
            End(current);
    }

    private static Lease? Enter(bool isMap)
    {
        Attempt? attempt = _current;
        if (_stopped || attempt == null || !RuntimeGate.IsMainThread)
            return null;
        if ((isMap ? MapLeaseCount : LootLeaseCount) >= MaxLeasesPerKind)
            return null;

        var lease = new Lease(attempt, isMap);
        OpenLeases.Add(lease);
        if (isMap)
            MapLeaseCount++;
        else
            LootLeaseCount++;
        RefreshFlags();
        NotifyChanged();
        return lease;
    }

    private static void Dispatch(in Work work)
    {
        if (RuntimeGate.IsMainThread)
        {
            // Keep FIFO order with work queued from worker threads.
            Drain();
            Process(work);
        }
        else if (!_stopped)
        {
            Pending.Enqueue(work);
        }
    }

    private static void Drain()
    {
        while (Pending.TryDequeue(out Work work))
            Process(work);
    }

    private static void Process(in Work work)
    {
        switch (work.Kind)
        {
            case WorkKind.RootFinished:
                Attempt attempt = work.Attempt!;
                if (attempt.Closed)
                    return;
                attempt.Returned = true;
                if (work.Failed)
                    End(attempt);
                break;
            case WorkKind.Leave:
                if (CloseLease(work.Lease!))
                {
                    RefreshFlags();
                    NotifyChanged();
                }

                break;
            case WorkKind.Metrics:
                Attempt? open = _current;
                if (open != null && open.Metrics == null)
                    open.Metrics = work.Metrics;
                break;
            case WorkKind.GameStarted:
                Attempt? started = _current;
                if (started != null && ReferenceEquals(started.Metrics, work.Metrics))
                    End(started);
                break;
            case WorkKind.EndCurrent:
                Attempt? ending = _current;
                if (ending != null)
                    End(ending);
                break;
        }
    }

    private static bool CloseLease(Lease lease)
    {
        if (lease.Closed)
            return false;
        lease.Closed = true;
        OpenLeases.Remove(lease);
        if (lease.IsMap)
        {
            MapLeaseCount--;
            if (MapLeaseCount == 0)
                lease.Owner.TimeoutFrom = Stopwatch.GetTimestamp();
        }
        else
            LootLeaseCount--;
        return true;
    }

    private static void End(Attempt attempt)
    {
        if (attempt.Closed)
            return;
        attempt.Closed = true;
        for (int i = OpenLeases.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(OpenLeases[i].Owner, attempt))
                CloseLease(OpenLeases[i]);
        }

        if (ReferenceEquals(_current, attempt))
            _current = null;
        RefreshFlags();
        NotifyChanged();
    }

    private static void RefreshFlags()
    {
        _isLoading = _current != null;
        _isMapLoading = _current != null && MapLeaseCount > 0;
    }

    private static void NotifyChanged() => Changed?.Invoke();
}
