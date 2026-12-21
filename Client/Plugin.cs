using System;
using System.Collections.Generic;
using System.Reflection;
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
using UnityEngine;
using UnityEngine.Rendering;

namespace EngineFixes;

[BepInPlugin(ModInfo.Guid, ModInfo.Name, ModInfo.Version)]
[BepInDependency(SmoothieGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(FuckThisLoadingScreenGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(FuckThesePhysicsGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(FuckThisJitGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(VaultingPerfOpt.BetterClimbingGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(FikaHeadlessGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(BotSpawnOpt.BotLoadingFreezeFixGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(FikaCoreGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(SptCustomGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(SptSinglePlayerGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(OpticFixes.DerpGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(PhysicsGateOpt.DoorDashGuid, BepInDependency.DependencyFlags.SoftDependency)]
public sealed class Plugin : BaseUnityPlugin
{
    private const string SmoothieGuid = "com.tominocz.smoothie";
    private const string FuckThisLoadingScreenGuid = "com.rootdarkarchon.fuckthisloadingscreen";
    private const string FuckThesePhysicsGuid = "com.rootdarkarchon.fuckthesephysics";
    private const string FuckThisJitGuid = "com.rootdarkarchon.fuckthisjit";
    private const string FuckTheseFxGuid = "com.rootdarkarchon.fuckthesefx";
    private static readonly System.Version MinCompatibleFtfxVersion = new(2, 0, 0);
    private const string FikaCoreGuid = "com.fika.core";
    private const string FikaHeadlessGuid = "com.fika.headless";
    private const string SptCustomGuid = "com.SPT.custom";
    private const string SptSinglePlayerGuid = "com.SPT.singleplayer";

    internal static ManualLogSource LogSource { get; private set; } = null!;

    /// <summary>
    /// Reflection contract read by FuckTheseFX 2.0.0+ to detect that EngineFixes is active and owns the
    /// folded vanilla FX optimizations (Glass Culling, Neutral Effects, Prism Exposure, Bloom Scale, Distant Shadows).
    /// </summary>
    public static bool OwnsFtfxVanillaOptimizations { get; private set; }

    private static int _activeRaidWorldId;

    private Harmony? _harmony;
    private bool _abortedForConflict;
    private bool _initialized;
    private bool _gameStartedHooked;
    private bool _applicationQuitting;

    private void Awake()
    {
        LogSource = Logger;

        if (Chainloader.PluginInfos.ContainsKey(SmoothieGuid))
        {
            _abortedForConflict = true;
            MonoRuntimePatches.RevertEarlyPreloaderPatchesIfLoaded(Logger);
            TypeByNameCacheOpt.RevertPreloaderCacheIfLoaded(Logger);
            const string conflictMsg =
                "EngineFixes supersedes Smoothie and cannot run alongside it. " +
                "Remove BepInEx/plugins/Smoothie (or move it to plugins.disabled) and restart. " +
                "EngineFixes aborted initialization with zero patches installed.";
            Logger.LogError(conflictMsg);
            RuntimeGate.Init(Logger);
            RuntimeGate.QueueWarning("EngineFixes disabled: remove Smoothie and restart.");
            return;
        }

        var ejectedWarnings = new List<string>(3);
        if (!TryHandleSupersededPlugin(
                FuckThisLoadingScreenGuid,
                "FuckThisLoadingScreen",
                "sections 3 and 8",
                "BepInEx/plugins/FuckThisLoadingScreen",
                ejectedWarnings))
        {
            MonoRuntimePatches.RevertEarlyPreloaderPatchesIfLoaded(Logger);
            TypeByNameCacheOpt.RevertPreloaderCacheIfLoaded(Logger);
            return;
        }

        if (!TryHandleSupersededPlugin(
                FuckThesePhysicsGuid,
                "FuckThesePhysics",
                "section 4",
                "BepInEx/plugins/FuckThesePhysics",
                ejectedWarnings))
        {
            MonoRuntimePatches.RevertEarlyPreloaderPatchesIfLoaded(Logger);
            TypeByNameCacheOpt.RevertPreloaderCacheIfLoaded(Logger);
            return;
        }

        if (!TryHandleSupersededPlugin(
                FuckThisJitGuid,
                "FuckThisJIT",
                "section 5",
                "BepInEx/plugins/FuckThisJIT",
                ejectedWarnings,
                afterEject: () => NativeBridge.TrySilenceLegacyFtjNative(),
                extraLogDetail: " (this also removes its idle native Mono profiler DLL from startup)"))
        {
            MonoRuntimePatches.RevertEarlyPreloaderPatchesIfLoaded(Logger);
            TypeByNameCacheOpt.RevertPreloaderCacheIfLoaded(Logger);
            return;
        }

        try
        {
            Settings.Init(Config);

            // Always reset A/B kill switch to false on startup so a previous benchmark never leaves fixes silently off.
            if (Settings.DisableAllFixes.Value)
            {
                Settings.DisableAllFixes.Value = false;
            }

            RuntimeGate.Init(Logger);
            for (int i = 0; i < ejectedWarnings.Count; i++)
                RuntimeGate.QueueWarning(ejectedWarnings[i]);
        }
        catch
        {
            MonoRuntimePatches.RevertEarlyPreloaderPatchesIfLoaded(Logger);
            TypeByNameCacheOpt.RevertPreloaderCacheIfLoaded(Logger);
            throw;
        }

        try
        {
            bool fikaInstalled = Chainloader.PluginInfos.ContainsKey(FikaCoreGuid)
                || Chainloader.PluginInfos.ContainsKey(FikaHeadlessGuid);
            bool isHeadless = Chainloader.PluginInfos.ContainsKey(FikaHeadlessGuid)
                || Application.isBatchMode
                || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null;
            RuntimeGate.SetEnvironment(fikaInstalled, isHeadless);

            BuildVerifier.Probe(Logger, probeMetaXrAudio: !isHeadless);
            NativeBridge.Init(Logger);
            NativePatchEngine.Init(Logger);
            if (!isHeadless)
                LodGroupNative.Init(Logger);

            MarkUnavailableNativeConfigs();
            MarkHeadlessSkippedConfigs();

            _harmony = new Harmony(ModInfo.Guid);

            // Lifecycle hooks for raid/hideout transitions
            PatchLifecycle(_harmony);

            // Native runtime patches (all stop-the-world via EngineFixesPatchBytesBatchSafe / EngineFixesPatchBytesSafe).
            // Pure-GPU native patches (LOD loop, shaders, lights, mip streaming) stay dormant on Headless;
            // Mono, core non-GPU loops (Nav/SMB/NotifyInvisible), UI RectTransform, and JobWait remain active.
            MonoRuntimePatches.Init(Logger);
            MonoFastOpsPatches.Init(Logger);
            TypeByNameCacheOpt.Init(_harmony, Logger);
            if (!MonoRuntimePatches.IsTypeHashReady && !TypeByNameCacheOpt.IsAvailable)
                RuntimeGate.MarkUnavailable(Settings.FastMonoTypeHash, "disabled: native type_hash and TypeByName cache unavailable");
            UnityLoopPatches.Init(Logger);
            if (!isHeadless)
            {
                UnityCullReorderPatches.Init(Logger);
                UnityLodLoopV2Patch.Init(Logger);
                UnityShaderPatches.Init(Logger);
                UnityLightPatches.Init(Logger);
            }
            UnityUiPatches.Init(Logger);
            UnityJobWaitPatch.Init(Logger);
            UnityBotKernelPatches.Init(Logger);
            UnityIcallPatches.Init(Logger);
            if (!isHeadless)
            {
                UnityMipStreamingPatch.Init(Logger);
                MetaXrAudioPatches.Init(Logger);
            }

            // Managed systems (pure-GPU/rendering and GC controllers stay dormant on FIKA Headless)
            if (!isHeadless)
            {
                StaticLodCuller.Init(Logger);
            }
            CullingManagerOpt.Init(_harmony, Logger);
            if (!isHeadless)
            {
                LightSystemsOpt.Init(_harmony, Logger);
                AreaLightBatchOpt.Init(_harmony, Logger);
                ShadowCasterCuller.Init(_harmony, Logger);
                StreetsGlassCullingOpt.Init(_harmony, Logger);
                DistantShadowQualityOpt.Init(_harmony, Logger);
            }
            RaidFixes.Init(_harmony, Logger);
            if (!isHeadless)
            {
                DynamicDecalOpt.Init(_harmony, Logger);
                RenderPassOpt.Init(_harmony, Logger);
                PostFxScaleOpt.Init(_harmony, Logger);
                OpticFixes.Init(_harmony, Logger);
                VolumetricLightOpt.Init(_harmony, Logger);
                MipStreamingFix.Init(_harmony, Logger);
            }
            PhysicsFixes.Init(_harmony, Logger);
            VaultingPerfOpt.Init(_harmony, Logger);
            CombatPhysicsOpt.Init(_harmony, Logger);
            PhysicsGateOpt.Init(_harmony, Logger);
            BotCoverSearchOpt.Init(_harmony, Logger);
            BotCoreOpt.Init(_harmony, Logger);
            CombatLoopOpt.Init(_harmony, Logger);
            if (!isHeadless)
                ViewmodelInterpolation.Init(_harmony, Logger);
            AssetPoolFixes.Init(_harmony, Logger);
            FrameAllocOpt.Init(_harmony, Logger);
            NLogTimerCoalesceOpt.Init(_harmony, Logger);
            JitPrewarmOpt.Init(_harmony, Logger);
            JsonPerfOpt.Init(_harmony, Logger);
            MenuUiOpt.Init(_harmony, Logger);
            LoadingFixes.Init(_harmony, Logger);
            BundleLoadOpt.Init(_harmony, Logger);
            SceneLoadOpt.Init(_harmony, Logger);
            BotSpawnOpt.Init(_harmony, Logger);
            ItemDatabaseOpt.Init(_harmony, Logger);
            if (!isHeadless)
            {
                JobBudgetOpt.Init(_harmony, Logger);
                AudioLoadingOpt.Init(_harmony, Logger);
                StreamableBundles.Init(_harmony, Logger);
            }

            Config.SettingChanged += OnConfigSettingChanged;

            _initialized = true;
            OwnsFtfxVanillaOptimizations = !isHeadless;
            ApplyFixes();

            IReadOnlyList<(string Name, ulong Start, ulong End)> caves = NativePatchEngine.GetActiveCaves();
            Logger.LogInfo(
                $"{ModInfo.Author}-{ModInfo.Name} {ModInfo.DisplayVersion} initialized " +
                $"(Native={NativeBridge.Available}, AVX2={NativeBridge.HasAvx2}, Caves={caves.Count}, " +
                $"UnityMatch={BuildVerifier.UnityPlayerMatched}, MonoMatch={BuildVerifier.MonoBdwgcMatched}, " +
                $"MetaXrMatch={BuildVerifier.MetaXrAudioMatched}, " +
                $"Fika={RuntimeGate.IsFikaInstalled}, Headless={RuntimeGate.IsHeadless}).");

            if (Settings.DetailedPatchLogging.Value)
            {
                for (int i = 0; i < caves.Count; i++)
                {
                    (string name, ulong start, ulong end) = caves[i];
                    Logger.LogInfo($"  [Cave] {name}: 0x{start:X16}..0x{end:X16} ({end - start} B)");
                }
            }
        }
        catch
        {
            CleanupPartialInit();
            throw;
        }
    }

    private void CleanupPartialInit()
    {
        Config.SettingChanged -= OnConfigSettingChanged;

        if (!RuntimeGate.IsHeadless)
        {
            SafeCleanup(StreamableBundles.Shutdown);
            SafeCleanup(AudioLoadingOpt.Shutdown);
            SafeCleanup(JobBudgetOpt.Shutdown);
        }
        SafeCleanup(ItemDatabaseOpt.Shutdown);
        SafeCleanup(BotSpawnOpt.Shutdown);
        SafeCleanup(SceneLoadOpt.Shutdown);
        SafeCleanup(BundleLoadOpt.Shutdown);
        SafeCleanup(LoadingFixes.Shutdown);
        SafeCleanup(MenuUiOpt.Shutdown);
        SafeCleanup(JsonPerfOpt.Shutdown);
        SafeCleanup(JitPrewarmOpt.Shutdown);
        SafeCleanup(NLogTimerCoalesceOpt.Shutdown);
        SafeCleanup(FrameAllocOpt.Shutdown);
        SafeCleanup(AssetPoolFixes.Shutdown);
        if (!RuntimeGate.IsHeadless)
            SafeCleanup(ViewmodelInterpolation.Shutdown);
        SafeCleanup(CombatLoopOpt.Shutdown);
        SafeCleanup(BotCoreOpt.Shutdown);
        SafeCleanup(BotCoverSearchOpt.Shutdown);
        SafeCleanup(PhysicsGateOpt.Shutdown);
        SafeCleanup(CombatPhysicsOpt.Shutdown);
        SafeCleanup(VaultingPerfOpt.Shutdown);
        SafeCleanup(PhysicsFixes.Shutdown);
        if (!RuntimeGate.IsHeadless)
        {
            SafeCleanup(MipStreamingFix.Shutdown);
            SafeCleanup(VolumetricLightOpt.Shutdown);
            SafeCleanup(OpticFixes.Shutdown);
            SafeCleanup(PostFxScaleOpt.Shutdown);
            SafeCleanup(RenderPassOpt.Shutdown);
            SafeCleanup(DynamicDecalOpt.Shutdown);
        }
        SafeCleanup(RaidFixes.Shutdown);
        if (!RuntimeGate.IsHeadless)
        {
            SafeCleanup(DistantShadowQualityOpt.Shutdown);
            SafeCleanup(StreetsGlassCullingOpt.Shutdown);
            SafeCleanup(ShadowCasterCuller.Shutdown);
            SafeCleanup(AreaLightBatchOpt.Shutdown);
            SafeCleanup(LightSystemsOpt.Shutdown);
        }
        SafeCleanup(CullingManagerOpt.Shutdown);
        if (!RuntimeGate.IsHeadless)
        {
            SafeCleanup(StaticLodCuller.Shutdown);
            SafeCleanup(CullerBuildCache.Clear);
            SafeCleanup(CameraCullTracker.ResetGlobalSuspend);
        }

        SafeCleanup(() => TypeByNameCacheOpt.Shutdown(Logger));
        SafeCleanup(() => _harmony?.UnpatchSelf());
        _harmony = null;

        using (NativePatchEngine.BatchScope nativeBatch = NativePatchEngine.BeginBatch(Logger))
        {
            if (!RuntimeGate.IsHeadless)
            {
                SafeCleanup(() => MetaXrAudioPatches.Shutdown(Logger));
                SafeCleanup(() => UnityMipStreamingPatch.Shutdown(Logger));
            }
            SafeCleanup(() => UnityIcallPatches.Shutdown(Logger));
            SafeCleanup(() => UnityBotKernelPatches.Shutdown(Logger));
            SafeCleanup(() => UnityJobWaitPatch.Shutdown(Logger));
            SafeCleanup(() => UnityUiPatches.Shutdown(Logger));
            if (!RuntimeGate.IsHeadless)
            {
                SafeCleanup(() => UnityLightPatches.Shutdown(Logger));
                SafeCleanup(() => UnityShaderPatches.Shutdown(Logger));
                SafeCleanup(() => UnityLodLoopV2Patch.Shutdown(Logger));
                SafeCleanup(() => UnityCullReorderPatches.Shutdown(Logger));
            }
            SafeCleanup(() => UnityLoopPatches.Shutdown(Logger));
            SafeCleanup(() => MonoFastOpsPatches.Shutdown(Logger));
            SafeCleanup(() => MonoRuntimePatches.Shutdown(Logger));
            nativeBatch.Commit();
        }
        SafeCleanup(MonoRuntimePatches.FinalizePostBatchShutdown);

        SafeCleanup(NativePatchEngine.ClearCaveRegistry);
        SafeCleanup(LodGroupNative.Reset);
        OwnsFtfxVanillaOptimizations = false;
        _initialized = false;
        _gameStartedHooked = false;
        SafeCleanup(RuntimeGate.ResetAll);
    }

    private void SafeCleanup(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Logger.LogWarning($"[Plugin] Cleanup error: {ex.Message}");
        }
    }

    private void MarkUnavailableNativeConfigs()
    {
        // Background clip loading writes a native AudioClip field at a build-specific offset (managed code, no native DLL needed).
        if (!BuildVerifier.UnityPlayerMatched)
            RuntimeGate.MarkUnavailable(Settings.SoundClipLoading, "disabled: UnityPlayer build mismatch");

        if (!NativeBridge.Available)
        {
            const string reason = "disabled: EngineFixesNative.dll missing";
            RuntimeGate.MarkUnavailable(Settings.EnableNativePatches, reason);
            RuntimeGate.MarkUnavailable(Settings.FastMonoTypeHash, reason);
            RuntimeGate.MarkUnavailable(Settings.FastMonoWriteBarriers, reason);
            RuntimeGate.MarkUnavailable(Settings.FastMonoHashtableLookup, reason);
            RuntimeGate.MarkUnavailable(Settings.SkipMonoCoopGcStubs, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityCoreLoops, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityLodLoopV2, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityShaderProps, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityLightLoops, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityUiPass, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityJobWait, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityMipStreaming, reason);
            RuntimeGate.MarkUnavailable(Settings.FixMetaXrAudioBuzz, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityPlayableTraversal, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityPhysxShapeChange, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityStackAllocator, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityAnimatorBehaviours, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityIcalls, reason);
            RuntimeGate.MarkUnavailable(Settings.FastMonoArrayAndCopy, reason);
            RuntimeGate.MarkUnavailable(Settings.JobWaitSpinUs, reason);
            RuntimeGate.MarkUnavailable(Settings.MipStreamingUseDxgiBudget, reason);
            RuntimeGate.MarkUnavailable(Settings.PrewarmJitMethods, reason);
            RuntimeGate.MarkUnavailable(Settings.RecordJitMethods, reason);
            RuntimeGate.MarkUnavailable(Settings.JitPrewarmBudgetMs, reason);
            return;
        }

        if (!BuildVerifier.MonoBdwgcMatched)
        {
            const string reason = "disabled: mono build mismatch";
            RuntimeGate.MarkUnavailable(Settings.FastMonoWriteBarriers, reason);
            RuntimeGate.MarkUnavailable(Settings.FastMonoHashtableLookup, reason);
            RuntimeGate.MarkUnavailable(Settings.SkipMonoCoopGcStubs, reason);
            RuntimeGate.MarkUnavailable(Settings.FastMonoArrayAndCopy, reason);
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
            RuntimeGate.MarkUnavailable(Settings.FastUnityMipStreaming, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityPlayableTraversal, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityPhysxShapeChange, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityStackAllocator, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityAnimatorBehaviours, reason);
            RuntimeGate.MarkUnavailable(Settings.FastUnityIcalls, reason);
            RuntimeGate.MarkUnavailable(Settings.JobWaitSpinUs, reason);
            RuntimeGate.MarkUnavailable(Settings.StaticLodCull, reason);
        }

        if (!RuntimeGate.IsHeadless && !BuildVerifier.MetaXrAudioMatched)
        {
            string reason = BuildVerifier.MetaXrAudioBase == IntPtr.Zero
                ? "disabled: MetaXRAudioUnity.dll not loaded"
                : "disabled: MetaXRAudioUnity build mismatch";
            RuntimeGate.MarkUnavailable(Settings.FixMetaXrAudioBuzz, reason);
        }
    }

    private static void MarkHeadlessSkippedConfigs()
    {
        if (!RuntimeGate.IsHeadless)
            return;

        const string reason = "disabled: headless mode";
        RuntimeGate.MarkUnavailable(Settings.FastUnityLodLoopV2, reason);
        RuntimeGate.MarkUnavailable(Settings.FastUnityShaderProps, reason);
        RuntimeGate.MarkUnavailable(Settings.FastUnityLightLoops, reason);
        RuntimeGate.MarkUnavailable(Settings.FastUnityMipStreaming, reason);
        RuntimeGate.MarkUnavailable(Settings.FixMetaXrAudioBuzz, reason);
        RuntimeGate.MarkUnavailable(Settings.CullerWarmupMode, reason);
        RuntimeGate.MarkUnavailable(Settings.StaticLodCull, reason);
        RuntimeGate.MarkUnavailable(Settings.OptimizeLightSystems, reason);
        RuntimeGate.MarkUnavailable(Settings.CullShadowProxies, reason);
        RuntimeGate.MarkUnavailable(Settings.ShadowProxyMinSize, reason);
        RuntimeGate.MarkUnavailable(Settings.FixStreetsGlassCulling, reason);
        RuntimeGate.MarkUnavailable(Settings.PauseIdleDistantShadows, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowMoveMeters, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowSunDeg, reason);
        RuntimeGate.MarkUnavailable(Settings.FixDistantShadowResolution, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowResolution, reason);
        RuntimeGate.MarkUnavailable(Settings.AdjustDistantShadowFilterSamples, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowQuarterSamples, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowHalfSamples, reason);
        RuntimeGate.MarkUnavailable(Settings.DistantShadowFullSamples, reason);
        RuntimeGate.MarkUnavailable(Settings.PauseHiddenMenuVideos, reason);
        RuntimeGate.MarkUnavailable(Settings.OptimizeDeferredDecals, reason);
        RuntimeGate.MarkUnavailable(Settings.TrimIdleGpuPasses, reason);
        RuntimeGate.MarkUnavailable(Settings.PrismExposureResolutionPercent, reason);
        RuntimeGate.MarkUnavailable(Settings.UltimateBloomInputScalePercent, reason);
        RuntimeGate.MarkUnavailable(Settings.FixOpticScopeRendering, reason);
        RuntimeGate.MarkUnavailable(Settings.FastOpticDepthPrepass, reason);
        RuntimeGate.MarkUnavailable(Settings.DisableOpticSsr, reason);
        RuntimeGate.MarkUnavailable(Settings.OptimizeVolumetricLights, reason);
        RuntimeGate.MarkUnavailable(Settings.FixMipStreaming, reason);
        RuntimeGate.MarkUnavailable(Settings.MipStreamingUseDxgiBudget, reason);
        RuntimeGate.MarkUnavailable(Settings.MipStreamingVramBudgetPercent, reason);
        RuntimeGate.MarkUnavailable(Settings.MipStreamingMemoryBudgetMb, reason);
        RuntimeGate.MarkUnavailable(Settings.MipStreamingRenderersPerFrame, reason);
        RuntimeGate.MarkUnavailable(Settings.MipStreamingUploadTimeSliceMs, reason);
        RuntimeGate.MarkUnavailable(Settings.MipStreamingUploadBufferMb, reason);
        RuntimeGate.MarkUnavailable(Settings.MipStreamingMaxIoRequests, reason);
        RuntimeGate.MarkUnavailable(Settings.MipStreamingRetainUnusedMips, reason);
        RuntimeGate.MarkUnavailable(Settings.ProtectFirstPersonWeaponMips, reason);
        RuntimeGate.MarkUnavailable(Settings.FixGpuDrivenMipStreaming, reason);
        RuntimeGate.MarkUnavailable(Settings.MainCameraMipBiasOffset, reason);
        RuntimeGate.MarkUnavailable(Settings.OpticCameraMipBiasOffset, reason);
        RuntimeGate.MarkUnavailable(Settings.SortOpaqueByMaterial, reason);
        RuntimeGate.MarkUnavailable(Settings.DisableOtherMuzzleShadows, reason);
        RuntimeGate.MarkUnavailable(Settings.CacheCloudCommandBuffers, reason);
        RuntimeGate.MarkUnavailable(Settings.AutoVaultScanHz, reason);
        RuntimeGate.MarkUnavailable(Settings.ShellPhysicsMaxDistance, reason);
        RuntimeGate.MarkUnavailable(Settings.KeepTransformSyncAfterDeath, reason);
        RuntimeGate.MarkUnavailable(Settings.SmoothViewmodelSway, reason);
        RuntimeGate.MarkUnavailable(Settings.JitPrewarmBudgetMs, reason);
        RuntimeGate.MarkUnavailable(Settings.ReuseEmptyGuiLayout, reason);
        RuntimeGate.MarkUnavailable(Settings.FastWishlistEvents, reason);
        RuntimeGate.MarkUnavailable(Settings.FastHandbookLookup, reason);
        RuntimeGate.MarkUnavailable(Settings.FastFilterPanel, reason);
        RuntimeGate.MarkUnavailable(Settings.TrimTradingItemViewRebuilds, reason);
        RuntimeGate.MarkUnavailable(Settings.FastCompoundExtraSize, reason);
        RuntimeGate.MarkUnavailable(Settings.FastUiBindableEvents, reason);
        RuntimeGate.MarkUnavailable(Settings.FixDecalArraysAndIconRenders, reason);
        RuntimeGate.MarkUnavailable(Settings.MipLimitFromTextureQuality, reason);
        RuntimeGate.MarkUnavailable(Settings.MarkItemTexturesStreamable, reason);
        // Vanilla's loop budget on a 1 FPS idle headless is huge; a per-frame cap there would throttle bot spawning.
        RuntimeGate.MarkUnavailable(Settings.RaidJobSchedulerBudgetMs, reason);
        // FIKA Headless stubs SpatialAudioSystem.Initialize and has no audio listener.
        RuntimeGate.MarkUnavailable(Settings.AudioLoadingBatchSize, reason);
        RuntimeGate.MarkUnavailable(Settings.SoundClipLoading, reason);
        // Section 9 visual-only / Headless-stubbed items (all other Section 9 items stay active on Headless).
        RuntimeGate.MarkUnavailable(Settings.OptimizeMuzzleUpdates, reason);
        RuntimeGate.MarkUnavailable(Settings.SkipThirdPersonFovCoroutines, reason);
    }

    private void PatchLifecycle(Harmony harmony)
    {
        _gameStartedHooked = false;

        var onAwake = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.Awake));
        if (onAwake != null)
        {
            harmony.Patch(onAwake, postfix: new HarmonyMethod(typeof(Plugin), nameof(OnGameWorldAwakePostfix)));
        }

        var onStarted = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.OnGameStarted));
        if (onStarted != null)
        {
            // Priority.First runs before normal-priority postfixes (e.g. SPT's DisablePMCExtractsForScavsPatch)
            // so an exception in a downstream postfix cannot skip EngineFixes' raid-start lifecycle.
            harmony.Patch(onStarted, postfix: new HarmonyMethod(typeof(Plugin), nameof(OnGameWorldStartedPostfix)) { priority = Priority.First });
            _gameStartedHooked = true;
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
            if (__instance != null && (__instance is HideoutGameWorld || __instance is NarrateGameWorld))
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
            if (__instance == null)
                return;

            bool wasInRaid = RuntimeGate.InRaid;
            bool isHideout = __instance is HideoutGameWorld || __instance is NarrateGameWorld;
            bool isRaid = !isHideout;
            int worldId = __instance.GetInstanceID();

            // Deduplicate if Update() already recovered GameStatus.Started for this exact GameWorld
            // or if OnGameStarted fires twice on the same instance (prevents destructive NotifyRaidEnd mid-raid).
            if (isRaid && wasInRaid && _activeRaidWorldId == worldId)
                return;

            // Run any missed-Dispose raid teardown BEFORE flipping into the new scene state,
            // preserving newly loaded LevelPhysicsSettings / LevelSettings budgets on back-to-back raids.
            if (wasInRaid)
            {
                _activeRaidWorldId = 0;
                RuntimeGate.SetSceneState(inRaid: false, inHideout: false);
                NotifyRaidEnd(preserveActiveSceneConfig: isRaid);
            }

            RuntimeGate.SetSceneState(inRaid: isRaid, inHideout: isHideout);
            if (isRaid)
            {
                _activeRaidWorldId = worldId;
                NotifyRaidStart();
            }
            else
            {
                _activeRaidWorldId = 0;
            }

            RuntimeGate.RequestApplyFixes();
        }
        catch (Exception ex)
        {
            LogSource?.LogError($"[Plugin] OnGameWorldStartedPostfix error: {ex}");
        }
    }

    private static void OnGameWorldDisposePrefix(GameWorld __instance)
    {
        try
        {
            if (Singleton<GameWorld>.Instantiated && !ReferenceEquals(Singleton<GameWorld>.Instance, __instance))
                return;

            bool wasInRaid = RuntimeGate.InRaid;
            bool wasInHideout = RuntimeGate.InHideout;
            RuntimeGate.SetSceneState(inRaid: false, inHideout: false);
            if (wasInRaid)
            {
                NotifyRaidEnd();
            }
            else
            {
                NotifyNonRaidWorldDispose(wasInHideout);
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
        LoadingFixes.OnRaidStart();
        JitPrewarmOpt.OnRaidLoadingStarted();
        if (!RuntimeGate.IsHeadless)
        {
            CameraCullTracker.ResetGlobalSuspend();
            LodGroupNative.ClearAllForcedBits();
            StaticLodCuller.OnRaidStart();
            ShadowCasterCuller.OnRaidStart();
        }
        RaidFixes.OnRaidStart();
        if (!RuntimeGate.IsHeadless)
        {
            MipStreamingFix.OnRaidStart();
            StreamableBundles.OnRaidStart();
        }
        PhysicsFixes.OnRaidStart();
        VaultingPerfOpt.OnRaidStart();
        CombatPhysicsOpt.OnRaidStart();
        PhysicsGateOpt.OnRaidStart();
        BotCoreOpt.OnRaidStart();
        CombatLoopOpt.OnRaidStart();
        if (!RuntimeGate.IsHeadless)
            ViewmodelInterpolation.OnRaidStart();
    }

    private static void SafeStaticStep(string stepName, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            LogSource?.LogError($"[Plugin] {stepName} error: {ex}");
        }
    }

    private static void NotifyNonRaidWorldDispose(bool wasInHideout)
    {
        _activeRaidWorldId = 0;
        if (wasInHideout && !RuntimeGate.IsHeadless)
            SafeStaticStep("MipStreamingFix.OnWorldDispose", () => MipStreamingFix.OnWorldDispose());

        // Always clear systems that can observe objects before OnGameStarted (pre-raid aborts)
        // or inside Hideout (Shooting Range viewmodel smoothing, AmbientLight, AreaLights, RenderPassOpt)
        // so no GameWorld or scene refs leak.
        SafeStaticStep("RaidFixes.OnRaidEnd", RaidFixes.OnRaidEnd);
        SafeStaticStep("PhysicsGateOpt.OnRaidEnd", () => PhysicsGateOpt.OnRaidEnd());
        SafeStaticStep("BotCoverSearchOpt.OnRaidEnd", BotCoverSearchOpt.OnRaidEnd);
        SafeStaticStep("BotCoreOpt.OnRaidEnd", BotCoreOpt.OnRaidEnd);
        SafeStaticStep("CombatLoopOpt.OnRaidEnd", CombatLoopOpt.OnRaidEnd);
        SafeStaticStep("FrameAllocOpt.OnRaidEnd", FrameAllocOpt.OnRaidEnd);
        if (!RuntimeGate.IsHeadless)
        {
            SafeStaticStep("AreaLightBatchOpt.OnRaidEnd", AreaLightBatchOpt.OnRaidEnd);
            SafeStaticStep("StreetsGlassCullingOpt.OnRaidEnd", StreetsGlassCullingOpt.OnRaidEnd);
            SafeStaticStep("DistantShadowQualityOpt.OnRaidEnd", DistantShadowQualityOpt.OnRaidEnd);
            SafeStaticStep("DynamicDecalOpt.OnRaidEnd", DynamicDecalOpt.OnRaidEnd);
            SafeStaticStep("RenderPassOpt.OnRaidEnd", RenderPassOpt.OnRaidEnd);
            SafeStaticStep("ViewmodelInterpolation.OnRaidEnd", ViewmodelInterpolation.OnRaidEnd);
            SafeStaticStep("OpticFixes.OnRaidEnd", OpticFixes.OnRaidEnd);
        }
    }

    private static void NotifyRaidEnd(bool preserveActiveSceneConfig = false)
    {
        _activeRaidWorldId = 0;
        if (!RuntimeGate.IsHeadless)
        {
            SafeStaticStep("StaticLodCuller.OnRaidEnd", StaticLodCuller.OnRaidEnd);
            SafeStaticStep("LodGroupNative.ClearAllForcedBits", LodGroupNative.ClearAllForcedBits);
            SafeStaticStep("CameraCullTracker.ResetGlobalSuspend", CameraCullTracker.ResetGlobalSuspend);
        }
        SafeStaticStep("CullingManagerOpt.OnRaidEnd", CullingManagerOpt.OnRaidEnd);
        if (!RuntimeGate.IsHeadless)
        {
            SafeStaticStep("LightSystemsOpt.OnRaidEnd", LightSystemsOpt.OnRaidEnd);
            SafeStaticStep("AreaLightBatchOpt.OnRaidEnd", AreaLightBatchOpt.OnRaidEnd);
            SafeStaticStep("ShadowCasterCuller.OnRaidEnd", ShadowCasterCuller.OnRaidEnd);
            SafeStaticStep("StreetsGlassCullingOpt.OnRaidEnd", StreetsGlassCullingOpt.OnRaidEnd);
            SafeStaticStep("DistantShadowQualityOpt.OnRaidEnd", DistantShadowQualityOpt.OnRaidEnd);
            SafeStaticStep("CullerBuildCache.Clear", CullerBuildCache.Clear);
        }
        SafeStaticStep("RaidFixes.OnRaidEnd", RaidFixes.OnRaidEnd);
        if (!RuntimeGate.IsHeadless)
        {
            SafeStaticStep("DynamicDecalOpt.OnRaidEnd", DynamicDecalOpt.OnRaidEnd);
            SafeStaticStep("RenderPassOpt.OnRaidEnd", RenderPassOpt.OnRaidEnd);
            SafeStaticStep("OpticFixes.OnRaidEnd", OpticFixes.OnRaidEnd);
            SafeStaticStep("VolumetricLightOpt.OnRaidEnd", VolumetricLightOpt.OnRaidEnd);
            SafeStaticStep("MipStreamingFix.OnRaidEnd", () => MipStreamingFix.OnRaidEnd(preserveActiveSceneConfig));
            SafeStaticStep("StreamableBundles.OnRaidEnd", StreamableBundles.OnRaidEnd);
        }
        SafeStaticStep("PhysicsFixes.OnRaidEnd", () => PhysicsFixes.OnRaidEnd(preserveActiveSceneConfig));
        SafeStaticStep("VaultingPerfOpt.OnRaidEnd", VaultingPerfOpt.OnRaidEnd);
        SafeStaticStep("CombatPhysicsOpt.OnRaidEnd", CombatPhysicsOpt.OnRaidEnd);
        SafeStaticStep("PhysicsGateOpt.OnRaidEnd", () => PhysicsGateOpt.OnRaidEnd(preserveActiveSceneConfig));
        SafeStaticStep("BotCoverSearchOpt.OnRaidEnd", BotCoverSearchOpt.OnRaidEnd);
        SafeStaticStep("BotCoreOpt.OnRaidEnd", BotCoreOpt.OnRaidEnd);
        SafeStaticStep("CombatLoopOpt.OnRaidEnd", CombatLoopOpt.OnRaidEnd);
        if (!RuntimeGate.IsHeadless)
            SafeStaticStep("ViewmodelInterpolation.OnRaidEnd", ViewmodelInterpolation.OnRaidEnd);
        SafeStaticStep("AssetPoolFixes.OnRaidEnd", AssetPoolFixes.OnRaidEnd);
        SafeStaticStep("FrameAllocOpt.OnRaidEnd", FrameAllocOpt.OnRaidEnd);
        SafeStaticStep("MenuUiOpt.OnRaidEnd", MenuUiOpt.OnRaidEnd);
    }

    private void OnConfigSettingChanged(object? sender, SettingChangedEventArgs e)
    {
        RuntimeGate.RequestApplyFixes();
    }

    private void ApplyFixes()
    {
        RuntimeGate.FlushPendingAnnotations();
        RuntimeGate.SyncVolatileGates();

        using (NativePatchEngine.BatchScope nativeBatch = NativePatchEngine.BeginBatch(Logger))
        {
            MonoRuntimePatches.Apply(Logger);
            MonoFastOpsPatches.Apply(Logger);
            TypeByNameCacheOpt.Apply(Logger);
            UnityLoopPatches.Apply(Logger);
            if (!RuntimeGate.IsHeadless)
            {
                UnityCullReorderPatches.Apply(Logger);
                UnityLodLoopV2Patch.Apply(Logger);
                UnityShaderPatches.Apply(Logger);
                UnityLightPatches.Apply(Logger);
            }
            UnityUiPatches.Apply(Logger);
            UnityJobWaitPatch.Apply(Logger);
            UnityBotKernelPatches.Apply(Logger);
            UnityIcallPatches.Apply(Logger);
            if (!RuntimeGate.IsHeadless)
            {
                UnityMipStreamingPatch.Apply(Logger);
                MetaXrAudioPatches.Apply(Logger);
            }
            nativeBatch.Commit();
        }
        if (!RuntimeGate.IsHeadless)
        {
            UnityLodLoopV2Patch.ReconcilePostBatch(Logger);
            MetaXrAudioPatches.ReconcilePostBatch(Logger);
        }

        if (!RuntimeGate.IsHeadless)
        {
            SafeStaticStep("StaticLodCuller.Apply", () => StaticLodCuller.Apply(RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.StaticLodCull)));
        }
        SafeStaticStep("CullingManagerOpt.Apply", CullingManagerOpt.Apply);
        if (!RuntimeGate.IsHeadless)
        {
            SafeStaticStep("LightSystemsOpt.Apply", LightSystemsOpt.Apply);
            SafeStaticStep("AreaLightBatchOpt.Apply", AreaLightBatchOpt.Apply);
            SafeStaticStep("ShadowCasterCuller.Apply", ShadowCasterCuller.Apply);
            SafeStaticStep("StreetsGlassCullingOpt.Apply", StreetsGlassCullingOpt.Apply);
            SafeStaticStep("DistantShadowQualityOpt.Apply", DistantShadowQualityOpt.Apply);
        }
        SafeStaticStep("RaidFixes.Apply", RaidFixes.Apply);
        if (!RuntimeGate.IsHeadless)
        {
            SafeStaticStep("DynamicDecalOpt.Apply", DynamicDecalOpt.Apply);
            SafeStaticStep("RenderPassOpt.Apply", RenderPassOpt.Apply);
            SafeStaticStep("OpticFixes.Apply", OpticFixes.Apply);
            SafeStaticStep("VolumetricLightOpt.Apply", VolumetricLightOpt.Apply);
            SafeStaticStep("MipStreamingFix.Apply", MipStreamingFix.Apply);
        }
        SafeStaticStep("PhysicsFixes.Apply", PhysicsFixes.Apply);
        SafeStaticStep("PhysicsGateOpt.Apply", PhysicsGateOpt.Apply);
        SafeStaticStep("BotCoverSearchOpt.Apply", BotCoverSearchOpt.Apply);
        SafeStaticStep("BotCoreOpt.Apply", BotCoreOpt.Apply);
        SafeStaticStep("CombatLoopOpt.Apply", CombatLoopOpt.Apply);
        if (!RuntimeGate.IsHeadless)
            SafeStaticStep("ViewmodelInterpolation.Apply", ViewmodelInterpolation.Apply);
        SafeStaticStep("NLogTimerCoalesceOpt.Apply", NLogTimerCoalesceOpt.Apply);
        SafeStaticStep("JitPrewarmOpt.Apply", JitPrewarmOpt.Apply);
        SafeStaticStep("JsonPerfOpt.Apply", JsonPerfOpt.Apply);
        SafeStaticStep("LoadingFixes.Apply", LoadingFixes.Apply);
        SafeStaticStep("BundleLoadOpt.Apply", BundleLoadOpt.Apply);
        SafeStaticStep("BotSpawnOpt.Apply", BotSpawnOpt.Apply);
        SafeStaticStep("ItemDatabaseOpt.Apply", ItemDatabaseOpt.Apply);
        if (!RuntimeGate.IsHeadless)
        {
            SafeStaticStep("AudioLoadingOpt.Apply", AudioLoadingOpt.Apply);
            SafeStaticStep("JobBudgetOpt.Apply", JobBudgetOpt.Apply);
        }
    }

    private void Update()
    {
        FlushPendingWarnings();

        if (_abortedForConflict || !_initialized)
            return;

        // Reconcile Hideout and raid-exit state defensively against Singleton<GameWorld>.
        // Always guard Unity fake-null via `world != null` before C# `is` pattern checks.
        GameWorld? world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        if (world != null && (world is HideoutGameWorld || world is NarrateGameWorld))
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
        else if (world != null)
        {
            // Recover raid-start state if OnGameStarted could not be hooked, or if an earlier
            // OnGameStarted patch threw before OnGameWorldStartedPostfix ran.
            // Solo EFT, FIKA Host/Client, and FIKA Headless all set GameStatus.Started immediately before
            // invoking OnGameStarted() synchronously; _activeRaidWorldId deduplicates if a mod yields in between.
            if (!RuntimeGate.InRaid)
            {
                bool gameStarted = Singleton<AbstractGame>.Instantiated
                    && Singleton<AbstractGame>.Instance != null
                    && Singleton<AbstractGame>.Instance.Status == GameStatus.Started;
                bool raidStarted = gameStarted || (!_gameStartedHooked && world.MainPlayer != null);
                if (raidStarted)
                {
                    _activeRaidWorldId = world.GetInstanceID();
                    RuntimeGate.SetSceneState(inRaid: true, inHideout: false);
                    NotifyRaidStart();
                    RuntimeGate.RequestApplyFixes();
                }
            }
        }
        else if (RuntimeGate.InRaid || RuntimeGate.InHideout)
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
                NotifyNonRaidWorldDispose(wasInHideout: true);
            }
            RuntimeGate.RequestApplyFixes();
        }

        LoadingFixes.Tick();
        if (RuntimeGate.ConsumeApplyFixesPending())
        {
            ApplyFixes();
        }

        if (!RuntimeGate.IsHeadless)
        {
            StaticLodCuller.Tick();
            LightSystemsOpt.Tick();
            ShadowCasterCuller.Tick();
            StreetsGlassCullingOpt.Tick();
            DistantShadowQualityOpt.Tick();
        }
        RaidFixes.Tick();
        JitPrewarmOpt.Tick();
        if (!RuntimeGate.IsHeadless)
        {
            MipStreamingFix.Tick();
            StreamableBundles.Tick();
        }
    }

    private void Start()
    {
        if (_abortedForConflict || !_initialized)
            return;

        if (!RuntimeGate.IsHeadless)
            OpticFixes.NotifyChainloaderComplete();

        CheckFuckTheseFxCompatibility();
        CheckSptSpeedupsCompatibility();
    }

    private void CheckSptSpeedupsCompatibility()
    {
        (int itemRemoved, _) = ItemDatabaseOpt.DisableOverlappingSpeedupsHooks();
        (int memRemoved, _) = BotSpawnOpt.DisableOverlappingSpeedupsHooks();
        int totalRemoved = itemRemoved + memRemoved;
        if (totalRemoved <= 0)
            return;

        string verText = "unknown";
        for (int i = 0; i < ItemDatabasePolicy.SpeedupsHarmonyOwners.Length; i++)
        {
            if (Chainloader.PluginInfos.TryGetValue(ItemDatabasePolicy.SpeedupsHarmonyOwners[i], out PluginInfo? info)
                && info.Metadata?.Version != null)
            {
                verText = info.Metadata.Version.ToString();
                break;
            }
        }

        Logger.LogWarning(
            $"[Plugin] Detected SPT Speedups {verText}: disabled {totalRemoved} overlapping MemoryCleanup/ItemDatabase Harmony hook(s) " +
            "so EngineFixes owns both cleanly (SPT Speedups' Hand-in checks remain active).");
    }

    private void CheckFuckTheseFxCompatibility()
    {
        if (!Chainloader.PluginInfos.TryGetValue(FuckTheseFxGuid, out PluginInfo? ftfxInfo))
            return;

        if (RuntimeGate.IsHeadless)
        {
            Logger.LogWarning(
                "Detected client-only FuckTheseFX installed on a FIKA Headless host. " +
                "EngineFixes' GPU rendering optimizations stay dormant on Headless; remove FuckTheseFX from the Headless plugins folder.");
            return;
        }

        System.Version? ftfxVer = ftfxInfo.Metadata?.Version;
        if (ftfxVer == null || ftfxVer < MinCompatibleFtfxVersion)
        {
            string verText = ftfxVer?.ToString() ?? "unknown";
            Logger.LogWarning(
                $"Detected FuckTheseFX {verText}. EngineFixes now includes its vanilla rendering optimizations " +
                "(Streets glass culling, neutral screen-effect skips, Prism exposure resolution, Ultimate Bloom scale, and distant shadow resolution/sampling). " +
                $"Please upgrade FuckTheseFX to {MinCompatibleFtfxVersion}+ (which auto-yields those fixes to EngineFixes). " +
                "No mods or settings were disabled.");
            RuntimeGate.QueueWarning($"FuckTheseFX {verText} overlaps with EngineFixes - please upgrade FuckTheseFX to {MinCompatibleFtfxVersion}+.");
        }
        else
        {
            bool yielded = true;
            try
            {
                PropertyInfo? ownsProp = ftfxInfo.Instance?.GetType().GetProperty(
                    "EngineFixesOwnsVanillaOptimizations",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (ownsProp != null && ownsProp.PropertyType == typeof(bool))
                    yielded = Equals(ownsProp.GetValue(null, null), true);
            }
            catch { }

            if (!yielded)
            {
                Logger.LogWarning(
                    $"Detected FuckTheseFX {ftfxVer}, but it did not yield its folded vanilla optimizations to EngineFixes " +
                    "(possible plugin load-order issue). No mods or settings were disabled.");
                RuntimeGate.QueueWarning($"FuckTheseFX {ftfxVer} did not yield overlapping vanilla fixes to EngineFixes (check load order).");
            }
            else if (Settings.DetailedPatchLogging.Value)
            {
                Logger.LogInfo($"[Plugin] Detected compatible FuckTheseFX {ftfxVer}; FTFX auto-yields folded vanilla optimizations to EngineFixes.");
            }
        }
    }

    private void OnApplicationFocus(bool hasFocus)
    {
        if (!_initialized || _abortedForConflict)
            return;
        VaultingPerfOpt.OnApplicationFocus(hasFocus);
    }

    private void OnApplicationQuit()
    {
        _applicationQuitting = true;
        if (!_initialized || _abortedForConflict)
            return;
        SafeCleanup(JitPrewarmOpt.OnApplicationQuit);
        SafeCleanup(NLogTimerCoalesceOpt.OnApplicationQuit);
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
        _activeRaidWorldId = 0;
        if (_initialized)
        {
            Config.SettingChanged -= OnConfigSettingChanged;

            // New systems first, each isolated so one failing teardown cannot skip Harmony and native restore below.
            if (!RuntimeGate.IsHeadless)
            {
                SafeCleanup(StreamableBundles.Shutdown);
                SafeCleanup(AudioLoadingOpt.Shutdown);
                SafeCleanup(JobBudgetOpt.Shutdown);
            }
            SafeCleanup(ItemDatabaseOpt.Shutdown);
            SafeCleanup(BotSpawnOpt.Shutdown);
            SafeCleanup(SceneLoadOpt.Shutdown);
            SafeCleanup(BundleLoadOpt.Shutdown);
            SafeCleanup(LoadingFixes.Shutdown);

            // 1. Shut down all managed systems symmetrically (each isolated so one failing teardown
            //    never skips Harmony.UnpatchSelf or native patch restoration below).
            SafeCleanup(MenuUiOpt.Shutdown);
            SafeCleanup(JsonPerfOpt.Shutdown);
            SafeCleanup(JitPrewarmOpt.Shutdown);
            SafeCleanup(NLogTimerCoalesceOpt.Shutdown);
            SafeCleanup(FrameAllocOpt.Shutdown);
            SafeCleanup(AssetPoolFixes.Shutdown);
            if (!RuntimeGate.IsHeadless)
                SafeCleanup(ViewmodelInterpolation.Shutdown);
            SafeCleanup(CombatLoopOpt.Shutdown);
            SafeCleanup(BotCoreOpt.Shutdown);
            SafeCleanup(BotCoverSearchOpt.Shutdown);
            SafeCleanup(PhysicsGateOpt.Shutdown);
            SafeCleanup(CombatPhysicsOpt.Shutdown);
            SafeCleanup(VaultingPerfOpt.Shutdown);
            SafeCleanup(PhysicsFixes.Shutdown);
            if (!RuntimeGate.IsHeadless)
            {
                SafeCleanup(MipStreamingFix.Shutdown);
                SafeCleanup(VolumetricLightOpt.Shutdown);
                SafeCleanup(OpticFixes.Shutdown);
                SafeCleanup(PostFxScaleOpt.Shutdown);
                SafeCleanup(RenderPassOpt.Shutdown);
                SafeCleanup(DynamicDecalOpt.Shutdown);
            }
            SafeCleanup(RaidFixes.Shutdown);
            if (!RuntimeGate.IsHeadless)
            {
                SafeCleanup(DistantShadowQualityOpt.Shutdown);
                SafeCleanup(StreetsGlassCullingOpt.Shutdown);
                SafeCleanup(ShadowCasterCuller.Shutdown);
                SafeCleanup(AreaLightBatchOpt.Shutdown);
                SafeCleanup(LightSystemsOpt.Shutdown);
            }
            SafeCleanup(CullingManagerOpt.Shutdown);
            if (!RuntimeGate.IsHeadless)
            {
                SafeCleanup(StaticLodCuller.Shutdown);
                SafeCleanup(CullerBuildCache.Clear);
                SafeCleanup(CameraCullTracker.ResetGlobalSuspend);
            }

            SafeCleanup(() => TypeByNameCacheOpt.Shutdown(Logger));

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

            // 3. Restore every native patch stop-the-world in a single batch pass; keep cave pages
            //    mapped until OS exit so active worker threads returning from callees never UAF on VirtualFree.
            using (NativePatchEngine.BatchScope nativeBatch = NativePatchEngine.BeginBatch(Logger))
            {
                if (!RuntimeGate.IsHeadless)
                {
                    SafeCleanup(() => MetaXrAudioPatches.Shutdown(Logger));
                    SafeCleanup(() => UnityMipStreamingPatch.Shutdown(Logger));
                }
                SafeCleanup(() => UnityIcallPatches.Shutdown(Logger));
                SafeCleanup(() => UnityBotKernelPatches.Shutdown(Logger));
                SafeCleanup(() => UnityJobWaitPatch.Shutdown(Logger));
                SafeCleanup(() => UnityUiPatches.Shutdown(Logger));
                if (!RuntimeGate.IsHeadless)
                {
                    SafeCleanup(() => UnityLightPatches.Shutdown(Logger));
                    SafeCleanup(() => UnityShaderPatches.Shutdown(Logger));
                    SafeCleanup(() => UnityLodLoopV2Patch.Shutdown(Logger));
                    SafeCleanup(() => UnityCullReorderPatches.Shutdown(Logger));
                }
                SafeCleanup(() => UnityLoopPatches.Shutdown(Logger));
                SafeCleanup(() => MonoFastOpsPatches.Shutdown(Logger));
                SafeCleanup(() => MonoRuntimePatches.Shutdown(Logger, _applicationQuitting));
                nativeBatch.Commit();
            }
            SafeCleanup(MonoRuntimePatches.FinalizePostBatchShutdown);

            SafeCleanup(NativePatchEngine.ClearCaveRegistry);
            SafeCleanup(LodGroupNative.Reset);
            OwnsFtfxVanillaOptimizations = false;
            _initialized = false;
            _gameStartedHooked = false;
        }

        SafeCleanup(RuntimeGate.ResetAll);
    }

    private bool TryHandleSupersededPlugin(
        string guid,
        string displayName,
        string sectionsLabel,
        string folderHint,
        List<string> ejectedWarnings,
        Action? afterEject = null,
        string? extraLogDetail = null)
    {
        if (!Chainloader.PluginInfos.TryGetValue(guid, out PluginInfo? pluginInfo))
            return true;

        if (!TryEjectSupersededPlugin(pluginInfo, guid, displayName, out string? failureReason))
        {
            _abortedForConflict = true;
            Logger.LogError(
                $"EngineFixes includes {displayName} ({sectionsLabel}) and could not cleanly disable the standalone copy ({failureReason}). " +
                $"Remove {folderHint} and restart. EngineFixes aborted initialization with zero patches installed.");
            RuntimeGate.Init(Logger);
            RuntimeGate.QueueWarning($"EngineFixes disabled: remove {displayName} and restart.");
            return false;
        }

        afterEject?.Invoke();

        string ver = pluginInfo.Metadata?.Version?.ToString() ?? "unknown";
        Logger.LogWarning(
            $"EngineFixes includes {displayName} ({sectionsLabel}) and automatically disabled standalone {displayName} {ver} " +
            $"(all Harmony patches removed) so EngineFixes' updated code runs cleanly. You can safely delete {folderHint}{extraLogDetail ?? string.Empty}.");
        ejectedWarnings.Add($"EngineFixes auto-disabled standalone {displayName}; you can safely delete it.");
        return true;
    }

    /// <summary>
    /// Cleanly disables and destroys a superseded standalone plugin that supports symmetric <c>OnDisable</c> or
    /// <c>OnDestroy</c> teardown (e.g. FuckThisLoadingScreen, FuckThesePhysics), sweeps any leftover Harmony patch
    /// owners under its GUID prefix, and verifies zero patches remain before returning true. Fails closed (returns
    /// false) if any step fails or patches remain.
    /// </summary>
    private static bool TryEjectSupersededPlugin(PluginInfo pluginInfo, string guid, string displayName, out string? failureReason)
    {
        failureReason = null;
        try
        {
            BaseUnityPlugin? instance = pluginInfo.Instance;
            if (instance != null)
            {
                // Setting enabled = false + DestroyImmediate synchronously invokes both OnDisable() (FTLS)
                // and OnDestroy() (FTP) BEFORE EngineFixes scans Harmony triggers or installs any patches.
                instance.enabled = false;
                UnityEngine.Object.DestroyImmediate(instance);
            }

            // Belt-and-suspenders sweep for older releases or any sub-Harmony ID not unpatched in OnDisable().
            HashSet<string> leftoverOwners = CollectMatchingHarmonyOwners(guid);
            foreach (string owner in leftoverOwners)
            {
                Harmony.UnpatchID(owner);
            }

            HashSet<string> remaining = CollectMatchingHarmonyOwners(guid);
            if (remaining.Count > 0)
            {
                failureReason = $"leftover Harmony patch owners for {displayName}: {string.Join(", ", remaining)}";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            failureReason = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static HashSet<string> CollectMatchingHarmonyOwners(string guid)
    {
        var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string dottedPrefix = guid + ".";
        foreach (MethodBase method in Harmony.GetAllPatchedMethods())
        {
            Patches? info = Harmony.GetPatchInfo(method);
            if (info == null)
                continue;

            AddMatchingOwners(info.Prefixes, guid, dottedPrefix, owners);
            AddMatchingOwners(info.Postfixes, guid, dottedPrefix, owners);
            AddMatchingOwners(info.Transpilers, guid, dottedPrefix, owners);
            AddMatchingOwners(info.Finalizers, guid, dottedPrefix, owners);
            AddMatchingOwners(info.ILManipulators, guid, dottedPrefix, owners);
        }

        return owners;
    }

    private static void AddMatchingOwners(
        IReadOnlyList<Patch>? patches,
        string guid,
        string dottedPrefix,
        HashSet<string> owners)
    {
        if (patches == null)
            return;

        for (int i = 0; i < patches.Count; i++)
        {
            string? owner = patches[i]?.owner;
            if (owner != null
                && (owner.Equals(guid, StringComparison.OrdinalIgnoreCase)
                    || owner.StartsWith(dottedPrefix, StringComparison.OrdinalIgnoreCase)))
            {
                owners.Add(owner);
            }
        }
    }
}
