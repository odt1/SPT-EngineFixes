using System;
using System.Diagnostics;
using System.Reflection;
using BepInEx.Logging;
using Diz.Jobs;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using MonoMod.Cil;

namespace EngineFixes.Systems;

/// <summary>
/// Bounds how long EFT's <c>Diz.Jobs.JobScheduler</c> spins re-running its continuation queue within one frame while a raid
/// runs, ported from FuckThisLoadingScreen (which lowered <c>FrameTicks</c> instead, see remarks).
/// </summary>
/// <remarks>
/// <para>
/// <c>ExecuteContinuations</c> (called once per frame from <c>LateUpdate</c>) runs a <c>ManualUpdate</c> pass and then keeps
/// passing while <c>HasFrameTime &amp;&amp; HasContinuations</c> and <c>HasLoopTicks</c> (<c>FrameTicks / 2</c>, 4 ms at a
/// 120 FPS game limit) hold. An async bundle load polls <c>isDone</c> with <c>await JobScheduler.Yield()</c>, which re-queues
/// the continuation into the next pass of the same frame, so a mid-raid bot spawn spins for the whole loop budget every frame
/// for seconds.
/// </para>
/// <para>
/// This replaces the single <c>HasLoopTicks</c> call that decides whether to start another pass after a pass with a hook that
/// also requires the loop stopwatch to be within the configured spin budget. The first pass, the per-continuation checks
/// inside a pass, <c>FrameTicks</c> and <c>HasFrameTime</c> stay EFT's. Lowering <c>FrameTicks</c> instead is not safe:
/// <c>HasFrameTime</c> is also tested per continuation and is false whenever more than <c>FrameTicks</c> has passed since the
/// last end of frame when <c>LateUpdate</c> runs (in practice always for a 1-2 ms value, because Update, physics and
/// animation run first); it then only opens again once <c>int_1</c> exceeds <c>SlowFrames</c> (6), and the post-pass reset to
/// <c>SlowFrames / 2</c> never reaches the <c>int_1 = 0</c> escape (<c>int_2</c> only grows), so every <c>Yield</c> stalls
/// about four frames.
/// </para>
/// <para>
/// Active only while <see cref="RuntimeGate.InRaid"/>, which EF sets at <c>GameWorld.OnGameStarted</c>, so the loading phase is
/// excluded, and never while EFT's force mode is on. All gates are read live by the hook; <see cref="Apply"/> only publishes the
/// budget. Not installed on Fika Headless, where the half-frame budget is what drives bot spawning. Main thread only.
/// </para>
/// </remarks>
internal static class JobBudgetOpt
{
    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _patched;
    private static bool _matched;

    // Written on the main thread by Apply/Shutdown/a failing hook and read by the hook, which only runs on the main thread.
    private static long _spinTicks;

    private static AccessTools.FieldRef<JobScheduler, Stopwatch>? _loopRef;

    #region Lifecycle

    /// <summary>Installs the call-site replacement in <c>JobScheduler.ExecuteContinuations</c>; vanilla stays when the shape differs.</summary>
    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _log = log;

        try
        {
            Install(harmony);
            _patched = true;
        }
        catch (Exception ex)
        {
            _patched = false;
            RuntimeGate.MarkUnavailable(Settings.RaidJobSchedulerBudgetMs, "disabled: job scheduler target not found");
            log.LogWarning($"[JobBudgetOpt] unavailable, vanilla behavior kept: {ex.Message}");
            return;
        }

        Apply();

        if (Settings.DetailedPatchLogging.Value)
            log.LogInfo($"[JobBudgetOpt] Installed, spin budget {_spinTicks} stopwatch ticks.");
    }

    /// <summary>Recomputes whether the cap is wanted and its size from the settings.</summary>
    public static void Apply()
    {
        bool wanted = _patched
            && !RuntimeGate.IsHeadless
            && Settings.EnableLoadingAndSpawnOpt.Value
            && !RuntimeGate.IsFailed(Settings.EnableLoadingAndSpawnOpt)
            && !RuntimeGate.IsUnavailable(Settings.EnableLoadingAndSpawnOpt)
            && !RuntimeGate.IsFailed(Settings.RaidJobSchedulerBudgetMs)
            && !RuntimeGate.IsUnavailable(Settings.RaidJobSchedulerBudgetMs);

        _spinTicks = wanted
            ? JobBudgetMath.SpinTicksForBudget(Settings.RaidJobSchedulerBudgetMs.Value, Stopwatch.Frequency)
            : 0L;
    }

    /// <summary>Ends the cap. The patched call site stays until the plugin unpatches, and then behaves exactly like vanilla.</summary>
    public static void Shutdown()
    {
        _spinTicks = 0L;
        _initialized = false;
    }

    #endregion

    #region Patch

    private static void Install(Harmony harmony)
    {
        MethodInfo execute = AccessTools.Method(typeof(JobScheduler), nameof(JobScheduler.ExecuteContinuations), Type.EmptyTypes)
            ?? throw new MissingMethodException("void Diz.Jobs.JobScheduler.ExecuteContinuations()");
        if (execute.IsStatic || execute.ReturnType != typeof(void))
            throw new MissingMethodException("void Diz.Jobs.JobScheduler.ExecuteContinuations() shape changed");

        // Resolved up front so a missing member fails Init instead of the first frame.
        _loopRef = AccessTools.FieldRefAccess<JobScheduler, Stopwatch>("_loop");

        _matched = false;
        harmony.Patch(
            execute,
            ilmanipulator: new HarmonyMethod(typeof(JobBudgetOpt), nameof(SpinManipulator)) { priority = Priority.Normal });
        if (!_matched)
            throw new MissingMethodException("JobScheduler.ExecuteContinuations: expected exactly one HasLoopTicks call site");
    }

    /// <summary>Redirects only the single <c>HasLoopTicks</c> call of <c>ExecuteContinuations</c>; any other shape leaves the method untouched.</summary>
    private static void SpinManipulator(ILContext il)
    {
        MethodInfo hook = AccessTools.Method(typeof(JobBudgetOpt), nameof(SpinHasLoopTime));
        _matched = JobBudgetIlPatcher.ReplaceInstanceBoolGetter(
            il, typeof(JobScheduler).FullName!, "get_" + nameof(JobScheduler.HasLoopTicks), hook, expected: 1) == 1;
    }

    #endregion

    #region Hook

    /// <summary>
    /// Replacement for <c>JobScheduler.HasLoopTicks</c> at the loop-continue test of <c>ExecuteContinuations</c>. Runs once
    /// per pass, so it is allocation-free and cheap. Vanilla's answer is never turned from false to true.
    /// </summary>
    private static bool SpinHasLoopTime(JobScheduler scheduler)
    {
        bool native = scheduler.HasLoopTicks;
        long spin = _spinTicks;
        if (!native || spin <= 0L)
            return native;

        try
        {
            bool applies = RuntimeGate.InRaid && !RuntimeGate.DisabledAll && !scheduler.IsForceModeEnabled;
            return JobBudgetMath.SpinHasTime(native, _loopRef!(scheduler).ElapsedTicks, spin, applies);
        }
        catch (Exception ex)
        {
            _spinTicks = 0L;
            RuntimeGate.Fail(Settings.RaidJobSchedulerBudgetMs, ex, nameof(SpinHasLoopTime));
            return native;
        }
    }

    #endregion
}
