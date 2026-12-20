using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Airdrop;
using EFT.CameraControl;
using EFT.EnvironmentEffect;
using EFT.Hideout;
using EFT.InventoryLogic;
using EFT.SynchronizableObjects;
using EFT.UI;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Video;

namespace EngineFixes.Systems;

/// <summary>
/// Clean-room rendering, idle-GPU, camera-sorting, muzzle-shadow, menu-video, and raid-leak fixes
/// derived from EFT 0.16.9.40743 Assembly-CSharp ground truth with full symmetrical teardown.
/// </summary>
internal static class RaidFixes
{
    private const int IdleCheckFrameInterval = 15;
    private const string DefaultDistantShadowBlendKeyword = "DISTANT_SHADOWS_BLEND";

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _preCullSubscribed;
    private static int _raidStartFrame;
    private static int _lastIdleCheckFrame;

    // Menu video pause state (weak refs + instance ID dedup; zero raid/hideout VideoPlayers touched)
    private static readonly List<WeakReference<VideoPlayer>> PausedMenuVideos = new();
    private static readonly HashSet<int> PausedMenuVideoIds = new();
    private static int _pendingMenuVideoPauseRetries;
    private static int _lastMenuVideoRetryFrame;

    // Off-camera AmbientLight tracking (strictly int instance IDs; zero Camera refs retained)
    private static readonly Dictionary<int, int> CameraLastCullFrame = new();
    private static readonly HashSet<int> InactiveAmbientCamIds = new();

    // Broken indoor trigger recovery attempts (strictly int EnvironmentManagerBase instance IDs;
    // guarantees at most one scene scan per broken manager instance when opt-in recovery is ON)
    private static readonly HashSet<int> RecoveryAttemptedEnvManagerIds = new();
    // Duplicate EnvironmentManager instances that deactivated themselves in Init() while the donor singleton
    // was still alive (captured at scene load so opt-in recovery can bind their TriggerGroup in O(1) without
    // scanning inactive objects). Cleared only in OnRaidEnd()/Shutdown(), never OnRaidStart().
    private static readonly List<WeakReference<EnvironmentManager>> DeferredReplacementEnvManagers = new();
    private static readonly HashSet<int> DeferredReplacementEnvManagerIds = new();

    // Truly dead player tracking (strictly int Player instance IDs populated on Player.OnDead;
    // keeps FIKA Revive downed players, whose IsAlive is false without OnDead, completely untouched)
    private static readonly HashSet<int> DeadPlayerIds = new();

    // Idle screen-effect tracking (only components explicitly disabled by EngineFixes are re-enabled)
    private static readonly Dictionary<int, WeakReference<MonoBehaviour>> DisabledScreenEffects = new();
    private static readonly List<WeakReference<DistortCameraFX>> DisabledDistortFx = new();
    private static readonly List<WeakReference<CC_Grayscale>> DisabledCcGrayscale = new();
    private static readonly List<WeakReference<PostprocessGrayscale>> DisabledPostGrayscale = new();
    private static int _cachedEffectMainCamId;
    private static int _cachedEffectOpticCamId;
    private static readonly List<WeakReference<BloodOnScreen>> TrackedBloodOnScreen = new();
    private static readonly List<WeakReference<DeathFade>> TrackedDeathFade = new();
    private static readonly List<WeakReference<PostprocessGrayscale>> TrackedPostGrayscale = new();
    private static readonly List<WeakReference<CC_Grayscale>> TrackedCcGrayscale = new();
    private static readonly List<WeakReference<DistortCameraFX>> TrackedDistortFx = new();

    // Opaque sort mode state (weak ref to camera + saved original mode)
    private static WeakReference<Camera>? _sortCameraRef;
    private static OpaqueSortMode _savedOpaqueSortMode;
    private static bool _hasSavedOpaqueSortMode;

    // Non-local muzzle shadow state (CWT value is pure LightShadows[] enum array, Boehm-safe)
    private static ConditionalWeakTable<MuzzleLight, LightShadows[]> _savedMuzzleShadows = new();
    private static readonly List<WeakReference<MuzzleLight>> TrackedMuzzleLights = new();
    private static readonly HashSet<int> TrackedMuzzleLightIds = new();

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _log = log;

        bool isHeadless = RuntimeGate.IsHeadless;
        if (!isHeadless)
        {
            Camera.onPreCull += OnCameraPreCull;
            _preCullSubscribed = true;
        }

        InstallAmbientAndLeakPatches(harmony, includeVisualGuards: !isHeadless);
        InstallIndoorTriggerPatches(harmony);
        if (!isHeadless)
        {
            InstallMenuVideoPatches(harmony);
            InstallIdleGpuPatches(harmony);
            InstallMuzzleShadowPatches(harmony);
        }

        if (Settings.DetailedPatchLogging.Value)
        {
            log.LogInfo(isHeadless
                ? "[RaidFixes] Initialized raid leak hooks only (headless mode)."
                : "[RaidFixes] Initialized rendering, GPU-trim, and raid leak hooks.");
        }
    }

    public static void OnRaidStart()
    {
        _raidStartFrame = Time.frameCount;
        _lastIdleCheckFrame = _raidStartFrame;

        CameraLastCullFrame.Clear();
        InactiveAmbientCamIds.Clear();
        RecoveryAttemptedEnvManagerIds.Clear();
        DeadPlayerIds.Clear();
        ClearEffectDiscoveryCache();
        _pendingMenuVideoPauseRetries = 0;

        if (RuntimeGate.GateFixBrokenIndoorTriggers)
            PruneActiveEnvironmentTriggerTree();

        if (RuntimeGate.IsHeadless)
            return;

        if (!RuntimeGate.InHideout && IsMenuVideoPauseEnabled())
            PauseMenuVideos();

        ApplyOpaqueSortMode();
    }

    public static void OnRaidEnd()
    {
        if (!RuntimeGate.IsHeadless)
        {
            ResumeMenuVideos();
            RestoreOpaqueSortMode();
            RestoreDisabledScreenEffects();
            ClearEffectDiscoveryCache();
            RestoreAllMuzzleShadows();
        }

        CameraLastCullFrame.Clear();
        InactiveAmbientCamIds.Clear();
        RecoveryAttemptedEnvManagerIds.Clear();
        DeferredReplacementEnvManagers.Clear();
        DeferredReplacementEnvManagerIds.Clear();
        DeadPlayerIds.Clear();
        _pendingMenuVideoPauseRetries = 0;
    }

    public static void Tick()
    {
        if (RuntimeGate.IsHeadless || !RuntimeGate.InRaid || RuntimeGate.InHideout)
            return;

        if (_pendingMenuVideoPauseRetries > 0)
        {
            if (!IsMenuVideoPauseEnabled())
            {
                _pendingMenuVideoPauseRetries = 0;
            }
            else
            {
                int frame = Time.frameCount;
                if (frame - _lastMenuVideoRetryFrame >= IdleCheckFrameInterval)
                {
                    _lastMenuVideoRetryFrame = frame;
                    _pendingMenuVideoPauseRetries--;
                    PauseMenuVideos();
                }
            }
        }

        if (RuntimeGate.IsRaidFeatureOn(
            Settings.EnableRenderingAndRaidFixes,
            Settings.SortOpaqueByMaterial,
            Settings.SortOpaqueByMaterial.Value == OpaqueSortTarget.CPU))
        {
            EnsureOpaqueSortApplied();
        }
        else if (_hasSavedOpaqueSortMode)
        {
            RestoreOpaqueSortMode();
        }

        if (RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.TrimIdleGpuPasses))
        {
            PollDisabledScreenEffects();

            int frame = Time.frameCount;
            if (frame - _lastIdleCheckFrame >= IdleCheckFrameInterval)
            {
                _lastIdleCheckFrame = frame;
                UpdateIdleScreenEffects();
            }
        }
        else if (DisabledScreenEffects.Count > 0)
        {
            RestoreDisabledScreenEffects();
        }
    }

    public static void Apply()
    {
        if (RuntimeGate.IsHeadless)
            return;

        if (RuntimeGate.InRaid && !RuntimeGate.InHideout && IsMenuVideoPauseEnabled())
            PauseMenuVideos();
        else
            ResumeMenuVideos();

        ApplyOpaqueSortMode();

        if (!RuntimeGate.InRaid
            || !RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.TrimIdleGpuPasses))
        {
            RestoreDisabledScreenEffects();
        }

        if (!RuntimeGate.InRaid
            || !RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.DisableOtherMuzzleShadows))
        {
            RestoreAllMuzzleShadows();
        }
    }

    public static void Shutdown()
    {
        if (_preCullSubscribed)
        {
            Camera.onPreCull -= OnCameraPreCull;
            _preCullSubscribed = false;
        }

        ResumeMenuVideos();
        RestoreOpaqueSortMode();
        RestoreDisabledScreenEffects();
        RestoreAllMuzzleShadows();
        ClearEffectDiscoveryCache();

        CameraLastCullFrame.Clear();
        InactiveAmbientCamIds.Clear();
        RecoveryAttemptedEnvManagerIds.Clear();
        DeferredReplacementEnvManagers.Clear();
        DeferredReplacementEnvManagerIds.Clear();
        DeadPlayerIds.Clear();
        _pendingMenuVideoPauseRetries = 0;

        _log = null;
        _initialized = false;
    }

    // =========================================================================
    // 1. Menu Video Pause (intentionally exempt from DisableAllFixes A/B pause)
    // =========================================================================

    private static void InstallMenuVideoPatches(Harmony harmony)
    {
        try
        {
            PatchPostfix(
                harmony,
                AccessTools.Method(
                    typeof(VideoEnvironmentUIRoot),
                    nameof(VideoEnvironmentUIRoot.Init),
                    new[] { typeof(Camera), typeof(IReadOnlyCollection<EEventType>), typeof(bool), typeof(ESessionMode) }),
                nameof(VideoEnvironmentUIRootInitPostfix));
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.PauseHiddenMenuVideos, ex, nameof(InstallMenuVideoPatches));
        }
    }

    private static void VideoEnvironmentUIRootInitPostfix(VideoEnvironmentUIRoot __instance)
    {
        if (__instance == null || !RuntimeGate.InRaid || RuntimeGate.InHideout || !IsMenuVideoPauseEnabled())
            return;

        // If any VideoPlayer inside the newly initialized root is still asynchronously preparing
        // at Init() return time, schedule bounded Tick() retries so it pauses once prepared.
        try
        {
            PauseVideoRootPlayers(__instance);
            if (HasUnpausedActiveMenuVideo(__instance))
            {
                _pendingMenuVideoPauseRetries = 30;
                _lastMenuVideoRetryFrame = Time.frameCount;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.PauseHiddenMenuVideos, ex, nameof(VideoEnvironmentUIRootInitPostfix));
        }
    }

    private static bool IsMenuVideoPauseEnabled()
    {
        if (Settings.EnableRenderingAndRaidFixes == null || Settings.PauseHiddenMenuVideos == null)
            return false;
        if (!Settings.EnableRenderingAndRaidFixes.Value || !Settings.PauseHiddenMenuVideos.Value)
            return false;
        return !RuntimeGate.IsFailed(Settings.EnableRenderingAndRaidFixes)
            && !RuntimeGate.IsUnavailable(Settings.EnableRenderingAndRaidFixes)
            && !RuntimeGate.IsFailed(Settings.PauseHiddenMenuVideos)
            && !RuntimeGate.IsUnavailable(Settings.PauseHiddenMenuVideos);
    }

    private static void PauseMenuVideos()
    {
        try
        {
            bool inspectedEnvironmentUi = false;
            if (MonoBehaviourSingleton<EnvironmentUI>.Instantiated)
            {
                EnvironmentUI? envUi = MonoBehaviourSingleton<EnvironmentUI>.Instance;
                if (envUi != null)
                {
                    inspectedEnvironmentUi = true;

                    VideoPlayer[] envPlayers = envUi.GetComponentsInChildren<VideoPlayer>(includeInactive: false);
                    for (int i = 0; i < envPlayers.Length; i++)
                        TryPauseMenuVideo(envPlayers[i]);

                    // EnvironmentUI parents both _currentEnvironment and VideoEnvironmentUIRoot._videoHolderGameObject
                    // under its own transform; scanning its tiny subtree avoids a ~165 ms full-object-table scan.
                    VideoEnvironmentUIRoot[] envRoots = envUi.GetComponentsInChildren<VideoEnvironmentUIRoot>(includeInactive: true);
                    for (int i = 0; i < envRoots.Length; i++)
                        PauseVideoRootPlayers(envRoots[i]);

                    if (envUi._currentEnvironment is VideoEnvironmentUIRoot currentVideoRoot)
                        PauseVideoRootPlayers(currentVideoRoot);
                }
            }

            if (!inspectedEnvironmentUi)
            {
                VideoEnvironmentUIRoot[] activeRoots = UnityEngine.Object.FindObjectsByType<VideoEnvironmentUIRoot>(
                    FindObjectsInactive.Exclude,
                    FindObjectsSortMode.None);
                for (int i = 0; i < activeRoots.Length; i++)
                    PauseVideoRootPlayers(activeRoots[i]);
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.PauseHiddenMenuVideos, ex, nameof(PauseMenuVideos));
        }
    }

    private static void PauseVideoRootPlayers(VideoEnvironmentUIRoot? root)
    {
        if (root == null)
            return;

        if (root._videoPlayers != null)
        {
            for (int i = 0; i < root._videoPlayers.Length; i++)
                TryPauseMenuVideo(root._videoPlayers[i]);
        }

        if (root._videoHolderGameObject != null)
        {
            VideoPlayer[] holderPlayers = root._videoHolderGameObject.GetComponentsInChildren<VideoPlayer>(includeInactive: false);
            for (int i = 0; i < holderPlayers.Length; i++)
                TryPauseMenuVideo(holderPlayers[i]);
        }
    }

    private static bool HasUnpausedActiveMenuVideo(VideoEnvironmentUIRoot? root)
    {
        if (root == null)
            return false;

        if (root._videoPlayers != null)
        {
            for (int i = 0; i < root._videoPlayers.Length; i++)
            {
                VideoPlayer? vp = root._videoPlayers[i];
                if (vp != null && vp.isActiveAndEnabled && !PausedMenuVideoIds.Contains(vp.GetInstanceID()))
                    return true;
            }
        }

        if (root._videoHolderGameObject != null)
        {
            VideoPlayer[] holderPlayers = root._videoHolderGameObject.GetComponentsInChildren<VideoPlayer>(includeInactive: false);
            for (int i = 0; i < holderPlayers.Length; i++)
            {
                VideoPlayer? vp = holderPlayers[i];
                if (vp != null && vp.isActiveAndEnabled && !PausedMenuVideoIds.Contains(vp.GetInstanceID()))
                    return true;
            }
        }

        return false;
    }

    private static void TryPauseMenuVideo(VideoPlayer? vp)
    {
        if (vp == null || !vp.isActiveAndEnabled || !vp.isPlaying)
            return;

        // Never touch Hideout VideoAmbiance or any non-menu player.
        if (vp.GetComponentInParent<VideoAmbiance>() != null)
            return;

        int id = vp.GetInstanceID();
        if (!PausedMenuVideoIds.Add(id))
            return;

        vp.Pause();
        PausedMenuVideos.Add(new WeakReference<VideoPlayer>(vp));
    }

    private static void ResumeMenuVideos()
    {
        if (PausedMenuVideos.Count == 0 && PausedMenuVideoIds.Count == 0)
            return;

        try
        {
            for (int i = 0; i < PausedMenuVideos.Count; i++)
            {
                if (PausedMenuVideos[i].TryGetTarget(out VideoPlayer? vp)
                    && vp != null
                    && vp.isActiveAndEnabled
                    && !vp.isPlaying)
                {
                    vp.Play();
                }
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[RaidFixes] Error resuming menu videos: {ex.Message}");
        }
        finally
        {
            PausedMenuVideos.Clear();
            PausedMenuVideoIds.Clear();
        }
    }

    // =========================================================================
    // 2. Off-Camera AmbientLight Skip, Raid Leak, Sync Union, Dead-Bot & Hideout NRE Fixes
    // =========================================================================

    private static void InstallAmbientAndLeakPatches(Harmony harmony, bool includeVisualGuards)
    {
        try
        {
            if (includeVisualGuards)
            {
                PatchPrefix(
                    harmony,
                    AccessTools.Method(typeof(AmbientLight), nameof(AmbientLight.method_1), Type.EmptyTypes),
                    nameof(AmbientLightMethod1Prefix));

                PatchPrefix(
                    harmony,
                    AccessTools.Method(typeof(StaticDeferredDecalRenderer), nameof(StaticDeferredDecalRenderer.RegisterDecal), new[] { typeof(StaticDeferredDecal), typeof(bool) }),
                    nameof(StaticDeferredDecalNullGuardPrefix));

                PatchPrefix(
                    harmony,
                    AccessTools.Method(typeof(StaticDeferredDecalRenderer), nameof(StaticDeferredDecalRenderer.UnregisterDecal), new[] { typeof(StaticDeferredDecal), typeof(bool) }),
                    nameof(StaticDeferredDecalNullGuardPrefix));

                PatchPrefix(
                    harmony,
                    AccessTools.Method(typeof(CameraManager), nameof(CameraManager.method_10), Type.EmptyTypes),
                    nameof(CameraManagerMethod10Prefix));
            }

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(BotCreatorClient), nameof(BotCreatorClient.SwitchBotVisual), new[] { typeof(BotOwner), typeof(bool) }),
                nameof(SwitchBotVisualPostfix));

            PatchFinalizer(
                harmony,
                AccessTools.Method(
                    typeof(BotCreatorClient),
                    nameof(BotCreatorClient.method_3),
                    new[] { typeof(BotZone), typeof(BotOwner), typeof(Action<BotOwner>), typeof(Func<BotOwner, BotZone, BotsGroup>) }),
                nameof(BotCreatorMethod3Finalizer));

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(SpawnDelaysService), nameof(SpawnDelaysService.Dispose), Type.EmptyTypes),
                nameof(SpawnDelaysDisposePostfix));

            // Clear _offlineSyncPacket on pool return (airdrop physics release lives in PhysicsGateOpt).
            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(ServerAirDrop), nameof(ServerAirDrop.ReturnToPool), Type.EmptyTypes),
                nameof(ServerAirDropReturnToPoolPostfix));

            // Guard ClientAirDrop.ReturnToPool() against duplicate calls (e.g. SPT.Custom FixAirdropCrashPatch
            // calling both obj.Logic.ReturnToPool() and obj.ReturnToPool() back-to-back) and inactive _airdropFlare
            // ParticleSystem NREs so post-raid teardown completes cleanly.
            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(ClientAirDrop), nameof(ClientAirDrop.ReturnToPool), Type.EmptyTypes),
                nameof(ClientAirDropReturnToPoolPrefix),
                Priority.First);

            // Clear explicit-layout SynchronizableObjectPacket union scratch structs immediately after each
            // offline sync pass and sanitize static/active sync objects before Dispose clears their lists.
            PatchFinalizer(
                harmony,
                AccessTools.Method(typeof(ServerAirDrop), nameof(ServerAirDrop.UpdateOfflineClientLogic), new[] { typeof(ClientAirDrop) }),
                nameof(ServerAirDropUpdateOfflineFinalizer),
                Priority.Last);

            PatchFinalizer(
                harmony,
                AccessTools.Method(typeof(ServerPlane), nameof(ServerPlane.UpdateOfflineClientLogic), new[] { typeof(ClientAirPlane) }),
                nameof(ServerPlaneUpdateOfflineFinalizer),
                Priority.Last);

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(SynchronizableObjectLogicProcessor), nameof(SynchronizableObjectLogicProcessor.Dispose), Type.EmptyTypes),
                nameof(SynchronizableObjectLogicProcessorDisposePrefix),
                Priority.First);

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(GameWorld), nameof(GameWorld.Dispose), Type.EmptyTypes),
                nameof(GameWorldDisposeSyncObjectsPrefix),
                Priority.First);

            // Prevent delayed post-death hands transitions (e.g. MedsController.DropWithDelay 600 ms race)
            // from tearing dropped weapons off corpses, spawning floating weapons, or throwing post-Dispose bot NREs.
            // Player.OnDead prefix records truly dead players so FIKA Revive downed players (IsAlive == false
            // without OnDead) still transition to EmptyHandsController cleanly and revive without soft-locking.
            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(Player), nameof(Player.OnDead), new[] { typeof(EDamageType) }),
                nameof(PlayerOnDeadPrefix),
                Priority.First);

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(Player), nameof(Player.DropCurrentController), new[] { typeof(Action), typeof(bool), typeof(Item) }),
                nameof(PlayerDropCurrentControllerPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(Player.MedsController.MedsInHandsOperation), nameof(Player.MedsController.MedsInHandsOperation.HideWeapon), new[] { typeof(Action) }),
                nameof(MedsInHandsOperationHideWeaponPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(Player), nameof(Player.SetSlotItem), new[] { typeof(EquipmentSlot), typeof(Callback<IHandsController>) }),
                nameof(PlayerSetSlotItemPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(BotWeaponManager), nameof(BotWeaponManager.UpdateHandsController), new[] { typeof(IHandsController), typeof(bool).MakeByRefType() }),
                nameof(BotWeaponManagerUpdateHandsControllerPrefix));
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(InstallAmbientAndLeakPatches));
        }
    }

    private static void OnCameraPreCull(Camera cam)
    {
        if (!RuntimeGate.InRaid || cam == null)
            return;

        CameraLastCullFrame[cam.GetInstanceID()] = Time.frameCount;
    }

    private static bool AmbientLightMethod1Prefix(AmbientLight __instance)
    {
        if (!RuntimeGate.InRaid
            || !RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            return true;
        }

        try
        {
            Dictionary<Camera, AmbientLight.CamSettings>? cameras = __instance._cameras;
            if (cameras == null || cameras.Count == 0)
                return false;

            int frame = Time.frameCount;
            bool warmup = frame - _raidStartFrame <= 2;
            bool hasDestroyed = false;

            foreach (KeyValuePair<Camera, AmbientLight.CamSettings> pair in cameras)
            {
                Camera cam = pair.Key;
                AmbientLight.CamSettings camSettings = pair.Value;
                if (!cam)
                {
                    hasDestroyed = true;
                    camSettings?.Dispose();
                    continue;
                }

                int camId = cam.GetInstanceID();
                if (!cam.isActiveAndEnabled)
                {
                    InactiveAmbientCamIds.Add(camId);
                    continue;
                }

                // Allow immediate refresh on the first frame a camera (e.g. optic) re-enables.
                bool justActivated = InactiveAmbientCamIds.Remove(camId);
                if (!warmup && !justActivated)
                {
                    if (!CameraLastCullFrame.TryGetValue(camId, out int lastFrame) || frame - lastFrame > 2)
                        continue;
                }

                __instance.InitAmbientBuffer(camSettings, cam);
                __instance.DrawStencil(camSettings, cam);
            }

            if (hasDestroyed)
            {
                Dictionary<Camera, AmbientLight.CamSettings> swap = __instance._swap;
                swap.Clear();
                foreach (KeyValuePair<Camera, AmbientLight.CamSettings> pair in cameras)
                {
                    if ((bool)pair.Key)
                        swap.Add(pair.Key, pair.Value);
                }

                __instance._cameras = swap;
                __instance._swap = cameras;
                __instance._swap.Clear();
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(AmbientLightMethod1Prefix));
            return true;
        }
    }

    private static void SwitchBotVisualPostfix(BotCreatorClient __instance, BotOwner owner, bool @switch)
    {
        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
            return;

        try
        {
            if (@switch && owner != null && owner.GetPlayer != null)
                __instance._botRenders?.Remove(owner.GetPlayer);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(SwitchBotVisualPostfix));
        }
    }

    private static Exception? BotCreatorMethod3Finalizer(BotCreatorClient __instance, BotOwner bot, Exception? __exception)
    {
        if (__exception != null
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            try
            {
                if (__instance != null && bot != null && bot.GetPlayer != null)
                    __instance._botRenders?.Remove(bot.GetPlayer);
            }
            catch (Exception ex)
            {
                RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(BotCreatorMethod3Finalizer));
            }
        }

        return __exception;
    }

    private static void SpawnDelaysDisposePostfix(SpawnDelaysService __instance)
    {
        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
            return;

        try
        {
            if (Singleton<GlobalEventDispatcher>.Instantiated)
            {
                GlobalEventDispatcher? dispatcher = Singleton<GlobalEventDispatcher>.Instance;
                if (dispatcher != null)
                    dispatcher.OnStopBotSpawn -= __instance.ClearDelays;
            }

            __instance.DelaysModels?.Clear();
            __instance._possibleSpawn?.Clear();
            __instance._toRemove?.Clear();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(SpawnDelaysDisposePostfix));
        }
    }

    private static void ServerAirDropReturnToPoolPostfix(ServerAirDrop __instance)
    {
        try
        {
            if (__instance != null
                && RuntimeGate.IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
            {
                __instance._offlineSyncPacket = default;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(ServerAirDropReturnToPoolPostfix));
        }
    }

    /// <summary>
    /// Guards <c>ClientAirDrop.ReturnToPool()</c> against two post-raid crashes:
    /// (1) <c>SPT.Custom.Patches.FixAirdropCrashPatch</c> invokes both <c>obj.Logic.ReturnToPool()</c> and
    /// <c>obj.ReturnToPool()</c> back-to-back, so the second call finds <c>_airdropFlare</c> already inactive and
    /// throws <c>NullReferenceException</c> inside <c>GetComponentInChildren&lt;ParticleSystem&gt;().Stop()</c>,
    /// aborting <c>SynchronizableObjectLogicProcessor.Dispose()</c>;
    /// (2) crates taken from pool whose smoke flare never activated (or headless/stripped prefabs) also hit NRE on
    /// <c>_airdropFlare</c>, <c>_airdropDust</c>, <c>_parachute</c>, or renderer arrays.
    /// </summary>
    private static bool ClientAirDropReturnToPoolPrefix(ClientAirDrop __instance, bool __runOriginal)
    {
        if (!__runOriginal
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            return true;
        }

        try
        {
            if (__instance == null)
                return false;

            AirdropSynchronizableObject? syncObj = __instance._syncObject;
            if (syncObj == null || (!syncObj.IsActive && !syncObj.IsInited && !syncObj.IsStatic))
            {
                try { __instance.ReleaseSoundSource(); } catch { }
                if (__instance.offlineMode && __instance.OfflineServerLogic != null)
                    __instance.OfflineServerLogic._offlineSyncPacket = default;
                return false;
            }

            bool needsSafeTeardown =
                (__instance.offlineMode && __instance.OfflineServerLogic == null)
                || __instance._airdropDust == null
                || __instance._airdropFlare == null
                || !__instance._airdropFlare.activeInHierarchy
                || __instance._airdropFlare.GetComponentInChildren<ParticleSystem>() == null
                || __instance._parachute == null
                || __instance._parachute.GetComponent<Animator>() == null
                || HasDestroyedRenderer(__instance._airdropMeshRenderers)
                || HasDestroyedRenderer(__instance._airdropSkinnedMeshRenderers);

            if (!needsSafeTeardown)
                return true;

            if (__instance.offlineMode && __instance.OfflineServerLogic != null)
            {
                __instance.OfflineServerLogic.ReturnToPool();
                __instance.OfflineServerLogic._offlineSyncPacket = default;
            }

            __instance.ReleaseSoundSource();

            syncObj.IsActive = false;
            syncObj.IsInited = false;
            syncObj.IsStatic = false;

            if (__instance._airdropDust != null)
                __instance._airdropDust.SetActive(false);

            if (__instance._airdropFlare != null)
            {
                ParticleSystem? ps = __instance._airdropFlare.GetComponentInChildren<ParticleSystem>(includeInactive: true);
                if (ps != null)
                    ps.Stop();
                __instance._airdropFlare.SetActive(false);
            }

            if (__instance._parachute != null)
            {
                Animator? anim = __instance._parachute.GetComponent<Animator>();
                if (anim != null)
                    anim.SetBool("collision", false);
            }

            Renderer[]? meshRenderers = __instance._airdropMeshRenderers;
            if (meshRenderers != null)
            {
                for (int i = 0; i < meshRenderers.Length; i++)
                {
                    if (meshRenderers[i] != null)
                        meshRenderers[i].enabled = false;
                }
            }

            SkinnedMeshRenderer[]? skinnedRenderers = __instance._airdropSkinnedMeshRenderers;
            if (skinnedRenderers != null)
            {
                for (int i = 0; i < skinnedRenderers.Length; i++)
                {
                    if (skinnedRenderers[i] != null)
                        skinnedRenderers[i].enabled = false;
                }
            }

            if (syncObj.gameObject != null)
                syncObj.gameObject.SetActive(false);

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(ClientAirDropReturnToPoolPrefix));
            return true;
        }
    }

    private static bool HasDestroyedRenderer<T>(T[]? renderers) where T : UnityEngine.Object
    {
        if (renderers == null)
            return true;

        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] == null)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Zeroes <c>ServerAirDrop._offlineSyncPacket</c> immediately after <c>UpdateOfflineClientLogic</c> hands the
    /// scratch struct by ref to <c>ClientAirDrop.UpdateSyncObjectData</c>, so the explicit-layout union never leaves
    /// an integer (<c>EAirdropType</c>) aliased over <c>TripwireDataPacket.GrenadeTemplateId</c> (<c>string</c>)
    /// on the Mono heap where <c>mono_unity_liveness_calculation_from_statics</c> can dereference it.
    /// </summary>
    private static Exception? ServerAirDropUpdateOfflineFinalizer(ServerAirDrop __instance, Exception? __exception)
    {
        if (__instance != null
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            __instance._offlineSyncPacket = default;
        }

        return __exception;
    }

    /// <summary>
    /// Symmetric explicit-layout union sanitization for <c>ServerPlane._offlineSyncPacket</c>, clearing the
    /// scratch struct immediately after <c>UpdateOfflineClientLogic</c> hands it by ref to <c>ClientAirPlane</c>.
    /// </summary>
    private static Exception? ServerPlaneUpdateOfflineFinalizer(ServerPlane __instance, Exception? __exception)
    {
        if (__instance != null
            && RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            __instance._offlineSyncPacket = default;
        }

        return __exception;
    }

    /// <summary>
    /// Runs before <c>SynchronizableObjectLogicProcessor.Dispose()</c> clears <c>_activeSynchronizableObjects</c>
    /// and <c>_staticSynchronizableObjects</c> (including when invoked by SPT's <c>FixAirdropCrashPatch</c>),
    /// sanitizing static crates and planes that SPT's active-only loop misses.
    /// </summary>
    private static void SynchronizableObjectLogicProcessorDisposePrefix(SynchronizableObjectLogicProcessor __instance)
    {
        if (__instance == null
            || RuntimeGate.InHideout
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            return;
        }

        try
        {
            SanitizeSynchronizableProcessor(__instance);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(SynchronizableObjectLogicProcessorDisposePrefix));
        }
    }

    /// <summary>
    /// Vanilla <c>GameWorld.Dispose()</c> never calls <c>SynchronizableObjectLogicProcessor.Dispose()</c>.
    /// Disposing both processor references here (while keeping the processor object non-null so
    /// <c>FikaClientGameWorld.Dispose()</c> sees an empty sequence instead of NRE) returns static/active sync
    /// objects before <c>UnloadTemporaryPools</c> and prevents stale static <c>GameWorld</c> retainers from
    /// rooting leftover raid synchronizable objects across <c>UnloadUnusedAssets</c>.
    /// </summary>
    private static void GameWorldDisposeSyncObjectsPrefix(GameWorld __instance)
    {
        if (__instance == null
            || __instance is HideoutGameWorld
            || __instance is NarrateGameWorld
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            return;
        }

        try
        {
            SynchronizableObjectLogicProcessor? primary = __instance.SynchronizableObjectLogicProcessor;
            SynchronizableObjectLogicProcessor? client = (__instance as ClientGameWorld)?.ClientSynchronizableObjectLogicProcessor;

            DisposeSynchronizableProcessor(primary);
            if (client != null && !ReferenceEquals(client, primary))
                DisposeSynchronizableProcessor(client);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(GameWorldDisposeSyncObjectsPrefix));
        }
    }

    private static void DisposeSynchronizableProcessor(SynchronizableObjectLogicProcessor? processor)
    {
        if (processor == null)
            return;

        if (processor is ClientSynchronizableObjectLogicProcessor clientProc && clientProc.ServerAirdropManager != null)
        {
            try
            {
                clientProc.ServerAirdropManager.Dispose();
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"[RaidFixes] ServerAirdropManager.Dispose error during teardown: {ex.Message}");
            }
            clientProc.ServerAirdropManager = null;
        }

        // SynchronizableObjectLogicProcessorDisposePrefix runs SanitizeSynchronizableProcessor once
        // right before Dispose() clears _activeSynchronizableObjects and _staticSynchronizableObjects.
        try
        {
            processor.Dispose();
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[RaidFixes] SynchronizableObjectLogicProcessor.Dispose error during teardown: {ex.Message}");
        }
    }

    private static void SanitizeSynchronizableProcessor(SynchronizableObjectLogicProcessor processor)
    {
        SanitizeSynchronizableList(processor, processor._activeSynchronizableObjects);
        SanitizeSynchronizableList(processor, processor._staticSynchronizableObjects);
    }

    private static void SanitizeSynchronizableList(
        SynchronizableObjectLogicProcessor processor,
        List<SynchronizableObject>? list)
    {
        if (list == null || list.Count == 0)
            return;

        for (int i = list.Count - 1; i >= 0; i--)
        {
            SynchronizableObject? syncObj = list[i];
            if (ReferenceEquals(syncObj, null))
                continue;

            // Pure-managed cleanup runs even if the native Unity GameObject was already destroyed (fake-null),
            // so managed wrappers rooted in third-party static caches cannot expose dirty union structs.
            try
            {
                syncObj.OnUpdateRequired -= processor.UpdateRequiredHandler;
            }
            catch
            {
            }

            ISynchronizableLogic? logic = syncObj.Logic;
            if (logic is ClientAirDrop clientAirDrop && clientAirDrop.OfflineServerLogic != null)
            {
                clientAirDrop.OfflineServerLogic._offlineSyncPacket = default;
            }
            else if (logic is ClientAirPlane clientAirPlane && clientAirPlane.OfflineServerLogic != null)
            {
                clientAirPlane.OfflineServerLogic._offlineSyncPacket = default;
            }

            if (syncObj != null && logic != null && (syncObj.IsActive || syncObj.IsInited || syncObj.IsStatic))
            {
                try
                {
                    syncObj.ReturnToPool();
                }
                catch (Exception ex)
                {
                    _log?.LogWarning($"[RaidFixes] SynchronizableObject.ReturnToPool error during teardown: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Records every player entering true death (<c>Player.OnDead</c>, prior to <c>FastForwardCurrentOperations</c>
    /// and <c>CreateCorpse</c>). FIKA Revive's <c>ToggleDowned(true)</c> sets <c>IsAlive = false</c> without calling
    /// <c>OnDead</c>, so tracking true deaths prevents soft-locking downed/revived FIKA players' hands.
    /// </summary>
    private static void PlayerOnDeadPrefix(Player __instance)
    {
        if (__instance != null)
            DeadPlayerIds.Add(__instance.GetInstanceID());
    }

    private static bool IsPlayerTrulyDead(Player? player)
    {
        if (player == null)
            return false;

        if (DeadPlayerIds.Contains(player.GetInstanceID()))
            return true;

        // Fallback for corpses already dead before a mid-raid toggle or reconnect.
        // Under FIKA, require Corpse != null so Revive downed players (IsAlive == false, Corpse == null) are never blocked.
        return player.HealthController != null
            && !player.HealthController.IsAlive
            && (!RuntimeGate.IsFikaInstalled || player.Corpse != null);
    }

    /// <summary>
    /// Guards <c>Player.DropCurrentController</c> (and wraps its completion callback) against truly dead players so
    /// delayed hands-swap completions (such as <c>MedsController.DropWithDelay</c>'s 600 ms timer) cannot destroy
    /// a corpse's dropped item controller or spawn a floating unparented weapon after <c>Player.OnDead</c>.
    /// Does not intercept <c>Player.OnDead</c>, <c>Player.ReleaseHand</c> (corpse looting), <c>Player.Dispose</c>,
    /// or FIKA Revive downed transitions.
    /// </summary>
    private static bool PlayerDropCurrentControllerPrefix(Player __instance, ref Action? callback, bool __runOriginal)
    {
        if (!__runOriginal
            || !RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            return true;
        }

        try
        {
            if (__instance == null)
                return true;

            if (IsPlayerTrulyDead(__instance))
                return false;

            if (callback != null)
            {
                Action original = callback;
                Player player = __instance;
                callback = () =>
                {
                    if (player == null || IsPlayerTrulyDead(player))
                        return;

                    original();
                };
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(PlayerDropCurrentControllerPrefix));
        }

        return true;
    }

    /// <summary>
    /// Belt-and-suspenders guard on <c>MedsInHandsOperation.HideWeapon</c> if <c>DropWithDelay</c> was already
    /// in flight before the feature toggled on or invoked directly without going through <c>DropCurrentController</c>.
    /// </summary>
    private static bool MedsInHandsOperationHideWeaponPrefix(
        Player.MedsController.MedsInHandsOperation __instance,
        bool __runOriginal)
    {
        if (!__runOriginal
            || !RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            return true;
        }

        try
        {
            Player.MedsController? controller = __instance?._controller;
            Player? player = controller?._player;
            if (player == null || IsPlayerTrulyDead(player))
            {
                if (player != null && player.HealthController != null)
                    player.HealthController.EffectRemovedEvent -= __instance!.OnEffectRemoved;

                if (__instance != null)
                {
                    __instance._onHiddenCallback = null;
                    __instance._onUsedCallback = null;
                }

                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(MedsInHandsOperationHideWeaponPrefix));
        }

        return true;
    }

    /// <summary>
    /// Aborts post-death <c>Player.SetSlotItem</c> calls (e.g. <c>BotFirstAid</c> or healing mods invoking
    /// <c>TakePrevWeapon</c> after the bot died), matching vanilla's silent no-op when a slot is empty.
    /// </summary>
    private static bool PlayerSetSlotItemPrefix(Player __instance, bool __runOriginal)
    {
        if (!__runOriginal
            || !RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            return true;
        }

        try
        {
            if (IsPlayerTrulyDead(__instance))
                return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(PlayerSetSlotItemPrefix));
        }

        return true;
    }

    /// <summary>
    /// Mirrors <c>BotWeaponManager.UpdateFirearmsController</c>'s <c>_disposed</c> guard in
    /// <c>BotWeaponManager.UpdateHandsController</c>, preventing <c>NullReferenceException</c> on <c>Melee</c>
    /// or <c>info</c> when an in-flight <c>FirearmController.SpawnOperation</c> finishes after <c>BotOwner.OnDied</c>.
    /// </summary>
    private static bool BotWeaponManagerUpdateHandsControllerPrefix(
        BotWeaponManager __instance,
        ref bool allFine,
        bool __runOriginal)
    {
        if (!__runOriginal
            || !RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            return true;
        }

        try
        {
            if (__instance == null
                || __instance._disposed
                || __instance._owner == null
                || __instance._owner.WeaponManager == null
                || __instance._owner.WeaponManager.Melee == null
                || __instance.info == null)
            {
                allFine = false;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(BotWeaponManagerUpdateHandsControllerPrefix));
        }

        return true;
    }

    /// <summary>
    /// Guards <c>StaticDeferredDecalRenderer.RegisterDecal</c> / <c>UnregisterDecal</c> against decals with a
    /// null <c>DecalMaterial</c> (matching <c>AddEarlyDecals</c>'s own check), preventing Hideout customization
    /// prefabs with missing decal materials from throwing NRE in <c>ComputeHash</c> on <c>OnDisable</c>.
    /// </summary>
    private static bool StaticDeferredDecalNullGuardPrefix(StaticDeferredDecal? decal, bool __runOriginal)
    {
        if (!__runOriginal
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            return true;
        }

        try
        {
            return decal != null && decal.DecalMaterial != null;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(StaticDeferredDecalNullGuardPrefix));
            return true;
        }
    }

    /// <summary>
    /// Guards <c>CameraManager.method_10()</c> when <c>OpticSight.OnEnable</c> fires on a standalone pooled scope
    /// prefab without a <c>WeaponPrefab</c> or <c>ScopePrefabCache</c> parent (e.g. Hideout AssetPool warmup).
    /// Mounted scopes always have both parents and a <c>LensRenderer</c> and take the untouched vanilla path.
    /// </summary>
    private static bool CameraManagerMethod10Prefix(CameraManager __instance, bool __runOriginal)
    {
        if (!__runOriginal
            || !RuntimeGate.IsGlobalFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
        {
            return true;
        }

        try
        {
            if (__instance == null || __instance.OpticCameraManager == null)
                return true;

            OpticSight? sight = __instance.OpticCameraManager.CurrentOpticSight;
            if (sight == null)
                return true;

            if (sight.LensRenderer != null
                && sight.gameObject.GetComponentInParent<WeaponPrefab>() != null
                && sight.gameObject.GetComponentInParent<ScopePrefabCache>() != null)
            {
                // Vanilla method_10() guards handsRenderers != null on its count pass (L753) but forgets
                // the null check on its copy loop (L782), which NREs in Hideout (Weapon Rack / Preset) and
                // FIKA Spectator/FreeCam after SetPlayer(null). Also guard sightRenderers if method_11()
                // returns early with an empty LOD0.
                __instance.handsRenderers ??= Array.Empty<Renderer>();
                __instance.sightRenderers ??= Array.Empty<Renderer>();
                return true;
            }

            __instance.ReflexController?.RefreshReflexCmdBuffers();
            if (__instance.nonLensRenderer != null)
                Array.Clear(__instance.nonLensRenderer, 0, __instance.nonLensRenderer.Length);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(CameraManagerMethod10Prefix));
            return true;
        }
    }

    // =========================================================================
    // 2b. Broken Indoor Trigger Crash Guards & Opt-In Replacement Recovery
    // =========================================================================

    private static void InstallIndoorTriggerPatches(Harmony harmony)
    {
        try
        {
            MethodInfo? baseTryFindTrigger = AccessTools.Method(
                typeof(EnvironmentManagerBase), nameof(EnvironmentManagerBase.TryFindTriggerByPos), new[] { typeof(Vector3) });
            PatchPrefix(harmony, baseTryFindTrigger, nameof(EnvironmentManagerTryFindTriggerPrefix), Priority.First);
            PatchFinalizer(harmony, baseTryFindTrigger, nameof(EnvironmentManagerTryFindTriggerFinalizer));

            MethodInfo? baseTryFindEnvId = AccessTools.Method(
                typeof(EnvironmentManagerBase), nameof(EnvironmentManagerBase.TryFindEnvironmentIdByPos), new[] { typeof(Vector3) });
            PatchPrefix(harmony, baseTryFindEnvId, nameof(EnvironmentManagerTryFindEnvIdPrefix), Priority.First);
            PatchFinalizer(harmony, baseTryFindEnvId, nameof(EnvironmentManagerTryFindEnvIdFinalizer));

            // EnvironmentManager.TryFindTriggerByPos(Vector3) hides EnvironmentManagerBase.TryFindTriggerByPos via `new`.
            MethodInfo? derivedTryFindTrigger = AccessTools.DeclaredMethod(
                typeof(EnvironmentManager), nameof(EnvironmentManager.TryFindTriggerByPos), new[] { typeof(Vector3) });
            if (derivedTryFindTrigger != null)
            {
                PatchPrefix(harmony, derivedTryFindTrigger, nameof(EnvironmentManagerDerivedTryFindTriggerPrefix), Priority.First);
                PatchFinalizer(harmony, derivedTryFindTrigger, nameof(EnvironmentManagerTryFindTriggerFinalizer));
            }

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(EnvironmentManager), nameof(EnvironmentManager.Init), Type.EmptyTypes),
                nameof(EnvironmentManagerInitPostfix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(EnvironmentManager), nameof(EnvironmentManager.OnDestroy), Type.EmptyTypes),
                nameof(EnvironmentManagerOnDestroyPrefix),
                Priority.First);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixBrokenIndoorTriggers, ex, nameof(InstallIndoorTriggerPatches));
        }

        try
        {
            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(EnvironmentManager), nameof(EnvironmentManager.Init), Type.EmptyTypes),
                nameof(EnvironmentManagerInitPrefix),
                Priority.First);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.RecoverReplacementIndoorTriggers, ex, nameof(InstallIndoorTriggerPatches));
        }
    }

    /// <summary>
    /// Guards <c>EnvironmentManagerBase.TryFindTriggerByPos(Vector3)</c> when <c>_haveRoot</c> is latched true
    /// while <c>_rootTriggerGroup</c> was destroyed by a map-rework mod (Unity fake-null). Optionally invokes
    /// one-shot replacement trigger recovery when <c>RecoverReplacementIndoorTriggers</c> is enabled.
    /// </summary>
    private static bool EnvironmentManagerTryFindTriggerPrefix(
        EnvironmentManagerBase __instance,
        ref IndoorTrigger? __result,
        bool __runOriginal)
    {
        if (!__runOriginal || !RuntimeGate.GateFixBrokenIndoorTriggers)
            return true;

        try
        {
            if (__instance == null)
            {
                __result = null;
                return false;
            }

            if (!__instance._haveRoot || __instance._rootTriggerGroup == null)
            {
                if (__instance._haveRoot
                    && RuntimeGate.GateRecoverReplacementIndoorTriggers
                    && TryRecoverRootTriggerGroup(__instance))
                {
                    return true;
                }

                __result = null;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixBrokenIndoorTriggers, ex, nameof(EnvironmentManagerTryFindTriggerPrefix));
        }

        return true;
    }

    /// <summary>
    /// Guards <c>EnvironmentManager.TryFindTriggerByPos(Vector3)</c> (<c>new</c> hiding overload) for opt-in
    /// replacement recovery when <c>_rootTriggerGroup</c> was destroyed.
    /// </summary>
    private static bool EnvironmentManagerDerivedTryFindTriggerPrefix(
        EnvironmentManager __instance,
        ref IndoorTrigger? __result,
        bool __runOriginal)
    {
        if (!__runOriginal || !RuntimeGate.GateFixBrokenIndoorTriggers)
            return true;

        try
        {
            if (__instance == null)
            {
                __result = null;
                return false;
            }

            if (__instance._rootTriggerGroup == null)
            {
                if (__instance._haveRoot
                    && RuntimeGate.GateRecoverReplacementIndoorTriggers
                    && TryRecoverRootTriggerGroup(__instance))
                {
                    return true;
                }

                __result = null;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixBrokenIndoorTriggers, ex, nameof(EnvironmentManagerDerivedTryFindTriggerPrefix));
        }

        return true;
    }

    /// <summary>
    /// Guards <c>EnvironmentManagerBase.TryFindEnvironmentIdByPos(Vector3)</c> against a destroyed
    /// <c>_rootTriggerGroup</c> (Unity fake-null), returning 0 (outdoor) or recovering a replacement root once.
    /// </summary>
    private static bool EnvironmentManagerTryFindEnvIdPrefix(
        EnvironmentManagerBase __instance,
        ref int __result,
        bool __runOriginal)
    {
        if (!__runOriginal || !RuntimeGate.GateFixBrokenIndoorTriggers)
            return true;

        try
        {
            if (__instance == null)
            {
                __result = 0;
                return false;
            }

            if (!__instance._haveRoot || __instance._rootTriggerGroup == null)
            {
                if (__instance._haveRoot
                    && RuntimeGate.GateRecoverReplacementIndoorTriggers
                    && TryRecoverRootTriggerGroup(__instance))
                {
                    return true;
                }

                __result = 0;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixBrokenIndoorTriggers, ex, nameof(EnvironmentManagerTryFindEnvIdPrefix));
        }

        return true;
    }

    /// <summary>
    /// Root-level recovery finalizer for <c>TryFindTriggerByPos</c> (both base and derived overloads).
    /// Zero per-node overhead on healthy maps; if a map-rework mod destroys a child <c>TriggerGroup</c> or
    /// <c>IndoorTrigger</c> mid-raid, prunes all dead nodes out of <c>_rootTriggerGroup</c> once and retries cleanly.
    /// </summary>
    private static Exception? EnvironmentManagerTryFindTriggerFinalizer(
        EnvironmentManagerBase __instance,
        Vector3 pos,
        ref IndoorTrigger? __result,
        Exception? __exception)
    {
        if (__exception == null || !RuntimeGate.GateFixBrokenIndoorTriggers)
            return __exception;

        if (__exception is not NullReferenceException && __exception is not MissingReferenceException)
            return __exception;

        try
        {
            if (__instance == null)
            {
                __result = null;
                return null;
            }

            TriggerGroup? root = __instance._rootTriggerGroup;
            if (root == null
                && __instance._haveRoot
                && RuntimeGate.GateRecoverReplacementIndoorTriggers
                && TryRecoverRootTriggerGroup(__instance))
            {
                root = __instance._rootTriggerGroup;
            }

            if (root == null)
            {
                __result = null;
                return null;
            }

            PruneDestroyedTriggerChildren(root);
            try
            {
                __result = root.Check(pos);
                return null;
            }
            catch (Exception retryEx) when (retryEx is NullReferenceException || retryEx is MissingReferenceException)
            {
                __result = null;
                return null;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixBrokenIndoorTriggers, ex, nameof(EnvironmentManagerTryFindTriggerFinalizer));
            return __exception;
        }
    }

    /// <summary>
    /// Root-level recovery finalizer for <c>EnvironmentManagerBase.TryFindEnvironmentIdByPos(Vector3)</c>.
    /// Prunes destroyed child trigger nodes once on <c>NullReferenceException</c>/<c>MissingReferenceException</c>
    /// and retries cleanly so zero per-node hooks are needed on <c>TriggerGroup.Check</c>/<c>IndoorTrigger.Check</c>.
    /// </summary>
    private static Exception? EnvironmentManagerTryFindEnvIdFinalizer(
        EnvironmentManagerBase __instance,
        Vector3 pos,
        ref int __result,
        Exception? __exception)
    {
        if (__exception == null || !RuntimeGate.GateFixBrokenIndoorTriggers)
            return __exception;

        if (__exception is not NullReferenceException && __exception is not MissingReferenceException)
            return __exception;

        try
        {
            if (__instance == null)
            {
                __result = 0;
                return null;
            }

            TriggerGroup? root = __instance._rootTriggerGroup;
            if (root == null
                && __instance._haveRoot
                && RuntimeGate.GateRecoverReplacementIndoorTriggers
                && TryRecoverRootTriggerGroup(__instance))
            {
                root = __instance._rootTriggerGroup;
            }

            if (root == null)
            {
                __result = 0;
                return null;
            }

            PruneDestroyedTriggerChildren(root);
            try
            {
                IndoorTrigger? trigger = root.Check(pos);
                __result = trigger != null ? trigger.AreaAutoId : 0;
                return null;
            }
            catch (Exception retryEx) when (retryEx is NullReferenceException || retryEx is MissingReferenceException)
            {
                __result = 0;
                return null;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixBrokenIndoorTriggers, ex, nameof(EnvironmentManagerTryFindEnvIdFinalizer));
            return __exception;
        }
    }

    private static void EnvironmentManagerInitPostfix(EnvironmentManager __instance)
    {
        if (!RuntimeGate.GateFixBrokenIndoorTriggers || __instance == null)
            return;

        try
        {
            if (__instance._rootTriggerGroup != null)
                PruneDestroyedTriggerChildren(__instance._rootTriggerGroup);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixBrokenIndoorTriggers, ex, nameof(EnvironmentManagerInitPostfix));
        }
    }

    private static void PruneActiveEnvironmentTriggerTree()
    {
        try
        {
            EnvironmentManagerBase? env = EnvironmentManagerBase.Instance;
            if (env != null && env._rootTriggerGroup != null)
                PruneDestroyedTriggerChildren(env._rootTriggerGroup);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixBrokenIndoorTriggers, ex, nameof(PruneActiveEnvironmentTriggerTree));
        }
    }

    private static int PruneDestroyedTriggerChildren(TriggerGroup? group)
    {
        if (group == null)
            return 0;

        var visited = new HashSet<int>();
        var onStack = new HashSet<int>();
        int pruned = PruneDestroyedTriggerChildrenCore(group, 0, visited, onStack);
        if (pruned > 0 && Settings.DetailedPatchLogging.Value)
            _log?.LogInfo($"[RaidFixes] Pruned {pruned} destroyed/cyclic indoor trigger node(s) from '{group.name}'.");
        return pruned;
    }

    private static int PruneDestroyedTriggerChildrenCore(
        TriggerGroup group,
        int depth,
        HashSet<int> visited,
        HashSet<int> onStack)
    {
        int id = group.GetInstanceID();
        if (depth >= 32 || !onStack.Add(id))
            return 0;

        try
        {
            if (!visited.Add(id))
                return 0;

            int pruned = 0;

            List<TriggerGroup>? childGroups = group._childrenGroups;
            if (childGroups == null)
            {
                group._childrenGroups = new List<TriggerGroup>();
            }
            else
            {
                for (int i = childGroups.Count - 1; i >= 0; i--)
                {
                    TriggerGroup? child = childGroups[i];
                    if (child == null || onStack.Contains(child.GetInstanceID()))
                    {
                        childGroups.RemoveAt(i);
                        pruned++;
                    }
                    else
                    {
                        pruned += PruneDestroyedTriggerChildrenCore(child, depth + 1, visited, onStack);
                    }
                }
            }

            List<IndoorTrigger>? childTriggers = group._childrenTriggers;
            if (childTriggers == null)
            {
                group._childrenTriggers = new List<IndoorTrigger>();
            }
            else
            {
                for (int i = childTriggers.Count - 1; i >= 0; i--)
                {
                    if (childTriggers[i] == null)
                    {
                        childTriggers.RemoveAt(i);
                        pruned++;
                    }
                }
            }

            return pruned;
        }
        finally
        {
            onStack.Remove(id);
        }
    }

    private static readonly FieldInfo? EnvChangedBackingField =
        AccessTools.Field(typeof(EnvironmentManager), "_onPlayerEnvironmentChanged");

    /// <summary>
    /// Guards <c>EnvironmentManager.OnDestroy()</c> so a retired or deactivated non-current manager
    /// cleans up its own event subscribers and cancellation token without nulling the active
    /// <c>EnvironmentManagerBase._instance</c> singleton or resetting <c>QualitySettings.shadowDistance</c>.
    /// </summary>
    private static bool EnvironmentManagerOnDestroyPrefix(EnvironmentManager __instance, bool __runOriginal)
    {
        if (!__runOriginal || !RuntimeGate.GateFixBrokenIndoorTriggers)
            return true;

        try
        {
            if (__instance != null
                && EnvironmentManagerBase._instance != null
                && !ReferenceEquals(EnvironmentManagerBase._instance, __instance))
            {
                EnvChangedBackingField?.SetValue(__instance, null);
                try
                {
                    __instance._checkTriggersCancelationToken?.Cancel();
                }
                catch
                {
                }

                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixBrokenIndoorTriggers, ex, nameof(EnvironmentManagerOnDestroyPrefix));
        }

        return true;
    }

    /// <summary>
    /// Opt-in recovery on <c>EnvironmentManager.Init()</c>: if an existing singleton lost its
    /// <c>_rootTriggerGroup</c> (destroyed by a map rework) and the newly initializing manager carries a live
    /// active <c>TriggerGroup</c>, cleanly retires the broken singleton so this replacement takes over.
    /// </summary>
    private static bool EnvironmentManagerInitPrefix(EnvironmentManager __instance, bool __runOriginal)
    {
        if (!__runOriginal || __instance == null)
            return true;

        try
        {
            EnvironmentManagerBase? existing = EnvironmentManagerBase._instance;
            if (existing == null || ReferenceEquals(existing, __instance))
                return true;

            TriggerGroup? replacementGroup = __instance.GetComponentInChildren<TriggerGroup>(includeInactive: true);
            if (replacementGroup == null)
                return true;

            // Require an active child TriggerGroup for immediate Init() handoff because vanilla
            // Init() -> InitIndoors() uses includeInactive: false and would otherwise latch _haveRoot = false.
            if (RuntimeGate.GateRecoverReplacementIndoorTriggers
                && existing._rootTriggerGroup == null
                && __instance.GetComponentInChildren<TriggerGroup>(includeInactive: false) != null)
            {
                if (existing is EnvironmentManager oldEnv && EnvChangedBackingField != null)
                {
                    if (EnvChangedBackingField.GetValue(oldEnv) is Action<string, EnvironmentType> existingHandlers)
                    {
                        __instance.OnPlayerEnvironmentChanged += existingHandlers;
                        EnvChangedBackingField.SetValue(oldEnv, null);
                    }
                }

                existing.Stop();
                try
                {
                    existing._checkTriggersCancelationToken?.Cancel();
                }
                catch
                {
                }

                existing.enabled = false;
                RecoveryAttemptedEnvManagerIds.Remove(existing.GetInstanceID());
                EnvironmentManagerBase._instance = null;

                if (Settings.DetailedPatchLogging.Value)
                    _log?.LogInfo($"[RaidFixes] Handed off broken EnvironmentManager '{existing.name}' to replacement '{__instance.name}'.");
            }
            else if (DeferredReplacementEnvManagerIds.Add(__instance.GetInstanceID()))
            {
                // Remember duplicate managers deactivated by vanilla Init() so opt-in recovery can bind
                // their TriggerGroup in O(1) if a map rework later destroys the donor's triggers.
                DeferredReplacementEnvManagers.Add(new WeakReference<EnvironmentManager>(__instance));
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.RecoverReplacementIndoorTriggers, ex, nameof(EnvironmentManagerInitPrefix));
        }

        return true;
    }

    private static bool TryRecoverRootTriggerGroup(EnvironmentManagerBase instance)
    {
        if (!instance._haveRoot || instance._rootTriggerGroup != null)
            return false;

        int id = instance.GetInstanceID();
        if (!RecoveryAttemptedEnvManagerIds.Add(id))
            return false;

        try
        {
            TriggerGroup? replacement = FindLiveRootTriggerGroup(instance);
            if (replacement == null)
                return false;

            instance._rootTriggerGroup = replacement;
            instance._haveRoot = true;
            PruneDestroyedTriggerChildren(replacement);

            if (Settings.DetailedPatchLogging.Value)
                _log?.LogInfo($"[RaidFixes] Recovered replacement root TriggerGroup '{replacement.name}' for broken EnvironmentManager '{instance.name}'.");

            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.RecoverReplacementIndoorTriggers, ex, nameof(TryRecoverRootTriggerGroup));
            return false;
        }
    }

    private static TriggerGroup? FindLiveRootTriggerGroup(EnvironmentManagerBase current)
    {
        // 1. Check any duplicate EnvironmentManager captured at Init() (handles managers deactivated by vanilla Init()
        //    without running a full inactive Unity object-table scan).
        for (int i = DeferredReplacementEnvManagers.Count - 1; i >= 0; i--)
        {
            if (!DeferredReplacementEnvManagers[i].TryGetTarget(out EnvironmentManager? mgr) || mgr == null)
            {
                DeferredReplacementEnvManagers.RemoveAt(i);
                continue;
            }

            if (ReferenceEquals(mgr, current))
                continue;

            TriggerGroup? candidate = mgr._rootTriggerGroup;
            if (candidate == null)
                candidate = mgr.GetComponentInChildren<TriggerGroup>(includeInactive: true);
            if (candidate != null)
                return WalkToRootTriggerGroup(candidate);
        }

        // 2. Fallback: look for any active TriggerGroup in the scene and walk up to its root group.
        TriggerGroup? activeGroup = UnityEngine.Object.FindObjectOfType<TriggerGroup>();
        if (activeGroup != null)
            return WalkToRootTriggerGroup(activeGroup);

        return null;
    }

    private static TriggerGroup WalkToRootTriggerGroup(TriggerGroup group)
    {
        TriggerGroup root = group;
        Transform? parent = group.transform != null ? group.transform.parent : null;
        int depth = 0;
        while (parent != null && depth++ < 32)
        {
            TriggerGroup? parentGroup = parent.GetComponent<TriggerGroup>();
            if (parentGroup != null)
                root = parentGroup;
            parent = parent.parent;
        }
        return root;
    }

    // =========================================================================
    // 3. Idle GPU Waste Trims (DistantShadow Completed Blend + Screen Effects)
    // =========================================================================

    private static void InstallIdleGpuPatches(Harmony harmony)
    {
        try
        {
            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(DistantShadow), nameof(DistantShadow.SetupComputeShadowMaskCommandBuffer)),
                nameof(DistantShadowSetupComputeMaskPrefix));

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(DistantShadow), nameof(DistantShadow.Update), Type.EmptyTypes),
                nameof(DistantShadowUpdatePostfix));

            // Screen-effect wake-up hooks (re-enable any effect EngineFixes disabled before vanilla runs)
            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(BloodOnScreen), nameof(BloodOnScreen.Hit), new[] { typeof(Vector3) }),
                nameof(WakeMonoBehaviourPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(BloodOnScreen), nameof(BloodOnScreen.HitBleeding), new[] { typeof(Vector3), typeof(bool) }),
                nameof(WakeMonoBehaviourPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(BloodOnScreen), nameof(BloodOnScreen.PreWarm), Type.EmptyTypes),
                nameof(WakeMonoBehaviourPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(BloodOnScreen), nameof(BloodOnScreen.OnBloodImageRendered), new[] { typeof(RenderTexture) }),
                nameof(WakeMonoBehaviourPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(DeathFade), nameof(DeathFade.EnableEffect), Type.EmptyTypes),
                nameof(WakeMonoBehaviourPrefix));

            PatchPrefix(
                harmony,
                AccessTools.PropertySetter(typeof(Posteffect), nameof(Posteffect.EffectAmount)),
                nameof(PosteffectSetAmountPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(DistortCameraFX), nameof(DistortCameraFX.AddRenderer), new[] { typeof(DistortRenderer) }),
                nameof(DistortAddRendererPrefix));
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, nameof(InstallIdleGpuPatches));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDistantShadowBlendDone(DistantShadow ds)
    {
        float duration = Mathf.Min(ds.BlendTime, Mathf.Max(ds._fullShadowmapRenderTime, 0.01f));
        return ds._currentBlendTime >= duration;
    }

    private static void DistantShadowSetupComputeMaskPrefix(DistantShadow __instance, bool __runOriginal, CommandBuffer cmdBuf)
    {
        if (!__runOriginal
            || !RuntimeGate.InRaid
            || !RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.TrimIdleGpuPasses))
        {
            return;
        }

        try
        {
            if (cmdBuf != null && __instance.EnableShadowsBlend && IsDistantShadowBlendDone(__instance))
            {
                string kw = string.IsNullOrEmpty(__instance.BlendKeyword)
                    ? DefaultDistantShadowBlendKeyword
                    : __instance.BlendKeyword;
                cmdBuf.DisableShaderKeyword(kw);
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, nameof(DistantShadowSetupComputeMaskPrefix));
        }
    }

    private static void DistantShadowUpdatePostfix(DistantShadow __instance, bool __runOriginal)
    {
        if (!__runOriginal
            || !RuntimeGate.InRaid
            || !RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.TrimIdleGpuPasses))
        {
            return;
        }

        try
        {
            // Match DistantShadow.Update() early exits so we never append commands to an un-cleared buffer.
            if (!TODSkyProvider.IsAvailable
                || __instance.MasterCamera == null
                || !__instance.MasterCamera.enabled)
            {
                return;
            }

            if (!__instance.PreComputeMask
                && __instance.EnableShadowsBlend
                && __instance._afterShadowCmdBuf != null
                && IsDistantShadowBlendDone(__instance))
            {
                string kw = string.IsNullOrEmpty(__instance.BlendKeyword)
                    ? DefaultDistantShadowBlendKeyword
                    : __instance.BlendKeyword;
                __instance._afterShadowCmdBuf.DisableShaderKeyword(kw);
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, nameof(DistantShadowUpdatePostfix));
        }
    }

    private static void WakeMonoBehaviourPrefix(MonoBehaviour __instance)
    {
        if (__instance == null)
            return;

        if (DisabledScreenEffects.Remove(__instance.GetInstanceID()) && !__instance.enabled)
            __instance.enabled = true;
    }

    private static void PosteffectSetAmountPrefix(Posteffect __instance, float value)
    {
        if (__instance == null || Math.Abs(value) < Mathf.Epsilon)
            return;

        if (DisabledScreenEffects.Remove(__instance.GetInstanceID()) && !__instance.enabled)
            __instance.enabled = true;
    }

    private static void DistortAddRendererPrefix()
    {
        WakeDisabledDistortFx();
    }

    private static void WakeDisabledDistortFx()
    {
        if (DisabledDistortFx.Count == 0)
            return;

        for (int i = DisabledDistortFx.Count - 1; i >= 0; i--)
        {
            if (DisabledDistortFx[i].TryGetTarget(out DistortCameraFX? fx) && fx != null)
            {
                if (DisabledScreenEffects.Remove(fx.GetInstanceID()) && !fx.enabled && fx._camera != null)
                {
                    fx.enabled = true;
                    if (fx.GetPixelHeight() != fx._prevPixelHeight || fx.GetPixelWidth() != fx._prevPixelWidth)
                    {
                        fx.Update();
                    }
                }
            }
            DisabledDistortFx.RemoveAt(i);
        }
    }

    private static void PollDisabledScreenEffects()
    {
        for (int i = DisabledCcGrayscale.Count - 1; i >= 0; i--)
        {
            if (!DisabledCcGrayscale[i].TryGetTarget(out CC_Grayscale? cc) || cc == null)
            {
                DisabledCcGrayscale.RemoveAt(i);
                continue;
            }

            int id = cc.GetInstanceID();
            if (!DisabledScreenEffects.ContainsKey(id))
            {
                DisabledCcGrayscale.RemoveAt(i);
                continue;
            }

            if (cc.amount != 0f)
            {
                if (DisabledScreenEffects.Remove(id) && !cc.enabled)
                    cc.enabled = true;
                DisabledCcGrayscale.RemoveAt(i);
            }
        }

        // PostprocessGrayscale._effectAmount is a public serialized field with no managed callers
        // of Posteffect.set_EffectAmount, so poll it every frame alongside CC_Grayscale.
        for (int i = DisabledPostGrayscale.Count - 1; i >= 0; i--)
        {
            if (!DisabledPostGrayscale[i].TryGetTarget(out PostprocessGrayscale? pg) || pg == null)
            {
                DisabledPostGrayscale.RemoveAt(i);
                continue;
            }

            int id = pg.GetInstanceID();
            if (!DisabledScreenEffects.ContainsKey(id))
            {
                DisabledPostGrayscale.RemoveAt(i);
                continue;
            }

            if (Math.Abs(pg._effectAmount) >= Mathf.Epsilon)
            {
                if (DisabledScreenEffects.Remove(id) && !pg.enabled)
                    pg.enabled = true;
                DisabledPostGrayscale.RemoveAt(i);
            }
        }

        // Also poll DistortNBlurRenderers.Count in case AddRenderer was inlined or bypassed.
        if (DisabledDistortFx.Count > 0
            && DistortCameraFX.DistortNBlurRenderers != null
            && DistortCameraFX.DistortNBlurRenderers.Count > 0)
        {
            WakeDisabledDistortFx();
        }
    }

    private static void UpdateIdleScreenEffects()
    {
        try
        {
            RefreshTrackedScreenEffects();

            float now = Time.time;

            for (int i = TrackedBloodOnScreen.Count - 1; i >= 0; i--)
            {
                if (!TrackedBloodOnScreen[i].TryGetTarget(out BloodOnScreen? bos) || bos == null)
                {
                    TrackedBloodOnScreen.RemoveAt(i);
                    continue;
                }

                if (bos.enabled
                    && bos._bloodDropsController != null
                    && !bos._locked
                    && now - bos._lastHitTime > bos.MaxBloodTime + 0.25f
                    && now - bos._lastHeavyBleedingHitTime > 6.25f)
                {
                    DisableTrackedEffect(bos);
                }
            }

            for (int i = TrackedDeathFade.Count - 1; i >= 0; i--)
            {
                if (!TrackedDeathFade[i].TryGetTarget(out DeathFade? df) || df == null)
                {
                    TrackedDeathFade.RemoveAt(i);
                    continue;
                }

                if (df.enabled
                    && !df._debug
                    && !df._isDead
                    && Math.Abs(df._closeEyesValue) < Mathf.Epsilon
                    && Math.Abs(df._fadeValue) < Mathf.Epsilon
                    && df._closeEyesTimer <= 0f
                    && df._fadeTimer <= 0f)
                {
                    DisableTrackedEffect(df);
                }
            }

            for (int i = TrackedPostGrayscale.Count - 1; i >= 0; i--)
            {
                if (!TrackedPostGrayscale[i].TryGetTarget(out PostprocessGrayscale? pg) || pg == null)
                {
                    TrackedPostGrayscale.RemoveAt(i);
                    continue;
                }

                if (pg.enabled && pg.EffectMaterial != null && Math.Abs(pg.EffectAmount) < Mathf.Epsilon)
                {
                    if (DisableTrackedEffect(pg))
                        DisabledPostGrayscale.Add(new WeakReference<PostprocessGrayscale>(pg));
                }
            }

            for (int i = TrackedCcGrayscale.Count - 1; i >= 0; i--)
            {
                if (!TrackedCcGrayscale[i].TryGetTarget(out CC_Grayscale? cc) || cc == null)
                {
                    TrackedCcGrayscale.RemoveAt(i);
                    continue;
                }

                if (cc.enabled && cc.amount == 0f)
                {
                    if (DisableTrackedEffect(cc))
                        DisabledCcGrayscale.Add(new WeakReference<CC_Grayscale>(cc));
                }
            }

            if (DistortCameraFX.DistortNBlurRenderers != null && DistortCameraFX.DistortNBlurRenderers.Count == 0)
            {
                for (int i = TrackedDistortFx.Count - 1; i >= 0; i--)
                {
                    if (!TrackedDistortFx[i].TryGetTarget(out DistortCameraFX? fx) || fx == null)
                    {
                        TrackedDistortFx.RemoveAt(i);
                        continue;
                    }

                    if (fx.enabled && fx._camera != null && fx._renderersBuffer != null)
                    {
                        if (DisableTrackedEffect(fx))
                            DisabledDistortFx.Add(new WeakReference<DistortCameraFX>(fx));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimIdleGpuPasses, ex, nameof(UpdateIdleScreenEffects));
        }
    }

    private static void RefreshTrackedScreenEffects()
    {
        Camera? mainCam = GetMainRaidCamera();
        Camera? opticCam = CameraManager.Exist ? CameraManager.Instance?.OpticCameraManager?.Camera : null;

        int mainId = mainCam != null ? mainCam.GetInstanceID() : 0;
        int opticId = opticCam != null ? opticCam.GetInstanceID() : 0;

        if (mainId == _cachedEffectMainCamId && opticId == _cachedEffectOpticCamId)
            return;

        ClearEffectDiscoveryCache();
        _cachedEffectMainCamId = mainId;
        _cachedEffectOpticCamId = opticId;

        if (mainCam != null)
            CollectCameraEffects(mainCam);
        if (opticCam != null && opticId != mainId)
            CollectCameraEffects(opticCam);
    }

    private static void CollectCameraEffects(Camera cam)
    {
        BloodOnScreen? bos = cam.GetComponent<BloodOnScreen>();
        if (bos != null)
            TrackedBloodOnScreen.Add(new WeakReference<BloodOnScreen>(bos));

        DeathFade? df = cam.GetComponent<DeathFade>();
        if (df != null)
            TrackedDeathFade.Add(new WeakReference<DeathFade>(df));

        PostprocessGrayscale? pg = cam.GetComponent<PostprocessGrayscale>();
        if (pg != null)
            TrackedPostGrayscale.Add(new WeakReference<PostprocessGrayscale>(pg));

        CC_Grayscale? cc = cam.GetComponent<CC_Grayscale>();
        if (cc != null)
            TrackedCcGrayscale.Add(new WeakReference<CC_Grayscale>(cc));

        DistortCameraFX? fx = cam.GetComponent<DistortCameraFX>();
        if (fx != null)
            TrackedDistortFx.Add(new WeakReference<DistortCameraFX>(fx));
    }

    private static bool DisableTrackedEffect(MonoBehaviour comp)
    {
        int id = comp.GetInstanceID();
        if (DisabledScreenEffects.ContainsKey(id))
            return false;

        comp.enabled = false;
        DisabledScreenEffects[id] = new WeakReference<MonoBehaviour>(comp);
        return true;
    }

    private static void RestoreDisabledScreenEffects()
    {
        if (DisabledScreenEffects.Count == 0)
            return;

        try
        {
            foreach (KeyValuePair<int, WeakReference<MonoBehaviour>> pair in DisabledScreenEffects)
            {
                if (pair.Value.TryGetTarget(out MonoBehaviour? comp)
                    && comp != null
                    && !comp.enabled)
                {
                    if (comp is DistortCameraFX fx)
                    {
                        if (fx._camera != null)
                        {
                            fx.enabled = true;
                            if (fx.GetPixelHeight() != fx._prevPixelHeight || fx.GetPixelWidth() != fx._prevPixelWidth)
                                fx.Update();
                        }
                    }
                    else
                    {
                        comp.enabled = true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[RaidFixes] Error restoring disabled screen effects: {ex.Message}");
        }
        finally
        {
            DisabledScreenEffects.Clear();
            DisabledDistortFx.Clear();
            DisabledCcGrayscale.Clear();
            DisabledPostGrayscale.Clear();
        }
    }

    private static void ClearEffectDiscoveryCache()
    {
        _cachedEffectMainCamId = 0;
        _cachedEffectOpticCamId = 0;
        TrackedBloodOnScreen.Clear();
        TrackedDeathFade.Clear();
        TrackedPostGrayscale.Clear();
        TrackedCcGrayscale.Clear();
        TrackedDistortFx.Clear();
    }

    // =========================================================================
    // 4. Sort Opaque Geometry by Material (Main Raid Camera)
    // =========================================================================

    private static void ApplyOpaqueSortMode()
    {
        if (RuntimeGate.InRaid
            && !RuntimeGate.InHideout
            && RuntimeGate.IsRaidFeatureOn(
                Settings.EnableRenderingAndRaidFixes,
                Settings.SortOpaqueByMaterial,
                Settings.SortOpaqueByMaterial.Value == OpaqueSortTarget.CPU))
        {
            EnsureOpaqueSortApplied();
        }
        else
        {
            RestoreOpaqueSortMode();
        }
    }

    private static void EnsureOpaqueSortApplied()
    {
        try
        {
            Camera? mainCam = GetMainRaidCamera();
            if (mainCam == null)
                return;

            if (_hasSavedOpaqueSortMode
                && _sortCameraRef != null
                && _sortCameraRef.TryGetTarget(out Camera? tracked)
                && tracked == mainCam)
            {
                if (mainCam.opaqueSortMode != OpaqueSortMode.NoDistanceSort)
                    mainCam.opaqueSortMode = OpaqueSortMode.NoDistanceSort;
                return;
            }

            RestoreOpaqueSortMode();

            _savedOpaqueSortMode = mainCam.opaqueSortMode;
            _sortCameraRef = new WeakReference<Camera>(mainCam);
            _hasSavedOpaqueSortMode = true;
            mainCam.opaqueSortMode = OpaqueSortMode.NoDistanceSort;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.SortOpaqueByMaterial, ex, nameof(EnsureOpaqueSortApplied));
        }
    }

    private static void RestoreOpaqueSortMode()
    {
        if (!_hasSavedOpaqueSortMode)
            return;

        try
        {
            if (_sortCameraRef != null && _sortCameraRef.TryGetTarget(out Camera? cam) && cam != null)
                cam.opaqueSortMode = _savedOpaqueSortMode;
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[RaidFixes] Error restoring camera OpaqueSortMode: {ex.Message}");
        }
        finally
        {
            _sortCameraRef = null;
            _hasSavedOpaqueSortMode = false;
        }
    }

    // =========================================================================
    // 5. Disable Non-Local Muzzle Flash Shadows
    // =========================================================================

    private static void InstallMuzzleShadowPatches(Harmony harmony)
    {
        try
        {
            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(MuzzleLight), nameof(MuzzleLight.Start), Type.EmptyTypes),
                nameof(MuzzleLightApplyShadowRule));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(MuzzleLight), nameof(MuzzleLight.OnShot), Type.EmptyTypes),
                nameof(MuzzleLightApplyShadowRule));
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.DisableOtherMuzzleShadows, ex, nameof(InstallMuzzleShadowPatches));
        }
    }

    private static void MuzzleLightApplyShadowRule(MuzzleLight __instance)
    {
        if (__instance == null || __instance.Lights == null || __instance.Lights.Length == 0)
            return;

        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.DisableOtherMuzzleShadows))
            return;

        try
        {
            IPlayer? owner = __instance.GetComponentInParent<IPlayer>();
            if (owner == null || owner.IsYourPlayer)
            {
                // Restore immediately if the local player picked up and fired a bot's weapon.
                RestoreMuzzleLight(__instance);
                return;
            }

            Light[] lights = __instance.Lights;
            if (!_savedMuzzleShadows.TryGetValue(__instance, out LightShadows[]? saved) || saved == null || saved.Length != lights.Length)
            {
                saved = new LightShadows[lights.Length];
                for (int i = 0; i < lights.Length; i++)
                    saved[i] = lights[i] != null ? lights[i].shadows : LightShadows.None;

                _savedMuzzleShadows.Remove(__instance);
                _savedMuzzleShadows.Add(__instance, saved);

                if (TrackedMuzzleLightIds.Add(__instance.GetInstanceID()))
                    TrackedMuzzleLights.Add(new WeakReference<MuzzleLight>(__instance));
            }

            for (int i = 0; i < lights.Length; i++)
            {
                Light? light = lights[i];
                if (light != null && light.shadows != LightShadows.None)
                    light.shadows = LightShadows.None;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.DisableOtherMuzzleShadows, ex, nameof(MuzzleLightApplyShadowRule));
        }
    }

    private static void RestoreMuzzleLight(MuzzleLight muzzle)
    {
        if (!_savedMuzzleShadows.TryGetValue(muzzle, out LightShadows[]? saved) || saved == null)
            return;

        Light[]? lights = muzzle.Lights;
        if (lights != null)
        {
            int count = Math.Min(lights.Length, saved.Length);
            for (int i = 0; i < count; i++)
            {
                if (lights[i] != null)
                    lights[i].shadows = saved[i];
            }
        }

        _savedMuzzleShadows.Remove(muzzle);
    }

    private static void RestoreAllMuzzleShadows()
    {
        if (TrackedMuzzleLights.Count == 0 && TrackedMuzzleLightIds.Count == 0)
            return;

        try
        {
            for (int i = 0; i < TrackedMuzzleLights.Count; i++)
            {
                if (TrackedMuzzleLights[i].TryGetTarget(out MuzzleLight? muzzle) && muzzle != null)
                    RestoreMuzzleLight(muzzle);
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[RaidFixes] Error restoring muzzle light shadows: {ex.Message}");
        }
        finally
        {
            _savedMuzzleShadows = new ConditionalWeakTable<MuzzleLight, LightShadows[]>();
            TrackedMuzzleLights.Clear();
            TrackedMuzzleLightIds.Clear();
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static Camera? GetMainRaidCamera()
    {
        if (CameraManager.Exist)
        {
            Camera? cam = CameraManager.Instance?.Camera;
            if (cam != null)
                return cam;
        }
        return Camera.main;
    }

    private static void PatchPrefix(Harmony harmony, MethodBase? target, string prefixName, int priority = Priority.Normal)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {prefixName}.");
        MethodInfo prefix = AccessTools.Method(typeof(RaidFixes), prefixName)
            ?? throw new MissingMethodException(typeof(RaidFixes).FullName, prefixName);
        harmony.Patch(target, prefix: new HarmonyMethod(prefix) { priority = priority });
    }

    private static void PatchPostfix(Harmony harmony, MethodBase? target, string postfixName)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {postfixName}.");
        MethodInfo postfix = AccessTools.Method(typeof(RaidFixes), postfixName)
            ?? throw new MissingMethodException(typeof(RaidFixes).FullName, postfixName);
        harmony.Patch(target, postfix: new HarmonyMethod(postfix));
    }

    private static void PatchFinalizer(Harmony harmony, MethodBase? target, string finalizerName, int priority = Priority.Normal)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {finalizerName}.");
        MethodInfo finalizer = AccessTools.Method(typeof(RaidFixes), finalizerName)
            ?? throw new MissingMethodException(typeof(RaidFixes).FullName, finalizerName);
        harmony.Patch(target, finalizer: new HarmonyMethod(finalizer) { priority = priority });
    }
}
