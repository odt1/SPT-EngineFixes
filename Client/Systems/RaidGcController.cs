using System;
using System.Reflection;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.UI;
using EFT.UI.Screens;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Scripting;

namespace EngineFixes.Systems;

/// <summary>
/// Clean-room raid GC pause controller with automatic heap-growth safety valve (RaidGcMath)
/// paired with bounded Manual-mode inventory incremental GC coordination (prefixing
/// SPT.Custom's 1-parameter MemoryCollectionPatch.PatchPostfix on SPT 4.1.6, or postfixing
/// MenuTaskBar.OnScreenChanged directly on SPT 4.1.7+ where SPT disabled and stubbed
/// MemoryCollectionPatch; 20 ms opening slice followed by paced 8 ms continuation slices
/// while Inventory remains open so large 6+ GB modded heaps complete incremental cycles
/// without mid-fight stutters or global unpatching).
/// </summary>
internal static class RaidGcController
{
    private const ulong InventorySliceBudgetNanoseconds = 20_000_000UL;
    private const ulong InventoryContinuationBudgetNanoseconds = 8_000_000UL;
    private const float HeadroomCheckIntervalSec = 2f;
    private const string SptMemoryCollectionPatchType = "SPT.Custom.Patches.MemoryCollectionPatch";
    private const string SptMemoryCollectionPatchMethod = "PatchPostfix";
    private const string InventoryGcHarmonyId = "com.odt.enginefixes.invgc";

    public static long SafetyCollectionsRun;
    public static long InventorySlicesSkipped;
    public static long InventorySlicesRun;
    public static long InventoryCyclesCompleted;
    public static bool InventoryTargetResolved { get; private set; }
    public static bool WrappedSptMemoryCollectionPatch { get; private set; }

    private static ManualLogSource? _log;
    private static bool _initialized;

    // Raid GC pause state
    private static bool _wePausedGc;
    private static bool _loggedInsufficientRam;
    private static bool _loggedNonIncrementalGc;
    private static bool _ramThresholdChecked;
    private static long _raidBaselineBytes;
    private static float _lastHeadroomCheckTime;
    private static int _externalEnabledUnchangedChecks;

    // Inventory incremental GC hook state (SPT 4.1.6 MemoryCollectionPatch prefix or 4.1.7+ MenuTaskBar postfix)
    private static bool _inventoryWrapAttempted;
    private static Harmony? _invGcHarmony;
    private static long _invBaselineBytes;
    private static double _lastSliceTime = -1000.0;
    private static int _lastGcCount;
    private static bool _inventoryCycleInProgress;
    private static bool _inInventoryScreen;
    private static int _visitSlicesRun;
    private static double _visitLastStepTime = -1000.0;
    private static int _visitLastStepFrame = -1;
    private static long _cycleStartBytes;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized || RuntimeGate.IsHeadless)
            return;
        _initialized = true;
        _log = log;
        _lastGcCount = GC.CollectionCount(0);
        // Defer wrapping SPT.Custom.MemoryCollectionPatch until PauseRaidGc + CoordinateInventoryGc
        // are actually enabled (Apply / OnRaidStart), so PauseRaidGc=false leaves SPT's patch untouched.
    }

    public static void OnRaidStart()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        if (!InventoryTargetResolved
            && (IsServerMemorySettingsReady() || RuntimeGate.InRaid)
            && HasSufficientRam()
            && WantsInventoryGcWrap())
        {
            TryWrapInventoryGc();
        }

        long heapBytes = GetManagedHeapBytes();
        _raidBaselineBytes = heapBytes;
        _invBaselineBytes = heapBytes;
        _lastHeadroomCheckTime = Time.unscaledTime;
        _externalEnabledUnchangedChecks = 0;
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
        _externalEnabledUnchangedChecks = 0;
        _lastSliceTime = -1000.0;
        _lastGcCount = GC.CollectionCount(0);
        ResetInventoryCycleState();
    }

    public static void Tick()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        // One-shot check once backend /client/settings populates EFT's RAM floor (25 GB) so a
        // pre-enabled PauseRaidGc config warns and annotates F12 in Main Menu rather than waiting
        // until raid entry.
        if (!_ramThresholdChecked && IsServerMemorySettingsReady())
        {
            _ramThresholdChecked = true;
            if (IsPauseToggleUserRequested() && !HasSufficientRam())
                NotifyInsufficientRamIfNeeded();
        }

        if (!RuntimeGate.InRaid || RuntimeGate.InHideout || !RuntimeGate.IsRaidToggleOn(Settings.PauseRaidGc))
        {
            RestoreGcEnabledIfPaused();
            return;
        }

        if (!HasSufficientRam())
        {
            NotifyInsufficientRamIfNeeded();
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
            // If GC was re-enabled externally (e.g., CoordinateInventoryGc off or another mod),
            // re-pause immediately once a collection completes, or after consecutive unchanged
            // headroom checks so GCMode cannot stay stuck Enabled forever and bypass PauseRaidGc
            // and the headroom safety valve.
            int gcNow = GC.CollectionCount(0);
            if (_wePausedGc && GarbageCollector.GCMode == GarbageCollector.Mode.Enabled)
            {
                bool gcChanged = gcNow != _lastGcCount;
                if (!gcChanged)
                    _externalEnabledUnchangedChecks++;

                if (RaidGcMath.ShouldRepauseAfterExternalEnable(gcChanged, _externalEnabledUnchangedChecks))
                {
                    _externalEnabledUnchangedChecks = 0;
                    if (gcChanged)
                    {
                        long postGcBytes = GetManagedHeapBytes();
                        _raidBaselineBytes = postGcBytes;
                        _invBaselineBytes = postGcBytes;
                        _lastGcCount = gcNow;
                        ResetInventoryCycleState();
                    }
                    GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
                }
                else
                {
                    return;
                }
            }
            else
            {
                _externalEnabledUnchangedChecks = 0;
                if (gcNow != _lastGcCount)
                {
                    long postGcBytes = GetManagedHeapBytes();
                    _lastGcCount = gcNow;
                    _raidBaselineBytes = postGcBytes;
                    _invBaselineBytes = postGcBytes;
                    if (!_inInventoryScreen)
                        ResetInventoryCycleState();
                    else
                        _inventoryCycleInProgress = false;
                }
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

        bool sufficientRam = HasSufficientRam();
        if (IsPauseToggleUserRequested() && !sufficientRam)
            NotifyInsufficientRamIfNeeded();

        if (!InventoryTargetResolved
            && (IsServerMemorySettingsReady() || RuntimeGate.InRaid)
            && sufficientRam
            && WantsInventoryGcWrap())
        {
            TryWrapInventoryGc();
        }

        bool wantPaused = RuntimeGate.InRaid
            && !RuntimeGate.InHideout
            && RuntimeGate.IsRaidToggleOn(Settings.PauseRaidGc)
            && sufficientRam;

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
                    _externalEnabledUnchangedChecks = 0;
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
        _externalEnabledUnchangedChecks = 0;
        _loggedInsufficientRam = false;
        _loggedNonIncrementalGc = false;
        _ramThresholdChecked = false;
        _lastSliceTime = -1000.0;
        _lastGcCount = 0;
        ResetInventoryCycleState();
        _inventoryWrapAttempted = false;
        WrappedSptMemoryCollectionPatch = false;
        _log = null;
        _initialized = false;
    }

    private static void ResetInventoryCycleState()
    {
        _inventoryCycleInProgress = false;
        _inInventoryScreen = false;
        _visitSlicesRun = 0;
        _visitLastStepTime = -1000.0;
        _visitLastStepFrame = -1;
        _cycleStartBytes = 0L;
    }

    private static void RestoreGcEnabledIfPaused()
    {
        ResetInventoryCycleState();
        _externalEnabledUnchangedChecks = 0;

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

    private static bool IsPauseToggleUserRequested()
    {
        return !RuntimeGate.DisabledAll
            && Settings.PauseRaidGc != null
            && Settings.PauseRaidGc.Value
            && !RuntimeGate.IsFailed(Settings.PauseRaidGc)
            && !RuntimeGate.IsUnavailable(Settings.PauseRaidGc);
    }

    private static bool WantsInventoryGcWrap()
    {
        return IsPauseToggleUserRequested()
            && Settings.CoordinateInventoryGc != null
            && Settings.CoordinateInventoryGc.Value
            && !RuntimeGate.IsFailed(Settings.CoordinateInventoryGc)
            && !RuntimeGate.IsUnavailable(Settings.CoordinateInventoryGc);
    }

    private static bool IsServerMemorySettingsReady()
    {
        return InGameMemoryManagement.Settings.GigabytesRequiredToDisableGCDuringRaid > 0
            || Singleton<ClientSettingsConfig>.Instantiated;
    }

    private static bool HasSufficientRam()
    {
        return RaidGcMath.HasSufficientRam(
            InGameMemoryManagement.CurrentMemorySize,
            InGameMemoryManagement.Settings.GigabytesRequiredToDisableGCDuringRaid);
    }

    private static void NotifyInsufficientRamIfNeeded()
    {
        if (_loggedInsufficientRam || Settings.PauseRaidGc == null)
            return;

        if (!IsServerMemorySettingsReady() && !RuntimeGate.InRaid)
            return;

        int rawRequiredGb = InGameMemoryManagement.Settings.GigabytesRequiredToDisableGCDuringRaid;
        float detectedGb = InGameMemoryManagement.CurrentMemorySize;
        if (RaidGcMath.HasSufficientRam(detectedGb, rawRequiredGb))
            return;

        int requiredGb = RaidGcMath.ResolveMinimumRamGb(rawRequiredGb);
        _loggedInsufficientRam = true;
        string reason = $"requires >= {requiredGb} GB usable RAM (detected {detectedGb:F1} GB)";
        _log?.LogWarning($"[RaidGcController] PauseRaidGc {reason}; keeping normal GC active.");
        RuntimeGate.MarkUnavailable(Settings.PauseRaidGc, reason);
        RuntimeGate.QueueWarning($"EngineFixes: Raid GC Pause requires >= {requiredGb} GB usable RAM (detected {detectedGb:F1} GB); keeping normal GC active.");
    }

    private static long GetManagedHeapBytes()
    {
        return GC.GetTotalMemory(forceFullCollection: false);
    }

    // =========================================================================
    // Inventory Incremental GC Coordinator (SPT 4.1.6 MemoryCollectionPatch / 4.1.7+ MenuTaskBar)
    // =========================================================================

    private static MethodInfo? FindActiveSptMemoryCollectionPostfix(MethodInfo menuScreenChanged)
    {
        Patches? patchInfo = Harmony.GetPatchInfo(menuScreenChanged);
        if (patchInfo?.Postfixes == null)
            return null;

        for (int i = 0; i < patchInfo.Postfixes.Count; i++)
        {
            MethodInfo? method = patchInfo.Postfixes[i]?.PatchMethod;
            if (method == null)
                continue;
            if (!string.Equals(method.Name, SptMemoryCollectionPatchMethod, StringComparison.Ordinal))
                continue;
            if (!string.Equals(method.DeclaringType?.FullName, SptMemoryCollectionPatchType, StringComparison.Ordinal))
                continue;

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length == 1 && parameters[0].ParameterType == typeof(EEftScreenType))
                return method;
        }

        return null;
    }

    private static void TryWrapInventoryGc()
    {
        if (InventoryTargetResolved)
            return;

        try
        {
            MethodInfo? menuScreenChanged = AccessTools.Method(
                typeof(MenuTaskBar),
                nameof(MenuTaskBar.OnScreenChanged),
                new[] { typeof(EEftScreenType) });

            if (menuScreenChanged == null)
            {
                if (!_inventoryWrapAttempted && Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo("[RaidGcController] Inventory GC hook deferred: MenuTaskBar.OnScreenChanged(EEftScreenType) not found.");
                _inventoryWrapAttempted = true;
                return;
            }

            // Inspect live Harmony postfixes on MenuTaskBar.OnScreenChanged instead of probing
            // SPT.Custom.Patches.MemoryCollectionPatch directly (avoids spurious HarmonyX warnings on
            // SPT 4.1.7+ where PatchPostfix has 0 parameters and detects if another mod disabled it on 4.1.6).
            MethodInfo? sptPostfix = FindActiveSptMemoryCollectionPostfix(menuScreenChanged);
            if (sptPostfix != null)
            {
                MethodInfo? ourPrefix = AccessTools.Method(
                    typeof(RaidGcController),
                    nameof(MemoryCollectionPatchPrefix));
                if (ourPrefix == null)
                    return;

                Harmony harmony = new Harmony(InventoryGcHarmonyId);
                harmony.Patch(
                    sptPostfix,
                    prefix: new HarmonyMethod(ourPrefix));

                _invGcHarmony = harmony;
                WrappedSptMemoryCollectionPatch = true;
                _lastGcCount = GC.CollectionCount(0);
                InventoryTargetResolved = true;
                _inventoryWrapAttempted = true;

                if (Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo("[RaidGcController] Prefixed active SPT.Custom MemoryCollectionPatch.PatchPostfix for 20 ms Manual inventory GC slices.");
                return;
            }

            // SPT 4.1.7+ (or SPT 4.1.6 with MemoryCollectionPatch disabled): postfix MenuTaskBar.OnScreenChanged
            // directly so opt-in PauseRaidGc still gets bounded Manual inventory slices.
            MethodInfo? ourPostfix = AccessTools.Method(
                typeof(RaidGcController),
                nameof(MenuTaskBarOnScreenChangedPostfix));
            if (ourPostfix == null)
                return;

            Harmony directHarmony = new Harmony(InventoryGcHarmonyId);
            directHarmony.Patch(
                menuScreenChanged,
                postfix: new HarmonyMethod(ourPostfix));

            _invGcHarmony = directHarmony;
            WrappedSptMemoryCollectionPatch = false;
            _lastGcCount = GC.CollectionCount(0);
            InventoryTargetResolved = true;
            _inventoryWrapAttempted = true;

            if (Settings.DetailedPatchLogging.Value)
                _log?.LogInfo("[RaidGcController] Postfixed MenuTaskBar.OnScreenChanged (SPT 4.1.7+ mode) for 20 ms Manual inventory GC slices.");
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
            _invGcHarmony?.UnpatchSelf();
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[RaidGcController] Error unpatching inventory GC hook on shutdown: {ex.Message}");
        }
        finally
        {
            _invGcHarmony = null;
            WrappedSptMemoryCollectionPatch = false;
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

        if (!Settings.CoordinateInventoryGc.Value
            || RuntimeGate.IsFailed(Settings.CoordinateInventoryGc)
            || RuntimeGate.IsUnavailable(Settings.CoordinateInventoryGc))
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

            if (_visitSlicesRun == 0
                && !RaidGcMath.ShouldResumeInventoryCycle(now, _lastSliceTime, Settings.InventoryGcCooldownSec.Value))
            {
                return;
            }

            if (!RaidGcMath.ShouldStepInventoryContinuation(
                _inventoryCycleInProgress,
                _inInventoryScreen,
                _visitSlicesRun,
                now,
                _visitLastStepTime,
                Time.frameCount,
                _visitLastStepFrame))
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
        _visitLastStepFrame = Time.frameCount;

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

    private static bool MemoryCollectionPatchPrefix(bool __runOriginal, EEftScreenType eftScreenType)
    {
        if (!__runOriginal)
        {
            _inInventoryScreen = false;
            return false;
        }

        return HandleInventoryScreenChanged(eftScreenType, isLegacySptWrap: true, nameof(MemoryCollectionPatchPrefix));
    }

    private static void MenuTaskBarOnScreenChangedPostfix(EEftScreenType eftScreenType)
    {
        HandleInventoryScreenChanged(eftScreenType, isLegacySptWrap: false, nameof(MenuTaskBarOnScreenChangedPostfix));
    }

    /// <summary>
    /// Shared inventory-open incremental GC handler. Returns true to let a wrapped SPT 4.1.6
    /// MemoryCollectionPatch run (when EngineFixes is not actively controlling paused raid GC),
    /// or false when handled/suppressed. Ignored by the SPT 4.1.7+ MenuTaskBar postfix.
    /// </summary>
    private static bool HandleInventoryScreenChanged(
        EEftScreenType eftScreenType,
        bool isLegacySptWrap,
        string callerSite)
    {
        if (eftScreenType != EEftScreenType.Inventory)
        {
            _inInventoryScreen = false;
            return true;
        }

        if (!RuntimeGate.InRaid
            || RuntimeGate.InHideout
            || !RuntimeGate.IsRaidToggleOn(Settings.PauseRaidGc)
            || !Settings.CoordinateInventoryGc.Value
            || RuntimeGate.IsFailed(Settings.CoordinateInventoryGc)
            || RuntimeGate.IsUnavailable(Settings.CoordinateInventoryGc))
        {
            _inInventoryScreen = false;
            return true;
        }

        try
        {
            if (!HasSufficientRam())
            {
                _inInventoryScreen = false;
                return true;
            }

            if (GarbageCollector.GCMode != GarbageCollector.Mode.Disabled)
            {
                _inInventoryScreen = false;
                return true;
            }

            if (!GarbageCollector.isIncremental)
            {
                _inInventoryScreen = false;
                InventorySlicesSkipped++;
                if (!_loggedNonIncrementalGc)
                {
                    _loggedNonIncrementalGc = true;
                    string detail = isLegacySptWrap
                        ? "suppressing SPT inventory GC re-enable"
                        : "skipping incremental inventory GC slices";
                    _log?.LogInfo(
                        $"[RaidGcController] Non-incremental GC mode detected (e.g. gc-max-time-slice=0 in boot.config); {detail} so PauseRaidGc remains active.");
                }
                return false;
            }

            long usedBytes = GetManagedHeapBytes();
            int gcBefore = GC.CollectionCount(0);
            if (gcBefore != _lastGcCount)
            {
                _lastGcCount = gcBefore;
                _invBaselineBytes = usedBytes;
                _raidBaselineBytes = usedBytes;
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
                if (resuming)
                {
                    // Stay attached to the open Inventory visit so Tick() resumes continuation
                    // slices once the 5 s resume cooldown elapses, while still skipping the
                    // opening slice during rapid Tab mashing.
                    _inInventoryScreen = true;
                    _visitSlicesRun = 0;
                }
                else
                {
                    _inInventoryScreen = false;
                }
                InventorySlicesSkipped++;
                return false;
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
            return false;
        }
        catch (Exception ex)
        {
            ResetInventoryCycleState();
            RuntimeGate.Fail(Settings.CoordinateInventoryGc, ex, callerSite);
            return true;
        }
    }
}
