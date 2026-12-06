using System;
using System.Reflection;
using BepInEx.Logging;
using EFT.UI.Screens;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Scripting;

namespace EngineFixes.Systems;

/// <summary>
/// Clean-room raid GC pause controller with automatic heap-growth safety valve (RaidGcMath)
/// paired with bounded Manual-mode inventory incremental GC coordination wrapping
/// SPT.Custom's MemoryCollectionPatch on MenuTaskBar.OnScreenChanged (20 ms opening slice
/// followed by paced 8 ms continuation slices while Inventory remains open so large 6+ GB
/// modded heaps complete incremental cycles without mid-fight stutters).
/// </summary>
internal static class RaidGcController
{
    private const ulong InventorySliceBudgetNanoseconds = 20_000_000UL;
    private const ulong InventoryContinuationBudgetNanoseconds = 8_000_000UL;
    private const float HeadroomCheckIntervalSec = 2f;
    private const string SptPatchSignature = "SPT.Custom.Patches.MemoryCollectionPatch:PatchPostfix";
    private const string InventoryGcHarmonyId = "com.odt.enginefixes.invgc";

    public static long SafetyCollectionsRun;
    public static long InventorySlicesSkipped;
    public static long InventorySlicesRun;
    public static long InventoryCyclesCompleted;
    public static bool InventoryTargetResolved { get; private set; }

    private static ManualLogSource? _log;
    private static bool _initialized;

    // Raid GC pause state
    private static bool _wePausedGc;
    private static long _raidBaselineBytes;
    private static float _lastHeadroomCheckTime;

    // SPT.Custom MemoryCollectionPatch wrapper state
    private static bool _inventoryWrapAttempted;
    private static Harmony? _invGcHarmony;
    private static MethodBase? _onScreenChangedMethod;
    private static MethodInfo? _sptPostfixMethod;
    private static string? _sptPatchOwner;
    private static int _sptPatchPriority = Priority.Normal;
    private static Action<EEftScreenType>? _sptDelegate;
    private static long _invBaselineBytes;
    private static double _lastSliceTime = -1000.0;
    private static int _lastGcCount;
    private static bool _inventoryCycleInProgress;
    private static bool _inInventoryScreen;
    private static int _visitSlicesRun;
    private static double _visitLastStepTime = -1000.0;
    private static long _cycleStartBytes;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized || RuntimeGate.IsHeadless)
            return;
        _initialized = true;
        _log = log;
        _lastGcCount = GC.CollectionCount(0);

        TryWrapInventoryGc();
    }

    public static void OnRaidStart()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        // Retry once on raid start in case SPT.Custom initialized after EngineFixes.
        if (!InventoryTargetResolved)
            TryWrapInventoryGc();

        long heapBytes = GetManagedHeapBytes();
        _raidBaselineBytes = heapBytes;
        _invBaselineBytes = heapBytes;
        _lastHeadroomCheckTime = Time.unscaledTime;
        _lastSliceTime = -1000.0;
        _lastGcCount = GC.CollectionCount(0);
        ResetInventoryCycleState();

        Apply();
    }

    public static void OnRaidEnd()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        RestoreGcEnabledIfPaused();
        _raidBaselineBytes = 0L;
        _invBaselineBytes = 0L;
        _lastHeadroomCheckTime = 0f;
        _lastSliceTime = -1000.0;
        _lastGcCount = GC.CollectionCount(0);
        ResetInventoryCycleState();
    }

    public static void Tick()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        if (!RuntimeGate.InRaid || RuntimeGate.InHideout || !RuntimeGate.IsRaidToggleOn(Settings.PauseRaidGc))
        {
            RestoreGcEnabledIfPaused();
            return;
        }

        if (!HasSufficientRam())
        {
            RestoreGcEnabledIfPaused();
            return;
        }

        float now = Time.unscaledTime;

        if (_inventoryCycleInProgress && _inInventoryScreen)
            TryStepInventoryContinuation(now);

        if (now - _lastHeadroomCheckTime < HeadroomCheckIntervalSec)
            return;
        _lastHeadroomCheckTime = now;

        try
        {
            // If GC was re-enabled externally (e.g., CoordinateInventoryGc off), re-pause once a cycle completes.
            int gcNow = GC.CollectionCount(0);
            if (_wePausedGc && GarbageCollector.GCMode == GarbageCollector.Mode.Enabled)
            {
                if (gcNow != _lastGcCount)
                {
                    long postGcBytes = GetManagedHeapBytes();
                    _raidBaselineBytes = postGcBytes;
                    _invBaselineBytes = postGcBytes;
                    _lastGcCount = gcNow;
                    ResetInventoryCycleState();
                    GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
                }
                return;
            }

            if (GarbageCollector.GCMode != GarbageCollector.Mode.Disabled)
                return;

            long currentBytes = GetManagedHeapBytes();
            if (_raidBaselineBytes <= 0L || currentBytes < _raidBaselineBytes)
                _raidBaselineBytes = currentBytes;

            int headroomGb = Settings.RaidGcHeadroomGb.Value;
            if (!RaidGcMath.ShouldForceSafetyCollect(currentBytes, _raidBaselineBytes, headroomGb))
                return;

            long growthMb = (currentBytes - _raidBaselineBytes) >> 20;
            _log?.LogInfo($"[RaidGcController] Heap grew {growthMb} MB (>= {RaidGcMath.ClampHeadroomGb(headroomGb)} GB limit); running safety GC.");

            try
            {
                GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
                GC.Collect();
                SafetyCollectionsRun++;
            }
            finally
            {
                long afterBytes = GetManagedHeapBytes();
                _raidBaselineBytes = afterBytes;
                _invBaselineBytes = afterBytes;
                _lastGcCount = GC.CollectionCount(0);
                ResetInventoryCycleState();

                if (RuntimeGate.InRaid
                    && !RuntimeGate.InHideout
                    && RuntimeGate.IsRaidToggleOn(Settings.PauseRaidGc)
                    && HasSufficientRam())
                {
                    GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
                    _wePausedGc = true;
                }
                else
                {
                    GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
                    _wePausedGc = false;
                }
            }
        }
        catch (Exception ex)
        {
            RestoreGcEnabledIfPaused();
            RuntimeGate.Fail(Settings.PauseRaidGc, ex, nameof(Tick));
        }
    }

    public static void Apply()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        bool wantPaused = RuntimeGate.InRaid
            && !RuntimeGate.InHideout
            && RuntimeGate.IsRaidToggleOn(Settings.PauseRaidGc)
            && HasSufficientRam();

        if (wantPaused)
        {
            try
            {
                if (!_wePausedGc || GarbageCollector.GCMode != GarbageCollector.Mode.Disabled)
                {
                    long heapBytes = GetManagedHeapBytes();
                    if (_raidBaselineBytes <= 0L || !_wePausedGc)
                        _raidBaselineBytes = heapBytes;
                    if (_invBaselineBytes <= 0L)
                        _invBaselineBytes = heapBytes;

                    _lastGcCount = GC.CollectionCount(0);
                    GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
                    _wePausedGc = true;
                }
            }
            catch (Exception ex)
            {
                RestoreGcEnabledIfPaused();
                RuntimeGate.Fail(Settings.PauseRaidGc, ex, nameof(Apply));
            }
        }
        else
        {
            RestoreGcEnabledIfPaused();
        }
    }

    public static void Shutdown()
    {
        RestoreGcEnabledIfPaused();
        UnwrapInventoryGc();

        _raidBaselineBytes = 0L;
        _invBaselineBytes = 0L;
        _lastHeadroomCheckTime = 0f;
        _lastSliceTime = -1000.0;
        _lastGcCount = 0;
        ResetInventoryCycleState();
        _inventoryWrapAttempted = false;
        _log = null;
        _initialized = false;
    }

    private static void ResetInventoryCycleState()
    {
        _inventoryCycleInProgress = false;
        _inInventoryScreen = false;
        _visitSlicesRun = 0;
        _visitLastStepTime = -1000.0;
        _cycleStartBytes = 0L;
    }

    private static void RestoreGcEnabledIfPaused()
    {
        ResetInventoryCycleState();

        if (!_wePausedGc)
            return;

        try
        {
            if (GarbageCollector.GCMode != GarbageCollector.Mode.Enabled)
                GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[RaidGcController] Error restoring GarbageCollector.GCMode to Enabled: {ex.Message}");
        }
        finally
        {
            _wePausedGc = false;
        }
    }

    private static bool HasSufficientRam()
    {
        return InGameMemoryManagement.CurrentMemorySize >= InGameMemoryManagement.Settings.GigabytesRequiredToDisableGCDuringRaid;
    }

    private static long GetManagedHeapBytes()
    {
        return GC.GetTotalMemory(forceFullCollection: false);
    }

    // =========================================================================
    // Inventory Incremental GC Coordinator (SPT.Custom.MemoryCollectionPatch)
    // =========================================================================

    private static void TryWrapInventoryGc()
    {
        if (InventoryTargetResolved)
            return;

        try
        {
            MethodInfo? onScreenChanged = AccessTools.Method(
                "EFT.UI.MenuTaskBar:OnScreenChanged",
                new[] { typeof(EEftScreenType) });
            MethodInfo? sptPostfix = AccessTools.Method(
                SptPatchSignature,
                new[] { typeof(EEftScreenType) });

            if (onScreenChanged == null || sptPostfix == null)
            {
                if (!_inventoryWrapAttempted && Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo($"[RaidGcController] Inventory GC wrap deferred: {SptPatchSignature} or MenuTaskBar.OnScreenChanged not found.");
                _inventoryWrapAttempted = true;
                return;
            }

            Patches? patchInfo = Harmony.GetPatchInfo(onScreenChanged);
            Patch? sptPatch = null;
            if (patchInfo?.Postfixes != null)
            {
                foreach (Patch p in patchInfo.Postfixes)
                {
                    if (p.PatchMethod == sptPostfix)
                    {
                        sptPatch = p;
                        break;
                    }
                }
            }

            if (sptPatch == null)
            {
                if (!_inventoryWrapAttempted && Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo("[RaidGcController] Inventory GC wrap deferred: SPT.Custom MemoryCollectionPatch is not yet patched on MenuTaskBar.OnScreenChanged.");
                _inventoryWrapAttempted = true;
                return;
            }

            Action<EEftScreenType> sptDelegate = (Action<EEftScreenType>)Delegate.CreateDelegate(
                typeof(Action<EEftScreenType>),
                sptPostfix);

            MethodInfo? ourPostfix = AccessTools.Method(
                typeof(RaidGcController),
                nameof(OnScreenChangedPostfix),
                new[] { typeof(EEftScreenType) });
            if (ourPostfix == null)
                return;

            Harmony harmony = new Harmony(InventoryGcHarmonyId);
            harmony.Unpatch(onScreenChanged, sptPostfix);
            try
            {
                harmony.Patch(
                    onScreenChanged,
                    postfix: new HarmonyMethod(ourPostfix) { priority = sptPatch.priority });
            }
            catch
            {
                // Roll back SPT's MemoryCollectionPatch cleanly if installing our wrapper fails.
                try
                {
                    Harmony restoreHarmony = new Harmony(sptPatch.owner ?? "com.spt.custom");
                    restoreHarmony.Patch(
                        onScreenChanged,
                        postfix: new HarmonyMethod(sptPostfix) { priority = sptPatch.priority });
                }
                catch
                {
                    // Best-effort rollback before propagating to RuntimeGate.Fail.
                }
                throw;
            }

            _invGcHarmony = harmony;
            _onScreenChangedMethod = onScreenChanged;
            _sptPostfixMethod = sptPostfix;
            _sptPatchOwner = sptPatch.owner;
            _sptPatchPriority = sptPatch.priority;
            _sptDelegate = sptDelegate;
            _lastGcCount = GC.CollectionCount(0);
            InventoryTargetResolved = true;
            _inventoryWrapAttempted = true;

            if (Settings.DetailedPatchLogging.Value)
                _log?.LogInfo("[RaidGcController] Wrapped SPT.Custom MemoryCollectionPatch for 20 ms Manual inventory GC slices.");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.CoordinateInventoryGc, ex, nameof(TryWrapInventoryGc));
        }
    }

    private static void UnwrapInventoryGc()
    {
        try
        {
            if (_invGcHarmony != null)
            {
                _invGcHarmony.UnpatchSelf();
                if (_onScreenChangedMethod != null && _sptPostfixMethod != null)
                {
                    new Harmony(_sptPatchOwner ?? "com.SPT.custom").Patch(
                        _onScreenChangedMethod,
                        postfix: new HarmonyMethod(_sptPostfixMethod) { priority = _sptPatchPriority });
                }
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[RaidGcController] Error restoring SPT MemoryCollectionPatch on shutdown: {ex.Message}");
        }
        finally
        {
            _invGcHarmony = null;
            _onScreenChangedMethod = null;
            _sptPostfixMethod = null;
            _sptPatchOwner = null;
            _sptDelegate = null;
            InventoryTargetResolved = false;
        }
    }

    private static bool IsCurrentlyInInventoryScreen()
    {
        EftScreenManager? mgr = EftScreenManager._instance;
        return mgr != null
            && mgr.CurrentScreenController != null
            && mgr.CurrentScreenController.ScreenType == EEftScreenType.Inventory;
    }

    private static void TryStepInventoryContinuation(double now)
    {
        if (!_inventoryCycleInProgress || !_inInventoryScreen)
            return;

        if (!Settings.CoordinateInventoryGc.Value || RuntimeGate.IsFailed(Settings.CoordinateInventoryGc))
        {
            _inInventoryScreen = false;
            return;
        }

        if (!IsCurrentlyInInventoryScreen())
        {
            _inInventoryScreen = false;
            return;
        }

        if (GarbageCollector.GCMode != GarbageCollector.Mode.Disabled || !GarbageCollector.isIncremental)
            return;

        try
        {
            int gcBefore = GC.CollectionCount(0);
            if (gcBefore != _lastGcCount)
            {
                long postBytes = GetManagedHeapBytes();
                _lastGcCount = gcBefore;
                _invBaselineBytes = postBytes;
                _raidBaselineBytes = postBytes;
                _inventoryCycleInProgress = false;
                return;
            }

            if (!RaidGcMath.ShouldStepInventoryContinuation(
                _inventoryCycleInProgress,
                _inInventoryScreen,
                _visitSlicesRun,
                now,
                _visitLastStepTime))
            {
                return;
            }

            RunInventorySlice(
                InventoryContinuationBudgetNanoseconds,
                now,
                GetManagedHeapBytes(),
                gcBefore,
                isOpeningSlice: false);
        }
        catch (Exception ex)
        {
            ResetInventoryCycleState();
            RuntimeGate.Fail(Settings.CoordinateInventoryGc, ex, nameof(TryStepInventoryContinuation));
        }
    }

    private static void RunInventorySlice(
        ulong budgetNs,
        double now,
        long usedBytes,
        int gcBefore,
        bool isOpeningSlice)
    {
        bool moreWork;
        GarbageCollector.Mode prevMode = GarbageCollector.GCMode;
        try
        {
            GarbageCollector.GCMode = GarbageCollector.Mode.Manual;
            moreWork = GarbageCollector.CollectIncremental(budgetNs);
        }
        finally
        {
            GarbageCollector.GCMode = prevMode;
        }

        InventorySlicesRun++;
        _visitSlicesRun++;
        _lastSliceTime = now;
        _visitLastStepTime = now;

        int gcAfter = GC.CollectionCount(0);
        bool collectionIncremented = gcAfter != gcBefore;
        bool cycleDone = !moreWork || collectionIncremented;
        _lastGcCount = gcAfter;

        if (cycleDone)
        {
            _inventoryCycleInProgress = false;
            long afterBytes = GetManagedHeapBytes();
            _invBaselineBytes = afterBytes;
            if (collectionIncremented)
            {
                InventoryCyclesCompleted++;
                _raidBaselineBytes = afterBytes;
            }

            if (Settings.DetailedPatchLogging.Value)
            {
                long startMb = (_cycleStartBytes > 0L ? _cycleStartBytes : usedBytes) >> 20;
                _log?.LogInfo(
                    $"[RaidGcController] Inventory GC cycle finished after {_visitSlicesRun} slice(s) (managed heap {startMb} -> {afterBytes >> 20} MB, collected: {collectionIncremented}).");
            }
        }
        else
        {
            _inventoryCycleInProgress = true;
            if (isOpeningSlice && Settings.DetailedPatchLogging.Value)
            {
                _log?.LogInfo(
                    $"[RaidGcController] Inventory GC slice started (managed heap {usedBytes >> 20} MB; continuing in 8 ms slices while inventory stays open).");
            }
        }
    }

    private static void OnScreenChangedPostfix(EEftScreenType eftScreenType)
    {
        if (eftScreenType != EEftScreenType.Inventory)
        {
            _inInventoryScreen = false;
            _sptDelegate?.Invoke(eftScreenType);
            return;
        }

        if (!RuntimeGate.InRaid
            || RuntimeGate.InHideout
            || !RuntimeGate.IsRaidToggleOn(Settings.PauseRaidGc)
            || !Settings.CoordinateInventoryGc.Value
            || RuntimeGate.IsFailed(Settings.CoordinateInventoryGc))
        {
            _inInventoryScreen = false;
            _sptDelegate?.Invoke(eftScreenType);
            return;
        }

        try
        {
            if (!HasSufficientRam())
            {
                _inInventoryScreen = false;
                _sptDelegate?.Invoke(eftScreenType);
                return;
            }

            if (GarbageCollector.GCMode != GarbageCollector.Mode.Disabled || !GarbageCollector.isIncremental)
            {
                _inInventoryScreen = false;
                _sptDelegate?.Invoke(eftScreenType);
                return;
            }

            long usedBytes = GetManagedHeapBytes();
            int gcBefore = GC.CollectionCount(0);
            if (gcBefore != _lastGcCount)
            {
                _lastGcCount = gcBefore;
                _invBaselineBytes = usedBytes;
                _inventoryCycleInProgress = false;
            }
            else if (_invBaselineBytes <= 0L || usedBytes < _invBaselineBytes)
            {
                _invBaselineBytes = usedBytes;
            }

            double now = Time.unscaledTime;
            bool resuming = _inventoryCycleInProgress;
            bool shouldRun = resuming
                ? RaidGcMath.ShouldResumeInventoryCycle(now, _lastSliceTime, Settings.InventoryGcCooldownSec.Value)
                : RaidGcMath.ShouldRunInventorySlice(
                    usedBytes,
                    _invBaselineBytes,
                    now,
                    _lastSliceTime,
                    Settings.InventoryGcMinGrowthMb.Value,
                    Settings.InventoryGcCooldownSec.Value);

            if (!shouldRun)
            {
                _inInventoryScreen = false;
                InventorySlicesSkipped++;
                return;
            }

            _inInventoryScreen = true;
            _visitSlicesRun = 0;
            if (!resuming)
                _cycleStartBytes = usedBytes;

            RunInventorySlice(
                resuming ? InventoryContinuationBudgetNanoseconds : InventorySliceBudgetNanoseconds,
                now,
                usedBytes,
                gcBefore,
                isOpeningSlice: true);
        }
        catch (Exception ex)
        {
            ResetInventoryCycleState();
            RuntimeGate.Fail(Settings.CoordinateInventoryGc, ex, nameof(OnScreenChangedPostfix));
            _sptDelegate?.Invoke(eftScreenType);
        }
    }
}
