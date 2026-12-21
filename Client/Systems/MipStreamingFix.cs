using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using Comfort.Common;
using Diz.Jobs;
using EFT;
using EFT.CameraControl;
using EFT.Impostors;
using EFT.InventoryLogic;
using EFT.PlayerIcons;
using EFT.Settings;
using EFT.Settings.Graphics;
using EFT.UI.WeaponModding;
using EFT.Visual;
using EngineFixes.Config;
using EngineFixes.Core;
using GPUInstancer;
using HarmonyLib;
using MonoMod.Cil;
using UnityEngine;
using UnityEngine.Rendering;

namespace EngineFixes.Systems;

/// <summary>
/// Comprehensive modernization and bugfix module for EFT 0.16.9.40743 Texture Mipmap Streaming:
/// 1. Dynamic VRAM-aware memory budget (never starved below nonStreamingTextureMemory + headroom,
///    never wiped back to 1024 MB on in-raid settings changes) and disables the leftover Unity debug
///    flag Texture.streamingTextureDiscardUnusedMips so Unity caches mips across camera turns.
/// 2. Modern streaming throughput: keeps streamingMipmapsRenderersPerFrame at 512 by default
///    (TextureStreamingManager::UpdateRenderers scales linearly on the Main Thread), raises
///    gameplay asyncUploadTimeSlice (2 -> 4 ms default), and auto-manages asyncUploadBufferSize
///    (32/64/128 MB from system RAM or explicit F12 override) and streamingMipmapsMaxFileIORequests
///    (1024 auto or explicit F12 override), completely overriding EFT's menu sliders while active.
/// 3. Protects the local player's active first-person weapon, attachments, and hands at Mip 0 via
///    refcounted Texture2D.loadAllMips so inconsistent EFT asset flags/metrics never blur held gear.
/// 4. Overhauls ItemIconCreator and IconCreatorGraphicsSettings (fixes both vanilla icons and
///    SharperItemIcons + Inspect WeaponPreview popping): queries inactive pooled Renderers and
///    SkinnedMeshRenderers, deduplicates by instance ID, pins via loadAllMips with try/finally
///    cleanup, and stops icon renders from cranking maxLevelReduction to 4 or biasing cameras +2f
///    (patching RenderModel.MoveNext via MonoMod ILContext so Mono JIT cannot inline the 21B/28B budget hooks).
/// 5. Syncs CameraManager, OpticCameraManager, SDMode, and WeaponPreviewCamera StreamingControllers
///    with accurate DLSS/FSR mip bias on the main camera (without over-biasing 1:1 OpticCamera).
/// 6. Fixes TextureQuadTree static deferred decal bounds, -1 mip writes, Dispose leak, constructor
///    CTS leaks, and thread synchronization, and guards both LoadScenesFromPresetOperation and
///    ModernLoadScenesFromPreset async upload boosts with try/finally.
/// 7. Re-copies decal Texture2DArray slices once their source texture is resident (FixDecalArraysAndIconRenders)
///    and recovers item icons whose render faulted or produced no sprite (stuck loading icon / capture flag).
/// 8. Optionally keeps EFT's texture quality as QualitySettings.globalTextureMipmapLimit while MipStreaming is on
///    (MipLimitFromTextureQuality), shrinking non-streaming textures, and targets pins at the active mipmap
///    limit instead of mip 0 (the streaming bias terms are unchanged).
///
/// Strictly dormant when EFT's own Graphics.MipStreaming setting is OFF (never forces MipStreaming ON).
/// </summary>
internal static class MipStreamingFix
{
    private const int VanillaRenderersPerFrame = 512;
    private const int VanillaAsyncUploadTimeSliceMs = 2;
    private const float FirstPersonScanIntervalSec = 0.5f;
    private const float BudgetReconcileIntervalSec = 1.0f;
    private const float BudgetStatusLogIntervalSec = 300f;
    private const float GpuDrivenScanIntervalSec = 2.0f;
    private const int IconWaitMaxFrames = 120;
    private const int PlayerIconWaitMaxFrames = 60;

    private sealed class GpuDrivenTextureEntry
    {
        public Texture2D Texture;
        public readonly int PriorMinimumMip;
        public int LastTargetMip;
        public int LastAppliedMip;
        public int SeenPass;

        public GpuDrivenTextureEntry(Texture2D texture, int priorMinimumMip, int lastTargetMip, int lastAppliedMip, int seenPass)
        {
            Texture = texture;
            PriorMinimumMip = priorMinimumMip;
            LastTargetMip = lastTargetMip;
            LastAppliedMip = lastAppliedMip;
            SeenPass = seenPass;
        }
    }

    private sealed class PinnedTextureEntry
    {
        public Texture2D Texture;
        public int IconRefs;
        public int FirstPersonRefs;
        public readonly bool PriorLoadAllMips;
        public readonly int PriorRequestedMip;
        public readonly int PriorMinimumMip;

        public PinnedTextureEntry(Texture2D texture, bool priorLoadAllMips, int priorRequestedMip, int priorMinimumMip)
        {
            Texture = texture;
            PriorLoadAllMips = priorLoadAllMips;
            PriorRequestedMip = priorRequestedMip;
            PriorMinimumMip = priorMinimumMip;
        }
    }

    private sealed class IconPinContext
    {
        // Capture instance ID at pin time because destroyed UnityEngine.Object.GetInstanceID() returns 0 in Unity 2022.3 Release builds.
        public readonly List<(int Id, Texture2D Texture)> Textures = new(16);
        public bool Released;
        public IconCreatorGraphicsSettings? PreparedSettings;
        public int FlowSkippedPrepares;
        public ItemIconCreator? FillCreator;
        public ItemIcon? FillIcon;
        public int FillIconHash;
    }

    private sealed class IconGraphicsState
    {
        public int SkippedPrepares;
        public IconPinContext? ActivePin;
    }

    private sealed class RenderModelState
    {
        public IconPinContext? Previous;
        public IconPinContext? Current;
        public bool Active;
    }

    private sealed class DecalResyncEntry
    {
        public readonly Texture2DArray Array;
        public readonly Texture2D Texture;

        // Captured at queue time: a destroyed UnityEngine.Object cannot report its instance ID.
        public readonly int TextureId;
        public readonly int Slice;
        public readonly float QueuedAt;

        public DecalResyncEntry(Texture2DArray array, Texture2D texture, int textureId, int slice, float queuedAt)
        {
            Array = array;
            Texture = texture;
            TextureId = textureId;
            Slice = slice;
            QueuedAt = queuedAt;
        }
    }

    // Open-instance delegates to internal UnityEngine.Texture2D.get_loadAllMips / set_loadAllMips (Unity 2022.3.43f1).
    private static Func<Texture2D, bool>? _getLoadAllMips;
    private static Action<Texture2D, bool>? _setLoadAllMips;

    // Fast compiled field accessor for private WeaponPrefab._player (IPlayer).
    private static AccessTools.FieldRef<WeaponPrefab, IPlayer>? _weaponPrefabPlayerRef;

    // Fast compiled field accessors for private SSAAImpl._failedToInitialize* flags (Unity.Postprocessing.Runtime.dll is not publicized).
    private static AccessTools.FieldRef<SSAAImpl, bool>? _ssaaFailedDlssRef;
    private static AccessTools.FieldRef<SSAAImpl, bool>? _ssaaFailedFsrRef;
    private static AccessTools.FieldRef<SSAAImpl, bool>? _ssaaFailedFsr2Ref;
    private static AccessTools.FieldRef<SSAAImpl, bool>? _ssaaFailedFsr3Ref;

    // Shared refcounted texture pin registry (main-thread only).
    private static readonly Dictionary<int, PinnedTextureEntry> PinnedTextures = new(128);
    private static readonly HashSet<int> CurrentFirstPersonTexIds = new();
    private static readonly HashSet<int> NextFirstPersonTexIds = new();
    private static readonly List<int> ScratchRemoveIds = new(64);
    private static readonly List<Texture2D> ScratchNewFirstPersonTextures = new(64);

    // Reusable zero-alloc scan buffers (main-thread only; always cleared in try/finally).
    private static readonly List<Renderer> ScratchRenderers = new(64);
    private static readonly List<Material> ScratchMaterials = new(16);
    private static readonly List<int> ScratchPropIds = new(16);
    private static readonly HashSet<int> ScratchSeenTexIds = new();

    // GPU-driven renderer (GPUInstancer / WindowsManager / Impostors) mip-request tracker (main-thread only).
    private static readonly Dictionary<int, GpuDrivenTextureEntry> GpuDrivenManagedTextures = new(64);
    private static readonly Dictionary<int, (Texture2D Tex, float MinDist)> ScratchGpuDrivenCandidates = new(64);
    private static readonly HashSet<int> ScratchQuadTreeTexIds = new();
    private static readonly HashSet<int> CachedQuadTreeTexIds = new();

    // Weak tracking for WeaponPreviewCamera StreamingControllers so toggle-OFF restores bias to 0f cleanly.
    private static readonly List<WeakReference<StreamingController>> TrackedWeaponPreviewControllers = new(8);

    // Decal texture-array slices copied before their source reached its target mip (main-thread only).
    private static readonly List<DecalResyncEntry> PendingDecalResyncs = new(16);

    /// <summary>Instance ID of each decal source texture with queued slices -> number of queued slices (main-thread only).</summary>
    private static readonly Dictionary<int, int> PendingDecalTextureRefs = new(16);

    // Per-async-flow icon pin tracking for ItemIconCreator.RenderModel and PlayerIconCreator.RenderModel,
    // plus per-instance fallback tracking for direct IconCreatorGraphicsSettings callers.
    private static readonly AsyncLocal<IconPinContext?> CurrentItemIconPin = new();
    private static readonly AsyncLocal<IconPinContext?> CurrentGraphicsIconPin = new();
    private static readonly ConditionalWeakTable<IconCreatorGraphicsSettings, IconGraphicsState> GraphicsSettingsStates = new();

    // Shared static lock for TextureQuadTree._updateParams and worker lifecycle (fixes vanilla's per-instance lock bug).
    private static readonly object QuadTreeUpdateParamsLock = new();

    // Quadtrees whose texture is non-streaming (guarded by NonStreamingQuadTreesLock, a strict leaf lock
    // decoupled from TextureQuadTree._treesLock so main-thread callers never block on a vanilla worker).
    private static readonly object NonStreamingQuadTreesLock = new();
    private static readonly HashSet<TextureQuadTree> NonStreamingQuadTrees = new();

    // 0 = no worker running, 1 = our synchronized worker running, 2 = vanilla worker running.
    private static volatile int _quadTreeWorkerMode;
    private static volatile bool _hasBuiltMultiLevelQuadTree;
    private static bool _pausedVanillaQuadTreeForDispose;
    private static Thread? _ourQuadTreeWorker;
    private static CancellationToken _ourQuadTreeWorkerToken;
    private static int _suppressedIconBiasDeltaCount;
    private static int _activeIconRenderCount;
    /// <summary>
    /// Closure type of the sprite factory that <c>FillIconWithNewSpriteAsync</c> hands to <c>RenderModel</c>, and its
    /// captured <c>size</c>. Stable anchor: the nested closure of <c>IconCreatorBase&lt;,&gt;</c> whose async body writes
    /// <c>_isIconCreating</c> (<c>CG_MoveNext</c> in EFT 0.16.9.40743; the sibling <c>CG_MoveNext1</c> belongs to
    /// <c>GetItemSpriteAsync</c> and never touches the flag). Closed over Item/ItemIcon for delegate-target
    /// comparison only; nothing is patched on it. Resolved on first use, see <see cref="TryResolveFillFactory"/>.
    /// </summary>
    private static Type? _fillFactoryTarget;
    private static FieldInfo? _fillFactorySizeField;
    private static bool _fillFactoryResolved;

    // Texture quality as mipmap limit: true while this system owns QualitySettings.globalTextureMipmapLimit.
    private static volatile bool _mipLimitOwned;
    private static int _ownedMipLimit;

    // True once this system wrote a non-zero global mipmap limit; only then may it clean up a stale one it left behind.
    private static bool _mipLimitEverOwned;

    private static Harmony? _harmony;
    private static Harmony? _activeHarmony;
    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _activePatchesInstalled;
    private static bool _activePatchesFailed;
    private static bool _appliedStreamingOverrides;
    private static bool _loggedActiveOnce;
    private static int _lastMipChangedFrame = -1;
    private static bool _lastMipChangedState;
    private static bool _capturedInitialUploadConfig;
    private static int _initialAsyncUploadBufferSize = 16;
    private static int _initialMaxFileIORequests = 1024;
    private static int _activeTargetUploadBufferMb = 64;
    private static bool _lastObservedStreamingActive;
    private static bool _hasActiveMapBudgets;
    private static Vector4 _activeMapBudgets = new(1024f, 1024f, 1024f, 1024f);
    private static float _vanillaBudgetMb = 1024f;
    private static int _vanillaMaxLevelReduction = 2;
    private static int _activeSceneLoads;
    private static volatile bool _pendingPostLoadUploadSync;

    private static float _lastFirstPersonScanTime;
    private static float _lastBudgetReconcileTime;
    private static float _lastBudgetLogTime = -BudgetStatusLogIntervalSec;
    private static float _lastGpuDrivenScanTime;
    private static int _gpuDrivenPassCounter;
    private static bool _gpuDrivenDirty;
    private static bool _firstPersonDirty;
    private static int _lastHandsControllerId;
    private static int _lastHandsRootId;

    // DXGI 1.4 VRAM telemetry & low-headroom warning state.
    private static float _lastDxgiLocalUsageMb;
    private static float _lastDxgiLocalBudgetMb;
    private static float _lastDxgiNonLocalUsageMb;
    private static float _prevExternalNonTexVramMb;
    private static float _lastConfirmedExternalNonTexMb;
    private static float _lastExternalNonTexSampleTime = -10f;
    private static bool _hasPrevExternalNonTexVram;
    private static float _lastStreamingHeadroomMb;
    private static float _lastAppliedBudgetMb;
    private static bool _hasAppliedBudget;
    private static bool _isLowHeadroom;
    private static bool _loggedLowHeadroomThisRaid;
    private static bool _loggedDxgiRejected;
    private static bool _lastDxgiBudgetRejected;

    // Last applied camera streaming bias inputs (used by Tick to latch lazy upscaler init / mid-raid switches).
    private static bool _hasAppliedCameraBias;
    private static int _lastBiasMainCamCtrlId;
    private static int _lastBiasOpticCamCtrlId;
    private static int _lastBiasQuality;
    private static bool _lastBiasSdMode;
    private static bool _lastBiasUpscalerActive;
    private static float _lastBiasScaleRatio;
    private static float _lastBiasMainOffset;
    private static float _lastBiasOpticOffset;

    public static int ManagedGpuDrivenCount => GpuDrivenManagedTextures.Count;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _harmony = harmony;
        _activeHarmony = null;
        _log = log;
        _activePatchesInstalled = false;
        _activePatchesFailed = false;
        _appliedStreamingOverrides = false;
        _loggedActiveOnce = false;
        _lastBudgetLogTime = -BudgetStatusLogIntervalSec;
        _lastMipChangedFrame = -1;
        _lastMipChangedState = false;
        _capturedInitialUploadConfig = false;
        _activeTargetUploadBufferMb = 64;
        _lastObservedStreamingActive = QualitySettings.streamingMipmapsActive;
        _hasActiveMapBudgets = false;
        _activeSceneLoads = 0;
        _pendingPostLoadUploadSync = false;
        _quadTreeWorkerMode = 0;
        _hasBuiltMultiLevelQuadTree = false;
        _pausedVanillaQuadTreeForDispose = false;
        _ourQuadTreeWorker = null;
        _ourQuadTreeWorkerToken = default;
        _suppressedIconBiasDeltaCount = 0;
        _activeIconRenderCount = 0;
        _mipLimitOwned = false;
        _ownedMipLimit = 0;
        PendingDecalResyncs.Clear();
        PendingDecalTextureRefs.Clear();
        _mipLimitEverOwned = false;
        _lastFirstPersonScanTime = 0f;
        _lastBudgetReconcileTime = 0f;
        _lastGpuDrivenScanTime = 0f;
        _gpuDrivenPassCounter = 0;
        _gpuDrivenDirty = false;
        CachedQuadTreeTexIds.Clear();
        _firstPersonDirty = false;
        _lastHandsControllerId = 0;
        _lastHandsRootId = 0;
        _lastDxgiLocalUsageMb = 0f;
        _lastDxgiLocalBudgetMb = 0f;
        _lastDxgiNonLocalUsageMb = 0f;
        _prevExternalNonTexVramMb = 0f;
        _lastConfirmedExternalNonTexMb = 0f;
        _lastExternalNonTexSampleTime = -10f;
        _hasPrevExternalNonTexVram = false;
        _lastStreamingHeadroomMb = 0f;
        _lastAppliedBudgetMb = 0f;
        _hasAppliedBudget = false;
        _isLowHeadroom = false;
        _loggedLowHeadroomThisRaid = false;
        _loggedDxgiRejected = false;
        _lastDxgiBudgetRejected = false;
        _hasAppliedCameraBias = false;
        _lastBiasMainOffset = 0f;

        try
        {
            // Install only lightweight passive observer postfixes at startup so installs with
            // EFT's MIP Streaming OFF (or FixMipStreaming OFF) keep zero hooks on ItemIconCreator,
            // IconCreatorGraphicsSettings, CameraManager, TextureQuadTree, and scene loaders.
            // All active streaming/icon/quadtree/scene-load hooks are installed lazily on first
            // activation via EnsureActivePatchesInstalled().
            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(LevelSettings), nameof(LevelSettings.ApplySettings), Type.EmptyTypes),
                nameof(LevelSettingsApplySettingsPostfix));

            PatchPostfix(
                harmony,
                AccessTools.Method(
                    typeof(GraphicsSettingsController),
                    nameof(GraphicsSettingsController.RefreshStreamingMemoryBudget),
                    new[] { typeof(Vector4), typeof(int?) }),
                nameof(RefreshStreamingMemoryBudgetPostfix));

            PatchPostfix(
                harmony,
                AccessTools.Method(
                    typeof(GraphicsSettingsController),
                    nameof(GraphicsSettingsController.ChangeTexturesQuality),
                    new[] { typeof(bool), typeof(int) }),
                nameof(ChangeTexturesQualityPostfix));

            // Delegate-invoked MipStreaming setting binding (non-inlinable, unlike 7-byte smethod_11).
            MethodInfo? mipBindingMethod = AccessTools.Method(
                typeof(GraphicsSettingsController),
                nameof(GraphicsSettingsController.CG_method_13),
                new[] { typeof(bool) });
            if (mipBindingMethod != null)
            {
                PatchPostfix(harmony, mipBindingMethod, nameof(SetStreamingActivePostfix));
            }

            if (Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value)
                log.LogInfo($"[MipStreamingFix] Observer hooks initialized (VRAM={SystemInfo.graphicsMemorySize} MB; active hooks deferred until MipStreaming + FixMipStreaming are ON).");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(Init));
        }
    }

    private static bool EnsureActivePatchesInstalled()
    {
        if (_activePatchesInstalled)
            return true;
        if (_activePatchesFailed || !_initialized || RuntimeGate.IsHeadless || _harmony == null)
            return false;

        Harmony harmony = new(ModInfo.Guid + ".mipstreaming.active");
        try
        {
            MethodInfo? loadAllMipsGetter = AccessTools.PropertyGetter(typeof(Texture2D), "loadAllMips");
            if (loadAllMipsGetter != null)
            {
                _getLoadAllMips = (Func<Texture2D, bool>)Delegate.CreateDelegate(
                    typeof(Func<Texture2D, bool>),
                    loadAllMipsGetter);
            }

            MethodInfo? loadAllMipsSetter = AccessTools.PropertySetter(typeof(Texture2D), "loadAllMips");
            if (loadAllMipsSetter != null)
            {
                _setLoadAllMips = (Action<Texture2D, bool>)Delegate.CreateDelegate(
                    typeof(Action<Texture2D, bool>),
                    loadAllMipsSetter);
            }
            else
            {
                _log?.LogWarning("[MipStreamingFix] Texture2D.set_loadAllMips not found; falling back to requestedMipmapLevel/minimumMipmapLevel.");
            }

            if (AccessTools.Field(typeof(WeaponPrefab), "_player") != null)
            {
                _weaponPrefabPlayerRef = AccessTools.FieldRefAccess<WeaponPrefab, IPlayer>("_player");
            }

            if (AccessTools.Field(typeof(SSAAImpl), "_failedToInitializeDLSS") != null)
                _ssaaFailedDlssRef = AccessTools.FieldRefAccess<SSAAImpl, bool>("_failedToInitializeDLSS");
            if (AccessTools.Field(typeof(SSAAImpl), "_failedToInitializeFSR") != null)
                _ssaaFailedFsrRef = AccessTools.FieldRefAccess<SSAAImpl, bool>("_failedToInitializeFSR");
            if (AccessTools.Field(typeof(SSAAImpl), "_failedToInitializeFSR2") != null)
                _ssaaFailedFsr2Ref = AccessTools.FieldRefAccess<SSAAImpl, bool>("_failedToInitializeFSR2");
            if (AccessTools.Field(typeof(SSAAImpl), "_failedToInitializeFSR3") != null)
                _ssaaFailedFsr3Ref = AccessTools.FieldRefAccess<SSAAImpl, bool>("_failedToInitializeFSR3");

            // 1. SDMode sync
            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(SDModeController), nameof(SDModeController.ApplySDModeSettings), Type.EmptyTypes),
                nameof(SdModeApplyPostfix));

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(SDModeController), nameof(SDModeController.RevertSDModeSettings), Type.EmptyTypes),
                nameof(SdModeRevertPostfix));

            // 2. Icon creator overhaul (vanilla + SharperItemIcons + Inspect WeaponPreview stability)
            MethodInfo? miIncreaseMemoryBudgetForIcon = AccessTools.Method(
                typeof(GraphicsSettingsController),
                nameof(GraphicsSettingsController.IncreaseMemoryBudgetForIcon),
                Type.EmptyTypes);
            MethodInfo? miRestoreMemoryBudget = AccessTools.Method(
                typeof(GraphicsSettingsController),
                nameof(GraphicsSettingsController.RestoreMemoryBudget),
                Type.EmptyTypes);

            PatchPrefix(harmony, miIncreaseMemoryBudgetForIcon, nameof(IncreaseMemoryBudgetForIconPrefix));
            PatchPrefix(harmony, miRestoreMemoryBudget, nameof(RestoreMemoryBudgetPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(CameraManager), nameof(CameraManager.IncreaseStreamingMipMapBias), new[] { typeof(float) }),
                nameof(IncreaseStreamingMipMapBiasPrefix));

            MethodInfo? itemRenderModel = AccessTools.Method(typeof(ItemIconCreator), nameof(ItemIconCreator.RenderModel));
            if (itemRenderModel != null)
            {
                harmony.Patch(
                    itemRenderModel,
                    prefix: new HarmonyMethod(typeof(MipStreamingFix), nameof(ItemRenderModelPrefix)),
                    postfix: new HarmonyMethod(typeof(MipStreamingFix), nameof(ItemRenderModelPostfix)),
                    finalizer: new HarmonyMethod(typeof(MipStreamingFix), nameof(ItemRenderModelFinalizer)));

                // Patch ItemIconCreator.<RenderModel>.MoveNext via MonoMod ILContext (ilmanipulator:)
                // instead of a Harmony transpiler so Mono JIT cannot inline the 21B/28B budget methods
                // AND HarmonyX 2.9.0.0's ILManipulator.WriteTo never corrupts the catch block's `leave ret`.
                Type? smType = itemRenderModel.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
                MethodInfo? moveNext = smType != null ? AccessTools.Method(smType, "MoveNext", Type.EmptyTypes) : null;
                if (moveNext != null && miIncreaseMemoryBudgetForIcon != null && miRestoreMemoryBudget != null)
                {
                    harmony.Patch(
                        moveNext,
                        ilmanipulator: new HarmonyMethod(typeof(MipStreamingFix), nameof(ItemRenderModelMoveNextManipulator)));
                }
                else
                {
                    _log?.LogWarning("[MipStreamingFix] ItemIconCreator.RenderModel state machine MoveNext not found; relying on direct budget prefixes.");
                }
            }
            else
            {
                _log?.LogWarning("[MipStreamingFix] ItemIconCreator.RenderModel not found; icon unpin wrapper skipped.");
            }

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(ItemIconCreator), nameof(ItemIconCreator.RequestMipZero), new[] { typeof(GameObject) }),
                nameof(ItemRequestMipZeroPrefix));

            MethodInfo? playerRenderModel = AccessTools.Method(typeof(PlayerIconCreator), nameof(PlayerIconCreator.RenderModel));
            if (playerRenderModel != null)
            {
                harmony.Patch(
                    playerRenderModel,
                    prefix: new HarmonyMethod(typeof(MipStreamingFix), nameof(PlayerRenderModelPrefix)),
                    postfix: new HarmonyMethod(typeof(MipStreamingFix), nameof(PlayerRenderModelPostfix)),
                    finalizer: new HarmonyMethod(typeof(MipStreamingFix), nameof(PlayerRenderModelFinalizer)));
            }
            else
            {
                _log?.LogWarning("[MipStreamingFix] PlayerIconCreator.RenderModel not found; player icon unpin wrapper skipped.");
            }

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(IconCreatorGraphicsSettings), nameof(IconCreatorGraphicsSettings.Prepare), Type.EmptyTypes),
                nameof(IconGraphicsPreparePrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(IconCreatorGraphicsSettings), nameof(IconCreatorGraphicsSettings.Restore), Type.EmptyTypes),
                nameof(IconGraphicsRestorePrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(IconCreatorGraphicsSettings), nameof(IconCreatorGraphicsSettings.RequestMipZero), new[] { typeof(GameObject) }),
                nameof(IconGraphicsRequestMipZeroPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(IconCreatorGraphicsSettings), nameof(IconCreatorGraphicsSettings.RequestMipZeroFast), new[] { typeof(GameObject) }),
                nameof(IconGraphicsRequestMipZeroFastPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(IconCreatorGraphicsSettings), nameof(IconCreatorGraphicsSettings.ResetRequestedMip), new[] { typeof(GameObject) }),
                nameof(IconGraphicsResetRequestedMipPrefix));

            // 3. Camera StreamingController, OpticCameraManager, WeaponPreviewCamera, and buffer/IO slider intercepts
            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(CameraManager), nameof(CameraManager.SetMipStreamingBufferSize), new[] { typeof(int) }),
                nameof(SetMipStreamingBufferSizePrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(CameraManager), nameof(CameraManager.SetMipStreamingIOCount), new[] { typeof(int) }),
                nameof(SetMipStreamingIOCountPrefix));

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(CameraManager), nameof(CameraManager.method_3), Type.EmptyTypes),
                nameof(CameraManagerUpdateBiasPostfix));

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(OpticCameraManager), nameof(OpticCameraManager.Init), Type.EmptyTypes),
                nameof(OpticCameraInitPostfix));

            PatchPostfix(
                harmony,
                AccessTools.Method(typeof(WeaponPreview), nameof(WeaponPreview.CreateWeaponPreviewCamera), Type.EmptyTypes),
                nameof(WeaponPreviewCreateCameraPostfix));

            // 4. First-person weapon/attachment change notifications (supplemented by frame-0 Tick tracking)
            MethodInfo? recalcRenderers = AccessTools.Method(typeof(WeaponPrefab), nameof(WeaponPrefab.RecalculateObjectInstanceRenderers), Type.EmptyTypes);
            if (recalcRenderers != null)
            {
                PatchPostfix(harmony, recalcRenderers, nameof(WeaponPrefabRenderersChangedPostfix));
            }

            // 5. TextureQuadTree static deferred decal fixes
            ConstructorInfo? quadTreeCtor = AccessTools.Constructor(typeof(TextureQuadTree), Type.EmptyTypes);
            if (quadTreeCtor != null)
            {
                harmony.Patch(
                    quadTreeCtor,
                    ilmanipulator: new HarmonyMethod(typeof(MipStreamingFix), nameof(TextureQuadTreeCtorManipulator)));
            }

            PatchPrefix(
                harmony,
                AccessTools.Method(
                    typeof(TextureQuadTree),
                    nameof(TextureQuadTree.Insert),
                    new[] { typeof(List<TextureQuadrantInfo>).MakeByRefType(), typeof(Texture2D) }),
                nameof(TextureQuadTreeInsertPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(
                    typeof(TextureQuadTree),
                    nameof(TextureQuadTree.SetThreadParams),
                    new[] { typeof(Camera), typeof(BoundingFrustum), typeof(float), typeof(float) }),
                nameof(TextureQuadTreeSetThreadParamsPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(TextureQuadTree), nameof(TextureQuadTree.UpdateTextureRequestedMipMapLevel), Type.EmptyTypes),
                nameof(TextureQuadTreeUpdateMipPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(TextureQuadTree), nameof(TextureQuadTree.GetMaxMipFactor), new[] { typeof(BoundingFrustum) }),
                nameof(TextureQuadTreeGetMaxMipFactorPrefix));

            MethodInfo? quadTreeWorkThread = AccessTools.Method(typeof(TextureQuadTree), nameof(TextureQuadTree.WorkThread), new[] { typeof(object) });
            if (quadTreeWorkThread != null)
            {
                harmony.Patch(
                    quadTreeWorkThread,
                    prefix: new HarmonyMethod(typeof(MipStreamingFix), nameof(TextureQuadTreeWorkThreadPrefix)),
                    finalizer: new HarmonyMethod(typeof(MipStreamingFix), nameof(TextureQuadTreeWorkThreadFinalizer)));
            }

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(TextureQuadTree), nameof(TextureQuadTree.Dispose), Type.EmptyTypes),
                nameof(TextureQuadTreeDisposePrefix));

            // 5b. Decal texture-array resync: slices copied before their texture reached its target mip stay incomplete for the raid.
            MethodInfo? createDecalTextureArray = AccessTools.Method(
                typeof(StaticDeferredDecalDrawInstance),
                nameof(StaticDeferredDecalDrawInstance.CreateTextureArray),
                new[] { typeof(Texture2DArray).MakeByRefType(), typeof(int), typeof(int), typeof(TextureFormat), typeof(int) });
            if (createDecalTextureArray != null)
            {
                PatchPostfix(harmony, createDecalTextureArray, nameof(DecalCreateTextureArrayPostfix));
            }
            else
            {
                RuntimeGate.MarkUnavailable(
                    Settings.FixDecalArraysAndIconRenders,
                    "disabled: StaticDeferredDecalDrawInstance.CreateTextureArray(ref Texture2DArray, int, int, TextureFormat, int) not found");
            }

            // 6. Scene-load async upload guards (raids + Hideout: preserves 2x/config load boosts and reconciles on exit)
            MethodInfo? loadPreset = AccessTools.Method(
                typeof(LoadScenesFromPresetOperation),
                nameof(LoadScenesFromPresetOperation.LoadPresetAsync),
                new[] { typeof(ScenesPreset) });
            if (loadPreset != null)
            {
                harmony.Patch(
                    loadPreset,
                    prefix: new HarmonyMethod(typeof(MipStreamingFix), nameof(LoadPresetAsyncPrefix)),
                    postfix: new HarmonyMethod(typeof(MipStreamingFix), nameof(LoadPresetAsyncPostfix)),
                    finalizer: new HarmonyMethod(typeof(MipStreamingFix), nameof(LoadPresetAsyncFinalizer)));
            }

            MethodInfo? modernLoadPreset = AccessTools.Method(
                typeof(ModernLoadScenesFromPreset),
                nameof(ModernLoadScenesFromPreset.Load),
                new[] { typeof(ResourceKey) });
            if (modernLoadPreset != null)
            {
                harmony.Patch(
                    modernLoadPreset,
                    prefix: new HarmonyMethod(typeof(MipStreamingFix), nameof(ModernLoadPresetPrefix)),
                    postfix: new HarmonyMethod(typeof(MipStreamingFix), nameof(ModernLoadPresetPostfix)),
                    finalizer: new HarmonyMethod(typeof(MipStreamingFix), nameof(ModernLoadPresetFinalizer)));
            }

            // Detect any vanilla TextureQuadTree worker thread that was already spawned before
            // active hooks were lazily installed (e.g., FixMipStreaming toggled ON mid-raid).
            DetectExistingVanillaQuadTreeWorker();

            _activeHarmony = harmony;
            _activePatchesInstalled = true;
            if (Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value)
                _log?.LogInfo($"[MipStreamingFix] Active streaming/icon/quadtree hooks installed (VRAM={SystemInfo.graphicsMemorySize} MB, loadAllMips={_setLoadAllMips != null}).");
            return true;
        }
        catch (Exception ex)
        {
            try { harmony.UnpatchSelf(); } catch { }
            _activeHarmony = null;
            _activePatchesFailed = true;
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(EnsureActivePatchesInstalled));
            return false;
        }
    }

    public static void Apply()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        try
        {
            bool featureOn = RuntimeGate.GateFixMipStreaming;
            bool streamingActive = QualitySettings.streamingMipmapsActive;
            _lastObservedStreamingActive = streamingActive;

            if (!featureOn || !streamingActive)
            {
                ReleaseAllFirstPersonPins();
                ReleaseAllGpuDrivenRequests();
                ReleaseAllDecalResyncs();
                ReconcileMipLimit(streamingActive, GetCurrentTextureQuality());
                _lastHandsControllerId = 0;
                _lastHandsRootId = 0;
                if (_appliedStreamingOverrides)
                {
                    RestoreVanillaStreamingSettings();
                    _appliedStreamingOverrides = false;
                }
                return;
            }

            if (!EnsureActivePatchesInstalled())
                return;

            ReconcileMipLimit(streamingActive: true, GetCurrentTextureQuality());
            if (!IsRecoveryFixOn())
                ReleaseAllDecalResyncs();

            bool firstActivation = !_loggedActiveOnce;
            ApplyModernStreamingSettings(forceLog: !_appliedStreamingOverrides);
            SyncAllCameraBiases();
            if (firstActivation)
                SyncExistingWeaponPreviewCameras();
            SyncTrackedWeaponPreviewControllers(active: true);

            if (!Settings.FixGpuDrivenMipStreaming.Value || !RuntimeGate.InRaid || RuntimeGate.InHideout)
            {
                ReleaseAllGpuDrivenRequests();
            }
            else
            {
                _gpuDrivenDirty = true;
            }

            if (!Settings.ProtectFirstPersonWeaponMips.Value)
            {
                ReleaseAllFirstPersonPins();
                _lastHandsControllerId = 0;
                _lastHandsRootId = 0;
            }
            else
            {
                _firstPersonDirty = true;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(Apply));
        }
    }

    public static void Tick()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        try
        {
            bool streamingNow = QualitySettings.streamingMipmapsActive;
            if (streamingNow != _lastObservedStreamingActive)
            {
                _lastObservedStreamingActive = streamingNow;
                RuntimeGate.RequestApplyFixes();
            }

            // Reconcile asyncUpload settings on the main thread AFTER TarkovApplication's outer
            // scene-load finally block finishes restoring its stale pre-load locals.
            if (_pendingPostLoadUploadSync && Volatile.Read(ref _activeSceneLoads) == 0)
            {
                _pendingPostLoadUploadSync = false;
                if (IsActiveAndStreaming() && EnsureActivePatchesInstalled())
                {
                    ApplyModernStreamingSettings(forceLog: false);
                }
                else if (_capturedInitialUploadConfig)
                {
                    RestoreVanillaUploadSettings();
                }
            }

            if (!RuntimeGate.GateFixMipStreaming || !streamingNow)
            {
                if (CurrentFirstPersonTexIds.Count > 0)
                    ReleaseAllFirstPersonPins();
                if (GpuDrivenManagedTextures.Count > 0)
                    ReleaseAllGpuDrivenRequests();
                if (PendingDecalResyncs.Count > 0)
                    ReleaseAllDecalResyncs();
                _lastHandsControllerId = 0;
                _lastHandsRootId = 0;
                if (_appliedStreamingOverrides)
                {
                    RestoreVanillaStreamingSettings();
                    _appliedStreamingOverrides = false;
                }
                return;
            }

            if (!EnsureActivePatchesInstalled())
                return;

            float now = Time.unscaledTime;

            // Cheaply detect lazy upscaler wrapper initialization/failure or mid-raid switches
            // so negative upscaler mip bias latches within <= 1 frame without spamming writes.
            SyncCameraBiasesIfChanged();

            if (PendingDecalResyncs.Count > 0)
            {
                if (IsRecoveryFixOn())
                    PumpDecalResyncs();
                else
                    ReleaseAllDecalResyncs();
            }

            // Periodically reconcile ONLY the VRAM budget against live nonStreamingTextureMemory growth
            // (never rewrites asyncUploadTimeSlice / asyncUploadBufferSize on the timer, preserving scene-load boosts).
            if (now - _lastBudgetReconcileTime >= BudgetReconcileIntervalSec)
            {
                _lastBudgetReconcileTime = now;
                // EFT can settle its texture quality setting without another ChangeTexturesQuality call (seen at
                // startup: the last call carried High while the setting ended on Medium), so re-derive the
                // limit from the live setting here; it writes only when the value differs.
                ReconcileMipLimit(streamingActive: true, GetCurrentTextureQuality());
                ReconcileMemoryBudgetOnly();
                if (now - _lastBudgetLogTime >= BudgetStatusLogIntervalSec)
                    LogActiveBudgetStatus(now);
            }

            // Drive streaming mip levels for custom GPU-driven draw paths (GPUInstancer / WindowsManager / Impostors)
            // that bypass Unity's standard Renderer tracker.
            if (!Settings.FixGpuDrivenMipStreaming.Value || !RuntimeGate.InRaid || RuntimeGate.InHideout)
            {
                if (GpuDrivenManagedTextures.Count > 0)
                    ReleaseAllGpuDrivenRequests();
            }
            else if (_gpuDrivenDirty || now - _lastGpuDrivenScanTime >= GpuDrivenScanIntervalSec)
            {
                _lastGpuDrivenScanTime = now;
                _gpuDrivenDirty = false;
                RefreshGpuDrivenMipRequests();
            }

            if (!Settings.ProtectFirstPersonWeaponMips.Value)
            {
                if (CurrentFirstPersonTexIds.Count > 0)
                    ReleaseAllFirstPersonPins();
                _lastHandsControllerId = 0;
                _lastHandsRootId = 0;
                return;
            }

            // Detect weapon/hands switches on frame 0 via integer instance IDs (zero Unity static refs, immune to JIT inlining).
            // Release 1P pins immediately when dead, extracted, or spectating (e.g. FIKA FreeCam / third-person spectator).
            GameWorld? world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            Player? player = world != null ? world.MainPlayer : null;
            if (player == null
                || !MipStreamingMath.ShouldPinFirstPersonGear(
                    hasPlayer: true,
                    isFirstPerson: player.PlayerBody != null
                        && player.PlayerBody.PointOfView != null
                        && player.FirstPersonPointOfView,
                    isAlive: player.HealthController?.IsAlive ?? true))
            {
                if (CurrentFirstPersonTexIds.Count > 0)
                    ReleaseAllFirstPersonPins();
                _lastHandsControllerId = 0;
                _lastHandsRootId = 0;
                return;
            }

            Player.AbstractHandsController? hc = player.HandsController;
            int hcId = hc != null ? hc.GetHashCode() : 0;
            GameObject? handsRoot = hc != null ? hc.ControllerGameObject : null;
            int rootId = handsRoot != null ? handsRoot.GetInstanceID() : 0;
            if (hcId != _lastHandsControllerId || rootId != _lastHandsRootId)
            {
                _lastHandsControllerId = hcId;
                _lastHandsRootId = rootId;
                _firstPersonDirty = true;
            }

            if (_firstPersonDirty || now - _lastFirstPersonScanTime >= FirstPersonScanIntervalSec)
            {
                _lastFirstPersonScanTime = now;
                _firstPersonDirty = false;
                RefreshFirstPersonWeaponPins(player, handsRoot);
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(Tick));
        }
    }

    public static void OnRaidStart()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        _firstPersonDirty = true;
        _gpuDrivenDirty = true;
        _lastFirstPersonScanTime = 0f;
        _lastBudgetReconcileTime = 0f;
        _lastGpuDrivenScanTime = 0f;
        _loggedLowHeadroomThisRaid = false;
        _prevExternalNonTexVramMb = 0f;
        _lastConfirmedExternalNonTexMb = 0f;
        _lastExternalNonTexSampleTime = -10f;
        _hasPrevExternalNonTexVram = false;
        _lastHandsControllerId = 0;
        _lastHandsRootId = 0;
        if (IsActiveAndStreaming() && EnsureActivePatchesInstalled())
        {
            ApplyModernStreamingSettings(forceLog: false);
            SyncAllCameraBiases();
        }
    }

    public static void OnRaidEnd(bool preserveActiveSceneConfig = false)
    {
        OnWorldDispose(preserveActiveSceneConfig);
    }

    /// <summary>
    /// Cleans up per-world map budgets, first-person weapon pins, and weak references on both Raid and Hideout exit.
    /// When <paramref name="preserveActiveSceneConfig"/> is true (back-to-back raid fallback in
    /// OnGameWorldStartedPostfix after a missed Dispose), keeps the newly loaded map's LevelSettings
    /// budgets and avoids pausing the active TextureQuadTree worker.
    /// </summary>
    public static void OnWorldDispose(bool preserveActiveSceneConfig = false)
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        if (!preserveActiveSceneConfig)
        {
            _hasActiveMapBudgets = false;
            _activeMapBudgets = new Vector4(1024f, 1024f, 1024f, 1024f);
        }
        _lastHandsControllerId = 0;
        _lastHandsRootId = 0;
        _hasAppliedCameraBias = false;
        _loggedLowHeadroomThisRaid = false;
        _isLowHeadroom = false;
        _prevExternalNonTexVramMb = 0f;
        _lastConfirmedExternalNonTexMb = 0f;
        _lastExternalNonTexSampleTime = -10f;
        _hasPrevExternalNonTexVram = false;
        _gpuDrivenDirty = false;
        _suppressedIconBiasDeltaCount = 0;
        CachedQuadTreeTexIds.Clear();
        lock (NonStreamingQuadTreesLock)
        {
            if (NonStreamingQuadTrees.Count > 0
                && (TextureQuadTree._trees == null || TextureQuadTree._trees.Count == 0))
            {
                NonStreamingQuadTrees.Clear();
            }
        }
        DetectExistingVanillaQuadTreeWorker();
        if (!preserveActiveSceneConfig
            && _quadTreeWorkerMode == 2
            && TextureQuadTree._workThreads is { IsAlive: true }
            && TextureQuadTree._trees != null
            && TextureQuadTree._trees.Count > 0)
        {
            TextureQuadTree.ThreadSkipJob = true;
            _pausedVanillaQuadTreeForDispose = true;
        }
        ReleaseAllFirstPersonPins();
        ReleaseAllGpuDrivenRequests();
        ReleaseAllDecalResyncs();
        PruneDestroyedPinnedTextures();
        PruneTrackedWeaponPreviewControllers();

        if (IsActiveAndStreaming())
        {
            ReconcileMemoryBudgetOnly(forceBudgetWrite: true);
        }
    }

    public static void Shutdown()
    {
        if (!_initialized)
            return;

        StopOwnQuadTreeWorkerForShutdown();
        ReleaseAllGpuDrivenRequests();
        ReleaseAllDecalResyncs();
        ReleaseAllPinsUnconditionally();
        RestoreOwnedMipLimit(QualitySettings.streamingMipmapsActive);
        if (_appliedStreamingOverrides)
        {
            RestoreVanillaStreamingSettings();
            _appliedStreamingOverrides = false;
        }
        try { _activeHarmony?.UnpatchSelf(); } catch { }
        _activeHarmony = null;
        TrackedWeaponPreviewControllers.Clear();
        CachedQuadTreeTexIds.Clear();
        lock (NonStreamingQuadTreesLock)
        {
            NonStreamingQuadTrees.Clear();
        }
        _hasActiveMapBudgets = false;
        _hasBuiltMultiLevelQuadTree = false;
        if (_pausedVanillaQuadTreeForDispose)
        {
            _pausedVanillaQuadTreeForDispose = false;
            TextureQuadTree.ThreadSkipJob = false;
        }
        lock (QuadTreeUpdateParamsLock)
        {
            if (_ourQuadTreeWorker is not { IsAlive: true })
            {
                _ourQuadTreeWorker = null;
                _ourQuadTreeWorkerToken = default;
            }
        }
        _suppressedIconBiasDeltaCount = 0;
        _activeIconRenderCount = 0;
        _lastAppliedBudgetMb = 0f;
        _hasAppliedBudget = false;
        _prevExternalNonTexVramMb = 0f;
        _lastConfirmedExternalNonTexMb = 0f;
        _lastExternalNonTexSampleTime = -10f;
        _hasPrevExternalNonTexVram = false;
        _lastHandsControllerId = 0;
        _lastHandsRootId = 0;
        _hasAppliedCameraBias = false;
        _activeSceneLoads = 0;
        _pendingPostLoadUploadSync = false;
        _activePatchesInstalled = false;
        _activePatchesFailed = false;
        _loggedActiveOnce = false;
        _lastBudgetLogTime = -BudgetStatusLogIntervalSec;
        _loggedDxgiRejected = false;
        _lastDxgiBudgetRejected = false;
        _lastMipChangedFrame = -1;
        _lastMipChangedState = false;
        _harmony = null;
        _getLoadAllMips = null;
        _setLoadAllMips = null;
        _weaponPrefabPlayerRef = null;
        _ssaaFailedDlssRef = null;
        _ssaaFailedFsrRef = null;
        _ssaaFailedFsr2Ref = null;
        _ssaaFailedFsr3Ref = null;
        _initialized = false;
    }

    private static bool IsActiveAndStreaming()
    {
        return RuntimeGate.GateFixMipStreaming && QualitySettings.streamingMipmapsActive;
    }

    private static int GetCurrentTextureQuality()
    {
        if (Singleton<SettingsManager>.Instantiated)
        {
            GraphicsSettingsGroup? group = Singleton<SettingsManager>.Instance?.Graphics?.Settings;
            if (group != null)
                return group.TextureQuality.Value;
        }
        return 2;
    }

    private static float GetVanillaMapBudgetForQuality(int quality)
    {
        int idx = quality < 0 ? 0 : (quality > 3 ? 3 : quality);
        return _hasActiveMapBudgets ? _activeMapBudgets[idx] : 1024f;
    }

    private static void ReconcileMemoryBudgetOnly(bool forceBudgetWrite = false)
    {
        int quality = GetCurrentTextureQuality();
        float vanillaBudget = GetVanillaMapBudgetForQuality(quality);
        _vanillaBudgetMb = vanillaBudget;
        _vanillaMaxLevelReduction = MipStreamingMath.ComputeMaxLevelReduction(quality);

        float nonStreamMb = Texture.nonStreamingTextureMemory / 1048576f;
        float currentTexMb = Texture.currentTextureMemory / 1048576f;
        float dxgiBudgetMb = 0f;
        float dxgiNonLocalBudgetMb = 0f;
        float dxgiDedicatedMb = 0f;
        bool useDxgi = Settings.MipStreamingUseDxgiBudget.Value && Settings.MipStreamingMemoryBudgetMb.Value <= 0;
        if (useDxgi && NativeBridge.TryQueryVramInfo(out float dxgiUsageMb, out float dxgiLocalBudgetMb, out float dxgiNonLocalMb, out float nonlocalBudgetMb, out float dedicatedMb))
        {
            _lastDxgiLocalUsageMb = dxgiUsageMb;
            _lastDxgiLocalBudgetMb = dxgiLocalBudgetMb;
            _lastDxgiNonLocalUsageMb = dxgiNonLocalMb;
            dxgiBudgetMb = dxgiLocalBudgetMb;
            dxgiNonLocalBudgetMb = nonlocalBudgetMb;
            dxgiDedicatedMb = dedicatedMb;
        }
        else
        {
            _lastDxgiLocalUsageMb = 0f;
            _lastDxgiLocalBudgetMb = 0f;
            _lastDxgiNonLocalUsageMb = 0f;
            _prevExternalNonTexVramMb = 0f;
            _hasPrevExternalNonTexVram = false;
            _lastDxgiBudgetRejected = false;
        }

        float filteredDxgiUsageMb;
        float nowSample = Time.unscaledTime;
        if (_hasPrevExternalNonTexVram
            && _lastDxgiLocalUsageMb > currentTexMb
            && currentTexMb > 0f
            && (nowSample - _lastExternalNonTexSampleTime) < 0.5f)
        {
            // Keep the 2-tick persistence filter spaced >= 0.5s apart so same-frame raid-start bursts
            // (OnRaidStart + Apply + Tick) cannot collapse two ticks into a single frame.
            filteredDxgiUsageMb = currentTexMb + _lastConfirmedExternalNonTexMb;
        }
        else
        {
            filteredDxgiUsageMb = MipStreamingMath.FilterExternalNonTextureUsageMb(
                _lastDxgiLocalUsageMb,
                currentTexMb,
                ref _prevExternalNonTexVramMb,
                ref _hasPrevExternalNonTexVram);
            _lastConfirmedExternalNonTexMb = _hasPrevExternalNonTexVram && filteredDxgiUsageMb > currentTexMb
                ? filteredDxgiUsageMb - currentTexMb
                : 0f;
            _lastExternalNonTexSampleTime = nowSample;
        }

        float budgetMb = MipStreamingMath.ComputeMemoryBudgetMb(
            SystemInfo.graphicsMemorySize,
            Settings.MipStreamingVramBudgetPercent.Value,
            Settings.MipStreamingMemoryBudgetMb.Value,
            nonStreamMb,
            vanillaBudget,
            dxgiBudgetMb,
            dxgiDedicatedMb,
            SystemInfo.systemMemorySize,
            NativeBridge.IsWine,
            SystemInfo.graphicsDeviceVendorID,
            dxgiNonLocalBudgetMb,
            filteredDxgiUsageMb,
            currentTexMb,
            out _,
            out bool dxgiBudgetRejected);

        _lastDxgiBudgetRejected = dxgiBudgetRejected;

        if (dxgiBudgetRejected && !_loggedDxgiRejected)
        {
            _loggedDxgiRejected = true;
            _log?.LogWarning(
                $"[MipStreamingFix] Ignoring implausibly low DXGI VRAM budget ({dxgiBudgetMb:F0} MB vs {SystemInfo.graphicsMemorySize} MB physical VRAM); " +
                "falling back to 80% physical VRAM ceiling. Disable 'Automatic live MipStreaming VRAM budget (turn OFF if having Linux/overlay issues)' or set a manual budget in F12 if running under Wine/DXVK or an overlay hook.");
        }

        float headroomMb = budgetMb - nonStreamMb;
        _lastStreamingHeadroomMb = headroomMb;
        bool isLowHeadroom = MipStreamingMath.ComputeLowHeadroomState(headroomMb, nonStreamMb, _isLowHeadroom);
        bool headroomStateChanged = _isLowHeadroom != isLowHeadroom;
        _isLowHeadroom = isLowHeadroom;
        if (headroomStateChanged && RuntimeGate.InRaid && !RuntimeGate.InHideout)
            _gpuDrivenDirty = true;

        if (isLowHeadroom && RuntimeGate.InRaid && !RuntimeGate.InHideout && !_loggedLowHeadroomThisRaid)
        {
            _loggedLowHeadroomThisRaid = true;
            string dxgiNote = !dxgiBudgetRejected && dxgiBudgetMb > 0f
                ? $", DXGI={_lastDxgiLocalUsageMb:F0}/{dxgiBudgetMb:F0} MB"
                : string.Empty;
            _log?.LogWarning(
                $"[MipStreamingFix] Low texture streaming headroom ({_lastStreamingHeadroomMb:F0} MB; non-streaming={nonStreamMb:F0} MB, " +
                $"budget={budgetMb:F0} MB, VRAM={SystemInfo.graphicsMemorySize} MB{dxgiNote}). " +
                "On 6-8 GB GPUs, try Medium Texture Quality or Streets Lower Texture Resolution Mode to prevent blurry world textures.");
        }

        // Write only Unity's live QualitySettings (with >= 64 MB deadband on periodic 1 Hz ticks)
        // so EFT's static base fields stay untouched and WDDM budget jitter never causes eviction/upload loops.
        if (MipStreamingMath.ShouldApplyBudgetChange(_lastAppliedBudgetMb, budgetMb, _hasAppliedBudget, forceBudgetWrite))
        {
            if (Math.Abs(QualitySettings.streamingMipmapsMemoryBudget - budgetMb) >= 1f)
                QualitySettings.streamingMipmapsMemoryBudget = budgetMb;
            _lastAppliedBudgetMb = budgetMb;
            _hasAppliedBudget = true;
        }

        int maxReduction = MipStreamingMath.ComputeMaxLevelReduction(quality);
        if (QualitySettings.streamingMipmapsMaxLevelReduction != maxReduction)
            QualitySettings.streamingMipmapsMaxLevelReduction = maxReduction;

        bool wantDiscardUnused = !Settings.MipStreamingRetainUnusedMips.Value;
        if (Texture.streamingTextureDiscardUnusedMips != wantDiscardUnused)
            Texture.streamingTextureDiscardUnusedMips = wantDiscardUnused;
        _appliedStreamingOverrides = true;

        // Reconcile auto/override upload buffer, IO queue depth, and gameplay upload slice whenever no scene preset
        // load is boosting them (catches TarkovApplication's post-load finally block restoring Unity's boot-time 4 MB buffer).
        if (Volatile.Read(ref _activeSceneLoads) <= 0)
            SyncGameplayUploadSettings();
    }

    private static void CaptureInitialUploadConfigIfNeeded()
    {
        if (!_capturedInitialUploadConfig && Volatile.Read(ref _activeSceneLoads) <= 0)
        {
            _initialAsyncUploadBufferSize = QualitySettings.asyncUploadBufferSize;
            _initialMaxFileIORequests = QualitySettings.streamingMipmapsMaxFileIORequests;
            _capturedInitialUploadConfig = true;
        }
    }

    private static void SyncGameplayUploadSettings()
    {
        CaptureInitialUploadConfigIfNeeded();

        int uploadSlice = Settings.MipStreamingUploadTimeSliceMs.Value;
        if (QualitySettings.asyncUploadTimeSlice != uploadSlice)
            QualitySettings.asyncUploadTimeSlice = uploadSlice;

        int bufMb = MipStreamingMath.ComputeUploadBufferMb(
            SystemInfo.systemMemorySize,
            Settings.MipStreamingUploadBufferMb.Value);
        _activeTargetUploadBufferMb = bufMb;
        if (QualitySettings.asyncUploadBufferSize != bufMb)
            QualitySettings.asyncUploadBufferSize = bufMb;

        int ioCount = MipStreamingMath.ComputeMaxFileIoRequests(
            Settings.MipStreamingMaxIoRequests.Value);
        if (QualitySettings.streamingMipmapsMaxFileIORequests != ioCount)
            QualitySettings.streamingMipmapsMaxFileIORequests = ioCount;
    }

    private static void ApplyModernStreamingSettings(bool forceLog)
    {
        CaptureInitialUploadConfigIfNeeded();

        ReconcileMemoryBudgetOnly(forceBudgetWrite: true);

        int rpf = Settings.MipStreamingRenderersPerFrame.Value;
        if (QualitySettings.streamingMipmapsRenderersPerFrame != rpf)
            QualitySettings.streamingMipmapsRenderersPerFrame = rpf;

        bool shouldLog = forceLog || !_loggedActiveOnce;
        _loggedActiveOnce = true;

        if (shouldLog)
            LogActiveBudgetStatus(Time.unscaledTime);
    }

    private static void LogActiveBudgetStatus(float now)
    {
        _lastBudgetLogTime = now;
        _loggedActiveOnce = true;
        if (_log == null)
            return;

        float nonStreamMb = Texture.nonStreamingTextureMemory / 1048576f;
        float currentMb = Texture.currentTextureMemory / 1048576f;
        float desiredMb = Texture.desiredTextureMemory / 1048576f;
        string dxgiInfo = Settings.MipStreamingUseDxgiBudget.Value && Settings.MipStreamingMemoryBudgetMb.Value <= 0
            ? (_lastDxgiBudgetRejected
                ? $"ON (rejected {_lastDxgiLocalUsageMb:F0}/{_lastDxgiLocalBudgetMb:F0} MB, fallback)"
                : (_lastDxgiLocalBudgetMb > 0f
                    ? $"ON ({_lastDxgiLocalUsageMb:F0}/{_lastDxgiLocalBudgetMb:F0} MB)"
                    : "ON (unavailable)"))
            : "OFF";

        _log.LogInfo(
            $"[MipStreamingFix] Active: budget={QualitySettings.streamingMipmapsMemoryBudget:F0} MB (VRAM={SystemInfo.graphicsMemorySize} MB, " +
            $"nonStream={nonStreamMb:F0} MB, totalTexCur/Des={currentMb:F0}/{desiredMb:F0} MB, vanillaMap={_vanillaBudgetMb:F0} MB, dxgi={dxgiInfo}), " +
            $"maxRed={QualitySettings.streamingMipmapsMaxLevelReduction}, discardUnused={Texture.streamingTextureDiscardUnusedMips}, rpf={QualitySettings.streamingMipmapsRenderersPerFrame}, " +
            $"uploadSlice={QualitySettings.asyncUploadTimeSlice} ms, uploadBuf={QualitySettings.asyncUploadBufferSize} MB, maxIO={QualitySettings.streamingMipmapsMaxFileIORequests}.");
    }

    private static void RestoreVanillaUploadSettings()
    {
        QualitySettings.asyncUploadTimeSlice = VanillaAsyncUploadTimeSliceMs;
        GraphicsSettingsGroup? group = Singleton<SettingsManager>.Instantiated
            ? Singleton<SettingsManager>.Instance?.Graphics?.Settings
            : null;
        if (group != null)
        {
            QualitySettings.asyncUploadBufferSize = group.MipStreamingBufferSize.Value;
            QualitySettings.streamingMipmapsMaxFileIORequests = group.MipStreamingIOCount.Value;
        }
        else if (_capturedInitialUploadConfig)
        {
            QualitySettings.asyncUploadBufferSize = _initialAsyncUploadBufferSize;
            QualitySettings.streamingMipmapsMaxFileIORequests = _initialMaxFileIORequests;
        }
    }

    private static void RestoreVanillaStreamingSettings()
    {
        _loggedActiveOnce = false;
        _lastBudgetLogTime = -BudgetStatusLogIntervalSec;
        _loggedDxgiRejected = false;
        _lastDxgiBudgetRejected = false;
        _hasAppliedCameraBias = false;
        _hasAppliedBudget = false;
        _lastAppliedBudgetMb = 0f;
        _prevExternalNonTexVramMb = 0f;
        _lastConfirmedExternalNonTexMb = 0f;
        _lastExternalNonTexSampleTime = -10f;
        _hasPrevExternalNonTexVram = false;
        if (Volatile.Read(ref _activeIconRenderCount) <= 0)
            _suppressedIconBiasDeltaCount = 0;
        try
        {
            if (QualitySettings.streamingMipmapsActive)
            {
                QualitySettings.streamingMipmapsMemoryBudget = _vanillaBudgetMb;
                QualitySettings.streamingMipmapsMaxLevelReduction = _vanillaMaxLevelReduction;
                Texture.streamingTextureDiscardUnusedMips = true;
            }

            QualitySettings.streamingMipmapsRenderersPerFrame = VanillaRenderersPerFrame;
            _activeTargetUploadBufferMb = 64;
            if (Volatile.Read(ref _activeSceneLoads) <= 0)
            {
                RestoreVanillaUploadSettings();
            }

            SyncTrackedWeaponPreviewControllers(active: false);

            if (CameraManager.Exist && CameraManager.Instance != null)
            {
                CameraManager cm = CameraManager.Instance;
                int quality = GetCurrentTextureQuality();
                if (cm._streamingController != null)
                {
                    if (cm._sSAA != null)
                    {
                        cm.method_3();
                    }
                    else
                    {
                        cm._streamingController.streamingMipmapBias =
                            GraphicsSettingsGroup.TextureQualityToMipBias(quality);
                    }
                }

                OpticCameraManager? opticMgr = cm.OpticCameraManager;
                if (opticMgr != null && opticMgr._streamingController != null)
                {
                    opticMgr._streamingController.streamingMipmapBias =
                        GraphicsSettingsGroup.TextureQualityToMipBias(quality);
                }
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[MipStreamingFix] RestoreVanillaStreamingSettings warning: {ex.Message}");
        }
    }

    private static void EvaluateCameraUpscalerState(CameraManager cm, out bool upscalerActive, out float scaleRatio)
    {
        upscalerActive = false;
        scaleRatio = 1f;

        SSAA? ssaa = cm._sSAA;
        if (ssaa == null)
            return;

        // Prefer SSAA.GetCurrentSSRatio() (reads SSAA._currentSSRatio updated synchronously in Switch)
        // because SSAAImpl._currentRT (returned by GetInputWidth) resizes on the next render.
        float ssRatio = ssaa.GetCurrentSSRatio();
        bool hasDownscaleRatio = ssRatio > 0.05f && ssRatio < 0.999f;

        bool wrapperActive = ssaa.UsesDLSSUpscaler()
            || ssaa.UsesFSRUpscaler()
            || ssaa.UsesFSR2Upscaler()
            || ssaa.UsesFSR3Upscaler();

        // SSAAImpl creates DLSS/FSR/FSR2/FSR3 wrappers lazily on first render and transitions
        // CurrentState to UPSCALE on OnPostRender; treat an enabled, non-failed upscaler with a
        // sub-native SS ratio as active immediately so initial enable & mid-raid switches never drop bias.
        bool pendingUpscalerEnabled = false;
        if (!wrapperActive && hasDownscaleRatio)
        {
            SSAAImpl? impl = cm._ssaaImpl;
            if (impl != null)
            {
                bool dlssOn = impl.EnableDLSS && (_ssaaFailedDlssRef == null || !_ssaaFailedDlssRef(impl));
                bool fsrOn = impl.EnableFSR && (_ssaaFailedFsrRef == null || !_ssaaFailedFsrRef(impl));
                bool fsr2On = impl.EnableFSR2 && (_ssaaFailedFsr2Ref == null || !_ssaaFailedFsr2Ref(impl));
                bool fsr3On = impl.EnableFSR3 && (_ssaaFailedFsr3Ref == null || !_ssaaFailedFsr3Ref(impl));
                pendingUpscalerEnabled = dlssOn || fsrOn || fsr2On || fsr3On;
            }
        }

        upscalerActive = wrapperActive || pendingUpscalerEnabled;
        if (!upscalerActive)
            return;

        if (hasDownscaleRatio)
        {
            scaleRatio = ssRatio;
        }
        else
        {
            int inputW = ssaa.GetInputWidth();
            int outputW = ssaa.GetOutputWidth();
            if (inputW > 0 && outputW > 0 && inputW < outputW)
                scaleRatio = (float)inputW / outputW;
        }
    }

    private static void SyncAllCameraBiases()
    {
        SyncCameraBiasesInternal(forceWrite: true);
    }

    private static void SyncCameraBiasesIfChanged()
    {
        SyncCameraBiasesInternal(forceWrite: false);
    }

    private static void SyncCameraBiasesInternal(bool forceWrite)
    {
        if (!CameraManager.Exist || CameraManager.Instance == null)
        {
            _hasAppliedCameraBias = false;
            return;
        }

        CameraManager cm = CameraManager.Instance;
        StreamingController? mainCtrl = cm._streamingController;
        StreamingController? opticCtrl = cm.OpticCameraManager?._streamingController;
        int mainCtrlId = mainCtrl != null ? mainCtrl.GetInstanceID() : 0;
        int opticCtrlId = opticCtrl != null ? opticCtrl.GetInstanceID() : 0;

        int quality = GetCurrentTextureQuality();
        bool sdMode = GraphicsSettingsController.ApplySDModeOnRuntime;
        EvaluateCameraUpscalerState(cm, out bool upscalerActive, out float scaleRatio);
        float mainOffset = Settings.MainCameraMipBiasOffset.Value;
        float opticOffset = Settings.OpticCameraMipBiasOffset.Value;

        if (!forceWrite
            && _hasAppliedCameraBias
            && mainCtrlId == _lastBiasMainCamCtrlId
            && opticCtrlId == _lastBiasOpticCamCtrlId
            && quality == _lastBiasQuality
            && sdMode == _lastBiasSdMode
            && upscalerActive == _lastBiasUpscalerActive
            && Math.Abs(scaleRatio - _lastBiasScaleRatio) <= 1e-4f
            && Math.Abs(mainOffset - _lastBiasMainOffset) <= 1e-4f
            && Math.Abs(opticOffset - _lastBiasOpticOffset) <= 1e-4f)
        {
            return;
        }

        if (mainCtrl != null)
        {
            mainCtrl.streamingMipmapBias = MipStreamingMath.ComputeCameraStreamingBias(
                quality, sdMode, upscalerActive, scaleRatio, mainOffset);
        }

        // BaseOpticCamera renders 1:1 into SSAAOpticCurrent with no DLSS/FSR upscaler;
        // never apply the main camera's negative upscaler bias to the optic camera.
        if (opticCtrl != null)
        {
            opticCtrl.streamingMipmapBias = MipStreamingMath.ComputeCameraStreamingBias(
                quality, sdMode, upscalerActive: false, upscalerScaleRatio: 1f, opticOffset);
        }

        _hasAppliedCameraBias = true;
        _lastBiasMainCamCtrlId = mainCtrlId;
        _lastBiasOpticCamCtrlId = opticCtrlId;
        _lastBiasQuality = quality;
        _lastBiasSdMode = sdMode;
        _lastBiasUpscalerActive = upscalerActive;
        _lastBiasScaleRatio = scaleRatio;
        _lastBiasMainOffset = mainOffset;
        _lastBiasOpticOffset = opticOffset;
    }

    private static void TrackWeaponPreviewController(StreamingController sc)
    {
        for (int i = TrackedWeaponPreviewControllers.Count - 1; i >= 0; i--)
        {
            if (!TrackedWeaponPreviewControllers[i].TryGetTarget(out StreamingController? existing) || existing == null)
            {
                TrackedWeaponPreviewControllers.RemoveAt(i);
            }
            else if (ReferenceEquals(existing, sc))
            {
                return;
            }
        }
        TrackedWeaponPreviewControllers.Add(new WeakReference<StreamingController>(sc));
    }

    private static void SyncTrackedWeaponPreviewControllers(bool active)
    {
        float bias = active ? -0.5f : 0f;
        for (int i = TrackedWeaponPreviewControllers.Count - 1; i >= 0; i--)
        {
            if (!TrackedWeaponPreviewControllers[i].TryGetTarget(out StreamingController? sc) || sc == null)
            {
                TrackedWeaponPreviewControllers.RemoveAt(i);
                continue;
            }
            sc.streamingMipmapBias = bias;
        }
    }

    private static void PruneTrackedWeaponPreviewControllers()
    {
        for (int i = TrackedWeaponPreviewControllers.Count - 1; i >= 0; i--)
        {
            if (!TrackedWeaponPreviewControllers[i].TryGetTarget(out StreamingController? sc) || sc == null)
                TrackedWeaponPreviewControllers.RemoveAt(i);
        }
    }

    // -------------------------------------------------------------------------
    // Refcounted Texture2D Mip-0 Pinner (Icon renders + 1P Weapon/Hands)
    // -------------------------------------------------------------------------

    private static PinnedTextureEntry CreatePinnedEntry(Texture2D tex)
    {
        bool priorLoadAllMips = _getLoadAllMips != null && _getLoadAllMips(tex);
        int priorRequestedMip = tex.requestedMipmapLevel;
        int priorMinimumMip = tex.minimumMipmapLevel;
        return new PinnedTextureEntry(tex, priorLoadAllMips, priorRequestedMip, priorMinimumMip);
    }

    private static void ApplyPinState(Texture2D tex)
    {
        if (tex == null)
            return;

        // Level 0 can never load while a global mipmap limit is in force, so pins target the active limit.
        int targetMip = GetPinTargetMip(tex);

        if (_setLoadAllMips != null)
        {
            // loadAllMips alone forces activeMipmapLimit and exempts the texture from budget reduction
            // in TextureStreamingCombineDesiredMipLevels (0x669600) / ReduceToBudget (0x6699F0),
            // avoiding touching minimumMipmapLevel and saving a redundant COW update.
            _setLoadAllMips(tex, true);
            tex.requestedMipmapLevel = targetMip;
        }
        else
        {
            tex.requestedMipmapLevel = targetMip;
            tex.minimumMipmapLevel = targetMip;
        }
    }

    private static void RestorePinState(Texture2D tex, PinnedTextureEntry entry)
    {
        if (tex == null)
            return;

        if (_setLoadAllMips != null)
        {
            _setLoadAllMips(tex, entry.PriorLoadAllMips);
            if (entry.PriorRequestedMip >= 0)
                tex.requestedMipmapLevel = entry.PriorRequestedMip;
            else
                tex.ClearRequestedMipmapLevel();
            return;
        }

        if (entry.PriorRequestedMip >= 0)
            tex.requestedMipmapLevel = entry.PriorRequestedMip;
        else
            tex.ClearRequestedMipmapLevel();

        // Unity 2022.3 stores 8 (not -1) as the cleared minimumMipmapLevel sentinel.
        if (!MipStreamingMath.IsMinimumMipmapLevelCleared(entry.PriorMinimumMip))
            tex.minimumMipmapLevel = entry.PriorMinimumMip;
        else
            tex.ClearMinimumMipmapLevel();
    }

    private static void PinTextureForIcon(Texture2D tex, IconPinContext ctx)
    {
        int id = tex.GetInstanceID();
        if (id == 0)
            return;

        if (!PinnedTextures.TryGetValue(id, out PinnedTextureEntry? entry))
        {
            ReleaseGpuDrivenRequestForId(id);
            entry = CreatePinnedEntry(tex);
            PinnedTextures[id] = entry;
        }
        else
        {
            entry.Texture = tex;
        }

        bool wasPinned = (entry.IconRefs + entry.FirstPersonRefs) > 0;
        entry.IconRefs++;
        ctx.Textures.Add((id, tex));
        if (!wasPinned)
            ApplyPinState(tex);
    }

    private static void ReleaseIconPinContext(IconPinContext? ctx)
    {
        if (ctx == null || ctx.Released)
            return;
        ctx.Released = true;

        for (int i = 0; i < ctx.Textures.Count; i++)
        {
            (int id, Texture2D tex) = ctx.Textures[i];
            if (!PinnedTextures.TryGetValue(id, out PinnedTextureEntry? entry))
                continue;

            if (entry.IconRefs > 0)
                entry.IconRefs--;

            if (entry.IconRefs <= 0 && entry.FirstPersonRefs <= 0)
            {
                PinnedTextures.Remove(id);
                if (tex != null)
                    RestorePinState(tex, entry);
                else if (entry.Texture != null)
                    RestorePinState(entry.Texture, entry);
            }
        }

        ctx.Textures.Clear();
    }

    private static void CollectStreamingTextures(
        GameObject? root,
        bool includeInactive,
        HashSet<int> seenIds,
        Action<Texture2D> onFound)
    {
        if (root == null)
            return;

        try
        {
            ScratchRenderers.Clear();
            root.GetComponentsInChildren(includeInactive, ScratchRenderers);

            for (int r = 0; r < ScratchRenderers.Count; r++)
            {
                Renderer renderer = ScratchRenderers[r];
                if (renderer == null)
                    continue;

                ScratchMaterials.Clear();
                renderer.GetSharedMaterials(ScratchMaterials);

                for (int m = 0; m < ScratchMaterials.Count; m++)
                {
                    Material mat = ScratchMaterials[m];
                    if (mat == null)
                        continue;

                    ScratchPropIds.Clear();
                    mat.GetTexturePropertyNameIDs(ScratchPropIds);

                    for (int p = 0; p < ScratchPropIds.Count; p++)
                    {
                        Texture? raw = mat.GetTexture(ScratchPropIds[p]);
                        if (raw == null || raw.dimension != TextureDimension.Tex2D || raw is not Texture2D tex2d)
                            continue;
                        if (!tex2d.streamingMipmaps || tex2d.mipmapCount <= 1)
                            continue;

                        int id = tex2d.GetInstanceID();
                        if (id != 0 && seenIds.Add(id))
                            onFound(tex2d);
                    }
                }
            }
        }
        finally
        {
            ScratchRenderers.Clear();
            ScratchMaterials.Clear();
            ScratchPropIds.Clear();
        }
    }

    private static void RefreshFirstPersonWeaponPins(Player player, GameObject? handsRoot)
    {
        PlayerBody? body = player.PlayerBody;

        try
        {
            NextFirstPersonTexIds.Clear();
            ScratchNewFirstPersonTextures.Clear();

            // includeInactive: true captures alternate optics, backup sights, folded/toggled attachments, and LOD children immediately.
            if (handsRoot != null)
            {
                CollectStreamingTextures(handsRoot, includeInactive: true, NextFirstPersonTexIds, static tex =>
                {
                    ScratchNewFirstPersonTextures.Add(tex);
                });
            }

            if (body != null)
            {
                if (body.BodySkins != null
                    && body.BodySkins.TryGetValue(EBodyModelPart.Hands, out LoddedSkin? handsSkin)
                    && handsSkin != null)
                {
                    CollectStreamingTextures(handsSkin.gameObject, includeInactive: true, NextFirstPersonTexIds, static tex =>
                    {
                        ScratchNewFirstPersonTextures.Add(tex);
                    });
                }

                if (body._watches != null)
                {
                    CollectStreamingTextures(body._watches.gameObject, includeInactive: true, NextFirstPersonTexIds, static tex =>
                    {
                        ScratchNewFirstPersonTextures.Add(tex);
                    });
                }
            }

            // Unpin textures no longer on the local player's active 1P weapon/hands.
            ScratchRemoveIds.Clear();
            foreach (int id in CurrentFirstPersonTexIds)
            {
                if (!NextFirstPersonTexIds.Contains(id))
                    ScratchRemoveIds.Add(id);
            }

            for (int i = 0; i < ScratchRemoveIds.Count; i++)
            {
                int id = ScratchRemoveIds[i];
                CurrentFirstPersonTexIds.Remove(id);
                if (!PinnedTextures.TryGetValue(id, out PinnedTextureEntry? entry))
                    continue;

                if (entry.FirstPersonRefs > 0)
                    entry.FirstPersonRefs--;

                if (entry.IconRefs <= 0 && entry.FirstPersonRefs <= 0)
                {
                    PinnedTextures.Remove(id);
                    if (entry.Texture != null)
                        RestorePinState(entry.Texture, entry);
                }
            }

            // Pin newly equipped textures.
            for (int i = 0; i < ScratchNewFirstPersonTextures.Count; i++)
            {
                Texture2D tex = ScratchNewFirstPersonTextures[i];
                if (tex == null)
                    continue;

                int id = tex.GetInstanceID();
                if (id == 0 || !CurrentFirstPersonTexIds.Add(id))
                    continue;

                if (!PinnedTextures.TryGetValue(id, out PinnedTextureEntry? entry))
                {
                    ReleaseGpuDrivenRequestForId(id);
                    entry = CreatePinnedEntry(tex);
                    PinnedTextures[id] = entry;
                }
                else
                {
                    entry.Texture = tex;
                }

                bool wasPinned = (entry.IconRefs + entry.FirstPersonRefs) > 0;
                entry.FirstPersonRefs++;
                if (!wasPinned)
                    ApplyPinState(tex);
            }
        }
        finally
        {
            ScratchRemoveIds.Clear();
            ScratchNewFirstPersonTextures.Clear();
            NextFirstPersonTexIds.Clear();
        }
    }

    private static void ReleaseAllFirstPersonPins()
    {
        if (CurrentFirstPersonTexIds.Count == 0)
            return;

        try
        {
            ScratchRemoveIds.Clear();
            foreach (int id in CurrentFirstPersonTexIds)
                ScratchRemoveIds.Add(id);
            CurrentFirstPersonTexIds.Clear();

            for (int i = 0; i < ScratchRemoveIds.Count; i++)
            {
                int id = ScratchRemoveIds[i];
                if (!PinnedTextures.TryGetValue(id, out PinnedTextureEntry? entry))
                    continue;

                entry.FirstPersonRefs = 0;
                if (entry.IconRefs <= 0)
                {
                    PinnedTextures.Remove(id);
                    if (entry.Texture != null)
                        RestorePinState(entry.Texture, entry);
                }
            }
        }
        finally
        {
            ScratchRemoveIds.Clear();
        }
    }

    private static void ReleaseAllPinsUnconditionally()
    {
        CurrentFirstPersonTexIds.Clear();
        foreach (KeyValuePair<int, PinnedTextureEntry> kv in PinnedTextures)
        {
            if (kv.Value.Texture != null)
                RestorePinState(kv.Value.Texture, kv.Value);
        }
        PinnedTextures.Clear();
    }

    private static void PruneDestroyedPinnedTextures()
    {
        try
        {
            ScratchRemoveIds.Clear();
            foreach (KeyValuePair<int, PinnedTextureEntry> kv in PinnedTextures)
            {
                if (kv.Value.Texture == null)
                    ScratchRemoveIds.Add(kv.Key);
            }
            for (int i = 0; i < ScratchRemoveIds.Count; i++)
                PinnedTextures.Remove(ScratchRemoveIds[i]);
        }
        finally
        {
            ScratchRemoveIds.Clear();
        }
    }

    // -------------------------------------------------------------------------
    // GPU-Driven Renderer Mip Driver (GPUInstancer / WindowsManager / Impostors)
    // -------------------------------------------------------------------------

    private static void RestoreGpuDrivenEntry(GpuDrivenTextureEntry entry)
    {
        Texture2D tex = entry.Texture;
        if (tex == null)
            return;

        if (!MipStreamingMath.IsMinimumMipmapLevelCleared(entry.PriorMinimumMip))
            tex.minimumMipmapLevel = entry.PriorMinimumMip;
        else
            tex.ClearMinimumMipmapLevel();
    }

    private static void ReleaseGpuDrivenRequestForId(int texId)
    {
        if (GpuDrivenManagedTextures.TryGetValue(texId, out GpuDrivenTextureEntry? entry))
        {
            GpuDrivenManagedTextures.Remove(texId);
            RestoreGpuDrivenEntry(entry);
        }
    }

    private static void ReleaseAllGpuDrivenRequests()
    {
        if (GpuDrivenManagedTextures.Count == 0)
            return;

        try
        {
            foreach (KeyValuePair<int, GpuDrivenTextureEntry> kv in GpuDrivenManagedTextures)
            {
                RestoreGpuDrivenEntry(kv.Value);
            }
        }
        finally
        {
            GpuDrivenManagedTextures.Clear();
        }
    }

    private static void RecordGpuDrivenCandidate(Texture? raw, float distM)
    {
        if (!float.IsFinite(distM))
            return;
        if (raw == null || raw.dimension != TextureDimension.Tex2D || raw is not Texture2D tex)
            return;
        if (!tex.streamingMipmaps || tex.mipmapCount <= 1)
            return;

        int id = tex.GetInstanceID();
        if (id == 0)
            return;

        if (ScratchGpuDrivenCandidates.TryGetValue(id, out var existing))
        {
            if (distM < existing.MinDist)
                ScratchGpuDrivenCandidates[id] = (tex, distM);
        }
        else
        {
            ScratchGpuDrivenCandidates[id] = (tex, distM);
        }
    }

    private static void CollectGpuDrivenMaterialTextures(Material? mat, float distM)
    {
        if (mat == null)
            return;

        ScratchPropIds.Clear();
        mat.GetTexturePropertyNameIDs(ScratchPropIds);
        for (int i = 0; i < ScratchPropIds.Count; i++)
        {
            RecordGpuDrivenCandidate(mat.GetTexture(ScratchPropIds[i]), distM);
        }
        ScratchPropIds.Clear();
    }

    private static void CollectQuadTreeTextureIds(HashSet<int> dest)
    {
        // Never call blocking Monitor.Enter(TextureQuadTree._treesLock) on the Unity Main Thread:
        // when EngineFixes was disabled during raid load, vanilla TextureQuadTree.WorkThread holds
        // _treesLock continuously while sleeping 10+ ms per visible tree (~5-15 s/pass on Streets)
        // and can starve a blocking waiter for 80+ seconds across consecutive passes.
        bool lockTaken = false;
        object? treesLock = TextureQuadTree._treesLock;
        if (treesLock != null && TextureQuadTree._trees != null)
        {
            try
            {
                Monitor.TryEnter(treesLock, 0, ref lockTaken);
                if (lockTaken)
                {
                    CachedQuadTreeTexIds.Clear();
                    foreach (TextureQuadTree tree in TextureQuadTree._trees)
                    {
                        if (tree != null && tree._texture != null)
                        {
                            int tid = tree._texture.GetInstanceID();
                            if (tid != 0)
                            {
                                dest.Add(tid);
                                CachedQuadTreeTexIds.Add(tid);
                            }
                        }
                    }
                    return;
                }
            }
            finally
            {
                if (lockTaken)
                    Monitor.Exit(treesLock);
            }
        }

        // Contended (vanilla worker holding _treesLock during sleep, or brief overlap with our worker):
        // read StaticDeferredDecalRenderer's main-thread-owned dictionary lock-free and union the last
        // uncontended snapshot so decal textures stay excluded with zero main-thread blocking.
        try
        {
            StaticDeferredDecalRenderer? decalRenderer = StaticDeferredDecalRenderer.Instance;
            if (decalRenderer != null)
            {
                Dictionary<Texture2D, TextureQuadTree>? decalTrees = decalRenderer._texturesQuadTrees;
                if (decalTrees != null)
                {
                    foreach (KeyValuePair<Texture2D, TextureQuadTree> kv in decalTrees)
                    {
                        if (kv.Key != null)
                        {
                            int tid = kv.Key.GetInstanceID();
                            if (tid != 0)
                                dest.Add(tid);
                        }
                    }
                }
            }
        }
        catch { }

        if (CachedQuadTreeTexIds.Count > 0)
        {
            foreach (int tid in CachedQuadTreeTexIds)
                dest.Add(tid);
        }
    }

    private static void RefreshGpuDrivenMipRequests()
    {
        try
        {
            ScratchGpuDrivenCandidates.Clear();
            ScratchQuadTreeTexIds.Clear();
            ScratchRemoveIds.Clear();

            // Never compete with TextureQuadTree-owned decal textures.
            CollectQuadTreeTextureIds(ScratchQuadTreeTexIds);

            Camera? mainCam = CameraManager.Exist && CameraManager.Instance != null
                ? CameraManager.Instance.Camera
                : Camera.main;
            bool hasCam = mainCam != null;
            Vector3 camPos = hasCam ? mainCam!.transform.position : Vector3.zero;

            // 1. GPUInstancer (grass, foliage, rocks, scattered props drawn via DrawMeshInstancedIndirect)
            try
            {
                List<GPUInstancerManager>? managers = GPUInstancerManager.activeManagerList;
                if (managers != null)
                {
                    for (int i = 0; i < managers.Count; i++)
                    {
                        try
                        {
                            GPUInstancerManager mgr = managers[i];
                            if (mgr == null || !mgr.isActiveAndEnabled)
                                continue;

                            GPUInstancerTerrainManager? tm = mgr as GPUInstancerTerrainManager;
                            if (tm != null && tm._terrain == null)
                                continue;

                            if (mgr.isCulled)
                                continue;

                            float mgrDist = 0f;
                            if (hasCam && tm != null)
                            {
                                Terrain? terrain = tm._terrain;
                                if (terrain != null && terrain.terrainData != null)
                                {
                                    Bounds tb = terrain.terrainData.bounds;
                                    tb.center += terrain.GetPosition();
                                    mgrDist = Mathf.Sqrt(tb.SqrDistance(camPos));
                                }
                            }
                            // Non-terrain GPUInstancerManagers use a 10 km camera-centered instancingBounds,
                            // so distM = 0f (full detail) is intentional.

                            List<GPUInstancerRuntimeData>? rds = mgr.runtimeDataList;
                            if (rds == null)
                                continue;

                            for (int r = 0; r < rds.Count; r++)
                            {
                                GPUInstancerRuntimeData rd = rds[r];
                                if (rd == null || rd.instanceCount <= 0)
                                    continue;

                                if (rd.instanceLODs != null)
                                {
                                    for (int l = 0; l < rd.instanceLODs.Count; l++)
                                    {
                                        GPUInstancerPrototypeLOD lod = rd.instanceLODs[l];
                                        if (lod?.renderers == null)
                                            continue;

                                        for (int k = 0; k < lod.renderers.Count; k++)
                                        {
                                            List<Material>? mats = lod.renderers[k]?.materials;
                                            if (mats == null)
                                                continue;

                                            for (int m = 0; m < mats.Count; m++)
                                                CollectGpuDrivenMaterialTextures(mats[m], mgrDist);
                                        }
                                    }
                                }

                                CollectGpuDrivenMaterialTextures(rd.shadowCasterMaterial, mgrDist);

                                if (rd.prototype is GPUInstancerDetailPrototype dp)
                                {
                                    RecordGpuDrivenCandidate(dp.prototypeTexture, mgrDist);
                                    RecordGpuDrivenCandidate(dp.bumpMap, mgrDist);
                                }

                                GPUInstancerBillboard? bb = rd.prototype?.billboard;
                                if (bb != null)
                                {
                                    RecordGpuDrivenCandidate(bb.albedoAtlasTexture, mgrDist);
                                    RecordGpuDrivenCandidate(bb.normalAtlasTexture, mgrDist);
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            // 2. WindowsManager (building glass drawn via DrawProceduralIndirect)
            try
            {
                if (WindowsManager.InstanceIsActive() && WindowsManager.Instance != null)
                {
                    WindowsManager wm = WindowsManager.Instance;
                    CollectGpuDrivenMaterialTextures(wm.WindowsMaterial, 0f);

                    if (wm._commandBuffers != null)
                    {
                        foreach (KeyValuePair<int, WindowsManagerUtilities.CameraRenderData> kv in wm._commandBuffers)
                        {
                            if (kv.Value != null)
                                CollectGpuDrivenMaterialTextures(kv.Value.WindowsMaterial, 0f);
                        }
                    }

                    if (wm._requiredTexturesList != null)
                    {
                        for (int i = 0; i < wm._requiredTexturesList.Count; i++)
                            RecordGpuDrivenCandidate(wm._requiredTexturesList[i], 0f);
                    }
                }
            }
            catch { }

            // 3. ImpostorsRenderer (distant trees/buildings drawn via CommandBuffer.DrawMeshInstancedIndirect)
            try
            {
                if (MonoBehaviourSingleton<ImpostorsRenderer>.Instantiated)
                {
                    ImpostorsRenderer imp = MonoBehaviourSingleton<ImpostorsRenderer>.Instance;
                    if (imp != null)
                    {
                        CollectGpuDrivenMaterialTextures(imp._drawInstance?._materialLoader?.Material, MipStreamingMath.GpuDrivenImpostorDistM);
                        CollectGpuDrivenMaterialTextures(imp._impostorsArray?.ArrayMaterial, MipStreamingMath.GpuDrivenImpostorDistM);
                    }
                }
            }
            catch { }

            int pass = unchecked(++_gpuDrivenPassCounter);
            int quality = GetCurrentTextureQuality();
            bool sdMode = GraphicsSettingsController.ApplySDModeOnRuntime;
            bool lowHeadroom = _isLowHeadroom;
            int maxLevelReduction = QualitySettings.streamingMipmapsMaxLevelReduction;

            foreach (KeyValuePair<int, (Texture2D Tex, float MinDist)> kv in ScratchGpuDrivenCandidates)
            {
                int id = kv.Key;
                Texture2D tex = kv.Value.Tex;
                float minDist = kv.Value.MinDist;

                if (tex == null || PinnedTextures.ContainsKey(id) || ScratchQuadTreeTexIds.Contains(id))
                    continue;

                int targetMip = MipStreamingMath.ComputeGpuDrivenTargetMip(
                    quality,
                    sdMode,
                    minDist,
                    MipStreamingMath.GpuDrivenFullDetailDistM,
                    MipStreamingMath.GpuDrivenHalfDetailDistM,
                    tex.mipmapCount,
                    lowHeadroom,
                    maxLevelReduction,
                    tex.activeMipmapLimit,
                    out bool shouldClear);

                if (shouldClear)
                    continue;

                if (GpuDrivenManagedTextures.TryGetValue(id, out GpuDrivenTextureEntry? entry))
                {
                    entry.Texture = tex;
                    entry.SeenPass = pass;
                    if (entry.LastTargetMip != targetMip || tex.minimumMipmapLevel != entry.LastAppliedMip)
                    {
                        tex.minimumMipmapLevel = targetMip;
                        entry.LastTargetMip = targetMip;
                        entry.LastAppliedMip = tex.minimumMipmapLevel;
                    }
                }
                else
                {
                    // Never hijack a texture already explicitly requested/pinned by another system,
                    // or already clamped sharper via minimumMipmapLevel.
                    int priorMin = tex.minimumMipmapLevel;
                    bool alreadyExplicit = tex.requestedMipmapLevel >= 0
                        || (_getLoadAllMips != null && _getLoadAllMips(tex))
                        || (!MipStreamingMath.IsMinimumMipmapLevelCleared(priorMin) && priorMin <= targetMip);

                    // Adopt only blind textures whose Unity desiredMipmapLevel is blurrier than targetMip.
                    // Drive via minimumMipmapLevel (leaving requestedMipmapLevel == -1) so shared close
                    // standard MeshRenderers still compute min(calculatedMip, minimumMipmapLevel) == 0.
                    if (!alreadyExplicit && tex.desiredMipmapLevel > targetMip)
                    {
                        tex.minimumMipmapLevel = targetMip;
                        int appliedMip = tex.minimumMipmapLevel;
                        GpuDrivenManagedTextures[id] = new GpuDrivenTextureEntry(tex, priorMin, targetMip, appliedMip, pass);
                    }
                }
            }

            foreach (KeyValuePair<int, GpuDrivenTextureEntry> kv in GpuDrivenManagedTextures)
            {
                int id = kv.Key;
                GpuDrivenTextureEntry entry = kv.Value;
                if (entry.SeenPass != pass
                    || entry.Texture == null
                    || PinnedTextures.ContainsKey(id)
                    || ScratchQuadTreeTexIds.Contains(id))
                {
                    ScratchRemoveIds.Add(id);
                }
            }

            for (int i = 0; i < ScratchRemoveIds.Count; i++)
            {
                int id = ScratchRemoveIds[i];
                if (GpuDrivenManagedTextures.TryGetValue(id, out GpuDrivenTextureEntry? entry))
                {
                    GpuDrivenManagedTextures.Remove(id);
                    if (!PinnedTextures.ContainsKey(id))
                        RestoreGpuDrivenEntry(entry);
                }
            }
        }
        finally
        {
            ScratchGpuDrivenCandidates.Clear();
            ScratchQuadTreeTexIds.Clear();
            ScratchRemoveIds.Clear();
            ScratchPropIds.Clear();
        }
    }

    private static async Task<bool> WaitForPinnedTexturesAsync(IconPinContext ctx, int maxFrames)
    {
        if (ctx.Textures.Count == 0)
            return true;

        int frames = 0;
        while (frames < maxFrames)
        {
            if (ctx.Released || !RuntimeGate.GateFixMipStreaming || !QualitySettings.streamingMipmapsActive)
                return false;

            bool allLoaded = true;
            for (int i = 0; i < ctx.Textures.Count; i++)
            {
                Texture2D tex = ctx.Textures[i].Texture;
                if (tex == null || !tex.streamingMipmaps || tex.mipmapCount <= 1)
                    continue;
                int targetLoaded = Math.Max(0, tex.activeMipmapLimit);
                if (tex.loadedMipmapLevel > targetLoaded && !tex.IsRequestedMipmapLevelLoaded())
                {
                    allLoaded = false;
                    break;
                }
            }

            if (allLoaded)
                return true;

            frames++;
            await Task.Yield();
        }

        if (Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value)
        {
            _log?.LogWarning($"[MipStreamingFix] Icon Mip-0 wait timed out after {maxFrames} frames ({ctx.Textures.Count} textures).");
        }
        return false;
    }

    // -------------------------------------------------------------------------
    // Texture Quality As Mipmap Limit
    // -------------------------------------------------------------------------

    /// <summary>
    /// True when the "texture quality as mipmap limit" mode should own QualitySettings.globalTextureMipmapLimit:
    /// MipStreaming is active, the feature gates are on and neither the toggle nor its target failed.
    /// </summary>
    private static bool WantMipLimitMode(bool streamingActive)
    {
        return streamingActive
            && !RuntimeGate.IsHeadless
            && RuntimeGate.GateFixMipStreaming
            && Settings.MipLimitFromTextureQuality.Value
            && !RuntimeGate.IsFailed(Settings.MipLimitFromTextureQuality)
            && !RuntimeGate.IsUnavailable(Settings.MipLimitFromTextureQuality);
    }

    /// <summary>
    /// Mip level a pin must request: the texture's active mipmap limit while this system owns the global
    /// limit (level 0 can never load then), otherwise 0 exactly as before the mode existed.
    /// </summary>
    private static int GetPinTargetMip(Texture2D tex)
    {
        return MipStreamingMath.ComputePinTargetMip(_mipLimitOwned ? tex.activeMipmapLimit : 0, tex.mipmapCount);
    }

    /// <summary>
    /// Brings QualitySettings.globalTextureMipmapLimit in line with the mode. EFT forces it to 0 whenever
    /// MipStreaming is on; with the mode on it is set to TextureQualityToMipBias(quality) instead. The camera,
    /// decal and GPU-driven quality terms stay as they are: requestedMipmapLevel is absolute and the limit is
    /// only a floor, so for streamed textures the result is unchanged and the limit shrinks the textures that
    /// do not stream. Turning the mode off, or disabling the fix, restores 0 while streaming is active.
    /// </summary>
    private static void ReconcileMipLimit(bool streamingActive, int quality)
    {
        try
        {
            if (WantMipLimitMode(streamingActive))
            {
                int limit = GraphicsSettingsGroup.TextureQualityToMipBias(quality);
                bool changed = !_mipLimitOwned || _ownedMipLimit != limit;
                _mipLimitOwned = true;
                _ownedMipLimit = limit;
                if (limit > 0)
                    _mipLimitEverOwned = true;
                if (QualitySettings.globalTextureMipmapLimit != limit)
                    QualitySettings.globalTextureMipmapLimit = limit;
                if (changed)
                {
                    if (Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value)
                    {
                        _log?.LogInfo($"[MipStreamingFix] Texture quality {quality} applied as mipmap limit {limit} "
                            + $"(nonStream={Texture.nonStreamingTextureMemory / (1024UL * 1024UL)} MB at apply time).");
                    }

                    OnMipLimitModeChanged();
                }
                return;
            }

            RestoreOwnedMipLimit(streamingActive);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.MipLimitFromTextureQuality, ex, nameof(ReconcileMipLimit));
        }
    }

    /// <summary>
    /// Gives the global mipmap limit back to EFT: 0 while streaming is active (EFT's own value for streaming),
    /// untouched otherwise because EFT's ChangeTexturesQuality applies its streaming-off limit itself.
    /// </summary>
    private static void RestoreOwnedMipLimit(bool streamingActive)
    {
        if (!_mipLimitOwned)
            return;

        _mipLimitOwned = false;
        _ownedMipLimit = 0;
        if (streamingActive && QualitySettings.globalTextureMipmapLimit != 0)
            QualitySettings.globalTextureMipmapLimit = 0;
        if (Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value)
            _log?.LogInfo("[MipStreamingFix] Texture quality mipmap limit released (back to EFT's value).");
        OnMipLimitModeChanged();
    }

    /// <summary>
    /// Re-targets every live pin at the new limit and marks first-person gear and GPU-driven floors for a
    /// recompute, because both depend on the textures' active mipmap limit.
    /// </summary>
    private static void OnMipLimitModeChanged()
    {
        // Decal arrays are built at the limit in force then; a queued slice would copy into an array of another size.
        ReleaseAllDecalResyncs();

        foreach (KeyValuePair<int, PinnedTextureEntry> kv in PinnedTextures)
        {
            if (kv.Value.Texture != null)
                ApplyPinState(kv.Value.Texture);
        }

        _firstPersonDirty = true;
        _gpuDrivenDirty = true;
    }

    // -------------------------------------------------------------------------
    // Decal Texture-Array Resync & Failed Icon Render Recovery
    // -------------------------------------------------------------------------

    private static bool IsRecoveryFixOn()
    {
        return IsActiveAndStreaming()
            && Settings.FixDecalArraysAndIconRenders.Value
            && !RuntimeGate.IsFailed(Settings.FixDecalArraysAndIconRenders)
            && !RuntimeGate.IsUnavailable(Settings.FixDecalArraysAndIconRenders);
    }

    private static void DecalCreateTextureArrayPostfix(
        bool __runOriginal,
        StaticDeferredDecalDrawInstance __instance,
        ref Texture2DArray textureArray,
        int textureID)
    {
        if (!__runOriginal)
            return;

        try
        {
            if (IsRecoveryFixOn())
                QueueDecalSliceResyncs(__instance, textureArray, textureID);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixDecalArraysAndIconRenders, ex, nameof(DecalCreateTextureArrayPostfix));
        }
    }

    /// <summary>
    /// EFT copies each decal material texture into a shared Texture2DArray only when the draw instance's
    /// material set changes. A source copied before its target mip is resident leaves that slice incomplete
    /// for the rest of the raid, so request the target mip and recopy the slice once it is loaded.
    /// </summary>
    private static void QueueDecalSliceResyncs(StaticDeferredDecalDrawInstance instance, Texture2DArray array, int textureId)
    {
        if (instance == null || array == null)
            return;

        SortedList<int, Material>? materials = instance._materials;
        if (materials == null)
            return;

        // Native slice order: one slice per material in key order, including materials without this texture.
        IList<Material> values = materials.Values;
        for (int slice = 0; slice < values.Count; slice++)
        {
            Material material = values[slice];
            if (material == null || material.GetTexture(textureId) is not Texture2D texture || texture == null || !texture.streamingMipmaps)
                continue;

            int targetMip = GetPinTargetMip(texture);
            if (MipStreamingMath.IsMipResident(texture.loadedMipmapLevel, targetMip))
                continue;

            int id = texture.GetInstanceID();
            PendingDecalResyncs.Add(new DecalResyncEntry(array, texture, id, slice, Time.unscaledTime));
            PendingDecalTextureRefs[id] = PendingDecalTextureRefs.TryGetValue(id, out int refs) ? refs + 1 : 1;
            texture.requestedMipmapLevel = targetMip;
        }
    }

    private static void PumpDecalResyncs()
    {
        float now = Time.unscaledTime;
        for (int i = PendingDecalResyncs.Count - 1; i >= 0; i--)
        {
            DecalResyncEntry entry = PendingDecalResyncs[i];
            Texture2D texture = entry.Texture;
            if (entry.Array == null || texture == null)
            {
                // EFT rebuilt or released the array, or the source was unloaded.
                RemoveDecalResyncAt(i);
                ReleaseDecalSource(texture);
                continue;
            }

            int targetMip = GetPinTargetMip(texture);
            if (!MipStreamingMath.IsMipResident(texture.loadedMipmapLevel, targetMip))
            {
                if (MipStreamingMath.HasDecalResyncExpired(entry.QueuedAt, now, MipStreamingMath.DecalResyncTimeoutSec))
                {
                    // Under memory pressure the target may never load. A copy from a source that is not resident at
                    // the target is the very defect being fixed (its GPU allocation is smaller than the copy box and
                    // lands in a corner of the slice), so leave the slice as EFT built it and stop forcing the request.
                    RemoveDecalResyncAt(i);
                    ReleaseDecalSource(texture);
                    continue;
                }

                // The decal quad tree is clamped to this request while the slice is pending; this only restores a
                // request cleared by someone else.
                if (MipStreamingMath.ShouldReassertMipRequest(texture.requestedMipmapLevel, targetMip))
                    texture.requestedMipmapLevel = targetMip;
                continue;
            }

            CopyDecalSlice(texture, entry.Array, entry.Slice);
            RemoveDecalResyncAt(i);
            ReleaseDecalSource(texture);
        }
    }

    /// <summary>
    /// Same branches as StaticDeferredDecalDrawInstance.CreateTextureArray / CopyMipsManual. Skipped when the
    /// array was built at another mipmap limit than the source now has, because the copy boxes would not fit.
    /// </summary>
    private static void CopyDecalSlice(Texture2D texture, Texture2DArray array, int slice)
    {
        if (!MipStreamingMath.IsDecalSliceCopyCompatible(texture.width, texture.height, texture.activeMipmapLimit, array.width, array.height))
            return;

        if (MipStreamingMath.ShouldCopyDecalSliceAtOnce(QualitySettings.globalTextureMipmapLimit, texture.mipmapCount, array.mipmapCount))
        {
            Graphics.CopyTexture(texture, 0, array, slice);
            return;
        }

        int mips = MipStreamingMath.ComputeDecalSliceCopyMipCount(texture.mipmapCount, array.mipmapCount);
        for (int mip = 0; mip < mips; mip++)
            Graphics.CopyTexture(texture, 0, mip, 0, 0, texture.width >> mip, texture.height >> mip, array, slice, mip, 0, 0);
    }

    /// <summary>Removes a queued slice and drops its texture's pending mark once no other slice of it waits.</summary>
    private static void RemoveDecalResyncAt(int index)
    {
        DecalResyncEntry entry = PendingDecalResyncs[index];
        PendingDecalResyncs.RemoveAt(index);
        if (!PendingDecalTextureRefs.TryGetValue(entry.TextureId, out int refs))
            return;

        if (refs <= 1)
            PendingDecalTextureRefs.Remove(entry.TextureId);
        else
            PendingDecalTextureRefs[entry.TextureId] = refs - 1;
    }

    /// <summary>
    /// Returns a decal source to camera/quad-tree driven streaming once no slice waits for it and no
    /// icon or first-person pin owns its request.
    /// </summary>
    private static void ReleaseDecalSource(Texture2D? texture)
    {
        if (texture == null)
            return;

        for (int i = 0; i < PendingDecalResyncs.Count; i++)
        {
            if (ReferenceEquals(PendingDecalResyncs[i].Texture, texture))
                return;
        }

        if (PinnedTextures.ContainsKey(texture.GetInstanceID()))
            return;

        texture.ClearRequestedMipmapLevel();
    }

    private static void ReleaseAllDecalResyncs()
    {
        for (int i = PendingDecalResyncs.Count - 1; i >= 0; i--)
        {
            Texture2D texture = PendingDecalResyncs[i].Texture;
            RemoveDecalResyncAt(i);
            ReleaseDecalSource(texture);
        }
    }

    /// <summary>
    /// Resolves the <c>FillIconWithNewSpriteAsync</c> sprite factory anchor (see <see cref="_fillFactoryTarget"/>) once.
    /// Fails closed: a changed shape disables the icon recovery through <see cref="RuntimeGate"/> and leaves vanilla's
    /// factory untouched.
    /// </summary>
    private static bool TryResolveFillFactory()
    {
        if (_fillFactoryResolved)
            return _fillFactoryTarget != null;

        _fillFactoryResolved = true;
        try
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Type definition = typeof(IconCreatorBase<,>).GetNestedType("CG_MoveNext", BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new MissingMemberException("IconCreatorBase`2+CG_MoveNext (FillIconWithNewSpriteAsync sprite factory closure)");
            Type closure = definition.MakeGenericType(typeof(Item), typeof(ItemIcon));
            FieldInfo size = closure.GetField("size", flags)
                ?? throw new MissingFieldException("IconCreatorBase`2+CG_MoveNext", "size");
            if (size.FieldType != typeof(IntVec2))
                throw new MissingFieldException("IconCreatorBase`2+CG_MoveNext.size is not an IntVec2");

            _fillFactorySizeField = size;
            _fillFactoryTarget = closure;
            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixDecalArraysAndIconRenders, ex, nameof(TryResolveFillFactory));
            return false;
        }
    }

    /// <summary>
    /// Takes over a <c>FillIconWithNewSpriteAsync</c> render: its sprite factory is replaced by
    /// <see cref="IconCaptureGate"/>, which owns <c>_isIconCreating</c> exactly (see <see cref="FinishFillIconRender"/>),
    /// and the sprite-less ItemIcon it just cached is remembered so a failed render can drop it instead of leaving a
    /// permanent loading icon for the session. Only the factory closure of that method is recognised, so
    /// <c>GetItemSpriteAsync</c> renders (which may share an item hash with a live fill) never claim a cache entry, and a
    /// factory another mod already replaced stays vanilla.
    /// </summary>
    private static void TrackFillIconRender(
        IconPinContext ctx,
        ItemIconCreator? creator,
        Item? item,
        ref IconCreatorBase<Item, ItemIcon>.SpriteFactory spriteFactory)
    {
        try
        {
            if (creator == null || item == null || spriteFactory == null || !IsRecoveryFixOn() || !TryResolveFillFactory())
                return;

            object? closure = spriteFactory.Target;
            if (closure == null || closure.GetType() != _fillFactoryTarget)
                return;

            IntVec2 size = (IntVec2)_fillFactorySizeField!.GetValue(closure);
            spriteFactory = (model, pivot) => IconCaptureGate.RunExclusiveAsync<Sprite, JobYieldAwaiter>(new FillCaptureHost(creator, size, model, pivot));
            ctx.FillCreator = creator;

            int hash = IconsHash.GetItemHash(item);
            if (creator._memoryCacheIndex.TryGetValue(hash, out ItemIcon? icon) && icon != null && icon.Sprite == null)
            {
                ctx.FillIcon = icon;
                ctx.FillIconHash = hash;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixDecalArraysAndIconRenders, ex, nameof(TrackFillIconRender));
        }
    }

    /// <summary>
    /// Recovery for a taken-over <c>FillIconWithNewSpriteAsync</c> render that ended. The capture flag needs no
    /// recovery here: <see cref="IconCaptureGate"/> clears it in a finally that only the render which set it reaches.
    /// A render that faulted never reaches vanilla's <c>_queueCount</c> decrement, which would keep the creator's
    /// icon index from ever being written again, so that count is balanced. A render that faulted or produced no sprite
    /// also drops the empty cache entry it created, so the next request renders the icon again; only when it is still
    /// the very object this render created.
    /// </summary>
    private static void FinishFillIconRender(IconPinContext? ctx, bool faulted, bool noSprite)
    {
        ItemIconCreator? creator = ctx?.FillCreator;
        if (ctx == null || creator == null)
            return;

        ItemIcon? icon = ctx.FillIcon;
        int hash = ctx.FillIconHash;
        ctx.FillCreator = null;
        ctx.FillIcon = null;

        try
        {
            if (!IsRecoveryFixOn() || (!faulted && !noSprite))
                return;

            if (faulted)
            {
                creator._queueCount = Math.Max(creator._queueCount - 1, 0);
                if (creator._queueCount <= 0)
                    WriteIconIndexAtQueueEnd(creator);
            }

            if (icon != null
                && creator._memoryCacheIndex.TryGetValue(hash, out ItemIcon? current)
                && ReferenceEquals(current, icon)
                && icon.Sprite == null)
            {
                creator._memoryCacheIndex.Remove(hash);
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixDecalArraysAndIconRenders, ex, nameof(FinishFillIconRender));
        }
    }

    /// <summary>
    /// Vanilla writes the creator's on-disk icon index when its render queue empties, and the faulted render that
    /// <see cref="FinishFillIconRender"/> balances is the one that never gets there. Same code as the tail of
    /// <c>FillIconWithNewSpriteAsync</c> (its <c>_prevTextureLimit</c> restore is dead in 0.16.9.40743: nothing assigns the field).
    /// </summary>
    private static void WriteIconIndexAtQueueEnd(ItemIconCreator creator)
    {
        if (creator._fileCacheIndex.Count <= 0)
            return;

        try
        {
            creator.CheckCacheFolder();
            File.WriteAllText(creator._indexPath, creator._fileCacheIndex.ToJson());
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            // Best effort: vanilla writes the index again whenever a later render empties the queue.
        }
    }

    /// <summary><see cref="IIconCaptureHost{TResult, TAwaiter}"/> over an item icon creator's <c>_isIconCreating</c> flag.</summary>
    private sealed class FillCaptureHost : IIconCaptureHost<Sprite, JobYieldAwaiter>
    {
        private readonly ItemIconCreator _creator;
        private readonly IntVec2 _size;
        private readonly GameObject _model;
        private readonly PreviewPivot _pivot;

        public FillCaptureHost(ItemIconCreator creator, IntVec2 size, GameObject model, PreviewPivot pivot)
        {
            _creator = creator;
            _size = size;
            _model = model;
            _pivot = pivot;
        }

        public bool CaptureHeld
        {
            get => _creator._isIconCreating;
            set => _creator._isIconCreating = value;
        }

        public Task PrepareAsync()
        {
            return _creator.PrepareCameraAsync();
        }

        public JobYieldAwaiter GetYieldAwaiter()
        {
            return new JobYieldAwaiter(JobScheduler.Yield().GetAwaiter());
        }

        public Sprite Capture()
        {
            return _creator.CaptureSpriteOfModel(_model, in _size, _pivot);
        }
    }

    /// <summary>
    /// The awaiter of <c>JobScheduler.Yield()</c>, wrapped so <see cref="IconCaptureGate"/> awaits it exactly like
    /// vanilla does: the shared scheduler awaiter, no Task and no per-pass allocation.
    /// </summary>
    private readonly struct JobYieldAwaiter : IYieldAwaiter
    {
        private readonly IJobAwaiter _awaiter;

        public JobYieldAwaiter(IJobAwaiter awaiter)
        {
            _awaiter = awaiter;
        }

        public bool IsCompleted => _awaiter.IsCompleted;

        public void GetResult()
        {
            _awaiter.GetResult();
        }

        public void OnCompleted(Action continuation)
        {
            _awaiter.OnCompleted(continuation);
        }
    }

    // -------------------------------------------------------------------------
    // Harmony Patches: Settings, Budgets & Cameras
    // -------------------------------------------------------------------------

    private static void OnGameMipStreamingChanged(bool enabled)
    {
        bool streamingNow = QualitySettings.streamingMipmapsActive;
        _lastObservedStreamingActive = streamingNow;
        bool wantActive = enabled && streamingNow;

        // CG_method_13 calls ChangeTexturesQuality synchronously before returning, so both
        // ChangeTexturesQualityPostfix and SetStreamingActivePostfix fire in the same frame.
        int frame = Time.frameCount;
        if (frame == _lastMipChangedFrame
            && _lastMipChangedState == wantActive
            && _appliedStreamingOverrides == wantActive
            && (!wantActive || _loggedActiveOnce))
        {
            return;
        }
        _lastMipChangedFrame = frame;
        _lastMipChangedState = wantActive;

        if (wantActive)
        {
            if (EnsureActivePatchesInstalled())
            {
                bool firstActivation = !_loggedActiveOnce;
                ApplyModernStreamingSettings(forceLog: !_appliedStreamingOverrides);
                SyncAllCameraBiases();
                if (firstActivation)
                    SyncExistingWeaponPreviewCameras();
                SyncTrackedWeaponPreviewControllers(active: true);
                _firstPersonDirty = true;
                _gpuDrivenDirty = true;
            }
        }
        else
        {
            ReleaseAllFirstPersonPins();
            ReleaseAllGpuDrivenRequests();
            ReleaseAllDecalResyncs();
            RestoreOwnedMipLimit(streamingActive: false);
            _lastHandsControllerId = 0;
            _lastHandsRootId = 0;
            if (_appliedStreamingOverrides)
            {
                RestoreVanillaStreamingSettings();
                _appliedStreamingOverrides = false;
            }
        }
        // Sync native UnityMipStreamingPatch on next main-thread Update().
        RuntimeGate.RequestApplyFixes();
    }

    private static void LevelSettingsApplySettingsPostfix(LevelSettings __instance)
    {
        try
        {
            if (__instance == null)
                return;

            _activeMapBudgets = __instance.MaxMapTextureMemory;
            _hasActiveMapBudgets = true;

            if (IsActiveAndStreaming() && EnsureActivePatchesInstalled())
            {
                ApplyModernStreamingSettings(forceLog: true);
                SyncAllCameraBiases();
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(LevelSettingsApplySettingsPostfix));
        }
    }

    private static void RefreshStreamingMemoryBudgetPostfix(Vector4 budgets, int? quality)
    {
        try
        {
            int q = quality ?? GetCurrentTextureQuality();
            int idx = q < 0 ? 0 : (q > 3 ? 3 : q);
            _vanillaBudgetMb = budgets[idx];
            _vanillaMaxLevelReduction = MipStreamingMath.ComputeMaxLevelReduction(q);

            if (IsActiveAndStreaming() && EnsureActivePatchesInstalled())
                ReconcileMemoryBudgetOnly(forceBudgetWrite: true);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(RefreshStreamingMemoryBudgetPostfix));
        }
    }

    private static void ChangeTexturesQualityPostfix(bool mipStreamingIsOn, int quality)
    {
        try
        {
            if (!RuntimeGate.GateFixMipStreaming)
                return;

            // Vanilla just forced the limit to 0 for streaming; re-apply the quality limit (mode on) before
            // OnGameMipStreamingChanged syncs the camera biases that depend on it.
            ReconcileMipLimit(mipStreamingIsOn, quality);
            OnGameMipStreamingChanged(mipStreamingIsOn);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(ChangeTexturesQualityPostfix));
        }
    }

    private static void SetStreamingActivePostfix(bool __0)
    {
        try
        {
            if (!RuntimeGate.GateFixMipStreaming)
                return;

            OnGameMipStreamingChanged(__0);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(SetStreamingActivePostfix));
        }
    }

    private static void SdModeApplyPostfix()
    {
        try
        {
            if (!IsActiveAndStreaming())
                return;

            // ApplySDModeOnRuntime is already set here, so the limit (mode on) picks up the SDMode step.
            ReconcileMipLimit(streamingActive: true, GetCurrentTextureQuality());
            SyncAllCameraBiases();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(SdModeApplyPostfix));
        }
    }

    private static void SdModeRevertPostfix()
    {
        try
        {
            if (!IsActiveAndStreaming())
            {
                ReleaseStaleSdModeMipLimit();
                return;
            }

            // Fix vanilla bug: RevertSDModeSettings restores stale _lastMasterTextureLimit even if MipStreaming
            // is active. The limit must be 0, except while the quality-limit mode owns it (then it is
            // re-derived from the quality with SDMode already reverted).
            ReconcileMipLimit(streamingActive: true, GetCurrentTextureQuality());
            if (!_mipLimitOwned && QualitySettings.globalTextureMipmapLimit != 0)
                QualitySettings.globalTextureMipmapLimit = 0;

            SyncAllCameraBiases();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(SdModeRevertPostfix));
        }
    }

    /// <summary>
    /// RevertSDModeSettings writes back the limit captured when SDMode was applied. If that was this system's
    /// quality limit and the fixes were switched off since (<c>DisableAllFixes</c>, <c>FixMipStreaming</c>) while EFT's
    /// MipStreaming stayed on, the limit would stay above the 0 EFT keeps for streaming. Only a limit this system once
    /// wrote is cleaned up, so installs without <c>MipLimitFromTextureQuality</c> never touch it.
    /// </summary>
    private static void ReleaseStaleSdModeMipLimit()
    {
        if (_mipLimitEverOwned && QualitySettings.streamingMipmapsActive && QualitySettings.globalTextureMipmapLimit != 0)
            QualitySettings.globalTextureMipmapLimit = 0;
    }

    private static bool SetMipStreamingBufferSizePrefix()
    {
        try
        {
            if (!IsActiveAndStreaming())
                return true;

            if (Volatile.Read(ref _activeSceneLoads) <= 0)
                SyncGameplayUploadSettings();
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(SetMipStreamingBufferSizePrefix));
            return true;
        }
    }

    private static bool SetMipStreamingIOCountPrefix()
    {
        try
        {
            if (!IsActiveAndStreaming())
                return true;

            if (Volatile.Read(ref _activeSceneLoads) <= 0)
                SyncGameplayUploadSettings();
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(SetMipStreamingIOCountPrefix));
            return true;
        }
    }

    private static void CameraManagerUpdateBiasPostfix()
    {
        try
        {
            if (IsActiveAndStreaming())
                SyncAllCameraBiases();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(CameraManagerUpdateBiasPostfix));
        }
    }

    private static void OpticCameraInitPostfix()
    {
        try
        {
            if (IsActiveAndStreaming())
                SyncAllCameraBiases();
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(OpticCameraInitPostfix));
        }
    }

    private static void AttachAndTrackWeaponPreviewCamera(WeaponPreview preview)
    {
        if (preview == null)
            return;

        Camera? cam = preview.WeaponPreviewCamera;
        if (cam == null)
            return;

        StreamingController? sc = cam.GetComponent<StreamingController>();
        if (sc == null)
            sc = cam.gameObject.AddComponent<StreamingController>();
        sc.streamingMipmapBias = -0.5f;
        TrackWeaponPreviewController(sc);
    }

    private static void SyncExistingWeaponPreviewCameras()
    {
        WeaponPreview[] previews = Resources.FindObjectsOfTypeAll<WeaponPreview>();
        for (int i = 0; i < previews.Length; i++)
        {
            WeaponPreview preview = previews[i];
            if (preview != null && preview.gameObject.scene.IsValid())
                AttachAndTrackWeaponPreviewCamera(preview);
        }
    }

    private static void WeaponPreviewCreateCameraPostfix(WeaponPreview __instance)
    {
        try
        {
            if (!IsActiveAndStreaming() || __instance == null)
                return;

            AttachAndTrackWeaponPreviewCamera(__instance);
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(WeaponPreviewCreateCameraPostfix));
        }
    }

    private static void WeaponPrefabRenderersChangedPostfix(WeaponPrefab __instance)
    {
        try
        {
            if (!IsActiveAndStreaming() || !Settings.ProtectFirstPersonWeaponMips.Value || __instance == null)
                return;

            if (_weaponPrefabPlayerRef != null)
            {
                IPlayer? owner = _weaponPrefabPlayerRef(__instance);
                if (owner != null && owner.IsYourPlayer)
                    _firstPersonDirty = true;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(WeaponPrefabRenderersChangedPostfix));
        }
    }

    // -------------------------------------------------------------------------
    // Harmony Patches: ItemIconCreator & IconCreatorGraphicsSettings
    // -------------------------------------------------------------------------

    private static float HookIncreaseMemoryBudgetForIcon()
    {
        if (IsActiveAndStreaming())
            return Math.Max(1024f, QualitySettings.streamingMipmapsMemoryBudget);

        return GraphicsSettingsController.IncreaseMemoryBudgetForIcon();
    }

    private static void HookRestoreMemoryBudget()
    {
        if (IsActiveAndStreaming())
            return;

        GraphicsSettingsController.RestoreMemoryBudget();
    }

    private static void ItemRenderModelMoveNextManipulator(ILContext il)
    {
        MethodInfo? hookInc = AccessTools.Method(typeof(MipStreamingFix), nameof(HookIncreaseMemoryBudgetForIcon));
        MethodInfo? hookRes = AccessTools.Method(typeof(MipStreamingFix), nameof(HookRestoreMemoryBudget));
        string declName = typeof(GraphicsSettingsController).FullName!;
        (int incCount, int resCount) = MipStreamingIlPatcher.ReplaceParameterlessStaticCalls(
            il,
            declName,
            nameof(GraphicsSettingsController.IncreaseMemoryBudgetForIcon),
            hookInc,
            declName,
            nameof(GraphicsSettingsController.RestoreMemoryBudget),
            hookRes);

        if (incCount != 1 || resCount != 1)
        {
            _log?.LogWarning(
                $"[MipStreamingFix] ItemRenderModelMoveNextManipulator replaced ({incCount}, {resCount}) call sites (expected (1, 1)).");
        }
    }

    private static bool IncreaseMemoryBudgetForIconPrefix(bool __runOriginal, ref float __result)
    {
        if (!__runOriginal)
            return false;
        if (!IsActiveAndStreaming())
            return true;

        // Do NOT bump streamingMipmapsMaxLevelReduction to 4 or oscillate budget +100 MB.
        // Return a positive non-zero value so vanilla's `while (mipBudget == 0f)` never blocks.
        __result = Math.Max(1024f, QualitySettings.streamingMipmapsMemoryBudget);
        return false;
    }

    private static bool RestoreMemoryBudgetPrefix(bool __runOriginal)
    {
        if (!__runOriginal)
            return false;
        return !IsActiveAndStreaming();
    }

    private static bool IncreaseStreamingMipMapBiasPrefix(bool __runOriginal, CameraManager __instance, float bias, ref float __result)
    {
        if (!__runOriginal)
            return false;

        if (IsActiveAndStreaming())
        {
            if (bias > 0f)
                _suppressedIconBiasDeltaCount++;
            else if (bias < 0f && _suppressedIconBiasDeltaCount > 0)
                _suppressedIconBiasDeltaCount--;

            __result = __instance != null && __instance._streamingController != null
                ? __instance._streamingController.streamingMipmapBias
                : 0f;
            return false;
        }

        // Balance a paired -2f call if FixMipStreaming was toggled OFF mid-icon-render after suppressing +2f.
        if (bias < 0f && _suppressedIconBiasDeltaCount > 0)
        {
            _suppressedIconBiasDeltaCount--;
            __result = __instance != null && __instance._streamingController != null
                ? __instance._streamingController.streamingMipmapBias
                : 0f;
            return false;
        }

        return true;
    }

    private static void EndActiveIconRender()
    {
        if (Interlocked.Decrement(ref _activeIconRenderCount) < 0)
            Volatile.Write(ref _activeIconRenderCount, 0);
    }

    private static void ItemRenderModelPrefix(
        bool __runOriginal,
        ItemIconCreator __instance,
        Item item,
        ref IconCreatorBase<Item, ItemIcon>.SpriteFactory spriteFactory,
        out RenderModelState? __state)
    {
        __state = null;
        if (!IsActiveAndStreaming())
            return;

        IconPinContext ctx = new();
        __state = new RenderModelState
        {
            Previous = CurrentItemIconPin.Value,
            Current = ctx,
            Active = true,
        };
        CurrentItemIconPin.Value = ctx;
        Interlocked.Increment(ref _activeIconRenderCount);

        // Another prefix may already have replaced the render; then there is no factory or cache entry of ours.
        if (__runOriginal)
            TrackFillIconRender(ctx, __instance, item, ref spriteFactory);
    }

    private static void ItemRenderModelPostfix(
        ref Task<IconCreatorBase<Item, ItemIcon>.RenderModelResult> __result,
        RenderModelState? __state)
    {
        if (__state == null || !__state.Active)
            return;
        __state.Active = false;

        CurrentItemIconPin.Value = __state.Previous;
        IconPinContext? ctx = __state.Current;
        if (ctx == null)
        {
            EndActiveIconRender();
            return;
        }

        if (__result == null)
        {
            ReleaseIconPinContext(ctx);
            FinishFillIconRender(ctx, faulted: false, noSprite: true);
            EndActiveIconRender();
            return;
        }

        __result = WrapItemRenderModelAsync(__result, ctx);
    }

    private static Exception? ItemRenderModelFinalizer(Exception? __exception, RenderModelState? __state)
    {
        if (__state != null && __state.Active)
        {
            __state.Active = false;
            CurrentItemIconPin.Value = __state.Previous;
            ReleaseIconPinContext(__state.Current);
            FinishFillIconRender(__state.Current, faulted: true, noSprite: false);
            EndActiveIconRender();
        }
        return __exception;
    }

    private static async Task<IconCreatorBase<Item, ItemIcon>.RenderModelResult> WrapItemRenderModelAsync(
        Task<IconCreatorBase<Item, ItemIcon>.RenderModelResult> inner,
        IconPinContext ctx)
    {
        bool faulted = true;
        bool noSprite = false;
        try
        {
            IconCreatorBase<Item, ItemIcon>.RenderModelResult result = await inner;
            faulted = false;
            noSprite = result.sprite == null;
            return result;
        }
        finally
        {
            ReleaseIconPinContext(ctx);
            EndActiveIconRender();
            FinishFillIconRender(ctx, faulted, noSprite);
        }
    }

    private static bool ItemRequestMipZeroPrefix(GameObject obj, ref Task<bool> __result)
    {
        if (!IsActiveAndStreaming())
            return true;

        try
        {
            if (obj == null)
            {
                __result = Task.FromResult(MipStreamingMath.ReportZeroMipLoaded(true, QualitySettings.globalTextureMipmapLimit));
                return false;
            }

            IconPinContext? ctx = CurrentItemIconPin.Value;
            bool ownedLocally = false;
            if (ctx == null)
            {
                ctx = new IconPinContext();
                ownedLocally = true;
            }

            try
            {
                ScratchSeenTexIds.Clear();
                CollectStreamingTextures(obj, includeInactive: true, ScratchSeenTexIds, tex => PinTextureForIcon(tex, ctx));
            }
            finally
            {
                ScratchSeenTexIds.Clear();
            }

            if (ctx.Textures.Count == 0)
            {
                __result = Task.FromResult(MipStreamingMath.ReportZeroMipLoaded(true, QualitySettings.globalTextureMipmapLimit));
                return false;
            }

            // EFT persists the icon only when this reports mip 0 loaded; see ReportZeroMipLoaded.
            __result = ReportIconZeroMipAsync(ownedLocally
                ? WaitAndReleaseLocalAsync(ctx, IconWaitMaxFrames)
                : WaitForPinnedTexturesAsync(ctx, IconWaitMaxFrames));
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(ItemRequestMipZeroPrefix));
            return true;
        }
    }

    private static async Task<bool> ReportIconZeroMipAsync(Task<bool> pinnedTexturesResident)
    {
        bool resident = await pinnedTexturesResident;
        return MipStreamingMath.ReportZeroMipLoaded(resident, QualitySettings.globalTextureMipmapLimit);
    }

    private static async Task<bool> WaitAndReleaseLocalAsync(IconPinContext ctx, int maxFrames)
    {
        try
        {
            return await WaitForPinnedTexturesAsync(ctx, maxFrames);
        }
        finally
        {
            ReleaseIconPinContext(ctx);
        }
    }

    private static void PlayerRenderModelPrefix(out RenderModelState? __state)
    {
        __state = null;
        if (!IsActiveAndStreaming())
            return;

        IconPinContext ctx = new();
        __state = new RenderModelState
        {
            Previous = CurrentGraphicsIconPin.Value,
            Current = ctx,
            Active = true,
        };
        CurrentGraphicsIconPin.Value = ctx;
        Interlocked.Increment(ref _activeIconRenderCount);
    }

    private static void PlayerRenderModelPostfix(
        ref Task<IconCreatorBase<PlayerIconRequest, ItemIcon>.RenderModelResult> __result,
        RenderModelState? __state)
    {
        if (__state == null || !__state.Active)
            return;
        __state.Active = false;

        CurrentGraphicsIconPin.Value = __state.Previous;
        IconPinContext? ctx = __state.Current;
        if (ctx == null)
        {
            EndActiveIconRender();
            return;
        }

        if (__result == null)
        {
            ReleasePlayerIconFlow(ctx);
            EndActiveIconRender();
            return;
        }

        __result = WrapPlayerRenderModelAsync(__result, ctx);
    }

    private static Exception? PlayerRenderModelFinalizer(Exception? __exception, RenderModelState? __state)
    {
        if (__state != null && __state.Active)
        {
            __state.Active = false;
            CurrentGraphicsIconPin.Value = __state.Previous;
            ReleasePlayerIconFlow(__state.Current);
            EndActiveIconRender();
        }
        return __exception;
    }

    private static async Task<IconCreatorBase<PlayerIconRequest, ItemIcon>.RenderModelResult> WrapPlayerRenderModelAsync(
        Task<IconCreatorBase<PlayerIconRequest, ItemIcon>.RenderModelResult> inner,
        IconPinContext ctx)
    {
        try
        {
            return await inner;
        }
        finally
        {
            ReleasePlayerIconFlow(ctx);
            EndActiveIconRender();
        }
    }

    private static void ReleasePlayerIconFlow(IconPinContext? ctx)
    {
        if (ctx == null)
            return;

        ReleaseIconPinContext(ctx);

        if (ctx.FlowSkippedPrepares > 0 && ctx.PreparedSettings != null)
        {
            if (GraphicsSettingsStates.TryGetValue(ctx.PreparedSettings, out IconGraphicsState? state))
            {
                state.SkippedPrepares = Math.Max(0, state.SkippedPrepares - ctx.FlowSkippedPrepares);
            }
            ctx.FlowSkippedPrepares = 0;
            ctx.PreparedSettings = null;
        }
    }

    private static bool IconGraphicsPreparePrefix(IconCreatorGraphicsSettings __instance, ref Task __result)
    {
        if (!IsActiveAndStreaming() || __instance == null)
            return true;

        IconGraphicsState state = GraphicsSettingsStates.GetOrCreateValue(__instance);
        state.SkippedPrepares++;
        IconPinContext? flowCtx = CurrentGraphicsIconPin.Value;
        if (flowCtx != null)
        {
            flowCtx.PreparedSettings = __instance;
            flowCtx.FlowSkippedPrepares++;
        }
        __result = Task.CompletedTask;
        return false;
    }

    private static bool IconGraphicsRestorePrefix(IconCreatorGraphicsSettings __instance)
    {
        IconPinContext? flowCtx = CurrentGraphicsIconPin.Value;
        if (flowCtx != null)
        {
            ReleaseIconPinContext(flowCtx);
        }

        if (__instance != null && GraphicsSettingsStates.TryGetValue(__instance, out IconGraphicsState? state))
        {
            // Only release the fallback instance-level pin when outside a wrapped RenderModel flow,
            // so overlapping Prepare()/Restore() calls never unpin another in-flight request's textures.
            if (flowCtx == null && state.ActivePin != null)
            {
                IconPinContext pin = state.ActivePin;
                state.ActivePin = null;
                ReleaseIconPinContext(pin);
            }

            // Only suppress vanilla Restore() for prepares that we suppressed, preventing _requests underflow/leaks.
            if (state.SkippedPrepares > 0)
            {
                state.SkippedPrepares--;
                if (flowCtx != null && flowCtx.FlowSkippedPrepares > 0)
                {
                    flowCtx.FlowSkippedPrepares--;
                    if (flowCtx.FlowSkippedPrepares == 0)
                        flowCtx.PreparedSettings = null;
                }
                return false;
            }
        }

        return true;
    }

    private static bool IconGraphicsRequestMipZeroPrefix(
        IconCreatorGraphicsSettings __instance,
        GameObject obj,
        ref Task<bool> __result)
    {
        return HandleIconGraphicsRequest(__instance, obj, IconWaitMaxFrames, ref __result);
    }

    private static bool IconGraphicsRequestMipZeroFastPrefix(
        IconCreatorGraphicsSettings __instance,
        GameObject obj,
        ref Task<bool> __result)
    {
        return HandleIconGraphicsRequest(__instance, obj, PlayerIconWaitMaxFrames, ref __result);
    }

    private static bool HandleIconGraphicsRequest(
        IconCreatorGraphicsSettings instance,
        GameObject obj,
        int maxFrames,
        ref Task<bool> result)
    {
        if (!IsActiveAndStreaming())
            return true;

        try
        {
            if (obj == null || instance == null)
            {
                result = Task.FromResult(true);
                return false;
            }

            // Prefer per-call AsyncLocal context from PlayerIconCreator.RenderModel so exceptions/cancellations
            // always release pins in finally and overlapping requests never clobber each other;
            // fall back to IconGraphicsState.ActivePin only for direct external callers.
            IconPinContext? ctx = CurrentGraphicsIconPin.Value;
            if (ctx != null)
            {
                if (ctx.Released)
                    ctx.Released = false;
            }
            else
            {
                IconGraphicsState state = GraphicsSettingsStates.GetOrCreateValue(instance);
                if (state.ActivePin != null)
                {
                    IconPinContext prev = state.ActivePin;
                    state.ActivePin = null;
                    ReleaseIconPinContext(prev);
                }

                ctx = new IconPinContext();
                state.ActivePin = ctx;
            }

            try
            {
                ScratchSeenTexIds.Clear();
                CollectStreamingTextures(obj, includeInactive: true, ScratchSeenTexIds, tex => PinTextureForIcon(tex, ctx));
            }
            finally
            {
                ScratchSeenTexIds.Clear();
            }

            result = ctx.Textures.Count == 0
                ? Task.FromResult(true)
                : WaitForPinnedTexturesAsync(ctx, maxFrames);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(HandleIconGraphicsRequest));
            return true;
        }
    }

    private static bool IconGraphicsResetRequestedMipPrefix(
        IconCreatorGraphicsSettings __instance,
        ref Task __result)
    {
        try
        {
            bool releasedOurs = false;
            IconPinContext? flowCtx = CurrentGraphicsIconPin.Value;
            if (flowCtx != null)
            {
                if (!flowCtx.Released && flowCtx.Textures.Count > 0)
                {
                    ReleaseIconPinContext(flowCtx);
                    releasedOurs = true;
                }
            }
            else if (__instance != null
                && GraphicsSettingsStates.TryGetValue(__instance, out IconGraphicsState? state)
                && state.ActivePin != null)
            {
                IconPinContext pin = state.ActivePin;
                state.ActivePin = null;
                ReleaseIconPinContext(pin);
                releasedOurs = true;
            }

            if (releasedOurs || IsActiveAndStreaming())
            {
                __result = Task.CompletedTask;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(IconGraphicsResetRequestedMipPrefix));
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // Harmony Patches: TextureQuadTree (Static Deferred Decals)
    // -------------------------------------------------------------------------

    private static CancellationTokenSource GetOrCreateQuadTreeTokenSource()
    {
        if (!IsActiveAndStreaming() && _quadTreeWorkerMode != 1)
            return new CancellationTokenSource();

        lock (QuadTreeUpdateParamsLock)
        {
            if (TextureQuadTree._terminateTokenSource != null && !TextureQuadTree._terminateToken.IsCancellationRequested)
                return TextureQuadTree._terminateTokenSource;

            if (TextureQuadTree._terminateTokenSource != null)
            {
                try { TextureQuadTree._terminateTokenSource.Dispose(); } catch { }
            }
            return new CancellationTokenSource();
        }
    }

    private static void TextureQuadTreeCtorManipulator(ILContext il)
    {
        ConstructorInfo? ctsCtor = AccessTools.Constructor(typeof(CancellationTokenSource), Type.EmptyTypes);
        MethodInfo? helper = AccessTools.Method(typeof(MipStreamingFix), nameof(GetOrCreateQuadTreeTokenSource));
        int replaced = MipStreamingIlPatcher.ReplaceNewobjWithStaticCall(il, ctsCtor, helper);

        if (replaced != 1)
        {
            _log?.LogWarning($"[MipStreamingFix] TextureQuadTreeCtorManipulator replaced {replaced} newobj sites (expected 1).");
        }
    }

    private static bool TextureQuadTreeInsertPrefix(
        TextureQuadTree __instance,
        ref List<TextureQuadrantInfo> infosList,
        Texture2D texture)
    {
        if (!IsActiveAndStreaming() && _quadTreeWorkerMode != 1)
            return true;

        try
        {
            bool initialized = false;
            float minX = 0f, minY = 0f, maxX = 0f, maxY = 0f;
            if (infosList != null)
            {
                for (int i = 0; i < infosList.Count; i++)
                {
                    TextureQuadrantInfo info = infosList[i];
                    if (info == null || info.maxSize <= 0f || float.IsNaN(info.maxSize) || float.IsInfinity(info.maxSize))
                        continue;

                    MipStreamingMath.ExpandBoundsRect(
                        ref initialized, ref minX, ref minY, ref maxX, ref maxY,
                        info.pos.x, info.pos.z, info.maxSize);
                }
            }

            // Hold _treesLock while mutating Bounds/root so a running worker from another additive scene
            // cannot traverse a half-constructed tree.
            Monitor.Enter(TextureQuadTree._treesLock);
            try
            {
                if (initialized)
                {
                    if (maxX - minX <= 1e-4f) { minX -= 0.5f; maxX += 0.5f; }
                    if (maxY - minY <= 1e-4f) { minY -= 0.5f; maxY += 0.5f; }
                    __instance.Bounds = Rect.MinMaxRect(minX, minY, maxX, maxY);
                }
                else
                {
                    __instance.Bounds = default;
                }

                if (infosList != null && initialized)
                {
                    for (int i = 0; i < infosList.Count; i++)
                    {
                        TextureQuadrantInfo info = infosList[i];
                        if (info == null || info.maxSize <= 0f || float.IsNaN(info.maxSize) || float.IsInfinity(info.maxSize))
                            continue;

                        Rect infoRect = new Rect
                        {
                            center = new Vector2(info.pos.x, info.pos.z),
                            size = new Vector2(info.maxSize, info.maxSize),
                        };
                        if (infoRect.width <= 0f || infoRect.height <= 0f)
                            continue;

                        __instance.Insert(info, infoRect);
                    }
                }

                __instance._texture = texture;
                if (texture != null)
                {
                    __instance._mipmapCount = texture.mipmapCount;
                    __instance._textureWidth = texture.width;
                    __instance._textureHeight = texture.height;
                    __instance._name = texture.name;
                    lock (NonStreamingQuadTreesLock)
                    {
                        if (!texture.streamingMipmaps || texture.mipmapCount <= 1)
                            NonStreamingQuadTrees.Add(__instance);
                        else
                            NonStreamingQuadTrees.Remove(__instance);
                    }
                }
                else
                {
                    lock (NonStreamingQuadTreesLock)
                    {
                        NonStreamingQuadTrees.Add(__instance);
                    }
                }
                if (__instance.root is TextureTreeQuadrant rootQuad)
                {
                    rootQuad.ComputeBounds();
                    _hasBuiltMultiLevelQuadTree = true;
                }
            }
            finally
            {
                Monitor.Exit(TextureQuadTree._treesLock);
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(TextureQuadTreeInsertPrefix));
            return true;
        }
    }

    private static void DetectExistingVanillaQuadTreeWorker()
    {
        if (_quadTreeWorkerMode == 0 && TextureQuadTree._workThreads is { IsAlive: true })
            _quadTreeWorkerMode = 2;
    }

    private static bool TextureQuadTreeSetThreadParamsPrefix(
        TextureQuadTree __instance,
        Camera camera,
        BoundingFrustum frustum,
        float maxScreenHScale,
        float maxScreenVScale)
    {
        // Never mix locks with an already-running vanilla worker thread (mode == 2),
        // including one spawned before lazy active patches were installed.
        DetectExistingVanillaQuadTreeWorker();
        int mode = _quadTreeWorkerMode;
        if (mode == 2)
        {
            if (TextureQuadTree._workThreads is { IsAlive: true })
                return true;
            // A pre-existing unpatched vanilla worker exited without entering our WorkThread finalizer.
            _quadTreeWorkerMode = 0;
            mode = 0;
        }
        if (mode != 1 && !IsActiveAndStreaming())
            return true;

        try
        {
            if (camera == null || frustum == null)
                return false;

            if (Monitor.TryEnter(QuadTreeUpdateParamsLock))
            {
                try
                {
                    frustum.CopyTo(TextureQuadTree._updateParams.frustum);
                    TextureQuadTree._updateParams.maxScreenHScale = maxScreenHScale;
                    TextureQuadTree._updateParams.maxScreenVScale = maxScreenVScale;
                    TextureQuadTree._updateParams.cameraInstanceID = camera.GetInstanceID();
                    TextureQuadTree._updateParams.frameIndex = Time.frameCount;

                    if (TextureQuadTree._workThreads == null)
                    {
                        if (TextureQuadTree._terminateTokenSource == null || TextureQuadTree._terminateToken.IsCancellationRequested)
                        {
                            if (TextureQuadTree._terminateTokenSource != null)
                            {
                                try { TextureQuadTree._terminateTokenSource.Dispose(); } catch { }
                            }
                            TextureQuadTree._terminateTokenSource = new CancellationTokenSource();
                            TextureQuadTree._terminateToken = TextureQuadTree._terminateTokenSource.Token;
                        }
                        TextureQuadTree.WorkThreadParams p = new() { tree = __instance };
                        CancellationToken workerToken = TextureQuadTree._terminateToken;
                        Thread worker = new(TextureQuadTree.WorkThread) { IsBackground = true };
                        TextureQuadTree._workThreads = worker;
                        _ourQuadTreeWorker = worker;
                        _ourQuadTreeWorkerToken = workerToken;
                        _quadTreeWorkerMode = 1;
                        try
                        {
                            worker.Start(p);
                        }
                        catch
                        {
                            _ourQuadTreeWorker = null;
                            _ourQuadTreeWorkerToken = default;
                            _quadTreeWorkerMode = 0;
                            TextureQuadTree._workThreads = null;
                            throw;
                        }
                    }
                }
                finally
                {
                    Monitor.Exit(QuadTreeUpdateParamsLock);
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(TextureQuadTreeSetThreadParamsPrefix));
            return true;
        }
    }

    private static bool TextureQuadTreeUpdateMipPrefix(TextureQuadTree __instance)
    {
        DetectExistingVanillaQuadTreeWorker();
        int workerMode = _quadTreeWorkerMode;
        bool ourWorker = workerMode == 1;
        bool featureStreaming = IsActiveAndStreaming();
        if (!ourWorker && !featureStreaming)
            return true;

        try
        {
            if (__instance == null || __instance._texture == null)
                return false;

            Texture2D tex = __instance._texture;
            // Dormancy & non-streaming guard: Unity's SetRequestedMipmapLevel/ClearRequestedMipmapLevel
            // deep-copies TextureStreamingData when refcount > 1 BEFORE checking IsValidForStreaming.
            if (!QualitySettings.streamingMipmapsActive)
                return false;
            if (!tex.streamingMipmaps || tex.mipmapCount <= 1)
            {
                if (ourWorker)
                {
                    lock (NonStreamingQuadTreesLock)
                    {
                        NonStreamingQuadTrees.Add(__instance);
                    }
                }
                return false;
            }

            int qualityBias = 0;
            if (Singleton<SettingsManager>.Instantiated)
            {
                qualityBias = GraphicsSettingsGroup.TextureQualityToMipBias(GetCurrentTextureQuality());
            }

            int mipmapCount = __instance._mipmapCount;
            int bestMip = mipmapCount;
            int frameCount = Time.frameCount;

            // Always synchronize _results access when our worker is active (even if toggled OFF mid-raid).
            // Under mode == 2 (vanilla WorkThread mutates _results without locking), catch concurrent
            // Dictionary modification and retry cleanly next frame without tripping RuntimeGate.Fail.
            try
            {
                lock (__instance._results)
                {
                    foreach (KeyValuePair<int, TextureQuadTree.ThreadResults> kv in __instance._results)
                    {
                        TextureQuadTree.ThreadResults tr = kv.Value;
                        if (tr != null && frameCount - tr.updatedDuringFrame <= TextureQuadTree.DropResultsAfterFramesCount)
                        {
                            if (tr.requestedMipMapLevel < bestMip)
                                bestMip = tr.requestedMipMapLevel;
                        }
                    }
                }
            }
            catch (InvalidOperationException) when (workerMode == 2 || _quadTreeWorkerMode == 2)
            {
                return false;
            }

            int finalMip = MipStreamingMath.ComputeDecalQuadTreeMip(
                bestMip, TextureQuadTree.MipOffset, qualityBias, mipmapCount, out bool shouldClear);

            // A decal slice waiting for this texture owns its request: the tree may sharpen it but must neither
            // blur nor clear it, or the two writers undo each other every frame (a copy-on-write storm).
            if (PendingDecalTextureRefs.Count > 0 && PendingDecalTextureRefs.ContainsKey(tex.GetInstanceID()))
            {
                finalMip = MipStreamingMath.ComputeDecalRequestUnderPendingResync(finalMip, shouldClear, GetPinTargetMip(tex));
                shouldClear = false;
            }

            // Read-lock check before calling write-side native setter to avoid unnecessary COW copies.
            int currentRequested = tex.requestedMipmapLevel;
            if (shouldClear)
            {
                if (currentRequested >= 0)
                    tex.ClearRequestedMipmapLevel();
            }
            else if (currentRequested != finalMip)
            {
                tex.requestedMipmapLevel = finalMip;
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(TextureQuadTreeUpdateMipPrefix));
            return true;
        }
    }

    /// <summary>
    /// Zero-allocation, null-safe replacement for vanilla TextureTreeQuadrant.GetMaxMipFactor /
    /// GetMaxPixelsSizeFactor. Vanilla GetMaxPixelsSizeFactor calls `foreach (... in GetDataList())`
    /// without a null check (crashing with NullReferenceException on every non-leaf quadrant where
    /// nodes == null), allocates a new List per visited quadrant, and divides the running maximum
    /// by uvSpan on every loop iteration instead of per-decal.
    /// </summary>
    private static (float maxH, float maxV, float closestDist) EvaluateQuadTreeMaxMipFactor(
        TextureTreeQuadrant? root,
        BoundingFrustum? frustum)
    {
        if (root == null || frustum == null)
            return (0f, 0f, 0f);
        if (frustum.GetBoxIntersection(ref root._bounds) == BoundingFrustum.IntersectionType.Disjoint)
            return (0f, 0f, 0f);

        float maxH = 0f;
        float maxV = 0f;
        float closestDist = float.MaxValue;
        AccumulateQuadrantMipFactor(root, frustum, ref maxH, ref maxV, ref closestDist);
        if (maxH == 0f && maxV == 0f)
            return (0f, 0f, 0f);
        return (maxH, maxV, closestDist);
    }

    private static void AccumulateQuadrantMipFactor(
        TextureTreeQuadrant quad,
        BoundingFrustum frustum,
        ref float maxH,
        ref float maxV,
        ref float closestDist)
    {
        if (frustum.GetBoxIntersection(ref quad._bounds) == BoundingFrustum.IntersectionType.Disjoint)
            return;

        if (quad.topLeft is TextureTreeQuadrant tl)
            AccumulateQuadrantMipFactor(tl, frustum, ref maxH, ref maxV, ref closestDist);
        if (quad.topRight is TextureTreeQuadrant tr)
            AccumulateQuadrantMipFactor(tr, frustum, ref maxH, ref maxV, ref closestDist);
        if (quad.bottomLeft is TextureTreeQuadrant bl)
            AccumulateQuadrantMipFactor(bl, frustum, ref maxH, ref maxV, ref closestDist);
        if (quad.bottomRight is TextureTreeQuadrant br)
            AccumulateQuadrantMipFactor(br, frustum, ref maxH, ref maxV, ref closestDist);

        List<QuadNode<TextureQuadrantInfo>>? nodes = quad.nodes;
        if (nodes == null)
            return;

        Vector3 camPos = frustum.Position;
        for (int i = 0; i < nodes.Count; i++)
        {
            TextureQuadrantInfo? data = nodes[i]?.Node;
            if (data == null)
                continue;

            MipStreamingMath.AccumulateDecalPixelsFactor(
                camPos.x - data.pos.x,
                camPos.y - data.pos.y,
                camPos.z - data.pos.z,
                data.maxSize,
                data.uvStartEnd.x,
                data.uvStartEnd.y,
                data.uvStartEnd.z,
                data.uvStartEnd.w,
                ref maxH,
                ref maxV,
                ref closestDist);
        }
    }

    private static bool TextureQuadTreeGetMaxMipFactorPrefix(
        TextureQuadTree __instance,
        BoundingFrustum frustum,
        ref (float, float, float) __result)
    {
        if (!IsActiveAndStreaming() && _quadTreeWorkerMode != 1 && !_hasBuiltMultiLevelQuadTree)
            return true;

        try
        {
            __result = __instance != null
                ? EvaluateQuadTreeMaxMipFactor(__instance.root as TextureTreeQuadrant, frustum)
                : (0f, 0f, 0f);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(TextureQuadTreeGetMaxMipFactorPrefix));
            return true;
        }
    }

    private static bool TextureQuadTreeWorkThreadPrefix(object p)
    {
        Thread currentThread = Thread.CurrentThread;
        CancellationToken workerToken;
        bool isOurWorker;
        lock (QuadTreeUpdateParamsLock)
        {
            isOurWorker = ReferenceEquals(_ourQuadTreeWorker, currentThread);
            workerToken = isOurWorker ? _ourQuadTreeWorkerToken : TextureQuadTree._terminateToken;
            if (!isOurWorker && _quadTreeWorkerMode != 1 && !IsActiveAndStreaming())
            {
                _quadTreeWorkerMode = 2;
                return true;
            }
            if (!isOurWorker && _ourQuadTreeWorker == null)
            {
                _ourQuadTreeWorker = currentThread;
                _ourQuadTreeWorkerToken = workerToken;
                isOurWorker = true;
                _quadTreeWorkerMode = 1;
            }
        }

        if (!isOurWorker)
            return false;

        try
        {
            BoundingFrustum frustum = new();
            float scaleH = 0f;
            float scaleV = 0f;
            int updatedFrame = 0;
            int camKey = 0;

            while (!workerToken.IsCancellationRequested)
            {
                if (TextureQuadTree.ThreadSkipJob)
                {
                    Thread.Sleep(TextureQuadTree.ThreadSleepTime);
                    continue;
                }

                bool copied = false;
                if (Monitor.TryEnter(QuadTreeUpdateParamsLock))
                {
                    try
                    {
                        TextureQuadTree._updateParams.frustum.CopyTo(frustum);
                        scaleH = TextureQuadTree._updateParams.maxScreenHScale;
                        scaleV = TextureQuadTree._updateParams.maxScreenVScale;
                        camKey = TextureQuadTree._updateParams.cameraInstanceID;
                        updatedFrame = TextureQuadTree._updateParams.frameIndex;
                        copied = true;
                    }
                    finally
                    {
                        Monitor.Exit(QuadTreeUpdateParamsLock);
                    }
                }

                if (!copied)
                {
                    Thread.Sleep(1);
                    continue;
                }

                int sleepAfterPassMs = TextureQuadTree.ThreadSleepTime;
                Monitor.Enter(TextureQuadTree._treesLock);
                try
                {
                    float nearHeight = frustum.GetNearHeight();
                    int count = TextureQuadTree._trees.Count;
                    if (count > 0 && !float.IsNaN(nearHeight) && !float.IsInfinity(nearHeight) && nearHeight > 1e-4f)
                    {
                        sleepAfterPassMs = Math.Max(TextureQuadTree.ThreadSleepTime, TextureQuadTree.ThreadMinSleepTime);
                        foreach (TextureQuadTree tree2 in TextureQuadTree._trees)
                        {
                            if (workerToken.IsCancellationRequested)
                                break;
                            if (tree2 == null || tree2._results == null)
                                continue;
                            bool isNonStreaming;
                            lock (NonStreamingQuadTreesLock)
                            {
                                isNonStreaming = NonStreamingQuadTrees.Count > 0 && NonStreamingQuadTrees.Contains(tree2);
                            }
                            if (isNonStreaming)
                                continue;

                            (float hFactor, float vFactor, float closestDist) = EvaluateQuadTreeMaxMipFactor(
                                tree2.root as TextureTreeQuadrant,
                                frustum);
                            lock (tree2._results)
                            {
                                if (!tree2._results.TryGetValue(camKey, out TextureQuadTree.ThreadResults? tr))
                                {
                                    tr = new TextureQuadTree.ThreadResults();
                                    tree2._results[camKey] = tr;
                                }

                                if (hFactor > 0f && vFactor > 0f)
                                {
                                    float pixH = hFactor * scaleH / nearHeight;
                                    float pixV = vFactor * scaleV / nearHeight;
                                    if (float.IsNaN(pixH) || float.IsInfinity(pixH) || float.IsNaN(pixV) || float.IsInfinity(pixV))
                                    {
                                        tr.requestedMipMapLevel = 100;
                                        continue;
                                    }

                                    tr.pixelsHBuf = pixH;
                                    tr.pixelsVBuf = pixV;
                                    tr.closestDist = closestDist;

                                    int mipH = 0;
                                    for (int i = 1; i < tree2._mipmapCount && !((float)(tree2._textureWidth >> i) < pixH); i++)
                                        mipH = i;

                                    int mipV = 0;
                                    for (int j = 1; j < tree2._mipmapCount && !((float)(tree2._textureHeight >> j) < pixV); j++)
                                        mipV = j;

                                    tr.requestedMipMapLevel = Math.Min(mipH, mipV);
                                    tr.updatedDuringFrame = updatedFrame;
                                }
                                else
                                {
                                    tr.requestedMipMapLevel = 100;
                                }
                            }
                        }
                    }
                }
                finally
                {
                    Monitor.Exit(TextureQuadTree._treesLock);
                }

                // Sleep outside _treesLock so TextureQuadTree.Dispose() on raid exit never blocks waiting on sleep.
                if (!workerToken.IsCancellationRequested)
                    Thread.Sleep(sleepAfterPassMs);
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(TextureQuadTreeWorkThreadPrefix));
            return false;
        }
        finally
        {
            lock (QuadTreeUpdateParamsLock)
            {
                if (ReferenceEquals(_ourQuadTreeWorker, currentThread))
                {
                    _ourQuadTreeWorker = null;
                    _ourQuadTreeWorkerToken = default;
                    _quadTreeWorkerMode = 0;
                }
            }
        }
    }

    private static Exception? TextureQuadTreeWorkThreadFinalizer(Exception? __exception)
    {
        Thread currentThread = Thread.CurrentThread;
        lock (QuadTreeUpdateParamsLock)
        {
            if (ReferenceEquals(_ourQuadTreeWorker, currentThread))
            {
                _ourQuadTreeWorker = null;
                _ourQuadTreeWorkerToken = default;
                _quadTreeWorkerMode = 0;
            }
            else if (_quadTreeWorkerMode == 2
                && (TextureQuadTree._workThreads == null || ReferenceEquals(TextureQuadTree._workThreads, currentThread)))
            {
                _quadTreeWorkerMode = 0;
            }
        }
        return __exception;
    }

    private static bool TextureQuadTreeDisposePrefix(TextureQuadTree __instance)
    {
        if (__instance != null)
        {
            lock (NonStreamingQuadTreesLock)
            {
                NonStreamingQuadTrees.Remove(__instance);
            }
        }

        DetectExistingVanillaQuadTreeWorker();
        int mode = _quadTreeWorkerMode;
        if (mode == 2 && TextureQuadTree._workThreads is not { IsAlive: true })
        {
            _quadTreeWorkerMode = 0;
            mode = 0;
            if (_pausedVanillaQuadTreeForDispose)
            {
                _pausedVanillaQuadTreeForDispose = false;
                TextureQuadTree.ThreadSkipJob = false;
            }
        }
        if (mode == 0 && !IsActiveAndStreaming() && !_hasBuiltMultiLevelQuadTree)
            return true;

        try
        {
            if (__instance == null)
                return false;

            if (QualitySettings.streamingMipmapsActive
                && __instance._texture != null
                && __instance._texture.streamingMipmaps
                && __instance._texture.requestedMipmapLevel >= 0)
            {
                __instance._texture.ClearRequestedMipmapLevel();
            }

            // Pause vanilla WorkThread between passes so it does not re-acquire _treesLock and sleep
            // for another full pass while StaticDeferredDecalRenderer disposes all quadtrees on raid exit.
            if (mode == 2)
            {
                TextureQuadTree.ThreadSkipJob = true;
                _pausedVanillaQuadTreeForDispose = true;
            }

            bool shouldStopThread;
            Monitor.Enter(TextureQuadTree._treesLock);
            try
            {
                TextureQuadTree._trees.Remove(__instance);
                shouldStopThread = TextureQuadTree._trees.Count == 0;
            }
            finally
            {
                Monitor.Exit(TextureQuadTree._treesLock);
            }

            lock (NonStreamingQuadTreesLock)
            {
                NonStreamingQuadTrees.Remove(__instance);
                if (shouldStopThread)
                    NonStreamingQuadTrees.Clear();
            }

            if (shouldStopThread)
            {
                _hasBuiltMultiLevelQuadTree = false;
                CancellationTokenSource? cts;
                Thread? worker;
                lock (QuadTreeUpdateParamsLock)
                {
                    cts = TextureQuadTree._terminateTokenSource;
                    worker = TextureQuadTree._workThreads;
                    TextureQuadTree._workThreads = null;
                    TextureQuadTree._terminateTokenSource = null;
                    if (ReferenceEquals(_ourQuadTreeWorker, worker))
                    {
                        _ourQuadTreeWorker = null;
                        _ourQuadTreeWorkerToken = default;
                    }
                }

                if (cts != null)
                {
                    try { cts.Cancel(); } catch { }
                }

                if (worker != null)
                {
                    // Any worker we did not spawn as mode == 1 (including a pre-existing vanilla worker)
                    // sleeps inside _treesLock per tree; join without a premature timeout so we never
                    // dispose cts/root while the vanilla worker is still reading them.
                    try
                    {
                        if (mode != 1)
                            worker.Join();
                        else
                            worker.Join(5000);
                    }
                    catch { }
                }

                if (worker == null || !worker.IsAlive)
                {
                    _quadTreeWorkerMode = 0;
                    if (_pausedVanillaQuadTreeForDispose)
                    {
                        _pausedVanillaQuadTreeForDispose = false;
                        TextureQuadTree.ThreadSkipJob = false;
                    }
                    if (cts != null)
                    {
                        try { cts.Dispose(); } catch { }
                    }
                }
            }

            if (__instance.root != null)
                (__instance.root as TextureTreeQuadrant)?.Dispose();

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixMipStreaming, ex, nameof(TextureQuadTreeDisposePrefix));
            return true;
        }
    }

    private static void StopOwnQuadTreeWorkerForShutdown()
    {
        if (_quadTreeWorkerMode != 1)
            return;

        try
        {
            CancellationTokenSource? cts;
            Thread? worker;
            bool hasRemainingTrees;
            lock (QuadTreeUpdateParamsLock)
            {
                cts = TextureQuadTree._terminateTokenSource;
                worker = TextureQuadTree._workThreads;
                hasRemainingTrees = TextureQuadTree._trees != null && TextureQuadTree._trees.Count > 0;
                TextureQuadTree._workThreads = null;
                if (!hasRemainingTrees)
                    TextureQuadTree._terminateTokenSource = null;
            }

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }

            bool joined;
            if (worker == null)
            {
                joined = true;
            }
            else
            {
                try { joined = worker.Join(5000); } catch { joined = !worker.IsAlive; }
            }

            if (joined)
            {
                lock (QuadTreeUpdateParamsLock)
                {
                    if (ReferenceEquals(_ourQuadTreeWorker, worker))
                    {
                        _ourQuadTreeWorker = null;
                        _ourQuadTreeWorkerToken = default;
                    }
                    _quadTreeWorkerMode = 0;
                }

                // Keep TextureQuadTree._terminateTokenSource non-null (cancelled, undisposed) while
                // TextureQuadTree._trees is non-empty so vanilla TextureQuadTree.Dispose() cannot NRE
                // if Plugin.OnDestroy runs before StaticDeferredDecalRenderer.OnDestroy.
                if (cts != null && !hasRemainingTrees)
                {
                    try { cts.Dispose(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[MipStreamingFix] StopOwnQuadTreeWorkerForShutdown warning: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // Harmony Patches: Scene-Load asyncUpload Guards (Raids + Hideout)
    // -------------------------------------------------------------------------

    private static void LoadPresetAsyncPrefix(out bool __state)
    {
        __state = false;
        if (!_initialized || RuntimeGate.IsFailed(Settings.FixMipStreaming))
            return;

        Interlocked.Increment(ref _activeSceneLoads);
        __state = true;
    }

    private static void LoadPresetAsyncPostfix(ref Task __result, ref bool __state)
    {
        if (!__state)
            return;
        __state = false;

        if (__result == null)
        {
            EndActiveSceneLoad();
            return;
        }

        __result = WrapLoadPresetAsync(__result);
    }

    private static Exception? LoadPresetAsyncFinalizer(Exception? __exception, ref bool __state)
    {
        if (__state)
        {
            __state = false;
            EndActiveSceneLoad();
        }
        return __exception;
    }

    private static async Task WrapLoadPresetAsync(Task inner)
    {
        try
        {
            await inner;
        }
        finally
        {
            EndActiveSceneLoad();
        }
    }

    private static void ModernLoadPresetPrefix(out bool __state)
    {
        __state = false;
        if (!_initialized || RuntimeGate.IsFailed(Settings.FixMipStreaming))
            return;

        Interlocked.Increment(ref _activeSceneLoads);
        __state = true;
    }

    private static void ModernLoadPresetPostfix(ref Task<ModernLoadScenesFromPreset.SceneToken> __result, ref bool __state)
    {
        if (!__state)
            return;
        __state = false;

        if (__result == null)
        {
            EndActiveSceneLoad();
            return;
        }

        __result = WrapModernLoadPresetAsync(__result);
    }

    private static Exception? ModernLoadPresetFinalizer(Exception? __exception, ref bool __state)
    {
        if (__state)
        {
            __state = false;
            EndActiveSceneLoad();
        }
        return __exception;
    }

    private static async Task<ModernLoadScenesFromPreset.SceneToken> WrapModernLoadPresetAsync(
        Task<ModernLoadScenesFromPreset.SceneToken> inner)
    {
        try
        {
            return await inner;
        }
        finally
        {
            EndActiveSceneLoad();
        }
    }

    private static void EndActiveSceneLoad()
    {
        if (Interlocked.Decrement(ref _activeSceneLoads) <= 0)
        {
            Volatile.Write(ref _activeSceneLoads, 0);
            // Defer upload reconciliation to Tick() so it runs AFTER TarkovApplication's outer
            // scene-load finally block restores its pre-load asyncUploadTimeSlice / asyncUploadBufferSize locals.
            _pendingPostLoadUploadSync = true;
        }
    }

    // -------------------------------------------------------------------------
    // Harmony Helpers
    // -------------------------------------------------------------------------

    private static void PatchPrefix(Harmony harmony, MethodBase? target, string prefixName)
    {
        if (target == null)
            throw new MissingMethodException($"[MipStreamingFix] Target method missing for prefix {prefixName}");
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(MipStreamingFix), prefixName));
    }

    private static void PatchPostfix(Harmony harmony, MethodBase? target, string postfixName)
    {
        if (target == null)
            throw new MissingMethodException($"[MipStreamingFix] Target method missing for postfix {postfixName}");
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(MipStreamingFix), postfixName));
    }
}
