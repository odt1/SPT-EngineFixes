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
    private static readonly ConcurrentDictionary<ConfigEntryBase, string> FailedFeatures = new();
    private static readonly ConcurrentQueue<string> PendingWarnings = new();

    private static ManualLogSource? _log;
    private static int _mainThreadId;
    private static volatile bool _applyFixesPending;
    private static volatile bool _disabledAll;
    private static volatile bool _inHideout;
    private static volatile bool _inRaid;
    private static volatile bool _isFikaInstalled;
    private static volatile bool _isHeadless;

    // Hot volatile gates for worker-reachable hooks (synced on main thread)
    public static volatile bool GateReuseTlsBuffers;
    public static volatile bool GateReuseEmptyGuiLayout;
    public static volatile bool GateTrimVanillaFrameAllocs;
    public static volatile bool GateCacheCloudCommandBuffers;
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
        while (PendingWarnings.TryDequeue(out _)) { }
        _applyFixesPending = false;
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

    /// <summary>
    /// True when a raid/rendering/culling/physics feature should run (suppressed in Hideout or under A/B pause).
    /// </summary>
    public static bool IsRaidFeatureOn(ConfigEntry<bool> master, ConfigEntry<bool> sub)
    {
        if (_disabledAll || _inHideout)
            return false;
        if (!master.Value || !sub.Value)
            return false;
        return !FailedFeatures.ContainsKey(master) && !FailedFeatures.ContainsKey(sub);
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
        return !FailedFeatures.ContainsKey(master) && !FailedFeatures.ContainsKey(sub);
    }

    /// <summary>
    /// True when a standalone standard toggle (like PauseRaidGc or CapRaidPhysics60Hz) should run in raids.
    /// </summary>
    public static bool IsRaidToggleOn(ConfigEntry<bool> toggle)
    {
        if (_disabledAll || _inHideout)
            return false;
        if (!toggle.Value)
            return false;
        return !FailedFeatures.ContainsKey(toggle);
    }

    public static void SyncVolatileGates()
    {
        _disabledAll = Settings.DisableAllFixes != null && Settings.DisableAllFixes.Value;

        if (Settings.EnableMemoryAndAllocOpt == null)
            return;

        GateReuseTlsBuffers = IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.ReuseTlsBuffers);
        GateReuseEmptyGuiLayout = IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.ReuseEmptyGuiLayout);
        GateTrimVanillaFrameAllocs = IsGlobalFeatureOn(Settings.EnableMemoryAndAllocOpt, Settings.TrimVanillaFrameAllocs);
        GateCacheCloudCommandBuffers = IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.CacheCloudCommandBuffers);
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
    }

    /// <summary>
    /// Marks a feature unavailable with an explicit reason (e.g., yielding to BetterClimbing or missing native DLL).
    /// Must be called on the main thread during startup/reconcile.
    /// </summary>
    public static void MarkUnavailable(ConfigEntryBase entry, string reason)
    {
        if (entry == null)
            return;
        if (FailedFeatures.TryAdd(entry, reason))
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
        string name = entry != null ? entry.Definition.Key : (context ?? "EngineFixes");
        string reason = $"{ex.GetType().Name}: {ex.Message}";
        if (entry == null || FailedFeatures.TryAdd(entry, reason))
        {
            SyncVolatileGates();
            _log?.LogError($"[{name}] disabled after runtime error ({context ?? "hook"}): {ex}");
            PendingWarnings.Enqueue($"EngineFixes disabled '{name}' after an error (see LogOutput.log).");
            _applyFixesPending = true;
        }
    }

    public static void RequestApplyFixes()
    {
        _applyFixesPending = true;
    }

    public static bool ConsumeApplyFixesPending()
    {
        if (!_applyFixesPending)
            return false;
        _applyFixesPending = false;
        return true;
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
        FailedFeatures.Clear();
        while (PendingWarnings.TryDequeue(out _)) { }
        _applyFixesPending = false;
        _disabledAll = false;
        _inHideout = false;
        _inRaid = false;
        _isFikaInstalled = false;
        _isHeadless = false;
        GateReuseTlsBuffers = false;
        GateReuseEmptyGuiLayout = false;
        GateTrimVanillaFrameAllocs = false;
        GateCacheCloudCommandBuffers = false;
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
    }
}
