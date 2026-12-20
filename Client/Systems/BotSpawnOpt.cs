using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using EFT;
using EFT.Game.Spawning;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using MonoMod.Cil;

namespace EngineFixes.Systems;

/// <summary>
/// Removes avoidable waiting and repeated work around bot spawns, ported from FuckThisLoadingScreen
/// (targets SPT 4.1.7+, where <c>SPT.SinglePlayer.Patches.RaidFix.DebugBotDataFileCheckPatch</c>
/// already skips <c>DebugBotData.Load()</c> natively).
/// <list type="number">
/// <item><description><b>Scoped spawn zone lookup</b> (<see cref="Settings.SkipRedundantLoadingWork"/>): while
/// <c>SpawnPointsCollection.CreateFromScene</c> runs <c>FixSpawns</c>, the single whole-map
/// <c>FindUnityObjectsOfType&lt;BotZone&gt;</c> inside <c>SpawnPointMarker.Create(params, GameObject)</c> reuses the zone array
/// that <c>CreateFromScene</c> just discovered, as long as every zone in it is still live. Yields (installs nothing of this
/// part) when The Bot Loading Freeze Fix, which replaces the same call, is loaded.</description></item>
/// <item><description><b>Non-collecting diagnostic memory measurement</b> (<see cref="Settings.SkipRedundantLoadingWork"/>): the
/// two <c>GetTotalAllocatedMemoryGB</c> calls in <c>InGameMemoryManagement.Collect(5)</c> and
/// <c>InGameMemoryManagement.CollectAsync()</c> (which force a full stop-the-world collection solely to log before/after
/// heap size) become <c>GC.GetTotalMemory(false)</c> across cold boot, raid loads, and menu cleanups. EFT's units (MiB) are kept.</description></item>
/// <item><description><b>Single-pass memory cleanup</b> (<see cref="Settings.SinglePassMemoryCleanup"/>), ported from SPT
/// Speedups: the one <c>InGameMemoryManagement.Settings</c> read in <c>Collect(5)</c> only decides whether the "aggressive"
/// second pass (<c>WaitForPendingFinalizers</c> plus another full blocking collection) follows <c>GC.Collect()</c>. It gets a
/// copy with <c>AggressiveGC</c> cleared, so each cleanup collects once; the game's own settings are not changed. Surgically
/// unpatches SPT Speedups' overlapping <c>Collect</c> prefix in <c>Plugin.Start()</c> (leaving Speedups' Hand-in checks active).</description></item>
/// <item><description><b>Bot profile preload delay</b> (<see cref="Settings.RemoveBotSpawnWaits"/>): the single
/// <c>Task.Delay(500)</c> in <c>BotProfileClient.LoadBots</c> becomes 1 ms while a raid loads.</description></item>
/// </list>
/// Every part is gated live and holds no state that outlives its gate.
/// </summary>
internal static class BotSpawnOpt
{
    /// <summary>BepInEx GUID (and Harmony id) of The Bot Loading Freeze Fix 1.1.0, whose spawn zone reuse overlaps the scoped zone lookup.</summary>
    internal const string BotLoadingFreezeFixGuid = "ffloridamann.botloadingfreezefix";

    private sealed class ReconciliationWindow
    {
        public ReconciliationWindow? Previous;
        public bool Closed;

        public void Close()
        {
            if (Closed)
                return;
            Closed = true;
            if (ReferenceEquals(_window, this))
                _window = Previous;
            Previous = null;
        }
    }

    private sealed class ZoneScope
    {
        public ZoneScope? Previous;
        public BotZone[]? Zones;
        public bool Closed;
        public bool Invalidated;

        public void Close()
        {
            if (Closed)
                return;
            Closed = true;
            if (ReferenceEquals(_scope, this))
                _scope = Previous;
            Previous = null;
            Zones = null;
        }
    }

    // Both scopes are synchronous on the main thread and normally close before control returns to Unity.
    [ThreadStatic]
    private static ReconciliationWindow? _window;

    [ThreadStatic]
    private static ZoneScope? _scope;

    // Whether each IL manipulator found its exact expected call site (they run inside harmony.Patch).
    private static volatile bool _markerMatched;
    private static bool _memoryMatched;
    private static bool _memoryAsyncMatched;
    private static bool _cleanupPassMatched;
    private static bool _delayMatched;

    private static Harmony? _harmony;
    private static ManualLogSource? _log;
    private static bool _initialized;

    // Which parts installed (their targets matched the verified signatures).
    private static bool _zonesPatched;
    private static bool _memoryPatched;
    private static bool _memoryAsyncPatched;
    private static bool _cleanupPassPatched;
    private static bool _cleanupPassYielded;
    private static bool _delayPatched;

    // Live gates, recomputed by Apply() and cleared by a failing handler.
    private static volatile bool _zonesOn;
    private static volatile bool _memoryOn;
    private static volatile bool _cleanupPassOn;
    private static volatile bool _delayOn;

    // -------------------------------------------------------------------------
    // Lifecycle
    // -------------------------------------------------------------------------

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _harmony = harmony;
        _log = log;
        _markerMatched = false;
        _memoryMatched = false;
        _memoryAsyncMatched = false;
        _cleanupPassMatched = false;
        _cleanupPassYielded = false;
        _delayMatched = false;

        _zonesPatched = !YieldsSpawnZones() && TryInstall(nameof(InstallSpawnZones), InstallSpawnZones, harmony) && _markerMatched;
        _memoryPatched = TryInstall(nameof(InstallMemoryMeasurement), InstallMemoryMeasurement, harmony) && _memoryMatched;
        _memoryAsyncPatched = TryInstall(nameof(InstallAsyncMemoryMeasurement), InstallAsyncMemoryMeasurement, harmony) && _memoryAsyncMatched;
        _cleanupPassPatched = TryInstall(nameof(InstallSinglePassCleanup), InstallSinglePassCleanup, harmony) && _cleanupPassMatched;
        _delayPatched = TryInstall(nameof(InstallProfileDelay), InstallProfileDelay, harmony) && _delayMatched;

        bool delayUsable = _delayPatched && LoadingFixes.ScopeHooksLive;
        if (!delayUsable)
        {
            string reason = _delayPatched && !LoadingFixes.ScopeHooksLive
                ? "disabled: loading scope hooks unavailable"
                : "disabled: bot spawn wait target not found";
            RuntimeGate.MarkUnavailable(Settings.RemoveBotSpawnWaits, reason);
        }
        if (!_cleanupPassPatched)
            RuntimeGate.MarkUnavailable(Settings.SinglePassMemoryCleanup, "disabled: memory cleanup target not found");

        Apply();

        if (Settings.DetailedPatchLogging.Value)
        {
            log.LogInfo($"[BotSpawnOpt] Installed spawn zones={_zonesPatched}, memory measurement={_memoryPatched} (async={_memoryAsyncPatched}), "
                + $"single-pass cleanup={_cleanupPassPatched}, profile delay={_delayPatched}.");
        }
    }

    /// <summary>
    /// Surgically unpatches SPT Speedups' overlapping <c>InGameMemoryManagement.Collect</c> prefix in <c>Plugin.Start()</c>
    /// without declaring a BepInEx dependency and without touching SPT Speedups' Hand-in hooks. Fails closed (yields
    /// EngineFixes' single-pass toggle) if unpatching fails.
    /// </summary>
    public static (int RemovedHooks, bool Clear) DisableOverlappingSpeedupsHooks()
    {
        if (!_initialized || !_cleanupPassPatched || _harmony == null)
            return (0, true);

        int removed = 0;
        try
        {
            MethodInfo? collect = AccessTools.Method(
                typeof(InGameMemoryManagement),
                nameof(InGameMemoryManagement.Collect),
                new[] { typeof(int), typeof(GCCollectionMode), typeof(bool), typeof(bool), typeof(bool) });
            if (collect == null)
                return (0, true);

            Patches? info = Harmony.GetPatchInfo(collect);
            if (info == null)
                return (0, true);

            List<string>? toRemove = null;
            foreach (string owner in info.Owners)
            {
                if (!ItemDatabasePolicy.IsSpeedupsHarmonyOwner(owner))
                    continue;
                (toRemove ??= new List<string>(2)).Add(owner);
            }

            if (toRemove == null)
                return (0, true);

            for (int i = 0; i < toRemove.Count; i++)
            {
                _harmony.Unpatch(collect, HarmonyPatchType.All, toRemove[i]);
                removed++;
            }

            Patches? after = Harmony.GetPatchInfo(collect);
            if (after != null)
            {
                foreach (string owner in after.Owners)
                {
                    if (ItemDatabasePolicy.IsSpeedupsHarmonyOwner(owner))
                    {
                        _log?.LogWarning($"[BotSpawnOpt] Could not remove overlapping SPT Speedups hook ({owner}) from InGameMemoryManagement.Collect; yielding to avoid conflict.");
                        _cleanupPassYielded = true;
                        _cleanupPassOn = false;
                        RuntimeGate.MarkUnavailable(Settings.SinglePassMemoryCleanup, "disabled: could not unpatch SPT Speedups");
                        return (removed, false);
                    }
                }
            }

            return (removed, true);
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[BotSpawnOpt] Error while removing overlapping SPT Speedups hook from InGameMemoryManagement.Collect; yielding to avoid conflict: {ex.Message}");
            _cleanupPassYielded = true;
            _cleanupPassOn = false;
            RuntimeGate.MarkUnavailable(Settings.SinglePassMemoryCleanup, "disabled: could not unpatch SPT Speedups");
            return (removed, false);
        }
    }

    public static void Apply()
    {
        bool skipRedundant = FeatureOn(Settings.SkipRedundantLoadingWork);
        bool removeWaits = FeatureOn(Settings.RemoveBotSpawnWaits);

        _zonesOn = _zonesPatched && skipRedundant;
        _memoryOn = (_memoryPatched || _memoryAsyncPatched) && skipRedundant;
        _cleanupPassOn = _cleanupPassPatched && !_cleanupPassYielded && FeatureOn(Settings.SinglePassMemoryCleanup);
        _delayOn = _delayPatched && removeWaits;
    }

    public static void Shutdown()
    {
        _zonesOn = false;
        _memoryOn = false;
        _cleanupPassOn = false;
        _delayOn = false;
        _window = null;
        _scope = null;
        _markerMatched = false;
        _memoryMatched = false;
        _memoryAsyncMatched = false;
        _cleanupPassMatched = false;
        _zonesPatched = false;
        _memoryPatched = false;
        _memoryAsyncPatched = false;
        _cleanupPassPatched = false;
        _cleanupPassYielded = false;
        _delayMatched = false;
        _delayPatched = false;
        _harmony = null;
        _log = null;
        _initialized = false;
    }

    private static bool FeatureOn(ConfigEntry<bool> toggle)
        => RuntimeGate.IsGlobalFeatureOn(Settings.EnableLoadingAndSpawnOpt, toggle);

    private static bool ZonesActive() => _zonesOn && _markerMatched && LoadingScope.IsLoading && RuntimeGate.IsMainThread;

    private static bool TryInstall(string what, Action<Harmony> install, Harmony harmony)
    {
        try
        {
            install(harmony);
            return true;
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[BotSpawnOpt] {what} unavailable, vanilla behavior kept: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The Bot Loading Freeze Fix 1.1.0 replaces the same <c>FindUnityObjectsOfType&lt;BotZone&gt;</c> in
    /// <c>SpawnPointMarker.Create</c> (Harmony transpiler) and scopes it over <c>SpawnPointsCollection.FixSpawns</c>, so two
    /// owners of that one call site cannot both work. Its zone reuse is equivalent to this part, so the scoped zone lookup yields
    /// to it and none of its patches are installed; the other parts do not overlap and stay. The plugin soft-depends on it so
    /// it has already loaded here.
    /// </summary>
    private static bool YieldsSpawnZones()
    {
        if (!Chainloader.PluginInfos.ContainsKey(BotLoadingFreezeFixGuid))
            return false;

        if (Settings.DetailedPatchLogging.Value)
            _log?.LogInfo($"[BotSpawnOpt] Scoped spawn zone lookup left to {BotLoadingFreezeFixGuid}, which already replaces the same call.");
        return true;
    }

    // -------------------------------------------------------------------------
    // Install
    // -------------------------------------------------------------------------

    private static void InstallSpawnZones(Harmony harmony)
    {
        MethodInfo create = AccessTools.Method(
                typeof(SpawnPointsCollection),
                nameof(SpawnPointsCollection.CreateFromScene),
                new[] { typeof(DateTime?), typeof(SpawnPointParams[]) })
            ?? throw new MissingMethodException("SpawnPointsCollection.CreateFromScene(DateTime?, SpawnPointParams[])");
        MethodInfo fix = AccessTools.Method(
                typeof(SpawnPointsCollection),
                nameof(SpawnPointsCollection.FixSpawns),
                new[] { typeof(AbstractLogger), typeof(SpawnPointMarker[]), typeof(BotZone[]), typeof(SpawnPointParams[]) })
            ?? throw new MissingMethodException("SpawnPointsCollection.FixSpawns(AbstractLogger, SpawnPointMarker[], BotZone[], SpawnPointParams[])");
        MethodInfo markerCreate = AccessTools.Method(
                typeof(SpawnPointMarker),
                nameof(SpawnPointMarker.Create),
                new[] { typeof(SpawnPointParams), typeof(UnityEngine.GameObject) })
            ?? throw new MissingMethodException("SpawnPointMarker.Create(SpawnPointParams, GameObject)");
        if (fix.GetParameters()[2].Name != "zones")
            throw new MissingMethodException("SpawnPointsCollection.FixSpawns zone array parameter 'zones'");

        // The marker rewrite goes first: when its call site is not matched nothing else of this part is installed.
        if (!ManipulatorInstaller.Patch(harmony, markerCreate, typeof(BotSpawnOpt), nameof(MarkerCreateManipulator), () => _markerMatched))
            throw new MissingMethodException("SpawnPointMarker.Create: expected exactly one BotZone discovery call");

        var patched = new List<MethodBase>(3) { markerCreate };
        try
        {
            harmony.Patch(
                create,
                prefix: new HarmonyMethod(typeof(BotSpawnOpt), nameof(CollectionPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(BotSpawnOpt), nameof(CollectionPostfix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(BotSpawnOpt), nameof(CollectionFinalizer)) { priority = Priority.First });
            patched.Add(create);
            harmony.Patch(
                fix,
                prefix: new HarmonyMethod(typeof(BotSpawnOpt), nameof(FixSpawnsPrefix)) { priority = Priority.Last },
                postfix: new HarmonyMethod(typeof(BotSpawnOpt), nameof(FixSpawnsPostfix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(BotSpawnOpt), nameof(FixSpawnsFinalizer)) { priority = Priority.First });
            patched.Add(fix);
        }
        catch
        {
            // Roll back only methods that were actually patched so untouched methods do not get empty detours.
            _markerMatched = false;
            for (int i = patched.Count - 1; i >= 0; i--)
            {
                try { harmony.Unpatch(patched[i], HarmonyPatchType.All, harmony.Id); } catch { }
            }

            throw;
        }
    }

    private static void InstallMemoryMeasurement(Harmony harmony)
    {
        MethodInfo collect = AccessTools.Method(
                typeof(InGameMemoryManagement),
                nameof(InGameMemoryManagement.Collect),
                new[] { typeof(int), typeof(GCCollectionMode), typeof(bool), typeof(bool), typeof(bool) })
            ?? throw new MissingMethodException("InGameMemoryManagement.Collect(int, GCCollectionMode, bool, bool, bool)");

        ManipulatorInstaller.Patch(harmony, collect, typeof(BotSpawnOpt), nameof(CollectManipulator), () => _memoryMatched);
    }

    private static void InstallSinglePassCleanup(Harmony harmony)
    {
        MethodInfo collect = AccessTools.Method(
                typeof(InGameMemoryManagement),
                nameof(InGameMemoryManagement.Collect),
                new[] { typeof(int), typeof(GCCollectionMode), typeof(bool), typeof(bool), typeof(bool) })
            ?? throw new MissingMethodException("InGameMemoryManagement.Collect(int, GCCollectionMode, bool, bool, bool)");

        ManipulatorInstaller.Patch(harmony, collect, typeof(BotSpawnOpt), nameof(CollectSettingsManipulator), () => _cleanupPassMatched);
    }

    private static void InstallAsyncMemoryMeasurement(Harmony harmony)
    {
        MethodInfo collectAsync = AccessTools.Method(
                typeof(InGameMemoryManagement),
                nameof(InGameMemoryManagement.CollectAsync),
                Type.EmptyTypes)
            ?? throw new MissingMethodException("InGameMemoryManagement.CollectAsync()");
        if (collectAsync.ReturnType != typeof(Task))
            throw new MissingMethodException("Task InGameMemoryManagement.CollectAsync()");

        Type stateMachine = collectAsync.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
            ?? throw new MissingMethodException("InGameMemoryManagement.CollectAsync state machine");
        MethodInfo moveNext = AccessTools.DeclaredMethod(stateMachine, "MoveNext")
            ?? throw new MissingMethodException(stateMachine.FullName, "MoveNext");
        if (moveNext.IsStatic || moveNext.ReturnType != typeof(void) || moveNext.GetParameters().Length != 0)
            throw new MissingMethodException("InGameMemoryManagement.CollectAsync MoveNext shape changed");

        ManipulatorInstaller.Patch(harmony, moveNext, typeof(BotSpawnOpt), nameof(CollectAsyncManipulator), () => _memoryAsyncMatched);
    }

    private static void InstallProfileDelay(Harmony harmony)
    {
        MethodInfo loadBots = AccessTools.Method(
                typeof(BotProfileClient),
                nameof(BotProfileClient.LoadBots),
                new[] { typeof(List<CountTypeBotWave>) })
            ?? throw new MissingMethodException("BotProfileClient.LoadBots(List<CountTypeBotWave>)");
        if (loadBots.ReturnType != typeof(Task))
            throw new MissingMethodException("Task BotProfileClient.LoadBots(List<CountTypeBotWave>)");

        Type stateMachine = loadBots.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
            ?? throw new MissingMethodException("BotProfileClient.LoadBots state machine");
        MethodInfo moveNext = AccessTools.DeclaredMethod(stateMachine, "MoveNext")
            ?? throw new MissingMethodException(stateMachine.FullName, "MoveNext");
        if (moveNext.IsStatic || moveNext.ReturnType != typeof(void) || moveNext.GetParameters().Length != 0)
            throw new MissingMethodException("BotProfileClient.LoadBots MoveNext shape changed");

        ManipulatorInstaller.Patch(harmony, moveNext, typeof(BotSpawnOpt), nameof(ProfileDelayManipulator), () => _delayMatched);
    }

    // -------------------------------------------------------------------------
    // Spawn zone scope
    // -------------------------------------------------------------------------

    /// <summary>Opens the reconciliation window around <c>CreateFromScene</c>; the native zone discovery inside it is the source of truth.</summary>
    private static void CollectionPrefix(bool __runOriginal, out ReconciliationWindow? __state)
    {
        __state = null;
        if (!__runOriginal || !ZonesActive())
            return;

        try
        {
            __state = new ReconciliationWindow { Previous = _window };
            _window = __state;
        }
        catch (Exception ex)
        {
            FailZones(ex, nameof(CollectionPrefix));
        }
    }

    private static void CollectionPostfix(ReconciliationWindow? __state) => __state?.Close();

    private static void CollectionFinalizer(Exception? __exception, ReconciliationWindow? __state)
    {
        if (__exception != null)
            __state?.Close();
    }

    /// <summary>
    /// Opens the lookup scope around <c>FixSpawns</c> with the zone array <c>CreateFromScene</c> discovered. <c>FixSpawns</c>
    /// mutates spawn markers only, not the BotZone population.
    /// </summary>
    private static void FixSpawnsPrefix(bool __runOriginal, BotZone[]? zones, out ZoneScope? __state)
    {
        __state = null;
        ReconciliationWindow? window = _window;
        if (!__runOriginal || window == null || window.Closed || !ZonesActive())
            return;

        try
        {
            __state = new ZoneScope { Previous = _scope, Zones = zones };
            _scope = __state;
        }
        catch (Exception ex)
        {
            FailZones(ex, nameof(FixSpawnsPrefix));
        }
    }

    private static void FixSpawnsPostfix(ZoneScope? __state) => __state?.Close();

    private static void FixSpawnsFinalizer(Exception? __exception, ZoneScope? __state)
    {
        if (__exception != null)
            __state?.Close();
    }

    /// <summary>
    /// Replacement for the one <c>FindUnityObjectsOfType&lt;BotZone&gt;()</c> in <c>SpawnPointMarker.Create</c>. Returns the
    /// scoped array in its original order (so the duplicate-name first match is unchanged) while every zone is live,
    /// otherwise invalidates the scope and runs the native lookup.
    /// </summary>
    private static BotZone[] FindZones()
    {
        try
        {
            ZoneScope? scope = _scope;
            if (scope != null && !scope.Closed && !scope.Invalidated && ZonesActive())
            {
                BotZone[]? zones = scope.Zones;
                if (zones != null && AreLive(zones))
                    return zones;
                scope.Invalidated = true;
            }
        }
        catch (Exception ex)
        {
            FailZones(ex, nameof(FindZones));
        }

        return FindObjectsProxy.FindUnityObjectsOfType<BotZone>();
    }

    private static bool AreLive(BotZone[] zones)
    {
        for (int i = 0; i < zones.Length; i++)
        {
            BotZone zone = zones[i];
            if (zone == null || !zone.gameObject.activeInHierarchy)
                return false;
        }

        return true;
    }

    private static void FailZones(Exception ex, string context)
    {
        _zonesOn = false;
        RuntimeGate.Fail(Settings.SkipRedundantLoadingWork, ex, context);
    }

    /// <summary>Redirects only the single <c>FindUnityObjectsOfType&lt;BotZone&gt;</c> call; any other shape leaves the method untouched.</summary>
    private static void MarkerCreateManipulator(ILContext il)
    {
        MethodInfo replacement = AccessTools.Method(typeof(BotSpawnOpt), nameof(FindZones));
        _markerMatched = BotAudioIlPatcher.ReplaceCalls(
            il, typeof(FindObjectsProxy).FullName!, nameof(FindObjectsProxy.FindUnityObjectsOfType), 0, new[] { typeof(BotZone).FullName! }, replacement, expected: 1) == 1;
        if (!_markerMatched)
            _log?.LogWarning("[BotSpawnOpt] Scoped spawn zone lookup unavailable: expected exactly one BotZone discovery call.");
    }

    // -------------------------------------------------------------------------
    // Memory measurement
    // -------------------------------------------------------------------------

    private static bool MemoryActive() => _memoryOn;

    /// <summary>
    /// Replacement for <c>InGameMemoryManagement.GetTotalAllocatedMemoryGB</c> inside <c>Collect</c> and
    /// <c>CollectAsync</c>. EFT's helper passes <c>forceFullCollection: true</c> solely to log before/after
    /// heap size, causing 2 redundant stop-the-world Boehm collections on cold boot (<c>PrepareData</c>),
    /// raid loads, and post-raid menu returns. EFT's unit (MiB, despite the helper's name) is kept.
    /// </summary>
    private static float MeasureMemory()
    {
        if (MemoryActive())
            return (float)GC.GetTotalMemory(false) / 1024f / 1024f;
        return InGameMemoryManagement.GetTotalAllocatedMemoryGB();
    }

    private static void CollectManipulator(ILContext il)
    {
        MethodInfo replacement = AccessTools.Method(typeof(BotSpawnOpt), nameof(MeasureMemory));
        _memoryMatched = BotAudioIlPatcher.ReplaceCalls(
            il, typeof(InGameMemoryManagement).FullName!, nameof(InGameMemoryManagement.GetTotalAllocatedMemoryGB), 0, null, replacement, expected: 2) == 2;
        if (!_memoryMatched)
            _log?.LogWarning("[BotSpawnOpt] Non-collecting memory measurement unavailable: expected two GetTotalAllocatedMemoryGB calls.");
    }

    private static void CollectAsyncManipulator(ILContext il)
    {
        MethodInfo replacement = AccessTools.Method(typeof(BotSpawnOpt), nameof(MeasureMemory));
        _memoryAsyncMatched = BotAudioIlPatcher.ReplaceCalls(
            il, typeof(InGameMemoryManagement).FullName!, nameof(InGameMemoryManagement.GetTotalAllocatedMemoryGB), 0, null, replacement, expected: 2) == 2;
        if (!_memoryAsyncMatched)
            _log?.LogWarning("[BotSpawnOpt] Non-collecting async memory measurement unavailable: expected two GetTotalAllocatedMemoryGB calls.");
    }

    // -------------------------------------------------------------------------
    // Single-pass memory cleanup
    // -------------------------------------------------------------------------

    /// <summary>
    /// Replacement for the <c>InGameMemoryManagement.Settings</c> read inside <c>Collect</c>. With <c>AggressiveGC</c> set
    /// (the game's default) every cleanup runs <c>GC.Collect()</c>, waits for finalizers and then runs a second full
    /// blocking collection. Boehm is not generational, so the second pass walks the whole heap again to free only what the
    /// finalizers of the first pass released. The returned struct is a copy; <c>GCEnabled</c> and every other reader keep
    /// seeing the game's own settings.
    /// </summary>
    private static InGameMemoryManagement.MemoryManagementSettings CleanupSettings()
    {
        InGameMemoryManagement.MemoryManagementSettings settings = InGameMemoryManagement.Settings;
        if (_cleanupPassOn)
            settings.AggressiveGC = false;
        return settings;
    }

    private static void CollectSettingsManipulator(ILContext il)
    {
        MethodInfo replacement = AccessTools.Method(typeof(BotSpawnOpt), nameof(CleanupSettings));
        _cleanupPassMatched = BotAudioIlPatcher.ReplaceCalls(
            il, typeof(InGameMemoryManagement).FullName!, "get_" + nameof(InGameMemoryManagement.Settings), 0, null, replacement, expected: 1) == 1;
        if (!_cleanupPassMatched)
            _log?.LogWarning("[BotSpawnOpt] Single-pass memory cleanup unavailable: expected one InGameMemoryManagement.Settings read.");
    }

    // -------------------------------------------------------------------------
    // Bot profile preload delay
    // -------------------------------------------------------------------------

    /// <summary>
    /// The reduced wait, applied only on the main thread while a raid loads and only to EFT's own 500 ms constant. Requests,
    /// profile handling and Task identity stay native.
    /// </summary>
    private static int EffectiveProfileDelay(int milliseconds)
    {
        bool active = _delayOn && LoadingScope.IsLoading && RuntimeGate.IsMainThread;
        return BotSpawnPolicy.ProfileDelayMs(milliseconds, active);
    }

    /// <summary>
    /// Inserts the reduced wait in front of the one <c>Task.Delay(int)</c>, which must be fed by the unlabelled 500 ms
    /// constant; any other shape leaves the method untouched.
    /// </summary>
    private static void ProfileDelayManipulator(ILContext il)
    {
        MethodInfo hook = AccessTools.Method(typeof(BotSpawnOpt), nameof(EffectiveProfileDelay));
        int inserted = BotAudioIlPatcher.InsertHookBeforeDelay(il, BotSpawnPolicy.NativeProfileDelayMs, hook);
        _delayMatched = inserted == 1;
        if (!_delayMatched)
            _log?.LogWarning("[BotSpawnOpt] Bot profile preload delay unavailable: Task.Delay(500) call site not matched.");
    }
}
