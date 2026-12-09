using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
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
/// <see cref="Settings.DisableAllFixes"/>, or after <see cref="Shutdown"/>.</item>
/// <item>Skips <c>.cctor</c> methods and declaring types with an explicit non-<c>BeforeFieldInit</c>
/// static constructor so <c>GetFunctionPointer()</c> cannot prematurely trigger or permanently poison
/// raid-only static initializers.</item>
/// <item>Pauses prewarming during raid loading, raids, post-raid screens, and active 3D Hideout views
/// (<see cref="PlayerCameraController"/> instantiated), while keeping recording active in Hideout and raids.</item>
/// <item>Serializes and writes the cache asynchronously on a background thread so large multi-megabyte
/// stores never stall the Unity main thread.</item>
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
    private const int DrainBatchSize = 32;

    private static readonly JitAsyncStoreSaver Saver = new();
    private static readonly JitRecord[] DrainBatch = new JitRecord[DrainBatchSize];

    private static ManualLogSource? _log;
    private static string _cachePath = string.Empty;
    private static JitMethodStore? _store;
    private static JitReflectionKeys? _keys;
    private static Func<IntPtr, RuntimeMethodHandle>? _makeMethodHandle;
    private static Func<IntPtr, RuntimeTypeHandle>? _makeTypeHandle;

    private static bool _initialized;
    private static bool _shutdownDone;
    private static bool _armed;
    private static bool _inRaidPhase;
    private static bool _recordingOn;
    private static bool _saveFailureLogged;

    // Managed drain batch (discarded immediately on raid start so raw MonoMethod* pointers never age across raids).
    private static int _batchCount;
    private static int _batchIndex;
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
        _armed = false;
        _inRaidPhase = false;
        _recordingOn = false;
        _saveFailureLogged = false;
        _batchCount = 0;
        _batchIndex = 0;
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

        if (!NativeBridge.Available)
            return;

        try
        {
            string ownAssembly = typeof(Plugin).Assembly.GetName().Name ?? "ODT-EngineFixes";
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ownAssembly,
                LegacyFtjAssemblyName,
            };
            _keys = new JitReflectionKeys(excludedAssemblies: excluded, allowEmptyLocation: false);

            // 1. Load or migrate cache BEFORE installing native hooks so corrupt files never leak native state.
            _cachePath = Path.Combine(BepInEx.Paths.CachePath, "ODT-EngineFixes", "JitPrewarmMethods.tsv");
            _store = LoadOrMigrateStore(_cachePath, excluded, log);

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

            // 4. Patch TarkovApplication.OnApplicationLoaded() postfix (25 IL bytes; fires at first main menu and every raid return).
            MethodInfo? onAppLoaded = AccessTools.Method(typeof(TarkovApplication), nameof(TarkovApplication.OnApplicationLoaded), Type.EmptyTypes);
            if (onAppLoaded == null)
            {
                NativeBridge.JitUninstall();
                MarkAllUnavailable("TarkovApplication.OnApplicationLoaded() not found");
                log.LogWarning($"{LogTag} TarkovApplication.OnApplicationLoaded() not found; JIT prewarming disabled.");
                return;
            }

            harmony.Patch(onAppLoaded, postfix: new HarmonyMethod(typeof(JitPrewarmOpt), nameof(OnApplicationLoadedPostfix)));

            _initialized = true;
            if (Settings.DetailedPatchLogging.Value)
            {
                log.LogInfo($"{LogTag} Initialized ({_store.Count} cached method(s), cache='{_cachePath}'); arming at first main menu.");
            }
        }
        catch (Exception ex)
        {
            NativeBridge.JitUninstall();
            _store = null;
            _keys = null;
            RuntimeGate.Fail(Settings.PrewarmJitMethods, ex, nameof(Init));
            RuntimeGate.MarkUnavailable(Settings.RecordJitMethods, $"disabled: {ex.GetType().Name}");
            RuntimeGate.MarkUnavailable(Settings.JitPrewarmBudgetMs, $"disabled: {ex.GetType().Name}");
        }
    }

    /// <summary>Main thread. Reconciles live config toggles and <see cref="Settings.DisableAllFixes"/>.</summary>
    public static void Apply()
    {
        if (!_initialized || _shutdownDone)
            return;

        ReconcileRecording();
    }

    /// <summary>
    /// Main thread, called from <see cref="LoadingFixes"/> when a raid loading attempt opens
    /// (<c>LocalGameMatching</c>, <c>NetworkGameMatching</c>, or <c>GameReconnect</c>).
    /// </summary>
    internal static void OnRaidLoadingStarted()
    {
        if (!_initialized || _shutdownDone)
            return;

        if (!_inRaidPhase)
        {
            _inRaidPhase = true;
            NativeBridge.JitSetPhase(inRaid: true);
            // Never keep raw MonoMethod* pointers in managed memory across an entire raid.
            _batchCount = 0;
            _batchIndex = 0;

            if (Settings.DetailedPatchLogging.Value)
                _log?.LogInfo($"{LogTag} Raid loading started; prewarming and draining paused.");

            EnqueueAsyncSaveIfDirty(force: true);
        }
    }

    /// <summary>Main thread, every frame from <see cref="Plugin.Update"/>.</summary>
    public static void Tick()
    {
        if (!_initialized || _shutdownDone || _store == null || _keys == null)
            return;

        PollAsyncSaveCompletion();

        if (!_armed || _inRaidPhase || RuntimeGate.DisabledAll)
            return;

        // Pause menu work while actively walking around the 3D Hideout / Shooting Range.
        // Native recording stays active so Shooting Range weapon/optic methods are still learned.
        if (IsHideout3DActive())
            return;

        // Defensive fallback: if a raid started without LoadingScope firing (e.g. scope hook unavailable), pause.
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
            double budgetMs = RuntimeGate.IsHeadless
                ? HeadlessBudgetMs
                : Math.Clamp(Settings.JitPrewarmBudgetMs.Value, 0.5f, 16.0f);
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
                _log?.LogWarning($"{LogTag} Frame slice error (non-fatal): {ex.GetType().Name}: {ex.Message}");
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
            if (_recordingOn && _store != null && _keys != null)
            {
                NativeBridge.JitSetThreadSuppressed(true);
                try
                {
                    // Stop recording first so no new records arrive while draining.
                    NativeBridge.JitSetRecording(false);
                    _recordingOn = false;
                    FlushRecorderBounded(QuitFlushBudgetMs);
                }
                finally
                {
                    NativeBridge.JitSetThreadSuppressed(false);
                }
            }

            NativeBridge.JitUninstall();
            _recordingOn = false;
            _batchCount = 0;
            _batchIndex = 0;

            Saver.WaitForIdle(5000);
            PollAsyncSaveCompletion();

            if (_store != null && _store.Dirty && !string.IsNullOrEmpty(_cachePath))
            {
                try
                {
                    JitMethodStoreFile.Save(_cachePath, _store);
                    if (Settings.DetailedPatchLogging.Value)
                        _log?.LogInfo($"{LogTag} Saved {_store.Count} method(s) on shutdown.");
                }
                catch (Exception ex)
                {
                    _log?.LogWarning($"{LogTag} Final cache save failed: {ex.Message}");
                }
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
        }
    }

    // -------------------------------------------------------------------------
    // Lifecycle hooks & gates
    // -------------------------------------------------------------------------

    private static void OnApplicationLoadedPostfix()
    {
        if (!_initialized || _shutdownDone)
            return;

        try
        {
            bool first = !_armed;
            _armed = true;
            _inRaidPhase = false;
            NativeBridge.JitSetPhase(inRaid: false);
            ReconcileRecording();

            if (Settings.DetailedPatchLogging.Value)
            {
                if (first)
                {
                    ulong dropped = NativeBridge.JitDroppedCount();
                    _log?.LogInfo($"{LogTag} First main menu reached (Headless={RuntimeGate.IsHeadless}, Recording={_recordingOn}, Dropped={dropped}).");
                }
                else
                {
                    _log?.LogInfo($"{LogTag} Returned to main menu (Stored={_store?.Count ?? 0}, Recorded={_recordedStored}).");
                }
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"{LogTag} OnApplicationLoadedPostfix error: {ex.Message}");
        }
    }

    private static bool IsPrewarmEnabled()
        => RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.PrewarmJitMethods);

    private static bool IsRecordEnabled()
        => RuntimeGate.IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.RecordJitMethods);

    private static bool IsPrewarmActive => _prewarmOrder != null && _prewarmIndex < _prewarmOrder.Length;

    private static void ReconcileRecording()
    {
        bool want = _armed && !RuntimeGate.DisabledAll && IsRecordEnabled();
        if (want == _recordingOn)
            return;

        _recordingOn = want;
        NativeBridge.JitSetRecording(want);
        if (!want)
        {
            _batchCount = 0;
            _batchIndex = 0;
        }
    }

    private static bool IsHideout3DActive()
    {
        if (RuntimeGate.IsHeadless || !RuntimeGate.InHideout)
            return false;

        try
        {
            return Singleton<PlayerCameraController>.Instantiated;
        }
        catch
        {
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // Recorder & Prewarmer
    // -------------------------------------------------------------------------

    private static void StepRecorder(JitTimeSlice slice)
    {
        int handled = 0;
        while (true)
        {
            if (_batchIndex >= _batchCount)
            {
                _batchIndex = 0;
                _batchCount = NativeBridge.JitDrain(DrainBatch, DrainBatchSize);
                if (_batchCount <= 0)
                    return;
            }

            if (handled > 0 && slice.IsExpired())
                return;

            HandleRecorded(DrainBatch[_batchIndex++]);
            handled++;
        }
    }

    private static void FlushRecorderBounded(double maxMs)
    {
        JitTimeSlice slice = JitTimeSlice.Start(maxMs);
        while (!slice.IsExpired())
        {
            if (_batchIndex >= _batchCount)
            {
                _batchIndex = 0;
                _batchCount = NativeBridge.JitDrain(DrainBatch, DrainBatchSize);
                if (_batchCount <= 0)
                    return;
            }

            HandleRecorded(DrainBatch[_batchIndex++]);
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
            // Expected for open generics, dynamic/ephemeral assemblies, excluded assemblies, or unresolvable synthetic methods.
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
        _patchedHandles = SnapshotPatchedHandles();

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
        bool hasPendingBatch = _batchIndex < _batchCount;
        if (!force && (hasPendingBatch || Saver.IsBusy || (now - _lastSaveTicks) < SaveIntervalSeconds * Stopwatch.Frequency))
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

    private static JitMethodStore LoadOrMigrateStore(string cachePath, ISet<string> excludedAssemblies, ManualLogSource log)
    {
        if (File.Exists(cachePath))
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
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                log.LogWarning($"{LogTag} Existing JIT cache '{cachePath}' could not be read ({ex.Message}); starting with a fresh cache.");
                TryMoveCorruptAside(cachePath);
                return new JitMethodStore();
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
                // Force initial write into EngineFixes' own cache path at the next save point.
                if (migrated.Count > 0)
                {
                    JitMethodStoreFile.Save(cachePath, migrated);
                    log.LogInfo(
                        $"{LogTag} Imported {migrated.Count} learned method(s) from legacy FuckThisJIT cache into '{cachePath}' "
                        + $"(filtered {stripped} excluded, {malformed} malformed; original file left untouched).");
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
