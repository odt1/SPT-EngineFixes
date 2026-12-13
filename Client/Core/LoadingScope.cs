using System;
using System.Diagnostics;

namespace EngineFixes.Core;

/// <summary>
/// State of the raid loading attempt: from the matching/reconnect entry points until the game started, the
/// matching task failed or was canceled, the game session ended, or the safety timeout elapsed. Holds map and
/// loot-bundle leases that the loading effects (priority, frame limit, audio batching, scene scheduling...) key
/// off. No Harmony here; the state machine itself is <see cref="LoadingScopeCore"/>.
/// </summary>
/// <remarks>
/// All mutation happens on the Unity main thread. Hooks that fire on thread-pool continuations enqueue their
/// work; <see cref="Tick"/> and every main-thread entry point drain the queue first. <see cref="IsLoading"/> and
/// <see cref="IsMapLoading"/> are volatile and safe to read from any thread.
/// </remarks>
internal static class LoadingScope
{
    /// <summary>An attempt that never reaches a terminal event is closed after this many seconds.</summary>
    internal const double TimeoutSeconds = 600.0;

    /// <summary>
    /// Extended timeout when FIKA is installed so long ready-lobby waits (WaitForHostToStart /
    /// WaitForOtherPlayersToLoad) do not prematurely close the loading scope before loot and bot spawning begin.
    /// </summary>
    internal const double FikaTimeoutSeconds = 3600.0;

    private static readonly long DefaultTimeoutTicks = (long)(TimeoutSeconds * Stopwatch.Frequency);
    private static readonly long FikaTimeoutTicks = (long)(FikaTimeoutSeconds * Stopwatch.Frequency);

    private static readonly LoadingScopeCore Core = new(
        () => RuntimeGate.IsMainThread,
        Stopwatch.GetTimestamp,
        () => RuntimeGate.IsFikaInstalled ? FikaTimeoutTicks : DefaultTimeoutTicks);

    /// <summary>An attempt is open. Safe from any thread.</summary>
    public static bool IsLoading => Core.IsLoading;

    /// <summary>A map scope (<c>LoadMapAndData</c>) is open. Safe from any thread.</summary>
    public static bool IsMapLoading => Core.IsMapLoading;

    /// <summary>Open map scopes. Main thread only.</summary>
    internal static int MapLeaseCount => Core.MapLeaseCount;

    /// <summary>Open loot-bundle scopes. Main thread only.</summary>
    internal static int LootLeaseCount => Core.LootLeaseCount;

    /// <summary>The open attempt, or null. Main thread only; used to capture scope identity.</summary>
    internal static LoadingAttempt? Current => Core.Current;

    /// <summary>Raised on the main thread after every state change.</summary>
    internal static Action? Changed
    {
        get => Core.Changed;
        set => Core.Changed = value;
    }

    /// <summary>Allows the scope to open attempts. Main thread.</summary>
    internal static void Start() => Core.Start();

    /// <summary>Ends the open attempt, drops queued work and refuses new attempts until <see cref="Start"/>. Main thread.</summary>
    internal static void Shutdown() => Core.Shutdown();

    /// <inheritdoc cref="LoadingScopeCore.Begin"/>
    internal static LoadingAttempt? Begin() => Core.Begin();

    /// <summary>Opens a map scope inside the open attempt, or returns null.</summary>
    internal static LoadingLease? EnterMap() => Core.EnterMap();

    /// <summary>Opens a loot-bundle scope inside the open attempt, or returns null.</summary>
    internal static LoadingLease? EnterLoot() => Core.EnterLoot();

    /// <summary>Closes a scope; callable from any thread.</summary>
    internal static void Leave(LoadingLease? lease) => Core.Leave(lease);

    /// <summary>The root task finished; a failed or canceled root ends the attempt. Callable from any thread.</summary>
    internal static void RootFinished(LoadingAttempt? attempt, bool failed) => Core.RootFinished(attempt, failed);

    /// <summary>Remembers the first <c>ClientMetricsEvents</c> created in the attempt. Callable from any thread.</summary>
    internal static void AttachMetrics(object metrics) => Core.AttachMetrics(metrics);

    /// <summary>The attempt's metrics object reported the game started. Callable from any thread.</summary>
    internal static void GameStarted(object metrics) => Core.GameStarted(metrics);

    /// <summary>Ends the open attempt (the game world started, or the session ended). Callable from any thread.</summary>
    internal static void EndCurrent() => Core.EndCurrent();

    /// <summary>Drains queued work and closes an attempt that exceeded <see cref="TimeoutSeconds"/>. Main thread, allocation-free.</summary>
    internal static void Tick() => Core.Tick();
}
