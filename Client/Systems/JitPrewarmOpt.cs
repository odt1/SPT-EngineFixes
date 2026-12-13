using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using EFT.UI.Screens;
using EngineFixes.Config;
using EngineFixes.Core;
using EngineFixes.Core.JitPrewarm;
using HarmonyLib;

namespace EngineFixes.Systems;

/// <summary>
/// Records Mono JIT method completions via <c>EngineFixesNative.dll</c> (<c>Native/jitprof.c</c>)
/// and pre-compiles learned methods in small main-thread time slices while in the menu, eliminating
/// first-encounter JIT compilation stutters during raids.
/// </summary>
/// <remarks>
/// Key safety invariants:
/// <list type="bullet">
/// <item>Mono callbacks are physically detached (<c>NULL</c>) whenever recording is off, under
/// <see cref="Settings.DisableAllFixes"/>, or after <see cref="Shutdown"/>, with <c>on_method_free</c>
/// kept attached across shutdown flush until <c>EngineFixesJitUninstall()</c> clears all native state.</item>
/// <item>Drains one native record at a time so raw <c>MonoMethod*</c> pointers never linger unscrubbed
/// in managed memory across frames, Hideout sessions, or raids.</item>
/// <item>Skips <c>.cctor</c> methods and declaring types with an explicit non-<c>BeforeFieldInit</c>
/// static constructor so <c>GetFunctionPointer()</c> cannot prematurely trigger or permanently poison
/// raid-only static initializers.</item>
/// <item>Pauses prewarming during raid loading, raids, post-raid screens, and active 3D Hideout views
/// (<see cref="PlayerCameraController"/> instantiated while on <see cref="EEftScreenType.Hideout"/> or
/// <see cref="EEftScreenType.BattleUI"/>), resuming immediately on Stash/Traders/Flea while keeping recording active in Hideout and raids.</item>
/// <item>Copies a linear O(N) snapshot on the main thread and sorts, serializes, and atomically replaces
/// the cache on a serialized background writer lane so large caches never hitch the Unity main thread.</item>
/// </list>
/// </remarks>
internal static class JitPrewarmOpt
{
    private const string LogTag = "[JitPrewarm]";
    private const string LegacyFtjAssemblyName = "FuckThisJIT";
    private const double RecorderShare = 0.5;
    private const double SaveIntervalSeconds = 30.0;
    private const double HeadlessBudgetMs = 150.0;
    private const double QuitFlushBudgetMs = 500.0;
    private const double HeadlessQuitFlushBudgetMs = 3000.0;
    private const double DefaultBudgetMs = 4.0;

    private static readonly JitAsyncStoreSaver Saver = new();
    private static readonly JitRecord[] SingleRecordBuffer = new JitRecord[1];

    private static ManualLogSource? _log;
    private static string _cachePath = string.Empty;
    private static JitMethodStore? _store;
    private static JitReflectionKeys? _keys;
    private static Func<IntPtr, RuntimeMethodHandle>? _makeMethodHandle;
    private static Func<IntPtr, RuntimeTypeHandle>? _makeTypeHandle;

    private static bool _initialized;
    private static bool _shutdownDone;
    private static bool _faulted;
    private static bool _armed;
    private static bool _inRaidPhase;
    private static bool _recordingOn;
    private static bool _saveFailureLogged;
    private static bool _assemblyLoadSubscribed;
    private static int _assemblyLoadGeneration;

    private static int _recordedStored;
    private static int _recordedSkipped;

    // Prewarm pass state (runs at most once per process launch).
    private static JitMethodEntry[]? _prewarmOrder;
    private static HashSet<IntPtr>? _patchedHandles;
    private static int _prewarmIndex;
    private static int _prewarmCompiled;
    private static int _prewarmSkipped;
    private static int _prewarmEvicted;
    private static int _prewarmQuarantined;
    private static long _prewarmElapsedTicks;
    private static string? _firstCompileFailure;

    private static long _lastSaveTicks;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _log = log;
        _shutdownDone = false;
        _faulted = false;
        _armed = false;
        _inRaidPhase = false;
        _recordingOn = false;
        _saveFailureLogged = false;
        _recordedStored = 0;
        _recordedSkipped = 0;
        _prewarmOrder = null;
        _patchedHandles = null;
        _prewarmIndex = 0;
        _prewarmCompiled = 0;
        _prewarmSkipped = 0;
        _prewarmEvicted = 0;
        _prewarmQuarantined = 0;
        _prewarmElapsedTicks = 0;
        _firstCompileFailure = null;
        _lastSaveTicks = Stopwatch.GetTimestamp();
        Saver.ResetForRestart();

        if (!NativeBridge.Available)
            return;

        try
        {
            // 1. Validate EFT target method BEFORE touching disk or native profiler state.
            MethodInfo? onAppLoaded = AccessTools.Method(typeof(TarkovApplication), nameof(TarkovApplication.OnApplicationLoaded), Type.EmptyTypes);
            if (onAppLoaded == null)
            {
                MarkAllUnavailable("TarkovApplication.OnApplicationLoaded() not found");
                log.LogWarning($"{LogTag} TarkovApplication.OnApplicationLoaded() not found; JIT prewarming disabled.");
                return;
            }

            // 2. Install native profiler handle (callbacks remain detached until first main menu).
            if (!NativeBridge.TryJitInstall(out string nativeErr))
            {
                MarkAllUnavailable($"JIT profiler unavailable ({nativeErr})");
                log.LogWarning($"{LogTag} Native JIT profiler install failed: {nativeErr}");
                return;
            }

            // 3. Verify RuntimeMethodHandle / RuntimeTypeHandle round-trip against EFT's Mono mscorlib.
            _makeMethodHandle = CompileHandleCtor<RuntimeMethodHandle>();
            _makeTypeHandle = CompileHandleCtor<RuntimeTypeHandle>();
            RunHandleSelfTest();

            // 4. Initialize reflection keys + assembly-load generation tracker.
            string ownAssembly = typeof(Plugin).Assembly.GetName().Name ?? "ODT-EngineFixes";
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ownAssembly,
                LegacyFtjAssemblyName,
            };
            Interlocked.Exchange(ref _assemblyLoadGeneration, 0);
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
            _assemblyLoadSubscribed = true;
            _keys = new JitReflectionKeys(excludedAssemblies: excluded, assemblyLoadGeneration: GetAssemblyLoadGeneration);

            // 5. Load or migrate cache only after all runtime prerequisites succeeded.
            string configuredPath = Path.Combine(BepInEx.Paths.CachePath, "ODT-EngineFixes", "JitPrewarmMethods.tsv");
            _store = LoadOrMigrateStore(configuredPath, excluded, log, out bool persistenceAllowed);
            _cachePath = persistenceAllowed ? configuredPath : string.Empty;

            // 6. Patch TarkovApplication.OnApplicationLoaded() postfix (25 IL bytes; fires at first main menu and every raid return).
            harmony.Patch(onAppLoaded, postfix: new HarmonyMethod(typeof(JitPrewarmOpt), nameof(OnApplicationLoadedPostfix)));

            _initialized = true;
            if (Settings.DetailedPatchLogging.Value)
            {
                string pathDisplay = string.IsNullOrEmpty(_cachePath) ? "(persistence disabled: unreadable cache)" : _cachePath;
                log.LogInfo($"{LogTag} Initialized ({_store.Count} cached method(s), cache='{pathDisplay}'); arming at first main menu.");
            }
        }
        catch (Exception ex)
        {
            CleanupFailedInit();
            RuntimeGate.Fail(Settings.PrewarmJitMethods, ex, nameof(Init));
            RuntimeGate.MarkUnavailable(Settings.RecordJitMethods, $"disabled: {ex.GetType().Name}");
            RuntimeGate.MarkUnavailable(Settings.JitPrewarmBudgetMs, $"disabled: {ex.GetType().Name}");
        }
    }

    private static void CleanupFailedInit()
    {
        if (_assemblyLoadSubscribed)
        {
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoaded;
            _assemblyLoadSubscribed = false;
        }
        NativeBridge.JitUninstall();
        _store = null;
        _keys = null;
        _cachePath = string.Empty;
        _makeMethodHandle = null;
        _makeTypeHandle = null;
    }

    /// <summary>Main thread. Reconciles live config toggles and <see cref="Settings.DisableAllFixes"/>.</summary>
    public static void Apply()
    {
        if (!_initialized || _shutdownDone || _faulted)
            return;

        ReconcileRecording();
    }

    /// <summary>
    /// Main thread, called from <see cref="LoadingFixes"/> when a raid loading attempt opens
    /// (<c>LocalGameMatching</c>, <c>NetworkGameMatching</c>, or <c>GameReconnect</c>) and as a
    /// belt-and-suspenders hook from <see cref="Plugin"/> on raid start. Never throws.
    /// </summary>
    internal static void OnRaidLoadingStarted()
    {
        if (!_initialized || _shutdownDone || _faulted)
            return;

        try
        {
            if (!_inRaidPhase)
            {
                _inRaidPhase = true;
                NativeBridge.JitSetPhase(inRaid: true);

                if (Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo($"{LogTag} Raid loading started; prewarming and draining paused.");

                EnqueueAsyncSaveIfDirty(force: true);
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"{LogTag} OnRaidLoadingStarted error: {ex.Message}");
        }
    }

    /// <summary>
    /// Main thread, called from <see cref="LoadingFixes"/> if another mod's prefix skipped the raid
    /// entry call before matching began (so <c>OnApplicationLoaded</c> will never fire to restore Menu phase).
    /// </summary>
    internal static void OnRaidLoadingAborted()
    {
        if (!_initialized || _shutdownDone || _faulted)
            return;

        try
        {
            if (_inRaidPhase && !RuntimeGate.InRaid && !LoadingScope.IsLoading)
            {
                _inRaidPhase = false;
                NativeBridge.JitSetPhase(inRaid: false);
                if (Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo($"{LogTag} Raid loading skipped/aborted before start; resumed menu phase.");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"{LogTag} OnRaidLoadingAborted error: {ex.Message}");
        }
    }

    /// <summary>Main thread, every frame from <see cref="Plugin.Update"/>.</summary>
    public static void Tick()
    {
        if (!_initialized || _shutdownDone || _faulted || _store == null || _keys == null)
            return;

        PollAsyncSaveCompletion();

        if (!_armed || _inRaidPhase || RuntimeGate.DisabledAll)
            return;

        // Pause menu work while actively walking around the 3D Hideout / Shooting Range.
        // Native recording stays active so Shooting Range weapon/optic methods are still learned.
        if (IsHideout3DActive())
            return;

        // Defensive fallback if a raid started without LoadingScope firing.
        if (LoadingScope.IsLoading || RuntimeGate.InRaid)
        {
            OnRaidLoadingStarted();
            return;
        }

        ReconcileRecording();

        bool wantPrewarm = IsPrewarmEnabled();
        bool wantRecord = IsRecordEnabled();

        if (wantPrewarm || wantRecord)
        {
            double budgetMs = ResolveBudgetMs();
            JitTimeSlice slice = JitTimeSlice.Start(budgetMs);

            NativeBridge.JitSetThreadSuppressed(true);
            try
            {
                if (wantPrewarm && _prewarmOrder == null)
                    BeginPrewarmPass();

                if (wantRecord)
                    StepRecorder(slice.Portion(RecorderShare));

                if (wantPrewarm && IsPrewarmActive && !slice.IsExpired())
                {
                    if (StepPrewarmer(slice))
                    {
                        LogPrewarmSummary();
                        EnqueueAsyncSaveIfDirty(force: true);
                    }
                }
            }
            catch (Exception ex)
            {
                FaultSession(ex, nameof(Tick));
                return;
            }
            finally
            {
                NativeBridge.JitSetThreadSuppressed(false);
            }
        }

        EnqueueAsyncSaveIfDirty(force: false);
    }

    /// <summary>Called from <see cref="Plugin.OnApplicationQuit"/>.</summary>
    public static void OnApplicationQuit() => Shutdown();

    /// <summary>Idempotent symmetric teardown called from <see cref="Plugin.OnDestroy"/> and <see cref="OnApplicationQuit"/>.</summary>
    public static void Shutdown()
    {
        if (!_initialized || _shutdownDone)
            return;
        _shutdownDone = true;

        try
        {
            if (_assemblyLoadSubscribed)
            {
                AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoaded;
                _assemblyLoadSubscribed = false;
            }

            if (_recordingOn && _store != null && _keys != null)
            {
                NativeBridge.JitSetThreadSuppressed(true);
                try
                {
                    // Detach jit_done FIRST while keeping on_method_free attached so every pointer
                    // drained during FlushRecorderBounded remains actively scrubbed against UAF.
                    // Headless auto-restarts after raid 1 by default and has no interactive window
                    // waiting to close, so give it a larger drain budget to avoid truncating raid 1.
                    NativeBridge.JitStopRecordingForFlush();
                    _recordingOn = false;
                    FlushRecorderBounded(RuntimeGate.IsHeadless ? HeadlessQuitFlushBudgetMs : QuitFlushBudgetMs);
                }
                finally
                {
                    NativeBridge.JitSetThreadSuppressed(false);
                }
            }

            // Now clear all remaining pending + seen pointers and detach on_method_free cleanly.
            NativeBridge.JitUninstall();
            _recordingOn = false;

            // Route final dirty snapshot through the single serialized background writer lane so
            // no late background MoveFileExW can ever collide with or overwrite shutdown data.
            PollAsyncSaveCompletion();
            string? finalPath = null;
            JitMethodEntrySnapshot[]? finalSnapshot = null;
            long finalVersion = -1;
            if (_store != null && _store.Dirty && !string.IsNullOrEmpty(_cachePath))
            {
                finalPath = _cachePath;
                finalSnapshot = _store.SnapshotForSave(out finalVersion);
            }

            bool flushed = Saver.FlushAndStop(finalPath, finalSnapshot, finalVersion, timeoutMs: 5000);
            PollAsyncSaveCompletion();

            if (!flushed && finalSnapshot != null)
            {
                _log?.LogWarning($"{LogTag} Background cache save timed out during shutdown.");
            }
            else if (finalSnapshot != null && Settings.DetailedPatchLogging.Value)
            {
                _log?.LogInfo($"{LogTag} Saved {finalSnapshot.Length} method(s) on shutdown.");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"{LogTag} Shutdown error: {ex.Message}");
        }
        finally
        {
            _initialized = false;
            _armed = false;
            _inRaidPhase = false;
            _prewarmOrder = null;
            _patchedHandles = null;
            _store = null;
            _keys = null;
            _cachePath = string.Empty;
        }
    }

    // -------------------------------------------------------------------------
    // Lifecycle hooks & gates
    // -------------------------------------------------------------------------

    private static void OnApplicationLoadedPostfix()
    {
        if (!_initialized || _shutdownDone || _faulted)
            return;

        try
        {
            bool first = !_armed;
            _armed = true;
            // FIKA Headless can begin loading a raid before a late fire-and-forget OnApplicationLoaded
            // finishes; never clear raid phase while a load or raid is already active.
            bool raidActiveOrLoading = LoadingScope.IsLoading || RuntimeGate.InRaid;
            if (!raidActiveOrLoading)
            {
                _inRaidPhase = false;
                NativeBridge.JitSetPhase(inRaid: false);
            }
            else if (!_inRaidPhase)
            {
                _inRaidPhase = true;
                NativeBridge.JitSetPhase(inRaid: true);
            }
            ReconcileRecording();

            if (Settings.DetailedPatchLogging.Value)
            {
                if (first)
                {
                    ulong dropped = NativeBridge.JitDroppedCount();
                    _log?.LogInfo($"{LogTag} First main menu reached (Headless={RuntimeGate.IsHeadless}, Recording={_recordingOn}, InRaidPhase={_inRaidPhase}, Dropped={dropped}).");
                }
                else
                {
                    _log?.LogInfo($"{LogTag} Returned to main menu (Stored={_store?.Count ?? 0}, Recorded={_recordedStored}, InRaidPhase={_inRaidPhase}).");
                }
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"{LogTag} OnApplicationLoadedPostfix error: {ex.Message}");
        }
    }

    private static void OnAssemblyLoaded(object? sender, AssemblyLoadEventArgs e)
        => Interlocked.Increment(ref _assemblyLoadGeneration);

    private static int GetAssemblyLoadGeneration()
        => Volatile.Read(ref _assemblyLoadGeneration);

    private static bool IsPrewarmEnabled()
        => RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.PrewarmJitMethods);

    private static bool IsRecordEnabled()
        => RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.RecordJitMethods);

    private static bool IsPrewarmActive => _prewarmOrder != null && _prewarmIndex < _prewarmOrder.Length;

    private static double ResolveBudgetMs()
    {
        if (RuntimeGate.IsHeadless)
            return HeadlessBudgetMs;

        float raw = Settings.JitPrewarmBudgetMs.Value;
        if (float.IsNaN(raw) || float.IsInfinity(raw))
            return DefaultBudgetMs;

        return Math.Clamp(raw, 0.5f, 16.0f);
    }

    private static void ReconcileRecording()
    {
        bool want = _armed && !RuntimeGate.DisabledAll && !_faulted && IsRecordEnabled();
        if (want == _recordingOn)
            return;

        _recordingOn = want;
        NativeBridge.JitSetRecording(want);
    }

    private static void FaultSession(Exception ex, string context)
    {
        _faulted = true;
        if (_recordingOn)
        {
            NativeBridge.JitSetRecording(false);
            _recordingOn = false;
        }
        RuntimeGate.Fail(Settings.PrewarmJitMethods, ex, context);
        RuntimeGate.MarkUnavailable(Settings.RecordJitMethods, $"disabled: fault in {context}");
        RuntimeGate.MarkUnavailable(Settings.JitPrewarmBudgetMs, $"disabled: fault in {context}");
    }

    private static bool IsHideout3DActive()
    {
        if (RuntimeGate.IsHeadless || !RuntimeGate.InHideout)
            return false;

        try
        {
            if (!Singleton<PlayerCameraController>.Instantiated)
                return false;

            EftScreenManager? mgr = EftScreenManager._instance;
            if (mgr?.CurrentScreenController == null)
                return false;

            EEftScreenType screen = mgr.CurrentScreenController.ScreenType;
            return screen == EEftScreenType.Hideout || screen == EEftScreenType.BattleUI;
        }
        catch
        {
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // Recorder & Prewarmer (1-at-a-time drain: zero cross-frame raw pointers)
    // -------------------------------------------------------------------------

    private static void StepRecorder(JitTimeSlice slice)
    {
        int handled = 0;
        while (true)
        {
            if (handled > 0 && slice.IsExpired())
                return;

            if (NativeBridge.JitDrain(SingleRecordBuffer, 1) <= 0)
                return;

            HandleRecorded(in SingleRecordBuffer[0]);
            SingleRecordBuffer[0] = default;
            handled++;
        }
    }

    private static void FlushRecorderBounded(double maxMs)
    {
        JitTimeSlice slice = JitTimeSlice.Start(maxMs);
        while (!slice.IsExpired())
        {
            if (NativeBridge.JitDrain(SingleRecordBuffer, 1) <= 0)
                return;

            HandleRecorded(in SingleRecordBuffer[0]);
            SingleRecordBuffer[0] = default;
        }
    }

    private static void HandleRecorded(in JitRecord record)
    {
        if (record.Method == IntPtr.Zero || _keys == null || _store == null)
        {
            _recordedSkipped++;
            return;
        }

        try
        {
            MethodBase? resolved = ResolveNativeMethod(record.Method);
            if (resolved == null)
            {
                _recordedSkipped++;
                return;
            }

            JitMethodKey key = _keys.KeyOf(resolved);
            if (_store.Add(key, record.Tier))
                _recordedStored++;
        }
        catch (Exception)
        {
            // Expected for open generics, dynamic/DMD/excluded assemblies, or synthetic methods.
            _recordedSkipped++;
        }
    }

    private static void BeginPrewarmPass()
    {
        if (_store == null)
            return;

        _prewarmOrder = _store.BuildPrewarmOrder(out int quarantined);
        _prewarmIndex = 0;
        _prewarmSkipped = quarantined;
        _prewarmCompiled = 0;
        _prewarmEvicted = 0;
        _prewarmQuarantined = 0;
        _prewarmElapsedTicks = 0;
        _firstCompileFailure = null;
        _patchedHandles = _prewarmOrder.Length > 0 ? SnapshotPatchedHandles() : null;

        if (Settings.DetailedPatchLogging.Value)
        {
            _log?.LogInfo($"{LogTag} Prewarm pass started: {_prewarmOrder.Length} method(s) queued, {quarantined} quarantined.");
        }
    }

    private static bool StepPrewarmer(JitTimeSlice slice)
    {
        if (_prewarmOrder == null || _prewarmIndex >= _prewarmOrder.Length)
            return false;

        long started = Stopwatch.GetTimestamp();
        int handled = 0;
        while (_prewarmIndex < _prewarmOrder.Length)
        {
            if (handled > 0 && slice.IsExpired())
                break;

            HandlePrewarmEntry(_prewarmOrder[_prewarmIndex++]);
            handled++;
        }

        _prewarmElapsedTicks += Stopwatch.GetTimestamp() - started;
        if (_prewarmIndex < _prewarmOrder.Length)
            return false;

        _patchedHandles = null;
        return true;
    }

    private static void HandlePrewarmEntry(JitMethodEntry entry)
    {
        if (_store == null || _keys == null)
            return;

        if (entry.Evicted || entry.Quarantined)
        {
            _prewarmSkipped++;
            return;
        }

        JitResolveStatus status = _keys.Resolve(entry.ParsedKey, out MethodBase? method, out _);
        if (status == JitResolveStatus.AssemblyUnavailable)
        {
            // Lazy-loaded or external assembly not yet loaded at first main menu: skip without evicting.
            _prewarmSkipped++;
            return;
        }

        if (status != JitResolveStatus.Resolved || method == null)
        {
            _store.Evict(entry);
            _prewarmEvicted++;
            return;
        }

        try
        {
            if (!JitReflectionKeys.IsCompilableForPrewarm(method) || IsHarmonyPatched(method))
            {
                _prewarmSkipped++;
                return;
            }

            method.MethodHandle.GetFunctionPointer();
            _prewarmCompiled++;
        }
        catch (Exception ex)
        {
            _store.Quarantine(entry);
            _prewarmQuarantined++;
            _firstCompileFailure ??= entry.Key + ": " + ex.GetType().Name + ": " + ex.Message;
        }
    }

    private static bool IsHarmonyPatched(MethodBase method)
    {
        if (_patchedHandles != null && _patchedHandles.Contains(method.MethodHandle.Value))
            return true;

        // Zero-allocation lookup for unpatched methods; catches Harmony patches installed lazily after pass start.
        return Harmony.GetPatchInfo(method) != null;
    }

    private static HashSet<IntPtr> SnapshotPatchedHandles()
    {
        var handles = new HashSet<IntPtr>();
        try
        {
            foreach (MethodBase method in Harmony.GetAllPatchedMethods())
            {
                if (method != null && method is not DynamicMethod)
                    handles.Add(method.MethodHandle.Value);
            }
        }
        catch
        {
            // Harmony.GetPatchInfo(method) still guards each method live.
        }
        return handles;
    }

    private static void LogPrewarmSummary()
    {
        if (!Settings.DetailedPatchLogging.Value)
            return;

        double ms = _prewarmElapsedTicks * 1000.0 / Stopwatch.Frequency;
        string failureSuffix = _firstCompileFailure == null ? string.Empty : $"; first failure: {_firstCompileFailure}";
        _log?.LogInfo(
            $"{LogTag} Prewarm pass finished: compiled={_prewarmCompiled}, skipped={_prewarmSkipped}, "
            + $"evicted={_prewarmEvicted}, quarantined={_prewarmQuarantined}, elapsed={ms:F0} ms{failureSuffix}.");
    }

    // -------------------------------------------------------------------------
    // Async Persistence & Migration
    // -------------------------------------------------------------------------

    private static void EnqueueAsyncSaveIfDirty(bool force)
    {
        if (_store == null || !_store.Dirty || string.IsNullOrEmpty(_cachePath))
            return;

        long now = Stopwatch.GetTimestamp();
        if (!force && (Saver.IsBusy || (now - _lastSaveTicks) < SaveIntervalSeconds * Stopwatch.Frequency))
            return;

        _lastSaveTicks = now;
        JitMethodEntrySnapshot[] snapshot = _store.SnapshotForSave(out long version);
        Saver.Enqueue(_cachePath, snapshot, version);
    }

    private static void PollAsyncSaveCompletion()
    {
        if (!Saver.TryConsumeCompleted(out long savedVersion, out Exception? error))
            return;

        if (savedVersion >= 0 && _store != null)
        {
            _store.MarkCleanIfUnchanged(savedVersion);
            _saveFailureLogged = false;
        }

        if (error != null && !_saveFailureLogged)
        {
            _saveFailureLogged = true;
            _log?.LogWarning($"{LogTag} Background cache save failed (will retry): {error.Message}");
        }
    }

    private static JitMethodStore LoadOrMigrateStore(
        string cachePath,
        ISet<string> excludedAssemblies,
        ManualLogSource log,
        out bool persistenceAllowed)
    {
        persistenceAllowed = true;

        if (File.Exists(cachePath))
        {
            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    JitMethodStore loaded = JitMethodStoreFile.Load(cachePath, out int malformed);
                    int stripped = loaded.RemoveExcludedAssemblies(excludedAssemblies);
                    if (malformed > 0)
                        log.LogWarning($"{LogTag} Dropped {malformed} malformed line(s) from JIT cache.");
                    if (stripped > 0 && Settings.DetailedPatchLogging.Value)
                        log.LogInfo($"{LogTag} Stripped {stripped} excluded self/legacy method(s) from JIT cache.");
                    return loaded;
                }
                catch (InvalidDataException ex)
                {
                    log.LogWarning($"{LogTag} Existing JIT cache '{cachePath}' is corrupt ({ex.Message}); moving aside and starting fresh.");
                    TryMoveCorruptAside(cachePath);
                    return new JitMethodStore();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt < maxAttempts)
                    {
                        Thread.Sleep(20 * attempt);
                        continue;
                    }

                    // Transient lock/permission error: never overwrite an unreadable existing cache file.
                    log.LogWarning($"{LogTag} Existing JIT cache '{cachePath}' could not be read ({ex.Message}); running with persistence disabled this session to protect the existing cache.");
                    persistenceAllowed = false;
                    return new JitMethodStore();
                }
            }
        }

        // One-time read-only import from standalone FuckThisJIT cache if present (never mutates the old file).
        string legacyPath = Path.Combine(BepInEx.Paths.ConfigPath, LegacyFtjAssemblyName, "cache", "methods.tsv");
        if (File.Exists(legacyPath))
        {
            try
            {
                JitMethodStore migrated = JitMethodStoreFile.Load(legacyPath, out int malformed);
                int stripped = migrated.RemoveExcludedAssemblies(excludedAssemblies);
                if (migrated.Count > 0)
                {
                    migrated.ForceDirty();
                    try
                    {
                        JitMethodStoreFile.Save(cachePath, migrated);
                        log.LogInfo(
                            $"{LogTag} Imported {migrated.Count} learned method(s) from legacy FuckThisJIT cache into '{cachePath}' "
                            + $"(filtered {stripped} excluded, {malformed} malformed; original file left untouched).");
                    }
                    catch (Exception saveEx)
                    {
                        // Keep the imported in-memory store dirty so background persistence retries cleanly.
                        log.LogWarning(
                            $"{LogTag} Imported {migrated.Count} method(s) from legacy FuckThisJIT cache in memory, "
                            + $"but initial save failed ({saveEx.Message}); will retry in background.");
                    }
                }
                return migrated;
            }
            catch (Exception ex)
            {
                log.LogWarning($"{LogTag} Could not import legacy FuckThisJIT cache '{legacyPath}' ({ex.Message}); starting fresh.");
            }
        }

        return new JitMethodStore();
    }

    private static void TryMoveCorruptAside(string path)
    {
        try
        {
            string backup = path + ".corrupt";
            if (File.Exists(backup))
                File.Delete(backup);
            File.Move(path, backup);
        }
        catch
        {
            // Best-effort backup only.
        }
    }

    // -------------------------------------------------------------------------
    // Native MonoMethod* -> MethodBase resolution & self-test
    // -------------------------------------------------------------------------

    private static MethodBase? ResolveNativeMethod(IntPtr methodPtr)
    {
        if (methodPtr == IntPtr.Zero || _makeMethodHandle == null || _makeTypeHandle == null)
            return null;

        IntPtr declaringTypePtr = NativeBridge.JitMethodDeclaringType(methodPtr);
        if (declaringTypePtr == IntPtr.Zero)
            return null;

        return MethodBase.GetMethodFromHandle(_makeMethodHandle(methodPtr), _makeTypeHandle(declaringTypePtr));
    }

    private static void RunHandleSelfTest()
    {
        MethodInfo? probe = typeof(JitPrewarmOpt).GetMethod(nameof(RunHandleSelfTest), BindingFlags.Static | BindingFlags.NonPublic);
        if (probe == null || probe.DeclaringType == null)
            throw new InvalidOperationException("JIT handle self-test probe method not found.");

        IntPtr methodPtr = probe.MethodHandle.Value;
        IntPtr declaringPtr = NativeBridge.JitMethodDeclaringType(methodPtr);
        if (declaringPtr == IntPtr.Zero || declaringPtr != probe.DeclaringType.TypeHandle.Value)
            throw new InvalidOperationException("EngineFixesJitMethodDeclaringType did not match DeclaringType.TypeHandle.Value.");

        MethodBase? roundTripped = ResolveNativeMethod(methodPtr);
        if (roundTripped == null || roundTripped.MethodHandle.Value != methodPtr)
            throw new InvalidOperationException("RuntimeMethodHandle/RuntimeTypeHandle round-trip failed.");
    }

    private static Func<IntPtr, THandle> CompileHandleCtor<THandle>()
    {
        ConstructorInfo ctor = typeof(THandle).GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(IntPtr) },
            null)
            ?? throw new MissingMethodException(typeof(THandle).FullName + ".ctor(System.IntPtr)");

        var dm = new DynamicMethod(
            "ef_jit_new_" + typeof(THandle).Name,
            typeof(THandle),
            new[] { typeof(IntPtr) },
            typeof(JitPrewarmOpt).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Ret);
        return (Func<IntPtr, THandle>)dm.CreateDelegate(typeof(Func<IntPtr, THandle>));
    }

    private static void MarkAllUnavailable(string reason)
    {
        string text = "disabled: " + reason;
        RuntimeGate.MarkUnavailable(Settings.PrewarmJitMethods, text);
        RuntimeGate.MarkUnavailable(Settings.RecordJitMethods, text);
        RuntimeGate.MarkUnavailable(Settings.JitPrewarmBudgetMs, text);
    }
}
