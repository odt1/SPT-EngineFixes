using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Settings.Graphics;
using EFT.UI;
using EFT.Utilities;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Raid loading scope and its two pacing effects: Unity's background loading priority (map load, optionally
/// the loot bundle phase) and a temporary frame limit with VSync off while a map loads. The scope itself lives
/// in <see cref="LoadingScope"/>; this class hooks the game entry points that open and close it, and reconciles
/// the effects against it. Both effects are level-triggered, so turning a feature, the master, or the kill
/// switch off restores the player's settings at once, even in the middle of a load, and turning one on applies
/// it to an already open map scope. A setting is restored only while it still holds the value written here.
/// </summary>
internal static class LoadingFixes
{
    private static LoadingAttempt? _lootLoggedAttempt;

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static volatile bool _hooksLive;
    internal static bool ScopeHooksLive => _hooksLive;
    private static volatile bool _bootHooksLive;
    private static Type? _spawnLootStateMachine;
    private static Type? _headlessLoadLootStateMachine;

    private static BootLoadingState _boot;
    private static IntLease _priority;
    private static IntLease _vSync;
    private static IntLease _frameRate;

    private static readonly long BootTimeoutTicks = Stopwatch.Frequency * 180L;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _log = log;
        _boot = default;
        _bootHooksLive = false;

        LoadingScope.Start();
        LoadingScope.Changed = Reconcile;
        InstallScopeHooks(harmony);
        InstallBootHooks(harmony);

        // Open the bounded cold-boot window only during an actual initial startup (never on hot-reload
        // when AbstractApplication is already initialized) and only when OnApplicationLoaded is hooked.
        if (_bootHooksLive && !AbstractApplication.Initialized)
        {
            _boot.Start(Stopwatch.GetTimestamp(), BootTimeoutTicks);
        }

        if (Settings.DetailedPatchLogging.Value)
            log.LogInfo($"[LoadingFixes] Initialized (scope hooks live={_hooksLive}, boot hooks live={_bootHooksLive}, bootActive={_boot.AnyActive}, loot priority hook={_spawnLootStateMachine != null || _headlessLoadLootStateMachine != null}, headlessLoot={_headlessLoadLootStateMachine != null}).");
    }

    /// <summary>Main thread. Re-evaluates both effects after a settings change or kill-switch flip.</summary>
    public static void Apply()
    {
        if (_initialized)
            Reconcile();
    }

    /// <summary>Main thread, every frame. Drains scope events queued by worker threads and enforces load/boot timeouts.</summary>
    public static void Tick()
    {
        if (!_initialized)
            return;

        if (_boot.Tick(Stopwatch.GetTimestamp()))
        {
            _log?.LogWarning("[LoadingFixes] Cold-boot loading window timed out after 180 s; restoring vanilla loading priority and frame cap.");
            Reconcile();
        }
        LoadingScope.Tick();
    }

    /// <summary>Main thread. The game world started: any boot or raid loading attempt is over.</summary>
    public static void OnRaidStart()
    {
        if (!_initialized)
            return;

        EndBootScope("OnRaidStart");
        LoadingScope.EndCurrent();
    }

    /// <summary>Main thread. Ends any boot or raid attempt and restores priority, VSync and frame limit unconditionally.</summary>
    public static void Shutdown()
    {
        if (!_initialized)
            return;

        _hooksLive = false;
        _bootHooksLive = false;
        _spawnLootStateMachine = null;
        _headlessLoadLootStateMachine = null;
        _boot.End();
        LoadingScope.Changed = null;
        LoadingScope.Shutdown();
        Reconcile(forceOff: true);
        _initialized = false;
    }

    /// <summary>
    /// True when a Section 8 feature should act: the kill switch is off, the section master is on and neither
    /// the master nor the feature failed or is unavailable. Main thread.
    /// </summary>
    internal static bool IsFeatureLive(ConfigEntryBase feature)
    {
        if (RuntimeGate.DisabledAll)
            return false;

        ConfigEntry<bool> master = Settings.EnableLoadingAndSpawnOpt;
        if (!master.Value || RuntimeGate.IsFailed(master) || RuntimeGate.IsUnavailable(master))
            return false;

        return !RuntimeGate.IsFailed(feature) && !RuntimeGate.IsUnavailable(feature);
    }

    // -------------------------------------------------------------------------
    // Reconcile
    // -------------------------------------------------------------------------

    private static void Reconcile() => Reconcile(forceOff: false);

    private static void Reconcile(bool forceOff)
    {
        // The loot detection log is once per attempt; do not keep a closed attempt alive until the next raid.
        if (LoadingScope.Current == null)
            _lootLoggedAttempt = null;

        ReconcilePriority(forceOff);
        ReconcileFrameCap(forceOff);
    }

    private static void ReconcilePriority(bool forceOff)
    {
        LoadingPriorityMode mode = !forceOff && IsFeatureLive(Settings.LoadingPriority)
            ? Settings.LoadingPriority.Value
            : LoadingPriorityMode.Vanilla;
        bool wanted = mode != LoadingPriorityMode.Vanilla
            && FrameCapPolicy.WantsPriority(LoadingScope.MapLeaseCount, LoadingScope.LootLeaseCount, IncludesLoot(mode), _boot.PriorityActive);
        if (!wanted && !_priority.Active)
            return;

        try
        {
            int desired = (int)(IsHigh(mode) ? UnityEngine.ThreadPriority.High : UnityEngine.ThreadPriority.Normal);
            switch (_priority.Step(wanted, desired, (int)Application.backgroundLoadingPriority))
            {
                case LeaseStep.Write:
                    Application.backgroundLoadingPriority = (UnityEngine.ThreadPriority)_priority.Applied;
                    break;
                case LeaseStep.Restore:
                    Application.backgroundLoadingPriority = (UnityEngine.ThreadPriority)_priority.Prior;
                    break;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.LoadingPriority, ex, nameof(ReconcilePriority));
        }
    }

    private static void ReconcileFrameCap(bool forceOff)
    {
        int limit = !forceOff && IsFeatureLive(Settings.LoadingFrameLimit)
            ? FrameCapPolicy.ResolveLimit(Settings.LoadingFrameLimit.Value)
            : 0;
        bool wanted = FrameCapPolicy.WantsFrameCap(LoadingScope.MapLeaseCount, _boot.FrameCapActive, limit);
        if (!wanted && !_vSync.Active && !_frameRate.Active)
            return;

        try
        {
            if (wanted)
            {
                // Same order as the game's own loading: VSync off first so the limit can take effect.
                if (_vSync.Step(true, 0, QualitySettings.vSyncCount) == LeaseStep.Write)
                    QualitySettings.vSyncCount = _vSync.Applied;
                if (_frameRate.Step(true, limit, Application.targetFrameRate) == LeaseStep.Write)
                    Application.targetFrameRate = _frameRate.Applied;
                return;
            }

            if (_frameRate.Step(false, 0, Application.targetFrameRate) == LeaseStep.Restore)
                Application.targetFrameRate = _frameRate.Prior;
            if (_vSync.Step(false, 0, QualitySettings.vSyncCount) == LeaseStep.Restore)
                QualitySettings.vSyncCount = _vSync.Prior;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.LoadingFrameLimit, ex, nameof(ReconcileFrameCap));
        }
    }

    private static bool IncludesLoot(LoadingPriorityMode mode)
        => mode == LoadingPriorityMode.NormalMapAndLoot || mode == LoadingPriorityMode.HighMapAndLoot;

    private static bool IsHigh(LoadingPriorityMode mode)
        => mode == LoadingPriorityMode.HighMapOnly || mode == LoadingPriorityMode.HighMapAndLoot;

    // -------------------------------------------------------------------------
    // Hook installation
    // -------------------------------------------------------------------------

    private static void InstallScopeHooks(Harmony harmony)
    {
        MethodInfo? local;
        MethodInfo? network;
        MethodInfo? reconnect;
        MethodInfo? map;
        MethodInfo? gameStarted;
        MethodInfo? gamePrepare;
        MethodInfo? networkCreate;
        MethodInfo? comeback;
        try
        {
            Type app = typeof(TarkovApplication);
            local = FindTask(app, "LocalGameMatching", "TimeAndWeatherSettings", "Boolean");
            network = FindTask(app, "NetworkGameMatching", "String", "EMatchingType");
            reconnect = FindTask(app, "GameReconnect", "String", "Boolean", "Profile", "Boolean", "Boolean");
            map = FindTask(app, "LoadMapAndData", "ScenePresetLoadConfig", "CancellationToken", "Boolean", "Boolean");
            gameStarted = AccessTools.DeclaredMethod(typeof(ClientMetricsEvents), "SetGameStarted", Type.EmptyTypes);
            gamePrepare = FindTask(app, "GamePrepare", "Boolean");
            networkCreate = FindTask(app, "NetworkGameCreateJob", "String", "Profile", "ClientGameWorld", "ClientMetricsEvents");
            comeback = FindTask(app, "ComebackToMainMenu");
        }
        catch (Exception ex)
        {
            MarkScopeUnavailable($"scope hooks could not be resolved ({ex.Message})");
            return;
        }

        ConstructorInfo? ctor = AccessTools.GetDeclaredConstructors(typeof(ClientMetricsEvents))
            .SingleOrDefault(c => !c.IsStatic);
        if (local == null || network == null || reconnect == null || map == null || ctor == null || gameStarted == null
            || gamePrepare == null || networkCreate == null || comeback == null)
        {
            MarkScopeUnavailable(
                $"TarkovApplication matching/map/end entry points or ClientMetricsEvents not found (local={local != null}, network={network != null}, "
                + $"reconnect={reconnect != null}, map={map != null}, metrics={ctor != null && gameStarted != null}, "
                + $"prepare={gamePrepare != null}, networkCreate={networkCreate != null}, comeback={comeback != null})");
            return;
        }

        MethodInfo? loot = FindLootBundles();
        Type? spawnLootStateMachine = loot != null ? ResolveSpawnLootStateMachine() : null;
        Type? headlessLoadLootStateMachine = loot != null && RuntimeGate.IsHeadless
            ? ResolveHeadlessLoadLootStateMachine()
            : null;

        const int first = Priority.First;
        const int last = Priority.Last;
        try
        {
            foreach (MethodInfo root in new[] { local, network, reconnect })
            {
                harmony.Patch(
                    root,
                    prefix: Hook(nameof(RootPrefix), first),
                    postfix: Hook(nameof(RootPostfix), last),
                    finalizer: Hook(nameof(RootFinalizer), last));
            }

            harmony.Patch(
                map,
                prefix: Hook(nameof(MapPrefix), first),
                postfix: Hook(nameof(MapPostfix), last),
                finalizer: Hook(nameof(MapFinalizer), last));
            harmony.Patch(ctor, postfix: Hook(nameof(MetricsCreatedPostfix), last));
            harmony.Patch(gameStarted, postfix: Hook(nameof(GameStartedPostfix), last));
            harmony.Patch(gamePrepare, postfix: Hook(nameof(GamePreparePostfix), last));
            harmony.Patch(networkCreate, postfix: Hook(nameof(NetworkCreatePostfix), last));
            harmony.Patch(comeback, prefix: Hook(nameof(ComebackPrefix), first));

            if (loot != null && (spawnLootStateMachine != null || headlessLoadLootStateMachine != null))
            {
                _spawnLootStateMachine = spawnLootStateMachine;
                _headlessLoadLootStateMachine = headlessLoadLootStateMachine;
                harmony.Patch(
                    loot,
                    prefix: Hook(nameof(LootPrefix), first),
                    postfix: Hook(nameof(LootPostfix), last),
                    finalizer: Hook(nameof(LootFinalizer), last));
            }
            else
            {
                _log?.LogWarning("[LoadingFixes] Loot bundle priority extension disabled: ObjectsFactory.LoadBundlesAndCreatePools or SpawnLoot/LoadLoot not found.");
            }
        }
        catch (Exception ex)
        {
            // Handlers stay inert until _hooksLive is set; any hook already installed is harmless.
            _spawnLootStateMachine = null;
            _headlessLoadLootStateMachine = null;
            MarkScopeUnavailable($"scope hooks could not be installed ({ex.Message})");
            return;
        }

        _hooksLive = true;
    }

    private static void InstallBootHooks(Harmony harmony)
    {
        try
        {
            MethodInfo? onAppLoaded = AccessTools.DeclaredMethod(typeof(TarkovApplication), "OnApplicationLoaded", Type.EmptyTypes);
            MethodInfo? appAwake = AccessTools.DeclaredMethod(typeof(AbstractApplication), "Awake", Type.EmptyTypes);
            MethodInfo? changeVSync = AccessTools.DeclaredMethod(typeof(GraphicsSettingsController), "ChangeVSync", new[] { typeof(bool) });
            MethodInfo? changeFramerate = AccessTools.DeclaredMethod(typeof(GraphicsSettingsController), "ChangeFramerate", new[] { typeof(bool) });
            MethodInfo? showError = AccessTools.DeclaredMethod(typeof(PreloaderUI), "ShowErrorScreen", new[] { typeof(string), typeof(string), typeof(Action) });
            MethodInfo? showCriticalError = AccessTools.DeclaredMethod(typeof(PreloaderUI), "ShowCriticalErrorScreen", new[] { typeof(string), typeof(string), typeof(ErrorScreen.EButtonType), typeof(float) });

            if (onAppLoaded == null)
            {
                _log?.LogWarning("[LoadingFixes] Cold-boot pacing disabled: TarkovApplication.OnApplicationLoaded not found.");
                return;
            }

            harmony.Patch(onAppLoaded, postfix: Hook(nameof(OnApplicationLoadedPostfix), Priority.Last));
            if (appAwake != null)
                harmony.Patch(appAwake, postfix: Hook(nameof(AbstractAppAwakePostfix), Priority.Last));
            if (changeVSync != null)
                harmony.Patch(changeVSync, postfix: Hook(nameof(ChangeVSyncPostfix), Priority.Last));
            if (changeFramerate != null)
                harmony.Patch(changeFramerate, postfix: Hook(nameof(ChangeFrameratePostfix), Priority.Last));
            if (showError != null)
                harmony.Patch(showError, prefix: Hook(nameof(ShowErrorScreenPrefix), Priority.Last));
            if (showCriticalError != null)
                harmony.Patch(showCriticalError, prefix: Hook(nameof(ShowErrorScreenPrefix), Priority.Last));

            _bootHooksLive = true;
        }
        catch (Exception ex)
        {
            _bootHooksLive = false;
            _log?.LogWarning($"[LoadingFixes] Cold-boot pacing hooks skipped: {ex.Message}");
        }
    }

    private static void EndBootScope(string reason)
    {
        if (!_boot.End())
            return;

        if (Settings.DetailedPatchLogging.Value)
            _log?.LogInfo($"[LoadingFixes] Cold-boot loading window ended ({reason}).");
        Reconcile();
    }

    private static void AbstractAppAwakePostfix(bool __runOriginal, AbstractApplication __instance)
    {
        if (!__runOriginal || !_bootHooksLive || !RuntimeGate.IsMainThread || __instance is not TarkovApplication)
            return;

        try
        {
            // CommonClientApplication<IEftSession>.Awake() just set Application.targetFrameRate = 60
            // before calling base.Awake(). Open the boot frame-cap lease now (never on FIKA Headless).
            if (_boot.OnApplicationAwake(RuntimeGate.IsHeadless))
            {
                Reconcile();
                if (Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo($"[LoadingFixes] Cold-boot frame cap armed after TarkovApplication.Awake (fps={Application.targetFrameRate}, vsync={QualitySettings.vSyncCount}, bgPriority={Application.backgroundLoadingPriority}).");
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.LoadingFrameLimit, ex, nameof(AbstractAppAwakePostfix));
        }
    }

    private static void ChangeVSyncPostfix(bool __runOriginal)
    {
        if (!__runOriginal || !_bootHooksLive || !RuntimeGate.IsMainThread)
            return;
        if (!_boot.FrameCapActive || LoadingScope.IsMapLoading || !_vSync.Active)
            return;

        try
        {
            int limit = IsFeatureLive(Settings.LoadingFrameLimit)
                ? FrameCapPolicy.ResolveLimit(Settings.LoadingFrameLimit.Value)
                : 0;
            if (limit <= 0)
                return;

            // SettingsManager.LoadUserSettings() just applied the player's real VSync preference during cold boot.
            // Always record it as Prior (even when it already equals _vSync.Applied == 0) so teardown restores
            // the player's exact preference rather than Unity's pre-settings boot value, and keep VSync off until menu.
            int currentVSync = QualitySettings.vSyncCount;
            _vSync.Prior = currentVSync;
            if (currentVSync != _vSync.Applied)
            {
                QualitySettings.vSyncCount = _vSync.Applied;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.LoadingFrameLimit, ex, nameof(ChangeVSyncPostfix));
        }
    }

    private static void ChangeFrameratePostfix(bool __runOriginal)
    {
        if (!__runOriginal || !_bootHooksLive || !RuntimeGate.IsMainThread)
            return;

        try
        {
            // EftScreenManager just applied the player's real saved LobbyFramerate and VSync via
            // GraphicsSettingsController.ChangeFramerate(). Disarm the boot frame-cap lease without
            // restoring the stale pre-settings default (60) so user settings always win cleanly.
            if (!LoadingScope.IsMapLoading && _boot.OnGameAppliedFramerate())
            {
                _vSync = default;
                _frameRate = default;
                if (Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo($"[LoadingFixes] Cold-boot frame cap handed off to GraphicsSettingsController (fps={Application.targetFrameRate}, vsync={QualitySettings.vSyncCount}).");
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.LoadingFrameLimit, ex, nameof(ChangeFrameratePostfix));
        }
    }

    private static void OnApplicationLoadedPostfix(bool __runOriginal)
    {
        if (!__runOriginal || !_bootHooksLive || !RuntimeGate.IsMainThread)
            return;

        try
        {
            EndBootScope("OnApplicationLoaded");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.EnableLoadingAndSpawnOpt, ex, nameof(OnApplicationLoadedPostfix));
        }
    }

    private static void ShowErrorScreenPrefix(bool __runOriginal)
    {
        if (!__runOriginal || !_bootHooksLive || !RuntimeGate.IsMainThread || !_boot.AnyActive)
            return;

        try
        {
            EndBootScope("ShowErrorScreen");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.EnableLoadingAndSpawnOpt, ex, nameof(ShowErrorScreenPrefix));
        }
    }

    /// <summary>
    /// The loading scope hooks are unusable: every setting that only acts inside a loading scope is unavailable.
    /// <see cref="Settings.RemoveBotSpawnWaits"/> is decided in <see cref="BotSpawnOpt.Init"/> (its zone reuse and
    /// single-pass memory cleanup stay available even if scope hooks fail; only the initial load-delay trim relies
    /// on <see cref="IsLoading"/>).
    /// </summary>
    private static void MarkScopeUnavailable(string detail)
    {
        string reason = $"disabled: {detail}";
        RuntimeGate.MarkUnavailable(Settings.LoadingPriority, reason);
        RuntimeGate.MarkUnavailable(Settings.LoadingFrameLimit, reason);
        RuntimeGate.MarkUnavailable(Settings.ExtraSceneLoadsInFlight, reason);
        RuntimeGate.MarkUnavailable(Settings.ParallelSceneLoading, reason);
        RuntimeGate.MarkUnavailable(Settings.SkipRedundantLoadingWork, reason);
        RuntimeGate.MarkUnavailable(Settings.AudioLoadingBatchSize, reason);
    }

    private static HarmonyMethod Hook(string name, int priority)
        => new(typeof(LoadingFixes), name) { priority = priority };

    /// <summary>Finds a declared <c>Task</c>-returning method by name and parameter type names.</summary>
    private static MethodInfo? FindTask(Type owner, string name, params string[] parameterTypeNames)
    {
        return AccessTools.GetDeclaredMethods(owner).SingleOrDefault(m =>
            m.Name == name
            && !m.IsAbstract
            && typeof(Task).IsAssignableFrom(m.ReturnType)
            && m.GetParameters().Select(p => p.ParameterType.Name).SequenceEqual(parameterTypeNames));
    }

    /// <summary>
    /// The pools overload of <c>ObjectsFactory.LoadBundlesAndCreatePools</c>, which every other overload ends in.
    /// </summary>
    private static MethodInfo? FindLootBundles()
    {
        MethodInfo[] candidates = AccessTools.GetDeclaredMethods(typeof(ObjectsFactory))
            .Where(m => m.Name == "LoadBundlesAndCreatePools"
                && m.ReturnType == typeof(Task)
                && m.GetParameters().Length == 6
                && m.GetParameters()[0].Name == "pools")
            .ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// The async state machine type of <c>BaseLocalGame&lt;T&gt;.SpawnLoot</c>. Only its identity is read: patching
    /// <c>SpawnLoot</c> itself would patch the body Mono shares between the raid and hideout instantiations.
    /// </summary>
    private static Type? ResolveSpawnLootStateMachine()
    {
        MethodInfo? spawn = AccessTools.GetDeclaredMethods(typeof(BaseLocalGame<>))
            .SingleOrDefault(m => m.Name == "SpawnLoot" && m.GetParameters().Length == 1 && m.ReturnType == typeof(Task));
        return spawn?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
    }

    /// <summary>
    /// The async state machine type of FIKA Headless's <c>HeadlessGame.LoadLoot</c>, which inherits
    /// <c>AbstractGame</c> directly instead of <c>BaseLocalGame&lt;T&gt;</c>. Only its identity is read.
    /// </summary>
    private static Type? ResolveHeadlessLoadLootStateMachine()
    {
        try
        {
            Type? headlessGame = AccessTools.TypeByName("Fika.Headless.Classes.GameMode.HeadlessGame");
            if (headlessGame == null)
                return null;

            MethodInfo? loadLoot = AccessTools.GetDeclaredMethods(headlessGame)
                .SingleOrDefault(m => m.Name == "LoadLoot" && m.GetParameters().Length == 1 && m.ReturnType == typeof(Task));
            Type? stateMachine = loadLoot?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
            if (stateMachine == null)
                _log?.LogWarning("[LoadingFixes] FIKA HeadlessGame found, but HeadlessGame.LoadLoot async state machine could not be resolved; Headless loot priority extension disabled.");
            return stateMachine;
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[LoadingFixes] Could not resolve FIKA HeadlessGame.LoadLoot state machine: {ex.Message}");
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Root, map and metrics hooks
    // -------------------------------------------------------------------------

    private static void RootPrefix(bool __runOriginal, out LoadingAttempt? __state)
    {
        __state = null;
        if (!__runOriginal || !_hooksLive)
            return;

        try
        {
            EndBootScope("RaidMatchingStart");
            __state = LoadingScope.Begin();
            if (__state != null)
                JitPrewarmOpt.OnRaidLoadingStarted();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.EnableLoadingAndSpawnOpt, ex, nameof(RootPrefix));
        }
    }

    private static void RootPostfix(bool __runOriginal, Task? __result, LoadingAttempt? __state)
    {
        if (__state == null)
            return;

        try
        {
            if (!__runOriginal || __result == null)
            {
                LoadingScope.RootFinished(__state, failed: true);
                JitPrewarmOpt.OnRaidLoadingAborted();
                return;
            }

            __result.ContinueWith(
                OnRootCompleted, __state, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.EnableLoadingAndSpawnOpt, ex, nameof(RootPostfix));

            // Without the completion continuation nothing would ever end this attempt.
            LoadingScope.RootFinished(__state, failed: true);
        }
    }

    private static Exception? RootFinalizer(Exception? __exception, LoadingAttempt? __state)
    {
        if (__exception != null && __state != null)
            LoadingScope.RootFinished(__state, failed: true);
        return __exception;
    }

    private static void OnRootCompleted(Task task, object? state)
        => LoadingScope.RootFinished((LoadingAttempt)state!, task.IsCanceled || task.IsFaulted);

    private static void MapPrefix(bool __runOriginal, out LoadingLease? __state)
    {
        __state = null;
        if (!__runOriginal || !_hooksLive)
            return;

        try
        {
            __state = LoadingScope.EnterMap();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.EnableLoadingAndSpawnOpt, ex, nameof(MapPrefix));
        }
    }

    private static void MapPostfix(bool __runOriginal, Task? __result, LoadingLease? __state)
        => LeavePostfix(__runOriginal, __result, __state, Settings.EnableLoadingAndSpawnOpt, nameof(MapPostfix));

    private static Exception? MapFinalizer(Exception? __exception, LoadingLease? __state)
    {
        if (__exception != null)
            LoadingScope.Leave(__state);
        return __exception;
    }

    private static void MetricsCreatedPostfix(bool __runOriginal, object __instance)
    {
        if (!__runOriginal || !_hooksLive)
            return;

        try
        {
            LoadingScope.AttachMetrics(__instance);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.EnableLoadingAndSpawnOpt, ex, nameof(MetricsCreatedPostfix));
        }
    }

    private static void GameStartedPostfix(bool __runOriginal, object __instance)
    {
        if (!__runOriginal || !_hooksLive)
            return;

        try
        {
            LoadingScope.GameStarted(__instance);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.EnableLoadingAndSpawnOpt, ex, nameof(GameStartedPostfix));
        }
    }

    private static void LeavePostfix(bool __runOriginal, Task? result, LoadingLease? state, ConfigEntryBase feature, string handler)
    {
        if (state == null)
            return;

        try
        {
            if (!__runOriginal || result == null)
            {
                LoadingScope.Leave(state);
                return;
            }

            result.ContinueWith(
                OnLeaseCompleted, state, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(feature, ex, handler);

            // Without the completion continuation nothing would ever close this scope; a leaked map scope also disables the timeout.
            LoadingScope.Leave(state);
        }
    }

    private static void OnLeaseCompleted(Task task, object? state)
        => LoadingScope.Leave((LoadingLease)state!);

    private static void GamePreparePostfix(bool __runOriginal, bool isRaid, Task? __result)
    {
        if (!__runOriginal || !isRaid || __result == null || !_hooksLive || !LoadingScope.IsLoading)
            return;

        try
        {
            // A failed preparation returns a failed result without throwing, so the root task ends normally and no
            // game ever starts; the attempt must end here rather than after the safety timeout.
            __result.ContinueWith(OnPrepareCompleted, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.EnableLoadingAndSpawnOpt, ex, nameof(GamePreparePostfix));
        }
    }

    private static void OnPrepareCompleted(Task task)
    {
        if (task.Status != TaskStatus.RanToCompletion || (task is Task<IResult> typed && (typed.Result == null || !typed.Result.Succeed)))
            LoadingScope.EndCurrent();
    }

    private static void NetworkCreatePostfix(bool __runOriginal, Task? __result)
    {
        if (!__runOriginal || __result == null || !_hooksLive || !LoadingScope.IsLoading)
            return;

        try
        {
            // NetworkGameCreate catches this job's failure and shows an error screen, so the root task still ends normally.
            __result.ContinueWith(OnNetworkCreateCompleted, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.EnableLoadingAndSpawnOpt, ex, nameof(NetworkCreatePostfix));
        }
    }

    private static void OnNetworkCreateCompleted(Task task)
    {
        if (task.Status != TaskStatus.RanToCompletion)
            LoadingScope.EndCurrent();
    }

    /// <summary>Returning to the main menu means no raid is loading any more, whichever path led there.</summary>
    private static void ComebackPrefix(bool __runOriginal)
    {
        if (!__runOriginal || !_hooksLive)
            return;

        try
        {
            EndBootScope("ComebackToMainMenu");
            LoadingScope.EndCurrent();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.EnableLoadingAndSpawnOpt, ex, nameof(ComebackPrefix));
        }
    }

    // -------------------------------------------------------------------------
    // Loot bundle hooks
    // -------------------------------------------------------------------------

    private static void LootPrefix(bool __runOriginal, out LoadingLease? __state)
    {
        __state = null;
        if (!__runOriginal || !_hooksLive || !LoadingScope.IsLoading || !RuntimeGate.IsMainThread)
            return;

        try
        {
            if (IsCalledFromSpawnLoot(out int frameIndex, out int frameCount, out string source))
            {
                __state = LoadingScope.EnterLoot();
                if (__state != null)
                    LogLootMatch(frameIndex, frameCount, source);
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.LoadingPriority, ex, nameof(LootPrefix));
        }
    }

    private static void LootPostfix(bool __runOriginal, Task? __result, LoadingLease? __state)
        => LeavePostfix(__runOriginal, __result, __state, Settings.LoadingPriority, nameof(LootPostfix));

    private static Exception? LootFinalizer(Exception? __exception, LoadingLease? __state)
    {
        if (__exception != null)
            LoadingScope.Leave(__state);
        return __exception;
    }

    /// <summary>
    /// Tells the local game's loot bundle request apart from the other raid-category bundle loads by looking for
    /// the <c>SpawnLoot</c> state machine on the stack. Runs only a few times per raid, while a loading attempt is open.
    /// </summary>
    private static bool IsCalledFromSpawnLoot(out int frameIndex, out int frameCount, out string source)
    {
        frameIndex = -1;
        frameCount = 0;
        source = string.Empty;
        Type? stateMachine = _spawnLootStateMachine;
        Type? headlessStateMachine = _headlessLoadLootStateMachine;
        if (stateMachine == null && headlessStateMachine == null)
            return false;

        var trace = new StackTrace(1, false);
        int frames = trace.FrameCount;
        for (int i = 0; i < frames; i++)
        {
            Type? declaring = trace.GetFrame(i)?.GetMethod()?.DeclaringType;
            if (declaring == null)
                continue;

            if (stateMachine != null && declaring.IsGenericType && declaring.GetGenericTypeDefinition() == stateMachine)
            {
                frameIndex = i;
                frameCount = frames;
                source = "SpawnLoot";
                return true;
            }

            if (headlessStateMachine != null && declaring == headlessStateMachine)
            {
                frameIndex = i;
                frameCount = frames;
                source = "HeadlessGame.LoadLoot";
                return true;
            }
        }

        return false;
    }

    /// <summary>One line per loading attempt, so loot detection can be confirmed in game.</summary>
    private static void LogLootMatch(int frameIndex, int frameCount, string source)
    {
        LoadingAttempt? attempt = LoadingScope.Current;
        if (attempt == null || ReferenceEquals(attempt, _lootLoggedAttempt))
            return;

        _lootLoggedAttempt = attempt;
        if (Settings.DetailedPatchLogging.Value)
            _log?.LogInfo($"[LoadingFixes] Loot bundle load detected from {source} (stack frame {frameIndex} of {frameCount}); loot priority scope opened.");
    }
}
