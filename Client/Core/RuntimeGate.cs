using System;
using System.Collections.Concurrent;
using System.Threading;
using BepInEx.Configuration;
using BepInEx.Logging;
using EngineFixes.Config;

namespace EngineFixes.Core;

/// <summary>
/// Thread-safe feature gating, Hideout/Raid state tracking, and worker-safe failure isolation.
/// Worker threads may read volatile gates and call Fail() without ever touching Unity APIs.
/// </summary>
internal static class RuntimeGate
{
    private static readonly object GateSync = new();
    private static readonly ConcurrentDictionary<ConfigEntryBase, string> FailedFeatures = new();
    private static readonly ConcurrentDictionary<ConfigEntryBase, string> UnavailableFeatures = new();
    private static readonly ConcurrentDictionary<string, byte> FailedNullContexts = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> PendingWarnings = new();
    private static readonly ConcurrentQueue<(ConfigEntryBase Entry, string Reason)> PendingAnnotations = new();

    private static ManualLogSource? _log;
    private static volatile int _mainThreadId;
    private static int _applyFixesPending;
    private static volatile bool _disabledAll;
    private static volatile bool _inHideout;
    private static volatile bool _inRaid;
    private static volatile bool _isFikaInstalled;
    private static volatile bool _isHeadless;

    // Hot volatile gates for worker-reachable hooks (synced on main thread)
    public static volatile bool GateReuseTlsBuffers;
    public static volatile bool GateReuseEmptyGuiLayout;
    public static volatile bool GateCoalesceAsyncLogTimers;
    public static volatile bool GateTrimVanillaFrameAllocs;
    public static volatile bool GateFixAssetPoolLeaks;
    public static volatile bool GateFlushItemPoolsOnRaidExit;
    public static volatile bool GateCacheCloudCommandBuffers;
    public static volatile bool GateOptimizeLightSystems;
    public static volatile bool GateFixAmbientAndSpawnLeaks;
    public static volatile bool GateOptimizeDeferredDecals;
    public static volatile bool GateTrimIdleGpuPasses;
    public static volatile bool GatePrismExposureScale;
    public static volatile bool GateBloomInputScale;
    public static volatile bool GateFixOpticScopeRendering;
    public static volatile bool GateFastOpticDepthPrepass;
    public static volatile bool GateDisableOpticSsr;
    public static volatile bool GateOptimizeVolumetricLights;
    public static volatile bool GateFixMipStreaming;
    public static volatile bool GateFastMongoIdParse;
    public static volatile bool GateFastItemDeserializer;
    public static volatile bool GateFastWishlistEvents;
    public static volatile bool GateFastHandbookLookup;
    public static volatile bool GateFastFilterPanel;
    public static volatile bool GateTrimTradingItemViewRebuilds;
    public static volatile bool GateFastCompoundExtraSize;
    public static volatile bool GateFastUiBindableEvents;
    public static volatile bool GateReleaseParkedBtrPhysics;
    public static volatile bool GateSkipBtrSuspension;
    public static volatile bool GateReleaseIdleTripwires;
    public static volatile bool GateKeepTransformSyncAfterDeath;
    public static volatile bool GateSmoothViewmodelSway;

    // Section 9: Experimental (Bot Perf Pass) volatile gates
    public static volatile bool GateFixBrokenIndoorTriggers;
    public static volatile bool GateRecoverReplacementIndoorTriggers;
    public static volatile bool GateFixPhysicsEntityLeaks;
    public static volatile bool GateAllowAuditedTriggerMods;
    public static volatile bool GateOptimizeBotCoverSearch;
    public static volatile bool GateFixAiControllerDeadBotLeak;
    public static volatile bool GateSkipDeadMovementRaycast;
    public static volatile bool GateOptimizeMuzzleUpdates;
    public static volatile bool GateSkipThirdPersonFovCoroutines;
    public static volatile bool GateOptimizeBotAndQuestAllocs;
    public static volatile bool GateOptimizeStationaryTriggerSearch;
    public static volatile bool GateOptimizeCombatLoops;

    public static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == _mainThreadId;
    public static bool DisabledAll => _disabledAll;
    public static bool InHideout => _inHideout;
    public static bool InRaid => _inRaid;
    public static bool IsFikaInstalled => _isFikaInstalled;
    public static bool IsHeadless => _isHeadless;

    public static void Init(ManualLogSource log)
    {
        _log = log;
        _mainThreadId = Thread.CurrentThread.ManagedThreadId;
        FailedFeatures.Clear();
        UnavailableFeatures.Clear();
        FailedNullContexts.Clear();
        while (PendingWarnings.TryDequeue(out _)) { }
        while (PendingAnnotations.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _applyFixesPending, 0);
        _inHideout = false;
        _inRaid = false;
        _isFikaInstalled = false;
        _isHeadless = false;
        SyncVolatileGates();
    }

    public static void SetEnvironment(bool fikaInstalled, bool isHeadless)
    {
        _isFikaInstalled = fikaInstalled;
        _isHeadless = isHeadless;
        SyncVolatileGates();
    }

    public static void SetSceneState(bool inRaid, bool inHideout)
    {
        _inRaid = inRaid;
        _inHideout = inHideout;
        SyncVolatileGates();
    }

    public static bool IsFailed(ConfigEntryBase? entry) => entry != null && FailedFeatures.ContainsKey(entry);
    public static bool IsUnavailable(ConfigEntryBase? entry) => entry != null && UnavailableFeatures.ContainsKey(entry);

    private static bool IsBlocked(ConfigEntryBase entry)
        => FailedFeatures.ContainsKey(entry) || UnavailableFeatures.ContainsKey(entry);

    /// <summary>
    /// True when a raid/rendering/culling/physics feature should run (suppressed in Hideout or under A/B pause).
    /// </summary>
    public static bool IsRaidFeatureOn(ConfigEntry<bool> master, ConfigEntry<bool> sub)
    {
        if (_disabledAll || _inHideout)
            return false;
        if (!master.Value || !sub.Value)
            return false;
        return !IsBlocked(master) && !IsBlocked(sub);
    }

    public static bool IsRaidFeatureOn(ConfigEntry<bool> master, ConfigEntryBase sub, bool subEnabled)
    {
        if (_disabledAll || _inHideout)
            return false;
        if (!master.Value || !subEnabled)
            return false;
        return !IsBlocked(master) && !IsBlocked(sub);
    }

    /// <summary>
    /// True when a global/native/alloc/UI feature should run (active in menu, hideout, and raid; suppressed under A/B pause).
    /// </summary>
    public static bool IsGlobalFeatureOn(ConfigEntry<bool> master, ConfigEntry<bool> sub)
    {
        if (_disabledAll)
            return false;
        if (!master.Value || !sub.Value)
            return false;
        return !IsBlocked(master) && !IsBlocked(sub);
    }

    public static bool IsGlobalFeatureOn(ConfigEntry<bool> master, ConfigEntryBase sub, bool subEnabled)
    {
        if (_disabledAll)
            return false;
        if (!master.Value || !subEnabled)
            return false;
        return !IsBlocked(master) && !IsBlocked(sub);
    }

    /// <summary>
    /// True when a standalone standard toggle (like CapRaidPhysics60Hz) should run in raids.
    /// </summary>
    public static bool IsRaidToggleOn(ConfigEntry<bool> toggle)
    {
        if (_disabledAll || _inHideout)
            return false;
        if (!toggle.Value)
            return false;
        return !IsBlocked(toggle);
    }

    public static void SyncVolatileGates()
    {
        lock (GateSync)
        {
            _disabledAll = Settings.DisableAllFixes != null && Settings.DisableAllFixes.Value;

            if (Settings.EnableMemoryAndAllocOpt == null)
                return;

            GateReuseTlsBuffers = IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.ReuseTlsBuffers);
            GateReuseEmptyGuiLayout = IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.ReuseEmptyGuiLayout);
            GateCoalesceAsyncLogTimers = IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.CoalesceAsyncLogTimers);
            GateTrimVanillaFrameAllocs = IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.TrimVanillaFrameAllocs);
            GateFixAssetPoolLeaks = IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FixAssetPoolLeaks);
            GateFlushItemPoolsOnRaidExit = IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.FlushItemPoolsOnRaidExit);
            GateCacheCloudCommandBuffers = IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.CacheCloudCommandBuffers);
            GateOptimizeLightSystems = IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.OptimizeLightSystems);
            GateFixAmbientAndSpawnLeaks = IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks);
            GateOptimizeDeferredDecals = IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.OptimizeDeferredDecals);
            GateTrimIdleGpuPasses = IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.TrimIdleGpuPasses);
            GatePrismExposureScale = Settings.PrismExposureResolutionPercent != null
                && IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.PrismExposureResolutionPercent, Settings.PrismExposureResolutionPercent.Value < 100);
            GateBloomInputScale = Settings.UltimateBloomInputScalePercent != null
                && IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.UltimateBloomInputScalePercent, Settings.UltimateBloomInputScalePercent.Value < 100);
            GateFixOpticScopeRendering = IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixOpticScopeRendering);
            GateFastOpticDepthPrepass = IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FastOpticDepthPrepass);
            GateDisableOpticSsr = IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.DisableOpticSsr);
            GateOptimizeVolumetricLights = IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.OptimizeVolumetricLights);
            GateFixMipStreaming = IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixMipStreaming);

            GateFastMongoIdParse = IsGlobalFeatureOn(Settings.EnableMenuAndUiOpt, Settings.FastMongoIdParse);
            GateFastItemDeserializer = IsGlobalFeatureOn(Settings.EnableMenuAndUiOpt, Settings.FastItemDeserializer);
            GateFastWishlistEvents = IsGlobalFeatureOn(Settings.EnableMenuAndUiOpt, Settings.FastWishlistEvents);
            GateFastHandbookLookup = IsGlobalFeatureOn(Settings.EnableMenuAndUiOpt, Settings.FastHandbookLookup);
            GateFastFilterPanel = IsGlobalFeatureOn(Settings.EnableMenuAndUiOpt, Settings.FastFilterPanel);
            GateTrimTradingItemViewRebuilds = IsGlobalFeatureOn(Settings.EnableMenuAndUiOpt, Settings.TrimTradingItemViewRebuilds);
            GateFastCompoundExtraSize = IsGlobalFeatureOn(Settings.EnableMenuAndUiOpt, Settings.FastCompoundExtraSize);
            GateFastUiBindableEvents = IsGlobalFeatureOn(Settings.EnableMenuAndUiOpt, Settings.FastUiBindableEvents);

            GateReleaseParkedBtrPhysics = IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.ReleaseParkedBtrPhysics);
            GateSkipBtrSuspension = IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.SkipBtrSuspension);
            GateReleaseIdleTripwires = IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.ReleaseIdleTripwires);
            GateKeepTransformSyncAfterDeath = IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.KeepTransformSyncAfterDeath);
            // Active in both raids and the Hideout Shooting Range (disabled on FIKA Headless via MarkUnavailable).
            GateSmoothViewmodelSway = IsGlobalFeatureOn(Settings.EnablePhysicsAndMovement, Settings.SmoothViewmodelSway);

            // Section 9: Experimental (Bot Perf Pass)
            if (Settings.EnableBotPerfExperimental != null)
            {
                GateFixBrokenIndoorTriggers = IsGlobalFeatureOn(Settings.EnableBotPerfExperimental, Settings.FixBrokenIndoorTriggers);
                GateRecoverReplacementIndoorTriggers = GateFixBrokenIndoorTriggers
                    && IsGlobalFeatureOn(Settings.EnableBotPerfExperimental, Settings.RecoverReplacementIndoorTriggers);
                GateFixPhysicsEntityLeaks = IsRaidFeatureOn(Settings.EnableBotPerfExperimental, Settings.FixPhysicsEntityLeaks);
                GateAllowAuditedTriggerMods = IsGlobalFeatureOn(Settings.EnableBotPerfExperimental, Settings.AllowAuditedTriggerMods);
                GateOptimizeBotCoverSearch = IsRaidFeatureOn(Settings.EnableBotPerfExperimental, Settings.OptimizeBotCoverSearch);
                GateFixAiControllerDeadBotLeak = IsRaidFeatureOn(Settings.EnableBotPerfExperimental, Settings.FixAiControllerDeadBotLeak);
                GateSkipDeadMovementRaycast = IsRaidFeatureOn(Settings.EnableBotPerfExperimental, Settings.SkipDeadMovementRaycast);
                GateOptimizeMuzzleUpdates = IsRaidFeatureOn(Settings.EnableBotPerfExperimental, Settings.OptimizeMuzzleUpdates);
                GateSkipThirdPersonFovCoroutines = IsGlobalFeatureOn(Settings.EnableBotPerfExperimental, Settings.SkipThirdPersonFovCoroutines);
                GateOptimizeBotAndQuestAllocs = IsGlobalFeatureOn(Settings.EnableBotPerfExperimental, Settings.OptimizeBotAndQuestAllocs);
                GateOptimizeStationaryTriggerSearch = IsRaidFeatureOn(Settings.EnableBotPerfExperimental, Settings.OptimizeStationaryTriggerSearch);
                GateOptimizeCombatLoops = IsRaidFeatureOn(Settings.EnableBotPerfExperimental, Settings.OptimizeCombatLoops);
            }
        }
    }

    /// <summary>
    /// Marks a feature unavailable with an explicit reason (e.g., yielding to BetterClimbing, FIKA, Headless,
    /// or missing native DLL). Kept distinct from FailedFeatures so telemetry never mistakes expected yields
    /// for runtime crashes. Must be called on the main thread during startup/reconcile.
    /// </summary>
    public static void MarkUnavailable(ConfigEntryBase entry, string reason)
    {
        if (entry == null)
            return;
        if (UnavailableFeatures.TryAdd(entry, reason))
        {
            SyncVolatileGates();
            AnnotateConfigEntry(entry, reason);
            _log?.LogInfo($"[{entry.Definition.Key}] unavailable: {reason}");
        }
    }

    /// <summary>
    /// Safe to call from ANY thread (main, render, job, or thread-pool worker).
    /// Immediately trips the feature off, logs the error, and schedules main-thread reconciliation.
    /// </summary>
    public static void Fail(ConfigEntryBase? entry, Exception ex, string? context = null)
    {
        string ctx = string.IsNullOrEmpty(context) ? "hook" : context!;
        string name = entry != null ? entry.Definition.Key : (context ?? "EngineFixes");
        string reason = $"{ex.GetType().Name}: {ex.Message}";
        bool firstFailure = entry != null
            ? FailedFeatures.TryAdd(entry, reason)
            : FailedNullContexts.TryAdd(ctx, 0);

        if (firstFailure)
        {
            SyncVolatileGates();
            if (entry != null)
                PendingAnnotations.Enqueue((entry, $"failed: {ctx}"));
            _log?.LogError($"[{name}] disabled after runtime error ({ctx}): {ex}");
            PendingWarnings.Enqueue($"EngineFixes disabled '{name}' after an error (see LogOutput.log).");
            Interlocked.Exchange(ref _applyFixesPending, 1);
        }
    }

    public static void FlushPendingAnnotations()
    {
        while (PendingAnnotations.TryDequeue(out var item))
        {
            AnnotateConfigEntry(item.Entry, item.Reason);
        }
    }

    public static void RequestApplyFixes()
    {
        Interlocked.Exchange(ref _applyFixesPending, 1);
    }

    public static bool ConsumeApplyFixesPending()
    {
        return Interlocked.Exchange(ref _applyFixesPending, 0) != 0;
    }

    public static void QueueWarning(string message)
    {
        if (!string.IsNullOrEmpty(message))
            PendingWarnings.Enqueue(message);
    }

    public static bool TryDequeueWarning(out string message)
    {
        return PendingWarnings.TryDequeue(out message);
    }

    public static void AnnotateConfigEntry(ConfigEntryBase entry, string reason)
    {
        if (entry?.Description?.Tags == null)
            return;
        foreach (object tag in entry.Description.Tags)
        {
            if (tag is ConfigurationManagerAttributes attrs)
            {
                attrs.DispName = $"{entry.Definition.Key} ({reason})";
                attrs.ReadOnly = true;
                break;
            }
        }
    }

    public static void ResetAll()
    {
        lock (GateSync)
        {
            FailedFeatures.Clear();
            UnavailableFeatures.Clear();
            FailedNullContexts.Clear();
            while (PendingWarnings.TryDequeue(out _)) { }
            while (PendingAnnotations.TryDequeue(out _)) { }
            Interlocked.Exchange(ref _applyFixesPending, 0);
            _disabledAll = false;
            _inHideout = false;
            _inRaid = false;
            _isFikaInstalled = false;
            _isHeadless = false;
            GateReuseTlsBuffers = false;
            GateReuseEmptyGuiLayout = false;
            GateCoalesceAsyncLogTimers = false;
            GateTrimVanillaFrameAllocs = false;
            GateFixAssetPoolLeaks = false;
            GateFlushItemPoolsOnRaidExit = false;
            GateCacheCloudCommandBuffers = false;
            GateOptimizeLightSystems = false;
            GateFixAmbientAndSpawnLeaks = false;
            GateOptimizeDeferredDecals = false;
            GateTrimIdleGpuPasses = false;
            GatePrismExposureScale = false;
            GateBloomInputScale = false;
            GateFixOpticScopeRendering = false;
            GateFastOpticDepthPrepass = false;
            GateDisableOpticSsr = false;
            GateOptimizeVolumetricLights = false;
            GateFixMipStreaming = false;
            GateFastMongoIdParse = false;
            GateFastItemDeserializer = false;
            GateFastWishlistEvents = false;
            GateFastHandbookLookup = false;
            GateFastFilterPanel = false;
            GateTrimTradingItemViewRebuilds = false;
            GateFastCompoundExtraSize = false;
            GateFastUiBindableEvents = false;
            GateReleaseParkedBtrPhysics = false;
            GateSkipBtrSuspension = false;
            GateReleaseIdleTripwires = false;
            GateKeepTransformSyncAfterDeath = false;
            GateSmoothViewmodelSway = false;
            GateFixBrokenIndoorTriggers = false;
            GateRecoverReplacementIndoorTriggers = false;
            GateFixPhysicsEntityLeaks = false;
            GateAllowAuditedTriggerMods = false;
            GateOptimizeBotCoverSearch = false;
            GateFixAiControllerDeadBotLeak = false;
            GateSkipDeadMovementRaycast = false;
            GateOptimizeMuzzleUpdates = false;
            GateSkipThirdPersonFovCoroutines = false;
            GateOptimizeBotAndQuestAllocs = false;
            GateOptimizeStationaryTriggerSearch = false;
            GateOptimizeCombatLoops = false;
        }
    }
}
