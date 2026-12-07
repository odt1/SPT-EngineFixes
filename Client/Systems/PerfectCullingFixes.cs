using System;
using System.Reflection;
using System.Threading;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using Koenigz.PerfectCulling.EFT;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Fixes two vanilla Koenigz.PerfectCulling.EFT visibility glitches on maps such as Shoreline and Reserve:
/// 1. Decouples ScreenDistanceSwitcher's distant-building proxy swap threshold (_lodBias in
///    PerfectCullingCrossSceneSampler.method_3) with a configurable minimum floor (default 2.5) so
///    detailed buildings do not swap prematurely to missing/broken low-poly proxies at Object LOD 2.0
///    without forcing global QualitySettings.lodBias (and regular LODGroup / GPUInstancer triangles) up.
/// 2. Safeguards PerfectCullingAdaptiveGrid cell snapping (RecomputeVisibilityJob.GetNearestOriented)
///    and widens GRID_QUERY_RADIUS slightly (5 m -> 7 m): when leaning against rock/bunker edges causes
///    every LowPolyCollider snap ray to fail or places the camera slightly outside the 5 m cube, keeps
///    the close prior active cell or snaps to the nearest overlap cell instead of clearing _activeCell to null.
///
/// Worker-thread safety: GetNearestOriented runs inside Unity's RecomputeVisibilityJob IJob worker;
/// the postfix reads only volatile RuntimeGate flags, local job parameters, and _activeCell under
/// PerfectCullingCrossSceneSampler.kSetCullingCellLock with zero allocations and zero Unity API calls.
/// </summary>
internal static class PerfectCullingFixes
{
    public static long ActiveCellRetainedCount;
    public static long SnapFallbackCount;

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static volatile float _minScreenSwitcherLodBias;

    public static float EffectiveGridRadius => PerfectCullingCrossSceneSampler.GRID_QUERY_RADIUS;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized || RuntimeGate.IsHeadless)
            return;
        _initialized = true;
        _log = log;
        Interlocked.Exchange(ref ActiveCellRetainedCount, 0L);
        Interlocked.Exchange(ref SnapFallbackCount, 0L);

        try
        {
            MethodInfo? updateStateMethod = AccessTools.Method(
                typeof(PerfectCullingCrossSceneSampler),
                nameof(PerfectCullingCrossSceneSampler.method_3),
                Type.EmptyTypes);
            if (updateStateMethod != null)
            {
                harmony.Patch(
                    updateStateMethod,
                    postfix: new HarmonyMethod(typeof(PerfectCullingFixes), nameof(SamplerUpdateCameraStatePostfix)));
            }
            else
            {
                log.LogWarning("[PerfectCullingFixes] PerfectCullingCrossSceneSampler.method_3 not found; ScreenDistanceSwitcher LOD floor skipped.");
            }

            MethodInfo? getNearestMethod = AccessTools.Method(
                typeof(PerfectCullingCrossSceneSampler.RecomputeVisibilityJob),
                nameof(PerfectCullingCrossSceneSampler.RecomputeVisibilityJob.GetNearestOriented),
                new[]
                {
                    typeof(CullingCellData[]),
                    typeof(int),
                    typeof(Vector3),
                    typeof(int).MakeByRefType()
                });
            if (getNearestMethod != null)
            {
                harmony.Patch(
                    getNearestMethod,
                    postfix: new HarmonyMethod(typeof(PerfectCullingFixes), nameof(GetNearestOrientedPostfix)));
            }
            else
            {
                log.LogWarning("[PerfectCullingFixes] RecomputeVisibilityJob.GetNearestOriented not found; AdaptiveGrid snap fallback skipped.");
            }

            if (Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value)
                log.LogInfo("[PerfectCullingFixes] Initialized ScreenDistanceSwitcher LOD floor and AdaptiveGrid snap-cell fallback.");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPerfectCullingHoles, ex, nameof(Init));
        }
    }

    public static void Apply()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        try
        {
            bool active = RuntimeGate.InRaid && RuntimeGate.GateFixPerfectCullingHoles;
            _minScreenSwitcherLodBias = active ? Settings.MinScreenSwitcherLodBias.Value : 0f;
            PerfectCullingCrossSceneSampler.GRID_QUERY_RADIUS = PerfectCullingMath.ComputeGridQueryRadius(active);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPerfectCullingHoles, ex, nameof(Apply));
        }
    }

    public static void OnRaidStart()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        Interlocked.Exchange(ref ActiveCellRetainedCount, 0L);
        Interlocked.Exchange(ref SnapFallbackCount, 0L);
        Apply();
    }

    public static void OnRaidEnd()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        _minScreenSwitcherLodBias = 0f;
        PerfectCullingCrossSceneSampler.GRID_QUERY_RADIUS = PerfectCullingMath.VanillaGridQueryRadius;
    }

    public static void Shutdown()
    {
        _minScreenSwitcherLodBias = 0f;
        PerfectCullingCrossSceneSampler.GRID_QUERY_RADIUS = PerfectCullingMath.VanillaGridQueryRadius;
        Interlocked.Exchange(ref ActiveCellRetainedCount, 0L);
        Interlocked.Exchange(ref SnapFallbackCount, 0L);
        _log = null;
        _initialized = false;
    }

    private static void SamplerUpdateCameraStatePostfix()
    {
        if (!RuntimeGate.GateFixPerfectCullingHoles)
            return;

        try
        {
            float floor = _minScreenSwitcherLodBias;
            if (floor > 0f)
            {
                PerfectCullingCrossSceneSampler._lodBias = PerfectCullingMath.ComputeEffectiveScreenSwitcherLodBias(
                    PerfectCullingCrossSceneSampler._lodBias,
                    floor);
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPerfectCullingHoles, ex, nameof(SamplerUpdateCameraStatePostfix));
        }
    }

    private static void GetNearestOrientedPostfix(
        CullingCellData[]? buffer,
        int numElementsInBuffer,
        Vector3 point,
        ref int bestCell,
        ref CullingCellData? __result)
    {
        if (__result != null || !RuntimeGate.GateFixPerfectCullingHoles)
            return;

        try
        {
            int count = buffer != null && numElementsInBuffer > 0
                ? Math.Min(numElementsInBuffer, buffer.Length)
                : 0;

            CullingCellData? activeCell;
            object? cellLock = PerfectCullingCrossSceneSampler.kSetCullingCellLock;
            if (cellLock != null)
            {
                lock (cellLock)
                {
                    activeCell = PerfectCullingCrossSceneSampler._activeCell;
                }
            }
            else
            {
                activeCell = PerfectCullingCrossSceneSampler._activeCell;
            }

            if (activeCell != null)
            {
                Vector3 closestActive = activeCell.ClosestPointOriented(point, out bool insideActive);
                float activeSqr = (closestActive - point).sqrMagnitude;
                float retainLimit = count > 0
                    ? PerfectCullingMath.RetainActiveWithOverlapMaxSqrDist
                    : PerfectCullingMath.RetainActiveNoOverlapMaxSqrDist;

                if (insideActive || activeSqr <= retainLimit)
                {
                    __result = activeCell;
                    bestCell = -1;
                    Interlocked.Increment(ref ActiveCellRetainedCount);
                    return;
                }
            }

            if (count <= 0 || buffer == null)
                return;

            int fallbackIdx = -1;
            float bestSqr = PerfectCullingMath.BlockedOverlapFallbackMaxSqrDist;
            for (int i = 0; i < count; i++)
            {
                CullingCellData? cell = buffer[i];
                if (cell == null)
                    continue;

                Vector3 closest = cell.ClosestPointOriented(point, out bool inside);
                if (inside)
                {
                    fallbackIdx = i;
                    break;
                }

                float sqr = (closest - point).sqrMagnitude;
                if (sqr <= bestSqr)
                {
                    bestSqr = sqr;
                    fallbackIdx = i;
                }
            }

            if (fallbackIdx >= 0)
            {
                __result = buffer[fallbackIdx];
                bestCell = fallbackIdx;
                Interlocked.Increment(ref SnapFallbackCount);
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixPerfectCullingHoles, ex, nameof(GetNearestOrientedPostfix));
        }
    }
}
