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
/// paired with bounded 20 ms Manual-mode inventory incremental GC coordination wrapping
/// SPT.Custom's MemoryCollectionPatch on MenuTaskBar.OnScreenChanged.
/// </summary>
internal static class RaidGcController
{
    private const ulong InventorySliceBudgetNanoseconds = 20_000_000UL;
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
        _inventoryWrapAttempted = false;
        _log = null;
        _initialized = false;
    }

    private static void RestoreGcEnabledIfPaused()
    {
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

    private static void OnScreenChangedPostfix(EEftScreenType eftScreenType)
    {
        if (eftScreenType != EEftScreenType.Inventory
            || !RuntimeGate.InRaid
            || RuntimeGate.InHideout
            || !RuntimeGate.IsRaidToggleOn(Settings.PauseRaidGc)
            || !Settings.CoordinateInventoryGc.Value
            || RuntimeGate.IsFailed(Settings.CoordinateInventoryGc))
        {
            _sptDelegate?.Invoke(eftScreenType);
            return;
        }

        try
        {
            if (!HasSufficientRam())
            {
                _sptDelegate?.Invoke(eftScreenType);
                return;
            }

            if (GarbageCollector.GCMode != GarbageCollector.Mode.Disabled || !GarbageCollector.isIncremental)
            {
                _sptDelegate?.Invoke(eftScreenType);
                return;
            }

            long usedBytes = GetManagedHeapBytes();
            int gcBefore = GC.CollectionCount(0);
            if (gcBefore != _lastGcCount || _invBaselineBytes <= 0L || usedBytes < _invBaselineBytes)
            {
                _lastGcCount = gcBefore;
                _invBaselineBytes = usedBytes;
            }

            double now = Time.unscaledTime;
            if (!RaidGcMath.ShouldRunInventorySlice(
                usedBytes,
                _invBaselineBytes,
                now,
                _lastSliceTime,
                Settings.InventoryGcMinGrowthMb.Value,
                Settings.InventoryGcCooldownSec.Value))
            {
                InventorySlicesSkipped++;
                return;
            }

            GarbageCollector.Mode prevMode = GarbageCollector.GCMode;
            try
            {
                GarbageCollector.GCMode = GarbageCollector.Mode.Manual;
                GarbageCollector.CollectIncremental(InventorySliceBudgetNanoseconds);
            }
            finally
            {
                GarbageCollector.GCMode = prevMode;
            }

            InventorySlicesRun++;
            _lastSliceTime = now;

            int gcAfter = GC.CollectionCount(0);
            bool cycleFinished = gcAfter != gcBefore;
            _lastGcCount = gcAfter;
            long afterBytes = cycleFinished || Settings.DetailedPatchLogging.Value
                ? GetManagedHeapBytes()
                : usedBytes;

            if (cycleFinished)
            {
                InventoryCyclesCompleted++;
                _invBaselineBytes = afterBytes;
                _raidBaselineBytes = afterBytes;
            }

            if (Settings.DetailedPatchLogging.Value)
            {
                _log?.LogInfo(
                    $"[RaidGcController] Inventory GC slice ran (managed heap {usedBytes >> 20} -> {afterBytes >> 20} MB, cycle finished: {cycleFinished}).");
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.CoordinateInventoryGc, ex, nameof(OnScreenChangedPostfix));
            _sptDelegate?.Invoke(eftScreenType);
        }
    }
}
