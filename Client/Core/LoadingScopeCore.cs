using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace EngineFixes.Core;

/// <summary>One loading attempt.</summary>
internal sealed class LoadingAttempt
{
    /// <summary>Timestamp when the attempt began.</summary>
    internal readonly long StartTimestamp;

    /// <summary>
    /// When the timeout clock started: the attempt start, restarted whenever the last map scope closes or a
    /// loot-bundle scope opens. An attempt never times out while a map scope is open, however long the map takes to load.
    /// </summary>
    internal long TimeoutFrom;

    /// <summary>The root matching task returned (successfully); the attempt stays open until the game started.</summary>
    internal bool Returned;

    /// <summary>The attempt ended.</summary>
    internal bool Closed;

    /// <summary>The first <c>ClientMetricsEvents</c> created during the attempt; its SetGameStarted ends the attempt.</summary>
    internal object? Metrics;

    internal LoadingAttempt(long startTimestamp)
    {
        StartTimestamp = startTimestamp;
        TimeoutFrom = startTimestamp;
    }
}

/// <summary>A map-load or loot-bundle-load scope inside an attempt.</summary>
internal sealed class LoadingLease
{
    /// <summary>The owning attempt.</summary>
    internal readonly LoadingAttempt Owner;

    /// <summary>True for a map scope, false for a loot-bundle scope.</summary>
    internal readonly bool IsMap;

    /// <summary>The lease ended.</summary>
    internal bool Closed;

    internal LoadingLease(LoadingAttempt owner, bool isMap)
    {
        Owner = owner;
        IsMap = isMap;
    }
}

/// <summary>
/// The raid loading attempt state machine behind <see cref="LoadingScope"/>, free of Unity, BepInEx and game
/// types so it runs in the offline tests. The thread identity and the clock are injected.
/// </summary>
/// <remarks>
/// All mutation happens on the main thread. Calls from other threads enqueue their work; every main-thread entry
/// point drains that queue first, so the effective order is the order in which the calls happened.
/// <see cref="IsLoading"/> and <see cref="IsMapLoading"/> are volatile and safe to read from any thread.
/// </remarks>
internal sealed class LoadingScopeCore
{
    private const int MaxLeasesPerKind = 8;

    private readonly ConcurrentQueue<Work> _pending = new();
    private readonly List<LoadingLease> _openLeases = new();
    private readonly Func<bool> _isMainThread;
    private readonly Func<long> _clock;
    private readonly Func<long> _timeoutTicksProvider;

    private volatile bool _isLoading;
    private volatile bool _isMapLoading;
    private volatile bool _stopped = true;
    private LoadingAttempt? _current;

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
        internal readonly LoadingAttempt? Attempt;
        internal readonly LoadingLease? Lease;
        internal readonly object? Metrics;
        internal readonly bool Failed;

        internal Work(WorkKind kind, LoadingAttempt? attempt = null, LoadingLease? lease = null, object? metrics = null, bool failed = false)
        {
            Kind = kind;
            Attempt = attempt;
            Lease = lease;
            Metrics = metrics;
            Failed = failed;
        }
    }

    /// <param name="isMainThread">True on the thread that owns the scope.</param>
    /// <param name="clock">Monotonic timestamp in the same unit as <paramref name="timeoutTicks"/>.</param>
    /// <param name="timeoutTicks">An attempt that never reaches a terminal event is closed after this many clock ticks.</param>
    internal LoadingScopeCore(Func<bool> isMainThread, Func<long> clock, long timeoutTicks)
        : this(isMainThread, clock, () => timeoutTicks)
    {
    }

    /// <param name="isMainThread">True on the thread that owns the scope.</param>
    /// <param name="clock">Monotonic timestamp in the same unit as <paramref name="timeoutTicksProvider"/>.</param>
    /// <param name="timeoutTicksProvider">Returns the active safety-timeout window in clock ticks.</param>
    internal LoadingScopeCore(Func<bool> isMainThread, Func<long> clock, Func<long> timeoutTicksProvider)
    {
        _isMainThread = isMainThread;
        _clock = clock;
        _timeoutTicksProvider = timeoutTicksProvider;
    }

    /// <summary>An attempt is open. Safe from any thread.</summary>
    internal bool IsLoading => _isLoading;

    /// <summary>A map scope is open. Safe from any thread.</summary>
    internal bool IsMapLoading => _isMapLoading;

    /// <summary>Open map scopes. Main thread only.</summary>
    internal int MapLeaseCount { get; private set; }

    /// <summary>Open loot-bundle scopes. Main thread only.</summary>
    internal int LootLeaseCount { get; private set; }

    /// <summary>The open attempt, or null. Main thread only.</summary>
    internal LoadingAttempt? Current => _current;

    /// <summary>Raised on the main thread after every state change.</summary>
    internal Action? Changed { get; set; }

    /// <summary>Allows the scope to open attempts.</summary>
    internal void Start()
    {
        _stopped = false;
    }

    /// <summary>Ends the open attempt, drops queued work and refuses new attempts until <see cref="Start"/>. Main thread.</summary>
    internal void Shutdown()
    {
        _stopped = true;
        while (_pending.TryDequeue(out _))
        {
        }

        LoadingAttempt? current = _current;
        if (current != null)
            End(current);
    }

    /// <summary>
    /// Opens an attempt at a matching/reconnect entry point. Returns null off the main thread or while an outer
    /// matching call still owns the root; a finished-but-unended previous attempt is superseded.
    /// </summary>
    internal LoadingAttempt? Begin()
    {
        if (_stopped || !_isMainThread())
            return null;

        // Work queued by worker threads before this call (an old attempt's end, a lease leave) must not land on the new attempt.
        Drain();

        LoadingAttempt? current = _current;
        if (current != null)
        {
            if (!current.Returned)
                return null;
            End(current);
        }

        var attempt = new LoadingAttempt(_clock());
        _current = attempt;
        _isLoading = true;
        NotifyChanged();
        return attempt;
    }

    /// <summary>Opens a map scope inside the open attempt, or returns null.</summary>
    internal LoadingLease? EnterMap() => Enter(isMap: true);

    /// <summary>Opens a loot-bundle scope inside the open attempt, or returns null.</summary>
    internal LoadingLease? EnterLoot() => Enter(isMap: false);

    /// <summary>Closes a scope; callable from any thread.</summary>
    internal void Leave(LoadingLease? lease)
    {
        if (lease != null)
            Dispatch(new Work(WorkKind.Leave, lease: lease));
    }

    /// <summary>The root task finished; a failed or canceled root ends the attempt. Callable from any thread.</summary>
    internal void RootFinished(LoadingAttempt? attempt, bool failed)
    {
        if (attempt != null)
            Dispatch(new Work(WorkKind.RootFinished, attempt: attempt, failed: failed));
    }

    /// <summary>Remembers the first <c>ClientMetricsEvents</c> created in the attempt. Callable from any thread.</summary>
    internal void AttachMetrics(object metrics) => Dispatch(new Work(WorkKind.Metrics, metrics: metrics));

    /// <summary>The attempt's metrics object reported the game started. Callable from any thread.</summary>
    internal void GameStarted(object metrics) => Dispatch(new Work(WorkKind.GameStarted, metrics: metrics));

    /// <summary>Ends the open attempt. Callable from any thread.</summary>
    internal void EndCurrent() => Dispatch(new Work(WorkKind.EndCurrent));

    /// <summary>Drains queued work and closes an attempt that exceeded the timeout. Main thread, allocation-free.</summary>
    internal void Tick()
    {
        Drain();

        LoadingAttempt? current = _current;
        if (current != null && MapLeaseCount == 0 && _clock() - current.TimeoutFrom >= _timeoutTicksProvider())
            End(current);
    }

    private LoadingLease? Enter(bool isMap)
    {
        if (_stopped || !_isMainThread())
            return null;

        Drain();

        LoadingAttempt? attempt = _current;
        if (attempt == null)
            return null;
        if ((isMap ? MapLeaseCount : LootLeaseCount) >= MaxLeasesPerKind)
            return null;

        var lease = new LoadingLease(attempt, isMap);
        _openLeases.Add(lease);
        if (isMap)
        {
            MapLeaseCount++;
        }
        else
        {
            LootLeaseCount++;
            // Refresh the timeout window when loot loading starts (e.g. after a long FIKA lobby wait)
            // while still allowing a wedged loot task to time out eventually.
            attempt.TimeoutFrom = _clock();
        }
        RefreshFlags();
        NotifyChanged();
        return lease;
    }

    private void Dispatch(in Work work)
    {
        if (_isMainThread())
        {
            // Keep FIFO order with work queued from worker threads.
            Drain();
            Process(work);
        }
        else if (!_stopped)
        {
            _pending.Enqueue(work);
        }
    }

    private void Drain()
    {
        while (_pending.TryDequeue(out Work work))
            Process(work);
    }

    private void Process(in Work work)
    {
        switch (work.Kind)
        {
            case WorkKind.RootFinished:
                LoadingAttempt attempt = work.Attempt!;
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
                LoadingAttempt? open = _current;
                if (open != null && open.Metrics == null)
                    open.Metrics = work.Metrics;
                break;
            case WorkKind.GameStarted:
                LoadingAttempt? started = _current;
                if (started != null && ReferenceEquals(started.Metrics, work.Metrics))
                    End(started);
                break;
            case WorkKind.EndCurrent:
                LoadingAttempt? ending = _current;
                if (ending != null)
                    End(ending);
                break;
        }
    }

    private bool CloseLease(LoadingLease lease)
    {
        if (lease.Closed)
            return false;
        lease.Closed = true;
        _openLeases.Remove(lease);
        if (lease.IsMap)
        {
            MapLeaseCount--;
            if (MapLeaseCount == 0)
                lease.Owner.TimeoutFrom = _clock();
        }
        else
        {
            LootLeaseCount--;
        }

        return true;
    }

    private void End(LoadingAttempt attempt)
    {
        if (attempt.Closed)
            return;
        attempt.Closed = true;
        for (int i = _openLeases.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_openLeases[i].Owner, attempt))
                CloseLease(_openLeases[i]);
        }

        if (ReferenceEquals(_current, attempt))
            _current = null;
        RefreshFlags();
        NotifyChanged();
    }

    private void RefreshFlags()
    {
        _isLoading = _current != null;
        _isMapLoading = _current != null && MapLeaseCount > 0;
    }

    private void NotifyChanged() => Changed?.Invoke();
}
