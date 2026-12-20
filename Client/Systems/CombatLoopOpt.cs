using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Ballistics;
using EFT.HealthSystem;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Wave 5C managed combat-loop optimizations (Section 9 experimental: <see cref="Settings.OptimizeCombatLoops"/>):
///
/// 1. Dead-bot late updates &amp; event-driven AI <c>FakeCallbackCoroutine</c>
///    (active on Solo, FIKA Host/Peer, and FIKA Headless):
///    - Stops truly dead AI corpses (after <c>Player.OnDead</c> + <c>GameWorld.UnregisterPlayer</c>, or
///      corpse spawned + &gt;= 2 frames fallback) from running <c>Player.LateUpdate</c>,
///      <c>Player.ComplexLateUpdate</c>, and the never-stopped <c>Player.LateFixedUpdateRoutine</c> coroutine.
///    - Replaces AI bots' per-frame polling <c>Player.FakeCallbackCoroutine</c> with a zero-allocation
///      completed enumerator and drains <c>_removeFromHandsCallback</c>/<c>_setInHandsCallback</c>
///      deterministically in <c>Player.OnDead</c> Finalizer (and <c>Player.Dispose</c> if already dead).
///    - Strictly excludes human players (<c>IsYourPlayer</c>), FIKA <c>ObservedPlayer</c> (which runs
///      <c>_observedCorpseCulling.ManualUpdate</c> in <c>LateUpdate</c> after death), and FIKA Revive
///      downed states (<c>IsAlive == false</c> without <c>OnDead</c> or <c>Corpse</c>).
///
/// 2. <c>BasePlayerCulling.CullingStateToggle.ManualUpdate</c> &amp; <c>CheckBallistic</c>:
///    - Short-circuits <c>CheckBallisticState</c> completely when <c>_isVisibleByCulling</c> is already true.
///    - Replaces <c>CheckBallistic</c>'s per-shot <c>Vector3.Angle</c> (<c>Sqrt</c>+<c>Acos</c>) with
///      exact hoisted squared-cosine cone tests (<see cref="CombatLoopPolicy.IsBallisticConeHitAcutePrecomputed"/>).
/// </summary>
internal static class CombatLoopOpt
{
    private sealed class EmptyEnumerator : IEnumerator
    {
        public static readonly EmptyEnumerator Instance = new();
        public object? Current => null;
        public bool MoveNext() => false;
        public void Reset() { }
    }

    // Diagnostic counters (plain increments; all hooks run on the Unity main thread).
    internal static long DeadAiLateUpdatesSkipped;
    internal static long DeadAiComplexLateUpdatesSkipped;
    internal static long DeadAiLateFixedRoutinesStopped;
    internal static long FakeCallbackCoroutinesElided;
    internal static long FakeCallbackDrains;
    internal static long CullingBallisticChecksSkipped;

    private static volatile bool _initialized;
    private static ManualLogSource? _log;

    // FIKA ObservedPlayer runtime type guard (resolved once in Init).
    private static Type? _observedPlayerType;
    private static bool _observedTypeFallback;

    // Avoids double IsSettledDeadAi evaluation when AiLateFixedUpdateRoutine calls ComplexLateUpdate.
    private static bool _suppressComplexLateCheck;

    // 1. Dead-bot lifecycle & event-driven FakeCallbackCoroutine tracking (cleared only on raid end / shutdown,
    //    NEVER in Apply(), so mid-raid toggle-off still drains pending callbacks on bots spawned while ON).
    private static readonly Dictionary<int, int> DeadAiFrames = new(64);
    private static readonly HashSet<int> SettledDeadAiIds = new();
    private static readonly HashSet<int> EventDrivenFakeCallbackBots = new();

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _log = log;
        _observedPlayerType = AccessTools.TypeByName("Fika.Core.Main.Players.ObservedPlayer");
        _observedTypeFallback = RuntimeGate.IsFikaInstalled && _observedPlayerType == null;
        ResetAllState();

        InstallDeadBotPatches(harmony);
        InstallPlayerCullingPatches(harmony);

        _initialized = true;
    }

    public static void Apply()
    {
        // Intentionally preserve DeadAiFrames, SettledDeadAiIds, and EventDrivenFakeCallbackBots
        // so live bots spawned while ON still drain hand callbacks if killed while OFF.
    }

    public static void OnRaidStart()
    {
        // Initial-wave and boss bots (BeforeGameStarted / FIKA Host & Headless InitPlayer) spawn
        // BEFORE GameWorld.OnGameStarted(), so DeadAiFrames / SettledDeadAiIds /
        // EventDrivenFakeCallbackBots are cleared only in OnRaidEnd() / Shutdown().
    }

    public static void OnRaidEnd()
    {
        ResetAllState();
    }

    public static void Shutdown()
    {
        _initialized = false;
        ResetAllState();
        _log = null;
    }

    private static void ResetAllState()
    {
        _suppressComplexLateCheck = false;
        DeadAiFrames.Clear();
        SettledDeadAiIds.Clear();
        EventDrivenFakeCallbackBots.Clear();
    }

    // =========================================================================
    // 1. Dead-bot late/fixed updates & event-driven AI FakeCallbackCoroutine
    // =========================================================================

    private static void InstallDeadBotPatches(Harmony harmony)
    {
        try
        {
            PatchMethod(
                harmony,
                AccessTools.Method(typeof(Player), nameof(Player.OnDead), new[] { typeof(EDamageType) }),
                prefixName: nameof(PlayerOnDeadPrefix),
                finalizerName: nameof(PlayerOnDeadFinalizer),
                context: "Player.OnDead");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(Player), nameof(Player.Dispose), Type.EmptyTypes),
                prefixName: nameof(PlayerDisposePrefix),
                context: "Player.Dispose");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(GameWorld), nameof(GameWorld.UnregisterPlayer), new[] { typeof(IPlayer) }),
                postfixName: nameof(GameWorldUnregisterPlayerPostfix),
                context: "GameWorld.UnregisterPlayer");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(Player), nameof(Player.LateUpdate), Type.EmptyTypes),
                prefixName: nameof(PlayerLateUpdatePrefix),
                context: "Player.LateUpdate");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(Player), nameof(Player.ComplexLateUpdate), new[] { typeof(EUpdateQueue), typeof(float) }),
                prefixName: nameof(PlayerComplexLateUpdatePrefix),
                context: "Player.ComplexLateUpdate");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(Player), nameof(Player.LateFixedUpdateRoutine), Type.EmptyTypes),
                prefixName: nameof(PlayerLateFixedUpdateRoutinePrefix),
                context: "Player.LateFixedUpdateRoutine");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(Player), nameof(Player.FakeCallbackCoroutine), Type.EmptyTypes),
                prefixName: nameof(PlayerFakeCallbackCoroutinePrefix),
                context: "Player.FakeCallbackCoroutine");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(InstallDeadBotPatches));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsObservedPlayer(Player player)
    {
        Type? observedType = _observedPlayerType;
        if (observedType != null)
            return ReferenceEquals(player.GetType(), observedType) || observedType.IsInstanceOfType(player);

        return _observedTypeFallback
            && player.GetType().Name.IndexOf("Observed", StringComparison.Ordinal) >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAiAtInit(Player player)
    {
        if (player.IsYourPlayer || IsObservedPlayer(player))
            return false;

        if (player.IsAI)
            return true;

        // Player.Init(..., bool aiControlled) starts FakeCallbackCoroutine and LateFixedUpdateRoutine
        // BEFORE LocalPlayer.Create / FikaBot.CreateBot assigns AIData, so player.IsAI is still false
        // at that point. Player.Init constructs Speaker with OnDemandOnly = !aiControlled right beforehand.
        BaseSpeaker? speaker = player.Speaker;
        return speaker != null && !speaker.OnDemandOnly;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSettledDeadAi(Player player)
    {
        IHealthController? hc = player.HealthController;
        bool isAlive = hc == null || hc.IsAlive;
        if (isAlive || !player.IsAI || player.IsYourPlayer || IsObservedPlayer(player))
            return false;

        int id = player.GetInstanceID();
        bool isSettledDead = SettledDeadAiIds.Contains(id);
        if (isSettledDead)
        {
            return CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(
                isAi: true,
                isYourPlayer: false,
                isObservedPlayerType: false,
                isSettledDead: true,
                isAlive: false,
                hasCorpse: false,
                isFikaInstalled: RuntimeGate.IsFikaInstalled,
                currentFrame: 0,
                deadFrame: 0);
        }

        bool hasCorpse = player.Corpse != null;
        int deadFrame = DeadAiFrames.TryGetValue(id, out int recordedFrame) ? recordedFrame : -1;
        return CombatLoopPolicy.ShouldSkipDeadAiLateUpdate(
            isAi: true,
            isYourPlayer: false,
            isObservedPlayerType: false,
            isSettledDead: false,
            isAlive: false,
            hasCorpse: hasCorpse,
            isFikaInstalled: RuntimeGate.IsFikaInstalled,
            currentFrame: Time.frameCount,
            deadFrame: deadFrame);
    }

    private static void InvokeFakeCallbacks(Player player)
    {
        Callback? removeCb = player._removeFromHandsCallback;
        if (removeCb != null)
        {
            player._removeFromHandsCallback = null;
            try
            {
                removeCb.Succeed();
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[CombatLoopOpt] _removeFromHandsCallback.Succeed error during death drain: {ex.Message}");
            }
        }

        Callback? setCb = player._setInHandsCallback;
        if (setCb != null)
        {
            player._setInHandsCallback = null;
            try
            {
                setCb.Succeed();
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[CombatLoopOpt] _setInHandsCallback.Succeed error during death drain: {ex.Message}");
            }
        }

        FakeCallbackDrains++;
    }

    private static void PlayerOnDeadPrefix(Player __instance)
    {
        if (!_initialized || __instance == null)
            return;

        try
        {
            // Track true AI deaths even while toggled OFF so mid-raid toggle-ON has the exact death frame.
            if (__instance.IsAI && !__instance.IsYourPlayer && !IsObservedPlayer(__instance))
            {
                DeadAiFrames[__instance.GetInstanceID()] = Time.frameCount;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(PlayerOnDeadPrefix));
        }
    }

    /// <summary>
    /// Runs after <c>Player.OnDead</c> (even if <c>OnDead</c> threw or the feature was toggled OFF mid-raid)
    /// to drain pending hand callbacks for any AI bot whose <c>FakeCallbackCoroutine</c> was elided at spawn.
    /// Never swallows <c>Player.OnDead</c>'s exception.
    /// </summary>
    private static void PlayerOnDeadFinalizer(Player __instance)
    {
        if (!_initialized || __instance == null)
            return;

        try
        {
            int id = __instance.GetInstanceID();
            if (EventDrivenFakeCallbackBots.Remove(id))
            {
                InvokeFakeCallbacks(__instance);
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(PlayerOnDeadFinalizer));
        }
    }

    private static void PlayerDisposePrefix(Player __instance)
    {
        if (!_initialized || __instance == null)
            return;

        try
        {
            int id = __instance.GetInstanceID();
            DeadAiFrames.Remove(id);
            SettledDeadAiIds.Remove(id);
            if (EventDrivenFakeCallbackBots.Remove(id))
            {
                // Vanilla FakeCallbackCoroutine only drains after HealthController.IsAlive becomes false.
                IHealthController? hc = __instance.HealthController;
                if (hc != null && !hc.IsAlive)
                {
                    InvokeFakeCallbacks(__instance);
                }
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(PlayerDisposePrefix));
        }
    }

    private static void GameWorldUnregisterPlayerPostfix(IPlayer? iPlayer)
    {
        if (!_initialized || iPlayer == null)
            return;

        try
        {
            if (iPlayer is Player player
                && player.IsAI
                && !player.IsYourPlayer
                && !IsObservedPlayer(player))
            {
                int id = player.GetInstanceID();
                if (DeadAiFrames.ContainsKey(id))
                {
                    SettledDeadAiIds.Add(id);
                }
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(GameWorldUnregisterPlayerPostfix));
        }
    }

    private static bool PlayerLateUpdatePrefix(Player __instance, bool __runOriginal)
    {
        if (!__runOriginal)
            return false;
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance is null)
            return true;

        try
        {
            if (IsSettledDeadAi(__instance))
            {
                DeadAiLateUpdatesSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(PlayerLateUpdatePrefix));
        }

        return true;
    }

    private static bool PlayerComplexLateUpdatePrefix(Player __instance, bool __runOriginal)
    {
        if (!__runOriginal)
            return false;
        if (_suppressComplexLateCheck || !_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance is null)
            return true;

        try
        {
            if (IsSettledDeadAi(__instance))
            {
                DeadAiComplexLateUpdatesSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(PlayerComplexLateUpdatePrefix));
        }

        return true;
    }

    private static bool PlayerLateFixedUpdateRoutinePrefix(Player __instance, ref IEnumerator __result, bool __runOriginal)
    {
        if (!__runOriginal)
            return false;
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance is null)
            return true;

        try
        {
            if (IsAiAtInit(__instance))
            {
                __result = AiLateFixedUpdateRoutine(__instance);
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(PlayerLateFixedUpdateRoutinePrefix));
        }

        return true;
    }

    private static IEnumerator AiLateFixedUpdateRoutine(Player player)
    {
        WaitForFixedUpdate wait = player._waitForFixedUpdate;
        while (true)
        {
            yield return wait;
            if (player == null)
                yield break;

            try
            {
                if (_initialized && RuntimeGate.GateOptimizeCombatLoops && IsSettledDeadAi(player))
                {
                    DeadAiLateFixedRoutinesStopped++;
                    yield break;
                }
            }
            catch (Exception ex)
            {
                RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(AiLateFixedUpdateRoutine));
            }

            _suppressComplexLateCheck = true;
            try
            {
                player.ComplexLateUpdate(EUpdateQueue.FixedUpdate, Time.fixedUnscaledDeltaTime);
            }
            finally
            {
                _suppressComplexLateCheck = false;
            }
        }
    }

    private static bool PlayerFakeCallbackCoroutinePrefix(Player __instance, ref IEnumerator __result, bool __runOriginal)
    {
        if (!__runOriginal)
            return false;
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance is null)
            return true;

        try
        {
            if (IsAiAtInit(__instance))
            {
                EventDrivenFakeCallbackBots.Add(__instance.GetInstanceID());
                FakeCallbackCoroutinesElided++;
                __result = EmptyEnumerator.Instance;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(PlayerFakeCallbackCoroutinePrefix));
        }

        return true;
    }

    // =========================================================================
    // 2. BasePlayerCulling.CullingStateToggle.ManualUpdate & CheckBallistic
    // =========================================================================

    private static void InstallPlayerCullingPatches(Harmony harmony)
    {
        try
        {
            PatchMethod(
                harmony,
                AccessTools.Method(typeof(BasePlayerCulling.CullingStateToggle), nameof(BasePlayerCulling.CullingStateToggle.ManualUpdate), Type.EmptyTypes),
                prefixName: nameof(CullingManualUpdatePrefix),
                context: "BasePlayerCulling.CullingStateToggle.ManualUpdate");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(BasePlayerCulling.CullingStateToggle), nameof(BasePlayerCulling.CullingStateToggle.CheckBallistic), new[] { typeof(IBallisticsCalculator) }),
                prefixName: nameof(CullingCheckBallisticPrefix),
                context: "BasePlayerCulling.CullingStateToggle.CheckBallistic");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(InstallPlayerCullingPatches));
        }
    }

    private static bool CullingManualUpdatePrefix(BasePlayerCulling.CullingStateToggle __instance, bool __runOriginal)
    {
        if (!__runOriginal)
            return false;
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance == null)
            return true;

        try
        {
            if (!__instance._isVisibleByCulling)
                return true;

            // When already visible by culling, (_isVisibleByCulling || _isVisibleByBallistics) is unconditionally
            // true regardless of CheckBallisticState(). Execute exact vanilla transition and skip the shot scan.
            __instance._isVisibleByBallistics = false;
            if (!__instance._state)
            {
                __instance._state = true;
                __instance._stateChangeTime = Time.time;
                __instance.OnChange?.Invoke(true);
            }

            CullingBallisticChecksSkipped++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(CullingManualUpdatePrefix));
            return true;
        }
    }

    private static bool CullingCheckBallisticPrefix(
        BasePlayerCulling.CullingStateToggle __instance,
        IBallisticsCalculator? ballisticsCalculator,
        ref bool __result,
        bool __runOriginal)
    {
        if (!__runOriginal)
            return false;
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance == null || ballisticsCalculator == null)
            return true;

        try
        {
            int count = ballisticsCalculator.ActiveShotsCount;
            if (count <= 0)
            {
                __result = false;
                return false;
            }

            ObservedCullingObject? cullingObject = __instance._cullingObject;
            EFTHardSettings? hardSettings = EFTHardSettings.Instance;
            if (cullingObject == null || hardSettings == null)
                return true;

            float maxAngle = hardSettings.CULLING_PLAYER_BALLISTICS_ANGLE;
            if (!(maxAngle > 0f))
            {
                __result = false;
                return false;
            }

            Vector3 targetPos = cullingObject.Position;
            float maxDistSqr = __instance._cullingDistanceSqrt;

            if (maxAngle < 90f)
            {
                double cos = Math.Cos((double)maxAngle * (Math.PI / 180.0));
                double cosSq = cos * cos;

                for (int i = 0; i < count; i++)
                {
                    Shot? activeShot = ballisticsCalculator.GetActiveShot(i);
                    if (activeShot == null)
                        continue;

                    Vector3 shotPos = activeShot.CurrentPosition;
                    Vector3 shotDir = activeShot.CurrentDirection;
                    if (CombatLoopPolicy.IsBallisticConeHitAcutePrecomputed(
                        targetPos.x - shotPos.x,
                        targetPos.y - shotPos.y,
                        targetPos.z - shotPos.z,
                        shotDir.x,
                        shotDir.y,
                        shotDir.z,
                        maxDistSqr,
                        cosSq))
                    {
                        __result = true;
                        return false;
                    }
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    Shot? activeShot = ballisticsCalculator.GetActiveShot(i);
                    if (activeShot == null)
                        continue;

                    Vector3 shotPos = activeShot.CurrentPosition;
                    Vector3 shotDir = activeShot.CurrentDirection;
                    if (CombatLoopPolicy.IsBallisticConeHit(
                        targetPos.x - shotPos.x,
                        targetPos.y - shotPos.y,
                        targetPos.z - shotPos.z,
                        shotDir.x,
                        shotDir.y,
                        shotDir.z,
                        maxDistSqr,
                        maxAngle))
                    {
                        __result = true;
                        return false;
                    }
                }
            }

            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(CullingCheckBallisticPrefix));
            return true;
        }
    }

    // =========================================================================
    // Harmony helper
    // =========================================================================

    private static void PatchMethod(
        Harmony harmony,
        MethodBase? target,
        string? prefixName = null,
        string? postfixName = null,
        string? finalizerName = null,
        string? context = null)
    {
        if (target == null)
        {
            _log?.LogWarning($"[CombatLoopOpt] Target method not found: {context ?? "(unknown)"}");
            return;
        }

        HarmonyMethod? prefix = prefixName != null
            ? new HarmonyMethod(AccessTools.Method(typeof(CombatLoopOpt), prefixName))
            : null;
        HarmonyMethod? postfix = postfixName != null
            ? new HarmonyMethod(AccessTools.Method(typeof(CombatLoopOpt), postfixName))
            : null;
        HarmonyMethod? finalizer = finalizerName != null
            ? new HarmonyMethod(AccessTools.Method(typeof(CombatLoopOpt), finalizerName))
            : null;

        harmony.Patch(target, prefix: prefix, postfix: postfix, finalizer: finalizer);

        if (Settings.DetailedPatchLogging.Value)
        {
            _log?.LogInfo($"[CombatLoopOpt] Patched {context ?? target.Name}");
        }
    }
}
