using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Communications;
using EngineFixes.Config;
using EngineFixes.Core;
using EngineFixes.NativePatches;
using EngineFixes.Systems;
using HarmonyLib;

namespace EngineFixes;

[BepInPlugin(ModInfo.Guid, ModInfo.Name, ModInfo.Version)]
[BepInDependency(SmoothieGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(VaultingPerfOpt.BetterClimbingGuid, BepInDependency.DependencyFlags.SoftDependency)]
public sealed class Plugin : BaseUnityPlugin
{
    private const string SmoothieGuid = "com.tominocz.smoothie";

    internal static ManualLogSource LogSource { get; private set; } = null!;

    private Harmony? _harmony;
    private bool _abortedForConflict;
    private bool _initialized;

    private void Awake()
    {
        LogSource = Logger;

        if (Chainloader.PluginInfos.ContainsKey(SmoothieGuid))
        {
            _abortedForConflict = true;
            const string conflictMsg =
                "EngineFixes supersedes Smoothie and cannot run alongside it. " +
                "Remove BepInEx/plugins/Smoothie (or move it to plugins.disabled) and restart. " +
                "EngineFixes aborted initialization with zero patches installed.";
            Logger.LogError(conflictMsg);
            RuntimeGate.Init(Logger);
            RuntimeGate.QueueWarning("EngineFixes disabled: remove Smoothie and restart.");
            return;
        }

        Settings.Init(Config);

        // Always reset A/B kill switch to false on startup so a previous benchmark never leaves fixes silently off.
        if (Settings.DisableAllFixes.Value)
        {
            Settings.DisableAllFixes.Value = false;
        }

        RuntimeGate.Init(Logger);
        BuildVerifier.Probe(Logger);
        NativeBridge.Init(Logger);
        NativePatchEngine.Init(Logger);
        LodGroupNative.Init(Logger);

        MarkUnavailableNativeConfigs();

        _harmony = new Harmony(ModInfo.Guid);

        // Lifecycle hooks for raid/hideout transitions
        PatchLifecycle(_harmony);

        // Native runtime patches (all stop-the-world via EngineFixesPatchBytesSafe)
        MonoRuntimePatches.Init(Logger);
        UnityLoopPatches.Init(Logger);
        UnityLodLoopV2Patch.Init(Logger);
        UnityShaderPatches.Init(Logger);
        UnityLightPatches.Init(Logger);
        UnityUiPatches.Init(Logger);
        UnityJobWaitPatch.Init(Logger);
        UnityMipStreamingPatch.Init(Logger);

        // Managed systems
        StaticLodCuller.Init(_harmony, Logger);
        CullingManagerOpt.Init(_harmony, Logger);
        LightSystemsOpt.Init(_harmony, Logger);
        ShadowCasterCuller.Init(_harmony, Logger);
        RaidFixes.Init(_harmony, Logger);
        VolumetricLightOpt.Init(_harmony, Logger);
        MipStreamingFix.Init(_harmony, Logger);
        PhysicsFixes.Init(_harmony, Logger);
        VaultingPerfOpt.Init(_harmony, Logger);
        CombatPhysicsOpt.Init(_harmony, Logger);
        RaidGcController.Init(_harmony, Logger);
        FrameAllocOpt.Init(_harmony, Logger);
        MenuUiOpt.Init(_harmony, Logger);

        Config.SettingChanged += OnConfigSettingChanged;

        _initialized = true;
        ApplyFixes();

        IReadOnlyList<(string Name, ulong Start, ulong End)> caves = NativePatchEngine.GetActiveCaves();
        Logger.LogInfo(
            $"{ModInfo.Author}-{ModInfo.Name} {ModInfo.DisplayVersion} initialized " +
            $"(Native={NativeBridge.Available}, AVX2={NativeBridge.HasAvx2}, Caves={caves.Count}, " +
            $"UnityMatch={BuildVerifier.UnityPlayerMatched}, MonoMatch={BuildVerifier.MonoBdwgcMatched}).");

        if (Settings.DetailedPatchLogging.Value)
        {
            for (int i = 0; i < caves.Count; i++)
            {
                (string name, ulong start, ulong end) = caves[i];
                Logger.LogInfo($"  [Cave] {name}: 0x{start:X16}..0x{end:X16} ({end - start} B)");
            }
        }
    }

    private void MarkUnavailableNativeConfigs()
    {
        if (!NativeBridge.Available)
        {
            const string reason = "disabled: EngineFixesNative.dll missing";
            RuntimeGate.MarkUnavailable(Settings.EnableNativePatches, reason);
            RuntimeGate.MarkUnavailable(Settings.FastMonoWriteBarriers, reason);
            RuntimeGate.MarkUnavailable(Settings.SkipMonoCoopGcStubs, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityCoreLoops, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityLodLoopV2, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityShaderProps, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityLightLoops, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityUiPass, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityJobWait, reason);
            return;
        }

        if (!BuildVerifier.MonoBdwgcMatched)
        {
            const string reason = "disabled: mono build mismatch";
            RuntimeGate.MarkUnavailable(Settings.FastMonoWriteBarriers, reason);
            RuntimeGate.MarkUnavailable(Settings.SkipMonoCoopGcStubs, reason);
        }

        if (!BuildVerifier.UnityPlayerMatched)
        {
            const string reason = "disabled: UnityPlayer build mismatch";
            RuntimeGate.MarkUnavailable(Settings.FastUnityCoreLoops, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityLodLoopV2, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityShaderProps, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityLightLoops, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityUiPass, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityJobWait, reason);
            RuntimeGate.MarkUnavailable(Settings.StaticLodCull, reason);
        }
    }

    private void PatchLifecycle(Harmony harmony)
    {
        var onAwake = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.Awake));
        if (onAwake != null)
        {
            harmony.Patch(onAwake, postfix: new HarmonyMethod(typeof(Plugin), nameof(OnGameWorldAwakePostfix)));
        }

        var onStarted = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.OnGameStarted));
        if (onStarted != null)
        {
            harmony.Patch(onStarted, postfix: new HarmonyMethod(typeof(Plugin), nameof(OnGameWorldStartedPostfix)));
        }
        else
        {
            Logger.LogWarning("[Plugin] GameWorld.OnGameStarted not found; falling back to Update() polling.");
        }

        var onDispose = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.Dispose));
        if (onDispose != null)
        {
            harmony.Patch(onDispose, prefix: new HarmonyMethod(typeof(Plugin), nameof(OnGameWorldDisposePrefix)));
        }
        else
        {
            Logger.LogWarning("[Plugin] GameWorld.Dispose not found; falling back to Update() polling.");
        }
    }

    private static void OnGameWorldAwakePostfix(GameWorld __instance)
    {
        try
        {
            // HideoutGame never invokes GameWorld.OnGameStarted(); latch InHideout immediately at Awake.
            if (__instance is HideoutGameWorld || __instance is NarrateGameWorld)
            {
                bool wasInRaid = RuntimeGate.InRaid;
                RuntimeGate.SetSceneState(inRaid: false, inHideout: true);
                if (wasInRaid)
                    NotifyRaidEnd();
                RuntimeGate.RequestApplyFixes();
            }
        }
        catch (Exception ex)
        {
            LogSource?.LogError($"[Plugin] OnGameWorldAwakePostfix error: {ex}");
        }
    }

    private static void OnGameWorldStartedPostfix(GameWorld __instance)
    {
        try
        {
            bool isHideout = __instance is HideoutGameWorld || __instance is NarrateGameWorld;
            bool isRaid = !isHideout;
            RuntimeGate.SetSceneState(inRaid: isRaid, inHideout: isHideout);

            if (isRaid)
            {
                NotifyRaidStart();
            }
            else
            {
                NotifyRaidEnd();
            }

            RuntimeGate.RequestApplyFixes();
        }
        catch (Exception ex)
        {
            LogSource?.LogError($"[Plugin] OnGameWorldStartedPostfix error: {ex}");
        }
    }

    private static void OnGameWorldDisposePrefix()
    {
        try
        {
            bool wasInRaid = RuntimeGate.InRaid;
            bool wasInHideout = RuntimeGate.InHideout;
            RuntimeGate.SetSceneState(inRaid: false, inHideout: false);
            if (wasInRaid)
            {
                NotifyRaidEnd();
            }
            else if (wasInHideout)
            {
                MipStreamingFix.OnWorldDispose();
            }
            RuntimeGate.RequestApplyFixes();
        }
        catch (Exception ex)
        {
            LogSource?.LogError($"[Plugin] OnGameWorldDisposePrefix error: {ex}");
        }
    }

    private static void NotifyRaidStart()
    {
        StaticLodCuller.OnRaidStart();
        ShadowCasterCuller.OnRaidStart();
        RaidFixes.OnRaidStart();
        MipStreamingFix.OnRaidStart();
        PhysicsFixes.OnRaidStart();
        VaultingPerfOpt.OnRaidStart();
        CombatPhysicsOpt.OnRaidStart();
        RaidGcController.OnRaidStart();
    }

    private static void NotifyRaidEnd()
    {
        StaticLodCuller.OnRaidEnd();
        CullingManagerOpt.OnRaidEnd();
        LightSystemsOpt.OnRaidEnd();
        ShadowCasterCuller.OnRaidEnd();
        RaidFixes.OnRaidEnd();
        VolumetricLightOpt.OnRaidEnd();
        MipStreamingFix.OnRaidEnd();
        PhysicsFixes.OnRaidEnd();
        VaultingPerfOpt.OnRaidEnd();
        CombatPhysicsOpt.OnRaidEnd();
        RaidGcController.OnRaidEnd();
        FrameAllocOpt.OnRaidEnd();
        MenuUiOpt.OnRaidEnd();
    }

    private void OnConfigSettingChanged(object? sender, SettingChangedEventArgs e)
    {
        RuntimeGate.RequestApplyFixes();
    }

    private void ApplyFixes()
    {
        RuntimeGate.SyncVolatileGates();

        MonoRuntimePatches.Apply(Logger);
        UnityLoopPatches.Apply(Logger);
        UnityLodLoopV2Patch.Apply(Logger);
        UnityShaderPatches.Apply(Logger);
        UnityLightPatches.Apply(Logger);
        UnityUiPatches.Apply(Logger);
        UnityJobWaitPatch.Apply(Logger);
        UnityMipStreamingPatch.Apply(Logger);

        StaticLodCuller.Apply(RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.StaticLodCull));
        CullingManagerOpt.Apply();
        LightSystemsOpt.Apply();
        ShadowCasterCuller.Apply();
        RaidFixes.Apply();
        VolumetricLightOpt.Apply();
        MipStreamingFix.Apply();
        PhysicsFixes.Apply();
        RaidGcController.Apply();
    }

    private void Update()
    {
        FlushPendingWarnings();

        if (_abortedForConflict || !_initialized)
            return;

        // Reconcile Hideout and raid-exit state defensively against Singleton<GameWorld>.
        GameWorld? world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        if (world is HideoutGameWorld || world is NarrateGameWorld)
        {
            if (!RuntimeGate.InHideout || RuntimeGate.InRaid)
            {
                bool wasInRaid = RuntimeGate.InRaid;
                RuntimeGate.SetSceneState(inRaid: false, inHideout: true);
                if (wasInRaid)
                    NotifyRaidEnd();
                RuntimeGate.RequestApplyFixes();
            }
        }
        else if (world == null && (RuntimeGate.InRaid || RuntimeGate.InHideout))
        {
            bool wasInRaid = RuntimeGate.InRaid;
            bool wasInHideout = RuntimeGate.InHideout;
            RuntimeGate.SetSceneState(inRaid: false, inHideout: false);
            if (wasInRaid)
                NotifyRaidEnd();
            else if (wasInHideout)
                MipStreamingFix.OnWorldDispose();
            RuntimeGate.RequestApplyFixes();
        }

        if (RuntimeGate.ConsumeApplyFixesPending())
        {
            ApplyFixes();
        }

        StaticLodCuller.Tick();
        LightSystemsOpt.Tick();
        ShadowCasterCuller.Tick();
        RaidFixes.Tick();
        MipStreamingFix.Tick();
        RaidGcController.Tick();
    }

    private void OnApplicationFocus(bool hasFocus)
    {
        if (!_initialized || _abortedForConflict)
            return;
        VaultingPerfOpt.OnApplicationFocus(hasFocus);
    }

    private static void FlushPendingWarnings()
    {
        if (!Singleton<NotificationManager>.Instantiated)
            return;

        while (RuntimeGate.TryDequeueWarning(out string message))
        {
            try
            {
                NotificationManager.DisplayWarningNotification(message, ENotificationDurationType.Long);
            }
            catch
            {
                // Re-queue not needed; already logged to LogOutput.log.
            }
        }
    }

    private void OnDestroy()
    {
        if (_initialized)
        {
            Config.SettingChanged -= OnConfigSettingChanged;

            // 1. Shut down all managed systems symmetrically (restores camera sort, lights, physics matrix, GCMode, etc.)
            MenuUiOpt.Shutdown();
            FrameAllocOpt.Shutdown();
            RaidGcController.Shutdown();
            CombatPhysicsOpt.Shutdown();
            VaultingPerfOpt.Shutdown();
            PhysicsFixes.Shutdown();
            MipStreamingFix.Shutdown();
            VolumetricLightOpt.Shutdown();
            RaidFixes.Shutdown();
            ShadowCasterCuller.Shutdown();
            LightSystemsOpt.Shutdown();
            CullingManagerOpt.Shutdown();
            StaticLodCuller.Shutdown();

            // 2. Unpatch all Harmony hooks owned by EngineFixes
            try
            {
                _harmony?.UnpatchSelf();
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"[Plugin] Harmony.UnpatchSelf error during OnDestroy: {ex.Message}");
            }
            _harmony = null;

            // 3. Restore every native patch stop-the-world; keep cave pages mapped until OS exit
            //    so active worker threads returning from callees never UAF on VirtualFree.
            UnityMipStreamingPatch.Shutdown(Logger);
            UnityJobWaitPatch.Shutdown(Logger);
            UnityUiPatches.Shutdown(Logger);
            UnityLightPatches.Shutdown(Logger);
            UnityShaderPatches.Shutdown(Logger);
            UnityLodLoopV2Patch.Shutdown(Logger);
            UnityLoopPatches.Shutdown(Logger);
            MonoRuntimePatches.Shutdown(Logger);

            NativePatchEngine.ClearCaveRegistry();
            LodGroupNative.Reset();
            _initialized = false;
        }

        RuntimeGate.ResetAll();
    }
}
