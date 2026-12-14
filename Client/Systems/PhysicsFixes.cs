using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using Mono.Cecil;
using Mono.Cecil.Cil;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Clean-room physics optimizations verified against EFT 0.16.9.40743:
/// 1. 16x16 Multi-Box Pruning broadphase regions on scene load (LevelPhysicsSettings.ApplySettings).
/// 2. Safe HitCollider (16) vs Triggers (13) matrix pruning with loaded + dynamic AssemblyLoad
///    third-party trigger-listener detection, raid-start retry for deferred dependencies, and
///    exact flipped-bit restore.
/// 3. Opt-in steady 60 Hz fixed-step accumulator on PhysicsExtensions.Simulation.SmoothSimulate
///    (backed by PhysicsRateMath).
/// </summary>
internal static class PhysicsFixes
{
    private const int TargetBroadphaseSubdivisions = 16;
    private const float FallbackMaxSmoothPhysicsDt = 0.03f;

    // Verified against globalgamemanagers PhysicsManager.m_LayerCollisionMatrix:
    // Layer 16 (HitCollider) collides only with Layer 13 (Triggers) among named layers (all other
    // named layers are already ignored in vanilla). Restricting mutations to Triggers avoids
    // clobbering any third-party mod that enables HitCollider OnCollision* pairs on other layers.
    private static readonly string[] SafeHitColliderIgnoreLayerNames =
    {
        "Triggers",
    };

    // Tight fallback denylist used ONLY when Assembly.Location is empty/unreadable.
    // Third-party assemblies residing under BepInEx\plugins\ (outside \BepInEx\plugins\spt\) are
    // never skipped by name prefix so mods named SPT.*, spt-*, Unity*, etc. are always scanned.
    private static readonly string[] FallbackSkipExactNames =
    {
        "mscorlib",
        "netstandard",
        "System",
        "UnityEngine",
        "0Harmony",
        "BepInEx",
        "Assembly-CSharp",
        "Assembly-CSharp-firstpass",
        "spt-common",
        "spt-core",
        "spt-custom",
        "spt-debugging",
        "spt-reflection",
        "spt-singleplayer",
    };

    private static readonly string[] FallbackSkipPrefixes =
    {
        "System.",
        "Mono.",
        "UnityEngine.",
        "HarmonyX",
        "BepInEx.",
    };

    private static ManualLogSource? _log;
    private static int _initializedFlag;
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
    private static uint _flippedLayerMask;
    private static bool _hitTriggersApplied;
    private static int _uncheckedListenerDetected;
    private static bool _uncheckedListenerReported;
    private static volatile string? _detectedListenerDescription;
    private static int _auditedListenerDetected;
    private static bool _auditedListenerLogged;
    private static bool _auditedBlockLogged;
    private static volatile string? _detectedAuditedListenerDescription;

    // Main-thread assembly inspection state (OnAssemblyLoaded only enqueues; never calls GetTypes()
    // synchronously inside Assembly.LoadFile before a plugin's Awake/AssemblyResolve runs).
    private static readonly ConcurrentQueue<Assembly> PendingAssemblies = new();
    private static readonly HashSet<Assembly> ScannedAssemblies = new();
    private static readonly HashSet<Assembly> RetryOnRaidStartAssemblies = new();

    // 60 Hz SmoothSimulate accumulator state
    private static float _owedPhysicsTime;
    private static bool _loggedFikaPhysicsYield;

    public static bool UncheckedTriggerListenerDetected => Volatile.Read(ref _uncheckedListenerDetected) != 0;
    public static string? DetectedTriggerListener => _detectedListenerDescription;
    public static bool AuditedTriggerListenerDetected => Volatile.Read(ref _auditedListenerDetected) != 0;
    public static string? DetectedAuditedTriggerListener => _detectedAuditedListenerDescription;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (Interlocked.Exchange(ref _initializedFlag, 1) != 0)
            return;
        _log = log;
        _owedPhysicsTime = 0f;
        _loggedFikaPhysicsYield = false;
        _flippedLayerMask = 0;
        _hitTriggersApplied = false;

        ResolveHitColliderLayers();

        // Subscribe BEFORE initial enumeration so no dynamically loaded assembly is missed in the
        // window between GetAssemblies() and event hookup.
        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
        _assemblyLoadSubscribed = true;

        ScanLoadedAssembliesForTriggers();
        ScanHarmonyTriggerPatches();
        ReconcileTriggerListenerGuard();

        if (RuntimeGate.IsFikaInstalled && Settings.CapRaidPhysics60Hz != null)
        {
            RuntimeGate.MarkUnavailable(Settings.CapRaidPhysics60Hz, "disabled: FIKA multiplayer");
        }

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
        // All BepInEx plugins have completed Awake() by raid start: drain any newly loaded
        // assemblies, retry any that previously hit ReflectionTypeLoadException, and inspect
        // Harmony patches on vanilla OnTrigger* targets before pruning.
        DrainPendingAssemblies();
        RetryDeferredAssembliesForRaidStart();
        ScanHarmonyTriggerPatches();
        Apply();
    }

    public static void OnRaidEnd(bool preserveActiveSceneConfig = false)
    {
        _owedPhysicsTime = 0f;
        // On a back-to-back raid fallback (missed Dispose), LevelPhysicsSettings.ApplySettings()
        // for the newly loaded map has already run before GameWorld.OnGameStarted(); preserve
        // that live owner so FinerPhysicsBroadphase stays active in the new raid.
        if (!preserveActiveSceneConfig || _regionsOwner == null)
        {
            RestoreBroadphaseRegionsIfApplied();
            _regionsOwner = null;
            _hasRegionState = false;
            _appliedFinerRegions = false;
        }
        RestoreHitColliderMatrix();
    }

    public static void Apply()
    {
        DrainPendingAssemblies();
        ScanHarmonyTriggerPatches();
        ReconcileTriggerListenerGuard();
        ApplyBroadphaseRegions();
        ApplyHitColliderMatrix();

        if (!RuntimeGate.InRaid || RuntimeGate.IsFikaInstalled || !RuntimeGate.IsRaidToggleOn(Settings.CapRaidPhysics60Hz))
            _owedPhysicsTime = 0f;
    }

    public static void Shutdown()
    {
        Interlocked.Exchange(ref _initializedFlag, 0);

        if (_assemblyLoadSubscribed)
        {
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoaded;
            _assemblyLoadSubscribed = false;
        }

        while (PendingAssemblies.TryDequeue(out _)) { }
        ScannedAssemblies.Clear();
        RetryOnRaidStartAssemblies.Clear();

        _owedPhysicsTime = 0f;
        _loggedFikaPhysicsYield = false;
        RestoreBroadphaseRegionsIfApplied();

        _regionsOwner = null;
        _hasRegionState = false;
        _appliedFinerRegions = false;

        RestoreHitColliderMatrix();
        _flippedLayerMask = 0;
        Interlocked.Exchange(ref _uncheckedListenerDetected, 0);
        _uncheckedListenerReported = false;
        _detectedListenerDescription = null;
        Interlocked.Exchange(ref _auditedListenerDetected, 0);
        _auditedListenerLogged = false;
        _auditedBlockLogged = false;
        _detectedAuditedListenerDescription = null;
        _log = null;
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
            InspectAssemblyForTriggers(loaded[i], isRetry: false);
        }
    }

    private static void OnAssemblyLoaded(object? sender, AssemblyLoadEventArgs args)
    {
        if (Volatile.Read(ref _initializedFlag) == 0
            || Volatile.Read(ref _uncheckedListenerDetected) != 0
            || args?.LoadedAssembly == null)
        {
            return;
        }

        // Enqueue only: never call asm.GetTypes() synchronously inside Assembly.LoadFile before
        // the newly loaded plugin's Awake() can register custom AssemblyResolve handlers.
        PendingAssemblies.Enqueue(args.LoadedAssembly);
        RuntimeGate.RequestApplyFixes();
    }

    private static void DrainPendingAssemblies()
    {
        while (PendingAssemblies.TryDequeue(out Assembly? asm))
        {
            if (Volatile.Read(ref _uncheckedListenerDetected) != 0)
                continue;
            if (asm != null)
                InspectAssemblyForTriggers(asm, isRetry: false);
        }
    }

    private static void RetryDeferredAssembliesForRaidStart()
    {
        if (RetryOnRaidStartAssemblies.Count == 0 || Volatile.Read(ref _uncheckedListenerDetected) != 0)
            return;

        Assembly[] toRetry = new Assembly[RetryOnRaidStartAssemblies.Count];
        RetryOnRaidStartAssemblies.CopyTo(toRetry);
        RetryOnRaidStartAssemblies.Clear();

        for (int i = 0; i < toRetry.Length; i++)
        {
            if (Volatile.Read(ref _uncheckedListenerDetected) != 0)
                return;
            InspectAssemblyForTriggers(toRetry[i], isRetry: true);
        }
    }

    private static void InspectAssemblyForTriggers(Assembly asm, bool isRetry)
    {
        if (ShouldSkipAssembly(asm))
            return;
        if (!isRetry && !ScannedAssemblies.Add(asm))
            return;

        // Check UniTask 3D trigger PE metadata references before GetTypes() so even an assembly
        // with a partial ReflectionTypeLoadException is inspected once without runtime hooks.
        if (!isRetry && TryFindUniTaskTriggerReference(asm, out string? uniTaskRef))
        {
            string consumerAsm = asm.GetName().Name ?? "unknown";
            RecordDetectedTriggerListener($"{consumerAsm} (UniTask trigger ref: {uniTaskRef})");
            return;
        }

        Type?[] types;
        bool hadPartialLoad = false;
        try
        {
            types = asm.GetTypes();
        }
        catch (ReflectionTypeLoadException rtle)
        {
            types = rtle.Types;
            hadPartialLoad = true;
        }
        catch (Exception ex)
        {
            if (!isRetry)
            {
                RetryOnRaidStartAssemblies.Add(asm);
            }
            else if (Settings.DetailedPatchLogging.Value)
            {
                string failedAsmName = asm.GetName().Name ?? "unknown";
                _log?.LogWarning($"[PhysicsFixes] Trigger scan retry failed for '{failedAsmName}': {ex.GetType().Name}: {ex.Message}");
            }
            return;
        }

        string asmName = asm.GetName().Name ?? "unknown";
        bool hadInspectionFailure = false;
        for (int i = 0; i < types.Length; i++)
        {
            Type? type = types[i];
            if (!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(
                    type,
                    typeof(MonoBehaviour),
                    typeof(Collider),
                    IsAuditedTriggerBaseType,
                    asmName,
                    out bool failed))
            {
                if (failed)
                    hadInspectionFailure = true;
                continue;
            }

            if (type == null)
                continue;

            string? fullName = type.FullName;

            // Rule 1: Audited bundled library script (VolumetricFogAndMist.FogVolume) -> opt-in bucket, keep scanning!
            if (PhysicsTriggerPolicy.IsAuditedOptInTriggerType(fullName))
            {
                RecordAuditedTriggerListener($"{asmName} ({fullName})");
                continue;
            }

            // Rule 2: tarkin.doordash.PlayerDamager -> allow into opt-in bucket ONLY after live IL audit passes!
            if (PhysicsTriggerPolicy.IsDoorDashPlayerDamagerType(asmName, fullName))
            {
                if (VerifyDoorDashPlayerDamager(asm, type))
                {
                    RecordAuditedTriggerListener($"{asmName} ({fullName}, IL-verified)");
                    continue;
                }

                RecordDetectedTriggerListener($"{asmName} ({fullName}, failed IL check)");
                return;
            }

            RecordDetectedTriggerListener($"{asmName} ({fullName ?? type.Name})");
            return;
        }

        if (hadPartialLoad || hadInspectionFailure)
        {
            if (!isRetry)
            {
                RetryOnRaidStartAssemblies.Add(asm);
            }
            else if (Settings.DetailedPatchLogging.Value)
            {
                _log?.LogWarning(
                    $"[PhysicsFixes] Trigger scan retry still incomplete for '{asmName}' " +
                    $"(partialLoad={hadPartialLoad}, inspectionFailure={hadInspectionFailure}); some types could not be inspected.");
            }
        }
    }

    private static bool VerifyDoorDashPlayerDamager(Assembly asm, Type type)
    {
        if (TryVerifyDoorDashPlayerDamagerByCecil(asm, out bool cecilVerified))
            return cecilVerified;

        return PhysicsTriggerPolicy.VerifyDoorDashPlayerDamagerByReflection(
            type,
            typeof(MonoBehaviour),
            typeof(Collider));
    }

    private static bool TryVerifyDoorDashPlayerDamagerByCecil(Assembly asm, out bool verified)
    {
        verified = false;

        string? location;
        try
        {
            location = asm.Location;
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrEmpty(location) || !File.Exists(location))
            return false;

        try
        {
            using ModuleDefinition module = ModuleDefinition.ReadModule(
                location,
                new ReaderParameters { ReadSymbols = false, ReadingMode = ReadingMode.Deferred });

            TypeDefinition? td = module.GetType("tarkin.doordash.PlayerDamager");
            if (td == null
                || td.BaseType == null
                || !string.Equals(td.BaseType.FullName, "UnityEngine.MonoBehaviour", StringComparison.Ordinal))
            {
                verified = false;
                return true;
            }

            MethodDefinition? onTriggerEnter = null;
            for (int i = 0; i < td.Methods.Count; i++)
            {
                MethodDefinition md = td.Methods[i];
                if (md.IsStatic || md.IsAbstract || md.HasGenericParameters)
                    continue;

                bool isTriggerName = string.Equals(md.Name, "OnTriggerEnter", StringComparison.Ordinal)
                    || string.Equals(md.Name, "OnTriggerStay", StringComparison.Ordinal)
                    || string.Equals(md.Name, "OnTriggerExit", StringComparison.Ordinal);
                if (!isTriggerName)
                    continue;

                if (!HasCecilUnityTriggerSignature(md))
                    continue;

                if (!string.Equals(md.Name, "OnTriggerEnter", StringComparison.Ordinal) || onTriggerEnter != null)
                {
                    verified = false;
                    return true;
                }

                onTriggerEnter = md;
            }

            if (onTriggerEnter == null
                || !onTriggerEnter.HasBody
                || onTriggerEnter.Body == null
                || onTriggerEnter.Body.Instructions.Count == 0)
            {
                verified = false;
                return true;
            }

            var symbols = new List<string>(32);
            var stringLiterals = new List<string>(4);

            foreach (VariableDefinition v in onTriggerEnter.Body.Variables)
                CollectCecilTypeSymbols(v.VariableType, symbols, 0);

            foreach (Instruction ins in onTriggerEnter.Body.Instructions)
            {
                if (ins.OpCode.Code == Code.Calli)
                {
                    verified = false;
                    return true;
                }

                if (ins.Operand is string literal)
                {
                    stringLiterals.Add(literal);
                }
                else if (ins.Operand is TypeReference tr)
                {
                    CollectCecilTypeSymbols(tr, symbols, 0);
                }
                else if (ins.Operand is MemberReference mr)
                {
                    CollectCecilMemberSymbols(mr, symbols);
                }
            }

            verified = PhysicsTriggerPolicy.EvaluateDoorDashPlayerDamagerSymbols(symbols, stringLiterals);
            return true;
        }
        catch (Exception ex)
        {
            if (Settings.DetailedPatchLogging.Value)
                _log?.LogWarning($"[PhysicsFixes] DoorDash Cecil IL audit fell back to Reflection: {ex.Message}");
            return false;
        }
    }

    private static bool HasCecilUnityTriggerSignature(MethodDefinition md)
    {
        if (md.Parameters.Count == 0)
            return true;

        if (md.Parameters.Count == 1)
        {
            string? paramFullName = md.Parameters[0].ParameterType?.FullName;
            return string.Equals(paramFullName, "UnityEngine.Collider", StringComparison.Ordinal)
                || string.Equals(paramFullName, "UnityEngine.Component", StringComparison.Ordinal)
                || string.Equals(paramFullName, "UnityEngine.Object", StringComparison.Ordinal)
                || string.Equals(paramFullName, "System.Object", StringComparison.Ordinal);
        }

        return false;
    }

    private static void CollectCecilMemberSymbols(MemberReference mr, List<string> symbols)
    {
        if (!string.IsNullOrEmpty(mr.Name))
            symbols.Add(mr.Name);

        if (mr.DeclaringType != null)
        {
            symbols.Add($"{mr.DeclaringType.Name}.{mr.Name}");
            symbols.Add($"{mr.DeclaringType.FullName}::{mr.Name}");
            CollectCecilTypeSymbols(mr.DeclaringType, symbols, 0);
        }

        if (mr is FieldReference fr)
        {
            CollectCecilTypeSymbols(fr.FieldType, symbols, 0);
        }
        else if (mr is MethodReference methRef)
        {
            CollectCecilTypeSymbols(methRef.ReturnType, symbols, 0);
            for (int i = 0; i < methRef.Parameters.Count; i++)
                CollectCecilTypeSymbols(methRef.Parameters[i].ParameterType, symbols, 0);

            if (methRef is GenericInstanceMethod gim)
            {
                for (int i = 0; i < gim.GenericArguments.Count; i++)
                    CollectCecilTypeSymbols(gim.GenericArguments[i], symbols, 0);
            }
        }
    }

    private static void CollectCecilTypeSymbols(TypeReference? tr, List<string> symbols, int depth)
    {
        if (tr == null || depth > 8)
            return;

        if (!string.IsNullOrEmpty(tr.Name))
            symbols.Add(tr.Name);
        if (!string.IsNullOrEmpty(tr.FullName))
            symbols.Add(tr.FullName);

        if (tr is TypeSpecification ts)
            CollectCecilTypeSymbols(ts.ElementType, symbols, depth + 1);

        if (tr is GenericInstanceType git)
        {
            for (int i = 0; i < git.GenericArguments.Count; i++)
                CollectCecilTypeSymbols(git.GenericArguments[i], symbols, depth + 1);
        }
    }

    private static bool TryFindUniTaskTriggerReference(Assembly asm, out string? referenceDescription)
    {
        referenceDescription = null;

        string? asmName;
        try
        {
            asmName = asm.GetName().Name;
        }
        catch
        {
            return false;
        }

        // UniTask.dll itself defines the allowlisted adapters; only check consumers referencing it.
        if (string.Equals(asmName, "UniTask", StringComparison.OrdinalIgnoreCase))
            return false;

        bool referencesUniTask = false;
        try
        {
            AssemblyName[] refs = asm.GetReferencedAssemblies();
            for (int i = 0; i < refs.Length; i++)
            {
                if (string.Equals(refs[i].Name, "UniTask", StringComparison.OrdinalIgnoreCase))
                {
                    referencesUniTask = true;
                    break;
                }
            }
        }
        catch
        {
            return false;
        }

        if (!referencesUniTask)
            return false;

        string? location;
        try
        {
            location = asm.Location;
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrEmpty(location) || !File.Exists(location))
            return false;

        try
        {
            using ModuleDefinition module = ModuleDefinition.ReadModule(
                location,
                new ReaderParameters { ReadSymbols = false, ReadingMode = ReadingMode.Deferred });

            foreach (TypeReference tr in module.GetTypeReferences())
            {
                string fullName = tr.FullName;
                if (PhysicsTriggerPolicy.IsUniTaskTriggerTypeReference(fullName))
                {
                    referenceDescription = fullName;
                    return true;
                }
            }

            foreach (MemberReference mr in module.GetMemberReferences())
            {
                string? declFullName = mr.DeclaringType?.FullName;
                if (PhysicsTriggerPolicy.IsUniTaskTriggerMemberReference(declFullName, mr.Name))
                {
                    referenceDescription = $"{declFullName}.{mr.Name}";
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            if (Settings.DetailedPatchLogging.Value)
                _log?.LogWarning($"[PhysicsFixes] UniTask trigger reference scan warning for '{asmName ?? "unknown"}': {ex.Message}");
        }

        return false;
    }

    private static void ScanHarmonyTriggerPatches()
    {
        if (Volatile.Read(ref _uncheckedListenerDetected) != 0)
            return;

        try
        {
            IEnumerable<MethodBase>? patchedMethods = Harmony.GetAllPatchedMethods();
            if (patchedMethods == null)
                return;

            foreach (MethodBase target in patchedMethods)
            {
                if (Volatile.Read(ref _uncheckedListenerDetected) != 0)
                    return;

                if (!PhysicsTriggerPolicy.IsUnityTriggerCallbackMethod(target, typeof(MonoBehaviour), typeof(Collider)))
                    continue;

                Patches? info = Harmony.GetPatchInfo(target);
                if (info == null)
                    continue;

                if (CheckHarmonyPatchBucket(target, info.Prefixes)
                    || CheckHarmonyPatchBucket(target, info.Postfixes)
                    || CheckHarmonyPatchBucket(target, info.Transpilers)
                    || CheckHarmonyPatchBucket(target, info.Finalizers)
                    || CheckHarmonyPatchBucket(target, info.ILManipulators))
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            if (Settings.DetailedPatchLogging.Value)
                _log?.LogWarning($"[PhysicsFixes] Harmony trigger patch scan warning: {ex.Message}");
        }
    }

    private static bool CheckHarmonyPatchBucket(MethodBase target, IReadOnlyList<Patch>? patches)
    {
        if (patches == null || patches.Count == 0)
            return false;

        string? targetTypeName = target.DeclaringType?.FullName ?? target.DeclaringType?.Name;
        for (int i = 0; i < patches.Count; i++)
        {
            Patch p = patches[i];
            MethodInfo? pm = p.PatchMethod;
            Assembly? patchAsm = pm?.DeclaringType?.Assembly;
            if (patchAsm != null && ShouldSkipAssembly(patchAsm))
                continue;

            string? patchTypeName = pm?.DeclaringType?.FullName;
            if (PhysicsTriggerPolicy.IsAuditedOptInHarmonyTriggerPatch(targetTypeName, target.Name, p.owner, patchTypeName))
            {
                string auditedOwner = !string.IsNullOrEmpty(p.owner)
                    ? p.owner
                    : (patchAsm?.GetName().Name ?? "unknown");
                RecordAuditedTriggerListener($"Harmony patch by {auditedOwner} on {targetTypeName}.{target.Name}");
                continue;
            }

            if (PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch(targetTypeName, target.Name, p.owner, patchTypeName))
                continue;

            string owner = !string.IsNullOrEmpty(p.owner)
                ? p.owner
                : (patchAsm?.GetName().Name ?? "unknown");
            string desc = $"Harmony patch by {owner} on {targetTypeName}.{target.Name}";
            RecordDetectedTriggerListener(desc);
            return true;
        }

        return false;
    }

    private static void RecordAuditedTriggerListener(string desc)
    {
        Interlocked.CompareExchange(ref _detectedAuditedListenerDescription, desc, null);
        if (Interlocked.Exchange(ref _auditedListenerDetected, 1) == 0)
        {
            if (!_auditedListenerLogged)
            {
                _auditedListenerLogged = true;
                _log?.LogInfo($"[PhysicsFixes] Audited physics trigger listener detected in {desc}; allowed while AllowAuditedTriggerMods is ON.");
            }
            RuntimeGate.RequestApplyFixes();
        }
    }

    private static void RecordDetectedTriggerListener(string desc)
    {
        // Publish description BEFORE flipping atomic detection latch so main-thread readers see desc.
        Interlocked.CompareExchange(ref _detectedListenerDescription, desc, null);
        if (Interlocked.Exchange(ref _uncheckedListenerDetected, 1) == 0)
        {
            _log?.LogInfo($"[PhysicsFixes] Third-party physics trigger listener detected in {desc}; disabling SkipUnusedHitTriggers for compatibility.");
            RuntimeGate.RequestApplyFixes();
        }
    }

    private static bool IsAuditedTriggerBaseType(Type baseType)
    {
        return ShouldSkipAssembly(baseType.Assembly);
    }

    internal static bool ShouldSkipAssembly(Assembly asm)
    {
        if (asm == null || asm.IsDynamic || asm == typeof(PhysicsFixes).Assembly)
            return true;

        // Check physical path FIRST so third-party plugins under BepInEx\plugins\ (outside \spt\)
        // are NEVER skipped by broad name prefixes (e.g. spt-realism-common-lib, UnityToolkit, ODT-*).
        string? location = null;
        try
        {
            location = asm.Location;
        }
        catch
        {
            // In-memory assemblies may throw on Location; fall through to tight name fallback.
        }

        if (!string.IsNullOrEmpty(location))
        {
            string norm = location!.Replace('/', '\\');
            if (norm.IndexOf("\\EscapeFromTarkov_Data\\Managed\\", StringComparison.OrdinalIgnoreCase) >= 0
                || norm.IndexOf("\\BepInEx\\core\\", StringComparison.OrdinalIgnoreCase) >= 0
                || norm.IndexOf("\\BepInEx\\plugins\\spt\\", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (norm.IndexOf("\\BepInEx\\plugins\\", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
        }

        string? name = asm.GetName().Name;
        if (string.IsNullOrEmpty(name))
            return true;

        for (int i = 0; i < FallbackSkipExactNames.Length; i++)
        {
            if (string.Equals(name, FallbackSkipExactNames[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        for (int i = 0; i < FallbackSkipPrefixes.Length; i++)
        {
            if (name!.StartsWith(FallbackSkipPrefixes[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void ReconcileTriggerListenerGuard()
    {
        if (Volatile.Read(ref _uncheckedListenerDetected) != 0)
        {
            if (!_uncheckedListenerReported)
            {
                _uncheckedListenerReported = true;
                string who = _detectedListenerDescription ?? "external mod";
                RuntimeGate.MarkUnavailable(
                    Settings.SkipUnusedHitTriggers,
                    $"disabled: trigger listener in {who}");
                RestoreHitColliderMatrix();
            }
            return;
        }

        if (Volatile.Read(ref _auditedListenerDetected) != 0)
        {
            if (!RuntimeGate.GateAllowAuditedTriggerMods)
            {
                if (!_auditedBlockLogged)
                {
                    _auditedBlockLogged = true;
                    string who = _detectedAuditedListenerDescription ?? "audited mod";
                    _log?.LogInfo(
                        $"[PhysicsFixes] SkipUnusedHitTriggers paused while AllowAuditedTriggerMods is OFF " +
                        $"(audited trigger listener in {who}).");
                }
                RestoreHitColliderMatrix();
            }
            else
            {
                _auditedBlockLogged = false;
            }
        }
    }

    private static void ApplyHitColliderMatrix()
    {
        if (_hitColliderLayer < 0 || _hitColliderLayer >= 32 || _safeIgnoreLayers.Length == 0)
            return;

        bool blockedByAudited = Volatile.Read(ref _auditedListenerDetected) != 0
            && !RuntimeGate.GateAllowAuditedTriggerMods;

        bool wantPrune = RuntimeGate.InRaid
            && !RuntimeGate.InHideout
            && Volatile.Read(ref _uncheckedListenerDetected) == 0
            && !blockedByAudited
            && RuntimeGate.IsRaidFeatureOn(Settings.EnablePhysicsAndMovement, Settings.SkipUnusedHitTriggers);

        try
        {
            if (wantPrune && !_hitTriggersApplied)
            {
                _flippedLayerMask = 0;
                for (int i = 0; i < _safeIgnoreLayers.Length; i++)
                {
                    int targetLayer = _safeIgnoreLayers[i];
                    if (!Physics.GetIgnoreLayerCollision(_hitColliderLayer, targetLayer))
                    {
                        Physics.IgnoreLayerCollision(_hitColliderLayer, targetLayer, true);
                        _flippedLayerMask |= 1u << targetLayer;
                    }
                }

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
        uint flipped = _flippedLayerMask;
        _flippedLayerMask = 0;
        _hitTriggersApplied = false;

        if (flipped == 0 || _hitColliderLayer < 0 || _hitColliderLayer >= 32)
            return;

        try
        {
            for (int i = 0; i < 32; i++)
            {
                if ((flipped & (1u << i)) != 0)
                    Physics.IgnoreLayerCollision(_hitColliderLayer, i, false);
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[PhysicsFixes] Error restoring HitCollider collision matrix: {ex.Message}");
        }
    }

    // =========================================================================
    // 3. Steady 60 Hz Fixed-Step Physics Accumulator (SmoothSimulate)
    // =========================================================================

    private static bool SmoothSimulatePrefix(float deltaTime)
    {
        if (!RuntimeGate.InRaid || !RuntimeGate.IsRaidToggleOn(Settings.CapRaidPhysics60Hz))
            return true;

        if (RuntimeGate.IsFikaInstalled)
        {
            _owedPhysicsTime = 0f;
            if (!_loggedFikaPhysicsYield)
            {
                _loggedFikaPhysicsYield = true;
                if (Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo("[PhysicsFixes] Yielding CapRaidPhysics60Hz under FIKA multiplayer to preserve peer physics timing.");
            }
            return true;
        }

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

            float rawMaxStep = EFTHardSettings.Instance != null
                ? EFTHardSettings.Instance.MaxSmoothPhysicsDeltaTime
                : FallbackMaxSmoothPhysicsDt;
            float maxStep = (!float.IsNaN(rawMaxStep) && !float.IsInfinity(rawMaxStep) && rawMaxStep > 0f)
                ? rawMaxStep
                : FallbackMaxSmoothPhysicsDt;

            // Always step directly with TryConsumeStep's simDt (clamped to maxStep) instead of
            // switching to vanilla's 600-sample MovingAverage, which stays poisoned with sub-16ms
            // high-FPS samples for ~12 seconds after a sudden drop below 60 fps.
            if (PhysicsRateMath.TryConsumeStep(ref _owedPhysicsTime, deltaTime, maxStep, out float simDt))
            {
                if (simDt > maxStep)
                    simDt = maxStep;
                if (simDt > 0f)
                    Physics.Simulate(simDt);
            }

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
