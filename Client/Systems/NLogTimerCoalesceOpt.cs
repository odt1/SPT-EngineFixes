using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using ThreadingTimer = System.Threading.Timer;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using NLog.Targets.Wrappers;

namespace EngineFixes.Systems;

/// <summary>
/// Coalesces NLog AsyncTargetWrapper lazy-writer timer arming (25 ms batch due time instead of 1 ms)
/// while keeping TimeToSleepBetweenBatches == 1 so idle targets stay on-demand (0 wakeups/sec).
/// Active on both Client and FIKA Headless; fully thread-safe across arbitrary logging threads.
/// </summary>
internal static class NLogTimerCoalesceOpt
{
    private const int BatchDelayMs = 25;

    private sealed class WrapperState
    {
        public int Armed;
    }

    internal static long TimersArmed;
    internal static long CoalescedCalls;

    private static readonly object TrackedSync = new();
    private static readonly List<WeakReference<AsyncTargetWrapper>> TrackedWrappers = new(48);

    private static volatile bool _initialized;
    private static ManualLogSource? _log;
    private static ConditionalWeakTable<AsyncTargetWrapper, WrapperState> _states = new();
    private static AccessTools.FieldRef<AsyncTargetWrapper, object?>? _timerLockRef;
    private static AccessTools.FieldRef<AsyncTargetWrapper, ThreadingTimer?>? _lazyWriterTimerRef;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _log = log;

        try
        {
            Type wrapperType = typeof(AsyncTargetWrapper);
            MethodInfo? mStart = AccessTools.Method(wrapperType, "StartLazyWriterTimer", Type.EmptyTypes);
            MethodInfo? mProcess = AccessTools.Method(wrapperType, "ProcessPendingEvents", new[] { typeof(object) });
            MethodInfo? mStop = AccessTools.Method(wrapperType, "StopLazyWriterThread", Type.EmptyTypes);
            MethodInfo? mInit = AccessTools.Method(wrapperType, "InitializeTarget", Type.EmptyTypes);
            FieldInfo? fTimerLock = AccessTools.Field(wrapperType, "_timerLockObject");
            FieldInfo? fLazyTimer = AccessTools.Field(wrapperType, "_lazyWriterTimer");

            if (mStart == null || mProcess == null || mStop == null || mInit == null
                || fTimerLock == null || fLazyTimer == null
                || fLazyTimer.FieldType != typeof(ThreadingTimer))
            {
                RuntimeGate.MarkUnavailable(Settings.CoalesceAsyncLogTimers, "NLog AsyncTargetWrapper members missing");
                return;
            }

            _timerLockRef = AccessTools.FieldRefAccess<AsyncTargetWrapper, object?>("_timerLockObject");
            _lazyWriterTimerRef = AccessTools.FieldRefAccess<AsyncTargetWrapper, ThreadingTimer?>("_lazyWriterTimer");

            MethodInfo? pStart = AccessTools.Method(typeof(NLogTimerCoalesceOpt), nameof(StartLazyWriterTimerPrefix));
            MethodInfo? pProcess = AccessTools.Method(typeof(NLogTimerCoalesceOpt), nameof(ProcessPendingEventsPrefix));
            MethodInfo? pStop = AccessTools.Method(typeof(NLogTimerCoalesceOpt), nameof(StopLazyWriterThreadPostfix));
            MethodInfo? pInit = AccessTools.Method(typeof(NLogTimerCoalesceOpt), nameof(InitializeTargetPrefix));
            if (pStart == null || pProcess == null || pStop == null || pInit == null)
            {
                RuntimeGate.MarkUnavailable(Settings.CoalesceAsyncLogTimers, "NLog hook methods missing");
                return;
            }

            harmony.Patch(mStart, prefix: new HarmonyMethod(pStart));
            harmony.Patch(mProcess, prefix: new HarmonyMethod(pProcess));
            harmony.Patch(mStop, postfix: new HarmonyMethod(pStop));
            harmony.Patch(mInit, prefix: new HarmonyMethod(pInit));

            _initialized = true;

            if (Settings.DetailedPatchLogging.Value)
                log.LogInfo($"[NLogTimerCoalesceOpt] Initialized NLog AsyncTargetWrapper timer coalescing ({BatchDelayMs} ms batch window).");
        }
        catch (Exception ex)
        {
            _timerLockRef = null;
            _lazyWriterTimerRef = null;
            RuntimeGate.MarkUnavailable(Settings.CoalesceAsyncLogTimers, ex.Message);
        }
    }

    public static void Apply()
    {
        if (!_initialized)
            return;

        if (!RuntimeGate.GateCoalesceAsyncLogTimers)
        {
            FlushArmedTimersToVanilla();
        }
    }

    public static void OnApplicationQuit() => FlushArmedTimersToVanilla();

    public static void Shutdown()
    {
        _initialized = false;
        FlushArmedTimersToVanilla();

        lock (TrackedSync)
        {
            TrackedWrappers.Clear();
        }

        _states = new ConditionalWeakTable<AsyncTargetWrapper, WrapperState>();
        _timerLockRef = null;
        _lazyWriterTimerRef = null;
        _log = null;
    }

    private static WrapperState GetOrRegisterState(AsyncTargetWrapper wrapper)
    {
        if (_states.TryGetValue(wrapper, out WrapperState? existing))
            return existing;

        bool created = false;
        WrapperState state = _states.GetValue(wrapper, _ =>
        {
            created = true;
            return new WrapperState();
        });

        if (created)
        {
            lock (TrackedSync)
            {
                for (int i = TrackedWrappers.Count - 1; i >= 0; i--)
                {
                    if (!TrackedWrappers[i].TryGetTarget(out _))
                        TrackedWrappers.RemoveAt(i);
                }
                TrackedWrappers.Add(new WeakReference<AsyncTargetWrapper>(wrapper));
            }
        }

        return state;
    }

    private static void FlushArmedTimersToVanilla()
    {
        var timerLockRef = _timerLockRef;
        var lazyTimerRef = _lazyWriterTimerRef;
        if (timerLockRef == null || lazyTimerRef == null)
            return;

        List<AsyncTargetWrapper>? live = null;
        lock (TrackedSync)
        {
            for (int i = TrackedWrappers.Count - 1; i >= 0; i--)
            {
                if (TrackedWrappers[i].TryGetTarget(out AsyncTargetWrapper? w) && w != null)
                {
                    live ??= new List<AsyncTargetWrapper>(TrackedWrappers.Count);
                    live.Add(w);
                }
                else
                {
                    TrackedWrappers.RemoveAt(i);
                }
            }
        }

        if (live == null)
            return;

        for (int i = 0; i < live.Count; i++)
        {
            AsyncTargetWrapper wrapper = live[i];
            if (!_states.TryGetValue(wrapper, out WrapperState? st))
                continue;

            if (Interlocked.Exchange(ref st.Armed, 0) == 0)
                continue;

            try
            {
                object? timerLock = timerLockRef(wrapper);
                if (timerLock == null)
                    continue;

                lock (timerLock)
                {
                    ThreadingTimer? timer = lazyTimerRef(wrapper);
                    if (timer != null)
                    {
                        timer.Change(1, -1);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // Target closed concurrently; CloseTarget flushes synchronously.
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[NLogTimerCoalesceOpt] Error restoring timer to 1 ms: {ex.Message}");
            }
        }
    }

    private static bool StartLazyWriterTimerPrefix(AsyncTargetWrapper? __instance)
    {
        if (!_initialized || __instance == null)
            return true;

        if (!RuntimeGate.GateCoalesceAsyncLogTimers)
        {
            if (_states.TryGetValue(__instance, out WrapperState? offState))
                Volatile.Write(ref offState.Armed, 0);
            return true;
        }

        var timerLockRef = _timerLockRef;
        var lazyTimerRef = _lazyWriterTimerRef;
        if (timerLockRef == null || lazyTimerRef == null)
            return true;

        try
        {
            // Never alter polling wrappers (> 1 ms) and never change TimeToSleepBetweenBatches itself.
            if (__instance.TimeToSleepBetweenBatches > 1)
                return true;

            WrapperState state = GetOrRegisterState(__instance);
            if (Volatile.Read(ref state.Armed) != 0)
            {
                Interlocked.Increment(ref CoalescedCalls);
                return false;
            }

            object? timerLock = timerLockRef(__instance);
            if (timerLock == null)
                return true;

            lock (timerLock)
            {
                ThreadingTimer? timer = lazyTimerRef(__instance);
                if (timer == null)
                    return false;

                if (Interlocked.CompareExchange(ref state.Armed, 1, 0) == 0)
                {
                    try
                    {
                        timer.Change(BatchDelayMs, -1);
                        Interlocked.Increment(ref TimersArmed);
                    }
                    catch (ObjectDisposedException)
                    {
                        Volatile.Write(ref state.Armed, 0);
                        return false;
                    }
                    catch
                    {
                        Volatile.Write(ref state.Armed, 0);
                        throw;
                    }
                }
                else
                {
                    Interlocked.Increment(ref CoalescedCalls);
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.CoalesceAsyncLogTimers, ex, "AsyncTargetWrapper.StartLazyWriterTimer");
            return true;
        }
    }

    private static void ProcessPendingEventsPrefix(AsyncTargetWrapper? __instance)
    {
        if (__instance == null)
            return;

        // Always clear Armed BEFORE ProcessPendingEvents acquires _writeLockObject and dequeues
        // so concurrent writes racing with DequeueBatch either drain in this batch or re-arm cleanly.
        if (_states.TryGetValue(__instance, out WrapperState? state))
            Volatile.Write(ref state.Armed, 0);
    }

    private static void StopLazyWriterThreadPostfix(AsyncTargetWrapper? __instance)
    {
        if (__instance == null)
            return;

        if (_states.TryGetValue(__instance, out WrapperState? state))
            Volatile.Write(ref state.Armed, 0);
    }

    private static void InitializeTargetPrefix(AsyncTargetWrapper? __instance)
    {
        if (__instance == null)
            return;

        if (_states.TryGetValue(__instance, out WrapperState? state))
            Volatile.Write(ref state.Armed, 0);
    }
}
