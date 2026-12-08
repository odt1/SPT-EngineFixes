using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Airdrop;
using EFT.CameraControl;
using EFT.Hideout;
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

    // Landed airdrop rigidbody tracking (strictly int Transform instance IDs; zero ServerAirDrop refs)
    private static readonly HashSet<int> LandedAirdropIds = new();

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

        InstallAmbientAndLeakPatches(harmony, includeAmbientLight: !isHeadless);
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
        LandedAirdropIds.Clear();
        ClearEffectDiscoveryCache();
        _pendingMenuVideoPauseRetries = 0;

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
        LandedAirdropIds.Clear();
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
        LandedAirdropIds.Clear();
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
    // 2. Off-Camera AmbientLight Skip & Spawn / Airdrop Leak Fixes
    // =========================================================================

    private static void InstallAmbientAndLeakPatches(Harmony harmony, bool includeAmbientLight)
    {
        try
        {
            if (includeAmbientLight)
            {
                PatchPrefix(
                    harmony,
                    AccessTools.Method(typeof(AmbientLight), nameof(AmbientLight.method_1), Type.EmptyTypes),
                    nameof(AmbientLightMethod1Prefix));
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

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(ServerAirDrop), nameof(ServerAirDrop.ManualUpdate), new[] { typeof(float) }),
                nameof(ServerAirDropManualUpdatePostfix));

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(ServerAirDrop), nameof(ServerAirDrop.ReturnToPool), Type.EmptyTypes),
                nameof(ServerAirDropReturnToPoolPostfix));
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

    private static void ServerAirDropManualUpdatePostfix(ServerAirDrop __instance)
    {
        if (!RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
            return;

        try
        {
            if (__instance._fallingStage != EAirdropFallingStage.Landed || __instance._syncObject == null)
                return;

            Transform? tr = __instance.SyncObjectTransform;
            if (tr == null)
                return;

            int id = tr.GetInstanceID();
            if (!LandedAirdropIds.Add(id))
                return;

            Rigidbody? rb = __instance.SyncObjectRigidbody;
            if (rb != null)
                ReleaseAirdropRigidbody(rb, syncTransformsFirst: true);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(ServerAirDropManualUpdatePostfix));
        }
    }

    private static void ServerAirDropReturnToPoolPostfix(ServerAirDrop __instance)
    {
        try
        {
            if (__instance._syncObject == null)
                return;

            Transform? tr = __instance.SyncObjectTransform;
            if (tr != null)
                LandedAirdropIds.Remove(tr.GetInstanceID());

            if (!RuntimeGate.IsRaidFeatureOn(Settings.EnableRenderingAndRaidFixes, Settings.FixAmbientAndSpawnLeaks))
                return;

            Rigidbody? rb = __instance.SyncObjectRigidbody;
            if (rb != null)
                ReleaseAirdropRigidbody(rb, syncTransformsFirst: false);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixAmbientAndSpawnLeaks, ex, nameof(ServerAirDropReturnToPoolPostfix));
        }
    }

    private static void ReleaseAirdropRigidbody(Rigidbody rb, bool syncTransformsFirst)
    {
        if (!PhysicsExtensions.UpdateController._enabled)
            return;

        List<PhysicsExtensions.UpdateController.RigidbodyData>? list = PhysicsExtensions.UpdateController._rigidbodies;
        if (list == null || list.Count == 0)
            return;

        int matches = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].rigidbody == rb)
                matches++;
        }

        if (matches == 0)
            return;

        // Flush final landed crate transforms into PhysX before releasing simulation support,
        // and drain any duplicate SupportRigidbody registrations cleanly.
        if (syncTransformsFirst)
            PhysicsExtensions.SyncTransforms();

        for (int i = 0; i < matches; i++)
            PhysicsExtensions.UpdateController.UnsupportRigidbody(rb);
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

    private static void DistantShadowSetupComputeMaskPrefix(DistantShadow __instance, CommandBuffer cmdBuf)
    {
        if (!RuntimeGate.InRaid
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

    private static void PatchPrefix(Harmony harmony, MethodBase? target, string prefixName)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {prefixName}.");
        MethodInfo prefix = AccessTools.Method(typeof(RaidFixes), prefixName)
            ?? throw new MissingMethodException(typeof(RaidFixes).FullName, prefixName);
        harmony.Patch(target, prefix: new HarmonyMethod(prefix));
    }

    private static void PatchPostfix(Harmony harmony, MethodBase? target, string postfixName)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {postfixName}.");
        MethodInfo postfix = AccessTools.Method(typeof(RaidFixes), postfixName)
            ?? throw new MissingMethodException(typeof(RaidFixes).FullName, postfixName);
        harmony.Patch(target, postfix: new HarmonyMethod(postfix));
    }

    private static void PatchFinalizer(Harmony harmony, MethodBase? target, string finalizerName)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {finalizerName}.");
        MethodInfo finalizer = AccessTools.Method(typeof(RaidFixes), finalizerName)
            ?? throw new MissingMethodException(typeof(RaidFixes).FullName, finalizerName);
        harmony.Patch(target, finalizer: new HarmonyMethod(finalizer));
    }
}
