using System;
using Comfort.Common;
using Diz.Jobs;
using EngineFixes.Config;
using EngineFixes.Core;

namespace EngineFixes.Systems;

/// <summary>
/// Lowers EFT's <c>Diz.Jobs.JobScheduler.FrameTicks</c> while a raid runs, ported from FuckThisLoadingScreen. The scheduler
/// re-runs its continuation queue each <c>LateUpdate</c> until <c>FrameTicks / 2</c> has passed, and an async bundle load
/// re-queues its <c>isDone</c> poll on every pass, so a mid-raid bot spawn spins for the whole budget (4 ms at a 120 FPS game
/// limit) for seconds. With a small value the first pass still runs every queued continuation up to the budget, but no
/// further passes follow.
/// </summary>
/// <remarks>
/// Level-triggered from <see cref="Tick"/>: writes only on change, adopts a value EFT wrote over the cap (its
/// <c>SetTargetFrameRate</c> after a frame-limit change) as the new native one, never raises the scheduler above its native
/// value, and restores the native value when the cap ends (switched off, kill switch, raid end, <see cref="Shutdown"/>) unless
/// something else has replaced the cap since. Active only while <see cref="RuntimeGate.InRaid"/>, which EF sets at
/// <c>GameWorld.OnGameStarted</c>, so the loading phase is excluded. Main thread only.
/// </remarks>
internal static class JobBudgetOpt
{
    private static JobBudgetState _state;
    private static bool _wanted;
    private static long _capTicks;

    /// <summary>Recomputes whether the cap is wanted and its size from the settings.</summary>
    public static void Apply()
    {
        long ticks = JobBudgetMath.TicksForBudget(Settings.RaidJobSchedulerBudgetMs.Value);
        _capTicks = ticks;
        _wanted = ticks > 0L
            && !RuntimeGate.DisabledAll
            && Settings.EnableLoadingAndSpawnOpt.Value
            && !RuntimeGate.IsFailed(Settings.EnableLoadingAndSpawnOpt)
            && !RuntimeGate.IsUnavailable(Settings.EnableLoadingAndSpawnOpt)
            && !RuntimeGate.IsFailed(Settings.RaidJobSchedulerBudgetMs)
            && !RuntimeGate.IsUnavailable(Settings.RaidJobSchedulerBudgetMs);
    }

    /// <summary>Applies, follows or removes the cap once per frame. Allocation-free.</summary>
    public static void Tick()
    {
        bool wanted = _wanted && RuntimeGate.InRaid;
        if (!wanted && !_state.Active)
            return;

        try
        {
            if (!Singleton<JobScheduler>.Instantiated)
            {
                _state.Forget();
                return;
            }

            JobScheduler scheduler = Singleton<JobScheduler>.Instance;
            if (scheduler == null)
            {
                _state.Forget();
                return;
            }

            if (_state.Step(wanted, _capTicks, scheduler.FrameTicks, out long write))
                scheduler.FrameTicks = write;
        }
        catch (Exception ex)
        {
            _wanted = false;
            RuntimeGate.Fail(Settings.RaidJobSchedulerBudgetMs, ex, nameof(Tick));
            Release();
        }
    }

    public static void OnRaidEnd() => Release();

    public static void Shutdown()
    {
        _wanted = false;
        Release();
    }

    /// <summary>Writes the native value back unless something else has replaced the cap since, then forgets the cap.</summary>
    private static void Release()
    {
        if (!_state.Active)
            return;

        try
        {
            if (Singleton<JobScheduler>.Instantiated)
            {
                JobScheduler scheduler = Singleton<JobScheduler>.Instance;
                if (scheduler != null && _state.Release(scheduler.FrameTicks, out long write))
                    scheduler.FrameTicks = write;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.RaidJobSchedulerBudgetMs, ex, nameof(Release));
        }
        finally
        {
            _state.Forget();
        }
    }
}
