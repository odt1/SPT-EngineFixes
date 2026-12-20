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
///    Systems.Effects.Effects.UpdateMBOITIndoorAttenuation() prefix: deduplicates the global
///    MBOIT muzzle indoor-attenuation update from once per weapon (~58x/frame) to once per
///    frame while leaving MuzzleManager.ManualLateUpdate's per-weapon LateUpdateLights intact.
///    (MuzzleManager.ManualUpdate itself is left native because Wave 5A FastUnityIcalls makes
///    Transform.get_position a leaf icall, faster than a per-weapon CWT lookup.)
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
    // _defaultCore initializes _coroutineTimeBreakerInterval = (long)(9999f * 10000f) = 99,990,000 ticks (~10 s).
    // _hoboCore initializes _coroutineTimeBreakerInterval = (long)(0.5f * 10000f) = 5,000 ticks (0.5 ms).
    internal const long DefaultCoreStopwatchSkipTicks = 10_000_000L; // 1.0 s in 100 ns ticks

    internal static long DeadRaycastsSkipped;
    internal static long MuzzleIndoorChecksSkipped;
    internal static long StationaryTriggerDiffsSkipped;
    internal static long DefaultTriggerStopwatchSkipped;

    private static volatile bool _initialized;
    private static ManualLogSource? _log;
    private static bool _deadRaycastMatched;
    private static bool _triggerSearchMatched;

    // Wave 3B per-frame dedup for Systems.Effects.Effects.UpdateMBOITIndoorAttenuation().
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
    // Wave 3B: 58x UpdateMBOITIndoorAttenuation dedup
    // -------------------------------------------------------------------------

    private static void InstallMuzzlePatches(Harmony harmony)
    {
        try
        {
            MethodInfo? indoorAtten = AccessTools.Method(
                typeof(global::Systems.Effects.Effects),
                nameof(global::Systems.Effects.Effects.UpdateMBOITIndoorAttenuation),
                Type.EmptyTypes);
            MethodInfo? indoorAttenPrefix = AccessTools.DeclaredMethod(typeof(BotCoreOpt), nameof(EffectsUpdateMboitIndoorPrefix));
            if (indoorAtten != null && indoorAttenPrefix != null)
            {
                harmony.Patch(indoorAtten, prefix: new HarmonyMethod(indoorAttenPrefix));
                if (Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo("[BotCoreOpt] Installed Effects.UpdateMBOITIndoorAttenuation 1x/frame dedup hook.");
            }
            else
            {
                _log?.LogWarning("[BotCoreOpt] Effects.UpdateMBOITIndoorAttenuation() not found, skipping 58x dedup.");
                RuntimeGate.MarkUnavailable(Settings.OptimizeMuzzleUpdates, "disabled: UpdateMBOITIndoorAttenuation not found");
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeMuzzleUpdates, ex, "MuzzlePatches");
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
