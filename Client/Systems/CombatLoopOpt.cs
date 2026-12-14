using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Audio.ReverbSubsystem;
using Audio.SpatialSystem;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Ballistics;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Wave 5C managed combat-loop optimizations (Section 9 experimental: <see cref="Settings.OptimizeCombatLoops"/>):
///
/// 1. Dead-bot late/fixed updates &amp; event-driven AI <c>FakeCallbackCoroutine</c>
///    (active on Solo, FIKA Host/Peer, and FIKA Headless):
///    - Stops truly dead AI corpses (after <c>Player.OnDead</c> + <c>GameWorld.UnregisterPlayer</c>, or
///      corpse spawned + &gt;= 2 frames fallback) from running <c>Player.LateUpdate</c>,
///      <c>Player.ComplexLateUpdate</c>, <c>Player.FixedUpdate</c>, and the never-stopped
///      <c>Player.LateFixedUpdateRoutine</c> coroutine.
///    - Replaces AI bots' per-frame polling <c>Player.FakeCallbackCoroutine</c> with a zero-allocation
///      completed enumerator and drains <c>_removeFromHandsCallback</c>/<c>_setInHandsCallback</c>
///      deterministically in <c>Player.OnDead</c> Finalizer (and <c>Player.Dispose</c> if already dead).
///    - Strictly excludes human players (<c>IsYourPlayer</c>), FIKA <c>ObservedPlayer</c> (which runs
///      <c>_observedCorpseCulling.ManualUpdate</c> in <c>LateUpdate</c> after death), and FIKA Revive
///      downed states (<c>IsAlive == false</c> without <c>OnDead</c> or <c>Corpse</c>).
///
/// 2. <c>MetaXRAudioSource</c> &amp; <c>MetaXRAudioSourceExperimentalFeatures</c> dirty-parameter cache
///    (CLIENT ONLY - skipped entirely when <see cref="RuntimeGate.IsHeadless"/> is true):
///    - Caches the last pushed spatializer parameters per source and skips redundant native FMOD
///      <c>AudioSource.SetSpatializerFloat</c> / <c>spatialize</c> writes and dead <c>wasPlaying_</c>
///      reads when unchanged, invalidating cleanly on <c>Init</c>, <c>SetActive</c>, <c>SetParameters</c>,
///      <c>BetterSource.OnDisable</c>/<c>OnEnable</c>/<c>Release</c> (including <c>SuperSource</c> and
///      <c>SuperSourceDistant</c> secondary spatializers), and any external <c>AudioSource.spatialize</c> flip.
///
/// 3. <c>EFT.SpringMagazineVisual.UpdateCartridgesActiveState</c> dirty-count check:
///    - Preserves vanilla's 2-frame parity cadence and skips unchanged per-cartridge loops via a weak
///      per-instance cache invalidated on <c>InitializeVisualOnStart</c>, <c>FillAmmoObjectsOnStart</c>,
///      <c>Reset</c>, and <c>ReturnVisualPartsToPool</c>.
///
/// 4. <c>BasePlayerCulling.CullingStateToggle.ManualUpdate</c> &amp; <c>CheckBallistic</c>:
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

    private readonly struct MetaXrCoreState
    {
        public readonly AudioSource Source;
        public readonly bool Spatialize;
        public readonly bool EnableSpatialization;
        public readonly float GainBoostDb;
        public readonly bool EnableAcoustics;
        public readonly float ReverbSendDb;

        public MetaXrCoreState(
            AudioSource source,
            bool spatialize,
            bool enableSpatialization,
            float gainBoostDb,
            bool enableAcoustics,
            float reverbSendDb)
        {
            Source = source;
            Spatialize = spatialize;
            EnableSpatialization = enableSpatialization;
            GainBoostDb = gainBoostDb;
            EnableAcoustics = enableAcoustics;
            ReverbSendDb = reverbSendDb;
        }
    }

    private readonly struct MetaXrExpState
    {
        public readonly AudioSource Source;
        public readonly int ExpInstanceId;
        public readonly bool LastSpatialize;
        public readonly float HrtfIntensity;
        public readonly float VolumetricRadius;
        public readonly float EarlyReflectionsSendDb;
        public readonly float ReverbReach;
        public readonly float OcclusionIntensity;
        public readonly float DirectivityIntensity;
        public readonly int DirectivityPattern;
        public readonly bool DirectSoundEnabled;

        public MetaXrExpState(
            AudioSource source,
            int expInstanceId,
            bool lastSpatialize,
            float hrtfIntensity,
            float volumetricRadius,
            float earlyReflectionsSendDb,
            float reverbReach,
            float occlusionIntensity,
            float directivityIntensity,
            int directivityPattern,
            bool directSoundEnabled)
        {
            Source = source;
            ExpInstanceId = expInstanceId;
            LastSpatialize = lastSpatialize;
            HrtfIntensity = hrtfIntensity;
            VolumetricRadius = volumetricRadius;
            EarlyReflectionsSendDb = earlyReflectionsSendDb;
            ReverbReach = reverbReach;
            OcclusionIntensity = occlusionIntensity;
            DirectivityIntensity = directivityIntensity;
            DirectivityPattern = directivityPattern;
            DirectSoundEnabled = directSoundEnabled;
        }
    }

    private sealed class SpringMagState
    {
        public bool Valid;
        public int Count;
        public Magazine? Magazine;
        public AmmoActivenessData[]? Cartridges;
    }

    // Diagnostic counters (plain increments; all hooks run on the Unity main thread).
    internal static long DeadAiLateUpdatesSkipped;
    internal static long DeadAiComplexLateUpdatesSkipped;
    internal static long DeadAiFixedUpdatesSkipped;
    internal static long DeadAiLateFixedRoutinesStopped;
    internal static long FakeCallbackCoroutinesElided;
    internal static long FakeCallbackDrains;
    internal static long MetaXrCoreSkipped;
    internal static long MetaXrExpSkipped;
    internal static long SpringMagUpdatesSkipped;
    internal static long CullingBallisticChecksSkipped;

    private static volatile bool _initialized;
    private static ManualLogSource? _log;

    // FIKA ObservedPlayer runtime type guard (resolved once in Init).
    private static Type? _observedPlayerType;
    private static bool _observedTypeFallback;

    // 1. Dead-bot lifecycle & event-driven FakeCallbackCoroutine tracking (cleared only on raid end / shutdown,
    //    NEVER in Apply(), so mid-raid toggle-off still drains pending callbacks on bots spawned while ON).
    private static readonly Dictionary<int, int> DeadAiFrames = new(64);
    private static readonly HashSet<int> SettledDeadAiIds = new();
    private static readonly HashSet<int> EventDrivenFakeCallbackBots = new();

    // 2. MetaXRAudioSource / MetaXRAudioSourceExperimentalFeatures dirty caches & private field accessors.
    private static readonly Dictionary<int, MetaXrCoreState> CoreAudioCache = new(128);
    private static readonly Dictionary<int, MetaXrExpState> ExpAudioCache = new(128);

    private static AccessTools.FieldRef<MetaXRAudioSource, AudioSource>? _coreSourceRef;
    private static AccessTools.FieldRef<MetaXRAudioSource, bool>? _coreInitializedRef;
    private static AccessTools.FieldRef<MetaXRAudioSource, bool>? _coreEnableSpatializationRef;
    private static AccessTools.FieldRef<MetaXRAudioSource, float>? _coreGainBoostDbRef;
    private static AccessTools.FieldRef<MetaXRAudioSource, bool>? _coreEnableAcousticsRef;
    private static AccessTools.FieldRef<MetaXRAudioSource, float>? _coreReverbSendDbRef;

    private static AccessTools.FieldRef<MetaXRAudioSourceExperimentalFeatures, AudioSource>? _expSourceRef;
    private static AccessTools.FieldRef<MetaXRAudioSourceExperimentalFeatures, bool>? _expInitializedRef;
    private static AccessTools.FieldRef<MetaXRAudioSourceExperimentalFeatures, float>? _expHrtfIntensityRef;
    private static AccessTools.FieldRef<MetaXRAudioSourceExperimentalFeatures, float>? _expVolumetricRadiusRef;
    private static AccessTools.FieldRef<MetaXRAudioSourceExperimentalFeatures, float>? _expEarlyReflectionsSendDbRef;
    private static AccessTools.FieldRef<MetaXRAudioSourceExperimentalFeatures, float>? _expReverbReachRef;
    private static AccessTools.FieldRef<MetaXRAudioSourceExperimentalFeatures, float>? _expOcclusionIntensityRef;
    private static AccessTools.FieldRef<MetaXRAudioSourceExperimentalFeatures, float>? _expDirectivityIntensityRef;
    private static AccessTools.FieldRef<MetaXRAudioSourceExperimentalFeatures, MetaXRAudioSourceExperimentalFeatures.DirectivityPatternType>? _expDirectivityPatternRef;
    private static AccessTools.FieldRef<MetaXRAudioSourceExperimentalFeatures, bool>? _expDirectSoundEnabledRef;

    // 3. Weak per-SpringMagazineVisual dirty-count cache (SpringMagazineVisual is a plain C# class, not UnityEngine.Object).
    private static ConditionalWeakTable<SpringMagazineVisual, SpringMagState> _springMagStates = new();

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _log = log;
        _observedPlayerType = AccessTools.TypeByName("Fika.Core.Main.Players.ObservedPlayer");
        _observedTypeFallback = RuntimeGate.IsFikaInstalled && _observedPlayerType == null;
        ResetAllState();

        InstallDeadBotPatches(harmony);

        if (!RuntimeGate.IsHeadless)
        {
            InstallMetaXrAudioPatches(harmony);
        }

        InstallSpringMagazinePatches(harmony);
        InstallPlayerCullingPatches(harmony);

        _initialized = true;
    }

    public static void Apply()
    {
        // Clear dirty-value caches so toggling ON/OFF mid-raid forces an immediate re-sync.
        // Intentionally preserve DeadAiFrames, SettledDeadAiIds, and EventDrivenFakeCallbackBots
        // so live bots spawned while ON still drain hand callbacks if killed while OFF.
        ClearDirtyCaches();
    }

    public static void OnRaidStart()
    {
        // Only clear per-frame dirty caches on OnGameStarted(). Initial-wave and boss bots
        // (BeforeGameStarted / FIKA Host & Headless InitPlayer) spawn BEFORE GameWorld.OnGameStarted(),
        // so wiping DeadAiFrames / SettledDeadAiIds / EventDrivenFakeCallbackBots here would orphan
        // their elided FakeCallbackCoroutine entries. Those sets are cleared in OnRaidEnd() / Shutdown().
        ClearDirtyCaches();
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

    private static void ClearDirtyCaches()
    {
        CoreAudioCache.Clear();
        ExpAudioCache.Clear();
        _springMagStates = new ConditionalWeakTable<SpringMagazineVisual, SpringMagState>();
    }

    private static void ResetAllState()
    {
        ClearDirtyCaches();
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
                AccessTools.Method(typeof(Player), nameof(Player.FixedUpdate), Type.EmptyTypes),
                prefixName: nameof(PlayerFixedUpdatePrefix),
                context: "Player.FixedUpdate");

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

    private static bool PlayerLateUpdatePrefix(Player __instance)
    {
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance == null)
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

    private static bool PlayerComplexLateUpdatePrefix(Player __instance)
    {
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance == null)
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

    private static bool PlayerFixedUpdatePrefix(Player __instance)
    {
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance == null)
            return true;

        try
        {
            if (IsSettledDeadAi(__instance))
            {
                DeadAiFixedUpdatesSkipped++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(PlayerFixedUpdatePrefix));
        }

        return true;
    }

    private static bool PlayerLateFixedUpdateRoutinePrefix(Player __instance, ref IEnumerator __result)
    {
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance == null)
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

            player.ComplexLateUpdate(EUpdateQueue.FixedUpdate, Time.fixedUnscaledDeltaTime);
        }
    }

    private static bool PlayerFakeCallbackCoroutinePrefix(Player __instance, ref IEnumerator __result)
    {
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance == null)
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
    // 2. MetaXRAudioSource & MetaXRAudioSourceExperimentalFeatures dirty-cache
    //    (CLIENT ONLY - skipped on FIKA Headless)
    // =========================================================================

    private static void InstallMetaXrAudioPatches(Harmony harmony)
    {
        try
        {
            _coreSourceRef = AccessTools.FieldRefAccess<MetaXRAudioSource, AudioSource>("source_");
            _coreInitializedRef = AccessTools.FieldRefAccess<MetaXRAudioSource, bool>("_initialized");
            _coreEnableSpatializationRef = AccessTools.FieldRefAccess<MetaXRAudioSource, bool>("enableSpatialization");
            _coreGainBoostDbRef = AccessTools.FieldRefAccess<MetaXRAudioSource, float>("gainBoostDb");
            _coreEnableAcousticsRef = AccessTools.FieldRefAccess<MetaXRAudioSource, bool>("enableAcoustics");
            _coreReverbSendDbRef = AccessTools.FieldRefAccess<MetaXRAudioSource, float>("reverbSendDb");

            _expSourceRef = AccessTools.FieldRefAccess<MetaXRAudioSourceExperimentalFeatures, AudioSource>("source_");
            _expInitializedRef = AccessTools.FieldRefAccess<MetaXRAudioSourceExperimentalFeatures, bool>("_initialized");
            _expHrtfIntensityRef = AccessTools.FieldRefAccess<MetaXRAudioSourceExperimentalFeatures, float>("hrtfIntensity");
            _expVolumetricRadiusRef = AccessTools.FieldRefAccess<MetaXRAudioSourceExperimentalFeatures, float>("volumetricRadius");
            _expEarlyReflectionsSendDbRef = AccessTools.FieldRefAccess<MetaXRAudioSourceExperimentalFeatures, float>("earlyReflectionsSendDb");
            _expReverbReachRef = AccessTools.FieldRefAccess<MetaXRAudioSourceExperimentalFeatures, float>("reverbReach");
            _expOcclusionIntensityRef = AccessTools.FieldRefAccess<MetaXRAudioSourceExperimentalFeatures, float>("occlusionIntensity");
            _expDirectivityIntensityRef = AccessTools.FieldRefAccess<MetaXRAudioSourceExperimentalFeatures, float>("directivityIntensity");
            _expDirectivityPatternRef = AccessTools.FieldRefAccess<MetaXRAudioSourceExperimentalFeatures, MetaXRAudioSourceExperimentalFeatures.DirectivityPatternType>("directivityPattern");
            _expDirectSoundEnabledRef = AccessTools.FieldRefAccess<MetaXRAudioSourceExperimentalFeatures, bool>("directSoundEnabled");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(MetaXRAudioSource), nameof(MetaXRAudioSource.ManualUpdate), Type.EmptyTypes),
                prefixName: nameof(MetaXrCoreManualUpdatePrefix),
                context: "MetaXRAudioSource.ManualUpdate");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(MetaXRAudioSource), nameof(MetaXRAudioSource.Init), Type.EmptyTypes),
                postfixName: nameof(MetaXrCoreInitPostfix),
                context: "MetaXRAudioSource.Init");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(MetaXRAudioSourceExperimentalFeatures), nameof(MetaXRAudioSourceExperimentalFeatures.ManualUpdate), Type.EmptyTypes),
                prefixName: nameof(MetaXrExpManualUpdatePrefix),
                context: "MetaXRAudioSourceExperimentalFeatures.ManualUpdate");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(MetaXRAudioSourceExperimentalFeatures), nameof(MetaXRAudioSourceExperimentalFeatures.Init), Type.EmptyTypes),
                postfixName: nameof(MetaXrExpInitPostfix),
                context: "MetaXRAudioSourceExperimentalFeatures.Init");

            PatchMethod(
                harmony,
                AccessTools.PropertySetter(typeof(MetaSpatialAudioSource), nameof(MetaSpatialAudioSource.EnableSpatialization)),
                postfixName: nameof(MetaSpatialSetEnableSpatializationPostfix),
                context: "MetaSpatialAudioSource.set_EnableSpatialization");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(MetaSpatialAudioSource), nameof(MetaSpatialAudioSource.SetActive), new[] { typeof(bool) }),
                postfixName: nameof(MetaSpatialSetActivePostfix),
                context: "MetaSpatialAudioSource.SetActive");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(MetaSpatialAudioSource), nameof(MetaSpatialAudioSource.SetParameters), new[] { typeof(AudioGroupPreset) }),
                postfixName: nameof(MetaSpatialSetParametersPostfix),
                context: "MetaSpatialAudioSource.SetParameters");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(BetterSource), nameof(BetterSource.OnDisable), Type.EmptyTypes),
                postfixName: nameof(BetterSourceInvalidatePostfix),
                context: "BetterSource.OnDisable");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(BetterSource), nameof(BetterSource.OnEnable), Type.EmptyTypes),
                postfixName: nameof(BetterSourceInvalidatePostfix),
                context: "BetterSource.OnEnable");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(BetterSource), nameof(BetterSource.Release), Type.EmptyTypes),
                postfixName: nameof(BetterSourceInvalidatePostfix),
                context: "BetterSource.Release");
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[CombatLoopOpt] MetaXR spatial audio cache skipped: {ex.Message}");
        }
    }

    private static void InvalidateMetaSpatialSource(MetaSpatialAudioSource? ms)
    {
        if ((object?)ms == null)
            return;

        MetaXRAudioSource? core = ms._metaXRAudioSource;
        if ((object?)core != null)
        {
            CoreAudioCache.Remove(core.GetInstanceID());
            if (_coreSourceRef != null)
            {
                AudioSource? coreSrc = _coreSourceRef(core);
                if ((object?)coreSrc != null)
                    ExpAudioCache.Remove(coreSrc.GetInstanceID());
            }
        }

        MetaXRAudioSourceExperimentalFeatures? exp = ms._metaXRAudioSourceExperimental;
        if ((object?)exp != null && _expSourceRef != null)
        {
            AudioSource? expSrc = _expSourceRef(exp);
            if ((object?)expSrc != null)
                ExpAudioCache.Remove(expSrc.GetInstanceID());
        }
    }

    private static void InvalidateBetterSource(BetterSource? source)
    {
        if ((object?)source == null)
            return;

        if (source.Spatializer is MetaSpatialAudioSource ms)
            InvalidateMetaSpatialSource(ms);

        if (source is SuperSource ss)
        {
            if (ss._secondSourceSpatializer is MetaSpatialAudioSource ms2)
                InvalidateMetaSpatialSource(ms2);

            if (ss is ReverbSuperSource rss)
            {
                if (rss._spatializerA is MetaSpatialAudioSource rmsA)
                    InvalidateMetaSpatialSource(rmsA);
                if (rss._spatializerB is MetaSpatialAudioSource rmsB)
                    InvalidateMetaSpatialSource(rmsB);
            }
        }
        else if (source is SuperSourceDistant ssd && ssd._secondSourceSpatializer is MetaSpatialAudioSource ms3)
        {
            InvalidateMetaSpatialSource(ms3);
        }
        else if (source is ReverbSimpleSource rSimple && rSimple._spatializer is MetaSpatialAudioSource rmsSimple)
        {
            InvalidateMetaSpatialSource(rmsSimple);
        }
    }

    private static void MetaSpatialSetEnableSpatializationPostfix(MetaSpatialAudioSource __instance)
    {
        if (!_initialized || (object?)__instance == null)
            return;

        try
        {
            // Intra-frame spatialize true -> false -> true toggles (e.g. BetterSource.PlayScheduled)
            // destroy and recreate the native FMOD spatializer DSP; force re-push on next ManualUpdate.
            InvalidateMetaSpatialSource(__instance);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(MetaSpatialSetEnableSpatializationPostfix));
        }
    }

    private static void MetaXrCoreInitPostfix(MetaXRAudioSource __instance)
    {
        if (!_initialized || (object?)__instance == null)
            return;

        try
        {
            CoreAudioCache.Remove(__instance.GetInstanceID());
            if (_coreSourceRef != null)
            {
                AudioSource? src = _coreSourceRef(__instance);
                if ((object?)src != null)
                    ExpAudioCache.Remove(src.GetInstanceID());
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(MetaXrCoreInitPostfix));
        }
    }

    private static void MetaXrExpInitPostfix(MetaXRAudioSourceExperimentalFeatures __instance)
    {
        if (!_initialized || (object?)__instance == null)
            return;

        try
        {
            if (_expSourceRef != null)
            {
                AudioSource? src = _expSourceRef(__instance);
                if ((object?)src != null)
                    ExpAudioCache.Remove(src.GetInstanceID());
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(MetaXrExpInitPostfix));
        }
    }

    private static void MetaSpatialSetActivePostfix(MetaSpatialAudioSource __instance)
    {
        if (!_initialized)
            return;

        try
        {
            InvalidateMetaSpatialSource(__instance);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(MetaSpatialSetActivePostfix));
        }
    }

    private static void MetaSpatialSetParametersPostfix(MetaSpatialAudioSource __instance)
    {
        if (!_initialized)
            return;

        try
        {
            InvalidateMetaSpatialSource(__instance);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(MetaSpatialSetParametersPostfix));
        }
    }

    private static void BetterSourceInvalidatePostfix(BetterSource __instance)
    {
        if (!_initialized)
            return;

        try
        {
            InvalidateBetterSource(__instance);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(BetterSourceInvalidatePostfix));
        }
    }

    private static bool MetaXrCoreManualUpdatePrefix(MetaXRAudioSource __instance)
    {
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance == null)
            return true;

        try
        {
            if (!__instance.enabled || !__instance.gameObject.activeInHierarchy)
            {
                if (!__instance.gameObject.activeInHierarchy)
                    CoreAudioCache.Remove(__instance.GetInstanceID());
                return false;
            }

            int id = __instance.GetInstanceID();
            if (!_coreInitializedRef!(__instance))
            {
                CoreAudioCache.Remove(id);
                return true;
            }

            AudioSource? src = _coreSourceRef!(__instance);
            if (src == null)
            {
                CoreAudioCache.Remove(id);
                return false;
            }

            bool currentSpatialize = src.spatialize;
            bool enableSpatialization = _coreEnableSpatializationRef!(__instance);
            float gainBoostDb = _coreGainBoostDbRef!(__instance);
            bool enableAcoustics = _coreEnableAcousticsRef!(__instance);
            float reverbSendDb = _coreReverbSendDbRef!(__instance);

            bool hasCached = CoreAudioCache.TryGetValue(id, out MetaXrCoreState cached);
            if (hasCached
                && ReferenceEquals(cached.Source, src)
                && cached.Spatialize == currentSpatialize
                && CombatLoopPolicy.MetaXrCoreParamsEqual(
                    cached.EnableSpatialization, cached.GainBoostDb, cached.EnableAcoustics, cached.ReverbSendDb,
                    enableSpatialization, gainBoostDb, enableAcoustics, reverbSendDb))
            {
                MetaXrCoreSkipped++;
                return false;
            }

            // Whenever AudioSource.spatialize changed externally or is about to flip (potentially recreating
            // the FMOD spatializer DSP), invalidate the sibling ExperimentalFeatures cache for this AudioSource.
            if (!hasCached
                || !ReferenceEquals(cached.Source, src)
                || cached.Spatialize != currentSpatialize
                || currentSpatialize != enableSpatialization)
            {
                ExpAudioCache.Remove(src.GetInstanceID());
            }

            src.spatialize = enableSpatialization;
            src.SetSpatializerFloat(0, gainBoostDb);
            src.SetSpatializerFloat(5, enableAcoustics ? 0f : 1f);
            src.SetSpatializerFloat(11, reverbSendDb);

            CoreAudioCache[id] = new MetaXrCoreState(
                src,
                enableSpatialization,
                enableSpatialization,
                gainBoostDb,
                enableAcoustics,
                reverbSendDb);

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(MetaXrCoreManualUpdatePrefix));
            return true;
        }
    }

    private static bool MetaXrExpManualUpdatePrefix(MetaXRAudioSourceExperimentalFeatures __instance)
    {
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance == null)
            return true;

        try
        {
            if (!__instance.enabled || !__instance.gameObject.activeInHierarchy)
            {
                if (!__instance.gameObject.activeInHierarchy && _expSourceRef != null)
                {
                    AudioSource? inactiveSrc = _expSourceRef(__instance);
                    if ((object?)inactiveSrc != null)
                        ExpAudioCache.Remove(inactiveSrc.GetInstanceID());
                }
                return false;
            }

            if (!_expInitializedRef!(__instance))
            {
                AudioSource? initSrc = _expSourceRef!(__instance);
                if ((object?)initSrc != null)
                    ExpAudioCache.Remove(initSrc.GetInstanceID());
                return true;
            }

            AudioSource? src = _expSourceRef!(__instance);
            if (src == null)
                return false;

            int srcId = src.GetInstanceID();
            int expId = __instance.GetInstanceID();
            bool currentSpatialize = src.spatialize;

            float hrtfIntensity = _expHrtfIntensityRef!(__instance);
            float volumetricRadius = _expVolumetricRadiusRef!(__instance);
            float earlyReflectionsSendDb = _expEarlyReflectionsSendDbRef!(__instance);
            float reverbReach = _expReverbReachRef!(__instance);
            float occlusionIntensity = _expOcclusionIntensityRef!(__instance);
            float directivityIntensity = _expDirectivityIntensityRef!(__instance);
            int directivityPattern = (int)_expDirectivityPatternRef!(__instance);
            bool directSoundEnabled = _expDirectSoundEnabledRef!(__instance);

            if (ExpAudioCache.TryGetValue(srcId, out MetaXrExpState cached)
                && cached.ExpInstanceId == expId
                && ReferenceEquals(cached.Source, src)
                && cached.LastSpatialize == currentSpatialize
                && CombatLoopPolicy.MetaXrExpParamsEqual(
                    cached.HrtfIntensity, cached.VolumetricRadius, cached.EarlyReflectionsSendDb, cached.ReverbReach,
                    cached.OcclusionIntensity, cached.DirectivityIntensity, cached.DirectivityPattern, cached.DirectSoundEnabled,
                    hrtfIntensity, volumetricRadius, earlyReflectionsSendDb, reverbReach,
                    occlusionIntensity, directivityIntensity, directivityPattern, directSoundEnabled))
            {
                MetaXrExpSkipped++;
                return false;
            }

            src.SetSpatializerFloat(9, hrtfIntensity);
            src.SetSpatializerFloat(13, directivityIntensity);
            src.SetSpatializerFloat(4, volumetricRadius);
            src.SetSpatializerFloat(10, earlyReflectionsSendDb);
            src.SetSpatializerFloat(
                12,
                directivityPattern == (int)MetaXRAudioSourceExperimentalFeatures.DirectivityPatternType.None ? 0f : 1f);
            src.SetSpatializerFloat(15, reverbReach);
            src.SetSpatializerFloat(16, directSoundEnabled ? 1f : 0f);
            src.SetSpatializerFloat(17, occlusionIntensity);

            ExpAudioCache[srcId] = new MetaXrExpState(
                src,
                expId,
                currentSpatialize,
                hrtfIntensity,
                volumetricRadius,
                earlyReflectionsSendDb,
                reverbReach,
                occlusionIntensity,
                directivityIntensity,
                directivityPattern,
                directSoundEnabled);

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(MetaXrExpManualUpdatePrefix));
            return true;
        }
    }

    // =========================================================================
    // 3. EFT.SpringMagazineVisual.UpdateCartridgesActiveState dirty-count check
    // =========================================================================

    private static void InstallSpringMagazinePatches(Harmony harmony)
    {
        try
        {
            PatchMethod(
                harmony,
                AccessTools.Method(typeof(SpringMagazineVisual), nameof(SpringMagazineVisual.UpdateCartridgesActiveState), Type.EmptyTypes),
                prefixName: nameof(SpringMagUpdateCartridgesPrefix),
                postfixName: nameof(SpringMagUpdateCartridgesPostfix),
                context: "SpringMagazineVisual.UpdateCartridgesActiveState");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(SpringMagazineVisual), nameof(SpringMagazineVisual.InitializeVisualOnStart), Type.EmptyTypes),
                postfixName: nameof(SpringMagInvalidatePostfix),
                context: "SpringMagazineVisual.InitializeVisualOnStart");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(SpringMagazineVisual), nameof(SpringMagazineVisual.FillAmmoObjectsOnStart), Type.EmptyTypes),
                postfixName: nameof(SpringMagInvalidatePostfix),
                context: "SpringMagazineVisual.FillAmmoObjectsOnStart");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(SpringMagazineVisual), nameof(SpringMagazineVisual.Reset), Type.EmptyTypes),
                postfixName: nameof(SpringMagInvalidatePostfix),
                context: "SpringMagazineVisual.Reset");

            PatchMethod(
                harmony,
                AccessTools.Method(typeof(SpringMagazineVisual), nameof(SpringMagazineVisual.ReturnVisualPartsToPool), Type.EmptyTypes),
                postfixName: nameof(SpringMagInvalidatePostfix),
                context: "SpringMagazineVisual.ReturnVisualPartsToPool");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(InstallSpringMagazinePatches));
        }
    }

    private static void SpringMagInvalidatePostfix(SpringMagazineVisual __instance)
    {
        if (!_initialized || __instance == null)
            return;

        try
        {
            if (_springMagStates.TryGetValue(__instance, out SpringMagState state))
            {
                state.Valid = false;
                state.Magazine = null;
                state.Cartridges = null;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(SpringMagInvalidatePostfix));
        }
    }

    private static bool SpringMagUpdateCartridgesPrefix(SpringMagazineVisual __instance)
    {
        if (!_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance == null)
            return true;

        try
        {
            // Exact vanilla 2-frame parity cadence; do not update cache on skipped parity frames.
            if (Time.frameCount % 2 != __instance._evenOrNotEvenUpdate)
                return false;

            Magazine? mag = __instance._magazine;
            AmmoActivenessData[]? cartridges = __instance._cartridgesTransforms;
            if (mag == null || cartridges == null)
                return true;

            int count = mag.Count;
            if (_springMagStates.TryGetValue(__instance, out SpringMagState state)
                && state.Valid
                && CombatLoopPolicy.ShouldSkipSpringMagUpdate(
                    count,
                    state.Count,
                    ReferenceEquals(mag, state.Magazine),
                    ReferenceEquals(cartridges, state.Cartridges)))
            {
                SpringMagUpdatesSkipped++;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(SpringMagUpdateCartridgesPrefix));
            return true;
        }
    }

    private static void SpringMagUpdateCartridgesPostfix(SpringMagazineVisual __instance, bool __runOriginal)
    {
        if (!__runOriginal || !_initialized || !RuntimeGate.GateOptimizeCombatLoops || __instance == null)
            return;

        try
        {
            Magazine? mag = __instance._magazine;
            AmmoActivenessData[]? cartridges = __instance._cartridgesTransforms;
            if (mag == null || cartridges == null)
                return;

            if (!_springMagStates.TryGetValue(__instance, out SpringMagState state))
            {
                state = new SpringMagState();
                _springMagStates.Add(__instance, state);
            }

            state.Valid = true;
            state.Count = mag.Count;
            state.Magazine = mag;
            state.Cartridges = cartridges;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeCombatLoops, ex, nameof(SpringMagUpdateCartridgesPostfix));
        }
    }

    // =========================================================================
    // 4. BasePlayerCulling.CullingStateToggle.ManualUpdate & CheckBallistic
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

    private static bool CullingManualUpdatePrefix(BasePlayerCulling.CullingStateToggle __instance)
    {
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
        ref bool __result)
    {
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
