using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using EFT.CameraControl;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Wave 3 per-bot core loop optimizations (Section 9 experimental):
///
/// 1. SkipDeadMovementRaycast (SimpleCharacterController.Move IL manipulator):
///    Replaces the single downward Physics.Raycast whose result is only OR'd into private
///    _isAbsoluteGrounded (read solely by unused TryToStepUp -> FindSomethingToStepUp with zero
///    callers) with a live-toggleable helper returning false when enabled. Active on Solo, FIKA,
///    and FIKA Headless.
///
/// 2. OptimizeMuzzleUpdates (skipped entirely on FIKA Headless):
///    a. MuzzleManager.ManualUpdate prefix: skips idle per-frame MuzzleFume.UpdateValues()
///       Transform.get_position calls on weapons beyond a staggered 20 m / 22 m hysteresis radius
///       (10 m safety margin above vanilla's 10 m visible / 2 m invisible fume emission cutoff),
///       while always running vanilla during active shots (even when _tAfterEnd was latched from
///       a prior shot) and for weapons without active fume arrays.
///    b. Systems.Effects.Effects.UpdateMBOITIndoorAttenuation() prefix: deduplicates the global
///       MBOIT muzzle indoor-attenuation update from once per weapon (~58x/frame) to once per
///       frame while leaving MuzzleManager.ManualLateUpdate's per-weapon LateUpdateLights intact.
///
/// 3. OptimizeStationaryTriggerSearch (TriggerColliderSearcher.Core..ctor IL manipulator):
///    Replaces the single Core.Search() call in Core..ctor (avoiding 14-byte Core.Search Mono
///    JIT inlining) with an optimized search coroutine that skips redundant O(N*M) exit/enter
///    diff passes on stationary entities whose _hits buffer has already been processed (still
///    firing PerformStay every frame and matching vanilla's exact multi-exit semantics) and
///    skips unused 10-second Stopwatch QPC syscalls on _defaultCore (preserving _hoboCore's
///    time-breaker verbatim). Active on Solo, FIKA, and FIKA Headless.
/// </summary>
internal static class BotCoreOpt
{
    // 20 m enter-near / 22 m exit-far hysteresis (10 m safety buffer outside vanilla's 10 m fume radius).
    internal const float MuzzleFumeNearDistance = 20f;
    internal const float MuzzleFumeFarDistance = 22f;
    internal const float MuzzleFumeNearSqrDist = MuzzleFumeNearDistance * MuzzleFumeNearDistance;
    internal const float MuzzleFumeFarSqrDist = MuzzleFumeFarDistance * MuzzleFumeFarDistance;
    internal const float MuzzleCamTeleportSqrDist = 25f * 25f;
    internal const int MuzzleStaggerMask = 7;
    internal const int MuzzleStaggerPeriod = 8;

    // _defaultCore initializes _coroutineTimeBreakerInterval = (long)(9999f * 10000f) = 99,990,000 ticks (~10 s).
    // _hoboCore initializes _coroutineTimeBreakerInterval = (long)(0.5f * 10000f) = 5,000 ticks (0.5 ms).
    internal const long DefaultCoreStopwatchSkipTicks = 10_000_000L; // 1.0 s in 100 ns ticks

    private sealed class MuzzleFumeState
    {
        public int StaggerSlot;
        public int LastCheckFrame = -1;
        public int LastTeleportGen;
        public bool NearCamera = true;
    }

    internal static long DeadRaycastsSkipped;
    internal static long MuzzleUpdatesSkipped;
    internal static long MuzzleIndoorChecksSkipped;
    internal static long StationaryTriggerDiffsSkipped;
    internal static long DefaultTriggerStopwatchSkipped;

    private static volatile bool _initialized;
    private static ManualLogSource? _log;
    private static bool _deadRaycastMatched;
    private static bool _triggerSearchMatched;

    // Wave 3B per-frame camera cache and weak per-MuzzleManager state (zero UnityEngine.Object refs held).
    private static ConditionalWeakTable<MuzzleManager, MuzzleFumeState> _muzzleStates = new();
    private static int _muzzleCamFrame = -1;
    private static bool _muzzleCamValid;
    private static Vector3 _muzzleCamPos;
    private static bool _hasPrevMuzzleCamPos;
    private static Vector3 _prevMuzzleCamPos;
    private static int _muzzleCamTeleportGen;

    // Wave 3B-2 per-frame dedup for Systems.Effects.Effects.UpdateMBOITIndoorAttenuation().
    private static int _lastIndoorAttenuationFrame = -1;
    private static int _lastIndoorAttenuationInstanceHash;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _log = log;
        ResetCaches();

        InstallDeadMovementRaycastPatch(harmony);

        if (!RuntimeGate.IsHeadless)
        {
            InstallMuzzlePatches(harmony);
        }

        InstallTriggerSearcherPatch(harmony);

        _initialized = true;
    }

    public static void Apply()
    {
        // Invalidate per-frame caches so live F12 toggles take effect cleanly on the next frame.
        _muzzleCamFrame = -1;
        _lastIndoorAttenuationFrame = -1;
        _lastIndoorAttenuationInstanceHash = 0;
    }

    public static void OnRaidStart()
    {
        ResetCaches();
    }

    public static void OnRaidEnd()
    {
        ResetCaches();
    }

    public static void Shutdown()
    {
        _initialized = false;
        _deadRaycastMatched = false;
        _triggerSearchMatched = false;
        ResetCaches();
        _log = null;
    }

    private static void ResetCaches()
    {
        _muzzleStates = new ConditionalWeakTable<MuzzleManager, MuzzleFumeState>();
        _muzzleCamFrame = -1;
        _muzzleCamValid = false;
        _muzzleCamPos = Vector3.zero;
        _hasPrevMuzzleCamPos = false;
        _prevMuzzleCamPos = Vector3.zero;
        _muzzleCamTeleportGen = 0;
        _lastIndoorAttenuationFrame = -1;
        _lastIndoorAttenuationInstanceHash = 0;
    }

    // -------------------------------------------------------------------------
    // Wave 3A: SimpleCharacterController.Move dead _isAbsoluteGrounded raycast
    // -------------------------------------------------------------------------

    private static void InstallDeadMovementRaycastPatch(Harmony harmony)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(
                typeof(SimpleCharacterController),
                nameof(SimpleCharacterController.Move),
                new[] { typeof(Vector3), typeof(float) });
            if (target == null)
            {
                RuntimeGate.MarkUnavailable(Settings.SkipDeadMovementRaycast, "disabled: SimpleCharacterController.Move not found");
                return;
            }

            _deadRaycastMatched = false;
            bool installed = ManipulatorInstaller.Patch(
                harmony,
                target,
                typeof(BotCoreOpt),
                nameof(SimpleCharacterControllerMoveManipulator),
                () => _deadRaycastMatched);

            if (!installed)
            {
                RuntimeGate.MarkUnavailable(Settings.SkipDeadMovementRaycast, "disabled: SimpleCharacterController.Move IL mismatch");
                _log?.LogWarning("[BotCoreOpt] SimpleCharacterController.Move IL did not match expected _isAbsoluteGrounded raycast shape; skipped.");
            }
            else if (Settings.DetailedPatchLogging.Value)
            {
                _log?.LogInfo("[BotCoreOpt] Installed SimpleCharacterController.Move dead ground raycast IL manipulator.");
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.SkipDeadMovementRaycast, ex, "SimpleCharacterController.Move");
        }
    }

    private static void SimpleCharacterControllerMoveManipulator(ILContext il)
    {
        _deadRaycastMatched = false;
        MethodInfo? replacement = AccessTools.DeclaredMethod(typeof(BotCoreOpt), nameof(DeadGroundRaycastHelper));
        if (replacement == null)
            return;

        var instrs = il.Instrs;
        int totalRaycastCalls = 0;
        Instruction? anchoredCall = null;

        for (int i = 0; i < instrs.Count; i++)
        {
            Instruction ins = instrs[i];
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                && ins.Operand is MethodReference mr
                && IsPhysicsRaycast5(mr))
            {
                totalRaycastCalls++;
                if (FeedsAbsoluteGroundedStore(instrs, i))
                {
                    anchoredCall = ins;
                }
            }
        }

        if (totalRaycastCalls != 1 || anchoredCall == null)
            return;

        anchoredCall.OpCode = OpCodes.Call;
        anchoredCall.Operand = il.Import(replacement);
        _deadRaycastMatched = true;
    }

    private static bool IsPhysicsRaycast5(MethodReference mr)
    {
        if (mr.HasThis || mr.Name != "Raycast" || mr.DeclaringType == null)
            return false;
        if (!string.Equals(mr.DeclaringType.FullName, "UnityEngine.Physics", StringComparison.Ordinal))
            return false;
        if (mr.Parameters.Count != 5 || !string.Equals(mr.ReturnType.FullName, "System.Boolean", StringComparison.Ordinal))
            return false;

        return string.Equals(mr.Parameters[0].ParameterType.FullName, "UnityEngine.Vector3", StringComparison.Ordinal)
            && string.Equals(mr.Parameters[1].ParameterType.FullName, "UnityEngine.Vector3", StringComparison.Ordinal)
            && string.Equals(mr.Parameters[2].ParameterType.FullName, "System.Single", StringComparison.Ordinal)
            && string.Equals(mr.Parameters[3].ParameterType.FullName, "System.Int32", StringComparison.Ordinal)
            && string.Equals(mr.Parameters[4].ParameterType.FullName, "UnityEngine.QueryTriggerInteraction", StringComparison.Ordinal);
    }

    private static bool FeedsAbsoluteGroundedStore(Mono.Collections.Generic.Collection<Instruction> instrs, int callIndex)
    {
        int limit = Math.Min(instrs.Count - 1, callIndex + 10);
        for (int j = callIndex + 1; j <= limit; j++)
        {
            Instruction cur = instrs[j];
            FlowControl fc = cur.OpCode.FlowControl;
            if (fc == FlowControl.Branch || fc == FlowControl.Cond_Branch || fc == FlowControl.Return || fc == FlowControl.Throw)
                return false;

            if (cur.OpCode == OpCodes.Stfld
                && cur.Operand is FieldReference fr
                && string.Equals(fr.Name, "_isAbsoluteGrounded", StringComparison.Ordinal)
                && fr.DeclaringType != null
                && string.Equals(fr.DeclaringType.FullName, "SimpleCharacterController", StringComparison.Ordinal))
            {
                return j > callIndex + 1 && instrs[j - 1].OpCode == OpCodes.Or;
            }
        }

        return false;
    }

    private static bool DeadGroundRaycastHelper(
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        int layerMask,
        QueryTriggerInteraction queryTriggerInteraction)
    {
        if (_initialized && RuntimeGate.GateSkipDeadMovementRaycast)
        {
            DeadRaycastsSkipped++;
            return false;
        }

        return Physics.Raycast(origin, direction, maxDistance, layerMask, queryTriggerInteraction);
    }

    // -------------------------------------------------------------------------
    // Wave 3B: MuzzleManager far-fume gate + 58x UpdateMBOITIndoorAttenuation dedup
    // -------------------------------------------------------------------------

    private static void InstallMuzzlePatches(Harmony harmony)
    {
        try
        {
            int installed = 0;

            MethodInfo? manualUpdate = AccessTools.Method(typeof(MuzzleManager), nameof(MuzzleManager.ManualUpdate), Type.EmptyTypes);
            MethodInfo? manualUpdatePrefix = AccessTools.DeclaredMethod(typeof(BotCoreOpt), nameof(MuzzleManagerManualUpdatePrefix));
            if (manualUpdate != null && manualUpdatePrefix != null)
            {
                harmony.Patch(manualUpdate, prefix: new HarmonyMethod(manualUpdatePrefix));
                installed++;
            }
            else
            {
                _log?.LogWarning("[BotCoreOpt] MuzzleManager.ManualUpdate not found, skipping far-fume gate.");
            }

            MethodInfo? indoorAtten = AccessTools.Method(
                typeof(global::Systems.Effects.Effects),
                nameof(global::Systems.Effects.Effects.UpdateMBOITIndoorAttenuation),
                Type.EmptyTypes);
            MethodInfo? indoorAttenPrefix = AccessTools.DeclaredMethod(typeof(BotCoreOpt), nameof(EffectsUpdateMboitIndoorPrefix));
            if (indoorAtten != null && indoorAttenPrefix != null)
            {
                harmony.Patch(indoorAtten, prefix: new HarmonyMethod(indoorAttenPrefix));
                installed++;
            }
            else
            {
                _log?.LogWarning("[BotCoreOpt] Effects.UpdateMBOITIndoorAttenuation() not found, skipping 58x dedup.");
            }

            if (installed == 0)
            {
                RuntimeGate.MarkUnavailable(Settings.OptimizeMuzzleUpdates, "disabled: muzzle targets not found");
            }
            else if (Settings.DetailedPatchLogging.Value)
            {
                _log?.LogInfo($"[BotCoreOpt] Installed {installed} muzzle optimization hooks.");
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeMuzzleUpdates, ex, "MuzzlePatches");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool EvaluateMuzzleNear(float sqrDist, bool wasNear)
    {
        if (float.IsNaN(sqrDist))
            return true;
        return wasNear
            ? sqrDist <= MuzzleFumeFarSqrDist
            : sqrDist <= MuzzleFumeNearSqrDist;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ShouldRefreshMuzzleDistance(int frame, int staggerSlot, int lastCheckFrame)
    {
        return lastCheckFrame < 0
            || ((frame + staggerSlot) & MuzzleStaggerMask) == 0
            || (uint)(frame - lastCheckFrame) >= (uint)MuzzleStaggerPeriod;
    }

    private static bool TryGetReferenceCameraPosition(out Vector3 camPos)
    {
        if (CameraCullTracker.IsMultiCameraSuspended)
        {
            camPos = Vector3.zero;
            return false;
        }

        bool found = false;
        camPos = Vector3.zero;

        if (CameraManager.Exist)
        {
            Camera? main = CameraManager.Instance?.Camera;
            if (CameraCullTracker.IsActiveCamera(main))
            {
                camPos = main!.transform.position;
                found = true;
            }
        }

        if (!found)
        {
            Camera? fallback = Camera.main;
            if (CameraCullTracker.IsActiveCamera(fallback))
            {
                camPos = fallback!.transform.position;
                found = true;
            }
        }

        if (!found)
            return false;

        if (_hasPrevMuzzleCamPos)
        {
            float dx = camPos.x - _prevMuzzleCamPos.x;
            float dy = camPos.y - _prevMuzzleCamPos.y;
            float dz = camPos.z - _prevMuzzleCamPos.z;
            float sqrDist = dx * dx + dy * dy + dz * dz;
            if (sqrDist > MuzzleCamTeleportSqrDist || float.IsNaN(sqrDist))
            {
                _muzzleCamTeleportGen++;
            }
        }

        _prevMuzzleCamPos = camPos;
        _hasPrevMuzzleCamPos = true;
        return true;
    }

    private static bool MuzzleManagerManualUpdatePrefix(MuzzleManager __instance, bool __runOriginal)
    {
        if (!__runOriginal || !_initialized || !RuntimeGate.GateOptimizeMuzzleUpdates || __instance is null)
            return true;

        try
        {
            // Shot() updates _nextTime without resetting _tAfterEnd, so we must check BOTH _tAfterEnd
            // and the exact vanilla curve time `num > _tMaxAllowedValue` before skipping ManualUpdate().
            float shotLength = __instance.ShotLength;
            if (!__instance._tAfterEnd || shotLength <= 0f)
                return true;

            float t = 1f - (__instance._nextTime - Time.time) / shotLength;
            if (t <= __instance._tMaxAllowedValue)
                return true;

            // Once SetT(num) is idle, ManualUpdate() only calls UpdateMuzzleEffectsValues() over _muzzleFumes.
            MuzzleFume[]? fumes = __instance._muzzleFumes;
            if (fumes == null || fumes.Length == 0)
            {
                MuzzleUpdatesSkipped++;
                return false;
            }

            int frame = Time.frameCount;
            if (_muzzleCamFrame != frame)
            {
                _muzzleCamFrame = frame;
                _muzzleCamValid = TryGetReferenceCameraPosition(out _muzzleCamPos);
            }

            if (!_muzzleCamValid)
                return true;

            if (!_muzzleStates.TryGetValue(__instance, out MuzzleFumeState? state))
            {
                state = new MuzzleFumeState
                {
                    StaggerSlot = RuntimeHelpers.GetHashCode(__instance) & MuzzleStaggerMask,
                    LastCheckFrame = -1,
                    LastTeleportGen = _muzzleCamTeleportGen,
                    NearCamera = true,
                };
                _muzzleStates.Add(__instance, state);
            }

            if (state.LastTeleportGen != _muzzleCamTeleportGen
                || ShouldRefreshMuzzleDistance(frame, state.StaggerSlot, state.LastCheckFrame))
            {
                Transform? tr = __instance.Hierarchy;
                if (!CameraCullTracker.IsUnityAlive(tr))
                    tr = __instance.transform;
                if (!CameraCullTracker.IsUnityAlive(tr))
                {
                    state.NearCamera = true;
                    state.LastTeleportGen = _muzzleCamTeleportGen;
                    return true;
                }

                Vector3 pos = tr!.position;
                float dx = pos.x - _muzzleCamPos.x;
                float dy = pos.y - _muzzleCamPos.y;
                float dz = pos.z - _muzzleCamPos.z;
                float sqrDist = dx * dx + dy * dy + dz * dz;

                state.NearCamera = EvaluateMuzzleNear(sqrDist, state.NearCamera);
                state.LastCheckFrame = frame;
                state.LastTeleportGen = _muzzleCamTeleportGen;
            }

            if (!state.NearCamera)
            {
                MuzzleUpdatesSkipped++;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeMuzzleUpdates, ex, "MuzzleManager.ManualUpdate");
            return true;
        }
    }

    private static bool EffectsUpdateMboitIndoorPrefix(global::Systems.Effects.Effects __instance, bool __runOriginal)
    {
        if (!__runOriginal || !_initialized || !RuntimeGate.GateOptimizeMuzzleUpdates || __instance is null)
            return true;

        try
        {
            int frame = Time.frameCount;
            int instanceHash = RuntimeHelpers.GetHashCode(__instance);
            if (_lastIndoorAttenuationFrame == frame && _lastIndoorAttenuationInstanceHash == instanceHash)
            {
                MuzzleIndoorChecksSkipped++;
                return false;
            }

            _lastIndoorAttenuationFrame = frame;
            _lastIndoorAttenuationInstanceHash = instanceHash;
            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeMuzzleUpdates, ex, "Effects.UpdateMBOITIndoorAttenuation");
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // Wave 3E: TriggerColliderSearcher.Core stationary diff + Stopwatch trim
    // -------------------------------------------------------------------------

    private static void InstallTriggerSearcherPatch(Harmony harmony)
    {
        try
        {
            ConstructorInfo? coreCtor = AccessTools.Constructor(
                typeof(TriggerColliderSearcher.Core),
                new[] { typeof(string), typeof(Collider), typeof(float) });
            if (coreCtor == null)
            {
                RuntimeGate.MarkUnavailable(Settings.OptimizeStationaryTriggerSearch, "disabled: TriggerColliderSearcher.Core..ctor not found");
                return;
            }

            _triggerSearchMatched = false;
            bool installed = ManipulatorInstaller.Patch(
                harmony,
                coreCtor,
                typeof(BotCoreOpt),
                nameof(TriggerCoreCtorManipulator),
                () => _triggerSearchMatched);

            if (!installed)
            {
                RuntimeGate.MarkUnavailable(Settings.OptimizeStationaryTriggerSearch, "disabled: TriggerColliderSearcher.Core..ctor IL mismatch");
                _log?.LogWarning("[BotCoreOpt] TriggerColliderSearcher.Core..ctor IL did not match expected Search() call; skipped.");
            }
            else if (Settings.DetailedPatchLogging.Value)
            {
                _log?.LogInfo("[BotCoreOpt] Installed TriggerColliderSearcher.Core..ctor search worker IL manipulator.");
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeStationaryTriggerSearch, ex, "TriggerColliderSearcher.Core..ctor");
        }
    }

    private static void TriggerCoreCtorManipulator(ILContext il)
    {
        _triggerSearchMatched = false;
        MethodInfo? replacement = AccessTools.DeclaredMethod(typeof(BotCoreOpt), nameof(CreateSearchWorker));
        if (replacement == null)
            return;

        var instrs = il.Instrs;
        int matchCount = 0;
        Instruction? targetInstr = null;

        for (int i = 0; i < instrs.Count; i++)
        {
            Instruction ins = instrs[i];
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                && ins.Operand is MethodReference mr
                && mr.HasThis
                && string.Equals(mr.Name, "Search", StringComparison.Ordinal)
                && mr.Parameters.Count == 0
                && mr.DeclaringType != null
                && string.Equals(mr.DeclaringType.FullName, "TriggerColliderSearcher/Core", StringComparison.Ordinal)
                && string.Equals(mr.ReturnType.FullName, "System.Collections.IEnumerator", StringComparison.Ordinal))
            {
                matchCount++;
                if (i + 1 < instrs.Count
                    && instrs[i + 1].OpCode == OpCodes.Stfld
                    && instrs[i + 1].Operand is FieldReference fr
                    && string.Equals(fr.Name, "_searchWorker", StringComparison.Ordinal))
                {
                    targetInstr = ins;
                }
            }
        }

        if (matchCount != 1 || targetInstr == null)
            return;

        targetInstr.OpCode = OpCodes.Call;
        targetInstr.Operand = il.Import(replacement);
        _triggerSearchMatched = true;
    }

    private static IEnumerator CreateSearchWorker(TriggerColliderSearcher.Core core)
    {
        return OptimizedSearch(core);
    }

    private static IEnumerator OptimizedSearch(TriggerColliderSearcher.Core core)
    {
        var complete = new PhysicsExtensions.Worlds.AwaitMultiWorldsOverlapBoxAsyncData
        {
            Results = core._hits,
            Buffers = core._hitsTempBuffer,
        };
        Vector3 lastPos = Vector3.down;
        PhysicsExtensions.Worlds.AwaitMultiWorldsOverlapBoxAsyncData? asyncData = null;
        bool diffPending = true;

        while (true)
        {
            Bounds bounds = core._boundsGetter();
            Transform? overridePos = core.OverrideTransformPosition;
            Vector3 currentPos = !CameraCullTracker.IsUnityAlive(overridePos)
                ? bounds.center
                : overridePos!.position;

            if (lastPos != currentPos)
            {
                lastPos = currentPos;
                asyncData = PhysicsExtensions.Worlds.OverlapBoxAsync(
                    core._physicsWorldTypeMask,
                    currentPos,
                    bounds.extents,
                    core._hitsTempBuffer,
                    core._collider.transform.rotation,
                    core._castLayerMask,
                    QueryTriggerInteraction.Collide,
                    complete);
                diffPending = true;
            }

            yield return null;

            if (asyncData == null)
                continue;

            while (!asyncData.IsComplete)
            {
                yield return null;
            }

            bool optActive = _initialized && RuntimeGate.GateOptimizeStationaryTriggerSearch;
            if (optActive && !diffPending)
            {
                StationaryTriggerDiffsSkipped++;
                continue;
            }

            int hitCount = asyncData.Count;
            List<Collider> entered = core._enteredColliders;
            int enteredCount = entered.Count;

            if (optActive && hitCount == 0 && enteredCount == 0)
            {
                DefaultTriggerStopwatchSkipped++;
                diffPending = false;
                continue;
            }

            bool useStopwatch = !optActive || core._coroutineTimeBreakerInterval < DefaultCoreStopwatchSkipTicks;
            long elapsedTicks = 0L;
            if (useStopwatch)
            {
                core._stopwatch.Reset();
                core._stopwatch.Start();
                elapsedTicks = core._stopwatch.ElapsedTicks;
            }
            else
            {
                DefaultTriggerStopwatchSkipped++;
            }

            Collider[] hits = core._hits;
            bool anyExited = false;

            for (int i = 0; i < enteredCount; i++)
            {
                if (useStopwatch && elapsedTicks >= core._coroutineTimeBreakerInterval)
                {
                    yield return null;
                    core._stopwatch.Restart();
                    elapsedTicks = 0L;
                }

                Collider collider = entered[i];
                bool stillPresent = false;
                for (int j = 0; j < hitCount; j++)
                {
                    if ((object)hits[j] == (object)collider)
                    {
                        stillPresent = true;
                        break;
                    }
                }

                if (!stillPresent)
                {
                    core.PerformExit(collider, i);
                    enteredCount = entered.Count;
                    anyExited = true;
                }
            }

            for (int i = 0; i < hitCount; i++)
            {
                if (useStopwatch && elapsedTicks >= core._coroutineTimeBreakerInterval)
                {
                    yield return null;
                    core._stopwatch.Restart();
                    elapsedTicks = 0L;
                }

                Collider hitCollider = hits[i];
                bool alreadyEntered = false;
                for (int k = 0; k < enteredCount; k++)
                {
                    if ((object)hitCollider == (object)entered[k])
                    {
                        alreadyEntered = true;
                        break;
                    }
                }

                if (!alreadyEntered)
                {
                    core.PerformEnter(hitCollider);
                    enteredCount = entered.Count;
                }
            }

            if (useStopwatch)
            {
                core._stopwatch.Stop();
            }

            // Preserve vanilla's exact multi-exit semantics: PerformExit removes at index `i` without
            // decrementing `i`, so when any exit occurs, allow one follow-up diff pass before marking
            // the stationary state settled. Once settled, entered == deduplicated hits[0..hitCount-1]
            // until the next OverlapBoxAsync runs.
            diffPending = anyExited;
        }
    }
}
