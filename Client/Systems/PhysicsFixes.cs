using System;
using System.Reflection;
using System.Threading;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Clean-room physics optimizations verified against EFT 0.16.9.40743:
/// 1. 16x16 Multi-Box Pruning broadphase regions on scene load (LevelPhysicsSettings.ApplySettings).
/// 2. Safe HitCollider layer trigger matrix pruning with loaded + dynamic AssemblyLoad third-party
///    trigger-listener detection and full symmetrical restore.
/// 3. Opt-in steady 60 Hz fixed-step accumulator on PhysicsExtensions.Simulation.SmoothSimulate
///    (backed by PhysicsRateMath).
/// </summary>
internal static class PhysicsFixes
{
    private const int TargetBroadphaseSubdivisions = 16;
    private const float FallbackMaxSmoothPhysicsDt = 0.03f;

    // Layers verified against globalgamemanagers PhysicsManager + Assembly-CSharp:
    // HitCollider (16) only needs SceneQueries (Raycast/OverlapBox); vanilla Triggers (13) listeners
    // match Player layer (8) via PlayersColliders or run explicit HitColliderMask OverlapBox queries.
    private static readonly string[] SafeHitColliderIgnoreLayerNames =
    {
        "Triggers",
        "DisablerCullingObject",
        "HitCollider",
        "Player",
        "Default",
        "Terrain",
        "HighPolyCollider",
        "LowPolyCollider",
        "DoorLowPolyCollider",
        "Loot",
        "Interactive",
    };

    private static readonly string[] SkipAssemblyPrefixes =
    {
        "Assembly-CSharp",
        "Unity",
        "System",
        "mscorlib",
        "Mono",
        "BepInEx",
        "0Harmony",
        "HarmonyX",
        "spt-",
        "SPT.",
        "Comfort",
        "Diz",
        "Newtonsoft",
        "ODT-",
        "ODT.",
        "Sirenix",
        "GPUInstancer",
        "Dissonance",
        "NLog",
        "netstandard",
        "Microsoft",
        "BSG.",
        "bsg.",
        "Cinemachine",
        "DOTween",
        "AmplifyMotion",
        "ConfigurationManager",
        "Meta.XR",
        "Coffee.",
        "JBooth.",
        "Accessibility",
        "Novell",
        "CommonExtensions",
        "AnimationSystem",
        "ItemComponent",
        "ItemTemplate",
        "FilesChecker",
        "LibraryLoaderUtility",
        "Autodesk",
        "FbxBuildTestAssets",
        "com.nvidia",
        "kcp",
        "websocket-sharp",
        "where-allocations",
    };

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _assemblyLoadSubscribed;

    // Broadphase region state
    private static WeakReference<LevelPhysicsSettings>? _regionsOwner;
    private static Bounds _regionBounds;
    private static int _origSubdivisions = 1;
    private static bool _hasRegionState;
    private static bool _appliedFinerRegions;

    // HitCollider trigger matrix state
    private static int _hitColliderLayer = -1;
    private static int[] _safeIgnoreLayers = Array.Empty<int>();
    private static readonly bool[] SavedHitLayerIgnore = new bool[32];
    private static bool _savedHitLayerMatrixValid;
    private static bool _hitTriggersApplied;
    private static int _uncheckedListenerDetected;
    private static bool _uncheckedListenerReported;
    private static volatile string? _detectedListenerDescription;

    // 60 Hz SmoothSimulate accumulator state
    private static float _owedPhysicsTime;

    public static bool UncheckedTriggerListenerDetected => Volatile.Read(ref _uncheckedListenerDetected) != 0;
    public static string? DetectedTriggerListener => _detectedListenerDescription;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _log = log;
        _owedPhysicsTime = 0f;

        ResolveHitColliderLayers();

        // Scan already-loaded assemblies and watch future dynamic plugin loads for third-party trigger listeners.
        ScanLoadedAssembliesForTriggers();
        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
        _assemblyLoadSubscribed = true;

        ReconcileTriggerListenerGuard();

        try
        {
            MethodInfo? applySettings = AccessTools.Method(
                typeof(LevelPhysicsSettings),
                nameof(LevelPhysicsSettings.ApplySettings),
                Type.EmptyTypes);
            if (applySettings == null)
                throw new MissingMethodException(nameof(LevelPhysicsSettings), nameof(LevelPhysicsSettings.ApplySettings));

            MethodInfo postfix = AccessTools.Method(typeof(PhysicsFixes), nameof(LevelPhysicsApplySettingsPostfix))
                ?? throw new MissingMethodException(nameof(PhysicsFixes), nameof(LevelPhysicsApplySettingsPostfix));
            harmony.Patch(applySettings, postfix: new HarmonyMethod(postfix));
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FinerPhysicsBroadphase, ex, nameof(LevelPhysicsSettings.ApplySettings));
        }

        try
        {
            MethodInfo? smoothSimulate = AccessTools.Method(
                typeof(PhysicsExtensions.Simulation),
                nameof(PhysicsExtensions.Simulation.SmoothSimulate),
                new[] { typeof(float) });
            if (smoothSimulate == null)
                throw new MissingMethodException("PhysicsExtensions.Simulation", nameof(PhysicsExtensions.Simulation.SmoothSimulate));

            MethodInfo prefix = AccessTools.Method(typeof(PhysicsFixes), nameof(SmoothSimulatePrefix))
                ?? throw new MissingMethodException(nameof(PhysicsFixes), nameof(SmoothSimulatePrefix));
            harmony.Patch(smoothSimulate, prefix: new HarmonyMethod(prefix));
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.CapRaidPhysics60Hz, ex, nameof(PhysicsExtensions.Simulation.SmoothSimulate));
        }

        Apply();

        if (Settings.DetailedPatchLogging.Value)
            log.LogInfo("[PhysicsFixes] Initialized broadphase, HitCollider trigger-guard, and 60 Hz physics hooks.");
    }

    public static void OnRaidStart()
    {
        _owedPhysicsTime = 0f;
        Apply();
    }

    public static void OnRaidEnd()
    {
        _owedPhysicsTime = 0f;
        RestoreBroadphaseRegionsIfApplied();
        _regionsOwner = null;
        _hasRegionState = false;
        _appliedFinerRegions = false;
        RestoreHitColliderMatrix();
    }

    public static void Apply()
    {
        ReconcileTriggerListenerGuard();
        ApplyBroadphaseRegions();
        ApplyHitColliderMatrix();

        if (!RuntimeGate.InRaid || !RuntimeGate.IsRaidToggleOn(Settings.CapRaidPhysics60Hz))
            _owedPhysicsTime = 0f;
    }

    public static void Shutdown()
    {
        if (_assemblyLoadSubscribed)
        {
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoaded;
            _assemblyLoadSubscribed = false;
        }

        _owedPhysicsTime = 0f;
        RestoreBroadphaseRegionsIfApplied();

        _regionsOwner = null;
        _hasRegionState = false;
        _appliedFinerRegions = false;

        RestoreHitColliderMatrix();
        _savedHitLayerMatrixValid = false;
        Interlocked.Exchange(ref _uncheckedListenerDetected, 0);
        _uncheckedListenerReported = false;
        _detectedListenerDescription = null;
        _log = null;
        _initialized = false;
    }

    private static void RestoreBroadphaseRegionsIfApplied()
    {
        if (_hasRegionState
            && _appliedFinerRegions
            && _regionsOwner != null
            && _regionsOwner.TryGetTarget(out LevelPhysicsSettings? owner)
            && owner != null)
        {
            try
            {
                Physics.RebuildBroadphaseRegions(_regionBounds, _origSubdivisions);
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[PhysicsFixes] Error restoring physics broadphase regions: {ex.Message}");
            }
            _appliedFinerRegions = false;
        }
    }

    // =========================================================================
    // 1. 16x16 Multi-Box Pruning Broadphase Regions
    // =========================================================================

    private static void LevelPhysicsApplySettingsPostfix(LevelPhysicsSettings __instance)
    {
        if (__instance == null)
            return;

        try
        {
            Bounds bounds = __instance.GetGlobalBounds();
            int origSubdivisions = __instance._mbpSubdivisions;
            if (AppEnvironment.Config?.Physics != null && AppEnvironment.Config.Physics.OverrideMBPSettings)
            {
                bounds = AppEnvironment.Config.Physics.OverrideMBPBounds;
                origSubdivisions = AppEnvironment.Config.Physics.OverrideMBPSubdivisions;
            }

            origSubdivisions = Mathf.Clamp(origSubdivisions, 1, TargetBroadphaseSubdivisions);

            _regionsOwner = new WeakReference<LevelPhysicsSettings>(__instance);
            _regionBounds = bounds;
            _origSubdivisions = origSubdivisions;
            _hasRegionState = true;
            _appliedFinerRegions = false;

            ApplyBroadphaseRegions();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FinerPhysicsBroadphase, ex, nameof(LevelPhysicsApplySettingsPostfix));
        }
    }

    private static void ApplyBroadphaseRegions()
    {
        if (!_hasRegionState
            || _regionsOwner == null
            || !_regionsOwner.TryGetTarget(out LevelPhysicsSettings? owner)
            || owner == null)
        {
            return;
        }

        bool wantFiner = RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.FinerPhysicsBroadphase)
            && _origSubdivisions < TargetBroadphaseSubdivisions;

        try
        {
            if (wantFiner && !_appliedFinerRegions)
            {
                Physics.RebuildBroadphaseRegions(_regionBounds, TargetBroadphaseSubdivisions);
                _appliedFinerRegions = true;
                if (Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo($"[PhysicsFixes] Rebuilt MBP broadphase regions: {_origSubdivisions}x{_origSubdivisions} -> {TargetBroadphaseSubdivisions}x{TargetBroadphaseSubdivisions}.");
            }
            else if (!wantFiner && _appliedFinerRegions)
            {
                Physics.RebuildBroadphaseRegions(_regionBounds, _origSubdivisions);
                _appliedFinerRegions = false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FinerPhysicsBroadphase, ex, nameof(ApplyBroadphaseRegions));
        }
    }

    // =========================================================================
    // 2. Auto-Guarded HitCollider Trigger Matrix Prune
    // =========================================================================

    private static void ResolveHitColliderLayers()
    {
        _hitColliderLayer = LayerMask.NameToLayer("HitCollider");
        if (_hitColliderLayer < 0 || _hitColliderLayer >= 32)
        {
            _safeIgnoreLayers = Array.Empty<int>();
            return;
        }

        int[] tmp = new int[SafeHitColliderIgnoreLayerNames.Length];
        int count = 0;
        for (int i = 0; i < SafeHitColliderIgnoreLayerNames.Length; i++)
        {
            int idx = LayerMask.NameToLayer(SafeHitColliderIgnoreLayerNames[i]);
            if (idx >= 0 && idx < 32)
                tmp[count++] = idx;
        }

        _safeIgnoreLayers = new int[count];
        Array.Copy(tmp, _safeIgnoreLayers, count);
    }

    private static void ScanLoadedAssembliesForTriggers()
    {
        Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < loaded.Length; i++)
        {
            if (Volatile.Read(ref _uncheckedListenerDetected) != 0)
                return;
            InspectAssemblyForTriggers(loaded[i]);
        }
    }

    private static void OnAssemblyLoaded(object? sender, AssemblyLoadEventArgs args)
    {
        if (Volatile.Read(ref _uncheckedListenerDetected) != 0 || args?.LoadedAssembly == null)
            return;

        InspectAssemblyForTriggers(args.LoadedAssembly);
    }

    private static void InspectAssemblyForTriggers(Assembly asm)
    {
        if (ShouldSkipAssembly(asm))
            return;

        Type?[] types;
        try
        {
            types = asm.GetTypes();
        }
        catch (ReflectionTypeLoadException rtle)
        {
            types = rtle.Types;
        }
        catch
        {
            return;
        }

        string asmName = asm.GetName().Name ?? "unknown";
        const BindingFlags TriggerFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        for (int i = 0; i < types.Length; i++)
        {
            Type? t = types[i];
            if (t == null || t.IsInterface || t.IsAbstract)
                continue;

            bool hasTrigger = false;
            try
            {
                if (typeof(IPhysicsTrigger).IsAssignableFrom(t))
                {
                    hasTrigger = true;
                }
                else if (typeof(MonoBehaviour).IsAssignableFrom(t))
                {
                    hasTrigger = t.GetMethod("OnTriggerEnter", TriggerFlags) != null
                        || t.GetMethod("OnTriggerStay", TriggerFlags) != null
                        || t.GetMethod("OnTriggerExit", TriggerFlags) != null;
                }
            }
            catch
            {
                continue;
            }

            if (hasTrigger)
            {
                string desc = $"{asmName} ({t.FullName ?? t.Name})";
                // Publish description BEFORE flipping atomic detection latch so main-thread readers see desc.
                Interlocked.CompareExchange(ref _detectedListenerDescription, desc, null);
                if (Interlocked.Exchange(ref _uncheckedListenerDetected, 1) == 0)
                {
                    _log?.LogInfo($"[PhysicsFixes] Third-party physics trigger listener detected in {desc}; disabling SkipUnusedHitTriggers for compatibility.");
                    RuntimeGate.RequestApplyFixes();
                }
                return;
            }
        }
    }

    private static bool ShouldSkipAssembly(Assembly asm)
    {
        if (asm == null || asm.IsDynamic || asm == typeof(PhysicsFixes).Assembly)
            return true;

        string? name = asm.GetName().Name;
        if (string.IsNullOrEmpty(name))
            return true;

        for (int i = 0; i < SkipAssemblyPrefixes.Length; i++)
        {
            if (name.StartsWith(SkipAssemblyPrefixes[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        try
        {
            string location = asm.Location;
            if (!string.IsNullOrEmpty(location))
            {
                string norm = location.Replace('/', '\\');
                if (norm.IndexOf("\\EscapeFromTarkov_Data\\Managed\\", StringComparison.OrdinalIgnoreCase) >= 0
                    || norm.IndexOf("\\BepInEx\\core\\", StringComparison.OrdinalIgnoreCase) >= 0
                    || norm.IndexOf("\\BepInEx\\plugins\\spt\\", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Dynamic or in-memory assemblies may throw on Location; keep scanning them.
        }

        return false;
    }

    private static void ReconcileTriggerListenerGuard()
    {
        if (Volatile.Read(ref _uncheckedListenerDetected) == 0 || _uncheckedListenerReported)
            return;

        _uncheckedListenerReported = true;
        string who = _detectedListenerDescription ?? "external mod";
        RuntimeGate.MarkUnavailable(
            Settings.SkipUnusedHitTriggers,
            $"disabled: trigger listener in {who}");
        RestoreHitColliderMatrix();
    }

    private static void ApplyHitColliderMatrix()
    {
        if (_hitColliderLayer < 0 || _hitColliderLayer >= 32 || _safeIgnoreLayers.Length == 0)
            return;

        bool wantPrune = RuntimeGate.InRaid
            && !RuntimeGate.InHideout
            && Volatile.Read(ref _uncheckedListenerDetected) == 0
            && RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.SkipUnusedHitTriggers);

        try
        {
            if (wantPrune && !_hitTriggersApplied)
            {
                if (!_savedHitLayerMatrixValid)
                {
                    for (int i = 0; i < 32; i++)
                        SavedHitLayerIgnore[i] = Physics.GetIgnoreLayerCollision(_hitColliderLayer, i);
                    _savedHitLayerMatrixValid = true;
                }

                for (int i = 0; i < _safeIgnoreLayers.Length; i++)
                    Physics.IgnoreLayerCollision(_hitColliderLayer, _safeIgnoreLayers[i], true);

                _hitTriggersApplied = true;
            }
            else if (!wantPrune && _hitTriggersApplied)
            {
                RestoreHitColliderMatrix();
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.SkipUnusedHitTriggers, ex, nameof(ApplyHitColliderMatrix));
            RestoreHitColliderMatrix();
        }
    }

    private static void RestoreHitColliderMatrix()
    {
        if (!_hitTriggersApplied || !_savedHitLayerMatrixValid || _hitColliderLayer < 0 || _hitColliderLayer >= 32)
        {
            _hitTriggersApplied = false;
            return;
        }

        try
        {
            for (int i = 0; i < 32; i++)
                Physics.IgnoreLayerCollision(_hitColliderLayer, i, SavedHitLayerIgnore[i]);
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[PhysicsFixes] Error restoring HitCollider collision matrix: {ex.Message}");
        }
        finally
        {
            _hitTriggersApplied = false;
        }
    }

    // =========================================================================
    // 3. Steady 60 Hz Fixed-Step Physics Accumulator (SmoothSimulate)
    // =========================================================================

    private static bool SmoothSimulatePrefix(float deltaTime)
    {
        if (!RuntimeGate.InRaid || !RuntimeGate.IsRaidToggleOn(Settings.CapRaidPhysics60Hz))
            return true;

        try
        {
            if (deltaTime <= 0f || float.IsNaN(deltaTime) || float.IsInfinity(deltaTime))
            {
                _owedPhysicsTime = 0f;
                return true;
            }

            PhysicsExtensions.Simulation._simulationDeltaTimes.AddValue(deltaTime);

            if (!PhysicsExtensions.Simulation.CanRunSimulate)
            {
                _owedPhysicsTime = 0f;
                return false;
            }

            float maxStep = EFTHardSettings.Instance != null
                ? EFTHardSettings.Instance.MaxSmoothPhysicsDeltaTime
                : FallbackMaxSmoothPhysicsDt;

            if (deltaTime >= PhysicsRateMath.TargetStep && _owedPhysicsTime <= 0f)
            {
                float avg = (float)PhysicsExtensions.Simulation._simulationDeltaTimes.Average;
                if (avg > maxStep)
                    avg = maxStep;
                Physics.Simulate(avg);
                return false;
            }

            if (PhysicsRateMath.TryConsumeStep(ref _owedPhysicsTime, deltaTime, maxStep, out float simDt))
                Physics.Simulate(simDt);

            return false;
        }
        catch (Exception ex)
        {
            _owedPhysicsTime = 0f;
            RuntimeGate.Fail(Settings.CapRaidPhysics60Hz, ex, nameof(SmoothSimulatePrefix));
            return true;
        }
    }
}
